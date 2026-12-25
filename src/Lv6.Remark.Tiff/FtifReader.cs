namespace Lv6.Remark.Tiff;

/// <summary>识别 TIFF、读取工程部件并根据校验结果决定恢复方式。</summary>
public static class FtifReader
{
    internal const ushort CurrentVersion = 1;

    private static readonly ushort[] RequiredImageTags =
        [256, 257, 258, 259, 262, 273, 274, 277, 278, 279, 282, 283, 284, 296, 317];

    public static TiffKind Probe(Stream input, FtifReadOptions options) => FromStream(() =>
    {
        ValidateOptions(options);
        var file = TiffFile.TryOpen(input);
        if (file is null)
            return TiffKind.Other;

        return FtifMetadata.HasSignature(file.ReadDirectory(file.FirstOffset)) ? TiffKind.Lv6 : TiffKind.Standard;
    });

    /// <summary>读取 IFD0 中的工程签名及容器版本，不读取像素或其他部件。</summary>
    internal static void CheckHeader(Stream input, FtifReadOptions options, CancellationToken ct) =>
        FromStream(() =>
        {
            RequireCurrentVersion(ReadParent(input, options, ct));
            return true;
        });

    /// <summary>读取 IFD0 的画布宽高（tag 256/257），供浏览器分辨率角标使用；无法识别时返回 null。</summary>
    public static (int Width, int Height)? ProbeSize(Stream input, FtifReadOptions options) => FromStream(() =>
    {
        ValidateOptions(options);
        (int, int)? size = null;
        var file = TiffFile.TryOpen(input);
        if (file is not null)
        {
            var directory = file.ReadDirectory(file.FirstOffset);
            ulong width = directory.Scalar(256);
            ulong height = directory.Scalar(257);
            if (width is > 0 and <= int.MaxValue && height is > 0 and <= int.MaxValue)
            {
                size = ((int)width, (int)height);
            }
        }

        return size;
    });

    public static FtifReadResult Read(Stream input, FtifReadOptions options, CancellationToken ct) => FromStream(() =>
    {
        var parent = ReadParent(input, options, ct);
        var limits = options.Limits;
        ushort version = FtifMetadata.ReadVersion(parent);
        if (version != CurrentVersion)
        {
            var flat = ReadImage(parent, limits, false, [], ct);
            return new FtifReadResult(FtifState.FlatReadOnly, null, flat.Pixels, null, default, null, flat.Dpi,
                null, [FtifError.UnsupportedVersion])
            { UnsupportedContainerVersion = version };
        }

        RequireProjectHeader(parent);
        Manifest manifest = FtifMetadata.ReadManifest(parent, limits);
        var warnings = new List<FtifError>();
        string? appVersion = Recover(() => FtifMetadata.ReadAppVersion(parent), warnings);
        var baseDir = Recover(() => ReadChild(parent, 0), warnings);
        var thumbDir = Recover(() => ReadChild(parent, 1), warnings);
        if (baseDir is not null && thumbDir is not null && baseDir.Range.Overlaps(thumbDir.Range))
        {
            warnings.Add(FtifError.InvalidDirectory);
            thumbDir = null;
        }

        var composite = Recover(() => ReadBoundImage(parent, manifest, FtifComponent.Composite, limits, [], ct), warnings);
        var baseImage = baseDir is null ? null : Recover(() => ReadBoundImage(baseDir,
            manifest, FtifComponent.BaseImage, limits, [parent.Range], ct), warnings);
        if (composite is not null && baseImage is not null)
        {
            if (composite.Pixels.Layout != baseImage.Pixels.Layout)
            {
                warnings.Add(FtifError.UnsupportedPixels);
                baseImage = null;
            }
            else if (HasOverlap(composite, baseImage))
            {
                warnings.Add(FtifError.InvalidDirectory);
                baseImage = null;
            }
        }

        var trace = Recover(() => CheckTrace(parent, manifest, limits, ct), warnings);
        var thumbnail = thumbDir is null ? null : Recover(() => ReadThumbnail(thumbDir, manifest, limits,
            ChildRanges(parent, baseDir), ct), warnings);
        if (thumbnail is not null && (HasOverlap(composite, thumbnail) || HasOverlap(baseImage, thumbnail)))
        {
            warnings.Add(FtifError.InvalidDirectory);
            thumbnail = null;
        }

        var resultWarnings = warnings.Distinct().ToArray();
        if (baseImage is not null && trace is not null)
        {
            return new FtifReadResult(composite is not null ? FtifState.Editable : FtifState.RebuildComposite,
                baseImage.Pixels, composite?.Pixels, thumbnail?.Pixels, trace, manifest,
                composite?.Dpi ?? baseImage.Dpi, appVersion, resultWarnings);
        }

        if (composite is not null)
        {
            return new FtifReadResult(FtifState.FlatReadOnly, null, composite.Pixels, thumbnail?.Pixels,
                default, manifest, composite.Dpi, appVersion, resultWarnings);
        }

        FtifError error = warnings.Contains(FtifError.LimitExceeded) ? FtifError.LimitExceeded
            : warnings.FirstOrDefault(FtifError.InvalidDirectory);
        throw new FtifException(error, "图像数据损坏或不完整，无法打开工程。");
    });

