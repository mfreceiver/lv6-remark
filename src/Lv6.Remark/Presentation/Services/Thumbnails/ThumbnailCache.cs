using System.Diagnostics.CodeAnalysis;
using Avalonia.Media.Imaging;

namespace Lv6.Remark.Presentation.Services.Thumbnails;

/// <summary>以完整路径、文件版本和目标边长标识一张缓存图片。</summary>
public readonly record struct ThumbnailKey(string FullPath, DateTime LastWriteTimeUtc, long Length, int TargetEdge)
{
    internal static ThumbnailKey FromFile(string path, int targetEdge)
    {
        string fullPath = Path.GetFullPath(path);
        var stamp = SessionFileStamp.Read(fullPath);
        return new ThumbnailKey(fullPath, stamp.LastWriteTimeUtc, stamp.Length, targetEdge);
    }

    internal bool IsCurrent() => Equals(FromFile(FullPath, TargetEdge));
}

/// <summary>借用只读位图。控件应先清空图源，再释放借用。</summary>
public sealed class BitmapLease : IDisposable
{
    private BitmapEntry? _entry;

    internal BitmapLease(BitmapEntry entry, bool isNewlyDecoded = false)
    {
        _entry = entry;
        IsNewlyDecoded = isNewlyDecoded;
        entry.AcquireLease();
    }

    public Bitmap Bitmap => Entry.Image.Bitmap;
    public int Width => Entry.Image.Width;
    public int Height => Entry.Image.Height;
    public bool IsFtifProject => Entry.Image.IsFtifProject;

    /// <summary>位图已是原尺寸（长边不小于原图长边）：显示方无需再按更高档位重新解码。</summary>
    public bool IsFullResolution =>
        Math.Max(Bitmap.PixelSize.Width, Bitmap.PixelSize.Height) >= Math.Max(Width, Height);
    public int? AnnotationCount => Entry.Image.AnnotationCount;
    internal string? Notice => Entry.Image.Notice;
    internal bool IsNewlyDecoded { get; }

    internal BitmapLease Share() => new(Entry);

    private BitmapEntry Entry => _entry ?? throw new ObjectDisposedException(nameof(BitmapLease));

    public void Dispose() => Interlocked.Exchange(ref _entry, null)?.ReleaseLease();
}

internal sealed record DecodedBitmap(Bitmap Bitmap, long Bytes, int Width, int Height, int? AnnotationCount, string? Notice = null, bool IsFtifProject = false);

internal sealed class LeaseCounter
{
    private int _count;

    public int Count => Volatile.Read(ref _count);
    public void Increment() => Interlocked.Increment(ref _count);
    public void Decrement() => Interlocked.Decrement(ref _count);
}

internal sealed class BitmapEntry(DecodedBitmap image, LeaseCounter? leases = null)
{
    private int _references = 1;

    public DecodedBitmap Image { get; } = image;

    /// <summary>是否还有引用（缓存的那一份或任一借用方）。</summary>
    public bool IsAlive => Volatile.Read(ref _references) > 0;

    /// <summary>除缓存自己那一份引用外是否还有借用方在用。</summary>
    public bool HasLeases => Volatile.Read(ref _references) > 1;

    public void AddReference() => Interlocked.Increment(ref _references);

    public void AcquireLease()
    {
        AddReference();
        leases?.Increment();
    }

    public void ReleaseLease()
    {
        leases?.Decrement();
        Release();
    }

    /// <summary>给条目再加一份引用；最后一个引用已被释放（位图已销毁）时返回 false。</summary>
    public bool TryAddReference()
    {
        while (true)
        {
            int current = Volatile.Read(ref _references);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            Image.Bitmap.Dispose();
        }
    }
}

/// <summary>支持合并请求并按路径失效的缩略图缓存。</summary>
public interface IThumbnailCache
{
    ValueTask<BitmapLease> GetAsync(ThumbnailKey key, long generation, CancellationToken ct);
    void Invalidate(string fullPath);
}

