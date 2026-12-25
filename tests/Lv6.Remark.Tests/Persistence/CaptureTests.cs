using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>使用真实 Skia 后端验证原图坐标合成及同修订轨迹。</summary>
public sealed class CaptureTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedCopyCancelledByDocumentChangeWarnsAndPreservesClipboard(bool switchDocument)
    {
        using var fixture = new PersistenceFixture();
        using var vm = new MainViewModel();
        var view = new EditorView();
        var window = new Window { Content = view, DataContext = vm };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.LoadBitmapIntoEditor(vm, PixelBridge.ToBitmap(PersistenceFixture.Pixels), fixture.Source);
            var clipboard = window.Clipboard!;
            await clipboard.SetTextAsync("previous clipboard content");
            var saved = new ToastContent { Title = "已保存", Text = "saved.ftif" };
            vm.Toast.ShowResult(saved);
            var hoverHost = new object();
            vm.Toast.SetHovered(hoverHost, true);
            Assert.Same(saved, vm.Toast.Current?.Content);

            var gate = new DocumentOperationGate();
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = gate.RunAsync(() => pending.Task, TestContext.Current.CancellationToken);
            view.ConfigureDocumentCopy(ct => gate.CaptureCompositeAsync(fixture.Host, fixture.Capture, ct));
            var copy = vm.CopyCommand.ExecuteAsync(null);
            var previous = fixture.Host.Active!;
            fixture.Host.Active = switchDocument ? previous with { Id = Guid.NewGuid() } : previous with { Revision = previous.Revision + 1 };
            pending.SetResult(true);
            await blocker;
            await copy;

            Assert.Equal(0, fixture.Capture.Count);
            Assert.Equal("previous clipboard content", await clipboard.TryGetTextAsync());
            Assert.False(vm.JustCopied);
            Assert.Contains("复制", vm.NotificationMessage);
            Assert.Contains("取消", vm.NotificationMessage);
            Assert.Contains("剪贴板", vm.NotificationMessage);
            Assert.Contains("未更新", vm.NotificationMessage);
            Assert.Equal(Lv6.Remark.Localization.Strings.EditorView_CopyImageCancelled, vm.Toast.Current?.Content.Text);
            Assert.Equal(EditorIcons.Warning, vm.Toast.Current?.Content.Icon);
            vm.Toast.SetHovered(hoverHost, false);
            vm.Toast.Dismiss();
            Assert.Same(saved, vm.Toast.Current?.Content);
        }
        finally
        {
            window.Close();
            view.DisposeWorkspace();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlatExportPreservesSaveFeedbackAndDirtyState(bool exportCommand)
    {
        using var fixture = new PersistenceFixture();
        using var vm = new MainViewModel();
        var view = new EditorView();
        var window = new Window { Content = view, DataContext = vm };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.LoadBitmapIntoEditor(vm, PixelBridge.ToBitmap(PersistenceFixture.Pixels), fixture.Source);
            vm.ImageFilePath = fixture.Source;
            vm.IsDirty = true;
            var savedAt = new DateTime(2020, 1, 2, 3, 4, 5);
            vm.LastSavedAt = savedAt;
            var save = fixture.MakeSave();
            vm.ConfigurePersistence(save, null, () => fixture.Host.Active);
            string target = Path.Combine(fixture.Folder, "export.png");
            fixture.Dialogs.Targets.Enqueue(new SaveTarget(target, SaveFormat.Png));

            Assert.False(vm.JustSaved);
            if (exportCommand)
                await vm.ExportImageCommand.ExecuteAsync(null);
            else
                await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.True(File.Exists(target));
            Assert.True(vm.IsDirty);
            Assert.True(fixture.Host.Active!.IsDirty);
            Assert.Equal(fixture.Source, vm.ImageFilePath);
            Assert.False(vm.JustSaved);
            Assert.Equal(savedAt, vm.LastSavedAt);
            Assert.Equal(Lv6.Remark.Localization.Strings.Toast_Exported, vm.Toast.Current?.Content.Title);
        }
        finally
        {
            window.Close();
            view.DisposeWorkspace();
        }
    }

    [AvaloniaFact]
    public async Task I4_RealCapture_ContentEdgesAndRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        const int width = 64, height = 48;
        var rows = new byte[width * height * 4];
        for (int y = 8; y < 40; y++)
        {
            for (int x = 8; x < 56; x++)
            {
                int offset = (y * width + x) * 4;
                rows[offset + 2] = 255;
                rows[offset + 3] = 255;
            }
        }

        var source = new PixelBuffer(width, height, PixelLayout.Rgba32Straight, rows);
        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var view = Assert.IsType<EditorView>(window.FindControl<EditorView>("EditorViewControl"));
            var vm = Assert.IsType<MainViewModel>(window.DataContext);
            window.LoadImage(PixelBridge.ToBitmap(source, ct));
            var rectangle = new RectangleAnnotation
            {
                StartPoint = new SKPoint(12, 12),
                EndPoint = new SKPoint(42, 34),
                FillColor = "#FFFF0000",
                StrokeWidth = 0,
                IsSelected = true
            };
            var highlight = new HighlightAnnotation
            {
                StartPoint = new SKPoint(27, 16),
                EndPoint = new SKPoint(47, 32),
                FillColor = "#FFFF00"
            };
            view.RestoreAnnotations([rectangle, highlight]);
            Dispatcher.UIThread.RunJobs();

            var canvas = Assert.IsType<Canvas>(view.FindControl<Canvas>("AnnotationCanvas"));
            var decoration = new Border { Width = 8, Height = 8, Background = Brushes.Yellow };
            canvas.Children.Add(decoration);

            var active = new SaveSession(Guid.NewGuid(), "original.png", false, false, 1, 0, default);
            var session = new TestHost(active);
            var candidate = new ImportedDocument(new ImageInfo(width, height, 0, 0), active.Path, source, [],
                new Dpi(120, 144), false, false, false, null);
            int editCommits = 0;
            var capture = view.CreateDocumentCapture(session, () => candidate, _ =>
            {
                editCommits++;
                return Task.FromResult(true);
            }, PersistenceFixture.Serializer, PersistenceFixture.Limits, "1.0.0");

            vm.Zoom = 3.0;
            vm.DpiScale = 1.5;
            var snapshot = await capture.CaptureAsync(active.Id, ct);
            Assert.Equal(1, editCommits);
            Assert.True(decoration.IsVisible);
            Assert.Equal(active.Id, snapshot.SessionId);
            Assert.Equal(1, snapshot.Revision);
            Assert.Equal(new Dpi(120, 144), snapshot.Dpi);
            Assert.Equal(source.ComputeSha256(), snapshot.BaseImage.ComputeSha256());
            Assert.Equal((width, height), (snapshot.Composite.Width, snapshot.Composite.Height));
            foreach (var (x, y) in new[] { (0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1) })
                Assert.Equal(new byte[] { 0, 0, 0, 0 }, Pixel(snapshot.Composite, x, y));
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, Pixel(snapshot.Composite, 20, 20));
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(snapshot.Composite, 30, 20));
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, Pixel(snapshot.Composite, 50, 25));

            var trace = PersistenceFixture.Serializer.Deserialize(snapshot.TraceUtf8, new TraceCanvas(width, height),
                PersistenceFixture.Limits);
            Assert.Equal(new[] { rectangle.Id, highlight.Id }, trace.Annotations.Select(annotation => annotation.Id));
            Assert.Equal("original.png", trace.Header.Source.FileName);
            Assert.All(trace.Annotations, annotation => Assert.False(annotation.IsSelected));

            vm.Zoom = 0.6;
            vm.DpiScale = 2.0;
            var otherZoom = await capture.CaptureAsync(active.Id, ct);
            Assert.Equal(snapshot.Composite.ComputeSha256(), otherZoom.Composite.ComputeSha256());

            view.RestoreAnnotations([highlight]);
            Dispatcher.UIThread.RunJobs();
            session.Active = active with { Revision = 2, Path = "upgraded.ftif" };
            var deletedBelow = await capture.CaptureAsync(active.Id, ct);

            window.LoadImage(PixelBridge.ToBitmap(source, ct));
            view.RestoreAnnotations([highlight]);
            Dispatcher.UIThread.RunJobs();
            var cleanReference = view.CaptureDocumentComposite(source, [highlight], ct);
            Assert.Equal(cleanReference.ComputeSha256(), deletedBelow.Composite.ComputeSha256());
            Assert.Equal(2, deletedBelow.Revision);
            var newTrace = PersistenceFixture.Serializer.Deserialize(deletedBelow.TraceUtf8, new TraceCanvas(width, height),
                PersistenceFixture.Limits);
            Assert.Equal(trace.Header.CreatedAt, newTrace.Header.CreatedAt);
            Assert.Equal(highlight.Id, Assert.Single(newTrace.Annotations).Id);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public async Task Save_KeyboardEntryUsesTheSameTransactionAsSaveAs()
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        using var vm = new MainViewModel();
        var view = new EditorView();
        var window = new Window { Content = view, DataContext = vm };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.LoadBitmapIntoEditor(vm, PixelBridge.ToBitmap(PersistenceFixture.Pixels, ct), f.Source);
            vm.ImageFilePath = f.Source;
            vm.IsDirty = true;

            var save = f.MakeSave();
            save.Committed += result =>
            {
                vm.ApplyCommittedDocument(result.FtifPath, f.Host.Active!.IsDirty);
                return Task.CompletedTask;
            };
            var switches = new DocumentSwitchService(f.Host, save, f.Importer);
            vm.ConfigurePersistence(save, switches, () => f.Host.Active);
            Assert.True(vm.SaveCommand.CanExecute(null));
            Assert.True(view.Focus());
            window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            await (vm.SaveCommand.ExecutionTask ?? throw new InvalidOperationException("快捷键未触发保存。"));

            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.JustSaved);
            Assert.False(vm.JustCopied);
            var toolbar = Assert.Single(view.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var saveButton = toolbar.FindControl<Button>("SaveImageButton")!;
            // 保存按钮：图标叠放换肤 + 下方一行操作名。
            var stack = Assert.Single(Assert.IsType<StackPanel>(saveButton.Content).Children.OfType<Panel>());
            var feedback = Assert.Single(stack.Children.OfType<AppIcon>(), icon => icon.Classes.Contains("active"));
            Assert.Same(EditorIcons.GetGeometry(EditorIcons.Success), feedback.Data);
            Assert.False(vm.IsDirty);
            Assert.Equal(f.Target, vm.ImageFilePath);
            Assert.Contains(f.Target, vm.RecentImageFiles);
            Assert.Equal(1, f.Host.Commits);
            Assert.Equal(1, f.Dialogs.Upgrades);

            string export = Path.Combine(f.Folder, "only-export.png");
            f.Dialogs.Targets.Enqueue(new SaveTarget(export, SaveFormat.Png));
            await vm.SaveAsCommand.ExecuteAsync(null);
            Assert.True(File.Exists(export));
            Assert.Equal(1, f.Host.Commits);
            Assert.Equal(f.Target, vm.ImageFilePath);
            Assert.DoesNotContain(export, vm.RecentImageFiles);
        }
        finally
        {
            window.Close();
            view.DisposeWorkspace();
        }
    }

    // PixelBridge 把新分配的像素数组零复制移交 PixelBuffer 的回归：与独立参考实现逐字节等价、
    // 方向与透明度语义不变、取消仍然生效、整图分配由约 2× 回到 1×。
    private const int AllocationSize = 1024;

    // 行距 24 字节：5 像素 × 4 字节 + 4 字节随机填充（奇数宽度、非紧凑行距）；填充区不得进入输出。
    private const int PaddedRowBytes = 24;
    private const int PaddedWidth = 5;
    private const int PaddedHeight = 3;

    private sealed record BitmapCase(string Name, SKColorType ColorType, SKAlphaType AlphaType, byte[] Alphas);

    private static readonly BitmapCase[] BitmapCases =
    [
        new("BGRA 不透明", SKColorType.Bgra8888, SKAlphaType.Opaque, [0, 77, 255]),
        new("RGBA 不透明", SKColorType.Rgba8888, SKAlphaType.Opaque, [0, 77, 255]),
        new("BGRA 全不透明 Premul", SKColorType.Bgra8888, SKAlphaType.Premul, [255]),
        new("RGBA 全不透明 Unpremul", SKColorType.Rgba8888, SKAlphaType.Unpremul, [255]),
        new("BGRA 半透明 Premul", SKColorType.Bgra8888, SKAlphaType.Premul, [0, 255, 128, 17, 200, 1]),
        new("RGBA 半透明 Unpremul", SKColorType.Rgba8888, SKAlphaType.Unpremul, [0, 255, 128, 7, 250])
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void PixelBridgeFromBitmapMatchesReferenceForEveryOrigin(int orientation)
    {
        var origin = (SKEncodedOrigin)orientation;
        var ct = TestContext.Current.CancellationToken;
        var failures = new List<string>();
        foreach (var c in BitmapCases)
        {
            using var bitmap = MakePaddedBitmap(c);
            bool opaque = c.AlphaType == SKAlphaType.Opaque || c.Alphas.All(alpha => alpha == 255);
            PixelLayout?[] layouts = opaque
                ? [null, PixelLayout.Rgb24, PixelLayout.Rgba32Straight]
                : [null, PixelLayout.Rgba32Straight];
            foreach (var layout in layouts)
            {
                byte[] expected = ReferencePixels(bitmap, layout, origin, out int width, out int height,
                    out PixelLayout result);
                PixelBuffer actual = PixelBridge.FromBitmap(bitmap, layout, origin, ct);
                bool same = (actual.Width, actual.Height, actual.Layout) == (width, height, result) &&
                    actual.Stride * actual.Height == expected.Length &&
                    CopyRows(actual).AsSpan().SequenceEqual(expected);
                if (!same)
                    failures.Add($"{c.Name} layout={layout} origin={origin}");
            }

            if (!opaque)
            {
                // 底图为 RGB24 时遇到非不透明像素仍然拒绝，而不是静默丢弃 Alpha。
                Assert.Throws<InvalidDataException>(() =>
                    PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24, origin, ct));
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData(SKAlphaType.Opaque, PixelLayout.Rgb24)]
    [InlineData(SKAlphaType.Premul, PixelLayout.Rgba32Straight)]
    public void PixelBridgeFromBitmapAllocatesThePixelRowsOnce(SKAlphaType alpha, PixelLayout expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bitmap = new SKBitmap(new SKImageInfo(AllocationSize, AllocationSize, SKColorType.Bgra8888, alpha));
        bitmap.Erase(alpha == SKAlphaType.Opaque ? SKColors.Navy : SKColors.Transparent);
        _ = PixelBridge.FromBitmap(bitmap, ct: ct);
        long before = GC.GetAllocatedBytesForCurrentThread();

        PixelBuffer pixels = PixelBridge.FromBitmap(bitmap, ct: ct);

        AssertRowsAllocatedOnce(GC.GetAllocatedBytesForCurrentThread() - before, pixels, expected);
    }

    [Fact]
    public void PixelBridgeOnWhiteAllocatesThePixelRowsOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new PixelBuffer(AllocationSize, AllocationSize, PixelLayout.Rgba32Straight,
            new byte[AllocationSize * AllocationSize * 4]);
        _ = PixelBridge.OnWhite(source, ct);
        long before = GC.GetAllocatedBytesForCurrentThread();

        PixelBuffer white = PixelBridge.OnWhite(source, ct);

        AssertRowsAllocatedOnce(GC.GetAllocatedBytesForCurrentThread() - before, white, PixelLayout.Rgb24);
    }

    [Fact]
    public void PixelBridgeConversionStillHonoursACancelledToken()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var bitmap = new SKBitmap(new SKImageInfo(3, 2, SKColorType.Bgra8888, SKAlphaType.Premul));
        var source = new PixelBuffer(3, 2, PixelLayout.Rgba32Straight, new byte[24]);

        Assert.Throws<OperationCanceledException>(() => PixelBridge.FromBitmap(bitmap, ct: cancelled.Token));
        Assert.Throws<OperationCanceledException>(() =>
            PixelBridge.FromBitmap(bitmap, PixelLayout.Rgba32Straight, (SKEncodedOrigin)8, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => PixelBridge.OnWhite(source, cancelled.Token));
    }

    [Fact]
    public void ExportVerifyTiffHashesPixelsWithTheCallerToken()
    {
        using var f = new PersistenceFixture();
        var writer = new EditorImageFileWriter(f.Codec);
        var pixels = PersistenceFixture.Pixels;
        // 替身解码器忽略令牌：非 FLAT 开头的输入直接返回与成图相同的像素，取消只能来自随后的像素哈希。
        var plain = new byte[] { 0, 1, 2, 3 };
        using var live = new MemoryStream(plain);
        writer.Verify(live, pixels, ExportFormat.Tiff, TestContext.Current.CancellationToken);
        Assert.Equal(1, f.Codec.PlainReads);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var again = new MemoryStream(plain);
        Assert.Throws<OperationCanceledException>(() =>
            writer.Verify(again, pixels, ExportFormat.Tiff, cancelled.Token));
        Assert.Equal(2, f.Codec.PlainReads);
    }

    [Fact]
    public void ExportVerifyPngHonoursACancelledToken()
    {
        using var f = new PersistenceFixture();
        var writer = new EditorImageFileWriter(f.Codec);
        var pixels = PersistenceFixture.Pixels;
        using var bitmap = PixelBridge.ToStraightBitmap(pixels, TestContext.Current.CancellationToken);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Assert.NotNull(encoded);
        using var live = new MemoryStream(encoded.ToArray());
        writer.Verify(live, pixels, ExportFormat.Png, TestContext.Current.CancellationToken);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var again = new MemoryStream(encoded.ToArray());
        Assert.Throws<OperationCanceledException>(() =>
            writer.Verify(again, pixels, ExportFormat.Png, cancelled.Token));
    }

    private static void AssertRowsAllocatedOnce(long allocated, PixelBuffer pixels, PixelLayout expected)
    {
        Assert.Equal(expected, pixels.Layout);
        Assert.Equal((AllocationSize, AllocationSize, AllocationSize * Channels(expected)),
            (pixels.Width, pixels.Height, pixels.Stride));
        // 防御性复制会让整图数组出现两次（RGB24 约 6 MiB、RGBA32 约 8 MiB）；预留 1/4 容纳零散小对象。
        long rowsBytes = (long)AllocationSize * AllocationSize * Channels(expected);
        Assert.InRange(allocated, rowsBytes, rowsBytes + rowsBytes / 4);
    }

    private static int Channels(PixelLayout layout) => layout == PixelLayout.Rgb24 ? 3 : 4;

    private static byte[] CopyRows(PixelBuffer pixels)
    {
        var bytes = new byte[pixels.Stride * pixels.Height];
        for (int y = 0; y < pixels.Height; y++)
            pixels.GetRow(y).CopyTo(bytes.AsSpan(y * pixels.Stride));
        return bytes;
    }

    private static SKBitmap MakePaddedBitmap(BitmapCase c)
    {
        var bitmap = new SKBitmap(new SKImageInfo(PaddedWidth, PaddedHeight, c.ColorType, c.AlphaType), PaddedRowBytes);
        var random = new Random(20261219);
        // Skia 把最后一行按紧凑宽度分配：(高度 − 1) × 行距 + 宽度 × 4 = 68 字节，而不是 3 × 24 = 72。
        // 必须按实际字节数生成与复制，否则 Marshal.Copy 会越过原生缓冲区；前两行的填充字节仍是随机值。
        var bytes = new byte[bitmap.GetPixelSpan().Length];
        random.NextBytes(bytes);
        for (int i = 0; i < PaddedWidth * PaddedHeight; i++)
        {
            byte alpha = c.Alphas[i % c.Alphas.Length];
            var pixel = bytes.AsSpan(i / PaddedWidth * PaddedRowBytes + i % PaddedWidth * 4, 4);
            for (int channel = 0; channel < 3; channel++)
            {
                // 预乘数据保持 color ≤ alpha，不依赖非法预乘值的舍入；AlphaType 为 Opaque 时 alpha 字节被忽略。
                pixel[channel] = (byte)(pixel[channel] % (c.AlphaType == SKAlphaType.Premul ? alpha + 1 : 256));
            }

            pixel[3] = alpha;
        }

        Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
        return bitmap;
    }

    // 独立的参考实现：EXIF 方向拆成初等变换的组合（≥5 先转置；2、6 水平镜像；3、7 旋转 180°；4、8 垂直镜像），
    // 直通颜色用浮点半进位还原，不复用 PixelBridge 的分支与取整写法。
    private static byte[] ReferencePixels(SKBitmap bitmap, PixelLayout? layout, SKEncodedOrigin origin, out int width,
        out int height, out PixelLayout result)
    {
        int sourceWidth = bitmap.Width;
        int sourceHeight = bitmap.Height;
        bool opaque = bitmap.AlphaType == SKAlphaType.Opaque;
        bool premul = bitmap.AlphaType == SKAlphaType.Premul;
        bool bgra = bitmap.ColorType == SKColorType.Bgra8888;
        var pixels = bitmap.GetPixelSpan();
        bool transparent = false;
        for (int y = 0; y < sourceHeight && !transparent; y++)
        {
            for (int x = 0; x < sourceWidth; x++)
            {
                if (!opaque && pixels[y * bitmap.RowBytes + x * 4 + 3] != 255)
                {
                    transparent = true;
                    break;
                }
            }
        }

        bool rgba = layout == PixelLayout.Rgba32Straight || layout is null && transparent;
        int channels = rgba ? 4 : 3;
        int direction = (int)origin;
        bool transpose = direction >= 5;
        width = transpose ? sourceHeight : sourceWidth;
        height = transpose ? sourceWidth : sourceHeight;
        result = rgba ? PixelLayout.Rgba32Straight : PixelLayout.Rgb24;
        var rows = new byte[width * height * channels];
        for (int y = 0; y < sourceHeight; y++)
        {
            for (int x = 0; x < sourceWidth; x++)
            {
                var stored = pixels.Slice(y * bitmap.RowBytes + x * 4, 4);
                byte alpha = opaque ? (byte)255 : stored[3];
                int red = stored[bgra ? 2 : 0];
                int green = stored[1];
                int blue = stored[bgra ? 0 : 2];
                if (alpha == 0)
                    (red, green, blue) = (0, 0, 0);
                else if (premul)
                    (red, green, blue) = (Straight(red, alpha), Straight(green, alpha), Straight(blue, alpha));

                (int u, int v) = transpose ? (y, x) : (x, y);
                if (direction is 2 or 6)
                    u = width - 1 - u;
                else if (direction is 3 or 7)
                    (u, v) = (width - 1 - u, height - 1 - v);
                else if (direction is 4 or 8)
                    v = height - 1 - v;

                int dest = (v * width + u) * channels;
                rows[dest] = (byte)red;
                rows[dest + 1] = (byte)green;
                rows[dest + 2] = (byte)blue;
                if (rgba)
                    rows[dest + 3] = alpha;
            }
        }

        return rows;
    }

    private static int Straight(int premultiplied, int alpha) =>
        Math.Min(255, (int)Math.Round(premultiplied * 255.0 / alpha, MidpointRounding.AwayFromZero));

    private static byte[] Pixel(PixelBuffer pixels, int x, int y) => pixels.GetRow(y).Slice(x * 4, 4).ToArray();
}
