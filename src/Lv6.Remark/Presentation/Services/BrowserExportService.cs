using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

internal interface IBrowserExportDialogs
{
    Task<SaveTarget?> PickTargetAsync(string suggestedPath, CancellationToken ct);
    Task<bool> ConfirmOverwriteAsync(string path, CancellationToken ct);
}

internal sealed class BrowserExportService(FtifLimits limits, IFtifCodec codec, IBrowserExportDialogs dialogs)
{
    private readonly CompositeExporter _exporter = new(limits, codec);

    internal static bool CanExport(string path) =>
        string.Equals(Path.GetExtension(path), ".ftif", StringComparison.OrdinalIgnoreCase);

    internal async Task<SaveOutcome> ExportAsync(string source, bool quick, int jpegQuality, CancellationToken ct,
        ExportFormat? quickFormat = null)
    {
        string path = source;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!CanExport(source))
                return Failure(source, Strings.Browser_ExportFtifOnly);

            source = Path.GetFullPath(source);
            // 「快速导出格式」只决定快速导出；普通导出的目标对话框固定以 TIFF 为默认格式（见 ExportTargetDialog），
            // 建议路径的后缀必须与之一致，否则用户一打开对话框就面对一个后缀与所选格式不符的建议名。
            SaveFormat suggestedFormat = quick
                ? quickFormat switch
                {
                    ExportFormat.Png => SaveFormat.Png,
                    ExportFormat.Jpeg => SaveFormat.Jpeg,
                    _ => SaveFormat.Tiff
                }
                : SaveFormat.Tiff;
            string suggested = Path.ChangeExtension(source, suggestedFormat switch
            {
                SaveFormat.Png => ".png",
                SaveFormat.Jpeg => ".jpg",
                _ => ".tif"
            });
            var target = quick ? new SaveTarget(suggested, suggestedFormat) : await dialogs.PickTargetAsync(suggested, ct);
            if (target is null)
                return new SaveOutcome.Cancelled();

            path = target.Path;
            path = Path.GetFullPath(path);
            var format = target.Format switch
            {
                SaveFormat.Tiff => ExportFormat.Tiff,
                SaveFormat.Png => ExportFormat.Png,
                SaveFormat.Jpeg => ExportFormat.Jpeg,
                _ => (ExportFormat?)null
            };
            if (format is not { } encoding || !SaveService.MatchesExtension(path, target.Format))
                return Failure(path, Strings.Browser_ExportExtensionMismatch);

            using var reservation = SaveFileTransaction.Reserve(path);
            var stamp = await Task.Run(() => _exporter.GetStamp(path), ct);
            if (stamp is not null && !await dialogs.ConfirmOverwriteAsync(path, ct))
                return new SaveOutcome.Cancelled();

            string? error = await _exporter.ExportToFileAsync(source, reservation, stamp, encoding, jpegQuality,
                createDirectory: false, ct);
            return error is null ? new SaveOutcome.ExportedOnly(path) : Failure(path, error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SaveOutcome.Cancelled();
        }
        catch (Exception ex) when (CompositeExporter.IsFileError(ex))
        {
            return Failure(path, CompositeExporter.ReportFailure(path, ex));
        }
    }

    private static SaveOutcome.Failed Failure(string path, string reason) =>
        new(reason, null) { TargetPath = path };
}

internal sealed class CompositeExporter(FtifLimits limits, IFtifCodec codec)
{
    private readonly FtifReadOptions _read = new(limits);
    private readonly EditorImageFileWriter _writer = new(codec);
    private readonly SaveFileSystem _files = new();

    internal FileStamp? GetStamp(string path) => _files.GetStamp(path);

    /// <summary>校验工程签名后读取磁盘已保存的成图（清单损坏时保留导出恢复策略，绝不降级缩略图或底图）。</summary>
    internal static PixelBuffer ReadComposite(Stream input, FtifLimits limits, out Dpi dpi, CancellationToken ct) =>
        FtifReader.ReadComposite(input, new FtifReadOptions(limits), out dpi, ct);

    /// <summary>严格校验工程签名、当前版本清单与成图哈希后读取磁盘已保存的完整成图。</summary>
    internal static PixelBuffer ReadVerifiedComposite(Stream input, FtifLimits limits, out Dpi dpi, CancellationToken ct) =>
        FtifReader.ReadVerifiedComposite(input, new FtifReadOptions(limits), out dpi, ct);

