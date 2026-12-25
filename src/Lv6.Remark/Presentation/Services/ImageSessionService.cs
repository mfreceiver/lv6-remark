using System.Runtime.ExceptionServices;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

/// <summary>会话服务已提交的目录快照：规范目录路径与列表代次。</summary>
internal readonly record struct FolderSnapshot(string Directory, long Generation)
{
    public bool HasDirectory => Directory.Length > 0;
}

/// <summary>会话目录枚举的提交结果。</summary>
internal enum FolderRefreshOutcome
{
    Committed,
    Superseded
}

/// <summary>编辑会话的打开入口。</summary>
public enum EntryOrigin { Browser, DirectFile }

/// <summary>独立于编辑会话的浏览器选中路径。</summary>
public sealed record BrowserSelection(string? Path)
{
    /// <summary>该选中路径所属的列表代次；只有与当前 <see cref="FolderListing.Generation"/> 一致时才属于有效列表。</summary>
    internal long Generation { get; init; }
}

/// <summary>打开或保存时取得的文件版本。</summary>
public readonly record struct SessionFileStamp(long Length, DateTime LastWriteTimeUtc)
{
    internal static SessionFileStamp Read(string path)
    {
        var info = new FileInfo(path);
        return new SessionFileStamp(info.Length, info.LastWriteTimeUtc);
    }
}

/// <summary>导入器需交给会话服务的已解码文档元数据。</summary>
public sealed record SessionDocument(string Path, bool IsFtifProject, bool FlatReadOnly,
    bool NeedsCompositeRebuild, SessionFileStamp OpeningStamp);

/// <summary>编辑文档身份、入口、文件版本及当前和已保存修订。</summary>
public sealed record EditorSession(Guid Id, string Path, EntryOrigin Origin, bool IsFtifProject,
    bool FlatReadOnly, long Revision, long SavedRevision, SessionFileStamp OpeningStamp)
{
    /// <summary>当前修订是否尚未保存。</summary>
    public bool IsDirty => Revision != SavedRevision;
}

/// <summary>目录、浏览选中及活动编辑文档的会话接口。</summary>
public interface IImageSessionService
{
    FolderListing Folder { get; }
    BrowserSelection Selection { get; }
    EditorSession? Active { get; }
    string? PendingOpenPath { get; }
    Task RefreshFolderAsync(string directory, CancellationToken ct);
    void SelectInBrowser(string? path);
    void BeginOpen(string path);
    void CancelOpen();
    void Install(SessionDocument ready, EntryOrigin origin);
    void MarkCommitted(Guid sessionId, long revision, string path, SessionFileStamp stamp);
}

// 桌面宿主的开图和另存共用 DocumentOperationGate，登记不会互相嵌套。
internal interface ITransferHost
{
    ImageSessionService TransferSession { get; }
}

/// <summary>管理独立的目录清单、浏览选中、待打开路径和文档会话。</summary>
/// <remarks>由应用的 UI 线程协调状态变更，目录枚举在后台执行。</remarks>
public sealed class ImageSessionService : IImageSessionService
{
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // 界面登记路径，后台登记单次发布或删源。短锁只保护内存，不跨文件操作、剪贴板调用或事件派发。
    internal Lock TransferGate { get; } = new();

    internal (string? Active, string? Pending) ProtectedPaths()
    {
        lock (TransferGate) return (Active?.Path, PendingOpenPath);
    }

    private TaskCompletionSource? _publishing;
    private long _publishGeneration;
    internal Func<string, FileObjectId?> ReadPendingOpenFileId { get; set; } = FileObjectId.Read;

