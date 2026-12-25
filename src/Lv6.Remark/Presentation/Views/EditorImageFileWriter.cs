using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Views;

internal sealed class EditorImageFileWriter(IFtifCodec codec)
{
    public void Write(Stream output, PixelBuffer composite, Dpi dpi, ExportFormat format, int jpegQuality,
        CancellationToken ct)
    {
        if (format == ExportFormat.Tiff)
        {
            codec.WriteFlat(output, composite, dpi, ct);
            return;
        }

        PixelBuffer pixels = format == ExportFormat.Jpeg ? PixelBridge.OnWhite(composite, ct) : composite;
        using var bitmap = PixelBridge.ToStraightBitmap(pixels, ct);
        var encoding = format == ExportFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        if (!bitmap.Encode(output, encoding, format == ExportFormat.Png ? 100 : jpegQuality))
            throw new IOException("无法编码平面图。");
    }

    public void Verify(Stream input, PixelBuffer expected, ExportFormat format, CancellationToken ct)
    {
        if (format == ExportFormat.Tiff)
        {
            PixelBuffer decoded = codec.ReadFirstPage(input, out _, ct);
            CheckDimensions(expected, decoded.Width, decoded.Height);
            if (!string.Equals(decoded.ComputeSha256(ct), expected.ComputeSha256(ct), StringComparison.Ordinal))
                throw new InvalidDataException("导出的 TIFF 像素校验失败。");
            return;
        }

        using var stream = new SKManagedStream(input, disposeManagedStream: false);
        using var reader = SKCodec.Create(stream) ?? throw new InvalidDataException("无法重新读取导出的图像。");
        var expectedFormat = format == ExportFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
        if (reader.EncodedFormat != expectedFormat)
            throw new InvalidDataException("导出的图像格式与所选格式不符。");
        CheckDimensions(expected, reader.Info.Width, reader.Info.Height);

        var info = new SKImageInfo(expected.Width, expected.Height, SKColorType.Rgba8888,
            format == ExportFormat.Jpeg ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        if (bitmap.GetPixels() == 0 ||
            reader.GetPixels(info, bitmap.GetPixels(), bitmap.RowBytes, new SKCodecOptions(0)) != SKCodecResult.Success)
            throw new InvalidDataException("导出的图像数据不完整。");

        if (format == ExportFormat.Png)
        {
            PixelBuffer decoded = PixelBridge.FromBitmap(bitmap, expected.Layout, ct: ct);
            if (!string.Equals(decoded.ComputeSha256(ct), expected.ComputeSha256(ct), StringComparison.Ordinal))
                throw new InvalidDataException("导出的 PNG 像素校验失败。");
        }
    }

    private static void CheckDimensions(PixelBuffer expected, int width, int height)
    {
        if (width != expected.Width || height != expected.Height)
            throw new InvalidDataException("导出的图像尺寸与成图不符。");
    }
}
