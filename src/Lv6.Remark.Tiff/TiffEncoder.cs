using BitMiracle.LibTiff.Classic;
using NativeTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace Lv6.Remark.Tiff;

/// <summary>从规范成图重新编码单页 TIFF。</summary>
public static class TiffEncoder
{
    public static void Write(Stream output, PixelBuffer composite, Dpi dpi, FtifWriteOptions options,
        CancellationToken ct)
    {
        TiffEncoding.ValidateOutput(output, options);
        ArgumentNullException.ThrowIfNull(composite);
        ct.ThrowIfCancellationRequested();
        var strips = new TiffEncoding.Strips(composite, options);
        TiffEncoding.CheckClassicBudget(strips.Budget);
        strips.ValidateCount();
        dpi = TiffEncoding.ValidateDpi(dpi);

        FtifReader.FromStream(() =>
        {
            var adapter = TiffCodec.ForWrite(output, ct);
            using (var tiff = adapter.Open())
            {
                TiffEncoding.SetImageFields(tiff, adapter, strips, dpi);
                TiffEncoding.WriteImage(tiff, adapter, strips, ct);
            }

            adapter.Check(true, "关闭 TIFF 编码器失败。");
            return true;
        });
    }
}

internal static class TiffEncoding
{
    internal sealed class Strips
    {
        internal PixelBuffer Pixels { get; }
        internal int RowsPerStrip { get; }
        internal int Count { get; }
        internal long Budget => checked(2L * Pixels.Stride * Pixels.Height + Count * (1024L + 16) + 4096);

        internal Strips(PixelBuffer pixels, FtifWriteOptions options)
        {
            Pixels = pixels;
            PixelBuffer.ByteLength(pixels.Width, pixels.Height, pixels.Layout, options.Limits.MaxPixels);
            int maxBytes = Math.Min(options.Limits.MaxStripBytes, TiffImage.MaxBlockBytes);
            if (pixels.Stride > maxBytes)
                throw new FtifException(FtifError.LimitExceeded, "TIFF 单行像素超过条带大小限制。");

            int targetBytes = Math.Min(maxBytes, options.TargetStripBytes);
            RowsPerStrip = Math.Clamp(targetBytes / pixels.Stride, 1, pixels.Height);
            Count = (pixels.Height - 1) / RowsPerStrip + 1;
        }

        internal void ValidateCount()
        {
            if (Count > TiffImage.MaxBlocks)
                throw new FtifException(FtifError.LimitExceeded, "TIFF 条带数量超限。");
        }
    }

    internal static void ValidateOutput(Stream output, FtifWriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);
        FtifReader.ValidateLimits(options.Limits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.TargetStripBytes);
        if (!output.CanRead || !output.CanWrite || !output.CanSeek)
            throw new ArgumentException("TIFF 写入需要可定位的可读写临时流。", nameof(output));

        if (output.Length != 0 || output.Position != 0)
            throw new ArgumentException("TIFF 写入需要从零开始的空临时流。", nameof(output));
    }

    internal static void CheckClassicBudget(long bytes)
    {
        if (bytes > uint.MaxValue)
            throw new FtifException(FtifError.LimitExceeded, TiffCodec.ClassicLimitMessage);
    }

    internal static Dpi ValidateDpi(Dpi dpi)
    {
        dpi = TiffCodec.NormalizeDpi(dpi);
        if (!CanWriteResolution(dpi.X) || !CanWriteResolution(dpi.Y))
            throw new FtifException(FtifError.UnsupportedPixels, "分辨率超出 TIFF 可表示的范围。");

        return dpi;
    }

    private static bool CanWriteResolution(double dpi) => dpi >= 1.0 / uint.MaxValue && dpi <= uint.MaxValue;

    internal static void SetImageFields(NativeTiff tiff, TiffCodec adapter, Strips strips, Dpi dpi)
    {
        var pixels = strips.Pixels;
        adapter.Set(tiff, TiffTag.IMAGEWIDTH, pixels.Width);
        adapter.Set(tiff, TiffTag.IMAGELENGTH, pixels.Height);
        adapter.Set(tiff, TiffTag.BITSPERSAMPLE, 8);
        adapter.Set(tiff, TiffTag.COMPRESSION, Compression.LZW);
        adapter.Set(tiff, TiffTag.PHOTOMETRIC, Photometric.RGB);
        adapter.Set(tiff, TiffTag.SAMPLESPERPIXEL, PixelBuffer.Channels(pixels.Layout));
        adapter.Set(tiff, TiffTag.ROWSPERSTRIP, strips.RowsPerStrip);
        adapter.Set(tiff, TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
        adapter.Set(tiff, TiffTag.PREDICTOR, Predictor.HORIZONTAL);
        adapter.Set(tiff, TiffTag.ORIENTATION, Orientation.TOPLEFT);
        adapter.Set(tiff, TiffTag.XRESOLUTION, dpi.X);
        adapter.Set(tiff, TiffTag.YRESOLUTION, dpi.Y);
        adapter.Set(tiff, TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
        if (pixels.Layout == PixelLayout.Rgba32Straight)
            adapter.Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNASSALPHA });
    }

    internal static void WriteImage(NativeTiff tiff, TiffCodec adapter, Strips strips, CancellationToken ct)
    {
        int stride = strips.Pixels.Stride;
        var scratch = new byte[checked(stride * strips.RowsPerStrip)];
        for (int i = 0, y = 0; i < strips.Count; i++, y += strips.RowsPerStrip)
        {
            ct.ThrowIfCancellationRequested();
            int rows = Math.Min(strips.Pixels.Height - y, strips.RowsPerStrip);
            int count = rows * stride;
            strips.Pixels.Rows.Slice(y * stride, count).CopyTo(scratch);
            int written = tiff.WriteEncodedStrip(i, scratch, 0, count);
            adapter.Check(written == count, $"写入 TIFF 条带 {i} 失败。");
        }

        ct.ThrowIfCancellationRequested();
        adapter.Check(tiff.WriteDirectory(), "写入 TIFF 目录失败。");
    }
}