internal sealed class ThumbnailCache(
    Func<ThumbnailKey, CancellationToken, Task<DecodedBitmap>> decode,
    long byteBudget = 64L << 20,
    int entryLimit = int.MaxValue) : IThumbnailCache, IDisposable
{
    private sealed class Pending
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task<Exception?> Work { get; set; } = null!;
        public BitmapEntry? Entry { get; set; }
        public int Subscribers { get; set; }
        public bool Finished { get; set; }
        private Task? _cancel;

        public void Cancel() => _cancel ??= Cancellation.CancelAsync();

        public void Dispose()
        {
            if (_cancel is { IsCompleted: false } cancelling)
            {
                _ = cancelling.ContinueWith(_ => Cancellation.Dispose(), TaskScheduler.Default);
            }
            else
            {
                Cancellation.Dispose();
            }
        }
    }

    private sealed class KeyComparer : IEqualityComparer<ThumbnailKey>
    {
        public bool Equals(ThumbnailKey a, ThumbnailKey b) =>
            ImageSessionService.PathComparer.Equals(a.FullPath, b.FullPath) &&
            a.LastWriteTimeUtc == b.LastWriteTimeUtc && a.Length == b.Length && a.TargetEdge == b.TargetEdge;

        public int GetHashCode(ThumbnailKey key) => HashCode.Combine(
            ImageSessionService.PathComparer.GetHashCode(key.FullPath),
            key.LastWriteTimeUtc, key.Length, key.TargetEdge);
    }

    private readonly object _sync = new();
    private readonly LinkedList<(ThumbnailKey Key, BitmapEntry Entry)> _lru = new();
    private readonly Dictionary<ThumbnailKey, LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)>> _entries = new(new KeyComparer());
    private readonly Dictionary<ThumbnailKey, Pending> _pending = new(new KeyComparer());
    // 被逐出时仍有借用方的条目：只记弱引用，存活与否由条目自己的引用计数决定。
    private readonly Dictionary<ThumbnailKey, WeakReference<BitmapEntry>> _evicted = new(new KeyComparer());
    private readonly LeaseCounter _leases = new();
    private long _bytes;
    private long _generation;
    private bool _disposed;

    /// <summary>被逐出仍在借用的条目最多记住这么多把钥匙；超出后先清掉已释放的，仍超出则全部忘记（之后按未命中重新解码）。</summary>
    internal const int EvictedRetainLimit = 16;

    internal long Bytes { get { lock (_sync) { return _bytes; } } }
    internal long CachedBytes => Bytes;
    internal int EntryCount { get { lock (_sync) { return _entries.Count; } } }
    internal int ActiveLeaseCount => _leases.Count;

    public void SetGeneration(long generation)
    {
        lock (_sync)
        {
            if (_generation == generation || _disposed)
            {
                return;
            }

            _generation = generation;
            CancelPending();
        }
    }

    internal void Clear()
    {
        List<BitmapEntry>? detached;
        lock (_sync)
        {
            detached = ClearEntries();
        }

        ReleaseAll(detached);
    }

    private List<BitmapEntry>? ClearEntries()
    {
        CancelPending();
        var detached = DetachAll();

        // 整体清空是有意丢弃：被逐出仍在借用的条目也不再收编。
        _evicted.Clear();
        return detached;
    }

    private List<BitmapEntry>? DetachAll()
    {
        if (_lru.Last is null)
        {
            return null;
        }

        var detached = new List<BitmapEntry>(_entries.Count);
        while (_lru.Last is { } node)
        {
            detached.Add(Detach(node));
        }

        return detached;
    }

    private static void ReleaseAll(List<BitmapEntry>? detached)
    {
        if (detached is null || detached.Count == 0)
        {
            return;
        }

        List<Exception>? errors = null;
        foreach (var entry in detached)
        {
            try
            {
                entry.Release();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors is null)
        {
            return;
        }

        if (errors.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(errors[0]);
        }

        throw new AggregateException(errors);
    }

    private void CancelPending()
    {
        foreach (var pending in _pending.Values)
            pending.Cancel();
        _pending.Clear();
    }

    public async ValueTask<BitmapLease> GetAsync(ThumbnailKey key, long generation, CancellationToken ct)
    {
        key = key with { FullPath = Path.GetFullPath(key.FullPath) };
        ct.ThrowIfCancellationRequested();
        Pending pending = null!;
        BitmapLease? readmitted = null;
        List<BitmapEntry>? readmitDetached = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (generation != _generation)
            {
                throw new OperationCanceledException();
            }

            if (_entries.TryGetValue(key, out var cached))
            {
                _lru.Remove(cached);
                _lru.AddFirst(cached);
                return new BitmapLease(cached.Value.Entry);
            }

            if (_pending.TryGetValue(key, out var existingPending))
            {
                pending = existingPending;
                pending.Subscribers++;
            }
            else if (TryReadmit(key, out readmitted, out readmitDetached))
            {
                // 被驱逐条目的实际释放推迟到退出 _sync 后执行，避免锁内调用 Bitmap.Dispose()。
            }
            else
            {
                pending = new Pending();
                _pending.Add(key, pending);
                pending.Work = Task.Run(() => DecodeAsync(key, pending));
                pending.Subscribers++;
            }
        }

        if (readmitted is not null)
        {
            try
            {
                ReleaseAll(readmitDetached);
                return readmitted;
            }
            catch
            {
                readmitted.Dispose();
                throw;
            }
        }

        try
        {
            var failure = await pending.Work.WaitAsync(ct).ConfigureAwait(false);
            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }

            lock (_sync)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed || generation != _generation || pending.Cancellation.IsCancellationRequested)
                {
                    throw new OperationCanceledException();
                }
                return new BitmapLease(pending.Entry!, isNewlyDecoded: true);
            }
        }
        finally
        {
            BitmapEntry? entryToRelease;
            bool disposePending;
            lock (_sync)
            {
                pending.Subscribers--;
                entryToRelease = FinishSubscription(key, pending, out disposePending);
            }

            ReleaseFinishedSubscription(entryToRelease, pending, disposePending);
        }
    }

    private async Task<Exception?> DecodeAsync(ThumbnailKey key, Pending pending)
    {
        try
        {
            pending.Cancellation.Token.ThrowIfCancellationRequested();
            var decoded = await decode(key, pending.Cancellation.Token).ConfigureAwait(false);
            var entry = new BitmapEntry(decoded, _leases);
            List<BitmapEntry>? detached;
            lock (_sync)
            {
                pending.Entry = entry;
                if (_disposed || pending.Cancellation.IsCancellationRequested || !IsCurrentRequest(key, pending))
                {
                    return new OperationCanceledException();
                }

                detached = Admit(key, entry);
            }

            ReleaseAll(detached);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
        finally
        {
            BitmapEntry? entryToRelease;
            bool disposePending;
            lock (_sync)
            {
                pending.Finished = true;
                entryToRelease = FinishSubscription(key, pending, out disposePending);
            }

            ReleaseFinishedSubscription(entryToRelease, pending, disposePending);
        }
    }

    /// <summary>
    /// 被逐出时仍在借用的条目还活在内存里：把它重新放回缓存并出借，免得同一路径再解码出第二份
    /// （两份大图同时留在内存里）。最后一个借用方已释放的条目不再收编，照常重新解码。
    /// </summary>
    private bool TryReadmit(
        ThumbnailKey key,
        [NotNullWhen(true)] out BitmapLease? lease,
        out List<BitmapEntry>? detached)
    {
        lease = null;
        detached = null;
        if (!_evicted.TryGetValue(key, out var remembered))
        {
            return false;
        }

        _evicted.Remove(key);
        if (!remembered.TryGetTarget(out var entry) || !entry.TryAddReference())
        {
            return false;
        }

        // 探活时拿到的那一份引用先顶住条目，等入账完成且借用方拿稳后再退还；实际位图释放由调用方在锁外执行。
        try
        {
            detached = Admit(key, entry);
            lease = new BitmapLease(entry);
            return true;
        }
        finally
        {
            entry.Release();
        }
    }

    private List<BitmapEntry>? Admit(ThumbnailKey key, BitmapEntry entry)
    {
        if (entryLimit <= 0)
        {
            return null;
        }

        if (entry.Image.Bytes <= byteBudget)
        {
            entry.AddReference();
            var node = _lru.AddFirst((key, entry));
            _entries.Add(key, node);
            _bytes += entry.Image.Bytes;
            return TrimToBudget(node);
        }

        // 单张超大图大于 byteBudget 时仍作为唯一活动条目返回，先完整摘除其他槽位并保留弱引用供收编，由调用方在锁外统一释放。
        var detached = DetachAll();
        RememberEvicted(key, entry);
        return detached;
    }

    private List<BitmapEntry>? TrimToBudget(LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)> protectedNode)
    {
        List<BitmapEntry>? detached = null;
        while (_bytes > byteBudget || _entries.Count > entryLimit)
        {
            // 仅在字节预算超限时优先驱逐未借用条目以立即释放内存；仅受槽位数约束时维持纯 LRU 以保护翻页局部性。
            bool preferInactive = _bytes > byteBudget;
            var victim = SelectEvictionCandidate(protectedNode, preferInactive);
            if (victim is null)
            {
                break;
            }

            (detached ??= []).Add(Detach(victim));
        }

        return detached;
    }

    private LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)>? SelectEvictionCandidate(
        LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)> protectedNode,
        bool preferInactive)
    {
        LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)>? oldest = null;
        for (var node = _lru.Last; node is not null; node = node.Previous)
        {
            if (ReferenceEquals(node, protectedNode))
            {
                continue;
            }

            if (!preferInactive || !node.Value.Entry.HasLeases)
            {
                return node;
            }

            oldest ??= node;
        }

        return oldest;
    }

    private void RememberEvicted(ThumbnailKey key, BitmapEntry entry)
    {
        _evicted[key] = new WeakReference<BitmapEntry>(entry);
        if (_evicted.Count <= EvictedRetainLimit)
        {
            return;
        }

        foreach (var stale in _evicted
                     .Where(pair => !pair.Value.TryGetTarget(out var target) || !target.IsAlive)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _evicted.Remove(stale);
        }

        if (_evicted.Count > EvictedRetainLimit)
        {
            _evicted.Clear();
            // 满表清空旧记录时保留刚登记的当前条目，避免当前超大图或刚逐出的活动租约立刻二次解码。
            _evicted[key] = new WeakReference<BitmapEntry>(entry);
        }
    }

    private bool IsCurrentRequest(ThumbnailKey key, Pending pending) =>
        _pending.TryGetValue(key, out var current) && ReferenceEquals(current, pending);

    private BitmapEntry? FinishSubscription(ThumbnailKey key, Pending pending, out bool shouldDisposePending)
    {
        shouldDisposePending = false;
        if (pending.Subscribers != 0)
        {
            return null;
        }

        if (IsCurrentRequest(key, pending))
        {
            _pending.Remove(key);
        }
        if (pending.Finished)
        {
            var entry = pending.Entry;
            pending.Entry = null;
            shouldDisposePending = true;
            return entry;
        }

        pending.Cancel();
        return null;
    }

    private static void ReleaseFinishedSubscription(BitmapEntry? entryToRelease, Pending pending, bool disposePending)
    {
        try
        {
            entryToRelease?.Release();
        }
        finally
        {
            if (disposePending)
            {
                pending.Dispose();
            }
        }
    }

    public void Invalidate(string fullPath)
    {
        string path = Path.GetFullPath(fullPath);
        List<BitmapEntry>? detached = null;
        lock (_sync)
        {
            foreach (var key in _entries.Keys.Where(item => ImageSessionService.PathComparer.Equals(item.FullPath, path)).ToArray())
            {
                (detached ??= []).Add(Detach(_entries[key]));
            }
            foreach (var key in _pending.Keys.Where(item => ImageSessionService.PathComparer.Equals(item.FullPath, path)).ToArray())
            {
                _pending[key].Cancel();
                _pending.Remove(key);
            }

            // 文件已变：被逐出仍在借用的旧版本也不再收编。
            foreach (var key in _evicted.Keys.Where(item => ImageSessionService.PathComparer.Equals(item.FullPath, path)).ToArray())
            {
                _evicted.Remove(key);
            }
        }

        ReleaseAll(detached);
    }

    private BitmapEntry Detach(LinkedListNode<(ThumbnailKey Key, BitmapEntry Entry)> node)
    {
        var (key, entry) = node.Value;
        _lru.Remove(node);
        _entries.Remove(key);
        _bytes -= entry.Image.Bytes;
        if (entry.HasLeases)
        {
            RememberEvicted(key, entry);
        }
        else
        {
            _evicted.Remove(key);
        }

        return entry;
    }

    public void Dispose()
    {
        List<BitmapEntry>? detached;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            detached = ClearEntries();
        }

        ReleaseAll(detached);
    }
}
