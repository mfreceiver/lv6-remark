using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lv6.Remark.Core;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private static readonly CompositeFormat StatusRetentionFolderCountFormat =
        CompositeFormat.Parse(Strings.Browser_FolderImageCount);
    private static readonly CompositeFormat StatusRetentionReadFailedFormat =
        CompositeFormat.Parse(Strings.Browser_ReadFailedStatus);
    private static readonly CompositeFormat StatusRetentionExportedToPathFormat =
        CompositeFormat.Parse(Strings.MainViewModel_ExportedToPathFormat);

    private static string FormatExpectedFolderCount(int count) =>
        string.Format(CultureInfo.CurrentCulture, StatusRetentionFolderCountFormat, count);

    private static string FormatExpectedExportNotice(string exported) =>
        string.Format(CultureInfo.CurrentCulture, StatusRetentionExportedToPathFormat, exported, string.Empty);

    private static string FormatExpectedReadFailedStatus(int count) =>
        string.Format(CultureInfo.CurrentCulture, StatusRetentionReadFailedFormat, FormatExpectedFolderCount(count));

    private static string FormatExpectedFolderUnreadable(string directory) =>
        string.Format(CultureInfo.CurrentCulture, FolderUnreadableFormat, directory);

    private static void AssertBlockingIsolationMetadataCleared(R12Fixture f)
    {
        Assert.True(f.Window.IsBlockingReadPendingForTest);
        Assert.Null(f.Rows.ItemsSource);
        Assert.Equal(PublishedListing.Empty, f.Window.PublishedListingForTest);
        Assert.False(f.Window.CanTransfer);
        Assert.Null(ToolTip.GetTip(f.StatusText));
        Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(f.StatusText)));
    }

    private sealed class ControlledPreviewImporter : IImageImportDispatcher
    {
        private readonly string _gatedPath;
        internal TaskCompletionSource PreviewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PreviewRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailPreview { get; set; } = true;

        internal ControlledPreviewImporter(string gatedPath) => _gatedPath = gatedPath;

        public async Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct)
        {
            if (request.Purpose == ImportPurpose.Preview &&
                ImageSessionService.PathComparer.Equals(request.Path, _gatedPath))
            {
                PreviewStarted.TrySetResult();
                await PreviewRelease.Task.WaitAsync(ct);
                if (FailPreview)
                {
                    throw new IOException("simulated late preview decode failure");
                }
            }

            return new DisplayImage(new ImageInfo(1, 1, 0, 0), new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[3]));
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadPreservesActiveTransferStatus()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var copyEntered = f.CreateGate();
        var copyRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            copyEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(copyRelease);
            return originalOpen(target);
        };

        Task paste = f.Window.PasteFilesAsync();
        var read = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, read);
        Task<bool>? nav = null;
        try
        {
            await R13Within(copyEntered.Task, "copy entered");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
            await read.Enter();

            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);
        }
        finally
        {
            copyRelease.TrySetResult();
            read.Release.TrySetResult();
            if (nav is not null)
            {
                await R13Within(nav, "cleanup nav");
            }
            await R13Within(paste, "cleanup paste");
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadPreservesReportedOperationError()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
        Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

        var (nav, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, nav, hold);
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadPreservesOperationErrorContainingCountLikeDirectoryName()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        string countLikeMissingDir = Path.Combine(f.Paste.Files.Directory, "12张");
        string expectedError = FormatExpectedFolderUnreadable(countLikeMissingDir);

        Assert.False(await R13Within(f.Window.OpenFolderAsync(countLikeMissingDir, R13Ct), "missing count-like dir fails"));
        Assert.Equal(expectedError, f.Paste.Status);

        // 经不变量监视器核对：错误文案里的「12张」属于已登记的操作错误，INV-2 按归属放行而不是按正则放行。
        using var monitor = new BrowserInvariantMonitor(f);
        var (nav, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(expectedError, f.Paste.Status);
            monitor.WatchOperation(nav);
            monitor.CheckInstant("count-like operation error held across blocking read");
        }
        finally
        {
            Assert.True(await R13ReleaseNavigationAsync(f, nav, hold));
        }

        monitor.CheckInstant("count-like operation error retired after commit");
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
    }

    /// <summary>
    /// INV-2 阻塞分支只按归属放行四类文本：空文本、当前活动批次的传输提示、当前登记的操作错误，
    /// 以及公布时已在途的这次阻塞读取尚未退出的一次性状态提示（见导出提示用例）。
    /// 旧目录计数、带「无法读取」的计数态、混入提示的旧计数即使塞进 StatusText 也必须被监视器拒绝。
    /// </summary>
    [AvaloniaFact]
    public async Task InvariantMonitorRejectsStaleCountTextsDuringBlockingRead()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        var (nav, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            monitor.WatchOperation(nav);
            monitor.CheckInstant("blocking read with empty status");
            Assert.True(string.IsNullOrEmpty(f.Paste.Status));

            string[] rejected =
            [
                FormatExpectedFolderCount(1),
                FormatExpectedReadFailedStatus(1),
                FormatExpectedFolderCount(1) + " · " + Strings.Transfer_InProgress,
            ];
            foreach (string probe in rejected)
            {
                f.StatusText.Text = probe;
                Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant($"stale text rejected: {probe}"));
            }

            f.StatusText.Text = string.Empty;
            monitor.CheckInstant("blocking read status restored");

            // 读中报告的操作错误按归属放行；混入该错误文案的旧计数不属于任何一类。
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            monitor.CheckInstant("operation error admitted during blocking read");
            f.StatusText.Text = FormatExpectedFolderCount(1) + " · " + Strings.Transfer_CutUnsupported;
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant("count mixed with operation error rejected"));
            f.StatusText.Text = Strings.Transfer_CutUnsupported;
            monitor.CheckInstant("operation error restored");
        }
        finally
        {
            f.StatusText.Text = string.Empty;
            Assert.True(await R13ReleaseNavigationAsync(f, nav, hold));
        }

        monitor.AssertConverged("stale count probes");
    }

    /// <summary>INV-2 非阻塞待验分支保留原判定：任意位置出现「N 张」即拒绝，包括混入提示的旧计数。</summary>
    [AvaloniaFact]
    public async Task InvariantMonitorRejectsMixedCountTextInNonBlockingStaleState()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
        var coordinator = Assert.IsType<BrowserFolderCoordinator>(
            typeof(BrowserWindow).GetField("_coordinator", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(f.Window));
        coordinator.RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: false);
        Dispatcher.UIThread.RunJobs();

        Assert.True(f.Window.HasStalePendingListingForTest);
        Assert.False(f.Window.IsBlockingReadPendingForTest);
        Assert.Null(f.Rows.ItemsSource);
        Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        monitor.CheckInstant("non-blocking stale state admits operation error without count");

        string[] rejected =
        [
            FormatExpectedFolderCount(1) + " · 提示",
            FormatExpectedFolderCount(1),
            FormatExpectedReadFailedStatus(1),
            FormatExpectedFolderCount(1) + " · " + Strings.Transfer_CutUnsupported,
        ];
        foreach (string probe in rejected)
        {
            f.StatusText.Text = probe;
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant($"non-blocking stale text rejected: {probe}"));
        }

        f.StatusText.Text = Strings.Transfer_CutUnsupported;
        monitor.CheckInstant("non-blocking stale status restored");

        // 对照：待验登记经重验提交后回到健康列表态，INV-2 不再介入（计数态本身合法）。
        coordinator.Reconcile();
        await f.WaitSettledAsync();
        Assert.False(f.Window.HasStalePendingListingForTest);
        Assert.Equal(FormatExpectedFolderCount(1), f.Paste.Status);
        monitor.CheckInstant("healthy listing shows folder count");
        monitor.AssertConverged("non-blocking stale probes");
    }

    [AvaloniaFact]
    public async Task BlockingReadOperationErrorRetiresAfterSubsequentHealthyNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);

        var (nav, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        }
        finally
        {
            Assert.True(await R13ReleaseNavigationAsync(f, nav, hold));
        }

        await f.WaitSettledAsync();
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
    }

    [AvaloniaFact]
    public async Task BlockingReadOperationErrorRetiresAfterCommittedBlockingReadThenHealthyNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();

        var (nav, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            AssertBlockingIsolationMetadataCleared(f);
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        }
        finally
        {
            Assert.True(await R13ReleaseNavigationAsync(f, nav, hold));
        }

        await f.WaitSettledAsync();
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

        var (nextNav, nextHold) = await R13StartHeldNavigationAsync(f, f.TargetDir);
        try
        {
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        }
        finally
        {
            Assert.True(await R13ReleaseNavigationAsync(f, nextNav, nextHold));
        }

        await f.WaitSettledAsync();
        Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
    }

    [AvaloniaFact]
    public async Task BlockingReadRetiresCompletedTransferStatusWhenCopyFinishesBeforeRead()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var copyEntered = f.CreateGate();
        var copyRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            copyEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(copyRelease);
            return originalOpen(target);
        };

        Task paste = f.Window.PasteFilesAsync();
        var read = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, read);
        Task<bool>? nav = null;
        try
        {
            await R13Within(copyEntered.Task, "copy active");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
            await read.Enter();
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            copyRelease.TrySetResult();
            await R13Within(paste, "copy finishes before nav");

            // 复制先结束而阻塞读仍在途：活动传输提示按批次退役，且阻塞期不得露出旧目录计数。
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(string.Empty, f.Paste.Status);

            read.Release.TrySetResult();
            Assert.True(await R13Within(nav, "nav commits after copy"));
            await f.WaitSettledAsync();
            Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            copyRelease.TrySetResult();
            read.Release.TrySetResult();
            if (nav is not null && !nav.IsCompleted)
            {
                await R13Within(nav, "cleanup nav");
            }
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadKeepsActiveTransferStatusAcrossCommitUntilCopyFinishes()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var copyEntered = f.CreateGate();
        var copyRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            copyEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(copyRelease);
            return originalOpen(target);
        };

        Task paste = f.Window.PasteFilesAsync();
        var read = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, read);
        Task<bool>? nav = null;
        try
        {
            await R13Within(copyEntered.Task, "copy active");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
            await read.Enter();
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            read.Release.TrySetResult();
            Assert.True(await R13Within(nav, "nav commits while copy active"));
            await f.WaitSettledAsync();
            Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
            // 复制后结束：目录已提交，但复制仍在途，传输提示持续保留直到批次收尾。
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            copyRelease.TrySetResult();
            await R13Within(paste, "copy finishes after nav");
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            copyRelease.TrySetResult();
            read.Release.TrySetResult();
            if (nav is not null && !nav.IsCompleted)
            {
                await R13Within(nav, "cleanup nav");
            }
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadTransferFinishPreservesNewerOperationError()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var copyEntered = f.CreateGate();
        var copyRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            copyEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(copyRelease);
            return originalOpen(target);
        };

        Task paste = f.Window.PasteFilesAsync();
        var read = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, read);
        Task<bool>? nav = null;
        try
        {
            await R13Within(copyEntered.Task, "copy active");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
            await read.Enter();

            // 收尾前写入更新的操作错误：复制结束不得误清该错误。
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            copyRelease.TrySetResult();
            await R13Within(paste, "copy exits before nav");
            AssertBlockingIsolationMetadataCleared(f);
            Assert.True(File.Exists(Path.Combine(f.TargetDir, "a.png")));
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 读中写入的新错误跨过本次阻塞读自身提交。
            read.Release.TrySetResult();
            Assert.True(await R13Within(nav, "nav commits"));
            await f.WaitSettledAsync();
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 下一次独立成功阻塞读退役该错误。
            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.TargetDir, R13Ct), "independent next read"));
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            copyRelease.TrySetResult();
            read.Release.TrySetResult();
            if (nav is not null && !nav.IsCompleted)
            {
                await R13Within(nav, "cleanup nav");
            }
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadTransferFinishDeferredErrorReplacesRetiredTransferHint()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var openEntered = f.CreateGate();
        var openRelease = f.CreateGate();
        f.Window.OpenDirectory = _ =>
        {
            openEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(openRelease);
            throw new UnauthorizedAccessException("transfer directory access denied");
        };

        Task paste = f.Window.PasteFilesAsync();
        var read = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, read);
        Task<bool>? nav = null;
        try
        {
            await R13Within(openEntered.Task, "open target entered");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
            await read.Enter();

            // 传输以延迟错误收尾：先按批次退役 Transfer_InProgress，再公布延迟错误并绑定当前阻塞读。
            openRelease.TrySetResult();
            await R13Within(paste, "paste exits with deferred error");
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_Permission, f.Paste.Status);

            read.Release.TrySetResult();
            Assert.True(await R13Within(nav, "nav commits after deferred transfer error"));
            await f.WaitSettledAsync();
            Assert.Equal(Strings.Transfer_Permission, f.Paste.Status);

            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.TargetDir, R13Ct), "next independent read retires"));
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            openRelease.TrySetResult();
            read.Release.TrySetResult();
            if (nav is not null && !nav.IsCompleted)
            {
                await R13Within(nav, "cleanup nav");
            }
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockingReadCancelledReadKeepsOperationErrorWithoutConsumingRetention(bool reportDuringRead)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        if (!reportDuringRead)
        {
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(R13Ct);
        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);
        long generation = f.Session.Folder.Generation;
        Task<bool> navigation = f.Window.OpenFolderAsync(f.OtherDir, cts.Token);

        try
        {
            await hold.Enter();
            if (reportDuringRead)
            {
                f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            }
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            cts.Cancel();
            hold.Release.TrySetResult();
            Assert.False(await R13Within(navigation, "cancelled read exits"));
            await f.WaitSettledAsync();

            Assert.Equal(generation, f.Session.Folder.Generation);
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 取消不消耗退役机会；下一次独立成功阻塞读才退役错误。
            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "next successful blocking read"));
            await f.WaitSettledAsync();
            Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            hold.Release.TrySetResult();
            if (!navigation.IsCompleted)
            {
                await R13Within(navigation, "cleanup cancelled read");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadSameGenerationSelectionAndSidebarRefreshKeepOperationError()
    {
        using var f = new R12Fixture();
        string secondOtherFile = f.Paste.Files.Add("other/second.png", R12Fixture.ValidPng);
        await f.InitializeAsync();

        var (navigation, hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            Assert.True(await R13ReleaseNavigationAsync(f, navigation, hold));
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
            long generation = f.Session.Folder.Generation;

            // 同代选图触发 LoadPreviewAsync：不得覆盖错误，也不得消耗保留机会。
            f.Window.SelectTile(f.KeepFile);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(f.KeepFile, f.Window.PublishedListingForTest.SelectedPath);
            Assert.Equal(generation, f.Session.Folder.Generation);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            f.Window.SelectTile(secondOtherFile);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(secondOtherFile, f.Window.PublishedListingForTest.SelectedPath);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 预览收起与展开触发 UpdatePreviewPane(..., refreshPreview: true) → LoadPreviewAsync：不得覆盖错误。
            R13Click(f.Window, "PreviewToggle");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            R13Click(f.Window, "PreviewToggle");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 仍须等待下一次独立成功阻塞读提交才退役。
            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.TargetDir, R13Ct), "independent read retires"));
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            hold.Release.TrySetResult();
            if (!navigation.IsCompleted)
            {
                await R13Within(navigation, "cleanup pinned read");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadSupersededInReadErrorRetiresWhenSupersedingReadCommits()
    {
        using var f = new R12Fixture();
        string thirdDir = Path.Combine(f.Paste.Files.Directory, "third-supersede");
        f.Paste.Files.Add("third-supersede/c.png", R12Fixture.ValidPng);
        await f.InitializeAsync();

        var holdFirst = new R13ReadHold(f.OtherDir, 1);
        var holdSecond = new R13ReadHold(thirdDir, 1);
        R13InstallHold(f, holdFirst, holdSecond);

        Task<bool> firstNav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        Task<bool>? secondNav = null;
        try
        {
            await holdFirst.Enter();
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 独立新阻塞读 R2 取代 R1：R2 在途期间保留错误，R1 非拥有者退出也不影响状态栏。
            secondNav = f.Window.OpenFolderAsync(thirdDir, R13Ct);
            await holdSecond.Enter();
            AssertBlockingIsolationMetadataCleared(f);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            holdFirst.Release.TrySetResult();
            Assert.False(await R13Within(firstNav, "superseded read exits as non-owner"));
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // R2 是独立阻塞读（Id != R1.Id），其成功提交退役绑定在已取代 R1 上的旧错误。
            holdSecond.Release.TrySetResult();
            Assert.True(await R13Within(secondNav, "superseding read commits"));
            await f.WaitSettledAsync();
            Assert.Equal(thirdDir, f.Session.Folder.Directory);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            holdFirst.Release.TrySetResult();
            holdSecond.Release.TrySetResult();
            if (!firstNav.IsCompleted)
            {
                await R13Within(firstNav, "cleanup first nav");
            }
            if (secondNav is not null && !secondNav.IsCompleted)
            {
                await R13Within(secondNav, "cleanup second nav");
            }
        }
    }

    [AvaloniaFact]
    public async Task BlockingReadFailedReadDoesNotRetireToCountAndReportsNewError()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);

        // 1. I/O 失败：不恢复目录张数，替换为新的不可读错误，且下一次成功阻塞读才退役。
        Assert.False(await R13Within(f.Window.OpenFolderAsync(f.MissingDir, R13Ct), "missing dir fails"));
        string unreadable = FormatExpectedFolderUnreadable(f.MissingDir);
        Assert.Equal(unreadable, f.Paste.Status);

        // 2. 非 I/O 异常未被替换为新错误时，失败读取本身也不退役旧错误。
        f.Session.BeforeRefreshForTest = (path, _) =>
            R13SameDir(path, f.OtherDir)
                ? Task.FromException(new InvalidOperationException("simulated non-io read failure"))
                : Task.CompletedTask;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "non-io failure throws"));
        }
        finally
        {
            f.Session.BeforeRefreshForTest = null;
        }
        Assert.Equal(unreadable, f.Paste.Status);

        // 3. 下一次独立成功阻塞读退役该错误。
        Assert.True(await R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "healthy read retires"));
        await f.WaitSettledAsync();
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
    }

    [AvaloniaFact]
    public async Task BlockingReadSameDirectoryReloadFollowsBlockingRetirementSemantics()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();

        // 1. 读前错误 + 同目录阻塞 Reload 成功提交 → 退役并恢复目录张数。
        f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
        Assert.True(await R13Within(f.Window.ReloadFolderAsync(f.TargetDir, R13Ct), "same-dir reload retires pre-read error"));
        await f.WaitSettledAsync();
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);

        // 2. 同目录阻塞 Reload 期间报错 → 跨过该次 Reload 自身提交保留；再经下一次独立同目录 F5 重读退役。
        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        Task<bool> reload = f.Window.ReloadFolderAsync(f.TargetDir, R13Ct);
        try
        {
            await hold.Enter();
            AssertBlockingIsolationMetadataCleared(f);
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(reload, "same-dir reload commits"));
        }
        await f.WaitSettledAsync();
        Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

        Assert.True(await R13Within(f.Window.RefreshAsync(), "F5 same-dir blocking read retires"));
        await f.WaitSettledAsync();
        Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
    }

    [AvaloniaFact]
    public async Task BlockingReadRevalidateFollowsBlockingRetirementSemantics()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();

        // 1. 读前错误 + 待验阻塞重验（Revalidate）成功提交 → 退役并恢复目录张数。
        var revalKinds = new List<FolderReadKind>();
        void OnStartedKind(long _, string directory, FolderReadKind kind)
        {
            if (R13SameDir(directory, f.TargetDir))
            {
                revalKinds.Add(kind);
            }
        }
        f.Window.FolderReadStartedKindForTest += OnStartedKind;
        try
        {
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            var holdFirst = new R13ReadHold(f.TargetDir, 1);
            R13InstallHold(f, holdFirst);
            Task pasteFirst = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: true);
            try
            {
                await holdFirst.Enter();
                AssertBlockingIsolationMetadataCleared(f);
                Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
            }
            finally
            {
                holdFirst.Release.TrySetResult();
                await R13Within(pasteFirst, "first revalidate settles");
            }
            await f.WaitSettledAsync();
            Assert.Contains(FolderReadKind.Revalidate, revalKinds);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);

            // 2. 待验阻塞重验（Revalidate）期间报错 → 跨过该次 Revalidate 自身提交保留；下一次独立成功阻塞读退役。
            revalKinds.Clear();
            var holdSecond = new R13ReadHold(f.TargetDir, 1);
            R13InstallHold(f, holdSecond);
            Task pasteSecond = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: true);
            try
            {
                await holdSecond.Enter();
                AssertBlockingIsolationMetadataCleared(f);
                f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
                Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
            }
            finally
            {
                holdSecond.Release.TrySetResult();
                await R13Within(pasteSecond, "second revalidate settles");
            }
            await f.WaitSettledAsync();
            Assert.Contains(FolderReadKind.Revalidate, revalKinds);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "next read retires after revalidate"));
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            f.Window.FolderReadStartedKindForTest -= OnStartedKind;
        }
    }

    [AvaloniaFact]
    public async Task NonBlockingHiddenWriteRefreshDoesNotRetireOperationError()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var openEntered = f.CreateGate();
        var openRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            openEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(openRelease);
            return originalOpen(target);
        };

        var hiddenRefreshStarted = f.CreateGate();
        long hiddenRefreshReadId = 0;
        void OnReadStartedKind(long id, string directory, FolderReadKind kind)
        {
            if (kind == FolderReadKind.HiddenWriteRefresh && R13SameDir(directory, f.TargetDir))
            {
                hiddenRefreshReadId = id;
                hiddenRefreshStarted.TrySetResult();
            }
        }
        f.Window.FolderReadStartedKindForTest += OnReadStartedKind;

        Task paste = f.Window.PasteFilesAsync();
        try
        {
            await R13Within(openEntered.Task, "paste open entered");
            f.Window.HideForEditor();
            openRelease.TrySetResult();
            await R13Within(paste, "hidden paste completes");
            Assert.True(File.Exists(Path.Combine(f.TargetDir, "a.png")));

            long genBeforeResume = f.Session.Folder.Generation;
            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);

            f.Window.Show();
            f.Window.ResumeBrowsing();

            await R13Within(hiddenRefreshStarted.Task, "hidden write refresh starts");
            Assert.True(await f.WaitReadExitedAsync(hiddenRefreshReadId));
            await f.WaitSettledAsync();

            // 非阻塞维护读取确实已提交新代并收录新文件，但不得退役既有操作错误。
            Assert.True(f.Session.Folder.Generation > genBeforeResume);
            Assert.Equal(2, f.Session.Folder.Files.Count);
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);

            // 后续独立成功阻塞读才退役该操作错误。
            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "blocking read retires after hidden refresh"));
            await f.WaitSettledAsync();
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            f.Window.FolderReadStartedKindForTest -= OnReadStartedKind;
            openRelease.TrySetResult();
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup hidden paste");
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LatePreviewFailureDoesNotOverwriteNewerOperationErrorOrTransferStatus(bool transferStatus)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", R12Fixture.ValidPng);
        string targetFile = files.Add("to/bad.png", R12Fixture.ValidPng);
        string targetDir = Path.GetDirectoryName(targetFile)!;

        var importer = new ControlledPreviewImporter(targetFile);
        var platform = new TestPlatform();
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, importer, files.DriveProvider) { TransferPlatform = platform };
        var copyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? paste = null;
        try
        {
            window.Show();
            Assert.True(await R13Within(window.OpenFolderAsync(targetDir, R13Ct), "open targetDir"));
            var data = new DataTransfer();
            var sourceItem = await window.StorageProvider.TryGetFileFromPathAsync(source);
            data.Add(DataTransferItem.CreateFile(sourceItem!));
            await window.Clipboard!.SetDataAsync(data);

            var statusText = window.FindControl<TextBlock>("StatusText")!;
            var previewMessage = window.FindControl<TextBlock>("PreviewMessage")!;
            var rows = window.FindControl<ListBox>("ThumbnailRows")!;

            window.SelectTile(targetFile);
            await R13Within(importer.PreviewStarted.Task, "preview decode started");
            Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);

            string expectedStatus;
            if (transferStatus)
            {
                var originalOpen = window.OpenDirectory;
                window.OpenDirectory = target =>
                {
                    copyEntered.TrySetResult();
                    R12Fixture.WaitBlockingGate(copyRelease);
                    return originalOpen(target);
                };
                paste = window.PasteFilesAsync();
                await R13Within(copyEntered.Task, "copy entered");
                Assert.True(NavigationTests.RaiseKey(rows, Key.V, KeyModifiers.Control));
                expectedStatus = Strings.Transfer_InProgress;
            }
            else
            {
                expectedStatus = Strings.Transfer_CutUnsupported;
                window.ReportBrowserError(expectedStatus);
            }
            Assert.Equal(expectedStatus, statusText.Text);

            // 放行迟到预览失败：PreviewMessage 更新，但 StatusText 不得被“1 张 · 无法读取”覆盖。
            importer.PreviewRelease.TrySetResult();
            await R13WaitUntil(
                () => previewMessage.Text?.Contains("simulated late preview decode failure", StringComparison.Ordinal) == true,
                "late preview failure reached catch");

            Assert.Equal(expectedStatus, statusText.Text);
        }
        finally
        {
            importer.PreviewRelease.TrySetResult();
            copyRelease.TrySetResult();
            if (paste is not null && !paste.IsCompleted)
            {
                await R13Within(paste, "cleanup transfer");
            }
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PreviewFailureAfterPreReadErrorRetiresShowsReadFailedStatusAndClearsOnNextRead()
    {
        using var files = new BrowserTestFiles();
        string okFile = files.Add("dirA/ok.png", R12Fixture.ValidPng);
        string dirA = Path.GetDirectoryName(okFile)!;
        string badFile = files.Add("dirB/bad.png", R12Fixture.ValidPng);
        string dirB = Path.GetDirectoryName(badFile)!;

        var importer = new ControlledPreviewImporter(badFile);
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, importer, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await R13Within(window.OpenFolderAsync(dirA, R13Ct), "open dirA"));
            var statusText = window.FindControl<TextBlock>("StatusText")!;

            window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            Assert.Equal(Strings.Transfer_CutUnsupported, statusText.Text);

            // 导航到 dirB 提交后读前错误退役；选中 bad.png 预览失败应正常显示“1 张 · 无法读取”。
            Assert.True(await R13Within(window.OpenFolderAsync(dirB, R13Ct), "open dirB"));
            Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);

            window.SelectTile(badFile);
            await R13Within(importer.PreviewStarted.Task, "bad.png preview started");
            importer.PreviewRelease.TrySetResult();
            await R13WaitUntil(() => statusText.Text == FormatExpectedReadFailedStatus(1), "read failed status shown");

            // “1 张 · 无法读取”属于目录计数态：启动下一次阻塞读时必须被清空。
            var hold = new R13ReadHold(dirA, 1);
            R13InstallHoldFor(session, hold);
            Task<bool> backNav = window.OpenFolderAsync(dirA, R13Ct);
            try
            {
                await hold.Enter();
                Assert.True(window.IsBlockingReadPendingForTest);
                Assert.Equal(string.Empty, statusText.Text);
                Assert.Null(ToolTip.GetTip(statusText));
                Assert.True(string.IsNullOrEmpty(AutomationProperties.GetHelpText(statusText)));
            }
            finally
            {
                hold.Release.TrySetResult();
                Assert.True(await R13Within(backNav, "back to dirA"));
            }

            Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);
        }
        finally
        {
            importer.PreviewRelease.TrySetResult();
            session.AfterEnumerationForTest = null;
            window.Close();
        }
    }

    // ───────────── 回归用例：延迟错误顺序、同代预览失败、提交通知异常、传输入口、导出提示 ─────────────

    /// <summary>
    /// 传输错误在隐藏期间排队后，其后又报告了新的操作错误：公布排队错误时不得覆盖更新的错误。
    /// 反向顺序作为对照：后排队的传输错误公布时取代较早的操作错误。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeferredTransferErrorAndOperationErrorReportedWhileHiddenFollowReportOrder(bool transferErrorQueuedFirst)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var openEntered = f.CreateGate();
        var openRelease = f.CreateGate();
        f.Window.OpenDirectory = _ =>
        {
            openEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(openRelease);
            throw new UnauthorizedAccessException("transfer directory access denied");
        };

        Task paste = f.Window.PasteFilesAsync();
        try
        {
            await R13Within(openEntered.Task, "open target entered");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            // 进入编辑器后窗口隐藏：传输收尾推迟到回到浏览之后，结果与错误只排队不公布。
            f.ApplyHide(R12HideMode.HideForEditor);
            if (transferErrorQueuedFirst)
            {
                openRelease.TrySetResult();
                await R13Within(paste, "paste exits with deferred error while hidden");
                Assert.Equal(string.Empty, f.Paste.Status);
                f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            }
            else
            {
                f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
                openRelease.TrySetResult();
                await R13Within(paste, "paste exits with deferred error while hidden");
            }

            f.ResumeAfterHide(R12HideMode.HideForEditor);
            await f.WaitSettledAsync();
            Assert.Equal(transferErrorQueuedFirst ? Strings.Transfer_CutUnsupported : Strings.Transfer_Permission, f.Paste.Status);
        }
        finally
        {
            openRelease.TrySetResult();
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    /// <summary>隐藏期间完成的成功传输：回到浏览后仍公布该批次的结果通知，并保留其后报告的操作错误。</summary>
    [AvaloniaFact]
    public async Task HiddenTransferFinishKeepsQueuedResultToastAndLaterOperationError()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var copyEntered = f.CreateGate();
        var copyRelease = f.CreateGate();
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            copyEntered.TrySetResult();
            R12Fixture.WaitBlockingGate(copyRelease);
            return originalOpen(target);
        };

        Task paste = f.Window.PasteFilesAsync();
        try
        {
            await R13Within(copyEntered.Task, "copy active");
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, f.Paste.Status);

            f.ApplyHide(R12HideMode.HideForEditor);
            copyRelease.TrySetResult();
            await R13Within(paste, "copy finishes while hidden");
            Assert.Equal(string.Empty, f.Paste.Status);
            Assert.Null(f.Paste.Window.Toast.Current);
            Assert.True(File.Exists(Path.Combine(f.TargetDir, "a.png")));

            f.Window.ReportBrowserError(Strings.Transfer_CutUnsupported);
            f.ResumeAfterHide(R12HideMode.HideForEditor);
            await f.WaitSettledAsync();
            Assert.Equal(Strings.Transfer_CutUnsupported, f.Paste.Status);
            Assert.NotNull(f.Paste.Window.Toast.Current);
        }
        finally
        {
            copyRelease.TrySetResult();
            if (!paste.IsCompleted)
            {
                await R13Within(paste, "cleanup paste");
            }
        }
    }

    /// <summary>
    /// 同一浏览代次内，预览失败与零写入传输收尾的先后不改变最终状态栏：
    /// 非计数提示占用状态栏时预览失败只写缓存；状态栏回到计数归属后按当前结果显示「N 张 · 无法读取」。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewFailureAndZeroWriteTransferFinishInSameGenerationBothEndInReadFailedStatus(bool previewFailsFirst)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/note.txt", "not an image"u8.ToArray());
        string targetFile = files.Add("to/bad.png", R12Fixture.ValidPng);
        string targetDir = Path.GetDirectoryName(targetFile)!;

        var importer = new ControlledPreviewImporter(targetFile);
        var platform = new TestPlatform();
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, importer, files.DriveProvider) { TransferPlatform = platform };
        var copyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? paste = null;
        try
        {
            window.Show();
            Assert.True(await R13Within(window.OpenFolderAsync(targetDir, R13Ct), "open targetDir"));
            var data = new DataTransfer();
            var sourceItem = await window.StorageProvider.TryGetFileFromPathAsync(source);
            data.Add(DataTransferItem.CreateFile(sourceItem!));
            await window.Clipboard!.SetDataAsync(data);

            var statusText = window.FindControl<TextBlock>("StatusText")!;
            var previewMessage = window.FindControl<TextBlock>("PreviewMessage")!;
            var rows = window.FindControl<ListBox>("ThumbnailRows")!;

            window.SelectTile(targetFile);
            await R13Within(importer.PreviewStarted.Task, "preview decode started");
            Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);

            var originalOpen = window.OpenDirectory;
            window.OpenDirectory = target =>
            {
                copyEntered.TrySetResult();
                R12Fixture.WaitBlockingGate(copyRelease);
                return originalOpen(target);
            };
            paste = window.PasteFilesAsync();
            await R13Within(copyEntered.Task, "copy entered");
            Assert.True(NavigationTests.RaiseKey(rows, Key.V, KeyModifiers.Control));
            Assert.Equal(Strings.Transfer_InProgress, statusText.Text);

            async Task ReleasePreviewFailureAsync()
            {
                importer.PreviewRelease.TrySetResult();
                await R13WaitUntil(
                    () => previewMessage.Text?.Contains("simulated late preview decode failure", StringComparison.Ordinal) == true,
                    "late preview failure reached catch");
            }

            if (previewFailsFirst)
            {
                // 预览失败先到：只更新预览区与缓存；传输提示收尾后状态栏直接回到缓存的读取失败文案。
                await ReleasePreviewFailureAsync();
                Assert.Equal(Strings.Transfer_InProgress, statusText.Text);
                copyRelease.TrySetResult();
                await R13Within(paste, "zero-write transfer finishes");
                Assert.Equal(FormatExpectedReadFailedStatus(1), statusText.Text);
            }
            else
            {
                // 传输先收尾（零写入，列表未换代）：状态栏回到纯计数；预览随后失败必须补上「无法读取」。
                copyRelease.TrySetResult();
                await R13Within(paste, "zero-write transfer finishes first");
                Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);
                await ReleasePreviewFailureAsync();
                Assert.Equal(FormatExpectedReadFailedStatus(1), statusText.Text);
            }
        }
        finally
        {
            importer.PreviewRelease.TrySetResult();
            copyRelease.TrySetResult();
            if (paste is not null && !paste.IsCompleted)
            {
                await R13Within(paste, "cleanup transfer");
            }
            window.Close();
        }
    }

    /// <summary>
    /// 读取已成功提交后，同步交接（清理待办登记、提交通知）里处理方抛出的异常只记诊断：
    /// 不改写读取返回值、不报告目录无法读取、不留下失败抑制。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadCommitHandoffExceptionsDoNotChangeCommittedReadResult(bool pendingSettledSubscriberThrows)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var diagnostics = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(diagnostics.Enqueue);
        void OnCommitted(FolderReadCommit _) => throw new IOException("commit subscriber failed");
        void OnPendingSettled() => throw new IOException("pending settled subscriber failed");
        try
        {
            string expectedMessage;
            if (pendingSettledSubscriberThrows)
            {
                // 待办登记在本次导航的会话提交通知链里被清理（窗口投影列表时清掉已解决的待验登记）：
                // 清理完成后的收敛通知抛出已知读取异常。
                f.Window.PendingDirectoryChangeSettledForTest += OnPendingSettled;
                Assert.True(R15Coordinator(f).RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: false));
                Assert.True(f.Window.HasStalePendingListingForTest);
                expectedMessage = BrowserFolderCoordinator.CoordinatorPendingSettledNotifyFailedMessage;
            }
            else
            {
                f.Window.FolderReadCommittedForTest += OnCommitted;
                expectedMessage = BrowserFolderCoordinator.CoordinatorCommitNotifyFailedMessage;
            }

            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.OtherDir, R13Ct), "open OtherDir with throwing handoff subscriber"));
            await f.WaitSettledAsync();
            Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
            Assert.False(f.Window.HasFailedSuppressionForTest);
            Assert.False(f.Window.HasStalePendingListingForTest);

            EditorDiagnosticEvent[] handoff =
            [
                .. diagnostics.Where(d => d.Source == nameof(BrowserFolderCoordinator)
                    && d.ExceptionType == typeof(IOException).FullName),
            ];
            EditorDiagnosticEvent recorded = Assert.Single(handoff);
            Assert.Equal(EditorDiagnosticLevel.Warning, recorded.Level);
            Assert.Equal(expectedMessage, recorded.Message);
            Assert.Equal(typeof(IOException).FullName, recorded.ExceptionType);

            // 下一次独立读取不受影响。
            Assert.True(await R13Within(f.Window.OpenFolderAsync(f.TargetDir, R13Ct), "next read after handoff exception"));
            await f.WaitSettledAsync();
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
            Assert.Equal(FormatExpectedFolderCount(f.Session.Folder.Files.Count), f.Paste.Status);
        }
        finally
        {
            f.Window.FolderReadCommittedForTest -= OnCommitted;
            f.Window.PendingDirectoryChangeSettledForTest -= OnPendingSettled;
        }
    }

    /// <summary>同一时段只允许一个批次：传输入口在建批前拒绝交叠，后到的拖放不得覆写批次身份与收尾信号。</summary>
    [AvaloniaFact]
    public async Task OverlappingDropIsRejectedBeforeCreatingSecondBatch()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var openEntered = f.CreateGate();
        var openRelease = f.CreateGate();
        int opens = 0;
        var originalOpen = f.Window.OpenDirectory;
        f.Window.OpenDirectory = target =>
        {
            if (Interlocked.Increment(ref opens) == 1)
            {
                openEntered.TrySetResult();
                R12Fixture.WaitBlockingGate(openRelease);
            }
            return originalOpen(target);
        };
        var targetDirectory = new BrowserTargetDirectory(f.OtherDir, FileObjectId.Read(f.OtherDir));

        Task first = f.Window.DropFilesAsync([new TransferItem(f.SourceFile)], targetDirectory, TransferMode.Copy,
            right: false, default);
        try
        {
            await R13Within(openEntered.Task, "first drop opened target");
            Task second = f.Window.DropFilesAsync([new TransferItem(f.SourceFile)], targetDirectory, TransferMode.Copy,
                right: false, default);
            Assert.True(second.IsCompletedSuccessfully);
            Assert.Equal(1, Volatile.Read(ref opens));

            openRelease.TrySetResult();
            await R13Within(first, "first drop finishes");
            Assert.True(File.Exists(Path.Combine(f.OtherDir, Path.GetFileName(f.SourceFile))));
            Assert.Equal(1, Volatile.Read(ref opens));
        }
        finally
        {
            openRelease.TrySetResult();
            if (!first.IsCompleted)
            {
                await R13Within(first, "cleanup first drop");
            }
        }
    }

    /// <summary>
    /// 导出成功走一次性状态提示，不进入读中错误的保留规则：它只跨过公布时已在途的那次读取
    /// （导出先触发同目录刷新再公布文案）；之后的阻塞读撤行时与旧目录计数一样被清掉，不再恢复。
    /// </summary>
    [AvaloniaFact]
    public async Task ExportSuccessNoticeCrossesItsOwnRefreshReadButIsNotRetainedByLaterBlockingReads()
    {
        using var files = new BrowserTestFiles();
        string project = files.Add("dir/a.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        string secondProject = files.Add("dir/c.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        string dir = Path.GetDirectoryName(project)!;
        string otherDir = files.Add("other/b.png", R12Fixture.ValidPng);
        string other = Path.GetDirectoryName(otherDir)!;

        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider!);
        var holdExportRefresh = new R13ReadHold(dir, 1);
        var holdNav = new R13ReadHold(other, 1);
        var secondExportRefresh = new R13ReadHold(dir, 1);
        Task<bool>? nav = null;
        try
        {
            window.Show();
            Assert.True(await R13Within(window.OpenFolderAsync(dir, R13Ct), "open dir"));
            using var monitor = new BrowserInvariantMonitor(window, session);
            var statusText = window.FindControl<TextBlock>("StatusText")!;

            R13ReadHold?[] holds = [holdExportRefresh, holdNav];
            session.AfterEnumerationForTest = async (path, _) =>
            {
                if (holds.FirstOrDefault(h => h is not null && h.TryEnter(path)) is { } hold)
                {
                    await R12Fixture.WaitAsyncGate(hold.Release, R13Ct);
                }
            };

            Assert.Equal(FormatExpectedFolderCount(2), statusText.Text);
            await window.ExportTileAsync(project, quick: true);
            string exported = Path.ChangeExtension(project, ".tif");
            string notice = FormatExpectedExportNotice(exported);
            Assert.True(File.Exists(exported));
            await holdExportRefresh.Enter();
            Assert.True(window.IsBlockingReadPendingForTest);
            Assert.Equal(notice, statusText.Text);
            Assert.Null(window.RetainedOperationErrorStatusForTest);

            // 导出触发的同目录刷新在途：提示属于这次读取，监视器按归属放行。
            monitor.CheckInstant("export notice during its own refresh read");

            // 独立阻塞读取代导出刷新：撤行清掉一次性提示，不按读中错误保留。
            nav = window.OpenFolderAsync(other, R13Ct);
            await holdNav.Enter();
            Assert.Equal(string.Empty, statusText.Text);
            monitor.CheckInstant("export notice withdrawn by later blocking read");
            statusText.Text = notice;
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant("stale export notice rejected during blocking read"));
            statusText.Text = string.Empty;

            holdExportRefresh.Release.TrySetResult();
            holdNav.Release.TrySetResult();
            Assert.True(await R13Within(nav, "nav commits"));
            nav = null;
            monitor.CheckInstant("export notice not restored after commit");
            Assert.Equal(FormatExpectedFolderCount(1), statusText.Text);

            // 对照：导出提示在自身刷新提交后恢复目录计数，不残留。
            Assert.True(await R13Within(window.OpenFolderAsync(dir, R13Ct), "back to dir"));
            Assert.Equal(FormatExpectedFolderCount(3), statusText.Text);
            session.AfterEnumerationForTest = async (path, _) =>
            {
                if (secondExportRefresh.TryEnter(path))
                {
                    await R12Fixture.WaitAsyncGate(secondExportRefresh.Release, R13Ct);
                }
            };
            await window.ExportTileAsync(secondProject, quick: true);
            string secondExported = Path.ChangeExtension(secondProject, ".tif");
            Assert.True(File.Exists(secondExported));
            await secondExportRefresh.Enter();
            Assert.Equal(FormatExpectedExportNotice(secondExported), statusText.Text);
            monitor.CheckInstant("second export notice during its own refresh read");
            secondExportRefresh.Release.TrySetResult();
            await R13WaitUntil(() => statusText.Text == FormatExpectedFolderCount(4), "count restored after export refresh commit");
            monitor.CheckInstant("export refresh committed");
        }
        finally
        {
            holdExportRefresh.Release.TrySetResult();
            holdNav.Release.TrySetResult();
            secondExportRefresh.Release.TrySetResult();
            session.AfterEnumerationForTest = null;
            if (nav is not null && !nav.IsCompleted)
            {
                await R13Within(nav, "cleanup nav");
            }
            window.Close();
        }
    }

    /// <summary>
    /// 导出成功提示只属于公布时在途的那次刷新读取：读取提交前，同代选图触发的撤行不得提前清掉提示；
    /// 监视器按公布时登记的提示文案核对放行项，状态栏被改写成计数、混入计数的提示或未登记的提示都必须被拒绝。
    /// </summary>
    [AvaloniaFact]
    public async Task ExportSuccessNoticeSurvivesSameGenerationSelectionAndIsComparedWithRegisteredText()
    {
        using var files = new BrowserTestFiles();
        string project = files.Add("dir/a.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        string sibling = files.Add("dir/c.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        string dir = Path.GetDirectoryName(project)!;

        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider!);
        var holdRefresh = new R13ReadHold(dir, 1);
        try
        {
            window.Show();
            Assert.True(await R13Within(window.OpenFolderAsync(dir, R13Ct), "open dir"));
            using var monitor = new BrowserInvariantMonitor(window, session);
            var statusText = window.FindControl<TextBlock>("StatusText")!;
            session.AfterEnumerationForTest = async (path, _) =>
            {
                if (holdRefresh.TryEnter(path)) await R12Fixture.WaitAsyncGate(holdRefresh.Release, R13Ct);
            };

            Assert.Equal(FormatExpectedFolderCount(2), statusText.Text);
            await window.ExportTileAsync(project, quick: true);
            string notice = FormatExpectedExportNotice(Path.ChangeExtension(project, ".tif"));
            await holdRefresh.Enter();
            Assert.True(window.IsBlockingReadPendingForTest);
            Assert.Equal(notice, statusText.Text);
            Assert.Equal(notice, window.InFlightStatusNoticeForTest);

            // 读取提交前同代选图：撤行只清旧目录计数与目录帮助信息，提示仍属于在途的这次读取。
            string other = window.SelectedPath == project ? sibling : project;
            window.SelectTile(other);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(other, window.SelectedPath);
            Assert.True(window.IsBlockingReadPendingForTest);
            Assert.Equal(notice, statusText.Text);
            Assert.Equal(notice, window.InFlightStatusNoticeForTest);
            Assert.Null(ToolTip.GetTip(statusText));
            monitor.CheckInstant("export notice kept across same-generation selection");

            // 放行项按登记文案核对：普通计数、带提示的计数与未登记的提示都不属于任何一类。
            statusText.Text = FormatExpectedFolderCount(2);
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant("plain count rejected during notice read"));
            statusText.Text = FormatExpectedFolderCount(2) + notice;
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant("count-prefixed notice rejected during notice read"));
            statusText.Text = FormatExpectedExportNotice(project);
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => monitor.CheckInstant("unregistered notice rejected during notice read"));
            statusText.Text = string.Empty;
            monitor.CheckInstant("empty text accepted during notice read");

            holdRefresh.Release.TrySetResult();
            await R13WaitUntil(() => statusText.Text == FormatExpectedFolderCount(3), "count restored after export refresh commit");
            Assert.Null(window.InFlightStatusNoticeForTest);
            monitor.CheckInstant("export refresh committed");
        }
        finally
        {
            holdRefresh.Release.TrySetResult();
            session.AfterEnumerationForTest = null;
            window.Close();
        }
    }

    /// <summary>
    /// 隐藏期间连续两个批次各排入一条传输错误：回到浏览后按入队顺序依次公布，最终显示最后一条，
    /// 与窗口可见时后一条错误覆盖前一条的结果一致。
    /// </summary>
    [AvaloniaFact]
    public async Task DeferredTransferErrorsFromConsecutiveHiddenBatchesDisplayTheLatest()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        int opens = 0;
        f.Window.OpenDirectory = _ => ++opens switch
        {
            1 => throw new UnauthorizedAccessException("first batch denied"),
            _ => throw new PathTooLongException("second batch path too long"),
        };
        var target = new BrowserTargetDirectory(f.TargetDir, f.Session.Folder.DirectoryId);

        f.ApplyHide(R12HideMode.HideForEditor);
        await R13Within(f.Window.DropFilesAsync([new TransferItem(f.SourceFile)], target, TransferMode.Copy, false, default),
            "first batch fails while hidden");
        await R13Within(f.Window.DropFilesAsync([new TransferItem(f.SourceFile)], target, TransferMode.Copy, false, default),
            "second batch fails while hidden");
        Assert.Equal(2, opens);
        // 隐藏期间两条错误都只排队，不写状态栏。
        Assert.NotEqual(Strings.Transfer_Permission, f.Paste.Status);
        Assert.NotEqual(Strings.Transfer_PathTooLong, f.Paste.Status);

        f.ResumeAfterHide(R12HideMode.HideForEditor);
        await f.WaitSettledAsync();
        Assert.Equal(Strings.Transfer_PathTooLong, f.Paste.Status);
        Assert.Equal(Strings.Transfer_PathTooLong, f.Window.RetainedOperationErrorStatusForTest);
    }
}
