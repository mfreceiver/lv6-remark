using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

[Collection(SettingsDiagnosticCollection.Name)]
public sealed class BrowserFilterWindowTests
{
    private static readonly CompositeFormat HeBrowserFilterResultCountFormat = CompositeFormat.Parse(Strings.He_Browser_FilterResultCount);

    [AvaloniaFact]
    public async Task FilteringDoesNotEnumerateDirectoryOrChangeGeneration()
    {
        using var fixture = new FilterFixture();
        string ftif = fixture.WriteSample("alpha.ftif");
        fixture.WriteSample("beta.png");
        fixture.WriteSample("alpha-note.jpg");
        await fixture.OpenAsync();

        int readsBefore = fixture.ReadCount;
        long generationBefore = fixture.Window.Generation;

        fixture.Window.SetFilterForTest(new BrowserFilter("alpha", BrowserFilterKind.FtifOnly));
        Pump();

        Assert.Equal(readsBefore, fixture.ReadCount);
        Assert.Equal(generationBefore, fixture.Window.Generation);
        Assert.Equal([ftif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
    }

    [AvaloniaFact]
    public async Task KeywordDebounceAppliesTrailingValueAndKindSwitchCancelsStaleCallback()
    {
        using var fixture = new FilterFixture();
        string alphaPng = fixture.WriteSample("alpha.png");
        string betaFtif = fixture.WriteSample("beta.ftif");
        fixture.WriteSample("gamma.png");
        await fixture.OpenAsync();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var ftifButton = fixture.Window.FindControl<RadioButton>("FilterFtifButton")!;

        keywordBox.Text = "alpha";
        Pump();
        Assert.True(fixture.Window.HasPendingFilterDebounceForTest);
        Assert.Equal(3, fixture.Window.PublishedListingForTest.Files.Count);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Pump();
        Assert.Equal(3, fixture.Window.PublishedListingForTest.Files.Count);

        keywordBox.Text = "beta";
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Pump();
        // Still inside trailing 150 ms window from the second edit.
        Assert.Equal(3, fixture.Window.PublishedListingForTest.Files.Count);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Pump();
        Assert.Equal([betaFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());

        // Type stale keyword, then immediately switch kind: kind switch must apply immediately and cancel old timer.
        keywordBox.Text = "alpha";
        Pump();
        Assert.True(fixture.Window.HasPendingFilterDebounceForTest);

        ftifButton.IsChecked = true;
        Pump();
        Assert.False(fixture.Window.HasPendingFilterDebounceForTest);
        Assert.Empty(fixture.Window.PublishedListingForTest.Files);

        fixture.Clock.Advance(TimeSpan.FromMilliseconds(200));
        Pump();
        Assert.Equal(BrowserFilterKind.FtifOnly, fixture.Window.AppliedFilter.Kind);
        Assert.Equal("alpha", fixture.Window.AppliedFilter.Keyword);
        Assert.DoesNotContain(alphaPng, fixture.Window.PublishedListingForTest.Files.Select(file => file.Path));
    }

    [AvaloniaFact]
    public async Task HiddenSelectionCannotBeDeleted()
    {
        using var fixture = new FilterFixture();
        string hiddenPng = fixture.WriteSample("hidden.png");
        string visibleFtif = fixture.WriteSample("shown.ftif");
        await fixture.OpenAsync();

        var recycler = new RecordingRecycler();
        fixture.Window.Recycler = recycler;
        fixture.Window.SelectTile(hiddenPng);
        Pump();
        Assert.Equal(hiddenPng, fixture.Window.PublishedSelectedPath);

        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        Pump();

        Assert.Null(fixture.Window.PublishedSelectedPath);
        Assert.Equal(hiddenPng, fixture.Window.SelectedPath);
        Assert.Equal([visibleFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());

        await fixture.Window.DeleteEntryAsync(hiddenPng);
        Assert.Empty(recycler.DeletedPaths);
        Assert.True(File.Exists(hiddenPng));
    }

    [AvaloniaFact]
    public async Task ClearFilterRestoresSelection()
    {
        using var fixture = new FilterFixture();
        string originalPng = fixture.WriteSample("keep.png");
        fixture.WriteSample("other.ftif");
        await fixture.OpenAsync();

        fixture.Window.SelectTile(originalPng);
        Pump();

        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        Pump();
        Assert.Null(fixture.Window.PublishedSelectedPath);
        Assert.Equal(originalPng, fixture.Window.SelectedPath);

        fixture.Window.ClearFilter();
        Pump();
        Assert.Equal(originalPng, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task ClearFilterDoesNotOverrideNewUserSelection()
    {
        using var fixture = new FilterFixture();
        string firstPng = fixture.WriteSample("first.png");
        string secondFtif = fixture.WriteSample("second.ftif");
        await fixture.OpenAsync();

        fixture.Window.SelectTile(firstPng);
        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        Pump();

        fixture.Window.SelectTile(secondFtif);
        Pump();
        Assert.Equal(secondFtif, fixture.Window.PublishedSelectedPath);

        fixture.Window.ClearFilter();
        Pump();
        Assert.Equal(secondFtif, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task DetailsNavigationUsesVisibleEntries()
    {
        using var fixture = new FilterFixture();
        string aPng = fixture.WriteSample("a.png");
        fixture.WriteSample("b.ftif");
        string cPng = fixture.WriteSample("c.png");
        fixture.WriteSample("d.ftif");
        await fixture.OpenAsync();

        fixture.Window.DisplayOptions = fixture.Window.DisplayOptions with { View = BrowserViewMode.Details };
        Pump();

        fixture.Window.SelectTile(aPng);
        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.OriginalOnly));
        Pump();

        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        list.Focus();
        list.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            Source = list
        });
        Pump();

        Assert.Equal(cPng, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task ThumbnailNavigationStartsAtFirstVisibleAfterFilter()
    {
        using var fixture = new FilterFixture();
        string aPng = fixture.WriteSample("a.png");
        string bPng = fixture.WriteSample("b.png");
        string cFtif = fixture.WriteSample("c.ftif");
        string dPng = fixture.WriteSample("d.png");
        await fixture.OpenAsync();

        // Put cursor at index 2 (cFtif), then filter out .ftif leaving [a.png, b.png, d.png].
        fixture.Window.SelectTile(cFtif);
        Pump();
        Assert.Equal(cFtif, fixture.Window.PublishedSelectedPath);

        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.OriginalOnly));
        Pump();
        Assert.Null(fixture.Window.PublishedSelectedPath);

        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        list.Focus();
        list.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            Source = list
        });
        Pump();

        Assert.Equal(aPng, fixture.Window.PublishedSelectedPath);
        Assert.Contains(bPng, fixture.Window.PublishedListingForTest.Files.Select(file => file.Path));
        Assert.Contains(dPng, fixture.Window.PublishedListingForTest.Files.Select(file => file.Path));
    }

    [AvaloniaFact]
    public async Task DeleteWhileFilteredSelectsNextVisibleItemAndNeverSelectsHidden()
    {
        using var fixture = new FilterFixture();
        string aFtif = fixture.WriteSample("a.ftif");
        fixture.WriteSample("b.png");
        string cFtif = fixture.WriteSample("c.ftif");
        await fixture.OpenAsync();

        var recycler = new DeletingRecycler();
        fixture.Window.Recycler = recycler;
        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        fixture.Window.SelectTile(aFtif);
        Pump();

        await fixture.Window.DeleteEntryAsync(aFtif);
        await fixture.WaitIdleAsync();
        Pump();

        Assert.Equal([cFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
        Assert.Equal(cFtif, fixture.Window.PublishedSelectedPath);

        // Deleting the last visible matching item must not select the hidden b.png.
        await fixture.Window.DeleteEntryAsync(cFtif);
        await fixture.WaitIdleAsync();
        Pump();

        Assert.Empty(fixture.Window.PublishedListingForTest.Files);
        Assert.Null(fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task EmptyFilterStateShowsMessageAndClearButton()
    {
        using var fixture = new FilterFixture();
        fixture.WriteSample("sample.png");
        await fixture.OpenAsync();

        var folderMessage = fixture.Window.FindControl<TextBlock>("FolderMessage")!;
        var filterEmptyPanel = fixture.Window.FindControl<StackPanel>("FilterEmptyPanel")!;
        var resetButton = fixture.Window.FindControl<Button>("FilterResetButton")!;

        fixture.Window.SetFilterForTest(new BrowserFilter("nomatch", BrowserFilterKind.All));
        Pump();

        Assert.False(folderMessage.IsVisible);
        Assert.True(filterEmptyPanel.IsVisible);
        Assert.True(resetButton.IsVisible);

        fixture.Window.ClearFilter();
        Pump();

        Assert.False(filterEmptyPanel.IsVisible);
        Assert.False(folderMessage.IsVisible);
        Assert.Single(fixture.Window.PublishedListingForTest.Files);
    }

    [AvaloniaFact]
    public async Task ExternalRefreshPreservesActiveFilter()
    {
        using var fixture = new FilterFixture();
        string initialFtif = fixture.WriteSample("a.ftif");
        fixture.WriteSample("b.png");
        await fixture.OpenAsync();

        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        Pump();
        Assert.Equal([initialFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());

        string addedFtif = fixture.WriteSample("c.ftif");
        fixture.WriteSample("d.png");
        fixture.Watcher.Emit(fixture.Dir, new BrowserDirectoryChange(WatcherChangeTypes.Created, addedFtif, null));
        Pump();
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(400));

        await FilterFixture.WaitUntilAsync(() =>
            fixture.Session.Folder.SortedPaths.Contains(addedFtif, ImageSessionService.PathComparer));
        await fixture.WaitIdleAsync();
        Pump();

        Assert.Equal(BrowserFilterKind.FtifOnly, fixture.Window.AppliedFilter.Kind);
        Assert.Equal([initialFtif, addedFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
    }

    [AvaloniaFact]
    public async Task DeferredFilteringWaitsForInteractionGuardAndFullscreenClose()
    {
        using var fixture = new FilterFixture();
        string aPng = fixture.WriteSample("a.png");
        string bFtif = fixture.WriteSample("b.ftif");
        await fixture.OpenAsync();

        using (fixture.Window.BeginInteractionGuard())
        {
            fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
            Pump();
            Assert.Equal(BrowserFilterKind.All, fixture.Window.AppliedFilter.Kind);
            Assert.Equal(BrowserFilterKind.FtifOnly, fixture.Window.PendingFilterForTest?.Kind);
            Assert.Equal(2, fixture.Window.PublishedListingForTest.Files.Count);
        }

        Pump();
        Assert.Equal(BrowserFilterKind.FtifOnly, fixture.Window.AppliedFilter.Kind);
        Assert.Null(fixture.Window.PendingFilterForTest);
        Assert.Equal([bFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());

        // Also verify fullscreen guard defers filter publication until fullscreen closes.
        fixture.Window.ClearFilter();
        fixture.Window.SelectTile(aPng);
        await FilterFixture.WaitUntilAsync(() =>
        {
            var button = fixture.Window.FindControl<Button>("PreviewFullscreen");
            return button is { IsVisible: true, IsEnabled: true };
        });

        var fullscreenButton = fixture.Window.FindControl<Button>("PreviewFullscreen")!;
        fullscreenButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await FilterFixture.WaitUntilAsync(() => fixture.Window.FullscreenWindow is not null);

        fixture.Window.SetFilterForTest(new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly));
        Pump();
        Assert.Equal(BrowserFilterKind.All, fixture.Window.AppliedFilter.Kind);
        Assert.Equal(2, fixture.Window.PublishedListingForTest.Files.Count);

        fixture.Window.CloseFullscreen(syncSelection: true);
        await FilterFixture.WaitUntilAsync(() => fixture.Window.FullscreenWindow is null);
        Pump();

        Assert.Equal(BrowserFilterKind.FtifOnly, fixture.Window.AppliedFilter.Kind);
        Assert.Equal([bFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
    }

    [AvaloniaFact]
    public async Task FullscreenStepsOnlyThroughVisibleSameFormatFiles()
    {
        using var fixture = new FilterFixture();
        string alpha1 = fixture.WriteSample("alpha-1.png");
        fixture.WriteSample("beta-2.png");
        string alpha3 = fixture.WriteSample("alpha-3.png");
        fixture.WriteSample("alpha-4.ftif");
        await fixture.OpenAsync();

        fixture.Window.SetFilterForTest(new BrowserFilter("alpha", BrowserFilterKind.All));
        fixture.Window.SelectTile(alpha1);
        await FilterFixture.WaitUntilAsync(() =>
        {
            var button = fixture.Window.FindControl<Button>("PreviewFullscreen");
            return button is { IsVisible: true, IsEnabled: true };
        });

        var fullscreenButton = fixture.Window.FindControl<Button>("PreviewFullscreen")!;
        fullscreenButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await FilterFixture.WaitUntilAsync(() => fixture.Window.FullscreenWindow is not null);

        var fullscreen = fixture.Window.FullscreenWindow!;
        Assert.Equal(alpha1, fullscreen.DisplayedPath);

        fullscreen.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Right,
            Source = fullscreen
        });
        await FilterFixture.WaitUntilAsync(() =>
            ImageSessionService.PathComparer.Equals(fullscreen.DisplayedPath, alpha3));

        Assert.Equal(alpha3, fullscreen.DisplayedPath);
        fixture.Window.CloseFullscreen(syncSelection: false);
        await FilterFixture.WaitUntilAsync(() => fixture.Window.FullscreenWindow is null);
    }

    [AvaloniaFact]
    public async Task PendingFilterDeferredDuringGuardAppliesOnResumeBrowsing()
    {
        using var fixture = new FilterFixture();
        fixture.WriteSample("alpha.png");
        string betaFtif = fixture.WriteSample("beta.ftif");
        await fixture.OpenAsync();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        keywordBox.Text = "beta";
        Pump();
        Assert.True(fixture.Window.HasPendingFilterDebounceForTest);

        using (var guard = fixture.Window.BeginInteractionGuard())
        {
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal(string.Empty, fixture.Window.AppliedFilter.Keyword);
            Assert.Equal("beta", fixture.Window.PendingFilterForTest?.Keyword);
            Assert.Equal(2, fixture.Window.PublishedListingForTest.Files.Count);

            fixture.Window.SuspendBrowsing();
            Pump();
            Assert.True(fixture.Window.IsSuspendedForTest);

            guard.Dispose();
            Pump();
            // Releasing the guard while suspended must keep the pending filter intact.
            Assert.Equal(string.Empty, fixture.Window.AppliedFilter.Keyword);
            Assert.Equal("beta", fixture.Window.PendingFilterForTest?.Keyword);
        }

        fixture.Window.ResumeBrowsing();
        await fixture.WaitIdleAsync();
        Pump();

        Assert.Equal("beta", fixture.Window.AppliedFilter.Keyword);
        Assert.Null(fixture.Window.PendingFilterForTest);
        Assert.Equal([betaFtif], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());

        // If an interaction guard is still held when resuming, keep deferring until the last guard releases.
        keywordBox.Text = "alpha";
        Pump();
        using (fixture.Window.BeginInteractionGuard())
        {
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal("alpha", fixture.Window.PendingFilterForTest?.Keyword);

            fixture.Window.SuspendBrowsing();
            fixture.Window.ResumeBrowsing();
            Pump();

            Assert.Equal("beta", fixture.Window.AppliedFilter.Keyword);
            Assert.Equal("alpha", fixture.Window.PendingFilterForTest?.Keyword);
        }

        await fixture.WaitIdleAsync();
        Pump();
        Assert.Equal("alpha", fixture.Window.AppliedFilter.Keyword);
        Assert.Null(fixture.Window.PendingFilterForTest);
    }

    [AvaloniaFact]
    public async Task DeleteFollowSelectionUsesPendingFilterInsteadOfStaleSuccessor()
    {
        using var fixture = new FilterFixture();
        string aPng = fixture.WriteSample("a.png");
        string bPng = fixture.WriteSample("b.png");
        string cMatch = fixture.WriteSample("c-match.png");
        await fixture.OpenAsync();

        fixture.Window.SelectTile(aPng);
        Pump();
        Assert.Equal(aPng, fixture.Window.PublishedSelectedPath);

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        keywordBox.Text = "match";
        Pump();
        Assert.True(fixture.Window.HasPendingFilterDebounceForTest);

        fixture.Window.Recycler = new CallbackDeletingRecycler(() =>
        {
            // Debounce expires while DeleteEntryAsync holds its interaction guard.
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal("match", fixture.Window.PendingFilterForTest?.Keyword);
            Assert.Equal(string.Empty, fixture.Window.AppliedFilter.Keyword);
        });

        await fixture.Window.DeleteEntryAsync(aPng);
        await fixture.WaitIdleAsync();
        Pump();

        Assert.Equal("match", fixture.Window.AppliedFilter.Keyword);
        Assert.Null(fixture.Window.PendingFilterForTest);
        Assert.Equal([cMatch], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
        Assert.Equal(cMatch, fixture.Window.PublishedSelectedPath);
        Assert.NotEqual(bPng, fixture.Window.SelectedPath);
    }

    [AvaloniaFact]
    public async Task DeleteFollowSelectionWithOuterGuardComputesFilteredIndex()
    {
        using var fixture = new FilterFixture();
        string m1 = fixture.WriteSample("1-match.png");
        fixture.WriteSample("2-other.png");
        string x2 = fixture.WriteSample("3-other.png");
        string m2 = fixture.WriteSample("4-match.png");
        string m3 = fixture.WriteSample("5-match.png");
        await fixture.OpenAsync();

        fixture.Window.Recycler = new DeletingRecycler();
        fixture.Window.SelectTile(x2);
        Pump();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        using (fixture.Window.BeginInteractionGuard())
        {
            keywordBox.Text = "match";
            Pump();
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal("match", fixture.Window.PendingFilterForTest?.Keyword);

            await fixture.Window.DeleteEntryAsync(x2);
            await fixture.WaitIdleAsync();
            Pump();

            // Still guarded: pending filter has not flushed and selection must not jump to a soon-hidden item.
            Assert.Equal("match", fixture.Window.PendingFilterForTest?.Keyword);
            Assert.Equal(string.Empty, fixture.Window.AppliedFilter.Keyword);
        }

        Pump();
        Assert.Equal("match", fixture.Window.AppliedFilter.Keyword);
        Assert.Null(fixture.Window.PendingFilterForTest);
        Assert.Equal([m1, m2, m3], fixture.Window.PublishedListingForTest.Files.Select(file => file.Path).ToArray());
        Assert.Equal(m2, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task DeleteFollowSelectionWhenSwitchingFromOldFilterToNewFilterSelectsNextNewItem()
    {
        using var fixture = new FilterFixture();
        string firstNew = fixture.WriteSample("1-new.png");
        string deletedOld = fixture.WriteSample("2-old.png");
        string nextNew = fixture.WriteSample("3-new.png");
        await fixture.OpenAsync();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        keywordBox.Text = "old";
        Pump();
        fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
        Pump();
        Assert.Equal("old", fixture.Window.AppliedFilter.Keyword);

        fixture.Window.Recycler = new DeletingRecycler();
        fixture.Window.SelectTile(deletedOld);
        Pump();

        using (fixture.Window.BeginInteractionGuard())
        {
            keywordBox.Text = "new";
            Pump();
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal("new", fixture.Window.PendingFilterForTest?.Keyword);

            await fixture.Window.DeleteEntryAsync(deletedOld);
            await fixture.WaitIdleAsync();
            Pump();
        }

        Pump();
        Assert.Equal("new", fixture.Window.AppliedFilter.Keyword);
        Assert.Equal([firstNew, nextNew], fixture.Window.PublishedListingForTest.Files.Select(f => f.Path).ToArray());
        Assert.Equal(nextNew, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task DeleteFollowSelectionWhenClearingFilterSelectsNextItemInFullList()
    {
        using var fixture = new FilterFixture();
        string firstNew = fixture.WriteSample("1-new.png");
        string deletedOld = fixture.WriteSample("2-old.png");
        string nextNew = fixture.WriteSample("3-new.png");
        await fixture.OpenAsync();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        keywordBox.Text = "old";
        Pump();
        fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
        Pump();
        Assert.Equal("old", fixture.Window.AppliedFilter.Keyword);

        fixture.Window.Recycler = new DeletingRecycler();
        fixture.Window.SelectTile(deletedOld);
        Pump();

        using (fixture.Window.BeginInteractionGuard())
        {
            keywordBox.Text = string.Empty;
            Pump();
            fixture.Clock.Advance(BrowserWindow.FilterDebounceDelay);
            Pump();
            Assert.Equal(string.Empty, fixture.Window.PendingFilterForTest?.Keyword);

            await fixture.Window.DeleteEntryAsync(deletedOld);
            await fixture.WaitIdleAsync();
            Pump();
        }

        Pump();
        Assert.False(fixture.Window.AppliedFilter.IsActive);
        Assert.Equal([firstNew, nextNew], fixture.Window.PublishedListingForTest.Files.Select(f => f.Path).ToArray());
        Assert.Equal(nextNew, fixture.Window.PublishedSelectedPath);
    }

    [AvaloniaFact]
    public async Task CtrlFFocusesAndSelectsFilterKeywordAndDownMovesToVisibleResultWithoutOpening()
    {
        using var fixture = new FilterFixture();
        string alphaPng = fixture.WriteSample("alpha.png");
        string betaPng = fixture.WriteSample("beta.png");
        fixture.WriteSample("gamma.png");
        await fixture.OpenAsync();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        var resultCount = fixture.Window.FindControl<TextBlock>("FilterResultCount")!;
        int openedCount = 0;
        fixture.Window.EditRequested = (_, _) =>
        {
            openedCount++;
            return Task.CompletedTask;
        };

        keywordBox.Text = "alpha";
        Pump();
        list.Focus();
        Pump();

        fixture.Window.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.F,
            KeyModifiers = KeyModifiers.Control,
            Source = list
        });
        Pump();
        Assert.Same(keywordBox, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Equal("alpha", keywordBox.SelectedText);

        int readsBefore = fixture.ReadCount;
        keywordBox.Text = "beta";
        Pump();
        Assert.True(fixture.Window.HasUncommittedFilter);

        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();

        Assert.Equal(readsBefore, fixture.ReadCount);
        Assert.Equal(0, openedCount);
        Assert.Equal("beta", fixture.Window.AppliedFilter.Keyword);
        Assert.Equal(betaPng, fixture.Window.PublishedSelectedPath);
        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.True(resultCount.IsVisible);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, HeBrowserFilterResultCountFormat, 1), resultCount.Text);
        Assert.DoesNotContain(alphaPng, fixture.Window.PublishedListingForTest.Files.Select(file => file.Path));
    }

    [AvaloniaFact]
    public async Task FilterKeywordDownInDetailsAndEmptyResultKeepExpectedFocusAndZeroAnnouncement()
    {
        using var fixture = new FilterFixture();
        string firstPng = fixture.WriteSample("first.png");
        string secondPng = fixture.WriteSample("second.png");
        await fixture.OpenAsync();

        fixture.Window.DisplayOptions = fixture.Window.DisplayOptions with { View = BrowserViewMode.Details };
        Pump();

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        var resultCount = fixture.Window.FindControl<TextBlock>("FilterResultCount")!;

        fixture.Window.SelectTile(secondPng);
        Pump();
        keywordBox.Focus();
        keywordBox.Text = "png";
        Pump();

        // 有可见选中项时，按 ↓ 保留当前选中项而非重置为首项。
        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();
        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Equal(secondPng, fixture.Window.PublishedSelectedPath);
        Assert.Contains(firstPng, fixture.Window.PublishedListingForTest.Files.Select(file => file.Path));

        // 空结果时保留输入焦点并播报零项。
        keywordBox.Focus();
        keywordBox.Text = "nomatch";
        Pump();
        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();
        Assert.Same(keywordBox, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Empty(fixture.Window.PublishedListingForTest.Files);
        Assert.True(resultCount.IsVisible);
        Assert.Equal(Strings.He_Browser_FilterResultZero, resultCount.Text);
    }

    [AvaloniaFact]
    public async Task FilterDownFocusesThumbnailResultWithVisibleFocusRingAndKeepsKeyboardNavigation()
    {
        using var fixture = new FilterFixture();
        string first = fixture.WriteSample("alpha-1.png");
        string second = fixture.WriteSample("alpha-2.png");
        fixture.WriteSample("other.png");
        await fixture.OpenAsync();
        fixture.Window.Activate();
        Pump();

        int openedCount = 0;
        fixture.Window.EditRequested = (_, _) =>
        {
            openedCount++;
            return Task.CompletedTask;
        };

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        Assert.True(fixture.Window.TryFindResource("ThumbnailFocusRing", fixture.Window.ActualThemeVariant, out var ringResource));
        var expectedRing = Assert.IsType<BoxShadows>(ringResource);

        keywordBox.Focus();
        keywordBox.Text = "alpha";
        Pump();
        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();

        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Contains(":focus-visible", list.Classes);
        Assert.Equal(first, fixture.Window.PublishedSelectedPath);
        Assert.Equal(0, openedCount);

        var firstTile = Assert.Single(list.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>(),
            tile => AutomationProperties.GetName(tile) == Path.GetFileName(first));
        var secondTile = Assert.Single(list.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>(),
            tile => AutomationProperties.GetName(tile) == Path.GetFileName(second));
        Assert.Equal(expectedRing, firstTile.BoxShadow);
        Assert.NotEqual(expectedRing, secondTile.BoxShadow);

        // 网格内继续按方向键移动选择时，焦点环跟随新选中项且不跳回筛选框或误开图。
        list.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Right,
            KeyModifiers = KeyModifiers.None,
            Source = list
        });
        Pump();

        Assert.Equal(second, fixture.Window.PublishedSelectedPath);
        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Contains(":focus-visible", list.Classes);
        Assert.Equal(expectedRing, secondTile.BoxShadow);
        Assert.NotEqual(expectedRing, firstTile.BoxShadow);
        Assert.Equal(0, openedCount);
    }

    [AvaloniaFact]
    public async Task FilterDownInDetailsViewShowsVisibleFocusRingAndKeepsKeyboardNavigation()
    {
        using var fixture = new FilterFixture();
        string first = fixture.WriteSample("alpha-1.png");
        string second = fixture.WriteSample("alpha-2.png");
        fixture.WriteSample("other.png");
        await fixture.OpenAsync();
        fixture.Window.DisplayOptions = fixture.Window.DisplayOptions with { View = BrowserViewMode.Details };
        fixture.Window.Activate();
        Pump();

        int openedCount = 0;
        fixture.Window.EditRequested = (_, _) =>
        {
            openedCount++;
            return Task.CompletedTask;
        };

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;

        keywordBox.Focus();
        keywordBox.Text = "alpha";
        Pump();
        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();

        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Contains(":focus-visible", list.Classes);
        Assert.Equal(first, fixture.Window.PublishedSelectedPath);
        Assert.Equal(0, openedCount);

        var firstRow = Assert.Single(list.GetVisualDescendants().OfType<BrowserWindowDetailsRow>(),
            row => AutomationProperties.GetName(row) == Path.GetFileName(first));
        var secondRow = Assert.Single(list.GetVisualDescendants().OfType<BrowserWindowDetailsRow>(),
            row => AutomationProperties.GetName(row) == Path.GetFileName(second));
        Assert.NotEqual(default(BoxShadows), firstRow.BoxShadow);
        Assert.Equal(default(BoxShadows), secondRow.BoxShadow);

        list.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Down,
            KeyModifiers = KeyModifiers.None,
            Source = list
        });
        Pump();

        Assert.Equal(second, fixture.Window.PublishedSelectedPath);
        Assert.Same(list, fixture.Window.FocusManager?.GetFocusedElement());
        Assert.Contains(":focus-visible", list.Classes);
        Assert.NotEqual(default(BoxShadows), secondRow.BoxShadow);
        Assert.Equal(default(BoxShadows), firstRow.BoxShadow);
        Assert.Equal(0, openedCount);
    }

    [AvaloniaFact]
    public async Task EnterAndImeDoNotOpenFilesWhileFilterUncommittedOrComposing()
    {
        using var fixture = new FilterFixture();
        string alphaPng = fixture.WriteSample("alpha.png");
        fixture.WriteSample("beta.png");
        await fixture.OpenAsync();

        int openedCount = 0;
        fixture.Window.EditRequested = (_, _) =>
        {
            openedCount++;
            return Task.CompletedTask;
        };

        var keywordBox = fixture.Window.FindControl<TextBox>("FilterKeywordBox")!;
        var list = fixture.Window.FindControl<ListBox>("ThumbnailRows")!;
        fixture.Window.SelectTile(alphaPng);
        Pump();

        // 在筛选框按 Enter 只提交筛选，不打开文件。
        keywordBox.Focus();
        keywordBox.Text = "beta";
        Pump();
        keywordBox.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            KeyModifiers = KeyModifiers.None,
            Source = keywordBox
        });
        Pump();
        Assert.Equal(0, openedCount);
        Assert.Equal("beta", fixture.Window.AppliedFilter.Keyword);

        // 筛选防抖尚未提交时，在列表按 Enter 不误开旧文件。
        keywordBox.Text = "alpha";
        Pump();
        Assert.True(fixture.Window.HasUncommittedFilter);
        list.Focus();
        list.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Enter,
            KeyModifiers = KeyModifiers.None,
            Source = list
        });
        Pump();
        Assert.Equal(0, openedCount);

        // 输入法组合态（PreeditText）下，按 ↓ 和 Enter 均不移动焦点也不提交筛选或开图。
        keywordBox.Focus();
        keywordBox.Text = "be";
        Pump();
        var presenter = Assert.Single(keywordBox.GetVisualDescendants().OfType<TextPresenter>());
        presenter.PreeditText = "ta";
        Pump();
        try
        {
            keywordBox.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Down,
                KeyModifiers = KeyModifiers.None,
                Source = keywordBox
            });
            keywordBox.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.None,
                Source = keywordBox
            });
            keywordBox.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.ImeProcessed,
                KeyModifiers = KeyModifiers.None,
                Source = keywordBox
            });
            Pump();
            Assert.Same(keywordBox, fixture.Window.FocusManager?.GetFocusedElement());
            Assert.Equal(0, openedCount);
            // "alpha" 在前一步刻意未提交，最后已提交的筛选词仍是 "beta"；IME 期间的输入与按键不得提前提交 "be"。
            Assert.Equal("beta", fixture.Window.AppliedFilter.Keyword);
            Assert.Equal("be", fixture.Window.RequestedFilter.Keyword);
            Assert.True(fixture.Window.HasUncommittedFilter);
        }
        finally
        {
            presenter.PreeditText = null;
        }
    }

    [AvaloniaFact]
    public async Task NarrowToolbarShowsDiscoverableEntryAndCurrentFolderAndEmptyStateHidesWatermark()
    {
        using var fixture = new FilterFixture();
        await fixture.OpenAsync();

        var watermark = fixture.Window.FindControl<Image>("BrowserWatermark")!;
        var folderMessage = fixture.Window.FindControl<TextBlock>("FolderMessage")!;
        var chooseButton = fixture.Window.FindControl<Button>("FolderChooseButton")!;
        var toggle = fixture.Window.FindControl<Button>("DirectoryToggle")!;
        var toggleLabel = fixture.Window.FindControl<TextBlock>("DirectoryToggleLabel")!;
        var currentFolder = fixture.Window.FindControl<MiddleEllipsisText>("NarrowCurrentFolder")!;

        // 空文件夹时显示可点击的选择入口并隐藏水印。
        Assert.True(folderMessage.IsVisible);
        Assert.True(chooseButton.IsVisible);
        Assert.Equal(Strings.He_Browser_ChooseFolder, chooseButton.Content);
        Assert.False(watermark.IsVisible);

        // 窄窗显示带文字的「目录与预览」入口与当前文件夹路径。
        fixture.Window.Width = 820;
        Pump();
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.Equal(Strings.Browser_DirectoryAndPreview, toggleLabel.Text);
        Assert.Equal(fixture.Dir, currentFolder.Text);
        Assert.Equal(fixture.Dir, ToolTip.GetTip(currentFolder));
    }

    [AvaloniaFact]
    public async Task PreviewZoomBarHidesWithoutImageUsesSingleRowAt208AndFits16By9()
    {
        using var fixture = new FilterFixture();
        string shot = Path.Combine(fixture.Dir, "shot-16x9.png");
        using (var bitmap = new SKBitmap(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Opaque))
        {
            bitmap.Erase(SKColors.SteelBlue);
            // 在四角绘制标记，便于与真实画布尺寸核对。
            using var canvas = new SKCanvas(bitmap);
            using var cornerPaint = new SKPaint { Color = SKColors.OrangeRed };
            canvas.DrawRect(0, 0, 16, 16, cornerPaint);
            canvas.DrawRect(1904, 0, 16, 16, cornerPaint);
            canvas.DrawRect(0, 1064, 16, 16, cornerPaint);
            canvas.DrawRect(1904, 1064, 16, 16, cornerPaint);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(shot, data.ToArray());
        }

        await fixture.OpenAsync();
        var zoomBar = fixture.Window.FindControl<Border>("PreviewZoomBar")!;
        var zoomControls = fixture.Window.FindControl<StackPanel>("PreviewZoomControls")!;
        var zoomLabel = fixture.Window.FindControl<TextBlock>("ZoomLabel")!;
        var fitButton = fixture.Window.FindControl<RadioButton>("PreviewFit")!;
        var actualButton = fixture.Window.FindControl<RadioButton>("PreviewActual")!;
        var zoomInButton = zoomControls.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(AutomationProperties.GetName(button), Strings.Browser_ZoomIn));
        var previewStage = fixture.Window.FindControl<Border>("PreviewStage")!;
        var previewImage = fixture.Window.FindControl<Image>("PreviewImage")!;
        var directoryColumn = fixture.Window.FindControl<Grid>("BrowserBody")!.ColumnDefinitions[0];

        // 无图时隐藏缩放条以节省空间，D167 默认预览高度预算保持不变。
        Assert.False(zoomBar.IsVisible);
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, fixture.Window.DisplayOptions.PreviewHeight);

        // 载入 16:9 截图后，默认 208 宽左栏下缩放条保持单行紧凑且真实画面四角均完整落入舞台、无拉伸无裁切。
        fixture.Window.SelectTile(shot);
        await FilterFixture.WaitUntilAsync(() => previewImage.Source is not null && zoomBar.IsVisible);
        fixture.Window.UpdateLayout();
        Pump();

        Assert.True(zoomBar.IsVisible);
        Assert.Equal(Orientation.Horizontal, zoomControls.Orientation);
        Assert.True(zoomBar.Bounds.Height <= 34);
        Assert.True(fitButton.IsChecked);
        Assert.False(actualButton.IsChecked);

        (Point TopLeft, Point TopRight, Point BottomLeft, Point BottomRight) Corners() => (
            previewImage.TranslatePoint(new Point(0, 0), previewStage)!.Value,
            previewImage.TranslatePoint(new Point(previewImage.Width, 0), previewStage)!.Value,
            previewImage.TranslatePoint(new Point(0, previewImage.Height), previewStage)!.Value,
            previewImage.TranslatePoint(new Point(previewImage.Width, previewImage.Height), previewStage)!.Value);

        void AssertAllCornersInsideStage()
        {
            var (tl, tr, bl, br) = Corners();
            double stageW = previewStage.Bounds.Width;
            double stageH = previewStage.Bounds.Height;
            foreach (var pt in new[] { tl, tr, bl, br })
            {
                Assert.InRange(pt.X, -0.5, stageW + 0.5);
                Assert.InRange(pt.Y, -0.5, stageH + 0.5);
            }
            double w = tr.X - tl.X;
            double h = bl.Y - tl.Y;
            Assert.True(w > 0 && h > 0);
            Assert.InRange(w / h, 16.0 / 9.0 - 0.02, 16.0 / 9.0 + 0.02);
        }

        AssertAllCornersInsideStage();
        double fitScale = (Corners().TopRight.X - Corners().TopLeft.X) / 1920.0;
        Assert.Equal($"{fitScale * fixture.Window.RenderScaling:0%}", zoomLabel.Text);

        // 切至 360 宽左栏时，D167 268 高度预算下 16:9 画面仍完整显示四角且基本铺满栏宽。
        directoryColumn.Width = new GridLength(360);
        fixture.Window.UpdateLayout();
        Pump();
        AssertAllCornersInsideStage();
        Assert.True(Corners().TopRight.X - Corners().TopLeft.X >= 359);

        // 100% 实际大小保持原图坐标尺寸与 16:9 比例，放大进入自定义缩放模式。
        actualButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Window.UpdateLayout();
        Pump();
        Assert.True(actualButton.IsChecked);
        Assert.False(fitButton.IsChecked);
        Assert.Equal("100%", zoomLabel.Text);
        var actualCorners = Corners();
        double actualW = actualCorners.TopRight.X - actualCorners.TopLeft.X;
        double actualH = actualCorners.BottomLeft.Y - actualCorners.TopLeft.Y;
        Assert.InRange(actualW, 1920.0 / fixture.Window.RenderScaling - 1, 1920.0 / fixture.Window.RenderScaling + 1);
        Assert.InRange(actualH, 1080.0 / fixture.Window.RenderScaling - 1, 1080.0 / fixture.Window.RenderScaling + 1);

        zoomInButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fixture.Window.UpdateLayout();
        Pump();
        Assert.False(actualButton.IsChecked);
        Assert.False(fitButton.IsChecked);
        Assert.True(Corners().TopRight.X - Corners().TopLeft.X > actualW * 1.15);

        // 手调预览高度后，无图隐藏缩放条再切回有图，手调高度保持不变。
        fixture.Window.DisplayOptions = fixture.Window.DisplayOptions with { PreviewHeight = 320 };
        Pump();
        Assert.Equal(320, fixture.Window.DisplayOptions.PreviewHeight);

        fixture.Window.SetFilterForTest(new BrowserFilter("nomatch", BrowserFilterKind.All));
        await FilterFixture.WaitUntilAsync(() => previewImage.Source is null && !zoomBar.IsVisible);
        Assert.Equal(320, fixture.Window.DisplayOptions.PreviewHeight);

        fixture.Window.ClearFilter();
        fixture.Window.SelectTile(shot);
        await FilterFixture.WaitUntilAsync(() => previewImage.Source is not null && zoomBar.IsVisible);
        Assert.Equal(320, fixture.Window.DisplayOptions.PreviewHeight);
    }

    private static void Pump() => Dispatcher.UIThread.RunJobs();

    private sealed class RecordingRecycler : IFileRecycler
    {
        public List<string> DeletedPaths { get; } = [];

        public FileDeleteResult SendToRecycleBin(string path)
        {
            DeletedPaths.Add(path);
            return new FileDeleteResult(FileDeleteOutcome.Recycled);
        }
    }

    private sealed class DeletingRecycler : IFileRecycler
    {
        public FileDeleteResult SendToRecycleBin(string path)
        {
            File.Delete(path);
            return new FileDeleteResult(FileDeleteOutcome.Recycled);
        }
    }

    private sealed class CallbackDeletingRecycler(Action onDelete) : IFileRecycler
    {
        public FileDeleteResult SendToRecycleBin(string path)
        {
            onDelete();
            File.Delete(path);
            return new FileDeleteResult(FileDeleteOutcome.Recycled);
        }
    }

    private sealed class FakeDirectoryWatcher : IBrowserDirectoryWatcher
    {
        private readonly Lock _gate = new();
        private readonly List<Subscription> _subscriptions = [];

        public IDisposable Watch(string directory, Action<BrowserDirectoryChange> onChange, Action<Exception> onError)
        {
            var sub = new Subscription(this, directory, onChange, onError);
            lock (_gate)
            {
                _subscriptions.Add(sub);
            }

            return sub;
        }

        public void Emit(string directory, BrowserDirectoryChange change)
        {
            List<Subscription> targets;
            lock (_gate)
            {
                targets = _subscriptions.Where(s => !s.Disposed && ImageSessionService.SamePath(s.Directory, directory)).ToList();
            }

            foreach (var sub in targets)
            {
                sub.OnChange(change);
            }
        }

        private sealed class Subscription(
            FakeDirectoryWatcher owner,
            string directory,
            Action<BrowserDirectoryChange> onChange,
            Action<Exception> onError) : IDisposable
        {
            public string Directory { get; } = directory;
            public Action<BrowserDirectoryChange> OnChange { get; } = onChange;
            public Action<Exception> OnError { get; } = onError;
            public bool Disposed { get; private set; }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                }
            }
        }
    }

    private sealed class FilterFixture : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), $"lv6-filter-{Guid.NewGuid():N}");
        public ImageSessionService Session { get; } = new();
        public FakeDirectoryWatcher Watcher { get; } = new();
        public BrowserDirectoryWatcherTests.ManualTimeProvider Clock { get; } = new();
        public BrowserWindow Window { get; }
        public int ReadCount { get; private set; }

        public FilterFixture()
        {
            Directory.CreateDirectory(Dir);
            Window = new BrowserWindow(Session, null, null, Watcher, Clock)
            {
                Width = 1000,
                Height = 640
            };
            Window.FolderReadStartedForTest += (_, _) => ReadCount++;
            Window.Show();
            Pump();
        }

        public string WriteSample(string name)
        {
            string path = Path.Combine(Dir, name);
            WritePng(path);
            return path;
        }

        private static void WritePng(string path)
        {
            using var bitmap = new SKBitmap(16, 16, SKColorType.Bgra8888, SKAlphaType.Opaque);
            bitmap.Erase(SKColors.SteelBlue);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(path, data.ToArray());
        }

        public async Task OpenAsync()
        {
            Assert.True(await Window.OpenFolderAsync(Dir));
            await WaitUntilAsync(() => !Window.HasActiveFolderRead && Window.ActiveWatchIdForTest != 0);
            await WaitIdleAsync();
            Pump();
        }

        public async Task WaitIdleAsync()
        {
            for (int i = 0; i < 40; i++)
            {
                Pump();
                if (!Window.HasActiveFolderRead && !Window.HasAnyPendingTreeReloadForTest)
                    return;
                await Task.Delay(10);
            }

            Assert.Fail("Timed out waiting for browser window to become idle.");
        }

        public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Pump();
                if (condition())
                    return;
                await Task.Delay(10);
            }

            Pump();
            Assert.True(condition(), "Timed out waiting for condition.");
        }

        public void Dispose()
        {
            Window.Close();
            if (Directory.Exists(Dir))
            {
                try
                {
                    Directory.Delete(Dir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
