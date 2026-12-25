using System.Text.Json;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>三态文件身份比对结果：无法确认时不得视为不同文件。</summary>
internal enum FileIdentityMatch
{
    Different,
    Same,
    Unknown
}

/// <summary>串行决定保存目标，并以同一事务提交工程或导出平面图。</summary>
public sealed class SaveService : ISaveService
{
    private readonly ISaveSession _sessions;
    private readonly ISaveDialogs _dialogs;
    private readonly IDocumentCapture _capture;
    private readonly IFtifCodec _codec;
    private readonly ITraceSerializer _serializer;
    private readonly FtifLimits _limits;
    private readonly ISaveFileSystem _files;
    private readonly SaveFileTransaction _transaction;
    private readonly EditorImageFileWriter _flat;
    private readonly string _appVersion;
    private readonly Func<int> _jpegQuality;
    private readonly Func<IDisposable>? _lockEditor;

    /// <summary>磁盘及活动会话提交后触发，可用于刷新浏览、最近文件或缓存。</summary>
    public event Func<SaveOutcome.Committed, Task>? Committed;

    public SaveService(DocumentOperationGate gate, ISaveSession sessions, ISaveDialogs dialogs,
        IDocumentCapture capture, IFtifCodec codec, ITraceSerializer serializer, FtifLimits limits,
        string appVersion, Func<int>? jpegQuality = null, Func<IDisposable>? lockEditor = null)
        : this(gate, sessions, dialogs, capture, codec, serializer, limits, appVersion, jpegQuality,
            new SaveFileSystem(), lockEditor)
    {
    }

    internal SaveService(DocumentOperationGate gate, ISaveSession sessions, ISaveDialogs dialogs,
        IDocumentCapture capture, IFtifCodec codec, ITraceSerializer serializer, FtifLimits limits,
        string appVersion, Func<int>? jpegQuality, ISaveFileSystem files, Func<IDisposable>? lockEditor = null)
    {
        Gate = gate;
        _sessions = sessions;
        _dialogs = dialogs;
        _capture = capture;
        _codec = codec;
        _serializer = serializer;
        _limits = limits;
        _appVersion = appVersion;
        _jpegQuality = jpegQuality ?? (() => ExportSettings.DefaultJpegQuality);
        _lockEditor = lockEditor;
        _files = files;
        _transaction = new SaveFileTransaction(files);
        _flat = new EditorImageFileWriter(codec);
    }

    internal DocumentOperationGate Gate { get; }

    internal Func<string?, string?, FileIdentityMatch>? FileIdentityComparerForTest { get; set; }

    internal Action? OnQueuePathConflict { get; set; }
    internal Func<string, bool>? IsReservedQueuePath { get; set; }
    internal Func<IReadOnlyList<FileObjectId>>? ProtectedSourceIdsProvider { get; set; }

    internal Func<bool>? HasUnknownProtectedSourceProvider { get; set; }

    public Task<SaveOutcome> SaveAsync(SaveRequest request, CancellationToken ct) =>
        RunAsync(_ => Gate.RunAsync(() => SaveCoreAsync(request, ct), ct), null, new SaveStageClock(), ct);

