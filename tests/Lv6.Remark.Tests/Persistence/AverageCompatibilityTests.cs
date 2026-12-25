using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Browser;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tiff;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class AverageCompatibilityTests
{
    private static readonly FtifLimits Limits = new();
    private static readonly TraceCanvas Canvas = new(16, 16);

    [Fact]
    public void LegacyTraceUnchangedAndAverageMigratesAsAnEffect()
    {
        var serializer = new TraceSerializer();
        var original = PersistenceFixture.Trace(16, 16, [new RectangleAnnotation()]);
        var old = serializer.Deserialize(original, Canvas, Limits);
        Assert.Equal(original, BatchDocument.Serialize(old, PersistenceFixture.Pixels));
        Assert.Null(JsonNode.Parse(original)!["fallbacks"]);
        using var average = new AverageAnnotation { StartPoint = new(0, 0), EndPoint = new(8, 8) };
        var trace = new AnnotationTrace(old.Header, [average]);
        var bytes = BatchDocument.Serialize(trace, PersistenceFixture.Pixels);
        var json = JsonNode.Parse(bytes)!;
        Assert.Equal("Average", json["annotations"]![0]!["$type"]!.GetValue<string>());
        var replacement = json["fallbacks"]![0]!;
        Assert.Equal("Rectangle", replacement["$type"]!.GetValue<string>());
        Assert.Equal(average.Id, replacement["id"]!.GetValue<Guid>());
        var mtif = new MtifSerializer();
        var migrated = mtif.Deserialize(mtif.Serialize(serializer.Deserialize(bytes, Canvas, Limits), Limits), Limits);
        Assert.Equal(average.Id, Assert.IsType<AverageAnnotation>(Assert.Single(migrated.Annotations)).Id);
        json["annotations"]![0]!["$type"] = "Future";
        byte[] unknown = Encoding.UTF8.GetBytes(json.ToJsonString());
        Assert.Throws<TraceCompatibilityException>(() => serializer.Deserialize(unknown, Canvas, Limits));
        var display = TraceFallbacks.ReadForDisplay(unknown, Canvas, serializer, Limits);
        Assert.Equal(average.Id, Assert.IsType<RectangleAnnotation>(Assert.Single(display.Annotations)).Id);
        replacement["id"] = Guid.NewGuid();
        Assert.Throws<JsonException>(() => TraceFallbacks.ReadForDisplay(
            Encoding.UTF8.GetBytes(json.ToJsonString()), Canvas, serializer, Limits));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FutureTypeUsesVerifiedCompositeOrReadOnlyReplacementAcrossHosts(bool damage)
    {
        var ct = TestContext.Current.CancellationToken;
        using var files = new BrowserTestFiles();
        byte[] data = ProjectRecoveryTests.CreateProject(ct, changeTrace: raw =>
        {
            var json = JsonNode.Parse(raw)!;
            var item = json["annotations"]![0]!;
            var fallback = item.DeepClone();
            fallback["fillColor"] = "#FF00FF00";
            fallback["strokeWidth"] = 0;
            fallback["cornerRadius"] = 0;
            fallback["startPoint"] = new JsonObject { ["x"] = 0, ["y"] = 0 };
            fallback["endPoint"] = new JsonObject { ["x"] = 16, ["y"] = 16 };
            json["fallbacks"] = new JsonArray(fallback);
            item["$type"] = "FutureShape";
            return json.ToJsonString();
        });
        if (damage)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(data, 273), 1);
            int offsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(data, 330));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offsets + 4), uint.MaxValue);
        }
        string path = files.Add("未来类型.ftif", data);
        var importer = new ImageImportDispatcher(new FtifCodec(Limits), new TraceSerializer(), Limits);
        var editor = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(path, ImportPurpose.Edit), ct));
        var preview = Assert.IsType<DisplayImage>(await importer.OpenAsync(new(path, ImportPurpose.Preview), ct));
        var batch = await BatchDocument.OpenAsync(path, ct);
        Assert.True(editor.FlatReadOnly);
        Assert.True(batch.Document.FlatReadOnly);
        Assert.Empty(editor.Objects);
        Assert.Equal(editor.BaseOrFlat.ComputeSha256(), batch.Composite!.ComputeSha256());
        Assert.Equal(editor.BaseOrFlat.ComputeSha256(), preview.Pixels.ComputeSha256());
        byte[] expected = damage ? [0, 255, 0] : [255, 0, 0];
        Assert.Equal(expected, preview.Pixels.GetRow(8).Slice(24, 3).ToArray());
        Assert.Equal(data, File.ReadAllBytes(path));
    }
}
