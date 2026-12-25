using System.Globalization;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

internal enum BatchOverwriteChoice { Stop, Overwrite, Skip, OverwriteAll, SkipAll }

internal enum BatchFileStatus { Converted, Overwritten, Renamed, Skipped, Failed, Stopped, Verified, VerificationFailed }

internal sealed record BatchFileResult(string Source, BatchFileStatus Status, string? Target = null, string? Reason = null)
{
    internal bool IsSuccess => Status is BatchFileStatus.Converted or BatchFileStatus.Overwritten
        or BatchFileStatus.Renamed or BatchFileStatus.Verified;

    internal string Description => Status switch
    {
        BatchFileStatus.Converted => Strings.BatchConversion_Converted,
        BatchFileStatus.Overwritten => Strings.BatchConversion_Overwritten,
        BatchFileStatus.Renamed => string.Format(Strings.BatchConversion_Renamed, Path.GetFileName(Target)),
        BatchFileStatus.Skipped => Strings.BatchConversion_Skipped,
        BatchFileStatus.Failed => string.Format(Strings.BatchConversion_Failed, Reason?.TrimEnd('。')),
        BatchFileStatus.Verified => Strings.BatchConversion_Verified,
        BatchFileStatus.VerificationFailed => string.Format(Strings.BatchConversion_VerificationFailed, Reason?.TrimEnd('。')),
        _ => Strings.BatchConversion_Stopped
    };
}

internal sealed record BatchConversionResult(bool VerifyOnly, IReadOnlyList<BatchFileResult> Files)
{
    private static readonly System.Text.CompositeFormat BatchConversionSafeReportLineTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_SafeReportLine);
    internal string Summary
    {
        get
        {
            int success = Files.Count(file => file.IsSuccess);
            int failed = Files.Count(file => file.Status is BatchFileStatus.Failed or BatchFileStatus.VerificationFailed);
            int stopped = Files.Count(file => file.Status == BatchFileStatus.Stopped);
            return VerifyOnly
                ? string.Format(Strings.BatchConversion_VerifySummary, success, failed, stopped)
                : string.Format(Strings.BatchConversion_Summary, success, Files.Count - success - failed - stopped, failed, stopped);
        }
    }

    /// <summary>最近一次结果为失败的源文件（转换失败或校验失败），按清单顺序；重试沿用产生该结果的模式。</summary>
    internal IReadOnlyList<string> FailedSources => Files.Where(file => file.Status is BatchFileStatus.Failed
        or BatchFileStatus.VerificationFailed).Select(file => file.Source).ToArray();

    /// <summary>最近一次结果为未处理的源文件（含尚未开始项），按清单顺序。</summary>
    internal IReadOnlyList<string> UnprocessedSources => Files.Where(file => file.Status == BatchFileStatus.Stopped)
        .Select(file => file.Source).ToArray();

    internal string Report => string.Join(Environment.NewLine,
        Files.Select(file => file.IsSuccess && file.Target is { } target
            ? string.Format(Strings.BatchConversion_ReportOutputLine, file.Source, file.Description, target)
            : string.Format(Strings.BatchConversion_ReportLine, file.Source, file.Description)).Append(Summary));

    // 不使用 Description 或 Reason：两者都可能包含文件名、路径或原始异常。
    internal string SafeReport => string.Join(Environment.NewLine,
        Files.Select((file, index) => string.Format(CultureInfo.CurrentCulture,
            BatchConversionSafeReportLineTextFormat, index + 1, file.Status switch
            {
                BatchFileStatus.Converted => Strings.BatchConversion_Converted,
                BatchFileStatus.Overwritten => Strings.BatchConversion_Overwritten,
                BatchFileStatus.Renamed => Strings.BatchConversion_SafeRenamed,
                BatchFileStatus.Skipped => Strings.BatchConversion_Skipped,
                BatchFileStatus.Failed => Strings.BatchConversion_FailureHelp,
                BatchFileStatus.Verified => Strings.BatchConversion_Verified,
                BatchFileStatus.VerificationFailed => Strings.BatchConversion_VerifyFailureHelp,
                _ => Strings.BatchConversion_Stopped
            })).Append(Summary));
}

internal sealed record BatchPreflightFile(string Path, string? Error);

internal sealed record BatchPreflight(IReadOnlyList<BatchPreflightFile> Files)
{
    internal string Summary => string.Format(Strings.BatchConversion_PreflightSummary,
        Files.Count, Files.Count(file => file.Error is null), Files.Count(file => file.Error is not null));
}

internal sealed record BatchProgress(int Completed, int Total, string Source, BatchFileResult? Result = null);

