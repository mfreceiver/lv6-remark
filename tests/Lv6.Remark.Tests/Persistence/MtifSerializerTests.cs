using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>Validates <c>.mtif</c> JSONC envelope serialization, strict checks, comments, and compatibility rules.</summary>
public sealed class MtifSerializerTests
{
    private static readonly FtifLimits Limits = new();
    private static readonly TraceSerializer TraceCodec = new();
    private static readonly MtifSerializer MtifCodec = new(TraceCodec);
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(8));

    internal static List<Annotation> CreateAllTwelveAnnotations()
    {
        return
        [
            new RectangleAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111101"),
                StartPoint = new SKPoint(10, 20),
                EndPoint = new SKPoint(210, 120),
                StrokeColor = "#FFEF4444",
                StrokeWidth = 5,
                FillColor = "#4000FF00",
                CornerRadius = 8,
                BorderStyle = BorderStyle.Dash,
                RotationAngle = 15,
                ShadowEnabled = true,
                ShadowBlurRadius = 6,
                ShadowOffsetX = 4,
                ShadowOffsetY = 5,
                ShadowOpacity = 0.75,
                IsVisible = true,
                IsLocked = false
            },
            new EllipseAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111102"),
                StartPoint = new SKPoint(30, 40),
                EndPoint = new SKPoint(180, 160),
                StrokeColor = "#FF0000FF",
                StrokeWidth = 3,
                BorderStyle = BorderStyle.Dot
            },
            new LineAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111103"),
                StartPoint = new SKPoint(20, 30),
                EndPoint = new SKPoint(300, 180),
                CurvePoint = new SKPoint(160, 40),
                CurvePointActivated = true,
                StrokeWidth = 4,
                BorderStyle = BorderStyle.Solid
            },
            new ArrowAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111104"),
                StartPoint = new SKPoint(50, 60),
                EndPoint = new SKPoint(250, 200),
                Style = ArrowStyle.Modern,
                CurvePoint = new SKPoint(140, 100),
                CurvePointActivated = true,
                StrokeWidth = 6
            },
            new FreehandAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111105"),
                StartPoint = new SKPoint(15, 25),
                EndPoint = new SKPoint(95, 105),
                Points = [new SKPoint(15, 25), new SKPoint(45, 55), new SKPoint(95, 105)],
                SmoothingTolerance = 3.5f,
                StrokeWidth = 3
            },
            new TextAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111106"),
                StartPoint = new SKPoint(100, 100),
                EndPoint = new SKPoint(400, 200),
                Text = "中文注释 // https://example.com /* not a comment */ 😀\n第二行",
                FontSize = 32,
                TextColor = "#FFEF4444",
                BackgroundColor = "#FFFFFFFF",
                BackgroundPadding = 10,
                BackgroundBorder = true,
                BackgroundBorderWidth = 2,
                IsBold = true,
                IsItalic = true,
                HorizontalAlignment = TextHorizontalAlignment.Left
            },
            new SpeechBalloonAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111107"),
                StartPoint = new SKPoint(120, 140),
                EndPoint = new SKPoint(360, 260),
                TailPoint = new SKPoint(200, 320),
                TailPointInitialized = true,
                Text = "气泡说明 /* 保留 */",
                FontSize = 28,
                CornerRadius = 12,
                TailStyle = StepTailStyle.Arrow
            },
            new NumberAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111108"),
                StartPoint = new SKPoint(80, 90),
                EndPoint = new SKPoint(120, 130),
                Number = 3,
                StepType = StepType.Numeric,
                FontSize = 30,
                TailPoint = new SKPoint(140, 150),
                TailPointInitialized = true,
                IsItalic = true,
                IsLocked = true
            },
            new HighlightAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111109"),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(150, 80),
                FillColor = "#FFFF00",
                Amount = 12,
                IsEllipse = false
            },
            new BlurAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111110"),
                StartPoint = new SKPoint(200, 150),
                EndPoint = new SKPoint(320, 270),
                Amount = 14,
                IsEllipse = true,
                IsVisible = false
            },
            new PixelateAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                StartPoint = new SKPoint(340, 150),
                EndPoint = new SKPoint(460, 270),
                Amount = 16,
                RotationAngle = 22
            },
            new MagnifyAnnotation
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111112"),
                StartPoint = new SKPoint(500, 100),
                EndPoint = new SKPoint(700, 300),
                SourcePoint = new SKPoint(220, 180),
                Amount = 3.5f,
                IsEllipse = true
            }
        ];
    }

    internal static AnnotationTrace CreateTrace(
        string fileName = "B.ftif",
        int width = 1920,
        int height = 1080,
        IReadOnlyList<Annotation>? annotations = null)
    {
        var header = new TraceHeader(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            FixedTime,
            FixedTime,
            new TraceSource(fileName, "RGBA32"),
            new TraceCanvas(width, height));
        return new AnnotationTrace(header, annotations ?? CreateAllTwelveAnnotations());
    }

    [Fact]
    public void RoundTrip_AllTwelveAnnotations_PreservesTypeOrderIdsAndSpecialText()
    {
        var source = CreateTrace();
        byte[] bytes = MtifCodec.Serialize(source, Limits);

        // Emitted without UTF-8 BOM and using LF line endings.
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        string text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\r\n", text);
        Assert.Contains("//", text);
        Assert.Contains("\"format\": \"lv6-remark.mtif\"", text);
        Assert.Contains("\"version\": 1", text);

        var parsed = MtifCodec.Deserialize(bytes, Limits);
        Assert.Equal("B.ftif", parsed.Header.Source.FileName);
        Assert.Equal(new TraceCanvas(1920, 1080), parsed.Header.Canvas);
        Assert.Equal(12, parsed.Annotations.Count);
        Assert.Equal(source.Annotations.Select(a => a.Id), parsed.Annotations.Select(a => a.Id));
        Assert.Equal(source.Annotations.Select(a => a.GetType()), parsed.Annotations.Select(a => a.GetType()));

        var textItem = Assert.IsType<TextAnnotation>(parsed.Annotations[5]);
        Assert.Equal("中文注释 // https://example.com /* not a comment */ 😀\n第二行", textItem.Text);
        var arrow = Assert.IsType<ArrowAnnotation>(parsed.Annotations[3]);
        Assert.Equal(ArrowStyle.Modern, arrow.Style);
        Assert.True(arrow.CurvePointActivated);
        Assert.Equal(new SKPoint(140, 100), arrow.CurvePoint);
        var magnify = Assert.IsType<MagnifyAnnotation>(parsed.Annotations[11]);
        Assert.Equal(new SKPoint(220, 180), magnify.SourcePoint);
        Assert.Equal(3.5f, magnify.Amount);
    }

    [Fact]
    public void Deserialize_AllowsSingleUtf8BomAndJsonCommentsAndCrlf()
    {
        string raw = Encoding.UTF8.GetString(MtifCodec.Serialize(CreateTrace(), Limits))
            .Replace("\n", "\r\n", StringComparison.Ordinal);
        string withBlockComment = "/* top comment */\r\n" + raw + "\r\n// trailing line comment\r\n";
        byte[] bomBytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(withBlockComment)];

        var parsed = MtifCodec.Deserialize(bomBytes, Limits);
        Assert.Equal(12, parsed.Annotations.Count);
        Assert.Equal(new TraceCanvas(1920, 1080), parsed.Header.Canvas);
    }

    [Fact]
    public void Deserialize_ParsesUsingSourceCanvasEvenWhenDifferentFromCallerTarget()
    {
        byte[] bytes = MtifCodec.Serialize(CreateTrace(width: 800, height: 600), Limits);
        var parsed = MtifCodec.Deserialize(bytes, Limits);
        Assert.Equal(new TraceCanvas(800, 600), parsed.Header.Canvas);
    }

    [Fact]
    public void FtifTraceSerializer_StillRejectsComments()
    {
        byte[] traceJson = TraceCodec.Serialize(CreateTrace(), Limits);
        byte[] withComment = Encoding.UTF8.GetBytes("/* comment */" + Encoding.UTF8.GetString(traceJson));
        Assert.ThrowsAny<JsonException>(() => TraceCodec.Deserialize(withComment, new TraceCanvas(1920, 1080), Limits));
    }

    [Theory]
    [InlineData("other-format", 1)]
    [InlineData("", 1)]
    public void Deserialize_RejectsInvalidFormat(string format, int version)
    {
        var json = ExtractTraceJsonObject(CreateTrace());
        string doc = $$"""{"format":"{{format}}","version":{{version}},"trace":{{json}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
    }

    [Fact]
    public void Deserialize_RejectsUnknownOuterVersionWithCompatibilityException()
    {
        var json = ExtractTraceJsonObject(CreateTrace());
        string doc = $$"""{"format":"lv6-remark.mtif","version":99,"trace":{{json}}}""";
        var ex = Assert.Throws<MtifCompatibilityException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
        Assert.Equal(99, ex.Version);
    }

    [Fact]
    public void Deserialize_RejectsUnknownInnerTraceVersionWithCompatibilityException()
    {
        var node = JsonNode.Parse(ExtractTraceJsonObject(CreateTrace()))!.AsObject();
        node["version"] = 2;
        string doc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{node.ToJsonString()}}}""";
        var ex = Assert.Throws<MtifCompatibilityException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
        Assert.Equal(2, ex.Version);
    }

    [Fact]
    public void Deserialize_RejectsUnknownAnnotationTypeWithCompatibilityException()
    {
        var node = JsonNode.Parse(ExtractTraceJsonObject(CreateTrace()))!.AsObject();
        node["annotations"]![0]!["$type"] = "FutureShape";
        string doc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{node.ToJsonString()}}}""";
        var ex = Assert.Throws<MtifCompatibilityException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
        Assert.Equal("FutureShape", ex.Discriminator);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../evil.png")]
    [InlineData("dir/file.png")]
    [InlineData("dir\\file.png")]
    [InlineData("C:file.png")]
    public void Deserialize_RejectsInvalidOrPathLikeFileName(string fileName)
    {
        var node = JsonNode.Parse(ExtractTraceJsonObject(CreateTrace()))!.AsObject();
        node["source"]!["fileName"] = fileName;
        string doc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{node.ToJsonString()}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
    }

    [Fact]
    public void Deserialize_RejectsEmptyAnnotationsTrailingCommaDuplicatePropertyAndInvalidUtf8()
    {
        var emptyNode = JsonNode.Parse(ExtractTraceJsonObject(CreateTrace()))!.AsObject();
        emptyNode["annotations"] = new JsonArray();
        string emptyDoc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{emptyNode.ToJsonString()}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(emptyDoc), Limits));

        string json = ExtractTraceJsonObject(CreateTrace());
        string trailingComma = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{json}},}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(trailingComma), Limits));

        string duplicateProp = $$"""{"format":"lv6-remark.mtif","format":"lv6-remark.mtif","version":1,"trace":{{json}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(duplicateProp), Limits));

        string unclosedComment = "/* unclosed " + json;
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(unclosedComment), Limits));

        byte[] invalidUtf8 = [0x7B, 0xFF, 0xFE, 0x7D];
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(invalidUtf8, Limits));
    }

    [Fact]
    public void Deserialize_RejectsTrailingGarbageDuplicateIdsAndDuplicateNumbers()
    {
        string json = ExtractTraceJsonObject(CreateTrace());
        string trailing = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{json}}} {}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(trailing), Limits));

        var dupId = JsonNode.Parse(json)!.AsObject();
        dupId["annotations"]![1]!["id"] = dupId["annotations"]![0]!["id"]!.GetValue<string>();
        string dupIdDoc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{dupId.ToJsonString()}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(dupIdDoc), Limits));

        var dupNumberTrace = CreateTrace(annotations:
        [
            new NumberAnnotation { Id = Guid.NewGuid(), Number = 2 },
            new NumberAnnotation { Id = Guid.NewGuid(), Number = 2 }
        ]);
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Serialize(dupNumberTrace, Limits));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(-1, 100)]
    [InlineData(20_000, 20_000)]
    public void Deserialize_RejectsInvalidOrOversizedCanvas(int width, int height)
    {
        var node = JsonNode.Parse(ExtractTraceJsonObject(CreateTrace()))!.AsObject();
        node["canvas"]!["width"] = width;
        node["canvas"]!["height"] = height;
        string doc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{node.ToJsonString()}}}""";
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
    }

    [Fact]
    public void Deserialize_RejectsAnnotationCountPointCountAndFileSizeLimits()
    {
        var tightLimits = new FtifLimits(MaxAnnotations: 1, MaxPoints: 2, MaxTraceBytes: 1024);
        var tooMany = CreateTrace(annotations: [new RectangleAnnotation(), new EllipseAnnotation()]);
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Serialize(tooMany, tightLimits));

        var tooManyPoints = CreateTrace(annotations:
        [
            new FreehandAnnotation { Points = [new SKPoint(0, 0), new SKPoint(1, 1), new SKPoint(2, 2)] }
        ]);
        Assert.ThrowsAny<JsonException>(() => MtifCodec.Serialize(tooManyPoints, tightLimits));

        byte[] oversized = new byte[MtifFormat.MaxFileBytes + 1];
        Assert.Throws<MtifLimitException>(() => MtifCodec.Deserialize(oversized, Limits));
    }

    [Fact]
    public void Serialize_FallsBackToCompactWithinSizeBoundaryAndRoundTrips()
    {
        var trace = CreateTrace(annotations:
        [
            new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 20),
                EndPoint = new SKPoint(120, 90),
                StrokeColor = "#FFEF4444",
                StrokeWidth = 3
            },
            new TextAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(20, 30),
                EndPoint = new SKPoint(200, 80),
                Text = "边界回退测试",
                FontSize = 24
            }
        ]);

        byte[] indented = MtifCodec.Serialize(trace, Limits);
        Assert.Contains("//", Encoding.UTF8.GetString(indented));

        // Force compact fallback by picking a limit one byte below indented output.
        byte[] compact = MtifCodec.Serialize(trace, Limits, indented.Length - 1);
        Assert.True(compact.Length < indented.Length);
        string compactText = Encoding.UTF8.GetString(compact);
        Assert.DoesNotContain("//", compactText);
        Assert.EndsWith("\n", compactText);

        // Exact compact boundary succeeds and round-trips cleanly.
        byte[] exactCompact = MtifCodec.Serialize(trace, Limits, compact.Length);
        Assert.Equal(compact, exactCompact);
        var roundTripped = MtifCodec.Deserialize(exactCompact, Limits);
        Assert.Equal(trace.Annotations.Select(a => a.Id), roundTripped.Annotations.Select(a => a.Id));
        var textItem = Assert.IsType<TextAnnotation>(roundTripped.Annotations[1]);
        Assert.Equal("边界回退测试", textItem.Text);

        // One byte smaller than compact rejects with MtifLimitException.
        Assert.Throws<MtifLimitException>(() => MtifCodec.Serialize(trace, Limits, compact.Length - 1));
    }

    [Theory]
    [InlineData("{\"\\uD800\":1}")]
    [InlineData("{\"format\":\"\\uD800\",\"version\":1,\"trace\":{}}")]
    [InlineData("{\"format\":\"lv6-remark.mtif\",\"version\":1,\"meta\":\"\\uDC00\",\"trace\":{}}")]
    public void Deserialize_RejectsInvalidUtf16SurrogateInEnvelopeAsJsonException(string json)
    {
        Assert.Throws<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(json), Limits));
    }

    [Theory]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    [InlineData("\\uDC00\\uD800")]
    public void Deserialize_RejectsInvalidUtf16SurrogateInTraceTextAsJsonException(string escapedSurrogate)
    {
        string raw = ExtractTraceJsonObject(CreateTrace(annotations:
        [
            new TextAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(100, 40), Text = "PLACEHOLDER" }
        ])).Replace("PLACEHOLDER", escapedSurrogate, StringComparison.Ordinal);
        string doc = $$"""{"format":"lv6-remark.mtif","version":1,"trace":{{raw}}}""";
        Assert.Throws<JsonException>(() => MtifCodec.Deserialize(Encoding.UTF8.GetBytes(doc), Limits));
    }

    [Fact]
    public void BoundedEnvelopeWriter_AbortsImmediatelyOnOverflow()
    {
        using var bounded = new MtifSerializer.BoundedEnvelopeWriter(maxBytes: 200, injectIndentedHeader: true);
        using var writer = new Utf8JsonWriter(bounded, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("format", MtifFormat.FormatId);
        writer.WritePropertyName("items");
        writer.WriteStartArray();

        int itemsWritten = 0;
        Assert.Throws<MtifSerializer.EnvelopeSizeExceededException>(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                writer.WriteStringValue(new string('a', 32));
                writer.Flush();
                itemsWritten++;
            }
        });

        Assert.True(bounded.Overflowed);
        Assert.True(bounded.WrittenBytes <= 200);
        Assert.True(itemsWritten < 20, $"Expected immediate abort well before 200 items, stopped at {itemsWritten}.");
    }

    [Fact]
    public void Serialize_LongTextOverflowingIndentedBudget_FallsBackToCompactWithoutHugeStaging()
    {
        var longText = new string('A', 20_000) + "中文\"\\\n\t";
        var trace = CreateTrace(annotations:
        [
            new TextAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(200, 60), Text = longText }
        ]);
        var serializer = new MtifSerializer(TraceCodec);

        byte[] compactBytes = serializer.Serialize(trace, Limits, maxFileBytes: int.MaxValue);
        string fullText = Encoding.UTF8.GetString(compactBytes);
        Assert.Contains("//", fullText, StringComparison.Ordinal);

        // Compute exact compact size using raw UTF-8 (no unnecessary \uXXXX escaping of Chinese chars).
        int compactLen = Encoding.UTF8.GetByteCount(
            "{\"format\":\"" + MtifFormat.FormatId + "\",\"version\":" + MtifFormat.CurrentVersion +
            ",\"trace\":" + Encoding.UTF8.GetString(TraceCodec.Serialize(trace, Limits)) + "}\n");
        byte[] probe = MtifCodec.Serialize(trace, Limits);
        Assert.True(probe.Length > compactLen);

        byte[] fallback = serializer.Serialize(trace, Limits, maxFileBytes: compactLen);
        Assert.True(fallback.Length <= compactLen);
        string fallbackText = Encoding.UTF8.GetString(fallback);
        Assert.DoesNotContain("\n  ", fallbackText, StringComparison.Ordinal);

        var roundTrip = MtifCodec.Deserialize(fallback, Limits);
        var roundTripText = Assert.IsType<TextAnnotation>(Assert.Single(roundTrip.Annotations));
        Assert.Equal(longText, roundTripText.Text);
    }

    private static string ExtractTraceJsonObject(AnnotationTrace trace) =>
        Encoding.UTF8.GetString(TraceCodec.Serialize(trace, Limits));
}
