using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.History;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Services;

/// <summary>
/// Orchestrates transactional base-image replacement for the active editor document (D152/D153).
/// Decodes ordinary images or saved <c>.ftif</c> composites (never merging a second trace),
/// confirms annotation migration mode on resolution mismatch, and commits atomically via
/// <see cref="EditorCore.ReplaceSource"/> with zero side effects on cancellation or failure.
/// </summary>
internal sealed class SourceReplacementService
{
    private readonly DocumentOperationGate _gate;
    private readonly ISourceReplacementTarget _target;
    private readonly ISourceReplacementDialogs _dialogs;
    private readonly IFtifCodec _codec;
    private readonly FtifLimits _limits;
    private readonly Func<string, CancellationToken, Task<HandleDecodedImage>> _decodeImage;
    private readonly Func<string?, string?, FileIdentityMatch> _compareFileIdentity;
    private readonly Func<string, FileObjectId?> _readFileId;
    private readonly Func<string, FilePresence> _probePresence;
    private readonly Func<PixelBuffer, CancellationToken, SKBitmap> _createBitmap;
    private readonly long _maxRetainedSourceBytes = EditorHistory.DefaultMaxRetainedSourceBytes;

    internal long MaxRetainedSourceBytes
    {
        get => _maxRetainedSourceBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxRetainedSourceBytes = value;
        }
    }

    internal readonly record struct HandleDecodedImage(DecodedReplacementImage Image, FileObjectId? FileId);

    public SourceReplacementService(
        DocumentOperationGate gate,
        ISourceReplacementTarget target,
        ISourceReplacementDialogs dialogs,
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        FtifLimits limits)
        : this(gate, target, dialogs, codec, new ImageImportDispatcher(codec, traceSerializer, limits), limits, null)
    {
    }

    internal SourceReplacementService(
        DocumentOperationGate gate,
        ISourceReplacementTarget target,
        ISourceReplacementDialogs dialogs,
        IFtifCodec codec,
        ImageImportDispatcher importer,
        Func<string, CancellationToken, Task<DecodedReplacementImage>>? decodeImageOverride,
        Func<string?, string?, FileIdentityMatch>? compareFileIdentityOverride = null)
        : this(
            gate,
            target,
            dialogs,
            codec,
            importer,
            new FtifLimits(),
            decodeImageOverride is null
                ? null
                : async (path, ct) => new HandleDecodedImage(await decodeImageOverride(path, ct), null),
            compareFileIdentityOverride)
    {
    }

    internal SourceReplacementService(
        DocumentOperationGate gate,
        ISourceReplacementTarget target,
        ISourceReplacementDialogs dialogs,
        IFtifCodec codec,
        ImageImportDispatcher importer,
        FtifLimits limits,
        Func<string, CancellationToken, Task<HandleDecodedImage>>? decodeImageOverride,
        Func<string?, string?, FileIdentityMatch>? compareFileIdentityOverride = null,
        Func<string, FileObjectId?>? readFileIdOverride = null,
        Func<string, FilePresence>? probePresenceOverride = null,
        Func<PixelBuffer, CancellationToken, SKBitmap>? createBitmapOverride = null)
    {
        _ = importer;
        _gate = gate;
        _target = target;
        _dialogs = dialogs;
        _codec = codec;
        _limits = limits;
        _decodeImage = decodeImageOverride ?? ((path, ct) => DecodeReplacementImageCoreAsync(_codec, _limits, path, ct));
        _compareFileIdentity = compareFileIdentityOverride ?? ((first, second) => SaveService.CompareFileIdentity(first, second));
        _readFileId = readFileIdOverride ?? FileObjectId.Read;
        _probePresence = probePresenceOverride ?? BrowserFileLocation.ProbePresence;
        _createBitmap = createBitmapOverride ?? PixelBridge.ToBitmap;
    }

    internal static (FileObjectId? FileId, FileStamp Stamp) ReadSourceVersion(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var stamp = new FileStamp(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
        var fileId = FileObjectId.ReadHandle(input.SafeFileHandle);
        return (fileId, stamp);
    }

    internal static async Task<(FileStamp? Stamp, FileObjectId? FileId, string? Error)> PrecheckImageWithIdentityAsync(
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        FtifLimits limits,
        string path,
        CancellationToken ct)
    {
        var details = await PrecheckImageDetailedAsync(codec, traceSerializer, limits, path, ct);
        return (details.Stamp, details.FileId, details.Error);
    }

    /// <summary>带扩展名不符详情的预检结果；<see cref="Mismatch"/> 非空时调用方可征询更名后重新预检（D165）。</summary>
    internal readonly record struct ImagePrecheckDetails(FileStamp? Stamp, FileObjectId? FileId, string? Error,
        ExtensionMismatchException? Mismatch);

    internal static async Task<ImagePrecheckDetails> PrecheckImageDetailedAsync(
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        FtifLimits limits,
        string path,
        CancellationToken ct)
    {
        try
        {
            _ = traceSerializer;
            var decoded = await DecodeReplacementImageCoreAsync(codec, limits, path, ct);
            return new ImagePrecheckDetails(decoded.Image.Stamp, decoded.FileId, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ExtensionMismatchException mismatch)
        {
            return new ImagePrecheckDetails(null, null, mismatch.Message, mismatch);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or FtifException)
        {
            return new ImagePrecheckDetails(null, null, ex.Message.Length > 0 ? ex.Message : Strings.ReplaceSource_DecodeFailed, null);
        }
    }

    internal static async Task<(FileStamp? Stamp, string? Error)> PrecheckImageAsync(
        IFtifCodec codec,
        ITraceSerializer traceSerializer,
        FtifLimits limits,
        string path,
        CancellationToken ct)
    {
        var (stamp, _, error) = await PrecheckImageWithIdentityAsync(codec, traceSerializer, limits, path, ct);
        return (stamp, error);
    }

    public async Task<SourceReplacementOutcome> PickAndReplaceAsync(CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        if (ct.IsCancellationRequested)
            return new SourceReplacementOutcome.Cancelled();

        string? eligibilityError = CheckEligibility();
        if (eligibilityError is not null)
            return Fail(eligibilityError, operationId, null, "eligibility");

        SourceReplacementStamp? stamp = _target.CaptureStamp();
        if (stamp is null)
            return Fail(Strings.ReplaceSource_OpenImageFirst, operationId, null, "eligibility");

        try
        {
            return await _gate.RunAsync(async () =>
            {
                if (ct.IsCancellationRequested)
                    return new SourceReplacementOutcome.Cancelled();

                if (!_target.IsCurrent(stamp) || _target.GetReplaceBlockReason() is not null)
                    return Fail(Strings.ReplaceSource_TargetChanged, operationId, null, "revision");

                string? directory = stamp.Path.Length > 0 ? Path.GetDirectoryName(stamp.Path) : null;
                string? picked;
                try
                {
                    picked = await _dialogs.PickSourceImageAsync(directory, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return new SourceReplacementOutcome.Cancelled();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return Fail(ex.Message.Length > 0 ? ex.Message : Strings.ReplaceSource_LocalFileOnly,
                        operationId, null, "pick", ex);
                }

                if (string.IsNullOrWhiteSpace(picked))
                    return new SourceReplacementOutcome.Cancelled();

                return await ReplaceCoreAsync(stamp, picked, expectedStamp: null, expectedFileId: null, operationId,
                    allowExtensionRename: true, ct);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SourceReplacementOutcome.Cancelled();
        }
    }

    public Task<SourceReplacementOutcome> ReplaceWithPathAsync(
        string newSourcePath,
        FileStamp? expectedStamp,
        CancellationToken ct) =>
        ReplaceWithPathAsync(newSourcePath, expectedStamp, expectedFileId: null, ct);

    internal Task<SourceReplacementOutcome> ReplaceWithPathAsync(
        string newSourcePath,
        FileStamp? expectedStamp,
        FileObjectId? expectedFileId,
        CancellationToken ct) =>
        ReplaceWithPathAsync(newSourcePath, expectedStamp, expectedFileId, allowExtensionRename: true, ct);

    internal async Task<SourceReplacementOutcome> ReplaceWithPathAsync(
        string newSourcePath,
        FileStamp? expectedStamp,
        FileObjectId? expectedFileId,
        bool allowExtensionRename,
        CancellationToken ct)
    {
        string operationId = Guid.NewGuid().ToString("N");
        if (ct.IsCancellationRequested)
            return new SourceReplacementOutcome.Cancelled();

        string? eligibilityError = CheckEligibility();
        if (eligibilityError is not null)
            return Fail(eligibilityError, operationId, newSourcePath, "eligibility");

        SourceReplacementStamp? stamp = _target.CaptureStamp();
        if (stamp is null)
            return Fail(Strings.ReplaceSource_OpenImageFirst, operationId, newSourcePath, "eligibility");

        try
        {
            return await _gate.RunAsync(async () =>
            {
                if (ct.IsCancellationRequested)
                    return new SourceReplacementOutcome.Cancelled();

                if (!_target.IsCurrent(stamp) || _target.GetReplaceBlockReason() is not null)
                    return Fail(Strings.ReplaceSource_TargetChanged, operationId, newSourcePath, "revision");

                return await ReplaceCoreAsync(stamp, newSourcePath, expectedStamp, expectedFileId, operationId,
                    allowExtensionRename, ct);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SourceReplacementOutcome.Cancelled();
        }
    }

    private async Task<SourceReplacementOutcome> ReplaceCoreAsync(
        SourceReplacementStamp stamp,
        string sourcePath,
        FileStamp? expectedStamp,
        FileObjectId? expectedFileId,
        string operationId,
        bool allowExtensionRename,
        CancellationToken ct)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(sourcePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(Strings.ReplaceSource_LocalFileOnly, operationId, sourcePath, "path", ex);
        }

        if (CheckSameAsTarget(stamp.Path, fullPath, operationId) is { } selfRejectedBeforeDecode)
            return selfRejectedBeforeDecode;

        FileObjectId? targetFileIdBeforeDecode = null;
        if (!string.IsNullOrWhiteSpace(stamp.Path))
        {
            targetFileIdBeforeDecode = _readFileId(stamp.Path);
            if (targetFileIdBeforeDecode is null && _probePresence(stamp.Path) != FilePresence.Missing)
                return Fail(Strings.ReplaceSource_IdentityUnknown, operationId, fullPath, "identity");
        }

        HandleDecodedImage decodedHandle;
        try
        {
            try
            {
                decodedHandle = await _decodeImage(fullPath, ct);
            }
            catch (ExtensionMismatchException mismatch) when (allowExtensionRename)
            {
                // 在产生任何更名副作用前先校验预期版本与目标/会话保护集合。
                if (expectedStamp is { } expectedBeforeRename && mismatch.SourceStamp != expectedBeforeRename)
                    return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, fullPath, "stamp");

                if (expectedFileId is { } expectedIdBeforeRename && mismatch.SourceFileId != expectedIdBeforeRename)
                    return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, fullPath, "identity");

                if (VerifyDecodedIdentity(stamp.Path, fullPath, mismatch.SourceFileId, targetFileIdBeforeDecode, operationId)
                    is { } selfRejectedBeforeRename)
                    return selfRejectedBeforeRename;

                if (IsProtectedTargetPath(mismatch.SourcePath, mismatch.SourceFileId))
                    return Fail(ImportMessageFormats.Format(ImportMessageFormats.RenameInUse, Path.GetFileName(mismatch.SourcePath)),
                        operationId, fullPath, "protected");

                if (!_target.IsCurrent(stamp) || _target.GetReplaceBlockReason() is not null)
                    return Fail(Strings.ReplaceSource_TargetChanged, operationId, fullPath, "revision");

                bool IsProtectedTargetPath(string candidate, FileObjectId? candidateId)
                {
                    string fullCandidate = Path.GetFullPath(candidate);
                    FileObjectId? resolvedId = candidateId ??
                        (SaveFileTransaction.PathComparer.Equals(fullCandidate, Path.GetFullPath(mismatch.SourcePath))
                            ? mismatch.SourceFileId
                            : _readFileId(fullCandidate));
                    List<string?> protectedPaths = [stamp.Path, .. _target.GetProtectedPaths()];
                    List<FileObjectId> protectedIds = [.. _target.GetProtectedIds()];
                    if (targetFileIdBeforeDecode is { } targetId)
                        protectedIds.Add(targetId);
                    return ImageExtensionRenameHelper.IsProtectedTarget(
                        fullCandidate, resolvedId, protectedPaths, protectedIds);
                }

                // 解码已结束、读句柄已释放：征询更名后用新路径重试一次。更名不改内容与对象 Id，
                // 重试解码后必须核对更名前的同一文件版本（含 PickAndReplaceAsync 未传入预检版本的路径）。
                var rename = _dialogs is IIdentityAwareRenameDialogs identityAware
                    ? await identityAware.ConfirmExtensionRenameAsync(mismatch, IsProtectedTargetPath, ct)
                    : await _dialogs.ConfirmExtensionRenameAsync(
                        mismatch, candidate => IsProtectedTargetPath(candidate, null), ct);
                if (ct.IsCancellationRequested || rename.Status == ExtensionRenameStatus.Cancelled)
                    return new SourceReplacementOutcome.Cancelled();
                if (rename.Status != ExtensionRenameStatus.Renamed || string.IsNullOrWhiteSpace(rename.NewPath))
                    return Fail(rename.Message ?? Strings.Import_RenameInvalidTarget, operationId, fullPath, "rename");

                fullPath = rename.NewPath!;
                decodedHandle = await _decodeImage(fullPath, ct);
                if (!ImageExtensionRenameHelper.MatchesExpectedVersion(
                        decodedHandle.Image.Stamp, decodedHandle.FileId, mismatch.SourceStamp, mismatch.SourceFileId))
                    return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, fullPath, "identity");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SourceReplacementOutcome.Cancelled();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or FtifException)
        {
            return Fail(ex.Message.Length > 0 ? ex.Message : Strings.ReplaceSource_DecodeFailed,
                operationId, fullPath, "decode", ex);
        }

        DecodedReplacementImage decoded = decodedHandle.Image;
        FileObjectId? decodedFileId = decodedHandle.FileId;

        if (expectedStamp is { } expected && decoded.Stamp != expected)
            return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, fullPath, "stamp");

        if (expectedFileId is { } expectedId && decodedFileId != expectedId)
            return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, fullPath, "identity");

        if (VerifyDecodedIdentity(stamp.Path, fullPath, decodedFileId, targetFileIdBeforeDecode, operationId) is { } handleRejectedAfterDecode)
            return handleRejectedAfterDecode;

        if (!_target.IsCurrent(stamp) || _target.GetReplaceBlockReason() is not null)
            return Fail(Strings.ReplaceSource_TargetChanged, operationId, fullPath, "revision");

        // Pre-check retained source memory budget (BGRA32 4*w*h + managed pixel bytes) before showing
        // mismatch dialogs, allocating SKBitmap/DocumentSource, or preparing effects. EditorCore keeps
        // its exact post-allocation check using actual SKBitmap.RowBytes as the final authority.
        if (ExceedsSourceBudget(stamp.SourceIdentity, decoded.Pixels, _maxRetainedSourceBytes))
            return Fail(Strings.ReplaceSource_MemoryBudgetExceeded, operationId, fullPath, "budget");

        var oldCanvas = stamp.Canvas;
        var newCanvas = new TraceCanvas(decoded.Pixels.Width, decoded.Pixels.Height);
        var existingAnnotations = _target.ReadExistingAnnotations(stamp);
        var currentHeader = _target.GetCurrentHeader(stamp);
        string oldSourceFileName = currentHeader?.Source.FileName is { Length: > 0 } existingName
            ? existingName
            : Path.GetFileName(stamp.Path);
        string newSourceFileName = Path.GetFileName(decoded.Path);

        MtifGeometryMode geometryMode = MtifGeometryMode.Original;
        if (existingAnnotations.Count > 0 && oldCanvas != newCanvas)
        {
            bool hasOutOfBounds = AnnotationGeometryScaler.HasOutOfBoundsPoints(existingAnnotations, oldCanvas) ||
                                  AnnotationGeometryScaler.HasOutOfBoundsPoints(existingAnnotations, newCanvas);
            var comparison = new SourceReplacementComparison(
                oldSourceFileName,
                newSourceFileName,
                oldCanvas,
                newCanvas,
                existingAnnotations.Count,
                hasOutOfBounds);

            MtifGeometryMode? decision;
            try
            {
                decision = await _dialogs.ConfirmResolutionMismatchAsync(comparison, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SourceReplacementOutcome.Cancelled();
            }

            if (decision is null)
                return new SourceReplacementOutcome.Cancelled();

            geometryMode = decision.Value;
        }

        if (!_target.IsCurrent(stamp) || _target.GetReplaceBlockReason() is not null)
            return Fail(Strings.ReplaceSource_TargetChanged, operationId, fullPath, "revision");

        if (VerifyDecodedIdentity(stamp.Path, fullPath, decodedFileId, targetFileIdBeforeDecode, operationId) is { } selfRejectedBeforeCommit)
            return selfRejectedBeforeCommit;

        List<Annotation> migrated = new(existingAnnotations.Count);
        SKBitmap? newBitmap = null;
        DocumentSourceLease? newSourceLease = null;
        try
        {
            for (int i = 0; i < existingAnnotations.Count; i++)
            {
                Annotation copy = geometryMode == MtifGeometryMode.ScaleToFit && oldCanvas != newCanvas
                    ? AnnotationGeometryScaler.ScaleGeometry(existingAnnotations[i], oldCanvas, newCanvas)
                    : AnnotationGeometryScaler.CloneForImport(existingAnnotations[i]);
                migrated.Add(copy);
            }

            newBitmap = _createBitmap(decoded.Pixels, ct);
            var now = DateTimeOffset.UtcNow;
            string pixelFormat = decoded.Pixels.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32";
            var header = currentHeader is { } existing
                ? existing with
                {
                    ModifiedAt = now,
                    Source = new TraceSource(newSourceFileName, pixelFormat),
                    Canvas = newCanvas
                }
                : new TraceHeader(
                    TraceSerializer.CurrentVersion,
                    ProductInfo.TechnicalName,
                    now,
                    now,
                    new TraceSource(newSourceFileName, pixelFormat),
                    newCanvas);

            newSourceLease = DocumentSource.Create(newBitmap, decoded.Pixels, decoded.Dpi, header, decoded.Path);
            newBitmap = null; // Ownership transferred into DocumentSourceLease.

            // Sink the final handle-bound identity AND stamp check into EditorCore.ReplaceSource immediately before commit
            // (after effect preparation and memento capture) so any mid-preparation swap or in-place write aborts cleanly.
            string? ValidateBeforeCommit()
            {
                if (expectedStamp is { } expStamp && decoded.Stamp != expStamp)
                    return Strings.ReplaceSource_SourceFileChanged;
                if (expectedFileId is { } expId && decodedFileId != expId)
                    return Strings.ReplaceSource_SourceFileChanged;
                if (decodedFileId is not { } actualSourceId)
                    return Strings.ReplaceSource_IdentityUnknown;

                (FileObjectId? FileId, FileStamp Stamp) currentVersion;
                try
                {
                    currentVersion = ReadSourceVersion(fullPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return Strings.ReplaceSource_IdentityUnknown;
                }

                if (currentVersion.FileId is null)
                    return Strings.ReplaceSource_IdentityUnknown;
                if (currentVersion.FileId.Value != actualSourceId || currentVersion.Stamp != decoded.Stamp)
                    return Strings.ReplaceSource_SourceFileChanged;

                return VerifyDecodedIdentity(stamp.Path, fullPath, decodedFileId, targetFileIdBeforeDecode, operationId)?.UserMessage;
            }

            try
            {
                _target.ApplyReplacement(
                    stamp,
                    newSourceLease,
                    migrated,
                    Strings.ReplaceSource_HistoryLabel,
                    decodedFileId,
                    ValidateBeforeCommit);
            }
            catch (EditorCore.SourceReplacementNotificationException ex)
            {
                EditorServices.ReportDiagnostic(
                    EditorDiagnosticLevel.Warning,
                    nameof(SourceReplacementService),
                    Strings.Diagnostics_ReplaceSource,
                    new EditorOperationContext(operationId, "replaced-notify-warning", stamp.Path, fullPath, "notify"),
                    ex);
            }

            EditorServices.ReportDiagnostic(
                EditorDiagnosticLevel.Information,
                nameof(SourceReplacementService),
                Strings.Diagnostics_ReplaceSource,
                new EditorOperationContext(operationId, "replaced", stamp.Path, fullPath, "commit"),
                null);

            return new SourceReplacementOutcome.Replaced(
                decoded.Path,
                oldCanvas,
                newCanvas,
                migrated.Count,
                geometryMode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SourceReplacementOutcome.Cancelled();
        }
        catch (MtifLimitException ex)
        {
            return Fail(ex.Message, operationId, fullPath, "budget", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException
            or OutOfMemoryException or ObjectDisposedException or FtifException)
        {
            string message = ex.Message.Length > 0 ? ex.Message : Strings.ReplaceSource_EffectPrepareFailed;
            return Fail(message, operationId, fullPath, "commit", ex);
        }
        finally
        {
            newSourceLease?.Dispose();
            newBitmap?.Dispose();
            foreach (var item in migrated)
                (item as IDisposable)?.Dispose();
        }
    }

    private SourceReplacementOutcome.Failed? CheckSameAsTarget(string targetPath, string sourcePath, string operationId)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return null;

        FileIdentityMatch identity = _compareFileIdentity(sourcePath, targetPath);
        return identity switch
        {
            FileIdentityMatch.Same => Fail(Strings.ReplaceSource_SameAsTarget, operationId, sourcePath, "identity"),
            FileIdentityMatch.Unknown => Fail(Strings.ReplaceSource_IdentityUnknown, operationId, sourcePath, "identity"),
            _ => null
        };
    }

    private SourceReplacementOutcome.Failed? VerifyDecodedIdentity(
        string targetPath,
        string sourcePath,
        FileObjectId? decodedFileId,
        FileObjectId? targetIdBeforeDecode,
        string operationId)
    {
        if (CheckSameAsTarget(targetPath, sourcePath, operationId) is { } pathRejected)
            return pathRejected;

        if (decodedFileId is not { } actualSourceId)
            return Fail(Strings.ReplaceSource_IdentityUnknown, operationId, sourcePath, "identity");

        if (targetIdBeforeDecode is { } beforeTargetId && actualSourceId == beforeTargetId)
            return Fail(Strings.ReplaceSource_SameAsTarget, operationId, sourcePath, "identity");

        FileObjectId? currentSourceId = _readFileId(sourcePath);
        if (currentSourceId is null)
            return Fail(Strings.ReplaceSource_IdentityUnknown, operationId, sourcePath, "identity");

        if (currentSourceId.Value != actualSourceId)
            return Fail(Strings.ReplaceSource_SourceFileChanged, operationId, sourcePath, "identity");

        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            FileObjectId? currentTargetId = _readFileId(targetPath);
            if (currentTargetId is { } targetId)
            {
                if (actualSourceId == targetId)
                    return Fail(Strings.ReplaceSource_SameAsTarget, operationId, sourcePath, "identity");
            }
            else if (_probePresence(targetPath) != FilePresence.Missing)
            {
                return Fail(Strings.ReplaceSource_IdentityUnknown, operationId, sourcePath, "identity");
            }
        }

        return null;
    }

    private string? CheckEligibility()
    {
        if (!_target.HasDocument)
            return Strings.ReplaceSource_OpenImageFirst;
        if (_target.IsReadOnly)
            return Strings.ReplaceSource_ReadOnly;
        return _target.GetReplaceBlockReason();
    }

    private SourceReplacementOutcome.Failed Fail(
        string message,
        string operationId,
        string? sourcePath,
        string stage,
        Exception? error = null)
    {
        EditorServices.ReportDiagnostic(
            EditorDiagnosticLevel.Warning,
            nameof(SourceReplacementService),
            message,
            new EditorOperationContext(operationId, "failed", sourcePath, null, stage),
            error);
        return new SourceReplacementOutcome.Failed(message, operationId) { SourcePath = sourcePath };
    }

    private static Task<HandleDecodedImage> DecodeReplacementImageCoreAsync(
        IFtifCodec codec,
        FtifLimits limits,
        string path,
        CancellationToken ct)
    {
        string fullPath = Path.GetFullPath(path);
        return Task.Run(() => DecodeFromSingleHandle(codec, limits, fullPath, ct), ct);
    }

    private static HandleDecodedImage DecodeFromSingleHandle(
        IFtifCodec codec,
        FtifLimits limits,
        string fullPath,
        CancellationToken ct)
    {
        using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var stamp = new FileStamp(input.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle));
        FileObjectId? fileId = FileObjectId.ReadHandle(input.SafeFileHandle);
        Span<byte> header = stackalloc byte[16];
        int bytes = input.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        input.Position = 0;
        ct.ThrowIfCancellationRequested();

        // 与打开链路共用同一套识别：工程签名优先，普通 TIFF 与光栅冒充其他扩展名时抛 ExtensionMismatchException。
        var (tiffKind, rasterFormat) = ImageImportDispatcher.IdentifyFormat(input, fullPath, header, bytes, stamp,
            limits, codec, openUnsignedFtifAsPlain: true, ct);
        if (tiffKind == TiffKind.Lv6)
        {
            var (composite, ftifDpi) = ReadFtifCompositeFromStream(codec, input, ct);
            return new HandleDecodedImage(new DecodedReplacementImage(fullPath, composite, ftifDpi, stamp), fileId);
        }

        // 普通 TIFF（含无签名 .ftif）直接消费首次分派结果并读取首帧与真实 DPI，
        // 避免再次进入原尺寸入口时丢失 DPI 或误拒无签名 .ftif。
        if (tiffKind == TiffKind.Standard)
        {
            PixelBuffer tiffPixels = codec.ReadFirstPage(input, out var tiffDpi, ct);
            return new HandleDecodedImage(
                new DecodedReplacementImage(
                    fullPath,
                    tiffPixels,
                    ImageImportDispatcher.NormalizeDpi(tiffDpi),
                    stamp),
                fileId);
        }

        Dpi rasterDpi = new(96, 96);
        if (rasterFormat is { } format)
        {
            rasterDpi = ImageImportDispatcher.NormalizeDpi(ImageMetadata.ReadRasterDpi(input, format, ct));
            input.Position = 0;
            if (format == SKEncodedImageFormat.Jpeg)
            {
                using var skStream = new SKManagedStream(input, disposeManagedStream: false);
                using var skCodec = SKCodec.Create(skStream);
                if (skCodec is not null && skCodec.EncodedFormat == SKEncodedImageFormat.Jpeg && (int)skCodec.EncodedOrigin >= 5)
                    rasterDpi = new Dpi(rasterDpi.Y, rasterDpi.X);
                input.Position = 0;
            }
        }

        PixelBuffer pixels = ImageImportDispatcher.DecodeOriginalPlainImage(input, fullPath, limits, codec, ct);
        return new HandleDecodedImage(new DecodedReplacementImage(fullPath, pixels, rasterDpi, stamp), fileId);
    }

    internal static long EstimateCandidateSourceBytes(PixelBuffer pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        return EstimateCandidateSourceBytes(pixels.Width, pixels.Height, pixels.Stride);
    }

    internal static long EstimateCandidateSourceBytes(int width, int height, int stride)
    {
        long bitmapBytes = SaturatingMultiply(SaturatingMultiply(4L, width), height);
        long pixelBytes = SaturatingMultiply(stride, height);
        return SaturatingAdd(bitmapBytes, pixelBytes);
    }

    private static bool ExceedsSourceBudget(
        DocumentSource? currentSource,
        PixelBuffer candidatePixels,
        long maxRetainedSourceBytes)
    {
        long candidateBytes = EstimateCandidateSourceBytes(candidatePixels);
        long required = currentSource is null
            ? candidateBytes
            : SaturatingAdd(currentSource.EstimatedBytes, candidateBytes);
        return required > maxRetainedSourceBytes;
    }

    private static long SaturatingMultiply(long first, long second)
    {
        if (first <= 0 || second <= 0)
            return 0;
        return second > long.MaxValue / first ? long.MaxValue : first * second;
    }

    private static long SaturatingAdd(long first, long second) =>
        second > long.MaxValue - first ? long.MaxValue : first + second;

    internal static (PixelBuffer Composite, Dpi Dpi) ReadFtifCompositeFromStream(
        IFtifCodec codec,
        Stream input,
        CancellationToken ct)
    {
        // For .ftif replacement sources, read ONLY the saved composite image and its DPI using the
        // codec's own read options; never merge a second trace or decode base/trace/thumbnail parts.
        PixelBuffer composite;
        Dpi rawDpi;
        if (codec is FtifCodec ftifCodec)
        {
            try
            {
                composite = ftifCodec.ReadVerifiedComposite(input, out rawDpi, ct);
            }
            catch (FtifException ex) when (ex.Code != FtifError.IoFailure)
            {
                // Manifest corruption or unsupported container version falls back to ReadComposite.
                // Preserve raw IoFailure only for unsupported-version flat reads (matching prior Read
                // behavior); I/O errors during manifest/composite recovery map to ReplaceSource_FtifCompositeUnavailable.
                input.Position = 0;
                try
                {
                    composite = ftifCodec.ReadComposite(input, out rawDpi, ct);
                }
                catch (FtifException inner) when (ex.Code != FtifError.UnsupportedVersion || inner.Code != FtifError.IoFailure)
                {
                    throw new InvalidDataException(Strings.ReplaceSource_FtifCompositeUnavailable, inner);
                }
            }
        }
        else
        {
            try
            {
                composite = codec.ReadComposite(input, out rawDpi, ct);
            }
            catch (FtifException ex) when (ex.Code != FtifError.IoFailure)
            {
                throw new InvalidDataException(Strings.ReplaceSource_FtifCompositeUnavailable, ex);
            }
        }

        return (composite, ImageImportDispatcher.NormalizeDpi(rawDpi));
    }
}
