using System.Buffers.Binary;
using System.Text.Json;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>区分编辑候选、预览、缩略图与仅读文件头的元数据读取。</summary>
public enum ImportPurpose { Edit, Preview, Thumbnail, Metadata }

/// <summary>指定导入路径、用途及可选显示尺寸上限。</summary>
public sealed record ImportRequest(string Path, ImportPurpose Purpose, int? MaxEdge = null)
{
    internal Action<PixelBuffer>? CaptureComposite { get; init; }
}

/// <summary>记录原始画布尺寸、文件长度和已知标注数。</summary>
public sealed record ImageInfo(int Width, int Height, long FileBytes, int? AnnotationCount);

/// <summary>统一导入结果的基础类型。</summary>
public abstract record ImportedImage(ImageInfo Info);

/// <summary>验证完成、尚未安装到编辑会话的候选文档。</summary>
public sealed record ImportedDocument(ImageInfo Details, string Path, PixelBuffer BaseOrFlat,
    IReadOnlyList<Annotation> Objects, Dpi Dpi, bool FlatReadOnly, bool NeedsCompositeRebuild,
    bool IsFtifProject, TraceHeader? Header) : ImportedImage(Details)
{
    internal ReadOnlyMemory<byte> OpeningTrace { get; init; }
    public FileStamp OpeningStamp { get; init; }
    internal FileObjectId? OpeningFileId { get; init; }
    public string? Notice { get; init; }
    public TraceCompatibilityException? TraceCompatibility { get; init; }
    public IReadOnlyList<FtifError> Warnings { get; init; } = [];
}

/// <summary>浏览预览或缩略图可直接使用的像素。</summary>
public sealed record DisplayImage(ImageInfo Details, PixelBuffer Pixels) : ImportedImage(Details)
{
    internal bool IsFtifProject { get; init; }
    internal string? Notice { get; init; }
}

/// <summary>只读文件头得到的尺寸信息：不分配像素，供浏览窗喂状态栏并选择预览档位。</summary>
public sealed record MetadataImage(ImageInfo Info) : ImportedImage(Info)
{
    internal bool IsFtifProject { get; init; }
}

/// <summary>按文件签名与用途解码选定图像。</summary>
public interface IImageImportDispatcher
{
    Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct);
}

