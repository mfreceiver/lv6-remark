using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Shortcuts;

[Collection(UiTestCollection.Name)]
public sealed class ShortcutCatalogTests
{
    [Fact]
    public void PreviewSplitterShortcutsDescribeTheVerticalSplitter()
    {
        // D167：预览在左栏底部，分隔条横向，上下键调高度；F1 速查卡片不再写左右键调宽度。
        var splitter = ShortcutCatalog.GetBrowserEntries()
            .Where(entry => entry.Group == Strings.Shortcut_GroupPreviewSplitter)
            .ToArray();
        Assert.Equal(2, splitter.Length);
        Assert.Equal("↑ / ↓", splitter[0].Gesture);
        Assert.Equal(Strings.Shortcut_DescSplitterResize, splitter[0].Description);
        Assert.Equal("调整预览高度", splitter[0].Description);
        Assert.Equal("Esc", splitter[1].Gesture);
        Assert.DoesNotContain(ShortcutCatalog.GetBrowserEntries(), entry => entry.Gesture == "← / →" && entry.Group == Strings.Shortcut_GroupPreviewSplitter);
    }

    [Fact]
    public void ToolShortcutsMatchToolbarDefinitions()
    {
        using var vm = new MainViewModel();
        var toolEntries = ShortcutCatalog.GetToolEntries(vm.ToolItems);

        Assert.Equal(vm.ToolItems.Count, toolEntries.Count);
        for (int i = 0; i < vm.ToolItems.Count; i++)
        {
            var expected = vm.ToolItems[i];
            var actual = toolEntries[i];
            Assert.Equal(ShortcutScope.Editor, actual.Scope);
            Assert.Equal(Strings.Shortcut_GroupTools, actual.Group);
            Assert.Equal(ShortcutCatalog.FormatKey(expected.Hotkey), actual.Gesture);
            Assert.Equal(expected.Title, actual.Description);
        }

        var editorGroups = ShortcutCatalog.GetEditorGroups(vm.ToolItems);
        var toolGroup = Assert.Single(editorGroups, group => group.IsToolGrid);
        Assert.Equal(toolEntries.Count, toolGroup.Entries.Count);
        Assert.All(toolGroup.Entries, entry => Assert.Equal(Strings.Shortcut_GroupTools, entry.Group));
    }

    [Fact]
    public void CatalogExcludesUnboundShortcuts()
    {
        using var vm = new MainViewModel();
        var browserEntries = ShortcutCatalog.GetBrowserEntries();
        var editorEntries = ShortcutCatalog.GetEditorEntries(vm.ToolItems);
        var allGestures = browserEntries.Concat(editorEntries).Select(entry => entry.Gesture).ToArray();

        string[] forbidden = ["P", "Ctrl+F", "F11", "Ctrl+A"];
        foreach (string key in forbidden)
        {
            Assert.DoesNotContain(allGestures, gesture => string.Equals(gesture, key, StringComparison.OrdinalIgnoreCase));
        }

        Assert.DoesNotContain(editorEntries, entry =>
            entry.Group == Strings.Shortcut_GroupTools &&
            entry.Description.Contains("马赛克", StringComparison.Ordinal));
    }

    [Fact]
    public void PinnedHintEntriesMatchExpectedOrder()
    {
        var browserHints = ShortcutCatalog.GetHintEntries(ShortcutScope.Browser);
        Assert.Equal(
            ["Ctrl+O", "Enter", Strings.Shortcut_KeyArrows, "F5", "Delete", "F1"],
            browserHints.Select(entry => entry.Gesture).ToArray());
        Assert.Equal(
            [
                Strings.Shortcut_HintOpen,
                Strings.Shortcut_HintEdit,
                Strings.Shortcut_HintBrowse,
                Strings.Shortcut_HintRefresh,
                Strings.Shortcut_HintDelete,
                Strings.Shortcut_HintAll
            ],
            browserHints.Select(entry => entry.HintLabel ?? string.Empty).ToArray());

        var editorHints = ShortcutCatalog.GetHintEntries(ShortcutScope.Editor);
        Assert.Equal(
            ["Ctrl+S", "Ctrl+Z", "Ctrl+Y", "Ctrl+C", "Ctrl+←/→", "F1"],
            editorHints.Select(entry => entry.Gesture).ToArray());
        Assert.Equal(
            [
                Strings.Shortcut_HintSave,
                Strings.Shortcut_HintUndo,
                Strings.Shortcut_HintRedo,
                Strings.Shortcut_HintCopy,
                Strings.Shortcut_HintSwitchImage,
                Strings.Shortcut_HintAll
            ],
            editorHints.Select(entry => entry.HintLabel ?? string.Empty).ToArray());
    }

