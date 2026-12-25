using System.Buffers.Binary;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

internal readonly record struct TiffImageMetadata(int? Width, int? Height, bool HasMorePages);

internal static class ImageMetadata
{
    public static Dpi ReadRasterDpi(Stream input, SKEncodedImageFormat format, CancellationToken ct) =>
        format switch
        {
            SKEncodedImageFormat.Png => ReadPng(input, ct),
            SKEncodedImageFormat.Jpeg => ReadJpeg(input, ct),
            SKEncodedImageFormat.Bmp => ReadBmp(input),
            _ => default
        };

    private static Dpi ReadPng(Stream input, CancellationToken ct)
    {
        input.Position = 8;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> density = stackalloc byte[9];
        while (input.ReadAtLeast(chunk, chunk.Length, false) == chunk.Length)
        {
            ct.ThrowIfCancellationRequested();
            long size = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var type = chunk[4..];
            if (size + 4 > input.Length - input.Position || type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
                break;
            if (size == 9 && type.SequenceEqual("pHYs"u8))
            {
                input.ReadExactly(density);
                if (density[8] == 1)
                    return new Dpi(BinaryPrimitives.ReadUInt32BigEndian(density) * .0254,
                        BinaryPrimitives.ReadUInt32BigEndian(density[4..]) * .0254);
                break;
            }
            input.Position += size + 4;
        }
        return default;
    }

    private static Dpi ReadBmp(Stream input)
    {
        Span<byte> header = stackalloc byte[46];
        if (input.ReadAtLeast(header, header.Length, false) != header.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[14..]) < 40)
            return default;
        return new Dpi(BinaryPrimitives.ReadInt32LittleEndian(header[38..]) * .0254,
            BinaryPrimitives.ReadInt32LittleEndian(header[42..]) * .0254);
    }

    private static Dpi ReadJpeg(Stream input, CancellationToken ct)
    {
        input.Position = 2;
        Dpi jfif = default;
        Span<byte> length = stackalloc byte[2];
        Span<byte> density = stackalloc byte[12];
        while (input.ReadByte() == 255)
        {
            ct.ThrowIfCancellationRequested();
            int marker;
            do
            {
                marker = input.ReadByte();
                ct.ThrowIfCancellationRequested();
            } while (marker == 255);

            if (marker is < 0 or 0xda or 0xd9 || input.ReadAtLeast(length, length.Length, false) != 2)
                break;
            int size = BinaryPrimitives.ReadUInt16BigEndian(length) - 2;
            if (size < 0 || size > input.Length - input.Position)
                break;

            long next = input.Position + size;
            if (marker == 0xe0 && size >= density.Length)
            {
                input.ReadExactly(density);
                if (density[..5].SequenceEqual("JFIF\0"u8) && density[7] is 1 or 2)
                {
                    double unit = density[7] == 2 ? 2.54 : 1;
                    jfif = new Dpi(BinaryPrimitives.ReadUInt16BigEndian(density[8..]) * unit,
                        BinaryPrimitives.ReadUInt16BigEndian(density[10..]) * unit);
                }
            }
            else if (marker == 0xe1 && size >= 14)
            {
                Span<byte> signature = density[..6];
                input.ReadExactly(signature);
                if (signature.SequenceEqual("Exif\0\0"u8))
                {
                    var tiff = new byte[size - signature.Length];
                    input.ReadExactly(tiff);
                    if (ReadExif(tiff) is Dpi exif)
                        return exif;
                }
            }
            input.Position = next;
        }
        return jfif;
    }

