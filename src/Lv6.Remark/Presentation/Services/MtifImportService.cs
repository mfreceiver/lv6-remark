using System.Text.Json;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>
/// Orchestrates <c>.mtif</c> annotation import from either the menu or editor drag-drop:
/// validates target eligibility, parses on a background thread, runs the 8-cell confirmation matrix,
/// builds and validates the merged candidate list, re-checks <see cref="MtifTargetStamp"/>,
/// and commits atomically into <c>EditorCore</c> with zero side effects on failure or cancellation.
/// </summary>
public sealed class MtifImportService
{
    private readonly DocumentOperationGate _gate;
    private readonly IMtifImportTarget _target;
    private readonly IMtifImportDialogs _dialogs;
    private readonly IMtifSerializer _mtifSerializer;
    private readonly MtifImportPlanner _planner;
    private readonly FtifLimits _limits;
    private readonly Func<string, CancellationToken, Task<byte[]>> _readFileBytes;

    public MtifImportService(
        DocumentOperationGate gate,
        IMtifImportTarget target,
        IMtifImportDialogs dialogs,
        IMtifSerializer mtifSerializer,
        ITraceSerializer traceSerializer,
        FtifLimits limits)
        : this(gate, target, dialogs, mtifSerializer, traceSerializer, limits, ReadBoundedFileAsync)
    {
    }

    internal MtifImportService(
        DocumentOperationGate gate,
        IMtifImportTarget target,
        IMtifImportDialogs dialogs,
        IMtifSerializer mtifSerializer,
        ITraceSerializer traceSerializer,
        FtifLimits limits,
        Func<string, CancellationToken, Task<byte[]>> readFileBytes)
    {
        _gate = gate;
        _target = target;
        _dialogs = dialogs;
        _mtifSerializer = mtifSerializer;
        _planner = new MtifImportPlanner(traceSerializer);
        _limits = limits;
        _readFileBytes = readFileBytes;
    }

