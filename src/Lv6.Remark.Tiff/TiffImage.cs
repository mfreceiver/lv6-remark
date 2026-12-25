using System.Security.Cryptography;
using BitMiracle.LibTiff.Classic;

namespace Lv6.Remark.Tiff;

internal sealed class TiffImage
{
    internal const int MaxBlockBytes = 64 << 20;
    internal const int MaxBlocks = 1_000_000;
    private static readonly HashSet<ushort> CodecTags =
    [
        256, 257, 258, 259, 262, 266, 273, 277, 278, 279, 284, 317, 320, 322, 323, 324, 325, 338, 339, 347
    ];

    private readonly TiffDirectory _directory;
    private readonly TiffEntry[] _codecFields;
    private readonly int _samples;
    private readonly int _packedSamples;
    private readonly int _photometric;
    private readonly int _orientation;
    private readonly int _alpha;
    private readonly int _blockWidth;
    private readonly int _blockHeight;
    private readonly int _blocksAcross;
    private readonly int _blocksPerPlane;
    private readonly int _length;
    private readonly byte[]? _palette;

    private bool Tiled { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal PixelLayout Layout { get; }
    internal Dpi Dpi { get; }
    internal IReadOnlyList<TiffRange> Storage { get; }

    internal TiffImage(TiffDirectory directory, FtifLimits limits, bool project,
        IReadOnlyList<TiffRange> otherDirectories, CancellationToken ct)
    {
        _directory = directory;
        Width = Dimension(directory.Scalar(256));
        Height = Dimension(directory.Scalar(257));
        PixelBuffer.ByteLength(Width, Height, PixelLayout.Rgb24, limits.MaxPixels);

        _samples = Small(directory.Scalar(277, 1));
        _photometric = Small(directory.Scalar(262));
        int colors = _photometric switch
        {
            0 or 1 or 3 => 1,
            2 => 3,
            _ => throw Unsupported($"TIFF 光度类型 {_photometric}")
        };
        bool hasAlpha = _samples == colors + 1 && _photometric != 3;
        if (_samples != colors && !hasAlpha)
            throw Unsupported("不支持的 TIFF 样本数");

        if (!directory.Entries.TryGetValue(258, out var bits))
            throw Unsupported("1 位 TIFF 图像");
        bits.Require(3, (ulong)_samples);
        for (int i = 0; i < _samples; i++)
        {
            ulong depth = bits.Unsigned((ulong)i);
            if (depth != 8)
                throw Unsupported($"{depth} 位 TIFF 图像");
        }

        if (directory.Entries.TryGetValue(339, out var sampleFormat))
        {
            sampleFormat.Require(3, (ulong)_samples);
            for (int i = 0; i < _samples; i++)
            {
                if (sampleFormat.Unsigned((ulong)i) != 1)
                    throw Unsupported("非无符号整数样本");
            }
        }

        if (hasAlpha)
        {
            var extra = directory.Require(338);
            extra.Require(3, 1);
            _alpha = Small(extra.Unsigned(0));
            if (_alpha is not (0 or 1 or 2))
                throw Unsupported($"TIFF 额外样本含义 {_alpha}");
        }
        else if (directory.Entries.ContainsKey(338))
        {
            throw Unsupported("不支持的 TIFF 额外样本");
        }

        // 含义未指定的额外样本（Photoshop 的选区通道等）照主流看图库丢弃，按不透明导入。
        bool discardExtra = hasAlpha && _alpha == 0;
        Layout = hasAlpha && !discardExtra ? PixelLayout.Rgba32Straight : PixelLayout.Rgb24;
        _length = PixelBuffer.ByteLength(Width, Height, Layout, limits.MaxPixels);

        int planar = Small(directory.Scalar(284, 1));
        int compression = Small(directory.Scalar(259, 1));
        int predictor = Small(directory.Scalar(317, 1));
        int fill = Small(directory.Scalar(266, 1));
        _orientation = Small(directory.Scalar(274, 1));
        if (planar is not (1 or 2) || _orientation is < 1 or > 8 || fill is not (1 or 2))
            throw Unsupported("无效的 TIFF 平面、方向或位填充格式");

        if (compression is not (1 or 5 or 7 or 8 or 32773 or 32946))
            throw Unsupported($"TIFF 压缩方式 {compression}");

        Dpi = ReadDpi(directory, _orientation);
        _packedSamples = planar == 1 ? _samples : 1;
        Tiled = directory.Entries.ContainsKey(324) || directory.Entries.ContainsKey(325);
        if (directory.Scalar(32997, 1) != 1 || directory.Scalar(32998, 1) != 1)
            throw Unsupported("多层 TIFF 深度");

        if (Tiled && (directory.Entries.ContainsKey(273) || directory.Entries.ContainsKey(279)))
            throw TiffFile.Invalid("TIFF 目录同时包含条带与瓦片。");

        if (project && (_photometric != 2 || planar != 1 || compression != 5 || predictor != 2
            || fill != 1 || _orientation != 1 || _alpha == 1 || discardExtra || Tiled))
            throw Unsupported("工程像素格式与 v1 约定不符");

        if (_photometric == 3)
        {
            var palette = directory.Require(320);
            palette.Require(3, 768);
            byte[] raw = palette.Bytes(1536);
            _palette = new byte[768];
            for (int i = 0; i < _palette.Length; i++)
                _palette[i] = (byte)((directory.File.U16(raw.AsSpan(i * 2)) + 128) / 257);
        }

        if (directory.Entries.TryGetValue(347, out var jpegTables))
        {
            if (compression != 7 || jpegTables.Type != 7)
                throw TiffFile.Invalid("TIFF JPEG 表与压缩方式不符。");
            if (jpegTables.Count > (ulong)Math.Min(limits.MaxStripBytes, MaxBlockBytes))
                throw new FtifException(FtifError.LimitExceeded, "TIFF JPEG 表超限。");
        }

        _blockWidth = Tiled ? Dimension(directory.Scalar(322)) : Width;
        _blockHeight = Tiled ? Dimension(directory.Scalar(323))
            : Dimension(Math.Min((ulong)Height, directory.Scalar(278, uint.MaxValue)));
        if (Tiled && (_blockWidth % 16 != 0 || _blockHeight % 16 != 0))
            throw TiffFile.Invalid("TIFF 瓦片宽高必须为 16 的倍数。");

        int maxBlock = Math.Min(limits.MaxStripBytes, MaxBlockBytes);
        long blockPixels = checked((long)_blockWidth * _blockHeight);
        if (blockPixels > maxBlock / _packedSamples)
            throw new FtifException(FtifError.LimitExceeded, "TIFF 条带或瓦片的解压长度超限。");

        _blocksAcross = CountBlocks(Width, _blockWidth);
        long perPlane = checked((long)_blocksAcross * CountBlocks(Height, _blockHeight));
        long blockCount = checked(perPlane * (_samples / _packedSamples));
        if (blockCount > MaxBlocks)
            throw new FtifException(FtifError.LimitExceeded, "TIFF 条带或瓦片数量超限。");

        _blocksPerPlane = (int)perPlane;
        var offsets = directory.Require(Tiled ? (ushort)324 : (ushort)273);
        var counts = directory.Require(Tiled ? (ushort)325 : (ushort)279);
        ValidateBlockTable(offsets, blockCount);
        ValidateBlockTable(counts, blockCount);
        _codecFields = directory.Entries.Values.Where(entry => CodecTags.Contains(entry.Tag)
            && (entry.Tag != 320 || _palette is not null)
            && (entry.Tag is not (322 or 323) || Tiled)).ToArray();
        var storage = new List<TiffRange>((int)blockCount + _codecFields.Length);
        foreach (var entry in _codecFields)
        {
            if (entry.ExternalRange() is { } range)
                storage.Add(range);
        }

        byte[] rawOffsets = offsets.Bytes(MaxBlocks * 8);
        byte[] rawCounts = counts.Bytes(MaxBlocks * 8);
        int offsetSize = offsets.UnsignedSize;
        int countSize = counts.UnsignedSize;
        for (int i = 0; i < blockCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            long offset = TiffFile.ToOffset(offsets.ReadUnsigned(rawOffsets.AsSpan(i * offsetSize)));
            ulong count = counts.ReadUnsigned(rawCounts.AsSpan(i * countSize));
            if (count > (ulong)maxBlock)
                throw new FtifException(FtifError.LimitExceeded, "TIFF 条带或瓦片的压缩长度超限。");

            if (count == 0)
                throw TiffFile.Invalid("TIFF 条带或瓦片无数据。");

            directory.File.CheckRange(offset, (long)count);
            storage.Add(new TiffRange(offset, (long)count));
        }

        ValidateDisjoint(storage.Concat(otherDirectories).Append(directory.Range));
        Storage = storage;
    }

    internal PixelBuffer Decode(bool project, CancellationToken ct)
    {
        var adapter = TiffCodec.ForImage(_directory, _codecFields, ct);
        var tiff = adapter.Open();
        using (tiff)
        {
            adapter.Check(tiff.SetSubDirectory(_directory.Range.Start), "无法读取 TIFF 图像目录。");
            int blocks = _blocksPerPlane * (_samples / _packedSamples);
            adapter.Check((Tiled ? tiff.NumberOfTiles() : tiff.NumberOfStrips()) == blocks,
                "TIFF 编解码器的条带或瓦片数与目录不符。");

            var rows = new byte[_length];
            var scratch = new byte[checked(_blockWidth * _blockHeight * _packedSamples)];
            int outputWidth = _orientation >= 5 ? Height : Width;
            int outputHeight = _orientation >= 5 ? Width : Height;
            for (int block = 0; block < blocks; block++)
            {
                ct.ThrowIfCancellationRequested();
                int index = block % _blocksPerPlane;
                int x = index % _blocksAcross * _blockWidth;
                int y = index / _blocksAcross * _blockHeight;
                int validHeight = Math.Min(Height - y, _blockHeight);
                int bytes = Tiled ? scratch.Length : validHeight * _blockWidth * _packedSamples;
                int read = Tiled ? tiff.ReadEncodedTile(block, scratch, 0, bytes)
                    : tiff.ReadEncodedStrip(block, scratch, 0, bytes);
                adapter.Check(read == bytes, "TIFF 条带或瓦片解码长度不符。");
                CopyBlock(rows, scratch, outputWidth, x, y, validHeight, block / _blocksPerPlane, ct);
            }

            if (_alpha != 0)
                NormalizeAlpha(rows, outputWidth, project, ct);

            return PixelBuffer.TakeRows(outputWidth, outputHeight, Layout, rows);
        }
    }

    /// <summary>
    /// 计算解码后规范像素的 SHA-256，与 <see cref="Decode"/> 返回值的摘要一致。
    /// 条带完整成行、方向为左上且样本交错时每条带解码后即规范化并计入摘要，只保留一条带的像素；
    /// 其余布局退回整幅解码后计算。
    /// </summary>
    internal TiffPageDigest Digest(CancellationToken ct)
    {
        int outputWidth = _orientation >= 5 ? Height : Width;
        int outputHeight = _orientation >= 5 ? Width : Height;
        bool streams = !Tiled && _orientation == 1 && _packedSamples == _samples;
        return new(outputWidth, outputHeight, Layout, streams ? HashStrips(ct) : Decode(false, ct).ComputeSha256(ct));
    }

    private string HashStrips(CancellationToken ct)
    {
        var adapter = TiffCodec.ForImage(_directory, _codecFields, ct);
        using var tiff = adapter.Open();
        adapter.Check(tiff.SetSubDirectory(_directory.Range.Start), "无法读取 TIFF 图像目录。");
        adapter.Check(tiff.NumberOfStrips() == _blocksPerPlane, "TIFF 编解码器的条带或瓦片数与目录不符。");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int channels = PixelBuffer.Channels(Layout);
        var scratch = new byte[checked(_blockWidth * _blockHeight * _packedSamples)];
        var strip = new byte[checked(_blockHeight * Width * channels)];
        for (int i = 0, y = 0; i < _blocksPerPlane; i++, y += _blockHeight)
        {
            ct.ThrowIfCancellationRequested();
            int rows = Math.Min(Height - y, _blockHeight);
            int bytes = rows * _blockWidth * _packedSamples;
            adapter.Check(tiff.ReadEncodedStrip(i, scratch, 0, bytes) == bytes, "TIFF 条带或瓦片解码长度不符。");

            // 与 Decode 相同的逐块规范化，只是落在从第 0 行起的条带缓冲上。
            CopyBlock(strip, scratch, Width, 0, 0, rows, 0, ct);
            var canonical = strip.AsSpan(0, rows * Width * channels);
            if (_alpha != 0)
                NormalizeAlpha(canonical, Width, false, ct);
            hash.AppendData(canonical);
        }

        return PixelBuffer.FormatHash(hash.GetHashAndReset());
    }

    private void CopyBlock(Span<byte> rows, ReadOnlySpan<byte> raw, int outputWidth, int x0, int y0,
        int height, int plane, CancellationToken ct)
    {
        int channels = PixelBuffer.Channels(Layout);
        int width = Math.Min(_blockWidth, Width - x0);
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var source = raw.Slice(y * _blockWidth * _packedSamples, width * _packedSamples);
            if (_orientation == 1 && _photometric == 2 && _packedSamples == _samples && channels == _samples)
            {
                source.CopyTo(rows.Slice(((y + y0) * outputWidth + x0) * channels));
                continue;
            }

            for (int x = 0; x < width; x++)
            {
                var (dx, dy) = Oriented(x + x0, y + y0);
                var pixel = rows.Slice((dy * outputWidth + dx) * channels, channels);
                var input = source.Slice(x * _packedSamples, _packedSamples);
                WritePixel(input, pixel, plane);
            }
        }
    }

