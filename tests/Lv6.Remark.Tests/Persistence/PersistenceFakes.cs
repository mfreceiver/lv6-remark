using System.Security.Cryptography;
using System.Text;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

internal sealed class PersistenceFixture : IDisposable
{
    internal static readonly FtifLimits Limits = new();
    internal static readonly TraceSerializer Serializer = new();
    internal static readonly Dpi DefaultDpi = new(96, 96);
    internal static readonly PixelBuffer Pixels = new(16, 16, PixelLayout.Rgba32Straight,
        Enumerable.Repeat(new byte[] { 255, 0, 0, 128 }, 16 * 16).SelectMany(pixel => pixel).ToArray());

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"lv6-persistence-{Guid.NewGuid():N}");
    public string Source { get; }
    public string Target { get; }
    public byte[] SourceBytes { get; } = "source raster"u8.ToArray();
    public TestHost Host { get; }
    public TestDialogs Dialogs { get; } = new();
    public TestCodec Codec { get; } = new();
    public FaultFiles Files { get; } = new();
    public TestCapture Capture { get; } = new();
    public TestImporter Importer { get; } = new();

    public PersistenceFixture()
    {
        Directory.CreateDirectory(Folder);
        Source = Path.Combine(Folder, "original.png");
        Target = Path.ChangeExtension(Source, ".ftif");
        File.WriteAllBytes(Source, SourceBytes);
        Host = new TestHost(new SaveSession(Guid.NewGuid(), Source, false, false, 1, 0, Files.GetStamp(Source)!.Value));
        Capture.Snapshot = Snapshot(Host.Active!);
    }

    public SaveService MakeSave(TestHost? host = null, TestCapture? capture = null, IFtifCodec? codec = null) =>
        new(new DocumentOperationGate(), host ?? Host, Dialogs, capture ?? Capture, codec ?? Codec, Serializer,
            Limits, "1.0.0", null, Files);

    public static DocumentSnapshot Snapshot(SaveSession active, PixelBuffer? composite = null,
        PixelBuffer? baseImage = null)
    {
        var annotations = new RectangleAnnotation[]
        {
            new() { Id = Guid.Parse("a4c67f20-423a-418c-9a7a-c37e766824e6"), StrokeWidth = active.Revision }
        };
        var source = baseImage ?? Pixels;
        return new DocumentSnapshot(active.Id, active.Revision, source, composite ?? source,
            Trace(source.Width, source.Height, annotations), DefaultDpi);
    }

    public static byte[] Trace(int width, int height, IReadOnlyList<Annotation> annotations, FtifLimits? limits = null)
    {
        var time = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.FromHours(8));
        var header = new TraceHeader(1, "lv6-remark 1.0.0", time, time, new TraceSource("original.png", "RGBA32"),
            new TraceCanvas(width, height));
        return Serializer.Serialize(new AnnotationTrace(header, annotations), limits ?? Limits);
    }

    public byte[] InstallOldTarget(bool asActiveProject = false)
    {
        using (var output = File.Create(Target))
            TestCodec.WriteDocument(output, ToFtif(Capture.Snapshot! with { Revision = 0 }));
        if (asActiveProject)
            Host.Active = Host.Active! with
            {
                Path = Target,
                IsFtifProject = true,
                OpeningStamp = Files.GetStamp(Target)!.Value
            };
        return File.ReadAllBytes(Target);
    }

    public static FtifDocument ToFtif(DocumentSnapshot snapshot) =>
        new(snapshot.Composite, snapshot.BaseImage,
            PixelBridge.OnWhite(snapshot.Composite), snapshot.TraceUtf8, snapshot.Dpi, "1.0.0");

    public void AssertUnchanged(SaveSession active, byte[]? target)
    {
        Assert.Equal(active, Host.Active);
        Assert.Equal(SourceBytes, File.ReadAllBytes(Source));
        Assert.Equal(0, Host.Commits);
        Assert.Equal(0, Host.WindowActions);
        Assert.Equal(0, Host.Installs);
        Assert.Null(Host.PendingPath);
        Assert.Equal(new[] { "添加标注", "修改标注" }, Host.History);
        Assert.Empty(Host.Recent);
        Assert.Null(Host.BrowserSelection);
        Assert.Empty(Directory.GetFiles(Folder, "*.tmp", SearchOption.AllDirectories));
        if (target is null)
            Assert.False(File.Exists(Target));
        else
        {
            Assert.Equal(target, File.ReadAllBytes(Target));
            using var expected = new MemoryStream(target);
            using var actual = File.OpenRead(Target);
            Assert.Equal(TestCodec.ReadDocument(expected).Composite, TestCodec.ReadDocument(actual).Composite);
        }
    }

    public void Dispose() => Directory.Delete(Folder, recursive: true);
}