    [AvaloniaFact]
    public void HintBarHidesLowerPriorityItemsWhenNarrow()
    {
        var bar = new ShortcutHintBar
        {
            Scope = ShortcutScope.Editor,
            Width = 900,
            Height = 28
        };
        var window = new Window { Content = bar, Width = 900, Height = 100 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            bar.ApplyAvailableWidth(800);
            Assert.Equal(bar.TotalHintCount, bar.VisibleHintCount);

            bar.ApplyAvailableWidth(180);
            Assert.True(bar.VisibleHintCount < bar.TotalHintCount);
            var visibleGestures = bar.GetVisibleGestures();
            Assert.Contains("Ctrl+S", visibleGestures);
            Assert.DoesNotContain("Ctrl+←/→", visibleGestures);

            var allButton = bar.FindControl<Button>("AllShortcutsButton")!;
            Assert.True(allButton.IsVisible);

            bar.ApplyAvailableWidth(20);
            Assert.Equal(0, bar.VisibleHintCount);
            Assert.True(allButton.IsVisible);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void HintBarRewritesCopyHintOnDemandAndRestoresIt()
    {
        var bar = new ShortcutHintBar
        {
            Scope = ShortcutScope.Editor,
            Width = 900,
            Height = 28
        };
        var window = new Window { Content = bar, Width = 900, Height = 100 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            bar.ApplyAvailableWidth(800);
            Assert.Equal(bar.TotalHintCount, bar.VisibleHintCount);
            Assert.Equal(Strings.Shortcut_HintCopy, HintLabel(bar, "Ctrl+C"));

            bar.SetHintLabel("Ctrl+C", Strings.Shortcut_HintCopyAnnotation);
            Assert.Equal(Strings.Shortcut_HintCopyAnnotation, HintLabel(bar, "Ctrl+C"));
            Assert.Equal(Strings.Shortcut_HintSave, HintLabel(bar, "Ctrl+S"));

            // 空串收起这一项，位置让给后面的提示；null 恢复默认说明。
            bar.SetHintLabel("Ctrl+C", "");
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("Ctrl+C", bar.GetVisibleGestures());
            Assert.Equal(bar.TotalHintCount - 1, bar.VisibleHintCount);

            bar.SetHintLabel("Ctrl+C", null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Strings.Shortcut_HintCopy, HintLabel(bar, "Ctrl+C"));
            Assert.Equal(bar.TotalHintCount, bar.VisibleHintCount);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string HintLabel(ShortcutHintBar bar, string gesture) =>
        bar.GetVisualDescendants().OfType<StackPanel>()
            .Single(panel => panel.Children.OfType<TextBlock>().Any(text => text.Text == gesture))
            .Children.OfType<TextBlock>()
            .Single(text => text.Classes.Contains("shortcut-desc-text")).Text!;

    [AvaloniaFact]
    public async Task BrowserShortcutHelpDoesNotDuplicateAndRestoresFocusOnEscape()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow(
            new ImageSessionService(),
            null,
            null,
            NoOpBrowserDirectoryWatcher.Instance,
            null)
        {
            Width = 1100,
            Height = 700
        };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var list = window.FindControl<ListBox>("ThumbnailRows")!;
            list.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(list, window.FocusManager?.GetFocusedElement());

            window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
            await WaitUntilAsync(() => window.ShortcutHelpDialogForTest is { IsVisible: true });

            var dialog = window.ShortcutHelpDialogForTest!;
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());

            // Repeating F1 while open must not create a second dialog.
            var duplicateKey = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F1,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(duplicateKey);
            Assert.True(duplicateKey.Handled);
            await window.ShowShortcutHelpAsync();
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());
            Assert.Same(dialog, window.ShortcutHelpDialogForTest);

            // Pressing Escape closes the help dialog and restores focus to the list.
            var escapeDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeDown);
            Assert.True(escapeDown.Handled);

            var escapeUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeUp);
            Assert.True(escapeUp.Handled);

