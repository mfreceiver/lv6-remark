using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>保存按钮、另存为或离开前的保存请求。</summary>
public enum SaveIntent
{
    Save,
    SaveAs,

    /// <summary>根据离开确认保存工程，导入图的目标默认为同名 .ftif。</summary>
    BeforeSwitch,
    ExportImage,
    ClearHistory
}

/// <summary>绑定保存请求与活动文档身份。</summary>
public sealed record SaveRequest(Guid SessionId, SaveIntent Intent)
{
    internal HistoryClearApproval? HistoryApproval { get; init; }
}

internal sealed record HistoryClearApproval(long Revision, SavedTrace SavedTrace, byte[] Bytes);

/// <summary>一次保存决策的最终结果。</summary>
public abstract record SaveOutcome
{
    /// <summary>指定修订的工程已验证并提交到磁盘。</summary>
    public sealed record Committed(string FtifPath, long Revision) : SaveOutcome
    {
        /// <summary>提交前文档还不是工程：这次提交把它升级成了专有格式。</summary>
        public bool Upgraded { get; init; }
    }

    /// <summary>平面文件已导出。</summary>
    public sealed record ExportedOnly(string Path) : SaveOutcome;

    /// <summary>保存请求已取消。</summary>
    public sealed record Cancelled : SaveOutcome;

    /// <summary>保存失败并携带面向用户的原因。</summary>
    public sealed record Failed(string UserMessage, string? DiagnosticId) : SaveOutcome
    {
        /// <summary>已确定的目标文件。保存被当前编辑操作挡下时为当前文档路径。</summary>
        public string? TargetPath { get; init; }

        internal bool KeepEditorFocus { get; init; }

        internal string DialogMessage => DiagnosticId is { } id
            ? $"{UserMessage}\n操作编号 {id}"
            : UserMessage;
    }
}

/// <summary>供各保存入口使用的统一协调接口。</summary>
public interface ISaveService
{
    Task<SaveOutcome> SaveAsync(SaveRequest request, CancellationToken ct);
}

/// <summary>打开、确认覆盖或提交时采集的文件版本。</summary>
public readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc);

/// <summary>同一文档修订的原图、完整成图及轨迹快照。</summary>
public sealed record DocumentSnapshot(Guid SessionId, long Revision, PixelBuffer BaseImage,
    PixelBuffer Composite, ReadOnlyMemory<byte> TraceUtf8, Dpi Dpi)
{
    internal SavedTrace? SavedTrace { get; init; }
}

/// <summary>在原图坐标系中捕获同一修订的完整内容。</summary>
public interface IDocumentCapture
{
    /// <summary>检查打开保存对话框前需要完成的编辑操作。</summary>
    Task<string?> GetSaveBlockReasonAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    Task<DocumentSnapshot> CaptureAsync(Guid sessionId, CancellationToken ct);
}

/// <summary>用户可选择输出的平面图格式。</summary>
public enum ExportFormat { Tiff, Png, Jpeg }

/// <summary>用户在升级或覆盖提示中的选择。</summary>
public enum SaveDecision { Proceed, SaveAs, Cancel }

/// <summary>保存选择器支持的工程与平面格式。</summary>
public enum SaveFormat { Ftif, Tiff, Png, Jpeg }

/// <summary>保存选择器确定的本地路径与编码格式。</summary>
public sealed record SaveTarget(string Path, SaveFormat Format);

/// <summary>由窗口提供保存决策，关闭或 Esc 视为取消。</summary>
public interface ISaveDialogs
{
    Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct);
    Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct);
    Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct);
    Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct);
    Task<bool> CorrectExtensionAsync(CancellationToken ct);
}

