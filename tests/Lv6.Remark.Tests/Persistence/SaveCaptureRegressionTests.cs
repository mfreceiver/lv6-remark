using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tests.Snapshots;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>覆盖保存的轨迹错误、原图捕获和自愈路径。</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class SaveCaptureRegressionTests
{
    private static readonly string[] CaptureStages = ["提交编辑", "轨迹", "合成", "构建", "渲染", "转换", "总计"];
    private static readonly string[] SaveStagesWithTotal = ["捕获", "准备", "编码", "刷盘", "回读", "修订检查", "冲突检查", "提交", "提交后通知", "总计"];

    [AvaloniaTheory]
    [InlineData(EditorTool.Blur, 0, 0)]
    [InlineData(EditorTool.Blur, 0.5f, 20)]
    [InlineData(EditorTool.Pixelate, 0.5f, 0)]
    [InlineData(EditorTool.Pixelate, 0, 20)]
    [InlineData(EditorTool.Highlight, 0.5f, 20)]
    [InlineData(EditorTool.Magnify, 0.5f, 0)]
    public async Task CaptureRebuildsMissingEffectAndSkipsSubpixelRegion(EditorTool tool, float width, float rotation)
    {
        using var fixture = new CaptureWorkspace();
        using BaseEffectAnnotation effect = tool switch
        {
            EditorTool.Blur => new BlurAnnotation(),
            EditorTool.Pixelate => new PixelateAnnotation(),
            EditorTool.Highlight => new HighlightAnnotation(),
            EditorTool.Magnify => new MagnifyAnnotation(),
            _ => throw new ArgumentOutOfRangeException(nameof(tool))
        };
        effect.StartPoint = new(2, 2);
        effect.EndPoint = new(12, 12);
        effect.RotationAngle = rotation;
        fixture.View.RestoreAnnotations([effect]);
        Dispatcher.UIThread.RunJobs();
        var active = Assert.IsAssignableFrom<BaseEffectAnnotation>(Assert.Single(fixture.View.EditorCore.Annotations));
        var capture = fixture.MakeCapture();
        var baseline = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);

        active.DisposeEffect();
        var healed = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);
        Assert.NotNull(active.EffectBitmap);
        Assert.Equal(baseline.Composite.ComputeSha256(), healed.Composite.ComputeSha256());

        active.EndPoint = new(active.StartPoint.X + width, 12);
        active.UpdateEffect(fixture.View.EditorCore.SourceImage!);
        Assert.Null(active.EffectBitmap);
        var subpixel = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);
        Assert.Equal(fixture.EmptyCompositeHash, subpixel.Composite.ComputeSha256());
        var trace = PersistenceFixture.Serializer.Deserialize(subpixel.TraceUtf8,
            new TraceCanvas(subpixel.BaseImage.Width, subpixel.BaseImage.Height), PersistenceFixture.Limits);
        Assert.Equal(active.Id, Assert.Single(trace.Annotations).Id);
    }

    [AvaloniaTheory]
    [InlineData(true, 0)]
    [InlineData(false, 27)]
    public async Task OpaqueRgbaBaseWithBlurCapturesNoTransparencyAndSaves(bool ellipse, float rotation)
    {
        var pixels = OpaquePixels();
        using var fixture = new CaptureWorkspace(pixels);
        Assert.Equal(SKAlphaType.Opaque, fixture.View.EditorCore.SourceImage!.AlphaType);
        fixture.View.EditorCore.RevisionChanged += revision =>
            fixture.Host.Active = fixture.Host.Active! with { Revision = revision };
        using var effect = new BlurAnnotation
        {
            StartPoint = new(12, 10),
            EndPoint = new(46, 32),
            IsEllipse = ellipse,
            RotationAngle = rotation
        };
        fixture.View.RestoreAnnotations([effect]);
        Dispatcher.UIThread.RunJobs();

        var capture = fixture.MakeCapture();
        var snapshot = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);
        Assert.Equal(0, TransparentPixelCount(snapshot.Composite));

        var saved = Assert.IsType<SaveOutcome.Committed>(await fixture.SaveAsync(capture));
        using var file = File.OpenRead(saved.FtifPath);
        var project = FtifReader.Read(file, new FtifReadOptions(PersistenceFixture.Limits), fixture.Ct);
        Assert.Equal(PixelLayout.Rgb24, project.BaseImage!.Layout);
        Assert.Equal(PixelLayout.Rgb24, project.Composite!.Layout);
    }

    [AvaloniaTheory]
    [InlineData(true, 0)]
    [InlineData(false, 27)]
    public void TransparentRgbaBaseWithBlurKeepsTransparentEffectEdges(bool ellipse, float rotation)
    {
        var rows = OpaqueRows(64, 48);
        rows[rows.Length - 1] = 1;
        var pixels = new PixelBuffer(64, 48, PixelLayout.Rgba32Straight, rows);
        using var fixture = new CaptureWorkspace(pixels);
        Assert.Equal(SKAlphaType.Premul, fixture.View.EditorCore.SourceImage!.AlphaType);
        int baseline = TransparentPixelCount(
            fixture.View.CaptureDocumentComposite(pixels, [], fixture.Ct));
        using var effect = new BlurAnnotation
        {
            StartPoint = new(12, 10),
            EndPoint = new(46, 32),
            IsEllipse = ellipse,
            RotationAngle = rotation
        };
        fixture.View.RestoreAnnotations([effect]);
        Dispatcher.UIThread.RunJobs();

        int captured = TransparentPixelCount(
            fixture.View.CaptureDocumentComposite(pixels, fixture.View.EditorCore.Annotations, fixture.Ct));
        Assert.True(captured > baseline,
            $"透明底图的效果边缘应保留透明像素：基线 {baseline}，捕获 {captured}。");
    }

    [AvaloniaFact]
    public void CaptureUsesModelBeforeVisualRefreshAndWithHiddenOrStaleLiveRoot()
    {
        using var fixture = new CaptureWorkspace();
        var view = fixture.View;
        var root = view.FindControl<Grid>("CanvasContainer")!;
        var liveCanvas = view.FindControl<Canvas>("AnnotationCanvas")!;
        var red = new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13), FillColor = "#FFFF0000", StrokeWidth = 0 };
        var blue = new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13), FillColor = "#FF0000FF", StrokeWidth = 0 };

        view.RestoreAnnotations([red, blue]);
        Assert.Empty(liveCanvas.Children);
        var composite = view.CaptureDocumentComposite(PersistenceFixture.Pixels, view.EditorCore.Annotations, fixture.Ct);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, composite.GetRow(8).Slice(8 * 4, 4).ToArray());

        Dispatcher.UIThread.RunJobs();
        view.EditorCore.Select(view.EditorCore.Annotations[0]);
        view.EditorCore.BringToFront();
        Assert.Equal(red.Id, Assert.IsAssignableFrom<Annotation>(liveCanvas.Children[0].Tag).Id);
        root.IsVisible = false;
        root.Width = 1;
        view.IsVisible = false;
        liveCanvas.IsVisible = false;
        var reordered = view.CaptureDocumentComposite(PersistenceFixture.Pixels, view.EditorCore.Annotations, fixture.Ct);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, reordered.GetRow(8).Slice(8 * 4, 4).ToArray());

        view.EditorCore.Undo();
        Assert.Equal(composite.ComputeSha256(),
            view.CaptureDocumentComposite(PersistenceFixture.Pixels, view.EditorCore.Annotations, fixture.Ct).ComputeSha256());
        view.EditorCore.Redo();
        Assert.Equal(reordered.ComputeSha256(),
            view.CaptureDocumentComposite(PersistenceFixture.Pixels, view.EditorCore.Annotations, fixture.Ct).ComputeSha256());
    }

    [AvaloniaTheory]
    [InlineData("shape")]
    [InlineData("number")]
    [InlineData("pixelate")]
    [InlineData("blur")]
    public async Task I4_HiddenAnnotationLeavesNoPixelsInCompositeButStaysInTrace(string kind)
    {
        using var fixture = new CaptureWorkspace();
        var view = fixture.View;
        view.EditorCore.RevisionChanged += revision => fixture.Host.Active = fixture.Host.Active! with { Revision = revision };
        var pixels = PersistenceFixture.Pixels;
        string sourceHash = pixels.ComputeSha256();
        byte[] editorSource = SHA256.HashData(view.EditorCore.SourceImage!.Bytes);
        var visible = new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13), FillColor = "#FFFF0000", StrokeWidth = 0 };
        Annotation cover = kind switch
        {
            "shape" => new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13), FillColor = "#FF0000FF", StrokeWidth = 0 },
            "number" => new NumberAnnotation { Number = 2, StartPoint = new(2, 2), EndPoint = new(13, 13) },
            "pixelate" => new PixelateAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13) },
            _ => new BlurAnnotation { StartPoint = new(2, 2), EndPoint = new(13, 13) }
        };
        // 只有效果模板持有需要释放的 Skia 资源，其余标注不是 IDisposable。
        using (cover as IDisposable)
        {
            // 基准：不含待隐藏标注的画布。
            view.RestoreAnnotations([visible]);
            var baseline = view.CaptureDocumentComposite(pixels, view.EditorCore.Annotations, fixture.Ct);
            byte[] expected = Flatten(baseline);

            // 对照：同一标注可见时确实改变像素，排除“本来就不渲染”的空通过。
            view.RestoreAnnotations([visible, cover]);
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(expected, Flatten(view.CaptureDocumentComposite(pixels, view.EditorCore.Annotations, fixture.Ct)));

            var active = view.EditorCore.Annotations.ToArray();
            view.EditorCore.ToggleAnnotationVisibility(active[1]);
            Dispatcher.UIThread.RunJobs();
            var hidden = view.CaptureDocumentComposite(pixels, view.EditorCore.Annotations, fixture.Ct);
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, hidden.GetRow(8).Slice(8 * 4, 4).ToArray());
            Assert.Equal(expected, Flatten(hidden));

            var capture = fixture.MakeCapture();
            var snapshot = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);
            Assert.Equal(expected, Flatten(snapshot.Composite));
            Assert.Equal(sourceHash, snapshot.BaseImage.ComputeSha256());

            var saved = Assert.IsType<SaveOutcome.Committed>(await fixture.SaveAsync(capture));
            Assert.Equal(view.EditorCore.Revision, saved.Revision);
            using var file = File.OpenRead(saved.FtifPath);
            var project = FtifReader.Read(file, new FtifReadOptions(PersistenceFixture.Limits), fixture.Ct);
            Assert.Equal(baseline.Layout, project.Composite!.Layout);
            Assert.Equal(expected, Flatten(project.Composite));
            Assert.Equal(sourceHash, project.BaseImage!.ComputeSha256());
            var trace = PersistenceFixture.Serializer.Deserialize(project.TraceUtf8,
                new TraceCanvas(pixels.Width, pixels.Height), PersistenceFixture.Limits);
            Assert.Equal(active.Select(a => a.Id), trace.Annotations.Select(a => a.Id));
            Assert.Equal(cover.GetType(), trace.Annotations[1].GetType());
            Assert.True(trace.Annotations[0].IsVisible);
            Assert.False(trace.Annotations[1].IsVisible);
            Assert.Same(active[1], view.EditorCore.Annotations[1]);
            Assert.False(active[1].IsVisible);
            Assert.Equal(editorSource, SHA256.HashData(view.EditorCore.SourceImage!.Bytes));
        }
    }

    [AvaloniaTheory]
    [InlineData("count", "数量")]
    [InlineData("order", "标注 1")]
    [InlineData("identity", "标注 1")]
    [InlineData("visibility", "可见")]
    [InlineData("lock", "锁定")]
    public void CaptureDistinguishesModelAndSnapshotMismatches(string change, string expected)
    {
        using var fixture = new CaptureWorkspace();
        fixture.View.RestoreAnnotations([new RectangleAnnotation(), new EllipseAnnotation()]);
        var snapshot = fixture.View.GetAnnotationSnapshot().ToList();
        switch (change)
        {
            case "count": snapshot.RemoveAt(0); break;
            case "order": snapshot.Reverse(); break;
            case "identity": snapshot[0].Id = Guid.Empty; break;
            case "visibility": snapshot[0].IsVisible = false; break;
            case "lock": snapshot[0].IsLocked = true; break;
        }
        var ex = Assert.Throws<InvalidDataException>(() => fixture.View.CaptureDocumentComposite(
            PersistenceFixture.Pixels, snapshot, fixture.Ct));
        Assert.Contains(expected, ex.Message);
        if (change != "count")
            Assert.Contains(fixture.View.EditorCore.Annotations[0].Id.ToString(), ex.Message);
    }

    [AvaloniaFact]
    public async Task SaveRepairsIdsWithoutChangingNumbersOrReplacingObjects()
    {
        using var fixture = new CaptureWorkspace();
        var view = fixture.View;
        view.RestoreAnnotations([new NumberAnnotation { Number = 3 }, new NumberAnnotation { Number = 7 },
            new NumberAnnotation { Number = 9 }]);
        Dispatcher.UIThread.RunJobs();
        var original = view.EditorCore.Annotations.ToArray();
        original[1].Id = original[0].Id;
        original[2].Id = Guid.Empty;
        Guid retained = original[0].Id;
        view.EditorCore.RevisionChanged += revision => fixture.Host.Active = fixture.Host.Active! with { Revision = revision };

        var saved = Assert.IsType<SaveOutcome.Committed>(await fixture.SaveAsync(fixture.MakeCapture()));
        Assert.Equal(view.EditorCore.Revision, saved.Revision);
        using var file = File.OpenRead(saved.FtifPath);
        var project = FtifReader.Read(file, new FtifReadOptions(PersistenceFixture.Limits), fixture.Ct);
        var trace = PersistenceFixture.Serializer.Deserialize(project.TraceUtf8,
            new TraceCanvas(PersistenceFixture.Pixels.Width, PersistenceFixture.Pixels.Height), PersistenceFixture.Limits);
        Assert.Equal(original, view.EditorCore.Annotations);
        Assert.Equal(retained, trace.Annotations[0].Id);
        Assert.Equal(3, trace.Annotations.Select(a => a.Id).Distinct().Count());
        Assert.All(trace.Annotations, a => Assert.NotEqual(Guid.Empty, a.Id));
        Assert.Equal(new[] { 3, 7, 9 }, trace.Annotations.Cast<NumberAnnotation>().Select(a => a.Number));
        Assert.Equal(original.Select(a => a.Id), trace.Annotations.Select(a => a.Id));
    }

    [AvaloniaFact]
    public void NumberCreationAndCopyRecheckAnOccupiedCounter()
    {
        using var fixture = new CaptureWorkspace();
        var core = fixture.View.EditorCore;
        core.RestoreAnnotations([new NumberAnnotation { Number = 3 }, new NumberAnnotation { Number = 7 }]);
        var first = Assert.IsType<NumberAnnotation>(core.Annotations[0]);
        var second = Assert.IsType<NumberAnnotation>(core.Annotations[1]);
        core.SetNextNumber(4);
        second.Number = 4;
        var copy = Assert.IsType<NumberAnnotation>(core.DuplicateForUser(first));
        Assert.Equal(5, copy.Number);
        Assert.NotEqual(first.Id, copy.Id);
        Assert.True(core.ChangeNumber(first, copy.Number));
        Assert.Equal(3, copy.Number);

        core.SetNextNumber(6);
        second.Number = 6;
        core.Select(null);
        core.ActiveTool = EditorTool.Step;
        core.OnPointerPressed(new(100, 100));
        core.OnPointerReleased(new(100, 100));

        Assert.Equal(new[] { 5, 6, 3, 7 }, core.Annotations.Cast<NumberAnnotation>().Select(a => a.Number));
        Assert.Equal(4, core.Annotations.Select(a => a.Id).Distinct().Count());
    }

    [AvaloniaTheory]
    [InlineData("duplicate number", "标注 2（编号）", "编号 3 至少出现两次")]
    [InlineData("invalid number", "标注 1（编号）", "编号无效")]
    [InlineData("color", "标注 1（矩形）", "颜色无效")]
    [InlineData("size", "标注 1（矩形）", "坐标或尺寸无效")]
    [InlineData("point", "标注 1（矩形）", "坐标或尺寸无效")]
    [InlineData("shadow", "标注 1（矩形）", "阴影不透明度无效")]
    [InlineData("font", "标注 1（编号）", "字号无效")]
    [InlineData("pen limit", "标注 1（画笔）", "画笔点总数超过上限")]
    [InlineData("pen missing", "标注 1（画笔）", "画笔点数组缺失")]
    [InlineData("annotations limit", "标注数量超过上限", "当前 1 个")]
    [InlineData("trace limit", "轨迹超过允许的大小", "无法保存")]
    [InlineData("header", "轨迹版本、画布或来源信息无效", "无法保存")]
    [InlineData("enum", "标注 1（矩形）", "无法写入的字段")]
    public async Task SaveReportsChineseTraceReasonAndLocation(string problem, string location, string reason)
    {
        using var fixture = new CaptureWorkspace();
        var view = fixture.View;
        LoadProblemScene(view, problem);
        var limits = PersistenceFixture.Limits;
        ImportedDocument document = fixture.Document;
        switch (problem)
        {
            case "pen limit": limits = limits with { MaxPoints = 1 }; break;
            case "annotations limit": limits = limits with { MaxAnnotations = 0 }; break;
            case "trace limit": limits = limits with { MaxTraceBytes = 1 }; break;
            case "header":
                {
                    var now = DateTimeOffset.UtcNow;
                    var source = document.BaseOrFlat;
                    var invalidHeader = new TraceHeader(
                        TraceSerializer.CurrentVersion,
                        ProductInfo.TechnicalName,
                        now,
                        now,
                        new TraceSource("", source.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32"),
                        new TraceCanvas(source.Width, source.Height));
                    view.EditorCore.LoadSource(DocumentSource.Create(
                        PixelBridge.ToBitmap(source, fixture.Ct),
                        source,
                        document.Dpi,
                        invalidHeader,
                        document.Path));
                    LoadProblemScene(view, problem);
                    fixture.Host.Active = fixture.Host.Active! with { Revision = view.EditorCore.Revision };
                    break;
                }
            default: CorruptAnnotation(view, problem); break;
        }
        var failure = Assert.IsType<SaveOutcome.Failed>(await fixture.SaveAsync(
            fixture.MakeCapture(limits: limits, currentDocument: () => document)));
        Assert.Contains(location, failure.UserMessage);
        Assert.Contains(reason, failure.UserMessage);
        Assert.Contains(Assert.IsType<string>(failure.DiagnosticId), failure.DialogMessage);
    }

    // 保存被拒之前，非法值已经在场景里，这段时间界面照样渲染它。0 字号的编号标注在等待保存结果时
    // 撞上无头平台的渲染节拍，StepControl 构造 0 字号的文字抛 ArgumentOutOfRangeException，偶发把上一条
    // 用例判红。这里显式画一帧：非法值只应让画不出的那部分不画，不能把异常抛进渲染循环。
    [AvaloniaTheory]
    [InlineData("duplicate number")]
    [InlineData("invalid number")]
    [InlineData("color")]
    [InlineData("size")]
    [InlineData("point")]
    [InlineData("shadow")]
    [InlineData("font")]
    [InlineData("font negative")]
    [InlineData("font nan")]
    [InlineData("font infinite")]
    [InlineData("font huge")]
    [InlineData("text font")]
    [InlineData("text font negative")]
    [InlineData("text font nan")]
    [InlineData("text font infinite")]
    [InlineData("text font huge")]
    [InlineData("balloon font")]
    [InlineData("balloon font negative")]
    [InlineData("balloon font nan")]
    [InlineData("balloon font infinite")]
    [InlineData("balloon font huge")]
    [InlineData("step color stroke")]
    [InlineData("step color fill")]
    [InlineData("step color text")]
    [InlineData("text color background")]
    [InlineData("text color stroke")]
    [InlineData("text color text")]
    [InlineData("balloon color stroke")]
    [InlineData("balloon color fill")]
    [InlineData("balloon color text")]
    [InlineData("pen missing")]
    [InlineData("enum")]
    public void CorruptedAnnotationRendersWithoutThrowing(string problem)
    {
        using var fixture = new CaptureWorkspace();
        var view = fixture.View;
        LoadProblemScene(view, problem);
        CorruptAnnotation(view, problem);
        // 保存被拒后窗口里别的东西一变（状态栏、提示条、对话框），标注所在的区域就会重画；这里不等那种
        // 时机，直接让所有标注控件重画。
        foreach (var control in view.GetVisualDescendants().OfType<Control>().Where(c => c.Tag is Annotation))
            control.InvalidateVisual();

        var error = Record.Exception(() => SnapshotAssert.Settle(fixture.Window));

        Assert.True(error is null, $"「{problem}」在渲染时抛出：{error}");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(double.NegativeInfinity, false)]
    [InlineData(float.MaxValue, false)]
    [InlineData(0.001, true)]
    [InlineData(1, true)]
    [InlineData(30000, true)]
    [InlineData(35791.39406666667, true)]
    [InlineData(35791.39406666668, false)]
    public void RenderGuardAcceptsOnlyLayoutableFontSizes(double fontSize, bool expected)
    {
        Assert.Equal(expected, RenderGuard.IsValidFontSize(fontSize));
    }

    [Theory]
    [InlineData("#FF112233", true)]
    [InlineData("#80112233", true)]
    [InlineData("invalid", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RenderGuardParsesColorsWithoutThrowing(string? value, bool expected)
    {
        Assert.Equal(expected, RenderGuard.TryParseColor(value, out _));
    }

    // 按用例摆一个会被保存校验拒绝的场景。RestoreAnnotations 放进场景的是副本，
    // 之后要改非法值得从 view.EditorCore.Annotations 取场景里的那一个。
    private static void LoadProblemScene(EditorView view, string problem)
    {
        Annotation first = problem switch
        {
            "duplicate number" or "invalid number" or "font" or "font negative" or "font nan" or "font infinite"
                or "font huge" or "step color stroke" or "step color fill" or "step color text"
                => new NumberAnnotation { Number = 3 },
            "pen limit" or "pen missing" => new FreehandAnnotation { Points = [new(2, 2), new(4, 4)] },
            "text font" or "text font negative" or "text font nan" or "text font infinite" or "text font huge"
                or "text color background" or "text color stroke" or "text color text"
                => new TextAnnotation { Text = "字", StartPoint = new(10, 20), EndPoint = new(210, 120) },
            "balloon font" or "balloon font negative" or "balloon font nan" or "balloon font infinite"
                or "balloon font huge" or "balloon color stroke" or "balloon color fill" or "balloon color text"
                => new SpeechBalloonAnnotation
                {
                    Text = "字",
                    StartPoint = new(10, 20),
                    EndPoint = new(210, 120),
                    TailPoint = new(230, 140),
                    TailPointInitialized = true
                },
            _ => new RectangleAnnotation()
        };
        view.RestoreAnnotations(problem == "duplicate number" ? [first, new NumberAnnotation { Number = 4 }] : [first]);
        Dispatcher.UIThread.RunJobs();
    }

    // 把场景里的第一个标注改成保存校验会拒绝的样子；非法值从这一刻起留在界面场景里。
    private static void CorruptAnnotation(EditorView view, string problem)
    {
        var annotations = view.EditorCore.Annotations;
        var active = annotations[0];
        switch (problem)
        {
            case "duplicate number": ((NumberAnnotation)annotations[1]).Number = 3; break;
            case "invalid number": ((NumberAnnotation)active).Number = 0; break;
            case "color": active.StrokeColor = "invalid"; break;
            case "size": active.StrokeWidth = -1; break;
            case "point": active.EndPoint = new(float.NaN, 3); break;
            case "shadow": active.ShadowOpacity = double.NaN; break;
            case "font": ((NumberAnnotation)active).FontSize = 0; break;
            case "font negative": ((NumberAnnotation)active).FontSize = -1; break;
            case "font nan": ((NumberAnnotation)active).FontSize = float.NaN; break;
            case "font infinite": ((NumberAnnotation)active).FontSize = float.PositiveInfinity; break;
            case "font huge": ((NumberAnnotation)active).FontSize = float.MaxValue; break;
            case "text font": ((TextAnnotation)active).FontSize = 0; break;
            case "text font negative": ((TextAnnotation)active).FontSize = -1; break;
            case "text font nan": ((TextAnnotation)active).FontSize = float.NaN; break;
            case "text font infinite": ((TextAnnotation)active).FontSize = float.PositiveInfinity; break;
            case "text font huge": ((TextAnnotation)active).FontSize = float.MaxValue; break;
            case "balloon font": ((SpeechBalloonAnnotation)active).FontSize = 0; break;
            case "balloon font negative": ((SpeechBalloonAnnotation)active).FontSize = -1; break;
            case "balloon font nan": ((SpeechBalloonAnnotation)active).FontSize = float.NaN; break;
            case "balloon font infinite": ((SpeechBalloonAnnotation)active).FontSize = float.PositiveInfinity; break;
            case "balloon font huge": ((SpeechBalloonAnnotation)active).FontSize = float.MaxValue; break;
            case "step color stroke": ((NumberAnnotation)active).StrokeColor = "invalid"; break;
            case "step color fill": ((NumberAnnotation)active).FillColor = "invalid"; break;
            case "step color text": ((NumberAnnotation)active).TextColor = "invalid"; break;
            case "text color background": ((TextAnnotation)active).BackgroundColor = "invalid"; break;
            case "text color stroke": ((TextAnnotation)active).StrokeColor = "invalid"; break;
            case "text color text": ((TextAnnotation)active).TextColor = "invalid"; break;
            case "balloon color stroke": ((SpeechBalloonAnnotation)active).StrokeColor = "invalid"; break;
            case "balloon color fill": ((SpeechBalloonAnnotation)active).FillColor = "invalid"; break;
            case "balloon color text": ((SpeechBalloonAnnotation)active).TextColor = "invalid"; break;
            case "pen missing": ((FreehandAnnotation)active).Points = null!; break;
            case "enum": ((RectangleAnnotation)active).BorderStyle = (BorderStyle)int.MaxValue; break;
            default: throw new ArgumentOutOfRangeException(nameof(problem), problem, "没有登记这种破坏方式");
        }
    }

    [AvaloniaTheory]
    [InlineData("edit")]
    [InlineData("session")]
    [InlineData("source")]
    [InlineData("revision")]
    [InlineData("snapshot")]
    public async Task SaveKeepsCaptureGuardsAndReportsUnknownFailuresByOperationId(string phase)
    {
        using var fixture = new CaptureWorkspace();
        var before = fixture.Host.Active!;
        var capture = phase switch
        {
            "edit" => fixture.MakeCapture(commit: _ => Task.FromResult(false)),
            "session" => fixture.MakeCapture(currentDocument: () => null),
            "source" => fixture.MakeCapture(currentDocument: () => fixture.Document with
            {
                BaseOrFlat = new PixelBuffer(1, 1, PixelLayout.Rgba32Straight, new byte[4])
            }),
            "revision" => fixture.MakeCapture(serializer: new ObservedSerializer(() =>
                fixture.Host.Active = before with { Revision = before.Revision + 1 })),
            _ => new TestCapture { Snapshot = PersistenceFixture.Snapshot(before) with { Composite = null! } }
        };
        var failure = Assert.IsType<SaveOutcome.Failed>(await fixture.SaveAsync(capture));
        Assert.Equal(phase == "edit" ? Strings.Save_ActiveEdit : Strings.Save_CaptureFailed, failure.UserMessage);
        Assert.Contains(Assert.IsType<string>(failure.DiagnosticId), failure.DialogMessage);
    }

    [AvaloniaFact]
    public async Task CaptureFailureLogContainsOperationContextAndNestedException()
    {
        using var fixture = new CaptureWorkspace();
        fixture.View.RestoreAnnotations([new RectangleAnnotation(),
            new NumberAnnotation { Number = 3, StartPoint = new(2, 3), EndPoint = new(9, 13) },
            new NumberAnnotation { Number = 4, StartPoint = new(3, 4), EndPoint = new(11, 15) }]);
        Dispatcher.UIThread.RunJobs();
        var suspect = Assert.IsType<NumberAnnotation>(fixture.View.EditorCore.Annotations[2]);
        suspect.Number = 3;
        await using var sink = new FileEditorDiagnosticsSink(fixture.Folder, fixture.Folder, "0.3.0");
        using var diagnosticsScope = DiagnosticsSinkScope.Install(entry =>
        {
            if (entry.Operation?.FailureStage == "capture" && entry.Operation.DocumentPath == fixture.Document.Path)
                sink.Report(entry);
        });
        var result = Assert.IsType<SaveOutcome.Failed>(await fixture.SaveAsync(fixture.MakeCapture()));
        await sink.FlushAsync(fixture.Ct);
        // D93 之后日志按操作当日滚动为 lv6-remark-yyyymmdd.log。
        var logFile = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Folder, "logs"), "lv6-remark-*.log"));
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadLines(logFile)));
        var data = entry.RootElement;
        Assert.Equal(result.DiagnosticId, data.GetProperty("operationId").GetString());
        Assert.Contains("标注 3（编号）", data.GetProperty("exceptionMessage").GetString());
        Assert.Contains("编号 3 至少出现两次", data.GetProperty("innerException").GetProperty("message").GetString());
        var capture = data.GetProperty("capture");
        Assert.Equal("trace", capture.GetProperty("phase").GetString());
        Assert.Equal(3, capture.GetProperty("annotationCount").GetInt32());
        Assert.Equal(3, capture.GetProperty("visualCount").GetInt32());
        Assert.Equal(2, capture.GetProperty("annotationTypes").GetProperty(nameof(NumberAnnotation)).GetInt32());
        var first = capture.GetProperty("firstSuspect");
        Assert.Equal(suspect.Id, first.GetProperty("id").GetGuid());
        Assert.Equal(nameof(NumberAnnotation), first.GetProperty("type").GetString());
        Assert.Equal(suspect.GetBounds().Width, first.GetProperty("width").GetSingle());
        Assert.Equal(suspect.GetBounds().Height, first.GetProperty("height").GetSingle());
    }

    private static readonly string[] SaveStages =
    [
        "捕获", "准备", "轨迹与缩略图", "清单", "编码", "刷盘", "回读", "修订检查", "冲突检查", "提交", "提交后通知"
    ];

    [AvaloniaFact]
    public async Task SaveTimingBreaksCaptureIntoBuildRenderAndConvert()
    {
        using var fixture = new CaptureWorkspace();
        fixture.View.RestoreAnnotations([new RectangleAnnotation { StartPoint = new(2, 2), EndPoint = new(9, 9) }]);
        Dispatcher.UIThread.RunJobs();
        var capture = fixture.MakeCapture();
        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Add);

        Assert.IsType<SaveOutcome.Committed>(await fixture.SaveAsync(capture));

        // 计时是一条 Debug 事件，与写盘成功的 Information 事件同属一次操作，不带任何路径。
        var timing = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        var written = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Information && entry.Operation?.Result == "committed");
        Assert.Equal(nameof(SaveService), timing.Source);
        Assert.Equal("committed", timing.Operation!.Result);
        Assert.Equal(written.Operation!.OperationId, timing.Operation.OperationId);
        Assert.Null(timing.Operation.DocumentPath);
        Assert.Null(timing.Operation.TargetPath);
        Assert.Null(timing.Operation.FailureStage);
        Assert.DoesNotContain(fixture.Folder, timing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Document.Path, timing.Message, StringComparison.Ordinal);

        // 真实捕获器按单调时钟拆出提交编辑、轨迹、构建、渲染与转换，各项均实际耗时。
        var last = Assert.IsType<ICaptureStageTiming>(capture, exactMatch: false).LastCapture;
        Assert.True(last.Trace > TimeSpan.Zero);
        Assert.True(last.Build > TimeSpan.Zero);
        Assert.True(last.Render > TimeSpan.Zero);
        Assert.True(last.Convert > TimeSpan.Zero);

        // 文本里的各段耗时应自洽：合成 = 构建 + 渲染 + 转换，各顶层阶段连续覆盖总计。
        var values = ParseTiming(timing.Message);
        Assert.All(SaveStages, stage => Assert.True(values.ContainsKey(stage), stage));
        Assert.All(CaptureStages,
            stage => Assert.True(values.ContainsKey(stage), stage));
        Assert.All(values.Values, value => Assert.True(value >= 0));
        Assert.InRange(values["合成"] - (values["构建"] + values["渲染"] + values["转换"]), -0.2, 0.2);
        Assert.True(values["提交编辑"] + values["轨迹"] + values["合成"] <= values["捕获"] + 0.2);
        Assert.InRange(values["总计"] - SaveStages.Sum(stage => values[stage]), -0.6, 0.6);
    }

    [AvaloniaTheory]
    [InlineData(false, "create", "准备", "Create")]
    [InlineData(false, "flush", "刷盘", "Encode")]
    [InlineData(true, "reopen", "回读", "Verify")]
    [InlineData(true, "replace", "提交", "Commit")]
    [InlineData(false, "move", "提交", "Commit")]
    public async Task SaveTimingMarksTheFailingStageWithoutChangingTheOutcome(bool existing, string fault,
        string stage, string failureStage)
    {
        using var f = new PersistenceFixture();
        var old = existing ? f.InstallOldTarget() : null;
        var active = f.Host.Active!;
        var simulatedLock = new IOException("预设文件占用", unchecked((int)0x80070020));
        switch (fault)
        {
            case "create": f.Files.BeforeCreate = _ => throw new UnauthorizedAccessException(); break;
            case "flush": f.Files.BeforeFlush = () => throw new IOException("刷盘失败"); break;
            case "reopen": f.Files.BeforeOpenRead = _ => throw new IOException("复读失败"); break;
            case "replace": f.Files.BeforeReplace = () => throw simulatedLock; break;
            case "move": f.Files.BeforeMove = () => throw simulatedLock; break;
        }

        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Add);
        var failure = Assert.IsType<SaveOutcome.Failed>(await f.MakeSave()
            .SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));

        // 计时事件与错误事件同属一次操作，标出中断的阶段；结果、旧文件与临时文件清理与未加计时前一致。
        var error = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Error);
        var timing = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        Assert.Equal(failureStage, error.Operation!.FailureStage);
        Assert.Equal(failure.DiagnosticId, error.Operation.OperationId);
        Assert.Equal("failed", timing.Operation!.Result);
        Assert.Equal(error.Operation.OperationId, timing.Operation.OperationId);
        Assert.Equal(failureStage, timing.Operation.FailureStage);
        Assert.Null(timing.Operation.DocumentPath);
        Assert.Null(timing.Operation.TargetPath);
        Assert.Contains($"失败于「{stage}」", timing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("总计=", timing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(f.Folder, timing.Message, StringComparison.Ordinal);
        f.AssertUnchanged(active, old);
    }

    [AvaloniaTheory]
    [InlineData("capture", "捕获")]
    [InlineData("encode", "编码")]
    public async Task SaveTimingMarksTheStageWhereCancellationHappened(string where, string stage)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        using var cts = new CancellationTokenSource();
        if (where == "capture")
            f.Capture.BeforeCapture = () =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            };
        f.Codec.DuringEncode = _ =>
        {
            if (where == "encode")
                cts.Cancel();
        };

        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Add);

        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave()
            .SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), cts.Token));

        // 取消不是错误：只有一条标出中断阶段的计时事件，没有 Error 事件，也不留临时文件。
        var timing = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        Assert.Equal("cancelled", timing.Operation!.Result);
        Assert.Null(timing.Operation.FailureStage);
        Assert.StartsWith("保存分段耗时（毫秒）：", timing.Message, StringComparison.Ordinal);
        Assert.Contains($"已取消于「{stage}」，至中断=", timing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("总计=", timing.Message, StringComparison.Ordinal);
        Assert.Equal(where == "encode", timing.Message.Contains("准备=", StringComparison.Ordinal));
        Assert.DoesNotContain(events, entry => entry.Level == EditorDiagnosticLevel.Error);
        f.AssertUnchanged(active, null);
    }

    [AvaloniaFact]
    public async Task SaveTimingIsSilentWhenDebugLevelIsDisabled()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(new InformationOnlySink(events.Add));

        Assert.IsType<SaveOutcome.Committed>(await f.MakeSave()
            .SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));

        Assert.DoesNotContain(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        var written = Assert.Single(events, entry => entry.Operation?.Result == "committed");
        Assert.NotEmpty(written.Operation!.OperationId);
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [AvaloniaFact]
    public async Task SaveTimingIsSkippedWhenTheOperationNeverStartsWriting()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        f.Dialogs.Upgrade = SaveDecision.Cancel;
        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Add);

        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave()
            .SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));

        Assert.Equal(0, f.Capture.Count);
        Assert.Empty(events);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FlatTimingReportsFlushFailureWithoutProjectStages(bool direct)
    {
        using var f = new PersistenceFixture();
        string target = Path.Combine(f.Folder, "output.png");
        f.Files.BeforeFlush = () => throw new IOException("刷盘失败");
        var events = new List<EditorDiagnosticEvent>();
        using var scope = DiagnosticsSinkScope.Install(events.Add);
        var ct = TestContext.Current.CancellationToken;
        if (!direct)
            f.Dialogs.Targets.Enqueue(new SaveTarget(target, SaveFormat.Png));

        var result = direct
            ? await f.MakeSave().ExportAsync(f.Capture.Snapshot!, target, ExportFormat.Png, 90, ct)
            : await f.MakeSave().SaveAsync(new SaveRequest(f.Host.Active!.Id, SaveIntent.SaveAs), ct);

        Assert.IsType<SaveOutcome.Failed>(result);
        var timing = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        Assert.Contains("失败于「刷盘」", timing.Message, StringComparison.Ordinal);
        Assert.Contains("编码=", timing.Message, StringComparison.Ordinal);
        Assert.Equal(!direct, timing.Message.Contains("捕获=", StringComparison.Ordinal));
        Assert.DoesNotContain("缩略图", timing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("清单", timing.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(target));
    }

    [AvaloniaFact]
    public async Task FlatExportTimingSkipsStagesThatDoNotApply()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        f.Dialogs.Targets.Enqueue(new SaveTarget(Path.Combine(f.Folder, "output.png"), SaveFormat.Png));
        var events = new List<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Add);

        Assert.IsType<SaveOutcome.ExportedOnly>(await f.MakeSave()
            .SaveAsync(new SaveRequest(active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));

        var timing = Assert.Single(events, entry => entry.Level == EditorDiagnosticLevel.Debug);
        Assert.Equal("exported", timing.Operation!.Result);
        Assert.Null(timing.Operation.DocumentPath);
        Assert.Null(timing.Operation.TargetPath);
        var values = ParseTiming(timing.Message);
        Assert.DoesNotContain("轨迹与缩略图", values.Keys);
        Assert.DoesNotContain("清单", values.Keys);
        Assert.All(SaveStagesWithTotal,
            stage => Assert.True(values.ContainsKey(stage), stage));
        Assert.InRange(values["总计"] - values.Where(pair => pair.Key != "总计").Sum(pair => pair.Value), -0.6, 0.6);
        Assert.DoesNotContain("〔", timing.Message, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task CaptureTimingStaysZeroForFlatReadOnlySessions()
    {
        using var fixture = new CaptureWorkspace();
        fixture.Host.Active = fixture.Host.Active! with { FlatReadOnly = true };
        var capture = fixture.MakeCapture();

        var snapshot = await capture.CaptureAsync(fixture.SessionId, fixture.Ct);

        Assert.Equal(snapshot.BaseImage, snapshot.Composite);
        Assert.Equal(default(CaptureStageTiming), Assert.IsType<ICaptureStageTiming>(capture, exactMatch: false).LastCapture);
    }

    // 解析「保存分段耗时（毫秒）：捕获=1.2〔提交编辑=0.1，…〕，准备=0.4，…；总计=…」中的各段耗时。
    private static Dictionary<string, double> ParseTiming(string message)
    {
        var values = new Dictionary<string, double>();
        for (int i = message.IndexOf('='); i >= 0; i = message.IndexOf('=', i + 1))
        {
            int start = i;
            while (start > 0 && char.GetUnicodeCategory(message[start - 1]) == UnicodeCategory.OtherLetter)
                start--;
            int end = i + 1;
            while (end < message.Length && (char.IsAsciiDigit(message[end]) || message[end] == '.'))
                end++;
            values[message[start..i]] = double.Parse(message.AsSpan(i + 1, end - i - 1), CultureInfo.InvariantCulture);
        }

        return values;
    }

    private sealed class InformationOnlySink(Action<EditorDiagnosticEvent> handler) : IEditorDiagnosticsSink
    {
        public bool IsEnabled(EditorDiagnosticLevel level) => level != EditorDiagnosticLevel.Debug;

        public void Report(EditorDiagnosticEvent diagnosticEvent) => handler(diagnosticEvent);
    }

    private sealed class ObservedSerializer(Action afterSerialize) : ITraceSerializer
    {
        public byte[] Serialize(AnnotationTrace value, FtifLimits limits)
        {
            var bytes = PersistenceFixture.Serializer.Serialize(value, limits);
            afterSerialize();
            return bytes;
        }

        public AnnotationTrace Deserialize(ReadOnlyMemory<byte> utf8, TraceCanvas expected, FtifLimits limits) =>
            PersistenceFixture.Serializer.Deserialize(utf8, expected, limits);
    }

    private static byte[] Flatten(PixelBuffer buffer)
    {
        int stride = buffer.GetRow(0).Length;
        var bytes = new byte[stride * buffer.Height];
        for (int y = 0; y < buffer.Height; y++)
            buffer.GetRow(y).CopyTo(bytes.AsSpan(y * stride, stride));
        return bytes;
    }

    private static PixelBuffer OpaquePixels(int width = 64, int height = 48) =>
        new(width, height, PixelLayout.Rgba32Straight, OpaqueRows(width, height));

    private static byte[] OpaqueRows(int width, int height)
    {
        var rows = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                rows[offset] = (byte)(x * 4);
                rows[offset + 1] = (byte)(y * 5);
                rows[offset + 2] = (byte)((x + y) * 3);
                rows[offset + 3] = 255;
            }
        return rows;
    }

    private static int TransparentPixelCount(PixelBuffer pixels)
    {
        Assert.Equal(PixelLayout.Rgba32Straight, pixels.Layout);
        int count = 0;
        for (int y = 0; y < pixels.Height; y++)
        {
            var row = pixels.GetRow(y);
            for (int x = 3; x < row.Length; x += 4)
            {
                if (row[x] != 255)
                    count++;
            }
        }
        return count;
    }

    private sealed class CaptureWorkspace : IDisposable
    {
        private readonly PersistenceFixture _fixture = new();
        private readonly EditorWindow _window = new(new ImageEditorOptions());
        public CancellationToken Ct => TestContext.Current.CancellationToken;
        public EditorView View => _window.Workspace;
        public Window Window => _window;
        public TestHost Host => _fixture.Host;
        public Guid SessionId => Host.Active!.Id;
        public string Folder => _fixture.Folder;
        public ImportedDocument Document { get; }
        public string EmptyCompositeHash { get; }

        public CaptureWorkspace(PixelBuffer? source = null)
        {
            var pixels = source ?? PersistenceFixture.Pixels;
            Document = new ImportedDocument(new ImageInfo(pixels.Width, pixels.Height, 0, 0), _fixture.Source,
                pixels, [], PersistenceFixture.DefaultDpi, false, false, false, null);
            _window.Show();
            Dispatcher.UIThread.RunJobs();
            _window.LoadImage(PixelBridge.ToBitmap(pixels, Ct));
            Dispatcher.UIThread.RunJobs();
            EmptyCompositeHash = View.CaptureDocumentComposite(pixels, [], Ct).ComputeSha256();
        }

        public IDocumentCapture MakeCapture(FtifLimits? limits = null, Func<ImportedDocument?>? currentDocument = null,
            Func<CancellationToken, Task<bool>>? commit = null, ITraceSerializer? serializer = null) =>
            View.CreateDocumentCapture(Host, currentDocument ?? (() => Document), commit ?? (_ => Task.FromResult(true)),
                serializer ?? PersistenceFixture.Serializer, limits ?? PersistenceFixture.Limits, "0.3.0");

        public Task<SaveOutcome> SaveAsync(IDocumentCapture capture) =>
            new SaveService(new DocumentOperationGate(), Host, _fixture.Dialogs, capture, new FtifCodec(PersistenceFixture.Limits),
                PersistenceFixture.Serializer, PersistenceFixture.Limits, "0.3.0", null, _fixture.Files)
                .SaveAsync(new SaveRequest(SessionId, SaveIntent.Save), Ct);

        public void Dispose()
        {
            _window.CloseAfterApproval();
            _fixture.Dispose();
        }
    }
}
