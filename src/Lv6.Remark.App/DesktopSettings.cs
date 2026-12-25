using Avalonia;
using Avalonia.Controls;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.App;

internal static partial class DesktopSettings
{
    internal static BrowserDisplayOptions GetBrowserDisplay(AppSettings settings) =>
        new(settings.Browser.SortKey, settings.Browser.IsSortedDescending, settings.Browser.GroupByFormat,
            settings.Browser.View, (int)settings.Browser.ThumbnailSize,
            settings.Windows.PreviewCollapsed, settings.Windows.PreviewWidth, settings.Windows.PreviewHeight, settings.Browser.Zoom == BrowserZoomMode.ActualSize,
            settings.Windows.DirectoryWidth);

    internal static AppSettings Capture(AppSettings settings, ImageEditorOptions options, BrowserDisplayOptions browser,
        WindowPlacement? browserPlacement, string? folder, EditorLogLevel logLevel, bool? registerFileAssociations = null)
    {
        EditorDiagnostics.Report(EditorDiagnosticLevel.Information, nameof(DesktopSettings),
            () => Strings.Diagnostics_SettingsSaving);
        return settings with
        {
            Windows = settings.Windows with
            {
                Browser = CapturePlacement(browserPlacement, settings.Windows.Browser),
                PreviewCollapsed = browser.PreviewCollapsed,
                PreviewWidth = browser.PreviewWidth,
                PreviewHeight = browser.PreviewHeight,
                DirectoryWidth = browser.DirectoryWidth,
                PropertyPanelCollapsed = options.PropertyPanelCollapsed,
                AnnotationListRatio = options.AnnotationListRatio
            },
            Browser = new BrowserSettings
            {
                SortKey = browser.SortKey,
                SortDescending = browser.SortDescending,
                GroupByFormat = browser.GroupByFormat,
                View = browser.View,
                ThumbnailSize = (BrowserThumbnailSize)browser.ThumbnailSize,
                Zoom = browser.ActualSize ? BrowserZoomMode.ActualSize : BrowserZoomMode.Fit
            },
            Files = settings.Files with
            {
                LastFolder = folder,
                RecentFiles = options.RecentImageFiles.ToArray(),
                RecordRecentFiles = options.RecordRecentFiles
            },
            Export = new ExportSettings
            {
                JpegQuality = options.ExportJpegQuality,
                QuickFormat = options.QuickExportFormat switch
                {
                    ExportFormat.Png => ExportFormat.Png,
                    ExportFormat.Jpeg => ExportFormat.Jpeg,
                    _ => ExportFormat.Tiff
                }
            },
            Theme = settings.Theme with
            {
                Mode = options.UseSystemTheme ? ThemeMode.System : options.Theme == "Light" ? ThemeMode.Light : ThemeMode.Dark
            },
            Tools = CaptureTools(settings.Tools, options),
            LogLevel = logLevel,
            RegisterFileAssociations = registerFileAssociations ?? settings.RegisterFileAssociations
        };
    }

    private static WindowSettings CapturePlacement(WindowPlacement? placement, WindowSettings fallback) =>
        placement is { } current ? new WindowSettings
        {
            X = current.Position.X,
            Y = current.Position.Y,
            Width = current.Size.Width,
            Height = current.Size.Height,
            IsMaximized = current.Maximized
        } : fallback;
}

internal sealed record WindowPlacement(PixelPoint Position, Size Size, bool Maximized);

internal sealed class WindowPlacementTracker
{
    private readonly Window _window;
    private WindowPlacement? _normal;
    private bool _maximized;

    public WindowPlacement? Snapshot => _normal is { } normal ? normal with { Maximized = _maximized } : null;

    public WindowPlacementTracker(Window window)
    {
        _window = window;
        window.PositionChanged += (_, _) => Capture();
        window.Resized += (_, _) => Capture();
        window.Opened += (_, _) => Capture();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty)
            {
                Capture();
            }
        };
    }

    public void Restore(WindowSettings settings)
    {
        var areas = _window.Screens.All.OrderByDescending(screen => screen.IsPrimary)
            .Select(screen => new WindowWorkArea(screen.WorkingArea, screen.Scaling)).ToArray();
        var restored = settings.Restore(areas);
        _window.Width = restored.Width;
        _window.Height = restored.Height;
        _window.WindowState = restored.IsMaximized ? WindowState.Maximized : WindowState.Normal;
        if (restored.X is int x && restored.Y is int y)
        {
            var position = new PixelPoint(x, y);
            _normal = new WindowPlacement(position, new Size(restored.Width, restored.Height), restored.IsMaximized);
            _maximized = restored.IsMaximized;
            _window.WindowStartupLocation = WindowStartupLocation.Manual;
            _window.Position = position;
        }
    }

    private void Capture()
    {
        if (!_window.IsVisible || _window.WindowState == WindowState.Minimized)
        {
            return;
        }

        _maximized = _window.WindowState == WindowState.Maximized;
        if (!_maximized && _window.Bounds.Width > 0 && _window.Bounds.Height > 0)
        {
            _normal = new WindowPlacement(_window.Position, _window.Bounds.Size, false);
        }
        else if (_normal is null && double.IsFinite(_window.Width) && double.IsFinite(_window.Height))
        {
            _normal = new WindowPlacement(_window.Position, new Size(_window.Width, _window.Height), true);
        }
    }
}
