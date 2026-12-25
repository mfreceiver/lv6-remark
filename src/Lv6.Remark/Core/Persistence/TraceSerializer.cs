using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Core.Persistence;

/// <summary>记录首次导入的文件名与源像素格式。</summary>
public sealed record TraceSource(string FileName, string PixelFormat);

/// <summary>记录轨迹使用的原图像素尺寸。</summary>
public sealed record TraceCanvas(int Width, int Height);

/// <summary>轨迹信封的版本及来源信息。</summary>
public sealed record TraceHeader(int Version, string App, DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt, TraceSource Source, TraceCanvas Canvas);

/// <summary>按从底到顶排列的标注轨迹。</summary>
public sealed record AnnotationTrace(TraceHeader Header, IReadOnlyList<Annotation> Annotations)
{
    internal IReadOnlyList<Annotation>? Fallbacks { get; init; }
}

/// <summary>编码与验证未压缩的 UTF-8 轨迹。</summary>
public interface ITraceSerializer
{
    byte[] Serialize(AnnotationTrace value, FtifLimits limits);
    AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, TraceCanvas expected, FtifLimits limits);
}

/// <summary>轨迹需要由支持该版本或对象类型的编辑器处理。</summary>
public sealed class TraceCompatibilityException(int? version, string? discriminator)
    : JsonException(version is int v ? $"不支持的轨迹版本 {v}。" : $"不支持的标注类型“{discriminator}”。")
{
    public int? Version { get; } = version;
    public string? Discriminator { get; } = discriminator;
}

