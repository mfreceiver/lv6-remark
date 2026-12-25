using System.Text.Json;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Core.Persistence;

/// <summary>可选的同身份显示替代项。没有替代项的工具默认回落到只读合成图。</summary>
internal static class TraceFallbacks
{
    internal static AnnotationTrace ForSave(AnnotationTrace trace, SKBitmap source)
    {
        List<Annotation>? replacements = null;
        foreach (var annotation in trace.Annotations)
        {
            Annotation? replacement = annotation switch
            {
                AverageAnnotation average => average.CreateFallback(source),
                _ => null
            };
            if (replacement is not null)
                (replacements ??= []).Add(replacement);
        }
        return replacements is null ? trace : trace with { Fallbacks = replacements };
    }

    // 仅在原轨迹已经通过预检、版本受支持、类型未知且没有有效合成图时调用。
    // 此处的结果只能用于生成只读像素，不能安装为可编辑轨迹。
    internal static AnnotationTrace ReadForDisplay(ReadOnlyMemory<byte> bytes, TraceCanvas canvas,
        ITraceSerializer serializer, FtifLimits limits)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (!root.TryGetProperty("fallbacks", out var fallbacks) || fallbacks.ValueKind != JsonValueKind.Array ||
            fallbacks.GetArrayLength() > limits.MaxAnnotations)
            throw new JsonException("缺少可用的标注回落数据。");

        var byId = new Dictionary<Guid, JsonElement>();
        foreach (var item in fallbacks.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var identity) || identity == Guid.Empty ||
                !byId.TryAdd(identity, item))
                throw new JsonException("标注回落身份无效。");
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("fallbacks")) continue;
                if (!property.NameEquals("annotations"))
                {
                    property.WriteTo(writer);
                    continue;
                }
                writer.WriteStartArray("annotations");
                foreach (var original in property.Value.EnumerateArray())
                {
                    if (TraceSerializer.IsKnown(original.GetProperty("$type").GetString()!))
                        original.WriteTo(writer);
                    else if (byId.TryGetValue(original.GetProperty("id").GetGuid(), out var fallback))
                        fallback.WriteTo(writer);
                    else
                        throw new JsonException("未知标注没有对应的回落数据。");
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return serializer.Deserialize(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)), canvas, limits);
    }
}
