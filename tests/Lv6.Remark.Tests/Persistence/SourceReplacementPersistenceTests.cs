using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia.Headless.XUnit;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.History;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed partial class SourceReplacementPersistenceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lv6-replace-persist-{Guid.NewGuid():N}");

    public SourceReplacementPersistenceTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [AvaloniaFact]
    public async Task SameSizeDifferentPixelReplacementSavesBaseCompositeHeaderAndDpiFromNewImage()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "project.ftif");
        string sourceBPath = Path.Combine(_folder, "sourceB.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 64, 48, new SKColor(220, 20, 20), new Dpi(96, 96));
        WritePngWithDpi(sourceBPath, 64, 48, new SKColor(20, 40, 230), 144);
        byte[] originalBBytes = await File.ReadAllBytesAsync(sourceBPath);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            var capture = window.Workspace.CreateSessionDocumentCapture(session, () => true, _ => Task.FromResult(true), serializer, limits);
            var dialogs = new StubSaveDialogs();
            var gate = new DocumentOperationGate();
            var save = new SaveService(gate, session, dialogs, capture, codec, serializer, limits, "0.9.0-test");
            var replaceDialogs = new StubReplaceDialogs(sourceBPath, null);
            var service = new SourceReplacementService(
                gate,
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                replaceDialogs,
                codec,
                serializer,
                limits);

            window.Workspace.EditorCore.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(30, 30),
                StrokeColor = "#00FF00",
                StrokeWidth = 2
            });

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Contains(sourceBPath, protectedPaths);

            session.SetProtectedPaths(protectedPaths.ToArray());

            // Saving keeps project identity A.ftif.
            var saveOutcome = await save.SaveAsync(new SaveRequest(session.Active!.Id, SaveIntent.Save), CancellationToken.None);
            var committed = Assert.IsType<SaveOutcome.Committed>(saveOutcome);
            Assert.Equal(Path.GetFullPath(ftifPath), committed.FtifPath);
            Assert.False(session.Active.IsDirty);

            // Reopen and verify base, composite, header, canvas, DPI all come from B.
            using var reopenedStream = File.OpenRead(ftifPath);
            var reopened = codec.Read(reopenedStream, CancellationToken.None);
            Assert.Equal(FtifState.Editable, reopened.State);
            Assert.Equal(64, reopened.BaseImage!.Width);
            Assert.Equal(48, reopened.BaseImage.Height);
            Assert.Equal(144, Math.Round(reopened.Dpi.X));
            Assert.Equal(144, Math.Round(reopened.Dpi.Y));

            var baseRow = reopened.BaseImage.GetRow(2);
            // RGB24 or RGBA32 straight: R should be low (~20), B should be high (~230).
            Assert.True(baseRow[2] > baseRow[0]);

            var compRow = reopened.Composite!.GetRow(2);
            Assert.True(compRow[2] > compRow[0]);

            var trace = serializer.Deserialize(reopened.TraceUtf8, new TraceCanvas(64, 48), limits);
            Assert.Equal("sourceB.png", trace.Header.Source.FileName);
            Assert.Equal(new TraceCanvas(64, 48), trace.Header.Canvas);
            Assert.Single(trace.Annotations);

            // Replacement source file bytes remain completely unchanged.
            Assert.Equal(originalBBytes, await File.ReadAllBytesAsync(sourceBPath));

            // SaveAs targeting protected B.png triggers ProtectSourceAsync.
            dialogs.NextTarget = new SaveTarget(sourceBPath, SaveFormat.Png);
            var protectedOutcome = await save.SaveAsync(new SaveRequest(session.Active.Id, SaveIntent.SaveAs), CancellationToken.None);
            Assert.IsType<SaveOutcome.Cancelled>(protectedOutcome);
            Assert.Contains(Path.GetFullPath(sourceBPath), dialogs.ProtectedPaths);

            // Undo after save makes document dirty and does NOT change project path.
            string savedPath = session.Active.Path;
            window.Workspace.EditorCore.Undo();
            Assert.True(session.Active.IsDirty);
            Assert.Equal(savedPath, session.Active.Path);
            Assert.Equal(new SKColor(220, 20, 20), window.Workspace.EditorCore.SourceImage!.GetPixel(2, 2));

            // Redo restores saved state and clears dirty flag.
            window.Workspace.EditorCore.Redo();
            Assert.False(session.Active.IsDirty);
            Assert.Equal(savedPath, session.Active.Path);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PlainImageReplacementKeepsUpgradeTargetAndProtectsBothSources()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string sourceAPath = Path.Combine(_folder, "origA.png");
        string sourceBPath = Path.Combine(_folder, "replB.png");
        WritePngWithDpi(sourceAPath, 40, 30, SKColors.Red, 96);
        WritePngWithDpi(sourceBPath, 80, 60, SKColors.Blue, 96);
        byte[] origABytes = await File.ReadAllBytesAsync(sourceAPath);
        byte[] origBBytes = await File.ReadAllBytesAsync(sourceBPath);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(sourceAPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(sourceAPath, isFtifProject: false, loaded.OpeningStamp, rev, window.Workspace, sourceAPath);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer) { Path.GetFullPath(sourceAPath) };
            session.SetProtectedPaths(protectedPaths.ToArray());
            var gate = new DocumentOperationGate();
            var capture = window.Workspace.CreateSessionDocumentCapture(session, () => true, _ => Task.FromResult(true), serializer, limits);
            var dialogs = new StubSaveDialogs();
            var save = new SaveService(gate, session, dialogs, capture, codec, serializer, limits, "0.9.0-test");
            var replaceDialogs = new StubReplaceDialogs(sourceBPath, MtifGeometryMode.ScaleToFit);
            var service = new SourceReplacementService(
                gate,
                window.Workspace.CreateSourceReplacementTarget(session, p =>
                {
                    protectedPaths.Add(Path.GetFullPath(p));
                    session.SetProtectedPaths(protectedPaths.ToArray());
                }),
                replaceDialogs,
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);

            // Saving A.png after replacing with B.png still prompts upgrade to A.ftif.
            var saveOutcome = await save.SaveAsync(new SaveRequest(session.Active!.Id, SaveIntent.Save), CancellationToken.None);
            var committed = Assert.IsType<SaveOutcome.Committed>(saveOutcome);
            Assert.True(committed.Upgraded);
            Assert.Equal(Path.ChangeExtension(Path.GetFullPath(sourceAPath), ".ftif"), committed.FtifPath);
            Assert.Equal(Path.GetFullPath(sourceAPath), dialogs.UpgradedSourcePath);
            Assert.Equal(origABytes, await File.ReadAllBytesAsync(sourceAPath));
            Assert.Equal(origBBytes, await File.ReadAllBytesAsync(sourceBPath));

            // SaveAs to C.ftif then undo keeps project path as C.ftif.
            string projectC = Path.Combine(_folder, "projectC.ftif");
            dialogs.NextTarget = new SaveTarget(projectC, SaveFormat.Ftif);
            var saveC = await save.SaveAsync(new SaveRequest(session.Active.Id, SaveIntent.SaveAs), CancellationToken.None);
            Assert.IsType<SaveOutcome.Committed>(saveC);
            Assert.Equal(Path.GetFullPath(projectC), session.Active.Path);

            window.Workspace.EditorCore.Undo();
            Assert.Equal(Path.GetFullPath(projectC), session.Active.Path);
            Assert.True(session.Active.IsDirty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingWithFtifUsesOnlySavedCompositeAndDoesNotMergeSecondTrace()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string targetPath = Path.Combine(_folder, "target.ftif");
        string sourceFtifPath = Path.Combine(_folder, "source.ftif");
        WriteFtifProject(codec, serializer, limits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(
            codec,
            serializer,
            limits,
            sourceFtifPath,
            40,
            40,
            SKColors.Green,
            new Dpi(96, 96),
            new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10) });

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var gate = new DocumentOperationGate();
            var service = new SourceReplacementService(
                gate,
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sourceFtifPath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Empty(window.Workspace.EditorCore.Annotations);
            Assert.Equal(new SKColor(0, 128, 0), window.Workspace.EditorCore.SourceImage!.GetPixel(20, 20));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("direct")]
    [InlineData("symlink")]
    [InlineData("dir-symlink")]
    [InlineData("hardlink")]
    public async Task ReplacingProjectWithItselfIsRejectedWithoutPollutingStateOrBlockingSave(string aliasKind)
    {
        if (aliasKind is "symlink" or "dir-symlink" or "hardlink" && !OperatingSystem.IsLinux())
            return;

        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string realDir = Path.Combine(_folder, "real");
        Directory.CreateDirectory(realDir);
        string ftifPath = Path.Combine(realDir, "self.ftif");
        var originalAnnotation = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(4, 4),
            EndPoint = new SKPoint(20, 20),
            StrokeColor = "#00FF00",
            StrokeWidth = 2
        };
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96), originalAnnotation);

        string candidatePath = aliasKind switch
        {
            "direct" => ftifPath,
            "symlink" => CreateFileSymlink(Path.Combine(_folder, "self-link.ftif"), ftifPath),
            "dir-symlink" => Path.Combine(CreateDirSymlink(Path.Combine(_folder, "alias-dir"), realDir), "self.ftif"),
            "hardlink" => CreateHardLink(Path.Combine(_folder, "self-hardlink.ftif"), ftifPath),
            _ => throw new ArgumentOutOfRangeException(nameof(aliasKind))
        };

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            var capture = window.Workspace.CreateSessionDocumentCapture(session, () => true, _ => Task.FromResult(true), serializer, limits);
            var gate = new DocumentOperationGate();
            var save = new SaveService(gate, session, new StubSaveDialogs(), capture, codec, serializer, limits, "0.9.0-test");
            var service = new SourceReplacementService(
                gate,
                window.Workspace.CreateSourceReplacementTarget(session, p =>
                {
                    protectedPaths.Add(Path.GetFullPath(p));
                    session.SetProtectedPaths(protectedPaths.ToArray());
                }),
                new StubReplaceDialogs(candidatePath, null),
                codec,
                serializer,
                limits);

            var oldSource = window.Workspace.EditorCore.CurrentSource;
            long oldRevision = window.Workspace.EditorCore.Revision;
            int oldUndo = window.Workspace.EditorCore.UndoCount;

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_SameAsTarget, failed.UserMessage);

            Assert.Empty(protectedPaths);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(oldRevision, window.Workspace.EditorCore.Revision);
            Assert.Equal(oldUndo, window.Workspace.EditorCore.UndoCount);
            Assert.Equal([originalAnnotation.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());

            // In-place save still works normally after the rejected self-replacement.
            window.Workspace.EditorCore.AddAnnotation(new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(22, 22),
                EndPoint = new SKPoint(35, 35)
            });
            var saveOutcome = await save.SaveAsync(new SaveRequest(session.Active!.Id, SaveIntent.Save), CancellationToken.None);
            Assert.IsType<SaveOutcome.Committed>(saveOutcome);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingProjectWhenIdentityIsUnknownIsRejectedWithoutDecodingOrPollutingState()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "target-unknown.ftif");
        string candidatePath = Path.Combine(_folder, "other.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(candidatePath, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            int decodeCalls = 0;
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(candidatePath, null),
                codec,
                importer,
                (_, _) =>
                {
                    decodeCalls++;
                    throw new InvalidOperationException("should not decode when identity is unknown");
                },
                (_, _) => FileIdentityMatch.Unknown);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_IdentityUnknown, failed.UserMessage);
            Assert.Equal(0, decodeCalls);
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingProjectTransientAliasPointsToTargetDuringDecodeRejectedAsSameAsTarget()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "target-toctou.ftif");
        string candidatePath = Path.Combine(_folder, "other-toctou.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(candidatePath, 40, 40, SKColors.Blue, 96);

        var targetId = FileObjectId.Read(ftifPath);
        Assert.NotNull(targetId);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            long oldRevision = window.Workspace.EditorCore.Revision;

            using var blueBitmap = new SKBitmap(40, 40, SKColorType.Bgra8888, SKAlphaType.Opaque);
            blueBitmap.Erase(SKColors.Blue);
            var bluePixels = PixelBridge.FromBitmap(blueBitmap, PixelLayout.Rgb24);

            // Simulate an alias that briefly pointed to target.ftif during decode and reverted before post-decode path check.
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(candidatePath, null),
                codec,
                importer,
                limits,
                (path, _) => Task.FromResult(new SourceReplacementService.HandleDecodedImage(
                    new DecodedReplacementImage(
                        path,
                        bluePixels,
                        new Dpi(96, 96),
                        new FileStamp(100, DateTime.UtcNow)),
                    targetId)));

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_SameAsTarget, failed.UserMessage);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(oldRevision, window.Workspace.EditorCore.Revision);
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingProjectSourceIdentityChangesDuringDecodeRejectedAsSourceFileChanged()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "target-changed.ftif");
        string firstCandidate = Path.Combine(_folder, "candidate-a.png");
        string secondCandidate = Path.Combine(_folder, "candidate-b.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(firstCandidate, 40, 40, SKColors.Blue, 96);
        WritePngWithDpi(secondCandidate, 40, 40, SKColors.Green, 96);

        var firstId = FileObjectId.Read(firstCandidate);
        var secondId = FileObjectId.Read(secondCandidate);
        Assert.NotNull(firstId);
        Assert.NotNull(secondId);
        Assert.NotEqual(firstId, secondId);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            var oldSource = window.Workspace.EditorCore.CurrentSource;

            using var blueBitmap = new SKBitmap(40, 40, SKColorType.Bgra8888, SKAlphaType.Opaque);
            blueBitmap.Erase(SKColors.Blue);
            var bluePixels = PixelBridge.FromBitmap(blueBitmap, PixelLayout.Rgb24);

            // Decode read file A, while candidate path now resolves to file B.
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(secondCandidate, null),
                codec,
                importer,
                limits,
                (path, _) => Task.FromResult(new SourceReplacementService.HandleDecodedImage(
                    new DecodedReplacementImage(
                        path,
                        bluePixels,
                        new Dpi(96, 96),
                        new FileStamp(100, DateTime.UtcNow)),
                    firstId)));

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_SourceFileChanged, failed.UserMessage);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SaveAsSymlinkSourceRetargetedAfterReplacementStillProtectsOriginalFileByObjectId()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "project-symlink-retarget.ftif");
        string fileB = Path.Combine(_folder, "source-b.png");
        string fileC = Path.Combine(_folder, "source-c.png");
        string aliasPath = Path.Combine(_folder, "alias-source.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(fileB, 40, 40, SKColors.Blue, 96);
        WritePngWithDpi(fileC, 40, 40, SKColors.Green, 96);
        File.CreateSymbolicLink(aliasPath, fileB);
        byte[] originalBBytes = await File.ReadAllBytesAsync(fileB);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            var protectedIds = new HashSet<FileObjectId>();
            var gate = new DocumentOperationGate();
            var capture = window.Workspace.CreateSessionDocumentCapture(session, () => true, _ => Task.FromResult(true), serializer, limits);
            var dialogs = new StubSaveDialogs();
            var save = new SaveService(gate, session, dialogs, capture, codec, serializer, limits, "0.9.0-test")
            {
                ProtectedSourceIdsProvider = () => protectedIds.ToArray()
            };
            var service = new SourceReplacementService(
                gate,
                window.Workspace.CreateSourceReplacementTarget(
                    session,
                    onSourceIdentityUsed: (path, fileId) =>
                    {
                        protectedPaths.Add(Path.GetFullPath(path));
                        session.SetProtectedPaths(protectedPaths.ToArray());
                        if (fileId is { } id)
                            protectedIds.Add(id);
                    }),
                new StubReplaceDialogs(aliasPath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Contains(FileObjectId.Read(fileB)!.Value, protectedIds);

            // Retarget alias from B -> C after replacement completed.
            File.Delete(aliasPath);
            File.CreateSymbolicLink(aliasPath, fileC);

            // Attempting SaveAs directly over B.png MUST still be blocked by its recorded FileObjectId.
            dialogs.NextTarget = new SaveTarget(fileB, SaveFormat.Png);
            var saveOutcome = await save.SaveAsync(new SaveRequest(session.Active!.Id, SaveIntent.SaveAs), CancellationToken.None);
            Assert.IsType<SaveOutcome.Cancelled>(saveOutcome);
            Assert.Contains(Path.GetFullPath(fileB), dialogs.ProtectedPaths);
            Assert.Equal(originalBBytes, await File.ReadAllBytesAsync(fileB));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PrecheckImageWithIdentitySameLengthAndTimestampReplacementRejectedByFileObjectId()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "target-same-stamp.ftif");
        string activeSource = Path.Combine(_folder, "picked.png");
        string swapSource = Path.Combine(_folder, "swap.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(activeSource, 40, 40, SKColors.Blue, 96);
        WritePngWithDpi(swapSource, 40, 40, SKColors.Green, 96);

        // Force exact same length and LastWriteTimeUtc.
        byte[] bytesB = await File.ReadAllBytesAsync(activeSource);
        byte[] bytesC = await File.ReadAllBytesAsync(swapSource);
        int targetLen = Math.Max(bytesB.Length, bytesC.Length) + 16;
        if (bytesB.Length < targetLen)
            Array.Resize(ref bytesB, targetLen);
        if (bytesC.Length < targetLen)
            Array.Resize(ref bytesC, targetLen);
        var sharedTime = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        await File.WriteAllBytesAsync(activeSource, bytesB);
        await File.WriteAllBytesAsync(swapSource, bytesC);
        File.SetLastWriteTimeUtc(activeSource, sharedTime);
        File.SetLastWriteTimeUtc(swapSource, sharedTime);

        var (precheckStamp, precheckId, precheckError) = await SourceReplacementService.PrecheckImageWithIdentityAsync(
            codec, serializer, limits, activeSource, CancellationToken.None);
        Assert.Null(precheckError);
        Assert.NotNull(precheckStamp);
        Assert.NotNull(precheckId);

        // Replace picked.png with swap.png (new inode, identical length and LastWriteTimeUtc).
        File.Move(swapSource, activeSource, overwrite: true);
        File.SetLastWriteTimeUtc(activeSource, sharedTime);
        Assert.Equal(precheckStamp!.Value, new FileStamp(new FileInfo(activeSource).Length, File.GetLastWriteTimeUtc(activeSource)));
        Assert.NotEqual(precheckId!.Value, FileObjectId.Read(activeSource)!.Value);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(activeSource, null),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(activeSource, precheckStamp, precheckId, CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_SourceFileChanged, failed.UserMessage);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void EditorCoreReplaceSourceValidateBeforeCommitFailsAfterPreparationLeavesStateUntouched()
    {
        using var core = new Lv6.Remark.Core.Editor.EditorCore();
        int oldDisposed = 0;
        using var oldBitmap = new SKBitmap(40, 40, SKColorType.Bgra8888, SKAlphaType.Opaque);
        oldBitmap.Erase(SKColors.Red);
        core.LoadSource(Lv6.Remark.Core.Editor.DocumentSource.Create(oldBitmap.Copy(), null, new Dpi(96, 96), null, "/tmp/old.ftif", () => oldDisposed++));

        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(2, 2),
            EndPoint = new SKPoint(20, 20)
        };
        core.AddAnnotation(rect);
        var oldSource = core.CurrentSource;
        long oldRevision = core.Revision;
        int oldUndoCount = core.UndoCount;

        using var newBitmap = new SKBitmap(64, 48, SKColorType.Bgra8888, SKAlphaType.Opaque);
        newBitmap.Erase(SKColors.Blue);
        using var newLease = Lv6.Remark.Core.Editor.DocumentSource.Create(newBitmap.Copy(), null, new Dpi(96, 96), null, "/tmp/new.png");
        bool effectPrepared = false;
        var blur = new BlurAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(4, 4),
            EndPoint = new SKPoint(20, 20),
            Amount = 4
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            core.ReplaceSource(
                newLease,
                [blur],
                oldRevision,
                effectPreparer: (effect, src) =>
                {
                    effectPrepared = true;
                    return effect.PrepareEffect(src);
                },
                validateBeforeCommit: () =>
                {
                    Assert.True(effectPrepared);
                    return Strings.ReplaceSource_SourceFileChanged;
                }));

        Assert.Equal(Strings.ReplaceSource_SourceFileChanged, ex.Message);
        Assert.True(effectPrepared);
        Assert.Equal(0, oldDisposed);
        Assert.Same(oldSource, core.CurrentSource);
        Assert.Equal(oldRevision, core.Revision);
        Assert.Equal(oldUndoCount, core.UndoCount);
        Assert.Equal([rect.Id], core.Annotations.Select(a => a.Id).ToArray());
    }

    // T7: Real SourceReplacementService -> EditorCore.ReplaceSource flow where the same file (same FileObjectId)
    // is modified in place during effect preparation (Stamp changes) must abort before commit.
    [AvaloniaFact]
    public async Task T7RealSourceReplacementSameFileModifiedInPlaceDuringEffectPrepareAbortsCleanly()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "t7-target.ftif");
        string sourcePath = Path.Combine(_folder, "t7-source.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(sourcePath, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            window.Workspace.InstallDocument(window.Model, loaded);
            var blur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(4, 4),
                EndPoint = new SKPoint(24, 24),
                Amount = 4
            };
            window.Workspace.EditorCore.AddAnnotation(blur);
            long revBefore = window.Workspace.EditorCore.Revision;
            int undoBefore = window.Workspace.EditorCore.UndoCount;
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);

            bool mutated = false;
            window.Workspace.EditorCore.EffectPreparerForTest = (effect, src) =>
            {
                if (!mutated)
                {
                    mutated = true;
                    var currentTime = File.GetLastWriteTimeUtc(sourcePath);
                    File.SetLastWriteTimeUtc(sourcePath, currentTime.AddSeconds(5));
                }
                return effect.PrepareEffect(src);
            };

            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, revBefore, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(sourcePath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.True(mutated);
            Assert.Equal(Strings.ReplaceSource_SourceFileChanged, failed.UserMessage);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(revBefore, window.Workspace.EditorCore.Revision);
            Assert.Equal(undoBefore, window.Workspace.EditorCore.UndoCount);
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Workspace.EditorCore.EffectPreparerForTest = null;
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MemoryBudgetExceededBeforeBitmapAllocationLeavesDocumentUntouched()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "budget-target.ftif");
        string sourcePath = Path.Combine(_folder, "budget-source.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(sourcePath, 40, 40, SKColors.Blue, 96);

        // Verify estimate matches DocumentSource.EstimatedBytes for RGB24 and RGBA32,
        // and verify two 8000x6000 RGB24 sources exceed the default 512 MiB retained budget.
        using (var probeBmp = new SKBitmap(40, 40, SKColorType.Bgra8888, SKAlphaType.Opaque))
        {
            probeBmp.Erase(SKColors.Red);
            var rgbPixels = PixelBridge.FromBitmap(probeBmp, PixelLayout.Rgb24);
            var rgbaPixels = PixelBridge.FromBitmap(probeBmp, PixelLayout.Rgba32Straight);
            using var rgbLease = DocumentSource.Create(probeBmp.Copy(), rgbPixels, new Dpi(96, 96), null);
            using var rgbaLease = DocumentSource.Create(probeBmp.Copy(), rgbaPixels, new Dpi(96, 96), null);
            Assert.Equal(rgbLease.Source.EstimatedBytes, SourceReplacementService.EstimateCandidateSourceBytes(rgbPixels));
            Assert.Equal(rgbaLease.Source.EstimatedBytes, SourceReplacementService.EstimateCandidateSourceBytes(rgbaPixels));
        }
        long single8kRgb = SourceReplacementService.EstimateCandidateSourceBytes(8000, 6000, 8000 * 3);
        Assert.Equal(336_000_000L, single8kRgb);
        Assert.True(single8kRgb * 2 > EditorHistory.DefaultMaxRetainedSourceBytes);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(2, 2),
                EndPoint = new SKPoint(20, 20)
            };
            window.Workspace.EditorCore.AddAnnotation(rect);
            long revBefore = window.Workspace.EditorCore.Revision;
            int undoBefore = window.Workspace.EditorCore.UndoCount;
            var oldSource = window.Workspace.EditorCore.CurrentSource!;
            // 40x40 RGB24 is 11,200 B; two copies require 22,400 B > 20,000 B.
            const long smallBudget = 20_000;
            Assert.True(oldSource.EstimatedBytes * 2 > smallBudget);
            window.Workspace.EditorCore.MaxRetainedSourceBytes = smallBudget;

            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            int bitmapAllocations = 0;
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(sourcePath, null),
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

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_MemoryBudgetExceeded, failed.UserMessage);
            Assert.Equal(0, bitmapAllocations);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(revBefore, window.Workspace.EditorCore.Revision);
            Assert.Equal(undoBefore, window.Workspace.EditorCore.UndoCount);
            Assert.Equal([rect.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MemoryBudgetPrecheckPassFallsBackToEditorCoreExactBudgetCheck()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string ftifPath = Path.Combine(_folder, "budget-fallback-target.ftif");
        string sourcePath = Path.Combine(_folder, "budget-fallback-source.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(sourcePath, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var oldSource = window.Workspace.EditorCore.CurrentSource!;
            long revBefore = window.Workspace.EditorCore.Revision;
            int undoBefore = window.Workspace.EditorCore.UndoCount;
            // Lower only EditorCore's exact budget so the service precheck passes and EditorCore stays the final authority.
            window.Workspace.EditorCore.MaxRetainedSourceBytes = 20_000;

            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            int bitmapAllocations = 0;
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sourcePath, null),
                codec,
                importer,
                limits,
                decodeImageOverride: null,
                createBitmapOverride: (pixels, ct) =>
                {
                    bitmapAllocations++;
                    return PixelBridge.ToBitmap(pixels, ct);
                });

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_MemoryBudgetExceeded, failed.UserMessage);
            Assert.Equal(1, bitmapAllocations);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(revBefore, window.Workspace.EditorCore.Revision);
            Assert.Equal(undoBefore, window.Workspace.EditorCore.UndoCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FtifReplacementSourceUsesReadCompositeWithoutFullReadAndPreservesDpiAndIdentity()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string targetPath = Path.Combine(_folder, "ftif-target.ftif");
        string sourceFtifPath = Path.Combine(_folder, "ftif-source-144dpi.ftif");
        WriteFtifProject(codec, serializer, limits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(
            codec,
            serializer,
            limits,
            sourceFtifPath,
            40,
            40,
            SKColors.Green,
            new Dpi(144, 144),
            new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10) });
        FileObjectId expectedSourceId = FileObjectId.Read(sourceFtifPath)!.Value;

        // Real FtifCodec path: uses CompositeExporter.ReadComposite (FtifReader.ReadComposite) and keeps DPI + FileObjectId.
        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedIds = new HashSet<FileObjectId>();
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(
                    session,
                    onSourceIdentityUsed: (_, fileId) =>
                    {
                        if (fileId is { } id)
                            protectedIds.Add(id);
                    }),
                new StubReplaceDialogs(sourceFtifPath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Empty(window.Workspace.EditorCore.Annotations);
            Assert.Equal(new SKColor(0, 128, 0), window.Workspace.EditorCore.SourceImage!.GetPixel(20, 20));
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.X));
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.Y));
            Assert.Contains(expectedSourceId, protectedIds);
        }
        finally
        {
            window.Close();
        }

        // Legacy Spy IFtifCodec (implements only ReadComposite without out Dpi):
        // confirms codec.Read is never called, ReadComposite is called exactly once, and default 96 DPI applies.
        var spy = new SpyFtifCodec(codec);
        var spyLoaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var spyWindow = new EditorWindow();
        try
        {
            spyWindow.Show();
            long rev = spyWindow.Workspace.InstallDocument(spyWindow.Model, spyLoaded);
            var session = new TestSaveSession(targetPath, isFtifProject: true, spyLoaded.OpeningStamp, rev, spyWindow.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                spyWindow.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sourceFtifPath, null),
                spy,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Equal(1, spy.ProbeCalls);
            Assert.Equal(0, spy.ReadCalls);
            Assert.Equal(1, spy.ReadCompositeCalls);
            Assert.Equal(96, Math.Round(spyWindow.Workspace.EditorCore.CurrentSource!.Dpi.X));
            Assert.Equal(96, Math.Round(spyWindow.Workspace.EditorCore.CurrentSource!.Dpi.Y));
            Assert.Empty(spyWindow.Workspace.EditorCore.Annotations);
            Assert.Equal(new SKColor(0, 128, 0), spyWindow.Workspace.EditorCore.SourceImage!.GetPixel(20, 20));
        }
        finally
        {
            spyWindow.Close();
        }
    }

    [AvaloniaFact]
    public async Task FtifReplacementSourceCustomCodecWithDpiPreservesDpiWithoutCallingFullRead()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string targetPath = Path.Combine(_folder, "ftif-dpi-spy-target.ftif");
        string sourceFtifPath = Path.Combine(_folder, "ftif-dpi-spy-source.ftif");
        WriteFtifProject(codec, serializer, limits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(codec, serializer, limits, sourceFtifPath, 40, 40, SKColors.Green, new Dpi(144, 144));

        var dpiSpy = new DpiSpyFtifCodec(codec);
        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sourceFtifPath, null),
                dpiSpy,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Equal(1, dpiSpy.ProbeCalls);
            Assert.Equal(0, dpiSpy.ReadCalls);
            Assert.Equal(1, dpiSpy.ReadCompositeWithDpiCalls);
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.X));
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.Y));
            Assert.Equal(new SKColor(0, 128, 0), window.Workspace.EditorCore.SourceImage!.GetPixel(20, 20));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task FtifReplacementSourceEnforcesCodecLimitsInsteadOfServiceLimits()
    {
        var writerLimits = new FtifLimits();
        var writerCodec = new FtifCodec(writerLimits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(writerCodec, serializer, writerLimits);

        string targetPath = Path.Combine(_folder, "ftif-limit-target.ftif");
        string sourceFtifPath = Path.Combine(_folder, "ftif-limit-source.ftif");
        WriteFtifProject(writerCodec, serializer, writerLimits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(writerCodec, serializer, writerLimits, sourceFtifPath, 64, 64, SKColors.Green, new Dpi(144, 144));

        // Codec allows at most 1000 pixels (64x64 = 4096 must be rejected), while service passes a generous limit.
        var strictCodec = new FtifCodec(new FtifLimits(MaxPixels: 1000));
        var generousServiceLimits = new FtifLimits(MaxPixels: 100_000);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(sourceFtifPath, null),
                strictCodec,
                serializer,
                generousServiceLimits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_FtifCompositeUnavailable, failed.UserMessage);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void FtifReplacementSourceRealCodecDoesNotReadBaseTraceOrThumbnailByteRanges()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();

        string sourceFtifPath = Path.Combine(_folder, "ftif-range-track.ftif");
        WriteFtifWithDistinctBaseAndComposite(
            codec,
            serializer,
            limits,
            sourceFtifPath,
            64,
            64,
            SKColors.Blue,
            SKColors.Green,
            new Dpi(144, 144),
            new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(30, 30) });

        byte[] raw = File.ReadAllBytes(sourceFtifPath);
        var layout = ParseFtifByteRanges(raw);
        Assert.NotEmpty(layout.CompositeRanges);
        Assert.NotEmpty(layout.ForbiddenRanges);

        using var tracking = new TrackingReadStream(new MemoryStream(raw, writable: false));
        var (composite, dpi) = SourceReplacementService.ReadFtifCompositeFromStream(codec, tracking, CancellationToken.None);

        Assert.Equal(64, composite.Width);
        Assert.Equal(64, composite.Height);
        Assert.Equal(144, Math.Round(dpi.X));
        Assert.Equal(144, Math.Round(dpi.Y));
        var row = composite.GetRow(10);
        Assert.Equal(0, row[0]);
        Assert.Equal(128, row[1]);
        Assert.Equal(0, row[2]);

        // Confirm the tracker saw reads of the composite strips.
        Assert.Contains(layout.CompositeRanges, range => tracking.Overlaps(range.Start, range.End));
        // Confirm base IFD/strips, trace payload, and thumbnail IFD/strips were NEVER read.
        foreach (var (name, start, end) in layout.ForbiddenRanges)
        {
            Assert.False(
                tracking.Overlaps(start, end),
                $"Expected real FtifCodec composite-only read to skip {name} [{start}, {end}), but reads overlapped it.");
        }
    }

    [Fact]
    public void FtifReplacementSourceDirectReadIoFailurePreservesUnderlyingMessage()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();

        string sourceFtifPath = Path.Combine(_folder, "ftif-direct-io-fail.ftif");
        WriteFtifProject(codec, serializer, limits, sourceFtifPath, 64, 64, SKColors.Green, new Dpi(144, 144));
        byte[] raw = File.ReadAllBytes(sourceFtifPath);
        var layout = ParseFtifByteRanges(raw);
        var compStrip = layout.CompositeRanges[0];

        using var tracking = new TrackingReadStream(
            new MemoryStream(raw, writable: false),
            shouldFailRead: (start, end) => start < compStrip.End && end > compStrip.Start,
            failureMessage: "simulated direct io failure");

        var ex = Assert.Throws<FtifException>(() =>
            SourceReplacementService.ReadFtifCompositeFromStream(codec, tracking, CancellationToken.None));
        Assert.Equal(FtifError.IoFailure, ex.Code);
        Assert.NotEqual(Strings.ReplaceSource_FtifCompositeUnavailable, ex.Message);
        Assert.Contains("simulated direct io failure", ex.InnerException!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FtifReplacementSourceManifestRecoveryIoFailureMapsToCompositeUnavailable()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();

        string sourceFtifPath = Path.Combine(_folder, "ftif-recovery-io-fail.ftif");
        WriteFtifProject(codec, serializer, limits, sourceFtifPath, 64, 64, SKColors.Green, new Dpi(144, 144));
        byte[] raw = File.ReadAllBytes(sourceFtifPath);
        var layout = ParseFtifByteRanges(raw);
        var compStrip = layout.CompositeRanges[0];
        MutateFtif(raw, "invalid-manifest");

        // First pass (ReadVerifiedComposite) rejects the broken manifest before touching the composite strip.
        // Second pass (ReadComposite) recovers from the broken manifest and hits this I/O error reading the strip.
        using var tracking = new TrackingReadStream(
            new MemoryStream(raw, writable: false),
            shouldFailRead: (start, end) => start < compStrip.End && end > compStrip.Start,
            failureMessage: "simulated recovery io failure");

        var ex = Assert.Throws<InvalidDataException>(() =>
            SourceReplacementService.ReadFtifCompositeFromStream(codec, tracking, CancellationToken.None));
        Assert.Equal(Strings.ReplaceSource_FtifCompositeUnavailable, ex.Message);
        var inner = Assert.IsType<FtifException>(ex.InnerException);
        Assert.Equal(FtifError.IoFailure, inner.Code);
        Assert.Contains("simulated recovery io failure", inner.InnerException!.Message, StringComparison.Ordinal);
    }

    [AvaloniaTheory]
    [InlineData("invalid-manifest")]
    [InlineData("invalid-base")]
    public async Task FtifReplacementSourceRecoversCompositeAndPreservesDpiWhenNonFatalComponentCorrupted(string mutation)
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string targetPath = Path.Combine(_folder, $"ftif-recover-target-{mutation}.ftif");
        string sourceFtifPath = Path.Combine(_folder, $"ftif-recover-source-{mutation}.ftif");
        WriteFtifProject(codec, serializer, limits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(codec, serializer, limits, sourceFtifPath, 40, 40, SKColors.Green, new Dpi(144, 144));

        byte[] raw = await File.ReadAllBytesAsync(sourceFtifPath);
        MutateFtif(raw, mutation);
        await File.WriteAllBytesAsync(sourceFtifPath, raw);
        FileObjectId expectedSourceId = FileObjectId.Read(sourceFtifPath)!.Value;

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedIds = new HashSet<FileObjectId>();
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(
                    session,
                    onSourceIdentityUsed: (_, fileId) =>
                    {
                        if (fileId is { } id)
                            protectedIds.Add(id);
                    }),
                new StubReplaceDialogs(sourceFtifPath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Equal(new SKColor(0, 128, 0), window.Workspace.EditorCore.SourceImage!.GetPixel(20, 20));
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.X));
            Assert.Equal(144, Math.Round(window.Workspace.EditorCore.CurrentSource!.Dpi.Y));
            Assert.Contains(expectedSourceId, protectedIds);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("invalid-composite")]
    [InlineData("composite-hash-mismatch")]
    public async Task FtifReplacementSourceWithUnavailableCompositeFailsWithoutChangingDocument(string mutation)
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);

        string targetPath = Path.Combine(_folder, $"ftif-bad-target-{mutation}.ftif");
        string sourceFtifPath = Path.Combine(_folder, $"ftif-bad-source-{mutation}.ftif");
        WriteFtifProject(codec, serializer, limits, targetPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WriteFtifProject(codec, serializer, limits, sourceFtifPath, 40, 40, SKColors.Green, new Dpi(144, 144));

        if (mutation == "composite-hash-mismatch")
        {
            // Write a project where base and composite differ, then point IFD0 strip tags to SubIFD0.
            WriteFtifWithDistinctBaseAndComposite(codec, serializer, limits, sourceFtifPath, 40, 40, SKColors.Blue, SKColors.Green, new Dpi(144, 144));
        }

        byte[] raw = await File.ReadAllBytesAsync(sourceFtifPath);
        MutateFtif(raw, mutation);
        await File.WriteAllBytesAsync(sourceFtifPath, raw);

        var loaded = (ImportedDocument)await importer.OpenAsync(new ImportRequest(targetPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var rect = new RectangleAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(3, 3),
                EndPoint = new SKPoint(15, 15)
            };
            window.Workspace.EditorCore.AddAnnotation(rect);
            long revBefore = window.Workspace.EditorCore.Revision;
            int undoBefore = window.Workspace.EditorCore.UndoCount;
            var oldSource = window.Workspace.EditorCore.CurrentSource;
            var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);

            var session = new TestSaveSession(targetPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session, p => protectedPaths.Add(Path.GetFullPath(p))),
                new StubReplaceDialogs(sourceFtifPath, null),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);
            var failed = Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(Strings.ReplaceSource_FtifCompositeUnavailable, failed.UserMessage);
            Assert.Same(oldSource, window.Workspace.EditorCore.CurrentSource);
            Assert.Equal(revBefore, window.Workspace.EditorCore.Revision);
            Assert.Equal(undoBefore, window.Workspace.EditorCore.UndoCount);
            Assert.Equal([rect.Id], window.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray());
            Assert.Empty(protectedPaths);
        }
        finally
        {
            window.Close();
        }
    }

    private static void WriteFtifWithDistinctBaseAndComposite(
        FtifCodec codec,
        TraceSerializer serializer,
        FtifLimits limits,
        string path,
        int width,
        int height,
        SKColor baseColor,
        SKColor compositeColor,
        Dpi dpi,
        params Annotation[] annotations)
    {
        using var baseBitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        baseBitmap.Erase(baseColor);
        using var compBitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        compBitmap.Erase(compositeColor);
        var basePixels = PixelBridge.FromBitmap(baseBitmap, PixelLayout.Rgb24);
        var compPixels = PixelBridge.FromBitmap(compBitmap, PixelLayout.Rgb24);
        var thumb = PixelBridge.OnWhite(PixelBridge.Resize(compPixels, 256, CancellationToken.None), CancellationToken.None);
        var header = new TraceHeader(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new TraceSource(Path.GetFileName(path), "RGB24"),
            new TraceCanvas(width, height));
        byte[] trace = serializer.Serialize(new AnnotationTrace(header, annotations), limits);
        using var stream = File.Create(path);
        codec.Write(stream, new FtifDocument(compPixels, basePixels, thumb, trace, dpi, "0.9.0-test"), CancellationToken.None);
    }

    private static void MutateFtif(byte[] bytes, string mutation)
    {
        int parent = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        int subOffsetsEntry = FindTiffTag(bytes, parent, 330);
        int baseIfd = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(subOffsetsEntry + 8))));

        switch (mutation)
        {
            case "invalid-manifest":
                int manifestEntry = FindTiffTag(bytes, parent, 65003);
                int manifestOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(manifestEntry + 8));
                bytes[manifestOffset] = (byte)'!';
                break;
            case "invalid-base":
                int baseStripEntry = FindTiffTag(bytes, baseIfd, 273);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(baseStripEntry + 8), 1);
                break;
            case "invalid-composite":
                int compStripEntry = FindTiffTag(bytes, parent, 273);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(compStripEntry + 8), 1);
                break;
            case "composite-hash-mismatch":
                foreach (ushort tag in new ushort[] { 273, 279 })
                {
                    int sourceField = FindTiffTag(bytes, baseIfd, tag);
                    int targetField = FindTiffTag(bytes, parent, tag);
                    bytes.AsSpan(sourceField + 2, 10).CopyTo(bytes.AsSpan(targetField + 2));
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static int FindTiffTag(byte[] bytes, int ifdOffset, ushort targetTag)
    {
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifdOffset));
        for (int i = 0; i < count; i++)
        {
            int entry = ifdOffset + 2 + i * 12;
            if (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(entry)) == targetTag)
                return entry;
        }
        throw new InvalidOperationException($"TIFF tag {targetTag} not found at IFD {ifdOffset}.");
    }

    private static (List<(long Start, long End)> CompositeRanges, List<(string Name, long Start, long End)> ForbiddenRanges) ParseFtifByteRanges(byte[] bytes)
    {
        int parent = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
        var compositeRanges = ReadStripRanges(bytes, parent);

        var forbiddenRanges = new List<(string Name, long Start, long End)>();
        int traceEntry = FindTiffTag(bytes, parent, 65002);
        uint traceCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(traceEntry + 4));
        uint traceOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(traceEntry + 8));
        if (traceCount > 4)
            forbiddenRanges.Add(("trace", traceOffset, traceOffset + traceCount));

        int subOffsetsEntry = FindTiffTag(bytes, parent, 330);
        uint subCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(subOffsetsEntry + 4));
        int subTableOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(subOffsetsEntry + 8));
        Assert.Equal(2u, subCount);

        int baseIfd = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(subTableOffset));
        int thumbIfd = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(subTableOffset + 4));

        AddIfdAndStripRanges(bytes, baseIfd, "base", forbiddenRanges);
        AddIfdAndStripRanges(bytes, thumbIfd, "thumbnail", forbiddenRanges);

        return (compositeRanges, forbiddenRanges);
    }

    private static void AddIfdAndStripRanges(
        byte[] bytes,
        int ifdOffset,
        string label,
        List<(string Name, long Start, long End)> target)
    {
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ifdOffset));
        target.Add(($"{label}-ifd", ifdOffset, ifdOffset + 2 + count * 12 + 4));
        foreach (var (start, end) in ReadStripRanges(bytes, ifdOffset))
            target.Add(($"{label}-strip", start, end));
    }

    private static List<(long Start, long End)> ReadStripRanges(byte[] bytes, int ifdOffset)
    {
        int offsetsEntry = FindTiffTag(bytes, ifdOffset, 273);
        int countsEntry = FindTiffTag(bytes, ifdOffset, 279);
        uint stripCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offsetsEntry + 4));
        var ranges = new List<(long Start, long End)>((int)stripCount);
        for (int i = 0; i < stripCount; i++)
        {
            uint offset = stripCount == 1
                ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offsetsEntry + 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offsetsEntry + 8)) + i * 4));
            uint length = stripCount == 1
                ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(countsEntry + 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(countsEntry + 8)) + i * 4));
            ranges.Add((offset, offset + length));
        }

        return ranges;
    }

    private sealed class TrackingReadStream(
        Stream inner,
        Func<long, long, bool>? shouldFailRead = null,
        string? failureMessage = null) : Stream
    {
        private readonly List<(long Start, long End)> _reads = [];

        public bool Overlaps(long start, long end)
        {
            foreach (var (readStart, readEnd) in _reads)
            {
                if (readStart < end && readEnd > start)
                    return true;
            }
            return false;
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long start = inner.Position;
            long requestedEnd = start + buffer.Length;
            if (shouldFailRead?.Invoke(start, requestedEnd) == true)
                throw new IOException(failureMessage ?? "simulated io failure");

            int read = inner.Read(buffer);
            if (read > 0)
                _reads.Add((start, start + read));
            return read;
        }

        public override int ReadByte()
        {
            Span<byte> single = stackalloc byte[1];
            return Read(single) == 1 ? single[0] : -1;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DpiSpyFtifCodec(IFtifCodec inner) : IFtifCodec
    {
        public int ProbeCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public int ReadCompositeWithDpiCalls { get; private set; }

        public TiffKind Probe(Stream input)
        {
            ProbeCalls++;
            return inner.Probe(input);
        }

        public FtifReadResult Read(Stream input, CancellationToken ct)
        {
            ReadCalls++;
            return inner.Read(input, ct);
        }

        public ReadOnlyMemory<byte> TryReadTrace(Stream input, CancellationToken ct) =>
            inner.TryReadTrace(input, ct);

        public PixelBuffer ReadComposite(Stream input, CancellationToken ct) =>
            inner.ReadComposite(input, ct);

        public PixelBuffer ReadComposite(Stream input, out Dpi dpi, CancellationToken ct)
        {
            ReadCompositeWithDpiCalls++;
            return inner.ReadComposite(input, out dpi, ct);
        }

        public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct) =>
            inner.TryReadThumbnail(input, ct);

        public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct) =>
            inner.ReadFirstPage(input, out dpi, ct);

        public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) =>
            inner.Write(output, document, ct);

        public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) =>
            inner.ExpectedManifest(document, ct);

        public Manifest Verify(Stream input, CancellationToken ct) =>
            inner.Verify(input, ct);

        public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) =>
            inner.WriteFlat(output, composite, dpi, ct);
    }

    private sealed class SpyFtifCodec(IFtifCodec inner) : IFtifCodec
    {
        public int ProbeCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public int ReadCompositeCalls { get; private set; }

        public TiffKind Probe(Stream input)
        {
            ProbeCalls++;
            return inner.Probe(input);
        }

        public FtifReadResult Read(Stream input, CancellationToken ct)
        {
            ReadCalls++;
            return inner.Read(input, ct);
        }

        public ReadOnlyMemory<byte> TryReadTrace(Stream input, CancellationToken ct) =>
            inner.TryReadTrace(input, ct);

        public PixelBuffer ReadComposite(Stream input, CancellationToken ct)
        {
            ReadCompositeCalls++;
            return inner.ReadComposite(input, ct);
        }

        public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct) =>
            inner.TryReadThumbnail(input, ct);

        public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct) =>
            inner.ReadFirstPage(input, out dpi, ct);

        public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) =>
            inner.Write(output, document, ct);

        public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) =>
            inner.ExpectedManifest(document, ct);

        public Manifest Verify(Stream input, CancellationToken ct) =>
            inner.Verify(input, ct);

        public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct) =>
            inner.WriteFlat(output, composite, dpi, ct);
    }

    private static string CreateHardLink(string linkPath, string targetPath)
    {
        int rc = link(targetPath, linkPath);
        if (rc != 0)
            throw new IOException($"link failed with errno {Marshal.GetLastPInvokeError()}");
        return linkPath;
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int link(string oldPath, string newPath);

    private static string CreateFileSymlink(string linkPath, string targetPath)
    {
        File.CreateSymbolicLink(linkPath, targetPath);
        return linkPath;
    }

    private static string CreateDirSymlink(string linkPath, string targetPath)
    {
        Directory.CreateSymbolicLink(linkPath, targetPath);
        return linkPath;
    }

    private static void WritePngWithDpi(string path, int width, int height, SKColor color, double dpi)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        byte[] png = data.ToArray();
        byte[] withPhys = InjectPngPhysChunk(png, dpi);
        File.WriteAllBytes(path, withPhys);
    }

    private static byte[] InjectPngPhysChunk(byte[] png, double dpi)
    {
        uint ppm = (uint)Math.Round(dpi / 0.0254);
        using var ms = new MemoryStream();
        // Signature + IHDR (8 + 25 = 33 bytes).
        ms.Write(png, 0, 33);
        byte[] type = "pHYs"u8.ToArray();
        byte[] body = new byte[9];
        body[0] = (byte)(ppm >> 24);
        body[1] = (byte)(ppm >> 16);
        body[2] = (byte)(ppm >> 8);
        body[3] = (byte)ppm;
        body[4] = (byte)(ppm >> 24);
        body[5] = (byte)(ppm >> 16);
        body[6] = (byte)(ppm >> 8);
        body[7] = (byte)ppm;
        body[8] = 1; // meters
        byte[] lengthBytes = [0, 0, 0, 9];
        uint crc = ComputeCrc32(type, body);
        byte[] crcBytes = [(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
        ms.Write(lengthBytes);
        ms.Write(type);
        ms.Write(body);
        ms.Write(crcBytes);
        ms.Write(png, 33, png.Length - 33);
        return ms.ToArray();
    }

    private static uint ComputeCrc32(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in type.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static void WriteFtifProject(
        FtifCodec codec,
        TraceSerializer serializer,
        FtifLimits limits,
        string path,
        int width,
        int height,
        SKColor color,
        Dpi dpi,
        params Annotation[] annotations)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(color);
        var pixels = PixelBridge.FromBitmap(bitmap, PixelLayout.Rgb24);
        var thumb = PixelBridge.OnWhite(PixelBridge.Resize(pixels, 256, CancellationToken.None), CancellationToken.None);
        var header = new TraceHeader(
            TraceSerializer.CurrentVersion,
            "lv6-remark",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            new TraceSource(Path.GetFileName(path), "RGB24"),
            new TraceCanvas(width, height));
        byte[] trace = serializer.Serialize(new AnnotationTrace(header, annotations), limits);
        using var stream = File.Create(path);
        codec.Write(stream, new FtifDocument(pixels, pixels, thumb, trace, dpi, "0.9.0-test"), CancellationToken.None);
    }

    private sealed class TestSaveSession : ISaveSession
    {
        private readonly EditorView _view;
        private SaveSession _session;

        public TestSaveSession(string path, bool isFtifProject, FileStamp stamp, long revision, EditorView view, string? protectedSource = null)
        {
            _view = view;
            _session = new SaveSession(Guid.NewGuid(), path, isFtifProject, false, revision, revision, stamp, protectedSource);
        }

        public SaveSession? Active => _session with { Revision = _view.EditorCore.Revision };

        public void SetProtectedPaths(IReadOnlyList<string> paths) =>
            _session = _session with { ProtectedSourcePaths = paths };

        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
        {
            if (_session.Id == sessionId)
                _session = _session with { Path = path, IsFtifProject = true, SavedRevision = revision, OpeningStamp = stamp };
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionRenamesThenReplacesAndKeepsThePickedIdentity()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-rename.ftif");
        string disguised = Path.Combine(_folder, "photo.tif");
        string renamed = Path.Combine(_folder, "photo.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);
        var stampBefore = new FileStamp(new FileInfo(disguised).Length, File.GetLastWriteTimeUtc(disguised));
        FileObjectId? idBefore = FileObjectId.Read(disguised);
        Assert.NotNull(idBefore);

        var precheck = await SourceReplacementService.PrecheckImageDetailedAsync(
            codec, serializer, limits, disguised, CancellationToken.None);
        var mismatch = Assert.IsType<ExtensionMismatchException>(precheck.Mismatch);
        Assert.Equal("PNG", mismatch.DetectedFormat);
        Assert.Equal(".tif", mismatch.ClaimedExtension);
        Assert.Equal(disguised, mismatch.SourcePath);
        Assert.Null(precheck.Stamp);
        Assert.Equal(mismatch.Message, precheck.Error);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        int prompts = 0;
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(null, mismatch =>
                {
                    prompts++;
                    File.Move(mismatch.SourcePath, renamed, overwrite: false);
                    return ExtensionRenameOutcome.Renamed(renamed);
                }),
                codec,
                serializer,
                limits);

            // 更名不改内容与文件对象：更名前取得的长度、时间戳与对象 Id 在更名后仍然有效。
            var outcome = await service.ReplaceWithPathAsync(disguised, stampBefore, idBefore, CancellationToken.None);

            var replaced = Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Equal(1, prompts);
            Assert.Equal(renamed, replaced.NewSourcePath);
            Assert.False(File.Exists(disguised));
            Assert.Equal(idBefore, FileObjectId.Read(renamed));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PickAndReplaceWithDisguisedExtensionRenamesOnlyOnce()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-rename-pick.ftif");
        string disguised = Path.Combine(_folder, "scan.tif");
        string renamed = Path.Combine(_folder, "scan.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        int prompts = 0;
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(disguised, mismatch =>
                {
                    prompts++;
                    File.Move(mismatch.SourcePath, renamed, overwrite: false);
                    return ExtensionRenameOutcome.Renamed(renamed);
                }),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);

            Assert.Equal(renamed, Assert.IsType<SourceReplacementOutcome.Replaced>(outcome).NewSourcePath);
            Assert.Equal(1, prompts);
            Assert.False(File.Exists(disguised));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionDecliningTheRenameLeavesEverythingUntouched()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-rename-cancel.ftif");
        string disguised = Path.Combine(_folder, "keep.tif");
        string renamed = Path.Combine(_folder, "keep.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);
        byte[] disguisedBytes = await File.ReadAllBytesAsync(disguised);
        byte[] projectBytes = await File.ReadAllBytesAsync(ftifPath);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            // 没有更名界面的宿主沿用默认行为：取消，不改动任何文件。
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(null, null),
                codec,
                serializer,
                limits);

            Assert.IsType<SourceReplacementOutcome.Cancelled>(
                await service.ReplaceWithPathAsync(disguised, null, null, CancellationToken.None));

            Assert.Equal(disguisedBytes, await File.ReadAllBytesAsync(disguised));
            Assert.False(File.Exists(renamed));
            Assert.Equal(projectBytes, await File.ReadAllBytesAsync(ftifPath));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionReportsAFailedRename()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-rename-failed.ftif");
        string disguised = Path.Combine(_folder, "locked.tif");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);
        byte[] projectBytes = await File.ReadAllBytesAsync(ftifPath);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(null, _ => ExtensionRenameOutcome.Failed("文件正被使用")),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(disguised, null, null, CancellationToken.None);

            Assert.Equal("文件正被使用", Assert.IsType<SourceReplacementOutcome.Failed>(outcome).UserMessage);
            Assert.True(File.Exists(disguised));
            Assert.Equal(projectBytes, await File.ReadAllBytesAsync(ftifPath));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class StubSaveDialogs : ISaveDialogs
    {
        public string? UpgradedSourcePath { get; private set; }
        public SaveTarget? NextTarget { get; set; }
        public List<string> ProtectedPaths { get; } = [];

        public Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct)
        {
            UpgradedSourcePath = Path.GetFullPath(sourcePath);
            return Task.FromResult(SaveDecision.Proceed);
        }

        public Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
            Task.FromResult(SaveDecision.Proceed);

        public Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct)
        {
            ProtectedPaths.Add(Path.GetFullPath(path));
            return Task.FromResult(SaveDecision.Cancel);
        }

        public Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct)
        {
            var next = NextTarget;
            NextTarget = null;
            return Task.FromResult(next);
        }

        public Task<bool> CorrectExtensionAsync(CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class StubReplaceDialogs(string? pickedPath, MtifGeometryMode? mode) : ISourceReplacementDialogs
    {
        public Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct) =>
            Task.FromResult(pickedPath);

        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct) =>
            Task.FromResult(mode);
    }

    [AvaloniaTheory]
    [InlineData("plain.tif")]
    [InlineData("plain.tiff")]
    [InlineData("unsigned.ftif")]
    public async Task ReplaceWithStandardTiffPreservesAsymmetricDpiAcrossExtensions(string sourceName)
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, $"target-tiff-dpi-{sourceName}.ftif");
        string tiffPath = Path.Combine(_folder, sourceName);
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));

        var pixels = new PixelBuffer(40, 40, PixelLayout.Rgb24,
            Enumerable.Repeat(new byte[] { 20, 100, 220 }, 40 * 40).SelectMany(p => p).ToArray());
        using (var stream = File.Create(tiffPath))
            TiffEncoder.Write(stream, pixels, new Dpi(144, 192), new FtifWriteOptions(limits), CancellationToken.None);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new StubReplaceDialogs(null, null),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(tiffPath, null, null, CancellationToken.None);

            Assert.IsType<SourceReplacementOutcome.Replaced>(outcome);
            Assert.Equal(144, window.Workspace.EditorCore.CurrentSource!.Dpi.X, 1);
            Assert.Equal(192, window.Workspace.EditorCore.CurrentSource.Dpi.Y, 1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionChecksExpectedVersionBeforeRename()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-stale-precheck.ftif");
        string disguised = Path.Combine(_folder, "stale.tif");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);
        var staleStamp = new FileStamp(1234, DateTime.UtcNow.AddDays(-1));

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        int prompts = 0;
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(null, _ =>
                {
                    prompts++;
                    return ExtensionRenameOutcome.Cancelled();
                }),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(disguised, staleStamp, null, allowExtensionRename: true,
                CancellationToken.None);

            Assert.Equal(Strings.ReplaceSource_SourceFileChanged,
                Assert.IsType<SourceReplacementOutcome.Failed>(outcome).UserMessage);
            Assert.Equal(0, prompts);
            Assert.True(File.Exists(disguised));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionDoesNotPromptWhenRenameAlreadyHandled()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-no-second-rename.ftif");
        string disguised = Path.Combine(_folder, "twice.tif");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        int prompts = 0;
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(null, _ =>
                {
                    prompts++;
                    return ExtensionRenameOutcome.Cancelled();
                }),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(disguised, null, null, allowExtensionRename: false,
                CancellationToken.None);

            Assert.IsType<SourceReplacementOutcome.Failed>(outcome);
            Assert.Equal(0, prompts);
            Assert.True(File.Exists(disguised));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PickAndReplaceWithDisguisedExtensionRejectsFileReplacedBeforeRetryDecode()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-pick-swapped.ftif");
        string disguised = Path.Combine(_folder, "pick-swapped.tif");
        string renamed = Path.Combine(_folder, "pick-swapped.png");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var window = new EditorWindow();
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var session = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(session),
                new RenamingReplaceDialogs(disguised, mismatch =>
                {
                    // 模拟更名后、重试解码前新路径被另一份文件替换。
                    File.Delete(mismatch.SourcePath);
                    WritePngWithDpi(renamed, 40, 40, SKColors.Green, 96);
                    return ExtensionRenameOutcome.Renamed(renamed);
                }),
                codec,
                serializer,
                limits);

            var outcome = await service.PickAndReplaceAsync(CancellationToken.None);

            Assert.Equal(Strings.ReplaceSource_SourceFileChanged,
                Assert.IsType<SourceReplacementOutcome.Failed>(outcome).UserMessage);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceWithDisguisedExtensionRefusesProtectedSourceFileId()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var serializer = new TraceSerializer();
        string ftifPath = Path.Combine(_folder, "target-protected-id.ftif");
        string disguised = Path.Combine(_folder, "same-object.tif");
        WriteFtifProject(codec, serializer, limits, ftifPath, 40, 40, SKColors.Red, new Dpi(96, 96));
        WritePngWithDpi(disguised, 40, 40, SKColors.Blue, 96);

        var loaded = (ImportedDocument)await new ImageImportDispatcher(codec, serializer, limits)
            .OpenAsync(new ImportRequest(ftifPath, ImportPurpose.Edit), CancellationToken.None);
        var targetId = FileObjectId.Read(ftifPath);
        var disguisedId = FileObjectId.Read(disguised);
        Assert.NotNull(targetId);
        Assert.NotNull(disguisedId);

        var window = new EditorWindow();
        int prompts = 0;
        try
        {
            window.Show();
            long rev = window.Workspace.InstallDocument(window.Model, loaded);
            var baseSession = new TestSaveSession(ftifPath, isFtifProject: true, loaded.OpeningStamp, rev, window.Workspace);
            var protectedSession = new ProtectedIdSaveSession(baseSession, disguisedId!.Value);
            var service = new SourceReplacementService(
                new DocumentOperationGate(),
                window.Workspace.CreateSourceReplacementTarget(protectedSession),
                new RenamingReplaceDialogs(null, _ =>
                {
                    prompts++;
                    return ExtensionRenameOutcome.Cancelled();
                }),
                codec,
                serializer,
                limits);

            var outcome = await service.ReplaceWithPathAsync(disguised, null, null, CancellationToken.None);

            Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenameInUse, "same-object.tif"),
                Assert.IsType<SourceReplacementOutcome.Failed>(outcome).UserMessage);
            Assert.Equal(0, prompts);
            Assert.True(File.Exists(disguised));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class ProtectedIdSaveSession(TestSaveSession inner, FileObjectId protectedId) : ISaveSession
    {
        public SaveSession? Active => inner.Active is { } active
            ? active with { ProtectedSourceIds = [protectedId] }
            : null;

        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp) =>
            inner.MarkCommitted(sessionId, revision, path, stamp);
    }

    /// <summary>会弹出更名确认的替换底图界面：按 <paramref name="decide"/> 的决定回应。</summary>
    private sealed class RenamingReplaceDialogs(
        string? pickedPath,
        Func<ExtensionMismatchException, ExtensionRenameOutcome> decide) : ISourceReplacementDialogs
    {
        public Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct) =>
            Task.FromResult(pickedPath);

        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct) =>
            Task.FromResult<MtifGeometryMode?>(null);

        public Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(
            ExtensionMismatchException mismatch,
            Func<string, bool>? isPathProtected,
            CancellationToken ct) =>
            Task.FromResult(decide(mismatch));
    }
}
