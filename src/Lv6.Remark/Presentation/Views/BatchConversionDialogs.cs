using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

internal interface IBatchConversionDialogs
{
    Task<IReadOnlyList<string?>> PickFilesAsync(Window owner);
    Task<string?> PickDirectoryAsync(Window owner, string? directory);
    Task<BatchOverwriteChoice> ConfirmOverwriteAsync(Window owner, string path, CancellationToken ct);
}

internal sealed class BatchConversionDialogs : IBatchConversionDialogs
{
    public async Task<IReadOnlyList<string?>> PickFilesAsync(Window owner)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = ProductInfo.WindowTitle(Strings.BatchConversion_AddFiles),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(Strings.BatchConversion_InputFiles) { Patterns = ["*.ftif", "*.FTIF"] }]
        });
        var paths = new List<string?>(files.Count);
        foreach (var file in files)
        {
            using (file)
                paths.Add(file.TryGetLocalPath());
        }
        return paths;
    }

    public async Task<string?> PickDirectoryAsync(Window owner, string? directory)
    {
        using var start = directory is not null && Path.IsPathFullyQualified(directory)
            ? await owner.StorageProvider.TryGetFolderFromPathAsync(directory)
            : null;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = ProductInfo.WindowTitle(Strings.BatchConversion_OutputDirectory),
            SuggestedStartLocation = start,
            AllowMultiple = false
        });
        using var folder = folders.FirstOrDefault();
        return folder?.TryGetLocalPath();
    }

    public Task<BatchOverwriteChoice> ConfirmOverwriteAsync(Window owner, string path, CancellationToken ct) =>
        SaveChoiceDialog<BatchOverwriteChoice>.ShowAsync(owner, Strings.BatchConversion_ConflictTitle,
            string.Format(Strings.BatchConversion_ConflictMessage, path),
            [
                (Strings.BatchConversion_Overwrite, BatchOverwriteChoice.Overwrite),
                (Strings.BatchConversion_Skip, BatchOverwriteChoice.Skip),
                (Strings.BatchConversion_OverwriteAll, BatchOverwriteChoice.OverwriteAll),
                (Strings.BatchConversion_SkipAll, BatchOverwriteChoice.SkipAll),
                (Strings.BatchConversion_Stop, BatchOverwriteChoice.Stop)
            ], BatchOverwriteChoice.Stop, ct, DialogTone.Danger, destructive: true,
            initialChoice: BatchOverwriteChoice.Skip);
}
