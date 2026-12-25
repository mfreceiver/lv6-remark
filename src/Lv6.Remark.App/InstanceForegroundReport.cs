using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;

namespace Lv6.Remark.App;

/// <summary>
/// 主实例这一侧的诊断：记下二次启动进程转交前台权限的结果，以及激活之后系统是否真把前台交给了目标窗口。
/// 只写日志，不改变任何行为。
/// </summary>
internal static partial class InstanceForegroundReport
{
    /// <summary>诊断事件的来源名，与管道转交本身一致。</summary>
    internal const string Source = nameof(InstanceBroker);

    internal static void ReportGrant(InstanceForegroundGrant? grant)
    {
        switch (grant?.Outcome)
        {
            case InstanceForegroundGrant.GrantedOutcome:
                Report(EditorDiagnosticLevel.Information, "foreground-permission-granted",
                    $"二次启动转交前台权限：已授予主实例（进程 {grant.ProcessId}）。");
                break;
            case InstanceForegroundGrant.DeniedOutcome:
                Report(EditorDiagnosticLevel.Warning, "foreground-permission-denied",
                    $"二次启动转交前台权限：系统拒绝（进程 {grant.ProcessId}，错误码 {grant.Error}）。");
                break;
            case InstanceForegroundGrant.NoProcessIdOutcome:
                Report(EditorDiagnosticLevel.Warning, "foreground-permission-no-process-id",
                    $"二次启动转交前台权限：取不到主实例的进程号（错误码 {grant.Error}）。");
                break;
            case InstanceForegroundGrant.FailedOutcome:
                Report(EditorDiagnosticLevel.Error, "foreground-permission-failed",
                    $"二次启动转交前台权限：调用异常（{grant.Error}）。");
                break;
        }
    }

    /// <summary>激活调用返回后核对一次：没把程序带到前台时，日志里要能看到系统把前台留给了哪个进程。</summary>
    internal static void ReportActivationOutcome(Window target)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ReportActivationOutcome(
            () => target.TryGetPlatformHandle()?.Handle ?? 0,
            GetForegroundWindow,
            TryGetWindowProcessId);
    }

    internal static void ReportActivationOutcome(
        Func<nint> getTargetHandle,
        Func<nint> getForegroundWindow,
        Func<nint, (uint ThreadId, uint ProcessId)> getWindowThreadProcessId)
    {
        try
        {
            nint targetHandle = getTargetHandle();
            if (targetHandle == 0)
            {
                Report(EditorDiagnosticLevel.Warning, "instance-activate-unknown",
                    "二次启动激活：目标窗口缺少原生句柄，无法确认是否取得前台。");
                return;
            }

            nint foreground = getForegroundWindow();
            if (foreground == targetHandle)
            {
                Report(EditorDiagnosticLevel.Information, "instance-activate-foreground",
                    "二次启动激活：目标窗口已取得前台。");
                return;
            }

            if (foreground == 0)
            {
                Report(EditorDiagnosticLevel.Warning, "instance-activate-background",
                    "二次启动激活：目标窗口没有取得前台，当前无前台窗口。");
                return;
            }

            (uint threadId, uint processId) = getWindowThreadProcessId(foreground);
            if (threadId == 0 || processId == 0)
            {
                Report(EditorDiagnosticLevel.Warning, "instance-activate-background",
                    $"二次启动激活：目标窗口没有取得前台，前台窗口 0x{foreground:X} 进程未知。");
                return;
            }

            Report(EditorDiagnosticLevel.Warning, "instance-activate-background",
                $"二次启动激活：目标窗口没有取得前台，前台窗口 0x{foreground:X} 属于进程 {processId}。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            EditorServices.ReportDiagnostic(EditorDiagnosticLevel.Warning, Source,
                "二次启动激活：核对前台窗口状态时发生异常。",
                new EditorOperationContext(Guid.NewGuid().ToString("N"), "instance-activate-check-failed"), ex);
        }
    }

    private static (uint ThreadId, uint ProcessId) TryGetWindowProcessId(nint window)
    {
        uint threadId = GetWindowThreadProcessId(window, out uint processId);
        return (threadId, processId);
    }

    private static void Report(EditorDiagnosticLevel level, string result, string message)
    {
        EditorServices.ReportDiagnostic(level, Source, message,
            new EditorOperationContext(Guid.NewGuid().ToString("N"), result), null);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
}
