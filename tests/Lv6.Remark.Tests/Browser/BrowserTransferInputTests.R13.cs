using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// 待验期间建行入口不恢复旧行（R／M 组），普通刷新在更新的显式导航在途时让位（F／S／L／A 组）。
/// 夹具与向量沿用同类的 <c>R12Fixture</c>；所有阻塞等待经 <c>R12Fixture.WaitAsyncGate</c>（上限 10 秒），
/// 门在 finally 与 Dispose 中保证放行。
/// </summary>
public sealed partial class BrowserTransferInputTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R13ThumbnailSizeDuringPendingRevalidationDoesNotRestoreWithdrawnRows(bool editorReturn)
    {
        using var fixture = new R12Fixture();
        await fixture.InitializeAsync();
        var entered = fixture.CreateGate();
        var release = fixture.CreateGate();
        fixture.Session.AfterEnumerationForTest = async (_, _) =>
        {
            entered.TrySetResult();
            await R12Fixture.WaitAsyncGate(release);
        };
        Task paste = await fixture.TriggerDirectoryChangedAsync(editorReturn ? R12Entry.EditorReturn : R12Entry.Visible,
            recreateForFirstA: false);
        if (editorReturn)
        {
            fixture.Window.Show();
            fixture.Window.ResumeBrowsing();
        }

        try
        {
            await R12Fixture.WaitAsyncGate(entered, TestContext.Current.CancellationToken);
            fixture.AssertVector(R12Vector.W, fixture.InitialGen, checkTree: false);
            fixture.Window.FindControl<Button>("ThumbnailSize")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(fixture.Rows.Items.Count == 0,
                $"The thumbnail-size button restored {fixture.Rows.Items.Count} row(s) from the withdrawn snapshot. " +
                $"CanTransfer={fixture.Window.CanTransfer}, generation={fixture.Session.Folder.Generation - fixture.InitialGen}, " +
                $"file={fixture.Session.Folder.Files.Single().Path}.");
        }
        finally
        {
            release.TrySetResult();
            await paste.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
            await fixture.WaitSettledAsync();
        }
    }

    [AvaloniaFact]
    public async Task R13RefreshDuringInFlightNavigationDoesNotTakeNavigationSlot()
    {
        using var fixture = new R12Fixture();
        await fixture.InitializeAsync();
        var holdA = fixture.CreateGate();
        var aReady = fixture.CreateGate();
        var holdB = fixture.CreateGate();
        var bReady = fixture.CreateGate();
        fixture.Session.AfterEnumerationForTest = async (path, _) =>
        {
            if (path == fixture.OtherDir)
            {
                bReady.TrySetResult();
                await R12Fixture.WaitAsyncGate(holdB);
            }
            else if (aReady.TrySetResult())
                await R12Fixture.WaitAsyncGate(holdA);
        };
        Task paste = await fixture.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false);
        Task<bool>? navigate = null;
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await R12Fixture.WaitAsyncGate(aReady, ct);
            navigate = fixture.Window.OpenFolderAsync(fixture.OtherDir, ct);
            await R12Fixture.WaitAsyncGate(bReady, ct);
            Assert.True(NavigationTests.RaiseKey(fixture.Rows, Key.F5, KeyModifiers.None));
            holdB.TrySetResult();
            bool committed = await navigate.WaitAsync(TimeSpan.FromSeconds(8), ct);
            await fixture.WaitSettledAsync();
            Assert.True(committed && fixture.Session.Folder.Directory == fixture.OtherDir,
                $"Explicit navigation committed={committed}, final directory='{fixture.Session.Folder.Directory}', " +
                $"reads=[{string.Join(", ", fixture.StartedReads.Select(r => r.Directory))}].");
        }
        finally
        {
            holdA.TrySetResult();
            holdB.TrySetResult();
            await paste.WaitAsync(TimeSpan.FromSeconds(8), ct);
            if (navigate is not null) await navigate.WaitAsync(TimeSpan.FromSeconds(8), ct);
        }
    }

    // ───────────────────────────── 工具 ─────────────────────────────

    private const double R13WideWidth = 1280;
    // 窄布局宽度要跨列（73 号提案后预览不再占横向预算）：宽屏 1280 每行 5 张，收到 890 后每行 4 张。
    private const double R13NarrowWidth = 890;
    private const double R13WindowHeight = 700;

    private static CancellationToken R13Ct => TestContext.Current.CancellationToken;

    private static TaskCompletionSource R13Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>带 10 秒上限的等待；超时抛出的消息带上 <paramref name="what"/>，便于分辨卡在哪一步。</summary>
    private static async Task<T> R13Within<T>(Task<T> task, string what)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(10), R13Ct);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"R13 等待超时：{what}。", e);
        }
    }

    private static async Task R13Within(Task task, string what)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10), R13Ct);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"R13 等待超时：{what}。", e);
        }
    }

    /// <summary>轮询等待条件成立；期间照常派发界面作业，不让产品侧的续体饿死。超时的消息带上 <paramref name="what"/>。</summary>
    private static async Task R13WaitUntil(Func<bool> predicate, string what, double seconds = 10)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(R13Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            while (!predicate())
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException e) when (!R13Ct.IsCancellationRequested)
        {
            throw new TimeoutException($"R13 等待超时（{seconds:0.#} 秒）：{what}。", e);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void R13Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void R13RaiseClick(Control control) =>
        control.RaiseEvent(new RoutedEventArgs(control is Button ? Button.ClickEvent : MenuItem.ClickEvent));

    private static void R13Click(Window window, string name) => R13RaiseClick(window.FindControl<Button>(name)!);

    /// <summary>窗口名称域里按名称登记的菜单或菜单项。</summary>
    private static T R13MenuItem<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    /// <summary>缩略图列表右键菜单（<c>ThumbnailGridMenu</c>）里满足条件的菜单项。</summary>
    private static MenuItem R13GridItem(Window window, Func<MenuItem, bool> predicate) =>
        R13MenuItem<ContextMenu>(window, "ThumbnailGridMenu").Items.OfType<MenuItem>().First(predicate);

    private static bool R13SameDir(string? a, string? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && ImageSessionService.PathComparer.Equals(a, b));

    /// <summary>把分隔条从当前位置向右拖 <paramref name="deltaX"/>（松开后生效）。</summary>
    private static void R13DragSplitter(Window window, string name, double deltaY)
    {
        // 预览分隔条在左栏目录树与预览之间，是横向的：沿 Y 轴拖，向上拖（负值）增高。
        R13Layout(window);
        var splitter = window.FindControl<GridSplitter>(name)!;
        var start = splitter.TranslatePoint(new Point(20, 2), window)!.Value;
        var end = start.WithY(start.Y + deltaY);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.UpdateLayout();
        window.MouseUp(end, MouseButton.Left);
        R13Layout(window);
    }

    private static string R13WriteImage(string directory, string name, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    // ───────────────────────── 扣住的读取 ─────────────────────────

    /// <summary>
    /// 扣住指定目录接下来的 <paramref name="count"/> 条读取：读取在枚举完成后停进钩子，直到放行。
    /// 第 n 条被扣住的读取进入钩子时 <see cref="Enter"/>（n）完成。
    /// </summary>
    private sealed class R13ReadHold(string folder, int count)
    {
        private int _entered;
        private TaskCompletionSource[] Arrived { get; } = [.. Enumerable.Range(0, count).Select(_ => R13Gate())];
        public string Folder { get; } = folder;
        public TaskCompletionSource Release { get; } = R13Gate();

        /// <summary>等第 <paramref name="ordinal"/> 条（从 1 数）被扣住的读取进入钩子，上限 10 秒。</summary>
        public async Task Enter(int ordinal = 1)
        {
            try
            {
                await Arrived[ordinal - 1].Task.WaitAsync(TimeSpan.FromSeconds(10), R13Ct);
            }
            catch (TimeoutException e)
            {
                throw new TimeoutException($"R13 等待超时：第 {ordinal} 条读取没有进入钩子（{Folder}）。", e);
            }
        }

        public bool TryEnter(string path)
        {
            lock (Arrived)
            {
                if (_entered >= count || !R13SameDir(Folder, path))
                    return false;
                Arrived[_entered].TrySetResult();
                _entered++;
                return true;
            }
        }
    }

    private static void R13InstallHold(R12Fixture f, params R13ReadHold[] holds) =>
        f.Session.AfterEnumerationForTest = async (path, _) =>
        {
            R13ReadHold? hold = holds.FirstOrDefault(h => h.TryEnter(path));
            if (hold is not null)
            {
                await R12Fixture.WaitAsyncGate(hold.Release, R13Ct);
            }
        };

    /// <summary>发起一条换目录读取并等它停进钩子（停住时枚举已完成，尚未提交）。</summary>
    private static async Task<(Task<bool> Navigation, R13ReadHold Hold)> R13StartHeldNavigationAsync(R12Fixture f, string target)
    {
        var hold = new R13ReadHold(target, 1);
        R13InstallHold(f, hold);
        Task<bool> navigation = f.Window.OpenFolderAsync(target, R13Ct);
        await hold.Enter();
        return (navigation, hold);
    }

    private static async Task<bool> R13ReleaseNavigationAsync(R12Fixture f, Task<bool> navigation, R13ReadHold hold)
    {
        hold.Release.TrySetResult();
        bool committed = await R13Within(navigation, "换目录读取退出");
        await f.WaitSettledAsync();
        return committed;
    }

    /// <summary>
    /// 进入 W：粘贴的「打开目录」放行时目录已被删除，目录变化待办登记，维护重验被 <paramref name="hold"/> 扣住。
    /// 返回的粘贴任务在 W 期间尚未结束；由 <see cref="R13FinishPasteAsync"/> 放行并收尾。
    /// </summary>
    private static async Task<Task> R13EnterWithdrawnAsync(R12Fixture f, R12Entry entry, R13ReadHold hold)
    {
        Task paste = await f.TriggerDirectoryChangedAsync(entry, recreateForFirstA: false);
        if (entry == R12Entry.EditorReturn)
        {
            f.Window.Show();
            f.Window.ResumeBrowsing();
        }
        await hold.Enter();
        f.AssertVector(R12Vector.W, f.InitialGen, checkTree: false);
        return paste;
    }

    private static async Task R13FinishPasteAsync(R12Fixture f, Task paste, params R13ReadHold[] holds)
    {
        foreach (R13ReadHold hold in holds)
            hold.Release.TrySetResult();
        await R13Within(paste, "粘贴收尾");
        await f.WaitSettledAsync();
    }

    // ───────────────────────── R 组：建行入口 ─────────────────────────

    /// <summary>
    /// 建行入口清单（入口清点行 08–20，都经共同建行入口，行 07）。每条在健康状态下都必须真的改变建行参数
    /// （宽度类入口必须跨列），否则「待验期间参数未变」没有判别力。
    /// </summary>
    [AvaloniaTheory]
    [InlineData("displayOptions", false)]
    [InlineData("displayOptions", true)]
    [InlineData("thumbnailToolbar", false)]
    [InlineData("thumbnailToolbar", true)]
    [InlineData("thumbnailMenu", false)]
    [InlineData("thumbnailMenu", true)]
    [InlineData("viewToolbar", false)]
    [InlineData("viewToolbar", true)]
    [InlineData("viewMenu", false)]
    [InlineData("viewMenu", true)]
    [InlineData("columnWidth", false)]
    [InlineData("columnWidth", true)]
    [InlineData("scaling", false)]
    [InlineData("scaling", true)]
    [InlineData("layoutSwitch", false)]
    [InlineData("layoutSwitch", true)]
    [InlineData("directorySplitter", false)]
    [InlineData("directorySplitter", true)]
    [InlineData("narrowDirectoryToggle", false)]
    [InlineData("narrowDirectoryToggle", true)]
    [InlineData("previewSplitter", false)]
    [InlineData("previewSplitter", true)]
    [InlineData("previewToggle", false)]
    [InlineData("previewToggle", true)]
    [InlineData("narrowPreviewToggle", false)]
    [InlineData("narrowPreviewToggle", true)]
    [InlineData("settingsToggle", false)]
    [InlineData("settingsToggle", true)]
    public async Task R13_R_RowEntryDuringPendingRevalidationKeepsWithdrawnRowsHidden(string entry, bool editorReturn)
    {
        // 判别力自检：健康状态下同一入口必须改变建行参数（宽度类入口必须跨列）。
        // 独立夹具执行自检：R14 起 DisplayOptions 改排序会按 INV-1 对账并递增目录代次，不污染下面待验夹具的 InitialGen。
        using (var healthy = new R12Fixture())
        {
            await healthy.InitializeAsync();
            var healthyWindow = healthy.Window;
            BrowserDisplayOptions healthyOriginal = await R13ResetLayoutAsync(healthy, healthyWindow.DisplayOptions);
            Assert.True(healthyWindow.CanTransfer);
            (int Columns, int TileWidth, bool Details, bool GroupByFormat) healthyBefore = healthyWindow.BuiltRowLayoutForTest;
            var controlBefore = R13ControlLayout(healthyWindow);
            await R13Within(R13RowEntryAsync(healthy, entry), $"健康状态下执行建行入口 {entry}");
            await R13WaitUntil(() => R13EntryChanged(entry, healthyBefore, healthyWindow.BuiltRowLayoutForTest,
                    controlBefore, R13ControlLayout(healthyWindow)),
                $"健康状态下入口 {entry} 改变建行参数（原来是 {healthyBefore}）", seconds: 3);
            await R13ResetLayoutAsync(healthy, healthyOriginal);
            await healthy.WaitSettledAsync();
            Assert.Equal(healthyBefore, healthyWindow.BuiltRowLayoutForTest);
        }

        using var f = new R12Fixture();
        await f.InitializeAsync();
        var window = f.Window;
        await R13ResetLayoutAsync(f, window.DisplayOptions);
        Assert.True(window.CanTransfer);

        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        Task? paste = null;
        try
        {
            paste = await R13EnterWithdrawnAsync(f, editorReturn ? R12Entry.EditorReturn : R12Entry.Visible, hold);
            var withdrawnLayout = window.BuiltRowLayoutForTest;
            int headerCells = window.FindControl<Grid>("DetailsHeaderGrid")!.Children.Count;
            int reads = f.StartedReads.Count;
            long generation = f.Session.Folder.Generation;

            f.BeginTrackCanTransferDisabled();
            try
            {
                await R13Within(R13RowEntryAsync(f, entry), $"待验期间执行建行入口 {entry}");
            }
            finally
            {
                f.EndTrackCanTransferDisabled();
            }

            f.AssertVector(R12Vector.W, generation, checkTree: false);
            f.AssertWithdrawnThroughoutTrackedWindow();
            Assert.Equal(withdrawnLayout, window.BuiltRowLayoutForTest);
            Assert.Equal(headerCells, window.FindControl<Grid>("DetailsHeaderGrid")!.Children.Count);
            Assert.Equal(reads, f.StartedReads.Count);
        }
        finally
        {
            if (paste is not null)
            {
                await R13FinishPasteAsync(f, paste, hold);
            }
            else
            {
                hold.Release.TrySetResult();
                await f.WaitSettledAsync();
            }
        }
        f.AssertVector(R12Vector.E, f.InitialGen + 1);
    }

    /// <summary>在建行入口上做一次会改变建行参数的操作；宽度类入口等到控件层面的布局真的变了才返回。</summary>
    private static async Task R13RowEntryAsync(R12Fixture f, string entry)
    {
        var window = f.Window;
        var before = R13ControlLayout(window);
        switch (entry)
        {
            case "displayOptions":
                window.DisplayOptions = window.DisplayOptions with
                {
                    ThumbnailSize = 2,
                    View = BrowserViewMode.Details,
                    SortKey = BrowserSortKey.Size,
                    GroupByFormat = true,
                };
                break;
            case "thumbnailToolbar":
                R13Click(window, "ThumbnailSize");
                break;
            case "thumbnailMenu":
                R13RaiseClick(R13MenuItem<MenuItem>(window, "GridThumbnailSizeMenu").Items.OfType<MenuItem>().ElementAt(2));
                break;
            case "viewToolbar":
                R13Click(window, "ViewToggle");
                break;
            case "viewMenu":
                // 「查看」子菜单挂在右键菜单的 GridViewMenu 下，不在 ThumbnailGridMenu 的第一层。
                R13RaiseClick(R13MenuItem<MenuItem>(window, "GridViewMenu").Items.OfType<MenuItem>().Single(m => m.Tag is "Details"));
                break;
            case "columnWidth":
                window.Width = 1000;
                break;
            case "scaling":
                // 窗口先收窄再放大渲染缩放：由窄布局跨到宽布局，列数才会变。
                window.Width = 700;
                R13Layout(window);
                window.SetRenderScaling(1.5);
                break;
            case "layoutSwitch":
                window.Width = R13NarrowWidth;
                break;
            case "directorySplitter":
                BrowserSettingsTests.DragDirectory(window, 620);
                break;
            case "narrowDirectoryToggle":
                window.Width = R13NarrowWidth;
                R13Layout(window);
                R13Click(window, "DirectoryToggle");
                break;
            case "previewSplitter":
                // 向上拖 200：预览自下而上展开，高度受左栏垂直预算夹紧，但一定跨高度。
                R13DragSplitter(window, "PreviewSplitter", -200);
                break;
            case "previewToggle":
                R13Click(window, "PreviewToggle");
                break;
            case "narrowPreviewToggle":
                // 窄屏预览按钮就是左栏的预览标题：展开立即生效，收起带一段收拢动画。窄屏下先收起再展开，
                // 两次都跨高度；等两段动画走完再返回，不给后面留一次迟到的布局。
                window.Width = R13NarrowWidth;
                R13Layout(window);
                // 窄布局默认收起整栏：先把左栏展开并确认预览标题确实可见，不给隐藏的按钮发 Click。
                if (!window.FindControl<Border>("DirectoryPane")!.IsVisible)
                    R13Click(window, "DirectoryToggle");
                R13Layout(window);
                Assert.True(window.FindControl<Button>("PreviewToggle")!.IsEffectivelyVisible, "窄屏整栏展开后预览标题应可见。");
                R13Click(window, "PreviewToggle");
                await R13WaitUntil(() => !window.FindControl<Grid>("PreviewPanel")!.IsVisible, "窄屏预览收拢动画结束", seconds: 5);
                R13Layout(window);
                R13Click(window, "PreviewToggle");
                await R13WaitUntil(() => window.FindControl<Grid>("PreviewPanel")!.IsVisible, "窄屏预览展开落地", seconds: 5);
                break;
            case "settingsToggle":
                // 73 号提案起设置独占右栏：开关设置改变文件列的可用宽度，是新的建行入口。
                R13Click(window, "SettingsToggle");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(entry), entry, "未知的 R13 建行入口。");
        }
        R13Layout(window);
        await Task.Yield();
        R13Layout(window);
        if (R13WidthEntry(entry) && entry != "narrowPreviewToggle")
        {
            // 带动画的开关（宽屏预览开关）不会在本轮布局里落地：要等控件层面的布局真的变了再返回，
            // 否则「待验期间没有建行」可能只是因为还没来得及。窄屏预览开关自己等收拢动画，不在这里重复等。
            await R13WaitUntil(() => R13ControlLayout(window) != before, $"入口 {entry} 的布局变化落地", seconds: 5);
            R13Layout(window);
            await Task.Yield();
            R13Layout(window);
        }
    }

    /// <summary>控件层面的布局状态，不经过行缓存：宽度类入口的效果是否落地以它为准。</summary>
    private static (double Window, double Scaling, bool Directory, double DirectoryWidth, bool Preview, double PreviewHeight,
        bool Settings) R13ControlLayout(Window window)
    {
        var directory = window.FindControl<Control>("DirectoryPane")!;
        var preview = window.FindControl<Control>("PreviewPanel")!;
        var settings = window.FindControl<Control>("SettingsPanel")!;
        return (window.Bounds.Width, window.RenderScaling, directory.IsVisible, directory.Bounds.Width,
            preview.IsVisible, preview.Bounds.Height, settings.IsVisible);
    }

    /// <summary>改变列表可用空间的入口：宽度类改变列数，预览类改变左栏下缘的预览高度（73 号提案）。</summary>
    private static bool R13WidthEntry(string entry) => entry is
        "columnWidth" or "scaling" or "layoutSwitch" or "directorySplitter" or "narrowDirectoryToggle" or
        "previewSplitter" or "previewToggle" or "narrowPreviewToggle" or "settingsToggle";

    /// <summary>预览类入口：只改变左栏下缘的预览高度／可见性，不改变列数。</summary>
    private static bool R13PreviewEntry(string entry) =>
        entry is "previewSplitter" or "previewToggle" or "narrowPreviewToggle";

    /// <summary>健康状态下这个入口是否真的改变了建行参数（宽度类）或控件层面的预览布局（预览类）。</summary>
    private static bool R13EntryChanged(string entry,
        (int Columns, int TileWidth, bool Details, bool GroupByFormat) before,
        (int Columns, int TileWidth, bool Details, bool GroupByFormat) after,
        (double Window, double Scaling, bool Directory, double DirectoryWidth, bool Preview, double PreviewHeight,
            bool Settings) controlBefore,
        (double Window, double Scaling, bool Directory, double DirectoryWidth, bool Preview, double PreviewHeight,
            bool Settings) controlAfter)
    {
        // 预览类入口按控件层面的整个布局快照判别：窄屏预览开关收起再展开后预览本身回到原状，
        // 但窗口已处于窄布局；分隔条与宽屏开关直接改变预览高度／可见性。
        if (R13PreviewEntry(entry))
            return controlAfter != controlBefore;
        return entry switch
        {
            "displayOptions" => after != before && after.Details && after.GroupByFormat,
            "thumbnailToolbar" or "thumbnailMenu" => after.TileWidth != before.TileWidth,
            "viewToolbar" or "viewMenu" => after.Details != before.Details,
            _ => after.Columns != before.Columns,
        };
    }

    /// <summary>把窗口恢复到 1280×700、缩放 1 与给定的显示选项；设置面板不进显示选项，显式关回并等收拢动画释放列。</summary>
    private static async Task<BrowserDisplayOptions> R13ResetLayoutAsync(R12Fixture f, BrowserDisplayOptions options)
    {
        var window = f.Window;
        window.DisplayOptions = options;
        window.Width = R13WideWidth;
        window.Height = R13WindowHeight;
        window.SetRenderScaling(1);
        R13Layout(window);
        if (window.FindControl<Control>("SettingsPanel")!.IsVisible)
        {
            R13Click(window, "SettingsToggle");
            await R13WaitUntil(() => !window.FindControl<Control>("SettingsPanel")!.IsVisible, "设置面板收拢动画结束", seconds: 5);
        }
        R13Layout(window);
        return window.DisplayOptions;
    }

    // ───────────────────────── M 组：折叠预览的状态栏 ─────────────────────────

    [AvaloniaFact]
    public async Task R13_M_WithdrawnListingClearsCollapsedPreviewStatus()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.DisplayOptions = f.Window.DisplayOptions with { PreviewCollapsed = true };
        R13Layout(f.Window);
        // 折叠后的状态栏文案由预览加载来写；选中项没变就不会重新加载，所以先清空选中再选回旧图。
        f.Session.SelectInBrowser(null);
        f.Session.SelectInBrowser(f.OldFile);
        var status = f.Window.FindControl<TextBlock>("SelectionStatus")!;
        await R13WaitUntil(() => !string.IsNullOrEmpty(status.Text), "折叠预览下选中项的修改时间写进状态栏");

        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        Task paste = await R13EnterWithdrawnAsync(f, R12Entry.Visible, hold);
        try
        {
            Assert.True(string.IsNullOrEmpty(status.Text),
                $"撤下旧行后 SelectionStatus 仍显示旧图的状态：'{status.Text}'。");
        }
        finally
        {
            await R13FinishPasteAsync(f, paste, hold);
        }
        f.AssertVector(R12Vector.E, f.InitialGen + 1);
        Assert.True(string.IsNullOrEmpty(status.Text), $"目录失效后 SelectionStatus 仍显示旧图的状态：'{status.Text}'。");
    }

    [AvaloniaFact]
    public async Task R13_M_WithdrawnListingClearsStalePreviewError()
    {
        using var f = new R12Fixture();
        string broken = f.Paste.Files.Add("to/broken.png", [1, 2, 3]);
        await f.InitializeAsync();
        f.Session.SelectInBrowser(broken);
        var message = f.Window.FindControl<TextBlock>("PreviewMessage")!;
        await R13WaitUntil(() => !string.IsNullOrEmpty(message.Text) &&
            message.Text != Strings.Browser_SelectImage && message.Text != Strings.Browser_PreviewLoading, "损坏图片的预览错误文案");
        string staleError = message.Text!;

        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        Task? paste = null;
        try
        {
            // 选中的是损坏图，撤行前的向量（选中项等于旧图）在这里不适用：只进 W，逐项核对。
            paste = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false);
            await hold.Enter();
            Assert.Empty(f.UiRowPaths());
            Assert.False(f.Window.CanTransfer);
            Assert.Equal(broken, f.Session.Selection.Path);
            Assert.True(string.IsNullOrEmpty(f.Window.FindControl<TextBlock>("SelectionStatus")!.Text),
                $"撤下旧行后 SelectionStatus 仍显示旧图的状态：'{f.Window.FindControl<TextBlock>("SelectionStatus")!.Text}'。");
            Assert.Equal(Strings.Browser_SelectImage, message.Text);
        }
        finally
        {
            if (paste is not null)
                await R13FinishPasteAsync(f, paste, hold);
            else
            {
                hold.Release.TrySetResult();
                await f.WaitSettledAsync();
            }
        }
        f.AssertVector(R12Vector.E, f.InitialGen + 1);
        Assert.Equal(Strings.Browser_SelectImage, message.Text);
        Assert.NotEqual(staleError, message.Text);
    }

    // ───────────────────────── F 组：手动刷新 ─────────────────────────

    private static void R13Refresh(R12Fixture f, string trigger)
    {
        switch (trigger)
        {
            case "f5":
                Assert.True(NavigationTests.RaiseKey(f.Rows, Key.F5, KeyModifiers.None));
                break;
            case "toolbar":
                R13Click(f.Window, "RefreshButton");
                break;
            case "menu":
                R13RaiseClick(R13GridItem(f.Window, m => (string?)m.Header == Strings.Browser_Refresh));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "未知的 R13 刷新入口。");
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData("f5")]
    [InlineData("toolbar")]
    [InlineData("menu")]
    public async Task R13_F_ManualRefreshWhenIdleIsAnOrdinaryRead(string trigger)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        long navigationGeneration = f.Window.NavigationGeneration;
        int reads = f.StartedReads.Count;

        R13Refresh(f, trigger);
        await f.WaitSettledAsync();

        Assert.Equal(reads + 1, f.StartedReads.Count);
        Assert.Equal(f.TargetDir, f.StartedReads[^1].Directory);
        Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
        Assert.True(f.Window.CanTransfer);
        Assert.Equal([f.OldFile], f.UiRowPaths());
    }

    /// <summary>
    /// 维护重验在途时手动刷新：刷新是普通读取，当场取代同目录的维护重验（入口清点行 32–34，不等它）。
    /// 取代后仍然只有一条在途读取，不多加导航代次、不改代次，也不恢复旧行。放行后由这条普通读取收尾：
    /// 目录没有回来时是权威失败（清空目录，导航代次随之加一），回来了就按它提交、不算导航。
    /// </summary>
    [AvaloniaTheory]
    [InlineData("f5", false)]
    [InlineData("toolbar", false)]
    [InlineData("menu", false)]
    [InlineData("f5", true)]
    [InlineData("toolbar", true)]
    [InlineData("menu", true)]
    public async Task R13_F_ManualRefreshDuringPendingRevalidationReplacesMaintenanceRead(string trigger, bool recreated)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        long navigationGeneration = f.Window.NavigationGeneration;
        var hold = new R13ReadHold(f.TargetDir, 2);
        R13InstallHold(f, hold);
        Task paste = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: recreated);
        int reads;
        long generation;
        try
        {
            await hold.Enter();
            reads = f.StartedReads.Count;
            generation = f.Session.Folder.Generation;
            f.AssertVector(R12Vector.W, generation, checkTree: false);

            R13Refresh(f, trigger);
            await hold.Enter(2);
        }
        catch
        {
            await R13FinishPasteAsync(f, paste, hold);
            throw;
        }

        try
        {
            // 被扣住的是取代后的普通读取：取代后仍只有一条在途读取，不多加导航代次、不改代次，也不恢复旧行。
            Assert.Equal(reads + 1, f.StartedReads.Count);
            Assert.Equal(f.TargetDir, f.StartedReads[^1].Directory);
            Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
            Assert.Equal(generation, f.Session.Folder.Generation);
            f.AssertVector(R12Vector.W, generation, checkTree: false);
        }
        finally
        {
            await R13FinishPasteAsync(f, paste, hold);
        }

        // 收尾的只有这条普通读取，维护重验已被取代，不再另读一次。
        Assert.Equal(reads + 1, f.StartedReads.Count);
        if (recreated)
        {
            // 回来了：同目录的普通读取提交，不算导航，待办随之了结。
            Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
            f.AssertVector(R12Vector.N, f.InitialGen + 1);
        }
        else
        {
            // 没有回来：权威失败清空当前目录，与 R12 的 E 相同（导航代次加一）。
            Assert.Equal(navigationGeneration + 1, f.Window.NavigationGeneration);
            f.AssertVector(R12Vector.E, f.InitialGen + 1);
        }
    }

    [AvaloniaTheory]
    [InlineData("f5")]
    [InlineData("toolbar")]
    [InlineData("menu")]
    public async Task R13_F_ManualRefreshYieldsToInFlightNavigation(string trigger)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        long navigationGeneration = f.Window.NavigationGeneration;
        long generation = f.Session.Folder.Generation;
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            // 导航在途：手动刷新让位，不另起读取。
            Assert.True(f.Window.HasActiveFolderRead);
            R13Refresh(f, trigger);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
            Assert.Equal(f.OtherDir, f.StartedReads[^1].Directory);
            Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
            Assert.Equal(generation, f.Session.Folder.Generation);
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, navigation, hold);
        }

        // 由导航提交，提交之后不再补读当前目录。
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.True(f.Window.CanTransfer);
        Assert.Equal([f.KeepFile], f.UiRowPaths());
        Assert.Equal(navigationGeneration + 1, f.Window.NavigationGeneration);
        Assert.Equal(readsBefore + 1, f.StartedReads.Count);
    }

    /// <summary>
    /// 位置为空（当前目录被外部删除后的权威失败）时，刷新本身不发起读取；位置是一个还在的空目录时，
    /// 刷新是一次普通读取，导航在途同样让位——空闲时它会把空目录再读一遍，但不产生导航请求。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R13_F_ManualRefreshInEmptyFolderYieldsToInFlightNavigation(bool locationEmpty)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        f.Window.DisplayOptions = f.Window.DisplayOptions with { PreviewCollapsed = true };
        R13Layout(f.Window);
        long navigationGeneration = f.Window.NavigationGeneration;
        int readsAtStart = f.StartedReads.Count;
        if (locationEmpty)
        {
            f.DeleteTarget();
            R13Refresh(f, "f5");
            await f.WaitSettledAsync();
            Assert.Equal(string.Empty, f.Session.Folder.Directory);
            Assert.Equal(navigationGeneration + 1, f.Window.NavigationGeneration);
        }
        else
        {
            foreach (string file in Directory.EnumerateFiles(f.TargetDir))
                File.Delete(file);
            R13Refresh(f, "f5");
            await f.WaitSettledAsync();
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
            Assert.Empty(f.Session.Folder.Files);
            Assert.Equal(readsAtStart + 1, f.StartedReads.Count);
            Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
        }
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        try
        {
            Assert.True(NavigationTests.RaiseKey(f.Rows, Key.F5, KeyModifiers.None));
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, navigation, hold);
        }
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(readsBefore + 1, f.StartedReads.Count);
        Assert.Equal(f.OtherDir, Assert.IsType<DirectoryTreeItem>(f.Tree.SelectedItem).DirectoryPath);
    }

    // ───────────────────────── S 组：排序 ─────────────────────────

    /// <summary>给目录放三个大小、修改时间、格式互不相同的文件，使名称升序、名称降序、大小升序、按格式分组四种顺序两两不同。</summary>
    private static void R13WriteSortableFiles(string directory)
    {
        DateTime t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string keep = Path.Combine(directory, "keep.png");
        File.WriteAllBytes(keep, R12Fixture.ValidPng);
        File.SetLastWriteTimeUtc(keep, t0.AddMinutes(1));
        string large = Path.Combine(directory, "aa-large.png");
        File.WriteAllBytes(large, [.. R12Fixture.ValidPng, .. new byte[64 * 1024]]);
        using var bitmap = new SKBitmap(24, 16);
        bitmap.Erase(SKColors.Yellow);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        string small = Path.Combine(directory, "zz-small.jpg");
        File.WriteAllBytes(small, data.ToArray());
        File.SetLastWriteTimeUtc(large, t0.AddMinutes(3));
        File.SetLastWriteTimeUtc(small, t0.AddMinutes(2));
    }

    private static void R13AddSortableFiles(R12Fixture f) => R13WriteSortableFiles(f.OtherDir);

    private static void R13Sort(R12Fixture f, string trigger)
    {
        switch (trigger)
        {
            case "keyMenu":
                R13RaiseClick(R13MenuItem<MenuItem>(f.Window, "GridSortMenu").Items.OfType<MenuItem>().Single(m => m.Tag is "Size"));
                break;
            case "directionMenu":
                R13RaiseClick(R13MenuItem<MenuItem>(f.Window, "GridSortDescending"));
                break;
            case "groupMenu":
                MenuItem group = R13MenuItem<MenuItem>(f.Window, "GridGroupByFormat");
                group.IsChecked = true;
                R13RaiseClick(group);
                break;
            case "headerCurrent":
                R13RaiseClick(R13SortHeader(f.Window, BrowserSortKey.FileName));
                break;
            case "headerOther":
                R13RaiseClick(R13SortHeader(f.Window, BrowserSortKey.Size));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(trigger), trigger, "未知的 R13 排序入口。");
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>详细信息视图的列头排序按钮（切换到详细信息视图后才有）。</summary>
    private static Button R13SortHeader(Window window, BrowserSortKey key) =>
        window.FindControl<Grid>("DetailsHeaderGrid")!.Children.OfType<Button>().Single(b => b.Tag is BrowserSortKey tag && tag == key);

    private static BrowserSortOrder R13DisplayOrder(R12Fixture f)
    {
        BrowserDisplayOptions options = f.Window.DisplayOptions;
        return new BrowserSortOrder(options.SortKey, options.SortDescending, options.GroupByFormat);
    }

    private static string[] R13ExpectedOrder(R12Fixture f) =>
        BrowserSortOrder.Sort(f.Session.Folder.Files, R13DisplayOrder(f)).Select(entry => entry.Path).ToArray();

    [AvaloniaTheory]
    [InlineData("keyMenu")]
    [InlineData("directionMenu")]
    [InlineData("groupMenu")]
    [InlineData("headerCurrent")]
    [InlineData("headerOther")]
    public async Task R13_S_SortChangeYieldsToInFlightNavigationAndFollowsUpOnce(string trigger)
    {
        using var f = new R12Fixture();
        R13AddSortableFiles(f);
        await f.InitializeAsync();
        if (trigger.StartsWith("header", StringComparison.Ordinal))
        {
            f.Window.DisplayOptions = f.Window.DisplayOptions with { View = BrowserViewMode.Details };
            R13Layout(f.Window);
        }
        BrowserSortOrder orderBefore = R13DisplayOrder(f);
        string[] rowsBefore = f.UiRowPaths();
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        bool committedByNavigation;
        try
        {
            R13Sort(f, trigger);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();

            // 让位：导航没被撤销，也没有另起读取；排序设置本身已经变了。
            Assert.NotEqual(orderBefore, R13DisplayOrder(f));
            Assert.True(f.Window.HasActiveFolderRead);
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
        }
        finally
        {
            committedByNavigation = await R13ReleaseNavigationAsync(f, navigation, hold);
        }

        Assert.True(committedByNavigation);
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(readsBefore + 2, f.StartedReads.Count);
        Assert.All(f.StartedReads.Skip(readsBefore), read => Assert.Equal(f.OtherDir, read.Directory));
        Assert.NotEqual(rowsBefore, f.UiRowPaths());
        Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
    }

    [AvaloniaFact]
    public async Task R13_S_SortChangeDuringFollowUpReadReArmsOnce()
    {
        using var f = new R12Fixture();
        R13AddSortableFiles(f);
        await f.InitializeAsync();
        var second = new R13ReadHold(f.OtherDir, 1);
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        R13InstallHold(f, second);
        try
        {
            R13Sort(f, "keyMenu");
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);

            hold.Release.TrySetResult();
            // 导航提交后补读一次；把这次补读扣住，再改一次排序。
            await second.Enter();
            Assert.Equal(readsBefore + 2, f.StartedReads.Count);
            R13Sort(f, "directionMenu");
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(readsBefore + 2, f.StartedReads.Count);
        }
        finally
        {
            hold.Release.TrySetResult();
            second.Release.TrySetResult();
            await R13Within(navigation, "导航读取退出");
            await f.WaitSettledAsync();
        }

        Assert.Equal(readsBefore + 3, f.StartedReads.Count);
        Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
    }

    /// <summary>
    /// 维护重验在途时改排序：排序是普通读取，当场取代同目录的维护重验（入口清点行 36–39，不等它）。
    /// 取代后只有一条在途读取，按新排序提交或权威失败，不再补读。目录以新身份回来时提交出来的顺序与设置一致；
    /// 目录没有回来时由这条读取权威失败（清空目录）。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R13_S_SortChangeDuringMaintenanceReadReplacesItAndCommitsWithNewOrder(bool recreated)
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        var hold = new R13ReadHold(f.TargetDir, 2);
        R13InstallHold(f, hold);
        Task paste = await f.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: false, recreated
            ? () =>
            {
                // 目录以新的身份回来，里面放三个可排序的文件。
                Directory.CreateDirectory(f.TargetDir);
                R13WriteSortableFiles(f.TargetDir);
                return Task.CompletedTask;
            }
        : null);
        long navigationGeneration = f.Window.NavigationGeneration;
        int reads;
        long generation;
        try
        {
            await hold.Enter();
            reads = f.StartedReads.Count;
            generation = f.Session.Folder.Generation;
            f.AssertVector(R12Vector.W, generation, checkTree: false);

            BrowserSortOrder orderBefore = R13DisplayOrder(f);
            R13Sort(f, "keyMenu");
            await hold.Enter(2);
            Assert.NotEqual(orderBefore, R13DisplayOrder(f));
        }
        catch
        {
            await R13FinishPasteAsync(f, paste, hold);
            throw;
        }

        try
        {
            // 被扣住的是取代后的普通读取：只有一条在途读取，不多加导航代次、不改代次，也不恢复旧行。
            Assert.Equal(reads + 1, f.StartedReads.Count);
            Assert.Equal(f.TargetDir, f.StartedReads[^1].Directory);
            Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
            Assert.Equal(generation, f.Session.Folder.Generation);
            f.AssertVector(R12Vector.W, generation, checkTree: false);
        }
        finally
        {
            await R13FinishPasteAsync(f, paste, hold);
        }

        // 收尾的只有这条普通读取，不再另读一次。
        Assert.Equal(reads + 1, f.StartedReads.Count);
        Assert.Equal(reads + 1, f.StartedReads.Count(read => R13SameDir(read.Directory, f.TargetDir)));
        if (!recreated)
        {
            // 没有回来：权威失败清空当前目录，与 R12 的 E 相同（导航代次加一）。
            Assert.Equal(navigationGeneration + 1, f.Window.NavigationGeneration);
            f.AssertVector(R12Vector.E, f.InitialGen + 1);
            return;
        }

        // 回来了：按新排序（大小升序）提交，同目录的普通读取不算导航。
        Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
        Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
        Assert.True(f.Window.CanTransfer);
        string[] expected = R13ExpectedOrder(f);
        Assert.Equal(expected, f.UiRowPaths());
        Assert.Equal(
            [Path.Combine(f.TargetDir, "keep.png"), Path.Combine(f.TargetDir, "zz-small.jpg"), Path.Combine(f.TargetDir, "aa-large.png")],
            expected);
    }

    [AvaloniaFact]
    public async Task R13_S_SortChangeWhenIdleIsAnOrdinaryRead()
    {
        using var f = new R12Fixture();
        R13AddSortableFiles(f);
        await f.InitializeAsync();
        // 排序重读的是已提交的目录：先从 A 进入放了可排序文件的 B。
        Assert.True(await f.Window.OpenFolderAsync(f.OtherDir, R13Ct));
        await f.WaitSettledAsync();
        long navigationGeneration = f.Window.NavigationGeneration;
        string[] before = f.UiRowPaths();
        int reads = f.StartedReads.Count;

        R13Sort(f, "keyMenu");
        await f.WaitSettledAsync();

        Assert.Equal(reads + 1, f.StartedReads.Count);
        Assert.Equal(f.OtherDir, f.StartedReads[^1].Directory);
        Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
        Assert.NotEqual(before, f.UiRowPaths());
        Assert.Equal(R13ExpectedOrder(f), f.UiRowPaths());
    }

    // ───────────────────────── L 组：普通 Reload 与宿主刷新 ─────────────────────────

    [AvaloniaFact]
    public async Task R13_L_SameDirectoryReloadYieldsToInFlightNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        Task<bool>? reload = null;
        try
        {
            reload = f.Window.ReloadFolderAsync(f.TargetDir, R13Ct);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();

            // 让位：B 没被撤销（仍是当前读取），没有以旧目录 A 另起读取。
            Assert.True(f.Window.HasActiveFolderRead);
            Assert.False(reload.IsCompleted);
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
            Assert.Equal(f.TargetDir, f.Session.Folder.Directory);
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, navigation, hold);
        }

        Assert.True(await R13Within(reload!, "同目录 Reload 在导航退出后收尾"));
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.True(f.Window.CanTransfer);
        Assert.Equal([f.KeepFile], f.UiRowPaths());
        Assert.Equal(readsBefore + 1, f.StartedReads.Count);
    }

    [AvaloniaFact]
    public async Task R13_L_CrossDirectoryReloadYieldsToInFlightNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        Task<bool>? reload = null;
        try
        {
            reload = f.Window.ReloadFolderAsync(f.ActiveFile, R13Ct);
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            Assert.False(reload.IsCompleted);
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
            Assert.Equal(f.OtherDir, f.StartedReads[^1].Directory);
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, navigation, hold);
        }

        // 当前读取退出后目录已不是 Reload 认定的目录：跳过，不重放 A，也不去读那个目录。
        Assert.True(await R13Within(reload!, "异目录 Reload 在导航退出后收尾"));
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.Equal(readsBefore + 1, f.StartedReads.Count);
    }

    [AvaloniaFact]
    public async Task R13_L_ExplicitOpenStillReplacesInFlightNavigation()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        string third = Path.Combine(f.Paste.Files.Directory, "third");
        f.Paste.Files.Add("third/c.png", R12Fixture.ValidPng);
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        Task<bool>? replacement = null;
        try
        {
            replacement = f.Window.OpenFolderAsync(third, R13Ct);
            Assert.True(await R13Within(replacement, "显式导航取代在途读取"));
            Assert.Equal(readsBefore + 2, f.StartedReads.Count);
            Assert.Equal(third, f.Session.Folder.Directory);
            Assert.Equal(third, f.StartedReads[^1].Directory);
        }
        finally
        {
            // 被取代的 B 读取还扣在钩子里：放行后它才退出，以「未提交」结束，不会在显式导航之后再改位置。
            hold.Release.TrySetResult();
            await R13Within(navigation, "被取代的读取退出");
        }
        Assert.Equal(third, f.Session.Folder.Directory);
        Assert.Equal(readsBefore + 2, f.StartedReads.Count);
        Assert.Equal([Path.Combine(third, "c.png")], f.UiRowPaths());
    }

    // ───────────────────────── 导出与删除后的刷新 ─────────────────────────

    [AvaloniaFact]
    public async Task R13_X_ExportRefreshWhenIdleIsAnOrdinaryRead()
    {
        using var f = new R12Fixture();
        string project = f.Paste.Files.Add("to/a.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        await f.InitializeAsync();
        long navigationGeneration = f.Window.NavigationGeneration;
        int reads = f.StartedReads.Count;

        await f.Window.ExportTileAsync(project, quick: true);
        await f.WaitSettledAsync();

        Assert.True(File.Exists(Path.ChangeExtension(project, ".tif")));
        Assert.Contains(f.Session.Folder.Files, entry => entry.Path.EndsWith(".tif", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(reads + 1, f.StartedReads.Count);
        Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
    }

    [AvaloniaFact]
    public async Task R13_X_DeleteRefreshWhenIdleIsAnOrdinaryRead()
    {
        using var f = new R12Fixture();
        string victim = f.Paste.Files.Add("to/z.png", R12Fixture.ValidPng);
        await f.InitializeAsync();
        f.Window.Recycler = new R13FakeRecycler();
        long navigationGeneration = f.Window.NavigationGeneration;
        int reads = f.StartedReads.Count;

        await f.Window.DeleteEntryAsync(victim);
        await f.WaitSettledAsync();

        Assert.False(File.Exists(victim));
        Assert.DoesNotContain(f.Session.Folder.Files, entry => entry.Path == victim);
        Assert.Equal(reads + 1, f.StartedReads.Count);
        Assert.Equal(navigationGeneration, f.Window.NavigationGeneration);
    }

    [AvaloniaFact]
    public async Task R13_X_ExportDuringInFlightNavigationDoesNotReopenOldDirectory()
    {
        using var f = new R12Fixture();
        string project = f.Paste.Files.Add("to/a.ftif", ProjectRecoveryTests.CreateProject(R13Ct));
        await f.InitializeAsync();
        int readsBefore = f.StartedReads.Count;
        (Task<bool> navigation, R13ReadHold hold) = await R13StartHeldNavigationAsync(f, f.OtherDir);
        Task export;
        try
        {
            export = f.Window.ExportTileAsync(project, quick: true);
            await R13Within(export, "导出");
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            // B 还在途：导出后的同目录刷新没有以旧目录 A 另起读取（此时已提交的目录仍是 A）。
            Assert.Equal(readsBefore + 1, f.StartedReads.Count);
            Assert.Equal([f.OtherDir], f.StartedReads.Skip(readsBefore).Select(read => read.Directory).ToArray());
        }
        finally
        {
            await R13ReleaseNavigationAsync(f, navigation, hold);
        }
        // 导航提交之后不再补读：B 的列表在提交时已经是新的。
        Assert.Equal(readsBefore + 1, f.StartedReads.Count);
        Assert.Equal(f.OtherDir, f.Session.Folder.Directory);
        Assert.True(f.Window.CanTransfer);
        Assert.Equal([f.KeepFile], f.UiRowPaths());
    }

    private sealed class R13FakeRecycler : IFileRecycler
    {
        public FileDeleteResult SendToRecycleBin(string path)
        {
            File.Delete(path);
            return new FileDeleteResult(FileDeleteOutcome.Recycled);
        }
    }

    // ───────────────────────── A 组：迟到的定位（宿主） ─────────────────────────

    private sealed class R13HostFixture : IAsyncDisposable
    {
        public TemporaryDirectory Tmp { get; } = new();
        public string DirA { get; }
        public string DirB { get; }
        public string FileA1 { get; }
        public string FileA2 { get; }
        public string FileB1 { get; }
        public string CorruptFile { get; }
        /// <summary>损坏文件所在的目录（失败恢复入口要核对并回投的目录）。</summary>
        public string CorruptFolder { get; }
        public List<(long Id, string Directory)> StartedReads { get; } = [];
        private FileEditorDiagnosticsSink? _diagnostics;

        public R13HostFixture()
        {
            DirA = Path.Combine(Tmp.Root, "alpha");
            DirB = Path.Combine(Tmp.Root, "beta");
            Directory.CreateDirectory(DirA);
            Directory.CreateDirectory(DirB);
            FileA1 = R13WriteImage(DirA, "a1.png", 40, 30, SKColors.Red);
            FileA2 = R13WriteImage(DirA, "a2.png", 64, 48, SKColors.Blue);
            FileB1 = R13WriteImage(DirB, "b1.png", 48, 32, SKColors.Green);
            CorruptFile = Path.Combine(Tmp.Root, "broken.png");
            CorruptFolder = Path.GetDirectoryName(CorruptFile)!;
            File.WriteAllBytes(CorruptFile, [1, 2, 3]);
        }

        /// <summary>按「上次目录＝<paramref name="lastFolder"/>」建宿主；窗口尚未运行，可在启动前装钩子。</summary>
        public async Task<DesktopWindows> CreateDesktopAsync(string lastFolder)
        {
            var store = new SettingsStore(Tmp.Executable, Tmp.User);
            var initial = await store.LoadAsync(R13Ct);
            _diagnostics = new FileEditorDiagnosticsSink(Tmp.Executable, Tmp.User, "0.1.0");
            var desktop = new DesktopWindows(() => { }, null, store, _diagnostics,
                initial with { Files = initial.Files with { LastFolder = lastFolder } }, "0.1.0");
            desktop.Browser.SetDirectoryWatcherForTest(NoOpBrowserDirectoryWatcher.Instance);
            return desktop;
        }

        public void OnReadStarted(long id, string directory) => StartedReads.Add((id, directory));

        public string[] ReadDirectories => [.. StartedReads.Select(read => read.Directory)];

        public async ValueTask DisposeAsync()
        {
            if (_diagnostics is not null)
                await _diagnostics.DisposeAsync();
            Tmp.Dispose();
        }
    }

    private static ImageSessionService R13Session(DesktopWindows desktop) => ((ITransferHost)desktop).TransferSession;

    /// <summary>
    /// 调用宿主的失败恢复入口（<c>DesktopWindows.RecoverBrowserAsync</c>）：显示浏览窗，后台核对
    /// <paramref name="path"/> 所在的目录，再把浏览窗定位过去。
    /// </summary>
    private static Task R13RecoverBrowserAsync(DesktopWindows desktop, string path) =>
        (Task)typeof(DesktopWindows)
            .GetMethod("RecoverBrowserAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(desktop, [path])!;

    /// <summary>从目录树打开目录：逐级展开祖先，选中目标行后回车（与用户操作同一条入口）。</summary>
    private static async Task R13OpenFromTreeAsync(BrowserWindow window, string directory)
    {
        DirectoryTree tree = window.FindControl<DirectoryTree>("Folders")!;
        // 树的行是平铺的：首行是「计算机」根，其后是已展开节点的子行。
        DirectoryTreeItem root = tree.Items.OfType<DirectoryTreeItem>().First();
        root.IsExpanded = true;
        string[] chain = R13Ancestors(directory);
        DirectoryTreeItem current = await R13ChildAsync(root, chain[0]);
        foreach (string path in chain.Skip(1))
        {
            current.IsExpanded = true;
            current = await R13ChildAsync(current, path);
        }
        tree.SelectedItem = current;
        await R13WaitUntil(() => tree.ContainerOf(current) is not null, $"目录树出现 {directory} 的行", seconds: 20);
        Assert.True(NavigationTests.RaiseKey(Assert.IsType<TreeViewItem>(tree.ContainerOf(current)), Key.Enter, KeyModifiers.None));
    }

    /// <summary>从驱动器根到 <paramref name="directory"/> 的每一级目录。</summary>
    private static string[] R13Ancestors(string directory)
    {
        var chain = new List<string>();
        for (string? current = Path.GetFullPath(directory); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            chain.Add(current);
            if (current == Path.GetPathRoot(current))
                break;
        }
        chain.Reverse();
        return chain.ToArray();
    }

    private static async Task<DirectoryTreeItem> R13ChildAsync(DirectoryTreeItem parent, string path)
    {
        DirectoryTreeItem? child = null;
        await R13WaitUntil(
            () => (child = parent.Children.OfType<DirectoryTreeItem>().FirstOrDefault(node => R13SameDir(node.DirectoryPath, path))) is not null,
            $"目录树展开到 {path}", seconds: 20);
        return child!;
    }

    private static async Task R13ShutdownAsync(DesktopWindows desktop, BrowserWindow window, Task run)
    {
        if (run.IsCompleted)
            return;
        window.Close();
        try
        {
            await run.WaitAsync(TimeSpan.FromSeconds(5), R13Ct);
        }
        catch (TimeoutException)
        {
            await desktop.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(TimeSpan.FromSeconds(5), R13Ct);
            await run.WaitAsync(TimeSpan.FromSeconds(5), R13Ct);
        }
    }

    /// <summary>装上「迟到定位」钩子：启动默认目录那次核对直接放行，只扣住之后的一次核对，直到放行。</summary>
    private static (TaskCompletionSource Entered, TaskCompletionSource Release) R13ParkSecondLocationCheck(BrowserWindow window)
    {
        var entered = R13Gate();
        var release = R13Gate();
        int checks = 0;
        window.DefaultLocationReentryForTest = async () =>
        {
            if (Interlocked.Increment(ref checks) != 2)
                return;
            entered.TrySetResult();
            await R12Fixture.WaitAsyncGate(release, R13Ct);
        };
        return (entered, release);
    }

    [AvaloniaFact]
    public async Task R13_A_LateStartupDefaultFolderYieldsToFolderOpenedFromTree()
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        window.FolderReadStartedForTest += host.OnReadStarted;
        var entered = R13Gate();
        var release = R13Gate();
        window.DefaultLocationReentryForTest = async () =>
        {
            entered.TrySetResult();
            await R12Fixture.WaitAsyncGate(release, R13Ct);
        };
        Task run = desktop.RunAsync(null);
        try
        {
            await R12Fixture.WaitAsyncGate(entered, R13Ct);
            Assert.True(window.IsVisible);
            Assert.Empty(host.StartedReads);

            await R13OpenFromTreeAsync(window, host.DirB);
            await R13WaitUntil(() => !window.HasActiveFolderRead && R13SameDir(R13Session(desktop).Folder.Directory, host.DirB),
                "从目录树打开的 B 提交");
            Assert.Equal([host.DirB], host.ReadDirectories);

            release.TrySetResult();
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "启动导航收尾");
            Assert.Equal(host.DirB, R13Session(desktop).Folder.Directory);
            Assert.Equal([host.DirB], host.ReadDirectories);
            Assert.Equal(host.DirB, Assert.IsType<DirectoryTreeItem>(window.FindControl<DirectoryTree>("Folders")!.SelectedItem).DirectoryPath);
        }
        finally
        {
            release.TrySetResult();
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    /// <summary>
    /// 失败恢复入口在后台核对目录期间，用户从目录树打开了别的目录：迟到的定位让位，不把浏览窗拉回失败文件
    /// 所在的目录；期间没人导航时照常定位。无界面的启动流程里，打开失败的恢复总是带着空的待打开路径进入
    /// （只显示浏览窗，到不了带目录的回投），所以这里直接调用宿主的恢复方法，核对的是
    /// 「核对前记下导航次数、回投时让位」这段接线本身。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R13_A_LateRecoveryFolderYieldsToFolderOpenedFromTree(bool openFromTree)
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        BrowserWindow window = desktop.Browser;
        window.FolderReadStartedForTest += host.OnReadStarted;
        (var entered, var release) = R13ParkSecondLocationCheck(window);
        Task run = desktop.RunAsync(null);
        Task? recovery = null;
        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "启动目录打开");
            Assert.Equal(host.DirA, R13Session(desktop).Folder.Directory);
            Assert.Equal([host.DirA], host.ReadDirectories);
            int readsBefore = host.StartedReads.Count;

            recovery = R13RecoverBrowserAsync(desktop, host.CorruptFile);
            await R12Fixture.WaitAsyncGate(entered, R13Ct);
            Assert.True(window.IsVisible);
            Assert.Equal(readsBefore, host.StartedReads.Count);

            if (openFromTree)
            {
                await R13OpenFromTreeAsync(window, host.DirB);
                await R13WaitUntil(() => !window.HasActiveFolderRead && R13SameDir(R13Session(desktop).Folder.Directory, host.DirB),
                    "从目录树打开的 B 提交");
                Assert.Equal([host.DirB], host.ReadDirectories[readsBefore..]);
            }

            release.TrySetResult();
            await R13Within(recovery, "失败恢复的定位收尾");

            // 断言放在关窗之前：关窗会清空目录树（选中行随之清掉），关后的树状态不是这里核对的对象。
            string landed = openFromTree ? host.DirB : host.CorruptFolder;
            Assert.Equal(landed, R13Session(desktop).Folder.Directory);
            Assert.Equal([host.DirA, landed], host.ReadDirectories);
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            await R13WaitUntil(() => R13SameDir((tree.SelectedItem as DirectoryTreeItem)?.DirectoryPath, landed),
                "目录树选中行落在恢复结束后的目录", seconds: 20);
        }
        finally
        {
            release.TrySetResult();
            if (recovery is not null)
                await R13Within(recovery, "失败恢复的定位收尾");
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    [AvaloniaTheory]
    [InlineData("pathInA")]
    [InlineData("pathInB")]
    [InlineData("none")]
    public async Task R13_L_HostSaveRefreshYieldsToInFlightNavigation(string target)
    {
        await using var host = new R13HostFixture();
        DesktopWindows desktop = await host.CreateDesktopAsync(host.DirA);
        Task run = desktop.RunAsync(null);
        BrowserWindow window = desktop.Browser;
        window.FolderReadStartedForTest += host.OnReadStarted;
        ImageSessionService session = R13Session(desktop);
        Task<bool>? navigation = null;
        R13ReadHold? hold = null;
        try
        {
            await R13Within(desktop.EnqueueAsync(NavigationReason.Pipe, null), "启动目录打开");
            Assert.Equal(host.DirA, session.Folder.Directory);
            window.SelectTile(host.FileA1);
            Assert.Equal(host.FileA1, session.Selection.Path);
            int readsBefore = host.StartedReads.Count;
            hold = new R13ReadHold(host.DirB, 1);
            R13InstallHoldFor(session, hold);
            navigation = window.OpenFolderAsync(host.DirB, R13Ct);
            await hold.Enter();

            var demandRegistered = R13Gate();
            void OnDemandRegistered(string _) => demandRegistered.TrySetResult();
            window.ReloadDemandRegisteredForTest += OnDemandRegistered;
            Task refresh;
            try
            {
                refresh = desktop.EnqueueAsync(NavigationReason.RefreshFolder, target switch
                {
                    "pathInA" => host.FileA1,
                    "pathInB" => host.FileB1,
                    _ => null,
                });
                await R13Within(demandRegistered.Task, "宿主刷新登记让位");
            }
            finally
            {
                window.ReloadDemandRegisteredForTest -= OnDemandRegistered;
            }
            Assert.False(refresh.IsCompleted);
            Assert.Equal([host.DirB], host.ReadDirectories[readsBefore..]);

            hold.Release.TrySetResult();
            Assert.True(await R13Within(navigation, "换目录读取退出"));
            await R13Within(refresh, "宿主保存后刷新收尾");

            Assert.Equal(host.DirB, session.Folder.Directory);
            Assert.NotEqual(host.FileA1, session.Selection?.Path);
            // B 的列表在导航提交时已经是新的：保存后刷新没有再读任何目录。
            Assert.Equal([host.DirB], host.ReadDirectories[readsBefore..]);
        }
        finally
        {
            if (hold is not null)
                hold.Release.TrySetResult();
            if (navigation is not null)
                await R13Within(navigation, "换目录读取退出");
            session.AfterEnumerationForTest = null;
            await R13ShutdownAsync(desktop, window, run);
        }
    }

    private static void R13InstallHoldFor(ImageSessionService session, R13ReadHold hold) =>
        session.AfterEnumerationForTest = async (path, _) =>
        {
            if (hold.TryEnter(path))
            {
                await R12Fixture.WaitAsyncGate(hold.Release, R13Ct);
            }
        };

    // ───────────────────────── 全屏 ─────────────────────────

    private static async Task R13OpenFullscreenAsync(R12Fixture f)
    {
        f.Window.SelectTile(f.OldFile);
        await R13WaitUntil(() => f.Window.FindControl<Image>("PreviewImage")!.Source is not null, "预览加载");
        var button = f.Window.FindControl<Button>("PreviewFullscreen")!;
        Assert.True(button.IsVisible && button.IsEnabled, "全屏按钮不可用，前置条件不成立。");
        R13RaiseClick(button);
        await R13WaitUntil(() => f.Window.FullscreenWindow is { IsVisible: true }, "全屏窗打开");
    }

    [AvaloniaFact]
    public async Task R13_FS_PendingRevalidationClosesFullscreenWithoutWriteBack()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        await R13OpenFullscreenAsync(f);
        var hold = new R13ReadHold(f.TargetDir, 1);
        R13InstallHold(f, hold);
        Task paste = await R13EnterWithdrawnAsync(f, R12Entry.Visible, hold);
        try
        {
            Assert.Null(f.Window.FullscreenWindow);
            Assert.Equal(f.OldFile, f.Session.Selection.Path);
            Assert.True(f.Window.FindControl<Grid>("PreviewPanel")!.IsVisible);
        }
        finally
        {
            await R13FinishPasteAsync(f, paste, hold);
        }
        f.AssertVector(R12Vector.E, f.InitialGen + 1);
    }

    [AvaloniaFact]
    public async Task R13_FS_BlockingNavigationClosesFullscreenWithoutWriteBack()
    {
        using var f = new R12Fixture();
        await f.InitializeAsync();
        await R13OpenFullscreenAsync(f);
        Assert.True(await f.Window.OpenFolderAsync(f.OtherDir, R13Ct));
        Assert.Null(f.Window.FullscreenWindow);
        Assert.Null(f.Session.Selection.Path);
        Assert.True(f.Window.FindControl<Grid>("PreviewPanel")!.IsVisible);
    }
}
