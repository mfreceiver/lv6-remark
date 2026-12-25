using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Lv6.Remark.Localization;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Services;

/// <summary>缓存扩展名不符提示相关的复合格式模板，避免重复解析并固定使用当前区域性。</summary>
internal static class ImportMessageFormats
{
    internal static readonly CompositeFormat ExtensionMismatch = CompositeFormat.Parse(Strings.Import_ExtensionMismatch);
    internal static readonly CompositeFormat UnsupportedDetectedFormat = CompositeFormat.Parse(Strings.Import_UnsupportedDetectedFormat);
    internal static readonly CompositeFormat RenamePrompt = CompositeFormat.Parse(Strings.Import_RenamePrompt);
    internal static readonly CompositeFormat RenamePromptConflicted = CompositeFormat.Parse(Strings.Import_RenamePromptConflicted);
    internal static readonly CompositeFormat RenameAndOpen = CompositeFormat.Parse(Strings.Import_RenameAndOpen);
    internal static readonly CompositeFormat RenameAndUse = CompositeFormat.Parse(Strings.Import_RenameAndUse);
    internal static readonly CompositeFormat RenamedAndOpened = CompositeFormat.Parse(Strings.Import_RenamedAndOpened);
    internal static readonly CompositeFormat RenameNoFreeName = CompositeFormat.Parse(Strings.Import_RenameNoFreeName);
    internal static readonly CompositeFormat RenameTargetExists = CompositeFormat.Parse(Strings.Import_RenameTargetExists);
    internal static readonly CompositeFormat RenameSourceChanged = CompositeFormat.Parse(Strings.Import_RenameSourceChanged);
    internal static readonly CompositeFormat RenameInUse = CompositeFormat.Parse(Strings.Import_RenameInUse);
    internal static readonly CompositeFormat RenameFailed = CompositeFormat.Parse(Strings.Import_RenameFailed);
    internal static readonly CompositeFormat ThumbnailExtensionMismatchTip = CompositeFormat.Parse(Strings.Browser_ThumbnailExtensionMismatchTip);
    internal static readonly CompositeFormat PreviewExtensionMismatch = CompositeFormat.Parse(Strings.Browser_PreviewExtensionMismatch);
    internal static readonly CompositeFormat PreviewFailed = CompositeFormat.Parse(Strings.Browser_PreviewFailed);
    internal static readonly CompositeFormat ReadFailedStatus = CompositeFormat.Parse(Strings.Browser_ReadFailedStatus);
    internal static readonly CompositeFormat ThumbnailProgress = CompositeFormat.Parse(Strings.Browser_ThumbnailProgress);

    internal static string Format(CompositeFormat format, object? arg0) =>
        string.Format(CultureInfo.CurrentCulture, format, arg0);

    internal static string Format(CompositeFormat format, object? arg0, object? arg1) =>
        string.Format(CultureInfo.CurrentCulture, format, arg0, arg1);

    internal static string Format(CompositeFormat format, object? arg0, object? arg1, object? arg2, object? arg3) =>
        string.Format(CultureInfo.CurrentCulture, format, arg0, arg1, arg2, arg3);
}

/// <summary>扩展名更名确认的处理状态（D165）。</summary>
public enum ExtensionRenameStatus { Cancelled, Renamed, Failed }

/// <summary>扩展名更名确认的结果：取消、已更名（给出新路径）或失败（给出可显示的原因）。</summary>
public readonly record struct ExtensionRenameOutcome(ExtensionRenameStatus Status, string? NewPath = null, string? Message = null)
{
    public static ExtensionRenameOutcome Cancelled() => new(ExtensionRenameStatus.Cancelled);

    public static ExtensionRenameOutcome Renamed(string newPath) => new(ExtensionRenameStatus.Renamed, newPath);

    public static ExtensionRenameOutcome Failed(string message) => new(ExtensionRenameStatus.Failed, null, message);
}

/// <summary>文件头识别出的实际图像格式与扩展名不符；用户确认后可按实际格式更名再打开。</summary>
public sealed class ExtensionMismatchException : NotSupportedException
{
    internal ExtensionMismatchException(string sourcePath, string claimedExtension, string detectedFormat,
        string suggestedExtension, FileStamp sourceStamp, FileObjectId? sourceFileId,
        FileObjectId? sourceDirectoryId = null)
        : base(BuildMessage(sourcePath, claimedExtension, detectedFormat, suggestedExtension))
    {
        SourcePath = sourcePath;
        ClaimedExtension = claimedExtension;
        DetectedFormat = detectedFormat;
        SuggestedExtension = suggestedExtension;
        SourceStamp = sourceStamp;
        SourceFileId = sourceFileId;
        SourceDirectoryId = sourceDirectoryId;
    }

