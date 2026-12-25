using System.Buffers.Binary;
using System.Text;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Browser;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tiff;
using Lv6.Remark.Tiff.Tests;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.BatchConversion;

public sealed class BatchConversionTests
{
    private static readonly FtifLimits Limits = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void SafeReportNeverIncludesPathsNamesOrRawErrors()
    {
        const string source = "/private/病人.ftif";
        const string target = "/private/病人-2.tif";
        var result = new BatchConversionResult(false,
        [
            new(source, BatchFileStatus.Renamed, target),
            new(source, BatchFileStatus.Failed, target, "错误 /private/病人.ftif"),
            new(source, BatchFileStatus.Skipped, target),
            new(source, BatchFileStatus.Stopped)
        ]);

        Assert.DoesNotContain("病人", result.SafeReport);
        Assert.DoesNotContain("/private", result.SafeReport);
        Assert.Contains("第 1 项", result.SafeReport);
        Assert.Contains("第 4 项", result.SafeReport);
        Assert.Contains(source, result.Report);
        Assert.Contains(target, result.Report);
    }

    [Theory]
    [InlineData(@"C:\a.ftif", "C/a.tif")]
    [InlineData(@"C:\Source\Dir1\a.ftif", "C/Source/Dir1/a.tif")]
    [InlineData(@"\\server\share\a.ftif", "server/share/a.tif")]
    [InlineData(@"\\server\share\Dir\a.ftif", "server/share/Dir/a.tif")]
    [InlineData(@"\\?\UNC\server\share\a.ftif", "server/share/a.tif")]
    public void StructureRetainsDriveOrShare(string source, string relative)
    {
        string output = Path.Combine(Path.GetTempPath(), "lv6-output");
        var settings = new BatchConversionSettings { Location = BatchOutputLocation.PreserveStructure, Directory = output };
        Assert.Equal(Path.Combine(output, relative.Replace('/', Path.DirectorySeparatorChar)),
            BatchConversionService.GetTargetPath(source, settings));
    }

    [Theory]
    [InlineData("InPlace", ExportFormat.Tiff, ".tif")]
    [InlineData("Flatten", ExportFormat.Png, ".png")]
    [InlineData("PreserveStructure", ExportFormat.Jpeg, ".jpg")]
    public async Task ConvertsToEachFormatAndCreatesOutputDirectories(string mode, ExportFormat format, string extension)
    {
        using var files = new BrowserTestFiles();
        string source = Project(files, "源/子目录/样张.FTIF");
        byte[] original = File.ReadAllBytes(source);
        string output = Path.Combine(files.Directory, "输出", "目录");
        var location = Enum.Parse<BatchOutputLocation>(mode);
        var settings = new BatchConversionSettings { Location = location, Directory = output, Format = format };
        string expected = location switch
        {
            BatchOutputLocation.InPlace => Path.ChangeExtension(source, extension),
            BatchOutputLocation.Flatten => Path.Combine(output, "样张" + extension),
            _ => Path.Combine(output, RelativeStructure(source, extension))
        };

        var result = await RunAsync([source], settings);

        Assert.Equal(expected, Assert.Single(result.Files).Target);
        Assert.Equal(BatchFileStatus.Converted, result.Files[0].Status);
        Assert.Equal(original, File.ReadAllBytes(source));
        if (format == ExportFormat.Tiff)
        {
            using var flat = File.OpenRead(expected);
            Assert.Equal(TiffKind.Standard, FtifReader.Probe(flat, new FtifReadOptions(Limits)));
        }
        else
        {
            using var image = SKCodec.Create(expected);
            Assert.Equal(format == ExportFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, image.EncodedFormat);
            Assert.Equal((16, 16), (image.Info.Width, image.Info.Height));
        }
    }

