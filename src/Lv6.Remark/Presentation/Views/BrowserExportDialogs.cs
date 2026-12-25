using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

internal sealed class BrowserExportDialogs(Window owner) : IBrowserExportDialogs
{
    public Task<SaveTarget?> PickTargetAsync(string suggestedPath, CancellationToken ct) =>
        ExportTargetDialog.ShowAsync(owner, suggestedPath, ct);

    public Task<bool> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, Strings.Browser_OverwriteTitle,
            string.Format(Strings.Browser_OverwriteMessage, path),
            [(Strings.Browser_Overwrite, true), (Strings.Confirm_Cancel, false)], false, ct,
            DialogTone.Danger, destructive: true);

    internal static Task ShowFailureAsync(Window owner, string message, CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, Strings.Browser_ExportFailedTitle, message,
            [(Strings.Browser_Confirm, true)], true, ct, DialogTone.Danger);
}

internal sealed class ExportTargetDialog : DialogWindow
{
    private static readonly CompositeFormat BrowserExportExtensionExpectedFormat = CompositeFormat.Parse(Strings.Browser_ExportExtensionExpectedFormat);

    private static readonly (SaveFormat Format, FilePickerFileType Type)[] Formats =
    [
        (SaveFormat.Tiff, new FilePickerFileType(Strings.Browser_ExportTiff) { Patterns = ["*.tif", "*.tiff"] }),
        (SaveFormat.Png, new FilePickerFileType(Strings.Browser_ExportPng) { Patterns = ["*.png"] }),
        (SaveFormat.Jpeg, new FilePickerFileType(Strings.Browser_ExportJpeg) { Patterns = ["*.jpg", "*.jpeg"] })
    ];

    private readonly ComboBox _format;
    private readonly TextBox _path;
    private readonly TextBlock _error;
    private int _previousFormat;

    private ExportTargetDialog(string suggestedPath)
    {
        _path = new TextBox { Text = suggestedPath, Name = "ExportPath" };
        _format = new ComboBox
        {
            ItemsSource = Formats.Select(item => item.Type.Name).ToArray(),
            SelectedIndex = 0,
            Name = "ExportFormat"
        };
        _error = new TextBlock { Classes = { "danger" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _format.SelectionChanged += OnFormatChanged;
        _path.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty)
                _error.IsVisible = false;
        };

        var browse = new Button { Content = Strings.Browser_ExportBrowse, Name = "BrowseExportPath" };
        browse.Click += OnBrowse;
        var pathRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            [!Grid.ColumnSpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children = { _path, browse }
        };
        Grid.SetColumn(browse, 1);
        var body = new StackPanel
        {
            [!StackPanel.SpacingProperty] = new DynamicResourceExtension("SpacingS"),
            Children =
            {
                new Label { Content = Strings.Browser_ExportFormatLabel, Target = _format },
                _format,
                new Label { Content = Strings.Browser_ExportPathLabel, Target = _path },
                pathRow,
                _error
            }
        };

        var export = ActionButton(Strings.Browser_ExportAction, Export, isDefault: true);
        export.Classes.Add("primary");
        var cancel = ActionButton(Strings.Confirm_Cancel, () => CloseModal(null), isCancel: true);
        SetDialogContent(Strings.Browser_ExportTitle, DialogTone.Question, body, export, export, cancel);
    }

    internal static Task<SaveTarget?> ShowAsync(Window owner, string suggestedPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new ExportTargetDialog(suggestedPath).ShowModalAsync<SaveTarget?>(owner, null, ct);
    }

    private void OnFormatChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_format.SelectedIndex < 0)
            return;

        var (format, type) = Formats[_format.SelectedIndex];
        if (_path.Text is { Length: > 0 } path &&
            !SaveService.MatchesExtension(path, format) &&
            (!Path.HasExtension(path) || SaveService.MatchesExtension(path, Formats[_previousFormat].Format)))
        {
            _path.Text = Path.ChangeExtension(path, type.Patterns![0][1..]);
        }
        _previousFormat = _format.SelectedIndex;
        _error.IsVisible = false;
    }

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var button = (Button)sender!;
        button.IsEnabled = false;
        try
        {
            string path = _path.Text?.Trim() ?? "";
            var type = Formats[_format.SelectedIndex].Type;
            using var folder = Path.IsPathFullyQualified(path) && Path.GetDirectoryName(path) is { } directory
                ? await StorageProvider.TryGetFolderFromPathAsync(directory)
                : null;
            if (!IsVisible)
                return;

            var pick = await StorageProvider.SaveFilePickerWithResultAsync(new FilePickerSaveOptions
            {
                Title = ProductInfo.WindowTitle(Strings.Browser_ExportTitle),
                SuggestedStartLocation = folder,
                SuggestedFileName = Path.GetFileNameWithoutExtension(path),
                DefaultExtension = type.Patterns![0][2..],
                SuggestedFileType = type,
                FileTypeChoices = [type],
                ShowOverwritePrompt = false
            });
            using var file = pick.File;
            if (IsVisible && file is not null)
            {
                if (file.TryGetLocalPath() is { } selectedPath)
                {
                    // 选择器在某些平台上允许不写后缀：补上默认后缀后仍要过校验，不匹配就留在输入框里让用户修改。
                    _path.Text = CompleteExtension(selectedPath);
                    if (!SaveService.MatchesExtension(_path.Text, Formats[_format.SelectedIndex].Format))
                        ShowError(ExpectedExtensionMessage());
                }
                else
                    ShowError(Strings.Browser_ChooseLocalFile);
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            if (IsVisible)
                ShowError(Strings.Browser_ChooseLocalFile);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void Export()
    {
        // 补全后的路径写回输入框：提交的路径与用户看到的一致，校验不过时也方便直接修改。
        string path = CompleteExtension(_path.Text?.Trim() ?? "");
        if (path != _path.Text)
            _path.Text = path;

        var (format, _) = Formats[_format.SelectedIndex];
        if (!Path.IsPathFullyQualified(path))
            ShowError(Strings.Browser_ChooseLocalFile);
        else if (!SaveService.MatchesExtension(path, format))
            ShowError(ExpectedExtensionMessage());
        else
            CloseModal(new SaveTarget(path, format));
    }

    /// <summary>没写后缀的文件名补上所选格式的默认后缀；已有后缀（含未知后缀）原样保留，冲突交给校验指出。</summary>
    private string CompleteExtension(string path) =>
        Path.GetFileName(path) is { Length: > 0 } fileName && !Path.HasExtension(fileName)
            ? path + Formats[_format.SelectedIndex].Type.Patterns![0][1..]
            : path;

    private string ExpectedExtensionMessage()
    {
        var type = Formats[_format.SelectedIndex].Type;
        // 点明所选格式应有的后缀：用户往往不知道 JPG 图片同时接受 .jpg 与 .jpeg，只说“不符”会让人反复试错。
        return string.Format(CultureInfo.CurrentCulture, BrowserExportExtensionExpectedFormat, type.Name,
            string.Join(" / ", type.Patterns!.Select(static pattern => pattern[1..])));
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
        _path.Focus();
    }
}