    private void WritePixel(ReadOnlySpan<byte> input, Span<byte> pixel, int plane)
    {
        if (_photometric == 2)
        {
            // 交错的 4 个样本只拷前 3 个；平面分离时被丢弃的平面落在 channels 之外，不写。
            input[..Math.Min(input.Length, pixel.Length - plane)].CopyTo(pixel[plane..]);
            return;
        }

        byte gray = input[0];
        if (_palette is not null)
        {
            pixel[0] = _palette[gray];
            pixel[1] = _palette[256 + gray];
            pixel[2] = _palette[512 + gray];
        }
        else if (plane == 1)
        {
            // 平面分离时第 1 个平面是额外样本：含义 1／2 时写 alpha；含义未指定（338=0）时被丢弃，不能盖掉灰度像素。
            if (_alpha != 0)
                pixel[3] = gray;
        }
        else
        {
            pixel[..3].Fill(_photometric == 0 ? (byte)(255 - gray) : gray);
            if (input.Length == 2 && _alpha != 0)
                pixel[3] = input[1];
        }
    }

    private (int X, int Y) Oriented(int x, int y) => _orientation switch
    {
        2 => (Width - 1 - x, y),
        3 => (Width - 1 - x, Height - 1 - y),
        4 => (x, Height - 1 - y),
        5 => (y, x),
        6 => (Height - 1 - y, x),
        7 => (Height - 1 - y, Width - 1 - x),
        8 => (y, Width - 1 - x),
        _ => (x, y)
    };

