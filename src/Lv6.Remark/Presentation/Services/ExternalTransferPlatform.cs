using System.Runtime.InteropServices;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

internal readonly record struct ClipboardTransferState(TransferMode Mode, uint Sequence, string?[]? FilePaths = null);

internal interface IExternalTransferPlatform
{
    bool IsRightButtonDown();
    ClipboardTransferState ReadClipboardState();
    uint ClipboardSequence { get; }
}

internal sealed class ClipboardRejected(string message, IReadOnlyList<string>? leftoverTemps = null) : Exception(message)
{
    internal IReadOnlyList<string> LeftoverTemps { get; } = leftoverTemps ?? [];
}

/// <summary>资源管理器剪贴板与逻辑右键的 Windows 适配器。</summary>
internal sealed partial class ExternalTransferPlatform : IExternalTransferPlatform
{
    internal static bool IsClipboardBusy(ExternalException error) =>
        error.HResult == unchecked((int)0x800401D0); // CLIPBRD_E_CANT_OPEN

    // Avalonia 12.1 的 RawDragEvent 构造器丢弃鼠标位。GetAsyncKeyState 读物理键，
    // 系统已交换主次键时，逻辑右键对应物理左键。
    public bool IsRightButtonDown() => OperatingSystem.IsWindows() &&
        (GetAsyncKeyState(GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 1 : 2) & 0x8000) != 0;

    public uint ClipboardSequence => OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;

    internal static TransferMode ParsePreferredEffect(int effect) => (effect & 2) != 0 ? TransferMode.Move : TransferMode.Copy;

    private const uint FileDrop = 15; // CF_HDROP

    public ClipboardTransferState ReadClipboardState()
    {
        if (!OperatingSystem.IsWindows()) return new(TransferMode.Copy, 0);
        long start = Environment.TickCount64;
        if (!OpenClipboard(0))
        {
            // 不能用省略失效路径的 OLE 清单绑定剪切批次。
            if (IsClipboardFormatAvailable(FileDrop)) throw new IOException(Strings.Transfer_ClipboardBusy);
            return new(TransferMode.Copy, ClipboardSequence);
        }
        try
        {
            // i18n-ignore: Windows Shell 的注册剪贴板格式名，须按协议原名查询。
            uint effectFormat = RegisterClipboardFormatW("Preferred DropEffect");
            bool hasEffect = IsClipboardFormatAvailable(effectFormat);
            nint data = hasEffect ? GetClipboardData(effectFormat) : 0;
            int effect = 0;
            nint address = data != 0 && GlobalSize(data) >= sizeof(int) ? GlobalLock(data) : 0;
            if (address != 0)
            {
                try { effect = Marshal.ReadInt32(address); }
                finally { GlobalUnlock(data); }
            }
            return ReadValidatedClipboard(hasEffect, address != 0, effect,
                () => ClipboardSequence, () => ReadDropFiles(start));
        }
        finally { CloseClipboard(); }
    }

    internal static ClipboardTransferState ReadValidatedClipboard(bool hasEffect, bool readable, int effect,
        Func<uint> sequence, Func<string?[]?> paths)
    {
        if (hasEffect && !readable) throw new IOException(Strings.Transfer_ClipboardListUnreadable);
        if ((effect & 2) != 0) throw new IOException(Strings.Transfer_CutUnsupported);
        if (effect is not (0 or 1 or 5)) throw new IOException(Strings.Transfer_ClipboardListUnreadable);
        var resolvedPaths = paths();
        return new(TransferMode.Copy, sequence(), resolvedPaths);
    }

    private static string?[]? ReadDropFiles(long start)
    {
        // Avalonia 12.1 在拆分文件项前已经滤掉无法解析的路径，须以 CF_HDROP 为准。
        if (!IsClipboardFormatAvailable(FileDrop)) return null;
        nint drop = GetClipboardData(FileDrop);
        if (drop == 0) throw new IOException(Strings.Transfer_ClipboardListUnreadable);
        uint count = DragQueryFileW(drop, uint.MaxValue, null, 0);
        var paths = new string?[count];
        for (uint index = 0; index < count; index++)
        {
            // 单次外部延迟呈现无法中断，返回后不再为超时请求继续枚举。
            if (Environment.TickCount64 - start >= 5000) throw new IOException(Strings.Transfer_ClipboardBusy);
            uint length = DragQueryFileW(drop, index, null, 0);
            if (length == 0) continue;
            var path = new char[checked((int)length + 1)];
            if (DragQueryFileW(drop, index, path, (uint)path.Length) == length)
                paths[index] = new string(path, 0, (int)length);
        }
        return paths;
    }

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string format);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint DragQueryFileW(nint drop, uint index, [Out] char[]? path, uint capacity);

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardData(uint format);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);
}
