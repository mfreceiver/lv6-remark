using System.Buffers.Binary;
using BitMiracle.LibTiff.Classic;

namespace Lv6.Remark.Tiff;

/// <summary>将同一修订编码为双 SubIFD 工程，并严格复读后返回清单。</summary>
public static class FtifWriter
{
    public static Manifest Write(Stream output, FtifDocument doc, FtifWriteOptions options,
        CancellationToken ct)
    {
        TiffEncoding.ValidateOutput(output, options);
        ArgumentNullException.ThrowIfNull(doc);
        var prepared = Prepare(doc, options, ct);
        return FtifReader.FromStream(() => Encode(output, prepared, doc.AppVersion, options.Limits, ct));
    }

    /// <summary>
    /// 按 <see cref="Write"/> 使用的规范化规则计算文档应产生的清单。哈希以实际存进文件的像素行为准：
    /// 底图不透明时按 RGB 规范化，否则按 RGBA。调用方应以它校验写入与复读结果，不再自行拼清单。
    /// </summary>
    public static Manifest ExpectedManifest(FtifDocument doc, FtifWriteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return Prepare(doc, options, ct).Expected;
    }

    private static Prepared Prepare(FtifDocument doc, FtifWriteOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var composite = doc.Composite;
        var baseImage = doc.BaseImage;
        if (composite.Width != baseImage.Width || composite.Height != baseImage.Height)
            throw TiffFile.Invalid("成图和底图的尺寸必须一致。");

        var thumb = doc.Thumbnail;
        var thumbSize = FtifReader.ThumbnailSize(composite.Width, composite.Height);
        if (thumb.Layout != PixelLayout.Rgb24 || thumb.Width != thumbSize.Width || thumb.Height != thumbSize.Height)
            throw TiffFile.Invalid("缩略图必须为等比缩小的 RGB 成图。");

        Dpi dpi = TiffEncoding.ValidateDpi(doc.Dpi);
        FtifMetadata.ValidateAppVersion(doc.AppVersion);
        PixelBuffer.ByteLength(baseImage.Width, baseImage.Height, baseImage.Layout, options.Limits.MaxPixels);

        var layout = IsOpaque(baseImage, ct) ? PixelLayout.Rgb24 : PixelLayout.Rgba32Straight;
        if (layout == PixelLayout.Rgb24 && !IsOpaque(composite, ct))
            throw TiffFile.Invalid("不透明底图对应的成图含有透明像素。");

        var finalStrips = new TiffEncoding.Strips(ConvertLayout(composite, layout, ct), options);
        var baseStrips = new TiffEncoding.Strips(ConvertLayout(baseImage, layout, ct), options);
        var thumbStrips = new TiffEncoding.Strips(thumb, options);
        long budget = checked(finalStrips.Budget + baseStrips.Budget + thumbStrips.Budget);
        TiffEncoding.CheckClassicBudget(budget);
        finalStrips.ValidateCount();
        baseStrips.ValidateCount();
        thumbStrips.ValidateCount();

        byte[] trace = FtifMetadata.SnapshotTrace(doc.TraceUtf8, options.Limits);
        byte[] packed = FtifMetadata.PackTrace(trace, options.Limits, ct);
        TiffEncoding.CheckClassicBudget(checked(budget + packed.Length + FtifMetadata.ManifestLimit));

        var expected = new Manifest(1, [composite.Width, composite.Height],
            baseStrips.Pixels.ComputeSha256(ct), PixelBuffer.HashBytes(trace), finalStrips.Pixels.ComputeSha256(ct));
        return new Prepared(finalStrips, baseStrips, thumbStrips, dpi, packed, expected);
    }

