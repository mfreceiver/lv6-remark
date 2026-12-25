using System.IO.Compression;
using System.Text.Json;
using Xunit;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>验证工程目录、规范像素和清单的往返契约。</summary>
public sealed class FtifFormatTests
{
    [Fact]
    public void WritesAndReadsBothSubDirectories()
    {
        var composite = new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 0 });
        var bottom = new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 1 });
        var thumbnail = new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[] { 1, 2, 2 });
        var doc = new FtifDocument(composite, bottom, thumbnail, "[]"u8.ToArray(), new Dpi(0, double.NaN), "0.1.0");
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        using var input = new MemoryStream(raw.Bytes);

        Assert.Equal("II*\0"u8.ToArray(), raw.Bytes[..4]);
        Assert.Equal(0, raw.Next(raw.Parent));
        Assert.NotEqual(raw.Child(0), raw.Child(1));
        Assert.Equal(0, raw.Next(raw.Child(0)));
        Assert.Equal(0, raw.Next(raw.Child(1)));
        var opened = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal(FtifState.Editable, opened.State);
        TiffFixture.SamePixels(bottom, opened.BaseImage);
        TiffFixture.SamePixels(composite, opened.Composite);
        TiffFixture.SamePixels(thumbnail, opened.Thumbnail);
        Assert.Equal("[]"u8.ToArray(), opened.TraceUtf8.ToArray());
        Assert.Equal(new Dpi(96, 96), opened.Dpi);
        Assert.Empty(opened.Warnings);
    }

    [Theory]
    [InlineData(257, 131, PixelLayout.Rgba32Straight, 5, 3)]
    [InlineData(13, 65, PixelLayout.Rgb24, 3, 1)]
    [InlineData(13, 64, PixelLayout.Rgb24, 2, 32)]
    public void RoundTripHasExpectedTagsAndTailRows(int width, int height, PixelLayout layout,
        int stripCount, int tailRows)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(width, height, layout));
        var options = TiffFixture.WriteOptions with { TargetStripBytes = 32 * doc.Composite.Stride };
        var raw = new ClassicTiff(TiffFixture.Encode(doc, options));
        using var input = new MemoryStream(raw.Bytes);
        input.Position = 5;
        Assert.Equal(TiffKind.Lv6, FtifReader.Probe(input, TiffFixture.ReadOptions));

        int parent = raw.Parent;
        int bottom = raw.Child(0);
        foreach (int image in new[] { parent, bottom })
        {
            Assert.Equal(32, raw.Get32(raw.Field(image, 278) + 8));
            Assert.Equal(stripCount, raw.Get32(raw.Field(image, 279) + 4));
            Assert.Equal(5, raw.Get16(raw.Field(image, 259) + 8));
            Assert.Equal(1, raw.Get16(raw.Field(image, 274) + 8));
            Assert.Equal(2, raw.Get16(raw.Field(image, 317) + 8));
            Assert.Equal(tailRows, height - 32 * (stripCount - 1));
            if (layout == PixelLayout.Rgba32Straight)
            {
                int alpha = raw.Field(image, 338);
                Assert.Equal(3, raw.Get16(alpha + 2));
                Assert.Equal(1, raw.Get32(alpha + 4));
                Assert.Equal(2, raw.Get16(alpha + 8));
            }
            else
            {
                Assert.DoesNotContain(338, raw.Tags(image));
            }
        }

        Assert.DoesNotContain(330, raw.Tags(bottom));
        Assert.DoesNotContain(65000, raw.Tags(bottom));
        Assert.DoesNotContain(338, raw.Tags(raw.Child(1)));
        var opened = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        TiffFixture.SamePixels(doc.BaseImage, opened.BaseImage);
        TiffFixture.SamePixels(doc.Composite, opened.Composite);
        TiffFixture.SamePixels(doc.Thumbnail, opened.Thumbnail);
        Assert.Equal(doc.Dpi, opened.Dpi);

        if (layout == PixelLayout.Rgba32Straight)
        {
            Assert.True(opened.Composite!.GetRow(0).Slice(4, 4).SequenceEqual(new byte[] { 128, 64, 32, 128 }));
            Assert.True(opened.Composite.GetRow(0).Slice(8, 4).SequenceEqual(new byte[4]));
        }
    }

    [Fact]
    public void ManifestBindsTheOriginalTraceWithCompressedCountOver64KiB()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24), bigTrace: true);
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        int trace = raw.Field(raw.Parent, 65002);
        Assert.Equal(7, raw.Get16(trace + 2));
        int packedCount = raw.Get32(trace + 4);
        Assert.True(packedCount > 65_536);

        using var compressed = new MemoryStream(raw.Bytes, raw.ValueOffset(trace), packedCount, false);
        using var zip = new DeflateStream(compressed, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zip.CopyTo(decoded);
        Assert.Equal(doc.TraceUtf8.ToArray(), decoded.ToArray());

        using var input = new MemoryStream(raw.Bytes);
        var verified = FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal([13, 65], verified.Canvas);
        Assert.Equal(TiffFixture.Hash(decoded.ToArray()), verified.Trace);
        Assert.Equal(TiffFixture.Hash(TiffFixture.Rows(doc.Composite)), verified.Composite);
        Assert.Equal(TiffFixture.Hash(TiffFixture.Rows(doc.BaseImage)), verified.Base);
        int manifest = raw.Field(raw.Parent, 65003);
        using var json = JsonDocument.Parse(raw.Bytes.AsMemory(raw.ValueOffset(manifest), raw.Get32(manifest + 4) - 1));
        Assert.Equal(verified.Trace, json.RootElement.GetProperty("trace").GetString());
        Assert.Equal(verified.Base, json.RootElement.GetProperty("base").GetString());
        Assert.Equal(verified.Composite, json.RootElement.GetProperty("composite").GetString());
        Assert.Equal("0.1.0", FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct).AppVersion);
    }

    [Fact]
    public void PixelsCopyCallerRowsAndClearHiddenColors()
    {
        byte[] bytes = [17, 99, 31, 0, 128, 64, 32, 128, 255, 4, 5, 255];
        var pixels = new PixelBuffer(3, 1, PixelLayout.Rgba32Straight, bytes);
        byte[] canonical = [0, 0, 0, 0, 128, 64, 32, 128, 255, 4, 5, 255];
        Array.Clear(bytes);
        Assert.True(pixels.GetRow(0).SequenceEqual(canonical));
        Assert.Equal(12, pixels.Stride);
        Assert.Equal(TiffFixture.Hash(canonical), pixels.ComputeSha256());
        Assert.Throws<ArgumentException>(() => new PixelBuffer(3, 1, PixelLayout.Rgb24, bytes));
        Assert.Throws<ArgumentOutOfRangeException>(() => pixels.GetRow(1));
        Assert.Equal(FtifError.LimitExceeded, Assert.Throws<FtifException>(() =>
            new PixelBuffer(int.MaxValue, int.MaxValue, PixelLayout.Rgba32Straight, Array.Empty<byte>())).Code);
    }
}