    internal Task<SaveOutcome> SaveCoreAsync(SaveRequest request, CancellationToken ct)
    {
        var clock = new SaveStageClock();
        return RunAsync(async setTarget =>
        {
            ct.ThrowIfCancellationRequested();
            var active = _sessions.Active;
            if (active is null || active.Id != request.SessionId)
                return new SaveOutcome.Cancelled();

            if (await _capture.GetSaveBlockReasonAsync(ct) is { } reason)
                return new SaveOutcome.Failed(reason, null) { KeepEditorFocus = true, TargetPath = active.Path };

            using var approved = await ChooseTargetAsync(active, request.Intent, null, ct, setTarget);
            if (approved is null)
                return new SaveOutcome.Cancelled();
            if (_sessions.Active?.Id != active.Id)
                return new SaveOutcome.Cancelled();

            DocumentSnapshot snapshot;
            string capturePhase = "document";
            clock.Start(approved.Format, captures: true);
            try
            {
                snapshot = await _capture.CaptureAsync(active.Id, ct);
                clock.Capture = (_capture as ICaptureStageTiming)?.LastCapture ?? default;
                capturePhase = "snapshot";
                ValidateSnapshot(active.Id, snapshot);
                clock.Mark(SaveMark.Captured);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string message = ex switch
                {
                    ActiveEditException => ex.Message,
                    JsonException => TraceSaveError(ex.Message),
                    _ => Strings.Save_CaptureFailed
                };
                var context = ex.Data[typeof(CaptureDiagnosticContext)] as CaptureDiagnosticContext ??
                    new CaptureDiagnosticContext(capturePhase);
                return Failure(message, ex, approved.Path, "capture", clock, context);
            }

            if (request.Intent == SaveIntent.ClearHistory &&
                (request.HistoryApproval is not { } approval ||
                 snapshot.Revision != approval.Revision || _sessions.Active?.Revision != approval.Revision ||
                 !ReferenceEquals(snapshot.SavedTrace, approval.SavedTrace) ||
                 !approval.SavedTrace.Bytes.Span.SequenceEqual(approval.Bytes)))
                return new SaveOutcome.Failed(Strings.Mtif_InvalidTarget, null) { TargetPath = active.Path };

            return await WriteAsync(snapshot, approved, _jpegQuality(), clock, request.Intent == SaveIntent.ClearHistory, ct);
        }, null, clock, ct);
    }

    public Task<SaveOutcome> ExportAsync(DocumentSnapshot snapshot, string target, ExportFormat format,
        int jpegQuality, CancellationToken ct)
    {
        var clock = new SaveStageClock();
        return RunAsync(_ => Gate.RunAsync(async () =>
        {
            var active = _sessions.Active;
            if (active is null || active.Id != snapshot.SessionId)
                return new SaveOutcome.Cancelled();

            var initial = new SaveTarget(target, format switch
            {
                ExportFormat.Tiff => SaveFormat.Tiff,
                ExportFormat.Png => SaveFormat.Png,
                ExportFormat.Jpeg => SaveFormat.Jpeg,
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            });
            using var approved = await ChooseTargetAsync(active, SaveIntent.SaveAs, initial, ct);
            if (approved is null)
                return new SaveOutcome.Cancelled();
            clock.Start(approved.Format, captures: false);
            ValidateSnapshot(active.Id, snapshot);
            return await WriteAsync(snapshot, approved, jpegQuality, clock, false, ct);
        }, ct), target, clock, ct);
    }

