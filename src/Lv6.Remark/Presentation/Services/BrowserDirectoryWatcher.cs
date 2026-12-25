namespace Lv6.Remark.Presentation.Services;

/// <summary>文件系统目录监听产生的不可变单条变更事件。</summary>
internal readonly record struct BrowserDirectoryChange(
    WatcherChangeTypes Kind,
    string FullPath,
    string? OldFullPath);

/// <summary>浏览目录监听抽象，便于生产使用 <see cref="FileSystemWatcher"/>、测试注入替身。</summary>
internal interface IBrowserDirectoryWatcher
{
    IDisposable Watch(
        string directory,
        Action<BrowserDirectoryChange> onChange,
        Action<Exception> onError);
}

/// <summary>基于 <see cref="FileSystemWatcher"/> 的默认单层目录监听实现。</summary>
internal sealed class FileSystemBrowserDirectoryWatcher : IBrowserDirectoryWatcher
{
    internal const int BufferSizeBytes = 64 * 1024;
    internal static FileSystemBrowserDirectoryWatcher Instance { get; } = new();

    private FileSystemBrowserDirectoryWatcher()
    {
    }

    public IDisposable Watch(
        string directory,
        Action<BrowserDirectoryChange> onChange,
        Action<Exception> onError)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(onChange);
        ArgumentNullException.ThrowIfNull(onError);

        var watcher = new FileSystemWatcher(directory)
        {
            Filter = "*",
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite
                | NotifyFilters.Size
                | NotifyFilters.Attributes,
            InternalBufferSize = BufferSizeBytes
        };

        var subscription = new WatcherSubscription(watcher, onChange, onError);
        try
        {
            watcher.EnableRaisingEvents = true;
            return subscription;
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    private sealed class WatcherSubscription : IDisposable
    {
        private readonly Action<BrowserDirectoryChange> _onChange;
        private readonly Action<Exception> _onError;
        private FileSystemWatcher? _watcher;

        public WatcherSubscription(
            FileSystemWatcher watcher,
            Action<BrowserDirectoryChange> onChange,
            Action<Exception> onError)
        {
            _watcher = watcher;
            _onChange = onChange;
            _onError = onError;

            watcher.Created += OnChanged;
            watcher.Changed += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
        }

        private void OnChanged(object sender, FileSystemEventArgs e)
        {
            if (Volatile.Read(ref _watcher) is null)
                return;

            _onChange(new BrowserDirectoryChange(e.ChangeType, e.FullPath, null));
        }

        private void OnRenamed(object sender, RenamedEventArgs e)
        {
            if (Volatile.Read(ref _watcher) is null)
                return;

            _onChange(new BrowserDirectoryChange(e.ChangeType, e.FullPath, e.OldFullPath));
        }

        private void OnError(object sender, ErrorEventArgs e)
        {
            if (Volatile.Read(ref _watcher) is null)
                return;

            _onError(e.GetException());
        }

        /// <summary>
        /// 非阻塞停止监听：返回后不再派发新的回调；
        /// 若有回调在进入释放前已通过检查，允许其在锁外执行完毕（下游须幂等容忍在途回调收尾）。
        /// </summary>
        public void Dispose()
        {
            var watcher = Interlocked.Exchange(ref _watcher, null);
            if (watcher is null)
                return;

            watcher.Created -= OnChanged;
            watcher.Changed -= OnChanged;
            watcher.Deleted -= OnChanged;
            watcher.Renamed -= OnRenamed;
            watcher.Error -= OnError;

            try
            {
                watcher.EnableRaisingEvents = false;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException)
            {
            }

            watcher.Dispose();
        }
    }
}

/// <summary>无操作目录监听实现，供不需要真实文件系统事件的测试稳定注入。</summary>
internal sealed class NoOpBrowserDirectoryWatcher : IBrowserDirectoryWatcher
{
    internal static NoOpBrowserDirectoryWatcher Instance { get; } = new();

    private NoOpBrowserDirectoryWatcher()
    {
    }

    public IDisposable Watch(
        string directory,
        Action<BrowserDirectoryChange> onChange,
        Action<Exception> onError) => NoOpDisposable.Instance;