/// <summary>实现 v1 的轨迹信封、标注多态和资源限制。</summary>
public sealed class TraceSerializer : ITraceSerializer
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = CreateOptions();
    private static readonly object AnnotationIndexKey = new();

    public byte[] Serialize(AnnotationTrace value, FtifLimits limits)
    {
        ArgumentNullException.ThrowIfNull(value);
        TraceHeader header = value.Header;
        ValidateHeader(header, header.Canvas, limits);
        ValidateAnnotations(value.Annotations, limits);
        byte[] bytes;
        try
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(
                new Envelope(header.Version, header.App, header.CreatedAt, header.ModifiedAt, header.Source,
                    header.Canvas, value.Annotations)
                {
                    Fallbacks = value.Fallbacks is null ? null : JsonSerializer.SerializeToElement(value.Fallbacks, Options)
                }, Options);
        }
        catch (JsonException ex)
        {
            // 写入异常的 JSON 路径可能不含数组索引，出错时逐个定位对象。
            for (int i = 0; i < value.Annotations.Count; i++)
            {
                try
                {
                    JsonSerializer.Serialize(Stream.Null, value.Annotations[i], Options);
                }
                catch (JsonException annotationError)
                {
                    throw AnnotationError(i, value.Annotations[i], Strings.Trace_InvalidJson, annotationError);
                }
            }
            throw new JsonException(Strings.Trace_InvalidJson, ex);
        }
        CheckLength(bytes.Length, limits);
        return bytes;
    }

    public AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, TraceCanvas expected, FtifLimits limits)
    {
        CheckLength(utf8.Length, limits);
        RequireSupportedVersion(utf8.Span);
        Preflight(utf8.Span, limits);
        var envelope = JsonSerializer.Deserialize<Envelope>(utf8.Span, Options)
            ?? throw new JsonException("轨迹信封为空。");
        var header = new TraceHeader(envelope.Version, envelope.App, envelope.CreatedAt, envelope.ModifiedAt,
            envelope.Source, envelope.Canvas);
        ValidateHeader(header, expected, limits);
        ValidateAnnotations(envelope.Annotations, limits);
        foreach (var annotation in envelope.Annotations)
        {
            annotation.ToolType = GetTool(annotation);
            annotation.ZIndex = 0;
        }

        return new AnnotationTrace(header, envelope.Annotations);
    }

    private static void CheckLength(int length, FtifLimits limits)
    {
        if (length == 0 || length > limits.MaxTraceBytes)
            throw new JsonException(Strings.Trace_InvalidLength);
    }

    private static void RequireSupportedVersion(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = Options.MaxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("轨迹信封无效。");

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool isVersion = reader.ValueTextEquals("version"u8);
            reader.Read();
            if (isVersion)
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int version) || version <= 0)
                    throw new JsonException("轨迹版本无效。");
                if (version != CurrentVersion)
                    throw new TraceCompatibilityException(version, null);
                return;
            }

            reader.Skip();
        }

        throw new JsonException("轨迹版本缺失。");
    }

    private static void Preflight(ReadOnlySpan<byte> bytes, FtifLimits limits)
    {
        // 单遍检查对象、点数与磁盘身份，避免先分配模型或让默认 Id 掩盖缺失字段。
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = Options.MaxDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("轨迹信封无效。");

        bool foundAnnotations = false;
        bool foundVersion = false;
        string? unknownType = null;
        var ids = new HashSet<Guid>();
        int points = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string? property = reader.GetString();
            reader.Read();
            switch (property)
            {
                case "version":
                    if (foundVersion)
                        throw new JsonException("轨迹版本重复。");
                    foundVersion = true;
                    break;
                case "annotations":
                    if (foundAnnotations || reader.TokenType != JsonTokenType.StartArray)
                        throw new JsonException("标注数组无效。");
                    foundAnnotations = true;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (ids.Count >= limits.MaxAnnotations || reader.TokenType != JsonTokenType.StartObject)
                            throw new JsonException("标注数量超过上限或对象无效。");
                        string type = ReadAnnotation(ref reader, ids, ref points, limits.MaxPoints);
                        if (!IsKnown(type))
                            unknownType ??= type;
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || reader.Read() || !foundAnnotations)
            throw new JsonException("轨迹信封不完整。");
        if (unknownType is not null)
            throw new TraceCompatibilityException(null, unknownType);
    }

    private static string ReadAnnotation(ref Utf8JsonReader reader, HashSet<Guid> ids, ref int points, int maxPoints)
    {
        Guid id = Guid.Empty;
        string? type = null;
        bool foundId = false;
        bool foundType = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string? property = reader.GetString();
            reader.Read();
            switch (property)
            {
                case "id":
                    if (foundId || reader.TokenType != JsonTokenType.String || !reader.TryGetGuid(out id))
                        throw new JsonException("标注 Id 无效。");
                    foundId = true;
                    break;
                case "$type":
                    if (foundType || reader.TokenType != JsonTokenType.String)
                        throw new JsonException("标注类型无效。");
                    foundType = true;
                    type = reader.GetString();
                    break;
                case "backgroundColor":
                    if (reader.TokenType != JsonTokenType.String)
                        throw new JsonException("文字底色无效。");
                    ValidateColor(reader.GetString());
                    break;
                case "backgroundPadding":
                case "backgroundBorderWidth":
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetSingle(out float measure))
                        throw new JsonException("文字底框尺寸无效。");
                    ValidateMeasure(measure);
                    break;
                case "points":
                    if (reader.TokenType != JsonTokenType.StartArray)
                        throw new JsonException("画笔点数组无效。");
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (points >= maxPoints || reader.TokenType != JsonTokenType.StartObject)
                            throw new JsonException("画笔点数量超过上限或坐标无效。");
                        points++;
                        reader.Skip();
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject || string.IsNullOrEmpty(type) ||
            id == Guid.Empty || !ids.Add(id))
            throw new JsonException("标注类型缺失，或标注 Id 缺失或重复。");
        return type;
    }

    internal static bool IsKnown(string type) => type is "Rectangle" or "Ellipse" or "Arrow" or "Text"
        or "Line" or "Highlight" or "Freehand" or "SpeechBalloon" or "Blur" or "Pixelate" or "Average" or "Number" or "Magnify";

    private static EditorTool GetTool(Annotation annotation) => annotation switch
    {
        RectangleAnnotation => EditorTool.Rectangle,
        EllipseAnnotation => EditorTool.Ellipse,
        ArrowAnnotation => EditorTool.Arrow,
        TextAnnotation => EditorTool.Text,
        LineAnnotation => EditorTool.Line,
        HighlightAnnotation => EditorTool.Highlight,
        FreehandAnnotation => EditorTool.Freehand,
        SpeechBalloonAnnotation => EditorTool.SpeechBalloon,
        BlurAnnotation => EditorTool.Blur,
        PixelateAnnotation => EditorTool.Pixelate,
        AverageAnnotation => EditorTool.Average,
        MagnifyAnnotation => EditorTool.Magnify,
        NumberAnnotation => EditorTool.Step,
        _ => throw new JsonException(Strings.Trace_InvalidAnnotationType)
    };

    private static void ValidateHeader(TraceHeader header, TraceCanvas expected, FtifLimits limits)
    {
        if (header.Version != CurrentVersion || header.Canvas is null || header.Canvas != expected ||
            expected.Width <= 0 || expected.Height <= 0 || (long)expected.Width * expected.Height > limits.MaxPixels ||
            header.Source is null || string.IsNullOrWhiteSpace(header.Source.FileName) ||
            header.Source.FileName.IndexOfAny(['/', '\\']) >= 0 ||
            string.IsNullOrWhiteSpace(header.Source.PixelFormat) || string.IsNullOrWhiteSpace(header.App) ||
            header.CreatedAt == default || header.ModifiedAt == default)
            throw new JsonException(Strings.Trace_InvalidHeader);
    }

    private static void ValidateAnnotations(IReadOnlyList<Annotation> annotations, FtifLimits limits)
    {
        if (annotations is null)
            throw new JsonException(Strings.Trace_MissingAnnotations);
        if (annotations.Count > limits.MaxAnnotations)
            throw new JsonException(string.Format(Strings.Trace_TooManyAnnotations, annotations.Count, limits.MaxAnnotations));

        var ids = new HashSet<Guid>();
        var numbers = new HashSet<int>();
        long points = 0;
        for (int i = 0; i < annotations.Count; i++)
        {
            var annotation = annotations[i];
            try
            {
                if (annotation is null || annotation.Id == Guid.Empty)
                    throw new JsonException(Strings.Trace_MissingAnnotationId);
                if (!ids.Add(annotation.Id))
                    throw new JsonException(Strings.Trace_DuplicateAnnotationId);
                ValidateAnnotation(annotation, limits, numbers, ref points);
            }
            catch (JsonException ex)
            {
                throw AnnotationError(i, annotation, ex.Message, ex);
            }
        }
    }

    private static void ValidateAnnotation(Annotation annotation, FtifLimits limits, HashSet<int> numbers, ref long points)
    {
        _ = GetTool(annotation);
        ValidatePoint(annotation.StartPoint);
        ValidatePoint(annotation.EndPoint);
        ValidateColor(annotation.StrokeColor);
        ValidateColor(annotation.FillColor);
        ValidateColor(annotation.ShadowColor);
        ValidateMeasure(annotation.StrokeWidth);
        ValidateMeasure(annotation.ShadowBlurRadius);
        ValidateMeasure(annotation.ShadowOffsetX, allowNegative: true);
        ValidateMeasure(annotation.ShadowOffsetY, allowNegative: true);
        ValidateMeasure(annotation.RotationAngle, allowNegative: true);
        if (!(annotation.ShadowOpacity is >= 0 and <= 1))
            throw new JsonException(Strings.Trace_InvalidShadowOpacity);

        switch (annotation)
        {
            case FreehandAnnotation pen:
                if (pen.Points is null)
                    throw new JsonException(Strings.Trace_MissingPenPoints);
                if ((points += pen.Points.Count) > limits.MaxPoints)
                    throw new JsonException(string.Format(Strings.Trace_TooManyPenPoints, limits.MaxPoints));
                foreach (var point in pen.Points)
                    ValidatePoint(point);
                ValidateMeasure(pen.SmoothingTolerance);
                break;
            case NumberAnnotation number:
                if (number.Number is <= 0 or int.MaxValue)
                    throw new JsonException(string.Format(Strings.Trace_InvalidNumber, number.Number));
                if (!numbers.Add(number.Number))
                    throw new JsonException(string.Format(Strings.Trace_DuplicateNumber, number.Number));
                ValidateText(number.FontSize, number.TextColor);
                ValidatePoint(number.TailPoint);
                break;
            case TextAnnotation text:
                ValidateText(text.FontSize, text.TextColor);
                ValidateColor(text.BackgroundColor);
                ValidateMeasure(text.BackgroundPadding);
                ValidateMeasure(text.BackgroundBorderWidth);
                break;
            case SpeechBalloonAnnotation balloon:
                ValidateText(balloon.FontSize, balloon.TextColor);
                ValidatePoint(balloon.TailPoint);
                ValidateMeasure(balloon.CornerRadius);
                break;
            case RectangleAnnotation rectangle:
                ValidateMeasure(rectangle.CornerRadius);
                break;
            case MagnifyAnnotation magnify:
                ValidatePoint(magnify.SourcePoint);
                // 保持 v1 轨迹原有范围。面板的可编辑上限可以独立调整。
                if (!(magnify.Amount is >= MagnifyAnnotation.MinAmount and <= MagnifyAnnotation.MaxPersistedAmount) ||
                    magnify.IsFreehand)
                    throw new JsonException(Strings.Trace_InvalidMagnify);
                break;
            case AverageAnnotation { IsEllipse: true } or AverageAnnotation { IsFreehand: true }:
                throw new JsonException("均色遮盖只支持矩形。");
            case BaseEffectAnnotation effect:
                ValidateMeasure(effect.Amount);
                break;
            case ICurvedSegmentAnnotation curve:
                ValidatePoint(curve.CurvePoint);
                break;
        }
    }

    private static JsonException AnnotationError(int index, Annotation? annotation, string reason, JsonException inner)
    {
        var error = new JsonException(
            string.Format(Strings.Trace_AnnotationError, index + 1, GetAnnotationTypeName(annotation), reason), inner);
        error.Data[AnnotationIndexKey] = index;
        return error;
    }

    internal static int? GetAnnotationErrorIndex(Exception error) => error.Data[AnnotationIndexKey] as int?;

    private static string GetAnnotationTypeName(Annotation? annotation) => annotation switch
    {
        RectangleAnnotation => Strings.ToolbarCustomizationItemViewModel_Rectangle,
        EllipseAnnotation => Strings.ToolbarCustomizationItemViewModel_Ellipse,
        LineAnnotation => Strings.ToolbarCustomizationItemViewModel_Line,
        ArrowAnnotation => Strings.ToolbarCustomizationItemViewModel_Arrow,
        FreehandAnnotation => Strings.ToolbarCustomizationItemViewModel_Freehand,
        TextAnnotation => Strings.ToolbarCustomizationItemViewModel_Text,
        SpeechBalloonAnnotation => Strings.ToolbarCustomizationItemViewModel_SpeechBalloon,
        NumberAnnotation => Strings.ToolbarCustomizationItemViewModel_Step,
        HighlightAnnotation => Strings.ToolbarCustomizationItemViewModel_Highlight,
        BlurAnnotation => Strings.ToolbarCustomizationItemViewModel_Blur,
        PixelateAnnotation => Strings.ToolbarCustomizationItemViewModel_Pixelate,
        AverageAnnotation => Strings.PropertyPanel_Average,
        MagnifyAnnotation => Strings.ToolbarCustomizationItemViewModel_Magnify,
        _ => Strings.Trace_UnknownAnnotationType
    };

    private static void ValidateText(float fontSize, string color)
    {
        ValidateMeasure(fontSize);
        if (fontSize == 0)
            throw new JsonException(Strings.Trace_InvalidFontSize);
        ValidateColor(color);
    }

    private static void ValidatePoint(SkiaSharp.SKPoint point)
    {
        ValidateMeasure(point.X, allowNegative: true);
        ValidateMeasure(point.Y, allowNegative: true);
    }

    private static void ValidateMeasure(double value, bool allowNegative = false)
    {
        const double maxCoordinate = 100_000_000;
        if (!double.IsFinite(value) || value < (allowNegative ? -maxCoordinate : 0) || value > maxCoordinate)
            throw new JsonException(Strings.Trace_InvalidMeasure);
    }

    private static void ValidateColor(string? color)
    {
        if (string.Equals(color, "Transparent", StringComparison.OrdinalIgnoreCase))
            return;
        if (color is null || color.Length is not (4 or 5 or 7 or 9) ||
            color[0] != '#' || color.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF"))
            throw new JsonException(Strings.Trace_InvalidColor);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            if (!typeof(Annotation).IsAssignableFrom(info.Type))
                return;
            for (int i = info.Properties.Count - 1; i >= 0; i--)
            {
                var property = info.Properties[i];
                if (property.Name == "toolType" || info.Type == typeof(NumberAnnotation) && property.Name == "radius")
                    info.Properties.RemoveAt(i);
                else if (info.Type == typeof(ArrowAnnotation) && property.Name == "style")
                    property.Order = -1;
            }
        });

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = resolver,
            MaxDepth = 64,
            AllowDuplicateProperties = false,
            AllowOutOfOrderMetadataProperties = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        options.Converters.Add(new SKPointJsonConverter());
        options.Converters.Add(new SKSizeJsonConverter());
        return options;
    }

    private sealed record Envelope(
        [property: JsonRequired] int Version,
        [property: JsonRequired] string App,
        [property: JsonRequired] DateTimeOffset CreatedAt,
        [property: JsonRequired] DateTimeOffset ModifiedAt,
        [property: JsonRequired] TraceSource Source,
        [property: JsonRequired] TraceCanvas Canvas,
        [property: JsonRequired] IReadOnlyList<Annotation> Annotations)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Fallbacks { get; init; }
    }
}
