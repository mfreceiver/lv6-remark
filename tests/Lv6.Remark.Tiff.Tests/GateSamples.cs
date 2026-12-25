using System.Text.Json;
using BitMiracle.LibTiff.Classic;
using Xunit;
using NativeTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>生成并验证回归门禁所需的目录与像素样张。</summary>
public sealed class GateSamples
{
    [Fact]
    public void GateSamplesRoundTripAndCanBeExportedForPillow()
    {
        string? sampleDirectory = Environment.GetEnvironmentVariable("LV6_TIFF_SAMPLE_DIR");
        var samples = new List<(string Name, PixelBuffer Image, bool LargeTrace)>
        {
            ("F-A", TiffFixture.Pattern(257, 131, PixelLayout.Rgba32Straight), false),
            ("F-B", TiffFixture.Pattern(3840, 2160, PixelLayout.Rgb24), false),
            ("F-C", TiffFixture.Pattern(13, 65, PixelLayout.Rgb24), false),
            ("F-C-even", TiffFixture.Pattern(13, 64, PixelLayout.Rgb24), false),
            ("F-D", TiffFixture.Pattern(129, 83, PixelLayout.Rgb24), true),
            ("F-D-empty", TiffFixture.Pattern(129, 83, PixelLayout.Rgb24), false)
        };

        if (sampleDirectory is not null)
        {
            var capture = new PixelBuffer(3840, 2160, PixelLayout.Rgb24,
                File.ReadAllBytes(Path.Combine(sampleDirectory, "real-4k.rgb")));
            samples.Add(("F-B-real", capture, false));
            samples.Add(("F-D2", PadScreenshot(capture), true));
        }

        foreach (var (name, image, largeTrace) in samples)
        {
            var doc = TiffFixture.Document(image, largeTrace);
            var options = TiffFixture.WriteOptions with { TargetStripBytes = 32 * image.Stride };
            var raw = new ClassicTiff(TiffFixture.Encode(doc, options));
            using var input = new MemoryStream(raw.Bytes);
            var manifest = FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct);
            var opened = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);
            Assert.Equal(FtifState.Editable, opened.State);
            TiffFixture.SamePixels(doc.Composite, opened.Composite);
            TiffFixture.SamePixels(doc.BaseImage, opened.BaseImage);
            TiffFixture.SamePixels(doc.Thumbnail, opened.Thumbnail);
            Assert.Equal(doc.TraceUtf8.ToArray(), opened.TraceUtf8.ToArray());
            Assert.Equal(doc.Dpi, opened.Dpi);
            int packedTrace = raw.Get32(raw.Field(raw.Parent, 65002) + 4);
            Assert.Equal(largeTrace, packedTrace > 65_536);

