using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed class BrowserExportTests
{
    private static readonly FtifLimits Limits = new();

    [Theory]
    [InlineData("截图.ftif", "截图.tif")]
    [InlineData("子目录/截图.草稿.FTIF", "子目录/截图.草稿.tif")]
    public async Task QuickExportUsesSameDirectoryAndStandardTiff(string input, string expected)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string source = files.Add(input, project);
        var dialogs = new Dialogs();
        var result = await Exporter(dialogs).ExportAsync(source, quick: true, 90, ct);
        string path = Assert.IsType<SaveOutcome.ExportedOnly>(result).Path;

        Assert.Equal(Path.Combine(files.Directory, expected), path);
        Assert.Empty(dialogs.Picks);
        Assert.Empty(dialogs.Overwrites);
        Assert.Equal(project, File.ReadAllBytes(source));

        using var inputStream = File.OpenRead(source);
        var read = new FtifReadOptions(Limits);
        var composite = FtifReader.ReadComposite(inputStream, read, out var dpi, ct);
        using var cliOutput = new MemoryStream();
        TiffEncoder.Write(cliOutput, composite, dpi, new FtifWriteOptions(Limits), ct);
        Assert.Equal(cliOutput.ToArray(), File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuickExportChecksOverwriteDecision(bool overwrite)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("a.ftif", ProjectRecoveryTests.CreateProject(ct));
        byte[] existing = [1, 2, 3];
        string path = files.Add("a.tif", existing);
        var dialogs = new Dialogs { Overwrite = _ => overwrite };

        var outcome = await Exporter(dialogs).ExportAsync(source, quick: true, 90, ct);

        Assert.Empty(dialogs.Picks);
        Assert.Equal([path], dialogs.Overwrites);
        if (overwrite)
        {
            Assert.IsType<SaveOutcome.ExportedOnly>(outcome);
            using var output = File.OpenRead(path);
            Assert.Equal(TiffKind.Standard, FtifReader.Probe(output, new FtifReadOptions(Limits)));
        }
        else
        {
            Assert.IsType<SaveOutcome.Cancelled>(outcome);
            Assert.Equal(existing, File.ReadAllBytes(path));
        }
    }

    [Theory]
    [InlineData(SaveFormat.Tiff, "tif")]
    [InlineData(SaveFormat.Png, "png")]
    [InlineData(SaveFormat.Jpeg, "jpg")]
    public async Task ExportUsesSelectedLocationAndEncoding(SaveFormat format, string extension)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("a.ftif", ProjectRecoveryTests.CreateProject(ct));
        string path = Path.ChangeExtension(files.Add("out/placeholder"), extension);
        var dialogs = new Dialogs { Target = new SaveTarget(path, format) };

        Assert.Equal(path, Assert.IsType<SaveOutcome.ExportedOnly>(
            await Exporter(dialogs).ExportAsync(source, quick: false, 90, ct)).Path);
        Assert.Equal([Path.ChangeExtension(source, ".tif")], dialogs.Picks);

        if (format == SaveFormat.Tiff)
        {
            using var output = File.OpenRead(path);
            Assert.Equal(TiffKind.Standard, FtifReader.Probe(output, new FtifReadOptions(Limits)));
        }
        else
        {
            using var codec = SKCodec.Create(path);
            Assert.Equal(format == SaveFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg,
                codec.EncodedFormat);
            Assert.Equal((16, 16), (codec.Info.Width, codec.Info.Height));
        }
    }

    [Theory]
    [InlineData(ExportFormat.Tiff)]
    [InlineData(ExportFormat.Png)]
    [InlineData(ExportFormat.Jpeg)]
    public async Task ExportSuggestsTiffRegardlessOfQuickFormat(ExportFormat quickFormat)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("a.ftif", ProjectRecoveryTests.CreateProject(ct));
        string path = Path.ChangeExtension(source, ".tif");
        var dialogs = new Dialogs { Target = new SaveTarget(path, SaveFormat.Tiff) };

        // 普通导出的目标对话框固定以 TIFF 为默认格式（ExportTargetDialog），建议路径必须与之一致；
        // 「快速导出格式」设置只影响快速导出，不能把 .png／.jpg 的建议路径带进普通导出。
        var result = await Exporter(dialogs).ExportAsync(source, quick: false, 90, ct, quickFormat);

        Assert.Equal(path, Assert.IsType<SaveOutcome.ExportedOnly>(result).Path);
        Assert.Equal([Path.ChangeExtension(source, ".tif")], dialogs.Picks);
        Assert.Empty(dialogs.Overwrites);
        using var output = File.OpenRead(path);
        Assert.Equal(TiffKind.Standard, FtifReader.Probe(output, new FtifReadOptions(Limits)));
    }

    [Theory]
    [InlineData(ExportFormat.Tiff, "tif")]
    [InlineData(ExportFormat.Png, "png")]
    [InlineData(ExportFormat.Jpeg, "jpg")]
    public async Task QuickExportFollowsConfiguredQuickFormat(ExportFormat quickFormat, string extension)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string source = files.Add("a.ftif", project);
        var dialogs = new Dialogs();

        // 快速导出不弹目标对话框，路径与编码都按配置的快速导出格式落盘。
        var result = await Exporter(dialogs).ExportAsync(source, quick: true, 90, ct, quickFormat);

        string path = Assert.IsType<SaveOutcome.ExportedOnly>(result).Path;

        Assert.Equal(Path.ChangeExtension(source, extension), path);
        Assert.Empty(dialogs.Picks);
        Assert.Empty(dialogs.Overwrites);
        Assert.Equal(project, File.ReadAllBytes(source));
        if (quickFormat == ExportFormat.Tiff)
        {
            using var output = File.OpenRead(path);
            Assert.Equal(TiffKind.Standard, FtifReader.Probe(output, new FtifReadOptions(Limits)));
        }
        else
        {
            using var codec = SKCodec.Create(path);
            Assert.Equal(quickFormat == ExportFormat.Png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg,
                codec.EncodedFormat);
            Assert.Equal((16, 16), (codec.Info.Width, codec.Info.Height));
        }
    }

    [Fact]
    public async Task CorruptCompositeKeepsExistingOutputAndReportsChineseReason()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("a.ftif", [1, 2, 3]);
        string path = files.Add("a.tif", [4, 5, 6]);
        var dialogs = new Dialogs { Overwrite = _ => true };

        var result = Assert.IsType<SaveOutcome.Failed>(await Exporter(dialogs)
            .ExportAsync(source, quick: true, 90, TestContext.Current.CancellationToken));

        Assert.Contains(Strings.Browser_ExportCompositeUnreadable, result.UserMessage);
        Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp"));
    }

    [Fact]
    public async Task ChangedTargetIsPreservedAfterOverwriteConfirmation()
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("a.ftif", ProjectRecoveryTests.CreateProject(ct));
        string path = files.Add("a.tif", [1]);
        byte[] changed = [2, 3];
        var dialogs = new Dialogs
        {
            Overwrite = destination =>
            {
                File.WriteAllBytes(destination, changed);
                return true;
            }
        };

        var result = Assert.IsType<SaveOutcome.Failed>(await Exporter(dialogs)
            .ExportAsync(source, quick: true, 90, ct));

        Assert.Contains(Strings.Browser_ExportTargetChanged, result.UserMessage);
        Assert.Equal(changed, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(files.Directory, "*.tmp"));
    }

    [Theory]
    [InlineData("missing/output.png", SaveFormat.Png, nameof(Strings.Browser_ExportDirectoryMissing))]
    [InlineData("output.tif", SaveFormat.Png, nameof(Strings.Browser_ExportExtensionMismatch))]
    [InlineData("a.ftif", SaveFormat.Ftif, nameof(Strings.Browser_ExportExtensionMismatch))]
    public async Task InvalidTargetFailsWithoutWriting(string relative, SaveFormat format, string reasonKey)
    {
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string source = files.Add("a.ftif", project);
        string destination = Path.Combine(files.Directory, relative);
        var dialogs = new Dialogs { Target = new SaveTarget(destination, format) };

        var result = Assert.IsType<SaveOutcome.Failed>(await Exporter(dialogs)
            .ExportAsync(source, quick: false, 90, ct));

        Assert.Contains(Strings.ResourceManager.GetString(reasonKey)!, result.UserMessage);
        Assert.Equal(destination, result.TargetPath);
        Assert.Empty(dialogs.Overwrites);
        Assert.Equal(project, File.ReadAllBytes(source));
        Assert.Equal(source, Assert.Single(Directory.GetFiles(files.Directory)));
    }

    [AvaloniaTheory]
    [InlineData("a.FTIF", true)]
    [InlineData("a.tif", false)]
    [InlineData("a.png", false)]
    public void ContextMenuOffersExportsOnlyForFtif(string path, bool hasExport)
    {
        var window = new BrowserWindow();
        try
        {
            var tile = new BrowserWindowThumbnailTile(window, path, 168, 256);
            var headers = tile.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header);
            Assert.Equal(hasExport, headers.Contains(Strings.Browser_Export));
            Assert.Equal(hasExport, headers.Contains(Strings.Browser_QuickExport));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(SaveFormat.Tiff, "截图", "截图.tif")]
    [InlineData(SaveFormat.Png, "目录.草稿/截图", "目录.草稿/截图.png")]
    [InlineData(SaveFormat.Jpeg, "截图", "截图.jpg")]
    public async Task ExportTargetDialogCompletesMissingExtensionWithSelectedFormat(
        SaveFormat format, string typed, string expected)
    {
        var owner = new BrowserWindow();
        try
        {
            owner.Show();
            using var files = new BrowserTestFiles();
            var (pending, selector, path, export) = OpenExportTargetDialog(owner, Path.Combine(files.Directory, "截图.tif"));

            // 先选格式再改路径：反过来会触发切换格式时的改名，测不到导出时的补全。
            selector.SelectedIndex = FormatIndex(format);
            path.Text = Path.Combine(files.Directory, typed);
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var target = await pending.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            Assert.Equal(Path.Combine(files.Directory, expected), target?.Path);
            Assert.Equal(format, target?.Format);
        }
        finally
        {
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(SaveFormat.Tiff, "a.TIFF")]
    [InlineData(SaveFormat.Tiff, "a.tiff")]
    [InlineData(SaveFormat.Png, "a.PNG")]
    [InlineData(SaveFormat.Jpeg, "a.JPEG")]
    [InlineData(SaveFormat.Jpeg, "a.jpeg")]
    public async Task ExportTargetDialogKeepsMatchingExtension(SaveFormat format, string name)
    {
        var owner = new BrowserWindow();
        try
        {
            owner.Show();
            using var files = new BrowserTestFiles();
            string expected = Path.Combine(files.Directory, name);
            var (pending, selector, path, export) = OpenExportTargetDialog(owner, Path.Combine(files.Directory, "a.tif"));

            selector.SelectedIndex = FormatIndex(format);
            path.Text = expected;
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(new SaveTarget(expected, format), await pending.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken));
        }
        finally
        {
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(SaveFormat.Tiff, "a.png", ".tif / .tiff")]
    [InlineData(SaveFormat.Png, "a.bmp", ".png")]
    [InlineData(SaveFormat.Jpeg, "a.webp", ".jpg / .jpeg")]
    public async Task ExportTargetDialogNamesExpectedExtensionAndStaysOpen(
        SaveFormat format, string name, string expectedSuffixes)
    {
        var owner = new BrowserWindow();
        try
        {
            owner.Show();
            using var files = new BrowserTestFiles();
            string mismatch = Path.Combine(files.Directory, name);
            var (pending, selector, path, export) = OpenExportTargetDialog(owner, Path.Combine(files.Directory, "a.tif"));
            var dialog = Assert.Single(owner.OwnedWindows);

            selector.SelectedIndex = FormatIndex(format);
            path.Text = mismatch;
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            // 未知后缀不改写：错误里点名所选格式应有的后缀，对话框留着让用户改。
            Assert.False(pending.IsCompleted);
            var error = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Classes.Contains("danger"));
            Assert.True(error.IsVisible);
            Assert.Contains(FormatName(format), error.Text);
            Assert.Contains(expectedSuffixes, error.Text);
            Assert.Equal(mismatch, path.Text);

            string accepted = Path.ChangeExtension(mismatch, expectedSuffixes.Split(" / ")[0]);
            path.Text = accepted;
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new SaveTarget(accepted, format), await pending.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken));
        }
        finally
        {
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExportTargetDialogRejectsRelativePath()
    {
        var owner = new BrowserWindow();
        try
        {
            owner.Show();
            var (pending, _, path, export) = OpenExportTargetDialog(owner, Path.Combine(Path.GetTempPath(), "截图.tif"));
            var dialog = Assert.Single(owner.OwnedWindows);

            path.Text = "截图";
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.False(pending.IsCompleted);
            var error = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Classes.Contains("danger"));
            Dispatcher.UIThread.RunJobs();
            Assert.True(error.IsVisible);
            Assert.Equal(Strings.Browser_ChooseLocalFile, error.Text);
            dialog.Close();
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken));
        }
        finally
        {
            owner.Close();
        }
    }

    private static (Task<SaveTarget?> Pending, ComboBox Format, TextBox Path, Button Export) OpenExportTargetDialog(
        Window owner, string suggested)
    {
        var pending = new BrowserExportDialogs(owner).PickTargetAsync(suggested, TestContext.Current.CancellationToken);
        var dialog = Assert.Single(owner.OwnedWindows);
        Dispatcher.UIThread.RunJobs();
        return (pending,
            Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), box => box.Name == "ExportFormat"),
            Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), box => box.Name == "ExportPath"),
            Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault));
    }

    private static int FormatIndex(SaveFormat format) => format switch
    {
        SaveFormat.Png => 1,
        SaveFormat.Jpeg => 2,
        _ => 0
    };

    private static string FormatName(SaveFormat format) => format switch
    {
        SaveFormat.Png => Strings.Browser_ExportPng,
        SaveFormat.Jpeg => Strings.Browser_ExportJpeg,
        _ => Strings.Browser_ExportTiff
    };

    private static BrowserExportService Exporter(Dialogs dialogs) => new(Limits, new FtifCodec(Limits), dialogs);

    private sealed class Dialogs : IBrowserExportDialogs
    {
        public SaveTarget? Target { get; init; }
        public Func<string, bool>? Overwrite { get; init; }
        public List<string> Picks { get; } = [];
        public List<string> Overwrites { get; } = [];

        public Task<SaveTarget?> PickTargetAsync(string suggestedPath, CancellationToken ct)
        {
            Picks.Add(suggestedPath);
            return Task.FromResult(Target);
        }

        public Task<bool> ConfirmOverwriteAsync(string path, CancellationToken ct)
        {
            Overwrites.Add(path);
            return Task.FromResult(Overwrite?.Invoke(path) ?? false);
        }
    }
}
