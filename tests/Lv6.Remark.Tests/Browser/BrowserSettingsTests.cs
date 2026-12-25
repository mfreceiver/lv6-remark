using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Settings;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>验证浏览工具栏设置及可复用的日志选择控件。</summary>
public sealed class BrowserSettingsTests(ITestOutputHelper output)
{
    public enum RightPane { Closed, Preview, Settings }

    // 期望值只用有理数和整数除法，实占从布局边界还原到物理像素。
    private sealed class PixelLayout : IDisposable
    {
        public BrowserWindow Window { get; }
        public Grid Body { get; }
        public Grid Content { get; }
        public ColumnDefinition Directory => Body.ColumnDefinitions[0];
        private readonly int _n, _d;

        public PixelLayout(double width, BrowserDisplayOptions options, int n = 106, int d = 96)
        {
            (_n, _d) = (n, d);
            Window = new BrowserWindow { Width = width, DisplayOptions = options };
            Body = Window.FindControl<Grid>("BrowserBody")!;
            Content = Window.FindControl<Grid>("ContentGrid")!;
            Assert.Equal(224, Content.ColumnDefinitions[0].MinWidth);
            Window.Show();
            Window.SetRenderScaling((double)n / d);
            Layout();
        }

        public int Up(int dip) => (dip * _n + _d - 1) / _d;
        public int Pixels(double dip) => (int)Math.Round(dip * _n / _d);
        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Expand(RightPane state)
        {
            if (!Window.FindControl<Border>("DirectoryPane")!.IsVisible)
                Click(Window, "DirectoryToggle");
            if (state == RightPane.Preview && !Window.FindControl<Grid>("PreviewPanel")!.IsVisible)
                Click(Window, "PreviewToggle");
            if (state == RightPane.Settings && !Window.FindControl<Border>("SettingsPanel")!.IsVisible)
                Click(Window, "SettingsToggle");
        }

        public void Dispose() => Window.Close();

