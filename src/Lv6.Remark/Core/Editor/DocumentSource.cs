using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Core.Editor;

/// <summary>
/// Holds an immutable document source image shared across the active editor and history mementos.
/// Both the Skia bitmap used for rendering/effects and the original pixel buffer used for persistence
/// travel together with DPI, trace header, and original path metadata.
/// </summary>
internal sealed class DocumentSource
{
    private SKBitmap? _bitmap;
    private PixelBuffer? _pixels;
    private int _refCount;
    private int _disposed;
    private readonly Action? _onDisposed;

    private DocumentSource(
        SKBitmap bitmap,
        PixelBuffer? pixels,
        Dpi dpi,
        TraceHeader? header,
        string? originalPath,
        Action? onDisposed)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        bitmap.SetImmutable();

        _bitmap = bitmap;
        _pixels = pixels;
        Width = bitmap.Width;
        Height = bitmap.Height;
        Dpi = dpi;
        Header = header;
        OriginalPath = originalPath;
        _onDisposed = onDisposed;
        _refCount = 1;

        long bitmapBytes = Math.Max(0L, checked((long)bitmap.RowBytes * bitmap.Height));
        long pixelBytes = pixels is null ? 0L : checked((long)pixels.Stride * pixels.Height);
        EstimatedBytes = checked(bitmapBytes + pixelBytes);
    }

    internal static DocumentSourceLease Create(
        SKBitmap bitmap,
        PixelBuffer? pixels,
        Dpi dpi,
        TraceHeader? header,
        string? originalPath = null,
        Action? onDisposed = null)
    {
        var source = new DocumentSource(bitmap, pixels, dpi, header, originalPath, onDisposed);
        return new DocumentSourceLease(source);
    }

    internal SKBitmap Bitmap =>
        Volatile.Read(ref _bitmap) ?? throw new ObjectDisposedException(nameof(DocumentSource));

    internal PixelBuffer? Pixels => Volatile.Read(ref _pixels);

    internal int Width { get; }

    internal int Height { get; }

    internal Dpi Dpi { get; }

    internal SavedTrace SavedTrace { get; } = new();

    internal TraceHeader? Header { get; }

    /// <summary>
    /// Original file path of this source image, retained strictly for source-overwrite protection.
    /// Never used as the project save destination.
    /// </summary>
    internal string? OriginalPath { get; }

    /// <summary>
    /// Estimated total retained memory (native bitmap bytes + managed pixel buffer bytes) for history budgeting.
    /// </summary>
    internal long EstimatedBytes { get; }

    internal int RefCount => Volatile.Read(ref _refCount);

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal DocumentSourceLease Acquire()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0 || Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(DocumentSource), "底图已释放，无法再次获取租约。");
            }

            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
            {
                return new DocumentSourceLease(this);
            }
        }
    }

    internal void Release()
    {
        int remaining = Interlocked.Decrement(ref _refCount);
        if (remaining < 0)
        {
            throw new InvalidOperationException("底图引用计数异常。");
        }

        if (remaining == 0 && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            var bitmap = Interlocked.Exchange(ref _bitmap, null);
            Interlocked.Exchange(ref _pixels, null);
            bitmap?.Dispose();
            _onDisposed?.Invoke();
        }
    }
}

/// <summary>
/// Reference-counted ownership lease for a <see cref="DocumentSource"/>.
/// Disposing is idempotent and thread-safe; the final lease disposes the native bitmap once.
/// </summary>
internal sealed class DocumentSourceLease : IDisposable
{
    private DocumentSource? _source;

    internal DocumentSourceLease(DocumentSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    internal DocumentSource Source =>
        Volatile.Read(ref _source) ?? throw new ObjectDisposedException(nameof(DocumentSourceLease));

    internal bool IsDisposed => Volatile.Read(ref _source) is null;

    internal DocumentSourceLease Acquire() => Source.Acquire();

    public void Dispose()
    {
        var source = Interlocked.Exchange(ref _source, null);
        source?.Release();
    }
}
