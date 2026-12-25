using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>读取图片的原始像素尺寸，供浏览器的分辨率角标使用。</summary>
internal static class ImageDimensions
{
    private static readonly Dictionary<string, (long Length, DateTime WriteTimeUtc, int Width, int Height)> Cache =
        new(PathComparerName());

    private static StringComparer PathComparerName() =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>按文件版本缓存地探测宽高；无法识别或文件不可读时返回 null。</summary>
    public static (int Width, int Height)? Probe(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            long length = info.Length;
            var written = info.LastWriteTimeUtc;
            lock (Cache)
            {
                if (Cache.TryGetValue(path, out var cached)
                    && cached.Length == length && cached.WriteTimeUtc == written)
                {
                    return (cached.Width, cached.Height);
                }
            }

            var size = Path.GetExtension(path).ToLowerInvariant() is ".ftif" or ".tif" or ".tiff"
                ? ProbeTiff(path)
                : ProbeRaster(path);
            if (size is { } dims)
            {
                lock (Cache)
                {
                    Cache[path] = (length, written, dims.Width, dims.Height);
                }
            }

            return size;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static (int Width, int Height)? ProbeTiff(string path)
    {
        using var stream = File.OpenRead(path);
        return FtifReader.ProbeSize(stream, new FtifReadOptions(new FtifLimits()));
    }

    private static (int Width, int Height)? ProbeRaster(string path)
    {
        using var codec = SKCodec.Create(path);
        if (codec is null)
        {
            return null;
        }

        var info = codec.Info;
        return info.Width > 0 && info.Height > 0 ? (info.Width, info.Height) : null;
    }
}
