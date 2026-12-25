using System.Buffers.Binary;

namespace Lv6.Remark.Tiff;

internal readonly record struct TiffRange(long Start, long Length)
{
    internal long End => checked(Start + Length);
    internal bool Overlaps(TiffRange other) => Start < other.End && other.Start < End;
}

// 按住调用方流的文件边界。单个目录项的数据延迟验证，以便独立恢复各部件。
internal sealed class TiffFile(Stream input, byte[] header, bool littleEndian, bool big, long firstOffset)
{
    internal Stream Input { get; } = input;
    internal byte[] Header { get; } = header;
    internal bool LittleEndian { get; } = littleEndian;
    internal bool Big { get; } = big;
    internal long FirstOffset { get; } = firstOffset;
    internal long Length { get; } = input.Length;
    internal int CountSize => Big ? 8 : 2;
    internal int OffsetSize => Big ? 8 : 4;
    internal int EntrySize => Big ? 20 : 12;
    internal int ValueIndex => Big ? 12 : 8;

    internal static TiffFile? TryOpen(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead || !input.CanSeek)
            throw new ArgumentException("TIFF 读取需要可定位的可读流。", nameof(input));

        Span<byte> start = stackalloc byte[4];
        if (input.Length < start.Length)
            return null;

        ReadAt(input, 0, start);
        bool little = start[..2].SequenceEqual("II"u8);
        if (!little && !start[..2].SequenceEqual("MM"u8))
            return null;

        ushort magic = ReadU16(start[2..], little);
        if (magic is not (42 or 43))
            return null;

        bool big = magic == 43;
        byte[] header = new byte[big ? 16 : 8];
        if (input.Length < header.Length)
            throw new FtifException(FtifError.InvalidHeader, "TIFF 文件头不完整。");

        ReadAt(input, 0, header);
        if (big && (ReadU16(header.AsSpan(4), little) != 8 || ReadU16(header.AsSpan(6), little) != 0))
            throw new FtifException(FtifError.InvalidHeader, "BigTIFF 文件头的偏移宽度无效。");

        ulong offset = big ? ReadU64(header.AsSpan(8), little) : ReadU32(header.AsSpan(4), little);
        var file = new TiffFile(input, header, little, big, ToOffset(offset));
        file.CheckRange(file.FirstOffset, file.CountSize);
        return file;
    }

    internal static TiffFile Open(Stream input) => TryOpen(input)
        ?? throw new FtifException(FtifError.InvalidHeader, "无法识别 TIFF 文件头。");

    internal TiffDirectory ReadDirectory(long offset)
    {
        Span<byte> countBytes = stackalloc byte[8];
        Read(offset, countBytes[..CountSize]);
        ulong count = Big ? U64(countBytes) : U16(countBytes);
        if (count > ushort.MaxValue)
            throw new FtifException(FtifError.LimitExceeded, "TIFF 目录项数量超限。");

        if (count == 0)
            throw Invalid("TIFF 目录为空。");

        int entriesLength = checked((int)count * EntrySize);
        int remainder = entriesLength + OffsetSize;
        CheckRange(offset, CountSize + remainder);
        var bytes = new byte[remainder];
        Read(offset + CountSize, bytes);

        var entries = new Dictionary<ushort, TiffEntry>((int)count);
        for (int i = 0; i < entriesLength; i += EntrySize)
        {
            var raw = bytes.AsMemory(i, EntrySize);
            ushort tag = U16(raw.Span);
            var entry = new TiffEntry(this, raw);
            if (!entries.TryAdd(tag, entry))
                entries[tag] = entry with { Duplicate = true };
        }

        // 普通 TIFF 仅读第一页。只有工程结构校验需要解释 next。
        ulong next = Big ? U64(bytes.AsSpan(entriesLength)) : U32(bytes.AsSpan(entriesLength));
        return new TiffDirectory(this, new TiffRange(offset, CountSize + remainder), entries, next);
    }

    internal void CheckRange(long offset, long count)
    {
        if (offset < Header.Length || count < 0 || offset > Length || count > Length - offset)
            throw Invalid("TIFF 的偏移或数据长度越界。");
    }

    internal void Read(long offset, Span<byte> bytes)
    {
        CheckRange(offset, bytes.Length);
        ReadAt(Input, offset, bytes);
    }

    internal static void ReadAt(Stream stream, long offset, Span<byte> bytes)
    {
        long position = stream.Position;
        try
        {
            stream.Position = offset;
            stream.ReadExactly(bytes);
        }
        finally
        {
            stream.Position = position;
        }
    }

    internal static long ToOffset(ulong value) => value <= long.MaxValue ? (long)value
        : throw Invalid("TIFF 的偏移无法表示。");

    internal ushort U16(ReadOnlySpan<byte> bytes) => ReadU16(bytes, LittleEndian);
    internal uint U32(ReadOnlySpan<byte> bytes) => ReadU32(bytes, LittleEndian);
    internal ulong U64(ReadOnlySpan<byte> bytes) => ReadU64(bytes, LittleEndian);

    private static ushort ReadU16(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint ReadU32(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static ulong ReadU64(ReadOnlySpan<byte> bytes, bool little)
        => little ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes);

    internal void WriteCount(Span<byte> bytes, int count)
    {
        if (Big)
        {
            if (LittleEndian)
                BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)count);
            else
                BinaryPrimitives.WriteUInt64BigEndian(bytes, (ulong)count);
        }
        else if (LittleEndian)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)count);
        else
            BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)count);
    }

    internal static FtifException Invalid(string message) => new(FtifError.InvalidDirectory, message);
}