    private static Manifest Encode(Stream output, Prepared prepared, string version,
        FtifLimits limits, CancellationToken ct)
    {
        var composite = prepared.Composite;
        var baseImage = prepared.BaseImage;
        var thumbnail = prepared.Thumbnail;
        Dpi dpi = prepared.Dpi;
        byte[] packed = prepared.Packed;
        Manifest expected = prepared.Expected;
        var adapter = TiffCodec.ForWrite(output, ct);
        ParentLayout parent;
        TiffRange baseRange;
        TiffRange thumbRange;

        using (var tiff = adapter.Open())
        {
            TiffEncoding.SetImageFields(tiff, adapter, composite, dpi);
            adapter.Set(tiff, (TiffTag)TiffCodec.Signature, TiffCodec.SignatureValue);
            adapter.Set(tiff, (TiffTag)TiffCodec.Version, FtifReader.CurrentVersion);
            adapter.Set(tiff, (TiffTag)TiffCodec.Trace, packed.Length, packed);
            adapter.Set(tiff, (TiffTag)TiffCodec.Manifest, FtifMetadata.SerializeManifest(expected));
            adapter.Set(tiff, (TiffTag)TiffCodec.AppVersion, version);
            adapter.Set(tiff, TiffTag.SUBIFD, 2, new long[2]);
            TiffEncoding.WriteImage(tiff, adapter, composite, ct);
            parent = CaptureParent(output);

            long start = output.Length;
            TiffEncoding.SetImageFields(tiff, adapter, baseImage, dpi);
            TiffEncoding.WriteImage(tiff, adapter, baseImage, ct);
            baseRange = new TiffRange(start, output.Length - start);

            start = output.Length;
            TiffEncoding.SetImageFields(tiff, adapter, thumbnail, dpi);
            TiffEncoding.WriteImage(tiff, adapter, thumbnail, ct);
            thumbRange = new TiffRange(start, output.Length - start);
        }

        adapter.Check(true, "关闭工程编码器失败。");
        RestoreSubIfds(output, parent, baseRange, baseImage.Pixels, thumbRange, thumbnail.Pixels, limits, ct);
        var verified = FtifReader.Verify(output, new FtifReadOptions(limits), ct);
        var verifiedFile = TiffFile.Open(output);
        string? actualVersion = FtifMetadata.ReadAppVersion(verifiedFile.ReadDirectory(verifiedFile.FirstOffset));
        if (actualVersion != version || verified.V != expected.V || !verified.Canvas.SequenceEqual(expected.Canvas)
            || verified.Base != expected.Base || verified.Trace != expected.Trace || verified.Composite != expected.Composite)
            throw new FtifException(FtifError.HashMismatch, "严格复读的工程与保存快照不一致。");

        return verified;
    }

    private static ParentLayout CaptureParent(Stream output)
    {
        var file = TiffFile.Open(output);
        var directory = file.ReadDirectory(file.FirstOffset);
        FtifReader.RequireProjectHeader(directory);
        var entry = FtifReader.ReadSubOffsets(directory, 2);
        if (entry.ExternalRange() is not { Length: 8 } range || entry.Unsigned(0) != 0 || entry.Unsigned(1) != 0)
            throw TiffFile.Invalid("写入的父目录没有两个空 SubIFD 槽位。");

        return new ParentLayout(file.Header, file.FirstOffset, range);
    }

