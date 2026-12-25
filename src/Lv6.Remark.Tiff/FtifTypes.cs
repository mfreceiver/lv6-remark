namespace Lv6.Remark.Tiff;

/// <summary>规范行的通道布局。</summary>
public enum PixelLayout { Rgb24, Rgba32Straight }

/// <summary>以英寸为单位的水平和垂直分辨率。</summary>
public readonly record struct Dpi(double X, double Y);

/// <summary>绑定同一次保存的画布和三个 SHA-256 值。</summary>
public sealed record Manifest(int V, int[] Canvas, string Base, string Trace, string Composite);

/// <summary>同一修订的成图、底图、缩略图和原始轨迹字节。</summary>
public sealed record FtifDocument(PixelBuffer Composite, PixelBuffer BaseImage, PixelBuffer Thumbnail,
    ReadOnlyMemory<byte> TraceUtf8, Dpi Dpi, string AppVersion);

/// <summary>容器的资源上限，以及供轨迹解释层使用的对象与点数上限。</summary>
public sealed record FtifLimits(long MaxPixels = 100_000_000, int MaxStripBytes = 64 << 20,
    int MaxTraceBytes = 16 << 20, int MaxAnnotations = 5000,
    int MaxPoints = 1_000_000, int MaxCompressedTraceBytes = 17 << 20);

/// <summary>TIFF 首页的尺寸、规范像素布局与规范像素 SHA-256（与 <see cref="PixelBuffer.ComputeSha256"/> 一致）。</summary>
public readonly record struct TiffPageDigest(int Width, int Height, PixelLayout Layout, string Sha256);

/// <summary>TIFF 读取限制。</summary>
public sealed record FtifReadOptions(FtifLimits Limits);

/// <summary>TIFF 写入限制和目标条带大小。</summary>
public sealed record FtifWriteOptions(FtifLimits Limits, int TargetStripBytes = 64 << 10);

/// <summary>定位容器拒绝或恢复原因的错误码。</summary>
public enum FtifError
{
    InvalidHeader, UnsupportedVersion, InvalidDirectory, UnsupportedPixels,
    LimitExceeded, InvalidTrace, HashMismatch, CodecFailure, IoFailure
}

/// <summary>工程清单中具有独立哈希的部件。</summary>
public enum FtifComponent { Composite, BaseImage, Trace }

/// <summary>无法完成 TIFF 读写时返回的结构化错误。</summary>
public sealed class FtifException : IOException
{
    public FtifError Code { get; }

    /// <summary>哈希失配的部件，其他错误为空。</summary>
    public FtifComponent? Component { get; internal init; }

    public FtifException(FtifError code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;
}

/// <summary>成功打开工程后可采用的编辑或显示方式。</summary>
public enum FtifState { Editable, RebuildComposite, FlatReadOnly }

/// <summary>容器校验完成后可用的工程部件与恢复提示。</summary>
public sealed record FtifReadResult(FtifState State, PixelBuffer? BaseImage, PixelBuffer? Composite,
    PixelBuffer? Thumbnail, ReadOnlyMemory<byte> TraceUtf8, Manifest? Manifest,
    Dpi Dpi, string? AppVersion, IReadOnlyList<FtifError> Warnings)
{
    /// <summary>以只读方式打开时检测到的不受支持的容器版本，未知时为空。</summary>
    public ushort? UnsupportedContainerVersion { get; init; }
}

/// <summary>根据文件头与第一页签名识别的容器类型。</summary>
public enum TiffKind { Other, Standard, Lv6 }
