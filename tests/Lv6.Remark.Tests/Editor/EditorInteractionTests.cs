using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Persistence;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>通过 Avalonia 无头窗口验证编辑入口和合成像素。</summary>
public sealed partial class EditorInteractionTests
{
    [AvaloniaFact]
    public void PropertyPanelFollowsSelectionAndExposesInlineChoices()
    {
        using var editor = new EditorFixture();
        var rectangle = new RectangleAnnotation { StartPoint = new(8, 8), EndPoint = new(44, 44), FillColor = "#FFFF0000" };
        var ellipse = new EllipseAnnotation { StartPoint = new(52, 12), EndPoint = new(86, 46), FillColor = "#FF00FF00" };
        editor.LoadAnnotations(rectangle, ellipse);

        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var title = toolbar.FindControl<TextBlock>("PropertyPanelTitle")!;
        editor.Vm.ActiveTool = EditorTool.Select;
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Select, title.Text);
        editor.Click(24, 24);
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Rectangle, title.Text);
        editor.Click(68, 28);
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Ellipse, title.Text);
        Assert.Null(toolbar.FindControl<Expander>("ShadowOptions"));

        editor.Click(4, 4);
        editor.Vm.ActiveTool = EditorTool.Text;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Text, title.Text);
        Assert.False(toolbar.FindControl<Grid>("StrokeWidthRow")!.IsEffectivelyVisible);
        var alignment = toolbar.FindControl<StackPanel>("TextAlignmentChoices")!.Children.Cast<RadioButton>().ToArray();
        Assert.Equal(3, alignment.Length);
        Assert.All(alignment, button => Assert.True(button.IsEffectivelyVisible));
        alignment[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(TextHorizontalAlignment.Right, editor.Vm.SelectedTextHorizontalAlignment);
        Assert.Equal(alignment[2], Assert.Single(alignment, button => button.IsChecked == true));

        editor.Vm.ActiveTool = EditorTool.SpeechBalloon;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(toolbar.GetVisualDescendants().OfType<Button>(), button => button.Name == "SpeechBalloonTailButton");
        Assert.Null(toolbar.FindControl<Panel>("ShadowProperties"));

        editor.Vm.ActiveTool = EditorTool.Blur;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(Strings.Review_RegionEffects, title.Text);
        Assert.Equal(Strings.Review_EffectExplanation, toolbar.FindControl<TextBlock>("EffectExplanation")!.Text);
        Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, toolbar.FindControl<ScrollViewer>("PropertyPanelScroller")!.VerticalScrollBarVisibility);
        Assert.False(toolbar.FindControl<ScrollViewer>("PropertyPanelScroller")!.AllowAutoHide);
        var modes = toolbar.FindControl<Panel>("EffectModeChoices")!.Children.Cast<RadioButton>().ToArray();
        Assert.Equal(3, modes.Length);
        modes[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, editor.Vm.EffectModeIndex);
        Assert.Equal(modes[1], Assert.Single(modes, button => button.IsChecked == true));
        modes[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(2, editor.Vm.EffectModeIndex);
        Assert.False(toolbar.FindControl<StrengthSlider>("EffectStrengthSlider")!.IsVisible);
        Assert.Equal(modes[2], Assert.Single(modes, button => button.IsChecked == true));
    }

    [AvaloniaFact]
    public void PropertyPanelTitleFollowsControlClickSelectionCount()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(
            new RectangleAnnotation { StartPoint = new(8, 8), EndPoint = new(34, 40), FillColor = "#FFFF0000" },
            new EllipseAnnotation { StartPoint = new(40, 8), EndPoint = new(64, 40), FillColor = "#FF00FF00" },
            new NumberAnnotation { StartPoint = new(76, 62) });
        editor.Vm.ActiveTool = EditorTool.Select;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var title = toolbar.FindControl<TextBlock>("PropertyPanelTitle")!;

        editor.Click(20, 24);
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Rectangle, title.Text);
        editor.Click(52, 24, RawInputModifiers.Control);
        Assert.Equal("已选 2 个", title.Text);
        editor.Click(76, 62, RawInputModifiers.Control);
        Assert.Equal("已选 3 个", title.Text);
        editor.Click(20, 24, RawInputModifiers.Control);
        Assert.Equal("已选 2 个", title.Text);
        editor.Click(76, 62, RawInputModifiers.Control);
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Ellipse, title.Text);
        editor.Click(20, 24, RawInputModifiers.Control);
        editor.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        editor.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        Assert.Equal(Strings.ToolbarCustomizationItemViewModel_Select, title.Text);
        Assert.False(editor.Core.CanUndo);
    }

    [AvaloniaFact]
    public void DeleteThenUndoRestoresSelectionAndHandles()
    {
        using var editor = new EditorFixture();
        var rectangle = EditorCoreTests.Rectangle(SKColors.Red);
        editor.LoadAnnotations(rectangle);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(24, 25);
        Assert.Equal(rectangle.Id, editor.Core.SelectedAnnotation?.Id);

        editor.Window.KeyPress(Key.Delete, RawInputModifiers.Shift, PhysicalKey.Delete, "");
        Assert.Equal(rectangle.Id, Assert.Single(editor.Core.Annotations).Id);
        Assert.Equal(rectangle.Id, editor.Core.SelectedAnnotation?.Id);

        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Dispatcher.UIThread.RunJobs();
        Assert.Null(editor.Core.SelectedAnnotation);
        Assert.False(editor.Vm.HasSelectedAnnotation);

        editor.Window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(rectangle.Id, editor.Core.SelectedAnnotation?.Id);
        Assert.True(editor.Vm.HasSelectedAnnotation);
        var overlay = editor.View.FindControl<Canvas>("OverlayCanvas")!;
        Assert.Contains(overlay.Children, handle => Equals(handle.Tag, "TopLeft"));

        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Assert.Empty(editor.Core.Annotations);
    }

    [AvaloniaFact]
    public void TransparentHighlightRoundTripsAndLeavesBasePixelsUnchanged()
    {
        using var editor = new EditorFixture();
        var source = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        var annotation = new HighlightAnnotation
        {
            StartPoint = new(8, 8),
            EndPoint = new(50, 40),
            FillColor = "Transparent"
        };
        var utf8 = PersistenceFixture.Trace(source.Width, source.Height, [annotation]);
        var trace = PersistenceFixture.Serializer.Deserialize(utf8, new TraceCanvas(source.Width, source.Height),
            PersistenceFixture.Limits);
        editor.LoadAnnotations(trace.Annotations.ToArray());

        var composite = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, CancellationToken.None);

        Assert.Equal("Transparent", Assert.IsType<HighlightAnnotation>(Assert.Single(trace.Annotations)).FillColor);
        Assert.Equal(source.ComputeSha256(), composite.ComputeSha256());
    }

    [AvaloniaFact]
    public async Task CopyFailureLeavesTheErrorAndRetiredShortcutStaysInactive()
    {
        using var editor = new EditorFixture();
        editor.View.ConfigureDocumentCopy(_ => throw new InvalidDataException("测试捕获失败"));
        editor.Window.ConfigureNavigation((_, _) => Task.CompletedTask);
        var navigation = Assert.Single(editor.Window.GetVisualDescendants().OfType<Button>(),
            button => button.Name == "ReturnToBrowserButton");
        Dispatcher.UIThread.RunJobs();
        Assert.True(navigation.Focus());
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        editor.Window.KeyPress(Key.P, RawInputModifiers.None, PhysicalKey.P, "p");
        Assert.Equal(EditorTool.Rectangle, editor.Vm.ActiveTool);

        await editor.Vm.CopyCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("无法复制成图。", editor.Vm.NotificationMessage);
        Assert.DoesNotContain(editor.Vm.ToolItems, item => item.Hotkey == Key.P);
    }

    [AvaloniaFact]
    public void EffectSliderDragCreatesOneUndoStep()
    {
        using var editor = new EditorFixture();
        var effect = new BlurAnnotation { StartPoint = new(8, 8), EndPoint = new(56, 56), Amount = 8 };
        editor.LoadAnnotations(effect);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(22, 23);
        var selected = Assert.IsType<BlurAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(effect.Id, selected.Id);
        var slider = Assert.Single(editor.View.GetVisualDescendants().OfType<StrengthSlider>(),
            control => control.IsEffectivelyVisible).Slider;
        var start = slider.TranslatePoint(new Point(slider.Bounds.Width * 0.3, slider.Bounds.Height / 2), editor.Window);
        var end = slider.TranslatePoint(new Point(slider.Bounds.Width * 0.85, slider.Bounds.Height / 2), editor.Window);
        Assert.NotNull(start);
        Assert.NotNull(end);

        editor.Window.MouseDown(start.Value, MouseButton.Left);
        for (int step = 1; step <= 8; step++)
        {
            var point = start.Value + (end.Value - start.Value) * (step / 8d);
            editor.Window.MouseMove(point, RawInputModifiers.LeftMouseButton);
        }
        editor.Window.MouseUp(end.Value, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.NotEqual(8, selected.Amount);

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(8, Assert.IsType<BlurAnnotation>(editor.Core.SelectedAnnotation).Amount);
    }

    [AvaloniaFact]
    public void Selection_CycleAtPointer_WrapAndReset()
    {
        using var editor = new EditorFixture();
        var bottom = EditorCoreTests.Rectangle(SKColors.Red);
        var middle = EditorCoreTests.Rectangle(SKColors.Green);
        var top = EditorCoreTests.Rectangle(SKColors.Blue);
        var separate = new RectangleAnnotation { StartPoint = new(56, 38), EndPoint = new(78, 70) };
        editor.LoadAnnotations(bottom, middle, top, separate);
        editor.Vm.ActiveTool = EditorTool.Select;

        editor.Click(24, 25);
        Assert.Equal(top.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Click(24, 25);
        Assert.Equal(middle.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        Assert.Equal(bottom.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
        Assert.Equal(top.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Click(65, 53);
        Assert.Equal(separate.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Click(24, 25);
        Assert.Equal(top.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Vm.DeleteSelectedCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        editor.Click(24, 25);
        Assert.Equal(middle.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(top.Id, editor.Core.SelectedAnnotation?.Id);
    }

    [AvaloniaFact]
    public void Toolbar_OneEffectTool_AndClipboardCreatesIndependentNumbers()
    {
        using var editor = new EditorFixture();
        var buttons = editor.View.GetVisualDescendants().OfType<Button>()
            .Where(x => x.Tag is EditorTool).ToArray();
        Assert.Equal(12, buttons.Length);
        Assert.DoesNotContain(buttons, x => x.Tag is EditorTool.Pixelate or EditorTool.Average);
        Assert.Single(buttons, x => x.Tag is EditorTool.Blur);
        var lower = new RectangleAnnotation { StartPoint = new(4, 4), EndPoint = new(50, 50) };
        var effect = new BlurAnnotation { StartPoint = new(8, 8), EndPoint = new(56, 56) };
        var upper = new NumberAnnotation { StartPoint = new(70, 56), Number = 3 };
        editor.LoadAnnotations(lower, effect, upper);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(22, 23);
        Assert.IsType<BlurAnnotation>(editor.Core.SelectedAnnotation);
        var mode = Assert.Single(editor.View.GetVisualDescendants().OfType<RadioButton>(),
            button => button.IsEffectivelyVisible && Equals(button.Content, Strings.PropertyPanel_Pixelate));
        mode.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(effect.Id, Assert.IsType<PixelateAnnotation>(editor.Core.Annotations[1]).Id);
        Assert.Equal(effect.Id, ((Annotation)editor.Canvas.Children[1].Tag!).Id);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(effect.Id, Assert.IsType<BlurAnnotation>(editor.Core.SelectedAnnotation).Id);

        editor.Click(70, 56);
        Assert.Equal(upper.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        Assert.Equal(4, Assert.IsType<NumberAnnotation>(editor.Core.Annotations[^1]).Number);
        editor.Vm.CopyAnnotationCommand.Execute(null);
        editor.Vm.PasteCommand.Execute(null);
        Assert.Equal(5, Assert.IsType<NumberAnnotation>(editor.Core.Annotations[^1]).Number);
        Assert.Equal(5, editor.Core.Annotations.Select(a => a.Id).Distinct().Count());
    }

    [AvaloniaFact]
    public void RectangleToolSelectsTopmostRectangleAndStillDrawsFromBlankCanvas()
    {
        using var editor = new EditorFixture();
        var lower = EditorCoreTests.Rectangle(SKColors.Red);
        var upper = EditorCoreTests.Rectangle(SKColors.Blue);
        var ellipse = new EllipseAnnotation
        {
            StartPoint = lower.StartPoint,
            EndPoint = lower.EndPoint,
            FillColor = "#FF00FF00"
        };
        editor.LoadAnnotations(lower, upper, ellipse);
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        long revision = editor.Core.Revision;

        editor.Click(24, 24);
        Assert.Equal(upper.Id, editor.Core.SelectedAnnotation?.Id);
        Assert.Equal(3, editor.Core.Annotations.Count);
        Assert.Equal(revision, editor.Core.Revision);

        editor.Vm.ActiveTool = EditorTool.Rectangle;
        editor.Drag(new Point(58, 46), new Point(77, 65));
        Assert.Equal(4, editor.Core.Annotations.Count);
        Assert.IsType<RectangleAnnotation>(editor.Core.Annotations[^1]);
        Assert.NotEqual(revision, editor.Core.Revision);
    }

    [AvaloniaFact]
    public void RectangleToolSwitchesToSelectAndExposesTheExistingRectangleForEditing()
    {
        using var editor = new EditorFixture();
        var rectangle = EditorCoreTests.Rectangle(SKColors.Blue);
        editor.LoadAnnotations(rectangle);
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        long revision = editor.Core.Revision;

        editor.Click(24, 24);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Equal(EditorTool.Select, editor.Core.ActiveTool);
        var selected = Assert.IsType<RectangleAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(rectangle.Id, selected.Id);
        Assert.Same(selected, editor.Vm.SelectedAnnotation);
        Assert.Equal(1, editor.Vm.SelectedAnnotationCount);
        Assert.Equal(Colors.Blue, editor.Vm.FillColorValue);
        var overlay = editor.View.FindControl<Canvas>("OverlayCanvas")!;
        var handles = overlay.Children.OfType<Border>().Where(handle => handle.IsEffectivelyVisible).ToArray();
        Assert.Equal(9, handles.Length);
        Assert.Contains(handles, handle => Equals(handle.Tag, "Rotate"));
        Assert.Same(selected, Assert.Single(editor.Core.Annotations));
        Assert.Equal(revision, editor.Core.Revision);
        Assert.False(editor.Core.CanUndo);

        editor.Vm.ActiveTool = EditorTool.Rectangle;
        editor.Drag(new Point(24, 24), new Point(36, 32));
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Equal(new SKPoint(22, 18), selected.StartPoint);
        editor.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
        Assert.Equal(new SKPoint(23, 18), selected.StartPoint);

        var menuPoint = editor.Canvas.TranslatePoint(new Point(42, 42), editor.Window)!.Value;
        editor.Window.MouseDown(menuPoint, MouseButton.Right);
        editor.Window.MouseUp(menuPoint, MouseButton.Right);
        Dispatcher.UIThread.RunJobs();
        var menu = Assert.IsType<ContextMenu>(editor.View.Resources["EditorContextMenu"]);
        Assert.True(menu.IsOpen);
        Assert.Same(selected, editor.Core.SelectedAnnotation);
        menu.Close();
        Assert.True(editor.View.Focus());

        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        var copy = Assert.IsType<RectangleAnnotation>(editor.Core.SelectedAnnotation);
        Assert.NotEqual(selected.Id, copy.Id);
        Assert.Equal(2, editor.Core.Annotations.Count);
        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Assert.Same(selected, Assert.Single(editor.Core.Annotations));
    }

    [AvaloniaFact]
    public void NumberInputCommitsOnEnterOrBlurAndSwapsWithOneUndo()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { Number = 1, StartPoint = new(23, 24) },
            new NumberAnnotation { Number = 2, StartPoint = new(71, 51) });
        editor.Vm.ActiveTool = EditorTool.Select;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var number = toolbar.FindControl<NumericUpDown>("NumberInput")!;
        Assert.False(number.IsEffectivelyVisible);

        editor.Click(23, 24);
        Assert.True(number.IsEffectivelyVisible);
        Assert.Equal(1m, number.Value);
        var input = Assert.Single(number.GetVisualDescendants().OfType<TextBox>());
        Assert.True(input.Focus());
        editor.Window.KeyPress(Key.N, RawInputModifiers.None, PhysicalKey.N, "n");
        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Equal(new[] { 1, 2 }, Numbers());

        input.Text = "2";
        Assert.Equal(new[] { 1, 2 }, Numbers());
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(new[] { 2, 1 }, Numbers());
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 1, 2 }, Numbers());
        Assert.Equal(1m, number.Value);
        Assert.False(editor.Core.CanUndo);

        Assert.True(input.Focus());
        input.Text = "25";
        Assert.True(editor.View.Focus());
        Assert.Equal(new[] { 25, 2 }, Numbers());
        Assert.True(input.Focus());
        editor.Window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
        Assert.Equal(new[] { 26, 2 }, Numbers());
        editor.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
        Assert.Equal(new[] { 25, 2 }, Numbers());
        Assert.Equal(new SKPoint(23, 24), editor.Core.SelectedAnnotation!.StartPoint);
        input.Text = "30";
        input.Text = "30x";
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(new[] { 1, 2 }, Numbers());
        Assert.Equal("1", input.Text);

        int[] Numbers() => editor.Core.Annotations.Cast<NumberAnnotation>().Select(a => a.Number).ToArray();
    }

    [AvaloniaFact]
    public async Task NumberPanelSpinKeepsTheInlineNumberEditorInSync()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { StartPoint = new(23, 24) },
            new NumberAnnotation { Number = 2, StartPoint = new(71, 51) });
        editor.Vm.ActiveTool = EditorTool.Step;
        editor.Click(23, 24);
        editor.Click(23, 24);
        var selected = Assert.IsType<NumberAnnotation>(editor.Core.SelectedAnnotation);
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(), input => input.Tag == selected);
        var number = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), input => !input.IsNextNumber);
        var increase = Assert.Single(number.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_IncreaseButton");
        increase.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("2", edit.Text);
        Assert.True(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));
        Assert.Equal(new[] { 2, 1 }, editor.Core.Annotations.Cast<NumberAnnotation>().Select(a => a.Number));
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 1, 2 }, editor.Core.Annotations.Cast<NumberAnnotation>().Select(a => a.Number));
        Assert.False(editor.Core.CanUndo);
    }

    [AvaloniaFact]
    public void NumberCopyAndDrawingCanContinueAfterRenumberingToTheMaximum()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { StartPoint = new(23, 24) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(23, 24);
        var input = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), number => !number.IsNextNumber)
            .GetVisualDescendants().OfType<TextBox>().Single();
        Assert.True(input.Focus());
        input.Text = "2147483647";
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(int.MaxValue - 1, Assert.IsType<NumberAnnotation>(Assert.Single(editor.Core.Annotations)).Number);

        Assert.True(editor.View.Focus());
        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        editor.Vm.ActiveTool = EditorTool.Step;
        editor.Click(72, 56, RawInputModifiers.Control);
        Assert.Equal(new[] { int.MaxValue - 1, 2, 3 }, editor.Core.Annotations.Cast<NumberAnnotation>().Select(n => n.Number));
    }

    [AvaloniaFact]
    public void NumberDuplicationAndPasteReportTheTraceCountLimit()
    {
        using var editor = new EditorFixture();
        int limit = PersistenceFixture.Limits.MaxAnnotations;
        var number = new NumberAnnotation { StartPoint = new(23, 24) };
        var rectangles = Enumerable.Range(1, limit - 1)
            .Select(_ => new RectangleAnnotation { StartPoint = new(70, 56), EndPoint = new(88, 72) });
        editor.LoadAnnotations([number, .. rectangles]);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(23, 24);
        Assert.Equal(number.Id, editor.Core.SelectedAnnotation?.Id);

        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        Assert.Equal(limit, editor.Core.Annotations.Count);
        Assert.Equal(Strings.EditorView_AnnotationLimitReached, editor.Vm.NotificationMessage);
        Assert.True(editor.Vm.CopyAnnotationCommand.CanExecute(null));
        editor.Vm.CopyAnnotationCommand.Execute(null);
        editor.Window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
        Assert.Equal(limit, editor.Core.Annotations.Count);
        Assert.Equal(Strings.EditorView_AnnotationLimitReached, editor.Vm.NotificationMessage);
        Assert.False(editor.Core.CanUndo);
    }

    [AvaloniaFact]
    public async Task LegacyNumberItalicStillRendersAndOpensInTheInlineEditor()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { Number = 8, FontSize = 42, StartPoint = new(45, 37) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(45, 37);
        using var upright = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        editor.LoadAnnotations(new NumberAnnotation { Number = 8, FontSize = 42, StartPoint = new(45, 37), IsItalic = true });
        editor.Click(45, 37);
        Assert.True(Assert.IsType<StepControl>(Assert.Single(editor.Canvas.Children)).Annotation!.IsItalic);
        using var italic = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.NotEqual(upright.Pixels, italic.Pixels);

        editor.Click(85, 68);
        editor.Vm.ActiveTool = EditorTool.Step;
        editor.Click(45, 37);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Empty(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>());
        editor.Click(45, 37);
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(),
            input => input.Tag == editor.Core.SelectedAnnotation && input is AnnotationTextBox);
        Assert.Equal(FontStyle.Italic, edit.FontStyle);
        Assert.True(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));
        Assert.True(Assert.IsType<NumberAnnotation>(Assert.Single(editor.Core.Annotations)).IsItalic);
    }

    [AvaloniaFact]
    public async Task NumberToolEditsWithCurrentStyleAndSwapsInOneUndo()
    {
        using var editor = new EditorFixture();
        var first = new NumberAnnotation
        {
            Number = 1,
            StartPoint = new(25, 27),
            FontSize = 25,
            TextColor = "#FF2244FF",
            FillColor = "#BBFFAA00",
            StrokeColor = "#FF009900",
            StrokeWidth = 3,
            IsBold = false
        };
        var second = new NumberAnnotation { Number = 2, StartPoint = new(71, 51) };
        editor.LoadAnnotations(first, second);
        editor.Vm.ActiveTool = EditorTool.Step;

        editor.Click(25, 27);
        var liveFirst = Assert.IsType<NumberAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(first.Id, liveFirst.Id);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Empty(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>());
        Assert.Contains(editor.View.FindControl<Canvas>("OverlayCanvas")!.Children.OfType<Border>(),
            handle => Equals(handle.Tag, "StepTail") && handle.IsEffectivelyVisible);
        editor.Click(25, 27);
        var step = Assert.IsType<StepControl>(editor.Canvas.Children[0]);
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(), x => x.Tag == liveFirst);
        Assert.Equal(Color.Parse(first.TextColor), Assert.IsAssignableFrom<ISolidColorBrush>(edit.Foreground).Color);
        Assert.Equal(15, edit.FontSize);
        Assert.Equal(FontWeight.Normal, edit.FontWeight);
        Assert.Equal(new Thickness(first.TextPadding), edit.Padding);
        Assert.Equal(first.FillColor, step.Annotation?.FillColor);
        Assert.Equal(first.StrokeColor, step.Annotation?.StrokeColor);
        Assert.Equal(first.StrokeWidth, step.Annotation?.StrokeWidth);
        edit.Text = "2";
        Assert.True(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));
        Dispatcher.UIThread.RunJobs();

        var toolbar = editor.Vm.ToolbarAdapter;
        Assert.True(toolbar.HasSelectedNumber);
        Assert.Equal(2, toolbar.SelectedNumber);
        Assert.Equal(new[] { 2, 1 }, Numbers());
        Assert.Equal(new[] { first.Id, second.Id }, editor.Core.Annotations.Select(a => a.Id));
        Assert.Equal(first.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 1, 2 }, Numbers());
        Assert.False(editor.Core.CanUndo);
        Assert.Equal(1, toolbar.SelectedNumber);

        toolbar.SelectedNumber = 9;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 9, 2 }, Numbers());
        Assert.Equal(3, editor.Core.NumberCounter);
        Assert.Equal(9, toolbar.SelectedNumber);

        int[] Numbers() => editor.Core.Annotations.OfType<NumberAnnotation>().Select(a => a.Number).ToArray();
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Magnify, false)]
    [InlineData(EditorTool.Blur, false)]
    [InlineData(EditorTool.Blur, true)]
    public void RegionToolSelectsAnExistingMatchAndStillDrawsFromBlankCanvas(EditorTool tool, bool pixelate)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = tool;
        if (pixelate)
            editor.Vm.EffectModeIndex = 1;
        editor.Drag(new Point(8, 8), new Point(35, 32));
        var existing = Assert.Single(editor.Core.Annotations);

        editor.Click(22, 21);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Equal(existing.Id, editor.Core.SelectedAnnotation?.Id);
        Assert.Single(editor.Core.Annotations);

        editor.Vm.ActiveTool = tool;
        editor.Drag(new Point(58, 44), new Point(84, 69));
        Assert.Equal(2, editor.Core.Annotations.Count);
        var created = editor.Core.Annotations[^1];
        Assert.NotEqual(existing.Id, created.Id);
        Assert.Equal(pixelate ? EditorTool.Pixelate : tool, created.ToolType);
        Assert.Equal(new SKPoint(58, 44), created.StartPoint);
    }

    [AvaloniaFact]
    public void AverageModeCreatesAndSwitchesEffectWithoutChangingIdentityOrDefaults()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Blur;
        editor.Vm.EffectModeIndex = 2;
        editor.Drag(new Point(8, 8), new Point(35, 32));
        var average = Assert.IsType<AverageAnnotation>(Assert.Single(editor.Core.Annotations));
        var id = average.Id;
        Assert.Equal(Lv6.Remark.Core.Editor.EffectMode.Average, editor.Vm.Options.BlurEffectMode);

        editor.Click(22, 21);
        Assert.Equal(id, editor.Core.SelectedAnnotation?.Id);
        editor.Vm.EffectModeIndex = 1;
        Assert.Equal(id, Assert.IsType<PixelateAnnotation>(Assert.Single(editor.Core.Annotations)).Id);
        editor.Vm.EffectModeIndex = 2;
        Assert.Equal(id, Assert.IsType<AverageAnnotation>(Assert.Single(editor.Core.Annotations)).Id);
        Assert.Equal(id, ((Annotation)Assert.Single(editor.Canvas.Children).Tag!).Id);
        editor.Vm.UndoCommand.Execute(null);
        Assert.Equal(id, Assert.IsType<PixelateAnnotation>(Assert.Single(editor.Core.Annotations)).Id);
        editor.Vm.RedoCommand.Execute(null);
        Assert.Equal(id, Assert.IsType<AverageAnnotation>(Assert.Single(editor.Core.Annotations)).Id);
    }

    [AvaloniaFact]
    public void BalloonToolEditsWithExactTextColorAndKeepsTailAndBody()
    {
        using var editor = new EditorFixture();
        var balloon = new SpeechBalloonAnnotation
        {
            Text = "批注",
            StartPoint = new(12, 12),
            EndPoint = new(74, 54),
            FontSize = 19,
            IsBold = false,
            IsItalic = true,
            FontFamily = "SimHei",
            TextColor = "#FFEEEEEE",
            FillColor = "#CCFFFFFF",
            StrokeColor = "#FF00AA00",
            StrokeWidth = 3
        };
        editor.LoadAnnotations(balloon);
        editor.Vm.ActiveTool = EditorTool.SpeechBalloon;
        editor.Click(43, 35);

        var live = Assert.IsType<SpeechBalloonAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Empty(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>());
        Assert.Contains(editor.View.FindControl<Canvas>("OverlayCanvas")!.Children.OfType<Border>(),
            handle => Equals(handle.Tag, "Rotate") && handle.IsEffectivelyVisible);
        editor.Click(43, 35);
        var control = Assert.IsType<SpeechBalloonControl>(Assert.Single(editor.Canvas.Children));
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(), x => x.Tag == live);
        Assert.Equal(Color.Parse(balloon.TextColor), Assert.IsAssignableFrom<ISolidColorBrush>(edit.Foreground).Color);
        Assert.Equal(Color.Parse(balloon.TextColor),
            Assert.IsAssignableFrom<ISolidColorBrush>(Assert.Single(edit.GetVisualDescendants().OfType<TextPresenter>()).Foreground).Color);
        Assert.Equal(FontStyle.Italic, edit.FontStyle);
        Assert.Equal(FontWeight.Normal, edit.FontWeight);
        Assert.Equal(19, edit.FontSize);
        Assert.Equal(TextWrapping.Wrap, edit.TextWrapping);
        Assert.Equal(new Thickness(12), edit.Padding);
        Assert.Equal(balloon.FillColor, control.Annotation?.FillColor);
        Assert.Equal(balloon.StrokeColor, control.Annotation?.StrokeColor);
        Assert.Equal(3, control.Annotation?.StrokeWidth);
        Assert.True(control.Annotation?.IsTailVisible());
        var overlay = Assert.IsType<Canvas>(edit.Parent);
        Assert.Contains(overlay.Children, child => Equals(child.Tag, "BalloonTail"));
    }

    [AvaloniaFact]
    public async Task Text_BoxMeasureEditAndReload()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        editor.Click(14, 14);
        var textBox = Assert.Single(editor.Canvas.Children.OfType<TextBox>());
        Assert.Equal(new Thickness(8), textBox.Padding);
        Assert.Equal(new Thickness(2), textBox.BorderThickness);
        Assert.Equal(FontWeight.Bold, textBox.FontWeight);
        Assert.StartsWith("SimHei", textBox.FontFamily.Name);
        Assert.Equal(Colors.Red, Assert.IsAssignableFrom<ISolidColorBrush>(textBox.Foreground).Color);
        Assert.Equal(Colors.Red, Assert.IsAssignableFrom<ISolidColorBrush>(textBox.BorderBrush).Color);
        Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(textBox.Background).Color);
        Assert.False(editor.Vm.ToolbarAdapter.ShowThickness);
        var border = Assert.Single(textBox.GetVisualDescendants().OfType<Border>(),
            control => control.Name == "PART_BorderElement");
        Assert.Equal(Colors.Red, Assert.IsAssignableFrom<ISolidColorBrush>(border.BorderBrush).Color);
        Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(border.Background).Color);
        Assert.Equal(new Thickness(2), border.BorderThickness);
        textBox.Text = "请核对\n第②处";
        Dispatcher.UIThread.RunJobs();
        var editSize = new Size(textBox.Width, textBox.Height);
        Assert.True(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));

        var text = Assert.IsType<TextAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.Equal("请核对\n第②处", text.Text);
        Assert.Equal(editSize.Width, text.GetBounds().Width, 1);
        Assert.Equal(editSize.Height, text.GetBounds().Height, 1);
        var control = Assert.IsType<OutlinedTextControl>(Assert.Single(editor.Canvas.Children));
        var natural = OutlinedTextControl.MeasureNaturalSize(text);
        Assert.Equal(natural.Width, control.Width);
        Assert.Equal(natural.Height, control.Height);
        Assert.True(text.HitTest(new SKPoint(text.StartPoint.X + 3, text.StartPoint.Y + 3), 0));

        editor.Vm.TextBackgroundPadding = 14;
        editor.Vm.TextBackgroundBorder = false;
        Assert.Equal(14, text.BackgroundPadding);
        Assert.False(text.BackgroundBorder);
        Assert.Equal(0, text.StrokeWidth);
        editor.LoadAnnotations(text.Clone());
        var reloaded = Assert.IsType<TextAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.Equal(text.GetBounds(), reloaded.GetBounds());
        Assert.Equal(text.Text, reloaded.Text);
        Assert.Equal(text.BackgroundPadding, reloaded.BackgroundPadding);

        editor.Vm.ActiveTool = EditorTool.Text;
        var bounds = reloaded.GetBounds();
        var center = new Point(Math.Min(bounds.MidX, 75), Math.Min(bounds.MidY, 65));
        editor.Click(center.X, center.Y);
        Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
        Assert.Same(reloaded, editor.Core.SelectedAnnotation);
        Assert.Empty(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>());
        Assert.Contains(editor.View.FindControl<Canvas>("OverlayCanvas")!.Children.OfType<Border>(),
            handle => Equals(handle.Tag, "Rotate") && handle.IsEffectivelyVisible);
        editor.Click(center.X, center.Y);
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(),
            x => ReferenceEquals(x.Tag, reloaded));
        Dispatcher.UIThread.RunJobs();
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var topBar = toolbar.FindControl<ContentControl>("MainToolbarTrailingContentHost")!.Parent as Control;
        Assert.NotNull(topBar);
        var topBarBottom = topBar.TranslatePoint(new Point(0, topBar.Bounds.Height), editor.Window)!.Value.Y;
        var editTop = edit.TranslatePoint(default, editor.Window)!.Value.Y;
        Assert.True(editTop >= topBarBottom);
        var hit = editor.Window.InputHitTest(edit.TranslatePoint(new Point(12, 12), editor.Window)!.Value);
        Assert.Same(edit, (hit as Control)?.FindAncestorOfType<TextBox>(includeSelf: true));
        var presenter = Assert.Single(edit.GetVisualDescendants().OfType<TextPresenter>());
        Assert.Equal(2, presenter.TextLayout.TextLines.Count);
        Assert.Equal(OutlinedTextControl.MeasureNaturalSize(reloaded, edit.Width).Height,
            Math.Ceiling(presenter.TextLayout.Height + 2 * edit.Padding.Top));
        double heightBeforeStyle = edit.Height;
        editor.Vm.FontSize = 60;
        Assert.True(edit.Height > heightBeforeStyle);
        Assert.Equal(reloaded.GetBounds().Width, edit.Width);
        presenter.PreeditText = "pinyin";
        Assert.False(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));
        Assert.Equal("请核对\n第②处", reloaded.Text);
        presenter.PreeditText = null;
        edit.Text = "修改完成";
        Assert.True(await editor.View.TryCommitActiveEditAsync(CancellationToken.None));
        Assert.Equal("修改完成", reloaded.Text);
        editor.Vm.UndoCommand.Execute(null);
        Assert.Equal(text.Text, Assert.IsType<TextAnnotation>(Assert.Single(editor.Core.Annotations)).Text);
    }

    [AvaloniaFact]
    public void Effects_OnlySampleBase_DeleteMatchesControl()
    {
        var bitmap = new SKBitmap(96, 80);
        bitmap.Erase(SKColors.Transparent);
        using var editor = new EditorFixture(bitmap);
        var red = EditorCoreTests.Rectangle(SKColors.Red);
        var text = new TextAnnotation { Text = "A", FontSize = 12, StartPoint = new(10, 10), EndPoint = new(40, 40) };
        var blur = new BlurAnnotation { StartPoint = new(10, 10), EndPoint = new(40, 40), Amount = 3 };
        var mosaic = new PixelateAnnotation { StartPoint = new(10, 10), EndPoint = new(40, 40), Amount = 5 };
        editor.LoadAnnotations(red, text, blur, mosaic);
        using var withCover = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.Equal(0, withCover.GetPixel(24, 24).Alpha);

        editor.LoadAnnotations(red, blur, mosaic);
        using var withoutText = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.Equal(withoutText.Pixels, withCover.Pixels);
        editor.LoadAnnotations(red, blur, mosaic, text);
        using var uncovered = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.NotEqual(0, uncovered.GetPixel(24, 24).Alpha);
        Assert.Equal(0, editor.Core.SourceImage!.GetPixel(24, 24).Alpha);
    }

    [AvaloniaFact]
    public void Effects_ReorderChangesPixelsAndDeletingLowerEffectPreservesTop()
    {
        using var editor = new EditorFixture();
        var red = EditorCoreTests.Rectangle(SKColors.Red);
        var blur = new BlurAnnotation { StartPoint = new(8, 8), EndPoint = new(60, 58), Amount = 7 };
        var mosaic = new PixelateAnnotation { StartPoint = new(8, 8), EndPoint = new(60, 58), Amount = 13 };
        editor.LoadAnnotations(mosaic);
        using var expected = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        editor.LoadAnnotations(red, blur, mosaic);
        using var stacked = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.Equal(expected.Pixels, stacked.Pixels);

        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(24, 24);
        editor.Click(24, 24);
        Assert.Equal(blur.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Window.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(blur.Id, editor.Core.Annotations[^1].Id);
        using var reordered = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.NotEqual(stacked.GetPixel(32, 24), reordered.GetPixel(32, 24));

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        editor.Vm.DeleteSelectedCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(editor.Core.Annotations, annotation => annotation.Id == blur.Id);
        using var afterDelete = Assert.IsType<SKBitmap>(editor.View.GetSnapshot());
        Assert.Equal(expected.Pixels, afterDelete.Pixels);
    }

    [AvaloniaFact]
    public void Properties_SelectionDoesNotChangeDefaults_EditingRemembersOnlyThatTool()
    {
        using var editor = new EditorFixture();
        var old = EditorCoreTests.Rectangle(SKColors.Blue);
        old.StrokeWidth = 6;
        editor.LoadAnnotations(old);
        editor.Vm.ActiveTool = EditorTool.Select;
        var revision = editor.Core.Revision;
        editor.Click(24, 24);
        Assert.Equal(revision, editor.Core.Revision);
        Assert.True(editor.Vm.FillEnabled);

        editor.Vm.FillColorValue = Colors.Lime;
        editor.Vm.FillEnabled = false;
        Assert.Equal(0, SKColor.Parse(editor.Core.SelectedAnnotation!.FillColor).Alpha);
        editor.Vm.FillEnabled = true;
        Assert.Equal(SKColors.Lime, SKColor.Parse(editor.Core.SelectedAnnotation!.FillColor));

        editor.Vm.ActiveTool = EditorTool.Ellipse;
        Assert.Equal(0, editor.Vm.FillColorValue.A);
        Assert.Equal(4, editor.Vm.StrokeWidth);
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        Assert.Equal(Colors.Lime, editor.Vm.FillColorValue);
        Assert.Equal(4, editor.Vm.StrokeWidth);
        editor.Vm.ActiveTool = EditorTool.SpeechBalloon;
        Assert.Equal(Colors.White, editor.Vm.FillColorValue);
        Assert.Equal(Color.Parse("#EF4444"), editor.Vm.SelectedColorValue);
        Assert.Equal(2, editor.Vm.StrokeWidth);
    }

    [AvaloniaFact]
    public void EscapeCancelsDraftWithoutCreatingHistoryOrClosingEditor()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        editor.Click(14, 14);
        var draft = Assert.Single(editor.Canvas.Children.OfType<TextBox>());
        draft.Text = "未提交";
        editor.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        editor.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.Window.IsVisible);
        Assert.Empty(editor.Canvas.Children);
        Assert.Empty(editor.Core.Annotations);
        Assert.False(editor.Core.CanUndo);

        editor.Vm.ActiveTool = EditorTool.Rectangle;
        var start = editor.Canvas.TranslatePoint(new Point(14, 14), editor.Window)!.Value;
        var end = editor.Canvas.TranslatePoint(new Point(48, 41), editor.Window)!.Value;
        editor.Window.MouseDown(start, MouseButton.Left);
        editor.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        editor.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        editor.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        editor.Window.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.Window.IsVisible);
        Assert.Empty(editor.Canvas.Children);
        Assert.Empty(editor.Core.Annotations);
        Assert.False(editor.Core.CanUndo);
    }

    private sealed class EditorFixture : IDisposable
    {
        public EditorWindow Window { get; }
        public EditorView View { get; }
        public MainViewModel Vm { get; }
        public EditorCore Core => View.EditorCore;
        public Canvas Canvas { get; }

        public EditorFixture(SKBitmap? source = null)
        {
            Window = new EditorWindow(new ImageEditorOptions());
            // EditorWindow 不再应用 RememberWindowState 的 1280×720 默认尺寸
            //（ApplySavedWindowState 已删），Headless 下窗口停在 XAML 声明的 1280×800，
            // 画布垂直居中整体下移 40px，命中测试坐标与按 720 布局写死的用例不一致。
            // 显式钉回历史几何 1280×720。
            Window.Width = 1280;
            Window.Height = 720;
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            View = Assert.IsType<EditorView>(Window.FindControl<EditorView>("EditorViewControl"));
            Vm = Assert.IsType<MainViewModel>(Window.DataContext);
            Window.LoadImage(source ?? EditorCoreTests.CreateSource());
            Dispatcher.UIThread.RunJobs();
            // Headless 无渲染循环：图片内容交换后 ScrollViewer 的内容 arrange 停留在空内容
            // 时的 2×2（真实应用持续渲染不受影响），命中测试落不到画布上；
            // 重挂内容强制整个子树重新 measure+arrange。
            var canvasScroll = View.FindControl<ScrollViewer>("CanvasScrollViewer");
            if (canvasScroll?.Content is Visual canvasContent)
            {
                canvasScroll.Content = null;
                canvasScroll.UpdateLayout();
                canvasScroll.Content = canvasContent;
                canvasScroll.UpdateLayout();
            }
            // 打开图片固定按“适应窗口与 100% 中较小者”缩放；测试坐标按 100% 布局写死，这里固定回 100%。
            Vm.Zoom = 1.0;
            Dispatcher.UIThread.RunJobs();
            // 居中改偏移发生在 Render 优先级，Headless 需要 Render tick 才落地，否则命中测试坐标不一致（回归）。
            Window.CaptureRenderedFrame()?.Dispose();
            Dispatcher.UIThread.RunJobs();
            Window.CaptureRenderedFrame()?.Dispose();
            Dispatcher.UIThread.RunJobs();
            Canvas = Assert.IsType<Canvas>(View.FindControl<Canvas>("AnnotationCanvas"));
        }

        public void Click(double x, double y, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            var position = Canvas.TranslatePoint(new Point(x, y), Window);
            Assert.NotNull(position);
            Window.MouseDown(position.Value, MouseButton.Left, modifiers);
            Window.MouseUp(position.Value, MouseButton.Left, modifiers);
            Dispatcher.UIThread.RunJobs();
        }

        public void Drag(Point from, Point to, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            var start = Canvas.TranslatePoint(from, Window)!.Value;
            var end = Canvas.TranslatePoint(to, Window)!.Value;
            Window.MouseDown(start, MouseButton.Left, modifiers);
            Window.MouseMove(end, modifiers | RawInputModifiers.LeftMouseButton);
            Window.MouseUp(end, MouseButton.Left, modifiers);
            Dispatcher.UIThread.RunJobs();
        }

        public void LoadAnnotations(params Annotation[] annotations)
        {
            View.RestoreAnnotations(annotations);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            EditorView.ClearAnnotationClipboard();
            Window.CloseAfterApproval();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