    internal bool TryReserveTransfer((string? Active, string? Pending) expected, CancellationToken ct)
    {
        lock (TransferGate)
        {
            ct.ThrowIfCancellationRequested();
            if (expected != (Active?.Path, PendingOpenPath)) return false;
            if (_publishing != null) throw new IOException(Strings.Transfer_InUse);
            _publishGeneration++;
            _publishing = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    internal void FinishTransfer()
    {
        TaskCompletionSource completed;
        lock (TransferGate)
        {
            completed = _publishing!;
            _publishing = null;
            _publishGeneration++;
        }
        completed.SetResult();
    }

    internal async Task BeginOpenAsync(string path, CancellationToken ct)
    {
        string full = Path.GetFullPath(path);
        // 5 秒超时仅约束等待传输发布的时间，不计入锁外的文件对象 ID 查询耗时。
        TimeSpan remainingTransferWait = TimeSpan.FromSeconds(5);
        while (true)
        {
            Task? wait = null;
            long seenGeneration;
            lock (TransferGate)
            {
                ct.ThrowIfCancellationRequested();
                seenGeneration = _publishGeneration;
                if (_publishing is { } publishing)
                    wait = publishing.Task;
            }

            if (wait is not null)
            {
                if (remainingTransferWait <= TimeSpan.Zero)
                    throw new IOException(Strings.Transfer_InUse);
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(remainingTransferWait);
                try { await wait.WaitAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException(Strings.Transfer_InUse);
                }
                remainingTransferWait -= System.Diagnostics.Stopwatch.GetElapsedTime(started);
                continue;
            }

            FileObjectId? pendingId = ReadPendingOpenFileId(full);
            lock (TransferGate)
            {
                ct.ThrowIfCancellationRequested();
                if (_publishing is null && _publishGeneration == seenGeneration)
                {
                    PendingOpenPath = full;
                    PendingOpenFileId = pendingId;
                    return;
                }
            }
        }
    }

    internal void UpdatePendingOpenFileId(string path, FileObjectId? fileId)
    {
        if (fileId is not { } id)
            return;
        string full = Path.GetFullPath(path);
        lock (TransferGate)
        {
            if (PathComparer.Equals(PendingOpenPath, full))
                PendingOpenFileId = id;
        }
    }

    private long _refreshRequest;
    private long _lastRevision;

    public FolderListing Folder { get; private set; } = new(string.Empty, [], [], 0);
    public BrowserSelection Selection { get; private set; } = new(null);
    public EditorSession? Active { get; private set; }
    public string? PendingOpenPath { get; private set; }
    internal FileObjectId? PendingOpenFileId { get; private set; }

    /// <summary>目录、浏览选中或活动文档状态改变时触发。</summary>
    public event Action? Changed;

    /// <summary>提交后通知旧、新路径，以便失效图像缓存并更新最近文件。</summary>
    public event Action<string, string>? Committed;

    internal FolderSnapshot Snapshot => new(Folder.Directory, Folder.Generation);

    internal static string? TryNormalizeDirectoryPath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    internal static bool SamePath(string? left, string? right) =>
        TryNormalizeDirectoryPath(left) is { } a &&
        TryNormalizeDirectoryPath(right) is { } b &&
        PathComparer.Equals(a, b);

    internal static bool SameSnapshot(FolderSnapshot left, FolderSnapshot right) =>
        left.Generation == right.Generation &&
        PathComparer.Equals(left.Directory, right.Directory);

    /// <summary>外部或界面即将开始打开某个文件时触发（此时尚在读取前）。</summary>
    internal event Action<string>? OpenStarting;

    public Task RefreshFolderAsync(string directory, CancellationToken ct) =>
        RefreshFolderAsync(directory, new BrowserSortOrder(), ct);

    /// <summary>仅限测试：开始枚举前的异步门栓。</summary>
    internal Func<string, CancellationToken, Task>? BeforeRefreshForTest { get; set; }

    /// <summary>仅限测试：后台真实枚举完成（成功或已知异常）后、UI 续体校验最新请求并提交或抛错前的异步门栓，不接读取取消令牌。</summary>
    internal Func<string, Exception?, Task>? AfterEnumerationForTest { get; set; }

    /// <summary>重新枚举目录并读取大小、修改时间，再按给定顺序排列；可选按格式分组。</summary>
    public async Task RefreshFolderAsync(string directory, BrowserSortOrder order, CancellationToken ct) =>
        _ = await RefreshFolderCoreAsync(directory, order, ct);

    /// <summary>
    /// 目录枚举内部核心：取号位于首个可能挂起点之前，显式区分已提交与已过期；
    /// 过期请求的成功结果与已知枚举异常均作为已过期丢弃，不得写入会话或伪装成当前权威失败。
    /// </summary>
    internal async Task<FolderRefreshOutcome> RefreshFolderCoreAsync(string directory, BrowserSortOrder order,
        CancellationToken ct, long sampleEpoch = 0)
    {
        long request = ++_refreshRequest;
        if (BeforeRefreshForTest is { } before)
            await before(directory, ct);
        if (request != _refreshRequest)
            return FolderRefreshOutcome.Superseded;
        ct.ThrowIfCancellationRequested();

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception ex) when (IsKnownRefreshFailure(ex))
        {
            if (request != _refreshRequest)
                return FolderRefreshOutcome.Superseded;
            throw;
        }

        (IReadOnlyList<BrowserFileEntry> Files, IReadOnlyList<string> Directories, FileObjectId? Id)? listing = null;
        ExceptionDispatchInfo? failure = null;
        try
        {
            listing = await Task.Run(() =>
            {
                var beforeId = FileObjectId.Read(fullPath);
                var files = ListFiles(fullPath, order, ct);
                var directories = ListDirectories(fullPath, ct);
                var afterId = FileObjectId.Read(fullPath);
                var id = beforeId.HasValue && beforeId == afterId ? beforeId : null;
                return (Files: files, Directories: directories, Id: id);
            }, ct);
        }
        catch (Exception ex) when (IsKnownRefreshFailure(ex))
        {
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        if (AfterEnumerationForTest is { } after)
            await after(fullPath, failure?.SourceException);

        if (request != _refreshRequest)
            return FolderRefreshOutcome.Superseded;
        ct.ThrowIfCancellationRequested();
        if (failure is not null)
            failure.Throw();

        var committed = listing!.Value;
        string? selected = Selection.Path;
        long nextGeneration = Folder.Generation + 1;
        Folder = new FolderListing(fullPath, committed.Directories, committed.Files, nextGeneration)
        {
            DirectoryId = committed.Id,
            SortOrder = order,
            SampleEpoch = sampleEpoch
        };
        Selection = new BrowserSelection(committed.Files.FirstOrDefault(file => PathComparer.Equals(file.Path, selected))?.Path)
        {
            Generation = nextGeneration
        };
        Changed?.Invoke();
        return FolderRefreshOutcome.Committed;
    }

    private static bool IsKnownRefreshFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    /// <summary>清空当前浏览目录与列表选中项（保留活动编辑会话），用于当前目录消失或不可读时退出旧快照。</summary>
    internal bool ClearFolder()
    {
        ++_refreshRequest;
        if (Folder.Directory.Length == 0 && Folder.Files.Count == 0 && Folder.Directories.Count == 0 &&
            Folder.DirectoryId is null && Selection.Path is null)
        {
            return false;
        }

        long nextGeneration = Folder.Generation + 1;
        Folder = new FolderListing(string.Empty, [], [], nextGeneration);
        Selection = new BrowserSelection(null) { Generation = nextGeneration };
        Changed?.Invoke();
        return true;
    }

    private static IReadOnlyList<BrowserFileEntry> ListFiles(string directory, BrowserSortOrder order, CancellationToken ct)
    {
        var files = new List<BrowserFileEntry>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            string format = BrowserFormats.Label(file.Name);
            if (format.Length > 0 && (file.Attributes & FileAttributes.Hidden) == 0)
            {
                files.Add(new BrowserFileEntry(file.FullName, format, file.Length, file.LastWriteTimeUtc));
            }
        }

        return BrowserSortOrder.Sort(files, order);
    }

    /// <summary>列出可见且非链接的子文件夹，按名称排序。</summary>
    private static IReadOnlyList<string> ListDirectories(string directory, CancellationToken ct)
    {
        var directories = new List<DirectoryInfo>();
        foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            var attributes = child.Attributes;
            if ((attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) == 0)
            {
                directories.Add(child);
            }
        }

        return Array.AsReadOnly(directories
            .OrderBy(child => child.Name, PathComparer)
            .ThenBy(child => child.FullName, StringComparer.Ordinal)
            .Select(child => child.FullName).ToArray());
    }

