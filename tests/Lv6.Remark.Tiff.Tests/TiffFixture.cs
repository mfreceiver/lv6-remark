using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Lv6.Remark.Tiff.Tests;

internal static class TiffFixture
{
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal static readonly FtifReadOptions ReadOptions = new(new FtifLimits());
    internal static readonly FtifWriteOptions WriteOptions = new(ReadOptions.Limits);

    internal static FtifDocument Document(PixelBuffer pixels, bool bigTrace = false)
    {
        byte[] baseRows = Rows(pixels);
        baseRows[0] ^= 0x7f;
        var bottom = new PixelBuffer(pixels.Width, pixels.Height, pixels.Layout, baseRows);
        return new FtifDocument(pixels, bottom, Thumbnail(pixels),
            MakeTrace(pixels.Width, pixels.Height, bigTrace), new Dpi(123.5, 177.25), "0.1.0");
    }

    internal static byte[] Encode(FtifDocument doc, FtifWriteOptions? options = null)
    {
        using var output = new MemoryStream();
        FtifWriter.Write(output, doc, options ?? WriteOptions, Ct);
        return output.ToArray();
    }

    internal static PixelBuffer Pattern(int width, int height, PixelLayout layout)
    {
        int channels = layout == PixelLayout.Rgb24 ? 3 : 4;
        byte[] rows = new byte[width * height * channels];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = (y * width + x) * channels;
                rows[index] = (byte)(x * 3 + y / 16 * 11);
                rows[index + 1] = (byte)(y * 9 + x / 24 * 5);
                rows[index + 2] = (byte)(x ^ y);
                if (channels == 4)
                    rows[index + 3] = 255;
            }
        }

        if (width >= 5 && height >= 2 && channels == 4)
        {
            new byte[] { 128, 64, 32, 128 }.CopyTo(rows, 4);
            new byte[] { 17, 99, 31, 0 }.CopyTo(rows, 8);
            new byte[] { 255, 0, 0, 128 }.CopyTo(rows, 12);
            new byte[] { 0, 0, 255, 128 }.CopyTo(rows, 16);
        }

        return new PixelBuffer(width, height, layout, rows);
    }

    internal static PixelBuffer Thumbnail(PixelBuffer composite)
    {
        double scale = Math.Min(1, 256d / Math.Max(composite.Width, composite.Height));
        int width = Math.Max(1, (int)Math.Round(composite.Width * scale, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(composite.Height * scale, MidpointRounding.AwayFromZero));
        int channels = composite.Stride / composite.Width;
        var rows = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            var row = composite.GetRow(y * composite.Height / height);
            for (int x = 0; x < width; x++)
            {
                int source = x * composite.Width / width * channels;
                int alpha = channels == 4 ? row[source + 3] : 255;
                for (int c = 0; c < 3; c++)
                    rows[(y * width + x) * 3 + c] = (byte)((row[source + c] * alpha + 255 * (255 - alpha) + 127) / 255);
            }
        }

        return new PixelBuffer(width, height, PixelLayout.Rgb24, rows);
    }

    internal static byte[] MakeTrace(int width, int height, bool large)
    {
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            json.WriteNumber("version", 1);
            json.WriteString("app", "lv6-remark 0.1.0");
            json.WriteString("createdAt", "2026-12-03T10:00:00+08:00");
            json.WriteString("modifiedAt", "2026-12-03T10:05:00+08:00");
            json.WriteStartObject("source");
            json.WriteString("fileName", "sample.png");
            json.WriteString("pixelFormat", "B8G8R8A8");
            json.WriteEndObject();
            json.WriteStartObject("canvas");
            json.WriteNumber("width", width);
            json.WriteNumber("height", height);
            json.WriteEndObject();
            json.WriteStartArray("annotations");
            if (large)
            {
                var rng = new Random(121203);
                byte[] id = new byte[16];
                for (int i = 0; i < 32; i++)
                {
                    rng.NextBytes(id);
                    json.WriteStartObject();
                    json.WriteString("$type", "Freehand");
                    json.WriteString("id", new Guid(id));
                    json.WriteNumber("strokeWidth", 2);
                    json.WriteString("strokeColor", "#ef4444");
                    json.WriteStartArray("points");
                    for (int p = 0; p < 768; p++)
                    {
                        json.WriteStartObject();
                        json.WriteNumber("x", (float)(rng.NextDouble() * width));
                        json.WriteNumber("y", (float)(rng.NextDouble() * height));
                        json.WriteEndObject();
                    }

                    json.WriteEndArray();
                    json.WriteEndObject();
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return bytes.ToArray();
    }

    internal static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        using var packed = new MemoryStream();
        using (var zip = new DeflateStream(packed, CompressionLevel.Optimal, true))
            zip.Write(bytes);
        return packed.ToArray();
    }

    internal static byte[] Rows(PixelBuffer pixels)
    {
        byte[] rows = new byte[pixels.Stride * pixels.Height];
        for (int y = 0; y < pixels.Height; y++)
            pixels.GetRow(y).CopyTo(rows.AsSpan(y * pixels.Stride));
        return rows;
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static void SamePixels(PixelBuffer expected, PixelBuffer? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.Layout, actual.Layout);
        for (int y = 0; y < expected.Height; y++)
            Assert.True(expected.GetRow(y).SequenceEqual(actual.GetRow(y)), $"像素行 {y} 不一致");
    }
}

// 独立于生产目录探针，仅用于校验和改写测试样本。
internal sealed class ClassicTiff(byte[] bytes)
{
    internal byte[] Bytes => bytes;
    internal int Parent => Get32(4);

    internal int Child(int index) => Get32(ValueOffset(Field(Parent, 330)) + 4 * index);
    internal int Count(int directory) => Get16(directory);
    internal int Next(int directory) => Get32(directory + 2 + Count(directory) * 12);
    internal int Field(int directory, ushort tag) => Enumerable.Range(0, Count(directory))
        .Select(index => directory + 2 + 12 * index)
        .Single(entry => Get16(entry) == tag);

    internal int[] Tags(int directory) => Enumerable.Range(0, Count(directory))
        .Select(i => Get16(directory + 2 + 12 * i)).ToArray();

    internal int ValueOffset(int entry)
    {
        int elementSize = Get16(entry + 2) switch { 3 => 2, 4 or 13 => 4, 5 => 8, _ => 1 };
        return Get32(entry + 4) * elementSize > 4 ? Get32(entry + 8) : entry + 8;
    }

    internal int Get16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    internal int Get32(int offset) => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)));
    internal void Set16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
    internal void Set32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
}
