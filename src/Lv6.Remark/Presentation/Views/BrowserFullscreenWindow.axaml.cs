using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;

namespace Lv6.Remark.Presentation.Views;

/// <summary>浏览模式全屏查看窗口：只读查看同格式图像、左右切换、到头确认、长按 2 倍局部放大。</summary>
internal sealed partial class BrowserFullscreenWindow : Window
{
    internal static readonly TimeSpan BubbleDuration = TimeSpan.FromSeconds(2);
    private static readonly CompositeFormat PreviewFailedFormat = CompositeFormat.Parse(Strings.Browser_PreviewFailed);
    private static readonly CompositeFormat FullscreenIndexPrefixFormat = CompositeFormat.Parse(Strings.Review_FullscreenIndex);

    private readonly ThumbnailCache _previews;
    private readonly long _generation;
    private readonly IReadOnlyList<string> _paths;

    private int _currentIndex;
    private string _displayedPath = string.Empty;
    private IDisposable? _currentBitmapOwner;
    private CancellationTokenSource? _loadRequest;
    private CancellationTokenSource? _boundaryPrompt;
    private int _loadVersion;
    private bool _isLoading;
    private bool _promptingBoundary;
    private bool _closed;

    internal BrowserFullscreenWindow(
        ThumbnailCache previews,
        long generation,
        IReadOnlyList<string> paths,
        int initialIndex,
        (BitmapLease Lease, ThumbnailKey Key)? initial,
        Func<TimeSpan, CancellationToken, Task>? longPressDelay = null,
        Func<TimeSpan, CancellationToken, Task>? bubbleDelay = null)
    {
        _previews = previews;
        _generation = generation;
        _paths = paths;
        _currentIndex = Math.Clamp(initialIndex, 0, Math.Max(0, paths.Count - 1));

        InitializeComponent();
        Title = ProductInfo.WindowTitle(Strings.Browser_Fullscreen);

        BubbleService = bubbleDelay is null ? new ToastService() : new ToastService(bubbleDelay);
        FullscreenToastHost.Service = BubbleService;
        if (longPressDelay is not null)
            FullscreenCanvas.Delay = longPressDelay;

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel);
        ScalingChanged += OnWindowScalingChanged;
        Deactivated += OnWindowDeactivated;
        AttachMonitorFit();

