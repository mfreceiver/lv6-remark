using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;

namespace Lv6.Remark.Presentation.Views;

public partial class BrowserWindow
{
    private BrowserFullscreenWindow? _fullscreen;

    internal BrowserFullscreenWindow? FullscreenWindow => _fullscreen;

    /// <summary>
    /// 外部激活请求（如无参二次启动）应落到浏览模式当前最上层的可见窗口：
    /// 到头确认框优先于全屏窗，全屏窗优先于浏览窗自身。直接把浏览窗提前会盖住全屏窗并抢走键盘焦点。
    /// </summary>
    internal Window GetActivationTarget()
    {
        if (_fullscreen is { IsVisible: true } fullscreen)
        {
            // 到头确认框是全屏窗的模态子窗；它可见时键盘焦点应留给它。
            Window? dialog = fullscreen.OwnedWindows.LastOrDefault(window => window.IsVisible);
            return dialog ?? fullscreen;
        }

        return this;
    }

    internal Func<TimeSpan, CancellationToken, Task>? FullscreenLongPressDelay { get; set; }

    internal Func<TimeSpan, CancellationToken, Task>? FullscreenBubbleDelay { get; set; }

    /// <summary>全屏窗应当覆盖的显示器物理边界；为空时取全屏窗当前所在的显示器。</summary>
    internal Func<Window, PixelRect?>? FullscreenMonitorBounds { get; set; }

    internal void CloseFullscreen(bool syncSelection)
    {
        if (_fullscreen is not { } fullscreen)
            return;

        fullscreen.RequestClose(syncSelection);
    }

    private void OnSessionOpenStarting(string _) => CloseFullscreen(syncSelection: false);

    internal event Action<string>? FullscreenDispatchedForTest;

    private void OnOpenFullscreen(object? sender, RoutedEventArgs e)
    {
        if (_closed || _suspended || _fullscreen is not null)
            return;

        if (!PreviewPanel.IsVisible || _previewLease is null)
            return;

        var published = _model.Published;
        if (!published.IsValid || published.SelectedPath is not { } currentPath)
            return;

        FullscreenDispatchedForTest?.Invoke(currentPath);

        string format = BrowserFormats.Label(currentPath);
        string[] sameFormatPaths = published.Files
            .Where(entry => string.Equals(entry.Format, format, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Path)
            .ToArray();

        int initialIndex = Array.FindIndex(sameFormatPaths,
            path => ImageSessionService.PathComparer.Equals(path, currentPath));
        if (initialIndex < 0)
        {
            sameFormatPaths = [currentPath];
            initialIndex = 0;
        }

        (BitmapLease Lease, ThumbnailKey Key)? initial = null;
        if (_previewKey is { } key && ImageSessionService.PathComparer.Equals(currentPath, key.FullPath))
        {
            try
            {
                if (key.IsCurrent())
                    initial = (_previewLease.Share(), key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 文件已消失或暂时不可读，交由全屏的正常加载路径报告，不展示过期预览。
            }
        }

        var fullscreenGuard = BeginInteractionGuard();
        BrowserFullscreenWindow? fullscreen = null;
        try
        {
            fullscreen = new BrowserFullscreenWindow(
                _previews,
                published.Generation,
                sameFormatPaths,
                initialIndex,
                initial,
                FullscreenLongPressDelay,
                FullscreenBubbleDelay)
            {
                MonitorBounds = FullscreenMonitorBounds,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = Position,
                WindowState = WindowState.FullScreen
            };
            _fullscreenInteractionGuard = fullscreenGuard;
            _fullscreen = fullscreen;
            fullscreen.Closed += OnFullscreenClosed;
            fullscreen.Show();
        }
        catch
        {
            if (fullscreen is not null)
            {
                fullscreen.Closed -= OnFullscreenClosed;
                if (ReferenceEquals(_fullscreen, fullscreen))
                    _fullscreen = null;
                try
                {
                    fullscreen.Close();
                }
                catch
                {
                }
            }

            if (ReferenceEquals(_fullscreenInteractionGuard, fullscreenGuard))
                _fullscreenInteractionGuard = null;
            fullscreenGuard.Dispose();
            if (fullscreen is null)
                initial?.Lease.Dispose();
            throw;
        }
    }

    private void OnFullscreenClosed(object? sender, EventArgs e)
    {
        if (sender is not BrowserFullscreenWindow fullscreen)
            return;

        fullscreen.Closed -= OnFullscreenClosed;
        if (ReferenceEquals(_fullscreen, fullscreen))
            _fullscreen = null;

        try
        {
            var published = _model.Published;
            if (!fullscreen.SyncSelectionOnClose || !published.IsValid)
                return;

            string finalPath = fullscreen.DisplayedPath;
            if (!string.IsNullOrEmpty(finalPath) &&
                !ImageSessionService.PathComparer.Equals(finalPath, published.SelectedPath) &&
                published.Files.Any(file => ImageSessionService.PathComparer.Equals(file.Path, finalPath)) &&
                File.Exists(finalPath))
            {
                _preservePreviewZoom = true;
                _session.SelectInBrowser(finalPath);
            }

            if (IsVisible)
                Activate();
        }
        finally
        {
            var guard = _fullscreenInteractionGuard;
            _fullscreenInteractionGuard = null;
            guard?.Dispose();
        }
    }
}
