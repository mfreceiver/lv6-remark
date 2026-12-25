using Lv6.Remark.Tests.Infrastructure;
using System.Buffers.Binary;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>74 号提案阶段四：浏览预览按显示需求取有限档位解码，放大、原大与全屏再升级到原尺寸。</summary>
public sealed partial class BrowserFullscreenTests
{
    private const int TierImageWidth = 3000;
    private const int TierImageHeight = 2000;
    private const long TierPixels = (long)TierImageWidth * TierImageHeight;

    // 预览窗格里的缩放按钮没有名字，按无障碍名称定位（与界面中文化扫描共用同一资源键）。
    private static Button FindZoomButton(BrowserWindow window, string name) =>
        window.GetVisualDescendants().OfType<Button>().First(button => AutomationProperties.GetName(button) == name);

    private static int ZoomPercent(BrowserWindow window) =>
        int.Parse(window.FindControl<TextBlock>("ZoomLabel")!.Text!.TrimEnd('%'), CultureInfo.InvariantCulture);

    private static void SelectActualSize(BrowserWindow window)
    {
        window.FindControl<RadioButton>("PreviewActual")!.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task PreviewDecodesTheTierThatCoversTheStageAndUpgradesToFullResolutionOnActualSize()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("large.png", EncodeImage(TierImageWidth, TierImageHeight, SKColors.Red, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, path, importer: importer, pixels: TierPixels);
        try
        {
            var preview = window.FindControl<Image>("PreviewImage")!;
            var stage = window.FindControl<Border>("PreviewStage")!.Bounds;

            // 适应模式下只解码覆盖舞台需求的那一档：位图长边等于档位，尺寸信息仍是原图。
            int required = (int)Math.Ceiling(TierImageWidth * Math.Min(stage.Width / TierImageWidth, stage.Height / TierImageHeight) *
                window.RenderScaling);
            int expected = BrowserImageDecoder.ChoosePreviewEdge(required, TierImageWidth);
            Assert.NotEqual(BrowserImageDecoder.PreviewTarget, expected);
            var tier = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.Equal(expected, Math.Max(tier.PixelSize.Width, tier.PixelSize.Height));
            Assert.Equal(expected, window.DisplayedPreviewLongestEdge);
            Assert.False(window.DisplayedPreviewIsFullResolution);
            Assert.Equal(1, importer.PreviewCalls);
            Assert.Contains(TierImageWidth.ToString(CultureInfo.CurrentCulture),
                window.FindControl<TextBlock>("SelectionStatus")!.Text!);

            // 原大：按原尺寸钥匙升级一次，位图与原图逐像素同尺寸，缩放读数回到 100%。
            Assert.Equal(1, Assert.IsType<MatrixTransform>(preview.RenderTransform).Matrix.M11, 6);
            SelectActualSize(window);
            await WaitForAsync(() => window.DisplayedPreviewIsFullResolution, Ct, TierPixels);
            var full = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.Equal(new PixelSize(TierImageWidth, TierImageHeight), full.PixelSize);
            Assert.NotSame(tier, full);
            Assert.Equal(2, importer.PreviewCalls);
            Assert.Equal(100, ZoomPercent(window));
            Assert.True(window.FindControl<RadioButton>("PreviewActual")!.IsChecked);
            var transform = Assert.IsType<MatrixTransform>(preview.RenderTransform);
            Assert.Equal(TierImageWidth / preview.Width, transform.Matrix.M11, 6);
            Assert.Equal(TierImageHeight / preview.Height, transform.Matrix.M22, 6);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenUpgradesATieredPreviewToTheOriginalBitmapAndKeepsTheTierAfterExit()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("large.png", EncodeImage(TierImageWidth, TierImageHeight, SKColors.Red, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, path, importer: importer, pixels: TierPixels);
        try
        {
            var preview = window.FindControl<Image>("PreviewImage")!;
            var tier = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.False(window.DisplayedPreviewIsFullResolution);
            int calls = importer.PreviewCalls;

            // 全屏保真：先用当前档位占位，再按原尺寸钥匙解码一次替换，不拿缩略图或低档位位图充当成图。
            var fullscreen = await OpenFullscreenAsync(window, TierPixels);
            var full = Assert.IsType<WriteableBitmap>(fullscreen.Canvas.Source);
            Assert.Equal(new PixelSize(TierImageWidth, TierImageHeight), full.PixelSize);
            Assert.Equal(calls + 1, importer.PreviewCalls);

            // 退出全屏后侧栏仍是原来的档位，不重复解码。
            PressKey(fullscreen, Key.Escape);
            await WaitForAsync(() => window.FullscreenWindow is null, Ct);
            Assert.Same(tier, preview.Source);
            Assert.Equal(window.DisplayedPreviewLongestEdge, Math.Max(tier.PixelSize.Width, tier.PixelSize.Height));
            Assert.Equal(calls + 1, importer.PreviewCalls);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SmallImageSharesOneFullResolutionBitmapBetweenPreviewAndFullscreen()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("small.png", EncodeImage(160, 100, SKColors.Navy, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, path, importer: importer);
        try
        {
            // 原图不大于需求时直接取原尺寸钥匙，与全屏共用一份位图，不多存一份近似图。
            var preview = window.FindControl<Image>("PreviewImage")!;
            var bitmap = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.Equal(new PixelSize(160, 100), bitmap.PixelSize);
            Assert.True(window.DisplayedPreviewIsFullResolution);
            SelectActualSize(window);
            Assert.Equal(1, importer.PreviewCalls);

            var fullscreen = await OpenFullscreenAsync(window);
            Assert.Same(bitmap, fullscreen.Canvas.Source);
            Assert.Equal(1, importer.PreviewCalls);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ZoomingPastTheCurrentTierUpgradesWithoutMovingTheDisplayedBox()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("large.png", EncodeImage(TierImageWidth, TierImageHeight, SKColors.Red, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, path, importer: importer, pixels: TierPixels);
        try
        {
            var preview = window.FindControl<Image>("PreviewImage")!;
            var zoomIn = FindZoomButton(window, Strings.Browser_ZoomIn);
            int before = window.DisplayedPreviewLongestEdge;
            Assert.Equal(BrowserImageDecoder.PreviewEdges[0], before);

            // 放大到显示需求超过 20%：需求落在 600–720 像素之间，应升到 1024 档；中途可能先升一档也可能直接跳到目标档。
            for (int i = 0; i < 10 && ZoomPercent(window) < 20; i++)
            {
                zoomIn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            int percent = ZoomPercent(window);
            Assert.InRange(percent, 20, 34);
            double boxWidth = preview.Width;
            double boxHeight = preview.Height;
            await WaitForAsync(() => window.DisplayedPreviewLongestEdge >= 1024, Ct, 2 * TierPixels);
            Assert.Equal(1024, window.DisplayedPreviewLongestEdge);
            Assert.InRange(importer.PreviewCalls, 2, 3);

            // 升级只换位图：显示盒子、缩放读数与原大/适应单选状态都不动。
            Assert.Equal(boxWidth, preview.Width);
            Assert.Equal(boxHeight, preview.Height);
            Assert.Equal(percent, ZoomPercent(window));
            Assert.False(window.FindControl<RadioButton>("PreviewActual")!.IsChecked);
            Assert.False(window.FindControl<RadioButton>("PreviewFit")!.IsChecked);
            var transform = Assert.IsType<MatrixTransform>(preview.RenderTransform);
            // 屏幕上的原图宽度 = 缩放比例 × 3000，读数按整数百分比取整，允许半个百分点。
            Assert.InRange(preview.Width * transform.Matrix.M11, TierImageWidth * (percent - 0.5) / 100, TierImageWidth * (percent + 0.5) / 100);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task CollapsedPreviewReadsOnlyTheHeaderAndDecodesATierWhenExpanded()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("large.png", EncodeImage(TierImageWidth, TierImageHeight, SKColors.Red, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, importer, files.DriveProvider, NoOpBrowserDirectoryWatcher.Instance, TimeProvider.System)
        {
            Width = 1120,
            Height = 700,
            DisplayOptions = new BrowserDisplayOptions(PreviewCollapsed: true)
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));
            session.SelectInBrowser(path);

            // 折叠时状态栏由文件头喂出原图尺寸，不解码任何像素。
            var status = window.FindControl<TextBlock>("SelectionStatus")!;
            await WaitForAsync(() => status.Text?.Contains(TierImageWidth.ToString(CultureInfo.CurrentCulture)) == true, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, importer.PreviewCalls);
            Assert.Null(window.FindControl<Image>("PreviewImage")!.Source);

            // 展开后按舞台需求解码一档，而不是原尺寸。
            window.FindControl<Button>("PreviewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForPreviewAsync(window, TierPixels);
            Assert.False(window.DisplayedPreviewIsFullResolution);
            Assert.InRange(window.DisplayedPreviewLongestEdge, 256, 512);
            Assert.Equal(1, importer.PreviewCalls);

            // 再次折叠：位图释放、退回只读文件头，在途升级一并取消。
            SelectActualSize(window);
            var metadata = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            importer.MetadataGate = metadata.Task;
            window.FindControl<Button>("PreviewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => window.FindControl<Image>("PreviewImage")!.Source is null, Ct);
            Dispatcher.UIThread.RunJobs();
            // 释放预览位图先于文件头回读完成，分别验证两个阶段。
            string width = TierImageWidth.ToString(CultureInfo.CurrentCulture);
            Assert.DoesNotContain(width, status.Text!);
            metadata.SetResult();
            await WaitForAsync(() => status.Text?.Contains(width, StringComparison.Ordinal) == true, Ct);
            Assert.Contains(TierImageWidth.ToString(CultureInfo.CurrentCulture), status.Text!);
            Assert.InRange(importer.PreviewCalls, 1, 2);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SwitchingImagesCancelsTheInFlightUpgradeAndDiscardsItsLateResult()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string first = files.Add("1_large.png", EncodeImage(TierImageWidth, TierImageHeight, SKColors.Red, SKEncodedImageFormat.Png));
        string second = files.Add("2_small.png", EncodeImage(100, 80, SKColors.Green, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first, importer: importer, pixels: TierPixels);
        try
        {
            var preview = window.FindControl<Image>("PreviewImage")!;
            var tier = Assert.IsType<WriteableBitmap>(preview.Source);
            int calls = importer.PreviewCalls;

            // 原大触发的升级卡在解码里：升级期间旧档位继续显示。
            var blocked = importer.BlockPath(first);
            SelectActualSize(window);
            var call = await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Equal(calls + 1, importer.PreviewCalls);
            Assert.Same(tier, preview.Source);

            // 快速切图：在途升级被取消；被卡住的解码占着预览解码槽，新图要等它释放后才显示。
            session.SelectInBrowser(second);
            await WaitForAsync(() => call.Token.IsCancellationRequested, Ct);
            call.Release();
            await WaitForAsync(() => preview.Source is WriteableBitmap { PixelSize.Width: 100 }, Ct);
            Assert.Equal(calls + 2, importer.PreviewCalls);

            // 晚到的高档位位图不得替换当前显示，也不额外解码。
            await Task.Delay(150, Ct);
            Dispatcher.UIThread.RunJobs();
            var displayed = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.Equal(new PixelSize(100, 80), displayed.PixelSize);
            Assert.Equal(calls + 2, importer.PreviewCalls);
            Assert.Equal(second, session.Selection.Path);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DamagedProjectFallingBackToItsThumbnailDoesNotDecodeAgainOnActualSize()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        byte[] damagedBytes = (byte[])ProjectRecoveryTests.CreateProject(Ct, width: 1024).Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(ProjectRecoveryTests.FindFieldValue(damagedBytes, 273), 1);
        string path = files.Add("damaged.ftif", damagedBytes);
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, path, importer: importer);
        try
        {
            // 成图损坏时按原规则回退到内嵌缩略图并提示；文件头仍是原图尺寸，所以适应模式下不再升级。
            var preview = window.FindControl<Image>("PreviewImage")!;
            var fallback = Assert.IsType<WriteableBitmap>(preview.Source);
            Assert.Equal(256, window.DisplayedPreviewLongestEdge);
            Assert.False(window.DisplayedPreviewIsFullResolution);
            var notice = window.FindControl<TextBlock>("PreviewNotice")!;
            Assert.True(notice.IsVisible);
            Assert.Equal(Strings.BrowserPreview_ShowingThumbnail, notice.Text);
            Assert.Equal(1, importer.PreviewCalls);

            // 原大触发的原尺寸解码仍只能得到缩略图：位图没有变大就不再替换，也不得反复尝试。
            SelectActualSize(window);
            await WaitForAsync(() => importer.PreviewCalls == 2, Ct);
            await Task.Delay(150, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(fallback, preview.Source);
            Assert.Equal(2, importer.PreviewCalls);
            Assert.Equal(Strings.BrowserPreview_ShowingThumbnail, notice.Text);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task NewFitSelectionIgnoresPreviousCustomZoom()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var bytes = EncodeImage(TierImageWidth, TierImageHeight, SKColors.Green, SKEncodedImageFormat.Png);
        string first = files.Add("first.png", bytes);
        string second = files.Add("second.png", bytes);
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first, pixels: TierPixels);
        try
        {
            SelectActualSize(window);
            await WaitForAsync(() => window.DisplayedPreviewIsFullResolution, Ct, TierPixels);
            FindZoomButton(window, Strings.Browser_ZoomIn).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(ZoomPercent(window) > 100);
            session.SelectInBrowser(second);
            await WaitForPreviewAsync(window, TierPixels);
            Assert.True(window.FindControl<RadioButton>("PreviewFit")!.IsChecked);
            Assert.Equal(256, window.DisplayedPreviewLongestEdge);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task VersionChangedDuringMetadataDoesNotInstallMixedPreview()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var bytes = EncodeImage(80, 60, SKColors.Green, SKEncodedImageFormat.Png);
        string first = files.Add("first.png", bytes);
        string second = files.Add("second.png", bytes);
        var importer = new ControlledImporter();
        var session = new ImageSessionService();
        var window = await OpenWithPreviewAsync(files, session, first, importer: importer);
        try
        {
            importer.AfterMetadata = path => File.WriteAllBytes(path,
                EncodeImage(123, 90, SKColors.Blue, SKEncodedImageFormat.Png));
            session.SelectInBrowser(second);
            var message = window.FindControl<TextBlock>("PreviewMessage")!;
            await WaitForAsync(() => window.DisplayedPreviewLongestEdge == 123 ||
                message.Text?.Contains(Strings.Browser_FileChangedRetry, StringComparison.Ordinal) == true, Ct);
            Assert.Equal(0, window.DisplayedPreviewLongestEdge);
            Assert.Contains(Strings.Browser_FileChangedRetry, message.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FullscreenRejectsStalePlaceholderBeforeUpgrade()
    {
        using var reduced = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        string path = files.Add("changed.png", EncodeImage(3000, 1800, SKColors.Green, SKEncodedImageFormat.Png));
        var importer = new ControlledImporter();
        var window = await OpenWithPreviewAsync(files, new ImageSessionService(), path, importer: importer, pixels: 3000L * 1800);
        try
        {
            File.WriteAllBytes(path, EncodeImage(123, 90, SKColors.Blue, SKEncodedImageFormat.Png));
            var blocked = importer.BlockPath(path);
            window.FindControl<Button>("PreviewFullscreen")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var call = await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            var fullscreen = Assert.IsType<BrowserFullscreenWindow>(window.FullscreenWindow);
            Assert.Null(fullscreen.Canvas.Source);
            call.Release();
            await WaitForAsync(() => !fullscreen.IsLoading, Ct);
            Assert.Equal(new PixelSize(123, 90), Assert.IsType<WriteableBitmap>(fullscreen.Canvas.Source).PixelSize);
        }
        finally
        {
            importer.ReleaseAll();
            window.Close();
        }
    }
}
