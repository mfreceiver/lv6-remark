using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>浏览列表的排序、分组、“详细信息”视图与删除。</summary>
public sealed class BrowserDetailsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task SortMenuResortsTheFolderByEveryKeyAndDirection()
    {
        using var files = new BrowserTestFiles();
        Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        Add(files, "a.jpg", Image(40, 20, SKEncodedImageFormat.Jpeg), minute: 5, padding: 4096);
        Add(files, "c.bmp", Image(40, 20, SKEncodedImageFormat.Png), minute: 10, padding: 1024);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.SelectTile(session.Folder.Files[0].Path);
            var sortMenu = window.FindControl<MenuItem>("GridSortMenu")!;
            MenuItem Key(BrowserSortKey key) =>
                sortMenu.Items.OfType<MenuItem>().Single(item => item.Tag is string tag && tag == key.ToString());

            Assert.Equal([BrowserSortKey.FileName, BrowserSortKey.Format, BrowserSortKey.Size, BrowserSortKey.ModifiedTime],
                sortMenu.Items.OfType<MenuItem>().Where(item => item.GroupName == "SortKey").Select(item => Enum.Parse<BrowserSortKey>((string)item.Tag!)));
            Assert.Equal(["a.jpg", "b.png", "c.bmp"], Names(session));

            await ClickAsync(window, session, Key(BrowserSortKey.Size));
            Assert.Equal(["b.png", "c.bmp", "a.jpg"], Names(session));
            Assert.Equal(BrowserSortKey.Size, window.DisplayOptions.SortKey);
            Assert.False(window.DisplayOptions.SortDescending);

            await ClickAsync(window, session, window.FindControl<MenuItem>("GridSortDescending")!);
            Assert.Equal(["a.jpg", "c.bmp", "b.png"], Names(session));
            Assert.True(window.DisplayOptions.SortDescending);
            await ClickAsync(window, session, window.FindControl<MenuItem>("GridSortAscending")!);
            Assert.Equal(["b.png", "c.bmp", "a.jpg"], Names(session));

            await ClickAsync(window, session, Key(BrowserSortKey.ModifiedTime));
            Assert.Equal(["c.bmp", "a.jpg", "b.png"], Names(session));
            // 改按修改时间排序时默认新的在前，与资源管理器一致。
            Assert.True(window.DisplayOptions.SortDescending);
            await ClickAsync(window, session, Key(BrowserSortKey.Format));
            Assert.Equal(["c.bmp", "a.jpg", "b.png"], Names(session));
            Assert.False(window.DisplayOptions.SortDescending);
            await ClickAsync(window, session, window.FindControl<MenuItem>("GridSortDescending")!);
            Assert.Equal(["b.png", "a.jpg", "c.bmp"], Names(session));
            // 选中项在重排后保留。
            Assert.Equal("a.jpg", Path.GetFileName(session.Selection.Path!));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task GroupByFormatMenuAddsAHeaderRowBeforeEachFormatInBothViews()
    {
        using var files = new BrowserTestFiles();
        Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        Add(files, "a.jpg", Image(40, 20, SKEncodedImageFormat.Jpeg), minute: 5);
        Add(files, "c.bmp", Image(40, 20, SKEncodedImageFormat.Png), minute: 10);
        var session = new ImageSessionService();
        int changes = 0;
        var window = await OpenAsync(files, session);
        window.DisplayChanged += () => changes++;
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var groupItem = window.FindControl<MenuItem>("GridGroupByFormat")!;
            Assert.Equal(MenuItemToggleType.CheckBox, groupItem.ToggleType);
            Assert.False(groupItem.IsChecked);
            Assert.All(grid.Items.OfType<BrowserRow>(), row => Assert.Null(row.Group));

            groupItem.IsChecked = true;
            await ClickAsync(window, session, groupItem);
            Assert.True(window.DisplayOptions.GroupByFormat);
            Assert.Equal(1, changes);
            var rows = grid.Items.OfType<BrowserRow>().ToArray();
            Assert.Equal(["BMP", "JPG", "PNG"], rows.Where(row => row.Group is not null).Select(row => row.Group));
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i].Group is { } group)
                {
                    Assert.Empty(rows[i].Paths);
                    Assert.Equal(group, BrowserFormats.Label(rows[i + 1].Paths[0]));
                }
            }

            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserGroupHeader>()
                .Select(header => header.Format).SequenceEqual(["BMP", "JPG", "PNG"]), Ct);
            window.FindControl<Button>("ViewToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => grid.Items.OfType<BrowserRow>().Count(row => row.Group is not null) == 3 &&
                grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Count() == 3, Ct);
            // 详细信息视图里每个条目独占一行，标题行照旧。
            Assert.All(grid.Items.OfType<BrowserRow>().Where(row => row.Group is null), row => Assert.Single(row.Paths));

            groupItem.IsChecked = false;
            await ClickAsync(window, session, groupItem);
            Assert.False(window.DisplayOptions.GroupByFormat);
            Assert.All(grid.Items.OfType<BrowserRow>(), row => Assert.Null(row.Group));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DetailsHeaderSortsByClickAndLinesUpWithRowCells()
    {
        using var files = new BrowserTestFiles();
        Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        Add(files, "a.jpg", Image(40, 20, SKEncodedImageFormat.Jpeg), minute: 5, padding: 16384);
        Add(files, "c.bmp", Image(40, 20, SKEncodedImageFormat.Png), minute: 10, padding: 8192);
        files.Add("d.ftif", ProjectRecoveryTests.CreateProject(Ct, width: 96));
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session, new BrowserDisplayOptions(View: BrowserViewMode.Details));
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Count() == 4, Ct);
            window.UpdateLayout();
            var headerGrid = Assert.IsType<Grid>(window.FindControl<Border>("DetailsHeader")!.Child);
            var rowGrid = Assert.IsType<Grid>(grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().First().Child);
            double[] widths = rowGrid.ColumnDefinitions.Select(column => column.ActualWidth).ToArray();
            Assert.Equal(widths, headerGrid.ColumnDefinitions.Select(column => column.ActualWidth));
            Assert.Equal(rowGrid.Bounds.Width, headerGrid.Bounds.Width);
            Assert.Equal(rowGrid.TranslatePoint(default, window)!.Value.X,
                headerGrid.TranslatePoint(default, window)!.Value.X, 3);
            // 标注列只在目录里有 FTIF 工程时出现，并显示工程的标注数。
            Assert.Equal(6, widths.Length);
            Assert.True(headerGrid.Children.OfType<TextBlock>().Last().IsVisible);
            var ftifItem = grid.Items.OfType<BrowserRow>().Single(row => row.Paths.Any(path => Path.GetFileName(path) == "d.ftif"));
            var ftifRow = Assert.IsType<ListBoxItem>(grid.ContainerFromItem(ftifItem))
                .GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Single();
            await WaitForAsync(() => ftifRow.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "1"), Ct);
            Assert.Equal("96 × 16", ftifRow.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text)
                .Single(text => text?.Contains('×') == true));

            var cells = headerGrid.Children.OfType<Button>().ToDictionary(cell => (BrowserSortKey)cell.Tag!);
            Assert.Equal([BrowserSortKey.FileName, BrowserSortKey.Format, BrowserSortKey.Size, BrowserSortKey.ModifiedTime],
                headerGrid.Children.OfType<Button>().Select(cell => (BrowserSortKey)cell.Tag!));
            bool[] Chevrons() => headerGrid.Children.OfType<Button>()
                .Select(cell => cell.GetVisualDescendants().OfType<AppIcon>().Single().IsVisible).ToArray();

            Assert.Equal([true, false, false, false], Chevrons());
            Assert.Equal(["a.jpg", "b.png", "c.bmp", "d.ftif"], Names(session));

            await ClickAsync(window, session, cells[BrowserSortKey.Size]);
            Assert.Equal(["b.png", "d.ftif", "c.bmp", "a.jpg"], Names(session));
            Assert.False(window.DisplayOptions.SortDescending);
            Assert.Equal([false, false, true, false], Chevrons());
            // 再点同一列切换为降序。
            await ClickAsync(window, session, cells[BrowserSortKey.Size]);
            Assert.Equal(["a.jpg", "c.bmp", "d.ftif", "b.png"], Names(session));
            Assert.True(window.DisplayOptions.SortDescending);
            await ClickAsync(window, session, cells[BrowserSortKey.ModifiedTime]);
            Assert.Equal(["d.ftif", "c.bmp", "a.jpg", "b.png"], Names(session));
            Assert.Equal([false, false, false, true], Chevrons());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ViewToggleAndMenuSwitchViewsAndRememberTheChoice()
    {
        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var toggle = window.FindControl<Button>("ViewToggle")!;
            var header = window.FindControl<Border>("DetailsHeader")!;
            var watermark = window.FindControl<Image>("BrowserWatermark")!;
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(grid));
            Assert.True(window.FindControl<Button>("ThumbnailSize")!.IsVisible);
            Assert.True(watermark.IsVisible);
            Assert.DoesNotContain("details", grid.Classes);

            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Any(), Ct);
            Assert.True(window.IsDetailsView);
            Assert.Equal(BrowserViewMode.Details, window.DisplayOptions.View);
            Assert.True(header.IsVisible);
            Assert.False(window.FindControl<Button>("ThumbnailSize")!.IsVisible);
            Assert.False(watermark.IsVisible);
            Assert.Contains("details", grid.Classes);
            Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(grid));
            Assert.Empty(grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>());
            // 切回缩略图视图后列表留出表头的位置被收回，磁贴回到原来的上边距。
            var viewMenu = window.FindControl<MenuItem>("GridViewMenu")!;
            viewMenu.Items.OfType<MenuItem>().Single(item => item.Tag as string == "Thumbnails")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().Any(), Ct);
            Assert.Equal(BrowserViewMode.Thumbnails, window.DisplayOptions.View);
            Assert.False(header.IsVisible);
            Assert.Equal(new Thickness(12, 8, 4, 8), grid.Margin);
            Assert.True(watermark.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DeleteKeyMovesTheSelectedFileToTheRecycleBinAndSelectsItsNeighbor()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        string c = Add(files, "c.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 2);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().Any(), Ct);
            var tile = grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().First();
            var menu = Assert.IsType<ContextMenu>(tile.ContextMenu);
            var delete = Assert.IsType<MenuItem>(menu.Items[^1]);
            Assert.Equal(Strings.Browser_Delete, delete.Header);
            Assert.Equal(new KeyGesture(Key.Delete), delete.InputGesture);
            Assert.Contains("danger", delete.Classes);

            var recycler = new FakeRecycler(FileDeleteOutcome.Recycled, removeFile: true);
            window.Recycler = recycler;

            // 右键菜单里的“删除”走同一条流程。
            window.SelectTile(a);
            await ClickDeleteAsync(window, delete);
            await WaitForAsync(() => session.Folder.Files.Count == 2, Ct);
            Assert.Equal([a], recycler.Requests);
            Assert.False(File.Exists(a));

            // 删除结果也排队：先撤下 a 的提示，紧接着删除 b 的结果才会显示出来。
            window.Toast.Dismiss();
            await WaitForAsync(() => window.Toast.Current is null, Ct);
            window.SelectTile(b);
            grid.Focus();
            Assert.True(RaiseKey(grid, Key.Delete, KeyModifiers.None));
            await WaitForAsync(() => session.Folder.Files.Count == 1 && session.Selection.Path == c, Ct);
            Assert.Equal([a, b], recycler.Requests);
            Assert.False(File.Exists(b));
            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Browser_DeleteRecycledTitle, toast.Content.Title);
            Assert.Equal("b.png", toast.Content.Text);
            Assert.Equal(b, toast.Content.Detail);
            Assert.Equal("Icon_Delete", toast.Content.Icon);
            Assert.Equal(ToastTone.Warning, toast.Tone);
            Assert.True(toast.IsOpen);

            // 删掉最后一项时选中项落到新的末项上。
            window.SelectTile(c);
            Assert.True(RaiseKey(grid, Key.Delete, KeyModifiers.None));
            await WaitForAsync(() => session.Folder.Files.Count == 0 && session.Selection.Path is null, Ct);
            Assert.False(File.Exists(c));
            Assert.Equal([a, b, c], recycler.Requests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClickingTileMovesKeyboardFocusSoWindowDeleteKeyDeletesSelectedItem()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>().Any(), Ct);

            var recycler = new FakeRecycler(FileDeleteOutcome.Recycled, removeFile: true);
            window.Recycler = recycler;

            // 模拟点击缩略图选中：焦点必须真实落到 ThumbnailRows 上，窗口才能响应 Delete。
            await window.SelectTileAsync(a, edit: false);
            var focused = Assert.IsAssignableFrom<Control>(window.FocusManager?.GetFocusedElement());
            Assert.Same(grid, focused);
            Assert.True(RaiseKey(focused, Key.Delete, KeyModifiers.None));
            await WaitForAsync(() => session.Folder.Files.Count == 1 && session.Selection.Path == b, Ct);
            Assert.Equal([a], recycler.Requests);
            Assert.False(File.Exists(a));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PermanentDeleteNeedsConfirmationWhenTheRecycleBinIsUnavailableOrShiftIsHeld()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var recycler = new FakeRecycler(FileDeleteOutcome.Unavailable, removeFile: false);
            window.Recycler = recycler;
            var answers = new Queue<bool>();
            window.PermanentDeleteConfirmation = (_, _) => Task.FromResult(answers.Dequeue());

            window.SelectTile(b);
            answers.Enqueue(false);
            await window.DeleteEntryAsync(b);
            Assert.True(File.Exists(b));
            Assert.Equal(2, session.Folder.Files.Count);
            Assert.Null(window.Toast.Current);

            answers.Enqueue(true);
            await window.DeleteEntryAsync(b);
            Assert.False(File.Exists(b));
            Assert.Equal(["a.png"], Names(session));
            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Browser_DeletePermanentTitle, toast.Content.Title);
            Assert.Equal("b.png", toast.Content.Text);
            Assert.Equal(b, toast.Content.Detail);
            Assert.Equal(ToastTone.Error, toast.Tone);

            // Shift+Delete 跳过回收站，同样先确认。
            var recycled = new FakeRecycler(FileDeleteOutcome.Recycled, removeFile: true);
            window.Recycler = recycled;
            window.SelectTile(a);
            answers.Enqueue(true);
            grid.Focus();
            Assert.True(RaiseKey(grid, Key.Delete, KeyModifiers.Shift));
            await WaitForAsync(() => session.Folder.Files.Count == 0, Ct);
            Assert.False(File.Exists(a));
            Assert.Empty(recycled.Requests);
            Assert.Equal(Strings.Browser_DeletePermanentTitle, window.Toast.Current?.Content.Title);

            // 其他修饰键组合不触发删除。
            Assert.False(RaiseKey(grid, Key.Delete, KeyModifiers.Control));
            Assert.False(RaiseKey(grid, Key.Delete, KeyModifiers.Shift | KeyModifiers.Alt));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FailedDeleteKeepsTheFileAndExplainsWhy()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Failed, removeFile: false, error: "0x00000005");
            window.SelectTile(a);
            await window.DeleteEntryAsync(a);
            Assert.True(File.Exists(a));
            Assert.Single(session.Folder.Files);
            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Browser_DeleteFailedTitle, toast.Content.Title);
            Assert.Equal($"a.png\n0x00000005", toast.Content.Text);
            Assert.Equal(ToastTone.Error, toast.Tone);
            Assert.Equal(TimeSpan.FromSeconds(6), toast.Content.Duration);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickExportAnnouncesTheExportedFileAndKeepsTheStatusBarRecord()
    {
        using var files = new BrowserTestFiles();
        string project = files.Add("a.ftif", ProjectRecoveryTests.CreateProject(Ct));
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            await window.ExportTileAsync(project, quick: true);

            string exported = Path.ChangeExtension(project, ".tif");
            Assert.True(File.Exists(exported));
            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Toast_Exported, toast.Content.Title);
            Assert.Equal("a.tif", toast.Content.Text);
            Assert.Equal(exported, toast.Content.Detail);
            Assert.Equal(EditorIcons.Success, toast.Content.Icon);
            Assert.Equal(ToastTone.Success, toast.Tone);
            Assert.Equal(string.Format(Strings.MainViewModel_ExportedToPathFormat, exported, string.Empty),
                window.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AFileOpenInTheEditorCannotBeDeleted()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var recycler = new FakeRecycler(FileDeleteOutcome.Recycled, removeFile: true);
            window.Recycler = recycler;
            session.BeginOpen(a);
            session.Install(new SessionDocument(a, false, false, false, SessionFileStamp.Read(a)), EntryOrigin.Browser);
            Assert.Equal(a, session.Active?.Path);

            window.SelectTile(a);
            await window.DeleteEntryAsync(a);
            Assert.True(File.Exists(a));
            Assert.Empty(recycler.Requests);
            Assert.Null(window.Toast.Current);
            Assert.Equal(Strings.Browser_DeleteInUse, window.FindControl<TextBlock>("StatusText")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DeleteIsIgnoredWhileTheFolderIsLoading()
    {
        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        using var other = new BrowserTestFiles();
        Add(other, "c.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 2);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var recycler = new FakeRecycler(FileDeleteOutcome.Recycled, removeFile: true);
            window.Recycler = recycler;
            window.SelectTile(b);

            Task<bool> opening = window.OpenFolderAsync(other.Directory, Ct);
            // 重新枚举期间列表已经清空，旧选中项还留在会话里；这时按 Delete 不能删到已经看不见的文件。
            Assert.Null(grid.ItemsSource);
            grid.Focus();
            Assert.False(RaiseKey(grid, Key.Delete, KeyModifiers.None));
            await window.DeleteEntryAsync(b);

            Assert.True(await opening);
            Assert.True(File.Exists(b));
            Assert.Empty(recycler.Requests);
            Assert.Equal(["c.png"], Names(session));
            Assert.Null(window.Toast.Current);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PermanentDeleteRechecksTheFolderAndTheWindowAfterConfirmation()
    {
        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        using var other = new BrowserTestFiles();
        Add(other, "c.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 2);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Unavailable, removeFile: false);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.PermanentDeleteConfirmation = (_, _) => answer.Task;
            window.SelectTile(b);
            Task deleting = window.DeleteEntryAsync(b);

            // 确认框还没回答时用户切到了别的目录：旧目录里的文件不能再删。
            Assert.True(await window.OpenFolderAsync(other.Directory, Ct));
            answer.SetResult(true);
            await deleting;
            Assert.True(File.Exists(b));
            Assert.Equal(["c.png"], Names(session));
            Assert.Null(window.Toast.Current);

            // 确认期间窗口关闭：同样不删。
            string c = session.Folder.Files[0].Path;
            var closing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.PermanentDeleteConfirmation = (_, _) => closing.Task;
            window.SelectTile(c);
            Task pending = window.DeleteEntryAsync(c);
            window.Close();
            closing.SetResult(true);
            await pending;
            Assert.True(File.Exists(c));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PermanentDeleteRechecksTheRefreshedFolderAfterConfirmation()
    {
        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Unavailable, removeFile: false);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.PermanentDeleteConfirmation = (_, _) => answer.Task;
            window.SelectTile(b);
            Task deleting = window.DeleteEntryAsync(b);

            // 确认框还没回答时同一个目录被重新枚举（刷新）：旧确认不能落到新一代列表上。
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));
            answer.SetResult(true);
            await deleting;

            Assert.True(File.Exists(b));
            Assert.Equal(["a.png", "b.png"], Names(session));
            Assert.Null(window.Toast.Current);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PermanentDeleteRechecksAReplacedFileAfterConfirmation()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows 上确认期间文件被句柄锁住，替换本身就会失败；锁定行为由下一个用例覆盖。
            return;
        }

        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Unavailable, removeFile: false);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.PermanentDeleteConfirmation = (_, _) => answer.Task;
            window.SelectTile(b);
            Task deleting = window.DeleteEntryAsync(b);

            // 确认期间同一个路径被别的程序换成另一张图：旧确认不能删掉替换后的文件。
            File.WriteAllBytes(b, Image(41, 21, SKEncodedImageFormat.Png));
            answer.SetResult(true);
            await deleting;

            Assert.True(File.Exists(b));
            Assert.Null(window.Toast.Current);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PermanentDeleteLocksTheFileWhileWaitingForConfirmation()
    {
        if (!OperatingSystem.IsWindows())
        {
            // 句柄锁是 Windows 专属的保护；Linux 上按路径核对后删除，由上面两个用例覆盖。
            return;
        }

        using var files = new BrowserTestFiles();
        string b = Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Unavailable, removeFile: false);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool asked = false;
            window.PermanentDeleteConfirmation = (_, _) =>
            {
                asked = true;
                return answer.Task;
            };
            window.SelectTile(b);
            Task deleting = window.DeleteEntryAsync(b);
            await WaitForAsync(() => asked, Ct);

            // 确认框打开期间文件被句柄锁住（只读共享）：同名替换会失败，哪怕长度与时间戳都相同。
            Assert.NotNull(Record.Exception(() => File.WriteAllBytes(b, Image(40, 20, SKEncodedImageFormat.Png))));
            Assert.True(File.Exists(b));

            answer.SetResult(true);
            await deleting;

            Assert.False(File.Exists(b));
            Assert.Equal(Strings.Browser_DeletePermanentTitle, window.Toast.Current?.Content.Title);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QuickExportFailureReachesTheSharedToastEvenWhileHidden()
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("a.ftif", [1, 2, 3]);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            // 快速导出后用户可能已经切到编辑器：失败必须仍有一条看得见的提示。
            window.Hide();
            await window.ExportTileAsync(a, quick: true);

            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Browser_ExportFailedTitle, toast.Content.Title);
            Assert.StartsWith("a.tif\n", toast.Content.Text);
            Assert.Contains(Strings.Browser_ExportCompositeUnreadable, toast.Content.Text);
            Assert.Equal(Path.ChangeExtension(a, ".tif"), toast.Content.Detail);
            Assert.Equal(EditorIcons.Error, toast.Content.Icon);
            Assert.Equal(ToastTone.Error, toast.Tone);
            Assert.Equal(TimeSpan.FromSeconds(6), toast.Content.Duration);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ShellCancellationKeepsTheFileAndSaysSo()
    {
        using var files = new BrowserTestFiles();
        string a = Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session);
        try
        {
            window.Recycler = new FakeRecycler(FileDeleteOutcome.Cancelled, removeFile: false);
            window.SelectTile(a);
            await window.DeleteEntryAsync(a);
            Assert.True(File.Exists(a));
            Assert.Single(session.Folder.Files);
            var toast = window.Toast.Current;
            Assert.NotNull(toast);
            Assert.Equal(Strings.Browser_DeleteCancelledTitle, toast.Content.Title);
            Assert.Equal("a.png", toast.Content.Text);
            Assert.Equal(a, toast.Content.Detail);
            Assert.Equal(ToastTone.Neutral, toast.Tone);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AProjectNamedTifStillGetsTheAnnotationColumn()
    {
        using var files = new BrowserTestFiles();
        Add(files, "a.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        files.Add("b.tif", ProjectRecoveryTests.CreateProject(Ct, width: 96));
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session, new BrowserDisplayOptions(View: BrowserViewMode.Details));
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            // 工程按文件内容识别，不看后缀：改名为 .tif 的工程同样带出标注列与标注数。
            await WaitForAsync(() => window.ShowAnnotationColumn, Ct);
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>()
                .Any(row => row.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "1")), Ct);
            var headerGrid = Assert.IsType<Grid>(window.FindControl<Border>("DetailsHeader")!.Child);
            Assert.Equal(6, headerGrid.ColumnDefinitions.Count);
            // 详细信息视图不加载缩略图，状态栏不再停在“缩略图 0/2”。
            Assert.Equal(string.Empty, window.FindControl<TextBlock>("ThumbnailProgress")!.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DetailsViewScrollsSidewaysWhenTheColumnsDoNotFit()
    {
        const string longName = "门诊楼三层CT影像报告第20260101号会诊记录截图.png";
        using var files = new BrowserTestFiles();
        Add(files, longName, Image(40, 20, SKEncodedImageFormat.Png), minute: 0);
        Add(files, "b.png", Image(40, 20, SKEncodedImageFormat.Png), minute: 1);
        var session = new ImageSessionService();
        // 960 宽时左栏拉到上限（D131：主体宽的 60% = 576），文件区只剩 378，放不下详细信息的最小列宽；
        // D167 起预览在左栏底部、不再占横向空间，所以改用宽左栏制造横向溢出，再打开右栏设置面板留足 80 以上的滚动余量。
        var window = await OpenAsync(files, session, new BrowserDisplayOptions(View: BrowserViewMode.Details, DirectoryWidth: 640),
            new Size(960, 640));
        try
        {
            // 右栏打开设置面板，文件区再让出设置列的宽度：横向溢出至少 80，下面的滚动断言才有余量。
            window.FindControl<Button>("SettingsToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var clip = window.FindControl<Border>("DetailsHeaderClip")!;
            var header = window.FindControl<Border>("DetailsHeader")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Count() == 2, Ct);
            window.UpdateLayout();
            var scroll = grid.GetVisualDescendants().OfType<ScrollViewer>().First(item => item.Name == "PART_ScrollViewer");
            var row = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().First();
            double minimum = BrowserWindowDetailsRow.MinimumWidth(annotations: false);
            Assert.True(scroll.Viewport.Width < minimum);
            // 行与表头保持相同的最小宽度，列表横向滚动，表头跟着平移。
            Assert.Equal(minimum, row.Bounds.Width, 1);
            Assert.Equal(row.Bounds.Width, header.Bounds.Width, 1);
            Assert.Equal(row.Bounds.Width, scroll.Extent.Width, 1);
            // 设置列可能还在滑入动画里，等文件区稳定到足以横向溢出 80 以上。
            await WaitForAsync(() => scroll.Extent.Width - scroll.Viewport.Width >= 80, Ct);
            scroll.Offset = new Vector(80, 0);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(80, scroll.Offset.X, 1);
            Assert.Equal(-80, header.TranslatePoint(default, clip)!.Value.X, 1);

            // 文件名拿到的是名称列的宽度，超出部分以省略号收尾。
            var named = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>()
                .Single(item => item.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == longName));
            var name = named.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == longName);
            Assert.Equal(TextTrimming.CharacterEllipsis, name.TextTrimming);
            Assert.True(name.Bounds.Width > 0 && name.Bounds.Width < named.Bounds.Width);
            // 放不下时名称列先于其他列让位，文件名在名称列里以省略号收尾，而不是把别的列挤出去。
            Assert.True(name.Bounds.Width <= named.Bounds.Width * 0.5, $"{name.Bounds.Width}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DetailsResolutionColumnFitsFourDigitDimensions()
    {
        var columns = BrowserWindowDetailsRow.CreateColumns(annotations: false);
        Assert.True(columns[BrowserWindowDetailsRow.ResolutionColumn].MinWidth >= 108);

        using var files = new BrowserTestFiles();
        Add(files, "sample.jpg", Image(1600, 1000, SKEncodedImageFormat.Jpeg), minute: 0);
        var session = new ImageSessionService();
        var window = await OpenAsync(files, session, new BrowserDisplayOptions(View: BrowserViewMode.Details),
            new Size(1200, 800));
        try
        {
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await WaitForAsync(() => grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>()
                .SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>())
                .Any(text => text.Text == "1600 × 1000"), Ct);
            window.UpdateLayout();
            var resolution = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Single()
                .GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Text == "1600 × 1000");
            double columnWidth = grid.GetVisualDescendants().OfType<BrowserWindowDetailsRow>().Single()
                .Child is Grid rowGrid
                    ? rowGrid.ColumnDefinitions[BrowserWindowDetailsRow.ResolutionColumn].ActualWidth
                    : 0;
            Assert.True(columnWidth >= 108, $"resolution column width={columnWidth}");
            Assert.True(resolution.Bounds.Width >= resolution.DesiredSize.Width,
                $"bounds={resolution.Bounds.Width}, desired={resolution.DesiredSize.Width}");
        }
        finally
        {
            window.Close();
        }
    }

    private static string Add(BrowserTestFiles files, string name, byte[] image, int minute, int padding = 0)
    {
        string path = files.Add(name, padding == 0 ? image : [.. image, .. new byte[padding]]);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 10, minute, 0, DateTimeKind.Utc));
        return path;
    }

    private static byte[] Image(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    private static async Task<BrowserWindow> OpenAsync(BrowserTestFiles files, ImageSessionService session,
        BrowserDisplayOptions? options = null, Size? size = null)
    {
        var window = new BrowserWindow(session, null, files.DriveProvider)
        {
            Width = size?.Width ?? 1120,
            Height = size?.Height ?? 680
        };
        if (options is { })
            window.DisplayOptions = options;
        window.Show();
        Assert.True(await window.OpenFolderAsync(files.Directory, Ct));
        var grid = window.FindControl<ListBox>("ThumbnailRows")!;
        await WaitForAsync(() => grid.ItemCount > 0, Ct);
        return window;
    }

    private static string[] Names(ImageSessionService session) =>
        session.Folder.Files.Select(file => Path.GetFileName(file.Path)).ToArray();

    private static Task ClickDeleteAsync(BrowserWindow window, MenuItem delete)
    {
        delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return WaitForAsync(() => window.Recycler is FakeRecycler { Requests.Count: > 0 }, Ct);
    }

    /// <summary>点一个菜单项或表头，等目录按新顺序重新枚举完成。</summary>
    private static async Task ClickAsync(BrowserWindow window, ImageSessionService session, Control item)
    {
        long generation = session.Folder.Generation;
        item.RaiseEvent(item is MenuItem ? new RoutedEventArgs(MenuItem.ClickEvent) : new RoutedEventArgs(Button.ClickEvent));
        await WaitForAsync(() => session.Folder.Generation > generation, Ct);
    }

    private static bool RaiseKey(Control source, Key key, KeyModifiers modifiers)
    {
        var input = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
        source.RaiseEvent(input);
        return input.Handled;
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

    private sealed class FakeRecycler(FileDeleteOutcome outcome, bool removeFile, string? error = null) : IFileRecycler
    {
        public List<string> Requests { get; } = [];

        public FileDeleteResult SendToRecycleBin(string path)
        {
            Requests.Add(path);
            if (removeFile)
                File.Delete(path);
            return outcome == FileDeleteOutcome.Failed ? FileDeleteResult.Failed(error ?? "0xDEAD") : new FileDeleteResult(outcome);
        }
    }
}
