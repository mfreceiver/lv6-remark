using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

internal enum TransferMode { Automatic, Copy, Move }
internal enum TransferConflictChoice { KeepBoth, Skip, Cancel }
internal sealed record TransferItem(string? Path, bool Folder = false)
{
    // 路径无效或当前不可访问时标记为未解析，后续按不支持项跳过。
    internal static TransferItem FromClipboardPath(string? path)
    {
        if (path == null || !System.IO.Path.IsPathFullyQualified(path)) return new(Path: null);
        bool folder = Directory.Exists(path);
        return new(path, folder) { Unresolved = !folder && !File.Exists(path) };
    }

    private bool Unresolved { get; init; }
    internal bool IsImage => !Unresolved && !Folder && Path is { } path && BrowserFormats.Label(path).Length > 0;
}
internal sealed record TransferredFile(string Source, string Target);
internal sealed record TransferResult
{
    // 按真正写入的顺序刷新和选中目标。
    internal List<TransferredFile> Written { get; } = [];
    internal IReadOnlyList<TransferredFile> Completed => Written;
    internal List<string> Skipped { get; } = [];
    internal List<string> LeftoverTemps { get; } = [];
    internal bool Cancelled { get; init; }
    internal bool AllSucceeded => !Cancelled && Skipped.Count == 0 && Written.Count > 0;
}

