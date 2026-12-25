using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.App;

/// <summary>
/// 二次启动把前台权限交给主实例的结果，随转交请求回传，只作诊断证据：不参与请求校验，缺字段或字段不合法时照常处理请求。
/// </summary>
internal sealed class InstanceForegroundGrant
{
    internal const string GrantedOutcome = "granted";
    internal const string DeniedOutcome = "denied";
    internal const string NoProcessIdOutcome = "no-process-id";
    internal const string FailedOutcome = "failed";

    /// <summary><see cref="GrantedOutcome"/>、<see cref="DeniedOutcome"/>、<see cref="NoProcessIdOutcome"/> 或 <see cref="FailedOutcome"/>。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }

    /// <summary>主实例的进程号；取不到时为空。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? ProcessId { get; init; }

    /// <summary>失败时系统报告的错误码；0 表示接口没有给出错误码。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Error { get; init; }
}

/// <summary>
/// 二次启动进程把"可以设置前台窗口"的权限交给主实例。
/// Windows 只允许前台进程、由前台进程启动的进程或最后收到输入的进程设置前台窗口：二次启动进程由资源管理器或控制台启动，
/// 自带这项权限；收到转交请求的主实例多半没有，直接调用前台窗口接口只会让任务栏按钮闪烁。
/// 进程号查询与授权调用都是可注入的接缝；非 Windows 平台的默认实例不做事。
/// </summary>
internal partial class InstanceForegroundPermission
{
    private readonly Func<SafePipeHandle, (uint? ProcessId, int? Error)>? _serverProcessId;
    private readonly Func<uint, int?>? _allow;

    /// <summary>不做事的实例（非 Windows 平台的默认值）。</summary>
    internal InstanceForegroundPermission()
    {
    }

    /// <param name="serverProcessId">取管道另一端（主实例）的进程号；取不到时带系统错误码。</param>
    /// <param name="allow">把前台权限交给指定进程：成功返回空，失败返回系统错误码。</param>
    internal InstanceForegroundPermission(
        Func<SafePipeHandle, (uint? ProcessId, int? Error)> serverProcessId,
        Func<uint, int?> allow)
    {
        _serverProcessId = serverProcessId ?? throw new ArgumentNullException(nameof(serverProcessId));
        _allow = allow ?? throw new ArgumentNullException(nameof(allow));
    }

    internal static InstanceForegroundPermission Default { get; } = OperatingSystem.IsWindows()
        ? new InstanceForegroundPermission(TryGetServerProcessId, AllowForProcess)
        : new InstanceForegroundPermission();

    /// <summary>
    /// 连接建立后、转交请求前调用：先查主实例的进程号，再把前台权限交给它。
    /// 接口返回失败不抛异常，结果照常带回给主实例记日志。
    /// </summary>
    internal InstanceForegroundGrant? Grant(SafePipeHandle pipe)
    {
        if (_serverProcessId is null || _allow is null)
        {
            return null;
        }

        (uint? processId, int? error) = _serverProcessId(pipe);
        if (processId is not { } target)
        {
            return new InstanceForegroundGrant { Outcome = InstanceForegroundGrant.NoProcessIdOutcome, Error = error };
        }

        int? denied = _allow(target);
        return new InstanceForegroundGrant
        {
            Outcome = denied is null ? InstanceForegroundGrant.GrantedOutcome : InstanceForegroundGrant.DeniedOutcome,
            ProcessId = target,
            Error = denied,
        };
    }

    private static (uint? ProcessId, int? Error) TryGetServerProcessId(SafePipeHandle pipe)
    {
        // 两个接口都不保证给出错误码：先清零，免得把之前调用留下的数记成这次的原因。
        Marshal.SetLastSystemError(0);
        return GetNamedPipeServerProcessId(pipe, out uint processId) ? (processId, null) : (null, Marshal.GetLastWin32Error());
    }

    private static int? AllowForProcess(uint processId)
    {
        Marshal.SetLastSystemError(0);
        return AllowSetForegroundWindow(processId) ? null : Marshal.GetLastWin32Error();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}