    public static PixelBuffer ReadComposite(Stream input, FtifReadOptions options, CancellationToken ct) =>
        ReadComposite(input, options, out _, ct);

    /// <summary>校验工程签名后读取成图及其分辨率。</summary>
    public static PixelBuffer ReadComposite(Stream input, FtifReadOptions options, out Dpi dpi, CancellationToken ct)
    {
        var image = FromStream(() =>
        {
            var parent = ReadParent(input, options, ct);
            var limits = options.Limits;
            if (FtifMetadata.ReadVersion(parent) != CurrentVersion)
                return ReadImage(parent, limits, false, [], ct);

            RequireProjectHeader(parent);
            var manifest = Recover(() => FtifMetadata.ReadManifest(parent, limits));
            return manifest is null ? ReadImage(parent, limits, true, [], ct)
                : ReadBoundImage(parent, manifest, FtifComponent.Composite, limits, [], ct);
        });

        dpi = image.Dpi;
        return image.Pixels;
    }

    /// <summary>严格校验当前版本工程清单与成图哈希后读取成图及其分辨率（不降级直接读取父目录）。</summary>
    public static PixelBuffer ReadVerifiedComposite(Stream input, FtifReadOptions options, out Dpi dpi, CancellationToken ct) =>
        ReadVerifiedComposite(input, options, out dpi, out _, ct);

    /// <summary>
    /// 严格校验当前版本工程清单与成图哈希后读取成图、其分辨率及已核对的清单（不降级直接读取父目录）。
    /// 返回时清单的成图摘要即成图像素的 SHA-256，调用方可直接用它比对导出结果，无需再整幅重算。
    /// </summary>
    public static PixelBuffer ReadVerifiedComposite(Stream input, FtifReadOptions options, out Dpi dpi,
        out Manifest manifest, CancellationToken ct)
    {
        var image = FromStream(() =>
        {
            var parent = ReadParent(input, options, ct);
            if (FtifMetadata.ReadVersion(parent) != CurrentVersion)
                throw new FtifException(FtifError.UnsupportedVersion, "不支持的工程版本，无法严格校验成图。");

            RequireProjectHeader(parent);
            var read = FtifMetadata.ReadManifest(parent, options.Limits);
            return (Image: ReadBoundImage(parent, read, FtifComponent.Composite, options.Limits, [], ct), Manifest: read);
        });

        dpi = image.Image.Dpi;
        manifest = image.Manifest;
        return image.Image.Pixels;
    }

    public static PixelBuffer? TryReadThumbnail(Stream input, FtifReadOptions options, CancellationToken ct) =>
        Recover(() => FromStream(() =>
        {
            var parent = ReadParent(input, options, ct);
            if (FtifMetadata.ReadVersion(parent) != CurrentVersion)
                return null;

            RequireProjectHeader(parent);
            var manifest = FtifMetadata.ReadManifest(parent, options.Limits);
            var thumbnail = ReadChild(parent, 1);
            var baseDir = Recover(() => ReadChild(parent, 0));
            return ReadThumbnail(thumbnail, manifest, options.Limits, ChildRanges(parent, baseDir), ct).Pixels;
        }));

