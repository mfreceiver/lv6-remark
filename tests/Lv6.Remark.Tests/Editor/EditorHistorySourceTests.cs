using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.History;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class EditorHistorySourceTests
{
    [Fact]
    public void UndoAndRedoRestoreSourceBitmapDpiHeaderCanvasAndRevision()
    {
        int disposedA = 0;
        int disposedB = 0;
        using var core = new EditorCore();

        var headerA = CreateHeader("a.png", 32, 24);
        var headerB = CreateHeader("b.png", 64, 48);
        using var leaseA = DocumentSource.Create(CreateSolid(32, 24, SKColors.Red), null, new Dpi(96, 96), headerA, "/tmp/a.png", () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(64, 48, SKColors.Blue), null, new Dpi(144, 144), headerB, "/tmp/b.png", () => disposedB++);

        core.LoadSource(leaseA.Acquire());
        long revA = core.Revision;
        var rect = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(10, 10) };
        core.AddAnnotation(rect);
        long revWithRect = core.Revision;

        var migrated = new[] { AnnotationGeometryScaler.ScaleGeometry(rect, new TraceCanvas(32, 24), new TraceCanvas(64, 48)) };
        core.ReplaceSource(leaseB, migrated, revWithRect, "替换底图");
        long revB = core.Revision;

        Assert.Equal(64, core.SourceImage!.Width);
        Assert.Equal(new SKColor(0, 0, 255), core.SourceImage.GetPixel(1, 1));
        Assert.Equal(new Dpi(144, 144), core.CurrentSource!.Dpi);
        Assert.Equal("b.png", core.CurrentSource.Header!.Source.FileName);
        Assert.Equal("替换底图", core.PeekUndoLabel);

        // Dispose caller leases; editor and history now own everything.
        leaseA.Dispose();
        leaseB.Dispose();
        Assert.Equal(0, disposedA);
        Assert.Equal(0, disposedB);

        core.Undo();
        Assert.Equal(revWithRect, core.Revision);
        Assert.Equal(32, core.SourceImage.Width);
        Assert.Equal(new SKColor(255, 0, 0), core.SourceImage.GetPixel(1, 1));
        Assert.Equal(new Dpi(96, 96), core.CurrentSource.Dpi);
        Assert.Equal("a.png", core.CurrentSource.Header!.Source.FileName);
        Assert.Equal("替换底图", core.PeekRedoLabel);
        Assert.Equal(0, disposedA);
        Assert.Equal(0, disposedB);

        core.Redo();
        Assert.Equal(revB, core.Revision);
        Assert.Equal(64, core.SourceImage.Width);
        Assert.Equal(new SKColor(0, 0, 255), core.SourceImage.GetPixel(1, 1));
        Assert.Equal(new Dpi(144, 144), core.CurrentSource.Dpi);
        Assert.Equal("b.png", core.CurrentSource.Header!.Source.FileName);
        Assert.NotEqual(revA, revB);

        core.Dispose();
        Assert.Equal(1, disposedA);
        Assert.Equal(1, disposedB);
    }

    [Fact]
    public void BranchEditAfterUndoClearsRedoAndReleasesRedoSourceOnce()
    {
        int disposedA = 0;
        int disposedB = 0;
        using var core = new EditorCore();

        var leaseA = DocumentSource.Create(CreateSolid(16, 16, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(16, 16, SKColors.Blue), null, new Dpi(96, 96), null, onDisposed: () => disposedB++);

        core.LoadSource(leaseA);
        core.ReplaceSource(leaseB, [], core.Revision);
        leaseB.Dispose();

        core.Undo();
        Assert.True(core.CanRedo);
        Assert.Equal(0, disposedB);

        core.AddAnnotation(new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(5, 5) });
        Assert.False(core.CanRedo);
        Assert.Equal(1, disposedB);
        Assert.Equal(0, disposedA);

        core.Dispose();
        Assert.Equal(1, disposedA);
        Assert.Equal(1, disposedB);
    }

    [Fact]
    public void RepeatedEditsOnSameSourceCountDistinctBytesOnce()
    {
        int disposedA = 0;
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(32, 32, SKColors.Green), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        long singleBytes = leaseA.Source.EstimatedBytes;

        core.LoadSource(leaseA);
        for (int i = 0; i < 20; i++)
        {
            core.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(i, i),
                EndPoint = new SKPoint(i + 5, i + 5)
            });
        }

        Assert.Equal(20, core.UndoCount);
        Assert.Equal(singleBytes, core.RetainedSourceBytes);
        Assert.Equal(21, core.CurrentSource!.RefCount);

        core.Dispose();
        Assert.Equal(1, disposedA);
    }

    [Fact]
    public void SourceMemoryBudgetTrimsOldestUnreferencedSourcesAfterCommit()
    {
        int disposedA = 0;
        int disposedB = 0;
        int disposedC = 0;
        using var core = new EditorCore();

        var leaseA = DocumentSource.Create(CreateSolid(16, 16, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(16, 16, SKColors.Green), null, new Dpi(96, 96), null, onDisposed: () => disposedB++);
        using var leaseC = DocumentSource.Create(CreateSolid(16, 16, SKColors.Blue), null, new Dpi(96, 96), null, onDisposed: () => disposedC++);
        long oneSourceBytes = leaseA.Source.EstimatedBytes;

        // Budget accommodates exactly two distinct sources (active + previous replacement).
        core.MaxRetainedSourceBytes = oneSourceBytes * 2;
        core.LoadSource(leaseA);

        core.AddAnnotation(new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(4, 4) });
        core.ReplaceSource(leaseB, core.GetAnnotationsSnapshotForPersistence(), core.Revision);
        leaseB.Dispose();

        // Active=B, Undo=[B_old_A, A]. Distinct={A, B} <= 2*oneSourceBytes.
        Assert.Equal(0, disposedA);
        Assert.Equal(0, disposedB);
        Assert.Equal(oneSourceBytes * 2, core.RetainedSourceBytes);

        // Replace B -> C: post-commit trim must drop oldest A entries so distinct={B, C} and A is disposed.
        core.ReplaceSource(leaseC, core.GetAnnotationsSnapshotForPersistence(), core.Revision);
        leaseC.Dispose();

        Assert.Equal(1, disposedA);
        Assert.Equal(0, disposedB);
        Assert.Equal(0, disposedC);
        Assert.Equal(oneSourceBytes * 2, core.RetainedSourceBytes);
        Assert.True(core.CanUndo);

        // Most recent replacement (B -> C) MUST remain undoable.
        core.Undo();
        Assert.Equal(new SKColor(0, 128, 0), core.SourceImage!.GetPixel(0, 0));

        core.Dispose();
        Assert.Equal(1, disposedA);
        Assert.Equal(1, disposedB);
        Assert.Equal(1, disposedC);
    }

    [Fact]
    public void ReplacementRejectedBeforeCommitWhenOldAndNewExceedBudget()
    {
        int disposedA = 0;
        int disposedB = 0;
        using var core = new EditorCore();

        var leaseA = DocumentSource.Create(CreateSolid(16, 16, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(32, 32, SKColors.Blue), null, new Dpi(96, 96), null, onDisposed: () => disposedB++);

        core.MaxRetainedSourceBytes = leaseA.Source.EstimatedBytes + leaseB.Source.EstimatedBytes - 1;
        core.LoadSource(leaseA);
        long revisionBefore = core.Revision;
        var sourceBefore = core.CurrentSource;

        Assert.Throws<MtifLimitException>(() => core.ReplaceSource(leaseB, [], revisionBefore));

        Assert.Same(sourceBefore, core.CurrentSource);
        Assert.Equal(revisionBefore, core.Revision);
        Assert.False(core.CanUndo);
        Assert.Equal(0, disposedA);

        leaseB.Dispose();
        Assert.Equal(1, disposedB);
        core.Dispose();
        Assert.Equal(1, disposedA);
    }

    [Fact]
    public void HistoryTrimAtFiftyEntriesDisposesOldestSourceLease()
    {
        int disposedA = 0;
        int disposedB = 0;
        using var core = new EditorCore();

        var leaseA = DocumentSource.Create(CreateSolid(8, 8, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        using var leaseB = DocumentSource.Create(CreateSolid(8, 8, SKColors.Blue), null, new Dpi(96, 96), null, onDisposed: () => disposedB++);

        core.LoadSource(leaseA);
        core.ReplaceSource(leaseB, [], core.Revision);
        leaseB.Dispose();

        for (int i = 0; i < EditorHistory.MaxMementos; i++)
        {
            core.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(i, i),
                EndPoint = new SKPoint(i + 2, i + 2)
            });
        }

        Assert.Equal(EditorHistory.MaxMementos, core.UndoCount);
        Assert.Equal(1, disposedA);
        Assert.Equal(0, disposedB);

        core.UnloadImage();
        Assert.Equal(1, disposedB);
    }

    [Fact]
    public void MementoDisposeFreesNonTransferredAnnotationsAndSkipsTransferredOnes()
    {
        var owned = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(8, 8) };
        using var bitmap = CreateSolid(16, 16, SKColors.Red);
        owned.UpdateEffect(bitmap);
        Assert.NotNull(owned.EffectBitmap);

        var lease1 = DocumentSource.Create(CreateSolid(8, 8, SKColors.Red), null, new Dpi(96, 96), null);
        using (var memento = new EditorMemento([owned], owned.Id, 1, lease1))
        {
            Assert.NotNull(memento.Source);
        }

        Assert.Null(owned.EffectBitmap);
        Assert.True(lease1.IsDisposed);

        var transferred = new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(5, 5) };
        var lease2 = DocumentSource.Create(CreateSolid(8, 8, SKColors.Blue), null, new Dpi(96, 96), null);
        List<Annotation> extracted;
        using (var memento = new EditorMemento([transferred], transferred.Id, 2, lease2))
        {
            extracted = memento.TakeAnnotations();
        }

        Assert.Single(extracted);
        Assert.Same(transferred, extracted[0]);
        Assert.True(lease2.IsDisposed);
    }

    [Fact]
    public void HistoryOwnedMementoIgnoresExternalDisposeAndFreesFromHistory()
    {
        int disposedA = 0;
        var owned = new BlurAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(8, 8) };
        using var bitmap = CreateSolid(16, 16, SKColors.Red);
        owned.UpdateEffect(bitmap);
        Assert.NotNull(owned.EffectBitmap);

        var lease = DocumentSource.Create(CreateSolid(8, 8, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        var memento = new EditorMemento([owned], owned.Id, 1, lease);
        memento.MarkOwnedByHistory();

        memento.Dispose();
        Assert.NotNull(owned.EffectBitmap);
        Assert.False(lease.IsDisposed);
        Assert.Equal(0, disposedA);

        memento.DisposeFromHistory();
        Assert.Null(owned.EffectBitmap);
        Assert.True(lease.IsDisposed);
        Assert.Equal(1, disposedA);
    }

    [Fact]
    public void RevisionChangedFailureOnEditPreservesStackedUndoMemento()
    {
        int disposedA = 0;
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(32, 24, SKColors.Red), null, new Dpi(96, 96), null, onDisposed: () => disposedA++);
        core.LoadSource(leaseA);

        var step = new NumberAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(20, 20),
            Number = 1
        };
        core.AddAnnotation(step);
        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(5, 5),
            EndPoint = new SKPoint(15, 15),
            StrokeColor = "#00FF00"
        };
        core.AddAnnotation(rect);

        int historyNotifications = 0;
        int invalidateNotifications = 0;
        int numberNotifications = 0;
        void FailingSubscriber(long _) => throw new InvalidOperationException("subscriber boom");
        core.HistoryChanged += () => historyNotifications++;
        core.InvalidateRequested += () => invalidateNotifications++;
        core.NumberValuesChanged += (_, _) => numberNotifications++;
        core.RevisionChanged += FailingSubscriber;

        try
        {
            Assert.Throws<InvalidOperationException>(() => core.ChangeNumber(step, 5));
            Assert.Equal(5, step.Number);
            Assert.Equal(1, historyNotifications);
            Assert.Equal(1, invalidateNotifications);
            Assert.Equal(1, numberNotifications);

            // Simulate a caller whose finally disposes `before` because CommitAnnotationEdit threw.
            var before = core.CaptureAnnotationEdit("模拟编辑");
            bool committed = false;
            Assert.Throws<InvalidOperationException>(() =>
            {
                try
                {
                    rect.StrokeColor = "#0000FF";
                    core.CommitAnnotationEdit(before);
                    committed = true;
                }
                finally
                {
                    if (!committed)
                        before.Dispose();
                }
            });
        }
        finally
        {
            core.RevisionChanged -= FailingSubscriber;
        }

        Assert.Equal(0, disposedA);

        // Undo the simulated property edit.
        core.Undo();
        Assert.Equal("#00FF00", Assert.IsType<RectangleAnnotation>(core.Annotations[1]).StrokeColor);
        Assert.Equal(32, core.SourceImage!.Width);
        Assert.Equal(new SKColor(255, 0, 0), core.SourceImage.GetPixel(1, 1));
        Assert.Equal(0, disposedA);

        // Undo the number change.
        core.Undo();
        Assert.Equal(1, Assert.IsType<NumberAnnotation>(core.Annotations[0]).Number);
        Assert.Equal(32, core.SourceImage.Width);
        Assert.Equal(0, disposedA);

        core.Dispose();
        Assert.Equal(1, disposedA);
    }

    [Fact]
    public void TwoFullImageUnrotatedHighlightsRestoreThroughUndoRedoAndReplaceRoundTrip()
    {
        using var core = new EditorCore();
        var leaseA = DocumentSource.Create(CreateSolid(6000, 6000, SKColors.Red), null, new Dpi(96, 96), null);
        using var leaseB = DocumentSource.Create(CreateSolid(2000, 2000, SKColors.Blue), null, new Dpi(120, 120), null);

        core.LoadSource(leaseA);

        var h1 = new HighlightAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(6000, 6000),
            FillColor = "#FFFF00"
        };
        var h2 = new HighlightAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(6000, 6000),
            FillColor = "#00FFFF"
        };
        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(100, 100),
            EndPoint = new SKPoint(500, 400)
        };

        core.AddAnnotation(h1);
        core.AddAnnotation(h2);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[0]).EffectBitmap);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[1]).EffectBitmap);

        // Importing the same two full-image highlights on 6000x6000 must still enforce the whole-batch budget.
        var batchSnapshot = core.GetAnnotationsSnapshotForPersistence();
        try
        {
            Assert.Throws<MtifLimitException>(() => core.ImportAnnotations(batchSnapshot, core.Revision));
        }
        finally
        {
            foreach (var item in batchSnapshot)
                (item as IDisposable)?.Dispose();
        }

        // Ordinary edit pushes [h1, h2] onto the undo stack.
        core.AddAnnotation(rect);
        int undoAfterRect = core.UndoCount;

        // Undo & redo on 6000x6000 must succeed without deadlocking the top of the stack.
        core.Undo();
        Assert.Equal(undoAfterRect - 1, core.UndoCount);
        Assert.Equal(2, core.Annotations.Count);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[0]).EffectBitmap);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[1]).EffectBitmap);

        core.Redo();
        Assert.Equal(undoAfterRect, core.UndoCount);
        Assert.Equal(3, core.Annotations.Count);

        // Replace source round-trip: A (6000x6000) -> B (2000x2000) -> Undo back to A -> Redo back to B.
        var oldCanvas = new TraceCanvas(6000, 6000);
        var newCanvas = new TraceCanvas(2000, 2000);
        var scaled = core.GetAnnotationsSnapshotForPersistence()
            .Select(a => AnnotationGeometryScaler.ScaleGeometry(a, oldCanvas, newCanvas))
            .ToArray();
        try
        {
            core.ReplaceSource(leaseB, scaled, core.Revision);
        }
        finally
        {
            foreach (var item in scaled)
                (item as IDisposable)?.Dispose();
        }

        Assert.Equal(2000, core.SourceImage!.Width);
        Assert.Equal(3, core.Annotations.Count);

        core.Undo();
        Assert.Equal(6000, core.SourceImage.Width);
        Assert.Equal(3, core.Annotations.Count);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[0]).EffectBitmap);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[1]).EffectBitmap);

        core.Redo();
        Assert.Equal(2000, core.SourceImage.Width);
        Assert.Equal(3, core.Annotations.Count);

        // Unwind entire undo stack cleanly without deadlock.
        core.Undo();
        core.Undo();
        core.Undo();
        core.Undo();
        Assert.Empty(core.Annotations);
        Assert.False(core.CanUndo);
    }

    [Fact]
    public void SingleFullImageHighlight8000x7000RestoresThroughUndoAndRedo()
    {
        using var core = new EditorCore { MaxRetainedSourceBytes = 2L * 1024 * 1024 * 1024 };
        var leaseA = DocumentSource.Create(CreateSolid(8000, 7000, SKColors.White), null, new Dpi(96, 96), null);
        core.LoadSource(leaseA);

        var highlight = new HighlightAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(8000, 7000)
        };
        core.AddAnnotation(highlight);
        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(10, 10),
            EndPoint = new SKPoint(200, 150)
        };
        core.AddAnnotation(rect);

        // Undo rect back to the single 8000x7000 highlight (output 56M, working peak 112M > 100M).
        core.Undo();
        Assert.Single(core.Annotations);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[0]).EffectBitmap);

        // Undo highlight cleanly to empty, then Redo back to highlight and rect.
        core.Undo();
        Assert.Empty(core.Annotations);
        core.Redo();
        Assert.Single(core.Annotations);
        Assert.NotNull(Assert.IsType<HighlightAnnotation>(core.Annotations[0]).EffectBitmap);
        core.Redo();
        Assert.Equal(2, core.Annotations.Count);
    }

    private static TraceHeader CreateHeader(string fileName, int width, int height) =>
        new(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new TraceSource(fileName, "RGBA32"),
            new TraceCanvas(width, height));

    private static SKBitmap CreateSolid(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        return bitmap;
    }
}
