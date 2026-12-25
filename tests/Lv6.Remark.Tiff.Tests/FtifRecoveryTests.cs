using Xunit;

namespace Lv6.Remark.Tiff.Tests;

/// <summary>验证工程读取的恢复分支、损坏输入与资源上限。</summary>
public sealed class FtifRecoveryTests
{
    [Theory]
    [InlineData("missing-thumbnail", FtifState.Editable, FtifError.InvalidDirectory)]
    [InlineData("invalid-thumbnail", FtifState.Editable, FtifError.InvalidDirectory)]
    [InlineData("aliased-thumbnail", FtifState.Editable, FtifError.InvalidDirectory)]
    [InlineData("invalid-base", FtifState.FlatReadOnly, FtifError.InvalidDirectory)]
    [InlineData("invalid-composite-fields", FtifState.RebuildComposite, FtifError.InvalidDirectory)]
    [InlineData("invalid-composite-strip-table", FtifState.RebuildComposite, FtifError.InvalidDirectory)]
    [InlineData("invalid-composite", FtifState.RebuildComposite, FtifError.InvalidDirectory)]
    [InlineData("invalid-trace", FtifState.FlatReadOnly, FtifError.InvalidTrace)]
    [InlineData("future-version", FtifState.FlatReadOnly, FtifError.UnsupportedVersion)]
    public void RecoversOnlyTheValidatedParts(string mutation, FtifState state, FtifError warning)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        Mutate(raw, mutation);
        var original = raw.Bytes.ToArray();
        using var input = new MemoryStream(raw.Bytes);
        var opened = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);

        Assert.Equal(state, opened.State);
        Assert.Contains(warning, opened.Warnings);
        if (state == FtifState.FlatReadOnly)
        {
            Assert.Null(opened.BaseImage);
            Assert.True(opened.TraceUtf8.IsEmpty);
        }
        else
        {
            TiffFixture.SamePixels(doc.BaseImage, opened.BaseImage);
            Assert.Equal(doc.TraceUtf8.ToArray(), opened.TraceUtf8.ToArray());
        }

        if (state == FtifState.RebuildComposite)
            Assert.Null(opened.Composite);
        else
            TiffFixture.SamePixels(doc.Composite, opened.Composite);

        if (mutation.Contains("thumbnail", StringComparison.Ordinal))
        {
            Assert.Null(opened.Thumbnail);
            Assert.Null(FtifReader.TryReadThumbnail(input, TiffFixture.ReadOptions, TiffFixture.Ct));
        }

        Assert.Throws<FtifException>(() => FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct));
        Assert.Equal(original, raw.Bytes);
    }

    [Theory]
    [InlineData("both-images")]
    [InlineData("invalid-manifest")]
    [InlineData("different-canvas")]
    [InlineData("cyclic-parent")]
    public void RefusesWhenNoCompleteBranchCanBeVerified(string mutation)
    {
        var raw = new ClassicTiff(TiffFixture.Encode(TiffFixture.Document(
            TiffFixture.Pattern(13, 65, PixelLayout.Rgb24))));
        Mutate(raw, mutation);
        using var input = new MemoryStream(raw.Bytes);
        Assert.Throws<FtifException>(() => FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct));
        Assert.Throws<FtifException>(() => FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct));
    }

    [Fact]
    public void MissingSignatureUsesTheFirstPageAndOnlyRecoveryAllowsMissingAppVersion()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        raw.Set16(raw.Field(raw.Parent, 65004), 65005);
        using var input = new MemoryStream(raw.Bytes);
        Assert.Null(FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct).AppVersion);
        Assert.Equal(FtifError.InvalidDirectory, Assert.Throws<FtifException>(() =>
            FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);

        raw.Set16(raw.Field(raw.Parent, 65000), 64999);
        Assert.Equal(TiffKind.Standard, FtifReader.Probe(input, TiffFixture.ReadOptions));
        TiffFixture.SamePixels(doc.Composite, FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct));
        Assert.Throws<FtifException>(() => FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct));
    }

    [Fact]
    public void TraceWhitespaceChangesTheHashButOpaqueObjectTypesArePassedThrough()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        byte[] changed = new byte[doc.TraceUtf8.Length + 1];
        doc.TraceUtf8.Span.CopyTo(changed);
        changed[^1] = (byte)' ';
        byte[] packed = TiffFixture.Compress(changed);
        byte[] extended = [.. raw.Bytes, .. packed];
        int trace = raw.Field(raw.Parent, 65002);
        var edited = new ClassicTiff(extended);
        edited.Set32(trace + 4, (uint)packed.Length);
        edited.Set32(trace + 8, (uint)raw.Bytes.Length);
        using var changedInput = new MemoryStream(extended);
        var result = FtifReader.Read(changedInput, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal(FtifState.FlatReadOnly, result.State);
        Assert.Contains(FtifError.HashMismatch, result.Warnings);

        var futureTrace = """{"annotations":[{"$type":"FutureTool"}]}"""u8.ToArray();
        using var unknownInput = new MemoryStream(TiffFixture.Encode(doc with { TraceUtf8 = futureTrace }));
        result = FtifReader.Read(unknownInput, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal(FtifState.Editable, result.State);
        Assert.Equal(futureTrace, result.TraceUtf8.ToArray());
    }

    [Fact]
    public void ReadModesCanIgnoreDamageInUnrequestedComponents()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        Mutate(raw, "both-images");
        Mutate(raw, "invalid-trace");
        using var input = new MemoryStream(raw.Bytes);
        TiffFixture.SamePixels(doc.Thumbnail, FtifReader.TryReadThumbnail(input, TiffFixture.ReadOptions, TiffFixture.Ct));
        Assert.Throws<FtifException>(() => FtifReader.ReadComposite(input, TiffFixture.ReadOptions, TiffFixture.Ct));

        raw = new ClassicTiff(TiffFixture.Encode(doc));
        Mutate(raw, "invalid-manifest");
        using var noManifest = new MemoryStream(raw.Bytes);
        TiffFixture.SamePixels(doc.Composite, FtifReader.ReadComposite(noManifest, TiffFixture.ReadOptions, TiffFixture.Ct));
    }

    [Fact]
    public void ReadVerifiedCompositeRejectsInvalidManifestAndTamperedComposite()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        using var healthy = new MemoryStream(TiffFixture.Encode(doc));
        TiffFixture.SamePixels(doc.Composite,
            FtifReader.ReadVerifiedComposite(healthy, TiffFixture.ReadOptions, out var dpi, TiffFixture.Ct));
        Assert.Equal(doc.Dpi, dpi);

        var brokenManifest = new ClassicTiff(TiffFixture.Encode(doc));
        Mutate(brokenManifest, "invalid-manifest");
        using var noManifest = new MemoryStream(brokenManifest.Bytes);
        // 保留既有 ReadComposite 的清单损坏恢复语义，严格模式必须拒绝。
        TiffFixture.SamePixels(doc.Composite, FtifReader.ReadComposite(noManifest, TiffFixture.ReadOptions, TiffFixture.Ct));
        noManifest.Position = 0;
        Assert.Throws<FtifException>(() =>
            FtifReader.ReadVerifiedComposite(noManifest, TiffFixture.ReadOptions, out _, TiffFixture.Ct));

        var tampered = new ClassicTiff(TiffFixture.Encode(doc));
        foreach (ushort tag in new ushort[] { 273, 279 })
        {
            int sourceField = tampered.Field(tampered.Child(0), tag);
            int targetField = tampered.Field(tampered.Parent, tag);
            tampered.Bytes.AsSpan(sourceField + 2, 10).CopyTo(tampered.Bytes.AsSpan(targetField + 2));
        }

        using var wrongHash = new MemoryStream(tampered.Bytes);
        Assert.Equal(FtifError.HashMismatch, Assert.Throws<FtifException>(() =>
            FtifReader.ReadVerifiedComposite(wrongHash, TiffFixture.ReadOptions, out _, TiffFixture.Ct)).Code);

        var wrongVersion = new ClassicTiff(TiffFixture.Encode(doc));
        Mutate(wrongVersion, "future-version");
        using var futureStream = new MemoryStream(wrongVersion.Bytes);
        Assert.Equal(FtifError.UnsupportedVersion, Assert.Throws<FtifException>(() =>
            FtifReader.ReadVerifiedComposite(futureStream, TiffFixture.ReadOptions, out _, TiffFixture.Ct)).Code);
    }

    [Fact]
    public void ReadDetectsValidPixelsWithWrongHashAndRejectsSharedStripOffsets()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var changed = new ClassicTiff(TiffFixture.Encode(doc));
        CopyStripReference(changed, changed.Parent, changed.Child(0));
        using var wrongHash = new MemoryStream(changed.Bytes);
        Assert.Equal(FtifError.HashMismatch, Assert.Throws<FtifException>(() =>
            FtifReader.ReadComposite(wrongHash, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);
        Assert.Equal(FtifState.RebuildComposite, FtifReader.Read(wrongHash, TiffFixture.ReadOptions, TiffFixture.Ct).State);

        var same = new ClassicTiff(TiffFixture.Encode(doc with { BaseImage = doc.Composite }));
        CopyStripReference(same, same.Child(0), same.Parent);
        using var shared = new MemoryStream(same.Bytes);
        Assert.Equal(FtifState.FlatReadOnly, FtifReader.Read(shared, TiffFixture.ReadOptions, TiffFixture.Ct).State);
        Assert.Equal(FtifError.InvalidDirectory, Assert.Throws<FtifException>(() =>
            FtifReader.Verify(shared, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);

        static void CopyStripReference(ClassicTiff raw, int target, int source)
        {
            foreach (ushort tag in new ushort[] { 273, 279 })
            {
                int sourceField = raw.Field(source, tag);
                int targetField = raw.Field(target, tag);
                raw.Bytes.AsSpan(sourceField + 2, 10).CopyTo(raw.Bytes.AsSpan(targetField + 2));
            }
        }
    }

    [Fact]
    public void TruncatedDeflateIsInvalidEvenWithTheOriginalManifest()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24), bigTrace: true);
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        int count = raw.Field(raw.Parent, 65002) + 4;
        raw.Set32(count, (uint)raw.Get32(count) - 1);
        using var input = new MemoryStream(raw.Bytes);

        var recovered = FtifReader.Read(input, TiffFixture.ReadOptions, TiffFixture.Ct);
        Assert.Equal(FtifState.FlatReadOnly, recovered.State);
        Assert.Contains(FtifError.InvalidTrace, recovered.Warnings);
        Assert.Equal(FtifError.InvalidTrace, Assert.Throws<FtifException>(() =>
            FtifReader.Verify(input, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);
    }

    [Theory]
    [InlineData("pixels")]
    [InlineData("uncompressed-strips")]
    [InlineData("compressed-strips")]
    [InlineData("decompressed-trace")]
    [InlineData("packed-trace")]
    public void EnforcesConfiguredLimits(string item)
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24), bigTrace: true);
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        var limits = new FtifLimits();
        int parent = raw.Parent;
        int trace = raw.Field(parent, 65002);
        var bounded = item switch
        {
            "pixels" => limits with { MaxPixels = 13 * 65 - 1 },
            "uncompressed-strips" => limits with { MaxStripBytes = 13 * 65 * 3 - 1 },
            "compressed-strips" => limits with { MaxStripBytes = 13 * 65 * 3 },
            "decompressed-trace" => limits with { MaxTraceBytes = doc.TraceUtf8.Length - 1 },
            "packed-trace" => limits with { MaxCompressedTraceBytes = raw.Get32(trace + 4) - 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
        if (item == "compressed-strips")
            raw.Set32(raw.Field(parent, 279) + 8, (uint)bounded.MaxStripBytes + 1);

        using var input = new MemoryStream(raw.Bytes);
        Assert.Equal(FtifError.LimitExceeded, Assert.Throws<FtifException>(() =>
            FtifReader.Verify(input, new FtifReadOptions(bounded), TiffFixture.Ct)).Code);
    }

    [Fact]
    public void SizeBudgetsAndCancellationStopBeforeWritingAndLeaveStreamsOpen()
    {
        using var output = new MemoryStream();
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var limits = new FtifLimits(MaxTraceBytes: doc.TraceUtf8.Length - 1);
        Assert.Equal(FtifError.LimitExceeded, Assert.Throws<FtifException>(() =>
            FtifWriter.Write(output, doc, new FtifWriteOptions(limits), TiffFixture.Ct)).Code);
        Assert.Equal(0, output.Length);

        // 两幅窄长图各拆为 2,100,000 条带，构造只需要约 13 MiB。
        var rows = new byte[3 * 2_100_000];
        var narrow = new PixelBuffer(1, 2_100_000, PixelLayout.Rgb24, rows);
        var tooLarge = doc with { BaseImage = narrow, Composite = narrow, Thumbnail = TiffFixture.Thumbnail(narrow) };
        var ex = Assert.Throws<FtifException>(() => FtifWriter.Write(output, tooLarge,
            TiffFixture.WriteOptions with { TargetStripBytes = 1 }, TiffFixture.Ct));
        Assert.Equal(FtifError.LimitExceeded, ex.Code);
        Assert.Contains("经典 TIFF", ex.Message);
        Assert.Equal(0, output.Length);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TiffFixture.Ct);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            FtifWriter.Write(output, doc, TiffFixture.WriteOptions, cancelled.Token));
        using var input = new MemoryStream(TiffFixture.Encode(doc));
        Assert.Throws<OperationCanceledException>(() =>
            FtifReader.TryReadThumbnail(input, TiffFixture.ReadOptions, cancelled.Token));
        Assert.True(input.CanRead);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public void OversizedCountsOutOfBoundsAndOverlappingOffsetsCannotReachTheCodec()
    {
        var doc = TiffFixture.Document(TiffFixture.Pattern(13, 65, PixelLayout.Rgb24));
        var raw = new ClassicTiff(TiffFixture.Encode(doc));
        raw.Set32(raw.Field(raw.Parent, 273) + 4, uint.MaxValue);
        using var input = new MemoryStream(raw.Bytes);
        Assert.Equal(FtifError.InvalidDirectory, Assert.Throws<FtifException>(() =>
            FtifReader.ReadComposite(input, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);
        raw.Set32(raw.Field(raw.Parent, 273) + 4, 1);
        raw.Set32(raw.Field(raw.Parent, 273) + 8, uint.MaxValue);
        Assert.Equal(FtifError.InvalidDirectory, Assert.Throws<FtifException>(() =>
            FtifReader.ReadComposite(input, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);
        raw.Set32(raw.Field(raw.Parent, 273) + 8, (uint)raw.Parent);
        Assert.Equal(FtifError.InvalidDirectory, Assert.Throws<FtifException>(() =>
            FtifReader.ReadComposite(input, TiffFixture.ReadOptions, TiffFixture.Ct)).Code);
        raw.Set16(raw.Field(raw.Parent, 256) + 2, 4);
        raw.Set32(raw.Field(raw.Parent, 256) + 8, 200_000_000);
        Assert.Equal(FtifError.LimitExceeded, Assert.Throws<FtifException>(() =>
            FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out _, TiffFixture.Ct)).Code);
    }

    private static void Mutate(ClassicTiff raw, string mutation)
    {
        int parent = raw.Parent;
        int offsets = raw.Field(parent, 330);
        int slot = raw.ValueOffset(offsets);
        switch (mutation)
        {
            case "missing-thumbnail":
                int bottom = raw.Child(0);
                raw.Set32(offsets + 4, 1);
                raw.Set32(offsets + 8, (uint)bottom);
                break;
            case "invalid-thumbnail":
                raw.Set32(slot + 4, uint.MaxValue);
                break;
            case "aliased-thumbnail":
                raw.Set32(slot + 4, (uint)raw.Child(0));
                break;
            case "invalid-base":
                raw.Set32(raw.Field(raw.Child(0), 273) + 8, 1);
                break;
            case "invalid-composite":
                raw.Set32(raw.Field(parent, 273) + 8, 1);
                break;
            case "invalid-composite-fields":
                // 保留私有字段和 SubIFD，只破坏合成图的像素字段。
                raw.Set16(raw.Field(parent, 256), 257);
                break;
            case "invalid-composite-strip-table":
                int strips = raw.Field(parent, 273);
                raw.Set32(strips + 4, 2);
                raw.Set32(strips + 8, uint.MaxValue);
                break;
            case "invalid-trace":
                int trace = raw.Field(parent, 65002);
                raw.Set32(trace + 4, 1);
                raw.Bytes[trace + 8] = 0xff;
                break;
            case "future-version":
                raw.Set16(raw.Field(parent, 65001) + 8, 2);
                break;
            case "both-images":
                Mutate(raw, "invalid-composite");
                Mutate(raw, "invalid-base");
                break;
            case "invalid-manifest":
                raw.Bytes[raw.ValueOffset(raw.Field(parent, 65003))] = (byte)'!';
                break;
            case "different-canvas":
                int manifest = raw.Field(parent, 65003);
                int number = raw.Bytes.AsSpan(raw.ValueOffset(manifest), raw.Get32(manifest + 4)).IndexOf("[13,"u8);
                raw.Bytes[raw.ValueOffset(manifest) + number + 2] = (byte)'4';
                break;
            case "cyclic-parent":
                raw.Set32(parent + 2 + raw.Count(parent) * 12, (uint)parent);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }
}