/// <summary>将 TIFF 工程、普通 TIFF 与 Skia 支持的输入路由到相应解码器。</summary>
public sealed class ImageImportDispatcher(IFtifCodec codec, ITraceSerializer serializer, FtifLimits limits)
    : IImageImportDispatcher
{
    private const int DefaultThumbnailEdge = 256;

    internal static readonly string[] SupportedPatterns =
        ["*.ftif", "*.tif", "*.tiff", "*.png", "*.jpg", "*.jpeg", "*.bmp"];

    public static bool IsSupportedExtension(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".ftif" or ".tif" or ".tiff" or ".png" or ".jpg" or ".jpeg" or ".bmp";

    public Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct) =>
        Task.Run(() => Open(request, ct), ct);

    /// <summary>
    /// 读取 TIFF/FTIF 工程里保存的标注数量（不解码像素），供浏览窗口的“详细信息”视图显示。
    /// 非工程文件、没有标注或无法读取时返回 null。
    /// </summary>
    internal int? ProbeAnnotationCount(string path, CancellationToken ct)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            input.Position = 0;
            if (bytes < 4 || !IsTiffHeader(header) || codec.Probe(input) != TiffKind.Lv6)
                return null;

            input.Position = 0;
            TiffImageMetadata metadata = ImageMetadata.ReadTiff(input);
            if (metadata.Width is not { } width || metadata.Height is not { } height)
                return null;

            return TryReadAnnotationCount(input, new TraceCanvas(width, height), ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or JsonException or FtifException)
        {
            return null;
        }
    }

    /// <summary>只读文件头判断是否为本工具的工程文件（TIFF 容器里带有本工具的数据）。</summary>
    internal bool IsLv6Project(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> header = stackalloc byte[8];
            int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            input.Position = 0;
            return bytes >= 4 && IsTiffHeader(header) && codec.Probe(input) == TiffKind.Lv6;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    internal ImportedImage Open(ImportRequest request, CancellationToken ct)
    {
        if (!Enum.IsDefined(request.Purpose) || request.MaxEdge is <= 0)
            throw new ArgumentOutOfRangeException(nameof(request));

        string path = Path.GetFullPath(request.Path);
        string extension = Path.GetExtension(path).ToLowerInvariant();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var stamp = new FileStamp(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
        Span<byte> header = stackalloc byte[HeaderBytes];
        int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        ct.ThrowIfCancellationRequested();

        // 识别与扩展名核对统一在这里完成：工程签名优先，普通 TIFF 与光栅格式冒充其他扩展名时
        // 抛 ExtensionMismatchException，由各入口决定是否征询更名（D165）。
        var (tiffKind, rasterFormat) = IdentifyFormat(input, path, header, bytes, stamp, limits, codec,
            openUnsignedFtifAsPlain: true, ct);
        ImportedImage result = request.Purpose == ImportPurpose.Metadata
            ? OpenMetadata(input, path, stamp, tiffKind, rasterFormat)
            : tiffKind is { } kind
                ? kind == TiffKind.Lv6
                    ? OpenProject(input, path, stamp, request, ct)
                    : OpenPlainTiff(input, path, extension, stamp, request, ct)
                : OpenRaster(input, path, stamp, request, rasterFormat!.Value, ct);

        ct.ThrowIfCancellationRequested();
        if (request.Purpose == ImportPurpose.Edit && result is ImportedDocument imported)
        {
            result = imported with { OpeningFileId = FileObjectId.ReadHandle(input.SafeFileHandle) };
        }
        return result;
    }

    // 仅读文件头与目录，不解码任何像素（折叠态状态栏与预览档位选择都只需要原图尺寸）。
    // 失败语义与实际解码保持一致：损坏、超限、16 位 PNG 与扩展名不符都在这里按同样规则拒绝。
    private MetadataImage OpenMetadata(Stream input, string path, FileStamp stamp, TiffKind? tiffKind,
        SKEncodedImageFormat? rasterFormat)
    {
        if (tiffKind is { } kind)
        {
            var metadata = ImageMetadata.ReadTiff(input);
            if (metadata.Width is not int width || metadata.Height is not int height)
                throw new InvalidDataException(DamagedMessage);
            if (width <= 0 || height <= 0 || (long)width * height > limits.MaxPixels)
                throw new InvalidDataException(TooLargeMessage);
            return new MetadataImage(new ImageInfo(width, height, stamp.Length, null))
            {
                IsFtifProject = kind == TiffKind.Lv6
            };
        }

        var format = rasterFormat!.Value;
        if (format == SKEncodedImageFormat.Png && input.Length > 24)
        {
            input.Position = 24;
            bool sixteenBit = input.ReadByte() > 8;
            input.Position = 0;
            if (sixteenBit)
                throw new NotSupportedException(SixteenBitPngMessage(path));
        }

        input.Position = 0;
        using var skStream = new SKManagedStream(input, disposeManagedStream: false);
        using var decoder = SKCodec.Create(skStream);
        if (decoder is null || decoder.EncodedFormat != format)
            throw new InvalidDataException(DamagedMessage);

        var info = decoder.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > limits.MaxPixels)
            throw new InvalidDataException(TooLargeMessage);
        // 与实际解码一致：按 EXIF 方向交换宽高。
        bool swapped = format == SKEncodedImageFormat.Jpeg && (int)decoder.EncodedOrigin >= 5;
        return new MetadataImage(new ImageInfo(swapped ? info.Height : info.Width,
            swapped ? info.Width : info.Height, stamp.Length, null));
    }

    private ImportedImage OpenProject(Stream input, string path, FileStamp stamp, ImportRequest request, CancellationToken ct)
    {
        if (request.Purpose != ImportPurpose.Edit)
        {
            return OpenProjectDisplay(input, stamp, request, ct);
        }

        FtifReadResult result = codec.Read(input, ct);
        if (result.State == FtifState.FlatReadOnly)
            return ReadOnly(path, stamp, result);

        var source = result.BaseImage ?? throw new InvalidDataException("无法读取工程底图。");
        AnnotationTrace trace;
        try
        {
            trace = serializer.Deserialize(result.TraceUtf8, new TraceCanvas(source.Width, source.Height), limits);
        }
        catch (JsonException ex) when (result.Composite is not null && result.State == FtifState.Editable)
        {
            return ReadOnly(path, stamp, result, ex as TraceCompatibilityException);
        }

        catch (TraceCompatibilityException ex) when (ex.Discriminator is not null && result.State == FtifState.RebuildComposite)
        {
            var pixels = RecoverDisplay(result, source, ct);
            return ReadOnly(path, stamp, result with { Composite = pixels }, ex) with
            {
                Notice = ex.Message + " 合成图不可用，已使用替代标注重建只读预览。"
            };
        }

        if (result.Composite is { } composite) request.CaptureComposite?.Invoke(composite);
        bool rebuild = result.State == FtifState.RebuildComposite;
        return new ImportedDocument(Info(source, stamp, trace.Annotations.Count), path, source, trace.Annotations,
            NormalizeDpi(result.Dpi), false, rebuild, true, trace.Header)
        {
            OpeningStamp = stamp,
            OpeningTrace = result.TraceUtf8,
            Warnings = result.Warnings,
            Notice = rebuild ? Strings.EditorWindow_CompositeRebuilt : null
        };
    }

    private PixelBuffer RecoverDisplay(FtifReadResult result, PixelBuffer source, CancellationToken ct)
    {
        var display = TraceFallbacks.ReadForDisplay(result.TraceUtf8, new TraceCanvas(source.Width, source.Height),
            serializer, limits);
        ct.ThrowIfCancellationRequested();
        return Avalonia.Threading.Dispatcher.UIThread.Invoke(() => BatchDocument.Render(source, display.Annotations, ct));
    }

    private DisplayImage OpenProjectDisplay(Stream input, FileStamp stamp, ImportRequest request, CancellationToken ct)
    {
        TiffImageMetadata metadata = ImageMetadata.ReadTiff(input);
        input.Position = 0;
        bool isPreview = request.Purpose == ImportPurpose.Preview;
        int targetEdge = RequestedEdge(request) ?? int.MaxValue;
        if (metadata.Width is int sourceWidth && metadata.Height is int sourceHeight)
            targetEdge = Math.Min(targetEdge, Math.Max(sourceWidth, sourceHeight));
        bool preferComposite = isPreview || targetEdge > DefaultThumbnailEdge;
        PixelBuffer? pixels = preferComposite ? null : codec.TryReadThumbnail(input, ct);
        int? annotationCount = null;
        string? notice = null;
        bool recoveredFromSource = false;
        if (pixels is null)
        {
            input.Position = 0;
            try
            {
                pixels = codec.ReadComposite(input, ct);
            }
            catch (FtifException compositeError) when (compositeError.Code != FtifError.IoFailure)
            {
                if (preferComposite)
                {
                    input.Position = 0;
                    pixels = codec.TryReadThumbnail(input, ct);
                    if (isPreview && pixels is not null)
                        notice = Strings.BrowserPreview_ShowingThumbnail;
                }
                if (pixels is null)
                {
                    input.Position = 0;
                    FtifReadResult recovery;
                    try
                    {
                        recovery = codec.Read(input, ct);
                    }
                    catch (FtifException ex) when (ex.Code != FtifError.IoFailure)
                    {
                        throw new InvalidDataException(Strings.BrowserPreview_CompositeUnreadable, ex);
                    }
                    if (recovery.State != FtifState.RebuildComposite || recovery.BaseImage is not { } baseImage)
                        throw new InvalidDataException(Strings.BrowserPreview_CompositeUnreadable, compositeError);
                    try
                    {
                        recoveredFromSource = true;
                        try
                        {
                            var canvas = new TraceCanvas(baseImage.Width, baseImage.Height);
                            annotationCount = serializer.Deserialize(recovery.TraceUtf8, canvas, limits).Annotations.Count;
                            pixels = baseImage;
                            notice = Strings.BrowserPreview_ShowingBaseImage;
                        }
                        catch (TraceCompatibilityException ex) when (ex.Discriminator is not null)
                        {
                            pixels = RecoverDisplay(recovery, baseImage, ct);
                            notice = ex.Message + " 合成图不可用，已使用替代标注重建只读预览。";
                        }
                    }
                    catch (JsonException ex)
                    {
                        throw new InvalidDataException(Strings.BrowserPreview_CompositeAndTraceUnreadable, ex);
                    }
                }
            }
        }

        int width = recoveredFromSource ? pixels.Width : metadata.Width ?? pixels.Width;
        int height = recoveredFromSource ? pixels.Height : metadata.Height ?? pixels.Height;
        if (isPreview && !recoveredFromSource)
            annotationCount = TryReadAnnotationCount(input, new TraceCanvas(width, height), ct);
        var info = new ImageInfo(width, height, stamp.Length, isPreview ? annotationCount : null);
        return new DisplayImage(info, Fit(pixels, request, ct))
        {
            IsFtifProject = true,
            Notice = notice
        };
    }

    private int? TryReadAnnotationCount(Stream input, TraceCanvas canvas, CancellationToken ct)
    {
        input.Position = 0;
        var trace = codec.TryReadTrace(input, ct);
        if (trace.IsEmpty)
            return null;

        try
        {
            return serializer.Deserialize(trace, canvas, limits).Annotations.Count;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ImportedDocument ReadOnly(string path, FileStamp stamp, FtifReadResult result,
        TraceCompatibilityException? compatibility = null)
    {
        var flat = result.Composite ?? throw new InvalidDataException("无法读取完整的工程或合成图。");
        string notice = compatibility?.Message ?? (result.UnsupportedContainerVersion switch
        {
            { } version when version > FtifReader.CurrentVersion => string.Format(
                Strings.EditorWindow_ReadOnlyFutureContainerVersion, version, FtifReader.CurrentVersion),
            { } version => string.Format(Strings.EditorWindow_ReadOnlyContainerVersion,
                version, FtifReader.CurrentVersion),
            null when result.Warnings.Contains(FtifError.UnsupportedVersion) => Strings.EditorWindow_ReadOnlyUnsupportedVersion,
            _ => Strings.EditorWindow_ReadOnlyDamagedAnnotations
        });
        return new ImportedDocument(Info(flat, stamp, null), path, flat, [], NormalizeDpi(result.Dpi),
            true, false, true, null)
        {
            OpeningStamp = stamp,
            Warnings = result.Warnings,
            TraceCompatibility = compatibility,
            Notice = notice
        };
    }

    private ImportedImage OpenPlainTiff(Stream input, string path, string extension, FileStamp stamp,
        ImportRequest request, CancellationToken ct)
    {
        bool multiPage = ImageMetadata.ReadTiff(input).HasMorePages;
        input.Position = 0;
        // TIFF 方向与分辨率在小库读取第一页时统一归一化。
        PixelBuffer pixels = codec.ReadFirstPage(input, out var dpi, ct);
        const string missingSignature = "未找到工程签名，已按普通 TIFF 打开。";
        const string firstPage = "已导入第一页，其余页面未载入。";
        string? notice = extension == ".ftif" ? missingSignature : null;
        if (multiPage)
            notice = notice is null ? firstPage : notice + Environment.NewLine + firstPage;
        return MakePlainResult(pixels, path, stamp, NormalizeDpi(dpi), request, Info(pixels, stamp, 0), notice, ct);
    }

    /// <summary>按普通图片解码分支读取原尺寸像素（禁止缩放与缩略图回退）。</summary>
    internal static PixelBuffer DecodeOriginalPlainImage(
        Stream input,
        string path,
        FtifLimits limits,
        IFtifCodec codec,
        CancellationToken ct,
        Action<int, int>? validateDimensions = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(codec);

        Span<byte> header = stackalloc byte[HeaderBytes];
        int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        ct.ThrowIfCancellationRequested();

        // 这里不把无签名 .ftif 当普通 TIFF 放行（既有调用方依赖该 Unsupported 边界）；
        // 其他扩展名冒充时与 Open 一致抛 ExtensionMismatchException。
        var (tiffKind, rasterFormat) = IdentifyFormat(input, path, header, bytes, StampOf(input), limits, codec,
            openUnsignedFtifAsPlain: false, ct, validateDimensions);
        if (tiffKind is { } kind)
        {
            TiffImageMetadata metadata = ImageMetadata.ReadTiff(input);
            if (metadata.Width is { } width && metadata.Height is { } height)
                validateDimensions?.Invoke(width, height);
            input.Position = 0;
            PixelBuffer tiffPixels = codec.ReadFirstPage(input, out _, ct);
            validateDimensions?.Invoke(tiffPixels.Width, tiffPixels.Height);
            return tiffPixels;
        }

        return DecodeRaster(input, path, limits, rasterFormat!.Value, maxEdge: null, ct, validateDimensions).Pixels;
    }

    /// <summary>
    /// 按文件头识别实际格式并核对扩展名。<see cref="TiffKind.Lv6"/> 永不报不符（FR-003）；
    /// 普通 TIFF 或 PNG/JPEG/BMP 冒充其他扩展名时，先用轻量容器校验排除损坏、截断与不支持的样本，
    /// 再抛 <see cref="ExtensionMismatchException"/>；无法识别时抛普通 <see cref="NotSupportedException"/>。
    /// 调用方保证流位于起始位置；返回时流已复位。
    /// </summary>
    internal static (TiffKind? Tiff, SKEncodedImageFormat? Raster) IdentifyFormat(
        Stream input,
        string path,
        ReadOnlySpan<byte> header,
        int headerBytes,
        FileStamp stamp,
        FtifLimits limits,
        IFtifCodec codec,
        bool openUnsignedFtifAsPlain,
        CancellationToken ct,
        Action<int, int>? validateDimensions = null)
    {
        ct.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(path).ToLowerInvariant();
        ReadOnlySpan<byte> bytes = header[..headerBytes];

        if (headerBytes >= 4 && IsTiffHeader(header))
        {
            TiffKind kind = codec.Probe(input);
            input.Position = 0;
            if (kind == TiffKind.Lv6 || extension is ".tif" or ".tiff")
                return (kind, null);
            if (extension == ".ftif")
            {
                if (openUnsignedFtifAsPlain)
                    return (kind, null);
                throw Unsupported(path);
            }

            // 冒充其他扩展名的普通 TIFF：必须通过受上限约束的实际首帧读取，才建议更名，
            // 避免把缺失像素条带、超限或损坏的 TIFF 误导为“改名就能打开”。
            TiffImageMetadata metadata;
            try
            {
                metadata = ImageMetadata.ReadTiff(input);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                or InvalidOperationException or FtifException)
            {
                throw Unsupported(path);
            }

            if (metadata.Width is not (> 0 and int width) || metadata.Height is not (> 0 and int height))
                throw Unsupported(path);
            if ((long)width * height > limits.MaxPixels)
                throw new InvalidDataException(TooLargeMessage);
            validateDimensions?.Invoke(width, height);

            input.Position = 0;
            try
            {
                _ = codec.ReadFirstPage(input, out _, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                or InvalidOperationException or FtifException)
            {
                throw new InvalidDataException(DamagedMessage, ex);
            }

            input.Position = 0;
            throw Mismatch(path, extension, "TIF", ".tif", stamp, input);
        }

        if (DetectRaster(bytes) is not { } format)
            throw Unsupported(path, RecognizedForeignFormat(bytes));

        bool sameFamily = format switch
        {
            SKEncodedImageFormat.Png => extension == ".png",
            SKEncodedImageFormat.Jpeg => extension is ".jpg" or ".jpeg",
            _ => extension == ".bmp"
        };
        if (sameFamily)
            return (null, format);

        ValidateDisguisedRaster(input, path, limits, format, ct, validateDimensions);
        throw Mismatch(path, extension, DetectedName(format), SuggestedExtension(format), stamp, input);
    }

    private static void ValidateDisguisedRaster(Stream input, string path, FtifLimits limits,
        SKEncodedImageFormat format, CancellationToken ct, Action<int, int>? validateDimensions = null)
    {
        if (format == SKEncodedImageFormat.Png && input.Length > 24)
        {
            input.Position = 24;
            bool sixteenBit = input.ReadByte() > 8;
            input.Position = 0;
            if (sixteenBit)
                throw new NotSupportedException(SixteenBitPngMessage(path));
        }

        string? failure = null;
        using (var skStream = new SKManagedStream(input, disposeManagedStream: false))
        using (var decoder = SKCodec.Create(skStream))
        {
            if (decoder is null || decoder.EncodedFormat != format)
            {
                failure = DamagedMessage;
            }
            else if (decoder.Info.Width <= 0 || decoder.Info.Height <= 0
                || (long)decoder.Info.Width * decoder.Info.Height > limits.MaxPixels)
            {
                failure = TooLargeMessage;
            }
            else
            {
                var info = decoder.Info;
                validateDimensions?.Invoke(info.Width, info.Height);
                var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888,
                    info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
                using var bitmap = new SKBitmap(decodeInfo);
                ct.ThrowIfCancellationRequested();
                if (bitmap.GetPixels() == 0
                    || decoder.GetPixels(decodeInfo, bitmap.GetPixels(), bitmap.RowBytes, new SKCodecOptions(0))
                        != SKCodecResult.Success)
                {
                    failure = DamagedMessage;
                }
            }
        }

        input.Position = 0;
        if (failure is not null)
            throw new InvalidDataException(failure);
    }

    private static ExtensionMismatchException Mismatch(string path, string extension, string detected,
        string suggested, FileStamp stamp, Stream input)
    {
        FileObjectId? fileId = input is FileStream file ? FileObjectId.ReadHandle(file.SafeFileHandle) : null;
        FileObjectId? directoryId = Path.GetDirectoryName(path) is { Length: > 0 } dir ? FileObjectId.Read(dir) : null;
        return new(path, extension, detected, suggested, stamp, fileId, directoryId);
    }

    private static FileStamp StampOf(Stream input) => input is FileStream file
        ? new FileStamp(file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle))
        : new FileStamp(input.Length, default);

    private static string DetectedName(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Png => "PNG",
        SKEncodedImageFormat.Jpeg => "JPG",
        _ => "BMP"
    };

    private static string SuggestedExtension(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Png => ".png",
        SKEncodedImageFormat.Jpeg => ".jpg",
        _ => ".bmp"
    };

    /// <summary>识别出但不支持的常见容器：只报告格式名，不提供更名。</summary>
    private static string? RecognizedForeignFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
            return "GIF";
        if (bytes.StartsWith("%PDF"u8))
            return "PDF";
        if (bytes.Length >= 4 && bytes.StartsWith("PK\x03\x04"u8))
            return "ZIP";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
            return "WebP";
        if (bytes.Length >= 12 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            ReadOnlySpan<byte> brand = bytes.Slice(8, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8))
                return "AVIF";
            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8)
                || brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("hevx"u8)
                || brand.SequenceEqual("heim"u8) || brand.SequenceEqual("heis"u8)
                || brand.SequenceEqual("hevm"u8) || brand.SequenceEqual("hevs"u8)
                || brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8))
                return "HEIC/HEIF";
        }

        return null;
    }

    private ImportedImage OpenRaster(Stream input, string path, FileStamp stamp, ImportRequest request,
        SKEncodedImageFormat format, CancellationToken ct)
    {
        var (pixels, dpi, details) = DecodeRaster(input, path, limits, format, RequestedEdge(request), ct);
        var info = new ImageInfo(details.Width, details.Height, stamp.Length, 0);
        return MakePlainResult(pixels, path, stamp, dpi, request, info, null, ct);
    }

    private static (PixelBuffer Pixels, Dpi Dpi, (int Width, int Height) Details) DecodeRaster(
        Stream input,
        string path,
        FtifLimits limits,
        SKEncodedImageFormat format,
        int? maxEdge,
        CancellationToken ct,
        Action<int, int>? validateDimensions = null)
    {
        if (format == SKEncodedImageFormat.Png && input.Length > 24)
        {
            input.Position = 24;
            bool sixteenBit = input.ReadByte() > 8;
            input.Position = 0;
            if (sixteenBit)
                throw new NotSupportedException(SixteenBitPngMessage(path));
        }

        Dpi dpi = NormalizeDpi(ImageMetadata.ReadRasterDpi(input, format, ct));
        input.Position = 0;
        using var skStream = new SKManagedStream(input, disposeManagedStream: false);
        using var decoder = SKCodec.Create(skStream);
        if (decoder is null || decoder.EncodedFormat != format)
            throw new InvalidDataException(DamagedMessage);

        var info = decoder.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > limits.MaxPixels)
            throw new InvalidDataException(TooLargeMessage);

        validateDimensions?.Invoke(info.Width, info.Height);

        var origin = format == SKEncodedImageFormat.Jpeg ? decoder.EncodedOrigin : SKEncodedOrigin.TopLeft;
        bool swapped = (int)origin >= 5;
        if (swapped)
            dpi = new Dpi(dpi.Y, dpi.X);
        var details = (Width: swapped ? info.Height : info.Width, Height: swapped ? info.Width : info.Height);

        // 带尺寸上限的读取（缩略图与分级预览）先让编解码器按自身支持的档位少解像素，再由 Fit 精确缩到目标。
        if (maxEdge is { } edge)
        {
            int longest = Math.Max(info.Width, info.Height);
            if (longest > edge)
            {
                var scaled = decoder.GetScaledDimensions((float)edge / longest);
                if (scaled.Width > 0 && scaled.Height > 0)
                    info = info.WithSize(scaled.Width, scaled.Height);
            }
        }

        var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888,
            info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(decodeInfo);
        ct.ThrowIfCancellationRequested();
        if (bitmap.GetPixels() == 0 ||
            decoder.GetPixels(decodeInfo, bitmap.GetPixels(), bitmap.RowBytes, new SKCodecOptions(0)) != SKCodecResult.Success)
            throw new InvalidDataException("图像数据损坏或不完整。");

        var pixels = PixelBridge.FromBitmap(bitmap, origin: origin, ct: ct);
        return (pixels, dpi, details);
    }

    private static ImportedImage MakePlainResult(PixelBuffer pixels, string path, FileStamp stamp,
        Dpi dpi, ImportRequest request, ImageInfo info, string? notice, CancellationToken ct)
    {
        if (request.Purpose != ImportPurpose.Edit)
            return new DisplayImage(info, Fit(pixels, request, ct));
        return new ImportedDocument(info, path, pixels, [], dpi, false, false, false, null)
        {
            OpeningStamp = stamp,
            Notice = notice
        };
    }

    private static PixelBuffer Fit(PixelBuffer pixels, ImportRequest request, CancellationToken ct)
    {
        if (RequestedEdge(request) is not int edge)
            return pixels;

        return request.Purpose == ImportPurpose.Thumbnail
            ? PixelBridge.ResizeThumbnail(pixels, edge, ct) : PixelBridge.Resize(pixels, edge, ct);
    }

    private static int? RequestedEdge(ImportRequest request) =>
        request.MaxEdge ?? (request.Purpose == ImportPurpose.Thumbnail ? DefaultThumbnailEdge : null);

    private static ImageInfo Info(PixelBuffer pixels, FileStamp stamp, int? annotations) =>
        new(pixels.Width, pixels.Height, stamp.Length, annotations);

    internal static bool IsTiffHeader(ReadOnlySpan<byte> header) =>
        header[..2].SequenceEqual("II"u8) && BinaryPrimitives.ReadUInt16LittleEndian(header[2..]) is 42 or 43 ||
        header[..2].SequenceEqual("MM"u8) && BinaryPrimitives.ReadUInt16BigEndian(header[2..]) is 42 or 43;

    internal static bool HasRasterSignature(ReadOnlySpan<byte> bytes) => DetectRaster(bytes) is not null;

    private static SKEncodedImageFormat? DetectRaster(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]))
            return SKEncodedImageFormat.Png;
        if (bytes.StartsWith((ReadOnlySpan<byte>)[255, 216, 255]))
            return SKEncodedImageFormat.Jpeg;
        if (bytes.StartsWith("BM"u8))
            return SKEncodedImageFormat.Bmp;
        return null;
    }

    private const int HeaderBytes = 16;
    private const string DamagedMessage = "图像数据损坏或不完整。";
    private const string TooLargeMessage = "图像超过允许的大小。";

    private static string SixteenBitPngMessage(string path) =>
        $"“{Path.GetFileName(path)}”使用超过 8 位的 PNG 样本。请先转换为支持的 8 位图像。";

    private static NotSupportedException Unsupported(string path, string? detectedFormat = null) =>
        detectedFormat is null
            ? new NotSupportedException($"无法打开“{path}”。支持的格式为 FTIF、TIFF、JPG、PNG 和 BMP。")
            : new NotSupportedException(ImportMessageFormats.Format(ImportMessageFormats.UnsupportedDetectedFormat, path, detectedFormat));

    internal static Dpi NormalizeDpi(Dpi dpi) => new(ValidDpi(dpi.X), ValidDpi(dpi.Y));

    private static double ValidDpi(double value) => double.IsFinite(value) && value > 0 ? value : 96;
}
