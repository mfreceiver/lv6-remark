using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

public partial class BrowserWindow
{
    private static readonly CompositeFormat HeBrowserFilterResultCountFormat = CompositeFormat.Parse(Strings.He_Browser_FilterResultCount);

    internal static readonly TimeSpan FilterDebounceDelay = TimeSpan.FromMilliseconds(150);
    private const double FilterBarWrapThreshold = 360;

    private BrowserFilter _appliedFilter = BrowserFilter.Empty;
    private BrowserFilter _requestedFilter = BrowserFilter.Empty;
    private BrowserFilter? _pendingFilter;
    private long _filterVersion;
    private long _displayedFilterVersion;
    private long _filterDebounceSeq;
    private ITimer? _filterDebounceTimer;
    private bool _syncingFilterControls;
    private bool _filterBarWrapped;

    internal BrowserFilter AppliedFilter => _appliedFilter;
    internal BrowserFilter RequestedFilter => _requestedFilter;
    internal BrowserFilter? PendingFilterForTest => _pendingFilter;
    internal long FilterVersionForTest => _filterVersion;
    internal bool HasPendingFilterDebounceForTest => _filterDebounceTimer is not null;

    internal void SetFilterForTest(BrowserFilter filter, bool immediate = true)
    {
        CancelFilterDebounce();
        string keyword = filter.Keyword ?? string.Empty;
        _requestedFilter = new BrowserFilter(keyword, filter.Kind);
        SyncFilterControls(_requestedFilter);

        if (immediate)
        {
            CommitOrDeferFilter(_requestedFilter);
        }
        else
        {
            ScheduleFilterDebounce(_requestedFilter);
        }
    }

    internal void ClearFilter()
    {
        CancelFilterDebounce();
        _requestedFilter = BrowserFilter.Empty;
        SyncFilterControls(BrowserFilter.Empty);
        CommitOrDeferFilter(BrowserFilter.Empty);
    }

    private void SyncFilterControls(BrowserFilter filter)
    {
        _syncingFilterControls = true;
        try
        {
            string keyword = filter.Keyword ?? string.Empty;
            if (!string.Equals(FilterKeywordBox.Text, keyword, StringComparison.Ordinal))
                FilterKeywordBox.Text = keyword;
            FilterClearKeywordButton.IsVisible = keyword.Length > 0;
            FilterAllButton.IsChecked = filter.Kind == BrowserFilterKind.All;
            FilterFtifButton.IsChecked = filter.Kind == BrowserFilterKind.FtifOnly;
            FilterOriginalButton.IsChecked = filter.Kind == BrowserFilterKind.OriginalOnly;
        }
        finally
        {
            _syncingFilterControls = false;
        }
    }

