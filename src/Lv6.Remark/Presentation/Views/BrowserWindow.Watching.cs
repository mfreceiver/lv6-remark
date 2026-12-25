using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

public partial class BrowserWindow
{
    private static readonly TimeSpan[] WatchRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30)
    ];
    private static readonly TimeSpan WatchDiagnosticThrottle = TimeSpan.FromSeconds(10);

    /// <summary>UI 唤醒投递失败后的补偿投递间隔；用尽即停，不会无限自旋，之后只由新到达的事件再次尝试。</summary>
    private static readonly TimeSpan[] WakeRetryDelays =
    [
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromSeconds(1)
    ];

    /// <summary>
    /// 一次目录监听租约。已知子目录集合在锁内原地增删，不再逐次整份复制；
    /// 监听线程送来的已分类变更先进入线程安全的有界待处理队列，任何时刻最多挂起一个 UI 唤醒回调，
    /// 由它把积累的变更一次性交给合批器；队列溢出时升级为整目录失效，事件风暴不会变成海量 UI 回调。
    /// </summary>
    private sealed class WatchLease
    {
        /// <summary>一次 UI 唤醒之前最多积累的已分类变更数；超出部分不再逐条保留，只合并为整目录失效。</summary>
        internal const int MaxPendingChanges = BrowserDirectoryChangeBatcher.DefaultMaxPendingPaths;

        private readonly BrowserWindow _owner;
        private readonly Action _drainPendingChanges;
        private readonly Func<string, bool> _isKnownDirectory;
        private readonly Func<string, bool> _probeIsDirectory;
        private readonly Lock _knownDirsGate = new();
        private readonly HashSet<string> _knownDirectories;
        private readonly Lock _pendingGate = new();
        private Queue<BrowserDirectoryChangeClassification>? _pending;
        private Queue<BrowserDirectoryChangeClassification>? _draining;
        private bool _wakeScheduled;
        private bool _overflowed;
        private bool _overflowNeedTreeReload;
        private int _droppedChangeCount;
        private int _overflowEscalationCount;
        private long _knownDirectoriesVersion;
        private ITimer? _wakeRetryTimer;
        private int _wakeRetryAttempt;
        private int _batchRetryAttempt;
        private int _errorRetryAttempt;
        private Exception? _pendingWatchError;

        public WatchLease(
            BrowserWindow owner,
            long watchId,
            string directory,
            IReadOnlyList<string> knownDirectories,
            bool reconnectFallback,
            bool treeFallbackOnAttach,
            BrowserDirectoryChangeBatcher batcher)
        {
            _owner = owner;
            WatchId = watchId;
            Directory = directory;
            ReconnectFallback = reconnectFallback;
            TreeFallbackOnAttach = treeFallbackOnAttach;
            CheckTreeDiffOnFallback = !treeFallbackOnAttach;
            Batcher = batcher;
            _knownDirectories = new HashSet<string>(knownDirectories, ImageSessionService.PathComparer);
            // 已知集合此后原地维护；挂载时的子目录快照单独留一份，仅供挂载后的树差异对账读取。
            InitialDirectories = new HashSet<string>(_knownDirectories, ImageSessionService.PathComparer);
            _drainPendingChanges = () => owner.DrainPendingChanges(this);
            _isKnownDirectory = IsKnownDirectory;
            _probeIsDirectory = owner.WatchDirectoryProbeForTest ?? BrowserDirectoryChangeBatcher.ProbeIsDirectory;
        }

        public long WatchId { get; }
        public string Directory { get; }
        public bool ReconnectFallback { get; }
        public bool TreeFallbackOnAttach { get; }
        public bool CheckTreeDiffOnFallback { get; set; }
        public long? MountEpoch { get; set; }
        /// <summary>挂载时的已知子目录快照，只读不改。</summary>
        public HashSet<string> InitialDirectories { get; }
        public BrowserDirectoryChangeBatcher Batcher { get; }
        public IDisposable? Subscription { get; set; }
        public volatile bool Retired;

        /// <summary>待处理队列溢出时丢弃的已分类变更数。</summary>
        public int DroppedChangeCount => Volatile.Read(ref _droppedChangeCount);

        /// <summary>已升级为整目录失效的次数。</summary>
        public int OverflowEscalationCount => Volatile.Read(ref _overflowEscalationCount);

        /// <summary>是否有尚未触发的唤醒补偿投递计时器。</summary>
        public bool HasWakeRetryTimer
        {
            get
            {
                lock (_pendingGate)
                {
                    return _wakeRetryTimer is not null;
                }
            }
        }

        /// <summary>仍在等待 UI 唤醒取走的变更数。</summary>
        public int QueuedChangeCount
        {
            get
            {
                lock (_pendingGate)
                {
                    return _pending?.Count ?? 0;
                }
            }
        }

        /// <summary>是否有尚未被 UI 唤醒取走的整目录失效标记（队列溢出，或合批投递失败后重新登记的对账请求）。</summary>
        public bool HasPendingOverflow
        {
            get
            {
                lock (_pendingGate)
                {
                    return _overflowed;
                }
            }
        }

        public bool IsKnownDirectory(string path)
        {
            lock (_knownDirsGate)
            {
                return _knownDirectories.Contains(path);
            }
        }

        /// <summary>
        /// 监听线程：为一条事件分类，并保证分类内的多次已知子目录查询读到同一份集合快照。
        /// 重命名要同时查旧路径与新路径，而集合会被目录事件与列表刷新改写；这里不在锁内做任何 IO，
        /// 只在集合版本于分类期间保持稳定时采信结果，否则重试。三次重试后集合仍在变化时不返回可能撕裂的
        /// 分类结果（旧路径与新路径各读到一份快照，可能把目录重命名误判成无关变更而跳过树刷新），
        /// 直接给出保守的对账分类并置 <paramref name="forceOverflow"/>：这条事件按整目录失效登记
        /// （与队列溢出走同一条整缓存失效路径），不再作为一条普通的精确失效进入合批。
        /// </summary>
        public BrowserDirectoryChangeClassification ClassifyConsistently(BrowserDirectoryChange change, out bool forceOverflow)
        {
            for (var attempt = 0; ; attempt++)
            {
                var versionBefore = Interlocked.Read(ref _knownDirectoriesVersion);
                var classification = BrowserDirectoryChangeBatcher.Classify(change, _isKnownDirectory, _probeIsDirectory);
                if (Interlocked.Read(ref _knownDirectoriesVersion) == versionBefore)
                {
                    forceOverflow = false;
                    return classification;
                }

                if (attempt >= 2)
                {
                    forceOverflow = true;
                    return ConservativeReconcile;
                }
            }
        }

        /// <summary>无法可靠分类时的保守对账：按整目录刷新列表与树处理。</summary>
        private static readonly BrowserDirectoryChangeClassification ConservativeReconcile = new(true, true, true, null, null);

        public void UpdateKnownDirectories(IReadOnlyList<string> directories)
        {
            lock (_knownDirsGate)
            {
                _knownDirectories.Clear();
                _knownDirectories.UnionWith(directories);
                _knownDirectoriesVersion++;
            }
        }

        public void AddKnownDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return;

            lock (_knownDirsGate)
            {
                if (_knownDirectories.Add(directory))
                {
                    _knownDirectoriesVersion++;
                }
            }
        }

        public void RemoveKnownDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return;

            lock (_knownDirsGate)
            {
                if (_knownDirectories.Remove(directory))
                {
                    _knownDirectoriesVersion++;
                }
            }
        }

        /// <summary>
        /// 监听线程：登记一条已分类变更并确保恰好挂起一个 UI 唤醒。
        /// 队列已满时不再逐条保留，只把丢弃的变更合并成整目录失效标记。
        /// <paramref name="forceOverflow"/> 为 true（分类连续三次读不到稳定的子目录快照）时这条变更不进入队列，
        /// 直接登记为整目录失效：复用同一个唤醒路径，不占容量，也不计入容量丢弃数。
        /// </summary>
        public void EnqueuePending(BrowserDirectoryChangeClassification classification, bool forceOverflow = false)
        {
            bool schedule;
            lock (_pendingGate)
            {
                if (Retired)
                    return;

                _pending ??= new Queue<BrowserDirectoryChangeClassification>(MaxPendingChanges);
                if (forceOverflow)
                {
                    _overflowed = true;
                    _overflowNeedTreeReload = true;
                }
                else if (_pending.Count >= MaxPendingChanges)
                {
                    _overflowed = true;
                    _overflowNeedTreeReload |= classification.NeedTreeReload;
                    _droppedChangeCount++;
                }
                else
                {
                    _pending.Enqueue(classification);
                }

                schedule = !_wakeScheduled;
                _wakeScheduled = true;
            }

            if (schedule)
            {
                DeliverWake();
            }
        }

        /// <summary>
        /// 把唯一的 UI 唤醒交给调度器。无论投递被拒还是抛出异常，都在 <c>finally</c> 里复位唤醒名额：
        /// 被拒或异常时把积压升级为整目录失效并安排有限次补偿投递，窗口已关闭或租约已退役则直接丢弃。
        /// </summary>
        private void DeliverWake()
        {
            var delivered = false;
            try
            {
                delivered = _owner.TryPostToWatchUi(_drainPendingChanges);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 不吞异常：记节流诊断后按投递失败处理，唤醒名额由 finally 复位。
                _owner.ReportThrottledWatchWarning($"目录监听唤醒投递失败“{Directory}”：{ex.Message}", ex);
            }
            finally
            {
                lock (_pendingGate)
                {
                    if (delivered)
                    {
                        _wakeRetryAttempt = 0;
                    }
                    else
                    {
                        HandleWakeDeliveryFailedLocked();
                    }
                }
            }
        }

        /// <summary>调用方必须持有 <see cref="_pendingGate"/>。</summary>
        private void HandleWakeDeliveryFailedLocked()
        {
            _wakeScheduled = false;
            if (Retired || _owner.IsClosedForWatch || !HasPendingWorkLocked())
            {
                // 关闭或退役：积压随租约丢弃，不重试。
                return;
            }

            // 唤醒没有送达，队列里的变更不能按逐条结果采信：升级为整目录失效，
            // 无论最终由补偿投递还是之后到达的事件取走，都按完整重算处理。
            _overflowed = true;
            _overflowNeedTreeReload = true;

            // 挂起的监听错误只能走它自己的补投预算：不能借普通唤醒预算绕过错误补投上限。
            ScheduleWakeRetryLocked(ref (_pendingWatchError is not null ? ref _errorRetryAttempt : ref _wakeRetryAttempt));
        }

        /// <summary>
        /// 调用方必须持有 <see cref="_pendingGate"/>。待处理队列、整目录失效标记与挂起的监听错误都为空时，
        /// 才没有需要唤醒 UI 线程的工作。
        /// </summary>
        private bool HasPendingWorkLocked() => _overflowed || _pendingWatchError is not null || _pending is { Count: > 0 };

        /// <summary>
        /// 调用方必须持有 <see cref="_pendingGate"/>。按 50 / 250 / 1000 ms 排一次补偿唤醒；
        /// <paramref name="attempt"/> 是这次失败的预算计数，用完即停，避免调度器持续拒绝时无限自旋。
        /// </summary>
        private void ScheduleWakeRetryLocked(ref int attempt)
        {
            if (_wakeRetryTimer is not null || attempt >= WakeRetryDelays.Length)
            {
                return;
            }

            _wakeRetryTimer = _owner.CreateWatchTimer(OnWakeRetryTimer, WakeRetryDelays[attempt]);
            attempt++;
        }

        /// <summary>
        /// 合批器的定时线程：合好的批次没能送到 UI 线程（调度器拒绝或抛出异常）。
        /// 批次已经离开合批器，逐条信息不再完整，按整目录对账重新登记为待处理的失效标记：
        /// 列表全量重读、缓存整体失效、树重建，由补偿唤醒取走后重新合批投递。
        /// 复用唤醒补偿计时器与 50 / 250 / 1000 ms 的节奏；连续失败用完预算即停，
        /// 标记留在租约里，由之后到达的事件一并取走，不会无限自旋。租约已退役或窗口已关闭属于正常关闭，直接丢弃。
        /// </summary>
        public void RequeueUndeliveredBatch()
        {
            lock (_pendingGate)
            {
                if (Retired || _owner.IsClosedForWatch)
                {
                    return;
                }

                _overflowed = true;
                _overflowNeedTreeReload = true;

                // 已挂起的 UI 唤醒会连同这份标记一起取走；已有补偿计时器在排队时同样会补上唤醒。
                if (_wakeScheduled)
                {
                    return;
                }

                // 挂起的监听错误优先：它的补投上限不能被批次预算绕过。
                ScheduleWakeRetryLocked(ref (_pendingWatchError is not null ? ref _errorRetryAttempt : ref _batchRetryAttempt));
            }
        }

        /// <summary>合批投递成功：清零批次补偿预算。</summary>
        public void NoteBatchDelivered()
        {
            lock (_pendingGate)
            {
                _batchRetryAttempt = 0;
            }
        }

        /// <summary>
        /// 监听错误的处理没能投递到 UI 线程：把错误挂起在租约里，由补偿唤醒在 UI 线程上补做
        /// （对账、重连都在那边完成）。只保留第一条错误；重复的错误不会重置补投预算。
        /// 补投走租约自己的错误预算，不与普通唤醒、批次共用：那两份预算用尽后到达的错误仍有完整的
        /// 50 / 250 / 1000 ms。预算用尽即停，错误留在租约里，由之后到达的事件或同步点取走。
        /// 租约已退役或窗口已关闭属于正常关闭，直接丢弃。
        /// </summary>
        public void DeferWatchError(Exception error)
        {
            lock (_pendingGate)
            {
                if (Retired || _owner.IsClosedForWatch)
                {
                    return;
                }

                _pendingWatchError ??= error;

                // 已挂起的 UI 唤醒会先处理它；已有补偿计时器在排队时同样会补上唤醒。
                if (_wakeScheduled || _wakeRetryTimer is not null)
                {
                    return;
                }

                ScheduleWakeRetryLocked(ref _errorRetryAttempt);
            }
        }

        /// <summary>
        /// UI 线程：取走挂起的监听错误（若有），之后由调用方在租约锁外处理。
        /// 同时释放唤醒名额：错误处理会让租约退役；即使调用方因窗口状态没有处理，之后的变更也仍能唤醒。
        /// </summary>
        public bool TakePendingWatchError([NotNullWhen(true)] out Exception? error)
        {
            lock (_pendingGate)
            {
                error = _pendingWatchError;
                _pendingWatchError = null;
                if (error is not null)
                {
                    _wakeScheduled = false;
                }

                return error is not null;
            }
        }

        private void OnWakeRetryTimer(object? state)
        {
            ITimer? timer;
            lock (_pendingGate)
            {
                timer = _wakeRetryTimer;
                _wakeRetryTimer = null;
            }

            timer?.Dispose();
            TryDeliverWake();
        }

        /// <summary>补偿投递入口：仍有积压（队列里的变更或整目录失效标记）且没有已挂起的唤醒时再投递一次，已取走或已退役则什么都不做。</summary>
        private void TryDeliverWake()
        {
            bool schedule;
            lock (_pendingGate)
            {
                if (Retired || _wakeScheduled || !HasPendingWorkLocked())
                {
                    return;
                }

                schedule = true;
                _wakeScheduled = true;
            }

            if (schedule)
            {
                DeliverWake();
            }
        }

        /// <summary>
        /// UI 线程：取走当前积累的变更与溢出标记并释放唤醒名额。
        /// 返回的队列归调用方独占，用完必须 <see cref="Queue{T}.Clear"/>，下次交换后继续复用。
        /// </summary>
        public Queue<BrowserDirectoryChangeClassification>? TakePendingWork(
            out Exception? error,
            out bool overflowed,
            out bool overflowNeedTreeReload)
        {
            lock (_pendingGate)
            {
                _wakeScheduled = false;
                if (_pendingWatchError is { } pendingError)
                {
                    error = pendingError;
                    _pendingWatchError = null;
                    overflowed = false;
                    overflowNeedTreeReload = false;
                    return null;
                }

                error = null;
                overflowed = _overflowed;
                overflowNeedTreeReload = _overflowNeedTreeReload;
                _overflowed = false;
                _overflowNeedTreeReload = false;

                var taken = _pending;
                _pending = _draining;
                _draining = taken;
                return taken;
            }
        }

        public void NoteOverflowEscalation() => Interlocked.Increment(ref _overflowEscalationCount);

        public void Retire()
        {
            ITimer? wakeRetryTimer;
            lock (_pendingGate)
            {
                if (Retired)
                    return;

                Retired = true;
                _pending?.Clear();
                _pendingWatchError = null;
                wakeRetryTimer = _wakeRetryTimer;
                _wakeRetryTimer = null;
            }

            // 补偿投递计时器与租约同寿命：退役后不再有任何唤醒来源。
            wakeRetryTimer?.Dispose();
            Batcher.Dispose();
            var subscription = Subscription;
            Subscription = null;
            subscription?.Dispose();
        }
    }

    private sealed class InteractionGuardScope(BrowserWindow owner) : IDisposable
    {
        private BrowserWindow? _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndInteractionGuard();
        }
    }

    private WatchLease? _activeWatch;
    private long _watchSeq;
    private bool _watchPaused = true;
    private bool _deactivatedSinceActive;
    private ITimer? _watchRetryTimer;
    private string? _watchRetryDirectory;
    private int _watchRetryAttempt;

    /// <summary>
    /// 退避重连的代次与补投状态，统一由 <see cref="_watchReconnectGate"/> 保护：重连计时器线程与 UI 线程都会访问。
    /// 每次补投分配独立的票据，只有代次与票据都匹配的回调才能改动这份状态——迟到的回调不能替换新一代的
    /// 补偿计时器、改写它的 payload 或重置它的预算。
    /// </summary>
    private readonly object _watchReconnectGate = new();
    private long _watchRetrySeq;
    private (long Seq, string Directory) _watchReconnectPayload;
    private int _watchReconnectPostAttempt;
    private ITimer? _watchReconnectPostTimer;
    private object? _watchReconnectPostTicket;

    /// <summary>退避重连的投递补偿已用尽：这次重连不会再自行恢复，下一个同步点重新起租。</summary>
    private bool _watchReconnectStalled;
    private long _lastWatchDiagnosticTicks;
    private int _watchWakePosts;
    private int _interactionGuardCount;
    private bool _pendingVisualReloadAll;
    private int _watchWholeCacheInvalidationCount;
    private (bool Overflowed, bool NeedListReload, bool NeedTreeReload, int InvalidatedPathCount) _lastAppliedWatchBatchForTest;
    private readonly HashSet<string> _pendingVisualReloadPaths = new(ImageSessionService.PathComparer);
    private IDisposable? _dragInteractionGuard;
    private IDisposable? _blankMenuInteractionGuard;
    private IDisposable? _fullscreenInteractionGuard;

    internal event Action<string?>? ThumbnailsInvalidated;

    internal bool IsExternalRefreshDeferred => _interactionGuardCount > 0 || _fullscreen is not null;
    internal long ActiveWatchIdForTest => _activeWatch is { Retired: false } lease ? lease.WatchId : 0;
    internal string? ActiveWatchDirectoryForTest => _activeWatch is { Retired: false } lease ? lease.Directory : null;
    internal int InteractionGuardCountForTest => _interactionGuardCount;

    /// <summary>是否还有尚未触发的退避重连计时器（与补偿投递状态同在 <see cref="_watchReconnectGate"/> 内读取）。</summary>
    internal bool HasWatchRetryTimerForTest
    {
        get
        {
            lock (_watchReconnectGate)
            {
                return _watchRetryTimer is not null;
            }
        }
    }

    /// <summary>重连投递被拒后是否还有尚未触发的补偿投递计时器。</summary>
    internal bool HasWatchReconnectPostRetryTimerForTest
    {
        get
        {
            lock (_watchReconnectGate)
            {
                return _watchReconnectPostTimer is not null;
            }
        }
    }

    /// <summary>退避重连的投递补偿已用尽：这次重连不会再自行恢复，下一个同步点会重新起租。</summary>
    internal bool HasStalledWatchReconnectForTest
    {
        get
        {
            lock (_watchReconnectGate)
            {
                return _watchReconnectStalled;
            }
        }
    }

    internal event Action<long, string>? DirectoryWatchAttachedForTest;

    /// <summary>本窗口为目录变更投递的 UI 唤醒回调总数（跨租约累计，用于观测事件风暴下的调度合并）。</summary>
    internal int WatchWakePostCountForTest => Volatile.Read(ref _watchWakePosts);

    /// <summary>当前租约因待处理队列溢出而丢弃的已分类变更数。</summary>
    internal int WatchDroppedChangeCountForTest => _activeWatch?.DroppedChangeCount ?? 0;

    /// <summary>当前租约升级为整目录失效的次数。</summary>
    internal int WatchOverflowEscalationCountForTest => _activeWatch?.OverflowEscalationCount ?? 0;

    /// <summary>当前租约仍在等待 UI 唤醒取走的变更数。</summary>
    internal int WatchQueuedChangeCountForTest => _activeWatch?.QueuedChangeCount ?? 0;

    /// <summary>一次 UI 唤醒之前最多积累的已分类变更数。</summary>
    internal static int WatchPendingCapacityForTest => WatchLease.MaxPendingChanges;

    /// <summary>当前租约是否有尚未触发的唤醒补偿投递计时器（UI 投递被拒或抛出异常后才会出现）。</summary>
    internal bool HasWatchWakeRetryTimerForTest => _activeWatch?.HasWakeRetryTimer == true;

    /// <summary>当前租约是否有尚未被 UI 唤醒取走的整目录失效标记（队列溢出，或 UI 投递失败后重新登记的对账请求）。</summary>
    internal bool HasPendingWatchOverflowForTest => _activeWatch?.HasPendingOverflow == true;

    /// <summary>最近一次实际应用到窗口的目录变更批次（关闭、切图等被跳过的批次不记录）。</summary>
    internal (bool Overflowed, bool NeedListReload, bool NeedTreeReload, int InvalidatedPathCount) LastAppliedWatchBatchForTest =>
        _lastAppliedWatchBatchForTest;

    /// <summary>整目录失效批次实际清空全部缩略图与预览缓存的次数（跨租约累计）。</summary>
    internal int WatchWholeCacheInvalidationCountForTest => Volatile.Read(ref _watchWholeCacheInvalidationCount);

    /// <summary>
    /// 测试注入：目录监听的 UI 唤醒投递闸门。返回 true 按生产路径继续投递，返回 false 模拟调度器拒绝，
    /// 直接抛出异常则模拟调度器故障。生产环境恒为 null。
    /// </summary>
    internal Func<Action, bool>? WatchUiPostGateForTest { get; set; }

    /// <summary>
    /// 测试注入：新挂载租约在分类期间探测"路径是否为目录"的函数，用来在分类途中制造已知子目录集合的变化。
    /// 生产环境恒为 null，走 <see cref="BrowserDirectoryChangeBatcher.ProbeIsDirectory"/>。
    /// </summary>
    internal Func<string, bool>? WatchDirectoryProbeForTest { get; set; }

    /// <summary>测试入口：等价于树节点加载完成后回填当前租约的已知子目录集合。</summary>
    internal void UpdateKnownDirectoriesForTest(string directory, IReadOnlyList<string> children) =>
        UpdateActiveWatchKnownDirectories(directory, children);

    /// <summary>测试入口：等价于兜底刷新提交 / 恢复可见时的目录监听同步（不先取消进行中的退避重连）。</summary>
    internal void ResyncDirectoryWatchForTest() => SyncDirectoryWatch();

    /// <summary>窗口已关闭或正在关闭：目录监听不再需要任何唤醒，积压随租约丢弃。</summary>
    private bool IsClosedForWatch => _closed;

    /// <summary>在监听时钟上创建一次性计时器（测试可手动推进），到期后调用 <paramref name="callback"/>。</summary>
    private ITimer CreateWatchTimer(System.Threading.TimerCallback callback, TimeSpan dueTime) =>
        _watchTimeProvider.CreateTimer(callback, null, dueTime, Timeout.InfiniteTimeSpan);

    internal void SetDirectoryWatcherForTest(IBrowserDirectoryWatcher watcher)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        CancelWatchRetry();
        RetireActiveWatch();
        ClearPendingVisualReloads();
        _directoryWatcher = watcher;
        _watchRetryAttempt = 0;
        if (!ReferenceEquals(watcher, NoOpBrowserDirectoryWatcher.Instance))
            SyncDirectoryWatch();
    }

    private bool IsWatchEnabled =>
        !ReferenceEquals(_directoryWatcher, NoOpBrowserDirectoryWatcher.Instance);

    internal IDisposable BeginInteractionGuard()
    {
        _interactionGuardCount++;
        if (_interactionGuardCount == 1)
        {
            _coordinator.OnExternalRefreshDeferredChanged(true);
        }
        return new InteractionGuardScope(this);
    }

    private void EndInteractionGuard()
    {
        if (_interactionGuardCount <= 0)
            return;

        _interactionGuardCount--;
        if (_interactionGuardCount == 0 && _fullscreen is null)
        {
            _coordinator.OnExternalRefreshDeferredChanged(false);
            FlushPendingFilter();
            FlushPendingDeleteSelection();
            FlushPendingVisualReloads();
        }
    }

    private void AcquireDragGuard() => _dragInteractionGuard ??= BeginInteractionGuard();

    private void ReleaseDragGuard()
    {
        var guard = _dragInteractionGuard;
        _dragInteractionGuard = null;
        guard?.Dispose();
    }

    private void OnThumbnailGridMenuClosed(object? sender, RoutedEventArgs e)
    {
        var guard = _blankMenuInteractionGuard;
        _blankMenuInteractionGuard = null;
        guard?.Dispose();
    }

    private void OnWindowActivatedForWatch()
    {
        if (!_deactivatedSinceActive)
            return;

        _deactivatedSinceActive = false;
        if (!IsWatchEnabled || _closed || _suspended || _draining || !IsVisible)
            return;

        string? committed = ImageSessionService.TryNormalizeDirectoryPath(_session.Folder.Directory);
        if (!string.IsNullOrEmpty(committed))
        {
            _thumbnails.Clear();
            _previews.Clear();
            bool listPending = RequestWatchReconcile(committed, needTreeReload: true);
            ScheduleOrReloadVisuals(reloadAll: true, [], listPending);
        }
    }

    private void OnWatchPaused()
    {
        _watchPaused = true;
        CancelWatchRetry();
        RetireActiveWatch();
        ClearPendingVisualReloads();
    }

    private void OnWatchVisibleResumed()
    {
        if (_closed || _suspended || _draining || !IsVisible)
            return;

        bool wasPaused = _watchPaused;
        SyncDirectoryWatch(forceReconcile: wasPaused);
        if (wasPaused)
            _deactivatedSinceActive = false;
    }

    private void OnWatchDrainStarted() => OnWatchPaused();

    private void OnWatchDrainCancelled()
    {
        if (_closed || _suspended || _draining || !IsVisible)
            return;

        SyncDirectoryWatch(forceReconcile: true);
    }

    private void DisposeDirectoryWatch()
    {
        _watchPaused = true;
        CancelWatchRetry();
        RetireActiveWatch();
        ReleaseDragGuard();

        var blankGuard = _blankMenuInteractionGuard;
        _blankMenuInteractionGuard = null;
        blankGuard?.Dispose();

        var fullscreenGuard = _fullscreenInteractionGuard;
        _fullscreenInteractionGuard = null;
        fullscreenGuard?.Dispose();
    }

    private void SyncDirectoryWatch(bool forceReconcile = false)
    {
        if (!IsWatchEnabled)
            return;

        bool canWatch = _ready && !_closed && !_suspended && !_draining && IsVisible;
        if (!canWatch)
        {
            _watchPaused = true;
            CancelWatchRetry();
            RetireActiveWatch();
            return;
        }

        string? committed = ImageSessionService.TryNormalizeDirectoryPath(_session.Folder.Directory);
        if (string.IsNullOrEmpty(committed))
        {
            _watchPaused = false;
            CancelWatchRetry();
            RetireActiveWatch();
            return;
        }

        _watchPaused = false;
        if (_activeWatch is { Retired: false } existing &&
            ImageSessionService.PathComparer.Equals(existing.Directory, committed))
        {
            // 同步点兜底：监听错误的处理若因 UI 投递持续被拒而滞留在租约里（哪怕补投已用尽、出错的监听永久沉默），
            // 由这里接管；处理后租约已退役并进入退避，本次同步到此为止。
            if (TryHandlePendingWatchError(existing))
                return;

            bool treeChanged = false;
            if (forceReconcile)
            {
                existing.CheckTreeDiffOnFallback = false;
            }
            else if (existing.CheckTreeDiffOnFallback &&
                existing.MountEpoch is { } mountEpoch &&
                _session.Folder.SampleEpoch >= mountEpoch)
            {
                existing.CheckTreeDiffOnFallback = false;
                treeChanged = !SameDirectorySet(existing.InitialDirectories, _session.Folder.Directories);
            }
            existing.UpdateKnownDirectories(_session.Folder.Directories);
            if (forceReconcile || treeChanged)
            {
                RequestWatchReconcile(committed, needTreeReload: true);
            }
            return;
        }

        // 若当前目录正处于退避重连等待中，不要因兜底刷新提交而取消退避或立即重连。
        var (waitingBackoff, stalledBackoff) = GetWatchRetryState(committed);
        if (waitingBackoff)
        {
            if (!stalledBackoff)
            {
                // 同目录的正常退避：继续等退避计时器。
                if (forceReconcile)
                {
                    RequestWatchReconcile(committed, needTreeReload: true);
                }

                return;
            }

            // 同目录的重连投递已搁浅（补偿用尽）：不能再等下去，但也不按普通切目录处理——
            // 保持重连语义重新起租：挂载后清空双缓存并做树对账；退避次数保留，
            // 这次挂载失败就沿原退避序列继续，挂载成功后由 CreateWatchAsync 清零。
            CancelWatchRetry();
            RetireActiveWatch();
            StartWatchLease(committed, reconnectFallback: true, treeFallbackOnAttach: true);
            return;
        }

        // 真正切目录（或没有退避在等待）：普通起租，退避与搁浅状态一并重置，不带到新目录。
        CancelWatchRetry();
        _watchRetryAttempt = 0;
        RetireActiveWatch();
        ClearPendingVisualReloads();
        StartWatchLease(committed, reconnectFallback: false, treeFallbackOnAttach: forceReconcile);
    }

    /// <summary>在 <see cref="_watchReconnectGate"/> 内取一份退避重连状态的只读快照：当前目录是否在退避等待、是否已搁浅。</summary>
    private (bool Waiting, bool Stalled) GetWatchRetryState(string directory)
    {
        lock (_watchReconnectGate)
        {
            bool waiting = _watchRetryTimer is not null &&
                _watchRetryDirectory is not null &&
                ImageSessionService.PathComparer.Equals(_watchRetryDirectory, directory);
            return (waiting, waiting && _watchReconnectStalled);
        }
    }

    private void StartWatchLease(string directory, bool reconnectFallback, bool treeFallbackOnAttach)
    {
        long watchId = ++_watchSeq;
        var batcher = new BrowserDirectoryChangeBatcher(
            watchId,
            _watchTimeProvider,
            OnWatchBatchFlushed);
        var lease = new WatchLease(
            this,
            watchId,
            directory,
            _session.Folder.Directories,
            reconnectFallback,
            treeFallbackOnAttach || reconnectFallback,
            batcher);
        _activeWatch = lease;
        _ = CreateWatchAsync(lease);
    }

    private async Task CreateWatchAsync(WatchLease lease)
    {
        IDisposable? subscription = null;
        Exception? error = null;
        try
        {
            subscription = await Task.Run(() =>
                _directoryWatcher.Watch(
                    lease.Directory,
                    change => OnRawDirectoryChange(lease, change),
                    ex => OnRawDirectoryError(lease, ex)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            error = ex;
        }

        if (_closed || lease.Retired || !ReferenceEquals(_activeWatch, lease) ||
            _suspended || _draining || !IsVisible ||
            !ImageSessionService.SamePath(lease.Directory, _session.Folder.Directory))
        {
            subscription?.Dispose();
            return;
        }

        if (error is not null)
        {
            ReportThrottledWatchWarning($"无法监听目录“{lease.Directory}”：{error.Message}", error);
            RetireActiveWatch();
            ScheduleWatchRetry(lease.Directory);
            return;
        }

        lease.Subscription = subscription;
        _watchRetryAttempt = 0;
        DirectoryWatchAttachedForTest?.Invoke(lease.WatchId, lease.Directory);

        if (lease.ReconnectFallback)
        {
            _thumbnails.Clear();
            _previews.Clear();
        }

        // 每个新租约启用成功后都登记一次可去重的静默兜底对账：
        // - 恢复可见与重连直接同时要求树刷新；
        // - 常规切目录先做静默列表对账，仅当挂载后取样发现直接子目录集合变化时补一次树刷新，避免无变化时重建树根与丢失横滚偏移。
        long mountEpoch = _coordinator.CaptureExternalChangeEpoch();
        if (lease.CheckTreeDiffOnFallback)
        {
            lease.MountEpoch = mountEpoch;
        }
        bool listPending = _coordinator.RequestExternalRefresh(lease.Directory, mountEpoch, lease.TreeFallbackOnAttach);
        if (lease.ReconnectFallback)
        {
            ScheduleOrReloadVisuals(reloadAll: true, [], listPending);
        }
    }

    private static bool SameDirectorySet(HashSet<string> known, IReadOnlyList<string> actual)
    {
        if (known.Count != actual.Count)
            return false;

        for (int i = 0; i < actual.Count; i++)
        {
            if (!known.Contains(actual[i]))
                return false;
        }

        return true;
    }

    private void SyncKnownDirectoriesFromTree(string directory)
    {
        if (Folders.GetDirectChildDirectories(directory) is { } children)
        {
            UpdateActiveWatchKnownDirectories(directory, children);
        }
    }

    private void OnTreeDirectoryChildrenLoaded(string directory, IReadOnlyList<string> children) =>
        UpdateActiveWatchKnownDirectories(directory, children);

    private void UpdateActiveWatchKnownDirectories(string directory, IReadOnlyList<string> children)
    {
        if (_activeWatch is { Retired: false } lease &&
            ImageSessionService.SamePath(lease.Directory, directory))
        {
            lease.UpdateKnownDirectories(children);
        }
    }

    /// <summary>
    /// 监听线程：分类、维护已知子目录集合并把结果登记进租约的有界待处理队列，
    /// 本方法不等待 UI 线程；UI 唤醒由 <see cref="WatchLease.EnqueuePending"/> 合并为最多一个。
    /// </summary>
    private void OnRawDirectoryChange(WatchLease lease, BrowserDirectoryChange change)
    {
        try
        {
            // 租约已退役或已被新租约取代属于正常的取消/关闭，静默丢弃迟到的事件。
            if (lease.Retired || !ReferenceEquals(Volatile.Read(ref _activeWatch), lease))
                return;

            var classification = lease.ClassifyConsistently(change, out bool forceOverflow);
            if (!classification.IsRelevant)
                return;

            if (classification.RemovedDirectoryPath is { } removedDir)
            {
                lease.RemoveKnownDirectory(removedDir);
            }
            if (classification.SecondaryRemovedDirectoryPath is { } secondaryRemovedDir)
            {
                lease.RemoveKnownDirectory(secondaryRemovedDir);
            }
            if (classification.ConfirmedDirectoryPath is { } confirmedDir)
            {
                lease.AddKnownDirectory(confirmedDir);
            }

            lease.EnqueuePending(classification, forceOverflow);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 走到这里的是意外的运行期失败：记节流诊断，不吞掉也不让监听线程上的异常外泄。
            ReportThrottledWatchWarning($"目录变更事件处理失败“{lease.Directory}”：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// UI 线程：取走租约积累的全部变更交给合批器。因果时钟（D151）的代次仍由 UI 线程在观察到变更时采集，
    /// 一次唤醒采集一次，供这一轮的全部变更与溢出标记共用。
    /// </summary>
    private void DrainPendingChanges(WatchLease lease)
    {
        if (_closed || lease.Retired || !ReferenceEquals(Volatile.Read(ref _activeWatch), lease))
            return;

        // 在同一次 _pendingGate 临界区内先检查挂起错误、再交接队列与唤醒名额，
        // 避免“查完错误后、清 _wakeScheduled 前”插入的 DeferWatchError 丢失补投唤醒。
        Queue<BrowserDirectoryChangeClassification>? pending =
            lease.TakePendingWork(out Exception? watchError, out bool overflowed, out bool overflowNeedTreeReload);
        if (watchError is not null)
        {
            HandleDirectoryWatchError(lease, watchError);
            return;
        }
        if (pending is null && !overflowed)
            return;

        long epoch = _coordinator.CaptureExternalChangeEpoch();
        if (pending is not null)
        {
            try
            {
                foreach (BrowserDirectoryChangeClassification classification in pending)
                {
                    if (overflowed)
                    {
                        // 有变更在合批前被丢弃，逐条失效已不完整：升级为整目录失效，
                        // 排队中的变更只取其刷新标志，路径不再逐条登记。
                        overflowNeedTreeReload |= classification.NeedTreeReload;
                    }
                    else
                    {
                        lease.Batcher.Enqueue(classification, epoch);
                    }
                }
            }
            finally
            {
                pending.Clear();
            }
        }

        if (overflowed)
        {
            lease.NoteOverflowEscalation();
            lease.Batcher.MarkOverflow(epoch, overflowNeedTreeReload);
        }
    }

    /// <summary>
    /// 监听线程：把错误处理交给 UI 线程。投递被拒或抛出异常时错误处理不能就此丢掉——
    /// 否则租约既不退役也不重连，监听会无声地停在故障状态；租约仍有效时把错误挂起，
    /// 由补偿唤醒在 UI 线程上补做。租约已退役或窗口已关闭属于正常关闭，随租约作废。
    /// </summary>
    private void OnRawDirectoryError(WatchLease lease, Exception error)
    {
        try
        {
            if (TryPostToWatchUi(() => HandleDirectoryWatchError(lease, error)))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 不吞异常：记节流诊断后按投递失败处理。
            ReportThrottledWatchWarning($"目录监听错误处理投递失败“{lease.Directory}”：{ex.Message}", ex);
        }

        lease.DeferWatchError(error);
    }

    /// <summary>
    /// UI 线程：补做没能投递到 UI 线程的监听错误（若有）。错误在租约锁内取走，处理在锁外进行；
    /// 取到并处理了错误时返回 true，调用方必须立即返回——租约已退役并进入退避，积压的变更随租约作废。
    /// 唤醒回调与同步点（<see cref="SyncDirectoryWatch"/>）共用这一处：出错的监听即使永久沉默、
    /// 补投预算已经用尽，下一个有效的同步点也能接管。
    /// </summary>
    private bool TryHandlePendingWatchError(WatchLease lease)
    {
        if (_closed || lease.Retired || !ReferenceEquals(Volatile.Read(ref _activeWatch), lease) ||
            !lease.TakePendingWatchError(out Exception? error))
        {
            return false;
        }

        HandleDirectoryWatchError(lease, error);
        return true;
    }

    private void HandleDirectoryWatchError(WatchLease lease, Exception error)
    {
        if (_closed || _suspended || _draining || !IsVisible ||
            lease.Retired ||
            !ReferenceEquals(_activeWatch, lease) ||
            !ImageSessionService.SamePath(lease.Directory, _session.Folder.Directory))
        {
            return;
        }

        ReportThrottledWatchWarning($"目录监听中断“{lease.Directory}”：{error.Message}", error);

        // 顺序固定：先退役租约、清空双缓存并登记退避，最后才请求列表与树对账。
        // 对账可能同步重入同步点（列表提交即触发 SyncDirectoryWatch），那时退避必须已经登记，
        // 重入的同步才会把它当成"同目录正常退避"继续等待，而不是立刻又起一个租约。
        RetireActiveWatch();
        _thumbnails.Clear();
        _previews.Clear();
        ScheduleWatchRetry(lease.Directory);
        bool listPending = RequestWatchReconcile(lease.Directory, needTreeReload: true);

        // 与重新激活、重连挂载同一条规矩：双缓存已清空，可见的缩略图与预览要重新取。列表对账已入队时
        // 由它的提交投影重建；对账被因果时钟去重（或已有在途读取可能去重它）时必须立即重取，
        // 否则故障期间磁盘上的改动只能等到下次选中才被看到。
        ScheduleOrReloadVisuals(reloadAll: true, [], listPending);
    }

    /// <summary>
    /// 合批器的定时线程：把合好的批次交给 UI 线程。这次投递的成败同样必须有人负责：
    /// 被调度器拒绝或抛出异常时批次不能就此丢掉——租约仍有效且窗口未关闭时，交回租约按整目录对账
    /// 重新登记（复用有限次补偿唤醒）；租约已退役或窗口已关闭属于正常关闭，批次随租约作废，不重试。
    /// </summary>
    private void OnWatchBatchFlushed(BrowserDirectoryBatch batch)
    {
        WatchLease? lease = Volatile.Read(ref _activeWatch);
        bool delivered = false;
        try
        {
            delivered = TryPostToWatchUi(() => ApplyDirectoryBatch(batch));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 不吞异常：记节流诊断后按投递失败处理。
            ReportThrottledWatchWarning($"目录监听批次投递失败“{lease?.Directory ?? string.Empty}”：{ex.Message}", ex);
        }

        if (lease is not { Retired: false } active || active.WatchId != batch.WatchId || _closed)
        {
            return;
        }

        if (delivered)
        {
            active.NoteBatchDelivered();
        }
        else
        {
            active.RequeueUndeliveredBatch();
        }
    }

    private void ApplyDirectoryBatch(BrowserDirectoryBatch batch)
    {
        if (_closed || _suspended || _draining || !IsVisible ||
            _activeWatch is not { Retired: false } lease ||
            lease.WatchId != batch.WatchId ||
            !ImageSessionService.SamePath(lease.Directory, _session.Folder.Directory))
        {
            return;
        }

        _lastAppliedWatchBatchForTest = (batch.Overflowed, batch.NeedListReload, batch.NeedTreeReload, batch.InvalidatedPaths.Count);
        if (batch.Overflowed)
        {
            Interlocked.Increment(ref _watchWholeCacheInvalidationCount);
            _thumbnails.Clear();
            _previews.Clear();
        }
        else
        {
            foreach (string path in batch.InvalidatedPaths)
            {
                _thumbnails.Invalidate(path);
                _previews.Invalidate(path);
            }
        }

        bool listPending = false;
        if (batch.NeedListReload || batch.NeedTreeReload)
        {
            listPending = _coordinator.RequestExternalRefresh(
                lease.Directory,
                batch.NeedListReload ? batch.RequiredEpoch : 0,
                batch.NeedTreeReload);
        }

        if (batch.Overflowed || batch.InvalidatedPaths.Count > 0)
        {
            ScheduleOrReloadVisuals(batch.Overflowed, batch.InvalidatedPaths, listPending);
        }
    }

    private bool RequestWatchReconcile(string directory, bool needTreeReload)
    {
        long epoch = _coordinator.CaptureExternalChangeEpoch();
        return _coordinator.RequestExternalRefresh(directory, epoch, needTreeReload);
    }

    private void ScheduleOrReloadVisuals(bool reloadAll, IReadOnlyList<string> paths, bool listPending)
    {
        if (IsExternalRefreshDeferred)
        {
            RecordPendingVisualReload(reloadAll, paths);
            return;
        }

        // 若外部列表补读已入队且当前无在途读取，后续投影会重建行并重载预览，避免对已删除选中图误报读取失败。
        // 若列表需求被因果时钟去重，或已有在途读取可能会去重本次需求，则必须立即重取受影响的可见缩略图与预览。
        if (!listPending || _coordinator.HasActiveFolderRead)
        {
            ReloadInvalidatedVisuals(reloadAll, paths);
        }
    }

    private void RecordPendingVisualReload(bool reloadAll, IReadOnlyList<string> paths)
    {
        if (_pendingVisualReloadAll || reloadAll)
        {
            _pendingVisualReloadAll = true;
            _pendingVisualReloadPaths.Clear();
            return;
        }

        foreach (string path in paths)
        {
            if (!_pendingVisualReloadPaths.Contains(path) &&
                _pendingVisualReloadPaths.Count >= BrowserDirectoryChangeBatcher.DefaultMaxPendingPaths)
            {
                _pendingVisualReloadAll = true;
                _pendingVisualReloadPaths.Clear();
                return;
            }

            _pendingVisualReloadPaths.Add(path);
        }
    }

    private void FlushPendingVisualReloads()
    {
        if (!_pendingVisualReloadAll && _pendingVisualReloadPaths.Count == 0)
            return;

        if (_coordinator.HasRunnableExternalListReload && !_coordinator.HasActiveFolderRead)
            return;

        bool reloadAll = _pendingVisualReloadAll;
        string[] paths = reloadAll ? [] : _pendingVisualReloadPaths.ToArray();
        ClearPendingVisualReloads();
        ReloadInvalidatedVisuals(reloadAll, paths);
    }

    private void ClearPendingVisualReloads()
    {
        _pendingVisualReloadAll = false;
        _pendingVisualReloadPaths.Clear();
    }

    private void ReloadInvalidatedVisuals(bool reloadAll, IReadOnlyCollection<string> paths)
    {
        if (_closed || _suspended || _draining || !IsVisible)
            return;

        if (reloadAll)
        {
            ThumbnailsInvalidated?.Invoke(null);
            if (_model.Published.IsValid && _model.Published.SelectedPath is not null)
            {
                _preservePreviewZoom = true;
                _ = LoadPreviewAsync();
            }
            return;
        }

        string? selected = _model.Published.IsValid ? _model.Published.SelectedPath : null;
        bool reloadPreview = false;
        foreach (string path in paths)
        {
            ThumbnailsInvalidated?.Invoke(path);
            if (selected is not null && ImageSessionService.PathComparer.Equals(path, selected))
            {
                reloadPreview = true;
            }
        }

        if (reloadPreview)
        {
            _preservePreviewZoom = true;
            _ = LoadPreviewAsync();
        }
    }

    /// <summary>
    /// UI 线程：登记一代新的退避重连。代次与 payload 在 <see cref="_watchReconnectGate"/> 内建立，
    /// 上一代的计时器、票据、补投预算与搁浅标记在同一个临界区里一并作废；计时器在锁外创建，
    /// 创建期间这代若已被取消，回来核对代次后把它释放掉。
    /// </summary>
    private void ScheduleWatchRetry(string directory)
    {
        if (_closed || _suspended || _draining || !IsVisible || !IsWatchEnabled)
            return;

        int index = Math.Min(_watchRetryAttempt, WatchRetryDelays.Length - 1);
        TimeSpan delay = WatchRetryDelays[index];
        _watchRetryAttempt++;
        ITimer? staleRetryTimer;
        ITimer? stalePostTimer;
        long retrySeq;
        lock (_watchReconnectGate)
        {
            (staleRetryTimer, stalePostTimer) = CancelWatchRetryLocked();
            retrySeq = ++_watchRetrySeq;
            _watchReconnectPayload = (retrySeq, directory);
        }

        var retryTimer = _watchTimeProvider.CreateTimer(
            state => OnWatchRetryTimer(state),
            (retrySeq, directory),
            delay,
            Timeout.InfiniteTimeSpan);
        lock (_watchReconnectGate)
        {
            if (retrySeq == _watchRetrySeq)
            {
                _watchRetryTimer = retryTimer;
                _watchRetryDirectory = directory;
            }
            else
            {
                // 创建期间已被取消或被新一代取代：这个计时器没有归属，锁外释放。
                staleRetryTimer = retryTimer;
            }
        }

        staleRetryTimer?.Dispose();
        stalePostTimer?.Dispose();
    }

    /// <summary>这代重连是否仍是当前代次（未被取消，也未被新的退避取代）。</summary>
    private bool IsCurrentWatchRetry((long Seq, string Directory) retry)
    {
        lock (_watchReconnectGate)
        {
            return _watchRetrySeq == retry.Seq && _watchReconnectPayload == retry;
        }
    }

    /// <summary>
    /// 重连计时器线程：把重连接到 UI 线程。计时器是一次性的，投递被拒或抛出异常时这一轮退避重连
    /// 会永远停在这里（之后没有任何唤醒来源），所以窗口仍开着时安排有限次补偿投递；
    /// 窗口已关闭属于正常关闭，直接放弃；过时的重连（已被新的退避或切目录取代）同样直接放弃。
    /// </summary>
    private void OnWatchRetryTimer(object? state)
    {
        if (state is not ValueTuple<long, string> payload)
            return;

        var retry = (Seq: payload.Item1, Directory: payload.Item2);
        if (!IsCurrentWatchRetry(retry))
            return;

        bool delivered = false;
        try
        {
            delivered = TryPostToWatchUi(() => ReconnectWatchAfterRetry(retry.Seq, retry.Directory));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 不吞异常：记节流诊断后按投递失败处理。
            ReportThrottledWatchWarning($"目录监听重连投递失败“{retry.Directory}”：{ex.Message}", ex);
        }

        if (delivered)
        {
            // 本轮重连已进入 UI 队列，没有继续补投的需要；补投预算只在取消或新建代次时初始化。
            return;
        }

        ScheduleWatchReconnectPostRetry(retry);
    }

    /// <summary>
    /// UI 线程：退避到期后重新起租。过时的重连（已被新的退避或切目录取代）与已不可用的窗口状态直接放弃；
    /// 接管成功后先完整取消这代重连（序号递增，计时器、票据与补偿状态全部作废），再按重连语义起租。
    /// </summary>
    private void ReconnectWatchAfterRetry(long retrySeq, string directory)
    {
        if (_closed || _suspended || _draining || !IsVisible ||
            !IsCurrentWatchRetry((retrySeq, directory)) ||
            !ImageSessionService.SamePath(directory, _session.Folder.Directory))
        {
            return;
        }

        CancelWatchRetry();
        RetireActiveWatch();
        StartWatchLease(directory, reconnectFallback: true, treeFallbackOnAttach: true);
    }

    /// <summary>
    /// 按 50 / 250 / 1000 ms 把同一次重连再送一遍，预算用尽即停，不会无限自旋。
    /// 只接受当前代次与 payload：过时的回调（上一代的投递失败跨过了取消）不得改写新一代的 payload、
    /// 重置它的预算或替换它的补偿计时器。
    /// 用尽后把这次重连标记为搁浅：之后的同步点（恢复可见、兜底刷新提交）不再把它当成"退避等待中"，
    /// 而是按重连语义重新起租。
    /// 登记分两步：锁内校验代次、预留本次的票据并计入预算；锁外创建一次性计时器，再回到锁内核对票据后绑定。
    /// 期间这代已被取消（或回调已经触发）时，刚创建的计时器在锁外释放，不会顶替新一代的状态。
    /// </summary>
    private void ScheduleWatchReconnectPostRetry((long Seq, string Directory) retry)
    {
        if (IsClosedForWatch)
            return;

        object ticket;
        TimeSpan delay;
        lock (_watchReconnectGate)
        {
            if (_watchRetrySeq != retry.Seq || _watchReconnectPayload != retry)
                return;

            if (_watchReconnectPostTimer is not null || _watchReconnectPostTicket is not null)
                return;

            if (_watchReconnectPostAttempt >= WakeRetryDelays.Length)
            {
                _watchReconnectStalled = true;
                return;
            }

            delay = WakeRetryDelays[_watchReconnectPostAttempt];
            _watchReconnectPostAttempt++;
            ticket = new object();
            _watchReconnectPostTicket = ticket;
        }

        var timer = _watchTimeProvider.CreateTimer(
            _ => OnWatchReconnectPostRetryTimer(retry, ticket),
            null,
            delay,
            Timeout.InfiniteTimeSpan);
        bool bound;
        lock (_watchReconnectGate)
        {
            bound = _watchRetrySeq == retry.Seq && ReferenceEquals(_watchReconnectPostTicket, ticket);
            if (bound)
            {
                _watchReconnectPostTimer = timer;
            }
            else if (ReferenceEquals(_watchReconnectPostTicket, ticket))
            {
                // 代次已变而票据还在（只可能是本次登记留下的）：一并摘除。
                _watchReconnectPostTicket = null;
            }
        }

        if (!bound)
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// 补偿投递计时器到期：代次与票据身份同时匹配，才摘除自己的票据与计时器（迟到、过时的回调直接返回）；
    /// 计时器在锁外释放，然后把这次重连再送一遍。
    /// </summary>
    private void OnWatchReconnectPostRetryTimer((long Seq, string Directory) retry, object ticket)
    {
        ITimer? timer;
        lock (_watchReconnectGate)
        {
            if (_watchRetrySeq != retry.Seq || !ReferenceEquals(_watchReconnectPostTicket, ticket))
                return;

            _watchReconnectPostTicket = null;
            timer = _watchReconnectPostTimer;
            _watchReconnectPostTimer = null;
        }

        timer?.Dispose();
        OnWatchRetryTimer((retry.Seq, retry.Directory));
    }

    /// <summary>
    /// 调用方必须持有 <see cref="_watchReconnectGate"/>。作废当前这代退避重连：序号递增使过时的回调全部失效，
    /// 摘除退避计时器、补偿计时器与票据，清空 payload、补投预算与搁浅标记。计时器只摘不释放，由调用方在锁外释放。
    /// </summary>
    private (ITimer? RetryTimer, ITimer? PostRetryTimer) CancelWatchRetryLocked()
    {
        ++_watchRetrySeq;
        var retryTimer = _watchRetryTimer;
        _watchRetryTimer = null;
        _watchRetryDirectory = null;
        var postRetryTimer = _watchReconnectPostTimer;
        _watchReconnectPostTimer = null;
        _watchReconnectPostTicket = null;
        _watchReconnectPayload = default;
        _watchReconnectPostAttempt = 0;
        _watchReconnectStalled = false;
        return (retryTimer, postRetryTimer);
    }

    private void CancelWatchRetry()
    {
        ITimer? retryTimer;
        ITimer? postRetryTimer;
        lock (_watchReconnectGate)
        {
            // 重连投递的补偿随这次重连一并取消，搁浅标记同时清零。
            (retryTimer, postRetryTimer) = CancelWatchRetryLocked();
        }

        retryTimer?.Dispose();
        postRetryTimer?.Dispose();
    }

    private void RetireActiveWatch()
    {
        var lease = Interlocked.Exchange(ref _activeWatch, null);
        lease?.Retire();
    }

    /// <summary>
    /// 节流记录目录监听相关的告警；可从监听线程、定时器线程与 UI 线程并发调用，
    /// 节流时间戳用原子操作维护，同一节流窗口内只发出一条。
    /// </summary>
    private void ReportThrottledWatchWarning(string message, Exception? exception)
    {
        long now = _watchTimeProvider.GetUtcNow().UtcTicks;
        long last = Volatile.Read(ref _lastWatchDiagnosticTicks);
        if (now - last < WatchDiagnosticThrottle.Ticks)
            return;

        if (Interlocked.CompareExchange(ref _lastWatchDiagnosticTicks, now, last) != last)
            return;

        EditorServices.ReportWarning(nameof(BrowserWindow), message, exception);
    }

    /// <summary>
    /// 把回调投递到 UI 线程执行。窗口已关闭时视为正常关闭直接放弃并返回 false；
    /// 调度器停用类异常在窗口仍在时属于意外失败，记节流告警而不是静默丢弃。
    /// </summary>
    /// <returns>回调已进入 UI 队列时为 true。</returns>
    private bool TryPostToWatchUi(Action action)
    {
        if (_closed)
            return false;

        // 测试注入点：返回 false 模拟调度器拒绝投递，直接抛出异常模拟调度器故障；
        // 返回 true 则按生产路径继续投递。生产环境为 null，不参与任何路径。
        if (WatchUiPostGateForTest is { } gate && !gate(action))
        {
            return false;
        }

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed)
                    return;

                try
                {
                    action();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ReportThrottledWatchWarning($"目录监听回调处理失败：{ex.Message}", ex);
                }
            });
            Interlocked.Increment(ref _watchWakePosts);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or TaskCanceledException)
        {
            if (!_closed)
            {
                ReportThrottledWatchWarning($"目录监听 UI 调度失败：{ex.Message}", ex);
            }

            return false;
        }
    }

    private ScrollViewer? FindListingScrollViewer() =>
        _detailsScroll ?? ThumbnailRows.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private void RestoreScrollOffset(Vector? offset)
    {
        if (offset is not { } saved)
            return;

        var rows = ThumbnailRows.ItemsSource;
        if (rows is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || !ReferenceEquals(ThumbnailRows.ItemsSource, rows))
                return;

            if (FindListingScrollViewer() is not { } scroll)
                return;

            double maxX = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
            double maxY = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
            scroll.Offset = new Vector(Math.Clamp(saved.X, 0, maxX), Math.Clamp(saved.Y, 0, maxY));
        }, DispatcherPriority.Loaded);
    }
}
