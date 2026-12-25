using System.Globalization;
using System.Text;
using Avalonia.Threading;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

internal enum FolderReadKind
{
    Navigate,
    Reload,
    Revalidate,
    HiddenWriteRefresh
}

internal readonly record struct FolderReadCommit(long Id, FolderReadKind Kind, bool BlocksListing);

internal enum OrdinaryRefreshOutcome
{
    Committed,
    Failed,
    Yielded
}

/// <summary>
/// 浏览窗口目录读取的水平触发协调器（UI 线程单所有者）。
/// </summary>
/// <remarks>
/// 设计原则：
/// 1. <b>水平触发而非边沿触发</b>：外部输入只更新声明式期望状态（期望排序、按目录记录的最小取样时钟、
///    树刷新需求、目录变化待办），不维护命令式回调闭包或“是否已发起”布尔标记；任何状态变更与每次读取的
///    <c>finally</c> 都无条件调用幂等的 <see cref="Reconcile"/>，由已提交快照 <c>S</c> 与期望状态的差值决定下一步动作。
/// 2. <b>单调因果时钟</b>：仅凭路径相等无法区分“在途读取的枚举早于还是晚于保存/刷新写入”。每次发起读取前采集
///    <c>StartEpoch</c>，每次刷新需求登记时采集更高的 <c>RequiredEpoch</c>，只有 <c>S.SampleEpoch >= RequiredEpoch</c>
///    才认定该快照已覆盖请求时刻之前的磁盘写入。
/// 3. <b>等待者托管铁律</b>：让位或待树刷新的调用方任务保存在 <see cref="_waiters"/> 中作为被动观察者，绝不提前
///    移出到局部变量；只允许由 <see cref="SettleWaiters"/>（在无在途读取时）、调用方取消或窗口关闭完成并移除。
/// 4. <b>失败抑制键</b>：仅当活跃拥有者的读取因未预期非 I/O 异常退出时写入 <see cref="_failedKey"/>，用于打断异常重入循环；
///    主动发起、被取代、被取消或已知 I/O 失败均不写入，且一旦目录、期望排序或需求时钟变化即自动失效。
/// </remarks>
internal sealed class BrowserFolderCoordinator
{
    private sealed class FolderReadRequest(
        long id,
        FolderReadKind kind,
        string target,
        FolderSnapshot startSnapshot,
        BrowserSortOrder order,
        long startEpoch,
        CancellationTokenSource cts,
        bool isExternalAuto)
    {
        public long Id { get; } = id;
        public FolderReadKind Kind { get; } = kind;
        public string Target { get; } = target;
        public FolderSnapshot StartSnapshot { get; } = startSnapshot;
        /// <summary>发起时的排序；这次读取提交的列表即按它枚举。</summary>
        public BrowserSortOrder Order { get; } = order;
        /// <summary>发起枚举前采集的因果时钟；提交后写入 <see cref="FolderListing.SampleEpoch"/>。</summary>
        public long StartEpoch { get; } = startEpoch;
        public CancellationTokenSource Cts { get; } = cts;
        /// <summary>是否为外部目录监听触发的自动静默读取；可被交互保护安全取消且不改 D134 传输语义。</summary>
        public bool IsExternalAuto { get; } = isExternalAuto;
        /// <summary>维护读取（待验重验与隐藏写入刷新）可被新的普通刷新或显式排序替代。</summary>
        public bool IsMaintenance => Kind is FolderReadKind.Revalidate or FolderReadKind.HiddenWriteRefresh;
        /// <summary>隐藏写入刷新在后台悄悄更新，不撤下当前列表；其余读取在起始快照未变前均撤下旧行。</summary>
        public bool BlocksListing => Kind != FolderReadKind.HiddenWriteRefresh;
        /// <summary>这次读取会换目录：显式导航，或重读到不同目录。它在途时普通重读一律让位。</summary>
        public bool SwitchesDirectory => Kind == FolderReadKind.Navigate ||
            !ImageSessionService.SamePath(Target, StartSnapshot.Directory);
    }

    private sealed record PendingDirectoryChange(long Id, FolderSnapshot? Affected, bool NeedTreeReload);

    private sealed record PendingExternalRefresh(string Directory, long RequiredEpoch, bool NeedTreeReload);

    // 失败抑制键同时绑定快照代数、待办序号与外部刷新序号：一次意外故障只抑制引发它的那个需求实例，
    // 换代提交成功或收到新一轮失效/外部变更登记后即自动退出抑制，重新参与对账。
    private readonly record struct FailedReconcileKey(
        string Directory,
        long Generation,
        BrowserSortOrder Order,
        long MinEpoch,
        long PendingChangeId,
        long ExternalRefreshSeq);

    private sealed class ReconcileWaiter
    {
        public required bool ForTransferConvergence { get; init; }
        public required string TargetDirectory { get; init; }
        public required long RequiredEpoch { get; init; }
        public required bool AllowEmptySuccess { get; init; }
        public required bool RequiresTreeReload { get; init; }
        public required long TreeReloadSeq { get; init; }
        public required long StartGeneration { get; init; }
        public required CancellationToken Ct { get; init; }
        public CancellationTokenRegistration Registration { get; set; }
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ImageSessionService _session;
    private readonly Func<bool> _isVisible;
    private readonly Func<bool> _isSuspended;
    private readonly Func<bool> _isDraining;
    private readonly Func<bool> _isClosed;
    private readonly Func<bool> _hasPublishedListing;
    private readonly CancellationToken _windowLifetimeToken;
    private readonly Action _projectListing;
    private readonly Action _closeFullscreen;
    private readonly Action<string> _reportError;
    private readonly Func<string, FileObjectId?, bool, Task> _reloadTree;
    private readonly Action<Func<Task>> _runUiAction;
    private readonly Func<bool> _isExternalRefreshDeferred;

