using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaTheory]
    [InlineData(".png", SaveDecision.Cancel)]
    [InlineData(".png", SaveDecision.Proceed)]
    [InlineData(".png", SaveDecision.SaveAs)]
    [InlineData(".jpg", SaveDecision.Proceed)]
    [InlineData(".tif", SaveDecision.Proceed)]
    public async Task ImportSavePreservesLiveCanvasAndOnlySwitchesAfterCommit(string extension, SaveDecision decision)
    {
        await using var app = new DesktopFixture();
        var dialogs = new PendingSaveDialogs();
        string source = app.WriteRaster("source" + extension);
        byte[] sourceBytes = File.ReadAllBytes(source);
        string target = decision == SaveDecision.SaveAs ? Path.Combine(app.Root, "copy.ftif")
            : Path.ChangeExtension(source, ".ftif");
        await app.StartAsync(source, saveDialogs: dialogs);
        await AddSaveRegressionAnnotationsAsync(app);
        var original = SnapshotSaveCanvas(app);

        var save = ClickSaveButton(app, saveAs: false);
        try
        {
            await dialogs.UpgradeShown.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            Assert.False(File.Exists(target));
            dialogs.Upgrade.SetResult(decision);
            if (decision == SaveDecision.SaveAs)
            {
                await dialogs.PickerShown.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
                AssertSaveCanvasUnchanged(app, original, source, dirty: true);
                dialogs.Target.SetResult(new SaveTarget(target, SaveFormat.Ftif));
            }
        }
        finally
        {
            dialogs.Close();
        }

        await save.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        if (decision == SaveDecision.Cancel)
        {
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            Assert.False(File.Exists(target));
        }
        else
        {
            AssertSaveCanvasUnchanged(app, original, target, dirty: false);
            AssertSavedAnnotations(target, original);
        }
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData(SaveFormat.Ftif)]
    [InlineData(SaveFormat.Png)]
    public async Task ImportSaveAsPreservesLiveCanvasWhilePickingAndAfterDecision(SaveFormat? format)
    {
        await using var app = new DesktopFixture();
        var dialogs = new PendingSaveDialogs();
        string source = app.WriteRaster("source.png");
        string target = Path.Combine(app.Root, format == SaveFormat.Png ? "copy.png" : "copy.ftif");
        bool commit = format == SaveFormat.Ftif;
        await app.StartAsync(source, saveDialogs: dialogs);
        await AddSaveRegressionAnnotationsAsync(app);
        var original = SnapshotSaveCanvas(app);

        var save = ClickSaveButton(app, saveAs: true);
        try
        {
            await dialogs.PickerShown.Task.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            Assert.False(dialogs.UpgradeShown.Task.IsCompleted);
            dialogs.Target.SetResult(format is { } selected ? new SaveTarget(target, selected) : null);
        }
        finally
        {
            dialogs.Close();
        }

        await save.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        AssertSaveCanvasUnchanged(app, original, commit ? target : source, dirty: !commit);
        switch (format)
        {
            case SaveFormat.Ftif:
                AssertSavedAnnotations(target, original);
                break;
            case SaveFormat.Png:
                using (var exported = SKBitmap.Decode(target))
                {
                    Assert.Equal((original.Source.Width, original.Source.Height), (exported.Width, exported.Height));
                    Assert.NotEqual(original.Source.GetPixel(40, 15), exported.GetPixel(40, 15));
                }
                break;
            default:
                Assert.False(File.Exists(target));
                break;
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSaveUpgradeModalKeepsAnnotationsOnScreenWhenCancelledOrFailed(bool fail)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        string target = Path.ChangeExtension(source, ".ftif");
        if (fail)
            Directory.CreateDirectory(target);
        await app.StartAsync(source, useRealSaveDialogs: true);
        await AddSaveRegressionAnnotationsAsync(app);
        var original = SnapshotSaveCanvas(app);

        var save = ClickSaveButton(app, saveAs: false);
        await WaitForOwnedDialogAsync(app);
        AssertSaveCanvasUnchanged(app, original, source, dirty: true);
        await app.ClickDialogAsync(fail ? Strings.Output_UpgradeAction : Strings.Confirm_Cancel, Strings.Output_UpgradeTitle);
        if (fail)
        {
            var error = await WaitForOwnedDialogAsync(app);
            Assert.Contains(error.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text is { } message && message.Contains(target, StringComparison.Ordinal));
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            await app.ClickDialogAsync("确定", "保存失败");
        }
        await save.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        AssertSaveCanvasUnchanged(app, original, source, dirty: true);
        Assert.False(File.Exists(target));
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Text)]
    [InlineData(EditorTool.Step)]
    public async Task SaveBlocksBlankTextOrNumberInputUntilExplicitlyCancelled(EditorTool tool)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        await app.StartAsync(source, useRealSaveDialogs: true);
        app.Draw(EditorTool.Rectangle, new Point(4, 4), new Point(22, 19));
        var model = app.Editor.Model;
        model.ActiveTool = EditorTool.Step;
        app.Click(45, 21);
        var original = SnapshotSaveCanvas(app);
        var number = Assert.IsType<NumberAnnotation>(original.Annotations[1]);

        model.ActiveTool = tool == EditorTool.Text ? EditorTool.Text : EditorTool.Select;
        if (tool == EditorTool.Text)
        {
            app.Click(6, 32);
        }
        else
        {
            app.Click(45, 21);
            app.Click(45, 21);
        }

        var edit = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<AnnotationTextBox>());
        if (tool == EditorTool.Step)
        {
            Assert.Same(number, edit.Tag);
            edit.Text = string.Empty;
        }
        Assert.True(string.IsNullOrEmpty(edit.Text));
        Assert.True(edit.IsFocused);
        var selected = tool == EditorTool.Step ? number : null;
        Assert.Same(selected, app.Core.SelectedAnnotation);

        try
        {
            PressSaveButton(app, saveAs: false);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(app.Editor.OwnedWindows);
            // 文字还在输入：工具栏按钮被拦下，保存命令没有执行。
            Assert.Equal(Strings.Save_ActiveEdit, model.NotificationMessage);
            Assert.True(edit.IsFocused);
            Assert.NotNull(edit.Parent);
            Assert.Equal(original.Revision, app.Core.Revision);
            Assert.Equal(original.Annotations, app.Core.Annotations);
        }
        finally
        {
            app.Editor.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            app.Editor.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        }

        Assert.Null(edit.Parent);
        AssertSaveCanvasUnchanged(app, original, source, dirty: true);
        Assert.Same(selected, app.Core.SelectedAnnotation);
        Assert.Equal(1, number.Number);
        Assert.Equal(2, app.Core.NumberCounter);
        Assert.False(File.Exists(Path.ChangeExtension(source, ".ftif")));

        Assert.True(model.UndoCommand.CanExecute(null));
        model.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(original.Annotations[0].Id, Assert.Single(app.Core.Annotations).Id);
        Assert.True(model.RedoCommand.CanExecute(null));
        model.RedoCommand.Execute(null);
        var restoredNumber = Assert.IsType<NumberAnnotation>(app.Core.Annotations[1]);
        Assert.Equal(number.Id, restoredNumber.Id);
        Assert.Equal(1, restoredNumber.Number);
    }

    [AvaloniaFact]
    public async Task SaveBlocksEmptySpeechBalloonUntilExplicitlyCommitted()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        await app.StartAsync(source, useRealSaveDialogs: true);
        app.Draw(EditorTool.Rectangle, new Point(4, 4), new Point(22, 19));
        app.Draw(EditorTool.Arrow, new Point(35, 8), new Point(58, 14));
        var original = SnapshotSaveCanvas(app);
        app.Draw(EditorTool.SpeechBalloon, new Point(12, 25), new Point(50, 44));
        var edit = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<AnnotationTextBox>());
        Assert.True(string.IsNullOrEmpty(edit.Text));
        Assert.True(edit.IsFocused);
        Assert.Equal(original.Annotations, app.Core.Annotations);

        try
        {
            PressSaveButton(app, saveAs: true);
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(app.Editor.OwnedWindows);
            Assert.True(edit.IsFocused);
            Assert.Equal(original.Revision, app.Core.Revision);
        }
        finally
        {
            app.Editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        }

        Assert.Null(edit.Parent);
        var withBalloon = SnapshotSaveCanvas(app);
        Assert.Equal(original.Annotations, withBalloon.Annotations[..2]);
        Assert.Equal(original.Revision + 1, withBalloon.Revision);
        var balloon = Assert.IsType<SpeechBalloonAnnotation>(withBalloon.Annotations[2]);
        Assert.Empty(balloon.Text);
        var save = ClickSaveButton(app, saveAs: false);
        await app.ClickDialogAsync(Strings.Confirm_Cancel, Strings.Output_UpgradeTitle);
        await save.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);

        AssertSaveCanvasUnchanged(app, withBalloon, source, dirty: true);
        Assert.Same(balloon, app.Core.SelectedAnnotation);
        Assert.False(File.Exists(Path.ChangeExtension(source, ".ftif")));
        app.Editor.Model.UndoCommand.Execute(null);
        Assert.Equal(original.Revision, app.Core.Revision);
        Assert.Equal(original.Annotations.Select(annotation => annotation.Id),
            app.Core.Annotations.Select(annotation => annotation.Id));
        Assert.Equal(original.Pixels, CaptureLiveCanvas(app));
        Assert.True(app.Editor.Model.IsDirty);
    }

    [AvaloniaFact]
    public async Task ImportSaveDuringDrawingDoesNotOpenUpgradeAndTheGestureCanFinish()
    {
        await using var app = new DesktopFixture();
        var dialogs = new PendingSaveDialogs();
        string source = app.WriteRaster("source.png");
        await app.StartAsync(source, saveDialogs: dialogs);
        await AddSaveRegressionAnnotationsAsync(app);
        var model = app.Editor.Model;
        model.ActiveTool = EditorTool.Rectangle;
        var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
        Point start = canvas.TranslatePoint(new Point(38, 29), app.Editor)!.Value;
        Point end = canvas.TranslatePoint(new Point(55, 42), app.Editor)!.Value;
        Assert.True(app.Editor.Workspace.Focus());
        app.Editor.MouseDown(start, MouseButton.Left);
        app.Editor.MouseMove(end, RawInputModifiers.LeftMouseButton);

        app.Editor.KeyPress(Key.S, RawInputModifiers.Control | RawInputModifiers.LeftMouseButton, PhysicalKey.S, "s");
        try
        {
            var save = model.SaveCommand.ExecutionTask;
            Assert.NotNull(save);
            var completed = await Task.WhenAny(save, dialogs.UpgradeShown.Task).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            Assert.Same(save, completed);
            await save;
            Assert.False(dialogs.UpgradeShown.Task.IsCompleted);
            Assert.Empty(app.Editor.OwnedWindows);
            AssertSaveBlockedToast(model, Strings.Save_ActiveGesture);
        }
        finally
        {
            dialogs.Close();
            app.Editor.MouseUp(end, MouseButton.Left);
        }

        Assert.Equal(4, app.Core.Annotations.Count);
        var drawn = Assert.IsType<RectangleAnnotation>(app.Core.Annotations[^1]);
        Assert.Equal(new SKPoint(38, 29), drawn.StartPoint);
        Assert.Equal(new SKPoint(55, 42), drawn.EndPoint);
        Assert.True(model.IsDirty);
        Assert.Equal(source, model.ImageFilePath);
        Assert.False(File.Exists(Path.ChangeExtension(source, ".ftif")));
    }

    [AvaloniaTheory]
    [InlineData("cancel")]
    [InlineData("commit")]
    [InlineData("fail")]
    public async Task ImportBeforeSwitchStaysUnlessTheAnnotatedProjectCommits(string outcome)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        string target = Path.ChangeExtension(source, ".ftif");
        if (outcome == "fail")
            Directory.CreateDirectory(target);
        await app.StartAsync(source, useRealSaveDialogs: true);
        await AddSaveRegressionAnnotationsAsync(app);
        var original = SnapshotSaveCanvas(app);

        var leaving = app.ClickReturnToBrowserAsync();
        await WaitForOwnedDialogAsync(app);
        AssertSaveCanvasUnchanged(app, original, source, dirty: true);
        await app.ClickDialogAsync(outcome == "cancel" ? Strings.Confirm_Cancel : Strings.AnnotationToolbar_Save,
            Strings.LeaveDocument_Title);
        if (outcome == "fail")
        {
            var error = await WaitForOwnedDialogAsync(app);
            Assert.Contains(error.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text is { } message && message.Contains(target, StringComparison.Ordinal));
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            await app.ClickDialogAsync("确定", Strings.LeaveDocument_ErrorTitle);
        }
        await leaving;

        if (outcome == "commit")
        {
            Assert.False(app.Editor.IsVisible);
            Assert.True(app.Browser.IsVisible);
            Assert.Equal(target, app.Browser.SelectedPath);
            AssertSavedAnnotations(target, original);
        }
        else
        {
            AssertSaveCanvasUnchanged(app, original, source, dirty: true);
            Assert.False(File.Exists(target));
        }
    }

    private static async Task AddSaveRegressionAnnotationsAsync(DesktopFixture app)
    {
        var model = app.Editor.Model;
        model.Zoom = 2;
        app.Draw(EditorTool.Rectangle, new Point(4, 4), new Point(29, 18));
        app.Draw(EditorTool.Highlight, new Point(33, 8), new Point(57, 23));
        model.ActiveTool = EditorTool.Text;
        app.Click(7, 29);
        var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
        Assert.Single(canvas.Children.OfType<TextBox>()).Text = "字";
        Assert.True(await app.Editor.Workspace.TryCommitActiveEditAsync(app.Ct));
        model.ActiveTool = EditorTool.Select;
        Dispatcher.UIThread.RunJobs();
        Assert.Collection(app.Core.Annotations,
            a => Assert.IsType<RectangleAnnotation>(a),
            a => Assert.NotNull(Assert.IsType<HighlightAnnotation>(a).EffectBitmap),
            a => Assert.Equal("字", Assert.IsType<TextAnnotation>(a).Text));
    }

    private static Task ClickSaveButton(DesktopFixture app, bool saveAs)
    {
        PressSaveButton(app, saveAs);
        return (saveAs ? app.Editor.Model.SaveAsCommand : app.Editor.Model.SaveCommand).ExecutionTask
            ?? throw new InvalidOperationException("单击保存按钮未触发命令。");
    }

    private static void PressSaveButton(DesktopFixture app, bool saveAs)
    {
        var toolbar = Assert.Single(app.Editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var button = toolbar.FindControl<Button>(saveAs ? "SaveImageAsButton" : "SaveImageButton")!;
        Assert.True(button.IsEffectivelyEnabled);
        var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), app.Editor)!.Value;
        app.Editor.MouseDown(center, MouseButton.Left);
        app.Editor.MouseUp(center, MouseButton.Left);
    }

    private static async Task<Window> WaitForOwnedDialogAsync(DesktopFixture app)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            if (app.Editor.OwnedWindows.FirstOrDefault(window => window.IsVisible) is { } dialog)
                return dialog;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed record SaveCanvas(Annotation[] Annotations, long Revision, SKBitmap Source, SKColor[] Pixels);

    private static SaveCanvas SnapshotSaveCanvas(DesktopFixture app)
    {
        var source = app.Core.SourceImage!;
        var pixels = CaptureLiveCanvas(app);
        Assert.False(pixels.AsSpan().SequenceEqual(source.Pixels));
        return new SaveCanvas(app.Core.Annotations.ToArray(), app.Core.Revision, source, pixels);
    }

    private static void AssertSaveCanvasUnchanged(DesktopFixture app, SaveCanvas expected, string path, bool dirty)
    {
        Assert.True(app.Editor.IsVisible);
        Assert.Equal(path, app.Editor.Model.ImageFilePath);
        Assert.Equal(dirty, app.Editor.Model.IsDirty);
        Assert.Equal(expected.Revision, app.Core.Revision);
        Assert.Same(expected.Source, app.Core.SourceImage);
        Assert.Equal(expected.Annotations, app.Core.Annotations);
        var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
        Assert.Equal(expected.Annotations, canvas.Children.Where(c => c.IsEffectivelyVisible).Select(c => c.Tag));
        Assert.Equal(expected.Pixels, CaptureLiveCanvas(app));
    }

    private static SKColor[] CaptureLiveCanvas(DesktopFixture app)
    {
        Dispatcher.UIThread.RunJobs();
        var canvas = app.Editor.Workspace.FindControl<Grid>("CanvasContainer")!;
        Assert.True(canvas.IsEffectivelyVisible);
        // 渲染当前挂载的画布，使用原图坐标消除窗口亚像素偏移。
        var source = app.Core.SourceImage!;
        using var frame = new RenderTargetBitmap(new PixelSize(source.Width, source.Height), new Vector(96, 96));
        frame.Render(canvas);
        using var png = new MemoryStream();
        frame.Save(png, PngBitmapEncoderOptions.Default);
        png.Position = 0;
        using var rendered = SKBitmap.Decode(png);
        return rendered.Pixels;
    }

    private static void AssertSavedAnnotations(string target, SaveCanvas canvas)
    {
        var project = ReadProject(target);
        Assert.Equal(canvas.Annotations.Select(a => a.Id), ReadTrace(project).Annotations.Select(a => a.Id));
        Assert.NotEqual(project.BaseImage!.ComputeSha256(), project.Composite!.ComputeSha256());
    }

    private sealed class PendingSaveDialogs : ISaveDialogs
    {
        internal TaskCompletionSource UpgradeShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource PickerShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SaveDecision> Upgrade { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SaveTarget?> Target { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct)
        {
            UpgradeShown.TrySetResult();
            return Upgrade.Task.WaitAsync(ct);
        }

        public Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct)
        {
            PickerShown.TrySetResult();
            return Target.Task.WaitAsync(ct);
        }

        public Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
            throw new InvalidOperationException("不应要求覆盖。");
        public Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct) =>
            throw new InvalidOperationException("不应尝试覆盖源图。");
        public Task<bool> CorrectExtensionAsync(CancellationToken ct) =>
            throw new InvalidOperationException("目标扩展名应有效。");

        internal void Close()
        {
            Upgrade.TrySetResult(SaveDecision.Cancel);
            Target.TrySetResult(null);
        }
    }
}