internal sealed class TestHost(SaveSession active) : IDocumentSwitchHost
{
    public SaveSession? Active { get; set; } = active;
    public bool CanCommitEdit { get; set; } = true;
    public bool CanPrepare { get; set; } = true;
    public int EditAttempts { get; private set; }
    public int WindowActions { get; private set; }
    public int Installs { get; private set; }
    public int Commits { get; private set; }
    public List<string> Recent { get; } = [];
    public string? BrowserSelection { get; private set; }
    public string[] History { get; } = ["添加标注", "修改标注"];
    public int Prompts { get; private set; }
    public List<string> Errors { get; } = [];
    public SwitchDecision Decision { get; set; } = SwitchDecision.Save;
    public string? PendingPath { get; private set; }
    public Func<string, SwitchReason, string?> ResolveAdjacent { get; set; } = (_, _) => null;
    public Func<Task<SwitchDecision>>? DecideAsync { get; set; }
    public string? InstalledNotice { get; private set; }

    /// <summary>扩展名不符时的更名决定；未设置时沿用接口默认行为（静默取消）。</summary>
    public Func<ExtensionMismatchException, Task<ExtensionRenameOutcome>>? ConfirmRename { get; set; }

    public Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(ExtensionMismatchException mismatch, CancellationToken ct) =>
        ConfirmRename?.Invoke(mismatch) ?? Task.FromResult(ExtensionRenameOutcome.Cancelled());

    public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
    {
        Assert.Equal(sessionId, Active!.Id);
        Commits++;
        Recent.Add(path);
        BrowserSelection = path;
        Active = Active with
        {
            Path = path,
            SavedRevision = revision,
            IsFtifProject = true,
            OpeningStamp = stamp,
            ProtectedSourcePath = Active.IsFtifProject ? Active.ProtectedSourcePath : Active.Path
        };
    }

    public Task<bool> TryCommitActiveEditAsync(CancellationToken ct)
    {
        EditAttempts++;
        return Task.FromResult(CanCommitEdit);
    }

    public Task<SwitchDecision> ConfirmDirtyAsync(SaveSession active, SwitchReason reason, CancellationToken ct)
    {
        Prompts++;
        return DecideAsync?.Invoke() ?? Task.FromResult(Decision);
    }

    public string? ResolveAdjacentPath(string currentPath, SwitchReason reason) => ResolveAdjacent(currentPath, reason);
    public void BeginOpen(string path) => PendingPath = path;
    public void CancelOpen() => PendingPath = null;
    public Task<bool> PrepareOpenAsync(ImportedDocument candidate, CancellationToken ct) => Task.FromResult(CanPrepare);

    public void Install(ImportedDocument candidate, SwitchReason reason)
    {
        Installs++;
        InstalledNotice = candidate.Notice;
        Active = new SaveSession(Guid.NewGuid(), candidate.Path, candidate.IsFtifProject, candidate.FlatReadOnly, 0,
            candidate.NeedsCompositeRebuild ? -1 : 0, candidate.OpeningStamp);
    }

    public Task ApplyWindowActionAsync(string? nextPath, SwitchReason reason, CancellationToken ct)
    {
        WindowActions++;
        return Task.CompletedTask;
    }

    public Task ShowFailureAsync(string userMessage, CancellationToken ct)
    {
        Errors.Add(userMessage);
        return Task.CompletedTask;
    }
}

