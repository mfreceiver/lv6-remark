using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Lv6.Remark.Localization;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>将位图编码并通过 Avalonia DataTransfer 写入系统剪贴板。</summary>
internal static class ImageClipboardWriter
{
    /// <summary>将 Skia 位图编码为无损 PNG 数据；调用方负责释放返回的 <see cref="SKData"/>。</summary>
    internal static SKData EncodePng(SKBitmap skBitmap)
    {
        ArgumentNullException.ThrowIfNull(skBitmap);
        using var image = SKImage.FromBitmap(skBitmap)
            ?? throw new InvalidDataException(Strings.Browser_CopyImageEncodeFailed);
        return image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidDataException(Strings.Browser_CopyImageEncodeFailed);
    }

    /// <summary>从 Skia 位图编码并写入剪贴板；须在 UI 线程调用。</summary>
    internal static Task CopyBitmapAsync(IClipboard clipboard, SKBitmap skBitmap, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(skBitmap);
        ct.ThrowIfCancellationRequested();
        using var encoded = EncodePng(skBitmap);
        return CopyPngAsync(clipboard, encoded, ct: ct);
    }

    /// <summary>从已编码的 PNG 数据创建 Avalonia 位图并写入剪贴板；须在 UI 线程调用。</summary>
    internal static async Task CopyPngAsync(
        IClipboard clipboard,
        SKData encodedPng,
        Action? beforeSetData = null,
        Action? releaseEncodedPng = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        ArgumentNullException.ThrowIfNull(encodedPng);
        ct.ThrowIfCancellationRequested();

        Bitmap bitmap;
        using (var stream = encodedPng.AsStream())
        {
            bitmap = new Bitmap(stream);
        }

        try
        {
            // Avalonia Bitmap 构造已完成像素解码，写入剪贴板前提前释放 PNG 字节缓冲。
            releaseEncodedPng?.Invoke();
            ct.ThrowIfCancellationRequested();
            var data = new DataTransfer();
            var item = new DataTransferItem();
            item.SetBitmap(bitmap);
            data.Add(item);
            // 在实际写入剪贴板边界前执行最终复核（如窗口存活与文件版本校验）。
            beforeSetData?.Invoke();
            // 剪贴板可能延迟读取位图，成功提交后不得在此处释放 bitmap。
            await clipboard.SetDataAsync(data);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