    private sealed class NoOpDisposable : IDisposable
    {
        public static NoOpDisposable Instance { get; } = new();
        public void Dispose() { }
    }
}

/// <summary>经分类、去重与防抖合并后的一批目录变更结果。</summary>
internal sealed record BrowserDirectoryBatch(
    long WatchId,
    long RequiredEpoch,
    bool NeedListReload,
    bool NeedTreeReload,
    bool Overflowed,
    IReadOnlyList<string> InvalidatedPaths);

/// <summary>单次变更事件的分类结果。</summary>
internal readonly record struct BrowserDirectoryChangeClassification(
    bool IsRelevant,
    bool NeedListReload,
    bool NeedTreeReload,
    string? FirstInvalidatedPath,
    string? SecondInvalidatedPath,
    string? ConfirmedDirectoryPath = null,
    string? RemovedDirectoryPath = null,
    string? SecondaryRemovedDirectoryPath = null)
{
    public static BrowserDirectoryChangeClassification Ignored => default;
}

/// <summary>
/// 浏览目录变更分类与防抖合批器：
/// 1. 目录判定优先于扩展名（子目录即使叫 <c>foo.png</c> 或 <c>foo.tmp</c> 也只按目录变化处理）；
/// 2. 删除路径按已知子目录集合判断，新增/修改/改名路径可由调用方在后台探测属性；
/// 3. 重命名同时核对旧路径与新路径；
/// 4. 400 ms 尾沿防抖 + 2 s 最长合批（均经注入 <see cref="TimeProvider"/> 调度）；
/// 5. 待失效路径上限 512 项，超限升级为整目录失效（<see cref="BrowserDirectoryBatch.Overflowed"/>）。
/// </summary>
internal sealed class BrowserDirectoryChangeBatcher : IDisposable
{
    internal static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(400);
    internal static readonly TimeSpan DefaultMaxBatchDelay = TimeSpan.FromSeconds(2);
    internal const int DefaultMaxPendingPaths = 512;

    private readonly long _watchId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _maxBatchDelay;
    private readonly int _maxPendingPaths;
    private readonly Action<BrowserDirectoryBatch> _onFlush;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _pendingPaths = new(ImageSessionService.PathComparer);

    private ITimer? _timer;
    private long _timerGeneration;
    private bool _hasPending;
    private bool _needListReload;
    private bool _needTreeReload;
    private bool _overflowed;
    private long _maxEpoch;
    private long _batchStartedTimestamp;
    private bool _disposed;

    internal BrowserDirectoryChangeBatcher(
        long watchId,
        TimeProvider timeProvider,
        Action<BrowserDirectoryBatch> onFlush,
        TimeSpan? debounceDelay = null,
        TimeSpan? maxBatchDelay = null,
        int maxPendingPaths = DefaultMaxPendingPaths)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(onFlush);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingPaths);