internal sealed class TestDialogs : ISaveDialogs
{
    public SaveDecision Upgrade { get; set; } = SaveDecision.Proceed;
    public SaveDecision Overwrite { get; set; } = SaveDecision.Proceed;
    public SaveDecision Protect { get; set; } = SaveDecision.Cancel;
    public Queue<SaveTarget?> Targets { get; } = new();
    public int Upgrades { get; private set; }
    public int Choosers { get; private set; }
    public int Protections { get; private set; }
    public int ExtensionErrors { get; private set; }
    public bool CorrectExtension { get; set; }
    public bool FlatOnly { get; private set; }
    public Action<string>? WhenOverwrite { get; set; }

    public Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        Upgrades++;
        return Task.FromResult(Upgrade);
    }

    public Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct)
    {
        Interlocked.Increment(ref _overwriteCount);
        WhenOverwrite?.Invoke(path);
        return Task.FromResult(Overwrite);
    }

    private int _overwriteCount;
    public int OverwriteCount => Volatile.Read(ref _overwriteCount);

    public Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct)
    {
        Protections++;
        return Task.FromResult(Protect);
    }

    public Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct)
    {
        FlatOnly = flatOnly;
        Choosers++;
        return Task.FromResult(Targets.TryDequeue(out var target) ? target : null);
    }

    public Task<bool> CorrectExtensionAsync(CancellationToken ct)
    {
        ExtensionErrors++;
        return Task.FromResult(CorrectExtension);
    }
}

internal sealed class TestCapture : IDocumentCapture
{
    public DocumentSnapshot? Snapshot { get; set; }
    public Action? BeforeCapture { get; set; }
    public int Count { get; private set; }

    public Task<DocumentSnapshot> CaptureAsync(Guid sessionId, CancellationToken ct)
    {
        Count++;
        BeforeCapture?.Invoke();
        return Task.FromResult(Snapshot ?? throw new InvalidDataException("内容视觉树缺失。"));
    }
}

internal sealed class TestImporter : IImageImportDispatcher
{
    public int Opens { get; private set; }
    public bool Fail { get; set; }

    public Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct)
    {
        Opens++;
        if (Fail)
            throw new InvalidDataException("损坏的候选文件。");
        var pixels = PersistenceFixture.Pixels;
        return Task.FromResult<ImportedImage>(new ImportedDocument(
            new ImageInfo(pixels.Width, pixels.Height, 0, 0), request.Path, pixels, [], new Dpi(96, 96),
            false, false, false, null));
    }
}

internal sealed class FaultFiles : ISaveFileSystem
{
    private readonly SaveFileSystem _actual = new();

    public Action<string>? BeforeCreate { get; set; }
    public Action<string>? BeforeOpenRead { get; set; }
    public Action<string>? BeforeStamp { get; set; }
    public Action? BeforeFlush { get; set; }
    public Action? BeforeMove { get; set; }
    public Action? BeforeReplace { get; set; }
    public Action? AfterCommit { get; set; }

    public FileStamp? GetStamp(string path)
    {
        BeforeStamp?.Invoke(path);
        return _actual.GetStamp(path);
    }

    public Stream CreateTemp(string path)
    {
        BeforeCreate?.Invoke(path);
        return _actual.CreateTemp(path);
    }

    public Stream OpenRead(string path)
    {
        BeforeOpenRead?.Invoke(path);
        return _actual.OpenRead(path);
    }

    public void FlushToDisk(Stream stream)
    {
        BeforeFlush?.Invoke();
        _actual.FlushToDisk(stream);
    }

    public void MoveNew(string temporary, string target)
    {
        BeforeMove?.Invoke();
        _actual.MoveNew(temporary, target);
        AfterCommit?.Invoke();
    }

    public void Replace(string temporary, string target)
    {
        BeforeReplace?.Invoke();
        _actual.Replace(temporary, target);
        AfterCommit?.Invoke();
    }

    public void Delete(string path) => _actual.Delete(path);
}

internal sealed class TestCodec : IFtifCodec
{
    public TiffKind Kind { get; set; } = TiffKind.Lv6;
    public FtifReadResult? Project { get; set; }
    public PixelBuffer? Thumbnail { get; set; }
    public int ProjectReads { get; private set; }
    public int CompositeReads { get; private set; }
    public int ThumbnailReads { get; private set; }
    public int PlainReads { get; private set; }
    public Action<string>? DuringEncode { get; set; }
    public Func<Manifest, Manifest>? OnVerify { get; set; }

