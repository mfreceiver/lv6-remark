using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tests.Integration;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed class NavigationTests
{
    private static readonly CompositeFormat AnnotationBadgeFormat = CompositeFormat.Parse(Strings.Browser_AnnotationBadge);
    private static readonly CompositeFormat PreviewAnnotationCountFormat = CompositeFormat.Parse(Strings.Browser_PreviewAnnotationCount);
    // 73 号提案：顶栏只有刷新、档位、视图、设置四个动作，预览开关在左栏标题行。
    private static readonly string[] BrowserTopBarActions = { "RefreshButton", "ThumbnailSize", "ViewToggle", "SettingsToggle" };

    [AvaloniaFact]
    public void EditorRoutesOnlyControlLeftAndRightWhenCanvasHasFocus()
    {
        var window = new EditorWindow();
        var requests = new List<NavigationReason>();
        Func<string?, NavigationReason, CancellationToken, Task<SwitchResult>> gate = (_, reason, _) =>
        {
            requests.Add(reason);
            return Task.FromResult(SwitchResult.Stayed);
        };
        window.ConfigureNavigation((reason, path) => gate(path, reason, TestContext.Current.CancellationToken));
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var statusBar = window.FindControl<Border>("NavigationStatusBar")!;
            Assert.True(statusBar.IsEffectivelyVisible);
            Assert.IsType<TextBlock>(window.FindControl<TextBlock>("ImageStatus"));
            Assert.IsType<Button>(window.FindControl<Button>("StatusZoomButton"));
            Assert.Null(window.FindControl<Button>("PreviousImage"));
            Assert.Null(window.FindControl<Button>("NextImage"));
            var view = Assert.IsType<EditorView>(window.FindControl<EditorView>("EditorViewControl"));
            window.FocusCanvas();
            Assert.Same(view, window.FocusManager?.GetFocusedElement());
            window.SetNavigationAvailability(previous: false, next: true);

            Assert.True(RaiseKey(view, Key.Right, KeyModifiers.Control));
            Assert.True(RaiseKey(view, Key.Left, KeyModifiers.Control));
            Assert.False(RaiseKey(view, Key.Up, KeyModifiers.Control));
            Assert.False(RaiseKey(view, Key.O, KeyModifiers.Control | KeyModifiers.Shift));
            RaiseKey(view, Key.Left, KeyModifiers.None);
            RaiseKey(view, Key.Right, KeyModifiers.Shift);
            Assert.Equal([NavigationReason.Next], requests);

            window.SetNavigationAvailability(previous: true, next: true);
            RaiseKey(view, Key.Left, KeyModifiers.Control);
            Assert.Equal([NavigationReason.Next, NavigationReason.Previous], requests);

            var model = Assert.IsType<MainViewModel>(window.DataContext);
            model.IsModalOpen = true;
            RaiseKey(view, Key.Right, KeyModifiers.Control);
            Assert.Equal(2, requests.Count);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public async Task EditorFileDropDispatchesOnceWithoutLoadingThroughTheLegacyHandler()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("拖入 图片.png");
        var window = new EditorWindow();
        var requests = new List<(NavigationReason, string?)>();
        window.ConfigureNavigation((reason, target) =>
        {
            requests.Add((reason, target));
            return Task.CompletedTask;
        });
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var view = Assert.IsType<EditorView>(window.FindControl<EditorView>("EditorViewControl"));
            using var storageFile = await window.StorageProvider.TryGetFileFromPathAsync(path);
            Assert.NotNull(storageFile);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(storageFile));

            var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, view,
                new Point(30, 30), KeyModifiers.None);
            view.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);

            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, view,
                new Point(30, 30), KeyModifiers.None);
            view.RaiseEvent(drop);
            Assert.True(drop.Handled);
            Assert.Equal([(NavigationReason.Drop, path)], requests);
            Assert.False(Assert.IsType<MainViewModel>(window.DataContext).HasPreviewImage);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public async Task EditorCloseDispatchesOnceAndRemainsOpenAfterGateStays()
    {
        var window = new EditorWindow();
        var allowLeave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        window.ConfigureNavigation((reason, path) =>
        {
            Assert.Equal(NavigationReason.CloseEditor, reason);
            Assert.Null(path);
            requests++;
            return allowLeave.Task;
        });
        try
        {
            window.Show();
            window.Close();
            window.Close();

            Assert.True(window.IsVisible);
            Assert.Equal(1, requests);

            allowLeave.SetResult();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(window.IsVisible);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public async Task BrowserRendersVirtualizedTilesAndDispatchesEditForSelectedPath()
    {
        using var files = new BrowserTestFiles();
        using var bitmap = new SKBitmap(40, 20);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string first = files.Add("a.png", data.ToArray());
        var png = data.ToArray();
        for (int i = 0; i < 80; i++)
        {
            files.Add($"image-{i:D2}.png", png);
        }

        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        var calls = new List<string>();
        window.EditRequested = (path, dropped) =>
        {
            Assert.False(dropped);
            calls.Add(path);
            return Task.CompletedTask;
        };
        try
        {
            window.Show();
            var ct = TestContext.Current.CancellationToken;
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var grid = Assert.IsType<ListBox>(window.FindControl<ListBox>("ThumbnailRows"));
            var preview = Assert.IsType<Image>(window.FindControl<Image>("PreviewImage"));
            Assert.Null(window.FindControl<Button>("EditButton"));
            grid.Focus();

            Assert.True(RaiseKey(grid, Key.Right, KeyModifiers.None));
            Assert.Equal(first, session.Selection.Path);
            await WaitForAsync(() => preview.Source is not null &&
                grid.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null), ct);
            var tiles = grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().ToArray();
            Assert.InRange(tiles.Length, 1, 80);
            var tile = tiles[1];
            var tilePosition = tile.TranslatePoint(new Point(8, 8), window)!.Value;
            window.MouseDown(tilePosition, MouseButton.Right);
            window.MouseUp(tilePosition, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            var tileMenu = Assert.IsType<ContextMenu>(tile.ContextMenu);
            Assert.True(tileMenu.IsOpen);
            Assert.Equal("在资源管理器中显示", Assert.IsType<MenuItem>(tileMenu.Items[2]).Header);
            tileMenu.Close();

            var gridSurface = Assert.IsType<Grid>(grid.Parent);
            var blankPosition = gridSurface.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(blankPosition, MouseButton.Right);
            window.MouseUp(blankPosition, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            var blankMenu = Assert.IsType<ContextMenu>(gridSurface.ContextMenu);
            Assert.True(blankMenu.IsOpen);
            Assert.Equal("排序", Assert.IsType<MenuItem>(blankMenu.Items[2]).Header);
            blankMenu.Close();
            grid.Focus();
            Assert.True(RaiseKey(grid, Key.Left, KeyModifiers.None));
            Assert.Equal(first, session.Selection.Path);
            Assert.Null(session.Active);
            Assert.True(RaiseKey(grid, Key.Enter, KeyModifiers.None));
            Assert.False(RaiseKey(grid, Key.E, KeyModifiers.None));
            Assert.Equal([first], calls);

            var stage = Assert.IsType<Border>(window.FindControl<Border>("PreviewStage"));
            stage.Focus();
            Assert.False(RaiseKey(stage, Key.Enter, KeyModifiers.None));

            Assert.False(RaiseKey(grid, Key.O, KeyModifiers.Control | KeyModifiers.Shift));
            Assert.DoesNotContain(blankMenu.Items.OfType<MenuItem>(), item =>
                item.InputGesture == new KeyGesture(Key.O, KeyModifiers.Control | KeyModifiers.Shift));
            Assert.Equal(first, session.Selection.Path);

            var firstTile = grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                .Single(item => AutomationProperties.GetName(item) == Path.GetFileName(first));
            var firstTilePosition = firstTile.TranslatePoint(new Point(8, 8), window)!.Value;
            window.MouseDown(firstTilePosition, MouseButton.Left);
            window.MouseUp(firstTilePosition, MouseButton.Left);
            window.MouseDown(firstTilePosition, MouseButton.Left);
            window.MouseUp(firstTilePosition, MouseButton.Left);
            Assert.Equal([first, first], calls);

            // 73 号提案：预览迁到左栏底部，缩放条随左栏有效宽换行；240 是仍保持单行的最小左栏宽。
            var zoomBar = window.FindControl<Border>("PreviewZoomBar")!;
            var directoryColumn = window.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];
            directoryColumn.Width = new GridLength(240);
            await WaitForAsync(() => zoomBar.Bounds.Width == 240, ct);
            var zoom = window.FindControl<TextBlock>("ZoomLabel")!;
            Assert.Equal(TextAlignment.Center, zoom.TextAlignment);
            var zoomRow = window.FindControl<StackPanel>("PreviewZoomControls")!;
            Assert.Equal(Orientation.Horizontal, zoomRow.Orientation);
            var fit = window.FindControl<RadioButton>("PreviewFit")!;
            var actual = window.FindControl<RadioButton>("PreviewActual")!;
            Assert.True(fit.IsChecked);
            Assert.False(actual.IsChecked);
            Assert.True(zoomRow.Bounds.Width <= zoomBar.Bounds.Width);
            var fitBounds = fit.TranslatePoint(default, zoomRow)!.Value;
            var actualBounds = actual.TranslatePoint(default, zoomRow)!.Value;
            Assert.True(actualBounds.X < fitBounds.X);
            Assert.Equal(fitBounds.Y, actualBounds.Y);
            var bar = Assert.IsType<Border>(zoomRow.Parent);
            double top = fit.TranslatePoint(default, bar)!.Value.Y;
            foreach (var control in zoomRow.GetVisualDescendants().OfType<Button>().Cast<Control>().Concat([actual, fit]))
            {
                Assert.Equal(24, control.Bounds.Height);
                Assert.Equal(top, control.TranslatePoint(default, bar)!.Value.Y);
            }
            Assert.True(top >= bar.BorderThickness.Top);
            Assert.True(top + 24 <= bar.Bounds.Height - bar.BorderThickness.Bottom);

            // 左栏收到最小宽 128（< 240，规格 §3）：缩放条换成纵向两行，步进器在上、单选组在下，两组都不越出条。
            directoryColumn.Width = new GridLength(WindowGroupSettings.MinDirectoryWidth);
            await WaitForAsync(() => zoomRow.Orientation == Orientation.Vertical, ct);
            var stepper = Assert.IsType<Border>(zoomRow.Children[0]);
            var modes = Assert.IsType<StackPanel>(zoomRow.Children[1]);
            await WaitForAsync(() => stepper.Bounds.Height > 0 && modes.Bounds.Height > 0, ct);
            var stepperInBar = stepper.TranslatePoint(default, bar)!.Value;
            var modesInBar = modes.TranslatePoint(default, bar)!.Value;
            Assert.True(stepperInBar.Y < modesInBar.Y, $"Expected stepper above modes, got {stepperInBar} / {modesInBar}.");
            Assert.True(stepperInBar.X >= -0.5 && modesInBar.X >= -0.5);
            Assert.True(stepperInBar.X + stepper.Bounds.Width <= bar.Bounds.Width - bar.BorderThickness.Right + 0.5);
            Assert.True(modesInBar.X + modes.Bounds.Width <= bar.Bounds.Width - bar.BorderThickness.Right + 0.5);
            Assert.True(modesInBar.Y + modes.Bounds.Height <= bar.Bounds.Height - bar.BorderThickness.Bottom + 0.5);
            Assert.Same(fit.Parent, modes);
            Assert.Same(actual.Parent, modes);

            directoryColumn.Width = new GridLength(240);
            await WaitForAsync(() => zoomRow.Orientation == Orientation.Horizontal, ct);
            actual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(actual.IsChecked);
            Assert.False(fit.IsChecked);
            Assert.Equal("100%", zoom.Text);

            // D167：预览折叠时没有可缩放的对象，Ctrl+1 / Ctrl+0 不生效也不吞键；重新展开后恢复。
            var rows = window.FindControl<ListBox>("ThumbnailRows")!;
            window.FindControl<Button>("PreviewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !window.IsPreviewExpandedForTest, ct);
            Assert.False(RaiseKey(rows, Key.D1, KeyModifiers.Control));
            Assert.False(RaiseKey(rows, Key.NumPad0, KeyModifiers.Control));
            Assert.True(actual.IsChecked);
            Assert.False(fit.IsChecked);
            window.FindControl<Button>("PreviewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => window.IsPreviewExpandedForTest, ct);
            Assert.True(RaiseKey(rows, Key.D0, KeyModifiers.Control));
            Assert.True(fit.IsChecked);
            Assert.False(actual.IsChecked);
            Assert.True(RaiseKey(rows, Key.NumPad1, KeyModifiers.Control));
            Assert.True(actual.IsChecked);
            Assert.False(fit.IsChecked);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserPlacesActionsInTopBarAndFeedsSelectionStatusWithoutPreviewHeader()
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string project = files.Add("标注样图.ftif", ProjectRecoveryTests.CreateProject(ct, width: 48));
        using var bitmap = new SKBitmap(24, 12);
        bitmap.Erase(SKColors.SlateGray);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string plain = files.Add("普通样图.png", data.ToArray());
        foreach (var path in new[] { project, plain })
            File.SetLastWriteTime(path, new DateTime(2026, 12, 2, 11, 35, 0, DateTimeKind.Local));

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var status = window.FindControl<TextBlock>("SelectionStatus")!;
            var statusMessage = window.FindControl<TextBlock>("StatusText")!;
            var preview = window.FindControl<Grid>("PreviewPanel")!;
            var actions = window.FindControl<StackPanel>("BrowserActions")!;
            Assert.Null(window.FindControl<Control>("Breadcrumb"));
            // 73 号提案：顶栏不再有预览按钮；预览开关是左栏第 2 行的整行标题，预览头（文件名/元数据/标注数）整体删除。
            Assert.Equal(BrowserTopBarActions, actions.Children.Select(control => control.Name));
            Assert.Equal(1, Grid.GetColumn(actions));
            var previewToggle = window.FindControl<Button>("PreviewToggle")!;
            Assert.Equal(2, Grid.GetRow(previewToggle));
            Assert.Same(window.FindControl<Grid>("DirectoryPaneGrid"), previewToggle.Parent);
            Assert.Equal(Strings.Browser_PreviewTitle,
                Assert.Single(previewToggle.GetVisualDescendants().OfType<TextBlock>()).Text);
            Assert.Null(window.FindControl<Control>("PreviewHeader"));
            Assert.Null(window.FindControl<Control>("PreviewFileName"));
            Assert.Null(window.FindControl<Control>("PreviewMetadata"));
            Assert.Null(window.FindControl<Control>("PreviewKind"));
            Assert.Null(window.FindControl<Control>("NarrowPreviewToggle"));

            // 元数据无论预览展开与否都喂文件列状态栏（规格 §3）。
            window.SelectTile(project);
            await WaitForAsync(() => status.Text == "48×16 像素 · 修改时间 2026-12-02 11:35", ct);
            Assert.Equal(files.Directory, ToolTip.GetTip(statusMessage));
            Assert.Equal("2 张", statusMessage.Text);
            Assert.True(preview.IsVisible);

            previewToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !preview.IsVisible, ct);
            window.SelectTile(plain);
            await WaitForAsync(() => status.Text == "24×12 像素 · 修改时间 2026-12-02 11:35", ct);
            Assert.Equal("2 张", statusMessage.Text);
            previewToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => preview.IsVisible &&
                window.FindControl<Image>("PreviewImage")!.Source is not null, ct);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserThumbnailBadgeIdentifiesRenamedSyntheticProjectByContent()
    {
        using var files = new BrowserTestFiles();
        using var repro = new TemporaryDirectory();
        var ct = TestContext.Current.CancellationToken;
        string original = Path.Combine(repro.Root, "save-repro.ftif");
        ReproProjectBuilder.Write(original, ct);
        string project = files.Add("save-repro.tif");
        File.Copy(original, project, overwrite: true);

        using var ordinary = new MemoryStream();
        var pixels = new PixelBuffer(2, 2, PixelLayout.Rgb24, new byte[12]);
        TiffEncoder.Write(ordinary, pixels, new Dpi(96, 96), new FtifWriteOptions(new FtifLimits()), ct);
        string plain = files.Add("普通图.ftif", ordinary.ToArray());
        string unknown = files.Add("未知轨迹.tif", ProjectRecoveryTests.CreateProject(ct, changeTrace: _ => "[]"));

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            // 73 号提案 §4：标注数改由缩略图右下角角标呈现，识别仍按内容而不按扩展名。
            var grid = Assert.IsType<ListBox>(window.FindControl<ListBox>("ThumbnailRows"));
            // 虚拟化未实现的图块先按 null 轮询，等它出现再取。
            BrowserWindowThumbnailTile? Tile(string path) =>
                grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                    .FirstOrDefault(item => AutomationProperties.GetName(item) == Path.GetFileName(path));
            BrowserWindowThumbnailTile projectTile = null!;
            await WaitForAsync(() => (projectTile = Tile(project)!) is not null && projectTile.IsAnnotationBadgeVisible, ct);
            Assert.Equal("17 标注", projectTile.AnnotationBadgeText);
            BrowserWindowThumbnailTile plainTile = null!;
            // 等磁贴缩略图落地后再断言无角标：角标在缩略图加载完成后才挂，磁贴刚出现时断言恒真没有意义。
            await WaitForAsync(() => (plainTile = Tile(plain)!) is not null &&
                plainTile.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null), ct);
            await Task.Delay(100, ct);
            Assert.False(plainTile.IsAnnotationBadgeVisible);
            BrowserWindowThumbnailTile unknownTile = null!;
            await WaitForAsync(() => (unknownTile = Tile(unknown)!) is not null && unknownTile.IsAnnotationBadgeVisible, ct);
            Assert.Equal(Strings.Browser_AnnotationBadgeUnknown, unknownTile.AnnotationBadgeText);
            // 同一内容仍可被后台只读探测识别：角标的数据源与详情行共用。
            Assert.Equal(17, window.ProbeAnnotationCount(project));
            Assert.Null(window.ProbeAnnotationCount(unknown));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserTileAnnotationBadgeShowsZeroAndLargeCountsWithoutTruncation()
    {
        // 73 号提案 §4：角标显示「{0} 标注」——0 也显示；大数不加千分位、不做 99+ 截断；完整短语并入磁贴 HelpText，
        // 不覆盖文件名；待出结果前角标不显示；普通图片不探测。
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        Func<string, string> emptyTrace = _ => Encoding.UTF8.GetString(PersistenceFixture.Trace(16, 16, []));
        string empty = files.Add("零标注.ftif", ProjectRecoveryTests.CreateProject(ct, changeTrace: emptyTrace));
        Func<string, string> largeTrace = _ => Encoding.UTF8.GetString(PersistenceFixture.Trace(16, 16,
            Enumerable.Range(0, 5000).Select(_ => (Annotation)new RectangleAnnotation()).ToArray()));
        string large = files.Add("五千标注.ftif", ProjectRecoveryTests.CreateProject(ct, changeTrace: largeTrace));
        using var bitmap = new SKBitmap(24, 12);
        bitmap.Erase(SKColors.SlateGray);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string plain = files.Add("普通样图.png", data.ToArray());

        int foreign = 0;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        // 探测桩包住真实探测：记录被探测文件的扩展名，确认普通图片不进入探测。
        var limits = new FtifLimits();
        var real = new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
        window.AnnotationProbeStub = (path, token) =>
        {
            if (!string.Equals(Path.GetExtension(path), ".ftif", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref foreign);
            return real.ProbeAnnotationCount(path, token);
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            BrowserWindowThumbnailTile? Tile(string path) =>
                grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                    .FirstOrDefault(item => AutomationProperties.GetName(item) == Path.GetFileName(path));
            BrowserWindowThumbnailTile emptyTile = null!, largeTile = null!, plainTile = null!;
            await WaitForAsync(() => (emptyTile = Tile(empty)!) is not null && (largeTile = Tile(large)!) is not null
                && (plainTile = Tile(plain)!) is not null, ct);
            // 磁贴已出现、探测结果未落地前角标不显示；普通图片始终不显示。
            await WaitForAsync(() => emptyTile.IsAnnotationBadgeVisible && largeTile.IsAnnotationBadgeVisible &&
                plainTile.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null), ct);
            await Task.Delay(100, ct);
            Assert.False(plainTile.IsAnnotationBadgeVisible);
            Assert.Equal("0 标注", emptyTile.AnnotationBadgeText);
            Assert.Equal("5000 标注", largeTile.AnnotationBadgeText);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, AnnotationBadgeFormat, 5000), largeTile.AnnotationBadgeText);
            // 完整短语并入 HelpText：文件名仍是第一段。
            string help = AutomationProperties.GetHelpText(largeTile) ?? "";
            Assert.StartsWith("五千标注.ftif", help);
            Assert.Contains(string.Format(CultureInfo.CurrentCulture, PreviewAnnotationCountFormat, 5000), help);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, AnnotationBadgeFormat, 0), emptyTile.AnnotationBadgeText);
            Assert.Equal(0, window.ProbeAnnotationCount(empty));
            Assert.Equal(5000, window.ProbeAnnotationCount(large));
            Assert.Equal(0, Volatile.Read(ref foreign));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserFileNodesPublishNameSelectionAndCountToAutomation()
    {
        // D167：右侧预览栏不再显示文件名，实机脚本与读屏改从文件节点读选中项——每个磁贴与详细信息行都是
        // ListItem 节点（AutomationId BrowserFileItem、名称是文件名），已发布的选中状态写在 ItemStatus 上，
        // 标注数短语与可用性说明并入 HelpText；列表容器不再把 BrowserRow 记录的 ToString 当名称暴露出去。
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string project = files.Add("标注样图.ftif", ProjectRecoveryTests.CreateProject(ct, width: 48));
        using var bitmap = new SKBitmap(24, 12);
        bitmap.Erase(SKColors.SlateGray);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string plain = files.Add("普通样图.png", data.ToArray());

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            BrowserWindowThumbnailTile? Tile(string path) =>
                grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                    .FirstOrDefault(item => AutomationProperties.GetName(item) == Path.GetFileName(path));
            BrowserWindowThumbnailTile projectTile = null!, plainTile = null!;
            await WaitForAsync(() => (projectTile = Tile(project)!) is not null && (plainTile = Tile(plain)!) is not null, ct);

            foreach (var tile in new[] { projectTile, plainTile })
            {
                Assert.Equal(Path.GetFileName(AutomationProperties.GetName(tile) == "标注样图.ftif" ? project : plain), AutomationProperties.GetName(tile));
                Assert.Equal(BrowserFileItemAutomationPeer.ItemId, AutomationProperties.GetAutomationId(tile));
                var peer = Assert.IsType<BrowserFileItemAutomationPeer>(ControlAutomationPeer.CreatePeerForElement(tile));
                Assert.Equal(AutomationControlType.ListItem, peer.GetAutomationControlType());
                Assert.Equal(AutomationProperties.GetName(tile), peer.GetName());
                Assert.True(peer.IsControlElement());
            }

            Assert.All(grid.GetVisualDescendants().OfType<ListBoxItem>(), item =>
                Assert.DoesNotContain("BrowserRow {", AutomationProperties.GetName(item) ?? ""));

            // 还没有选中项：两个节点都不带「已选择」。
            Assert.DoesNotContain(Strings.Browser_SelectionItemStatus, new[] { AutomationProperties.GetItemStatus(projectTile), AutomationProperties.GetItemStatus(plainTile) });
            window.SelectTile(project);
            await WaitForAsync(() => AutomationProperties.GetItemStatus(projectTile) == Strings.Browser_SelectionItemStatus, ct);
            Assert.DoesNotContain(Strings.Browser_SelectionItemStatus, AutomationProperties.GetItemStatus(plainTile));
            window.SelectTile(plain);
            await WaitForAsync(() => AutomationProperties.GetItemStatus(plainTile) == Strings.Browser_SelectionItemStatus, ct);
            Assert.DoesNotContain(Strings.Browser_SelectionItemStatus, AutomationProperties.GetItemStatus(projectTile));

            // HelpText 以文件名开头，角标出现后带上完整的标注数短语（角标本身是简写「1 标注」），文件名没有被覆盖。
            await WaitForAsync(() => projectTile.IsAnnotationBadgeVisible, ct);
            Assert.Equal("1 标注", projectTile.AnnotationBadgeText);
            string help = AutomationProperties.GetHelpText(projectTile) ?? "";
            Assert.Equal("标注样图.ftif\n1 个标注", help);
            Assert.DoesNotContain(Strings.Browser_SelectionItemStatus, help);

            // 详细信息行是同一套节点语义：切换视图后选中项的 ItemStatus 落在对应的行上。
            window.FindControl<Button>("ViewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            BrowserWindowDetailsRow plainRow = null!, projectRow = null!;
            await WaitForAsync(() => (plainRow = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>()
                                         .FirstOrDefault(item => AutomationProperties.GetName(item) == "普通样图.png")!) is not null &&
                                     (projectRow = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>()
                                         .FirstOrDefault(item => AutomationProperties.GetName(item) == "标注样图.ftif")!) is not null, ct);
            Assert.Equal(BrowserFileItemAutomationPeer.ItemId, AutomationProperties.GetAutomationId(plainRow));
            Assert.Equal(AutomationControlType.ListItem, Assert.IsType<BrowserFileItemAutomationPeer>(ControlAutomationPeer.CreatePeerForElement(plainRow)).GetAutomationControlType());
            await WaitForAsync(() => AutomationProperties.GetItemStatus(plainRow) == Strings.Browser_SelectionItemStatus, ct);
            Assert.DoesNotContain(Strings.Browser_SelectionItemStatus, AutomationProperties.GetItemStatus(projectRow));
            Assert.All(grid.GetVisualDescendants().OfType<ListBoxItem>(), item =>
                Assert.DoesNotContain("BrowserRow {", AutomationProperties.GetName(item) ?? ""));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserTileAnnotationProbeIsCappedAcrossTiles()
    {
        // 缩略图边长不带轨迹时后台只读探测标注数：同一时刻最多 AnnotationProbeConcurrency 个探测在读文件，
        // 其余排队；探测返回后角标落在各自的磁贴上。
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < 10; i++)
            files.Add($"探测{i:D2}.ftif", ProjectRecoveryTests.CreateProject(ct, changeTrace: _ => "[]"));
        using var hold = new ManualResetEventSlim();
        int active = 0, peak = 0, invocations = 0;
        var gate = new object();

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1400, Height = 900 };
        window.AnnotationProbeStub = (_, token) =>
        {
            lock (gate)
            {
                invocations++;
                active++;
                peak = Math.Max(peak, active);
            }
            try
            {
                hold.Wait(token);
                return 1;
            }
            finally
            {
                lock (gate)
                    active--;
            }
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            // 前 4 个探测占满名额后一直卡着：其余磁贴的探测只能排队，不能一起涌进文件读取。
            await WaitForAsync(() => Volatile.Read(ref invocations) >= 4, ct);
            await Task.Delay(300, ct);
            lock (gate)
            {
                Assert.Equal(4, invocations);
                Assert.Equal(4, active);
                Assert.Equal(4, peak);
            }

            hold.Set();
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                .Where(tile => tile.IsAnnotationBadgeVisible).Count() == Volatile.Read(ref invocations), ct);
            Assert.True(Volatile.Read(ref invocations) >= 4);
            lock (gate)
                Assert.Equal(4, peak);
            Assert.All(grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().Where(tile => tile.IsAnnotationBadgeVisible),
                tile => Assert.Equal("1 标注", tile.AnnotationBadgeText));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserTileAnnotationProbeIsCancelledWhenTheWindowCloses()
    {
        // 磁贴卸载（关窗、换目录、回收）时在途的探测要被取消：桩收到的令牌全部转为已取消，探测线程退出。
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        files.Add("探测.ftif", ProjectRecoveryTests.CreateProject(ct, changeTrace: _ => "[]"));
        using var hold = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken issued = default;

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1400, Height = 900 };
        window.AnnotationProbeStub = (_, token) =>
        {
            issued = token;
            started.TrySetResult();
            try
            {
                hold.Wait(token);
                return 1;
            }
            finally
            {
                finished.TrySetResult();
            }
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(issued.IsCancellationRequested);
        }
        finally
        {
            window.Close();
        }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(issued.IsCancellationRequested);
    }

    [AvaloniaFact]
    public async Task BrowserTileAnnotationBadgeIgnoresLateResultAfterTheFolderChanges()
    {
        // 73 号提案 §4：迟到结果只在磁贴仍显示同一路径时落地。换目录后旧磁贴的探测结果到达，不得落到新目录的磁贴上。
        using var files = new BrowserTestFiles();
        using var next = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        files.Add("甲.ftif", ProjectRecoveryTests.CreateProject(ct, changeTrace: _ => "[]"));
        using var bitmap = new SKBitmap(24, 12);
        bitmap.Erase(SKColors.SlateGray);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string plain = next.Add("乙.png", data.ToArray());
        using var hold = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1400, Height = 900 };
        window.AnnotationProbeStub = (_, _) =>
        {
            started.TrySetResult();
            hold.Wait(CancellationToken.None);
            finished.TrySetResult();
            return 1;
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            BrowserWindowThumbnailTile? Tile(string name) =>
                grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                    .FirstOrDefault(item => AutomationProperties.GetName(item) == name);
            var stale = Tile("甲.ftif");
            Assert.NotNull(stale);
            Assert.False(stale.IsAnnotationBadgeVisible);

            // 第一个目录的探测仍在途时切到第二个目录；随后才放行旧结果。
            Assert.True(await window.OpenFolderAsync(next.Directory, ct));
            hold.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Task.Delay(200, ct);
            Dispatcher.UIThread.RunJobs();

            // 迟到结果既不落回已卸载的旧磁贴，也不落到新目录的磁贴上。
            Assert.False(stale.IsAnnotationBadgeVisible);
            Assert.DoesNotContain(Strings.Browser_PreviewAnnotationCount, AutomationProperties.GetHelpText(stale) ?? "");
            var tiles = grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().ToList();
            var tile = Assert.Single(tiles, item => AutomationProperties.GetName(item) == "乙.png");
            Assert.False(tile.IsAnnotationBadgeVisible);
            Assert.All(tiles, item => Assert.False(item.IsAnnotationBadgeVisible));
        }
        finally
        {
            hold.Set();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DirectoryTreeAndGridHideItemsWithHiddenAttribute()
    {
        using var files = new BrowserTestFiles();
        string visible = files.Add("可见.png");
        string hidden = files.Add(OperatingSystem.IsWindows() ? "隐藏.png" : ".隐藏.png");
        string visibleChild = Path.GetDirectoryName(files.Add("可见子目录/图片.png"))!;
        string hiddenChild = Path.GetDirectoryName(files.Add(OperatingSystem.IsWindows()
            ? "系统隐藏子目录/图片.png" : ".系统隐藏子目录/图片.png"))!;
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
            File.SetAttributes(hiddenChild, File.GetAttributes(hiddenChild) | FileAttributes.Hidden | FileAttributes.System);
        }
        Assert.True(File.GetAttributes(hidden).HasFlag(FileAttributes.Hidden));
        Assert.True(File.GetAttributes(hiddenChild).HasFlag(FileAttributes.Hidden));

        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, new TestDriveProvider(new BrowserDrive(files.Directory, "")));
        try
        {
            window.Show();
            var ct = TestContext.Current.CancellationToken;
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            Assert.Equal([visible], session.Folder.SortedPaths);

            var tree = window.FindControl<DirectoryTree>("Folders")!;
            await WaitForAsync(() => tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == files.Directory, ct);
            var drive = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
            drive.IsExpanded = true;
            await drive.LoadChildrenAsync();
            Assert.Equal(visibleChild, Assert.Single(drive.Children.OfType<DirectoryTreeItem>()).DirectoryPath);

            await tree.ShowLocationAsync(hiddenChild);
            Assert.Null(tree.SelectedItem);
            Assert.Equal(visibleChild, Assert.Single(drive.Children.OfType<DirectoryTreeItem>()).DirectoryPath);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserSettingsUsesTheRightSidebarAndRestoresPreview()
    {
        var window = new BrowserWindow { Width = 960 };
        using var model = new MainViewModel();
        var panel = new Lv6.Remark.Presentation.Settings.SettingsPanel { DataContext = model };
        window.ConfigureSettings(panel, model);
        try
        {
            window.Show();
            var settings = window.FindControl<Border>("SettingsPanel")!;
            var settingsToggle = window.FindControl<Button>("SettingsToggle")!;
            var previewToggle = window.FindControl<Button>("PreviewToggle")!;
            var preview = window.FindControl<Grid>("PreviewPanel")!;
            Assert.False(settings.IsVisible);
            Assert.True(preview.IsVisible);

            settingsToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => settings.Bounds.Width == 252, TestContext.Current.CancellationToken);
            // 73 号提案：设置独占右栏，开合不再收起预览或禁用预览开关。
            Assert.True(settings.IsVisible);
            Assert.True(preview.IsVisible);
            Assert.True(previewToggle.IsVisible);
            Assert.True(previewToggle.IsEnabled);

            Assert.Same(panel, settings.Child);
            var system = panel.FindControl<RadioButton>("SystemTheme")!;
            var light = panel.FindControl<RadioButton>("LightTheme")!;
            var dark = panel.FindControl<RadioButton>("DarkTheme")!;
            Assert.True(system.IsChecked);
            light.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(light.IsChecked);
            Assert.False(model.Options.UseSystemTheme);
            dark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dark.IsChecked);
            system.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(model.Options.UseSystemTheme);
            Assert.NotEmpty(panel.FindControl<TextBlock>("AboutDetails")!.Text!);
            Assert.Single(panel.GetVisualDescendants().OfType<Button>(),
                button => Equals(Strings.OptionsPanel_Close, ToolTip.GetTip(button)))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !settings.IsVisible, TestContext.Current.CancellationToken);
            Assert.True(preview.IsVisible);
            Assert.True(previewToggle.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ComputerRootEnumeratesLabeledDrivesOnExpand()
    {
        using var first = new BrowserTestFiles();
        using var second = new BrowserTestFiles();
        var drives = new TestDriveProvider(new BrowserDrive(second.Directory, "资料"),
            new BrowserDrive(first.Directory, ""));
        var window = new BrowserWindow(new ImageSessionService(), null, drives);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            var computer = RootNode(tree);
            // 根与驱动器的名称（自动化名）落在已实现的行容器上（D119）。
            Assert.Equal(Strings.Browser_Computer, AutomationProperties.GetName(await RowAsync(tree, computer, ct)));
            Assert.Null(computer.DirectoryPath);
            Assert.Null(tree.SelectedItem);
            Assert.Null(window.FindControl<Button>("ChangeRootButton"));
            Assert.Equal(0, drives.Calls);

            Assert.True(RaiseKey(await RowAsync(tree, computer, ct), Key.Enter, KeyModifiers.None));
            await WaitForAsync(() => computer.Children.OfType<DirectoryTreeItem>().Count() == 2, ct);
            Assert.Equal(1, drives.Calls);
            var nodes = computer.Children.Cast<DirectoryTreeItem>().ToArray();
            Assert.Equal(new[] { first.Directory, second.Directory }.Order(ImageSessionService.PathComparer),
                nodes.Select(node => node.DirectoryPath));
            Assert.Equal(first.Directory, AutomationProperties.GetName(
                await RowAsync(tree, nodes.Single(node => node.DirectoryPath == first.Directory), ct)));
            Assert.Equal(string.Format(Strings.Browser_DriveLabelFormat, "资料", second.Directory),
                AutomationProperties.GetName(await RowAsync(
                    tree, nodes.Single(node => node.DirectoryPath == second.Directory), ct)));
            Assert.All(nodes, node =>
            {
                Assert.False(node.IsExpanded);
                Assert.Empty(node.Children.OfType<DirectoryTreeItem>());
            });
        }
        finally
        {
            window.Close();
        }
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(System.Security.SecurityException))]
    public void SystemDriveEnumerationSkipsAnUnreadableDrive(Type error)
    {
        var before = new BrowserDrive("C:", "系统");
        var after = new BrowserDrive("E:", "数据");
        var drives = SystemDriveProvider.ReadDrives(new[] { before, new BrowserDrive("D:", ""), after }, drive =>
            drive.Path == "D:" ? throw (Exception)Activator.CreateInstance(error)! : drive);
        Assert.Equal([before, after], drives);
    }

    [AvaloniaFact]
    public async Task ExternalAndNewFoldersKeepTheComputerRootAndExistingBranches()
    {
        using var local = new BrowserTestFiles();
        using var external = new BrowserTestFiles();
        using var unknown = new BrowserTestFiles();
        string known = Path.GetDirectoryName(local.Add("existing/image.png"))!;
        string first = Path.GetDirectoryName(external.Add("first/image.png"))!;
        string second = Path.GetDirectoryName(external.Add("second/image.png"))!;
        var drives = new TestDriveProvider(new BrowserDrive(local.Directory, ""))
        {
            LocationDrive = new BrowserDrive(external.Directory, "")
        };
        var tree = new DirectoryTree();
        tree.SetDriveProvider(drives);
        var window = new Window { Content = tree };
        try
        {
            window.Show();
            await tree.ShowLocationAsync(known);
            var computer = RootNode(tree);
            var localDrive = Assert.IsType<DirectoryTreeItem>(Assert.Single(computer.Children));
            var knownNode = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);

            await tree.ShowLocationAsync(first);
            Assert.Equal(first, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
            var externalRoot = Assert.Single(computer.Children.OfType<DirectoryTreeItem>(), node => node.DirectoryPath == external.Directory);
            await tree.ShowLocationAsync(second);
            Assert.Equal(second, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);

            await tree.ShowLocationAsync(unknown.Directory);
            Assert.Null(tree.SelectedItem);
            string added = Directory.CreateDirectory(Path.Combine(local.Directory, "new")).FullName;
            await tree.ShowLocationAsync(added);
            Assert.Equal(added, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
            await tree.ShowLocationAsync(known);
            Assert.Same(knownNode, tree.SelectedItem);
            Assert.Same(computer, RootNode(tree));
            Assert.Contains(localDrive, computer.Children);
            Assert.Contains(externalRoot, computer.Children);
            Assert.Equal(1, drives.Calls);
        }
        finally
        {
            tree.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EmptyDirectoryRefreshRestoresFocusToTheComputerNode()
    {
        using var files = new BrowserTestFiles();
        var window = new BrowserWindow(new ImageSessionService(), null, new TestDriveProvider(new BrowserDrive(files.Directory, "")));
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            var original = RootNode(tree);
            var originalRow = await RowAsync(tree, original, ct);
            Assert.True(originalRow.Focus());
            Assert.True(RaiseKey(originalRow, Key.F5, KeyModifiers.None));
            var refreshed = RootNode(tree);
            Assert.NotSame(original, refreshed);
            await WaitForAsync(() => ReferenceEquals(refreshed, FocusedItem(tree, window)), ct);
            Assert.True(RaiseKey(await RowAsync(tree, refreshed, ct), Key.Right, KeyModifiers.None));
            Assert.True(refreshed.IsExpanded);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DirectoryTreeRetriesUnreadableNodeOnExpandAndLoadsAllBatches()
    {
        using var files = new BrowserTestFiles();
        var path = Path.Combine(files.Directory, "temporarily-missing");
        var ct = TestContext.Current.CancellationToken;
        var tree = new DirectoryTree();
        tree.SetDriveProvider(new TestDriveProvider(new BrowserDrive(path, "")));
        var window = new Window { Content = tree };
        try
        {
            window.Show();
            await tree.ShowLocationAsync(path);
            var computer = RootNode(tree);
            var root = Assert.IsType<DirectoryTreeItem>(Assert.Single(computer.Children));
            await root.LoadChildrenAsync();
            var unreadable = Assert.IsType<DirectoryTreePlaceholder>(Assert.Single(root.Children));
            Assert.Equal(Lv6.Remark.Localization.Strings.Browser_DirectoryUnreadable, unreadable.Text);
            // 展开该行：重新读取仍失败，占位行照样呈现为「无法读取」。
            root.IsExpanded = true;
            await root.LoadChildrenAsync();
            unreadable = Assert.IsType<DirectoryTreePlaceholder>(Assert.Single(root.Children));
            Assert.Equal(Lv6.Remark.Localization.Strings.Browser_DirectoryUnreadable, unreadable.Text);
            Assert.Equal(unreadable.Text, HeaderText(await RowAsync(tree, unreadable, ct)));
            for (int i = 0; i < 130; i++)
                Directory.CreateDirectory(Path.Combine(path, $"folder-{i:D3}"));

            root.IsExpanded = false;
            root.IsExpanded = true;
            await WaitForAsync(() => root.Children.Count == 130, ct);
            Assert.Equal(Enumerable.Range(0, 130).Select(i => $"folder-{i:D3}"),
                root.Children.Cast<DirectoryTreeItem>().Select(item => Path.GetFileName(item.DirectoryPath)));
        }
        finally
        {
            tree.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserRendersSortedDirectoriesAndClickChangesFolderWithoutMovingRoot()
    {
        using var files = new BrowserTestFiles();
        files.Add("图像.png");
        files.Add("乙/only.png");
        string childImage = files.Add("A/one.png");
        files.Add("A/子目录/two.png");
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, new TestDriveProvider(new BrowserDrive(files.Directory, "")));
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var tree = Assert.IsType<DirectoryTree>(window.FindControl<DirectoryTree>("Folders"));
            var computer = RootNode(tree);
            await WaitForAsync(() => tree.SelectedItem is DirectoryTreeItem selected && IsRowSelected(tree, selected), ct);
            var root = Assert.IsType<DirectoryTreeItem>(Assert.Single(computer.Children));
            Assert.Same(root, tree.SelectedItem);
            Assert.Equal(files.Directory, root.DirectoryPath);
            root.IsExpanded = true;
            await WaitForAsync(() => root.Children.OfType<DirectoryTreeItem>().Count() == 2, ct);
            var children = root.Children.OfType<DirectoryTreeItem>().ToArray();
            Assert.Equal(["A", "乙"], children.Select(item => Path.GetFileName(item.DirectoryPath)));
            Assert.False(children[0].IsExpanded);
            Assert.Empty(children[0].Children.OfType<DirectoryTreeItem>());

            // 行容器由虚拟面板按视口生成；表头与容器模型时代逐项相同（D119）。
            var row = await RowAsync(tree, children[0], ct);
            var header = Assert.IsType<Grid>(HeaderVisual(row));
            await WaitForAsync(() => header.Bounds.Width > 0, ct);
            Assert.Same(children[0], tree.ItemOf(row));
            Assert.Contains(row, tree.GetVisualDescendants());
            var position = header.TranslatePoint(new Point(8, header.Bounds.Height / 2), window)!.Value;
            window.MouseDown(position, MouseButton.Left);
            window.MouseUp(position, MouseButton.Left);
            await WaitForAsync(() => ReferenceEquals(tree.SelectedItem, children[0]) && IsRowSelected(tree, children[0]), ct);
            Assert.Equal(children[0].DirectoryPath, session.Folder.Directory);
            Assert.Equal([childImage], session.Folder.SortedPaths);
            Assert.Same(computer, RootNode(tree));
            Assert.Same(root, Assert.Single(computer.Children));
            Assert.Same(children[0], FocusedItem(tree, window));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserDirectoryArrowsMoveFocusAndEnterActivatesFolder()
    {
        using var files = new BrowserTestFiles();
        files.Add("A/子目录/one.png");
        files.Add("B/two.png");
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, new TestDriveProvider(new BrowserDrive(files.Directory, "")));
        int editCalls = 0;
        window.EditRequested = (_, _) =>
        {
            editCalls++;
            return Task.CompletedTask;
        };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            var computer = RootNode(tree);
            await WaitForAsync(() => tree.SelectedItem is DirectoryTreeItem selected && IsRowSelected(tree, selected), ct);
            var root = Assert.IsType<DirectoryTreeItem>(Assert.Single(computer.Children));
            root.IsExpanded = true;
            await WaitForAsync(() => root.Children.OfType<DirectoryTreeItem>().Count() == 2, ct);
            var children = root.Children.OfType<DirectoryTreeItem>().ToArray();
            Assert.True((await RowAsync(tree, root, ct)).Focus());

            Press(Key.Down, children[0]);
            Press(Key.Down, children[1]);
            Press(Key.Up, children[0]);
            Press(Key.Right, children[0]);
            Assert.True(children[0].IsExpanded);
            await WaitForAsync(() => children[0].Children.OfType<DirectoryTreeItem>().Any(), ct);
            var grandchild = Assert.IsType<DirectoryTreeItem>(Assert.Single(children[0].Children));
            await WaitForAsync(() => tree.ContainerOf(grandchild) is Control { Bounds.Height: > 0 }, ct);
            Press(Key.Right, grandchild);
            Press(Key.Left, children[0]);
            Press(Key.Left, children[0]);
            Assert.False(children[0].IsExpanded);
            Assert.Equal(files.Directory, session.Folder.Directory);
            Assert.Same(root, tree.SelectedItem);

            Press(Key.Enter, children[0]);
            await WaitForAsync(() => ReferenceEquals(tree.SelectedItem, children[0]), ct);
            Assert.Equal(children[0].DirectoryPath, session.Folder.Directory);
            Assert.Equal(0, editCalls);

            void Press(Key key, DirectoryTreeItem expected)
            {
                var target = Assert.IsAssignableFrom<Control>(window.FocusManager?.GetFocusedElement());
                Assert.True(RaiseKey(target, key, KeyModifiers.None));
                Assert.Same(expected, FocusedItem(tree, window));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserRevealsNestedFolderAndDropLocatesItUnderTheSameComputerRoot()
    {
        using var files = new BrowserTestFiles();
        for (int i = 0; i < 40; i++)
            files.Add($"A{i:D2}/one.png");
        string file = files.Add("Z/子目录/one.png");
        string directory = Path.GetDirectoryName(file)!;
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, new TestDriveProvider(new BrowserDrive(files.Directory, "")))
        { Width = 1024, Height = 700 };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            var computer = RootNode(tree);
            Assert.True(await window.OpenFolderAsync(directory, ct));
            var scroll = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
            await WaitForAsync(() => tree.SelectedItem is DirectoryTreeItem { DirectoryPath: var selectedPath } item &&
                IsRowSelected(tree, item) && selectedPath == directory && scroll.Offset.Y > 0, ct);
            var drive = Assert.IsType<DirectoryTreeItem>(Assert.Single(computer.Children));
            var selected = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
            drive.IsExpanded = false;

            using var storageFolder = await window.StorageProvider.TryGetFolderFromPathAsync(directory);
            Assert.NotNull(storageFolder);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(storageFolder));
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, tree, new Point(30, 30), KeyModifiers.None);
            long generation = session.Folder.Generation;
            tree.RaiseEvent(drop);
            Assert.True(drop.Handled);
            await WaitForAsync(() => session.Folder.Generation > generation && drive.IsExpanded, ct);
            Assert.Same(computer, RootNode(tree));
            Assert.Same(drive, Assert.Single(computer.Children));
            Assert.Same(selected, tree.SelectedItem);
            Assert.Equal([file], session.Folder.SortedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserHoverStylesOnlyThePointedTileAndKeepsSelection(bool dark)
    {
        using var files = new BrowserTestFiles();
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        byte[] image = encoded.ToArray();
        string first = files.Add("a.png", image);
        files.Add("b.png", image);
        files.Add("c.png", image);
        files.Add("d.png", image);
        var session = new ImageSessionService();
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        // 73 号提案后预览不占横向预算；把目录栏拉到上限 640，让文件列保持每行 2 张（a、b 同行，c 换行）。
        var window = new BrowserWindow(session, null, files.DriveProvider)
        { Width = 1120, RequestedThemeVariant = theme, DisplayOptions = new(DirectoryWidth: 640) };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            // 缩略图区只列图片：没有“..”和子文件夹磁贴；按名称取磁贴，避免依赖虚拟化顺序。
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                .Count(tile => tile.Bounds.Width > 0) == 4, ct);
            Assert.All(grid.Items.OfType<BrowserRow>(), row => Assert.Equal(2, row.Paths.Count));
            BrowserWindowThumbnailTile TileByName(string name) =>
                Assert.Single(grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>(),
                    item => AutomationProperties.GetName(item) == name);
            var tiles = grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().ToArray();
            var tile = TileByName(Path.GetFileName(first));
            var sibling = TileByName("b.png");
            var row = Assert.IsType<ListBoxItem>(tile.FindAncestorOfType<ListBoxItem>());
            Assert.Same(row, sibling.FindAncestorOfType<ListBoxItem>());
            var nextTile = TileByName("c.png");
            Assert.NotSame(row, nextTile.FindAncestorOfType<ListBoxItem>());
            var firstOrigin = tile.TranslatePoint(default, grid)!.Value;
            var nextOrigin = nextTile.TranslatePoint(default, grid)!.Value;
            var rowOrigin = row.TranslatePoint(default, grid)!.Value;
            var siblingOrigin = sibling.TranslatePoint(default, grid)!.Value;
            // a、b 同一行左右相邻；c 在下一行的首列。
            Assert.Equal(rowOrigin.X, firstOrigin.X);
            Assert.Equal(firstOrigin.X + tile.Bounds.Width + 8, siblingOrigin.X);
            Assert.Equal(firstOrigin.Y, siblingOrigin.Y);
            Assert.Equal(8, nextOrigin.Y - firstOrigin.Y - tile.Bounds.Height);
            Assert.Equal(rowOrigin.X, nextOrigin.X);
            var presenter = Assert.Single(row.GetVisualChildren().OfType<ContentPresenter>());
            // 此处比较交互终态；色值的过渡由主题控制。
            foreach (var visual in tiles.SelectMany(tile => tile.GetSelfAndVisualDescendants()))
                visual.Transitions = null;
            window.MouseMove(tile.TranslatePoint(new Point(10, 10), window)!.Value);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(theme, tile.ActualThemeVariant);
            Assert.True(row.IsPointerOver);
            Assert.True(tile.IsPointerOver);
            Assert.Equal(default, presenter.BorderThickness);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.BorderBrush).Color);
            AssertTileBrush("CardBackgroundHoverBrush", tile.Background);
            var outline = Assert.Single(tile.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("thumbnail-outline"));
            var siblingOutline = Assert.Single(sibling.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("thumbnail-outline"));
            var caption = Assert.Single(tile.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("thumb-caption"));
            var captionBounds = caption.Bounds;
            // 文件名区固定两行高。
            Assert.Equal(32, captionBounds.Height);
            AssertTileBrush("BorderStrongBrush", outline.BorderBrush);
            AssertTileBrush("CardBackgroundBrush", sibling.Background);
            AssertTileBrush("BorderSubtleBrush", siblingOutline.BorderBrush);

            row.IsSelected = true;
            session.SelectInBrowser(first);
            AssertTileBrush("CardBackgroundBrush", tile.Background);
            AssertTileBrush("SelectionBackgroundHoverBrush", outline.Background);
            AssertTileBrush("SelectionBorderBrush", outline.BorderBrush);
            Assert.Equal(new Thickness(2), outline.BorderThickness);
            AssertTileBrush("TextPrimaryBrush", caption.Foreground);
            window.MouseMove(sibling.TranslatePoint(new Point(10, 10), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            AssertTileBrush("CardBackgroundBrush", tile.Background);
            AssertTileBrush("SelectionBackgroundBrush", outline.Background);
            Assert.Equal(captionBounds, caption.Bounds);
            Assert.Equal(default, presenter.BorderThickness);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color);

            void AssertTileBrush(string resource, IBrush? actual)
            {
                Assert.True(tile.TryFindResource(resource, theme, out object? expected));
                Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(expected).Color,
                    Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserReloadsThumbnailAtTheNewDpi()
    {
        using var files = new BrowserTestFiles();
        using var original = new SKBitmap(800, 400);
        original.Erase(SKColors.Blue);
        using var encoded = original.Encode(SKEncodedImageFormat.Png, 100);
        string path = files.Add("图像.png", encoded.ToArray());
        var window = new BrowserWindow(new ImageSessionService(), null, new TestDriveProvider(new BrowserDrive(files.Directory, "")))
        { Width = 1024, Height = 700, DisplayOptions = new BrowserDisplayOptions(ThumbnailSize: 2) };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            window.SelectTile(path);
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var preview = window.FindControl<Image>("PreviewImage")!;
            await WaitForAsync(() => TileImage()?.Source is Bitmap && preview.Source is Bitmap, ct);
            var previous = Assert.IsAssignableFrom<Bitmap>(TileImage()!.Source);
            int previousWidth = previous.PixelSize.Width;
            Assert.Equal(BitmapInterpolationMode.HighQuality, RenderOptions.GetBitmapInterpolationMode(TileImage()!));
            Assert.Equal(BitmapInterpolationMode.HighQuality, RenderOptions.GetBitmapInterpolationMode(preview));

            window.SetRenderScaling(1.5);
            await WaitForAsync(() => TileImage()?.Source is Bitmap bitmap && !ReferenceEquals(bitmap, previous), ct);
            var row = Assert.IsType<BrowserRow>(Assert.Single(
                grid.Items.OfType<BrowserRow>(), item => item.Paths.Contains(path)));
            var current = Assert.IsAssignableFrom<Bitmap>(TileImage()!.Source);
            Assert.Equal(BrowserViewModel.GetThumbnailEdge(row.TileWidth, 1.5), current.PixelSize.Width);
            Assert.True(current.PixelSize.Width > previousWidth);
            Assert.Equal(path, window.SelectedPath);

            Image? TileImage() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                .SelectMany(tile => tile.GetVisualDescendants().OfType<Image>()).SingleOrDefault();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserDirectorySplitterChangesThumbnailColumnCountAt1024()
    {
        using var files = new BrowserTestFiles();
        for (int i = 0; i < 4; i++)
            files.Add($"{i}.png");
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1024, Height = 700 };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, ct));
            var thumbnails = window.FindControl<ListBox>("ThumbnailRows")!;
            var splitter = window.FindControl<GridSplitter>("DirectorySplitter")!;
            await WaitForAsync(() => thumbnails.Items.Count > 0 && splitter.Bounds.Width > 0, ct);
            // 73 号提案：预览在左栏底部不再占横向预算，1024 宽的文件列从 2 张变 4 张（168 宽图块）。
            Assert.Equal(4, thumbnails.Items.OfType<BrowserRow>().First().Paths.Count);
            double originalWidth = window.FindControl<DirectoryTree>("Folders")!.Bounds.Width;

            var start = splitter.TranslatePoint(new Point(2, 20), window)!.Value;
            var line = Assert.Single(splitter.GetVisualDescendants().OfType<Border>(), item => item.Name == "SplitterLine");
            Assert.Equal(6, splitter.Bounds.Width);
            Assert.Equal(1, line.Width);
            window.MouseMove(start);
            window.UpdateLayout();
            Assert.Equal(2, line.Width);

            // 目录拖到上限 640：文件列剩 358，每行 2 张；拖回原位恢复 4 张。
            var end = start + new Vector(440, 0);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.UpdateLayout();
            Assert.Equal(2, thumbnails.Items.OfType<BrowserRow>().First().Paths.Count);
            Assert.True(window.FindControl<DirectoryTree>("Folders")!.Bounds.Width > originalWidth);
            window.MouseMove(start, RawInputModifiers.LeftMouseButton);
            window.UpdateLayout();
            Assert.Equal(4, thumbnails.Items.OfType<BrowserRow>().First().Paths.Count);
            window.MouseUp(start, MouseButton.Left);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ImportFailurePreservesVisibleDocument()
    {
        using var files = new BrowserTestFiles();
        using var bitmap = new SKBitmap(12, 8);
        bitmap.Erase(SKColors.Blue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var current = files.Add("current.png", data.ToArray());
        var broken = files.Add("broken.png", [137, 80, 78, 71, 13, 10, 26, 10]);
        var window = new EditorWindow();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var limits = new Lv6.Remark.Tiff.FtifLimits();
            var importer = new ImageImportDispatcher(new FtifCodec(limits),
                new Lv6.Remark.Core.Persistence.TraceSerializer(), limits);
            var candidate = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(current, ImportPurpose.Edit), ct));
            window.Workspace.InstallDocument(window.Model, candidate);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
            viewModel.IsDirty = true;

            await Assert.ThrowsAsync<InvalidDataException>(() => importer.OpenAsync(new(broken, ImportPurpose.Edit), ct));
            Assert.True(viewModel.IsDirty);
            Assert.Equal(current, viewModel.ImageFilePath);
            using var source = window.GetSourceBitmap();
            Assert.Equal(SKColors.Blue, source!.GetPixel(0, 0));

            window.ResetDocument();
            Assert.False(viewModel.HasPreviewImage);
            Assert.False(viewModel.IsDirty);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    // 目录树只为落入视口的行生成容器（D119）。下面几条是回归测试：定位、带修饰键的方向键、
    // 递归折叠与容器回收都不能再假设「每个节点都有容器」或「滚动过程中容器一直存在」。

    [AvaloniaFact]
    public async Task BrowserRevealsAFolderDeepInsideAnExpandedBranch()
    {
        using var files = new BrowserTestFiles();
        MakeDeepBranches(files.Directory);
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1000, Height = 500 };
        try
        {
            window.Show();
            string desired = Path.Combine(files.Directory, "b002", "a095", "d086");
            var ct = TestContext.Current.CancellationToken;
            Assert.True(await window.OpenFolderAsync(desired, ct));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            await WaitForAsync(() => tree.SelectedItem is DirectoryTreeItem { DirectoryPath: var path } && path == desired, ct);
            var selected = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);

            var row = await RealizedRowAsync(tree, selected);
            Assert.True(row.IsSelected);
            AssertHeaderInsideViewport(tree, row);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ShiftUpFromTheFirstVisibleRowMovesFocusToThePreviousSibling()
    {
        using var scene = new TreeScene();
        scene.MakeSiblings(100);
        await scene.LocateAsync(scene.PathTo("b099"));
        scene.Scroll.Offset = new Vector(0, 1008);
        await SettleAsync(scene.Tree);

        var first = VisibleRows(scene).First();
        var node = Assert.IsType<DirectoryTreeItem>(scene.Tree.ItemOf(first));
        var siblings = scene.Drive.Children.OfType<DirectoryTreeItem>().ToList();
        int index = siblings.IndexOf(node);
        Assert.True(index > 0);
        var previous = siblings[index - 1];
        // 上一行在视口之外，没有容器。
        Assert.Null(scene.Tree.ContainerOf(previous));

        Assert.True(first.Focus(NavigationMethod.Tab));
        Assert.True(RaiseKey(first, Key.Up, KeyModifiers.Shift));
        Assert.Same(previous, FocusedItem(scene.Tree, scene.Window));
        Assert.Same(previous, scene.Tree.SelectedItem);
    }

    [AvaloniaFact]
    public async Task DivideCollapsesExpandedBranchesThatAreScrolledOutOfView()
    {
        using var scene = new TreeScene();
        scene.MakeSiblings(96);
        Directory.CreateDirectory(scene.PathTo("b002", "sub", "leaf"));
        Directory.CreateDirectory(scene.PathTo("b094", "sub", "leaf"));
        await scene.LocateAsync(scene.PathTo("b002", "sub", "leaf"));
        await scene.LocateAsync(scene.PathTo("b094", "sub", "leaf"));
        scene.Scroll.Offset = default;
        await SettleAsync(scene.Tree);

        var near = ChildNode(scene.Drive, "b002");
        var far = ChildNode(scene.Drive, "b094");
        var farChild = ChildNode(far, "sub");
        Assert.True(near.IsExpanded);
        Assert.True(far.IsExpanded);
        Assert.True(farChild.IsExpanded);
        // 远端分支已滚出视口，它的行连同后代都没有容器。
        Assert.Null(scene.Tree.ContainerOf(far));
        Assert.Null(scene.Tree.ContainerOf(farChild));

        var driveRow = await RowAsync(scene.Tree, scene.Drive, TestContext.Current.CancellationToken);
        Assert.True(driveRow.Focus(NavigationMethod.Tab));
        Assert.True(RaiseKey(driveRow, Key.Divide, KeyModifiers.None));
        await SettleAsync(scene.Tree);

        Assert.False(scene.Drive.IsExpanded);
        Assert.False(near.IsExpanded);
        Assert.False(far.IsExpanded);
        Assert.False(farChild.IsExpanded);
        // 数据仍然在：重新展开远端分支时它的行照常出现（它还在视口之外，行要滚进视口才生成容器），且保持折叠。
        scene.Drive.IsExpanded = true;
        scene.Tree.ScrollIntoView(far);
        var farRow = await RowAsync(scene.Tree, far, TestContext.Current.CancellationToken);
        Assert.False(farRow.IsExpanded);
        AssertHeaderInsideViewport(scene.Tree, farRow);
    }

    [AvaloniaFact]
    public async Task RecycledNestedRowStopsListeningToTheOldNode()
    {
        using var scene = new TreeScene();
        scene.MakeSiblings(100);
        await scene.LocateAsync(scene.PathTo("b000"));
        scene.Tree.SelectedItem = scene.Drive;
        await SettleAsync(scene.Tree);

        // 当前已实现的嵌套目录行（非根节点的行）及各自的子项视图。行列表是扁平的：行不挂任何节点的子节点集合，
        // 容器只有框架给它的那一份子项视图（空的）。容器模型时代这里断言的是「每一行都挂在各自节点的子项视图上」，
        // 现在反过来：任何行都不挂在节点的子节点集合上，节点的集合通知只到达树。
        var tracked = scene.Drive.Children.OfType<DirectoryTreeItem>()
            .Select(node => (Node: node, Row: scene.Tree.ContainerOf(node) as TreeViewItem))
            .Where(entry => entry.Row is not null)
            .Select(entry => (entry.Node, Row: entry.Row!, View: Assert.IsAssignableFrom<INotifyCollectionChanged>(entry.Row!.Items)))
            .ToArray();
        Assert.NotEmpty(tracked);
        Assert.All(tracked, entry => AssertRowOwnsNoItems(entry.Row));

        // 缩小视口再滚动，让这些行被回收进池（回收的行有的留在池里，有的随即被改派给新的节点）。
        var cleared = new List<Control>();
        scene.Tree.ContainerClearing += (_, e) => cleared.Add(e.Container);
        scene.Tree.Height = 100;
        await SettleAsync(scene.Tree);
        scene.Scroll.Offset = new Vector(0, 1400);
        await SettleAsync(scene.Tree);

        var parked = tracked.Where(entry => cleared.Contains(entry.Row) && !entry.Row.IsAttachedToVisualTree())
            .Select(entry => (entry.Node, entry.Row, entry.View))
            .ToArray();
        Assert.NotEmpty(parked);
        // 留在池里的行仍然不挂任何子项：容器模型时代它带着原节点的子项视图，旧节点的集合通知正是由此到达已回收的行。
        Assert.All(parked, entry => AssertRowOwnsNoItems(entry.Row));
        Assert.All(parked, entry => Assert.Same(entry.View, entry.Row.Items));
        // 随即被改派的行只反映它的新节点。
        Assert.All(tracked.Where(entry => cleared.Contains(entry.Row) && entry.Row.IsAttachedToVisualTree()), entry =>
            Assert.Equal((scene.Tree.ItemOf(entry.Row) as DirectoryTreeItem)?.Name, DirectoryHeaderText(entry.Row)));

        // 被回收的行不再接收它原来承载的节点的集合通知。
        var (node, row, view) = parked[0];
        int forwarded = 0;
        view.CollectionChanged += (_, _) => forwarded++;
        Directory.CreateDirectory(Path.Combine(node.DirectoryPath!, "sub"));
        node.IsExpanded = true;
        await node.LoadChildrenAsync();
        await SettleAsync(scene.Tree);

        var sub = Assert.Single(node.Children.OfType<DirectoryTreeItem>(), child => child.Name == "sub");
        Assert.Equal(0, forwarded);
        // 节点确实变了，通知也确实发了出去：树（唯一监听节点集合的一方）已把新子目录的行排进列表，紧跟在原节点的行后面。
        Assert.Equal(RowIndexOf(scene.Tree, node) + 1, RowIndexOf(scene.Tree, sub));
        // 原节点此后的展开状态也不会再同步到留在池里的行上。
        Assert.True(node.IsExpanded);
        Assert.False(row.IsExpanded);
    }

    private static void AssertRowOwnsNoItems(TreeViewItem row)
    {
        Assert.Equal(0, row.ItemCount);
        Assert.Null(row.ItemsSource);
        Assert.Empty(row.Items.Cast<object?>());
    }

    private static int RowIndexOf(DirectoryTree tree, object? item) => tree.Items.Cast<object?>().ToList().IndexOf(item);

    [AvaloniaFact]
    public async Task RevealsDeepBranchesAfterLocatingThroughOtherExpandedBranches()
    {
        using var scene = new TreeScene();
        MakeDeepBranches(scene.PathTo());

        // 每次定位都穿过已经展开的别的分支，滚动的过程中祖先的行会被回收换新：目标行仍然要选中、实现并落在视口内。
        foreach (string branch in new[] { "b002", "b117", "b047", "b093", "b002", "b117" })
        {
            string path = scene.PathTo(branch, "a095", "d086");
            var leaf = await scene.LocateAsync(path);
            var row = await RealizedRowAsync(scene.Tree, leaf);
            Assert.True(row.IsSelected, path);
            AssertHeaderInsideViewport(scene.Tree, row);
        }
    }

    [AvaloniaFact]
    public async Task ShiftUpFromTheFirstVisibleRowSkipsIntoTheExpandedPreviousSibling()
    {
        using var scene = new TreeScene();
        scene.MakeSiblings(96);
        for (int i = 0; i < 20; i++)
            Directory.CreateDirectory(scene.PathTo("b030", $"c{i:D3}"));
        await scene.LocateAsync(scene.PathTo("b030", "c019"));
        var next = await scene.LocateAsync(scene.PathTo("b031"));
        var expanded = ChildNode(scene.Drive, "b030");
        var lastChild = ChildNode(expanded, "c019");

        // 把 b031 滚到视口第一行：它上面那一行（展开的 b030 的最后一项）在视口之外，没有容器。
        var first = Assert.IsType<TreeViewItem>(scene.Tree.ContainerOf(next));
        scene.Scroll.Offset = new Vector(0, scene.Scroll.Offset.Y + RowTop(scene, first));
        await SettleAsync(scene.Tree);
        first = Assert.IsType<TreeViewItem>(scene.Tree.ContainerOf(next));
        double top = RowTop(scene, first);
        Assert.True(top >= -0.001 && top < 1, $"b031 的顶端在 {top:F4}");
        Assert.Null(scene.Tree.ContainerOf(expanded));
        Assert.Null(scene.Tree.ContainerOf(lastChild));

        Assert.True(first.Focus(NavigationMethod.Tab));
        Assert.True(RaiseKey(first, Key.Up, KeyModifiers.Shift));
        await SettleAsync(scene.Tree);
        Assert.Same(lastChild, FocusedItem(scene.Tree, scene.Window));
        Assert.Same(lastChild, scene.Tree.SelectedItem);
        AssertHeaderInsideViewport(scene.Tree, await RealizedRowAsync(scene.Tree, lastChild));
    }

    [AvaloniaFact]
    public async Task ShiftDownFromTheLastVisibleRowMovesFocusToTheNextSibling()
    {
        using var scene = new TreeScene();
        scene.MakeSiblings(96);
        await scene.LocateAsync(scene.PathTo("b090"));

        // 往回滚：视口下面那一行没有容器。
        scene.Scroll.Offset = new Vector(0, 840);
        await SettleAsync(scene.Tree);
        var last = VisibleRows(scene).Last();
        var node = Assert.IsType<DirectoryTreeItem>(scene.Tree.ItemOf(last));
        var siblings = scene.Drive.Children.OfType<DirectoryTreeItem>().ToList();
        var next = siblings[siblings.IndexOf(node) + 1];
        Assert.Null(scene.Tree.ContainerOf(next));

        Assert.True(last.Focus(NavigationMethod.Tab));
        Assert.True(RaiseKey(last, Key.Down, KeyModifiers.Shift));
        await SettleAsync(scene.Tree);
        Assert.Same(next, FocusedItem(scene.Tree, scene.Window));
        Assert.Same(next, scene.Tree.SelectedItem);
        AssertHeaderInsideViewport(scene.Tree, await RealizedRowAsync(scene.Tree, next));
    }

    /// <summary>行容器顶端在目录树内容区里的纵坐标。</summary>
    private static double RowTop(TreeScene scene, Control row) =>
        row.TranslatePoint(default, scene.Scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First())!.Value.Y;

    private static void MakeDeepBranches(string drive)
    {
        for (int i = 0; i < 120; i++)
            Directory.CreateDirectory(Path.Combine(drive, $"b{i:D3}"));
        foreach (string branch in new[] { "b002", "b047", "b093", "b117" })
        {
            string path = Path.Combine(drive, branch);
            for (int i = 0; i < 100; i++)
                Directory.CreateDirectory(Path.Combine(path, $"a{i:D3}"));
            for (int i = 0; i < 90; i++)
                Directory.CreateDirectory(Path.Combine(path, "a095", $"d{i:D3}"));
        }
    }

    /// <summary>等到数据节点的行容器出现为止；容器数有限的几轮布局内就该出现，出现不了就是失败。</summary>
    internal static async Task<TreeViewItem> RealizedRowAsync(DirectoryTree tree, DirectoryTreeItem node)
    {
        for (int attempt = 0; attempt < 20 && tree.ContainerOf(node) is null; attempt++)
            await SettleAsync(tree);
        return Assert.IsType<TreeViewItem>(tree.ContainerOf(node));
    }

    /// <summary>
    /// 攥住一个还没加载过的节点的子目录读取：句柄释放之前，节点展开后一直停在「加载中」占位行。
    /// 不攥住的话，后台读取可能在这条用例看占位行之前就完成（机器负载高时常见），断言就不稳定。
    /// </summary>
    internal static IDisposable HoldChildLoad(DirectoryTreeItem node)
    {
        var gate = new ManualResetEventSlim(false);
        // 忘了释放时满 30 秒放行读取，后续断言可能因读取与取样的先后顺序而失败。
        node.BeforeReadChildren = () => gate.Wait(TimeSpan.FromSeconds(30));
        return new ChildLoadHold(node, gate);
    }

    private sealed class ChildLoadHold(DirectoryTreeItem node, ManualResetEventSlim gate) : IDisposable
    {
        public void Dispose()
        {
            node.BeforeReadChildren = null;
            gate.Set();
        }
    }

    /// <summary>跑完排队的作业并走完布局，连做几轮让滚动、实现与渲染安定下来。</summary>
    internal static async Task SettleAsync(Control control)
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            control.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        Dispatcher.UIThread.RunJobs();
        control.UpdateLayout();
    }

    /// <summary>断言行容器的表头完整落在目录树的滚动视口内（定位与键盘导航都对齐表头区域）。</summary>
    private static void AssertHeaderInsideViewport(DirectoryTree tree, TreeViewItem row)
    {
        var content = tree.GetVisualDescendants().OfType<ScrollViewer>().First()
            .GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        var header = HeaderVisual(row);
        var position = header.TranslatePoint(default, content)!.Value;
        string detail = $"表头 {position.X:F2},{position.Y:F2}–{position.X + header.Bounds.Width:F2},{position.Y + header.Bounds.Height:F2}，" +
                        $"视口 {content.Viewport.Width:F2}×{content.Viewport.Height:F2}";
        Assert.True(position.Y >= -0.001 && position.Y + header.Bounds.Height <= content.Viewport.Height + 0.001, detail);
        Assert.True(position.X >= -0.001 && position.X < content.Viewport.Width, detail);
    }

    /// <summary>目录树里当前可见的分支行（有数据节点、落在视口内），按位置自上而下。</summary>
    internal static IEnumerable<TreeViewItem> VisibleRows(TreeScene scene)
    {
        var content = scene.Scroll.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        return scene.Tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Where(row => row.IsEffectivelyVisible && scene.Tree.ItemOf(row) is DirectoryTreeItem)
            .Select(row => (Row: row, Top: row.TranslatePoint(default, content)!.Value.Y))
            .Where(entry => entry.Top >= 0 && entry.Top < content.Viewport.Height)
            .OrderBy(entry => entry.Top)
            .Select(entry => entry.Row);
    }

    private static DirectoryTreeItem ChildNode(DirectoryTreeItem parent, string name) =>
        Assert.Single(parent.Children.OfType<DirectoryTreeItem>(), node => node.Name == name);

    /// <summary>一棵放在 320×240 窗口里的目录树，数据来自临时目录下唯一的逻辑驱动器。</summary>
    internal sealed class TreeScene : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"lv6-tree-{Guid.NewGuid():N}");
        private bool _closed;

        internal TreeScene()
        {
            Directory.CreateDirectory(_root);
            var drives = new TestDriveProvider(new BrowserDrive(_root, string.Empty)) { LocationDrive = new(_root, string.Empty) };
            Tree.SetDriveProvider(drives);
            ScrollViewer.SetHorizontalScrollBarVisibility(Tree, ScrollBarVisibility.Disabled);
            Window = new Window { Width = 320, Height = 240, Content = Tree };
            Window.Show();
        }

        internal DirectoryTree Tree { get; } = new();
        internal Window Window { get; }
        internal ScrollViewer Scroll => Tree.GetVisualDescendants().OfType<ScrollViewer>().First();
        internal DirectoryTreeItem Drive =>
            Assert.Single(RootNode(Tree).Children.OfType<DirectoryTreeItem>());

        internal string PathTo(params string[] parts) => Path.Combine([_root, .. parts]);

        internal void MakeSiblings(int count)
        {
            for (int i = 0; i < count; i++)
                Directory.CreateDirectory(PathTo($"b{i:D3}"));
        }

        internal async Task<DirectoryTreeItem> LocateAsync(string path)
        {
            await Tree.ShowLocationAsync(path);
            await SettleAsync(Tree);
            var selected = Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
            Assert.Equal(path, selected.DirectoryPath);
            return selected;
        }

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            Window.Close();
            Tree.Close();
            Directory.Delete(_root, true);
        }
    }

    /// <summary>从指定的焦点元素起按路由 raising 一次 KeyDown，返回事件是否被处理（<see cref="DirectoryTreeInputTests"/> 也用它）。</summary>
    internal static bool RaiseKey(Control source, Key key, KeyModifiers modifiers)
    {
        var input = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
        source.RaiseEvent(input);
        return input.Handled;
    }

    // 目录树是数据驱动的虚拟化树（D119）：DirectoryTreeItem 只是数据节点，行容器由虚拟面板按视口生成。
    // 下列断言把容器模型时代的「节点即行」逐项换成「节点对应的已实现行」，语义不变。

    /// <summary>
    /// 树的唯一根节点（「计算机」）。行列表是扁平的，所以按「不属于任何节点的子项」找根：
    /// 容器模型时代这里是 <c>Assert.Single(tree.Items)</c>，语义同为「树只有这一个顶层项」。
    /// </summary>
    private static DirectoryTreeItem RootNode(DirectoryTree tree) =>
        Assert.IsType<DirectoryTreeItem>(Assert.Single(tree.Items.Cast<object?>(), item => item is DirectoryTreeItem { Parent: null }));

    /// <summary>取数据节点当前对应的行容器；容器随布局生成，等到它出现为止。</summary>
    private static async Task<TreeViewItem> RowAsync(DirectoryTree tree, object item, CancellationToken ct)
    {
        await WaitForAsync(() => tree.ContainerOf(item) is not null, ct);
        return Assert.IsType<TreeViewItem>(tree.ContainerOf(item));
    }

    /// <summary>数据节点的行当前是否处于选中态。</summary>
    private static bool IsRowSelected(DirectoryTree tree, DirectoryTreeItem item) =>
        tree.ContainerOf(item) is TreeViewItem { IsSelected: true };

    /// <summary>焦点所在行的数据节点；焦点不在任何行上时为 null。</summary>
    internal static DirectoryTreeItem? FocusedItem(DirectoryTree tree, Window window) =>
        window.FocusManager?.GetFocusedElement() is Visual visual &&
        visual.FindAncestorOfType<TreeViewItem>(includeSelf: true) is { } row
            ? tree.ItemOf(row) as DirectoryTreeItem : null;

    /// <summary>行容器当前呈现的表头视觉：数据模板为这一行的数据项生成的那棵树（容器模型时代就是容器的 Header）。</summary>
    internal static Control HeaderVisual(TreeViewItem row) => Assert.IsAssignableFrom<Control>(Assert.Single(
        row.GetVisualDescendants().OfType<ContentPresenter>(), presenter => ReferenceEquals(presenter.Content, row.Header)).Child);

    /// <summary>行容器当前呈现的表头文字。</summary>
    private static string? HeaderText(TreeViewItem row) => Assert.IsType<TextBlock>(HeaderVisual(row)).Text;

    /// <summary>目录行当前呈现的名称：表头（图标加名称）第二列里的文字。</summary>
    private static string? DirectoryHeaderText(TreeViewItem row) =>
        Assert.IsType<TextBlock>(Assert.IsType<Grid>(HeaderVisual(row)).Children[1]).Text;

    private sealed class TestDriveProvider(params BrowserDrive[] drives) : IDriveProvider
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public BrowserDrive? LocationDrive { get; init; }

        public BrowserDrive? GetLocationDrive(string directory) =>
            LocationDrive is { } drive &&
            !Path.GetRelativePath(drive.Path, directory).StartsWith("..", StringComparison.Ordinal)
                ? drive : null;

        public IReadOnlyList<BrowserDrive> GetDrives()
        {
            Interlocked.Increment(ref _calls);
            return drives;
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, timeout.Token);
        }
    }
}
