using System.ComponentModel;
using System.Runtime.InteropServices;
using Lv6.Remark.Hosting;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Services;

/// <summary>界面选择时点捕获的目标目录路径及其对象标识。</summary>
internal readonly record struct BrowserTargetDirectory(string Path, FileObjectId? ExpectedId);

/// <summary>一次松手或粘贴选定的物理目录。显示路径用于界面，所有文件 I/O 使用持有期间的稳定定位。</summary>
internal sealed partial class BrowserTransferDirectory : IDisposable, IAsyncDisposable
{
    internal sealed record WindowsBinding(
        Func<string, bool, SafeFileHandle> OpenDirectory,
        Func<SafeFileHandle, FileAttributes> GetAttributes,
        Func<SafeFileHandle, FileObjectId?> ReadHandleId,
        Func<SafeFileHandle, uint, string?> FinalPath,
        Func<string, uint> DriveType,
        Func<string, string>? NormalizePath = null,
        Func<SafeFileHandle, uint, (string? Path, int Error)>? FinalPathWithError = null);

    private static readonly AsyncLocal<WindowsBinding?> WindowsOverride = new();

    internal static IDisposable OverrideWindowsBindingForTest(WindowsBinding binding)
    {
        var previous = WindowsOverride.Value;
        WindowsOverride.Value = binding;
        return new BindingScope(previous);
    }

