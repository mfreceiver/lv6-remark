using Avalonia;
using Avalonia.Automation;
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
using Lv6.Remark.Presentation.Converters;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;
using System.Globalization;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed partial class EditorInteractionTests
{
    [AvaloniaTheory]
    [InlineData(EditorTool.Line)]
    [InlineData(EditorTool.Arrow)]
    [InlineData(EditorTool.Freehand)]
    public void LineToolsUseLineWidthAsTheirStrokeRowLabel(EditorTool tool)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = tool;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var row = toolbar.FindControl<Grid>("StrokeWidthRow")!;
        Assert.True(row.IsEffectivelyVisible);
        Assert.Equal(Strings.PropertyPanel_LineWidthLabel,
            Assert.Single(row.Children.OfType<TextBlock>(), label => label.IsEffectivelyVisible).Text);
    }

    [AvaloniaFact]
    public void ToolbarStillDeletesSelectionWithoutPublishingUnusedGeometryOnRevision()
    {
        using var editor = new EditorFixture();
        InstallStoredAnnotations(editor, new RectangleAnnotation { StartPoint = new(4, 4), EndPoint = new(29, 29) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(16, 16);
        var toolbar = Assert.IsType<Lv6.Remark.Presentation.ViewModels.EditorToolbarAdapter>(editor.Vm.ToolbarAdapter);
        Assert.True(toolbar.HasSelection);
        var changes = new List<string?>();
        toolbar.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        editor.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
        Assert.Equal(new SKPoint(5, 4), Assert.Single(editor.Core.Annotations).StartPoint);
        Assert.DoesNotContain("SelectedBounds", changes);

        Assert.True(toolbar.DeleteSelectedCommand.CanExecute(null));
        toolbar.DeleteSelectedCommand.Execute(null);
        Assert.Empty(editor.Core.Annotations);
        Assert.False(toolbar.HasSelection);
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Rectangle)]
    [InlineData(EditorTool.Ellipse)]
    public void FillColorPickerFollowsShapeCheckboxAndRestoresLastColor(EditorTool tool)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = tool;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var toggle = toolbar.FindControl<CheckBox>("FillColorToggle")!;
        var picker = toolbar.FindControl<ColorPickerDropdown>("FillColorPicker")!;
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.False(picker.IsEffectivelyVisible);
        Assert.Same(toggle.Parent, picker.Parent);
        var borderRow = toolbar.FindControl<Grid>("StrokeWidthRow")!;
        Assert.Contains(borderRow.Children.OfType<TextBlock>(), label =>
            label.IsEffectivelyVisible && label.Text == Strings.PropertyPanel_TextBackgroundBorderWidth);
        Assert.Same(borderRow, toolbar.FindControl<ColorPickerDropdown>("StrokeColorPicker")!.Parent);
        Assert.Same(borderRow, toolbar.FindControl<WidthPickerDropdown>("StrokeWidthPicker")!.Parent);
        Assert.NotSame(borderRow, toggle.Parent);

        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Assert.True(picker.IsEffectivelyVisible);
        Assert.Equal("#80EF4444", editor.Vm.FillColor);
        editor.Vm.FillColor = "#B02040E0";
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Assert.False(picker.IsEffectivelyVisible);
        Assert.Equal("#00000000", editor.Vm.FillColor);

        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Assert.Equal("#B02040E0", editor.Vm.FillColor);
    }

    [AvaloniaFact]
    public void TextFrameBorderColorPickerFollowsBorderCheckbox()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Text;
        Dispatcher.UIThread.RunJobs();
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var toggle = toolbar.FindControl<CheckBox>("TextBackgroundBorderToggle")!;
        var picker = toolbar.FindControl<ColorPickerDropdown>("TextBackgroundBorderColorPicker")!;
        var padding = toolbar.FindControl<RestoringNumericInput>("TextPaddingInput")!;
        var borderWidth = toolbar.FindControl<WidthPickerDropdown>("TextBorderWidthPicker")!;
        var frame = Assert.IsType<StackPanel>(toggle.Parent!.Parent);

        var background = toolbar.FindControl<CheckBox>("TextBackgroundToggle")!;
        var backgroundPicker = toolbar.FindControl<ColorPickerDropdown>("TextBackgroundPicker")!;
        Assert.Collection(frame.Children.OfType<Grid>(),
            row => Assert.All(new Control[] { toggle, picker, borderWidth }, control => Assert.Contains(control, row.Children)),
            row => Assert.All(new Control[] { background, backgroundPicker }, control => Assert.Contains(control, row.Children)),
            row => Assert.Contains(padding, row.Children));
        Assert.Equal(Strings.PropertyPanel_Border, toggle.Content);
        var rows = frame.Children.OfType<Grid>().ToArray();
        Assert.All(rows, row => Assert.True(row.IsEffectivelyVisible && row.Bounds.Height > 0));
        for (int index = 1; index < rows.Length; index++)
            Assert.Equal(frame.Spacing, rows[index].Bounds.Top - rows[index - 1].Bounds.Bottom, 1);

        var alignment = toolbar.FindControl<StackPanel>("TextAlignmentChoices")!;
        Assert.True(alignment.IsEffectivelyVisible);
        Assert.Equal(3, alignment.Children.Count);
        Assert.True(picker.IsEffectivelyVisible);
        Assert.Same(toggle.Parent, picker.Parent);

        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Assert.False(picker.IsEffectivelyVisible);
        Assert.False(borderWidth.IsEffectivelyVisible);
        toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Assert.True(picker.IsEffectivelyVisible);
        Assert.True(borderWidth.IsEffectivelyVisible);
        ChoosePickerValue(borderWidth, "WidthPopup", 8);
        Assert.Equal(8, editor.Vm.TextBackgroundBorderWidth);

        var customBackground = Avalonia.Media.Colors.Cornsilk;
        backgroundPicker.SetCurrentValue(ColorPickerDropdown.SelectedColorValueProperty, customBackground);
        background.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
        Assert.False(backgroundPicker.IsEffectivelyVisible);
        Assert.Equal(0, editor.Vm.TextBackgroundColor.A);
        background.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Assert.True(backgroundPicker.IsEffectivelyVisible);
        Assert.Equal(customBackground, editor.Vm.TextBackgroundColor);
    }

    [AvaloniaFact]
    public void NextNumberInputCommitsAndSkipsOccupiedNumbersForPlacementAndCopy()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(
            new NumberAnnotation { Number = 2, StartPoint = new(12, 14) },
            new NumberAnnotation { Number = 4, TailEnabled = false, StartPoint = new(78, 20) });
        editor.Vm.ActiveTool = EditorTool.Step;
        Dispatcher.UIThread.RunJobs();
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), input => input.IsNextNumber);
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        Assert.Equal(1, spinner.Minimum);
        Assert.Equal("5", input.Text);

        Assert.True(input.Focus());
        input.Text = "2";
        Assert.Equal(5, editor.Core.NumberCounter);
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(3, editor.Core.NumberCounter);
        Assert.Equal("3", input.Text);
        Assert.Equal(string.Format(Strings.PropertyPanel_NextNumberConflict, 2, 3), editor.Vm.NextNumberConflict);

        Assert.True(editor.View.Focus());
        editor.Click(49, 56);
        var added = Assert.IsType<NumberAnnotation>(editor.Core.Annotations[^1]);
        Assert.Equal(3, added.Number);
        Assert.Equal(5, editor.Vm.NumberCounter);
        Assert.Null(editor.Vm.NextNumberConflict);

        Assert.True(input.Focus());
        input.Text = "1";
        Assert.True(editor.View.Focus());
        Assert.Equal(1, editor.Core.NumberCounter);
        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        Assert.Equal(1, Assert.IsType<NumberAnnotation>(editor.Core.Annotations[^1]).Number);
        Assert.Equal(5, editor.Vm.NumberCounter);
    }

    [AvaloniaFact]
    public void ToolbarDeleteIsEnabledForControlClickMultiSelection()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(
            new NumberAnnotation { Number = 1, StartPoint = new(20, 24) },
            new NumberAnnotation { Number = 2, StartPoint = new(62, 24) });
        editor.Vm.ActiveTool = EditorTool.Select;
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var delete = toolbar.FindControl<Button>("DeleteSelectionButton")!;
        Assert.False(delete.IsEffectivelyEnabled);

        editor.Click(20, 24);
        editor.Click(62, 24, RawInputModifiers.Control);
        Assert.Equal(2, editor.Vm.SelectedAnnotationCount);
        Assert.False(editor.Vm.HasSelectedAnnotation);
        Assert.True(delete.IsEffectivelyEnabled);

        var point = delete.TranslatePoint(new Point(delete.Bounds.Width / 2, delete.Bounds.Height / 2), editor.Window)!.Value;
        editor.Window.MouseDown(point, MouseButton.Left);
        editor.Window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(editor.Core.Annotations);
        Assert.False(delete.IsEffectivelyEnabled);
        editor.Vm.UndoCommand.Execute(null);
        Assert.Equal(2, editor.Core.Annotations.Count);
    }

    [AvaloniaTheory]
    [InlineData("same-value")]
    [InlineData("escape")]
    [InlineData("switch-tool")]
    [InlineData("switch-image")]
    [InlineData("restore-annotations")]
    public void NextNumberConflictClearsWhenLeavingOrConfirmingTheCurrentNumber(string action)
    {
        using var editor = new EditorFixture();
        bool switchingImage = action == "switch-image";
        int occupied = switchingImage ? int.MaxValue - 1 : 2;
        int next = switchingImage ? 1 : 3;
        var existing = new NumberAnnotation { Number = occupied, StartPoint = new(20, 24) };
        editor.LoadAnnotations(existing);
        editor.Vm.ActiveTool = EditorTool.Step;
        Dispatcher.UIThread.RunJobs();
        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<NumberInput>(), input => input.IsNextNumber);
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        Assert.True(input.Focus());
        input.Text = occupied.ToString(CultureInfo.InvariantCulture);
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(next, editor.Core.NumberCounter);
        Assert.Equal(next.ToString(CultureInfo.InvariantCulture), input.Text);
        Assert.NotNull(editor.Vm.NextNumberConflict);

        switch (action)
        {
            case "same-value":
                editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                break;
            case "escape":
                input.Text = "9";
                editor.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                Assert.Equal(next.ToString(CultureInfo.InvariantCulture), input.Text);
                break;
            case "switch-tool":
                editor.Vm.ActiveTool = EditorTool.Rectangle;
                editor.Vm.ActiveTool = EditorTool.Step;
                break;
            case "switch-image":
                editor.Window.LoadImage(EditorCoreTests.CreateSource());
                break;
            case "restore-annotations":
                editor.LoadAnnotations(existing);
                break;
        }

        Assert.Null(editor.Vm.NextNumberConflict);
        Assert.Equal(next, editor.Core.NumberCounter);
    }

    [AvaloniaFact]
    public void D87_StatusZoomButtonsTrackActualSizeAndFitTheAvailableCanvas()
    {
        using var editor = new EditorFixture();
        var scroll = editor.View.FindControl<ScrollViewer>("CanvasScrollViewer")!;
        var sidebar = editor.View.FindControl<Border>("RightSidebar")!;
        sidebar.Transitions = null;
        var frame = editor.View.FindControl<Border>("PreviewFrame")!;
        var actual = editor.Window.FindControl<RadioButton>("StatusActualSize")!;
        var fit = editor.Window.FindControl<RadioButton>("StatusFit")!;
        var zoom = editor.Window.FindControl<Border>("StatusZoomControl")!;
        var bar = editor.Window.FindControl<Border>("NavigationStatusBar")!;
        double top = zoom.TranslatePoint(default, bar)!.Value.Y;
        Assert.Equal(24, zoom.Bounds.Height);
        foreach (var button in zoom.GetVisualDescendants().OfType<Button>().Cast<Control>().Concat([actual, fit]))
        {
            Assert.Equal(24, button.Bounds.Height);
            Assert.Equal(top, button.TranslatePoint(default, bar)!.Value.Y);
        }
        Assert.True(top >= bar.BorderThickness.Top);
        Assert.True(top + 24 <= bar.Bounds.Height - bar.BorderThickness.Bottom);
        Assert.True(actual.IsChecked);
        Assert.False(fit.IsChecked);

        Click(fit);
        Assert.True(fit.IsChecked);
        Assert.False(actual.IsChecked);
        AssertFit();

        editor.Vm.PropertyPanelCollapsed = true;
        Dispatcher.UIThread.RunJobs();
        AssertFit();

        Click(actual);
        Assert.True(actual.IsChecked);
        Assert.False(fit.IsChecked);
        Assert.Equal(1, editor.Vm.Zoom);
        Assert.Equal(ScrollBarVisibility.Auto, scroll.HorizontalScrollBarVisibility);
        editor.Vm.Zoom = 0.5;
        Assert.False(actual.IsChecked);
        Assert.False(fit.IsChecked);

        void Click(RadioButton button)
        {
            var point = button.TranslatePoint(new Rect(button.Bounds.Size).Center, editor.Window)!.Value;
            editor.Window.MouseDown(point, MouseButton.Left);
            editor.Window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        void AssertFit()
        {
            var available = scroll.Bounds.Size;
            var scale = editor.Vm.EffectiveZoom;
            Assert.Equal(Math.Min(available.Width / editor.Vm.ImageWidth,
                available.Height / editor.Vm.ImageHeight), scale, 2);
            Assert.Equal(default, scroll.Offset);
            Assert.Equal(ScrollBarVisibility.Disabled, scroll.HorizontalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Disabled, scroll.VerticalScrollBarVisibility);
            var center = frame.TranslatePoint(new Rect(frame.Bounds.Size).Center, scroll)!.Value;
            Assert.InRange(Math.Abs(center.X - available.Width / 2), 0, 1);
            Assert.InRange(Math.Abs(center.Y - available.Height / 2), 0, 1);
        }
    }

    [AvaloniaFact]
    public void StatusBarZoomOpensAbove()
    {
        using var editor = new EditorFixture();
        var button = editor.Window.FindControl<Button>("StatusZoomButton")!;
        Assert.Equal(Strings.ZoomPickerDropdown_Name, AutomationProperties.GetName(button));
        Assert.Equal(PlacementMode.TopEdgeAlignedRight, Assert.IsType<MenuFlyout>(button.Flyout).Placement);
        var half = Assert.Single(((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>(), item => Equals(item.Header, "50%"));
        half.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(0.5, editor.Vm.Zoom);
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Text)]
    [InlineData(EditorTool.SpeechBalloon)]
    public void FontPickerOffersFourLocalizedFamiliesAndDefaultsToSimHei(EditorTool tool)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = tool;
        Dispatcher.UIThread.RunJobs();
        var picker = Assert.Single(editor.View.GetVisualDescendants().OfType<FontFamilyPickerDropdown>());
        Assert.Equal("SimHei", picker.SelectedFontFamily);
        Assert.Equal(new[] { "SimHei", "SimSun", "FangSong", "KaiTi" }, picker.FontFamilyOptions);

        var dropdown = picker.FindControl<Button>("DropdownButton")!;
        dropdown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var popup = picker.FindControl<Popup>("FontFamilyPopup")!;
        var items = popup.Child!.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("picker-item")).ToArray();
        Assert.Equal(picker.FontFamilyOptions, items.Select(item => Assert.IsType<string>(item.CommandParameter)));
        Assert.Equal(new[] { "黑体", "宋体", "仿宋", "楷体" }, items.Select(item => ToolTip.GetTip(item) as string));
        Assert.Same(items[0], Assert.Single(items, item => item.Classes.Contains("selected")));

        items[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.False(popup.IsOpen);
        Assert.Equal("FangSong", editor.Vm.SelectedFontFamily);
        Assert.Equal("FangSong", tool == EditorTool.Text
            ? editor.Vm.Options.TextFontFamily
            : editor.Vm.Options.SpeechBalloonFontFamily);
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Text)]
    [InlineData(EditorTool.SpeechBalloon)]
    public void FontPickerShowsLegacyFamilyReadOnlyWithoutUpdatingTheAnnotation(EditorTool tool)
    {
        const string family = "Microsoft YaHei";
        using var editor = new EditorFixture();
        Annotation annotation = tool == EditorTool.Text
            ? new TextAnnotation { FontFamily = family, Text = "批注", StartPoint = new(10, 10), EndPoint = new(62, 58) }
            : new SpeechBalloonAnnotation { FontFamily = family, Text = "批注", StartPoint = new(10, 10), EndPoint = new(62, 58) };
        editor.LoadAnnotations(annotation);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(32, 32);

        var picker = Assert.Single(editor.View.GetVisualDescendants().OfType<FontFamilyPickerDropdown>());
        var dropdown = picker.FindControl<Button>("DropdownButton")!;
        Assert.Equal(family, picker.SelectedFontFamily);
        Assert.Contains(dropdown.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == $"其他：{family}");
        Assert.False(dropdown.IsEffectivelyEnabled);
        dropdown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(picker.FindControl<Popup>("FontFamilyPopup")!.IsOpen);
        Assert.Equal("SimHei", tool == EditorTool.Text
            ? editor.Vm.Options.TextFontFamily
            : editor.Vm.Options.SpeechBalloonFontFamily);
        Assert.False(editor.Core.CanUndo);

        editor.Click(85, 68);
        editor.Vm.ActiveTool = tool;
        Assert.Equal("SimHei", picker.SelectedFontFamily);
        Assert.True(dropdown.IsEffectivelyEnabled);
        Assert.Equal(family, Assert.Single(editor.Core.Annotations) switch
        {
            TextAnnotation text => text.FontFamily,
            SpeechBalloonAnnotation balloon => balloon.FontFamily,
            _ => null
        });
    }

    [AvaloniaTheory]
    [InlineData(EditorTool.Text)]
    [InlineData(EditorTool.SpeechBalloon)]
    public void TextColorFollowsStyleRow(EditorTool tool)
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = tool;
        Dispatcher.UIThread.RunJobs();
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var bold = Assert.Single(editor.View.GetVisualDescendants().OfType<ToggleButton>(),
            button => AutomationProperties.GetName(button) == Strings.PropertyPanel_Bold);
        Assert.True(bold.IsEffectivelyVisible);
        var styleRow = Assert.IsType<Grid>(bold.Parent!.Parent);
        var colorRow = Assert.IsType<Grid>(toolbar.FindControl<ColorPickerDropdown>("TextColorPicker")!.Parent);
        var options = Assert.IsType<StackPanel>(styleRow.Parent);
        Assert.Same(colorRow, options.Children[options.Children.IndexOf(styleRow) + 1]);
        Assert.DoesNotContain(editor.View.GetVisualDescendants(), control =>
            (control as Control)?.Name is "TextItalicButton" or "SpeechBalloonTailButton");
    }

    [AvaloniaFact]
    public void NumberToolHidesBorderAndBoldWhileKeepingStoredNumberStyle()
    {
        using var editor = new EditorFixture();
        var legacy = new NumberAnnotation
        {
            Number = 1,
            StartPoint = new(20, 20),
            IsBold = false,
            StrokeColor = "#FF112233"
        };
        InstallStoredAnnotations(editor, legacy);
        editor.Vm.Options.StepBorderColorHex = "#FF223344";
        editor.Vm.Options.StepTextBold = false;
        editor.Vm.ActiveTool = EditorTool.Step;
        Dispatcher.UIThread.RunJobs();
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        Assert.False(toolbar.FindControl<Grid>("StrokeWidthRow")!.IsEffectivelyVisible);
        Assert.False(toolbar.FindControl<FontFamilyPickerDropdown>("FontFamilyPicker")!.IsEffectivelyVisible);
        Assert.DoesNotContain(toolbar.FindControl<Border>("PropertyPanelSurface")!.GetVisualDescendants().OfType<ToggleButton>(),
            button => button.IsEffectivelyVisible && AutomationProperties.GetName(button) == Strings.PropertyPanel_Bold);
        var tail = toolbar.FindControl<ToggleButton>("NumberTailButton")!;
        var tailRow = toolbar.FindControl<Grid>("NumberTailRow")!;
        Assert.Same(tailRow, tail.Parent);
        Assert.Same(tailRow, Assert.IsType<StackPanel>(tailRow.Parent).Children.Last(control => control.IsVisible));
        Assert.Equal(Strings.PropertyPanel_ShowTail, Assert.Single(tailRow.Children.OfType<TextBlock>()).Text);
        var size = toolbar.FindControl<NumericUpDown>("FontSizeInput")!;
        var next = toolbar.FindControl<NumericUpDown>("NextNumberInput")!;
        Assert.Equal(size.Width, next.Width);

        editor.Click(20, 20);
        var selected = Assert.IsType<NumberAnnotation>(editor.Core.SelectedAnnotation);
        Assert.False(selected.IsBold);
        Assert.Equal(legacy.StrokeColor, selected.StrokeColor);
        Assert.False(editor.Core.CanUndo);
        Assert.False(editor.Vm.IsDirty);
        editor.Vm.SelectedColor = "#FF556677";
        editor.Vm.StrokeWidth = 12;
        editor.Vm.TextBold = true;
        Assert.Equal(legacy.StrokeColor, selected.StrokeColor);
        Assert.Equal(legacy.StrokeWidth, selected.StrokeWidth);
        Assert.False(selected.IsBold);
        Assert.False(editor.Vm.IsDirty);

        editor.Vm.ActiveTool = EditorTool.Step;
        Assert.Equal(StrokeToolSettings.Transparent, editor.Vm.SelectedColor);
        Assert.True(editor.Vm.TextBold);
        editor.Vm.SelectedColor = "#FF123456";
        editor.Vm.TextBold = false;
        editor.Click(73, 52);
        var created = Assert.IsType<NumberAnnotation>(editor.Core.Annotations[^1]);
        Assert.True(created.IsBold);
        Assert.Equal(StrokeToolSettings.Transparent, created.StrokeColor);
        Assert.Equal(editor.Vm.Options.StepFillColorHex, created.FillColor);
        Assert.False(selected.IsBold);
        Assert.Equal(legacy.StrokeColor, selected.StrokeColor);
    }

    [AvaloniaFact]
    public async Task BalloonDrawsWithFixedRadiusEvenWhenPreferencesContainAnOldValue()
    {
        using var editor = new EditorFixture();
        editor.Vm.Options.SpeechBalloonCornerRadius = 4;
        editor.Vm.ActiveTool = EditorTool.SpeechBalloon;
        var picker = Assert.Single(editor.View.GetVisualDescendants().OfType<CornerRadiusPickerDropdown>());
        Assert.False(picker.IsEffectivelyVisible);
        editor.Drag(new(10, 12), new(62, 46));
        var draft = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationTextBox>(), input => input.Tag is SpeechBalloonAnnotation);
        draft.Text = "说明";
        Assert.True(await editor.View.TryCommitActiveEditAsync(TestContext.Current.CancellationToken));
        Assert.Equal(15, Assert.IsType<SpeechBalloonAnnotation>(Assert.Single(editor.Core.Annotations)).CornerRadius);
    }

    [AvaloniaFact]
    public void PropertyPanelFillsSidebarWithoutSelectionGeometryOrActions()
    {
        using var editor = new EditorFixture();
        var rect = new RectangleAnnotation { StartPoint = new(8, 10), EndPoint = new(52, 45) };
        editor.LoadAnnotations(rect, new RectangleAnnotation { StartPoint = new(60, 60), EndPoint = new(78, 73) });
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(20, 21);
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        var panel = toolbar.FindControl<Border>("PropertyPanelSurface")!;
        Assert.Equal(double.PositiveInfinity, panel.MaxHeight);
        Assert.Equal(editor.View.FindControl<Panel>("PropertyPanelSlot")!.Bounds.Height, panel.Bounds.Height);
        Assert.Equal(ScrollBarVisibility.Auto, toolbar.FindControl<ScrollViewer>("PropertyPanelScroller")!.VerticalScrollBarVisibility);
        Assert.Null(toolbar.FindControl<Control>("SelectionGeometry"));
        Assert.Null(toolbar.FindControl<Control>("SelectionActions"));

        editor.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
        Assert.Equal(9, editor.Core.SelectedAnnotation!.StartPoint.X);
        editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Assert.DoesNotContain(editor.Core.Annotations, annotation => annotation.Id == rect.Id);
        Assert.Single(editor.Core.Annotations);
    }

    [AvaloniaFact]
    public void GaussianAndMosaicUseIndependentIntegerRanges()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Blur;
        var slider = Assert.Single(editor.View.GetVisualDescendants().OfType<StrengthSlider>()).Slider;
        Assert.Equal(1, slider.Minimum);
        Assert.Equal(25, slider.Maximum);
        Assert.Equal(1, slider.TickFrequency);
        slider.SetCurrentValue(Slider.ValueProperty, 100);
        Assert.Equal(25, slider.Value);
        editor.Vm.CurrentEffectMode = Lv6.Remark.Core.Editor.EffectMode.Pixelate;
        Assert.Equal(200, slider.Maximum);
        slider.SetCurrentValue(Slider.ValueProperty, 137);
        editor.Vm.CurrentEffectMode = Lv6.Remark.Core.Editor.EffectMode.GaussianBlur;
        Assert.Equal(25, slider.Value);
        editor.Vm.CurrentEffectMode = Lv6.Remark.Core.Editor.EffectMode.Pixelate;
        Assert.Equal(137, slider.Value);
    }

    [AvaloniaFact]
    public void SelectingLegacyBlurShowsItsStrengthUntilASliderEdit()
    {
        using var editor = new EditorFixture();
        using var old = new BlurAnnotation { StartPoint = new(12, 12), EndPoint = new(55, 45), Amount = 40 };
        InstallStoredAnnotations(editor, old);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(32, 28);

        var control = Assert.Single(editor.View.GetVisualDescendants().OfType<StrengthSlider>());
        Assert.Equal(40, control.Slider.Value);
        Assert.Equal(40, control.SelectedStrength);
        Assert.Equal(40, editor.Vm.EffectStrength);
        Assert.False(editor.Core.CanUndo);
        Assert.False(editor.Vm.IsDirty);

        control.Slider.SetCurrentValue(Slider.ValueProperty, 39);
        var selected = Assert.IsType<BlurAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(25, selected.Amount);
        Assert.Equal(25, control.Slider.Value);
        Assert.Equal(25, control.Slider.Maximum);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(40, Assert.IsType<BlurAnnotation>(Assert.Single(editor.Core.Annotations)).Amount);
    }

    [AvaloniaFact]
    public void LegacyZeroAndFractionalPropertiesSurviveSelectionAndFocusLoss()
    {
        using var editor = new EditorFixture();
        var rect = new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(27, 25), CornerRadius = 0, StrokeWidth = 0 };
        var text = new TextAnnotation
        {
            Text = "旧标注",
            StartPoint = new(32, 24),
            EndPoint = new(78, 62),
            FontSize = 13.5f,
            BackgroundPadding = 0
        };
        var fractionalStroke = new RectangleAnnotation { StartPoint = new(4, 46), EndPoint = new(26, 68), StrokeWidth = 3.5f };
        InstallStoredAnnotations(editor, rect, text, fractionalStroke);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(16, 14);
        var toolbar = Assert.Single(editor.View.GetVisualDescendants().OfType<AnnotationToolbar>());
        Assert.Null(toolbar.FindControl<NumericUpDown>("StrokeWidthInput"));
        Assert.Null(toolbar.FindControl<NumericUpDown>("CornerRadiusInput"));
        var width = toolbar.FindControl<WidthPickerDropdown>("StrokeWidthPicker")!;
        var radius = toolbar.FindControl<CornerRadiusPickerDropdown>("CornerRadiusPicker")!;
        Assert.Equal(0, width.SelectedWidth);
        Assert.True(width.FindControl<TextBlock>("ZeroWidthPreview")!.IsEffectivelyVisible);
        Assert.Equal(0, radius.SelectedCornerRadius);
        foreach (var (picker, popupName) in new (UserControl, string)[]
            { (width, "WidthPopup"), (radius, "CornerRadiusPopup") })
        {
            var button = picker.FindControl<Button>("DropdownButton")!;
            Assert.True(button.Focus());
            Assert.Equal("0 像素", ToolTip.GetTip(button));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(picker.FindControl<Popup>(popupName)!.IsOpen);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(editor.View.Focus());
        }
        var selectedRect = Assert.IsType<RectangleAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(0, selectedRect.CornerRadius);
        Assert.Equal(0, selectedRect.StrokeWidth);
        Assert.False(editor.Vm.IsDirty);

        SelectFromList(text.Id);
        var fontSize = toolbar.FindControl<SteppedNumericInput>("FontSizeInput")!;
        var textPadding = toolbar.FindControl<SteppedNumericInput>("TextPaddingInput")!;
        Assert.Equal(13.5m, fontSize.Value);
        Assert.Equal(0m, textPadding.Value);
        foreach (var input in new[] { fontSize, textPadding })
        {
            Assert.True(input.IsEffectivelyVisible);
            Assert.True(Assert.Single(input.GetVisualDescendants().OfType<TextBox>()).Focus());
            Assert.True(editor.View.Focus());
        }
        var selectedText = Assert.IsType<TextAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(13.5f, selectedText.FontSize);
        Assert.Equal(0, selectedText.BackgroundPadding);

        SelectFromList(fractionalStroke.Id);
        Assert.Equal(3.5, width.SelectedWidth);
        Assert.False(width.FindControl<TextBlock>("ZeroWidthPreview")!.IsEffectivelyVisible);
        Assert.Equal(3.5f, Assert.IsType<RectangleAnnotation>(editor.Core.SelectedAnnotation).StrokeWidth);
        Assert.Equal(15, new Lv6.Remark.Hosting.ImageEditorOptions().SpeechBalloonCornerRadius);
        Assert.False(editor.Vm.IsDirty);
        Assert.False(editor.Core.CanUndo);

        ChoosePickerValue(width, "WidthPopup", 4);
        Assert.Equal(4, Assert.IsType<RectangleAnnotation>(editor.Core.SelectedAnnotation).StrokeWidth);
        Assert.True(editor.Core.CanUndo);

        SelectFromList(rect.Id);
        Assert.Equal(new[] { 0, 2, 4, 6, 8, 10, 15, 20, 25, 30 }, radius.CornerRadiusOptions);
        ChoosePickerValue(width, "WidthPopup", 8);
        ChoosePickerValue(radius, "CornerRadiusPopup", 6);
        Assert.Equal(8, selectedRect.StrokeWidth);
        Assert.Equal(6, selectedRect.CornerRadius);
        ChoosePickerValue(radius, "CornerRadiusPopup", 0);
        Assert.Equal(0, selectedRect.CornerRadius);

        void SelectFromList(Guid id)
        {
            var list = editor.View.FindControl<AnnotationListPanel>("AnnotationList")!;
            var rows = list.FindControl<StackPanel>("Rows")!;
            var row = Assert.IsType<Border>(Assert.Single(rows.Children, item => Equals(item.Tag, id)));
            Assert.IsType<ToggleButton>(Assert.IsType<Grid>(row.Child).Children[1])
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(id, editor.Core.SelectedAnnotation?.Id);
        }
    }

    private static void ChoosePickerValue(UserControl picker, string popupName, int value)
    {
        picker.FindControl<Button>("DropdownButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var popup = picker.FindControl<Popup>(popupName)!;
        var choice = Assert.Single(popup.Child!.GetVisualDescendants().OfType<Button>(),
            button => Equals(value, button.CommandParameter));
        choice.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(popup.IsOpen);
    }

    private static void InstallStoredAnnotations(EditorFixture editor, params Annotation[] annotations)
    {
        var pixels = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        editor.View.InstallDocument(editor.Vm,
            new ImportedDocument(new ImageInfo(pixels.Width, pixels.Height, 0, annotations.Length),
                "旧版.ftif", pixels, annotations, new Dpi(96, 96), false, false, true, null));
        Dispatcher.UIThread.RunJobs();
        Assert.False(editor.Vm.IsDirty);
    }

    [AvaloniaFact]
    public void StandalonePropertyToolbarKeepsItsWindowHeightCap()
    {
        var toolbar = new AnnotationToolbar();
        var window = new Window { Width = 800, Height = 480, Content = toolbar };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var propertyPanel = toolbar.FindControl<Border>("PropertyPanelSurface")!;
            Assert.Equal(window.ClientSize.Height * 0.55, propertyPanel.MaxHeight);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CanvasContextMenuRetainsDeleteSelectionWithoutClearAll()
    {
        using var editor = new EditorFixture();
        editor.LoadAnnotations(EditorCoreTests.Rectangle(SKColors.Red));
        var menu = Assert.IsType<ContextMenu>(editor.View.Resources["EditorContextMenu"]);
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Contains(items, item => Equals(Strings.ContextMenu_Delete, item.Header));
        Assert.DoesNotContain(items, item => Equals("清空标注", item.Header) ||
            item.InputGesture == new KeyGesture(Key.Delete, KeyModifiers.Shift));
    }

    [AvaloniaFact]
    public void ArrowPickerLocalizesAllNamesAndKeepsEnumValues()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Arrow;
        var picker = Assert.Single(editor.View.GetVisualDescendants().OfType<ArrowStylePickerDropdown>());
        var dropdown = picker.FindControl<Button>("DropdownButton")!;
        dropdown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var popup = picker.FindControl<Popup>("ArrowStylePopup")!;
        var choices = popup.Child!.GetVisualDescendants().OfType<Button>()
            .ToDictionary(button => Assert.IsType<ArrowStyle>(button.CommandParameter));
        Assert.Equal(new[] { ArrowStyle.Classic, ArrowStyle.Modern, ArrowStyle.Double, ArrowStyle.Basic, ArrowStyle.Line }, choices.Keys);
        Assert.Equal("经典", ToolTip.GetTip(choices[ArrowStyle.Classic]));
        Assert.Equal("现代", ToolTip.GetTip(choices[ArrowStyle.Modern]));
        Assert.Equal("双箭头", ToolTip.GetTip(choices[ArrowStyle.Double]));
        Assert.Equal("基本", ToolTip.GetTip(choices[ArrowStyle.Basic]));
        Assert.Equal("直线", ToolTip.GetTip(choices[ArrowStyle.Line]));

        choices[ArrowStyle.Double].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(ArrowStyle.Double, editor.Vm.SelectedArrowStyle);
        Assert.Contains(dropdown.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "双箭头");
    }

    [Theory]
    [InlineData("SimHei", "黑体")]
    [InlineData("Microsoft YaHei", "微软雅黑")]
    public void FontDisplayNamePrefersChineseAndFallsBackToInvariantName(string family, string localized)
    {
        var names = new Dictionary<CultureInfo, string>
        {
            [CultureInfo.GetCultureInfo("en-US")] = "English display name"
        };
        Assert.Equal(family, FontFamilyDisplayConverter.GetDisplayName(family, names));
        names[CultureInfo.GetCultureInfo("zh-Hans")] = localized;
        Assert.Equal(localized, FontFamilyDisplayConverter.GetDisplayName(family, names));
        names[CultureInfo.GetCultureInfo("zh-Hans")] = "备用简体名称";
        names[CultureInfo.GetCultureInfo("zh-CN")] = localized;
        Assert.Equal(localized, FontFamilyDisplayConverter.GetDisplayName(family, names));
    }
}
