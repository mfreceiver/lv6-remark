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

/// <summary>覆盖验收矩阵 28–33、45–46 及窄转宽叠加折叠/缩放边界；73 号提案后横向语义等价迁移为纵向。</summary>
public sealed class PreviewHeightNarrowRegressionTests(ITestOutputHelper output)
{
    private static BrowserPreviewRow PreviewRow(BrowserWindow window) =>
        (BrowserPreviewRow)window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];

    // 分隔条内部的一点（分隔条高 6），换算到窗口坐标作为起拖点。
    private static Point SplitterHit(GridSplitter splitter, BrowserWindow window) =>
        splitter.TranslatePoint(new Point(24, 2), window)!.Value;

    [AvaloniaTheory]
    [InlineData("narrow-escape")]
    [InlineData("narrow-release")]
    [InlineData("widen-release")]
    [InlineData("widen-escape")]
    [InlineData("widen-focus-loss")]
    [InlineData("widen-capture-then-escape")]
    [InlineData("widen-move-release")]
    [InlineData("widen-move-escape")]
    public async Task NarrowRequestMustStayLocal(string action)
    {
        const double prior = 332;
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var settings = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var host = new DesktopWindows(() => { }, null, store, diagnostics, settings with
        {
            Windows = settings.Windows with { PreviewHeight = prior },
            Files = settings.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = host.RunAsync(null);
        try
        {
            await host.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = host.Browser;
            window.Width = 800;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            // 窄屏初入时整个左栏（目录树 + 预览）隐藏（§5.3），先经窄工具栏的目录开关展开整栏。
            var directoryToggle = window.FindControl<Button>("DirectoryToggle")!;
            var pane = window.FindControl<Border>("DirectoryPane")!;
            Assert.True(directoryToggle.IsVisible);
            Assert.False(pane.IsVisible);
            directoryToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Flush(window);
            Assert.True(pane.IsVisible);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            Assert.True(splitter.IsVisible);
            // 窄屏副本从宽屏偏好起算（332），不再固定 280；只受纵向预算夹紧。
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            var events = new List<string>();
            IPointer? pointer = null;
            splitter.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, handledEventsToo: true);
            splitter.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape)
                    events.Add(e.Handled ? "escape-handled" : "escape-unhandled");
            }, handledEventsToo: true);
            splitter.DragStarted += (_, _) => events.Add("start");
            splitter.LostFocus += (_, _) => events.Add("focus-lost");
            splitter.DragCompleted += (_, _) => events.Add("completed");

            string Snapshot(string stage, Point point) =>
                $"{stage}: pt=({point.X:R},{point.Y:R}) scale={window.RenderScaling:R} R={window.DisplayOptions.PreviewHeight:R} L={row.RequestedHeight} W={row.Height} A={row.ActualHeight:R} ev=[{string.Join("+", events)}]";

            var start = SplitterHit(splitter, window);
            var end = start.WithY(start.Y + 24);
            window.MouseDown(start, MouseButton.Left);
            var trace = new List<string> { Snapshot("press", start) };

            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            trace.Add(Snapshot("moved-pre-layout", end));
            Assert.Equal(prior - 24, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            Flush(window);
            trace.Add(Snapshot("after-layout", end));
            Assert.Equal(prior - 24, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            if (action.StartsWith("widen", StringComparison.Ordinal))
            {
                window.Width = 1280;
                Flush(window);
                trace.Add(Snapshot("after-widen", end));
                Assert.True(splitter.IsFocused);
                Assert.NotNull(pointer?.Captured);
                Assert.Equal(prior, row.RequestedHeight.Value);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            }
            if (action.StartsWith("widen-move", StringComparison.Ordinal))
            {
                end = end.WithY(end.Y + 10);
                window.MouseMove(end, RawInputModifiers.LeftMouseButton);
                trace.Add(Snapshot("after-widen-move", end));
                Assert.Equal(prior - 10, window.DisplayOptions.PreviewHeight);
                Assert.Equal(prior - 10, row.RequestedHeight.Value);
            }
            if (action == "widen-capture-then-escape")
            {
                Assert.True(splitter.HasActiveGesture);
                Assert.DoesNotContain("completed", events);
                pointer!.Capture(null);
                // 矩阵 33：先完成（丢捕获）再收到 Esc，手势必须在 Esc 到来前已因完成结束。
                Assert.Contains("completed", events);
                Assert.False(splitter.HasActiveGesture);
            }
            if (action.EndsWith("escape", StringComparison.Ordinal))
            {
                if (action != "widen-capture-then-escape")
                {
                    Assert.True(splitter.HasActiveGesture);
                    Assert.DoesNotContain("completed", events);
                }
                window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
                Assert.False(splitter.HasActiveGesture);
                if (action == "widen-capture-then-escape")
                {
                    Assert.Contains("escape-unhandled", events);
                    Assert.DoesNotContain("escape-handled", events);
                    Assert.True(events.IndexOf("completed") < events.IndexOf("escape-unhandled"));
                }
                else
                {
                    Assert.Contains("escape-handled", events);
                    Assert.DoesNotContain("completed", events);
                }
                if (action == "widen-move-escape")
                    window.MouseMove(end.WithY(end.Y + 10), RawInputModifiers.LeftMouseButton);
            }
            if (action == "widen-focus-loss")
            {
                Assert.True(splitter.HasActiveGesture);
                Assert.DoesNotContain("completed", events);
                Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                Assert.False(splitter.HasActiveGesture);
                Assert.Contains("focus-lost", events);
                Assert.DoesNotContain("completed", events);
            }

            Flush(window);
            trace.Add(Snapshot("before-release", end));
            double held = row.RequestedHeight.Value;
            double heldPreference = window.DisplayOptions.PreviewHeight;

            window.MouseUp(end, MouseButton.Left);
            Flush(window);
            trace.Add(Snapshot("after-release", end));
            double released = row.RequestedHeight.Value;
            double closePreference = window.DisplayOptions.PreviewHeight;

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct))
                .PreviewHeight;
            output.WriteLine($"{action} -> saved={saved:R}, loaded={loaded:R}\n  " + string.Join("\n  ", trace));

            double expectedRow = action switch
            {
                "narrow-release" => prior - 24,
                "narrow-escape" => prior,
                "widen-move-release" => prior - 10,
                _ => prior
            };
            double expectedPreference = action == "widen-move-release" ? prior - 10 : prior;
            Assert.Equal(expectedRow, held);
            Assert.Equal(expectedRow, released);
            Assert.Equal(expectedPreference, heldPreference);
            Assert.Equal(expectedPreference, closePreference);
            Assert.Equal(expectedPreference, saved);
            Assert.Equal(expectedPreference, loaded);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                await host.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    [AvaloniaFact]
    public async Task NarrowToWideWithWideCollapsedEndsLocalGestureWithoutRestarting()
    {
        const double prior = 332;
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var settings = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var host = new DesktopWindows(() => { }, null, store, diagnostics, settings with
        {
            Windows = settings.Windows with { PreviewHeight = prior, PreviewCollapsed = true },
            Files = settings.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = host.RunAsync(null);
        try
        {
            await host.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = host.Browser;
            window.Width = 800;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            // 宽屏偏好为收起：窄屏整栏展开后预览仍收起，需再经预览开关展开窄屏副本（内存态，不写偏好）。
            Click(window, "DirectoryToggle");
            Flush(window);
            var pane = window.FindControl<Border>("DirectoryPane")!;
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            Assert.True(pane.IsVisible);
            Assert.False(splitter.IsVisible);
            Click(window, "PreviewToggle");
            Flush(window);
            Assert.True(splitter.IsVisible);
            Assert.True(window.DisplayOptions.PreviewCollapsed);
            var row = PreviewRow(window);
            var start = SplitterHit(splitter, window);
            var moved = start.WithY(start.Y + 24);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(prior - 24, row.RequestedHeight.Value);

            window.Width = 1280;
            Flush(window);
            Assert.False(splitter.IsVisible);
            Assert.Equal(0, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            window.MouseMove(moved.WithY(moved.Y + 20), RawInputModifiers.LeftMouseButton);
            window.MouseUp(moved.WithY(moved.Y + 20), MouseButton.Left);
            Flush(window);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct))
                .PreviewHeight;
            Assert.Equal(prior, saved);
            Assert.Equal(prior, loaded);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                await host.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    [AvaloniaFact]
    public async Task NarrowToWideCombinedWithDpiSwitchPrioritizesWidePreferenceOverNarrowCandidate()
    {
        const double prior = 332;
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var settings = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var host = new DesktopWindows(() => { }, null, store, diagnostics, settings with
        {
            Windows = settings.Windows with { PreviewHeight = prior },
            Files = settings.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = host.RunAsync(null);
        try
        {
            await host.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = host.Browser;
            window.Width = 800;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            Click(window, "DirectoryToggle");
            Flush(window);
            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            var start = SplitterHit(splitter, window);
            var moved = start.WithY(start.Y + 24);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(prior - 24, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            // 同时触发缩放与加宽断点切换：先由刷新布局判定窄转宽，高段以 P=332 起算而非带入窄候选 308。
            window.SetRenderScaling(7d / 4);
            window.Width = 1280;
            Flush(window);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            var next = moved.WithY(moved.Y * (9d / 8) / (7d / 4) + 10);
            window.MouseMove(next, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(prior - 10, row.RequestedHeight.Value);
            Assert.Equal(prior - 10, window.DisplayOptions.PreviewHeight);

            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            Flush(window);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            window.MouseUp(next, MouseButton.Left);
            Flush(window);
            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct))
                .PreviewHeight;
            Assert.Equal(prior, saved);
            Assert.Equal(prior, loaded);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                await host.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    private static void Click(BrowserWindow window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Flush(BrowserWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
