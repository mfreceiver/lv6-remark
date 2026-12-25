using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>Headless UI and end-to-end round-trip tests for <c>.mtif</c> menus, drag-drop routing, and save/reopen.</summary>
public sealed class MtifWindowTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lv6-mtif-window-{Guid.NewGuid():N}");

    public MtifWindowTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [AvaloniaFact]
    public void EditorToolbar_ContainsMtifMenuWithImportAndExportItemsAndAccessibilityNames()
    {
        var editor = new EditorWindow();
        try
        {
            editor.Show();
            var builtIn = Assert.Single(editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var button = builtIn.FindControl<Button>("MtifMenuButton");
            Assert.NotNull(button);
            Assert.Equal(Strings.Mtif_Menu, AutomationProperties.GetName(button));
            var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
            var items = flyout.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(3, items.Length);
            Assert.Equal("OpenHistoryMenuItem", items[2].Name);
            Assert.Equal(Strings.Output_History, items[2].Header);
            Assert.Equal(Strings.Output_History, AutomationProperties.GetName(items[2]));
            Assert.Equal("ImportMtifMenuItem", items[0].Name);
            Assert.Equal("ExportMtifMenuItem", items[1].Name);
            Assert.Equal(Strings.Mtif_Import, items[0].Header);
            Assert.Equal(Strings.Mtif_Export, items[1].Header);

            var replaceButton = builtIn.FindControl<Button>("ReplaceSourceButton");
            Assert.NotNull(replaceButton);
            Assert.Equal(Strings.ReplaceSource_Menu, AutomationProperties.GetName(replaceButton));
            Assert.Same(editor.Model.ReplaceSourceCommand, replaceButton.Command);
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public void BrowserEntryMenu_ShowsExportMtifForFtifAndOmitsForPng()
    {
        var browser = new BrowserWindow();
        try
        {
            var (ftifMenu, _) = BrowserEntryMenu.Create(browser, Path.Combine(_folder, "sample.ftif"));
            var mtifItem = ftifMenu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Name == "ExportMtifMenuItem");
            Assert.NotNull(mtifItem);
            Assert.Equal(Strings.Mtif_Export, mtifItem.Header);

            var (pngMenu, _) = BrowserEntryMenu.Create(browser, Path.Combine(_folder, "sample.png"));
            Assert.DoesNotContain(pngMenu.Items.OfType<MenuItem>(), item => item.Name == "ExportMtifMenuItem");
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaFact]
    public async Task EditorDrop_RoutesSingleMtifToImportAndRejectsNoImageOrMixedDropsWithoutNavigation()
    {
        var editor = new EditorWindow();
        var navigated = new List<(NavigationReason Reason, string? Path)>();
        var imported = new List<string>();
        editor.ConfigureNavigation((reason, path) =>
        {
            navigated.Add((reason, path));
            return Task.CompletedTask;
        });
        editor.ConfigureMtifDrop(path =>
        {
            imported.Add(path);
            return Task.CompletedTask;
        });

        try
        {
            string mtif1 = Path.Combine(_folder, "a.mtif");
            string mtif2 = Path.Combine(_folder, "b.MTIF");
            string png = Path.Combine(_folder, "photo.png");
            File.WriteAllText(mtif1, "{}");
            File.WriteAllText(mtif2, "{}");
            File.WriteAllText(png, "");

            // 1. No image open -> drop single .mtif rejected without navigation.
            await RaiseDropAsync(editor, [mtif1]);
            Assert.Empty(navigated);
            Assert.Empty(imported);

            // 2. Open image state -> single .mtif goes to import handler.
            editor.Model.SyncImageDimensions(100, 100);
            await RaiseDropAsync(editor, [mtif1]);
            Assert.Empty(navigated);
            Assert.Equal([mtif1], imported);

            // 3. Multiple .mtif -> rejected without navigation or import.
            await RaiseDropAsync(editor, [mtif1, mtif2]);
            Assert.Empty(navigated);
            Assert.Single(imported);

            // 4. Mixed .mtif + .png -> rejected without navigation or import.
            await RaiseDropAsync(editor, [mtif1, png]);
            Assert.Empty(navigated);
            Assert.Single(imported);

            // 5. Single normal .png -> existing NavigationReason.Drop path unchanged.
            await RaiseDropAsync(editor, [png]);
            Assert.Equal([(NavigationReason.Drop, png)], navigated);
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public async Task EditorDragAndDrop_DirectoryNamedArchiveMtif_RoutesToOpenFolder()
    {
        var editor = new EditorWindow();
        var navigated = new List<(NavigationReason Reason, string? Path)>();
        var imported = new List<string>();
        editor.ConfigureNavigation((reason, path) =>
        {
            navigated.Add((reason, path));
            return Task.CompletedTask;
        });
        editor.ConfigureMtifDrop(path =>
        {
            imported.Add(path);
            return Task.CompletedTask;
        });

        try
        {
            editor.Model.SyncImageDimensions(100, 100);
            string dirPath = Path.Combine(_folder, "archive.mtif");
            Directory.CreateDirectory(dirPath);

            using var folder = await editor.StorageProvider.TryGetFolderFromPathAsync(dirPath);
            Assert.NotNull(folder);

            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(folder));

            var dragOver = new DragEventArgs(DragDrop.DragOverEvent, transfer, editor, default, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.None
            };
            editor.RaiseEvent(dragOver);
            Assert.Equal(DragDropEffects.Copy, dragOver.DragEffects);

            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, editor, default, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy
            };
            editor.RaiseEvent(drop);
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(imported);
            Assert.Equal([(NavigationReason.OpenFolder, dirPath)], navigated);
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public void MtifMenuButton_ClickingOrOpeningDuringActiveTextEdit_PreservesEditorRevisionAndUndoStack()
    {
        var editor = new EditorWindow { Width = 1280, Height = 800 };
        try
        {
            var pixels = CreatePixels(200, 150, 40, 80, 120);
            var doc = new ImportedDocument(new ImageInfo(200, 150, 0, null), Path.Combine(_folder, "clean.ftif"),
                pixels, [], new Dpi(96, 96), false, false, false, null);
            editor.Show();
            editor.Workspace.InstallDocument(editor.Model, doc);
            var existingText = new TextAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(20, 20),
                EndPoint = new SKPoint(120, 60),
                Text = "原有文字"
            };
            editor.Workspace.RestoreAnnotations([existingText]);
            Dispatcher.UIThread.RunJobs();

            var builtIn = Assert.Single(editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var button = builtIn.FindControl<Button>("MtifMenuButton")!;
            var replaceButton = builtIn.FindControl<Button>("ReplaceSourceButton")!;
            var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
            var items = flyout.Items.OfType<MenuItem>().ToArray();

            // Normally focusable and reachable/operable via keyboard using the real ImportMtifCommand binding.
            Assert.True(button.Focusable);
            Assert.True(replaceButton.Focusable);
            Assert.All(items, item => Assert.True(item.Focusable));

            int importInvocations = 0;
            editor.Model.ConfigureMtif(
                () =>
                {
                    importInvocations++;
                    return Task.CompletedTask;
                },
                () => Task.CompletedTask,
                () => true,
                () => true);
            editor.Model.ConfigureReplaceSource(() => Task.CompletedTask, () => true);
            editor.Model.RefreshMtifCommands();
            Dispatcher.UIThread.RunJobs();

            button.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsFocused);

            editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            editor.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Dispatcher.UIThread.RunJobs();
            Assert.True(flyout.IsOpen);

            Assert.True(items[0].IsFocused || items[0].IsSelected,
                $"Expected ImportMtifMenuItem to be focused after opening flyout (focused={editor.FocusManager?.GetFocusedElement()?.GetType().Name}, enabled={items[0].IsEffectivelyEnabled}).");
            editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            editor.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, importInvocations);
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();

            // Start inline text editing via real double-click on the text annotation.
            editor.Model.ActiveTool = EditorTool.Select;
            var textControl = Assert.Single(editor.Workspace.GetVisualDescendants().OfType<OutlinedTextControl>());
            var textCenter = textControl.TranslatePoint(new Point(textControl.Bounds.Width / 2, textControl.Bounds.Height / 2), editor)!.Value;
            editor.MouseDown(textCenter, MouseButton.Left, RawInputModifiers.None);
            editor.MouseUp(textCenter, MouseButton.Left, RawInputModifiers.None);
            editor.MouseDown(textCenter, MouseButton.Left, RawInputModifiers.None);
            editor.MouseUp(textCenter, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            var edit = Assert.Single(editor.Workspace.GetVisualDescendants().OfType<AnnotationTextBox>());
            Assert.True(edit.IsFocused);
            // Disabled from focus traversal only while inline text editing is active.
            Assert.False(button.Focusable);
            Assert.False(replaceButton.Focusable);
            Assert.All(items, item => Assert.False(item.Focusable));
            edit.Text = "正在输入";

            long revBefore = editor.Workspace.EditorCore.Revision;
            bool canUndoBefore = editor.Workspace.EditorCore.CanUndo;
            bool canRedoBefore = editor.Workspace.EditorCore.CanRedo;
            bool dirtyBefore = editor.Model.IsDirty;

            // Real mouse click on MtifMenuButton.
            var btnCenter = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), editor)!.Value;
            editor.MouseDown(btnCenter, MouseButton.Left, RawInputModifiers.None);
            editor.MouseUp(btnCenter, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(edit.Parent);
            Assert.True(edit.IsFocused);
            Assert.False(flyout.IsOpen);
            Assert.Equal(revBefore, editor.Workspace.EditorCore.Revision);
            Assert.Equal(canUndoBefore, editor.Workspace.EditorCore.CanUndo);
            Assert.Equal(canRedoBefore, editor.Workspace.EditorCore.CanRedo);
            Assert.Equal(dirtyBefore, editor.Model.IsDirty);
            Assert.Equal(Strings.Save_ActiveEdit, editor.Model.NotificationMessage);

            // Also verify programmatic flyout opening is blocked without committing edit.
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(edit.Parent);
            Assert.True(edit.IsFocused);
            Assert.False(flyout.IsOpen);
            Assert.Equal(revBefore, editor.Workspace.EditorCore.Revision);
            Assert.Equal(canUndoBefore, editor.Workspace.EditorCore.CanUndo);
            Assert.Equal(canRedoBefore, editor.Workspace.EditorCore.CanRedo);

            // Exiting inline text edit restores keyboard focusability.
            editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            editor.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(edit.Parent);
            Assert.True(button.Focusable);
            Assert.True(replaceButton.Focusable);
            Assert.All(items, item => Assert.True(item.Focusable));
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplaceSourceButtonDisabledWhenNoDocumentReadOnlyOrSaving()
    {
        var editor = new EditorWindow { Width = 1280, Height = 800 };
        try
        {
            editor.Show();
            Dispatcher.UIThread.RunJobs();

            var builtIn = Assert.Single(editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var replaceButton = builtIn.FindControl<Button>("ReplaceSourceButton")!;

            var saveGate = new TaskCompletionSource<SaveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionHolder = new SingleSession(null!);
            editor.Model.ConfigureReplaceSource(() => Task.CompletedTask, () => true);
            editor.Model.ConfigurePersistence(
                new DeferredSaveService(saveGate.Task),
                null,
                () => sessionHolder.Active);
            Dispatcher.UIThread.RunJobs();

            // 1. No document open.
            Assert.False(editor.Model.CanReplaceSource);
            Assert.False(replaceButton.IsEffectivelyEnabled);

            // 2. Active editable document.
            var pixels = CreatePixels(200, 150, 40, 80, 120);
            string path = Path.Combine(_folder, "replace-state.ftif");
            var doc = new ImportedDocument(new ImageInfo(200, 150, 0, null), path,
                pixels, [], new Dpi(96, 96), false, false, true, null);
            editor.Workspace.InstallDocument(editor.Model, doc);
            var saveSession = new SaveSession(Guid.NewGuid(), path, true, false, 1, 1, new FileStamp(0, DateTime.UtcNow));
            sessionHolder.Active = saveSession;
            editor.Model.SetDocumentState(new EditorSession(
                saveSession.Id, path, EntryOrigin.Browser, true, false, 1, 1, new SessionFileStamp(0, DateTime.UtcNow)));
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.Model.CanReplaceSource);
            Assert.True(replaceButton.IsEffectivelyEnabled);

            // 3. Read-only document.
            editor.Model.SetDocumentReadOnly(true);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.Model.CanReplaceSource);
            Assert.False(replaceButton.IsEffectivelyEnabled);

            editor.Model.SetDocumentReadOnly(false);
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.Model.CanReplaceSource);
            Assert.True(replaceButton.IsEffectivelyEnabled);

            // 4. While save is in progress.
            var saveTask = editor.Model.SaveCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.Model.CanReplaceSource);
            Assert.False(replaceButton.IsEffectivelyEnabled);

            saveGate.SetResult(new SaveOutcome.Cancelled());
            await saveTask;
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.Model.CanReplaceSource);
            Assert.True(replaceButton.IsEffectivelyEnabled);
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public async Task EndToEnd_RealSaveService_PreservesBaseRendersCompositeAndThumbnailAndClearsDirty()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var traceCodec = new TraceSerializer();
        var mtifCodec = new MtifSerializer(traceCodec);

        // Save initial clean blue B.ftif (200x150).
        var basePixels = CreatePixels(200, 150, 20, 60, 180);
        string ftifPath = Path.Combine(_folder, "real-save.ftif");
        var initialHeader = new TraceHeader(1, "lv6-remark",
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new TraceSource("real-save.ftif", "RGBA32"),
            new TraceCanvas(200, 150));
        using (var fs = File.Create(ftifPath))
        {
            byte[] emptyTrace = traceCodec.Serialize(new AnnotationTrace(initialHeader, []), limits);
            var plainThumb = PixelBridge.OnWhite(PixelBridge.ResizeThumbnail(basePixels, 256, CancellationToken.None));
            codec.Write(fs, new FtifDocument(basePixels, basePixels, plainThumb, emptyTrace, new Dpi(96, 96), "1.0.0"), CancellationToken.None);
        }

        string plainThumbHash = PixelBridge.OnWhite(PixelBridge.ResizeThumbnail(basePixels, 256, CancellationToken.None)).ComputeSha256();

        // Prepare .mtif with a bright red filled rectangle covering the center.
        Guid rectId = Guid.NewGuid();
        Guid lineId = Guid.NewGuid();
        string mtifPath = Path.Combine(_folder, "overlay.mtif");
        var incoming = new AnnotationTrace(initialHeader,
        [
            new RectangleAnnotation
            {
                Id = rectId,
                StartPoint = new SKPoint(40, 30),
                EndPoint = new SKPoint(160, 120),
                StrokeColor = "#FFFF0000",
                FillColor = "#FFFF0000",
                StrokeWidth = 6
            },
            new LineAnnotation
            {
                Id = lineId,
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(190, 140),
                StrokeColor = "#FF00FF00",
                StrokeWidth = 4
            }
        ]);
        File.WriteAllBytes(mtifPath, mtifCodec.Serialize(incoming, limits));

        var editor = new EditorWindow { Width = 800, Height = 600 };
        try
        {
            editor.Show();
            using var readInitial = File.OpenRead(ftifPath);
            var loaded = codec.Read(readInitial, CancellationToken.None);
            string baseHash = loaded.BaseImage!.ComputeSha256();
            var doc = new ImportedDocument(
                new ImageInfo(200, 150, 0, null),
                ftifPath,
                loaded.BaseImage!,
                [],
                loaded.Dpi,
                FlatReadOnly: false,
                NeedsCompositeRebuild: false,
                IsFtifProject: true,
                initialHeader);

            editor.Workspace.InstallDocument(editor.Model, doc);
            long initialRev = editor.Workspace.EditorCore.Revision;
            var openingStamp = new SaveFileSystem().GetStamp(ftifPath)!.Value;
            var sessionStamp = new SessionFileStamp(openingStamp.Length, openingStamp.LastWriteTimeUtc);
            var session = new SingleSession(
                new SaveSession(Guid.NewGuid(), ftifPath, true, false, initialRev, initialRev, openingStamp),
                committed => editor.Model.ApplyCommittedDocument(committed.Path, committed.IsDirty));
            editor.Model.SetDocumentState(new EditorSession(session.Active!.Id, ftifPath, EntryOrigin.Browser, true, false, initialRev, initialRev, sessionStamp));
            editor.Workspace.DocumentRevisionChanged += rev =>
            {
                session.Active = session.Active! with { Revision = rev };
                editor.Model.SetDocumentState(new EditorSession(session.Active.Id, session.Active.Path,
                    EntryOrigin.Browser, session.Active.IsFtifProject, session.Active.FlatReadOnly, session.Active.Revision,
                    session.Active.SavedRevision, sessionStamp));
            };
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.Model.IsDirty);

            var importService = new MtifImportService(
                new DocumentOperationGate(),
                editor.Workspace.CreateMtifImportTarget(session, () => doc),
                new ScriptedImportDialogs(MtifGeometryMode.Original, MtifMergeMode.Replace),
                mtifCodec, traceCodec, limits);
            var imported = Assert.IsType<MtifImportOutcome.Imported>(await importService.ImportAsync(mtifPath, CancellationToken.None));
            Assert.Equal(2, imported.AnnotationCount);
            Dispatcher.UIThread.RunJobs();
            Assert.True(editor.Model.IsDirty);

            var capture = editor.Workspace.CreateDocumentCapture(
                session, () => doc, editor.Workspace.TryCommitActiveEditAsync, traceCodec, limits, "1.0.0");
            var saveService = new SaveService(
                new DocumentOperationGate(),
                session,
                new FakeSaveDialogs(),
                capture,
                codec,
                traceCodec,
                limits,
                "1.0.0",
                lockEditor: editor.Workspace.LockPersistenceEditing);

            var saveOutcome = await saveService.SaveAsync(new SaveRequest(session.Active!.Id, SaveIntent.Save), CancellationToken.None);
            Assert.True(saveOutcome is SaveOutcome.Committed, saveOutcome is SaveOutcome.Failed f ? f.UserMessage : saveOutcome.ToString());
            var saveResult = (SaveOutcome.Committed)saveOutcome;
            Assert.Equal(ftifPath, saveResult.FtifPath);
            Assert.False(session.Active.IsDirty);
            Assert.False(editor.Model.IsDirty);

            // Reopen and verify base image, annotations, composite pixels, and thumbnail.
            using var reopenedStream = File.OpenRead(ftifPath);
            var reopened = codec.Read(reopenedStream, CancellationToken.None);
            Assert.Equal(FtifState.Editable, reopened.State);
            Assert.Equal(baseHash, reopened.BaseImage!.ComputeSha256());

            var reopenedTrace = traceCodec.Deserialize(reopened.TraceUtf8, new TraceCanvas(200, 150), limits);
            Assert.Equal([rectId, lineId], reopenedTrace.Annotations.Select(a => a.Id).ToArray());

            Assert.NotNull(reopened.Composite);
            Assert.NotEqual(baseHash, reopened.Composite!.ComputeSha256());
            using var compBitmap = PixelBridge.ToBitmap(reopened.Composite);
            var rectPixel = compBitmap.GetPixel(60, 75);
            Assert.True(rectPixel.Red > 200 && rectPixel.Green < 50 && rectPixel.Blue < 50,
                $"Expected red rectangle pixel at (60,75), got {rectPixel}.");
            // Line is second in array order and passes directly through the center (100,75) on top of the rectangle.
            var linePixel = compBitmap.GetPixel(100, 75);
            Assert.True(linePixel.Green > 200 && linePixel.Red < 50 && linePixel.Blue < 50,
                $"Expected green line pixel on top at center (100,75), got {linePixel}.");
            using var baseBitmap = PixelBridge.ToBitmap(reopened.BaseImage!);
            var baseCenterColor = baseBitmap.GetPixel(100, 75);
            Assert.True(baseCenterColor.Blue > 150 && baseCenterColor.Red < 50,
                $"Expected untouched blue base pixel at center, got {baseCenterColor}.");

            Assert.NotNull(reopened.Thumbnail);
            var expectedThumb = PixelBridge.OnWhite(
                PixelBridge.Resize(reopened.Composite!, 256, CancellationToken.None),
                CancellationToken.None);
            Assert.Equal(expectedThumb.ComputeSha256(), reopened.Thumbnail!.ComputeSha256());
            Assert.NotEqual(plainThumbHash, reopened.Thumbnail!.ComputeSha256());
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public async Task MtifChoiceDialog_DefaultsFocusToCancel_AndReturnsCancelOnEscapeAndClose()
    {
        var owner = new Window { Width = 640, Height = 480 };
        owner.Show();
        try
        {
            // 1. Default focus is on Cancel and Escape returns cancelValue.
            Task<MtifMergeMode?> escTask = MtifChoiceDialog<MtifMergeMode?>.ShowAsync(
                owner,
                Strings.Mtif_ConflictTitle,
                "conflict",
                [
                    (Strings.Confirm_Cancel, null),
                    (Strings.Mtif_Append, MtifMergeMode.Append),
                    (Strings.Mtif_Replace, MtifMergeMode.Replace)
                ],
                cancelValue: null,
                tone: DialogTone.Warning,
                hasDangerValue: true,
                dangerValue: MtifMergeMode.Replace,
                ct: CancellationToken.None);
            Dispatcher.UIThread.RunJobs();

            var escDialog = Assert.IsType<MtifChoiceDialog<MtifMergeMode?>>(Assert.Single(owner.OwnedWindows));
            var cancelButton = escDialog.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, Strings.Confirm_Cancel));
            Assert.True(cancelButton.IsFocused);
            escDialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            escDialog.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Dispatcher.UIThread.RunJobs();
            Assert.Null(await escTask);

            // 2. Closing via titlebar returns cancelValue.
            Task<bool> closeTask = MtifChoiceDialog<bool>.ShowAsync(
                owner,
                Strings.Mtif_OverwriteFileTitle,
                "overwrite",
                [(Strings.Confirm_Cancel, false), (Strings.Mtif_Overwrite, true)],
                cancelValue: false,
                tone: DialogTone.Danger,
                hasDangerValue: true,
                dangerValue: true,
                ct: CancellationToken.None);
            Dispatcher.UIThread.RunJobs();

            var closeDialog = Assert.IsType<MtifChoiceDialog<bool>>(Assert.Single(owner.OwnedWindows));
            closeDialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(await closeTask);
        }
        finally
        {
            owner.Close();
        }
    }

    [AvaloniaFact]
    public async Task EndToEnd_AppendWithStepNumberConflict_SavesAndReopensCleanly()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var traceCodec = new TraceSerializer();
        var mtifCodec = new MtifSerializer(traceCodec);

        string sourceMtif = Path.Combine(_folder, "steps.mtif");
        var incoming = new AnnotationTrace(
            new TraceHeader(1, "lv6-remark",
                new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                new TraceSource("target.png", "RGBA32"),
                new TraceCanvas(200, 200)),
            [
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 1, StartPoint = new(40, 40) },
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 2, StartPoint = new(80, 40) },
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 5, StartPoint = new(120, 40) }
            ]);
        File.WriteAllBytes(sourceMtif, mtifCodec.Serialize(incoming, limits));

        var pixels = CreatePixels(200, 200, 120, 120, 120);
        var doc = new ImportedDocument(new ImageInfo(200, 200, 0, null), Path.Combine(_folder, "target.png"),
            pixels, [], new Dpi(96, 96), false, false, false, null);
        var editor = new EditorWindow();
        try
        {
            editor.Workspace.InstallDocument(editor.Model, doc);
            editor.Workspace.RestoreAnnotations(
            [
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 1, StartPoint = new(10, 10) },
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 2, StartPoint = new(50, 10) },
                new NumberAnnotation { Id = Guid.NewGuid(), Number = 3, StartPoint = new(90, 10) }
            ]);
            long rev = editor.Workspace.EditorCore.Revision;
            var session = new SingleSession(new SaveSession(Guid.NewGuid(), doc.Path, false, false, rev, rev, new FileStamp(0, DateTime.UtcNow)));
            var importTarget = editor.Workspace.CreateMtifImportTarget(session, () => doc);
            var importService = new MtifImportService(new DocumentOperationGate(), importTarget,
                new ScriptedImportDialogs(MtifGeometryMode.Original, MtifMergeMode.Append),
                mtifCodec, traceCodec, limits);

            var outcome = Assert.IsType<MtifImportOutcome.Imported>(await importService.ImportAsync(sourceMtif, CancellationToken.None));
            Assert.Equal(2, outcome.AdjustedNumberCount);
            Assert.Equal([1, 2, 3, 6, 7, 5],
                editor.Workspace.EditorCore.Annotations.Cast<NumberAnnotation>().Select(n => n.Number).ToArray());

            string savedPath = Path.Combine(_folder, "merged.ftif");
            var header = new TraceHeader(1, "lv6-remark", incoming.Header.CreatedAt, DateTimeOffset.UtcNow,
                new TraceSource("target.png", "RGBA32"), new TraceCanvas(200, 200));
            byte[] trace = traceCodec.Serialize(new AnnotationTrace(header, editor.Workspace.EditorCore.GetAnnotationsSnapshotForPersistence()), limits);
            using (var fs = File.Create(savedPath))
                codec.Write(fs, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels), trace, new Dpi(96, 96), "1.0.0"), CancellationToken.None);

            using var read = File.OpenRead(savedPath);
            var reopened = codec.Read(read, CancellationToken.None);
            Assert.Equal(FtifState.Editable, reopened.State);
            var reopenedTrace = traceCodec.Deserialize(reopened.TraceUtf8, new TraceCanvas(200, 200), limits);
            Assert.Equal([1, 2, 3, 6, 7, 5], reopenedTrace.Annotations.Cast<NumberAnnotation>().Select(n => n.Number).ToArray());
        }
        finally
        {
            editor.Close();
        }
    }

    [AvaloniaFact]
    public async Task EndToEnd_ExportFromBftif_ScaleImportToC_UndoRedo_SaveAndReopenRoundTrip()
    {
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var traceCodec = new TraceSerializer();
        var mtifCodec = new MtifSerializer(traceCodec);

        string bFtifPath = Path.Combine(_folder, "B.ftif");
        string cFtifPath = Path.Combine(_folder, "C.ftif");

        // 1. Save B.ftif with all 12 annotation types on a 800x600 canvas (header originally A.png).
        var bPixels = CreatePixels(800, 600, 40, 100, 180);
        var twelve = MtifSerializerTests.CreateAllTwelveAnnotations();
        var bHeader = new TraceHeader(1, "lv6-remark",
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
            new TraceSource("A.png", "RGBA32"),
            new TraceCanvas(800, 600));
        byte[] bTrace = traceCodec.Serialize(new AnnotationTrace(bHeader, twelve), limits);
        var bThumb = PixelBridge.OnWhite(PixelBridge.ResizeThumbnail(bPixels, 256, CancellationToken.None));
        using (var fs = File.Create(bFtifPath))
            codec.Write(fs, new FtifDocument(bPixels, bPixels, bThumb, bTrace, new Dpi(96, 96), "1.0.0"), CancellationToken.None);

        // 2. Export B.mtif from B.ftif via MtifExportService (unopened path).
        var exportService = new MtifExportService(
            new DocumentOperationGate(),
            new DummySaveSession(),
            new DummyExportSource(),
            new AlwaysYesExportDialogs(),
            codec, traceCodec, mtifCodec, limits);
        var exported = Assert.IsType<MtifExportOutcome.Exported>(await exportService.ExportPathAsync(bFtifPath, CancellationToken.None));
        Assert.Equal(Path.ChangeExtension(bFtifPath, ".mtif"), exported.TargetPath);

        var parsedMtif = mtifCodec.Deserialize(File.ReadAllBytes(exported.TargetPath), limits);
        Assert.Equal("B.ftif", parsedMtif.Header.Source.FileName);
        Assert.Equal(new TraceCanvas(800, 600), parsedMtif.Header.Canvas);
        Assert.Equal(12, parsedMtif.Annotations.Count);

        // 3. Open differently sized C.png (400x300, scale = 0.5) in EditorView and import scaled.
        var cPixels = CreatePixels(400, 300, 20, 180, 90);
        var cDoc = new ImportedDocument(new ImageInfo(400, 300, 0, null), Path.Combine(_folder, "C.png"),
            cPixels, [], new Dpi(96, 96), false, false, false, null);
        var editor = new EditorWindow();
        try
        {
            editor.Workspace.InstallDocument(editor.Model, cDoc);
            long savedRev = editor.Workspace.EditorCore.Revision;
            var session = new SingleSession(new SaveSession(Guid.NewGuid(), cDoc.Path, false, false, savedRev, savedRev, new FileStamp(0, DateTime.UtcNow)));
            var importTarget = editor.Workspace.CreateMtifImportTarget(session, () => cDoc);
            var importService = new MtifImportService(new DocumentOperationGate(), importTarget,
                new ScriptedImportDialogs(MtifGeometryMode.ScaleToFit, MtifMergeMode.Replace),
                mtifCodec, traceCodec, limits);

            var imported = Assert.IsType<MtifImportOutcome.Imported>(await importService.ImportAsync(exported.TargetPath, CancellationToken.None));
            Assert.Equal(12, imported.AnnotationCount);
            Assert.Equal(12, editor.Workspace.EditorCore.Annotations.Count);
            Assert.Equal(savedRev + 1, editor.Workspace.EditorCore.Revision);

            // Verify geometry scaled 0.5 while styles remained fixed.
            var rect = Assert.IsType<RectangleAnnotation>(editor.Workspace.EditorCore.Annotations[0]);
            Assert.Equal(new SKPoint(5, 10), rect.StartPoint);
            Assert.Equal(new SKPoint(105, 60), rect.EndPoint);
            Assert.Equal(5, rect.StrokeWidth);
            var text = Assert.IsType<TextAnnotation>(editor.Workspace.EditorCore.Annotations[5]);
            Assert.Equal(32, text.FontSize);
            var blur = Assert.IsType<BlurAnnotation>(editor.Workspace.EditorCore.Annotations[9]);
            Assert.Equal(14, blur.Amount);
            Assert.NotNull(blur.EffectBitmap); // rebuilt on target C pixels

            // Undo -> Redo preserves exact batch and Ids.
            var expectedIds = editor.Workspace.EditorCore.Annotations.Select(a => a.Id).ToArray();
            editor.Workspace.EditorCore.Undo();
            Assert.Empty(editor.Workspace.EditorCore.Annotations);
            Assert.Equal(savedRev, editor.Workspace.EditorCore.Revision);
            editor.Workspace.EditorCore.Redo();
            Assert.Equal(expectedIds, editor.Workspace.EditorCore.Annotations.Select(a => a.Id));

            // Save as C.ftif and reopen to verify persistence round-trip.
            var cHeader = new TraceHeader(1, "lv6-remark", bHeader.CreatedAt, DateTimeOffset.UtcNow,
                new TraceSource("C.png", "RGBA32"), new TraceCanvas(400, 300));
            byte[] cTrace = traceCodec.Serialize(new AnnotationTrace(cHeader, editor.Workspace.EditorCore.GetAnnotationsSnapshotForPersistence()), limits);
            var cThumb = PixelBridge.OnWhite(PixelBridge.ResizeThumbnail(cPixels, 256, CancellationToken.None));
            using (var fs = File.Create(cFtifPath))
                codec.Write(fs, new FtifDocument(cPixels, cPixels, cThumb, cTrace, new Dpi(96, 96), "1.0.0"), CancellationToken.None);

            using var readStream = File.OpenRead(cFtifPath);
            var reopened = codec.Read(readStream, CancellationToken.None);
            Assert.Equal(FtifState.Editable, reopened.State);
            var reopenedTrace = traceCodec.Deserialize(reopened.TraceUtf8, new TraceCanvas(400, 300), limits);
            Assert.Equal(expectedIds, reopenedTrace.Annotations.Select(a => a.Id));
        }
        finally
        {
            editor.Close();
        }
    }

    private static PixelBuffer CreatePixels(int width, int height, byte r, byte g, byte b) =>
        new(width, height, PixelLayout.Rgba32Straight,
            Enumerable.Repeat(new byte[] { r, g, b, 255 }, width * height).SelectMany(p => p).ToArray());

    private static async Task RaiseDropAsync(EditorWindow editor, string[] paths)
    {
        var files = new List<IStorageFile>(paths.Length);
        try
        {
            var transfer = new DataTransfer();
            foreach (var path in paths)
            {
                var file = await editor.StorageProvider.TryGetFileFromPathAsync(path);
                Assert.NotNull(file);
                files.Add(file);
                transfer.Add(DataTransferItem.CreateFile(file));
            }
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, editor, default, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy
            };
            editor.RaiseEvent(args);
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();
        }
    }

    private sealed class DummySaveSession : ISaveSession
    {
        public SaveSession? Active => null;
        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp) { }
    }

    [AvaloniaFact]
    public async Task ApplyImport_PostCommitViewModelRefreshFailure_AggregatesErrorsAndStillReportsImported()
    {
        var limits = new FtifLimits();
        var traceCodec = new TraceSerializer();
        var mtifCodec = new MtifSerializer(traceCodec);

        var editor = new EditorWindow { Width = 800, Height = 600 };
        try
        {
            var pixels = CreatePixels(200, 150, 40, 80, 120);
            string path = Path.Combine(_folder, "post-commit.ftif");
            var doc = new ImportedDocument(new ImageInfo(200, 150, 0, null), path,
                pixels, [], new Dpi(96, 96), false, false, true, null);
            editor.Show();
            editor.Workspace.InstallDocument(editor.Model, doc);

            var oldBlur = new BlurAnnotation
            {
                Id = Guid.NewGuid(),
                StartPoint = new SKPoint(10, 10),
                EndPoint = new SKPoint(70, 70),
                Amount = 5
            };
            editor.Workspace.EditorCore.AddAnnotation(oldBlur);
            Assert.NotNull(oldBlur.EffectBitmap);
            long revBefore = editor.Workspace.EditorCore.Revision;
            var session = new SingleSession(new SaveSession(Guid.NewGuid(), path, true, false, revBefore, revBefore, new FileStamp(0, DateTime.UtcNow)));
            var target = editor.Workspace.CreateMtifImportTarget(session, () => doc);

            Action coreFail = () => throw new InvalidOperationException("core-notify-boom");
            System.ComponentModel.PropertyChangedEventHandler vmFail = (_, args) =>
            {
                if (args.PropertyName == nameof(editor.Model.HasAnnotations))
                    throw new InvalidOperationException("vm-refresh-boom");
            };

            editor.Workspace.EditorCore.AnnotationsRestored += coreFail;
            editor.Model.PropertyChanged += vmFail;
            try
            {
                var replacement = new RectangleAnnotation
                {
                    Id = Guid.NewGuid(),
                    StartPoint = new SKPoint(5, 5),
                    EndPoint = new SKPoint(60, 60)
                };
                var stamp = target.CaptureStamp()!;
                var ex = Assert.Throws<Lv6.Remark.Core.Editor.EditorCore.MtifPostCommitNotificationException>(() =>
                    target.ApplyImport(stamp, [replacement]));

                var aggregate = Assert.IsType<AggregateException>(ex.InnerException);
                Assert.Contains(aggregate.InnerExceptions, inner => inner.Message == "core-notify-boom");
                Assert.Contains(aggregate.InnerExceptions, inner => inner.Message == "vm-refresh-boom");
                Assert.Equal(revBefore + 1, editor.Workspace.EditorCore.Revision);
                Assert.Equal([replacement.Id], editor.Workspace.EditorCore.Annotations.Select(a => a.Id));
                Assert.Null(oldBlur.EffectBitmap);

                // Through MtifImportService, the aggregated post-commit failure still returns Imported.
                var header = new TraceHeader(1, "lv6-remark",
                    new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                    new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.FromHours(8)),
                    new TraceSource("post-commit.ftif", "RGBA32"),
                    new TraceCanvas(200, 150));
                byte[] mtifBytes = mtifCodec.Serialize(new AnnotationTrace(header, [new EllipseAnnotation
                {
                    Id = Guid.NewGuid(),
                    StartPoint = new SKPoint(10, 10),
                    EndPoint = new SKPoint(80, 80)
                }]), limits);

                long revBeforeService = editor.Workspace.EditorCore.Revision;
                session.Active = session.Active! with { Revision = revBeforeService };
                var service = new MtifImportService(
                    new DocumentOperationGate(),
                    target,
                    new ScriptedImportDialogs(MtifGeometryMode.Original, MtifMergeMode.Replace),
                    mtifCodec, traceCodec, limits,
                    (_, _) => Task.FromResult(mtifBytes));
                var outcome = Assert.IsType<MtifImportOutcome.Imported>(await service.ImportAsync(Path.Combine(_folder, "x.mtif"), CancellationToken.None));
                Assert.Equal(1, outcome.AnnotationCount);
                Assert.Equal(revBeforeService + 1, editor.Workspace.EditorCore.Revision);
            }
            finally
            {
                editor.Workspace.EditorCore.AnnotationsRestored -= coreFail;
                editor.Model.PropertyChanged -= vmFail;
            }
        }
        finally
        {
            editor.Close();
        }
    }

    private sealed class SingleSession(SaveSession? active, Action<SaveSession>? onCommitted = null) : ISaveSession
    {
        public SaveSession? Active { get; set; } = active;
        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
        {
            if (Active is { } current && current.Id == sessionId)
            {
                Active = current with { Path = path, IsFtifProject = true, SavedRevision = revision, OpeningStamp = stamp };
                onCommitted?.Invoke(Active);
            }
        }
    }

    private sealed class DeferredSaveService(Task<SaveOutcome> outcome) : ISaveService
    {
        public Task<SaveOutcome> SaveAsync(SaveRequest request, CancellationToken ct) => outcome;
    }

    private sealed class FakeSaveDialogs : ISaveDialogs
    {
        public Task<SaveDecision> ConfirmUpgradeAsync(string sourcePath, string targetPath, CancellationToken ct) =>
            Task.FromResult(SaveDecision.Proceed);
        public Task<SaveDecision> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
            Task.FromResult(SaveDecision.Proceed);
        public Task<SaveDecision> ProtectSourceAsync(string path, CancellationToken ct) =>
            Task.FromResult(SaveDecision.Proceed);
        public Task<SaveTarget?> PickTargetAsync(string suggestedPath, bool flatOnly, CancellationToken ct) =>
            Task.FromResult<SaveTarget?>(null);
        public Task<bool> CorrectExtensionAsync(CancellationToken ct) =>
            Task.FromResult(false);
    }

    private sealed class DummyExportSource : IMtifExportSource
    {
        public string? GetExportBlockReason() => null;
        public MtifActiveExportSnapshot? CaptureActiveSnapshot(Guid sessionId) => null;
    }

    private sealed class AlwaysYesExportDialogs : IMtifExportDialogs
    {
        public Task<bool> ConfirmOverwriteAsync(string targetPath, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class ScriptedImportDialogs(MtifGeometryMode geometry, MtifMergeMode merge) : IMtifImportDialogs
    {
        public Task<string?> PickImportFileAsync(string? suggestedDirectory, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmFileNameMismatchAsync(MtifImportComparison comparison, CancellationToken ct) => Task.FromResult(true);
        public Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(MtifImportComparison comparison, CancellationToken ct) => Task.FromResult<MtifGeometryMode?>(geometry);
        public Task<MtifMergeMode?> ConfirmConflictAsync(MtifImportComparison comparison, CancellationToken ct) => Task.FromResult<MtifMergeMode?>(merge);
    }
}