    private long _clock;
    private long _folderReadSeq;
    private long _navigationRequests;
    private FolderReadRequest? _currentRead;
    private BrowserSortOrder _desiredSortOrder = new();
    private PendingDirectoryChange? _pendingDirectoryChange;
    private long _pendingDirectoryChangeSeq;
    private FolderSnapshot? _pendingHiddenWriteRefresh;
    private PendingExternalRefresh? _pendingExternalRefresh;
    private long _externalRefreshSeq;
    // 仅保留与当前已提交目录或在途目标相关的刷新新鲜度需求；切走后旧目录键自动剪枝，绝不回放。
    private readonly Dictionary<string, long> _minFreshEpoch = new(ImageSessionService.PathComparer);
    private bool _needManualTreeReload;
    // 从 1 起递增，使 _activeTreeReloadRunId == 0 始终能准确区分“尚无在途树刷新”。
    private long _treeReloadSeq = 1;
    private long _treeReloadRunId;
    private long _activeTreeReloadRunId;
    private long _activeTreeReloadDemandSeq;
    private bool _activeTreeReloadIsExternal;
    private long _activeTreeReloadExternalSeq;
    private bool _nextReadIsExternalAuto;
    private long _failedTreeReloadSeq;
    private long _failedExternalTreeSeq;
    private FailedReconcileKey? _failedKey;
    private static readonly CompositeFormat FolderUnreadableFormat = CompositeFormat.Parse(Strings.Browser_FolderUnreadable);
    /// <summary>待验登记已收敛，但收敛通知处理方抛出异常的诊断文案（内部可见供测试核对）。</summary>
    internal const string CoordinatorPendingSettledNotifyFailedMessage = "待验登记已收敛，但收敛通知处理方抛出异常。";

    /// <summary>读取已提交后，提交通知处理方抛出异常的诊断文案（内部可见供测试核对）。</summary>
    internal const string CoordinatorCommitNotifyFailedMessage = "目录读取已提交，但提交通知处理方抛出异常。";
    private readonly List<ReconcileWaiter> _waiters = [];

    internal BrowserFolderCoordinator(
        ImageSessionService session,
        Func<bool> isVisible,
        Func<bool> isSuspended,
        Func<bool> isDraining,
        Func<bool> isClosed,
        Func<bool> hasPublishedListing,
        CancellationToken windowLifetimeToken,
        Action projectListing,
        Action closeFullscreen,
        Action<string> reportError,
        Func<string, FileObjectId?, bool, Task> reloadTree,
        Action<Func<Task>> runUiAction,
        Func<bool>? isExternalRefreshDeferred = null)
    {
        _session = session;
        _isVisible = isVisible;
        _isSuspended = isSuspended;
        _isDraining = isDraining;
        _isClosed = isClosed;
        _hasPublishedListing = hasPublishedListing;
        _windowLifetimeToken = windowLifetimeToken;
        _projectListing = projectListing;
        _closeFullscreen = closeFullscreen;
        _reportError = reportError;
        _reloadTree = reloadTree;
        _runUiAction = runUiAction;
        _isExternalRefreshDeferred = isExternalRefreshDeferred ?? (static () => false);
    }

    internal bool HasActiveFolderRead => _currentRead is not null;
    internal long? ActiveBlockingReadId => _currentRead is { BlocksListing: true } active ? active.Id : null;
    internal bool IsHiddenWriteRefreshInFlight => _currentRead is { Kind: FolderReadKind.HiddenWriteRefresh };
    internal bool IsExternalAutoReadInFlight => _currentRead is { IsExternalAuto: true };
    internal bool IsBlockingReadPending => _currentRead is { BlocksListing: true } active &&
        ImageSessionService.SameSnapshot(_session.Snapshot, active.StartSnapshot);
    internal bool HasPendingDirectoryChange => _pendingDirectoryChange is not null;
    internal bool HasPendingTreeReload => _pendingDirectoryChange is { NeedTreeReload: true };
    internal bool HasAnyPendingTreeReload => HasPendingTreeReload || _needManualTreeReload ||
        _pendingExternalRefresh is { NeedTreeReload: true };
    internal bool HasPendingExternalRefreshForTest => _pendingExternalRefresh is not null;
    internal bool HasPendingExternalListReload => _pendingExternalRefresh is { RequiredEpoch: > 0 };
    internal bool HasRunnableExternalListReload =>
        _session.Snapshot is { HasDirectory: true } current &&
        _pendingExternalRefresh is { RequiredEpoch: > 0 } pending &&
        ImageSessionService.SamePath(pending.Directory, current.Directory) &&
        !IsFailedFor(pending.Directory);
    internal bool HasStalePendingListing =>
        _pendingDirectoryChange is { Affected: { HasDirectory: true } affected } &&
        ImageSessionService.SameSnapshot(_session.Snapshot, affected);
    internal long NavigationRequests => _navigationRequests;
    internal long NavigationGeneration { get; private set; }
    internal bool HasFailedSuppressionForTest => _failedKey is not null;
    internal int PendingWaiterCountForTest => _waiters.Count;
    internal long GetRequiredEpochForTest(string directory) =>
        _minFreshEpoch.GetValueOrDefault(NormalizeKey(directory), 0);

    internal event Action<FolderReadCommit>? ReadCommitted;
    internal event Action<long, string>? ReadStartedForTest;
    internal event Action<long, string, FolderReadKind>? ReadStartedKindForTest;
    internal event Action<long, string, bool>? ReadExitedForTest;
    internal event Action? PendingDirectoryChangeSettledForTest;
    internal event Action<string>? ReloadDemandRegisteredForTest;