    internal static ReadOnlyMemory<byte> TryReadTrace(Stream input, FtifReadOptions options, CancellationToken ct) =>
        Recover(() => FromStream(() =>
        {
            var parent = ReadParent(input, options, ct);
            if (FtifMetadata.ReadVersion(parent) != CurrentVersion)
                return null;

            RequireProjectHeader(parent);
            var manifest = FtifMetadata.ReadManifest(parent, options.Limits);
            return CheckTrace(parent, manifest, options.Limits, ct);
        })) ?? ReadOnlyMemory<byte>.Empty;

    public static Manifest Verify(Stream input, FtifReadOptions options, CancellationToken ct) =>
        FromStream(() =>
        {
            var parent = ReadParent(input, options, ct);
            RequireCurrentVersion(parent);

            RequireProjectHeader(parent);
            ReadSubOffsets(parent, 2);
            var baseDir = ReadChild(parent, 0);
            var thumbDir = ReadChild(parent, 1);
            var manifest = FtifMetadata.ReadManifest(parent, options.Limits);
            var size = ThumbnailSize(manifest.Canvas[0], manifest.Canvas[1]);
            CheckDimensions(thumbDir, size.Width, size.Height);
            if (FtifMetadata.ReadAppVersion(parent) is null)
                throw TiffFile.Invalid("工程缺少应用版本字段。");
            CheckTrace(parent, manifest, options.Limits, ct);
            RequireImageTags(parent);
            RequireImageTags(baseDir);
            RequireImageTags(thumbDir);

            var composite = new TiffImage(parent, options.Limits, true, [baseDir.Range, thumbDir.Range], ct);
            var baseImage = new TiffImage(baseDir, options.Limits, true, [parent.Range, thumbDir.Range], ct);
            var thumbnail = new TiffImage(thumbDir, options.Limits, true, [parent.Range, baseDir.Range], ct);
            if (composite.Layout != baseImage.Layout || composite.Dpi != baseImage.Dpi || composite.Dpi != thumbnail.Dpi)
                throw TiffFile.Invalid("工程图像的像素通道或分辨率不一致。");

            var ranges = new List<TiffRange>();
            foreach (var (directory, image) in new[] { (parent, composite), (baseDir, baseImage), (thumbDir, thumbnail) })
            {
                ranges.Add(directory.Range);
                foreach (var entry in directory.Entries.Values)
                {
                    if (!image.ProjectsTag(entry.Tag) && entry.ExternalRange() is { } range)
                        ranges.Add(range);
                }
            }

            TiffImage.ValidateDisjoint(ranges.Concat(composite.Storage).Concat(baseImage.Storage).Concat(thumbnail.Storage));
            CheckBoundPixels(composite, manifest, FtifComponent.Composite, ct);
            CheckBoundPixels(baseImage, manifest, FtifComponent.BaseImage, ct);
            CheckThumbnail(thumbnail, manifest);
            thumbnail.Decode(true, ct);
            return manifest;
        });

    public static PixelBuffer ReadFirstPage(Stream input, FtifReadOptions options, out Dpi dpi,
        CancellationToken ct)
    {
        var image = FromStream(() =>
        {
            ValidateOptions(options);
            ct.ThrowIfCancellationRequested();
            var file = TiffFile.Open(input);
            return ReadImage(file.ReadDirectory(file.FirstOffset), options.Limits, false, [], ct);
        });

        dpi = image.Dpi;
        return image.Pixels;
    }

    /// <summary>
    /// 按 <see cref="ReadFirstPage"/> 相同的目录校验读取首页，只计算解码后规范像素的尺寸、布局与 SHA-256，
    /// 摘要与 <see cref="ReadFirstPage"/> 返回值的 <see cref="PixelBuffer.ComputeSha256"/> 一致。
    /// 条带完整成行、方向为左上且样本交错时逐条带计入摘要，只保留一条带的像素；其余布局整幅解码后计算。
    /// </summary>
    public static TiffPageDigest DigestFirstPage(Stream input, FtifReadOptions options, CancellationToken ct) =>
        FromStream(() =>
        {
            ValidateOptions(options);
            ct.ThrowIfCancellationRequested();
            var file = TiffFile.Open(input);
            return new TiffImage(file.ReadDirectory(file.FirstOffset), options.Limits, false, [], ct).Digest(ct);
        });

