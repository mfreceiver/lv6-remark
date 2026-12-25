using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class EditorSourceEffectTests
{
    [Fact]
    public void ReplaceAndUndoRecomputeEffectsFromActiveBaseImage()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(48, 48, new SKColor(220, 20, 20)), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(48, 48, new SKColor(20, 40, 230)), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);

        var blur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(4, 4), EndPoint = new SKPoint(20, 20), Amount = 6 };
        var pixelate = new PixelateAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(22, 4), EndPoint = new SKPoint(40, 20), Amount = 4 };
        var highlight = new HighlightAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(4, 24), EndPoint = new SKPoint(20, 40) };
        var magnify = new MagnifyAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(24, 24),
            EndPoint = new SKPoint(44, 44),
            SourcePoint = new SKPoint(10, 10)
        };

        core.AddAnnotation(blur);
        core.AddAnnotation(pixelate);
        core.AddAnnotation(highlight);
        core.AddAnnotation(magnify);

        var originalBlurColor = Assert.IsType<BlurAnnotation>(core.Annotations[0]).EffectBitmap!.GetPixel(8, 8);
        var originalPixelateColor = Assert.IsType<PixelateAnnotation>(core.Annotations[1]).EffectBitmap!.GetPixel(8, 8);
        Assert.True(originalBlurColor.Red > originalBlurColor.Blue);
        Assert.True(originalPixelateColor.Red > originalPixelateColor.Blue);

        // Replace A -> B: all effects must rebuild from blue image B.
        var migrated = core.GetAnnotationsSnapshotForPersistence();
        core.ReplaceSource(leaseB, migrated, core.Revision);

        var newBlurColor = Assert.IsType<BlurAnnotation>(core.Annotations[0]).EffectBitmap!.GetPixel(8, 8);
        var newPixelateColor = Assert.IsType<PixelateAnnotation>(core.Annotations[1]).EffectBitmap!.GetPixel(8, 8);
        var newMagnify = Assert.IsType<MagnifyAnnotation>(core.Annotations[3]);
        Assert.True(newBlurColor.Blue > newBlurColor.Red);
        Assert.True(newPixelateColor.Blue > newPixelateColor.Red);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[2]).EffectBitmap);
        Assert.NotNull(newMagnify.EffectBitmap);
        Assert.True(newMagnify.EffectBitmap!.GetPixel(10, 10).Blue > newMagnify.EffectBitmap.GetPixel(10, 10).Red);

        // Undo B -> A: all effects must rebuild from red image A.
        core.Undo();
        var undoneBlurColor = Assert.IsType<BlurAnnotation>(core.Annotations[0]).EffectBitmap!.GetPixel(8, 8);
        var undonePixelateColor = Assert.IsType<PixelateAnnotation>(core.Annotations[1]).EffectBitmap!.GetPixel(8, 8);
        Assert.True(undoneBlurColor.Red > undoneBlurColor.Blue);
        Assert.True(undonePixelateColor.Red > undonePixelateColor.Blue);

        // Redo A -> B: all effects must rebuild from blue image B again.
        core.Redo();
        var redoneBlurColor = Assert.IsType<BlurAnnotation>(core.Annotations[0]).EffectBitmap!.GetPixel(8, 8);
        Assert.True(redoneBlurColor.Blue > redoneBlurColor.Red);
    }

    [Fact]
    public void ReplaceSourceRejectsWhenBatchEffectBudgetExceededWithZeroSideEffects()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(40, 40, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(40, 40, SKColors.Blue), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);
        var blur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(20, 20), Amount = 4 };
        core.AddAnnotation(blur);
        long revBefore = core.Revision;
        var sourceBefore = core.CurrentSource;
        var undoBefore = core.UndoCount;

        Assert.Throws<MtifLimitException>(() =>
            core.ReplaceSource(
                leaseB,
                core.GetAnnotationsSnapshotForPersistence(),
                revBefore,
                maxBatchEffectPixels: 10,
                maxBatchEffectBytes: 40));

        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(undoBefore, core.UndoCount);
        Assert.Single(core.Annotations);
    }

    [Fact]
    public void ReplaceSourceRejectsWhenSecondEffectPreparationFails()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(40, 40, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(40, 40, SKColors.Blue), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);
        var blur1 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(12, 12), Amount = 4 };
        var blur2 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(14, 14), EndPoint = new SKPoint(26, 26), Amount = 4 };
        core.AddAnnotation(blur1);
        core.AddAnnotation(blur2);

        long revBefore = core.Revision;
        var sourceBefore = core.CurrentSource;
        int calls = 0;

        Assert.Throws<InvalidOperationException>(() =>
            core.ReplaceSource(
                leaseB,
                core.GetAnnotationsSnapshotForPersistence(),
                revBefore,
                effectPreparer: (effect, src) =>
                {
                    calls++;
                    return calls == 2
                        ? BaseEffectAnnotation.EffectPreparationResult.Failed
                        : effect.PrepareEffect(src);
                }));

        Assert.Equal(2, calls);
        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(2, core.Annotations.Count);
        Assert.Equal(new SKColor(255, 0, 0), core.SourceImage!.GetPixel(0, 0));
    }

    [Fact]
    public void UndoFailurePreservesHistoryStacksAndActiveState()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(40, 40, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(40, 40, SKColors.Blue), null, new Dpi(96, 96), null);

        core.LoadSource(leaseA);
        var blur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(20, 20), Amount = 4 };
        core.AddAnnotation(blur);
        core.ReplaceSource(leaseB, core.GetAnnotationsSnapshotForPersistence(), core.Revision);

        long revBefore = core.Revision;
        int undoBefore = core.UndoCount;
        int redoBefore = core.RedoCount;
        var sourceBefore = core.CurrentSource;

        core.EffectPreparerForTest = (_, _) => BaseEffectAnnotation.EffectPreparationResult.Failed;

        Assert.Throws<InvalidOperationException>(core.Undo);

        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(undoBefore, core.UndoCount);
        Assert.Equal(redoBefore, core.RedoCount);

        // Once preparation works again, undo succeeds normally because Peek did not pop.
        core.EffectPreparerForTest = null;
        core.Undo();
        Assert.Equal(new SKColor(255, 0, 0), core.SourceImage!.GetPixel(0, 0));
        Assert.Equal(undoBefore - 1, core.UndoCount);
        Assert.Equal(redoBefore + 1, core.RedoCount);
    }

    private static SKBitmap CreateSolid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        return bitmap;
    }
}
