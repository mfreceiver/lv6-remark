using System.Globalization;
using System.Text;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services.Thumbnails;

// 浏览预览按显示需求取有限档位之一（长边物理像素）：需求来自舞台尺寸、缩放比例与 DPI，见 BrowserWindow.EnsurePreviewResolution。
// 只用固定档位而不按需求连续取值，相邻的舞台尺寸、缩放档与窗口宽度才会命中同一把缓存钥匙。
internal sealed class BrowserImageDecoder(IImageImportDispatcher importer)
{
    private static readonly CompositeFormat DiagnosticsThumbnailDecodeFormat = CompositeFormat.Parse(Strings.Diagnostics_ThumbnailDecode);

    /// <summary>原尺寸钥匙：位图不缩放，浏览预览与全屏共用。</summary>
    internal const int PreviewTarget = 0;

    private static readonly TimeSpan ThumbnailDecodeDelay = TimeSpan.FromMilliseconds(40);
    private static readonly SemaphoreSlim ThumbnailSlot = new(1);
    private static readonly SemaphoreSlim PreviewSlot = new(1);

    /// <summary>分级预览的固定档位（长边像素），升序。</summary>
    internal static readonly IReadOnlyList<int> PreviewEdges = [256, 512, 1024, 2048, 4096];

    /// <summary>
    /// 由显示需求（长边物理像素）与原图长边选钥匙。原图不大于需求，或选中的档位已不低于原图长边时取原尺寸
    /// （与全屏共用一份位图，不再多存一份近似图）；否则取不低于需求的最小档位，超出最大档位同样取原尺寸。
    /// </summary>
    internal static int ChoosePreviewEdge(int requiredEdge, int originalLongest)
    {
        if (originalLongest <= requiredEdge)
            return PreviewTarget;
        foreach (int edge in PreviewEdges)
        {
            if (edge >= requiredEdge)
                return edge >= originalLongest ? PreviewTarget : edge;
        }

        return PreviewTarget;
    }

    /// <summary>只读文件头得到的原图尺寸，不解码像素；折叠态状态栏与档位选择都只需要它。</summary>
    internal async Task<ImageInfo> ReadMetadataAsync(string path, CancellationToken ct)
    {
        var image = await importer.OpenAsync(new ImportRequest(path, ImportPurpose.Metadata), ct).ConfigureAwait(false);
        return image.Info;
    }

    internal async Task<DecodedBitmap> DecodeThumbnailAsync(ThumbnailKey key, CancellationToken ct)
    {
        await Task.Delay(ThumbnailDecodeDelay, ct).ConfigureAwait(false);
        return await DecodeAsync(key, ct).ConfigureAwait(false);
    }

    public Task<DecodedBitmap> DecodeAsync(ThumbnailKey key, CancellationToken ct) =>
        DecodeCoreAsync(key, key.TargetEdge == PreviewTarget, ct);

    internal Task<DecodedBitmap> DecodePreviewAsync(ThumbnailKey key, CancellationToken ct) =>
        DecodeCoreAsync(key, true, ct);

    private async Task<DecodedBitmap> DecodeCoreAsync(ThumbnailKey key, bool isPreview, CancellationToken ct)
    {
        var slot = isPreview ? PreviewSlot : ThumbnailSlot;
        await slot.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!isPreview)
                EditorDiagnostics.Report(EditorDiagnosticLevel.Debug, nameof(BrowserImageDecoder),
                    () => string.Format(CultureInfo.CurrentCulture, DiagnosticsThumbnailDecodeFormat, key.TargetEdge),
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), DocumentPath: key.FullPath));

            long started = Stopwatch.GetTimestamp();
            var request = new ImportRequest(key.FullPath, isPreview ? ImportPurpose.Preview : ImportPurpose.Thumbnail,
                isPreview ? (key.TargetEdge == PreviewTarget ? null : key.TargetEdge) : key.TargetEdge);
            var image = (DisplayImage)await importer.OpenAsync(request, ct).ConfigureAwait(false);
            if (!key.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);

            var bitmap = new WriteableBitmap(new PixelSize(image.Pixels.Width, image.Pixels.Height),
                new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            try
            {
                using var buffer = bitmap.Lock();
                if (buffer.Format != PixelFormat.Bgra8888 || buffer.AlphaFormat != AlphaFormat.Premul ||
                    buffer.Size != bitmap.PixelSize || buffer.Address == 0)
                    throw new NotSupportedException("显示缓冲区不支持预乘 BGRA。");
                unsafe
                {
                    PixelBridge.WriteDisplayRows(image.Pixels,
                        new Span<byte>((void*)buffer.Address, checked(buffer.RowBytes * buffer.Size.Height)), buffer.RowBytes, ct);
                }
                if (isPreview)
                {
                    // Debug 级解码耗时：档位、解码尺寸与原图尺寸一并记录，供分级预览的低内存与延迟核对。
                    int longest = Math.Max(image.Info.Width, image.Info.Height);
                    long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    EditorDiagnostics.Report(EditorDiagnosticLevel.Debug, nameof(BrowserImageDecoder),
                        () => string.Format(CultureInfo.CurrentCulture, DiagnosticsThumbnailDecodeFormat, longest),
                        () => new EditorOperationContext(Guid.NewGuid().ToString("N"), DocumentPath: key.FullPath)
                        {
                            Result = $"preview;edge={key.TargetEdge};decoded={image.Pixels.Width}x{image.Pixels.Height};original={image.Info.Width}x{image.Info.Height};elapsed={elapsed}ms"
                        });
                }
                return new DecodedBitmap(bitmap, (long)buffer.RowBytes * buffer.Size.Height,
                    image.Info.Width, image.Info.Height, image.Info.AnnotationCount, image.Notice, image.IsFtifProject);
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        finally
        {
            slot.Release();
        }
    }
}
