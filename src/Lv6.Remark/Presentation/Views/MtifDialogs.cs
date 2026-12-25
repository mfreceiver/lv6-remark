using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

/// <summary>Dialogs for <c>.mtif</c> export overwrite confirmation, import decision matrix, and source replacement.</summary>
public sealed class MtifDialogs(Window owner) : IMtifExportDialogs, IMtifImportDialogs, ISourceReplacementDialogs, IIdentityAwareRenameDialogs
{
    private static readonly FilePickerFileType MtifFileType =
        new(Strings.Mtif_FileType) { Patterns = ["*.mtif"] };
    private static readonly FilePickerFileType ImageFileType =
        new(Strings.ReplaceSource_FileType) { Patterns = ImageImportDispatcher.SupportedPatterns };
    private static readonly CompositeFormat OverwriteFileMessageFormat = CompositeFormat.Parse(Strings.Mtif_OverwriteFileMessage);
    private static readonly CompositeFormat FileNameMismatchMessageFormat = CompositeFormat.Parse(Strings.Mtif_FileNameMismatchMessage);
    private static readonly CompositeFormat ResolutionMismatchMessageFormat = CompositeFormat.Parse(Strings.Mtif_ResolutionMismatchMessage);
    private static readonly CompositeFormat ConflictMessageFormat = CompositeFormat.Parse(Strings.Mtif_ConflictMessage);
    private static readonly CompositeFormat ReplaceSourceResolutionMessageFormat = CompositeFormat.Parse(Strings.ReplaceSource_ResolutionMismatchMessage);

    internal static Task<bool> ConfirmAnnotationExportAsync(Window owner, CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, Strings.Output_ExportAnnotationsTitle,
            Strings.Output_ExportAnnotationsMessage,
            [(Strings.Confirm_Cancel, false), (Strings.Output_ExportAnnotationsAction, true)],
            false, ct, DialogTone.Warning);

    public Task<bool> ConfirmOverwriteAsync(string targetPath, CancellationToken ct) =>
        MtifChoiceDialog<bool>.ShowAsync(
            owner,
            Strings.Mtif_OverwriteFileTitle,
            string.Format(CultureInfo.CurrentCulture, OverwriteFileMessageFormat, Path.GetFileName(targetPath)),
            [(Strings.Confirm_Cancel, false), (Strings.Mtif_Overwrite, true)],
            cancelValue: false,
            tone: DialogTone.Danger,
            hasDangerValue: true,
            dangerValue: true,
            ct: ct);