    private async Task<ApprovedTarget?> ChooseTargetAsync(SaveSession active, SaveIntent intent,
        SaveTarget? initial, CancellationToken ct, Action<string?>? setTarget = null)
    {
        bool flatOnly = active.FlatReadOnly || initial is not null || intent == SaveIntent.ExportImage;
        string suggested = active.Path;
        SaveTarget? selected = initial;
        bool direct = active.HasSourcePath && intent != SaveIntent.SaveAs && intent != SaveIntent.ExportImage;

        if (direct && active.FlatReadOnly)
            throw new InvalidOperationException("只读工程可另存为 TIFF、PNG 或 JPG。");
        if (direct && active.IsFtifProject)
        {
            setTarget?.Invoke(active.Path);
            return new ApprovedTarget(SaveFileTransaction.Reserve(Path.GetFullPath(active.Path)), SaveFormat.Ftif,
                active.OpeningStamp);
        }

        if (direct)
        {
            suggested = Path.ChangeExtension(active.Path, ".ftif");
            var decision = intent == SaveIntent.BeforeSwitch
                ? SaveDecision.Proceed
                : await _dialogs.ConfirmUpgradeAsync(active.Path, suggested, ct);
            switch (decision)
            {
                case SaveDecision.Proceed:
                    selected = new SaveTarget(suggested, SaveFormat.Ftif);
                    break;
                case SaveDecision.Cancel:
                    return null;
            }
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            setTarget?.Invoke(null);
            selected ??= await _dialogs.PickTargetAsync(suggested, flatOnly, ct);
            if (selected is null)
                return null;

            setTarget?.Invoke(selected.Path);
            string path = Path.GetFullPath(selected.Path);
            setTarget?.Invoke(path);
            suggested = path;
            var format = selected.Format;
            selected = null;
            if (!MatchesExtension(path, format) || flatOnly && format == SaveFormat.Ftif)
            {
                if (!await _dialogs.CorrectExtensionAsync(ct))
                    return null;
                continue;
            }

            if (IsReservedQueuePath?.Invoke(path) == true)
            {
                OnQueuePathConflict?.Invoke();
                return null;
            }

            var protection = EvaluateProtectedTarget(active, path, format);
            if (protection == FileIdentityMatch.Same)
            {
                if (await _dialogs.ProtectSourceAsync(path, ct) != SaveDecision.SaveAs)
                    return null;
                continue;
            }

            if (protection == FileIdentityMatch.Unknown)
            {
                throw new TargetWriteException(path,
                    new SaveFileException(SaveFileStage.Conflict, new ProtectedSourceIdentityUnknownException()));
            }

            var currentPathMatch = CompareIdentity(path, active.Path);
            SaveFileTransaction.TargetReservation? reservation = SaveFileTransaction.Reserve(path);
            try
            {
                var stamp = await Task.Run(() => _files.GetStamp(path), ct);
                if (currentPathMatch == FileIdentityMatch.Unknown && stamp is not null && active.IsFtifProject)
                    throw new TargetWriteException(path,
                        new SaveFileException(SaveFileStage.Conflict, new ProtectedSourceIdentityUnknownException()));
                if (currentPathMatch == FileIdentityMatch.Same && active.IsFtifProject && stamp != active.OpeningStamp)
                    throw new TargetWriteException(path, new SaveFileException(SaveFileStage.Conflict));

                var decision = stamp is null ? SaveDecision.Proceed : await _dialogs.ConfirmOverwriteAsync(path, ct);
                if (decision == SaveDecision.Cancel)
                    return null;
                if (decision == SaveDecision.Proceed)
                {
                    var approved = new ApprovedTarget(reservation, format, stamp);
                    reservation = null;
                    return approved;
                }
            }
            finally
            {
                reservation?.Dispose();
            }
        }
    }

