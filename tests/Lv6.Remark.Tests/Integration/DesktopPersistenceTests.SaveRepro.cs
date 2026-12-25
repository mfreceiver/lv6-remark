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
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaFact]
    public async Task ReportedProjectCapturesAfterEachEditAndSavesInPlace()
    {
        await using var app = new DesktopFixture();
        string path = Path.Combine(app.Root, "save-repro.ftif");
        ReproProjectBuilder.Write(path, app.Ct);
        await app.StartAsync(path);

        var view = app.Editor.Workspace;
        var model = app.Editor.Model;
        var core = app.Core;
        var canvas = view.FindControl<Canvas>("AnnotationCanvas")!;
        var overlay = view.FindControl<Canvas>("OverlayCanvas")!;
        var rows = view.FindControl<AnnotationListPanel>("AnnotationList")!.FindControl<StackPanel>("Rows")!;
        var source = ReadProject(path).BaseImage!;
        Assert.Equal((878, 656), (source.Width, source.Height));
        Assert.Equal(17, core.Annotations.Count);
        var balloons = core.Annotations.OfType<SpeechBalloonAnnotation>().ToArray();
        Assert.Equal(6, balloons.Length);
        Assert.Equal(4, balloons.Count(a => a.Text.Length == 0));
        var smallBalloon = balloons.MinBy(a => a.GetBounds().Width)!;
        Assert.Equal((20f, 11f, ""), (smallBalloon.GetBounds().Width, smallBalloon.GetBounds().Height, smallBalloon.Text));
        var lenses = core.Annotations.OfType<MagnifyAnnotation>().ToArray();
        Assert.Collection(lenses,
            lens => Assert.Equal((new SKPoint(81, 615), 15f), (lens.SourcePoint, lens.RotationAngle)),
            lens => Assert.Equal((new SKPoint(737.5f, 584), 0f), (lens.SourcePoint, lens.RotationAngle)));
        Assert.Equal(71, Assert.Single(core.Annotations.OfType<FreehandAnnotation>()).Points.Count);
        Assert.Equal("1 11 ", Assert.Single(core.Annotations.OfType<TextAnnotation>()).Text);

        model.Zoom = 0.68;
        Dispatcher.UIThread.RunJobs();
        Capture("打开");
        var ellipse = core.Annotations.OfType<EllipseAnnotation>().First().Id;
        var balloon = smallBalloon.Id;
        var magnify = lenses[^1].Id;

        ReorderAction(ellipse, up: true, "清单上移");
        Assert.Equal(ellipse, core.Annotations[1].Id);
        ReorderAction(ellipse, up: false, "清单下移");
        Assert.Equal(ellipse, core.Annotations[0].Id);
        ListAction(balloon, Strings.AnnotationList_Hide, "隐藏空文字气泡");
        Assert.False(Find(balloon).IsVisible);
        ListAction(balloon, Strings.AnnotationList_Lock, "锁定隐藏气泡");
        Assert.True(Find(balloon).IsLocked);
        History(redo: false, "撤销锁定");
        Assert.False(Find(balloon).IsLocked);
        History(redo: true, "重做锁定");
        Assert.True(Find(balloon).IsLocked);
        ListAction(balloon, Strings.AnnotationList_Show, "显示锁定的空文字气泡");
        Assert.True(Find(balloon).IsVisible);

        SelectAction(magnify, "选择小数坐标的放大镜");
        var lens = Assert.IsType<MagnifyAnnotation>(Find(magnify));
        var displayBounds = lens.GetBounds();
        var displayCenter = new SKPoint(displayBounds.MidX, displayBounds.MidY);
        var originalStart = lens.StartPoint;
        var originalSource = lens.SourcePoint;
        Drag(ToWindow(displayCenter), ToWindow(displayCenter + new SKPoint(13, 9)), "拖动放大镜");
        Assert.Equal(originalStart + new SKPoint(13, 9), lens.StartPoint);
        Assert.Equal(originalSource + new SKPoint(13, 9), lens.SourcePoint);

        originalStart = lens.StartPoint;
        originalSource = lens.SourcePoint;
        Drag(HandleCenter("MagnifySource"), ToWindow(originalSource + new SKPoint(-15, -12)), "拖动放大镜源点");
        Assert.NotEqual(originalSource, lens.SourcePoint);
        Assert.Equal(originalStart, lens.StartPoint);

        float width = lens.GetBounds().Width;
        var right = lens.GetBounds();
        Drag(ToWindow(new SKPoint(right.Right, right.MidY)),
            ToWindow(new SKPoint(right.Right + 16, right.MidY)), "放大镜尺寸手柄");
        Assert.Equal(width + 16, lens.GetBounds().Width);
        var bounds = lens.GetBounds();
        var center = new SKPoint(bounds.MidX, bounds.MidY);
        // 该角度使最小宽度的两端横跨 512。端点存为单精度时，两端的舍入间隔不同。
        const double rotation = 41.00132751464844 * Math.PI / 180;
        Drag(HandleCenter("Rotate"), canvas.TranslatePoint(new Point(center.X + 104 * Math.Sin(rotation),
            center.Y - 104 * Math.Cos(rotation)), app.Editor)!.Value, "旋转放大镜");
        Assert.NotEqual(0, lens.RotationAngle);
        History(redo: false, "撤销旋转与效果重建");
        Assert.Equal(0, Assert.IsType<MagnifyAnnotation>(Find(magnify)).RotationAngle);
        History(redo: true, "重做旋转与效果重建");
        lens = Assert.IsType<MagnifyAnnotation>(Find(magnify));
        Assert.NotEqual(0, lens.RotationAngle);
        SelectAction(magnify, "重做后选择放大镜");
        Drag(HandleCenter("RightCenter"), ToWindow(center - new SKPoint(100 * (float)Math.Cos(rotation),
            100 * (float)Math.Sin(rotation))), "将旋转的放大镜缩至最窄");
        float narrowWidth = lens.GetBounds().Width;
        Assert.True(narrowWidth is >= 1 and < 1.001f,
            $"从 {bounds} 按 {lens.RotationAngle:R}° 缩放后为 {lens.GetBounds()}，宽 {narrowWidth:R}。");
        Assert.NotNull(lens.EffectBitmap);

        var firstNumber = core.Annotations.OfType<NumberAnnotation>().First().Id;
        SelectAction(firstNumber, "选择编号");
        EditNumber(next: false, 5, "当前编号与已有编号交换");
        Assert.Equal(5, Assert.IsType<NumberAnnotation>(Find(firstNumber)).Number);
        Assert.Equal(new[] { 5, 2 }, core.Annotations.OfType<NumberAnnotation>().Select(a => a.Number));

        model.ActiveTool = EditorTool.Step;
        Capture("切换编号工具");
        Dispatcher.UIThread.RunJobs();
        EditNumber(next: true, 5, "下一编号跳过已占用号码");
        Assert.Equal(6, core.NumberCounter);
        app.Click(75, 210);
        Capture("新增编号");
        Assert.Equal(6, Assert.IsType<NumberAnnotation>(core.Annotations[^1]).Number);

        app.Draw(EditorTool.Rectangle, new Point(25, 30), new Point(66, 70));
        Capture("新增矩形");
        Guid first = core.Annotations[^1].Id;
        app.Draw(EditorTool.Rectangle, new Point(76, 85), new Point(122, 128));
        Capture("再新增矩形");
        Guid second = core.Annotations[^1].Id;
        model.ActiveTool = EditorTool.Select;
        ClickWithControl(new SKPoint(25, 50));
        Capture("Ctrl 选中单个标注");
        ClickWithControl(new SKPoint(76, 105));
        Capture("Ctrl 多选");
        Assert.Equal(2, model.SelectedAnnotationCount);
        var start = Find(first).StartPoint;
        var otherStart = Find(second).StartPoint;
        app.Editor.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
        Capture("多选右移");
        Assert.Equal(start + new SKPoint(1, 0), Find(first).StartPoint);
        Assert.Equal(otherStart + new SKPoint(1, 0), Find(second).StartPoint);
        app.Editor.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Capture("多选删除");
        Assert.DoesNotContain(core.Annotations, a => a.Id == first || a.Id == second);

        await app.SaveWithKeyboardAsync();
        Assert.False(model.IsDirty);
        var saved = ReadProject(path);
        Assert.Equal(source.ComputeSha256(), saved.BaseImage!.ComputeSha256());
        var trace = ReadTrace(saved);
        Assert.Equal(core.Annotations.Select(a => a.Id), trace.Annotations.Select(a => a.Id));
        Assert.Equal(narrowWidth, trace.Annotations.OfType<MagnifyAnnotation>().Single(a => a.Id == lens.Id).GetBounds().Width);

        Annotation Find(Guid id) => core.Annotations.Single(a => a.Id == id);

        void Capture(string step)
        {
            try
            {
                var pixels = view.CaptureDocumentComposite(source, core.Annotations, app.Ct);
                Assert.True((pixels.Width, pixels.Height) == (source.Width, source.Height), step);
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"编辑步骤「{step}」后捕获失败。", ex);
            }
        }

        Grid Row(Guid id) => Assert.IsType<Grid>(Assert.IsType<Border>(Assert.Single(rows.Children, control => Equals(control.Tag, id))).Child);

        // D85 之后清单行 = [拖拽手柄, 选择(ToggleButton), 显隐, 锁定, 删除]。
        void ListAction(Guid id, string toolTip, string step)
        {
            var button = Assert.IsType<Button>(Assert.Single(Row(id).Children, control =>
                control is Button && Equals(ToolTip.GetTip(control), toolTip)));
            Assert.True(button.IsEnabled, step);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        void SelectAction(Guid id, string step)
        {
            var select = Assert.IsType<ToggleButton>(Row(id).Children[1]);
            Assert.True(select.IsEnabled, step);
            select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        void ReorderAction(Guid id, bool up, string step)
        {
            ReorderThroughList(app.Editor, Row(id), up);
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        void History(bool redo, string step)
        {
            (redo ? model.RedoCommand : model.UndoCommand).Execute(null);
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        Point ToWindow(SKPoint point) => canvas.TranslatePoint(new Point(point.X, point.Y), app.Editor)!.Value;

        Point HandleCenter(string tag)
        {
            var handle = Assert.Single(overlay.Children.OfType<Border>(), c => Equals(c.Tag, tag) && c.IsEffectivelyVisible);
            return handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), app.Editor)!.Value;
        }

        void Drag(Point startPoint, Point endPoint, string step)
        {
            app.Editor.MouseDown(startPoint, MouseButton.Left);
            app.Editor.MouseMove(endPoint, RawInputModifiers.LeftMouseButton);
            app.Editor.MouseUp(endPoint, MouseButton.Left);
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        void EditNumber(bool next, int number, string step)
        {
            var input = Assert.Single(view.GetVisualDescendants().OfType<NumberInput>(),
                control => control.IsNextNumber == next && control.IsEffectivelyVisible);
            var textBox = Assert.Single(input.GetVisualDescendants().OfType<TextBox>());
            Assert.True(textBox.Focus(), step);
            textBox.Text = number.ToString();
            app.Editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Capture(step);
            Dispatcher.UIThread.RunJobs();
        }

        void ClickWithControl(SKPoint point)
        {
            var position = ToWindow(point);
            app.Editor.MouseDown(position, MouseButton.Left, RawInputModifiers.Control);
            app.Editor.MouseUp(position, MouseButton.Left, RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
        }
    }
}