    // The caller owns the reservation and stamp from before any overwrite discussion.
    internal async Task<string?> ExportToFileAsync(string source, SaveFileTransaction.TargetReservation target,
        FileStamp? expected, ExportFormat format, int jpegQuality, bool createDirectory, CancellationToken ct,
        IReadOnlySet<string>? protectedInputs = null)
    {
        bool reading = false;
        try
        {
            string resolvedTarget = await Task.Run(() => ResolveFilePath(target.Path), ct).ConfigureAwait(false);
            reading = true;
            var (pixels, dpi) = await Task.Run(() =>
            {
                if (protectedInputs?.Contains(resolvedTarget) == true ||
                    SaveFileTransaction.PathComparer.Equals(ResolveFilePath(source), resolvedTarget) ||
                    BrowserFileLocation.SameFile(source, target.Path))
                    return ((PixelBuffer?)null, default(Dpi));

                using var input = File.OpenRead(source);
                var composite = ReadComposite(input, _read.Limits, out var sourceDpi, ct);
                return (composite, sourceDpi);
            }, ct).ConfigureAwait(false);
            if (pixels is null)
                return Strings.Browser_ExportProtectSource;

            reading = false;
            if (createDirectory)
                await Task.Run(() => Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!), ct).ConfigureAwait(false);
            await new SaveFileTransaction(_files).WriteAsync(target, expected,
                stream => _writer.Write(stream, pixels, dpi, format, Math.Clamp(jpegQuality, 0, 100), ct),
                stream => _writer.Verify(stream, pixels, format, ct), () => true, ct,
                validateBeforeCommit: () =>
                {
                    string currentResolved = ResolveFilePath(target.Path);
                    if (protectedInputs?.Contains(currentResolved) == true ||
                        SaveFileTransaction.PathComparer.Equals(ResolveFilePath(source), currentResolved) ||
                        BrowserFileLocation.SameFile(source, target.Path))
                    {
                        throw new SaveFileException(SaveFileStage.Commit, new IOException(Strings.Browser_ExportProtectSource));
                    }
                }).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return ReportFailure(target.Path, ex, reading);
        }
    }

    internal static string ResolveFilePath(string path)
    {
        // Resolve directory links as well, so two differently spelled paths to the same input are protected.
        string full = Path.GetFullPath(path);
        string? directoryName = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(directoryName))
            return full;

        const int maxLinks = 40;
        int linksRemaining = maxLinks;
        string resolved = ResolveDirectory(directoryName, ref linksRemaining);
        var file = new FileInfo(Path.Combine(resolved, Path.GetFileName(full)));
        if (file.LinkTarget is null || file.ResolveLinkTarget(returnFinalTarget: true) is not { } link)
            return file.FullName;

        string? linkDirectory = Path.GetDirectoryName(link.FullName);
        if (string.IsNullOrEmpty(linkDirectory))
            return link.FullName;

        return Path.Combine(ResolveDirectory(linkDirectory, ref linksRemaining), link.Name);
    }

    private static string ResolveDirectory(string path, ref int linksRemaining)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is not { } parent)
            return directory.FullName;

        directory = new DirectoryInfo(Path.Combine(ResolveDirectory(parent.FullName, ref linksRemaining), directory.Name));
        if (directory.LinkTarget is null || directory.ResolveLinkTarget(returnFinalTarget: true) is not { } link)
            return directory.FullName;

        // A link can resolve to a path that itself has a linked parent.
        if (linksRemaining-- <= 0)
            throw new IOException();
        return ResolveDirectory(link.FullName, ref linksRemaining);
    }

    internal static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException;

    internal static string ReportFailure(string path, Exception ex, bool reading = false)
    {
        string reason = ex switch
        {
            SaveFileException { Stage: SaveFileStage.Conflict } => Strings.Browser_ExportTargetChanged,
            SaveFileException { Stage: SaveFileStage.Verify } => Strings.Browser_ExportVerifyFailed,
            FtifException { Code: not FtifError.IoFailure } => Strings.Browser_ExportCompositeUnreadable,
            _ when reading => Strings.Browser_ExportSourceUnreadable,
            _ => (ex.InnerException ?? ex) switch
            {
                UnauthorizedAccessException => Strings.Browser_ExportDirectoryUnwritable,
                DirectoryNotFoundException => Strings.Browser_ExportDirectoryMissing,
                IOException io when (io.HResult & 0xFFFF) is 32 or 33 => Strings.Browser_ExportFileInUse,
                IOException io when (io.HResult & 0xFFFF) is 39 or 112 => Strings.Browser_ExportDiskFull,
                _ => Strings.Browser_ExportWriteFailed
            }
        };
        EditorServices.ReportError(nameof(CompositeExporter), string.Format(Strings.Browser_ExportFailedFormat, path, reason), ex);
        return reason;
    }
}
