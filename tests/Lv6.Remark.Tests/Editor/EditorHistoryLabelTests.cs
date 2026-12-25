using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class EditorHistoryLabelTests
{
    [Fact]
    public void UndoAndRedoPreserveOperationLabelAcrossRoundTrips()
    {
        using var core = CreateCore(64, 64);

        var rect = new RectangleAnnotation
        {
            Id = Guid.NewGuid(),
            StartPoint = new SKPoint(4, 4),
            EndPoint = new SKPoint(24, 24)
        };
        core.AddAnnotation(rect);
        Assert.Equal(Strings.History_AddRectangle, core.PeekUndoLabel);

        var copy = core.DuplicateForUser(rect, offset: 8);
        Assert.Equal(Strings.History_DuplicateAnnotation, core.PeekUndoLabel);

        core.MoveAnnotationRelativeTo(rect.Id, copy.Id, inFront: true);
        Assert.Equal(Strings.History_ReorderAnnotation, core.PeekUndoLabel);

        core.ToggleAnnotationVisibility(rect);
        Assert.Equal(Strings.History_HideAnnotation, core.PeekUndoLabel);

        core.ToggleAnnotationLock(rect);
        Assert.Equal(Strings.History_LockAnnotation, core.PeekUndoLabel);

        core.RemoveAnnotation(copy);
        Assert.Equal(Strings.History_DeleteAnnotation, core.PeekUndoLabel);

        // Multiple round trips must keep exact labels without drifting.
        for (int round = 0; round < 4; round++)
        {
            Assert.True(core.TryUndo(out string? undoneLabel));
            Assert.Equal(Strings.History_DeleteAnnotation, undoneLabel);
            Assert.Equal(Strings.History_DeleteAnnotation, core.PeekRedoLabel);

            Assert.True(core.TryRedo(out string? redoneLabel));
            Assert.Equal(Strings.History_DeleteAnnotation, redoneLabel);
            Assert.Equal(Strings.History_DeleteAnnotation, core.PeekUndoLabel);
        }
    }

    [Fact]
    public void MissingLabelUsesFallbackWithoutColon()
    {
        using var core = CreateCore(32, 32);
        var before = core.CaptureAnnotationEdit(label: null);
        core.CommitAnnotationEdit(before);

        Assert.True(core.TryUndo(out string? undoneLabel));
        Assert.Null(undoneLabel);
        Assert.Equal(Strings.History_Undone, MainViewModel.FormatHistoryFeedback(isRedo: false, undoneLabel));
        Assert.Equal(Strings.History_Undone, MainViewModel.FormatHistoryFeedback(isRedo: false, "   "));

        Assert.True(core.TryRedo(out string? redoneLabel));
        Assert.Null(redoneLabel);
        Assert.Equal(Strings.History_Redone, MainViewModel.FormatHistoryFeedback(isRedo: true, redoneLabel));
        Assert.Equal(Strings.History_Redone, MainViewModel.FormatHistoryFeedback(isRedo: true, "   "));

        string withLabel = MainViewModel.FormatHistoryFeedback(isRedo: false, Strings.ReplaceSource_HistoryLabel);
        Assert.Equal($"已撤销：{Strings.ReplaceSource_HistoryLabel}", withLabel);

        string redoneWithLabel = MainViewModel.FormatHistoryFeedback(isRedo: true, Strings.History_DuplicateAnnotation);
        Assert.Equal($"已重做：{Strings.History_DuplicateAnnotation}", redoneWithLabel);
    }

    [AvaloniaFact]
    public void FailedUndoDoesNotShowSuccessToast()
    {
        var vm = new MainViewModel();
        var view = new EditorView { DataContext = vm, UseBuiltInToolbars = true };
        var window = new Window { Width = 640, Height = 480, Content = view };
        window.Show();
        try
        {
            var bitmap = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Opaque));
            bitmap.Erase(SKColors.White);
            view.LoadBitmapIntoEditor(vm, bitmap, "/tmp/history-fail-test.png");
            Dispatcher.UIThread.RunJobs();

            var blur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(8, 8),
                EndPoint = new SKPoint(32, 32),
                Amount = 6
            };
            view.EditorCore.AddAnnotation(blur);
            view.EditorCore.ToggleAnnotationVisibility(blur);

            // Force effect preparation to fail when restoring the previous state.
            view.EditorCore.EffectPreparerForTest = (_, _) => BaseEffectAnnotation.EffectPreparationResult.Failed;
            vm.UndoCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(view.EditorCore.CanUndo);
            string toastText = vm.Toast.Current?.Content.Text ?? string.Empty;
            Assert.DoesNotContain(Strings.History_Undone, toastText, StringComparison.Ordinal);

            view.EditorCore.EffectPreparerForTest = null;
        }
        finally
        {
            view.EditorCore.EffectPreparerForTest = null;
            view.DisposeWorkspace();
            window.Close();
        }
    }

    [Fact]
    public void ImportAndSourceReplacementRecordExpectedSummaryLabels()
    {
        using var core = CreateCore(64, 64);

        var candidates = new Annotation[]
        {
            new RectangleAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(10, 10) },
            new EllipseAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(12, 12), EndPoint = new SKPoint(24, 24) },
            new LineAnnotation { Id = Guid.NewGuid(), StartPoint = new SKPoint(2, 30), EndPoint = new SKPoint(40, 30) }
        };

        core.ImportAnnotations(candidates, core.Revision);
        Assert.Equal("导入 3 条批注", core.PeekUndoLabel);

        Assert.True(core.TryUndo(out string? importUndoLabel));
        Assert.Equal("导入 3 条批注", importUndoLabel);
        Assert.True(core.TryRedo(out string? importRedoLabel));
        Assert.Equal("导入 3 条批注", importRedoLabel);

        var replacementBitmap = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Opaque));
        replacementBitmap.Erase(SKColors.Blue);
        using var replacementLease = DocumentSource.Create(replacementBitmap, null, new Dpi(96, 96), null, "/tmp/replacement.png");

        core.ReplaceSource(replacementLease, core.GetAnnotationsSnapshotForPersistence(), core.Revision);
        Assert.Equal(Strings.ReplaceSource_HistoryLabel, core.PeekUndoLabel);

        Assert.True(core.TryUndo(out string? replaceUndoLabel));
        Assert.Equal(Strings.ReplaceSource_HistoryLabel, replaceUndoLabel);
        Assert.True(core.TryRedo(out string? replaceRedoLabel));
        Assert.Equal(Strings.ReplaceSource_HistoryLabel, replaceRedoLabel);
    }

    [AvaloniaFact]
    public void ConsecutiveHistoryFeedbackReplacesPreviousToast()
    {
        var vm = new MainViewModel();
        vm.ShowHistoryFeedback(isRedo: false, Strings.History_AddRectangle);
        Assert.Equal($"已撤销：{Strings.History_AddRectangle}", vm.Toast.Current?.Content.Text);

        vm.ShowHistoryFeedback(isRedo: false, Strings.History_MoveAnnotation);
        Assert.Equal($"已撤销：{Strings.History_MoveAnnotation}", vm.Toast.Current?.Content.Text);

        vm.ShowHistoryFeedback(isRedo: true, Strings.History_MoveAnnotation);
        Assert.Equal($"已重做：{Strings.History_MoveAnnotation}", vm.Toast.Current?.Content.Text);
    }

    private static EditorCore CreateCore(int width, int height)
    {
        var core = new EditorCore();
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.White);
        core.LoadSource(DocumentSource.Create(bitmap, null, new Dpi(96, 96), null, "/tmp/test.png"));
        return core;
    }
}