    public async Task<MtifImportOutcome> PickAndImportAsync(CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        if (ct.IsCancellationRequested)
            return new MtifImportOutcome.Cancelled();

        string? eligibilityError = CheckEligibility();
        if (eligibilityError is not null)
            return Fail(eligibilityError, operationId, null, "eligibility");

        // Capture and bind the target stamp BEFORE waiting on DocumentOperationGate.
        MtifTargetStamp? stamp = _target.CaptureStamp();
        if (stamp is null)
            return Fail(Strings.Mtif_OpenImageFirst, operationId, null, "eligibility");

        try
        {
            return await _gate.RunAsync(async () =>
            {
                if (ct.IsCancellationRequested)
                    return new MtifImportOutcome.Cancelled();

                if (!_target.IsCurrent(stamp) || _target.GetImportBlockReason() is not null)
                {
                    Report(EditorDiagnosticLevel.Warning, operationId, "revision", stamp.Path, null, "stale-target-after-gate");
                    return Fail(Strings.Mtif_InvalidTarget, operationId, null, "revision", targetPath: stamp.Path);
                }

                string? directory = stamp.Path.Length > 0 ? Path.GetDirectoryName(stamp.Path) : null;
                string? picked;
                try
                {
                    picked = await _dialogs.PickImportFileAsync(directory, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new MtifImportOutcome.Cancelled();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return Fail(ex.Message.Length > 0 ? ex.Message : Strings.Mtif_LocalFileOnly,
                        operationId, null, "pick", ex, stamp.Path);
                }

                if (string.IsNullOrWhiteSpace(picked))
                    return new MtifImportOutcome.Cancelled();

                return await ImportCoreAsync(picked, stamp, operationId, ct);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MtifImportOutcome.Cancelled();
        }
    }

    public async Task<MtifImportOutcome> ImportAsync(string mtifPath, CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        if (ct.IsCancellationRequested)
            return new MtifImportOutcome.Cancelled();

        string? eligibilityError = CheckEligibility();
        if (eligibilityError is not null)
            return Fail(eligibilityError, operationId, mtifPath, "eligibility");

        if (!MtifFormat.IsMtifPath(mtifPath))
            return Fail(Strings.Mtif_InvalidFile, operationId, mtifPath, "eligibility");

        // Capture and bind the target stamp BEFORE waiting on DocumentOperationGate.
        MtifTargetStamp? stamp = _target.CaptureStamp();
        if (stamp is null)
            return Fail(Strings.Mtif_OpenImageFirst, operationId, mtifPath, "eligibility");

        try
        {
            return await _gate.RunAsync(() => ImportCoreAsync(mtifPath, stamp, operationId, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MtifImportOutcome.Cancelled();
        }
    }

    private async Task<MtifImportOutcome> ImportCoreAsync(string mtifPath, MtifTargetStamp stamp, string operationId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return new MtifImportOutcome.Cancelled();

        if (!MtifFormat.IsMtifPath(mtifPath))
            return Fail(Strings.Mtif_InvalidFile, operationId, mtifPath, "eligibility", targetPath: stamp.Path);

        if (!_target.IsCurrent(stamp) || _target.GetImportBlockReason() is not null)
        {
            Report(EditorDiagnosticLevel.Warning, operationId, "revision", stamp.Path, mtifPath, "stale-target-after-gate");
            return Fail(Strings.Mtif_InvalidTarget, operationId, mtifPath, "revision", targetPath: stamp.Path);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "eligibility", stamp.Path, mtifPath, "ok");

        AnnotationTrace trace;
        try
        {
            byte[] bytes = await _readFileBytes(mtifPath, ct);
            trace = await Task.Run(() => _mtifSerializer.Deserialize(bytes, _limits), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MtifImportOutcome.Cancelled();
        }
        catch (MtifCompatibilityException ex)
        {
            return Fail(Strings.Mtif_UnsupportedVersion, operationId, mtifPath, "parse", ex, stamp.Path);
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, mtifPath, "parse", ex, stamp.Path);
        }
        catch (JsonException ex)
        {
            return Fail(Strings.Mtif_InvalidFile, operationId, mtifPath, "parse", ex, stamp.Path);
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            return Fail(Strings.Mtif_InvalidFile, operationId, mtifPath, "parse", ex, stamp.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(Strings.Mtif_InvalidFile, operationId, mtifPath, "read", ex, stamp.Path);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "read", stamp.Path, mtifPath,
            $"count={trace.Annotations.Count},canvas={trace.Header.Canvas.Width}x{trace.Header.Canvas.Height}");

        if (!_target.IsCurrent(stamp) || _target.GetImportBlockReason() is not null)
            return Fail(Strings.Mtif_InvalidTarget, operationId, mtifPath, "revision", targetPath: stamp.Path);

        IReadOnlyList<Annotation> existing = _target.ReadExistingAnnotations(stamp);
        string targetFileName = Path.GetFileName(stamp.Path);
        MtifImportComparison comparison = MtifImportPlanner.Compare(trace, targetFileName, stamp.Canvas, existing);

        // 8-cell confirmation matrix:
        // 1. Resolution mismatch (covers filename mismatch too) -> strong warning: ScaleToFit / Original / Cancel
        // 2. Same resolution, different filename -> filename confirmation: Continue / Cancel
        // 3. Existing annotations -> conflict prompt: Append / Replace / Cancel
        // 4. Same name, same resolution, no existing annotations -> 0 dialogs
        MtifGeometryMode geometryMode = MtifGeometryMode.Original;
        if (!comparison.SameCanvas)
        {
            MtifGeometryMode? choice = await _dialogs.ConfirmResolutionMismatchAsync(comparison, ct);
            Report(EditorDiagnosticLevel.Information, operationId, "confirm", stamp.Path, mtifPath,
                $"resolution={choice?.ToString() ?? "cancel"}");
            if (choice is null)
                return new MtifImportOutcome.Cancelled();
            geometryMode = choice.Value;
        }
        else if (!comparison.SameFileName)
        {
            bool proceed = await _dialogs.ConfirmFileNameMismatchAsync(comparison, ct);
            Report(EditorDiagnosticLevel.Information, operationId, "confirm", stamp.Path, mtifPath,
                $"filename={(proceed ? "continue" : "cancel")}");
            if (!proceed)
                return new MtifImportOutcome.Cancelled();
        }

        MtifMergeMode mergeMode = MtifMergeMode.Replace;
        if (comparison.HasExistingAnnotations)
        {
            MtifMergeMode? choice = await _dialogs.ConfirmConflictAsync(comparison, ct);
            Report(EditorDiagnosticLevel.Information, operationId, "confirm", stamp.Path, mtifPath,
                $"conflict={choice?.ToString() ?? "cancel"}");
            if (choice is null)
                return new MtifImportOutcome.Cancelled();
            mergeMode = choice.Value;
        }

        if (!_target.IsCurrent(stamp) || _target.GetImportBlockReason() is not null)
        {
            Report(EditorDiagnosticLevel.Warning, operationId, "revision", stamp.Path, mtifPath, "stale-target");
            return Fail(Strings.Mtif_InvalidTarget, operationId, mtifPath, "revision", targetPath: stamp.Path);
        }

        TraceHeader? targetHeader = _target.GetTargetHeader(stamp);
        if (targetHeader is null)
            return Fail(Strings.Mtif_InvalidTarget, operationId, mtifPath, "revision", targetPath: stamp.Path);

        MtifImportPlan plan;
        try
        {
            plan = await Task.Run(() => _planner.BuildPlan(trace, existing, targetHeader, geometryMode, mergeMode, _limits), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MtifImportOutcome.Cancelled();
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, mtifPath, "plan", ex, stamp.Path);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return Fail(ex.Message.Length > 0 ? ex.Message : Strings.Mtif_ImportPrepareFailed,
                operationId, mtifPath, "plan", ex, stamp.Path);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return new MtifImportOutcome.Cancelled();
        }

        if (!_target.IsCurrent(stamp) || _target.GetImportBlockReason() is not null)
        {
            Report(EditorDiagnosticLevel.Warning, operationId, "revision", stamp.Path, mtifPath, "stale-target-before-commit");
            return Fail(Strings.Mtif_InvalidTarget, operationId, mtifPath, "revision", targetPath: stamp.Path);
        }

        try
        {
            _target.ApplyImport(stamp, plan.FinalAnnotations);
        }
        catch (EditorCore.MtifPostCommitNotificationException ex)
        {
            // Model commit already succeeded; do not misreport failure to the caller.
            EditorDiagnostics.Report(
                EditorDiagnosticLevel.Error,
                nameof(MtifImportService),
                () => $"{Strings.Diagnostics_MtifImport} [notify] {ex.Message}",
                () => new EditorOperationContext(operationId, "notify", stamp.Path, mtifPath, "notify"),
                ex);
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, mtifPath, "commit", ex, stamp.Path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(Strings.Mtif_ImportPrepareFailed, operationId, mtifPath, "commit", ex, stamp.Path);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "commit", stamp.Path, mtifPath,
            $"imported={plan.ImportedCount},adjustedNumbers={plan.AdjustedNumberCount},geometry={geometryMode},merge={mergeMode}");
        return new MtifImportOutcome.Imported(mtifPath, plan.ImportedCount, plan.AdjustedNumberCount, geometryMode, mergeMode);
    }

    private string? CheckEligibility()
    {
        if (!_target.HasDocument)
            return Strings.Mtif_OpenImageFirst;
        if (_target.IsReadOnly)
            return Strings.Mtif_ReadOnly;
        return _target.GetImportBlockReason();
    }

    private static async Task<byte[]> ReadBoundedFileAsync(string path, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadBoundedStream(stream, MtifFormat.MaxFileBytes, ct);
        }, ct).ConfigureAwait(false);
    }

    internal static byte[] ReadBoundedStream(Stream stream, int maxBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (stream.CanSeek)
        {
            long length = stream.Length;
            if (length > maxBytes)
                throw new MtifLimitException(Strings.Mtif_TooLarge);

            if (length >= 0)
            {
                int expected = (int)length;
                byte[] buffer = expected == 0 ? [] : new byte[expected];
                int total = 0;
                while (total < expected)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, total, expected - total);
                    if (read == 0)
                        return total == buffer.Length ? buffer : buffer[..total];
                    total += read;
                }

                // Probe one byte past the reported length to reject concurrent growth past maxBytes.
                Span<byte> probe = stackalloc byte[1];
                int extra = stream.Read(probe);
                if (extra == 0)
                    return buffer;

                if (total >= maxBytes)
                    throw new MtifLimitException(Strings.Mtif_TooLarge);

                return ReadBoundedChunks(stream, maxBytes, buffer, probe[0], ct);
            }
        }

        return ReadBoundedChunks(stream, maxBytes, initialBytes: null, extraByte: null, ct);
    }

    private static byte[] ReadBoundedChunks(
        Stream stream,
        int maxBytes,
        byte[]? initialBytes,
        byte? extraByte,
        CancellationToken ct)
    {
        var chunks = new List<(byte[] Buffer, int Used)>();
        long total = 0;

        if (initialBytes is { Length: > 0 })
        {
            chunks.Add((initialBytes, initialBytes.Length));
            total = initialBytes.Length;
        }

        if (extraByte is byte b)
        {
            chunks.Add(([b], 1));
            total++;
        }

        const int maxChunk = 64 * 1024;
        byte[]? currentChunk = null;
        int currentUsed = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int remainingAllowedPlusOne = (int)Math.Min(maxChunk, (long)maxBytes - total + 1);
            if (currentChunk is null || currentUsed >= currentChunk.Length)
            {
                currentChunk = new byte[remainingAllowedPlusOne];
                currentUsed = 0;
            }

            int toRead = Math.Min(currentChunk.Length - currentUsed, remainingAllowedPlusOne);
            int read = stream.Read(currentChunk, currentUsed, toRead);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                throw new MtifLimitException(Strings.Mtif_TooLarge);

            currentUsed += read;
            if (currentUsed >= currentChunk.Length)
            {
                chunks.Add((currentChunk, currentUsed));
                currentChunk = null;
                currentUsed = 0;
            }
        }

        if (currentChunk is not null && currentUsed > 0)
            chunks.Add((currentChunk, currentUsed));

        if (total == 0)
            return [];

        if (chunks.Count == 1 && chunks[0].Used == chunks[0].Buffer.Length)
            return chunks[0].Buffer;

        byte[] result = new byte[(int)total];
        int offset = 0;
        foreach (var (chunk, used) in chunks)
        {
            chunk.AsSpan(0, used).CopyTo(result.AsSpan(offset));
            offset += used;
        }
        return result;
    }

    private static MtifImportOutcome.Failed Fail(
        string userMessage,
        string operationId,
        string? sourcePath,
        string stage,
        Exception? exception = null,
        string? targetPath = null)
    {
        EditorDiagnostics.Report(
            exception is null ? EditorDiagnosticLevel.Warning : EditorDiagnosticLevel.Error,
            nameof(MtifImportService),
            () => $"{Strings.Diagnostics_MtifImport}: {userMessage}",
            () => new EditorOperationContext(operationId, "failed", targetPath, sourcePath, stage),
            exception);
        return new MtifImportOutcome.Failed(userMessage, operationId) { SourcePath = sourcePath };
    }

    private static void Report(
        EditorDiagnosticLevel level,
        string operationId,
        string stage,
        string? targetPath,
        string? sourcePath,
        string detail)
    {
        EditorDiagnostics.Report(
            level,
            nameof(MtifImportService),
            () => $"{Strings.Diagnostics_MtifImport} [{stage}] {detail}",
            () => new EditorOperationContext(operationId, stage, targetPath, sourcePath, stage));
    }
}