    /// <summary>判断路径后缀是否为浏览器展示的图片格式。</summary>
    public static bool IsSupportedExtension(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".ftif" or ".tif" or ".tiff" or ".png" or ".jpg" or ".jpeg" or ".bmp";

    public void SelectInBrowser(string? path)
    {
        string? fullPath = path is null ? null : Path.GetFullPath(path);
        string? selected = Folder.Files.FirstOrDefault(item => PathComparer.Equals(item.Path, fullPath))?.Path;
        if (PathComparer.Equals(Selection.Path, selected) && Selection.Generation == Folder.Generation)
        {
            return;
        }

        Selection = new BrowserSelection(selected) { Generation = Folder.Generation };
        EditorDiagnostics.Report(EditorDiagnosticLevel.Debug, nameof(ImageSessionService),
            () => selected is null ? Strings.Diagnostics_BrowserSelectionCleared : Strings.Diagnostics_BrowserSelection,
            () => new EditorOperationContext(Guid.NewGuid().ToString("N"), DocumentPath: selected));
        Changed?.Invoke();
    }

    public void BeginOpen(string path)
    {
        string fullPath = Path.GetFullPath(path);
        FileObjectId? pendingId = FileObjectId.Read(fullPath);
        lock (TransferGate)
        {
            if (_publishing != null) throw new IOException(Strings.Transfer_InUse);
            PendingOpenPath = fullPath;
            PendingOpenFileId = pendingId;
        }

        OpenStarting?.Invoke(fullPath);
    }

    public void CancelOpen()
    {
        lock (TransferGate)
        {
            PendingOpenPath = null;
            PendingOpenFileId = null;
        }
    }

    internal void EnsurePendingOpenMatches(string path)
    {
        string fullPath = Path.GetFullPath(path);
        lock (TransferGate)
        {
            if (!PathComparer.Equals(PendingOpenPath, fullPath))
                throw new InvalidOperationException("候选文档与待打开路径不一致。");
        }
    }

    public void Install(SessionDocument ready, EntryOrigin origin) => Install(ready, origin, 0);

    internal static EditorSession PrepareInstall(SessionDocument ready, EntryOrigin origin, long revision)
    {
        string path = Path.GetFullPath(ready.Path);
        return new EditorSession(Guid.NewGuid(), path, origin, ready.IsFtifProject,
            ready.FlatReadOnly, revision, ready.NeedsCompositeRebuild ? -1 : revision, ready.OpeningStamp);
    }

    internal string? CommitInstall(EditorSession prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        string? previousPath;
        lock (TransferGate)
        {
            if (!PathComparer.Equals(PendingOpenPath, prepared.Path))
            {
                throw new InvalidOperationException("候选文档与待打开路径不一致。");
            }

            previousPath = Active?.Path;
            _lastRevision = prepared.Revision;
            Active = prepared;
            PendingOpenPath = null;
            PendingOpenFileId = null;
        }

        return previousPath;
    }

    internal void NotifyInstalled(string? previousPath, string fullPath)
    {
        if (previousPath is not null && !PathComparer.Equals(previousPath, fullPath))
        {
            try
            {
                EditorDiagnostics.Report(EditorDiagnosticLevel.Information, nameof(ImageSessionService),
                    () => Strings.Diagnostics_DocumentSwitched,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "switched", previousPath, fullPath));
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(ImageSessionService), "记录文档切换日志失败。", ex);
            }
        }

