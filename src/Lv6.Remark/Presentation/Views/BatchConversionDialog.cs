using System.Globalization;
using System.Text;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

internal sealed class BatchConversionDialog : DialogWindow
{
    private static readonly CompositeFormat DirtyLabelFormat = CompositeFormat.Parse(Strings.BatchConversion_Dirty);
    private static readonly System.Text.CompositeFormat BatchConversionCumulativeTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_Cumulative);
    private static readonly System.Text.CompositeFormat BatchConversionRoundTextFormat = System.Text.CompositeFormat.Parse(Strings.BatchConversion_Round);
    private static readonly CompositeFormat BatchConversionJpegQualityFormat = CompositeFormat.Parse(Strings.BatchConversion_JpegQuality);
    private static readonly CompositeFormat BatchConversionWaitingFormat = CompositeFormat.Parse(Strings.BatchConversion_Waiting);
    private static readonly CompositeFormat ResumeRetryFailedFormat = CompositeFormat.Parse(Strings.Resume_RetryFailed);
    private static readonly CompositeFormat ResumeContinueUnprocessedFormat = CompositeFormat.Parse(Strings.Resume_ContinueUnprocessed);

    private enum Phase { Setup, Running, Result }

    private static readonly string[] Formats =
        [Strings.BatchConversion_Tiff, Strings.BatchConversion_Png, Strings.BatchConversion_Jpeg];
    private static readonly string[] Locations =
        [Strings.BatchConversion_InPlace, Strings.BatchConversion_Flatten, Strings.BatchConversion_PreserveStructure];
    private static readonly string[] ExistingTargets =
        [Strings.BatchConversion_Ask, Strings.BatchConversion_ForceOverwrite, Strings.BatchConversion_AddSuffix];

    private readonly BatchConversionService _service;
    private readonly IBatchConversionDialogs _dialogs;
    private readonly Func<string?> _dirtySource;
    private readonly int _jpegQuality;
    private readonly string? _previousDirectory;
    private readonly CancellationToken _lifetime;
    private readonly ObservableCollection<FileRow> _rows = [];
    private readonly Dictionary<string, FileRow> _rowByPath = new(ImageSessionService.PathComparer);
    private readonly ListBox _files;
    private readonly ComboBox _format;
    private readonly ComboBox _location;
    private readonly ComboBox _existing;
    private readonly TextBox _directory;
    private readonly TextBlock _status = Text("", "BatchStatus");
    private readonly TextBlock _notice = Text("");
    private readonly TextBlock _roundStatus = Text("");
    private readonly TextBlock _cumulativeLabel = Text("");
    private readonly TextBlock _overwriteRisk = Text(Strings.BatchConversion_OverwriteRisk);
    private readonly CheckBox _includePaths = new() { Content = Strings.BatchConversion_IncludePaths, IsVisible = false };
    private readonly TextBlock _empty = Text(Strings.BatchConversion_DropFiles);
    private readonly TextBlock _configurationSummary = Text("");
    private readonly ProgressBar _progress = new() { IsVisible = false };
    private readonly StackPanel _settings;
    private readonly WrapPanel _fileActions;
    private readonly WrapPanel _resumeActions;
    private readonly CheckBox _onlyUnsuccessful = new() { Content = Strings.BatchConversion_OnlyUnsuccessful, IsVisible = false };
    private readonly Button _add;
    private readonly Button _browse;
    private readonly Button _remove;
    private readonly Button _clear;
    private readonly Button _verify;
    private readonly Button _start;
    private readonly Button _cancel;
    private readonly Button _stop;
    private readonly Button _retryFailed;
    private readonly Button _continueUnprocessed;
    private readonly Button _openOutput;
    private readonly Button _copyReport;
    private readonly Button _done;
    private CancellationTokenSource? _preflight;
    private CancellationTokenSource? _stopRequest;
    private BatchConversionResult? _result;
    private Phase _phase;
    private bool _ready;
    private bool _pickerOpen;

    /// <param name="initialPaths">打开时即加入清单并预检的文件；仍须明确点击开始才会执行。</param>
    internal BatchConversionDialog(BatchConversionService service, BatchConversionSettings settings, int jpegQuality,
        Func<string?> dirtySource, IBatchConversionDialogs dialogs, CancellationToken lifetime,
        IReadOnlyList<string>? initialPaths = null)
    {
        _service = service;
        _dialogs = dialogs;
        _dirtySource = dirtySource;
        _jpegQuality = jpegQuality;
        _previousDirectory = settings.Directory;
        _lifetime = lifetime;
        this[!WidthProperty] = new DynamicResourceExtension("SettingsWindowWidth");
        this[!MaxWidthProperty] = new DynamicResourceExtension("SettingsWindowWidth");

        _files = new ListBox
        {
            Name = "BatchFiles",
            SelectionMode = SelectionMode.Multiple,
            ItemsSource = _rows,
            [!MinHeightProperty] = new DynamicResourceExtension("ThumbSizeM"),
            MaxHeight = 360,
            ItemTemplate = new FuncDataTemplate<FileRow>((row, _) => row is null ? null : BuildRow(row))
        };
        _files.Styles.Add(new Style(selector => selector.OfType<ListBoxItem>())
        {
            Setters = { new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
        });
        _files.SelectionChanged += (_, _) => UpdateSetupActions();
        ScrollViewer.SetHorizontalScrollBarVisibility(_files, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(_files, Strings.BatchConversion_InputFiles);

        _add = new Button { Content = Strings.BatchConversion_AddFiles, Name = "BatchAddFiles" };
        _add.Click += async (_, _) => await GuardAsync(PickFilesAsync);
        _remove = new Button { Content = Strings.BatchConversion_Remove };
        _remove.Click += async (_, _) => await GuardAsync(
            () => RemoveFilesAsync(_files.SelectedItems!.OfType<FileRow>().ToArray()));
        _clear = new Button { Content = Strings.BatchConversion_Clear };
        _clear.Click += async (_, _) => await GuardAsync(() => RemoveFilesAsync(_rows.ToArray()));
        _fileActions = new WrapPanel
        {
            [!WrapPanel.ItemSpacingProperty] = new DynamicResourceExtension("SpacingS"),
            [!WrapPanel.LineSpacingProperty] = new DynamicResourceExtension("SpacingXS"),
            Children = { _add, _remove, _clear }
        };
        _onlyUnsuccessful.IsCheckedChanged += (_, _) => ApplyUnsuccessfulFilter();

        _retryFailed = new Button { Name = "BatchRetryFailed" };
        _retryFailed.Click += async (_, _) => await GuardAsync(() => ResumeAsync(failed: true));
        _continueUnprocessed = new Button { Name = "BatchContinueUnprocessed" };
        _continueUnprocessed.Click += async (_, _) => await GuardAsync(() => ResumeAsync(failed: false));
        _resumeActions = new WrapPanel
        {
            [!WrapPanel.ItemSpacingProperty] = new DynamicResourceExtension("SpacingS"),
            [!WrapPanel.LineSpacingProperty] = new DynamicResourceExtension("SpacingXS"),
            Children = { _retryFailed, _continueUnprocessed }
        };

        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        _empty.IsHitTestVisible = false;
        var list = new StackPanel
        {
            [!StackPanel.SpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children = { Columns(Text(Strings.BatchConversion_FileName), Text(Strings.BatchConversion_Folder),
                Text(Strings.BatchConversion_Status)), new Panel { Children = { _files, _empty } }, _fileActions, _onlyUnsuccessful }
        };
        DragDrop.SetAllowDrop(list, true);
        list.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = _phase == Phase.Setup && !_pickerOpen && e.DataTransfer.Formats.Contains(DataFormat.File)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        list.AddHandler(DragDrop.DropEvent, async (_, e) => await GuardAsync(() => DropAsync(e)));

        _format = Combo(Formats, (int)settings.Format, "BatchFormat");
        _location = Combo(Locations, (int)settings.Location, "BatchLocation");
        _existing = Combo(ExistingTargets, (int)settings.ExistingTarget, "BatchExistingTarget");
        _overwriteRisk.IsVisible = settings.ExistingTarget == BatchExistingTarget.Overwrite;
        _overwriteRisk[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("WarningTextBrush");
        _existing.SelectionChanged += (_, _) => _overwriteRisk.IsVisible =
            _existing.SelectedIndex == (int)BatchExistingTarget.Overwrite;
        var quality = Text(string.Format(CultureInfo.CurrentCulture, BatchConversionJpegQualityFormat, jpegQuality));
        quality.IsVisible = settings.Format == ExportFormat.Jpeg;
        _format.SelectionChanged += (_, _) => quality.IsVisible = Format == ExportFormat.Jpeg;

        _directory = new TextBox { Name = "BatchOutputDirectory", Text = settings.Directory };
        AutomationProperties.SetName(_directory, Strings.BatchConversion_OutputDirectory);
        _browse = new Button { Content = Strings.BatchConversion_Browse };
        _browse.Click += async (_, _) => await GuardAsync(PickDirectoryAsync);
        Grid.SetColumn(_browse, 1);
        var directoryRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            [!Grid.ColumnSpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children = { _directory, _browse },
            IsVisible = settings.Location != BatchOutputLocation.InPlace
        };
        _location.SelectionChanged += (_, _) => directoryRow.IsVisible = Location != BatchOutputLocation.InPlace;
        _directory.TextChanged += (_, _) =>
        {
            if (_notice.Text == Strings.BatchConversion_ChooseDirectory)
                _notice.Text = "";
        };
        _settings = new StackPanel
        {
            [!StackPanel.SpacingProperty] = new DynamicResourceExtension("SpacingXS"),
            Children =
            {
                new Label { Content = Strings.BatchConversion_Format, Target = _format }, _format, quality,
                new Label { Content = Strings.BatchConversion_Location, Target = _location }, _location, directoryRow,
                new Label { Content = Strings.BatchConversion_ExistingTarget, Target = _existing }, _existing, _overwriteRisk
            }
        };
        var options = new Panel { Children = { _settings, _configurationSummary } };
        Grid.SetColumn(options, 1);
        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,*"),
            [!Grid.ColumnSpacingProperty] = new DynamicResourceExtension("SpacingM"),
            Children = { list, options }
        };
        var body = new StackPanel
        {
            [!StackPanel.SpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children = { columns, _progress, _roundStatus, _cumulativeLabel, _status, _resumeActions, _includePaths, _notice }
        };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        _configurationSummary.IsVisible = false;
        _notice.Classes.Add("secondary");

        _verify = ActionButton(Strings.BatchConversion_VerifyOnly, () => _ = RunAsync(verifyOnly: true));
        _cancel = ActionButton(Strings.BatchConversion_Cancel, () => CloseModal(null));
        _start = ActionButton(Strings.BatchConversion_Start, () => _ = RunAsync(verifyOnly: false), isDefault: true);
        _start.Classes.Add("primary");
        _stop = ActionButton(Strings.BatchConversion_Stop, RequestStop);
        _openOutput = ActionButton(Strings.BatchConversion_OpenOutput, () => _ = OpenOutputAsync());
        _copyReport = ActionButton(Strings.BatchConversion_CopyReport, () => _ = CopyReportAsync());
        _done = ActionButton(Strings.BatchConversion_Done, () => CloseModal(null));
        _done.Classes.Add("primary");
        SetDialogContent(Strings.BatchConversion_Title, DialogTone.Question, body, _add,
            _verify, _cancel, _start, _stop, _openOutput, _copyReport, _done);
        SetPhase(Phase.Setup);

        Closing += (_, e) =>
        {
            if (_phase == Phase.Running && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                RequestStop();
            }
        };
        // 气泡阶段处理：展开的下拉框等焦点控件先处理 Esc；设置态下 Esc 只收起下拉框，不关闭对话框。
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled)
                return;

            e.Handled = true;
            if (_phase == Phase.Running)
                RequestStop();
            else if (!_pickerOpen && !CloseDropDowns())
                CloseModal(null);
        });
        Closed += (_, _) =>
        {
            _preflight?.Cancel();
            RequestStop();
        };
        if (initialPaths is { Count: > 0 })
            _ = GuardAsync(() => AddFilesAsync(initialPaths));
    }

    private void ApplyUnsuccessfulFilter() =>
        _files.ItemsSource = _onlyUnsuccessful.IsChecked == true
            ? _rows.Where(row => row.Result?.IsSuccess != true).ToArray()
            : _rows;

    internal BatchConversionSettings Settings => new()
    {
        Format = Format,
        Location = Location,
        Directory = OutputDirectory ?? _previousDirectory,
        ExistingTarget = (BatchExistingTarget)_existing.SelectedIndex
    };

    private ExportFormat Format => (ExportFormat)_format.SelectedIndex;
    private BatchOutputLocation Location => (BatchOutputLocation)_location.SelectedIndex;

    private string? OutputDirectory
    {
        get
        {
            string path = _directory.Text?.Trim() ?? "";
            try { return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null; }
            catch (Exception ex) when (CompositeExporter.IsFileError(ex)) { return null; }
        }
    }

    internal async Task<BatchConversionResult?> ShowAsync(Window owner)
    {
        _lifetime.ThrowIfCancellationRequested();
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            MaxWidth = Math.Min(MaxWidth, Math.Max(MinWidth, screen.WorkingArea.Width / screen.Scaling - 48));
            _files.MaxHeight = Math.Clamp(screen.WorkingArea.Height / screen.Scaling * 0.36, 120, 360);
        }
        using var registration = _lifetime.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
            {
                if (_phase == Phase.Running)
                    RequestStop();
                else
                    CloseModal(null);
            }
        }));
        await ShowModalAsync<object?>(owner, null, CancellationToken.None);
        return _result;
    }

    private async Task PickFilesAsync()
    {
        if (_phase != Phase.Setup || _pickerOpen)
            return;

        _pickerOpen = true;
        UpdateSetupActions();
        IReadOnlyList<string?> paths;
        try { paths = await _dialogs.PickFilesAsync(this); }
        catch (Exception ex)
        {
            ShowError(Strings.BatchConversion_PickFilesFailed, ex);
            return;
        }
        finally
        {
            _pickerOpen = false;
            UpdateSetupActions();
        }

        if (IsVisible && _phase == Phase.Setup && paths.Count > 0)
            await AddFilesAsync(paths);
    }

    private async Task PickDirectoryAsync()
    {
        if (_phase != Phase.Setup || _pickerOpen)
            return;

        _pickerOpen = true;
        UpdateSetupActions();
        try
        {
            if (await _dialogs.PickDirectoryAsync(this, OutputDirectory) is { } directory && IsVisible)
                _directory.Text = directory;
        }
        catch (Exception ex)
        {
            ShowError(Strings.BatchConversion_ChooseDirectory, ex);
        }
        finally
        {
            _pickerOpen = false;
            UpdateSetupActions();
        }
    }

    private Task DropAsync(DragEventArgs e)
    {
        if (_phase != Phase.Setup || _pickerOpen || e.DataTransfer.TryGetFiles() is not { } items)
            return Task.CompletedTask;

        e.Handled = true;
        return AddFilesAsync(items.Select(item => item is IStorageFile file ? file.TryGetLocalPath() : null));
    }

    private async Task AddFilesAsync(IEnumerable<string?> paths)
    {
        var (normalized, ignored) = BatchConversionService.NormalizeInputs(paths);
        _notice.Text = ignored == 0 ? "" : string.Format(Strings.BatchConversion_Ignored, ignored);
        string? dirty = _dirtySource();
        bool changed = false;
        foreach (string path in normalized)
        {
            if (_rowByPath.ContainsKey(path))
                continue;

            var row = new FileRow(path, ImageSessionService.PathComparer.Equals(dirty, path));
            _rowByPath.Add(path, row);
            _rows.Add(row);
            changed = true;
        }
        if (changed)
            await PreflightAsync();
    }

    private async Task RemoveFilesAsync(IReadOnlyList<FileRow> files)
    {
        foreach (var row in files)
        {
            _rows.Remove(row);
            _rowByPath.Remove(row.Path);
        }
        _notice.Text = "";
        await PreflightAsync();
    }

    private async Task PreflightAsync()
    {
        _preflight?.Cancel();
        _ready = false;
        _empty.IsVisible = _rows.Count == 0;
        _status.Text = _empty.IsVisible ? "" : Strings.BatchConversion_Prechecking;
        UpdateSetupActions();
        if (_rows.Count == 0)
            return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _preflight = request;
        try
        {
            var result = await _service.PreflightAsync(_rows.Select(row => row.Path).ToArray(), request.Token);
            if (!request.IsCancellationRequested)
            {
                foreach (var file in result.Files)
                    _rowByPath[file.Path].Status = file.Error is null ? Strings.BatchConversion_Ready :
                        string.Format(Strings.BatchConversion_Abnormal, file.Error.TrimEnd('。'));
                _status.Text = result.Summary;
                _ready = true;
                UpdateSetupActions();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_preflight, request))
                _preflight = null;
        }
    }

    private async Task RunAsync(bool verifyOnly)
    {
        if (_phase != Phase.Setup || !_ready || _pickerOpen)
            return;

        if (!verifyOnly && Location != BatchOutputLocation.InPlace && OutputDirectory is null)
        {
            _notice.Text = Strings.BatchConversion_ChooseDirectory;
            _directory.Focus();
            return;
        }

        var paths = _rows.Select(row => row.Path).ToArray();
        await RunRoundAsync(paths, verifyOnly, null);
    }

    private async Task ResumeAsync(bool failed)
    {
        if (_phase != Phase.Result || _result is not { } previous)
            return;

        IReadOnlyList<string> paths = failed ? previous.FailedSources : previous.UnprocessedSources;
        if (paths.Count == 0)
            return;

        await RunRoundAsync(paths, previous.VerifyOnly, _rows.Select(row => row.Path).ToArray());
    }

    private async Task RunRoundAsync(IReadOnlyList<string> paths, bool verifyOnly, IReadOnlyList<string>? sources)
    {
        var settings = Settings;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _stopRequest = stop;
        string?[] summary = [Formats[(int)settings.Format], Locations[(int)settings.Location],
            settings.Location == BatchOutputLocation.InPlace ? null : settings.Directory,
            ExistingTargets[(int)settings.ExistingTarget],
            settings.Format == ExportFormat.Jpeg ? string.Format(CultureInfo.CurrentCulture, BatchConversionJpegQualityFormat, _jpegQuality) : null];
        _configurationSummary.Text = verifyOnly ? Strings.BatchConversion_VerifyOnly :
            string.Join(Environment.NewLine, summary.Where(line => line is not null));
        _progress.Maximum = paths.Count;
        _progress.Value = 0;
        _roundStatus.Text = "";
        _cumulativeLabel.Text = "";
        _notice.Text = "";
        SetPhase(Phase.Running);
        _stop.Focus();
        var progress = new Progress<BatchProgress>(item =>
        {
            if (_phase != Phase.Running)
                return;

            _progress.Value = item.Completed;
            if (item.Result is { } file)
                _rowByPath[file.Source].Apply(file);
            else
                _status.Text = string.Format(CultureInfo.CurrentCulture, verifyOnly ? Strings.BatchConversion_VerifyProgress : Strings.BatchConversion_Progress,
                    item.Completed, item.Total, Path.GetFileName(item.Source));
        });

        try
        {
            // 续跑只传子集，但保护清单仍是完整清单；目标冲突与「全部覆盖」按本轮重新判断。
            var round = await _service.RunAsync(paths, settings, _jpegQuality, verifyOnly, AskAsync, progress, stop.Token, sources);
            foreach (var file in round.Files)
                _rowByPath[file.Source].Apply(file);
            ShowResults(verifyOnly, round);
        }
        catch (Exception ex)
        {
            // 首轮失败回到设置态；续跑失败留在结果态，保留已有结果并允许再次重试或完成。
            if (_result is null)
                SetPhase(Phase.Setup);
            else
                ShowResults(verifyOnly);
            ShowError(Strings.BatchConversion_ActionFailed, ex);
        }
        finally
        {
            _stopRequest = null;
        }

        if (_lifetime.IsCancellationRequested && IsVisible)
            CloseModal(null);

        Task<BatchOverwriteChoice> AskAsync(string target) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (stop.IsCancellationRequested || !IsVisible)
                return BatchOverwriteChoice.Stop;

            string? progressText = _status.Text;
            _status.Text = string.Format(CultureInfo.CurrentCulture, BatchConversionWaitingFormat, target);
            try { return await _dialogs.ConfirmOverwriteAsync(this, target, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return BatchOverwriteChoice.Stop; }
            finally { _status.Text = progressText; }
        });
    }

    private void ShowResults(bool verifyOnly, BatchConversionResult? round = null)
    {
        // 按源路径合并最新结果：未参与本轮的行保留上轮状态，顺序沿用清单。
        _result = new BatchConversionResult(verifyOnly,
            _rows.Select(row => row.Result).OfType<BatchFileResult>().ToArray());
        _status.Text = _result.Summary;
        if (round is not null)
            _roundStatus.Text = string.Format(CultureInfo.CurrentCulture, BatchConversionRoundTextFormat, round.Files.Count, round.Summary);
        _cumulativeLabel.Text = string.Format(CultureInfo.CurrentCulture, BatchConversionCumulativeTextFormat, _result.Files.Count);
        SetPhase(Phase.Result);
        ApplyUnsuccessfulFilter();
        _done.Focus();
    }

    private void RequestStop()
    {
        _stopRequest?.Cancel();
        _stop.IsEnabled = false;
    }

    private void SetPhase(Phase phase)
    {
        _phase = phase;
        bool setup = phase == Phase.Setup;
        bool running = phase == Phase.Running;
        bool result = phase == Phase.Result;
        _settings.IsVisible = _fileActions.IsVisible = _verify.IsVisible = _cancel.IsVisible = _start.IsVisible = setup;
        _configurationSummary.IsVisible = !setup;
        _progress.IsVisible = _stop.IsVisible = running;
        _stop.IsEnabled = running;
        _onlyUnsuccessful.IsVisible = _copyReport.IsVisible = _done.IsVisible = _resumeActions.IsVisible = result;
        _includePaths.IsVisible = _roundStatus.IsVisible = _cumulativeLabel.IsVisible = result;
        _openOutput.IsVisible = result && _result is { VerifyOnly: false } && Location != BatchOutputLocation.InPlace;
        _start.IsDefault = setup;
        _done.IsDefault = result;
        UpdateSetupActions();
        if (result)
            UpdateResumeActions();
    }

    private void UpdateResumeActions()
    {
        int failed = _result?.FailedSources.Count ?? 0;
        int unprocessed = _result?.UnprocessedSources.Count ?? 0;
        _retryFailed.Content = string.Format(CultureInfo.CurrentCulture, ResumeRetryFailedFormat, failed);
        _retryFailed.IsEnabled = failed > 0;
        _continueUnprocessed.Content = string.Format(CultureInfo.CurrentCulture, ResumeContinueUnprocessedFormat, unprocessed);
        _continueUnprocessed.IsEnabled = unprocessed > 0;
    }

    private void UpdateSetupActions()
    {
        bool setup = _phase == Phase.Setup && !_pickerOpen;
        _verify.IsEnabled = _start.IsEnabled = setup && _ready;
        _add.IsEnabled = _browse.IsEnabled = setup;
        _remove.IsEnabled = _clear.IsEnabled = false;
        if (setup)
        {
            _remove.IsEnabled = _files.SelectedItems?.Count > 0;
            _clear.IsEnabled = _rows.Count > 0;
        }
    }

    private async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { ShowError(Strings.BatchConversion_ActionFailed, ex); }
    }

    private bool CloseDropDowns()
    {
        bool open = _format.IsDropDownOpen | _location.IsDropDownOpen | _existing.IsDropDownOpen;
        _format.IsDropDownOpen = _location.IsDropDownOpen = _existing.IsDropDownOpen = false;
        return open;
    }

    private async Task OpenOutputAsync()
    {
        try
        {
            if (Settings.Directory is not { } directory ||
                !await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory)))
                _notice.Text = Strings.BatchConversion_OpenOutputFailed;
        }
        catch (Exception ex)
        {
            ShowError(Strings.BatchConversion_OpenOutputFailed, ex);
        }
    }

    private async Task CopyReportAsync()
    {
        if (_result is null)
            return;
        try
        {
            if (Clipboard is not { } clipboard)
            {
                _notice.Text = Strings.BatchConversion_CopyReportFailed;
                return;
            }
            await clipboard.SetTextAsync(_includePaths.IsChecked == true ? _result.Report : _result.SafeReport);
            _notice.Text = Strings.BatchConversion_ReportCopied;
        }
        catch (Exception ex)
        {
            ShowError(Strings.BatchConversion_CopyReportFailed, ex);
        }
    }

    private void ShowError(string message, Exception error)
    {
        _notice.Text = message;
        EditorServices.ReportError(nameof(BatchConversionDialog), message, error);
    }

    private static ComboBox Combo(string[] items, int selection, string name) =>
        new() { Name = name, ItemsSource = items, SelectedIndex = selection, HorizontalAlignment = HorizontalAlignment.Stretch };

    private static TextBlock Text(string text, string? name = null) =>
        new() { Name = name, Text = text, TextWrapping = TextWrapping.Wrap };

    private static Grid Columns(Control name, Control folder, Control status)
    {
        Grid.SetColumn(folder, 1);
        Grid.SetColumn(status, 2);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,2*"),
            [!Grid.ColumnSpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children = { name, folder, status }
        };
    }

    private static StackPanel BuildRow(FileRow row)
    {
        var name = new TextBlock { Text = Path.GetFileName(row.Path), TextTrimming = TextTrimming.CharacterEllipsis };
        var folder = new TextBlock { Text = Path.GetDirectoryName(row.Path), TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, name.Text);
        ToolTip.SetTip(folder, folder.Text);
        var status = Text(row.Status);
        status.Name = "BatchRowStatus";
        status.Bind(TextBlock.TextProperty, new Binding(nameof(FileRow.Status)) { Source = row });
        var icon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(status, 1);
        var statusCell = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 5,
            Children = { icon, status }
        };
        var columns = Columns(name, folder, statusCell);
        var details = new Expander
        {
            Header = Strings.BatchConversion_Details,
            IsVisible = false,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap }
        };
        void Refresh()
        {
            var result = row.Result;
            bool failed = result?.Status is BatchFileStatus.Failed or BatchFileStatus.VerificationFailed;
            details.IsVisible = failed;
            ((TextBlock)details.Content!).Text = failed ? result!.Description : "";
            icon.IsVisible = result is not null;
            string iconKey = failed ? EditorIcons.Error : result?.IsSuccess == true ? EditorIcons.Success : EditorIcons.Warning;
            icon.Data = EditorIcons.GetGeometry(iconKey);
            icon[!PathIcon.ForegroundProperty] = new DynamicResourceExtension(failed ? "DangerTextBrush" :
                result?.IsSuccess == true ? "SuccessTextBrush" : "WarningTextBrush");
            AutomationProperties.SetName(columns, $"{name.Text}，{row.Status}");
        }
        PropertyChangedEventHandler changed = (_, _) => Refresh();
        columns.AttachedToVisualTree += (_, _) => { row.PropertyChanged += changed; Refresh(); };
        columns.DetachedFromVisualTree += (_, _) => row.PropertyChanged -= changed;
        Refresh();

        var warning = Text(string.Format(CultureInfo.CurrentCulture, DirtyLabelFormat, name.Text));
        warning.IsVisible = row.Dirty;
        warning[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("WarningTextBrush");
        return new StackPanel { Children = { columns, details, warning } };
    }

    private sealed class FileRow(string path, bool dirty) : INotifyPropertyChanged
    {
        private string _status = Strings.BatchConversion_Prechecking;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Path { get; } = path;
        public bool Dirty { get; } = dirty;
        public BatchFileResult? Result { get; private set; }
        public string Status
        {
            get => _status;
            set
            {
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }

        public void Apply(BatchFileResult result)
        {
            Result = result;
            Status = result.Status switch
            {
                BatchFileStatus.Failed => Strings.BatchConversion_FailureHelp,
                BatchFileStatus.VerificationFailed => Strings.BatchConversion_VerifyFailureHelp,
                _ => result.Description
            };
        }
    }
}
