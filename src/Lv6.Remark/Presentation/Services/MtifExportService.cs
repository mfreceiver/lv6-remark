using System.Globalization;
using System.Text.Json;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>
/// Exports annotations from either the active clean document or an unopened <c>.ftif</c> file
/// into a side-by-side <c>.mtif</c> file via <see cref="SaveFileTransaction"/>.
/// Never modifies the active session path, dirty state, history, or pending close/switch authorization.
/// </summary>
public sealed class MtifExportService
{
    private readonly DocumentOperationGate _gate;
    private readonly ISaveSession _sessions;
    private readonly IMtifExportSource _activeSource;
    private readonly IMtifExportDialogs _dialogs;
    private readonly IFtifCodec _codec;
    private readonly ITraceSerializer _traceSerializer;
    private readonly IMtifSerializer _mtifSerializer;
    private readonly FtifLimits _limits;
    private readonly ISaveFileSystem _files;
    private readonly SaveFileTransaction _transaction;

    public MtifExportService(
        DocumentOperationGate gate,
        ISaveSession sessions,
        IMtifExportSource activeSource,
        IMtifExportDialogs dialogs,
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        IMtifSerializer mtifSerializer,
        FtifLimits limits)
        : this(gate, sessions, activeSource, dialogs, codec, traceSerializer, mtifSerializer, limits, new SaveFileSystem())
    {
    }

    internal MtifExportService(
        DocumentOperationGate gate,
        ISaveSession sessions,
        IMtifExportSource activeSource,
        IMtifExportDialogs dialogs,
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        IMtifSerializer mtifSerializer,
        FtifLimits limits,
        ISaveFileSystem files)
    {
        _gate = gate;
        _sessions = sessions;
        _activeSource = activeSource;
        _dialogs = dialogs;
        _codec = codec;
        _traceSerializer = traceSerializer;
        _mtifSerializer = mtifSerializer;
        _limits = limits;
        _files = files;
        _transaction = new SaveFileTransaction(files);
    }

    public Task<MtifExportOutcome> ExportActiveAsync(Guid sessionId, CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        return _gate.RunAsync(() => ExportActiveCoreAsync(sessionId, operationId, ct), ct);
    }

    public Task<MtifExportOutcome> ExportPathAsync(string sourcePath, CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        return _gate.RunAsync(() => ExportPathCoreAsync(sourcePath, operationId, ct), ct);
    }

    internal static string GetDefaultTargetPath(string sourcePath) =>
        Path.ChangeExtension(Path.GetFullPath(sourcePath), MtifFormat.Extension);

