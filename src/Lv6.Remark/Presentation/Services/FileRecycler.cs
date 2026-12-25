using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

/// <summary>删除文件的结果。</summary>
internal enum FileDeleteOutcome
{
    /// <summary>已移入系统回收站。</summary>
    Recycled,

    /// <summary>已被彻底删除。</summary>
    PermanentlyDeleted,

    /// <summary>用户在系统提示或进度窗口中取消了操作。</summary>
    Cancelled,

    /// <summary>当前系统或所在卷没有回收站。</summary>
    Unavailable,

    /// <summary>系统删除失败。</summary>
    Failed
}

/// <summary>删除操作的结论；失败时附带原因。</summary>
internal sealed record FileDeleteResult(FileDeleteOutcome Outcome, string? Error = null)
{
    internal static readonly FileDeleteResult Recycled = new(FileDeleteOutcome.Recycled);

    internal static readonly FileDeleteResult PermanentlyDeleted = new(FileDeleteOutcome.PermanentlyDeleted);

    internal static readonly FileDeleteResult Cancelled = new(FileDeleteOutcome.Cancelled);

    internal static readonly FileDeleteResult Unavailable = new(FileDeleteOutcome.Unavailable);

    internal static FileDeleteResult Failed(string error) => new(FileDeleteOutcome.Failed, error);
}

/// <summary>把文件移入系统回收站。</summary>
internal interface IFileRecycler
{
    /// <summary>返回 Unavailable 表示当前系统或所在卷没有回收站，由调用方决定是否彻底删除。</summary>
    FileDeleteResult SendToRecycleBin(string path);
}

/// <summary>
/// 通过 Windows Shell 把文件移入回收站；其他系统一律返回 Unavailable。
/// 去向取自系统对这一个文件的逐项回调（回收站里出现了新对象即已回收，没有新对象即已彻底删除），
/// 不从整个卷的回收站数量推断，其他程序同时回收或清空回收站都不会影响结论。
/// </summary>
internal sealed class SystemFileRecycler : IFileRecycler
{
    private const int S_OK = 0;

    // SHFileOperation / IFileOperation 共用的标志。
    private const ushort FOF_SILENT = 0x4;
    private const ushort FOF_NOCONFIRMATION = 0x10;
    private const ushort FOF_ALLOWUNDO = 0x40;
    private const ushort FOF_NOERRORUI = 0x400;

    // 回收站不可用时让系统弹出“永久删除”确认，而不是静默销毁文件（部分覆盖 FOF_NOCONFIRMATION）。
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    // Windows 8 起：删除时进入回收站（与 FOF_ALLOWUNDO 一起保证可撤销）。
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;

    // shell 复制引擎的删除结果码（sherrors.h）。0x0027xxxx 是提示性正数结果码：
    // 0x00270005 表示用户跳过；0x00270008（COPYENGINE_S_DONT_PROCESS_CHILDREN）是 Windows 11 将文件移入回收站时
    // PostDeleteItem 实际传回的成功码（伴随 psiNewlyCreated 非空与源文件已移走）。
    private const int COPYENGINE_S_USER_IGNORED = 0x00270005;
    private const int COPYENGINE_S_DONT_PROCESS_CHILDREN = 0x00270008;
    private const int COPYENGINE_E_USER_CANCELLED = unchecked((int)0x80270000);
    private const int COPYENGINE_E_CANCELLED = unchecked((int)0x80270001);
    private const int COPYENGINE_E_REQUIRES_ELEVATION = unchecked((int)0x80270002);
    private const int COPYENGINE_E_ACCESS_DENIED_SRC = unchecked((int)0x80270021);
    private const int COPYENGINE_E_PATH_NOT_FOUND_SRC = unchecked((int)0x80270023);
    private const int COPYENGINE_E_SHARING_VIOLATION_SRC = unchecked((int)0x80270027);
    private const int COPYENGINE_E_RECYCLE_FORCE_NUKE = unchecked((int)0x80270036);
    private const int COPYENGINE_E_RECYCLE_SIZE_TOO_BIG = unchecked((int)0x80270037);
    private const int COPYENGINE_E_RECYCLE_BIN_NOT_FOUND = unchecked((int)0x8027003A);
    private const int COPYENGINE_E_ACCESSDENIED_READONLY = unchecked((int)0x8027003F);
    private const int ERROR_CANCELLED = unchecked((int)0x800704C7);
    // shellapi.h：旧式文件操作接口的“用户取消”结果码。
    private const int DE_OPCANCELLED = 0x0075;

