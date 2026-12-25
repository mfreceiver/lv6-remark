using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed partial class EditorInteractionTests
{
    [AvaloniaFact]
    public void MagnifyShortcutAndPropertiesUseTheSelectedRegionAndRememberDefaults()
    {
        using var editor = new EditorFixture();
        editor.Window.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
        Assert.Equal(EditorTool.Magnify, editor.Vm.ActiveTool);
        var toolbar = editor.View.GetVisualDescendants().OfType<NumericUpDown>().ToArray();
        var amount = Assert.Single(toolbar, input => input.Name == "MagnifyAmountInput");
        var shape = Assert.Single(editor.View.GetVisualDescendants().OfType<ComboBox>(),
            input => input.Name == "MagnifyShapeInput");
        Assert.True(amount.IsEffectivelyVisible);
        Assert.Equal(2m, amount.Value);
        Assert.Equal(0, shape.SelectedIndex);
        amount.Value = 3.5m;
        shape.SelectedIndex = 1;

        var start = editor.Canvas.TranslatePoint(new Point(12, 12), editor.Window)!.Value;
        var end = editor.Canvas.TranslatePoint(new Point(60, 56), editor.Window)!.Value;
        editor.Window.MouseDown(start, MouseButton.Left);
        editor.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        editor.Window.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var region = Assert.IsType<MagnifyAnnotation>(Assert.Single(editor.Core.Annotations));
        Assert.Equal(3.5f, region.Amount);
        Assert.True(region.IsEllipse);
        Assert.False(region.HitTest(new SKPoint(13, 13), tolerance: 0));
        Assert.True(region.HitTest(new SKPoint(36, 34), tolerance: 0));

        editor.Vm.SelectToolCommand.Execute(EditorTool.Select);
        editor.Click(36, 34);
        Assert.Equal(region.Id, editor.Core.SelectedAnnotation?.Id);
        Assert.Equal(3.5m, amount.Value);
        shape.SelectedIndex = 0;
        amount.Value = 4.5m;
        Assert.False(region.IsEllipse);
        Assert.Equal(4.5f, region.Amount);

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3.5f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).IsEllipse);

        editor.Vm.SelectToolCommand.Execute(EditorTool.Magnify);
        Assert.Equal(4.5m, amount.Value);
        Assert.Equal(0, shape.SelectedIndex);
        editor.Vm.SelectToolCommand.Execute(EditorTool.Select);
        Assert.Contains(editor.View.GetVisualDescendants().OfType<TextBlock>(),
            text => text.IsEffectivelyVisible && text.Text == "文档信息");
    }

    [AvaloniaTheory]
    [InlineData("0", 1)]
    [InlineData("15", 5)]
    [InlineData("", 2)]
    [InlineData("abc", 2)]
    [InlineData("2x", 2)]
    [InlineData("4.7", 4.5)]
    public void MagnifyInputClampsOrRestoresTextOnBlur(string text, double expected)
    {
        using var editor = new EditorFixture();
        using var region = new MagnifyAnnotation { StartPoint = new(12, 12), EndPoint = new(60, 56) };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 34);
        var amount = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            input => input.Name == "MagnifyAmountInput");
        var input = Assert.Single(amount.GetVisualDescendants().OfType<TextBox>());
        Assert.True(input.Focus());
        input.Text = text;
        Assert.True(editor.View.Focus());
        Dispatcher.UIThread.RunJobs();

        Assert.Equal((decimal)expected, amount.Value);
        Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), input.Text);
        Assert.Equal(expected, editor.Vm.MagnifyAmount);
        Assert.Equal(expected, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
    }

    [AvaloniaFact]
    public void SelectingLegacyMagnifyKeepsItsAmountUntilAnEdit()
    {
        using var editor = new EditorFixture();
        using var old = new MagnifyAnnotation { StartPoint = new(12, 12), EndPoint = new(60, 56), Amount = 8 };
        editor.LoadAnnotations(old);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 34);

        var spinner = Assert.Single(editor.View.GetVisualDescendants().OfType<MagnifyAmountInput>());
        var input = Assert.Single(spinner.GetVisualDescendants().OfType<TextBox>());
        var selected = Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(8m, spinner.Value);
        Assert.True(input.Focus());
        Assert.True(editor.View.Focus());
        Assert.Equal(8, selected.Amount);
        Assert.False(editor.Core.CanUndo);

        Assert.True(input.Focus());
        input.Text = "7";
        editor.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        Assert.Equal(5, selected.Amount);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(8, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
    }

    [AvaloniaFact]
    public void MagnifyInputsKeepCanvasShortcutsAndEscapeFromChangingTheSelection()
    {
        using var editor = new EditorFixture();
        using var region = new MagnifyAnnotation { StartPoint = new(12, 12), EndPoint = new(60, 56) };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 34);
        var combo = Assert.Single(editor.View.GetVisualDescendants().OfType<ComboBox>(),
            input => input.Name == "MagnifyShapeInput");
        var amount = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            input => input.Name == "MagnifyAmountInput");
        var amountText = Assert.Single(amount.GetVisualDescendants().OfType<TextBox>());

        foreach (var control in new Control[] { combo, amountText })
        {
            Assert.True(control.Focus(), control.Name);
            editor.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
            editor.Window.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
            editor.Window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
            editor.Window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal(EditorTool.Select, editor.Vm.ActiveTool);
            Assert.Equal(region.Id, editor.Core.SelectedAnnotation?.Id);
            Assert.Equal(new SKPoint(12, 12), Assert.Single(editor.Core.Annotations).StartPoint);
        }

        Assert.True(editor.View.Focus());
        var spinner = Assert.Single(amount.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_IncreaseButton");
        spinner.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete });
        Assert.Equal(region.Id, editor.Core.SelectedAnnotation?.Id);
    }

    [AvaloniaFact]
    public void NumericInputsPlaceDecreaseAndIncreaseOnOppositeSides()
    {
        using var editor = new EditorFixture();
        editor.Vm.ActiveTool = EditorTool.Magnify;
        Dispatcher.UIThread.RunJobs();

        var amount = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            input => input.Name == "MagnifyAmountInput");
        AssertSpinnerLayout(amount);

        editor.Vm.ActiveTool = EditorTool.Text;
        Dispatcher.UIThread.RunJobs();
        var inputs = editor.View.GetVisualDescendants().OfType<NumericUpDown>().ToArray();
        AssertSpinnerLayout(Assert.Single(inputs, input => input.Name == "TextPaddingInput"));
        var fontSize = Assert.Single(inputs, input => input.Name == "FontSizeInput");
        AssertSpinnerLayout(fontSize);
        var increase = Assert.Single(fontSize.GetVisualDescendants().OfType<RepeatButton>(),
            button => button.Name == "PART_IncreaseButton");
        increase.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(49f, editor.Vm.FontSize);
        var fontText = Assert.Single(fontSize.GetVisualDescendants().OfType<TextBox>());
        Assert.True(fontText.Focus());
        fontSize.SetCurrentValue(NumericUpDown.ValueProperty, null);
        Assert.True(editor.View.Focus());
        Assert.Equal(49m, fontSize.Value);

        static void AssertSpinnerLayout(NumericUpDown input)
        {
            var descendants = input.GetVisualDescendants().ToArray();
            var text = Assert.Single(descendants.OfType<TextBox>(), control => control.Name == "PART_TextBox");
            var decrease = Assert.Single(descendants.OfType<RepeatButton>(), control => control.Name == "PART_DecreaseButton");
            var increase = Assert.Single(descendants.OfType<RepeatButton>(), control => control.Name == "PART_IncreaseButton");
            Assert.Equal(Avalonia.Media.TextAlignment.Center, text.TextAlignment);
            Assert.Equal("−", decrease.Content);
            Assert.Equal("+", increase.Content);
            var textPosition = text.TranslatePoint(default, input)!.Value;
            Assert.True(decrease.TranslatePoint(default, input)!.Value.X < textPosition.X);
            Assert.True(increase.TranslatePoint(default, input)!.Value.X > textPosition.X);
        }
    }

    [AvaloniaFact]
    public void MagnifySpinnerStepsUndoTogether()
    {
        using var editor = new EditorFixture();
        using var region = new MagnifyAnnotation { StartPoint = new(12, 12), EndPoint = new(60, 56) };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 34);
        var amount = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            input => input.Name == "MagnifyAmountInput");
        var up = Assert.Single(amount.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_IncreaseButton");
        for (int i = 0; i < 3; i++)
            up.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(3.5m, amount.Value);
        Assert.Equal(3.5f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
        editor.Vm.RedoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3.5f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
    }

    [AvaloniaFact]
    public void MagnifySpinnerStepRightAfterUndoStartsNewEditAndClearsRedo()
    {
        using var editor = new EditorFixture();
        using var region = new MagnifyAnnotation { StartPoint = new(12, 12), EndPoint = new(60, 56) };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 34);
        var amount = Assert.Single(editor.View.GetVisualDescendants().OfType<NumericUpDown>(),
            input => input.Name == "MagnifyAmountInput");
        var up = Assert.Single(amount.GetVisualDescendants().OfType<Button>(), b => b.Name == "PART_IncreaseButton");
        up.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(editor.Core.CanRedo);

        // 600 ms 内紧接着再步进：不得合并进已撤销的编辑，否则重做栈不会被清空
        up.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(editor.Core.CanRedo);
        Assert.Equal(2.5f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2f, Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation).Amount);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void MagnifyCopiesGetIndependentIdsAndSampleTheirNewPositions(bool ellipse)
    {
        using var bitmap = new SKBitmap(88, 72);
        for (int x = 0; x < bitmap.Width; x++)
            for (int y = 0; y < bitmap.Height; y++)
                bitmap.SetPixel(x, y, new SKColor((byte)(x * 2), 0, (byte)(y * 2)));
        using var editor = new EditorFixture(bitmap);
        using var region = new MagnifyAnnotation
        {
            StartPoint = new(12, 12),
            EndPoint = new(60, 46),
            SourcePoint = new(12, 50),
            Amount = 3.5f,
            IsEllipse = ellipse
        };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(36, 29);
        editor.Window.KeyPress(Key.D, RawInputModifiers.Control, PhysicalKey.D, "d");
        editor.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
        editor.Window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
        Dispatcher.UIThread.RunJobs();

        var regions = editor.Core.Annotations.Cast<MagnifyAnnotation>().ToArray();
        Assert.Equal(3, regions.Select(a => a.Id).Distinct().Count());
        Assert.All(regions, a =>
        {
            Assert.Equal(3.5f, a.Amount);
            Assert.Equal(ellipse, a.IsEllipse);
            a.UpdateEffect(editor.Core.SourceImage!);
        });
        Assert.All(regions[1..], copy =>
        {
            Assert.NotEqual(regions[0].StartPoint, copy.StartPoint);
            Assert.Equal(copy.StartPoint - regions[0].StartPoint, copy.SourcePoint - regions[0].SourcePoint);
            Assert.NotEqual(regions[0].EffectBitmap!.GetPixel(24, 17), copy.EffectBitmap!.GetPixel(24, 17));
        });
        regions[1].Amount = 5;
        Assert.Equal(3.5f, regions[0].Amount);
        Assert.Equal(3.5f, regions[2].Amount);
    }

    [Fact]
    public void MagnifyAtTheEdgeKeepsItsSamplingCenterAsItRotates()
    {
        using var bitmap = new SKBitmap(80, 60);
        for (int x = 0; x < bitmap.Width; x++)
            for (int y = 0; y < bitmap.Height; y++)
                bitmap.SetPixel(x, y, new SKColor((byte)(x * 3), 40, 0));
        using var region = new MagnifyAnnotation { StartPoint = new(-20, 10), EndPoint = new(40, 50) };
        region.UpdateEffect(bitmap);
        var before = region.EffectBitmap!.GetPixel(40, 20);
        Assert.InRange(before.Red, 43, 47);

        region.RotationAngle = 0.1f;
        region.UpdateEffect(bitmap);
        Assert.InRange((int)region.EffectBitmap!.GetPixel(40, 20).Red - before.Red, -1, 1);
        region.RotationAngle = 45;
        region.UpdateEffect(bitmap);
        Assert.Equal(255, region.EffectBitmap!.GetPixel(40, 20).Alpha);

        region.RotationAngle = 0;
        region.StartPoint = new SKPoint(-70, 10);
        region.EndPoint = new SKPoint(-10, 50);
        region.UpdateEffect(bitmap);
        Assert.Equal(new SKColor(0, 40, 0), region.EffectBitmap!.GetPixel(0, 0));
    }

    [AvaloniaFact]
    public void MagnifyMovesSourceIndependentlyAndWithItsDisplayAcrossUndoRedo()
    {
        using var editor = new EditorFixture(new SKBitmap(100, 100));
        using var region = new MagnifyAnnotation
        {
            StartPoint = new(38, 25),
            EndPoint = new(80, 65),
            SourcePoint = new(12, 66),
            RotationAngle = 15
        };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(59, 45);
        Assert.True(region.HitTest(new SKPoint(14, 66), 3));
        Assert.False(region.HitTest(new SKPoint(12, 56), 3)); // 显示源轮廓
        Assert.False(region.HitTest(new SKPoint(28, 59), 3)); // 连接线

        Drag(new Point(12, 66), new Point(18, 77));
        var afterSourceDrag = Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(new SKPoint(18, 77), afterSourceDrag.SourcePoint);
        Assert.Equal(new SKPoint(38, 25), afterSourceDrag.StartPoint);
        Assert.Equal(new SKPoint(80, 65), afterSourceDrag.EndPoint);
        Assert.Equal(15, afterSourceDrag.RotationAngle);

        Drag(new Point(59, 45), new Point(68, 51));
        var afterDisplayDrag = Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(new SKPoint(47, 31), afterDisplayDrag.StartPoint);
        Assert.Equal(new SKPoint(89, 71), afterDisplayDrag.EndPoint);
        Assert.Equal(new SKPoint(27, 83), afterDisplayDrag.SourcePoint);

        CheckHistory(redo: false, new SKPoint(18, 77));
        CheckHistory(redo: false, new SKPoint(12, 66));
        CheckHistory(redo: true, new SKPoint(18, 77));
        CheckHistory(redo: true, new SKPoint(27, 83));

        void Drag(Point start, Point end)
        {
            var from = editor.Canvas.TranslatePoint(start, editor.Window)!.Value;
            var to = editor.Canvas.TranslatePoint(end, editor.Window)!.Value;
            editor.Window.MouseDown(from, MouseButton.Left);
            editor.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            editor.Window.MouseUp(to, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        void CheckHistory(bool redo, SKPoint source)
        {
            (redo ? editor.Vm.RedoCommand : editor.Vm.UndoCommand).Execute(null);
            Dispatcher.UIThread.RunJobs();
            var restored = Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation);
            Assert.Equal(region.Id, restored.Id);
            Assert.Equal(source, restored.SourcePoint);
        }
    }

    [AvaloniaTheory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 90)]
    [InlineData(true, 90)]
    public void MagnifyCaptureIncludesBothOutlinesAndTheConnectorInImageCoordinates(bool ellipse, int rotation)
    {
        var bitmap = new SKBitmap(100, 72);
        bitmap.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(69, 29, 6, 6, paint);
        using var editor = new EditorFixture(bitmap);
        using var magnify = new MagnifyAnnotation
        {
            StartPoint = new(10, 16),
            EndPoint = new(50, 48),
            SourcePoint = new(72, 32),
            StrokeColor = SKColors.Magenta.ToString(),
            StrokeWidth = 4,
            IsEllipse = ellipse,
            RotationAngle = rotation
        };
        var lower = ColoredRectangle(SKColors.Red, new(12, 22), new(48, 42));
        editor.LoadAnnotations(lower, magnify);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(30, 32);
        Assert.Equal(magnify.Id, editor.Core.SelectedAnnotation?.Id);

        var source = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        var composite = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, TestContext.Current.CancellationToken);
        using var rendered = PixelBridge.ToBitmap(composite);
        Assert.Equal((100, 72), (rendered.Width, rendered.Height));
        Assert.Equal(SKColors.Blue, rendered.GetPixel(30, 32)); // 显示器采样显示源中心
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(30, rotation == 0 ? 16 : 12)); // 显示器轮廓
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(72, rotation == 0 ? 24 : 22)); // 显示源轮廓
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(56, 32)); // 连接线
        Assert.Equal(SKColors.Blue, rendered.GetPixel(72, 32)); // 源点手柄不进入成图
        Assert.Equal((byte)0, rendered.GetPixel(42, 32).Alpha); // 连接线与下层标注被显示器遮住
        Assert.Equal((byte)0, rendered.GetPixel(0, 0).Alpha);
    }

    [AvaloniaFact]
    public void MagnifyCaptureClipsTheDiagonalConnectorOutOfBothFrames()
    {
        var bitmap = new SKBitmap(100, 80);
        bitmap.Erase(SKColors.Transparent);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
            canvas.DrawRect(69, 53, 6, 6, paint);
        using var editor = new EditorFixture(bitmap);
        using var magnify = new MagnifyAnnotation
        {
            StartPoint = new(8, 12),
            EndPoint = new(40, 36),
            SourcePoint = new(72, 56),
            StrokeColor = SKColors.Magenta.ToString(),
            StrokeWidth = 2
        };
        editor.LoadAnnotations(magnify);

        var source = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        var composite = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, TestContext.Current.CancellationToken);
        using var rendered = PixelBridge.ToBitmap(composite);
        Assert.Equal((100, 80), (rendered.Width, rendered.Height));
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(48, 40)); // 连线位于两个框之间
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(30, 12)); // 显示器描边
        Assert.Equal(SKColors.Magenta, rendered.GetPixel(72, 50)); // 显示源描边
        Assert.Equal(0, rendered.GetPixel(34, 30).Alpha); // 显示器内的透明像素
        Assert.Equal(0, rendered.GetPixel(67, 53).Alpha); // 显示源内的透明像素
        Assert.Equal(SKColors.Blue, rendered.GetPixel(70, 55)); // 显示源内的不透明像素
    }

    [AvaloniaFact]
    public void LegacyMagnifyRendersOutlinesAndConnectorAfterMovingSource()
    {
        var bitmap = new SKBitmap(100, 72);
        bitmap.Erase(SKColors.Transparent);
        using var editor = new EditorFixture(bitmap);
        using var legacy = new MagnifyAnnotation
        {
            StartPoint = new(10, 16),
            EndPoint = new(50, 48),
            StrokeColor = "#00000000",
            StrokeWidth = 0
        };
        var json = System.Text.Json.Nodes.JsonNode.Parse(PersistenceFixture.Trace(100, 72, [legacy]))!;
        json["app"] = "lv6-remark 0.1.0";
        Assert.True(json["annotations"]![0]!.AsObject().Remove("sourcePoint"));
        var trace = new TraceSerializer().Deserialize(Encoding.UTF8.GetBytes(json.ToJsonString()),
            new TraceCanvas(100, 72), new FtifLimits());
        using var loaded = Assert.IsType<MagnifyAnnotation>(Assert.Single(trace.Annotations));
        editor.LoadAnnotations(loaded);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(30, 32);
        editor.Drag(new Point(30, 32), new Point(72, 32));
        var moved = Assert.IsType<MagnifyAnnotation>(editor.Core.SelectedAnnotation);
        Assert.Equal(new SKPoint(72, 32), moved.SourcePoint);
        Assert.Equal(legacy.StartPoint, moved.StartPoint);

        var source = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        var composite = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, TestContext.Current.CancellationToken);
        using var rendered = PixelBridge.ToBitmap(composite);
        var outline = SKColor.Parse("#ef4444");
        Assert.Equal(outline, rendered.GetPixel(30, 16));
        Assert.Equal(outline, rendered.GetPixel(72, 24));
        Assert.Equal(outline, rendered.GetPixel(56, 32));
    }



    [AvaloniaFact]
    public void RotatedMagnifyEllipseHasRotatedHoverOutlines()
    {
        using var editor = new EditorFixture();
        using var region = new MagnifyAnnotation
        {
            StartPoint = new(12, 20),
            EndPoint = new(68, 52),
            IsEllipse = true,
            RotationAngle = 45
        };
        editor.LoadAnnotations(region);
        editor.Vm.ActiveTool = EditorTool.Select;
        var center = editor.Canvas.TranslatePoint(new Point(40, 36), editor.Window)!.Value;
        editor.Window.MouseMove(center);
        Dispatcher.UIThread.RunJobs();

        var outlines = editor.View.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>()
            .Where(ellipse => ellipse.StrokeDashArray?.Count == 2).ToArray();
        Assert.Equal(2, outlines.Length);
        Assert.All(outlines, ellipse =>
            Assert.Equal(45, Assert.IsType<RotateTransform>(ellipse.RenderTransform).Angle));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MagnifyCapturesBottomPixelsAndPreservesSavedOrderAcrossDeleteAndUndo(bool transparent)
    {
        using var files = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var sourceBitmap = new SKBitmap(new SKImageInfo(88, 72, SKColorType.Bgra8888,
            transparent ? SKAlphaType.Premul : SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(sourceBitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.Clear(transparent ? SKColors.Transparent : SKColors.Orange);
            canvas.DrawRect(32, 0, 8, 72, paint);
        }
        using var editor = new EditorFixture(sourceBitmap);
        var source = PixelBridge.FromBitmap(editor.Core.SourceImage!);
        var bottom = ColoredRectangle(SKColors.Red, new(6, 6), new(70, 62));
        editor.LoadAnnotations(bottom);
        editor.Vm.ActiveTool = EditorTool.Magnify;
        editor.Vm.MagnifyAmount = 3f;
        editor.Vm.MagnifyShapeIndex = transparent ? 1 : 0;
        var start = editor.Canvas.TranslatePoint(new Point(12, 12), editor.Window)!.Value;
        var end = editor.Canvas.TranslatePoint(new Point(60, 56), editor.Window)!.Value;
        editor.Window.MouseDown(start, MouseButton.Left);
        editor.Window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        var preview = Assert.IsType<MagnifyAnnotation>(editor.Canvas.Children[1].Tag);
        Assert.Equal(new SKPoint(36, 34), preview.SourcePoint);
        Assert.Equal(SKColors.Blue, preview.EffectBitmap!.GetPixel(24, 22));
        editor.Window.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(bottom.Id, editor.Core.Annotations[0].Id);
        var magnify = Assert.IsType<MagnifyAnnotation>(editor.Core.Annotations[1]);
        Assert.Equal(new SKPoint(0, 67), magnify.SourcePoint);
        Assert.Equal(magnify.Id, Assert.IsType<MagnifyAnnotation>(editor.Canvas.Children[1].Tag).Id);

        magnify.SourcePoint = new SKPoint(36, 65);
        var top = ColoredRectangle(SKColors.Lime, new(38, 22), new(50, 42));
        editor.LoadAnnotations(bottom, magnify, top);
        editor.Vm.ActiveTool = EditorTool.Select;
        editor.Click(28, 34);
        editor.Window.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, "");
        Assert.Equal(magnify.Id, editor.Core.Annotations[0].Id);
        var behind = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, ct);
        using (var rendered = PixelBridge.ToBitmap(behind))
            Assert.Equal(SKColors.Red, rendered.GetPixel(28, 34));
        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(magnify.Id, editor.Core.Annotations[1].Id);

        var codec = new FtifCodec(PersistenceFixture.Limits);
        var serializer = PersistenceFixture.Serializer;
        var importer = new ImageImportDispatcher(codec, serializer, PersistenceFixture.Limits);
        var active = files.Host.Active!;
        var document = new ImportedDocument(new ImageInfo(source.Width, source.Height, 0, 0), active.Path,
            source, [], PersistenceFixture.DefaultDpi, false, false, false, null);
        var capture = editor.View.CreateDocumentCapture(files.Host, () => document, _ => Task.FromResult(true),
            serializer, PersistenceFixture.Limits, "1.0.0");
        var save = new SaveService(new DocumentOperationGate(), files.Host, files.Dialogs, capture, codec,
            serializer, PersistenceFixture.Limits, "1.0.0");

        var saved = Assert.IsType<SaveOutcome.Committed>(await save.SaveAsync(new(active.Id, SaveIntent.Save), ct));
        using var input = File.OpenRead(saved.FtifPath);
        var savedProject = codec.Read(input, ct);
        var composite = Assert.IsType<PixelBuffer>(savedProject.Composite);
        Assert.Contains("\"$type\":\"Magnify\"", Encoding.UTF8.GetString(savedProject.TraceUtf8.Span));
        Assert.Equal(source.ComputeSha256(), savedProject.BaseImage!.ComputeSha256());
        using (var rendered = PixelBridge.ToBitmap(composite))
        {
            Assert.Equal(transparent ? SKColors.Red : SKColors.Orange, rendered.GetPixel(16, 16));
            Assert.Equal(SKColors.Blue, rendered.GetPixel(28, 34));
            Assert.Equal(SKColors.Lime, rendered.GetPixel(44, 34));
            if (transparent)
                Assert.Equal(0, rendered.GetPixel(17, 34).Alpha);
            else
                Assert.Equal(SKColors.Orange, rendered.GetPixel(17, 34));
        }

        var reopened = Assert.IsType<ImportedDocument>(await importer.OpenAsync(new(saved.FtifPath, ImportPurpose.Edit), ct));
        Assert.False(reopened.FlatReadOnly);
        var ids = new[] { bottom.Id, magnify.Id, top.Id };
        Assert.Equal(ids, reopened.Objects.Select(a => a.Id));
        var restored = Assert.IsType<MagnifyAnnotation>(reopened.Objects[1]);
        Assert.Equal(EditorTool.Magnify, restored.ToolType);
        Assert.Equal(3f, restored.Amount);
        Assert.Equal(transparent, restored.IsEllipse);
        Assert.Equal(new SKPoint(36, 65), restored.SourcePoint);
        editor.View.InstallDocument(editor.Vm, reopened);
        editor.Vm.SelectToolCommand.Execute(EditorTool.Select);
        Dispatcher.UIThread.RunJobs();

        editor.Click(28, 34);
        Assert.Equal(magnify.Id, editor.Core.SelectedAnnotation?.Id);
        editor.Vm.DeleteSelectedCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { bottom.Id, top.Id }, editor.Core.Annotations.Select(a => a.Id));
        var withoutMagnify = editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, ct);
        using (var rendered = PixelBridge.ToBitmap(withoutMagnify))
            Assert.Equal(SKColors.Red, rendered.GetPixel(28, 34));

        editor.Vm.UndoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ids, editor.Core.Annotations.Select(a => a.Id));
        Assert.Equal(composite.ComputeSha256(),
            editor.View.CaptureDocumentComposite(source, editor.Core.Annotations, ct).ComputeSha256());
        Assert.Equal(source.ComputeSha256(), PixelBridge.FromBitmap(editor.Core.SourceImage!).ComputeSha256());

        var legacyImporter = new ImageImportDispatcher(codec, new FirstReleaseTraceSerializer(), PersistenceFixture.Limits);
        var legacy = Assert.IsType<ImportedDocument>(await legacyImporter.OpenAsync(new(saved.FtifPath, ImportPurpose.Edit), ct));
        Assert.True(legacy.FlatReadOnly);
        Assert.Equal("Magnify", legacy.TraceCompatibility?.Discriminator);
        Assert.Empty(legacy.Objects);
        Assert.Equal(composite.ComputeSha256(), legacy.BaseOrFlat.ComputeSha256());
    }

    private static RectangleAnnotation ColoredRectangle(SKColor color, SKPoint start, SKPoint end) => new()
    {
        FillColor = color.ToString(),
        StartPoint = start,
        EndPoint = end,
        StrokeWidth = 0,
        ShadowEnabled = false
    };

    // 模拟首批读取器不识别新增鉴别器，验证现有 FF-005 分流。
    private sealed class FirstReleaseTraceSerializer : ITraceSerializer
    {
        public byte[] Serialize(AnnotationTrace value, FtifLimits limits) =>
            PersistenceFixture.Serializer.Serialize(value, limits);

        public AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, TraceCanvas expected, FtifLimits limits)
        {
            var trace = PersistenceFixture.Serializer.Deserialize(utf8, expected, limits);
            if (trace.Annotations.Any(a => a is MagnifyAnnotation))
                throw new TraceCompatibilityException(null, "Magnify");
            return trace;
        }
    }
}
