using System.Buffers.Binary;
using BitMiracle.LibTiff.Classic;
using Xunit;
using NativeTiff = BitMiracle.LibTiff.Classic.Tiff;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>验证普通 TIFF 的首图导入和干净单页导出。</summary>
public sealed class OrdinaryTiffTests
{
    [Theory]
    [InlineData(PixelLayout.Rgb24)]
    [InlineData(PixelLayout.Rgba32Straight)]
    public void CleanExportHasExactTagSetAndOnlyCompositePixels(PixelLayout layout)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, layout));
        using var output = new MemoryStream();
        TiffEncoder.Write(output, doc.Composite, doc.Dpi, TiffFixture.WriteOptions, TiffFixture.Ct);
        var raw = new ClassicTiff(output.ToArray());
        var tags = new List<int> { 256, 257, 258, 259, 262, 273, 274, 277, 278, 279, 282, 283, 284, 296, 317 };
        if (layout == PixelLayout.Rgba32Straight)
        {
            tags.Add(338);
            Assert.Equal(2, raw.Get16(raw.Field(raw.Parent, 338) + 8));
        }

        Assert.Equal(tags, raw.Tags(raw.Parent));
        Assert.Equal(0, raw.Next(raw.Parent));
        Assert.Equal(5, raw.Get16(raw.Field(raw.Parent, 259) + 8));
        Assert.Equal(2, raw.Get16(raw.Field(raw.Parent, 317) + 8));
        Assert.Equal(TiffKind.Standard, FtifReader.Probe(output, TiffFixture.ReadOptions));
        var read = FtifReader.ReadFirstPage(output, TiffFixture.ReadOptions, out Dpi dpi, TiffFixture.Ct);
        Assert.Equal(doc.Dpi, dpi);
        TiffFixture.SamePixels(doc.Composite, read);
        Assert.NotEqual(doc.BaseImage.ComputeSha256(), read.ComputeSha256());
        Assert.Throws<ArgumentException>(() =>
            TiffEncoder.Write(output, doc.Composite, doc.Dpi, TiffFixture.WriteOptions, TiffFixture.Ct));
        Assert.Equal(raw.Bytes, output.ToArray());
    }

    [Theory]
    [InlineData(7, 1)]
    [InlineData(2, 300)]
    [InlineData(2, 11)]
    public void IgnoresUnrelatedPrivateSignatureTags(int type, int count)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var sample = TiffFixture.Encode(doc);
        var raw = new ClassicTiff([.. sample, .. new byte[count]]);
        int entry = raw.Field(raw.Parent, 65000);
        raw.Set16(entry + 2, (ushort)type);
        raw.Set32(entry + 4, (uint)count);
        raw.Set32(entry + 8, (uint)sample.Length);
        using var input = new MemoryStream(raw.Bytes);

        Assert.Equal(TiffKind.Standard, FtifReader.Probe(input, TiffFixture.ReadOptions));
        TiffFixture.SamePixels(doc.Composite,
            FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct));
    }

    [Theory]
    [InlineData(1, "123456", 3)]
    [InlineData(2, "321654", 3)]
    [InlineData(3, "654321", 3)]
    [InlineData(4, "456123", 3)]
    [InlineData(5, "142536", 2)]
    [InlineData(6, "415263", 2)]
    [InlineData(7, "635241", 2)]
    [InlineData(8, "362514", 2)]
    public void ReadsAllOrientationsFromTheFirstPageAndSwapsDpiAxes(int orientation, string expected, int width)
    {
        using var input = Fixture("wb4", tiff =>
        {
            SetFields(tiff, 3, 2, 8, Photometric.MINISBLACK, 1, (Orientation)orientation);
            Set(tiff, TiffTag.XRESOLUTION, 100);
            Set(tiff, TiffTag.YRESOLUTION, 200);
            Set(tiff, TiffTag.RESOLUTIONUNIT, ResUnit.CENTIMETER);
            WriteStrip(tiff, [1, 2, 3, 4, 5, 6]);
            Assert.True(tiff.WriteDirectory());
            SetFields(tiff, 1, 1, 8, Photometric.MINISBLACK, 1);
            WriteStrip(tiff, [55]);
            Assert.True(tiff.WriteDirectory());
        });

        Assert.Equal(TiffKind.Standard, FtifReader.Probe(input, TiffFixture.ReadOptions));
        var normalized = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out var dpi, TiffFixture.Ct);
        Assert.Equal(width, normalized.Width);
        Assert.Equal(6 / width, normalized.Height);
        Assert.Equal(orientation >= 5 ? new Dpi(508, 254) : new Dpi(254, 508), dpi);
        byte[] all = TiffFixture.Rows(normalized);
        Assert.Equal(expected, new string(Enumerable.Range(0, 6).Select(i => (char)(all[i * 3] + '0')).ToArray()));
    }

    [Fact]
    public void ImportsWhiteIsZeroAndPaletteAndRejects16Bit()
    {
        using var gray = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.MINISWHITE, 1);
            WriteStrip(tiff, [10, 255]);
            Assert.True(tiff.WriteDirectory());
        });

        var grayPixels = FtifReader.ReadFirstPage(gray, TiffFixture.ReadOptions, out var dpi, TiffFixture.Ct);
        Assert.True(grayPixels.GetRow(0).SequenceEqual(new byte[] { 245, 245, 245, 0, 0, 0 }));
        Assert.Equal(new Dpi(96, 96), dpi);

        using var palette = Fixture("wb4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.PALETTE, 1);
            short[] red = new short[256];
            short[] green = new short[256];
            short[] blue = new short[256];
            red[1] = -1;
            green[1] = unchecked((short)(128 * 257));
            blue[2] = 257;
            Set(tiff, TiffTag.COLORMAP, red, green, blue);
            WriteStrip(tiff, [1, 2]);
            Assert.True(tiff.WriteDirectory());
        });

        var palettePixels = FtifReader.ReadFirstPage(palette, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.True(palettePixels.GetRow(0).SequenceEqual(new byte[] { 255, 128, 0, 0, 0, 1 }));

        using var highBit = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 1, 1, 16, Photometric.MINISBLACK, 1);
            WriteStrip(tiff, [1, 2]);
            Assert.True(tiff.WriteDirectory());
        });

        var unsupported = Assert.Throws<FtifException>(() =>
            FtifReader.ReadFirstPage(highBit, TiffFixture.ReadOptions, out _, TiffFixture.Ct));
        Assert.Equal(FtifError.UnsupportedPixels, unsupported.Code);
        Assert.Contains("16 位", unsupported.Message);
    }

    [Theory]
    [InlineData(ExtraSample.ASSOCALPHA, 255)]
    [InlineData(ExtraSample.UNASSALPHA, 128)]
    public void ReadsAlphaMeaningBeforeApplyingStraightPixelRules(ExtraSample alpha, int expectedRed)
    {
        using var input = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.RGB, 4);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)alpha });
            WriteStrip(tiff, [128, 64, 32, 128, 20, 30, 40, 0]);
            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgba32Straight, pixels.Layout);
        Assert.Equal(expectedRed, pixels.GetRow(0)[0]);
        Assert.True(pixels.GetRow(0)[4..].SequenceEqual(new byte[4]));
    }

    [Fact]
    public void DiscardsExtraSamplesWhoseMeaningIsUnspecified()
    {
        // Photoshop 存盘的截图带一个含义未指定的通道（338=0），主流看图库丢弃它、按不透明显示。
        using var rgb = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.RGB, 4);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            WriteStrip(tiff, [128, 64, 32, 0, 20, 30, 40, 255]);
            Assert.True(tiff.WriteDirectory());
        });

        var rgbPixels = FtifReader.ReadFirstPage(rgb, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, rgbPixels.Layout);
        Assert.True(rgbPixels.GetRow(0).SequenceEqual(new byte[] { 128, 64, 32, 20, 30, 40 }));

        using var gray = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.MINISBLACK, 2);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            WriteStrip(tiff, [10, 0, 200, 255]);
            Assert.True(tiff.WriteDirectory());
        });

        var grayPixels = FtifReader.ReadFirstPage(gray, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, grayPixels.Layout);
        Assert.True(grayPixels.GetRow(0).SequenceEqual(new byte[] { 10, 10, 10, 200, 200, 200 }));
    }

    [Fact]
    public void DiscardsUnspecifiedExtraSampleFromSeparatePlanes()
    {
        using var input = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.RGB, 4, planar: PlanarConfig.SEPARATE);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            byte[][] planes = [[128, 20], [64, 30], [32, 40], [0, 255]];
            for (int plane = 0; plane < planes.Length; plane++)
                Assert.Equal(2, tiff.WriteEncodedStrip(plane, planes[plane], 2));
            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, pixels.Layout);
        Assert.True(pixels.GetRow(0).SequenceEqual(new byte[] { 128, 64, 32, 20, 30, 40 }));
    }

    [Fact]
    public void DiscardsUnspecifiedExtraSampleFromGraySeparatePlanes()
    {
        // 灰度＋平面分离：被丢弃的附加平面不能盖掉灰度像素。
        using var input = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.MINISBLACK, 2, planar: PlanarConfig.SEPARATE);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            byte[][] planes = [[10, 20], [0, 255]];
            for (int plane = 0; plane < planes.Length; plane++)
                Assert.Equal(2, tiff.WriteEncodedStrip(plane, planes[plane], 2));
            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, pixels.Layout);
        Assert.True(pixels.GetRow(0).SequenceEqual(new byte[] { 10, 10, 10, 20, 20, 20 }));
    }

    [Theory]
    [InlineData(ExtraSample.ASSOCALPHA, 20)]
    [InlineData(ExtraSample.UNASSALPHA, 10)]
    public void KeepsAlphaFromGraySeparatePlanes(ExtraSample alpha, byte expectedGray)
    {
        // 护栏：含义 1（关联 alpha）读取时反预乘，含义 2（未关联）原样保留；
        // 两者在灰度＋平面分离时都必须写入 alpha，不受丢弃未指定通道的路径影响。
        using var input = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.MINISBLACK, 2, planar: PlanarConfig.SEPARATE);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)alpha });
            byte[][] planes = [[10, 20], [128, 255]];
            for (int plane = 0; plane < planes.Length; plane++)
                Assert.Equal(2, tiff.WriteEncodedStrip(plane, planes[plane], 2));
            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgba32Straight, pixels.Layout);
        Assert.True(pixels.GetRow(0).SequenceEqual(
            new byte[] { expectedGray, expectedGray, expectedGray, 128, 20, 20, 20, 255 }));
    }

    [Fact]
    public void DiscardsUnspecifiedExtraSampleWhenOrientationIsApplied()
    {
        // 存成 1×2、方向 6：读出 2×1，存储的第 2 行落到第 1 列，所以第二个像素在前。
        using var input = Fixture("wb4", tiff =>
        {
            SetFields(tiff, 1, 2, 8, Photometric.RGB, 4, (Orientation)6);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            WriteStrip(tiff, [128, 64, 32, 0, 20, 30, 40, 255]);
            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, pixels.Layout);
        Assert.Equal(2, pixels.Width);
        Assert.Equal(1, pixels.Height);
        Assert.True(pixels.GetRow(0).SequenceEqual(new byte[] { 20, 30, 40, 128, 64, 32 }));
    }

    [Fact]
    public void DiscardsUnspecifiedExtraSampleFromTiledSeparatePlanes()
    {
        using var input = Fixture("wb4", tiff =>
        {
            SetFields(tiff, 19, 17, 8, Photometric.RGB, 4, planar: PlanarConfig.SEPARATE);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNSPECIFIED });
            Set(tiff, TiffTag.TILEWIDTH, 16);
            Set(tiff, TiffTag.TILELENGTH, 16);
            Set(tiff, TiffTag.COMPRESSION, Compression.LZW);
            for (int plane = 0; plane < 4; plane++)
            {
                for (int tile = 0; tile < 4; tile++)
                {
                    // 被丢弃的平面填 0：若被当成透明通道，整张图会变黑。
                    byte[] data = new byte[256];
                    Array.Fill(data, (byte)(plane == 3 ? 0 : 100 + 10 * plane + tile));
                    Assert.Equal(data.Length, tiff.WriteEncodedTile(plane * 4 + tile, data, data.Length));
                }
            }

            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, pixels.Layout);
        Assert.True(pixels.GetRow(0)[..3].SequenceEqual(new byte[] { 100, 110, 120 }));
        Assert.True(pixels.GetRow(0)[^3..].SequenceEqual(new byte[] { 101, 111, 121 }));
        Assert.True(pixels.GetRow(16)[..3].SequenceEqual(new byte[] { 102, 112, 122 }));
        Assert.True(pixels.GetRow(16)[^3..].SequenceEqual(new byte[] { 103, 113, 123 }));
    }

    [Fact]
    public void StillRejectsExtraSamplesWithUnknownMeaning()
    {
        using var written = Fixture("wl4", tiff =>
        {
            SetFields(tiff, 2, 1, 8, Photometric.RGB, 4);
            Set(tiff, TiffTag.EXTRASAMPLES, 1, new short[] { (short)ExtraSample.UNASSALPHA });
            WriteStrip(tiff, [1, 2, 3, 4, 5, 6, 7, 8]);
            Assert.True(tiff.WriteDirectory());
        });

        // LibTiff 的写入口只认 0/1/2，未知含义（3）只能直接改目录。
        var raw = new ClassicTiff(written.ToArray());
        raw.Set16(raw.Field(raw.Parent, 338) + 8, 3);
        using var input = new MemoryStream(raw.Bytes);

        var unsupported = Assert.Throws<FtifException>(() =>
            FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct));
        Assert.Equal(FtifError.UnsupportedPixels, unsupported.Code);
        Assert.Contains("额外样本含义 3", unsupported.Message);
    }

    [Fact]
    public void ProjectImagesKeepRejectingUnspecifiedExtraSamples()
    {
        // 工程像素按 v1 约定只接受透明通道（338=2）；放宽只针对普通 TIFF。
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgba32Straight));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        raw.Set16(raw.Field(raw.Parent, 338) + 8, (ushort)ExtraSample.UNSPECIFIED);
        using var input = new MemoryStream(raw.Bytes);

        var opened = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);

        Assert.Equal(FtifState.RebuildComposite, opened.State);
        Assert.Contains(FtifError.UnsupportedPixels, opened.Warnings);
        TiffFixture.SamePixels(doc.BaseImage, opened.BaseImage);
        Assert.Throws<FtifException>(() => FtifReader.Verify(new MemoryStream(raw.Bytes), TiffFixture.ReadOptions, TiffFixture.Ct));
    }

    [Fact]
    public void ReadsTiledSeparatePlanarRgbIncludingPartialEdgeTiles()
    {
        using var input = Fixture("wb4", tiff =>
        {
            SetFields(tiff, 19, 17, 8, Photometric.RGB, 3, planar: PlanarConfig.SEPARATE);
            Set(tiff, TiffTag.TILEWIDTH, 16);
            Set(tiff, TiffTag.TILELENGTH, 16);
            Set(tiff, TiffTag.COMPRESSION, Compression.LZW);
            for (int plane = 0; plane < 3; plane++)
            {
                for (int tile = 0; tile < 4; tile++)
                {
                    byte[] data = new byte[256];
                    Array.Fill(data, (byte)(100 + 10 * plane + tile));
                    Assert.Equal(data.Length, tiff.WriteEncodedTile(plane * 4 + tile, data, data.Length));
                }
            }

            Assert.True(tiff.WriteDirectory());
        });

        var pixels = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.True(pixels.GetRow(0)[..3].SequenceEqual(new byte[] { 100, 110, 120 }));
        Assert.True(pixels.GetRow(0)[^3..].SequenceEqual(new byte[] { 101, 111, 121 }));
        Assert.True(pixels.GetRow(16)[..3].SequenceEqual(new byte[] { 102, 112, 122 }));
        Assert.True(pixels.GetRow(16)[^3..].SequenceEqual(new byte[] { 103, 113, 123 }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadsBigTiffWith64BitStripTables(bool littleEndian)
    {
        // 独立构建 BigTIFF 目录；2.4.660 的写接口生成的大端 BigTIFF 文件头不符合规范。
        byte[] source = new byte[270];
        source[0] = source[1] = littleEndian ? (byte)'I' : (byte)'M';
        Put(2, 2, 43);
        Put(4, 2, 8);
        Put(8, 8, 16);
        Put(16, 8, 10);
        (int Tag, int Type, int Count, int Value)[] fields =
        [
            (256, 3, 1, 3), (257, 3, 1, 2), (258, 3, 1, 8), (259, 3, 1, 1), (262, 3, 1, 1),
            (273, 16, 2, 232), (277, 3, 1, 1), (278, 3, 1, 1), (279, 16, 2, 248), (284, 3, 1, 1)
        ];
        for (int i = 0; i < fields.Length; i++)
        {
            var (tag, type, count, value) = fields[i];
            int entry = 24 + i * 20;
            Put(entry, 2, (ulong)tag);
            Put(entry + 2, 2, (ulong)type);
            Put(entry + 4, 8, (ulong)count);
            Put(entry + 12, type == 3 ? 2 : 8, (ulong)value);
        }

        Put(232, 8, 264);
        Put(240, 8, 267);
        Put(248, 8, 3);
        Put(256, 8, 3);
        new byte[] { 16, 17, 18, 19, 20, 21 }.CopyTo(source, 264);
        using var input = new MemoryStream(source);
        Assert.Equal(TiffKind.Standard, FtifReader.Probe(input, TiffFixture.ReadOptions));
        var image = FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct);
        Assert.True(image.GetRow(0).SequenceEqual(new byte[] { 16, 16, 16, 17, 17, 17, 18, 18, 18 }));
        Assert.True(image.GetRow(1).SequenceEqual(new byte[] { 19, 19, 19, 20, 20, 20, 21, 21, 21 }));

        void Put(int offset, int width, ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            if (!littleEndian)
                bytes[..width].Reverse();
            bytes[..width].CopyTo(source.AsSpan(offset));
        }
    }

    internal static MemoryStream Fixture(string mode, Action<NativeTiff> write)
    {
        var output = new MemoryStream();
        using var tiff = NativeTiff.ClientOpen("fixture", mode, output, new LeaveOpen());
        Assert.NotNull(tiff);
        write(tiff);
        return output;
    }

    internal static void SetFields(NativeTiff tiff, int width, int height, int depth, Photometric photometric,
        int samples, Orientation orientation = Orientation.TOPLEFT, PlanarConfig planar = PlanarConfig.CONTIG)
    {
        Set(tiff, TiffTag.IMAGEWIDTH, width);
        Set(tiff, TiffTag.IMAGELENGTH, height);
        Set(tiff, TiffTag.BITSPERSAMPLE, depth);
        Set(tiff, TiffTag.SAMPLESPERPIXEL, samples);
        Set(tiff, TiffTag.PHOTOMETRIC, photometric);
        Set(tiff, TiffTag.PLANARCONFIG, planar);
        Set(tiff, TiffTag.ORIENTATION, orientation);
        Set(tiff, TiffTag.ROWSPERSTRIP, height);
    }

    internal static void Set(NativeTiff tiff, TiffTag tag, params object[] values) =>
        Assert.True(tiff.SetField(tag, values), $"标签 {tag}");

    internal static void WriteStrip(NativeTiff tiff, byte[] bytes) =>
        Assert.Equal(bytes.Length, tiff.WriteEncodedStrip(0, bytes, bytes.Length));

    private sealed class LeaveOpen : TiffStream
    {
        public override void Close(object clientData) { }
    }
}
