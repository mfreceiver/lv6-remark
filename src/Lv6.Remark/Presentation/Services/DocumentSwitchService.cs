using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

/// <summary>共享脏文档决策的文件、导航及窗口操作。</summary>
public enum SwitchReason
{
    OpenFile, Previous, Next, Drop, OpenFromBrowser, Pipe,
    ReturnToBrowser, OpenFolder, CloseEditor, CloseBrowser, Exit
}

/// <summary>切换、关闭或退出请求的处理结果。</summary>
public enum SwitchResult { Applied, Stayed, Failed }

/// <summary>在执行窗口动作或更换文档前统一处理活动修订。</summary>
public interface IDocumentSwitchService
{
    Task<SwitchResult> RequestSwitchAsync(string? nextPath, SwitchReason reason, CancellationToken ct);
}

/// <summary>已修改文档的离开决策。</summary>
public enum SwitchDecision { Save, Discard, Cancel }

/// <summary>由窗口、会话与设置提供的切换宿主操作。</summary>
public interface IDocumentSwitchHost : ISaveSession
{
    string? GetSwitchBlockReason() => null;
    void ShowSwitchBlocked(string userMessage) { }

    /// <summary>离开前的保存被挡下（例如输入还没提交）：宿主用与手动保存失败一致的说法说明原因。</summary>
    void ShowSaveBlocked(SaveOutcome.Failed failed) => ShowSwitchBlocked(failed.UserMessage);
    Task<bool> TryCommitActiveEditAsync(CancellationToken ct);
    Task<SwitchDecision> ConfirmDirtyAsync(SaveSession active, SwitchReason reason, CancellationToken ct);
    string? ResolveAdjacentPath(string currentPath, SwitchReason reason);
    void BeginOpen(string path);
    void CancelOpen();
    Task<bool> PrepareOpenAsync(ImportedDocument candidate, CancellationToken ct);
    void Install(ImportedDocument candidate, SwitchReason reason);
    Task ApplyWindowActionAsync(string? nextPath, SwitchReason reason, CancellationToken ct);
    Task ShowFailureAsync(string userMessage, CancellationToken ct);

    /// <summary>离开前“先保存”已提交成功；宿主据此给出与手动保存一致的结果提示。</summary>
    void NotifyCommitted(SaveOutcome.Committed committed) { }

    /// <summary>离开前的保存失败对话框已结束；宿主据此提示目标路径和失败原因。</summary>
    void NotifySaveFailed(SaveOutcome.Failed failed) { }

    /// <summary>切换没有发生（用户取消、被挡下或候选验证拒绝）；宿主据此结束这次离开流程。</summary>
    void NotifyStayed() { }

    /// <summary>
    /// 候选文件的扩展名与实际格式不符：宿主征询是否更名后打开。默认静默取消，
    /// 没有界面的宿主不会更名任何文件（D165）。
    /// </summary>
    Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(ExtensionMismatchException mismatch, CancellationToken ct) =>
        Task.FromResult(ExtensionRenameOutcome.Cancelled());
}

