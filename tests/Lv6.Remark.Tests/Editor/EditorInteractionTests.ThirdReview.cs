using Lv6.Remark.Presentation.Views;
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
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed partial class EditorInteractionTests
{
    [AvaloniaFact]
    public void ControlDrawAndFreehandCanStartOnAnExistingAnnotation()
    {
        using var editor = new EditorFixture();
        var rectangle = new RectangleAnnotation
        {
            StartPoint = new(8, 8),
            EndPoint = new(70, 56),
            FillColor = "#FFFF0000"
        };
        editor.LoadAnnotations(rectangle);
        editor.Vm.ActiveTool = EditorTool.Rectangle;
        editor.Drag(new Point(18, 18), new Point(36, 36), RawInputModifiers.Control);
        Assert.Equal(2, editor.Core.Annotations.Count);
        Assert.Equal(rectangle.Id, editor.Core.Annotations[0].Id);
        Assert.NotEqual(rectangle.Id, editor.Core.Annotations[1].Id);

        var stroke = new FreehandAnnotation { Points = [new(10, 10), new(50, 50)] };
        editor.LoadAnnotations(stroke);
        editor.Vm.ActiveTool = EditorTool.Freehand;
        editor.Drag(new Point(20, 20), new Point(46, 22));
        Assert.Equal(2, editor.Core.Annotations.OfType<FreehandAnnotation>().Count());
        Assert.Equal(stroke.Id, editor.Core.Annotations[0].Id);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void RegionEffectHoverAndClickMatchAcrossModes(bool existingBlur)
    {
        using var editor = new EditorFixture();
        BaseEffectAnnotation effect = existingBlur ? new BlurAnnotation() : new PixelateAnnotation();
        using (effect)
        {
            effect.StartPoint = new(12, 12);
            effect.EndPoint = new(62, 54);
            editor.LoadAnnotations(effect);
        }
        editor.Vm.ActiveTool = EditorTool.Blur;
        editor.Vm.EffectModeIndex = existingBlur ? 1 : 0;

        editor.Window.MouseMove(editor.Canvas.TranslatePoint(new Point(38, 35), editor.Window)!.Value);
        Dispatcher.UIThread.RunJobs();
        var overlay = editor.View.FindControl<Canvas>("OverlayCanvas")!;
        Assert.Contains(overlay.Children.OfType<Avalonia.Controls.Shapes.Shape>(),
            outline => outline.StrokeDashArray?.Count == 2);
        editor.Click(38, 35);
        Assert.Equal(effect.Id, editor.Core.SelectedAnnotation?.Id);
        Assert.Equal(existingBlur ? 0 : 1, editor.Vm.EffectModeIndex);
        Assert.Single(editor.Core.Annotations);
    }

    [AvaloniaFact]
    public void NumberTailSwitchUpdatesDefaultsAndSelectionWhileBalloonTailStaysOn()
    {
        using var editor = new EditorFixture();
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var tail = toolbar.FindControl<ToggleButton>("NumberTailButton")!;
        editor.Vm.ActiveTool = EditorTool.Step;
        Dispatcher.UIThread.RunJobs();
        Assert.True(tail.IsEffectivelyVisible);
        Assert.True(tail.IsEffectivelyEnabled);
        Assert.True(tail.IsChecked);
        tail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(editor.Vm.Options.StepTail);
        Assert.False(tail.IsChecked);

        editor.Click(30, 30);
        var number = Assert.IsType<NumberAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.False(number.TailEnabled);
        tail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(number.TailEnabled);
        Assert.True(tail.IsChecked);

        editor.Vm.ActiveTool = EditorTool.SpeechBalloon;
        Dispatcher.UIThread.RunJobs();
        Assert.False(tail.IsEffectivelyVisible);
        Assert.DoesNotContain(toolbar.GetVisualDescendants().OfType<Button>(), button => button.Name == "SpeechBalloonTailButton");

        editor.LoadAnnotations(new SpeechBalloonAnnotation
        {
            StartPoint = new(15, 15),
            EndPoint = new(50, 40),
            TailEnabled = false,
            TailPoint = new(61, 50),
            TailPointInitialized = true
        });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(33, 24);
        editor.Drag(new(61, 50), new(78, 59));
        var balloon = Assert.IsType<SpeechBalloonAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.True(balloon.TailEnabled);
        Assert.Equal(new SKPoint(78, 59), balloon.TailPoint);
    }

    [AvaloniaFact]
    public async Task NextNumberFollowsCreationCopyAndSelectDoubleClickEdit()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Step;
        Assert.Equal(1, editor.Vm.NumberCounter);
        editor.Click(23, 24);
        Assert.Equal(2, editor.Vm.NumberCounter);
        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        Assert.Equal(3, editor.Vm.NumberCounter);

        var selected = Assert.IsType<NumberAnnotation>(editor.Core.SelectedAnnotation);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(selected.StartPoint.X, selected.StartPoint.Y);
        editor.Click(selected.StartPoint.X, selected.StartPoint.Y);
        var inline = Assert.Single(editor.View.GetVisualDescendants().OfType<TextBox>(),
            input => ReferenceEquals(input.Tag, selected));
        inline.Text = "9";
        Assert.True(await editor.View.TryCommitActiveEditAsync(TestContext.Current.CancellationToken));
        Assert.Equal(9, selected.Number);
        Assert.Equal(3, editor.Vm.NumberCounter);
        editor.Vm.UndoCommand.Execute(null);
        Assert.Equal(3, editor.Vm.NumberCounter);
    }

    [AvaloniaTheory]
    [InlineData(1, "0", "1")]
    [InlineData(1, "001", "1")]
    [InlineData(2147483646, "2147483647", "2147483646")]
    public void NumberInputNormalizesSameValueAndEscapeRestores(int number, string text, string expected)
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(new NumberAnnotation { Number = number, StartPoint = new(23, 24) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(23, 24);
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), input => !input.IsNextNumber);
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());

        Assert.True(input.Focus());
        input.Text = text;
        Assert.True(editor.View.Focus());
        Assert.Equal(expected, input.Text);
        Assert.False(DataValidationErrors.GetHasErrors(spinner));

        Assert.True(input.Focus());
        input.Text = "2";
        editor.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        editor.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        Assert.Equal(expected, input.Text);
        Assert.Equal(number, Assert.IsType<NumberAnnotation>(editor.Core.SelectedAnnotation).Number);
        Assert.False(editor.Core.CanUndo);
    }

    [AvaloniaFact]
    public void ControlClickSelectionNudgesAndDeletesWithOneUndoEach()
    {
        using var editor = new EditorFixture();
        var first = new NumberAnnotation { Number = 1, FontSize = 20, StartPoint = new(20, 24) };
        var second = new NumberAnnotation { Number = 2, FontSize = 20, StartPoint = new(52, 24) };
        var third = new NumberAnnotation { Number = 3, FontSize = 20, StartPoint = new(76, 62) };
        editor.LoadAnnotations(first, second, third);
        editor.Vm.ActiveTool = EditorTool.Select;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var hint = toolbar.FindControl<TextBlock>("MultipleSelectionHint")!;

        editor.Click(20, 24);
        Assert.False(hint.IsEffectivelyVisible);
        editor.Click(52, 24, RawInputModifiers.Control);
        Assert.True(hint.IsEffectivelyVisible);
        Assert.Equal(Strings.PropertyPanel_MultipleSelectionHint, hint.Text);
        Assert.True(editor.Vm.DeleteSelectedCommand.CanExecute(null));

        editor.Window.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.ArrowRight, "");
        Assert.Equal(new[] { new SKPoint(30, 24), new SKPoint(62, 24), third.StartPoint },
            editor.Core.Annotations.Select(annotation => annotation.StartPoint));

        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Dispatcher.UIThread.RunJobs();
        var survivor = Assert.IsType<NumberAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.Equal(third.Id, survivor.Id);
        Assert.Equal(1, survivor.Number);
        Assert.Single(editor.Canvas.Children);
        Assert.False(hint.IsEffectivelyVisible);

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, editor.Core.Annotations.Select(annotation => annotation.Id));
        Assert.Equal(new[] { 1, 2, 3 }, editor.Core.Annotations.Cast<NumberAnnotation>().Select(annotation => annotation.Number));
        Assert.Equal(new[] { new SKPoint(30, 24), new SKPoint(62, 24), third.StartPoint },
            editor.Core.Annotations.Select(annotation => annotation.StartPoint));

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { first.StartPoint, second.StartPoint, third.StartPoint },
            editor.Core.Annotations.Select(annotation => annotation.StartPoint));
        Assert.False(editor.Core.CanUndo);
    }

    [AvaloniaTheory]
    [InlineData("FontSizeInput", "")]
    [InlineData("TextPaddingInput", "")]
    [InlineData("JpegQualityInput", "")]
    public void NumericOptionsRestoreInvalidOrEmptyInputOnBlur(string name, string invalid)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        editor.Vm.IsOptionsPanelOpen = name == "JpegQualityInput";
        Dispatcher.UIThread.RunJobs();
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            control => control.Name == name);
        var value = Assert.IsType<decimal>(spinner.Value);
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        var expected = input.Text;
        Assert.True(input.Focus());
        input.Text = invalid;
        Assert.True(editor.View.Focus());
        Assert.Equal(value, spinner.Value);
        Assert.Equal(expected, input.Text);
        Assert.False(DataValidationErrors.GetHasErrors(spinner));
    }

    [AvaloniaTheory]
    [InlineData("abc", 1, true)]
    [InlineData("0", 1, false)]
    [InlineData("-1", 1, true)]
    [InlineData("2.7", 3, false)]
    [InlineData("2.7", 3, true)]
    [InlineData("999", 500, true)]
    public void FontSizeNormalizesOnEnterAndBlur(string draft, int expected, bool enter)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        Dispatcher.UIThread.RunJobs();
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<SteppedNumericInput>(),
            control => control.Name == "FontSizeInput");
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        float original = editor.Vm.FontSize;
        Assert.True(input.Focus());
        input.Text = draft;
        Assert.Equal(original, editor.Vm.FontSize);
        if (enter)
            editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        else
            Assert.True(editor.View.Focus());

        Assert.Equal(expected, editor.Vm.FontSize);
        Assert.Equal(expected, spinner.Value);
        Assert.Equal(expected.ToString(), input.Text);
    }

    [AvaloniaFact]
    public async Task DraftTextFollowsFontSpinAndExistingTextCannotCommitBlank()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        editor.Click(14, 14);
        var draft = Assert.Single(editor.Canvas.Children.OfType<AnnotationTextBox>());
        draft.Text = "字";
        var oldSize = draft.FontSize;
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<RestoringNumericInput>(),
            control => control.Name == "FontSizeInput");
        var increase = Assert.Single(spinner.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_IncreaseButton");
        increase.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(draft.FontSize > oldSize);
        Assert.Equal(editor.Vm.FontSize, draft.FontSize);
        Assert.True(await editor.View.TryCommitActiveEditAsync(TestContext.Current.CancellationToken));
        var text = Assert.IsType<TextAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.Equal(editor.Vm.FontSize, text.FontSize);

        var bounds = text.GetBounds();
        editor.Click(bounds.MidX, bounds.MidY);
        editor.Click(bounds.MidX, bounds.MidY);
        var edit = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>());
        edit.Text = " ";
        Assert.True(await editor.View.TryCommitActiveEditAsync(TestContext.Current.CancellationToken));
        Assert.Equal("字", text.Text);
    }

    [AvaloniaFact]
    public void EditorViewportAndToolRailMakeRoomForCanvasAndShortcuts()
    {
        using var editor = new EditorFixture();
        var viewport = Assert.Single(editor.View.GetVisualDescendants().OfType<Grid>(),
            grid => grid.Classes.Contains("canvas-viewport"));
        Assert.Equal(8, viewport.Margin.Bottom);
        var tools = editor.View.GetVisualDescendants().OfType<ToggleButton>()
            .Where(button => button.Classes.Contains("toolbar-tool")).ToArray();
        Assert.NotEmpty(tools);
        Assert.All(tools, button => Assert.Equal(36, button.Height));

        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var collapse = toolbar.FindControl<Button>("ToggleSidebarButton")!;
        collapse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(8, viewport.Margin.Bottom);
        editor.Vm.IsOptionsPanelOpen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(8, viewport.Margin.Bottom);

        var actions = editor.View.GetVisualDescendants().OfType<Button>().Where(button =>
            ReferenceEquals(button.Command, editor.Vm.SaveCommand) ||
            ReferenceEquals(button.Command, editor.Vm.SaveAsCommand) ||
            ReferenceEquals(button.Command, editor.Vm.CopyCommand)).ToArray();
        var visible = actions.Where(button => button.IsEffectivelyVisible).ToArray();
        Assert.Equal(3, visible.Length);
        editor.Vm.ShowDocumentActions = false;
        Assert.All(visible, button => Assert.False(button.IsEffectivelyVisible));
    }

    /// <summary>
    /// 顶栏固定在编辑区顶部：左侧从工具栏右边开始，右侧止于属性栏，画布在工具栏与顶栏之外，不被遮挡。
    /// </summary>
    [AvaloniaFact]
    public void TopToolbarSitsBetweenToolRailAndPropertySidebarWithoutCoveringCanvas()
    {
        using var editor = new EditorFixture();
        editor.Vm.ShowToolbars = true;
        Dispatcher.UIThread.RunJobs();

        var viewport = Assert.Single(editor.View.GetVisualDescendants().OfType<Grid>(),
            grid => grid.Classes.Contains("canvas-viewport"));
        var rail = Assert.Single(editor.View.GetVisualDescendants().OfType<Border>(),
            border => border.Name == "ToolRailSurface");
        var sidebar = editor.View.FindControl<Border>("RightSidebar")!;
        var host = editor.View.FindControl<ContentControl>("BuiltInToolbarsHost")!;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var open = toolbar.FindControl<Button>("OpenImageButton")!;
        var sidebarToggle = toolbar.FindControl<Button>("ToggleSidebarButton")!;
        var back = Assert.IsType<Button>(toolbar.FindControl<ContentControl>("NavigationHost")!.Content);
        var status = editor.Window.FindControl<Border>("NavigationStatusBar")!;

        // 画布让出工具栏（左）与顶栏（上）的位置，右、下仍是原来的 8。
        Assert.Equal(new Thickness(48, 48, 8, 8), viewport.Margin);
        var railOrigin = rail.TranslatePoint(default, editor.Window)!.Value;
        var viewportOrigin = viewport.TranslatePoint(default, editor.Window)!.Value;
        Assert.Equal(railOrigin.X + rail.Bounds.Width, viewportOrigin.X, 1);
        Assert.Equal(railOrigin.Y, viewportOrigin.Y, 1);

        // 顶栏在工具栏右侧、属性栏左侧之间；宿主只占画布列，不跨到属性栏上。
        var toolbarOrigin = open.TranslatePoint(default, editor.Window)!.Value;
        var sidebarOrigin = sidebar.TranslatePoint(default, editor.Window)!.Value;
        Assert.Equal(railOrigin.X + rail.Bounds.Width, toolbarOrigin.X - 10, 1);
        Assert.InRange(toolbarOrigin.Y, viewportOrigin.Y - 48 - 0.5, viewportOrigin.Y - 48 + 1.5);
        Assert.Equal(sidebarOrigin.X, host.TranslatePoint(default, editor.Window)!.Value.X + host.Bounds.Width, 1);
        Assert.True(open.Bounds.Top >= 0 && open.Bounds.Bottom <= 48);
        // 导航（返回）与侧栏开关是顶栏最右的两个动作，紧挨属性栏。
        Assert.True(sidebarToggle.TranslatePoint(default, editor.Window)!.Value.X + sidebarToggle.Bounds.Width
            <= sidebarOrigin.X + 1);
        // 未接入导航宿主时“返回”按钮隐藏；接入后与其他动作同宽。
        Assert.False(back.IsEffectivelyVisible);
        Assert.All(editor.View.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("editor-action") && button.IsEffectivelyVisible),
            button =>
            {
                Assert.Equal(open.Bounds.Height, button.Bounds.Height);
                var label = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>());
                Assert.Equal(Math.Max(open.Bounds.Width, Math.Ceiling(label.DesiredSize.Width) + button.Padding.Left +
                    button.Padding.Right + button.BorderThickness.Left + button.BorderThickness.Right), button.Bounds.Width, 1);
            });
        // 顶栏、工具栏都不压住底部状态栏。
        Assert.True(status.TranslatePoint(default, editor.Window)!.Value.Y > toolbarOrigin.Y);
    }

    [Fact]
    public void TextToolDefaultsAndInvalidColorsUseOpaqueRed()
    {
        var defaults = new TextToolSettings();
        var invalid = (defaults with { StrokeColor = "?", Font = new FontSettings { Color = "?" } }).Normalize();
        Assert.Equal(TextAnnotation.DefaultTextColor, defaults.StrokeColor);
        Assert.Equal(TextAnnotation.DefaultTextColor, defaults.Font.Color);
        Assert.Equal(TextAnnotation.DefaultTextColor, invalid.StrokeColor);
        Assert.Equal(TextAnnotation.DefaultTextColor, invalid.Font.Color);
    }
}
