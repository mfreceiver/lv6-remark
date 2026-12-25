using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>验证 v1 轨迹的对象类型、顺序及输入上限。</summary>
public sealed class TraceSerializerTests
{
    [Fact]
    public void Trace_NumberItalicRoundTripsAndDefaultsToFalse()
    {
        var json = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [new NumberAnnotation { IsItalic = true }]))!;
        var number = json["annotations"]![0]!.AsObject();
        Assert.True(number["isItalic"]!.GetValue<bool>());
        Assert.True(Assert.IsType<NumberAnnotation>(Assert.Single(Parse(json.ToJsonString()).Annotations)).IsItalic);

        number.Remove("isItalic");
        Assert.False(Assert.IsType<NumberAnnotation>(Assert.Single(Parse(json.ToJsonString()).Annotations)).IsItalic);
    }

    [Fact]
    public void Trace_LegacyBalloonTailDisabledStillShowsTail()
    {
        var balloon = new SpeechBalloonAnnotation { StartPoint = new(8, 8), EndPoint = new(44, 30) };
        var json = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [balloon]))!;
        json["annotations"]![0]!["tailEnabled"] = false;

        var loaded = Assert.IsType<SpeechBalloonAnnotation>(Assert.Single(Parse(json.ToJsonString()).Annotations));
        Assert.True(loaded.TailEnabled);
        Assert.True(loaded.TryGetTailPolygon(out _, out var tail, out _));
        Assert.Equal(balloon.GetDefaultTailPoint(), tail);

        var saved = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [loaded]))!;
        Assert.True(saved["annotations"]![0]!["tailEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public void Trace_BalloonDefaultsToFifteenAndRetainsExplicitLegacyRadius()
    {
        var balloon = new SpeechBalloonAnnotation { StartPoint = new(8, 8), EndPoint = new(44, 30) };
        var json = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [balloon]))!;
        var data = json["annotations"]![0]!.AsObject();
        Assert.Equal(15, data["cornerRadius"]!.GetValue<int>());

        data.Remove("cornerRadius");
        Assert.Equal(15, Assert.IsType<SpeechBalloonAnnotation>(Assert.Single(Parse(json.ToJsonString()).Annotations)).CornerRadius);

        data["cornerRadius"] = 4;
        var oldBalloon = Assert.IsType<SpeechBalloonAnnotation>(Assert.Single(Parse(json.ToJsonString()).Annotations));
        Assert.Equal(4, oldBalloon.CornerRadius);
        var saved = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [oldBalloon]))!;
        Assert.Equal(4, saved["annotations"]![0]!["cornerRadius"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(10f)]
    [InlineData(8f)]
    public void Trace_LegacyMagnifyAmountRetainsSamplingAndRoundTrips(float amount)
    {
        using var magnifier = new MagnifyAnnotation { Amount = amount, EndPoint = new(32, 24) };
        var trace = PersistenceFixture.Trace(60, 40, [magnifier]);
        using var parsed = Assert.IsType<MagnifyAnnotation>(Assert.Single(Parse(Encoding.UTF8.GetString(trace)).Annotations));
        Assert.Equal(amount, parsed.Amount);
        Assert.Equal(amount, parsed.Zoom);
        var saved = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [parsed]))!;
        Assert.Equal(amount, saved["annotations"]![0]!["amount"]!.GetValue<float>());
    }

    [Theory]
    [InlineData("Text")]
    [InlineData("SpeechBalloon")]
    public void Trace_FontFamilyAndItalicRoundTripAndMissingFontDefaultsToSimHei(string type)
    {
        const string family = "Microsoft YaHei";
        Annotation annotation = type == "Text" ? new TextAnnotation() : new SpeechBalloonAnnotation();
        var json = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [annotation]))!;
        var data = json["annotations"]![0]!.AsObject();
        Assert.Equal("SimHei", data["fontFamily"]!.GetValue<string>());

        data.Remove("fontFamily");
        Assert.Equal("SimHei", ReadFamily(Assert.Single(Parse(json.ToJsonString()).Annotations)));

        data["fontFamily"] = family;
        data["isItalic"] = true;
        var loaded = Assert.Single(Parse(json.ToJsonString()).Annotations);
        Assert.Equal(family, ReadFamily(loaded));
        var saved = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [loaded]))!["annotations"]![0]!;
        Assert.Equal(family, saved["fontFamily"]!.GetValue<string>());
        Assert.True(saved["isItalic"]!.GetValue<bool>());

        static string ReadFamily(Annotation loaded) => loaded switch
        {
            TextAnnotation text => text.FontFamily,
            SpeechBalloonAnnotation balloon => balloon.FontFamily,
            _ => throw new ArgumentOutOfRangeException(nameof(loaded))
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MagnifySourcePointRoundTripsAndOldTraceUsesDisplayCenter(bool legacy)
    {
        using var mag = new MagnifyAnnotation
        {
            StartPoint = new(8, 24),
            EndPoint = new(48, 4),
            SourcePoint = new(0, 0),
            IsEllipse = true
        };
        var node = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [mag]))!;
        var annotation = node["annotations"]![0]!.AsObject();
        Assert.Equal("Magnify", annotation["$type"]!.GetValue<string>());
        Assert.Equal(0f, annotation["sourcePoint"]!["x"]!.GetValue<float>());
        Assert.Equal(0f, annotation["sourcePoint"]!["y"]!.GetValue<float>());
        if (legacy)
        {
            Assert.True(annotation.Remove("sourcePoint"));
            node["app"] = "lv6-remark 0.1.0";
        }

        using var restored = Assert.IsType<MagnifyAnnotation>(Assert.Single(Parse(node.ToJsonString()).Annotations));
        Assert.Equal(mag.Id, restored.Id);
        Assert.True(restored.IsEllipse);
        Assert.Equal(legacy ? new SKPoint(28, 14) : mag.SourcePoint, restored.SourcePoint);
    }

    [Theory]
    [InlineData("1000000010", "y")]
    [InlineData("-1000000010", "x")]
    [InlineData("\"NaN\"", "x")]
    [InlineData("\"Infinity\"", "y")]
    public void MagnifyRejectsInvalidSourcePoint(string value, string axis)
    {
        using var magnify = new MagnifyAnnotation();
        var trace = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [magnify]))!;
        trace["annotations"]![0]!["sourcePoint"]![axis] = JsonNode.Parse(value);
        Assert.Throws<JsonException>(() => Parse(trace.ToJsonString()));

        magnify.SourcePoint = new SKPoint(float.NaN, 0);
        Assert.Throws<JsonException>(() => PersistenceFixture.Trace(60, 40, [magnify]));
    }

    [Theory]
    [InlineData(0f, false, "0")]
    [InlineData(11f, false, "11")]
    [InlineData(float.NaN, false, "\"NaN\"")]
    [InlineData(2f, true, "2")]
    public void MagnifyRejectsInvalidAmountOrFreehand(float amount, bool freehand, string jsonAmount)
    {
        using var magnify = new MagnifyAnnotation { Amount = amount, IsFreehand = freehand };
        Assert.Throws<JsonException>(() => PersistenceFixture.Trace(60, 40, [magnify]));

        using var valid = new MagnifyAnnotation();
        string trace = Encoding.UTF8.GetString(PersistenceFixture.Trace(60, 40, [valid]));
        var node = JsonNode.Parse(trace)!;
        var annotation = node["annotations"]![0]!.AsObject();
        annotation["amount"] = JsonNode.Parse(jsonAmount);
        annotation["isFreehand"] = freehand;
        Assert.Throws<JsonException>(() => Parse(node.ToJsonString()));
    }

    [Theory]
    [InlineData("color")]
    [InlineData("padding")]
    [InlineData("border")]
    public void SerializeRefusesInvalidTextBackground(string field)
    {
        var text = new TextAnnotation();
        switch (field)
        {
            case "color": text.BackgroundColor = "#invalid"; break;
            case "padding": text.BackgroundPadding = -1; break;
            case "border": text.BackgroundBorderWidth = float.NaN; break;
        }
        Assert.Throws<JsonException>(() => PersistenceFixture.Trace(60, 40, [text]));
    }

    [Fact]
    public void Trace_11TypesAndEnvelope_RoundTrip()
    {
        Annotation[] source =
        [
            new RectangleAnnotation { CornerRadius = 11 }, new EllipseAnnotation(),
            new ArrowAnnotation { CurvePoint = new SKPoint(9, 4), CurvePointActivated = true },
            new TextAnnotation { Text = "批注", FontFamily = "SimHei", IsBold = true },
            new LineAnnotation { CurvePoint = new SKPoint(3, 10), CurvePointActivated = true },
            new HighlightAnnotation(), new FreehandAnnotation { Points = [new SKPoint(10.5f, 20.25f), new SKPoint(15, 17)] },
            new SpeechBalloonAnnotation { Text = "气泡", TailPoint = new SKPoint(2, 8), TailPointInitialized = true },
            new BlurAnnotation { Amount = 14 }, new PixelateAnnotation { Amount = 19, IsEllipse = true },
            new NumberAnnotation { Number = 3 }
        ];
        for (int i = 0; i < source.Length; i++)
        {
            source[i].StartPoint = new SKPoint(i, i + 0.5f);
            source[i].EndPoint = new SKPoint(i + 10, i + 12);
            source[i].ZIndex = -i;
            source[i].IsSelected = true;
        }

        var bytes = PersistenceFixture.Trace(60, 40, source);
        var json = JsonNode.Parse(bytes)!.AsObject();
        Assert.Equal(new[] { "version", "app", "createdAt", "modifiedAt", "source", "canvas", "annotations" }, json.Select(pair => pair.Key));
        var annotated = json["annotations"]!.AsArray();
        Assert.Equal(new[] { "Rectangle", "Ellipse", "Arrow", "Text", "Line", "Highlight", "Freehand", "SpeechBalloon", "Blur", "Pixelate", "Number" },
            annotated.Select(item => item!["$type"]!.GetValue<string>()));
        Assert.All(annotated, item => Assert.Null(item!["isSelected"]));
        Assert.Null(annotated[^1]!["radius"]);
        annotated[0]!["toolType"] = "arrow";
        var trace = Parse(json.ToJsonString());

        Assert.Equal(source.Select(annotation => annotation.Id), trace.Annotations.Select(annotation => annotation.Id));
        Assert.Equal(source.Select(annotation => annotation.StartPoint), trace.Annotations.Select(annotation => annotation.StartPoint));
        Assert.All(trace.Annotations, annotation =>
        {
            Assert.Equal(0, annotation.ZIndex);
            Assert.False(annotation.IsSelected);
        });
        Assert.Equal(TimeSpan.FromHours(8), trace.Header.CreatedAt.Offset);
        Assert.Equal(EditorTool.Rectangle, trace.Annotations[0].ToolType);
        Assert.Equal("批注", Assert.IsType<TextAnnotation>(trace.Annotations[3]).Text);
        Assert.Equal(new SKPoint(10.5f, 20.25f), Assert.IsType<FreehandAnnotation>(trace.Annotations[6]).Points[0]);
        Assert.Equal(19, Assert.IsType<PixelateAnnotation>(trace.Annotations[9]).Amount);
        Assert.Equal(3, Assert.IsType<NumberAnnotation>(trace.Annotations[10]).Number);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("version")]
    [InlineData("missing id")]
    [InlineData("repeated id key")]
    [InlineData("duplicate id")]
    [InlineData("bad color")]
    [InlineData("bad point")]
    [InlineData("overflow number")]
    [InlineData("duplicate number")]
    [InlineData("duplicate type")]
    public void Trace_InvalidAndUnsupportedAreDistinct(string fault)
    {
        var node = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [new NumberAnnotation()]))!;
        var objects = node["annotations"]!.AsArray();
        var annotation = objects[0]!.AsObject();
        string? raw = null;
        switch (fault)
        {
            case "unknown": annotation["$type"] = "FutureAnnotation"; break;
            case "version": node["version"] = 2; break;
            case "missing id": annotation.Remove("id"); break;
            case "repeated id key": raw = node.ToJsonString().Replace("\"id\":", $"\"id\":\"{Guid.NewGuid()}\",\"id\":"); break;
            case "duplicate id": objects.Add(annotation.DeepClone()); break;
            case "bad color": annotation["strokeColor"] = "#none"; break;
            case "bad point": annotation["startPoint"]!["x"] = 1e99; break;
            case "overflow number": annotation["number"] = int.MaxValue; break;
            case "duplicate number":
                var duplicate = annotation.DeepClone();
                duplicate["id"] = Guid.NewGuid().ToString();
                objects.Add(duplicate);
                break;
            case "duplicate type": raw = node.ToJsonString().Replace("\"$type\":", "\"$type\":\"Number\",\"$type\":"); break;
        }

        raw ??= node.ToJsonString();
        if (fault is "unknown" or "version")
        {
            var unsupported = Assert.Throws<TraceCompatibilityException>(() => Parse(raw));
            Assert.Equal(fault == "unknown" ? "FutureAnnotation" : null, unsupported.Discriminator);
            Assert.Equal(fault == "version" ? 2 : null, unsupported.Version);
        }
        else
        {
            Assert.Throws<JsonException>(() => Parse(raw));
        }
    }

    [Theory]
    [InlineData(true, "标注标识重复")]
    [InlineData(false, "标注标识缺失")]
    public void SerializeStillRejectsMissingOrDuplicateIds(bool duplicate, string reason)
    {
        var first = new RectangleAnnotation();
        var second = new EllipseAnnotation { Id = duplicate ? first.Id : Guid.Empty };

        var error = Assert.Throws<JsonException>(() => PersistenceFixture.Trace(60, 40, [first, second]));
        Assert.Contains("标注 2（椭圆）", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void Trace_MissingTextDefaultsAndLimits()
    {
        var empty = Parse(Encoding.UTF8.GetString(PersistenceFixture.Trace(60, 40, [])));
        Assert.Empty(empty.Annotations);

        var node = JsonNode.Parse(PersistenceFixture.Trace(60, 40, [new TextAnnotation()]))!;
        var text = node["annotations"]![0]!.AsObject();
        text.Remove("fontSize");
        text.Remove("fontFamily");
        text.Remove("fillColor");
        var loaded = Assert.IsType<TextAnnotation>(Assert.Single(Parse(node.ToJsonString()).Annotations));
        var defaults = new TextAnnotation();
        Assert.Equal(defaults.FontSize, loaded.FontSize);
        Assert.Equal(defaults.FontFamily, loaded.FontFamily);
        Assert.Equal(defaults.FillColor, loaded.FillColor);

        var bytes = PersistenceFixture.Trace(60, 40, [new FreehandAnnotation { Points = [new SKPoint(1, 2), new SKPoint(4, 5)] }]);
        var serializer = PersistenceFixture.Serializer;
        var canvas = new TraceCanvas(60, 40);
        Assert.Throws<JsonException>(() => serializer.Deserialize(bytes, canvas, new FtifLimits(MaxTraceBytes: bytes.Length - 1)));
        Assert.Throws<JsonException>(() => serializer.Deserialize(bytes, canvas, new FtifLimits(MaxPoints: 1)));
        Assert.Throws<JsonException>(() => serializer.Deserialize(bytes, canvas, new FtifLimits(MaxAnnotations: 0)));
        Assert.Throws<JsonException>(() => serializer.Deserialize(bytes, new TraceCanvas(59, 40), new FtifLimits()));
    }

    [Fact]
    public void Trace_CompressedOver64KiB_RoundTrip()
    {
        var random = new Random(333);
        var source = new FreehandAnnotation
        {
            Points = Enumerable.Range(0, 20_000)
                .Select(_ => new SKPoint(random.NextSingle() * 4_000, random.NextSingle() * 3_000))
                .ToList()
        };

        byte[] bytes = PersistenceFixture.Trace(4_000, 3_000, [source]);
        using var packed = new MemoryStream();
        using (var compression = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            compression.Write(bytes);
        Assert.True(packed.Length > 65_536);

        packed.Position = 0;
        using var decompression = new DeflateStream(packed, CompressionMode.Decompress);
        using var unpacked = new MemoryStream();
        decompression.CopyTo(unpacked);
        var value = PersistenceFixture.Serializer.Deserialize(unpacked.ToArray(), new TraceCanvas(4_000, 3_000), new FtifLimits());
        Assert.Equal(source.Points, Assert.IsType<FreehandAnnotation>(Assert.Single(value.Annotations)).Points);
    }

    private static AnnotationTrace Parse(string json) =>
        PersistenceFixture.Serializer.Deserialize(Encoding.UTF8.GetBytes(json), new TraceCanvas(60, 40), new FtifLimits());
}