        _watchId = watchId;
        _timeProvider = timeProvider;
        _onFlush = onFlush;
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        _maxBatchDelay = maxBatchDelay ?? DefaultMaxBatchDelay;
        _maxPendingPaths = maxPendingPaths;
    }

    internal static BrowserDirectoryChangeClassification Classify(
        BrowserDirectoryChange change,
        Func<string, bool> isKnownDirectory,
        Func<string, bool> probeDirectory)
    {
        ArgumentNullException.ThrowIfNull(isKnownDirectory);
        ArgumentNullException.ThrowIfNull(probeDirectory);

        if (change.Kind == WatcherChangeTypes.Renamed)
        {
            bool listReload = false;
            bool treeReload = false;
            string? firstPath = null;
            string? secondPath = null;
            string? removedDir = null;
            string? secondaryRemovedDir = null;

            if (!string.IsNullOrWhiteSpace(change.OldFullPath))
            {
                if (isKnownDirectory(change.OldFullPath))
                {
                    treeReload = true;
                    removedDir = change.OldFullPath;
                }
                else if (ImageSessionService.IsSupportedExtension(change.OldFullPath))
                {
                    listReload = true;
                    firstPath = change.OldFullPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(change.FullPath))
            {
                bool isKnown = isKnownDirectory(change.FullPath);
                bool isSupported = ImageSessionService.IsSupportedExtension(change.FullPath);
                bool probedDir = (!isKnown || isSupported) && probeDirectory(change.FullPath);
                if (probedDir || (isKnown && !isSupported))
                {
                    treeReload = true;
                    string? confirmedDir = (!isKnown && probedDir) || removedDir is not null
                        ? change.FullPath
                        : null;
                    return new BrowserDirectoryChangeClassification(
                        true,
                        listReload,
                        true,
                        firstPath,
                        secondPath,
                        confirmedDir,
                        removedDir);
                }

                if (isKnown)
                {
                    treeReload = true;
                    if (removedDir is null)
                        removedDir = change.FullPath;
                    else if (!ImageSessionService.SamePath(removedDir, change.FullPath))
                        secondaryRemovedDir = change.FullPath;
                }

                if (isSupported)
                {
                    listReload = true;
                    if (firstPath is null)
                        firstPath = change.FullPath;
                    else
                        secondPath = change.FullPath;
                }
            }

            return new BrowserDirectoryChangeClassification(
                listReload || treeReload,
                listReload,
                treeReload,
                firstPath,
                secondPath,
                RemovedDirectoryPath: removedDir,
                SecondaryRemovedDirectoryPath: secondaryRemovedDir);
        }

        if (change.Kind == WatcherChangeTypes.Deleted)
        {
            if (string.IsNullOrWhiteSpace(change.FullPath))
                return BrowserDirectoryChangeClassification.Ignored;

            if (isKnownDirectory(change.FullPath))
                return new BrowserDirectoryChangeClassification(true, false, true, null, null, RemovedDirectoryPath: change.FullPath);

            if (ImageSessionService.IsSupportedExtension(change.FullPath))
                return new BrowserDirectoryChangeClassification(true, true, false, change.FullPath, null);

            return BrowserDirectoryChangeClassification.Ignored;
        }

        if (change.Kind is WatcherChangeTypes.Created or WatcherChangeTypes.Changed)
        {
            if (string.IsNullOrWhiteSpace(change.FullPath))
                return BrowserDirectoryChangeClassification.Ignored;

            bool isKnown = isKnownDirectory(change.FullPath);
            bool isSupported = ImageSessionService.IsSupportedExtension(change.FullPath);
            bool probedDir = (!isKnown || isSupported) && probeDirectory(change.FullPath);
            if (probedDir || (isKnown && !isSupported))
                return new BrowserDirectoryChangeClassification(true, false, true, null, null, !isKnown && probedDir ? change.FullPath : null);

            if (isSupported)
                return new BrowserDirectoryChangeClassification(true, true, isKnown, change.FullPath, null, RemovedDirectoryPath: isKnown ? change.FullPath : null);

            return BrowserDirectoryChangeClassification.Ignored;
        }

        // 兜底：未知复合标志（如 All）升级为列表+树刷新。
        return new BrowserDirectoryChangeClassification(true, true, true, null, null);
    }

    internal static bool ProbeIsDirectory(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.Directory) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal bool Enqueue(BrowserDirectoryChangeClassification classification, long requiredEpoch)
    {
        if (!classification.IsRelevant)
            return false;

        ITimer? oldTimer = null;
        bool flushImmediately = false;
        lock (_gate)
        {
            if (_disposed)
                return false;

            long now = _timeProvider.GetTimestamp();
            if (!_hasPending)
            {
                _hasPending = true;
                _batchStartedTimestamp = now;
            }

            if (requiredEpoch > _maxEpoch)
                _maxEpoch = requiredEpoch;

            _needListReload |= classification.NeedListReload;
            _needTreeReload |= classification.NeedTreeReload;

            if (classification.FirstInvalidatedPath is { } p1)
                AddPathLocked(p1);
            if (classification.SecondInvalidatedPath is { } p2)
                AddPathLocked(p2);

            TimeSpan maxRemaining = _maxBatchDelay - _timeProvider.GetElapsedTime(_batchStartedTimestamp, now);
            oldTimer = _timer;
            _timer = null;
            long generation = ++_timerGeneration;

            if (maxRemaining <= TimeSpan.Zero)
            {
                flushImmediately = true;
            }
            else
            {
                TimeSpan due = maxRemaining < _debounceDelay ? maxRemaining : _debounceDelay;
                _timer = _timeProvider.CreateTimer(OnTimerTick, generation, due, Timeout.InfiniteTimeSpan);
            }
        }

        oldTimer?.Dispose();
        if (flushImmediately)
            Flush();

        return true;
    }

    internal void MarkOverflow(long requiredEpoch, bool needTreeReload = true)
    {
        ITimer? oldTimer;
        lock (_gate)
        {
            if (_disposed)
                return;

            long now = _timeProvider.GetTimestamp();
            if (!_hasPending)
            {
                _hasPending = true;
                _batchStartedTimestamp = now;
            }

            if (requiredEpoch > _maxEpoch)
                _maxEpoch = requiredEpoch;

            _overflowed = true;
            _needListReload = true;
            _needTreeReload |= needTreeReload;
            _pendingPaths.Clear();

            TimeSpan maxRemaining = _maxBatchDelay - _timeProvider.GetElapsedTime(_batchStartedTimestamp, now);
            oldTimer = _timer;
            _timer = null;
            long generation = ++_timerGeneration;
            TimeSpan due = maxRemaining <= TimeSpan.Zero
                ? TimeSpan.Zero
                : (maxRemaining < _debounceDelay ? maxRemaining : _debounceDelay);
            _timer = _timeProvider.CreateTimer(OnTimerTick, generation, due, Timeout.InfiniteTimeSpan);
        }

        oldTimer?.Dispose();
    }

    internal void Cancel()
    {
        ITimer? oldTimer;
        lock (_gate)
        {
            oldTimer = _timer;
            _timer = null;
            ++_timerGeneration;
            ResetBatchLocked();
        }

        oldTimer?.Dispose();
    }

    /// <summary>
    /// 非阻塞停止合批器并丢弃尚未派发的批次：
    /// 返回后不再发起新的 <c>onFlush</c> 调用；若某次 <see cref="Flush"/> 在锁内已取出批次并释放锁，
    /// 允许该在途回调完成执行以避免与回调内调用方产生死锁。
    /// </summary>
    public void Dispose()
    {
        ITimer? oldTimer;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            oldTimer = _timer;
            _timer = null;
            ++_timerGeneration;
            ResetBatchLocked();
        }

        oldTimer?.Dispose();
    }

    private void OnTimerTick(object? state)
    {
        long generation = state is long g ? g : -1;
        Flush(expectedGeneration: generation);
    }

    /// <summary>
    /// 在锁内取出批次并重置状态后于锁外派发 <c>onFlush</c>：
    /// 与 <see cref="Dispose"/> 并发时，未取批次者直接放弃，已取批次者允许完成该次在途回调。
    /// </summary>
    private void Flush(long? expectedGeneration = null)
    {
        BrowserDirectoryBatch? batch;
        ITimer? oldTimer = null;
        lock (_gate)
        {
            if (_disposed || !_hasPending)
                return;

            if (expectedGeneration is { } gen && gen != _timerGeneration)
                return;

            oldTimer = _timer;
            _timer = null;
            ++_timerGeneration;

            string[] paths = _overflowed || _pendingPaths.Count == 0 ? [] : _pendingPaths.ToArray();
            batch = new BrowserDirectoryBatch(
                _watchId,
                _maxEpoch,
                _needListReload,
                _needTreeReload,
                _overflowed,
                paths);
            ResetBatchLocked();
        }

        oldTimer?.Dispose();
        _onFlush(batch);
    }

    private void AddPathLocked(string path)
    {
        if (_overflowed)
            return;

        if (!_pendingPaths.Contains(path) && _pendingPaths.Count >= _maxPendingPaths)
        {
            _overflowed = true;
            _needListReload = true;
            _pendingPaths.Clear();
            return;
        }

        _pendingPaths.Add(path);
    }

    private void ResetBatchLocked()
    {
        _hasPending = false;
        _needListReload = false;
        _needTreeReload = false;
        _overflowed = false;
        _maxEpoch = 0;
        _batchStartedTimestamp = 0;
        _pendingPaths.Clear();
    }
}