    private const uint COINIT_APARTMENTTHREADED = 0x2;

    // 调用线程已经以其他单元模式初始化 COM（通常是 MTA）。
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    public FileDeleteResult SendToRecycleBin(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return FileDeleteResult.Unavailable;
        }

        try
        {
            // 先确认该卷有回收站：没有时交给应用内的确认对话框，避免出现两套提示。
            if (Path.GetPathRoot(path) is not { } root || !TryQueryRecycleBin(root))
            {
                return FileDeleteResult.Unavailable;
            }

            // Shell 接口要求调用线程已初始化 COM；S_OK 与 S_FALSE 都表示调用成功，都要配对 CoUninitialize。
            // 已经是其他单元模式（通常是 MTA）时改到专用 STA 线程执行，别让 IFileOperation 用完再告诉用户失败。
            int init = CoInitializeEx(0, COINIT_APARTMENTTHREADED);
            if (init == RPC_E_CHANGED_MODE)
            {
                return RunOnStaThread(path);
            }

            if (init < 0)
            {
                return FileDeleteResult.Failed(Describe(init));
            }

            try
            {
                return DeleteWithFileOperation(path);
            }
            finally
            {
                CoUninitialize();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or Win32Exception or COMException)
        {
            return FileDeleteResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// 调用线程已经是 MTA 时，COM 不能改回 STA；在专用 STA 线程里重新初始化并完成删除。
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static FileDeleteResult RunOnStaThread(string path)
    {
        FileDeleteResult? result = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            int init = CoInitializeEx(0, COINIT_APARTMENTTHREADED);
            if (init < 0)
            {
                failure = new COMException(Describe(init), init);
                return;
            }

            try
            {
                result = DeleteWithFileOperation(path);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "Lv6 回收站"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failure is not null ? FileDeleteResult.Failed(failure.Message) : result ?? FileDeleteResult.Failed(Describe(-1));
    }

    /// <summary>
    /// 用 IFileOperation 删除，能拿到逐项结果。接口本身不可创建时返回 Unavailable，
    /// 交给调用方在应用内确认后彻底删除；绝不在没有逐项结果的情况下自行销毁文件。
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static FileDeleteResult DeleteWithFileOperation(string path)
    {
        IFileOperation? operation;
        try
        {
            Type type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), throwOnError: true)
                ?? throw new InvalidOperationException("无法创建文件操作对象。");
            operation = (IFileOperation)(Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("无法创建文件操作对象。"));
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or PlatformNotSupportedException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return FileDeleteResult.Unavailable;
        }

        nint item = 0;
        var sink = new DeleteSink();
        try
        {
            int flagsHr = operation.SetOperationFlags(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI |
                FOF_WANTNUKEWARNING | FOFX_RECYCLEONDELETE);
            if (flagsHr < 0)
            {
                // 配置失败时操作行为不可预期，不能继续。
                return FileDeleteResult.Failed(Describe(flagsHr));
            }

            int itemHr = CreateShellItem(path, out item);
            if (itemHr < 0)
            {
                return FileDeleteResult.Failed(Describe(itemHr));
            }

            int queued = operation.DeleteItem(item, sink);
            if (queued < 0)
            {
                return ToResult(sink, queued, aborted: false, File.Exists(path));
            }

            int hr = operation.PerformOperations();
            // 用户在系统提示（例如“文件太大，是否永久删除”）里取消时，整体结果仍可能是成功码，
            // 所以再问一次系统是否中止了操作。启用 FOF_NOERRORUI 后，系统静默遇错也会置起这个标志，
            // 所以它只能说明“操作被中止”，不能单凭它断定是用户取消（见 ToResult）。
            int abortedHr = operation.GetAnyOperationsAborted(out int abortedFlag);
            return ToResult(sink, hr, abortedHr >= 0 ? abortedFlag != 0 : null, File.Exists(path));
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException
            or ArgumentException or NotSupportedException)
        {
            return FileDeleteResult.Failed(ex.Message);
        }
        finally
        {
            if (item != 0)
            {
                Marshal.Release(item);
            }

            Marshal.FinalReleaseComObject(operation);
        }
    }

    private static int CreateShellItem(string path, out nint item)
    {
        var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        return SHCreateItemFromParsingName(path, 0, ref iid, out item);
    }

    /// <summary>
    /// 把逐项回调与整体结果合成结论。只有逐项结果恰好为 0 才算删除成功。逐项结果是 COPYENGINE_S_USER_IGNORED
    /// （用户在系统提示里选了跳过）或取消码才算“已取消删除”；COPYENGINE_S_YES、COPYENGINE_S_PENDING 等其他成功码
    /// 既不表示文件已删除，也不表示用户取消，按失败给出诊断码。回收站不存在或要求强制删除时交给应用内确认。
    /// 没有逐项回调时，整体返回成功码也不能冒充成功：启用 FOF_NOERRORUI 后系统静默遇错同样会中止操作，
    /// 所以“操作被中止”不能证明是用户取消——源文件还在时如实报告“操作被中止、文件仍在”，其余只报告“结果未确认”。
    /// </summary>
    internal static FileDeleteResult ToResult(DeleteSink sink, int hr, bool? aborted, bool sourceStillExists)
    {
        string code = string.Format(CultureInfo.InvariantCulture, "0x{0:X8}", hr);

        if (sink.Called)
        {
            if (sink.Result == 0 || (sink.Result == COPYENGINE_S_DONT_PROCESS_CHILDREN && !sourceStillExists))
            {
                return sink.Recycled ? FileDeleteResult.Recycled : FileDeleteResult.PermanentlyDeleted;
            }

            if (sink.Result == COPYENGINE_S_USER_IGNORED || IsCancellation(sink.Result))
            {
                return FileDeleteResult.Cancelled;
            }

            if (sink.Result == COPYENGINE_E_RECYCLE_BIN_NOT_FOUND || sink.Result == COPYENGINE_E_RECYCLE_FORCE_NUKE)
            {
                return FileDeleteResult.Unavailable;
            }

            return FileDeleteResult.Failed(Describe(sink.Result));
        }

        if (IsCancellation(hr))
        {
            return FileDeleteResult.Cancelled;
        }

        if (hr == COPYENGINE_E_RECYCLE_BIN_NOT_FOUND || hr == COPYENGINE_E_RECYCLE_FORCE_NUKE)
        {
            return FileDeleteResult.Unavailable;
        }

        if (hr < 0)
        {
            return FileDeleteResult.Failed(Describe(hr));
        }

        if (aborted == true && sourceStillExists)
        {
            return FileDeleteResult.Failed(string.Format(CultureInfo.InvariantCulture, Strings.Recycle_Aborted, code));
        }

        return FileDeleteResult.Failed(string.Format(CultureInfo.InvariantCulture, Strings.Recycle_Unconfirmed, code));
    }

    private static bool IsCancellation(int hr) =>
        hr is COPYENGINE_E_USER_CANCELLED or COPYENGINE_E_CANCELLED or DE_OPCANCELLED or ERROR_CANCELLED;

    /// <summary>把删除结果码翻译成用户能读懂的原因，并保留诊断码。</summary>
    internal static string Describe(int hr)
    {
        string code = string.Format(CultureInfo.InvariantCulture, "0x{0:X8}", hr);
        string? reason = hr switch
        {
            COPYENGINE_E_REQUIRES_ELEVATION => Strings.Recycle_NeedsElevation,
            COPYENGINE_E_ACCESS_DENIED_SRC => Strings.Recycle_AccessDenied,
            COPYENGINE_E_ACCESSDENIED_READONLY => Strings.Recycle_ReadOnly,
            COPYENGINE_E_PATH_NOT_FOUND_SRC => Strings.Recycle_PathNotFound,
            COPYENGINE_E_SHARING_VIOLATION_SRC => Strings.Recycle_InUse,
            COPYENGINE_E_RECYCLE_SIZE_TOO_BIG => Strings.Recycle_TooBig,
            COPYENGINE_E_RECYCLE_BIN_NOT_FOUND or COPYENGINE_E_RECYCLE_FORCE_NUKE => Strings.Recycle_NoBin,
            _ => null
        };
        reason ??= SystemMessage(hr) ?? code;
        return string.Format(CultureInfo.InvariantCulture, Strings.Recycle_FailureFormat, reason, code);
    }

    /// <summary>Win32 一类的结果码用系统自带的说明（与系统语言一致）；其余返回 null。</summary>
    private static string? SystemMessage(int hr)
    {
        const uint FORMAT_MESSAGE_ALLOCATE_BUFFER = 0x100;
        const uint FORMAT_MESSAGE_IGNORE_INSERTS = 0x200;
        const uint FORMAT_MESSAGE_FROM_SYSTEM = 0x1000;
        if ((hr & 0xFFFF0000) != unchecked((int)0x80070000))
        {
            return null;
        }

        nint buffer = 0;
        try
        {
            uint length = FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_IGNORE_INSERTS |
                FORMAT_MESSAGE_FROM_SYSTEM, 0, (uint)hr, 0, ref buffer, 0, 0);
            return length > 0 ? Marshal.PtrToStringUni(buffer)?.Trim() : null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (buffer != 0)
            {
                LocalFree(buffer);
            }
        }
    }

