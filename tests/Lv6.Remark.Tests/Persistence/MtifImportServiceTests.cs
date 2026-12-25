using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>Verifies the 8-cell confirmation matrix, Ordinal filename matching, cancellation safety, and stale-target protection.</summary>
public sealed class MtifImportServiceTests
{
    private static readonly FtifLimits Limits = new();
    private static readonly TraceSerializer TraceCodec = new();
    private static readonly MtifSerializer MtifCodec = new(TraceCodec);

    [Theory]
    [InlineData(true, true, false, "")]
    [InlineData(false, true, false, "filename")]
    [InlineData(true, false, false, "resolution")]
    [InlineData(false, false, false, "resolution")]
    [InlineData(true, true, true, "conflict")]
    [InlineData(false, true, true, "filename,conflict")]
    [InlineData(true, false, true, "resolution,conflict")]
    [InlineData(false, false, true, "resolution,conflict")]
    public async Task ImportMatrix_AllEightCombinations_ShowExpectedDialogSequence(
        bool sameName,
        bool sameSize,
        bool hasExisting,
        string expectedDialogs)
    {
        string sourceName = sameName ? "target.ftif" : "source.ftif";
        int sourceW = sameSize ? 1000 : 1920;
        int sourceH = sameSize ? 800 : 1080;
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace(sourceName, sourceW, sourceH,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(100, 100), EndPoint = new(300, 200) }]),
            Limits);

        var existing = hasExisting
            ? new List<Annotation> { new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(50, 50) } }
            : [];
        var target = new FakeImportTarget("target.png", new TraceCanvas(1000, 800), existing);
        var dialogs = new RecordingImportDialogs
        {
            FileNameResult = true,
            ResolutionResult = MtifGeometryMode.ScaleToFit,
            ConflictResult = MtifMergeMode.Append
        };

        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));
        var result = await service.ImportAsync("/tmp/sample.mtif", CancellationToken.None);

        var imported = Assert.IsType<MtifImportOutcome.Imported>(result);
        Assert.Equal(expectedDialogs, string.Join(",", dialogs.Sequence));
        Assert.Equal(1, target.ApplyCalls);
        Assert.Equal(hasExisting ? 2 : 1, imported.AnnotationCount == 1 ? target.Annotations.Count : -1);
    }

    [Theory]
    [InlineData("A.ftif", "A.png")]
    [InlineData("A.ftif", "A.jpg")]
    [InlineData("A.ftif", "A.tif")]
    [InlineData("检查结果.ftif", "检查结果.png")]
    [InlineData("A.v2.ftif", "A.v2.png")]
    public async Task FileNameComparisonMatchesStemDirectlyWithoutDialog(string sourceName, string targetName)
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace(sourceName, 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(40, 40) }]),
            Limits);
        var target = new FakeImportTarget(targetName, new TraceCanvas(800, 600), []);
        var dialogs = new RecordingImportDialogs { FileNameResult = false };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var result = await service.ImportAsync("/tmp/test.mtif", CancellationToken.None);
        Assert.IsType<MtifImportOutcome.Imported>(result);
        Assert.Empty(dialogs.Sequence);
        Assert.Equal(1, target.ApplyCalls);
    }

    [Theory]
    [InlineData("A.ftif", "a.png")]
    [InlineData("A.v2.ftif", "A.v3.png")]
    public async Task FileNameComparison_UsesStrictOrdinal(string sourceName, string targetName)
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace(sourceName, 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(40, 40) }]),
            Limits);
        var target = new FakeImportTarget(targetName, new TraceCanvas(800, 600), []);
        var dialogs = new RecordingImportDialogs { FileNameResult = true };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        await service.ImportAsync("/tmp/test.mtif", CancellationToken.None);
        Assert.Equal(["filename"], dialogs.Sequence);
        var comparison = Assert.Single(dialogs.FileNameComparisons);
        Assert.Equal(sourceName, comparison.SourceFileName);
        Assert.Equal(targetName, comparison.TargetFileName);
    }

    [Fact]
    public async Task ResolutionMismatch_EvenOnePixelDifference_TriggersStrongWarning()
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("same.ftif", 1920, 1080,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(100, 100) }]),
            Limits);
        var target = new FakeImportTarget("same.ftif", new TraceCanvas(1919, 1080), []);
        var dialogs = new RecordingImportDialogs { ResolutionResult = MtifGeometryMode.ScaleToFit };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var result = await service.ImportAsync("/tmp/test.mtif", CancellationToken.None);
        Assert.IsType<MtifImportOutcome.Imported>(result);
        Assert.Equal(["resolution"], dialogs.Sequence);
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(true, MtifGeometryMode.ScaleToFit, null)]
    [InlineData(true, MtifGeometryMode.Original, null)]
    public async Task CancelAtAnyDialogStep_ProducesZeroSideEffects(
        bool fileNameOk,
        MtifGeometryMode? resolutionChoice,
        MtifMergeMode? conflictChoice)
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("src.ftif", 1920, 1080,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(100, 100) }]),
            Limits);
        var existing = new List<Annotation> { new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(20, 20) } };
        var target = new FakeImportTarget("dst.ftif", new TraceCanvas(1280, 720), existing);
        var dialogs = new RecordingImportDialogs
        {
            FileNameResult = fileNameOk,
            ResolutionResult = resolutionChoice,
            ConflictResult = conflictChoice
        };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var result = await service.ImportAsync("/tmp/test.mtif", CancellationToken.None);
        Assert.IsType<MtifImportOutcome.Cancelled>(result);
        Assert.Equal(0, target.ApplyCalls);
        Assert.Single(target.Annotations);
    }

    [Fact]
    public async Task TargetChangedDuringDialog_RejectedWithZeroSideEffects()
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("src.ftif", 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(100, 100) }]),
            Limits);
        var target = new FakeImportTarget("dst.ftif", new TraceCanvas(800, 600), []);
        var dialogs = new RecordingImportDialogs
        {
            FileNameResult = true,
            OnFileName = () => target.Revision++
        };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var result = await service.ImportAsync("/tmp/test.mtif", CancellationToken.None);
        Assert.IsType<MtifImportOutcome.Failed>(result);
        Assert.Equal(0, target.ApplyCalls);
    }

    [Fact]
    public async Task AppendExceedingMaxAnnotations_RejectedAndNextImportWorks()
    {
        var tightLimits = new FtifLimits(MaxAnnotations: 2);
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("same.ftif", 800, 600,
            [
                new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(1, 1), EndPoint = new(10, 10) },
                new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(2, 2), EndPoint = new(20, 20) }
            ]),
            tightLimits);
        var existing = new List<Annotation> { new LineAnnotation { Id = Guid.NewGuid(), StartPoint = new(0, 0), EndPoint = new(5, 5) } };
        var target = new FakeImportTarget("same.ftif", new TraceCanvas(800, 600), existing);

        var appendDialogs = new RecordingImportDialogs { ConflictResult = MtifMergeMode.Append };
        var service = new MtifImportService(new DocumentOperationGate(), target, appendDialogs,
            MtifCodec, TraceCodec, tightLimits, (_, _) => Task.FromResult(payload));
        Assert.IsType<MtifImportOutcome.Failed>(await service.ImportAsync("/tmp/too-many.mtif", CancellationToken.None));
        Assert.Equal(0, target.ApplyCalls);

        // Replace fits within MaxAnnotations = 2 and succeeds cleanly.
        var replaceDialogs = new RecordingImportDialogs { ConflictResult = MtifMergeMode.Replace };
        var service2 = new MtifImportService(new DocumentOperationGate(), target, replaceDialogs,
            MtifCodec, TraceCodec, tightLimits, (_, _) => Task.FromResult(payload));
        Assert.IsType<MtifImportOutcome.Imported>(await service2.ImportAsync("/tmp/too-many.mtif", CancellationToken.None));
        Assert.Equal(1, target.ApplyCalls);
        Assert.Equal(2, target.Annotations.Count);
    }

    [Fact]
    public async Task ImportQueuedBehindBlockedGate_BoundToInitialTarget_RejectsAfterSwitchToB()
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("A.ftif", 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(80, 60) }]),
            Limits);
        var targetA = new FakeImportTarget("A.ftif", new TraceCanvas(800, 600), []);
        var targetB = new FakeImportTarget("B.ftif", new TraceCanvas(800, 600), []);
        var switchable = new SwitchableImportTarget(targetA);
        var gate = new DocumentOperationGate();
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold the gate to simulate an in-flight A -> B document switch.
        Task switchTask = gate.RunAsync(async () =>
        {
            gateEntered.SetResult();
            await releaseGate.Task;
            switchable.Current = targetB;
            return true;
        }, CancellationToken.None);
        await gateEntered.Task;

        var dialogs = new RecordingImportDialogs();
        var service = new MtifImportService(gate, switchable, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        Task<MtifImportOutcome> dropImportTask = service.ImportAsync("/tmp/sample.mtif", CancellationToken.None);
        releaseGate.SetResult();
        await switchTask;

        var failed = Assert.IsType<MtifImportOutcome.Failed>(await dropImportTask);
        Assert.Equal(Strings.Mtif_InvalidTarget, failed.UserMessage);
        Assert.Equal(0, targetA.ApplyCalls);
        Assert.Equal(0, targetB.ApplyCalls);
        Assert.Empty(targetB.Annotations);
    }

    [Fact]
    public async Task PickAndImportQueuedBehindBlockedGate_BoundToInitialTarget_RejectsAfterSwitchToB()
    {
        var targetA = new FakeImportTarget("A.ftif", new TraceCanvas(800, 600), []);
        var targetB = new FakeImportTarget("B.ftif", new TraceCanvas(800, 600), []);
        var switchable = new SwitchableImportTarget(targetA);
        var gate = new DocumentOperationGate();
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task switchTask = gate.RunAsync(async () =>
        {
            gateEntered.SetResult();
            await releaseGate.Task;
            switchable.Current = targetB;
            return true;
        }, CancellationToken.None);
        await gateEntered.Task;

        var dialogs = new RecordingImportDialogs { PickResult = "/tmp/sample.mtif" };
        var service = new MtifImportService(gate, switchable, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(Array.Empty<byte>()));

        Task<MtifImportOutcome> menuImportTask = service.PickAndImportAsync(CancellationToken.None);
        releaseGate.SetResult();
        await switchTask;

        var failed = Assert.IsType<MtifImportOutcome.Failed>(await menuImportTask);
        Assert.Equal(Strings.Mtif_InvalidTarget, failed.UserMessage);
        Assert.Equal(0, dialogs.PickCalls);
        Assert.Equal(0, targetB.ApplyCalls);
    }

    [Fact]
    public async Task PickAndImport_PickerPathError_ReturnsFailedWithoutThrowing()
    {
        var target = new FakeImportTarget("A.ftif", new TraceCanvas(800, 600), []);
        var dialogs = new RecordingImportDialogs
        {
            PickException = new IOException(Strings.Mtif_LocalFileOnly)
        };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(Array.Empty<byte>()));

        var failed = Assert.IsType<MtifImportOutcome.Failed>(await service.PickAndImportAsync(CancellationToken.None));
        Assert.Equal(Strings.Mtif_LocalFileOnly, failed.UserMessage);
        Assert.Equal(0, target.ApplyCalls);
    }

    [Fact]
    public async Task Import_CancelBeforeApply_ReturnsCancelledWithZeroCommits()
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("same.ftif", 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(80, 60) }]),
            Limits);
        var existing = new List<Annotation> { new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new(5, 5), EndPoint = new(20, 20) } };
        var target = new FakeImportTarget("same.ftif", new TraceCanvas(800, 600), existing);
        using var cts = new CancellationTokenSource();
        var dialogs = new RecordingImportDialogs
        {
            ConflictResult = MtifMergeMode.Replace,
            OnConflict = cts.Cancel
        };
        var service = new MtifImportService(new DocumentOperationGate(), target, dialogs,
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var result = await service.ImportAsync("/tmp/sample.mtif", cts.Token);
        Assert.IsType<MtifImportOutcome.Cancelled>(result);
        Assert.Equal(0, target.ApplyCalls);
        Assert.Single(target.Annotations);
    }

    [Fact]
    public async Task Import_PostCommitNotificationException_StillReportsImported()
    {
        byte[] payload = MtifCodec.Serialize(
            MtifSerializerTests.CreateTrace("same.ftif", 800, 600,
            [new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new(10, 10), EndPoint = new(80, 60) }]),
            Limits);
        var target = new FakeImportTarget("same.ftif", new TraceCanvas(800, 600), [])
        {
            PostCommitException = new EditorCore.MtifPostCommitNotificationException(new InvalidOperationException("ui boom"))
        };
        var service = new MtifImportService(new DocumentOperationGate(), target, new RecordingImportDialogs(),
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(payload));

        var imported = Assert.IsType<MtifImportOutcome.Imported>(await service.ImportAsync("/tmp/sample.mtif", CancellationToken.None));
        Assert.Equal(1, imported.AnnotationCount);
        Assert.Equal(1, target.ApplyCalls);
        Assert.Single(target.Annotations);
    }

    [Fact]
    public void ReadBoundedStream_EnforcesLimitOnSeekableAndNonSeekableStreams()
    {
        byte[] data = "0123456789"u8.ToArray();

        // Exact boundary succeeds.
        using (var exact = new MemoryStream(data))
            Assert.Equal(data, MtifImportService.ReadBoundedStream(exact, maxBytes: 10, TestContext.Current.CancellationToken));

        // Seekable stream larger than limit rejects before reading payload.
        using (var tooLarge = new MemoryStream(data))
            Assert.Throws<MtifLimitException>(() => MtifImportService.ReadBoundedStream(tooLarge, maxBytes: 9, TestContext.Current.CancellationToken));

        // Non-seekable stream larger than limit rejects without buffering past maxBytes + 1.
        using var nonSeekable = new NonSeekableStream(data);
        Assert.Throws<MtifLimitException>(() => MtifImportService.ReadBoundedStream(nonSeekable, maxBytes: 9, TestContext.Current.CancellationToken));
        Assert.True(nonSeekable.BytesRead <= 10);

        // Trickle 1-byte-at-a-time non-seekable stream still enforces exact boundary and maxBytes + 1.
        using var trickleOk = new NonSeekableStream(data, maxReadChunk: 1);
        Assert.Equal(data, MtifImportService.ReadBoundedStream(trickleOk, maxBytes: 10, TestContext.Current.CancellationToken));
        Assert.Equal(data.Length, trickleOk.BytesRead);

        using var trickleTooLarge = new NonSeekableStream(data, maxReadChunk: 1);
        Assert.Throws<MtifLimitException>(() => MtifImportService.ReadBoundedStream(trickleTooLarge, maxBytes: 9, TestContext.Current.CancellationToken));
        Assert.Equal(10, trickleTooLarge.BytesRead);
    }

    [Fact]
    public async Task Import_InvalidUtf16SurrogateEscape_ReturnsFailedAndLeavesRevisionUnchanged()
    {
        byte[] malformed = System.Text.Encoding.UTF8.GetBytes(
            """{"format":"lv6-remark.mtif","version":1,"trace":{"version":1,"app":"lv6-remark","createdAt":"2026-12-19T09:00:00Z","modifiedAt":"2026-12-19T09:00:00Z","source":{"fileName":"same.ftif","pixelFormat":"RGBA32"},"canvas":{"width":800,"height":600},"annotations":[{"$type":"Text","id":"11111111-1111-1111-1111-111111111106","text":"\uD800"}]}}""");
        var target = new FakeImportTarget("same.ftif", new TraceCanvas(800, 600), []);
        long revBefore = target.Revision;

        var service = new MtifImportService(new DocumentOperationGate(), target, new RecordingImportDialogs(),
            MtifCodec, TraceCodec, Limits, (_, _) => Task.FromResult(malformed));
        var failed = Assert.IsType<MtifImportOutcome.Failed>(await service.ImportAsync("/tmp/bad.mtif", CancellationToken.None));

        Assert.Equal(Strings.Mtif_InvalidFile, failed.UserMessage);
        Assert.Equal(revBefore, target.Revision);
        Assert.Equal(0, target.ApplyCalls);
    }

    private sealed class SwitchableImportTarget(FakeImportTarget initial) : IMtifImportTarget
    {
        public FakeImportTarget Current { get; set; } = initial;
        public bool HasDocument => Current.HasDocument;
        public bool IsReadOnly => Current.IsReadOnly;
        public string? GetImportBlockReason() => Current.GetImportBlockReason();
        public MtifTargetStamp? CaptureStamp() => Current.CaptureStamp();
        public bool IsCurrent(MtifTargetStamp stamp) => Current.IsCurrent(stamp);
        public TraceHeader? GetTargetHeader(MtifTargetStamp stamp) => Current.GetTargetHeader(stamp);
        public IReadOnlyList<Annotation> ReadExistingAnnotations(MtifTargetStamp stamp) => Current.ReadExistingAnnotations(stamp);
        public void ApplyImport(MtifTargetStamp stamp, IReadOnlyList<Annotation> candidates) => Current.ApplyImport(stamp, candidates);
    }

    private sealed class NonSeekableStream(byte[] content, int maxReadChunk = int.MaxValue) : Stream
    {
        private int _offset;
        public int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int copy = Math.Min(Math.Min(count, maxReadChunk), content.Length - _offset);
            if (copy <= 0)
                return 0;
            Array.Copy(content, _offset, buffer, offset, copy);
            _offset += copy;
            BytesRead += copy;
            return copy;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeImportTarget(string fileName, TraceCanvas canvas, List<Annotation> existing) : IMtifImportTarget
    {
        private readonly Guid _sessionId = Guid.NewGuid();
        public long Revision { get; set; } = 1;
        public List<Annotation> Annotations { get; } = existing;
        public int ApplyCalls { get; private set; }
        public Exception? PostCommitException { get; set; }
        public bool HasDocument => true;
        public bool IsReadOnly => false;
        public string? GetImportBlockReason() => null;

        public MtifTargetStamp? CaptureStamp() =>
            new(_sessionId, $"/tmp/{fileName}", Revision, canvas, Annotations.Count);

        public bool IsCurrent(MtifTargetStamp stamp) =>
            stamp.SessionId == _sessionId && stamp.Revision == Revision && stamp.Canvas == canvas;

        public TraceHeader? GetTargetHeader(MtifTargetStamp stamp) =>
            new(1, "lv6-remark",
                new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                new TraceSource(fileName, "RGBA32"),
                canvas);

        public IReadOnlyList<Annotation> ReadExistingAnnotations(MtifTargetStamp stamp) => Annotations.Select(a => a.Clone()).ToList();

        public void ApplyImport(MtifTargetStamp stamp, IReadOnlyList<Annotation> candidates)
        {
            ApplyCalls++;
            Annotations.Clear();
            Annotations.AddRange(candidates);
            Revision++;
            if (PostCommitException is not null)
                throw PostCommitException;
        }
    }

    private sealed class RecordingImportDialogs : IMtifImportDialogs
    {
        public List<string> Sequence { get; } = [];
        public List<MtifImportComparison> FileNameComparisons { get; } = [];
        public bool FileNameResult { get; set; }
        public MtifGeometryMode? ResolutionResult { get; set; }
        public MtifMergeMode? ConflictResult { get; set; }
        public string? PickResult { get; set; }
        public Exception? PickException { get; set; }
        public int PickCalls { get; private set; }
        public Action? OnFileName { get; set; }
        public Action? OnConflict { get; set; }

        public Task<string?> PickImportFileAsync(string? suggestedDirectory, CancellationToken ct)
        {
            PickCalls++;
            if (PickException is not null)
                throw PickException;
            return Task.FromResult(PickResult);
        }

        public Task<bool> ConfirmFileNameMismatchAsync(MtifImportComparison comparison, CancellationToken ct)
        {
            Sequence.Add("filename");
            FileNameComparisons.Add(comparison);
            OnFileName?.Invoke();
            return Task.FromResult(FileNameResult);
        }

        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(MtifImportComparison comparison, CancellationToken ct)
        {
            Sequence.Add("resolution");
            return Task.FromResult(ResolutionResult);
        }

        public Task<MtifMergeMode?> ConfirmConflictAsync(MtifImportComparison comparison, CancellationToken ct)
        {
            Sequence.Add("conflict");
            OnConflict?.Invoke();
            return Task.FromResult(ConflictResult);
        }
    }
}
