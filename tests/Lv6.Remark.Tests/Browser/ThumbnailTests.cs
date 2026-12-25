using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed class ThumbnailTests
{
    [Fact]
    public async Task PreviewRejectsAStaleFileStampAfterReadingTheComposite()
    {
        using var files = new BrowserTestFiles();
        string project = files.Add("changed.tif", [73, 73, 42, 0]);
        var key = ThumbnailKey.FromFile(project, BrowserImageDecoder.PreviewTarget);
        File.AppendAllText(project, "changed");
        var reader = new TiffPreviewDouble();
        var decoder = new BrowserImageDecoder(new ImageImportDispatcher(reader, new TraceSerializer(), new FtifLimits()));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            decoder.DecodePreviewAsync(key, TestContext.Current.CancellationToken));
        Assert.Equal(Strings.Browser_FileChangedRetry, error.Message);
        Assert.Equal(["probe", "composite"], reader.Calls);
    }

    [Theory]
    [InlineData(120, 1, 256)]
    [InlineData(168, 1.5, 256)]
    [InlineData(232, 1.25, 320)]
    [InlineData(232, 1.5, 384)]
    [InlineData(256, 1.25, 320)]
    [InlineData(256, 1.251, 384)]
    [InlineData(232, 2, 512)]
    [InlineData(400, 3, 1024)]
    [InlineData(400, double.NaN, 448)]
    [InlineData(400, double.PositiveInfinity, 448)]
    [InlineData(400, double.NegativeInfinity, 448)]
    [InlineData(400, 0, 448)]
    [InlineData(400, -1, 448)]
    public void ThumbnailEdgeUsesSelectedSizeAndDpi(int width, double dpi, int expected)
    {
        Assert.Equal(expected, BrowserViewModel.GetThumbnailEdge(width, dpi));
    }

    [Fact]
    public void ResizePreservesBlockEdgesAndAveragesFineDetail()
    {
        const int width = 512;
        const int height = 256;
        var rows = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // 中间区域的细格应收敛到均匀灰色，两边整色区域的边界对齐到输出像素。
                byte value = x < width / 4 ? (byte)0 : x >= width * 3 / 4 ? (byte)255 :
                    (byte)((((x + 3) / 8 + (y + 3) / 8) % 2) * 255);
                rows.AsSpan((y * width + x) * 3, 3).Fill(value);
            }
        }

        var source = new PixelBuffer(width, height, PixelLayout.Rgb24, rows);
        var result = PixelBridge.Resize(source, 32, TestContext.Current.CancellationToken);
        Assert.Equal((32, 16), (result.Width, result.Height));
        for (int y = 0; y < result.Height; y++)
        {
            var row = result.GetRow(y);
            for (int x = 0; x < row.Length; x++)
            {
                if (x < 8 * 3)
                    Assert.Equal(0, row[x]);
                else if (x >= 24 * 3)
                    Assert.Equal(255, row[x]);
                else
                    Assert.InRange(row[x], 126, 129);
            }
        }
    }

    [AvaloniaFact]
    public async Task ClearingThumbnailCacheRedecodesTheSameSizeAndPreservesOutstandingLease()
    {
        int calls = 0;
        using var cache = new ThumbnailCache((key, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(16));
        });
        var key = new ThumbnailKey(Path.GetFullPath("test.png"), DateTime.UnixEpoch, 1, 256);
        var ct = TestContext.Current.CancellationToken;

        using var first = await cache.GetAsync(key, 0, ct);
        cache.Clear();
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(new PixelSize(2, 2), first.Bitmap.PixelSize);
        using var second = await cache.GetAsync(key, 0, ct);
        Assert.NotSame(first.Bitmap, second.Bitmap);
        Assert.Equal(2, calls);
    }

    [AvaloniaFact]
    public async Task ByteBudgetEvictsLeastRecentlyUsedAndPreservesOutstandingLease()
    {
        string path = Path.GetFullPath("example.png");
        int calls = 0;
        using var cache = new ThumbnailCache((key, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(32L << 20));
        });
        var a = new ThumbnailKey(path, DateTime.UnixEpoch, 1, 120);
        var b = a with { Length = 2 };
        var c = a with { TargetEdge = 168 };
        var ct = TestContext.Current.CancellationToken;

        using var originalA = await cache.GetAsync(a, 0, ct);
        Assert.True(originalA.IsNewlyDecoded);
        using var originalB = await cache.GetAsync(b, 0, ct);
        using (var touch = await cache.GetAsync(a, 0, ct))
        {
            Assert.Same(originalA.Bitmap, touch.Bitmap);
            Assert.False(touch.IsNewlyDecoded);
        }
        using var leaseC = await cache.GetAsync(c, 0, ct);

        Assert.Equal(64L << 20, cache.Bytes);
        Assert.Equal(3, calls);
        // b 被逐出时 originalB 仍在借用：再次请求收编同一份位图，不再解码出第二份。
        using var reloadedB = await cache.GetAsync(b, 0, ct);
        Assert.Same(originalB.Bitmap, reloadedB.Bitmap);
        Assert.Equal(new PixelSize(2, 2), originalB.Bitmap.PixelSize);
        Assert.Equal(3, calls);
        Assert.Equal(64L << 20, cache.Bytes);

        cache.Invalidate(path);
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(new PixelSize(2, 2), originalA.Bitmap.PixelSize);
    }

    [AvaloniaFact]
    public async Task CoalescingKeepsOtherSubscriberAndRejectsLateGeneration()
    {
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var cache = new ThumbnailCache(async (key, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                oldStarted.SetResult();
                await completeOld.Task;
            }
            else
            {
                secondStarted.TrySetResult();
                await completeSecond.Task;
            }
            return MakeBitmap(16);
        });
        var ct = TestContext.Current.CancellationToken;
        var key = new ThumbnailKey(Path.GetFullPath("test.png"), DateTime.UnixEpoch, 42, 120);
        var old = cache.GetAsync(key, 0, ct).AsTask();
        await oldStarted.Task.WaitAsync(ct);
        cache.SetGeneration(1);

        using var subscriber = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var canceled = cache.GetAsync(key, 1, subscriber.Token).AsTask();
        await secondStarted.Task.WaitAsync(ct);
        var survivor = cache.GetAsync(key, 1, ct).AsTask();
        subscriber.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        completeSecond.SetResult();
        using var result = await survivor;
        completeOld.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        using var hit = await cache.GetAsync(key, 1, ct);
        Assert.Same(result.Bitmap, hit.Bitmap);
        Assert.Equal(2, calls);
        Assert.Equal(16, cache.Bytes);
    }

    [AvaloniaFact]
    public async Task ProjectThumbnailUsesSubIfdAndPreviewReadsOnlyComposite()
    {
        using var files = new BrowserTestFiles();
        string project = files.Add("项目 图.tif", [73, 73, 42, 0]);
        var reader = new TiffPreviewDouble();
        var decoder = new BrowserImageDecoder(new ImageImportDispatcher(reader, new TraceSerializer(), new FtifLimits()));
        var ct = TestContext.Current.CancellationToken;
        var thumb = await decoder.DecodeAsync(ThumbnailKey.FromFile(project, 256), ct);
        using (thumb.Bitmap)
        {
            Assert.Equal(new PixelSize(256, 128), thumb.Bitmap.PixelSize);
            Assert.Null(thumb.AnnotationCount);
        }
        Assert.Equal(["probe", "thumbnail"], reader.Calls);

        reader.Calls.Clear();
        var preview = await decoder.DecodeAsync(ThumbnailKey.FromFile(project, 0), ct);
        using (preview.Bitmap)
        {
            Assert.Equal(new PixelSize(512, 256), preview.Bitmap.PixelSize);
        }
        Assert.Equal(["probe", "composite"], reader.Calls);

        reader.Calls.Clear();
        var highDpi = await decoder.DecodeAsync(ThumbnailKey.FromFile(project, 384), ct);
        using (highDpi.Bitmap)
        {
            Assert.Equal(new PixelSize(384, 192), highDpi.Bitmap.PixelSize);
        }
        Assert.Equal(["probe", "composite"], reader.Calls);

        reader.Calls.Clear();
        reader.CompositeBroken = true;
        var fallback = await decoder.DecodeAsync(ThumbnailKey.FromFile(project, 384), ct);
        using (fallback.Bitmap)
        {
            Assert.Equal(new PixelSize(256, 128), fallback.Bitmap.PixelSize);
        }
        Assert.Equal(["probe", "composite", "thumbnail"], reader.Calls);

        reader.Calls.Clear();
        reader.CompositeBroken = false;
        reader.HasThumbnail = false;
        var missingThumbnail = await decoder.DecodeAsync(ThumbnailKey.FromFile(project, 256), ct);
        using (missingThumbnail.Bitmap)
        {
            Assert.Equal(new PixelSize(256, 128), missingThumbnail.Bitmap.PixelSize);
        }
        Assert.Equal(["probe", "thumbnail", "composite"], reader.Calls);

        reader.Calls.Clear();
        reader.IsFtif = false;
        string standard = files.Add("标准图.ftif", [77, 77, 0, 42]);
        var page = await decoder.DecodeAsync(ThumbnailKey.FromFile(standard, 0), ct);
        using (page.Bitmap)
        {
            Assert.Equal(new PixelSize(32, 24), page.Bitmap.PixelSize);
            Assert.Equal(0, page.AnnotationCount);
        }
        Assert.Equal(["probe", "first-page"], reader.Calls);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewCompletesPendingLayoutBeforeChoosingResolution(bool zeroWidth)
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("pending.ftif");
        var importer = new LayoutPreviewImporter();
        var window = new BrowserWindow(new ImageSessionService(), importer,
            files.DriveProvider, NoOpBrowserDirectoryWatcher.Instance, null)
        {
            Width = 1200,
            Height = 750,
            DisplayOptions = new BrowserDisplayOptions(DirectoryWidth: 420, PreviewHeight: 320)
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, TestContext.Current.CancellationToken));
            var stage = window.FindControl<Border>("PreviewStage")!;
            var size = zeroWidth ? Border.WidthProperty : Border.HeightProperty;
            stage.SetValue(size, 0d);
            window.UpdateLayout();
            Assert.Equal(0, zeroWidth ? stage.Bounds.Width : stage.Bounds.Height);
            // 尺寸限制刚解除，下一帧尚未排布。同步元数据返回后应主动完成布局。
            stage.ClearValue(size);
            window.SelectTile(path);
            Assert.True(stage.Bounds.Width > 0 && stage.Bounds.Height > 0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            Assert.InRange(stage.Bounds.Width * window.RenderScaling, 257, 512);
            Assert.True(stage.Bounds.Height * 4 >= stage.Bounds.Width);
            Assert.Equal(512, await importer.FirstPreviewEdge.Task.WaitAsync(timeout.Token));
            while (window.DisplayedPreviewLongestEdge == 0)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(512, window.DisplayedPreviewLongestEdge);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class LayoutPreviewImporter : IImageImportDispatcher
    {
        public TaskCompletionSource<int?> FirstPreviewEdge { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Purpose == ImportPurpose.Preview)
                FirstPreviewEdge.TrySetResult(request.MaxEdge);
            int width = request.MaxEdge ?? 1024;
            int height = width / 4;
            return Task.FromResult<ImportedImage>(new DisplayImage(new ImageInfo(1024, 256, 0, 0),
                new PixelBuffer(width, height, PixelLayout.Rgb24, new byte[width * height * 3])));
        }
    }

    [AvaloniaTheory]
    [InlineData("dispose")]
    [InlineData("generation")]
    [InlineData("invalidate")]
    public async Task RequestInvalidatedAfterAdmissionCannotBorrowTheNewBitmap(string operation)
    {
        using var files = new BrowserTestFiles();
        var first = ThumbnailKey.FromFile(files.Add("first.png"), 256);
        var second = ThumbnailKey.FromFile(files.Add("second.png"), 256);
        var ct = TestContext.Current.CancellationToken;
        Action? onEviction = null;
        using var cache = new ThumbnailCache((key, _) => Task.FromResult(new DecodedBitmap(
            new CountingBitmap(onDispose: key == first ? onEviction : null), 16, 2, 2, null)), entryLimit: 1);

        // 新图入账后，解码任务在锁外释放被逐出的旧图，此时尚未向等待者交付借用。
        bool evicted = false;
        onEviction = () =>
        {
            evicted = true;
            switch (operation)
            {
                case "dispose": cache.Dispose(); break;
                case "generation": cache.SetGeneration(1); break;
                case "invalidate": cache.Invalidate(second.FullPath); break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
        };
        using (await cache.GetAsync(first, 0, ct)) { }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetAsync(second, 0, ct).AsTask());
        Assert.True(evicted);
        Assert.Equal(0, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task CancellationAfterPreviewImportReleasesTheDecodeSlot()
    {
        using var files = new BrowserTestFiles();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var key = ThumbnailKey.FromFile(files.Add("preview.ftif"), 0);
        var decoder = new BrowserImageDecoder(new BlockingThumbnailImporter { BeforeReturn = cancel.Cancel });
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decoder.DecodeAsync(key, cancel.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var next = new BrowserImageDecoder(new BlockingThumbnailImporter());
        using var bitmap = (await next.DecodeAsync(key, timeout.Token)).Bitmap;
        Assert.Equal(new PixelSize(1, 1), bitmap.PixelSize);
    }

    [AvaloniaFact]
    public async Task QueuedThumbnailsUseOneSlotAndDoNotDelayThePreview()
    {
        using var files = new BrowserTestFiles();
        var importer = new BlockingThumbnailImporter();
        var decoder = new BrowserImageDecoder(importer);
        var ct = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var first = decoder.DecodeAsync(ThumbnailKey.FromFile(files.Add("a.ftif"), 384), timeout.Token);
        await importer.ThumbnailStarted.Task.WaitAsync(timeout.Token);
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var second = decoder.DecodeAsync(ThumbnailKey.FromFile(files.Add("b.ftif"), 384), queued.Token);
        var preview = await decoder.DecodeAsync(ThumbnailKey.FromFile(files.Add("c.ftif"), 0), timeout.Token);
        using var bitmap = preview.Bitmap;
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, importer.ThumbnailCalls);

        queued.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        timeout.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [AvaloniaFact]
    public async Task TileRejectsFileChangedAfterDecodeBeforeDisplay()
    {
        using var folder = new BrowserTestFiles();
        folder.Add("listed.png");
        using var source = new BrowserTestFiles();
        string path = source.Add("tile.png");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var importer = new BlockingThumbnailImporter { BlockOnly = path };
        var window = new BrowserWindow(new ImageSessionService(), importer, folder.DriveProvider,
            NoOpBrowserDirectoryWatcher.Instance, null)
        {
            DisplayOptions = new BrowserDisplayOptions(ThumbnailSize: 1, PreviewCollapsed: true)
        };
        var panel = new Grid();
        var host = new Window { Content = panel };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(folder.Directory, ct));
            var rows = window.FindControl<ListBox>("ThumbnailRows")!;
            while (!rows.Items.OfType<BrowserRow>().Any())
                await Task.Delay(10, ct);
            var row = Assert.Single(rows.Items.OfType<BrowserRow>());
            host.Show();
            host.UpdateLayout();
            Assert.Same(host, TopLevel.GetTopLevel(panel));
            // 独立磁贴不受目录监视刷新影响。只延后挂载时捕获的 UI 续体，解码和缓存照常运行。
            int edge = row.TargetEdge;
            var tile = new BrowserWindowThumbnailTile(window, path, row.TileWidth, edge);
            var key = ThumbnailKey.FromFile(path, edge);
            var shared = window.LoadThumbnailAsync(key, window.PublishedGeneration, ct).AsTask();
            if (await Task.WhenAny(shared, importer.ThumbnailStarted.Task).WaitAsync(ct) == shared)
            {
                using var unexpected = await shared;
                Assert.Fail("解码未经过预期的缩略图导入请求。");
            }
            var previous = SynchronizationContext.Current!;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DelayedPosts(previous, gate.Task));
                panel.Children.Add(tile);
                Assert.Same(host, TopLevel.GetTopLevel(tile));
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }

            importer.ReleaseThumbnail.TrySetResult();
            using var decoded = await shared;
            Assert.Equal(1, importer.ThumbnailCalls);
            Assert.True(key.IsCurrent());
            File.AppendAllText(path, "changed");
            gate.TrySetResult();
            while (!tile.Classes.Contains("unavailable"))
                await Task.Delay(10, ct);
            Assert.Contains(Strings.Browser_FileChangedRetry, Assert.IsType<string>(ToolTip.GetTip(tile)));
            Assert.Null(Assert.Single(tile.GetVisualDescendants().OfType<Image>()).Source);
        }
        finally
        {
            gate.TrySetResult();
            host.Close();
            window.Close();
        }
    }

    private sealed class DelayedPosts(SynchronizationContext inner, Task release) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => _ = ForwardAsync(d, state);

        private async Task ForwardAsync(SendOrPostCallback callback, object? state)
        {
            await release.ConfigureAwait(false);
            inner.Post(callback, state);
        }
    }

    [AvaloniaFact]
    public async Task GridResizeChangesColumnsWithoutChangingThumbnailSizeOrProgress()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("a.ftif");
        files.Add("b.ftif");
        var window = new BrowserWindow(new ImageSessionService(), new BlockingThumbnailImporter())
        {
            Width = 1200,
            Height = 750,
            DisplayOptions = new BrowserDisplayOptions(ThumbnailSize: 2, PreviewCollapsed: true)
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            grid.Width = 395;
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, timeout.Token));
            await WaitForColumns(1);
            var progress = window.FindControl<TextBlock>("ThumbnailProgress")!;
            window.OnThumbnailFinished(path, window.Generation, 256);
            Assert.Equal(string.Format(Strings.Browser_ThumbnailProgress, 1, 2), progress.Text);

            grid.Width = 399;
            window.UpdateLayout();
            Assert.Single(grid.Items.OfType<BrowserRow>().First().Paths);
            var rows = grid.ItemsSource;
            grid.Width = 530;
            window.UpdateLayout();
            Assert.NotSame(rows, grid.ItemsSource);
            Assert.Equal(2, grid.Items.OfType<BrowserRow>().First().Paths.Count);

            var row = grid.Items.OfType<BrowserRow>().First();
            Assert.Equal((232, 256), (row.TileWidth, row.TargetEdge));
            Assert.Equal(string.Format(Strings.Browser_ThumbnailProgress, 1, 2), progress.Text);

            async Task WaitForColumns(int columns)
            {
                while (grid.Items.OfType<BrowserRow>().FirstOrDefault()?.Paths.Count != columns)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20, timeout.Token);
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(0, 120)]
    [InlineData(1, 168)]
    [InlineData(2, 232)]
    public async Task TogglingPreviewKeepsThumbnailDimensions(int size, int width)
    {
        using var files = new BrowserTestFiles();
        for (int i = 0; i < 10; i++)
            files.Add($"{i}.ftif");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var window = new BrowserWindow(new ImageSessionService(), new BlockingThumbnailImporter())
        {
            Width = 1024,
            Height = 700,
            DisplayOptions = new BrowserDisplayOptions(ThumbnailSize: size)
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, timeout.Token));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var toggle = window.FindControl<Button>("PreviewToggle")!;
            var preview = window.FindControl<Grid>("PreviewPanel")!;
            var expanded = grid.Items.OfType<BrowserRow>().First();
            double expandedWidth = grid.Bounds.Width;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (preview.IsVisible)
                await Task.Delay(20, timeout.Token);
            window.UpdateLayout();
            // D167：预览在左栏底部，不占横向预算；收起后缩略图行宽、每行张数与图块尺寸都不变（只有设置栏占右栏）。
            Assert.False(preview.IsEffectivelyVisible);
            var collapsed = grid.Items.OfType<BrowserRow>().First();
            Assert.Equal(expandedWidth, grid.Bounds.Width);
            Assert.Equal(expanded.Paths.Count, collapsed.Paths.Count);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var restored = grid.Items.OfType<BrowserRow>().First();
            Assert.Equal(expanded.Paths.Count, restored.Paths.Count);

            Assert.Equal(width, expanded.TileWidth);
            Assert.Equal((width, expanded.TargetEdge), (collapsed.TileWidth, collapsed.TargetEdge));
            Assert.Equal((width, expanded.TargetEdge), (restored.TileWidth, restored.TargetEdge));

        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ThumbnailBudgetRetainsThirtyTwoSquare1024Bitmaps()
    {
        const long bytesPerTile = 1024 * 1024 * 4;
        int decodes = 0;
        using var cache = new ThumbnailCache((_, _) =>
        {
            decodes++;
            return Task.FromResult(MakeBitmap(bytesPerTile));
        }, BrowserWindow.ThumbnailByteBudget);
        var ct = TestContext.Current.CancellationToken;
        var keys = Enumerable.Range(0, 33)
            .Select(i => new ThumbnailKey(Path.GetFullPath($"tile-{i}.ftif"), DateTime.UnixEpoch, 0, 1024)).ToArray();
        foreach (var key in keys)
        {
            using var lease = await cache.GetAsync(key, 0, ct);
        }

        Assert.Equal(32 * bytesPerTile, cache.Bytes);
        using var retained = await cache.GetAsync(keys[1], 0, ct);
        Assert.Equal(33, decodes);
        using var evicted = await cache.GetAsync(keys[0], 0, ct);
        Assert.Equal(34, decodes);
    }

    /// <summary>
    /// 实现说明：条目被逐出时仍有借用方在用，再次请求同一张图应收编那一份，
    /// 而不是再解码一份——两份 8000×6000 的位图同时留在内存里会让退出全屏后的占用多出一整张大图。
    /// </summary>
    [AvaloniaFact]
    public async Task EvictedEntryStillLeasedIsReadmittedInsteadOfDecodedAgain()
    {
        int calls = 0;
        using var cache = new ThumbnailCache((key, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(1));
        }, entryLimit: 2);
        var first = new ThumbnailKey(Path.GetFullPath("big-01.png"), DateTime.UnixEpoch, 1, 256);
        var second = first with { FullPath = Path.GetFullPath("big-02.png") };
        var third = first with { FullPath = Path.GetFullPath("big-03.png") };
        var ct = TestContext.Current.CancellationToken;

        // 浏览窗一直借着自己选中的那一张；全屏翻页把另外两张塞进两格缓存，第一张被挤出去但仍在借用。
        using var browserLease = await cache.GetAsync(first, 0, ct);
        using (await cache.GetAsync(second, 0, ct))
        {
        }

        using (await cache.GetAsync(third, 0, ct))
        {
        }

        Assert.Equal(3, calls);

        // 翻页绕回第一张：收编浏览窗借着的同一份位图。
        using var wrapped = await cache.GetAsync(first, 0, ct);
        Assert.Equal(3, calls);
        Assert.False(wrapped.IsNewlyDecoded);
        Assert.Same(browserLease.Bitmap, wrapped.Bitmap);
    }

    /// <summary>收编只对仍在内存里的条目生效：按路径失效、整体清空或最后一个借用方释放后，再次请求照常重新解码。</summary>
    [AvaloniaFact]
    public async Task ReadmissionEndsWhenPathIsInvalidatedCacheIsClearedOrLastLeaseIsReleased()
    {
        int calls = 0;
        using var cache = new ThumbnailCache((key, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(1));
        }, entryLimit: 1);
        var first = new ThumbnailKey(Path.GetFullPath("a.png"), DateTime.UnixEpoch, 1, 256);
        var second = first with { FullPath = Path.GetFullPath("b.png") };
        var third = first with { FullPath = Path.GetFullPath("c.png") };
        var ct = TestContext.Current.CancellationToken;

        using var lease = await cache.GetAsync(first, 0, ct);
        using (await cache.GetAsync(second, 0, ct))
        {
        }

        // 按路径失效：被逐出仍在借用的旧版本不再收编。
        cache.Invalidate(first.FullPath);
        using var afterInvalidate = await cache.GetAsync(first, 0, ct);
        Assert.Equal(3, calls);
        Assert.True(afterInvalidate.IsNewlyDecoded);
        Assert.NotSame(lease.Bitmap, afterInvalidate.Bitmap);

        // 整体清空：同样忘掉被逐出的条目。
        using (await cache.GetAsync(third, 0, ct))
        {
        }

        cache.Clear();
        using var afterClear = await cache.GetAsync(first, 0, ct);
        Assert.Equal(5, calls);
        Assert.True(afterClear.IsNewlyDecoded);

        // 借用方全部释放后再被挤出：条目已销毁，不再收编。
        lease.Dispose();
        afterInvalidate.Dispose();
        afterClear.Dispose();
        using (await cache.GetAsync(second, 0, ct))
        {
        }

        using var last = await cache.GetAsync(first, 0, ct);
        Assert.Equal(7, calls);
        Assert.True(last.IsNewlyDecoded);
    }

    [AvaloniaFact]
    public async Task PreviewDualConstraintEvictsInactiveSlotWhenTwoLargeImagesExceedBudget()
    {
        Assert.Equal(512L * 1024 * 1024, BrowserWindow.PreviewByteBudget);
        const long largeBytes = 12000L * 8000 * 4;
        const long smallBytes = 100L << 20;
        int calls = 0;
        var sizes = new Dictionary<string, long>(ImageSessionService.PathComparer);
        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(sizes[key.FullPath]));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        var ct = TestContext.Current.CancellationToken;
        var a = new ThumbnailKey(Path.GetFullPath("large-a.png"), DateTime.UnixEpoch, 1, 0);
        var b = a with { FullPath = Path.GetFullPath("large-b.png") };
        var c = a with { FullPath = Path.GetFullPath("small-c.png") };
        sizes[a.FullPath] = largeBytes;
        sizes[b.FullPath] = largeBytes;
        sizes[c.FullPath] = smallBytes;

        Bitmap bitmapA;
        using (var leaseA = await cache.GetAsync(a, 0, ct))
        {
            bitmapA = leaseA.Bitmap;
            Assert.Equal(largeBytes, cache.CachedBytes);
            Assert.Equal(1, cache.EntryCount);
            Assert.Equal(1, cache.ActiveLeaseCount);
        }

        Assert.Equal(0, cache.ActiveLeaseCount);
        Assert.Equal(1, cache.EntryCount);

        using (var leaseB = await cache.GetAsync(b, 0, ct))
        {
            Assert.Equal(largeBytes, cache.CachedBytes);
            Assert.Equal(1, cache.EntryCount);
            Assert.Equal(1, cache.ActiveLeaseCount);
            Assert.ThrowsAny<Exception>(() =>
            {
                using var _ = ((WriteableBitmap)bitmapA).Lock();
            });
            using var _ = ((WriteableBitmap)leaseB.Bitmap).Lock();
        }

        using (var leaseC = await cache.GetAsync(c, 0, ct))
        {
            Assert.Equal(largeBytes + smallBytes, cache.CachedBytes);
            Assert.Equal(2, cache.EntryCount);
            Assert.Equal(1, cache.ActiveLeaseCount);
        }

        // a 已被彻底驱逐，再次请求必须重新解码。
        using var reloadedA = await cache.GetAsync(a, 0, ct);
        Assert.Equal(4, calls);
        Assert.True(reloadedA.IsNewlyDecoded);
        Assert.Equal(largeBytes + smallBytes, cache.CachedBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(1, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task ByteBudgetPrefersEvictingInactiveEntryOverOlderActiveLease()
    {
        const long bytesA = 300L << 20;
        const long bytesB = 150L << 20;
        const long bytesC = 150L << 20;
        int calls = 0;
        var sizes = new Dictionary<string, long>(ImageSessionService.PathComparer);
        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(sizes[key.FullPath]));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        var ct = TestContext.Current.CancellationToken;
        var a = new ThumbnailKey(Path.GetFullPath("active-a.png"), DateTime.UnixEpoch, 1, 0);
        var b = a with { FullPath = Path.GetFullPath("inactive-b.png") };
        var c = a with { FullPath = Path.GetFullPath("active-c.png") };
        sizes[a.FullPath] = bytesA;
        sizes[b.FullPath] = bytesB;
        sizes[c.FullPath] = bytesC;

        using var leaseA = await cache.GetAsync(a, 0, ct);
        Bitmap bitmapB;
        using (var leaseB = await cache.GetAsync(b, 0, ct))
        {
            bitmapB = leaseB.Bitmap;
        }

        Assert.Equal(bytesA + bytesB, cache.CachedBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(1, cache.ActiveLeaseCount);

        using var leaseC = await cache.GetAsync(c, 0, ct);
        Assert.Equal(bytesA + bytesC, cache.CachedBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(2, cache.ActiveLeaseCount);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var _ = ((WriteableBitmap)bitmapB).Lock();
        });
        using (var _ = ((WriteableBitmap)leaseA.Bitmap).Lock())
        {
        }

        using var hitA = await cache.GetAsync(a, 0, ct);
        Assert.Equal(3, calls);
        Assert.False(hitA.IsNewlyDecoded);
        Assert.Same(leaseA.Bitmap, hitA.Bitmap);
        Assert.Equal(3, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task EntryLimitUsesPureLruWhenWithinByteBudget()
    {
        int calls = 0;
        using var cache = new ThumbnailCache((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(1));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        var a = new ThumbnailKey(Path.GetFullPath("lru-a.png"), DateTime.UnixEpoch, 1, 256);
        var b = a with { FullPath = Path.GetFullPath("lru-b.png") };
        var c = a with { FullPath = Path.GetFullPath("lru-c.png") };
        var ct = TestContext.Current.CancellationToken;

        var leaseA = await cache.GetAsync(a, 0, ct);
        Bitmap bitmapB;
        using (var leaseB = await cache.GetAsync(b, 0, ct))
        {
            bitmapB = leaseB.Bitmap;
        }

        using (await cache.GetAsync(c, 0, ct))
        {
        }

        Assert.Equal(3, calls);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(2, cache.CachedBytes);

        // 先释放最旧条目 a 的原租约：若纯 LRU 已逐出 a 而保留 b，则 b 应直接命中，a 应重新解码。
        leaseA.Dispose();
        Assert.Equal(0, cache.ActiveLeaseCount);

        using (var hitB = await cache.GetAsync(b, 0, ct))
        {
            Assert.Equal(3, calls);
            Assert.False(hitB.IsNewlyDecoded);
            Assert.Same(bitmapB, hitB.Bitmap);
        }

        using (var reloadedA = await cache.GetAsync(a, 0, ct))
        {
            Assert.Equal(4, calls);
            Assert.True(reloadedA.IsNewlyDecoded);
        }
    }

    [AvaloniaFact]
    public async Task ByteBudgetWithActiveLargeLeasesKeepsBothValidAndReadmitsWithoutRedecode()
    {
        const long bytesA = 360L << 20;
        const long bytesB = 370L << 20;
        int calls = 0;
        var sizes = new Dictionary<string, long>(ImageSessionService.PathComparer);
        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(sizes[key.FullPath]));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        var ct = TestContext.Current.CancellationToken;
        var a = new ThumbnailKey(Path.GetFullPath("active-large-a.png"), DateTime.UnixEpoch, 1, 0);
        var b = a with { FullPath = Path.GetFullPath("active-large-b.png") };
        sizes[a.FullPath] = bytesA;
        sizes[b.FullPath] = bytesB;

        using var leaseA = await cache.GetAsync(a, 0, ct);
        using var leaseB = await cache.GetAsync(b, 0, ct);

        // 用不同字节数确认确实是 b 留在缓存槽位中，而非错误地保留 a 并逐出 b。
        Assert.Equal(bytesB, cache.CachedBytes);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(2, cache.ActiveLeaseCount);
        using (var _ = ((WriteableBitmap)leaseA.Bitmap).Lock())
        {
        }
        using (var _ = ((WriteableBitmap)leaseB.Bitmap).Lock())
        {
        }

        // a 已从缓存槽位逐出但仍被借用，再次请求应通过弱引用收编同一份位图，并将 b 挤出缓存槽位。
        using var readmittedA = await cache.GetAsync(a, 0, ct);
        Assert.Equal(2, calls);
        Assert.False(readmittedA.IsNewlyDecoded);
        Assert.Same(leaseA.Bitmap, readmittedA.Bitmap);
        Assert.Equal(bytesA, cache.CachedBytes);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(3, cache.ActiveLeaseCount);
        using (var _ = ((WriteableBitmap)leaseB.Bitmap).Lock())
        {
        }

        // 释放 b 后再次请求 b 必须重新解码，证明 b 在收编 a 时确实被逐出。
        leaseB.Dispose();
        Assert.Equal(2, cache.ActiveLeaseCount);
        using var reloadedB = await cache.GetAsync(b, 0, ct);
        Assert.Equal(3, calls);
        Assert.True(reloadedB.IsNewlyDecoded);
        Assert.Equal(bytesB, cache.CachedBytes);
        Assert.Equal(1, cache.EntryCount);

        reloadedB.Dispose();
        readmittedA.Dispose();
        leaseA.Dispose();
        Assert.Equal(0, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task OversizedEntrySucceedsAsSoleActiveEntryAndEvictsOtherSlots()
    {
        const long normalBytes = 100L << 20;
        const long hugeBytes = 600L << 20;
        int calls = 0;
        var sizes = new Dictionary<string, long>(ImageSessionService.PathComparer);
        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeBitmap(sizes[key.FullPath]));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        var ct = TestContext.Current.CancellationToken;
        var a = new ThumbnailKey(Path.GetFullPath("normal-a.png"), DateTime.UnixEpoch, 1, 0);
        var b = a with { FullPath = Path.GetFullPath("normal-b.png") };
        var huge = a with { FullPath = Path.GetFullPath("huge.png") };
        sizes[a.FullPath] = normalBytes;
        sizes[b.FullPath] = normalBytes;
        sizes[huge.FullPath] = hugeBytes;

        Bitmap bitmapA;
        using (var leaseA = await cache.GetAsync(a, 0, ct))
        {
            bitmapA = leaseA.Bitmap;
        }
        using var leaseB = await cache.GetAsync(b, 0, ct);
        Assert.Equal(2 * normalBytes, cache.CachedBytes);
        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(1, cache.ActiveLeaseCount);

        Bitmap hugeBitmap;
        using (var hugeLease = await cache.GetAsync(huge, 0, ct))
        {
            hugeBitmap = hugeLease.Bitmap;
            Assert.True(hugeLease.IsNewlyDecoded);
            Assert.Equal(0, cache.CachedBytes);
            Assert.Equal(0, cache.EntryCount);
            Assert.Equal(2, cache.ActiveLeaseCount);
            Assert.ThrowsAny<Exception>(() =>
            {
                using var _ = ((WriteableBitmap)bitmapA).Lock();
            });
            using (var _ = ((WriteableBitmap)leaseB.Bitmap).Lock())
            {
            }
            using (var _ = ((WriteableBitmap)hugeLease.Bitmap).Lock())
            {
            }

            // 同一超大租约仍在外部借用时再次请求应直接收编，不重复解码第二份。
            using var hugeReadmitted = await cache.GetAsync(huge, 0, ct);
            Assert.Equal(3, calls);
            Assert.False(hugeReadmitted.IsNewlyDecoded);
            Assert.Same(hugeLease.Bitmap, hugeReadmitted.Bitmap);
            Assert.Equal(0, cache.CachedBytes);
            Assert.Equal(0, cache.EntryCount);
            Assert.Equal(3, cache.ActiveLeaseCount);
        }

        Assert.Equal(1, cache.ActiveLeaseCount);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var _ = ((WriteableBitmap)hugeBitmap).Lock();
        });

        // 回到普通条目 b，再重新加载超大图时应再次清空其他槽位。
        using (var readmittedB = await cache.GetAsync(b, 0, ct))
        {
            Assert.Equal(3, calls);
            Assert.False(readmittedB.IsNewlyDecoded);
            Assert.Same(leaseB.Bitmap, readmittedB.Bitmap);
            Assert.Equal(normalBytes, cache.CachedBytes);
            Assert.Equal(1, cache.EntryCount);
        }

        using var hugeAgain = await cache.GetAsync(huge, 0, ct);
        Assert.Equal(4, calls);
        Assert.True(hugeAgain.IsNewlyDecoded);
        Assert.Equal(0, cache.CachedBytes);
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(2, cache.ActiveLeaseCount);
        using (var _ = ((WriteableBitmap)leaseB.Bitmap).Lock())
        {
        }
    }

    [AvaloniaFact]
    public async Task ReadmittingOversizedEntryWhenEvictionDisposeThrowsDoesNotLeakLease()
    {
        const long normalBytes = 100L << 20;
        const long hugeBytes = 600L << 20;
        var ct = TestContext.Current.CancellationToken;
        var huge = new ThumbnailKey(Path.GetFullPath("huge-fault.png"), DateTime.UnixEpoch, 1, 0);
        var firstNormal = huge with { FullPath = Path.GetFullPath("normal-fault-1.png") };
        var secondNormal = huge with { FullPath = Path.GetFullPath("normal-fault-2.png") };
        var hugeBitmap = new CountingBitmap();
        ThumbnailCache? cacheRef = null;
        int? entriesDuringFirstDispose = null;
        long? bytesDuringFirstDispose = null;
        var throwingNormalBitmap = new CountingBitmap(throwOnDispose: true, onDispose: () =>
        {
            // 跨线程读取缓存统计：若 Dispose 仍在 _sync 锁内调用，此处会超时死锁。
            var snapshot = Task.Run(() => (cacheRef!.EntryCount, cacheRef.CachedBytes));
            Assert.True(snapshot.Wait(TimeSpan.FromSeconds(5)));
            (entriesDuringFirstDispose, bytesDuringFirstDispose) = snapshot.Result;
        });
        var secondNormalBitmap = new CountingBitmap();
        var bitmaps = new Dictionary<string, (Bitmap Bitmap, long Bytes)>(ImageSessionService.PathComparer)
        {
            [huge.FullPath] = (hugeBitmap, hugeBytes),
            [firstNormal.FullPath] = (throwingNormalBitmap, normalBytes),
            [secondNormal.FullPath] = (secondNormalBitmap, normalBytes),
        };
        int calls = 0;

        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            var (bitmap, bytes) = bitmaps[key.FullPath];
            return Task.FromResult(new DecodedBitmap(bitmap, bytes, 2, 2, 0));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        cacheRef = cache;

        var hugeLease = await cache.GetAsync(huge, 0, ct);
        using (await cache.GetAsync(firstNormal, 0, ct))
        {
        }
        using (await cache.GetAsync(secondNormal, 0, ct))
        {
        }

        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(2 * normalBytes, cache.CachedBytes);
        Assert.Equal(1, cache.ActiveLeaseCount);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(huge, 0, ct).AsTask());

        // 首次 Dispose 执行时必须已退出 _sync 且两个普通条目均已摘除。
        Assert.Equal(0, entriesDuringFirstDispose);
        Assert.Equal(0L, bytesDuringFirstDispose);
        // 两个普通条目必须全部摘除并释放，即使第一个 Dispose 抛异常也不中断清理，且不泄漏租约。
        Assert.Equal(1, throwingNormalBitmap.DisposeCalls);
        Assert.Equal(1, secondNormalBitmap.DisposeCalls);
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.CachedBytes);
        Assert.Equal(1, cache.ActiveLeaseCount);
        Assert.Equal(0, hugeBitmap.DisposeCalls);
        Assert.Equal(3, calls);

        // 原租约仍有效时重试收编超大图，弱引用索引未丢失，应直接复用同一位图而不重新解码。
        using (var retriedHuge = await cache.GetAsync(huge, 0, ct))
        {
            Assert.Equal(3, calls);
            Assert.False(retriedHuge.IsNewlyDecoded);
            Assert.Same(hugeLease.Bitmap, retriedHuge.Bitmap);
            Assert.Equal(2, cache.ActiveLeaseCount);
            Assert.Equal(0, hugeBitmap.DisposeCalls);
        }

        hugeLease.Dispose();
        Assert.Equal(0, cache.ActiveLeaseCount);
        Assert.Equal(1, hugeBitmap.DisposeCalls);
    }

    [AvaloniaFact]
    public async Task BudgetTrimWhenFirstEvictionDisposeThrowsStillEvictsAndReleasesRemainingEntries()
    {
        const long bytesA = 250L << 20;
        const long bytesB = 250L << 20;
        const long bytesC = 300L << 20;
        var ct = TestContext.Current.CancellationToken;
        var a = new ThumbnailKey(Path.GetFullPath("trim-fault-a.png"), DateTime.UnixEpoch, 1, 0);
        var b = a with { FullPath = Path.GetFullPath("trim-fault-b.png") };
        var c = a with { FullPath = Path.GetFullPath("trim-fault-c.png") };
        ThumbnailCache? cacheRef = null;
        int? entriesDuringFirstDispose = null;
        long? bytesDuringFirstDispose = null;
        var bitmapA = new CountingBitmap(throwOnDispose: true, onDispose: () =>
        {
            // 跨线程读取缓存统计：若 Dispose 仍在 _sync 锁内调用，此处会超时死锁。
            var snapshot = Task.Run(() => (cacheRef!.EntryCount, cacheRef.CachedBytes));
            Assert.True(snapshot.Wait(TimeSpan.FromSeconds(5)));
            (entriesDuringFirstDispose, bytesDuringFirstDispose) = snapshot.Result;
        });
        var bitmapB = new CountingBitmap();
        var bitmapC = new CountingBitmap();
        var bitmaps = new Dictionary<string, (Bitmap Bitmap, long Bytes)>(ImageSessionService.PathComparer)
        {
            [a.FullPath] = (bitmapA, bytesA),
            [b.FullPath] = (bitmapB, bytesB),
            [c.FullPath] = (bitmapC, bytesC),
        };

        using var cache = new ThumbnailCache((key, _) =>
        {
            var (bitmap, bytes) = bitmaps[key.FullPath];
            return Task.FromResult(new DecodedBitmap(bitmap, bytes, 2, 2, 0));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        cacheRef = cache;

        using (await cache.GetAsync(a, 0, ct))
        {
        }
        using (await cache.GetAsync(b, 0, ct))
        {
        }

        Assert.Equal(2, cache.EntryCount);
        Assert.Equal(bytesA + bytesB, cache.CachedBytes);

        // 加入 300 MiB 触发驱逐 250a + 250b：即使 250a 释放抛错，仍须彻底摘除并释放 250b，使缓存收敛至 300 MiB。
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(c, 0, ct).AsTask());

        Assert.Equal(1, entriesDuringFirstDispose);
        Assert.Equal(bytesC, bytesDuringFirstDispose);
        Assert.Equal(1, bitmapA.DisposeCalls);
        Assert.Equal(1, bitmapB.DisposeCalls);
        Assert.Equal(0, bitmapC.DisposeCalls);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(bytesC, cache.CachedBytes);
        Assert.Equal(0, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task FirstDecodeOversizedEvictionFailureReleasesNewBitmapOutsideLock()
    {
        const long normalBytes = 100L << 20;
        const long hugeBytes = 600L << 20;
        var ct = TestContext.Current.CancellationToken;
        var normal = new ThumbnailKey(Path.GetFullPath("normal-first-fault.png"), DateTime.UnixEpoch, 1, 0);
        var huge = normal with { FullPath = Path.GetFullPath("huge-first-fault.png") };
        ThumbnailCache? cacheRef = null;
        int? entriesDuringNewBitmapDispose = null;
        long? bytesDuringNewBitmapDispose = null;
        var normalBitmap = new CountingBitmap(throwOnDispose: true);
        var hugeBitmap = new CountingBitmap(onDispose: () =>
        {
            // 订阅收尾释放未交付的新超大图时必须已在 _sync 锁外，避免 Dispose 回调死锁。
            var snapshot = Task.Run(() => (cacheRef!.EntryCount, cacheRef.CachedBytes));
            Assert.True(snapshot.Wait(TimeSpan.FromSeconds(5)));
            (entriesDuringNewBitmapDispose, bytesDuringNewBitmapDispose) = snapshot.Result;
        });
        var bitmaps = new Dictionary<string, (Bitmap Bitmap, long Bytes)>(ImageSessionService.PathComparer)
        {
            [normal.FullPath] = (normalBitmap, normalBytes),
            [huge.FullPath] = (hugeBitmap, hugeBytes),
        };

        using var cache = new ThumbnailCache((key, _) =>
        {
            var (bitmap, bytes) = bitmaps[key.FullPath];
            return Task.FromResult(new DecodedBitmap(bitmap, bytes, 2, 2, 0));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 2);
        cacheRef = cache;

        using (await cache.GetAsync(normal, 0, ct))
        {
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync(huge, 0, ct).AsTask());

        Assert.Equal(0, entriesDuringNewBitmapDispose);
        Assert.Equal(0L, bytesDuringNewBitmapDispose);
        Assert.Equal(1, normalBitmap.DisposeCalls);
        Assert.Equal(1, hugeBitmap.DisposeCalls);
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.CachedBytes);
        Assert.Equal(0, cache.ActiveLeaseCount);
    }

    [AvaloniaFact]
    public async Task OversizedEntryRemainsReadmittableWhenEvictedTableIsFull()
    {
        const long normalBytes = 1L;
        const long hugeBytes = 600L << 20;
        var ct = TestContext.Current.CancellationToken;
        int calls = 0;
        var held = new List<BitmapLease>();

        using var cache = new ThumbnailCache((key, _) =>
        {
            Interlocked.Increment(ref calls);
            bool isHuge = key.FullPath.EndsWith("huge-full.png", StringComparison.Ordinal);
            return Task.FromResult(MakeBitmap(isHuge ? hugeBytes : normalBytes));
        }, BrowserWindow.PreviewByteBudget, entryLimit: 1);

        try
        {
            // 先让 16 个仍被借用的条目占满弱引用保留表。
            for (int i = 0; i < ThumbnailCache.EvictedRetainLimit; i++)
            {
                var key = new ThumbnailKey(Path.GetFullPath($"retained-{i}.png"), DateTime.UnixEpoch, 1, 0);
                held.Add(await cache.GetAsync(key, 0, ct));
            }

            // 触发第 16 个条目被驱逐进入弱引用表（此时表内恰好 16 项存活条目）；立即归还 filler 租约，确保由超大图自身触发满表分支。
            var filler = new ThumbnailKey(Path.GetFullPath("filler.png"), DateTime.UnixEpoch, 1, 0);
            using (await cache.GetAsync(filler, 0, ct))
            {
            }

            var huge = new ThumbnailKey(Path.GetFullPath("huge-full.png"), DateTime.UnixEpoch, 1, 0);
            int callsBeforeHuge = calls;
            using var hugeLease = await cache.GetAsync(huge, 0, ct);
            Assert.Equal(callsBeforeHuge + 1, calls);
            Assert.Equal(0, cache.EntryCount);
            Assert.Equal(0, cache.CachedBytes);

            // 弱引用表满时清空旧记录但仍保留当前刚登记的超大图，同键再次请求不得重复解码。
            using var hugeReadmitted = await cache.GetAsync(huge, 0, ct);
            Assert.Equal(callsBeforeHuge + 1, calls);
            Assert.False(hugeReadmitted.IsNewlyDecoded);
            Assert.Same(hugeLease.Bitmap, hugeReadmitted.Bitmap);
        }
        finally
        {
            foreach (var lease in held)
                lease.Dispose();
        }
    }

    private sealed class CountingBitmap : Bitmap
    {
        private readonly bool _throwOnDispose;
        private readonly Action? _onDispose;
        private readonly IntPtr _pixels;
        private bool _freed;

        public CountingBitmap(bool throwOnDispose = false, Action? onDispose = null)
            : this(AllocateZeroedPixels(), throwOnDispose, onDispose)
        {
        }

        private CountingBitmap(IntPtr pixels, bool throwOnDispose, Action? onDispose)
            : base(PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul, pixels, new PixelSize(2, 2), new Vector(96, 96), 8)
        {
            _pixels = pixels;
            _throwOnDispose = throwOnDispose;
            _onDispose = onDispose;
        }

        private static IntPtr AllocateZeroedPixels()
        {
            IntPtr pixels = Marshal.AllocHGlobal(16);
            Marshal.Copy(new byte[16], 0, pixels, 16);
            return pixels;
        }

        public int DisposeCalls { get; private set; }

        public override void Dispose()
        {
            DisposeCalls++;
            base.Dispose();
            if (!_freed)
            {
                _freed = true;
                Marshal.FreeHGlobal(_pixels);
            }

            _onDispose?.Invoke();
            if (_throwOnDispose)
            {
                throw new InvalidOperationException("模拟位图释放失败。");
            }
        }
    }

    [Fact]
    public void LargeThumbnailPrefilterKeepsTransparentEdgesAndSolidColors()
    {
        const int width = 4096;
        const int height = 4000;
        var rows = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width / 2; x++)
            {
                int offset = (y * width + x) * 4;
                rows[offset] = 255;
                rows[offset + 3] = 128;
            }
        }
        var source = new PixelBuffer(width, height, PixelLayout.Rgba32Straight, rows);
        var result = PixelBridge.ResizeThumbnail(source, 256, TestContext.Current.CancellationToken);
        Assert.Equal((256, 250), (result.Width, result.Height));
        var middle = result.GetRow(result.Height / 2);
        Assert.Equal(new byte[] { 255, 0, 0, 128 }, middle.Slice(40 * 4, 4).ToArray());
        var boundary = middle.Slice(127 * 4, 4);
        Assert.Equal(255, boundary[0]);
        Assert.Equal(0, boundary[1]);
        Assert.Equal(new byte[4], middle.Slice(200 * 4, 4).ToArray());
    }

    private sealed class BlockingThumbnailImporter : IImageImportDispatcher
    {
        internal TaskCompletionSource ThumbnailStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? BeforeReturn { get; init; }
        internal string? BlockOnly { get; init; }
        internal TaskCompletionSource ReleaseThumbnail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int ThumbnailCalls { get; private set; }

        public async Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct)
        {
            if (request.Purpose == ImportPurpose.Thumbnail && (BlockOnly is null || request.Path == BlockOnly))
            {
                ThumbnailCalls++;
                ThumbnailStarted.TrySetResult();
                await ReleaseThumbnail.Task.WaitAsync(ct);
            }
            BeforeReturn?.Invoke();
            return new DisplayImage(new ImageInfo(1, 1, 0, 0), new PixelBuffer(1, 1, PixelLayout.Rgb24, new byte[3]));
        }
    }

    private static DecodedBitmap MakeBitmap(long chargedBytes) => new(
        new WriteableBitmap(new PixelSize(2, 2), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul),
        chargedBytes, 2, 2, 0);

    private sealed class TiffPreviewDouble : IFtifCodec
    {
        public List<string> Calls { get; } = [];
        public bool IsFtif { get; set; } = true;
        public bool HasThumbnail { get; set; } = true;
        public bool CompositeBroken { get; set; }

        public TiffKind Probe(Stream input)
        {
            Assert.Equal(0, input.Position);
            input.ReadByte();
            Record("probe");
            return IsFtif ? TiffKind.Lv6 : TiffKind.Standard;
        }

        public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct)
        {
            Assert.Equal(0, input.Position);
            input.ReadByte();
            Record("thumbnail");
            return HasThumbnail ? Solid(256, 128) : null;
        }

        public PixelBuffer ReadComposite(Stream input, CancellationToken ct)
        {
            Assert.Equal(0, input.Position);
            Record("composite");
            if (CompositeBroken)
                throw new FtifException(FtifError.InvalidDirectory, "成图损坏。");
            return Solid(512, 256);
        }

        public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct)
        {
            Assert.Equal(0, input.Position);
            Record("first-page");
            dpi = new Dpi(96, 96);
            return Solid(32, 24);
        }

        private static PixelBuffer Solid(int width, int height) =>
            new(width, height, PixelLayout.Rgb24, new byte[width * height * 3]);

        public FtifReadResult Read(Stream input, CancellationToken ct) => throw new NotSupportedException();
        public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) => throw new NotSupportedException();
        public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) => throw new NotSupportedException();
        public Manifest Verify(Stream input, CancellationToken ct) => throw new NotSupportedException();
        public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) => throw new NotSupportedException();

        private void Record(string action)
        {
            lock (Calls)
            {
                Calls.Add(action);
            }
        }
    }
}
