using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class SourceReplacementWindowTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lv6-replace-window-{Guid.NewGuid():N}");

    public SourceReplacementWindowTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [AvaloniaFact]
    public void BrowserEntryMenuShowsReplaceSourceOnlyForFtif()
    {
        var browser = new BrowserWindow();
        try
        {
            var (ftifMenu, _) = BrowserEntryMenu.Create(browser, Path.Combine(_folder, "sample.ftif"));
            var replaceItem = ftifMenu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Name == "ReplaceSourceMenuItem");
            Assert.NotNull(replaceItem);
            Assert.Equal(Strings.ReplaceSource_Menu, replaceItem.Header);
            Assert.Equal(Strings.ReplaceSource_Menu, AutomationProperties.GetName(replaceItem));

            var (pngMenu, _) = BrowserEntryMenu.Create(browser, Path.Combine(_folder, "sample.png"));
            Assert.DoesNotContain(pngMenu.Items.OfType<MenuItem>(), item => item.Name == "ReplaceSourceMenuItem");
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public async Task BrowserInitiatesOneShotReplaceRequestAndHonorsCancelAndDecodeError()
    {
        string ftifPath = Path.Combine(_folder, "target.ftif");
        string newImagePath = Path.Combine(_folder, "new.png");
        WritePng(newImagePath, 32, 32, SKColors.Blue);
        await File.WriteAllBytesAsync(ftifPath, [0x49, 0x49, 0x2A, 0x00]);

        var browser = new BrowserWindow();
        var requests = new List<ReplaceSourceRequest>();
        browser.ReplaceSourceRequested = req =>
        {
            requests.Add(req);
            return Task.CompletedTask;
        };

        try
        {
            // Cancel in file picker emits no request.
            browser.ConfigureSourceReplacement(new StubReplaceDialogs(null, null));
            await browser.ReplaceSourceAsync(ftifPath);
            Assert.Empty(requests);

            // Decode failure emits no request.
            string badPath = Path.Combine(_folder, "corrupt.png");
            await File.WriteAllTextAsync(badPath, "not-a-png");
            browser.ConfigureSourceReplacement(new StubReplaceDialogs(badPath, null));
            await browser.ReplaceSourceAsync(ftifPath);
            Assert.Empty(requests);

            // Valid candidate image emits one-shot request bound to target FTIF path and source FileObjectId/Stamp.
            browser.ConfigureSourceReplacement(new StubReplaceDialogs(newImagePath, null));
            await browser.ReplaceSourceAsync(ftifPath);
            var req = Assert.Single(requests);
            Assert.Equal(Path.GetFullPath(ftifPath), req.TargetFtifPath);
            Assert.Equal(Path.GetFullPath(newImagePath), req.NewSourcePath);
            Assert.NotNull(req.NewSourceStamp);
            Assert.Equal(FileObjectId.Read(newImagePath), req.NewSourceFileId);

            // T6: Missing source FileObjectId from precheck dispatches zero requests and reports ReplaceSource_IdentityUnknown.
            requests.Clear();
            var stubStamp = new FileStamp(123, DateTime.UtcNow);
            browser.ConfigureSourceReplacement(
                new StubReplaceDialogs(newImagePath, null),
                precheck: (_, _) => Task.FromResult<(FileStamp?, FileObjectId?, string?)>((stubStamp, null, null)));
            await browser.ReplaceSourceAsync(ftifPath);
            Assert.Empty(requests);
            Assert.Equal(Strings.ReplaceSource_IdentityUnknown, browser.FindControl<TextBlock>("StatusText")?.Text);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public async Task ResolutionDialogCancelKeepsActiveDocumentUntouched()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string imageB = Path.Combine(_folder, "big.png");
        WritePng(imageB, 100, 80, SKColors.Blue);

        var window = new EditorWindow();
        try
        {
            window.Show();
            var doc = CreateDocument(Path.Combine(_folder, "a.ftif"), 50, 40, SKColors.Red, isFtif: true);
            long rev = window.Workspace.InstallDocument(window.Model, doc);
            window.Workspace.EditorCore.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(5, 5),
                EndPoint = new SKPoint(25, 25)
            });
            long revWithRect = window.Workspace.EditorCore.Revision;
            var session = new TestSaveSession(doc.Path, isFtifProject: true, flatReadOnly: false, revWithRect, window.Workspace);

            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(imageB, null),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(imageB, null, CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Cancelled>(outcome);
            Assert.Equal(50, window.Workspace.EditorCore.SourceImage!.Width);
            Assert.Equal(40, window.Workspace.EditorCore.SourceImage.Height);
            Assert.Equal(revWithRect, window.Workspace.EditorCore.Revision);
            Assert.NotEqual(rev, revWithRect);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SwitchingSessionDuringResolutionDialogRejectsStaleReplacement()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string imageB = Path.Combine(_folder, "big.png");
        WritePng(imageB, 100, 80, SKColors.Blue);

        var window = new EditorWindow();
        try
        {
            window.Show();
            var docA = CreateDocument(Path.Combine(_folder, "a.ftif"), 50, 40, SKColors.Red, isFtif: true);
            long revA = window.Workspace.InstallDocument(window.Model, docA);
            window.Workspace.EditorCore.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(5, 5),
                EndPoint = new SKPoint(25, 25)
            });
            var session = new TestSaveSession(docA.Path, isFtifProject: true, flatReadOnly: false, window.Workspace.EditorCore.Revision, window.Workspace);

            var dialogs = new CallbackReplaceDialogs(imageB, () =>
            {
                // Simulate switching to a different document session while dialog is open.
                var docOther = CreateDocument(Path.Combine(_folder, "other.ftif"), 60, 60, SKColors.Green, isFtif: true);
                long revOther = window.Workspace.InstallDocument(window.Model, docOther);
                session.SwitchTo(docOther.Path, revOther);
                return MtifGeometryMode.ScaleToFit;
            });

            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                dialogs,
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(imageB, null, CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(60, window.Workspace.EditorCore.SourceImage!.Width);
            Assert.Equal(new SKColor(0, 128, 0), window.Workspace.EditorCore.SourceImage.GetPixel(1, 1));
            Assert.NotEqual(revA, window.Workspace.EditorCore.Revision);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SameSizeReplacementPreservesZoomAndDifferentSizeSyncsDimensions()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string sameSizeB = Path.Combine(_folder, "same.png");
        string diffSizeC = Path.Combine(_folder, "diff.png");
        WritePng(sameSizeB, 64, 48, SKColors.Blue);
        WritePng(diffSizeC, 128, 96, SKColors.Green);

        var window = new EditorWindow();
        try
        {
            window.Show();
            var docA = CreateDocument(Path.Combine(_folder, "a.ftif"), 64, 48, SKColors.Red, isFtif: true);
            long rev = window.Workspace.InstallDocument(window.Model, docA);
            var session = new TestSaveSession(docA.Path, isFtifProject: true, flatReadOnly: false, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sameSizeB, MtifGeometryMode.ScaleToFit),
                codec,
                serializer,
                limits);

            window.Model.Zoom = 2.0;
            var outcome1 = await service.ReplaceWithPathAsync(sameSizeB, null, CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome1);
            Assert.Equal(2.0, window.Model.Zoom);
            Assert.Equal(64, window.Model.ImageWidth);
            Assert.Equal(48, window.Model.ImageHeight);

            var outcome2 = await service.ReplaceWithPathAsync(diffSizeC, null, CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome2);
            Assert.Equal(128, window.Model.ImageWidth);
            Assert.Equal(96, window.Model.ImageHeight);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MemoryBudgetExceededSkipsResolutionMismatchDialogAndBitmapAllocation()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);
        string imageB = Path.Combine(_folder, "large-different-size.png");
        WritePng(imageB, 80, 60, SKColors.Blue);

        var window = new EditorWindow();
        try
        {
            window.Show();
            var docA = CreateDocument(Path.Combine(_folder, "a.ftif"), 40, 40, SKColors.Red, isFtif: true);
            long revA = window.Workspace.InstallDocument(window.Model, docA);
            window.Workspace.EditorCore.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(5, 5),
                EndPoint = new SKPoint(25, 25)
            });
            long revWithRect = window.Workspace.EditorCore.Revision;
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            const long smallBudget = 20_000;
            window.Workspace.EditorCore.MaxRetainedSourceBytes = smallBudget;
            var session = new TestSaveSession(docA.Path, isFtifProject: true, flatReadOnly: false, revWithRect, window.Workspace);

            int confirmCalls = 0;
            int bitmapAllocations = 0;
            var dialogs = new CallbackReplaceDialogs(imageB, () =>
            {
                confirmCalls++;
                return MtifGeometryMode.ScaleToFit;
            });

            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                dialogs,
                codec,
                importer,
                limits,
                decodeImageOverride: null,
                createBitmapOverride: (pixels, ct) =>
                {
                    bitmapAllocations++;
                    return PixelBridge.ToBitmap(pixels, ct);
                })
            {
                MaxRetainedSourceBytes = smallBudget
            };

            var outcome = await service.ReplaceWithPathAsync(imageB, null, CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_MemoryBudgetExceeded, failed.UserMessage);
            Assert.Equal(0, confirmCalls);
            Assert.Equal(0, bitmapAllocations);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(40, window.Workspace.EditorCore.SourceImage!.Width);
            Assert.Equal(40, window.Workspace.EditorCore.SourceImage.Height);
            Assert.Equal(revWithRect, window.Workspace.EditorCore.Revision);
            Assert.NotEqual(revA, revWithRect);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReadOnlyDocumentRejectsSourceReplacement()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string imageB = Path.Combine(_folder, "b.png");
        WritePng(imageB, 32, 32, SKColors.Blue);

        var window = new EditorWindow();
        try
        {
            window.Show();
            var doc = CreateDocument(Path.Combine(_folder, "ro.ftif"), 32, 32, SKColors.Red, isFtif: true, flatReadOnly: true);
            long rev = window.Workspace.InstallDocument(window.Model, doc);
            var session = new TestSaveSession(doc.Path, isFtifProject: true, flatReadOnly: true, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(imageB, null),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(imageB, null, CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(new SKColor(255, 0, 0), window.Workspace.EditorCore.SourceImage!.GetPixel(0, 0));
        }
        finally
        {
            window.Close();
        }
    }

    private static ImportedDocument CreateDocument(
        string path,
        int width,
        int height,
        SKColor color,
        bool isFtif,
        bool flatReadOnly = false)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        var pixels = PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24);
        var header = new TraceHeader(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new TraceSource(Path.GetFileName(path), "RGB24"),
            new TraceCanvas(width, height));
        return new ImportedDocument(new ImageInfo(width, height, 0, 0), path, pixels, [], new Dpi(96, 96),
            flatReadOnly, false, isFtif, header);
    }

    private static void WritePng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
    }

    private sealed class TestSaveSession : ISaveSession
    {
        private readonly EditorView _view;
        private SaveSession _session;

        public TestSaveSession(string path, bool isFtifProject, bool flatReadOnly, long revision, EditorView view)
        {
            _view = view;
            _session = new SaveSession(Guid.NewGuid(), path, isFtifProject, flatReadOnly, revision, revision, default);
        }

        public SaveSession? Active => _session with { Revision = _view.EditorCore.Revision };

        public void SwitchTo(string path, long revision) =>
            _session = new SaveSession(Guid.NewGuid(), path, true, false, revision, revision, default);

        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
        {
            if (_session.Id == sessionId)
                _session = _session with { Path = path, IsFtifProject = true, SavedRevision = revision, OpeningStamp = stamp };
        }
    }

    private sealed class StubReplaceDialogs(string? pickedPath, MtifGeometryMode? mode) : ISourceReplacementDialogs
    {
        public Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct) =>
            Task.FromResult(pickedPath);

        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct) =>
            Task.FromResult(mode);
    }

    private sealed class CallbackReplaceDialogs(string? pickedPath, Func<MtifGeometryMode?> onConfirm) : ISourceReplacementDialogs
    {
        public Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct) =>
            Task.FromResult(pickedPath);

        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct) =>
            Task.FromResult(onConfirm());
    }
}