/// <summary>按请求顺序处理离开决策，候选验证后才替换当前会话。</summary>
public sealed class DocumentSwitchService(
    IDocumentSwitchHost host, SaveService save, IImageImportDispatcher importer) : IDocumentSwitchService
{
    public async Task<SwitchResult> RequestSwitchAsync(string? nextPath, SwitchReason reason, CancellationToken ct)
    {
        bool adjacent = reason is SwitchReason.Previous or SwitchReason.Next;
        Guid? sourceId = adjacent ? host.Active?.Id : null;
        SwitchResult result;
        try
        {
            result = await save.Gate.RunAsync(() => ApplyAsync(nextPath, reason, adjacent, sourceId, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = SwitchResult.Stayed;
        }

        // 取消、被挡下或候选验证拒绝都是“这次离开没有发生”：宿主据此结束离开流程，
        // 例如把已经落盘的保存结果显示出来。
        if (result == SwitchResult.Stayed)
            host.NotifyStayed();
        return result;
    }

    private async Task<SwitchResult> ApplyAsync(string? nextPath, SwitchReason reason,
        bool adjacent, Guid? sourceId, CancellationToken ct)
    {
        try
        {
            if (adjacent)
            {
                if (host.Active is not { } current || current.Id != sourceId)
                    return SwitchResult.Stayed;
                nextPath = host.ResolveAdjacentPath(current.Path, reason);
            }

            bool opensFile = OpensFile(reason);
            if (opensFile && string.IsNullOrWhiteSpace(nextPath))
                return SwitchResult.Stayed;
            if (host.GetSwitchBlockReason() is { } reasonToStay)
            {
                host.ShowSwitchBlocked(reasonToStay);
                return SwitchResult.Stayed;
            }
            if (opensFile)
                nextPath = Path.GetFullPath(nextPath!);

            if (!await host.TryCommitActiveEditAsync(ct))
            {
                host.ShowSwitchBlocked(Strings.Save_ActiveEdit);
                return SwitchResult.Stayed;
            }

            if (host.Active is { IsDirty: true } active)
            {
                var decision = await host.ConfirmDirtyAsync(active, reason, ct);

                ct.ThrowIfCancellationRequested();
                if (decision == SwitchDecision.Cancel)
                    return SwitchResult.Stayed;
                if (decision == SwitchDecision.Save)
                {
                    var outcome = await save.SaveCoreAsync(new SaveRequest(active.Id, SaveIntent.BeforeSwitch), ct);
                    if (outcome is SaveOutcome.Failed failed)
                    {
                        if (failed.KeepEditorFocus)
                        {
                            host.ShowSaveBlocked(failed);
                            return SwitchResult.Stayed;
                        }

                        await ReportFailureAsync(failed.DialogMessage, ct);
                        host.NotifySaveFailed(failed);
                        return SwitchResult.Failed;
                    }

                    if (outcome is not SaveOutcome.Committed committed ||
                        host.Active is not { } after || after.Id != active.Id ||
                        after.Revision != committed.Revision || after.IsDirty)
                        return SwitchResult.Stayed;

                    // 离开后编辑器不再显示这个文档，提示是用户得知“已保存”的唯一途径。
                    host.NotifyCommitted(committed);
                }

                // 放弃和保存仅授权当前会话，防止排队期间的修改被无意丢弃。
                if (decision == SwitchDecision.Discard &&
                    (host.Active?.Id != active.Id || host.Active?.Revision != active.Revision))
                    return SwitchResult.Stayed;
            }

            ct.ThrowIfCancellationRequested();
            if (opensFile)
                return await OpenAsync(nextPath!, reason, ct);

            await host.ApplyWindowActionAsync(nextPath, reason, ct);
            return SwitchResult.Applied;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return SwitchResult.Stayed;
        }
        catch (Exception ex)
        {
            return await FailAsync(nextPath, reason, ex, ct);
        }
    }

    private async Task<SwitchResult> FailAsync(string? nextPath, SwitchReason reason, Exception ex, CancellationToken ct)
    {
        EditorServices.ReportDiagnostic(EditorDiagnosticLevel.Error, nameof(DocumentSwitchService), "无法切换文档。",
            new EditorOperationContext(Guid.NewGuid().ToString("N"), "failed", host.Active?.Path, nextPath,
                OpensFile(reason) ? "open" : "window"), ex);
        string message = ex switch
        {
            FileNotFoundException or DirectoryNotFoundException when OpensFile(reason) => $"找不到文件“{nextPath}”。",
            UnauthorizedAccessException when OpensFile(reason) => $"无权读取“{nextPath}”。",
            _ when !OpensFile(reason) => ex.Message,
            _ => $"无法读取“{nextPath}”：{ex.Message}"
        };
        await ReportFailureAsync(message, ct);
        return SwitchResult.Failed;
    }

    private async Task<SwitchResult> OpenAsync(string path, SwitchReason reason, CancellationToken ct)
    {
        (Guid Id, long Revision)? baseline = host.Active is { } active ? (active.Id, active.Revision) : null;
        try
        {
            return await OpenCoreAsync(path, reason, baseline, ct);
        }
        catch (ExtensionMismatchException mismatch)
        {
            // 走到这里时读句柄与待打开占位都已释放，更名不会撞上自己持有的文件。
            return await RenameAndOpenAsync(path, reason, mismatch, baseline, ct);
        }
    }

    private async Task<SwitchResult> RenameAndOpenAsync(string originalPath, SwitchReason reason,
        ExtensionMismatchException mismatch, (Guid Id, long Revision)? baseline, CancellationToken ct)
    {
        if (!MatchesBaseline(baseline))
            return SwitchResult.Stayed;

        string newPath;
        try
        {
            var outcome = await host.ConfirmExtensionRenameAsync(mismatch, ct);
            if (ct.IsCancellationRequested || outcome.Status == ExtensionRenameStatus.Cancelled)
                return SwitchResult.Stayed;
            if (outcome.Status != ExtensionRenameStatus.Renamed || string.IsNullOrWhiteSpace(outcome.NewPath))
            {
                await ReportFailureAsync(outcome.Message ?? Strings.Import_RenameInvalidTarget, ct);
                return SwitchResult.Failed;
            }

            if (!MatchesBaseline(baseline))
                return SwitchResult.Stayed;

            newPath = outcome.NewPath!;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return SwitchResult.Stayed;
        }
        catch (Exception ex)
        {
            return await FailAsync(originalPath, reason, ex, ct);
        }

        // 只重试一次：重试仍失败按普通打开错误处理，绝不再进入更名流程。
        string notice = ImportMessageFormats.Format(ImportMessageFormats.RenamedAndOpened, Path.GetFileName(newPath));
        try
        {
            return await OpenCoreAsync(newPath, reason, baseline, ct, notice, mismatch.SourceStamp, mismatch.SourceFileId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return SwitchResult.Stayed;
        }
        catch (Exception ex)
        {
            return await FailAsync(newPath, reason, ex, ct);
        }
    }

    private bool MatchesBaseline((Guid Id, long Revision)? baseline) => baseline switch
    {
        null => host.Active is null,
        { } expected => host.Active is { } current && current.Id == expected.Id && current.Revision == expected.Revision
    };

    private async Task<SwitchResult> OpenCoreAsync(string path, SwitchReason reason, (Guid Id, long Revision)? baseline,
        CancellationToken ct, string? extraNotice = null, FileStamp? expectedStamp = null, FileObjectId? expectedFileId = null)
    {
        try
        {
            if (host is ITransferHost desktop) await desktop.TransferSession.BeginOpenAsync(path, ct);
            else host.BeginOpen(path);
            var candidate = (ImportedDocument)await importer.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), ct);
            if (host is ITransferHost transferHost)
                transferHost.TransferSession.UpdatePendingOpenFileId(path, candidate.OpeningFileId);
            if (expectedStamp is { } stamp && expectedFileId is { } id
                && !ImageExtensionRenameHelper.MatchesExpectedVersion(candidate.OpeningStamp, candidate.OpeningFileId, stamp, id))
                throw new IOException(ImportMessageFormats.Format(ImportMessageFormats.RenameSourceChanged, Path.GetFileName(path)));

            if (!await host.PrepareOpenAsync(candidate, ct))
                return SwitchResult.Stayed;
            ct.ThrowIfCancellationRequested();
            if (!MatchesBaseline(baseline))
                return SwitchResult.Stayed;

            if (extraNotice is not null)
            {
                candidate = candidate with { Notice = candidate.Notice is { } existing ? extraNotice + Environment.NewLine + existing : extraNotice };
            }

            host.Install(candidate, reason);
            var outcome = candidate.FlatReadOnly ? "read-only" : candidate.NeedsCompositeRebuild ? "rebuild" : "opened";
            var level = candidate.Warnings.Count > 0 || candidate.TraceCompatibility is not null
                ? EditorDiagnosticLevel.Warning : EditorDiagnosticLevel.Information;
            string message = candidate.Notice ?? "已打开图片。";
            if (candidate.Warnings.Count > 0)
                message += $" [{string.Join(", ", candidate.Warnings)}]";
            EditorServices.ReportDiagnostic(level, nameof(DocumentSwitchService), message,
                new EditorOperationContext(Guid.NewGuid().ToString("N"), outcome, path), candidate.TraceCompatibility);
            return SwitchResult.Applied;
        }
        finally
        {
            try { host.CancelOpen(); }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(DocumentSwitchService), "无法清除待打开路径。", ex);
            }
        }
    }

    private static bool OpensFile(SwitchReason reason) =>
        reason is SwitchReason.OpenFile or SwitchReason.Previous or SwitchReason.Next
            or SwitchReason.Drop or SwitchReason.OpenFromBrowser or SwitchReason.Pipe;

    private async Task ReportFailureAsync(string message, CancellationToken ct)
    {
        try { await host.ShowFailureAsync(message, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(DocumentSwitchService), "无法显示切换失败提示。", ex);
        }
    }
}