    [Fact]
    public async Task NormalizationPreservesDropOrderAndPreflightReadsOnlySignatureAndVersion()
    {
        using var files = new BrowserTestFiles();
        string good = Project(files, "一个.FTIF");
        string corrupt = files.Add("坏.ftif", [1, 2, 3]);
        byte[] bytes = File.ReadAllBytes(good);
        BinaryPrimitives.WriteUInt16LittleEndian(ProjectRecoveryTests.FindFieldValue(bytes, 65001), 2);
        string future = files.Add("以后.ftif", bytes);
        string normalTiff = Path.ChangeExtension(good, ".tif");
        await RunAsync([good]);
        string unsigned = files.Add("普通.ftif", File.ReadAllBytes(normalTiff));
        string missing = Path.Combine(files.Directory, "已移走.ftif");
        string folder = Path.Combine(files.Directory, "文件夹.ftif");
        Directory.CreateDirectory(folder);
        string compositeCorrupt = files.Add("成图.ftif", ChangeManifest(File.ReadAllBytes(good), "composite"));

        var (paths, ignored) = BatchConversionService.NormalizeInputs(
            [good, corrupt, Path.Combine(files.Directory, ".", "一个.FTIF"), future, unsigned, missing, folder,
                normalTiff, null, compositeCorrupt]);
        Assert.Equal(3, ignored);
        Assert.Equal([good, corrupt, future, unsigned, missing, compositeCorrupt], paths);

        var result = await Service().PreflightAsync(paths, Ct);
        Assert.Equal("共 6 个文件：可转换 2 · 异常 4", result.Summary);
        Assert.Collection(result.Files,
            item => Assert.Null(item.Error),
            item => Assert.Contains("TIFF 文件头", item.Error),
            item => Assert.Contains("不支持的工程格式版本", item.Error),
            item => Assert.Contains("未找到工程签名", item.Error),
            item => Assert.Equal(Strings.Browser_ExportSourceUnreadable, item.Error),
            item => Assert.Null(item.Error));

        // Older readers can still extract a compatible composite from a future container.
        Assert.Equal(BatchFileStatus.Converted, Assert.Single((await RunAsync([future])).Files).Status);
    }

    [Theory]
    [InlineData("Overwrite", "Overwritten", "Skipped", 2)]
    [InlineData("Skip", "Skipped", "Skipped", 2)]
    [InlineData("OverwriteAll", "Overwritten", "Overwritten", 1)]
    [InlineData("SkipAll", "Skipped", "Skipped", 1)]
    [InlineData("Stop", "Stopped", "Stopped", 1)]
    public async Task AskChoicesScopeAllDecisionsToTheCurrentBatch(string answer, string first, string second, int count)
    {
        using var files = new BrowserTestFiles();
        string a = Project(files, "a.ftif");
        string b = Project(files, "b.ftif");
        string targetA = files.Add("a.tif", [1]);
        string targetB = files.Add("b.tif", [2]);
        var prompts = new List<string>();
        var service = Service();
        var choice = Enum.Parse<BatchOverwriteChoice>(answer);
        var result = await RunAsync([a, b], service: service, ask: path =>
        {
            prompts.Add(path);
            return Task.FromResult(prompts.Count == 1 ? choice : BatchOverwriteChoice.Skip);
        });

        Assert.Equal([Enum.Parse<BatchFileStatus>(first), Enum.Parse<BatchFileStatus>(second)],
            result.Files.Select(file => file.Status));
        Assert.Equal(count == 2 ? [targetA, targetB] : new[] { targetA }, prompts);
        Assert.Equal(first is "Skipped" or "Stopped", File.ReadAllBytes(targetA).SequenceEqual(new byte[] { 1 }));
        Assert.Equal(second is "Skipped" or "Stopped", File.ReadAllBytes(targetB).SequenceEqual(new byte[] { 2 }));
        var again = await RunAsync([a], service: service, ask: path =>
        {
            Assert.Equal(targetA, path);
            return Task.FromResult(BatchOverwriteChoice.Skip);
        });
        Assert.Equal(BatchFileStatus.Skipped, Assert.Single(again.Files).Status);
    }

    [Fact]
    public async Task FlattenedCollisionsAreHandledWhenWritten()
    {
        using var files = new BrowserTestFiles();
        string a = Project(files, "one/duplicate.ftif");
        string b = Project(files, "two/duplicate.ftif");
        string output = Path.Combine(files.Directory, "out");
        var settings = new BatchConversionSettings { Location = BatchOutputLocation.Flatten, Directory = output };
        var result = await RunAsync([a, b], settings, ask: path =>
        {
            Assert.Equal(Path.Combine(output, "duplicate.tif"), path);
            Assert.True(File.Exists(path));
            return Task.FromResult(BatchOverwriteChoice.Skip);
        });
        Assert.Equal([BatchFileStatus.Converted, BatchFileStatus.Skipped], result.Files.Select(file => file.Status));
        Assert.Single(Directory.GetFiles(output));
    }

