using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class DocumentInstallAtomicityTests
{
    private static SKBitmap MakeSolidBitmap(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        return bitmap;
    }

    private static DocumentSourceLease MakeSourceLease(
        int width,
        int height,
        SKColor color,
        string path,
        Action? onDisposed = null)
    {
        var bitmap = MakeSolidBitmap(width, height, color);
        var pixels = PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24);
        return DocumentSource.Create(bitmap, pixels, new Dpi(96, 96), null, path, onDisposed);
    }

    private static ImportedDocument MakeImportedDocument(
        string path,
        int width,
        int height,
        SKColor color,
        IReadOnlyList<Annotation> annotations,
        bool isFtifProject = true)
    {
        using var bitmap = MakeSolidBitmap(width, height, color);
        var pixels = PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24);
        var info = new ImageInfo(width, height, 0, null);
        var stamp = new FileStamp(128, new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc));
        return new ImportedDocument(
            info,
            path,
            pixels,
            annotations,
            new Dpi(96, 96),
            FlatReadOnly: false,
            NeedsCompositeRebuild: false,
            IsFtifProject: isFtifProject,
            Header: null)
        {
            OpeningStamp = stamp
        };
    }

    private sealed class ThrowingCloneAnnotation : RectangleAnnotation
    {
        public override Annotation Clone() => throw new InvalidOperationException("injected clone failure");
    }

    private sealed class CountingDisposableBlurAnnotation : BlurAnnotation, IDisposable
    {
        public int DisposeCalls { get; private set; }

        public override Annotation Clone() => new CountingDisposableBlurAnnotation
        {
            Id = Id,
            StartPoint = StartPoint,
            EndPoint = EndPoint,
            Amount = Amount,
            IsVisible = IsVisible
        };

        void IDisposable.Dispose()
        {
            DisposeCalls++;
            base.Dispose();
        }
    }

    [Fact]
    public void InstallDocumentFailureDuringAnnotationPreparationPreservesAllOldStateAndDisposesCandidate()
    {
        using var core = new EditorCore();
        int oldDisposed = 0;
        var oldLease = MakeSourceLease(40, 30, SKColors.Red, "/tmp/old.ftif", () => oldDisposed++);
        core.LoadSource(oldLease);

        var rectA = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(15, 15)
        };
        var step = new NumberAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(18, 18),
            EndPoint = new SKPoint(30, 30),
            Number = 3
        };
        core.AddAnnotation(rectA);
        core.AddAnnotation(step);
        core.Select(rectA);

        var oldSource = core.CurrentSource;
        var oldOrder = core.Annotations.Select(a => a.Id).ToArray();
        var oldSelectedId = core.SelectedAnnotation?.Id;
        long oldRevision = core.Revision;
        int oldUndoCount = core.UndoCount;
        int oldRedoCount = core.RedoCount;
        int oldNumberCounter = core.NumberCounter;
        var oldCanvasSize = core.CanvasSize;

        int candidateDisposed = 0;
        var candidateLease = MakeSourceLease(80, 60, SKColors.Blue, "/tmp/new.ftif", () => candidateDisposed++);
        var badAnnotations = new Annotation[]
        {
            new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10) },
            new ThrowingCloneAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(5, 5), EndPoint = new SKPoint(15, 15) }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => core.InstallDocument(candidateLease, badAnnotations));
        Assert.Equal("injected clone failure", ex.Message);

        Assert.True(candidateLease.IsDisposed);
        Assert.Equal(1, candidateDisposed);
        Assert.Equal(0, oldDisposed);
        Assert.Same(oldSource, core.CurrentSource);
        Assert.Equal(oldCanvasSize, core.CanvasSize);
        Assert.Equal(oldOrder, core.Annotations.Select(a => a.Id).ToArray());
        Assert.Equal(oldSelectedId, core.SelectedAnnotation?.Id);
        Assert.Equal(oldRevision, core.Revision);
        Assert.Equal(oldUndoCount, core.UndoCount);
        Assert.Equal(oldRedoCount, core.RedoCount);
        Assert.Equal(oldNumberCounter, core.NumberCounter);
    }

    [Fact]
    public void InstallDocumentDuplicateAnnotationIdPreservesOldStateAndDisposesCandidate()
    {
        using var core = new EditorCore();
        int oldDisposed = 0;
        core.LoadSource(MakeSourceLease(32, 32, SKColors.Green, "/tmp/old.ftif", () => oldDisposed++));
        var existing = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(1, 1),
            EndPoint = new SKPoint(10, 10)
        };
        core.AddAnnotation(existing);
        var oldSource = core.CurrentSource;
        long oldRevision = core.Revision;
        int oldUndoCount = core.UndoCount;

        int candidateDisposed = 0;
        var candidateLease = MakeSourceLease(64, 48, SKColors.Yellow, "/tmp/new.ftif", () => candidateDisposed++);
        var duplicateId = Guid.NewGuid();
        var badAnnotations = new Annotation[]
        {
            new RectangleAnnotation { Id = duplicateId, StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10) },
            new EllipseAnnotation { Id = duplicateId, StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(12, 12) }
        };

        Assert.Throws<ArgumentException>(() => core.InstallDocument(candidateLease, badAnnotations));

        Assert.True(candidateLease.IsDisposed);
        Assert.Equal(1, candidateDisposed);
        Assert.Equal(0, oldDisposed);
        Assert.Same(oldSource, core.CurrentSource);
        Assert.Equal([existing.Id], core.Annotations.Select(a => a.Id).ToArray());
        Assert.Equal(oldRevision, core.Revision);
        Assert.Equal(oldUndoCount, core.UndoCount);
    }

    [Fact]
    public void InstallDocumentEffectPreparationFailurePreservesOldStateAndDisposesCandidate()
    {
        using var core = new EditorCore();
        int oldDisposed = 0;
        core.LoadSource(MakeSourceLease(32, 32, SKColors.Green, "/tmp/old.ftif", () => oldDisposed++));
        var existing = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(1, 1),
            EndPoint = new SKPoint(10, 10)
        };
        core.AddAnnotation(existing);
        var oldSource = core.CurrentSource;
        long oldRevision = core.Revision;

        int candidateDisposed = 0;
        var candidateLease = MakeSourceLease(64, 48, SKColors.Blue, "/tmp/new.ftif", () => candidateDisposed++);
        var blur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(5, 5),
            EndPoint = new SKPoint(25, 25),
            Amount = 6
        };

        Assert.Throws<InvalidOperationException>(() =>
            core.InstallDocument(
                candidateLease,
                [blur],
                effectPreparer: (_, _) => BaseEffectAnnotation.EffectPreparationResult.Failed));

        Assert.True(candidateLease.IsDisposed);
        Assert.Equal(1, candidateDisposed);
        Assert.Equal(0, oldDisposed);
        Assert.Same(oldSource, core.CurrentSource);
        Assert.Equal([existing.Id], core.Annotations.Select(a => a.Id).ToArray());
        Assert.Equal(oldRevision, core.Revision);
    }

    [Fact]
    public void InstallDocumentOldLeaseDisposeThrowsStillDisposesOldAnnotationsAndThrowsNotificationException()
    {
        using var core = new EditorCore();
        var oldLease = MakeSourceLease(
            40,
            40,
            SKColors.Red,
            "/tmp/old-dispose-throw.ftif",
            () => throw new InvalidOperationException("old lease dispose boom"));
        core.LoadSource(oldLease);

        var oldBlur = new CountingDisposableBlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(20, 20),
            Amount = 4
        };
        core.AddAnnotation(oldBlur);

        var newRect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(4, 4),
            EndPoint = new SKPoint(24, 24)
        };
        var candidateLease = MakeSourceLease(64, 48, SKColors.Blue, "/tmp/new-after-dispose-throw.ftif");
        var candidateSource = candidateLease.Source;

        var ex = Assert.Throws<EditorCore.DocumentInstallNotificationException>(() =>
            core.InstallDocument(candidateLease, [newRect]));
        Assert.Contains("old lease dispose boom", ex.Message);

        Assert.True(oldBlur.DisposeCalls > 0);
        Assert.Same(candidateSource, core.CurrentSource);
        Assert.Equal([newRect.Id], core.Annotations.Select(a => a.Id).ToArray());
    }

    [Fact]
    public void InstallDocumentSubscriberThrowsAfterCommitCommitsNewStateAndThrowsNotificationException()
    {
        using var core = new EditorCore();
        int oldDisposed = 0;
        core.LoadSource(MakeSourceLease(32, 32, SKColors.Red, "/tmp/old.ftif", () => oldDisposed++));
        var newRect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(20, 20)
        };
        var candidateLease = MakeSourceLease(64, 48, SKColors.Blue, "/tmp/new.ftif");
        var candidateSource = candidateLease.Source;

        Action failingHandler = () => throw new InvalidOperationException("listener boom");
        core.AnnotationsRestored += failingHandler;
        try
        {
            var ex = Assert.Throws<EditorCore.DocumentInstallNotificationException>(() =>
                core.InstallDocument(candidateLease, [newRect]));
            Assert.IsType<InvalidOperationException>(ex.InnerException);
            Assert.Equal("listener boom", ex.InnerException!.Message);

            Assert.Equal(1, oldDisposed);
            Assert.Same(candidateSource, core.CurrentSource);
            Assert.Equal(new SKSize(64, 48), core.CanvasSize);
            Assert.Equal([newRect.Id], core.Annotations.Select(a => a.Id).ToArray());
            Assert.Equal(0, core.UndoCount);
            Assert.Equal(0, core.RedoCount);
        }
        finally
        {
            core.AnnotationsRestored -= failingHandler;
        }
    }

    [Fact]
    public void InstallDocumentHiddenOversizedEffectPreservesAnnotationAndSkipsBudgetAndBitmapBuild()
    {
        using var core = new EditorCore();
        var hiddenBlur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(40, 40),
            Amount = 8,
            IsVisible = false
        };
        var visibleRect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(20, 20),
            IsVisible = true
        };

        var candidateLease = MakeSourceLease(64, 64, SKColors.White, "/tmp/hidden-oversized.ftif");
        // Tiny max batch budget (100 px) would reject the 40x40=1600 px blur if not skipped when hidden.
        core.InstallDocument(
            candidateLease,
            [hiddenBlur, visibleRect],
            effectPreparer: (_, _) => throw new InvalidOperationException("hidden effect must not be prepared"),
            maxBatchEffectPixels: 100,
            maxBatchEffectBytes: 400);

        Assert.Equal([hiddenBlur.Id, visibleRect.Id], core.Annotations.Select(a => a.Id).ToArray());
        var installedBlur = Assert.IsType<BlurAnnotation>(core.Annotations[0]);
        Assert.False(installedBlur.IsVisible);
        Assert.Null(installedBlur.EffectBitmap);
        Assert.Equal(8, installedBlur.Amount);
        Assert.Equal(new SKPoint(0, 0), installedBlur.StartPoint);
        Assert.Equal(new SKPoint(40, 40), installedBlur.EndPoint);
    }

    [AvaloniaFact]
    public void EditorViewHiddenOversizedEffectSaveAndReopenSucceedsWithoutPreparingHiddenEffect()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"lv6-hidden-effect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var window = new EditorWindow();
        try
        {
            window.Show();
            var limits = new FtifLimits();
            var codec = new FtifCodec(limits);
            var serializer = new TraceSerializer();
            string path = Path.Combine(folder, "hidden-blur.ftif");

            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(38, 38),
                Amount = 10,
                IsVisible = false
            };
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(5, 5),
                EndPoint = new SKPoint(25, 25),
                IsVisible = true
            };

            var initialDoc = MakeImportedDocument(path, 64, 64, SKColors.White, [hiddenBlur, rect]);
            window.Workspace.EditorCore.MaxBatchEffectPixelsForTest = 100;
            window.Workspace.EditorCore.MaxBatchEffectBytesForTest = 400;
            window.Workspace.InstallDocument(window.Model, initialDoc);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([hiddenBlur.Id, rect.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            var loadedBlur = Assert.IsType<BlurAnnotation>(window.Workspace.EditorCore.Annotations[0]);
            Assert.False(loadedBlur.IsVisible);
            Assert.Null(loadedBlur.EffectBitmap);

            // Capture/save skips hidden effect while persisting it in the trace.
            var basePixels = window.Workspace.EditorCore.CurrentSource!.Pixels!;
            var composite = window.Workspace.CaptureDocumentComposite(
                basePixels,
                window.Workspace.EditorCore.GetAnnotationsSnapshotForPersistence(),
                CancellationToken.None);
            var thumb = PixelBridge.OnWhite(PixelBridge.Resize(composite, 256, CancellationToken.None), CancellationToken.None);
            var header = new TraceHeader(
                TraceSerializer.CurrentVersion,
                "lv6-remark",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                new TraceSource(Path.GetFileName(path), "RGB24"),
                new TraceCanvas(64, 64));
            byte[] trace = serializer.Serialize(new AnnotationTrace(header, window.Workspace.EditorCore.Annotations), limits);
            using (var output = File.Create(path))
            {
                codec.Write(output, new FtifDocument(composite, basePixels, thumb, trace, new Dpi(96, 96), "0.9.0-test"), CancellationToken.None);
            }

            // Reopen from disk succeeds and keeps the hidden annotation intact.
            var importer = new ImageImportDispatcher(codec, serializer, limits);
            var reopened = (ImportedDocument)importer.OpenAsync(new ImportRequest(path, ImportPurpose.Edit), CancellationToken.None).GetAwaiter().GetResult();
            window.Workspace.InstallDocument(window.Model, reopened);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([hiddenBlur.Id, rect.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            var reopenedBlur = Assert.IsType<BlurAnnotation>(window.Workspace.EditorCore.Annotations[0]);
            Assert.False(reopenedBlur.IsVisible);
            Assert.Null(reopenedBlur.EffectBitmap);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    [AvaloniaFact]
    public void EditorViewInstallDocumentPreparationFailureLeavesViewAndCoreUnchanged()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var oldDoc = MakeImportedDocument(
                "/tmp/install-atomicity-old.ftif",
                40,
                30,
                SKColors.Red,
                [
                    new RectangleAnnotation
                    {
                        Id = Guid.NewGuid(),
                        StartPoint = new SKPoint(2, 2),
                        EndPoint = new SKPoint(20, 20)
                    }
                ]);
            long oldRevision = window.Workspace.InstallDocument(window.Model, oldDoc);
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            var oldOrder = window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray();
            long oldVisualGeneration = window.Workspace.VisualRefreshGeneration;
            string? oldPath = window.Model.ImageFilePath;

            var badDoc = MakeImportedDocument(
                "/tmp/install-atomicity-bad.ftif",
                80,
                60,
                SKColors.Blue,
                [
                    new ThrowingCloneAnnotation
                    {
                        Id = Guid.NewGuid(),
                        StartPoint = new SKPoint(4, 4),
                        EndPoint = new SKPoint(30, 30)
                    }
                ]);

            Assert.Throws<InvalidOperationException>(() => window.Workspace.InstallDocument(window.Model, badDoc));

            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(oldRevision, window.Workspace.EditorCore.Revision);
            Assert.Equal(oldOrder, window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            Assert.Equal(oldVisualGeneration, window.Workspace.VisualRefreshGeneration);
            Assert.Equal(oldPath, window.Model.ImageFilePath);
            Assert.Equal(40, window.Model.ImageWidth);
            Assert.Equal(30, window.Model.ImageHeight);
            Assert.False(window.Model.IsDirty);
            Assert.True(window.Model.HasAnnotations);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void EditorViewInstallDocumentAnnotationsRestoredSubscriberFailureStillCompletesInstallAndReturnsCommittedRevision()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var oldDoc = MakeImportedDocument("/tmp/install-notify-old.ftif", 40, 30, SKColors.Red, []);
            long oldRevision = window.Workspace.InstallDocument(window.Model, oldDoc);

            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(3, 3),
                EndPoint = new SKPoint(25, 25)
            };
            var newDoc = MakeImportedDocument("/tmp/install-notify-new.ftif", 80, 60, SKColors.Blue, [rect]);

            Action failingHandler = () => throw new InvalidOperationException("ui listener boom");
            window.Workspace.EditorCore.AnnotationsRestored += failingHandler;
            try
            {
                long newRevision = window.Workspace.InstallDocument(window.Model, newDoc);
                Dispatcher.UIThread.RunJobs();

                Assert.NotEqual(oldRevision, newRevision);
                Assert.Equal(newRevision, window.Workspace.EditorCore.Revision);
                Assert.Equal("/tmp/install-notify-new.ftif", window.Model.ImageFilePath);
                Assert.Equal(80, window.Model.ImageWidth);
                Assert.Equal(60, window.Model.ImageHeight);
                Assert.Equal([rect.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
                Assert.True(window.Model.HasAnnotations);
                Assert.False(window.Model.IsDirty);
            }
            finally
            {
                window.Workspace.EditorCore.AnnotationsRestored -= failingHandler;
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void EditorViewInstallDocumentAnnotationControlFactoryThrowsDuringDispatchedRebuildRecoversRemainingControlsInOrder()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var first = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(15, 15)
            };
            var failing = new EllipseAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(18, 4),
                EndPoint = new SKPoint(32, 18)
            };
            var third = new LineAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(4, 24),
                EndPoint = new SKPoint(35, 35)
            };

            window.Workspace.AnnotationControlFactoryForTest = annotation =>
            {
                if (annotation.Id == failing.Id)
                    throw new InvalidOperationException("control build boom");
                return new Border { Tag = annotation };
            };

            var doc = MakeImportedDocument("/tmp/rebuild-recover.ftif", 64, 48, SKColors.White, [first, failing, third]);
            window.Workspace.InstallDocument(window.Model, doc);
            Dispatcher.UIThread.RunJobs();

            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            Assert.NotNull(canvas);
            Assert.Equal([first.Id, third.Id], canvas.Children.Select(c => ((Annotation)c.Tag!).Id).ToArray());
            Assert.Equal([first.Id, failing.Id, third.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            Assert.True(window.Model.HasAnnotations);
        }
        finally
        {
            window.Workspace.AnnotationControlFactoryForTest = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EditorViewHiddenBlurUnhidePreparesEffectBitmapAndBrush()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(8, 8),
                EndPoint = new SKPoint(32, 32),
                Amount = 6,
                IsVisible = false
            };
            var doc = MakeImportedDocument("/tmp/unhide-normal-blur.ftif", 64, 64, SKColors.White, [hiddenBlur]);
            window.Workspace.InstallDocument(window.Model, doc);
            Dispatcher.UIThread.RunJobs();

            var installed = Assert.IsType<BlurAnnotation>(window.Workspace.EditorCore.Annotations[0]);
            Assert.False(installed.IsVisible);
            Assert.Null(installed.EffectBitmap);

            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.True(installed.IsVisible);
            Assert.NotNull(installed.EffectBitmap);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task EditorViewHiddenOversizedBlurUnhideKeepsHiddenAndShowsNotification()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(0, 0),
                EndPoint = new SKPoint(40, 40),
                Amount = 8,
                IsVisible = false
            };
            var doc = MakeImportedDocument("/tmp/unhide-oversized-blur.ftif", 64, 64, SKColors.White, [hiddenBlur]);
            window.Workspace.EditorCore.MaxBatchEffectPixelsForTest = 100;
            window.Workspace.EditorCore.MaxBatchEffectBytesForTest = 400;
            window.Workspace.InstallDocument(window.Model, doc);
            Dispatcher.UIThread.RunJobs();

            var installed = Assert.IsType<BlurAnnotation>(window.Workspace.EditorCore.Annotations[0]);
            Assert.False(installed.IsVisible);
            Assert.Null(installed.EffectBitmap);

            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.False(installed.IsVisible);
            Assert.Null(installed.EffectBitmap);
            Assert.Equal(Lv6.Remark.Localization.Strings.ReplaceSource_EffectBudgetExceeded, window.Model.Toast.Current?.Content.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void EditorCoreUndoRedoWithHiddenOversizedEffectSucceedsWithoutPreparingHiddenEffect()
    {
        using var core = new EditorCore
        {
            MaxBatchEffectPixelsForTest = 100,
            MaxBatchEffectBytesForTest = 400
        };
        var hiddenBlur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(0, 0),
            EndPoint = new SKPoint(40, 40),
            Amount = 8,
            IsVisible = false
        };
        core.InstallDocument(MakeSourceLease(64, 64, SKColors.White, "/tmp/undo-hidden-blur.ftif"), [hiddenBlur]);

        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(4, 4),
            EndPoint = new SKPoint(20, 20)
        };
        core.AddAnnotation(rect);
        Assert.Equal(2, core.Annotations.Count);

        core.EffectPreparerForTest = (_, _) => throw new InvalidOperationException("hidden effect must not be prepared on undo/redo");
        core.Undo();
        Assert.Single(core.Annotations);
        Assert.False(core.Annotations[0].IsVisible);
        Assert.Null(((BlurAnnotation)core.Annotations[0]).EffectBitmap);

        core.Redo();
        Assert.Equal(2, core.Annotations.Count);
        Assert.False(core.Annotations[0].IsVisible);
        Assert.Null(((BlurAnnotation)core.Annotations[0]).EffectBitmap);
    }

    [AvaloniaFact]
    public void EditorViewInstallDocumentSwitchFromAnnotatedDocumentFactoryThrowsMidRebuildNeverLeavesEmptyCanvas()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var existing = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(18, 18)
            };
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/annotated-old.ftif", 64, 48, SKColors.Red, [existing]));
            Dispatcher.UIThread.RunJobs();

            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            Assert.NotNull(canvas);
            Assert.Single(canvas.Children);

            var first = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(4, 4),
                EndPoint = new SKPoint(20, 20)
            };
            var failing = new EllipseAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(22, 4),
                EndPoint = new SKPoint(36, 18)
            };
            var third = new LineAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(4, 26),
                EndPoint = new SKPoint(35, 35)
            };

            window.Workspace.AnnotationControlFactoryForTest = annotation =>
            {
                if (annotation.Id == failing.Id)
                    throw new InvalidOperationException("control build boom");
                return new Border { Tag = annotation };
            };

            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/annotated-new.ftif", 80, 60, SKColors.Blue, [first, failing, third]));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([first.Id, third.Id], canvas.Children.Select(c => ((Annotation)c.Tag!).Id).ToArray());
            Assert.NotEmpty(canvas.Children);
        }
        finally
        {
            window.Workspace.AnnotationControlFactoryForTest = null;
            window.Close();
        }
    }

    [Fact]
    public void MainViewModelSetDocumentStateSubscriberThrowsOnReadOnlyAndPathStillUpdatesIsDirty()
    {
        var vm = new MainViewModel();
        vm.SetDocumentState(new EditorSession(
            Guid.NewGuid(),
            "/tmp/old.png",
            EntryOrigin.Browser,
            false,
            false,
            1,
            1,
            new SessionFileStamp(10, DateTime.UtcNow)));

        int throwCount = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsDocumentReadOnly) or nameof(MainViewModel.ImageFilePath))
            {
                throwCount++;
                throw new InvalidOperationException($"boom on {e.PropertyName}");
            }
        };

        var dirtyReadOnlySession = new EditorSession(
            Guid.NewGuid(),
            "/tmp/new-dirty.ftif",
            EntryOrigin.Browser,
            true,
            true,
            5,
            3,
            new SessionFileStamp(20, DateTime.UtcNow));

        vm.SetDocumentState(dirtyReadOnlySession);

        Assert.Equal(2, throwCount);
        Assert.True(vm.IsDocumentReadOnly);
        Assert.Equal("/tmp/new-dirty.ftif", vm.ImageFilePath);
        Assert.True(vm.IsDirty);
    }

    // T1: Cancelling PendingOpenPath during effect preparation aborts install with all old state intact and candidate disposed.
    [AvaloniaFact]
    public void T1DesktopInstallPendingOpenCancelledDuringEffectPreparePreservesAllOldStateAndDisposesCandidate()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"lv6-t1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string settingsDir = Path.Combine(folder, "settings");
        string logDir = Path.Combine(folder, "logs");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(logDir);
        try
        {
            var diagnostics = new FileEditorDiagnosticsSink(settingsDir, logDir, "0.9.0-test");
            try
            {
                var store = new SettingsStore(settingsDir, logDir);
                var initial = store.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
                var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial, "0.9.0-test",
                    activateWindow: _ => { });
                try
                {
                    var host = (IDocumentSwitchHost)desktop;
                    var session = ((ITransferHost)desktop).TransferSession;
                    var oldRect = new RectangleAnnotation
                    {
                        Id = Guid.NewGuid(),
                        StartPoint = new SKPoint(2, 2),
                        EndPoint = new SKPoint(20, 20)
                    };
                    string oldPath = Path.Combine(folder, "old.png");
                    string newPath = Path.Combine(folder, "new.ftif");
                    var oldDoc = MakeImportedDocument(oldPath, 40, 30, SKColors.Red, [oldRect], isFtifProject: false);

                    host.BeginOpen(oldPath);
                    host.Install(oldDoc, SwitchReason.OpenFromBrowser);
                    Dispatcher.UIThread.RunJobs();

                    var core = desktop.Editor.Workspace.EditorCore;
                    core.Select(core.Annotations[0]);
                    var oldSource = core.CurrentSource;
                    var oldOrder = core.Annotations.Select(a => a.Id).ToArray();
                    var oldSelectedId = core.SelectedAnnotation?.Id;
                    long oldRevision = core.Revision;
                    int oldUndo = core.UndoCount;
                    var oldSession = session.Active;
                    var oldProtected = host.Active?.ProtectedSourcePaths?.ToArray();
                    var oldVmPath = desktop.Editor.Model.ImageFilePath;
                    bool oldVmDirty = desktop.Editor.Model.IsDirty;

                    var newBlur = new BlurAnnotation
                    {
                        Id = Guid.NewGuid(),
                        StartPoint = new SKPoint(4, 4),
                        EndPoint = new SKPoint(24, 24),
                        Amount = 4
                    };
                    var newDoc = MakeImportedDocument(newPath, 80, 60, SKColors.Blue, [newBlur]);
                    host.BeginOpen(newPath);
                    SKBitmap? candidateBitmap = null;
                    core.EffectPreparerForTest = (effect, src) =>
                    {
                        candidateBitmap = src;
                        // Simulate PendingOpenPath being cancelled mid-effect-preparation.
                        session.CancelOpen();
                        return effect.PrepareEffect(src);
                    };

                    Assert.Throws<InvalidOperationException>(() => host.Install(newDoc, SwitchReason.OpenFromBrowser));
                    Dispatcher.UIThread.RunJobs();

                    Assert.NotNull(candidateBitmap);
                    Assert.Equal(IntPtr.Zero, candidateBitmap!.Handle);
                    Assert.Same(oldSource, core.CurrentSource);
                    Assert.Equal(oldOrder, core.Annotations.Select(a => a.Id).ToArray());
                    Assert.Equal(oldSelectedId, core.SelectedAnnotation?.Id);
                    Assert.Equal(oldRevision, core.Revision);
                    Assert.Equal(oldUndo, core.UndoCount);
                    Assert.Same(oldSession, session.Active);
                    Assert.Equal(oldProtected, host.Active?.ProtectedSourcePaths?.ToArray());
                    Assert.Equal(oldVmPath, desktop.Editor.Model.ImageFilePath);
                    Assert.Equal(oldVmDirty, desktop.Editor.Model.IsDirty);

                    // Verify candidate DocumentSource lease disposal when beforeStateSwap aborts commit.
                    int candidateDisposed = 0;
                    var candidateLease = MakeSourceLease(32, 32, SKColors.Green, Path.Combine(folder, "aborted.ftif"),
                        () => candidateDisposed++);
                    Assert.Throws<InvalidOperationException>(() => core.InstallDocument(
                        candidateLease,
                        [],
                        beforeStateSwap: (_, _) => throw new InvalidOperationException("pending open cancelled")));
                    Assert.True(candidateLease.IsDisposed);
                    Assert.Equal(1, candidateDisposed);
                    Assert.Same(oldSource, core.CurrentSource);
                }
                finally
                {
                    desktop.Editor.Workspace.EditorCore.EffectPreparerForTest = null;
                    desktop.Dispose();
                }
            }
            finally
            {
                diagnostics.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // T2: Normal, NeedsCompositeRebuild, and read-only desktop switches record observations inside callbacks and assert consistency afterward.
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task T2DesktopInstallCoreSessionVmObserveConsistentCommittedState(bool needsCompositeRebuild, bool flatReadOnly)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"lv6-t2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string settingsDir = Path.Combine(folder, "settings");
        string logDir = Path.Combine(folder, "logs");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(logDir);
        await using var diagnostics = new FileEditorDiagnosticsSink(settingsDir, logDir, "0.9.0-test");
        var store = new SettingsStore(settingsDir, logDir);
        var initial = await store.LoadAsync(CancellationToken.None);
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial, "0.9.0-test",
            activateWindow: _ => { });
        try
        {
            var host = (IDocumentSwitchHost)desktop;
            var session = ((ITransferHost)desktop).TransferSession;
            var core = desktop.Editor.Workspace.EditorCore;
            var vm = desktop.Editor.Model;

            string targetPath = Path.Combine(folder, "t2-doc.ftif");
            string fullTarget = Path.GetFullPath(targetPath);
            using var bitmap = MakeSolidBitmap(48, 32, SKColors.Blue);
            var pixels = PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24);
            var doc = new ImportedDocument(
                new ImageInfo(48, 32, 128, 0),
                targetPath,
                pixels,
                [],
                new Dpi(96, 96),
                flatReadOnly,
                needsCompositeRebuild,
                true,
                null)
            {
                OpeningStamp = new FileStamp(128, new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc))
            };

            var observations = new List<(string Source, string? SessionPath, long? SessionRev, bool? SessionDirty, bool? SessionReadOnly, string? VmPath, bool VmDirty, bool VmReadOnly, long CoreRev, string? Pending)>();
            core.RevisionChanged += rev => observations.Add(("core", session.Active?.Path, session.Active?.Revision, session.Active?.IsDirty, session.Active?.FlatReadOnly, vm.ImageFilePath, vm.IsDirty, vm.IsDocumentReadOnly, rev, session.PendingOpenPath));
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ImageFilePath))
                    observations.Add(("vm", session.Active?.Path, session.Active?.Revision, session.Active?.IsDirty, session.Active?.FlatReadOnly, vm.ImageFilePath, vm.IsDirty, vm.IsDocumentReadOnly, core.Revision, session.PendingOpenPath));
            };
            session.Changed += () => observations.Add(("session", session.Active?.Path, session.Active?.Revision, session.Active?.IsDirty, session.Active?.FlatReadOnly, vm.ImageFilePath, vm.IsDirty, vm.IsDocumentReadOnly, core.Revision, session.PendingOpenPath));

            host.BeginOpen(targetPath);
            host.Install(doc, SwitchReason.OpenFromBrowser);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(observations, o => o.Source == "core");
            Assert.Contains(observations, o => o.Source == "vm");
            Assert.Contains(observations, o => o.Source == "session");
            foreach (var o in observations)
            {
                Assert.Equal(fullTarget, o.SessionPath);
                Assert.Equal(fullTarget, o.VmPath);
                Assert.Equal(o.CoreRev, o.SessionRev);
                Assert.Equal(needsCompositeRebuild, o.SessionDirty);
                Assert.Equal(needsCompositeRebuild, o.VmDirty);
                Assert.Equal(flatReadOnly, o.SessionReadOnly);
                Assert.Equal(flatReadOnly, o.VmReadOnly);
                Assert.Null(o.Pending);
            }
        }
        finally
        {
            desktop.Dispose();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // T3: VM PropertyChanging / PropertyChanged faults during desktop switch still commit fields and return Applied.
    [AvaloniaFact]
    public async Task T3DesktopSwitchVmPropertyChangingAndChangedThrowStillCommitsAndReturnsApplied()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"lv6-t3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string settingsDir = Path.Combine(folder, "settings");
        string logDir = Path.Combine(folder, "logs");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(logDir);
        await using var diagnostics = new FileEditorDiagnosticsSink(settingsDir, logDir, "0.9.0-test");
        var store = new SettingsStore(settingsDir, logDir);
        var initial = await store.LoadAsync(CancellationToken.None);
        string imagePath = Path.Combine(folder, "t3.png");
        using (var bitmap = MakeSolidBitmap(48, 32, SKColors.Blue))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
        {
            await File.WriteAllBytesAsync(imagePath, data.ToArray());
        }

        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial, "0.9.0-test",
            activateWindow: _ => { });
        try
        {
            var host = (IDocumentSwitchHost)desktop;
            var session = ((ITransferHost)desktop).TransferSession;
            var limits = new FtifLimits();
            var codec = new FtifCodec(limits);
            var serializer = new TraceSerializer();
            var importer = new ImageImportDispatcher(codec, serializer, limits);
            var save = new SaveService(new DocumentOperationGate(), host, new TestDialogs(), new TestCapture(), codec, serializer, limits, "0.9.0-test");
            var switches = new DocumentSwitchService(host, save, importer);

            bool changingFired = false;
            bool changedThrew = false;
            desktop.Editor.Model.PropertyChanging += (_, _) =>
            {
                changingFired = true;
                throw new InvalidOperationException("property changing boom");
            };
            desktop.Editor.Model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ImageFilePath))
                {
                    changedThrew = true;
                    throw new InvalidOperationException("property changed boom");
                }
            };

            var result = await switches.RequestSwitchAsync(imagePath, SwitchReason.OpenFromBrowser, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(SwitchResult.Applied, result);
            // CommitDocumentState writes backing fields silently (no PropertyChanging during silent commit).
            Assert.True(changedThrew);
            Assert.Equal(Path.GetFullPath(imagePath), desktop.Editor.Model.ImageFilePath);
            Assert.Equal(Path.GetFullPath(imagePath), session.Active!.Path);
            Assert.False(desktop.Editor.Model.IsDirty);
            Assert.False(session.Active.IsDirty);
            _ = changingFired;
        }
        finally
        {
            desktop.Dispose();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // T8: Unhiding a hidden blur effect prepares bitmap exactly once, keeps same bitmap reference, sets ImageBrush Fill, adds one history entry.
    [AvaloniaFact]
    public async Task T8UnhideHiddenBlurPreparesOnceKeepsReferenceSetsBrushAndOneHistoryEntry()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(8, 8),
                EndPoint = new SKPoint(32, 32),
                Amount = 6,
                IsVisible = false
            };
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t8-blur.ftif", 64, 64, SKColors.White, [hiddenBlur]));
            Dispatcher.UIThread.RunJobs();

            var core = window.Workspace.EditorCore;
            var installed = Assert.IsType<BlurAnnotation>(core.Annotations[0]);
            int prepareCalls = 0;
            SKBitmap? preparedBitmapRef = null;
            core.EffectPreparerForTest = (effect, src) =>
            {
                prepareCalls++;
                var res = effect.PrepareEffect(src);
                preparedBitmapRef = effect.EffectBitmap;
                return res;
            };
            int undoBefore = core.UndoCount;

            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, prepareCalls);
            Assert.True(installed.IsVisible);
            Assert.NotNull(installed.EffectBitmap);
            Assert.Same(preparedBitmapRef, installed.EffectBitmap);
            Assert.Equal(undoBefore + 1, core.UndoCount);

            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            var shape = Assert.IsType<Avalonia.Controls.Shapes.Shape>(Assert.Single(canvas!.Children), exactMatch: false);
            var brush = Assert.IsType<ImageBrush>(shape.Fill);
            Assert.NotNull(brush.Source);
        }
        finally
        {
            window.Workspace.EditorCore.EffectPreparerForTest = null;
            window.Close();
        }
    }

    // T9: Bitmap prepare succeeds but brush application throws -> stays hidden, revision/history unchanged, notification shown.
    [AvaloniaFact]
    public async Task T9UnhideHiddenBlurBrushApplyThrowsStaysHiddenAndPreservesState()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(8, 8),
                EndPoint = new SKPoint(32, 32),
                Amount = 6,
                IsVisible = false
            };
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t9-blur.ftif", 64, 64, SKColors.White, [hiddenBlur]));
            Dispatcher.UIThread.RunJobs();

            var core = window.Workspace.EditorCore;
            var installed = Assert.IsType<BlurAnnotation>(core.Annotations[0]);
            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            var shape = Assert.IsType<Avalonia.Controls.Shapes.Shape>(Assert.Single(canvas!.Children), exactMatch: false);
            var originalFill = shape.Fill;
            long revBefore = core.Revision;
            int undoBefore = core.UndoCount;
            var dummyBrush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Magenta);
            window.Workspace.ApplyEffectBrushForTest = (target, _) =>
            {
                // Mutate Fill before throwing so the test proves the production catch block restores originalFill.
                ((Avalonia.Controls.Shapes.Shape)target).Fill = dummyBrush;
                throw new InvalidOperationException("brush boom");
            };

            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.False(installed.IsVisible);
            Assert.False(shape.IsVisible);
            Assert.Same(originalFill, shape.Fill);
            Assert.Null(installed.EffectBitmap);
            Assert.Equal(revBefore, core.Revision);
            Assert.Equal(undoBefore, core.UndoCount);
            Assert.Equal(Lv6.Remark.Localization.Strings.ReplaceSource_EffectPrepareFailed, window.Model.Toast.Current?.Content.Text);

            // Also verify that an already-cached EffectBitmap is preserved when brush application throws.
            installed.UpdateEffect(core.SourceImage!);
            var cachedBitmap = installed.EffectBitmap;
            Assert.NotNull(cachedBitmap);
            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.False(installed.IsVisible);
            Assert.False(shape.IsVisible);
            Assert.Same(originalFill, shape.Fill);
            Assert.Same(cachedBitmap, installed.EffectBitmap);
        }
        finally
        {
            window.Workspace.ApplyEffectBrushForTest = null;
            window.Close();
        }
    }

    // H4: If a hidden renderable effect has no corresponding Shape visual, unhiding must stay hidden and notify failure.
    [AvaloniaFact]
    public async Task T9bUnhideHiddenBlurMissingControlStaysHiddenAndShowsNotification()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var hiddenBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(8, 8),
                EndPoint = new SKPoint(32, 32),
                Amount = 6,
                IsVisible = false
            };
            var visibleRect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(18, 18),
                IsVisible = true
            };
            window.Workspace.AnnotationControlFactoryForTest = annotation =>
                annotation.Id == hiddenBlur.Id ? null : new Border { Tag = annotation };

            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t9b-missing-blur.ftif", 64, 64, SKColors.White, [hiddenBlur, visibleRect]));
            Dispatcher.UIThread.RunJobs();

            var core = window.Workspace.EditorCore;
            var installed = Assert.IsType<BlurAnnotation>(core.Annotations[0]);
            long revBefore = core.Revision;
            int undoBefore = core.UndoCount;

            await window.Workspace.ApplyAnnotationListActionAsync(installed.Id, AnnotationListAction.ToggleVisibility);
            Dispatcher.UIThread.RunJobs();

            Assert.False(installed.IsVisible);
            Assert.Null(installed.EffectBitmap);
            Assert.Equal(revBefore, core.Revision);
            Assert.Equal(undoBefore, core.UndoCount);
            Assert.Equal(Lv6.Remark.Localization.Strings.ReplaceSource_EffectPrepareFailed, window.Model.Toast.Current?.Content.Text);
        }
        finally
        {
            window.Workspace.AnnotationControlFactoryForTest = null;
            window.Close();
        }
    }

    // T10: Switching from annotated old document to new document whose only visible annotation factory fails keeps old document intact.
    [AvaloniaTheory]
    [InlineData("throw")]
    [InlineData("null")]
    public void T10SwitchToDocumentWhoseOnlyAnnotationControlFailsPreservesOldDocumentCompletely(string mode)
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var oldRect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(20, 20)
            };
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t10-old.ftif", 40, 30, SKColors.Red, [oldRect]));
            Dispatcher.UIThread.RunJobs();

            var core = window.Workspace.EditorCore;
            var oldSource = core.CurrentSource;
            long oldRev = core.Revision;
            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            Assert.Single(canvas!.Children);
            var oldChild = canvas.Children[0];

            var newRect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(4, 4),
                EndPoint = new SKPoint(30, 30)
            };
            window.Workspace.AnnotationControlFactoryForTest = _ => mode == "throw"
                ? throw new InvalidOperationException("only control boom")
                : null;

            Assert.Throws<InvalidOperationException>(() =>
                window.Workspace.InstallDocument(window.Model,
                    MakeImportedDocument("/tmp/t10-new.ftif", 80, 60, SKColors.Blue, [newRect])));
            Dispatcher.UIThread.RunJobs();

            Assert.Same(oldSource, core.CurrentSource);
            Assert.Equal(oldRev, core.Revision);
            Assert.Equal([oldRect.Id], core.Annotations.Select(a => a.Id).ToArray());
            Assert.Equal("/tmp/t10-old.ftif", window.Model.ImageFilePath);
            Assert.Same(oldChild, Assert.Single(canvas.Children));
        }
        finally
        {
            window.Workspace.AnnotationControlFactoryForTest = null;
            window.Close();
        }
    }

    // T11: Valid empty annotation doc clears canvas; two quick installs do not let stale queued callback overwrite new canvas.
    [AvaloniaFact]
    public void T11EmptyDocumentClearsCanvasAndStaleRestoreDoesNotOverwriteNewInstall()
    {
        var window = new EditorWindow();
        try
        {
            window.Show();
            var rectA = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(18, 18)
            };
            var rectB = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(5, 5),
                EndPoint = new SKPoint(28, 28)
            };

            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t11-a.ftif", 40, 30, SKColors.Red, [rectA]));
            // Immediately trigger a restore post for A, then install B before draining Dispatcher.
            window.Workspace.EditorCore.RestoreAnnotations([rectA]);
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t11-b.ftif", 60, 50, SKColors.Blue, [rectB]));
            Dispatcher.UIThread.RunJobs();

            var canvas = window.Workspace.FindControl<Canvas>("AnnotationCanvas");
            Assert.NotNull(canvas);
            Assert.Equal([rectB.Id], canvas.Children.Select(c => ((Annotation)c.Tag!).Id).ToArray());

            // Switching to a valid empty document clears the canvas cleanly.
            window.Workspace.InstallDocument(window.Model,
                MakeImportedDocument("/tmp/t11-empty.ftif", 32, 32, SKColors.Green, []));
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(canvas.Children);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task DesktopSwitchSessionChangedSubscriberThrowsAfterCommitReturnsAppliedWithConsistentState()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"lv6-desktop-switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string settingsDir = Path.Combine(folder, "settings");
        string logDir = Path.Combine(folder, "logs");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(logDir);
        await using var diagnostics = new FileEditorDiagnosticsSink(settingsDir, logDir, "0.9.0-test");
        var store = new SettingsStore(settingsDir, logDir);
        var initial = await store.LoadAsync(CancellationToken.None);
        string imagePath = Path.Combine(folder, "switch-target.png");
        using (var bitmap = MakeSolidBitmap(48, 32, SKColors.Blue))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
        {
            await File.WriteAllBytesAsync(imagePath, data.ToArray());
        }

        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial, "0.9.0-test",
            activateWindow: _ => { });
        try
        {
            var host = (IDocumentSwitchHost)desktop;
            var session = ((ITransferHost)desktop).TransferSession;
            var limits = new FtifLimits();
            var codec = new FtifCodec(limits);
            var serializer = new TraceSerializer();
            var importer = new ImageImportDispatcher(codec, serializer, limits);
            var capture = new TestCapture();
            var save = new SaveService(new DocumentOperationGate(), host, new TestDialogs(), capture, codec, serializer, limits, "0.9.0-test");
            var switches = new DocumentSwitchService(host, save, importer);

            string fullExpectedPath = Path.GetFullPath(imagePath);
            string? sessionPathSeenDuringCoreRevisionChanged = null;
            desktop.Editor.Workspace.EditorCore.RevisionChanged += _ =>
            {
                sessionPathSeenDuringCoreRevisionChanged = session.Active?.Path;
            };

            bool threw = false;
            session.Changed += () =>
            {
                if (!threw)
                {
                    threw = true;
                    throw new InvalidOperationException("session changed boom");
                }
            };

            var result = await switches.RequestSwitchAsync(imagePath, SwitchReason.OpenFromBrowser, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(threw);
            Assert.Equal(SwitchResult.Applied, result);
            // Session must already be committed BEFORE Core notifications fired.
            Assert.Equal(fullExpectedPath, sessionPathSeenDuringCoreRevisionChanged);
            // Independently assert Core, Session, and ViewModel all agree.
            var core = desktop.Editor.Workspace.EditorCore;
            var activeSession = session.Active;
            var vm = desktop.Editor.Model;
            Assert.NotNull(activeSession);
            Assert.Equal(fullExpectedPath, activeSession!.Path);
            Assert.Equal(fullExpectedPath, vm.ImageFilePath);
            Assert.Equal(core.Revision, activeSession.Revision);
            Assert.False(activeSession.IsDirty);
            Assert.False(vm.IsDirty);
        }
        finally
        {
            desktop.Dispose();
        }

        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
