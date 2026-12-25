using System.Security.Cryptography;
using System.Text.Json;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>验证标注模型、图像来源和会话历史。</summary>
public sealed class EditorCoreTests
{
    [Theory]
    [InlineData(EditorTool.Blur, 0)]
    [InlineData(EditorTool.Blur, 15)]
    [InlineData(EditorTool.Pixelate, 0)]
    [InlineData(EditorTool.Pixelate, 15)]
    [InlineData(EditorTool.Highlight, 0)]
    [InlineData(EditorTool.Highlight, 15)]
    public void OversizedEffectBoundsClearTheExistingBitmap(EditorTool tool, float rotation)
    {
        using BaseEffectAnnotation effect = tool switch
        {
            EditorTool.Blur => new BlurAnnotation(),
            EditorTool.Pixelate => new PixelateAnnotation(),
            _ => new HighlightAnnotation()
        };
        using var source = CreateSource();
        effect.StartPoint = new(3, 4);
        effect.EndPoint = new(15, 16);
        effect.RotationAngle = rotation;
        effect.UpdateEffect(source);
        Assert.NotNull(effect.EffectBitmap);

        effect.EndPoint = new(100_000_000, 100_000_000);
        effect.UpdateEffect(source);
        Assert.Null(effect.EffectBitmap);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void OversizedBlurPaddingClearsTheExistingBitmap(float rotation)
    {
        using var source = CreateSource();
        using var blur = new BlurAnnotation { StartPoint = new(3, 4), EndPoint = new(15, 16), RotationAngle = rotation };
        blur.UpdateEffect(source);
        Assert.NotNull(blur.EffectBitmap);

        blur.Amount = 100_000_000;
        blur.UpdateEffect(source);
        Assert.Null(blur.EffectBitmap);
    }

    [Fact]
    public void I3_UserCopyGetsNewId_HistoryPreservesId()
    {
        using var core = new EditorCore();
        var original = new FreehandAnnotation { Points = [new(10, 10), new(30, 30)] };
        core.AddAnnotation(original);
        core.Select(original);

        var firstCopy = Assert.IsType<FreehandAnnotation>(core.DuplicateForUser(original));
        var secondCopy = Assert.IsType<FreehandAnnotation>(core.DuplicateForUser(original.Clone()));
        Assert.Equal(3, core.Annotations.Select(a => a.Id).Distinct().Count());
        Assert.Equal(original.Points, firstCopy.Points);
        Assert.NotSame(original.Points, firstCopy.Points);
        Assert.Same(secondCopy, core.SelectedAnnotation);
        Assert.Same(secondCopy, core.Annotations[2]);

        core.Undo();
        Assert.Equal(firstCopy.Id, core.SelectedAnnotation?.Id);
        Assert.Equal(new[] { original.Id, firstCopy.Id }, core.Annotations.Select(a => a.Id));
        core.Redo();
        Assert.Equal(secondCopy.Id, core.SelectedAnnotation?.Id);
        Assert.Equal(new[] { original.Id, firstCopy.Id, secondCopy.Id }, core.Annotations.Select(a => a.Id));
    }

    [Fact]
    public void I2_ArrayOrderWinsOverZIndex()
    {
        using var core = new EditorCore();
        var bottom = Rectangle(SKColors.Red);
        var middle = Rectangle(SKColors.Green);
        var top = Rectangle(SKColors.Blue);
        bottom.ZIndex = 99;
        middle.ZIndex = -1;
        top.ZIndex = -10;
        core.RestoreAnnotations([bottom, middle, top]);

        Guid[] Order() => core.Annotations.Select(a => a.Id).ToArray();

        Assert.Equal(new[] { bottom.Id, middle.Id, top.Id }, Order());
        core.Select(core.Annotations[0]);
        core.BringForward();
        Assert.Equal(new[] { middle.Id, bottom.Id, top.Id }, Order());
        core.BringToFront();
        Assert.Equal(new[] { middle.Id, top.Id, bottom.Id }, Order());
        var atBoundary = core.Revision;
        core.BringToFront();
        Assert.Equal(atBoundary, core.Revision);
        core.SendBackward();
        Assert.Equal(new[] { middle.Id, bottom.Id, top.Id }, Order());
        core.SendToBack();
        Assert.Equal(new[] { bottom.Id, middle.Id, top.Id }, Order());
        core.Undo();
        Assert.Equal(new[] { middle.Id, bottom.Id, top.Id }, Order());
        core.Redo();
        Assert.Equal(new[] { bottom.Id, middle.Id, top.Id }, Order());
    }

    [Fact]
    public void DrawingToolHitSwitchesToSelectWithoutOpeningAnEditorOrAddingHistory()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var balloon = new SpeechBalloonAnnotation
        {
            Text = "批注",
            StartPoint = new(10, 10),
            EndPoint = new(60, 55)
        };
        core.RestoreAnnotations([balloon]);
        core.ActiveTool = EditorTool.SpeechBalloon;
        int editRequests = 0;
        core.EditAnnotationRequested += _ => editRequests++;
        var point = new SKPoint(30, 30);
        long revision = core.Revision;

        core.OnPointerPressed(point);
        core.OnPointerReleased(point);

        Assert.Equal(EditorTool.Select, core.ActiveTool);
        Assert.Equal(balloon.Id, core.SelectedAnnotation?.Id);
        Assert.Equal(0, editRequests);
        Assert.Equal(revision, core.Revision);
        Assert.False(core.CanUndo);
    }