    /// <summary>识别时的完整源路径。</summary>
    public string SourcePath { get; }

    /// <summary>文件名声称的扩展名（小写，无扩展名时为空字符串）。</summary>
    public string ClaimedExtension { get; }

    /// <summary>文件头识别出的格式：PNG、JPG、BMP 或 TIF。</summary>
    public string DetectedFormat { get; }

    /// <summary>与实际格式匹配的扩展名（含点，小写）。</summary>
    public string SuggestedExtension { get; }

    /// <summary>识别时的文件长度与最后写入时间，更名前据此复核文件未变。</summary>
    public FileStamp SourceStamp { get; }

    internal FileObjectId? SourceFileId { get; }

    internal FileObjectId? SourceDirectoryId { get; }

    /// <summary>文件名声称是本工具的工程文件，但没有工程签名。</summary>
    public bool ClaimedFtif => string.Equals(ClaimedExtension, ".ftif", StringComparison.OrdinalIgnoreCase);

    /// <summary>不考虑同名冲突时建议的新文件名。</summary>
    public string SuggestedNewName => Path.ChangeExtension(Path.GetFileName(SourcePath), SuggestedExtension)!;

    private static string BuildMessage(string sourcePath, string claimedExtension, string detectedFormat,
        string suggestedExtension)
    {
        string claimed = claimedExtension.Length > 0 ? claimedExtension : Strings.Import_NoExtension;
        return ImportMessageFormats.Format(ImportMessageFormats.ExtensionMismatch,
            Path.GetFileName(sourcePath), detectedFormat, claimed,
            Path.ChangeExtension(Path.GetFileName(sourcePath), suggestedExtension));
    }
}

/// <summary>更名操作的底层结果，供界面层转成用户可读的提示。</summary>
internal abstract record ExtensionRenameResult
{
    public sealed record Succeeded(string NewPath) : ExtensionRenameResult;

    public sealed record TargetExists(string TargetPath) : ExtensionRenameResult;

    public sealed record SourceChanged : ExtensionRenameResult;

    public sealed record InUse(string Path) : ExtensionRenameResult;

    public sealed record Failed(string Message) : ExtensionRenameResult;
}

/// <summary>按识别出的格式在同一目录内更名：建议目标路径、Windows 句柄级相对核验并无覆盖提交。</summary>
internal static partial class ImageExtensionRenameHelper
{
    private const int MaxConflictSuffix = 9999;
    private const uint WindowsDeleteAccess = 0x00010000u; // DELETE
    private const uint WindowsFileReadAttributes = 0x00000080u;
    private const uint WindowsSynchronize = 0x00100000u;
    private const uint WindowsFileAttributeReparsePoint = 0x00000400u;
    private const uint WindowsFileOpenReparsePoint = 0x00200000u;
    private const uint WindowsFileNonDirectoryFile = 0x00000040u;
    private const uint WindowsFileSynchronousIoNonAlert = 0x00000020u;

    private const int WinErrorFileNotFound = 2;
    private const int WinErrorPathNotFound = 3;
    private const int WinErrorSharingViolation = 32;
    private const int WinErrorLockViolation = 33;
    private const int WinErrorFileExists = 80;
    private const int WinErrorBusy = 170;
    private const int WinErrorAlreadyExists = 183;

    /// <summary>同目录换扩展名；同名已存在时递增“名称 (2).ext”，直到 9999 仍无空位返回 null。</summary>
    internal static string? SuggestTargetPath(string sourcePath, string suggestedExtension, out bool conflicted)
    {
        string directory = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string candidate = Path.Combine(directory, stem + suggestedExtension);
        conflicted = IsTaken(candidate, sourcePath);
        if (!conflicted)
            return candidate;

        for (int suffix = 2; suffix <= MaxConflictSuffix; suffix++)
        {
            candidate = Path.Combine(directory, $"{stem} ({suffix}){suggestedExtension}");
            if (!IsTaken(candidate, sourcePath))
                return candidate;
        }

        return null;
    }

    /// <summary>核对当前文件版本是否与识别时一致（要求长度、写入时间和对象标识完整且匹配）。</summary>
    internal static bool MatchesExpectedVersion(FileStamp current, FileObjectId? currentId,
        FileStamp expected, FileObjectId? expectedId) =>
        expected.LastWriteTimeUtc != default
        && expectedId is { } id
        && current == expected
        && currentId is { } actualId
        && actualId == id;