    private async Task<MtifExportOutcome> ExportPathCoreAsync(string sourcePath, string operationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return Fail(Strings.Mtif_ExportFtifOnly, operationId, null, "eligibility");

        string fullSource;
        try
        {
            fullSource = Path.GetFullPath(sourcePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(Strings.Mtif_ExportReadFailed, operationId, sourcePath, "eligibility", ex);
        }

        // If the requested path is the currently open active document, ALWAYS enforce active eligibility
        // so the browser cannot bypass unsaved changes by reading stale bytes from disk.
        if (_sessions.Active is { } active && IsSameFile(active.Path, fullSource))
            return await ExportActiveCoreAsync(active.Id, operationId, ct);

        if (!string.Equals(Path.GetExtension(fullSource), ".ftif", StringComparison.OrdinalIgnoreCase))
            return Fail(Strings.Mtif_ExportFtifOnly, operationId, fullSource, "eligibility");

        string targetPath = GetDefaultTargetPath(fullSource);
        Report(EditorDiagnosticLevel.Information, operationId, "eligibility", fullSource, targetPath, "unopened-ftif");

        AnnotationTrace trace;
        FileStamp sourceStamp;
        try
        {
            (trace, sourceStamp) = await Task.Run(() => ReadUnopenedFtifTrace(fullSource, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(EditorDiagnosticLevel.Information, operationId, "cancelled", fullSource, targetPath, "read");
            return new MtifExportOutcome.Cancelled();
        }
        catch (MtifExportValidationException ex)
        {
            return Fail(ex.UserMessage, operationId, fullSource, "read", ex.InnerException);
        }
        catch (FtifException ex)
        {
            string message = ex.Code == FtifError.UnsupportedVersion
                ? Strings.Mtif_UnsupportedVersion
                : Strings.Mtif_ExportReadFailed;
            return Fail(message, operationId, fullSource, "read", ex);
        }
        catch (TraceCompatibilityException ex)
        {
            return Fail(Strings.Mtif_UnsupportedVersion, operationId, fullSource, "read", ex);
        }
        catch (JsonException ex)
        {
            return Fail(Strings.Mtif_ExportReadFailed, operationId, fullSource, "read", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(Strings.Mtif_ExportReadFailed, operationId, fullSource, "read", ex);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "read", fullSource, targetPath,
            $"count={trace.Annotations.Count},canvas={trace.Header.Canvas.Width}x{trace.Header.Canvas.Height}");

        byte[] payload;
        try
        {
            payload = _mtifSerializer.Serialize(trace, _limits);
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, fullSource, "serialize", ex);
        }
        catch (JsonException ex)
        {
            return Fail(Strings.Mtif_ExportWriteFailed, operationId, fullSource, "serialize", ex);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "serialize", fullSource, targetPath,
            $"bytes={payload.Length},version={MtifFormat.CurrentVersion}");

        return await CommitWithReservationAsync(
            sourcePath: fullSource,
            targetPath: targetPath,
            payload: payload,
            annotationCount: trace.Annotations.Count,
            operationId: operationId,
            isStillValid: () => IsUnopenedSourceStillValid(fullSource, sourceStamp),
            ct: ct);
    }

    private async Task<MtifExportOutcome> ExportActiveCoreAsync(Guid sessionId, string operationId, CancellationToken ct)
    {
        var active = _sessions.Active;
        if (active is null || active.Id != sessionId)
            return new MtifExportOutcome.Cancelled();

        string? blockError = CheckActiveEligibility(active);
        if (blockError is not null)
            return Fail(blockError, operationId, active.Path, "eligibility");

        string fullSource = Path.GetFullPath(active.Path);
        string targetPath = GetDefaultTargetPath(fullSource);
        Report(EditorDiagnosticLevel.Information, operationId, "eligibility", fullSource, targetPath, "active");

        using var editingLock = _activeSource.LockEditing();
        // Re-check after acquiring edit lock so no edit slipped in.
        active = _sessions.Active;
        if (active is null || active.Id != sessionId)
            return Fail(Strings.Mtif_ExportRevisionChanged, operationId, fullSource, "revision");

        blockError = CheckActiveEligibility(active);
        if (blockError is not null)
            return Fail(blockError, operationId, fullSource, "eligibility");

        MtifActiveExportSnapshot? snapshot = _activeSource.CaptureActiveSnapshot(sessionId);
        if (snapshot is null)
            return Fail(Strings.Mtif_ExportReadFailed, operationId, fullSource, "read");

        if (snapshot.Annotations.Count == 0)
            return Fail(Strings.Mtif_NoAnnotations, operationId, fullSource, "eligibility");

        var exportHeader = snapshot.Header with
        {
            Source = snapshot.Header.Source with
            {
                FileName = Path.GetFileName(fullSource)
            },
            ModifiedAt = DateTimeOffset.UtcNow
        };
        var exportTrace = new AnnotationTrace(exportHeader, snapshot.Annotations);

        Report(EditorDiagnosticLevel.Information, operationId, "read", fullSource, targetPath,
            $"count={exportTrace.Annotations.Count},canvas={exportHeader.Canvas.Width}x{exportHeader.Canvas.Height}");

        byte[] payload;
        try
        {
            payload = _mtifSerializer.Serialize(exportTrace, _limits);
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, fullSource, "serialize", ex);
        }
        catch (JsonException ex)
        {
            return Fail(Strings.Mtif_ExportWriteFailed, operationId, fullSource, "serialize", ex);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "serialize", fullSource, targetPath,
            $"bytes={payload.Length},version={MtifFormat.CurrentVersion}");

        long capturedRevision = snapshot.Revision;
        FileStamp openingStamp = active.OpeningStamp;
        return await CommitWithReservationAsync(
            sourcePath: fullSource,
            targetPath: targetPath,
            payload: payload,
            annotationCount: exportTrace.Annotations.Count,
            operationId: operationId,
            isStillValid: () => IsActiveSourceStillValid(sessionId, fullSource, capturedRevision, openingStamp),
            ct: ct);
    }

    private string? CheckActiveEligibility(SaveSession active)
    {
        if (active.FlatReadOnly)
            return Strings.Mtif_ReadOnly;
        if (!active.HasSourcePath || string.IsNullOrWhiteSpace(active.Path))
            return Strings.Mtif_SaveFirst;
        if (active.IsDirty)
            return Strings.Mtif_SaveFirst;
        if (!active.IsFtifProject)
            return Strings.Mtif_ExportFtifOnly;
        if (_activeSource.GetExportBlockReason() is { } blockReason)
            return blockReason;
        return null;
    }

    private (AnnotationTrace Trace, FileStamp Stamp) ReadUnopenedFtifTrace(string fullSource, CancellationToken ct)
    {
        FileStamp? before = _files.GetStamp(fullSource);
        if (before is null)
            throw new MtifExportValidationException(Strings.Mtif_ExportReadFailed);

        FtifReadResult result;
        using (var input = _files.OpenRead(fullSource))
        {
            result = _codec.Read(input, ct);
        }

        FileStamp? after = _files.GetStamp(fullSource);
        if (after is null || after != before)
            throw new MtifExportValidationException(Strings.Mtif_SourceChanged);

        if (result.State == FtifState.FlatReadOnly)
        {
            string message = result.UnsupportedContainerVersion is not null || result.Warnings.Contains(FtifError.UnsupportedVersion)
                ? Strings.Mtif_UnsupportedVersion
                : Strings.Mtif_ReadOnly;
            throw new MtifExportValidationException(message);
        }

        if (result.State == FtifState.RebuildComposite)
            throw new MtifExportValidationException(Strings.Mtif_NeedsRebuild);

        if (result.BaseImage is not { } baseImage)
            throw new MtifExportValidationException(Strings.Mtif_ExportReadFailed);

        if (result.TraceUtf8.IsEmpty)
            throw new MtifExportValidationException(Strings.Mtif_NoAnnotations);

        var expectedCanvas = new TraceCanvas(baseImage.Width, baseImage.Height);
        var parsed = _traceSerializer.Deserialize(result.TraceUtf8, expectedCanvas, _limits);
        if (parsed.Annotations.Count == 0)
            throw new MtifExportValidationException(Strings.Mtif_NoAnnotations);

        // Rewrite source file name to the current file name without mutating any persisted FTIF data.
        var exportHeader = parsed.Header with
        {
            Source = parsed.Header.Source with
            {
                FileName = Path.GetFileName(fullSource)
            },
            Canvas = expectedCanvas
        };

        return (new AnnotationTrace(exportHeader, parsed.Annotations), after.Value);
    }

    private async Task<MtifExportOutcome> CommitWithReservationAsync(
        string sourcePath,
        string targetPath,
        byte[] payload,
        int annotationCount,
        string operationId,
        Func<bool> isStillValid,
        CancellationToken ct)
    {
        using var reservation = SaveFileTransaction.Reserve(targetPath);
        FileStamp? expected;
        try
        {
            expected = await Task.Run(() => _files.GetStamp(targetPath), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new MtifExportOutcome.Cancelled();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(Strings.Mtif_ExportWriteFailed, operationId, sourcePath, "reserve", ex, targetPath);
        }

        if (expected is not null)
        {
            bool overwrite = await _dialogs.ConfirmOverwriteAsync(targetPath, ct);
            Report(EditorDiagnosticLevel.Information, operationId, "confirm", sourcePath, targetPath,
                overwrite ? "overwrite" : "cancel");
            if (!overwrite)
                return new MtifExportOutcome.Cancelled();
        }

        if (!isStillValid())
        {
            Report(EditorDiagnosticLevel.Warning, operationId, "revision", sourcePath, targetPath, "stale-source");
            return Fail(Strings.Mtif_ExportRevisionChanged, operationId, sourcePath, "revision", targetPath: targetPath);
        }

        try
        {
            await _transaction.WriteAsync(
                reservation,
                expected,
                stream => stream.Write(payload, 0, payload.Length),
                stream => VerifyWrittenFile(stream, payload, operationId, sourcePath, targetPath),
                isStillValid,
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(EditorDiagnosticLevel.Information, operationId, "cancelled", sourcePath, targetPath, "write");
            return new MtifExportOutcome.Cancelled();
        }
        catch (SaveFileException ex)
        {
            return ex.Stage switch
            {
                SaveFileStage.Conflict => Fail(Strings.Mtif_ExportConflict, operationId, sourcePath, "conflict", ex, targetPath),
                SaveFileStage.Revision => Fail(Strings.Mtif_ExportRevisionChanged, operationId, sourcePath, "revision", ex, targetPath),
                SaveFileStage.Verify => Fail(Strings.Mtif_ExportVerifyFailed, operationId, sourcePath, "verify", ex, targetPath),
                _ => Fail(Strings.Mtif_ExportWriteFailed, operationId, sourcePath, ex.Stage.ToString().ToLowerInvariant(), ex, targetPath)
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(Strings.Mtif_ExportWriteFailed, operationId, sourcePath, "commit", ex, targetPath);
        }

        Report(EditorDiagnosticLevel.Information, operationId, "commit", sourcePath, targetPath,
            $"exported;count={annotationCount};bytes={payload.Length}");
        return new MtifExportOutcome.Exported(targetPath, annotationCount);
    }

    private void VerifyWrittenFile(Stream stream, byte[] expectedBytes, string operationId, string sourcePath, string targetPath)
    {
        using var buffer = new MemoryStream(expectedBytes.Length);
        stream.CopyTo(buffer);
        byte[] actual = buffer.ToArray();
        if (!actual.AsSpan().SequenceEqual(expectedBytes))
            throw new InvalidDataException("回读的批注文件字节与写入内容不一致。");

        _ = _mtifSerializer.Deserialize(actual, _limits);
        Report(EditorDiagnosticLevel.Information, operationId, "verify", sourcePath, targetPath,
            $"ok;bytes={actual.Length.ToString(CultureInfo.InvariantCulture)}");
    }

    private bool IsActiveSourceStillValid(Guid sessionId, string fullSource, long capturedRevision, FileStamp openingStamp)
    {
        if (_sessions.Active is not { } current)
            return false;
        if (current.Id != sessionId || current.FlatReadOnly || current.IsDirty || current.Revision != capturedRevision)
            return false;
        if (!IsSameFile(current.Path, fullSource))
            return false;

        try
        {
            if (_files.GetStamp(fullSource) is not { } diskStamp || diskStamp != openingStamp)
                return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    private bool IsUnopenedSourceStillValid(string fullSource, FileStamp sourceStamp)
    {
        // Also abort if the user opened the same file into the editor and dirtied it during export confirmation.
        if (_sessions.Active is { IsDirty: true } active && IsSameFile(active.Path, fullSource))
            return false;

        try
        {
            return _files.GetStamp(fullSource) == sourceStamp;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSameFile(string first, string second)
    {
        if (SaveFileTransaction.PathComparer.Equals(Path.GetFullPath(first), Path.GetFullPath(second)))
            return true;

        try
        {
            return SaveFileTransaction.PathComparer.Equals(
                CompositeExporter.ResolveFilePath(Path.GetFullPath(first)),
                CompositeExporter.ResolveFilePath(Path.GetFullPath(second)));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static MtifExportOutcome.Failed Fail(
        string userMessage,
        string operationId,
        string? sourcePath,
        string stage,
        Exception? exception = null,
        string? targetPath = null)
    {
        EditorDiagnostics.Report(
            exception is null ? EditorDiagnosticLevel.Warning : EditorDiagnosticLevel.Error,
            nameof(MtifExportService),
            () => $"{Strings.Diagnostics_MtifExport}: {userMessage}",
            () => new EditorOperationContext(operationId, "failed", sourcePath, targetPath, stage),
            exception);
        return new MtifExportOutcome.Failed(userMessage, operationId) { TargetPath = targetPath ?? sourcePath };
    }

    private static void Report(
        EditorDiagnosticLevel level,
        string operationId,
        string stage,
        string? sourcePath,
        string? targetPath,
        string detail)
    {
        EditorDiagnostics.Report(
            level,
            nameof(MtifExportService),
            () => $"{Strings.Diagnostics_MtifExport} [{stage}] {detail}",
            () => new EditorOperationContext(operationId, stage, sourcePath, targetPath, stage));
    }

    private sealed class MtifExportValidationException(string userMessage, Exception? inner = null)
        : Exception(userMessage, inner)
    {
        public string UserMessage { get; } = userMessage;
    }
}