    // D143：收敛通知是同步交接，可能发生在读取提交的会话通知链里（窗口投影列表时清理待验登记）。
    // 处理方抛出的异常只记诊断：不得把已提交的读取改判为失败，也不得打断收敛后的对账。
    private void NotifyPendingDirectoryChangeSettled()
    {
        try
        {
            PendingDirectoryChangeSettledForTest?.Invoke();
        }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(BrowserFolderCoordinator), CoordinatorPendingSettledNotifyFailedMessage, ex);
        }
    }

    internal Task<bool> OpenFolderAsync(string directory, CancellationToken ct = default) =>
        ReadFolderCoreAsync(directory, FolderReadKind.Navigate, ct);

    internal Task<bool> OpenFolderUnlessNavigatedAsync(string directory, long navigation, CancellationToken ct)
    {
        if (_isClosed() || navigation != _navigationRequests || _currentRead is { SwitchesDirectory: true })
        {
            return Task.FromResult(false);
        }

        return ReadFolderCoreAsync(directory, FolderReadKind.Navigate, ct);
    }

    /// <summary>
    /// 普通重读（宿主保存刷新、邻图补刷、批量转换刷新与可见传输收尾）：
    /// 遇到在途导航或同目录读取时让位并登记因果新鲜度，不撤销在途槽位；空闲或仅维护读取在途时直接执行。
    /// </summary>
    internal Task<bool> ReloadFolderAsync(string directory, CancellationToken ct)
    {
        if (_isClosed() || ct.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        long reqEpoch = ++_clock;
        if (OrdinaryReloadYields(directory))
        {
            string key = NormalizeKey(directory);
            _minFreshEpoch[key] = Math.Max(_minFreshEpoch.GetValueOrDefault(key, 0), reqEpoch);
            var waiter = RegisterWaiter(directory, reqEpoch, allowEmptySuccess: false, requiresTreeReload: false, ct);
            // 同步广播“需求已登记”，让测试在宿主异步队列之后确定性观察到让位状态（消除 P3-3 竞态）。
            ReloadDemandRegisteredForTest?.Invoke(directory);
            return waiter.Completion.Task;
        }

        return ReadFolderCoreAsync(directory, FolderReadKind.Reload, ct);
    }

    /// <summary>
    /// F5／菜单／工具栏手动刷新：同时登记树刷新需求与（非空时）目录新鲜度需求，
    /// 统一交由 <see cref="Reconcile"/> 串行完成读取与树刷新后再结算。
    /// </summary>
    internal Task<bool> RequestRefreshAsync(CancellationToken ct)
    {
        if (_isClosed() || ct.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        long reqEpoch = ++_clock;
        _needManualTreeReload = true;
        _treeReloadSeq++;

        var s = _session.Snapshot;
        ReconcileWaiter waiter;
        if (s.HasDirectory)
        {
            string key = NormalizeKey(s.Directory);
            _minFreshEpoch[key] = Math.Max(_minFreshEpoch.GetValueOrDefault(key, 0), reqEpoch);
            waiter = RegisterWaiter(s.Directory, reqEpoch, allowEmptySuccess: false, requiresTreeReload: true, ct);
        }
        else
        {
            waiter = RegisterWaiter(string.Empty, reqEpoch, allowEmptySuccess: true, requiresTreeReload: true, ct);
        }

        Reconcile();
        return waiter.Completion.Task;
    }

    /// <summary>
    /// 更新期望排序并触发对账（无论当前目录是否为空均生效）。
    /// 交互入口（右键菜单／列头点击，preemptMaintenance = true）在维护读取在途时追加新鲜度需求以当场替代维护读取；
    /// 声明式显示选项赋值（DisplayOptions.set，preemptMaintenance = false）只记录期望排序并由对账在空槽后收敛，
    /// 避免在已有重验读取即将失败清空前额外抢占并多起一次磁盘读取。
    /// </summary>
    internal void SetDesiredSortOrder(BrowserSortOrder order, bool preemptMaintenance)
    {
        _desiredSortOrder = order;
        if (_isClosed())
        {
            return;
        }

        if (preemptMaintenance &&
            _currentRead is { IsMaintenance: true } active &&
            active.Order != order &&
            !_isDraining() && !_isSuspended() && _isVisible() &&
            _session.Snapshot is { HasDirectory: true } s &&
            !IsFailedFor(s.Directory))
        {
            string key = NormalizeKey(s.Directory);
            _minFreshEpoch[key] = Math.Max(_minFreshEpoch.GetValueOrDefault(key, 0), ++_clock);
        }

        Reconcile();
    }

    internal void RefreshListedFolderAfterExport(string directoryOfExported)
    {
        if (_isClosed() || _isSuspended() || !_isVisible() || _currentRead is not null ||
            _session.Folder.Directory.Length == 0 ||
            !ImageSessionService.SamePath(directoryOfExported, _session.Folder.Directory))
        {
            return;
        }

        string directory = _session.Folder.Directory;
        _runUiAction(() => ReloadFolderAsync(directory, _windowLifetimeToken));
    }

    internal async Task<OrdinaryRefreshOutcome> RefreshFolderAfterDeleteAsync()
    {
        string directory = _session.Folder.Directory;
        if (directory.Length == 0)
        {
            return OrdinaryRefreshOutcome.Committed;
        }

        if (OrdinaryReloadYields(directory))
        {
            string key = NormalizeKey(directory);
            long reqEpoch = ++_clock;
            _minFreshEpoch[key] = Math.Max(_minFreshEpoch.GetValueOrDefault(key, 0), reqEpoch);
            Reconcile();
            return OrdinaryRefreshOutcome.Yielded;
        }

        return await ReloadFolderAsync(directory, _windowLifetimeToken)
            ? OrdinaryRefreshOutcome.Committed
            : OrdinaryRefreshOutcome.Failed;
    }

    internal bool RegisterPendingDirectoryChange(FolderSnapshot capturedSnapshot, bool needTreeReload)
    {
        if (_isClosed())
        {
            return false;
        }

        var current = _session.Snapshot;
        FolderSnapshot? incomingAffected = capturedSnapshot.HasDirectory &&
            ImageSessionService.SameSnapshot(current, capturedSnapshot)
            ? capturedSnapshot
            : null;

        FolderSnapshot? existingAffected = _pendingDirectoryChange is { Affected: { HasDirectory: true } prev } &&
            ImageSessionService.SameSnapshot(current, prev)
            ? prev
            : null;

        FolderSnapshot? mergedAffected = incomingAffected ?? existingAffected;
        bool mergedTree = needTreeReload || (_pendingDirectoryChange?.NeedTreeReload ?? false);
        if (mergedAffected is null && !mergedTree)
        {
            return false;
        }

        // 可见且当前无进行中读取时，将传输收敛等待并入协调器统一等待者集合，避免并存第二套边沿完成通道。
        bool shouldAwait = !_isDraining() && !_isSuspended() && _isVisible() && _currentRead is null;
        _pendingDirectoryChange = new PendingDirectoryChange(++_pendingDirectoryChangeSeq, mergedAffected, mergedTree);
        if (mergedTree)
        {
            _treeReloadSeq++;
        }
        if (HasStalePendingListing)
        {
            _projectListing();
        }
        if (shouldAwait && !_waiters.Any(w => w.ForTransferConvergence))
        {
            _waiters.Add(new ReconcileWaiter
            {
                ForTransferConvergence = true,
                TargetDirectory = string.Empty,
                RequiredEpoch = 0,
                AllowEmptySuccess = true,
                RequiresTreeReload = false,
                TreeReloadSeq = 0,
                StartGeneration = _session.Folder.Generation,
                Ct = CancellationToken.None
            });
        }

        return true;
    }

    internal async Task SettlePendingAfterTransferAsync(bool waitForConvergence = true)
    {
        Task? pendingConvergence = null;
        if (waitForConvergence)
        {
            foreach (var w in _waiters)
            {
                if (w.ForTransferConvergence)
                {
                    pendingConvergence = w.Completion.Task;
                    break;
                }
            }
        }

        Reconcile();
        if (pendingConvergence is not null)
        {
            await pendingConvergence;
        }
    }

    internal void MarkHiddenWriteRefresh(FolderSnapshot snapshot)
    {
        if (snapshot.HasDirectory)
        {
            _pendingHiddenWriteRefresh = snapshot;
        }
    }

    internal void ClearHiddenWriteRefresh() => _pendingHiddenWriteRefresh = null;

    /// <summary>在外部变更事件到达时采集单调因果时钟，用于与既有枚举的 <see cref="FolderListing.SampleEpoch"/> 比较。</summary>
    internal long CaptureExternalChangeEpoch() => ++_clock;

    /// <summary>
    /// 登记外部目录变更引起的静默对账需求（不触及待验撤行与传输隐藏写入刷新）。
    /// 列表需求在 <c>SampleEpoch &gt;= RequiredEpoch</c> 时自动消费；树需求独立按树刷新通道消费。
    /// </summary>
    /// <returns>登记后当前目录是否仍存在待执行的外部列表刷新需求。</returns>
    internal bool RequestExternalRefresh(string directory, long requiredEpoch, bool needTreeReload)
    {
        if (_isClosed())
        {
            return false;
        }

        string? normalized = ImageSessionService.TryNormalizeDirectoryPath(directory);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        var s = _session.Snapshot;
        if (!s.HasDirectory || !ImageSessionService.SamePath(s.Directory, normalized))
        {
            return false;
        }

        long effectiveEpoch = requiredEpoch > 0 && _session.Folder.SampleEpoch >= requiredEpoch
            ? 0
            : Math.Max(0, requiredEpoch);
        if (effectiveEpoch == 0 && !needTreeReload)
        {
            return false;
        }

        long existingEpoch = 0;
        bool existingTree = false;
        if (_pendingExternalRefresh is { } existing && ImageSessionService.SamePath(existing.Directory, s.Directory))
        {
            existingEpoch = existing.RequiredEpoch;
            existingTree = existing.NeedTreeReload;
        }

        long mergedEpoch = Math.Max(existingEpoch, effectiveEpoch);
        bool mergedTree = existingTree || needTreeReload;
        bool changed = _pendingExternalRefresh is null ||
            !ImageSessionService.SamePath(_pendingExternalRefresh.Directory, s.Directory) ||
            mergedEpoch > existingEpoch ||
            needTreeReload;

        if (changed)
        {
            _pendingExternalRefresh = new PendingExternalRefresh(s.Directory, mergedEpoch, mergedTree);
            _externalRefreshSeq++;
            if (needTreeReload)
            {
                _failedExternalTreeSeq = 0;
            }
        }

        Reconcile();
        return HasRunnableExternalListReload;
    }

    /// <summary>交互保护状态变化：进入保护时取消在途自动静默读取但保留需求；退出时重新对账。</summary>
    internal void OnExternalRefreshDeferredChanged(bool deferred)
    {
        if (_isClosed())
        {
            return;
        }

        if (deferred)
        {
            RevokeCurrentRead(externalAutoOnly: true);
        }
        else
        {
            Reconcile();
        }
    }

    internal void PruneResolvedPendingListing()
    {
        var current = _session.Snapshot;
        PrunePendingExternalRefresh(current);
        if (_pendingHiddenWriteRefresh is { } hw && !ImageSessionService.SameSnapshot(current, hw))
        {
            _pendingHiddenWriteRefresh = null;
        }

        if (_pendingDirectoryChange is { Affected: { } affected } pending &&
            !ImageSessionService.SameSnapshot(current, affected))
        {
            _pendingDirectoryChange = pending.NeedTreeReload
                ? pending with { Affected = null }
                : null;
            if (_pendingDirectoryChange is null)
            {
                SettleTransferWaiters();
                NotifyPendingDirectoryChangeSettled();
            }
        }
    }

    internal void OnHidden()
    {
        RevokeCurrentRead(maintenanceOnly: true);
        DeferPendingDirectoryChange();
    }

    internal void OnDrainStarted()
    {
        RevokeCurrentRead(maintenanceOnly: true);
        DeferPendingDirectoryChange();
    }

    internal void OnSuspended()
    {
        RevokeCurrentRead();
        DeferPendingDirectoryChange();
    }

    internal void OnResumed()
    {
        if (_isClosed())
        {
            return;
        }

        PruneResolvedPendingListing();
        _projectListing();
        Reconcile();
    }

    internal void Close()
    {
        RevokeCurrentRead();
        AbandonAll();
    }

    /// <summary>
    /// 唯一的水平触发对账函数，严格按固定顺序收敛当前状态与期望状态：
    /// 1. 窗口已关闭：放弃全部待办并以 false 结算全部等待者；
    /// 2. 剪枝过期期望（切目录后淘汰旧目录的新鲜度需求、移除已被满足的 FreshEpoch、失效不匹配的失败键）；
    /// 3. 若已有读取在途：除可被显式新鲜度需求替代的同目录维护读取外，一律直接返回且绝不提前结算等待者；
    /// 4. 空槽阶段按优先级推进唯一动作：
    ///    4.1 待验重验 D 优先（挂起／隐藏时只放行传输收尾，不返回，允许步骤 4.2 继续处理宿主保存刷新）；
    ///    4.2 新鲜度或排序差值对账（显式新鲜度需求在非排空时均允许执行，纯排序补读延至窗口可见活跃）；
    ///    4.3 目录树强刷（F5 与目录变化待办共用同一树刷新通道，绝不在有读取在途时重置树）；
    ///    4.4 隐藏写入后的刷新；
    ///    4.5 收敛后投影恢复并调用 <see cref="SettleWaiters"/> 结算被动等待者。
    /// </summary>
    internal void Reconcile()
    {
        // 1. 已关闭：清空所有待办，结算全部等待者为 false。
        if (_isClosed())
        {
            AbandonAll();
            return;
        }

        // 2. 基于当前已提交快照剪枝过期期望状态。
        PruneResolvedPendingListing();
        var s = _session.Snapshot;
        PruneMinFreshEpoch(s);
        PruneFailedKey(s);

        // 3. 在途读取处理：除维护读取遇到显式新鲜度需求外，严禁在读槽占用期间另启读取或结算等待者。
        if (_currentRead is { } active)
        {
            if (active.IsMaintenance && !_isDraining() && s.HasDirectory &&
                _minFreshEpoch.ContainsKey(NormalizeKey(s.Directory)) &&
                !IsFailedFor(s.Directory))
            {
                _runUiAction(() => ReadFolderCoreAsync(s.Directory, FolderReadKind.Reload, _windowLifetimeToken));
            }
            return;
        }

        bool activeVisible = !_isDraining() && !_isSuspended() && _isVisible();

        // 4.1 待验重验优先：挂起或隐藏时不发起维护读取，仅放行传输收尾；若当前重验已被失败键抑制，
        // 同样立即结束传输收尾等待，避免异常后粘贴悬而未决，同时允许步骤 4.2 处理显式保存刷新。
        if (HasStalePendingListing)
        {
            if (!activeVisible)
            {
                SettleTransferWaiters();
            }
            else
            {
                string affectedDir = _pendingDirectoryChange!.Affected!.Value.Directory;
                if (!IsFailedFor(affectedDir))
                {
                    _runUiAction(() => ReadFolderCoreAsync(affectedDir, FolderReadKind.Revalidate, _windowLifetimeToken));
                    return;
                }

                SettleTransferWaiters();
            }
        }

        // 4.2 新鲜度或排序差值对账：宿主保存刷新在隐藏编辑期也须立即执行（不受 !_isVisible / _isSuspended 阻断）；
        // 纯排序差值补读与用户界面联动，在挂起或隐藏期间延后至 ResumeBrowsing 后执行。
        if (s.HasDirectory)
        {
            string key = NormalizeKey(s.Directory);
            bool hasFreshDemand = _minFreshEpoch.ContainsKey(key);
            bool sortMismatch = _session.Folder.SortOrder != _desiredSortOrder;
            if ((hasFreshDemand && !_isDraining()) || (sortMismatch && activeVisible))
            {
                if (!IsFailedFor(s.Directory))
                {
                    _runUiAction(() => ReadFolderCoreAsync(s.Directory, FolderReadKind.Reload, _windowLifetimeToken));
                    return;
                }
            }
        }

        // 4.3 目录树强刷（F5 与目录变化待办共用同一通道）。
        bool needTree = HasPendingTreeReload || _needManualTreeReload;
        if (needTree && activeVisible)
        {
            long demandSeq = _treeReloadSeq;
            if (_activeTreeReloadRunId == 0 || _activeTreeReloadIsExternal || _activeTreeReloadDemandSeq != demandSeq)
            {
                long pendingId = _pendingDirectoryChange?.Id ?? 0;
                long coveredExternalSeq = _externalRefreshSeq;
                long runId = ++_treeReloadRunId;
                _activeTreeReloadRunId = runId;
                _activeTreeReloadDemandSeq = demandSeq;
                _activeTreeReloadIsExternal = false;
                _activeTreeReloadExternalSeq = 0;
                _runUiAction(() => RunTreeReloadAsync(runId, demandSeq, pendingId, s, externalRefreshSeq: 0, coveredExternalSeq));
            }
            return;
        }

        // 4.4 隐藏写入后的刷新。
        if (activeVisible && _pendingHiddenWriteRefresh is { HasDirectory: true } hw)
        {
            if (ImageSessionService.SameSnapshot(s, hw))
            {
                if (!IsFailedFor(hw.Directory))
                {
                    _runUiAction(() => ReadFolderCoreAsync(hw.Directory, FolderReadKind.HiddenWriteRefresh, _windowLifetimeToken));
                    return;
                }
            }
            else
            {
                _pendingHiddenWriteRefresh = null;
            }
        }

        // 4.5 收敛结算：先结算已满足条件的既有等待者（F5 / D134），避免被外部静默对账延迟或污染。
        if (_pendingDirectoryChange is { Affected: null, NeedTreeReload: false })
        {
            _pendingDirectoryChange = null;
            NotifyPendingDirectoryChangeSettled();
        }

        if (s.HasDirectory && !HasStalePendingListing && !_isSuspended() && !_hasPublishedListing())
        {
            _projectListing();
        }

        SettleWaiters(s);

        // 4.6 外部目录监听触发的自动静默补读（优先级最低；列表异常不阻塞独立的外部树待办收敛）。
        if (activeVisible && !_isExternalRefreshDeferred() && _pendingExternalRefresh is { } ext)
        {
            if (ext.RequiredEpoch > 0 && !IsFailedFor(ext.Directory))
            {
                _runUiAction(() => StartExternalAutoReadAsync(ext.Directory));
                return;
            }

            if (ext.NeedTreeReload && _externalRefreshSeq != _failedExternalTreeSeq)
            {
                long extSeq = _externalRefreshSeq;
                if (_activeTreeReloadRunId == 0 || !_activeTreeReloadIsExternal || _activeTreeReloadExternalSeq != extSeq)
                {
                    long runId = ++_treeReloadRunId;
                    _activeTreeReloadRunId = runId;
                    _activeTreeReloadDemandSeq = 0;
                    _activeTreeReloadIsExternal = true;
                    _activeTreeReloadExternalSeq = extSeq;
                    _runUiAction(() => RunTreeReloadAsync(runId, demandSeq: 0, pendingId: 0, s, extSeq, extSeq));
                }
                return;
            }
        }
    }

    private bool OrdinaryReloadYields(string directory) =>
        _currentRead is { Kind: FolderReadKind.Navigate or FolderReadKind.Reload } held &&
        (held.SwitchesDirectory || ImageSessionService.SamePath(directory, held.Target) ||
            ImageSessionService.SamePath(directory, _session.Folder.Directory));

    private static string NormalizeKey(string directory) =>
        ImageSessionService.TryNormalizeDirectoryPath(directory) ?? directory;

    private void PruneMinFreshEpoch(FolderSnapshot s)
    {
        if (_minFreshEpoch.Count == 0)
        {
            return;
        }

        string? currentKey = s.HasDirectory ? NormalizeKey(s.Directory) : null;
        string? activeTargetKey = _currentRead is { } active ? NormalizeKey(active.Target) : null;

        List<string>? toRemove = null;
        foreach (var pair in _minFreshEpoch)
        {
            bool matchesCurrent = currentKey is not null && ImageSessionService.PathComparer.Equals(pair.Key, currentKey);
            bool matchesActive = activeTargetKey is not null && ImageSessionService.PathComparer.Equals(pair.Key, activeTargetKey);
            if (!matchesCurrent && !matchesActive)
            {
                (toRemove ??= []).Add(pair.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (string key in toRemove)
            {
                _minFreshEpoch.Remove(key);
            }
        }

        if (currentKey is not null &&
            _minFreshEpoch.TryGetValue(currentKey, out long required) &&
            _session.Folder.SampleEpoch >= required)
        {
            _minFreshEpoch.Remove(currentKey);
        }
    }

    private void PrunePendingExternalRefresh(FolderSnapshot s)
    {
        if (_pendingExternalRefresh is not { } ext)
        {
            return;
        }

        if (!s.HasDirectory || !ImageSessionService.SamePath(ext.Directory, s.Directory))
        {
            _pendingExternalRefresh = null;
            _failedExternalTreeSeq = 0;
            return;
        }

        if (ext.RequiredEpoch > 0 && _session.Folder.SampleEpoch >= ext.RequiredEpoch)
        {
            _pendingExternalRefresh = ext.NeedTreeReload
                ? ext with { RequiredEpoch = 0 }
                : null;
        }
    }

    private void PruneFailedKey(FolderSnapshot s)
    {
        if (_failedKey is not { } failed)
        {
            return;
        }

        long currentMinEpoch = s.HasDirectory ? _minFreshEpoch.GetValueOrDefault(NormalizeKey(s.Directory), 0) : 0;
        long pendingChangeId = _pendingDirectoryChange?.Id ?? 0;
        if (!s.HasDirectory ||
            failed.Generation != s.Generation ||
            !ImageSessionService.SamePath(failed.Directory, s.Directory) ||
            failed.Order != _desiredSortOrder ||
            failed.MinEpoch != currentMinEpoch ||
            failed.PendingChangeId != pendingChangeId ||
            failed.ExternalRefreshSeq != _externalRefreshSeq)
        {
            _failedKey = null;
        }
    }

    private bool IsFailedFor(string directory)
    {
        if (_failedKey is not { } failed)
        {
            return false;
        }

        var current = _session.Snapshot;
        long minEpoch = _minFreshEpoch.GetValueOrDefault(NormalizeKey(directory), 0);
        long pendingChangeId = _pendingDirectoryChange?.Id ?? 0;
        return current.HasDirectory &&
            failed.Generation == current.Generation &&
            ImageSessionService.SamePath(failed.Directory, directory) &&
            failed.Order == _desiredSortOrder &&
            failed.MinEpoch == minEpoch &&
            failed.PendingChangeId == pendingChangeId &&
            failed.ExternalRefreshSeq == _externalRefreshSeq;
    }

    private ReconcileWaiter RegisterWaiter(string directory, long requiredEpoch, bool allowEmptySuccess,
        bool requiresTreeReload, CancellationToken ct)
    {
        var waiter = new ReconcileWaiter
        {
            ForTransferConvergence = false,
            TargetDirectory = directory,
            RequiredEpoch = requiredEpoch,
            AllowEmptySuccess = allowEmptySuccess,
            RequiresTreeReload = requiresTreeReload,
            TreeReloadSeq = requiresTreeReload ? _treeReloadSeq : 0,
            StartGeneration = _session.Folder.Generation,
            Ct = ct
        };

        if (ct.CanBeCanceled)
        {
            waiter.Registration = ct.Register(static state =>
            {
                var (coord, w) = ((BrowserFolderCoordinator, ReconcileWaiter))state!;
                w.Completion.TrySetResult(false);
                if (Dispatcher.UIThread.CheckAccess())
                {
                    coord.RemoveCompletedWaiter(w);
                }
                else
                {
                    Dispatcher.UIThread.Post(() => coord.RemoveCompletedWaiter(w));
                }
            }, (this, waiter));
        }

        _waiters.Add(waiter);
        return waiter;
    }

    private void RemoveCompletedWaiter(ReconcileWaiter waiter)
    {
        if (_waiters.Remove(waiter))
        {
            waiter.Registration.Dispose();
        }
    }

    /// <summary>
    /// 仅在无在途读取时结算被动等待者：
    /// 取消或已结束→false；已切至他目录→true（让位结束，不回放旧目录）；目标为空且权威清空→false；
    /// 同目录且取样时钟与排序均满足→true；被失败抑制键拦截→false；因挂起／隐藏延后待恢复者保留至恢复后结算。
    /// </summary>
    private void SettleWaiters(FolderSnapshot s)
    {
        if (_waiters.Count == 0 || _currentRead is not null)
        {
            return;
        }

        for (int i = _waiters.Count - 1; i >= 0; i--)
        {
            var w = _waiters[i];
            if (w.Ct.IsCancellationRequested || w.Completion.Task.IsCompleted)
            {
                CompleteWaiterAt(i, false);
                continue;
            }

            if (w.ForTransferConvergence)
            {
                bool activeVisible = !_isDraining() && !_isSuspended() && _isVisible();
                bool transferSettled = !HasPendingDirectoryChange ||
                    !activeVisible ||
                    (HasStalePendingListing && IsFailedFor(_pendingDirectoryChange!.Affected!.Value.Directory)) ||
                    (!HasStalePendingListing && !HasPendingTreeReload);
                if (transferSettled)
                {
                    CompleteWaiterAt(i, true);
                }
                continue;
            }

            if (w.RequiresTreeReload)
            {
                if (_failedTreeReloadSeq != 0 && w.TreeReloadSeq <= _failedTreeReloadSeq)
                {
                    CompleteWaiterAt(i, false);
                    continue;
                }
                if (_needManualTreeReload)
                {
                    continue;
                }
            }

            if (w.AllowEmptySuccess)
            {
                bool result = s.HasDirectory || s.Generation == w.StartGeneration;
                CompleteWaiterAt(i, result);
                continue;
            }

            if (!s.HasDirectory)
            {
                CompleteWaiterAt(i, false);
                continue;
            }

            if (!ImageSessionService.SamePath(w.TargetDirectory, s.Directory))
            {
                CompleteWaiterAt(i, true);
                continue;
            }

            bool freshEnough = _session.Folder.SampleEpoch >= w.RequiredEpoch;
            bool sorted = _session.Folder.SortOrder == _desiredSortOrder;
            if (freshEnough && sorted)
            {
                CompleteWaiterAt(i, true);
            }
            else if (IsFailedFor(s.Directory))
            {
                CompleteWaiterAt(i, false);
            }
        }
    }

    private void CompleteWaiterAt(int index, bool result)
    {
        var waiter = _waiters[index];
        _waiters.RemoveAt(index);
        waiter.Registration.Dispose();
        waiter.Completion.TrySetResult(result);
    }

    private void AbandonAll()
    {
        _pendingDirectoryChange = null;
        _pendingHiddenWriteRefresh = null;
        _pendingExternalRefresh = null;
        _activeTreeReloadRunId = 0;
        _activeTreeReloadDemandSeq = 0;
        _activeTreeReloadIsExternal = false;
        _activeTreeReloadExternalSeq = 0;
        _needManualTreeReload = false;
        _failedExternalTreeSeq = 0;
        _minFreshEpoch.Clear();
        _failedKey = null;

        for (int i = _waiters.Count - 1; i >= 0; i--)
        {
            CompleteWaiterAt(i, false);
        }
    }

    private void DeferPendingDirectoryChange()
    {
        // 只清除当前树刷新执行身份，不再改写 _pendingDirectoryChange.Id，避免 Hide/Show 误消除既有失败抑制键。
        _activeTreeReloadRunId = 0;
        _activeTreeReloadDemandSeq = 0;
        _activeTreeReloadIsExternal = false;
        _activeTreeReloadExternalSeq = 0;
        SettleTransferWaiters();
    }

    private void SettleTransferWaiters()
    {
        for (int i = _waiters.Count - 1; i >= 0; i--)
        {
            if (_waiters[i].ForTransferConvergence)
            {
                CompleteWaiterAt(i, true);
            }
        }
    }

    private void RevokeCurrentRead(bool maintenanceOnly = false, bool externalAutoOnly = false)
    {
        if (_currentRead is not { } current)
        {
            return;
        }

        if (externalAutoOnly && !current.IsExternalAuto)
        {
            return;
        }

        if (maintenanceOnly && !current.IsMaintenance)
        {
            return;
        }

        _currentRead = null;
        current.Cts.Cancel();
    }

    private async Task RunTreeReloadAsync(long runId, long demandSeq, long pendingId, FolderSnapshot expectedSnapshot,
        long externalRefreshSeq = 0, long coveredExternalSeq = 0)
    {
        bool succeeded = false;
        bool wasActiveRun = false;
        try
        {
            await _reloadTree(_session.Folder.Directory, _session.Folder.DirectoryId, pendingId != 0);
            succeeded = true;
        }
        catch (OperationCanceledException) when (_isClosed())
        {
        }
        catch (Exception ex)
        {
            if (_activeTreeReloadRunId == runId && !_isClosed())
            {
                _reportError(ex.Message);
            }
        }
        finally
        {
            if (_activeTreeReloadRunId == runId)
            {
                wasActiveRun = true;
                _activeTreeReloadRunId = 0;
                _activeTreeReloadDemandSeq = 0;
                _activeTreeReloadIsExternal = false;
                _activeTreeReloadExternalSeq = 0;
            }
        }

        if (!wasActiveRun || _isClosed())
        {
            return;
        }

        bool stillCurrent = !_isDraining() && !_isSuspended() && _isVisible() && _currentRead is null &&
            ImageSessionService.SameSnapshot(_session.Snapshot, expectedSnapshot);
        if (stillCurrent || !succeeded)
        {
            if (externalRefreshSeq != 0)
            {
                // 外部静默树刷新与手动/传输树刷新失败状态严格隔离，绝不写脏 _failedTreeReloadSeq。
                if (_pendingExternalRefresh is { NeedTreeReload: true } pendingExt &&
                    _externalRefreshSeq == externalRefreshSeq)
                {
                    if (succeeded)
                    {
                        _failedExternalTreeSeq = 0;
                        _pendingExternalRefresh = pendingExt.RequiredEpoch > 0
                            ? pendingExt with { NeedTreeReload = false }
                            : null;
                    }
                    else
                    {
                        _failedExternalTreeSeq = externalRefreshSeq;
                    }
                }
            }
            else
            {
                if (_treeReloadSeq == demandSeq)
                {
                    _failedTreeReloadSeq = succeeded ? 0 : demandSeq;
                    _needManualTreeReload = false;
                }

                if (succeeded &&
                    _pendingExternalRefresh is { NeedTreeReload: true } pendingExt &&
                    _externalRefreshSeq == coveredExternalSeq)
                {
                    _failedExternalTreeSeq = 0;
                    _pendingExternalRefresh = pendingExt.RequiredEpoch > 0
                        ? pendingExt with { NeedTreeReload = false }
                        : null;
                }

                if (_pendingDirectoryChange is { Id: var currentId, NeedTreeReload: true } pending &&
                    currentId == pendingId)
                {
                    // 若 Affected 已清空则整份移除待办并触发已收敛通知；若重验此前因异常保留 Affected，
                    // 也必须清掉 NeedTreeReload，防止下一轮对账反复重起目录树刷新。
                    _pendingDirectoryChange = pending.Affected is null
                        ? null
                        : pending with { NeedTreeReload = false };
                    if (_pendingDirectoryChange is null)
                    {
                        NotifyPendingDirectoryChangeSettled();
                    }
                }
            }
        }

        Reconcile();
    }

    private Task<bool> StartExternalAutoReadAsync(string directory)
    {
        if (_isClosed() || _isExternalRefreshDeferred() || _isDraining() || _isSuspended() || !_isVisible())
        {
            return Task.FromResult(false);
        }

        _nextReadIsExternalAuto = true;
        try
        {
            return ReadFolderCoreAsync(directory, FolderReadKind.HiddenWriteRefresh, _windowLifetimeToken);
        }
        finally
        {
            _nextReadIsExternalAuto = false;
        }
    }

    /// <summary>
    /// 单一读取槽的执行核心：接管前先撤销旧读取并通知等待中的传输，枚举前采集单调 <c>StartEpoch</c>；
    /// 只有仍持有当前槽位时才可修改导航代次、清空权威失败目录或投影列表；
    /// 无论何种异常退出，<c>finally</c> 均释放现任槽位、按需记录 <see cref="_failedKey"/> 并无条件触发 <see cref="Reconcile"/>。
    /// </summary>
    private async Task<bool> ReadFolderCoreAsync(string directory, FolderReadKind kind, CancellationToken ct)
    {
        bool isExternalAuto = _nextReadIsExternalAuto;
        _nextReadIsExternalAuto = false;

        if (_isClosed() || ct.IsCancellationRequested)
        {
            return false;
        }

        if (isExternalAuto && (_isExternalRefreshDeferred() || _isDraining() || _isSuspended() || !_isVisible()))
        {
            return false;
        }

        if (!isExternalAuto)
        {
            _closeFullscreen();
        }
        RevokeCurrentRead();
        if (kind is FolderReadKind.Navigate or FolderReadKind.Reload)
        {
            SettleTransferWaiters();
        }

        var startSnapshot = _session.Snapshot;
        long startEpoch = ++_clock;
        BrowserSortOrder order = _desiredSortOrder;
        long startMinEpoch = _minFreshEpoch.GetValueOrDefault(NormalizeKey(directory), 0);
        long startPendingId = _pendingDirectoryChange?.Id ?? 0;
        long startExternalSeq = _externalRefreshSeq;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var request = new FolderReadRequest(++_folderReadSeq, kind, directory, startSnapshot, order, startEpoch, cts, isExternalAuto);
        if (request.SwitchesDirectory)
        {
            _navigationRequests++;
        }

        _currentRead = request;
        bool wasOwner = false;
        bool completedNormally = false;
        try
        {
            if (request.BlocksListing)
            {
                _projectListing();
            }

            ReadStartedForTest?.Invoke(request.Id, directory);
            ReadStartedKindForTest?.Invoke(request.Id, directory, kind);
            var outcome = await _session.RefreshFolderCoreAsync(directory, order, cts.Token, startEpoch);
            if (!ReferenceEquals(_currentRead, request))
            {
                completedNormally = true;
                return false;
            }

            wasOwner = true;
            if (cts.IsCancellationRequested || outcome != FolderRefreshOutcome.Committed)
            {
                _currentRead = null;
                if (!_isClosed())
                {
                    _projectListing();
                }
                completedNormally = true;
                return false;
            }

            // 显式 OpenFolderAsync、ReloadFolderAsync 换到不同目录才计入用户导航；同目录维护重验与普通隐藏写入刷新不计入。
            bool isNavigation = kind == FolderReadKind.Navigate ||
                (kind == FolderReadKind.Reload && !ImageSessionService.SamePath(startSnapshot.Directory, _session.Folder.Directory));
            if (isNavigation)
            {
                NavigationGeneration++;
            }

            // 新代健康提交成功立即退役任何旧代残留的失败抑制，确保新快照后续的失效登记可正常重验。
            _failedKey = null;
            completedNormally = true;
            PruneResolvedPendingListing();
            // 读取已成功提交：同步交接里的提交通知处理方抛出的异常只记诊断，不改写本次读取的返回值、
            // 槽位归属与提交状态；通知前重新核对槽位与取消（清理步骤可能撤销读取）。
            if (!_isClosed() && ReferenceEquals(_currentRead, request) && !cts.IsCancellationRequested)
            {
                try
                {
                    ReadCommitted?.Invoke(new FolderReadCommit(request.Id, request.Kind, request.BlocksListing));
                }
                catch (Exception ex)
                {
                    EditorServices.ReportWarning(nameof(BrowserFolderCoordinator), CoordinatorCommitNotifyFailedMessage, ex);
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            completedNormally = true;
            if (ReferenceEquals(_currentRead, request))
            {
                wasOwner = true;
                _currentRead = null;
                if (!_isClosed())
                {
                    _projectListing();
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            completedNormally = true;
            if (ReferenceEquals(_currentRead, request) && !cts.IsCancellationRequested)
            {
                wasOwner = true;
                _currentRead = null;
                if (!_isClosed())
                {
                    var current = _session.Snapshot;
                    if (ImageSessionService.SameSnapshot(current, startSnapshot) &&
                        current.HasDirectory &&
                        ImageSessionService.SamePath(current.Directory, directory))
                    {
                        if (_session.ClearFolder())
                        {
                            NavigationGeneration++;
                        }
                        PruneResolvedPendingListing();
                    }
                    else
                    {
                        _projectListing();
                    }

                    _reportError(string.Format(CultureInfo.CurrentCulture, FolderUnreadableFormat, directory));
                }
            }
            return false;
        }
        finally
        {
            if (!completedNormally && ReferenceEquals(_currentRead, request))
            {
                wasOwner = true;
                _currentRead = null;
                _failedKey = new FailedReconcileKey(directory, startSnapshot.Generation, order, startMinEpoch, startPendingId, startExternalSeq);
            }
            else if (wasOwner && ReferenceEquals(_currentRead, request))
            {
                _currentRead = null;
            }

            if (wasOwner && !_isClosed())
            {
                Reconcile();
            }

            ReadExitedForTest?.Invoke(request.Id, directory, wasOwner);
        }
    }
}
