using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class TraceHistoryTests
{
    private static readonly TraceCanvas Canvas = new(16, 16);
    private static readonly FtifLimits Limits = new();

    [Fact]
    public void RestoringPreviousIsOneUndoableEditAndPreservesSourceAndIds()
    {
        using var core = new EditorCore();
        core.LoadImage(new SKBitmap(16, 16));
        var originalPixels = core.SourceImage!.Bytes.ToArray();
        var first = new RectangleAnnotation { StartPoint = new(1, 1), EndPoint = new(5, 5) };
        var second = new EllipseAnnotation { StartPoint = new(2, 2), EndPoint = new(8, 8) };
        core.RestoreAnnotations([second]);
        var saved = TraceHistory.Attach(PersistenceFixture.Trace(16, 16, [second]),
            PersistenceFixture.Trace(16, 16, [first]), Canvas, Limits);
        var previous = TraceHistory.Previous(saved, Canvas, Limits);
        core.ImportAnnotations(previous.Annotations, core.Revision, historyLabel: "恢复上一版");
        Assert.Equal(first.Id, Assert.Single(core.Annotations).Id);
        Assert.Equal(originalPixels, core.SourceImage!.Bytes);
        core.Undo();
        Assert.Equal(second.Id, Assert.Single(core.Annotations).Id);
        core.Redo();
        Assert.Equal(first.Id, Assert.Single(core.Annotations).Id);
        Assert.Equal(originalPixels, core.SourceImage!.Bytes);
    }

    [Fact]
    public void DifferenceCountsChangesToExistingAnnotationContent()
    {
        var id = Guid.NewGuid();
        var old = new RectangleAnnotation { Id = id, StartPoint = new(1, 1), EndPoint = new(5, 5) };
        var updated = new RectangleAnnotation { Id = id, StartPoint = new(1, 1), EndPoint = new(9, 9) };
        var trace = PersistenceFixture.Serializer.Deserialize(PersistenceFixture.Trace(16, 16, [old]), Canvas, Limits);
        string summary = EditorView.DescribeHistory(trace, [updated], Limits);
        Assert.Contains("内容修改 1 项", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void OneGenerationSurvivesNoOpAndNeverGoesToMtif()
    {
        var first = PersistenceFixture.Trace(16, 16, []);
        var rectangle = new RectangleAnnotation();
        var second = PersistenceFixture.Trace(16, 16, [rectangle]);
        var third = PersistenceFixture.Trace(16, 16, [new EllipseAnnotation()]);
        var b = TraceHistory.Attach(second, first, Canvas, Limits);
        Assert.Empty(TraceHistory.Previous(b, Canvas, Limits).Annotations);
        var c = TraceHistory.Attach(third, b, Canvas, Limits);
        var same = TraceHistory.Attach(third, c, Canvas, Limits);
        var previous = TraceHistory.Previous(same, Canvas, Limits);
        Assert.Equal(rectangle.Id, Assert.Single(previous.Annotations).Id);
        Assert.Null(JsonNode.Parse(same.Span)!["previous"]!["previous"]);
        var current = PersistenceFixture.Serializer.Deserialize(same, Canvas, Limits);
        Assert.IsType<EllipseAnnotation>(Assert.Single(current.Annotations));
        var mtif = new MtifSerializer().Serialize(current, Limits);
        Assert.DoesNotContain("previous", Encoding.UTF8.GetString(mtif), StringComparison.Ordinal);
        Assert.DoesNotContain(rectangle.Id.ToString(), Encoding.UTF8.GetString(mtif), StringComparison.Ordinal);
        Assert.Equal(third, TraceHistory.Attach(third, b, Canvas, Limits with { MaxTraceBytes = third.Length }).ToArray());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"version\":99}")]
    [InlineData("{\"version\":1,\"annotations\":[]}")]
    public void BadHistoryCannotBlockCurrentTrace(string bad)
    {
        var bytes = PersistenceFixture.Trace(16, 16, [new RectangleAnnotation()]);
        var root = JsonNode.Parse(bytes)!;
        root["previous"] = JsonNode.Parse(bad);
        var damaged = Encoding.UTF8.GetBytes(root.ToJsonString());
        Assert.Single(PersistenceFixture.Serializer.Deserialize(damaged, Canvas, Limits).Annotations);
        Assert.ThrowsAny<JsonException>(() => TraceHistory.Previous(damaged, Canvas, Limits));
        Assert.Equal(bytes, TraceHistory.Attach(bytes, damaged, Canvas, Limits).ToArray());
    }

    [Fact]
    public async Task DesktopHistoryAdvancesOnlyAfterCommit()
    {
        using var fixture = new PersistenceFixture();
        fixture.InstallOldTarget(asActiveProject: true);
        var saved = new SavedTrace { Bytes = PersistenceFixture.Trace(16, 16, []) };
        var current = fixture.Capture.Snapshot!;
        fixture.Capture.Snapshot = current with { SavedTrace = saved };
        var request = new SaveRequest(current.SessionId, SaveIntent.Save);
        var ct = TestContext.Current.CancellationToken;
        var service = fixture.MakeSave(codec: new FtifCodec(Limits));
        fixture.Files.BeforeReplace = () => throw new IOException();
        Assert.IsType<SaveOutcome.Failed>(await service.SaveAsync(request, ct));
        Assert.Empty(PersistenceFixture.Serializer.Deserialize(saved.Bytes, Canvas, Limits).Annotations);
        fixture.Files.BeforeReplace = null;
        Assert.IsType<SaveOutcome.Committed>(await service.SaveAsync(request, ct));
        var (doc, _) = await BatchDocument.OpenAsync(fixture.Target, ct);
        Assert.Single(doc.Objects);
        Assert.Empty(BatchDocument.Previous(doc).Annotations);
        Assert.Equal(saved.Bytes.ToArray(), doc.OpeningTrace.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TraceHistoryClearRejectsChangesWhileQueued(int change)
    {
        using var fixture = new PersistenceFixture();
        var oldFile = fixture.InstallOldTarget(asActiveProject: true);
        var saved = new SavedTrace { Bytes = PersistenceFixture.Trace(16, 16, []) };
        var snapshot = fixture.Capture.Snapshot! with { SavedTrace = saved };
        fixture.Capture.Snapshot = snapshot;
        var service = fixture.MakeSave(codec: new FtifCodec(Limits));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = service.Gate.RunAsync(async () => { await release.Task; return true; }, CancellationToken.None);
        var request = new SaveRequest(snapshot.SessionId, SaveIntent.ClearHistory)
        {
            HistoryApproval = new HistoryClearApproval(snapshot.Revision, saved, saved.Bytes.ToArray())
        };
        var pending = service.SaveAsync(request, CancellationToken.None);
        if (change == 0)
        {
            fixture.Host.Active = fixture.Host.Active! with { Revision = snapshot.Revision + 1 };
            fixture.Capture.Snapshot = snapshot with { Revision = snapshot.Revision + 1 };
        }
        else if (change == 1)
            saved.Bytes = PersistenceFixture.Trace(16, 16, [new EllipseAnnotation()]);
        else
            fixture.Capture.Snapshot = snapshot with { SavedTrace = new SavedTrace { Bytes = saved.Bytes.ToArray() } };
        var expectedTrace = saved.Bytes.ToArray();
        release.SetResult();
        await held;
        Assert.IsType<SaveOutcome.Failed>(await pending);
        Assert.Equal(expectedTrace, saved.Bytes.ToArray());
        Assert.Equal(oldFile, await File.ReadAllBytesAsync(fixture.Target, TestContext.Current.CancellationToken));
        Assert.Equal(0, fixture.Host.Commits);
    }

    [Fact]
    public async Task ClearHistoryIsAppliedOnlyWhenSaveCommits()
    {
        using var fixture = new PersistenceFixture();
        fixture.InstallOldTarget(asActiveProject: true);
        var first = PersistenceFixture.Trace(16, 16, []);
        var second = PersistenceFixture.Trace(16, 16, [new RectangleAnnotation()]);
        var saved = new SavedTrace { Bytes = TraceHistory.Attach(second, first, Canvas, Limits) };
        var before = saved.Bytes.ToArray();
        var oldFile = await File.ReadAllBytesAsync(fixture.Target, TestContext.Current.CancellationToken);
        var current = fixture.Capture.Snapshot!;
        fixture.Capture.Snapshot = current with { SavedTrace = saved };
        var request = new SaveRequest(current.SessionId, SaveIntent.ClearHistory)
        {
            HistoryApproval = new HistoryClearApproval(current.Revision, saved, before)
        };
        var service = fixture.MakeSave(codec: new FtifCodec(Limits));
        fixture.Files.BeforeReplace = () => throw new IOException();
        Assert.IsType<SaveOutcome.Failed>(await service.SaveAsync(request, TestContext.Current.CancellationToken));
        Assert.Equal(before, saved.Bytes.ToArray());
        Assert.Equal(oldFile, await File.ReadAllBytesAsync(fixture.Target, TestContext.Current.CancellationToken));
        fixture.Files.BeforeReplace = null;
        Assert.IsType<SaveOutcome.Committed>(await service.SaveAsync(request, TestContext.Current.CancellationToken));
        var (doc, _) = await BatchDocument.OpenAsync(fixture.Target, TestContext.Current.CancellationToken);
        Assert.Throws<JsonException>(() => BatchDocument.Previous(doc));
        Assert.Equal(saved.Bytes.ToArray(), doc.OpeningTrace.ToArray());
    }
}
