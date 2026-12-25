using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaTheory]
    [InlineData("draw")]
    [InlineData("pan")]
    [InlineData("move")]
    [InlineData("resize")]
    [InlineData("box")]
    [InlineData("list")]
    public async Task SaveAndSwitchProtectActiveGesturesAndExternalCaptureLossCleansUp(string gesture)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        string next = app.WriteRaster("next.png");
        await app.StartAsync(source);
        var model = app.Editor.Model;
        model.Zoom = 2;
        app.Draw(EditorTool.Rectangle, new Point(5, 5), new Point(31, 22));
        app.Draw(EditorTool.Arrow, new Point(35, 25), new Point(51, 38));
        model.ActiveTool = gesture == "draw" ? EditorTool.Rectangle : EditorTool.Select;
        app.Click(17, 13);

        var view = app.Editor.Workspace;
        var layer = view.FindControl<Border>("InteractionCaptureLayer")!;
        var canvas = view.FindControl<Canvas>("AnnotationCanvas")!;
        var overlay = view.FindControl<Canvas>("OverlayCanvas")!;
        var list = view.FindControl<AnnotationListPanel>("AnnotationList")!;
        var grip = list.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("annotation-grip"));
        var handle = overlay.Children.OfType<Border>().Single(border => Equals(border.Tag, "BottomRight"));
        Point start = gesture switch
        {
            "list" => Center(grip),
            "resize" => Center(handle),
            "move" => canvas.TranslatePoint(new Point(17, 13), app.Editor)!.Value,
            _ => canvas.TranslatePoint(new Point(4, 39), app.Editor)!.Value
        };
        var button = gesture == "pan" ? MouseButton.Middle : MouseButton.Left;
        var modifier = gesture == "pan" ? RawInputModifiers.MiddleMouseButton : RawInputModifiers.LeftMouseButton;
        long revision = app.Core.Revision;
        var end = start + new Vector(15, 11);
        IPointer? pointer = null;
        void RememberPointer(object? sender, PointerPressedEventArgs e) => pointer = e.Pointer;
        app.Editor.AddHandler(InputElement.PointerPressedEvent, RememberPointer, RoutingStrategies.Tunnel);
        Assert.True(view.Focus());
        app.Editor.MouseDown(start, button);
        app.Editor.MouseMove(end, modifier);
        try
        {
            Assert.NotNull(pointer);
            var capture = gesture == "list" ? grip : layer;
            Assert.Same(capture, pointer.Captured);
            app.Editor.KeyPress(Key.S, RawInputModifiers.Control | modifier, PhysicalKey.S, "s");
            await model.SaveCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            await app.Windows.EnqueueAsync(NavigationReason.OpenFile, next).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            Assert.Equal(source, model.ImageFilePath);
            // 切换被挡下的提示（无标题）接在保存失败提示之后。
            AssertSaveBlockedToast(model, Strings.Save_ActiveGesture);
            model.Toast.Dismiss();
            Assert.Equal(Strings.Save_ActiveGesture, model.NotificationMessage);
            Assert.Null(model.Toast.Current!.Content.Title);
            Assert.Equal(0, app.Dialogs.Upgrades);
            Assert.Empty(app.Editor.OwnedWindows);
            Assert.Same(capture, pointer.Captured);

            pointer.Capture(view);
            Assert.Same(view, pointer.Captured);
            Assert.False(layer.IsVisible);
            Assert.False(list.HasDragCapture);
            Assert.Null(view.GetPersistenceBlockReason());
            Assert.Equal(2, app.Core.Annotations.Count);
            Assert.Equal(revision + (gesture is "move" or "resize" ? 1 : 0), app.Core.Revision);
        }
        finally
        {
            app.Editor.MouseUp(end, button);
            app.Editor.RemoveHandler(InputElement.PointerPressedEvent, RememberPointer);
        }

        await app.SaveWithKeyboardAsync();
        Assert.True(File.Exists(Path.ChangeExtension(source, ".ftif")));

        Point Center(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), app.Editor)!.Value;
    }

    [AvaloniaTheory]
    [InlineData("upgrade", false)]
    [InlineData("upgrade", true)]
    [InlineData("overwrite", false)]
    [InlineData("overwrite", true)]
    [InlineData("leave", false)]
    [InlineData("leave", true)]
    public async Task EscapeReleasedInTheEditorAfterCancellingAModalDoesNotClearSelectionOrRequestClose(
        string dialogKind, bool selected)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("source.png");
        await app.StartAsync(source, useRealSaveDialogs: true);
        app.Draw(EditorTool.Rectangle, new Point(4, 4), new Point(32, 25));
        app.Editor.Model.ActiveTool = EditorTool.Select;
        if (selected) app.Click(16, 16);
        var originalSelection = app.Core.SelectedAnnotation;
        Assert.Equal(selected, originalSelection is not null);

        var dialogs = new EditorSaveDialogs(app.Editor);
        Task operation = dialogKind switch
        {
            "upgrade" => app.Editor.Model.SaveCommand.ExecuteAsync(null),
            "overwrite" => dialogs.ConfirmOverwriteAsync(source, app.Ct),
            _ => app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null)
        };
        var modal = await WaitForOwnedDialogAsync(app);
        modal.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        await operation.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.False(modal.IsVisible);
        Assert.True(app.Editor.Workspace.Focus());
        app.Editor.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.True(app.Editor.IsVisible);
        Assert.Empty(app.Editor.OwnedWindows);
        Assert.Same(originalSelection, app.Core.SelectedAnnotation);
        Assert.Equal(source, app.Editor.Model.ImageFilePath);

        if (selected)
        {
            app.Editor.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            app.Editor.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Null(app.Core.SelectedAnnotation);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyNumberSettingsMigrateOnExitWithOrWithoutCreatingANumber(bool createNumber)
    {
        await using var app = new DesktopFixture();
        var store = app.OpenSettings();
        await store.SaveAsync(new AppSettings(), app.Ct);
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(store.SettingsPath, app.Ct))!;
        settings["tools"]!["number"]!["strokeColor"] = "#FF223344";
        settings["tools"]!["number"]!["bold"] = false;
        settings["tools"]!["number"]!["showTail"] = false;
        await File.WriteAllTextAsync(store.SettingsPath, settings.ToJsonString(), app.Ct);

        string source = app.WriteRaster("source.png");
        await app.StartAsync(source, reuseSavedSettings: true);
        if (createNumber)
        {
            app.Editor.Model.ActiveTool = EditorTool.Step;
            app.Click(24, 24);
            var number = Assert.IsType<NumberAnnotation>(Assert.Single(app.Core.Annotations));
            Assert.Equal(StrokeToolSettings.Transparent, number.StrokeColor);
            Assert.True(number.IsBold);
            Assert.False(number.TailEnabled);
            await app.SaveWithKeyboardAsync();
        }

        await app.Windows.EnqueueAsync(NavigationReason.Exit, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        await app.WaitForExitAsync();
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(store.SettingsPath, app.Ct))!["tools"]!["number"]!;
        Assert.Equal(StrokeToolSettings.Transparent, saved["strokeColor"]!.GetValue<string>());
        Assert.True(saved["bold"]!.GetValue<bool>());
        Assert.False(saved["showTail"]!.GetValue<bool>());
    }

    [AvaloniaTheory]
    [InlineData(7f, 3, 5)]
    [InlineData(50f, 0, 50)]
    [InlineData(3.5f, 3, 50)]
    public async Task LegacyNumberStyleAndNonPresetWidthsAndRadiiSurviveSelectionAndProjectSave(
        float strokeWidth, int textWidth, int radius)
    {
        await using var app = new DesktopFixture();
        var rectangle = Rectangle(SKColors.Blue);
        rectangle.StrokeWidth = strokeWidth;
        rectangle.CornerRadius = radius;
        var text = new TextAnnotation
        {
            StartPoint = new(5, 3),
            EndPoint = new(22, 14),
            Text = "旧文字",
            BackgroundBorder = true,
            BackgroundBorderWidth = textWidth
        };
        var number = new NumberAnnotation
        {
            Number = 1,
            StartPoint = new(42, 20),
            StrokeWidth = 3,
            StrokeColor = "#FF223344",
            IsBold = false
        };
        var pixels = PersistenceFixture.Pixels;
        string project = Path.Combine(app.Root, "legacy.ftif");
        using (var output = File.Create(project))
        {
            byte[] trace = PersistenceFixture.Trace(pixels.Width, pixels.Height, [rectangle, text, number]);
            FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                trace, PersistenceFixture.DefaultDpi, "0.1.0"), new FtifWriteOptions(Limits), app.Ct);
        }
        await app.StartAsync(project);
        var toolbar = Assert.Single(app.Editor.GetVisualDescendants().OfType<AnnotationToolbar>());
        var rows = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!.FindControl<StackPanel>("Rows")!;
        long revision = app.Core.Revision;

        Select(rectangle.Id);
        var width = toolbar.FindControl<WidthPickerDropdown>("StrokeWidthPicker")!;
        Assert.Equal(strokeWidth, width.SelectedWidth);
        Assert.Equal($"{strokeWidth} 像素", ToolTip.GetTip(width.FindControl<Button>("DropdownButton")!));
        Assert.Equal(radius, toolbar.FindControl<CornerRadiusPickerDropdown>("CornerRadiusPicker")!.SelectedCornerRadius);
        Select(text.Id);
        var backgroundWidth = toolbar.FindControl<WidthPickerDropdown>("TextBorderWidthPicker")!;
        Assert.True(backgroundWidth.IsEffectivelyVisible);
        Assert.Equal(textWidth, backgroundWidth.SelectedWidth);
        Assert.Equal(textWidth == 0, backgroundWidth.FindControl<TextBlock>("ZeroWidthPreview")!.IsEffectivelyVisible);
        Select(number.Id);
        Assert.Equal(revision, app.Core.Revision);
        Assert.False(app.Editor.Model.IsDirty);

        var rendered = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<StepControl>());
        Assert.Equal(number.StrokeColor, rendered.Annotation!.StrokeColor);
        Assert.False(rendered.Annotation.IsBold);
        app.Editor.Model.FontSize = 34;
        app.Editor.Model.FillColor = "#FF556677";
        Assert.True(app.Editor.Model.IsDirty);
        await app.SaveWithKeyboardAsync();

        var saved = ReadTrace(ReadProject(project)).Annotations;
        var savedRect = Assert.IsType<RectangleAnnotation>(saved.Single(a => a.Id == rectangle.Id));
        Assert.Equal(strokeWidth, savedRect.StrokeWidth);
        Assert.Equal(radius, savedRect.CornerRadius);
        Assert.Equal(textWidth, Assert.IsType<TextAnnotation>(saved.Single(a => a.Id == text.Id)).BackgroundBorderWidth);
        var savedNumber = Assert.IsType<NumberAnnotation>(saved.Single(a => a.Id == number.Id));
        Assert.Equal(number.StrokeColor, savedNumber.StrokeColor);
        Assert.Equal(3, savedNumber.StrokeWidth);
        Assert.False(savedNumber.IsBold);
        Assert.Equal(34, savedNumber.FontSize);
        Assert.Equal("#FF556677", savedNumber.FillColor);

        void Select(Guid id)
        {
            var row = Assert.IsType<Border>(Assert.Single(rows.Children, item => Equals(item.Tag, id)));
            var label = Assert.IsType<ToggleButton>(Assert.IsType<Grid>(row.Child).Children[1]);
            label.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(id, app.Core.SelectedAnnotation?.Id);
        }
    }
}
