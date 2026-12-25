using System.Security.Cryptography;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

/// <summary>Verifies <see cref="EditorCore.ImportAnnotations"/> and <see cref="MtifImportPlanner"/> semantics.</summary>
public sealed class EditorCoreMtifImportTests
{
    private static readonly FtifLimits Limits = new();
    private static readonly TraceSerializer Serializer = new();
    private static readonly MtifImportPlanner Planner = new(Serializer);
    private static readonly int[] ExpectedAppendedNumbers = [6, 7, 5];

    private static TraceHeader Header(string fileName = "target.png", int width = 200, int height = 150) =>
        new(TraceSerializer.CurrentVersion, "lv6-remark",
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new TraceSource(fileName, "RGBA32"),
            new TraceCanvas(width, height));

    private static SKBitmap CreateSource(int width = 200, int height = 150)
    {
        var bmp = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.SteelBlue);
        return bmp;
    }

    private static byte[] HashPixels(SKBitmap bitmap) => SHA256.HashData(bitmap.Bytes);

    [Fact]
    public void EmptyCanvasImport_PreservesIdsOrderAndSingleRevision()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        byte[] beforeHash = HashPixels(core.SourceImage!);
        long beforeRev = core.Revision;
        int revEvents = 0;
        core.RevisionChanged += _ => revEvents++;

        var rect = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(80, 60) };
        var text = new TextAnnotation { Id = Guid.NewGuid(), StartPoint = new(20, 20), EndPoint = new(100, 50), Text = "导入" };

        var plan = Planner.BuildPlan(new AnnotationTrace(Header(), [rect, text]), [], Header(),
            MtifGeometryMode.Original, MtifMergeMode.Replace, Limits);
        core.ImportAnnotations(plan.FinalAnnotations, beforeRev);

        Assert.Equal(1, revEvents);
        Assert.Equal(beforeRev + 1, core.Revision);
        Assert.Equal(new[] { rect.Id, text.Id }, core.Annotations.Select(a => a.Id));
        Assert.Null(core.SelectedAnnotation);
        Assert.Equal(beforeHash, HashPixels(core.SourceImage!));
    }

    [Fact]
    public void Append_ReassignsAllIdsPlacesAtEndAndResolvesOnlyConflictingStepNumbers()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var existing1 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 1, StartPoint = new(20, 20) };
        var existing2 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 2, IsLocked = true, StartPoint = new(50, 20) };
        var existing3 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 3, IsVisible = false, StartPoint = new(80, 20) };
        core.RestoreAnnotations([existing1, existing2, existing3]);

        // Existing has 1, 2 (locked), 3 (hidden). Incoming has 1, 2, 5.
        var inc1 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 1, StartPoint = new(20, 60) };
        var inc2 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 2, StartPoint = new(50, 60) };
        var inc5 = new NumberAnnotation { Id = Guid.NewGuid(), Number = 5, StartPoint = new(80, 60) };
        var incoming = new AnnotationTrace(Header(), [inc1, inc2, inc5]);

        var plan = Planner.BuildPlan(incoming, core.GetAnnotationsSnapshotForPersistence(), Header(),
            MtifGeometryMode.Original, MtifMergeMode.Append, Limits);
        Assert.Equal(2, plan.AdjustedNumberCount);

        long revBefore = core.Revision;
        core.ImportAnnotations(plan.FinalAnnotations, revBefore);

        Assert.Equal(6, core.Annotations.Count);
        Assert.Equal(new[] { existing1.Id, existing2.Id, existing3.Id }, core.Annotations.Take(3).Select(a => a.Id));

        // Every appended Id must be newly allocated even when there was no collision.
        var appendedIds = core.Annotations.Skip(3).Select(a => a.Id).ToArray();
        Assert.Equal(3, appendedIds.Distinct().Count());
        Assert.DoesNotContain(inc1.Id, appendedIds);
        Assert.DoesNotContain(inc2.Id, appendedIds);
        Assert.DoesNotContain(inc5.Id, appendedIds);

        // Appended step numbers: 1->6, 2->7, 5 stays 5.
        var appendedNumbers = core.Annotations.Skip(3).Cast<NumberAnnotation>().Select(n => n.Number).ToArray();
        Assert.Equal(ExpectedAppendedNumbers, appendedNumbers);

        // Undo & Redo preserve the exact allocated Ids.
        core.Undo();
        Assert.Equal(3, core.Annotations.Count);
        Assert.Equal(revBefore, core.Revision);
        core.Redo();
        Assert.Equal(6, core.Annotations.Count);
        Assert.Equal(appendedIds, core.Annotations.Skip(3).Select(a => a.Id));
    }

    [Fact]
    public void AppendTwice_AllocatesDistinctIdsEachTime()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var incoming = new AnnotationTrace(Header(), [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(1, 1), EndPoint = new(20, 20) }]);

        var plan1 = Planner.BuildPlan(incoming, [], Header(), MtifGeometryMode.Original, MtifMergeMode.Append, Limits);
        core.ImportAnnotations(plan1.FinalAnnotations, core.Revision);
        Guid first = core.Annotations[0].Id;

        var plan2 = Planner.BuildPlan(incoming, core.GetAnnotationsSnapshotForPersistence(), Header(),
            MtifGeometryMode.Original, MtifMergeMode.Append, Limits);
        core.ImportAnnotations(plan2.FinalAnnotations, core.Revision);
        Guid second = core.Annotations[1].Id;

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Replace_OverwritesCollectionRestoresSelectionOnUndoAndPreservesSourceIds()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var original = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(50, 50) };
        core.AddAnnotation(original);
        core.Select(original);
        long revBefore = core.Revision;

        var replacement = new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(20, 20), EndPoint = new(90, 90) };
        var plan = Planner.BuildPlan(new AnnotationTrace(Header(), [replacement]),
            core.GetAnnotationsSnapshotForPersistence(), Header(), MtifGeometryMode.Original, MtifMergeMode.Replace, Limits);
        core.ImportAnnotations(plan.FinalAnnotations, revBefore);

        Assert.Equal(new[] { replacement.Id }, core.Annotations.Select(a => a.Id));
        Assert.Null(core.SelectedAnnotation);

        core.Undo();
        Assert.Equal(new[] { original.Id }, core.Annotations.Select(a => a.Id));
        Assert.Equal(original.Id, core.SelectedAnnotation?.Id);
        Assert.Equal(revBefore, core.Revision);

        core.Redo();
        Assert.Equal(new[] { replacement.Id }, core.Annotations.Select(a => a.Id));
        Assert.Null(core.SelectedAnnotation);
    }

    [Fact]
    public void NumberConflictNearIntMaxValue_ReusesSmallerFreePositiveNumberWithoutOverflow()
    {
        var existing = new NumberAnnotation { Id = Guid.NewGuid(), Number = int.MaxValue - 1 };
        var incoming = new AnnotationTrace(Header(),
        [
            new NumberAnnotation { Id = Guid.NewGuid(), Number = int.MaxValue - 1 }
        ]);

        var plan = Planner.BuildPlan(incoming, [existing], Header(),
            MtifGeometryMode.Original, MtifMergeMode.Append, Limits);
        var appended = Assert.IsType<NumberAnnotation>(plan.FinalAnnotations[1]);
        Assert.Equal(1, appended.Number);
    }

    [Fact]
    public void EffectPreparationFailure_LeavesExistingAnnotationsRevisionAndUndoRedoUntouched()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var existing = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(40, 40) };
        var second = new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(50, 5), EndPoint = new(90, 40) };
        core.AddAnnotation(existing);
        core.AddAnnotation(second);
        core.Undo(); // now CanRedo == true
        long revBefore = core.Revision;
        bool canUndoBefore = core.CanUndo;
        bool canRedoBefore = core.CanRedo;

        var incomingBlur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(60, 60) };
        var ex = Assert.Throws<InvalidOperationException>(() =>
            core.ImportAnnotations([incomingBlur], revBefore, (_, _) => throw new InvalidOperationException("boom")));
        Assert.Equal("boom", ex.Message);

        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(canUndoBefore, core.CanUndo);
        Assert.Equal(canRedoBefore, core.CanRedo);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));

        // Explicit Failed and DegenerateBlank results for a renderable effect must also reject without committing.
        Assert.Throws<InvalidOperationException>(() =>
            core.ImportAnnotations([incomingBlur], revBefore, (_, _) => BaseEffectAnnotation.EffectPreparationResult.Failed));
        Assert.Throws<InvalidOperationException>(() =>
            core.ImportAnnotations([incomingBlur], revBefore, (_, _) => BaseEffectAnnotation.EffectPreparationResult.DegenerateBlank));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));
    }

    [Fact]
    public void ExtractSubsetFailure_ReturnsFailedWithoutTransparentPlaceholder()
    {
        using var unallocatedSource = CreateUnallocatedBitmap(200, 150);
        using var validSource = CreateSource();
        using var unallocatedCache = CreateUnallocatedBitmap(200, 150);

        // Confirm the test fixture truly triggers SKBitmap.ExtractSubset failure.
        using var probe = new SKBitmap();
        Assert.False(unallocatedSource.ExtractSubset(probe, new SKRectI(10, 10, 60, 60)));

        var blur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(60, 60), Amount = 5 };
        Assert.Equal(BaseEffectAnnotation.EffectPreparationResult.Failed, blur.PrepareEffect(unallocatedSource));
        Assert.Null(blur.EffectBitmap);

        var highlight = new HighlightAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(60, 60) };
        Assert.Equal(BaseEffectAnnotation.EffectPreparationResult.Failed, highlight.PrepareEffect(unallocatedSource));
        Assert.Null(highlight.EffectBitmap);

        var pixelate = new PixelateAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(60, 60) };
        Assert.Equal(BaseEffectAnnotation.EffectPreparationResult.Failed, pixelate.TryUpdateEffectFromAlignedCache(validSource, unallocatedCache));
        Assert.Null(pixelate.EffectBitmap);
    }

    private static SKBitmap CreateUnallocatedBitmap(int width, int height)
    {
        var bmp = new SKBitmap();
        _ = bmp.InstallPixels(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul), IntPtr.Zero);
        return bmp;
    }

    [Fact]
    public void RealEffectPreparationFailure_LeavesExistingAnnotationsRevisionAndUndoRedoUntouched()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var existing = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(40, 40) };
        var second = new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(50, 5), EndPoint = new(90, 40) };
        core.AddAnnotation(existing);
        core.AddAnnotation(second);
        core.Undo(); // now CanRedo == true
        long revBefore = core.Revision;
        bool canUndoBefore = core.CanUndo;
        bool canRedoBefore = core.CanRedo;

        // Oversized blur padding (Amount=5000) is rejected by the peak working-buffer budget check.
        var oversizedBlur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new(10, 10),
            EndPoint = new(60, 60),
            Amount = 5000
        };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([oversizedBlur], revBefore));

        // Non-finite blur amount is rejected as invalid preparation.
        var invalidBlur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new(10, 10),
            EndPoint = new(60, 60),
            Amount = float.NaN
        };
        Assert.Throws<InvalidOperationException>(() => core.ImportAnnotations([invalidBlur], revBefore));

        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(canUndoBefore, core.CanUndo);
        Assert.Equal(canRedoBefore, core.CanRedo);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));
    }

    [Fact]
    public void EffectBatchBudget_AccountsForTemporaryWorkingBuffersForBlurAndPixelate()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource(width: 200, height: 150));
        var existing = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(40, 40) };
        core.AddAnnotation(existing);
        long revBefore = core.Revision;

        // Blur output is only 50x50 = 2,500 px, but Amount=10 adds padding=30 on each side
        // (extended 110x110 = 12,100 px x 4 live buffers [extendedSurface, extendedBitmap, blurSurface, blurredBitmap]
        // = 48,400 px => peak 50,900 px). Budget between old 2-buffer estimate (26,700) and true 4-buffer peak must reject.
        var blur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(50, 50), EndPoint = new(100, 100), Amount = 10 };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([blur], revBefore, maxBatchEffectPixels: 40_000));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));

        // Default 100M budget must also reject a non-rotated 5000x5000 Amount=10 blur
        // (old estimate 76,207,200 vs true peak 25,000,000 + 4 * 25,603,600 = 127,414,400).
        using var largeCore = new EditorCore();
        largeCore.LoadImage(CreateSource(width: 5000, height: 5000));
        long largeRev = largeCore.Revision;
        var largeBlur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(5000, 5000), Amount = 10 };
        Assert.Throws<MtifLimitException>(() => largeCore.ImportAnnotations([largeBlur], largeRev));
        Assert.Equal(largeRev, largeCore.Revision);
        Assert.Empty(largeCore.Annotations);

        // Rotated blur accounts for 3 live extended buffers (extendedSurface, blurSurface, and one SKBitmap.FromImage copy).
        var rotatedBlur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new(50, 50),
            EndPoint = new(100, 100),
            Amount = 10,
            RotationAngle = 15
        };
        // Source 200x150, padding=30 => extended 260x210 = 54,600 px; 2x = 109,200, 3x = 163,800.
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([rotatedBlur], revBefore, maxBatchEffectPixels: 120_000));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));

        // ExtractSubset shares blurredBitmap's extended backing storage: source 1000x1000, Amount=10
        // => ext = 1060x1060 = 1,123,600 px; rotated output 9900x10000 = 99,000,000 px.
        // Old formula (source + output = 100,000,000) passed; true peak (ext + output = 100,123,600) rejects.
        using var rotCore = new EditorCore();
        rotCore.LoadImage(CreateSource(width: 1000, height: 1000));
        long rotRev = rotCore.Revision;
        var rotatedLarge = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new(0, 0),
            EndPoint = new(9900, 10000),
            Amount = 10,
            RotationAngle = 15
        };
        Assert.Throws<MtifLimitException>(() => rotCore.ImportAnnotations([rotatedLarge], rotRev));
        Assert.Equal(rotRev, rotCore.Revision);
        Assert.Empty(rotCore.Annotations);

        // Pixelate output is only 20x20 = 400 px, but CreatePixelatedSourceCache allocates a full 200x150 = 30,000 px buffer.
        var pixelate = new PixelateAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(30, 30), Amount = 10 };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([pixelate], revBefore, maxBatchEffectPixels: 25_000));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));

        // When the budget covers retained output + working buffers, both commit cleanly.
        core.ImportAnnotations([pixelate], revBefore, maxBatchEffectPixels: 35_000);
        Assert.Equal(revBefore + 1, core.Revision);
        Assert.Equal(new[] { pixelate.Id }, core.Annotations.Select(a => a.Id));
    }

    [Fact]
    public void EffectBatchBudget_DefaultAndTightLimitsRejectWholeBatchWithZeroSideEffects()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var existing = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(40, 40) };
        core.AddAnnotation(existing);
        long revBefore = core.Revision;

        // Default whole-batch budget (100M pixels): each 8000x8000 blur fits individually (64M),
        // but combined (128M) exceeds the batch budget and is rejected before any bitmap allocation.
        var large1 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(8000, 8000) };
        var large2 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(8000, 8000) };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([large1, large2], revBefore));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));

        // Single oversized effect (> 100M pixels).
        var oversized = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(12000, 10000) };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations([oversized], revBefore));
        Assert.Equal(revBefore, core.Revision);

        // Tight batch budget rejects 3 x 100x100 = 30,000 pixels > 25,000 limit.
        var small1 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(100, 100) };
        var small2 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(110, 110) };
        var small3 = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(20, 20), EndPoint = new(120, 120) };
        Assert.Throws<MtifLimitException>(() => core.ImportAnnotations(
            [small1, small2, small3], revBefore, maxBatchEffectPixels: 25_000));
        Assert.Equal(revBefore, core.Revision);
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));
    }

    [Fact]
    public void SubpixelEffectRegion_IsAllowedWithoutEffectBitmap()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        long revBefore = core.Revision;

        var subpixel = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(10.5f, 40) };
        core.ImportAnnotations([subpixel], revBefore);

        var imported = Assert.IsType<BlurAnnotation>(Assert.Single(core.Annotations));
        Assert.Equal(subpixel.Id, imported.Id);
        Assert.Null(imported.EffectBitmap);
        Assert.Equal(revBefore + 1, core.Revision);
    }

    [Fact]
    public void PostCommitNotificationFailure_KeepsCommitAndDisposesOldEffectResources()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var oldBlur = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(60, 60) };
        core.AddAnnotation(oldBlur);
        Assert.NotNull(oldBlur.EffectBitmap);
        long revBefore = core.Revision;

        Action failingHandler = () => throw new InvalidOperationException("subscriber failed");
        core.AnnotationsRestored += failingHandler;
        try
        {
            var replacement = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(50, 50) };
            Assert.Throws<EditorCore.MtifPostCommitNotificationException>(() =>
                core.ImportAnnotations([replacement], revBefore));

            Assert.Equal(revBefore + 1, core.Revision);
            Assert.Equal(new[] { replacement.Id }, core.Annotations.Select(a => a.Id));
            Assert.Null(oldBlur.EffectBitmap);
        }
        finally
        {
            core.AnnotationsRestored -= failingHandler;
        }
    }

    [Fact]
    public void StaleRevision_RejectedWithZeroSideEffects()
    {
        using var core = new EditorCore();
        core.LoadImage(CreateSource());
        var existing = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(40, 40) };
        core.AddAnnotation(existing);

        var replacement = new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(80, 80) };
        Assert.Throws<InvalidOperationException>(() => core.ImportAnnotations([replacement], core.Revision - 1));
        Assert.Equal(new[] { existing.Id }, core.Annotations.Select(a => a.Id));
    }
}
