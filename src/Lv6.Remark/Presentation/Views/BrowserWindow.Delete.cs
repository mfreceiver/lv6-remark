using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Views;

/// <summary>浏览窗口的删除流程：右键菜单“删除”与 Delete 键共用。</summary>
public partial class BrowserWindow
{
    private sealed record PendingDeleteSelection(
        string DeletedPath,
        int Index,
        string Directory,
        long Generation,
        IReadOnlyList<BrowserFileEntry> OriginalFiles);

    private bool _deleting;
    private PendingDeleteSelection? _pendingDeleteSelection;

    /// <summary>把文件移入系统回收站的实现；测试替换为内存实现。</summary>
    internal IFileRecycler Recycler { get; set; } = new SystemFileRecycler();

    /// <summary>
    /// 彻底删除前询问是否继续，返回 true 表示确认。
    /// 为空时弹出应用内确认对话框；测试替换为直接返回的回调。参数是要删除的路径与是否由 Shift+Delete 触发。
    /// </summary>
    internal Func<string, bool, Task<bool>>? PermanentDeleteConfirmation { get; set; }

    /// <summary>
    /// 删除一个文件，行为与系统的删除一致：优先移入回收站，没有回收站时经确认后彻底删除；
    /// <paramref name="permanently"/> 为 true（Shift+Delete）时跳过回收站，确认后彻底删除。
    /// 只接受当前已显示在列表里的文件；正在编辑器中打开或正要打开的文件不允许删除。
    /// </summary>
    internal event Action<string>? DeleteDispatchedForTest;

