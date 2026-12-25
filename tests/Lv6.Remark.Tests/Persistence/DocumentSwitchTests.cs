using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>验证共享切换闸门及候选安装顺序。</summary>
public sealed class DocumentSwitchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnToBrowser_DirtyProjectWithSaveDecisionRequiresCommittedSave(bool failSave)
    {
        using var f = new PersistenceFixture();
        var old = f.InstallOldTarget(asActiveProject: true);
        var active = f.Host.Active!;
        f.Host.Decision = SwitchDecision.Save;
        if (failSave)
            f.Files.BeforeReplace = () => throw new IOException("预设文件占用");
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);

        Assert.Equal(failSave ? SwitchResult.Failed : SwitchResult.Applied,
            await switches.RequestSwitchAsync(null, SwitchReason.ReturnToBrowser, TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Host.Prompts);
        Assert.Equal(0, f.Dialogs.Upgrades);
        Assert.Equal(0, f.Dialogs.OverwriteCount);
        if (failSave)
        {
            Assert.Single(f.Host.Errors);
            f.AssertUnchanged(active, old);
        }
        else
        {
            Assert.Equal(1, f.Host.WindowActions);
            Assert.Equal(1, f.Host.Commits);
            Assert.False(f.Host.Active!.IsDirty);
            Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        }
    }

    [Theory]
    [InlineData(SwitchDecision.Save)]
    [InlineData(SwitchDecision.Discard)]
    public async Task Switch_DecodeFailureKeepsOldSessionAndAnyCompletedSave(SwitchDecision decision)
    {
        using var f = new PersistenceFixture();
        var initial = f.Host.Active!;
        f.Host.Decision = decision;
        f.Importer.Fail = true;
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);
        string next = Path.Combine(f.Folder, "broken.png");

        Assert.Equal(SwitchResult.Failed, await switches.RequestSwitchAsync(next, SwitchReason.Drop, TestContext.Current.CancellationToken));
        Assert.Null(f.Host.PendingPath);
        Assert.Equal(1, f.Importer.Opens);
        Assert.Equal(0, f.Host.Installs);
        Assert.Single(f.Host.Errors);
        if (decision == SwitchDecision.Save)
        {
            Assert.False(f.Host.Active!.IsDirty);
            Assert.Equal(initial.Id, f.Host.Active.Id);
            Assert.Equal(f.Target, f.Host.Active.Path);
            using var input = File.OpenRead(f.Target);
            TestCodec.ReadDocument(input);
        }
        else
        {
            f.AssertUnchanged(initial, null);
        }

        f.Importer.Fail = false;
        Assert.Equal(SwitchResult.Applied, await switches.RequestSwitchAsync(next, SwitchReason.OpenFile, TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Host.Installs);
        Assert.Equal(next, f.Host.Active!.Path);
        Assert.False(f.Host.Active.IsDirty);
        Assert.Null(f.Host.PendingPath);
    }

    [Fact]
    public async Task Switch_UncommittedEditAndDeclinedCandidateStay()
    {
        using var f = new PersistenceFixture();
        var initial = f.Host.Active!;
        f.Host.Active = initial with { SavedRevision = initial.Revision };
        f.Host.CanCommitEdit = false;
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);
        string next = Path.Combine(f.Folder, "candidate.png");

        Assert.Equal(SwitchResult.Stayed, await switches.RequestSwitchAsync(next, SwitchReason.Pipe, TestContext.Current.CancellationToken));
        Assert.Equal(0, f.Importer.Opens);
        Assert.Equal(0, f.Host.Prompts);
        Assert.Empty(f.Host.Errors);

        f.Host.CanCommitEdit = true;
        f.Host.CanPrepare = false;
        Assert.Equal(SwitchResult.Stayed, await switches.RequestSwitchAsync(next, SwitchReason.OpenFromBrowser, TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Importer.Opens);
        f.AssertUnchanged(initial with { SavedRevision = initial.Revision }, null);
    }

    [Fact]
    public async Task Switch_FifoSkipsCancelledRequestAndStaleNavigation()
    {
        using var f = new PersistenceFixture();
        using var cancelled = new CancellationTokenSource();
        var hold = new TaskCompletionSource<SwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        string first = Path.Combine(f.Folder, "first.png");
        string adjacent = Path.Combine(f.Folder, "adjacent.png");
        f.Host.ResolveAdjacent = (current, _) =>
        {
            Assert.Equal(f.Source, current);
            return adjacent;
        };
        f.Host.DecideAsync = () => hold.Task;
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);

        var opening = switches.RequestSwitchAsync(first, SwitchReason.OpenFile, TestContext.Current.CancellationToken);
        var cancelledClose = switches.RequestSwitchAsync(null, SwitchReason.CloseEditor, cancelled.Token);
        var next = switches.RequestSwitchAsync(null, SwitchReason.Next, TestContext.Current.CancellationToken);
        Assert.Equal(1, f.Host.Prompts);
        cancelled.Cancel();
        Assert.Equal(SwitchResult.Stayed, await cancelledClose);
        Assert.False(next.IsCompleted);

        hold.SetResult(SwitchDecision.Discard);
        Assert.Equal(SwitchResult.Applied, await opening);
        Assert.Equal(SwitchResult.Stayed, await next);
        Assert.Equal(first, f.Host.Active!.Path);
        Assert.Equal(1, f.Importer.Opens);
        Assert.Equal(0, f.Host.WindowActions);
        Assert.Equal(1, f.Host.Prompts);
    }

    [Fact]
    public async Task OpenDisguisedExtensionRenamesThenOpensAndMergesTheNotice()
    {
        using var f = new PersistenceFixture();
        string path = WriteDisguisedPng(f, "photo.tif");
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), RealImporter());
        int prompts = 0;
        f.Host.ConfirmRename = mismatch =>
        {
            prompts++;
            return Task.FromResult(Rename(mismatch));
        };

        Assert.Equal(SwitchResult.Applied,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal(1, prompts);
        Assert.Equal(1, f.Host.Installs);
        Assert.False(File.Exists(path));
        Assert.Equal(Path.ChangeExtension(path, ".png"), f.Host.Active!.Path);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenamedAndOpened, "photo.png"), f.Host.InstalledNotice);
        Assert.Empty(f.Host.Errors);
        Assert.Null(f.Host.PendingPath);
    }

    [Fact]
    public async Task OpenDisguisedExtensionTakesTheNextFreeName()
    {
        using var f = new PersistenceFixture();
        string path = WriteDisguisedPng(f, "photo.tif");
        string taken = Path.ChangeExtension(path, ".png");
        File.WriteAllBytes(taken, [1, 2, 3]);
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), RealImporter());
        f.Host.ConfirmRename = mismatch => Task.FromResult(Rename(mismatch));

        Assert.Equal(SwitchResult.Applied,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal(Path.Combine(f.Folder, "photo (2).png"), f.Host.Active!.Path);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenamedAndOpened, "photo (2).png"), f.Host.InstalledNotice);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(taken));
    }

    [Fact]
    public async Task OpenDisguisedExtensionStaysSilentlyWhenTheRenameIsDeclined()
    {
        using var f = new PersistenceFixture();
        Guid initialId = f.Host.Active!.Id;
        byte[] png = Png();
        string path = Path.Combine(f.Folder, "photo.tif");
        File.WriteAllBytes(path, png);
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), RealImporter());

        // 宿主没有界面时沿用默认行为：静默取消，没有错误提示，文件与原路径不变。
        Assert.Equal(SwitchResult.Stayed,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal(0, f.Host.Installs);
        Assert.Empty(f.Host.Errors);
        Assert.Null(f.Host.PendingPath);
        Assert.Equal(png, File.ReadAllBytes(path));
        // 切换前的未提交编辑照常先落盘（会话路径变为工程路径），但不会装入新文档。
        Assert.Equal(initialId, f.Host.Active!.Id);
        Assert.Equal(f.Target, f.Host.Active!.Path);
    }

    [Fact]
    public async Task OpenDisguisedExtensionReportsAFailedRename()
    {
        using var f = new PersistenceFixture();
        string path = WriteDisguisedPng(f, "photo.tif");
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), RealImporter());
        f.Host.ConfirmRename = _ => Task.FromResult(ExtensionRenameOutcome.Failed("文件正被使用"));

        Assert.Equal(SwitchResult.Failed,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal("文件正被使用", Assert.Single(f.Host.Errors));
        Assert.Equal(0, f.Host.Installs);
        Assert.Null(f.Host.PendingPath);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task OpenDisguisedExtensionRetriesOnlyOnce()
    {
        using var f = new PersistenceFixture();
        Guid initialId = f.Host.Active!.Id;
        string path = WriteDisguisedPng(f, "photo.tif");
        string target = Path.Combine(f.Folder, "photo.png");
        int prompts = 0;
        int openCalls = 0;
        var real = RealImporter();
        var importer = new DelegateImporter(async (request, ct) =>
        {
            openCalls++;
            // 第二次打开仍返回 ExtensionMismatchException，断言不会递归再次征询更名。
            if (openCalls == 2)
            {
                var stamp = new FileStamp(new FileInfo(request.Path).Length, File.GetLastWriteTimeUtc(request.Path));
                throw new ExtensionMismatchException(request.Path, ".png", "JPG", ".jpg", stamp,
                    FileObjectId.Read(request.Path));
            }
            return await real.OpenAsync(request, ct);
        });
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), importer);
        f.Host.ConfirmRename = mismatch =>
        {
            prompts++;
            return Task.FromResult(Rename(mismatch));
        };

        Assert.Equal(SwitchResult.Failed,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal(1, prompts);
        Assert.Equal(2, openCalls);
        Assert.Single(f.Host.Errors);
        Assert.Equal(0, f.Host.Installs);
        Assert.Null(f.Host.PendingPath);
        // 切换前的未提交编辑照常先落盘（会话路径变为工程路径），但不会装入新文档。
        Assert.Equal(initialId, f.Host.Active!.Id);
        Assert.Equal(f.Target, f.Host.Active!.Path);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task OpenDisguisedExtensionStaysWhenBaselineRevisionAdvancesDuringPrompt()
    {
        using var f = new PersistenceFixture();
        Guid initialId = f.Host.Active!.Id;
        string path = WriteDisguisedPng(f, "photo.tif");
        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), RealImporter());
        f.Host.ConfirmRename = mismatch =>
        {
            // 更名对话框等待期间当前会话产生新修订：重试不得安装新文档并丢弃该修订。
            f.Host.Active = f.Host.Active! with { Revision = f.Host.Active.Revision + 1 };
            return Task.FromResult(Rename(mismatch));
        };

        Assert.Equal(SwitchResult.Stayed,
            await switches.RequestSwitchAsync(path, SwitchReason.OpenFile, TestContext.Current.CancellationToken));

        Assert.Equal(0, f.Host.Installs);
        Assert.Empty(f.Host.Errors);
        Assert.Equal(initialId, f.Host.Active!.Id);
    }

    private sealed class DelegateImporter(Func<ImportRequest, CancellationToken, Task<ImportedImage>> open)
        : IImageImportDispatcher
    {
        public Task<ImportedImage> OpenAsync(ImportRequest request, CancellationToken ct) => open(request, ct);
    }

    private static ImageImportDispatcher RealImporter() =>
        new ImageImportDispatcher(new FtifCodec(PersistenceFixture.Limits), PersistenceFixture.Serializer,
            PersistenceFixture.Limits);

    private static string WriteDisguisedPng(PersistenceFixture f, string name)
    {
        string path = Path.Combine(f.Folder, name);
        File.WriteAllBytes(path, Png());
        return path;
    }

    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(8, 4, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Red);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    /// <summary>宿主确认更名时的测试替身：Linux 生产路径拒绝按路径更名，这里直接模拟确认后的同目录改名。</summary>
    private static ExtensionRenameOutcome Rename(ExtensionMismatchException mismatch)
    {
        string? target = ImageExtensionRenameHelper.SuggestTargetPath(mismatch.SourcePath, mismatch.SuggestedExtension,
            out _);
        Assert.NotNull(target);
        File.Move(mismatch.SourcePath, target!, overwrite: false);
        return ExtensionRenameOutcome.Renamed(target!);
    }
}