    [Fact]
    public void Number_CopyDeleteUndoReloadAndNext()
    {
        using var core = new EditorCore();
        for (int i = 0; i < 3; i++)
            core.AddAnnotation(new NumberAnnotation());

        var second = Assert.IsType<NumberAnnotation>(core.Annotations[1]);
        core.Select(second);
        var copy = Assert.IsType<NumberAnnotation>(core.DuplicateForUser(second));
        Assert.NotEqual(second.Id, copy.Id);
        Assert.Equal(4, copy.Number);
        Assert.Equal(5, core.NumberCounter);

        var numberedState = core.Revision;
        core.RemoveAnnotation(second);
        Assert.Equal(new[] { 1, 2, 3 }, Numbers());
        Assert.Equal(4, core.NumberCounter);

        core.Undo();
        Assert.Equal(numberedState, core.Revision);
        Assert.Equal(new[] { 1, 2, 3, 4 }, Numbers());
        Assert.Equal(second.Id, core.Annotations[1].Id);
        core.Redo();
        Assert.Equal(new[] { 1, 2, 3 }, Numbers());

        core.RestoreAnnotations(core.GetAnnotationsSnapshotForPersistence());
        Assert.False(core.CanUndo);
        Assert.Equal(copy.Id, core.Annotations[^1].Id);

        var nonNumber = new RectangleAnnotation();
        core.AddAnnotation(nonNumber);
        core.RemoveAnnotation(nonNumber);
        Assert.Equal(new[] { 1, 2, 3 }, Numbers());
        core.RestoreAnnotations([new NumberAnnotation { Number = 2 }, new NumberAnnotation { Number = 5 }]);
        core.AddAnnotation(new NumberAnnotation());
        Assert.Equal(new[] { 2, 5, 6 }, Numbers());
        core.UnloadImage();
        Assert.Equal(1, core.NumberCounter);

        int[] Numbers() => core.Annotations.OfType<NumberAnnotation>().Select(a => a.Number).ToArray();
    }

    [Theory]
    [InlineData(2, 5, 2)]
    [InlineData(10, 5, 10)]
    [InlineData(2, 3, 2)]
    [InlineData(2, 2, 3)]
    public void ChangeNumberOnlyAdvancesWhenTheNewNumberConsumesTheNextOne(int next, int changed, int expected)
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        core.RestoreAnnotations([new NumberAnnotation { Number = 1 }, new NumberAnnotation { Number = 5 }]);
        core.SetNextNumber(next);
        var first = Assert.IsType<NumberAnnotation>(core.Annotations[0]);

