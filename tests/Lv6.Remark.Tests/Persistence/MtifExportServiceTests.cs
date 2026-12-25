using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>Verifies <see cref="MtifExportService"/> eligibility, overwrite confirmation, atomic writes, and diagnostics.</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class MtifExportServiceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lv6-mtif-export-{Guid.NewGuid():N}");
    private readonly FtifLimits _limits = new();
    private readonly TraceSerializer _traceSerializer = new();
    private readonly MtifSerializer _mtifSerializer;
    private readonly FtifCodec _codec;

    public MtifExportServiceTests()
    {
        Directory.CreateDirectory(_folder);
        _mtifSerializer = new MtifSerializer(_traceSerializer);
        _codec = new FtifCodec(_limits);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task ExportActive_CleanFtifWithAnnotations_WritesMtifWithCurrentFileNameAndSameOperationId()
    {
        string path = WriteValidFtif("B.ftif", sourceNameInHeader: "A.png", 64, 48,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(4, 5), EndPoint = new(30, 25) }]);
        var files = new FaultFiles();
        var stamp = files.GetStamp(path)!.Value;
        var session = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 5, 5, stamp));
        var originalHeader = new TraceHeader(1, "lv6-remark",
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new TraceSource("A.png", "RGBA32"),
            new TraceCanvas(64, 48));
        var source = new FakeExportSource(new MtifActiveExportSnapshot(
            session.Active!.Id, path, 5, originalHeader,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(4, 5), EndPoint = new(30, 25) }]));
        var dialogs = new FakeExportDialogs(overwrite: true);

        var events = new List<EditorDiagnosticEvent>();
        using var scope = DiagnosticsSinkScope.Install(events.Add);
        var service = new MtifExportService(new DocumentOperationGate(), session, source, dialogs,
            _codec, _traceSerializer, _mtifSerializer, _limits, files);

        var result = await service.ExportActiveAsync(session.Active.Id, CancellationToken.None);
        var exported = Assert.IsType<MtifExportOutcome.Exported>(result);
        Assert.Equal(Path.ChangeExtension(path, ".mtif"), exported.TargetPath);
        Assert.Equal(1, exported.AnnotationCount);
        Assert.Equal(0, session.CommitCalls);
        Assert.Equal("A.png", originalHeader.Source.FileName); // original header untouched

        var parsed = _mtifSerializer.Deserialize(File.ReadAllBytes(exported.TargetPath), _limits);
        Assert.Equal("B.ftif", parsed.Header.Source.FileName);
        Assert.Equal(new TraceCanvas(64, 48), parsed.Header.Canvas);

        var opIds = events.Where(e => e.Source == nameof(MtifExportService) && e.Operation is not null)
            .Select(e => e.Operation!.OperationId)
            .Distinct()
            .ToArray();
        Assert.Single(opIds);
    }

    [Fact]
    public async Task ExportActive_EmptyAnnotationsOrDirtyOrEditBlocked_RefusedWithoutWriting()
    {
        string path = WriteValidFtif("clean.ftif", "clean.ftif", 32, 32,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(1, 1), EndPoint = new(10, 10) }]);
        var files = new FaultFiles();
        var stamp = files.GetStamp(path)!.Value;
        var dialogs = new FakeExportDialogs(overwrite: true);

        // 1. Empty annotations
        var emptySession = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 1, 1, stamp));
        var emptySource = new FakeExportSource(new MtifActiveExportSnapshot(emptySession.Active!.Id, path, 1,
            CreateHeader("clean.ftif", 32, 32), []));
        var emptySvc = new MtifExportService(new DocumentOperationGate(), emptySession, emptySource, dialogs,
            _codec, _traceSerializer, _mtifSerializer, _limits, files);
        Assert.IsType<MtifExportOutcome.Failed>(await emptySvc.ExportActiveAsync(emptySession.Active.Id, CancellationToken.None));

        // 2. Dirty document (even through browser ExportPathAsync!)
        var dirtySession = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 2, 1, stamp));
        var dirtySource = new FakeExportSource(new MtifActiveExportSnapshot(dirtySession.Active!.Id, path, 2,
            CreateHeader("clean.ftif", 32, 32),
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(1, 1), EndPoint = new(10, 10) }]));
        var dirtySvc = new MtifExportService(new DocumentOperationGate(), dirtySession, dirtySource, dialogs,
            _codec, _traceSerializer, _mtifSerializer, _limits, files);
        Assert.IsType<MtifExportOutcome.Failed>(await dirtySvc.ExportActiveAsync(dirtySession.Active.Id, CancellationToken.None));
        Assert.IsType<MtifExportOutcome.Failed>(await dirtySvc.ExportPathAsync(path, CancellationToken.None));

        // 3. Active edit block
        var cleanSession = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 1, 1, stamp));
        var blockedSource = new FakeExportSource(null, blockReason: "请先完成文字编辑");
        var blockedSvc = new MtifExportService(new DocumentOperationGate(), cleanSession, blockedSource, dialogs,
            _codec, _traceSerializer, _mtifSerializer, _limits, files);
        Assert.IsType<MtifExportOutcome.Failed>(await blockedSvc.ExportActiveAsync(cleanSession.Active!.Id, CancellationToken.None));

        Assert.False(File.Exists(Path.ChangeExtension(path, ".mtif")));
    }

    [Fact]
    public async Task ExportPath_UnopenedCleanFtif_SucceedsEvenWhenDifferentActiveDocIsDirty()
    {
        string dirtyPath = WriteValidFtif("A.ftif", "A.ftif", 32, 32,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(1, 1), EndPoint = new(10, 10) }]);
        string cleanPath = WriteValidFtif("B.ftif", "orig-name.png", 40, 30,
            [new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }]);

        var files = new FaultFiles();
        var session = new FakeSaveSession(new SaveSession(Guid.NewGuid(), dirtyPath, true, false, 9, 4, files.GetStamp(dirtyPath)!.Value));
        var service = new MtifExportService(new DocumentOperationGate(), session, new FakeExportSource(null),
            new FakeExportDialogs(overwrite: true), _codec, _traceSerializer, _mtifSerializer, _limits, files);

        var result = await service.ExportPathAsync(cleanPath, CancellationToken.None);
        var exported = Assert.IsType<MtifExportOutcome.Exported>(result);
        Assert.Equal(Path.ChangeExtension(cleanPath, ".mtif"), exported.TargetPath);
        Assert.Equal(dirtyPath, session.Active!.Path);
        Assert.True(session.Active.IsDirty);

        var parsed = _mtifSerializer.Deserialize(File.ReadAllBytes(exported.TargetPath), _limits);
        Assert.Equal("B.ftif", parsed.Header.Source.FileName);
    }

    [Fact]
    public async Task ExportPath_OverwriteCancelExternalConflictVerifyFailureAndRevisionChange_KeepExistingFile()
    {
        string path = WriteValidFtif("target.ftif", "target.ftif", 32, 32,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }]);
        string mtifPath = Path.ChangeExtension(path, ".mtif");
        byte[] oldBytes = "existing-mtif-bytes"u8.ToArray();
        File.WriteAllBytes(mtifPath, oldBytes);

        var files = new FaultFiles();
        var session = new FakeSaveSession(null);

        // 1. Cancel overwrite
        var cancelSvc = new MtifExportService(new DocumentOperationGate(), session, new FakeExportSource(null),
            new FakeExportDialogs(overwrite: false), _codec, _traceSerializer, _mtifSerializer, _limits, files);
        Assert.IsType<MtifExportOutcome.Cancelled>(await cancelSvc.ExportPathAsync(path, CancellationToken.None));
        Assert.Equal(oldBytes, File.ReadAllBytes(mtifPath));

        // 2. External modification during confirmation -> Conflict
        var conflictDialogs = new FakeExportDialogs(overwrite: true)
        {
            OnConfirm = () => File.WriteAllBytes(mtifPath, "external-update-bytes-123"u8.ToArray())
        };
        var conflictSvc = new MtifExportService(new DocumentOperationGate(), session, new FakeExportSource(null),
            conflictDialogs, _codec, _traceSerializer, _mtifSerializer, _limits, files);
        var conflictResult = Assert.IsType<MtifExportOutcome.Failed>(await conflictSvc.ExportPathAsync(path, CancellationToken.None));
        Assert.Contains("修改", conflictResult.UserMessage);
        Assert.Equal("external-update-bytes-123"u8.ToArray(), File.ReadAllBytes(mtifPath));

        // 3. Write failure keeps old file intact
        var failFiles = new FaultFiles { FailReplace = true };
        var failSvc = new MtifExportService(new DocumentOperationGate(), session, new FakeExportSource(null),
            new FakeExportDialogs(overwrite: true), _codec, _traceSerializer, _mtifSerializer, _limits, failFiles);
        byte[] expectedExisting = File.ReadAllBytes(mtifPath);
        Assert.IsType<MtifExportOutcome.Failed>(await failSvc.ExportPathAsync(path, CancellationToken.None));
        Assert.Equal(expectedExisting, File.ReadAllBytes(mtifPath));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        // 4. Active revision changed during overwrite confirmation
        var revSession = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 3, 3, files.GetStamp(path)!.Value));
        var revSource = new FakeExportSource(new MtifActiveExportSnapshot(revSession.Active!.Id, path, 3,
            CreateHeader("target.ftif", 32, 32),
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }]));
        var revDialogs = new FakeExportDialogs(overwrite: true)
        {
            OnConfirm = () => revSession.Active = revSession.Active! with { Revision = 4 }
        };
        var revSvc = new MtifExportService(new DocumentOperationGate(), revSession, revSource,
            revDialogs, _codec, _traceSerializer, _mtifSerializer, _limits, files);
        var revResult = Assert.IsType<MtifExportOutcome.Failed>(await revSvc.ExportActiveAsync(revSession.Active.Id, CancellationToken.None));
        Assert.Contains("变化", revResult.UserMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportActive_SourceDeletedOrMovedDuringOverwriteConfirmation_RefusedAndOldMtifPreserved(bool moveInsteadOfDelete)
    {
        string path = WriteValidFtif("active.ftif", "active.ftif", 32, 32,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }]);
        string movedPath = Path.Combine(_folder, "moved.ftif");
        string mtifPath = Path.ChangeExtension(path, ".mtif");
        byte[] oldMtifBytes = "original-mtif-must-stay"u8.ToArray();
        File.WriteAllBytes(mtifPath, oldMtifBytes);

        var files = new FaultFiles();
        var session = new FakeSaveSession(new SaveSession(Guid.NewGuid(), path, true, false, 3, 3, files.GetStamp(path)!.Value));
        var source = new FakeExportSource(new MtifActiveExportSnapshot(session.Active!.Id, path, 3,
            CreateHeader("active.ftif", 32, 32),
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }]));
        var dialogs = new FakeExportDialogs(overwrite: true)
        {
            OnConfirm = () =>
            {
                if (moveInsteadOfDelete)
                    File.Move(path, movedPath);
                else
                    File.Delete(path);
            }
        };

        var service = new MtifExportService(new DocumentOperationGate(), session, source, dialogs,
            _codec, _traceSerializer, _mtifSerializer, _limits, files);
        var outcome = Assert.IsType<MtifExportOutcome.Failed>(await service.ExportActiveAsync(session.Active.Id, CancellationToken.None));
        Assert.Contains("变化", outcome.UserMessage);
        Assert.Equal(oldMtifBytes, File.ReadAllBytes(mtifPath));
    }

    private string WriteValidFtif(string fileName, string sourceNameInHeader, int width, int height, IReadOnlyList<Annotation> annotations)
    {
        string path = Path.Combine(_folder, fileName);
        var pixels = new PixelBuffer(width, height, PixelLayout.Rgba32Straight,
            Enumerable.Repeat(new byte[] { 100, 150, 200, 255 }, width * height).SelectMany(b => b).ToArray());
        var header = CreateHeader(sourceNameInHeader, width, height);
        byte[] trace = _traceSerializer.Serialize(new AnnotationTrace(header, annotations), _limits);
        var doc = new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels), trace, new Dpi(96, 96), "1.0.0");
        using var stream = File.Create(path);
        _codec.Write(stream, doc, CancellationToken.None);
        return path;
    }

    private static TraceHeader CreateHeader(string fileName, int width, int height) =>
        new(1, "lv6-remark",
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new TraceSource(fileName, "RGBA32"),
            new TraceCanvas(width, height));

    private sealed class FakeSaveSession(SaveSession? active) : ISaveSession
    {
        public SaveSession? Active { get; set; } = active;
        public int CommitCalls { get; private set; }
        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp) => CommitCalls++;
    }

    private sealed class FakeExportSource(MtifActiveExportSnapshot? snapshot, string? blockReason = null) : IMtifExportSource
    {
        public string? GetExportBlockReason() => blockReason;
        public MtifActiveExportSnapshot? CaptureActiveSnapshot(Guid sessionId) => snapshot;
    }

    private sealed class FakeExportDialogs(bool overwrite) : IMtifExportDialogs
    {
        public Action? OnConfirm { get; set; }
        public Task<bool> ConfirmOverwriteAsync(string targetPath, CancellationToken ct)
        {
            OnConfirm?.Invoke();
            return Task.FromResult(overwrite);
        }
    }

    private sealed class FaultFiles : ISaveFileSystem
    {
        public bool FailReplace { get; set; }
        public FileStamp? GetStamp(string path) => new SaveFileSystem().GetStamp(path);
        public Stream CreateTemp(string path) => new SaveFileSystem().CreateTemp(path);
        public Stream OpenRead(string path) => new SaveFileSystem().OpenRead(path);
        public void FlushToDisk(Stream stream) => new SaveFileSystem().FlushToDisk(stream);
        public void MoveNew(string temporary, string target) => new SaveFileSystem().MoveNew(temporary, target);
        public void Replace(string temporary, string target)
        {
            if (FailReplace)
                throw new IOException("disk full");
            new SaveFileSystem().Replace(temporary, target);
        }
        public void Delete(string path) => new SaveFileSystem().Delete(path);
    }
}
