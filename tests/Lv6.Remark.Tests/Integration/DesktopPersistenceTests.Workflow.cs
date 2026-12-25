using System.Text;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

/// <summary>筛选结果连续标注队列与浏览批转入口（D154）：以桌面组合根验证队列生命周期、保护路径与可见范围批转。</summary>
public sealed partial class DesktopPersistenceTests
{
    private static readonly CompositeFormat WorkflowQueueProgressFormat = CompositeFormat.Parse(Strings.Workflow_QueueProgressFormat);
    private static readonly CompositeFormat WorkflowQueueHeldFormat = CompositeFormat.Parse(Strings.Workflow_QueueHeldFormat);
    private static readonly CompositeFormat WorkflowConvertVisibleFormat = CompositeFormat.Parse(Strings.Workflow_ConvertVisibleFormat);
    private static readonly CompositeFormat WorkflowConvertVisibleHintFormat = CompositeFormat.Parse(Strings.Workflow_ConvertVisibleHintFormat);

    /// <summary>按目录顺序写出三个文件，其中两个匹配筛选词「match」。</summary>
    private sealed record QueueFiles(string First, string Skipped, string Second)
    {
        public string[] Matching => [First, Second];
    }

    private static QueueFiles WriteQueueFiles(DesktopFixture app) =>
        new(app.WriteRaster("match-1.png"), app.WriteRaster("skip.png"), app.WriteRaster("match-2.png"));

    private static Task ApplyFilterAsync(DesktopFixture app, BrowserFilter filter)
    {
        app.Browser.SetFilterForTest(filter);
        Dispatcher.UIThread.RunJobs();
        return app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
    }

    /// <summary>在编辑窗按 Ctrl+←/→ 并等待命令队列清空；返回后切换已经完成或被拒绝。</summary>
    private static async Task NavigateAsync(DesktopFixture app, bool next)
    {
        Assert.True(app.Editor.Workspace.Focus());
        app.Editor.KeyPress(next ? Key.Right : Key.Left, RawInputModifiers.Control,
            next ? PhysicalKey.ArrowRight : PhysicalKey.ArrowLeft, "");
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
    }

    private static async Task OpenFromBrowserAsync(DesktopFixture app, string path)
    {
        await app.Browser.SelectTileAsync(path, edit: true);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
    }

    private static string Progress(int position, int count) =>
        string.Format(CultureInfo.CurrentCulture, WorkflowQueueProgressFormat, position, count);

    private static void AssertQueue(DesktopFixture app, int position, int count, bool previous, bool next)
    {
        Assert.True(app.Editor.IsFilterQueueVisible);
        Assert.Equal(Progress(position, count), app.Editor.FilterQueueProgressText);
        Assert.Equal(previous, app.Editor.IsQueuePreviousEnabled);
        Assert.Equal(next, app.Editor.IsQueueNextEnabled);
    }

    private static string NavigationStatus(DesktopFixture app) =>
        app.Editor.FindControl<TextBlock>("NavigationStatus")!.Text ?? string.Empty;

    [AvaloniaFact]
    public async Task D154FilterResultsOpenAsAQueueThatAdvancesAlongTheVisibleOrderWithoutWrapping()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        Assert.Equal(files.Matching, app.Browser.PublishedListingForTest.Files.Select(file => file.Path));

        await OpenFromBrowserAsync(app, files.First);

