using System.Security.Cryptography;

namespace Lv6.Remark.Tiff;

/// <summary>以左上角为原点的只读紧凑 RGB 或直通 RGBA 像素行。</summary>
public sealed class PixelBuffer
{
    internal const long MaxPixels = 100_000_000;
    private readonly byte[] _rows;

    public PixelBuffer(int width, int height, PixelLayout layout, ReadOnlyMemory<byte> rows)
    {
        int length = ByteLength(width, height, layout, MaxPixels);
        if (rows.Length != length)
            throw new ArgumentException("像素行长度与画布尺寸不符。", nameof(rows));

        Width = width;
        Height = height;
        Layout = layout;
        Stride = length / height;
        // 防御性复制：调用方此后对原数组的任何改写都到不了这里（I1 底图只读）。
        _rows = rows.ToArray();
        ClearTransparentColors(_rows, height, layout, CancellationToken.None);
    }

    private PixelBuffer(int width, int height, PixelLayout layout, byte[] rows)
    {
        Width = width;
        Height = height;
        Layout = layout;
        Stride = rows.Length / height;
        _rows = rows;
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public PixelLayout Layout { get; }

    public ReadOnlySpan<byte> GetRow(int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return _rows.AsSpan(y * Stride, Stride);
    }

    public string ComputeSha256() => ComputeSha256(CancellationToken.None);

    internal ReadOnlySpan<byte> Rows => _rows;

    /// <summary>
    /// 接管 <paramref name="ownedRows"/> 的所有权而不复制：调用方刚分配、填满且交出后不再读写的紧凑像素行。
    /// 校验与公开构造器一致（尺寸上限、长度匹配、全透明像素颜色清零）；已取消的令牌在改动像素之前抛出，
    /// 规范化过程中逐行响应取消。
    /// </summary>
    internal static PixelBuffer FromOwnedRows(int width, int height, PixelLayout layout, byte[] ownedRows,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ownedRows);
        int length = ByteLength(width, height, layout, MaxPixels);
        if (ownedRows.Length != length)
            throw new ArgumentException("像素行长度与画布尺寸不符。", nameof(ownedRows));

        ct.ThrowIfCancellationRequested();
        ClearTransparentColors(ownedRows, height, layout, ct);
        return TakeRows(width, height, layout, ownedRows);
    }

    // 供编解码器使用：数组尺寸已按目录校验，透明像素已规范化（或布局没有 Alpha 通道），不再重复校验。
    internal static PixelBuffer TakeRows(int width, int height, PixelLayout layout, byte[] rows)
        => new(width, height, layout, rows);

    internal string ComputeSha256(CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int y = 0; y < Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(GetRow(y));
        }

        return FormatHash(hash.GetHashAndReset());
    }

    internal static string HashBytes(ReadOnlySpan<byte> bytes) => FormatHash(SHA256.HashData(bytes));

    // 供逐条带的流式摘要使用，保证与整幅摘要的格式一致。
    internal static string FormatHash(ReadOnlySpan<byte> hash) => "sha256:" + Convert.ToHexStringLower(hash);

    internal static int ByteLength(int width, int height, PixelLayout layout, long limit)
    {
        if (width <= 0 || height <= 0)
            throw new FtifException(FtifError.UnsupportedPixels, "图像尺寸必须为正数。");

        long pixels = checked((long)width * height);
        if (pixels > Math.Min(limit, MaxPixels))
            throw new FtifException(FtifError.LimitExceeded, "图像或轨迹超过允许的大小。");

        return checked((int)(pixels * Channels(layout)));
    }

    internal static int Channels(PixelLayout layout) => layout switch
    {
        PixelLayout.Rgb24 => 3,
        PixelLayout.Rgba32Straight => 4,
        _ => throw new FtifException(FtifError.UnsupportedPixels, "像素通道布局不受支持。")
    };

    private static void ClearTransparentColors(Span<byte> rows, int height, PixelLayout layout, CancellationToken ct)
    {
        if (layout != PixelLayout.Rgba32Straight)
            return;

        int stride = rows.Length / height;
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows.Slice(y * stride, stride);
            for (int i = 3; i < row.Length; i += 4)
            {
                if (row[i] == 0)
                    row.Slice(i - 3, 3).Clear();
            }
        }
    }
}