    private static bool TryQueryRecycleBin(string root)
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBinW(root, ref info) >= 0;
    }

    // 旧式 SHFileOperationW 拿不到逐项结果，无法可靠判断“已回收”还是“已彻底删除”，已连同结构体与 P/Invoke 一并移除
    // （它只在 32 位下按 1 字节对齐，留着反而容易误用）。

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out nint ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint FormatMessageW(uint dwFlags, nint lpSource, uint dwMessageId, uint dwLanguageId,
        ref nint lpBuffer, uint nSize, nint arguments);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint hMem);
}

[ComVisible(true)]
[ComImport]
[Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    [PreserveSig] int Advise(IFileOperationProgressSink pfops, out uint pdwCookie);

    [PreserveSig] int Unadvise(uint dwCookie);

    [PreserveSig] int SetOperationFlags(uint dwOperationFlags);

    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszProgressMessage);

    [PreserveSig] int SetProgressDialog(nint popd);

    [PreserveSig] int SetProperties(nint pproparray);

    [PreserveSig] int SetOwnerWindow(nint hwndOwner);

    [PreserveSig] int ApplyPropertiesToItem(nint psiItem);

    [PreserveSig] int ApplyPropertiesToItems(nint punkItems);

    [PreserveSig]
    int RenameItem(nint psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName,
        nint pfopsItem);

    [PreserveSig] int RenameItems(nint punkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int MoveItem(nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, nint pfopsItem);

    [PreserveSig] int MoveItems(nint punkItems, nint psiDestinationFolder);

    [PreserveSig]
    int CopyItem(nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, nint pfopsItem);

    [PreserveSig] int CopyItems(nint punkItems, nint psiDestinationFolder);

    [PreserveSig] int DeleteItem(nint psiItem, IFileOperationProgressSink pfopsItem);

    [PreserveSig] int DeleteItems(nint punkItems);

    [PreserveSig]
    int NewItem(nint psiDestinationFolder, uint dwFileAttributes,
        [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName,
        nint pfopsItem);

    [PreserveSig] int PerformOperations();

    [PreserveSig] int GetAnyOperationsAborted(out int pfAnyOperationsAborted);
}

[ComVisible(true)]
[ComImport]
[Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();

    [PreserveSig] int FinishOperations(int hrResult);

    [PreserveSig] int PreRenameItem(uint dwFlags, nint psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int PostRenameItem(uint dwFlags, nint psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName,
        int hrRename, nint psiNewlyCreated);

    [PreserveSig]
    int PreMoveItem(uint dwFlags, nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int PostMoveItem(uint dwFlags, nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrMove, nint psiNewlyCreated);

    [PreserveSig]
    int PreCopyItem(uint dwFlags, nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int PostCopyItem(uint dwFlags, nint psiItem, nint psiDestinationFolder,
        [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, int hrCopy, nint psiNewlyCreated);

    [PreserveSig] int PreDeleteItem(uint dwFlags, nint psiItem);

    [PreserveSig] int PostDeleteItem(uint dwFlags, nint psiItem, int hrDelete, nint psiNewlyCreated);

    [PreserveSig] int PreNewItem(uint dwFlags, nint psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);

    [PreserveSig]
    int PostNewItem(uint dwFlags, nint psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName,
        [MarshalAs(UnmanagedType.LPWStr)] string pszTemplateName, uint dwFileAttributes, int hrNew, nint psiNewItem);

    [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);

    [PreserveSig] int ResetTimer();

    [PreserveSig] int PauseTimer();

    [PreserveSig] int ResumeTimer();
}

/// <summary>接收被删文件的逐项结果。</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
internal sealed class DeleteSink : IFileOperationProgressSink
{
    /// <summary>系统是否回调了这个文件的结果。</summary>
    internal bool Called { get; private set; }

    /// <summary>这个文件的删除结果码。</summary>
    internal int Result { get; private set; }

    /// <summary>回收站里出现了新对象，即文件被移入回收站；否则已彻底删除。</summary>
    internal bool Recycled { get; private set; }

    public int StartOperations() => 0;

    public int FinishOperations(int hrResult) => 0;

    public int PreRenameItem(uint dwFlags, nint psiItem, string pszNewName) => 0;

    public int PostRenameItem(uint dwFlags, nint psiItem, string pszNewName, int hrRename, nint psiNewlyCreated) => 0;

    public int PreMoveItem(uint dwFlags, nint psiItem, nint psiDestinationFolder, string pszNewName) => 0;

    public int PostMoveItem(uint dwFlags, nint psiItem, nint psiDestinationFolder, string pszNewName, int hrMove,
        nint psiNewlyCreated) => 0;

    public int PreCopyItem(uint dwFlags, nint psiItem, nint psiDestinationFolder, string pszNewName) => 0;

    public int PostCopyItem(uint dwFlags, nint psiItem, nint psiDestinationFolder, string pszNewName, int hrCopy,
        nint psiNewlyCreated) => 0;

    public int PreDeleteItem(uint dwFlags, nint psiItem) => 0;

    public int PostDeleteItem(uint dwFlags, nint psiItem, int hrDelete, nint psiNewlyCreated)
    {
        // psiNewlyCreated 是 [in] 参数，Shell 自己持有它的引用；这里只能看是否为空，不能释放。
        Record(hrDelete, psiNewlyCreated != 0);
        return 0;
    }

    /// <summary>记下这一个文件的删除结果（供回调与测试使用）。</summary>
    internal void Record(int result, bool recycled)
    {
        Called = true;
        Result = result;
        Recycled = recycled;
    }

    public int PreNewItem(uint dwFlags, nint psiDestinationFolder, string pszNewName) => 0;

    public int PostNewItem(uint dwFlags, nint psiDestinationFolder, string pszNewName, string pszTemplateName,
        uint dwFileAttributes, int hrNew, nint psiNewItem) => 0;

    public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;

    public int ResetTimer() => 0;

    public int PauseTimer() => 0;

    public int ResumeTimer() => 0;
}