internal sealed record TiffEntry(TiffFile File, ReadOnlyMemory<byte> Raw, bool Duplicate = false)
{
    internal ushort Tag => File.U16(Raw.Span);
    internal ushort Type => File.U16(Raw.Span[2..]);
    internal ulong Count => File.Big ? File.U64(Raw.Span[4..]) : File.U32(Raw.Span[4..]);

    private int ElementSize => Type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 or 13 => 4,
        5 or 10 or 12 => 8,
        16 or 17 or 18 when File.Big => 8,
        _ => throw TiffFile.Invalid($"TIFF 标签 {Tag} 的类型无效。")
    };

    internal void Require(ushort type, ulong count)
    {
        if (Duplicate || Type != type || Count != count)
            throw TiffFile.Invalid($"TIFF 标签 {Tag} 的类型或数量无效。");
    }

    internal TiffRange? ExternalRange()
    {
        if (Duplicate)
            throw TiffFile.Invalid($"TIFF 标签 {Tag} 重复。");

        int size = ElementSize;
        if (Count > (ulong)(long.MaxValue / size))
            throw new FtifException(FtifError.LimitExceeded, $"TIFF 标签 {Tag} 的数据长度超限。");

        long length = checked((long)Count * size);
        if (length <= File.OffsetSize)
            return null;

        ReadOnlySpan<byte> value = Raw.Span[File.ValueIndex..];
        long offset = TiffFile.ToOffset(File.Big ? File.U64(value) : File.U32(value));
        File.CheckRange(offset, length);
        return new TiffRange(offset, length);
    }

    internal byte[] Bytes(int limit)
    {
        int size = ElementSize;
        if (Count > (ulong)(limit / size))
            throw new FtifException(FtifError.LimitExceeded, $"TIFF 标签 {Tag} 的数据长度超限。");

        var bytes = new byte[checked((int)Count * size)];
        if (ExternalRange() is { } range)
            File.Read(range.Start, bytes);
        else
            Raw.Span.Slice(File.ValueIndex, bytes.Length).CopyTo(bytes);

        return bytes;
    }

    internal ulong Unsigned(ulong index)
    {
        if (Duplicate || index >= Count || Type is not (3 or 4 or 13 or 16 or 18))
            throw TiffFile.Invalid($"TIFF 标签 {Tag} 的无符号整数无效。");

        int size = ElementSize;
        if (ExternalRange() is not { } range)
            return ReadUnsigned(Raw.Span[(File.ValueIndex + checked((int)index * size))..]);

        Span<byte> value = stackalloc byte[8];
        File.Read(range.Start + checked((long)index * size), value[..size]);
        return ReadUnsigned(value);
    }

    internal ulong ReadUnsigned(ReadOnlySpan<byte> value) => Type switch
    {
        3 => File.U16(value),
        4 or 13 => File.U32(value),
        16 or 18 => File.U64(value),
        _ => throw TiffFile.Invalid($"TIFF 标签 {Tag} 的整数类型无效。")
    };

    internal int UnsignedSize => ElementSize;
}

internal sealed record TiffDirectory(TiffFile File, TiffRange Range, Dictionary<ushort, TiffEntry> Entries,
    ulong Next)
{
    internal TiffEntry Require(ushort tag) => Entries.TryGetValue(tag, out var entry) ? entry
        : throw TiffFile.Invalid($"TIFF 目录缺少标签 {tag}。");

    internal ulong Scalar(ushort tag, ulong? fallback = null)
    {
        if (!Entries.TryGetValue(tag, out var entry))
            return fallback ?? throw TiffFile.Invalid($"TIFF 目录缺少标签 {tag}。");

        if (entry.Count != 1 || entry.Type is not (3 or 4 or 16))
            throw TiffFile.Invalid($"TIFF 标签 {tag} 必须是单个无符号整数。");

        return entry.Unsigned(0);
    }
}