        Assert.True(core.ChangeNumber(first, changed));
        Assert.Equal(expected, core.NumberCounter);
        Assert.Equal(changed, first.Number);
        Assert.Equal(changed == 5 ? 1 : 5, Assert.IsType<NumberAnnotation>(core.Annotations[1]).Number);
        Assert.True(core.CanUndo);
        core.Undo();
        Assert.Equal(new[] { 1, 5 }, core.Annotations.Cast<NumberAnnotation>().Select(number => number.Number));
        Assert.False(core.CanUndo);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void ChangeNumberRejectsLockedOrHiddenSourceWithoutPhantomHistory(bool locked, bool visible)
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        core.RestoreAnnotations(
        [
            new NumberAnnotation { Number = 1, IsLocked = locked, IsVisible = visible },
            new NumberAnnotation { Number = 5 },
            new NumberAnnotation { Number = 7, IsLocked = true }
        ]);
        core.SetNextNumber(10);
        var source = Assert.IsType<NumberAnnotation>(core.Annotations[0]);
        var free = Assert.IsType<NumberAnnotation>(core.Annotations[1]);
        var signals = CountHistorySignals(core);

        AssertRejected(source);

        // 拒绝的调用若留下幻影历史，这一次 Undo 会先消耗幻影，还原不到 {1, 5, 7}。
        Assert.True(core.ChangeNumber(free, 6));
        AssertRejected(source);
        Assert.True(core.CanUndo);
        core.Undo();
        Assert.Equal(new[] { 1, 5, 7 }, Numbers());
        Assert.False(core.CanUndo);

        int[] Numbers() => core.Annotations.Cast<NumberAnnotation>().Select(number => number.Number).ToArray();