            CheckNativeDirectories(raw, doc, packedTrace, manifest);
            if (sampleDirectory is not null)
                WriteArtifacts(sampleDirectory, name, doc, options, raw, manifest, largeTrace);
        }
    }

    private static void CheckNativeDirectories(ClassicTiff raw, FtifDocument doc, int packedTrace, Manifest manifest)
    {
        using var stream = new MemoryStream(raw.Bytes);
        using var tiff = NativeTiff.ClientOpen("fixture", "rc", stream, new TiffStream());
        Assert.NotNull(tiff);
        Assert.Equal(1, tiff.NumberOfDirectories());
        Assert.Equal("LV6-REMARK", tiff.GetField((TiffTag)65000)[0].ToString());
        Assert.Equal(1, tiff.GetField((TiffTag)65001)[0].ToInt());
        var trace = tiff.GetField((TiffTag)65002);
        Assert.Equal(packedTrace, trace[0].ToInt());
        Assert.Equal(packedTrace, trace[1].GetBytes().Length);
        Assert.Equal(doc.AppVersion, tiff.GetField((TiffTag)65004)[0].ToString());
        var json = tiff.GetField((TiffTag)65003)[0].ToString();
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(manifest.Base, parsed.RootElement.GetProperty("base").GetString());
        Assert.Equal(manifest.Trace, parsed.RootElement.GetProperty("trace").GetString());
        Assert.Equal(manifest.Composite, parsed.RootElement.GetProperty("composite").GetString());
        long[] children = tiff.GetField(TiffTag.SUBIFD)[1].TolongArray();
        Assert.Equal(new long[] { raw.Child(0), raw.Child(1) }, children);
        CheckRows(tiff, doc.Composite);
        Assert.True(tiff.SetSubDirectory(children[0]));
        CheckRows(tiff, doc.BaseImage);
        Assert.True(tiff.SetSubDirectory(children[1]));
        CheckRows(tiff, doc.Thumbnail);
    }

    private static void CheckRows(NativeTiff tiff, PixelBuffer expected)
    {
        Assert.Equal(expected.Width, tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt());
        Assert.Equal(expected.Height, tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt());
        int rowsPerStrip = tiff.GetField(TiffTag.ROWSPERSTRIP)[0].ToInt();
        byte[] buffer = new byte[rowsPerStrip * expected.Stride];
        int y = 0;
        for (int i = 0; i < tiff.NumberOfStrips(); i++)
        {
            int rows = Math.Min(rowsPerStrip, expected.Height - y);
            int length = rows * expected.Stride;
            Assert.Equal(length, tiff.ReadEncodedStrip(i, buffer, 0, length));
            for (int r = 0; r < rows; r++)
                Assert.True(expected.GetRow(y++).SequenceEqual(buffer.AsSpan(r * expected.Stride, expected.Stride)));
        }

        Assert.Equal(expected.Height, y);
    }

    private static void WriteArtifacts(string sampleDirectory, string name, FtifDocument doc,
        FtifWriteOptions options, ClassicTiff raw, Manifest manifest, bool largeTrace)
    {
        string prefix = Path.Combine(sampleDirectory, name);
        // 由独立参照行计算预期哈希，与 Writer 和 LibTiff.Net 复读结果比较。
        string composite = TiffFixture.Hash(TiffFixture.Rows(doc.Composite));
        string bottom = TiffFixture.Hash(TiffFixture.Rows(doc.BaseImage));
        string trace = TiffFixture.Hash(doc.TraceUtf8.Span);
        Assert.Equal(composite, manifest.Composite);
        Assert.Equal(bottom, manifest.Base);
        Assert.Equal(trace, manifest.Trace);

        using (var project = new FileStream(prefix + ".ftif", FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            FtifWriter.Write(project, doc, options, TiffFixture.Ct);
        Assert.Equal(raw.Bytes, File.ReadAllBytes(prefix + ".ftif"));
        File.WriteAllBytes(prefix + ".trace", doc.TraceUtf8.ToArray());
        var expected = new
        {
            version = 1,
            app = doc.AppVersion,
            canvas = new[] { doc.Composite.Width, doc.Composite.Height },
            composite,
            bottom,
            trace,
            thumbnail = TiffFixture.Hash(TiffFixture.Rows(doc.Thumbnail)),
            thumbnailSize = new[] { doc.Thumbnail.Width, doc.Thumbnail.Height },
            channels = doc.Composite.Stride / doc.Composite.Width,
            dpi = new[] { doc.Dpi.X, doc.Dpi.Y },
            stripTarget = options.TargetStripBytes,
            largeTrace
        };
        File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(expected));

        using var flat = new FileStream(prefix + ".tif", FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        TiffEncoder.Write(flat, doc.Composite, doc.Dpi, options, TiffFixture.Ct);
    }

    private static PixelBuffer PadScreenshot(PixelBuffer capture)
    {
        int width = capture.Width + 1;
        int height = capture.Height + 1;
        var rows = new byte[width * height * 4];
        for (int y = 0; y < capture.Height; y++)
        {
            var source = capture.GetRow(y);
            var target = rows.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < capture.Width; x++)
            {
                source.Slice(x * 3, 3).CopyTo(target[(x * 4)..]);
                target[x * 4 + 3] = 255;
            }
        }

        new byte[] { 128, 64, 32, 128 }.CopyTo(rows, capture.Width * 4);
        new byte[] { 255, 0, 0, 128 }.CopyTo(rows, rows.Length - 4);
        return new PixelBuffer(width, height, PixelLayout.Rgba32Straight, rows);
    }
}
