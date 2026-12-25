using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class PixelBridgeVectorTests
{
    [Theory]
    [InlineData(1, 3)]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    [InlineData(5, 3)]
    [InlineData(6, 3)]
    [InlineData(7, 3)]
    [InlineData(8, 3)]
    [InlineData(15, 3)]
    [InlineData(16, 3)]
    [InlineData(17, 3)]
    [InlineData(3840, 2160)]
    public void OpaqueConversionsMatchIndependentPixels(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        new Random(1234).NextBytes(rgb);
        var pixels = new PixelBuffer(width, height, PixelLayout.Rgb24, rgb);
        int stride = width * 4 + 12;
        var expected = new byte[stride * height];
        Array.Fill(expected, (byte)0xA5);
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int source = (y * width + x) * 3;
                int dest = y * stride + x * 4;
                expected[dest] = rgb[source + 2];
                expected[dest + 1] = rgb[source + 1];
                expected[dest + 2] = rgb[source];
                expected[dest + 3] = 255;
            }

        var actual = new byte[expected.Length];
        Array.Fill(actual, (byte)0xA5);
        PixelBridge.WriteDisplayRows(pixels, actual, stride, TestContext.Current.CancellationToken);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
        using var bitmap = PixelBridge.ToBitmap(pixels, TestContext.Current.CancellationToken);
        for (int y = 0; y < height; y++)
            Assert.True(expected.AsSpan(y * stride, width * 4).SequenceEqual(bitmap.GetPixelSpan().Slice(y * bitmap.RowBytes, width * 4)));

        foreach (var color in new[] { SKColorType.Bgra8888, SKColorType.Rgba8888 })
        {
            using var input = new SKBitmap(new SKImageInfo(width, height, color, SKAlphaType.Opaque), stride);
            var span = input.GetPixelSpan();
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int src = (y * width + x) * 3;
                    int dst = y * stride + x * 4;
                    span[dst] = rgb[src + (color == SKColorType.Bgra8888 ? 2 : 0)];
                    span[dst + 1] = rgb[src + 1];
                    span[dst + 2] = rgb[src + (color == SKColorType.Bgra8888 ? 0 : 2)];
                    span[dst + 3] = (byte)(x + y);
                }
            var result = PixelBridge.FromBitmap(input, PixelLayout.Rgb24, ct: TestContext.Current.CancellationToken);
            for (int y = 0; y < height; y++)
                Assert.True(rgb.AsSpan(y * width * 3, width * 3).SequenceEqual(result.GetRow(y)));
        }
    }

    [Theory]
    [InlineData(SKAlphaType.Premul)]
    [InlineData(SKAlphaType.Unpremul)]
    public void AutomaticallyDetectedOpaquePixelsMatch(SKAlphaType alpha)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(263, 2, SKColorType.Rgba8888, alpha), 1064);
        var data = bitmap.GetPixelSpan();
        var expected = new byte[263 * 2 * 3];
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 263; x++)
            {
                int dst = y * bitmap.RowBytes + x * 4;
                int src = (y * 263 + x) * 3;
                data[dst] = expected[src] = (byte)x;
                data[dst + 1] = expected[src + 1] = (byte)(x + y);
                data[dst + 2] = expected[src + 2] = (byte)(x * 3);
                data[dst + 3] = 255;
            }
        var result = PixelBridge.FromBitmap(bitmap, ct: TestContext.Current.CancellationToken);
        Assert.Equal(PixelLayout.Rgb24, result.Layout);
        for (int y = 0; y < 2; y++)
            Assert.True(expected.AsSpan(y * 263 * 3, 263 * 3).SequenceEqual(result.GetRow(y)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(8)]
    public void TransparentAlphaInEitherBlockOrTailIsDetected(int column)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(9, 2, SKColorType.Bgra8888, SKAlphaType.Unpremul), 44);
        var row = bitmap.GetPixelSpan();
        row.Fill(255);
        row[bitmap.RowBytes + column * 4 + 3] = 254;
        var ct = TestContext.Current.CancellationToken;
        var pixels = PixelBridge.FromBitmap(bitmap, ct: ct);
        Assert.Equal(PixelLayout.Rgba32Straight, pixels.Layout);
        Assert.Equal(254, pixels.GetRow(1)[column * 4 + 3]);
        using var converted = PixelBridge.ToBitmap(pixels, ct);
        Assert.Equal(SKAlphaType.Premul, converted.AlphaType);
        Assert.Throws<InvalidDataException>(() => PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24, ct: ct));
    }

    [Fact]
    public void TransparentPixelsKeepRoundingAndRejectRgb()
    {
        byte[] rgba = [255, 128, 7, 128, 9, 88, 201, 0, 5, 6, 7, 255];
        var pixels = new PixelBuffer(3, 1, PixelLayout.Rgba32Straight, rgba);
        byte[] output = new byte[12];
        PixelBridge.WriteDisplayRows(pixels, output, 12, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 4, 64, 128, 128, 0, 0, 0, 0, 7, 6, 5, 255 }, output);
        using var bitmap = PixelBridge.ToBitmap(pixels, TestContext.Current.CancellationToken);
        Assert.Throws<InvalidDataException>(() => PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24, ct: TestContext.Current.CancellationToken));
    }
}
