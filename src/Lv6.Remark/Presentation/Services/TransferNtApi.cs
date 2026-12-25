using System.Runtime.InteropServices;
using System.Text;
using Lv6.Remark.Localization;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Services;

/// <summary>Windows 相对已持有目录句柄的底层文件创建与无覆盖发布封装。</summary>
internal static partial class TransferNtApi
{
    internal const int StatusSuccess = 0;
    internal const int StatusObjectNameInvalid = unchecked((int)0xC0000033);
    internal const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    internal const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    internal const int StatusObjectPathNotFound = unchecked((int)0xC000003A);
    internal const int StatusAccessDenied = unchecked((int)0xC0000022);
    internal const int StatusSharingViolation = unchecked((int)0xC0000043);
    internal const int StatusLockConflict = unchecked((int)0xC0000054);
    internal const int StatusFileLockConflict = unchecked((int)0xC0000055);
    internal const int StatusDeletePending = unchecked((int)0xC0000056);
    internal const int StatusDiskFull = unchecked((int)0xC000007F);
    internal const int StatusNameTooLong = unchecked((int)0xC0000106);
    internal const int StatusFileDeleted = unchecked((int)0xC0000123);
    internal const int StatusReparsePointEncountered = unchecked((int)0xC0000280);

    internal const uint RelativeCreateAccess = 0x40110080u; // GENERIC_WRITE | SYNCHRONIZE | DELETE | FILE_READ_ATTRIBUTES
    internal const uint FileAttributeNormal = 0x80u;
    internal const uint FileCreateDisposition = 2u; // FILE_CREATE
    internal const uint RelativeCreateShare = 0u; // 独占：不与他人共享
    internal const uint RelativeCreateOptions = 0x60u; // FILE_NON_DIRECTORY_FILE | FILE_SYNCHRONOUS_IO_NONALERT
    internal const uint ObjCaseInsensitive = 0x40u;
    internal const int FileRenameInformationClass = 10;

    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    internal static void ValidateRelativeName(string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new ArgumentException("相对文件名必须是单段叶文件名。", nameof(name));
    }

    /// <summary>按 Windows x64 FILE_RENAME_INFORMATION 布局构造相对目录句柄的无覆盖改名缓冲。</summary>
    internal static byte[] BuildRenameBuffer(nint rootDirectory, string targetName, bool replaceIfExists = false)
    {
        ValidateRelativeName(targetName);
        if (rootDirectory is 0 or -1)
            throw new ArgumentException("目录句柄无效。", nameof(rootDirectory));
        byte[] nameBytes = Encoding.Unicode.GetBytes(targetName);
        byte[] buffer = new byte[20 + nameBytes.Length + 2];
        buffer[0] = replaceIfExists ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(buffer.AsSpan(8), (long)rootDirectory);
        BitConverter.TryWriteBytes(buffer.AsSpan(16), nameBytes.Length);
        nameBytes.CopyTo(buffer, 20);
        return buffer;
    }

    internal static Exception MapStatus(int status, Action? onDirectoryChanged = null) => status switch
    {
        StatusReparsePointEncountered => DirectoryChanged(onDirectoryChanged),
        StatusObjectNameCollision => new IOException(Strings.Transfer_TargetChanged, unchecked((int)0x800700B7)),
        StatusAccessDenied => new UnauthorizedAccessException($"状态码 0x{status:X8}"),
        StatusSharingViolation or StatusLockConflict or StatusFileLockConflict =>
            new IOException($"状态码 0x{status:X8}", unchecked((int)0x80070020)),
        StatusDiskFull => new IOException($"状态码 0x{status:X8}", unchecked((int)0x80070070)),
        StatusNameTooLong => new PathTooLongException($"状态码 0x{status:X8}"),
        StatusObjectNameNotFound or StatusObjectPathNotFound or StatusFileDeleted or StatusDeletePending =>
            new DirectoryNotFoundException($"状态码 0x{status:X8}"),
        _ => new IOException($"状态码 0x{status:X8}", status)
    };

    private static BrowserTransferDirectory.DirectoryChangedException DirectoryChanged(Action? onDirectoryChanged)
    {
        onDirectoryChanged?.Invoke();
        return new BrowserTransferDirectory.DirectoryChangedException();
    }

    /// <summary>相对创建的调用形状：以本次持有的目录句柄为根，名称结构在调用期间保持存活。</summary>
    internal static unsafe ObjectAttributes BuildObjectAttributes(nint rootDirectory, ref UnicodeString objectName)
    {
        if (rootDirectory == 0 || rootDirectory == -1)
            throw new ArgumentException("目录句柄无效。", nameof(rootDirectory));
        // 调用期间名称结构保持存活，这里只记下它的地址。
        fixed (UnicodeString* pinnedName = &objectName)
        {
            return new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = rootDirectory,
                ObjectName = (nint)pinnedName,
                Attributes = ObjCaseInsensitive
            };
        }
    }

    internal static unsafe SafeFileHandle CreateRelativeExclusive(SafeFileHandle directory, string name,
        Action? onDirectoryChanged = null)
    {
        ValidateRelativeName(name);
        bool addedRef = false;
        directory.DangerousAddRef(ref addedRef);
        try
        {
            fixed (char* namePtr = name)
            {
                var objectName = new UnicodeString
                {
                    Length = checked((ushort)(name.Length * sizeof(char))),
                    MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                    Buffer = (nint)namePtr
                };
                ObjectAttributes attributes = BuildObjectAttributes(directory.DangerousGetHandle(), ref objectName);
                int status = NtCreateFile(out nint rawHandle, RelativeCreateAccess, ref attributes, out _,
                    allocationSize: 0, FileAttributeNormal, RelativeCreateShare, FileCreateDisposition,
                    RelativeCreateOptions, eaBuffer: 0, eaLength: 0);
                if (status != StatusSuccess)
                {
                    if (rawHandle is not (0 or -1)) CloseHandle(rawHandle);
                    throw MapStatus(status, onDirectoryChanged);
                }
                if (rawHandle is 0 or -1)
                    throw new IOException(Strings.Transfer_IoFailed);
                return new SafeFileHandle(rawHandle, ownsHandle: true);
            }
        }
        finally
        {
            if (addedRef) directory.DangerousRelease();
        }
    }

    internal static unsafe void RenameRelativeNoReplace(SafeFileHandle file, SafeFileHandle directory,
        string targetName, Action? onDirectoryChanged = null)
    {
        ValidateRelativeName(targetName);
        bool fileRef = false;
        bool dirRef = false;
        file.DangerousAddRef(ref fileRef);
        try
        {
            directory.DangerousAddRef(ref dirRef);
            try
            {
                byte[] buffer = BuildRenameBuffer(directory.DangerousGetHandle(), targetName, replaceIfExists: false);
                fixed (byte* infoPtr = buffer)
                {
                    int status = NtSetInformationFile(file.DangerousGetHandle(), out _, (nint)infoPtr,
                        (uint)buffer.Length, FileRenameInformationClass);
                    if (status != StatusSuccess) throw MapStatus(status, onDirectoryChanged);
                }
            }
            finally
            {
                if (dirRef) directory.DangerousRelease();
            }
        }
        finally
        {
            if (fileRef) file.DangerousRelease();
        }
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(
        out nint fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        nint allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        nint eaBuffer,
        uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetInformationFile(
        nint fileHandle,
        out IoStatusBlock ioStatusBlock,
        nint fileInformation,
        uint length,
        int fileInformationClass);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
