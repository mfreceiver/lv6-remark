using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class ExportImageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedCompositeCannotCaptureAnotherDocumentOrRevision(bool switchDocument)
    {
        using var fixture = new PersistenceFixture();
        var gate = new DocumentOperationGate();
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        var blocker = gate.RunAsync(() => pending.Task, ct);
        var copy = gate.CaptureCompositeAsync(fixture.Host, fixture.Capture, ct);
        var old = fixture.Host.Active!;
        fixture.Host.Active = switchDocument ? old with { Id = Guid.NewGuid() } : old with { Revision = old.Revision + 1 };
        fixture.Capture.Snapshot = PersistenceFixture.Snapshot(fixture.Host.Active);
        pending.SetResult(true);
        await blocker;
        Assert.Null(await copy);
        Assert.Equal(0, fixture.Capture.Count);
    }

    [Theory]
    [InlineData(SaveFormat.Png, "png")]
    [InlineData(SaveFormat.Jpeg, "jpg")]
    [InlineData(SaveFormat.Tiff, "tif")]
    public async Task ExportUsesFlatPickerAndPreservesDirtySession(SaveFormat format, string extension)
    {
        using var fixture = new PersistenceFixture();
        var before = fixture.Host.Active!;
        string target = Path.Combine(fixture.Folder, "export." + extension);
        fixture.Dialogs.Targets.Enqueue(new SaveTarget(target, format));

        var outcome = await fixture.MakeSave().SaveAsync(new SaveRequest(before.Id, SaveIntent.ExportImage),
            TestContext.Current.CancellationToken);

        Assert.IsType<SaveOutcome.ExportedOnly>(outcome);
        Assert.True(fixture.Dialogs.FlatOnly);
        Assert.Equal(before, fixture.Host.Active);
        Assert.True(fixture.Host.Active!.IsDirty);
        Assert.Equal(fixture.SourceBytes, File.ReadAllBytes(fixture.Source));
        Assert.True(File.Exists(target));
        Assert.Equal(0, fixture.Dialogs.Upgrades);
    }

    [Fact]
    public async Task ExportRejectsProjectFormatEvenIfPickerReturnsIt()
    {
        using var fixture = new PersistenceFixture();
        fixture.Dialogs.Targets.Enqueue(new SaveTarget(fixture.Target, SaveFormat.Ftif));

        var outcome = await fixture.MakeSave().SaveAsync(new SaveRequest(fixture.Host.Active!.Id, SaveIntent.ExportImage),
            TestContext.Current.CancellationToken);

        Assert.IsType<SaveOutcome.Cancelled>(outcome);
        Assert.True(fixture.Dialogs.FlatOnly);
        Assert.Equal(1, fixture.Dialogs.ExtensionErrors);
        Assert.False(File.Exists(fixture.Target));
        Assert.True(fixture.Host.Active!.IsDirty);
    }
}
