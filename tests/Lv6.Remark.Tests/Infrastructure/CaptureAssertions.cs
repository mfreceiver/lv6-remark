using Avalonia;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>供真实 I4 捕获测试重用的像素和修订断言。</summary>
public static class CaptureAssertions
{
    public static void Matches(SKBitmap source, SKBitmap composite, long expectedRevision,
        long compositeRevision, long traceRevision, long thumbnailRevision,
        IReadOnlyDictionary<PixelPoint, SKColor> contentPixels)
    {
        Assert.Equal(source.Width, composite.Width);
        Assert.Equal(source.Height, composite.Height);

        PixelPoint[] corners =
        [
            new(0, 0), new(source.Width - 1, 0),
            new(0, source.Height - 1), new(source.Width - 1, source.Height - 1)
        ];
        foreach (var corner in corners)
            Assert.Equal(source.GetPixel(corner.X, corner.Y), composite.GetPixel(corner.X, corner.Y));

        Assert.Contains(contentPixels, sample => source.GetPixel(sample.Key.X, sample.Key.Y) != sample.Value);
        foreach (var (point, color) in contentPixels)
            Assert.Equal(color, composite.GetPixel(point.X, point.Y));

        Assert.Equal(expectedRevision, compositeRevision);
        Assert.Equal(expectedRevision, traceRevision);
        Assert.Equal(expectedRevision, thumbnailRevision);
    }
}
