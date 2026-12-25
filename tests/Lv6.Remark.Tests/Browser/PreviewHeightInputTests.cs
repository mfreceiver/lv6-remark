using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Data;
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
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>覆盖验收矩阵 34–44 可合成路径与宿主集成、47–54 模型边界与可控坐标适配器交接（73 号提案：预览迁至左栏底部，横向语义等价迁移为纵向）。</summary>
public sealed class PreviewHeightInputTests(ITestOutputHelper output)
{
    private sealed class ScriptedCoordinateAdapter(
        Func<Visual, PointerEventArgs, PreviewPointerSample?>? sample = null,
        Func<Visual, IPointer, double, double, double, double?>? reanchor = null) : IPreviewPointerCoordinateAdapter
    {
        public int ReanchorCalls { get; private set; }

        public bool TryGetSample(Visual reference, PointerEventArgs e, out PreviewPointerSample result)
        {
            if (sample is not null)
            {
                var custom = sample(reference, e);
                if (custom is { } value && double.IsFinite(value.Y) && double.IsFinite(value.Scale) && value.Scale > 0)
                {
                    result = value;
                    return true;
                }
                result = default;
                return false;
            }

            return TopLevelPreviewPointerCoordinateAdapter.Instance.TryGetSample(reference, e, out result);
        }

        public bool TryReanchor(Visual reference, IPointer pointer, double previousY, double previousScale, double targetScale, out double anchorY)
        {
            ReanchorCalls++;
            if (reanchor is not null)
            {
                var custom = reanchor(reference, pointer, previousY, previousScale, targetScale);
                if (custom is { } value && double.IsFinite(value))
                {
                    anchorY = value;
                    return true;
                }
                anchorY = double.NaN;
                return false;
            }

            return TopLevelPreviewPointerCoordinateAdapter.Instance.TryReanchor(reference, pointer, previousY, previousScale, targetScale, out anchorY);
        }
    }