    private sealed class BindingScope(WindowsBinding? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            WindowsOverride.Value = previous;
        }
    }

    private readonly SafeFileHandle _handle;
    private readonly List<SafeFileHandle> _parents = [];
    private readonly string _address;
    private bool _changed;
    internal Func<SafeFileHandle, FileObjectId?> ReadSelectionId { get; set; } = FileObjectId.ReadHandle;
    internal string DisplayPath { get; }
    internal FileObjectId Id { get; }
    internal SafeFileHandle Handle => _handle;

    private static string NormalizeOpenPath(string path, WindowsBinding? binding) =>
        binding?.NormalizePath is { } normalize ? normalize(path) : Path.GetFullPath(path);

    internal static BrowserTransferDirectory Open(string path)
    {
        var binding = WindowsOverride.Value;
        return new(NormalizeOpenPath(path, binding), expectedId: null, requireExpected: false, binding);
    }

    internal static BrowserTransferDirectory Open(BrowserTargetDirectory target)
    {
        var binding = WindowsOverride.Value;
        return new(NormalizeOpenPath(target.Path, binding), target.ExpectedId, requireExpected: true, binding);
    }

    private BrowserTransferDirectory(string path, FileObjectId? expectedId, bool requireExpected, WindowsBinding? binding)
    {
        DisplayPath = path;
        bool useWindows = binding != null || OperatingSystem.IsWindows();
        Func<string, bool, SafeFileHandle> openDir = binding != null ? binding.OpenDirectory : OpenDirectory;
        Func<SafeFileHandle, FileAttributes> getAttributes = binding != null ? binding.GetAttributes : File.GetAttributes;
        Func<SafeFileHandle, FileObjectId?> readHandleId = binding != null ? binding.ReadHandleId : FileObjectId.ReadWindowsHandle;
        Func<SafeFileHandle, uint, (string? Path, int Error)> finalPathWithError = binding != null
            ? binding.FinalPathWithError ?? ((h, flags) => (binding.FinalPath(h, flags), 0))
            : FinalPathWithError;
        Func<string, uint> driveType = binding != null ? binding.DriveType : GetDriveTypeW;

        _handle = useWindows
            ? OpenWindowsTarget(path, requireExpected, openDir, driveType)
            : requireExpected ? OpenSelectedDirectory(path, useWindows, openDir, driveType) : openDir(path, false);
        try
        {
            if (useWindows)
            {
                FileAttributes attributes;
                try { attributes = getAttributes(_handle); }
                catch (Exception ex) when (IsWindowsNetworkError(ex)) { throw new UnsupportedTarget(); }
                catch (Exception ex) when (requireExpected && IsWindowsDirectoryUnavailable(ex))
                {
                    throw ClassifyMissingSelectedDirectory(path, ex, driveType);
                }
                if (!attributes.HasFlag(FileAttributes.Directory))
                    throw RequireDirectory(requireExpected, path, useWindows, driveType);
                // 先核验实际卷为本地卷，再做对象身份核验，避免指向网络卷的本地路径因身份不符先报目录变化。
                _address = ResolveLocalVolume(path, _handle, requireExpected, finalPathWithError, driveType);
                var id = readHandleId(_handle);
                if (requireExpected && expectedId is { } expected && id != expected)
                    throw new DirectoryChangedException();
                // 按卷内绝对路径固定祖先，不再经显示联接或映射盘寻址。
                string root = WindowsVolumeRoot(_address);
                for (string? parent = WindowsParentDirectory(_address, root);
                    parent != null; parent = WindowsParentDirectory(parent, root))
                {
                    SafeFileHandle pin;
                    try { pin = openDir(parent, true); }
                    catch (Exception ex) when (requireExpected && IsWindowsDirectoryUnavailable(ex))
                    {
                        throw new DirectoryChangedException(ex);
                    }
                    _parents.Add(pin);
                    FileAttributes pinAttributes;
                    try { pinAttributes = getAttributes(pin); }
                    catch (Exception ex) when (requireExpected && IsWindowsDirectoryUnavailable(ex))
                    {
                        throw new DirectoryChangedException(ex);
                    }
                    if (pinAttributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new UnsupportedTarget();
                }
                string? currentAddress = finalPathWithError(_handle, 1 /* VOLUME_NAME_GUID */).Path;
                if (!StringComparer.Ordinal.Equals(_address, currentAddress))
                    throw requireExpected ? new DirectoryChangedException() : new UnsupportedTarget();
                // 已确认是本地卷上的目录：读不到对象身份或选择时点没有身份，都按目录变化处理并让界面刷新。
                Id = RequireIdentity(id, expectedId, requireExpected);
                SafeFileHandle fixedPath;
                try { fixedPath = openDir(_address, false); }
                catch (Exception ex) when (IsWindowsDirectoryUnavailable(ex))
                {
                    throw new DirectoryChangedException(ex);
                }
                using (fixedPath)
                {
                    RequireIdentity(readHandleId(fixedPath), Id, requireExpected: true);
                }
            }
            else
            {
                _address = DescriptorPath(_handle);
                Id = RequireIdentity(FileObjectId.Read(_address), expectedId, requireExpected);
            }
        }
        catch { Dispose(); throw; }
    }

    private static string WindowsVolumeRoot(string volumePath)
    {
        const int rootLength = 10 + 38 + 1; // @"\\?\Volume{GUID}\"
        return volumePath[..rootLength];
    }

    private static string? WindowsParentDirectory(string path, string root)
    {
        string trimmed = path.TrimEnd('\\');
        if (trimmed.Length <= root.Length) return null;
        int sep = trimmed.LastIndexOf('\\');
        return sep >= root.Length ? trimmed[..sep] : null;
    }

    /// <summary>
    /// 已确认是本地卷上的目录后的身份核验：对象身份读不到、选择时点没有取得身份，
    /// 或与预期身份不一致，均按目录变化处理，由界面刷新列表与目录树后重新选择。
    /// 网络与不明驱动由本地卷检查先行拒绝，不进入这里。
    /// </summary>
    internal static FileObjectId RequireIdentity(FileObjectId? id, FileObjectId? expectedId, bool requireExpected)
    {
        if (id is not { } value) throw new DirectoryChangedException();
        if (requireExpected && (expectedId is not { } expected || value != expected))
            throw new DirectoryChangedException();
        return value;
    }

    internal bool StillSelected()
    {
        if (_changed) return false;
        _changed = true;
        try
        {
            using var selected = OpenDirectory(DisplayPath);
            _changed = ReadSelectionId(selected) is not { } id || id != Id;
        }
        catch (Exception ex) when (BrowserFileFailure.Handles(ex))
        {
            EditorServices.ReportWarning(nameof(BrowserTransferDirectory), $"无法复核所选目录“{DisplayPath}”。", ex);
        }
        return !_changed;
    }

    internal void MarkChanged() => _changed = true;

    internal string FilePath(string name) => Path.Combine(_address, Path.GetFileName(name));
    internal string ActualPath(string name) => Path.Combine(PhysicalDirectory(), Path.GetFileName(name));

    internal Func<SafeFileHandle, string, SafeFileHandle>? CreateTemporaryHandle { get; set; }

    // FileStream.Name 对复制回调和诊断提供创建位置。Windows 相对已持有目录句柄独占创建，Linux 使用目录 fd。
    internal FileStream CreateTemporary(string name, List<string> leftovers)
    {
        TransferNtApi.ValidateRelativeName(name);
        string path = FilePath(name);
        string actual = ActualPath(name);
        // 替身与原生调用同形：以本次持有的目录句柄为根、只给单段名。
        if (CreateTemporaryHandle is { } custom)
            return WrapTemporary(custom(_handle, name), path, actual, leftovers);
        if (!OperatingSystem.IsWindows())
            return WrapTemporary(File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                FileOptions.Asynchronous), path, actual, leftovers);
        // 相对已持有的目录句柄独占创建并保留 DELETE 权限，目录被改为重解析点时立即返回 0xC0000280。
        var handle = TransferNtApi.CreateRelativeExclusive(_handle, name, MarkChanged);
        return WrapTemporary(handle, path, actual, leftovers);
    }

    internal Func<SafeFileHandle, string, FileStream> WrapOutput { get; set; } =
        (handle, actual) => new NamedOutput(handle, actual);
    internal Action<SafeFileHandle, string> DiscardOutput { get; set; } = (handle, path) =>
    {
        if (!OperatingSystem.IsWindows())
        {
            if (FileObjectId.ReadHandle(handle) is not { } id || FileObjectId.Read(path) != id)
                throw new IOException(Localization.Strings.Transfer_TargetChanged);
            DeleteTemporary(path);
            return;
        }
        if (!SetFileInformationByHandle(handle, 4, [1], 1)) throw NativeError();
    };

    private FileStream WrapTemporary(SafeFileHandle handle, string path, string actual, List<string> leftovers)
    {
        try { return WrapOutput(handle, actual); }
        catch (Exception failure)
        {
            try { DiscardOutput(handle, path); }
            catch (Exception cleanup)
            {
                leftovers.Add(actual);
                EditorServices.ReportWarning(nameof(BrowserTransferDirectory), $"无法清理临时文件“{actual}”。", cleanup);
            }
            finally { handle.Dispose(); }
            if (BrowserFileFailure.Handles(failure)) throw;
            throw new IOException(failure.Message, failure);
        }
    }

    // Windows 侧 NtCreateFile 携带 FILE_SYNCHRONOUS_IO_NONALERT（0x60），需以同步流包装；Linux 侧保持异步句柄。
    private sealed class NamedOutput(SafeFileHandle handle, string actualPath)
        : FileStream(handle, FileAccess.Write, 81920, isAsync: !OperatingSystem.IsWindows())
    {
        public override string Name => actualPath;
    }

    internal static void DeleteTemporary(string address)
    {
        // File.Delete 在目标不存在时静默返回。只有系统确认删除了创建位置的文件才算清理成功。
        bool deleted = OperatingSystem.IsWindows() ? DeleteFileW(address) : unlink(address) == 0;
        if (!deleted) throw NativeError();
    }

    internal string PhysicalDirectory()
    {
        if (!OperatingSystem.IsWindows()) return LinuxPhysicalDirectory(_address);
        string path = FinalPath(_handle, 0 /* VOLUME_NAME_DOS */) ?? _address;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length > 5 && path[5] == ':' ? path[4..] : path;
    }

    private static string LinuxPhysicalDirectory(string address) =>
        new DirectoryInfo(address).LinkTarget ?? throw new DirectoryNotFoundException(address);

    private static string DescriptorPath(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle()}";

    /// <summary>
    /// Windows 打开目标目录：先拒绝明确的 UNC、远程映射盘、光驱或未知驱动（避免网络断开时退化为通用 I/O 失败），
    /// 打开后仍由 <see cref="RequireLocalVolume"/> 核验实际卷类型；选定目标遇到本地消失或设备未就绪时归入目录变化。
    /// </summary>
    private static SafeFileHandle OpenWindowsTarget(
        string path, bool requireExpected, Func<string, bool, SafeFileHandle> openDirectory, Func<string, uint> driveType)
    {
        if (IsExplicitNonLocalTarget(path, driveType))
            throw new UnsupportedTarget();
        try { return openDirectory(path, false); }
        catch (Exception ex) when (IsWindowsNetworkError(ex))
        {
            throw new UnsupportedTarget();
        }
        catch (Exception ex) when (requireExpected && IsWindowsDirectoryUnavailable(ex))
        {
            throw ClassifyMissingSelectedDirectory(path, ex, driveType);
        }
    }

    /// <summary>
    /// 打开界面选定的目标目录。本地路径已消失或不再是目录时按目录变化处理，让界面刷新列表和目录树；
    /// 明确属于网络、光驱或未知驱动的路径仍保留“本地目标”提示。
    /// </summary>
    private static SafeFileHandle OpenSelectedDirectory(
        string path, bool useWindows, Func<string, bool, SafeFileHandle> openDirectory, Func<string, uint> driveType)
    {
        try { return openDirectory(path, false); }
        catch (DirectoryNotFoundException ex)
        {
            throw useWindows
                ? ClassifyMissingSelectedDirectory(path, ex, driveType)
                : new DirectoryChangedException(ex);
        }
    }

    private static Exception RequireDirectory(
        bool requireExpected, string path, bool useWindows, Func<string, uint> driveType)
    {
        var missing = new DirectoryNotFoundException(path);
        if (!requireExpected) return missing;
        return useWindows
            ? ClassifyMissingSelectedDirectory(path, missing, driveType)
            : new DirectoryChangedException(missing);
    }

    /// <summary>
    /// 判断 Windows 目标路径是否明确指向非本地驱动（UNC、远程映射盘、光驱或未知驱动）。
    /// 不在此拒绝已拔出可移动盘（DRIVE_NO_ROOT_DIR = 1）或本地盘符号链接，后者由打开后实际卷检查兜底。
    /// </summary>
    private static bool IsExplicitNonLocalTarget(string path, Func<string, uint> driveType)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase))
        {
            const int prefixLength = 10; // @"\\?\Volume"
            const int guidLength = 38;   // 带花括号
            const int end = prefixLength + guidLength;
            if (path.Length <= end || path[end] != '\\' ||
                !Guid.TryParseExact(path.AsSpan(prefixLength, guidLength), "B", out _))
                return true;
            return driveType(path[..(end + 1)]) is 0 or 4 or 5;
        }
        string normalized = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            return true;
        if (normalized.Length >= 2 && normalized[1] == ':' && char.IsAsciiLetter(normalized[0]) &&
            (normalized.Length == 2 || normalized[2] is '\\' or '/'))
        {
            string root = $"{char.ToUpperInvariant(normalized[0])}:\\";
            if (driveType(root) is 0 or 4 or 5)
                return true;
        }
        return false;
    }

    private static bool TryGetWin32Error(Exception ex, out int error)
    {
        if ((ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            error = ex.HResult & 0xFFFF;
            return true;
        }
        error = 0;
        return false;
    }

    private static bool IsWindowsNetworkErrorCode(int code) =>
        code is 53 or 55 or 59 or 64 or 65 or 67 or 1200 or 1201 or 1203 or 1222 or 1231;

    private static bool IsWindowsDeviceUnavailableErrorCode(int code) =>
        code is 15 or 21 or 1167 or 1617;

    private static bool IsWindowsNetworkError(Exception ex) =>
        TryGetWin32Error(ex, out int code) && IsWindowsNetworkErrorCode(code);

    private static bool IsWindowsDirectoryUnavailable(Exception ex) =>
        ex is DirectoryNotFoundException or FileNotFoundException ||
        (TryGetWin32Error(ex, out int code) && (code is 2 or 3 or 267 || IsWindowsDeviceUnavailableErrorCode(code)));

    /// <summary>
    /// Windows 上选定目标路径不存在、不再是目录或卷设备未就绪时的分类：
    /// 明确属于网络（UNC 或远程映射盘）、光驱或未知驱动的路径保留“本地目标”提示；
    /// 本地卷上的选定目标消失（含已拔出的可移动盘）按目录变化处理。
    /// </summary>
    internal static Exception ClassifyMissingSelectedDirectory(
        string path, Exception ex, Func<string, uint> driveType) =>
        IsExplicitNonLocalTarget(path, driveType)
            ? new UnsupportedTarget()
            : new DirectoryChangedException(ex);

    private static SafeFileHandle OpenDirectory(string path, bool ancestor = false)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            // 跟随显示路径的联接，实际目录只共享读写，持有期间禁止删除／改名。
            if (!path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
            // 祖先只请求列目录权限，不要求有权在卷根或用户目录上层新建文件。
            handle = CreateFileW(path, ancestor ? 0x81u : 0x82u, FileShare.ReadWrite, 0,
                FileMode.Open, ancestor ? 0x02200000u : 0x02000000u, 0); // BACKUP_SEMANTICS，祖先另加 OPEN_REPARSE_POINT
        }
        else if (OperatingSystem.IsLinux())
        {
            const int flags = 0x200000 | 0x10000 | 0x80000; // O_PATH | O_DIRECTORY | O_CLOEXEC
            int fd = open(path, flags);
            if (fd < 0) throw NativeError();
            return new SafeFileHandle(fd, ownsHandle: true);
        }
        else throw new PlatformNotSupportedException();
        if (!handle.IsInvalid) return handle;
        var error = NativeError();
        handle.Dispose();
        throw error;
    }

    internal sealed class UnsupportedTarget : IOException;
    internal sealed class DirectoryChangedException(Exception? inner = null)
        : IOException(Localization.Strings.Transfer_DirectoryChanged, inner);

    private static string ResolveLocalVolume(
        string displayPath, SafeFileHandle handle, bool requireExpected,
        Func<SafeFileHandle, uint, (string? Path, int Error)> finalPathWithError, Func<string, uint> driveType)
    {
        var (guidPath, error) = finalPathWithError(handle, 1 /* VOLUME_NAME_GUID */);
        if (guidPath == null)
        {
            if (IsWindowsNetworkErrorCode(error))
                throw new UnsupportedTarget();
            // 仅明确的本地设备不可用错误（不含 ERROR_PATH_NOT_FOUND，网络共享也可返回该码）归入目录变化。
            if (requireExpected && IsWindowsDeviceUnavailableErrorCode(error) && !IsExplicitNonLocalTarget(displayPath, driveType))
                throw new DirectoryChangedException(FromWin32Error(error));
        }
        return RequireLocalVolume(guidPath, driveType);
    }

    internal static string RequireLocalVolume(string? path, Func<string, uint> driveType)
    {
        const string prefix = @"\\?\Volume";
        const int guidLength = 38; // 带花括号
        int end = prefix.Length + guidLength;
        if (path == null || path.Length <= end || path[end] != '\\' ||
            !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(path.AsSpan(prefix.Length, guidLength), "B", out _) ||
            driveType(path[..(end + 1)]) is not (2 or 3 or 6)) // 可移动、本地固定或内存盘
            throw new UnsupportedTarget();
        return path;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string root);

    private static string? FinalPath(SafeFileHandle handle, uint volumeName) =>
        FinalPathWithError(handle, volumeName).Path;

    private static (string? Path, int Error) FinalPathWithError(SafeFileHandle handle, uint volumeName)
    {
        char[] buffer = new char[256];
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, volumeName);
            if (length == 0) return (null, Marshal.GetLastPInvokeError());
            if (length < buffer.Length) return (new string(buffer, 0, (int)length), 0);
            buffer = new char[checked((int)length + 1)];
        }
    }

    internal static Exception FromWin32Error(int error)
    {
        var detail = new Win32Exception(error);
        if (error == 5) return new UnauthorizedAccessException(detail.Message, detail);
        if (error is 2 or 3) return new DirectoryNotFoundException(detail.Message, detail);
        return new IOException(detail.Message, unchecked((int)0x80070000) | error);
    }

    private static Exception NativeError()
    {
        int error = Marshal.GetLastPInvokeError();
        if (OperatingSystem.IsWindows()) return FromWin32Error(error);
        var detail = new Win32Exception(error);
        if (error == 13) return new UnauthorizedAccessException(detail.Message, detail);
        if (error is 2 or 20) return new DirectoryNotFoundException(detail.Message, detail);
        return new IOException(detail.Message, error);
    }

    public ValueTask DisposeAsync() => new(Task.Run(Dispose));

    public void Dispose()
    {
        foreach (var parent in _parents) parent.Dispose();
        _handle.Dispose();
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int unlink(string path);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteFileW(string path);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, [In] byte[] info, uint size);
}
