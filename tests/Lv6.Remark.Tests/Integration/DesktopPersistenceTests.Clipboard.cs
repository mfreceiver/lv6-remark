using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tests.Snapshots;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    private static readonly string[] ReservedPublicationOrder =
        ["published", "counted", "closing", "closed", "reservedUntilClosed", "released"];
    private enum CutCompletionResult { Cleared, Replaced, Failed }
    private sealed class TransferBoard(string source, TransferMode mode = TransferMode.Copy, uint sequence = 9, string? second = null)
        : IExternalTransferPlatform
    {
        internal bool ReadOnUi;
        internal bool UsedCommitCallback;
        internal int Clears;
        public bool IsRightButtonDown() => false;
        public uint ClipboardSequence { get; set; } = sequence;
        public ClipboardTransferState ReadClipboardState()
        {
            ReadOnUi = Dispatcher.UIThread.CheckAccess();
            return new(mode, ClipboardSequence, second == null ? [source] : [source, second]);
        }
        public void CommitCopy(uint expected, Action commit)
        {
            UsedCommitCallback = true;
            commit();
        }
        public CutCompletionResult CompleteCut(uint expected, nint owner)
        {
            Assert.Equal(ClipboardSequence, expected);
            Clears++;
            return CutCompletionResult.Cleared;
        }
    }

    private sealed class PauseTransfer(string phase) : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        internal Task Entered => _entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        internal void Reach(string stage)
        {
            if (phase == stage && _entered.TrySetResult() &&
                !_release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))
                throw new TimeoutException(stage);
        }
        internal void Release() => _release.Set();
        public void Dispose() => _release.Dispose();
    }

    [AvaloniaTheory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("directory")]
    [InlineData("alias")]
    public async Task ClipboardRejectsLateReplacement(string kind)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string target = Path.Combine(folder, "a.png");
        string replacement = app.WriteRaster("b.png", true);
        string alias = Path.Combine(app.Root, "link.png");
        var session = new ImageSessionService();
        if (kind == "alias")
        {
            File.CreateSymbolicLink(alias, replacement);
            session.BeginOpen(alias);
        }
        if (kind == "target") File.WriteAllText(target, "A");
        string copyTarget = Path.Combine(folder, "a - 副本.png");
        var service = new BrowserTransferService(copy: async (input, output, ct) =>
        {
            await input.CopyToAsync(output, ct);
            if (kind == "source") File.Move(replacement, source, true);
        })
        {
            OnStage = stage =>
            {
                if (stage != "protection") return;
                switch (kind)
                {
                    case "alias": File.Delete(alias); File.CreateSymbolicLink(alias, target); break;
                    case "directory": Directory.Move(folder, folder + ".old"); Directory.CreateDirectory(folder); break;
                    case "target": File.Move(replacement, copyTarget, true); break;
                }
            }
        };
        using var directory = BrowserTransferDirectory.Open(folder);
        var result = await service.ExecuteWindowAsync([new(source)], directory,
            TransferMode.Copy, session, new TransferBoard(source),
            null, _ => Task.FromResult(TransferConflictChoice.KeepBoth), app.Ct);
        Assert.Empty(result.Written);
        Assert.Single(result.Skipped);
        Assert.True(File.Exists(source));
        if (kind == "target")
        {
            Assert.Equal("A", File.ReadAllText(target));
            Assert.True(File.Exists(copyTarget));
        }
        else Assert.False(File.Exists(target));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClipboardMoveRejectsWhetherTargetExists(bool missing)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        byte[] original = File.ReadAllBytes(source);
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string target = Path.Combine(folder, "a.png");
        if (!missing) File.WriteAllBytes(target, [7]);
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], folder, TransferMode.Move, _ => false,
            _ => throw new InvalidOperationException(), app.Ct);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.False(result.AllSucceeded);
        if (missing) Assert.False(File.Exists(target));
        else Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(target));
    }

    [AvaloniaFact]
    public async Task ClipboardSlowCopyKeepsSessionLockFree()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        using var folder = BrowserTransferDirectory.Open(Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName);
        using var pause = new PauseTransfer("copy");
        var session = new ImageSessionService();
        var service = new BrowserTransferService(copy: async (input, output, ct) =>
        {
            pause.Reach("copy");
            await input.CopyToAsync(output, ct);
        });
        var pending = service.ExecuteWindowAsync([new(source)], folder, TransferMode.Copy, session,
            new TransferBoard(source, TransferMode.Copy), null, _ => throw new InvalidOperationException(), app.Ct);
        try
        {
            await pause.Entered;
            Assert.True(session.TransferGate.TryEnter());
            session.TransferGate.Exit();
        }
        finally { pause.Release(); await pending; }
        Assert.True(File.Exists(source));
        Assert.Single(Directory.GetFiles(folder.DisplayPath));
    }

    [AvaloniaTheory]
    [InlineData(0u)]
    [InlineData(9u)]
    public async Task ClipboardReadAndCommitStayOutsideUiAndClipboard(uint sequence)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        var board = new TransferBoard(source, TransferMode.Copy, sequence);
        await app.StartAsync(null);
        app.Browser.TransferPlatform = board;
        await app.Browser.PasteFilesAsync();
        Assert.False(board.UsedCommitCallback);
        Assert.False(board.ReadOnUi);
        Assert.Equal(2, Directory.GetFiles(app.Root, "*.png").Length);
    }

    [AvaloniaFact]
    public async Task ClipboardExitDrainsTemporary()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(folder, app.Ct));
        app.Browser.TransferPlatform = new TransferBoard(source);
        using var pause = new PauseTransfer("writing");
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Browser.TransferService = new((_, _) => false, copy: (_, output, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            output.WriteByte(1);
            pause.Reach("writing");
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        var pending = app.Browser.PasteFilesAsync();
        await pause.Entered;
        var exit = app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(app.Exited);
            Assert.False(exit.IsCompleted);
            Assert.Single(Directory.GetFiles(folder, "*.tmp"));
        }
        finally { pause.Release(); await pending; await exit; }
        Assert.True(app.Exited);
        Assert.Empty(Directory.GetFiles(folder));
        Assert.True(File.Exists(source));
    }

    [AvaloniaFact]
    public async Task ClipboardReturnDuringSecondMoveRefreshesTwice()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string opened = app.WriteRaster("to/opened.png");
        string first = app.WriteRaster("a.png");
        string second = app.WriteRaster("b.png");
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(folder, app.Ct));
        long initial = app.Browser.Generation;
        var board = new TransferBoard(first, second: second);
        app.Browser.TransferPlatform = board;
        using var pause = new PauseTransfer("commit");
        int count = 0;
        app.Browser.TransferService = new()
        {
            OnStage = stage => { if (stage == "commit" && ++count == 2) pause.Reach(stage); }
        };
        long resumed;
        var pending = app.Browser.PasteFilesAsync();
        try
        {
            await pause.Entered;
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(Path.Combine(folder, "a.png")));
            Assert.True(File.Exists(second));
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, opened);
            await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
            resumed = app.Browser.Generation;
            Assert.True(resumed > initial);
            Assert.Equal(opened, app.Browser.SelectedPath);
        }
        finally { pause.Release(); await pending; }
        Assert.True(app.Browser.Generation > resumed);
        Assert.Equal(opened, app.Browser.SelectedPath);
        Assert.True(File.Exists(second));
        Assert.True(File.Exists(Path.Combine(folder, "b.png")));
        Assert.Equal(0, board.Clears);
        Assert.NotNull(app.Browser.Toast.Current);
    }

    [AvaloniaFact]
    public async Task ClipboardEditorReturnRefreshes()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string opened = app.WriteRaster("to/opened.png");
        string source = app.WriteRaster("a.png");
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(folder, app.Ct));
        long generation = app.Browser.Generation;
        app.Browser.TransferPlatform = new TransferBoard(source);
        using var pause = new PauseTransfer("commit");
        app.Browser.TransferService = new((_, _) => false) { OnStage = pause.Reach };
        var pending = app.Browser.PasteFilesAsync();
        try
        {
            await pause.Entered;
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, opened);
            Assert.False(app.Browser.IsVisible);
        }
        finally { pause.Release(); await pending; }
        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.True(app.Browser.Generation > generation);
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(Path.Combine(folder, "a.png")));
        Assert.Equal(0, ((TransferBoard)app.Browser.TransferPlatform).Clears);
        Assert.NotNull(app.Browser.Toast.Current);
    }

    [AvaloniaFact]
    public async Task ClipboardEditorDefersConflict()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string opened = app.WriteRaster("to/opened.png");
        string source = app.WriteRaster("a.png");
        app.WriteRaster("to/a.png", true);
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(folder, app.Ct));
        app.Browser.TransferPlatform = new TransferBoard(source);
        using var pause = new PauseTransfer("conflict");
        app.Browser.TransferService = new() { OnStage = pause.Reach };
        var pending = app.Browser.PasteFilesAsync();
        try
        {
            await pause.Entered;
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, opened);
            pause.Release();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Empty(app.Browser.OwnedWindows);
            await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
            var dialog = await WaitForDialogAsync(app.Browser, Strings.BatchConversion_ConflictTitle, app.Ct);
            dialog.Close();
        }
        finally { pause.Release(); await app.Windows.EnqueueAsync(NavigationReason.Exit, null); await pending; }
        Assert.True(File.Exists(source));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClipboardRejectedCutSurvivesOwnerLeaving(bool close)
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string source = app.WriteRaster("a.png");
        byte[] original = File.ReadAllBytes(source);
        var board = new TransferBoard(source, mode: TransferMode.Move);
        var window = new BrowserWindow(new ImageSessionService(), null) { TransferPlatform = board };
        window.Show();
        try
        {
            Assert.True(await window.OpenFolderAsync(folder, app.Ct));
            await window.PasteFilesAsync();
            if (close) window.Close(); else window.Hide();
            Assert.False(window.IsVisible);
            Assert.Equal(original, File.ReadAllBytes(source));
            Assert.Empty(Directory.GetFiles(folder));
            Assert.Equal(0, board.Clears);
        }
        finally { if (!close || window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClipboardOpeningPublishedTargetDoesNotBlockSourceRemoval()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string path = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        using var folder = BrowserTransferDirectory.Open(path);
        string target = Path.Combine(path, "a.png");
        var session = new ImageSessionService();
        var service = new BrowserTransferService((_, _) => false);
        var result = await service.ExecuteWindowAsync([new(source)], folder, TransferMode.Move, session,
            new TransferBoard(source, mode: TransferMode.Move), null, _ => throw new InvalidOperationException(), app.Ct);
        Assert.Empty(result.Completed);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.False(File.Exists(target));
        Assert.True(File.Exists(source));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClipboardExistingTargetSurvivesFailedPublishWithoutBackup(bool occupied)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string path = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string target = Path.Combine(path, "a.png");
        string copyTarget = Path.Combine(path, "a - 副本.png");
        File.WriteAllText(target, "A");
        var service = new BrowserTransferService
        {
            OnStage = stage =>
            {
                if (stage != "commit") return;
                if (occupied) File.WriteAllText(copyTarget, "B");
                else throw new IOException("publish");
            }
        };
        var result = await service.ExecuteAsync([new(source)], path, TransferMode.Copy, _ => false,
            _ => Task.FromResult(TransferConflictChoice.KeepBoth), app.Ct);
        Assert.Single(result.Skipped);
        Assert.True(File.Exists(source));
        Assert.Equal("A", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(path, "*.bak"));
        if (occupied) Assert.Equal("B", File.ReadAllText(copyTarget));
        else Assert.Single(Directory.GetFiles(path));
    }

    [AvaloniaFact]
    public async Task ClipboardHiddenOwnerReportsPartialCopyOnResume()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string first = app.WriteRaster("a.png");
        string second = app.WriteRaster("b.png");
        var session = new ImageSessionService();
        using var pause = new PauseTransfer("commit");
        int count = 0;
        var window = new BrowserWindow(session, null)
        {
            TransferPlatform = new TransferBoard(first, second: second),
            TransferService = new((_, _) => false) { OnStage = stage => { if (stage == "commit" && ++count == 2) pause.Reach(stage); } }
        };
        window.Show();
        try
        {
            Assert.True(await window.OpenFolderAsync(folder, app.Ct));
            var pending = window.PasteFilesAsync();
            try
            {
                await pause.Entered;
                window.SuspendBrowsing();
                window.Hide();
            }
            finally { pause.Release(); await pending; }
            Assert.Null(window.Toast.Current);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe()
            {
                if (session.Folder.Files.Count > 0) refreshed.TrySetResult();
            }
            session.Changed += Observe;
            try
            {
                window.Show();
                window.ResumeBrowsing();
                Assert.NotNull(window.Toast.Current);
                await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            }
            finally { session.Changed -= Observe; }
            Assert.Equal(Path.Combine(folder, "a.png"), Assert.Single(session.Folder.Files).Path);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClipboardDropHoverResolvesIdentityOffUi()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string source = app.WriteRaster("a.png");
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(folder, app.Ct));
        var inspected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Browser.TransferService = new((_, _) =>
        {
            inspected.TrySetResult(Dispatcher.UIThread.CheckAccess());
            return true;
        });
        var surface = app.Browser.FindControl<Border>("PreviewStage")!;
        using var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile((await app.Browser.StorageProvider.TryGetFileFromPathAsync(source))!));
        app.Browser.UpdateLayout();
        SnapshotAssert.Settle(app.Browser);
        var point = new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 3);
        var over = new DragEventArgs(DragDrop.DragOverEvent, data, surface, point, KeyModifiers.None)
        { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
        surface.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Copy, over.DragEffects);
        Assert.False(await inspected.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct));
    }

    [AvaloniaFact]
    public async Task ClipboardMoveRetryRejectsBeforeWritingOrDeleting()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string source = app.WriteRaster("a.png");
        byte[] original = File.ReadAllBytes(source);
        var service = new BrowserTransferService();
        for (int i = 0; i < 2; i++)
        {
            var result = await service.ExecuteAsync([new(source)], folder, TransferMode.Move, _ => false,
                _ => throw new InvalidOperationException(), app.Ct);
            Assert.Empty(result.Written);
            Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        }
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(folder));
    }

    [AvaloniaFact]
    public async Task ClipboardDoesNotPublishOrDeleteSubstitutedTemporary()
    {
        await using var app = new DesktopFixture();
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string source = app.WriteRaster("a.png");
        string replacement = app.WriteRaster("other.png", true);
        string temp = "";
        var service = new BrowserTransferService
        {
            OnStage = stage =>
            {
                if (stage != "commit") return;
                temp = Assert.Single(Directory.GetFiles(folder, "*.tmp"));
                File.Move(replacement, temp, true);
            }
        };
        var result = await service.ExecuteAsync([new(source)], folder, TransferMode.Copy, _ => false,
            _ => throw new InvalidOperationException(), app.Ct);
        Assert.Empty(result.Written);
        Assert.True(File.Exists(temp));
        Assert.False(File.Exists(Path.Combine(folder, "a.png")));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClipboardOpenWaitsForPublicationOrRecovery(bool fail)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        using var directory = BrowserTransferDirectory.Open(folder);
        string target = Path.Combine(folder, "a.png");
        File.WriteAllText(target, "original");
        var session = new ImageSessionService();
        using var pause = new PauseTransfer("reserved");
        var service = new BrowserTransferService
        {
            OnStage = stage =>
            {
                if (stage == "reserved")
                {
                    pause.Reach("reserved");
                    if (fail) throw new IOException("publish");
                }
            }
        };
        string copyTarget = Path.Combine(folder, "a - 副本.png");
        var move = service.ExecuteWindowAsync([new(source)], directory, TransferMode.Copy, session,
            new TransferBoard(source), null, _ => Task.FromResult(TransferConflictChoice.KeepBoth), app.Ct);
        try
        {
            await pause.Entered;
            await AssertReservedAsync(session, copyTarget, app.Ct);
            Assert.False(File.Exists(copyTarget));
            Assert.True(File.Exists(target));
        }
        finally { pause.Release(); await move; }
        await session.BeginOpenAsync(copyTarget, app.Ct).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.Equal(copyTarget, session.PendingOpenPath);
        Assert.True(File.Exists(source));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Equal(fail ? 1 : 2, Directory.GetFiles(folder).Length);
    }

    [AvaloniaFact]
    public async Task ClipboardDrainTimeoutKeepsOwnerAndAllowsRetry()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        await app.StartAsync(null);
        app.Browser.TransferPlatform = new TransferBoard(source, TransferMode.Copy);
        using var pause = new PauseTransfer("commit");
        app.Browser.TransferService = new() { OnStage = pause.Reach };
        var pending = app.Browser.PasteFilesAsync();
        try
        {
            await pause.Entered;
            Assert.False(await app.Browser.DrainTransferAsync(TimeSpan.Zero));
            Assert.True(app.Browser.IsVisible);
            Assert.False(app.Browser.CanTransfer);
            Assert.False(app.Exited);
        }
        finally { pause.Release(); await pending; }
        Assert.Empty(Directory.GetFiles(app.Root, "*.tmp"));
        Assert.True(app.Browser.CanTransfer);
        await app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        Assert.True(app.Exited);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R5PlaceholderCoversOutputCloseAndDoesNotDeletePublishedOnCloseError(bool closeFails)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string target = Path.Combine(folder, "a.png");
        var session = new ImageSessionService();
        using var directory = BrowserTransferDirectory.Open(folder);
        using var pause = new PauseTransfer("close");
        var order = new List<string>();
        directory.WrapOutput = (handle, _) => new ClosingOutput(handle, () =>
        {
            order.Add("closing");
            pause.Reach("close");
        }, () =>
        {
            order.Add("closed");
            if (Record.Exception(() => session.BeginOpen(target)) is IOException) order.Add("reservedUntilClosed");
            if (closeFails) throw new IOException("close-failed");
        });
        var service = new BrowserTransferService
        {
            OnStage = stage =>
            {
                if (stage == "counted" && File.Exists(target)) order.Add("published");
                if (stage is "released" or "counted") order.Add(stage);
            }
        };
        var transfer = service.ExecuteWindowAsync([new(source)], directory, TransferMode.Copy, session,
            new TransferBoard(source), null, _ => throw new InvalidOperationException(), app.Ct);
        Task opening;
        try
        {
            await pause.Entered;
            Assert.True(File.Exists(target));
            await AssertReservedAsync(session, target, app.Ct);
            opening = session.BeginOpenAsync(target, app.Ct);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert.False(opening.IsCompleted);
            Assert.Null(session.PendingOpenPath);
        }
        finally { pause.Release(); await transfer; }
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        var result = await transfer;
        Assert.Equal(target, Assert.Single(result.Written).Target);
        Assert.Empty(result.Skipped);
        Assert.Equal(ReservedPublicationOrder, order);
        Assert.Equal(target, session.PendingOpenPath);
        Assert.True(File.Exists(target));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
    }

    [AvaloniaFact]
    public async Task ClipboardSelectionSignalsRetryReady()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        var session = new ImageSessionService();
        var window = new BrowserWindow(session) { TransferPlatform = new TransferBoard(source) };
        window.Show();
        try
        {
            Assert.True(await window.OpenFolderAsync(folder, app.Ct));
            bool? ready = null;
            session.Changed += () =>
            {
                if (session.Selection.Path == Path.Combine(folder, "a.png")) ready ??= window.CanTransfer;
            };
            await window.PasteFilesAsync();
            Assert.True(ready);
        }
        finally { window.Close(); }
    }

    private static async Task AssertReservedAsync(ImageSessionService session, string path, CancellationToken ct)
    {
        Assert.Equal(Strings.Transfer_InUse, Assert.Throws<IOException>(() => session.BeginOpen(path)).Message);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = session.BeginOpenAsync(path, cancel.Token);
        Assert.False(waiting.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Null(session.PendingOpenPath);
    }

    private sealed class ClosingOutput(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Action before, Action after)
        : FileStream(handle, FileAccess.Write, 81920, true)
    {
        protected override void Dispose(bool disposing)
        {
            if (!disposing || !CanWrite) { base.Dispose(disposing); return; }
            before();
            var current = SafeFileHandle;
            base.Dispose(disposing);
            Assert.True(current.IsClosed);
            after();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClipboardR6TreeDropFinishesBeforeEditorReturn(bool navigated)
    {
        await using var app = new DesktopFixture();
        string opened = app.WriteRaster("opened.png");
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(app.Root, app.Ct));
        using var pause = new PauseTransfer("commit");
        app.Browser.TransferService = new() { OnStage = pause.Reach };
        string newer = app.WriteRaster("newer.png");
        var pending = app.Browser.DropFilesAsync([new(source)],
            new BrowserTargetDirectory(folder, FileObjectId.Read(folder)), TransferMode.Copy, false, default);
        try
        {
            await pause.Entered;
            if (navigated) Assert.True(await app.Browser.OpenFolderAsync(app.Root, app.Ct));
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, navigated ? newer : opened);
            Assert.False(app.Browser.IsVisible);
        }
        finally { pause.Release(); await pending; }
        string target = Path.Combine(folder, "a.png");
        Assert.True(File.Exists(target));
        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.Equal(navigated ? newer : target, app.Browser.SelectedPath);
        Assert.NotNull(app.Browser.Toast.Current);
    }

    [AvaloniaFact]
    public Task ClipboardR7TreeDropSurvivesEditorSameFolderRefresh() => EditorRefreshDuringTreeDropAsync(switchedFolder: false);

    [AvaloniaFact]
    public Task ClipboardR7TreeDropYieldsToEditorFolderSwitch() => EditorRefreshDuringTreeDropAsync(switchedFolder: true);

    /// <summary>
    /// 拖放到树节点的批次在编辑器隐藏期间完成后，编辑器保存通知引起的目录刷新不应顶掉待恢复的拖放目标；
    /// 但用户在编辑器里换到别的目录时，后来的位置优先。
    /// </summary>
    private static async Task EditorRefreshDuringTreeDropAsync(bool switchedFolder)
    {
        await using var app = new DesktopFixture();
        string opened = app.WriteRaster("opened.png");
        string source = app.WriteRaster("a.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        Directory.CreateDirectory(Path.Combine(app.Root, "elsewhere"));
        string other = app.WriteRaster(Path.Combine("elsewhere", "other.png"));
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(app.Root, app.Ct));
        using var pause = new PauseTransfer("commit");
        app.Browser.TransferService = new() { OnStage = pause.Reach };
        var pending = app.Browser.DropFilesAsync([new(source)],
            new BrowserTargetDirectory(folder, FileObjectId.Read(folder)), TransferMode.Copy, false, default);
        try
        {
            await pause.Entered;
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, opened);
            Assert.False(app.Browser.IsVisible);
            if (switchedFolder)
                await app.Windows.EnqueueAsync(NavigationReason.OpenFile, other);
            long before = app.Browser.Generation;
            await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, switchedFolder ? other : opened);
            Assert.True(app.Browser.Generation > before);
        }
        finally { pause.Release(); await pending; }
        string target = Path.Combine(folder, "a.png");
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.NotNull(app.Browser.Toast.Current);
        Assert.Equal(switchedFolder ? other : target, app.Browser.SelectedPath);
    }

    [AvaloniaFact]
    public Task ClipboardR8TreeDropSurvivesEditorBatchConversionSameFolderRefresh() =>
        EditorBatchConversionDuringTreeDropAsync(switchedFolder: false);

    [AvaloniaFact]
    public Task ClipboardR8TreeDropYieldsToEditorFolderSwitchWithBatchConversion() =>
        EditorBatchConversionDuringTreeDropAsync(switchedFolder: true);

    /// <summary>
    /// 拖放到树节点的批次在编辑器隐藏期间完成后，编辑器原位批量转换触发的同一目录重读不应顶掉待恢复的拖放目标；
    /// 用户在编辑器里切到别的目录后再执行批量转换，返回时仍保留后来的位置。
    /// </summary>
    private static async Task EditorBatchConversionDuringTreeDropAsync(bool switchedFolder)
    {
        using var motion = new MotionOverride(true);
        await using var app = new DesktopFixture();
        string opened = app.WriteRaster("opened.png");
        string source = app.WriteRaster("a.png");
        string sameBatch = Path.Combine(app.Root, "batch.ftif");
        File.WriteAllBytes(sameBatch, ProjectRecoveryTests.CreateProject(app.Ct));
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        string elsewhere = Directory.CreateDirectory(Path.Combine(app.Root, "elsewhere")).FullName;
        string other = app.WriteRaster(Path.Combine("elsewhere", "other.png"));
        string otherBatch = Path.Combine(elsewhere, "batch.ftif");
        File.WriteAllBytes(otherBatch, ProjectRecoveryTests.CreateProject(app.Ct));
        string batchSource = switchedFolder ? otherBatch : sameBatch;

        await app.StartAsync(null, batchDialogs: new BatchFilePicker(batchSource));
        Assert.True(await app.Browser.OpenFolderAsync(app.Root, app.Ct));
        using var pause = new PauseTransfer("commit");
        app.Browser.TransferService = new() { OnStage = pause.Reach };
        var pending = app.Browser.DropFilesAsync([new(source)],
            new BrowserTargetDirectory(folder, FileObjectId.Read(folder)), TransferMode.Copy, false, default);
        try
        {
            await pause.Entered;
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, opened);
            Assert.False(app.Browser.IsVisible);
            if (switchedFolder)
                await app.Windows.EnqueueAsync(NavigationReason.OpenFile, other);
            long before = app.Browser.Generation;

            var toolbar = Assert.Single(app.Editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            toolbar.FindControl<Button>("BatchConversionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog = Assert.IsType<BatchConversionDialog>(await WaitForOwnedDialogAsync(app));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Button FindButton(string caption) => Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, caption));
            void Click(string caption) => FindButton(caption).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Click(Strings.BatchConversion_AddFiles);
            while (!FindButton(Strings.BatchConversion_Start).IsEnabled)
                await Task.Delay(10, timeout.Token);
            dialog.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "BatchFormat").SelectedIndex =
                (int)ExportFormat.Png;
            Click(Strings.BatchConversion_Start);
            while (!FindButton(Strings.BatchConversion_Done).IsEffectivelyVisible)
                await Task.Delay(10, timeout.Token);
            Click(Strings.BatchConversion_Done);
            while (app.Browser.Generation == before)
                await Task.Delay(10, timeout.Token);
        }
        finally { pause.Release(); await pending; }

        Assert.True(File.Exists(Path.ChangeExtension(batchSource, ".png")));
        string target = Path.Combine(folder, "a.png");
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(target));
        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.NotNull(app.Browser.Toast.Current);
        Assert.Equal(switchedFolder ? other : target, app.Browser.SelectedPath);
    }

    [AvaloniaFact]
    public async Task ClipboardR6CloseFailureDoesNotReauthorizeRemainingFiles()
    {
        await using var app = new DesktopFixture();
        string first = app.WriteRaster("a.png");
        string second = app.WriteRaster("b.png");
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "to")).FullName;
        using var directory = BrowserTransferDirectory.Open(folder);
        var board = new TransferBoard(first, second: second);
        var state = board.ReadClipboardState();
        int closed = 0;
        directory.WrapOutput = (handle, _) => new ClosingOutput(handle, () => { }, () =>
        {
            if (++closed != 1) return;
            board.ClipboardSequence++;
            throw new IOException("close-failed");
        });
        var result = await new BrowserTransferService().ExecuteWindowAsync([new(first), new(second)], directory,
            TransferMode.Copy, new ImageSessionService(), board, state, _ => throw new InvalidOperationException(), app.Ct);
        Assert.Equal(2, closed);
        Assert.Equal(2, result.Written.Count);
        Assert.Empty(result.Skipped);
        foreach (var file in result.Written)
            Assert.Equal(File.ReadAllBytes(file.Source), File.ReadAllBytes(file.Target));
    }
}
