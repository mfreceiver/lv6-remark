using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>覆盖验收矩阵 01–27（含 01/04 的 25/24 420 对照、动画退场两态及跨比例坐标对照）；73 号提案后横向语义等价迁移为纵向。</summary>
public sealed class PreviewHeightDragRegressionTests(ITestOutputHelper output)
{
    private static readonly MethodInfo HeadlessMouseUpMethod =
        typeof(HeadlessWindowExtensions).Assembly
            .GetType("Avalonia.Headless.IHeadlessWindow", throwOnError: true)!
            .GetMethod("MouseUp", [typeof(Point), typeof(MouseButton), typeof(RawInputModifiers)])!;

    private static BrowserPreviewRow PreviewRow(BrowserWindow window) =>
        (BrowserPreviewRow)window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];

    // 水平分隔条内部的一点（分隔条高 6），换算到窗口坐标作为起拖点。
    private static Point SplitterHit(GridSplitter splitter, BrowserWindow window) =>
        splitter.TranslatePoint(new Point(24, 2), window)!.Value;

    [AvaloniaTheory]
    [InlineData("escape", 9, 8, 332)]
    [InlineData("escape", 25, 24, 420)]
    [InlineData("release", 9, 8, 332)]
    [InlineData("capture-loss", 9, 8, 332)]
    [InlineData("focus-loss", 9, 8, 332)]
    [InlineData("focus-loss", 25, 24, 420)]
    [InlineData("deactivate-activate-other", 9, 8, 332)]
    [InlineData("deactivate-notification", 9, 8, 332)]
    [InlineData("outside-release", 9, 8, 332)]
    [InlineData("right-first-up", 9, 8, 332)]
    [InlineData("middle-first-up", 9, 8, 332)]
    [InlineData("collapse", 9, 8, 332)]
    [InlineData("narrow", 9, 8, 332)]
    [InlineData("options", 9, 8, 332)]
    [InlineData("close-held", 9, 8, 332)]
    [InlineData("tab", 9, 8, 332)]
    [InlineData("capture-then-tab", 9, 8, 332)]
    [InlineData("capture-then-collapse", 9, 8, 332)]
    [InlineData("dpi-then-release", 9, 8, 332)]
    [InlineData("dpi-then-escape", 9, 8, 332)]
    [InlineData("dpi-then-move", 9, 8, 332)]
    [InlineData("animated-collapse", 9, 8, 332)]
    [InlineData("right-left-up-first", 9, 8, 332)]
    [InlineData("left-click", 9, 8, 332)]
    [InlineData("horizontal-only", 9, 8, 332)]
    [InlineData("horizontal-only-budget", 1, 1, 420)]
    [InlineData("horizontal-only-dpi", 9, 8, 332)]
    [InlineData("horizontal-only-capture-loss", 9, 8, 332)]
    [InlineData("horizontal-only-close-held", 9, 8, 332)]
    public async Task EndThroughDesktop(string action, int scaleN, int scaleD, double prior)
    {
        using var motion = new MotionOverride(action != "animated-collapse");
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        bool budgetCase = action == "horizontal-only-budget";
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = prior },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        var window = desktop.Browser;
        var other = new Window();
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            // 纵向预算：主体放不下 420 时夹到预算（460 高的窗口主体 384，预算 266，含 32 标题；内容行 234）。
            window.Width = 1280;
            if (budgetCase)
                window.Height = 460;
            window.SetRenderScaling((double)scaleN / scaleD);
            Flush(window);

            var row = PreviewRow(window);
            var panel = window.FindControl<Grid>("PreviewPanel")!;
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            bool pressedOnly = action == "left-click" || action.StartsWith("horizontal-only", StringComparison.Ordinal);
            bool closeHeld = action is "close-held" or "horizontal-only-close-held";
            var events = new List<string>();
            IPointer? pointer = null;
            splitter.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer,
                handledEventsToo: true);
            splitter.DragStarted += (_, _) => events.Add("start");
            splitter.DragCompleted += (_, _) => events.Add("completed");
            splitter.LostFocus += (_, _) => events.Add("focus-lost");
            window.Deactivated += (_, _) => events.Add("deactivated");
            window.ScalingChanged += (_, _) => events.Add("dpi");

            var origin = SplitterHit(splitter, window);
            var end = origin.WithY(origin.Y + 25);
            double actualBefore = row.ActualHeight;
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            if (budgetCase)
            {
                Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, actualBefore);
                Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, (int)Math.Round(actualBefore * window.RenderScaling));
            }

            string Snapshot(string stage, Point point) =>
                $"{stage}: pt=({point.X:R},{point.Y:R}) scale={window.RenderScaling:R} R={window.DisplayOptions.PreviewHeight:R} L={row.RequestedHeight} W={row.Height} A={row.ActualHeight:R} ev=[{string.Join("+", events)}]";

            window.MouseDown(origin, MouseButton.Left);
            Assert.True(splitter.IsFocused);
            Assert.NotNull(pointer?.Captured);
            var trace = new List<string> { Snapshot("press", origin) };

            if (!pressedOnly)
            {
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                trace.Add(Snapshot("moved-pre-layout", end));
                Assert.Equal(prior - 25, window.DisplayOptions.PreviewHeight);
            }

            Flush(window);
            trace.Add(Snapshot("after-layout", pressedOnly ? origin : end));
            if (!pressedOnly)
                Assert.Equal(prior - 25, row.RequestedHeight.Value);

            void Press(Key key, PhysicalKey physicalKey) =>
                window.KeyPress(key, RawInputModifiers.LeftMouseButton, physicalKey, "");
            void Toggle(string name) =>
                window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            double initialScale = (double)scaleN / scaleD;
            double postDpiScale = 7d / 4;

            switch (action)
            {
                case "escape":
                    Press(Key.Escape, PhysicalKey.Escape);
                    Flush(window);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    break;
                case "focus-loss":
                    Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                    Flush(window);
                    Assert.Contains("focus-lost", events);
                    Assert.DoesNotContain("completed", events);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    break;
                case "tab":
                    Press(Key.Tab, PhysicalKey.Tab);
                    Flush(window);
                    Assert.Contains("focus-lost", events);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    break;
                case "capture-then-tab":
                    pointer!.Capture(null);
                    Press(Key.Tab, PhysicalKey.Tab);
                    break;
                case "capture-then-collapse":
                    pointer!.Capture(null);
                    Toggle("PreviewToggle");
                    break;
                case "capture-loss":
                    pointer!.Capture(null);
                    break;
                case "deactivate-activate-other":
                    other.Show();
                    other.Activate();
                    break;
                case "deactivate-notification":
                    typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(window, null);
                    break;
                case "outside-release":
                    end = end.WithX(-30);
                    window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                    break;
                case "right-first-up":
                case "middle-first-up":
                    var button = action == "right-first-up" ? MouseButton.Right : MouseButton.Middle;
                    window.MouseDown(end, button, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(end, button, RawInputModifiers.LeftMouseButton);
                    break;
                case "right-left-up-first":
                    window.MouseDown(end, MouseButton.Right, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(end, MouseButton.Left, RawInputModifiers.RightMouseButton);
                    Assert.Equal(prior - 25, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior - 25, row.RequestedHeight.Value);
                    end = end.WithY(end.Y + 19);
                    window.MouseMove(end, RawInputModifiers.RightMouseButton);
                    window.MouseUp(end, MouseButton.Right);
                    break;
                case "collapse":
                    Toggle("PreviewToggle");
                    Flush(window);
                    Assert.False(panel.IsVisible);
                    Assert.False(splitter.IsVisible);
                    Assert.Contains("focus-lost", events);
                    Assert.DoesNotContain("completed", events);
                    Assert.Equal(0, row.RequestedHeight.Value);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    break;
                case "animated-collapse":
                    Toggle("PreviewToggle");
                    // 退场动画刚启动、尚未隐藏时松手：直接投递底层松手输入，避开 Headless 扩展前置 10 帧软件渲染把真实时钟拖过 160ms 退场定时器。
                    Assert.True(panel.IsVisible);
                    Assert.True(splitter.IsVisible);
                    Assert.True(splitter.IsFocused);
                    Assert.NotNull(pointer?.Captured);
                    SendImmediateMouseUp(window, end, MouseButton.Left);
                    Assert.Contains("completed", events);
                    Assert.DoesNotContain("focus-lost", events);
                    Assert.Equal(prior - 25, window.DisplayOptions.PreviewHeight);
                    await WaitUntilAsync(() => !panel.IsVisible && !splitter.IsVisible, ct);
                    Assert.Equal(0, row.RequestedHeight.Value);
                    int completedIndex = events.IndexOf("completed");
                    int focusLostIndex = events.IndexOf("focus-lost");
                    Assert.True(completedIndex >= 0 && (focusLostIndex < 0 || completedIndex < focusLostIndex),
                        $"Expected completed before focus-lost, got [{string.Join("+", events)}]");
                    break;
                case "narrow":
                    // 初入窄屏整个左栏隐藏（§5.3），预览面板随整栏一起不可见；手势取消、不改偏好，副本保留请求高。
                    window.Width = 800;
                    Flush(window);
                    Assert.False(window.FindControl<Border>("DirectoryPane")!.IsVisible);
                    Assert.False(panel.IsEffectivelyVisible);
                    Assert.False(splitter.IsEffectivelyVisible);
                    Assert.Contains("focus-lost", events);
                    Assert.DoesNotContain("completed", events);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    break;
                case "options":
                    // 设置独占右栏（§2）：开设置不再收起预览，手势继续到松手才完成。
                    Toggle("SettingsToggle");
                    Flush(window);
                    Assert.True(window.FindControl<Border>("SettingsPanel")!.IsVisible);
                    Assert.True(panel.IsVisible);
                    Assert.True(splitter.IsVisible);
                    Assert.True(splitter.IsFocused);
                    Assert.DoesNotContain("focus-lost", events);
                    Assert.DoesNotContain("completed", events);
                    Assert.Equal(prior - 25, row.RequestedHeight.Value);
                    Assert.Equal(prior - 25, window.DisplayOptions.PreviewHeight);
                    break;
                case "dpi-then-release":
                case "dpi-then-escape":
                case "dpi-then-move":
                case "horizontal-only-dpi":
                    window.SetRenderScaling(postDpiScale);
                    Flush(window);
                    if (action == "dpi-then-escape")
                    {
                        Press(Key.Escape, PhysicalKey.Escape);
                        Flush(window);
                        Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                        Assert.Equal(prior, row.RequestedHeight.Value);
                    }
                    if (action == "dpi-then-move")
                    {
                        double mappedAnchorY = end.Y * initialScale / postDpiScale;
                        end = end.WithY(mappedAnchorY + 10);
                        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                    }
                    break;
            }

            if (pressedOnly && action != "left-click")
            {
                double moveY = action == "horizontal-only-dpi"
                    ? origin.Y * initialScale / postDpiScale
                    : origin.Y;
                end = new Point(origin.X + 27, moveY);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                Flush(window);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                Assert.Equal(prior, row.RequestedHeight.Value);
                if (action == "horizontal-only-capture-loss")
                {
                    pointer!.Capture(null);
                    Flush(window);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                }
            }

            Flush(window);
            var releasePoint = pressedOnly && action == "left-click" ? origin : end;
            trace.Add(Snapshot("before-release", releasePoint));
            if (!closeHeld && action != "animated-collapse" && action != "right-left-up-first")
                window.MouseUp(releasePoint, MouseButton.Left);
            Flush(window);
            trace.Add(Snapshot("after-release", releasePoint));

            double expected = action switch
            {
                "release" or "capture-loss" or "deactivate-notification" or "outside-release" or
                "right-first-up" or "middle-first-up" or "close-held" or "capture-then-tab" or
                "capture-then-collapse" or "dpi-then-release" or "animated-collapse" or "options" => prior - 25,
                "dpi-then-move" => prior - 35,
                "right-left-up-first" => prior - 44,
                _ => prior
            };

            double closePreference = window.DisplayOptions.PreviewHeight;
            Assert.Equal(expected, closePreference);
            trace.Add(Snapshot("before-close", releasePoint));

            // 核验 DesktopWindows.ShutdownAsync 的 Capture 与落盘发生在视觉树卸载清理（DetachedFromVisualTree）与 Closed 之前。
            bool settingsSavedBeforeDetach = false;
            double? savedAtDetach = null;
            bool settingsSavedBeforeClosed = false;
            double? savedAtClosed = null;
            int closingEventIndex = -1;
            int detachedEventIndex = -1;
            int closedEventIndex = -1;
            window.Closing += (_, _) =>
            {
                if (closingEventIndex < 0)
                    closingEventIndex = events.Count;
                events.Add("closing");
            };
            splitter.DetachedFromVisualTree += (_, _) =>
            {
                detachedEventIndex = events.Count;
                events.Add("detached");
                if (File.Exists(store.SettingsPath))
                {
                    settingsSavedBeforeDetach = true;
                    using var doc = JsonDocument.Parse(File.ReadAllText(store.SettingsPath));
                    savedAtDetach = doc.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
                }
            };
            window.Closed += (_, _) =>
            {
                closedEventIndex = events.Count;
                events.Add("closed");
                if (File.Exists(store.SettingsPath))
                {
                    settingsSavedBeforeClosed = true;
                    using var doc = JsonDocument.Parse(File.ReadAllText(store.SettingsPath));
                    savedAtClosed = doc.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
                }
            };

            window.Close();
            await run.WaitAsync(ct);

            Assert.True(settingsSavedBeforeDetach, "DesktopSettings.Capture and save must finish before splitter DetachedFromVisualTree cleanup.");
            Assert.Equal(expected, savedAtDetach);
            Assert.True(settingsSavedBeforeClosed, "DesktopSettings.Capture and save must finish before BrowserWindow.Closed.");
            Assert.Equal(expected, savedAtClosed);
            Assert.True(closingEventIndex >= 0 && detachedEventIndex > closingEventIndex && closedEventIndex > detachedEventIndex,
                $"Expected Closing -> DetachedFromVisualTree -> Closed order, got [{string.Join("+", events)}]");

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct))
                .PreviewHeight;
            output.WriteLine($"{action} ({scaleN}/{scaleD}, prior={prior:R}) -> saved={saved:R}, loaded={loaded:R}\n  " +
                string.Join("\n  ", trace));

            Assert.Equal(expected, closePreference);
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);

            if (action == "animated-collapse")
            {
                // 矩阵 20：使用落盘后的新 SettingsStore 重开浏览窗，验证预览偏好与行几何一致（行高按物理像素上半取整）。
                var reopenedSettings = await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct);
                var reopened = new BrowserWindow();
                try
                {
                    reopened.Width = 1280;
                    reopened.SetRenderScaling(initialScale);
                    reopened.DisplayOptions = DesktopSettings.GetBrowserDisplay(reopenedSettings) with { PreviewCollapsed = false };
                    reopened.Show();
                    Flush(reopened);
                    var reopenedRow = PreviewRow(reopened);
                    Assert.Equal(expected, reopened.DisplayOptions.PreviewHeight);
                    Assert.Equal(expected, reopenedRow.RequestedHeight.Value);
                    // 内容行 = 请求高 − 标题 32，再按物理像素取整。
                    Assert.Equal(Math.Ceiling((expected - BrowserWindow.PreviewTitleHeight) * initialScale - 0.5) / initialScale, reopenedRow.ActualHeight, 1e-6);
                }
                finally
                {
                    reopened.Close();
                }
            }
        }
        finally
        {
            other.Close();
            if (!run.IsCompleted)
            {
                await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    [AvaloniaFact]
    public async Task AnimatedCollapseHeldPastHideCancelsToPrior()
    {
        const double prior = 332;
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
        var window = desktop.Browser;
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var panel = window.FindControl<Grid>("PreviewPanel")!;
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var events = new List<string>();
            splitter.DragCompleted += (_, _) => events.Add("completed");
            splitter.LostFocus += (_, _) => events.Add("focus-lost");

            var origin = SplitterHit(splitter, window);
            var end = origin.WithY(origin.Y + 25);
            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            window.FindControl<Button>("PreviewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntilAsync(() => !panel.IsVisible && !splitter.IsVisible, ct);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            Assert.Contains("focus-lost", events);

            SendImmediateMouseUp(window, end, MouseButton.Left);
            Flush(window);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            var reloadedSettings = await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct);
            double loaded = DesktopSettings.GetBrowserDisplay(reloadedSettings).PreviewHeight;
            Assert.Equal(prior, saved);
            Assert.Equal(prior, loaded);

            // 矩阵 20（按住越过隐藏）：重开浏览窗核验偏好与行几何一致恢复到原值 332。
            var reopened = new BrowserWindow();
            try
            {
                reopened.Width = 1280;
                reopened.SetRenderScaling(9d / 8);
                reopened.DisplayOptions = DesktopSettings.GetBrowserDisplay(reloadedSettings) with { PreviewCollapsed = false };
                reopened.Show();
                Flush(reopened);
                var reopenedRow = PreviewRow(reopened);
                Assert.Equal(prior, reopened.DisplayOptions.PreviewHeight);
                Assert.Equal(prior, reopenedRow.RequestedHeight.Value);
                Assert.Equal(Math.Ceiling((prior - BrowserWindow.PreviewTitleHeight) * (9d / 8) - 0.5) / (9d / 8), reopenedRow.ActualHeight, 1e-6);
            }
            finally
            {
                reopened.Close();
            }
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task DpiThenMoveRecordsActualInputAndMatchesFormula(bool rebuildViaTranslatePoint)
    {
        const double prior = 332;
        const double scale1 = 9d / 8;
        const double scale2 = 7d / 4;
        using var motion = new MotionOverride(true);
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
        var window = desktop.Browser;
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            window.Width = 1280;
            window.SetRenderScaling(scale1);
            Flush(window);

            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var origin = SplitterHit(splitter, window);
            var first = origin.WithY(origin.Y + 25);
            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(first, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            int initialOriginY = window.Position.Y;
            window.SetRenderScaling(scale2);
            Flush(window);

            double firstPhysY = initialOriginY + first.Y * scale1;
            double anchorScreenDipY = firstPhysY / scale2;
            int newOriginY = initialOriginY;
            Point second;
            if (rebuildViaTranslatePoint)
            {
                // 模拟 WM_DPICHANGED 调整窗口屏幕物理原点使分隔条留在物理光标下方，再用 TranslatePoint 重造 +10 输入点。
                var splitterAtNewScale = SplitterHit(splitter, window);
                newOriginY = (int)Math.Round(firstPhysY - splitterAtNewScale.Y * scale2);
                window.Position = new PixelPoint(window.Position.X, newOriginY);
                second = splitter.TranslatePoint(new Point(24, 12), window)!.Value;
            }
            else
            {
                second = first.WithY(first.Y * scale1 / scale2 + 10);
            }

            double secondScreenDipY = (newOriginY + second.Y * scale2) / scale2;
            double dy = secondScreenDipY - anchorScreenDipY;
            double quantizedStep = Math.Round(dy / splitter.DragIncrement, MidpointRounding.ToEven) * splitter.DragIncrement;
            double expected = Math.Clamp(307 - quantizedStep, 192, 520);

            window.MouseMove(second, RawInputModifiers.LeftMouseButton);
            Flush(window);
            window.MouseUp(second, MouseButton.Left);
            Flush(window);
            window.Close();
            await run.WaitAsync(ct);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct))
                .PreviewHeight;
            output.WriteLine($"translatePoint={rebuildViaTranslatePoint} initialOriginY={initialOriginY} newOriginY={newOriginY} firstY={first.Y:R} anchorY={anchorScreenDipY:R} secondY={second.Y:R} dy={dy:R} step={quantizedStep:R} expected={expected:R} saved={saved:R}");
            if (!rebuildViaTranslatePoint)
                Assert.Equal(297, expected);
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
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

    private static void SendImmediateMouseUp(Window window, Point point, MouseButton button, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        HeadlessMouseUpMethod.Invoke(window.PlatformImpl!, [point, button, modifiers]);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for animated collapse transition.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, ct);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void Flush(BrowserWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
