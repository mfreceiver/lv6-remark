using System.Globalization;
using System.Text;
using Avalonia.Headless.XUnit;
using Lv6.Remark.Localization;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private static readonly CompositeFormat FolderUnreadableFormat = CompositeFormat.Parse(Strings.Browser_FolderUnreadable);

    [AvaloniaFact]
    public async Task MonitorAuthoritativeSameDirectoryReadFailureCanClearFolder()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        f.Session.BeforeRefreshForTest = (_, _) => Task.FromException(new IOException("authoritative read failure"));

        Assert.False(await R13Within(f.Window.ReloadFolderAsync(f.TargetDir, R13Ct), "owner read fails"));
        Assert.Empty(f.Session.Folder.Directory);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, FolderUnreadableFormat, f.TargetDir), f.Paste.Status);
    }

    [AvaloniaFact]
    public async Task MonitorSameDirectoryReloadDoesNotIncrementNavigationGeneration()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);
        long startNavGen = f.Window.NavigationGeneration;

        Assert.True(await R13Within(f.Window.ReloadFolderAsync(f.TargetDir, R13Ct), "same-directory reload"));
        Assert.Equal(startNavGen, f.Window.NavigationGeneration);
        Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
        monitor.CheckInstant("after-same-directory-reload");
    }

    [AvaloniaFact]
    public async Task MonitorSuspensionWithFreshDemandAndCancelledWaiterDoesNotFalsePositive()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);

        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);

        Task<bool> read = f.Window.OpenFolderAsync(f.TargetDir, R13Ct);
        monitor.WatchOperation(read);
        using var waiterCts = new CancellationTokenSource();
        Task<bool> waiter = f.Window.ReloadFolderAsync(f.TargetDir, waiterCts.Token);
        monitor.WatchRefreshWaiter(waiter, waiterCts.Token);
        try
        {
            await hold.Enter();
            monitor.RecordActualFreshDemand(f.TargetDir);
            long wanted = f.Window.GetRequiredEpochForTest(f.TargetDir);
            Assert.True(wanted > 0);

            // 取消等待者并挂起浏览窗口：挂起撤销读槽但保留新鲜度需求，此时不得误报 INV-4。
            waiterCts.Cancel();
            Assert.False(await R13Within(waiter, "cancelled waiter"));
            f.Window.SuspendBrowsing();
            Assert.False(f.Window.HasActiveFolderRead);
            Assert.Equal(wanted, f.Window.GetRequiredEpochForTest(f.TargetDir));
            monitor.CheckInstant("during-suspended-fresh-demand");

            // 恢复并放行后重新收敛，最终 SampleEpoch 必须满足已登记需求。
            f.Window.ResumeBrowsing();
            hold.Release.TrySetResult();
            Assert.False(await R13Within(read, "revoked read exits"));
            await f.WaitSettledAsync();
            monitor.AssertConverged("after-resume-converged");
            Assert.True(f.Session.Folder.SampleEpoch >= wanted);
        }
        finally
        {
            hold.Release.TrySetResult();
            if (!read.IsCompleted)
                await R13Within(read, "cleanup read");
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MonitorNonOwnerBarrierCapturesSessionAndUiStateAcrossAbandonedReadExit(bool suspend)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var monitor = new BrowserInvariantMonitor(f);

        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);

        Task<bool> abandoned = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        monitor.WatchOperation(abandoned);
        try
        {
            await hold.Enter();
            if (suspend)
                f.Window.SuspendBrowsing();
            else
                Assert.True(await R13Within(f.Window.OpenFolderAsync(f.TargetDir, R13Ct), "owner read commits"));

            Assert.False(f.Window.HasActiveFolderRead);
            Assert.False(abandoned.IsCompleted);
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);

            BrowserInvariantMonitor.NonOwnerBarrierSnapshot beforeExit = monitor.CaptureNonOwnerBarrier();
            hold.Release.TrySetResult();
            Assert.False(await R13Within(abandoned, "abandoned read exits"));
            Assert.Equal(1, monitor.NonOwnerExitCount);
            monitor.AssertNonOwnerBarrierUnchanged(beforeExit, "after-abandoned-read-exit");
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
        }
        finally
        {
            hold.Release.TrySetResult();
            if (!abandoned.IsCompleted)
                await R13Within(abandoned, "cleanup abandoned");
        }
    }
}