        RaiseChangedPostCommit();
    }

    internal void Install(SessionDocument ready, EntryOrigin origin, long revision)
    {
        var prepared = PrepareInstall(ready, origin, revision);
        string? previousPath = CommitInstall(prepared);
        NotifyInstalled(previousPath, prepared.Path);
    }

    private void RaiseChangedPostCommit()
    {
        if (Changed is not { } handlers)
            return;

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(ImageSessionService), "通知文档会话切换状态失败。", ex);
            }
        }
    }

    /// <summary>记录新编辑并分配该会话内未使用的修订号。</summary>
    public long RecordEdit(Guid sessionId)
    {
        if (Active is not { } current || current.Id != sessionId || current.FlatReadOnly)
        {
            throw new InvalidOperationException("当前文档无法记录编辑修订。");
        }

        long revision = checked(++_lastRevision);
        RestoreRevision(sessionId, revision);
        return revision;
    }

    /// <summary>撤销或重做后恢复历史中已有的修订号。</summary>
    public void RestoreRevision(Guid sessionId, long revision)
    {
        if (Active is { } current && current.Id == sessionId && revision >= 0 &&
            revision <= _lastRevision && current.Revision != revision)
        {
            lock (TransferGate) Active = current with { Revision = revision };
            Changed?.Invoke();
        }
    }

    internal void TrackEditorRevision(Guid sessionId, long revision)
    {
        if (Active is not { FlatReadOnly: false } current || current.Id != sessionId)
            return;

        _lastRevision = Math.Max(_lastRevision, revision);
        RestoreRevision(sessionId, revision);
    }

    public void MarkCommitted(Guid sessionId, long revision, string path, SessionFileStamp stamp)
    {
        if (Active is not { } current || current.Id != sessionId || current.FlatReadOnly ||
            revision != current.Revision)
        {
            return;
        }

        string fullPath = Path.GetFullPath(path);
        lock (TransferGate) Active = current with { Path = fullPath, SavedRevision = revision, OpeningStamp = stamp, IsFtifProject = true };
        Committed?.Invoke(current.Path, fullPath);
        Changed?.Invoke();
    }

    /// <summary>离开编辑后清除已通过切换闸门的文档会话。</summary>
    public void EndSession()
    {
        lock (TransferGate)
        {
            Active = null;
            PendingOpenPath = null;
            PendingOpenFileId = null;
        }
        Changed?.Invoke();
    }
}
