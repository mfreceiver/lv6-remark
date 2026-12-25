using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Views;

/// <summary>
/// 全屏查看窗口与显示器边界的对账：全屏期间系统缩放或显示器分辨率变化后，
/// 外框重新铺满所在显示器，逻辑尺寸等于显示器像素除以当前缩放。
/// </summary>
internal sealed partial class BrowserFullscreenWindow
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;

    private static readonly CompositeFormat MonitorRefitFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefit);
    private static readonly CompositeFormat MonitorRefitNativeRequestedFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefitNativeRequested);
    private static readonly CompositeFormat MonitorRefitNativeFailedFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefitNativeFailed);
    private static readonly CompositeFormat MonitorRefitNativeExceptionFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefitNativeException);

    /// <summary>全屏窗应当覆盖的显示器物理边界；为空时取全屏窗当前所在的显示器。</summary>
    internal Func<Window, PixelRect?>? MonitorBounds { get; set; }

    /// <summary>把全屏窗的外框贴到指定的物理矩形；为空时调用 Win32 <c>SetWindowPos</c>（拿不到原生句柄时什么也不做）。</summary>
    internal Action<PixelRect>? NativeCoverage { get; set; }

    private DispatcherOperation? _monitorFitOperation;
    private MonitorFitTrigger _pendingMonitorFitTriggers;
    private PixelRect? _lastMonitorBounds;
    private bool _applyingMonitorFit;

    [Flags]
    private enum MonitorFitTrigger
    {
        None = 0,
        Scaling = 1,
        Screens = 2,
        Monitor = 4,
    }

    private void AttachMonitorFit()
    {
        ScalingChanged += OnMonitorScalingChanged;
        Screens.Changed += OnScreensChanged;
        PositionChanged += OnWindowPositionChanged;
        Opened += OnMonitorFitOpened;
    }

    private void DetachMonitorFit()
    {
        ScalingChanged -= OnMonitorScalingChanged;
        Screens.Changed -= OnScreensChanged;
        PositionChanged -= OnWindowPositionChanged;
        Opened -= OnMonitorFitOpened;
        _monitorFitOperation?.Abort();
        _monitorFitOperation = null;
        _pendingMonitorFitTriggers = MonitorFitTrigger.None;
        _lastMonitorBounds = null;
    }

    private void OnMonitorScalingChanged(object? sender, EventArgs e) => QueueMonitorFit(MonitorFitTrigger.Scaling);

    private void OnScreensChanged(object? sender, EventArgs e) => QueueMonitorFit(MonitorFitTrigger.Screens);

    private void OnMonitorFitOpened(object? sender, EventArgs e)
    {
        if (_closed)
            return;

        if (GetMonitorBounds() is { Width: > 0, Height: > 0 } bounds)
            _lastMonitorBounds = bounds;
    }

    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_closed || _applyingMonitorFit || !IsVisible || WindowState != WindowState.FullScreen)
            return;

        if (GetMonitorBounds() is not { Width: > 0, Height: > 0 } bounds)
            return;

        if (_lastMonitorBounds is null)
        {
            _lastMonitorBounds = bounds;
            return;
        }

        if (bounds != _lastMonitorBounds.Value)
            QueueMonitorFit(MonitorFitTrigger.Monitor);
    }

    /// <summary>
    /// 把一次对账排到调度队列的 Loaded 优先级：让 Win32 在 <c>WM_DPICHANGED</c> 里自己套用建议矩形、
    /// 以及随后几个显示器消息先处理完，同一批的缩放、显示器与跨屏移动事件合并成一次对账。
    /// </summary>
    private void QueueMonitorFit(MonitorFitTrigger trigger)
    {
        if (_closed)
            return;
        _pendingMonitorFitTriggers |= trigger;
        if (_monitorFitOperation is { Status: DispatcherOperationStatus.Pending })
            return;
        _monitorFitOperation = Dispatcher.UIThread.InvokeAsync(RunQueuedMonitorFit, DispatcherPriority.Loaded);
    }

    private void RunQueuedMonitorFit()
    {
        _monitorFitOperation = null;
        var triggers = _pendingMonitorFitTriggers;
        _pendingMonitorFitTriggers = MonitorFitTrigger.None;
        ApplyMonitorFit(triggers);
    }

    private void ApplyMonitorFit(MonitorFitTrigger triggers)
    {
        if (_applyingMonitorFit || _closed || !IsVisible || WindowState != WindowState.FullScreen)
            return;
        if (GetMonitorBounds() is not { Width: > 0, Height: > 0 } bounds)
            return;
        var scale = RenderScaling;
        if (!(scale > 0) || double.IsInfinity(scale))
            return;

        var before = ClientSize;
        var target = new Size(bounds.Width / scale, bounds.Height / scale);
        _applyingMonitorFit = true;
        try
        {
            Exception? nativeFailure = null;
            string nativeOutcome;
            try
            {
                if (NativeCoverage is { } coverage)
                {
                    coverage(bounds);
                    nativeOutcome = FormatNativeRequested(bounds);
                }
                else
                {
                    nativeOutcome = CoverMonitorNatively(bounds);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                nativeFailure = ex;
                nativeOutcome = ex is Win32Exception win32
                    ? string.Format(CultureInfo.CurrentCulture, MonitorRefitNativeFailedFormat,
                        win32.NativeErrorCode.ToString(CultureInfo.InvariantCulture))
                    : string.Format(CultureInfo.CurrentCulture, MonitorRefitNativeExceptionFormat, ex.GetType().Name);
            }

            // 逻辑尺寸自己算。像素没变、缩放变了时系统不改外框也不补发 WM_SIZE（Win11 实机取证），Avalonia 只在平台的
            // Resized 上报里更新 ClientSize，而窗口的 Bounds 始终等于 ClientSize（Window.ArrangeSetBounds 直接返回它）；
            // 全屏期间 Win32 层又忽略托管发起的 Resize，所以只改 Width／Height 时画面仍按旧缩放的逻辑尺寸排版。
            // ClientSize 还不是目标值时由对账自己把它改成"显示器像素÷新缩放"，再按它重新排版，画面才铺满显示器。
            if (ClientSize != target)
                ClientSize = target;
            Width = target.Width;
            Height = target.Height;
            InvalidateMeasure();
            InvalidateArrange();
            UpdateLayout();
            _lastMonitorBounds = GetMonitorBounds() is { Width: > 0, Height: > 0 } settled ? settled : bounds;

            string triggerText = DescribeTriggers(triggers);
            string scaleText = FormattableString.Invariant($"{scale:0.##}");
            string monitorText = FormattableString.Invariant($"{bounds.Width}×{bounds.Height}");
            string beforeText = DescribeLogicalSize(before);
            string targetText = DescribeLogicalSize(target);
            EditorDiagnostics.Report(nativeFailure is null ? EditorDiagnosticLevel.Information : EditorDiagnosticLevel.Warning,
                nameof(BrowserFullscreenWindow),
                () => string.Format(CultureInfo.CurrentCulture, MonitorRefitFormat,
                    triggerText, scaleText, monitorText, beforeText, targetText, nativeOutcome),
                () => new EditorOperationContext(Guid.NewGuid().ToString("N"), nativeFailure is null ? "monitor-refit" : "monitor-refit-failed"),
                nativeFailure);
        }
        finally
        {
            _applyingMonitorFit = false;
        }
    }

    private PixelRect? GetMonitorBounds() => (MonitorBounds ?? CurrentMonitorBounds)(this);

    private static PixelRect? CurrentMonitorBounds(Window window)
    {
        var screen = window.Screens.ScreenFromWindow(window);
        return screen?.Bounds;
    }

    private string CoverMonitorNatively(PixelRect bounds)
    {
        var handle = TryGetPlatformHandle()?.Handle ?? default;
        if (handle == default)
            return Strings.Diagnostics_BrowserFullscreenRefitNativeSkipped;
        if (!SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return FormatNativeRequested(bounds);
    }

    private static string FormatNativeRequested(PixelRect bounds) =>
        string.Format(CultureInfo.CurrentCulture, MonitorRefitNativeRequestedFormat, DescribeNativeRect(bounds));

    private static string DescribeNativeRect(PixelRect bounds) =>
        FormattableString.Invariant($"{bounds.Width}×{bounds.Height}@{bounds.X},{bounds.Y}");

    private static string DescribeTriggers(MonitorFitTrigger triggers)
    {
        var parts = new List<string>(3);
        if ((triggers & MonitorFitTrigger.Scaling) != 0)
            parts.Add(Strings.Diagnostics_BrowserFullscreenRefitScaling);
        if ((triggers & MonitorFitTrigger.Screens) != 0)
            parts.Add(Strings.Diagnostics_BrowserFullscreenRefitScreens);
        if ((triggers & MonitorFitTrigger.Monitor) != 0)
            parts.Add(Strings.Diagnostics_BrowserFullscreenRefitMonitor);
        return parts.Count == 0 ? "-" : string.Join("、", parts);
    }

    private static string DescribeLogicalSize(Size size) =>
        double.IsNaN(size.Width) || double.IsNaN(size.Height) || double.IsInfinity(size.Width) || double.IsInfinity(size.Height)
            ? "-"
            : FormattableString.Invariant($"{size.Width:0.##}×{size.Height:0.##}");

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int width, int height, uint flags);
}