    private void OnFilterKeywordChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingFilterControls || !_ready || _closed)
            return;

        string keyword = FilterKeywordBox.Text ?? string.Empty;
        FilterClearKeywordButton.IsVisible = keyword.Length > 0;
        // TextChanged 可能在同步控件后异步送达，已应用的值无需重新等待防抖。
        if (keyword == _requestedFilter.Keyword)
            return;
        _requestedFilter = new BrowserFilter(keyword, _requestedFilter.Kind);
        ScheduleFilterDebounce(_requestedFilter);
    }

    internal bool HasUncommittedFilter =>
        _filterDebounceTimer is not null ||
        _pendingFilter is not null ||
        !string.Equals(
            (FilterKeywordBox.Text ?? string.Empty).Trim(),
            _appliedFilter.NormalizedKeyword,
            StringComparison.Ordinal);

    private bool IsFilterComposing => IsImeComposing(FilterKeywordBox);

    private bool CanFocusFilterBox() =>
        !_closed && !_suspended && !_draining && IsVisible &&
        _fullscreen is null && _shortcutHelp is null &&
        !OwnedWindows.Any(window => window.IsVisible);

    internal void FocusFilterKeywordBox()
    {
        if (!CanFocusFilterBox() || !FilterBar.IsVisible)
            return;

        FilterKeywordBox.Focus();
        FilterKeywordBox.SelectAll();
    }

    private static bool IsImeComposing(TextBox textBox) =>
        textBox.GetVisualDescendants().OfType<TextPresenter>()
            .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    private static bool IsImeKey(Key key) =>
        key is Key.ImeProcessed or Key.ImeConvert or Key.ImeNonConvert or Key.ImeAccept or Key.ImeModeChange;

    private void OnFilterKeywordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || IsImeKey(e.Key) || IsFilterComposing)
            return;

        if (e.Key == Key.Escape && !string.IsNullOrEmpty(FilterKeywordBox.Text))
        {
            e.Handled = true;
            ClearFilterKeyword();
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            if (CanFocusFilterBox())
            {
                e.Handled = true;
                FilterKeywordBox.SelectAll();
            }
            return;
        }

        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            // 在筛选框按 Enter 只立即应用当前筛选，绝不误开文件。
            e.Handled = true;
            FlushKeywordFilterNow();
            return;
        }

        if (e.Key == Key.Down && e.KeyModifiers == KeyModifiers.None)
        {
            if (!CanFocusFilterBox())
                return;

            e.Handled = true;
            FocusFilterResultsFromKeywordBox();
        }
    }

    private void FlushKeywordFilterNow()
    {
        CancelFilterDebounce();
        var target = new BrowserFilter(FilterKeywordBox.Text ?? string.Empty, _requestedFilter.Kind);
        _requestedFilter = target;
        CommitOrDeferFilter(target);
    }

    private void FocusFilterResultsFromKeywordBox()
    {
        FlushKeywordFilterNow();
        if (IsExternalRefreshDeferred || _suspended || _draining || !_model.Published.IsValid)
            return;

        int count = _model.Published.Files.Count;
        if (count == 0)
        {
            AnnounceFilterResultCount(0);
            FilterKeywordBox.Focus();
            return;
        }

        if (_model.Published.SelectedPath is null)
            SelectTile(_model.Published.Files[0].Path);
        ThumbnailRows.Focus(NavigationMethod.Directional);
        ScrollToSelection();
    }

    private void OnClearFilterKeywordClick(object? sender, RoutedEventArgs e) => ClearFilterKeyword();

    private void ClearFilterKeyword()
    {
        CancelFilterDebounce();
        _requestedFilter = new BrowserFilter(string.Empty, _requestedFilter.Kind);
        SyncFilterControls(_requestedFilter);
        CommitOrDeferFilter(_requestedFilter);
    }

    private void OnFilterKindChecked(object? sender, RoutedEventArgs e)
    {
        if (_syncingFilterControls || !_ready || _closed || sender is not RadioButton { IsChecked: true })
            return;

        BrowserFilterKind kind;
        if (ReferenceEquals(sender, FilterFtifButton))
            kind = BrowserFilterKind.FtifOnly;
        else if (ReferenceEquals(sender, FilterOriginalButton))
            kind = BrowserFilterKind.OriginalOnly;
        else if (ReferenceEquals(sender, FilterAllButton))
            kind = BrowserFilterKind.All;
        else
            return;

        CancelFilterDebounce();
        _requestedFilter = new BrowserFilter(FilterKeywordBox.Text ?? string.Empty, kind);
        CommitOrDeferFilter(_requestedFilter);
    }

    private void OnClearFilterClick(object? sender, RoutedEventArgs e) => ClearFilter();

    private void OnFilterBarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;

        bool wrap = e.NewSize.Width < FilterBarWrapThreshold;
        if (wrap == _filterBarWrapped)
            return;

        _filterBarWrapped = wrap;
        if (wrap)
        {
            Grid.SetRow(FilterKindButtons, 1);
            Grid.SetColumn(FilterKindButtons, 0);
            Grid.SetColumnSpan(FilterKindButtons, 3);
            FilterKindButtons.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            Grid.SetRow(FilterKindButtons, 0);
            Grid.SetColumn(FilterKindButtons, 2);
            Grid.SetColumnSpan(FilterKindButtons, 1);
            FilterKindButtons.Margin = default;
        }
    }

    private void ScheduleFilterDebounce(BrowserFilter target)
    {
        CancelFilterDebounce();
        long seq = _filterDebounceSeq;
        _filterDebounceTimer = _watchTimeProvider.CreateTimer(
            OnFilterDebounceTimer,
            (seq, target),
            FilterDebounceDelay,
            Timeout.InfiniteTimeSpan);
    }

    private void OnFilterDebounceTimer(object? state)
    {
        if (state is not ValueTuple<long, BrowserFilter> payload)
            return;

        if (_closed)
            return;

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || payload.Item1 != _filterDebounceSeq)
                    return;

                DisposeFilterDebounceTimer();
                CommitOrDeferFilter(payload.Item2);
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or TaskCanceledException)
        {
        }
    }

    private void CancelFilterDebounce()
    {
        ++_filterDebounceSeq;
        DisposeFilterDebounceTimer();
    }

    private void DisposeFilterDebounceTimer()
    {
        var timer = _filterDebounceTimer;
        _filterDebounceTimer = null;
        timer?.Dispose();
    }

    private void CommitOrDeferFilter(BrowserFilter filter)
    {
        if (_closed)
            return;

        if (IsExternalRefreshDeferred || _suspended || _draining)
        {
            _pendingFilter = IsSameNormalizedFilter(filter, _appliedFilter) ? null : filter;
            return;
        }

        _pendingFilter = null;
        ApplyFilterNow(filter);
    }

    private void FlushPendingFilter(bool project = true)
    {
        if (_closed || _suspended || _draining || IsExternalRefreshDeferred)
            return;

        if (_pendingFilter is not { } pending)
            return;

        _pendingFilter = null;
        if (project)
            ApplyFilterNow(pending);
        else
            CommitFilterState(pending);
    }

    private void ApplyFilterNow(BrowserFilter filter)
    {
        if (!CommitFilterState(filter))
            return;

        ProjectListing();
    }

    private bool CommitFilterState(BrowserFilter filter)
    {
        if (IsSameNormalizedFilter(filter, _appliedFilter))
            return false;

        _appliedFilter = filter;
        _filterVersion++;
        return true;
    }

    private static bool IsSameNormalizedFilter(BrowserFilter left, BrowserFilter right) =>
        left.Kind == right.Kind &&
        string.Equals(left.NormalizedKeyword, right.NormalizedKeyword, StringComparison.Ordinal);

    private void UpdateEmptyState(int totalCount, int visibleCount)
    {
        if (totalCount == 0)
        {
            SetFolderMessageState(Strings.Browser_FolderEmpty, showChooseAction: true);
            FilterEmptyPanel.IsVisible = false;
        }
        else if (visibleCount == 0)
        {
            FolderMessage.IsVisible = false;
            FolderChooseButton.IsVisible = false;
            FilterEmptyPanel.IsVisible = true;
        }
        else
        {
            FolderMessage.IsVisible = false;
            FolderChooseButton.IsVisible = false;
            FilterEmptyPanel.IsVisible = false;
        }

        UpdateWatermarkVisibility();
    }

    private void UpdateFilterResultAnnouncement()
    {
        if (!_appliedFilter.IsActive || !_model.Published.IsValid)
        {
            FilterResultCount.IsVisible = false;
            FilterResultCount.Text = string.Empty;
            return;
        }

        AnnounceFilterResultCount(_model.Published.Files.Count);
    }

    private void AnnounceFilterResultCount(int count)
    {
        FilterResultCount.Text = count == 0
            ? Strings.He_Browser_FilterResultZero
            : string.Format(System.Globalization.CultureInfo.CurrentCulture, HeBrowserFilterResultCountFormat, count);
        FilterResultCount.IsVisible = true;
    }

    private int CountFinishedVisibleThumbnails()
    {
        if (!_appliedFilter.IsActive)
            return _finishedThumbnails.Count;

        int finished = 0;
        var files = _model.Published.Files;
        for (int i = 0; i < files.Count; i++)
        {
            if (_finishedThumbnails.Contains(files[i].Path))
                finished++;
        }

        return finished;
    }
}
