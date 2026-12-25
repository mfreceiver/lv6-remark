using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>覆盖格式分派、修复状态和带方向、行跨度的像素转换。</summary>
public sealed class ImageImportTests
{
    [Fact]
    public void CancelledRgbConversionPropagatesTheOriginalToken()
    {
        var pixels = new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[3]);
        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
        {
            using var bitmap = PixelBridge.ToBitmap(pixels, token);
        });
        Assert.Equal(token, error.CancellationToken);
    }

    [Theory]
    [InlineData(ImportPurpose.Edit)]
    [InlineData(ImportPurpose.Preview)]
    [InlineData(ImportPurpose.Thumbnail)]
    public async Task OrdinaryTiffRequiresATiffExtension(ImportPurpose purpose)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllBytes(f.Source, TiffHeader(false));
        f.Codec.Kind = TiffKind.Standard;
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        // 普通 TIFF 冒充其他扩展名：先经受上限约束的首帧读取验证，再提示按实际格式更名（D165）。
        var mismatch = await Assert.ThrowsAsync<ExtensionMismatchException>(() =>
            dispatcher.OpenAsync(new ImportRequest(f.Source, purpose), ct));
        Assert.Equal("TIF", mismatch.DetectedFormat);
        Assert.Equal(".tif", mismatch.SuggestedExtension);
        Assert.Equal(f.Source, mismatch.SourcePath);
        Assert.Equal(1, f.Codec.PlainReads);
    }

    [Fact]
    public async Task ProjectPreviewShowsTheVerifiedTraceCount()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var pixels = PersistenceFixture.Pixels;
        var trace = PersistenceFixture.Trace(pixels.Width, pixels.Height,
            [new RectangleAnnotation(), new HighlightAnnotation()]);
        var limits = PersistenceFixture.Limits;
        var codec = new FtifCodec(limits);
        using (var file = File.Create(f.Target))
            codec.Write(file, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels, ct), trace,
                PersistenceFixture.DefaultDpi, "1.0"), ct);
        var dispatcher = new ImageImportDispatcher(codec, PersistenceFixture.Serializer, limits);
        var result = await dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Preview), ct);
        Assert.Equal(2, Assert.IsType<DisplayImage>(result).Info.AnnotationCount);
    }

    [Fact]
    public async Task Import_SignatureExtensionAndFirstPage()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var pixels = PersistenceFixture.Pixels;
        var trace = PersistenceFixture.Trace(pixels.Width, pixels.Height, [new RectangleAnnotation()]);
        f.Codec.Project = new FtifReadResult(FtifState.Editable, pixels, pixels, null, trace, null,
            new Dpi(120, 144), "1.0", []);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        string disguisedProject = Path.Combine(f.Folder, "renamed.TiF");
        File.WriteAllBytes(disguisedProject, TiffHeader(false));
        var project = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(disguisedProject, ImportPurpose.Edit), ct));
        Assert.True(project.IsFtifProject);
        Assert.False(project.FlatReadOnly);
        Assert.Single(project.Objects);
        Assert.Equal(1, project.Info.AnnotationCount);
        Assert.Equal(new Dpi(120, 144), project.Dpi);
        Assert.Equal(f.Files.GetStamp(disguisedProject), project.OpeningStamp);

        string unsignedFtif = Path.Combine(f.Folder, "unsigned.ftif");
        File.WriteAllBytes(unsignedFtif, TiffHeader(true));
        f.Codec.Kind = TiffKind.Standard;
        var plain = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(unsignedFtif, ImportPurpose.Edit), ct));
        Assert.False(plain.IsFtifProject);
        Assert.Empty(plain.Objects);
        Assert.Equal(0, plain.Info.AnnotationCount);
        Assert.Contains("未找到工程签名", plain.Notice);
        Assert.Contains("已导入第一页", plain.Notice);
        Assert.Equal(new Dpi(110, 125), plain.Dpi);
        Assert.Equal(1, f.Codec.ProjectReads);
        Assert.Equal(1, f.Codec.PlainReads);
    }

    [Fact]
    public async Task Import_PreviewAndThumbnailReadOnlyTheDisplayPages()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var pixels = PersistenceFixture.Pixels;
        f.Codec.Project = new FtifReadResult(FtifState.Editable, null, pixels, null, default, null,
            new Dpi(96, 96), "1.0", []);
        f.Codec.Thumbnail = PixelBridge.OnWhite(PixelBridge.Resize(pixels, 8, ct), ct);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        File.WriteAllBytes(f.Target, TiffHeader(false));

        var thumbnail = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Thumbnail), ct));
        Assert.Equal(8, thumbnail.Pixels.Width);
        Assert.Equal(16, thumbnail.Info.Width);
        Assert.Null(thumbnail.Info.AnnotationCount);
        var preview = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Preview, 12), ct));
        Assert.Equal(12, preview.Pixels.Width);
        Assert.Equal(16, preview.Info.Width);
        Assert.Equal(0, f.Codec.ProjectReads);
        Assert.Equal(1, f.Codec.CompositeReads);
        Assert.Equal(1, f.Codec.ThumbnailReads);

        f.Codec.Thumbnail = null;
        var rebuilt = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Thumbnail, 4), ct));
        Assert.Equal(4, rebuilt.Pixels.Width);
        Assert.Equal(2, f.Codec.CompositeReads);
        Assert.Equal(2, f.Codec.ThumbnailReads);
    }

    [Fact]
    public async Task ImportMetadataReadsOnlyTheFileHeader()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var pixels = PersistenceFixture.Pixels;
        f.Codec.Project = new FtifReadResult(FtifState.Editable, null, pixels, null, default, null,
            new Dpi(96, 96), "1.0", []);
        f.Codec.Thumbnail = PixelBridge.OnWhite(PixelBridge.Resize(pixels, 8, ct), ct);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        string project = Path.Combine(f.Folder, "project.ftif");
        File.WriteAllBytes(project, TiffHeader(false));

        // 折叠态只读文件头：尺寸来自 TIFF 目录，不读合成图、缩略图或首页像素，也不读轨迹。
        var projectMetadata = Assert.IsType<MetadataImage>(
            await dispatcher.OpenAsync(new ImportRequest(project, ImportPurpose.Metadata), ct));
        Assert.Equal((16, 16), (projectMetadata.Info.Width, projectMetadata.Info.Height));
        Assert.Equal(new FileInfo(project).Length, projectMetadata.Info.FileBytes);
        Assert.Null(projectMetadata.Info.AnnotationCount);
        Assert.True(projectMetadata.IsFtifProject);
        Assert.Equal((0, 0, 0), (f.Codec.ProjectReads, f.Codec.CompositeReads, f.Codec.ThumbnailReads));

        f.Codec.Kind = TiffKind.Standard;
        string scan = Path.Combine(f.Folder, "scan.tif");
        File.WriteAllBytes(scan, TiffHeader(false));
        var plainMetadata = Assert.IsType<MetadataImage>(
            await dispatcher.OpenAsync(new ImportRequest(scan, ImportPurpose.Metadata), ct));
        Assert.Equal((16, 16), (plainMetadata.Info.Width, plainMetadata.Info.Height));
        Assert.False(plainMetadata.IsFtifProject);
        Assert.Equal(0, f.Codec.PlainReads);
    }

    [Fact]
    public async Task ImportMetadataKeepsTheRejectionsOfDecoding()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        f.Codec.Kind = TiffKind.Standard;
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        string deep = Path.Combine(f.Folder, "deep.png");
        File.WriteAllBytes(deep, SixteenBitPng());
        string disguised = Path.Combine(f.Folder, "photo.tif");
        File.WriteAllBytes(disguised, Encode("png"));
        string unknown = Path.Combine(f.Folder, "note.txt");
        File.WriteAllText(unknown, "not an image");

        // 16 位 PNG 保留自己的拒绝理由，且不是扩展名不符。
        var deepError = await Assert.ThrowsAsync<NotSupportedException>(() =>
            dispatcher.OpenAsync(new ImportRequest(deep, ImportPurpose.Metadata), ct));
        Assert.IsNotType<ExtensionMismatchException>(deepError);
        Assert.Contains("PNG", deepError.Message);

        // 冒充其他扩展名的格式仍按实际格式提示更名；无法识别的文件仍是“不支持”。
        var mismatch = await Assert.ThrowsAsync<ExtensionMismatchException>(() =>
            dispatcher.OpenAsync(new ImportRequest(disguised, ImportPurpose.Metadata), ct));
        Assert.Equal(("PNG", ".png"), (mismatch.DetectedFormat, mismatch.SuggestedExtension));
        Assert.Equal(0, f.Codec.PlainReads);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            dispatcher.OpenAsync(new ImportRequest(unknown, ImportPurpose.Metadata), ct));

        // 超过像素上限的 TIFF 与光栅图在读到尺寸后即拒绝，不等到解码。
        var small = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, new FtifLimits(MaxPixels: 8));
        string largeScan = Path.Combine(f.Folder, "large.tif");
        File.WriteAllBytes(largeScan, TiffHeader(false));
        string largePng = Path.Combine(f.Folder, "large.png");
        File.WriteAllBytes(largePng, Encode("png"));
        foreach (string path in new[] { largeScan, largePng })
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                small.OpenAsync(new ImportRequest(path, ImportPurpose.Metadata), ct));
            Assert.Contains("大小", error.Message);
        }
    }

    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task ImportPreviewTierDecodesAtTheRequestedEdgeAndKeepsTheOriginalSize(string format)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        string path = Path.Combine(f.Folder, "photo." + (format == "jpeg" ? "jpg" : "png"));
        File.WriteAllBytes(path, Encode(format));

        // 分级预览与缩略图走同一条带上限的读取：位图落在目标边长，尺寸信息仍是原图，像素内容不被改写。
        var tier = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Preview, 4), ct));
        Assert.Equal((4, 2), (tier.Pixels.Width, tier.Pixels.Height));
        Assert.Equal((8, 4), (tier.Info.Width, tier.Info.Height));
        Assert.Null(tier.Notice);

        // 不带边长的预览仍是原尺寸。
        var full = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Preview), ct));
        Assert.Equal((8, 4), (full.Pixels.Width, full.Pixels.Height));
        Assert.Equal((8, 4), (full.Info.Width, full.Info.Height));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("invalid")]
    [InlineData("future")]
    [InlineData("rebuild")]
    [InlineData("both")]
    public async Task Import_RecoveryPreservesReadableBranch(string fault)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllBytes(f.Target, TiffHeader(false));
        var pixels = PersistenceFixture.Pixels;
        var trace = PersistenceFixture.Trace(pixels.Width, pixels.Height, [new RectangleAnnotation()]);
        var state = fault switch
        {
            "future" => FtifState.FlatReadOnly,
            "rebuild" or "both" => FtifState.RebuildComposite,
            _ => FtifState.Editable
        };
        if (fault == "unknown")
            trace = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(trace).Replace("\"Rectangle\"", "\"FutureShape\""));
        if (fault is "invalid" or "both")
            trace = "malformed"u8.ToArray();
        f.Codec.Project = new FtifReadResult(state, state == FtifState.FlatReadOnly ? null : pixels,
            state == FtifState.RebuildComposite ? null : pixels, null, trace, null, new Dpi(96, 96), "1.0",
            fault == "future" ? [FtifError.UnsupportedVersion] : []);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        if (fault == "both")
        {
            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
                dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Edit), ct));
            return;
        }

        var candidate = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(f.Target, ImportPurpose.Edit), ct));
        Assert.True(candidate.IsFtifProject);
        Assert.Equal(fault == "rebuild", candidate.NeedsCompositeRebuild);
        Assert.Equal(fault != "rebuild", candidate.FlatReadOnly);
        Assert.Equal(fault == "rebuild" ? 1 : 0, candidate.Objects.Count);
        Assert.NotNull(candidate.Notice);
        if (fault == "unknown")
            Assert.Equal("FutureShape", candidate.TraceCompatibility?.Discriminator);
    }

    [Fact]
    public async Task Import_PngDensityAndContentOverrideRasterSuffix()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        using var bmp = new SKBitmap(8, 4);
        bmp.Erase(new SKColor(255, 0, 0, 128));
        using var encoded = bmp.Encode(SKEncodedImageFormat.Png, 100);
        byte[] image = encoded.ToArray();
        byte[] density = Convert.FromHexString("00000009704859730000271000001388010B12925B");
        // pHYs 在 IHDR 之后插入，CRC 由测试独立生成。
        BinaryPrimitives.WriteUInt32BigEndian(density.AsSpan(17), PngCrc(density.AsSpan(4, 13)));
        File.WriteAllBytes(f.Source, [.. image.AsSpan(0, 33), .. density, .. image.AsSpan(33)]);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var source = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(f.Source, ImportPurpose.Edit), ct));
        Assert.False(source.IsFtifProject);
        Assert.Equal(254, source.Dpi.X, 8);
        Assert.Equal(127, source.Dpi.Y, 8);
        Assert.Equal(new byte[] { 255, 0, 0, 128 }, source.BaseOrFlat.GetRow(0)[..4].ToArray());
        var thumbnail = Assert.IsType<DisplayImage>(await dispatcher.OpenAsync(new ImportRequest(f.Source, ImportPurpose.Thumbnail, 2), ct));
        Assert.Equal((8, 4), (thumbnail.Info.Width, thumbnail.Info.Height));
        Assert.Equal((2, 1), (thumbnail.Pixels.Width, thumbnail.Pixels.Height));

        // 同一张 PNG 冒充 .JPG：密度与内容不再被静默解码，而是提示按实际格式更名（D165）。
        string mislabeled = Path.Combine(f.Folder, "photo.JPG");
        File.WriteAllBytes(mislabeled, File.ReadAllBytes(f.Source));
        var mismatch = await Assert.ThrowsAsync<ExtensionMismatchException>(() =>
            dispatcher.OpenAsync(new ImportRequest(mislabeled, ImportPurpose.Edit), ct));
        Assert.Equal("PNG", mismatch.DetectedFormat);
        Assert.Equal(".png", mismatch.SuggestedExtension);
        Assert.Equal(".jpg", mismatch.ClaimedExtension);
        Assert.Equal(mislabeled, mismatch.SourcePath);
    }

    [Fact]
    public async Task Import_JpegOrientationAndDpiAxesApplyOnce()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        using var bitmap = new SKBitmap(32, 16, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(new SKRect(16, 0, 32, 16), paint);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 100);
        byte[] jpeg = encoded.ToArray();
        byte[] exif = ExifWithOrientationAndDensity();
        string path = Path.ChangeExtension(f.Source, ".jpeg");
        File.WriteAllBytes(path, [.. jpeg.AsSpan(0, 2), .. exif, .. jpeg.AsSpan(2)]);

        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        var imported = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.Equal((16, 32), (imported.Info.Width, imported.Info.Height));
        Assert.Equal(new Dpi(240, 150), imported.Dpi);
        Assert.True(imported.BaseOrFlat.GetRow(5)[15] > 240);
        Assert.True(imported.BaseOrFlat.GetRow(25)[17] > 240);
    }

    [Theory]
    [InlineData(PixelLayout.Rgb24)]
    [InlineData(PixelLayout.Rgba32Straight)]
    public void DisplayRowsMatchWorkingBitmapWithoutTouchingPadding(PixelLayout layout)
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] rows = layout == PixelLayout.Rgb24
            ? [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]
            : [1, 2, 3, 0, 255, 128, 7, 128, 5, 6, 7, 255, 0, 99, 202, 17];
        var pixels = new PixelBuffer(2, 2, layout, rows);
        using var expected = PixelBridge.ToBitmap(pixels, ct);
        var actual = new byte[20];
        actual.AsSpan().Fill(0xA5);
        PixelBridge.WriteDisplayRows(pixels, actual, 12, ct);
        Assert.Equal(expected.GetPixelSpan().Slice(0, 8).ToArray(), actual[..8]);
        Assert.Equal(expected.GetPixelSpan().Slice(expected.RowBytes, 8).ToArray(), actual[12..]);
        byte[] firstRow = layout == PixelLayout.Rgb24
            ? [3, 2, 1, 255, 6, 5, 4, 255]
            : [0, 0, 0, 0, 4, 64, 128, 128];
        Assert.Equal(firstRow, actual[..8]);
        Assert.All(actual[8..12], b => Assert.Equal((byte)0xA5, b));
        Assert.Throws<ArgumentException>(() => PixelBridge.WriteDisplayRows(pixels, actual, 7, ct));
        Assert.Throws<ArgumentException>(() => PixelBridge.WriteDisplayRows(pixels, actual, 13, ct));
        Assert.Throws<OperationCanceledException>(() =>
            PixelBridge.WriteDisplayRows(pixels, actual, 12, new CancellationToken(true)));
    }

    [Fact]
    public void PixelBridge_ActualStrideAndStraightAlpha()
    {
        var info = new SKImageInfo(3, 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info, 20);
        for (int y = 0; y < 2; y++)
        {
            byte[] row = [0, 0, 128, 128, 255, 0, 0, 255, 23, 45, 99, 0, 0xA5, 0xA5, 0xA5, 0xA5];
            Marshal.Copy(row, 0, bitmap.GetPixels() + y * bitmap.RowBytes, y == 0 ? row.Length : 12);
        }
        var ct = TestContext.Current.CancellationToken;
        var canonical = PixelBridge.FromBitmap(bitmap, ct: ct);
        Assert.Equal(12, canonical.Stride);
        Assert.Equal(new byte[] { 255, 0, 0, 128, 0, 0, 255, 255, 0, 0, 0, 0 }, canonical.GetRow(1).ToArray());
        using var work = PixelBridge.ToBitmap(canonical, ct);
        Assert.Equal(canonical.ComputeSha256(), PixelBridge.FromBitmap(work, ct: ct).ComputeSha256());
        var white = PixelBridge.OnWhite(canonical, ct);
        Assert.Equal(new byte[] { 255, 127, 127, 0, 0, 255, 255, 255, 255 }, white.GetRow(0).ToArray());
    }

    [Theory]
    [InlineData(1, "123456")]
    [InlineData(2, "214365")]
    [InlineData(3, "654321")]
    [InlineData(4, "563412")]
    [InlineData(5, "135246")]
    [InlineData(6, "531642")]
    [InlineData(7, "642531")]
    [InlineData(8, "246135")]
    public void PixelBridge_AllEncodedOrigins(int orientation, string expected)
    {
        using var bitmap = new SKBitmap(2, 3, SKColorType.Bgra8888, SKAlphaType.Opaque);
        for (int i = 0; i < 6; i++)
            bitmap.SetPixel(i % 2, i / 2, new SKColor((byte)('1' + i), 0, 0));
        var rotated = PixelBridge.FromBitmap(bitmap, origin: (SKEncodedOrigin)orientation, ct: TestContext.Current.CancellationToken);
        string labels = string.Concat(Enumerable.Range(0, rotated.Height).SelectMany(y =>
            rotated.GetRow(y).ToArray().Where((_, i) => i % 3 == 0).Select(value => (char)value)));
        Assert.Equal(expected, labels);
        Assert.Equal(orientation >= 5 ? (3, 2) : (2, 3), (rotated.Width, rotated.Height));
    }

    public static TheoryData<string, string, string, string> DisguisedImages => new()
    {
        // 实际格式，冒充的扩展名，识别出的格式，建议的扩展名
        { "png", ".tif", "PNG", ".png" },
        { "png", ".tiff", "PNG", ".png" },
        { "png", ".ftif", "PNG", ".png" },
        { "png", ".jpg", "PNG", ".png" },
        { "png", ".bmp", "PNG", ".png" },
        { "jpg", ".tif", "JPG", ".jpg" },
        { "jpg", ".tiff", "JPG", ".jpg" },
        { "jpg", ".ftif", "JPG", ".jpg" },
        { "jpg", ".png", "JPG", ".jpg" },
        { "jpg", ".bmp", "JPG", ".jpg" },
        { "bmp", ".tif", "BMP", ".bmp" },
        { "bmp", ".tiff", "BMP", ".bmp" },
        { "bmp", ".ftif", "BMP", ".bmp" },
        { "bmp", ".png", "BMP", ".bmp" },
        { "bmp", ".jpg", "BMP", ".bmp" },
        { "tiff", ".png", "TIF", ".tif" },
        { "tiff", ".jpg", "TIF", ".tif" },
        { "tiff", ".bmp", "TIF", ".tif" },
    };

    [Theory]
    [MemberData(nameof(DisguisedImages))]
    public async Task ImportDisguisedFormatSuggestsRenameForEveryPurpose(string format, string claimed,
        string detected, string suggested)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var codec = new FtifCodec(PersistenceFixture.Limits);
        string path = Path.Combine(f.Folder, "photo" + claimed);
        File.WriteAllBytes(path, format == "tiff" ? SolidTiff() : Encode(format));
        var dispatcher = new ImageImportDispatcher(codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        foreach (ImportPurpose purpose in Enum.GetValues<ImportPurpose>())
        {
            var mismatch = await Assert.ThrowsAsync<ExtensionMismatchException>(() =>
                dispatcher.OpenAsync(new ImportRequest(path, purpose), ct));
            Assert.Equal(detected, mismatch.DetectedFormat);
            Assert.Equal(suggested, mismatch.SuggestedExtension);
            Assert.Equal(claimed, mismatch.ClaimedExtension);
            Assert.Equal(path, mismatch.SourcePath);
            Assert.Equal(claimed == ".ftif", mismatch.ClaimedFtif);
            Assert.Contains("photo" + suggested, mismatch.Message);
            Assert.Equal(new FileInfo(path).Length, mismatch.SourceStamp.Length);
            Assert.NotNull(mismatch.SourceFileId);
        }
    }

    [Fact]
    public async Task ImportDisguisedFormatWithoutExtensionNamesTheMissingExtension()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(f.Folder, "photo");
        File.WriteAllBytes(path, Encode("png"));
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var mismatch = await Assert.ThrowsAsync<ExtensionMismatchException>(() =>
            dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.Equal(string.Empty, mismatch.ClaimedExtension);
        Assert.Equal(".png", mismatch.SuggestedExtension);
        Assert.Contains(Strings.Import_NoExtension, mismatch.Message);
        Assert.Contains("photo.png", mismatch.Message);
    }

    [Theory]
    [InlineData(".jpeg", "jpg")]
    [InlineData(".jpg", "jpg")]
    [InlineData(".PNG", "png")]
    [InlineData(".tiff", "tiff")]
    [InlineData(".tif", "tiff")]
    public async Task ImportMatchingFamilyExtensionsOpenWithoutRenamePrompt(string extension, string format)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        f.Codec.Kind = TiffKind.Standard;
        string path = Path.Combine(f.Folder, "photo" + extension);
        File.WriteAllBytes(path, format == "tiff" ? TiffHeader(false) : Encode(format));
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var imported = Assert.IsType<ImportedDocument>(await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.False(imported.IsFtifProject);
        Assert.Equal(path, imported.Path);
    }

    [Fact]
    public async Task ImportProjectSignatureAlwaysOpensRegardlessOfExtension()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var pixels = PersistenceFixture.Pixels;
        var trace = PersistenceFixture.Trace(pixels.Width, pixels.Height, [new RectangleAnnotation(), new HighlightAnnotation()]);
        var limits = PersistenceFixture.Limits;
        var codec = new FtifCodec(limits);
        using (var file = File.Create(f.Target))
            codec.Write(file, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels, ct), trace,
                PersistenceFixture.DefaultDpi, "1.0"), ct);
        byte[] project = File.ReadAllBytes(f.Target);
        var dispatcher = new ImageImportDispatcher(codec, PersistenceFixture.Serializer, limits);

        // 工程签名永远优先于扩展名：改成任何后缀都按工程打开，从不提示更名（FR-003、D165）。
        foreach (string extension in new[] { ".tif", ".tiff", ".png", ".jpg", ".bmp", ".ftif" })
        {
            string path = Path.Combine(f.Folder, "project" + extension);
            File.WriteAllBytes(path, project);
            var imported = Assert.IsType<ImportedDocument>(
                await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
            Assert.True(imported.IsFtifProject);
            Assert.Equal(path, imported.Path);
        }
    }

    [Fact]
    public async Task ImportUnsignedFtifOpensAsPlainTiffWithoutRenamePrompt()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        File.WriteAllBytes(f.Source, TiffHeader(false));
        f.Codec.Kind = TiffKind.Standard;
        string path = Path.ChangeExtension(f.Source, ".ftif");
        File.Move(f.Source, path);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var imported = Assert.IsType<ImportedDocument>(
            await dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.False(imported.IsFtifProject);
        Assert.Equal(1, f.Codec.PlainReads);
        Assert.Contains("普通 TIFF", imported.Notice);

        // 原尺寸解码入口保持既有边界：无签名 .ftif 仍按不支持处理，且不是更名提示。
        using var input = File.OpenRead(path);
        var plain = Assert.Throws<NotSupportedException>(() =>
            ImageImportDispatcher.DecodeOriginalPlainImage(input, path, PersistenceFixture.Limits, f.Codec, ct));
        Assert.IsNotType<ExtensionMismatchException>(plain);
    }

    public static TheoryData<string, byte[], string?> ForeignFormats => new()
    {
        { "note.txt", "hello world"u8.ToArray(), null },
        { "a.png", [.. "RIFF"u8, 0x24, 0x00, 0x00, 0x00, .. "WEBPVP8 "u8, .. new byte[32]], "WebP" },
        { "a.png", [.. "GIF89a"u8, .. new byte[32]], "GIF" },
        { "a.tif", [.. "%PDF-1.7"u8, .. new byte[32]], "PDF" },
        { "a.tif", [0x50, 0x4B, 0x03, 0x04, .. new byte[32]], "ZIP" },
        { "clip.tif", [0x00, 0x00, 0x00, 0x18, .. "ftypisom"u8, .. new byte[20]], null },
        { "short.png", [0x01, 0x02], null },
        { "empty.tif", [], null },
    };

    [Theory]
    [MemberData(nameof(ForeignFormats))]
    public async Task ImportUnknownFormatsStayUnsupportedWithoutRenameOffer(string name, byte[] content, string? recognized)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(f.Folder, name);
        File.WriteAllBytes(path, content);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.IsNotType<ExtensionMismatchException>(error);
        Assert.Equal(recognized is null
                ? $"无法打开“{path}”。支持的格式为 FTIF、TIFF、JPG、PNG 和 BMP。"
                : ImportMessageFormats.Format(ImportMessageFormats.UnsupportedDetectedFormat, path, recognized), error.Message);
    }

    public static TheoryData<string, byte[]> DamagedDisguisedImages => new()
    {
        // 只有 PNG 签名的截断文件
        { "truncated.tif", Convert.FromHexString("89504E470D0A1A0A") },
        // JPEG 起始标记后全是垃圾字节
        { "fake.png", [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x37, 64)] },
    };

    [Theory]
    [MemberData(nameof(DamagedDisguisedImages))]
    public async Task ImportDamagedDisguisedDataIsNotOfferedForRename(string name, byte[] content)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(f.Folder, name);
        File.WriteAllBytes(path, content);
        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.Contains("图像", error.Message);
    }

    [Fact]
    public async Task ImportDisguisedTiffWithoutPixelStripsIsNotOfferedForRename()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(f.Folder, "missing-strips.png");
        File.WriteAllBytes(path, TiffHeader(false));
        var dispatcher = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits),
            PersistenceFixture.Serializer, PersistenceFixture.Limits);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
        Assert.Contains("图像", error.Message);
    }

    [Fact]
    public void TruncatedLzwStripCannotBeImportedAsACompleteImage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var encoded = new MemoryStream();
        TiffEncoder.Write(encoded, PersistenceFixture.Pixels, new Dpi(96, 96),
            new FtifWriteOptions(PersistenceFixture.Limits), ct);
        var codec = new FtifCodec(PersistenceFixture.Limits);
        Assert.Equal(PersistenceFixture.Pixels.ComputeSha256(), codec.ReadFirstPage(encoded, out _, ct).ComputeSha256());
        byte[] data = encoded.ToArray();
        int directory = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        int fields = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(directory));
        int strip = Assert.Single(Enumerable.Range(0, fields).Select(i => directory + 2 + 12 * i),
            offset => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset)) == 279);
        // 单条带 StripByteCounts 仅保留 LZW 开头，目录及像素尺寸保持完整。
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(strip + 4)));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(strip + 8), 3);
        using var input = new MemoryStream(data);
        var error = Assert.Throws<FtifException>(() => codec.ReadFirstPage(input, out _, ct));
        Assert.Equal(FtifError.CodecFailure, error.Code);
    }

    [Fact]
    public void TiffTruncatedWhenCodecReopensHeaderRejectsTheImage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var encoded = new MemoryStream();
        TiffEncoder.Write(encoded, PersistenceFixture.Pixels, new Dpi(96, 96),
            new FtifWriteOptions(PersistenceFixture.Limits), ct);
        using var input = new TruncatedOnCodecOpen(encoded.ToArray());
        var error = Assert.Throws<FtifException>(() =>
            new FtifCodec(PersistenceFixture.Limits).ReadFirstPage(input, out _, ct));
        Assert.True(input.Truncated);
        Assert.Equal(FtifError.CodecFailure, error.Code);
    }

    private sealed class TruncatedOnCodecOpen(byte[] bytes) : MemoryStream(bytes)
    {
        public bool Truncated { get; private set; }

        // 目录预检通过 Span 读取。编解码器随后从头通过数组读取，模拟此时源文件已截断。
        public override int Read(Span<byte> buffer)
        {
            // MemoryStream 的派生类型默认会转调数组重载，显式调用基类以区分两个阶段。
            var data = new byte[buffer.Length];
            int read = base.Read(data, 0, data.Length);
            data.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == 0)
                Truncated = true;
            return Truncated ? 0 : base.Read(buffer, offset, count);
        }
    }

    [Fact]
    public async Task MatchingPngExtensionStillRejectsIncompletePixelData()
    {
        using var f = new PersistenceFixture();
        var dispatcher = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits),
            PersistenceFixture.Serializer, PersistenceFixture.Limits);
        string path = Path.Combine(f.Folder, "incomplete.png");
        byte[] png = Encode("png");
        int idat = png.AsSpan().IndexOf("IDAT"u8);
        Assert.True(idat > 0);
        // 保留 IDAT 和 zlib 头，确保格式识别成功，只让像素读取失败。
        byte[] truncated = png[..(idat + 6)];
        using var data = SKData.CreateCopy(truncated);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        Assert.Equal(SKEncodedImageFormat.Png, codec.EncodedFormat);
        File.WriteAllBytes(path, truncated);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), TestContext.Current.CancellationToken));
        Assert.Equal("图像数据损坏或不完整。", error.Message);
    }

    [Fact]
    public async Task ImportTruncatedPixelBodiesAreNotOfferedForRename()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits),
            PersistenceFixture.Serializer, PersistenceFixture.Limits);

        byte[] png = Encode("png");
        // 截断到 IDAT 内部（去掉 IEND 和尾部像素数据），确保 SKCodec.Create 可建立但像素解码失败。
        string truncatedPng = Path.Combine(f.Folder, "half.tif");
        File.WriteAllBytes(truncatedPng, png[..48]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(truncatedPng, ImportPurpose.Edit), ct));

        byte[] jpg = Encode("jpg");
        string truncatedJpg = Path.Combine(f.Folder, "half-jpg.png");
        File.WriteAllBytes(truncatedJpg, jpg[..(jpg.Length / 2)]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(truncatedJpg, ImportPurpose.Edit), ct));

        byte[] bmp = SolidBmp();
        string truncatedBmp = Path.Combine(f.Folder, "half-bmp.jpg");
        File.WriteAllBytes(truncatedBmp, bmp[..60]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            dispatcher.OpenAsync(new ImportRequest(truncatedBmp, ImportPurpose.Edit), ct));
    }

    [Fact]
    public async Task ImportSixteenBitPngKeepsItsOwnRejection()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        byte[] png = SixteenBitPng();
        Assert.Equal(16, png[24]);

        var dispatcher = new ImageImportDispatcher(f.Codec, PersistenceFixture.Serializer, PersistenceFixture.Limits);
        foreach (string name in new[] { "deep.png", "deep.tif" })
        {
            string path = Path.Combine(f.Folder, name);
            File.WriteAllBytes(path, png);
            var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
                dispatcher.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct));
            Assert.IsNotType<ExtensionMismatchException>(error);
            Assert.Contains("PNG", error.Message);
        }
    }

    [Fact]
    public void DecodeOriginalPlainImageReportsDisguisedFormats()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        f.Codec.Kind = TiffKind.Standard;
        string png = Path.Combine(f.Folder, "photo.tif");
        File.WriteAllBytes(png, Encode("png"));
        string tiff = Path.Combine(f.Folder, "scan.png");
        File.WriteAllBytes(tiff, TiffHeader(false));

        using (var input = File.OpenRead(png))
        {
            var mismatch = Assert.Throws<ExtensionMismatchException>(() =>
                ImageImportDispatcher.DecodeOriginalPlainImage(input, png, PersistenceFixture.Limits, f.Codec, ct));
            Assert.Equal(("PNG", ".png"), (mismatch.DetectedFormat, mismatch.SuggestedExtension));
            Assert.Equal(new FileInfo(png).Length, mismatch.SourceStamp.Length);
        }

        using (var input = File.OpenRead(tiff))
        {
            var mismatch = Assert.Throws<ExtensionMismatchException>(() =>
                ImageImportDispatcher.DecodeOriginalPlainImage(input, tiff, PersistenceFixture.Limits, f.Codec, ct));
            Assert.Equal(("TIF", ".tif"), (mismatch.DetectedFormat, mismatch.SuggestedExtension));
        }
    }

    private static byte[] Encode(string format)
    {
        if (format == "bmp")
            return SolidBmp();
        using var bitmap = new SKBitmap(8, 4, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Red);
        using var encoded = bitmap.Encode(format == "png" ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 100);
        return encoded.ToArray();
    }

    /// <summary>SkiaSharp 在 Linux 上没有 BMP 编码器：手工写出 8×4 的 24 位蓝色 BMP。</summary>
    private static byte[] SolidBmp()
    {
        const int width = 8, height = 4;
        const int stride = width * 3;
        byte[] data = new byte[54 + stride * height];
        "BM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(2), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(34), (uint)(stride * height));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = 54 + y * stride + x * 3;
                data[i + 2] = 255;
            }
        }

        return data;
    }

    [Fact]
    public async Task RotatedTiffMetadataMatchesDecodedDimensions()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        using var buffer = new MemoryStream();
        TiffEncoder.Write(buffer, new PixelBuffer(3, 7, PixelLayout.Rgb24, new byte[63]), PersistenceFixture.DefaultDpi,
            new FtifWriteOptions(PersistenceFixture.Limits), ct);
        byte[] data = buffer.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(Editor.ProjectRecoveryTests.FindFieldValue(data, 274), 6);
        string path = Path.Combine(f.Folder, "rotated.tif");
        File.WriteAllBytes(path, data);
        var importer = new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits), PersistenceFixture.Serializer, PersistenceFixture.Limits);
        var preview = await importer.OpenAsync(new(path, ImportPurpose.Preview), ct);
        var metadata = await importer.OpenAsync(new(path, ImportPurpose.Metadata), ct);
        Assert.Equal((7, 3), (preview.Info.Width, preview.Info.Height));
        Assert.Equal((7, 3), (metadata.Info.Width, metadata.Info.Height));
    }

    private static byte[] SolidTiff()
    {
        using var buffer = new MemoryStream();
        TiffEncoder.Write(buffer, PersistenceFixture.Pixels, PersistenceFixture.DefaultDpi,
            new FtifWriteOptions(PersistenceFixture.Limits), TestContext.Current.CancellationToken);
        return buffer.ToArray();
    }

    /// <summary>1×1、16 位灰度的合法 PNG（SkiaSharp 不提供 16 位编码）：第 24 字节是样本位深。</summary>
    private static byte[] SixteenBitPng()
    {
        static byte[] Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> content)
        {
            byte[] chunk = new byte[12 + content.Length];
            BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)content.Length);
            type.CopyTo(chunk.AsSpan(4));
            content.CopyTo(chunk.AsSpan(8));
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + content.Length), PngCrc(chunk.AsSpan(4, 4 + content.Length)));
            return chunk;
        }

        byte[] header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1);
        header[8] = 16;
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write([0, 0xFF, 0xFF]);
        return
        [
            .. Convert.FromHexString("89504E470D0A1A0A"),
            .. Chunk("IHDR"u8, header),
            .. Chunk("IDAT"u8, compressed.ToArray()),
            .. Chunk("IEND"u8, []),
        ];
    }

    private static byte[] TiffHeader(bool multiPage)
    {
        byte[] data = new byte[44];
        Convert.FromHexString("49492A00080000000200000104000100000010000000010104000100000010000000").CopyTo(data, 0);
        if (multiPage)
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(34), 38);
        return data;
    }

    private static byte[] ExifWithOrientationAndDensity()
    {
        using var data = new MemoryStream();
        using var exif = new BinaryWriter(data, Encoding.ASCII, leaveOpen: true);
        exif.Write("Exif\0\0II"u8);
        exif.Write((ushort)42);
        exif.Write(8u);
        exif.Write((ushort)4);
        Entry(274, 3, 6);
        Entry(282, 5, 62);
        Entry(283, 5, 70);
        Entry(296, 3, 2);
        exif.Write(0u);
        exif.Write(150u);
        exif.Write(1u);
        exif.Write(240u);
        exif.Write(1u);

        byte[] marker = new byte[data.Length + 4];
        marker[0] = 255;
        marker[1] = 225;
        BinaryPrimitives.WriteUInt16BigEndian(marker.AsSpan(2), (ushort)(data.Length + 2));
        data.ToArray().CopyTo(marker, 4);
        return marker;

        void Entry(ushort tag, ushort type, uint value)
        {
            exif.Write(tag);
            exif.Write(type);
            exif.Write(1u);
            exif.Write(value);
        }
    }

    private static uint PngCrc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        return ~crc;
    }
}