    public async Task<string?> PickImportFileAsync(string? suggestedDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrEmpty(suggestedDirectory))
        {
            try
            {
                startFolder = await owner.StorageProvider.TryGetFolderFromPathAsync(suggestedDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                startFolder = null;
            }
        }
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<IStorageFile> picked = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = ProductInfo.WindowTitle(Strings.Mtif_PickTitle),
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = [MtifFileType]
        });
        ct.ThrowIfCancellationRequested();

        if (picked.Count == 0)
            return null;

        return picked[0].TryGetLocalPath() ?? throw new IOException(Strings.Mtif_LocalFileOnly);
    }

    public Task<bool> ConfirmFileNameMismatchAsync(MtifImportComparison comparison, CancellationToken ct)
    {
        string message = string.Format(
            CultureInfo.CurrentCulture,
            FileNameMismatchMessageFormat,
            comparison.SourceFileName,
            comparison.TargetFileName,
            comparison.TargetCanvas.Width,
            comparison.TargetCanvas.Height);

        return MtifChoiceDialog<bool>.ShowAsync(
            owner,
            Strings.Mtif_FileNameMismatchTitle,
            message,
            [(Strings.Confirm_Cancel, false), (Strings.Mtif_ContinueImport, true)],
            cancelValue: false,
            tone: DialogTone.Warning,
            hasDangerValue: false,
            dangerValue: false,
            ct: ct);
    }

    public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(MtifImportComparison comparison, CancellationToken ct)
    {
        string message = string.Format(
            CultureInfo.CurrentCulture,
            ResolutionMismatchMessageFormat,
            comparison.SourceFileName,
            comparison.SourceCanvas.Width,
            comparison.SourceCanvas.Height,
            comparison.TargetFileName,
            comparison.TargetCanvas.Width,
            comparison.TargetCanvas.Height,
            comparison.ScaleFactor);

        if (comparison.HasOutOfBoundsAnnotations)
            message += "\n\n" + Strings.Mtif_ResolutionMismatchOutOfBounds;

        return MtifChoiceDialog<MtifGeometryMode?>.ShowAsync(
            owner,
            Strings.Mtif_ResolutionMismatchTitle,
            message,
            [
                (Strings.Mtif_CancelImport, null),
                (Strings.Mtif_ScaleToFit, MtifGeometryMode.ScaleToFit),
                (Strings.Mtif_OriginalPosition, MtifGeometryMode.Original)
            ],
            cancelValue: null,
            tone: DialogTone.Warning,
            hasDangerValue: false,
            dangerValue: null,
            ct: ct);
    }

    public Task<MtifMergeMode?> ConfirmConflictAsync(MtifImportComparison comparison, CancellationToken ct)
    {
        string message = string.Format(
            CultureInfo.CurrentCulture,
            ConflictMessageFormat,
            comparison.ExistingCount,
            comparison.IncomingCount);

        if (comparison.HasNumberConflict)
            message += "\n\n" + Strings.Mtif_NumberConflict;

        return MtifChoiceDialog<MtifMergeMode?>.ShowAsync(
            owner,
            Strings.Mtif_ConflictTitle,
            message,
            [
                (Strings.Confirm_Cancel, null),
                (Strings.Mtif_Append, MtifMergeMode.Append),
                (Strings.Mtif_Replace, MtifMergeMode.Replace)
            ],
            cancelValue: null,
            tone: DialogTone.Warning,
            hasDangerValue: true,
            dangerValue: MtifMergeMode.Replace,
            ct: ct);
    }

    public async Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrEmpty(suggestedDirectory))
        {
            try
            {
                startFolder = await owner.StorageProvider.TryGetFolderFromPathAsync(suggestedDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                startFolder = null;
            }
        }
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<IStorageFile> picked = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = ProductInfo.WindowTitle(Strings.ReplaceSource_PickTitle),
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
            FileTypeFilter = [ImageFileType]
        });
        ct.ThrowIfCancellationRequested();

        if (picked.Count == 0)
            return null;

        return picked[0].TryGetLocalPath() ?? throw new IOException(Strings.ReplaceSource_LocalFileOnly);
    }

    public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct)
    {
        string message = string.Format(
            CultureInfo.CurrentCulture,
            ReplaceSourceResolutionMessageFormat,
            comparison.OldSourceFileName,
            comparison.OldCanvas.Width,
            comparison.OldCanvas.Height,
            comparison.NewSourceFileName,
            comparison.NewCanvas.Width,
            comparison.NewCanvas.Height,
            comparison.ScaleFactor);

        if (comparison.HasOutOfBoundsAnnotations)
            message += "\n\n" + Strings.ReplaceSource_ResolutionMismatchOutOfBounds;

        return MtifChoiceDialog<MtifGeometryMode?>.ShowAsync(
            owner,
            Strings.ReplaceSource_ResolutionMismatchTitle,
            message,
            [
                (Strings.ReplaceSource_Cancel, null),
                (Strings.ReplaceSource_ScaleToFit, MtifGeometryMode.ScaleToFit),
                (Strings.ReplaceSource_OriginalPosition, MtifGeometryMode.Original)
            ],
            cancelValue: null,
            tone: DialogTone.Warning,
            hasDangerValue: false,
            dangerValue: null,
            ct: ct);
    }

    /// <summary>新底图扩展名不符：转给统一的更名确认；替换链路的主按钮用“并使用”。</summary>
    public Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(
        ExtensionMismatchException mismatch,
        Func<string, bool>? isPathProtected,
        CancellationToken ct) =>
        EditorSaveDialogs.ConfirmExtensionRenameAsync(
            owner,
            mismatch,
            isPathProtected is null ? null : (path, _) => isPathProtected(path),
            forReplaceSource: true,
            ct);

    Task<ExtensionRenameOutcome> IIdentityAwareRenameDialogs.ConfirmExtensionRenameAsync(
        ExtensionMismatchException mismatch,
        Func<string, FileObjectId?, bool>? isPathProtected,
        CancellationToken ct) =>
        EditorSaveDialogs.ConfirmExtensionRenameAsync(owner, mismatch, isPathProtected, forReplaceSource: true, ct);

    internal static Task ShowFailureAsync(Window owner, string title, string message, CancellationToken ct) =>
        SaveChoiceDialog<bool>.ShowAsync(owner, title, message, [(Strings.Browser_Confirm, true)], true, ct, DialogTone.Danger);
}

internal sealed class MtifChoiceDialog<T> : DialogWindow
{
    internal MtifChoiceDialog(
        string title,
        string message,
        IReadOnlyList<(string Label, T Result)> choices,
        T cancelValue,
        DialogTone tone,
        bool hasDangerValue,
        T? dangerValue, IReadOnlyList<string>? items = null)
    {
        var buttons = new Button[choices.Count];
        Button? cancelButton = null;
        for (int i = 0; i < choices.Count; i++)
        {
            var (label, result) = choices[i];
            bool isCancel = EqualityComparer<T>.Default.Equals(result, cancelValue);
            bool isDanger = hasDangerValue && EqualityComparer<T>.Default.Equals(result, dangerValue!);
            // Never set IsDefault=true on non-cancel buttons so Enter activates whichever button has focus
            // (which always starts on Cancel) instead of accidentally overwriting or replacing.
            var button = ActionButton(label, () => CloseModal(result), isDefault: false, isCancel: isCancel);
            if (isDanger)
                button.Classes.Add("danger");
            else if (!isCancel && i == 1)
                button.Classes.Add("primary");
            if (isCancel)
                cancelButton = button;
            buttons[i] = button;
        }

        var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Classes = { "secondary" } };
        Control content = body;
        if (items is { Count: > 0 })
        {
            var list = new ListBox { MaxHeight = 210 };
            foreach (string item in items)
                list.Items.Add(item);
            content = new StackPanel { Spacing = 8, Children = { body, list } };
        }
        SetDialogContent(title, tone, content, cancelButton ?? buttons[0], buttons);
    }

    internal Task<T> ShowChoicesAsync(Window owner, T cancelValue, CancellationToken ct) =>
        ShowModalAsync(owner, cancelValue, ct);

    internal static Task<T> ShowAsync(
        Window owner,
        string title,
        string message,
        IReadOnlyList<(string Label, T Result)> choices,
        T cancelValue,
        DialogTone tone,
        bool hasDangerValue,
        T? dangerValue,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new MtifChoiceDialog<T>(title, message, choices, cancelValue, tone, hasDangerValue, dangerValue)
            .ShowModalAsync<T>(owner, cancelValue, ct);
    }
}