    [Theory]
    [InlineData("Overwrite", "Overwritten")]
    [InlineData("AddSuffix", "Renamed")]
    public async Task FlattenedCollisionsFollowTheConfiguredPolicyWithoutAsking(string policy, string second)
    {
        var existing = Enum.Parse<BatchExistingTarget>(policy);
        using var files = new BrowserTestFiles();
        string a = Project(files, "one/duplicate.ftif");
        string b = Project(files, "two/duplicate.ftif");
        string output = Path.Combine(files.Directory, "out");
        string target = Path.Combine(output, "duplicate.tif");
        var settings = new BatchConversionSettings
        {
            Location = BatchOutputLocation.Flatten,
            Directory = output,
            ExistingTarget = existing
        };

        var result = await RunAsync([a, b], settings, Service(new LocalClock()));

        Assert.Equal([BatchFileStatus.Converted, Enum.Parse<BatchFileStatus>(second)], result.Files.Select(file => file.Status));
        if (existing == BatchExistingTarget.Overwrite)
        {
            Assert.Equal([target, target], result.Files.Select(file => file.Target));
            Assert.True(File.Exists(target));
        }
        else
        {
            Assert.Equal([target, Path.Combine(output, "duplicate-20261204-081500.tif")], result.Files.Select(file => file.Target));
            Assert.Equal(2, Directory.GetFiles(output).Length);
        }
    }

    [Fact]
    public async Task ForceOverwritePreservesOriginalOnFailureAndNeverAsks()
    {
        using var files = new BrowserTestFiles();
        string broken = files.Add("坏.ftif", [3, 4, 5]);
        string good = Project(files, "正常.ftif");
        string previous = files.Add("坏.tif", [7, 8]);
        string target = files.Add("正常.tif", [9]);
        var settings = new BatchConversionSettings { ExistingTarget = BatchExistingTarget.Overwrite };

        var result = await RunAsync([broken, good], settings);

        Assert.Equal("成功 1 · 跳过 0 · 失败 1 · 未处理 0", result.Summary);
        Assert.Equal(Strings.Browser_ExportCompositeUnreadable, result.Files[0].Reason);
        Assert.Equal(BatchFileStatus.Overwritten, result.Files[1].Status);
        Assert.Equal(new byte[] { 7, 8 }, File.ReadAllBytes(previous));
        Assert.True(File.ReadAllBytes(target).Length > 1);
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp"));
    }

