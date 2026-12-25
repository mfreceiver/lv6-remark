using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Browser;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tiff;
using Xunit;

namespace Lv6.Remark.Tests.BatchConversion;

[Collection(UiTestCollection.Name)]
public sealed class BatchConversionDialogTests
{
    private static readonly System.Text.CompositeFormat BatchConversionCumulativeTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_Cumulative);
    private static readonly System.Text.CompositeFormat BatchConversionRoundTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_Round);
    private static readonly System.Text.CompositeFormat BatchConversionFailedTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_Failed);
    private static readonly CompositeFormat ResumeRetryFailedFormat = CompositeFormat.Parse(Strings.Resume_RetryFailed);
    private static readonly CompositeFormat ResumeContinueUnprocessedFormat = CompositeFormat.Parse(Strings.Resume_ContinueUnprocessed);
    private static readonly CompositeFormat PreflightSummaryFormat = CompositeFormat.Parse(Strings.BatchConversion_PreflightSummary);
    private static readonly CompositeFormat BatchConversionWaitingFormat = CompositeFormat.Parse(Strings.BatchConversion_Waiting);

    [AvaloniaFact]
    public void ToolbarForwardsBatchConversionEvenWithNoDocument()
    {
        using var motion = new MotionOverride(true);
        var window = new EditorWindow(null, applyTheme: false);
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var toolbar = Assert.Single(window.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var button = toolbar.FindControl<Button>("BatchConversionButton")!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal(Strings.BatchConversion_Entry, AutomationProperties.GetName(button));
            Assert.True(string.IsNullOrEmpty(window.Model.ImageFilePath));

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(window.OwnedWindows);
            int requested = 0;
            window.BatchConversionRequested += (_, _) => requested++;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, requested);
        }
        finally { window.CloseAfterApproval(); }
    }

    [AvaloniaFact]
    public async Task AddsFilesPreflightsConvertsAndShowsTheReport()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("测试.ftif", ProjectRecoveryTests.CreateProject(ct));
        var dialogs = new Picker([source, source, files.Add("忽略.png")]);
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => source, dialogs, ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog, owner.OwnedWindows);
            Assert.False(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);
            Assert.False(FindButton(dialog, Strings.BatchConversion_VerifyOnly).IsEnabled);
            Assert.True(FindButton(dialog, Strings.BatchConversion_Cancel).IsEnabled);
            ComboBoxes(dialog)[2].SelectedIndex = (int)BatchExistingTarget.Overwrite;
            Assert.True(Text(dialog, Strings.BatchConversion_OverwriteRisk));
            ComboBoxes(dialog)[2].SelectedIndex = (int)BatchExistingTarget.Ask;
            Assert.False(Text(dialog, Strings.BatchConversion_OverwriteRisk));

            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, "共 1 个文件：可转换 1 · 异常 0"), ct);
            Assert.True(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), item =>
                item.IsEffectivelyVisible && item.Text == "只支持 FTIF 文件，已忽略 1 个。");
            await WaitForAsync(() => Text(dialog, "“测试.ftif”有未保存的修改，转换结果不含这些修改。"), ct);
            Assert.True(Text(dialog, Strings.BatchConversion_Ready));

            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, "成功 1 · 跳过 0 · 失败 0 · 未处理 0"), ct);
            Assert.False(FindButton(dialog, Strings.BatchConversion_OpenOutput).IsVisible);
            Assert.True(Text(dialog, Strings.BatchConversion_Converted));
            Click(dialog, Strings.BatchConversion_CopyReport);
            await WaitForAsync(() => Text(dialog, Strings.BatchConversion_ReportCopied), ct);
            string? summary = await dialog.Clipboard!.TryGetTextAsync();
            Assert.DoesNotContain(source, summary!);
            Assert.DoesNotContain(Path.GetFileName(source), summary!);
            var includePaths = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                box => Equals(box.Content, Strings.BatchConversion_IncludePaths));
            includePaths.IsChecked = true;
            Click(dialog, Strings.BatchConversion_CopyReport);
            await WaitForAsync(async () => (await dialog.Clipboard!.TryGetTextAsync())?.Contains(source, StringComparison.Ordinal) == true, ct);
            Click(dialog, Strings.BatchConversion_Done);
            var result = Assert.IsType<BatchConversionResult>(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(Path.ChangeExtension(source, ".tif"), Assert.Single(result.Files).Target);
            Assert.True(File.Exists(Path.ChangeExtension(source, ".tif")));
        }
        finally { owner.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloseDuringConversionStopsAndStillShowsResults(bool escape)
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string first = files.Add("先.ftif", project);
        string second = files.Add("后.ftif", project);
        string target = files.Add("后.tif", [1, 2, 3]);
        var picker = new Picker([first, second], async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return BatchOverwriteChoice.Stop;
        });
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, picker, ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => FindButton(dialog, Strings.BatchConversion_Start).IsEnabled, ct);
            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, string.Format(Strings.BatchConversion_Waiting, target)), ct);
            if (escape)
                dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            else
                dialog.Close();
            await WaitForAsync(() => Text(dialog, "成功 1 · 跳过 0 · 失败 0 · 未处理 1"), ct);
            Assert.False(closed.IsCompleted);
            Assert.True(File.Exists(Path.ChangeExtension(first, ".tif")));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
            Click(dialog, Strings.BatchConversion_Done);
            Assert.NotNull(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally { owner.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmConflictFocusesSkipAndEscapeOrCloseReturnsStop(bool escape)
    {
        using var motion = new MotionOverride(true);
        var ct = TestContext.Current.CancellationToken;
        var owner = new Window();
        owner.Show();
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "现有文件.tif");
            var answer = new BatchConversionDialogs().ConfirmOverwriteAsync(owner, path, ct);
            Dispatcher.UIThread.RunJobs();
            var modal = Assert.Single(owner.OwnedWindows);
            Assert.True(FindButton(modal, Strings.BatchConversion_Skip).IsFocused);
            Assert.True(Text(modal, string.Format(Strings.BatchConversion_ConflictMessage, path)));
            if (escape)
                modal.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            else
                modal.Close();
            Assert.Equal(BatchOverwriteChoice.Stop, await answer.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task EscapeClosesAnOpenDropDownBeforeTheDialog()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("测试.ftif", ProjectRecoveryTests.CreateProject(ct));
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, new Picker([source]), ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => FindButton(dialog, Strings.BatchConversion_Start).IsEnabled, ct);
            var format = ComboBoxes(dialog)[0];
            format.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();

            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");

            Assert.True(dialog.IsVisible);
            Assert.False(closed.IsCompleted);
            Assert.False(format.IsDropDownOpen);
            FindButton(dialog, Strings.BatchConversion_Cancel).Focus();
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            await closed.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(dialog.IsVisible);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task RemoveAndClearUpdateThePreflight()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string first = files.Add("甲.ftif", project);
        string second = files.Add("乙.ftif", project);
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, new Picker([first, second]), ct);
        owner.Show();
        try
        {
            _ = dialog.ShowAsync(owner);
            var list = FileList(dialog);
            var remove = FindButton(dialog, Strings.BatchConversion_Remove);
            var clear = FindButton(dialog, Strings.BatchConversion_Clear);
            Assert.True(Text(dialog, Strings.BatchConversion_DropFiles));
            Assert.False(remove.IsEnabled);
            Assert.False(clear.IsEnabled);

            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, "共 2 个文件：可转换 2 · 异常 0"), ct);
            Assert.False(remove.IsEnabled);
            Assert.True(clear.IsEnabled);

            list.SelectedIndex = 0;
            Assert.True(remove.IsEnabled);
            Click(dialog, Strings.BatchConversion_Remove);
            await WaitForAsync(() => Text(dialog, "共 1 个文件：可转换 1 · 异常 0"), ct);
            Assert.Single(list.Items);
            Assert.False(Text(dialog, Strings.BatchConversion_DropFiles));

            Click(dialog, Strings.BatchConversion_Clear);
            await WaitForAsync(() => Text(dialog, Strings.BatchConversion_DropFiles), ct);
            Assert.Empty(list.Items);
            Assert.False(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);
            Assert.False(clear.IsEnabled);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task DirectoryOutputRequiresAFolderFiltersUnsuccessfulAndOffersTheOutputFolder()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string good = files.Add("正常.ftif", ProjectRecoveryTests.CreateProject(ct));
        string broken = files.Add("坏.ftif", [1, 2, 3]);
        string output = Path.Combine(files.Directory, "输出");
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, new Picker([good, broken]), ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            ComboBoxes(dialog)[1].SelectedIndex = (int)BatchOutputLocation.Flatten;
            var directory = DirectoryBox(dialog);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, "共 2 个文件：可转换 1 · 异常 1"), ct);

            Click(dialog, Strings.BatchConversion_Start);
            Assert.True(Text(dialog, Strings.BatchConversion_ChooseDirectory));
            Assert.True(directory.IsFocused);
            Assert.False(closed.IsCompleted);

            directory.Text = output;
            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, "成功 1 · 跳过 0 · 失败 1 · 未处理 0"), ct);
            Assert.True(FindButton(dialog, Strings.BatchConversion_OpenOutput).IsVisible);
            Assert.True(File.Exists(Path.Combine(output, "正常.tif")));
            var list = FileList(dialog);
            var only = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                box => Equals(box.Content, Strings.BatchConversion_OnlyUnsuccessful));
            Assert.Equal(Strings.BatchConversion_OnlyUnsuccessful, only.Content);

            only.IsChecked = true;
            Assert.Single(list.Items);
            await WaitForAsync(() => Text(dialog, Strings.BatchConversion_FailureHelp), ct);
            var row = Assert.IsType<ListBoxItem>(list.ContainerFromItem(list.Items[0]!));
            Assert.Contains(row.GetVisualDescendants().OfType<PathIcon>(), icon => icon.IsEffectivelyVisible && icon.Data is not null);
            Assert.Contains(row.GetVisualDescendants().OfType<Grid>(), grid =>
                AutomationProperties.GetName(grid)?.Contains(Strings.BatchConversion_FailureHelp, StringComparison.Ordinal) == true);
            var details = Assert.Single(dialog.GetVisualDescendants().OfType<Expander>(), expander => expander.IsEffectivelyVisible);
            details.IsExpanded = true;
            await WaitForAsync(() => Text(dialog, string.Format(CultureInfo.CurrentCulture, BatchConversionFailedTextFormat,
                Strings.Browser_ExportCompositeUnreadable.TrimEnd('。'))), ct);
            only.IsChecked = false;
            Assert.Equal(2, list.Items.Count);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task SetupActionsAreDisabledWhileAFilePickerIsOpen()
    {
        using var motion = new MotionOverride(true);
        var ct = TestContext.Current.CancellationToken;
        var pick = new TaskCompletionSource<IReadOnlyList<string?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, new Picker([], pick: () => pick.Task), ct);
        owner.Show();
        try
        {
            _ = dialog.ShowAsync(owner);
            ComboBoxes(dialog)[1].SelectedIndex = (int)BatchOutputLocation.Flatten;
            var add = FindButton(dialog, Strings.BatchConversion_AddFiles);
            var browse = FindButton(dialog, Strings.BatchConversion_Browse);
            Assert.True(add.IsEnabled);
            Assert.True(browse.IsEnabled);

            Click(dialog, Strings.BatchConversion_AddFiles);
            Dispatcher.UIThread.RunJobs();
            Assert.False(add.IsEnabled);
            Assert.False(browse.IsEnabled);
            Assert.False(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);

            pick.SetResult([]);
            await WaitForAsync(() => add.IsEnabled, ct);
            Assert.True(browse.IsEnabled);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task PickerFailuresShowAMessageAndRestoreTheSetupActions()
    {
        using var motion = new MotionOverride(true);
        var ct = TestContext.Current.CancellationToken;
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => null,
            new Picker([], pick: () => Task.FromException<IReadOnlyList<string?>>(new ExternalException("Shell 失败"))), ct);
        owner.Show();
        try
        {
            _ = dialog.ShowAsync(owner);
            var add = FindButton(dialog, Strings.BatchConversion_AddFiles);

            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, Strings.BatchConversion_PickFilesFailed), ct);

            Assert.True(dialog.IsVisible);
            Assert.True(add.IsEnabled);
        }
        finally { owner.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyInitialPathsLeaveTheListEmpty(bool useNull)
    {
        using var motion = new MotionOverride(true);
        var ct = TestContext.Current.CancellationToken;
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => null, new Picker([]), ct,
            useNull ? null : []);
        owner.Show();
        try
        {
            _ = dialog.ShowAsync(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.True(Text(dialog, Strings.BatchConversion_DropFiles));
            Assert.Empty(FileList(dialog).Items);
            Assert.False(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);
            Assert.True(FindButton(dialog, Strings.BatchConversion_AddFiles).IsEnabled);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task InitialPathsArePreflightedAndStillNeedAnExplicitStart()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string source = files.Add("测试.ftif", ProjectRecoveryTests.CreateProject(ct));
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => source, new Picker([]), ct,
            [source, source, files.Add("忽略.png")]);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            await WaitForAsync(() => Text(dialog, "共 1 个文件：可转换 1 · 异常 0"), ct);
            Assert.Single(FileList(dialog).Items);
            Assert.True(Text(dialog, "只支持 FTIF 文件，已忽略 1 个。"));
            await WaitForAsync(() => Text(dialog, "“测试.ftif”有未保存的修改，转换结果不含这些修改。"), ct);
            Assert.True(FindButton(dialog, Strings.BatchConversion_Start).IsEnabled);
            Assert.False(File.Exists(Path.ChangeExtension(source, ".tif")));

            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, "成功 1 · 跳过 0 · 失败 0 · 未处理 0"), ct);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 0)).IsEnabled);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 0)).IsEnabled);
            Click(dialog, Strings.BatchConversion_Done);
            var result = Assert.IsType<BatchConversionResult>(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(Path.ChangeExtension(source, ".tif"), Assert.Single(result.Files).Target);
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task RetryAndContinueKeepOrderResultsAndProtection()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string first = files.Add("甲.ftif", project);
        string broken = files.Add("乙.ftif", [1, 2, 3]);
        string third = files.Add("丙.ftif", project);
        string fourth = files.Add("丁.ftif", project);
        string fifth = files.Add("戊.ftif", project);
        string existing = files.Add("丁.tif", [1, 2, 3]);
        bool waitForStop = true;
        var picker = new Picker([first, broken, third, fourth, fifth], _ =>
            Task.FromResult(waitForStop ? BatchOverwriteChoice.Stop : BatchOverwriteChoice.Skip));
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => null, picker, ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, "共 5 个文件：可转换 4 · 异常 1"), ct);
            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, "成功 2 · 跳过 0 · 失败 1 · 未处理 2"), ct);
            Assert.True(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 1)).IsEnabled);
            Assert.True(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 2)).IsEnabled);
            var list = FileList(dialog);
            var only = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>(),
                box => Equals(box.Content, Strings.BatchConversion_OnlyUnsuccessful));
            only.IsChecked = true;
            Assert.Equal(3, list.Items.Count);

            // 修好乙后只重跑失败项：甲、丙的结果与输出文件保持原样，丁、戊仍是未处理。
            File.WriteAllBytes(broken, project);
            string converted = Path.ChangeExtension(first, ".tif");
            byte[] output = File.ReadAllBytes(converted);
            DateTime stamp = File.GetLastWriteTimeUtc(converted);
            Click(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 1));
            await WaitForAsync(() => Text(dialog, "成功 3 · 跳过 0 · 失败 0 · 未处理 2"), ct);
            Assert.True(Text(dialog, string.Format(CultureInfo.CurrentCulture, BatchConversionRoundTextFormat, 1, "成功 1 · 跳过 0 · 失败 0 · 未处理 0")));
            Assert.True(Text(dialog, string.Format(CultureInfo.CurrentCulture, BatchConversionCumulativeTextFormat, 5)));
            Assert.Equal(2, list.Items.Count);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 0)).IsEnabled);
            Assert.True(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 2)).IsEnabled);
            Assert.Equal(output, File.ReadAllBytes(converted));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(converted));

            // 继续未处理项沿用原清单：丁的目标已存在，重新询问后跳过；戊按原顺序转换。
            waitForStop = false;
            Click(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 2));
            await WaitForAsync(() => Text(dialog, "成功 4 · 跳过 1 · 失败 0 · 未处理 0"), ct);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(existing));
            Assert.True(File.Exists(Path.ChangeExtension(fifth, ".tif")));
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 0)).IsEnabled);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 0)).IsEnabled);
            only.IsChecked = false;
            Assert.Equal(5, list.Items.Count);

            Click(dialog, Strings.BatchConversion_Done);
            var result = Assert.IsType<BatchConversionResult>(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal([first, broken, third, fourth, fifth], result.Files.Select(file => file.Source));
            Assert.Equal([BatchFileStatus.Converted, BatchFileStatus.Converted, BatchFileStatus.Converted, BatchFileStatus.Skipped,
                BatchFileStatus.Converted], result.Files.Select(file => file.Status));
            Assert.Contains(Path.ChangeExtension(fifth, ".tif"), result.Report);
        }
        finally { owner.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopOrCloseDuringAResumeRoundKeepsEarlierResults(bool escape)
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        string first = files.Add("甲.ftif", project);
        string second = files.Add("乙.ftif", project);
        string target = files.Add("乙.tif", [1, 2, 3]);
        bool waiting = false;
        var picker = new Picker([first, second], async token =>
        {
            if (!waiting)
                return BatchOverwriteChoice.Stop;
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return BatchOverwriteChoice.Stop;
        });
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => null, picker, ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => FindButton(dialog, Strings.BatchConversion_Start).IsEnabled, ct);
            Click(dialog, Strings.BatchConversion_Start);
            await WaitForAsync(() => Text(dialog, "成功 1 · 跳过 0 · 失败 0 · 未处理 1"), ct);

            // 继续未处理项时等待覆盖询问，再停止或关闭：甲的结果不受影响，乙仍是未处理。
            waiting = true;
            Click(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 1));
            await WaitForAsync(() => Text(dialog, string.Format(CultureInfo.CurrentCulture, BatchConversionWaitingFormat, target)), ct);
            if (escape)
                dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            else
                dialog.Close();
            await WaitForAsync(() => FindButton(dialog, Strings.BatchConversion_Done).IsEffectivelyVisible, ct);
            Assert.False(closed.IsCompleted);
            Assert.True(dialog.IsVisible);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
            Assert.True(File.Exists(Path.ChangeExtension(first, ".tif")));
            Assert.True(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 1)).IsEnabled);
            Click(dialog, Strings.BatchConversion_Done);
            var result = Assert.IsType<BatchConversionResult>(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal([BatchFileStatus.Converted, BatchFileStatus.Stopped], result.Files.Select(file => file.Status));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task VerifyOnlyRetriesFailuresWithoutWritingAnything()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        string good = files.Add("正常.ftif", ProjectRecoveryTests.CreateProject(ct));
        string broken = files.Add("坏.ftif", [1, 2, 3]);
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90, () => null,
            new Picker([good, broken]), ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            await WaitForAsync(() => Text(dialog, "共 2 个文件：可转换 1 · 异常 1"), ct);
            Click(dialog, Strings.BatchConversion_VerifyOnly);
            await WaitForAsync(() => Text(dialog, "通过 1 · 失败 1 · 未处理 0"), ct);
            Assert.True(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 1)).IsEnabled);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, 0)).IsEnabled);
            Assert.False(FindButton(dialog, Strings.BatchConversion_OpenOutput).IsVisible);

            // 修好后仅重跑失败项，仍沿用仅检查模式：不产生任何输出文件。
            File.WriteAllBytes(broken, ProjectRecoveryTests.CreateProject(ct));
            Click(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 1));
            await WaitForAsync(() => Text(dialog, "通过 2 · 失败 0 · 未处理 0"), ct);
            Assert.Equal(2, Directory.GetFileSystemEntries(files.Directory).Length);
            Assert.False(FindButton(dialog, string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, 0)).IsEnabled);
            Click(dialog, Strings.BatchConversion_Done);
            var result = Assert.IsType<BatchConversionResult>(await closed.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(result.VerifyOnly);
            Assert.Equal([BatchFileStatus.Verified, BatchFileStatus.Verified], result.Files.Select(file => file.Status));
        }
        finally { owner.Close(); }
    }

    [AvaloniaFact]
    public async Task PreflightRefreshesStatusOnRealizedRowsAndOnRowsOutsideTheViewport()
    {
        using var motion = new MotionOverride(true);
        using var files = new BrowserTestFiles();
        var ct = TestContext.Current.CancellationToken;
        byte[] project = ProjectRecoveryTests.CreateProject(ct);
        // 首行在列表可视区内（ListBoxItem 的绑定已订阅 Status 通知），
        // 尾行在虚拟化区外（没有任何订阅者）。
        const int count = 60;
        string brokenFirst = files.Add("00-坏.ftif", [1, 2, 3]);
        var paths = new List<string> { brokenFirst };
        for (int i = 1; i < count - 1; i++)
            paths.Add(files.Add($"{i:D2}-好.ftif", project));
        string brokenLast = files.Add($"{count - 1:D2}-坏.ftif", [1, 2, 3]);
        paths.Add(brokenLast);
        string added = files.Add("99-新增.ftif", project);
        IReadOnlyList<string?> picks = paths;
        var owner = new Window();
        var limits = new FtifLimits();
        var dialog = new BatchConversionDialog(new(limits, new FtifCodec(limits)), new(), 90,
            () => null, new Picker(paths, pick: () => Task.FromResult(picks)), ct);
        owner.Show();
        try
        {
            var closed = dialog.ShowAsync(owner);
            Click(dialog, Strings.BatchConversion_AddFiles);
            string summary = string.Format(CultureInfo.CurrentCulture, PreflightSummaryFormat, count, count - 2, 2);
            await WaitForAsync(() => Text(dialog, summary), ct);
            var list = FileList(dialog);
            Dispatcher.UIThread.RunJobs();
            object first = list.Items[0]!;
            object last = list.Items[count - 1]!;
            var firstContainer = Assert.IsType<ListBoxItem>(list.ContainerFromItem(first));
            Assert.True(list.ContainerFromItem(last) is null, "尾行应位于列表可视区之外（虚拟化）。");
            Assert.StartsWith("异常（", StatusText(firstContainer, brokenFirst));

            // 修好两份坏文件并新增一个文件，触发对全部行的再次预检：
            // 此时可视区内的行已有容器，尾行仍没有。
            File.WriteAllBytes(brokenFirst, project);
            File.WriteAllBytes(brokenLast, project);
            picks = [.. paths, added];
            Click(dialog, Strings.BatchConversion_AddFiles);
            summary = string.Format(CultureInfo.CurrentCulture, PreflightSummaryFormat, count + 1, count + 1, 0);
            await WaitForAsync(() => Text(dialog, summary), ct);

            // 可视区内的行在原容器上刷新为"可转换"。
            Assert.Same(firstContainer, list.ContainerFromItem(first));
            Assert.Equal(Strings.BatchConversion_Ready, StatusText(firstContainer, brokenFirst));
            // 虚拟化区外的行收不到通知，但滚入可视区时模板读取的是当前状态。
            Assert.True(list.ContainerFromItem(last) is null, "新增一行后尾行仍应位于可视区之外。");
            list.ScrollIntoView(last);
            await WaitForAsync(() => list.ContainerFromItem(last) is not null, ct);
            var lastContainer = Assert.IsType<ListBoxItem>(list.ContainerFromItem(last));
            Assert.Equal(Strings.BatchConversion_Ready, StatusText(lastContainer, brokenLast));

            Click(dialog, Strings.BatchConversion_Cancel);
            await closed.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(dialog.IsVisible);
        }
        finally { owner.Close(); }
    }

    private static ListBox FileList(Window window) =>
        Assert.Single(window.GetVisualDescendants().OfType<ListBox>());

    private static ComboBox[] ComboBoxes(Window window)
    {
        var boxes = window.GetVisualDescendants().OfType<ComboBox>().ToArray();
        Assert.Equal(3, boxes.Length);
        return boxes;
    }

    private static TextBox DirectoryBox(Window window) => Assert.Single(
        window.GetVisualDescendants().OfType<TextBox>(), box => box.FindAncestorOfType<ComboBox>() is null);

    private static Button FindButton(Window window, string label) =>
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, label));

    private static void Click(Window window, string label) =>
        FindButton(window, label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static bool Text(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().Any(block => block.IsEffectivelyVisible && block.Text == text);

    /// <summary>读取状态列，不包含可展开的错误详情。</summary>
    private static string StatusText(Control container, string path) =>
        Assert.Single(container.GetVisualDescendants().OfType<TextBlock>(),
            block => block.Name == "BatchRowStatus").Text!;

    private static async Task WaitForAsync(Func<bool> check, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!check())
            await Task.Delay(10, timeout.Token);
    }

    private static async Task WaitForAsync(Func<Task<bool>> check, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!await check())
            await Task.Delay(10, timeout.Token);
    }

    private sealed class Picker(IReadOnlyList<string?> paths, Func<CancellationToken, Task<BatchOverwriteChoice>>? confirm = null,
        Func<Task<IReadOnlyList<string?>>>? pick = null) : IBatchConversionDialogs
    {
        public Task<IReadOnlyList<string?>> PickFilesAsync(Window owner) => pick?.Invoke() ?? Task.FromResult(paths);
        public Task<string?> PickDirectoryAsync(Window owner, string? directory) => Task.FromResult(directory);
        public Task<BatchOverwriteChoice> ConfirmOverwriteAsync(Window owner, string path, CancellationToken ct) =>
            confirm?.Invoke(ct) ?? throw new Xunit.Sdk.XunitException("不应弹出覆盖询问。");
    }
}
