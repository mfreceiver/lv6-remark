using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>Verifies BrowserWindow smart directory watching with fake watcher and fake TimeProvider.</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class BrowserAutoRefreshTests
{
    [AvaloniaFact]
    public async Task ExternalChangeRefreshesListPreservesSelectionAndDoesNotForceScroll()
    {
        using var fixture = new WatchFixture(height: 380);
        string? first = null;
        for (int i = 0; i < 30; i++)
        {
            string path = fixture.WritePng($"img-{i:D2}.png", i == 0 ? SKColors.Red : SKColors.Green);
            first ??= path;
        }
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Window.SelectTile(first!);
        await WatchFixture.WaitUntilAsync(() => fixture.FindListingScrollViewer() is { } s && s.Extent.Height > s.Viewport.Height);

        var scroll = fixture.FindListingScrollViewer()!;
        double targetOffset = Math.Min(120, scroll.Extent.Height - scroll.Viewport.Height);
        Assert.True(targetOffset > 0);
        scroll.Offset = new Vector(0, targetOffset);
        Pump();
        double offsetBefore = scroll.Offset.Y;
        Assert.True(offsetBefore > 0);

        int readsBefore = fixture.ReadCount;
        string added = fixture.WritePng("zzz-added.png", SKColors.Blue);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, added, null));
        Pump();

        // Still inside 400 ms debounce window.
        Assert.Equal(readsBefore, fixture.ReadCount);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(added, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Pump();
        await Task.Delay(20);
        Pump();

        Assert.Contains(first!, fixture.Session.Folder.SortedPaths);
        Assert.Contains(added, fixture.Session.Folder.SortedPaths);
        Assert.Equal(first, fixture.Window.PublishedSelectedPath);
        Assert.InRange(Math.Abs(fixture.FindListingScrollViewer()!.Offset.Y - offsetBefore), 0, 0.5);
        Assert.True(fixture.ReadCount > readsBefore);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task CausalClockDeduplicatesSelfWriteAndCatchesUpAfterStaleEnumeration()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // Case 1: event arrives before an explicit ReloadFolderAsync starts -> SampleEpoch >= RequiredEpoch -> no double read.
        string selfWrite = fixture.WritePng("self.png", SKColors.Yellow);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, selfWrite, null));
        Pump();

        int readsBeforeReload = fixture.ReadCount;
        Assert.True(await fixture.Window.ReloadFolderAsync(fixture.DirA, CancellationToken.None));
        int readsAfterReload = fixture.ReadCount;
        Assert.Equal(readsBeforeReload + 1, readsAfterReload);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await fixture.WaitIdleAsync();
        Assert.Equal(readsAfterReload, fixture.ReadCount);

        // Case 2: stale enumeration already started before external event -> must trigger silent catch-up read.
        var enumStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnum = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstBlocked = false;
        fixture.Session.AfterEnumerationForTest = async (_, _) =>
        {
            if (!firstBlocked)
            {
                firstBlocked = true;
                enumStarted.TrySetResult();
                await releaseEnum.Task;
            }
        };

        Task<bool> staleReload = fixture.Window.ReloadFolderAsync(fixture.DirA, CancellationToken.None);
        await enumStarted.Task;

        string external = fixture.WritePng("ext.png", SKColors.Purple);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, external, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();

        releaseEnum.SetResult();
        await staleReload;
        fixture.Session.AfterEnumerationForTest = null;

        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(external, ImageSessionService.PathComparer));
        Assert.Contains(external, fixture.Session.Folder.SortedPaths);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task DirectorySwitchRetiresOldLeaseAndIgnoresLateCallbackAndLateAttach()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);
        fixture.WritePng("b.png", SKColors.Green, fixture.DirB);

        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attachAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Watcher.OnWatch = dir =>
        {
            if (ImageSessionService.SamePath(dir, fixture.DirA) && !attachAEntered.Task.IsCompleted)
            {
                attachAEntered.TrySetResult();
                gateA.Task.GetAwaiter().GetResult();
            }
        };

        Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirA));
        await attachAEntered.Task;
        long watchIdA = fixture.Window.ActiveWatchIdForTest;
        Assert.True(watchIdA > 0);

        // Switch to B while A's background watch creation is still blocked.
        Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirB));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Window.ActiveWatchDirectoryForTest is { } d && ImageSessionService.SamePath(d, fixture.DirB));
        long watchIdB = fixture.Window.ActiveWatchIdForTest;
        Assert.NotEqual(watchIdA, watchIdB);

        // Release late A creation; its subscription must be immediately disposed and its events ignored.
        gateA.SetResult();
        await WatchFixture.WaitUntilAsync(() => fixture.Watcher.DisposedDirectories.Contains(fixture.DirA));
        var oldSubA = Assert.Single(fixture.Watcher.GetSubscriptions(fixture.DirA));
        Assert.True(oldSubA.Disposed);
        await fixture.WaitIdleAsync();

        int readsOnB = fixture.ReadCount;
        oldSubA.OnChange(new BrowserDirectoryChange(WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "late.png"), null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.WaitIdleAsync();
        Assert.Equal(readsOnB, fixture.ReadCount);

        // Switch back A -> B -> A gets a fresh lease id and still intercepts late callbacks from the disposed A subscription.
        fixture.Watcher.OnWatch = null;
        Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirA));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Window.ActiveWatchDirectoryForTest is { } d && ImageSessionService.SamePath(d, fixture.DirA));
        await fixture.WaitIdleAsync();
        Assert.True(fixture.Window.ActiveWatchIdForTest > watchIdB);

        int readsOnNewA = fixture.ReadCount;
        oldSubA.OnChange(new BrowserDirectoryChange(WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "stale-old-a.png"), null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.WaitIdleAsync();
        Assert.Equal(readsOnNewA, fixture.ReadCount);

        // The new A subscription remains fully active.
        string freshFile = fixture.WritePng("fresh-a.png", SKColors.Yellow, fixture.DirA);
        var newSubA = fixture.Watcher.GetSubscriptions(fixture.DirA)[^1];
        Assert.False(newSubA.Disposed);
        newSubA.OnChange(new BrowserDirectoryChange(WatcherChangeTypes.Created, freshFile, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(freshFile, ImageSessionService.PathComparer));
        Assert.Contains(freshFile, fixture.Session.Folder.SortedPaths);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task InteractionGuardCancelsInFlightExternalReadAndDefersUntilReleased()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockedOnce = false;
        fixture.Session.BeforeRefreshForTest = async (_, ct) =>
        {
            if (!blockedOnce)
            {
                blockedOnce = true;
                started.TrySetResult();
                var waitCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = ct.Register(() => waitCancel.TrySetCanceled(ct));
                try
                {
                    await waitCancel.Task;
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            }
        };

        string added = fixture.WritePng("added.png", SKColors.Cyan);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, added, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await started.Task;

        // Entering interaction protection cancels the in-flight auto read while keeping pending demand.
        using (fixture.Window.BeginInteractionGuard())
        {
            await cancelled.Task;
            Assert.DoesNotContain(added, fixture.Session.Folder.SortedPaths, ImageSessionService.PathComparer);
        }

        // Exiting interaction protection reconciles and completes the deferred refresh.
        fixture.Session.BeforeRefreshForTest = null;
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(added, ImageSessionService.PathComparer));
        Assert.Contains(added, fixture.Session.Folder.SortedPaths);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task SuspendResumeAndCloseManageWatcherLifecycle()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        Assert.True(fixture.Window.ActiveWatchIdForTest > 0);

        fixture.Window.SuspendBrowsing();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);

        // Changes arriving while suspended are not processed until resumed.
        string whileHidden = fixture.WritePng("hidden.png", SKColors.Orange);
        fixture.Window.ResumeBrowsing();
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(whileHidden, ImageSessionService.PathComparer));
        Assert.Contains(whileHidden, fixture.Session.Folder.SortedPaths);
        Assert.True(fixture.Window.ActiveWatchIdForTest > 0);

        fixture.Window.Close();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
    }

    [AvaloniaFact]
    public async Task WatcherErrorKeepsListingReconcilesAndRetriesWithBackoff()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        string a = fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int watchAttemptsBefore = fixture.Watcher.WatchCalls;
        string createdDuringError = fixture.WritePng("err.png", SKColors.Blue);
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));

        await WatchFixture.WaitUntilAsync(() => fixture.Window.HasWatchRetryTimerForTest);
        // Existing listing must NOT be cleared on watcher error.
        Assert.Contains(a, fixture.Session.Folder.SortedPaths);
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(createdDuringError, ImageSessionService.PathComparer));

        // 1 s backoff triggers reconnect attempt.
        fixture.Watcher.OnWatch = _ => throw new IOException("temp failure");
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await WatchFixture.WaitUntilAsync(() => fixture.Watcher.WatchCalls >= watchAttemptsBefore + 1);
        await WatchFixture.WaitUntilAsync(() => fixture.Window.HasWatchRetryTimerForTest);

        // Next attempt waits 2 s (not 1 s).
        int afterFirstFail = fixture.Watcher.WatchCalls;
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.WaitIdleAsync();
        Assert.Equal(afterFirstFail, fixture.Watcher.WatchCalls);

        fixture.Watcher.OnWatch = null;
        string afterReconnect = fixture.WritePng("reconnected.png", SKColors.Green);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await WatchFixture.WaitUntilAsync(() => fixture.Watcher.WatchCalls >= afterFirstFail + 1);
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(afterReconnect, ImageSessionService.PathComparer));

        // Throttled diagnostic should have recorded warning(s) without spamming.
        Assert.Contains(sink.Entries, e => e.Level == EditorDiagnosticLevel.Warning);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ActivatedAfterDeactivatedTriggersFallbackReconcile()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int readsBefore = fixture.ReadCount;
        // Simulate first activation without prior deactivation: no extra reconcile.
        RaiseWindowBaseEvent(fixture.Window, "HandleActivated");
        await fixture.WaitIdleAsync();
        Assert.Equal(readsBefore, fixture.ReadCount);

        // Real deactivate -> activate triggers one fallback reconcile.
        string newFile = fixture.WritePng("act.png", SKColors.Lime);
        RaiseWindowBaseEvent(fixture.Window, "HandleDeactivated");
        RaiseWindowBaseEvent(fixture.Window, "HandleActivated");
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(newFile, ImageSessionService.PathComparer));
        Assert.Contains(newFile, fixture.Session.Folder.SortedPaths);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task DirectorySwitchFallbackReconcilesImageAndSubdirectoryWrittenBeforeWatchAttach()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);
        Directory.CreateDirectory(Path.Combine(fixture.DirB, "initial-sub"));
        fixture.WritePng("b.png", SKColors.Green, fixture.DirB);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        var attachBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttachB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Watcher.OnWatch = dir =>
        {
            if (ImageSessionService.SamePath(dir, fixture.DirB) && !attachBEntered.Task.IsCompleted)
            {
                attachBEntered.TrySetResult();
                releaseAttachB.Task.GetAwaiter().GetResult();
            }
        };

        Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirB));
        await attachBEntered.Task;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirB));

        // Expand B so the tree reload can verify late-sub appears visually as well.
        var nodeB = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        nodeB.IsExpanded = true;
        await nodeB.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeB.ChildrenLoaded);

        // Write image and subdirectory AFTER B's listing committed and BEFORE B's watcher is enabled.
        string lateImage = fixture.WritePng("late-b.png", SKColors.Blue, fixture.DirB);
        string lateSub = Path.Combine(fixture.DirB, "late-sub");
        Directory.CreateDirectory(lateSub);

        releaseAttachB.SetResult();
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(lateImage, ImageSessionService.PathComparer));
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, lateSub)));

        Assert.Contains(lateImage, fixture.Session.Folder.SortedPaths);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task CreatedSubdirectoryAfterTreeRefreshIsRecognizedWhenDeleted()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        Directory.CreateDirectory(Path.Combine(fixture.DirA, "anchor"));
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        var nodeA = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        nodeA.IsExpanded = true;
        await nodeA.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeA.ChildrenLoaded);

        string child = Path.Combine(fixture.DirA, "child");
        Directory.CreateDirectory(child);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, child, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));

        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, child)));

        // Deleting child after tree refresh must be recognized as a directory change and remove child from the tree.
        Directory.Delete(child);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Deleted, child, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));

        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            current.ChildrenLoaded &&
            !current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, child)));
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task SameSizeSameLengthSameMtimeOverwriteReloadsVisibleThumbnailAndPreviewAfterCausalDedup()
    {
        using var fixture = new WatchFixture();
        string target = Path.Combine(fixture.DirA, "target.bmp");
        WriteSolidBmp(target, 64, 64, SKColors.Red);
        DateTime originalMtime = File.GetLastWriteTimeUtc(target);
        long originalLength = new FileInfo(target).Length;

        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Window.SelectTile(target);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Red) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Red));

        // Overwrite with exact same dimensions, byte length, and last-write timestamp.
        WriteSolidBmp(target, 64, 64, SKColors.Blue);
        File.SetLastWriteTimeUtc(target, originalMtime);
        Assert.Equal(originalLength, new FileInfo(target).Length);
        Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(target));

        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Changed, target, null));
        Pump();

        // Explicit reload wins the race before 400 ms debounce expires (hits same cache key).
        Assert.True(await fixture.Window.ReloadFolderAsync(fixture.DirA, CancellationToken.None));
        await fixture.WaitIdleAsync();

        // Debounce expires; causal clock deduplicates list reload, yet visible thumbnail & preview must show blue pixels.
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Blue) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Blue));
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task TreeCompletionDuringListReadKeepsExternalDemandUntilRetry()
    {
        string root = Directory.CreateTempSubdirectory("lv6-tree-read-").FullName;
        using var lifetime = new CancellationTokenSource();
        var session = new ImageSessionService();
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<bool>? refresh = null;
        BrowserFolderCoordinator? coordinator = null;
        coordinator = new BrowserFolderCoordinator(
            session, isVisible: () => true, isSuspended: () => false,
            isDraining: () => false, isClosed: () => false, hasPublishedListing: () => true,
            lifetime.Token, projectListing: () => { }, closeFullscreen: () => { },
            reportError: Assert.Fail,
            reloadTree: (_, _, _) =>
            {
                if (++calls == 1)
                    refresh = coordinator!.RequestRefreshAsync(lifetime.Token);
                return Task.CompletedTask;
            },
            runUiAction: action => _ = action());
        try
        {
            WriteSamplePng(Path.Combine(root, "a.png"), SKColors.Red);
            Assert.True(await coordinator.OpenFolderAsync(root, lifetime.Token));
            session.BeforeRefreshForTest = (_, _) => releaseRead.Task;
            // 仅要求刷新树，返回值只表示是否有可运行的外部列表读取。
            Assert.False(coordinator.RequestExternalRefresh(root, 0, needTreeReload: true));
            Assert.NotNull(refresh);
            Assert.False(refresh.IsCompleted);
            Assert.True(coordinator.HasPendingExternalRefreshForTest);
            releaseRead.SetResult();
            Assert.True(await refresh.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, calls);
            Assert.False(coordinator.HasAnyPendingTreeReload);
        }
        finally
        {
            releaseRead.TrySetResult();
            coordinator.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ExternalTreeFailureDoesNotPolluteOrDelayManualRefreshWaiter()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lv6-coord-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            WriteSamplePng(Path.Combine(root, "a.png"), SKColors.Red);
            var session = new ImageSessionService();
            using var lifetime = new CancellationTokenSource();
            int treeReloadCalls = 0;
            var extTreeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseExtTree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extTreeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? reportedError = null;

            BrowserFolderCoordinator? coordinator = null;
            coordinator = new BrowserFolderCoordinator(
                session,
                isVisible: () => true,
                isSuspended: () => false,
                isDraining: () => false,
                isClosed: () => false,
                hasPublishedListing: () => true,
                lifetime.Token,
                projectListing: () => { },
                closeFullscreen: () => { },
                reportError: msg => reportedError = msg,
                reloadTree: async (_, _, _) =>
                {
                    int call = Interlocked.Increment(ref treeReloadCalls);
                    if (call == 1)
                    {
                        // Register a new external tree demand while F5's tree reload is in flight.
                        coordinator!.RequestExternalRefresh(root, requiredEpoch: 0, needTreeReload: true);
                    }
                    else if (call == 2)
                    {
                        extTreeEntered.TrySetResult();
                        await releaseExtTree.Task;
                        extTreeFailed.TrySetResult();
                        throw new InvalidOperationException("external tree boom");
                    }
                },
                runUiAction: action => _ = action());

            Assert.True(await coordinator.OpenFolderAsync(root, lifetime.Token));

            Task<bool> f5Task = coordinator.RequestRefreshAsync(lifetime.Token);

            // F5 must complete true immediately without waiting for the blocked external tree reload.
            bool f5Result = await f5Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(f5Result);
            await extTreeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Release the failing external tree reload and confirm manual tree reload stays unpolluted.
            releaseExtTree.SetResult();
            await extTreeFailed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            Assert.Equal("external tree boom", reportedError);
            Assert.True(await coordinator.RequestRefreshAsync(lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2)));
            coordinator.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ExternalTreeFailureDoesNotPolluteOrDelayTransferConvergenceWaiter()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lv6-coord-d134-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            WriteSamplePng(Path.Combine(root, "a.png"), SKColors.Red);
            var session = new ImageSessionService();
            using var lifetime = new CancellationTokenSource();
            int treeCalls = 0;
            var extTreeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseExtTree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extTreeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            BrowserFolderCoordinator? coordinator = null;
            coordinator = new BrowserFolderCoordinator(
                session,
                isVisible: () => true,
                isSuspended: () => false,
                isDraining: () => false,
                isClosed: () => false,
                hasPublishedListing: () => true,
                lifetime.Token,
                projectListing: () => { },
                closeFullscreen: () => { },
                reportError: _ => { },
                reloadTree: async (_, _, _) =>
                {
                    int call = Interlocked.Increment(ref treeCalls);
                    if (call == 1)
                    {
                        // Register a new external tree demand while transfer tree reload is in flight.
                        coordinator!.RequestExternalRefresh(root, requiredEpoch: 0, needTreeReload: true);
                    }
                    else if (call == 2)
                    {
                        extTreeEntered.TrySetResult();
                        await releaseExtTree.Task;
                        extTreeFailed.TrySetResult();
                        throw new InvalidOperationException("external tree failure");
                    }
                },
                runUiAction: action => _ = action());

            Assert.True(await coordinator.OpenFolderAsync(root, lifetime.Token));
            Assert.True(coordinator.RegisterPendingDirectoryChange(session.Snapshot, needTreeReload: true));

            // Transfer convergence waiter must settle as soon as transfer tree reload finishes, before external tree reload finishes.
            Task settleTask = coordinator.SettlePendingAfterTransferAsync(waitForConvergence: true);
            await settleTask.WaitAsync(TimeSpan.FromSeconds(2));
            await extTreeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            releaseExtTree.SetResult();
            await extTreeFailed.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Subsequent manual refresh waiter must still succeed independently (shared _failedTreeReloadSeq was not dirtied).
            Assert.True(await coordinator.RequestRefreshAsync(lifetime.Token).WaitAsync(TimeSpan.FromSeconds(2)));
            coordinator.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ExternalListUnexpectedExceptionDoesNotBlockExternalTreeReload()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lv6-coord-tree-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            WriteSamplePng(Path.Combine(root, "a.png"), SKColors.Red);
            var session = new ImageSessionService();
            using var lifetime = new CancellationTokenSource();
            var treeReloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var coordinator = new BrowserFolderCoordinator(
                session,
                isVisible: () => true,
                isSuspended: () => false,
                isDraining: () => false,
                isClosed: () => false,
                hasPublishedListing: () => true,
                lifetime.Token,
                projectListing: () => { },
                closeFullscreen: () => { },
                reportError: _ => { },
                reloadTree: (_, _, _) =>
                {
                    treeReloaded.TrySetResult();
                    return Task.CompletedTask;
                },
                runUiAction: action => _ = action());

            Assert.True(await coordinator.OpenFolderAsync(root, lifetime.Token));

            session.BeforeRefreshForTest = (_, _) => throw new InvalidOperationException("unexpected list boom");
            long epoch = coordinator.CaptureExternalChangeEpoch();
            coordinator.RequestExternalRefresh(root, epoch, needTreeReload: true);

            // Even after the external list read hits an unexpected exception (setting _failedKey), the tree reload must proceed.
            await treeReloaded.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(coordinator.HasFailedSuppressionForTest);
            coordinator.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task FullscreenShowFailureRollsBackWindowReferenceAndInteractionGuard()
    {
        using var fixture = new WatchFixture();
        string img = fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Window.SelectTile(img);
        await WatchFixture.WaitUntilAsync(() => ReadPreviewCenterColor(fixture.Window) is not null);

        fixture.Window.FullscreenMonitorBounds = _ => throw new InvalidOperationException("monitor failure");
        var openButton = fixture.Window.FindControl<Button>("PreviewFullscreen")!;
        var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            openButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Assert.IsType<InvalidOperationException>(ex.InnerException);

        Assert.Null(fixture.Window.FullscreenWindow);
        Assert.Equal(0, fixture.Window.InteractionGuardCountForTest);
        Assert.False(fixture.Window.IsExternalRefreshDeferred);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task DragOverAndDropExceptionsReleaseDragInteractionGuard()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var throwing = new ThrowingDataTransfer();
        Assert.Throws<InvalidOperationException>(() =>
            fixture.Window.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, throwing, fixture.Window, new Point(200, 200), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy
            }));
        Assert.Equal(0, fixture.Window.InteractionGuardCountForTest);
        Assert.False(fixture.Window.IsExternalRefreshDeferred);

        Assert.Throws<InvalidOperationException>(() =>
            fixture.Window.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, throwing, fixture.Window, new Point(200, 200), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy
            }));
        Assert.Equal(0, fixture.Window.InteractionGuardCountForTest);
        Assert.False(fixture.Window.IsExternalRefreshDeferred);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task PreMountSameDirectoryReloadDoesNotSuppressFallbackTreeDiff()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        Directory.CreateDirectory(Path.Combine(fixture.DirB, "anchor"));
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);
        fixture.WritePng("b.png", SKColors.Green, fixture.DirB);

        // Prime B as expanded in the tree, then switch to A.
        await fixture.OpenAndWaitForWatchAsync(fixture.DirB);
        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirB));
        var nodeB = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        nodeB.IsExpanded = true;
        await nodeB.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeB.ChildrenLoaded);

        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var gateB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attachBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Watcher.OnWatch = dir =>
        {
            if (ImageSessionService.SamePath(dir, fixture.DirB) && !attachBEntered.Task.IsCompleted)
            {
                attachBEntered.TrySetResult();
                gateB.Task.GetAwaiter().GetResult();
            }
        };

        // Switch A -> B while B's watcher attach is blocked.
        Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirB));
        await attachBEntered.Task;

        // Perform a same-directory reload before B's watcher finishes attaching.
        Assert.True(await fixture.Window.ReloadFolderAsync(fixture.DirB, CancellationToken.None));
        Pump();

        // Create a subdirectory after the pre-mount reload and before watcher attach completes.
        string lateChild = Path.Combine(fixture.DirB, "late-child");
        Directory.CreateDirectory(lateChild);
        gateB.SetResult();

        await WatchFixture.WaitUntilAsync(() =>
            fixture.Window.ActiveWatchDirectoryForTest is { } d &&
            ImageSessionService.SamePath(d, fixture.DirB) &&
            fixture.LastAttachedWatchId == fixture.Window.ActiveWatchIdForTest);
        await fixture.WaitIdleAsync();
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            current.DirectoryPath is { } cp &&
            ImageSessionService.SamePath(cp, fixture.DirB) &&
            current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } childPath && ImageSessionService.SamePath(childPath, lateChild)));
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ExternalTreePendingOnOldDirectoryDoesNotSuppressShowLocationOnSwitch()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);
        fixture.WritePng("b.png", SKColors.Green, fixture.DirB);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));

        using (fixture.Window.BeginInteractionGuard())
        {
            string child = Path.Combine(fixture.DirA, "queued-dir");
            Directory.CreateDirectory(child);
            fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, child, null));
            Pump();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
            Pump();
            Assert.True(fixture.Window.HasAnyPendingTreeReloadForTest);

            // Switching to B while A still has a queued external tree reload must prune A's pending demand and locate B.
            Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirB));
            Assert.False(fixture.Window.HasAnyPendingTreeReloadForTest);
            await WatchFixture.WaitUntilAsync(() =>
                tree.SelectedItem is DirectoryTreeItem item &&
                item.DirectoryPath is { } p &&
                ImageSessionService.SamePath(p, fixture.DirB));
        }

        await fixture.WaitIdleAsync();
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task DeletingKnownSubdirectoryAndCreatingSameNamePngInSameBatchRefreshesList()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        string itemPath = Path.Combine(fixture.DirA, "item.png");
        Directory.CreateDirectory(itemPath);
        fixture.WritePng("anchor.png", SKColors.Red, fixture.DirA);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        var nodeA = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        nodeA.IsExpanded = true;
        await nodeA.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeA.ChildrenLoaded);
        Assert.DoesNotContain(itemPath, fixture.Session.Folder.SortedPaths, ImageSessionService.PathComparer);

        // Replace directory item.png with a PNG file of the same name within a single debounce batch window.
        Directory.Delete(itemPath);
        WriteSamplePng(itemPath, SKColors.Blue);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Deleted, itemPath, null));
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, itemPath, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));

        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(itemPath, ImageSessionService.PathComparer));
        Assert.Contains(itemPath, fixture.Session.Folder.SortedPaths, ImageSessionService.PathComparer);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task SuppressedExternalListFailureStillReloadsVisibleBitmapOnSameMtimeOverwrite()
    {
        using var fixture = new WatchFixture();
        string target = Path.Combine(fixture.DirA, "target.bmp");
        WriteSolidBmp(target, 64, 64, SKColors.Red);
        var originalTime = File.GetLastWriteTimeUtc(target);
        long originalLength = new FileInfo(target).Length;

        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Window.SelectTile(target);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Red) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Red));

        fixture.Session.BeforeRefreshForTest = (_, _) => throw new InvalidOperationException("external list boom");
        WriteSolidBmp(target, 64, 64, SKColors.Blue);
        File.SetLastWriteTimeUtc(target, originalTime);
        Assert.Equal(originalLength, new FileInfo(target).Length);

        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Changed, target, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();

        Assert.True(fixture.Window.HasFailedSuppressionForTest);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Blue) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Blue));
        fixture.Session.BeforeRefreshForTest = null;
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task SuppressedExternalListFailureFlushesPendingVisualReloadAfterInteractionGuard()
    {
        using var fixture = new WatchFixture();
        string target = Path.Combine(fixture.DirA, "target.bmp");
        WriteSolidBmp(target, 64, 64, SKColors.Red);
        var originalTime = File.GetLastWriteTimeUtc(target);
        long originalLength = new FileInfo(target).Length;

        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Window.SelectTile(target);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Red) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Red));

        fixture.Session.BeforeRefreshForTest = (_, _) => throw new InvalidOperationException("external list boom");
        WriteSolidBmp(target, 64, 64, SKColors.Blue);
        File.SetLastWriteTimeUtc(target, originalTime);
        Assert.Equal(originalLength, new FileInfo(target).Length);

        using (fixture.Window.BeginInteractionGuard())
        {
            fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Changed, target, null));
            Pump();
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
            Pump();
        }

        Assert.True(fixture.Window.HasFailedSuppressionForTest);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Blue) &&
            ReadThumbnailCenterColor(fixture.Window) is { } t && IsColorClose(t, SKColors.Blue));
        fixture.Session.BeforeRefreshForTest = null;
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task NoOpWatcherDoesNotAttachOrTriggerExtraReads()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lv6-noop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            WriteSamplePng(Path.Combine(root, "a.png"), SKColors.Red);
            var session = new ImageSessionService();
            var window = new BrowserWindow(session, null, null, NoOpBrowserDirectoryWatcher.Instance, TimeProvider.System)
            {
                Width = 1000,
                Height = 640
            };
            int reads = 0;
            window.FolderReadStartedForTest += (_, _) => reads++;
            window.Show();
            Assert.True(await window.OpenFolderAsync(root));
            Pump();
            Assert.Equal(1, reads);
            Assert.Equal(0, window.ActiveWatchIdForTest);
            window.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task ModerateBurstCoalescesIntoOneWakeAndOneBatchFlushWithoutOverflow()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int capacity = BrowserWindow.WatchPendingCapacityForTest;
        Assert.True(capacity > 0);
        string[] added =
        [
            fixture.WritePng("m1.png", SKColors.Red), fixture.WritePng("m2.png", SKColors.Green),
            fixture.WritePng("m3.png", SKColors.Blue)
        ];
        int emitted = Math.Min(300, capacity);
        for (int i = 0; i < emitted; i++)
        {
            fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, added[i % added.Length], null));
        }

        // UI 线程尚未让出：整批事件停在有界队列里，只挂起一个唤醒回调，没有丢弃。
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(emitted, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.Equal(0, fixture.Window.WatchDroppedChangeCountForTest);

        Pump();
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.Equal(0, fixture.Window.WatchOverflowEscalationCountForTest);

        // 防抖到期后只有一次合批投递：300 个事件合计 2 次 UI 调度，列表收敛且未升级为整目录失效。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        await WatchFixture.WaitUntilAsync(() =>
            added.All(path => fixture.Session.Folder.SortedPaths.Contains(path, ImageSessionService.PathComparer)));
        await fixture.WaitIdleAsync();
        Assert.Equal(0, fixture.Window.WatchOverflowEscalationCountForTest);
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task OverflowReconcilesEmptyFolderWithoutThumbnailSubscribers()
    {
        using var fixture = new WatchFixture();
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        Assert.Empty(fixture.Session.Folder.Files);
        int before = fixture.Window.WatchWholeCacheInvalidationCountForTest;
        int reads = fixture.ReadCount;
        var change = new BrowserDirectoryChange(WatcherChangeTypes.Deleted, Path.Combine(fixture.DirA, "gone.png"), null);
        for (int i = 0; i <= BrowserWindow.WatchPendingCapacityForTest; i++)
            fixture.Watcher.Emit(fixture.DirA, change);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.ReadCount > reads && !fixture.Window.HasActiveFolderRead);
        Assert.Equal(before + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        Assert.Empty(fixture.Session.Folder.Files);
        Assert.Null(fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task EventStormOverflowsIntoTreeReloadAndWholeCacheInvalidationWithASingleWakePerBurst()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // 先展开树节点：之后新子目录出现在树里，只能是溢出升级触发的树重载带来的结果。
        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        var nodeA = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        // DirA 里先放一个真实子目录：节点展开并加载完子项后才会保持展开（空目录加载完会自动折叠），
        // 树重载时才会沿路径恢复展开并重新枚举子目录。
        Directory.CreateDirectory(Path.Combine(fixture.DirA, "anchor-dir"));
        nodeA.IsExpanded = true;
        await nodeA.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeA.ChildrenLoaded);
        Assert.True(nodeA.IsExpanded);
        Assert.DoesNotContain(nodeA.Children.OfType<DirectoryTreeItem>(), c =>
            c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, Path.Combine(fixture.DirA, "storm-dir")));

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int readsBefore = fixture.ReadCount;
        int wholeInvalidationsBefore = fixture.Window.WatchWholeCacheInvalidationCountForTest;
        int capacity = BrowserWindow.WatchPendingCapacityForTest;
        int emitted = capacity * 2 + 100;
        Assert.True(emitted >= 1000);

        string storm = fixture.WritePng("storm.png", SKColors.Blue);
        string stormDirectory = Path.Combine(fixture.DirA, "storm-dir");
        Directory.CreateDirectory(stormDirectory);

        // 前 capacity 条占位图片事件恰好填满队列；真实子目录与真实文件的事件都排在容量之外，必然被丢弃，
        // 它们只能靠溢出升级的整目录失效（列表 + 树全量重载、缓存清空）被看到。
        EmitOverflowingStorm(fixture, storm, stormDirectory, "burst", emitted);

        // 超出容量的变更不逐条保留，只合并为整目录失效标记；仍然只挂起一个唤醒回调。
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(capacity, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.Equal(emitted - capacity, fixture.Window.WatchDroppedChangeCountForTest);
        Assert.Equal(0, fixture.Window.WatchOverflowEscalationCountForTest);
        Assert.Equal(readsBefore, fixture.ReadCount);

        Pump();
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.Equal(1, fixture.Window.WatchOverflowEscalationCountForTest);

        // 防抖到期后升级为一次整目录刷新：应用到的批次是溢出批次，没有逐条路径，只有整目录失效这一条路径，
        // 同时要求树重载；缩略图与预览缓存整份清空。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();
        Assert.Equal(
            (Overflowed: true, NeedListReload: true, NeedTreeReload: true, InvalidatedPathCount: 0),
            fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);

        // 树节点确实更新（NeedTreeReload 生效），列表收敛到磁盘现状（整目录重载带回了被丢弃的文件事件）。
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            !ReferenceEquals(current, nodeA) &&
            current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, stormDirectory)));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(storm, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.True(fixture.ReadCount > readsBefore);
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);

        // 第二波风暴复用同一租约：队列已清空、唤醒名额已释放，仍只增加一个唤醒并再次收敛。
        string second = fixture.WritePng("storm-2.png", SKColors.Lime);
        EmitStorm(fixture, second, "burst2", emitted);
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(capacity, fixture.Window.WatchQueuedChangeCountForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(second, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(2, fixture.Window.WatchOverflowEscalationCountForTest);
        Assert.Equal(wholeInvalidationsBefore + 2, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        Assert.Equal(2 * (emitted - capacity), fixture.Window.WatchDroppedChangeCountForTest);
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task RejectedWakeDeliveryIsRetriedWithoutStrandingQueuedChanges()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int gateCalls = 0;

        // 第一次投递被调度器拒绝，之后的投递恢复正常。
        fixture.Window.WatchUiPostGateForTest = _ => Interlocked.Increment(ref gateCalls) == 1 ? false : true;
        string added = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, added, null));

        // 被拒的唤醒没有计入调度；唤醒名额已复位，积压仍在队列里并已升级为整目录失效，补偿投递已排上。
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(1, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        Assert.Equal(1, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.DoesNotContain(fixture.Session.Folder.SortedPaths, path => ImageSessionService.SamePath(path, added));

        // 补偿投递只补一次唤醒，取走的批次按整目录失效应用；之后没有新的补偿计时器残留。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.Equal(1, fixture.Window.WatchOverflowEscalationCountForTest);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(added, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();

        // 一次唤醒 + 一次合批投递，共 2 次 UI 调度（闸门共被咨询 3 次：1 次被拒、2 次放行）；
        // 再推进时钟也不会有多余的补偿投递。
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(3, gateCalls);
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Pump();
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(3, gateCalls);

        // 投递恢复正常后，新事件仍合并为 1 次唤醒 + 1 次合批，不再升级为整目录失效。
        string next = fixture.WritePng("next.png", SKColors.Orange);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, next, null));
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() => fixture.Session.Folder.SortedPaths.Contains(next, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(wakesBefore + 4, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(5, gateCalls);
        Assert.Equal(1, fixture.Window.WatchOverflowEscalationCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ThrowingWakeDeliveryResetsTheWakeSlotAndRecordsAWarning()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int gateCalls = 0;

        // 第一次投递在调度器内部抛出异常（投递点在 TryPostToWatchUi 的调度器停用类异常捕获之外）。
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            if (Interlocked.Increment(ref gateCalls) == 1)
                throw new InvalidOperationException("模拟调度器故障");
            return true;
        };
        string first = fixture.WritePng("first.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, first, null));

        // 异常没有外泄到监听线程：记为节流 Warning，唤醒名额复位，积压仍在并排上了补偿投递。
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(1, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        var warning = Assert.Single(sink.Entries, entry =>
            entry.Level == EditorDiagnosticLevel.Warning && entry.Message.Contains("唤醒投递失败", StringComparison.Ordinal));
        Assert.Equal(typeof(InvalidOperationException).FullName, warning.ExceptionType);

        // 名额已复位的直接证据：补偿计时器到期之前再来一条事件，会立刻重新投递并成功。
        string second = fixture.WritePng("second.png", SKColors.Blue);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, second, null));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(2, fixture.Window.WatchQueuedChangeCountForTest);

        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(first, ImageSessionService.PathComparer) &&
            fixture.Session.Folder.SortedPaths.Contains(second, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);

        // 残留的补偿计时器到期时队列已空，不再投递；同类告警也没有重复记录。
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Pump();
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Single(sink.Entries, entry => entry.Message.Contains("唤醒投递失败", StringComparison.Ordinal));
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ExhaustedWakeRetriesStopQuietlyAndTheNextEventStillConverges()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int gateCalls = 0;

        // 调度器持续拒绝：只按 50ms / 250ms / 1s 补偿三次，之后停下等待新事件，不会无限自旋。
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        string first = fixture.WritePng("first.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, first, null));
        Assert.Equal(1, gateCalls);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(2, gateCalls);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(3, gateCalls);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, gateCalls);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(4, gateCalls);
        Assert.Equal(1, fixture.Window.WatchQueuedChangeCountForTest);

        // 积压没有被丢弃：调度恢复后，下一条事件立即把积压一并唤醒取走并收敛。
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return true;
        };
        string second = fixture.WritePng("second.png", SKColors.Blue);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, second, null));
        Assert.Equal(5, gateCalls);
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Pump();
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(first, ImageSessionService.PathComparer) &&
            fixture.Session.Folder.SortedPaths.Contains(second, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ClosingWithAPendingWakeRetryDropsTheBacklogWithoutRetrying()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int gateCalls = 0;
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        string added = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, added, null));
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Equal(1, fixture.Window.WatchQueuedChangeCountForTest);

        // 关闭是正常的取消：补偿计时器随租约退役，积压直接丢弃，之后不再有任何投递尝试。
        fixture.Window.Close();
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        Pump();
        Assert.Equal(1, gateCalls);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
    }

    [AvaloniaFact]
    public async Task ClosingWhileWatchAttachIsStillBlockedDisposesTheLateSubscriptionSilently()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red, fixture.DirA);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Watcher.OnWatch = _ =>
        {
            attachEntered.TrySetResult();
            gate.Task.GetAwaiter().GetResult();
        };

        try
        {
            Assert.True(await fixture.Window.OpenFolderAsync(fixture.DirA));

            // 同步点（带超时）：确认挂载线程确实卡在闸门上，再在 UI 线程关闭窗口。
            await attachEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(fixture.Window.ActiveWatchIdForTest > 0);

            // 挂载仍被阻塞时关闭窗口：这是正常的取消，不是运行期故障。
            fixture.Window.Close();
            Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
            int wakesAtClose = fixture.Window.WatchWakePostCountForTest;
            gate.TrySetResult();

            // 迟到的订阅被立即释放；它之后送来的事件与错误都被丢弃，既不唤醒 UI 也不产生告警。
            await WatchFixture.WaitUntilAsync(() => fixture.Watcher.DisposedDirectories.Contains(fixture.DirA));
            var late = Assert.Single(fixture.Watcher.GetSubscriptions(fixture.DirA));
            Assert.True(late.Disposed);
            Assert.Single(fixture.Watcher.DisposedDirectories, dir => ImageSessionService.SamePath(dir, fixture.DirA));

            late.OnChange(new BrowserDirectoryChange(WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "late.png"), null));
            late.OnError(new IOException("late error after close"));
            Pump();
            await Task.Delay(20);
            Pump();
            Assert.Equal(wakesAtClose, fixture.Window.WatchWakePostCountForTest);
            Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
            Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        }
        finally
        {
            // 任何断言失败也要放行被阻塞的挂载线程并等它收尾（最多约 1 秒），避免把线程泄漏给其他用例。
            gate.TrySetResult();
            for (int i = 0; i < 100 && !fixture.Watcher.DisposedDirectories.Contains(fixture.DirA); i++)
            {
                Pump();
                await Task.Delay(10);
            }
        }
    }

    [AvaloniaFact]
    public async Task ClosingDuringAConcurrentEventStormRetiresTheLeaseWithoutDiagnostics()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        var subscription = fixture.Watcher.GetSubscriptions(fixture.DirA)[^1];
        Assert.False(subscription.Disposed);
        int wakesBefore = fixture.Window.WatchWakePostCountForTest;

        // 监听线程持续投递事件，直到测试显式叫停；它跑着的整个期间窗口随时可能被关闭。
        using var stop = new ManualResetEventSlim();
        var emitter = Task.Run(() =>
        {
            for (int i = 0; !stop.IsSet; i++)
            {
                subscription.OnChange(new BrowserDirectoryChange(
                    WatcherChangeTypes.Created, Path.Combine(fixture.DirA, $"race-{i:D5}.png"), null));
            }
        });
        try
        {
            // 同步点（带超时）：确认风暴确实正在并发投递，再在 UI 线程关闭窗口。
            await WatchFixture.WaitUntilAsync(() => fixture.Window.WatchWakePostCountForTest > wakesBefore);
            Assert.False(emitter.IsCompleted);
            fixture.Window.Close();
        }
        finally
        {
            // 任何断言失败也要叫停风暴并等待监听线程收尾。
            stop.Set();
            await emitter;
        }

        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.Equal(0, fixture.Window.WatchQueuedChangeCountForTest);
        Assert.True(Assert.Single(fixture.Watcher.GetSubscriptions(fixture.DirA)).Disposed);
        int wakesAfterClose = fixture.Window.WatchWakePostCountForTest;

        // 关闭后到达的事件不再唤醒 UI；关闭前挂起的唤醒被安全忽略。
        subscription.OnChange(new BrowserDirectoryChange(WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "after-close.png"), null));
        Pump();
        await Task.Delay(20);
        Pump();
        Assert.Equal(wakesAfterClose, fixture.Window.WatchWakePostCountForTest);
        Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
    }

    [AvaloniaFact]
    public async Task RejectedBatchDeliveryIsRequeuedAndConvergesThroughTheCompensatingWake()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // 先展开树节点：之后新子目录出现在树里，只能是被拒的合批重新登记为整目录失效后触发的树重载带来的结果。
        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        var nodeA = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        Directory.CreateDirectory(Path.Combine(fixture.DirA, "anchor-dir"));
        nodeA.IsExpanded = true;
        await nodeA.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeA.ChildrenLoaded);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int escalationsBefore = fixture.Window.WatchOverflowEscalationCountForTest;
        int wholeInvalidationsBefore = fixture.Window.WatchWholeCacheInvalidationCountForTest;
        var lastAppliedBefore = fixture.Window.LastAppliedWatchBatchForTest;
        int gateCalls = 0;

        // 第 2 次投递是防抖到期后的合批投递，这一次被调度器拒绝；唤醒与其后的投递都放行。
        fixture.Window.WatchUiPostGateForTest = _ => Interlocked.Increment(ref gateCalls) != 2;
        string lateDirectory = Path.Combine(fixture.DirA, "late-dir");
        Directory.CreateDirectory(lateDirectory);
        string late = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, lateDirectory, null));
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(2, fixture.Window.WatchQueuedChangeCountForTest);

        // 合批投递被拒：批次没有进入 UI 队列，也没有静默丢失——它以整目录失效（含树重载）重新登记，
        // 并排上一次补偿唤醒。
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(2, gateCalls);
        Assert.Equal(lastAppliedBefore, fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        Assert.True(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);

        // 补偿唤醒只补一次，取走重新登记的整目录失效并重新合批。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        Assert.False(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.Equal(escalationsBefore + 1, fixture.Window.WatchOverflowEscalationCountForTest);

        // 重新合批后的投递恢复：按整目录失效应用（列表 + 树全量重载、缩略图与预览缓存清空）。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);
        Pump();
        Assert.Equal(
            (Overflowed: true, NeedListReload: true, NeedTreeReload: true, InvalidatedPathCount: 0),
            fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current &&
            !ReferenceEquals(current, nodeA) &&
            current.Children.OfType<DirectoryTreeItem>().Any(c =>
                c.DirectoryPath is { } cp && ImageSessionService.SamePath(cp, lateDirectory)));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();

        // 此后没有残留的补偿投递。
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Pump();
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(4, gateCalls);

        // 投递恢复正常后，新事件仍是 1 次唤醒 + 1 次合批，不再升级为整目录失效。
        string next = fixture.WritePng("next.png", SKColors.Orange);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, next, null));
        Assert.Equal(wakesBefore + 4, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(next, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(wakesBefore + 5, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(6, gateCalls);
        Assert.Equal(escalationsBefore + 1, fixture.Window.WatchOverflowEscalationCountForTest);
        Assert.Equal(
            (Overflowed: false, NeedListReload: true, NeedTreeReload: false, InvalidatedPathCount: 1),
            fixture.Window.LastAppliedWatchBatchForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ThrowingBatchDeliveryTwiceRecordsASingleThrottledWarningAndStillConverges()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int wholeInvalidationsBefore = fixture.Window.WatchWholeCacheInvalidationCountForTest;
        var lastAppliedBefore = fixture.Window.LastAppliedWatchBatchForTest;
        int gateCalls = 0;

        // 第 2、4 次投递是两次防抖到期后的合批投递，都在调度器内部抛出异常；唤醒与其余投递放行。
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            int call = Interlocked.Increment(ref gateCalls);
            if (call is 2 or 4)
                throw new InvalidOperationException("模拟合批投递故障");
            return true;
        };
        string first = fixture.WritePng("first.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, first, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));

        // 第一次合批投递抛出：异常没有外泄到合批器的计时器线程，记为 Warning；
        // 批次以整目录失效重新登记并排上补偿唤醒，没有滞留。
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(2, gateCalls);
        Assert.Equal(lastAppliedBefore, fixture.Window.LastAppliedWatchBatchForTest);
        Assert.True(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        var warning = Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        Assert.Contains("目录监听批次投递失败", warning.Message, StringComparison.Ordinal);
        Assert.Equal(typeof(InvalidOperationException).FullName, warning.ExceptionType);

        // 补偿唤醒成功并重新合批；第二次合批投递再次抛出：同一节流窗口内不重复告警，
        // 批次仍在（重新登记为整目录失效），补偿退避加长到 250 ms。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(4, gateCalls);
        Assert.Equal(lastAppliedBefore, fixture.Window.LastAppliedWatchBatchForTest);
        Assert.True(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);

        // 第二次补偿唤醒后的合批投递恢复：列表、树与缓存整目录对账后收敛。
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();
        Assert.Equal(wakesBefore + 4, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(6, gateCalls);
        Assert.Equal(
            (Overflowed: true, NeedListReload: true, NeedTreeReload: true, InvalidatedPathCount: 0),
            fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(first, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();

        // 没有残留的补偿投递；整个故障期间只有一条节流 Warning。
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Pump();
        Assert.Equal(wakesBefore + 4, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(6, gateCalls);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.False(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task RejectedWatchErrorDeliveryIsDeferredAndHandledOnTheCompensatingWake()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        long leaseId = fixture.Window.ActiveWatchIdForTest;

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int gateCalls = 0;

        // 第 1 次投递是监听错误处理的投递，被调度器拒绝；之后的投递放行。
        fixture.Window.WatchUiPostGateForTest = _ => Interlocked.Increment(ref gateCalls) != 1;
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));

        // 错误处理没有进入 UI 队列：租约尚未退役、没有排上重连，错误被保留并排上补偿唤醒。
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(leaseId, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);

        // 补偿唤醒取到这条待处理的错误：按正常错误路径退役租约、整目录对账并排上重连。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Pump();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        var warning = Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        Assert.Contains("目录监听中断", warning.Message, StringComparison.Ordinal);

        // 退避到期后的重连投递恢复正常：重新起租，新事件照常收敛，错误只记录一次。
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(wakesBefore + 2, fixture.Window.WatchWakePostCountForTest);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.LastAttachedDirectory is { } attached &&
            ImageSessionService.SamePath(attached, fixture.DirA) &&
            fixture.LastAttachedWatchId == fixture.Window.ActiveWatchIdForTest &&
            fixture.Window.ActiveWatchIdForTest > 0);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        string late = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Assert.Equal(wakesBefore + 3, fixture.Window.WatchWakePostCountForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(wakesBefore + 4, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(5, gateCalls);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task RejectedReconnectDeliveryIsRetriedWithoutStrandingTheBackoff()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // 监听出错：租约退役，进入 1 s 退避等待（这一段的投递都正常）。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int watchCallsBefore = fixture.Watcher.WatchCalls;
        int gateCalls = 0;

        // 第 1 次投递是退避到期后的重连投递，被调度器拒绝；之后的投递放行。
        fixture.Window.WatchUiPostGateForTest = _ => Interlocked.Increment(ref gateCalls) != 1;
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));

        // 重连没有进入 UI 队列：不会永远停在这一轮退避里，按 50 ms 排上一次补偿投递。
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(1, gateCalls);
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.True(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.Equal(watchCallsBefore, fixture.Watcher.WatchCalls);

        // 补偿投递成功：重新起租，补偿计时器不再残留，之后不会重复重连。
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.LastAttachedDirectory is { } attached &&
            ImageSessionService.SamePath(attached, fixture.DirA) &&
            fixture.LastAttachedWatchId == fixture.Window.ActiveWatchIdForTest &&
            fixture.Window.ActiveWatchIdForTest > 0);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Pump();
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        Assert.Equal(wakesBefore + 1, fixture.Window.WatchWakePostCountForTest);
        Assert.Equal(2, gateCalls);

        // 被拒本身不告警：整个过程中只有监听出错那一条 Warning，没有重连投递失败的记录。
        var warning = Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        Assert.Contains("目录监听中断", warning.Message, StringComparison.Ordinal);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ExhaustedReconnectDeliveryStopsWithoutSpinningAndTheNextSyncPointRestartsTheLease()
    {
        using var fixture = new WatchFixture();
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);

        int wakesBefore = fixture.Window.WatchWakePostCountForTest;
        int watchCallsBefore = fixture.Watcher.WatchCalls;
        int gateCalls = 0;

        // 调度器持续拒绝：50 / 250 / 1000 ms 三次补偿全部用尽。
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, gateCalls);
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(2, gateCalls);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(3, gateCalls);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, gateCalls);
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);

        // 预算用尽即停：这次重连标记为搁浅，不再排补偿计时器，时间继续走也不会自旋重试。
        Assert.True(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(4, gateCalls);
        Assert.Equal(watchCallsBefore, fixture.Watcher.WatchCalls);
        Assert.Equal(wakesBefore, fixture.Window.WatchWakePostCountForTest);

        // 调度器恢复后的下一个同步点（等价于兜底刷新提交 / 恢复可见，不先取消退避）不再把搁浅的重连
        // 当成"退避等待中"，直接重新起租。
        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.LastAttachedDirectory is { } attached &&
            ImageSessionService.SamePath(attached, fixture.DirA) &&
            fixture.LastAttachedWatchId == fixture.Window.ActiveWatchIdForTest &&
            fixture.Window.ActiveWatchIdForTest > 0);
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);

        // 新租约工作正常：事件合并为 1 次唤醒 + 1 次合批后收敛。
        int wakesAfterResync = fixture.Window.WatchWakePostCountForTest;
        string late = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Assert.Equal(wakesAfterResync + 1, fixture.Window.WatchWakePostCountForTest);
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(wakesAfterResync + 2, fixture.Window.WatchWakePostCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task NewLocationWinsWhileReloadRestoresExpandedChildren()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        Directory.CreateDirectory(Path.Combine(fixture.DirA, "child"));
        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await tree.ShowLocationAsync(fixture.DirA);
        var selected = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        selected.IsExpanded = true;
        await selected.LoadChildrenAsync();

        Task? replacement = null;
        tree.DirectoryChildrenLoaded += (path, _) =>
        {
            if (ImageSessionService.SamePath(path, fixture.DirA))
                replacement = tree.ShowLocationAsync(fixture.DirB);
        };
        await tree.ShowLocationAsync(fixture.DirA, reload: true);
        Assert.NotNull(replacement);
        await replacement;
        Assert.Equal(fixture.DirB, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
    }

    [AvaloniaFact]
    public async Task ClosingDuringClassificationPreventsLateWatchWake()
    {
        using var fixture = new WatchFixture();
        string target = Path.Combine(fixture.DirA, "late.png");
        bool closed = false;
        fixture.Window.WatchDirectoryProbeForTest = path =>
        {
            if (path == target)
            {
                fixture.Window.Close();
                closed = true;
            }
            return false;
        };
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        int before = fixture.Window.WatchWakePostCountForTest;
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, target, null));
        Assert.True(closed);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.Equal(before, fixture.Window.WatchWakePostCountForTest);
    }

    [AvaloniaFact]
    public async Task UnstableDirectorySnapshotDuringClassificationEscalatesToWholeDirectoryInvalidation()
    {
        using var fixture = new WatchFixture(useRootDriveProvider: true);
        Directory.CreateDirectory(Path.Combine(fixture.DirA, "anchor-dir"));
        string oldPath = fixture.WritePng("old.png", SKColors.Red);
        fixture.WritePng("keep.png", SKColors.Blue);
        string target = Path.Combine(fixture.DirA, "target.bmp");
        WriteSolidBmp(target, 64, 64, SKColors.Red);
        DateTime originalMtime = File.GetLastWriteTimeUtc(target);
        long originalLength = new FileInfo(target).Length;

        // 分类期间的目录探测可按需改写已知子目录集合，模拟并发的目录事件 / 列表刷新。
        int unstable = 0;
        int probes = 0;
        fixture.Window.WatchDirectoryProbeForTest = path =>
        {
            Interlocked.Increment(ref probes);
            if (Volatile.Read(ref unstable) != 0)
            {
                fixture.Window.UpdateKnownDirectoriesForTest(fixture.DirA, [Path.Combine(fixture.DirA, "anchor-dir")]);
            }

            return BrowserDirectoryChangeBatcher.ProbeIsDirectory(path);
        };
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        var nodeA = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        nodeA.IsExpanded = true;
        await nodeA.LoadChildrenAsync();
        await WatchFixture.WaitUntilAsync(() => nodeA.ChildrenLoaded);
        fixture.Window.SelectTile(target);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Red) &&
            ReadThumbnailCenterColor(fixture.Window, target) is { } t && IsColorClose(t, SKColors.Red));
        int wholeInvalidationsBefore = fixture.Window.WatchWholeCacheInvalidationCountForTest;
        int escalationsBefore = fixture.Window.WatchOverflowEscalationCountForTest;
        int droppedBefore = fixture.Window.WatchDroppedChangeCountForTest;

        // 集合稳定时：图片重命名只刷新列表（旧、新路径各一条失效路径），不重载树。
        string stablePath = Path.Combine(fixture.DirA, "stable.png");
        File.Move(oldPath, stablePath);
        int probesBefore = Volatile.Read(ref probes);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Renamed, stablePath, oldPath));
        Assert.Equal(probesBefore + 1, Volatile.Read(ref probes));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();
        Assert.Equal(
            (Overflowed: false, NeedListReload: true, NeedTreeReload: false, InvalidatedPathCount: 2),
            fixture.Window.LastAppliedWatchBatchForTest);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(stablePath, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Same(nodeA, tree.SelectedItem);

        // 集合在分类期间持续变化：三次尝试都读到不同版本，不返回可能撕裂的分类结果，
        // 这条事件强制升级为整目录失效——不进入待处理队列、不计入容量丢弃，
        // 走与队列溢出相同的路径（列表与树全量重载、双缓存清空），而不是普通的列表补读。
        // 磁盘上只有被选中文件的同长度、同时间戳覆盖：若只做列表补读，按长度与时间戳的廉价变更检测
        // 会认为文件没变，缩略图与预览都不会更新。
        Volatile.Write(ref unstable, 1);
        WriteSolidBmp(target, 64, 64, SKColors.Blue);
        File.SetLastWriteTimeUtc(target, originalMtime);
        Assert.Equal(originalLength, new FileInfo(target).Length);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Changed, target, null));
        Assert.Equal(probesBefore + 4, Volatile.Read(ref probes));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Pump();
        Assert.Equal(
            (Overflowed: true, NeedListReload: true, NeedTreeReload: true, InvalidatedPathCount: 0),
            fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        Assert.Equal(escalationsBefore + 1, fixture.Window.WatchOverflowEscalationCountForTest);
        Assert.Equal(droppedBefore, fixture.Window.WatchDroppedChangeCountForTest);

        // 双缓存清空后缩略图与预览从磁盘重读（红色变蓝色），树重载为新的节点，选中保持。
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } preview && IsColorClose(preview, SKColors.Blue) &&
            ReadThumbnailCenterColor(fixture.Window, target) is { } thumbnail && IsColorClose(thumbnail, SKColors.Blue));
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current && !ReferenceEquals(current, nodeA));
        await fixture.WaitIdleAsync();
        Assert.Equal(target, fixture.Window.PublishedSelectedPath);

        // 对账之后集合恢复稳定，新事件回到精确失效。
        Volatile.Write(ref unstable, 0);
        string late = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Assert.Equal(
            (Overflowed: false, NeedListReload: true, NeedTreeReload: false, InvalidatedPathCount: 1),
            fixture.Window.LastAppliedWatchBatchForTest);
        Assert.Equal(wholeInvalidationsBefore + 1, fixture.Window.WatchWholeCacheInvalidationCountForTest);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task LateDeniedReconnectDeliveryDoesNotReplaceTheNewGenerationTicketTimerOrBudget()
    {
        using var clock = new RecordingTimeProvider();
        using var script = new UiPostScript();
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // A 代重连的首次投递与第一次补投被拒，第二次补投卡在调度器内部：名额已占用，结果尚未返回。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        script.Enqueue(false, false);
        script.EnqueueCaptured();
        fixture.Window.WatchUiPostGateForTest = _ => script.Next();
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Task blockingAdvance = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(250)));
        using UiPostCapture captured = script.WaitForCapture(0);
        Assert.Equal(3, script.Calls);
        Assert.Equal(3, clock.TimerCount);

        // 取消发生在 A 的投递返回之前：A 的退避计时器随代次释放，B 代照常登记自己的退避。
        script.Enqueue(true);
        fixture.Window.SetDirectoryWatcherForTest(fixture.Watcher);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        await fixture.WaitIdleAsync();
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(4, script.Calls);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.Equal(1, clock.TimerAt(0).DisposeCount);
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(1) },
            clock.DueTimesCreatedSince(3));
        script.Enqueue(true);

        // A 的迟到投递此时才被拒：它不得改写 B 的票据、计时器或预算；B 到期正常重连且只起租一次。
        captured.Deny();
        await blockingAdvance;
        Assert.Equal(4, script.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, script.Calls);
        Assert.Equal(0, clock.TimerAt(3).DisposeCount);
        Pump();
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(3, fixture.Watcher.WatchCalls);
        await fixture.WaitIdleAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        Pump();
        Assert.Equal(5, script.Calls);
        Assert.Equal(3, fixture.Watcher.WatchCalls);
        fixture.Window.Close();
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCount));
    }

    [AvaloniaFact]
    public async Task LateDeniedReconnectDeliveryLeavesTheNewGenerationBudgetAndTimersIntact()
    {
        using var clock = new RecordingTimeProvider();
        using var script = new UiPostScript();
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // A 代重连的第二次补投卡在调度器内部时，B 代已经登记，B 的重连投递与三次补投都会被拒。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        script.Enqueue(false, false);
        script.EnqueueCaptured();
        fixture.Window.WatchUiPostGateForTest = _ => script.Next();
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Task blockingAdvance = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(250)));
        using UiPostCapture captured = script.WaitForCapture(0);
        Assert.Equal(3, script.Calls);
        script.Enqueue(true);
        fixture.Window.SetDirectoryWatcherForTest(fixture.Watcher);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        await fixture.WaitIdleAsync();
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(4, script.Calls);
        script.Enqueue(false, false, false, false);

        // A 的迟到投递此时才被拒：B 的预算不被改写、计时器不被摘除，B 按自己的 50 / 250 / 1000 ms 用尽并搁浅。
        captured.Deny();
        await blockingAdvance;
        Assert.Equal(4, script.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, script.Calls);
        Assert.Equal(0, clock.TimerAt(3).DisposeCount);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(6, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(7, script.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(8, script.Calls);
        Assert.True(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.Equal(2, fixture.Watcher.WatchCalls);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(8, script.Calls);

        // 同步点恢复后正常起租，所有计时器最终恰好释放一次。
        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(3, fixture.Watcher.WatchCalls);
        await fixture.WaitIdleAsync();
        fixture.Window.Close();
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCount));
    }

    [AvaloniaFact]
    public async Task LateSuccessfulReconnectDeliveryOfARetiredGenerationDoesNotResetTheNewBudget()
    {
        using var clock = new RecordingTimeProvider();
        using var script = new UiPostScript();
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        script.Enqueue(false, false);
        script.EnqueueCaptured();
        fixture.Window.WatchUiPostGateForTest = _ => script.Next();
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Task blockingAdvance = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(250)));
        using UiPostCapture captured = script.WaitForCapture(0);
        Assert.Equal(3, script.Calls);
        script.Enqueue(true);
        fixture.Window.SetDirectoryWatcherForTest(fixture.Watcher);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        await fixture.WaitIdleAsync();
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(4, script.Calls);
        script.Enqueue(false, false, false, false);

        // 先让 B 触发首次投递失败并持有补投计时器（预算已消耗 1 次），再放行 A 的迟到投递；
        // A 复核代次后直接退出，不能复位 B 的预算，也不能摘除 B 的计时器，B 仍按 50 / 250 / 1000 ms 用尽并搁浅。
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(5, script.Calls);
        Assert.True(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(0, clock.TimerAt(3).DisposeCount);
        captured.Allow();
        await blockingAdvance;
        Pump();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.Equal(2, fixture.Watcher.WatchCalls);
        Assert.True(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(0, clock.TimerAt(3).DisposeCount);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(6, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(7, script.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(8, script.Calls);
        Assert.True(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(2, fixture.Watcher.WatchCalls);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(8, script.Calls);

        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(3, fixture.Watcher.WatchCalls);
        await fixture.WaitIdleAsync();
        fixture.Window.Close();
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCount));
    }

    [AvaloniaFact]
    public async Task ReconnectPostRetryTimersAreReleasedExactlyOnceOnExpiryCancelAndCancelDuringRegistration()
    {
        using var clock = new RecordingTimeProvider();
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);

        // 正常到期：重连投递成功后整代取消，退避计时器随代次一起释放。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(1, clock.TimerCount);
        RecordingTimer expired = clock.TimerAt(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        Pump();
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(2, fixture.Watcher.WatchCalls);
        Assert.Equal(1, expired.DisposeCount);

        // 取消：退避等待期间同步点重新起租，尚未到期的计时器立即释放。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(2, clock.TimerCount);
        RecordingTimer cancelled = clock.TimerAt(1);
        fixture.Window.SetDirectoryWatcherForTest(fixture.Watcher);
        Assert.Equal(1, cancelled.DisposeCount);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        await fixture.WaitIdleAsync();
        Assert.Equal(3, fixture.Watcher.WatchCalls);

        // 登记期间取消：补投计时器已创建但尚未绑定（两段临界区之间），同步点此时取消，
        // 刚创建的计时器在锁外释放，没有任何回调再触发。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.Equal(3, clock.TimerCount);
        RecordingTimer expiredDuringRegistration = clock.TimerAt(2);
        int gateCalls = 0;
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        using TimerCreationCapture capture = clock.CaptureNextCreatedTimer();
        Task blockingAdvance = Task.Run(() => clock.Advance(TimeSpan.FromSeconds(1)));
        Assert.True(await capture.WaitUntilCreatedAsync());
        Assert.Equal(4, clock.TimerCount);
        RecordingTimer orphaned = clock.TimerAt(3);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(0, expiredDuringRegistration.DisposeCount);

        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.SetDirectoryWatcherForTest(fixture.Watcher);
        Assert.Equal(1, expiredDuringRegistration.DisposeCount);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        capture.Release();
        await blockingAdvance;
        Assert.Equal(1, orphaned.DisposeCount);
        Assert.False(fixture.Window.HasWatchReconnectPostRetryTimerForTest);
        Assert.Equal(4, clock.TimerCount);
        Assert.Equal(1, gateCalls);

        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        await fixture.WaitIdleAsync();
        Assert.Equal(4, fixture.Watcher.WatchCalls);
        clock.Advance(TimeSpan.FromSeconds(30));
        Pump();
        Assert.Equal(1, gateCalls);
        Assert.Equal(4, fixture.Watcher.WatchCalls);
        fixture.Window.Close();
        Assert.All(clock.Timers, timer => Assert.Equal(1, timer.DisposeCount));
    }

    [AvaloniaFact]
    public async Task WatchErrorKeepsItsOwnRetryBudgetAfterWakeAndBatchBudgetsAreExhausted()
    {
        using var clock = new RecordingTimeProvider();
        using var script = new UiPostScript();
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        long leaseId = fixture.Window.ActiveWatchIdForTest;
        int watchCallsBefore = fixture.Watcher.WatchCalls;
        fixture.Window.WatchUiPostGateForTest = _ => script.Next();

        // 普通唤醒的预算先被用尽：首次唤醒与三次补偿全部被拒，积压升级为整目录失效后停下。
        script.Enqueue(false, false, false, false);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(
            WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "b.png"), null));
        Assert.Equal(1, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, script.Calls);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.True(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.Equal(leaseId, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);

        // 接着是合批投递的预算：三次合批投递全部被拒（唤醒与其余投递放行），同样用尽后停下。
        script.Enqueue(true, false, true, false, true, false, true, false);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(
            WatcherChangeTypes.Created, Path.Combine(fixture.DirA, "c.png"), null));
        Assert.Equal(5, script.Calls);
        Pump();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(6, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(7, script.Calls);
        Pump();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(8, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.Equal(9, script.Calls);
        Pump();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(10, script.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(11, script.Calls);
        Pump();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.Equal(12, script.Calls);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.True(fixture.Window.HasPendingWatchOverflowForTest);
        Assert.Equal(leaseId, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);

        // 这时监听出错：错误的处理走它自己的三次补投（50 / 250 / 1000 ms），不受上面两份已用尽的预算影响。
        script.Enqueue(false, false, false, false);
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Assert.Equal(13, script.Calls);
        Assert.True(fixture.Window.HasWatchWakeRetryTimerForTest);
        clock.Advance(TimeSpan.FromMilliseconds(49));
        Assert.Equal(13, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(14, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(14, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(15, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(15, script.Calls);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(16, script.Calls);

        // 错误补投用尽：错误留在租约里，计时停下；租约既没有退役也没有进入退避，被拒的投递不产生告警。
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Equal(leaseId, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(16, script.Calls);

        // 调度器恢复后到达的一条事件取走了挂起的错误：旧租约退役，退避只登记一次，随后重连成功且只起租一次。
        fixture.Window.WatchUiPostGateForTest = null;
        int timersBefore = clock.TimerCount;
        string late = fixture.WritePng("d.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Pump();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Equal(
            new[] { TimeSpan.FromSeconds(1) },
            clock.DueTimesCreatedSince(timersBefore));
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        clock.Advance(TimeSpan.FromSeconds(1));
        Pump();
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task ExhaustedWatchErrorRetriesKeepTheErrorUntilTheNextSyncPoint()
    {
        using var clock = new RecordingTimeProvider();
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var fixture = new WatchFixture(recordingClock: clock);
        fixture.WritePng("a.png", SKColors.Red);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        long leaseId = fixture.Window.ActiveWatchIdForTest;
        int watchCallsBefore = fixture.Watcher.WatchCalls;

        // 错误处理的首次投递与三次补投全部被拒。
        int gateCalls = 0;
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Assert.Equal(1, gateCalls);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, gateCalls);

        // 预算用尽：错误留在租约里，故障的监听此后永久沉默也不会再有任何投递；
        // 租约没有退役、没有退避，也没有告警。
        Assert.False(fixture.Window.HasWatchWakeRetryTimerForTest);
        Assert.Equal(leaseId, fixture.Window.ActiveWatchIdForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(4, gateCalls);

        // 调度器恢复后的下一个同步点接管：旧租约退役并进入退避（告警这时才出现），退避等待中重复同步不会提前起租。
        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);
        fixture.Window.ResyncDirectoryWatchForTest();
        Pump();
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.Equal(watchCallsBefore, fixture.Watcher.WatchCalls);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.Single(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Warning);

        // 退避到期后重连成功，新租约照常工作。
        clock.Advance(TimeSpan.FromSeconds(1));
        Pump();
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        string late = fixture.WritePng("late.png", SKColors.Green);
        fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, late, null));
        Pump();
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await WatchFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(late, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        fixture.Window.Close();
    }

    [AvaloniaFact]
    public async Task StalledReconnectResumesWithReconnectSemanticsAndDoesNotCarryOverToAnotherDirectory()
    {
        using var clock = new RecordingTimeProvider();
        using var fixture = new WatchFixture(useRootDriveProvider: true, recordingClock: clock);
        string target = Path.Combine(fixture.DirA, "target.bmp");
        WriteSolidBmp(target, 64, 64, SKColors.Red);
        DateTime originalMtime = File.GetLastWriteTimeUtc(target);
        fixture.WritePng("keep.png", SKColors.Blue);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirA);
        var tree = fixture.Window.FindControl<DirectoryTree>("Folders")!;
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem item &&
            item.DirectoryPath is { } p &&
            ImageSessionService.SamePath(p, fixture.DirA));
        fixture.Window.SelectTile(target);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Red) &&
            ReadThumbnailCenterColor(fixture.Window, target) is { } t && IsColorClose(t, SKColors.Red));
        await fixture.WaitIdleAsync();
        int watchCallsBefore = fixture.Watcher.WatchCalls;
        DirectoryTreeItem nodeBeforeResume = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);

        // 监听出错后重连投递持续被拒，三次补偿用尽：这次重连搁浅。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        int gateCalls = 0;
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(4, gateCalls);
        Assert.True(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.Equal(0, fixture.Window.ActiveWatchIdForTest);

        // 搁浅期间磁盘上只有被选中文件的同长度、同时间戳覆盖：没有租约，也就没有任何事件。
        // 出错时登记的列表对账还没提交（它要等 UI 线程空闲才落地），新内容此刻没有任何人看过。
        WriteSolidBmp(target, 64, 64, SKColors.Blue);
        File.SetLastWriteTimeUtc(target, originalMtime);

        // 调度器恢复后的同步点按重连语义重新起租：双缓存清空、树对账，缩略图与预览由红变蓝，选中保持。
        fixture.Window.WatchUiPostGateForTest = null;
        fixture.Window.ResyncDirectoryWatchForTest();
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        await fixture.WaitForWatchAttachAsync(fixture.DirA);
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        await fixture.WaitIdleAsync();

        // 出错对账的提交与再一次显式同步都落在健康租约上：普通同步点，不得重复起租。
        fixture.Window.ResyncDirectoryWatchForTest();
        await fixture.WaitIdleAsync();
        Assert.Equal(watchCallsBefore + 1, fixture.Watcher.WatchCalls);
        await WatchFixture.WaitUntilAsync(() =>
            ReadPreviewCenterColor(fixture.Window) is { } p && IsColorClose(p, SKColors.Blue) &&
            ReadThumbnailCenterColor(fixture.Window, target) is { } t && IsColorClose(t, SKColors.Blue));
        await WatchFixture.WaitUntilAsync(() =>
            tree.SelectedItem is DirectoryTreeItem current && !ReferenceEquals(current, nodeBeforeResume));
        await fixture.WaitIdleAsync();
        Assert.Equal(target, fixture.Window.PublishedSelectedPath);

        // 搁浅状态不跨目录：A 目录再次搁浅后切到 B，B 按普通起租，退避预算也从 1 秒开始。
        fixture.Watcher.EmitError(fixture.DirA, new IOException("buffer overflow"));
        Pump();
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        fixture.Window.WatchUiPostGateForTest = _ =>
        {
            Interlocked.Increment(ref gateCalls);
            return false;
        };
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(fixture.Window.HasStalledWatchReconnectForTest);
        fixture.Window.WatchUiPostGateForTest = null;
        fixture.WritePng("b.png", SKColors.Green, fixture.DirB);
        await fixture.OpenAndWaitForWatchAsync(fixture.DirB);
        Assert.False(fixture.Window.HasStalledWatchReconnectForTest);
        Assert.False(fixture.Window.HasWatchRetryTimerForTest);
        Assert.True(
            fixture.Window.ActiveWatchDirectoryForTest is { } active && ImageSessionService.SamePath(active, fixture.DirB));

        // B 目录出错后的退避是全新的 1 秒，不是 A 目录用剩的预算。
        fixture.Watcher.EmitError(fixture.DirB, new IOException("buffer overflow"));
        Pump();
        Assert.True(fixture.Window.HasWatchRetryTimerForTest);
        Assert.Equal(TimeSpan.FromSeconds(1), clock.Timers[^1].DueTime);
        fixture.Window.Close();
    }

    private static void EmitStorm(WatchFixture fixture, string realFile, string prefix, int count)
    {
        for (int i = 0; i < count; i++)
        {
            string path = i == 0 ? realFile : Path.Combine(fixture.DirA, $"{prefix}-{i:D5}.png");
            fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, path, null));
        }
    }

    /// <summary>
    /// 发出一次必然溢出的风暴：前 <see cref="BrowserWindow.WatchPendingCapacityForTest"/> 条是不存在的占位图片事件，
    /// 恰好填满有界队列；真实文件与真实子目录的事件都排在容量之外，必然被丢弃，
    /// 只能靠溢出升级的整目录失效被看到。
    /// </summary>
    private static void EmitOverflowingStorm(WatchFixture fixture, string realFile, string realDirectory, string prefix, int count)
    {
        int capacity = BrowserWindow.WatchPendingCapacityForTest;
        Assert.True(count > capacity + 2);
        for (int i = 0; i < count; i++)
        {
            string path = i == capacity + 1
                ? realFile
                : i == capacity + 2
                    ? realDirectory
                    : Path.Combine(fixture.DirA, $"{prefix}-{i:D5}.png");
            fixture.Watcher.Emit(fixture.DirA, new BrowserDirectoryChange(WatcherChangeTypes.Created, path, null));
        }
    }

    private static void RaiseWindowBaseEvent(Window window, string methodName)
    {
        var method = typeof(WindowBase).GetMethod(
            methodName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(window, null);
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private static void WriteSamplePng(string path, SKColor color)
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private static void WriteSolidBmp(string path, int width, int height, SKColor color)
    {
        int rowStride = ((width * 3 + 3) / 4) * 4;
        int pixelBytes = rowStride * height;
        int fileSize = 54 + pixelBytes;
        byte[] buffer = new byte[fileSize];
        buffer[0] = (byte)'B';
        buffer[1] = (byte)'M';
        BitConverter.TryWriteBytes(buffer.AsSpan(2, 4), fileSize);
        BitConverter.TryWriteBytes(buffer.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(buffer.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(buffer.AsSpan(18, 4), width);
        BitConverter.TryWriteBytes(buffer.AsSpan(22, 4), height);
        BitConverter.TryWriteBytes(buffer.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(buffer.AsSpan(28, 2), (ushort)24);
        BitConverter.TryWriteBytes(buffer.AsSpan(34, 4), pixelBytes);
        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                int i = rowStart + x * 3;
                buffer[i] = color.Blue;
                buffer[i + 1] = color.Green;
                buffer[i + 2] = color.Red;
            }
        }
        File.WriteAllBytes(path, buffer);
    }

    private static SKColor? ReadPreviewCenterColor(BrowserWindow window) =>
        window.FindControl<Image>("PreviewImage")?.Source is Bitmap bitmap ? ReadCenterColor(bitmap) : null;

    /// <summary>
    /// 读取缩略图磁贴中心像素：<paramref name="path"/> 为 null 时取第一块磁贴，
    /// 否则取文件名说明与之匹配的那块磁贴（目录里还有其他颜色的文件时必须指定）。
    /// </summary>
    private static SKColor? ReadThumbnailCenterColor(BrowserWindow window, string? path = null)
    {
        string? fileName = path is null ? null : Path.GetFileName(path);
        var tile = window.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
            .FirstOrDefault(candidate => fileName is null || TileCaptionMatches(candidate, fileName));
        var image = tile?.GetVisualDescendants().OfType<Image>().FirstOrDefault();
        return image?.Source is Bitmap bitmap ? ReadCenterColor(bitmap) : null;
    }

    private static bool TileCaptionMatches(BrowserWindowThumbnailTile tile, string fileName) =>
        tile.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == fileName);

    private static SKColor? ReadCenterColor(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        using var decoded = SKBitmap.Decode(stream);
        return decoded is null ? null : decoded.GetPixel(decoded.Width / 2, decoded.Height / 2);
    }

    private static bool IsColorClose(SKColor actual, SKColor expected) =>
        Math.Abs(actual.Red - expected.Red) <= 8 &&
        Math.Abs(actual.Green - expected.Green) <= 8 &&
        Math.Abs(actual.Blue - expected.Blue) <= 8;

    private sealed class TempDriveProvider(string root) : IDriveProvider
    {
        public IReadOnlyList<BrowserDrive> GetDrives() => [new BrowserDrive(root, "TestRoot")];
        public BrowserDrive? GetLocationDrive(string directory) => null;
    }

    private sealed class ThrowingDataTransfer : IDataTransfer
    {
        public IReadOnlyList<DataFormat> Formats => throw new InvalidOperationException("drag formats failed");
        public IReadOnlyList<IDataTransferItem> Items => throw new InvalidOperationException("drag items failed");
        public void Dispose() { }
    }

    private sealed class RecordingSink : IEditorDiagnosticsSink
    {
        public ConcurrentQueue<EditorDiagnosticEvent> Entries { get; } = new();
        public void Report(EditorDiagnosticEvent diagnosticEvent) => Entries.Enqueue(diagnosticEvent);
    }

    /// <summary>
    /// 可统计的监听时钟：在手动时钟之上记录每个计时器的创建顺序、延迟与释放次数，
    /// 并允许把一次计时器创建卡在“已创建、尚未交还调用方”的中间态，用来制造登记期间的取消。
    /// </summary>
    private sealed class RecordingTimeProvider : TimeProvider, IDisposable
    {
        private readonly List<RecordingTimer> _timers = [];
        private readonly object _gate = new();
        private readonly DateTimeOffset _startNow = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        private long _monotonicTicks;
        private TimerCreationCapture? _capture;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int TimerCount
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count;
                }
            }
        }

        public IReadOnlyList<RecordingTimer> Timers
        {
            get
            {
                lock (_gate)
                {
                    return _timers.ToArray();
                }
            }
        }

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _monotonicTicks;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _startNow + TimeSpan.FromTicks(_monotonicTicks);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            RecordingTimer timer;
            TimerCreationCapture? capture;
            lock (_gate)
            {
                timer = new RecordingTimer(this, callback, state, _monotonicTicks, dueTime, period);
                _timers.Add(timer);
                capture = _capture;
                _capture = null;
            }

            capture?.WaitForRelease();
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Delta must be non-negative.");

            long targetTicks;
            lock (_gate)
            {
                targetTicks = _monotonicTicks + delta.Ticks;
            }

            while (true)
            {
                RecordingTimer? next = null;
                long fireTicks = long.MaxValue;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.IsDisposed && timer.DueAtTicks is { } due && due <= targetTicks && due < fireTicks)
                        {
                            fireTicks = due;
                            next = timer;
                        }
                    }

                    if (next is null)
                    {
                        // 并发推进时只向前单调推进时钟，避免较早的 Advance 返回时把时间拨回。
                        if (targetTicks > _monotonicTicks)
                        {
                            _monotonicTicks = targetTicks;
                        }

                        return;
                    }

                    if (fireTicks > _monotonicTicks)
                    {
                        _monotonicTicks = fireTicks;
                    }

                    next.ConsumeFiredLocked(fireTicks);
                }

                next.Callback(next.State);
            }
        }

        public RecordingTimer TimerAt(int index)
        {
            lock (_gate)
            {
                return _timers[index];
            }
        }

        public TimeSpan[] DueTimesCreatedSince(int timerCount)
        {
            lock (_gate)
            {
                return _timers.Skip(timerCount).Select(timer => timer.DueTime).ToArray();
            }
        }

        public TimerCreationCapture CaptureNextCreatedTimer()
        {
            lock (_gate)
            {
                var capture = new TimerCreationCapture();
                _capture = capture;
                return capture;
            }
        }

        public bool ChangeTimer(RecordingTimer timer, TimeSpan newDueTime, TimeSpan newPeriod)
        {
            lock (_gate)
            {
                return timer.ApplyChangeLocked(_monotonicTicks, newDueTime, newPeriod);
            }
        }

        public void Dispose()
        {
            TimerCreationCapture? capture;
            lock (_gate)
            {
                capture = _capture;
                _capture = null;
            }

            capture?.Dispose();
        }
    }

    private sealed class RecordingTimer : ITimer
    {
        private readonly RecordingTimeProvider _owner;
        private int _disposeCount;
        private long? _dueAtTicks;
        private long _periodTicks;

        public RecordingTimer(
            RecordingTimeProvider owner,
            TimerCallback callback,
            object? state,
            long nowTicks,
            TimeSpan dueTime,
            TimeSpan period)
        {
            _owner = owner;
            Callback = callback;
            State = state;
            DueTime = dueTime;
            _dueAtTicks = dueTime == Timeout.InfiniteTimeSpan ? null : nowTicks + Math.Max(0, dueTime.Ticks);
            _periodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? -1 : period.Ticks;
        }

        public TimerCallback Callback { get; }
        public object? State { get; }
        public TimeSpan DueTime { get; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool IsDisposed => Volatile.Read(ref _disposeCount) > 0;
        public long? DueAtTicks => _dueAtTicks;

        public void ConsumeFiredLocked(long firedAtTicks)
        {
            _dueAtTicks = _periodTicks > 0 ? firedAtTicks + _periodTicks : null;
        }

        public bool ApplyChangeLocked(long nowTicks, TimeSpan newDueTime, TimeSpan newPeriod)
        {
            if (IsDisposed)
            {
                return false;
            }

            _dueAtTicks = newDueTime == Timeout.InfiniteTimeSpan ? null : nowTicks + Math.Max(0, newDueTime.Ticks);
            _periodTicks = newPeriod == Timeout.InfiniteTimeSpan || newPeriod <= TimeSpan.Zero ? -1 : newPeriod.Ticks;
            return true;
        }

        public bool Change(TimeSpan newDueTime, TimeSpan newPeriod) =>
            _owner.ChangeTimer(this, newDueTime, newPeriod);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// 把一次计时器创建卡在两段临界区之间：创建线程在 <see cref="WaitForRelease"/> 处等到测试放行。
    /// </summary>
    private sealed class TimerCreationCapture : IDisposable
    {
        private readonly ManualResetEventSlim _created = new(false);
        private readonly ManualResetEventSlim _released = new(false);
        private bool _disposed;

        public void WaitForRelease()
        {
            _created.Set();
            try
            {
                _released.Wait();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public Task<bool> WaitUntilCreatedAsync() => Task.Run(WaitUntilCreated);

        public void Release()
        {
            try
            {
                _released.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release();
            _created.Dispose();
            _released.Dispose();
        }

        private bool WaitUntilCreated()
        {
            try
            {
                return _created.Wait(TimeSpan.FromSeconds(5));
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    private enum ScriptedPostResult
    {
        Allow,
        Deny,
        Capture,
    }

    /// <summary>
    /// 可捕获的投递脚本：按入队顺序返回预设结果，用完后一律放行；
    /// 被捕获的那次投递阻塞到测试放行，用来把一次 UI 投递卡在“已占用名额、尚未返回”的中间态。
    /// </summary>
    private sealed class UiPostScript : IDisposable
    {
        private readonly object _gate = new();
        private readonly Queue<ScriptedPostResult> _results = new();
        private readonly List<UiPostCapture> _captures = [];
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public void Enqueue(params bool[] results)
        {
            lock (_gate)
            {
                foreach (bool result in results)
                {
                    _results.Enqueue(result ? ScriptedPostResult.Allow : ScriptedPostResult.Deny);
                }
            }
        }

        public void EnqueueCaptured()
        {
            lock (_gate)
            {
                _results.Enqueue(ScriptedPostResult.Capture);
            }
        }

        public bool Next()
        {
            Interlocked.Increment(ref _calls);
            ScriptedPostResult result;
            lock (_gate)
            {
                result = _results.Count > 0 ? _results.Dequeue() : ScriptedPostResult.Allow;
            }

            if (result != ScriptedPostResult.Capture)
            {
                return result == ScriptedPostResult.Allow;
            }

            var capture = new UiPostCapture();
            lock (_gate)
            {
                _captures.Add(capture);
            }

            return capture.WaitForRelease();
        }

        public UiPostCapture WaitForCapture(int index)
        {
            long deadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < deadline)
            {
                UiPostCapture? capture;
                lock (_gate)
                {
                    capture = index < _captures.Count ? _captures[index] : null;
                }

                if (capture is { IsArrived: true })
                {
                    return capture;
                }

                Thread.Sleep(10);
            }

            throw new TimeoutException("Timed out waiting for a captured UI post.");
        }

        public void Dispose()
        {
            UiPostCapture[] captures;
            lock (_gate)
            {
                captures = [.. _captures];
            }

            foreach (UiPostCapture capture in captures)
            {
                capture.Dispose();
            }
        }
    }

    /// <summary>
    /// 一次被捕获的 UI 投递：投递线程停在 <see cref="WaitForRelease"/>，测试用 <see cref="Allow"/> 或 <see cref="Deny"/> 决定它的返回值。
    /// </summary>
    private sealed class UiPostCapture : IDisposable
    {
        private readonly ManualResetEventSlim _arrived = new(false);
        private readonly ManualResetEventSlim _released = new(false);
        private bool _result;
        private bool _disposed;

        public bool IsArrived => _arrived.IsSet;

        public bool WaitForRelease()
        {
            _arrived.Set();
            try
            {
                _released.Wait();
            }
            catch (ObjectDisposedException)
            {
            }

            return _result;
        }

        public void Allow() => Release(result: true);

        public void Deny() => Release(result: false);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Release(result: false);
            _arrived.Dispose();
            _released.Dispose();
        }

        private void Release(bool result)
        {
            _result = result;
            try
            {
                _released.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private sealed class FakeDirectoryWatcher : IBrowserDirectoryWatcher
    {
        private readonly Lock _gate = new();
        private readonly List<Subscription> _subscriptions = [];
        public ConcurrentBag<string> DisposedDirectories { get; } = [];
        public Action<string>? OnWatch { get; set; }
        public int WatchCalls { get; private set; }

        public IDisposable Watch(
            string directory,
            Action<BrowserDirectoryChange> onChange,
            Action<Exception> onError)
        {
            lock (_gate) WatchCalls++;
            OnWatch?.Invoke(directory);
            var sub = new Subscription(this, directory, onChange, onError);
            lock (_gate) _subscriptions.Add(sub);
            return sub;
        }

        public List<Subscription> GetSubscriptions(string directory)
        {
            lock (_gate)
            {
                return _subscriptions.Where(s => ImageSessionService.SamePath(s.Directory, directory)).ToList();
            }
        }

        public void Emit(string directory, BrowserDirectoryChange change)
        {
            List<Subscription> targets;
            lock (_gate)
            {
                targets = _subscriptions.Where(s => !s.Disposed && ImageSessionService.SamePath(s.Directory, directory)).ToList();
            }
            foreach (var sub in targets) sub.OnChange(change);
        }

        public void EmitError(string directory, Exception error)
        {
            List<Subscription> targets;
            lock (_gate)
            {
                targets = _subscriptions.Where(s => !s.Disposed && ImageSessionService.SamePath(s.Directory, directory)).ToList();
            }
            foreach (var sub in targets) sub.OnError(error);
        }

        public sealed class Subscription(
            FakeDirectoryWatcher owner,
            string directory,
            Action<BrowserDirectoryChange> onChange,
            Action<Exception> onError) : IDisposable
        {
            public string Directory { get; } = directory;
            public Action<BrowserDirectoryChange> OnChange { get; } = onChange;
            public Action<Exception> OnError { get; } = onError;
            public bool Disposed { get; private set; }

            public void Dispose()
            {
                bool mark;
                lock (owner._gate)
                {
                    mark = !Disposed;
                    Disposed = true;
                }
                if (mark) owner.DisposedDirectories.Add(Directory);
            }
        }
    }

    private sealed class WatchFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"lv6-watch-auto-{Guid.NewGuid():N}");
        public string DirA { get; }
        public string DirB { get; }
        public ImageSessionService Session { get; } = new();
        public FakeDirectoryWatcher Watcher { get; } = new();
        public BrowserDirectoryWatcherTests.ManualTimeProvider Clock { get; } = new();
        public BrowserWindow Window { get; }
        public int ReadCount { get; private set; }

        public long LastAttachedWatchId { get; private set; }
        public string? LastAttachedDirectory { get; private set; }

        public WatchFixture(int height = 640, bool useRootDriveProvider = false, RecordingTimeProvider? recordingClock = null)
        {
            DirA = Path.Combine(Root, "A");
            DirB = Path.Combine(Root, "B");
            Directory.CreateDirectory(DirA);
            Directory.CreateDirectory(DirB);
            IDriveProvider? driveProvider = useRootDriveProvider ? new TempDriveProvider(Root) : null;
            TimeProvider clock = recordingClock is null ? Clock : (TimeProvider)recordingClock;
            Window = new BrowserWindow(Session, null, driveProvider, Watcher, clock)
            {
                Width = 1000,
                Height = height
            };
            Window.FolderReadStartedForTest += (_, _) => ReadCount++;
            Window.DirectoryWatchAttachedForTest += (id, dir) =>
            {
                LastAttachedWatchId = id;
                LastAttachedDirectory = dir;
            };
            Window.Show();
            Pump();
        }

        public ScrollViewer? FindListingScrollViewer()
        {
            var list = Window.FindControl<ListBox>("ThumbnailRows");
            return list?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        }

        public string WritePng(string name, SKColor color, string? dir = null)
        {
            string path = Path.Combine(dir ?? DirA, name);
            WriteSamplePng(path, color);
            return path;
        }

        public async Task OpenAndWaitForWatchAsync(string dir)
        {
            Assert.True(await Window.OpenFolderAsync(dir));
            await WaitUntilAsync(() =>
                LastAttachedDirectory is { } d &&
                LastAttachedWatchId == Window.ActiveWatchIdForTest &&
                ImageSessionService.SamePath(d, dir) &&
                !Window.HasActiveFolderRead);
            await WaitIdleAsync();
        }

        /// <summary>等待 <paramref name="directory"/> 的新租约挂载完成（用于重连、同步点重新起租等不换文件夹的路径）。</summary>
        public Task WaitForWatchAttachAsync(string directory) =>
            WaitUntilAsync(() =>
                LastAttachedDirectory is { } d &&
                LastAttachedWatchId == Window.ActiveWatchIdForTest &&
                Window.ActiveWatchIdForTest > 0 &&
                ImageSessionService.SamePath(d, directory));

        public async Task WaitIdleAsync()
        {
            for (int i = 0; i < 40; i++)
            {
                Pump();
                if (!Window.HasActiveFolderRead && !Window.HasAnyPendingTreeReloadForTest)
                    return;
                await Task.Delay(10);
            }

            Assert.Fail("Timed out waiting for browser window to become idle.");
        }

        public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Pump();
                if (condition())
                    return;
                await Task.Delay(10);
            }

            Pump();
            Assert.True(condition(), "Timed out waiting for condition.");
        }

        public void Dispose()
        {
            Window.Close();
            if (Directory.Exists(Root))
            {
                try
                {
                    Directory.Delete(Root, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