        if (initial is { } shared)
        {
            SetDisplayedImage(CurrentPath, shared.Lease);
            ShowCurrentBubble();
            // 浏览窗传来的可能是分级预览的某一档：先原样显示作占位，再按原尺寸钥匙解码一次，全屏始终保真。
            if (!shared.Lease.IsFullResolution)
                _ = UpgradeToFullResolutionAsync(shared.Key);
        }
        else if (_paths.Count > 0)
        {
            _ = LoadIndexAsync(_currentIndex);
        }
    }

    internal BrowserFullscreenCanvas Canvas => FullscreenCanvas;
    internal Button ExitButton => ExitFullscreenButton;
    internal ToastHost BubbleHost => FullscreenToastHost;
    internal ToastService BubbleService { get; }
    internal string CurrentPath => _currentIndex >= 0 && _currentIndex < _paths.Count ? _paths[_currentIndex] : string.Empty;
    internal string DisplayedPath => _displayedPath;
    internal int CurrentIndex => _currentIndex;
    internal int TotalCount => _paths.Count;
    internal bool IsLoading => _isLoading;
    internal int ActiveOwnedBitmapCount => _currentBitmapOwner is null ? 0 : 1;
    internal string? StatusMessage => FullscreenMessage.IsVisible ? FullscreenMessage.Text : null;
    internal string? NoticeMessage => FullscreenNotice.IsVisible ? FullscreenNotice.Text : null;
    internal IReadOnlyList<string> NavigationPaths => _paths;
    internal bool SyncSelectionOnClose { get; private set; } = true;

    internal void RequestClose(bool syncSelection)
    {
        if (_closed)
            return;

        SyncSelectionOnClose = syncSelection;
        CancelPendingOperations();
        Close();
    }

    internal void HandleDeactivated() => FullscreenCanvas.CancelZoom();

    protected override void OnClosed(EventArgs e)
    {
        if (!_closed)
        {
            _closed = true;
            ScalingChanged -= OnWindowScalingChanged;
            Deactivated -= OnWindowDeactivated;
            DetachMonitorFit();
            CancelPendingOperations();
            ClearDisplayedImage();
            BubbleService.Dismiss();
        }

        base.OnClosed(e);
    }

    private void OnWindowScalingChanged(object? sender, EventArgs e)
    {
        FullscreenCanvas.RefreshScaling();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        HandleDeactivated();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        RequestClose(syncSelection: true);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_closed || _promptingBoundary)
            return;

        if (e.KeyModifiers != KeyModifiers.None)
            return;

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                RequestClose(syncSelection: true);
                break;
            case Key.F1:
                e.Handled = true;
                ShowCurrentBubble();
                break;
            case Key.Space:
                e.Handled = true;
                FullscreenCanvas.BeginKeyboardZoom();
                break;
            case Key.Left:
                e.Handled = true;
                Step(-1);
                break;
            case Key.Right:
                e.Handled = true;
                Step(1);
                break;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            FullscreenCanvas.CancelZoom();
            e.Handled = true;
        }
    }

    private void Step(int delta)
    {
        if (_paths.Count == 0)
            return;

        FullscreenCanvas.CancelZoom();
        if (_paths.Count == 1)
        {
            // 该格式仅 1 张：不弹窗，仅重新显示当前位置与文件名气泡。
            ShowCurrentBubble();
            return;
        }

        int target = _currentIndex + delta;
        if (target >= 0 && target < _paths.Count)
        {
            _ = LoadIndexAsync(target);
            return;
        }

        _ = ConfirmBoundaryWrapAsync(atStart: target < 0);
    }

    private async Task ConfirmBoundaryWrapAsync(bool atStart)
    {
        if (_promptingBoundary || _closed)
            return;

        _promptingBoundary = true;
        var prompt = new CancellationTokenSource();
        _boundaryPrompt = prompt;
        try
        {
            bool wrap = await SaveChoiceDialog<bool>.ShowAsync(
                this,
                Strings.Browser_FullscreenBoundaryTitle,
                atStart ? Strings.Browser_FullscreenAtFirst : Strings.Browser_FullscreenAtLast,
                [(Strings.Dialog_Yes, true), (Strings.Dialog_No, false)],
                cancel: false,
                prompt.Token,
                DialogTone.Question);

            if (!wrap || _closed || prompt.IsCancellationRequested || _paths.Count <= 1)
                return;

            int wrappedIndex = atStart ? _paths.Count - 1 : 0;
            _ = LoadIndexAsync(wrappedIndex);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_boundaryPrompt, prompt))
                _boundaryPrompt = null;
            prompt.Dispose();
            _promptingBoundary = false;
        }
    }

    private async Task LoadIndexAsync(int targetIndex)
    {
        if (_closed || targetIndex < 0 || targetIndex >= _paths.Count)
            return;

        CancelPendingLoad();
        ClearDisplayedImage();
        FullscreenMessage.IsVisible = false;
        FullscreenMessage.Text = null;

        _currentIndex = targetIndex;
        string path = _paths[targetIndex];
        int version = ++_loadVersion;
        _isLoading = true;

        // 加载中即显示气泡，更新内容并重新计时。
        ShowCurrentBubble();

        var request = new CancellationTokenSource();
        _loadRequest = request;
        BitmapLease? lease = null;
        try
        {
            var key = ThumbnailKey.FromFile(path, BrowserImageDecoder.PreviewTarget);
            lease = await _previews.GetAsync(key, _generation, request.Token);

            if (_closed || version != _loadVersion || request.IsCancellationRequested)
                return;

            if (!key.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);

            SetDisplayedImage(path, lease);
            lease = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            if (!_closed && version == _loadVersion)
            {
                FullscreenMessage.Text = string.Format(CultureInfo.CurrentCulture, PreviewFailedFormat, ex.Message);
                FullscreenMessage.IsVisible = true;
                EditorDiagnostics.Report(EditorDiagnosticLevel.Error, nameof(BrowserFullscreenWindow),
                    () => Strings.Diagnostics_BrowserPreviewFailed,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "failed", path, FailureStage: "fullscreen"), ex);
            }
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_loadRequest, request))
                _loadRequest = null;
            if (version == _loadVersion)
                _isLoading = false;
            request.Dispose();
        }
    }

    // 占位图保留到原尺寸位图到达；翻页、关闭或文件变化都会取消并丢弃晚到的结果，失败时保留占位图并提示。
    private async Task UpgradeToFullResolutionAsync(ThumbnailKey source)
    {
        if (_closed || _currentBitmapOwner is not { } placeholder)
            return;

        string path = CurrentPath;
        int version = ++_loadVersion;
        _isLoading = true;
        var request = new CancellationTokenSource();
        _loadRequest = request;
        BitmapLease? lease = null;
        try
        {
            var key = source with { TargetEdge = BrowserImageDecoder.PreviewTarget };
            lease = await _previews.GetAsync(key, _generation, request.Token);

            if (_closed || version != _loadVersion || request.IsCancellationRequested ||
                !ReferenceEquals(_currentBitmapOwner, placeholder))
                return;

            if (!key.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);

            SetDisplayedImage(path, lease);
            lease = null;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            if (!_closed && version == _loadVersion)
            {
                FullscreenMessage.Text = string.Format(CultureInfo.CurrentCulture, PreviewFailedFormat, ex.Message);
                FullscreenMessage.IsVisible = true;
                EditorDiagnostics.Report(EditorDiagnosticLevel.Error, nameof(BrowserFullscreenWindow),
                    () => Strings.Diagnostics_BrowserPreviewFailed,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "failed", path, FailureStage: "fullscreen-upgrade"), ex);
            }
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_loadRequest, request))
                _loadRequest = null;
            if (version == _loadVersion)
                _isLoading = false;
            request.Dispose();
        }
    }

    private void ShowCurrentBubble()
    {
        if (_closed || _paths.Count == 0)
            return;

        string fileName = Path.GetFileName(CurrentPath);
        BubbleService.Show(new ToastContent
        {
            Text = string.Format(CultureInfo.CurrentCulture, FullscreenIndexPrefixFormat, _currentIndex + 1, _paths.Count),
            InlineEllipsis = fileName,
            Detail = Strings.Review_FullscreenHelp,
            Duration = BubbleDuration,
            Tone = ToastTone.Neutral
        });
    }

    private void SetDisplayedImage(string path, BitmapLease lease)
    {
        ClearDisplayedImage();
        _currentBitmapOwner = lease;
        _displayedPath = path;
        FullscreenMessage.IsVisible = false;
        FullscreenMessage.Text = null;
        SetNotice(lease.Notice);
        FullscreenCanvas.Source = lease.Bitmap;
    }

    private void ClearDisplayedImage()
    {
        FullscreenCanvas.Source = null;
        SetNotice(null);
        var owner = _currentBitmapOwner;
        _currentBitmapOwner = null;
        owner?.Dispose();
    }

    private void SetNotice(string? notice)
    {
        bool visible = !string.IsNullOrWhiteSpace(notice);
        FullscreenNotice.Text = visible ? notice : null;
        FullscreenNotice.IsVisible = visible;
        FullscreenNoticeBanner.IsVisible = visible;
    }

    private void CancelPendingOperations()
    {
        CancelPendingLoad();
        var prompt = _boundaryPrompt;
        _boundaryPrompt = null;
        prompt?.Cancel();
    }

    private void CancelPendingLoad()
    {
        _loadVersion++;
        _isLoading = false;
        var request = _loadRequest;
        _loadRequest = null;
        request?.Cancel();
    }

}