    internal static void ValidateLimits(FtifLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaxPixels <= 0 || limits.MaxStripBytes <= 0 || limits.MaxTraceBytes <= 0
            || limits.MaxCompressedTraceBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "TIFF 资源上限必须为正数。");
    }

    internal static T FromStream<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (IOException ex) when (ex is not FtifException)
        {
            throw TiffCodec.StreamFailure(ex);
        }
    }

    internal static TiffEntry ReadSubOffsets(TiffDirectory parent, int? requiredCount = null)
    {
        var entry = parent.Require(TiffCodec.SubIfds);
        if (entry.Type is not (4 or 13) || entry.Count is < 1 or > 2
            || (requiredCount is { } count && entry.Count != (ulong)count))
            throw TiffFile.Invalid("工程的 SubIFD 偏移表无效。");

        if (entry.ExternalRange() is { } range && range.Overlaps(parent.Range))
            throw TiffFile.Invalid("工程的 SubIFD 偏移表与父目录重叠。");

        return entry;
    }

    internal static TiffDirectory ReadChildAt(TiffDirectory parent, long offset)
    {
        if (offset >= parent.Range.Start && offset < parent.Range.End)
            throw TiffFile.Invalid("工程子目录的偏移指向父目录。");

        var child = parent.File.ReadDirectory(offset);
        if (child.Range.Overlaps(parent.Range) || child.Next != 0
            || child.Entries.Keys.Any(tag => tag == TiffCodec.SubIfds || tag >= 32768))
            throw TiffFile.Invalid("工程子目录包含循环、链接或私有字段。");

        return child;
    }

    internal static void RequireProjectHeader(TiffDirectory parent)
    {
        if (parent.File.Big || !parent.File.LittleEndian || parent.File.Length > uint.MaxValue || parent.Next != 0)
            throw TiffFile.Invalid("v1 工程需要小端经典 TIFF 和单一主目录。");
    }

    internal static void RequireImageTags(TiffDirectory directory)
    {
        foreach (ushort tag in RequiredImageTags)
            directory.Require(tag);

        foreach (ushort tag in new ushort[] { 259, 262, 274, 277, 284, 296, 317 })
            directory.Require(tag).Require(3, 1);

        if (directory.Scalar(296) != 2)
            throw TiffFile.Invalid("工程分辨率的单位必须为英寸。");

        foreach (ushort tag in new ushort[] { 282, 283 })
        {
            var entry = directory.Require(tag);
            entry.Require(5, 1);
            byte[] value = entry.Bytes(8);
            if (directory.File.U32(value) == 0 || directory.File.U32(value.AsSpan(4)) == 0)
                throw TiffFile.Invalid("工程分辨率必须为正数。");
        }
    }

    internal static (int Width, int Height) ThumbnailSize(int width, int height, int maxEdge = 256)
    {
        int longest = Math.Max(width, height);
        int edge = Math.Min(longest, maxEdge);
        return (Math.Max(1, (int)(((long)width * edge + longest / 2) / longest)),
            Math.Max(1, (int)(((long)height * edge + longest / 2) / longest)));
    }

    private static void ValidateOptions(FtifReadOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateLimits(options.Limits);
    }

    private static void RequireCurrentVersion(TiffDirectory parent)
    {
        if (FtifMetadata.ReadVersion(parent) != CurrentVersion)
            throw new FtifException(FtifError.UnsupportedVersion, "不支持的工程格式版本。");
    }

    private static TiffDirectory ReadParent(Stream input, FtifReadOptions options, CancellationToken ct)
    {
        ValidateOptions(options);
        ct.ThrowIfCancellationRequested();
        var file = TiffFile.Open(input);
        var parent = file.ReadDirectory(file.FirstOffset);
        if (!FtifMetadata.HasSignature(parent))
            throw TiffFile.Invalid("未找到工程签名。");

        return parent;
    }

    private static TiffDirectory ReadChild(TiffDirectory parent, ulong index)
    {
        var entry = ReadSubOffsets(parent);
        return ReadChildAt(parent, TiffFile.ToOffset(entry.Unsigned(index)));
    }

    private static TiffRange[] ChildRanges(TiffDirectory? first, TiffDirectory? second) =>
        first is null ? second is null ? [] : [second.Range]
        : second is null ? [first.Range] : [first.Range, second.Range];

    private static byte[] CheckTrace(TiffDirectory parent, Manifest manifest, FtifLimits limits,
        CancellationToken ct)
    {
        byte[] trace = FtifMetadata.ReadTrace(parent, limits, ct);
        CheckHash(PixelBuffer.HashBytes(trace), manifest.Trace, FtifComponent.Trace);
        return trace;
    }

    private static DecodedImage ReadImage(TiffDirectory directory, FtifLimits limits, bool project,
        IReadOnlyList<TiffRange> otherDirectories, CancellationToken ct)
    {
        var image = new TiffImage(directory, limits, project, otherDirectories, ct);
        return new DecodedImage(image.Decode(project, ct), image.Dpi, image.Storage);
    }

    private static DecodedImage ReadBoundImage(TiffDirectory directory, Manifest manifest, FtifComponent component,
        FtifLimits limits, IReadOnlyList<TiffRange> otherDirectories, CancellationToken ct)
    {
        CheckDimensions(directory, manifest.Canvas[0], manifest.Canvas[1]);
        var image = new TiffImage(directory, limits, true, otherDirectories, ct);
        return new DecodedImage(CheckBoundPixels(image, manifest, component, ct), image.Dpi, image.Storage);
    }

    private static PixelBuffer CheckBoundPixels(TiffImage image, Manifest manifest, FtifComponent component, CancellationToken ct)
    {
        if (image.Width != manifest.Canvas[0] || image.Height != manifest.Canvas[1])
            throw new FtifException(FtifError.HashMismatch, "工程图像尺寸与清单不一致。");

        var pixels = image.Decode(true, ct);
        string hash = component == FtifComponent.Composite ? manifest.Composite : manifest.Base;
        CheckHash(pixels.ComputeSha256(ct), hash, component);
        return pixels;
    }

    private static DecodedImage ReadThumbnail(TiffDirectory directory, Manifest manifest, FtifLimits limits,
        IReadOnlyList<TiffRange> otherDirectories, CancellationToken ct)
    {
        var size = ThumbnailSize(manifest.Canvas[0], manifest.Canvas[1]);
        CheckDimensions(directory, size.Width, size.Height);
        var image = new TiffImage(directory, limits, true, otherDirectories, ct);
        CheckThumbnail(image, manifest);
        return new DecodedImage(image.Decode(true, ct), image.Dpi, image.Storage);
    }

    private static void CheckThumbnail(TiffImage image, Manifest manifest)
    {
        var size = ThumbnailSize(manifest.Canvas[0], manifest.Canvas[1]);
        if (image.Layout != PixelLayout.Rgb24 || image.Width != size.Width || image.Height != size.Height)
            throw TiffFile.Invalid("缩略图的尺寸或通道与工程不符。");
    }

    private static void CheckDimensions(TiffDirectory directory, int width, int height)
    {
        if (directory.Scalar(256) != (ulong)width || directory.Scalar(257) != (ulong)height)
            throw new FtifException(FtifError.HashMismatch, "工程图像尺寸与清单不一致。");
    }

    private static void CheckHash(string actual, string expected, FtifComponent component)
    {
        if (actual != expected)
        {
            string message = component switch
            {
                FtifComponent.Composite => "成图哈希与工程清单不一致。",
                FtifComponent.BaseImage => "底图哈希与工程清单不一致。",
                _ => "轨迹哈希与工程清单不一致。"
            };
            throw new FtifException(FtifError.HashMismatch, message) { Component = component };
        }
    }

    private static bool HasOverlap(DecodedImage? first, DecodedImage second) =>
        first is not null && !TiffImage.AreDisjoint(first.Storage.Concat(second.Storage));

    private static T? Recover<T>(Func<T?> read, List<FtifError>? warnings = null) where T : class
    {
        try
        {
            return read();
        }
        catch (FtifException ex) when (ex.Code != FtifError.IoFailure)
        {
            warnings?.Add(ex.Code);
            return null;
        }
    }

    private sealed record DecodedImage(PixelBuffer Pixels, Dpi Dpi, IReadOnlyList<TiffRange> Storage);
}
