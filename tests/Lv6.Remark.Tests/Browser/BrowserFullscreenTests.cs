using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.App;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tests.Snapshots;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>浏览模式全屏查看：覆盖需求 12 条口径与竞态／边界条件。</summary>
// 本类包含多处替换全局 EditorServices.Diagnostics 的诊断验证；SettingsDiagnosticCollection 含 DisableParallelization = true，
// 既隔离全局诊断接收端，也保证与 UiTestCollection 及其他 Avalonia 用例严格串行。
[Collection(SettingsDiagnosticCollection.Name)]
public sealed partial class BrowserFullscreenTests
{
    private static readonly CompositeFormat FullscreenIndexPrefixFormat = CompositeFormat.Parse(Strings.Review_FullscreenIndex);
    private static readonly CompositeFormat MonitorRefitNativeFailedFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefitNativeFailed);
    private static readonly CompositeFormat MonitorRefitNativeExceptionFormat = CompositeFormat.Parse(Strings.Diagnostics_BrowserFullscreenRefitNativeException);

    // 夹具编码只取决于尺寸、颜色与格式，按进程复用：Theory 各行与相邻用例不再重复压同一张大图。
    // 每次取压缩数据的副本，避免用例间共享可变数组。仍各自写文件并走真实解码器。
    private static readonly ConcurrentDictionary<EncodedImageKey, byte[]> EncodedImages = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task EntryButtonOnlyVisibleWhenPreviewShowsImageAndStaysVisibleAtMinimumPreviewHeight()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        Directory.CreateDirectory(files.Directory);
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider)
        {
            Width = 1120,
            Height = 700,
            DisplayOptions = new BrowserDisplayOptions(PreviewHeight: WindowGroupSettings.MinPreviewHeight)
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));
            var button = window.FindControl<Button>("PreviewFullscreen")!;
            Assert.Equal(Strings.Browser_Fullscreen, ToolTip.GetTip(button));
            Assert.Equal(Strings.Browser_Fullscreen, AutomationProperties.GetName(button));

            // 空目录无选中时不可见、不可用。
            Assert.False(button.IsVisible);
            Assert.False(button.IsEnabled);

            string valid = files.Add("a.png", EncodeImage(160, 100, SKColors.SteelBlue, SKEncodedImageFormat.Png));
            string broken = files.Add("b.png", [1, 2, 3, 4, 5]);
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));

            session.SelectInBrowser(valid);
            await WaitForAsync(() => window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);
            window.UpdateLayout();

            Assert.True(button.IsVisible);
            Assert.True(button.IsEnabled);

            // 预览收至最矮（192 DIP）时，按钮仍在预览区范围内且清晰可见。
            var stage = window.FindControl<Border>("PreviewStage")!;
            var topLeft = button.TranslatePoint(default, stage);
            var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), stage);
            Assert.NotNull(topLeft);
            Assert.NotNull(bottomRight);
            Assert.True(button.Bounds.Width > 0 && button.Bounds.Height > 0);
            Assert.True(topLeft.Value.X >= 0 && topLeft.Value.Y >= 0);
            Assert.True(bottomRight.Value.X <= stage.Bounds.Width + 0.5);
            Assert.True(bottomRight.Value.Y <= stage.Bounds.Height + 0.5);

            // 切到坏图：预览区没有成功显示图时按钮隐藏禁用。
            session.SelectInBrowser(broken);
            await WaitForAsync(() => window.FindControl<Image>("PreviewImage")!.Source is null &&
                window.FindControl<TextBlock>("PreviewMessage")!.IsVisible, Ct);
            Assert.False(button.IsVisible);
            Assert.False(button.IsEnabled);

            // 切回正常图后点击按钮进入全屏。
            session.SelectInBrowser(valid);
            await WaitForAsync(() => button.IsVisible && button.IsEnabled, Ct);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => window.FullscreenWindow is not null, Ct);
            Assert.NotNull(window.FullscreenWindow);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1120, 680)]
    [InlineData(780, 460)]
    public async Task BrowserToastStaysAboveShortcutHints(double width, double height)
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string image = files.Add("one.png", EncodeImage(100, 80, SKColors.Teal, SKEncodedImageFormat.Png));
        var window = await OpenWithPreviewAsync(files, new ImageSessionService(), image);
        try
        {
            window.Width = width;
            window.Height = height;
            var host = window.FindControl<ToastHost>("ToastHost")!;
            var hints = window.FindControl<ShortcutHintBar>("ShortcutHints")!;
            var service = new ToastService();
            host.Service = service;
            service.Show(new ToastContent { Text = new string('测', 80), Tone = ToastTone.Warning });
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            var toastBottom = host.TranslatePoint(new Point(0, host.Bounds.Height), window);
            var hintTop = hints.TranslatePoint(default, window);
            Assert.NotNull(toastBottom);
            Assert.NotNull(hintTop);
            Assert.True(toastBottom.Value.Y <= hintTop.Value.Y + 0.5);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenHelpCanBeReopenedAndSpaceZoomEndsOnReleaseOrDeactivation()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string image = files.Add("one.png", EncodeImage(400, 300, SKColors.Teal, SKEncodedImageFormat.Png));
        var window = await OpenWithPreviewAsync(files, new ImageSessionService(), image);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal(Strings.Review_FullscreenHelp, fullscreen.BubbleService.Current?.Content.Detail);
            fullscreen.BubbleService.Dismiss();
            PressKey(fullscreen, Key.F1);
            Assert.Equal(Strings.Review_FullscreenHelp, fullscreen.BubbleService.Current?.Content.Detail);

            PressKey(fullscreen, Key.Space);
            Assert.True(fullscreen.Canvas.IsZoomed);
            fullscreen.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, string.Empty);
            Dispatcher.UIThread.RunJobs();
            Assert.False(fullscreen.Canvas.IsZoomed);

            PressKey(fullscreen, Key.Space);
            Assert.True(fullscreen.Canvas.IsZoomed);
            fullscreen.HandleDeactivated();
            Assert.False(fullscreen.Canvas.IsZoomed);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenDisplaysCenteredFitWithoutUpscalingAndRendersFtifComposite()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        // ProjectRecoveryTests.CreateProject 写出蓝底（source = #0000FF）+ 红成图（composite = #FF0000）。
        string ftif = files.Add("project.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 160));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, ftif);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(WindowState.FullScreen, fullscreen.WindowState);
            Assert.Equal(WindowDecorations.None, fullscreen.WindowDecorations);
            Assert.True(fullscreen.TryFindResource("CanvasBackgroundBrush", fullscreen.ActualThemeVariant, out var canvasBrush));
            Assert.Same(canvasBrush, fullscreen.Background);

            var bitmap = Assert.IsType<WriteableBitmap>(fullscreen.Canvas.Source);
            Assert.Equal(new PixelSize(160, 16), bitmap.PixelSize);

            // 确认显示的是成图（红色），而非底图（蓝色）。
            var pixel = ReadTopLeftPixel(bitmap);
            Assert.Equal((byte)255, pixel.R);
            Assert.Equal((byte)0, pixel.G);
            Assert.Equal((byte)0, pixel.B);

            // 小图按 100% 物理像素居中显示，不放大。
            Assert.Equal(new PixelSize(160, 16), fullscreen.Canvas.FitPixelRect.Size);
            Assert.Equal(160, fullscreen.Canvas.FitRect.Width, 4);
            Assert.Equal(16, fullscreen.Canvas.FitRect.Height, 4);
            Assert.True(fullscreen.Canvas.UsesExactPixelBlit);
            Assert.Equal(fullscreen.Canvas.FitRect, fullscreen.Canvas.DrawRect);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.0, 1.5)]
    [InlineData(1.25, 2.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(2.0, 1.25)]
    public async Task FitLayoutAcrossDpiScalesAndRescalesOnScreenChange(double initialScale, double targetScale)
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(300, 200, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var largeSize = new PixelSize(3200, 2400);
        string large = files.Add("2_large.png", EncodeImage(largeSize.Width, largeSize.Height, SKColors.DarkOrange, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        // 本用例只验证画布在不同缩放下的整数居中：固定逻辑尺寸，显示器对账由 FullscreenWindowRefits… 系列覆盖。
        window.FullscreenMonitorBounds = _ => null;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.SetRenderScaling(initialScale);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            AssertIntegerCenteredFit(fullscreen.Canvas, initialScale, new PixelSize(300, 200), expectUpscale: false);
            Assert.True(fullscreen.Canvas.UsesExactPixelBlit);

            // 拖到另一块缩放不同的屏幕时重新适配，依然按物理像素整数居中。
            fullscreen.SetRenderScaling(targetScale);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AssertIntegerCenteredFit(fullscreen.Canvas, targetScale, new PixelSize(300, 200), expectUpscale: false);
            Assert.True(fullscreen.Canvas.UsesExactPixelBlit);

            // 切到大图：等比缩小完整可见，不裁切，居中且无半像素对齐误差。
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == large && fullscreen.Canvas.Source is not null && !fullscreen.IsLoading, Ct,
                pixels: (long)largeSize.Width * largeSize.Height);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            AssertIntegerCenteredFit(fullscreen.Canvas, targetScale, largeSize, expectUpscale: false);
            Assert.False(fullscreen.Canvas.UsesExactPixelBlit);

            // 大图下再次切换缩放。
            fullscreen.SetRenderScaling(initialScale);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AssertIntegerCenteredFit(fullscreen.Canvas, initialScale, largeSize, expectUpscale: false);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LeftAndRightNavigateOnlyWithinSameFormatFollowingCurrentDisplayOrder()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string tif1 = files.Add("a_first.tif", ProjectRecoveryTests.CreateProject(Ct, width: 40));
        string jpg1 = files.Add("b_photo.jpg", EncodeImage(50, 40, SKColors.Red, SKEncodedImageFormat.Jpeg));
        string png1 = files.Add("c_shot.png", EncodeImage(60, 40, SKColors.Green, SKEncodedImageFormat.Png));
        string tiff2 = files.Add("d_second.tiff", ProjectRecoveryTests.CreateProject(Ct, width: 70));
        string jpeg2 = files.Add("e_photo.jpeg", EncodeImage(80, 40, SKColors.Blue, SKEncodedImageFormat.Jpeg));
        string ftif1 = files.Add("f_doc.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 90));
        string ftif2 = files.Add("g_doc.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 100));

        var session = new ImageSessionService();
        // 按名称降序 + 按格式分组，验证全屏列表严格遵循浏览列表当前显示顺序。
        var options = new BrowserDisplayOptions(SortKey: BrowserSortKey.FileName, SortDescending: true, GroupByFormat: true);
        var window = await OpenWithPreviewAsync(files, session, tiff2, options);
        try
        {
            // 1. 从 .tiff 进入：只在 TIF 组（.tiff 与 .tif）内按降序切换，不跨格式。
            var fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal([tiff2, tif1], fullscreen.NavigationPaths);
            Assert.Equal(tiff2, fullscreen.CurrentPath);

            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == tif1 && !fullscreen.IsLoading, Ct);
            // 全屏期间不动浏览窗的选中项。
            Assert.Equal(tiff2, session.Selection.Path);

            PressKey(fullscreen, Key.Left);
            await WaitForAsync(() => fullscreen.CurrentPath == tiff2 && !fullscreen.IsLoading, Ct);
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);

            // 2. 从 .jpg 进入：只在 JPG 组（.jpeg 与 .jpg）内切换。
            session.SelectInBrowser(jpeg2);
            await WaitForPreviewAsync(window);
            fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal([jpeg2, jpg1], fullscreen.NavigationPaths);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == jpg1 && !fullscreen.IsLoading, Ct);
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);

            // 3. 从 .ftif 进入：只在 FTIF 组内切换，不与 .tif/.tiff 混淆。
            session.SelectInBrowser(ftif2);
            await WaitForPreviewAsync(window);
            fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal([ftif2, ftif1], fullscreen.NavigationPaths);
            Assert.DoesNotContain(tif1, fullscreen.NavigationPaths);
            Assert.DoesNotContain(tiff2, fullscreen.NavigationPaths);
            Assert.DoesNotContain(png1, fullscreen.NavigationPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BoundaryNavigationShowsWrapConfirmationDialogAndRespectsYesAndNo()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_first.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        string middle = files.Add("2_middle.png", EncodeImage(110, 80, SKColors.Green, SKEncodedImageFormat.Png));
        string last = files.Add("3_last.png", EncodeImage(120, 80, SKColors.Blue, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);

            // 第一张按 ←：弹出确认框，点「否」留在原地。
            PressKey(fullscreen, Key.Left);
            var dialog = await WaitForOwnedDialogAsync(fullscreen);
            Assert.Contains(Strings.Browser_FullscreenAtFirst, CollectDialogTexts(dialog));
            ClickDialogButton(dialog, Strings.Dialog_No);
            await WaitForAsync(() => !fullscreen.OwnedWindows.Any(w => w.IsVisible), Ct);
            Assert.Equal(first, fullscreen.CurrentPath);
            Assert.Equal(0, fullscreen.CurrentIndex);

            // 再次按 ←，点「是」跳到最后一张。
            PressKey(fullscreen, Key.Left);
            dialog = await WaitForOwnedDialogAsync(fullscreen);
            // 弹窗打开期间重复按方向键不会叠出第二个弹窗。
            PressKey(fullscreen, Key.Left);
            Assert.Single(fullscreen.OwnedWindows, w => w.IsVisible);
            ClickDialogButton(dialog, Strings.Dialog_Yes);
            await WaitForAsync(() => fullscreen.CurrentPath == last && !fullscreen.IsLoading, Ct);
            Assert.Equal(2, fullscreen.CurrentIndex);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, 3, 3), fullscreen.BubbleService.Current?.Content.Text);
            Assert.Equal("3_last.png", fullscreen.BubbleService.Current?.Content.InlineEllipsis);

            // 最后一张按 →：弹出确认框，点「否」留在原地。
            PressKey(fullscreen, Key.Right);
            dialog = await WaitForOwnedDialogAsync(fullscreen);
            Assert.Contains(Strings.Browser_FullscreenAtLast, CollectDialogTexts(dialog));
            ClickDialogButton(dialog, Strings.Dialog_No);
            await WaitForAsync(() => !fullscreen.OwnedWindows.Any(w => w.IsVisible), Ct);
            Assert.Equal(last, fullscreen.CurrentPath);

            // 再次按 →，点「是」回到第一张。
            PressKey(fullscreen, Key.Right);
            dialog = await WaitForOwnedDialogAsync(fullscreen);
            ClickDialogButton(dialog, Strings.Dialog_Yes);
            await WaitForAsync(() => fullscreen.CurrentPath == first && !fullscreen.IsLoading, Ct);
            Assert.Equal(0, fullscreen.CurrentIndex);
            Assert.NotEqual(middle, fullscreen.CurrentPath);
        }
        finally
        {
            window.Close();
        }
    }

    // 集成复审 P2-1：无参二次启动要激活浏览模式当前最上层的可见窗口，判断放在浏览窗里，这里覆盖三种状态。

    [AvaloniaFact]
    public async Task ActivationTargetIsTheBrowserWindowItselfWhileNoFullscreenIsVisible()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string only = files.Add("1_first.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, only);
        try
        {
            // 尚未进入全屏：目标就是浏览窗。
            Assert.Null(window.FullscreenWindow);
            Assert.Same(window, window.GetActivationTarget());

            var fullscreen = await OpenFullscreenAsync(window);
            Assert.NotSame(window, window.GetActivationTarget());
            Assert.Equal(only, fullscreen.CurrentPath);

            // 退出全屏后回到浏览窗。
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Assert.Same(window, window.GetActivationTarget());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ActivationTargetIsTheVisibleFullscreenWindow()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_first.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        string second = files.Add("2_second.png", EncodeImage(110, 80, SKColors.Green, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            Assert.True(fullscreen.IsVisible);
            Assert.Same(fullscreen, window.GetActivationTarget());

            // 全屏内切换图片不改变目标。
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && !fullscreen.IsLoading, Ct);
            Assert.Same(fullscreen, window.GetActivationTarget());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ActivationTargetIsTheBoundaryConfirmDialogWhileItIsVisible()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        // 到头确认框只在同格式不少于两张时弹出。
        string first = files.Add("1_first.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        _ = files.Add("2_second.png", EncodeImage(110, 80, SKColors.Green, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);

            // 第一张按 ← 弹出到头确认框：可见期间它是目标，而不是它背后的全屏窗。
            PressKey(fullscreen, Key.Left);
            var dialog = await WaitForOwnedDialogAsync(fullscreen);
            Assert.True(dialog.IsVisible);
            Assert.Same(dialog, window.GetActivationTarget());

            // 点「否」关闭确认框后回到全屏窗。
            ClickDialogButton(dialog, Strings.Dialog_No);
            await WaitForAsync(() => !fullscreen.OwnedWindows.Any(w => w.IsVisible), Ct);
            Assert.Same(fullscreen, window.GetActivationTarget());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ParameterlessSecondLaunchActivatesFullscreenAndConfirmDialogInsteadOfRaisingBrowserOverThem()
    {
        using var reduced = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = Ct;
        string first = Path.Combine(tmp.Root, "1_first.png");
        string second = Path.Combine(tmp.Root, "2_second.png");
        await File.WriteAllBytesAsync(first, EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png), ct);
        await File.WriteAllBytesAsync(second, EncodeImage(110, 80, SKColors.Green, SKEncodedImageFormat.Png), ct);
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var activated = new List<Window>();
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0", activateWindow: activated.Add);
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.Height = 700;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 没有全屏：仍激活浏览窗。
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(window, Assert.Single(activated));

            window.SelectTile(first);
            await WaitForPreviewAsync(window);
            var fullscreen = await OpenFullscreenAsync(window);

            // 全屏可见：激活全屏窗，浏览窗不被提前。
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(fullscreen, Assert.Single(activated));
            Assert.True(fullscreen.IsVisible);

            // 到头确认框可见：激活确认框。
            PressKey(fullscreen, Key.Left);
            var dialog = await WaitForOwnedDialogAsync(fullscreen);
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(dialog, Assert.Single(activated));

            // 确认框关闭后回到全屏窗；退出全屏后回到浏览窗。
            ClickDialogButton(dialog, Strings.Dialog_No);
            await WaitForAsync(() => !fullscreen.OwnedWindows.Any(w => w.IsVisible), Ct);
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(fullscreen, Assert.Single(activated));

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(window, Assert.Single(activated));

            window.Close();
            await run.WaitAsync(ct);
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

    [AvaloniaFact]
    public async Task PrimaryLogsTheSecondaryForegroundGrantBeforeActivatingTheTargetWindow()
    {
        using var reduced = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = Ct;
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        string scope = $"lv6-test-{Guid.NewGuid():N}";
        using var broker = new InstanceBroker(scope);
        var trace = new List<string>();
        var desktop = new DesktopWindows(() => { }, broker, store, diagnostics, initial, "0.1.0",
            activateWindow: _ => trace.Add("activate"));
        var diagnosticsScope = DiagnosticsSinkScope.Install(e =>
        {
            if (e.Source == nameof(InstanceBroker) && e.Operation?.Result is { } result)
            {
                trace.Add(result);
            }
        });
        Task? run = null;
        try
        {
            run = desktop.RunAsync(null);
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            // 启动时浏览窗自己激活过一次，不在这条链路里。
            trace.Clear();

            // 已授权：主实例先记下结果，再去激活目标窗口。
            Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(InstanceRequest.ForPath(null), ct, scope,
                new InstanceForegroundPermission(_ => ((uint?)4242, null), _ => null)));
            Assert.Equal(["foreground-permission-granted", "activate"], await WaitForTraceAsync(2, trace, desktop, ct));

            // 被拒：警告带上系统错误码，转交的请求照常执行。
            trace.Clear();
            Assert.Equal((byte)1, await InstanceBroker.TryForwardAsync(InstanceRequest.ForPath(null), ct, scope,
                new InstanceForegroundPermission(_ => ((uint?)77, null), _ => 5)));
            Assert.Equal(["foreground-permission-denied", "activate"], await WaitForTraceAsync(2, trace, desktop, ct));

            desktop.Browser.Close();
            await run.WaitAsync(ct);
        }
        finally
        {
            diagnosticsScope.Dispose();
            if (run is { IsCompleted: false })
            {
                await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(ct);
                await run.WaitAsync(ct);
            }
        }
    }

    private static async Task<string[]> WaitForTraceAsync(int expected, List<string> trace, DesktopWindows desktop, CancellationToken ct)
    {
        try
        {
            await WaitForAsync(() => trace.Count >= expected, ct);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"等不到 {expected} 条记录，实际 [{string.Join(" | ", trace)}]；浏览窗可见={desktop.Browser.IsVisible}，编辑窗可见={desktop.Editor.IsVisible}");
        }

        return [.. trace];
    }

    [AvaloniaFact]
    public async Task SecondLaunchWithAPathStillRaisesTheBrowserFirstAndNavigatesAsBefore()
    {
        using var reduced = new MotionOverride(true);
        using var tmp = new TemporaryDirectory();
        var ct = Ct;
        string first = Path.Combine(tmp.Root, "1_first.png");
        string second = Path.Combine(tmp.Root, "2_second.png");
        await File.WriteAllBytesAsync(first, EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png), ct);
        await File.WriteAllBytesAsync(second, EncodeImage(110, 80, SKColors.Green, SKEncodedImageFormat.Png), ct);
        var store = new SettingsStore(tmp.Executable, tmp.User);
        var initial = await store.LoadAsync(ct);
        await using var diagnostics = new FileEditorDiagnosticsSink(tmp.Executable, tmp.User, "0.1.0");
        var activated = new List<Window>();
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial with
        {
            Files = initial.Files with { LastFolder = tmp.Root }
        }, "0.1.0", activateWindow: activated.Add);
        var run = desktop.RunAsync(null);
        try
        {
            await desktop.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(ct);
            var window = desktop.Browser;
            window.Width = 1280;
            window.Height = 700;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.SelectTile(first);
            await WaitForPreviewAsync(window);
            var fullscreen = await OpenFullscreenAsync(window);

            // 带文件路径的请求保持原行为：先提前浏览窗，再按导航打开该文件（浏览挂起时全屏随之关闭）。
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, second).WaitAsync(ct);
            Assert.Equal<Window>([window, desktop.Editor], activated);
            Assert.True(desktop.Editor.IsVisible);
            Assert.False(window.IsVisible);
            Assert.False(fullscreen.IsVisible);

            // 编辑窗可见时，无参二次启动仍优先激活编辑窗（保留既有顺序）。
            activated.Clear();
            await desktop.EnqueueAsync(NavigationReason.Pipe, null).WaitAsync(ct);
            Assert.Same(desktop.Editor, Assert.Single(activated));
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

    [AvaloniaFact]
    public async Task SingleImageOfFormatDoesNotShowBoundaryDialogAndReShowsBubble()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string onlyPng = files.Add("only.png", EncodeImage(100, 80, SKColors.Purple, SKEncodedImageFormat.Png));
        _ = files.Add("other1.jpg", EncodeImage(100, 80, SKColors.Gray, SKEncodedImageFormat.Jpeg));
        _ = files.Add("other2.jpg", EncodeImage(100, 80, SKColors.Black, SKEncodedImageFormat.Jpeg));

        var bubbleGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, onlyPng);
        window.FullscreenBubbleDelay = bubbleGate.DelayAsync;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            Assert.Equal("only.png", fullscreen.BubbleService.Current!.Content.InlineEllipsis);

            // 释放进入气泡的 2 秒计时让气泡消失。
            await bubbleGate.WaitForPendingAsync(1, Ct);
            bubbleGate.ReleaseNext();
            await WaitForAsync(() => fullscreen.BubbleService.Current is null, Ct);

            // 仅 1 张时按 ←、→ 都不弹窗，但会再次显示气泡。
            PressKey(fullscreen, Key.Left);
            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            Assert.DoesNotContain(fullscreen.OwnedWindows, w => w.IsVisible);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, 1, 1), fullscreen.BubbleService.Current!.Content.Text);
            Assert.Equal("only.png", fullscreen.BubbleService.Current!.Content.InlineEllipsis);

            await bubbleGate.WaitForPendingAsync(1, Ct);
            bubbleGate.ReleaseNext();
            await WaitForAsync(() => fullscreen.BubbleService.Current is null, Ct);

            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            Assert.DoesNotContain(fullscreen.OwnedWindows, w => w.IsVisible);
            Assert.Equal("only.png", fullscreen.BubbleService.Current!.Content.InlineEllipsis);
        }
        finally
        {
            bubbleGate.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BubbleShowsIndexAndFilenameOnlyWithMiddleEllipsisAndResetsTimerOnSwitch()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string longName = "2_document_level6_very_long_original_screenshot_gallery_collection_detail_description_output_part_001_final_verified_copy.png";
        string first = files.Add("1_short.png", EncodeImage(120, 80, SKColors.Teal, SKEncodedImageFormat.Png));
        string second = files.Add(longName, EncodeImage(120, 80, SKColors.Coral, SKEncodedImageFormat.Png));

        var bubbleGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        window.FullscreenBubbleDelay = bubbleGate.DelayAsync;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 900;
            fullscreen.Height = 600;
            fullscreen.UpdateLayout();

            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            var firstState = fullscreen.BubbleService.Current!;
            Assert.Equal(BrowserFullscreenWindow.BubbleDuration, firstState.Content.Duration);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, 1, 2), firstState.Content.Text);
            Assert.Equal("1_short.png", firstState.Content.InlineEllipsis);
            Assert.DoesNotContain(files.Directory, firstState.Content.InlineEllipsis!);
            Assert.DoesNotContain(Path.DirectorySeparatorChar, firstState.Content.InlineEllipsis!);

            var firstTimer = await bubbleGate.WaitForEntryAsync(0, Ct);

            // 在第一条气泡 2 秒到期前切换到第二张：旧计时被取消，内容更新并重新计时。
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second &&
                fullscreen.BubbleService.Current?.Content.InlineEllipsis == longName, Ct);
            Assert.True(firstTimer.Token.IsCancellationRequested);

            var secondTimer = await bubbleGate.WaitForEntryAsync(1, Ct);
            Assert.Equal(BrowserFullscreenWindow.BubbleDuration, secondTimer.Duration);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, 2, 2), fullscreen.BubbleService.Current!.Content.Text);
            Assert.Equal(Strings.Review_FullscreenHelp, fullscreen.BubbleService.Current!.Content.Detail);

            // 气泡位于下方居中，且长文件名在中间省略（不带路径）。
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(HorizontalAlignment.Center, fullscreen.BubbleHost.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Bottom, fullscreen.BubbleHost.VerticalAlignment);
            Assert.True(fullscreen.BubbleHost.MaxSurfaceWidth <= 640);
            var ellipsis = fullscreen.BubbleHost.GetVisualDescendants().OfType<MiddleEllipsisText>()
                .First(control => control.Name == "InlineEllipsisText");
            Assert.Contains('…', ellipsis.FittedText);
            Assert.EndsWith(".png", ellipsis.FittedText);

            // 第二条气泡尚未到期前一直保持可见，放行后自动消失。
            Assert.NotNull(fullscreen.BubbleService.Current);
            secondTimer.Complete();
            await WaitForAsync(() => fullscreen.BubbleService.Current is null, Ct);
        }
        finally
        {
            bubbleGate.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LongPressZooms2xAtPointerMovesWithPointerClampsOutsideAndResetsOnReleaseOrDeactivate()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.png", EncodeImage(400, 300, SKColors.RoyalBlue, SKEncodedImageFormat.Png));
        _ = files.Add("2.png", EncodeImage(400, 300, SKColors.Gold, SKEncodedImageFormat.Png));

        var pressGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        window.FullscreenLongPressDelay = pressGate.DelayAsync;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var canvas = fullscreen.Canvas;
            var fit = canvas.FitRect;
            Assert.Equal(new Size(400, 300), fit.Size);

            // 1. 普通单击（未满 300ms 松开）：不放大，也不翻页。
            var center = fit.Center;
            fullscreen.MouseMove(center);
            fullscreen.MouseDown(center, MouseButton.Left);
            var shortTimer = await pressGate.WaitForEntryAsync(0, Ct);
            Assert.Equal(BrowserFullscreenCanvas.LongPressDuration, shortTimer.Duration);
            fullscreen.MouseUp(center, MouseButton.Left);
            Assert.True(shortTimer.Token.IsCancellationRequested);
            Assert.False(canvas.IsZoomed);
            Assert.Equal(first, fullscreen.CurrentPath);

            // 2. 按住未满 300ms 且移动超过 4 DIP：取消长按，不进入放大。
            var driftStart = new Point(fit.Left + 50, fit.Top + 50);
            fullscreen.MouseMove(driftStart);
            fullscreen.MouseDown(driftStart, MouseButton.Left);
            var driftTimer = await pressGate.WaitForEntryAsync(1, Ct);
            fullscreen.MouseMove(new Point(driftStart.X + 8, driftStart.Y), RawInputModifiers.LeftMouseButton);
            Assert.True(driftTimer.Token.IsCancellationRequested);
            Assert.False(canvas.IsZoomed);
            fullscreen.MouseUp(new Point(driftStart.X + 8, driftStart.Y), MouseButton.Left);

            // 3. 长按满 300ms（抖动 <= 4 DIP）：进入 2 倍放大，按下点图像内容保持在指针下方。
            var pressPoint = new Point(fit.Left + 120, fit.Top + 90);
            fullscreen.MouseMove(pressPoint);
            fullscreen.MouseDown(pressPoint, MouseButton.Left);
            var zoomTimer = await pressGate.WaitForEntryAsync(2, Ct);
            var slightMove = new Point(pressPoint.X + 2, pressPoint.Y + 1);
            fullscreen.MouseMove(slightMove, RawInputModifiers.LeftMouseButton);
            Assert.False(zoomTimer.Token.IsCancellationRequested);
            Assert.False(canvas.IsZoomed);

            zoomTimer.Complete();
            await WaitForAsync(() => canvas.IsZoomed, Ct);
            AssertZoomInvariant(fit, canvas.DrawRect, slightMove);
            Assert.Equal(slightMove, canvas.ZoomCenter);

            // 4. 长按期间移动鼠标，放大中心跟着走。
            var moved = new Point(fit.Left + 280, fit.Top + 210);
            fullscreen.MouseMove(moved, RawInputModifiers.LeftMouseButton);
            Assert.Equal(moved, canvas.ZoomCenter);
            AssertZoomInvariant(fit, canvas.DrawRect, moved);

            // 5. 指针移到图外留白处，中心钳制到图上最近点。
            var outside = new Point(fit.Left - 80, fit.Bottom + 60);
            fullscreen.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            var expectedClamped = new Point(fit.Left, fit.Bottom);
            Assert.Equal(expectedClamped, canvas.ZoomCenter);
            AssertZoomInvariant(fit, canvas.DrawRect, expectedClamped);

            // 6. 松开左键立即回到正常显示。
            fullscreen.MouseUp(outside, MouseButton.Left);
            Assert.False(canvas.IsZoomed);
            Assert.Equal(fit, canvas.DrawRect);

            // 7. 再次长按放大后，窗口失活（CancelZoom / Deactivated）立即退出放大。
            fullscreen.MouseMove(center);
            fullscreen.MouseDown(center, MouseButton.Left);
            var deactivateTimer = await pressGate.WaitForEntryAsync(3, Ct);
            deactivateTimer.Complete();
            await WaitForAsync(() => canvas.IsZoomed, Ct);
            fullscreen.HandleDeactivated();
            Assert.False(canvas.IsZoomed);
            Assert.Equal(fit, canvas.DrawRect);
            fullscreen.MouseUp(center, MouseButton.Left);

            // 8. 没要求的功能不得触发：滚轮不缩放不翻页。
            fullscreen.MouseWheel(center, new Vector(0, 1));
            fullscreen.MouseWheel(center, new Vector(0, -1));
            Assert.False(canvas.IsZoomed);
            Assert.Equal(first, fullscreen.CurrentPath);
        }
        finally
        {
            pressGate.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExitViaEscapeAndButtonSyncsSelectionRestoresPreviewZoomAndPreservesSettingsWidthMemory()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 120));
        string second = files.Add("2.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 160));
        string third = files.Add("3.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 200));
        byte[] originalFirstBytes = File.ReadAllBytes(first);
        byte[] originalSecondBytes = File.ReadAllBytes(second);

        var session = new ImageSessionService();
        int openRequests = 0;
        var initialOptions = new BrowserDisplayOptions(DirectoryWidth: 260, PreviewHeight: 520);
        var window = await OpenWithPreviewAsync(files, session, first, initialOptions, new Size(980, 680));
        window.EditRequested = (_, _) =>
        {
            openRequests++;
            return Task.CompletedTask;
        };
        try
        {
            window.SetRenderScaling(1.25);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // 请求高 520 超过 680 高窗口的纵向预算：可见高（标题 + 内容）确实被夹紧，第 3 步验证的才是「被夹紧的高度不写盘」。
            var previewRows = window.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions;
            double visiblePreviewHeight = previewRows[2].ActualHeight + previewRows[3].ActualHeight;
            Assert.True(visiblePreviewHeight > 0 && visiblePreviewHeight < 520, $"Expected a constrained preview, got {visiblePreviewHeight}.");

            // 把浏览窗预览缩放到自定义比例，并记录进入前状态与设置宽度记忆。
            var zoomIn = window.GetVisualDescendants().OfType<Button>()
                .First(button => Equals(AutomationProperties.GetName(button), Strings.Browser_ZoomIn));
            zoomIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            zoomIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string zoomBefore = window.FindControl<TextBlock>("ZoomLabel")!.Text!;
            double previewHeightBefore = window.DisplayOptions.PreviewHeight;
            double directoryWidthBefore = window.DisplayOptions.DirectoryWidth;
            var windowStateBefore = window.WindowState;

            // 1. 进入全屏，切到第 2 张，全屏期间不改浏览窗选中项，Esc 退出后同步到第 2 张。
            var fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && !fullscreen.IsLoading, Ct);
            Assert.Equal(first, session.Selection.Path);
            Assert.Equal(previewHeightBefore, window.DisplayOptions.PreviewHeight);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            await WaitForAsync(() => session.Selection.Path == second &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);

            Assert.Equal(windowStateBefore, window.WindowState);
            Assert.Equal(previewHeightBefore, window.DisplayOptions.PreviewHeight);
            Assert.Equal(directoryWidthBefore, window.DisplayOptions.DirectoryWidth);
            Assert.Equal(zoomBefore, window.FindControl<TextBlock>("ZoomLabel")!.Text);

            // 2. 再次进入全屏，切到第 3 张，点右上角「退出全屏」按钮退出。
            fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal(Strings.Browser_ExitFullscreen, ToolTip.GetTip(fullscreen.ExitButton));
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == third && !fullscreen.IsLoading, Ct);
            fullscreen.ExitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            await WaitForAsync(() => session.Selection.Path == third &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);

            Assert.Equal(previewHeightBefore, window.DisplayOptions.PreviewHeight);
            Assert.Equal(directoryWidthBefore, window.DisplayOptions.DirectoryWidth);
            Assert.Equal(zoomBefore, window.FindControl<TextBlock>("ZoomLabel")!.Text);

            // 3. 锁住设置持久化：全屏往返不会把被纵向预算夹紧的高度写进 DesktopSettings
            //    （73 号提案：记忆的是请求高 previewHeight，旧键 previewWidth 原样保留、两键不互写）。
            using var root = new TemporaryDirectory();
            var store = new SettingsStore(root.Executable, root.User);
            var settings = await store.LoadAsync(Ct);
            var captured = DesktopSettings.Capture(settings, DesktopSettings.CreateEditorOptions(settings),
                window.DisplayOptions, null, null, settings.LogLevel);
            await store.SaveAsync(captured, Ct);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, Ct));
            Assert.Equal(previewHeightBefore, json.RootElement.GetProperty("windows").GetProperty("previewHeight").GetDouble());
            Assert.Equal(420, json.RootElement.GetProperty("windows").GetProperty("previewWidth").GetDouble());
            Assert.Equal(directoryWidthBefore, json.RootElement.GetProperty("windows").GetProperty("directoryWidth").GetDouble());

            // 4. 规约 I1：只读，不改文件、不建编辑会话、不触发打开编辑。
            Assert.Equal(originalFirstBytes, File.ReadAllBytes(first));
            Assert.Equal(originalSecondBytes, File.ReadAllBytes(second));
            Assert.Null(session.Active);
            Assert.Equal(0, openRequests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExternalRequestsCloseFullscreenFirstAndDoNotSwallowRequest()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("folderA/1.png", EncodeImage(100, 80, SKColors.Navy, SKEncodedImageFormat.Png));
        string second = files.Add("folderA/2.png", EncodeImage(100, 80, SKColors.Maroon, SKEncodedImageFormat.Png));
        string otherFolderImage = files.Add("folderB/3.png", EncodeImage(100, 80, SKColors.Olive, SKEncodedImageFormat.Png));
        string folderA = Path.GetDirectoryName(first)!;
        string folderB = Path.GetDirectoryName(otherFolderImage)!;

        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider) { Width = 1120, Height = 700 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(folderA, Ct));
            session.SelectInBrowser(first);
            await WaitForPreviewAsync(window);

            // 1. 收到外部打开文件请求（BeginOpen）：先退出全屏，且不吞掉 PendingOpenPath，也不把选中改回全屏里的 second。
            var fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && !fullscreen.IsLoading, Ct);
            session.BeginOpen(otherFolderImage);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Assert.Equal(Path.GetFullPath(otherFolderImage), session.PendingOpenPath);
            Assert.Equal(first, session.Selection.Path);
            session.CancelOpen();

            // 2. 进入编辑器（SuspendBrowsing）：先退出全屏。
            await WaitForPreviewAsync(window);
            _ = await OpenFullscreenAsync(window);
            window.SuspendBrowsing();
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            window.ResumeBrowsing();
            await WaitForPreviewAsync(window);

            // 3. 返回浏览／切目录（OpenFolderAsync）：先退出全屏再正常打开新目录。
            _ = await OpenFullscreenAsync(window);
            Assert.True(await window.OpenFolderAsync(folderB, Ct));
            Assert.Null(window.FullscreenWindow);
            Assert.Equal(Path.GetFullPath(folderB), session.Folder.Directory);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LargeImageLoadsWithoutBlockingNavigation()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        var largeSize = new PixelSize(12000, 8000);
        string large = files.Add("2.png", EncodeImage(largeSize.Width, largeSize.Height, SKColors.Green, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            Assert.Equal(large, fullscreen.CurrentPath);
            Assert.True(fullscreen.IsLoading);
            Assert.Equal("2.png", fullscreen.BubbleService.Current?.Content.InlineEllipsis);
            PressKey(fullscreen, Key.Left);
            Assert.Equal(first, fullscreen.CurrentPath);
            PressKey(fullscreen, Key.Right);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(ImageLoadBudget.ForPixels((long)largeSize.Width * largeSize.Height));
            while (fullscreen.IsLoading || fullscreen.Canvas.Source is null)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15, timeout.Token);
            }
            Assert.Equal(large, fullscreen.CurrentPath);
            Assert.Equal(largeSize, fullscreen.Canvas.Source!.PixelSize);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenNavigationSharesPreviewCacheOnReturn()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        string second = files.Add("2.png", EncodeImage(120, 90, SKColors.Green, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);
            var bitmap = fullscreen.Canvas.Source;
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => session.Selection.Path == second && window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);
            Assert.Same(bitmap, window.FindControl<Image>("PreviewImage")!.Source);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// 设计说明：Avalonia 的 Grid 把各窗共用的定义暂存数组留在自己的扩展数据里，
    /// 长驻的浏览窗因此引用过已关闭全屏窗里的行列定义（定义的 Parent 指回全屏窗内的 Grid）。
    /// 全屏窗里不能再有带行列定义的 Grid，关闭后必须能被回收。
    /// </summary>
    [AvaloniaFact]
    public async Task ClosedFullscreenWindowIsCollectableWhileTheBrowserWindowStaysOpen()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_document_level6_long_file_name_for_the_inline_row.png",
            EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        var bubbleGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        window.FullscreenBubbleDelay = bubbleGate.DelayAsync;
        try
        {
            WeakReference handle = await ShowBubbleAndCloseFullscreenAsync(window);

            ForceFullCollection();

            Assert.False(handle.IsAlive, "已关闭的全屏窗在强制回收后仍然存活：还有别的对象引用着它。");
        }
        finally
        {
            bubbleGate.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenWindowHostsNoGridWithRowOrColumnDefinitions()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_document_level6_long_file_name_for_the_inline_row.png",
            EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        var bubbleGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        window.FullscreenBubbleDelay = bubbleGate.DelayAsync;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 900;
            fullscreen.Height = 600;

            // 文件名气泡带说明行，气泡宿主里的两处行列布局都真实排过版。
            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // 气泡表面与说明行真实进入过可视化树，否则下面的检查什么也没查。
            Assert.Contains(fullscreen.BubbleHost.GetVisualDescendants(),
                visual => visual is Border { Name: "Surface", IsVisible: true } ||
                          visual is TextBlock { Name: "InlinePrefix" });

            var grids = new List<Grid>();
            if (fullscreen.Content is Grid root)
                grids.Add(root);
            grids.AddRange(fullscreen.GetVisualDescendants().OfType<Grid>());
            Assert.Contains(grids, grid => ReferenceEquals(grid.Parent, fullscreen));
            var withDefinitions = grids
                .Where(grid => grid.ColumnDefinitions.Count + grid.RowDefinitions.Count > 0)
                .Select(grid => $"{grid.Name}(Type={grid.GetType().Name}, Columns={grid.ColumnDefinitions.Count}, Rows={grid.RowDefinitions.Count})")
                .ToList();
            Assert.True(withDefinitions.Count == 0,
                $"全屏窗里出现了带行列定义的 Grid，关闭后会被别的窗口引用：{string.Join("; ", withDefinitions)}");
        }
        finally
        {
            bubbleGate.ReleaseAll();
            window.Close();
        }
    }

    private static async Task<WeakReference> ShowBubbleAndCloseFullscreenAsync(BrowserWindow window)
    {
        var fullscreen = await OpenFullscreenAsync(window);
        fullscreen.Width = 900;
        fullscreen.Height = 600;

        await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
        fullscreen.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        PressKey(fullscreen, Key.Escape);
        await WaitForAsync(() => window.FullscreenWindow is null, Ct);
        Dispatcher.UIThread.RunJobs();

        var handle = new WeakReference(fullscreen);
        // 测试自身不留任何指向全屏窗的强引用。
        fullscreen = null!;
        return handle;
    }

    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [AvaloniaFact]
    public async Task RapidSwitchingAndSlowDecodeShowBubbleDuringLoadUseLastTargetAndDisposeBitmaps()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        string second = files.Add("2.png", EncodeImage(120, 90, SKColors.Green, SKEncodedImageFormat.Png));
        string third = files.Add("3.png", EncodeImage(140, 100, SKColors.Blue, SKEncodedImageFormat.Png));

        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first, importer: importer);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);

            // 拦截第 2 张的解码，验证加载中就显示第 5 条气泡、且不阻塞 UI。
            var secondStarted = importer.BlockPath(second);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && fullscreen.IsLoading, Ct);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, 2, 3), fullscreen.BubbleService.Current?.Content.Text);
            Assert.Equal("2.png", fullscreen.BubbleService.Current?.Content.InlineEllipsis);

            var secondCall = await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            // 在第 2 张尚未解码完成时快速按 → 切到第 3 张：旧请求取消，最后一次生效。
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == third, Ct);
            Assert.True(secondCall.Token.IsCancellationRequested);
            Assert.Equal("3.png", fullscreen.BubbleService.Current?.Content.InlineEllipsis);

            // 释放第 2 张（即使它无视取消返回一个延迟结果），第 3 张仍胜出且不显示错图。
            secondCall.Release();
            await WaitForAsync(() => !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);
            Assert.Equal(third, fullscreen.CurrentPath);
            var displayed = Assert.IsType<WriteableBitmap>(fullscreen.Canvas.Source);
            Assert.Equal(new PixelSize(140, 100), displayed.PixelSize);
            Assert.Equal(1, fullscreen.ActiveOwnedBitmapCount);

            // 退出后立即释放所持有位图。
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Assert.Equal(0, fullscreen.ActiveOwnedBitmapCount);
            window.Close();
            Assert.ThrowsAny<Exception>(() =>
            {
                using var _ = displayed.Lock();
            });
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrokenOrDeletedImageShowsErrorAndStaysNavigable()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string valid1 = files.Add("1_ok.png", EncodeImage(100, 80, SKColors.SeaGreen, SKEncodedImageFormat.Png));
        string broken = files.Add("2_bad.png", [0x11, 0x22, 0x33, 0x44]);
        string deleted = files.Add("3_gone.png", EncodeImage(100, 80, SKColors.SlateBlue, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, valid1);
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);

            // 切到坏图：显示错误提示，不闪退、不自动退出，仍可继续切换。
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == broken && !fullscreen.IsLoading, Ct);
            Assert.NotNull(window.FullscreenWindow);
            Assert.Null(fullscreen.Canvas.Source);
            Assert.False(string.IsNullOrWhiteSpace(fullscreen.StatusMessage));

            // 删除第 3 张后切过去：同样显示错误提示且不崩溃。
            File.Delete(deleted);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == deleted && !fullscreen.IsLoading, Ct);
            Assert.NotNull(window.FullscreenWindow);
            Assert.Null(fullscreen.Canvas.Source);
            Assert.False(string.IsNullOrWhiteSpace(fullscreen.StatusMessage));

            // 切回正常图恢复正常显示。
            PressKey(fullscreen, Key.Left);
            PressKey(fullscreen, Key.Left);
            await WaitForAsync(() => fullscreen.CurrentPath == valid1 && fullscreen.Canvas.Source is not null, Ct);
            Assert.Null(fullscreen.StatusMessage);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// 实现说明：全屏翻页绕回浏览窗选中的那一张时，必须复用浏览窗借着的位图，
    /// 不能再解码出第二份——两份大图同时留在内存里，退出全屏后的占用比基线多出两张图，超出冒烟判据允许的一张。
    /// </summary>
    [AvaloniaFact]
    public async Task WrapAroundToBrowserSelectionReusesItsBitmapInsteadOfDecodingSecondCopy()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string[] paths =
        [
            files.Add("big-01.png", EncodeImage(160, 100, SKColors.Red, SKEncodedImageFormat.Png)),
            files.Add("big-02.png", EncodeImage(160, 100, SKColors.Green, SKEncodedImageFormat.Png)),
            files.Add("big-03.png", EncodeImage(160, 100, SKColors.Blue, SKEncodedImageFormat.Png)),
            files.Add("big-04.png", EncodeImage(160, 100, SKColors.Yellow, SKEncodedImageFormat.Png)),
        ];
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, paths[0], importer: importer);
        try
        {
            var preview = window.FindControl<Image>("PreviewImage")!;
            var browserBitmap = preview.Source;
            Assert.NotNull(browserBitmap);
            Assert.Equal(1, importer.PreviewCalls);

            // 冒烟用例 V8 的按键序列 →→→←←←：两格预览缓存装不下四张，第一张被挤出去，但浏览窗全程借着它。
            var fullscreen = await OpenFullscreenAsync(window);
            Assert.Equal(paths, fullscreen.NavigationPaths);
            foreach (var (key, index) in new[]
                     {
                         (Key.Right, 1), (Key.Right, 2), (Key.Right, 3), (Key.Left, 2), (Key.Left, 1), (Key.Left, 0),
                     })
            {
                PressKey(fullscreen, key);
                await WaitForAsync(() => fullscreen.DisplayedPath == paths[index] && !fullscreen.IsLoading, Ct);
            }

            Assert.Same(browserBitmap, fullscreen.Canvas.Source);
            // 四张各解码一次，绕回的 big-01 不再解码（修复前为 6 次）。
            Assert.Equal(5, importer.PreviewCalls);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Assert.Same(browserBitmap, preview.Source);
            Assert.Equal(5, importer.PreviewCalls);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    /// <summary>切到仍在解码中的图片时退出，回填最近一次已成功显示的目标，而不是从未显示的导航目标。</summary>
    [AvaloniaFact]
    public async Task ExitingWhileNextImageIsStillDecodingSyncsLastDisplayedSelection()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1.png", EncodeImage(100, 80, SKColors.Red, SKEncodedImageFormat.Png));
        string second = files.Add("2.png", EncodeImage(120, 90, SKColors.Green, SKEncodedImageFormat.Png));
        string third = files.Add("3.png", EncodeImage(140, 100, SKColors.Blue, SKEncodedImageFormat.Png));

        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first, importer: importer);
        try
        {
            // 1. 从 1.png 进入全屏，切到 2.png 且解码尚未完成时退出：浏览选中应停留在 1.png。
            var fullscreen = await OpenFullscreenAsync(window);
            var secondBlocked = importer.BlockPath(second);
            PressKey(fullscreen, Key.Right);
            var secondCall = await secondBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await WaitForAsync(() => fullscreen.CurrentPath == second && fullscreen.IsLoading && fullscreen.Canvas.Source is null, Ct);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(first, session.Selection.Path);
            Assert.NotNull(window.FindControl<Image>("PreviewImage")!.Source);
            secondCall.Release();

            // 2. 再次进入全屏，成功显示 2.png 后再切到卡住解码的 3.png 并退出：应回填最近成功显示的 2.png。
            fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == second && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);

            var thirdBlocked = importer.BlockPath(third);
            PressKey(fullscreen, Key.Right);
            var thirdCall = await thirdBlocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await WaitForAsync(() => fullscreen.CurrentPath == third && fullscreen.IsLoading && fullscreen.Canvas.Source is null, Ct);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            await WaitForAsync(() => session.Selection.Path == second &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);
            Assert.Equal(second, session.Selection.Path);
            thirdCall.Release();
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    /// <summary>切到已删除或损坏的图片失败后退出，不把浏览选中改到从未显示的文件。</summary>
    [AvaloniaFact]
    public async Task ExitingAfterFailedSwitchToDeletedOrBrokenImageKeepsLastDisplayedSelection()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_ok.png", EncodeImage(100, 80, SKColors.SeaGreen, SKEncodedImageFormat.Png));
        string deleted = files.Add("2_deleted.png", EncodeImage(110, 80, SKColors.Gold, SKEncodedImageFormat.Png));
        string third = files.Add("3_ok.png", EncodeImage(120, 80, SKColors.CornflowerBlue, SKEncodedImageFormat.Png));
        string broken = files.Add("4_bad.png", [0x11, 0x22, 0x33, 0x44]);

        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first);
        try
        {
            // 1. 删除磁盘上的 2_deleted.png 后切过去看到错误，再按 Esc：保持 1_ok.png。
            var fullscreen = await OpenFullscreenAsync(window);
            File.Delete(deleted);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == deleted && !fullscreen.IsLoading &&
                !string.IsNullOrWhiteSpace(fullscreen.StatusMessage), Ct);
            Assert.Null(fullscreen.Canvas.Source);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(first, session.Selection.Path);
            Assert.NotNull(window.FindControl<Image>("PreviewImage")!.Source);

            // 2. 再次进入全屏，跳过已删项成功显示 3_ok.png，再切到损坏的 4_bad.png 失败后退出：回填 3_ok.png。
            fullscreen = await OpenFullscreenAsync(window);
            PressKey(fullscreen, Key.Right);
            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == third && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);

            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == broken && !fullscreen.IsLoading &&
                !string.IsNullOrWhiteSpace(fullscreen.StatusMessage), Ct);
            Assert.Null(fullscreen.Canvas.Source);

            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            await WaitForAsync(() => session.Selection.Path == third &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);
            Assert.Equal(third, session.Selection.Path);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>成图损坏的 FTIF 在全屏展示与侧栏一致的回退说明，切回健康工程后清除。</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedFtifFullscreenShowsFallbackNoticeConsistentWithSidebarAndClearsOnHealthyImage(bool damageThumbnail)
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        byte[] healthyBytes = ProjectRecoveryTests.CreateProject(Ct, width: 512);
        byte[] damagedBytes = (byte[])healthyBytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damagedBytes, 273), 1);
        if (damageThumbnail)
        {
            int subIfdOffsets = (int)BinaryPrimitives.ReadUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damagedBytes, 330));
            BinaryPrimitives.WriteUInt32LittleEndian(damagedBytes.AsSpan(subIfdOffsets + 4), uint.MaxValue);
        }

        string expectedNotice = damageThumbnail
            ? Strings.BrowserPreview_ShowingBaseImage
            : Strings.BrowserPreview_ShowingThumbnail;
        SKColor expectedColor = damageThumbnail ? SKColors.Blue : SKColors.Red;
        int expectedWidth = damageThumbnail ? 512 : 256;

        string healthyPath = files.Add("1_healthy.ftif", healthyBytes);
        string damagedPath = files.Add("2_damaged.ftif", damagedBytes);

        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, damagedPath);
        try
        {
            // 先确认侧栏本身已展示对应回退说明，再直接从受损预览进入全屏。
            var sidebarNotice = window.FindControl<TextBlock>("PreviewNotice")!;
            Assert.True(sidebarNotice.IsEffectivelyVisible);
            Assert.Equal(expectedNotice, sidebarNotice.Text);

            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var displayed = Assert.IsType<WriteableBitmap>(fullscreen.Canvas.Source);
            Assert.Equal(expectedWidth, displayed.PixelSize.Width);
            AssertDisplayedCanvasPixel(fullscreen, expectedColor);

            var noticeText = FindVisibleNoticeText(fullscreen, expectedNotice);
            Assert.NotNull(noticeText);
            Assert.True(IsHitTestTransparent(noticeText!));

            // 切到健康工程：回退说明应立即清除，显示完整红色成图。
            PressKey(fullscreen, Key.Left);
            await WaitForAsync(() => fullscreen.CurrentPath == healthyPath && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(FindVisibleNoticeText(fullscreen, expectedNotice));
            Assert.Equal(512, fullscreen.Canvas.Source!.PixelSize.Width);
            AssertDisplayedCanvasPixel(fullscreen, SKColors.Red);

            // 退出后再从健康工程进入全屏，向右切到受损工程：同样展示一致的回退说明，再切回时清除。
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            await WaitForAsync(() => session.Selection.Path == healthyPath &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, Ct);

            fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(FindVisibleNoticeText(fullscreen, expectedNotice));

            PressKey(fullscreen, Key.Right);
            await WaitForAsync(() => fullscreen.CurrentPath == damagedPath && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedWidth, fullscreen.Canvas.Source!.PixelSize.Width);
            AssertDisplayedCanvasPixel(fullscreen, expectedColor);
            Assert.NotNull(FindVisibleNoticeText(fullscreen, expectedNotice));

            PressKey(fullscreen, Key.Left);
            await WaitForAsync(() => fullscreen.CurrentPath == healthyPath && !fullscreen.IsLoading && fullscreen.Canvas.Source is not null, Ct);
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(FindVisibleNoticeText(fullscreen, expectedNotice));

            // 保持只读不变量：不创建编辑会话、不修改原文件。
            Assert.Null(session.Active);
            Assert.Equal(damagedBytes, File.ReadAllBytes(damagedPath));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>全屏位置气泡不参与命中测试——指针悬停不阻止 2 秒自动消失，左键长按不被气泡拦截。</summary>
    [AvaloniaFact]
    public async Task FullscreenBubbleIgnoresPointerHoverAndDoesNotInterceptLongPress()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string image = files.Add("1_full.png", EncodeImage(1000, 700, SKColors.MidnightBlue, SKEncodedImageFormat.Png));

        var bubbleGate = new ManualDelayGate();
        var pressGate = new ManualDelayGate();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, image);
        window.FullscreenBubbleDelay = bubbleGate.DelayAsync;
        window.FullscreenLongPressDelay = pressGate.DelayAsync;
        try
        {
            var fullscreen = await OpenFullscreenAsync(window);
            fullscreen.Width = 1000;
            fullscreen.Height = 700;
            fullscreen.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            await WaitForAsync(() => fullscreen.BubbleService.Current is not null, Ct);
            var bubbleTimer = await bubbleGate.WaitForEntryAsync(0, Ct);

            var surface = fullscreen.BubbleHost.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Classes.Contains("toast-surface"));
            Assert.True(surface.Bounds.Width > 0 && surface.Bounds.Height > 0);
            var bubbleCenter = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), fullscreen)!.Value;
            Assert.True(fullscreen.Canvas.FitRect.Contains(bubbleCenter));

            // 1. 指针停在气泡中心：气泡不进入悬停态，画布正常收到指针并响应左键长按；点击不会撤销气泡。
            fullscreen.MouseMove(bubbleCenter);
            Dispatcher.UIThread.RunJobs();
            Assert.False(surface.IsPointerOver);
            Assert.True(fullscreen.Canvas.IsPointerOver);

            fullscreen.MouseDown(bubbleCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(fullscreen.BubbleService.Current);
            Assert.False(bubbleTimer.Token.IsCancellationRequested);

            var zoomTimer = await pressGate.WaitForEntryAsync(0, Ct);
            zoomTimer.Complete();
            await WaitForAsync(() => fullscreen.Canvas.IsZoomed, Ct);
            AssertZoomInvariant(fullscreen.Canvas.FitRect, fullscreen.Canvas.DrawRect, bubbleCenter);

            fullscreen.MouseUp(bubbleCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(fullscreen.Canvas.IsZoomed);

            // 2. 指针继续停在气泡位置，放行 2 秒计时：气泡直接消失，不进入 50ms 悬停轮询。
            fullscreen.MouseMove(bubbleCenter);
            Dispatcher.UIThread.RunJobs();
            bubbleTimer.Complete();
            await WaitForAsync(() => fullscreen.BubbleService.Current is null, Ct);
            Assert.Equal([BrowserFullscreenWindow.BubbleDuration], bubbleGate.RecordedDurations);
        }
        finally
        {
            pressGate.ReleaseAll();
            bubbleGate.ReleaseAll();
            window.Close();
        }
    }

    /// <summary>
    /// 实现说明：全屏期间系统缩放变化后，全屏窗必须重新铺满所在显示器——原生外框贴回显示器边界一次，
    /// 逻辑尺寸等于显示器像素÷新缩放，小图按物理像素居中，退出按钮留在屏内，并留下一条可核对的诊断记录。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(1.5, 1.0)]
    [InlineData(1.0, 1.5)]
    [InlineData(1.25, 1.5)]
    [InlineData(1.5, 1.25)]
    [InlineData(1.0, 1.25)]
    [InlineData(1.75, 1.0)]
    public async Task FullscreenWindowRefitsToMonitorPixelsWhenRenderScalingChanges(double initialScale, double targetScale)
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        var diagnostics = new ConcurrentQueue<EditorDiagnosticEvent>();
        try
        {
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(diagnostics.Enqueue);
            var fullscreen = await OpenFullscreenAsync(window);

            // 外框已经铺满显示器：SetWindowPos 之后只有 WM_MOVE，系统不会补发 WM_SIZE；
            // 像素不变时逻辑尺寸只能靠对账自己报给窗口（见上一个用例）。
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = rect =>
            {
                applied.Add(rect);
                fullscreen.Position = rect.Position;
            };
            PlaceFullscreenOnMonitor(fullscreen, monitor, initialScale, applied);
            Assert.Empty(applied);
            Assert.Equal(new Size(monitor.Width / initialScale, monitor.Height / initialScale), fullscreen.ClientSize);
            diagnostics.Clear();

            fullscreen.SetRenderScaling(targetScale);
            Dispatcher.UIThread.RunJobs();

            AssertMonitorFit(fullscreen, monitor, targetScale);
            Assert.Equal([monitor], applied);
            EditorDiagnosticEvent refit = Assert.Single(diagnostics,
                e => e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit");
            Assert.Equal(EditorDiagnosticLevel.Information, refit.Level);
            Assert.Contains("1920×1080", refit.Message);
            Assert.Contains(FormattableString.Invariant($"{monitor.Width / targetScale:0.##}×{monitor.Height / targetScale:0.##}"), refit.Message);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// 实现说明：缩放变了、显示器像素没变时，系统不改外框也不补发 WM_SIZE（Win11 实机取证），
    /// 全屏期间 Win32 层又忽略托管发起的 Resize，Avalonia 只在平台的 Resized 上报里更新 ClientSize，
    /// 于是 ClientSize／Bounds 一直停在旧缩放的逻辑尺寸，只改 Width／Height 画面仍按旧尺寸排版
    /// （150%→100% 缩到左上角，100%→150% 溢出屏幕）。对账必须自己把 ClientSize 改成"显示器像素÷新缩放"，不依赖平台补报。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(1.0, 1.25)]
    [InlineData(1.0, 1.5)]
    [InlineData(1.5, 1.0)]
    [InlineData(1.25, 1.75)]
    public async Task FullscreenWindowRefitDoesNotDependOnThePlatformReportingAResize(double initialScale, double targetScale)
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        // 无头平台把托管发起的 Resize 排进调度队列稍后才处理（Win32 全屏期间则直接忽略），
        // 所以在"对账完成"这条诊断发出的那一刻（同步回调，调度队列里排着的作业一个都没跑）取快照：
        // 此时的逻辑尺寸就是对账自己做到的结果。
        Size clientSizeAtReport = default;
        Size canvasAtReport = default;
        try
        {
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(e =>
            {
                if (e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit")
                {
                    clientSizeAtReport = window.FullscreenWindow!.ClientSize;
                    canvasAtReport = window.FullscreenWindow.Canvas.Bounds.Size;
                }
            });
            var fullscreen = await OpenFullscreenAsync(window);

            // 外框一直铺满显示器：SetWindowPos 之后外框像素不变，只有 WM_MOVE，没有 WM_SIZE。
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = rect =>
            {
                applied.Add(rect);
                fullscreen.Position = rect.Position;
            };
            PlaceFullscreenOnMonitor(fullscreen, monitor, initialScale, applied);
            Assert.Empty(applied);

            fullscreen.SetRenderScaling(targetScale);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([monitor], applied);
            Assert.NotEqual(default, clientSizeAtReport);
            var expected = new Size(monitor.Width / targetScale, monitor.Height / targetScale);
            Assert.Equal(expected, clientSizeAtReport);
            Assert.Equal(expected, canvasAtReport);
            AssertMonitorFit(fullscreen, monitor, targetScale);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// 实现说明：系统按建议矩形改了外框并补发 WM_SIZE（全屏窗因此小于显示器）时，
    /// 排在其后的对账把外框贴回显示器；贴齐引起的同尺寸 Resized 不得再触发第二轮贴齐。
    /// </summary>
    [AvaloniaFact]
    public async Task FullscreenWindowReappliesNativeCoverageOnceWhenNativeResizeArrives()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        try
        {
            const double initialScale = 1.5;
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            var fullscreen = await OpenFullscreenAsync(window);
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = EmulateNativeCoverage(fullscreen, applied);
            PlaceFullscreenOnMonitor(fullscreen, monitor, initialScale, applied);
            Assert.Empty(applied);

            // 缩放 150%→100%：Win32 在 WM_DPICHANGED 的窗口过程里先改缩放、再按系统给的建议矩形
            // 把 1920×1080 的外框缩成 1280×720 并补发 WM_SIZE，这些都在对账排队之后、对账执行之前完成。
            SetRenderScalingWithoutPumping(fullscreen, 1.0);
            SetFullscreenPixels(fullscreen, new PixelSize(1280, 720), 1.0);
            Dispatcher.UIThread.RunJobs();

            AssertMonitorFit(fullscreen, monitor, 1.0);
            Assert.Equal([monitor], applied);

            // 之后再来多少次同尺寸的 Resized 都不再动外框。
            SetFullscreenPixels(fullscreen, monitor.Size, 1.0);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([monitor], applied);
            AssertMonitorFit(fullscreen, monitor, 1.0);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>全屏期间显示器分辨率变化（缩放不变）时，对账同样把外框与逻辑尺寸改到新边界。</summary>
    [AvaloniaFact]
    public async Task FullscreenWindowRefitsWhenMonitorResolutionChanges()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        try
        {
            const double scale = 1.25;
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            var fullscreen = await OpenFullscreenAsync(window);
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = EmulateNativeCoverage(fullscreen, applied);
            PlaceFullscreenOnMonitor(fullscreen, monitor, scale, applied);
            Assert.Empty(applied);

            // 分辨率降到 1280×720，缩放不变：系统只发 WM_DISPLAYCHANGE，不会有缩放事件。
            var smaller = new PixelRect(0, 0, 1280, 720);
            monitor = smaller;
            RaiseScreensChanged(fullscreen);

            AssertMonitorFit(fullscreen, smaller, scale);
            Assert.Equal([smaller], applied);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>原生 <c>SetWindowPos</c> 失败时逻辑尺寸照样对账，并留下带系统错误码的告警。</summary>
    [AvaloniaFact]
    public async Task FullscreenWindowRefitsLogicalSizeAndWarnsWhenNativeCoverageFails()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        var diagnostics = new ConcurrentQueue<EditorDiagnosticEvent>();
        try
        {
            const double initialScale = 1.0;
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(diagnostics.Enqueue);
            var fullscreen = await OpenFullscreenAsync(window);
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = rect =>
            {
                applied.Add(rect);
                throw new Win32Exception(5);
            };
            PlaceFullscreenOnMonitor(fullscreen, monitor, initialScale, applied);
            diagnostics.Clear();

            fullscreen.SetRenderScaling(1.5);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([monitor], applied);
            Assert.Equal(new Size(monitor.Width / 1.5, monitor.Height / 1.5), fullscreen.ClientSize);
            Assert.Equal(monitor.Width, (int)Math.Round(fullscreen.Canvas.Bounds.Width * 1.5));
            Assert.Equal(monitor.Height, (int)Math.Round(fullscreen.Canvas.Bounds.Height * 1.5));
            EditorDiagnosticEvent failure = Assert.Single(diagnostics,
                e => e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit-failed");
            Assert.Equal(EditorDiagnosticLevel.Warning, failure.Level);
            Assert.Contains(string.Format(CultureInfo.CurrentCulture, MonitorRefitNativeFailedFormat, "5"), failure.Message);
            Assert.Contains("逻辑尺寸 1920×1080 → 1280×720", failure.Message);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>全屏窗移到同 DPI、异尺寸且异原点的显示器时触发一次对账，且原生贴齐移动不重复排队。</summary>
    [AvaloniaFact]
    public async Task FullscreenWindowRefitsWhenMovingToSameDpiMonitorWithDifferentSizeAndOrigin()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        var diagnostics = new ConcurrentQueue<EditorDiagnosticEvent>();
        try
        {
            const double scale = 1.25;
            var firstMonitor = new PixelRect(0, 0, 1920, 1080);
            var secondMonitor = new PixelRect(1920, -180, 2560, 1440);
            window.FullscreenMonitorBounds = target => target.Position.X >= 1920 ? secondMonitor : firstMonitor;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(diagnostics.Enqueue);
            var fullscreen = await OpenFullscreenAsync(window);
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = EmulateNativeCoverage(fullscreen, applied);
            PlaceFullscreenOnMonitor(fullscreen, firstMonitor, scale, applied);
            Assert.Empty(applied);
            diagnostics.Clear();

            // 同 DPI 跨屏移动：只变窗口位置，既不触发缩放变化也不触发屏幕列表变化。
            fullscreen.Position = new PixelPoint(2000, 100);
            Dispatcher.UIThread.RunJobs();

            AssertMonitorFit(fullscreen, secondMonitor, scale);
            Assert.Equal([secondMonitor], applied);
            EditorDiagnosticEvent refit = Assert.Single(diagnostics,
                e => e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit");
            Assert.Contains(Strings.Diagnostics_BrowserFullscreenRefitMonitor, refit.Message);
            Assert.Contains("已请求 2560×1440@1920,-180", refit.Message);

            // 留在目标屏内再次微调位置不得重复触发原生贴齐或第二次对账。
            fullscreen.Position = new PixelPoint(2040, -100);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([secondMonitor], applied);
            Assert.Single(diagnostics,
                e => e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>总行旧逻辑尺寸取实际用于布局的 ClientSize，非 Win32 异常不混入系统错误码文案。</summary>
    [AvaloniaFact]
    public async Task FullscreenWindowRefitLogsOldClientSizeAndSeparatesNonWin32ExceptionType()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string small = files.Add("1_small.png", EncodeImage(400, 300, SKColors.ForestGreen, SKEncodedImageFormat.Png));
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, small);
        var diagnostics = new ConcurrentQueue<EditorDiagnosticEvent>();
        try
        {
            var monitor = new PixelRect(0, 0, 1920, 1080);
            window.FullscreenMonitorBounds = _ => monitor;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(diagnostics.Enqueue);
            var fullscreen = await OpenFullscreenAsync(window);
            var applied = new List<PixelRect>();
            fullscreen.NativeCoverage = rect =>
            {
                applied.Add(rect);
                throw new DllNotFoundException("user32");
            };
            PlaceFullscreenOnMonitor(fullscreen, monitor, 1.0, applied);
            diagnostics.Clear();

            // 模拟进入全屏时未显式指定 Width/Height（保持 NaN）、布局仍按旧 ClientSize（1920×1080）排版的状态。
            fullscreen.Width = double.NaN;
            fullscreen.Height = double.NaN;
            fullscreen.SetRenderScaling(1.5);
            Dispatcher.UIThread.RunJobs();

            EditorDiagnosticEvent failure = Assert.Single(diagnostics,
                e => e.Source == nameof(BrowserFullscreenWindow) && e.Operation?.Result == "monitor-refit-failed");
            Assert.Equal(EditorDiagnosticLevel.Warning, failure.Level);
            Assert.Contains("逻辑尺寸 1920×1080 → 1280×720", failure.Message);
            Assert.Contains(string.Format(CultureInfo.CurrentCulture, MonitorRefitNativeExceptionFormat, nameof(DllNotFoundException)), failure.Message);
            Assert.DoesNotContain("系统错误码", failure.Message);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>模拟 Win32 对 <c>SetWindowPos</c> 的回应：<c>WM_MOVE</c> 更新位置，外框像素变了才有 <c>WM_SIZE</c>，Avalonia 用"客户区像素÷缩放"更新逻辑尺寸。</summary>
    private static Action<PixelRect> EmulateNativeCoverage(BrowserFullscreenWindow fullscreen, List<PixelRect> applied) => rect =>
    {
        applied.Add(rect);
        fullscreen.Position = rect.Position;
        SetFullscreenPixels(fullscreen, rect.Size, fullscreen.RenderScaling);
    };

    /// <summary>把全屏窗摆成"外框为 <paramref name="pixels"/>、缩放为 <paramref name="scale"/>"的状态（等价于 Win32 全屏进入或一次 WM_SIZE 之后）。</summary>
    private static void SetFullscreenPixels(Window fullscreen, PixelSize pixels, double scale)
    {
        fullscreen.Width = pixels.Width / scale;
        fullscreen.Height = pixels.Height / scale;
        fullscreen.UpdateLayout();
    }

    private static readonly MethodInfo HeadlessSetRenderScalingMethod =
        typeof(HeadlessWindowExtensions).Assembly
            .GetType("Avalonia.Headless.IHeadlessWindow", throwOnError: true)!
            .GetMethod("SetRenderScaling", [typeof(double)])!;

    /// <summary>
    /// 只改缩放、不派发排队中的作业：等价于 Win32 的 WM_DPICHANGED 窗口过程尚未返回。
    /// 无头平台的 <see cref="HeadlessWindowExtensions.SetRenderScaling(Window, double)"/> 扩展会顺带清空队列，掩盖不了这个顺序。
    /// </summary>
    private static void SetRenderScalingWithoutPumping(Window window, double scale) =>
        HeadlessSetRenderScalingMethod.Invoke(window.PlatformImpl, [scale]);

    /// <summary>把全屏窗摆到显示器上：位置与缩放先就位，摆位期间引发的对账不计入 <paramref name="applied"/>。</summary>
    private static void PlaceFullscreenOnMonitor(Window fullscreen, PixelRect monitor, double scale, List<PixelRect> applied)
    {
        fullscreen.Position = monitor.Position;
        fullscreen.SetRenderScaling(scale);
        SetFullscreenPixels(fullscreen, monitor.Size, scale);
        Dispatcher.UIThread.RunJobs();
        applied.Clear();
    }

    private static void AssertMonitorFit(BrowserFullscreenWindow fullscreen, PixelRect monitor, double scale)
    {
        // 外框（位置 + 逻辑尺寸×缩放）严格等于显示器边界。
        var native = new PixelRect(fullscreen.Position, new PixelSize(
            (int)Math.Round(fullscreen.ClientSize.Width * scale), (int)Math.Round(fullscreen.ClientSize.Height * scale)));
        Assert.Equal(monitor, native);

        // 画面可用区域等于整个显示器。
        Assert.Equal(monitor.Width, (int)Math.Round(fullscreen.Canvas.Bounds.Width * scale));
        Assert.Equal(monitor.Height, (int)Math.Round(fullscreen.Canvas.Bounds.Height * scale));

        // 小图按物理像素居中，左右／上下留边相等。
        var image = fullscreen.Canvas.Source!.PixelSize;
        var fit = fullscreen.Canvas.FitPixelRect;
        Assert.Equal(image.Width, fit.Width);
        Assert.Equal(image.Height, fit.Height);
        Assert.Equal((monitor.Width - image.Width) / 2, fit.X);
        Assert.Equal((monitor.Height - image.Height) / 2, fit.Y);

        // 退出按钮整只落在显示器内（修复前放大缩放后按钮被推出屏外）。
        var exit = fullscreen.ExitButton;
        Assert.True(exit.Bounds.Width > 0 && exit.Bounds.Height > 0);
        Assert.True(exit.Bounds.X >= 0 && exit.Bounds.Y >= 0, $"退出按钮位置 {exit.Bounds}。");
        Assert.True(exit.Bounds.Right * scale <= monitor.Width && exit.Bounds.Bottom * scale <= monitor.Height,
            $"退出按钮位置 {exit.Bounds}，缩放 {scale}。");
    }

    /// <summary>通过 Avalonia 的显示器实现发出一次真实的 <see cref="Screens.Changed"/>（无头平台的桩实现是内部类型）。</summary>
    private static void RaiseScreensChanged(Window window)
    {
        object? screens = window.Screens.GetType()
            .GetField("_iScreenImpl", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window.Screens);
        screens!.GetType().GetMethod("OnChanged", BindingFlags.Instance | BindingFlags.Public)!.Invoke(screens, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBlock? FindVisibleNoticeText(BrowserFullscreenWindow fullscreen, string expected) =>
        fullscreen.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(text => text.IsEffectivelyVisible && string.Equals(text.Text, expected, StringComparison.Ordinal));

    private static bool IsHitTestTransparent(Visual visual) =>
        visual.GetSelfAndVisualAncestors().OfType<InputElement>().Any(element => !element.IsHitTestVisible);

    private static void AssertDisplayedCanvasPixel(BrowserFullscreenWindow fullscreen, SKColor expected)
    {
        using var frame = SnapshotAssert.CaptureFrame(fullscreen);
        var center = fullscreen.Canvas.FitRect.Center;
        int x = Math.Clamp((int)Math.Round(center.X * fullscreen.RenderScaling), 0, frame.Width - 1);
        int y = Math.Clamp((int)Math.Round(center.Y * fullscreen.RenderScaling), 0, frame.Height - 1);
        var actual = frame.GetPixel(x, y);
        Assert.Equal(expected.Red, actual.Red);
        Assert.Equal(expected.Green, actual.Green);
        Assert.Equal(expected.Blue, actual.Blue);
    }

    private static async Task<BrowserWindow> OpenWithPreviewAsync(
        BrowserTestFiles files,
        ImageSessionService session,
        string initialSelection,
        BrowserDisplayOptions? options = null,
        Size? size = null,
        IImageImportDispatcher? importer = null,
        long pixels = 0)
    {
        // 与 BrowserTransferInputTests 等其他无监听测试一致：非监听测试禁用挂载期静默对账，
        // 避免 gen 1→2 取消首张在途预览解码并造成额外一次解码计数。
        var window = new BrowserWindow(session, importer, files.DriveProvider,
            NoOpBrowserDirectoryWatcher.Instance, TimeProvider.System)
        {
            Width = size?.Width ?? 1120,
            Height = size?.Height ?? 700
        };
        if (options is not null)
            window.DisplayOptions = options;
        window.Show();
        Assert.True(await window.OpenFolderAsync(files.Directory, Ct));
        session.SelectInBrowser(initialSelection);
        await WaitForPreviewAsync(window, pixels);
        return window;
    }

    private static Task WaitForPreviewAsync(BrowserWindow window, long pixels = 0) =>
        WaitForAsync(() =>
        {
            var button = window.FindControl<Button>("PreviewFullscreen")!;
            return window.FindControl<Image>("PreviewImage")!.Source is not null && button.IsVisible && button.IsEnabled;
        }, Ct, pixels);

    private static async Task<BrowserFullscreenWindow> OpenFullscreenAsync(BrowserWindow window, long pixels = 0)
    {
        window.FindControl<Button>("PreviewFullscreen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForAsync(() => window.FullscreenWindow is { IsVisible: true }, Ct);
        var fullscreen = window.FullscreenWindow!;
        await WaitForAsync(() => fullscreen.Canvas.Source is not null && !fullscreen.IsLoading, Ct, pixels);
        return fullscreen;
    }

    private static void PressKey(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, PhysicalKey.None, string.Empty);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<Window> WaitForOwnedDialogAsync(Window owner)
    {
        Window? dialog = null;
        await WaitForAsync(() =>
        {
            dialog = owner.OwnedWindows.FirstOrDefault(window => window.IsVisible);
            return dialog is not null;
        }, Ct);
        dialog!.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return dialog;
    }

    private static string CollectDialogTexts(Window dialog) =>
        string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).Where(text => text is not null));

    private static void ClickDialogButton(Window dialog, string label)
    {
        var button = dialog.GetVisualDescendants().OfType<Button>()
            .First(candidate => Equals(candidate.Content, label));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertIntegerCenteredFit(BrowserFullscreenCanvas canvas, double scale, PixelSize imageSize, bool expectUpscale)
    {
        int viewWidth = (int)Math.Round(canvas.Bounds.Width * scale);
        int viewHeight = (int)Math.Round(canvas.Bounds.Height * scale);
        var px = canvas.FitPixelRect;
        Assert.True(px.Width > 0 && px.Height > 0);
        Assert.True(px.X >= 0 && px.Y >= 0);
        Assert.True(px.Right <= viewWidth && px.Bottom <= viewHeight);

        if (!expectUpscale && imageSize.Width <= viewWidth && imageSize.Height <= viewHeight)
        {
            Assert.Equal(imageSize.Width, px.Width);
            Assert.Equal(imageSize.Height, px.Height);
        }
        else
        {
            // 大图适应至少贴合一边（允许整数取整 1px 误差），且保持宽高比。
            Assert.True(px.Width == viewWidth || px.Height == viewHeight);
            double expectedRatio = (double)imageSize.Width / imageSize.Height;
            double actualRatio = (double)px.Width / px.Height;
            Assert.InRange(Math.Abs(expectedRatio - actualRatio), 0, 0.02);
        }

        int leftGap = px.X;
        int rightGap = viewWidth - px.Right;
        int topGap = px.Y;
        int bottomGap = viewHeight - px.Bottom;
        Assert.InRange(Math.Abs(leftGap - rightGap), 0, 1);
        Assert.InRange(Math.Abs(topGap - bottomGap), 0, 1);

        // DIP 坐标乘以缩放后严格落在整数物理像素边界，不留半像素发糊。
        Assert.Equal(px.X, canvas.FitRect.X * scale, 6);
        Assert.Equal(px.Y, canvas.FitRect.Y * scale, 6);
        Assert.Equal(px.Width, canvas.FitRect.Width * scale, 6);
        Assert.Equal(px.Height, canvas.FitRect.Height * scale, 6);
    }

    private static void AssertZoomInvariant(Rect fit, Rect draw, Point center)
    {
        Assert.Equal(fit.Width * BrowserFullscreenCanvas.ZoomFactor, draw.Width, 6);
        Assert.Equal(fit.Height * BrowserFullscreenCanvas.ZoomFactor, draw.Height, 6);
        double relXFit = (center.X - fit.Left) / fit.Width;
        double relYFit = (center.Y - fit.Top) / fit.Height;
        double relXDraw = (center.X - draw.Left) / draw.Width;
        double relYDraw = (center.Y - draw.Top) / draw.Height;
        Assert.Equal(relXFit, relXDraw, 6);
        Assert.Equal(relYFit, relYDraw, 6);
    }

    private static (byte R, byte G, byte B) ReadTopLeftPixel(WriteableBitmap bitmap)
    {
        using var locked = bitmap.Lock();
        byte[] bgra = new byte[4];
        Marshal.Copy(locked.Address, bgra, 0, 4);
        return (bgra[2], bgra[1], bgra[0]);
    }

    private static byte[] EncodeImage(int width, int height, SKColor color, SKEncodedImageFormat format)
    {
        var key = new EncodedImageKey(width, height, color, format);
        return (byte[])EncodedImages.GetOrAdd(key, EncodeImageCore).Clone();
    }

    private static byte[] EncodeImageCore(EncodedImageKey key)
    {
        using var bitmap = new SKBitmap(key.Width, key.Height);
        bitmap.Erase(key.Color);
        using var data = bitmap.Encode(key.Format, 90);
        return data.ToArray();
    }

    private static async Task WaitForAsync(Func<bool> predicate, CancellationToken ct, long pixels = 0)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ImageLoadBudget.ForPixels(pixels));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, timeout.Token);
        }
    }

    private sealed class ManualDelayGate
    {
        private readonly object _gate = new();
        private readonly List<DelayEntry> _entries = [];
        private readonly List<TaskCompletionSource> _waiters = [];

        public IReadOnlyList<TimeSpan> RecordedDurations
        {
            get
            {
                lock (_gate)
                    return _entries.Select(entry => entry.Duration).ToArray();
            }
        }

        public Task DelayAsync(TimeSpan duration, CancellationToken ct)
        {
            var entry = new DelayEntry(duration, ct);
            lock (_gate)
            {
                _entries.Add(entry);
                foreach (var waiter in _waiters)
                    waiter.TrySetResult();
                _waiters.Clear();
            }

            return entry.Task;
        }

        public async Task<DelayEntry> WaitForEntryAsync(int index, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_entries.Count > index)
                        return _entries[index];
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(tcs);
                    wait = tcs.Task;
                }

                Dispatcher.UIThread.RunJobs();
                await wait.WaitAsync(timeout.Token);
            }
        }

        public async Task WaitForPendingAsync(int count, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    if (_entries.Count(entry => !entry.IsSettled) >= count)
                        return;
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(tcs);
                    wait = tcs.Task;
                }

                Dispatcher.UIThread.RunJobs();
                await wait.WaitAsync(timeout.Token);
            }
        }

        public void ReleaseNext()
        {
            lock (_gate)
            {
                var next = _entries.FirstOrDefault(entry => !entry.IsSettled);
                next?.Complete();
            }
        }

        public void ReleaseAll()
        {
            lock (_gate)
            {
                foreach (var entry in _entries)
                    entry.Complete();
            }
        }
    }

    private sealed class DelayEntry
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;

        public DelayEntry(TimeSpan duration, CancellationToken token)
        {
            Duration = duration;
            Token = token;
            _registration = token.Register(() => _tcs.TrySetCanceled(token));
        }

        public TimeSpan Duration { get; }
        public CancellationToken Token { get; }
        public bool IsSettled => _tcs.Task.IsCompleted;
        public Task Task => _tcs.Task;

        public void Complete()
        {
            _registration.Dispose();
            _tcs.TrySetResult();
        }
    }

    private sealed class ControlledImporter : IImageImportDispatcher
    {
        private readonly ImageImportDispatcher _inner = CreateInner();

        private static ImageImportDispatcher CreateInner()
        {
            var limits = new FtifLimits();
            return new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
        }
        private readonly ConcurrentDictionary<string, TaskCompletionSource<BlockedCall>> _blocks = new(ImageSessionService.PathComparer);
        private readonly ConcurrentBag<TaskCompletionSource> _releases = [];
        internal Task? MetadataGate { get; set; }
        internal Action<string>? AfterMetadata { get; set; }
        private int _previewCalls;

        /// <summary>实际交给内层分派器的预览解码次数（缩略图不计）。</summary>
        public int PreviewCalls => Volatile.Read(ref _previewCalls);

        public TaskCompletionSource<BlockedCall> BlockPath(string path)
        {
            var tcs = new TaskCompletionSource<BlockedCall>(TaskCreationOptions.RunContinuationsAsynchronously);
            _blocks[Path.GetFullPath(path)] = tcs;
            return tcs;
        }

        public async Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct = default)
        {
            string fullPath = Path.GetFullPath(request.Path);
            if (request.Purpose == ImportPurpose.Preview)
            {
                Interlocked.Increment(ref _previewCalls);
            }

            if (request.Purpose == ImportPurpose.Preview && _blocks.TryRemove(fullPath, out var started))
            {
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releases.Add(release);
                started.TrySetResult(new BlockedCall(release, ct));
                await release.Task.ConfigureAwait(false);
            }

            if (request.Purpose == ImportPurpose.Metadata && MetadataGate is { } gate)
                await gate.WaitAsync(ct).ConfigureAwait(false);
            var result = await _inner.OpenAsync(request, ct).ConfigureAwait(false);
            if (request.Purpose == ImportPurpose.Metadata)
                AfterMetadata?.Invoke(fullPath);
            return result;
        }

        public void ReleaseAll()
        {
            foreach (var release in _releases)
                release.TrySetResult();
        }
    }

    private sealed class BlockedCall(TaskCompletionSource release, CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public void Release() => release.TrySetResult();
    }

    private readonly record struct EncodedImageKey(int Width, int Height, SKColor Color, SKEncodedImageFormat Format);
}
