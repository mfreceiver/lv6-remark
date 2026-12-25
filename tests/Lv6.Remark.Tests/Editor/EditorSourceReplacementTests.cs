using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class EditorSourceReplacementTests
{
    [Fact]
    public void ReplaceSourcePreservesIdentityOrderNumberStateAndScalesOnlyGeometry()
    {
        using var core = new EditorCore();
        using var leaseA = DocumentSource.Create(CreateSolid(100, 100, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(200, 150, SKColors.Blue), null, new Dpi(120, 120), null);

        core.LoadSource(leaseA.Acquire());

        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 20),
            EndPoint = new SKPoint(50, 60),
            StrokeWidth = 6,
            CornerRadius = 9,
            IsLocked = true,
            ShadowEnabled = true,
            ShadowBlurRadius = 7
        };
        var text = new TextAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(20, 30),
            EndPoint = new SKPoint(80, 50),
            Text = "标注",
            FontSize = 22,
            IsVisible = false
        };
        var number = new NumberAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(40, 40),
            EndPoint = new SKPoint(70, 70),
            Number = 3
        };
        var blur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(30, 30),
            Amount = 14
        };

        core.AddAnnotation(rect);
        core.AddAnnotation(text);
        core.AddAnnotation(number);
        core.AddAnnotation(blur);

        var oldCanvas = new TraceCanvas(100, 100);
        var newCanvas = new TraceCanvas(200, 150);
        double expectedScale = Math.Min(200.0 / 100.0, 150.0 / 100.0);
        var scaled = core.GetAnnotationsSnapshotForPersistence()
            .Select(a => AnnotationGeometryScaler.ScaleGeometry(a, oldCanvas, newCanvas))
            .ToArray();

        core.ReplaceSource(leaseB, scaled, core.Revision);

        Assert.Equal(4, core.Annotations.Count);
        Assert.Equal(rect.Id, core.Annotations[0].Id);
        Assert.Equal(text.Id, core.Annotations[1].Id);
        Assert.Equal(number.Id, core.Annotations[2].Id);
        Assert.Equal(blur.Id, core.Annotations[3].Id);

        var newRect = Assert.IsType<RectangleAnnotation>(core.Annotations[0]);
        Assert.Equal(10 * expectedScale, newRect.StartPoint.X, 3);
        Assert.Equal(20 * expectedScale, newRect.StartPoint.Y, 3);
        Assert.Equal(50 * expectedScale, newRect.EndPoint.X, 3);
        Assert.Equal(60 * expectedScale, newRect.EndPoint.Y, 3);
        Assert.Equal(6, newRect.StrokeWidth);
        Assert.Equal(9, newRect.CornerRadius);
        Assert.True(newRect.IsLocked);
        Assert.True(newRect.ShadowEnabled);
        Assert.Equal(7, newRect.ShadowBlurRadius);

        var newText = Assert.IsType<TextAnnotation>(core.Annotations[1]);
        Assert.Equal(22, newText.FontSize);
        Assert.False(newText.IsVisible);

        var newNumber = Assert.IsType<NumberAnnotation>(core.Annotations[2]);
        Assert.Equal(1, newNumber.Number);

        var newBlur = Assert.IsType<BlurAnnotation>(core.Annotations[3]);
        Assert.Equal(14, newBlur.Amount);
        Assert.NotNull(newBlur.EffectBitmap);
    }

    [Fact]
    public void ReplaceSourceFailureLeavesActiveDocumentAndHistoryUnchanged()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(40, 40, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(80, 80, SKColors.Blue), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);
        var rect = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(20, 20) };
        core.AddAnnotation(rect);
        long revisionBefore = core.Revision;
        int undoBefore = core.UndoCount;
        var sourceBefore = core.CurrentSource;

        // Wrong expected revision.
        Assert.Throws<InvalidOperationException>(() => core.ReplaceSource(leaseB, [], revisionBefore + 1));
        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revisionBefore, core.Revision);
        Assert.Equal(undoBefore, core.UndoCount);
        Assert.Single(core.Annotations);

        // Duplicate annotation id.
        var dup1 = new RectangleAnnotation { Id = rect.Id, StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(5, 5) };
        var dup2 = new RectangleAnnotation { Id = rect.Id, StartPoint = new SKPoint(6, 6), EndPoint = new SKPoint(10, 10) };
        Assert.Throws<ArgumentException>(() => core.ReplaceSource(leaseB, [dup1, dup2], revisionBefore));
        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revisionBefore, core.Revision);
        Assert.Equal(undoBefore, core.UndoCount);

        // Duplicate step number.
        var num1 = new NumberAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10), Number = 1 };
        var num2 = new NumberAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(20, 20), EndPoint = new SKPoint(30, 30), Number = 1 };
        Assert.Throws<ArgumentException>(() => core.ReplaceSource(leaseB, [num1, num2], revisionBefore));
        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revisionBefore, core.Revision);
        Assert.Equal(undoBefore, core.UndoCount);
    }

    [Fact]
    public void ReplaceSourcePostCommitNotificationFailureDoesNotRollBackCommit()
    {
        int disposedA = 0;
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(24, 24, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(48, 48, SKColors.Green), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);
        long revisionBefore = core.Revision;
        core.AnnotationsRestored += () => throw new InvalidOperationException("boom");

        Assert.Throws<EditorCore.SourceReplacementNotificationException>(() =>
            core.ReplaceSource(leaseB, [], revisionBefore));

        Assert.Equal(48, core.SourceImage!.Width);
        Assert.Equal(revisionBefore + 1, core.Revision);
        Assert.True(core.CanUndo);
        Assert.Equal(0, disposedA);

        core.Dispose();
        Assert.Equal(1, disposedA);
    }

    private static SKBitmap CreateSolid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        return bitmap;
    }
}
