using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Input.Platform;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>浏览窗原尺寸图片复制结果。</summary>
internal abstract record BrowserImageCopyOutcome
{
    internal sealed record Succeeded(string Path, int Width, int Height) : BrowserImageCopyOutcome;
    internal sealed record Failed(string UserMessage) : BrowserImageCopyOutcome;
    internal sealed record Busy : BrowserImageCopyOutcome;
    internal sealed record Cancelled : BrowserImageCopyOutcome;
}

/// <summary>
/// 浏览窗原尺寸图片复制服务（D155）：
/// .ftif 仅读取磁盘已保存的完整成图（损坏拒绝且不降级缩略图/底图）；
/// 普通图片复用原尺寸解码分支（禁止缩放与缩略图回退）；
/// 后台解码并编码为 PNG，回到 UI 线程核对取消、窗口存活与文件身份后写入剪贴板。
/// </summary>
internal sealed class BrowserImageCopyService(
    FtifLimits limits,
    IFtifCodec codec,
    Func<string, FileObjectId?>? readFileId = null,
    long maxPeakWorkingBytes = BrowserImageCopyService.DefaultMaxPeakWorkingBytes,
    Func<IClipboard, SKData, CancellationToken, Task>? writePng = null)
{
    internal const long DefaultMaxPeakWorkingBytes = 1024L << 20;

    /// <summary>
    /// 按同时存活对象上界估算每像素峰值字节数（16 B/px）：
    /// 原像素缓冲 PixelBuffer（≤4 B/px）+ 工作位图 SKBitmap（4 B/px）
    /// + 高熵无损 PNG 编码缓冲 SKData（≈4 B/px）+ UI 线程解码 Avalonia Bitmap／编码临时缓冲与 GC 滞后余量（4 B/px）。
    /// </summary>
    internal const long EstimatedPeakBytesPerPixel = 16L;

    private static readonly CompositeFormat CopyImageFailedFormat =
        CompositeFormat.Parse(Strings.Browser_CopyImageFailedFormat);

    private readonly FtifLimits _limits = limits ?? throw new ArgumentNullException(nameof(limits));
    private readonly IFtifCodec _codec = codec ?? throw new ArgumentNullException(nameof(codec));
    private readonly Func<string, FileObjectId?> _readFileId = readFileId ?? FileObjectId.Read;
    private readonly long _maxPeakWorkingBytes = maxPeakWorkingBytes;
    private readonly Func<IClipboard, SKData, CancellationToken, Task>? _writePng = writePng;
    private int _active;

    internal bool IsBusy => Volatile.Read(ref _active) != 0;

    private sealed class ImageLimitExceededException(string message) : IOException(message);

    private sealed class CopyCancelledException(CancellationToken ct) : OperationCanceledException(ct);

    private sealed record PreparedImage(SKData EncodedPng, BrowserFileVersion Version, int Width, int Height);

    internal async Task<BrowserImageCopyOutcome> CopyAsync(
        string path,
        Func<IClipboard?> getClipboard,
        Func<bool> isAlive,
        CancellationToken ct,
        BrowserFileVersion? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(getClipboard);
        ArgumentNullException.ThrowIfNull(isAlive);

        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            return new BrowserImageCopyOutcome.Busy();

        string fullPath = Path.GetFullPath(path);
        bool isFtifPath = BrowserExportService.CanExport(fullPath);
        try
        {
            if (ct.IsCancellationRequested || !isAlive())
                return new BrowserImageCopyOutcome.Cancelled();

            var prepared = await Task.Run(() => Prepare(fullPath, expectedVersion, ct), ct);
            SKData? encodedPng = prepared.EncodedPng;
            try
            {
                if (ct.IsCancellationRequested || !isAlive())
                    return new BrowserImageCopyOutcome.Cancelled();

                IClipboard? clipboard = getClipboard();
                if (clipboard is null)
                    return new BrowserImageCopyOutcome.Failed(Strings.Browser_CopyImageClipboardUnavailable);

                if (_writePng is null)
                {
                    await ImageClipboardWriter.CopyPngAsync(
                        clipboard,
                        encodedPng,
                        beforeSetData: () =>
                        {
                            if (ct.IsCancellationRequested || !isAlive())
                                throw new CopyCancelledException(ct);

                            EnsureFileUnchanged(fullPath, prepared.Version);
                        },
                        releaseEncodedPng: () => Interlocked.Exchange(ref encodedPng, null)?.Dispose(),
                        ct: ct);
                }
                else
                {
                    if (ct.IsCancellationRequested || !isAlive())
                        return new BrowserImageCopyOutcome.Cancelled();

                    EnsureFileUnchanged(fullPath, prepared.Version);
                    await _writePng(clipboard, encodedPng, ct);
                }

                return new BrowserImageCopyOutcome.Succeeded(fullPath, prepared.Width, prepared.Height);
            }
            finally
            {
                Interlocked.Exchange(ref encodedPng, null)?.Dispose();
            }
        }
        catch (CopyCancelledException)
        {
            return new BrowserImageCopyOutcome.Cancelled();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new BrowserImageCopyOutcome.Cancelled();
        }
        catch (ExternalException ex) when (ExternalTransferPlatform.IsClipboardBusy(ex))
        {
            return new BrowserImageCopyOutcome.Failed(Strings.Transfer_ClipboardBusy);
        }
        catch (Exception ex) when (IsHandledError(ex))
        {
            string reason = ResolveFailureReason(ex, isFtifPath);
            EditorServices.ReportError(
                nameof(BrowserImageCopyService),
                string.Format(CultureInfo.CurrentCulture, CopyImageFailedFormat, fullPath, reason),
                ex);
            return new BrowserImageCopyOutcome.Failed(reason);
        }
        finally
        {
            Interlocked.Exchange(ref _active, 0);
        }
    }

    private PreparedImage Prepare(string fullPath, BrowserFileVersion? expectedVersion, CancellationToken ct)
    {
        using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var openVersion = ReadOpenVersion(fullPath, input);
        if (expectedVersion is { } expected && openVersion != expected)
            throw new IOException(Strings.Browser_FileChangedRetry);

        PixelBuffer? pixels = ReadOriginalPixels(input, fullPath, ct);
        int width = pixels.Width;
        int height = pixels.Height;
        ValidatePixelLimits(width, height, _limits, _maxPeakWorkingBytes);

        SKData? encoded = null;
        try
        {
            SKBitmap bitmap = PixelBridge.ToStraightBitmap(pixels, ct);
            // 编码阶段不再需要原始像素缓冲，提前解除引用以降低与 PNG 缓冲叠加的峰值内存。
            pixels = null;
            using (bitmap)
            {
                ct.ThrowIfCancellationRequested();
                encoded = ImageClipboardWriter.EncodePng(bitmap);
            }
        }
        catch
        {
            encoded?.Dispose();
            throw;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            EnsureFileUnchanged(fullPath, openVersion);

            var result = new PreparedImage(encoded, openVersion, width, height);
            encoded = null;
            return result;
        }
        finally
        {
            encoded?.Dispose();
        }
    }

    private void EnsureFileUnchanged(string fullPath, BrowserFileVersion expectedVersion)
    {
        if (BrowserFileVersion.Read(fullPath, _readFileId) != expectedVersion)
            throw new IOException(Strings.Browser_FileChangedRetry);
    }

    private BrowserFileVersion ReadOpenVersion(string fullPath, FileStream input)
    {
        var stamp = new SessionFileStamp(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
        var id = _readFileId == FileObjectId.Read
            ? FileObjectId.ReadHandle(input.SafeFileHandle)
            : _readFileId(fullPath);
        return new BrowserFileVersion(stamp, id);
    }

    private PixelBuffer ReadOriginalPixels(FileStream input, string fullPath, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[8];
        int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        ct.ThrowIfCancellationRequested();

        // 先按内容判定：冒充 .ftif 的光栅图交由普通分派识别并抛 ExtensionMismatchException；
        // 真正的工程及受损/非光栅的 .ftif 继续走严格合成图读取边界。
        bool hasTiffHeader = bytes >= 4 && ImageImportDispatcher.IsTiffHeader(header);
        bool isLv6Project = hasTiffHeader && _codec.Probe(input) == TiffKind.Lv6;
        input.Position = 0;
        bool isDisguisedRasterFtif = !hasTiffHeader && BrowserExportService.CanExport(fullPath)
            && ImageImportDispatcher.HasRasterSignature(header[..bytes]);

        if (!isDisguisedRasterFtif && (isLv6Project || BrowserExportService.CanExport(fullPath)))
        {
            TiffImageMetadata metadata = ImageMetadata.ReadTiff(input);
            if (metadata.Width is { } width && metadata.Height is { } height)
                ValidatePixelLimits(width, height, _limits, _maxPeakWorkingBytes);

            input.Position = 0;
            return CompositeExporter.ReadVerifiedComposite(input, _limits, out _, ct);
        }

        return ImageImportDispatcher.DecodeOriginalPlainImage(
            input,
            fullPath,
            _limits,
            _codec,
            ct,
            (width, height) => ValidatePixelLimits(width, height, _limits, _maxPeakWorkingBytes));
    }

    internal static void ValidatePixelLimits(int width, int height, FtifLimits limits, long maxPeakWorkingBytes)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidDataException(Strings.Browser_CopyImageUnreadable);

        long pixels = (long)width * height;
        if (pixels > limits.MaxPixels)
            throw new ImageLimitExceededException(Strings.Browser_CopyImageTooLarge);

        if (maxPeakWorkingBytes > 0 && pixels > maxPeakWorkingBytes / EstimatedPeakBytesPerPixel)
            throw new ImageLimitExceededException(Strings.Browser_CopyImageTooLarge);
    }

    private static bool IsHandledError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException
            or InvalidOperationException or ExternalException;

    private static string ResolveFailureReason(Exception ex, bool isFtifPath) => ex switch
    {
        ImageLimitExceededException limit => limit.Message,
        FtifException { Code: FtifError.LimitExceeded } => Strings.Browser_CopyImageTooLarge,
        FtifException { Code: not FtifError.IoFailure } => Strings.Browser_ExportCompositeUnreadable,
        NotSupportedException unsupported => unsupported.Message,
        IOException io when string.Equals(io.Message, Strings.Browser_FileChangedRetry, StringComparison.Ordinal)
            => Strings.Browser_FileChangedRetry,
        InvalidDataException => isFtifPath ? Strings.Browser_ExportCompositeUnreadable : Strings.Browser_CopyImageUnreadable,
        IOException => Strings.Browser_ExportSourceUnreadable,
        UnauthorizedAccessException => Strings.Browser_ExportSourceUnreadable,
        _ => Strings.Browser_CopyImageFailed
    };
}