    public TiffKind Probe(Stream input) => Kind;

    public FtifReadResult Read(Stream input, CancellationToken ct)
    {
        ProjectReads++;
        return Project ?? throw new InvalidDataException();
    }

    public PixelBuffer ReadComposite(Stream input, CancellationToken ct)
    {
        CompositeReads++;
        return Project?.Composite ?? throw new InvalidDataException();
    }

    public PixelBuffer? TryReadThumbnail(Stream input, CancellationToken ct)
    {
        ThumbnailReads++;
        return Thumbnail;
    }

    public PixelBuffer ReadFirstPage(Stream input, out Dpi dpi, CancellationToken ct)
    {
        PlainReads++;
        dpi = new Dpi(110, 125);
        Span<byte> magic = stackalloc byte[4];
        input.ReadExactly(magic);
        if (!magic.SequenceEqual("FLAT"u8))
            return PersistenceFixture.Pixels;
        return ReadPixels(new BinaryReader(input, Encoding.UTF8, leaveOpen: true));
    }

    public Manifest Write(Stream output, FtifDocument document, CancellationToken ct) =>
        WriteDocument(output, document, DuringEncode);

    public Manifest ExpectedManifest(FtifDocument document, CancellationToken ct) =>
        ManifestFor(document.Composite, document.BaseImage, document.TraceUtf8.Span);

    public Manifest Verify(Stream input, CancellationToken ct)
    {
        var manifest = ReadDocument(input);
        return OnVerify?.Invoke(manifest) ?? manifest;
    }

    public void WriteFlat(Stream output, PixelBuffer composite, Dpi dpi, CancellationToken ct)
    {
        output.Write("FLAT"u8);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        WritePixels(writer, composite);
    }

    internal static Manifest WriteDocument(Stream output, FtifDocument document, Action<string>? fault = null)
    {
        // 替身写出可独立复读的完整格式，用以验证事务时序与故障边界。
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write("事务夹具");
        WritePage("主图", document.Composite);
        WritePage("底图", document.BaseImage);
        WritePage("缩略图", document.Thumbnail);
        writer.Write(document.TraceUtf8.Length);
        writer.Write(document.TraceUtf8.Span);
        fault?.Invoke("关闭");
        return ManifestFor(document.Composite, document.BaseImage, document.TraceUtf8.Span);

        void WritePage(string name, PixelBuffer pixels)
        {
            fault?.Invoke(name + "首条带");
            WritePixels(writer, pixels);
            fault?.Invoke(name + "末条带");
            fault?.Invoke(name + "目录");
        }
    }

    internal static Manifest ReadDocument(Stream input)
    {
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        Assert.Equal("事务夹具", reader.ReadString());
        var composite = ReadPixels(reader);
        var source = ReadPixels(reader);
        var thumb = ReadPixels(reader);
        Assert.Equal(PixelLayout.Rgb24, thumb.Layout);
        int traceLength = reader.ReadInt32();
        byte[] trace = reader.ReadBytes(traceLength);
        Assert.Equal(traceLength, trace.Length);
        Assert.Equal(input.Length, input.Position);
        PersistenceFixture.Serializer.Deserialize(trace, new TraceCanvas(source.Width, source.Height), new FtifLimits());
        return ManifestFor(composite, source, trace);
    }

    private static Manifest ManifestFor(PixelBuffer composite, PixelBuffer source, ReadOnlySpan<byte> trace) =>
        new(1, [source.Width, source.Height], source.ComputeSha256(),
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(trace)), composite.ComputeSha256());

    private static void WritePixels(BinaryWriter writer, PixelBuffer pixels)
    {
        writer.Write(pixels.Width);
        writer.Write(pixels.Height);
        writer.Write((int)pixels.Layout);
        writer.Write(pixels.Stride);
        for (int y = 0; y < pixels.Height; y++)
            writer.Write(pixels.GetRow(y));
    }

    private static PixelBuffer ReadPixels(BinaryReader reader)
    {
        int width = reader.ReadInt32();
        int height = reader.ReadInt32();
        var layout = (PixelLayout)reader.ReadInt32();
        int stride = reader.ReadInt32();
        return new PixelBuffer(width, height, layout, reader.ReadBytes(stride * height));
    }
}
