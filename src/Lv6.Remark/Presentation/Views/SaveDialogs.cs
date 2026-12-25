using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

/// <summary>在编辑窗口中显示升级、覆盖和保存选择器。</summary>
public sealed class EditorSaveDialogs(Window owner, EditorView? editorView = null) : ISaveDialogs
{
    private static readonly System.Text.CompositeFormat OutputUpgradeMessageTextFormat = System.Text.CompositeFormat.Parse(Strings.Output_UpgradeMessage);
    private static readonly (SaveFormat Format, FilePickerFileType Type)[] Formats =
    [
        (SaveFormat.Ftif, new FilePickerFileType("专有批注文件") { Patterns = ["*.ftif"] }),
        (SaveFormat.Tiff, new FilePickerFileType("标准 TIFF") { Patterns = ["*.tif", "*.tiff"] }),
        (SaveFormat.Png, new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }),
        (SaveFormat.Jpeg, new FilePickerFileType("JPG 图片") { Patterns = ["*.jpg", "*.jpeg"] })
    ];

    public Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct) =>
        SaveChoiceDialog<SaveDecision>.ShowAsync(owner, Strings.Output_UpgradeTitle,
            string.Format(System.Globalization.CultureInfo.CurrentCulture, OutputUpgradeMessageTextFormat, Path.GetFileName(targetPath)),
            [(Strings.Output_UpgradeAction, SaveDecision.Proceed), ("另存为…", SaveDecision.SaveAs), ("取消", SaveDecision.Cancel)],
            SaveDecision.Cancel, ct);

    public Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
        SaveChoiceDialog<SaveDecision>.ShowAsync(owner, "覆盖确认", $"文件“{path}”已存在。要覆盖这个文件吗？",
            [("覆盖", SaveDecision.Proceed), ("另存为…", SaveDecision.SaveAs), ("取消", SaveDecision.Cancel)],
            SaveDecision.Cancel, ct, DialogTone.Danger, destructive: true);

    public Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct) =>
        SaveChoiceDialog<SaveDecision>.ShowAsync(owner, "请选择其他文件名",
            $"“{path}”是原文件。请选择其他名称或目录以保留原图。",
            [("另存为…", SaveDecision.SaveAs), ("取消", SaveDecision.Cancel)], SaveDecision.Cancel, ct);

    public Task<bool> CorrectExtensionAsync(CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, "不支持的输出格式",
            "文件扩展名与所选格式不符，请修改文件名或重新选择格式。",
            [("返回另存为", true), ("取消", false)], false, ct, DialogTone.Warning);

    public async Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var formats = flatOnly ? Formats[1..] : Formats;
        var suggested = formats.FirstOrDefault(item => SaveService.MatchesExtension(suggestedPath, item.Format));
        FilePickerFileType defaultType = suggested.Type ?? formats[0].Type;
        var directory = Path.GetDirectoryName(suggestedPath);
        var folder = directory is null ? null : await owner.StorageProvider.TryGetFolderFromPathAsync(directory);
        ct.ThrowIfCancellationRequested();
        var pick = await owner.StorageProvider.SaveFilePickerWithResultAsync(new FilePickerSaveOptions
        {
            Title = ProductInfo.WindowTitle(flatOnly ? Strings.Output_ExportImage : Strings.Toolbar_SaveAsShort),
            SuggestedStartLocation = folder,
            SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedPath),
            SuggestedFileType = defaultType,
            DefaultExtension = defaultType.Patterns![0][2..],
            FileTypeChoices = formats.Select(item => item.Type).ToArray(),
            ShowOverwritePrompt = false
        });
        ct.ThrowIfCancellationRequested();

        if (pick.File is not { } file)
            return null;
        string path = file.TryGetLocalPath() ?? throw new IOException("请选择本地文件。");
        var format = formats.FirstOrDefault(item => item.Type == pick.SelectedFileType ||
            string.Equals(item.Type.Name, pick.SelectedFileType?.Name, StringComparison.Ordinal));
        if (format.Type is null)
            format = formats.FirstOrDefault(item => SaveService.MatchesExtension(path, item.Format));
        var selectedFormat = format.Type is not null ? format.Format : formats[0].Format;
        var view = editorView ?? owner.FindControl<EditorView>("EditorViewControl");
        if (selectedFormat != SaveFormat.Ftif && view is not null &&
            !await view.ConfirmHiddenEffectsForOutputAsync())
            return null;
        return new SaveTarget(path, selectedFormat);
    }

    internal static Task<bool> ConfirmReadOnlyAsync(Window owner, ImportedDocument candidate, CancellationToken ct)
    {
        string title = candidate.Warnings.Contains(Tiff.FtifError.UnsupportedVersion)
            ? "不支持的版本"
            : candidate.TraceCompatibility is not null ? "只读打开" : "标注信息已损坏";
        string message = $"“{Path.GetFileName(candidate.Path)}”\n{candidate.Notice}\n可另存为 TIFF、PNG 或 JPG。";
        return SaveChoiceDialog<bool>.ShowAsync(owner, title, message,
            [("只读打开", true), ("取消", false)], false, ct, DialogTone.Warning);
    }

    /// <summary>扩展名不符更名确认的文案：目标路径、标题、说明与主按钮。</summary>
    internal sealed record ExtensionRenamePrompt(string TargetPath, string Title, string Message, string PrimaryLabel);

    /// <summary>
    /// 候选文件的扩展名与文件头识别的实际格式不符（D165）：说明将直接修改磁盘上的文件名且不改变内容，
    /// 同名已存在时说明带编号的新文件名。用户确认后复核源文件并更名，绝不覆盖已有文件。
    /// </summary>
    internal static async Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(
        Window owner,
        ExtensionMismatchException mismatch,
        Func<string, FileObjectId?, bool>? isPathProtected,
        bool forReplaceSource,
        CancellationToken ct,
        Func<string, bool>? isReservedQueuePath = null)
    {
        if (BuildRenamePrompt(mismatch, forReplaceSource) is not { } prompt)
        {
            return ExtensionRenameOutcome.Failed(ImportMessageFormats.Format(
                ImportMessageFormats.RenameNoFreeName, mismatch.SuggestedNewName));
        }

        if (isReservedQueuePath?.Invoke(prompt.TargetPath) == true)
            return ExtensionRenameOutcome.Failed(Strings.Workflow_QueueExitedDuplicate);
        if (!OperatingSystem.IsWindows())
            return ExtensionRenameOutcome.Failed(Strings.Import_RenameUnsupportedPlatform);

        var decision = await SaveChoiceDialog<ExtensionRenameOutcome>.ShowAsync(owner, prompt.Title, prompt.Message,
            [(prompt.PrimaryLabel, ExtensionRenameOutcome.Renamed(prompt.TargetPath)), (Strings.Confirm_Cancel, ExtensionRenameOutcome.Cancelled())],
            ExtensionRenameOutcome.Cancelled(), ct, DialogTone.Warning);
        if (ct.IsCancellationRequested)
            return ExtensionRenameOutcome.Cancelled();
        if (decision.Status != ExtensionRenameStatus.Renamed || string.IsNullOrWhiteSpace(decision.NewPath))
            return ExtensionRenameOutcome.Cancelled();

        return ToOutcome(ImageExtensionRenameHelper.TryRename(mismatch, decision.NewPath!, isPathProtected), mismatch);
    }

    /// <summary>生成更名确认文案；同目录下找不到可用文件名时返回 null。</summary>
    internal static ExtensionRenamePrompt? BuildRenamePrompt(ExtensionMismatchException mismatch, bool forReplaceSource)
    {
        if (ImageExtensionRenameHelper.SuggestTargetPath(mismatch.SourcePath, mismatch.SuggestedExtension,
                out bool conflicted) is not { } target)
        {
            return null;
        }

        string newName = Path.GetFileName(target);
        string claimed = mismatch.ClaimedExtension.Length > 0 ? mismatch.ClaimedExtension : Strings.Import_NoExtension;
        string message = ImportMessageFormats.Format(
            conflicted ? ImportMessageFormats.RenamePromptConflicted : ImportMessageFormats.RenamePrompt,
            Path.GetFileName(mismatch.SourcePath), claimed, mismatch.DetectedFormat, newName);
        if (mismatch.ClaimedFtif)
            message += Environment.NewLine + Strings.Import_RenameNotProject;
        return new ExtensionRenamePrompt(target, Strings.Import_RenameTitle, message,
            ImportMessageFormats.Format(forReplaceSource ? ImportMessageFormats.RenameAndUse : ImportMessageFormats.RenameAndOpen, newName));
    }

    /// <summary>把更名的底层结果转成各入口统一消费的结果，失败时给出可显示的原因。</summary>
    internal static ExtensionRenameOutcome ToOutcome(ExtensionRenameResult result, ExtensionMismatchException mismatch) => result switch
    {
        ExtensionRenameResult.Succeeded success => ExtensionRenameOutcome.Renamed(success.NewPath),
        ExtensionRenameResult.TargetExists exists => ExtensionRenameOutcome.Failed(ImportMessageFormats.Format(
            ImportMessageFormats.RenameTargetExists, Path.GetFileName(exists.TargetPath))),
        ExtensionRenameResult.SourceChanged => ExtensionRenameOutcome.Failed(ImportMessageFormats.Format(
            ImportMessageFormats.RenameSourceChanged, Path.GetFileName(mismatch.SourcePath))),
        ExtensionRenameResult.InUse inUse => ExtensionRenameOutcome.Failed(ImportMessageFormats.Format(
            ImportMessageFormats.RenameInUse, Path.GetFileName(inUse.Path))),
        ExtensionRenameResult.Failed failure => ExtensionRenameOutcome.Failed(failure.Message),
        _ => ExtensionRenameOutcome.Failed(Strings.Import_RenameInvalidTarget)
    };

    /// <summary>显示保存或切换过程中可重试的错误。</summary>
    public Task ShowFailureAsync(string title, string message, CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, title, message, [(Strings.Browser_Confirm, true)], true, ct, DialogTone.Danger);
}