    private static Dpi? ReadExif(ReadOnlySpan<byte> tiff)
    {
        bool le = tiff[..2].SequenceEqual("II"u8);
        if (!le && !tiff[..2].SequenceEqual("MM"u8) || U16(tiff[2..], le) != 42)
            return null;
        uint offset = U32(tiff[4..], le);
        if (offset > tiff.Length - 2)
            return null;

        var table = tiff[(int)offset..];
        int count = U16(table, le);
        if (count > (table.Length - 2) / 12)
            return null;

        int unit = 2;
        double x = 0, y = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = table[(2 + i * 12)..];
            if (U32(entry[4..], le) != 1)
                continue;
            int tag = U16(entry, le);
            int type = U16(entry[2..], le);
            if (tag == 296 && type == 3)
                unit = U16(entry[8..], le);
            if (tag is not (282 or 283) || type != 5)
                continue;
            uint rationalOffset = U32(entry[8..], le);
            if (rationalOffset > tiff.Length - 8)
                continue;
            var rational = tiff[(int)rationalOffset..];
            uint denominator = U32(rational[4..], le);
            if (denominator == 0)
                continue;
            double value = (double)U32(rational, le) / denominator;
            if (tag == 282)
                x = value;
            else
                y = value;
        }

        if (x == 0 && y == 0 || unit is not (2 or 3))
            return null;
        double multiplier = unit == 3 ? 2.54 : 1;
        return new Dpi(x * multiplier, y * multiplier);
    }

    // 仅用于浏览元数据及首页提示，解码和格式验证由 TIFF 小库负责。
    public static TiffImageMetadata ReadTiff(Stream input)
    {
        Span<byte> header = stackalloc byte[16];
        input.Position = 0;
        int bytes = input.ReadAtLeast(header, header.Length, false);
        if (bytes < 8)
            return default;

        bool le = header[..2].SequenceEqual("II"u8);
        bool big = U16(header[2..], le) == 43;
        if (big && bytes < 16)
            return default;
        int countBytes = big ? 8 : 2;
        int entryBytes = big ? 20 : 12;
        int offsetBytes = big ? 8 : 4;
        ulong offset = big ? U64(header[8..], le) : U32(header[4..], le);
        if (offset == 0 || offset > (ulong)(input.Length - countBytes))
            return default;

        input.Position = (long)offset;
        Span<byte> entry = stackalloc byte[20];
        input.ReadExactly(entry[..countBytes]);
        ulong count = big ? U64(entry, le) : U16(entry, le);
        long remaining = input.Length - input.Position - offsetBytes;
        if (remaining < 0 || count > (ulong)(remaining / entryBytes))
            return default;

        long nextIfdPosition = input.Position + (long)count * entryBytes;
        int? width = null, height = null;
        bool? swapAxes = null;
        for (ulong i = 0; i < Math.Min(count, 4096) && (!width.HasValue || !height.HasValue || !swapAxes.HasValue); i++)
        {
            input.ReadExactly(entry[..entryBytes]);
            int tag = U16(entry, le);
            ulong values = big ? U64(entry[4..], le) : U32(entry[4..], le);
            if (tag is not (256 or 257 or 274) || values != 1)
                continue;
            var data = entry[(big ? 12 : 8)..];
            ulong value = U16(entry[2..], le) switch
            {
                3 => U16(data, le),
                4 => U32(data, le),
                16 when big => U64(data, le),
                _ => 0
            };
            if (value is 0 or > int.MaxValue)
                continue;
            if (tag == 256)
                width = (int)value;
            else if (tag == 257)
                height = (int)value;
            else
                swapAxes = value is >= 5 and <= 8;
        }
        input.Position = nextIfdPosition;
        input.ReadExactly(entry[..offsetBytes]);
        ulong next = big ? U64(entry, le) : U32(entry, le);
        if (swapAxes == true)
            (width, height) = (height, width);
        return new TiffImageMetadata(width, height, next > 0 && next < (ulong)input.Length);
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, bool le) => le
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);

    private static uint U32(ReadOnlySpan<byte> bytes, bool le) => le
        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static ulong U64(ReadOnlySpan<byte> bytes, bool le) => le
        ? BinaryPrimitives.ReadUInt64LittleEndian(bytes) : BinaryPrimitives.ReadUInt64BigEndian(bytes);
}
