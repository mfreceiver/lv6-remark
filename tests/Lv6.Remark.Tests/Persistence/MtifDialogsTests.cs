using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>Headless UI contract tests for <see cref="MtifDialogs"/> and <see cref="MtifChoiceDialog{T}"/>.</summary>
[Collection(UiTestCollection.Name)]
public sealed class MtifDialogsTests
{
    [AvaloniaFact]
    public async Task ConfirmOverwriteAsyncShowsOnlyFileNameMarksDangerAndDefaultsFocusToCancel()
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            string targetPath = Path.Combine(Path.GetTempPath(), "nested-secret-dir", "report-2026.mtif");
            string expectedMessage = string.Format(
                CultureInfo.CurrentCulture,
                CompositeFormat.Parse(Strings.Mtif_OverwriteFileMessage),
                "report-2026.mtif");

            // 1. Default focus is Cancel and Enter confirms Cancel (not Overwrite).
            var enterTask = dialogs.ConfirmOverwriteAsync(targetPath, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<bool>>(owner);

            Assert.Equal(Strings.Mtif_OverwriteFileTitle, GetTitle(dialog));
            Assert.Equal(expectedMessage, GetBodyText(dialog));
            Assert.DoesNotContain("nested-secret-dir", GetBodyText(dialog), StringComparison.Ordinal);

            var buttons = GetButtons(dialog);
            Assert.Equal(2, buttons.Length);
            AssertButton(buttons[0], Strings.Confirm_Cancel, isCancel: true, hasPrimary: false, hasDanger: false);
            AssertButton(buttons[1], Strings.Mtif_Overwrite, isCancel: false, hasPrimary: false, hasDanger: true);
            Assert.True(buttons[0].IsFocused);

            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            Assert.False(await CompleteDialogAsync(enterTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 2. Clicking Overwrite returns true.
            var confirmTask = dialogs.ConfirmOverwriteAsync(targetPath, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            ClickButton(GetButton(dialog, Strings.Mtif_Overwrite));
            Assert.True(await CompleteDialogAsync(confirmTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 3. Pressing Escape returns false.
            var escTask = dialogs.ConfirmOverwriteAsync(targetPath, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            PressKey(dialog, Key.Escape, PhysicalKey.Escape);
            Assert.False(await CompleteDialogAsync(escTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 4. Closing window returns false.
            var closeTask = dialogs.ConfirmOverwriteAsync(targetPath, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(await CompleteDialogAsync(closeTask, dialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaFact]
    public async Task ConfirmFileNameMismatchAsyncFormatsMessageAndHandlesButtonsEscEnterClose()
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            var comparison = new MtifImportComparison(
                "source-A.png",
                "target-B.png",
                new TraceCanvas(1280, 720),
                new TraceCanvas(1920, 1080),
                IncomingCount: 4,
                ExistingCount: 1);
            string expectedMessage = string.Format(
                CultureInfo.CurrentCulture,
                CompositeFormat.Parse(Strings.Mtif_FileNameMismatchMessage),
                comparison.SourceFileName,
                comparison.TargetFileName,
                comparison.TargetCanvas.Width,
                comparison.TargetCanvas.Height);

            // 1. Verify text, button classes, default focus, and Enter -> Cancel.
            var enterTask = dialogs.ConfirmFileNameMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<bool>>(owner);

            Assert.Equal(Strings.Mtif_FileNameMismatchTitle, GetTitle(dialog));
            Assert.Equal(expectedMessage, GetBodyText(dialog));

            var buttons = GetButtons(dialog);
            Assert.Equal(2, buttons.Length);
            AssertButton(buttons[0], Strings.Confirm_Cancel, isCancel: true, hasPrimary: false, hasDanger: false);
            AssertButton(buttons[1], Strings.Mtif_ContinueImport, isCancel: false, hasPrimary: true, hasDanger: false);
            Assert.True(buttons[0].IsFocused);

            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            Assert.False(await CompleteDialogAsync(enterTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 2. ContinueImport returns true.
            var continueTask = dialogs.ConfirmFileNameMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            ClickButton(GetButton(dialog, Strings.Mtif_ContinueImport));
            Assert.True(await CompleteDialogAsync(continueTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 3. Cancel button returns false.
            var cancelTask = dialogs.ConfirmFileNameMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            ClickButton(GetButton(dialog, Strings.Confirm_Cancel));
            Assert.False(await CompleteDialogAsync(cancelTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 4. Escape returns false.
            var escTask = dialogs.ConfirmFileNameMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            PressKey(dialog, Key.Escape, PhysicalKey.Escape);
            Assert.False(await CompleteDialogAsync(escTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 5. Window close returns false.
            var closeTask = dialogs.ConfirmFileNameMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(await CompleteDialogAsync(closeTask, dialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmResolutionMismatchAsyncMtifFormatsMessageAndReturnsSelectedMode(bool hasOutOfBounds)
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            var comparison = new MtifImportComparison(
                "src.png",
                "dst.png",
                new TraceCanvas(1000, 500),
                new TraceCanvas(500, 500),
                IncomingCount: 2,
                ExistingCount: 0,
                HasOutOfBoundsAnnotations: hasOutOfBounds);

            string expectedMessage = string.Format(
                CultureInfo.CurrentCulture,
                CompositeFormat.Parse(Strings.Mtif_ResolutionMismatchMessage),
                comparison.SourceFileName,
                comparison.SourceCanvas.Width,
                comparison.SourceCanvas.Height,
                comparison.TargetFileName,
                comparison.TargetCanvas.Width,
                comparison.TargetCanvas.Height,
                comparison.ScaleFactor);
            if (hasOutOfBounds)
                expectedMessage += "\n\n" + Strings.Mtif_ResolutionMismatchOutOfBounds;

            var scaleTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);

            Assert.Equal(Strings.Mtif_ResolutionMismatchTitle, GetTitle(dialog));
            Assert.Equal(expectedMessage, GetBodyText(dialog));
            Assert.Equal(hasOutOfBounds, GetBodyText(dialog).Contains(Strings.Mtif_ResolutionMismatchOutOfBounds, StringComparison.Ordinal));

            var buttons = GetButtons(dialog);
            Assert.Equal(3, buttons.Length);
            AssertButton(buttons[0], Strings.Mtif_CancelImport, isCancel: true, hasPrimary: false, hasDanger: false);
            AssertButton(buttons[1], Strings.Mtif_ScaleToFit, isCancel: false, hasPrimary: true, hasDanger: false);
            AssertButton(buttons[2], Strings.Mtif_OriginalPosition, isCancel: false, hasPrimary: false, hasDanger: false);
            Assert.True(buttons[0].IsFocused);

            ClickButton(buttons[1]);
            Assert.Equal(MtifGeometryMode.ScaleToFit, await CompleteDialogAsync(scaleTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var originalTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            ClickButton(GetButton(dialog, Strings.Mtif_OriginalPosition));
            Assert.Equal(MtifGeometryMode.Original, await CompleteDialogAsync(originalTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var cancelTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            ClickButton(GetButton(dialog, Strings.Mtif_CancelImport));
            Assert.Null(await CompleteDialogAsync(cancelTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var escTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            PressKey(dialog, Key.Escape, PhysicalKey.Escape);
            Assert.Null(await CompleteDialogAsync(escTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var enterTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            Assert.Null(await CompleteDialogAsync(enterTask, dialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmConflictAsyncFormatsCountsAndOptionalNumberConflictMarksReplaceDanger(bool hasNumberConflict)
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            var comparison = new MtifImportComparison(
                "same.png",
                "same.png",
                new TraceCanvas(800, 600),
                new TraceCanvas(800, 600),
                IncomingCount: 5,
                ExistingCount: 3,
                HasNumberConflict: hasNumberConflict);

            string expectedMessage = string.Format(
                CultureInfo.CurrentCulture,
                CompositeFormat.Parse(Strings.Mtif_ConflictMessage),
                comparison.ExistingCount,
                comparison.IncomingCount);
            if (hasNumberConflict)
                expectedMessage += "\n\n" + Strings.Mtif_NumberConflict;

            var appendTask = dialogs.ConfirmConflictAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);

            Assert.Equal(Strings.Mtif_ConflictTitle, GetTitle(dialog));
            Assert.Equal(expectedMessage, GetBodyText(dialog));
            Assert.Equal(hasNumberConflict, GetBodyText(dialog).Contains(Strings.Mtif_NumberConflict, StringComparison.Ordinal));

            var buttons = GetButtons(dialog);
            Assert.Equal(3, buttons.Length);
            AssertButton(buttons[0], Strings.Confirm_Cancel, isCancel: true, hasPrimary: false, hasDanger: false);
            AssertButton(buttons[1], Strings.Mtif_Append, isCancel: false, hasPrimary: true, hasDanger: false);
            AssertButton(buttons[2], Strings.Mtif_Replace, isCancel: false, hasPrimary: false, hasDanger: true);
            Assert.True(buttons[0].IsFocused);

            ClickButton(buttons[1]);
            Assert.Equal(MtifMergeMode.Append, await CompleteDialogAsync(appendTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var replaceTask = dialogs.ConfirmConflictAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            ClickButton(GetButton(dialog, Strings.Mtif_Replace));
            Assert.Equal(MtifMergeMode.Replace, await CompleteDialogAsync(replaceTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var enterTask = dialogs.ConfirmConflictAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            Assert.Null(await CompleteDialogAsync(enterTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var closeTask = dialogs.ConfirmConflictAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(await CompleteDialogAsync(closeTask, dialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmResolutionMismatchAsyncSourceReplacementFormatsMessageAndReturnsSelectedMode(bool hasOutOfBounds)
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            var comparison = new SourceReplacementComparison(
                "old-base.png",
                "new-base.png",
                new TraceCanvas(800, 600),
                new TraceCanvas(400, 600),
                AnnotationCount: 2,
                HasOutOfBoundsAnnotations: hasOutOfBounds);

            string expectedMessage = string.Format(
                CultureInfo.CurrentCulture,
                CompositeFormat.Parse(Strings.ReplaceSource_ResolutionMismatchMessage),
                comparison.OldSourceFileName,
                comparison.OldCanvas.Width,
                comparison.OldCanvas.Height,
                comparison.NewSourceFileName,
                comparison.NewCanvas.Width,
                comparison.NewCanvas.Height,
                comparison.ScaleFactor);
            if (hasOutOfBounds)
                expectedMessage += "\n\n" + Strings.ReplaceSource_ResolutionMismatchOutOfBounds;

            var scaleTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);

            Assert.Equal(Strings.ReplaceSource_ResolutionMismatchTitle, GetTitle(dialog));
            Assert.Equal(expectedMessage, GetBodyText(dialog));
            Assert.Equal(hasOutOfBounds, GetBodyText(dialog).Contains(Strings.ReplaceSource_ResolutionMismatchOutOfBounds, StringComparison.Ordinal));

            var buttons = GetButtons(dialog);
            Assert.Equal(3, buttons.Length);
            AssertButton(buttons[0], Strings.ReplaceSource_Cancel, isCancel: true, hasPrimary: false, hasDanger: false);
            AssertButton(buttons[1], Strings.ReplaceSource_ScaleToFit, isCancel: false, hasPrimary: true, hasDanger: false);
            AssertButton(buttons[2], Strings.ReplaceSource_OriginalPosition, isCancel: false, hasPrimary: false, hasDanger: false);
            Assert.True(buttons[0].IsFocused);

            ClickButton(buttons[1]);
            Assert.Equal(MtifGeometryMode.ScaleToFit, await CompleteDialogAsync(scaleTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var originalTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            ClickButton(GetButton(dialog, Strings.ReplaceSource_OriginalPosition));
            Assert.Equal(MtifGeometryMode.Original, await CompleteDialogAsync(originalTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            var escTask = dialogs.ConfirmResolutionMismatchAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<MtifChoiceDialog<MtifGeometryMode?>>(owner);
            PressKey(dialog, Key.Escape, PhysicalKey.Escape);
            Assert.Null(await CompleteDialogAsync(escTask, dialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaFact]
    public async Task ShowFailureAsyncDisplaysSingleConfirmButtonAndClosesCleanly()
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var failureTask = MtifDialogs.ShowFailureAsync(owner, "导入失败", "批注文件已损坏。", CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<SaveChoiceDialog<bool>>(owner);

            Assert.Equal("导入失败", GetTitle(dialog));
            Assert.Equal("批注文件已损坏。", GetBodyText(dialog));

            var button = Assert.Single(GetButtons(dialog));
            Assert.Equal(Strings.Browser_Confirm, button.Content);
            Assert.Contains("primary", button.Classes);
            Assert.True(button.IsFocused);

            ClickButton(button);
            await CompleteDialogAsync(failureTask, dialog);
            Assert.Empty(owner.OwnedWindows);

            var escTask = MtifDialogs.ShowFailureAsync(owner, "失败", "详情", CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            dialog = GetDialog<SaveChoiceDialog<bool>>(owner);
            PressKey(dialog, Key.Escape, PhysicalKey.Escape);
            await CompleteDialogAsync(escTask, dialog);
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaFact]
    public async Task DialogsHonorPreCancelledAndActiveCancellationTokens()
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            var dialogs = new MtifDialogs(owner);
            var mtifComparison = new MtifImportComparison("a.png", "b.png", new(100, 100), new(200, 200), 1, 1);
            var replaceComparison = new SourceReplacementComparison("a.png", "b.png", new(100, 100), new(200, 200), 1);

            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.ConfirmOverwriteAsync("a.mtif", preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.PickImportFileAsync(Path.GetTempPath(), preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.ConfirmFileNameMismatchAsync(mtifComparison, preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.ConfirmResolutionMismatchAsync(mtifComparison, preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.ConfirmConflictAsync(mtifComparison, preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.PickSourceImageAsync(Path.GetTempPath(), preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                dialogs.ConfirmResolutionMismatchAsync(replaceComparison, preCancelled.Token));
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                MtifDialogs.ShowFailureAsync(owner, "标题", "内容", preCancelled.Token));
            Assert.Empty(owner.OwnedWindows);

            using var activeOverwrite = new CancellationTokenSource();
            var overwriteTask = dialogs.ConfirmOverwriteAsync("a.mtif", activeOverwrite.Token);
            Dispatcher.UIThread.RunJobs();
            var overwriteDialog = GetDialog<MtifChoiceDialog<bool>>(owner);
            activeOverwrite.Cancel();
            Dispatcher.UIThread.RunJobs();
            Assert.False(await CompleteDialogAsync(overwriteTask, overwriteDialog));
            Assert.Empty(owner.OwnedWindows);

            using var activeConflict = new CancellationTokenSource();
            var conflictTask = dialogs.ConfirmConflictAsync(mtifComparison, activeConflict.Token);
            Dispatcher.UIThread.RunJobs();
            var conflictDialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            activeConflict.Cancel();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(await CompleteDialogAsync(conflictTask, conflictDialog));
            Assert.Empty(owner.OwnedWindows);

            using var activeFailure = new CancellationTokenSource();
            var failureTask = MtifDialogs.ShowFailureAsync(owner, "标题", "内容", activeFailure.Token);
            Dispatcher.UIThread.RunJobs();
            var failureDialog = GetDialog<SaveChoiceDialog<bool>>(owner);
            activeFailure.Cancel();
            Dispatcher.UIThread.RunJobs();
            await CompleteDialogAsync(failureTask, failureDialog);
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    [AvaloniaFact]
    public async Task MtifChoiceDialogEnterActivatesCurrentlyFocusedActionButtonAndFallsBackWhenNoCancelButton()
    {
        using var motion = new MotionOverride(true);
        var owner = CreateOwner();
        try
        {
            // 1. Moving focus to Append and pressing Enter selects Append (not Replace), since IsDefault is false.
            var dialogs = new MtifDialogs(owner);
            var comparison = new MtifImportComparison("a.png", "a.png", new(100, 100), new(100, 100), 1, 1);
            var focusedEnterTask = dialogs.ConfirmConflictAsync(comparison, CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var dialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            var appendButton = GetButton(dialog, Strings.Mtif_Append);
            PressKey(dialog, Key.Tab, PhysicalKey.Tab);
            Assert.Same(appendButton, dialog.FocusManager?.GetFocusedElement());
            Assert.True(appendButton.IsFocused);
            PressKey(dialog, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(MtifMergeMode.Append, await CompleteDialogAsync(focusedEnterTask, dialog));
            Assert.Empty(owner.OwnedWindows);

            // 2. When no choice matches cancelValue, initial focus falls back to buttons[0].
            // Without an IsCancel button, Escape is a no-op; closing the window still resolves to cancelValue.
            var fallbackTask = MtifChoiceDialog<MtifMergeMode?>.ShowAsync(
                owner,
                Strings.Mtif_ConflictTitle,
                "无取消按钮回退",
                [
                    (Strings.Mtif_Append, MtifMergeMode.Append),
                    (Strings.Mtif_Replace, MtifMergeMode.Replace)
                ],
                cancelValue: null,
                tone: DialogTone.Warning,
                hasDangerValue: false,
                dangerValue: null,
                ct: CancellationToken.None);
            Dispatcher.UIThread.RunJobs();
            var fallbackDialog = GetDialog<MtifChoiceDialog<MtifMergeMode?>>(owner);
            var fallbackButtons = GetButtons(fallbackDialog);
            Assert.Equal(2, fallbackButtons.Length);
            AssertButton(fallbackButtons[0], Strings.Mtif_Append, isCancel: false, hasPrimary: false, hasDanger: false);
            AssertButton(fallbackButtons[1], Strings.Mtif_Replace, isCancel: false, hasPrimary: true, hasDanger: false);
            Assert.True(fallbackButtons[0].IsFocused);

            PressKey(fallbackDialog, Key.Escape, PhysicalKey.Escape);
            Assert.True(fallbackDialog.IsVisible);
            Assert.Contains(fallbackDialog, owner.OwnedWindows);
            Assert.False(fallbackTask.IsCompleted);

            fallbackDialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(await CompleteDialogAsync(fallbackTask, fallbackDialog));
            Assert.Empty(owner.OwnedWindows);
        }
        finally
        {
            CloseOwnedAndOwner(owner);
        }
    }

    private static async Task<T> CompleteDialogAsync<T>(Task<T> task, Window dialog)
    {
        if (!task.IsCompleted)
        {
            if (dialog.IsVisible)
            {
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
            }

            throw new Xunit.Sdk.XunitException("对话框未在禁用动画下同步关闭，任务仍处于未完成状态。");
        }

        return await task;
    }

    private static async Task CompleteDialogAsync(Task task, Window dialog)
    {
        if (!task.IsCompleted)
        {
            if (dialog.IsVisible)
            {
                dialog.Close();
                Dispatcher.UIThread.RunJobs();
            }

            throw new Xunit.Sdk.XunitException("对话框未在禁用动画下同步关闭，任务仍处于未完成状态。");
        }

        await task;
    }

    private static Window CreateOwner()
    {
        var owner = new Window { Width = 800, Height = 600 };
        owner.Show();
        Dispatcher.UIThread.RunJobs();
        return owner;
    }

    private static void CloseOwnedAndOwner(Window owner)
    {
        foreach (var child in owner.OwnedWindows.ToArray())
        {
            if (child.IsVisible)
                child.Close();
        }

        owner.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static T GetDialog<T>(Window owner) where T : Window =>
        Assert.IsType<T>(Assert.Single(owner.OwnedWindows));

    private static string GetTitle(DialogWindow dialog) =>
        dialog.GetVisualDescendants().OfType<TextBlock>()
            .Single(text => text.Classes.Contains("dialog-title")).Text ?? string.Empty;

    private static string GetBodyText(DialogWindow dialog)
    {
        var scrollViewer = dialog.GetVisualDescendants().OfType<ScrollViewer>()
            .Single(sv => sv.Name == "DialogBody");
        var border = Assert.IsType<Border>(scrollViewer.Content);
        var text = Assert.IsType<TextBlock>(border.Child);
        return text.Text ?? string.Empty;
    }

    private static Button[] GetButtons(DialogWindow dialog) =>
        dialog.GetVisualDescendants().OfType<Button>().ToArray();

    private static Button GetButton(DialogWindow dialog, string label) =>
        GetButtons(dialog).Single(button => Equals(button.Content, label));

    private static void AssertButton(Button button, string expectedLabel, bool isCancel, bool hasPrimary, bool hasDanger)
    {
        Assert.Equal(expectedLabel, button.Content);
        Assert.False(button.IsDefault);
        Assert.Equal(isCancel, button.IsCancel);
        Assert.Equal(hasPrimary, button.Classes.Contains("primary"));
        Assert.Equal(hasDanger, button.Classes.Contains("danger"));
    }

    private static void ClickButton(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressKey(Window window, Key key, PhysicalKey physicalKey)
    {
        window.KeyPress(key, RawInputModifiers.None, physicalKey, "");
        if (window.IsVisible)
            window.KeyRelease(key, RawInputModifiers.None, physicalKey, "");
        Dispatcher.UIThread.RunJobs();
    }
}