    private void NormalizeAlpha(Span<byte> rows, int width, bool project, CancellationToken ct)
    {
        int stride = width * 4;
        for (int y = 0; y < rows.Length; y += stride)
        {
            ct.ThrowIfCancellationRequested();
            var row = rows.Slice(y, stride);
            for (int i = 0; i < row.Length; i += 4)
            {
                int alpha = row[i + 3];
                if (alpha == 0)
                {
                    if (project && (row[i] | row[i + 1] | row[i + 2]) != 0)
                        throw Unsupported("工程的全透明像素包含隐藏颜色");

                    row.Slice(i, 3).Clear();
                }
                else if (_alpha == 1 && alpha != 255)
                {
                    for (int c = i; c < i + 3; c++)
                        row[c] = (byte)Math.Min(255, (row[c] * 255 + alpha / 2) / alpha);
                }
            }
        }
    }

    internal bool ProjectsTag(ushort tag) => Array.Exists(_codecFields, entry => entry.Tag == tag);

    internal static void ValidateDisjoint(IEnumerable<TiffRange> ranges)
    {
        if (!AreDisjoint(ranges))
            throw TiffFile.Invalid("TIFF 目录、标签或像素数据的偏移重叠。");
    }

    internal static bool AreDisjoint(IEnumerable<TiffRange> ranges)
    {
        long end = 0;
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (range.Start < end)
                return false;

            end = range.End;
        }

