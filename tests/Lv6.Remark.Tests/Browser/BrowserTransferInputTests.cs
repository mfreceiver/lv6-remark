using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Tests.Snapshots;
using Lv6.Remark.Presentation.Controls;
using Avalonia.Platform.Storage;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

[Collection(SettingsDiagnosticCollection.Name)]
public sealed partial class BrowserTransferInputTests
{
    private static readonly CompositeFormat TransferSummaryFormat = CompositeFormat.Parse(Strings.Transfer_Summary);
    private static readonly CompositeFormat TransferReasonCountFormat = CompositeFormat.Parse(Strings.Transfer_ReasonCount);
    private static readonly string[] DropMenuCopyCancelHeaders = ["复制", "取消"];
    private enum CutCompletionResult { Cleared, Replaced, Failed }
    [AvaloniaFact]
    public async Task R5DropReportsCopyAndPreservesSource()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("source/image.PNG", [1, 2, 3]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "target")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(target, TestContext.Current.CancellationToken));
            var stage = window.FindControl<Control>("PreviewStage")!;
            using var item = await window.StorageProvider.TryGetFileFromPathAsync(source);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(item!));
            var point = HitPoint(window, stage);
            var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            stage.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            stage.RaiseEvent(drop);
            Assert.Equal(DragDropEffects.None, drop.DragEffects);
            string result = Path.Combine(target, Path.GetFileName(source));
            await WaitUntil(() => window.SelectedPath == result);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(result));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("PreviewStage")]
    [InlineData("ThumbnailRows")]
    public async Task BrowserDropCopiesFileAndSelectsIt(string surface)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("source/image.PNG", [1, 2, 3]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "target")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider);
        try
        {
            window.Show();
            var ct = TestContext.Current.CancellationToken;
            Assert.True(await window.OpenFolderAsync(target, ct));
            var stage = window.FindControl<Control>(surface)!;
            using var item = await window.StorageProvider.TryGetFileFromPathAsync(source);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(item!));
            var point = HitPoint(window, stage);
            var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            stage.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);
            stage.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, transfer, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move });
            string result = Path.Combine(target, Path.GetFileName(source));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (window.SelectedPath != result)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(result));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("复制")]
    [InlineData("取消")]
    public async Task RightDragRemembersButtonAndUsesTreeRow(string choice)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("current/a.png", [11]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        var platform = new TestPlatform { Right = true };
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700, TransferPlatform = platform };
        try
        {
            window.Show();
            string current = Path.GetDirectoryName(source)!;
            Assert.True(await window.OpenFolderAsync(current, TestContext.Current.CancellationToken));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            TreeViewItem? row = null;
            await WaitUntil(() =>
            {
                var node = tree.Items.OfType<DirectoryTreeItem>().FirstOrDefault(n => n.DirectoryPath == target);
                row = tree.ContainerOf(node) as TreeViewItem;
                return row is not null;
            });
            using var item = await window.StorageProvider.TryGetFileFromPathAsync(source);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(item!));
            var point = HitPoint(window, row!);
            void Drag(RoutedEvent<DragEventArgs> evt) =>
                row!.RaiseEvent(new DragEventArgs(evt, data, row, point, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy | DragDropEffects.Move });
            Drag(DragDrop.DragEnterEvent);
            platform.Right = false;
            Drag(DragDrop.DragOverEvent);
            Drag(DragDrop.DropEvent);
            await WaitUntil(() => window.DropMenu?.IsOpen == true);
            string dest = Path.Combine(target, "a.png");
            Assert.False(File.Exists(dest));
            Assert.True(File.Exists(source));
            var items = window.DropMenu!.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(DropMenuCopyCancelHeaders, items.Select(i => i.Header));
            items.Single(i => Equals(i.Header, choice)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WaitUntil(() => window.DropMenu == null && (choice == "取消" || window.SelectedPath == dest));
            Assert.Equal(choice != "取消", File.Exists(dest));
            Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(source));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ControlVRejectsCutAndCopiesOnlyCopyIntent(bool cut, bool mixed)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [19]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var platform = new TestPlatform { Mode = cut ? TransferMode.Move : TransferMode.Copy };
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { TransferPlatform = platform };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(target, TestContext.Current.CancellationToken));
            var data = new DataTransfer();
            var clipboard = Assert.IsType<Avalonia.Input.Platform.IClipboard>(window.Clipboard, exactMatch: false);
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(source))!));
            if (mixed)
                data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(files.Add("notes.txt")))!));
            await clipboard.SetDataAsync(data);
            Assert.True(NavigationTests.RaiseKey(window.FindControl<ListBox>("ThumbnailRows")!, Key.V, KeyModifiers.Control));
            string destination = Path.Combine(target, "a.png");
            if (cut)
            {
                await WaitUntil(() => window.FindControl<TextBlock>("StatusText")!.Text == Strings.Transfer_CutUnsupported);
                Assert.False(File.Exists(destination));
            }
            else
            {
                await WaitUntil(() => window.SelectedPath == destination);
                Assert.Equal(19, File.ReadAllBytes(destination)[0]);
            }
            Assert.Equal(19, File.ReadAllBytes(source)[0]);
            Assert.Equal(0, platform.Completed);
            await clipboard.ClearAsync();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task RetryCutRejectsBothAttemptsAndPreservesSources()
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("source/a.png", [1]);
        string second = files.Add("source/b.png", [2]);
        string target = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var platform = new TestPlatform { Mode = TransferMode.Move };
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider) { TransferPlatform = platform };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(target, TestContext.Current.CancellationToken));
            var clipboard = window.Clipboard!;
            var data = new DataTransfer();
            foreach (var path in new[] { first, second })
                data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(path))!));
            await clipboard.SetDataAsync(data);
            session.BeginOpen(second);
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            await ObserveCutAsync(window, () => Assert.True(NavigationTests.RaiseKey(grid, Key.V, KeyModifiers.Control)));
            Assert.Equal(0, platform.Completed);
            session.CancelOpen();
            File.WriteAllBytes(first, [44]);
            window.ReportBrowserError(string.Empty);
            Assert.True(window.CanTransfer);
            await ObserveCutAsync(window, () => Assert.True(NavigationTests.RaiseKey(grid, Key.V, KeyModifiers.Control)));
            Assert.Equal(0, platform.Completed);
            Assert.Equal(44, File.ReadAllBytes(first)[0]);
            Assert.Equal(2, File.ReadAllBytes(second)[0]);
            Assert.False(File.Exists(Path.Combine(target, "a.png")));
            Assert.False(File.Exists(Path.Combine(target, "b.png")));
            await clipboard.ClearAsync();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HoverRejectsSameFolderAndUnsupportedButAllowsCopy()
    {
        using var files = new BrowserTestFiles();
        string same = files.Add("current/a.png");
        string pending = files.Add("other/b.png");
        string text = files.Add("other/notes.txt");
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(Path.GetDirectoryName(same)!, TestContext.Current.CancellationToken));
            session.BeginOpen(pending);
            var stage = window.FindControl<Border>("PreviewStage")!;
            var point = HitPoint(window, stage);
            foreach (var (path, keys, expected) in new[] {
                (same, KeyModifiers.None, DragDropEffects.None), (same, KeyModifiers.Control, DragDropEffects.Copy),
                (pending, KeyModifiers.None, DragDropEffects.Copy), (pending, KeyModifiers.Control, DragDropEffects.Copy),
                (text, KeyModifiers.None, DragDropEffects.None) })
            {
                using var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                using var data = new DataTransfer();
                data.Add(DataTransferItem.CreateFile(file!));
                var e = new DragEventArgs(DragDrop.DragOverEvent, data, stage, point, keys)
                { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
                stage.RaiseEvent(e);
                Assert.Equal(expected, e.DragEffects);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DirectoryAliasProtectsEditorFile(bool protectSource, bool active)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string dest = files.Add("to/a.png", [9]);
        string protectedPath = protectSource ? source : dest;
        string alias = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "alias"),
            Path.GetDirectoryName(protectedPath)!).FullName;
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        try
        {
            session.BeginOpen(protectedPath);
            if (active) session.Install(new(protectedPath, false, false, false, SessionFileStamp.Read(protectedPath)),
                EntryOrigin.DirectFile);
            var result = await window.TransferService.ExecuteAsync([new(protectSource ? Path.Combine(alias, "a.png") : source)],
                protectSource ? Path.GetDirectoryName(dest)! : alias, protectSource ? TransferMode.Move : TransferMode.Copy,
                window.IsOpenedInEditor, _ => Task.FromResult(TransferConflictChoice.KeepBoth), TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(dest));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
            Assert.Empty(result.Completed);
            Assert.Equal(protectSource ? Strings.Transfer_CutUnsupported : Strings.Transfer_InUse, Assert.Single(result.Skipped));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task HoverCachesAliasOnlyUntilDrop()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1]);
        string protectedFile = files.Add("protected/a.png", [9]);
        string safe = files.Add("safe/a.png", [7]);
        string alias = Directory.CreateSymbolicLink(Path.Combine(files.Directory, "alias"), Path.GetDirectoryName(safe)!).FullName;
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(alias, TestContext.Current.CancellationToken));
            session.BeginOpen(protectedFile);
            var stage = window.FindControl<Border>("PreviewStage")!;
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(source))!));
            var point = HitPoint(window, stage);
            DragDropEffects Drag(RoutedEvent<DragEventArgs> routedEvent)
            {
                var e = new DragEventArgs(routedEvent, data, stage, point, KeyModifiers.Control) { DragEffects = DragDropEffects.Copy };
                stage.RaiseEvent(e);
                return e.DragEffects;
            }
            long generationBefore = window.Generation;
            Assert.Equal(DragDropEffects.Copy, Drag(DragDrop.DragEnterEvent));
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(protectedFile)!);
            Assert.Equal(DragDropEffects.Copy, Drag(DragDrop.DragOverEvent));
            Drag(DragDrop.DropEvent);
            await WaitUntil(() => window.Toast.Current != null || window.OwnedWindows.Any(w => w.IsVisible));
            Assert.Empty(window.OwnedWindows);
            Assert.Contains(Strings.Transfer_DirectoryChanged, window.Toast.Current!.Content.Text);
            await WaitUntil(() => window.Generation > generationBefore && window.CanTransfer);
            window.Toast.Dismiss();
            Drag(DragDrop.DropEvent);
            await WaitUntil(() => window.Toast.Current != null || window.OwnedWindows.Any(w => w.IsVisible));
            Assert.Empty(window.OwnedWindows);
            Assert.Contains(Strings.Transfer_InUse, window.Toast.Current!.Content.Text);
            Assert.Equal(DragDropEffects.None, Drag(DragDrop.DragEnterEvent));
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(protectedFile));
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(safe));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RightDragSurvivesChildLeaveAndEnter(bool leaveWindow)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png");
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var platform = new TestPlatform { Right = true };
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { TransferPlatform = platform };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(directory, TestContext.Current.CancellationToken));
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            var stage = window.FindControl<Border>("PreviewStage")!;
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(source))!));
            var gridPoint = HitPoint(window, grid);
            var stagePoint = HitPoint(window, stage);
            grid.RaiseEvent(new DragEventArgs(DragDrop.DragEnterEvent, data, grid, gridPoint, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            platform.Right = false;
            grid.RaiseEvent(new DragEventArgs(DragDrop.DragLeaveEvent, data, grid,
                stage.TranslatePoint(stagePoint, grid)!.Value, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy });
            if (leaveWindow) Dispatcher.UIThread.RunJobs();
            stage.RaiseEvent(new DragEventArgs(DragDrop.DragEnterEvent, data, stage, stagePoint, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            stage.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, stage, stagePoint, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            string copied = Path.Combine(directory, "a.png");
            await WaitUntil(() => window.DropMenu?.IsOpen == true || File.Exists(copied));
            if (leaveWindow)
            {
                Assert.Null(window.DropMenu);
                Assert.True(File.Exists(source));
                Assert.True(File.Exists(copied));
                return;
            }
            Assert.True(window.DropMenu?.IsOpen);
            Assert.True(File.Exists(source));
            Assert.Empty(Directory.GetFiles(directory));
            window.DropMenu!.Close();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task DropUsesReleaseCoordinatesOnNextTreeRow()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("current/p.png", [2]);
        string first = Directory.CreateDirectory(Path.Combine(files.Directory, "first")).FullName;
        string last = Directory.CreateDirectory(Path.Combine(files.Directory, "last")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(Path.GetDirectoryName(source)!, TestContext.Current.CancellationToken));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            TreeViewItem? Row(string path) => tree.ContainerOf(tree.Items.OfType<DirectoryTreeItem>()
                .FirstOrDefault(n => n.DirectoryPath == path)) as TreeViewItem;
            await WaitUntil(() => Row(first)?.Bounds.Height > 0 && Row(last)?.Bounds.Height > 0);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(source))!));
            var a = Row(first)!;
            var b = Row(last)!;
            var point = HitPoint(window, b);
            a.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, data, a, point, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            a.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, a, b.TranslatePoint(point, a)!.Value, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            string expected = Path.Combine(last, "p.png");
            await WaitUntil(() => File.Exists(expected));
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(Path.Combine(first, "p.png")));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(expected));
            await WaitUntil(() => window.SelectedPath == expected);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CutRetryAlwaysRejectsWithoutWrites(bool changeTarget, bool useDirectoryAlias)
    {
        if (useDirectoryAlias && !OperatingSystem.IsLinux()) return;
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/p.png", [1, 2]);
        string target = paste.Files.Add("to/p.png", [9]);
        await paste.Open(target, source);
        if (useDirectoryAlias)
        {
            string alias = Directory.CreateSymbolicLink(Path.Combine(paste.Files.Directory, "alias"), Path.GetDirectoryName(target)!).FullName;
            Assert.True(await paste.Window.OpenFolderAsync(alias, TestContext.Current.CancellationToken));
        }
        for (int i = 0; i < 2; i++)
        {
            if (i == 1 && changeTarget) File.WriteAllBytes(target, [8]);
            paste.Platform.Mode = TransferMode.Move;
            await paste.Window.PasteFilesAsync();
            Assert.False(paste.HasDialog);
            Assert.Equal(0, paste.Platform.Completed);
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
            Assert.Equal(changeTarget && i == 1 ? new byte[] { 8 } : new byte[] { 9 }, File.ReadAllBytes(target));
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameCutDoesNotMoveSourceReplacedDuringFirstPrompt(bool interveningCopy)
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("from/a.png", [1]);
        string b = files.Add("from/b.png", [2]);
        string original = Path.Combine(files.Directory, "original");
        string target = files.Add("to/a.png", [9]);
        string directory = Path.GetDirectoryName(target)!;
        var platform = new TestPlatform { Mode = TransferMode.Move };
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider) { TransferPlatform = platform };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(directory, TestContext.Current.CancellationToken));
            var clipboard = window.Clipboard!;
            var data = new DataTransfer();
            foreach (string path in new[] { a, b })
                data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(path))!));
            await clipboard.SetDataAsync(data);
            var grid = window.FindControl<ListBox>("ThumbnailRows")!;
            void Paste() => Assert.True(NavigationTests.RaiseKey(grid, Key.V, KeyModifiers.Control));

            await ObserveCutAsync(window, Paste);
            Assert.DoesNotContain(window.OwnedWindows, w => w.IsVisible);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(a));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(b));
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
            Assert.False(File.Exists(Path.Combine(directory, "b.png")));

            File.Move(a, original);
            File.WriteAllBytes(a, [7]);
            File.SetLastWriteTimeUtc(a, File.GetLastWriteTimeUtc(original));

            if (interveningCopy)
            {
                window.Toast.Dismiss();
                platform.Mode = TransferMode.Copy;
                var selected = ObserveSelectionAsync(window, Path.Combine(directory, "b.png"), Paste);
                await ChooseConflict(window, Strings.BatchConversion_Skip);
                await selected;
                Assert.Contains(Strings.Transfer_ConflictSkipped, window.Toast.Current!.Content.Text);
                Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(directory, "b.png")));
                Assert.True(File.Exists(b));
                platform.Mode = TransferMode.Move;
            }
            window.Toast.Dismiss();
            Assert.True(window.CanTransfer);
            await ObserveCutAsync(window, Paste);
            Assert.DoesNotContain(window.OwnedWindows, w => w.IsVisible);
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(a));
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(original));
            Assert.Equal(0, platform.Completed);

            platform.ClipboardSequence++;
            var fresh = new DataTransfer();
            fresh.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(a))!));
            await clipboard.SetDataAsync(fresh);
            Assert.True(window.CanTransfer);
            await ObserveCutAsync(window, Paste);
            Assert.DoesNotContain(window.OwnedWindows, w => w.IsVisible);
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(a));
            Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
            Assert.Equal(0, platform.Completed);
            await clipboard.ClearAsync();
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteIdentityFailureReportsChineseReasonAndKeepsFile(bool afterConfirmation)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var files = new BrowserTestFiles();
        string source = files.Add("visible/a.png", [7]);
        string loop = Path.Combine(files.Directory, "loop.png");
        File.CreateSymbolicLink(loop, loop);
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider);
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(Path.GetDirectoryName(source)!, TestContext.Current.CancellationToken));
            if (!afterConfirmation) session.BeginOpen(loop);
            int prompts = 0;
            window.PermanentDeleteConfirmation = (_, _) =>
            {
                prompts++;
                session.BeginOpen(loop);
                return Task.FromResult(true);
            };
            using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
            await window.DeleteEntryAsync(source, permanently: true);
            Assert.Equal(afterConfirmation ? 1 : 0, prompts);
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
            Assert.Equal(Strings.Browser_DeleteFailedTitle, window.Toast.Current?.Content.Title);
            Assert.Equal($"a.png\n{Strings.Transfer_IoFailed}", window.Toast.Current?.Content.Text);
            Assert.Contains(events, e => e.Level == EditorDiagnosticLevel.Warning && e.Message.Contains(source) &&
                e.ExceptionMessage?.Contains(loop) == true);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutRetryRejectsBeforeReadingOrDeleting(bool cancel)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [1, 2, 3]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        int reads = 0, prompts = 0;
        var service = new BrowserTransferService(copy: (_, _, _) => { reads++; throw new IOException(cancel.ToString()); });
        for (int i = 0; i < 2; i++)
        {
            var result = await service.ExecuteAsync([new(source)], directory, TransferMode.Move,
                _ => false, _ => { prompts++; return Task.FromResult(TransferConflictChoice.KeepBoth); }, TestContext.Current.CancellationToken);
            Assert.Empty(result.Written);
            Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        }
        Assert.Equal(0, reads);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(directory));
    }

    [AvaloniaFact]
    public async Task NewClipboardSequenceAfterFirstCopyKeepsSuccessToast()
    {
        using var files = new BrowserTestFiles();
        string first = files.Add("from/p.png", [2]);
        string second = files.Add("from/q.png", [3]);
        string directory = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var platform = new TestPlatform { Mode = TransferMode.Copy };
        int copied = 0;
        var service = new BrowserTransferService((_, _) => false, async (input, output, ct) =>
        {
            await input.CopyToAsync(output, ct);
            if (++copied == 2) platform.ClipboardSequence++;
        });
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { TransferPlatform = platform, TransferService = service };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(directory, TestContext.Current.CancellationToken));
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(first))!));
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(second))!));
            await window.Clipboard!.SetDataAsync(data);
            Assert.True(NavigationTests.RaiseKey(window.FindControl<ListBox>("ThumbnailRows")!, Key.V, KeyModifiers.Control));
            await WaitUntil(() => window.SelectedPath == Path.Combine(directory, "p.png"));
            Assert.Equal(0, platform.Completed);
            Assert.Empty(platform.ClearedSequences);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(first));
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(second));
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(directory, "p.png")));
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(Path.Combine(directory, "q.png")));
            Assert.Equal(ToastTone.Success, window.Toast.Current?.Tone);
            await window.Clipboard.ClearAsync();
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task BusyWindowRejectsFolderOnHoverAndDrop()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png");
        string dir = Directory.CreateDirectory(Path.Combine(files.Directory, "to")).FullName;
        var platform = new TestPlatform { Right = true };
        var session = new ImageSessionService();
        var window = new BrowserWindow(session, null, files.DriveProvider) { TransferPlatform = platform };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(dir, TestContext.Current.CancellationToken));
            var stage = window.FindControl<Border>("PreviewStage")!;
            var point = HitPoint(window, stage);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFileFromPathAsync(source))!));
            stage.RaiseEvent(new DragEventArgs(DragDrop.DragEnterEvent, data, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move });
            stage.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, stage, point, KeyModifiers.None)
            { DragEffects = DragDropEffects.Copy | DragDropEffects.Move });
            await WaitUntil(() => window.DropMenu?.IsOpen == true);
            using var folder = new DataTransfer();
            folder.Add(DataTransferItem.CreateFile((await window.StorageProvider.TryGetFolderFromPathAsync(files.Directory))!));
            var over = new DragEventArgs(DragDrop.DragOverEvent, folder, stage, point, KeyModifiers.None);
            stage.RaiseEvent(over);
            Assert.Equal(DragDropEffects.None, over.DragEffects);
            stage.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, folder, stage, point, KeyModifiers.None));
            Assert.Equal(dir, session.Folder.Directory);
            window.DropMenu!.Close();
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task FirstCopyBindsSourcesBeforeConflictChoice(bool replaceSource, bool cancel)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [9]);
        await paste.Open(target, source);
        paste.Press(TransferMode.Copy);
        await WaitUntil(() => paste.HasDialog);
        if (replaceSource) ReplaceSource(source);
        await ChooseConflict(paste.Window, cancel ? Strings.Confirm_Cancel : Strings.BatchConversion_Skip);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { replaceSource ? (byte)7 : (byte)1 }, File.ReadAllBytes(source));
        if (replaceSource) Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source + ".original"));
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaFact]
    public async Task ZeroSequenceRefusesMoveAndKeepsKnownBatchAcrossOrdinaryCopy()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [9]);
        await paste.Open(target, source);
        paste.Platform.ClipboardSequence = 0;
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));

        ReplaceSource(source);
        paste.Press(TransferMode.Copy);
        await ChooseConflict(paste.Window, Strings.BatchConversion_Skip);
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source + ".original"));
        paste.Platform.ClipboardSequence = 9;
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaFact]
    public async Task SequenceChangedDuringListReadKeepsOldBindingUntilStableNewSequence()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [9]);
        await paste.Open(target, source);
        bool read = false;
        var file = (await paste.Window.StorageProvider.TryGetFileFromPathAsync(source))!;
        var delayed = new DataTransfer();
        delayed.Add(DataTransferItem.Create(DataFormat.File, () =>
        {
            read = true;
            paste.Platform.ClipboardSequence = 10;
            return (IStorageItem)file;
        }));
        await paste.Window.Clipboard!.SetDataAsync(delayed);
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.False(read);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CopyBetweenRejectedMovesPreservesSources(bool changeTarget, bool replaceOnCopy)
    {
        using var paste = new PasteWindow();
        string a = paste.Files.Add("from/a.png", [1, 2]);
        string b = paste.Files.Add("from/b.png", [3]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        string other = Path.Combine(Path.GetDirectoryName(target)!, "b.png");
        await paste.Open(target, a, b);
        paste.Platform.Mode = TransferMode.Move;
        await paste.Window.PasteFilesAsync();
        Assert.False(File.Exists(target));
        paste.Platform.Mode = TransferMode.Copy;
        await paste.Window.PasteFilesAsync();
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(other));
        if (changeTarget) File.WriteAllBytes(target, [7, 7]);
        if (replaceOnCopy) File.WriteAllBytes(other, [8]);
        paste.Platform.Mode = TransferMode.Move;
        await paste.Window.PasteFilesAsync();
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(b));
        Assert.Equal(changeTarget ? new byte[] { 7, 7 } : new byte[] { 1, 2 }, File.ReadAllBytes(target));
        Assert.Equal(replaceOnCopy ? new byte[] { 8 } : new byte[] { 3 }, File.ReadAllBytes(other));
    }

    [AvaloniaFact]
    public async Task CutRejectedBeforeAndAfterCopyAndCancelledConflict()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        string directory = Path.GetDirectoryName(target)!;
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        var status = paste.Window.FindControl<TextBlock>("StatusText")!;
        var stages = new ConcurrentQueue<string>();
        paste.Window.TransferService = new() { OnStage = stages.Enqueue };

        void CheckClipboard()
        {
            Assert.False(paste.HasDialog);
            Assert.Equal(0, paste.Platform.Completed);
            Assert.Empty(paste.Platform.ClearedSequences);
            Assert.Equal(9u, paste.Platform.ClipboardSequence);
        }

        async Task RejectCut()
        {
            stages.Clear();
            var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == TextBlock.TextProperty && status.Text == Strings.Transfer_CutUnsupported)
                    rejected.TrySetResult();
            }
            status.PropertyChanged += Observe;
            try
            {
                paste.Press(TransferMode.Move);
                await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            finally { status.PropertyChanged -= Observe; }
            Assert.True(paste.Window.CanTransfer);
            Assert.Empty(stages);
            Assert.Null(paste.Window.Toast.Current);
            CheckClipboard();
        }

        await RejectCut();
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFileSystemEntries(directory));

        paste.Platform.Mode = TransferMode.Copy;
        await paste.Window.PasteFilesAsync();
        CheckClipboard();
        Assert.Equal(target, paste.Window.SelectedPath);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 1, 0), paste.Window.Toast.Current?.Content.Title);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));

        File.WriteAllBytes(source, [7]);
        paste.Window.Toast.Dismiss();
        var copy = paste.Window.PasteFilesAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!paste.HasDialog && !copy.IsCompleted)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        Assert.Contains("conflict", stages);
        var dialog = Assert.Single(paste.Window.OwnedWindows, w => w.IsVisible);
        dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, Strings.Confirm_Cancel))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await copy.WaitAsync(timeout.Token);
        Assert.False(dialog.IsVisible);
        CheckClipboard();
        Assert.Null(paste.Window.Toast.Current);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(target, Assert.Single(Directory.GetFileSystemEntries(directory)));

        await RejectCut();
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(target, Assert.Single(Directory.GetFileSystemEntries(directory)));
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CopyClipboardChangeAtFirstOrSecondCommit(int changeAt)
    {
        using var paste = new PasteWindow();
        string a = paste.Files.Add("from/a.png", [1]);
        string b = paste.Files.Add("from/b.png", [2]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        string directory = Path.GetDirectoryName(target)!;
        await paste.Open(target, a, b);
        paste.Platform.FilePaths = [a, b];
        int commits = 0;
        paste.Window.TransferService = new()
        {
            OnStage = stage =>
            {
                if (stage == "commit" && ++commits == changeAt)
                    paste.Platform.ClipboardSequence++;
            }
        };
        await paste.Window.PasteFilesAsync();
        Assert.Equal(changeAt == 1 ? 1 : 2, commits);
        Assert.False(paste.HasDialog);
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Empty(paste.Platform.ClearedSequences);
        Assert.Equal(changeAt == 0 ? 9u : 10u, paste.Platform.ClipboardSequence);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(a));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(b));
        if (changeAt == 1)
        {
            Assert.Equal(Strings.Transfer_ClipboardChanged, paste.Status);
            Assert.Null(paste.Window.Toast.Current);
            Assert.Empty(Directory.GetFileSystemEntries(directory));
            return;
        }
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 2, 0), paste.Window.Toast.Current?.Content.Title);
        Assert.Equal(target, paste.Window.SelectedPath);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(directory, "b.png")));
        Assert.Equal(2, Directory.GetFileSystemEntries(directory).Length);
    }

    [AvaloniaTheory]
    [InlineData("missing")]
    [InlineData("folder")]
    [InlineData("unsupported")]
    public async Task CutWithChangedClipboardItemsIsRejectedWithoutWriting(string omitted)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/b.png", [2]);
        string pending = paste.Files.Add(omitted == "unsupported" ? "from/notes.txt" : "from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "b.png");
        await paste.Open(target, pending, source);
        paste.Session.BeginOpen(pending);
        paste.Platform.Mode = TransferMode.Move;
        await paste.Window.PasteFilesAsync();
        Assert.Equal(Strings.Transfer_CutUnsupported, paste.Status);
        Assert.False(paste.HasDialog);
        Assert.False(File.Exists(target));
        Assert.Equal(0, paste.Platform.Completed);
        paste.Session.CancelOpen();
        File.Move(pending, pending + ".original");
        if (omitted == "folder") Directory.CreateDirectory(pending);
        await paste.SetFiles(omitted == "folder" ? [pending] : []);
        await paste.Window.PasteFilesAsync();
        Assert.False(paste.HasDialog);
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Equal(Strings.Transfer_CutUnsupported, paste.Status);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(pending + ".original"));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(source));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!));
        Assert.Empty(paste.Platform.ClearedSequences);
    }

    [AvaloniaFact]
    public async Task MoveRejectsBeforeEditorProtectionOrSourceRemoval()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1, 2]);
        string target = paste.Files.Add("to/a.png", [9]);
        int checks = 0, prompts = 0;
        var service = new BrowserTransferService();
        var result = await service.ExecuteAsync([new(source)], Path.GetDirectoryName(target)!, TransferMode.Move,
            _ => { checks++; return true; }, _ => { prompts++; return Task.FromResult(TransferConflictChoice.KeepBoth); },
            TestContext.Current.CancellationToken);
        Assert.Empty(result.Written);
        Assert.Equal(Strings.Transfer_CutUnsupported, Assert.Single(result.Skipped));
        Assert.Equal(0, checks);
        Assert.Equal(0, prompts);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DestinationIsBoundBeforeClipboardReadOrRightDropMenu(bool rightDrop)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string chosen = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "chosen")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "other")).FullName;
        string alias = Directory.CreateSymbolicLink(Path.Combine(paste.Files.Directory, "alias"), chosen).FullName;
        await paste.Open(Path.Combine(alias, "a.png"), source);
        void Redirect()
        {
            Directory.Delete(alias);
            Directory.CreateSymbolicLink(alias, other);
        }
        var file = (await paste.Window.StorageProvider.TryGetFileFromPathAsync(source))!;
        if (rightDrop)
        {
            paste.Platform.Right = true;
            var stage = paste.Window.FindControl<Border>("PreviewStage")!;
            var point = HitPoint(paste.Window, stage);
            using var drag = new DataTransfer();
            drag.Add(DataTransferItem.CreateFile(file));
            stage.RaiseEvent(new DragEventArgs(DragDrop.DragEnterEvent, drag, stage, point, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            stage.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, drag, stage, point, KeyModifiers.None) { DragEffects = DragDropEffects.Copy });
            await WaitUntil(() => paste.Window.DropMenu?.IsOpen == true);
            Redirect();
            paste.Window.DropMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, Strings.Transfer_Copy))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        else
        {
            var delayed = new DataTransfer();
            delayed.Add(DataTransferItem.Create(DataFormat.File, () => { Redirect(); return (IStorageItem)file; }));
            await paste.Window.Clipboard!.SetDataAsync(delayed);
            paste.Press(TransferMode.Copy);
        }
        await WaitUntil(() => paste.Message != null || !File.Exists(source));
        Assert.True(File.Exists(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(other));
        Assert.Empty(Directory.GetFiles(chosen));
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StableNewCopySequenceRetiresOldCutEvenWithEmptyList(bool empty)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [9]);
        await paste.Open(target, source);
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        ReplaceSource(source);

        paste.Platform.ClipboardSequence = 10;
        if (empty) await paste.SetFiles();
        paste.Press(TransferMode.Copy);
        if (empty) await WaitUntil(() => paste.Status == Strings.Transfer_EmptyClipboard);
        else await ChooseConflict(paste.Window, Strings.Confirm_Cancel);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
        Assert.Equal(0, paste.Platform.Completed);

        // 再次遇到旧序号剪切时仍直接拒绝，不弹冲突、不改盘。
        await paste.SetFiles(source);
        paste.Platform.ClipboardSequence = 9;
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(target));
    }

    private sealed class ClipboardData(params IAsyncDataTransferItem[] items) : IAsyncDataTransfer
    {
        public IReadOnlyList<DataFormat> Formats { get; } = items.SelectMany(i => i.Formats).Distinct().ToArray();
        public IReadOnlyList<IAsyncDataTransferItem> Items => items;
        public void Dispose() { }
    }

    private sealed class ClipboardSlot(object? file, bool metadata = false) : IAsyncDataTransferItem
    {
        private static readonly DataFormat Effect = DataFormat.CreateBytesPlatformFormat("Preferred DropEffect");
        public IReadOnlyList<DataFormat> Formats { get; } = metadata ? [DataFormat.File, Effect] : [DataFormat.File];
        public Task<object?> TryGetRawAsync(DataFormat format) =>
            Task.FromResult(format == DataFormat.File ? file : new byte[] { 2, 0, 0, 0 });
    }

    [AvaloniaFact]
    public async Task ClipboardFileListExcludesOleAggregate()
    {
        using var paste = new PasteWindow();
        string path = paste.Files.Add("from/a.png", [1]);
        var file = (await paste.Window.StorageProvider.TryGetFileFromPathAsync(path))!;
        using var data = new ClipboardData(new ClipboardSlot(file), new ClipboardSlot(new IStorageItem[] { file }, true));
        Assert.Equal(new TransferItem(path), Assert.Single(await BrowserWindow.ClipboardFilesAsync(data)));
    }

    [AvaloniaFact]
    public async Task ClipboardFileListKeepsUnreadableMultiFormatSlot()
    {
        using var data = new ClipboardData(new ClipboardSlot(null, true));
        var files = await BrowserWindow.ClipboardFilesAsync(data);
        Assert.Null(Assert.Single(files).Path);
        using var folder = new BrowserTestFiles();
        Directory.CreateDirectory(folder.Directory);
        var result = await new BrowserTransferService().ExecuteAsync(files, folder.Directory, TransferMode.Copy,
            _ => false, _ => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        Assert.Equal(Strings.Transfer_Unsupported, Assert.Single(result.Skipped));
        Assert.False(result.AllSucceeded);
    }

    [AvaloniaFact]
    public async Task NativeClipboardProbeYieldsToInputBeforeSlowSourceReturns()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source + ".missing.png", source];
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        bool timedOut = false;
        paste.Window.TransferService = new()
        {
            ProbeClipboardPath = path =>
            {
                if (entered.TrySetResult(Dispatcher.UIThread.CheckAccess()))
                    timedOut = !release.Wait(TimeSpan.FromSeconds(5), ct);
                return TransferItem.FromClipboardPath(path);
            }
        };

        var pending = paste.Window.PasteFilesAsync();
        try
        {
            bool onUi = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Dispatcher.Yield(DispatcherPriority.Input);
            Assert.False(timedOut || pending.IsCompleted, $"探测释放前未让出调用线程，界面线程探测={onUi}");
            Assert.False(onUi);
            Assert.False(File.Exists(target));
        }
        finally
        {
            release.Set();
            await pending;
        }
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferReasonCountFormat, Strings.Transfer_Unsupported, 1), paste.Message);
    }

    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("suspend")]
    [InlineData("navigate")]
    [InlineData("repeat")]
    [InlineData("replace")]
    public async Task NativeClipboardProbeRespectsWindowAndBatchWhileWaiting(string action)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        string other = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "other")).FullName;
        await paste.Open(target, source);
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = [source];
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int probes = 0;
        paste.Window.TransferService = new()
        {
            ProbeClipboardPath = path =>
            {
                Interlocked.Increment(ref probes);
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10), ct)) throw new TimeoutException();
                return TransferItem.FromClipboardPath(path);
            }
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            switch (action)
            {
                case "close": paste.Window.Close(); break;
                case "suspend": paste.Window.SuspendBrowsing(); break;
                case "navigate": Assert.True(await paste.Window.OpenFolderAsync(other, ct)); break;
                case "repeat": Assert.True(paste.Window.PasteFilesAsync().IsCompletedSuccessfully); break;
                case "replace": paste.Platform.ClipboardSequence++; break;
            }
            Assert.True(File.Exists(source));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!));
        }
        finally
        {
            release.Set();
            await pending;
        }

        Assert.Equal(1, probes);
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
        if (action is "navigate" or "repeat")
        {
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
            Assert.Empty(paste.Platform.ClearedSequences);
            if (action == "navigate") Assert.Equal(other, paste.Session.Folder.Directory);
            else Assert.Equal(target, paste.Window.SelectedPath);
        }
        else
        {
            Assert.True(File.Exists(source));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!));
            Assert.Equal(0, paste.Platform.Completed);
            if (action == "replace") Assert.Equal(Strings.Transfer_ClipboardChanged, paste.Status);
        }
    }

    [AvaloniaFact]
    public async Task NativeClipboardRetryRecognizesFolderReplacingBoundImage()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        var identityReads = new ConcurrentQueue<bool>();
        paste.Window.TransferService = new(readFileId: path =>
        {
            identityReads.Enqueue(Dispatcher.UIThread.CheckAccess());
            return FileObjectId.Read(path);
        });
        await paste.Window.PasteFilesAsync();
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.NotEmpty(identityReads);
        Assert.DoesNotContain(true, identityReads);
        File.Move(source, source + ".old");
        Directory.CreateDirectory(source);
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.True(Directory.Exists(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source + ".old"));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaFact]
    public async Task NativeClipboardKeepsUnresolvedPathsAndRecognizesCompletedMoves()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source, source + ".missing.png", null];
        await ObserveSelectionAsync(paste.Window, target, () => paste.Press(TransferMode.Copy));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferReasonCountFormat, Strings.Transfer_Unsupported, 2), paste.Message);
        Assert.Equal(0, paste.Platform.Completed);
        await ObserveCutAsync(paste.Window, () => paste.Press(TransferMode.Move));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaFact]
    public async Task UnreadableClipboardFileSlotPreventsWholeBatchClear()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile((await paste.Window.StorageProvider.TryGetFileFromPathAsync(source))!));
        data.Add(DataTransferItem.Create(DataFormat.File, () => (IStorageItem?)null));
        await paste.Window.Clipboard!.SetDataAsync(data);
        paste.Press(TransferMode.Copy);
        await WaitUntil(() => paste.Window.SelectedPath == target);
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Contains(Strings.Transfer_Unsupported, paste.Message);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        await paste.SetFiles();
        paste.Press(TransferMode.Move);
        await WaitUntil(() => paste.Status == Strings.Transfer_CutUnsupported);
        Assert.False(paste.HasDialog);
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Equal(0, paste.Platform.Completed);
    }

    private sealed class TransferPause(string stage) : IDisposable
    {
        private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

        internal void Reach(string current)
        {
            if (current == stage && _entered.TrySetResult(Dispatcher.UIThread.CheckAccess()) &&
                !_release.Wait(TimeSpan.FromSeconds(10), _ct)) throw new TimeoutException(stage);
        }

        internal async Task WaitAsync() =>
            Assert.False(await _entered.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct));

        internal void Release() => _release.Set();
        public void Dispose() => _release.Dispose();
    }

    [AvaloniaTheory]
    [InlineData("probe", "close")]
    [InlineData("probe", "hide")]
    [InlineData("probe", "open")]
    [InlineData("probe", "replace")]
    [InlineData("probe", "suspend")]
    [InlineData("probe", "navigate")]
    [InlineData("bind", "close")]
    [InlineData("bind", "hide")]
    [InlineData("bind", "open")]
    [InlineData("bind", "replace")]
    [InlineData("bind", "suspend")]
    [InlineData("bind", "navigate")]
    [InlineData("copy", "close")]
    [InlineData("copy", "hide")]
    [InlineData("copy", "open")]
    [InlineData("copy", "replace")]
    [InlineData("copy", "suspend")]
    [InlineData("copy", "navigate")]
    [InlineData("commit", "close")]
    [InlineData("commit", "hide")]
    [InlineData("commit", "open")]
    [InlineData("commit", "replace")]
    [InlineData("commit", "suspend")]
    [InlineData("commit", "navigate")]
    public async Task NativeClipboardTransferRespectsTransitions(string stage, string action)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1, 2]);
        string second = paste.Files.Add("from/b.png", [3, 4]);
        string directory = Path.Combine(paste.Files.Directory, "to");
        string target = Path.Combine(directory, "a.png");
        string other = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "other")).FullName;
        await paste.Open(target, source, second);
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = [source, second];
        using var pause = new TransferPause(stage);
        paste.Window.TransferService = new(sameRoot: (_, _) => stage != "copy",
            copy: async (input, output, token) =>
            {
                output.WriteByte((byte)input.ReadByte());
                pause.Reach("copy");
                await input.CopyToAsync(output, token);
            })
        { OnStage = pause.Reach };
        string status = paste.Status;
        var ct = TestContext.Current.CancellationToken;
        var transfer = paste.Window.RunUiActionAsync(paste.Window.PasteFilesAsync);
        try
        {
            await pause.WaitAsync();
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(target));
            if (stage == "copy") Assert.Single(Directory.GetFiles(directory, "*.tmp"));
            switch (action)
            {
                case "close": paste.Window.Close(); break;
                case "hide": paste.Window.SuspendBrowsing(); paste.Window.Hide(); break;
                case "open": paste.Session.BeginOpen(target); break;
                case "replace": paste.Platform.ClipboardSequence++; break;
                case "suspend": paste.Window.SuspendBrowsing(); break;
                case "navigate": Assert.True(await paste.Window.OpenFolderAsync(other, ct)); break;
            }
        }
        finally
        {
            pause.Release();
            await transfer.WaitAsync(TimeSpan.FromSeconds(6), ct);
        }

        Assert.False(paste.HasDialog);
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(other));
        if (action == "navigate") Assert.Equal(other, paste.Session.Folder.Directory);
        bool stopped = action is "close" or "hide" or "replace" || (action == "suspend" && stage == "probe");
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(second));
        Assert.Equal(0, paste.Platform.Completed);
        Assert.Empty(paste.Platform.ClearedSequences);
        if (stopped || action == "open")
        {
            Assert.False(File.Exists(target));
        }
        else
        {
            Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(target));
        }
        string next = Path.Combine(directory, "b.png");
        if (stopped)
        {
            Assert.False(File.Exists(next));
            Assert.Null(paste.Message);
            Assert.Equal(action == "replace" ? Strings.Transfer_ClipboardChanged : status, paste.Status);
        }
        else
        {
            Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(next));
            if (action == "open")
            {
                Assert.Equal(target, paste.Session.PendingOpenPath);
                Assert.Contains(Strings.Transfer_InUse, paste.Message);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData("close", false)]
    [InlineData("hide", false)]
    [InlineData("close", true)]
    [InlineData("hide", true)]
    public async Task ClipboardConflictStopsWithOwner(string action, bool shown)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [2]);
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        using var pause = new TransferPause("conflict");
        paste.Window.TransferService = new() { OnStage = pause.Reach };
        string status = paste.Status;
        var transfer = paste.Window.RunUiActionAsync(paste.Window.PasteFilesAsync);
        try
        {
            await pause.WaitAsync();
            if (shown)
            {
                pause.Release();
                await WaitUntil(() => paste.HasDialog);
            }
            if (action == "close") paste.Window.Close();
            else { paste.Window.SuspendBrowsing(); paste.Window.Hide(); }
            pause.Release();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(paste.HasDialog);
            await transfer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(status, paste.Status);
            Assert.Null(paste.Message);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(target));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        }
        finally
        {
            pause.Release();
            if (!transfer.IsCompleted) paste.Window.Close();
            await transfer.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaTheory]
    [InlineData("open")]
    [InlineData("close")]
    [InlineData("change")]
    public async Task ClipboardIdentityReadCannotAuthorizeStaleCommit(string action)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        paste.Platform.Mode = TransferMode.Copy;
        using var pause = new TransferPause("identity");
        int reads = 0;
        paste.Window.TransferService = new(readFileId: path =>
        {
            if (path == source && ++reads == (action == "change" ? 1 : 2)) pause.Reach("identity");
            return FileObjectId.Read(path);
        });
        var transfer = paste.Window.RunUiActionAsync(paste.Window.PasteFilesAsync);
        try
        {
            await pause.WaitAsync();
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(target));
            if (action == "open") paste.Session.BeginOpen(target);
            else if (action == "close") paste.Window.Close();
            else paste.Platform.ClipboardSequence++;
        }
        finally
        {
            pause.Release();
            await transfer.WaitAsync(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
        }
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        if (action == "change") Assert.Equal(Strings.Transfer_ClipboardChanged, paste.Status);
        if (action == "open") Assert.Contains(Strings.Transfer_InUse, paste.Message);
    }

    [AvaloniaTheory]
    [InlineData("open")]
    [InlineData("close")]
    [InlineData("change")]
    public async Task ClipboardOverwriteChecksOwnerAndTargetAtCommit(string action)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = paste.Files.Add("to/a.png", [2]);
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        using var pause = new TransferPause("commit");
        paste.Window.TransferService = new() { OnStage = pause.Reach };
        var transfer = paste.Window.RunUiActionAsync(paste.Window.PasteFilesAsync);
        try
        {
            await WaitUntil(() => paste.HasDialog);
            Assert.Single(paste.Window.OwnedWindows, w => w.IsVisible).GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, Strings.Transfer_KeepBoth)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pause.WaitAsync();
            string copyTarget = Path.Combine(Path.GetDirectoryName(target)!, "a - 副本.png");
            if (action == "open") paste.Session.BeginOpen(copyTarget);
            else if (action == "close") paste.Window.Close();
            else paste.Platform.ClipboardSequence++;
        }
        finally
        {
            pause.Release();
            await transfer.WaitAsync(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
        }
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(target));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*.tmp"));
        if (action == "open") Assert.Contains(Strings.Transfer_InUse, paste.Message);
        if (action == "change") Assert.Equal(Strings.Transfer_ClipboardChanged, paste.Status);
    }

    [AvaloniaFact]
    public async Task ClipboardExternalChangeDuringInitialIdentityCaptureRejectsCopy()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.FilePaths = [source];
        int reads = 0;
        paste.Window.TransferService = new(readFileId: path =>
        {
            if (path == source && ++reads == 1) paste.Platform.ClipboardSequence++;
            return FileObjectId.Read(path);
        });
        await paste.Window.PasteFilesAsync();
        Assert.Equal(10u, paste.Platform.ClipboardSequence);
        Assert.False(File.Exists(target));
        Assert.Equal(Strings.Transfer_ClipboardChanged, paste.Status);
    }

    [AvaloniaFact]
    public async Task ClipboardCommitRechecksAliasWhenSessionChangesAfterResolution()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        string aliasDir = Directory.CreateSymbolicLink(Path.Combine(paste.Files.Directory, "alias-dir"), Path.GetDirectoryName(target)!).FullName;
        string alias = Path.Combine(aliasDir, "a.png");
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = [source];
        using var pause = new TransferPause("protection");
        paste.Window.TransferService = new() { OnStage = pause.Reach };
        var transfer = paste.Window.PasteFilesAsync();
        try
        {
            await pause.WaitAsync();
            paste.Session.BeginOpen(alias);
            paste.Session.Install(new(alias, false, false, false, SessionFileStamp.Read(source)), EntryOrigin.Browser);
        }
        finally
        {
            pause.Release();
            await transfer.WaitAsync(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
        }
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.False(File.Exists(target));
        Assert.Contains(Strings.Transfer_InUse, paste.Message);
        Assert.Equal(0, paste.Platform.Completed);
    }

    [AvaloniaFact]
    public async Task ClipboardCopyCancelledByHiddenBrowserAllowsCleanRetry()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = [source];
        using var pause = new TransferPause("commit");
        paste.Window.TransferService = new(sameRoot: (_, _) => false) { OnStage = pause.Reach };
        var transfer = paste.Window.PasteFilesAsync();
        try
        {
            await pause.WaitAsync();
            paste.Window.SuspendBrowsing();
            paste.Window.Hide();
        }
        finally
        {
            pause.Release();
            await transfer.WaitAsync(TimeSpan.FromSeconds(6), TestContext.Current.CancellationToken);
        }
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.False(File.Exists(target));
        Assert.Null(paste.Message);
        Assert.Equal(0, paste.Platform.Completed);
        paste.Window.Show();
        paste.Window.ResumeBrowsing();
        paste.Window.TransferService = new();
        var retry = paste.Window.PasteFilesAsync();
        await WaitUntil(() => retry.IsCompleted || paste.HasDialog);
        Assert.False(paste.HasDialog);
        await retry;
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(source));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        Assert.Empty(paste.Platform.ClearedSequences);
    }

    [AvaloniaFact]
    public async Task R5CancelledUnreachableProbeReleasesPasteImmediately()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = [source];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        paste.Window.TransferService = new()
        {
            ProbeClipboardPath = path =>
            {
                entered.TrySetResult();
                unblock.Wait();
                return TransferItem.FromClipboardPath(path);
            }
        };
        var first = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.SuspendBrowsing();
            paste.Window.Hide();
            await first.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            paste.Window.Show();
            paste.Window.ResumeBrowsing();
            Assert.True(paste.Window.CanTransfer);
            paste.Window.TransferService = new();
            await paste.Window.PasteFilesAsync();
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(target));
        }
        finally { unblock.Set(); }
    }

    [AvaloniaFact]
    public async Task R5ClipboardBusyComExceptionReportsBusyStatus()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        paste.Platform.Mode = TransferMode.Copy;
        paste.Platform.FilePaths = null;
        paste.Platform.ThrowOnRead = new System.Runtime.InteropServices.COMException("busy", unchecked((int)0x800401D0));
        await paste.Window.PasteFilesAsync();
        Assert.Equal(Strings.Transfer_ClipboardBusy, paste.Status);
    }

    private static void ReplaceSource(string source)
    {
        File.Move(source, source + ".original");
        File.WriteAllBytes(source, [7]);
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source + ".original"));
    }

    private static async Task ChooseConflict(BrowserWindow window, string label)
    {
        await WaitUntil(() => window.OwnedWindows.Any(w => w.IsVisible));
        var dialog = Assert.Single(window.OwnedWindows, w => w.IsVisible);
        dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntil(() => !dialog.IsVisible);
        // 对话框关闭后，后台传输还需处理选择并释放批次互斥。
        await WaitUntil(() => window.CanTransfer);
        await Avalonia.Threading.Dispatcher.Yield(DispatcherPriority.Background);
    }

    private sealed class PasteWindow : IDisposable
    {
        internal BrowserTestFiles Files { get; } = new();
        internal TestPlatform Platform { get; } = new();
        internal ImageSessionService Session { get; } = new();
        internal BrowserWindow Window { get; }
        internal bool HasDialog => Window.OwnedWindows.Any(w => w.IsVisible);
        internal string? Message => Window.Toast.Current?.Content.Text;
        internal string Status => Window.FindControl<TextBlock>("StatusText")!.Text ?? "";

        internal PasteWindow() => Window = new(Session, null, Files.DriveProvider,
            NoOpBrowserDirectoryWatcher.Instance, TimeProvider.System)
        { TransferPlatform = Platform };

        internal async Task Open(string target, params string[] paths)
        {
            Window.Show();
            string directory = Directory.CreateDirectory(Path.GetDirectoryName(target)!).FullName;
            Assert.True(await Window.OpenFolderAsync(directory, TestContext.Current.CancellationToken));
            await SetFiles(paths);
        }

        internal async Task SetFiles(params string[] paths)
        {
            var data = new DataTransfer();
            foreach (string path in paths)
            {
                IStorageItem? item = Directory.Exists(path) ? await Window.StorageProvider.TryGetFolderFromPathAsync(path)
                    : await Window.StorageProvider.TryGetFileFromPathAsync(path);
                data.Add(DataTransferItem.CreateFile(item!));
            }
            await Window.Clipboard!.SetDataAsync(data);
        }

        internal void Press(TransferMode mode)
        {
            while (Window.Toast.Current != null) Window.Toast.Dismiss();
            Platform.Mode = mode;
            Assert.True(NavigationTests.RaiseKey(Window.FindControl<ListBox>("ThumbnailRows")!, Key.V, KeyModifiers.Control));
        }

        public void Dispose()
        {
            Window.Close();
            Files.Dispose();
        }
    }

    private sealed class TestPlatform : IExternalTransferPlatform
    {
        internal bool Right { get; set; }
        internal TransferMode Mode { get; set; } = TransferMode.Copy;
        internal int Completed { get; private set; }
        internal bool ClearSucceeds { get; set; } = true;
        internal Action? BeforeCompletion { get; set; }
        internal List<uint> ClearedSequences { get; } = [];
        public bool IsRightButtonDown() => Right;
        public uint ClipboardSequence { get; set; } = 9;
        internal string?[]? FilePaths { get; set; }
        internal Exception? ThrowOnRead { get; set; }
        public ClipboardTransferState ReadClipboardState()
        {
            if (ThrowOnRead != null) throw ThrowOnRead;
            return new(Mode, ClipboardSequence, FilePaths);
        }
        public CutCompletionResult CompleteCut(uint sequence, nint owner)
        {
            Completed++;
            BeforeCompletion?.Invoke();
            if (sequence == 0 || ClipboardSequence == 0) return CutCompletionResult.Failed;
            if (sequence != ClipboardSequence) return CutCompletionResult.Replaced;
            if (!ClearSucceeds) return CutCompletionResult.Failed;
            ClearedSequences.Add(sequence);
            return CutCompletionResult.Cleared;
        }
    }

    private static Point HitPoint(BrowserWindow window, Control target)
    {
        // 路由测试直接 RaiseEvent。先提交布局帧，让命中测试和真实鼠标事件一样有可用的场景。
        window.UpdateLayout();
        SnapshotAssert.Settle(window);
        // 目录行延伸到最宽节点的末端，整行中点可能在视口外。拖放取可视部分的中点。
        double x = target.Bounds.Width / 2;
        if (target is TreeViewItem)
        {
            var scroll = target.FindAncestorOfType<ScrollViewer>()!;
            x = scroll.TranslatePoint(new Point(scroll.Viewport.Width / 2, 0), target)!.Value.X;
            Assert.InRange(x, 0, target.Bounds.Width);
        }
        // 空目录的说明文字在网格中心，上半部留给网格本身命中。
        var point = new Point(x, target.Bounds.Height / 3);
        var position = target.TranslatePoint(point, window)!.Value;
        var hit = window.InputHitTest(position) as Visual;
        Assert.True(hit is not null && hit.GetSelfAndVisualAncestors().Contains(target),
            $"目标 {target.Name}（{target.Bounds}），窗口坐标 {position}，命中 {hit}。");
        return point;
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }

    [AvaloniaFact]
    public void BothFileAndBackgroundMenusOfferPaste()
    {
        var window = new BrowserWindow();
        try
        {
            var background = window.FindControl<ContextMenu>("ThumbnailGridMenu")!;
            var entry = BrowserEntryMenu.Create(window, "a.png").Menu;
            foreach (var menu in new[] { background, entry })
                Assert.Contains(menu.Items.OfType<MenuItem>(), i => Equals(i.Header, "粘贴"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R6CancelledDirectoryOpenReleasesLateHandle()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        using var late = BrowserTransferDirectory.Open(Path.GetDirectoryName(target)!);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        paste.Window.OpenDirectory = _ =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return late;
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.SuspendBrowsing();
            paste.Window.Hide();
            await pending.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        }
        finally { unblock.Set(); }
        Assert.True(await Task.Run(() => SpinWait.SpinUntil(() => late.Handle.IsClosed, 2000),
            TestContext.Current.CancellationToken));
        Assert.False(File.Exists(target));
    }

    [AvaloniaFact]
    public async Task R6ControlVDuringCancellationIsHandled()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        string target = Path.Combine(paste.Files.Directory, "to", "a.png");
        await paste.Open(target, source);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        paste.Window.TransferService = new(copy: (_, _, _) => { entered.SetResult(); return unblock.Task; });
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.SuspendBrowsing();
            paste.Window.Hide();
            paste.Window.Show();
            paste.Window.ResumeBrowsing();
            Assert.False(paste.Window.CanTransfer);
            paste.Press(TransferMode.Copy);
            Assert.Contains("稍后", paste.Status);
        }
        finally { unblock.SetResult(); await pending; }
        Assert.False(File.Exists(target));
    }

    private static async Task ObserveCutAsync(BrowserWindow window, Action press)
    {
        var status = window.FindControl<TextBlock>("StatusText")!;
        window.ReportBrowserError(string.Empty);
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBlock.TextProperty && status.Text == Strings.Transfer_CutUnsupported)
                rejected.TrySetResult();
        }
        status.PropertyChanged += Observe;
        try
        {
            press();
            await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(window.CanTransfer);
        }
        finally { status.PropertyChanged -= Observe; }
    }

    private static async Task ObserveSelectionAsync(BrowserWindow window, string target, Action press)
    {
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe()
        {
            if (window.SelectedPath == target) selected.TrySetResult();
        }
        window.TileSelectionChanged += Observe;
        try
        {
            press();
            await selected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally { window.TileSelectionChanged -= Observe; }
    }

    [AvaloniaTheory]
    [InlineData("native", false)]
    [InlineData("framework", true)]
    [InlineData("framework", false)]
    [InlineData("menu", true)]
    [InlineData("menu", false)]
    public async Task R6ClipboardOnlyOpenFailureIsBusy(string entry, bool busy)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [1]);
        await paste.Open(Path.Combine(paste.Files.Directory, "to", "a.png"), source);
        var failure = new System.Runtime.InteropServices.COMException("clipboard-test",
            busy ? unchecked((int)0x800401D0) : unchecked((int)0x80004005));
        if (entry == "native") paste.Platform.ThrowOnRead = failure;
        else if (entry == "framework")
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(DataFormat.File, () => throw failure));
            await paste.Window.Clipboard!.SetDataAsync(data);
        }
        var events = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(events.Enqueue);
        if (entry == "menu")
        {
            var menu = BrowserEntryMenu.Create(paste.Window, source, path =>
            {
                Assert.Equal(source, path);
                return Task.FromException(failure);
            }).Menu;
            menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, Strings.Browser_CopyPath))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        else await paste.Window.RunUiActionAsync(paste.Window.PasteFilesAsync);
        Assert.Equal(busy ? Strings.Transfer_ClipboardBusy : "操作失败，请重试。", paste.Status);
        Assert.Equal(!busy, events.Any(e => e.Level == EditorDiagnosticLevel.Error && e.ExceptionMessage == "clipboard-test"));
    }

    [AvaloniaFact]
    public async Task R7PasteDirectoryReplacedBeforeOpenSkipsWithoutWriting()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string targetDir = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "to")).FullName;
        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        long generationBefore = paste.Window.Generation;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending = paste.Window.PasteFilesAsync();
        string originalDir = targetDir + "-original";
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Move(targetDir, originalDir);
            Directory.CreateDirectory(targetDir);
        }
        finally
        {
            unblock.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(originalDir));
        Assert.NotNull(paste.Window.Toast.Current);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), paste.Window.Toast.Current!.Content.Title);
        Assert.Contains(Strings.Transfer_DirectoryChanged, paste.Window.Toast.Current.Content.Text);
        Assert.True(paste.Window.Generation > generationBefore);
    }

    [AvaloniaFact]
    public async Task R7TreeDropDirectoryReplacedBeforeOpenSkipsWithoutWriting()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("current/a.png", [33, 44]);
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "other")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            string current = Path.GetDirectoryName(source)!;
            Assert.True(await window.OpenFolderAsync(current, TestContext.Current.CancellationToken));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            TreeViewItem? row = null;
            await WaitUntil(() =>
            {
                var node = tree.Items.OfType<DirectoryTreeItem>().FirstOrDefault(n => n.DirectoryPath == targetDir);
                row = tree.ContainerOf(node) as TreeViewItem;
                return row is not null && row.Bounds.Height > 0;
            });
            long generationBefore = window.Generation;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var unblock = new ManualResetEventSlim();
            var originalOpen = window.OpenDirectory;
            window.OpenDirectory = target =>
            {
                entered.SetResult();
                unblock.Wait(TestContext.Current.CancellationToken);
                return originalOpen(target);
            };
            using var item = await window.StorageProvider.TryGetFileFromPathAsync(source);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(item!));
            var point = HitPoint(window, row!);
            string originalDir = targetDir + "-original";
            try
            {
                row!.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, row, point, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Directory.Move(targetDir, originalDir);
                Directory.CreateDirectory(targetDir);
            }
            finally { unblock.Set(); }
            await WaitUntil(() => window.Toast.Current != null && window.CanTransfer);
            Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir));
            Assert.Empty(Directory.EnumerateFileSystemEntries(originalDir));
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), window.Toast.Current!.Content.Title);
            Assert.Contains(Strings.Transfer_DirectoryChanged, window.Toast.Current.Content.Text);
            Assert.True(window.Generation > generationBefore);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R7UnverifiedTreeTargetRejectsWithoutWritingAndRefreshes()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("current/a.png", [55, 66]);
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "unverified")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(Path.GetDirectoryName(source)!, TestContext.Current.CancellationToken));
            long generationBefore = window.Generation;
            await window.DropFilesAsync([new(source)], new BrowserTargetDirectory(targetDir, null), TransferMode.Copy, false, default);
            Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir));
            Assert.NotNull(window.Toast.Current);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), window.Toast.Current!.Content.Title);
            Assert.Contains(Strings.Transfer_DirectoryChanged, window.Toast.Current.Content.Text);
            Assert.True(window.Generation > generationBefore);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R8TreeDropVanishedDirectoryBeforeOpenRefreshesTreeAndNotifiesChanged()
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("current/a.png", [11, 22]);
        string targetDir = Directory.CreateDirectory(Path.Combine(files.Directory, "vanishing")).FullName;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            string current = Path.GetDirectoryName(source)!;
            Assert.True(await window.OpenFolderAsync(current, TestContext.Current.CancellationToken));
            var tree = window.FindControl<DirectoryTree>("Folders")!;
            TreeViewItem? row = null;
            await WaitUntil(() =>
            {
                var node = tree.Items.OfType<DirectoryTreeItem>().FirstOrDefault(n => n.DirectoryPath == targetDir);
                row = tree.ContainerOf(node) as TreeViewItem;
                return row is not null && row.Bounds.Height > 0;
            });
            long generationBefore = window.Generation;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var unblock = new ManualResetEventSlim();
            var originalOpen = window.OpenDirectory;
            window.OpenDirectory = target =>
            {
                entered.SetResult();
                unblock.Wait(TestContext.Current.CancellationToken);
                return originalOpen(target);
            };
            using var item = await window.StorageProvider.TryGetFileFromPathAsync(source);
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(item!));
            var point = HitPoint(window, row!);
            try
            {
                row!.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, data, row, point, KeyModifiers.None)
                { DragEffects = DragDropEffects.Copy });
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Directory.Delete(targetDir);
            }
            finally { unblock.Set(); }
            await WaitUntil(() => window.CanTransfer);
            Assert.False(Directory.Exists(targetDir));
            Assert.NotNull(window.Toast.Current);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), window.Toast.Current!.Content.Title);
            Assert.Contains(Strings.Transfer_DirectoryChanged, window.Toast.Current.Content.Text);
            Assert.True(window.Generation > generationBefore);
            Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R8PasteVanishedDirectoryBeforeOpenRefreshesTreeAndNotifiesChanged()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string targetDir = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "to")).FullName;
        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        await WaitUntil(() => tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Delete(targetDir);
        }
        finally
        {
            unblock.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        Assert.False(Directory.Exists(targetDir));
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.True(toast.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
            toast.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true);
        Assert.Null(tree.SelectedItem);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
    }

    [AvaloniaFact]
    public async Task R8PasteDirectoryChangedReportsActualClipboardCount()
    {
        using var paste = new PasteWindow();
        string a = paste.Files.Add("from/a.png", [11, 22]);
        string b = paste.Files.Add("from/b.png", [33, 44]);
        string c = paste.Files.Add("from/c.png", [55, 66]);
        string targetDir = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "to")).FullName;
        await paste.Open(Path.Combine(targetDir, "a.png"), a, b, c);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Move(targetDir, targetDir + "-original");
            Directory.CreateDirectory(targetDir);
        }
        finally
        {
            unblock.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetDir + "-original"));
        Assert.NotNull(paste.Window.Toast.Current);
        // 汇总里的跳过数是剪贴板清单的实际项数，与拖放入口的 files.Length 同义，不是占位的 1。
        var toast = paste.Window.Toast.Current!.Content;
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 3), toast.Title);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferReasonCountFormat, Strings.Transfer_DirectoryChanged, 3), toast.Text);
    }

    [AvaloniaTheory]
    [InlineData("fixed-null")]
    [InlineData("fixed-mismatch")]
    [InlineData("fixed-missing")]
    [InlineData("not-ready")]
    public async Task R9WindowsFirstOpenIdentityAndNotReadyNotifyDirectoryChangedAndRefresh(string scenario)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string targetDir = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "to")).FullName;
        paste.Files.Add("to/existing.png", [9, 8]);
        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        var expectedId = paste.Session.Folder.DirectoryId;
        Assert.NotNull(expectedId);
        long generationBefore = paste.Window.Generation;

        const string volumeRoot = @"\\?\Volume{32bb34df-f498-48cc-9a35-68bbbeef5d93}\";
        const string canonical = volumeRoot + @"parent\to";
        var otherId = new FileObjectId(expectedId.Value.Volume, expectedId.Value.Low + 99, expectedId.Value.High);
        int call = 0;

        var binding = new BrowserTransferDirectory.WindowsBinding(
            OpenDirectory: (path, ancestor) =>
            {
                if (scenario == "not-ready") throw BrowserTransferDirectory.FromWin32Error(21);
                if (scenario == "fixed-missing" && !ancestor && path == canonical)
                    throw new DirectoryNotFoundException("canonical missing");
                return new SafeFileHandle(++call, ownsHandle: false);
            },
            GetAttributes: _ => FileAttributes.Directory,
            ReadHandleId: handle =>
            {
                if (handle.DangerousGetHandle() == 1) return expectedId;
                return scenario switch
                {
                    "fixed-null" => null,
                    "fixed-mismatch" => otherId,
                    _ => expectedId
                };
            },
            FinalPath: (_, _) => canonical,
            DriveType: _ => scenario == "not-ready" ? 2u : 3u,
            NormalizePath: _ => scenario == "not-ready" ? @"E:\parent\to" : @"C:\parent\to");

        // 直接走生产 BrowserTransferDirectory.Open(BrowserTargetDirectory)，不替换 window.OpenDirectory。
        using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            await paste.Window.PasteFilesAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // 零写入、弹出目录变化气泡并刷新目录列表与目录树。
        Assert.False(File.Exists(Path.Combine(targetDir, "a.png")));
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), toast.Title);
        Assert.Contains(Strings.Transfer_DirectoryChanged, toast.Text);
        Assert.True(paste.Window.Generation > generationBefore);
    }

    [AvaloniaFact]
    public async Task R9PasteVanishedCurrentDirectoryClearsThumbnailsAndPreservesLaterNavigation()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string targetDir = Path.GetDirectoryName(oldFile)!;
        string keepFile = paste.Files.Add("other/keep.png", [55, 66]);
        string otherDir = Path.GetDirectoryName(keepFile)!;

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        var previewPanel = paste.Window.FindControl<Grid>("PreviewPanel")!;
        await WaitUntil(() => rows.Items.Count == 1 && tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);
        Assert.NotNull(paste.Window.DisplayedSelectionForTest);
        Assert.True(previewPanel.IsVisible);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Delete(targetDir, recursive: true);
        }
        finally
        {
            unblock.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // 当前粘贴目录消失后：旧缩略图行、选中与预览全部清除，树与缩略图区状态一致，禁止对旧目录再传输。
        Assert.False(Directory.Exists(targetDir));
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.True(toast.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
            toast.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true);
        Assert.Null(tree.SelectedItem);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
        Assert.Empty(rows.Items);
        Assert.Equal(string.Empty, paste.Session.Folder.Directory);
        Assert.Null(paste.Session.Selection.Path);
        Assert.Null(paste.Window.DisplayedSelectionForTest);
        Assert.False(paste.Window.CanTransfer);

        // 场景二：切换到有效目录后，打开不存在的其他目录失败不会误清当前有效目录。
        paste.Window.OpenDirectory = originalOpen;
        Assert.True(await paste.Window.OpenFolderAsync(otherDir, TestContext.Current.CancellationToken));
        paste.Session.SelectInBrowser(keepFile);
        await WaitUntil(() => rows.Items.Count == 1 && paste.Session.Selection.Path == keepFile);
        Assert.False(await paste.Window.OpenFolderAsync(Path.Combine(paste.Files.Directory, "never-existed"),
            TestContext.Current.CancellationToken));
        Assert.Equal(otherDir, paste.Session.Folder.Directory);
        Assert.Single(rows.Items);
        Assert.Equal(keepFile, paste.Session.Selection.Path);

        // 场景三：粘贴旧目录在打开前被删、期间已导航到新目录 otherDir，收尾刷新须保留后来导航的结果。
        string vanishing2 = Path.GetDirectoryName(paste.Files.Add("vanish2/gone.png", [77, 88]))!;
        Assert.True(await paste.Window.OpenFolderAsync(vanishing2, TestContext.Current.CancellationToken));
        await WaitUntil(() => rows.Items.Count == 1 && paste.Session.Folder.Directory == vanishing2 && paste.Window.CanTransfer);
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock2 = new ManualResetEventSlim();
        paste.Window.OpenDirectory = target =>
        {
            entered2.SetResult();
            unblock2.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending2 = paste.Window.PasteFilesAsync();
        try
        {
            await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Delete(vanishing2, recursive: true);
            Assert.True(await paste.Window.OpenFolderAsync(otherDir, TestContext.Current.CancellationToken));
            paste.Session.SelectInBrowser(keepFile);
        }
        finally
        {
            unblock2.Set();
            await pending2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.Equal(otherDir, paste.Session.Folder.Directory);
        Assert.Single(rows.Items);
        Assert.Equal(keepFile, paste.Session.Selection.Path);
        await WaitUntil(() => tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == otherDir);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == vanishing2);
    }

    [AvaloniaTheory]
    [InlineData(@"\\server\share\images", true)]
    [InlineData(@"C:\link-to-unc\images", false)]
    public async Task R9WindowsDisconnectedUncTargetShowsLocalTargetRequiredInWindow(string targetPath, bool expectZeroOpenCalls)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [11, 22]);
        string currentDir = Path.GetDirectoryName(source)!;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(currentDir, TestContext.Current.CancellationToken));
            int openCalls = 0;
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => { openCalls++; throw BrowserTransferDirectory.FromWin32Error(53); },
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => new FileObjectId(1, 2, 3),
                FinalPath: (_, _) => null,
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                await window.DropFilesAsync(
                    [new TransferItem(source)],
                    new BrowserTargetDirectory(targetPath, new FileObjectId(1, 2, 3)),
                    TransferMode.Copy,
                    right: false,
                    new Point(10, 10)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }

            var status = window.FindControl<TextBlock>("StatusText")!;
            Assert.Equal(Strings.Transfer_LocalTargetRequired, status.Text);
            Assert.Null(window.Toast.Current);
            if (expectZeroOpenCalls) Assert.Equal(0, openCalls);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R9HiddenWindowResumeAfterVanishedPasteDirectoryClearsThumbnails()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string targetDir = Path.GetDirectoryName(oldFile)!;

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        await WaitUntil(() => rows.Items.Count == 1 && tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            entered.SetResult();
            unblock.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };
        var pending = paste.Window.PasteFilesAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.HideForEditor();
            Directory.Delete(targetDir, recursive: true);
        }
        finally
        {
            unblock.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        paste.Window.Show();
        paste.Window.ResumeBrowsing();
        await WaitUntil(() => paste.Session.Folder.Directory.Length == 0 && rows.Items.Count == 0 &&
            tree.SelectedItem is null && tree.Items.OfType<DirectoryTreeItem>().All(n => n.DirectoryPath != targetDir));

        Assert.Empty(rows.Items);
        Assert.Null(paste.Session.Selection.Path);
        Assert.False(paste.Window.CanTransfer);
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.True(toast.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
            toast.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true);
    }

    [AvaloniaTheory]
    [InlineData("first-open-1167")]
    [InlineData("first-guid-1167")]
    public async Task R10WindowsFirstOpen1167NotifiesDirectoryChangedAndRefreshes(string scenario)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string targetDir = Directory.CreateDirectory(Path.Combine(paste.Files.Directory, "to")).FullName;
        paste.Files.Add("to/existing.png", [9, 8]);
        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        long generationBefore = paste.Window.Generation;

        var binding = new BrowserTransferDirectory.WindowsBinding(
            OpenDirectory: (_, _) => scenario == "first-open-1167"
                ? throw BrowserTransferDirectory.FromWin32Error(1167)
                : new SafeFileHandle(1, ownsHandle: false),
            GetAttributes: _ => FileAttributes.Directory,
            ReadHandleId: _ => paste.Session.Folder.DirectoryId,
            FinalPath: (_, _) => null,
            DriveType: _ => scenario == "first-open-1167" ? 1u : 2u,
            NormalizePath: _ => @"E:\removed\to",
            FinalPathWithError: (_, _) => (null, 1167));

        using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            await paste.Window.PasteFilesAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(Path.Combine(targetDir, "a.png")));
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, 0, 1), toast.Title);
        Assert.Contains(Strings.Transfer_DirectoryChanged, toast.Text);
        Assert.True(paste.Window.Generation > generationBefore);
    }

    [AvaloniaFact]
    public async Task R10PasteVanishedDirectoryFollowedByFailedNavigationClearsStaleListAndDisablesTransfer()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string targetDir = Path.GetDirectoryName(oldFile)!;
        string missingDir = Path.Combine(paste.Files.Directory, "missing-b");

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        var previewPanel = paste.Window.FindControl<Grid>("PreviewPanel")!;
        await WaitUntil(() => rows.Items.Count == 1 && tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);
        Assert.True(paste.Window.CanTransfer);

        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblockOpen = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            openEntered.SetResult();
            unblockOpen.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };

        var navEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNav = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        paste.Session.BeforeRefreshForTest = async (dir, ct) =>
        {
            if (dir == missingDir)
            {
                navEntered.TrySetResult();
                await releaseNav.Task.WaitAsync(ct);
            }
        };

        var pendingPaste = paste.Window.PasteFilesAsync();
        Task<bool>? pendingNav = null;
        try
        {
            await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Directory.Delete(targetDir, recursive: true);

            // 启动到不存在目录 B 的导航并暂停其完成回调，使粘贴收尾时 _refresh 正由 B 持有。
            pendingNav = paste.Window.OpenFolderAsync(missingDir, TestContext.Current.CancellationToken);
            await navEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // 先释放粘贴，等待目录变化气泡出现，再让 B 返回读取失败。
            unblockOpen.Set();
            await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.NotNull(paste.Window.Toast.Current);
            var toast = paste.Window.Toast.Current!.Content;
            Assert.True(toast.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
                toast.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true);

            releaseNav.TrySetResult();
            Assert.False(await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            unblockOpen.Set();
            releaseNav.TrySetResult();
            if (pendingNav != null)
                await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        // B 失败后须重验并清空已删除旧目录 A 的缩略图行、选中与预览，且禁止再次传输。
        await WaitUntil(() => rows.Items.Count == 0 && paste.Session.Folder.Directory.Length == 0 && !paste.Window.CanTransfer);
        Assert.Empty(rows.Items);
        Assert.Equal(string.Empty, paste.Session.Folder.Directory);
        Assert.Null(paste.Session.Selection.Path);
        Assert.Null(paste.Window.DisplayedSelectionForTest);
        Assert.False(paste.Window.CanTransfer);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
    }

    [AvaloniaTheory]
    [InlineData("smb-null-identity")]
    [InlineData("error-1201")]
    public async Task R10WindowsLocalPathToNetworkVolumeAnd1201ShowLocalTargetRequiredInWindow(string scenario)
    {
        using var files = new BrowserTestFiles();
        string source = files.Add("from/a.png", [11, 22]);
        string currentDir = Path.GetDirectoryName(source)!;
        var window = new BrowserWindow(new ImageSessionService(), null, files.DriveProvider)
        { Width = 1100, Height = 700 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(currentDir, TestContext.Current.CancellationToken));
            var binding = new BrowserTransferDirectory.WindowsBinding(
                OpenDirectory: (_, _) => scenario == "error-1201"
                    ? throw BrowserTransferDirectory.FromWin32Error(1201)
                    : new SafeFileHandle(1, ownsHandle: false),
                GetAttributes: _ => FileAttributes.Directory,
                ReadHandleId: _ => scenario == "smb-null-identity" ? null : new FileObjectId(1, 2, 3),
                FinalPath: (_, _) => @"\\?\UNC\server\share\images",
                DriveType: _ => 3,
                NormalizePath: static p => p);

            using (BrowserTransferDirectory.OverrideWindowsBindingForTest(binding))
            {
                await window.DropFilesAsync(
                    [new TransferItem(source)],
                    new BrowserTargetDirectory(@"C:\link-to-smb\images", new FileObjectId(1, 2, 3)),
                    TransferMode.Copy,
                    right: false,
                    new Point(10, 10)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }

            var status = window.FindControl<TextBlock>("StatusText")!;
            Assert.Equal(Strings.Transfer_LocalTargetRequired, status.Text);
            Assert.Null(window.Toast.Current);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task R11HiddenReturnVanishedDirectoryFollowedByFailedNavigationClearsStaleListAndDisablesTransfer()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string targetDir = Path.GetDirectoryName(oldFile)!;
        string missingDir = Path.Combine(paste.Files.Directory, "missing-b");

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        var previewPanel = paste.Window.FindControl<Grid>("PreviewPanel")!;
        await WaitUntil(() => rows.Items.Count == 1 &&
            tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir &&
            paste.Window.DisplayedSelectionForTest is not null && previewPanel.IsVisible);
        Assert.True(paste.Window.CanTransfer);

        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblockOpen = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            openEntered.SetResult();
            unblockOpen.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };

        var pendingPaste = paste.Window.PasteFilesAsync();
        try
        {
            await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.HideForEditor();
            Directory.Delete(targetDir, recursive: true);
        }
        finally
        {
            unblockOpen.Set();
            await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        var refreshAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReadExited(long _, string dir, bool wasOwner)
        {
            if (dir == targetDir) aExited.TrySetResult(wasOwner);
        }
        paste.Window.FolderReadExitedForTest += OnReadExited;
        paste.Session.BeforeRefreshForTest = async (dir, ct) =>
        {
            if (dir == targetDir && refreshAEntered.TrySetResult())
                await releaseA.Task.WaitAsync(ct);
            else if (dir == missingDir && navBEntered.TrySetResult())
                await releaseB.Task.WaitAsync(ct);
        };

        Task<bool>? pendingNav = null;
        try
        {
            paste.Window.Show();
            paste.Window.ResumeBrowsing();
            await refreshAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            pendingNav = paste.Window.OpenFolderAsync(missingDir, TestContext.Current.CancellationToken);
            await navBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // 先释放返回时对 A 的重读，待其退出且 B 仍占槽、树刷新仍待办后，再放行对不存在目录 B 的导航。
            releaseA.TrySetResult();
            Assert.False(await aExited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(paste.Window.HasActiveFolderRead);
            Assert.True(paste.Window.HasPendingTreeReload);

            releaseB.TrySetResult();
            Assert.False(await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            paste.Window.FolderReadExitedForTest -= OnReadExited;
            releaseA.TrySetResult();
            releaseB.TrySetResult();
            if (pendingNav != null)
                await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        await WaitUntil(() => rows.Items.Count == 0 &&
            paste.Session.Folder.Directory.Length == 0 &&
            !paste.Window.CanTransfer &&
            tree.Items.OfType<DirectoryTreeItem>().All(n => n.DirectoryPath != targetDir));
        Assert.Empty(rows.Items);
        Assert.Equal(string.Empty, paste.Session.Folder.Directory);
        Assert.Null(paste.Session.Selection.Path);
        Assert.Null(paste.Window.DisplayedSelectionForTest);
        Assert.False(paste.Window.CanTransfer);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
        Assert.NotNull(paste.Window.Toast.Current);
        var toast = paste.Window.Toast.Current!.Content;
        Assert.True(toast.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
            toast.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true);
    }

    [AvaloniaFact]
    public async Task R11HiddenReturnVanishedDirectoryFollowedBySuccessfulNavigationPreservesNewDirectoryAndReloadsTree()
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string otherFile = paste.Files.Add("other/c.png", [77, 88]);
        string targetDir = Path.GetDirectoryName(oldFile)!;
        string otherDir = Path.GetDirectoryName(otherFile)!;

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        await WaitUntil(() => rows.Items.Count == 1 &&
            tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);

        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblockOpen = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            openEntered.SetResult();
            unblockOpen.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };

        var pendingPaste = paste.Window.PasteFilesAsync();
        try
        {
            await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.HideForEditor();
            Directory.Delete(targetDir, recursive: true);
        }
        finally
        {
            unblockOpen.Set();
            await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        var refreshAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navCEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnReadExited(long _, string dir, bool wasOwner)
        {
            if (dir == targetDir) aExited.TrySetResult(wasOwner);
        }
        paste.Window.FolderReadExitedForTest += OnReadExited;
        paste.Session.BeforeRefreshForTest = async (dir, ct) =>
        {
            if (dir == targetDir && refreshAEntered.TrySetResult())
                await releaseA.Task.WaitAsync(ct);
            else if (dir == otherDir && navCEntered.TrySetResult())
                await releaseC.Task.WaitAsync(ct);
        };

        Task<bool>? pendingNav = null;
        try
        {
            paste.Window.Show();
            paste.Window.ResumeBrowsing();
            await refreshAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            pendingNav = paste.Window.OpenFolderAsync(otherDir, TestContext.Current.CancellationToken);
            await navCEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            releaseA.TrySetResult();
            Assert.False(await aExited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(paste.Window.HasActiveFolderRead);
            Assert.True(paste.Window.HasPendingTreeReload);

            releaseC.TrySetResult();
            Assert.True(await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            paste.Window.FolderReadExitedForTest -= OnReadExited;
            releaseA.TrySetResult();
            releaseC.TrySetResult();
            if (pendingNav != null)
                await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        await WaitUntil(() => tree.Items.OfType<DirectoryTreeItem>().All(n => n.DirectoryPath != targetDir) &&
            tree.SelectedItem is DirectoryTreeItem selected && selected.DirectoryPath == otherDir);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(otherDir, paste.Session.Folder.Directory);
        Assert.Single(rows.Items);
        Assert.Single(paste.Session.Folder.Files);
        Assert.Equal(otherFile, paste.Session.Folder.Files[0].Path);
        Assert.True(paste.Window.CanTransfer);
        Assert.DoesNotContain(tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == targetDir);
        Assert.Equal(otherDir, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R11HiddenReturnRecreatedDirectoryRecoversWithoutClearing(bool interruptedByFailedNavigation)
    {
        using var paste = new PasteWindow();
        string source = paste.Files.Add("from/a.png", [11, 22]);
        string oldFile = paste.Files.Add("to/old.png", [33, 44]);
        string targetDir = Path.GetDirectoryName(oldFile)!;
        string missingDir = Path.Combine(paste.Files.Directory, "missing-b");

        await paste.Open(Path.Combine(targetDir, "a.png"), source);
        paste.Session.SelectInBrowser(oldFile);
        var rows = paste.Window.FindControl<ListBox>("ThumbnailRows")!;
        var tree = paste.Window.FindControl<DirectoryTree>("Folders")!;
        await WaitUntil(() => rows.Items.Count == 1 &&
            tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == targetDir);

        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblockOpen = new ManualResetEventSlim();
        var originalOpen = paste.Window.OpenDirectory;
        paste.Window.OpenDirectory = target =>
        {
            openEntered.SetResult();
            unblockOpen.Wait(TestContext.Current.CancellationToken);
            return originalOpen(target);
        };

        var pendingPaste = paste.Window.PasteFilesAsync();
        try
        {
            await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            paste.Window.HideForEditor();
            Directory.Delete(targetDir, recursive: true);
        }
        finally
        {
            unblockOpen.Set();
            await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        string recreated;
        if (!interruptedByFailedNavigation)
        {
            recreated = paste.Files.Add("to/recreated.png", [55, 66]);
            paste.Window.Show();
            paste.Window.ResumeBrowsing();
        }
        else
        {
            var refreshAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var navBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var aExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnReadExited(long _, string dir, bool wasOwner)
            {
                if (dir == targetDir) aExited.TrySetResult(wasOwner);
            }
            paste.Window.FolderReadExitedForTest += OnReadExited;
            paste.Session.BeforeRefreshForTest = async (dir, ct) =>
            {
                if (dir == targetDir && refreshAEntered.TrySetResult())
                    await releaseA.Task.WaitAsync(ct);
                else if (dir == missingDir && navBEntered.TrySetResult())
                    await releaseB.Task.WaitAsync(ct);
            };

            Task<bool>? pendingNav = null;
            try
            {
                paste.Window.Show();
                paste.Window.ResumeBrowsing();
                await refreshAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                pendingNav = paste.Window.OpenFolderAsync(missingDir, TestContext.Current.CancellationToken);
                await navBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                releaseA.TrySetResult();
                Assert.False(await aExited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                Assert.True(paste.Window.HasActiveFolderRead);
                Assert.True(paste.Window.HasPendingTreeReload);

                recreated = paste.Files.Add("to/recreated.png", [55, 66]);

                releaseB.TrySetResult();
                Assert.False(await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            }
            finally
            {
                paste.Window.FolderReadExitedForTest -= OnReadExited;
                releaseA.TrySetResult();
                releaseB.TrySetResult();
                if (pendingNav != null)
                    await pendingNav.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
        }

        await WaitUntil(() => paste.Session.Folder.Files.Count == 1 &&
            paste.Session.Folder.Files[0].Path == recreated &&
            rows.Items.Count == 1 &&
            paste.Window.CanTransfer &&
            tree.SelectedItem is DirectoryTreeItem selected && selected.DirectoryPath == targetDir);
        Assert.Equal(targetDir, paste.Session.Folder.Directory);
        Assert.Single(rows.Items);
        Assert.Single(paste.Session.Folder.Files);
        Assert.Equal(recreated, paste.Session.Folder.Files[0].Path);
        Assert.True(paste.Window.CanTransfer);
        Assert.Equal(targetDir, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
    }

    private enum R12Entry { Visible, EditorReturn }
    private enum R12DiskGroup { F0, F1, T1, T2 }
    private enum R12NavKind { SameSuccess, SameFail, OtherSuccess, OtherFail }
    private enum R12ReleaseOrder { Early, Late, LateBeforeRetry, LateAfterRetry }
    private enum R12HideMode { SuspendOnly, HideOnly, HideForEditor }
    private enum R12Vector { W, E, N, S, C, V }

    private sealed class R12Fixture : IDisposable
    {
        public static readonly byte[] ValidPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        public PasteWindow Paste { get; } = new();
        public ImageSessionService Session => Paste.Session;
        public BrowserWindow Window => Paste.Window;
        public ListBox Rows { get; }
        public DirectoryTree Tree { get; }
        public Grid PreviewPanel { get; }
        public TextBlock StatusText { get; }
        public string SourceFile { get; }
        public string OldFile { get; }
        public string TargetDir { get; }
        public string TargetAliasPath { get; }
        public string KeepFile { get; }
        public string OtherDir { get; }
        public string MissingDir { get; }
        public string ActiveFile { get; }
        public EditorSession InitialActive { get; private set; } = null!;
        public long InitialGen { get; private set; }
        public long InitialNavGen { get; private set; }
        public DirectoryTreeItem InitialTreeRoot { get; private set; } = null!;
        public List<long> ChangedGenerations { get; } = [];
        public List<(long Id, string Directory)> StartedReads { get; } = [];
        public int DirectoryChangedToastCount { get; private set; }
        public bool CanTransferObservedTrueWhileTracked { get; private set; }
        public bool ListingShownWhileTracked { get; private set; }
        private bool _trackCanTransfer;
        private object? _lastToast;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _readExits = new();
        private readonly List<TaskCompletionSource> _gates = [];
        private readonly List<string> _cleanupDirs = [];
        private readonly Func<BrowserTargetDirectory, BrowserTransferDirectory> _originalOpen;

        public TaskCompletionSource CreateGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gates) _gates.Add(gate);
            return gate;
        }

        public static void WaitBlockingGate(TaskCompletionSource gate, CancellationToken ct = default)
        {
            if (!gate.Task.Wait(TimeSpan.FromSeconds(10), ct))
                throw new TimeoutException("R12 blocking test gate timed out.");
        }

        public static Task WaitAsyncGate(TaskCompletionSource gate, CancellationToken ct = default) =>
            gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public R12Fixture()
        {
            SourceFile = Paste.Files.Add("from/a.png", ValidPng);
            OldFile = Paste.Files.Add("to/old.png", ValidPng);
            TargetDir = Path.GetDirectoryName(OldFile)!;
            TargetAliasPath = Path.Combine(TargetDir, "..", Path.GetFileName(TargetDir), ".");
            KeepFile = Paste.Files.Add("other/keep.png", ValidPng);
            OtherDir = Path.GetDirectoryName(KeepFile)!;
            MissingDir = Path.Combine(Paste.Files.Directory, "missing-c");
            ActiveFile = Paste.Files.Add("active/open.png", ValidPng);
            Rows = Window.FindControl<ListBox>("ThumbnailRows")!;
            Tree = Window.FindControl<DirectoryTree>("Folders")!;
            PreviewPanel = Window.FindControl<Grid>("PreviewPanel")!;
            StatusText = Window.FindControl<TextBlock>("StatusText")!;
            _originalOpen = Window.OpenDirectory;
        }

        public async Task InitializeAsync()
        {
            Session.BeginOpen(ActiveFile);
            Session.Install(new SessionDocument(ActiveFile, false, false, false,
                new SessionFileStamp(ValidPng.Length, DateTime.UnixEpoch)), EntryOrigin.Browser);
            InitialActive = Session.Active!;

            await Paste.Open(Path.Combine(TargetDir, "a.png"), SourceFile);
            Session.SelectInBrowser(OldFile);
            await WaitUntil(() => Rows.Items.Count == 1 &&
                Tree.SelectedItem is DirectoryTreeItem item && item.DirectoryPath == TargetDir &&
                Tree.Items.OfType<DirectoryTreeItem>().Any(n => n.DirectoryPath == OtherDir) &&
                Window.DisplayedSelectionForTest == OldFile &&
                PreviewPanel.IsVisible &&
                Window.CanTransfer);

            InitialGen = Session.Folder.Generation;
            InitialNavGen = Window.NavigationGeneration;
            InitialTreeRoot = Tree.Items.OfType<DirectoryTreeItem>().First();

            Session.Changed += OnSessionChanged;
            Window.TileSelectionChanged += OnTileSelectionChanged;
            Window.Toast.Changed += OnToastChanged;
            Window.FolderReadStartedForTest += OnFolderReadStarted;
            Window.FolderReadExitedForTest += OnFolderReadExited;
        }

        private void OnFolderReadStarted(long id, string directory)
        {
            StartedReads.Add((id, directory));
            _readExits.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        private void OnFolderReadExited(long id, string directory, bool wasOwner)
        {
            _readExits.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(wasOwner);
        }

        public long ReadIdAt(int index) => StartedReads[index].Id;

        public Task<bool> WaitReadExitedAsync(long readId) =>
            _readExits.GetOrAdd(readId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously))
                .Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        private void OnSessionChanged()
        {
            ChangedGenerations.Add(Session.Folder.Generation);
            TrackWithdrawnListing();
        }

        private void OnTileSelectionChanged() => TrackWithdrawnListing();

        /// <summary>
        /// 追踪窗口内的每一次同步回调（会话提交、选中变化）都取样：待验期间旧列表不得重新出现，传输不得放开。
        /// 恢复旧列表与紧接着的重新扣住即使发生在同一段同步续体里，这里也能看见中间那一瞬。
        /// </summary>
        private void TrackWithdrawnListing()
        {
            if (!_trackCanTransfer)
                return;
            if (Window.CanTransfer && !CanTransferObservedTrueWhileTracked)
            {
                CanTransferObservedTrueWhileTracked = true;
                FirstLeakTrace = Environment.StackTrace;
            }
            if (UiRowPaths().Length > 0 && !ListingShownWhileTracked)
            {
                ListingShownWhileTracked = true;
                FirstLeakTrace = Environment.StackTrace;
            }
        }

        /// <summary>第一次取到违例样本时的调用栈，随断言消息输出，便于区分登记前后的取样。</summary>
        public string? FirstLeakTrace { get; private set; }

        public void AssertWithdrawnThroughoutTrackedWindow()
        {
            Assert.False(CanTransferObservedTrueWhileTracked, FirstLeakTrace);
            Assert.False(ListingShownWhileTracked, FirstLeakTrace);
        }

        /// <summary>
        /// 等目录变化待办在窗口登记后再开始追踪：登记之前粘贴仍在途，旧列表是合法的，不属于待验窗口。
        /// 登记、撤下旧列表与启动第一次重读在同一段同步续体里完成，谓词成立时窗口已处于 W。
        /// </summary>
        public async Task BeginTrackCanTransferDisabledWhenRegisteredAsync()
        {
            await WaitUntil(() => Window.HasPendingDirectoryChange);
            BeginTrackCanTransferDisabled();
        }

        private void OnToastChanged(object? sender, EventArgs e)
        {
            var current = Window.Toast.Current;
            if (current is null || ReferenceEquals(current, _lastToast))
                return;
            _lastToast = current;
            var content = current.Content;
            if (content.Title?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true ||
                content.Text?.Contains(Strings.Transfer_DirectoryChanged, StringComparison.Ordinal) == true)
            {
                DirectoryChangedToastCount++;
            }
        }

        public void BeginTrackCanTransferDisabled()
        {
            _trackCanTransfer = true;
            TrackWithdrawnListing();
        }

        public void EndTrackCanTransferDisabled()
        {
            TrackWithdrawnListing();
            _trackCanTransfer = false;
        }

        public string[] UiRowPaths() =>
            Rows.Items.OfType<BrowserRow>().SelectMany(r => r.Paths).ToArray();

        public string ReplaceTargetWithFreshDir(string fileName)
        {
            if (Directory.Exists(TargetDir))
            {
                string backup = Path.Combine(Path.GetTempPath(), $"lv6-r12-bak-{Guid.NewGuid():N}");
                Directory.Move(TargetDir, backup);
                _cleanupDirs.Add(backup);
            }
            return Paste.Files.Add($"to/{fileName}", ValidPng);
        }

        public void DeleteTarget()
        {
            if (Directory.Exists(TargetDir))
                Directory.Delete(TargetDir, recursive: true);
        }

        public void ApplyHide(R12HideMode mode)
        {
            switch (mode)
            {
                case R12HideMode.SuspendOnly:
                    Window.SuspendBrowsing();
                    break;
                case R12HideMode.HideOnly:
                    Window.Hide();
                    break;
                case R12HideMode.HideForEditor:
                    Window.HideForEditor();
                    break;
            }
        }

        public void ResumeAfterHide(R12HideMode mode)
        {
            if (mode is R12HideMode.HideOnly or R12HideMode.HideForEditor)
                Window.Show();
            Window.ResumeBrowsing();
        }

        /// <summary>
        /// 在粘贴的「打开目录」被挡住期间执行 <paramref name="afterOpenBlocked"/>，返回前放行并返回粘贴任务。
        /// 回调只等待进入类信号（例如后续读取已进入钩子），不得等待依赖这次放行才能结束的操作：
        /// 放行信号在本回调返回之后才发出，回调自身带 10 秒上限，任何情况下不与产品互等。
        /// </summary>
        public async Task<Task> TriggerDirectoryChangedAsync(R12Entry entry, bool recreateForFirstA,
            Func<Task>? afterOpenBlocked = null)
        {
            var openEntered = CreateGate();
            var unblockOpen = CreateGate();
            int openCalls = 0;
            Window.OpenDirectory = target =>
            {
                if (Interlocked.Increment(ref openCalls) == 1)
                {
                    openEntered.TrySetResult();
                    WaitBlockingGate(unblockOpen);
                }
                return _originalOpen(target);
            };

            async Task AfterOpenBlockedAsync()
            {
                if (afterOpenBlocked == null)
                    return;
                await afterOpenBlocked().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }

            var pendingPaste = Window.PasteFilesAsync();
            try
            {
                await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                if (entry == R12Entry.EditorReturn)
                {
                    Window.HideForEditor();
                    DeleteTarget();
                    await AfterOpenBlockedAsync();
                }
                else
                {
                    if (recreateForFirstA)
                        ReplaceTargetWithFreshDir("recreated.png");
                    else
                        DeleteTarget();
                    await AfterOpenBlockedAsync();
                }
            }
            finally
            {
                unblockOpen.TrySetResult();
            }

            if (entry == R12Entry.EditorReturn)
            {
                await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                if (recreateForFirstA)
                    ReplaceTargetWithFreshDir("recreated.png");
                return Task.CompletedTask;
            }

            return pendingPaste;
        }

        public void RestoreHooks()
        {
            Session.BeforeRefreshForTest = null;
            Session.AfterEnumerationForTest = null;
            Window.AfterTreeReloadForTest = null;
            Window.OpenDirectory = _originalOpen;
        }

        public async Task WaitSettledAsync()
        {
            await WaitUntil(() => !Window.HasPendingDirectoryChange && !Window.HasActiveFolderRead);
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>
        /// 等到目录树的选中行落在 <paramref name="directory"/>。列表提交后窗口另行发起的树定位
        /// （投影列表时的 <c>Folders.ShowLocationAsync</c>）是独立的异步操作，不算目录变更待办也不占读取槽位，
        /// 冷树上还要逐级等待真实的子目录读取，所以 <see cref="WaitSettledAsync"/> 返回不代表选中行已落定。
        /// 选中行是定位的最后一步，迟到的旧定位不改写选中行，按目标目录等选中行即等到本次定位结束。
        /// </summary>
        public Task WaitTreeLocatedAsync(string directory) =>
            WaitUntil(() => Tree.SelectedItem is DirectoryTreeItem { DirectoryPath: { } path } &&
                ImageSessionService.SamePath(path, directory));

        public void AssertVector(R12Vector vector, long expectedGen, string? expectedFile = null,
            bool checkTree = true, bool expectForcedTreeReload = true)
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Same(InitialActive, Session.Active);
            Assert.Equal(ActiveFile, Session.Active!.Path);
            Assert.False(Directory.Exists(TargetDir) && File.Exists(Path.Combine(TargetDir, "a.png")));
            Assert.False(File.Exists(Path.Combine(OtherDir, "a.png")));

            var sessionPaths = Session.Folder.Files.Select(f => f.Path).ToArray();
            var uiPaths = UiRowPaths();
            Assert.Equal(expectedGen, Session.Folder.Generation);

            switch (vector)
            {
                case R12Vector.W:
                    Assert.Equal(TargetDir, Session.Folder.Directory);
                    Assert.Equal([OldFile], sessionPaths);
                    Assert.Empty(uiPaths);
                    Assert.Equal(OldFile, Session.Selection.Path);
                    Assert.Null(Window.DisplayedSelectionForTest);
                    Assert.Null(Window.PublishedSelectedPath);
                    Assert.False(Window.CanTransfer);
                    break;

                case R12Vector.E:
                    Assert.Equal(string.Empty, Session.Folder.Directory);
                    Assert.Empty(sessionPaths);
                    Assert.Empty(uiPaths);
                    Assert.Null(Session.Selection.Path);
                    Assert.Null(Window.DisplayedSelectionForTest);
                    Assert.Null(Window.PublishedSelectedPath);
                    Assert.False(Window.CanTransfer);
                    if (checkTree)
                    {
                        if (expectForcedTreeReload)
                            Assert.NotSame(InitialTreeRoot, Tree.Items.OfType<DirectoryTreeItem>().First());
                        Assert.Null(Tree.SelectedItem);
                        if (!Directory.Exists(TargetDir))
                            Assert.DoesNotContain(Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == TargetDir);
                    }
                    break;

                case R12Vector.N:
                    string nFile = expectedFile ?? Path.Combine(TargetDir, "recreated.png");
                    Assert.Equal(TargetDir, Session.Folder.Directory);
                    Assert.Equal([nFile], sessionPaths);
                    Assert.Equal([nFile], uiPaths);
                    Assert.Null(Session.Selection.Path);
                    Assert.Null(Window.DisplayedSelectionForTest);
                    Assert.Null(Window.PublishedSelectedPath);
                    Assert.True(Window.CanTransfer);
                    var nDiskId = FileObjectId.Read(TargetDir);
                    Assert.Equal(nDiskId, Session.Folder.DirectoryId);
                    if (checkTree)
                    {
                        if (expectForcedTreeReload)
                            Assert.NotSame(InitialTreeRoot, Tree.Items.OfType<DirectoryTreeItem>().First());
                        var selected = Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
                        Assert.Equal(TargetDir, selected.DirectoryPath);
                        Assert.Equal(nDiskId, selected.DirectoryId);
                    }
                    break;

                case R12Vector.S:
                    string sFile = expectedFile ?? Path.Combine(TargetDir, "recreated.png");
                    Assert.Equal(TargetDir, Session.Folder.Directory);
                    Assert.Equal([sFile], sessionPaths);
                    Assert.Equal([sFile], uiPaths);
                    Assert.Equal(sFile, Session.Selection.Path);
                    Assert.True(PreviewPanel.IsVisible);
                    Assert.Equal(sFile, Window.DisplayedSelectionForTest);
                    Assert.True(Window.CanTransfer);
                    var sDiskId = FileObjectId.Read(TargetDir);
                    Assert.Equal(sDiskId, Session.Folder.DirectoryId);
                    if (checkTree)
                    {
                        if (expectForcedTreeReload)
                            Assert.NotSame(InitialTreeRoot, Tree.Items.OfType<DirectoryTreeItem>().First());
                        var selected = Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
                        Assert.Equal(TargetDir, selected.DirectoryPath);
                        Assert.Equal(sDiskId, selected.DirectoryId);
                    }
                    break;

                case R12Vector.C:
                    Assert.Equal(OtherDir, Session.Folder.Directory);
                    Assert.Equal([KeepFile], sessionPaths);
                    Assert.Equal([KeepFile], uiPaths);
                    Assert.Equal(KeepFile, Session.Selection.Path);
                    Assert.True(PreviewPanel.IsVisible);
                    Assert.Equal(KeepFile, Window.DisplayedSelectionForTest);
                    Assert.True(Window.CanTransfer);
                    if (checkTree)
                    {
                        if (expectForcedTreeReload)
                            Assert.NotSame(InitialTreeRoot, Tree.Items.OfType<DirectoryTreeItem>().First());
                        var selected = Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
                        Assert.Equal(OtherDir, selected.DirectoryPath);
                        if (!Directory.Exists(TargetDir))
                            Assert.DoesNotContain(Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == TargetDir);
                        else
                            Assert.Contains(Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == TargetDir);
                    }
                    break;

                case R12Vector.V:
                    Assert.Equal(TargetDir, Session.Folder.Directory);
                    Assert.Equal([OldFile], sessionPaths);
                    Assert.Equal([OldFile], uiPaths);
                    Assert.Equal(OldFile, Session.Selection.Path);
                    Assert.True(PreviewPanel.IsVisible);
                    Assert.Equal(OldFile, Window.DisplayedSelectionForTest);
                    Assert.True(Window.CanTransfer);
                    if (checkTree)
                    {
                        var selected = Assert.IsType<DirectoryTreeItem>(Tree.SelectedItem);
                        Assert.Equal(TargetDir, selected.DirectoryPath);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            Session.Changed -= OnSessionChanged;
            Window.TileSelectionChanged -= OnTileSelectionChanged;
            Window.Toast.Changed -= OnToastChanged;
            Window.FolderReadStartedForTest -= OnFolderReadStarted;
            Window.FolderReadExitedForTest -= OnFolderReadExited;
            lock (_gates)
            {
                foreach (var gate in _gates)
                    gate.TrySetResult();
            }
            RestoreHooks();
            Paste.Dispose();
            foreach (string dir in _cleanupDirs)
            {
                try
                {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
    }

    private sealed class HoldFirstPostSyncContext(SynchronizationContext inner) : SynchronizationContext
    {
        private readonly TaskCompletionSource<(SendOrPostCallback Callback, object? State)> _held =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _captured;

        public Task Queued => _held.Task;

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (Interlocked.Exchange(ref _captured, 1) == 0)
            {
                _held.TrySetResult((d, state));
                return;
            }
            inner.Post(d, state);
        }

        public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);

        public Task ReleaseAsync(CancellationToken ct)
        {
            if (!_held.Task.IsCompletedSuccessfully)
                return Task.CompletedTask;
            var (callback, state) = _held.Task.Result;
            var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            inner.Post(_ =>
            {
                try { callback(state); }
                finally { executed.TrySetResult(); }
            }, null);
            return executed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [AvaloniaTheory]
    [InlineData("alias", true)]
    [InlineData("alias", false)]
    [InlineData("canonical", false)]
    [InlineData("other-c", false)]
    public async Task R12LateFailurePreservesRecreatedSamePathSelection(string mode, bool useSyncContextProbe)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);

        int refreshCall = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var originalContext = SynchronizationContext.Current!;
        var heldA = new HoldFirstPostSyncContext(originalContext);

        if (useSyncContextProbe)
        {
            fx.Session.BeforeRefreshForTest = (_, _) =>
            {
                if (Interlocked.Increment(ref refreshCall) == 1)
                    SynchronizationContext.SetSynchronizationContext(heldA);
                return Task.CompletedTask;
            };
        }
        else
        {
            fx.Session.BeforeRefreshForTest = (_, _) =>
            {
                Interlocked.Increment(ref refreshCall);
                return Task.CompletedTask;
            };
            fx.Session.AfterEnumerationForTest = async (_, _) =>
            {
                if (aAfterEnum.TrySetResult())
                    await R12Fixture.WaitAsyncGate(releaseA);
            };
        }

        try
        {
            fx.Window.Show();
            try { fx.Window.ResumeBrowsing(); }
            finally { SynchronizationContext.SetSynchronizationContext(originalContext); }

            if (useSyncContextProbe)
                await heldA.Queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            else
                await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            long aReadId = fx.ReadIdAt(0);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            string? expectedFile = null;
            string navTarget;
            if (mode == "other-c")
            {
                navTarget = fx.OtherDir;
                expectedFile = fx.KeepFile;
            }
            else
            {
                expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");
                navTarget = mode == "alias" ? fx.TargetAliasPath : fx.TargetDir;
            }

            Assert.True(await fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken));
            fx.Session.SelectInBrowser(expectedFile);
            await fx.WaitSettledAsync();

            var expectedVector = mode == "other-c" ? R12Vector.C : R12Vector.S;
            fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
            string statusAfterB = fx.StatusText.Text ?? string.Empty;
            int changedAfterB = fx.ChangedGenerations.Count;

            if (useSyncContextProbe)
                await heldA.ReleaseAsync(TestContext.Current.CancellationToken);
            else
                releaseA.TrySetResult();

            Assert.False(await fx.WaitReadExitedAsync(aReadId));
            await fx.WaitSettledAsync();

            fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
            Assert.Equal(statusAfterB, fx.StatusText.Text ?? string.Empty);
            Assert.Equal(changedAfterB, fx.ChangedGenerations.Count);
            Assert.Equal(1, fx.DirectoryChangedToastCount);
            Assert.Equal(2, refreshCall);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
            releaseA.TrySetResult();
            fx.RestoreHooks();
            await heldA.ReleaseAsync(TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaTheory]
    [InlineData("m24-t1", true)]
    [InlineData("m24-t1", false)]
    [InlineData("m32-t2-latest", false)]
    [InlineData("m24-delete-before-retry", false)]
    [InlineData("m08-recreate-before-retry", false)]
    public async Task R12LateSuccessAfterFailedNavigationReadsFreshListing(string scenario, bool useSyncContextProbe)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        bool initialRecreated = scenario != "m08-recreate-before-retry";
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: initialRecreated);

        int refreshCall = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var retryEntered = fx.CreateGate();
        var releaseRetry = fx.CreateGate();
        var originalContext = SynchronizationContext.Current!;
        var heldA = new HoldFirstPostSyncContext(originalContext);

        if (useSyncContextProbe)
        {
            fx.Session.BeforeRefreshForTest = (_, _) =>
            {
                if (Interlocked.Increment(ref refreshCall) == 1)
                    SynchronizationContext.SetSynchronizationContext(heldA);
                return Task.CompletedTask;
            };
        }
        else
        {
            fx.Session.BeforeRefreshForTest = async (_, ct) =>
            {
                int call = Interlocked.Increment(ref refreshCall);
                if (call == 3 && retryEntered.TrySetResult())
                    await R12Fixture.WaitAsyncGate(releaseRetry, ct);
            };
            fx.Session.AfterEnumerationForTest = async (_, _) =>
            {
                if (aAfterEnum.TrySetResult())
                    await R12Fixture.WaitAsyncGate(releaseA);
            };
        }

        try
        {
            fx.BeginTrackCanTransferDisabled();
            fx.Window.Show();
            try { fx.Window.ResumeBrowsing(); }
            finally { SynchronizationContext.SetSynchronizationContext(originalContext); }

            if (useSyncContextProbe)
                await heldA.Queued.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            else
                await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            long aReadId = fx.ReadIdAt(0);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            string? expectedFile = Path.Combine(fx.TargetDir, "recreated.png");
            if (scenario == "m32-t2-latest")
                expectedFile = fx.ReplaceTargetWithFreshDir("latest.png");

            Assert.False(await fx.Window.OpenFolderAsync(fx.MissingDir, TestContext.Current.CancellationToken));

            if (!useSyncContextProbe)
            {
                await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                fx.AssertWithdrawnThroughoutTrackedWindow();

                if (scenario == "m24-delete-before-retry")
                    fx.DeleteTarget();
                else if (scenario == "m08-recreate-before-retry")
                    expectedFile = fx.ReplaceTargetWithFreshDir("latest.png");

                releaseA.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
                fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                fx.AssertWithdrawnThroughoutTrackedWindow();

                fx.EndTrackCanTransferDisabled();
                releaseRetry.TrySetResult();
            }
            else
            {
                fx.EndTrackCanTransferDisabled();
                await heldA.ReleaseAsync(TestContext.Current.CancellationToken);
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
            }

            await fx.WaitSettledAsync();

            if (scenario == "m24-delete-before-retry")
                fx.AssertVector(R12Vector.E, fx.InitialGen + 1);
            else
                fx.AssertVector(R12Vector.N, fx.InitialGen + 1, expectedFile);

            Assert.Equal(1, fx.DirectoryChangedToastCount);
            Assert.Equal(3, refreshCall);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
            releaseA.TrySetResult();
            releaseRetry.TrySetResult();
            fx.RestoreHooks();
            await heldA.ReleaseAsync(TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// 主表 M07／M08、M23／M24 的提前与晚到顺序 × 两个入口（八个磁盘变体）的常驻形式。
    /// A 的枚举回调被扣住期间打开不存在的目录 C，C 的失败枚举回调也被扣住；A 提前或延后放行后 C 返回 false，
    /// 重验读取在钩子里被扣住，此时再改一次磁盘（删除，或把目标换成新目录），最后放行重验。
    /// 读取次数在对应读取退出的那一刻核对（读取退出事件），不靠轮询等稳定；最终向量在夹具的收敛等待之后核对。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task R12DiskChangeBeforeRetry(bool editorReturn, bool oldSuccess, bool releaseEarly)
    {
        R12Entry entry = editorReturn ? R12Entry.EditorReturn : R12Entry.Visible;
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        var aEnumerated = fx.CreateGate();
        var holdA = fx.CreateGate();
        var cEnumerated = fx.CreateGate();
        var holdC = fx.CreateGate();
        var retryStarted = fx.CreateGate();
        var holdRetry = fx.CreateGate();
        var ct = TestContext.Current.CancellationToken;
        int starts = 0;
        bool? aSucceeded = null;
        fx.Session.BeforeRefreshForTest = async (_, token) =>
        {
            if (Interlocked.Increment(ref starts) == 3)
            {
                retryStarted.TrySetResult();
                await R12Fixture.WaitAsyncGate(holdRetry, token);
            }
        };
        fx.Session.AfterEnumerationForTest = async (path, error) =>
        {
            if (path == fx.MissingDir)
            {
                cEnumerated.TrySetResult();
                await R12Fixture.WaitAsyncGate(holdC);
            }
            else if (Volatile.Read(ref starts) == 1)
            {
                aSucceeded = error is null;
                aEnumerated.TrySetResult();
                await R12Fixture.WaitAsyncGate(holdA);
            }
        };

        Task paste = await fx.TriggerDirectoryChangedAsync(entry, recreateForFirstA: oldSuccess);
        try
        {
            if (entry == R12Entry.EditorReturn)
            {
                fx.Window.Show();
                fx.Window.ResumeBrowsing();
            }

            await aEnumerated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(oldSuccess, aSucceeded);
            long a = fx.ReadIdAt(0);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            Task<bool> openC = fx.Window.OpenFolderAsync(fx.MissingDir, ct);
            await cEnumerated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(2, fx.StartedReads.Count);

            if (releaseEarly)
            {
                holdA.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(a));
                Assert.Equal(2, fx.StartedReads.Count);
            }

            string? expectedFile = null;
            if (!oldSuccess && releaseEarly)
                expectedFile = fx.ReplaceTargetWithFreshDir("retry-fresh.png");

            holdC.TrySetResult();
            Assert.False(await openC.WaitAsync(TimeSpan.FromSeconds(8), ct));
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
            Assert.Equal(3, fx.StartedReads.Count);
            long retry = fx.ReadIdAt(2);

            if (oldSuccess)
                fx.DeleteTarget();
            else if (!releaseEarly)
                expectedFile = fx.ReplaceTargetWithFreshDir("retry-fresh.png");

            holdRetry.TrySetResult();
            if (!releaseEarly)
            {
                holdA.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(a));
            }

            Assert.True(await fx.WaitReadExitedAsync(retry));
            Assert.Equal(3, fx.StartedReads.Count);
            await fx.WaitSettledAsync();
            fx.AssertVector(oldSuccess ? R12Vector.E : R12Vector.N, fx.InitialGen + 1, expectedFile);
            Assert.Equal(3, fx.StartedReads.Count);
            Assert.Equal(1, fx.DirectoryChangedToastCount);
        }
        finally
        {
            holdA.TrySetResult();
            holdC.TrySetResult();
            holdRetry.TrySetResult();
            await paste.WaitAsync(TimeSpan.FromSeconds(8), ct);
        }
    }

    public static TheoryData<string, string, string, string, string> R12MainMatrixCases()
    {
        (string Id, R12DiskGroup Group, R12NavKind Nav, R12ReleaseOrder Order)[] rows =
        [
            ("M01", R12DiskGroup.F1, R12NavKind.SameSuccess, R12ReleaseOrder.Early),
            ("M02", R12DiskGroup.F1, R12NavKind.SameSuccess, R12ReleaseOrder.Late),
            ("M03", R12DiskGroup.F0, R12NavKind.SameFail, R12ReleaseOrder.Early),
            ("M04", R12DiskGroup.F0, R12NavKind.SameFail, R12ReleaseOrder.Late),
            ("M05", R12DiskGroup.F0, R12NavKind.OtherSuccess, R12ReleaseOrder.Early),
            ("M06", R12DiskGroup.F0, R12NavKind.OtherSuccess, R12ReleaseOrder.Late),
            ("M07", R12DiskGroup.F0, R12NavKind.OtherFail, R12ReleaseOrder.Early),
            ("M08", R12DiskGroup.F0, R12NavKind.OtherFail, R12ReleaseOrder.LateBeforeRetry),
            ("M08-after", R12DiskGroup.F0, R12NavKind.OtherFail, R12ReleaseOrder.LateAfterRetry),
            ("M09", R12DiskGroup.F1, R12NavKind.SameSuccess, R12ReleaseOrder.Early),
            ("M10", R12DiskGroup.F1, R12NavKind.SameSuccess, R12ReleaseOrder.Late),
            ("M11", R12DiskGroup.F1, R12NavKind.SameFail, R12ReleaseOrder.Early),
            ("M12", R12DiskGroup.F1, R12NavKind.SameFail, R12ReleaseOrder.Late),
            ("M13", R12DiskGroup.F1, R12NavKind.OtherSuccess, R12ReleaseOrder.Early),
            ("M14", R12DiskGroup.F1, R12NavKind.OtherSuccess, R12ReleaseOrder.Late),
            ("M15", R12DiskGroup.F1, R12NavKind.OtherFail, R12ReleaseOrder.Early),
            ("M16", R12DiskGroup.F1, R12NavKind.OtherFail, R12ReleaseOrder.LateBeforeRetry),
            ("M16-after", R12DiskGroup.F1, R12NavKind.OtherFail, R12ReleaseOrder.LateAfterRetry),
            ("M17", R12DiskGroup.T1, R12NavKind.SameSuccess, R12ReleaseOrder.Early),
            ("M18", R12DiskGroup.T1, R12NavKind.SameSuccess, R12ReleaseOrder.Late),
            ("M19", R12DiskGroup.T1, R12NavKind.SameFail, R12ReleaseOrder.Early),
            ("M20", R12DiskGroup.T1, R12NavKind.SameFail, R12ReleaseOrder.Late),
            ("M21", R12DiskGroup.T1, R12NavKind.OtherSuccess, R12ReleaseOrder.Early),
            ("M22", R12DiskGroup.T1, R12NavKind.OtherSuccess, R12ReleaseOrder.Late),
            ("M23", R12DiskGroup.T1, R12NavKind.OtherFail, R12ReleaseOrder.Early),
            ("M24", R12DiskGroup.T1, R12NavKind.OtherFail, R12ReleaseOrder.LateBeforeRetry),
            ("M24-after", R12DiskGroup.T1, R12NavKind.OtherFail, R12ReleaseOrder.LateAfterRetry),
            ("M25", R12DiskGroup.T2, R12NavKind.SameSuccess, R12ReleaseOrder.Early),
            ("M26", R12DiskGroup.T2, R12NavKind.SameSuccess, R12ReleaseOrder.Late),
            ("M27", R12DiskGroup.T2, R12NavKind.SameFail, R12ReleaseOrder.Early),
            ("M28", R12DiskGroup.T2, R12NavKind.SameFail, R12ReleaseOrder.Late),
            ("M29", R12DiskGroup.T2, R12NavKind.OtherSuccess, R12ReleaseOrder.Early),
            ("M30", R12DiskGroup.T2, R12NavKind.OtherSuccess, R12ReleaseOrder.Late),
            ("M31", R12DiskGroup.T2, R12NavKind.OtherFail, R12ReleaseOrder.Early),
            ("M32", R12DiskGroup.T2, R12NavKind.OtherFail, R12ReleaseOrder.LateBeforeRetry),
            ("M32-after", R12DiskGroup.T2, R12NavKind.OtherFail, R12ReleaseOrder.LateAfterRetry),
        ];

        TheoryData<string, string, string, string, string> data = [];
        foreach (var entry in new[] { R12Entry.Visible, R12Entry.EditorReturn })
        {
            foreach (var row in rows)
                data.Add(row.Id, entry.ToString(), row.Group.ToString(), row.Nav.ToString(), row.Order.ToString());
        }
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(R12MainMatrixCases))]
    public async Task R12DirectoryRevalidationInterleavings(string caseId, string entryName, string groupName,
        string navName, string orderName)
    {
        _ = caseId;
        var entry = Enum.Parse<R12Entry>(entryName);
        var group = Enum.Parse<R12DiskGroup>(groupName);
        var nav = Enum.Parse<R12NavKind>(navName);
        var order = Enum.Parse<R12ReleaseOrder>(orderName);

        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        bool initialRecreated = group is R12DiskGroup.T1 or R12DiskGroup.T2;
        int callSeq = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var bAfterEnum = fx.CreateGate();
        var releaseB = fx.CreateGate();
        var retryEntered = fx.CreateGate();
        var releaseRetry = fx.CreateGate();

        int bCallNum = 2;
        int retryCallNum = 3;
        fx.Session.BeforeRefreshForTest = async (_, ct) =>
        {
            int seq = Interlocked.Increment(ref callSeq);
            if (seq == retryCallNum && nav == R12NavKind.OtherFail && retryEntered.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseRetry, ct);
        };
        fx.Session.AfterEnumerationForTest = async (_, _) =>
        {
            int seq = Volatile.Read(ref callSeq);
            if (seq == 1 && aAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA);
            else if (seq == bCallNum && bAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseB);
        };

        Task? pendingPaste = null;
        Task<bool>? navTask = null;
        try
        {
            pendingPaste = await fx.TriggerDirectoryChangedAsync(entry, recreateForFirstA: initialRecreated);
            await fx.BeginTrackCanTransferDisabledWhenRegisteredAsync();
            if (entry == R12Entry.EditorReturn)
            {
                fx.Window.Show();
                fx.Window.ResumeBrowsing();
            }

            await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long aReadId = fx.ReadIdAt(0);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            // 按磁盘组在第一次 A 读完后、B 枚举前安排磁盘变化（F1/A− 延至 B 也读失败后再重建）。
            string expectedFile = Path.Combine(fx.TargetDir, "recreated.png");
            switch (group)
            {
                case R12DiskGroup.F1 when nav != R12NavKind.SameFail:
                    expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");
                    break;
                case R12DiskGroup.T1 when nav == R12NavKind.SameFail:
                    fx.DeleteTarget();
                    break;
                case R12DiskGroup.T2 when nav == R12NavKind.SameFail:
                    fx.DeleteTarget();
                    break;
                case R12DiskGroup.T2:
                    expectedFile = fx.ReplaceTargetWithFreshDir("latest.png");
                    break;
            }

            string navTarget = nav switch
            {
                R12NavKind.SameSuccess or R12NavKind.SameFail => fx.TargetAliasPath,
                R12NavKind.OtherSuccess => fx.OtherDir,
                R12NavKind.OtherFail => fx.MissingDir,
                _ => throw new InvalidOperationException()
            };

            navTask = fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken);
            await bAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // F1/A− 在 B 也真实枚举失败后、放行 B 回调前重建 A，验证失败取样边界。
            if (group == R12DiskGroup.F1 && nav == R12NavKind.SameFail)
                expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");

            // B 运行中一律处于 W。
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
            fx.AssertWithdrawnThroughoutTrackedWindow();

            if (order == R12ReleaseOrder.Early)
            {
                releaseA.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
                fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                fx.AssertWithdrawnThroughoutTrackedWindow();
            }

            // 放行 B。
            if (nav != R12NavKind.OtherFail)
                fx.EndTrackCanTransferDisabled();
            releaseB.TrySetResult();
            bool expectedNavResult = nav is R12NavKind.SameSuccess or R12NavKind.OtherSuccess;
            Assert.Equal(expectedNavResult, await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (pendingPaste != null)
                await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            if (nav == R12NavKind.SameSuccess)
                fx.Session.SelectInBrowser(expectedFile);
            else if (nav == R12NavKind.OtherSuccess)
                fx.Session.SelectInBrowser(fx.KeepFile);

            R12Vector expectedFinal = nav switch
            {
                R12NavKind.SameSuccess => R12Vector.S,
                R12NavKind.SameFail => R12Vector.E,
                R12NavKind.OtherSuccess => R12Vector.C,
                R12NavKind.OtherFail => group == R12DiskGroup.F0 ? R12Vector.E : R12Vector.N,
                _ => throw new InvalidOperationException()
            };

            if (nav == R12NavKind.OtherFail)
            {
                // B 异目录失败后必须扣住 A′ 验 W，且 CanTransfer 从未短暂放开。
                await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                fx.AssertWithdrawnThroughoutTrackedWindow();

                if (order == R12ReleaseOrder.LateBeforeRetry)
                {
                    releaseA.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(aReadId));
                    fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                    fx.AssertWithdrawnThroughoutTrackedWindow();
                }

                fx.EndTrackCanTransferDisabled();
                long retryReadId = fx.ReadIdAt(2);
                releaseRetry.TrySetResult();
                // A′ 提交或权威清空本身即消解待办：A′ 结束时不得因此再引发读取（A′ 次数恰为 1）。
                Assert.True(await fx.WaitReadExitedAsync(retryReadId));
                Assert.Equal(3, Volatile.Read(ref callSeq));
                Assert.False(fx.Window.HasActiveFolderRead);
                await fx.WaitSettledAsync();
                fx.AssertVector(expectedFinal, fx.InitialGen + 1, expectedFile);

                if (order == R12ReleaseOrder.LateAfterRetry)
                {
                    string statusBeforeA = fx.StatusText.Text ?? string.Empty;
                    int changedBeforeA = fx.ChangedGenerations.Count;
                    releaseA.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(aReadId));
                    await fx.WaitSettledAsync();
                    fx.AssertVector(expectedFinal, fx.InitialGen + 1, expectedFile);
                    Assert.Equal(statusBeforeA, fx.StatusText.Text ?? string.Empty);
                    Assert.Equal(changedBeforeA, fx.ChangedGenerations.Count);
                }
            }
            else
            {
                // B 提交或权威清空本身即消解旧列表待办：A 的回调尚未放行，B 的结束不得多读同路径（A′ 次数 0）。
                Assert.Equal(2, Volatile.Read(ref callSeq));
                Assert.False(fx.Window.HasActiveFolderRead);
                await fx.WaitSettledAsync();
                fx.AssertVector(expectedFinal, fx.InitialGen + 1, expectedFile);
                string statusAfterB = fx.StatusText.Text ?? string.Empty;
                int changedAfterB = fx.ChangedGenerations.Count;

                if (order == R12ReleaseOrder.Late)
                {
                    releaseA.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(aReadId));
                    await fx.WaitSettledAsync();
                    fx.AssertVector(expectedFinal, fx.InitialGen + 1, expectedFile);
                    Assert.Equal(statusAfterB, fx.StatusText.Text ?? string.Empty);
                    Assert.Equal(changedAfterB, fx.ChangedGenerations.Count);
                }
            }

            Assert.Equal(1, fx.DirectoryChangedToastCount);
            int expectedCalls = nav == R12NavKind.OtherFail ? 3 : 2;
            Assert.Equal(expectedCalls, Volatile.Read(ref callSeq));

            // F1/A− 权威清空后，显式重新打开已重建的 A 必须成功恢复。
            if (group == R12DiskGroup.F1 && nav == R12NavKind.SameFail)
            {
                fx.RestoreHooks();
                Assert.True(await fx.Window.OpenFolderAsync(fx.TargetDir, TestContext.Current.CancellationToken));
                fx.Session.SelectInBrowser(expectedFile);
                await fx.WaitSettledAsync();
                // 权威清空那次强制刷树后只剩根与盘符，重新打开触发的树定位要逐级等待真实的子目录读取，
                // 列表已提交不等于选中行已落定：先等选中行落回 A 再断言。
                await fx.WaitTreeLocatedAsync(fx.TargetDir);
                fx.AssertVector(R12Vector.S, fx.InitialGen + 2, expectedFile);
            }
        }
        finally
        {
            releaseA.TrySetResult();
            releaseB.TrySetResult();
            releaseRetry.TrySetResult();
            fx.RestoreHooks();
            if (navTask != null)
                await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (pendingPaste != null)
                await pendingPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>
    /// 回归：树定位迟到返回而当前目录已经切走时，迟到的定位不得覆盖更新的目录选中状态。
    /// 列表提交后窗口另行发起的树定位是独立的异步操作，不占读取槽位也不算目录变更待办，对账落定不等于它已结束。
    /// 这里用子目录读取钩子把「打开 A 的新子目录」那次定位攥在后台线程上，使它确定性地迟到，再验证：
    /// 没有更新的导航时它照常落定；当前目录已切到别的目录或切回 A 时，它返回后选中行仍是更新的目录，
    /// 目录身份与导航代次都不被改写。
    /// </summary>
    [AvaloniaTheory]
    [InlineData("none")]
    [InlineData("other")]
    [InlineData("same-parent")]
    public async Task R12LateTreeLocationDoesNotOverrideNewerDirectorySelection(string scenario)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        // 初始化后目录树加载到 A 的父级为止：A 这一行已在、A 的子目录尚未读取，
        // 定位到 A 的新子目录必然停在 A 的子目录读取上。
        string lateDir = Directory.CreateDirectory(Path.Combine(fx.TargetDir, "late")).FullName;
        var lateParent = fx.Tree.Items.OfType<DirectoryTreeItem>().First(n => n.DirectoryPath == fx.TargetDir);
        Assert.False(lateParent.ChildrenLoaded);
        var entered = fx.CreateGate();
        var release = fx.CreateGate();
        lateParent.BeforeReadChildren = () =>
        {
            entered.TrySetResult();
            R12Fixture.WaitBlockingGate(release);
        };

        try
        {
            long navBefore = fx.Window.NavigationGeneration;
            Assert.True(await fx.Window.OpenFolderAsync(lateDir, TestContext.Current.CancellationToken));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            // 读取已提交，既无目录变更待办也无在途读取：迟到的定位不在对账范围内。
            Assert.False(fx.Window.HasPendingDirectoryChange);
            Assert.False(fx.Window.HasActiveFolderRead);
            Assert.Equal(lateDir, fx.Session.Folder.Directory);

            string expectedDir = scenario switch
            {
                // 当前目录切到别的目录；这条路各级都已加载，新的定位同步落定。
                "other" => fx.OtherDir,
                // 当前目录切回 A 本身：迟到的定位若不按请求代次作废，会把选中行挪到 A 的子目录。
                "same-parent" => fx.TargetDir,
                _ => lateDir,
            };
            if (scenario != "none")
                Assert.True(await fx.Window.OpenFolderAsync(expectedDir, TestContext.Current.CancellationToken));

            release.TrySetResult();
            await fx.WaitTreeLocatedAsync(expectedDir);
            // 迟到的定位在 A 的子目录读取返回后继续：等读取结束并跑完后续续体，再核对选中行。
            await WaitUntil(() => lateParent.ChildrenLoaded);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(fx.Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == lateDir);
            var selected = Assert.IsType<DirectoryTreeItem>(fx.Tree.SelectedItem);
            Assert.Equal(expectedDir, selected.DirectoryPath);
            Assert.Equal(FileObjectId.Read(expectedDir), selected.DirectoryId);
            Assert.Equal(expectedDir, fx.Session.Folder.Directory);
            Assert.Equal(FileObjectId.Read(expectedDir), fx.Session.Folder.DirectoryId);
            Assert.Equal(navBefore + (scenario == "none" ? 1 : 2), fx.Window.NavigationGeneration);
        }
        finally
        {
            release.TrySetResult();
            lateParent.BeforeReadChildren = null;
        }
    }

    [AvaloniaTheory]
    [InlineData("L01", "Visible", false, "None")]
    [InlineData("L01", "Visible", true, "None")]
    [InlineData("L01", "EditorReturn", false, "None")]
    [InlineData("L01", "EditorReturn", true, "None")]
    [InlineData("L02", "Visible", true, "SameSuccess")]
    [InlineData("L02", "Visible", false, "SameFail")]
    [InlineData("L02", "Visible", false, "OtherSuccess")]
    [InlineData("L02", "Visible", false, "OtherFail")]
    [InlineData("L02", "Visible", true, "OtherFail")]
    [InlineData("L02", "EditorReturn", true, "SameSuccess")]
    [InlineData("L02", "EditorReturn", false, "SameFail")]
    [InlineData("L02", "EditorReturn", false, "OtherSuccess")]
    [InlineData("L02", "EditorReturn", false, "OtherFail")]
    [InlineData("L02", "EditorReturn", true, "OtherFail")]
    public async Task R12DirectoryRevalidationInterleavings_L01L02(string rule, string entryName, bool recreated, string navName)
    {
        var entry = Enum.Parse<R12Entry>(entryName);
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        if (rule == "L01")
        {
            int calls = 0;
            fx.Session.BeforeRefreshForTest = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.CompletedTask;
            };
            var pasteTask = await fx.TriggerDirectoryChangedAsync(entry, recreateForFirstA: recreated);
            if (entry == R12Entry.Visible)
            {
                await pasteTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                // L01 可见入口 await 粘贴后立即核对终态，不靠额外轮询。
                fx.AssertVector(recreated ? R12Vector.N : R12Vector.E, fx.InitialGen + 1);
            }
            else
            {
                fx.Window.Show();
                fx.Window.ResumeBrowsing();
                await fx.WaitSettledAsync();
                fx.AssertVector(recreated ? R12Vector.N : R12Vector.E, fx.InitialGen + 1);
            }
            Assert.Equal(1, calls);
            Assert.Equal(1, fx.DirectoryChangedToastCount);
            return;
        }

        // L02：粘贴失效登记或返回时 B 已在运行，尚未启动 A。
        var nav = Enum.Parse<R12NavKind>(navName);
        int targetReadCount = 0;
        int totalReadCount = 0;
        var bEntered = fx.CreateGate();
        var releaseB = fx.CreateGate();
        fx.Session.BeforeRefreshForTest = async (dir, ct) =>
        {
            int n = Interlocked.Increment(ref totalReadCount);
            if (ImageSessionService.SamePath(dir, fx.TargetDir))
                Interlocked.Increment(ref targetReadCount);
            if (n == 1 && bEntered.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseB, ct);
        };

        Task<bool>? navTask = null;
        Task? pasteTask2 = null;
        try
        {
            string navTarget = nav switch
            {
                R12NavKind.SameSuccess or R12NavKind.SameFail => fx.TargetAliasPath,
                R12NavKind.OtherSuccess => fx.OtherDir,
                R12NavKind.OtherFail => fx.MissingDir,
                _ => throw new InvalidOperationException()
            };

            if (entry == R12Entry.Visible)
            {
                pasteTask2 = await fx.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: recreated,
                    afterOpenBlocked: async () =>
                    {
                        // B 在放行「打开目录」之前启动并被钩子挡住；这里只等 B 进入钩子，
                        // 不等导航结束（导航被 releaseB 挡住，而 releaseB 在本函数返回之后才发出）。
                        navTask = fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken);
                        await bEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    });
                await pasteTask2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            else
            {
                await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: recreated);
                navTask = fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken);
                await bEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                fx.Window.Show();
                fx.Window.ResumeBrowsing();
            }

            // B 仍在运行期间处于 W，且未启动 A（仅 1 次 B 的读取）。
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
            Assert.Equal(1, Volatile.Read(ref totalReadCount));
            if (nav is R12NavKind.OtherSuccess or R12NavKind.OtherFail)
                Assert.Equal(0, Volatile.Read(ref targetReadCount));

            releaseB.TrySetResult();
            bool expectedNav = nav is R12NavKind.SameSuccess or R12NavKind.OtherSuccess;
            Assert.Equal(expectedNav, await navTask!.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (nav == R12NavKind.SameSuccess)
                fx.Session.SelectInBrowser(Path.Combine(fx.TargetDir, "recreated.png"));
            else if (nav == R12NavKind.OtherSuccess)
                fx.Session.SelectInBrowser(fx.KeepFile);

            await fx.WaitSettledAsync();

            R12Vector expectedFinal = nav switch
            {
                R12NavKind.SameSuccess => R12Vector.S,
                R12NavKind.SameFail => R12Vector.E,
                R12NavKind.OtherSuccess => R12Vector.C,
                R12NavKind.OtherFail => recreated ? R12Vector.N : R12Vector.E,
                _ => throw new InvalidOperationException()
            };
            fx.AssertVector(expectedFinal, fx.InitialGen + 1);
            Assert.Equal(1, fx.DirectoryChangedToastCount);
            Assert.Equal(nav == R12NavKind.OtherFail ? 2 : 1, Volatile.Read(ref totalReadCount));
            if (nav == R12NavKind.OtherFail)
                Assert.Equal(1, Volatile.Read(ref targetReadCount));
        }
        finally
        {
            releaseB.TrySetResult();
            fx.RestoreHooks();
            if (navTask != null)
                await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            if (pasteTask2 != null)
                await pasteTask2.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    public static TheoryData<string, string, bool, bool> R12L03Cases()
    {
        TheoryData<string, string, bool, bool> data = [];
        foreach (var group in new[] { R12DiskGroup.F0, R12DiskGroup.F1, R12DiskGroup.T1, R12DiskGroup.T2 })
        {
            foreach (var hide in new[] { R12HideMode.SuspendOnly, R12HideMode.HideOnly, R12HideMode.HideForEditor })
            {
                data.Add(group.ToString(), hide.ToString(), true, false);
                data.Add(group.ToString(), hide.ToString(), false, false);
            }
        }
        // 恢复同时启动 B，递归套用 M 表。
        data.Add(R12DiskGroup.F1.ToString(), R12HideMode.HideForEditor.ToString(), false, true);
        data.Add(R12DiskGroup.T2.ToString(), R12HideMode.HideOnly.ToString(), false, true);
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(R12L03Cases))]
    public async Task R12RevalidationSurvivesSuspendHideAndSecondReturn_L03(string groupName, string hideModeName,
        bool releaseBeforeResume, bool startNavOnResume)
    {
        var group = Enum.Parse<R12DiskGroup>(groupName);
        var hideMode = Enum.Parse<R12HideMode>(hideModeName);
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        bool initialRecreated = group is R12DiskGroup.T1 or R12DiskGroup.T2;
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: initialRecreated);

        int callSeq = 0;
        var a1AfterEnum = fx.CreateGate();
        var releaseA1 = fx.CreateGate();
        var a2AfterEnum = fx.CreateGate();
        var releaseA2 = fx.CreateGate();

        fx.Session.BeforeRefreshForTest = (_, _) =>
        {
            Interlocked.Increment(ref callSeq);
            return Task.CompletedTask;
        };
        fx.Session.AfterEnumerationForTest = async (_, _) =>
        {
            int seq = Volatile.Read(ref callSeq);
            if (seq == 1 && a1AfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA1);
            else if (startNavOnResume && seq == 2 && a2AfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA2);
        };

        try
        {
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            await a1AfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long a1ReadId = fx.ReadIdAt(0);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            // 第一次 A 回调前触发 H1/H2/H3。
            fx.ApplyHide(hideMode);
            Assert.False(fx.Window.HasActiveFolderRead);
            Assert.True(fx.Window.HasPendingDirectoryChange);

            string expectedFile = Path.Combine(fx.TargetDir, "recreated.png");
            if (group == R12DiskGroup.F1)
                expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");
            else if (group == R12DiskGroup.T2)
                expectedFile = fx.ReplaceTargetWithFreshDir("latest.png");

            if (releaseBeforeResume)
            {
                releaseA1.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(a1ReadId));
                // 隐藏期间旧 A 零提交。
                Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                Assert.Empty(fx.ChangedGenerations);
            }

            fx.ResumeAfterHide(hideMode);

            if (startNavOnResume)
            {
                await a2AfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                long a2ReadId = fx.ReadIdAt(1);
                Assert.True(await fx.Window.OpenFolderAsync(fx.TargetAliasPath, TestContext.Current.CancellationToken));
                fx.Session.SelectInBrowser(expectedFile);
                releaseA1.TrySetResult();
                releaseA2.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(a1ReadId));
                Assert.False(await fx.WaitReadExitedAsync(a2ReadId));
                await fx.WaitSettledAsync();
                fx.AssertVector(R12Vector.S, fx.InitialGen + 1, expectedFile);
                Assert.Equal(3, Volatile.Read(ref callSeq));
            }
            else
            {
                if (!releaseBeforeResume)
                {
                    releaseA1.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(a1ReadId));
                }
                await fx.WaitSettledAsync();
                var expectedVector = group == R12DiskGroup.F0 ? R12Vector.E : R12Vector.N;
                fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
                Assert.Equal(2, Volatile.Read(ref callSeq));
            }
            Assert.Equal(1, fx.DirectoryChangedToastCount);
        }
        finally
        {
            releaseA1.TrySetResult();
            releaseA2.TrySetResult();
            fx.RestoreHooks();
        }
    }

    public static TheoryData<string, string, bool> R12L04Cases()
    {
        TheoryData<string, string, bool> data = [];
        foreach (var nav in new[] { R12NavKind.SameSuccess, R12NavKind.SameFail, R12NavKind.OtherSuccess, R12NavKind.OtherFail })
        {
            foreach (var hide in new[] { R12HideMode.SuspendOnly, R12HideMode.HideOnly, R12HideMode.HideForEditor })
            {
                data.Add(nav.ToString(), hide.ToString(), true);
                data.Add(nav.ToString(), hide.ToString(), false);
            }
        }
        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(R12L04Cases))]
    public async Task R12RevalidationSurvivesSuspendHideAndSecondReturn_L04(string navName, string hideModeName,
        bool releaseABeforeHide)
    {
        var nav = Enum.Parse<R12NavKind>(navName);
        var hideMode = Enum.Parse<R12HideMode>(hideModeName);
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);

        int callSeq = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var bAfterEnum = fx.CreateGate();
        var releaseB = fx.CreateGate();

        fx.Session.BeforeRefreshForTest = (_, _) =>
        {
            Interlocked.Increment(ref callSeq);
            return Task.CompletedTask;
        };
        fx.Session.AfterEnumerationForTest = async (_, _) =>
        {
            int seq = Volatile.Read(ref callSeq);
            if (seq == 1 && aAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA);
            else if (seq == 2 && bAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseB);
        };

        Task<bool>? navTask = null;
        try
        {
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long aReadId = fx.ReadIdAt(0);

            string? expectedFile = null;
            if (nav == R12NavKind.SameSuccess)
                expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");

            string navTarget = nav switch
            {
                R12NavKind.SameSuccess or R12NavKind.SameFail => fx.TargetAliasPath,
                R12NavKind.OtherSuccess => fx.OtherDir,
                R12NavKind.OtherFail => fx.MissingDir,
                _ => throw new InvalidOperationException()
            };

            navTask = fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken);
            await bAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long bReadId = fx.ReadIdAt(1);

            if (releaseABeforeHide)
            {
                releaseA.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
            }

            // B 已启动尚未提交时执行 H1/H2/H3。
            fx.ApplyHide(hideMode);

            if (hideMode is R12HideMode.SuspendOnly or R12HideMode.HideForEditor)
            {
                // H1/H3 取消 B，无权威 B 结果；放行后隐藏期零提交。
                releaseB.TrySetResult();
                Assert.False(await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                Assert.False(await fx.WaitReadExitedAsync(bReadId));
                if (!releaseABeforeHide)
                {
                    releaseA.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(aReadId));
                }
                Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                Assert.Empty(fx.ChangedGenerations);

                fx.ResumeAfterHide(hideMode);
                await fx.WaitSettledAsync();
                var expectedAfterResume = nav == R12NavKind.SameSuccess ? R12Vector.N : R12Vector.E;
                fx.AssertVector(expectedAfterResume, fx.InitialGen + 1, expectedFile);
                Assert.Equal(3, Volatile.Read(ref callSeq));
            }
            else
            {
                // H2 仅 Hide：只撤维护，显式 B 继续执行；树刷新或 C− 重验延至恢复。
                Assert.True(fx.Window.HasActiveFolderRead);
                if (nav == R12NavKind.OtherFail)
                    fx.BeginTrackCanTransferDisabled();
                releaseB.TrySetResult();
                bool expectedNav = nav is R12NavKind.SameSuccess or R12NavKind.OtherSuccess;
                Assert.Equal(expectedNav, await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                if (!releaseABeforeHide)
                {
                    releaseA.TrySetResult();
                    Assert.False(await fx.WaitReadExitedAsync(aReadId));
                }

                if (nav == R12NavKind.OtherFail)
                {
                    // C− 在隐藏态不启动 A′，保留 P；隐藏期间不恢复旧列表，传输不重新启用。
                    fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
                    fx.AssertWithdrawnThroughoutTrackedWindow();
                    Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                    Assert.True(fx.Window.HasPendingDirectoryChange);
                    Assert.Equal(2, Volatile.Read(ref callSeq));

                    fx.ResumeAfterHide(hideMode);
                    await fx.WaitSettledAsync();
                    fx.AssertVector(R12Vector.E, fx.InitialGen + 1);
                    fx.EndTrackCanTransferDisabled();
                    fx.AssertWithdrawnThroughoutTrackedWindow();
                    Assert.Equal(3, Volatile.Read(ref callSeq));
                }
                else
                {
                    // A+/A−/C+ 隐藏期间已提交会话，但强制树刷新延至恢复。
                    Assert.Equal(fx.InitialGen + 1, fx.Session.Folder.Generation);
                    Assert.True(fx.Window.HasPendingTreeReload);
                    Assert.Same(fx.InitialTreeRoot, fx.Tree.Items.OfType<DirectoryTreeItem>().First());

                    if (nav == R12NavKind.SameSuccess)
                        fx.Session.SelectInBrowser(expectedFile);
                    else if (nav == R12NavKind.OtherSuccess)
                        fx.Session.SelectInBrowser(fx.KeepFile);

                    fx.ResumeAfterHide(hideMode);
                    await fx.WaitSettledAsync();

                    var expectedVector = nav switch
                    {
                        R12NavKind.SameSuccess => R12Vector.S,
                        R12NavKind.SameFail => R12Vector.E,
                        R12NavKind.OtherSuccess => R12Vector.C,
                        _ => throw new InvalidOperationException()
                    };
                    fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
                    Assert.Equal(2, Volatile.Read(ref callSeq));
                }
            }
            Assert.Equal(1, fx.DirectoryChangedToastCount);
        }
        finally
        {
            releaseA.TrySetResult();
            releaseB.TrySetResult();
            fx.RestoreHooks();
            if (navTask != null)
                await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaTheory]
    [InlineData("SuspendOnly", true, false)]
    [InlineData("SuspendOnly", false, true)]
    [InlineData("HideOnly", true, true)]
    [InlineData("HideOnly", false, false)]
    [InlineData("HideForEditor", true, false)]
    [InlineData("HideForEditor", false, true)]
    public async Task R12RevalidationSurvivesSuspendHideAndSecondReturn_L05(string hideModeName,
        bool releaseOldBeforeResume, bool recreatedForFinal)
    {
        var hideMode = Enum.Parse<R12HideMode>(hideModeName);
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);

        int callSeq = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var retryAfterEnum = fx.CreateGate();
        var releaseRetry = fx.CreateGate();

        fx.Session.BeforeRefreshForTest = (_, _) =>
        {
            Interlocked.Increment(ref callSeq);
            return Task.CompletedTask;
        };
        fx.Session.AfterEnumerationForTest = async (_, _) =>
        {
            int seq = Volatile.Read(ref callSeq);
            if (seq == 1 && aAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA);
            else if (seq == 3 && retryAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseRetry);
        };

        try
        {
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long aReadId = fx.ReadIdAt(0);

            Assert.False(await fx.Window.OpenFolderAsync(fx.MissingDir, TestContext.Current.CancellationToken));
            await retryAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long retryReadId = fx.ReadIdAt(2);
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

            // C− 后 A′ 已启动，再次隐藏/进编辑器。
            fx.ApplyHide(hideMode);
            Assert.False(fx.Window.HasActiveFolderRead);
            Assert.True(fx.Window.HasPendingDirectoryChange);

            string? expectedFile = null;
            if (recreatedForFinal)
                expectedFile = fx.ReplaceTargetWithFreshDir("final.png");
            else
                fx.DeleteTarget();

            if (releaseOldBeforeResume)
            {
                releaseA.TrySetResult();
                releaseRetry.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
                Assert.False(await fx.WaitReadExitedAsync(retryReadId));
                Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                Assert.Empty(fx.ChangedGenerations);
            }

            fx.ResumeAfterHide(hideMode);
            if (!releaseOldBeforeResume)
            {
                releaseA.TrySetResult();
                releaseRetry.TrySetResult();
                Assert.False(await fx.WaitReadExitedAsync(aReadId));
                Assert.False(await fx.WaitReadExitedAsync(retryReadId));
            }

            await fx.WaitSettledAsync();
            fx.AssertVector(recreatedForFinal ? R12Vector.N : R12Vector.E, fx.InitialGen + 1, expectedFile);
            Assert.Equal(4, Volatile.Read(ref callSeq));
            Assert.Equal(1, fx.DirectoryChangedToastCount);
        }
        finally
        {
            releaseA.TrySetResult();
            releaseRetry.TrySetResult();
            fx.RestoreHooks();
        }
    }

    [AvaloniaTheory]
    [InlineData("SameSuccess", "SuspendOnly", false)]
    [InlineData("SameFail", "HideOnly", false)]
    [InlineData("OtherSuccess", "HideForEditor", false)]
    [InlineData("OtherSuccess", "HideForEditor", true)]
    [InlineData("SameSuccess", "HideOnly", true)]
    public async Task R12RevalidationSurvivesSuspendHideAndSecondReturn_L06(string navName, string hideModeName,
        bool deferTreeReloadBeforeHide)
    {
        var nav = Enum.Parse<R12NavKind>(navName);
        var hideMode = Enum.Parse<R12HideMode>(hideModeName);
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);

        int callSeq = 0;
        var aAfterEnum = fx.CreateGate();
        var releaseA = fx.CreateGate();
        var treePaused = fx.CreateGate();
        var releaseTree = fx.CreateGate();

        fx.Session.BeforeRefreshForTest = (_, _) =>
        {
            Interlocked.Increment(ref callSeq);
            return Task.CompletedTask;
        };
        fx.Session.AfterEnumerationForTest = async (_, _) =>
        {
            if (Volatile.Read(ref callSeq) == 1 && aAfterEnum.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseA);
        };
        if (deferTreeReloadBeforeHide)
        {
            fx.Window.AfterTreeReloadForTest = async () =>
            {
                if (treePaused.TrySetResult())
                    await R12Fixture.WaitAsyncGate(releaseTree);
            };
        }

        try
        {
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            await aAfterEnum.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            long aReadId = fx.ReadIdAt(0);

            string? expectedFile = null;
            if (nav == R12NavKind.SameSuccess)
                expectedFile = fx.ReplaceTargetWithFreshDir("recreated.png");

            string navTarget = nav == R12NavKind.OtherSuccess ? fx.OtherDir : fx.TargetAliasPath;
            bool expectedNav = nav != R12NavKind.SameFail;
            Assert.Equal(expectedNav, await fx.Window.OpenFolderAsync(navTarget, TestContext.Current.CancellationToken));

            if (nav == R12NavKind.SameSuccess)
                fx.Session.SelectInBrowser(expectedFile);
            else if (nav == R12NavKind.OtherSuccess)
                fx.Session.SelectInBrowser(fx.KeepFile);

            if (deferTreeReloadBeforeHide)
            {
                await treePaused.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.True(fx.Window.HasPendingTreeReload);
            }
            else
            {
                await fx.WaitSettledAsync();
            }

            // B 已结算且列表稳定，此时 H 再返回，最后释放旧 A。
            fx.ApplyHide(hideMode);
            if (deferTreeReloadBeforeHide)
            {
                releaseTree.TrySetResult();
                Dispatcher.UIThread.RunJobs();
                Assert.True(fx.Window.HasPendingTreeReload);
            }

            fx.ResumeAfterHide(hideMode);
            await fx.WaitSettledAsync();

            var expectedVector = nav switch
            {
                R12NavKind.SameSuccess => R12Vector.S,
                R12NavKind.SameFail => R12Vector.E,
                R12NavKind.OtherSuccess => R12Vector.C,
                _ => throw new InvalidOperationException()
            };
            fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
            int changedBeforeLateA = fx.ChangedGenerations.Count;

            releaseA.TrySetResult();
            Assert.False(await fx.WaitReadExitedAsync(aReadId));
            await fx.WaitSettledAsync();

            fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
            Assert.Equal(changedBeforeLateA, fx.ChangedGenerations.Count);
            // 仅剩树刷新时不得发回到 A 的导航，总读取次数仍为 2（旧 A + B）。
            Assert.Equal(2, Volatile.Read(ref callSeq));
        }
        finally
        {
            releaseA.TrySetResult();
            releaseTree.TrySetResult();
            fx.RestoreHooks();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R12RevalidationSurvivesSuspendHideAndSecondReturn_L07(bool recreated)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();
        await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: recreated);

        int targetReadCalls = 0;
        int totalCalls = 0;
        var bEntered = fx.CreateGate();
        var releaseB = fx.CreateGate();

        fx.Session.BeforeRefreshForTest = async (dir, ct) =>
        {
            int seq = Interlocked.Increment(ref totalCalls);
            if (ImageSessionService.SamePath(dir, fx.TargetDir))
                Interlocked.Increment(ref targetReadCalls);
            if (seq == 1 && bEntered.TrySetResult())
                await R12Fixture.WaitAsyncGate(releaseB, ct);
        };

        Task<bool>? navTask = null;
        try
        {
            // 隐藏时已有 B 在运行。
            navTask = fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken);
            await bEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // 首次恢复：B 仍在占槽，A 零次，保持 W。
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);
            Assert.Equal(0, Volatile.Read(ref targetReadCalls));

            // 再次 HideForEditor 取消 B。
            fx.Window.HideForEditor();
            releaseB.TrySetResult();
            Assert.False(await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);

            // 连续恢复两次：首次恢复只读一次，第二次重复 Resume 不重复读。
            fx.Window.Show();
            fx.Window.ResumeBrowsing();
            fx.Window.ResumeBrowsing();
            await fx.WaitSettledAsync();

            fx.AssertVector(recreated ? R12Vector.N : R12Vector.E, fx.InitialGen + 1);
            Assert.Equal(1, Volatile.Read(ref targetReadCalls));
            Assert.Equal(2, Volatile.Read(ref totalCalls));
            Assert.Equal(1, fx.DirectoryChangedToastCount);
        }
        finally
        {
            releaseB.TrySetResult();
            fx.RestoreHooks();
            if (navTask != null)
                await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaTheory]
    [InlineData("missing-other-dir")]
    [InlineData("external-cancel")]
    [InlineData("canceled-paste-immediate-retry")]
    [InlineData("normal-hidden-write-return")]
    public async Task R12ValidFallbackAndImmediateRetryRemainAvailable(string scenario)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        switch (scenario)
        {
            case "missing-other-dir":
                Assert.False(await fx.Window.OpenFolderAsync(fx.MissingDir, TestContext.Current.CancellationToken));
                Dispatcher.UIThread.RunJobs();
                fx.AssertVector(R12Vector.V, fx.InitialGen, expectForcedTreeReload: false);
                Assert.Empty(fx.ChangedGenerations);
                Assert.False(fx.Window.HasPendingDirectoryChange);
                Assert.Contains(fx.MissingDir, fx.StatusText.Text ?? string.Empty, StringComparison.Ordinal);
                break;

            case "external-cancel":
                var bEntered = fx.CreateGate();
                using (var cts = new CancellationTokenSource())
                {
                    fx.Session.BeforeRefreshForTest = async (_, ct) =>
                    {
                        bEntered.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                    };
                    var navTask = fx.Window.OpenFolderAsync(fx.OtherDir, cts.Token);
                    await bEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    cts.Cancel();
                    Assert.False(await navTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                }
                fx.RestoreHooks();
                Dispatcher.UIThread.RunJobs();
                fx.AssertVector(R12Vector.V, fx.InitialGen, expectForcedTreeReload: false);
                Assert.Empty(fx.ChangedGenerations);
                break;

            case "canceled-paste-immediate-retry":
                {
                    var openEntered = fx.CreateGate();
                    var unblockOpen = fx.CreateGate();
                    var originalOpen = fx.Window.OpenDirectory;
                    int calls = 0;
                    fx.Window.OpenDirectory = target =>
                    {
                        if (Interlocked.Increment(ref calls) == 1)
                        {
                            openEntered.TrySetResult();
                            R12Fixture.WaitBlockingGate(unblockOpen);
                        }
                        return originalOpen(target);
                    };
                    var firstPaste = fx.Window.PasteFilesAsync();
                    try
                    {
                        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        // 非编辑器隐藏立即取消普通粘贴。
                        fx.Window.Hide();
                    }
                    finally
                    {
                        unblockOpen.TrySetResult();
                        fx.Window.OpenDirectory = originalOpen;
                        await firstPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    }
                    fx.Window.Show();
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(fx.Window.CanTransfer);
                    // 取消后可立即再次粘贴重试并成功写入。
                    await fx.Window.PasteFilesAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    await WaitUntil(() => File.Exists(Path.Combine(fx.TargetDir, "a.png")) &&
                        fx.Session.Folder.Files.Count == 2 && fx.Window.CanTransfer);
                    Assert.Equal(fx.InitialGen + 1, fx.Session.Folder.Generation);
                    Assert.Equal(0, fx.DirectoryChangedToastCount);
                    break;
                }

            case "normal-hidden-write-return":
                {
                    var openEntered2 = fx.CreateGate();
                    var unblockOpen2 = fx.CreateGate();
                    var originalOpen2 = fx.Window.OpenDirectory;
                    fx.Window.OpenDirectory = target =>
                    {
                        openEntered2.TrySetResult();
                        R12Fixture.WaitBlockingGate(unblockOpen2);
                        return originalOpen2(target);
                    };
                    var hiddenPaste = fx.Window.PasteFilesAsync();
                    try
                    {
                        await openEntered2.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        fx.Window.HideForEditor();
                    }
                    finally
                    {
                        unblockOpen2.TrySetResult();
                        fx.Window.OpenDirectory = originalOpen2;
                        await hiddenPaste.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    }
                    Assert.True(File.Exists(Path.Combine(fx.TargetDir, "a.png")));
                    Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                    fx.Window.Show();
                    fx.Window.ResumeBrowsing();
                    await WaitUntil(() => fx.Session.Folder.Generation == fx.InitialGen + 1 &&
                        fx.Session.Folder.Files.Count == 2 &&
                        fx.Window.CanTransfer &&
                        !fx.Window.HasActiveFolderRead);
                    Assert.Equal(fx.InitialNavGen, fx.Window.NavigationGeneration);
                    Assert.Equal(0, fx.DirectoryChangedToastCount);
                    break;
                }
        }
    }

    [AvaloniaTheory]
    [InlineData("L09-a-commits-then-b")]
    [InlineData("L09-b-other-then-back-to-a-stale-fail")]
    [InlineData("L09-b-other-then-back-to-a-stale-success")]
    [InlineData("L10-third-same-success-AB")]
    [InlineData("L10-third-other-success-BA")]
    [InlineData("L10-third-other-fail-AB")]
    [InlineData("L10-third-other-fail-BA")]
    [InlineData("L11-b-other-before-notify")]
    [InlineData("L11-b-same-before-notify")]
    [InlineData("L11-non-current-tree-target")]
    [InlineData("L13-before-refresh-b-other-success")]
    [InlineData("L13-before-refresh-b-invalid-path")]
    [InlineData("L13-taken-ticket-external-cancel")]
    public async Task R12OnlyLatestReadMayCommitOrClear(string scenario)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        switch (scenario)
        {
            case "L09-a-commits-then-b":
                await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                fx.Window.Show();
                fx.Window.ResumeBrowsing();
                await fx.WaitSettledAsync();
                fx.AssertVector(R12Vector.N, fx.InitialGen + 1);

                // A 已提交 N 后再导航缺失异目录失败，保持 N 且不增代。
                Assert.False(await fx.Window.OpenFolderAsync(fx.MissingDir, TestContext.Current.CancellationToken));
                await fx.WaitSettledAsync();
                fx.AssertVector(R12Vector.N, fx.InitialGen + 1);

                // 再显式同路径导航成功，再加一代（g+2）。
                Assert.True(await fx.Window.OpenFolderAsync(fx.TargetDir, TestContext.Current.CancellationToken));
                fx.Session.SelectInBrowser(Path.Combine(fx.TargetDir, "recreated.png"));
                await fx.WaitSettledAsync();
                fx.AssertVector(R12Vector.S, fx.InitialGen + 2);
                break;

            case "L09-b-other-then-back-to-a-stale-fail":
            case "L09-b-other-then-back-to-a-stale-success":
                {
                    bool staleSuccess = scenario.EndsWith("stale-success", StringComparison.Ordinal);
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: staleSuccess);
                    int calls = 0;
                    var aAfter = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    fx.Session.BeforeRefreshForTest = (_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; };
                    fx.Session.AfterEnumerationForTest = async (_, _) =>
                    {
                        if (Volatile.Read(ref calls) == 1 && aAfter.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseA);
                    };
                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aAfter.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        long aReadId = fx.ReadIdAt(0);

                        Assert.True(await fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken));
                        fx.Session.SelectInBrowser(fx.KeepFile);
                        await fx.WaitSettledAsync();
                        fx.AssertVector(R12Vector.C, fx.InitialGen + 1);

                        string fresh = fx.ReplaceTargetWithFreshDir("fresh.png");
                        Assert.True(await fx.Window.OpenFolderAsync(fx.TargetDir, TestContext.Current.CancellationToken));
                        fx.Session.SelectInBrowser(fresh);
                        await fx.WaitSettledAsync();
                        fx.AssertVector(R12Vector.S, fx.InitialGen + 2, fresh);
                        int changedBefore = fx.ChangedGenerations.Count;

                        releaseA.TrySetResult();
                        Assert.False(await fx.WaitReadExitedAsync(aReadId));
                        await fx.WaitSettledAsync();
                        fx.AssertVector(R12Vector.S, fx.InitialGen + 2, fresh);
                        Assert.Equal(changedBefore, fx.ChangedGenerations.Count);
                    }
                    finally
                    {
                        releaseA.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }

            case "L10-third-same-success-AB":
            case "L10-third-other-success-BA":
            case "L10-third-other-fail-AB":
            case "L10-third-other-fail-BA":
                {
                    bool reverseRelease = scenario.EndsWith("-BA", StringComparison.Ordinal);
                    bool thirdFail = scenario.Contains("other-fail", StringComparison.Ordinal);
                    bool thirdSame = scenario.Contains("same-success", StringComparison.Ordinal);
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);

                    int calls = 0;
                    var aAfter = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    var bAfter = fx.CreateGate();
                    var releaseB = fx.CreateGate();
                    fx.Session.BeforeRefreshForTest = (_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; };
                    fx.Session.AfterEnumerationForTest = async (_, _) =>
                    {
                        int seq = Volatile.Read(ref calls);
                        if (seq == 1 && aAfter.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseA);
                        else if (seq == 2 && bAfter.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseB);
                    };

                    Task<bool>? navB = null;
                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aAfter.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        long aReadId = fx.ReadIdAt(0);

                        navB = fx.Window.OpenFolderAsync(fx.MissingDir, TestContext.Current.CancellationToken);
                        await bAfter.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        long bReadId = fx.ReadIdAt(1);

                        string? expectedFile = null;
                        string thirdTarget;
                        if (thirdSame)
                        {
                            expectedFile = fx.ReplaceTargetWithFreshDir("third.png");
                            thirdTarget = fx.TargetAliasPath;
                        }
                        else if (thirdFail)
                        {
                            thirdTarget = Path.Combine(fx.Paste.Files.Directory, "missing-d");
                        }
                        else
                        {
                            expectedFile = fx.KeepFile;
                            thirdTarget = fx.OtherDir;
                        }

                        bool thirdRes = await fx.Window.OpenFolderAsync(thirdTarget, TestContext.Current.CancellationToken);
                        Assert.Equal(!thirdFail, thirdRes);
                        if (thirdSame) fx.Session.SelectInBrowser(expectedFile);
                        else if (!thirdFail) fx.Session.SelectInBrowser(fx.KeepFile);

                        await fx.WaitSettledAsync();
                        var expectedVector = thirdSame ? R12Vector.S : thirdFail ? R12Vector.E : R12Vector.C;
                        fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
                        int changedBefore = fx.ChangedGenerations.Count;

                        if (reverseRelease)
                        {
                            releaseB.TrySetResult();
                            Assert.False(await fx.WaitReadExitedAsync(bReadId));
                            releaseA.TrySetResult();
                            Assert.False(await fx.WaitReadExitedAsync(aReadId));
                        }
                        else
                        {
                            releaseA.TrySetResult();
                            Assert.False(await fx.WaitReadExitedAsync(aReadId));
                            releaseB.TrySetResult();
                            Assert.False(await fx.WaitReadExitedAsync(bReadId));
                        }

                        Assert.False(await navB.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                        await fx.WaitSettledAsync();
                        fx.AssertVector(expectedVector, fx.InitialGen + 1, expectedFile);
                        Assert.Equal(changedBefore, fx.ChangedGenerations.Count);
                        Assert.Equal(thirdFail ? 4 : 3, Volatile.Read(ref calls));
                    }
                    finally
                    {
                        releaseA.TrySetResult();
                        releaseB.TrySetResult();
                        fx.RestoreHooks();
                        if (navB != null)
                            await navB.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    }
                    break;
                }

            case "L11-b-other-before-notify":
            case "L11-b-same-before-notify":
                {
                    bool same = scenario.EndsWith("-same-before-notify", StringComparison.Ordinal);
                    int calls = 0;
                    fx.Session.BeforeRefreshForTest = (_, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; };
                    string? expectedFile = null;

                    var pasteTask = await fx.TriggerDirectoryChangedAsync(R12Entry.Visible, recreateForFirstA: same,
                        afterOpenBlocked: async () =>
                        {
                            if (same)
                            {
                                expectedFile = Path.Combine(fx.TargetDir, "recreated.png");
                                Assert.True(await fx.Window.OpenFolderAsync(fx.TargetAliasPath, TestContext.Current.CancellationToken));
                            }
                            else
                            {
                                expectedFile = fx.KeepFile;
                                Assert.True(await fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken));
                            }
                            fx.Session.SelectInBrowser(expectedFile);
                        });

                    await pasteTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    await fx.WaitSettledAsync();

                    fx.AssertVector(same ? R12Vector.S : R12Vector.C, fx.InitialGen + 1, expectedFile);
                    // 仅 B 读过一次，通知到达后不再重读旧 A，但强制刷新了目录树。
                    Assert.Equal(1, Volatile.Read(ref calls));
                    Assert.Equal(1, fx.DirectoryChangedToastCount);
                    break;
                }

            case "L11-non-current-tree-target":
                {
                    var otherNode = fx.Tree.Items.OfType<DirectoryTreeItem>().First(n => n.DirectoryPath == fx.OtherDir);
                    var target = new BrowserTargetDirectory(fx.OtherDir, otherNode.DirectoryId);
                    Directory.Delete(fx.OtherDir, recursive: true);

                    await fx.Window.DropFilesAsync([new TransferItem(fx.SourceFile)], target, TransferMode.Copy, false, default)
                        .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    await fx.WaitSettledAsync();

                    // 浏览 S 未变，重读有效 A：V 且代次 g+1，强制刷树并移除失效节点 OtherDir。
                    fx.AssertVector(R12Vector.V, fx.InitialGen + 1, expectForcedTreeReload: true);
                    Assert.NotSame(fx.InitialTreeRoot, fx.Tree.Items.OfType<DirectoryTreeItem>().First());
                    Assert.DoesNotContain(fx.Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == fx.OtherDir);
                    Assert.Equal(1, fx.DirectoryChangedToastCount);
                    break;
                }

            case "L13-before-refresh-b-other-success":
            case "L13-before-refresh-b-invalid-path":
                {
                    bool invalidPath = scenario.EndsWith("invalid-path", StringComparison.Ordinal);
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);

                    int calls = 0;
                    var aBefore = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    fx.Session.BeforeRefreshForTest = async (_, _) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1 && aBefore.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseA, CancellationToken.None);
                    };

                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aBefore.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        long aReadId = fx.ReadIdAt(0);
                        fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

                        string bTarget = invalidPath ? "bad\0path" : fx.OtherDir;
                        bool bRes = await fx.Window.OpenFolderAsync(bTarget, TestContext.Current.CancellationToken);
                        Assert.Equal(!invalidPath, bRes);
                        if (!invalidPath) fx.Session.SelectInBrowser(fx.KeepFile);

                        await fx.WaitSettledAsync();
                        var expectedVector = invalidPath ? R12Vector.E : R12Vector.C;
                        fx.AssertVector(expectedVector, fx.InitialGen + 1, invalidPath ? null : fx.KeepFile);
                        int changedBefore = fx.ChangedGenerations.Count;

                        // 放行在取号后、GetFullPath 前暂停的旧 A：无权反超。
                        releaseA.TrySetResult();
                        Assert.False(await fx.WaitReadExitedAsync(aReadId));
                        await fx.WaitSettledAsync();
                        fx.AssertVector(expectedVector, fx.InitialGen + 1, invalidPath ? null : fx.KeepFile);
                        Assert.Equal(changedBefore, fx.ChangedGenerations.Count);
                    }
                    finally
                    {
                        releaseA.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }

            case "L13-taken-ticket-external-cancel":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                    int calls = 0;
                    var bEntered = fx.CreateGate();
                    var releaseB = fx.CreateGate();
                    fx.Session.BeforeRefreshForTest = async (_, ct) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1 && bEntered.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseB, ct);
                    };

                    using var cts = new CancellationTokenSource();
                    try
                    {
                        // 隐藏期间用外部令牌启动 B，使其取号后尚未提交即被取消；此时 D 仍真，返回后应补读 A′ 到 N。
                        var navB = fx.Window.OpenFolderAsync(fx.OtherDir, cts.Token);
                        await bEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        fx.AssertVector(R12Vector.W, fx.InitialGen, checkTree: false);

                        cts.Cancel();
                        Assert.False(await navB.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                        await fx.WaitSettledAsync();
                        fx.AssertVector(R12Vector.N, fx.InitialGen + 1);
                        Assert.Equal(2, Volatile.Read(ref calls));
                    }
                    finally
                    {
                        releaseB.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }
        }
    }

    [AvaloniaTheory]
    [InlineData("L12-close-with-late-callback")]
    [InlineData("L12-drain-holds-issue")]
    [InlineData("L12-drain-timeout-still-stale")]
    [InlineData("L12-drain-timeout-already-settled")]
    [InlineData("L14-return-first-item-and-same-dir-reload")]
    [InlineData("L14-repeated-show-resume")]
    [InlineData("L14-nav-during-tree-reload")]
    [InlineData("L14-new-pending-during-tree-reload")]
    public async Task R12RevalidationLifecycleAndTreeOwnership(string scenario)
    {
        using var fx = new R12Fixture();
        await fx.InitializeAsync();

        switch (scenario)
        {
            case "L12-close-with-late-callback":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                    var aAfter = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    fx.Session.AfterEnumerationForTest = async (_, _) =>
                    {
                        if (aAfter.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseA);
                    };
                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aAfter.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        long aReadId = fx.ReadIdAt(0);

                        fx.Window.Close();
                        Assert.False(fx.Window.HasPendingDirectoryChange);
                        Assert.False(fx.Window.HasActiveFolderRead);

                        releaseA.TrySetResult();
                        Assert.False(await fx.WaitReadExitedAsync(aReadId));
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(fx.InitialGen, fx.Session.Folder.Generation);
                        Assert.Empty(fx.ChangedGenerations);
                        Assert.Single(fx.StartedReads);
                    }
                    finally
                    {
                        releaseA.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }

            case "L12-drain-holds-issue":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);

                    var verifyEntered = fx.CreateGate();
                    var releaseVerify = fx.CreateGate();
                    var originalOpen = fx.Window.OpenDirectory;
                    int verifyCalls = 0;
                    fx.Window.OpenDirectory = target =>
                    {
                        var dir = originalOpen(target);
                        dir.ReadSelectionId = handle =>
                        {
                            if (Interlocked.Increment(ref verifyCalls) == 1 && verifyEntered.TrySetResult())
                                R12Fixture.WaitBlockingGate(releaseVerify);
                            return FileObjectId.ReadHandle(handle);
                        };
                        return dir;
                    };

                    Task? blockingDrop = null;
                    Task<bool>? drainTask = null;
                    try
                    {
                        var dropTarget = new BrowserTargetDirectory(fx.OtherDir, FileObjectId.Read(fx.OtherDir));
                        blockingDrop = fx.Window.DropFilesAsync([new TransferItem(fx.SourceFile)], dropTarget, TransferMode.Copy, false, default);
                        await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 排空开始后停发重验，即使恢复可见也不得启动维护读取。
                        drainTask = fx.Window.DrainTransferAsync();
                        Assert.False(fx.Window.CanTransfer);

                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        Dispatcher.UIThread.RunJobs();
                        Assert.Empty(fx.StartedReads);
                        Assert.False(fx.Window.HasActiveFolderRead);
                        Assert.True(fx.Window.HasPendingDirectoryChange);

                        releaseVerify.TrySetResult();
                        Assert.True(await drainTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(
                            () => blockingDrop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                        Dispatcher.UIThread.RunJobs();

                        Assert.Empty(fx.StartedReads);
                        Assert.True(fx.Window.HasPendingDirectoryChange);
                        Assert.False(fx.Window.CanTransfer);
                        Assert.Equal(0, fx.DirectoryChangedToastCount);
                        Assert.False(File.Exists(Path.Combine(fx.OtherDir, "a.png")));
                    }
                    finally
                    {
                        releaseVerify.TrySetResult();
                        fx.Window.OpenDirectory = originalOpen;
                        if (drainTask != null && !drainTask.IsCompleted)
                            await drainTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        if (blockingDrop != null && !blockingDrop.IsCompleted)
                        {
                            try { await blockingDrop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); }
                            catch (OperationCanceledException) { }
                        }
                    }
                    break;
                }

            case "L12-drain-timeout-still-stale":
            case "L12-drain-timeout-already-settled":
                {
                    bool alreadySettled = scenario.EndsWith("already-settled", StringComparison.Ordinal);
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: !alreadySettled);

                    int refreshCalls = 0;
                    var aEntered = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    long revokedReadId = 0;

                    if (alreadySettled)
                    {
                        Assert.True(await fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken));
                        fx.Session.SelectInBrowser(fx.KeepFile);
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await fx.WaitSettledAsync();
                    }
                    else
                    {
                        fx.Session.BeforeRefreshForTest = async (_, ct) =>
                        {
                            if (Interlocked.Increment(ref refreshCalls) == 1 && aEntered.TrySetResult())
                                await R12Fixture.WaitAsyncGate(releaseA, ct);
                        };
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        revokedReadId = fx.ReadIdAt(0);
                    }

                    // 在后台传输的不可取消核验点阻塞，使 DrainTransferAsync 确定性超时并恢复推进。
                    var verifyEntered = fx.CreateGate();
                    var releaseVerify = fx.CreateGate();
                    var originalOpen = fx.Window.OpenDirectory;
                    int verifyCalls = 0;
                    fx.Window.OpenDirectory = target =>
                    {
                        var dir = originalOpen(target);
                        dir.ReadSelectionId = handle =>
                        {
                            if (Interlocked.Increment(ref verifyCalls) == 1 && verifyEntered.TrySetResult())
                                R12Fixture.WaitBlockingGate(releaseVerify);
                            return FileObjectId.ReadHandle(handle);
                        };
                        return dir;
                    };

                    Task? blockingDrop = null;
                    try
                    {
                        var dropTarget = new BrowserTargetDirectory(fx.OtherDir, FileObjectId.Read(fx.OtherDir));
                        blockingDrop = fx.Window.DropFilesAsync([new TransferItem(fx.SourceFile)], dropTarget, TransferMode.Copy, false, default);
                        await verifyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 排空超时返回 false 并自动恢复推进；仍待验时撤旧维护并补读 A′，已收敛时不重读。
                        Assert.False(await fx.Window.DrainTransferAsync(TimeSpan.FromMilliseconds(15)));

                        releaseVerify.TrySetResult();
                        releaseA.TrySetResult();
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(
                            () => blockingDrop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                        if (!alreadySettled)
                            Assert.False(await fx.WaitReadExitedAsync(revokedReadId));
                    }
                    finally
                    {
                        releaseVerify.TrySetResult();
                        releaseA.TrySetResult();
                        fx.Window.OpenDirectory = originalOpen;
                        fx.RestoreHooks();
                        if (blockingDrop != null && !blockingDrop.IsCompleted)
                        {
                            try { await blockingDrop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); }
                            catch (OperationCanceledException) { }
                        }
                    }

                    await fx.WaitSettledAsync();
                    Assert.False(File.Exists(Path.Combine(fx.OtherDir, "a.png")));
                    Assert.Equal(1, fx.DirectoryChangedToastCount);
                    if (alreadySettled)
                    {
                        fx.AssertVector(R12Vector.C, fx.InitialGen + 1);
                        Assert.Single(fx.StartedReads);
                    }
                    else
                    {
                        fx.AssertVector(R12Vector.N, fx.InitialGen + 1);
                        Assert.Equal(2, fx.StartedReads.Count);
                    }
                    break;
                }

            case "L14-return-first-item-and-same-dir-reload":
                {
                    // 同目录 Reload（编辑器保存/批量刷新）不增导航代次；隐藏期间跨目录树拖放仍能定位首项并保留原通知。
                    long navBefore = fx.Window.NavigationGeneration;
                    var openEntered = fx.CreateGate();
                    var unblockOpen = fx.CreateGate();
                    var originalOpen = fx.Window.OpenDirectory;
                    fx.Window.OpenDirectory = target =>
                    {
                        openEntered.TrySetResult();
                        R12Fixture.WaitBlockingGate(unblockOpen);
                        return originalOpen(target);
                    };

                    var otherNode = fx.Tree.Items.OfType<DirectoryTreeItem>().First(n => n.DirectoryPath == fx.OtherDir);
                    var dropTask = fx.Window.DropFilesAsync([new TransferItem(fx.SourceFile)],
                        new BrowserTargetDirectory(fx.OtherDir, otherNode.DirectoryId), TransferMode.Copy, false, default);
                    try
                    {
                        await openEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                        fx.Window.HideForEditor();
                    }
                    finally
                    {
                        unblockOpen.TrySetResult();
                        fx.Window.OpenDirectory = originalOpen;
                        await dropTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    }

                    // 编辑器同目录刷新不增导航代次。
                    Assert.True(await fx.Window.ReloadFolderAsync(fx.TargetDir, TestContext.Current.CancellationToken));
                    Assert.Equal(navBefore, fx.Window.NavigationGeneration);

                    // 返回后 RestoreDropAsync 按原导航代次成功定位首个写入项，且返回后弹出原 D135 传输通知。
                    Assert.True(await fx.Window.RestoreDropAsync(navBefore, TestContext.Current.CancellationToken));
                    Assert.Equal(fx.OtherDir, fx.Session.Folder.Directory);
                    Assert.Equal(Path.Combine(fx.OtherDir, "a.png"), fx.Session.Selection.Path);
                    Assert.Equal(navBefore + 1, fx.Window.NavigationGeneration);

                    fx.Window.Show();
                    fx.Window.ResumeBrowsing();
                    await fx.WaitSettledAsync();
                    Assert.NotNull(fx.Window.Toast.Current);
                    fx.Window.Toast.Dismiss();
                    Dispatcher.UIThread.RunJobs();

                    // 另验回到 TargetDir 后，同目录维护重验不增导航代次但代次 +1 且落到重建目录。
                    Assert.True(await fx.Window.OpenFolderAsync(fx.TargetDir, TestContext.Current.CancellationToken));
                    fx.Session.SelectInBrowser(fx.OldFile);
                    await WaitUntil(() => fx.Window.CanTransfer && fx.Session.Folder.Directory == fx.TargetDir);
                    long genBeforeReval = fx.Session.Folder.Generation;
                    long navBeforeReval = fx.Window.NavigationGeneration;
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                    fx.Window.Show();
                    fx.Window.ResumeBrowsing();
                    await fx.WaitSettledAsync();
                    Assert.Equal(fx.TargetDir, fx.Session.Folder.Directory);
                    Assert.Equal([Path.Combine(fx.TargetDir, "recreated.png")], fx.Session.Folder.SortedPaths);
                    Assert.Equal(genBeforeReval + 1, fx.Session.Folder.Generation);
                    Assert.Equal(navBeforeReval, fx.Window.NavigationGeneration);
                    Assert.Equal(1, fx.DirectoryChangedToastCount);
                    break;
                }

            case "L14-repeated-show-resume":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                    int calls = 0;
                    var aEntered = fx.CreateGate();
                    var releaseA = fx.CreateGate();
                    fx.Session.BeforeRefreshForTest = async (_, ct) =>
                    {
                        if (Interlocked.Increment(ref calls) == 1 && aEntered.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseA, ct);
                    };
                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await aEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 读取进行中重复 Show/Resume 不得启动第二次重验。
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        fx.Window.ResumeBrowsing();
                        releaseA.TrySetResult();

                        await fx.WaitSettledAsync();
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await fx.WaitSettledAsync();

                        fx.AssertVector(R12Vector.N, fx.InitialGen + 1);
                        Assert.Equal(1, Volatile.Read(ref calls));
                        Assert.Equal(1, fx.DirectoryChangedToastCount);
                    }
                    finally
                    {
                        releaseA.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }

            case "L14-nav-during-tree-reload":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: true);
                    int treeReloadCount = 0;
                    var firstTreeEntered = fx.CreateGate();
                    var releaseFirstTree = fx.CreateGate();
                    fx.Window.AfterTreeReloadForTest = async () =>
                    {
                        if (Interlocked.Increment(ref treeReloadCount) == 1 && firstTreeEntered.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseFirstTree);
                    };
                    try
                    {
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        await firstTreeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 树刷新进行中再导航到 OtherDir。
                        Assert.True(await fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken));
                        fx.Session.SelectInBrowser(fx.KeepFile);
                        Assert.True(fx.Window.HasPendingTreeReload);

                        // 放行过期树刷新：不得消费新代次的待办，必须补一次面向 OtherDir 的树刷新。
                        releaseFirstTree.TrySetResult();
                        await fx.WaitSettledAsync();

                        fx.AssertVector(R12Vector.C, fx.InitialGen + 2);
                        Assert.Equal(2, Volatile.Read(ref treeReloadCount));
                    }
                    finally
                    {
                        releaseFirstTree.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }

            case "L14-new-pending-during-tree-reload":
                {
                    await fx.TriggerDirectoryChangedAsync(R12Entry.EditorReturn, recreateForFirstA: false);
                    int treeReloadCount = 0;
                    var firstTreeEntered = fx.CreateGate();
                    var releaseFirstTree = fx.CreateGate();
                    fx.Window.AfterTreeReloadForTest = async () =>
                    {
                        if (Interlocked.Increment(ref treeReloadCount) == 1 && firstTreeEntered.TrySetResult())
                            await R12Fixture.WaitAsyncGate(releaseFirstTree);
                    };
                    try
                    {
                        // 先导航到 OtherDir，使第一轮树刷新在 OtherDir 上启动并暂停。
                        fx.Window.Show();
                        fx.Window.ResumeBrowsing();
                        Assert.True(await fx.Window.OpenFolderAsync(fx.OtherDir, TestContext.Current.CancellationToken));
                        await firstTreeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 第一轮树刷新尚未结束时，OtherDir 被删除并触发第二次 DirectoryChanged 登记。
                        var otherTarget = new BrowserTargetDirectory(fx.OtherDir, fx.Session.Folder.DirectoryId);
                        Directory.Delete(fx.OtherDir, recursive: true);
                        await fx.Window.DropFilesAsync([new TransferItem(fx.SourceFile)], otherTarget, TransferMode.Copy, false, default)
                            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                        // 放行过期树刷新：不得消费新的 P，最终收敛到 E 且树刷新至少执行两次。
                        releaseFirstTree.TrySetResult();
                        await fx.WaitSettledAsync();
                        fx.AssertVector(R12Vector.E, fx.InitialGen + 2);
                        Assert.True(Volatile.Read(ref treeReloadCount) >= 2);
                        Assert.DoesNotContain(fx.Tree.Items.OfType<DirectoryTreeItem>(), n => n.DirectoryPath == fx.OtherDir);
                        // 第一条「目录已变化」气泡仍在显示，第二条按 ToastService 队列策略排队；关闭当前气泡后立即可见。
                        Assert.Equal(1, fx.DirectoryChangedToastCount);
                        fx.Window.Toast.Dismiss();
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(2, fx.DirectoryChangedToastCount);
                    }
                    finally
                    {
                        releaseFirstTree.TrySetResult();
                        fx.RestoreHooks();
                    }
                    break;
                }
        }
    }
}