internal sealed class SaveChoiceDialog<T> : DialogWindow where T : struct
{
    private SaveChoiceDialog(string title, string message, IReadOnlyList<(string Label, T Result)> choices,
        T cancel, DialogTone tone, bool destructive, T? secondaryDanger, T? initialChoice)
    {
        var buttons = new Button[choices.Count];
        Button? cancelButton = null;
        Button? initialButton = null;
        for (int index = 0; index < choices.Count; index++)
        {
            var (label, result) = choices[index];
            bool primary = index == 0;
            bool isCancel = EqualityComparer<T>.Default.Equals(result, cancel);
            var button = ActionButton(label, () => CloseModal(result), isDefault: primary && !destructive, isCancel: isCancel);
            if (primary)
                button.Classes.Add(destructive ? "danger" : "primary");
            else if (secondaryDanger is T danger && EqualityComparer<T>.Default.Equals(result, danger))
                button.Classes.AddRange(["ghost", "danger"]);
            if (isCancel)
                cancelButton = button;
            if (initialChoice is T initial && EqualityComparer<T>.Default.Equals(result, initial))
                initialButton = button;
            buttons[index] = button;
        }

        var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Classes = { "secondary" } };
        if (buttons.Length > 4)
        {
            this[!WidthProperty] = new DynamicResourceExtension("DialogWidthWide");
            this[!MaxWidthProperty] = new DynamicResourceExtension("DialogWidthWide");
        }
        SetDialogContent(title, tone, body, initialButton ?? (destructive ? cancelButton : null) ?? buttons[0], buttons);
    }

    internal static async Task<T> ShowAsync(Window owner, string title, string message,
        IReadOnlyList<(string Label, T Result)> choices, T cancel, CancellationToken ct,
        DialogTone tone = DialogTone.Question, bool destructive = false, T? secondaryDanger = null, T? initialChoice = null)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new SaveChoiceDialog<T>(title, message, choices, cancel, tone, destructive, secondaryDanger, initialChoice);
        return await dialog.ShowModalAsync<T?>(owner, cancel, ct) ?? cancel;
    }
}