        void AssertRejected(NumberAnnotation annotation)
        {
            bool canUndo = core.CanUndo;
            long revision = core.Revision;
            int before = signals();
            int[] numbers = Numbers();

            // 直接改号、与空闲号对调、与已锁定号对调三种目标全部拒绝。
            Assert.False(core.ChangeNumber(annotation, 9));
            Assert.False(core.ChangeNumber(annotation, 5));
            Assert.False(core.ChangeNumber(annotation, 7));

            Assert.Equal(numbers, Numbers());
            Assert.Equal(10, core.NumberCounter);
            Assert.Equal((locked, visible), (annotation.IsLocked, annotation.IsVisible));
            Assert.Equal(revision, core.Revision);
            Assert.Equal(canUndo, core.CanUndo);
            Assert.Equal(before, signals());
        }
    }

    [Fact]
    public void ChangeNumberRejectsLockedSwapTargetWithoutPhantomHistory()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        core.RestoreAnnotations([new NumberAnnotation { Number = 1 }, new NumberAnnotation { Number = 7, IsLocked = true }]);
        core.SetNextNumber(10);
        var first = Assert.IsType<NumberAnnotation>(core.Annotations[0]);
        var locked = Assert.IsType<NumberAnnotation>(core.Annotations[1]);
        var signals = CountHistorySignals(core);

        AssertRejected();

        Assert.True(core.ChangeNumber(first, 5));
        AssertRejected();
        Assert.True(core.CanUndo);
        core.Undo();
        Assert.Equal(new[] { 1, 7 }, Numbers());
        Assert.False(core.CanUndo);

        int[] Numbers() => core.Annotations.Cast<NumberAnnotation>().Select(number => number.Number).ToArray();

        void AssertRejected()
        {
            bool canUndo = core.CanUndo;
            long revision = core.Revision;
            int before = signals();
            int[] numbers = Numbers();

            Assert.False(core.ChangeNumber(first, locked.Number));

            Assert.Equal(numbers, Numbers());
            Assert.Equal(10, core.NumberCounter);
            Assert.Equal(revision, core.Revision);
            Assert.Equal(canUndo, core.CanUndo);
            Assert.Equal(before, signals());
        }
    }

    [Fact]
    public void NextNumberWrapsConsistentlyOnPlacementAndOccupiedInput()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        core.RestoreAnnotations([new NumberAnnotation { Number = 1 }]);
        Assert.Equal(int.MaxValue - 1, core.SetNextNumber(int.MaxValue - 1));

        var last = new NumberAnnotation();
        core.AddAnnotation(last);
        Assert.Equal(int.MaxValue - 1, last.Number);
        Assert.Equal(2, core.NumberCounter);
        Assert.Equal(2, core.SetNextNumber(int.MaxValue - 1));

        core.RestoreAnnotations(core.GetAnnotationsSnapshotForPersistence());
        Assert.Equal(2, core.NumberCounter);
    }

    [Fact]
    public void I3_EffectModeSwitchIsOneEdit()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var blur = new BlurAnnotation
        {
            StartPoint = new(8, 8),
            EndPoint = new(44, 44),
            RotationAngle = 22,
            IsEllipse = true,
            Amount = 8
        };
        core.AddAnnotation(Rectangle(SKColors.Red));
        core.AddAnnotation(blur);
        core.AddAnnotation(Rectangle(SKColors.Blue));
        core.Select(blur);
        var order = core.Annotations.Select(a => a.Id).ToArray();
        long gaussianRevision = core.Revision;
        int notifications = 0;
        core.RevisionChanged += _ => notifications++;

        Assert.False(core.ReplaceEffectMode(blur.Id, EffectMode.GaussianBlur, 3));
        Assert.False(core.ReplaceEffectMode(blur.Id, EffectMode.Pixelate, float.NaN));
        Assert.True(core.ReplaceEffectMode(blur.Id, EffectMode.Pixelate, 17));
        Assert.Equal(1, notifications);
        var mosaic = Assert.IsType<PixelateAnnotation>(core.Annotations[1]);
        Assert.Same(mosaic, core.SelectedAnnotation);
        Assert.Equal(order, core.Annotations.Select(a => a.Id));
        Assert.Equal(blur.GetBounds(), mosaic.GetBounds());
        Assert.Equal(blur.RotationAngle, mosaic.RotationAngle);
        Assert.Equal(blur.IsEllipse, mosaic.IsEllipse);
        Assert.Equal(17, mosaic.Amount);
        Assert.NotNull(mosaic.EffectBitmap);
        Assert.Null(blur.EffectBitmap);

        var mosaicRevision = core.Revision;
        core.Undo();
        Assert.Equal(gaussianRevision, core.Revision);
        var undone = Assert.IsType<BlurAnnotation>(core.SelectedAnnotation);
        Assert.Equal(blur.Id, undone.Id);
        Assert.Equal(8, undone.Amount);
        Assert.NotNull(undone.EffectBitmap);
        core.Redo();
        Assert.Equal(mosaicRevision, core.Revision);
        Assert.Equal(mosaic.Id, core.SelectedAnnotation?.Id);
    }

    [Fact]
    public void I1_AllToolsLeaveSourceUntouched()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var source = Assert.IsType<SKBitmap>(core.SourceImage);
        byte[] expected = SHA256.HashData(source.Bytes);
        Annotation[] tools =
        [
            new RectangleAnnotation(), new EllipseAnnotation(), new ArrowAnnotation(),
            new TextAnnotation { Text = "文字" }, new BlurAnnotation(), new PixelateAnnotation(), new MagnifyAnnotation(),
            new LineAnnotation(), new HighlightAnnotation(), new FreehandAnnotation { Points = [new(8, 8), new(40, 40)] },
            new SpeechBalloonAnnotation { Text = "气泡" }, new NumberAnnotation()
        ];

        foreach (var annotation in tools)
        {
            annotation.StartPoint = new SKPoint(8, 8);
            annotation.EndPoint = new SKPoint(40, 40);
            core.AddAnnotation(annotation);
            AssertBaseUnchanged();
            core.Select(annotation);
            core.SendToBack();
            AssertBaseUnchanged();
            var before = core.CaptureAnnotationEdit();
            annotation.MoveBy(4, 2);
            core.CommitAnnotationEdit(before);
            AssertBaseUnchanged();
            var copy = core.DuplicateForUser(annotation);
            AssertBaseUnchanged();
            core.RemoveAnnotation(copy);
            AssertBaseUnchanged();
            core.Undo();
            AssertBaseUnchanged();
            core.Redo();
            AssertBaseUnchanged();
        }

        void AssertBaseUnchanged()
        {
            Assert.Same(source, core.SourceImage);
            Assert.Equal(expected, SHA256.HashData(source.Bytes));
        }
    }

    [Fact]
    public void History_SessionOnlyAndBounded()
    {
        using var core = new EditorCore();
        core.RestoreAnnotations([Rectangle(SKColors.Red)]);
        var id = core.Annotations[0].Id;
        for (int i = 0; i < 51; i++)
        {
            var before = core.CaptureAnnotationEdit();
            core.Annotations[0].MoveBy(1, 0);
            core.CommitAnnotationEdit(before);
        }

        int undoCount = 0;
        while (core.CanUndo)
        {
            core.Undo();
            undoCount++;
        }
        Assert.Equal(50, undoCount);
        Assert.Equal(11, core.Annotations[0].StartPoint.X);
        var abandoned = core.Revision;
        core.Redo();
        var branch = core.DuplicateForUser(core.Annotations[0]);
        Assert.True(core.Revision > abandoned + undoCount);
        Assert.False(core.CanRedo);

        core.RestoreAnnotations(core.GetAnnotationsSnapshotForPersistence());
        Assert.Equal(new[] { id, branch.Id }, core.Annotations.Select(a => a.Id));
        Assert.False(core.CanUndo);
        Assert.False(core.CanRedo);
    }

    [Fact]
    public void Text_MissingFrameFieldsUseDefaults()
    {
        var annotation = Assert.IsType<TextAnnotation>(JsonSerializer.Deserialize<Annotation>("""
            {"$type":"Text","Text":"请核对第②处"}
            """));
        Assert.Equal("SimHei", annotation.FontFamily);
        Assert.Equal(48, annotation.FontSize);
        Assert.True(annotation.IsBold);
        Assert.Equal(TextHorizontalAlignment.Center, annotation.HorizontalAlignment);
        Assert.Equal(SKColors.White, SKColor.Parse(annotation.BackgroundColor));
        Assert.Equal("#FFFF0000", annotation.TextColor);
        Assert.Equal("#FFFF0000", annotation.StrokeColor);
        var options = new Lv6.Remark.Hosting.ImageEditorOptions();
        Assert.Equal(annotation.TextColor, options.TextTextColorHex);
        Assert.Equal(annotation.StrokeColor, options.TextBorderColorHex);
        Assert.Equal("#FFEF4444", new SpeechBalloonAnnotation().TextColor);
        Assert.Equal("#FFFFFFFF", new NumberAnnotation().TextColor);
        Assert.Equal(8, annotation.BackgroundPadding);
        Assert.True(annotation.BackgroundBorder);
        Assert.Equal(2, annotation.BackgroundBorderWidth);
        Assert.Equal(0, annotation.StrokeWidth);
        annotation.BackgroundPadding = 14;
        Assert.Equal(14, Assert.IsType<TextAnnotation>(annotation.Clone()).BackgroundPadding);
    }

    /// <summary>统计会推进修订或通知外界的全部事件，用于证明被拒绝的编辑零副作用。</summary>
    private static Func<int> CountHistorySignals(EditorCore core)
    {
        int signals = 0;
        core.RevisionChanged += _ => signals++;
        core.HistoryChanged += () => signals++;
        core.InvalidateRequested += () => signals++;
        core.NumberValuesChanged += (_, _) => signals++;
        return () => signals;
    }

    internal static RectangleAnnotation Rectangle(SKColor fill) => new()
    {
        StartPoint = new SKPoint(10, 10),
        EndPoint = new SKPoint(40, 40),
        FillColor = fill.ToString(),
        StrokeWidth = 0
    };

    internal static SKBitmap CreateSource()
    {
        var bitmap = new SKBitmap(96, 80);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.CornflowerBlue };
        canvas.Clear(SKColors.Orange);
        canvas.DrawRect(2, 3, 35, 29, paint);
        return bitmap;
    }
}