        Assert.True(app.Editor.IsVisible);
        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 1, 2, previous: false, next: true);

        await NavigateAsync(app, next: true);
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 2, 2, previous: true, next: false);

        // 队尾不循环：被筛掉的 skip.png 不在队列里，再按下一张既不跳到它也不回到队首。
        await NavigateAsync(app, next: true);
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 2, 2, previous: true, next: false);

        await NavigateAsync(app, next: false);
        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 1, 2, previous: false, next: true);

        await NavigateAsync(app, next: false);
        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 1, 2, previous: false, next: true);
    }

    [AvaloniaFact]
    public async Task D154QueueButtonsAdvanceLikeTheKeyboard()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);

        app.Editor.FindControl<Button>("QueueNextButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 2, 2, previous: true, next: false);

        app.Editor.FindControl<Button>("QueuePreviousButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 1, 2, previous: false, next: true);
    }

    [AvaloniaFact]
    public async Task D154QueueProtectsOtherSlotsBeforeSave()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        string project = Path.ChangeExtension(files.First, ".ftif");
        File.WriteAllBytes(project, ProjectRecoveryTests.CreateProject(app.Ct));
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        app.SetAnnotations(Rectangle(SKColors.Blue));
        app.Dialogs.Overwrite = SaveDecision.Cancel;
        await app.SaveWithKeyboardAsync();
        Assert.Equal(0, app.Dialogs.OverwriteCount);
        Assert.False(app.Editor.IsFilterQueueVisible);
        Assert.Equal(Strings.Workflow_QueueExitedDuplicate, NavigationStatus(app));
        Assert.True(app.Editor.Model.IsDirty);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D154QueueProtectsReservedRenameTargetEvenOnFirstOpen(bool initial)
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        string wrong = Path.ChangeExtension(files.Second, ".jpg");
        File.Copy(files.Second, wrong);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        if (initial)
        {
            var queue = Assert.IsType<FilterResultQueue>(app.Browser.CaptureFilterResultQueue(wrong));
            File.Delete(files.Second);
            await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, wrong, queue);
            Assert.False(app.Editor.IsVisible);
            Assert.Equal(Strings.Workflow_QueueExitedDuplicate, app.Browser.FindControl<TextBlock>("StatusText")!.Text);
            Assert.True(File.Exists(wrong));
            Assert.False(File.Exists(files.Second));
            return;
        }

        await OpenFromBrowserAsync(app, files.First);
        File.Delete(files.Second);
        var mismatch = new ExtensionMismatchException(wrong, ".jpg", "PNG", ".png", default, null);
        var result = await ((IDocumentSwitchHost)app.Windows).ConfirmExtensionRenameAsync(mismatch, app.Ct);
        Assert.Equal(ExtensionRenameStatus.Failed, result.Status);
        Assert.Equal(Strings.Workflow_QueueExitedDuplicate, result.Message);
        Assert.False(app.Editor.IsFilterQueueVisible);
        Assert.True(File.Exists(wrong));
        Assert.False(File.Exists(files.Second));
    }

    [AvaloniaFact]
    public async Task D154QueuedNextCannotSwitchAfterQueueExit()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        var refresh = app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null);
        var next = app.Windows.EnqueueAsync(NavigationReason.Next, null);
        app.Editor.FindControl<Button>("QueueExitButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.WhenAll(refresh, next).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.False(app.Editor.IsFilterQueueVisible);
        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
    }

    [AvaloniaFact]
    public async Task D154ExitQueueKeepsTheDocumentAndRestoresDirectoryNavigation()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        await NavigateAsync(app, next: true);
        app.SetAnnotations(Rectangle(SKColors.Blue));
        Assert.True(app.Editor.Model.IsDirty);

        app.Editor.FindControl<Button>("QueueExitButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        // 退出队列不经过切换闸门：文档、脏状态都不动，只收起进度并恢复普通目录导航。
        Assert.False(app.Editor.IsFilterQueueVisible);
        Assert.True(app.Editor.IsVisible);
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        Assert.True(app.Editor.Model.IsDirty);
        Assert.Equal(Strings.Workflow_QueueExited, NavigationStatus(app));

        // 普通目录导航包含被筛掉的文件：队尾的下一张不再是尽头（脏文档仍先经过离开提示）。
        var leaving = NavigateAsync(app, next: true);
        await app.ClickDialogAsync(Strings.Confirm_DiscardChanges, Strings.LeaveDocument_Title);
        await leaving;
        Assert.Equal(files.Skipped, app.Editor.Model.ImageFilePath);
        Assert.False(app.Editor.IsFilterQueueVisible);
    }

    [AvaloniaFact]
    public async Task D154SavingBeforeTheQueueAdvanceKeepsTheQueueAndTracksTheProjectPath()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        string project = Path.ChangeExtension(files.First, ".ftif");
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        Assert.True(app.Editor.Workspace.Focus());
        app.Editor.KeyPress(Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "");
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        // 保存升级写出 match-1.ftif 后切到下一张：仍在队列里，位置按队列计而不是按目录重排。
        Assert.True(File.Exists(project));
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        AssertQueue(app, 2, 2, previous: true, next: false);

        // 槽位已改记工程路径：上一张回到保存后的 match-1.ftif，而不是已被替换的原图。
        await NavigateAsync(app, next: false);
        Assert.Equal(project, app.Editor.Model.ImageFilePath);
        Assert.False(app.Editor.Model.IsDirty);
        AssertQueue(app, 1, 2, previous: false, next: true);
    }

    [AvaloniaFact]
    public async Task D154CancellingTheLeavePromptKeepsTheQueuePosition()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        Assert.True(app.Editor.Workspace.Focus());
        app.Editor.KeyPress(Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "");
        await app.ClickDialogAsync(Strings.Confirm_Cancel, Strings.LeaveDocument_Title);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        Assert.True(app.Editor.Model.IsDirty);
        Assert.False(File.Exists(Path.ChangeExtension(files.First, ".ftif")));
        AssertQueue(app, 1, 2, previous: false, next: true);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task D154FailedQueueAdvanceHoldsTheQueueWithoutSkipping(bool deleteTarget)
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        if (deleteTarget)
            File.Delete(files.Second);
        else
            File.WriteAllText(files.Second, "not an image");

        // 目标丢失或损坏：不推进、不跳过，状态栏点明停在哪一份并指出退出入口；重试结果相同。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var navigation = NavigateAsync(app, next: true);
            await app.ClickDialogAsync("确定");
            await navigation;
            Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
            AssertQueue(app, 1, 2, previous: false, next: true);
            string status = NavigationStatus(app);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, WorkflowQueueHeldFormat,
                Path.GetFileName(files.Second)), status);
        }

        // 坏目标留在队列里不妨碍其它操作：退出队列后按普通目录导航。
        app.Editor.FindControl<Button>("QueueExitButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.False(app.Editor.IsFilterQueueVisible);
        Assert.Equal(Strings.Workflow_QueueExited, NavigationStatus(app));
    }

    [AvaloniaFact]
    public async Task D154DirectOpenStartsWithoutAQueueAndNavigatesTheDirectoryOrder()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(files.First);

        Assert.Equal(files.First, app.Editor.Model.ImageFilePath);
        Assert.False(app.Editor.IsFilterQueueVisible);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));

        // 直接打开（命令行、管道等）不建队列：上一张／下一张沿目录顺序，包含被筛掉的文件。
        await NavigateAsync(app, next: true);
        Assert.Equal(files.Second, app.Editor.Model.ImageFilePath);
        await NavigateAsync(app, next: true);
        Assert.Equal(files.Skipped, app.Editor.Model.ImageFilePath);
        Assert.False(app.Editor.IsFilterQueueVisible);
    }

    [AvaloniaFact]
    public async Task D154ReturningToTheBrowserReleasesTheQueueAndReopeningBuildsANewOne()
    {
        await using var app = new DesktopFixture();
        var files = WriteQueueFiles(app);
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        await OpenFromBrowserAsync(app, files.First);
        AssertQueue(app, 1, 2, previous: false, next: true);

        await app.ClickReturnToBrowserAsync();
        Assert.True(app.Browser.IsVisible);
        Assert.False(app.Editor.IsFilterQueueVisible);

        await ApplyFilterAsync(app, new BrowserFilter("skip", BrowserFilterKind.All));
        Assert.Equal([files.Skipped], app.Browser.PublishedListingForTest.Files.Select(file => file.Path));
        await OpenFromBrowserAsync(app, files.Skipped);

        // 新队列按打开那一刻的可见顺序建立：单条目队列首尾都禁用。
        AssertQueue(app, 1, 1, previous: false, next: false);
        await NavigateAsync(app, next: true);
        Assert.Equal(files.Skipped, app.Editor.Model.ImageFilePath);
    }

    [AvaloniaFact]
    public async Task D154BrowserContextMenuConvertsTheVisibleFtifResultsInVisibleOrder()
    {
        await using var app = new DesktopFixture();
        string png = app.WriteRaster("a-match.png");
        string first = Path.Combine(app.Root, "b-match.ftif");
        File.WriteAllBytes(first, ProjectRecoveryTests.CreateProject(app.Ct));
        app.WriteRaster("c-match.png");
        string second = Path.Combine(app.Root, "d-match.ftif");
        File.WriteAllBytes(second, ProjectRecoveryTests.CreateProject(app.Ct));
        await app.StartAsync(null, batchDialogs: new BatchFilePicker(first));
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));
        Assert.Equal(4, app.Browser.PublishedListingForTest.Files.Count);

        Assert.True(app.Browser.CanDisplayCommittedListingForTest);
        Assert.Equal(app.Browser.Generation, app.Browser.PublishedGeneration);
        Assert.Null(app.Browser.PendingFilterForTest);
        Assert.False(app.Browser.HasPendingFilterDebounceForTest);
        var menu = BrowserEntryMenu.Create(app.Browser, png).Menu;
        var item = Assert.Single(menu.Items.OfType<MenuItem>(), candidate => candidate.Name == "ConvertVisibleMenuItem");
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));

        // 数量只数可见结果里的 FTIF，不是可见文件数。
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, WorkflowConvertVisibleFormat, 2), item.Header);
        Assert.True(item.IsEnabled);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, WorkflowConvertVisibleHintFormat, 2),
            ToolTip.GetTip(item) as string);
        Assert.Equal(ToolTip.GetTip(item) as string, AutomationProperties.GetName(item));

        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var dialog = await WaitForBatchDialogAsync(app.Browser);
        try
        {
            Assert.Equal([first, second], DialogInputPaths(dialog));

            // 浏览批转与编辑批转共用同一个任务：对话框开着时再发一次不重复打开。
            await app.Browser.ConvertVisibleFilterResultsAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Single(app.Browser.OwnedWindows.OfType<BatchConversionDialog>());
        }
        finally
        {
            dialog.Close();
        }
        await WaitUntilAsync(() => !app.Browser.OwnedWindows.OfType<BatchConversionDialog>().Any());

        // 编辑入口的列表仍从空开始，不带上浏览入口预填的路径。
        await OpenFromBrowserAsync(app, png);
        Assert.True(app.Editor.IsVisible);
        app.Editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>().Single()
            .FindControl<Button>("BatchConversionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var editorDialog = await WaitForBatchDialogAsync(app.Editor);
        try
        {
            Assert.Empty(DialogInputPaths(editorDialog));
        }
        finally
        {
            editorDialog.Close();
        }
        await WaitUntilAsync(() => !app.Editor.OwnedWindows.OfType<BatchConversionDialog>().Any());
    }

    [AvaloniaFact]
    public async Task D154ConvertVisibleIsDisabledWithoutConvertibleResultsOrWhileTheListingIsUpdating()
    {
        await using var app = new DesktopFixture();
        string png = app.WriteRaster("a-match.png");
        app.WriteRaster("b-match.png");
        await app.StartAsync(null);
        await ApplyFilterAsync(app, new BrowserFilter("match", BrowserFilterKind.All));

        Assert.True(app.Browser.CanDisplayCommittedListingForTest);
        Assert.Equal(app.Browser.Generation, app.Browser.PublishedGeneration);
        Assert.Null(app.Browser.PendingFilterForTest);
        Assert.False(app.Browser.HasPendingFilterDebounceForTest);
        var menu = BrowserEntryMenu.Create(app.Browser, png).Menu;
        var item = Assert.Single(menu.Items.OfType<MenuItem>(), candidate => candidate.Name == "ConvertVisibleMenuItem");

        // 可见结果里没有 FTIF：不显示数量，禁用并说明原因。
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(Strings.Workflow_ConvertVisible, item.Header);
        Assert.False(item.IsEnabled);
        Assert.Equal(Strings.Workflow_ConvertVisibleNone, ToolTip.GetTip(item) as string);

        // 筛选仍在防抖、投影不能代表屏幕：不拿旧结果猜测。
        app.Browser.SetFilterForTest(new BrowserFilter("zzz", BrowserFilterKind.All), immediate: false);
        Assert.True(app.Browser.HasPendingFilterDebounceForTest);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(Strings.Workflow_ConvertVisible, item.Header);
        Assert.False(item.IsEnabled);
        Assert.Equal(Strings.Workflow_ConvertVisibleUnavailable, ToolTip.GetTip(item) as string);

        // 禁用不等于静默：直接调用也在浏览状态栏说明原因，且不打开对话框。
        await app.Browser.ConvertVisibleFilterResultsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Strings.Workflow_ConvertVisibleUnavailable, app.Browser.FindControl<TextBlock>("StatusText")!.Text);
        Assert.Empty(app.Browser.OwnedWindows.OfType<BatchConversionDialog>());

        // 防抖结束、结果稳定后恢复可用。
        app.Browser.SetFilterForTest(new BrowserFilter("zzz", BrowserFilterKind.All));
        Assert.False(app.Browser.HasPendingFilterDebounceForTest);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.Equal(Strings.Workflow_ConvertVisibleNone, ToolTip.GetTip(item) as string);
    }

    private static string[] DialogInputPaths(BatchConversionDialog dialog)
    {
        var list = Assert.Single(dialog.GetVisualDescendants().OfType<ListBox>(),
            box => AutomationProperties.GetName(box) == Strings.BatchConversion_InputFiles);
        return list.Items.Cast<object>()
            .Select(row => Assert.IsType<string>(row.GetType().GetProperty("Path")!.GetValue(row)))
            .ToArray();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static async Task<BatchConversionDialog> WaitForBatchDialogAsync(Window owner)
    {
        await WaitUntilAsync(() => owner.OwnedWindows.OfType<BatchConversionDialog>().Any(dialog => dialog.IsVisible));
        return owner.OwnedWindows.OfType<BatchConversionDialog>().First(dialog => dialog.IsVisible);
    }
}