    private async Task<SaveOutcome> WriteAsync(DocumentSnapshot snapshot, ApprovedTarget target, int jpegQuality,
        SaveStageClock clock, bool clearHistory, CancellationToken ct)
    {
        bool IsCurrent() => _sessions.Active is { } active &&
            active.Id == snapshot.SessionId && active.Revision == snapshot.Revision;
        void EnsureTargetNotProtected()
        {
            if (_sessions.Active is not { } current)
                return;

            if (IsReservedQueuePath?.Invoke(target.Path) == true)
                throw new SaveFileException(SaveFileStage.Conflict, new ProtectedSourceWriteException());
            var protection = EvaluateProtectedTarget(current, target.Path, target.Format);
            if (protection == FileIdentityMatch.Same)
                throw new SaveFileException(SaveFileStage.Conflict, new ProtectedSourceWriteException());
            if (protection == FileIdentityMatch.Unknown)
                throw new SaveFileException(SaveFileStage.Conflict, new ProtectedSourceIdentityUnknownException());
        }

        using var editingLock = _lockEditor?.Invoke();
        ImageSessionService? registered = null;
        try
        {
            if (_sessions is ITransferHost desktop)
            {
                try { await desktop.TransferSession.BeginOpenAsync(target.Path, ct); }
                catch (IOException ex) { throw new SaveFileException(SaveFileStage.Conflict, ex); }
                registered = desktop.TransferSession;
            }
            if (!IsCurrent())
                throw new SaveFileException(SaveFileStage.Revision);
            EnsureTargetNotProtected();

            if (target.Format != SaveFormat.Ftif)
            {
                var format = target.Format switch
                {
                    SaveFormat.Tiff => ExportFormat.Tiff,
                    SaveFormat.Png => ExportFormat.Png,
                    SaveFormat.Jpeg => ExportFormat.Jpeg,
                    _ => throw new InvalidOperationException()
                };
                await _transaction.WriteAsync(target.Reservation, target.Expected,
                    stream => _flat.Write(stream, snapshot.Composite, snapshot.Dpi, format, Math.Clamp(jpegQuality, 0, 100), ct),
                    stream => _flat.Verify(stream, snapshot.Composite, format, ct), IsCurrent, ct,
                    EnsureTargetNotProtected, clock);
                ReportWritten("已导出平面图。", "exported", target.Path, clock.OperationId);
                return new SaveOutcome.ExportedOnly(target.Path);
            }

            var trace = snapshot.TraceUtf8;
            Manifest? expected = null;
            FileStamp stamp = await _transaction.WriteAsync(target.Reservation, target.Expected,
                output =>
                {
                    var canvas = new TraceCanvas(snapshot.BaseImage.Width, snapshot.BaseImage.Height);
                    _serializer.Deserialize(snapshot.TraceUtf8, canvas, _limits);
                    if (!clearHistory && snapshot.SavedTrace is { } saved)
                        trace = TraceHistory.Attach(snapshot.TraceUtf8, saved.Bytes, canvas, _limits);
                    if (snapshot.BaseImage.Layout != snapshot.Composite.Layout)
                        throw new InvalidDataException("合成图与底图像素格式不一致。");

                    var thumbnail = PixelBridge.OnWhite(PixelBridge.Resize(snapshot.Composite, 256, ct), ct);
                    clock.Mark(SaveMark.Thumbnail);
                    var document = new FtifDocument(snapshot.Composite, snapshot.BaseImage, thumbnail,
                        trace, snapshot.Dpi, _appVersion);
                    expected = _codec.ExpectedManifest(document, ct);
                    clock.Mark(SaveMark.Manifest);
                    var written = _codec.Write(output, document, ct);
                    CheckManifest(expected, written);
                },
                input => CheckManifest(expected!, _codec.Verify(input, ct)), IsCurrent, ct,
                EnsureTargetNotProtected, clock);

            // 提交结果回报之前会话仍是提交前的状态，据此区分“升级为专有格式”与普通的保存、另存为。
            if (snapshot.SavedTrace is { } savedTrace) savedTrace.Bytes = trace;
            bool upgraded = _sessions.Active is { IsFtifProject: false };
            var committed = new SaveOutcome.Committed(target.Path, snapshot.Revision) { Upgraded = upgraded };
            ReportWritten("已提交工程。", "committed", target.Path, clock.OperationId);
            await ApplyCommitAsync(snapshot.SessionId, committed, stamp);
            return committed;
        }
        catch (SaveFileException ex)
        {
            throw new TargetWriteException(target.Path, ex);
        }
        finally { registered?.CancelOpen(); }
    }

