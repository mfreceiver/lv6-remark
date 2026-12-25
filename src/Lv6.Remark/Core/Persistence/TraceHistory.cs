using System.Text.Json;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Core.Persistence;

/// <summary>每个底图独立持有最后一次成功提交的轨迹，不参与编辑器撤销栈。</summary>
internal sealed class SavedTrace
{
    internal ReadOnlyMemory<byte> Bytes { get; set; }
}

/// <summary>FTIF 专用。历史是单独的 v1 轨迹，不进入活动数组、回落项或 MTIF。</summary>
internal static class TraceHistory
{
    internal static ReadOnlyMemory<byte> Attach(ReadOnlyMemory<byte> current, ReadOnlyMemory<byte> saved,
        TraceCanvas canvas, FtifLimits limits)
    {
        if (saved.IsEmpty) return current;
        using var old = JsonDocument.Parse(saved);
        using var next = JsonDocument.Parse(current);
        var root = old.RootElement;
        var annotations = root.GetProperty("annotations");
        if (JsonElement.DeepEquals(annotations, next.RootElement.GetProperty("annotations")) &&
            !root.TryGetProperty("previous", out root))
            return current;

        // 重新编码只保留正式字段，剥离上上版和派生的回落矩形。
        byte[] previous;
        try
        {
            var serializer = new TraceSerializer();
            previous = serializer.Serialize(Parse(root, canvas, limits), limits);
        }
        catch (JsonException)
        {
            // 无效或将来版本的历史不能阻止当前工程保存。
            return current;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in next.RootElement.EnumerateObject())
                if (!property.NameEquals("previous")) property.WriteTo(writer);
            writer.WritePropertyName("previous");
            writer.WriteRawValue(previous);
            writer.WriteEndObject();
        }
        // 优先保住当前编辑，不能让附加数据突破旧版读取上限。
        return buffer.Length > Math.Min(16 << 20, limits.MaxTraceBytes) ? current : buffer.ToArray();
    }

    internal static bool HasPrevious(ReadOnlyMemory<byte> saved)
    {
        if (saved.IsEmpty) return false;
        using var document = JsonDocument.Parse(saved);
        return document.RootElement.TryGetProperty("previous", out _);
    }

    internal static AnnotationTrace Previous(ReadOnlyMemory<byte> saved, TraceCanvas canvas, FtifLimits limits)
    {
        if (saved.IsEmpty) throw new JsonException("没有上一版标注。");
        using var document = JsonDocument.Parse(saved);
        if (!document.RootElement.TryGetProperty("previous", out var previous))
            throw new JsonException("没有上一版标注。");
        return Parse(previous, canvas, limits);
    }

    private static AnnotationTrace Parse(JsonElement value, TraceCanvas canvas, FtifLimits limits) =>
        new TraceSerializer().Deserialize(System.Text.Encoding.UTF8.GetBytes(value.GetRawText()), canvas, limits);
}
