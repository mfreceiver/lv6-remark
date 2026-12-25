using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class DocumentSourceLeaseTests
{
    [Fact]
    public void SharedLeasesKeepSingleBitmapUntilFinalRelease()
    {
        int disposeCount = 0;
        var bitmap = CreateSolidBitmap(16, 16, SKColors.Red);
        var header = new TraceHeader(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new TraceSource("red.png", "RGBA32"),
            new TraceCanvas(16, 16));

        var lease1 = DocumentSource.Create(bitmap, null, new Dpi(120, 120), header, "/tmp/red.png", () => disposeCount++);
        var source = lease1.Source;
        Assert.Equal(1, source.RefCount);
        Assert.False(source.IsDisposed);
        Assert.True(bitmap.IsImmutable);
        Assert.Equal(new Dpi(120, 120), source.Dpi);
        Assert.Equal("/tmp/red.png", source.OriginalPath);

        var lease2 = lease1.Acquire();
        var lease3 = lease2.Acquire();
        Assert.Equal(3, source.RefCount);
        Assert.Same(source, lease2.Source);
        Assert.Same(source, lease3.Source);
        Assert.Same(bitmap, lease2.Source.Bitmap);

        lease1.Dispose();
        Assert.Equal(2, source.RefCount);
        Assert.Equal(0, disposeCount);
        Assert.False(source.IsDisposed);

        lease2.Dispose();
        Assert.Equal(1, source.RefCount);
        Assert.Equal(0, disposeCount);
        Assert.False(source.IsDisposed);

        lease3.Dispose();
        Assert.Equal(0, source.RefCount);
        Assert.Equal(1, disposeCount);
        Assert.True(source.IsDisposed);
        Assert.Null(source.Pixels);
    }

    [Fact]
    public void DisposeIsIdempotentAndDoesNotDoubleRelease()
    {
        int disposeCount = 0;
        var lease1 = DocumentSource.Create(
            CreateSolidBitmap(8, 8, SKColors.Green),
            null,
            new Dpi(96, 96),
            null,
            onDisposed: () => disposeCount++);
        var source = lease1.Source;
        var lease2 = lease1.Acquire();

        lease1.Dispose();
        lease1.Dispose();
        lease1.Dispose();

        Assert.Equal(1, source.RefCount);
        Assert.Equal(0, disposeCount);
        Assert.False(source.IsDisposed);

        lease2.Dispose();
        lease2.Dispose();

        Assert.Equal(0, source.RefCount);
        Assert.Equal(1, disposeCount);
        Assert.True(source.IsDisposed);
    }

    [Fact]
    public void AcquireAfterFinalDisposeThrowsObjectDisposedException()
    {
        var lease = DocumentSource.Create(CreateSolidBitmap(8, 8, SKColors.Blue), null, new Dpi(96, 96), null);
        var source = lease.Source;
        lease.Dispose();

        Assert.True(source.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => source.Acquire());
        Assert.Throws<ObjectDisposedException>(() => lease.Acquire());
        Assert.Throws<ObjectDisposedException>(() => _ = source.Bitmap);
        Assert.Throws<ObjectDisposedException>(() => _ = lease.Source);
    }

    [Fact]
    public void ConcurrentAcquireAndDisposeReleasesBitmapExactlyOnce()
    {
        int disposeCount = 0;
        using var root = DocumentSource.Create(
            CreateSolidBitmap(8, 8, SKColors.Yellow),
            null,
            new Dpi(96, 96),
            null,
            onDisposed: () => Interlocked.Increment(ref disposeCount));
        var source = root.Source;

        Parallel.For(0, 64, _ =>
        {
            using var child = root.Acquire();
            Assert.Same(source, child.Source);
            child.Dispose();
            child.Dispose();
        });

        Assert.Equal(1, source.RefCount);
        Assert.Equal(0, disposeCount);
        root.Dispose();
        Assert.Equal(0, source.RefCount);
        Assert.Equal(1, disposeCount);
    }

    [Fact]
    public void EstimatedBytesIncludesNativeBitmapAndManagedPixelBuffer()
    {
        var bitmap = CreateSolidBitmap(20, 10, SKColors.White);
        var rows = new byte[20 * 10 * 3];
        var pixels = new PixelBuffer(20, 10, PixelLayout.Rgb24, rows);

        using var lease = DocumentSource.Create(bitmap, pixels, new Dpi(96, 96), null);
        long expectedBitmap = (long)bitmap.RowBytes * bitmap.Height;
        long expectedPixels = (long)pixels.Stride * pixels.Height;
        Assert.Equal(expectedBitmap + expectedPixels, lease.Source.EstimatedBytes);
    }

    private static SKBitmap CreateSolidBitmap(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        return bitmap;
    }
}
