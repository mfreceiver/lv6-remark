using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaFact]
    public async Task BatchConversionPersistsOptionsAndRefreshesTheBrowserFolder()
    {
        using var motion = new MotionOverride(true);
        await using var app = new DesktopFixture();
        string source = Path.Combine(app.Root, "样张.ftif");
        File.WriteAllBytes(source, ProjectRecoveryTests.CreateProject(app.Ct));
        await app.StartAsync(source, batchDialogs: new BatchFilePicker(source));
        long generation = app.Browser.Generation;

        var toolbar = Assert.Single(app.Editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        toolbar.FindControl<Button>("BatchConversionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var dialog = Assert.IsType<BatchConversionDialog>(await WaitForOwnedDialogAsync(app));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Button FindButton(string caption) => Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
            button => Equals(button.Content, caption));
        void Click(string caption) => FindButton(caption).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(new BatchConversionSettings(), dialog.Settings);
        Click(Strings.BatchConversion_AddFiles);
        while (!FindButton(Strings.BatchConversion_Start).IsEnabled)
            await Task.Delay(10, timeout.Token);
        dialog.GetVisualDescendants().OfType<ComboBox>().Single(box => box.Name == "BatchFormat").SelectedIndex =
            (int)ExportFormat.Png;
        Click(Strings.BatchConversion_Start);
        while (!FindButton(Strings.BatchConversion_Done).IsEffectivelyVisible)
            await Task.Delay(10, timeout.Token);
        Click(Strings.BatchConversion_Done);
        while (app.Browser.Generation == generation)
            await Task.Delay(10, timeout.Token);

        Assert.True(File.Exists(Path.ChangeExtension(source, ".png")));
        var saved = await app.OpenSettings().LoadAsync(timeout.Token);
        Assert.Equal(ExportFormat.Png, saved.BatchConversion.Format);
        Assert.Equal(1, saved.SchemaVersion);
    }

    private sealed class BatchFilePicker(string source) : IBatchConversionDialogs
    {
        public Task<IReadOnlyList<string?>> PickFilesAsync(Window owner) => Task.FromResult<IReadOnlyList<string?>>([source]);
        public Task<string?> PickDirectoryAsync(Window owner, string? directory) => Task.FromResult(directory);
        public Task<BatchOverwriteChoice> ConfirmOverwriteAsync(Window owner, string path, CancellationToken ct) =>
            throw new Xunit.Sdk.XunitException("不应弹出覆盖询问。");
    }
}
