using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed partial class BrowserTransferInputTests
{
    private static readonly CompositeFormat FolderImageCountFormat = CompositeFormat.Parse(Strings.Browser_FolderImageCount);

    /// <summary>
    /// P2-1（含静态推断验证 N01／N02）：无论是待验撤行期间还是普通阻塞导航在途期间，
    /// 已发布列表投影都为空，按 Enter 不派发旧选中路径也不取消在途导航。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R14_P2_1_EnterOnWithdrawnOrBlockedListingDispatchesNoEdit(bool normalBlockingOnly)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var a = new R13ReadHold(f.TargetDir, 1);
        var b = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, a, b);

        Task? paste = null;
        if (!normalBlockingOnly)
        {
            paste = await R13EnterWithdrawnAsync(f, R12Entry.Visible, a);
        }
        else
        {
            f.Window.SelectTile(f.OldFile);
            Assert.Equal(f.OldFile, f.Session.Selection.Path);
        }

        var sent = new List<string>();
        f.Window.EditRequested = (path, _) =>
        {
            sent.Add(path);
            return Task.CompletedTask;
        };
        Task<bool> navigation = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        try
        {
            await b.Enter();
            Assert.Null(f.Rows.ItemsSource);
            Assert.False(f.Window.CanTransfer);

            f.Rows.Focus();
            NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(sent);

            if (normalBlockingOnly)
            {
                // 普通阻塞读取期间同样保留底层会话选中供失败回退，但命令层不可派发。
                Assert.Equal(f.OldFile, f.Session.Selection.Path);
            }
        }
        finally
        {
            a.Release.TrySetResult();
            b.Release.TrySetResult();
            Assert.True(await R13Within(navigation, "B 提交并完成"));
            if (paste is not null)
            {
                await R13FinishPasteAsync(f, paste, a, b);
            }
            else
            {
                await f.WaitSettledAsync();
            }
        }

        Assert.Empty(sent);
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
    }

    /// <summary>
    /// P2-2（N03）：空目录且处于详细信息视图时，在首次导航枚举期间点击可见列头，
    /// 协调器无条件登记期望排序并在首次导航提交后自动按新排序补读收敛。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P2_2_EmptyDetailsHeaderClickReordersFirstNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        Assert.True(f.Session.ClearFolder());
        R13AddSortableFiles(f);
        f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Details };
        R13Layout(f.Window);

        Button header = R13SortHeader(f.Window, BrowserSortKey.Size);
        Assert.True(header.IsEffectivelyVisible && header.IsEffectivelyEnabled);

        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);
        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        try
        {
            await hold.Enter();
            Assert.Empty(f.Session.Folder.Directory);
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(BrowserSortKey.Size, f.Window.DisplayOptions.SortKey);
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(nav, "首次导航 B 退出"));
            await f.WaitSettledAsync();
        }

        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
    }

    /// <summary>
    /// P2-3（N05）：排序补读被后来的失败导航 C 取代后，协调器比对 S.SortOrder != DesiredSortOrder，
    /// 在 C 失败保留当前目录 B 后再次发起补读并收敛到目标排序。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P2_3_SortFollowUpSupersededByFailedNavigationStillReordersCurrentFolder()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        R13AddSortableFiles(f);

        var b = new R13ReadHold(f.OtherDir, 1);
        var followUp = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b, followUp);

        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        try
        {
            await b.Enter();
            R13Sort(f, "directionMenu");
            b.Release.TrySetResult();
            Assert.True(await R13Within(nav, "B 提交"));

            await followUp.Enter();
            long oldRead = f.ReadIdAt(f.StartedReads.Count - 1);
            Assert.False(await R13Within(f.Window.OpenFolderAsync(f.MissingDir, R13Ct), "缺失目录 C 失败"));
            followUp.Release.TrySetResult();
            Assert.False(await f.WaitReadExitedAsync(oldRead));
            await f.WaitSettledAsync();

            Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
            Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
        }
        finally
        {
            b.Release.TrySetResult();
            followUp.Release.TrySetResult();
        }
    }

    /// <summary>
    /// P2-4（N07）：在途导航 B 已完成磁盘枚举后保存新文件到 B，
    /// 宿主刷新登记高于 B 取样时钟的因果新鲜度，B 提交后必补读一次并选中新保存的文件。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P2_4_SaveIntoInFlightTargetDirectoryTriggersFreshSampleAndSelectsFile()
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        ImageSessionService session = R13Session(desktop);
        Task run = desktop.RunAsync(host.FileA1);
        var b = new R13ReadHold(host.DirB, 1);
        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "编辑器已启动");
            EditorSession active = session.Active!;
            R13InstallHoldFor(session, b);
            Task<bool> navigation = window.OpenFolderAsync(host.DirB, R13Ct);
            await b.Enter();

            string saved = Path.Combine(host.DirB, "saved.ftif");
            File.WriteAllBytes(saved, ProjectRecoveryTests.CreateProject(R13Ct));
            var registered = R13Gate();
            void OnRegistered(string _) => registered.TrySetResult();
            window.ReloadDemandRegisteredForTest += OnRegistered;
            try
            {
                session.MarkCommitted(active.Id, active.Revision, saved, SessionFileStamp.Read(saved));
                await R13Within(registered.Task, "宿主保存刷新登记因果新鲜度");
            }
            finally
            {
                window.ReloadDemandRegisteredForTest -= OnRegistered;
            }

            b.Release.TrySetResult();
            Assert.True(await R13Within(navigation, "B 提交"));
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "宿主保存刷新完成");

            Assert.Equal(host.DirB, session.Folder.Directory);
            Assert.Contains(saved, session.Folder.SortedPaths);
            Assert.Equal(saved, session.Selection.Path);
        }
        finally
        {
            b.Release.TrySetResult();
            session.AfterEnumerationForTest = null;
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    /// <summary>
    /// P3-1（N09）：同目标读取在途且尚未退出时调用 ResumeBrowsing，
    /// 协调器在读取在途期间绝不提前结算 F5 等待者；待读取权威失败清空后 F5 才以 false 收尾。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P3_1_ResumeDuringInFlightSameDirReadDoesNotResolveF5Early()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.DeleteTarget();
        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);

        Task<bool> read = f.Window.OpenFolderAsync(f.TargetDir, R13Ct);
        try
        {
            await hold.Enter();
            Task<bool> refresh = f.Window.RefreshAsync();
            Assert.False(refresh.IsCompleted);

            f.Window.ResumeBrowsing();
            Dispatcher.UIThread.RunJobs();
            Assert.False(refresh.IsCompleted);

            hold.Release.TrySetResult();
            Assert.False(await R13Within(read, "同目录读取权威失败"));
            Assert.False(await R13Within(refresh, "F5 在失败收敛后返回 false"));
            Assert.Equal(string.Empty, f.Session.Folder.Directory);
            Assert.Null(f.Tree.SelectedItem);
        }
        finally
        {
            hold.Release.TrySetResult();
        }
    }

    /// <summary>
    /// P3-2（N10）：补读抛出非 I/O 意外异常时，协调器在 finally 清除槽位、登记失败抑制键，
    /// 并立即将托管的被动等待者以 false 结算，不泄漏任务也不死循环重试。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P3_2_UnexpectedFollowUpExceptionSettlesYieldedReloadWaiter()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        using var cancelRefresh = new CancellationTokenSource();
        var hold = new R13ReadHold(f.MissingDir, 1);
        R13InstallHold(f, hold);
        f.Session.BeforeRefreshForTest = (path, _) =>
            path == f.TargetDir
                ? throw new InvalidOperationException("independent follow-up error")
                : Task.CompletedTask;

        Task<bool> nav = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
        Task<bool>? refresh = null;
        try
        {
            await hold.Enter();
            refresh = f.Window.ReloadFolderAsync(f.TargetDir, cancelRefresh.Token);
            Assert.False(refresh.IsCompleted);

            hold.Release.TrySetResult();
            Assert.False(await R13Within(nav, "缺失目录 B 失败"));
            Assert.Equal(f.TargetDir, f.StartedReads.Last().Directory);
            Assert.True(await f.WaitReadExitedAsync(f.StartedReads.Last().Id));
            Assert.False(f.Window.HasActiveFolderRead);
            Assert.True(refresh.IsCompleted);
            Assert.False(await R13Within(refresh, "补读意外异常后等待者立即以 false 结束"));
        }
        finally
        {
            hold.Release.TrySetResult();
            await cancelRefresh.CancelAsync();
        }
    }

    /// <summary>
    /// 验证裁定 §Q3 步骤 4.1 修正条款：当 D 成立且窗口处于挂起隐藏态时，
    /// 协调器跳过维护重验但仍放行宿主显式 ReloadFolderAsync；而因挂起延后的 F5／排序等待者则保留至恢复后结算。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_SuspendedPendingRevalidationAllowsHostReloadWhileKeepingDeferredF5UntilResume()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var holdNav = new R13ReadHold(f.MissingDir, 1);
        R13InstallHold(f, holdNav);

        // 先构造 D=true，并在挂起前留下一个等待中的 F5（需待恢复后刷树才能完成）。
        Task paste = await f.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
        Task<bool> nav = f.Window.OpenFolderAsync(f.MissingDir, R13Ct);
        await holdNav.Enter();
        Task<bool> f5 = f.Window.RefreshAsync();
        Assert.False(f5.IsCompleted);

        // 挂起并隐藏：取消在途读取，保留 D 与等待中的 F5。
        f.Window.SuspendBrowsing();
        f.Window.Hide();
        holdNav.Release.TrySetResult();
        Assert.False(await R13Within(nav, "挂起取消在途导航"));
        Assert.True(f.Window.HasPendingDirectoryChange);
        Assert.False(f5.IsCompleted);

        // 在 D=true 且挂起隐藏态下，宿主显式 ReloadFolderAsync(TargetDir) 必须正常执行并结算，不因步骤 4.1 提前 return 而卡死。
        f.ReplaceTargetWithFreshDir("host-saved.png");
        bool hostReloaded = await R13Within(f.Window.ReloadFolderAsync(f.TargetDir, R13Ct), "挂起期宿主重读不卡死");
        Assert.True(hostReloaded);
        Assert.True(f.Window.HasPendingTreeReload);
        Assert.False(f5.IsCompleted); // F5 仍需等恢复可见并完成树刷新后才结束。

        f.Window.Show();
        f.Window.ResumeBrowsing();
        Assert.True(await R13Within(f5, "恢复浏览并刷树后 F5 结算"));
        await R13Within(paste, "传输等待收尾");
        await f.WaitSettledAsync();
        Assert.False(f.Window.HasPendingDirectoryChange);
    }

    /// <summary>
    /// P3-4（N11／N12）：空目录在 B 在途时按 F5 不提前重置树根，待 B 提交后随 B 定位；
    /// 仅 Hide 未挂起时导出完成回调不再触发同目录重读。
    /// </summary>
    [AvaloniaFact]
    public async Task R14_P3_4_EmptyF5WaitsForInFlightReadAndHiddenExportSkipsReload()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.Hide();
        int readsBeforeHide = f.StartedReads.Count;
        typeof(BrowserWindow).GetMethod("RefreshListedFolderAfterExport", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f.Window, [f.TargetDir]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(readsBeforeHide, f.StartedReads.Count);

        f.Window.Show();
        f.Window.ResumeBrowsing();
        Assert.True(f.Session.ClearFolder());
        var root = f.Tree.Items.OfType<DirectoryTreeItem>().First();
        var hold = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, hold);

        Task<bool> nav = f.Window.OpenFolderAsync(f.OtherDir, R13Ct);
        Task<bool>? f5 = null;
        try
        {
            await hold.Enter();
            f5 = f.Window.RefreshAsync();
            Assert.False(f5.IsCompleted);
            Assert.Same(root, f.Tree.Items.OfType<DirectoryTreeItem>().First());
            Assert.True(f.Window.HasActiveFolderRead);
        }
        finally
        {
            hold.Release.TrySetResult();
            Assert.True(await R13Within(nav, "B 提交"));
        }

        Assert.True(await R13Within(f5!, "F5 在 B 提交后随树刷新完成"));
        Assert.Equal(f.OtherDir, Assert.IsType<DirectoryTreeItem>(f.Tree.SelectedItem).DirectoryPath);
    }

    /// <summary>阻塞读取启动时状态栏不得继续显示旧目录张数。</summary>
    [AvaloniaFact]
    public async Task R14_Review_StatusBarWithdrawsAtReadStart()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        string oldCount = string.Format(CultureInfo.CurrentCulture, FolderImageCountFormat, f.Session.Folder.Files.Count);
        Assert.Equal(oldCount, f.StatusText.Text);
        string? observed = null;
        f.Window.FolderReadStartedForTest += (_, _) => observed = f.StatusText.Text;
        var b = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b);
        var nav = f.Window.OpenFolderAsync(f.OtherDir);
        try
        {
            await b.Enter();
            Assert.Null(f.Rows.ItemsSource);
            Assert.NotEqual(oldCount, observed);
        }
        finally
        {
            b.Release.TrySetResult();
            Assert.True(await R13Within(nav, "B cleanup"));
        }
    }

    /// <summary>命令可执行性通知发生时，行绑定必须与投影同步撤下。</summary>
    [AvaloniaFact]
    public async Task R14_Review_CommandNotificationSeesWithdrawnRows()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        Assert.NotNull(f.Rows.ItemsSource);
        Assert.NotNull(f.Window.PublishedSelectedPath);
        bool? sawRowsWithNoPublication = null;
        f.Window.ViewModelForTest.EditCommand.CanExecuteChanged += (_, _) =>
        {
            if (!f.Window.PublishedListingForTest.IsValid)
                sawRowsWithNoPublication = f.Rows.ItemsSource is not null;
        };
        var b = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b);
        var nav = f.Window.OpenFolderAsync(f.OtherDir);
        try
        {
            await b.Enter();
            Assert.Equal(false, sawRowsWithNoPublication);
        }
        finally
        {
            b.Release.TrySetResult();
            Assert.True(await R13Within(nav, "B cleanup"));
        }
    }

    /// <summary>维护重验发生非 I/O 意外异常并抑制后，等待中的粘贴传输必须立即结算。</summary>
    [AvaloniaFact]
    public async Task R14_Review_MaintenanceExceptionSettlesTransfer()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        var exited = R13Gate();
        f.Window.FolderReadExitedForTest += (_, directory, owner) =>
        {
            if (owner && R13SameDir(directory, f.TargetDir))
                exited.TrySetResult();
        };
        f.Session.BeforeRefreshForTest = (_, _) =>
            throw new InvalidOperationException("independent maintenance read fault");
        Task paste = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false, null);
        try
        {
            await R13Within(exited.Task, "maintenance read exits");
            Assert.False(f.Window.HasActiveFolderRead);
            Assert.True(f.Window.HasFailedSuppressionForTest);
            Assert.True(f.Window.HasStalePendingListingForTest);
            Assert.True(paste.IsCompleted, "Maintenance read exited and is suppressed, yet the paste still waits for convergence.");
        }
        finally
        {
            f.Window.Close();
            await R13Within(paste, "close releases paste");
        }
    }

    /// <summary>同目录一次成功读取换代后，新快照上的失效登记不得被旧失败键继续抑制。</summary>
    [AvaloniaFact]
    public async Task R14_Review_HealthyNewGenerationRetiresOldFailure()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Session.BeforeRefreshForTest = (_, _) =>
            throw new InvalidOperationException("one transient read fault");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Window.OpenFolderAsync(f.TargetDir));
        Assert.True(f.Window.HasFailedSuppressionForTest);
        long generation = f.Session.Folder.Generation;
        f.Session.BeforeRefreshForTest = null;
        Assert.True(await f.Window.OpenFolderAsync(f.TargetDir));
        Assert.Equal(generation + 1, f.Session.Folder.Generation);

        int reads = f.StartedReads.Count;
        f.DeleteTarget();
        var field = typeof(BrowserWindow).GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic);
        var coordinator = Assert.IsType<BrowserFolderCoordinator>(field!.GetValue(f.Window));
        coordinator.RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: true);
        Assert.True(f.Window.HasStalePendingListingForTest);
        coordinator.Reconcile();
        Assert.True(f.StartedReads.Count > reads,
            $"Revalidation of a newer successful generation was suppressed by the old error; suppression={f.Window.HasFailedSuppressionForTest}.");
    }

    /// <summary>读取启动时行绑定立即撤下且按 Enter 不派发编辑。</summary>
    [AvaloniaFact]
    public async Task R14_Review_IsolationAtReadStartAndNoEnterDispatch()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        Assert.NotNull(f.Rows.ItemsSource);
        Assert.NotNull(f.Window.PublishedSelectedPath);
        bool? rowsWereBoundAtStart = null;
        f.Window.FolderReadStartedForTest += (_, _) => rowsWereBoundAtStart = f.Rows.ItemsSource is not null;
        var sent = new List<string>();
        f.Window.EditRequested = (path, _) => { sent.Add(path); return Task.CompletedTask; };
        var b = new R13ReadHold(f.OtherDir, 1);
        R13InstallHold(f, b);
        var nav = f.Window.OpenFolderAsync(f.OtherDir);
        try
        {
            await b.Enter();
            Assert.Equal(false, rowsWereBoundAtStart);
            Assert.Null(f.Window.PublishedSelectedPath);
            f.Rows.Focus();
            NavigationTests.RaiseKey(f.Rows, Key.Enter, KeyModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(sent);
        }
        finally
        {
            b.Release.TrySetResult();
            Assert.True(await R13Within(nav, "B cleanup"));
        }
    }

    private static BrowserFolderCoordinator R15Coordinator(R12Fixture f) =>
        Assert.IsType<BrowserFolderCoordinator>(
            typeof(BrowserWindow).GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(f.Window));

    /// <summary>同目录一次失败登记经 Hide/Show 后，不得重跑同一笔已失败的目录变化重验。</summary>
    [AvaloniaFact]
    public async Task R15_Review_HideShowDoesNotRetryTheSameFailedRegistration()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var c = R15Coordinator(f);
        int attempts = 0;
        f.Session.BeforeRefreshForTest = (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("R15 persistent read fault");
        };

        c.RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: false);
        await R13Within(c.SettlePendingAfterTransferAsync(), "initial failed pending revalidation");
        c.Reconcile();
        c.Reconcile();
        Assert.Equal(1, attempts);
        Assert.True(f.Window.HasFailedSuppressionForTest);
        f.ApplyHide(R12HideMode.HideOnly);
        f.ResumeAfterHide(R12HideMode.HideOnly);
        Assert.Equal(1, attempts);
    }

    /// <summary>失败读取在途期间新登记的目录变化需求，退场后必须获得自己的重验尝试，不被起读前失败键吞掉。</summary>
    [AvaloniaFact]
    public async Task R15_Review_NewerRegistrationDuringFailedReadGetsItsOwnAttempt()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var c = R15Coordinator(f);
        var entered = f.CreateGate();
        var release = f.CreateGate();
        int attempts = 0;
        f.Session.BeforeRefreshForTest = async (_, _) =>
        {
            if (++attempts == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            throw new InvalidOperationException("R15 read fault");
        };

        c.RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: false);
        Task settlement = c.SettlePendingAfterTransferAsync();
        try
        {
            await R13Within(entered.Task, "first revalidation entered");
            c.RegisterPendingDirectoryChange(f.Session.Snapshot, needTreeReload: false);
            c.Reconcile();
            Assert.Equal(1, attempts);
        }
        finally
        {
            release.TrySetResult();
            await R13Within(settlement, "pending revalidation settlement");
        }

        Assert.Equal(2, attempts);
    }

    /// <summary>Hide/Show 后失权的旧目录树刷新任务异常退出时，不得覆盖新状态栏，也不得破坏新树任务占位或多起并发刷新。</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R15_Review_OrphanedTreeFailureHasNoSideEffectsAfterHideShow(bool checkStatus)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var c = R15Coordinator(f);
        var firstTree = f.CreateGate();
        var newerTree = f.CreateGate();
        var releaseFirst = f.CreateGate();
        var releaseNewer = f.CreateGate();
        int calls = 0;
        const string obsoleteError = "R15 superseded tree failure";
        f.Window.AfterTreeReloadForTest = async () =>
        {
            if (++calls == 1)
            {
                firstTree.TrySetResult();
                await releaseFirst.Task;
                throw new InvalidOperationException(obsoleteError);
            }

            newerTree.TrySetResult();
            await releaseNewer.Task;
        };

        c.RegisterPendingDirectoryChange(new FolderSnapshot(string.Empty, 0), needTreeReload: true);
        Task settlement = c.SettlePendingAfterTransferAsync();
        try
        {
            await R13Within(firstTree.Task, "first tree settled at barrier");
            f.ApplyHide(R12HideMode.HideOnly);
            await R13Within(settlement, "hide releases transfer convergence");
            f.ResumeAfterHide(R12HideMode.HideOnly);
            await R13Within(newerTree.Task, "newer tree settled at barrier");
            string? before = f.StatusText.Text;
            releaseFirst.TrySetResult();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (checkStatus)
                Assert.Equal(before, f.StatusText.Text);
            else
                Assert.Equal(2, calls);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseNewer.TrySetResult();
        }
    }

    /// <summary>被拒绝的剪切不得借用上一批复制尚未完成的目录树收敛等待，提示拒绝后必须立即结束。</summary>
    [AvaloniaFact]
    public async Task R15_Review_RejectedCutDoesNotWaitForPriorCopyTreeReload()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var entered = f.CreateGate();
        var release = f.CreateGate();
        f.Window.AfterTreeReloadForTest = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        Task copy = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false,
            async () => Assert.True(await f.Window.OpenFolderAsync(f.OtherDir, R13Ct)));
        Task? cut = null;
        try
        {
            await R13Within(entered.Task, "prior copy tree reload");
            Assert.False(copy.IsCompleted);
            Assert.True(f.Window.CanTransfer);
            Assert.False(f.Window.HasStalePendingListingForTest);
            f.Paste.Platform.Mode = TransferMode.Move;
            cut = f.Window.PasteFilesAsync();
            await WaitUntil(() => f.Paste.Status == Strings.Transfer_CutUnsupported);
            Assert.True(f.Window.CanTransfer);
            Assert.True(cut.IsCompleted, "The rejected cut borrowed the prior copy's pending convergence task.");
        }
        finally
        {
            release.TrySetResult();
            await R13Within(copy, "finish prior copy");
            if (cut is not null)
                await R13Within(cut, "finish rejected cut");
        }
    }
}