    internal async Task DeleteEntryAsync(string path, bool permanently = false)
    {
        if (_deleting || !IsListedFile(path))
        {
            return;
        }

        DeleteDispatchedForTest?.Invoke(path);

        if (!EditorAllowsDelete(path)) return;

        var published = _model.Published;
        var files = published.Files;
        int index = -1;
        for (int i = 0; i < files.Count; i++)
        {
            if (ImageSessionService.PathComparer.Equals(files[i].Path, path))
            {
                index = i;
                break;
            }
        }

        if (!File.Exists(path))
        {
            // 文件已经不在了：只刷新列表，不提示。走普通读取，遇到在途的换目录读取时让位。
            if (index >= 0)
                await ReloadFolderAsync(_session.Folder.Directory, _windowLifetime.Token);
            return;
        }

        // 记下发起删除时的目录代数：确认框可能开着很久，期间列表刷新、切走再切回，
        // 都不能让这次确认落到新一代列表上。文件身份在拿到句柄后再取，见 DeletePermanentlyAsync。
        long generation = published.Generation;

        _deleting = true;
        using var interactionGuard = BeginInteractionGuard();
        try
        {
            if (permanently)
            {
                await DeletePermanentlyAsync(path, index, generation, permanently, files);
                return;
            }

            var result = Recycler.SendToRecycleBin(path);
            switch (result.Outcome)
            {
                case FileDeleteOutcome.Recycled:
                    await FinishDeleteAsync(path, index, FileOutcomeToasts.Deleted(path, recycled: true), files);
                    break;
                case FileDeleteOutcome.PermanentlyDeleted:
                    await FinishDeleteAsync(path, index, FileOutcomeToasts.Deleted(path, recycled: false), files);
                    break;
                case FileDeleteOutcome.Cancelled:
                    Show(FileOutcomeToasts.DeleteCancelled(path));
                    break;
                case FileDeleteOutcome.Failed:
                    ShowFailure(FileOutcomeToasts.DeleteFailed(path, result.Error));
                    break;
                case FileDeleteOutcome.Unavailable:
                    await DeletePermanentlyAsync(path, index, generation, permanently, files);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or InvalidOperationException)
        {
            ShowFailure(FileOutcomeToasts.DeleteFailed(path, ex.Message));
        }
        finally
        {
            _deleting = false;
        }
    }

    /// <summary>
    /// 要删除的路径必须还在当前已发布的有效列表里。待验、加载期间已发布列表为空，
    /// 浏览暂停（例如设置面板占用了列表）时也是一样，这些时候都不能凭旧的选中项删文件。
    /// </summary>
    private bool IsListedFile(string path) =>
        _ready && !_closed && !_suspended && _model.Published.IsValid
        && _model.Published.Files.Any(file => ImageSessionService.PathComparer.Equals(file.Path, path));

    private bool EditorAllowsDelete(string path)
    {
        try
        {
            if (!IsOpenedInEditor(path)) return true;
            ReportBrowserError(Strings.Browser_DeleteInUse);
        }
        catch (Exception ex) when (BrowserFileFailure.Handles(ex))
        {
            EditorServices.ReportWarning(nameof(BrowserWindow), $"删除前无法核对文件“{path}”与编辑器文件的身份。", ex);
            ShowFailure(FileOutcomeToasts.DeleteFailed(path, BrowserFileFailure.Reason(ex)));
        }
        return false;
    }

    internal bool IsOpenedInEditor(string path) => IsOpenedInEditor(path, null);

    private bool IsOpenedInEditor(string path, Func<string, BrowserFileLocation>? locate) =>
        BrowserFileLocation.SameFile(path, _session.Active?.Path, locate) ||
        BrowserFileLocation.SameFile(path, _session.PendingOpenPath, locate);

    /// <summary>彻底删除：先让用户确认，取消时什么都不发生；成功后提示并刷新列表。</summary>
    private async Task DeletePermanentlyAsync(
        string path,
        int index,
        long generation,
        bool shortcut,
        IReadOnlyList<BrowserFileEntry> originalFiles)
    {
        // Windows：确认框打开期间就用句柄锁住这个文件（只允许读），同名文件既不能被替换也不能被改写；
        // 确认后核对句柄上的长度与修改时间，再用同一个句柄删除，避免“核对完再删”之间又被换掉。
        // 打开时带 OPEN_REPARSE_POINT，句柄指向符号链接本身；链接不做永久删除，避免误删链接目标。
        PinnedFile? pinned = PinnedFile.Open(path);
        try
        {
            if (pinned is not null)
            {
                bool? reparse = pinned.IsReparsePoint;
                if (reparse is null)
                {
                    // 读不出属性就无法判断它是不是符号链接，不能冒险继续。
                    ShowFailure(FileOutcomeToasts.DeleteFailed(path, Strings.Browser_DeletePinFailed));
                    return;
                }

                if (reparse.Value)
                {
                    ShowFailure(FileOutcomeToasts.DeleteFailed(path, Strings.Browser_DeleteLinkedFile));
                    return;
                }
            }

            // Windows 上拿不到句柄就不能保证“核对的就是删掉的那个”，宁可不删也不退回按路径删除。
            if (pinned is null && OperatingSystem.IsWindows())
            {
                ShowFailure(FileOutcomeToasts.DeleteFailed(path, Strings.Browser_DeletePinFailed));
                return;
            }

            // 文件身份从句柄上取（长度与修改时间），而不是打开句柄之前的那一刻：
            // 句柄一旦拿到，同名替换就不可能再通过核对；句柄之前的替换属于用户点删除时看到的文件。
            DeleteIdentity identity = pinned is { } pinnedHandle
                ? pinnedHandle.Capture(generation)
                : DeleteIdentity.Capture(path, generation);

            bool confirmed;
            if (PermanentDeleteConfirmation is { } confirm)
                confirmed = await confirm(path, shortcut);
            else if (_windowLifetime.IsCancellationRequested)
                confirmed = false;
            else
                confirmed = await SaveChoiceDialog<bool>.ShowAsync(this, Strings.Browser_DeleteConfirmTitle,
                    string.Format(shortcut ? Strings.Browser_DeleteConfirmShortcutMessage : Strings.Browser_DeleteConfirmMessage,
                        Path.GetFileName(path)),
                    [(Strings.Browser_DeleteConfirmAction, true), (Strings.Confirm_Cancel, false)],
                    false, _windowLifetime.Token, DialogTone.Danger, destructive: true);
            // 用户在确认框里取消：与资源管理器一致，什么都不发生，也不再提示。
            if (!confirmed)
                return;

            // 确认框打开期间状态可能变了：窗口关闭、目录切换或刷新、文件开始被编辑器打开，
            // 以及同名文件被替换，都不再删除。
            if (_closed || _suspended || _model.Published.Generation != generation || !IsListedFile(path))
            {
                return;
            }

            if (!EditorAllowsDelete(path)) return;

            try
            {
                if (pinned is { } handle)
                {
                    if (!handle.Matches(identity))
                    {
                        return;
                    }

                    handle.Delete();
                }
                else
                {
                    if (!identity.Matches(path))
                    {
                        return;
                    }

                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                           or ArgumentException)
            {
                ShowFailure(FileOutcomeToasts.DeleteFailed(path, ex.Message));
                return;
            }
        }
        finally
        {
            pinned?.Dispose();
        }

        await FinishDeleteAsync(path, index, FileOutcomeToasts.Deleted(path, recycled: false), originalFiles);
    }

    /// <summary>
    /// 删除成功后：清理缓存、重新枚举目录，并让选中项落到原来的位置上。
    /// 只在用户仍停留在原目录、且没有另行选中别的文件时才顺延选择。
    /// 刷新走普通读取：遇到在途的换目录读取时让位，收尾时补读；这时选中项直接按现有列表顺延，
    /// 补读提交时仍存在的选中路径会保留，目录已被更新的导航换掉时则随之作废。
    /// </summary>
    private async Task FinishDeleteAsync(
        string path,
        int index,
        ToastContent toast,
        IReadOnlyList<BrowserFileEntry> originalFiles)
    {
        _thumbnails.Invalidate(path);
        _previews.Invalidate(path);
        Show(toast);

        string directory = _session.Folder.Directory;
        IReadOnlyList<BrowserFileEntry> fullOriginalFiles = _session.Folder.Files;
        if (directory.Length == 0 || await RefreshFolderAfterDeleteAsync() == OrdinaryRefreshOutcome.Failed)
        {
            return;
        }

        if (_pendingFilter is not null)
        {
            _pendingDeleteSelection = new PendingDeleteSelection(
                path,
                index,
                directory,
                _model.Published.Generation,
                fullOriginalFiles);
            return;
        }

        _pendingDeleteSelection = null;
        SelectFollowingDeleted(path, index, directory);
    }

    private void FlushPendingDeleteSelection()
    {
        if (_closed || _suspended || _draining || IsExternalRefreshDeferred)
            return;

        if (_pendingDeleteSelection is not { } pending)
            return;

        _pendingDeleteSelection = null;
        if (!ImageSessionService.PathComparer.Equals(pending.Directory, _session.Folder.Directory))
            return;

        var published = _model.Published;
        if (!published.IsValid || published.Generation != pending.Generation)
            return;

        int targetIndex = ComputeFilteredFollowIndex(pending.OriginalFiles, pending.DeletedPath, pending.Index, _appliedFilter);
        SelectFollowingDeleted(pending.DeletedPath, targetIndex, pending.Directory);
    }

    private static int ComputeFilteredFollowIndex(
        IReadOnlyList<BrowserFileEntry> originalFiles,
        string deletedPath,
        int fallbackDeletedIndex,
        BrowserFilter finalFilter)
    {
        int deletedIndex = -1;
        for (int i = 0; i < originalFiles.Count; i++)
        {
            if (ImageSessionService.PathComparer.Equals(originalFiles[i].Path, deletedPath))
            {
                deletedIndex = i;
                break;
            }
        }

        if (deletedIndex < 0)
            deletedIndex = fallbackDeletedIndex;

        if (deletedIndex < 0)
            return deletedIndex;

        int limit = Math.Min(deletedIndex, originalFiles.Count);
        int visibleBefore = 0;
        for (int i = 0; i < limit; i++)
        {
            if (finalFilter.Matches(originalFiles[i]))
                visibleBefore++;
        }

        return visibleBefore;
    }

    /// <summary>用户仍停留在原目录、且没有另行选中别的文件时，选中项落到被删文件原来的位置上。</summary>
    private void SelectFollowingDeleted(string path, int index, string directory)
    {
        if (_closed || !ImageSessionService.PathComparer.Equals(directory, _session.Folder.Directory))
        {
            return;
        }

        string? selected = _session.Selection.Path;
        if (index >= 0 && (selected is null || ImageSessionService.PathComparer.Equals(selected, path)))
        {
            var published = _model.Published;
            var files = published.Files;
            if (published.IsValid && files.Count > 0)
                _session.SelectInBrowser(files[Math.Min(index, files.Count - 1)].Path);
        }
    }

    /// <summary>发起彻底删除时的目录代数与文件身份，用来在确认后核对文件有没有被替换。</summary>
    private readonly record struct DeleteIdentity(long Generation, long Length, DateTime LastWriteTimeUtc)
    {
        public static DeleteIdentity Capture(string path, long generation)
        {
            var info = new FileInfo(path);
            return new DeleteIdentity(generation, info.Length, info.LastWriteTimeUtc);
        }

        public bool Matches(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == Length && info.LastWriteTimeUtc == LastWriteTimeUtc;
        }
    }

    /// <summary>
    /// 删除期间用句柄锁住文件：以 DELETE + 只读共享打开，其他程序既不能改写也不能替换，
    /// 确认后核对句柄身份并用同一个句柄标记删除。非 Windows 返回 null，调用方退回按路径核对后删除；
    /// Windows 上打不开也返回 null，调用方直接报告失败、不再按路径删除。
    /// </summary>
    private sealed partial class PinnedFile
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint DELETE = 0x00010000;
        private const uint FILE_SHARE_READ = 0x1;
        private const uint OPEN_EXISTING = 0x3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        private const int FileDispositionInfo = 4;

        private readonly SafeFileHandle _handle;

        private PinnedFile(SafeFileHandle handle) => _handle = handle;

        public static PinnedFile? Open(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            SafeFileHandle handle = CreateFileW(path, GENERIC_READ | DELETE, FILE_SHARE_READ, 0, OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, 0);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                return null;
            }

            return new PinnedFile(handle);
        }

        /// <summary>句柄指向的是否是符号链接／目录联接等重解析点；属性读不出来时返回 null。</summary>
        public bool? IsReparsePoint
        {
            get
            {
                if (!GetFileInformationByHandle(_handle, out BY_HANDLE_FILE_INFORMATION info))
                {
                    return null;
                }

                return (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
            }
        }

        /// <summary>从锁住的句柄读取文件身份，锁定之后同名替换无法再造出相同身份。</summary>
        public DeleteIdentity Capture(long generation)
        {
            if (!GetFileInformationByHandle(_handle, out BY_HANDLE_FILE_INFORMATION info))
            {
                throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            long written = ((long)info.LastWriteTime.High << 32) | (uint)info.LastWriteTime.Low;
            return new DeleteIdentity(generation, length, DateTime.FromFileTimeUtc(written));
        }

        /// <summary>句柄上的文件是否仍是发起删除时那一个（长度与修改时间都一致）。</summary>
        public bool Matches(DeleteIdentity identity)
        {
            if (!GetFileInformationByHandle(_handle, out BY_HANDLE_FILE_INFORMATION info))
            {
                return false;
            }

            long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            long written = ((long)info.LastWriteTime.High << 32) | (uint)info.LastWriteTime.Low;
            return length == identity.Length && DateTime.FromFileTimeUtc(written) == identity.LastWriteTimeUtc;
        }

        /// <summary>用这个句柄标记删除；关闭句柄后系统完成实际删除。</summary>
        public void Delete()
        {
            var info = new FILE_DISPOSITION_INFO { DeleteFile = 1 };
            if (!SetFileInformationByHandle(_handle, FileDispositionInfo, ref info,
                    (uint)Marshal.SizeOf<FILE_DISPOSITION_INFO>()))
            {
                throw FileError(Marshal.GetLastWin32Error());
            }
        }

        private static IOException FileError(int error) =>
            new(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);

        public void Dispose() => _handle.Dispose();

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint Low;
            public uint High;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FILE_DISPOSITION_INFO
        {
            /// <summary>BOOLEAN，占 1 字节；0 表示保留，非 0 表示删除。</summary>
            public byte DeleteFile;
        }

        [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformationByHandle(SafeFileHandle file,
            out BY_HANDLE_FILE_INFORMATION information);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
            ref FILE_DISPOSITION_INFO information, uint bufferSize);
    }

    // 删除结果与保存结果一样排队：另一条结果还在显示时不截断它。
    // 删除结果（已移到回收站、已永久删除、已取消）排队显示，不截断别的结果；失败原因立即显示。
    private void Show(ToastContent toast) => Toast.ShowResult(toast);

    private void ShowFailure(ToastContent toast) => Toast.ShowUrgent(toast with { FromBrowser = true });

    /// <summary>在资源管理器中选中文件；非 Windows 系统不做任何事。</summary>
    internal static Task RevealInExplorerAsync(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
            return Task.CompletedTask;

        using Process? explorer = Process.Start(new ProcessStartInfo("explorer.exe")
        {
            Arguments = $"/select,\"{path}\"",
            UseShellExecute = true
        });
        return Task.CompletedTask;
    }
}