    /// <summary>统一判定候选路径或对象标识是否与受保护的活动/待打开/来源/替换目标冲突。</summary>
    internal static bool IsProtectedTarget(
        string candidatePath,
        FileObjectId? candidateId,
        IEnumerable<string?> protectedPaths,
        IEnumerable<FileObjectId> protectedIds)
    {
        string fullCandidate = Path.GetFullPath(candidatePath);
        foreach (string? raw in protectedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            try
            {
                if (SaveFileTransaction.PathComparer.Equals(Path.GetFullPath(raw), fullCandidate))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (candidateId is { } id)
        {
            foreach (var protectedId in protectedIds)
            {
                if (protectedId == id)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 在支持句柄绑定更名的平台（Windows）上相对父目录句柄打开源、校验非重解析点与身份后无覆盖提交；
    /// 非 Windows 平台无法将更名提交绑定到已核验的文件对象，明确拒绝更名以避免 TOCTOU 误移文件。
    /// </summary>
    internal static ExtensionRenameResult TryRename(ExtensionMismatchException mismatch, string targetPath,
        Func<string, FileObjectId?, bool>? isPathProtected = null)
    {
        string source = Path.GetFullPath(mismatch.SourcePath);
        string target;
        try
        {
            target = Path.GetFullPath(targetPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ExtensionRenameResult.Failed(Strings.Import_RenameInvalidTarget);
        }

        if (!SaveFileTransaction.PathComparer.Equals(Path.GetDirectoryName(source), Path.GetDirectoryName(target))
            || !string.Equals(Path.GetExtension(target), mismatch.SuggestedExtension, StringComparison.OrdinalIgnoreCase))
            return new ExtensionRenameResult.Failed(Strings.Import_RenameInvalidTarget);

        // 身份缺失（非文件流或平台无法读取对象 ID/时间戳/父目录 ID）时拒绝更名，避免弱校验误移文件。
        if (mismatch.SourceStamp.LastWriteTimeUtc == default || mismatch.SourceFileId is null
            || mismatch.SourceDirectoryId is null)
            return new ExtensionRenameResult.Failed(Strings.Import_RenameIdentityUnknown);

        if (isPathProtected?.Invoke(source, mismatch.SourceFileId) == true)
            return new ExtensionRenameResult.InUse(source);

        if (!OperatingSystem.IsWindows())
            return new ExtensionRenameResult.Failed(Strings.Import_RenameUnsupportedPlatform);

        try
        {
            return RenameWindowsByRelativeHandle(mismatch, source, target, isPathProtected);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ExtensionRenameResult.SourceChanged();
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ExtensionRenameResult.Failed(ImportMessageFormats.Format(ImportMessageFormats.RenameFailed, ex.Message));
        }
        catch (IOException ex)
        {
            return MapIoFailure(ex, source, target);
        }
    }

    private static unsafe ExtensionRenameResult RenameWindowsByRelativeHandle(
        ExtensionMismatchException mismatch,
        string source,
        string target,
        Func<string, FileObjectId?, bool>? isPathProtected)
    {
        string? directory = Path.GetDirectoryName(source);
        string sourceName = Path.GetFileName(source);
        string targetName = Path.GetFileName(target);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(sourceName) || string.IsNullOrEmpty(targetName))
            return new ExtensionRenameResult.Failed(Strings.Import_RenameInvalidTarget);

        try
        {
            using var pinnedDirectory = BrowserTransferDirectory.Open(
                new BrowserTargetDirectory(directory, mismatch.SourceDirectoryId));
            using SafeFileHandle? sourceHandle = OpenRelativeSource(pinnedDirectory.Handle, sourceName, out int openStatus);
            if (sourceHandle is null)
                return MapNtStatus(openStatus, source, target);

            if (!GetFileInformationByHandleEx(sourceHandle, 0 /* FileBasicInfo */, out var basic,
                    (uint)Marshal.SizeOf<FileBasicInfo>()))
                return MapWin32Error(Marshal.GetLastWin32Error(), source, target);

            if ((basic.FileAttributes & WindowsFileAttributeReparsePoint) != 0)
                return new ExtensionRenameResult.Failed(Strings.Import_RenameLinkRefused);

            var currentStamp = new FileStamp(RandomAccess.GetLength(sourceHandle), File.GetLastWriteTimeUtc(sourceHandle));
            FileObjectId? currentId = FileObjectId.ReadHandle(sourceHandle);
            if (!MatchesExpectedVersion(currentStamp, currentId, mismatch.SourceStamp, mismatch.SourceFileId))
                return new ExtensionRenameResult.SourceChanged();

            if (isPathProtected?.Invoke(source, currentId) == true)
                return new ExtensionRenameResult.InUse(source);

            if (!pinnedDirectory.StillSelected())
                return new ExtensionRenameResult.Failed(Strings.Import_RenameDirectoryChanged);

            string pinnedTarget = pinnedDirectory.FilePath(targetName);
            if (File.Exists(pinnedTarget) || Directory.Exists(pinnedTarget))
                return new ExtensionRenameResult.TargetExists(target);

            TransferNtApi.RenameRelativeNoReplace(sourceHandle, pinnedDirectory.Handle, targetName, pinnedDirectory.MarkChanged);
            string resolvedTarget = pinnedDirectory.StillSelected() ? target : pinnedDirectory.ActualPath(targetName);
            return new ExtensionRenameResult.Succeeded(resolvedTarget);
        }
        catch (BrowserTransferDirectory.DirectoryChangedException)
        {
            return new ExtensionRenameResult.Failed(Strings.Import_RenameDirectoryChanged);
        }
        catch (BrowserTransferDirectory.UnsupportedTarget)
        {
            return new ExtensionRenameResult.Failed(Strings.Transfer_LocalTargetRequired);
        }
    }

    private static unsafe SafeFileHandle? OpenRelativeSource(SafeFileHandle directory, string name, out int status)
    {
        TransferNtApi.ValidateRelativeName(name);
        bool dirRef = false;
        directory.DangerousAddRef(ref dirRef);
        try
        {
            fixed (char* namePtr = name)
            {
                var objectName = new TransferNtApi.UnicodeString
                {
                    Length = checked((ushort)(name.Length * sizeof(char))),
                    MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                    Buffer = (nint)namePtr
                };
                TransferNtApi.ObjectAttributes attributes =
                    TransferNtApi.BuildObjectAttributes(directory.DangerousGetHandle(), ref objectName);
                status = NtOpenFile(
                    out nint rawHandle,
                    WindowsDeleteAccess | WindowsFileReadAttributes | WindowsSynchronize,
                    ref attributes,
                    out _,
                    (uint)(FileShare.Read | FileShare.Delete),
                    WindowsFileOpenReparsePoint | WindowsFileNonDirectoryFile | WindowsFileSynchronousIoNonAlert);
                if (status != TransferNtApi.StatusSuccess)
                {
                    if (rawHandle is not (0 or -1))
                        CloseHandle(rawHandle);
                    return null;
                }

                if (rawHandle is 0 or -1)
                {
                    status = TransferNtApi.StatusObjectNameNotFound;
                    return null;
                }

                return new SafeFileHandle(rawHandle, ownsHandle: true);
            }
        }
        finally
        {
            if (dirRef)
                directory.DangerousRelease();
        }
    }

    private static ExtensionRenameResult MapNtStatus(int status, string source, string target) => status switch
    {
        TransferNtApi.StatusObjectNameNotFound or TransferNtApi.StatusObjectPathNotFound
            or TransferNtApi.StatusFileDeleted or TransferNtApi.StatusDeletePending =>
            new ExtensionRenameResult.SourceChanged(),
        TransferNtApi.StatusObjectNameCollision => new ExtensionRenameResult.TargetExists(target),
        TransferNtApi.StatusSharingViolation or TransferNtApi.StatusLockConflict
            or TransferNtApi.StatusFileLockConflict => new ExtensionRenameResult.InUse(source),
        TransferNtApi.StatusReparsePointEncountered =>
            new ExtensionRenameResult.Failed(Strings.Import_RenameDirectoryChanged),
        _ => new ExtensionRenameResult.Failed(ImportMessageFormats.Format(
            ImportMessageFormats.RenameFailed, $"0x{status:X8}"))
    };

    private static ExtensionRenameResult MapIoFailure(IOException ex, string source, string target)
    {
        bool isWinHResult = (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000);
        if (isWinHResult)
            return MapWin32Error(ex.HResult & 0xFFFF, source, target);
        return new ExtensionRenameResult.Failed(ImportMessageFormats.Format(ImportMessageFormats.RenameFailed, ex.Message));
    }

    private static ExtensionRenameResult MapWin32Error(int error, string source, string target) => error switch
    {
        WinErrorFileNotFound or WinErrorPathNotFound => new ExtensionRenameResult.SourceChanged(),
        WinErrorFileExists or WinErrorAlreadyExists => new ExtensionRenameResult.TargetExists(target),
        WinErrorSharingViolation or WinErrorLockViolation or WinErrorBusy => new ExtensionRenameResult.InUse(source),
        _ => new ExtensionRenameResult.Failed(ImportMessageFormats.Format(
            ImportMessageFormats.RenameFailed, new Win32Exception(error).Message))
    };

    private static bool IsTaken(string candidate, string sourcePath) =>
        File.Exists(candidate) || Directory.Exists(candidate)
        || SaveFileTransaction.PathComparer.Equals(candidate, sourcePath);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out FileBasicInfo info, uint size);

    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenFile(
        out nint fileHandle,
        uint desiredAccess,
        ref TransferNtApi.ObjectAttributes objectAttributes,
        out TransferNtApi.IoStatusBlock ioStatusBlock,
        uint shareAccess,
        uint openOptions);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
