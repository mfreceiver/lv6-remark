using System.Collections.Concurrent;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>覆盖事务阶段、文件争用与保存结果对会话的影响。</summary>
public sealed class SaveTransactionTests
{
    [Theory]
    [InlineData(false, "create")]
    [InlineData(true, "create")]
    [InlineData(false, "flush")]
    [InlineData(true, "flush")]
    [InlineData(false, "reopen")]
    [InlineData(true, "reopen")]
    [InlineData(false, "stamp")]
    [InlineData(true, "stamp")]
    [InlineData(false, "commit")]
    [InlineData(true, "commit")]
    public async Task Save_FileSystemFailureKeepsOldFileAndCanRetry(bool existing, string stage)
    {
        using var f = new PersistenceFixture();
        var old = existing ? f.InstallOldTarget() : null;
        var active = f.Host.Active!;
        int stampCalls = 0;
        var simulatedLock = new IOException("预设文件占用", unchecked((int)0x80070020));
        switch (stage)
        {
            case "create": f.Files.BeforeCreate = _ => throw new UnauthorizedAccessException(); break;
            case "flush": f.Files.BeforeFlush = () => throw new IOException("刷盘失败"); break;
            case "reopen": f.Files.BeforeOpenRead = _ => throw new IOException("复读失败"); break;
            case "stamp":
                f.Files.BeforeStamp = path =>
                {
                    if (path == f.Target && ++stampCalls == 2)
                        throw new IOException("无法查询目标文件戳");
                };
                break;
            case "commit" when existing:
                f.Files.BeforeReplace = () => throw simulatedLock;
                break;
            case "commit":
                f.Files.BeforeMove = () => throw simulatedLock;
                break;
        }

        var save = f.MakeSave();
        var switches = new DocumentSwitchService(f.Host, save, f.Importer);
        Assert.Equal(SwitchResult.Failed, await switches.RequestSwitchAsync(null, SwitchReason.CloseEditor, TestContext.Current.CancellationToken));
        Assert.Single(f.Host.Errors);
        if (stage == "commit")
            Assert.Contains("文件正被占用", f.Host.Errors[0]);
        f.AssertUnchanged(active, old);

        f.Files.BeforeCreate = null;
        f.Files.BeforeFlush = null;
        f.Files.BeforeOpenRead = null;
        f.Files.BeforeStamp = null;
        f.Files.BeforeMove = null;
        f.Files.BeforeReplace = null;
        Assert.IsType<SaveOutcome.Committed>(await save.SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.False(f.Host.Active!.IsDirty);
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Fact]
    public async Task Save_TargetCheckFailureRetainsTheChosenPath()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        string target = Path.Combine(f.Folder, "output.png");
        f.Dialogs.Targets.Enqueue(new SaveTarget(target, SaveFormat.Png));
        f.Files.BeforeStamp = _ => throw new UnauthorizedAccessException();

        var failure = Assert.IsType<SaveOutcome.Failed>(await f.MakeSave().SaveAsync(
            new SaveRequest(active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(target, failure.TargetPath);
        Assert.Contains("目录不可写", failure.UserMessage);
        Assert.NotNull(failure.DiagnosticId);
        Assert.Equal(0, f.Capture.Count);
        Assert.False(File.Exists(target));
        f.AssertUnchanged(active, null);
    }

    [Theory]
    [InlineData("主图首条带")]
    [InlineData("主图末条带")]
    [InlineData("主图目录")]
    [InlineData("底图首条带")]
    [InlineData("底图末条带")]
    [InlineData("底图目录")]
    [InlineData("缩略图首条带")]
    [InlineData("缩略图末条带")]
    [InlineData("缩略图目录")]
    [InlineData("关闭")]
    public async Task Save_StripOrDirectoryFails(string stage)
    {
        foreach (bool existing in new[] { false, true })
        {
            using var f = new PersistenceFixture();
            var active = f.Host.Active!;
            var old = existing ? f.InstallOldTarget() : null;
            bool verified = false;
            f.Codec.DuringEncode = current =>
            {
                if (current == stage)
                    throw new IOException("磁盘空间不足", unchecked((int)0x80070070));
            };
            f.Codec.OnVerify = manifest =>
            {
                verified = true;
                return manifest;
            };

            var result = Assert.IsType<SaveOutcome.Failed>(
                await f.MakeSave().SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
            Assert.Contains("磁盘空间不足", result.UserMessage);
            Assert.False(verified);
            f.AssertUnchanged(active, old);
        }
    }

    [Theory]
    [InlineData("330")]
    [InlineData("65000")]
    [InlineData("缩略图")]
    [InlineData("画布")]
    [InlineData("底图哈希")]
    [InlineData("轨迹哈希")]
    [InlineData("成图哈希")]
    public async Task Save_ReadbackMustMatchSnapshot(string fault)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        var old = f.InstallOldTarget();
        int replaces = 0;
        f.Files.BeforeReplace = () => replaces++;
        f.Codec.OnVerify = manifest => fault switch
        {
            "画布" => manifest with { Canvas = [1, 1] },
            "底图哈希" => manifest with { Base = "bad" },
            "轨迹哈希" => manifest with { Trace = "bad" },
            "成图哈希" => manifest with { Composite = "bad" },
            _ => throw new InvalidDataException(fault)
        };
        var result = Assert.IsType<SaveOutcome.Failed>(
            await f.MakeSave().SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Equal("保存文件校验失败。", result.UserMessage);
        Assert.Equal(0, replaces);
        f.AssertUnchanged(active, old);
    }

    [Fact]
    public async Task Save_OpaqueRgbaProjectCommitsAsRgb()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        var opaque = new PixelBuffer(16, 16, PixelLayout.Rgba32Straight,
            Enumerable.Repeat(new byte[] { 255, 0, 0, 255 }, 16 * 16).SelectMany(pixel => pixel).ToArray());
        f.Capture.Snapshot = PersistenceFixture.Snapshot(active, opaque, opaque);
        var codec = new FtifCodec(PersistenceFixture.Limits);

        Assert.Equal(new SaveOutcome.Committed(f.Target, 1) { Upgraded = true },
            await f.MakeSave(codec: codec).SaveAsync(new SaveRequest(active.Id, SaveIntent.Save),
                TestContext.Current.CancellationToken));

        using var input = File.OpenRead(f.Target);
        var project = codec.Read(input, TestContext.Current.CancellationToken);
        Assert.Equal(PixelLayout.Rgb24, project.Composite!.Layout);
        Assert.Equal(new byte[] { 255, 0, 0 }, project.Composite.GetRow(0)[..3].ToArray());
        Assert.Equal(PixelLayout.Rgb24, project.BaseImage!.Layout);
    }

    [Fact]
    public async Task Save_TransparentRgbaProjectStaysRgba()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        f.Capture.Snapshot = PersistenceFixture.Snapshot(active);
        var codec = new FtifCodec(PersistenceFixture.Limits);

        Assert.IsType<SaveOutcome.Committed>(
            await f.MakeSave(codec: codec).SaveAsync(new SaveRequest(active.Id, SaveIntent.Save),
                TestContext.Current.CancellationToken));

        using var input = File.OpenRead(f.Target);
        var project = codec.Read(input, TestContext.Current.CancellationToken);
        Assert.Equal(PixelLayout.Rgba32Straight, project.Composite!.Layout);
        Assert.Equal(new byte[] { 255, 0, 0, 128 }, project.Composite.GetRow(0)[..4].ToArray());
    }

    [Fact]
    public async Task Save_TraceCanvasMustMatchImageSize()
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        f.Capture.Snapshot = PersistenceFixture.Snapshot(active) with
        {
            TraceUtf8 = PersistenceFixture.Trace(8, 8, [])
        };

        var result = Assert.IsType<SaveOutcome.Failed>(
            await f.MakeSave(codec: new FtifCodec(PersistenceFixture.Limits)).SaveAsync(
                new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Contains("轨迹版本、画布或来源信息无效", result.UserMessage);
        Assert.False(File.Exists(f.Target));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Theory]
    [InlineData("time")]
    [InlineData("length")]
    [InlineData("appear")]
    [InlineData("disappear")]
    public async Task Save_ConcurrentChangeAborts(string change)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        if (change != "appear")
            f.InstallOldTarget();
        var initial = f.Files.GetStamp(f.Target);
        byte[] external = "来自其他进程的文件"u8.ToArray();
        f.Codec.OnVerify = manifest =>
        {
            switch (change)
            {
                case "time": File.SetLastWriteTimeUtc(f.Target, initial!.Value.LastWriteTimeUtc.AddMinutes(2)); break;
                case "length":
                    File.AppendAllText(f.Target, "外部内容");
                    File.SetLastWriteTimeUtc(f.Target, initial!.Value.LastWriteTimeUtc);
                    break;
                case "appear": File.WriteAllBytes(f.Target, external); break;
                case "disappear": File.Delete(f.Target); break;
            }
            if (change is "time" or "length")
                external = File.ReadAllBytes(f.Target);
            return manifest;
        };

        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);
        Assert.Equal(SwitchResult.Failed, await switches.RequestSwitchAsync(f.Source, SwitchReason.OpenFile, TestContext.Current.CancellationToken));
        Assert.Contains("已被其他程序修改或删除", Assert.Single(f.Host.Errors));
        Assert.Equal(active, f.Host.Active);
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        Assert.Null(f.Host.PendingPath);
        Assert.Equal(0, f.Importer.Opens);
        Assert.Equal(0, f.Host.Commits);
        Assert.Equal(2, f.Host.History.Length);
        Assert.Empty(f.Host.Recent);
        Assert.Null(f.Host.BrowserSelection);
        if (change == "disappear")
            Assert.False(File.Exists(f.Target));
        else
            Assert.Equal(external, File.ReadAllBytes(f.Target));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_TwoWriters_KeepWholeRevision(bool existing)
    {
        using var f = new PersistenceFixture();
        if (existing)
            f.InstallOldTarget();
        var originalState = f.Host.Active!;
        var other = new TestHost(originalState with { Id = Guid.NewGuid(), Revision = 31 });
        var distinct = new PixelBuffer(16, 16, PixelLayout.Rgba32Straight,
            Enumerable.Repeat(new byte[] { 0, 0, 255, 255 }, 16 * 16).SelectMany(pixel => pixel).ToArray());
        var otherCapture = new TestCapture { Snapshot = PersistenceFixture.Snapshot(other.Active!, distinct) };
        using var barrier = new Barrier(2);
        var temporaryPaths = new ConcurrentBag<string>();
        f.Files.BeforeCreate = temporaryPaths.Add;
        f.Codec.DuringEncode = stage =>
        {
            if (stage == "主图首条带")
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(10)));
        };

        var first = f.MakeSave().SaveAsync(new SaveRequest(originalState.Id, SaveIntent.Save), TestContext.Current.CancellationToken);
        var second = f.MakeSave(other, otherCapture).SaveAsync(new SaveRequest(other.Active!.Id, SaveIntent.Save), TestContext.Current.CancellationToken);
        var results = await Task.WhenAll(first, second);
        var winner = Assert.Single(results.OfType<SaveOutcome.Committed>());
        Assert.Contains("已被其他程序修改", Assert.Single(results.OfType<SaveOutcome.Failed>()).UserMessage);
        Assert.Equal(2, temporaryPaths.Distinct().Count());
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));

        DocumentSnapshot captured = winner.Revision == 1 ? f.Capture.Snapshot! : otherCapture.Snapshot!;
        using var expected = new MemoryStream();
        var manifest = TestCodec.WriteDocument(expected, PersistenceFixture.ToFtif(captured));
        using var final = File.OpenRead(f.Target);
        var actual = TestCodec.ReadDocument(final);
        Assert.Equal(manifest.Base, actual.Base);
        Assert.Equal(manifest.Trace, actual.Trace);
        Assert.Equal(manifest.Composite, actual.Composite);
        var loser = winner.Revision == 1 ? other : f.Host;
        Assert.Equal(0, loser.Commits);
        Assert.True(loser.Active!.IsDirty);
        Assert.Empty(loser.Recent);
        Assert.Null(loser.BrowserSelection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_MissingCompositeOrNewRevision(bool changeRevision)
    {
        using var f = new PersistenceFixture();
        var original = f.Host.Active!;
        var old = f.InstallOldTarget();
        if (changeRevision)
            f.Codec.OnVerify = manifest =>
            {
                f.Host.Active = original with { Revision = 2 };
                return manifest;
            };
        else
            f.Capture.Snapshot = f.Capture.Snapshot! with { Composite = null! };

        var switches = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);
        Assert.Equal(SwitchResult.Failed, await switches.RequestSwitchAsync(null, SwitchReason.CloseEditor, TestContext.Current.CancellationToken));
        Assert.Single(f.Host.Errors);
        f.AssertUnchanged(changeRevision ? original with { Revision = 2 } : original, old);
    }

    [Theory]
    [InlineData(SaveDecision.Cancel)]
    [InlineData(SaveDecision.SaveAs)]
    public async Task Save_ExplicitImportUpgradeCanCancelOrDeclinePicker(SaveDecision decision)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        f.Dialogs.Upgrade = decision;

        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave().SaveAsync(
            new SaveRequest(active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Dialogs.Upgrades);
        Assert.Equal(0, f.Capture.Count);
        f.AssertUnchanged(active, null);
    }

    [Theory]
    [InlineData("dirty", SwitchReason.CloseEditor)]
    [InlineData("picker", SwitchReason.CloseEditor)]
    [InlineData("overwrite", SwitchReason.CloseEditor)]
    [InlineData("dirty", SwitchReason.OpenFile)]
    [InlineData("picker", SwitchReason.OpenFile)]
    [InlineData("overwrite", SwitchReason.OpenFile)]
    public async Task Switch_CancelAtEachDialog(string stage, SwitchReason reason)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        var old = f.InstallOldTarget();
        if (stage == "dirty")
            f.Host.Decision = SwitchDecision.Cancel;
        if (stage == "picker")
            f.Dialogs.Overwrite = SaveDecision.SaveAs;
        if (stage == "overwrite")
            f.Dialogs.Overwrite = SaveDecision.Cancel;

        var switcher = new DocumentSwitchService(f.Host, f.MakeSave(), f.Importer);
        for (int i = 0; i < 2; i++)
            Assert.Equal(SwitchResult.Stayed, await switcher.RequestSwitchAsync(f.Source, reason, TestContext.Current.CancellationToken));
        Assert.Equal(2, f.Host.Prompts);
        Assert.Equal(0, f.Dialogs.Upgrades);
        Assert.Equal(stage == "dirty" ? 0 : 2, f.Dialogs.OverwriteCount);
        Assert.Equal(0, f.Capture.Count);
        Assert.Equal(0, f.Importer.Opens);
        f.AssertUnchanged(active, old);
    }

    [Theory]
    [InlineData(SaveFormat.Tiff, ".tif")]
    [InlineData(SaveFormat.Png, ".png")]
    [InlineData(SaveFormat.Jpeg, ".jpg")]
    public async Task Save_ExportOnlyThenClose(SaveFormat format, string extension)
    {
        using var f = new PersistenceFixture();
        var active = f.Host.Active!;
        var old = f.InstallOldTarget();
        f.Dialogs.Overwrite = SaveDecision.SaveAs;
        string export = Path.Combine(f.Folder, "export" + extension);
        f.Dialogs.Targets.Enqueue(new SaveTarget(export, format));
        var save = f.MakeSave();
        var switcher = new DocumentSwitchService(f.Host, save, f.Importer);
        Assert.Equal(SwitchResult.Stayed, await switcher.RequestSwitchAsync(null, SwitchReason.CloseEditor, TestContext.Current.CancellationToken));

        Assert.True(File.Exists(export));
        if (format == SaveFormat.Tiff)
        {
            using var input = File.OpenRead(export);
            Assert.Equal(PersistenceFixture.Pixels.ComputeSha256(), f.Codec.ReadFirstPage(input, out _, TestContext.Current.CancellationToken).ComputeSha256());
        }
        else
        {
            using var bitmap = SKBitmap.Decode(export);
            Assert.Equal(16, bitmap.Width);
            var pixel = bitmap.GetPixel(7, 7);
            Assert.Equal(255, pixel.Red, tolerance: format == SaveFormat.Jpeg ? 3 : 0);
            Assert.Equal(format == SaveFormat.Jpeg ? 255 : 128, pixel.Alpha);
            Assert.Equal(format == SaveFormat.Jpeg ? 127 : 0, pixel.Green, tolerance: format == SaveFormat.Jpeg ? 3 : 0);
        }

        f.Host.Decision = SwitchDecision.Cancel;
        Assert.Equal(SwitchResult.Stayed, await switcher.RequestSwitchAsync(null, SwitchReason.CloseEditor, TestContext.Current.CancellationToken));
        Assert.Equal(2, f.Host.Prompts);
        f.AssertUnchanged(active, old);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_CommitNewReplaceAndRelocate(bool existing)
    {
        using var f = new PersistenceFixture();
        if (existing)
            f.InstallOldTarget();
        Guid id = f.Host.Active!.Id;
        var save = f.MakeSave();
        // 文档原本不是工程：这次提交把它升级成了专有格式。
        Assert.Equal(new SaveOutcome.Committed(f.Target, 1) { Upgraded = true },
            await save.SaveAsync(new SaveRequest(id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Equal(f.Target, f.Host.Active.Path);
        Assert.False(f.Host.Active.IsDirty);
        Assert.Equal(1, f.Dialogs.Upgrades);
        Assert.Equal(existing ? 1 : 0, f.Dialogs.OverwriteCount);

        var directory = Directory.CreateDirectory(Path.Combine(f.Folder, "relocated"));
        string relocated = Path.Combine(directory.FullName, "copy.ftif");
        f.Dialogs.Targets.Enqueue(new SaveTarget(relocated, SaveFormat.Ftif));
        f.Host.Active = f.Host.Active with { Revision = 2 };
        f.Capture.Snapshot = PersistenceFixture.Snapshot(f.Host.Active);

        Assert.Equal(new SaveOutcome.Committed(relocated, 2), await save.SaveAsync(new SaveRequest(id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(new SaveOutcome.Committed(relocated, 2), await save.SaveAsync(new SaveRequest(id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Equal(relocated, f.Host.BrowserSelection);
        Assert.Equal(new[] { f.Target, relocated, relocated }, f.Host.Recent);
        Assert.Equal(f.Host.Active.Revision, f.Host.Active.SavedRevision);
        Assert.Equal(relocated, f.Host.Active.Path);
        Assert.Equal(1, f.Dialogs.Upgrades);
        Assert.Equal(existing ? 1 : 0, f.Dialogs.OverwriteCount);
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        Assert.Equal(2, f.Host.History.Length);
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp", SearchOption.AllDirectories));
        using var final = File.OpenRead(relocated);
        TestCodec.ReadDocument(final);
    }

    [Theory]
    [InlineData(2560, 1445, 145)]
    [InlineData(1024, 762, 191)]
    [InlineData(512, 5, 3)]
    [InlineData(1536, 867, 145)]
    public async Task ProjectSaveRoundsThumbnailHalfUp(int width, int height, int thumbnailHeight)
    {
        using var f = new PersistenceFixture();
        var ct = TestContext.Current.CancellationToken;
        var active = f.Host.Active!;
        var pixels = new PixelBuffer(width, height, PixelLayout.Rgb24, new byte[width * height * 3]);
        f.Capture.Snapshot = new DocumentSnapshot(active.Id, active.Revision, pixels, pixels,
            PersistenceFixture.Trace(width, height, []), PersistenceFixture.DefaultDpi);
        var save = new SaveService(new DocumentOperationGate(), f.Host, f.Dialogs, f.Capture,
            new FtifCodec(PersistenceFixture.Limits), PersistenceFixture.Serializer, PersistenceFixture.Limits, "1.0");
        var outcome = await save.SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), ct);

        Assert.IsType<SaveOutcome.Committed>(outcome);
        using var input = File.OpenRead(f.Target);
        var thumbnail = FtifReader.TryReadThumbnail(input, new FtifReadOptions(PersistenceFixture.Limits), ct);
        Assert.NotNull(thumbnail);
        Assert.Equal((256, thumbnailHeight), (thumbnail.Width, thumbnail.Height));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveUsesTheTimestampOfTheCommittedTarget(bool replace)
    {
        using var f = new PersistenceFixture();
        if (replace)
            f.InstallOldTarget(asActiveProject: true);
        var active = f.Host.Active!;
        var ct = TestContext.Current.CancellationToken;
        f.Files.AfterCommit = () => File.SetLastWriteTimeUtc(f.Target, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var result = await f.MakeSave().SaveAsync(new SaveRequest(active.Id, SaveIntent.Save), ct);

        Assert.IsType<SaveOutcome.Committed>(result);
        Assert.Equal(f.Files.GetStamp(f.Target), f.Host.Active!.OpeningStamp);
    }

    [Fact]
    public async Task Save_ProtectedImportAndInvalidSuffixReturnToPicker()
    {
        using var f = new PersistenceFixture();
        File.Move(f.Source, f.Target);
        f.Host.Active = f.Host.Active! with { Path = f.Target };
        f.Dialogs.Protect = SaveDecision.SaveAs;
        string modified = Path.Combine(f.Folder, "other.png");
        string valid = Path.Combine(f.Folder, "other.ftif");
        f.Dialogs.Targets.Enqueue(new SaveTarget(modified, SaveFormat.Ftif));
        f.Dialogs.Targets.Enqueue(new SaveTarget(valid, SaveFormat.Ftif));
        f.Dialogs.CorrectExtension = true;
        Assert.Equal(new SaveOutcome.Committed(valid, 1) { Upgraded = true },
            await f.MakeSave().SaveAsync(new SaveRequest(f.Host.Active.Id, SaveIntent.Save), TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Dialogs.Protections);
        Assert.Equal(1, f.Dialogs.ExtensionErrors);
        Assert.Equal(0, f.Dialogs.OverwriteCount);
        Assert.False(File.Exists(modified));
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Target));
    }

    [Fact]
    public async Task Save_LateCancellationAndBadNotificationKeepCommit()
    {
        using var f = new PersistenceFixture();
        using var ct = new CancellationTokenSource();
        var save = f.MakeSave();
        f.Files.AfterCommit = ct.Cancel;
        save.Committed += _ => throw new IOException("刷新浏览失败");
        int successfulSubscribers = 0;
        save.Committed += _ =>
        {
            successfulSubscribers++;
            return Task.CompletedTask;
        };

        Assert.IsType<SaveOutcome.Committed>(await save.SaveAsync(new SaveRequest(f.Host.Active!.Id, SaveIntent.Save), ct.Token));
        Assert.Equal(1, successfulSubscribers);
        Assert.False(f.Host.Active!.IsDirty);
        Assert.Equal(f.Target, f.Host.Active.Path);
        Assert.Equal(f.SourceBytes, File.ReadAllBytes(f.Source));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Fact]
    public async Task SaveAsViaDirectorySymlinkAliasProtectsOriginalAndReplacementSources()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var f = new PersistenceFixture();
        string realDir = Path.Combine(f.Folder, "real");
        string aliasDir = Path.Combine(f.Folder, "alias");
        Directory.CreateDirectory(realDir);
        Directory.CreateSymbolicLink(aliasDir, realDir);

        string origPath = Path.Combine(realDir, "original.png");
        string replacedPath = Path.Combine(realDir, "replacement.png");
        byte[] origBytes = "original image bytes"u8.ToArray();
        byte[] replacedBytes = "replacement image bytes"u8.ToArray();
        File.WriteAllBytes(origPath, origBytes);
        File.WriteAllBytes(replacedPath, replacedBytes);

        f.Host.Active = f.Host.Active! with
        {
            Path = origPath,
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(origPath)!.Value,
            ProtectedSourcePath = origPath,
            ProtectedSourcePaths = [origPath, replacedPath]
        };

        string aliasOrig = Path.Combine(aliasDir, "original.png");
        string aliasReplaced = Path.Combine(aliasDir, "replacement.png");
        f.Dialogs.Protect = SaveDecision.Cancel;

        // Current non-FTIF image via directory symlink alias must be blocked.
        f.Dialogs.Targets.Enqueue(new SaveTarget(aliasOrig, SaveFormat.Png));
        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave().SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Dialogs.Protections);
        Assert.Equal(origBytes, File.ReadAllBytes(origPath));

        // Protected replacement source via directory symlink alias must be blocked.
        f.Dialogs.Targets.Enqueue(new SaveTarget(aliasReplaced, SaveFormat.Png));
        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave().SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(2, f.Dialogs.Protections);
        Assert.Equal(replacedBytes, File.ReadAllBytes(replacedPath));

        // Even when active session is an editable .ftif project, saving as .ftif or .png over alias of protected source must be blocked.
        string projectPath = Path.Combine(realDir, "project.ftif");
        File.WriteAllBytes(projectPath, "project bytes"u8.ToArray());
        f.Host.Active = f.Host.Active! with
        {
            Path = projectPath,
            IsFtifProject = true,
            OpeningStamp = f.Files.GetStamp(projectPath)!.Value,
            ProtectedSourcePath = origPath,
            ProtectedSourcePaths = [origPath, replacedPath]
        };
        f.Dialogs.Targets.Enqueue(new SaveTarget(aliasOrig, SaveFormat.Png));
        Assert.IsType<SaveOutcome.Cancelled>(await f.MakeSave().SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(3, f.Dialogs.Protections);
        Assert.Equal(origBytes, File.ReadAllBytes(origPath));
    }

    [Fact]
    public async Task SaveAsBlocksWhenDirectorySymlinkRetargetsToProtectedSourceBeforeCommit()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var f = new PersistenceFixture();
        string otherDir = Path.Combine(f.Folder, "other");
        string realDir = Path.Combine(f.Folder, "real");
        string aliasDir = Path.Combine(f.Folder, "alias");
        Directory.CreateDirectory(otherDir);
        Directory.CreateDirectory(realDir);
        Directory.CreateSymbolicLink(aliasDir, otherDir);

        string protectedPath = Path.Combine(realDir, "target.png");
        byte[] protectedBytes = "protected source bytes"u8.ToArray();
        File.WriteAllBytes(protectedPath, protectedBytes);

        f.Host.Active = f.Host.Active! with
        {
            Path = protectedPath,
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(protectedPath)!.Value,
            ProtectedSourcePath = protectedPath
        };

        string aliasTarget = Path.Combine(aliasDir, "target.png");
        f.Dialogs.Targets.Enqueue(new SaveTarget(aliasTarget, SaveFormat.Png));

        // Retarget symlink after target selection (during capture/before write) so it now points to the protected file.
        bool retargeted = false;
        f.Capture.BeforeCapture = () =>
        {
            if (retargeted)
                return;
            retargeted = true;
            Directory.Delete(aliasDir);
            Directory.CreateSymbolicLink(aliasDir, realDir);
        };

        var failed = Assert.IsType<SaveOutcome.Failed>(await f.MakeSave().SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.True(retargeted);
        Assert.Equal(Lv6.Remark.Localization.Strings.Browser_ExportProtectSource, failed.UserMessage);
        Assert.Equal(protectedBytes, File.ReadAllBytes(protectedPath));
    }

    [Fact]
    public void SaveSessionEqualityComparesProtectedSourcePathsByValue()
    {
        var stamp = new FileStamp(12, new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc));
        var id = Guid.NewGuid();
        var baseSession = new SaveSession(id, "/tmp/a.png", false, false, 1, 1, stamp, "/tmp/a.png");

        var first = baseSession with { ProtectedSourcePaths = ["/tmp/a.png", "/tmp/b.png"] };
        var second = baseSession with { ProtectedSourcePaths = ["/tmp/b.png", "/tmp/a.png"] };
        var different = baseSession with { ProtectedSourcePaths = ["/tmp/a.png", "/tmp/c.png"] };
        var nullPaths = baseSession with { ProtectedSourcePaths = null };
        var emptyPaths = baseSession with { ProtectedSourcePaths = [] };

        Assert.Equal(first, second);
        Assert.True(first == second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, different);
        Assert.False(first == different);
        Assert.Equal(nullPaths, emptyPaths);
        Assert.Equal(nullPaths.GetHashCode(), emptyPaths.GetHashCode());
        Assert.NotEqual(first, emptyPaths);
    }

    [Fact]
    public async Task SaveAsBlocksWhenTargetIdentityIsUnknownForProtectedSource()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var f = new PersistenceFixture();
        string protectedPath = Path.Combine(f.Folder, "protected.png");
        File.WriteAllBytes(protectedPath, "protected source bytes"u8.ToArray());

        string loopA = Path.Combine(f.Folder, "loop-a.png");
        string loopB = Path.Combine(f.Folder, "loop-b.png");
        File.CreateSymbolicLink(loopA, loopB);
        File.CreateSymbolicLink(loopB, loopA);

        f.Host.Active = f.Host.Active! with
        {
            Path = protectedPath,
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(protectedPath)!.Value,
            ProtectedSourcePath = protectedPath
        };
        f.Dialogs.Targets.Enqueue(new SaveTarget(loopA, SaveFormat.Png));

        var failed = Assert.IsType<SaveOutcome.Failed>(await f.MakeSave().SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(Lv6.Remark.Localization.Strings.Save_ProtectedIdentityUnknown, failed.UserMessage);
        Assert.Equal(loopA, failed.TargetPath);
        Assert.Equal("protected source bytes"u8.ToArray(), File.ReadAllBytes(protectedPath));
    }

    [Fact]
    public void CompareFileIdentityReturnsDifferentSameAndUnknown()
    {
        var idA = new FileObjectId(1, 100, 0);
        var idB = new FileObjectId(1, 200, 0);
        var dirId = new FileObjectId(1, 10, 0);

        Assert.Equal(FileIdentityMatch.Same, SaveService.CompareFileIdentity(
            "/tmp/a.png",
            "/tmp/b.png",
            readFileId: _ => idA,
            probePresence: _ => FilePresence.Exists,
            resolvePath: p => p));

        Assert.Equal(FileIdentityMatch.Different, SaveService.CompareFileIdentity(
            "/tmp/a.png",
            "/tmp/b.png",
            readFileId: p => p.EndsWith("a.png", StringComparison.Ordinal) ? idA : idB,
            probePresence: _ => FilePresence.Exists,
            resolvePath: p => p));

        Assert.Equal(FileIdentityMatch.Unknown, SaveService.CompareFileIdentity(
            "/tmp/a.png",
            "/tmp/b.png",
            readFileId: _ => throw new IOException("probe failed"),
            probePresence: _ => FilePresence.Exists,
            resolvePath: p => p));

        // Existing files whose own ID cannot be read MUST return Unknown even when the parent directory ID is readable.
        Assert.Equal(FileIdentityMatch.Unknown, SaveService.CompareFileIdentity(
            "/tmp/shared-dir/hardlink1.png",
            "/tmp/shared-dir/hardlink2.png",
            readFileId: p => p == "/tmp/shared-dir" ? dirId : null,
            probePresence: _ => FilePresence.Exists,
            resolvePath: p => p));

        // A genuinely missing new target in a readable directory is safely Different from an existing file.
        Assert.Equal(FileIdentityMatch.Different, SaveService.CompareFileIdentity(
            "/tmp/shared-dir/new-output.png",
            "/tmp/shared-dir/existing.png",
            readFileId: p => p switch
            {
                "/tmp/shared-dir/existing.png" => idA,
                "/tmp/shared-dir" => dirId,
                _ => null
            },
            probePresence: p => p.EndsWith("new-output.png", StringComparison.Ordinal)
                ? FilePresence.Missing
                : FilePresence.Exists,
            resolvePath: p => p));

        Assert.Equal(FileIdentityMatch.Same, SaveService.CompareFileIdentity(
            "/tmp/alias.png",
            "/tmp/real.png",
            readFileId: _ => throw new IOException("probe failed"),
            probePresence: _ => FilePresence.Unknown,
            resolvePath: _ => "/tmp/real.png"));
    }

    [Fact]
    public void CompareFileIdentityDirectorySymlinkLoopReturnsUnknown()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var f = new PersistenceFixture();
        string loopDirA = Path.Combine(f.Folder, "loop-dir-a");
        string loopDirB = Path.Combine(f.Folder, "loop-dir-b");
        Directory.CreateSymbolicLink(loopDirA, loopDirB);
        Directory.CreateSymbolicLink(loopDirB, loopDirA);

        string protectedPath = Path.Combine(f.Folder, "protected.png");
        File.WriteAllBytes(protectedPath, "protected"u8.ToArray());

        string candidateInLoop = Path.Combine(loopDirA, "output.png");
        Assert.Equal(FileIdentityMatch.Unknown, SaveService.CompareFileIdentity(candidateInLoop, protectedPath));
    }

    [Fact]
    public async Task SaveAsThreeStateIdentityHandlesDifferentSameAndUnknownBranches()
    {
        using var f = new PersistenceFixture();
        string protectedPath = Path.Combine(f.Folder, "protected.png");
        string safeTarget = Path.Combine(f.Folder, "safe.png");
        byte[] protectedBytes = "protected source bytes"u8.ToArray();
        File.WriteAllBytes(protectedPath, protectedBytes);

        f.Host.Active = f.Host.Active! with
        {
            Path = protectedPath,
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(protectedPath)!.Value,
            ProtectedSourcePath = protectedPath
        };

        var save = f.MakeSave();

        // Unknown against existing target -> recoverable failure pointing to target; user can retry with another path.
        string existingTarget = Path.Combine(f.Folder, "existing-unknown.png");
        File.WriteAllBytes(existingTarget, "existing"u8.ToArray());
        save.FileIdentityComparerForTest = (_, _) => FileIdentityMatch.Unknown;
        f.Dialogs.Targets.Enqueue(new SaveTarget(existingTarget, SaveFormat.Png));
        var unknownOutcome = Assert.IsType<SaveOutcome.Failed>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(Lv6.Remark.Localization.Strings.Save_ProtectedIdentityUnknown, unknownOutcome.UserMessage);
        Assert.Equal(existingTarget, unknownOutcome.TargetPath);
        Assert.Equal(0, f.Dialogs.Protections);
        Assert.Equal("existing"u8.ToArray(), File.ReadAllBytes(existingTarget));

        // Same -> existing ProtectSourceAsync path.
        save.FileIdentityComparerForTest = (_, _) => FileIdentityMatch.Same;
        f.Dialogs.Protect = SaveDecision.Cancel;
        f.Dialogs.Targets.Enqueue(new SaveTarget(safeTarget, SaveFormat.Png));
        Assert.IsType<SaveOutcome.Cancelled>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(1, f.Dialogs.Protections);
        Assert.False(File.Exists(safeTarget));

        // Different -> exports normally.
        save.FileIdentityComparerForTest = (_, _) => FileIdentityMatch.Different;
        f.Dialogs.Targets.Enqueue(new SaveTarget(safeTarget, SaveFormat.Png));
        Assert.IsType<SaveOutcome.ExportedOnly>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.True(File.Exists(safeTarget));
        Assert.Equal(protectedBytes, File.ReadAllBytes(protectedPath));
    }

    [Fact]
    public async Task SaveAsIdentityBecomesUnknownDuringReadbackVerifyAbortsCleansTempAndKeepsOriginal()
    {
        using var f = new PersistenceFixture();
        string protectedPath = Path.Combine(f.Folder, "protected.png");
        string targetPath = Path.Combine(f.Folder, "output.png");
        byte[] protectedBytes = "protected source bytes"u8.ToArray();
        byte[] originalTargetBytes = "existing target bytes"u8.ToArray();
        File.WriteAllBytes(protectedPath, protectedBytes);
        File.WriteAllBytes(targetPath, originalTargetBytes);

        f.Host.Active = f.Host.Active! with
        {
            Path = protectedPath,
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(protectedPath)!.Value,
            ProtectedSourcePath = protectedPath
        };

        var save = f.MakeSave();
        FileIdentityMatch state = FileIdentityMatch.Different;
        bool switchedDuringReadback = false;
        save.FileIdentityComparerForTest = (_, _) => state;
        f.Dialogs.Overwrite = SaveDecision.Proceed;
        f.Files.BeforeOpenRead = tempPath =>
        {
            Assert.True(File.Exists(tempPath));
            switchedDuringReadback = true;
            state = FileIdentityMatch.Unknown;
        };
        f.Dialogs.Targets.Enqueue(new SaveTarget(targetPath, SaveFormat.Png));

        var failed = Assert.IsType<SaveOutcome.Failed>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.True(switchedDuringReadback);
        Assert.Equal(Lv6.Remark.Localization.Strings.Save_ProtectedIdentityUnknown, failed.UserMessage);
        Assert.Equal(originalTargetBytes, File.ReadAllBytes(targetPath));
        Assert.Equal(protectedBytes, File.ReadAllBytes(protectedPath));
        Assert.Empty(Directory.GetFiles(f.Folder, "*.tmp"));
    }

    [Fact]
    public void ComparePathAgainstFileIdHandlesSameDifferentMissingAndUnreadable()
    {
        var protectedId = new FileObjectId(1, 100, 0);
        var otherId = new FileObjectId(1, 200, 0);

        Assert.Equal(FileIdentityMatch.Same, SaveService.ComparePathAgainstFileId(
            "/tmp/b.png",
            protectedId,
            readFileId: _ => protectedId,
            probePresence: _ => FilePresence.Exists));

        Assert.Equal(FileIdentityMatch.Different, SaveService.ComparePathAgainstFileId(
            "/tmp/c.png",
            protectedId,
            readFileId: _ => otherId,
            probePresence: _ => FilePresence.Exists));

        Assert.Equal(FileIdentityMatch.Different, SaveService.ComparePathAgainstFileId(
            "/tmp/new.png",
            protectedId,
            readFileId: _ => null,
            probePresence: _ => FilePresence.Missing));

        Assert.Equal(FileIdentityMatch.Unknown, SaveService.ComparePathAgainstFileId(
            "/tmp/existing-no-id.png",
            protectedId,
            readFileId: _ => null,
            probePresence: _ => FilePresence.Exists));
    }

    // T4: Plain image opened via real ImageImportDispatcher + DesktopWindows through symlink B, symlink retargeted to C before SaveAs over B -> MUST refuse and preserve B.
    [AvaloniaFact]
    public async Task T4PlainImageOpenedViaSymlinkRetargetedBeforeSaveAsStillProtectsOriginalFile()
    {
        if (!OperatingSystem.IsLinux())
            return;

        string folder = Path.Combine(Path.GetTempPath(), $"lv6-t4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string settingsDir = Path.Combine(folder, "settings");
        string logDir = Path.Combine(folder, "logs");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(logDir);

        string fileB = Path.Combine(folder, "plain-b.png");
        string fileC = Path.Combine(folder, "plain-c.png");
        string aliasPath = Path.Combine(folder, "plain-alias.png");
        using (var bitmapB = new SKBitmap(32, 32, SKColorType.Bgra8888, SKAlphaType.Opaque))
        using (var bitmapC = new SKBitmap(32, 32, SKColorType.Bgra8888, SKAlphaType.Opaque))
        {
            bitmapB.Erase(SKColors.Blue);
            bitmapC.Erase(SKColors.Green);
            using var imgB = SKImage.FromBitmap(bitmapB);
            using var imgC = SKImage.FromBitmap(bitmapC);
            using var dataB = imgB.Encode(SKEncodedImageFormat.Png, 100);
            using var dataC = imgC.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(fileB, dataB.ToArray());
            File.WriteAllBytes(fileC, dataC.ToArray());
        }
        byte[] bytesB = File.ReadAllBytes(fileB);
        File.CreateSymbolicLink(aliasPath, fileB);

        await using var diagnostics = new FileEditorDiagnosticsSink(settingsDir, logDir, "0.9.0-test");
        var store = new SettingsStore(settingsDir, logDir);
        var initial = await store.LoadAsync(CancellationToken.None);
        var dialogs = new TestDialogs { Protect = SaveDecision.Cancel };
        var desktop = new DesktopWindows(() => { }, null, store, diagnostics, initial, "0.9.0-test",
            saveDialogs: dialogs, activateWindow: _ => { });
        try
        {
            var host = (IDocumentSwitchHost)desktop;
            var limits = new FtifLimits();
            var importer = new ImageImportDispatcher(new FtifCodec(limits), new Lv6.Remark.Core.Persistence.TraceSerializer(), limits);

            var imported = (ImportedDocument)await importer.OpenAsync(
                new ImportRequest(aliasPath, ImportPurpose.Edit), CancellationToken.None);
            Assert.NotNull(imported.OpeningFileId);
            Assert.Equal(FileObjectId.Read(fileB), imported.OpeningFileId);

            host.BeginOpen(aliasPath);
            host.Install(imported, SwitchReason.OpenFromBrowser);
            Dispatcher.UIThread.RunJobs();

            // Retarget alias from B -> C after DesktopWindows recorded B's OpeningFileId.
            File.Delete(aliasPath);
            File.CreateSymbolicLink(aliasPath, fileC);

            dialogs.Targets.Enqueue(new SaveTarget(fileB, SaveFormat.Png));
            await desktop.Editor.Model.SaveAsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, dialogs.Protections);
            Assert.Equal(bytesB, File.ReadAllBytes(fileB));
        }
        finally
        {
            desktop.Dispose();
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    // H2: Confirmed-missing new target must succeed even if a protected source path produces Unknown during identity probing.
    [Fact]
    public async Task SaveAsUnknownFromUnreadableSourcePathStillAllowsConfirmedMissingNewTarget()
    {
        using var f = new PersistenceFixture();
        string missingTarget = Path.Combine(f.Folder, "brand-new-missing.png");
        string protectedPath = Path.Combine(f.Folder, "unreadable-source.png");
        File.WriteAllBytes(protectedPath, "src"u8.ToArray());

        f.Host.Active = f.Host.Active! with
        {
            Path = Path.Combine(f.Folder, "project.ftif"),
            IsFtifProject = true,
            OpeningStamp = f.Files.GetStamp(protectedPath)!.Value,
            ProtectedSourcePath = protectedPath
        };
        var save = f.MakeSave();
        save.FileIdentityComparerForTest = (_, _) => FileIdentityMatch.Unknown;

        f.Dialogs.Targets.Enqueue(new SaveTarget(missingTarget, SaveFormat.Png));
        Assert.IsType<SaveOutcome.ExportedOnly>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.True(File.Exists(missingTarget));
    }

    // T5: Unknown initial protected source identity blocks overwriting existing/unknown targets, allows confirmed-missing new target.
    [Fact]
    public async Task T5UnknownProtectedSourceIdentityBlocksExistingAndUnknownAllowsConfirmedMissing()
    {
        using var f = new PersistenceFixture();
        string existingTarget = Path.Combine(f.Folder, "existing.png");
        string missingTarget = Path.Combine(f.Folder, "brand-new.png");
        byte[] existingBytes = "keep-existing"u8.ToArray();
        File.WriteAllBytes(existingTarget, existingBytes);

        f.Host.Active = f.Host.Active! with
        {
            Path = Path.Combine(f.Folder, "unidentifiable.png"),
            IsFtifProject = false,
            OpeningStamp = f.Files.GetStamp(existingTarget)!.Value,
            ProtectedSourcePath = null
        };
        var save = f.MakeSave();
        save.HasUnknownProtectedSourceProvider = () => true;

        // Existing target -> Unknown failure, original untouched.
        f.Dialogs.Targets.Enqueue(new SaveTarget(existingTarget, SaveFormat.Png));
        var existingOutcome = Assert.IsType<SaveOutcome.Failed>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.Equal(Lv6.Remark.Localization.Strings.Save_ProtectedIdentityUnknown, existingOutcome.UserMessage);
        Assert.Equal(existingBytes, File.ReadAllBytes(existingTarget));

        // Confirmed-missing new target -> succeeds.
        f.Dialogs.Targets.Enqueue(new SaveTarget(missingTarget, SaveFormat.Png));
        Assert.IsType<SaveOutcome.ExportedOnly>(await save.SaveAsync(
            new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
        Assert.True(File.Exists(missingTarget));

        // Directory symlink loop target (probe unknown) -> Unknown failure.
        if (OperatingSystem.IsLinux())
        {
            string loopA = Path.Combine(f.Folder, "t5-loop-a");
            string loopB = Path.Combine(f.Folder, "t5-loop-b");
            Directory.CreateSymbolicLink(loopA, loopB);
            Directory.CreateSymbolicLink(loopB, loopA);
            string loopTarget = Path.Combine(loopA, "out.png");
            f.Dialogs.Targets.Enqueue(new SaveTarget(loopTarget, SaveFormat.Png));
            var loopOutcome = Assert.IsType<SaveOutcome.Failed>(await save.SaveAsync(
                new SaveRequest(f.Host.Active.Id, SaveIntent.SaveAs), TestContext.Current.CancellationToken));
            Assert.Equal(Lv6.Remark.Localization.Strings.Save_ProtectedIdentityUnknown, loopOutcome.UserMessage);
        }
    }
}
