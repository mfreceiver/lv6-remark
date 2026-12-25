using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;
using Path = System.IO.Path;

namespace Lv6.Remark.Tests.Snapshots;

/// <summary>
/// 快照取帧必须与重绘历史无关（回归测试）。
/// 合成器只重绘脏矩形，被重绘边界切过的圆角描边会换一种抗锯齿光栅化方式，保留帧因此带着
/// “上一遍局部重绘的边界”留下的痕迹。这里在真实浏览窗口里先后制造两种不同的局部重绘历史，
/// 之后每一次 <see cref="SnapshotAssert.CaptureFrame"/> 都必须与最初的取帧逐像素一致。
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class SnapshotCaptureDeterminismTests
{
    private static readonly string[] Names = ["01.png", "02.png", "03.png"];
    private static readonly SKColor[] Colors = [SKColors.SteelBlue, SKColors.SeaGreen, SKColors.Sienna];

    [AvaloniaFact]
    public void HeadlessFrameKeepsBgraChannelOrder()
    {
        // 直接核对合成器保留帧，避免快照的独立重绘掩盖帧缓冲格式错误。
        var window = new Window
        {
            Width = 64,
            Height = 32,
            Content = new Border { Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(17, 83, 211)) },
        };
        try
        {
            window.Show();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var buffer = frame.Lock();
            Assert.Equal(Avalonia.Platform.PixelFormat.Bgra8888, buffer.Format);
            var sample = new byte[4];
            Marshal.Copy(buffer.Address + buffer.RowBytes * (buffer.Size.Height / 2) + 4 * (buffer.Size.Width / 2), sample, 0, 4);
            Assert.Equal(new byte[] { 211, 83, 17, 255 }, sample);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserDriveExtentIsIndependentOfTheTemporaryDirectory()
    {
        double? reference = null;
        for (int i = 0; i < 4; i++)
        {
            using var files = new TemporaryDirectory(fixedWidthSuffix: true);
            string folder = Directory.CreateDirectory(Path.Combine(files.Root, "样张")).FullName;
            var window = new BrowserWindow(new ImageSessionService(), null, new SnapshotDriveProvider(files.Root));
            try
            {
                window.Show();
                var tree = window.FindControl<DirectoryTree>("Folders")!;
                await tree.ShowLocationAsync(folder);
                SnapshotAssert.Settle(window);
                var scroll = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
                reference ??= scroll.Extent.Width;
                Assert.Equal(reference.Value, scroll.Extent.Width);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public async Task CaptureFrameIgnoresPartialRedrawHistory()
    {
        using var files = new TemporaryDirectory(fixedWidthSuffix: true);
        var window = await OpenThumbnailBrowserAsync(files);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            BrowserWindowThumbnailTile[] Tiles() =>
                grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().ToArray();
            Image[] Images() => Tiles().SelectMany(tile => tile.GetVisualDescendants().OfType<Image>()).ToArray();

            // 画面走稳：连续两轮推进后取帧一致才作为基准（缩略图淡入等过渡都走完）。
            using var reference = SnapshotAssert.CaptureStableFrame(window);

            // 历史 A：只刷新缩略图位图。重绘区域是各图片的边界，上沿正好切过磁贴表面的圆角。
            foreach (var image in Images())
                image.InvalidateVisual();
            SnapshotAssert.Settle(window);
            using var afterImages = SnapshotAssert.CaptureFrame(window);

            // 历史 B：整块磁贴重绘，圆角完整落在重绘区域内。
            foreach (var tile in Tiles())
                tile.InvalidateVisual();
            SnapshotAssert.Settle(window);
            using var afterTiles = SnapshotAssert.CaptureFrame(window);

            Assert.True(SamePixels(reference, afterImages), "只刷新缩略图位图后，取帧发生了变化。");
            Assert.True(SamePixels(reference, afterTiles), "整块磁贴重绘后，取帧发生了变化。");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// 取帧还必须与字形掩码由谁首次光栅化无关。Skia 的字形掩码缓存跨画布共用：同一字形由合成器的局部重绘
    /// 首次光栅化，与由取帧画布首次光栅化，边缘像素的亚像素覆盖率相差几级。这里先清空缓存并直接取一帧作为基准
    ///（全部字形都由取帧画布光栅化），再让合成器把这些文字重绘一遍，
    /// 之后的取帧必须与基准逐像素一致。
    /// </summary>
    [AvaloniaFact]
    public async Task CaptureFrameIgnoresWhichCanvasRasterizedTheGlyphsFirst()
    {
        using var files = new TemporaryDirectory(fixedWidthSuffix: true);
        var window = await OpenThumbnailBrowserAsync(files);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var captions = grid.GetVisualDescendants().OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text)).ToArray();
            Assert.NotEmpty(captions);

            // 先让画面走稳，之后的差异只可能来自字形缓存的来源。
            using (SnapshotAssert.CaptureStableFrame(window)) { }
            SKGraphics.PurgeResourceCache();
            using var reference = SnapshotAssert.CaptureFrame(window);

            foreach (var caption in captions)
                caption.InvalidateVisual();
            SnapshotAssert.Settle(window);
            using var afterCompositorRedraw = SnapshotAssert.CaptureFrame(window);

            Assert.True(SamePixels(reference, afterCompositorRedraw), "合成器重绘文字后，取帧发生了变化。");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task<BrowserWindow> OpenThumbnailBrowserAsync(TemporaryDirectory files)
    {
        string folder = Directory.CreateDirectory(Path.Combine(files.Root, "样张")).FullName;
        for (int i = 0; i < Names.Length; i++)
        {
            using var image = new SKBitmap(360, 240);
            using (var canvas = new SKCanvas(image))
                canvas.Clear(Colors[i]);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            using var output = File.Create(Path.Combine(folder, Names[i]));
            png.SaveTo(output);
        }

        var window = new BrowserWindow(new ImageSessionService(), null, new SnapshotDriveProvider(files.Root))
        {
            Width = 1120,
            Height = 680,
            ShowActivated = false
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(folder, TestContext.Current.CancellationToken));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            int Images() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                .SelectMany(tile => tile.GetVisualDescendants().OfType<Image>()).Count(image => image.Source is not null);

            // 等三张缩略图都显示出来。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (Images() < Names.Length)
                await Task.Delay(20, timeout.Token);
            return window;
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    private static bool SamePixels(SKBitmap a, SKBitmap b) =>
        a.Width == b.Width && a.Height == b.Height && a.RowBytes == b.RowBytes &&
        a.GetPixelSpan().SequenceEqual(b.GetPixelSpan());

    private sealed class SnapshotDriveProvider(string root) : IDriveProvider
    {
        public IReadOnlyList<BrowserDrive> GetDrives() => [new BrowserDrive(root, "快照磁盘")];
        public BrowserDrive? GetLocationDrive(string directory) => null;
    }
}
