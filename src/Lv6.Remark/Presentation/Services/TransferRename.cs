using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Services;

/// <summary>Windows 以独占暂存句柄相对目标目录句柄无覆盖发布，Linux 以 RENAME_NOREPLACE 原子拒绝重名。</summary>
internal sealed partial class TransferRename : IDisposable
{
    private readonly BrowserTransferDirectory _directory;
    private readonly SafeFileHandle? _handle;
    private string _path;
    private readonly FileStream? _temporary;

    internal TransferRename(BrowserTransferDirectory directory, string path, FileStream temporary)
    {
        _directory = directory;
        _path = path;
        _temporary = temporary;
        if (OperatingSystem.IsWindows()) _handle = temporary.SafeFileHandle;
    }

    private void CheckTemporary()
    {
        if (_temporary != null && _handle == null &&
            (FileObjectId.ReadHandle(_temporary.SafeFileHandle) is not { } id || FileObjectId.Read(_path) != id))
            throw new IOException(Localization.Strings.Transfer_TargetChanged);
    }

    internal void MoveTo(string destination, string targetName, Action<string>? beforeRename = null)
    {
        CheckTemporary();
        if (_handle == null)
        {
            const int cwd = -100; // AT_FDCWD
            const uint noReplace = 1;
            try
            {
                beforeRename?.Invoke(destination);
                if (renameat2(cwd, _path, cwd, destination, noReplace) != 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    throw new IOException(new Win32Exception(error).Message, error);
                }
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new NotSupportedException(Localization.Strings.Transfer_IoFailed, ex);
            }
        }
        else
        {
            beforeRename?.Invoke(destination);
            TransferNtApi.RenameRelativeNoReplace(_handle, _directory.Handle, targetName, _directory.MarkChanged);
        }
        _path = destination;
    }

    internal void Delete(Action<string>? cleanup = null)
    {
        CheckTemporary();
        if (_handle == null) (cleanup ?? File.Delete)(_path);
        else if (!SetFileInformationByHandle(_handle, 4, [1], 1)) throw Error();
    }

    private static IOException Error()
    {
        int error = Marshal.GetLastPInvokeError();
        return new(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
    }

    public void Dispose()
    {
        if (_temporary == null) _handle?.Dispose();
    }

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int renameat2(int fromDirectory, string from, int toDirectory, string to, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, [In] byte[] info, uint size);
}
