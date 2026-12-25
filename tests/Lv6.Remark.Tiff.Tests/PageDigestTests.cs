using BitMiracle.LibTiff.Classic;
using Xunit;
using NativeTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>
/// 验证首页流式摘要（<see cref="FtifReader.DigestFirstPage"/>）与整幅解码的摘要逐位一致，
/// 且目录校验、拒绝条件与 <see cref="FtifReader.ReadFirstPage"/> 完全相同；同时验证严格读取返回的清单摘要可直接用于比对。
/// </summary>
public sealed class PageDigestTests
{
    private static readonly int[] ExpectedCanvas = [13, 65];

    [Theory]
    [InlineData(PixelLayout.Rgb24)]
    [InlineData(PixelLayout.Rgba32Straight)]
    public void DigestMatchesDecodedPixelsForCleanExports(PixelLayout layout)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, layout));
        using var output = new MemoryStream();
        TiffEncoder.Write(output, doc.Composite, doc.Dpi, TiffFixture.WriteOptions, TiffFixture.Ct);
        output.Position = 0;

        var digest = FtifReader.DigestFirstPage(output, TiffFixture.ReadOptions, TiffFixture.Ct);
        output.Position = 0;
        var decoded = FtifReader.ReadFirstPage(output, TiffFixture.ReadOptions, out _, TiffFixture.Ct);

        Assert.Equal(new TiffPageDigest(13, 65, layout, doc.Composite.ComputeSha256()), digest);
        Assert.Equal(decoded.ComputeSha256(), digest.Sha256);
    }

    [Fact]
    public void DigestMatchesForMultiStripExportWithPartialLastStrip()
    {
        // 301×157 RGBA 每行 1204 字节，目标条带 8192 字节 → 每条带 6 行、共 27 条，末条带只有 1 行。
        var pixels = TiffFixture.Pattern(301, 157, PixelLayout.Rgba32Straight);
        var options = new FtifWriteOptions(TiffFixture.ReadOptions.Limits, 8192);
        using var output = new MemoryStream();
        TiffEncoder.Write(output, pixels, new Dpi(96, 96), options, TiffFixture.Ct);
        var raw = new ClassicTiff(output.ToArray());
        Assert.Equal(6, raw.Get32(raw.Field(raw.Parent, 278) + 8));
        Assert.Equal(27, raw.Get32(raw.Field(raw.Parent, 279) + 4));

        output.Position = 0;
        var digest = FtifReader.DigestFirstPage(output, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal(new TiffPageDigest(301, 157, PixelLayout.Rgba32Straight, pixels.ComputeSha256()), digest);
    }

    [Fact]
    public void DigestMatchesForPremultipliedStripsNeedingAlphaNormalization()
    {
        // 预乘 alpha（338=1）的多条带图：全透明像素带隐藏颜色、半透明像素需要反预乘，流式路径必须逐条带做同样的规范化。
        const int width = 7, height = 13, rowsPerStrip = 4;
        var bytes = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            bytes[i * 4] = (byte)(i * 29);
            bytes[i * 4 + 1] = (byte)(i * 53);
            bytes[i * 4 + 2] = (byte)(i * 97);
            bytes[i * 4 + 3] = (byte)(i % 3 * 127);
        }

        using var input = OrdinaryTiffTests.Fixture("wl4", tiff =>
        {
            OrdinaryTiffTests.SetFields(tiff, width, height, 8, Photometric.RGB, 4);
            OrdinaryTiffTests.Set(tiff, TiffTag.ROWSPERSTRIP, rowsPerStrip);
            OrdinaryTiffTests.Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.ASSOCALPHA });
            for (int strip = 0; strip * rowsPerStrip < height; strip++)
            {
                int rows = Math.Min(rowsPerStrip, height - strip * rowsPerStrip);
                var block = new byte[width * rows * 4];
                Array.Copy(bytes, strip * rowsPerStrip * width * 4, block, 0, block.Length);
                Assert.Equal(block.Length, tiff.WriteEncodedStrip(strip, block, block.Length));
            }

            Assert.True(tiff.WriteDirectory());
        });

        input.Position = 0;
        var digest = FtifReader.DigestFirstPage(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        input.Position = 0;
        var decoded = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);

        // 第 2 个像素 alpha=127（半透明，反预乘后变亮），第 4 个像素 alpha=0（隐藏颜色被清除）。
        Assert.Equal(58, decoded.GetRow(0)[4]);
        Assert.True(decoded.GetRow(0).Slice(12, 4).SequenceEqual(new byte[4]));
        Assert.Equal(new TiffPageDigest(width, height, PixelLayout.Rgba32Straight, decoded.ComputeSha256()), digest);
    }

    [Theory]
    [InlineData("orientation")]
    [InlineData("planar")]
    [InlineData("tiled")]
    public void DigestMatchesDecodedPixelsForLayoutsThatFallBackToFullDecode(string layout)
    {
        using var input = layout switch
        {
            "orientation" => OrdinaryTiffTests.Fixture("wb4", tiff =>
            {
                OrdinaryTiffTests.SetFields(tiff, 3, 2, 8, Photometric.MINISBLACK, 1, Orientation.LEFTTOP);
                OrdinaryTiffTests.WriteStrip(tiff, [1, 2, 3, 4, 5, 6]);
                Assert.True(tiff.WriteDirectory());
            }),
            "planar" => OrdinaryTiffTests.Fixture("wl4", tiff =>
            {
                OrdinaryTiffTests.SetFields(tiff, 3, 2, 8, Photometric.RGB, 3, planar: PlanarConfig.SEPARATE);
                for (int plane = 0; plane < 3; plane++)
                {
                    byte[] data = Enumerable.Range(0, 6).Select(i => (byte)(100 + 10 * plane + i)).ToArray();
                    Assert.Equal(data.Length, tiff.WriteEncodedStrip(plane, data, data.Length));
                }

                Assert.True(tiff.WriteDirectory());
            }),
            _ => OrdinaryTiffTests.Fixture("wb4", tiff =>
            {
                OrdinaryTiffTests.SetFields(tiff, 19, 17, 8, Photometric.RGB, 3);
                OrdinaryTiffTests.Set(tiff, TiffTag.TILEWIDTH, 16);
                OrdinaryTiffTests.Set(tiff, TiffTag.TILELENGTH, 16);
                OrdinaryTiffTests.Set(tiff, TiffTag.COMPRESSION, Compression.LZW);
                for (int tile = 0; tile < 4; tile++)
                {
                    byte[] data = new byte[16 * 16 * 3];
                    Array.Fill(data, (byte)(100 + tile));
                    Assert.Equal(data.Length, tiff.WriteEncodedTile(tile, data, data.Length));
                }

                Assert.True(tiff.WriteDirectory());
            }),
        };

        var digest = FtifReader.DigestFirstPage(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        input.Position = 0;
        var decoded = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(new TiffPageDigest(decoded.Width, decoded.Height, decoded.Layout, decoded.ComputeSha256()), digest);
    }

    [Fact]
    public void DigestReadsOnlyTheFirstPage()
    {
        using var input = OrdinaryTiffTests.Fixture("wl4", tiff =>
        {
            OrdinaryTiffTests.SetFields(tiff, 2, 1, 8, Photometric.MINISBLACK, 1);
            OrdinaryTiffTests.WriteStrip(tiff, [10, 20]);
            Assert.True(tiff.WriteDirectory());
            OrdinaryTiffTests.SetFields(tiff, 1, 1, 8, Photometric.MINISBLACK, 1);
            OrdinaryTiffTests.WriteStrip(tiff, [255]);
            Assert.True(tiff.WriteDirectory());
        });

        var digest = FtifReader.DigestFirstPage(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        input.Position = 0;
        var decoded = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(2, digest.Width);
        Assert.Equal(decoded.ComputeSha256(), digest.Sha256);
    }

    [Fact]
    public void DigestRejectsWhatReadFirstPageRejects()
    {
        using var highBit = OrdinaryTiffTests.Fixture("wl4", tiff =>
        {
            OrdinaryTiffTests.SetFields(tiff, 1, 1, 16, Photometric.MINISBLACK, 1);
            OrdinaryTiffTests.WriteStrip(tiff, [1, 2]);
            Assert.True(tiff.WriteDirectory());
        });
        var unsupported = Assert.Throws<FtifException>(() =>
            FtifReader.DigestFirstPage(highBit, TiffFixture.ReadOptions, TiffFixture.Ct));
        Assert.Equal(FtifError.UnsupportedPixels, unsupported.Code);
        Assert.Contains("16 位", unsupported.Message);

        // 条带偏移指向文件之外。
        var dangling = new ClassicTiff(OrdinaryTiffTests.Fixture("wl4", tiff =>
        {
            OrdinaryTiffTests.SetFields(tiff, 2, 1, 8, Photometric.MINISBLACK, 1);
            OrdinaryTiffTests.WriteStrip(tiff, [10, 20]);
            Assert.True(tiff.WriteDirectory());
        }).ToArray());
        dangling.Set32(dangling.Field(dangling.Parent, 273) + 8, 1_000_000);
        using var outside = new MemoryStream(dangling.Bytes);
        var read = Assert.Throws<FtifException>(() =>
            FtifReader.DigestFirstPage(outside, TiffFixture.ReadOptions, TiffFixture.Ct));
        outside.Position = 0;
        Assert.Equal(Assert.Throws<FtifException>(() =>
            FtifReader.ReadFirstPage(outside, TiffFixture.ReadOptions, out _, TiffFixture.Ct)).Code, read.Code);

        // 压缩数据被截断：解码长度不符时不能把残缺像素计入摘要。
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        using var output = new MemoryStream();
        TiffEncoder.Write(output, doc.Composite, doc.Dpi, TiffFixture.WriteOptions, TiffFixture.Ct);
        var truncated = output.ToArray()[..^7];
        using var cut = new MemoryStream(truncated);
        var cutRead = Assert.Throws<FtifException>(() =>
            FtifReader.DigestFirstPage(cut, TiffFixture.ReadOptions, TiffFixture.Ct));
        cut.Position = 0;
        Assert.Equal(Assert.Throws<FtifException>(() =>
            FtifReader.ReadFirstPage(cut, TiffFixture.ReadOptions, out _, TiffFixture.Ct)).Code, cutRead.Code);

        // 取消后不产出摘要。
        using var cancelled = new MemoryStream(output.ToArray());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FtifReader.DigestFirstPage(cancelled, TiffFixture.ReadOptions, cancellation.Token));
    }

    [Fact]
    public void DigestTreatsTheParentDirectoryLikeReadFirstPage()
    {
        // 工程文件的 IFD0 本身是合法图像：两条读取路径都不读子目录，摘要与整幅解码一致。
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        using var project = new MemoryStream(TiffFixture.Encode(doc));
        var digest = FtifReader.DigestFirstPage(project, TiffFixture.ReadOptions, TiffFixture.Ct);
        project.Position = 0;
        var decoded = FtifReader.ReadFirstPage(project, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(new TiffPageDigest(13, 65, PixelLayout.Rgb24, decoded.ComputeSha256()), digest);
    }

    [Fact]
    public void VerifiedCompositeReturnsManifestWhoseHashMatchesThePixels()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgba32Straight));
        using var healthy = new MemoryStream(TiffFixture.Encode(doc));
        var pixels = FtifReader.ReadVerifiedComposite(healthy, TiffFixture.ReadOptions, out var dpi,
            out var manifest, TiffFixture.Ct);
        Assert.Equal(doc.Dpi, dpi);
        Assert.Equal(1, manifest.V);
        Assert.Equal(ExpectedCanvas, manifest.Canvas);
        Assert.Equal(doc.BaseImage.ComputeSha256(), manifest.Base);
        Assert.Equal(TiffFixture.Hash(doc.TraceUtf8.Span), manifest.Trace);
        Assert.Equal(doc.Composite.ComputeSha256(), manifest.Composite);
        Assert.Equal(manifest.Composite, pixels.ComputeSha256());

        // 导出后再以流式摘要比对：摘要等于清单的成图摘要。
        using var output = new MemoryStream();
        TiffEncoder.Write(output, pixels, dpi, TiffFixture.WriteOptions, TiffFixture.Ct);
        Assert.Equal(manifest.Composite,
            FtifReader.DigestFirstPage(output, TiffFixture.ReadOptions, TiffFixture.Ct).Sha256);

        var tampered = new ClassicTiff(TiffFixture.Encode(doc));
        foreach (ushort tag in new ushort[] { 273, 279 })
        {
            int sourceField = tampered.Field(tampered.Child(0), tag);
            int targetField = tampered.Field(tampered.Parent, tag);
            tampered.Bytes.AsSpan(sourceField + 2, 10).CopyTo(tampered.Bytes.AsSpan(targetField + 2));
        }

        using var wrongHash = new MemoryStream(tampered.Bytes);
        Assert.Equal(FtifError.HashMismatch, Assert.Throws<FtifException>(() =>
            FtifReader.ReadVerifiedComposite(wrongHash, TiffFixture.ReadOptions, out _, out _, TiffFixture.Ct)).Code);
    }
}