/// <summary>外部文件的目标判定、整批冲突预检与逐项提交。调用者提供实时的编辑器保护判定。</summary>
internal sealed class BrowserTransferService(
    Func<string, string, bool>? sameRoot = null,
    Func<Stream, Stream, CancellationToken, Task>? copy = null,
    Action<string>? deleteTemporary = null,
    Func<string, FileObjectId?>? readFileId = null)
{
    internal Action<string>? BeforeRename { get; init; }
    internal Action<string>? OnStage { get; init; }
    internal Func<string?, TransferItem> ProbeClipboardPath { get; init; } = TransferItem.FromClipboardPath;

    private readonly Func<string, FileObjectId?> _readFileId = readFileId ?? FileObjectId.Read;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly Func<string, string, bool> _sameRoot = sameRoot ?? SamePathRoot;
    private static bool SamePathRoot(string source, string target) => Paths.Equals(Path.GetPathRoot(source), Path.GetPathRoot(target));
    private readonly Func<Stream, Stream, CancellationToken, Task> _copy = copy ??
        ((source, target, token) => source.CopyToAsync(target, token));
    private readonly Action<string> _deleteTemporary = deleteTemporary ?? BrowserTransferDirectory.DeleteTemporary;

    internal static TransferMode RequestedMode(bool ctrl, bool shift) =>
        ctrl ? TransferMode.Copy : shift ? TransferMode.Move : TransferMode.Automatic;

    internal static TransferMode Decide(bool sameRoot, TransferMode requested) =>
        requested == TransferMode.Automatic ? TransferMode.Copy : requested;

    private sealed record Operation(string Source, string Target, TransferMode Mode, bool Duplicate);
    private sealed record PlanItem(Operation Operation, BrowserTransferDirectory Directory, BrowserFileVersion SourceVersion,
        BrowserFileVersion? TargetVersion, string? ConfirmedTarget = null)
    {
        internal string DiskTarget => Directory.FilePath(Operation.Target);
        internal TransferredFile CaptureTarget() =>
            new(Operation.Source, Operation.Target);
    }
    private sealed class Declined(string reason) : IOException(reason);

    private Operation? Inspect(TransferItem item, string directory, TransferMode mode, Func<string, bool> inUse,
        out string reason, BrowserHoverCache? cache = null, string? retryTarget = null, BrowserTransferDirectory? destination = null)
    {
        if (item.Folder)
            reason = Strings.Transfer_Folder;
        else if (!item.IsImage || item.Path is not { } source)
            reason = Strings.Transfer_Unsupported;
        else
        {
            string target = retryTarget ?? Path.Combine(directory, Path.GetFileName(source));
            bool same = _sameRoot(source, directory);
            bool automatic = mode == TransferMode.Automatic;
            mode = Decide(same, mode);
            bool self = cache?.SameFile(source, target) ??
                (ImageSessionService.PathComparer.Equals(source, target) ||
                 BrowserFileLocation.SameFile(source, destination?.FilePath(target) ?? target));
            if (self && automatic)
                reason = Strings.Transfer_SameFolder;
            else if (!self && inUse(target))
                reason = Strings.Transfer_InUse;
            else
            {
                reason = string.Empty;
                return new(source, target, mode, self);
            }
        }
        return null;
    }

    internal TransferMode? Hover(IEnumerable<TransferItem> items, string directory, TransferMode requested,
        Func<string, bool> inUse, BrowserHoverCache? cache = null)
    {
        if (requested == TransferMode.Move) return null;
        cache ??= new();
        cache.EnterDirectory(directory);
        TransferMode? effect = null;
        TransferMode? unresolved = null;
        foreach (var item in items)
        {
            cache.Cancellation.ThrowIfCancellationRequested();
            try
            {
                var mode = Inspect(item, directory, requested, inUse, out _, cache)?.Mode;
                if (mode == TransferMode.Copy || effect == null) effect = mode;
            }
            catch (Exception ex) when (item.Path != null && BrowserFileFailure.Handles(ex))
            {
                if (cache.FirstWarning(item.Path))
                    EditorServices.ReportWarning(nameof(BrowserTransferService),
                        $"悬停无法核对文件身份，源“{item.Path}”，目标目录“{directory}”。", ex);
                // 有可判定项时以它们为准。只有无法判定的候选时仍允许松手，由执行阶段说明原因。
                var mode = Decide(SamePathRoot(item.Path, directory), requested);
                if (mode == TransferMode.Copy || unresolved == null) unresolved = mode;
            }
        }
        return effect ?? unresolved;
    }

    // 原生清单已经脱离剪贴板锁。按原顺序解析每个槽位，完成后由窗口复核序号。
    internal Task<TransferItem[]> ResolveClipboardPathsAsync(string?[] paths, CancellationToken ct) =>
        Task.Run(() =>
        {
            var items = new TransferItem[paths.Length];
            for (int i = 0; i < paths.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                OnStage?.Invoke("probe");
                items[i] = ProbeClipboardPath(paths[i]);
            }
            return items;
        }, ct);

    // 所有窗口传输共用会话的闸门。别名解析可能访问共享，锁外完成；若登记已换则重新解析。
    private sealed class CommitGate(ImageSessionService session, IExternalTransferPlatform platform,
        ClipboardTransferState? clipboard, CancellationToken ct, Action<string>? onStage)
    {
        private bool _committed;

        private static bool Matches(string path, (string? Active, string? Pending) paths) =>
            BrowserFileLocation.SameFile(path, paths.Active) || BrowserFileLocation.SameFile(path, paths.Pending);

        internal bool InUse(string path) => Matches(path, session.ProtectedPaths());

        internal void CheckBinding()
        {
            ct.ThrowIfCancellationRequested();
            if (clipboard is { } state && platform.ClipboardSequence != state.Sequence)
                throw new ClipboardRejected(Strings.Transfer_ClipboardChanged);
        }

        internal void Authorize()
        {
            ct.ThrowIfCancellationRequested();
            if (!_committed && clipboard is { Mode: TransferMode.Copy, Sequence: not 0 }) CheckBinding();
        }

        internal void Published() => _committed = true;

        internal void Commit(Operation operation, Action commit)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var paths = session.ProtectedPaths();
                bool occupied = Matches(operation.Target, paths);
                onStage?.Invoke("protection");
                if (!session.TryReserveTransfer(paths, ct)) continue;
                try
                {
                    if (occupied || Matches(operation.Target, paths))
                        throw new Declined(Strings.Transfer_InUse);
                    commit();
                    return;
                }
                finally
                {
                    session.FinishTransfer();
                    onStage?.Invoke("released");
                }
            }
        }
    }

    internal Task<TransferResult> ExecuteWindowAsync(TransferItem[] items, BrowserTransferDirectory destination,
        TransferMode mode, ImageSessionService session, IExternalTransferPlatform platform, ClipboardTransferState? clipboard,
        Func<string, Task<TransferConflictChoice>> ask, CancellationToken ct) =>
        Task.Run(() =>
        {
            var gate = new CommitGate(session, platform, clipboard, ct, OnStage);
            return ExecuteCoreAsync(items, destination, mode, gate.InUse, ask, ct, gate);
        }, ct);

    internal async Task<TransferResult> ExecuteAsync(IReadOnlyList<TransferItem> items, string directory,
        TransferMode requested, Func<string, bool> inUse, Func<string, Task<TransferConflictChoice>> ask,
        CancellationToken ct = default)
    {
        if (requested == TransferMode.Move)
            return new TransferResult { Skipped = { Strings.Transfer_CutUnsupported } };
        using var destination = BrowserTransferDirectory.Open(directory);
        return await ExecuteAsync(items, destination, requested, inUse, ask, ct);
    }

    internal Task<TransferResult> ExecuteAsync(IReadOnlyList<TransferItem> items, BrowserTransferDirectory destination,
        TransferMode requested, Func<string, bool> inUse, Func<string, Task<TransferConflictChoice>> ask,
        CancellationToken ct = default) =>
        ExecuteCoreAsync(items, destination, requested, inUse, ask, ct, null);

    private async Task<TransferResult> ExecuteCoreAsync(IReadOnlyList<TransferItem> items, BrowserTransferDirectory destination,
        TransferMode requested, Func<string, bool> inUse, Func<string, Task<TransferConflictChoice>> ask,
        CancellationToken ct, CommitGate? gate)
    {
        var result = new TransferResult();
        if (requested == TransferMode.Move)
        {
            result.Skipped.Add(Strings.Transfer_CutUnsupported);
            return result;
        }
        string directory = destination.DisplayPath;
        var reserved = new HashSet<string>(Paths);

        var candidates = new List<PlanItem>();
        // 保留首次询问前看见的版本。后排的源和目标都可能在前一个弹窗期间换版。
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            string target = directory;
            try
            {
                CheckDirectory(destination);
                var operation = Inspect(item, directory, requested, inUse, out string reason,
                    destination: destination);
                if (operation == null)
                {
                    result.Skipped.Add(reason);
                    continue;
                }
                target = operation.Target;
                var version = BrowserFileVersion.ReadRequired(operation.Source, _readFileId);
                if (!version.Id.HasValue)
                    throw new Declined(Strings.Transfer_SourceUnverified);
                candidates.Add(new(operation, destination, version, BrowserFileVersion.Read(destination.FilePath(target), _readFileId)));
            }
            catch (Exception ex) when (BrowserFileFailure.Handles(ex))
            {
                result.Skipped.Add(FailureReason(ex, item.Path, target));
            }
        }

        OnStage?.Invoke("bind");
        gate?.CheckBinding();

        var plan = new List<PlanItem>();
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var operation = candidate.Operation;
            try
            {
                CheckDirectory(destination);
                var targetVersion = candidate.TargetVersion;
                if (operation.Duplicate || reserved.Contains(operation.Target))
                {
                    operation = operation with { Target = CopyName(operation.Target, reserved, destination) };
                    targetVersion = null;
                }
                if (BrowserFileVersion.Read(destination.FilePath(operation.Target), _readFileId) != targetVersion)
                    throw new Declined(Strings.Transfer_TargetChanged);

                string? confirmed = null;
                if (targetVersion.HasValue)
                {
                    if (!targetVersion.Value.Id.HasValue) throw new Declined(Strings.Transfer_TargetChanged);
                    OnStage?.Invoke("conflict");
                    var choice = await ask(operation.Target);
                    if (choice == TransferConflictChoice.Skip)
                    {
                        result.Skipped.Add(Strings.Transfer_ConflictSkipped);
                        continue;
                    }
                    if (choice != TransferConflictChoice.KeepBoth) return result with { Cancelled = true };
                    confirmed = operation.Target;
                    operation = operation with { Target = CopyName(operation.Target, reserved, destination) };
                }
                plan.Add(candidate with { Operation = operation, TargetVersion = targetVersion, ConfirmedTarget = confirmed });
                reserved.Add(operation.Target);
            }
            catch (Exception ex) when (BrowserFileFailure.Handles(ex))
            {
                result.Skipped.Add(FailureReason(ex, operation.Source, operation.Target));
            }
        }

        for (int index = 0; index < plan.Count; index++)
        {
            var item = plan[index];
            try
            {
                ct.ThrowIfCancellationRequested();
                await CommitAsync(item, inUse, result, ct, gate);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && (result.Written.Count > 0 || result.LeftoverTemps.Count > 0))
            {
                if (result.Written.Count > 0)
                {
                    int remaining = plan.Count - index;
                    result.Skipped.AddRange(Enumerable.Repeat(Strings.Confirm_Cancel, remaining));
                }
                return result with { Cancelled = true };
            }
            catch (ClipboardRejected ex) when (result.LeftoverTemps.Count > 0)
            {
                throw new ClipboardRejected(ex.Message, result.LeftoverTemps);
            }
            catch (Exception ex) when (BrowserFileFailure.Handles(ex))
            {
                result.Skipped.Add(FailureReason(ex, item.Operation.Source, item.Operation.Target));
            }
        }
        return result;
    }

    private static string CopyName(string path, HashSet<string> reserved, BrowserTransferDirectory directory)
    {
        string stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        string extension = Path.GetExtension(path);
        for (int index = 1; ; index++)
        {
            string name = stem + Strings.Transfer_CopySuffix + (index == 1 ? "" : $" ({index})") + extension;
            if (!reserved.Contains(name) && !Path.Exists(directory.FilePath(name))) return name;
        }
    }

    private static void CheckDirectory(BrowserTransferDirectory directory)
    {
        if (!directory.StillSelected()) throw new Declined(Strings.Transfer_DirectoryChanged);
    }

    private void CheckCurrent(PlanItem item, Func<string, bool> inUse)
    {
        var operation = item.Operation;
        CheckDirectory(item.Directory);
        if (inUse(operation.Target))
            throw new Declined(Strings.Transfer_InUse);
        if (BrowserFileVersion.Read(operation.Source, _readFileId) != item.SourceVersion)
            throw new Declined(Strings.Transfer_CopySourceChanged);
        if (item.ConfirmedTarget is { } original &&
            BrowserFileVersion.Read(item.Directory.FilePath(original), _readFileId) != item.TargetVersion)
            throw new Declined(Strings.Transfer_TargetChanged);
        if (BrowserFileVersion.Read(item.DiskTarget, _readFileId) != null)
            throw new Declined(Strings.Transfer_TargetChanged);
    }

    // 目标始终为空位，底层原子改名仍强制禁止覆盖。
    private void Publish(PlanItem item, TransferRename next, CommitGate? gate, CancellationToken ct)
    {
        CheckDirectory(item.Directory);
        ct.ThrowIfCancellationRequested();
        gate?.Authorize();
        next.MoveTo(item.DiskTarget, Path.GetFileName(item.Operation.Target), BeforeRename);
    }

    private async Task CommitAsync(PlanItem item, Func<string, bool> inUse,
        TransferResult result, CancellationToken ct, CommitGate? gate)
    {
        var operation = item.Operation;
        void Commit(Action write)
        {
            ct.ThrowIfCancellationRequested();
            if (gate == null) write();
            else gate.Commit(operation, write);
        }

        CheckCurrent(item, inUse);
        var directory = item.Directory;
        using (var source = OpenRead(operation.Source))
        {
            var openVersion = BrowserFileVersion.ReadHandle(source.SafeFileHandle);
            if (!openVersion.Id.HasValue || openVersion != item.SourceVersion)
                throw new Declined(Strings.Transfer_CopySourceChanged);
            string tempName = $".lv6-{Guid.NewGuid():N}.tmp";
            string temp = directory.FilePath(tempName);
            var output = directory.CreateTemporary(tempName, result.LeftoverTemps);
            using var staged = new TransferRename(directory, temp, output);
            bool published = false;
            try
            {
                await _copy(source, output, ct);
                await output.FlushAsync(ct);
                File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc(source.SafeFileHandle));
                ct.ThrowIfCancellationRequested();
                CheckCurrent(item, inUse);
                if (BrowserFileVersion.ReadHandle(source.SafeFileHandle) != item.SourceVersion)
                    throw new Declined(Strings.Transfer_CopySourceChanged);
                var file = item.CaptureTarget();
                var outputHandle = output.SafeFileHandle;
                OnStage?.Invoke("commit");
                Commit(() =>
                {
                    OnStage?.Invoke("reserved");
                    Publish(item, staged, gate, ct);
                    published = true;
                    gate?.Published();
                    result.Written.Add(file);
                    OnStage?.Invoke("counted");
                    try { output.Dispose(); }
                    catch (Exception close)
                    {
                        outputHandle.Dispose();
                        EditorServices.ReportWarning(nameof(BrowserTransferService), $"副本已发布，关闭输出时出错“{file.Target}”。", close);
                    }
                });
            }
            catch
            {
                if (!published)
                {
                    try { staged.Delete(_deleteTemporary); }
                    catch (Exception ex) when (BrowserFileFailure.Handles(ex))
                    {
                        string actual = output.Name;
                        try { actual = directory.ActualPath(tempName); }
                        catch (Exception lookup) when (BrowserFileFailure.Handles(lookup))
                        {
                            EditorServices.ReportWarning(nameof(BrowserTransferService), $"无法定位残件，创建位置“{actual}”。", lookup);
                        }
                        EditorServices.ReportWarning(nameof(BrowserTransferService), $"无法清理临时文件“{actual}”。", ex);
                        result.LeftoverTemps.Add(actual);
                    }
                }
                throw;
            }
            finally
            {
                if (!published) output.Dispose();
            }
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string FailureReason(Exception ex, string? source, string target)
    {
        if (ex is Declined) return ex.Message;
        EditorServices.ReportWarning(nameof(BrowserTransferService), $"文件传输失败，源“{source}”，目标“{target}”。", ex);
        return BrowserFileFailure.Reason(ex);
    }
}