        return true;
    }

    private static void ValidateBlockTable(TiffEntry entry, long blocks)
    {
        if (entry.Count != (ulong)blocks || entry.Type is not (3 or 4 or 16))
            throw TiffFile.Invalid($"TIFF 条带或瓦片表 {entry.Tag} 的类型或数量无效。");
    }

    private static Dpi ReadDpi(TiffDirectory directory, int orientation)
    {
        ulong unit = directory.Scalar(296, 2);
        double scale = unit switch { 2 => 1, 3 => 2.54, _ => 0 };
        var dpi = TiffCodec.NormalizeDpi(new Dpi(
            Resolution(directory, 282) * scale, Resolution(directory, 283) * scale));
        return orientation >= 5 ? new Dpi(dpi.Y, dpi.X) : dpi;
    }

    private static double Resolution(TiffDirectory directory, ushort tag)
    {
        if (!directory.Entries.TryGetValue(tag, out var entry))
            return 0;

        entry.Require(5, 1);
        var value = entry.Bytes(8);
        return (double)directory.File.U32(value) / directory.File.U32(value.AsSpan(4));
    }

    private static int CountBlocks(int size, int block) => (size - 1) / block + 1;

    private static int Dimension(ulong value) => value <= int.MaxValue && value != 0 ? (int)value
        : throw new FtifException(FtifError.LimitExceeded, "TIFF 图像或条带尺寸超限。");

    private static int Small(ulong value) => value <= ushort.MaxValue ? (int)value
        : throw Unsupported($"TIFF 像素字段值 {value}");

    private static FtifException Unsupported(string type) =>
        new(FtifError.UnsupportedPixels, $"不支持的图像类型（{type}）。请使用 8 位灰度、调色板或 RGB(A) TIFF。");
}