        public RowDefinition PreviewRow => Window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];
    }

    private async Task<BrowserDisplayOptions> SaveAndReload(BrowserWindow window, double expected)
    {
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        var settings = await store.LoadAsync(ct);
        var display = window.DisplayOptions;
        var captured = DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
            display, null, null, settings.LogLevel);
        await store.SaveAsync(captured, ct);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
        double saved = json.RootElement.GetProperty("windows").GetProperty("directoryWidth").GetDouble();
        var loaded = await new SettingsStore(root.Executable, root.User).LoadAsync(ct);
        var restored = DesktopSettings.GetBrowserDisplay(loaded);
        output.WriteLine($"logical={expected} display={display.DirectoryWidth} captured={captured.Windows.DirectoryWidth} json={saved} restored={restored.DirectoryWidth}");
        Assert.Equal(expected, display.DirectoryWidth);
        Assert.Equal(expected, captured.Windows.DirectoryWidth);
        Assert.Equal(expected, saved);
        Assert.Equal(expected, loaded.Windows.DirectoryWidth);
        Assert.Equal(expected, restored.DirectoryWidth);
        return restored;
    }

    public enum ResizeEnd { Escape, FocusLost, CaptureLost, Release }

    [AvaloniaTheory]
    [InlineData(9, 8, 332, ResizeEnd.Escape)]
    [InlineData(25, 24, 420, ResizeEnd.Escape)]
    [InlineData(9, 8, 332, ResizeEnd.FocusLost)]
    [InlineData(25, 24, 420, ResizeEnd.FocusLost)]
    [InlineData(9, 8, 332, ResizeEnd.CaptureLost)]
    [InlineData(9, 8, 332, ResizeEnd.Release)]
    public async Task PreviewResizePersistsCommittedRequest(int n, int d, double prior, ResizeEnd action)
    {
        using var motion = new MotionOverride(false);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = prior },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling((double)n / d);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = (BrowserPreviewRow)window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];
            double original = row.ActualHeight;
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.NotEqual(prior, row.Height.Value);

            IPointer? pointer = null;
            splitter.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, handledEventsToo: true);
            var start = splitter.TranslatePoint(new Point(20, 2), window)!.Value;
            var end = start.WithY(start.Y - 25);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.UpdateLayout();
            Assert.True(splitter.IsFocused);
            Assert.NotNull(pointer!.Captured);
            double dragged = row.RequestedHeight.Value;
            Assert.True(dragged > prior + 20);

            switch (action)
            {
                case ResizeEnd.Escape:
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
                    break;
                case ResizeEnd.FocusLost:
                    Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                    break;
                case ResizeEnd.CaptureLost:
                    pointer.Capture(null);
                    Assert.Null(pointer.Captured);
                    break;
            }
            double beforeRelease = row.RequestedHeight.Value;
            window.MouseUp(end, MouseButton.Left);
            window.UpdateLayout();
            bool canceled = action is ResizeEnd.Escape or ResizeEnd.FocusLost;
            double expected = canceled ? prior : dragged;
            if (canceled)
                Assert.Equal(original, row.ActualHeight);
            double released = row.RequestedHeight.Value;
            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            var loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct));
            output.WriteLine($"beforeRelease={beforeRelease:R} released={released:R} saved={saved:R} loaded={loaded.PreviewHeight:R}");
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded.PreviewHeight);
            Assert.Equal(expected, beforeRelease);
            Assert.Equal(expected, released);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(128, 141)]
    [InlineData(640, 707)]
    public async Task DirectoryLogicalEndpointsRoundTripAtFractionalDpi(int expected, int pixels)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1280, new(PreviewCollapsed: true));
        DragDirectory(layout.Window, expected == 128 ? 60 : 750);
        Assert.Equal(expected, layout.Directory.Width.Value);
        Assert.Equal(pixels, layout.Pixels(layout.Directory.ActualWidth));
        using var restart = new PixelLayout(1280, await SaveAndReload(layout.Window, expected));
        Assert.Equal(expected, restart.Window.DisplayOptions.DirectoryWidth);
        Assert.Equal(pixels, restart.Pixels(restart.Directory.ActualWidth));
    }

    [AvaloniaFact]
    public async Task DirectoryFractionSurvivesHideScaleAndRestore()
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1600, new(DirectoryWidth: 382.25));
        Assert.Equal(382.25, layout.Window.DisplayOptions.DirectoryWidth);
        layout.Window.Width = 780;
        layout.Layout();
        Assert.Equal(0, layout.Directory.ActualWidth);
        using var restart = new PixelLayout(1600, await SaveAndReload(layout.Window, 382.25), 1, 1);
        Assert.Equal(382.25, restart.Window.DisplayOptions.DirectoryWidth);
        restart.Window.SetRenderScaling(106d / 96);
        restart.Layout();
        Assert.Equal(382.25, restart.Window.DisplayOptions.DirectoryWidth);
        restart.Window.Width = 780;
        restart.Layout();
        restart.Expand(RightPane.Settings);
        // 862 − 分隔 7 − 文件下限 248 − 设置列 279（252 DIP 按像素向上取整）= 328 px → 297 DIP。
        Assert.Equal(297, restart.Directory.Width.Value);
        Assert.Equal(382.25, restart.Window.DisplayOptions.DirectoryWidth);
        restart.Window.Width = 1600;
        restart.Layout();
        Assert.Equal(382.25, restart.Directory.Width.Value);
        Assert.Equal(382.25, restart.Window.DisplayOptions.DirectoryWidth);
    }

    [AvaloniaTheory]
    [InlineData(106, 96, 780)]
    [InlineData(106, 96, 780, 303)]
    [InlineData(106, 96, 1280)]
    [InlineData(11, 10, 780, 300)]
    [InlineData(11, 10, 1003)]
    [InlineData(11, 10, 1280)]
    public void FileMinimumSurvivesPreviewAllocation(int n, int d, int width, int? requested = null)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(width, new(DirectoryWidth: requested ?? 208), n, d);
        layout.Expand(RightPane.Preview);
        if (requested is null)
            DragDirectory(layout.Window, 750);
        Assert.Equal(requested ?? layout.Directory.MaxWidth, layout.Directory.Width.Value);
        Assert.True(layout.Window.FindControl<Grid>("PreviewPanel")!.IsVisible);
        Assert.InRange(layout.Pixels(layout.Content.ColumnDefinitions[0].ActualWidth), layout.Up(224), int.MaxValue);
    }

    [AvaloniaTheory]
    [InlineData(107, 780)]
    [InlineData(109, 1600)]
    public void FractionalPreviewAndRightEdgeFit(int dpi, int width)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(width, new(DirectoryWidth: 382.25, PreviewHeight: 240), dpi);
        layout.Expand(RightPane.Preview);
        if (width == 780)
            DragDirectory(layout.Window, 750);
        var preview = layout.Window.FindControl<Grid>("PreviewPanel")!;
        var pane = layout.Window.FindControl<Border>("DirectoryPane")!;
        Assert.True(preview.IsVisible);
        Assert.InRange(layout.Pixels(layout.Content.Bounds.X + layout.Content.Bounds.Width), 0, layout.Pixels(layout.Body.Bounds.Width));
        Assert.InRange(layout.Pixels(preview.Bounds.Width), layout.Up(240), int.MaxValue);
        var bottom = preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout.Body)!.Value;
        Assert.Equal(layout.Pixels(pane.Bounds.Height), bottom.Y * layout.Window.RenderScaling, 8);
        Assert.InRange(layout.Pixels(bottom.Y), 0, layout.Pixels(layout.Body.Bounds.Height));
    }

    [AvaloniaFact]
    public void BodyPixelBoundaryUsesExactRatio()
    {
        using var layout = new PixelLayout(959.45, new(PreviewCollapsed: true));
        Assert.Equal(1060, layout.Pixels(layout.Body.Bounds.Width));
        Assert.Equal(3 * 1060 * 96 / (5 * 106), layout.Directory.MaxWidth);
        Assert.False(layout.Window.FindControl<Control>("NarrowPaneToolbar")!.IsVisible);
    }

    [AvaloniaTheory]
    [InlineData(17, 16, 781, 420, true, 830)]
    [InlineData(17, 16, 781, 420, false, 830)]
    [InlineData(7, 4, 1280, 330, true, 2240)]
    [InlineData(9, 8, 1280, 332, true, 1440)]
    [InlineData(2, 1, 1280, 330.25, true, 2560)]
    public void PreviewSharesBodyBottomEdgeAtFractionalRowHeights(
        int n, int d, int width, double preference, bool directoryVisible, int right)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(width, new(PreviewHeight: preference), n, d);
        var window = layout.Window;
        var pane = window.FindControl<Border>("DirectoryPane")!;
        var paneGrid = window.FindControl<Grid>("DirectoryPaneGrid")!;
        var preview = window.FindControl<Grid>("PreviewPanel")!;
        if (directoryVisible && !pane.IsVisible)
            Click(window, "DirectoryToggle");
        if (directoryVisible && !preview.IsVisible)
            Click(window, "PreviewToggle");
        layout.Layout();

        var content = layout.Content;
        var files = content.Children.OfType<DockPanel>().Single();
        Assert.Equal(directoryVisible, pane.IsVisible);
        // 窄屏收起整栏时预览随之不可见（它在左栏内部），本身仍保持展开。
        Assert.Equal(directoryVisible, preview.IsEffectivelyVisible);
        Assert.Equal(right, layout.Pixels(layout.Body.Bounds.Width));
        if (directoryVisible)
        {
            var splitter = window.FindControl<GridSplitter>("DirectorySplitter")!;
            var divider = window.FindControl<GridSplitter>("PreviewSplitter")!;
            Assert.True(divider.IsVisible);
            Assert.Equal(pane.Bounds.Right, splitter.Bounds.X, 8);
            Assert.Equal(splitter.Bounds.Right, content.Bounds.X, 8);
            Assert.Equal(0, preview.Bounds.X, 8);
            Assert.Equal(pane.Bounds.Width, preview.Bounds.Width, 8);
            var bottom = preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout.Body)!.Value;
            Assert.Equal(layout.Pixels(layout.Body.Bounds.Height), bottom.Y * window.RenderScaling, 8);
            Assert.Equal(layout.Pixels(pane.Bounds.Height), bottom.Y * window.RenderScaling, 8);
            Assert.Equal(layout.Pixels(paneGrid.RowDefinitions[3].ActualHeight), layout.Pixels(preview.Bounds.Height));
        }
        else
        {
            Assert.Equal(0, content.Bounds.X);
            Assert.Equal(0, content.ColumnDefinitions[1].ActualWidth);
        }

        Assert.Equal(0, files.Bounds.X);
        Assert.True(layout.Pixels(files.Bounds.Width) >= layout.Up(224));
        Assert.Equal(right, content.Bounds.Right * window.RenderScaling, 8);
    }

    [AvaloniaTheory]
    [InlineData(9, 8, 332, false)]
    [InlineData(9, 8, 332, true)]
    [InlineData(13, 8, 420, false)]
    [InlineData(13, 8, 420, true)]
    public async Task ClosingDuringPreviewTransitionPersistsRequest(int n, int d, double preference, bool opening)
    {
        using var reduced = new MotionOverride(true);
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        var settings = await store.LoadAsync(ct);
        BrowserDisplayOptions? closing = null;
        using (var layout = new PixelLayout(1280, new(PreviewCollapsed: opening, PreviewHeight: preference), n, d))
        {
            var window = layout.Window;
            var panel = window.FindControl<Grid>("PreviewPanel")!;
            var row = layout.PreviewRow;
            void CaptureOnHitChange(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property != InputElement.IsHitTestVisibleProperty || e.NewValue is not bool hit || hit != opening)
                    return;

                // 入场已分配行，退场尚未释放行。在同步信号内完成布局并取关闭快照。
                window.UpdateLayout();
                Assert.True(panel.IsVisible);
                Assert.NotEqual(preference - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
                Assert.Null(closing);
                closing = window.DisplayOptions;
            }

            panel.PropertyChanged += CaptureOnHitChange;
            try { Click(window, "PreviewToggle"); }
            finally { panel.PropertyChanged -= CaptureOnHitChange; }
        }

        Assert.NotNull(closing);
        Assert.Equal(!opening, closing.PreviewCollapsed);
        await store.SaveAsync(DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
            closing, null, null, settings.LogLevel), ct);
        var restored = DesktopSettings.GetBrowserDisplay(await new SettingsStore(root.Executable, root.User).LoadAsync(ct));
        Assert.Equal(preference, restored.PreviewHeight);
        using var restart = new PixelLayout(1280, restored, 7, 4);
        if (restored.PreviewCollapsed)
            Click(restart.Window, "PreviewToggle");
        restart.Layout();
        Assert.Equal((preference - BrowserWindow.PreviewTitleHeight) * 7 / 4, restart.Pixels(restart.PreviewRow.ActualHeight));
    }

    [AvaloniaFact]
    public async Task PreviouslyAlignedPreviewSettingRemainsTheRequestUntilDragged()
    {
        using var reduced = new MotionOverride(true);
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        const double legacy = 331.55555555555566;
        Directory.CreateDirectory(Path.GetDirectoryName(store.SettingsPath)!);
        await File.WriteAllTextAsync(store.SettingsPath,
            """{"schemaVersion":1,"windows":{"previewWidth":331.55555555555566}}""", ct);
        var settings = await store.LoadAsync(ct);
        using var layout = new PixelLayout(1280, DesktopSettings.GetBrowserDisplay(settings), 7, 4);
        var window = layout.Window;
        var row = layout.PreviewRow;
        Assert.Equal(413, layout.Pixels(row.ActualHeight));
        Assert.Equal(legacy, window.DisplayOptions.PreviewWidth);
        Assert.Equal(268, window.DisplayOptions.PreviewHeight);
        await store.SaveAsync(DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
            window.DisplayOptions, null, null, settings.LogLevel), ct);
        var saved = await new SettingsStore(root.Executable, root.User).LoadAsync(ct);
        Assert.Equal(legacy, saved.Windows.PreviewWidth);
        Assert.Equal(268, saved.Windows.PreviewHeight);

        var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
        var start = splitter.TranslatePoint(new Point(20, 2), window)!.Value;
        var end = start.WithY(start.Y - 40);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        var requested = ((BrowserPreviewRow)row).RequestedHeight.Value;
        Assert.True(requested > 268 + 20);
        Assert.Equal(requested, window.DisplayOptions.PreviewHeight);
        Assert.Equal(legacy, window.DisplayOptions.PreviewWidth);
        window.MouseUp(end, MouseButton.Left);
        Assert.Equal(requested, window.DisplayOptions.PreviewHeight);
    }

    [AvaloniaTheory]
    [InlineData(9, 8, 332, 7, 4, 525)]
    [InlineData(13, 8, 420, 7, 4, 679)]
    [InlineData(5, 4, 330, 7, 4, 521)]
    [InlineData(17, 16, 420, 7, 4, 679)]
    public async Task CollapsingPreviewPreservesLogicalPreferenceAcrossScaling(
        int n, int d, double preference, int targetN, int targetD, int expectedPixels)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1280, new(PreviewHeight: preference), n, d);
        var window = layout.Window;
        var preview = window.FindControl<Grid>("PreviewPanel")!;
        Assert.True(preview.IsVisible);

        Click(window, "PreviewToggle");
        layout.Layout();
        Assert.False(preview.IsVisible);
        Assert.Equal(preference, window.DisplayOptions.PreviewHeight);

        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        var settings = await store.LoadAsync(ct);
        var captured = DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
            window.DisplayOptions, null, null, settings.LogLevel);
        await store.SaveAsync(captured, ct);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
        double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
        var loaded = await new SettingsStore(root.Executable, root.User).LoadAsync(ct);
        var restored = DesktopSettings.GetBrowserDisplay(loaded);
        Assert.Equal(preference, captured.Windows.PreviewHeight);
        Assert.Equal(preference, saved);
        Assert.Equal(preference, loaded.Windows.PreviewHeight);
        Assert.Equal(preference, restored.PreviewHeight);

        using (var restart = new PixelLayout(1280, restored, targetN, targetD))
        {
            var reopened = restart.Window.FindControl<Grid>("PreviewPanel")!;
            Assert.False(reopened.IsVisible);
            Click(restart.Window, "PreviewToggle");
            restart.Layout();
            Assert.True(reopened.IsVisible);
            Assert.Equal(expectedPixels, restart.Pixels(reopened.Bounds.Height));
            Assert.Equal(expectedPixels, restart.Pixels(restart.PreviewRow.ActualHeight));
        }

        window.SetRenderScaling((double)targetN / targetD);
        layout.Layout();
        Assert.Equal(preference, window.DisplayOptions.PreviewHeight);
        Click(window, "PreviewToggle");
        layout.Layout();
        Assert.True(preview.IsVisible);
        Assert.Equal(expectedPixels, (int)Math.Round(preview.Bounds.Height * window.RenderScaling));
        Assert.Equal(expectedPixels, (int)Math.Round(layout.PreviewRow.ActualHeight * window.RenderScaling));
    }

    [AvaloniaFact]
    public void SettingsAndNarrowTransitionsPreservePreviewPreferenceAcrossScaling()
    {
        using var reduced = new MotionOverride(true);
        // D167：设置独占右栏，预览留在左栏底部，两者不再互斥；设置开关不得改写预览高度偏好。
        using (var layout = new PixelLayout(1280, new(PreviewHeight: 332), 9, 8))
        {
            var window = layout.Window;
            var preview = window.FindControl<Grid>("PreviewPanel")!;
            var settings = window.FindControl<Border>("SettingsPanel")!;
            Click(window, "SettingsToggle");
            layout.Layout();
            Assert.True(settings.IsVisible);
            Assert.True(preview.IsVisible);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);

            window.SetRenderScaling(7d / 4);
            layout.Layout();
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);

            Click(window, "SettingsToggle");
            layout.Layout();
            Assert.False(settings.IsVisible);
            Assert.True(preview.IsVisible);
            // D167：预览高 332 扣掉标题 32 后内容行 300，7/4 缩放下 525 像素。
            Assert.Equal(525, (int)Math.Round(preview.Bounds.Height * window.RenderScaling));
        }

        // D167：设置栏打开期间换屏，设置列从请求宽 252 按新比例重算（9/8 下 284 像素、7/4 下 441 像素），
        // 而不是把旧比例下已对齐的列声明再乘一遍新比例（252.44 × 7/4 = 441.78，落在半个物理像素上）。
        using (var layout = new PixelLayout(1280, new(PreviewHeight: 332), 9, 8))
        {
            var window = layout.Window;
            var settings = window.FindControl<Border>("SettingsPanel")!;
            var column = (BrowserSettingsColumn)layout.Content.ColumnDefinitions[1];
            Click(window, "SettingsToggle");
            layout.Layout();
            Assert.True(settings.IsVisible);
            Assert.Equal(252, column.RequestedWidth);
            Assert.Equal(284, Math.Round(column.Width.Value * window.RenderScaling, 6));
            Assert.Equal(284d / (9d / 8), column.Width.Value, 9);

            window.SetRenderScaling(7d / 4);
            layout.Layout();
            Assert.True(settings.IsVisible);
            Assert.Equal(252, column.RequestedWidth);
            Assert.Equal(441, Math.Round(column.Width.Value * window.RenderScaling, 6));
            Assert.Equal(Math.Ceiling(column.Width.Value * window.RenderScaling), column.Width.Value * window.RenderScaling);
        }

        using (var layout = new PixelLayout(1280, new(PreviewHeight: 332), 9, 8))
        {
            var window = layout.Window;
            var preview = window.FindControl<Grid>("PreviewPanel")!;
            window.Width = 800;
            layout.Layout();
            // D167：窄屏整栏（目录树 + 预览）随目录按钮收起，预览自身的展开状态与偏好都不变。
            Assert.False(preview.IsEffectivelyVisible);
            Assert.True(preview.IsVisible);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);

            window.SetRenderScaling(7d / 4);
            window.Width = 1280;
            layout.Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(525, (int)Math.Round(preview.Bounds.Height * window.RenderScaling));
        }
    }

    [AvaloniaFact]
    public void DraggingPreviewSplitterUpdatesRememberedHeightOnCollapse()
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1280, new(PreviewHeight: 332), 9, 8);
        var window = layout.Window;
        var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
        var preview = window.FindControl<Grid>("PreviewPanel")!;
        int initialPixels = layout.Pixels(preview.Bounds.Height);
        double delta = 0;
        splitter.DragDelta += (_, args) => delta += args.Vector.Y;

        var start = splitter.TranslatePoint(new Point(20, 2), window)!.Value;
        var end = start.WithY(start.Y - 40);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        layout.Layout();
        window.MouseUp(end, MouseButton.Left);
        layout.Layout();

        Assert.True(delta < -10, $"expected non-zero upward drag, got {delta}");
        int draggedPixels = layout.Pixels(preview.Bounds.Height);
        Assert.True(draggedPixels > initialPixels + 30, $"expected preview to grow from {initialPixels} px, got {draggedPixels} px");

        Click(window, "PreviewToggle");
        layout.Layout();
        Assert.False(preview.IsVisible);
        double remembered = window.DisplayOptions.PreviewHeight;
        Assert.True(remembered > 350, $"expected remembered height to track drag, got {remembered}");

        Click(window, "PreviewToggle");
        layout.Layout();
        Assert.True(preview.IsVisible);
        Assert.Equal(draggedPixels, layout.Pixels(preview.Bounds.Height));
        Assert.Equal(layout.Pixels(layout.Body.Bounds.Height),
            layout.Pixels(preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout.Body)!.Value.Y));
    }

    [AvaloniaTheory]
    [InlineData(13, 8, 420, 630, 2080)]
    [InlineData(13, 8, 332, 487, 2080)]
    [InlineData(21, 20, 350, 333, 1344)]
    [InlineData(25, 24, 372, 353, 1334)]
    [InlineData(27, 20, 290, 347, 1728)]
    [InlineData(97, 96, 336, 306, 1294)]
    [InlineData(97, 96, 240, 209, 1294)]
    public void ExactHalfPixelPreviewYieldsToTreeAndKeepsBottomEdge(
        int n, int d, double preference, int expectedPreviewPixels, int expectedBodyPixels)
    {
        // D167：预览行恰半像素时让给目录树；预览与主体共用右缘和下缘两条累计物理边界。
        // 内容行 = 请求高 − 标题（标题按像素向上取整），期望值取内容行 (preference − ceil(32·n/d))·n/d 恰为 x.5 的样本。
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1280, new(PreviewHeight: preference), n, d);
        var window = layout.Window;
        var content = layout.Content;
        var pane = window.FindControl<Border>("DirectoryPane")!;
        var paneGrid = window.FindControl<Grid>("DirectoryPaneGrid")!;
        var folders = window.FindControl<Control>("Folders")!;
        var divider = window.FindControl<GridSplitter>("PreviewSplitter")!;
        var preview = window.FindControl<Grid>("PreviewPanel")!;
        Assert.True(preview.IsVisible && divider.IsVisible);
        Assert.Equal(expectedBodyPixels, layout.Pixels(layout.Body.Bounds.Width));
        Assert.Equal(expectedBodyPixels, content.Bounds.Right * window.RenderScaling, 8);
        Assert.Equal(layout.Pixels(layout.Directory.ActualWidth), layout.Pixels(pane.Bounds.Width));
        Assert.Equal(0, preview.Bounds.X, 8);
        Assert.Equal(pane.Bounds.Width, preview.Bounds.Width, 8);
        // 目录树带 4 DIP 外边距，分隔条紧贴其下缘（按像素比较，边距本身也参与布局取整）；标题行（32）在分隔条与预览之间。
        Assert.Equal(layout.Pixels(folders.Bounds.Bottom) + layout.Pixels(folders.Margin.Bottom),
            layout.Pixels(divider.Bounds.Y));
        var title = window.FindControl<Button>("PreviewToggle")!;
        Assert.Equal(divider.Bounds.Bottom, title.Bounds.Y, 8);
        Assert.Equal(title.Bounds.Bottom, preview.Bounds.Y, 8);
        Assert.Equal(expectedPreviewPixels, layout.Pixels(preview.Bounds.Height));
        Assert.Equal(expectedPreviewPixels, layout.Pixels(paneGrid.RowDefinitions[3].ActualHeight));
        Assert.True(layout.Pixels(folders.Bounds.Height) >= layout.Up(96));
        int bodyHeight = layout.Pixels(layout.Body.Bounds.Height);
        Assert.Equal(bodyHeight, layout.Pixels(pane.Bounds.Height));
        var visual = preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout.Body)!.Value;
        Assert.Equal(bodyHeight, visual.Y * window.RenderScaling, 8);
    }

    [AvaloniaFact]
    public void ClosedContentStartsAtSplitterEndAt110Percent()
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1300, new(PreviewCollapsed: true), 11, 10);
        layout.Body.Width = 921.9 * 10 / 11;
        layout.Layout();
        layout.Expand(RightPane.Closed);
        layout.Directory.Width = new GridLength(502);
        layout.Layout();
        Assert.Equal(922, layout.Pixels(layout.Body.Bounds.Width));
        Assert.Equal(559, layout.Pixels(layout.Window.FindControl<GridSplitter>("DirectorySplitter")!.Bounds.Right));
        Assert.Equal(559, layout.Pixels(layout.Content.Bounds.X));
        Assert.Equal(922, layout.Pixels(layout.Content.Bounds.Right));
    }

    [AvaloniaTheory]
    [InlineData(888, 330)]
    [InlineData(1328, 640)]
    public void PreviewLayoutKeepsPanelsInsidePixelColumnsAt110Percent(int body, int directory)
    {
        using var reduced = new MotionOverride(true);
        using var layout = new PixelLayout(1300, new(), 11, 10);
        layout.Body.Width = (body - .1) * 10 / 11;
        layout.Layout();
        layout.Expand(RightPane.Preview);
        layout.Directory.Width = new GridLength(directory);
        layout.Layout();
        Assert.Equal(body, layout.Pixels(layout.Body.Bounds.Width));
        var preview = layout.Window.FindControl<Grid>("PreviewPanel")!;
        var pane = layout.Window.FindControl<Border>("DirectoryPane")!;
        Assert.Equal(layout.Pixels(layout.Directory.ActualWidth), layout.Pixels(pane.Bounds.Width));
        Assert.Equal(layout.Pixels(layout.PreviewRow.ActualHeight), layout.Pixels(preview.Bounds.Height));
        Assert.Equal(body, layout.Pixels(layout.Content.Bounds.X + layout.Content.Bounds.Width));
        Assert.Equal(layout.Pixels(layout.Body.Bounds.Height),
            layout.Pixels(preview.TranslatePoint(new Point(0, preview.Bounds.Height), layout.Body)!.Value.Y));
    }

    [AvaloniaFact]
    public void PixelSweepRejectsEveryMinimumViolation()
    {
        using var reduced = new MotionOverride(true);
        var failures = new List<string>();
        foreach (var state in Enum.GetValues<RightPane>())
        {
            using var layout = new PixelLayout(1300, new(PreviewCollapsed: state != RightPane.Preview));
            for (int b = layout.Up(780); b <= layout.Up(1280); b++)
            {
                layout.Body.Width = (b - .1) * 96 / 106;
                layout.Layout();
                layout.Expand(state);
                Assert.Equal(b, layout.Pixels(layout.Body.Bounds.Width));
                layout.Directory.Width = new GridLength(layout.Directory.MaxWidth);
                layout.Window.UpdateLayout();
                Assert.Equal(b, layout.Pixels(layout.Body.Bounds.Width));
                int files = layout.Pixels(layout.Content.ColumnDefinitions[0].ActualWidth);
                // 预览已迁到左栏底部：它的最小值按行高检查（恰半像素让给目录树，允许少 1 像素），
                // 右栏只剩设置列。
                int panel = state == RightPane.Preview
                    ? layout.Pixels(layout.PreviewRow.ActualHeight)
                    : layout.Pixels(layout.Content.ColumnDefinitions[1].ActualWidth);
                int minimum = state switch { RightPane.Preview => 192, RightPane.Settings => 252, _ => 0 };
                int floor = state == RightPane.Preview
                    ? (int)Math.Floor((minimum - BrowserWindow.PreviewTitleHeight) * layout.Window.RenderScaling)
                    : layout.Up(minimum);
                int right = layout.Pixels(layout.Content.Bounds.X + layout.Content.ColumnDefinitions.Sum(c => c.ActualWidth));
                if (files < layout.Up(224) || panel < floor || right > b)
                {
                    failures.Add($"{state} B={b} files={files} panel={panel} right={right}");
                    break;
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [AvaloniaTheory]
    [InlineData(780, RightPane.Closed, 468)]
    [InlineData(800, RightPane.Closed, 480)]
    [InlineData(900, RightPane.Closed, 540)]
    [InlineData(959, RightPane.Closed, 575)]
    [InlineData(960, RightPane.Closed, 576)]
    [InlineData(1003, RightPane.Closed, 601)]
    [InlineData(1067, RightPane.Closed, 640)]
    [InlineData(1115, RightPane.Closed, 640)]
    [InlineData(1116, RightPane.Closed, 640)]
    [InlineData(1190, RightPane.Closed, 640)]
    [InlineData(1280, RightPane.Closed, 640)]
    [InlineData(1600, RightPane.Closed, 640)]
    [InlineData(780, RightPane.Preview, 468)]
    [InlineData(800, RightPane.Preview, 480)]
    [InlineData(900, RightPane.Preview, 540)]
    [InlineData(959, RightPane.Preview, 575)]
    [InlineData(960, RightPane.Preview, 576)]
    [InlineData(1003, RightPane.Preview, 601)]
    [InlineData(1067, RightPane.Preview, 640)]
    [InlineData(1115, RightPane.Preview, 640)]
    [InlineData(1116, RightPane.Preview, 640)]
    [InlineData(1190, RightPane.Preview, 640)]
    [InlineData(1280, RightPane.Preview, 640)]
    [InlineData(1600, RightPane.Preview, 640)]
    [InlineData(2000, RightPane.Preview, 640)]
    [InlineData(780, RightPane.Settings, 298)]
    [InlineData(800, RightPane.Settings, 318)]
    [InlineData(900, RightPane.Settings, 418)]
    [InlineData(959, RightPane.Settings, 477)]
    [InlineData(960, RightPane.Settings, 478)]
    [InlineData(1003, RightPane.Settings, 521)]
    [InlineData(1067, RightPane.Settings, 585)]
    [InlineData(1115, RightPane.Settings, 633)]
    [InlineData(1116, RightPane.Settings, 634)]
    [InlineData(1190, RightPane.Settings, 640)]
    [InlineData(1280, RightPane.Settings, 640)]
    public void DirectoryWidthLimitFollowsTheBody(int width, RightPane state, int limit) =>
        CheckBody(width, state, limit, 1);

    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void DirectoryAndRightPaneFitAtFractionalScaling(double scaling)
    {
        foreach (int width in new[] { 780, 800, 900, 959, 960, 1003, 1067, 1115, 1116, 1190, 1280 })
            foreach (var state in Enum.GetValues<RightPane>())
                CheckBody(width, state, null, scaling);
    }

    private void CheckBody(int width, RightPane state, int? limit, double scaling)
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = width, DisplayOptions = new(PreviewCollapsed: state != RightPane.Preview) };
        try
        {
            browser.Show();
            browser.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();
            var body = browser.FindControl<Grid>("BrowserBody")!;
            var column = body.ColumnDefinitions[0];
            bool narrow = DpiBreakpoints.IsNarrow(body.Bounds.Width);
            if (narrow)
                Click(browser, "DirectoryToggle");
            if (state == RightPane.Preview && !browser.FindControl<Grid>("PreviewPanel")!.IsVisible)
                Click(browser, "PreviewToggle");
            if (state == RightPane.Settings)
                Click(browser, "SettingsToggle");
            Assert.Equal(width, Math.Round(body.Bounds.Width));
            Assert.Equal(128, column.MinWidth);
            Assert.Equal(208, column.ActualWidth);
            CheckGeometry(browser, state, state == RightPane.Preview);
            DragDirectory(browser, 750);
            CheckGeometry(browser, state, state == RightPane.Preview);
            if (limit is int expected)
            {
                Assert.Equal(expected, column.MaxWidth);
                Assert.Equal(expected, column.ActualWidth);
                if (state == RightPane.Preview)
                    // D167：预览在左栏底部横向铺满目录栏，不再从文件区扣减横向预算。
                    Assert.Equal(expected, browser.FindControl<Grid>("PreviewPanel")!.Bounds.Width, 8);
            }
            else
                Assert.Equal(column.MaxWidth, Math.Round(column.ActualWidth));
            DragDirectory(browser, 60);
            Assert.Equal(128, column.ActualWidth);
        }
        finally
        {
            browser.Close();
        }
    }

    // previewExpanded 来自各用例自己的输入（DisplayOptions 或点击过的开关），不取产品内部的展开标志。
    private void CheckGeometry(BrowserWindow browser, RightPane state, bool previewExpanded)
    {
        var body = browser.FindControl<Grid>("BrowserBody")!;
        var content = browser.FindControl<Grid>("ContentGrid")!;
        var preview = browser.FindControl<Grid>("PreviewPanel")!;
        var settings = browser.FindControl<Border>("SettingsPanel")!;
        // D167：预览在左栏底部，显隐只由测试输入决定，设置栏独占右栏，两者不再互斥。
        Assert.Equal(previewExpanded, preview.IsVisible);
        Assert.Equal(state == RightPane.Settings, settings.IsVisible);
        // 右缘只由右栏（设置）或文件区决定；预览在左栏底部，检查它的右缘贴齐目录栏、下缘贴齐行。
        Control panel = state == RightPane.Settings ? settings : content;
        double right = panel.TranslatePoint(new Point(panel.Bounds.Width, 0), body)!.Value.X;
        double files = content.ColumnDefinitions[0].ActualWidth;
        var directory = body.ColumnDefinitions[0];
        output.WriteLine($"scale={browser.RenderScaling} body={body.Bounds.Width} state={state} limit={directory.MaxWidth} directory={directory.ActualWidth} files={files} panel={panel.Bounds.Width} right={right}");
        Assert.True(Math.Round(right, 8) <= Math.Round(body.Bounds.Width, 8), $"{state} 右缘 {right} 超出主体宽度 {body.Bounds.Width}");
        Assert.True(Math.Round(files, 8) >= 224);
        if (settings.IsVisible)
        {
            Assert.Equal(settings.Width, settings.Bounds.Width);
            // 设置栏是最后一列：右缘就是主体右缘（物理像素上取整后相等，不留 1e-8 的放行量）。
            Assert.Equal(Math.Round(body.Bounds.Width * browser.RenderScaling), Math.Round(right * browser.RenderScaling));
        }
        if (preview.IsVisible)
        {
            // D167：请求高（缺省 268，范围 192–520）按标题 + 内容合计校验；纵向预算只会夹小，不会放大。
            var rows = browser.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions;
            double title = rows[2].ActualHeight;
            double total = title + rows[3].ActualHeight;
            Assert.True(title > 0, $"预览标题行高 {title}");
            Assert.InRange(Math.Round(total, 8), WindowGroupSettings.MinPreviewHeight, WindowGroupSettings.DefaultPreviewHeight);
            Assert.Equal(rows[3].ActualHeight, preview.Bounds.Height, 8);
            double previewRight = preview.TranslatePoint(new Point(preview.Bounds.Width, 0), body)!.Value.X;
            Assert.Equal(Math.Round(directory.ActualWidth * browser.RenderScaling), Math.Round(previewRight * browser.RenderScaling));
            double bottom = preview.TranslatePoint(new Point(0, preview.Bounds.Height), body)!.Value.Y;
            Assert.True(Math.Round(bottom, 8) <= Math.Round(body.Bounds.Height, 8), $"{state} 下缘 {bottom} 超出主体高度 {body.Bounds.Height}");
        }
    }

    private static void Click(BrowserWindow browser, string name)
    {
        browser.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        browser.UpdateLayout();
    }

    // 减少动画下显隐同步完成：通过属性变更信号确认关闭→隐藏→放宽上限的阶段顺序，不依赖真实动画时钟。
    // D167：预览在左栏底部，不占横向预算，展开前后目录上限不变；只有设置栏占位并触发放宽阶段。
    [AvaloniaTheory]
    [InlineData(959, 575, 477)]
    [InlineData(960, 576, 478)]
    [InlineData(1003, 601, 521)]
    public void SidebarChangesClampImmediatelyAndRestorePreferenceAfterSettingsClose(int width, int closed, int settings)
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = width, DisplayOptions = new(PreviewCollapsed: true) };
        try
        {
            browser.Show();
            bool narrow = DpiBreakpoints.IsNarrow(width);
            if (narrow)
                Click(browser, "DirectoryToggle");
            DragDirectory(browser, 750);
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            Assert.Equal(closed, column.ActualWidth);
            const string toggle = "PreviewToggle";
            var previewPanel = browser.FindControl<Grid>("PreviewPanel")!;
            Click(browser, toggle);
            Assert.True(previewPanel.IsVisible);
            Assert.Equal(closed, column.MaxWidth);
            Assert.Equal(closed, column.ActualWidth);
            var panel = browser.FindControl<Border>("SettingsPanel")!;
            Click(browser, "SettingsToggle");
            Assert.Equal(settings, column.MaxWidth);
            Assert.Equal(settings, column.ActualWidth);
            // 减少动画下选项面板不挂过渡，展开终态同步到达。
            Assert.True(panel.IsVisible);
            Assert.Null(panel.Transitions);
            Assert.Equal(1, panel.Opacity);
            CheckGeometry(browser, RightPane.Settings, previewExpanded: true);
            panel.InvalidateMeasure();
            browser.UpdateLayout();
            CheckGeometry(browser, RightPane.Settings, previewExpanded: true);

            var settingsCloseStages = new List<string>();
            void OnSettingsChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == InputElement.IsHitTestVisibleProperty && e.NewValue is false)
                {
                    Assert.True(panel.IsVisible);
                    Assert.Equal(settings, column.MaxWidth);
                    settingsCloseStages.Add("settings-closing");
                }
                else if (e.Property == Visual.IsVisibleProperty && e.NewValue is false)
                {
                    Assert.Equal(settings, column.MaxWidth);
                    settingsCloseStages.Add("settings-hidden");
                }
            }
            void OnSettingsLimitChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == ColumnDefinition.MaxWidthProperty && e.NewValue is double value && value == closed)
                {
                    Assert.False(panel.IsVisible);
                    Assert.True(previewPanel.IsVisible);
                    Assert.Equal(settings, column.Width.Value);
                    settingsCloseStages.Add("limit-closed");
                }
            }

            panel.PropertyChanged += OnSettingsChanged;
            column.PropertyChanged += OnSettingsLimitChanged;
            try
            {
                Click(browser, "SettingsToggle");
            }
            finally
            {
                panel.PropertyChanged -= OnSettingsChanged;
                column.PropertyChanged -= OnSettingsLimitChanged;
            }
            Assert.Equal(["settings-closing", "settings-hidden", "limit-closed"], settingsCloseStages);
            browser.UpdateLayout();
            CheckGeometry(browser, RightPane.Preview, previewExpanded: true);
            Assert.Equal(closed, column.MaxWidth);
            Assert.Equal(closed, column.ActualWidth);

            var previewCloseStages = new List<string>();
            int limitChanges = 0;
            void OnPreviewLimitChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == ColumnDefinition.MaxWidthProperty)
                {
                    Assert.Equal(closed, e.NewValue);
                    limitChanges++;
                }
            }
            void OnPreviewChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == InputElement.IsHitTestVisibleProperty && e.NewValue is false)
                {
                    Assert.True(previewPanel.IsVisible);
                    Assert.Equal(closed, column.MaxWidth);
                    previewCloseStages.Add("preview-closing");
                }
                else if (e.Property == Visual.IsVisibleProperty && e.NewValue is false)
                {
                    // 预览不占横向预算：收起前后目录上限与目录宽度都不变，也没有放宽阶段。
                    Assert.Equal(closed, column.MaxWidth);
                    previewCloseStages.Add("preview-hidden");
                }
            }
            column.PropertyChanged += OnPreviewLimitChanged;
            previewPanel.PropertyChanged += OnPreviewChanged;
            try
            {
                Click(browser, toggle);
            }
            finally
            {
                previewPanel.PropertyChanged -= OnPreviewChanged;
                column.PropertyChanged -= OnPreviewLimitChanged;
            }
            Assert.Equal(["preview-closing", "preview-hidden"], previewCloseStages);
            Assert.Equal(0, limitChanges);
            Dispatcher.UIThread.RunJobs();
            browser.UpdateLayout();
            Assert.Equal(closed, column.MaxWidth);
            Assert.Equal(closed, column.ActualWidth);
            Assert.Equal(closed, browser.DisplayOptions.DirectoryWidth);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(RightPane.Preview, 576, 575)]
    [InlineData(RightPane.Settings, 478, 477)]
    public void CrossingBreakpointPreservesHiddenDirectoryWidth(RightPane state, int wide, int narrow)
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 960 };
        try
        {
            browser.Show();
            if (state == RightPane.Settings)
                Click(browser, "SettingsToggle");
            DragDirectory(browser, 750);
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            Assert.Equal(wide, column.ActualWidth);
            browser.Width = 959;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, column.ActualWidth);
            Assert.Equal(wide, browser.DisplayOptions.DirectoryWidth);
            Click(browser, "DirectoryToggle");
            Assert.Equal(narrow, column.MaxWidth);
            Assert.Equal(narrow, column.ActualWidth);
            CheckGeometry(browser, state, previewExpanded: true);
            browser.Width = 960;
            Dispatcher.UIThread.RunJobs();
            // 74 号设计：窄窗临时展开不覆盖宽窗偏好，回到宽窗后恢复原宽（普通宽窗调整仍沿用 D132）。
            Assert.Equal(wide, column.MaxWidth);
            Assert.Equal(wide, column.ActualWidth);
            Assert.Equal(wide, browser.DisplayOptions.DirectoryWidth);
            CheckGeometry(browser, state, previewExpanded: true);
        }
        finally
        {
            browser.Close();
        }
    }

    // 减少动画下收起在同一次同步调用内依次发出：IsHitTestVisible=false（已进入收起但尚未释放槽位）→
    // IsVisible=false（面板隐藏）→ 目录上限放宽到 released（设置）或左栏预览行归 0（预览）。
    // 在第一个信号处收窄窗口并同步排版，直接验证收起占位释放前仍预留空间，释放后恢复目录偏好。
    // D167：预览在左栏底部不占列，收起时目录上限始终等于 released，释放信号改为预览行归 0。
    [AvaloniaTheory]
    [InlineData(960, RightPane.Preview, 576, 576)]
    [InlineData(1003, RightPane.Preview, 601, 601)]
    [InlineData(960, RightPane.Settings, 478, 576)]
    [InlineData(1003, RightPane.Settings, 521, 601)]
    public void ClosingPaneReservesSpaceUntilItsColumnIsReleased(int width, RightPane state, int limit, int released)
    {
        using var reduced = new MotionOverride(true);
        bool settings = state == RightPane.Settings;
        var browser = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewCollapsed: settings) };
        try
        {
            browser.Show();
            var body = browser.FindControl<Grid>("BrowserBody")!;
            var column = body.ColumnDefinitions[0];
            var content = browser.FindControl<Grid>("ContentGrid")!;
            var panel = browser.FindControl<Control>(settings ? "SettingsPanel" : "PreviewPanel")!;
            if (settings)
                Click(browser, "SettingsToggle");
            Assert.True(panel.IsVisible);
            Assert.True(panel.IsHitTestVisible);
            Assert.Equal(1, panel.Opacity);
            DragDirectory(browser, 750);
            Assert.Equal(640, column.ActualWidth);

            var stages = new List<string>();
            void OnPanelChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == InputElement.IsHitTestVisibleProperty && e.NewValue is false)
                {
                    // 收起已开始（逻辑目标已清空），但列尚未释放：此时收窄窗口仍须按右栏占位限制目录。
                    Assert.True(panel.IsVisible);
                    browser.Width = width;
                    Dispatcher.UIThread.RunJobs();
                    browser.UpdateLayout();
                    // 子面板自己的右缘：设置栏 = 文件区网格左缘 + 面板右缘；预览在左栏底部，右缘贴齐目录栏（按物理像素核对）。
                    double right = settings ? content.Bounds.X + panel.Bounds.Right
                        : panel.TranslatePoint(new Point(panel.Bounds.Width, 0), body)!.Value.X;
                    output.WriteLine($"closing={state} body={body.Bounds.Width} limit={column.MaxWidth} directory={column.ActualWidth} opacity={panel.Opacity} panelRight={right}");
                    Assert.True(panel.IsVisible);
                    Assert.Equal(width, body.Bounds.Width);
                    Assert.True(right <= body.Bounds.Width);
                    if (!settings)
                        Assert.Equal(Math.Round(column.ActualWidth * browser.RenderScaling), Math.Round(right * browser.RenderScaling));
                    Assert.True(content.ColumnDefinitions[0].ActualWidth >= 224);
                    Assert.Equal(limit, column.MaxWidth);
                    Assert.Equal(limit, column.ActualWidth);
                    if (!settings)
                    {
                        // 预览收起中仍占行：下缘不得越出主体，行高尚未释放。
                        var preview = (Grid)panel;
                        double bottom = preview.TranslatePoint(new Point(0, preview.Bounds.Height), body)!.Value.Y;
                        Assert.True(Math.Round(bottom, 8) <= Math.Round(body.Bounds.Height, 8), $"预览下缘 {bottom} 超出主体 {body.Bounds.Height}");
                        Assert.Equal(preview.Bounds.Height, browser.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3].ActualHeight, 8);
                    }

                    stages.Add("closing-reserved");
                }
                else if (e.Property == Visual.IsVisibleProperty && e.NewValue is false)
                {
                    Assert.Equal(limit, column.MaxWidth);
                    Assert.Equal(limit, column.ActualWidth);
                    stages.Add("panel-hidden");
                }
            }
            var previewRow = browser.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];
            void OnColumnChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (settings && e.Property == ColumnDefinition.MaxWidthProperty && e.NewValue is double value && value == released)
                {
                    Assert.False(panel.IsVisible);
                    Assert.Equal(limit, column.Width.Value);
                    stages.Add("limit-released");
                }
            }

            // 预览不占列：收起的释放信号是左栏预览行归 0，且必须发生在表面隐藏之后。
            void OnRowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == RowDefinition.HeightProperty && e.NewValue is GridLength { IsAbsolute: true, Value: 0 })
                {
                    Assert.False(panel.IsVisible);
                    stages.Add("row-released");
                }
            }

            panel.PropertyChanged += OnPanelChanged;
            column.PropertyChanged += OnColumnChanged;
            previewRow.PropertyChanged += OnRowChanged;
            try
            {
                Click(browser, settings ? "SettingsToggle" : "PreviewToggle");
            }
            finally
            {
                panel.PropertyChanged -= OnPanelChanged;
                column.PropertyChanged -= OnColumnChanged;
                previewRow.PropertyChanged -= OnRowChanged;
            }

            Assert.Equal(settings
                ? ["closing-reserved", "panel-hidden", "limit-released"]
                : ["closing-reserved", "panel-hidden", "row-released"], stages);
            Dispatcher.UIThread.RunJobs();
            browser.UpdateLayout();
            Assert.False(panel.IsVisible);
            if (settings)
                Assert.Equal(0, content.ColumnDefinitions[1].ActualWidth);
            else
                Assert.Equal(0, browser.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3].ActualHeight);
            Assert.Equal(released, column.MaxWidth);
            // 74 号设计：设置关闭释放占位后，由设置造成的临时夹紧恢复到宽窗上限约束下的偏好值（普通宽窗调整仍沿用 D132）。
            Assert.Equal(released, column.ActualWidth);
            Assert.Equal(released, browser.DisplayOptions.DirectoryWidth);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void DirectoryLimitTracksSplitterResourcesAndAutoWidth()
    {
        // 减少动画：设置栏同步到位，几何检查不受滑入过渡的渲染偏移影响。
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 960 };
        try
        {
            browser.Show();
            DragDirectory(browser, 750);
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            browser.Resources["SplitterHitSize"] = 10d;
            browser.UpdateLayout();
            CheckGeometry(browser, RightPane.Preview, previewExpanded: true);
            // D167：预览不再占横向空间，上限由 60% 规则决定，分隔条加宽不改变上限。
            Assert.Equal(576, column.MaxWidth);
            var content = browser.FindControl<Grid>("ContentGrid")!;
            var preview = browser.FindControl<Grid>("PreviewPanel")!;
            Assert.Equal(column.ActualWidth, preview.Bounds.Width, 8);
            Assert.Equal(960, content.Bounds.X + content.Bounds.Width);
            // 设置栏占位后剩余预算成为上限：分隔条资源加宽必须计入，预览分隔条不计入。
            Click(browser, "SettingsToggle");
            CheckGeometry(browser, RightPane.Settings, previewExpanded: true);
            Assert.Equal(960 - 10 - 224 - 252, column.MaxWidth);
            foreach (string name in new[] { "DirectorySplitter", "PreviewSplitter" })
                browser.FindControl<GridSplitter>(name)!.Width = double.NaN;
            browser.Width++;
            Dispatcher.UIThread.RunJobs();
            browser.UpdateLayout();
            Assert.True(double.IsFinite(column.MaxWidth));
            CheckGeometry(browser, RightPane.Settings, previewExpanded: true);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void DisplayOptionsApplyDirectoryWidthAgainstTheNewPreviewState()
    {
        var browser = new BrowserWindow { Width = 960 };
        try
        {
            browser.Show();
            browser.DisplayOptions = browser.DisplayOptions with { PreviewCollapsed = true, DirectoryWidth = 550 };
            browser.UpdateLayout();
            CheckGeometry(browser, RightPane.Closed, previewExpanded: false);
            Assert.Equal(550, browser.DisplayOptions.DirectoryWidth);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void ClosingSettingsRestoresDirectoryWidthWithPreview()
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 960, DisplayOptions = new(PreviewCollapsed: true) };
        try
        {
            browser.Show();
            DragDirectory(browser, 750);
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            var toggle = browser.FindControl<Button>("SettingsToggle")!;
            Assert.Equal(576, column.ActualWidth);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browser.UpdateLayout();
            Assert.Equal(478, column.ActualWidth);
            Assert.Equal(252, browser.FindControl<Border>("SettingsPanel")!.Bounds.Width);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browser.UpdateLayout();
            Assert.Equal(576, column.MaxWidth);
            // 74 号设计：关闭设置释放占位后恢复宽窗偏好 576，临时夹紧不覆写偏好。
            Assert.Equal(576, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            Assert.True(browser.FindControl<Grid>("ContentGrid")!.ColumnDefinitions[0].ActualWidth >= 224);
        }
        finally
        {
            browser.Close();
        }
    }

    // D167：预览迁到左栏底部后不再扣减横向预算，展开预览既不改目录上限也不夹目录宽度；
    // 预览横向铺满目录栏，右栏设置与预览可以同时打开。
    [AvaloniaFact]
    public void OpeningPreviewKeepsDirectoryLimitAndSharesThePaneWithSettings()
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 960, DisplayOptions = new(PreviewCollapsed: true) };
        try
        {
            browser.Show();
            DragDirectory(browser, 750);
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            var preview = browser.FindControl<Grid>("PreviewPanel")!;
            Assert.False(preview.IsVisible);
            Click(browser, "PreviewToggle");
            Assert.True(preview.IsVisible);
            Assert.Equal(576, column.MaxWidth);
            Assert.Equal(576, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            Assert.Equal(576, preview.Bounds.Width, 8);
            Click(browser, "SettingsToggle");
            browser.UpdateLayout();
            Assert.True(preview.IsVisible);
            Assert.True(browser.FindControl<Border>("SettingsPanel")!.IsVisible);
            Assert.Equal(478, column.MaxWidth);
            Assert.Equal(478, column.ActualWidth);
            Assert.Equal(478, preview.Bounds.Width, 8);
            Click(browser, "SettingsToggle");
            browser.UpdateLayout();
            Assert.Equal(576, column.MaxWidth);
            // 74 号设计：关闭设置释放占位后恢复宽窗偏好 576，临时夹紧不覆写偏好。
            Assert.Equal(576, column.ActualWidth);
            Click(browser, "PreviewToggle");
            browser.UpdateLayout();
            Assert.False(preview.IsVisible);
            Assert.Equal(576, column.MaxWidth);
            Assert.Equal(576, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 500, 500)]
    [InlineData(960, 750, 576)]
    [InlineData(960, 750, 576, 1280)]
    public async Task DirectoryWidthSurvivesDraggingCaptureAndRestart(int width, int drag, int expected, int? restartWidth = null)
    {
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        var settings = await store.LoadAsync(ct);
        var browser = new BrowserWindow { Width = width, DisplayOptions = DesktopSettings.GetBrowserDisplay(settings) };
        try
        {
            browser.Show();
            DragDirectory(browser, drag);
            Assert.Equal(expected, browser.FindControl<Border>("DirectoryPane")!.Bounds.Width);
            var captured = DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
                browser.DisplayOptions, null, null, settings.LogLevel);
            await store.SaveAsync(captured, ct);
        }
        finally
        {
            browser.Close();
        }
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
        Assert.Equal(expected, json.RootElement.GetProperty("windows").GetProperty("directoryWidth").GetDouble());
        var loaded = await new SettingsStore(root.Executable, root.User).LoadAsync(ct);
        var restored = new BrowserWindow { Width = restartWidth ?? width, DisplayOptions = DesktopSettings.GetBrowserDisplay(loaded) };
        try
        {
            restored.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, restored.FindControl<Border>("DirectoryPane")!.Bounds.Width);
        }
        finally
        {
            restored.Close();
        }
    }

    [AvaloniaFact]
    public void DirectoryWidthRemembersClampingAndOnlyCountsAnOpenNarrowPane()
    {
        var browser = new BrowserWindow();
        try
        {
            browser.Show();
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            var toggle = browser.FindControl<Button>("DirectoryToggle")!;
            DragDirectory(browser, 630);
            Resize(960);
            Assert.Equal(576, column.ActualWidth);
            Resize(1280);
            Assert.Equal(576, column.ActualWidth);
            Resize(800);
            Assert.Equal(0, column.ActualWidth);
            Assert.Equal(480, column.MaxWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            Toggle();
            Assert.Equal(480, column.ActualWidth);
            // 74 号设计：窄窗临时展开只夹紧可见列宽，不覆写宽窗偏好 576；后续显式拖动仍更新偏好。
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            DragDirectory(browser, 405);
            Toggle();
            Resize(780);
            Assert.Equal(405, browser.DisplayOptions.DirectoryWidth);
            Toggle();
            Assert.Equal(405, column.ActualWidth);
            DragDirectory(browser, 600);
            Assert.Equal(468, column.ActualWidth);
            Resize(1100);
            Assert.Equal(468, column.ActualWidth);
            // D167：预览不再占横向预算，上限只受主体 60%（660）与设置键上限 640 约束。
            Assert.Equal(640, column.MaxWidth);

            void Resize(double width)
            {
                browser.Width = width;
                Dispatcher.UIThread.RunJobs();
                browser.UpdateLayout();
            }

            void Toggle()
            {
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                browser.UpdateLayout();
            }
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void NarrowTemporaryExpandDoesNotOverwriteWideDirectoryPreference()
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow();
        try
        {
            browser.Show();
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            var toggle = browser.FindControl<Button>("DirectoryToggle")!;
            DragDirectory(browser, 576);
            Assert.Equal(576, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            // 缩到窄窗（800）并临时展开左栏（上限 480），视觉列宽被夹紧，但不得覆盖宽窗偏好 576。
            Resize(800);
            Assert.Equal(0, column.ActualWidth);
            Assert.Equal(480, column.MaxWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            Toggle();
            Assert.Equal(480, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            Toggle();
            Resize(1280);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            Assert.Equal(576, column.ActualWidth);

            void Resize(double width)
            {
                browser.Width = width;
                Dispatcher.UIThread.RunJobs();
                browser.UpdateLayout();
            }

            void Toggle()
            {
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                browser.UpdateLayout();
            }
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void OpeningSettingsClampDoesNotOverwriteWideDirectoryPreference()
    {
        using var reduced = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 1280, Height = 720 };
        using var model = new MainViewModel();
        var settings = new SettingsPanel { DataContext = model };
        browser.ConfigureSettings(settings, model);
        try
        {
            browser.Show();
            var column = browser.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            DragDirectory(browser, 576);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            // 960 宽布局下设置关闭上限为 576；打开 252 宽设置后余量仅 960-6-224-252 = 478。
            Resize(960);
            Assert.Equal(576, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            Click(browser, "SettingsToggle");
            Dispatcher.UIThread.RunJobs();
            browser.UpdateLayout();
            Assert.True(settings.IsEffectivelyVisible);
            Assert.Equal(478, column.ActualWidth);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            // 触发布局刷新（模拟读取列宽回写）时仍不得把夹紧值写回偏好。
            Resize(962);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);

            Click(browser, "SettingsToggle");
            Dispatcher.UIThread.RunJobs();
            browser.UpdateLayout();
            Assert.False(settings.IsEffectivelyVisible);
            Assert.Equal(576, browser.DisplayOptions.DirectoryWidth);
            Assert.Equal(576, column.ActualWidth);

            void Resize(double width)
            {
                browser.Width = width;
                Dispatcher.UIThread.RunJobs();
                browser.UpdateLayout();
            }
        }
        finally
        {
            browser.Close();
        }
    }

    internal static void DragDirectory(BrowserWindow browser, double width)
    {
        Dispatcher.UIThread.RunJobs();
        browser.UpdateLayout();
        var splitter = browser.FindControl<GridSplitter>("DirectorySplitter")!;
        var start = splitter.TranslatePoint(new Point(2, 20), browser)!.Value;
        var end = start.WithX(width + 2);
        browser.MouseMove(start);
        browser.MouseDown(start, MouseButton.Left);
        browser.MouseMove(end, RawInputModifiers.LeftMouseButton);
        browser.UpdateLayout();
        browser.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        browser.UpdateLayout();
    }

    [AvaloniaFact]
    public async Task ThumbnailButtonCyclesWithStableBoundsAndPersistsItImmediately()
    {
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        await using var logs = new FileEditorDiagnosticsSink(root.Executable, root.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, logs, await store.LoadAsync(ct), "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            desktop.Browser.UpdateLayout();
            var button = desktop.Browser.FindControl<Button>("ThumbnailSize")!;
            var bounds = button.Bounds;
            var icons = new HashSet<StreamGeometry>();
            Assert.Null(desktop.Browser.FindControl<TextBlock>("CurrentFolderName"));

            Verify(BrowserThumbnailSize.Medium, Strings.Browser_ThumbnailMedium);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify(BrowserThumbnailSize.Large, Strings.Browser_ThumbnailLarge);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify(BrowserThumbnailSize.Small, Strings.Browser_ThumbnailSmall);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify(BrowserThumbnailSize.Medium, Strings.Browser_ThumbnailMedium);
            Assert.Equal(3, icons.Count);

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AppSettings saved;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            do
            {
                await Task.Delay(20, timeout.Token);
                var freshStore = new SettingsStore(root.Executable, root.User);
                saved = await freshStore.LoadAsync(timeout.Token);
            }
            while (saved.Browser.ThumbnailSize != BrowserThumbnailSize.Large);

            Assert.Equal((int)BrowserThumbnailSize.Large, DesktopSettings.GetBrowserDisplay(saved).ThumbnailSize);

            void Verify(BrowserThumbnailSize size, string label)
            {
                desktop.Browser.UpdateLayout();
                Assert.Equal(bounds, button.Bounds);
                Assert.Equal((int)size, desktop.Browser.DisplayOptions.ThumbnailSize);
                string hint = string.Format(Strings.Browser_ThumbnailCycleHint, label);
                Assert.Equal(hint, ToolTip.GetTip(button));
                Assert.Equal(hint, AutomationProperties.GetName(button));
                icons.Add(Assert.IsType<StreamGeometry>(Assert.IsType<AppIcon>(button.Content).Data));
            }
        }
        finally
        {
            await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
            await run.WaitAsync(ct);
        }
    }

    [AvaloniaFact]
    public async Task LogLevelRowSelectsAllThreeValuesAndSettingsReloadsThem()
    {
        using var root = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(root.Executable, root.User);
        var row = new LogLevelSettingRow();
        var picker = row.FindControl<ComboBox>("LevelPicker")!;
        Assert.Equal(EditorLogLevel.Error, (await store.LoadAsync(ct)).LogLevel);
        Assert.Equal(0, picker.SelectedIndex);
        row.LogLevel = EditorLogLevel.Debug;
        Assert.Equal(2, picker.SelectedIndex);
        for (int index = 0; index < picker.Items.Count; index++)
        {
            picker.SelectedIndex = index;
            Assert.Equal((EditorLogLevel)index, row.LogLevel);
            await store.SaveAsync(new AppSettings { LogLevel = row.LogLevel }, ct);
            Assert.Equal(row.LogLevel, (await store.LoadAsync(ct)).LogLevel);
        }
    }
}
