using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Infrastructure;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

[Collection(SettingsDiagnosticCollection.Name)]
public sealed class BrowserTransferTests
{
    private static readonly string?[] SingleTmpPngPath = ["/tmp/a.png"];
    private static readonly string[] WholeBatchSourceNames = ["new.png", "a.png", "b.png"];

    [Theory]
    [InlineData(true, false, false, "Copy")]
    [InlineData(false, false, false, "Copy")]
    [InlineData(true, true, false, "Copy")]
    [InlineData(false, false, true, "Move")]
    [InlineData(true, true, true, "Copy")]
    public void VolumeAndModifierDecision(bool sameVolume, bool ctrl, bool shift, string expected) =>
        Assert.Equal(expected, BrowserTransferService.Decide(sameVolume, BrowserTransferService.RequestedMode(ctrl, shift)).ToString());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void R5DefaultDragBetweenDirectoriesCopies(bool sameVolume) =>
        Assert.Equal(TransferMode.Copy, BrowserTransferService.Decide(sameVolume, TransferMode.Automatic));

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(7)]
    public void R5MoveBitIsNeverTreatedAsCopy(int effect) =>
        Assert.Equal(TransferMode.Move, ExternalTransferPlatform.ParsePreferredEffect(effect));

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(7)]
    public void R5NativeMoveEffectRejectsBeforeReadingFileList(int effect)
    {
        int reads = 0;
        var error = Assert.Throws<IOException>(() => ExternalTransferPlatform.ReadValidatedClipboard(
            true, true, effect, () => 9, () => { reads++; return ["a.png"]; }));
        Assert.Equal(Strings.Transfer_CutUnsupported, error.Message);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task R5ExistingTargetCannotBeReplacedByLegacyChoice()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string target = files.Add("to/a.png", [9]);
        var before = FileObjectId.Read(target);
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], Path.GetDirectoryName(target)!,
            TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.KeepBoth),
            TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(before, FileObjectId.Read(target));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(target)!), path => path.EndsWith(".bak", StringComparison.CurrentCulture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R5CopyBatchPreservesSourceAlreadyAtDestination(bool reverse)
    {
        using var files = new BrowserTestFiles();
        string external = files.Add("from/a.png", [1]);
        string inTarget = files.Add("to/a.png", [2]);
        var id = FileObjectId.Read(inTarget);
        TransferItem[] items = reverse ? [new(inTarget), new(external)] : [new(external), new(inTarget)];
        var result = await new BrowserTransferService().ExecuteAsync(items, Path.GetDirectoryName(inTarget)!,
            TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.KeepBoth), TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Completed.Count);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(external));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(inTarget));
        Assert.Equal(id, FileObjectId.Read(inTarget));
        Assert.Equal(3, Directory.GetFiles(Path.GetDirectoryName(inTarget)!).Length);
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(inTarget)!), path => path.EndsWith(".bak", StringComparison.CurrentCulture));
    }

    [Fact]
    public async Task R5FinalPublicationCannotOverwriteRacingFile()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        string target = Path.Combine(directory, "a.png");
        var service = new BrowserTransferService { OnStage = stage => { if (stage == "commit") File.WriteAllBytes(target, [7]); } };
        var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Copy, _ => false,
            UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Single(result.Skipped);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new[] { target }, Directory.GetFiles(directory));
    }

    [Fact]
    public async Task R5LinuxPublicationMustPreserveFileCreatedAtNativeRename()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/r5-review-race.png", [1]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        string target = Path.Combine(directory, "r5-review-race.png");
        // 与并发测试探针一样，在最后一次身份检查后、实际系统调用前抢占目标。
        var service = new BrowserTransferService { BeforeRename = path => File.WriteAllBytes(path, [7]) };
        var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Copy, _ => false,
            UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(target));
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_TargetChanged, Assert.Single(result.Skipped));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new[] { target }, Directory.GetFiles(directory));
    }

    [Fact]
    public async Task R5HardLinkToSourceIsNeverOverwritten()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [4, 5]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        string target = Path.Combine(directory, "a.png");
        Assert.Equal(0, BrowserTransferTestNativeMethods.LinkForTest(source, target));
        var id = FileObjectId.Read(source);
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], directory, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Single(result.Written);
        Assert.Equal(id, FileObjectId.Read(source));
        Assert.Equal(id, FileObjectId.Read(target));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(Path.Combine(directory, "a - 副本.png")));
    }

    /// <summary>
    /// 暂存创建替身，与原生相对创建同形：只凭传入的目录句柄和单段叶文件名独占新建，并记录每次调用的形状。
    /// Linux 的目录句柄按 /proc/self/fd 解析到已持有的目录对象后再拼单段名，不经过显示路径；其他平台按目录路径独占创建，形状断言不变。
    /// </summary>
    private sealed class RelativeCreateForTest(string directoryPath, Action<string>? beforeCreate = null)
    {
        private readonly object _gate = new();
        internal List<(SafeFileHandle Directory, string Name)> Calls { get; } = [];

        internal SafeFileHandle Create(SafeFileHandle directory, string name)
        {
            lock (_gate) Calls.Add((directory, name));
            beforeCreate?.Invoke(name);
            if (directory.IsInvalid || directory.IsClosed)
                throw new InvalidOperationException("目录句柄无效。");
            if (Path.GetFileName(name) != name || name.Contains('\\') || name.Contains('/') || name.Contains(':')
                || name.Contains('\0'))
                throw new InvalidOperationException("不是单段叶文件名。");
            bool addedRef = false;
            directory.DangerousAddRef(ref addedRef);
            try
            {
                string path = OperatingSystem.IsLinux()
                    ? $"/proc/self/fd/{directory.DangerousGetHandle()}/{name}"
                    : Path.Combine(directoryPath, name);
                try { return OpenExclusive(path); }
                catch (IOException ex) when (ex.HResult == unchecked((int)0x800700B7))
                {
                    // 已有同名项时独占创建失败，与原生 0xC0000035 同义。
                    throw TransferNtApi.MapStatus(TransferNtApi.StatusObjectNameCollision);
                }
            }
            finally
            {
                if (addedRef) directory.DangerousRelease();
            }
        }

        private static SafeFileHandle OpenExclusive(string path) =>
            File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
    }

    [Fact]
    public async Task R5ConflictChoiceNumbersPastConcurrentOccupant()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string original = files.Add("to/a.png", [9]);
        string directory = Path.GetDirectoryName(original)!;
        string occupied = Path.Combine(directory, "a - 副本.png");
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], directory, TransferMode.Copy,
            _ => false, _ => { File.WriteAllBytes(occupied, [7]); return Task.FromResult(TransferConflictChoice.KeepBoth); },
            TestContext.Current.CancellationToken);
        Assert.Equal(Path.Combine(directory, "a - 副本 (2).png"), Assert.Single(result.Written).Target);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(original));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(occupied));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(result.Written[0].Target));
    }

    [Fact]
    public async Task R5ReadStreamRejectsAtoBtoARedirectWithSameStamp()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string dirA = Directory.CreateDirectory(Path.Combine(files.Directory, "dirA")).FullName;
        string dirB = Directory.CreateDirectory(Path.Combine(files.Directory, "dirB")).FullName;
        string fileA = Path.Combine(dirA, "a.png");
        string fileB = Path.Combine(dirB, "a.png");
        File.WriteAllBytes(fileA, [1, 2, 3, 4]);
        File.WriteAllBytes(fileB, [9, 8, 7, 6]);
        var stamp = File.GetLastWriteTimeUtc(fileA);
        File.SetLastWriteTimeUtc(fileB, stamp);
        string linkDir = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "src"), dirA).FullName;
        string source = Path.Combine(linkDir, "a.png");
        string destDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        int reads = 0;
        var service = new BrowserTransferService(
            readFileId: path =>
            {
                var id = FileObjectId.Read(path);
                if (path == source && ++reads == 2)
                {
                    Directory.Delete(linkDir);
                    Directory.CreateSymbolicLink(linkDir, dirB);
                }
                return id;
            },
            copy: async (input, output, ct) =>
            {
                // Restore symlink back to A after OpenRead has opened B.
                Directory.Delete(linkDir);
                Directory.CreateSymbolicLink(linkDir, dirA);
                await input.CopyToAsync(output, ct);
            });
        var result = await service.ExecuteAsync([new(source)], destDir, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CopySourceChanged, Assert.Single(result.Skipped));
        Assert.Empty(Directory.GetFiles(destDir));
    }

    [Fact]
    public async Task R5UnknownSourceIdentityIsRejected()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2, 3]);
        string destDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var service = new BrowserTransferService(readFileId: _ => null);
        var result = await service.ExecuteAsync([new(source)], destDir, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.DoesNotContain("{", Assert.Single(result.Skipped));
        Assert.Empty(Directory.GetFiles(destDir));
    }

    [Fact]
    public async Task R5PhysicalDirectoryBindingNeverWritesToSubstituteDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2, 3]);
        string destDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        string movedDir = Path.Combine(files.Directory, "to.moved");
        var service = new BrowserTransferService(copy: async (input, output, ct) =>
        {
            Directory.Move(destDir, movedDir);
            Directory.CreateDirectory(destDir);
            await input.CopyToAsync(output, ct);
        });
        var result = await service.ExecuteAsync([new(source)], destDir, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_DirectoryChanged, Assert.Single(result.Skipped));
        Assert.Empty(Directory.GetFileSystemEntries(destDir));
        Assert.Empty(Directory.GetFileSystemEntries(movedDir));
    }

    [Fact]
    public void R5DelayedRenderingAdvancesSequenceBeforeBaselineCapture()
    {
        uint seq = 9;
        var state = ExternalTransferPlatform.ReadValidatedClipboard(
            hasEffect: true, readable: true, effect: 1,
            sequence: () => seq,
            paths: () => { seq++; return ["/tmp/a.png"]; });
        Assert.Equal(10u, state.Sequence);
        Assert.Equal(SingleTmpPngPath, state.FilePaths);
    }

    [Fact]
    public async Task R5FirstItemCancelWithCleanupFailurePreservesLeftoverTempAndWarningTone()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2, 3]);
        string destDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        using var cts = new CancellationTokenSource();
        var service = new BrowserTransferService(
            copy: (_, _, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); },
            deleteTemporary: _ => throw new UnauthorizedAccessException("cleanup-denied"));
        var result = await service.ExecuteAsync([new(source)], destDir, TransferMode.Copy,
            _ => false, UnexpectedConflict, cts.Token);
        Assert.True(result.Cancelled);
        Assert.Single(result.LeftoverTemps);
        var toast = FileOutcomeToasts.Transferred(result, destDir);
        Assert.Equal(Lv6.Remark.Presentation.Theming.EditorIcons.Warning, toast.Icon);
        Assert.Equal(ToastTone.Warning, toast.Tone);
        Assert.Contains(result.LeftoverTemps[0], toast.Text);
    }

    [Fact]
    public async Task R5MoveRequestRejectsBeforeConflictOrDiskChanges()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/image.png", [1]);
        string existing = files.Add("to/image.png", [2]);
        int prompts = 0;
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], Path.GetDirectoryName(existing)!,
            TransferMode.Move, _ => false, _ => { prompts++; return Task.FromResult(TransferConflictChoice.KeepBoth); },
            TestContext.Current.CancellationToken);
        Assert.Equal(0, prompts);
        Assert.Empty(result.Completed);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(existing));
    }

    [Fact]
    public async Task SameDirectoryIgnoresMoveAndNumbersCopies()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("image.PNG", [7]);
        var service = new BrowserTransferService();
        var result = await Run(TransferMode.Automatic);
        Assert.Equal(Strings.Transfer_SameFolder, Assert.Single(result.Skipped));
        Assert.Equal(Path.Combine(files.Directory, "image - 副本.PNG"), Assert.Single((await Run(TransferMode.Copy)).Completed).Target);
        Assert.Equal(Path.Combine(files.Directory, "image - 副本 (2).PNG"), Assert.Single((await Run(TransferMode.Copy)).Completed).Target);
        Assert.True(File.Exists(source));

        Task<TransferResult> Run(TransferMode mode) => service.ExecuteAsync([new(source)], files.Directory,
            mode, _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("Overwrite", 2, 3)]
    [InlineData("OverwriteAll", 2, 3)]
    [InlineData("Skip", 2, 1)]
    [InlineData("SkipAll", 2, 1)]
    [InlineData("Stop", 1, 0)]
    public async Task ResolvesWholeBatchBeforeWriting(string choice, int prompts, int completed)
    {
        using var files = new BrowserTestFiles();
        var sources = WholeBatchSourceNames
            .Select(name => new TransferItem(files.Add("from/" + name, [8]))).ToArray();
        string old = files.Add("to/a.png", [1]);
        files.Add("to/b.png", [1]);
        string target = Path.GetDirectoryName(old)!;
        int asked = 0;
        var result = await new BrowserTransferService().ExecuteAsync(sources, target, TransferMode.Copy, _ => false,
            _ => { asked++; return Task.FromResult(choice switch { "Overwrite" or "OverwriteAll" => TransferConflictChoice.KeepBoth, "Skip" or "SkipAll" => TransferConflictChoice.Skip, _ => TransferConflictChoice.Cancel }); }, TestContext.Current.CancellationToken);
        Assert.Equal(prompts, asked);
        Assert.Equal(completed, result.Completed.Count);
        Assert.Equal(choice == "Stop", result.Cancelled);
        Assert.Equal(completed > 0, File.Exists(Path.Combine(target, "new.png")));
        Assert.Equal(1, File.ReadAllBytes(old)[0]);
        if (completed == 3) Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(Path.Combine(target, "a - 副本.png")));
        Assert.Equal(3, sources.Count(s => File.Exists(s.Path)));
    }

    [Fact]
    public async Task MixedBatchReportsUnsupportedFolderAndProtectedSourceAndTarget()
    {
        using var files = new BrowserTestFiles();
        string targetFile = files.Add("to/c.png", [9]);
        string protectedSource = files.Add("from/b.png");
        TransferItem[] items = [new(files.Add("from/a.ftif")), new(protectedSource), new(files.Add("from/c.png")),
            new(files.Add("from/notes.txt")), new(files.Directory, true)];
        var result = await new BrowserTransferService().ExecuteAsync(items, Path.GetDirectoryName(targetFile)!,
            TransferMode.Copy, path => path == protectedSource || path == targetFile, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Completed.Count);
        Assert.Equal(3, result.Skipped.Count);
        Assert.Contains(Strings.Transfer_Unsupported, result.Skipped);
        Assert.Contains(Strings.Transfer_Folder, result.Skipped);
        Assert.Equal(1, result.Skipped.Count(x => x == Strings.Transfer_InUse));
        Assert.True(File.Exists(protectedSource));
        Assert.Equal(9, File.ReadAllBytes(targetFile)[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CrossVolumeCopyRetainsSourceOnSuccessAndFailure(bool fail)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("source.png", [3]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "target")).FullName;
        var service = new BrowserTransferService((_, _) => false, async (input, output, ct) =>
        {
            await input.CopyToAsync(output, ct);
            if (fail) throw new IOException("测试写入失败");
        });
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        TransferResult result;
        using (DiagnosticsSinkScope.Install(events.Enqueue))
        {
            result = await service.ExecuteAsync([new(source)], target, TransferMode.Copy,
                _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        }
        Assert.True(File.Exists(source));
        if (fail)
        {
            Assert.Equal(Strings.Transfer_IoFailed, Assert.Single(result.Skipped));
            Assert.Contains(events, e => e.Level == EditorDiagnosticLevel.Warning && e.ExceptionMessage == "测试写入失败");
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            Assert.Equal(3, File.ReadAllBytes(source)[0]);
        }
        else
        {
            Assert.Equal(3, File.ReadAllBytes(Assert.Single(result.Completed).Target)[0]);
            Assert.Single(Directory.GetFiles(target));
        }
    }

    [Fact]
    public void NonWindowsClipboardAndButtonsHaveDeterministicDefaults()
    {
        if (OperatingSystem.IsWindows()) return;
        var platform = new ExternalTransferPlatform();
        Assert.False(platform.IsRightButtonDown());
        Assert.Equal(new ClipboardTransferState(TransferMode.Copy, 0), platform.ReadClipboardState());
        Assert.Equal(0u, platform.ClipboardSequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchCopiesSameNameWithoutDeletingEitherSource(bool existingTarget)
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("one/image.png", [1]);
        string second = files.Add("two/image.png", [2]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        if (existingTarget) files.Add("to/image.png", [9]);
        int prompts = 0;
        var result = await new BrowserTransferService().ExecuteAsync([new(first), new(second)], target,
            TransferMode.Copy, _ => false, _ =>
            {
                prompts++;
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Completed.Count);
        Assert.True(result.AllSucceeded);
        Assert.Empty(result.Skipped);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Equal(new byte[] { existingTarget ? (byte)9 : (byte)1 }, File.ReadAllBytes(Path.Combine(target, "image.png")));
        Assert.Equal(new byte[] { existingTarget ? (byte)1 : (byte)2 }, File.ReadAllBytes(Path.Combine(target, "image - 副本.png")));
        if (existingTarget) Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(target, "image - 副本 (2).png")));
        Assert.Equal(existingTarget ? 2 : 0, prompts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LaterPromptCannotAuthorizeReplacementOfChangedTarget(bool matchOriginalStamp)
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("from/a.png", [1]);
        string second = files.Add("from/b.png", [2]);
        string a = files.Add("to/a.png", [3]);
        string b = files.Add("to/b.png", [4]);
        byte[] replacement = matchOriginalStamp ? [5] : [5, 6];
        var result = await new BrowserTransferService().ExecuteAsync([new(first), new(second)], Path.GetDirectoryName(a)!,
            TransferMode.Copy, _ => false, path =>
            {
                if (path == b)
                {
                    string next = files.Add("replacement", replacement);
                    if (matchOriginalStamp) File.SetLastWriteTimeUtc(next, File.GetLastWriteTimeUtc(a));
                    File.Move(next, a, true);
                }
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Equal(replacement, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(first));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(b));
        Assert.Equal(second, Assert.Single(result.Completed).Source);
        Assert.Equal(Strings.Transfer_TargetChanged, Assert.Single(result.Skipped));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(a)!, "a - 副本.png")));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(b)!, "b - 副本.png")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverwriteAllDoesNotCoverLaterTargetChanges(bool previouslyExisted)
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("from/a.png", [1]);
        string second = files.Add("from/b.png", [2]);
        string a = files.Add("to/a.png", [3]);
        string directory = Path.GetDirectoryName(a)!;
        string b = Path.Combine(directory, "b.png");
        if (previouslyExisted) files.Add("to/b.png", [4]);
        var result = await new BrowserTransferService().ExecuteAsync([new(first), new(second)], directory,
            TransferMode.Copy, _ => false, path =>
            {
                Assert.Equal(a, path);
                File.Move(files.Add("replacement", [7, 8]), b, true);
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(b));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(second));
        Assert.Equal(first, Assert.Single(result.Completed).Source);
        Assert.Equal(Strings.Transfer_TargetChanged, Assert.Single(result.Skipped));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptCannotCopyAReplacementSource(bool promptOnEarlierItem)
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("from/a.png", [1]);
        string second = files.Add("from/b.png", [2]);
        string a = files.Add("to/a.png", [3]);
        string b = files.Add("to/b.png", [4]);
        var result = await new BrowserTransferService().ExecuteAsync([new(first), new(second)], Path.GetDirectoryName(a)!,
            TransferMode.Copy, _ => false, path =>
            {
                if (path == (promptOnEarlierItem ? a : b))
                    File.Move(files.Add("replacement", [7, 8]), second, true);
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(second));
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(second));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(b));
        Assert.Equal(first, Assert.Single(result.Completed).Source);
        Assert.Equal("源文件在确认期间已变化，未复制", Assert.Single(result.Skipped));
    }

    [Fact]
    public async Task CopyAndCleanupFailuresPreserveFirstCauseAndNameTheTemporaryFile()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/image.png", [1, 2, 3]);
        string dest = files.Add("to/image.png", [9]);
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        var service = new BrowserTransferService(copy: async (_, output, ct) =>
        {
            await output.WriteAsync(new byte[] { 1 }, ct);
            throw new IOException("original disk full", unchecked((int)0x80070070));
        }, deleteTemporary: _ => throw new UnauthorizedAccessException("cleanup denied"));
        var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(dest)!, TransferMode.Copy,
            _ => false, _ => Task.FromResult(TransferConflictChoice.KeepBoth), TestContext.Current.CancellationToken);

        string temp = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(dest)!, ".lv6-*.tmp"));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(temp));
        Assert.False(result.AllSucceeded);
        Assert.Empty(result.Completed);
        Assert.Equal("磁盘空间不足", Assert.Single(result.Skipped));
        Assert.Contains(temp, FileOutcomeToasts.Transferred(result, Path.GetDirectoryName(dest)!).Text);
        // 核验两条故障期间，后台线程仍可能向同一诊断接收端写入。
        using (var reading = events.GetEnumerator())
        {
            Assert.True(reading.MoveNext());
            await Task.Run(() => EditorServices.ReportInformation(nameof(BrowserTransferTests), "并发日志样本"),
                TestContext.Current.CancellationToken);
            Assert.True(reading.MoveNext());
        }
        Assert.Contains(events, e => e.Level == EditorDiagnosticLevel.Warning &&
            e.ExceptionMessage == "cleanup denied" && e.Message.Contains(temp));
        Assert.Contains(events, e => e.Level == EditorDiagnosticLevel.Warning && e.ExceptionMessage == "original disk full");
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(dest));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
    }

    [Fact]
    public async Task ProtectionAcquiredDuringPromptBlocksCopy()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [5]);
        string target = files.Add("to/a.png", [9]);
        string copy = Path.Combine(Path.GetDirectoryName(target)!, "a - 副本.png");
        var session = new ImageSessionService();
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], Path.GetDirectoryName(target)!,
            TransferMode.Copy, p => session.PendingOpenPath == p, _ =>
            {
                session.BeginOpen(copy);
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_InUse, Assert.Single(result.Skipped));
        Assert.Empty(result.Completed);
        Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task ProtectionAcquiredWhileCopyingBlocksPublication()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [5]);
        string target = files.Add("to/a.png", [9]);
        string copy = Path.Combine(Path.GetDirectoryName(target)!, "a - 副本.png");
        var session = new ImageSessionService();
        var service = new BrowserTransferService((_, _) => false, async (input, output, ct) =>
        {
            await input.CopyToAsync(output, ct);
            session.BeginOpen(copy);
        });
        var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(target)!,
            TransferMode.Copy, path => session.PendingOpenPath == path, _ => Task.FromResult(TransferConflictChoice.KeepBoth),
            TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_InUse, Assert.Single(result.Skipped));
        Assert.Empty(result.Completed);
        Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(new[] { target }, Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [Fact]
    public async Task CopyAcrossMountsPreservesSource()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("image.png", [4, 5]);
        string directory = Directory.CreateDirectory(Path.Combine("/dev/shm", $"lv6-transfer-{Guid.NewGuid():N}")).FullName;
        try
        {
            var srcId = FileObjectId.Read(source);
            var dirId = FileObjectId.Read(directory);
            if (srcId?.Volume == dirId?.Volume) return;
            int copies = 0;
            var service = new BrowserTransferService(copy: async (input, output, ct) =>
            {
                copies++;
                Assert.True(File.Exists(source));
                Assert.Empty(Directory.GetFiles(directory, "*.png"));
                await input.CopyToAsync(output, ct);
            });
            var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Automatic,
                _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
            Assert.Equal(1, copies);
            Assert.True(File.Exists(source));
            Assert.Equal(new byte[] { 4, 5 }, File.ReadAllBytes(Assert.Single(result.Completed).Target));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    public void PreferredEffectDetectsMoveBit(int value, bool move) =>
        Assert.Equal(move ? TransferMode.Move : TransferMode.Copy, ExternalTransferPlatform.ParsePreferredEffect(value));

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(0u, 9u)]
    [InlineData(9u, 0u)]
    [InlineData(9u, 9u)]
    [InlineData(9u, 10u)]
    public void MoveIntentRejectsForAnySequence(uint expected, uint current)
    {
        int reads = 0;
        var ex = Assert.Throws<IOException>(() => ExternalTransferPlatform.ReadValidatedClipboard(
            true, true, 2, () => expected == current ? expected : current, () => { reads++; return []; }));
        Assert.Equal(Strings.Transfer_CutUnsupported, ex.Message);
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData("permission", "Transfer_Permission")]
    [InlineData("space", "Transfer_DiskFull")]
    [InlineData("sharing", "Transfer_Sharing")]
    [InlineData("missing", "Transfer_Missing")]
    [InlineData("long", "Transfer_PathTooLong")]
    [InlineData("other", "Transfer_IoFailed")]
    public async Task FileFailuresUseChineseReasonsAndLogTheOriginal(string category, string resource)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [5]);
        string target = files.Add("to/a.png", [9]);
        const string raw = "native failure detail";
        Exception failure = category switch
        {
            "permission" => new UnauthorizedAccessException(raw),
            "space" => new IOException(raw, unchecked((int)0x80070070)),
            "sharing" => new IOException(raw, unchecked((int)0x80070020)),
            "missing" => new FileNotFoundException(raw),
            "long" => new PathTooLongException(raw),
            _ => new IOException(raw)
        };
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        try
        {
            var service = new BrowserTransferService(copy: (_, _, _) => throw failure);
            var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(target)!, TransferMode.Copy,
                _ => false, _ => Task.FromResult(TransferConflictChoice.KeepBoth), TestContext.Current.CancellationToken);
            string reason = Assert.Single(result.Skipped);
            Assert.DoesNotContain(raw, reason);
            Assert.Equal(Strings.ResourceManager.GetString(resource), reason);
            Assert.Contains(events, e => e.Level == EditorDiagnosticLevel.Warning && e.ExceptionMessage == raw &&
                e.Message.Contains(source) && e.Message.Contains(Path.Combine(Path.GetDirectoryName(target)!, "a - 副本.png")));
        }
        finally { diagnosticsScope.Dispose(); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CutRetryRequiresFirstAndCurrentObjectIds(bool knownFirst, bool knownAgain)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string target = files.Add("to/a.png", [9]);
        int probes = 0, conflicts = 0;
        var service = new BrowserTransferService(readFileId: path =>
        {
            probes++;
            return knownFirst && knownAgain ? FileObjectId.Read(path) : null;
        });
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(target)!, TransferMode.Move,
                _ => false, _ => { conflicts++; return Task.FromResult(TransferConflictChoice.KeepBoth); },
                TestContext.Current.CancellationToken);
            Assert.Empty(result.Written);
            Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        }
        Assert.Equal(0, probes);
        Assert.Equal(0, conflicts);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("protected")]
    [InlineData("missing")]
    public async Task CutRequestRejectsBeforeExaminingSources(string firstOutcome)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string target = files.Add("to/a.png", [9]);
        if (firstOutcome == "missing") File.Move(source, source + ".saved");
        int reads = 0, prompts = 0;
        var service = new BrowserTransferService(readFileId: _ => { reads++; throw new IOException(); });
        var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(target)!, TransferMode.Move,
            _ => { reads++; return firstOutcome == "protected"; },
            _ => { prompts++; return Task.FromResult(TransferConflictChoice.Cancel); }, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Equal(0, reads);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(firstOutcome == "missing" ? source + ".saved" : source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutRequestRejectsMissingOrFolderSlot(bool becomesFolder)
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("from/a.png", [1]);
        string b = files.Add("from/b.png", [2]);
        string target = files.Add("to/a.png", [9]);
        File.Move(a, a + ".saved");
        if (becomesFolder) Directory.CreateDirectory(a);
        TransferItem[] items = becomesFolder ? [new(a, Folder: true), new(b)] : [new(b)];
        var result = await new BrowserTransferService().ExecuteAsync(items, Path.GetDirectoryName(target)!,
            TransferMode.Move, _ => throw new InvalidOperationException(), UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(a + ".saved"));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(b));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task HoverIsolatesUnresolvablePathsAndDropReportsEachFailure()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string valid = files.Add("from/valid.png", [8]);
        string from = Path.GetDirectoryName(valid)!;
        string loop = File.CreateSymbolicLink(Path.Combine(from, "loop.png"), "loop.png").FullName;
        string tooLong = Path.Combine(from, new string('n', 280) + ".png");
        string denied = files.Add("private/locked.png", [3]);
        string restricted = Path.GetDirectoryName(denied)!;
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        var cache = new BrowserHoverCache();
        var service = new BrowserTransferService((path, _) => path == denied && File.Exists(denied)
            ? throw new UnauthorizedAccessException(denied) : true);
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        var permissions = File.GetUnixFileMode(restricted);
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        try
        {
            File.SetUnixFileMode(restricted, UnixFileMode.None);
            // 特权测试进程可绕过目录权限，用同一访问异常覆盖该环境。
            bool bypassesPermissions = File.Exists(denied);
            bool InUse(string path) => path == denied && bypassesPermissions
                ? throw new UnauthorizedAccessException(denied) : false;
            TransferItem[] items = [new(loop), new(denied), new(tooLong), new(valid)];
            Assert.Equal(TransferMode.Copy, service.Hover([new(loop)], directory, TransferMode.Copy, InUse, cache));
            foreach (string destination in new[] { directory, other, directory })
                Assert.Equal(TransferMode.Copy, service.Hover(items, destination, TransferMode.Copy, InUse, cache));
            var warning = Assert.Single(events, e => e.Level == EditorDiagnosticLevel.Warning && e.Message.Contains(loop));
            Assert.False(string.IsNullOrEmpty(warning.ExceptionMessage));

            // 已知候选决定效果，无法解析的源不会阻止有效复制。
            var mixedRoots = new BrowserTransferService((source, _) => source != loop);
            Assert.Equal(TransferMode.Copy, mixedRoots.Hover([new(loop), new(valid)], directory, TransferMode.Automatic, InUse));
            Assert.Equal(2, events.Count(e => e.Level == EditorDiagnosticLevel.Warning && e.Message.Contains(loop)));

            var result = await service.ExecuteAsync(items, directory, TransferMode.Copy, InUse,
                UnexpectedConflict, TestContext.Current.CancellationToken);
            Assert.Equal(valid, Assert.Single(result.Completed).Source);
            Assert.Equal(new[] { Strings.Transfer_IoFailed, Strings.Transfer_Permission, Strings.Transfer_PathTooLong },
                result.Skipped);
            Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(Path.Combine(directory, "valid.png")));
            Assert.Single(Directory.GetFiles(directory));
        }
        finally
        {
            File.SetUnixFileMode(restricted, permissions);
        }
    }

    [Fact]
    public void HoverCacheKeepsOnlySourcesAndCurrentDirectory()
    {
        using var files = new BrowserTestFiles();
        var items = Enumerable.Range(0, 32).Select(i => new TransferItem(files.Add($"from/{i}.png"))).ToArray();
        var cache = new BrowserHoverCache();
        var service = new BrowserTransferService();
        foreach (string name in new[] { "one", "two", "three", "one" })
        {
            string directory = Directory.CreateDirectory(Path.Combine(files.Directory, name)).FullName;
            Assert.Equal(TransferMode.Copy, service.Hover(items, directory, TransferMode.Copy, _ => false, cache));
            Assert.InRange(cache.Count, items.Length, 2 * items.Length);
        }
    }

    [Fact]
    public void HoverDirectoryChangeRetainsSourceAndRechecksReturningTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string original = files.Add("original.png");
        string target = files.Add("second/a.png");
        string source = Path.Combine(files.Directory, "a.png");
        File.CreateSymbolicLink(source, original);
        string firstDir = Directory.CreateDirectory(Path.Combine(files.Directory, "first")).FullName;
        string secondDir = Path.GetDirectoryName(target)!;
        var cache = new BrowserHoverCache();
        var service = new BrowserTransferService();
        TransferMode? Hover(string directory) => service.Hover([new(source)], directory, TransferMode.Automatic, _ => false, cache);
        Assert.Equal(TransferMode.Copy, Hover(firstDir));
        File.Delete(source);
        File.CreateSymbolicLink(source, target);
        Assert.Equal(TransferMode.Copy, Hover(secondDir));
        File.CreateSymbolicLink(Path.Combine(firstDir, "a.png"), original);
        Assert.Null(Hover(firstDir));
    }

    [Fact]
    public async Task ChangedLaterTargetIsSkippedBeforeItsConflictPrompt()
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("from/a.png", [1]);
        string second = files.Add("from/b.png", [2]);
        string a = files.Add("to/a.png", [3]);
        string b = files.Add("to/b.png", [4]);
        var prompts = new List<string>();
        var result = await new BrowserTransferService().ExecuteAsync([new(first), new(second)], Path.GetDirectoryName(a)!,
            TransferMode.Copy, _ => false, path =>
            {
                prompts.Add(path);
                if (path == a) File.Move(files.Add("replacement", [5]), b, true);
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { a }, prompts);
        Assert.Equal(first, Assert.Single(result.Completed).Source);
        Assert.Equal(Strings.Transfer_TargetChanged, Assert.Single(result.Skipped));
        Assert.True(File.Exists(first));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(a)!, "a - 副本.png")));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(second));
        Assert.Equal(new byte[] { 5 }, File.ReadAllBytes(b));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task MoveRejectsWithoutVolumeProbesOrSourceDeletion(bool sourceKnown, bool directoryKnown, bool refuseDelete)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        int reads = 0, staged = 0, prompts = 0;
        var service = new BrowserTransferService(readFileId: _ =>
            { reads++; return sourceKnown && directoryKnown ? new FileObjectId(42, 1, 0) : null; },
            copy: (_, _, _) => { staged++; throw new IOException(refuseDelete.ToString()); });
        var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Move, _ => false,
            _ => { prompts++; return Task.FromResult(TransferConflictChoice.KeepBoth); }, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Equal(0, reads);
        Assert.Equal(0, staged);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task MoveRetryRejectsWithoutExaminingEitherDirectory()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string other = files.Add("from/b.png", [2]);
        string old = files.Add("old/a.png", [9]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "new")).FullName;
        int probes = 0, prompts = 0;
        var service = new BrowserTransferService(readFileId: _ => { probes++; return null; });
        foreach (string target in new[] { Path.GetDirectoryName(old)!, directory })
        {
            var result = await service.ExecuteAsync([new(source), new(other)], target, TransferMode.Move,
                _ => { probes++; return false; }, _ => { prompts++; return Task.FromResult(TransferConflictChoice.Cancel); },
                TestContext.Current.CancellationToken);
            Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
            Assert.Empty(result.Written);
        }
        Assert.Equal(0, probes);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(other));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(old));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task RetargetingDirectoryDuringConflictKeepsAllUncommittedSources()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string a = files.Add("from/a.png", [1]);
        string b = files.Add("from/b.png", [2]);
        string old = files.Add("chosen/b.png", [9]);
        string chosen = Path.GetDirectoryName(old)!;
        string other = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        string alias = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "alias"), chosen).FullName;
        var result = await new BrowserTransferService().ExecuteAsync([new(a), new(b)], alias, TransferMode.Copy,
            _ => false, path =>
            {
                Assert.Equal(Path.Combine(alias, "b.png"), path);
                Directory.Delete(alias);
                Directory.CreateSymbolicLink(alias, other);
                return Task.FromResult(TransferConflictChoice.KeepBoth);
            }, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.False(result.AllSucceeded);
        Assert.Equal(2, result.Skipped.Count);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(b));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(old));
        Assert.Single(Directory.GetFiles(chosen));
        Assert.Empty(Directory.GetFiles(other));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StagingCleansActualDirectoryAfterRetarget(bool copyFails, bool cleanupDenied)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2]);
        string chosen = Directory.CreateDirectory(Path.Combine(files.Directory, "chosen")).FullName;
        string moved = Path.Combine(files.Directory, "renamed");
        string other = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        string alias = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "alias"), chosen).FullName;
        string tempName = "";
        var service = new BrowserTransferService((_, _) => false, async (input, output, ct) =>
        {
            if (copyFails) await output.WriteAsync(new byte[] { 1 }, ct);
            else await input.CopyToAsync(output, ct);
            tempName = Path.GetFileName(Assert.Single(Directory.GetFiles(chosen, ".lv6-*.tmp")));
            Directory.Delete(alias);
            Directory.Move(chosen, moved);
            Directory.CreateSymbolicLink(alias, other);
            File.WriteAllBytes(Path.Combine(other, tempName), [4]);
            if (copyFails) throw new IOException("stage full", unchecked((int)0x80070070));
        }, deleteTemporary: path =>
        {
            if (cleanupDenied) throw new UnauthorizedAccessException("cleanup denied");
            File.Delete(path);
        });
        var result = await service.ExecuteAsync([new(source)], alias, TransferMode.Copy, _ => false,
            UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.False(result.AllSucceeded);
        Assert.Empty(result.Written);
        string reason = Assert.Single(result.Skipped);
        if (copyFails) Assert.Equal(Strings.Transfer_DiskFull, reason);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(Path.Combine(other, tempName)));
        Assert.Single(Directory.GetFiles(other));
        if (cleanupDenied)
        {
            string actual = Assert.Single(Directory.GetFiles(moved));
            Assert.Equal(actual, Assert.Single(result.LeftoverTemps));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(actual));
        }
        else
        {
            Assert.Empty(Directory.GetFiles(moved));
            Assert.Empty(result.LeftoverTemps);
        }
    }

    [Fact]
    public async Task MoveRejectsBeforeFollowingRetargetedDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2]);
        string chosen = files.Add("chosen/a.png", [7]);
        string unrelated = files.Add("other/a.png", [8]);
        string alias = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "alias"), Path.GetDirectoryName(chosen)!).FullName;
        int reads = 0, prompts = 0;
        var service = new BrowserTransferService(readFileId: _ => { reads++; return null; });
        foreach (string directory in new[] { Path.GetDirectoryName(chosen)!, Path.GetDirectoryName(unrelated)! })
        {
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias, directory);
            var result = await service.ExecuteAsync([new(source)], alias, TransferMode.Move, _ => false,
                _ => { prompts++; return Task.FromResult(TransferConflictChoice.KeepBoth); }, TestContext.Current.CancellationToken);
            Assert.Empty(result.Written);
            Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        }
        Assert.Equal(0, reads);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(chosen));
        Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(unrelated));
    }

    [Fact]
    public async Task MissingTemporaryAtCleanupReportsItsCreationLocation()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "dest")).FullName;
        string temp = "";
        var service = new BrowserTransferService(copy: (_, output, _) =>
        {
            temp = ((FileStream)output).Name;
            File.Delete(temp);
            throw new IOException("write failed", unchecked((int)0x80070070));
        });
        var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Copy, _ => false,
            UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_DiskFull, Assert.Single(result.Skipped));
        Assert.Equal(temp, Assert.Single(result.LeftoverTemps));
        Assert.Empty(result.Written);
        Assert.Empty(Directory.GetFiles(directory));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
    }

    [Fact]
    public async Task CutRejectsBeforeCapturingUnreadableOriginal()
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("from/a.png", [1]);
        string b = files.Add("from/b.png", [2]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "dest")).FullName;
        int reads = 0;
        var service = new BrowserTransferService(readFileId: _ => { reads++; throw new UnauthorizedAccessException(); });
        var result = await service.ExecuteAsync([new(a), new(b)], directory, TransferMode.Move,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Equal(0, reads);
        Assert.Empty(result.Written);
        Assert.Empty(Directory.GetFiles(directory));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(b));
    }

    [Fact]
    public async Task SameDisplayPathMoveRejectsWithoutIdentityLookup()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "chosen")).FullName;
        string source = Path.Combine(directory, "loop.png");
        File.CreateSymbolicLink(source, source);
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], directory, TransferMode.Move,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Empty(result.Written);
        Assert.Equal(source, new FileInfo(source).LinkTarget);
        Assert.Single(Directory.GetFileSystemEntries(directory));
    }

    private static Task<TransferConflictChoice> UnexpectedConflict(string path) =>
        throw new InvalidOperationException(path);

    [Theory]
    [InlineData(80)]
    [InlineData(183)]
    public void R6DestinationExistsIsAConflict(int code) =>
        Assert.Equal(Strings.Transfer_TargetChanged,
            BrowserFileFailure.Reason(new IOException("exists", unchecked((int)0x80070000) | code)));

    [Fact]
    public async Task R6DirectoryIdUnavailableAfterBindingRejectsBeforeCreation()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        using var directory = BrowserTransferDirectory.Open(files.Directory);
        Assert.Equal(FileObjectId.Read(files.Directory), directory.Id);
        directory.ReadSelectionId = _ => null;
        directory.WrapOutput = (_, _) => throw new InvalidOperationException("unexpected creation");
        Assert.False(directory.StillSelected());
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], directory, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_DirectoryChanged, Assert.Single(result.Skipped));
        Assert.Empty(Directory.GetFiles(files.Directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R6WrapAndDiscardFailureReportsActualPath(bool argumentError)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        using var directory = BrowserTransferDirectory.Open(files.Directory);
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        directory.WrapOutput = (_, _) => throw (argumentError ? new ArgumentException("wrap") : new IOException("wrap"));
        directory.DiscardOutput = (_, _) => throw new UnauthorizedAccessException("discard");
        var result = await new BrowserTransferService().ExecuteAsync([new(source)], directory, TransferMode.Copy,
            _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
        string actual = Assert.Single(Directory.GetFiles(files.Directory));
        Assert.Equal(actual, Assert.Single(result.LeftoverTemps));
        Assert.Contains(actual, FileOutcomeToasts.Transferred(result, files.Directory).Text);
        Assert.Single(result.Skipped);
        Assert.Empty(result.Written);
        Assert.Contains(events, e => e.ExceptionMessage == "discard" && e.Message.Contains(actual));
        Assert.Contains(events, e => e.ExceptionMessage == "wrap");
    }

    [Fact]
    public void R6WindowsRequiresLocalVolumeBeforeStaging()
    {
        const string root = @"\\?\Volume{32bb34df-f498-48cc-9a35-68bbbeef5d93}\";
        foreach (string? path in new[] { null, @"\\server\share", @"\\?\UNC\server\share", @"Z:\images", @"\\?\Volume{invalid}\" })
        {
            var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                BrowserTransferDirectory.RequireLocalVolume(path, _ => 3));
            Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
        }
        Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
            BrowserTransferDirectory.RequireLocalVolume(root + "images", _ => 4));
        Assert.Equal(root + "images", BrowserTransferDirectory.RequireLocalVolume(root + "images", volume =>
        {
            Assert.Equal(root, volume);
            return 3;
        }));
    }

    [Fact]
    public void R7OpenWithExpectedIdRejectsReplacementAndMissingIdentity()
    {
        using var files = new BrowserTestFiles();
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "target")).FullName;
        var displayedId = FileObjectId.Read(target);
        Assert.NotNull(displayedId);

        // 缺少选择时点身份时保守拒绝，不退回纯路径绑定。
        var missingEx = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
            BrowserTransferDirectory.Open(new BrowserTargetDirectory(target, null)));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(missingEx));

        // 目录被同名新实体替换时，首次打开即拒绝且不绑定替入目录。
        string original = target + "-original";
        Directory.Move(target, original);
        Directory.CreateDirectory(target);
        var mismatchEx = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
            BrowserTransferDirectory.Open(new BrowserTargetDirectory(target, displayedId)));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(mismatchEx));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(original));

        // 传入刷新后的新身份则绑定成功。
        using var bound = BrowserTransferDirectory.Open(new BrowserTargetDirectory(target, FileObjectId.Read(target)));
        Assert.Equal(FileObjectId.Read(target), bound.Id);
    }

    [Fact]
    public void R7TransferNtApiLayoutsAndRelativeNameValidation()
    {
        // x64 原生结构尺寸与字段偏移契约。
        if (IntPtr.Size == 8)
        {
            Assert.Equal(16, Marshal.SizeOf<TransferNtApi.UnicodeString>());
            Assert.Equal(8, (int)Marshal.OffsetOf<TransferNtApi.UnicodeString>(nameof(TransferNtApi.UnicodeString.Buffer)));
            Assert.Equal(48, Marshal.SizeOf<TransferNtApi.ObjectAttributes>());
            Assert.Equal(8, (int)Marshal.OffsetOf<TransferNtApi.ObjectAttributes>(nameof(TransferNtApi.ObjectAttributes.RootDirectory)));
            Assert.Equal(16, (int)Marshal.OffsetOf<TransferNtApi.ObjectAttributes>(nameof(TransferNtApi.ObjectAttributes.ObjectName)));
            Assert.Equal(24, (int)Marshal.OffsetOf<TransferNtApi.ObjectAttributes>(nameof(TransferNtApi.ObjectAttributes.Attributes)));
            Assert.Equal(16, Marshal.SizeOf<TransferNtApi.IoStatusBlock>());
        }

        // 单段叶文件名校验。
        foreach (string valid in new[] { ".lv6-0123456789abcdef.tmp", "截图 - 副本 (2).png", "a.ftif" })
            TransferNtApi.ValidateRelativeName(valid);
        foreach (string invalid in new[] { "", ".", "..", @"sub\a.png", "sub/a.png", @"C:\a.png", "a.png:stream", "a\0b.png" })
            Assert.Throws<ArgumentException>(() => TransferNtApi.ValidateRelativeName(invalid));

        // FILE_RENAME_INFORMATION (x64) 字节布局验证：ReplaceIfExists=0、RootDirectory=dirHandle、UTF-16LE + NUL。
        nint fakeHandle = IntPtr.Size == 8 ? unchecked((nint)0x123456789ABCDEF0L) : (nint)0x12345678;
        const string leafName = "目标 - 副本.png";
        byte[] expectedNameBytes = Encoding.Unicode.GetBytes(leafName);
        byte[] buffer = TransferNtApi.BuildRenameBuffer(fakeHandle, leafName, replaceIfExists: false);
        Assert.Equal(20 + expectedNameBytes.Length + 2, buffer.Length);
        Assert.Equal(0, buffer[0]);
        for (int i = 1; i < 8; i++) Assert.Equal(0, buffer[i]);
        Assert.Equal((long)fakeHandle, BitConverter.ToInt64(buffer, 8));
        Assert.Equal(expectedNameBytes.Length, BitConverter.ToInt32(buffer, 16));
        Assert.Equal(expectedNameBytes, buffer.AsSpan(20, expectedNameBytes.Length).ToArray());
        Assert.Equal(0, buffer[^2]);
        Assert.Equal(0, buffer[^1]);

        Assert.Throws<ArgumentException>(() => TransferNtApi.BuildRenameBuffer(0, leafName));
        Assert.Throws<ArgumentException>(() => TransferNtApi.BuildRenameBuffer(-1, leafName));
        Assert.Throws<ArgumentException>(() => TransferNtApi.BuildRenameBuffer(fakeHandle, @"sub\a.png"));

        // 相对创建的调用形状：根句柄非空且原样传入、名称只含单段叶文件名、独占（不共享）、FILE_CREATE、非目录文件。
        Assert.Equal(0u, TransferNtApi.RelativeCreateShare);
        Assert.Equal(2u, TransferNtApi.FileCreateDisposition);
        Assert.Equal(0u, TransferNtApi.RelativeCreateOptions & 0x1u); // 不带 FILE_DIRECTORY_FILE
        Assert.NotEqual(0u, TransferNtApi.RelativeCreateAccess & 0x40000000u); // GENERIC_WRITE
        Assert.NotEqual(0u, TransferNtApi.RelativeCreateAccess & 0x10000u); // DELETE，供清理与发布使用
        var leaf = new TransferNtApi.UnicodeString { Length = 4, MaximumLength = 6 };
        TransferNtApi.ObjectAttributes createAttributes = TransferNtApi.BuildObjectAttributes(fakeHandle, ref leaf);
        Assert.Equal(fakeHandle, createAttributes.RootDirectory);
        Assert.Equal((uint)Marshal.SizeOf<TransferNtApi.ObjectAttributes>(), createAttributes.Length);
        Assert.Equal(leaf, Marshal.PtrToStructure<TransferNtApi.UnicodeString>(createAttributes.ObjectName));
        Assert.Throws<ArgumentException>(() => TransferNtApi.BuildObjectAttributes(0, ref leaf));
        Assert.Throws<ArgumentException>(() => TransferNtApi.BuildObjectAttributes(-1, ref leaf));
    }

    [Fact]
    public void R7TransferNtApiStatusMappingCoversReparseCollisionAndOthers()
    {
        bool marked = false;
        var reparse = TransferNtApi.MapStatus(TransferNtApi.StatusReparsePointEncountered, () => marked = true);
        Assert.True(marked);
        Assert.IsType<BrowserTransferDirectory.DirectoryChangedException>(reparse);
        Assert.True(BrowserFileFailure.Handles(reparse));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(reparse));

        bool markedOnCollision = false;
        var collision = TransferNtApi.MapStatus(TransferNtApi.StatusObjectNameCollision, () => markedOnCollision = true);
        Assert.False(markedOnCollision);
        Assert.IsType<IOException>(collision);
        Assert.Equal(unchecked((int)0x800700B7), collision.HResult);
        Assert.Equal(Strings.Transfer_TargetChanged, BrowserFileFailure.Reason(collision));

        Assert.Equal(Strings.Transfer_Permission,
            BrowserFileFailure.Reason(TransferNtApi.MapStatus(TransferNtApi.StatusAccessDenied)));
        Assert.Equal(Strings.Transfer_Sharing,
            BrowserFileFailure.Reason(TransferNtApi.MapStatus(TransferNtApi.StatusSharingViolation)));
        Assert.Equal(Strings.Transfer_DiskFull,
            BrowserFileFailure.Reason(TransferNtApi.MapStatus(TransferNtApi.StatusDiskFull)));
        Assert.Equal(Strings.Transfer_PathTooLong,
            BrowserFileFailure.Reason(TransferNtApi.MapStatus(TransferNtApi.StatusNameTooLong)));
        Assert.Equal(Strings.Transfer_Missing,
            BrowserFileFailure.Reason(TransferNtApi.MapStatus(TransferNtApi.StatusObjectNameNotFound)));

        var other = TransferNtApi.MapStatus(unchecked((int)0xC000000D));
        Assert.IsType<IOException>(other);
        Assert.True(BrowserFileFailure.Handles(other));
        Assert.Equal(Strings.Transfer_IoFailed, BrowserFileFailure.Reason(other));
    }

    [Fact]
    public async Task R7ReparsePointStatusOnCreateStopsBatchWithZeroFiles()
    {
        using var files = new BrowserTestFiles();
        string source1 = files.Add("from/a.png", [1, 2]);
        string source2 = files.Add("from/b.png", [3, 4]);
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;

        using var destination = BrowserTransferDirectory.Open(targetDir);
        int createCalls = 0;
        destination.CreateTemporaryHandle = (_, _) =>
        {
            createCalls++;
            throw TransferNtApi.MapStatus(TransferNtApi.StatusReparsePointEncountered, destination.MarkChanged);
        };

        var service = new BrowserTransferService();
        var result = await service.ExecuteAsync([new(source1), new(source2)], destination, TransferMode.Copy,
            _ => false, _ => throw new InvalidOperationException("不应弹出冲突确认"), TestContext.Current.CancellationToken);

        Assert.Equal(1, createCalls);
        Assert.False(destination.StillSelected());
        Assert.Empty(result.Written);
        Assert.Empty(result.LeftoverTemps);
        Assert.Equal([Strings.Transfer_DirectoryChanged, Strings.Transfer_DirectoryChanged], result.Skipped);
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir));
    }

    [Fact]
    public async Task R7CollisionAndUnknownNtStatusOnCreateAndPublishNeverFallbackOrOverwrite()
    {
        using var files = new BrowserTestFiles();
        string source1 = files.Add("from/a.png", [11, 22]);
        string source2 = files.Add("from/b.png", [33, 44]);
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;

        // 1. 创建阶段 0xC0000035（重名）只跳过当前项，不污染目录，后续项继续成功。
        using (var dest = BrowserTransferDirectory.Open(targetDir))
        {
            int calls = 0;
            dest.CreateTemporaryHandle = (_, name) =>
            {
                if (++calls == 1) throw TransferNtApi.MapStatus(TransferNtApi.StatusObjectNameCollision, dest.MarkChanged);
                return File.OpenHandle(dest.FilePath(name), FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
            };
            var result = await new BrowserTransferService().ExecuteAsync([new(source1), new(source2)], dest,
                TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.Skip), TestContext.Current.CancellationToken);
            Assert.Equal([Strings.Transfer_TargetChanged], result.Skipped);
            Assert.Single(result.Written);
            Assert.False(File.Exists(Path.Combine(targetDir, "a.png")));
            Assert.Equal(new byte[] { 33, 44 }, File.ReadAllBytes(Path.Combine(targetDir, "b.png")));
        }

        // 2. 创建阶段其他 NTSTATUS 失败，不回退按路径建文件。
        string dirOther = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        using (var dest = BrowserTransferDirectory.Open(dirOther))
        {
            dest.CreateTemporaryHandle = (_, _) => throw TransferNtApi.MapStatus(unchecked((int)0xC000000D));
            var result = await new BrowserTransferService().ExecuteAsync([new(source1)], dest,
                TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.Skip), TestContext.Current.CancellationToken);
            Assert.Equal([Strings.Transfer_IoFailed], result.Skipped);
            Assert.Empty(result.Written);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dirOther));
        }

        // 3. 发布阶段 0xC0000035（并发出现的同名目标）保留已有文件、清理暂存并跳过。
        string dirCollide = Directory.CreateDirectory(Path.Combine(files.Directory, "collide")).FullName;
        string concurrentTarget = Path.Combine(dirCollide, "a.png");
        using (var dest = BrowserTransferDirectory.Open(dirCollide))
        {
            var service = new BrowserTransferService
            {
                BeforeRename = _ =>
                {
                    File.WriteAllBytes(concurrentTarget, [99, 88]);
                    throw TransferNtApi.MapStatus(TransferNtApi.StatusObjectNameCollision, dest.MarkChanged);
                }
            };
            var result = await service.ExecuteAsync([new(source1)], dest,
                TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.Skip), TestContext.Current.CancellationToken);
            Assert.Equal([Strings.Transfer_TargetChanged], result.Skipped);
            Assert.Empty(result.Written);
            Assert.Empty(result.LeftoverTemps);
            Assert.Equal(new byte[] { 99, 88 }, File.ReadAllBytes(concurrentTarget));
            Assert.Single(Directory.EnumerateFileSystemEntries(dirCollide));
        }

        // 4. 发布阶段 0xC0000280 清理暂存并中止余项，零文件落盘。
        string dirReparse = Directory.CreateDirectory(Path.Combine(files.Directory, "reparse")).FullName;
        using (var dest = BrowserTransferDirectory.Open(dirReparse))
        {
            int renames = 0;
            var service = new BrowserTransferService
            {
                BeforeRename = _ =>
                {
                    renames++;
                    throw TransferNtApi.MapStatus(TransferNtApi.StatusReparsePointEncountered, dest.MarkChanged);
                }
            };
            var result = await service.ExecuteAsync([new(source1), new(source2)], dest,
                TransferMode.Copy, _ => false, _ => Task.FromResult(TransferConflictChoice.Skip), TestContext.Current.CancellationToken);
            Assert.Equal(1, renames);
            Assert.Empty(result.Written);
            Assert.Empty(result.LeftoverTemps);
            Assert.Equal([Strings.Transfer_DirectoryChanged, Strings.Transfer_DirectoryChanged], result.Skipped);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dirReparse));
        }
    }

    [Fact]
    public async Task R7TemporaryCreateIsRelativeToHeldDirectoryHandle()
    {
        using var files = new BrowserTestFiles();
        string source1 = files.Add("from/a.png", [1, 2]);
        string source2 = files.Add("from/b.png", [3, 4]);

        // 1. 相对创建成功：每次创建都以本次持有的目录句柄为根，名称是单段叶文件名，文件只落在该目录。
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        using (var dest = BrowserTransferDirectory.Open(targetDir))
        {
            var relative = new RelativeCreateForTest(targetDir);
            dest.CreateTemporaryHandle = relative.Create;
            var result = await new BrowserTransferService().ExecuteAsync([new(source1), new(source2)], dest,
                TransferMode.Copy, _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
            Assert.Equal(2, relative.Calls.Count);
            foreach (var (directory, name) in relative.Calls)
            {
                Assert.Same(dest.Handle, directory);
                Assert.False(directory.IsInvalid);
                Assert.StartsWith(".lv6-", name);
                Assert.EndsWith(".tmp", name);
                Assert.Equal(Path.GetFileName(name), name);
            }
            Assert.Equal(2, result.Written.Count);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(targetDir, "a.png")));
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(Path.Combine(targetDir, "b.png")));
            Assert.Empty(result.LeftoverTemps);
        }

        // 2. 独占：创建前并发出现同名项，相对创建返回 0xC0000035，两项都跳过，同名项保持原样。
        string occupiedDir = Directory.CreateDirectory(Path.Combine(files.Directory, "occupied")).FullName;
        byte[] occupant = [9, 9];
        using (var dest = BrowserTransferDirectory.Open(occupiedDir))
        {
            var relative = new RelativeCreateForTest(occupiedDir,
                name => File.WriteAllBytes(Path.Combine(occupiedDir, name), occupant));
            dest.CreateTemporaryHandle = relative.Create;
            var result = await new BrowserTransferService().ExecuteAsync([new(source1), new(source2)], dest,
                TransferMode.Copy, _ => false, UnexpectedConflict, TestContext.Current.CancellationToken);
            Assert.Equal(2, relative.Calls.Count);
            Assert.Empty(result.Written);
            Assert.Equal([Strings.Transfer_TargetChanged, Strings.Transfer_TargetChanged], result.Skipped);
            Assert.Equal(2, Directory.EnumerateFileSystemEntries(occupiedDir).Count());
            Assert.All(Directory.EnumerateFiles(occupiedDir),
                path => Assert.Equal(occupant, File.ReadAllBytes(path)));
        }
    }

    [Fact]
    public void R8OpenWithExpectedIdTreatsVanishedDirectoryAsDirectoryChanged()
    {
        using var files = new BrowserTestFiles();

        // 1. 删除后不再存在：已选定并带预期身份的目标归入目录变化。
        string deleted = Directory.CreateDirectory(Path.Combine(files.Directory, "deleted")).FullName;
        var deletedId = FileObjectId.Read(deleted);
        Assert.NotNull(deletedId);
        Directory.Delete(deleted);
        var deletedEx = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
            BrowserTransferDirectory.Open(new BrowserTargetDirectory(deleted, deletedId)));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(deletedEx));

        // 2. 移走且未建替入目录：同样归入目录变化。
        string moved = Directory.CreateDirectory(Path.Combine(files.Directory, "moved")).FullName;
        var movedId = FileObjectId.Read(moved);
        Assert.NotNull(movedId);
        Directory.Move(moved, moved + "-elsewhere");
        var movedEx = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
            BrowserTransferDirectory.Open(new BrowserTargetDirectory(moved, movedId)));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(movedEx));

        // 3. 原路径被替换成同名普通文件：同样归入目录变化。
        string replacedByFile = Directory.CreateDirectory(Path.Combine(files.Directory, "file-now")).FullName;
        var replacedId = FileObjectId.Read(replacedByFile);
        Assert.NotNull(replacedId);
        Directory.Delete(replacedByFile);
        File.WriteAllBytes(replacedByFile, [7, 8]);
        var fileEx = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
            BrowserTransferDirectory.Open(new BrowserTargetDirectory(replacedByFile, replacedId)));
        Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(fileEx));

        // 4. 仅按纯路径打开（不带选择时点预期身份）仍保留 DirectoryNotFoundException。
        Assert.Throws<DirectoryNotFoundException>(() => BrowserTransferDirectory.Open(deleted));
    }

    [Fact]
    public void R8LocalIdentityAndMissingTargetClassificationPreserveNetworkRejection()
    {
        var idA = new FileObjectId(1, 10, 20);
        var idB = new FileObjectId(1, 30, 40);

        // 本地卷检查通过后，任何身份缺失或不一致都归入目录变化，不误报本地目标提示。
        foreach (var (actual, expected, require) in new (FileObjectId?, FileObjectId?, bool)[]
        {
            (null, null, true),
            (null, idA, true),
            (null, null, false),
            (idA, null, true),
            (idA, idB, true),
        })
        {
            var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                BrowserTransferDirectory.RequireIdentity(actual, expected, require));
            Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
        }
        Assert.Equal(idA, BrowserTransferDirectory.RequireIdentity(idA, idA, requireExpected: true));
        Assert.Equal(idA, BrowserTransferDirectory.RequireIdentity(idA, null, requireExpected: false));

        // 选定目录消失时，网络 UNC、远程映射盘、未知驱动与光驱保留本地目标提示。
        var missing = new DirectoryNotFoundException("gone");
        const string volumeRoot = @"\\?\Volume{32bb34df-f498-48cc-9a35-68bbbeef5d93}\";
        foreach (string unc in new[] { @"\\server\share\images", @"\\?\UNC\server\share\images" })
        {
            var ex = Assert.IsType<BrowserTransferDirectory.UnsupportedTarget>(
                BrowserTransferDirectory.ClassifyMissingSelectedDirectory(unc, missing, _ => 3));
            Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
        }
        foreach (uint nonLocalType in new uint[] { 0, 4, 5 })
        {
            Assert.IsType<BrowserTransferDirectory.UnsupportedTarget>(
                BrowserTransferDirectory.ClassifyMissingSelectedDirectory(@"Z:\images", missing, root =>
                {
                    Assert.Equal(@"Z:\", root);
                    return nonLocalType;
                }));
            Assert.IsType<BrowserTransferDirectory.UnsupportedTarget>(
                BrowserTransferDirectory.ClassifyMissingSelectedDirectory(volumeRoot + "images", missing, root =>
                {
                    Assert.Equal(volumeRoot, root);
                    return nonLocalType;
                }));
        }

        // 本地固定、可移动、内存盘及已拔出可移动盘（无根目录）的消失目标归入目录变化。
        foreach (uint localType in new uint[] { 1, 2, 3, 6 })
        {
            foreach (string localPath in new[] { @"C:\images", @"\\?\C:\images", volumeRoot + "images" })
            {
                var ex = Assert.IsType<BrowserTransferDirectory.DirectoryChangedException>(
                    BrowserTransferDirectory.ClassifyMissingSelectedDirectory(localPath, missing, _ => localType));
                Assert.Same(missing, ex.InnerException);
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }
    }

    [Fact]
    public void R9WindowsFirstOpenIdentityAndReopenFailuresClassifyAsDirectoryChanged()
    {
        const string volumeRoot = @"\\?\Volume{32bb34df-f498-48cc-9a35-68bbbeef5d93}\";
        const string canonical = volumeRoot + @"parent\target";
        const string parentCanonical = volumeRoot + "parent";
        var idExpected = new FileObjectId(1, 100, 200);
        var idOther = new FileObjectId(1, 300, 400);

        static SafeFileHandle FakeHandle(nint id) => new(id, ownsHandle: false);

        // 1. 确认本地卷后，规范路径重开句柄的 ReadWindowsHandle 返回 null 或不同 ID，须归入目录变化。
        foreach (var fixedId in new FileObjectId?[] { null, idOther })
        {
            var opened = new List<SafeFileHandle>();
            int call = 0;
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (path, ancestor) =>
                {
                    var handle = FakeHandle(++call);
                    opened.Add(handle);
                    return handle;
                },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: handle => handle.DangerousGetHandle() == 1 ? idExpected : fixedId,
                FinalPath: (_, _) => canonical,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\parent\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
            Assert.All(opened, h => Assert.True(h.IsClosed));
        }

        // 2. 确认本地卷后，规范路径重开抛 DirectoryNotFoundException 或 ERROR_NOT_READY(21)，须归入目录变化。
        foreach (Exception reopenError in new Exception[]
        {
            new DirectoryNotFoundException("reopen missing"),
            BrowserTransferDirectory.FromWin32Error(21),
        })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (path, ancestor) =>
                {
                    if (!ancestor && path == canonical) throw reopenError;
                    return FakeHandle(ancestor ? 2 : 1);
                },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => canonical,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\parent\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }

        // 3. 首次打开返回 ERROR_NOT_READY(21) 且位于本地可移动盘或已拔出无根目录，须归入目录变化。
        foreach (uint driveType in new uint[] { 1, 2 })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => throw BrowserTransferDirectory.FromWin32Error(21),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => canonical,
                DriveType: _ => driveType,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"E:\photos", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }

        // 4. 固定祖先期间祖先消失或规范路径改变，均在已确认本地卷后归入目录变化。
        {
            var ancestorMissing = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (path, ancestor) =>
                {
                    if (ancestor && path == parentCanonical) throw new DirectoryNotFoundException("parent gone");
                    return FakeHandle(1);
                },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => canonical,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(ancestorMissing))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\parent\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }

            int finalReads = 0;
            var renamedMidBind = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, ancestor) => FakeHandle(ancestor ? 2 : 1),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => ++finalReads == 1 ? canonical : volumeRoot + @"moved\target",
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(renamedMidBind))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\parent\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }

        // 5. 保底：祖先含重解析点或打开后实际卷非本地，仍按不支持目标拒绝，提示选择本地文件夹。
        {
            var ancestorReparse = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, ancestor) => FakeHandle(ancestor ? 2 : 1),
                GetAttributes: h => h.DangerousGetHandle() == 2
                    ? FileAttributes.Directory | FileAttributes.ReparsePoint
                    : FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => canonical,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(ancestorReparse))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\parent\target", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
            }

            var symlinkToNetwork = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => FakeHandle(1),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => @"\\?\UNC\server\share\target",
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(symlinkToNetwork))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\link\target", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
            }
        }
    }

    [Fact]
    public void R9WindowsNetworkTargetDisconnectedRejectedAsLocalTargetRequired()
    {
        var idExpected = new FileObjectId(1, 10, 20);

        // 1. 明确 UNC 路径（标准与扩展前缀），即使底层打开会报 ERROR_BAD_NETPATH(53)，也应在打开前即按本地目标提示拒绝。
        foreach (string unc in new[] { @"\\server\share\images", @"\\?\UNC\server\share\images" })
        {
            int openCalls = 0;
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => { openCalls++; throw BrowserTransferDirectory.FromWin32Error(53); },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var selectedEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(unc, idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(selectedEx));

                var plainEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(unc));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(plainEx));
            }
            Assert.Equal(0, openCalls);
        }

        // 2. 远程映射盘（DRIVE_REMOTE = 4）、光驱（5）或未知驱动（0）在打开前拒绝，不依赖 CreateFileW 错误码。
        foreach (uint nonLocalType in new uint[] { 0, 4, 5 })
        {
            int openCalls = 0;
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => { openCalls++; throw BrowserTransferDirectory.FromWin32Error(53); },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: root =>
                {
                    Assert.Equal(@"Z:\", root);
                    return nonLocalType;
                },
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"Z:\images", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
            }
            Assert.Equal(0, openCalls);
        }

        // 3. 本地盘联接指向已断开网络共享时，CreateFileW 报网络断线错误（53/64/67）仍归入本地目标提示。
        foreach (int netError in new[] { 53, 64, 67 })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => throw BrowserTransferDirectory.FromWin32Error(netError),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var selectedEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\link-to-unc\images", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(selectedEx));

                var plainEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(@"C:\link-to-unc\images"));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(plainEx));
            }
        }
    }

    [Fact]
    public void R10WindowsDeviceNotConnectedClassifiesAsDirectoryChanged()
    {
        var idExpected = new FileObjectId(1, 100, 200);
        foreach (uint driveType in new uint[] { 1, 2 })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => throw BrowserTransferDirectory.FromWin32Error(1167),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => driveType,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"E:\removed\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }

        // 首次卷 GUID 查询失败时，明确的本地设备不可用错误（21/1167/1617）归入目录变化；
        // 网络共享也可能返回的 ERROR_PATH_NOT_FOUND(3) 或网络错误(53) 仍归入 UnsupportedTarget。
        foreach (int deviceError in new[] { 21, 1167, 1617 })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => new SafeFileHandle(1, ownsHandle: false),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => 2,
                NormalizePath: static p => p,
                FinalPathWithError: (_, _) => (null, deviceError));

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.DirectoryChangedException>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"E:\removed\target", idExpected)));
                Assert.Equal(Strings.Transfer_DirectoryChanged, BrowserFileFailure.Reason(ex));
            }
        }

        foreach (int nonLocalError in new[] { 3, 53 })
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => new SafeFileHandle(1, ownsHandle: false),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => 3,
                NormalizePath: static p => p,
                FinalPathWithError: (_, _) => (null, nonLocalError));

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\link-to-smb\target", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
            }
        }
    }

    [Fact]
    public void R10WindowsLocalPathToNetworkVolumeChecksVolumeBeforeIdentityAndHandles1201()
    {
        var idExpected = new FileObjectId(1, 100, 200);
        var idOther = new FileObjectId(1, 300, 400);

        // 1. 显示路径位于本地盘且通过预检，但实际指向网络卷、首次句柄身份为空或与预期不符时，
        // 须先核验实际卷并归入 UnsupportedTarget（本地目标提示），不得先抛 DirectoryChangedException。
        foreach (var handleId in new FileObjectId?[] { null, idOther })
        {
            int finalPathCalls = 0;
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => new SafeFileHandle(1, ownsHandle: false),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => handleId,
                FinalPath: (_, _) => { finalPathCalls++; return @"\\?\UNC\server\share\sub"; },
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var ex = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\link-to-smb\sub", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(ex));
            }
            Assert.True(finalPathCalls >= 1);
        }

        // 2. 预检无法识别网络目的地且首次打开报告 ERROR_CONNECTION_UNAVAIL(1201) 时，归入 UnsupportedTarget。
        {
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => throw BrowserTransferDirectory.FromWin32Error(1201),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => idExpected,
                FinalPath: (_, _) => null,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                var selectedEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(new BrowserTargetDirectory(@"C:\link-to-smb\sub", idExpected)));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(selectedEx));

                var plainEx = Assert.Throws<BrowserTransferDirectory.UnsupportedTarget>(() =>
                    BrowserTransferDirectory.Open(@"C:\link-to-smb\sub"));
                Assert.Equal(Strings.Transfer_LocalTargetRequired, BrowserFileFailure.Reason(plainEx));
            }
        }
    }
}

internal static partial class BrowserTransferTestNativeMethods
{
    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int LinkForTest(string existing, string newPath);
}
