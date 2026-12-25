using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using System.Text;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaFact]
    public async Task FileToastsAnnounceUpgradeSaveSaveAsAndExport()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        string project = Path.ChangeExtension(source, ".ftif");
        await app.StartAsync(source);
        var model = app.Editor.Model;
        app.SetAnnotations(Rectangle(SKColors.Blue));

        // 第一次保存：导入的图片被升级为专有格式，停留得更久一些。
        await app.SaveWithKeyboardAsync();
        var toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_Upgraded, toast.Content.Title);
        Assert.Equal("source.ftif", toast.Content.Text);
        Assert.Equal(project, toast.Content.Detail);
        Assert.Equal(EditorIcons.Success, toast.Content.Icon);
        Assert.Equal(ToastTone.Success, toast.Tone);
        Assert.Equal(TimeSpan.FromSeconds(4), toast.Content.Duration);
        Assert.Equal(project, model.ImageFilePath);

        // 手动保存的结果同样不互相截断：这里先撤下上一条，再看之后的保存是普通的保存。
        model.Toast.Dismiss();
        await WaitForToastAsync(model.Toast, state => state is null, app.Ct);
        app.SetAnnotations(Rectangle(SKColors.Red));
        await app.SaveWithKeyboardAsync();
        toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_Saved, toast.Content.Title);
        Assert.Equal("source.ftif", toast.Content.Text);
        Assert.Equal(project, toast.Content.Detail);
        Assert.Equal(ToastTone.Success, toast.Tone);
        Assert.Null(toast.Content.Duration);

        // 另存为到别的位置（同样先撤下上一条结果）。
        string relocated = Path.Combine(app.Root, "copy.ftif");
        model.Toast.Dismiss();
        await WaitForToastAsync(model.Toast, state => state is null, app.Ct);
        app.Dialogs.Targets.Enqueue(new SaveTarget(relocated, SaveFormat.Ftif));
        await model.SaveAsCommand.ExecuteAsync(null);
        Assert.True(File.Exists(relocated));
        toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_SavedAs, toast.Content.Title);
        Assert.Equal("copy.ftif", toast.Content.Text);
        Assert.Equal(relocated, toast.Content.Detail);
        Assert.Equal(ToastTone.Success, toast.Tone);

        // 工程没有未保存的标注时，导出是一件普通的成功。
        string export = Path.Combine(app.Root, "copy.png");
        model.Toast.Dismiss();
        await WaitForToastAsync(model.Toast, state => state is null, app.Ct);
        app.Dialogs.Targets.Enqueue(new SaveTarget(export, SaveFormat.Png));
        await model.SaveAsCommand.ExecuteAsync(null);
        Assert.True(File.Exists(export));
        toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_Exported, toast.Content.Title);
        Assert.Equal("copy.png", toast.Content.Text);
        Assert.Equal(export, toast.Content.Detail);
        Assert.Equal(ToastTone.Success, toast.Tone);
        Assert.Null(toast.Content.Duration);
        // 另存为之后文档以新位置为准，导出不改变它。
        Assert.Equal(relocated, model.ImageFilePath);
    }

    [AvaloniaFact]
    public async Task ExportingAnnotationsThatAreNotSavedAsAProjectWarnsInTheToast()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        await app.StartAsync(source);
        var model = app.Editor.Model;
        app.SetAnnotations(Rectangle(SKColors.Blue));
        string export = Path.Combine(app.Root, "export.png");

        app.Dialogs.Targets.Enqueue(new SaveTarget(export, SaveFormat.Png));
        await model.SaveAsCommand.ExecuteAsync(null);

        Assert.True(File.Exists(export));
        Assert.Equal(source, model.ImageFilePath);
        Assert.True(model.IsDirty);
        var toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_Exported, toast.Content.Title);
        Assert.Equal("export.png", toast.Content.Text);
        Assert.Equal(Strings.Toast_ExportedUnsavedDetail, toast.Content.Detail);
        Assert.Equal(EditorIcons.Warning, toast.Content.Icon);
        Assert.Equal(ToastTone.Warning, toast.Tone);
        Assert.Equal(TimeSpan.FromSeconds(4), toast.Content.Duration);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualSaveFailureIsAnnouncedAfterItsDialogCloses(bool export)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string target = export ? Path.Combine(app.Root, "output.png") : Path.ChangeExtension(source, ".ftif");
        Directory.CreateDirectory(target);
        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var model = app.Editor.Model;
        if (export)
            app.Dialogs.Targets.Enqueue(new SaveTarget(target, SaveFormat.Png));
        Task saving = export ? model.SaveAsCommand.ExecuteAsync(null) : model.SaveCommand.ExecuteAsync(null);
        string reason = await AcknowledgeSaveFailureAsync(app, Strings.Toast_SaveFailed);
        await saving.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        AssertSaveFailureToast(app, target, reason);
        Assert.True(model.IsDirty);
        Assert.Equal(source, model.ImageFilePath);
        Assert.True(Directory.Exists(target));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingWhileLeavingTheEditorAnnouncesTheCommit(bool project)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string target = Path.ChangeExtension(source, ".ftif");
        if (project)
            File.WriteAllBytes(target, ProjectRecoveryTests.CreateProject(app.Ct));

        await app.StartAsync(null);
        await app.Browser.SelectTileAsync(project ? target : source, edit: true);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var closing = app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await closing.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        Assert.True(app.Browser.IsVisible);
        Assert.True(File.Exists(target));
        Assert.Same(app.Editor.Model.Toast, app.Browser.Toast);
        var toast = app.Browser.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(project ? Strings.Toast_Saved : Strings.Toast_Upgraded, toast.Content.Title);
        Assert.Equal("a.ftif", toast.Content.Text);
        Assert.Equal(target, toast.Content.Detail);
        Assert.Equal(ToastTone.Success, toast.Tone);
        // 提示确实画在浏览窗口里，并且是在窗口显示之后才显示的（还处于打开状态）。
        Assert.True(toast.IsOpen);
        AssertToastShown(app.Browser, toast.Content.Title!, "a.ftif");
    }

    [AvaloniaFact]
    public async Task SavingBeforeOpeningTheNextImageShowsTheCommitAfterTheSwitch()
    {
        await using var app = new DesktopFixture();
        string first = app.WriteRaster("first.png");
        string second = app.WriteRaster("second.png");
        await app.StartAsync(first);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, second);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        string project = Path.ChangeExtension(first, ".ftif");
        Assert.Equal(second, app.Editor.Model.ImageFilePath);
        Assert.True(File.Exists(project));
        // 切换完成后编辑器可见，保存结果显示在编辑器里。
        Assert.True(app.Editor.IsVisible);
        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "first.ftif");
        Assert.Equal(project, app.Editor.Model.Toast.Current?.Content.Detail);
    }

    /// <summary>保存成功后在只读确认这一步取消：切换没有发生，但保存结果仍要显示出来。</summary>
    [AvaloniaFact]
    public async Task SavingBeforeADeclinedReadOnlyImageStillShowsTheCommit()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string future = Path.Combine(app.Root, "future.ftif");
        using (var output = File.Create(future))
        {
            var pixels = PersistenceFixture.Pixels;
            byte[] trace = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(
                PersistenceFixture.Trace(pixels.Width, pixels.Height, [Rectangle(SKColors.Red)]))
                .Replace("\"Rectangle\"", "\"future-object\"", StringComparison.Ordinal));
            FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                trace, PersistenceFixture.DefaultDpi, "0.1.0"), new FtifWriteOptions(Limits), app.Ct);
        }

        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, future);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await app.ClickDialogAsync(Strings.Confirm_Cancel);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        string project = Path.ChangeExtension(source, ".ftif");
        Assert.Equal(project, app.Editor.Model.ImageFilePath);
        Assert.True(File.Exists(project));
        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "a.ftif");
    }

    /// <summary>连续两次带保存的切换：第二条结果排在第一条之后，两条各自完整显示，不互相覆盖。</summary>
    [AvaloniaFact]
    public async Task TwoSavesInARowEachGetTheirOwnToast()
    {
        await using var app = new DesktopFixture();
        string first = app.WriteRaster("first.png");
        string second = app.WriteRaster("second.png");
        string third = app.WriteRaster("third.png");
        await app.StartAsync(first);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, second);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "first.ftif");

        app.SetAnnotations(Rectangle(SKColors.Red));
        opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, third);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.Equal(third, app.Editor.Model.ImageFilePath);
        // 第二次切换完成时，第一条结果仍在显示，没有被顶掉。
        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "first.ftif");

        var toast = app.Editor.Model.Toast;
        toast.Dismiss();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (toast.Current?.Content.Text != "second.ftif")
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }

        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "second.ftif");
        Assert.Equal(Path.ChangeExtension(second, ".ftif"), toast.Current?.Content.Detail);
    }

    /// <summary>
    /// 保存后回到浏览窗口：保存结果在浏览窗口里显示期间，浏览窗口自己的导出结果排在它之后，不把它截断。
    /// 两个窗口共用同一个提示服务，浏览窗口的结果与编辑器的结果遵守同一套规则。
    /// </summary>
    [AvaloniaFact]
    public async Task ABrowserResultWaitsBehindTheSaveResultShownInTheBrowser()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string project = Path.Combine(app.Root, "b.ftif");
        WriteProject(project);
        await app.StartAsync(null);
        await app.Browser.SelectTileAsync(source, edit: true);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var closing = app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await closing.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        var toast = app.Browser.Toast;
        Assert.Equal(Strings.Toast_Upgraded, toast.Current?.Content.Title);
        Assert.Equal("a.ftif", toast.Current?.Content.Text);

        // 快速导出写回同一目录，成功后目录会刷新；整个过程中导出结果都排在保存结果后面。
        await app.Browser.ExportTileAsync(project, quick: true).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        string exported = Path.ChangeExtension(project, ".tif");
        Assert.True(File.Exists(exported));

        Assert.Equal(Strings.Toast_Upgraded, toast.Current?.Content.Title);
        Assert.Equal("a.ftif", toast.Current?.Content.Text);
        AssertToastShown(app.Browser, Strings.Toast_Upgraded, "a.ftif");

        toast.Dismiss();
        var announced = await WaitForToastAsync(toast, state => state?.Content.Title == Strings.Toast_Exported, app.Ct);
        Assert.Equal(exported, announced!.Content.Detail);
        Assert.Equal("b.tif", announced.Content.Text);
        AssertToastShown(app.Browser, Strings.Toast_Exported, announced.Content.Text);
    }

    /// <summary>
    /// 浏览窗口可见时导出失败：先给出失败对话框，对话框开着时提示条不开始计时（否则会对着被遮住的窗口消失）；
    /// 关掉对话框才提示失败，被它顶掉的保存结果随后完整重放。
    /// </summary>
    [AvaloniaFact]
    public async Task ABrowserExportFailureIsAnnouncedAfterItsDialogCloses()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string plain = app.WriteRaster("plain.png");
        await app.StartAsync(null);
        await app.Browser.SelectTileAsync(source, edit: true);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var closing = app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await closing.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        var toast = app.Browser.Toast;
        Assert.Equal(Strings.Toast_Upgraded, toast.Current?.Content.Title);

        // 只有工程能导出：普通图片立刻失败，窗口可见时先弹失败对话框。
        var exporting = app.Browser.ExportTileAsync(plain, quick: true);
        Window dialog = await WaitForDialogAsync(app.Browser, Strings.Browser_ExportFailedTitle, app.Ct);
        for (int i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, app.Ct);
        }

        // 对话框开着：失败提示没有开始显示，屏幕上仍是保存结果。
        Assert.Equal(Strings.Toast_Upgraded, toast.Current?.Content.Title);
        Assert.Equal("a.ftif", toast.Current?.Content.Text);

        ClickDialog(dialog, Strings.Browser_Confirm);
        await exporting.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        // 对话框关掉之后失败原因立即显示；它顶掉的保存结果排在最前面。
        Assert.Equal(Strings.Browser_ExportFailedTitle, toast.Current?.Content.Title);
        Assert.StartsWith("plain.png\n", toast.Current?.Content.Text, StringComparison.Ordinal);
        Assert.Contains(Strings.Browser_ExportFtifOnly, toast.Current?.Content.Text);
        Assert.Equal(plain, toast.Current?.Content.Detail);
        Assert.True(toast.Current!.IsOpen);

        toast.Dismiss();
        var replayed = await WaitForToastAsync(toast, state => state?.Content.Title == Strings.Toast_Upgraded, app.Ct);
        Assert.Equal("a.ftif", replayed!.Content.Text);
    }

    /// <summary>写一个没有标注的 FTIF 工程（浏览窗口只导出工程）。</summary>
    private static void WriteProject(string path)
    {
        var pixels = PersistenceFixture.Pixels;
        using var output = File.Create(path);
        FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                PersistenceFixture.Trace(pixels.Width, pixels.Height, []), PersistenceFixture.DefaultDpi, "0.1.0"),
            new FtifWriteOptions(PersistenceFixture.Limits), CancellationToken.None);
    }

    private static async Task<Window> WaitForDialogAsync(Window owner, string title, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Window? dialog = null;
        while ((dialog = owner.OwnedWindows.FirstOrDefault(window => window.IsVisible &&
            window.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == title))) is null)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }

        return dialog;
    }

    private static async Task<string> AcknowledgeSaveFailureAsync(DesktopFixture app, string title)
    {
        Window dialog = await WaitForDialogAsync(app.Editor, title, app.Ct);
        try
        {
            Assert.Null(app.Editor.Model.Toast.Current);
            var body = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("\n操作编号 ", StringComparison.Ordinal) == true);
            string[] lines = body.Text!.Split("\n操作编号 ");
            Assert.Matches("^[0-9a-f]{32}$", lines[1]);
            return lines[0];
        }
        finally
        {
            ClickDialog(dialog, Strings.Browser_Confirm);
        }
    }

    private static void AssertSaveFailureToast(DesktopFixture app, string target, string reason)
    {
        AssertToastShown(app.Editor, Strings.Toast_SaveFailed, $"{Path.GetFileName(target)}\n{reason}");
        var toast = app.Editor.Model.Toast.Current!;
        Assert.Equal(target, toast.Content.Detail);
        Assert.Equal(ToastTone.Error, toast.Tone);
        Assert.Equal(FileOutcomeToasts.FailureDuration, toast.Content.Duration);
    }

    /// <summary>点掉对话框上的一个按钮，并等它关闭。</summary>
    private static void ClickDialog(Window dialog, string caption)
    {
        var button = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), item => Equals(item.Content, caption));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// 带保存切换时下一张打不开：错误对话框开着时保存结果不开始显示（对着被遮住的窗口计时会在关掉对话框时已经消失），
    /// 关掉对话框之后才显示，并且处于打开状态。
    /// </summary>
    [AvaloniaFact]
    public async Task ASaveResultWaitsUntilTheOpenErrorDialogCloses()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string broken = Path.Combine(app.Root, "broken.png");
        File.WriteAllBytes(broken, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3]);
        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Blue));

        var opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, broken);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);

        // 错误对话框打开期间（只有点“确定”才会关掉）没有任何结果开始显示。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!app.Editor.OwnedWindows.Any(window => window.IsVisible))
            await Task.Delay(10, timeout.Token);
        var toast = app.Editor.Model.Toast;
        for (int i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }

        Assert.Null(toast.Current);
        Assert.True(File.Exists(Path.ChangeExtension(source, ".ftif")));

        await app.ClickDialogAsync(Strings.Browser_Confirm, Strings.LeaveDocument_ErrorTitle);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        // 保存已经落盘：当前文档是升级后的工程，打不开的那一张没有替换它。
        Assert.Equal(Path.ChangeExtension(source, ".ftif"), app.Editor.Model.ImageFilePath);
        AssertToastShown(app.Editor, Strings.Toast_Upgraded, "a.ftif");
        Assert.True(toast.Current!.IsOpen);
    }

    /// <summary>等到提示条的状态满足条件（处理界面线程上排队的动作），并返回那一刻的状态。</summary>
    private static async Task<ToastState?> WaitForToastAsync(IToastService toast, Func<ToastState?, bool> predicate, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate(toast.Current))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }

        return toast.Current;
    }

    /// <summary>保存被正在进行的编辑挡住时，提示条说明原因，带上文件与路径，并停留 6 秒。</summary>
    private static void AssertSaveBlockedToast(Lv6.Remark.Presentation.ViewModels.MainViewModel model, string reason)
    {
        var toast = model.Toast.Current;
        Assert.NotNull(toast);
        Assert.Equal(Strings.Toast_SaveFailed, toast.Content.Title);
        Assert.Equal($"{Path.GetFileName(model.ImageFilePath)}\n{reason}", model.NotificationMessage);
        Assert.Equal(model.ImageFilePath, toast.Content.Detail);
        Assert.Equal(EditorIcons.Error, toast.Content.Icon);
        Assert.Equal(ToastTone.Error, toast.Tone);
        Assert.Equal(TimeSpan.FromSeconds(6), toast.Content.Duration);
    }

    private static void AssertToastShown(Window window, string title, string text)
    {
        var host = window.GetVisualDescendants().OfType<ToastHost>().Single();
        var surface = host.FindControl<Border>("Surface")!;
        Assert.True(surface.IsVisible);
        Assert.Contains("open", surface.Classes);
        Assert.Equal(title, host.FindControl<TextBlock>("TitleText")!.Text);
        Assert.Equal(text, host.FindControl<TextBlock>("MessageText")!.Text);
    }
}
