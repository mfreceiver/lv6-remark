using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

internal sealed class DialogMotion(Window dialog, Control surface, Control initialFocus)
{
    private bool _closing;
    private IDisposable? _closeTimer;

    internal Task<TResult> ShowAsync<TResult>(Window owner)
    {
        if (Motion.Duration(Motion.DialogOpen) != TimeSpan.Zero)
        {
            surface.Opacity = 0;
            surface.RenderTransform = Motion.DialogScale;
        }

        dialog.Opened += OnOpened;
        dialog.Closing += OnClosing;
        dialog.Closed += (_, _) => _closeTimer?.Dispose();
        return dialog.ShowDialog<TResult>(owner);
    }

    internal void Close(object? result)
    {
        if (!_closing)
            dialog.Close(result);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        initialFocus.Focus(NavigationMethod.Tab);
        Motion.SetTransitions(surface, Motion.Duration(Motion.DialogOpen));
        surface.Opacity = 1;
        surface.RenderTransform = Motion.Identity;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (e.Cancel || e.CloseReason != WindowCloseReason.WindowClosing)
            return;

        var duration = Motion.Duration(Motion.Fade);
        if (duration == TimeSpan.Zero)
            return;

        e.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        surface.IsHitTestVisible = false;
        Motion.SetTransitions(surface, duration);
        surface.Opacity = 0;
        _closeTimer = DispatcherTimer.RunOnce(() =>
        {
            dialog.Closing -= OnClosing;
            dialog.Close();
        }, duration, DispatcherPriority.Render);
    }
}
