using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>在 Skia 位图与文件的紧凑直通像素行之间转换。</summary>
public static class PixelBridge
{
    public static PixelBuffer FromBitmap(SKBitmap bitmap, PixelLayout? layout = null,
        SKEncodedOrigin origin = SKEncodedOrigin.TopLeft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888) ||
            bitmap.AlphaType is not (SKAlphaType.Opaque or SKAlphaType.Premul or SKAlphaType.Unpremul))
            throw new NotSupportedException("不支持的工作位图像素格式。");

        int width = bitmap.Width;
        int height = bitmap.Height;
        int direction = (int)origin;
        int outputWidth = direction >= 5 ? height : width;
        int outputHeight = direction >= 5 ? width : height;
        var pixels = bitmap.GetPixelSpan();
        bool opaque = bitmap.AlphaType == SKAlphaType.Opaque;
        bool rgba = layout == PixelLayout.Rgba32Straight || layout == null &&
            !opaque && HasTransparency(pixels, width, height, bitmap.RowBytes, ct);
        bool bgra = bitmap.ColorType == SKColorType.Bgra8888;
        bool premul = bitmap.AlphaType == SKAlphaType.Premul;
        int channels = rgba ? 4 : 3;
        var rows = new byte[checked(outputWidth * outputHeight * channels)];

        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = pixels.Slice(y * bitmap.RowBytes, width * 4);
            // 自动选择 RGB24 时已经确认整图不透明。显式要求 RGB24 时仍须拒绝透明像素。
            if (!rgba && direction == 1 && (opaque || layout == null))
            {
                PackOpaqueRgb(row, rows.AsSpan(y * width * 3, width * 3), bgra);
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                (int dx, int dy) = direction switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    8 => (y, width - 1 - x),
                    _ => (x, y)
                };

                int source = x * 4;
                int dest = (dy * outputWidth + dx) * channels;
                byte alpha = opaque ? (byte)255 : row[source + 3];
                if (!rgba && alpha != 255)
                    throw new InvalidDataException("合成图的透明度与底图像素格式不一致。");

                rows[dest] = ToStraight(row[source + (bgra ? 2 : 0)], alpha, premul);
                rows[dest + 1] = ToStraight(row[source + 1], alpha, premul);
                rows[dest + 2] = ToStraight(row[source + (bgra ? 0 : 2)], alpha, premul);
                if (rgba)
                    rows[dest + 3] = alpha;
            }
        }

        // rows 刚在本方法内分配并填满，此后不再引用：移交所有权，免得构造器再做一次整图防御性复制。
        return PixelBuffer.FromOwnedRows(outputWidth, outputHeight,
            rgba ? PixelLayout.Rgba32Straight : PixelLayout.Rgb24, rows, ct);
    }

    public static SKBitmap ToBitmap(PixelBuffer pixels, CancellationToken ct = default) =>
        CreateBitmap(pixels, SKColorType.Bgra8888, SKAlphaType.Premul, ct);

    internal static SKBitmap ToStraightBitmap(PixelBuffer pixels, CancellationToken ct) =>
        CreateBitmap(pixels, SKColorType.Rgba8888, SKAlphaType.Unpremul, ct);

    public static PixelBuffer Resize(PixelBuffer pixels, int maxEdge, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdge);
        int longest = Math.Max(pixels.Width, pixels.Height);
        if (longest <= maxEdge)
            return pixels;

        var (width, height) = FtifReader.ThumbnailSize(pixels.Width, pixels.Height, maxEdge);
        using var bitmap = ToBitmap(pixels, ct);
        return ScaleBitmap(bitmap, width, height, pixels.Layout, ct);
    }

    internal static PixelBuffer ResizeThumbnail(PixelBuffer pixels, int maxEdge, CancellationToken ct)
    {
        const int maxWorkingPixels = 16_000_000;
        int longest = Math.Max(pixels.Width, pixels.Height);
        // Keep the full TIFF decode, but avoid another full image and mipmap chain for large thumbnails.
        if (maxEdge > 1024 || longest <= 2 * maxEdge || (long)pixels.Width * pixels.Height <= maxWorkingPixels)
            return Resize(pixels, maxEdge, ct);

        var (stageWidth, stageHeight) = FtifReader.ThumbnailSize(pixels.Width, pixels.Height, 2 * maxEdge);
        var (width, height) = FtifReader.ThumbnailSize(pixels.Width, pixels.Height, maxEdge);
        using var stage = BoxFilter(pixels, stageWidth, stageHeight, ct);
        return ScaleBitmap(stage, width, height, pixels.Layout, ct);
    }

    private static PixelBuffer ScaleBitmap(SKBitmap bitmap, int width, int height, PixelLayout layout,
        CancellationToken ct)
    {
        using var scaled = new SKBitmap(new SKImageInfo(width, height, bitmap.ColorType, bitmap.AlphaType));
        if (!bitmap.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)))
            throw new InvalidDataException("无法缩放图像。");
        return FromBitmap(scaled, layout, ct: ct);
    }

    private static SKBitmap BoxFilter(PixelBuffer pixels, int width, int height, CancellationToken ct)
    {
        bool rgba = pixels.Layout == PixelLayout.Rgba32Straight;
        int channels = rgba ? 4 : 3;
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888,
            rgba ? SKAlphaType.Premul : SKAlphaType.Opaque));
        try
        {
            if (bitmap.GetPixels() == 0)
                throw new InvalidOperationException("无法分配工作位图。");

            var destination = bitmap.GetPixelSpan();
            // 使用预乘透明度累加颜色，避免透明样本污染边缘。
            var sums = new long[width * 4];
            var boundaries = new int[width + 1];
            for (int x = 1; x <= width; x++)
                boundaries[x] = (int)((long)x * pixels.Width / width);
            for (int y = 0; y < height; y++)
            {
                Array.Clear(sums);
                int top = (int)((long)y * pixels.Height / height);
                int bottom = (int)((long)(y + 1) * pixels.Height / height);
                for (int sy = top; sy < bottom; sy++)
                {
                    ct.ThrowIfCancellationRequested();
                    var row = pixels.GetRow(sy);
                    for (int x = 0; x < width; x++)
                    {
                        int offset = x * 4;
                        int end = boundaries[x + 1] * channels;
                        for (int sx = boundaries[x] * channels; sx < end; sx += channels)
                        {
                            int alpha = rgba ? row[sx + 3] : 255;
                            sums[offset] += row[sx + 2] * alpha;
                            sums[offset + 1] += row[sx + 1] * alpha;
                            sums[offset + 2] += row[sx] * alpha;
                            sums[offset + 3] += alpha;
                        }
                    }
                }

                for (int x = 0; x < width; x++)
                {
                    long count = (long)(boundaries[x + 1] - boundaries[x]) * (bottom - top);
                    long divisor = count * 255;
                    int offset = x * 4;
                    int target = y * bitmap.RowBytes + offset;
                    for (int channel = 0; channel < 3; channel++)
                        destination[target + channel] = (byte)((sums[offset + channel] + divisor / 2) / divisor);
                    destination[target + 3] = (byte)((sums[offset + 3] + count / 2) / count);
                }
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public static PixelBuffer OnWhite(PixelBuffer pixels, CancellationToken ct = default)
    {
        if (pixels.Layout == PixelLayout.Rgb24)
            return pixels;

        int stride = checked(pixels.Width * 3);
        var rows = new byte[checked(stride * pixels.Height)];
        for (int y = 0; y < pixels.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var source = pixels.GetRow(y);
            var dest = rows.AsSpan(y * stride, stride);
            for (int x = 0; x < pixels.Width; x++)
            {
                int alpha = source[x * 4 + 3];
                for (int channel = 0; channel < 3; channel++)
                    dest[x * 3 + channel] = (byte)((source[x * 4 + channel] * alpha + 255 * (255 - alpha) + 127) / 255);
            }
        }

        return PixelBuffer.FromOwnedRows(pixels.Width, pixels.Height, PixelLayout.Rgb24, rows, ct);
    }

    private static unsafe SKBitmap CreateBitmap(PixelBuffer pixels, SKColorType color, SKAlphaType alpha,
        CancellationToken ct)
    {
        bool rgba = pixels.Layout == PixelLayout.Rgba32Straight;
        // 画布与捕获都读这个 AlphaType；全不透明 RGBA 若装成 Premul，会误走透明效果裁剪。
        bool opaque = !rgba || IsOpaque(pixels, ct);
        var bitmap = new SKBitmap(new SKImageInfo(pixels.Width, pixels.Height, color,
            opaque ? SKAlphaType.Opaque : alpha));
        try
        {
            nint address = bitmap.GetPixels();
            if (address == 0)
                throw new InvalidOperationException("无法分配工作位图。");

            WriteRows(pixels, new Span<byte>((void*)address, bitmap.ByteCount), bitmap.RowBytes, color, alpha, opaque, ct);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    // 显示缓冲区是预乘 BGRA，逐行直写，避免同时持有同尺寸的 Skia 和 Avalonia 位图。
    internal static void WriteDisplayRows(PixelBuffer pixels, Span<byte> destination, int stride, CancellationToken ct)
    {
        if (stride < pixels.Width * 4 || destination.Length < (long)(pixels.Height - 1) * stride + pixels.Width * 4)
            throw new ArgumentException("显示缓冲区尺寸与图像不符。", nameof(destination));
        WriteRows(pixels, destination, stride, SKColorType.Bgra8888, SKAlphaType.Premul,
            pixels.Layout == PixelLayout.Rgb24, ct);
    }

    private static void WriteRows(PixelBuffer pixels, Span<byte> destination, int stride, SKColorType color,
        SKAlphaType alpha, bool opaque, CancellationToken ct)
    {
        bool rgba = pixels.Layout == PixelLayout.Rgba32Straight;
        for (int y = 0; y < pixels.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var source = pixels.GetRow(y);
            var dest = destination.Slice(y * stride, pixels.Width * 4);
            if (!rgba && color == SKColorType.Bgra8888)
            {
                ExpandRgb(source, dest);
                continue;
            }
            for (int x = 0; x < pixels.Width; x++)
            {
                int input = x * (rgba ? 4 : 3);
                int output = x * 4;
                byte a = opaque ? (byte)255 : source[input + 3];
                byte r = ToWorking(source[input], a, alpha);
                byte g = ToWorking(source[input + 1], a, alpha);
                byte b = ToWorking(source[input + 2], a, alpha);
                dest[output] = color == SKColorType.Bgra8888 ? b : r;
                dest[output + 1] = g;
                dest[output + 2] = color == SKColorType.Bgra8888 ? r : b;
                dest[output + 3] = a;
            }
        }
    }

    private static void PackOpaqueRgb(ReadOnlySpan<byte> source, Span<byte> destination, bool bgra)
    {
        int x = 0;
        if (Ssse3.IsSupported)
        {
            var mask = bgra
                ? Vector128.Create((byte)2, 1, 0, 6, 5, 4, 10, 9, 8, 14, 13, 12, 128, 128, 128, 128)
                : Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 128, 128, 128, 128);
            for (; x + 4 <= source.Length / 4; x += 4)
            {
                var packed = Ssse3.Shuffle(MemoryMarshal.Read<Vector128<byte>>(source.Slice(x * 4, 16)), mask);
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(x * 3, 8), packed.AsUInt64().GetElement(0));
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(x * 3 + 8, 4), packed.AsUInt32().GetElement(2));
            }
        }
        for (; x < source.Length / 4; x++)
        {
            destination[x * 3] = source[x * 4 + (bgra ? 2 : 0)];
            destination[x * 3 + 1] = source[x * 4 + 1];
            destination[x * 3 + 2] = source[x * 4 + (bgra ? 0 : 2)];
        }
    }

    private static void ExpandRgb(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int x = 0;
        if (Ssse3.IsSupported)
        {
            var mask = Vector128.Create((byte)2, 1, 0, 128, 5, 4, 3, 128, 8, 7, 6, 128, 11, 10, 9, 128);
            var alpha = Vector128.Create(0xff000000u).AsByte();
            for (; x * 3 + 16 <= source.Length; x += 4)
            {
                var expanded = Sse2.Or(Ssse3.Shuffle(MemoryMarshal.Read<Vector128<byte>>(source.Slice(x * 3, 16)), mask), alpha);
                MemoryMarshal.Write(destination.Slice(x * 4, 16), in expanded);
            }
        }
        for (; x < source.Length / 3; x++)
        {
            destination[x * 4] = source[x * 3 + 2];
            destination[x * 4 + 1] = source[x * 3 + 1];
            destination[x * 4 + 2] = source[x * 3];
            destination[x * 4 + 3] = 255;
        }
    }

    private static bool IsOpaque(PixelBuffer pixels, CancellationToken ct)
    {
        for (int y = 0; y < pixels.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (RowHasTransparency(pixels.GetRow(y)))
                return false;
        }
        return true;
    }

    private static bool HasTransparency(ReadOnlySpan<byte> pixels, int width, int height, int stride,
        CancellationToken ct)
    {
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (RowHasTransparency(pixels.Slice(y * stride, width * 4)))
                return true;
        }
        return false;
    }

    private static bool RowHasTransparency(ReadOnlySpan<byte> row)
    {
        int offset = 0;
        if (Sse2.IsSupported)
        {
            var full = Vector128.Create(byte.MaxValue);
            for (; offset <= row.Length - 16; offset += 16)
            {
                var pixels = MemoryMarshal.Read<Vector128<byte>>(row.Slice(offset, 16));
                // 每个像素的第四个字节是 alpha，只检查比较结果中的位 3、7、11、15。
                if ((Sse2.MoveMask(Sse2.CompareEqual(pixels, full)) & 0x8888) != 0x8888)
                    return true;
            }
        }
        for (int i = offset + 3; i < row.Length; i += 4)
        {
            if (row[i] != 255)
                return true;
        }
        return false;
    }

    private static byte ToStraight(byte channel, byte alpha, bool premul) =>
        alpha == 0 ? (byte)0 : premul ? (byte)Math.Min(255, (channel * 255 + alpha / 2) / alpha) : channel;

    private static byte ToWorking(byte channel, byte alpha, SKAlphaType alphaType) =>
        alpha == 0 ? (byte)0 : alphaType == SKAlphaType.Premul ? (byte)((channel * alpha + 127) / 255) : channel;
}