/// <summary>保存和切换闸门读取的活动会话状态。</summary>
public sealed record SaveSession(Guid Id, string Path, bool IsFtifProject, bool FlatReadOnly,
    long Revision, long SavedRevision, FileStamp OpeningStamp, string? ProtectedSourcePath = null)
{
    internal bool HasSourcePath { get; init; } = true;
    internal IReadOnlyList<string>? ProtectedSourcePaths { get; init; }
    internal FileObjectId? ActiveFileId { get; init; }
    internal IReadOnlyList<FileObjectId>? ProtectedSourceIds { get; init; }
    public bool IsDirty => Revision != SavedRevision;

    public bool Equals(SaveSession? other) =>
        other is not null &&
        Id == other.Id &&
        string.Equals(Path, other.Path, StringComparison.Ordinal) &&
        IsFtifProject == other.IsFtifProject &&
        FlatReadOnly == other.FlatReadOnly &&
        Revision == other.Revision &&
        SavedRevision == other.SavedRevision &&
        OpeningStamp == other.OpeningStamp &&
        string.Equals(ProtectedSourcePath, other.ProtectedSourcePath, StringComparison.Ordinal) &&
        HasSourcePath == other.HasSourcePath &&
        SameProtectedPaths(ProtectedSourcePaths, other.ProtectedSourcePaths);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Path, StringComparer.Ordinal);
        hash.Add(IsFtifProject);
        hash.Add(FlatReadOnly);
        hash.Add(Revision);
        hash.Add(SavedRevision);
        hash.Add(OpeningStamp);
        hash.Add(ProtectedSourcePath, StringComparer.Ordinal);
        hash.Add(HasSourcePath);
        hash.Add(HashProtectedPaths(ProtectedSourcePaths));
        return hash.ToHashCode();
    }

    private static bool SameProtectedPaths(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        if (ReferenceEquals(first, second))
            return true;

        bool firstEmpty = first is null || first.Count == 0;
        bool secondEmpty = second is null || second.Count == 0;
        if (firstEmpty || secondEmpty)
            return firstEmpty == secondEmpty;

        var set = new HashSet<string>(first!, SaveFileTransaction.PathComparer);
        return set.SetEquals(second!);
    }

    private static int HashProtectedPaths(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
            return 0;

        if (paths.Count == 1)
            return SaveFileTransaction.PathComparer.GetHashCode(paths[0]);

        var seen = new HashSet<string>(SaveFileTransaction.PathComparer);
        int combined = 0;
        foreach (string path in paths)
        {
            if (seen.Add(path))
                combined ^= SaveFileTransaction.PathComparer.GetHashCode(path);
        }

        return combined;
    }
}

/// <summary>读取活动修订并在磁盘提交后更新会话。</summary>
public interface ISaveSession
{
    SaveSession? Active { get; }
    void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp);
}

/// <summary>同一编辑会话共享的保存及切换操作闸门。</summary>
public sealed class DocumentOperationGate
{
    private readonly object _sync = new();
    private Task _tail = Task.CompletedTask;

    internal Task<PixelBuffer?> CaptureCompositeAsync(ISaveSession sessions, IDocumentCapture capture, CancellationToken ct)
    {
        // 绑定发起操作时的会话和修订。排队期间切图或编辑后，原先的输出确认不再有效。
        var requested = sessions.Active;
        return RunAsync<PixelBuffer?>(async () =>
        {
            if (requested is null || sessions.Active is not { } active ||
                active.Id != requested.Id || active.Revision != requested.Revision)
                return null;

            // 提交文字编辑可能推进修订，以实际捕获的同一会话快照为准。
            var snapshot = await capture.CaptureAsync(requested.Id, ct);
            return sessions.Active is { } current && current.Id == requested.Id &&
                snapshot.SessionId == requested.Id && snapshot.Revision == current.Revision
                ? snapshot.Composite : null;
        }, ct);
    }

    internal async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_sync)
        {
            previous = _tail;
            _tail = next.Task;
        }

        try
        {
            await previous.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return await operation();
        }
        finally
        {
            // 取消排队请求时，后续请求仍须等待原持锁者。
            if (previous.IsCompleted)
                next.SetResult();
            else
                _ = ReleaseAfterAsync(previous, next);
        }
    }

    private static async Task ReleaseAfterAsync(Task previous, TaskCompletionSource next)
    {
        await previous.ConfigureAwait(false);
        next.SetResult();
    }
}