    private async Task ApplyCommitAsync(Guid sessionId, SaveOutcome.Committed committed, FileStamp stamp)
    {
        // 成功替换已达到提交点，迟到的取消与通知失败均不改变磁盘结果。
        try
        {
            _sessions.MarkCommitted(sessionId, committed.Revision, committed.FtifPath, stamp);
        }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(SaveService), "更新已提交工程的会话状态失败。", ex);
        }

        if (Committed is not { } subscribers)
            return;
        foreach (Func<SaveOutcome.Committed, Task> subscriber in subscribers.GetInvocationList())
        {
            try { await subscriber(committed); }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(SaveService), "刷新已提交工程的关联状态失败。", ex);
            }
        }
    }

    private static void ValidateSnapshot(Guid sessionId, DocumentSnapshot? snapshot)
    {
        if (snapshot is null || snapshot.SessionId != sessionId || snapshot.BaseImage is null || snapshot.Composite is null ||
            snapshot.BaseImage.Width != snapshot.Composite.Width || snapshot.BaseImage.Height != snapshot.Composite.Height)
            throw new InvalidDataException("快照缺少当前修订的完整成图。");
    }

    internal static void CheckManifest(Manifest expected, Manifest actual)
    {
        if (actual.V != expected.V || !actual.Canvas.AsSpan().SequenceEqual(expected.Canvas) ||
            actual.Base != expected.Base || actual.Trace != expected.Trace || actual.Composite != expected.Composite)
            throw new InvalidDataException("保存文件清单与快照不一致。");
    }

    internal static bool MatchesExtension(string path, SaveFormat format) =>
        (format, Path.GetExtension(path).ToLowerInvariant()) switch
        {
            (SaveFormat.Ftif, ".ftif") or (SaveFormat.Tiff, ".tif" or ".tiff") or
            (SaveFormat.Png, ".png") or (SaveFormat.Jpeg, ".jpg" or ".jpeg") => true,
            _ => false
        };

    private FileIdentityMatch EvaluateProtectedTarget(SaveSession active, string path, SaveFormat format)
    {
        bool hasUnknown = false;
        FileIdentityMatch Accumulate(FileIdentityMatch current)
        {
            if (current == FileIdentityMatch.Unknown)
                hasUnknown = true;
            return current;
        }

        if (!active.IsFtifProject || active.FlatReadOnly || format != SaveFormat.Ftif)
        {
            if (Accumulate(CompareIdentity(path, active.Path)) == FileIdentityMatch.Same)
                return FileIdentityMatch.Same;
        }

        if (active.ProtectedSourcePath is not null &&
            Accumulate(CompareIdentity(path, active.ProtectedSourcePath)) == FileIdentityMatch.Same)
        {
            return FileIdentityMatch.Same;
        }

        if (active.ProtectedSourcePaths is { Count: > 0 } protectedPaths)
        {
            foreach (string protectedPath in protectedPaths)
            {
                if (Accumulate(CompareIdentity(path, protectedPath)) == FileIdentityMatch.Same)
                    return FileIdentityMatch.Same;
            }
        }

        if (ProtectedSourceIdsProvider?.Invoke() is { Count: > 0 } protectedIds)
        {
            foreach (FileObjectId protectedId in protectedIds)
            {
                if (Accumulate(ComparePathAgainstFileId(path, protectedId)) == FileIdentityMatch.Same)
                    return FileIdentityMatch.Same;
            }
        }

        if ((hasUnknown || HasUnknownProtectedSourceProvider?.Invoke() == true) && !IsConfirmedMissingTarget(path))
            return FileIdentityMatch.Unknown;

        return FileIdentityMatch.Different;
    }

    private static bool IsConfirmedMissingTarget(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return false;

        try
        {
            string fullPath = Path.GetFullPath(targetPath);
            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || ImageSessionService.PathComparer.Equals(target.FullName, fullPath))
                    return false;

                return IsConfirmedMissingTarget(target.FullName);
            }

            return BrowserFileLocation.ProbePresence(fullPath) == FilePresence.Missing;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static FileIdentityMatch ComparePathAgainstFileId(
        string? targetPath,
        FileObjectId protectedId,
        Func<string, FileObjectId?>? readFileId = null,
        Func<string, FilePresence>? probePresence = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return FileIdentityMatch.Different;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(targetPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return FileIdentityMatch.Unknown;
        }

        readFileId ??= FileObjectId.Read;
        probePresence ??= BrowserFileLocation.ProbePresence;

        try
        {
            if (readFileId(fullPath) is { } targetId)
                return targetId == protectedId ? FileIdentityMatch.Same : FileIdentityMatch.Different;

            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || ImageSessionService.PathComparer.Equals(target.FullName, fullPath))
                    return FileIdentityMatch.Unknown;

                return ComparePathAgainstFileId(target.FullName, protectedId, readFileId, probePresence);
            }

            return probePresence(fullPath) == FilePresence.Missing
                ? FileIdentityMatch.Different
                : FileIdentityMatch.Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return FileIdentityMatch.Unknown;
        }
    }

    private FileIdentityMatch CompareIdentity(string? first, string? second) =>
        FileIdentityComparerForTest is { } comparer
            ? comparer(first, second)
            : CompareFileIdentity(first, second);

    internal static FileIdentityMatch CompareFileIdentity(
        string? first,
        string? second,
        Func<string, FileObjectId?>? readFileId = null,
        Func<string, FilePresence>? probePresence = null,
        Func<string, string>? resolvePath = null)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            return FileIdentityMatch.Different;

        string fullFirst;
        string fullSecond;
        try
        {
            fullFirst = Path.GetFullPath(first);
            fullSecond = Path.GetFullPath(second);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return FileIdentityMatch.Unknown;
        }

        if (SaveFileTransaction.PathComparer.Equals(fullFirst, fullSecond))
            return FileIdentityMatch.Same;

        resolvePath ??= CompositeExporter.ResolveFilePath;

        try
        {
            if (BrowserFileLocation.TryResolveIdentity(fullFirst, out var firstLocation, readFileId, probePresence) &&
                BrowserFileLocation.TryResolveIdentity(fullSecond, out var secondLocation, readFileId, probePresence) &&
                firstLocation.Id is not null &&
                secondLocation.Id is not null)
            {
                return firstLocation.Matches(secondLocation)
                    ? FileIdentityMatch.Same
                    : FileIdentityMatch.Different;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Fall back to explicit link resolution; if resolution cannot prove identity either, return Unknown.
        }

        try
        {
            if (SaveFileTransaction.PathComparer.Equals(resolvePath(fullFirst), resolvePath(fullSecond)))
                return FileIdentityMatch.Same;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return FileIdentityMatch.Unknown;
        }

        // Physical identity failed (or existing file lacked an ID), so hard links or bind mounts cannot be ruled out.
        return FileIdentityMatch.Unknown;
    }

    private async Task<SaveOutcome> RunAsync(Func<Action<string?>, Task<SaveOutcome>> operation, string? target,
        SaveStageClock clock, CancellationToken ct)
    {
        string? chosenTarget = target;
        try
        {
            var outcome = await operation(path => chosenTarget = path);
            clock.Mark(SaveMark.Finished);
            ReportTiming(clock, outcome);
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var cancelled = new SaveOutcome.Cancelled();
            clock.Mark(SaveMark.Finished);
            ReportTiming(clock, cancelled);
            return cancelled;
        }
        catch (TargetWriteException ex)
        {
            string reason = FileError(ex.Error.InnerException);
            string message = ex.Error.Stage switch
            {
                SaveFileStage.Create => $"无法创建临时文件：{reason}。",
                SaveFileStage.Encode when ex.Error.InnerException is JsonException json => TraceSaveError(json.Message),
                SaveFileStage.Encode => $"图像写入失败：{reason}。",
                SaveFileStage.Verify => "保存文件校验失败。",
                SaveFileStage.Conflict when ex.Error.InnerException is ProtectedSourceWriteException
                    => Strings.Browser_ExportProtectSource,
                SaveFileStage.Conflict when ex.Error.InnerException is ProtectedSourceIdentityUnknownException
                    => Strings.Save_ProtectedIdentityUnknown,
                SaveFileStage.Conflict => $"“{ex.Path}”已被其他程序修改或删除，本次保存已停止。请另存为新文件，或返回检查原文件。",
                SaveFileStage.Revision => "文档在保存期间已更改，请重新保存。",
                _ => $"无法替换“{ex.Path}”：{reason}。"
            };
            var failed = Failure(message, ex, ex.Path, ex.Error.Stage.ToString(), clock);
            clock.Mark(SaveMark.Finished);
            ReportTiming(clock, failed);
            return failed;
        }
        catch (Exception ex)
        {
            string reason = FileError(ex);
            var failed = Failure(target is null ? $"无法保存：{reason}。" : $"无法导出“{target}”：{reason}。",
                ex, chosenTarget, "decision", clock);
            clock.Mark(SaveMark.Finished);
            ReportTiming(clock, failed);
            return failed;
        }
    }

    private static string FileError(Exception? error) => error switch
    {
        UnauthorizedAccessException => "目录不可写",
        DirectoryNotFoundException => "目标目录不存在",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "文件正被占用",
        IOException io when (io.HResult & 0xFFFF) is 39 or 112 => "磁盘空间不足",
        null => "文件操作失败",
        _ => error.Message.TrimEnd('。', '.')
    };

    private void ReportWritten(string message, string result, string path, string operationId) =>
        EditorServices.ReportDiagnostic(EditorDiagnosticLevel.Information, nameof(SaveService), message,
            new EditorOperationContext(operationId, result, _sessions.Active?.Path, path), null);

    // 计时走调试级别的懒格式化通道：接收端未启用调试级别时不构造文本。
    // 事件只带阶段耗时与结果，不带文档、批注内容与目标路径；记录失败也不会改变保存结果。
    private static void ReportTiming(SaveStageClock clock, SaveOutcome outcome)
    {
        if (!clock.Started)
            return;

        bool succeeded = outcome is SaveOutcome.Committed or SaveOutcome.ExportedOnly;
        string result = outcome switch
        {
            SaveOutcome.Committed => "committed",
            SaveOutcome.ExportedOnly => "exported",
            SaveOutcome.Cancelled => "cancelled",
            _ => "failed"
        };
        EditorDiagnostics.Report(EditorDiagnosticLevel.Debug, nameof(SaveService), () => clock.Describe(outcome),
            () => new EditorOperationContext(clock.OperationId, result, null, null, succeeded ? null : clock.FailureStage));
    }

    private static string TraceSaveError(string reason) =>
        string.Format(Strings.Save_TraceInvalid, reason);

    private SaveOutcome.Failed Failure(string message, Exception ex, string? target, string stage,
        SaveStageClock clock, CaptureDiagnosticContext? capture = null)
    {
        string diagnosticId = clock.OperationId;
        clock.FailureStage = stage;
        EditorServices.ReportDiagnostic(EditorDiagnosticLevel.Error, nameof(SaveService), message,
            new EditorOperationContext(diagnosticId, "failed", _sessions.Active?.Path, target, stage)
            {
                Capture = capture
            }, ex);
        return new SaveOutcome.Failed(message, diagnosticId) { TargetPath = target };
    }

    private sealed record ApprovedTarget(SaveFileTransaction.TargetReservation Reservation, SaveFormat Format,
        FileStamp? Expected) : IDisposable
    {
        public string Path => Reservation.Path;
        public void Dispose() => Reservation.Dispose();
    }

    private sealed class TargetWriteException(string path, SaveFileException error) : IOException(error.Message, error)
    {
        public string Path { get; } = path;
        public SaveFileException Error { get; } = error;
    }

    private sealed class ProtectedSourceWriteException : InvalidOperationException
    {
        public ProtectedSourceWriteException() : base(Strings.Browser_ExportProtectSource) { }
    }

    private sealed class ProtectedSourceIdentityUnknownException : InvalidOperationException
    {
        public ProtectedSourceIdentityUnknownException() : base(Strings.Save_ProtectedIdentityUnknown) { }
    }
}

internal sealed class ActiveEditException : InvalidOperationException
{
    public ActiveEditException() : base(Strings.Save_ActiveEdit) { }
}