    [Fact]
    public async Task OverwriteRejectsExternalModificationWhileWaiting()
    {
        using var files = new BrowserTestFiles();
        string source = Project(files, "a.ftif");
        string target = files.Add("a.tif", [1]);
        byte[] changed = [2, 3, 4];
        var result = await RunAsync([source], ask: path =>
        {
            File.WriteAllBytes(path, changed);
            return Task.FromResult(BatchOverwriteChoice.Overwrite);
        });

        Assert.Equal(Strings.Browser_ExportTargetChanged, Assert.Single(result.Files).Reason);
        Assert.Equal(changed, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData(0, "a-20261204-081500.tif")]
    [InlineData(1, "a-20261204-081500-2.tif")]
    [InlineData(2, "a-20261204-081500-3.tif")]
    public async Task AddSuffixUsesLocalTimeOnlyWhenNeeded(int occupiedSuffixes, string expected)
    {
        using var files = new BrowserTestFiles();
        string clean = Project(files, "clean.ftif");
        string source = Project(files, "a.ftif");
        files.Add("a.tif", [1]);
        for (int index = 1; index <= occupiedSuffixes; index++)
            files.Add(index == 1 ? "a-20261204-081500.tif" : $"a-20261204-081500-{index}.tif", [2]);

        var settings = new BatchConversionSettings { ExistingTarget = BatchExistingTarget.AddSuffix };
        var result = await RunAsync([clean, source], settings, Service(new LocalClock()));
        Assert.Equal(BatchFileStatus.Converted, result.Files[0].Status);
        Assert.Equal("clean.tif", Path.GetFileName(result.Files[0].Target));
        Assert.Equal(BatchFileStatus.Renamed, result.Files[1].Status);
        Assert.Equal(expected, Path.GetFileName(result.Files[1].Target));
        Assert.Equal($"已另存为 {expected}", result.Files[1].Description);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(files.Directory, "a.tif")));
    }

    [Fact]
    public async Task StopFinishesCurrentFileAndRecordsEveryRemainingInput()
    {
        using var files = new BrowserTestFiles();
        string first = Project(files, "先.ftif");
        string second = Project(files, "后.ftif");
        using var stop = new CancellationTokenSource();
        var progress = new List<BatchProgress>();

        var result = await RunAsync([first, second], stop: stop.Token, progress: new CaptureProgress(item =>
        {
            progress.Add(item);
            if (item.Source == first)
                stop.Cancel();
        }));

        Assert.Equal([BatchFileStatus.Converted, BatchFileStatus.Stopped], result.Files.Select(file => file.Status));
        Assert.True(File.Exists(Path.ChangeExtension(first, ".tif")));
        Assert.False(File.Exists(Path.ChangeExtension(second, ".tif")));
        Assert.Equal([0, 1, 2], progress.Select(item => item.Completed));
        Assert.Contains("未处理（已停止）", result.Report);
        Assert.Contains(Path.ChangeExtension(first, ".tif"), result.Report);
        Assert.EndsWith("成功 1 · 跳过 0 · 失败 0 · 未处理 1", result.Report);
    }

    [Fact]
    public async Task VerifyReportsCanvasVersionAndEachHashWithZeroWrites()
    {
        using var files = new BrowserTestFiles();
        byte[] project = ProjectRecoveryTests.CreateProject(Ct);
        byte[] future = (byte[])project.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(ProjectRecoveryTests.FindFieldValue(future, 65001), 2);
        byte[] canvas = (byte[])project.Clone();
        int dimension = canvas.AsSpan().IndexOf("\"canvas\":[16,16]"u8);
        Assert.True(dimension >= 0);
        canvas[dimension + "\"canvas\":[1".Length] = (byte)'7';
        string[] paths =
        [
            files.Add("正常.ftif", project), files.Add("底图.ftif", ChangeManifest((byte[])project.Clone(), "base")),
            files.Add("轨迹.ftif", ChangeManifest((byte[])project.Clone(), "trace")),
            files.Add("成图.ftif", ChangeManifest((byte[])project.Clone(), "composite")),
            files.Add("版本.ftif", future), files.Add("画布.ftif", canvas)
        ];
        var original = paths.Select(File.ReadAllBytes).ToArray();
        string output = Path.Combine(files.Directory, "不能创建");
        var settings = new BatchConversionSettings { Location = BatchOutputLocation.PreserveStructure, Directory = output };

        var result = await RunAsync(paths, settings, verifyOnly: true);

        Assert.Equal("通过 1 · 失败 5 · 未处理 0", result.Summary);
        Assert.Collection(result.Files,
            file => Assert.Equal(BatchFileStatus.Verified, file.Status),
            file => Assert.Equal(Strings.BatchConversion_BaseHash, file.Reason),
            file => Assert.Equal(Strings.BatchConversion_TraceHash, file.Reason),
            file => Assert.Equal(Strings.BatchConversion_CompositeHash, file.Reason),
            file => Assert.Contains("不支持的工程格式版本", file.Reason),
            file => Assert.Contains("尺寸与清单不一致", file.Reason));
        Assert.False(Directory.Exists(output));
        Assert.Equal(paths.Length, Directory.GetFileSystemEntries(files.Directory).Length);
        Assert.Equal(original, paths.Select(File.ReadAllBytes).ToArray());
        Assert.Contains($"“{paths[3]}”：校验失败（成图哈希与工程清单不一致）", result.Report);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("trace")]
    public async Task ConvertsSavedRgbaCompositeAndDpiDespiteDamageElsewhere(string part)
    {
        using var files = new BrowserTestFiles();
        var document = TiffFixture.Document(TiffFixture.Pattern(17, 131, PixelLayout.Rgba32Straight));
        string path = files.Add("部分损坏.ftif", ChangeManifest(TiffFixture.Encode(document), part));

        var result = await RunAsync([path]);

        var file = Assert.Single(result.Files);
        Assert.Equal(BatchFileStatus.Converted, file.Status);
        using var input = File.OpenRead(file.Target!);
        using var expected = new MemoryStream();
        TiffEncoder.Write(expected, document.Composite, document.Dpi, TiffFixture.WriteOptions, Ct);
        Assert.Equal(expected.ToArray(), File.ReadAllBytes(file.Target!));
        TiffFixture.SamePixels(document.Composite, FtifReader.ReadFirstPage(input, TiffFixture.ReadOptions, out var dpi, Ct));
        Assert.Equal(document.Dpi, dpi);
    }

    [Fact]
    public async Task CompositeHashMismatchPreventsOutput()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("坏成图.ftif", ChangeManifest(ProjectRecoveryTests.CreateProject(Ct), "composite"));
        var result = await RunAsync([path]);
        Assert.Equal(BatchFileStatus.Failed, Assert.Single(result.Files).Status);
        Assert.False(File.Exists(Path.ChangeExtension(path, ".tif")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectsTheSourceOnEitherSideOfASymbolicLink(bool sourceIsLink)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows 创建符号链接取决于系统权限。");
        using var files = new BrowserTestFiles();
        string stored = Project(files, sourceIsLink ? "a.tif" : "a.ftif");
        byte[] original = File.ReadAllBytes(stored);
        string link = Path.ChangeExtension(stored, sourceIsLink ? ".ftif" : ".tif");
        File.CreateSymbolicLink(link, stored);

        var result = await RunAsync([sourceIsLink ? link : stored],
            new BatchConversionSettings { ExistingTarget = BatchExistingTarget.Overwrite });

        Assert.Equal(Strings.Browser_ExportProtectSource, Assert.Single(result.Files).Reason);
        Assert.Equal(original, File.ReadAllBytes(stored));
        Assert.Equal(stored, new FileInfo(link).LinkTarget);
    }

    [Fact]
    public async Task ProtectsTheSourceWhenAnOutputDirectoryLinkHasALinkedParent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows 创建符号链接取决于系统权限。");
        using var files = new BrowserTestFiles();
        string stored = Project(files, "real/sub/a.tif");
        byte[] original = File.ReadAllBytes(stored);
        string source = Path.Combine(files.Directory, "a.ftif");
        File.CreateSymbolicLink(source, stored);
        string alias = Path.Combine(files.Directory, "alias");
        Directory.CreateSymbolicLink(alias, Path.Combine(files.Directory, "real"));
        string output = Path.Combine(files.Directory, "out");
        Directory.CreateSymbolicLink(output, Path.Combine(alias, "sub"));

        var result = await RunAsync([source], new BatchConversionSettings
        {
            Directory = output,
            Location = BatchOutputLocation.Flatten,
            ExistingTarget = BatchExistingTarget.Overwrite
        });

        Assert.Equal(Strings.Browser_ExportProtectSource, Assert.Single(result.Files).Reason);
        Assert.Equal(original, File.ReadAllBytes(stored));
    }

    [Theory]
    [InlineData(BatchOutputLocation.InPlace, ExportFormat.Tiff, ".tif")]
    [InlineData(BatchOutputLocation.Flatten, ExportFormat.Png, ".png")]
    public async Task OverwriteProtectsAQueuedInputThatIsAnotherExportTarget(
        BatchOutputLocation location, ExportFormat format, string extension)
    {
        using var files = new BrowserTestFiles();
        string a = Project(files, location == BatchOutputLocation.InPlace ? "a.ftif" : "源/a.ftif");
        string output = Path.Combine(files.Directory, "输出");
        string target = location == BatchOutputLocation.InPlace
            ? Path.ChangeExtension(a, extension)
            : Path.Combine(output, "a" + extension);
        // 对话框清单只接收 .ftif；这里把以导出目标扩展名落盘的另一份工程直接交给服务，
        // 固定服务层对任意输入清单的保护：清单里 b 的完整路径就是 a 的导出目标。
        string b = files.Add(Path.GetRelativePath(files.Directory, target), ProjectRecoveryTests.CreateProject(Ct, width: 96));
        DateTime stamp = new(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(b, stamp);
        byte[] original = File.ReadAllBytes(b);
        var settings = new BatchConversionSettings
        {
            Location = location,
            Directory = location == BatchOutputLocation.InPlace ? null : output,
            Format = format,
            ExistingTarget = BatchExistingTarget.Overwrite
        };

        var result = await RunAsync([a, b], settings);

        // a 的目标就是清单里的 b，拒绝写出；b 自己的目标仍是 b（已是导出扩展名），同样拒绝。
        Assert.Equal([BatchFileStatus.Failed, BatchFileStatus.Failed], result.Files.Select(file => file.Status));
        Assert.Equal([b, b], result.Files.Select(file => file.Target));
        Assert.Equal([Strings.Browser_ExportProtectSource, Strings.Browser_ExportProtectSource],
            result.Files.Select(file => file.Reason));
        Assert.Equal("成功 0 · 跳过 0 · 失败 2 · 未处理 0", result.Summary);
        Assert.Equal(original, File.ReadAllBytes(b));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(b));
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OverwriteProtectsAQueuedInputReachedThroughASymbolicLink()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows 创建符号链接取决于系统权限。");
        using var files = new BrowserTestFiles();
        string stored = Project(files, "a.tif");
        byte[] original = File.ReadAllBytes(stored);
        DateTime stamp = new(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(stored, stamp);
        string a = Project(files, "a.ftif");
        string b = Path.Combine(files.Directory, "b.ftif");
        File.CreateSymbolicLink(b, stored);
        // 两个输入都以 .ftif 进入清单；只有解析链接后才发现 a 的目标就是 b 指向的工程。
        var (queued, ignored) = BatchConversionService.NormalizeInputs([a, b]);
        Assert.Equal([a, b], queued);
        Assert.Equal(0, ignored);

        var result = await RunAsync([a, b], new BatchConversionSettings { ExistingTarget = BatchExistingTarget.Overwrite });

        Assert.Equal([BatchFileStatus.Failed, BatchFileStatus.Converted], result.Files.Select(file => file.Status));
        Assert.Equal(stored, result.Files[0].Target);
        Assert.Equal(Strings.Browser_ExportProtectSource, result.Files[0].Reason);
        // 单张失败不中断整批：b 仍导出到自己的位置。
        Assert.Equal(Path.ChangeExtension(b, ".tif"), result.Files[1].Target);
        using var flat = File.OpenRead(result.Files[1].Target!);
        Assert.Equal(TiffKind.Standard, FtifReader.Probe(flat, new FtifReadOptions(Limits)));
        Assert.Equal("成功 1 · 跳过 0 · 失败 1 · 未处理 0", result.Summary);
        Assert.Equal(original, File.ReadAllBytes(stored));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(stored));
        Assert.Equal(stored, new FileInfo(b).LinkTarget);
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedAndUnprocessedSourcesFollowTheListOrderAndExcludeSuccesses()
    {
        using var files = new BrowserTestFiles();
        string first = Project(files, "甲.ftif");
        string broken = files.Add("乙.ftif", [1, 2, 3]);
        string third = Project(files, "丙.ftif");
        string fourth = Project(files, "丁.ftif");
        string fifth = Project(files, "戊.ftif");
        files.Add("丁.tif", [1]);
        using var stop = new CancellationTokenSource();

        // 丁的目标已存在，选择跳过；之后停止，戊成为未处理项。
        var result = await RunAsync([first, broken, third, fourth, fifth], stop: stop.Token,
            ask: _ => Task.FromResult(BatchOverwriteChoice.Skip),
            progress: new CaptureProgress(item =>
            {
                if (item.Source == fourth)
                    stop.Cancel();
            }));

        Assert.Equal([BatchFileStatus.Converted, BatchFileStatus.Failed, BatchFileStatus.Converted, BatchFileStatus.Skipped,
                BatchFileStatus.Stopped], result.Files.Select(file => file.Status));
        Assert.Equal([broken], result.FailedSources);
        Assert.Equal([fifth], result.UnprocessedSources);
        Assert.Equal("成功 2 · 跳过 1 · 失败 1 · 未处理 1", result.Summary);
    }

    [Fact]
    public async Task VerifyFailuresAreRetryableSources()
    {
        using var files = new BrowserTestFiles();
        string good = Project(files, "正常.ftif");
        string broken = files.Add("坏.ftif", [1, 2, 3]);

        var result = await RunAsync([good, broken], verifyOnly: true);

        Assert.Equal([BatchFileStatus.Verified, BatchFileStatus.VerificationFailed], result.Files.Select(file => file.Status));
        Assert.Equal([broken], result.FailedSources);
        Assert.Empty(result.UnprocessedSources);
        Assert.Equal("通过 1 · 失败 1 · 未处理 0", result.Summary);
    }

    [Fact]
    public async Task ResumeChecksChangedSourceBeforeAskingToOverwrite()
    {
        using var files = new BrowserTestFiles();
        string source = Project(files, "a.ftif");
        string target = files.Add("a.tif", [7]);
        Assert.Null(Assert.Single((await Service().PreflightAsync([source], Ct)).Files).Error);
        File.WriteAllBytes(source, [1, 2, 3]);
        int prompts = 0;
        var result = await RunAsync([source], protectedSources: [source], ask: _ =>
        {
            prompts++;
            return Task.FromResult(BatchOverwriteChoice.Skip);
        });
        Assert.Equal(0, prompts);
        Assert.Equal(BatchFileStatus.Failed, Assert.Single(result.Files).Status);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task SubsetRunStillProtectsEveryOriginalInput()
    {
        using var files = new BrowserTestFiles();
        string a = Project(files, "a.ftif");
        // b 不在本轮路径里，但它的完整路径就是 a 的导出目标，且属于原清单。
        string b = files.Add("a.tif", ProjectRecoveryTests.CreateProject(Ct, width: 96));
        byte[] original = File.ReadAllBytes(b);
        DateTime stamp = new(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(b, stamp);
        var settings = new BatchConversionSettings { ExistingTarget = BatchExistingTarget.Overwrite };

        var result = await RunAsync([a], settings, protectedSources: [a, b]);

        Assert.Equal(BatchFileStatus.Failed, Assert.Single(result.Files).Status);
        Assert.Equal(Strings.Browser_ExportProtectSource, result.Files[0].Reason);
        Assert.Equal(original, File.ReadAllBytes(b));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(b));
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp", SearchOption.AllDirectories));

        // 不传完整清单时同一子集会改写 b：保护来自 protectedSources，而不是别的路径。
        var unprotected = await RunAsync([a], settings);
        Assert.Equal(BatchFileStatus.Overwritten, Assert.Single(unprotected.Files).Status);
        Assert.False(File.ReadAllBytes(b).SequenceEqual(original));
    }

    private static byte[] ChangeManifest(byte[] bytes, string key)
    {
        var marker = Encoding.UTF8.GetBytes($"\"{key}\":\"sha256:");
        int index = bytes.AsSpan().IndexOf(marker);
        Assert.True(index >= 0);
        ref byte digit = ref bytes[index + marker.Length];
        digit = digit == (byte)'0' ? (byte)'1' : (byte)'0';
        return bytes;
    }

    private static string RelativeStructure(string source, string extension)
    {
        string root = Path.GetPathRoot(source)!;
        string relative = Path.ChangeExtension(source[root.Length..], extension);
        return OperatingSystem.IsWindows() ? Path.Combine(root[..1], relative) : relative;
    }

    private static string Project(BrowserTestFiles files, string path) =>
        files.Add(path, ProjectRecoveryTests.CreateProject(Ct));

    private static BatchConversionService Service(TimeProvider? clock = null) => new(Limits, new FtifCodec(Limits), clock);

    private static Task<BatchConversionResult> RunAsync(IReadOnlyList<string> paths, BatchConversionSettings? settings = null,
        BatchConversionService? service = null, Func<string, Task<BatchOverwriteChoice>>? ask = null, bool verifyOnly = false,
        IProgress<BatchProgress>? progress = null, CancellationToken? stop = null, IReadOnlyList<string>? protectedSources = null) =>
        (service ?? Service()).RunAsync(paths, settings ?? new(), 90, verifyOnly,
            ask ?? (_ => throw new Xunit.Sdk.XunitException("不应弹出覆盖询问。")), progress, stop ?? Ct, protectedSources);

    private sealed class CaptureProgress(Action<BatchProgress> report) : IProgress<BatchProgress>
    {
        public void Report(BatchProgress value) => report(value);
    }

    private sealed class LocalClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 4, 0, 15, 0, TimeSpan.Zero);
    }
}
