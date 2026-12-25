using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace Lv6.Remark.Presentation.Theming;

internal static partial class MotionSettings
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    private static readonly AsyncLocal<bool?> Override = new();
    private static readonly string[] DurationKeys =
        ["DurationPress", "DurationHover", "DurationFast", "DurationNormal", "DurationDrag"];
    private static ResourceDictionary? _durations;
    private static bool _systemReduced;

    internal static bool? ReducedOverride
    {
        get => Override.Value;
        set
        {
            Override.Value = value;
            RefreshResources();
        }
    }

    internal static bool Reduced => ReducedOverride ?? _systemReduced;

    internal static void Initialize(Application application)
    {
        _durations = new ResourceDictionary();
        application.Resources.MergedDictionaries.Add(_durations);
        RefreshSystemPreference();
    }

    internal static void RefreshSystemPreference()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (SystemParametersInfo(SpiGetClientAreaAnimation, 0, out bool enabled, 0))
                    _systemReduced = !enabled;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // 缺少系统接口时保留上一次已知的设置。
            }
        }

        RefreshResources();
    }

    private static void RefreshResources()
    {
        if (_durations is not { } durations)
            return;

        if (Reduced && durations.Count == 0)
        {
            foreach (string key in DurationKeys)
                durations[key] = TimeSpan.Zero;
        }
        else if (!Reduced && durations.Count > 0)
        {
            durations.Clear();
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool value, uint flags);
}

internal static class Motion
{
    internal const int Fade = 120;
    internal const int ToolIndicator = 140;
    internal const int SidebarClose = 140;
    internal const int SidebarOpen = 180;
    internal const int DialogOpen = 180;
    internal const int ToastFade = 160;

    internal static readonly TimeSpan SuccessFeedbackHold = TimeSpan.FromSeconds(1.2);
    internal static readonly CubicEaseOut EaseOut = new();
    public static readonly TransformOperations Identity = TransformOperations.Identity;
    internal static readonly TransformOperations SidebarOffset = TransformOperations.Parse("translateX(20px)");
    internal static readonly TransformOperations PreviewSlideOffset = TransformOperations.Parse("translateY(4px)");
    internal static readonly TransformOperations SettingsSlideOffset = TransformOperations.Parse("translateX(8px)");
    public static readonly TransformOperations ActionSuccessScale = TransformOperations.Parse("scale(0.85)");
    internal static readonly TransformOperations DialogScale = TransformOperations.Parse("scale(0.97)");

    internal static TimeSpan Duration(int milliseconds) =>
        MotionSettings.Reduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(milliseconds);

    internal static void SetTransitions(Visual visual, TimeSpan duration, bool opacity = true, bool transform = true)
    {
        if (duration == TimeSpan.Zero)
        {
            visual.Transitions = null;
            return;
        }

        if (visual.Transitions is not { } transitions)
        {
            transitions = new Transitions();
            if (opacity)
                transitions.Add(new DoubleTransition { Property = Visual.OpacityProperty, Easing = EaseOut });
            if (transform)
                transitions.Add(new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Easing = EaseOut });
            visual.Transitions = transitions;
        }

        foreach (var transition in transitions.OfType<TransitionBase>())
            transition.Duration = duration;
    }
}

/// <summary>侧栏类表面的位移动画参数：关闭态偏移与开合时长（毫秒）。缺省沿用编辑器侧栏。</summary>
internal readonly record struct SurfaceSlide(TransformOperations Offset, int OpenMilliseconds, int CloseMilliseconds);

/// <summary>在显隐边界提交布局，期间只改变面板的视觉属性。</summary>
internal sealed class SurfaceMotion
{
    private bool _open;
    private bool _shown;
    private IDisposable? _completion;

    internal void SetOpen(Control surface, bool open, bool animate, Action<bool> setVisible, bool scale = false,
        SurfaceSlide? slide = null)
    {
        if (animate && _open == open)
            return;

        var offset = slide?.Offset ?? Motion.SidebarOffset;
        _open = open;
        _completion?.Dispose();
        _completion = null;
        // 退场先撤命中测试再淡出；入场先挂载表面再开放命中，避免不可见时已可点中。
        if (!open)
            surface.IsHitTestVisible = false;
        var duration = animate ? Motion.Duration(open
            ? (scale ? Motion.DialogOpen : slide?.OpenMilliseconds ?? Motion.SidebarOpen)
            : (scale ? Motion.Fade : slide?.CloseMilliseconds ?? Motion.SidebarClose)) : TimeSpan.Zero;

        if (duration == TimeSpan.Zero || (!_shown && !open))
        {
            Motion.SetTransitions(surface, TimeSpan.Zero);
            surface.Opacity = open ? 1 : 0;
            surface.ClearValue(Visual.RenderTransformProperty);
            _shown = open;
            setVisible(open);
            surface.IsHitTestVisible = open;
            return;
        }

        if (!_shown)
        {
            Motion.SetTransitions(surface, TimeSpan.Zero);
            surface.Opacity = 0;
            surface.RenderTransform = scale ? Motion.DialogScale : offset;
            _shown = true;
            setVisible(true);
        }

        Motion.SetTransitions(surface, duration);
        surface.Opacity = open ? 1 : 0;
        surface.RenderTransform = open || scale ? Motion.Identity : offset;
        if (open)
            surface.IsHitTestVisible = true;
        if (!open)
        {
            _completion = DispatcherTimer.RunOnce(() =>
            {
                _completion = null;
                _shown = false;
                setVisible(false);
            }, duration, DispatcherPriority.Render);
        }
    }
}
