using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using System.Text;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed partial class EditorInteractionTests
{
    [AvaloniaTheory]
    [InlineData(1120, 680)]
    [InlineData(780, 460)]
    public void ToastStaysAboveShortcutHints(double width, double height)
    {
        using var editor = new EditorFixture();
        editor.Window.Width = width;
        editor.Window.Height = height;
        editor.Vm.Toast.Show(new ToastContent { Text = new string('测', 80), Tone = ToastTone.Warning });
        editor.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        var host = editor.Window.GetVisualDescendants().OfType<Lv6.Remark.Presentation.Controls.ToastHost>().Single();
        var hints = editor.View.ShortcutHintsForTest;
        var toastBottom = host.TranslatePoint(new Point(0, host.Bounds.Height), editor.Window);
        var hintTop = hints.TranslatePoint(default, editor.Window);
        Assert.NotNull(toastBottom);
        Assert.NotNull(hintTop);
        Assert.True(toastBottom.Value.Y <= hintTop.Value.Y + 0.5);
    }

    /// <summary>
    /// 独立编辑器里“先保存再打开下一张”：打开下一张的提示会顶掉上一条，
    /// 离开前保存的结果排在它后面显示，最后留在屏幕上的是保存结果。
    /// </summary>
    [AvaloniaFact]
    public async Task SavingBeforeOpeningTheNextImageKeepsTheSaveToastOnTop()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            string second = Path.Combine(folder, "second.png");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
                File.WriteAllBytes(second, png.ToArray());
            }

            using var editor = new EditorFixture();
            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.ActiveTool = EditorTool.Rectangle;
            editor.Drag(new Point(8, 8), new Point(40, 30));
            Assert.True(editor.Core.CanUndo);

            editor.Vm.RequestLoadRecentFile(second);
            await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);
            string project = Path.ChangeExtension(first, ".ftif");
            await WaitForAsync(() => editor.Vm.ImageFilePath == second &&
                editor.Vm.Toast.Current?.Content.Title == Strings.Toast_Upgraded);

            Assert.True(File.Exists(project));
            var toast = editor.Vm.Toast.Current!;
            Assert.Equal("first.ftif", toast.Content.Text);
            Assert.Equal(project, toast.Content.Detail);
            Assert.Equal(ToastTone.Success, toast.Tone);
            Assert.True(toast.IsOpen);
            // 提示确实画在编辑器里，而不只是停在服务状态里。
            var host = editor.Window.GetVisualDescendants().OfType<Lv6.Remark.Presentation.Controls.ToastHost>().Single();
            Assert.True(host.FindControl<Border>("Surface")!.IsVisible);
            Assert.Equal(Strings.Toast_Upgraded, host.FindControl<TextBlock>("TitleText")!.Text);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>放弃修改直接切换时没有保存结果，打开下一张的提示照常显示。</summary>
    [AvaloniaFact]
    public async Task DiscardingBeforeOpeningTheNextImageStillAnnouncesTheOpen()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            string second = Path.Combine(folder, "second.png");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
                File.WriteAllBytes(second, png.ToArray());
            }

            using var editor = new EditorFixture();
            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.ActiveTool = EditorTool.Rectangle;
            editor.Drag(new Point(8, 8), new Point(40, 30));

            editor.Vm.RequestLoadRecentFile(second);
            await ClickLeaveDialogAsync(editor.Window, Strings.Confirm_DiscardChanges);
            await WaitForAsync(() => editor.Vm.ImageFilePath == second);

            Assert.False(File.Exists(Path.ChangeExtension(first, ".ftif")));
            var toast = editor.Vm.Toast.Current!;
            Assert.Null(toast.Content.Title);
            Assert.Equal($"{Strings.MainViewModel_ImageOpened}\n{string.Format(Strings.MainViewModel_FilePathFormat, second)}", toast.Content.Text);
            Assert.Equal(EditorIcons.FileOpen, toast.Content.Icon);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>排队的提示等当前提示结束后再出现，两条不会共用同一个位置互相顶掉。</summary>
    [AvaloniaFact]
    public async Task QueuedToastAppearsAfterTheCurrentOne()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        vm.Toast.Show(new ToastContent { Title = "一", Duration = TimeSpan.FromMilliseconds(80) });
        vm.QueueToast(new ToastContent { Title = "二", Duration = TimeSpan.FromSeconds(5) });

        Assert.Equal("一", vm.Toast.Current?.Content.Title);
        await WaitForAsync(() => vm.Toast.Current?.Content.Title == "二");
        Assert.True(vm.Toast.Current?.IsOpen);
    }

    /// <summary>打开提示是低优先级反馈：保存结果还在屏幕上时排队，不会把它一闪顶掉。</summary>
    [AvaloniaFact]
    public async Task OpenNotificationWaitsBehindAVisibleResult()
    {
        using var images = new StandaloneImages();
        string later = images.Add("later.png");
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        await OpenStandaloneAsync(editor, later);

        vm.Toast.Show(new ToastContent { Title = "已保存", Duration = TimeSpan.FromSeconds(5) });
        vm.ShowOpenImageNotification(later);

        Assert.Equal("已保存", vm.Toast.Current?.Content.Title);
        vm.Toast.Dismiss();
        await WaitForAsync(() => vm.Toast.Current?.Content.Text?.Contains("later.png", StringComparison.Ordinal) == true);
        Assert.Null(vm.Toast.Current?.Content.Title);
    }

    /// <summary>排队按先后顺序显示：当前提示结束后取下一条，后入队的结果不会覆盖前一条。</summary>
    [AvaloniaFact]
    public async Task QueuedToastsAppearInOrder()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        vm.Toast.Show(new ToastContent { Title = "一", Duration = TimeSpan.FromMilliseconds(80) });
        vm.QueueToast(new ToastContent { Title = "二", Duration = TimeSpan.FromSeconds(5) });
        vm.QueueToast(new ToastContent { Title = "三", Duration = TimeSpan.FromSeconds(5) });

        Assert.Equal("一", vm.Toast.Current?.Content.Title);
        await WaitForAsync(() => vm.Toast.Current?.Content.Title == "二");
        Assert.Equal("二", vm.Toast.Current?.Content.Title);

        vm.Toast.Dismiss();
        await WaitForAsync(() => vm.Toast.Current?.Content.Title == "三");
        Assert.True(vm.Toast.Current?.IsOpen);
    }

    /// <summary>当前没有提示时，已经过期的排队结果也不显示（不能等它出现才判断）。</summary>
    [AvaloniaFact]
    public void AnIrrelevantQueuedToastIsDroppedWhenNothingIsShowing()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        vm.QueueToast(
            new ToastContent { Title = "过期", Duration = TimeSpan.FromSeconds(5) },
            stillRelevant: () => false);

        Assert.Null(vm.Toast.Current);
    }

    /// <summary>保存结果还在屏幕上时连续打开两张：结果结束后只提示最后打开的那张，过时的打开提示不再出现。</summary>
    [AvaloniaFact]
    public async Task OpeningTwoImagesInARowOnlyAnnouncesTheSecond()
    {
        using var images = new StandaloneImages();
        string first = images.Add("b.png");
        string second = images.Add("c.png");
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        await OpenStandaloneAsync(editor, first);

        vm.Toast.Show(new ToastContent { Title = "已保存", Duration = TimeSpan.FromSeconds(5) });
        vm.ShowOpenImageNotification(first);
        Assert.Equal("已保存", vm.Toast.Current?.Content.Title);

        var shown = new List<string?>();
        void Collect(object? sender, EventArgs e) => shown.Add(vm.Toast.Current?.Content.Text);
        vm.Toast.Changed += Collect;
        try
        {
            vm.RequestLoadRecentFile(second);
            await WaitForAsync(() => vm.ImageFilePath == second);

            // 第二张的打开提示换掉了排队中的第一张提示；保存结果仍在屏幕上，没有被顶掉。
            Assert.Equal("已保存", vm.Toast.Current?.Content.Title);
            vm.Toast.Dismiss();
            await WaitForAsync(() => vm.Toast.Current?.Content.Text?.Contains("c.png", StringComparison.Ordinal) == true);
        }
        finally
        {
            vm.Toast.Changed -= Collect;
        }

        Assert.DoesNotContain(shown, text => text?.Contains("b.png", StringComparison.Ordinal) == true);
        Assert.Null(vm.Toast.Current!.Content.Title);
        Assert.True(vm.Toast.Current.IsOpen);
    }

    /// <summary>正在显示的就是上一张的打开提示时，新的一张直接换上，不等它停留结束，也不再多排一条。</summary>
    [AvaloniaFact]
    public async Task OpeningAnotherImageReplacesTheOpenNoticeImmediately()
    {
        using var images = new StandaloneImages();
        string first = images.Add("b.png");
        string second = images.Add("c.png");
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        editor.Vm.RequestLoadRecentFile(first);
        await WaitForAsync(() => vm.ImageFilePath == first &&
            vm.Toast.Current?.Content.Text?.Contains("b.png", StringComparison.Ordinal) == true);

        editor.Vm.RequestLoadRecentFile(second);
        await WaitForAsync(() => vm.ImageFilePath == second);
        Assert.Contains("c.png", vm.Toast.Current!.Content.Text, StringComparison.Ordinal);
        Assert.Null(vm.Toast.Current.Content.Title);
        Assert.True(vm.Toast.Current.IsOpen);

        // 换上的提示只有这一条：撤下之后没有排队中的旧提示。
        vm.Toast.Dismiss();
        await WaitForAsync(() => vm.Toast.Current is null);
        await PumpAsync(TimeSpan.FromMilliseconds(100));
        Assert.Null(vm.Toast.Current);
    }

    /// <summary>结果不截断普通的不带标题通知（例如“已复制到剪贴板”），排在它之后显示。</summary>
    [AvaloniaFact]
    public async Task AResultWaitsBehindAnOrdinaryNotice()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        vm.ShowNotification("已复制", EditorIcons.Success, TimeSpan.FromMilliseconds(80));
        vm.QueueToast(new ToastContent { Title = "已保存", Text = "a.ftif", Duration = TimeSpan.FromSeconds(5) });
        Assert.Equal("已复制", vm.Toast.Current?.Content.Text);

        await WaitForAsync(() => vm.Toast.Current?.Content.Title == "已保存");
        Assert.Equal("a.ftif", vm.Toast.Current?.Content.Text);
    }

    [AvaloniaFact]
    public async Task CopyingAnImageWaitsForBothSaveResults()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        var first = FileOutcomeToasts.Saved("a.ftif");
        var second = FileOutcomeToasts.Saved("b.ftif");
        vm.QueueToast(first);
        vm.QueueToast(second);

        await vm.CopyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.JustCopied);
        Assert.Same(first, vm.Toast.Current?.Content);
        vm.Toast.Dismiss();
        Assert.Same(second, vm.Toast.Current?.Content);
        vm.Toast.Dismiss();
        Assert.Equal(Strings.MainViewModel_ImageCopiedToClipboard, vm.Toast.Current?.Content.Text);
        vm.Toast.Dismiss();
        Assert.Null(vm.Toast.Current);
    }

    /// <summary>
    /// 紧要的提醒（警告、失败原因）顶掉正在显示的结果时，结果排回队首，提醒结束后完整地再显示一次，
    /// 然后才轮到原本排在它后面的结果。
    /// </summary>
    [AvaloniaFact]
    public async Task AnUrgentNoticeReplaysTheResultItDisplaces()
    {
        using var editor = new EditorFixture();
        var vm = editor.Vm;
        vm.Toast.Show(new ToastContent { Title = "已保存", Text = "a.ftif", Duration = TimeSpan.FromMilliseconds(120) });
        vm.QueueToast(new ToastContent { Title = "二", Text = "b.ftif", Duration = TimeSpan.FromMilliseconds(120) });
        vm.ShowUrgentNotification("警告", EditorIcons.Warning, TimeSpan.FromMilliseconds(80));
        Assert.Equal("警告", vm.Toast.Current?.Content.Text);

        await WaitForAsync(() => vm.Toast.Current?.Content.Text == "a.ftif");
        Assert.Equal("已保存", vm.Toast.Current?.Content.Title);
        Assert.True(vm.Toast.Current!.IsOpen);

        await WaitForAsync(() => vm.Toast.Current?.Content.Text == "b.ftif");
        Assert.Equal("二", vm.Toast.Current?.Content.Title);
    }

    /// <summary>离开前保存成功、但下一张打不开：失败原因先显示，保存结果排在它之后，不会被原因顶掉，也不会丢。</summary>
    [AvaloniaFact]
    public async Task AFailingOpenKeepsItsReasonAheadOfTheSaveResult()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
            }

            File.WriteAllBytes(Path.Combine(folder, "broken.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3]);

            using var editor = new EditorFixture();
            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.Toast.Dismiss();
            await WaitForAsync(() => editor.Vm.Toast.Current is null);
            editor.Vm.ActiveTool = EditorTool.Rectangle;
            editor.Drag(new Point(8, 8), new Point(40, 30));

            editor.Vm.RequestLoadRecentFile(Path.Combine(folder, "broken.png"));
            await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);
            await WaitForAsync(() => editor.Vm.Toast.Current is { Content.Title: null, Content.Key: null });
            Assert.Equal("图像数据损坏或不完整。", editor.Vm.Toast.Current?.Content.Text);
            string project = Path.ChangeExtension(first, ".ftif");
            Assert.True(File.Exists(project));

            await WaitForAsync(() => editor.Vm.Toast.Current?.Content.Title == Strings.Toast_Upgraded);
            Assert.Equal("first.ftif", editor.Vm.Toast.Current?.Content.Text);
            Assert.Equal(project, editor.Vm.Toast.Current?.Content.Detail);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>
    /// 保存结果还在屏幕上时先打开普通图片（它的“已打开”提示在排队），接着打开带警告的另一张：
    /// 文档已经是最后打开的那张，排队中的旧“已打开”提示不再出现；被警告顶掉的保存结果完整地重放一次。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStaleOpenNoticeIsDroppedWhenAnImageOpensWithAWarning(bool reopenSamePath)
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            string third = Path.Combine(folder, "third.png");
            string fourth = Path.Combine(folder, "fourth.png");
            string future = reopenSamePath ? fourth : Path.Combine(folder, "future.ftif");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
                File.WriteAllBytes(third, png.ToArray());
                File.WriteAllBytes(fourth, png.ToArray());
            }

            using var editor = new EditorFixture();
            var toast = editor.Vm.Toast;
            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.ActiveTool = EditorTool.Rectangle;
            editor.Drag(new Point(8, 8), new Point(40, 30));

            editor.Vm.RequestLoadRecentFile(third);
            await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);
            await WaitForAsync(() => editor.Vm.ImageFilePath == third &&
                toast.Current?.Content.Title == Strings.Toast_Upgraded);

            // 保存结果（停留 4 秒）还在屏幕上时又打开一张普通图片：它的打开提示排在保存结果后面。
            editor.Vm.RequestLoadRecentFile(fourth);
            await WaitForAsync(() => editor.Vm.ImageFilePath == fourth);
            Assert.Equal(Strings.Toast_Upgraded, toast.Current?.Content.Title);

            var shown = new List<string?>();
            void Collect(object? sender, EventArgs e) => shown.Add(toast.Current?.Content.Text);
            toast.Changed += Collect;
            try
            {
                WriteProjectWithAWarning(future);
                editor.Vm.RequestLoadRecentFile(future);
                await WaitForAsync(() => editor.Vm.ImageFilePath == future &&
                    toast.Current is { Content.Icon: EditorIcons.Warning });

                toast.Dismiss();
                await WaitForAsync(() => toast.Current?.Content.Title == Strings.Toast_Upgraded);
                Assert.Equal("first.ftif", toast.Current?.Content.Text);
                Assert.True(toast.Current!.IsOpen);

                // 即使路径未变，排在保存结果后面的打开提示也只属于上一次安装的文档。
                toast.Dismiss();
                await WaitForAsync(() => toast.Current is null);
                await PumpAsync(TimeSpan.FromMilliseconds(150));
                Assert.Null(toast.Current);
                Assert.DoesNotContain(shown, text => text?.Contains("fourth.png", StringComparison.Ordinal) == true);
            }
            finally
            {
                toast.Changed -= Collect;
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [AvaloniaFact]
    public async Task StandaloneSaveBeforeSwitchAnnouncesFailureAfterItsDialogCloses()
    {
        using var images = new StandaloneImages();
        string first = images.Add("first.png");
        string next = images.Add("next.png");
        string target = Path.ChangeExtension(first, ".ftif");
        Directory.CreateDirectory(target);
        using var editor = new EditorFixture();
        await OpenStandaloneAsync(editor, first);
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        editor.Drag(new Point(8, 8), new Point(40, 30));

        var toast = editor.Vm.Toast;
        editor.Vm.RequestLoadRecentFile(next);
        await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);
        await WaitForAsync(() => editor.Window.OwnedWindows.Any(window => window.IsVisible));
        var dialog = Assert.Single(editor.Window.OwnedWindows, window => window.IsVisible);
        string[] lines;
        try
        {
            Assert.Null(toast.Current);
            var body = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("\n操作编号 ", StringComparison.Ordinal) == true);
            lines = body.Text!.Split("\n操作编号 ");
            Assert.Matches("^[0-9a-f]{32}$", lines[1]);
        }
        finally
        {
            await ClickLeaveDialogAsync(editor.Window, Strings.Browser_Confirm);
        }

        await WaitForAsync(() => toast.Current?.Content.Title == Strings.Toast_SaveFailed);
        Assert.Equal($"first.ftif\n{lines[0]}", toast.Current?.Content.Text);
        Assert.Equal(target, toast.Current?.Content.Detail);
        Assert.Equal(ToastTone.Error, toast.Current?.Tone);
        Assert.True(toast.Current?.IsOpen);
        Assert.Equal(first, editor.Vm.ImageFilePath);
        Assert.True(editor.Vm.IsDirty);
        Assert.True(Directory.Exists(target));
    }

    /// <summary>
    /// 离开前保存了第一张，下一张还在后台导入时又画了一笔并再次离开：两次保存的结果都要各显示一次
    /// （文案完全相同也不合并）；晚到的那次打开既不提示，也不改变当前文档。
    /// </summary>
    [AvaloniaFact]
    public async Task SavingTwiceBeforeOneImageLoadsShowsBothResults()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            string slow = Path.Combine(folder, "slow.png");
            string third = Path.Combine(folder, "third.png");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
                File.WriteAllBytes(slow, png.ToArray());
                File.WriteAllBytes(third, png.ToArray());
            }

            using var editor = new EditorFixture();
            var limits = new FtifLimits();
            var importer = new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
            Task<ImportedImage> Open(string path) =>
                importer.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), CancellationToken.None);
            var slowImport = new TaskCompletionSource<ImportedImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            editor.View.StandaloneImportOverride = path =>
            {
                if (Path.GetFileName(path) != "slow.png")
                    return Open(path);
                slowRequested.TrySetResult();
                return slowImport.Task;
            };

            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.ActiveTool = EditorTool.Rectangle;
            editor.Drag(new Point(8, 8), new Point(40, 30));

            editor.Vm.RequestLoadRecentFile(slow);
            await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);
            // 等上一步真正进入导入阶段（离开流程进行中时新的打开请求会被忽略）。
            await slowRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 从这里起记录提示条的每次变化（两条结果开始显示时各记下一次“打开”状态）。
            var toast = editor.Vm.Toast;
            var shown = new List<ToastState?>();
            void Collect(object? sender, EventArgs e) => shown.Add(toast.Current);
            toast.Changed += Collect;
            try
            {
                // slow.png 还在导入：再画一笔并打开 third，同样先保存。
                editor.Vm.ActiveTool = EditorTool.Rectangle;
                editor.Drag(new Point(60, 60), new Point(90, 80));
                editor.Vm.RequestLoadRecentFile(third);
                await ClickLeaveDialogAsync(editor.Window, Strings.AnnotationToolbar_Save);

                await WaitForAsync(() => editor.Vm.ImageFilePath == third &&
                    toast.Current?.Content.Title == Strings.Toast_Upgraded);
                var firstShown = toast.Current;
                Assert.Equal("first.ftif", firstShown?.Content.Text);
                Assert.Equal(Path.ChangeExtension(first, ".ftif"), firstShown?.Content.Detail);

                // 第一条结果在显示，第二条排在它后面：撤下第一条后第二条接着显示。
                // 第一次保存把文档升级成了工程，所以第二次是普通的保存。
                toast.Dismiss();
                await WaitForAsync(() => toast.Current is not null && !ReferenceEquals(toast.Current, firstShown));
                Assert.Equal(Strings.Toast_Saved, toast.Current?.Content.Title);
                Assert.Equal("first.ftif", toast.Current?.Content.Text);
                Assert.Equal(Path.ChangeExtension(first, ".ftif"), toast.Current?.Content.Detail);
                // 每条结果开始显示时各记下一次“打开”状态。
                Assert.Equal(2, shown.OfType<ToastState>().Count(state => state is { IsOpen: true } && state.Content.Title is not null));

                toast.Dismiss();
                await WaitForAsync(() => toast.Current is null);

                // 旧的打开请求这时才完成：不再提示，也不改变当前文档。
                slowImport.SetResult(await Open(slow));
                await PumpAsync(TimeSpan.FromMilliseconds(300));
                Assert.Equal(third, editor.Vm.ImageFilePath);
                Assert.Null(toast.Current);
            }
            finally
            {
                toast.Changed -= Collect;
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>较早的打开请求在新的一张已经打开后才失败：不再显示它的失败原因。</summary>
    [AvaloniaFact]
    public async Task AFailingOpenSupersededByANewerOneStaysQuiet()
    {
        string folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string first = Path.Combine(folder, "first.png");
            string slow = Path.Combine(folder, "slow.png");
            string third = Path.Combine(folder, "third.png");
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(first, png.ToArray());
                File.WriteAllBytes(third, png.ToArray());
            }

            using var editor = new EditorFixture();
            var limits = new FtifLimits();
            var importer = new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
            var slowImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            editor.View.StandaloneImportOverride = async path =>
            {
                if (Path.GetFileName(path) != "slow.png")
                {
                    return await importer.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), CancellationToken.None);
                }

                slowRequested.TrySetResult();
                await slowImport.Task;
                throw new InvalidDataException("图像数据损坏或不完整。");
            };

            editor.Vm.RequestLoadRecentFile(first);
            await WaitForAsync(() => editor.Vm.ImageFilePath == first);
            editor.Vm.RequestLoadRecentFile(slow);
            // 等它停在导入阶段（离开流程进行中时新的打开请求会被忽略），用户才打开下一张。
            await slowRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            editor.Vm.RequestLoadRecentFile(third);
            await WaitForAsync(() => editor.Vm.ImageFilePath == third);

            var toast = editor.Vm.Toast;
            toast.Dismiss();
            await WaitForAsync(() => toast.Current is null);

            var shown = new List<string?>();
            void Collect(object? sender, EventArgs e) => shown.Add(toast.Current?.Content.Text);
            toast.Changed += Collect;
            try
            {
                slowImport.SetResult();
                await PumpAsync(TimeSpan.FromMilliseconds(300));
                Assert.Null(toast.Current);
                Assert.DoesNotContain(shown, text => text is not null);
                Assert.Equal(third, editor.Vm.ImageFilePath);
            }
            finally
            {
                toast.Changed -= Collect;
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>在临时目录里写几张相同的 PNG，用完删除（打开提示只对当前文档显示，需要有真实的路径）。</summary>
    private sealed class StandaloneImages : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "lv6-standalone-" + Guid.NewGuid().ToString("N"));

        public string Add(string name)
        {
            Directory.CreateDirectory(_folder);
            string path = Path.Combine(_folder, name);
            using (var bitmap = EditorCoreTests.CreateSource())
            {
                using var png = bitmap.Encode(SKEncodedImageFormat.Png, 90);
                File.WriteAllBytes(path, png.ToArray());
            }

            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, true);
        }
    }

    /// <summary>在独立编辑器里打开一张图片，并撤掉它自己的打开提示。</summary>
    private static async Task OpenStandaloneAsync(EditorFixture editor, string path)
    {
        editor.Vm.RequestLoadRecentFile(path);
        await WaitForAsync(() => editor.Vm.ImageFilePath == path);
        editor.Vm.Toast.Dismiss();
        await WaitForAsync(() => editor.Vm.Toast.Current is null);
    }

    /// <summary>写一个带未知对象类型的 FTIF 工程：打开后只读，并带一条警告。</summary>
    private static void WriteProjectWithAWarning(string path)
    {
        var limits = new FtifLimits();
        var pixels = PersistenceFixture.Pixels;
        byte[] trace = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(PersistenceFixture.Trace(pixels.Width, pixels.Height,
                [new RectangleAnnotation
                {
                    StartPoint = new(8, 8), EndPoint = new(12, 12), FillColor = SKColors.Red.ToString(), StrokeWidth = 0
                }]))
            .Replace("\"Rectangle\"", "\"future-object\"", StringComparison.Ordinal));
        using var output = File.Create(path);
        FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
            trace, PersistenceFixture.DefaultDpi, "0.1.0"), new FtifWriteOptions(limits), CancellationToken.None);
    }

    /// <summary>让界面线程持续处理一段时间（等待别处排进来的动作）。</summary>
    private static async Task PumpAsync(TimeSpan duration)
    {
        DateTime until = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static async Task ClickLeaveDialogAsync(Window owner, string caption)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (owner.OwnedWindows.FirstOrDefault(window => window.IsVisible) is null)
            await Task.Delay(10, timeout.Token);
        var dialog = owner.OwnedWindows.First(window => window.IsVisible);
        var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), item => Equals(item.Content, caption));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (dialog.IsVisible)
            await Task.Delay(10, timeout.Token);
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