internal sealed class BatchConversionService(FtifLimits limits, IFtifCodec codec, TimeProvider? timeProvider = null)
{
    private readonly FtifReadOptions _read = new(limits);
    private readonly CompositeExporter _exporter = new(limits, codec);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal static (IReadOnlyList<string> Paths, int Ignored) NormalizeInputs(IEnumerable<string?> paths)
    {
        var seen = new HashSet<string>(ImageSessionService.PathComparer);
        var normalized = new List<string>();
        int ignored = 0;
        foreach (string? path in paths)
        {
            if (!string.IsNullOrEmpty(path) && BrowserExportService.CanExport(path))
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (!Directory.Exists(fullPath))
                    {
                        if (seen.Add(fullPath))
                            normalized.Add(fullPath);
                        continue;
                    }
                }
                catch (Exception ex) when (CompositeExporter.IsFileError(ex)) { }
            }
            ignored++;
        }
        return (normalized, ignored);
    }

    private string? CheckSource(string path, CancellationToken ct) =>
        Inspect(path, stream => FtifReader.CheckHeader(stream, _read, ct));

    internal Task<BatchPreflight> PreflightAsync(IReadOnlyList<string> paths, CancellationToken ct) =>
        Task.Run(() =>
        {
            var results = new List<BatchPreflightFile>(paths.Count);
            foreach (string path in paths)
            {
                ct.ThrowIfCancellationRequested();
                string? error = CheckSource(path, ct);
                results.Add(new(path, error));
            }
            return new BatchPreflight(results);
        }, ct);

    /// <param name="protectedSources">续跑时传入完整清单以保护输入并逐项重新预检；首轮缺省只保护 <paramref name="paths"/>。</param>
    internal Task<BatchConversionResult> RunAsync(IReadOnlyList<string> paths, BatchConversionSettings settings,
        int jpegQuality, bool verifyOnly, Func<string, Task<BatchOverwriteChoice>> ask,
        IProgress<BatchProgress>? progress, CancellationToken stop, IReadOnlyList<string>? protectedSources = null) =>
        Task.Run(async () =>
        {
            var results = new List<BatchFileResult>(paths.Count);
            // 子集执行仍保护原清单全部源文件：本轮路径与完整清单一并视为不可改写的输入。
            var protectedInputs = new HashSet<string>(protectedSources is null ? paths : paths.Concat(protectedSources),
                ImageSessionService.PathComparer);
            if (!verifyOnly)
            {
                foreach (string path in protectedInputs.ToArray())
                {
                    if (stop.IsCancellationRequested)
                        break;
                    try { protectedInputs.Add(CompositeExporter.ResolveFilePath(path)); }
                    catch (Exception ex) when (CompositeExporter.IsFileError(ex)) { }
                }
            }

            BatchOverwriteChoice? batchChoice = null;
            bool stopped = false;
            foreach (string source in paths)
            {
                BatchFileResult result;
                if (stopped || stop.IsCancellationRequested)
                {
                    result = new(source, BatchFileStatus.Stopped);
                }
                else
                {
                    progress?.Report(new(results.Count, paths.Count, source));
                    // 续跑时源文件可能已改变，先检查当前项再询问覆盖。已开始的项仍按原约定完成。
                    if (protectedSources is not null && CheckSource(source, CancellationToken.None) is { } error)
                        result = new(source, verifyOnly ? BatchFileStatus.VerificationFailed : BatchFileStatus.Failed, Reason: error);
                    else
                        result = verifyOnly ? Verify(source) : await ConvertAsync(source).ConfigureAwait(false);
                    stopped = result.Status == BatchFileStatus.Stopped;
                }
                results.Add(result);
                progress?.Report(new(results.Count, paths.Count, source, result));
            }

            return new BatchConversionResult(verifyOnly, results);

            async Task<BatchFileResult> ConvertAsync(string source)
            {
                string target = source;
                try
                {
                    target = GetTargetPath(source, settings);
                    using var reservation = SaveFileTransaction.Reserve(target);
                    var stamp = _exporter.GetStamp(target);
                    if (stamp is null)
                        return await WriteAsync(source, reservation, null, BatchFileStatus.Converted).ConfigureAwait(false);

                    if (settings.ExistingTarget == BatchExistingTarget.AddSuffix)
                    {
                        string stem = Path.ChangeExtension(target, null) + "-" +
                            _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                        string extension = Path.GetExtension(target);
                        for (int suffix = 1; ; suffix++)
                        {
                            target = suffix == 1 ? stem + extension : FormattableString.Invariant($"{stem}-{suffix}{extension}");
                            using var renamed = SaveFileTransaction.Reserve(target);
                            if (_exporter.GetStamp(target) is null)
                                return await WriteAsync(source, renamed, null, BatchFileStatus.Renamed).ConfigureAwait(false);
                        }
                    }

                    if (settings.ExistingTarget == BatchExistingTarget.Ask)
                    {
                        var choice = batchChoice ?? await ask(target).ConfigureAwait(false);
                        if (choice is BatchOverwriteChoice.Stop)
                            return new(source, BatchFileStatus.Stopped);
                        if (choice is BatchOverwriteChoice.OverwriteAll or BatchOverwriteChoice.SkipAll)
                            batchChoice = choice;
                        if (choice is BatchOverwriteChoice.Skip or BatchOverwriteChoice.SkipAll)
                            return new(source, BatchFileStatus.Skipped, target);
                    }

                    return await WriteAsync(source, reservation, stamp, BatchFileStatus.Overwritten).ConfigureAwait(false);
                }
                catch (Exception ex) when (CompositeExporter.IsFileError(ex))
                {
                    return new(source, BatchFileStatus.Failed, target, CompositeExporter.ReportFailure(target, ex));
                }
            }

            async Task<BatchFileResult> WriteAsync(string source, SaveFileTransaction.TargetReservation target,
                FileStamp? stamp, BatchFileStatus success)
            {
                // Stop is observed between files. Once a write starts, it completes its transaction.
                string? error = await _exporter.ExportToFileAsync(source, target, stamp, settings.Format, jpegQuality,
                    createDirectory: settings.Location != BatchOutputLocation.InPlace, CancellationToken.None, protectedInputs)
                    .ConfigureAwait(false);
                return error is null ? new(source, success, target.Path) : new(source, BatchFileStatus.Failed, target.Path, error);
            }
        });

    private BatchFileResult Verify(string source)
    {
        string? error = Inspect(source, stream => codec.Verify(stream, CancellationToken.None));
        return new(source, error is null ? BatchFileStatus.Verified : BatchFileStatus.VerificationFailed, Reason: error);
    }

    private static string? Inspect(string path, Action<Stream> inspect)
    {
        try
        {
            using var input = File.OpenRead(path);
            inspect(input);
            return null;
        }
        catch (Exception ex) when (CompositeExporter.IsFileError(ex))
        {
            return ex switch
            {
                FtifException { Component: FtifComponent.Composite } => Strings.BatchConversion_CompositeHash,
                FtifException { Component: FtifComponent.BaseImage } => Strings.BatchConversion_BaseHash,
                FtifException { Component: FtifComponent.Trace } => Strings.BatchConversion_TraceHash,
                FtifException { Code: FtifError.CodecFailure } => Strings.Browser_ExportVerifyFailed,
                FtifException { Code: not FtifError.IoFailure } ftif => ftif.Message,
                _ => Strings.Browser_ExportSourceUnreadable
            };
        }
    }

    internal static string GetTargetPath(string source, BatchConversionSettings settings)
    {
        string extension = settings.Format switch
        {
            ExportFormat.Png => ".png",
            ExportFormat.Jpeg => ".jpg",
            _ => ".tif"
        };
        if (settings.Location == BatchOutputLocation.InPlace)
            return Path.ChangeExtension(source, extension);

        string output = settings.Directory ?? throw new ArgumentException(nameof(settings.Directory));
        // Split Windows roots explicitly so drive and UNC mapping can be checked on Linux too.
        string name = Path.GetFileName(source);
        string[]? windowsParts = WindowsPathParts(source);
        if (windowsParts is not null)
            name = windowsParts[^1];
        string fileName = Path.ChangeExtension(name, extension);
        if (settings.Location == BatchOutputLocation.Flatten)
            return Path.Combine(output, fileName);

        string[] parts = windowsParts ?? source.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        parts[^1] = fileName;
        return Path.Combine([output, .. parts]);
    }

    private static string[]? WindowsPathParts(string path)
    {
        string windowsPath = path.Replace('/', '\\');
        if (windowsPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            windowsPath = @"\\" + windowsPath[8..];
        else if (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            windowsPath = windowsPath[4..];

        if (windowsPath.StartsWith(@"\\", StringComparison.Ordinal))
            return windowsPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (windowsPath.Length > 3 && char.IsAsciiLetter(windowsPath[0]) && windowsPath[1] == ':' && windowsPath[2] == '\\')
            return [char.ToUpperInvariant(windowsPath[0]).ToString(),
                .. windowsPath[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries)];
        return null;
    }
}
