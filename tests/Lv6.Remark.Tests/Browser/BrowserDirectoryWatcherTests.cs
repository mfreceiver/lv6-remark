using System.Reflection;
using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>Verifies filtering, directory precedence, rename dual-path handling, debounce, max-batch cap, overflow, and cancellation.</summary>
public sealed class BrowserDirectoryWatcherTests
{
    [Fact]
    public void ChangeAlreadyQueuedByFileSystemWatcherIsIgnoredAfterDisposal()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var changes = new List<BrowserDirectoryChange>();
            var errors = new List<Exception>();
            using var subscription = FileSystemBrowserDirectoryWatcher.Instance.Watch(
                directory.FullName, changes.Add, errors.Add);
            // 模拟系统已经取出回调、尚未调用的窗口。真实文件事件无法保证在退订后才到达。
            var callback = subscription.GetType().GetMethod("OnChanged", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<FileSystemEventHandler>(subscription);
            var change = new FileSystemEventArgs(WatcherChangeTypes.Changed, directory.FullName, "a.png");
            callback(subscription, change);
            Assert.Equal(new BrowserDirectoryChange(change.ChangeType, change.FullPath, null), Assert.Single(changes));

            subscription.Dispose();
            callback(subscription, change);
            Assert.Single(changes);
            Assert.Empty(errors);
        }
        finally
        {
            directory.Delete();
        }
    }

    [Theory]
    [InlineData("/dir/a.png", true)]
    [InlineData("/dir/a.jpg", true)]
    [InlineData("/dir/a.jpeg", true)]
    [InlineData("/dir/a.tif", true)]
    [InlineData("/dir/a.tiff", true)]
    [InlineData("/dir/a.ftif", true)]
    [InlineData("/dir/a.bmp", true)]
    [InlineData("/dir/a.mtif", false)]
    [InlineData("/dir/a.tmp", false)]
    [InlineData("/dir/a.part", false)]
    [InlineData("/dir/notes.txt", false)]
    public void ClassifyCreatedAndChangedFiltersBySupportedExtension(string path, bool expectedRelevant)
    {
        var created = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, path, null),
            _ => false,
            _ => false);
        Assert.Equal(expectedRelevant, created.IsRelevant);
        Assert.Equal(expectedRelevant, created.NeedListReload);
        Assert.False(created.NeedTreeReload);
        Assert.Equal(expectedRelevant ? path : null, created.FirstInvalidatedPath);

        var changed = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Changed, path, null),
            _ => false,
            _ => false);
        Assert.Equal(expectedRelevant, changed.IsRelevant);
        Assert.Equal(expectedRelevant, changed.NeedListReload);
    }

    [Theory]
    [InlineData("/dir/sub.png")]
    [InlineData("/dir/sub.tmp")]
    [InlineData("/dir/sub.mtif")]
    [InlineData("/dir/photos")]
    public void ClassifyPrefersDirectoryOverExtension(string path)
    {
        var created = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, path, null),
            _ => false,
            p => p == path);
        Assert.True(created.IsRelevant);
        Assert.True(created.NeedTreeReload);
        Assert.False(created.NeedListReload);
        Assert.Null(created.FirstInvalidatedPath);

        var deleted = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Deleted, path, null),
            p => p == path,
            _ => throw new InvalidOperationException("Deleted path should use known directories."));
        Assert.True(deleted.IsRelevant);
        Assert.True(deleted.NeedTreeReload);
        Assert.False(deleted.NeedListReload);
    }

    [Fact]
    public void ClassifyRenamedEvaluatesBothOldAndNewPaths()
    {
        // .tmp -> .png
        var tmpToPng = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/a.png", "/dir/a.tmp"),
            _ => false,
            _ => false);
        Assert.True(tmpToPng.IsRelevant);
        Assert.True(tmpToPng.NeedListReload);
        Assert.False(tmpToPng.NeedTreeReload);
        Assert.Equal("/dir/a.png", tmpToPng.FirstInvalidatedPath);
        Assert.Null(tmpToPng.SecondInvalidatedPath);

        // .png -> .tmp
        var pngToTmp = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/a.tmp", "/dir/a.png"),
            _ => false,
            _ => false);
        Assert.True(pngToTmp.IsRelevant);
        Assert.True(pngToTmp.NeedListReload);
        Assert.False(pngToTmp.NeedTreeReload);
        Assert.Equal("/dir/a.png", pngToTmp.FirstInvalidatedPath);
        Assert.Null(pngToTmp.SecondInvalidatedPath);

        // .png -> .jpg
        var pngToJpg = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/b.jpg", "/dir/a.png"),
            _ => false,
            _ => false);
        Assert.True(pngToJpg.IsRelevant);
        Assert.True(pngToJpg.NeedListReload);
        Assert.Equal("/dir/a.png", pngToJpg.FirstInvalidatedPath);
        Assert.Equal("/dir/b.jpg", pngToJpg.SecondInvalidatedPath);

        // .tmp -> .mtif (both ignored)
        var ignored = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/a.mtif", "/dir/a.tmp"),
            _ => false,
            _ => false);
        Assert.False(ignored.IsRelevant);

        // Known dir renamed to dir with image extension
        var dirRename = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/sub2.png", "/dir/sub1"),
            p => p == "/dir/sub1",
            p => p == "/dir/sub2.png");
        Assert.True(dirRename.IsRelevant);
        Assert.True(dirRename.NeedTreeReload);
        Assert.False(dirRename.NeedListReload);
    }

    [Fact]
    public void OverflowReplacesPendingTimerAndDiscardsLaterPathsUntilFlush()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(7, clock, batches.Add);
        var change = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/1.png", null),
            _ => false, _ => false);
        batcher.Enqueue(change, 10);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        batcher.MarkOverflow(11);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Empty(batches);
        batcher.Enqueue(change, 12);
        clock.Advance(TimeSpan.FromMilliseconds(400));

        var batch = Assert.Single(batches);
        Assert.True(batch.Overflowed);
        Assert.True(batch.NeedTreeReload);
        Assert.True(batch.NeedListReload);
        Assert.Equal(12, batch.RequiredEpoch);
        Assert.Empty(batch.InvalidatedPaths);
    }

    [Fact]
    public void BatcherDebouncesTrailingEdgeAt400Milliseconds()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(7, clock, batches.Add);

        batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/1.png", null),
            _ => false, _ => false), 10);

        clock.Advance(TimeSpan.FromMilliseconds(350));
        Assert.Empty(batches);

        batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/2.png", null),
            _ => false, _ => false), 12);

        clock.Advance(TimeSpan.FromMilliseconds(399));
        Assert.Empty(batches);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var batch = Assert.Single(batches);
        Assert.Equal(7, batch.WatchId);
        Assert.Equal(12, batch.RequiredEpoch);
        Assert.True(batch.NeedListReload);
        Assert.False(batch.NeedTreeReload);
        Assert.False(batch.Overflowed);
        Assert.Equal(2, batch.InvalidatedPaths.Count);
        Assert.Contains("/dir/1.png", batch.InvalidatedPaths);
        Assert.Contains("/dir/2.png", batch.InvalidatedPaths);
    }

    [Fact]
    public void BatcherFlushesNoLaterThanTwoSecondsUnderContinuousEvents()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(3, clock, batches.Add);

        for (int i = 0; i < 8; i++)
        {
            batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
                new BrowserDirectoryChange(WatcherChangeTypes.Changed, $"/dir/{i}.png", null),
                _ => false, _ => false), 100 + i);
            clock.Advance(TimeSpan.FromMilliseconds(250));
            if (i < 7)
                Assert.Empty(batches);
        }

        // At t = 2000 ms (8 * 250 ms), max batch window expired and flushed even though events kept arriving every 250 ms.
        var batch = Assert.Single(batches);
        Assert.Equal(107, batch.RequiredEpoch);
        Assert.Equal(8, batch.InvalidatedPaths.Count);
    }

    [Fact]
    public void BatcherUpgradesToOverflowAbove512DistinctPaths()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(1, clock, batches.Add);

        for (int i = 0; i < BrowserDirectoryChangeBatcher.DefaultMaxPendingPaths; i++)
        {
            batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
                new BrowserDirectoryChange(WatcherChangeTypes.Created, $"/dir/img-{i}.png", null),
                _ => false, _ => false), i + 1);
        }

        // Duplicate of an existing path at exact capacity does not overflow.
        batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Changed, "/dir/img-0.png", null),
            _ => false, _ => false), 600);

        clock.Advance(TimeSpan.FromMilliseconds(400));
        var exactBatch = Assert.Single(batches);
        Assert.False(exactBatch.Overflowed);
        Assert.Equal(BrowserDirectoryChangeBatcher.DefaultMaxPendingPaths, exactBatch.InvalidatedPaths.Count);
        batches.Clear();

        for (int i = 0; i <= BrowserDirectoryChangeBatcher.DefaultMaxPendingPaths; i++)
        {
            batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
                new BrowserDirectoryChange(WatcherChangeTypes.Created, $"/dir/over-{i}.png", null),
                _ => false, _ => false), 1000 + i);
        }

        clock.Advance(TimeSpan.FromMilliseconds(400));
        var overflowBatch = Assert.Single(batches);
        Assert.True(overflowBatch.Overflowed);
        Assert.True(overflowBatch.NeedListReload);
        Assert.Empty(overflowBatch.InvalidatedPaths);
    }

    [Fact]
    public void BatcherCancelAndDisposePreventLateCallback()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(9, clock, batches.Add);

        batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/a.png", null),
            _ => false, _ => false), 1);
        batcher.Cancel();
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Empty(batches);

        batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/b.png", null),
            _ => false, _ => false), 2);
        batcher.Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Empty(batches);
    }

    [Fact]
    public void ClassifyConfirmedDirectoryPathReturnedOnlyWhenProbed()
    {
        var probedCreated = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/new-sub", null),
            _ => false,
            p => p == "/dir/new-sub");
        Assert.Equal("/dir/new-sub", probedCreated.ConfirmedDirectoryPath);

        var knownCreated = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/known-sub", null),
            p => p == "/dir/known-sub",
            _ => throw new InvalidOperationException("Already known dir should not be probed."));
        Assert.Null(knownCreated.ConfirmedDirectoryPath);

        var probedRename = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/new-dir.png", "/dir/old-dir"),
            p => p == "/dir/old-dir",
            p => p == "/dir/new-dir.png");
        Assert.Equal("/dir/new-dir.png", probedRename.ConfirmedDirectoryPath);

        var fileCreated = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/file.png", null),
            _ => false,
            _ => false);
        Assert.Null(fileCreated.ConfirmedDirectoryPath);
    }

    [Fact]
    public void ClassifyDeletedAndRenamedReturnRemovedDirectoryPath()
    {
        var deleted = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Deleted, "/dir/item.png", null),
            p => p == "/dir/item.png",
            _ => throw new InvalidOperationException("Deleted path should not be probed."));
        Assert.True(deleted.IsRelevant);
        Assert.True(deleted.NeedTreeReload);
        Assert.False(deleted.NeedListReload);
        Assert.Equal("/dir/item.png", deleted.RemovedDirectoryPath);

        var renamed = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, "/dir/new.png", "/dir/item.png"),
            p => p == "/dir/item.png",
            _ => false);
        Assert.True(renamed.IsRelevant);
        Assert.True(renamed.NeedTreeReload);
        Assert.True(renamed.NeedListReload);
        Assert.Equal("/dir/item.png", renamed.RemovedDirectoryPath);
        Assert.Equal("/dir/new.png", renamed.FirstInvalidatedPath);
    }

    [Fact]
    public void ClassifyKnownDirectoryWithImageExtensionProbesWhenReplacedByFile()
    {
        var replaced = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/item.png", null),
            p => p == "/dir/item.png",
            _ => false);
        Assert.True(replaced.IsRelevant);
        Assert.True(replaced.NeedListReload);
        Assert.True(replaced.NeedTreeReload);
        Assert.Equal("/dir/item.png", replaced.FirstInvalidatedPath);
        Assert.Equal("/dir/item.png", replaced.RemovedDirectoryPath);
        Assert.Null(replaced.ConfirmedDirectoryPath);

        var stillDir = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Changed, "/dir/item.png", null),
            p => p == "/dir/item.png",
            p => p == "/dir/item.png");
        Assert.True(stillDir.IsRelevant);
        Assert.False(stillDir.NeedListReload);
        Assert.True(stillDir.NeedTreeReload);
        Assert.Null(stillDir.RemovedDirectoryPath);
    }

    [Fact]
    public void BatcherMaxDelayUsesMonotonicTimeDespiteWallClockRollback()
    {
        var clock = new ManualTimeProvider();
        var batches = new List<BrowserDirectoryBatch>();
        using var batcher = new BrowserDirectoryChangeBatcher(5, clock, batches.Add);

        for (int i = 0; i < 8; i++)
        {
            batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
                new BrowserDirectoryChange(WatcherChangeTypes.Changed, $"/dir/roll-{i}.png", null),
                _ => false, _ => false), 200 + i);
            if (i == 3)
            {
                // Roll wall clock backward by 10 minutes; monotonic timestamp still moves forward.
                clock.JumpUtcNow(TimeSpan.FromMinutes(-10));
            }
            clock.Advance(TimeSpan.FromMilliseconds(250));
            if (i < 7)
                Assert.Empty(batches);
        }

        var batch = Assert.Single(batches);
        Assert.Equal(207, batch.RequiredEpoch);
        Assert.Equal(8, batch.InvalidatedPaths.Count);
    }

    [Fact]
    public async Task BatcherDisposeAllowsInFlightFlushToFinishWithoutDeadlockAndBlocksSubsequentWork()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callbackCount = 0;
        var batcher = new BrowserDirectoryChangeBatcher(11, clock, _ =>
        {
            Interlocked.Increment(ref callbackCount);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        });

        Assert.True(batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/a.png", null),
            _ => false, _ => false), 1));

        Task advanceTask = Task.Run(() => clock.Advance(TimeSpan.FromMilliseconds(400)), ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Dispose must return without waiting for the in-flight callback to exit.
        batcher.Dispose();
        Assert.False(batcher.Enqueue(BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Created, "/dir/b.png", null),
            _ => false, _ => false), 2));

        release.SetResult();
        await advanceTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(1, Volatile.Read(ref callbackCount));
    }

    [Fact]
    public void ClassifyRenamedTwoKnownDirectoriesWhereTargetBecameFileRemovesBoth()
    {
        const string oldDir = "/dir/oldDir";
        const string targetFile = "/dir/item.png";
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { oldDir, targetFile };

        var result = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, targetFile, oldDir),
            known.Contains,
            _ => false);

        Assert.True(result.IsRelevant);
        Assert.True(result.NeedTreeReload);
        Assert.True(result.NeedListReload);
        Assert.Equal(oldDir, result.RemovedDirectoryPath);
        Assert.Equal(targetFile, result.SecondaryRemovedDirectoryPath);
        Assert.Equal(targetFile, result.FirstInvalidatedPath);
    }

    [Fact]
    public void ClassifyCaseOnlyDirectoryRenameReRegistersNewName()
    {
        const string oldDir = "/dir/foo";
        const string newDir = "/dir/Foo";
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { oldDir };

        var result = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Renamed, newDir, oldDir),
            known.Contains,
            _ => false);

        Assert.True(result.IsRelevant);
        Assert.True(result.NeedTreeReload);
        Assert.False(result.NeedListReload);
        Assert.Equal(oldDir, result.RemovedDirectoryPath);
        Assert.Equal(newDir, result.ConfirmedDirectoryPath);
        Assert.Null(result.SecondaryRemovedDirectoryPath);
    }

    [Fact]
    public void ClassifyProbeFindsRealSubdirectoryWithImageExtension()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lv6-watch-dir-{Guid.NewGuid():N}");
        string sub = Path.Combine(root, "album.png");
        Directory.CreateDirectory(sub);
        try
        {
            var result = BrowserDirectoryChangeBatcher.Classify(
                new BrowserDirectoryChange(WatcherChangeTypes.Created, sub, null),
                _ => false,
                BrowserDirectoryChangeBatcher.ProbeIsDirectory);
            Assert.True(result.IsRelevant);
            Assert.True(result.NeedTreeReload);
            Assert.False(result.NeedListReload);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("/dir/a.png")]
    [InlineData("/dir/A.JPG")]
    [InlineData("/dir/a.tiff")]
    [InlineData("/dir/a.ftif")]
    [InlineData("/dir/album.bmp")]
    public void ClassifyDeletedSupportedFileReloadsOnlyTheListWithoutProbing(string path)
    {
        // 删除后路径已不存在，不能再探测属性：只按扩展名判定，且不进入树重载。
        var deleted = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Deleted, path, null),
            _ => false,
            _ => throw new InvalidOperationException("Deleted path should not be probed."));
        Assert.True(deleted.IsRelevant);
        Assert.True(deleted.NeedListReload);
        Assert.False(deleted.NeedTreeReload);
        Assert.Equal(path, deleted.FirstInvalidatedPath);
        Assert.Null(deleted.SecondInvalidatedPath);
        Assert.Null(deleted.ConfirmedDirectoryPath);
        Assert.Null(deleted.RemovedDirectoryPath);
        Assert.Null(deleted.SecondaryRemovedDirectoryPath);
    }

    [Theory]
    [InlineData("/dir/a.mtif")]
    [InlineData("/dir/a.tmp")]
    [InlineData("/dir/a.part")]
    [InlineData("/dir/notes.txt")]
    [InlineData("   ")]
    [InlineData("")]
    public void ClassifyDeletedUnsupportedOrBlankPathIsIgnoredWithoutProbing(string path)
    {
        var deleted = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.Deleted, path, null),
            _ => false,
            _ => throw new InvalidOperationException("Deleted path should not be probed."));
        Assert.Equal(BrowserDirectoryChangeClassification.Ignored, deleted);
        Assert.False(deleted.IsRelevant);
        Assert.False(deleted.NeedListReload);
        Assert.False(deleted.NeedTreeReload);
        Assert.Null(deleted.FirstInvalidatedPath);
        Assert.Null(deleted.SecondInvalidatedPath);
        Assert.Null(deleted.RemovedDirectoryPath);
    }

    [Fact]
    public void ClassifyUnknownCompositeChangeEscalatesToListAndTreeReload()
    {
        var all = BrowserDirectoryChangeBatcher.Classify(
            new BrowserDirectoryChange(WatcherChangeTypes.All, "/dir/a.png", null),
            _ => false,
            _ => false);
        Assert.True(all.IsRelevant);
        Assert.True(all.NeedListReload);
        Assert.True(all.NeedTreeReload);
        Assert.Null(all.FirstInvalidatedPath);
        Assert.Null(all.SecondInvalidatedPath);
        Assert.Null(all.RemovedDirectoryPath);
    }

    internal sealed class ManualTimeProvider : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        private long _monotonicTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate) return _monotonicTicks;
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _now;
        }

        public void JumpUtcNow(TimeSpan delta)
        {
            lock (_gate) _now += delta;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            lock (_gate) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Delta must be non-negative.");
            long targetTicks;
            lock (_gate) targetTicks = _monotonicTicks + delta.Ticks;

            while (true)
            {
                ManualTimer? next = null;
                long fireTicks = long.MaxValue;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.Disposed && timer.DueAtTicks is { } due && due <= targetTicks && due < fireTicks)
                        {
                            fireTicks = due;
                            next = timer;
                        }
                    }

                    if (next is null)
                    {
                        long remaining = targetTicks - _monotonicTicks;
                        _monotonicTicks = targetTicks;
                        _now += TimeSpan.FromTicks(remaining);
                        return;
                    }

                    long step = fireTicks - _monotonicTicks;
                    _monotonicTicks = fireTicks;
                    _now += TimeSpan.FromTicks(step);
                    next.ConsumeFiredLocked(fireTicks);
                }

                next.Callback(next.State);
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate) _timers.Remove(timer);
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            public TimerCallback Callback { get; }
            public object? State { get; }
            private TimeSpan _period;
            public long? DueAtTicks { get; private set; }
            public bool Disposed { get; private set; }

            public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                Callback = callback;
                State = state;
                _period = period;
                DueAtTicks = dueTime == Timeout.InfiniteTimeSpan ? null : owner._monotonicTicks + dueTime.Ticks;
            }

            public void ConsumeFiredLocked(long firedTicks)
            {
                DueAtTicks = _period == Timeout.InfiniteTimeSpan ? null : firedTicks + _period.Ticks;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._gate)
                {
                    if (Disposed) return false;
                    _period = period;
                    DueAtTicks = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._monotonicTicks + dueTime.Ticks;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    Disposed = true;
                    DueAtTicks = null;
                }
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