    private static void RestoreSubIfds(Stream output, ParentLayout parent, TiffRange baseRange, PixelBuffer baseImage,
        TiffRange thumbRange, PixelBuffer thumb, FtifLimits limits, CancellationToken ct)
    {
        Span<byte> observed = stackalloc byte[8];
        Span<byte> slots = stackalloc byte[8];
        TiffFile.ReadAt(output, 0, observed);
        TiffFile.ReadAt(output, parent.Slots.Start, slots);

        // 2.4.660 把两个偏移写到头部的 0 和 4。仅在当前编码流内识别这一个形态。
        bool misplaced = !observed.SequenceEqual(parent.Header);
        if (misplaced && BinaryPrimitives.ReadUInt64LittleEndian(slots) != 0)
            throw TiffFile.Invalid("子目录回填同时改动了文件头和槽位。");

        ReadOnlySpan<byte> offsets = misplaced ? observed : slots;
        long baseOffset = BinaryPrimitives.ReadUInt32LittleEndian(offsets);
        long thumbOffset = BinaryPrimitives.ReadUInt32LittleEndian(offsets[4..]);
        if (baseOffset == thumbOffset)
            throw TiffFile.Invalid("两个子目录偏移相同。");

        var file = new TiffFile(output, parent.Header, true, false, parent.Offset);
        var parentDirectory = file.ReadDirectory(parent.Offset);
        if (FtifReader.ReadSubOffsets(parentDirectory, 2).ExternalRange() != parent.Slots)
            throw TiffFile.Invalid("父目录的 SubIFD 槽位在编码期间被改动。");

        ValidateWrittenChild(parentDirectory, baseOffset, baseRange, baseImage, limits, ct);
        ValidateWrittenChild(parentDirectory, thumbOffset, thumbRange, thumb, limits, ct);

        if (misplaced)
        {
            ct.ThrowIfCancellationRequested();
            output.Position = parent.Slots.Start;
            output.Write(offsets);
            output.Position = 0;
            output.Write(parent.Header);
        }
    }

    private static void ValidateWrittenChild(TiffDirectory parent, long offset, TiffRange written, PixelBuffer expected,
        FtifLimits limits, CancellationToken ct)
    {
        if (offset < written.Start || offset >= written.End)
            throw TiffFile.Invalid("回填的偏移未指向本次写入的子目录。");

        var directory = FtifReader.ReadChildAt(parent, offset);
        FtifReader.RequireImageTags(directory);
        var image = new TiffImage(directory, limits, true, [parent.Range], ct);
        if (image.Width != expected.Width || image.Height != expected.Height || image.Layout != expected.Layout
            || directory.Range.End > written.End
            || image.Storage.Any(range => range.Start < written.Start || range.End > written.End)
            || directory.Entries.Values.Any(entry => entry.ExternalRange() is { } range
                && (range.Start < written.Start || range.End > written.End)))
            throw TiffFile.Invalid("子目录的像素格式或数据范围与本次写入不符。");

        var actual = image.Decode(true, ct);
        for (int y = 0; y < actual.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (!actual.GetRow(y).SequenceEqual(expected.GetRow(y)))
                throw new FtifException(FtifError.HashMismatch, "复读子目录的像素与保存快照不一致。");
        }
    }

    private static bool IsOpaque(PixelBuffer buffer, CancellationToken ct)
    {
        if (buffer.Layout == PixelLayout.Rgb24)
            return true;

        for (int y = 0; y < buffer.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var row = buffer.GetRow(y);
            for (int i = 3; i < row.Length; i += 4)
            {
                if (row[i] != 255)
                    return false;
            }
        }

        return true;
    }

    private static PixelBuffer ConvertLayout(PixelBuffer image, PixelLayout layout, CancellationToken ct)
    {
        if (image.Layout == layout)
            return image;

        int channels = PixelBuffer.Channels(layout);
        int inputChannels = PixelBuffer.Channels(image.Layout);
        int stride = checked(image.Width * channels);
        byte[] rows = new byte[checked(stride * image.Height)];
        for (int y = 0; y < image.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var src = image.GetRow(y);
            var dst = rows.AsSpan(y * stride, stride);
            for (int x = 0; x < image.Width; x++)
            {
                src.Slice(x * inputChannels, 3).CopyTo(dst[(x * channels)..]);
                if (channels == 4)
                    dst[x * channels + 3] = 255;
            }
        }

        return PixelBuffer.TakeRows(image.Width, image.Height, layout, rows);
    }

    private sealed record Prepared(TiffEncoding.Strips Composite, TiffEncoding.Strips BaseImage,
        TiffEncoding.Strips Thumbnail, Dpi Dpi, byte[] Packed, Manifest Expected);

    private sealed record ParentLayout(byte[] Header, long Offset, TiffRange Slots);
}