    private static BrowserPreviewRow PreviewRow(BrowserWindow window) =>
        (BrowserPreviewRow)window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];

    // 水平分隔条内部的一点（分隔条高 6），换算到窗口坐标作为起拖点。
    private static Point SplitterHit(GridSplitter splitter, BrowserWindow window) =>
        splitter.TranslatePoint(new Point(24, 2), window)!.Value;

    // 矩阵 47（纵向）：268 被预算压到 266。受限时向上拖 25 无处可增，请求保持 268；向下拖 25 从可见高 266 立即跟进得 241；
    // 键盘 ↓ 同口径从可见高起算（258），↑ 回到未受限的 266 / 274；解除预算后 274 / 274，并经 DesktopWindows 落盘校验。
    [AvaloniaFact]
    public async Task BudgetClamped268KeepsRequestWhenDraggedUpAndFollowsVisibleHeightWhenReduced()
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = 268, DirectoryWidth = 527 },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.Height = 460;
            window.SetRenderScaling(1);
            Flush(window);
            Assert.Equal(384, window.FindControl<Grid>("BrowserBody")!.Bounds.Height);

            var row = PreviewRow(window);
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);
            Assert.Equal(268, row.RequestedHeight.Value);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);

            // 受限时向上拖：可见高已到预算上限，无处可增，请求保持 268，不把偏好悄悄改大。
            var origin = SplitterHit(splitter, window);
            var up = origin.WithY(origin.Y - 25);
            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(up, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);
            Assert.Equal(268, row.RequestedHeight.Value);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            window.MouseUp(up, MouseButton.Left);
            Flush(window);
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);

            // 受限时向下拖：从可见高 266 起算，266 - 25 = 241 立即见效；拖动中与完成后请求都是 241。
            var down = origin.WithY(origin.Y + 25);
            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(down, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(241, window.DisplayOptions.PreviewHeight);
            Assert.Equal(241, row.RequestedHeight.Value);
            Assert.Equal(241 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            window.MouseUp(down, MouseButton.Left);
            Flush(window);
            Assert.Equal(241, window.DisplayOptions.PreviewHeight);
            Assert.Equal(241 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);

            // 键盘与拖动同口径：受限时 ↓ 从可见高 266 起算得 258；之后 ↑ 从未被夹住的请求起算得 266、274。
            window.DisplayOptions = window.DisplayOptions with { PreviewHeight = 268 };
            Flush(window);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            Flush(window);
            Assert.Equal(258, row.RequestedHeight.Value);
            Assert.Equal(258, window.DisplayOptions.PreviewHeight);
            Assert.Equal(258 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Flush(window);
            Assert.Equal(274, row.RequestedHeight.Value);
            Assert.Equal(274, window.DisplayOptions.PreviewHeight);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);

            window.Height = 760;
            Flush(window);
            Assert.Equal(274 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            Assert.Equal(274, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(274, saved);
            Assert.Equal(274, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 48（纵向）：268 被压到 266，无输入直接拉高或缩回 -> 268 / 268（100% 占 268 px，175% 占 469 px）。
    [AvaloniaFact]
    public async Task BudgetClamped268WithoutDragPreserves268AcrossGrowAndReopen()
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = 268, DirectoryWidth = 527 },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.Height = 460;
            window.SetRenderScaling(1);
            Flush(window);

            var row = PreviewRow(window);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);

            window.Height = 760;
            Flush(window);
            Assert.Equal(268 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);

            window.Height = 460;
            Flush(window);
            Assert.Equal(266 - BrowserWindow.PreviewTitleHeight, row.ActualHeight);
            Assert.Equal(268, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            var reloaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct));
            Assert.Equal(268, saved);
            Assert.Equal(268, reloaded.PreviewHeight);

            var reopen100 = new BrowserWindow { Width = 1280, Height = 760, DisplayOptions = reloaded with { DirectoryWidth = 220 } };
            reopen100.Show();
            try
            {
                reopen100.SetRenderScaling(1);
                Flush(reopen100);
                Assert.Equal(268 - BrowserWindow.PreviewTitleHeight, PreviewRow(reopen100).ActualHeight);
            }
            finally { reopen100.Close(); }

            var reopen175 = new BrowserWindow { Width = 1280, Height = 760, DisplayOptions = reloaded with { DirectoryWidth = 220 } };
            reopen175.Show();
            try
            {
                reopen175.SetRenderScaling(7d / 4);
                Flush(reopen175);
                var row175 = PreviewRow(reopen175);
                // 内容行 236 DIP × 1.75 = 413 px。
                Assert.Equal(413, (int)Math.Round(row175.ActualHeight * reopen175.RenderScaling));
            }
            finally { reopen175.Close(); }
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 49（纵向）：单独上键步、下键步、左右键，各从 P 起，经真实 DesktopWindows 保存读回；另验拖动期间不叠加键步、窄窗键步不改 P。
    [AvaloniaTheory]
    [InlineData(Key.Up, PhysicalKey.ArrowUp, 340)]
    [InlineData(Key.Down, PhysicalKey.ArrowDown, 324)]
    [InlineData(Key.Left, PhysicalKey.ArrowLeft, 332)]
    [InlineData(Key.Right, PhysicalKey.ArrowRight, 332)]
    public async Task ArrowKeysPersistOnlyLogicalVerticalRequest(Key key, PhysicalKey physical, double expected)
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = 332 },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            Assert.True(window.FindControl<GridSplitter>("PreviewSplitter")!.Focus());
            window.KeyPress(key, RawInputModifiers.None, physical, "");
            Flush(window);
            Assert.Equal(expected, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    [AvaloniaFact]
    public void ArrowKeysAreIgnoredDuringDragAndStayLocalInNarrowMode()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: 332) };
        window.Show();
        try
        {
            Flush(window);
            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            var start = SplitterHit(splitter, window);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start.WithY(start.Y + 25), RawInputModifiers.LeftMouseButton);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            window.KeyPress(Key.Down, RawInputModifiers.LeftMouseButton, PhysicalKey.ArrowDown, "");
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            window.MouseUp(start.WithY(start.Y + 25), MouseButton.Left);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);

            window.Width = 800;
            Flush(window);
            // 初入窄屏整栏隐藏：先按“目录与预览”唤出左栏，预览按宽窗偏好展开在窄屏副本里。
            Click(window, "DirectoryToggle");
            Flush(window);
            Assert.Equal(332, row.RequestedHeight.Value);
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            Assert.Equal(324, row.RequestedHeight.Value);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Assert.Equal(332, row.RequestedHeight.Value);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
        }
        finally { window.Close(); }
    }

    // 矩阵 50（纵向）：总位移 +15、+25、同 Y 横移、回原点，另验未满步长累计与同 Y 重复不重复扣减，经 DesktopWindows 落盘校验。
    [AvaloniaFact]
    public async Task TotalDisplacementSubStepAccumulationAndOriginReturnPersistPrior()
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = 332 },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var start = SplitterHit(splitter, window);
            window.MouseDown(start, MouseButton.Left);

            // 未满 1 DIP 步长累积与重复同 Y 不重复扣减
            window.MouseMove(start.WithY(start.Y + 0.3), RawInputModifiers.LeftMouseButton);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            window.MouseMove(start.WithY(start.Y + 0.6), RawInputModifiers.LeftMouseButton);
            Assert.Equal(331, window.DisplayOptions.PreviewHeight);
            window.MouseMove(start.WithY(start.Y + 0.6), RawInputModifiers.LeftMouseButton);
            Assert.Equal(331, window.DisplayOptions.PreviewHeight);

            window.MouseMove(start.WithY(start.Y + 15), RawInputModifiers.LeftMouseButton);
            Assert.Equal(317, window.DisplayOptions.PreviewHeight);
            window.MouseMove(start.WithY(start.Y + 25), RawInputModifiers.LeftMouseButton);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            window.MouseMove(new Point(start.X + 25, start.Y + 25), RawInputModifiers.LeftMouseButton);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            window.MouseUp(start, MouseButton.Left);
            Flush(window);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(332, saved);
            Assert.Equal(332, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 51（纵向）：从 P 下移 200（192）或上移 400（520）分别完成，另验触及端点后按总位移回走。
    [AvaloniaTheory]
    [InlineData(200, 192)]
    [InlineData(-400, 520)]
    public async Task EndpointsClampAndPersistExactBounds(double offset, double expected)
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Windows = initial.Windows with { PreviewHeight = 332 },
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0");
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var start = SplitterHit(splitter, window);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(start.WithY(start.Y + offset), RawInputModifiers.LeftMouseButton);
            Assert.Equal(expected, window.DisplayOptions.PreviewHeight);

            // 触及端点后先回走到 +50 验证相对起点总位移（332 - 50 = 282），再回到端点完成。
            window.MouseMove(start.WithY(start.Y + 50), RawInputModifiers.LeftMouseButton);
            Assert.Equal(282, window.DisplayOptions.PreviewHeight);
            window.MouseMove(start.WithY(start.Y + offset), RawInputModifiers.LeftMouseButton);
            Assert.Equal(expected, window.DisplayOptions.PreviewHeight);
            window.MouseUp(start.WithY(start.Y + offset), MouseButton.Left);
            Flush(window);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 52（纵向）：旧小数 V 无纵移经过首排、入场、稳定、退场、选项往返、纯横移、窄拖与跨比例重开，并各做 20 次真实关闭。
    [AvaloniaTheory]
    [InlineData("331.55555555555554", 331.55555555555554)]
    [InlineData("331.55555555555566", 331.55555555555566)]
    [InlineData("420.2264150943396", 420.2264150943396)]
    public async Task LegacyDecimalSurvivesLifecycleAndTwentyRealDesktopCloses(string rawToken, double legacy)
    {
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        Directory.CreateDirectory(Path.GetDirectoryName(store.SettingsPath)!);
        await File.WriteAllTextAsync(store.SettingsPath,
            "{\"schemaVersion\":1,\"windows\":{\"previewHeight\":" + rawToken + "}}", ct);

        double[] scales = [9d / 8, 7d / 4, 13d / 8, 25d / 24, 106d / 96];
        for (int cycle = 0; cycle < 20; cycle++)
        {
            var freshStore = new SettingsStore(tmp.Executable, tmp.User);
            var loadedSettings = await freshStore.LoadAsync(ct);
            Assert.Equal(legacy, loadedSettings.Windows.PreviewHeight);

            // 首排前（尚未 Show/UpdateLayout）及真实动效退场/入场中间时点，合法旧小数 V 不得漂移。
            if (cycle == 0)
            {
                using var realMotion = new MotionOverride(false);
                var preLayoutWindow = new BrowserWindow();
                try
                {
                    preLayoutWindow.Width = 1280;
                    preLayoutWindow.SetRenderScaling(scales[0]);
                    preLayoutWindow.DisplayOptions = DesktopSettings.GetBrowserDisplay(loadedSettings);
                    Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);

                    preLayoutWindow.Show();
                    Flush(preLayoutWindow);
                    Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);

                    var panel = preLayoutWindow.FindControl<Grid>("PreviewPanel")!;
                    var preRow = PreviewRow(preLayoutWindow);
                    bool monitoringEntrance = false;
                    bool observedEntranceMidFrame = false;
                    int entranceFrameCount = 0;
                    var entranceDrifts = new List<string>();
                    void OnPanelPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
                    {
                        if (!monitoringEntrance || (args.Property != Visual.OpacityProperty && args.Property != Visual.RenderTransformProperty))
                            return;

                        entranceFrameCount++;
                        double opacity = panel.Opacity;
                        double translateY = panel.RenderTransform?.Value.M32 ?? 0;
                        if ((opacity > 0 && opacity < 1) || (translateY > 0 && translateY < 20))
                            observedEntranceMidFrame = true;

                        double currentPref = preLayoutWindow.DisplayOptions.PreviewHeight;
                        double currentReq = preRow.RequestedHeight.Value;
                        if (currentPref != legacy || currentReq != legacy)
                            entranceDrifts.Add($"prop={args.Property.Name} opacity={opacity:R} ty={translateY:R} R={currentPref:R} L={currentReq:R}");
                    }
                    panel.PropertyChanged += OnPanelPropertyChanged;
                    try
                    {
                        Click(preLayoutWindow, "PreviewToggle");
                        // 真实退场动效中（面板尚未隐藏）读数仍精确为 V。
                        Assert.True(panel.IsVisible);
                        Assert.False(panel.IsHitTestVisible);
                        var closeTransitions = Assert.IsType<Transitions>(panel.Transitions);
                        Assert.Equal(TimeSpan.FromMilliseconds(Motion.SidebarClose),
                            Assert.Single(closeTransitions.OfType<DoubleTransition>()).Duration);
                        Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);
                        Assert.Equal(legacy, preRow.RequestedHeight.Value);
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                        while (panel.IsVisible && DateTime.UtcNow < deadline)
                        {
                            Dispatcher.UIThread.RunJobs();
                            Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);
                            await Task.Delay(15, ct);
                        }
                        Assert.False(panel.IsVisible);
                        Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);

                        monitoringEntrance = true;
                        Click(preLayoutWindow, "PreviewToggle");
                        // 真实入场动效启动、每一动画中间帧与独立稳定后读数均精确为 V，捕获任何瞬态漂移。
                        Assert.True(panel.IsVisible);
                        Assert.True(panel.IsHitTestVisible);
                        var openTransitions = Assert.IsType<Transitions>(panel.Transitions);
                        Assert.Equal(TimeSpan.FromMilliseconds(Motion.SidebarOpen),
                            Assert.Single(openTransitions.OfType<DoubleTransition>()).Duration);
                        Assert.Equal(TimeSpan.FromMilliseconds(Motion.SidebarOpen),
                            Assert.Single(openTransitions.OfType<TransformOperationsTransition>()).Duration);
                        Assert.True(panel.Opacity < 1 || (panel.RenderTransform?.Value.M32 ?? 0) > 0,
                            $"Expected entrance transition to be running right after toggle, got opacity={panel.Opacity:R}, ty={(panel.RenderTransform?.Value.M32 ?? 0):R}");
                        Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);
                        Assert.Equal(legacy, preRow.RequestedHeight.Value);

                        var entranceDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
                        while ((panel.Opacity < 1 || Math.Abs(panel.RenderTransform?.Value.M32 ?? 0) > 1e-6) &&
                               DateTime.UtcNow < entranceDeadline)
                        {
                            Dispatcher.UIThread.RunJobs();
                            double opacity = panel.Opacity;
                            double translateY = panel.RenderTransform?.Value.M32 ?? 0;
                            if ((opacity > 0 && opacity < 1) || (translateY > 0 && translateY < 20))
                                observedEntranceMidFrame = true;
                            Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);
                            Assert.Equal(legacy, preRow.RequestedHeight.Value);
                            await Task.Delay(15, ct);
                        }

                        Assert.Equal(1, panel.Opacity);
                        Assert.Equal(0, panel.RenderTransform?.Value.M32 ?? 0, 6);
                        Assert.True(observedEntranceMidFrame,
                            $"Expected to observe mid-transition entrance frame before settling (ticks={entranceFrameCount}).");
                        Assert.Empty(entranceDrifts);
                        Flush(preLayoutWindow);
                        Assert.Equal(legacy, preLayoutWindow.DisplayOptions.PreviewHeight);
                        Assert.Equal(legacy, preRow.RequestedHeight.Value);
                    }
                    finally
                    {
                        panel.PropertyChanged -= OnPanelPropertyChanged;
                    }
                }
                finally
                {
                    preLayoutWindow.Close();
                }
            }

            await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
            var desktop = new DesktopWindows(() => { }, null, freshStore, diagnostics, loadedSettings with
            {
                Files = loadedSettings.Files with { LastFolder = tmp.Root }
            }, "0.1.0");
            var run = desktop.RunAsync(null);
            try
            {
                await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
                var window = desktop.Browser;
                window.Width = 1280;
                window.SetRenderScaling(scales[cycle % scales.Length]);
                Flush(window);
                Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);

                if (cycle == 0)
                {
                    // 首排、退场、入场、选项往返、纯横移、窄拖全部不改合法旧值 V。
                    Click(window, "PreviewToggle");
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);
                    Click(window, "PreviewToggle");
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);
                    Click(window, "SettingsToggle");
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);
                    Click(window, "SettingsToggle");
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);

                    var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
                    var start = SplitterHit(splitter, window);
                    window.MouseDown(start, MouseButton.Left);
                    window.MouseMove(start.WithX(start.X + 27), RawInputModifiers.LeftMouseButton);
                    window.MouseUp(start.WithX(start.X + 27), MouseButton.Left);
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);

                    window.Width = 800;
                    Flush(window);
                    Click(window, "DirectoryToggle");
                    Flush(window);
                    var nStart = SplitterHit(splitter, window);
                    window.MouseDown(nStart, MouseButton.Left);
                    window.MouseMove(nStart.WithY(nStart.Y + 20), RawInputModifiers.LeftMouseButton);
                    window.MouseUp(nStart.WithY(nStart.Y + 20), MouseButton.Left);
                    Flush(window);
                    Assert.Equal(legacy, window.DisplayOptions.PreviewHeight);
                    window.Width = 1280;
                    Flush(window);
                }

                window.Close();
                await run.WaitAsync(ct);
            }
            finally
            {
                await ShutdownIfNeededAsync(desktop, run, ct);
            }

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            var prop = json.RootElement.GetProperty("windows").GetProperty("previewHeight");
            Assert.Equal(legacy, prop.GetDouble());
            Assert.Equal(rawToken, prop.GetRawText());
        }
    }

    // 矩阵 53（纵向）：无手势，强写行高、重强制、同像素不同输入、叠加绑定与动画优先级，以及投影同步重入保护。
    [AvaloniaFact]
    public async Task ExternalRowWritesPrecedenceSamePixelAndReentrantProjectionCannotCorruptPreference()
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var row = PreviewRow(window);
            double alignedPrior = row.Height.Value;
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            // 1. 强写行高与手动重强制不污染 P 与 L，下次投影恢复显示。
            row.Height = new GridLength(512);
            row.CoerceValue(RowDefinition.HeightProperty);
            Flush(window);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.True(row.Height.Value > 500);

            // 设置与预览解耦（D167）：设置开合不触碰预览行，强写的 512 原样保留；收起再展开预览才按 L 重新投影。
            Click(window, "SettingsToggle");
            Flush(window);
            Click(window, "SettingsToggle");
            Flush(window);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.True(row.Height.Value > 500);
            Click(window, "PreviewToggle");
            Flush(window);
            Click(window, "PreviewToggle");
            Flush(window);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(alignedPrior, row.Height.Value);

            // 2. 同像素不同输入：332 与 331.6 扣 32 标题后在 9/8 下对齐到同一像素高 W（337 px），去重按 L 而非 W；换 7/4 时分别落到 525 px 与 524 px。
            window.DisplayOptions = window.DisplayOptions with { PreviewHeight = 331.6 };
            Flush(window);
            Assert.Equal(331.6, row.RequestedHeight.Value);
            Assert.Equal(alignedPrior, row.Height.Value);
            window.SetRenderScaling(7d / 4);
            Flush(window);
            Assert.Equal(524, (int)Math.Round(row.ActualHeight * window.RenderScaling));
            window.SetRenderScaling(9d / 8);
            Flush(window);
            window.DisplayOptions = window.DisplayOptions with { PreviewHeight = prior };
            Flush(window);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(alignedPrior, row.Height.Value);

            // 3. 叠加绑定与动画优先级：Style/LocalValue 绑定与 Animation 优先级可影响显示，但永不借 coerce 登记到 P；解除或下次投影恢复。
            var holder = new Border { Tag = new GridLength(460) };
            using (row.Bind(RowDefinition.HeightProperty, new Binding(nameof(Control.Tag)) { Source = holder, Priority = BindingPriority.Style }))
            {
                // LocalValue 仍高于 Style，P 与 W 保持 332 / alignedPrior。
                Flush(window);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                Assert.Equal(alignedPrior, row.Height.Value);
            }
            using (row.SetValue(RowDefinition.HeightProperty, new GridLength(480), BindingPriority.Animation))
            {
                Flush(window);
                Assert.True(row.Height.Value > 470);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                Assert.Equal(prior, row.RequestedHeight.Value);
            }
            Flush(window);
            Assert.Equal(alignedPrior, row.Height.Value);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            // 4. 投影同步重入保护：Height 变化回调里触发取消，外层投影循环必须按最新状态重算，绝不把旧候选写回。
            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            bool reentered = false;
            void OnHeightChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (!reentered && e.Property == RowDefinition.HeightProperty && window.DisplayOptions.PreviewHeight == 307)
                {
                    reentered = true;
                    Assert.True(splitter.CancelActiveGesture());
                }
            }

            var origin = SplitterHit(splitter, window);
            row.PropertyChanged += OnHeightChanged;
            try
            {
                window.MouseDown(origin, MouseButton.Left);
                window.MouseMove(origin.WithY(origin.Y + 25), RawInputModifiers.LeftMouseButton);
                window.MouseUp(origin.WithY(origin.Y + 25), MouseButton.Left);
            }
            finally
            {
                row.PropertyChanged -= OnHeightChanged;
            }
            Flush(window);
            Assert.True(reentered);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            Assert.Equal(prior, row.RequestedHeight.Value);
            Assert.Equal(alignedPrior, row.Height.Value);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(prior, saved);
            Assert.Equal(prior, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 54 + 可控坐标适配器（纵向）：物理指针跨屏映射到新系锚点后，验零纵移+横移（D=307）、首个 +10 不被吞（F=297）、
    // 过渡中同新/同旧比例样本分段处理，以及无锚降级建锚。
    [AvaloniaTheory]
    [InlineData("zero-vertical-horizontal-move", 307)]
    [InlineData("first-plus-10", 297)]
    [InlineData("mid-transition-new-scale-plus-10", 297)]
    [InlineData("mid-transition-old-scale-then-new-plus-10", 292)]
    [InlineData("degraded-no-anchor-then-plus-10", 297)]
    [InlineData("degraded-no-anchor-escape", 332)]
    public async Task ControllableCoordinateAdapterCrossDpiHandoff(string scenario, double expected)
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var queue = new Queue<PreviewPointerSample>();
            bool degraded = scenario.StartsWith("degraded-", StringComparison.Ordinal);
            var adapter = new ScriptedCoordinateAdapter(
                sample: (_, _) => queue.Dequeue(),
                reanchor: (_, _, prevY, prevScale, targetScale) =>
                    degraded ? null : prevY * prevScale / targetScale);
            splitter.CoordinateAdapter = adapter;

            var hit = SplitterHit(splitter, window);
            double oldStartY = 600.0;
            double oldAfter25Y = oldStartY + 25.0;
            double mappedNewAnchor = oldAfter25Y * (9d / 8) / (7d / 4);

            queue.Enqueue(new PreviewPointerSample(oldStartY, 9d / 8));
            window.MouseDown(hit, MouseButton.Left);
            queue.Enqueue(new PreviewPointerSample(oldAfter25Y, 9d / 8));
            window.MouseMove(hit.WithY(hit.Y + 25), RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            window.SetRenderScaling(7d / 4);
            switch (scenario)
            {
                case "zero-vertical-horizontal-move":
                    Flush(window);
                    Assert.True(adapter.ReanchorCalls >= 1);
                    // 物理纵移为零（在新坐标系恰好位于 mappedNewAnchor），继续横移 +27 DIP。
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor, 7d / 4));
                    window.MouseMove(hit.WithX(hit.X + 27), RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithX(hit.X + 27), MouseButton.Left);
                    break;
                case "first-plus-10":
                    Flush(window);
                    Assert.True(adapter.ReanchorCalls >= 1);
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor + 10, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 35), RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithY(hit.Y + 35), MouseButton.Left);
                    break;
                case "mid-transition-new-scale-plus-10":
                    // OnScaledLayoutUpdated 尚未执行前即到达属于新比例 7/4 的首个 +10 样本：不能被吞掉，且后续 LayoutUpdated 不重锚覆盖。
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor + 10, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 35), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    Flush(window);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithY(hit.Y + 35), MouseButton.Left);
                    break;
                case "mid-transition-old-scale-then-new-plus-10":
                    // 过渡中先到一帧旧比例 9/8 的 +5（候选 307->302），随后布局完成交接到 7/4，新系 +10 得 292。
                    queue.Enqueue(new PreviewPointerSample(oldAfter25Y + 5, 9d / 8));
                    window.MouseMove(hit.WithY(hit.Y + 30), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(302, window.DisplayOptions.PreviewHeight);
                    Flush(window);
                    double mappedAfter30 = (oldAfter25Y + 5) * (9d / 8) / (7d / 4);
                    queue.Enqueue(new PreviewPointerSample(mappedAfter30 + 10, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 40), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(292, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithY(hit.Y + 40), MouseButton.Left);
                    break;
                case "degraded-no-anchor-then-plus-10":
                    Flush(window);
                    // 缺少可比较锚点：首样本只建锚，不拿新系坐标去减旧系；次样本 +10 生效为 297。
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 26), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor + 10, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 36), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithY(hit.Y + 36), MouseButton.Left);
                    break;
                case "degraded-no-anchor-escape":
                    Flush(window);
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 26), RawInputModifiers.LeftMouseButton);
                    queue.Enqueue(new PreviewPointerSample(mappedNewAnchor + 10, 7d / 4));
                    window.MouseMove(hit.WithY(hit.Y + 36), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    window.MouseUp(hit.WithY(hit.Y + 36), MouseButton.Left);
                    break;
            }

            Flush(window);
            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            output.WriteLine($"{scenario}: reanchorCalls={adapter.ReanchorCalls} saved={saved:R} loaded={loaded:R}");
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 40：打开编辑器，先取隐藏前快照（D=307），随后失焦/挂起取消（P=332），退出落盘 P；另测先完成再隐藏（两次均 D）。
    [AvaloniaTheory]
    [InlineData(false, 307, 332)]
    [InlineData(true, 307, 307)]
    public async Task OpeningEditorCapturesPreHideSnapshotAndSeparatesLaterExitSnapshot(
        bool completeBeforeOpen, double expectedFirstSnapshot, double expectedExitSnapshot)
    {
        const double prior = 332;
        using var motion = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        string imagePath = WriteMinimalPng(Path.Combine(tmp.Root, "sample.png"));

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
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = window.FindControl<GridSplitter>("PreviewSplitter")!;
            var origin = SplitterHit(splitter, window);
            var moved = origin.WithY(origin.Y + 25);
            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            if (completeBeforeOpen)
            {
                window.MouseUp(moved, MouseButton.Left);
                Flush(window);
            }

            await desktop.EnqueueAsync(NavigationReason.OpenFromBrowser, imagePath).WaitAsync(ct);
            Flush(window);

            // 等待隐藏前异步保存落盘，核对首次快照值。
            double firstSaved = await WaitForSavedPreviewHeightAsync(store.SettingsPath, expectedFirstSnapshot, ct);
            Assert.Equal(expectedFirstSnapshot, firstSaved);
            Assert.Equal(expectedExitSnapshot, window.DisplayOptions.PreviewHeight);

            await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
            await run.WaitAsync(ct);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double exitSaved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            output.WriteLine($"completeBeforeOpen={completeBeforeOpen}: first={firstSaved:R}, exit={exitSaved:R}, loaded={loaded:R}");
            Assert.Equal(expectedExitSnapshot, exitSaved);
            Assert.Equal(expectedExitSnapshot, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 42：多指干扰（非拥有指针按下/移动/抬起/丢捕获全部忽略，原指针正常完成）+ 旧代次迟到回调无效。
    [AvaloniaFact]
    public async Task MultiPointerInterferenceAndStaleGenerationDoNotDisruptPrimaryDrag()
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var origin = SplitterHit(splitter, window);
            var moved = origin.WithY(origin.Y + 25);

            var observedGenerations = new List<int>();
            var originalStarted = splitter.Started;
            splitter.Started = (gen, pointerId, sample) =>
            {
                observedGenerations.Add(gen);
                originalStarted?.Invoke(gen, pointerId, sample);
            };

            // 先完成真实第 1 代手势（原地单击），再开启真实第 2 代手势，验证第 1 代迟到回调无法干扰第 2 代。
            var gen1Pointer = new Avalonia.Input.Pointer(100, PointerType.Touch, isPrimary: true);
            gen1Pointer.Capture(splitter);
            RaisePointerPressed(splitter, window, gen1Pointer, origin, RawInputModifiers.LeftMouseButton);
            RaisePointerReleased(splitter, window, gen1Pointer, origin, RawInputModifiers.None);
            gen1Pointer.Capture(null);
            Flush(window);
            Assert.Single(observedGenerations);
            int staleRealGeneration = observedGenerations[0];
            Assert.True(staleRealGeneration > 0);
            Assert.Equal(prior, window.DisplayOptions.PreviewHeight);

            var p1 = new Avalonia.Input.Pointer(101, PointerType.Touch, isPrimary: true);
            var p2 = new Avalonia.Input.Pointer(202, PointerType.Touch, isPrimary: false);
            p1.Capture(splitter);
            RaisePointerPressed(splitter, window, p1, origin, RawInputModifiers.LeftMouseButton);
            RaisePointerMoved(splitter, window, p1, moved, RawInputModifiers.LeftMouseButton);
            Assert.Equal(2, observedGenerations.Count);
            Assert.True(observedGenerations[1] > staleRealGeneration);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            // 非拥有指针 P2 按下、大位移移动、抬起、丢捕获均不得干扰 P1。
            RaisePointerPressed(splitter, window, p2, origin.WithY(origin.Y - 80), RawInputModifiers.LeftMouseButton);
            RaisePointerMoved(splitter, window, p2, origin.WithY(origin.Y + 120), RawInputModifiers.LeftMouseButton);
            RaisePointerReleased(splitter, window, p2, origin.WithY(origin.Y + 120), RawInputModifiers.None);
            RaisePointerCaptureLost(splitter, p2);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            // 未分配代次 0 与真实前一代 staleRealGeneration 的迟到移动/完成/取消回调均对当前第 2 代活动手势无效。
            foreach (int staleGen in new[] { 0, staleRealGeneration })
            {
                splitter.Moved?.Invoke(staleGen, new PreviewPointerSample(origin.Y + 120, 9d / 8));
                splitter.Completed?.Invoke(staleGen);
                Assert.True(splitter.Canceled?.Invoke(staleGen) is not true);
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            }

            RaisePointerReleased(splitter, window, p1, moved, RawInputModifiers.None);
            p1.Capture(null);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            window.Close();
            await run.WaitAsync(ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(307, saved);
            Assert.Equal(307, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 矩阵 43 + 34–39/41/44 可合成顺序：触摸明确取消、笔输入、捕获与取消的先后排列及卸载重挂清理。
    [AvaloniaTheory]
    [InlineData("touch-explicit-cancel-before-capture-loss", PointerType.Touch, 332)]
    [InlineData("pen-normal-release", PointerType.Pen, 307)]
    [InlineData("pen-cancel-before-capture-loss", PointerType.Pen, 332)]
    [InlineData("pen-capture-loss-before-focus-loss", PointerType.Pen, 307)]
    [InlineData("deactivate-only-then-capture-loss", PointerType.Mouse, 307)]
    [InlineData("deactivate-only-then-escape-then-capture-loss", PointerType.Mouse, 332)]
    [InlineData("detach-before-release-cleans-state", PointerType.Mouse, 332)]
    public async Task SyntheticInterruptionEventOrdersFollowFirstTerminatorRule(
        string scenario, PointerType pointerType, double expected)
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var grid = window.FindControl<Grid>("DirectoryPaneGrid")!;
            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var origin = SplitterHit(splitter, window);
            var moved = origin.WithY(origin.Y + 25);

            int completedCount = 0;
            splitter.DragCompleted += (_, _) => completedCount++;

            var pointer = new Avalonia.Input.Pointer(301, pointerType, isPrimary: true);
            pointer.Capture(splitter);
            RaisePointerPressed(splitter, window, pointer, origin, RawInputModifiers.LeftMouseButton);
            RaisePointerMoved(splitter, window, pointer, moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.True(splitter.HasActiveGesture);
            Assert.Equal(0, completedCount);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            switch (scenario)
            {
                case "touch-explicit-cancel-before-capture-loss":
                case "pen-cancel-before-capture-loss":
                    Assert.True(splitter.CancelActiveGesture());
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved.WithY(moved.Y + 40), RawInputModifiers.LeftMouseButton);
                    RaisePointerCaptureLost(splitter, pointer);
                    RaisePointerReleased(splitter, window, pointer, moved.WithY(moved.Y + 40), RawInputModifiers.None);
                    break;
                case "pen-normal-release":
                    RaisePointerReleased(splitter, window, pointer, moved, RawInputModifiers.None);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(1, completedCount);
                    break;
                case "pen-capture-loss-before-focus-loss":
                    RaisePointerCaptureLost(splitter, pointer);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(1, completedCount);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.False(splitter.CancelActiveGesture());
                    Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                    break;
                case "deactivate-only-then-capture-loss":
                    typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(window, null);
                    // 仅停用不得提前提交或终止手势：必须仍处于活动状态、未触发完成、且继续接受同指针纵移。
                    Assert.True(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved.WithY(moved.Y + 5), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(302, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved, RawInputModifiers.LeftMouseButton);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.True(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    // 随后的丢捕获才是真正完成时点：此刻完成计数变为 1、手势结束，后续失焦不再回滚。
                    RaisePointerCaptureLost(splitter, pointer);
                    Assert.Equal(1, completedCount);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.False(splitter.CancelActiveGesture());
                    Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    break;
                case "deactivate-only-then-escape-then-capture-loss":
                    var previewRow = PreviewRow(window);
                    typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(window, null);
                    // 仅停用不得提前把候选写入 P，也不得终止手势：必须仍处于活动状态、未触发完成、且继续接受同指针纵移。
                    Assert.True(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved.WithY(moved.Y + 5), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(302, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved, RawInputModifiers.LeftMouseButton);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.True(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    // 先按 Esc 取消再丢捕获：若停用时把候选 307 提前复制到 P，此处取消将落回 307 而非起拖偏好 332。
                    var esc = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        KeyModifiers = KeyModifiers.None,
                        KeyDeviceType = KeyDeviceType.Keyboard
                    };
                    splitter.RaiseEvent(esc);
                    Flush(window);
                    Assert.True(esc.Handled);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(0, completedCount);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, previewRow.RequestedHeight.Value);
                    // 随后丢捕获不得误提交或改写回滚结果。
                    RaisePointerCaptureLost(splitter, pointer);
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, previewRow.RequestedHeight.Value);
                    Assert.False(splitter.CancelActiveGesture());
                    break;
                case "detach-before-release-cleans-state":
                    int index = grid.Children.IndexOf(splitter);
                    grid.Children.Remove(splitter);
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    RaisePointerMoved(splitter, window, pointer, moved.WithY(moved.Y + 30), RawInputModifiers.LeftMouseButton);
                    RaisePointerReleased(splitter, window, pointer, moved.WithY(moved.Y + 30), RawInputModifiers.None);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    grid.Children.Insert(index, splitter);
                    Flush(window);
                    break;
            }

            pointer.Capture(null);
            Flush(window);
            window.Close();
            await run.WaitAsync(ct);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 回归（矩阵 54 + 窗口原点平移 + 窄转宽跨比例，纵向）：保留默认生产适配器，不注入测试替身。
    [AvaloniaTheory]
    [InlineData("zero-vert-horizontal-move", 307)]
    [InlineData("first-plus-10", 297)]
    [InlineData("same-scale-window-translation", 307)]
    [InlineData("cross-dpi-with-window-origin-shift", 297)]
    [InlineData("narrow-to-wide-cross-dpi-default-adapter", 322)]
    public async Task DefaultAdapterCrossDpiPhysicalMappingAndWindowOriginTranslation(string scenario, double expected)
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            bool narrowScenario = scenario == "narrow-to-wide-cross-dpi-default-adapter";
            window.Position = new PixelPoint(0, 0);
            window.Width = narrowScenario ? 800 : 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            if (narrowScenario)
            {
                Click(window, "DirectoryToggle");
                Flush(window);
            }

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            var origin = SplitterHit(splitter, window);
            double firstShift = narrowScenario ? 24 : 25;
            var first = origin.WithY(origin.Y + firstShift);

            window.MouseDown(origin, MouseButton.Left);
            window.MouseMove(first, RawInputModifiers.LeftMouseButton);
            Flush(window);

            if (narrowScenario)
            {
                Assert.Equal(308, row.RequestedHeight.Value);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
            }
            else
            {
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                Assert.Equal(307, row.RequestedHeight.Value);
            }

            double physicalY = window.Position.Y + first.Y * (9d / 8);
            Point releasePoint;

            switch (scenario)
            {
                case "zero-vert-horizontal-move":
                    window.SetRenderScaling(7d / 4);
                    Flush(window);
                    releasePoint = new Point(first.X + 27, (physicalY - window.Position.Y) / (7d / 4));
                    window.MouseMove(releasePoint, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(307, row.RequestedHeight.Value);
                    break;
                case "first-plus-10":
                    window.SetRenderScaling(7d / 4);
                    Flush(window);
                    releasePoint = new Point(first.X, (physicalY - window.Position.Y) / (7d / 4) + 10);
                    window.MouseMove(releasePoint, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(297, row.RequestedHeight.Value);
                    break;
                case "same-scale-window-translation":
                    window.Position = new PixelPoint(0, 180);
                    Flush(window);
                    releasePoint = new Point(first.X + 27, (physicalY - window.Position.Y) / (9d / 8));
                    window.MouseMove(releasePoint, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(307, row.RequestedHeight.Value);
                    break;
                case "cross-dpi-with-window-origin-shift":
                    window.Position = new PixelPoint(0, 180);
                    window.SetRenderScaling(7d / 4);
                    Flush(window);
                    var samePhysical = new Point(first.X + 27, (physicalY - window.Position.Y) / (7d / 4));
                    window.MouseMove(samePhysical, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(307, row.RequestedHeight.Value);
                    releasePoint = samePhysical.WithY(samePhysical.Y + 10);
                    window.MouseMove(releasePoint, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(297, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(297, row.RequestedHeight.Value);
                    break;
                case "narrow-to-wide-cross-dpi-default-adapter":
                    window.SetRenderScaling(7d / 4);
                    window.Width = 1280;
                    Flush(window);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    var narrowSamePhysical = new Point(first.X + 27, (physicalY - window.Position.Y) / (7d / 4));
                    window.MouseMove(narrowSamePhysical, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    releasePoint = narrowSamePhysical.WithY(narrowSamePhysical.Y + 10);
                    window.MouseMove(releasePoint, RawInputModifiers.LeftMouseButton);
                    Flush(window);
                    Assert.Equal(322, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(322, row.RequestedHeight.Value);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            window.MouseUp(releasePoint, MouseButton.Left);
            Flush(window);
            Assert.Equal(expected, window.DisplayOptions.PreviewHeight);
            Assert.Equal(expected, row.RequestedHeight.Value);

            window.Close();
            await run.WaitAsync(ct);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            output.WriteLine($"{scenario}: firstY={first.Y:R} physY={physicalY:R} releaseY={releasePoint.Y:R} saved={saved:R} loaded={loaded:R}");
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 回归（矩阵 43）：通过 Avalonia 原始输入管线投递真实 TouchBegin/TouchUpdate/TouchCancel。
    [AvaloniaTheory]
    [InlineData("owner-touch-cancel", 332)]
    [InlineData("non-owner-touch-cancel-preserves-owner", 307)]
    [InlineData("plain-capture-loss-still-commits", 307)]
    public async Task RawTouchCancelRollsBackInsteadOfCommittingViaCaptureLoss(string scenario, double expected)
    {
        const double prior = 332;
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
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            var origin = SplitterHit(splitter, window);
            var moved = origin.WithY(origin.Y + 25);

            var touchDevice = Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)!;
            var inputRoot = typeof(TopLevel)
                .GetProperty("InputRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(window)!;
            var inputDelegate = (Action<RawInputEventArgs>)typeof(Avalonia.Platform.ITopLevelImpl)
                .GetProperty("Input", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(window.PlatformImpl!)!;
            var rawTouchCtor = typeof(RawTouchEventArgs).GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                [typeof(IInputDevice), typeof(ulong), typeof(IInputRoot), typeof(RawPointerEventType), typeof(Point), typeof(RawInputModifiers), typeof(long)],
                null)!;
            var platformCaptureLost = typeof(TouchDevice).GetMethod(
                "PlatformCaptureLost", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            ulong timestamp = 1;
            void SendTouch(RawPointerEventType type, Point point, long rawId, RawInputModifiers modifiers = RawInputModifiers.None)
            {
                var raw = (RawInputEventArgs)rawTouchCtor.Invoke([touchDevice, timestamp++, inputRoot, type, point, modifiers, rawId]);
                inputDelegate(raw);
            }

            SendTouch(RawPointerEventType.TouchBegin, origin, 1001, RawInputModifiers.LeftMouseButton);
            SendTouch(RawPointerEventType.TouchUpdate, moved, 1001, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            Assert.Equal(307, row.RequestedHeight.Value);

            switch (scenario)
            {
                case "owner-touch-cancel":
                    SendTouch(RawPointerEventType.TouchCancel, moved, 1001);
                    Flush(window);
                    Assert.False(splitter.CancelActiveGesture());
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(prior, row.RequestedHeight.Value);
                    break;
                case "non-owner-touch-cancel-preserves-owner":
                    SendTouch(RawPointerEventType.TouchBegin, origin.WithY(origin.Y - 60), 2002, RawInputModifiers.LeftMouseButton);
                    SendTouch(RawPointerEventType.TouchUpdate, origin.WithY(origin.Y + 90), 2002, RawInputModifiers.LeftMouseButton);
                    SendTouch(RawPointerEventType.TouchCancel, origin.WithY(origin.Y + 90), 2002);
                    Flush(window);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    SendTouch(RawPointerEventType.TouchEnd, moved, 1001);
                    Flush(window);
                    Assert.False(splitter.CancelActiveGesture());
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    break;
                case "plain-capture-loss-still-commits":
                    platformCaptureLost.Invoke(touchDevice, null);
                    Flush(window);
                    Assert.False(splitter.CancelActiveGesture());
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.Equal(307, row.RequestedHeight.Value);
                    SendTouch(RawPointerEventType.TouchEnd, moved, 1001);
                    Flush(window);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            window.Close();
            await run.WaitAsync(ct);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, ct));
            double saved = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
            double loaded = DesktopSettings.GetBrowserDisplay(await new SettingsStore(tmp.Executable, tmp.User).LoadAsync(ct)).PreviewHeight;
            output.WriteLine($"{scenario}: saved={saved:R} loaded={loaded:R}");
            Assert.Equal(expected, saved);
            Assert.Equal(expected, loaded);
        }
        finally
        {
            await ShutdownIfNeededAsync(desktop, run, ct);
        }
    }

    // 回归：带修饰键方向键（含拖动中）不得落入原生 GridSplitter 改行，且不修改 W/L/R。
    [AvaloniaFact]
    public void ModifiedArrowKeysDoNotInvokeNativeGridSplitterResize()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: 332) };
        window.Show();
        try
        {
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            Assert.True(splitter.Focus());

            double initialHeight = row.Height.Value;
            double initialActual = row.ActualHeight;
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            Assert.Equal(332, row.RequestedHeight.Value);

            (Key Key, PhysicalKey Physical, RawInputModifiers Modifiers)[] modifiedArrows =
            [
                (Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Shift),
                (Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Shift),
                (Key.Up, PhysicalKey.ArrowUp, RawInputModifiers.Control),
                (Key.Down, PhysicalKey.ArrowDown, RawInputModifiers.Alt),
                (Key.Right, PhysicalKey.ArrowRight, RawInputModifiers.Shift),
                (Key.Left, PhysicalKey.ArrowLeft, RawInputModifiers.Shift)
            ];

            foreach (var (key, physical, modifiers) in modifiedArrows)
            {
                window.KeyPress(key, modifiers, physical, "");
                Flush(window);
                Assert.Equal(332, window.DisplayOptions.PreviewHeight);
                Assert.Equal(332, row.RequestedHeight.Value);
                Assert.Equal(initialHeight, row.Height.Value);
                Assert.Equal(initialActual, row.ActualHeight);
            }

            // 拖动中按带修饰键和无修饰键方向键同样不得触发原生改行或键步。
            var start = SplitterHit(splitter, window);
            var moved = start.WithY(start.Y + 25);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            double dragHeight = row.Height.Value;
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            window.KeyPress(Key.Up, RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift, PhysicalKey.ArrowUp, "");
            window.KeyPress(Key.Down, RawInputModifiers.LeftMouseButton | RawInputModifiers.Control, PhysicalKey.ArrowDown, "");
            window.KeyPress(Key.Down, RawInputModifiers.LeftMouseButton, PhysicalKey.ArrowDown, "");
            Flush(window);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            Assert.Equal(307, row.RequestedHeight.Value);
            Assert.Equal(dragHeight, row.Height.Value);

            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            window.MouseUp(moved, MouseButton.Left);
            Flush(window);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            Assert.Equal(initialHeight, row.Height.Value);
        }
        finally { window.Close(); }
    }

    // 回归：启用键盘 XY 导航时未按 Enter 保留给焦点导航；Enter 进入调整、Esc（含活动手势）退出调整状态。
    [AvaloniaFact]
    public void XYFocusNavigationRequiresEnterBeforeArrowResizeAndExitsOnEscape()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: 332) };
        window.Show();
        try
        {
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            XYFocus.SetNavigationModes(splitter, XYFocusNavigationModes.Keyboard);
            Assert.True(splitter.Focus());
            double initialHeight = row.Height.Value;

            // 未按 Enter 进入调整状态前，Up 必须留给 XY 焦点导航，不得改高。
            var preEnterUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Up,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(preEnterUp);
            Flush(window);
            Assert.False(preEnterUp.Handled);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
            Assert.Equal(332, row.RequestedHeight.Value);
            Assert.Equal(initialHeight, row.Height.Value);

            // 按 Enter 进入 XY 调整状态后，无修饰 Down 走逻辑键步（8），Shift+Down 不触发原生改行。
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.Enter, "");
            Flush(window);
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
            Flush(window);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);
            Assert.Equal(324, row.RequestedHeight.Value);
            double engagedHeight = row.Height.Value;

            window.KeyPress(Key.Down, RawInputModifiers.Shift, PhysicalKey.ArrowDown, "");
            Flush(window);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);
            Assert.Equal(engagedHeight, row.Height.Value);

            var engagedRight = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Right,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(engagedRight);
            // 左右键只透传给焦点导航，不改高也不触发原生改列。
            Assert.False(engagedRight.Handled);
            Flush(window);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);
            Assert.Equal(engagedHeight, row.Height.Value);

            // 按 Esc 退出 XY 调整状态（消耗此次 Esc）后，再次按 Up 不得改高，且未进入状态时 Esc 不被消耗。
            var disengageEsc = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(disengageEsc);
            Flush(window);
            Assert.True(disengageEsc.Handled);
            var idleEsc = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(idleEsc);
            Assert.False(idleEsc.Handled);
            var afterEscUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Up,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(afterEscUp);
            Flush(window);
            Assert.False(afterEscUp.Handled);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);
            Assert.Equal(engagedHeight, row.Height.Value);

            // 进入调整状态后再起拖，拖动中按 Esc 既取消手势又退出 XY 调整状态。
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.Enter, "");
            Flush(window);
            var start = SplitterHit(splitter, window);
            var moved = start.WithY(start.Y + 25);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.Equal(299, window.DisplayOptions.PreviewHeight);

            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            window.MouseUp(moved, MouseButton.Left);
            Flush(window);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);

            var postDragEscUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Up,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(postDragEscUp);
            Flush(window);
            Assert.False(postDragEscUp.Handled);
            Assert.Equal(324, window.DisplayOptions.PreviewHeight);
        }
        finally { window.Close(); }
    }

    // 回归：常规桌面模式（未开启键盘 XY 导航）下，无修饰左右键不改行也不被分隔条吞掉。
    [AvaloniaFact]
    public void UnmodifiedLeftRightNotSwallowedInDesktopMode()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: 332) };
        window.Show();
        try
        {
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            Assert.True(splitter.Focus());
            double initialHeight = row.Height.Value;

            foreach (Key key in new[] { Key.Left, Key.Right })
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    KeyDeviceType = KeyDeviceType.Keyboard
                };
                splitter.RaiseEvent(args);
                Flush(window);
                Assert.False(args.Handled);
                Assert.Equal(332, window.DisplayOptions.PreviewHeight);
                Assert.Equal(332, row.RequestedHeight.Value);
                Assert.Equal(initialHeight, row.Height.Value);
            }
        }
        finally { window.Close(); }
    }

    // 回归：原始触摸取消订阅仅在触摸手势活动期间存在，鼠标/笔不订阅，且所有手势逻辑终止路径立即退订。
    [AvaloniaTheory]
    [InlineData("mouse-drag-does-not-subscribe")]
    [InlineData("pen-drag-does-not-subscribe")]
    [InlineData("touch-escape-unsubscribes-immediately")]
    [InlineData("touch-focus-loss-unsubscribes-immediately")]
    [InlineData("touch-invisible-unsubscribes-immediately")]
    [InlineData("touch-reset-active-generation-unsubscribes-immediately")]
    [InlineData("touch-raw-cancel-unsubscribes-immediately")]
    [InlineData("touch-release-unsubscribes-immediately")]
    [InlineData("touch-detach-unsubscribes-immediately")]
    public void RawTouchCancelSubscriptionScopedStrictlyToActiveTouchGesture(string scenario)
    {
        const double prior = 332;
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: prior) };
        window.Show();
        try
        {
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var grid = window.FindControl<Grid>("DirectoryPaneGrid")!;
            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var rawSubField = typeof(PreviewGridSplitter).GetField("_rawInputSubscription", BindingFlags.NonPublic | BindingFlags.Instance)!;
            bool HasRawSubscription() => rawSubField.GetValue(splitter) is not null;

            Assert.True(splitter.Focus());
            Assert.False(HasRawSubscription());

            var origin = SplitterHit(splitter, window);
            var moved = origin.WithY(origin.Y + 25);

            if (scenario is "mouse-drag-does-not-subscribe" or "pen-drag-does-not-subscribe")
            {
                var pointerType = scenario == "mouse-drag-does-not-subscribe" ? PointerType.Mouse : PointerType.Pen;
                var pointer = new Avalonia.Input.Pointer(401, pointerType, isPrimary: true);
                pointer.Capture(splitter);
                RaisePointerPressed(splitter, window, pointer, origin, RawInputModifiers.LeftMouseButton);
                RaisePointerMoved(splitter, window, pointer, moved, RawInputModifiers.LeftMouseButton);
                Flush(window);

                Assert.True(splitter.HasActiveGesture);
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                Assert.False(HasRawSubscription());

                RaisePointerReleased(splitter, window, pointer, moved, RawInputModifiers.None);
                pointer.Capture(null);
                Flush(window);
                Assert.False(splitter.HasActiveGesture);
                Assert.False(HasRawSubscription());
                return;
            }

            if (scenario == "touch-raw-cancel-unsubscribes-immediately")
            {
                var touchDevice = Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)!;
                var inputRoot = typeof(TopLevel)
                    .GetProperty("InputRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window)!;
                var inputDelegate = (Action<RawInputEventArgs>)typeof(Avalonia.Platform.ITopLevelImpl)
                    .GetProperty("Input", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(window.PlatformImpl!)!;
                var rawTouchCtor = typeof(RawTouchEventArgs).GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    [typeof(IInputDevice), typeof(ulong), typeof(IInputRoot), typeof(RawPointerEventType), typeof(Point), typeof(RawInputModifiers), typeof(long)],
                    null)!;
                ulong timestamp = 1;
                void SendTouch(RawPointerEventType type, Point point, long rawId, RawInputModifiers modifiers = RawInputModifiers.None)
                {
                    var raw = (RawInputEventArgs)rawTouchCtor.Invoke([touchDevice, timestamp++, inputRoot, type, point, modifiers, rawId]);
                    inputDelegate(raw);
                }

                SendTouch(RawPointerEventType.TouchBegin, origin, 5001, RawInputModifiers.LeftMouseButton);
                SendTouch(RawPointerEventType.TouchUpdate, moved, 5001, RawInputModifiers.LeftMouseButton);
                Flush(window);
                Assert.True(splitter.HasActiveGesture);
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                Assert.True(HasRawSubscription());

                // 在设备触发 PointerCaptureLost 之前，PreProcess 取消手势的同步回调中即应已退订。
                bool? subscriptionDuringCanceled = null;
                var originalCanceled = splitter.Canceled;
                splitter.Canceled = generation =>
                {
                    subscriptionDuringCanceled = HasRawSubscription();
                    return originalCanceled?.Invoke(generation) ?? false;
                };
                try
                {
                    SendTouch(RawPointerEventType.TouchCancel, moved, 5001);
                }
                finally
                {
                    splitter.Canceled = originalCanceled;
                }
                Flush(window);

                Assert.False(splitter.HasActiveGesture);
                Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                Assert.False(HasRawSubscription());
                Assert.Equal(false, subscriptionDuringCanceled);
                return;
            }

            var touchPointer = new Avalonia.Input.Pointer(402, PointerType.Touch, isPrimary: true);
            touchPointer.Capture(splitter);
            RaisePointerPressed(splitter, window, touchPointer, origin, RawInputModifiers.LeftMouseButton);
            RaisePointerMoved(splitter, window, touchPointer, moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.True(splitter.HasActiveGesture);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            Assert.True(HasRawSubscription());

            switch (scenario)
            {
                case "touch-escape-unsubscribes-immediately":
                    var esc = new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        KeyModifiers = KeyModifiers.None,
                        KeyDeviceType = KeyDeviceType.Keyboard
                    };
                    splitter.RaiseEvent(esc);
                    Flush(window);
                    Assert.True(esc.Handled);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    // 尚未松手且仍持有物理指针捕获时，订阅必须已立即释放；后续迟到移动仍被过滤。
                    Assert.False(HasRawSubscription());
                    RaisePointerMoved(splitter, window, touchPointer, moved.WithY(moved.Y + 40), RawInputModifiers.LeftMouseButton);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.False(HasRawSubscription());
                    break;
                case "touch-focus-loss-unsubscribes-immediately":
                    Assert.True(window.FindControl<Button>("PreviewToggle")!.Focus());
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.False(HasRawSubscription());
                    break;
                case "touch-invisible-unsubscribes-immediately":
                    splitter.IsVisible = false;
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.False(HasRawSubscription());
                    break;
                case "touch-reset-active-generation-unsubscribes-immediately":
                    splitter.ResetActiveGeneration();
                    Assert.False(splitter.HasActiveGesture);
                    Assert.False(HasRawSubscription());
                    break;
                case "touch-release-unsubscribes-immediately":
                    RaisePointerReleased(splitter, window, touchPointer, moved, RawInputModifiers.None);
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                    Assert.False(HasRawSubscription());
                    break;
                case "touch-detach-unsubscribes-immediately":
                    int index = grid.Children.IndexOf(splitter);
                    grid.Children.Remove(splitter);
                    Flush(window);
                    Assert.False(splitter.HasActiveGesture);
                    Assert.Equal(prior, window.DisplayOptions.PreviewHeight);
                    Assert.False(HasRawSubscription());
                    grid.Children.Insert(index, splitter);
                    Flush(window);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            touchPointer.Capture(null);
            Flush(window);
            Assert.False(HasRawSubscription());
        }
        finally { window.Close(); }
    }

    // 回归：桌面活动拖动期间不吞带修饰键方向键（如 Shift+Up）和无修饰左右键，同时屏蔽拖动期上下键步。
    [AvaloniaFact]
    public void ActiveDragInDesktopModeDoesNotSwallowModifiedArrowsOrLeftRight()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow { Width = 1280, DisplayOptions = new(PreviewHeight: 332) };
        window.Show();
        try
        {
            window.SetRenderScaling(9d / 8);
            Flush(window);

            var splitter = (PreviewGridSplitter)window.FindControl<GridSplitter>("PreviewSplitter")!;
            var row = PreviewRow(window);
            Assert.True(splitter.Focus());

            var start = SplitterHit(splitter, window);
            var moved = start.WithY(start.Y + 25);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);

            double dragHeight = row.Height.Value;
            Assert.True(splitter.HasActiveGesture);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);
            Assert.Equal(307, row.RequestedHeight.Value);

            (Key Key, KeyModifiers Modifiers)[] passthroughKeys =
            [
                (Key.Up, KeyModifiers.Shift),
                (Key.Down, KeyModifiers.Shift),
                (Key.Down, KeyModifiers.Control),
                (Key.Up, KeyModifiers.Alt),
                (Key.Right, KeyModifiers.Shift),
                (Key.Left, KeyModifiers.Shift),
                (Key.Left, KeyModifiers.None),
                (Key.Right, KeyModifiers.None)
            ];

            foreach (var (key, modifiers) in passthroughKeys)
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = modifiers,
                    KeyDeviceType = KeyDeviceType.Keyboard
                };
                splitter.RaiseEvent(args);
                Flush(window);
                Assert.False(args.Handled);
                Assert.True(splitter.HasActiveGesture);
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                Assert.Equal(307, row.RequestedHeight.Value);
                Assert.Equal(dragHeight, row.Height.Value);
            }

            // 活动拖动期间无修饰上下键应被消耗且不得叠加键步。
            foreach (Key key in new[] { Key.Up, Key.Down })
            {
                var args = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = KeyModifiers.None,
                    KeyDeviceType = KeyDeviceType.Keyboard
                };
                splitter.RaiseEvent(args);
                Flush(window);
                Assert.True(args.Handled);
                Assert.True(splitter.HasActiveGesture);
                Assert.Equal(307, window.DisplayOptions.PreviewHeight);
                Assert.Equal(307, row.RequestedHeight.Value);
                Assert.Equal(dragHeight, row.Height.Value);
            }

            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            window.MouseUp(moved, MouseButton.Left);
            Flush(window);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);

            // XYFocus 已进入调整态且拖动中：带修饰键方向键仍须透传，无修饰上下键仍由调整态消费且不改高，左右键透传。
            XYFocus.SetNavigationModes(splitter, XYFocusNavigationModes.Keyboard);
            Assert.True(splitter.Focus());
            window.KeyPress(Key.Return, RawInputModifiers.None, PhysicalKey.Enter, "");
            Flush(window);

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Flush(window);
            Assert.True(splitter.HasActiveGesture);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            var xyModifiedDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Down,
                KeyModifiers = KeyModifiers.Shift,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(xyModifiedDown);
            Assert.False(xyModifiedDown.Handled);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            var xyEngagedUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Up,
                KeyModifiers = KeyModifiers.None,
                KeyDeviceType = KeyDeviceType.Keyboard
            };
            splitter.RaiseEvent(xyEngagedUp);
            Assert.True(xyEngagedUp.Handled);
            Assert.Equal(307, window.DisplayOptions.PreviewHeight);

            window.KeyPress(Key.Escape, RawInputModifiers.LeftMouseButton, PhysicalKey.Escape, "");
            window.MouseUp(moved, MouseButton.Left);
            Flush(window);
            Assert.Equal(332, window.DisplayOptions.PreviewHeight);
        }
        finally { window.Close(); }
    }

    private static void RaisePointerPressed(Control target, Visual root, IPointer pointer, Point position, RawInputModifiers modifiers)
    {
        var props = new PointerPointProperties(modifiers, PointerUpdateKind.LeftButtonPressed);
        target.RaiseEvent(new PointerPressedEventArgs(target, pointer, root, position, 1, props, KeyModifiers.None));
    }

    private static void RaisePointerMoved(Control target, Visual root, IPointer pointer, Point position, RawInputModifiers modifiers)
    {
        var props = new PointerPointProperties(modifiers, PointerUpdateKind.Other);
        target.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, target, pointer, root, position, 2, props, KeyModifiers.None));
    }

    private static void RaisePointerReleased(Control target, Visual root, IPointer pointer, Point position, RawInputModifiers modifiers)
    {
        var props = new PointerPointProperties(modifiers, PointerUpdateKind.LeftButtonReleased);
        target.RaiseEvent(new PointerReleasedEventArgs(target, pointer, root, position, 3, props, KeyModifiers.None, MouseButton.Left));
    }

    private static void RaisePointerCaptureLost(Control target, IPointer pointer)
    {
        target.RaiseEvent(new PointerCaptureLostEventArgs(target, pointer));
    }

    private static string WriteMinimalPng(string path)
    {
        using var bitmap = new SKBitmap(16, 16, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(new SKColor(180, 200, 220));
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static async Task<double> WaitForSavedPreviewHeightAsync(string settingsPath, double expected, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (File.Exists(settingsPath))
            {
                try
                {
                    using var json = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath, ct));
                    double value = json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
                    if (value == expected)
                        return value;
                }
                catch (IOException)
                {
                }
            }
            await Task.Delay(20, ct);
        }

        using var finalJson = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath, ct));
        return finalJson.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble();
    }

    private static async Task ShutdownIfNeededAsync(DesktopWindows desktop, Task run, CancellationToken ct)
    {
        if (!run.IsCompleted)
        {
            await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
            await run.WaitAsync(ct);
        }
    }

    private static void Click(BrowserWindow window, string buttonName) =>
        window.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Flush(BrowserWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
