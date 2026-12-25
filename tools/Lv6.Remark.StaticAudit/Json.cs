using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;

namespace Lv6.Remark.StaticAudit;

/// <summary>有序 JSON 对象：成员按加入顺序写出。</summary>
internal sealed class JsonObject
{
    private readonly List<KeyValuePair<string, object?>> _members = new();

    public int Count => _members.Count;

    public JsonObject Add(string name, object? value)
    {
        _members.Add(new KeyValuePair<string, object?>(name, value));
        return this;
    }

    public JsonObject With(params (string Name, object? Value)[] members)
    {
        foreach (var (name, value) in members)
        {
            Add(name, value);
        }

        return this;
    }

    public IEnumerable<KeyValuePair<string, object?>> Members => _members;
}

/// <summary>有序 JSON 数组。</summary>
internal sealed class JsonArray
{
    private readonly List<object?> _items = new();

    public int Count => _items.Count;

    public JsonArray Add(object? value)
    {
        _items.Add(value);
        return this;
    }

    public JsonArray With(params object?[] items)
    {
        _items.AddRange(items);
        return this;
    }

    /// <summary>逐个加入延迟序列的元素：没有这个重载时，序列会被当成单个元素写出来而报“不支持的值类型”。</summary>
    public JsonArray With(IEnumerable<object?> items)
    {
        _items.AddRange(items);
        return this;
    }

    public IEnumerable<object?> Items => _items;
}

/// <summary>回执用的最小 JSON 写出器：值只能是 null、string、bool、整数、JsonObject、JsonArray 之一。</summary>
internal static class Json
{
    /// <summary>带缩进的整份文档，结尾一个换行：用于写到磁盘的回执文件。</summary>
    public static string Serialize(object? value)
    {
        var builder = new StringBuilder();
        Write(builder, value, 0);
        builder.Append('\n');
        return builder.ToString();
    }

    /// <summary>单行、不带换行：用于嵌在字符串属性里的列表。</summary>
    public static string Compact(object? value)
    {
        var builder = new StringBuilder();
        Write(builder, value, -1);
        return builder.ToString();
    }

    /// <summary>先写同目录临时文件，写完并关闭后再改名到位；中途失败就清掉临时文件再向上抛。</summary>
    [SuppressMessage("RoslynAnalysis", "RS1035:Do not do file IO in analyzers", Justification = "MSBuild 任务不是分析器代码：写构建回执是它的职责，运行在 MSBuild 进程里而不是编译器里。")]
    public static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(text);
            }

            File.Delete(path);
            File.Move(temporary, path);
        }
        catch
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    // depth 是当前容器的嵌套深度；小于 0 表示单行（不缩进、不换行）。
    private static void Write(StringBuilder builder, object? value, int depth)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                break;
            case string text:
                WriteString(builder, text);
                break;
            case bool flag:
                builder.Append(flag ? "true" : "false");
                break;
            case int number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;
            case long number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                break;
            case JsonObject jsonObject:
                WriteObject(builder, jsonObject, depth);
                break;
            case JsonArray array:
                WriteArray(builder, array, depth);
                break;
            default:
                throw new InvalidOperationException("不支持的 JSON 值类型：" + value.GetType().FullName);
        }
    }

    private static void Start(StringBuilder builder, int depth, char open, int count)
    {
        builder.Append(open);
        if (count > 0 && depth >= 0)
        {
            NewLine(builder, depth + 1);
        }
    }

    private static void Separate(StringBuilder builder, int depth, bool first, int child)
    {
        if (!first)
        {
            builder.Append(',');
        }

        if (depth >= 0)
        {
            NewLine(builder, child);
        }
    }

    private static void Finish(StringBuilder builder, int depth, char close, int count)
    {
        if (count > 0 && depth >= 0)
        {
            NewLine(builder, depth);
        }

        builder.Append(close);
    }

    private static void NewLine(StringBuilder builder, int indent)
    {
        builder.Append('\n');
        builder.Append(' ', indent * 2);
    }

    private static void WriteObject(StringBuilder builder, JsonObject value, int depth)
    {
        Start(builder, depth, '{', value.Count);
        var first = true;
        foreach (var member in value.Members)
        {
            Separate(builder, depth, first, depth + 1);
            first = false;
            WriteString(builder, member.Key);
            builder.Append(depth >= 0 ? ": " : ":");
            Write(builder, member.Value, depth + 1);
        }

        Finish(builder, depth, '}', value.Count);
    }

    private static void WriteArray(StringBuilder builder, JsonArray value, int depth)
    {
        Start(builder, depth, '[', value.Count);
        var first = true;
        foreach (var item in value.Items)
        {
            Separate(builder, depth, first, depth + 1);
            first = false;
            Write(builder, item, depth + 1);
        }

        Finish(builder, depth, ']', value.Count);
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                default:
                    if (character < ' ')
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else if (char.IsSurrogate(character))
                    {
                        if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                        {
                            builder.Append(character).Append(value[index + 1]);
                            index++;
                        }
                        else
                        {
                            builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        }
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}