            await WaitUntilAsync(() => window.ShortcutHelpDialogForTest is null && !dialog.IsVisible);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Same(list, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task BrowserFilterKeywordBoxF1OpensHelpAndRestoresFocusOnEscape()
    {
        using var motion = new MotionOverride(true);
        var window = new BrowserWindow(
            new ImageSessionService(),
            null,
            null,
            NoOpBrowserDirectoryWatcher.Instance,
            null)
        {
            Width = 1100,
            Height = 700
        };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var keywordBox = window.FindControl<TextBox>("FilterKeywordBox")!;
            keywordBox.Text = "abc";
            keywordBox.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(keywordBox, window.FocusManager?.GetFocusedElement());

            window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
            await WaitUntilAsync(() => window.ShortcutHelpDialogForTest is { IsVisible: true });

            var dialog = window.ShortcutHelpDialogForTest!;
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());

            // Repeating F1 while open must not create a second dialog.
            var duplicateKey = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F1,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(duplicateKey);
            Assert.True(duplicateKey.Handled);
            await window.ShowShortcutHelpAsync();
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());
            Assert.Same(dialog, window.ShortcutHelpDialogForTest);

            // Pressing Escape closes the help dialog without clearing the filter and restores focus to the box.
            var escapeDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeDown);
            Assert.True(escapeDown.Handled);

            var escapeUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeUp);
            Assert.True(escapeUp.Handled);

            await WaitUntilAsync(() => window.ShortcutHelpDialogForTest is null && !dialog.IsVisible);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);
            Assert.Equal("abc", keywordBox.Text);
            Assert.Same(keywordBox, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task EditorShortcutHelpDoesNotDuplicateAndEscapeDoesNotCloseEditor()
    {
        using var motion = new MotionOverride(true);
        var window = new EditorWindow(null, applyTheme: false)
        {
            Width = 1100,
            Height = 720,
            WindowState = WindowState.Normal
        };
        int closeRequests = 0;
        window.Model.CloseRequested += (_, _) => closeRequests++;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var editor = window.Workspace;
            editor.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(editor, window.FocusManager?.GetFocusedElement());

            window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
            await WaitUntilAsync(() => editor.ShortcutHelpDialogForTest is { IsVisible: true });

            var dialog = editor.ShortcutHelpDialogForTest!;
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());

            // Repeating F1 while open must be swallowed and keep a single instance.
            var repeatDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.F1,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(repeatDown);
            Assert.True(repeatDown.Handled);
            await editor.ShowShortcutHelpAsync();
            Assert.Same(dialog, editor.ShortcutHelpDialogForTest);
            Assert.Single(window.OwnedWindows.OfType<ShortcutHelpDialog>());

            // Closing via Escape must consume both keydown and keyup and never close the editor.
            var escapeDown = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeDown);
            Assert.True(escapeDown.Handled);

            var escapeUp = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyUpEvent,
                Key = Key.Escape,
                KeyModifiers = KeyModifiers.None,
                Source = dialog
            };
            dialog.RaiseEvent(escapeUp);
            Assert.True(escapeUp.Handled);

            // Simulate a stray Escape KeyUp reaching the parent window after close.
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);

            await WaitUntilAsync(() => editor.ShortcutHelpDialogForTest is null && !dialog.IsVisible);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, closeRequests);
            Assert.True(window.IsVisible);
            Assert.Same(editor, window.FocusManager?.GetFocusedElement());
        }
        finally
        {
            window.CloseAfterApproval();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void EditorShortcutHelpBlockedWhileModalOpen()
    {
        using var motion = new MotionOverride(true);
        var window = new EditorWindow(null, applyTheme: false)
        {
            Width = 1000,
            Height = 700,
            WindowState = WindowState.Normal
        };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.Model.IsModalOpen = true;
            window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
            Dispatcher.UIThread.RunJobs();

            Assert.Null(window.Workspace.ShortcutHelpDialogForTest);
            Assert.Empty(window.OwnedWindows.OfType<ShortcutHelpDialog>());
        }
        finally
        {
            window.CloseAfterApproval();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void WindowTitlesEndWithAppNameAndVersionAndHintsSitAboveStatusBar()
    {
        using var motion = new MotionOverride(true);
        var assemblyVersion = typeof(Lv6.Remark.Hosting.ProductInfo).Assembly.GetName().Version;
        Assert.NotNull(assemblyVersion);
        string expectedVersion = $"{assemblyVersion!.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}";
        string expectedSuffix = $"{Strings.Application_Name} v{expectedVersion}";

        Assert.Equal(expectedVersion, Lv6.Remark.Hosting.ProductInfo.Version);
        Assert.Equal(expectedSuffix, Lv6.Remark.Hosting.ProductInfo.NameWithVersion);

        using (var vm = new MainViewModel())
        {
            var browserHelp = new ShortcutHelpDialog(ShortcutScope.Browser);
            browserHelp.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Equal($"{Strings.ShortcutHelp_BrowserTitle} — {expectedSuffix}", browserHelp.Title);
                Assert.Contains(
                    browserHelp.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Text == Strings.ShortcutHelp_BrowserTitle);
            }
            finally
            {
                browserHelp.Close();
            }

            var editorHelp = new ShortcutHelpDialog(ShortcutScope.Editor, vm.ToolItems);
            editorHelp.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Equal($"{Strings.ShortcutHelp_EditorTitle} — {expectedSuffix}", editorHelp.Title);
                Assert.Contains(
                    editorHelp.GetVisualDescendants().OfType<TextBlock>(),
                    tb => tb.Text == Strings.ShortcutHelp_EditorTitle);
            }
            finally
            {
                editorHelp.Close();
            }
        }

        using (var previews = new ThumbnailCache((_, _) => throw new NotSupportedException(), 1024 * 1024))
        {
            var fullscreen = new BrowserFullscreenWindow(previews, 1, [], 0, null);
            try
            {
                Assert.Equal($"{Strings.Browser_Fullscreen} — {expectedSuffix}", fullscreen.Title);
            }
            finally
            {
                fullscreen.Close();
            }
        }

        var browser = new BrowserWindow(
            new ImageSessionService(),
            null,
            null,
            NoOpBrowserDirectoryWatcher.Instance,
            null)
        {
            Width = 1100,
            Height = 700
        };
        browser.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.EndsWith(expectedSuffix, browser.Title);
            Assert.Equal($"{Strings.BrowserWindow_TitleLabel} — {expectedSuffix}", browser.Title);

            var browserHints = browser.ShortcutHintsForTest;
            var statusBar = browser.FindControl<TextBlock>("StatusText")!;
            var hintBottom = browserHints.TranslatePoint(new Point(0, browserHints.Bounds.Height), browser)!.Value.Y;
            var statusTop = statusBar.TranslatePoint(new Point(0, 0), browser)!.Value.Y;
            Assert.True(hintBottom <= statusTop + 0.5, $"Expected browser hints (bottom={hintBottom}) above status bar (top={statusTop}).");
            Assert.IsType<BrowserFileColumn>(browserHints.Parent);
        }
        finally
        {
            browser.Close();
            Dispatcher.UIThread.RunJobs();
        }

        var editor = new EditorWindow(null, applyTheme: false)
        {
            Width = 1100,
            Height = 720,
            WindowState = WindowState.Normal
        };
        editor.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expectedSuffix, editor.Title);

            var stamp = new SessionFileStamp(128, DateTime.UtcNow);
            editor.SetActiveDocument(new EditorSession(Guid.NewGuid(), "/tmp/sample.ftif", EntryOrigin.Browser, true, false, 1, 1, stamp));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal($"sample.ftif — {expectedSuffix}", editor.Title);

            editor.SetActiveDocument(new EditorSession(Guid.NewGuid(), "/tmp/sample.png", EntryOrigin.Browser, false, true, 1, 1, stamp));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal($"sample.png{Strings.EditorWindow_ReadOnlySuffix} — {expectedSuffix}", editor.Title);

            editor.SetActiveDocument(new EditorSession(Guid.NewGuid(), "/tmp/sample.ftif", EntryOrigin.Browser, true, false, 2, 1, stamp));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal($"* sample.ftif — {expectedSuffix}", editor.Title);

            editor.SetActiveDocument(null);
            editor.Model.SyncImageDimensions(64, 48);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal($"64×48 — {expectedSuffix}", editor.Title);

            var editorHints = editor.Workspace.ShortcutHintsForTest;
            var navStatusBar = editor.FindControl<Border>("NavigationStatusBar")!;
            var hintBottom = editorHints.TranslatePoint(new Point(0, editorHints.Bounds.Height), editor)!.Value.Y;
            var statusTop = navStatusBar.TranslatePoint(new Point(0, 0), editor)!.Value.Y;
            Assert.True(hintBottom <= statusTop + 0.5, $"Expected editor hints (bottom={hintBottom}) above status bar (top={statusTop}).");
        }
        finally
        {
            editor.CloseAfterApproval();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task HintBarStaysAboveStatusBarAndF1ButtonClickableAtMinimumFileColumnAndExpandedSidebar()
    {
        using var motion = new MotionOverride(true);

        var browser = new BrowserWindow(
            new ImageSessionService(),
            null,
            null,
            NoOpBrowserDirectoryWatcher.Instance,
            null)
        {
            // 73 号提案：预览迁至左栏底部，右栏只剩设置；最小文件列出现在目录树取满横向预算且设置展开时。
            Width = 1000,
            Height = 460,
            DisplayOptions = new BrowserDisplayOptions(
                PreviewCollapsed: false,
                PreviewHeight: 268,
                DirectoryWidth: 640)
        };
        browser.Show();
        try
        {
            browser.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            browser.FindControl<Button>("SettingsToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            browser.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var browserHints = browser.ShortcutHintsForTest;
            var fileColumn = Assert.IsType<BrowserFileColumn>(browserHints.Parent);
            Assert.True(fileColumn.Bounds.Width <= 230, $"Expected narrow file column (~224 DIP), got {fileColumn.Bounds.Width}.");

            var statusBar = browser.FindControl<TextBlock>("StatusText")!;
            var hintBottom = browserHints.TranslatePoint(new Point(0, browserHints.Bounds.Height), browser)!.Value.Y;
            var statusTop = statusBar.TranslatePoint(new Point(0, 0), browser)!.Value.Y;
            Assert.True(hintBottom <= statusTop + 0.5, $"Expected browser hints bottom ({hintBottom}) <= status top ({statusTop}).");

            var allButton = browserHints.FindControl<Button>("AllShortcutsButton")!;
            Assert.True(allButton.IsVisible && allButton.IsEffectivelyVisible && allButton.IsEnabled);
            Assert.True(allButton.Bounds.Width > 0 && allButton.Bounds.Height > 0);
            var btnTopLeft = allButton.TranslatePoint(default, fileColumn)!.Value;
            var btnBottomRight = allButton.TranslatePoint(new Point(allButton.Bounds.Width, allButton.Bounds.Height), fileColumn)!.Value;
            Assert.True(btnTopLeft.X >= -0.5 && btnTopLeft.Y >= -0.5);
            Assert.True(btnBottomRight.X <= fileColumn.Bounds.Width + 0.5);
            Assert.True(btnBottomRight.Y <= fileColumn.Bounds.Height + 0.5);

            var browserClickPoint = allButton.TranslatePoint(
                new Point(allButton.Bounds.Width / 2, allButton.Bounds.Height / 2), browser)!.Value;
            browser.MouseDown(browserClickPoint, MouseButton.Left, RawInputModifiers.None);
            browser.MouseUp(browserClickPoint, MouseButton.Left, RawInputModifiers.None);
            await WaitUntilAsync(() => browser.ShortcutHelpDialogForTest is { IsVisible: true });
            browser.ShortcutHelpDialogForTest!.Close();
            await WaitUntilAsync(() => browser.ShortcutHelpDialogForTest is null);
        }
        finally
        {
            browser.Close();
            Dispatcher.UIThread.RunJobs();
        }

        var editor = new EditorWindow(null, applyTheme: false)
        {
            Width = 780,
            Height = 460,
            WindowState = WindowState.Normal
        };
        editor.Show();
        try
        {
            editor.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            // Expand sidebar in narrow layout via a real click on the toggle button.
            var collapsedToggle = editor.Workspace.FindControl<Button>("CollapsedPropertiesButton")!;
            var togglePoint = collapsedToggle.TranslatePoint(
                new Point(collapsedToggle.Bounds.Width / 2, collapsedToggle.Bounds.Height / 2), editor)!.Value;
            editor.MouseDown(togglePoint, MouseButton.Left, RawInputModifiers.None);
            editor.MouseUp(togglePoint, MouseButton.Left, RawInputModifiers.None);
            editor.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var rightSidebar = editor.Workspace.FindControl<Border>("RightSidebar")!;
            var sidebarContent = editor.Workspace.FindControl<Panel>("SidebarContent")!;
            Assert.True(sidebarContent.IsVisible && sidebarContent.IsEffectivelyVisible, "Expected editor sidebar to be expanded.");
            Assert.True(rightSidebar.Bounds.Width > 100, $"Expected expanded sidebar width > 100, got {rightSidebar.Bounds.Width}.");

            var editorHints = editor.Workspace.ShortcutHintsForTest;
            var navStatusBar = editor.FindControl<Border>("NavigationStatusBar")!;
            var hintBottom = editorHints.TranslatePoint(new Point(0, editorHints.Bounds.Height), editor)!.Value.Y;
            var statusTop = navStatusBar.TranslatePoint(new Point(0, 0), editor)!.Value.Y;
            Assert.True(hintBottom <= statusTop + 0.5, $"Expected editor hints bottom ({hintBottom}) <= status top ({statusTop}).");

            var allButton = editorHints.FindControl<Button>("AllShortcutsButton")!;
            Assert.True(allButton.IsVisible && allButton.IsEffectivelyVisible && allButton.IsEnabled);
            Assert.True(allButton.Bounds.Width > 0 && allButton.Bounds.Height > 0);
            var btnTopLeft = allButton.TranslatePoint(default, editor)!.Value;
            var btnBottomRight = allButton.TranslatePoint(new Point(allButton.Bounds.Width, allButton.Bounds.Height), editor)!.Value;
            var sidebarLeft = rightSidebar.TranslatePoint(default, editor)!.Value.X;
            Assert.True(btnTopLeft.X >= -0.5 && btnTopLeft.Y >= -0.5);
            Assert.True(btnBottomRight.X <= sidebarLeft + 0.5, $"Expected F1 button right ({btnBottomRight.X}) <= sidebar left ({sidebarLeft}).");
            Assert.True(btnBottomRight.Y <= statusTop + 0.5);

            var editorClickPoint = allButton.TranslatePoint(
                new Point(allButton.Bounds.Width / 2, allButton.Bounds.Height / 2), editor)!.Value;
            editor.MouseDown(editorClickPoint, MouseButton.Left, RawInputModifiers.None);
            editor.MouseUp(editorClickPoint, MouseButton.Left, RawInputModifiers.None);
            await WaitUntilAsync(() => editor.Workspace.ShortcutHelpDialogForTest is { IsVisible: true });
            editor.Workspace.ShortcutHelpDialogForTest!.Close();
            await WaitUntilAsync(() => editor.Workspace.ShortcutHelpDialogForTest is null);
        }
        finally
        {
            editor.CloseAfterApproval();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void HintBarInvalidatesCachedWidthsOnFontAndScalingChange()
    {
        var bar = new ShortcutHintBar
        {
            Scope = ShortcutScope.Editor,
            Height = 28
        };
        var window = new Window { Content = bar, Width = 800, Height = 100 };
        window.Show();
        try
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var hintsHost = bar.FindControl<Grid>("HintsHost")!;
            var hintsPanel = bar.FindControl<StackPanel>("HintsPanel")!;
            int fullCount = bar.TotalHintCount;

            // Measure natural total width of all hint items at default 11 DIP font.
            double totalWidth = 0;
            for (int i = 0; i < hintsPanel.Children.Count; i++)
            {
                var child = hintsPanel.Children[i];
                child.IsVisible = true;
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                totalWidth += (i > 0 ? 12 : 0) + child.DesiredSize.Width;
            }

            // Fix HintsHost right above the exact threshold where all items fit.
            double thresholdWidth = Math.Ceiling(totalWidth) + 2;
            hintsHost.Width = thresholdWidth;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            bar.ApplyAvailableWidth(hintsHost.Bounds.Width);

            Assert.Equal(fullCount, bar.VisibleHintCount);
            Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());

            // 1. Enlarge child TextBlock font via a real style override + notify FontSize change.
            // Without invalidating cached NaturalWidth, the lowest-priority item would wrongly stay visible.
            var enlargedStyle = new Style(x => x.OfType<TextBlock>().Class("shortcut-desc-text"))
            {
                Setters = { new Setter(TextBlock.FontSizeProperty, 22d) }
            };
            bar.Styles.Add(enlargedStyle);
            bar.FontSize = 22;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.True(
                bar.VisibleHintCount < fullCount,
                $"Expected enlarged child font to hide lowest-priority item at threshold width {thresholdWidth}, got {bar.VisibleHintCount}/{fullCount}.");
            Assert.DoesNotContain("Ctrl+←/→", bar.GetVisibleGestures());

            // Restore style and font size -> item must flip back to visible.
            bar.Styles.Remove(enlargedStyle);
            bar.FontSize = 11;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(fullCount, bar.VisibleHintCount);
            Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());

            // 2. Trigger scaling change on an already-shown window after changing actual child text metrics
            // without touching ShortcutHintBar.FontSize or HintsHost.Width.
            var lastDesc = hintsPanel.Children
                .OfType<StackPanel>()
                .SelectMany(p => p.Children.OfType<TextBlock>())
                .Last(tb => tb.Classes.Contains("shortcut-desc-text"));
            string originalText = lastDesc.Text!;
            lastDesc.Text = originalText + "扩展文案用于验证缓存失效";
            window.SetRenderScaling(1.5);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.True(
                bar.VisibleHintCount < fullCount,
                $"Expected ScalingChanged to invalidate cached widths and hide lowest-priority item at threshold width {thresholdWidth}, got {bar.VisibleHintCount}/{fullCount}.");
            Assert.DoesNotContain("Ctrl+←/→", bar.GetVisibleGestures());

            // Restore text and scaling -> item must flip back to visible again.
            lastDesc.Text = originalText;
            window.SetRenderScaling(1.0);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(fullCount, bar.VisibleHintCount);
            Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());

            // 3. Move bar to a different window before a pending recompute drains:
            // (a) old window scaling changes must not affect the bar;
            // (b) new window scaling changes must invalidate cached widths and flip Ctrl+←/→.
            bar.FontSize = 12; // queues a pending Loaded recompute without draining
            window.Content = null;
            var secondWindow = new Window { Content = bar, Width = 800, Height = 100 };
            Assert.NotSame(window, secondWindow);
            secondWindow.Show();
            try
            {
                secondWindow.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(fullCount, bar.VisibleHintCount);
                Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());

                // Expand child text beyond thresholdWidth; old window scaling must NOT trigger recompute.
                lastDesc.Text = originalText + "扩展文案用于验证跨窗退订";
                window.SetRenderScaling(1.75);
                secondWindow.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(fullCount, bar.VisibleHintCount);
                Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());

                // New window scaling MUST trigger recompute and hide Ctrl+←/→.
                secondWindow.SetRenderScaling(1.5);
                secondWindow.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.True(
                    bar.VisibleHintCount < fullCount,
                    $"Expected new window ScalingChanged to hide lowest-priority item at threshold width {thresholdWidth}, got {bar.VisibleHintCount}/{fullCount}.");
                Assert.DoesNotContain("Ctrl+←/→", bar.GetVisibleGestures());

                // Restore text and new window scaling -> flips back to visible.
                lastDesc.Text = originalText;
                secondWindow.SetRenderScaling(1.0);
                secondWindow.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(fullCount, bar.VisibleHintCount);
                Assert.Contains("Ctrl+←/→", bar.GetVisibleGestures());
            }
            finally
            {
                secondWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException("Timed out waiting for shortcut help dialog state.");
            await Task.Delay(10);
        }
    }
}
