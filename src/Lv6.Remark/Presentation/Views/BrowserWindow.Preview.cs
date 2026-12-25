using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Lv6.Remark.Localization;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views;

// 73 号提案：预览位于左栏底部，高度由手势与键盘沿 Y 轴调整；设置独占右栏，与预览互不排斥。
public partial class BrowserWindow
{
    private static readonly CompositeFormat BrowserSelectedMetadataFormat = CompositeFormat.Parse(Strings.Browser_SelectedMetadata);
    private static readonly CompositeFormat DiagnosticsThumbnailDecodeFormat = CompositeFormat.Parse(Strings.Diagnostics_ThumbnailDecode);

    private static readonly CompositeFormat FolderImageCountFormat = CompositeFormat.Parse(Strings.Browser_FolderImageCount);
    private static readonly CompositeFormat PreviewSplitterStatusFormat = CompositeFormat.Parse(Strings.Browser_PreviewSplitterStatus);

    private enum PreviewZoomMode { Fit, Actual, Custom }
    private PreviewZoomMode _previewZoomMode;
    private double _previewScale = 1;
    private Vector _pan;
    private Point _dragPoint;
    private bool _preservePreviewZoom;
    // 分级预览（74 号提案阶段四）：当前显示的是哪一档、是否正按更高需求在途升级，以及位图偏小时不再重复尝试的标记。
    private ThumbnailKey? _previewKey;
    private CancellationTokenSource? _previewUpgrade;
    private bool _previewResolutionCapped;

    /// <summary>最近一次预览从发起到首次可见的毫秒数（含读文件头与当前档位解码）。</summary>
    internal double LastPreviewFirstVisibleMs { get; private set; }

    /// <summary>最近一次按更高显示需求升级解码到替换位图的毫秒数。</summary>
    internal double LastPreviewUpgradeMs { get; private set; }

    /// <summary>预览缓存占用峰值的最近一次采样（升级前后与首次可见时采样）。</summary>
    internal long PreviewPeakCacheBytes { get; private set; }

    /// <summary>当前显示位图的长边像素：分级档位之一或原尺寸。</summary>
    internal int DisplayedPreviewLongestEdge =>
        _previewLease is { } lease ? Math.Max(lease.Bitmap.PixelSize.Width, lease.Bitmap.PixelSize.Height) : 0;

    /// <summary>当前显示位图是否已是原尺寸。</summary>
    internal bool DisplayedPreviewIsFullResolution => _previewLease?.IsFullResolution ?? false;

    private string FormatCurrentFolderStatus(PublishedListing published) =>
        published.IsValid && _previewReadFailed is { } failed && failed.Generation == published.Generation
            ? failed.Text
            : string.Format(CultureInfo.CurrentCulture, FolderImageCountFormat, published.Files.Count);

    private async Task LoadPreviewAsync()
    {
        bool preserveZoom = _preservePreviewZoom;
        _preservePreviewZoom = false;
        long started = Stopwatch.GetTimestamp();
        CancelPreview();
        if (_coordinator.HasStalePendingListing || IsBlockingReadPending)
        {
            ClearStaleSelectionDisplay();
            return;
        }

        var published = _model.Published;
        string status = string.Format(CultureInfo.CurrentCulture, FolderImageCountFormat, published.Files.Count);
        SyncFolderCountStatus(published);
        SelectionStatus.Text = null;
        if (!published.IsValid || published.SelectedPath is not { } path)
        {
            PreviewMessage.Text = Strings.Browser_SelectImage;
            return;
        }

        if (_suspended)
            return;

        // 预览是否有效在发起时、读完文件头后与解码后各判一次。折叠或整栏隐藏时只读文件头喂状态栏，不解码任何像素；
        // 展开时先由原图尺寸与当前显示需求选定档位，一次解码就落在正确的钥匙上，放大或舞台变大时再按需升级。
        bool showPreview = IsPreviewEffective;
        PreviewMessage.Text = Strings.Browser_PreviewLoading;
        using var request = new CancellationTokenSource();
        _previewRequest = request;
        BitmapLease? lease = null;
        try
        {
            var version = ThumbnailKey.FromFile(path, BrowserImageDecoder.PreviewTarget);
            string modified = version.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
            SelectionStatus.Text = string.Format(Strings.Browser_SelectedModified, modified);

            var info = await _previewDecoder.ReadMetadataAsync(path, request.Token);
            if (!IsCurrentPreviewRequest(request, published.Generation))
                return;

            if (!version.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);
            SelectionStatus.Text = string.Format(CultureInfo.CurrentCulture, BrowserSelectedMetadataFormat, info.Width, info.Height, modified);
            if (!showPreview || !IsPreviewEffective)
                return;

            if (!preserveZoom && _previewZoomMode == PreviewZoomMode.Custom)
                _previewZoomMode = PreviewZoomMode.Fit;
            // 刚展开时舞台可能尚未排布：先完成一次布局再按显示需求选档，避免按零尺寸选到最低档后立刻再解码一次。
            if (PreviewStage.Bounds.Width <= 0 || PreviewStage.Bounds.Height <= 0)
                PreviewPanel.UpdateLayout();
            int edge = BrowserImageDecoder.ChoosePreviewEdge(RequiredPreviewEdge(info.Width, info.Height),
                Math.Max(info.Width, info.Height));
            var key = version with { TargetEdge = edge };
            lease = await _previews.GetAsync(key, published.Generation, request.Token);
            if (!IsCurrentPreviewRequest(request, published.Generation))
                return;

            if (!key.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);

            // 解码结果的尺寸为准（工程回退到内嵌缩略图时与文件头不同），并据此登记当前路径供升级核对。
            SelectionStatus.Text = string.Format(CultureInfo.CurrentCulture, BrowserSelectedMetadataFormat, lease.Width, lease.Height, modified);
            _previewLease = lease;
            _previewKey = key;
            lease = null;
            PreviewImage.Source = _previewLease.Bitmap;
            PreviewMessage.IsVisible = false;
            PreviewFullscreen.IsVisible = true;
            PreviewFullscreen.IsEnabled = true;
            PreviewNotice.Text = _previewLease.Notice;
            PreviewNotice.IsVisible = _previewLease.Notice is not null;
            PreviewZoomBar.IsVisible = true;
            PreviewZoomControls.IsEnabled = true;
            _pan = default;
            LastPreviewFirstVisibleMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            ReportPreviewTiming("preview-ready", edge);
            UpdatePreviewTransform();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ExtensionMismatchException ex)
        {
            if (ReferenceEquals(_previewRequest, request) && !_closed && !_suspended &&
                !_coordinator.HasStalePendingListing && !IsBlockingReadPending &&
                _model.Published.IsValid && published.Generation == _model.Published.Generation)
            {
                // 扩展名与实际格式不符（D165）：文件本身可读，不是读取失败，不记 Error 诊断，也不能全屏。
                string message = ImportMessageFormats.Format(ImportMessageFormats.PreviewExtensionMismatch,
                    ex.DetectedFormat, ex.ClaimedExtension);
                PreviewMessage.Text = message;
                if (!IsPreviewEffective)
                    SelectionStatus.Text = message;
                PreviewFullscreen.IsVisible = false;
                PreviewFullscreen.IsEnabled = false;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            if (ReferenceEquals(_previewRequest, request) && !_closed && !_suspended &&
                !_coordinator.HasStalePendingListing && !IsBlockingReadPending &&
                _model.Published.IsValid && published.Generation == _model.Published.Generation)
            {
                PreviewMessage.Text = ImportMessageFormats.Format(ImportMessageFormats.PreviewFailed, ex.Message);
                SetPreviewReadFailedStatus(published.Generation, ImportMessageFormats.Format(ImportMessageFormats.ReadFailedStatus, status));
                EditorDiagnostics.Report(EditorDiagnosticLevel.Error, nameof(BrowserWindow),
                    () => Strings.Diagnostics_BrowserPreviewFailed,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "failed", path, FailureStage: "preview"), ex);
            }
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_previewRequest, request))
            {
                _previewRequest = null;
            }
        }
    }

    // 发起、读完文件头、解码完成三处共用的版本核对：仍是同一请求、窗口未关闭未挂起、同一代次。
    private bool IsCurrentPreviewRequest(CancellationTokenSource request, long generation) =>
        ReferenceEquals(_previewRequest, request) && !_closed && !_suspended &&
        _model.Published.IsValid && generation == _model.Published.Generation;

    private void CancelPreview()
    {
        _previewRequest?.Cancel();
        _previewRequest = null;
        _previewReadFailed = null;
        // 在途升级一并取消：切图、折叠或整栏隐藏后，晚到的更高档位不得替换当前显示。
        _previewUpgrade?.Cancel();
        _previewUpgrade = null;
        _previewKey = null;
        _previewResolutionCapped = false;
        PreviewImage.Source = null;
        _previewLease?.Dispose();
        _previewLease = null;
        PreviewMessage.IsVisible = true;
        PreviewFullscreen.IsVisible = false;
        PreviewFullscreen.IsEnabled = false;
        PreviewNotice.Text = null;
        PreviewNotice.IsVisible = false;
        PreviewZoomBar.IsVisible = false;
        PreviewZoomControls.IsEnabled = false;
        ZoomLabel.Text = string.Empty;
    }

    private double _projectedDirectoryWidth = WindowGroupSettings.DefaultDirectoryWidth;

    private ColumnDefinition DirectoryColumn => BrowserBody.ColumnDefinitions[0];

    // 只有列宽偏离上一次程序投影值时，才是用户显式拖动分隔条产生的新宽度；
    // 窄窗临时展开或设置面板造成的临时夹紧不会污染宽窗偏好 _directoryWidth。
    private double CurrentDirectoryWidth
    {
        get
        {
            if (DirectoryPane.IsVisible &&
                DirectoryColumn.Width is { IsAbsolute: true, Value: > 0 } width &&
                double.IsFinite(width.Value))
            {
                if (Math.Abs(width.Value - _projectedDirectoryWidth) > 1e-6)
                    return Math.Clamp(width.Value, WindowGroupSettings.MinDirectoryWidth, DirectoryColumn.MaxWidth);
            }

            return _directoryWidth;
        }
    }

    private void SetDirectoryColumnWidth(double width)
    {
        _projectedDirectoryWidth = width;
        DirectoryColumn.Width = new GridLength(width);
    }

    private void OnBrowserLayoutSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        RefreshBrowserLayout();
    }

    private void RefreshBrowserLayout()
    {
        if (!_ready || _awaitingScaledLayout || !double.IsFinite(RenderScaling) || RenderScaling <= 0 ||
            BrowserBody.Bounds.Width <= 0)
            return;

        Folders.RequestHorizontalReveal();
        // 换屏后设置列先按新比例从原始请求宽重算，横向预算才不会沿用旧比例下的列声明。
        ProjectSettingsColumn(_settingsShown);
        _directoryWidth = CurrentDirectoryWidth;
        var units = new LayoutUnits(RenderScaling, UseLayoutRounding);
        bool narrow = units.Actual(BrowserBody.Bounds.Width) < units.Minimum(960);
        if (narrow == _narrowLayout)
        {
            CompletePreviewScaleHandoff();
            UpdateDirectoryWidthLimit();
            UpdatePreviewHeightLimit();
            return;
        }

        ChangePreviewMode(narrow);

        // 焦点在即将隐藏的整栏里（标题、分隔条或预览内容）时交给窄栏开关；反向交给文件列表。
        bool paneFocus = narrow && DirectoryPane.IsKeyboardFocusWithin;
        bool toolbarFocus = !narrow && NarrowPaneToolbar.IsKeyboardFocusWithin;
        _narrowLayout = narrow;
        _narrowDirectoryExpanded = false;
        NarrowPaneToolbar.IsVisible = narrow;
        UpdatePreviewPane(refreshPreview: true);
        UpdateDirectoryPane();
        if (paneFocus)
            DirectoryToggle.Focus();
        else if (toolbarFocus)
            ThumbnailRows.Focus();
    }

    private const double MinFileWidth = 224;
    private bool _awaitingScaledLayout;

    // 取整开启时统一以物理像素分配两级网格，否则直接使用连续 DIP。
    private readonly record struct LayoutUnits(double Scale, bool Round)
    {
        public double Actual(double width) => Round ? Math.Round(width * Scale) : width;
        public double Minimum(double width) => Round ? Math.Ceiling(Normalize(width * Scale)) : width;
        public double Dip(double width) => Round ? width / Scale : width;
        public double FloorDip(double width) => Math.Floor(Normalize(Dip(width)));

        // 只消除整点附近由换算产生的浮点误差。
        private static double Normalize(double value)
        {
            double nearest = Math.Round(value);
            return Math.Abs(value - nearest) <= 8 * (Math.BitIncrement(value) - value) ? nearest : value;
        }

        public double Occupied(Control control)
        {
            if (control.IsVisible && control.IsArrangeValid && control.Bounds.Width > 0)
                return Actual(control.Bounds.Width);

            // 初次展开先按主题宽度预测，Auto 等实测。
            return double.IsFinite(control.Width) ? Minimum(control.Width) : 0;
        }
    }

    private void OnReservedWidthChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_ready)
            return;
        if (e.WidthChanged)
            UpdateDirectoryWidthLimit();
        if (e.HeightChanged && ReferenceEquals(sender, DirectoryPane))
            UpdatePreviewHeightLimit();
    }

    // 横向预算（73 号提案 §2）：目录列 ≤ 主体 60%，且为文件区 224 与可见设置栏留出位置；预览不再占横向空间。
    private void UpdateDirectoryWidthLimit(bool restore = false)
    {
        if (_awaitingScaledLayout || !double.IsFinite(RenderScaling) || RenderScaling <= 0)
            return;

        var units = new LayoutUnits(RenderScaling, UseLayoutRounding);
        double body = units.Actual(BrowserBody.Bounds.Width);
        if (body <= 0)
            return;

        double files = units.Minimum(MinFileWidth);
        double splitter = units.Occupied(DirectorySplitter);
        // 设置栏的占位取投影后的列声明而不是面板的上一轮边界：列未重新分配时也不会被当作更窄。
        var settingsColumn = (Controls.BrowserSettingsColumn)ContentGrid.ColumnDefinitions[1];
        bool settingsReserving = SettingsPanel.IsVisible || settingsColumn.Width.Value > 0;
        double settings = settingsReserving ? units.Actual(settingsColumn.Width.Value) : 0;

        // 直到收起动画释放列才解除预留。隐藏时上限预测下次展开，但内容占满主体。
        double remaining = body - splitter - files - settings;
        double limit = Math.Clamp(Math.Min(units.FloorDip(3 * body / 5), units.FloorDip(remaining)),
            WindowGroupSettings.MinDirectoryWidth, WindowGroupSettings.MaxDirectoryWidth);
        if (!restore)
            _directoryWidth = CurrentDirectoryWidth;
        if (DirectoryColumn.MaxWidth != limit)
            DirectoryColumn.MaxWidth = limit;
        if (!restore && (!_narrowLayout || _narrowDirectoryExpanded))
        {
            // 74 号设计：窄窗临时展开与设置面板导致的夹紧只夹紧可见列宽，保留宽窗偏好；
            // 普通宽窗调整（设置关闭）沿用 D132 记住夹紧值；显式拖动分隔条由 CurrentDirectoryWidth 识别并更新偏好。
            bool temporaryClamp = _narrowLayout || settingsReserving;
            double desired = Math.Clamp(_directoryWidth, WindowGroupSettings.MinDirectoryWidth, limit);
            if (!temporaryClamp)
                _directoryWidth = desired;
            if (Math.Abs(DirectoryColumn.Width.Value - desired) > 1e-6)
                SetDirectoryColumnWidth(desired);
            else
                _projectedDirectoryWidth = DirectoryColumn.Width.Value;
        }

        double available = DirectoryPane.IsVisible
            ? Math.Max(0, body - units.Actual(DirectoryPane.Bounds.Width) - splitter)
            : double.PositiveInfinity;
        double maximum = units.Dip(available);
        if (ContentGrid.MaxWidth != maximum)
            ContentGrid.MaxWidth = maximum;
        var fileColumn = ContentGrid.ColumnDefinitions[0];
        double fileMinimum = units.Dip(files);
        if (fileColumn.MinWidth != fileMinimum)
            fileColumn.MinWidth = fileMinimum;
    }

    private void OnToggleDirectoryPane(object? sender, RoutedEventArgs e)
    {
        _directoryWidth = CurrentDirectoryWidth;
        _narrowDirectoryExpanded = !_narrowDirectoryExpanded;
        UpdateDirectoryPane();
    }

    private void UpdateDirectoryPane()
    {
        bool expanded = !_narrowLayout || _narrowDirectoryExpanded;
        if (!expanded && DirectoryPane.IsKeyboardFocusWithin)
            DirectoryToggle.Focus();
        DirectoryPane.IsVisible = expanded;
        DirectorySplitter.IsVisible = expanded;
        DirectoryColumn.MinWidth = expanded ? WindowGroupSettings.MinDirectoryWidth : 0;
        UpdateDirectoryWidthLimit(restore: true);
        var settingsColumn = (Controls.BrowserSettingsColumn)ContentGrid.ColumnDefinitions[1];
        bool temporaryClamp = _narrowLayout || SettingsPanel.IsVisible || settingsColumn.Width.Value > 0;
        double desired = Math.Clamp(_directoryWidth, WindowGroupSettings.MinDirectoryWidth, DirectoryColumn.MaxWidth);
        if (expanded && !temporaryClamp)
            _directoryWidth = desired;
        SetDirectoryColumnWidth(expanded ? desired : 0);
        if (expanded)
            Folders.RequestHorizontalReveal();
        string hint = expanded ? Strings.Browser_HideLeftPane : Strings.Browser_ShowLeftPane;
        ToolTip.SetTip(DirectoryToggle, hint);
        AutomationProperties.SetName(DirectoryToggle, hint);
        // 整栏显隐改变预览是否有效：重新加载（折叠时只读文件头喂状态栏）。
        UpdatePreviewPane(refreshPreview: true);
    }

    private void OnTogglePreview(object? sender, RoutedEventArgs e)
    {
        if (_narrowLayout)
        {
            _narrowPreviewExpanded = !_narrowPreviewExpanded;
            UpdatePreviewPane(animate: true, refreshPreview: true);
            return;
        }

        SetPreviewCollapsed(!_previewCollapsed, animate: true);
    }

    internal const double DefaultPreviewHeight = WindowGroupSettings.DefaultPreviewHeight;
    internal const double MinPreviewHeight = WindowGroupSettings.MinPreviewHeight;
    internal const double MaxPreviewHeight = WindowGroupSettings.MaxPreviewHeight;
    internal const double PreviewTitleHeight = 32;
    private const double PreviewSplitterThickness = 6;
    private const double MinTreeHeight = 112;
    private const double ZoomBarWrapWidth = 204;

    private sealed class PreviewGesture(int generation, int pointerId, bool narrow, double basis, double anchor, double scale)
    {
        public int Generation { get; } = generation;
        public int PointerId { get; } = pointerId;
        public bool Narrow = narrow;
        public double Rollback = basis;
        public double Basis = basis;
        public double Anchor = anchor;
        public double LastY = anchor;
        public double Scale = scale;
        public double Candidate = basis;
        public bool Moved;
        public bool PendingScaleHandoff;
        public bool NeedsAnchor;
    }

    private PreviewGesture? _previewGesture;
    private double _narrowPreviewHeight = DefaultPreviewHeight;
    private double _previewHeightLimit;
    private bool _previewAvailable;

    private static double NormalizePreviewHeight(double height) =>
        double.IsFinite(height) && height > 0 ? Math.Clamp(height, MinPreviewHeight, MaxPreviewHeight) : DefaultPreviewHeight;

    // 关闭快照与布局投影只读窗口逻辑请求 R（活动宽窗段取候选 Q，其余取已确认偏好 P），永不读取行缓存或布局实高。
    private double CurrentPreviewHeight => _previewGesture is { Narrow: false } g ? g.Candidate : _previewHeight;

    // 当前可见高：预览隐藏为 0，展开时取请求高与纵向预算的较小者。
    private double VisiblePreviewHeight => !_previewShown ? 0
        : Math.Min(_narrowLayout ? _narrowPreviewHeight : CurrentPreviewHeight, _previewHeightLimit);

    // 分隔条的自动化说明：水平方向、当前实际预览高与有效最小/最大；容不下预览时清空。
    private void UpdateSplitterStatus()
    {
        AutomationProperties.SetHelpText(PreviewSplitter, _previewAvailable
            ? string.Format(CultureInfo.CurrentCulture, PreviewSplitterStatusFormat, VisiblePreviewHeight, MinPreviewHeight, _previewHeightLimit)
            : null);
    }

    // 纵向预算：主体高减分隔条后至少给目录树 112，容不下最小预览时优先缩树口；
    // 连最小高也放不下则只留标题（不写偏好），空间回来再恢复。预算不随预览显隐变化，避免开合时反复翻转。
    private void UpdatePreviewHeightLimit()
    {
        if (_awaitingScaledLayout || !double.IsFinite(RenderScaling) || RenderScaling <= 0)
            return;

        var units = new LayoutUnits(RenderScaling, UseLayoutRounding);
        double body = units.Actual(BrowserBody.Bounds.Height);
        if (body <= 0)
            return;

        double room = body - units.Minimum(PreviewSplitterThickness) - units.Minimum(MinTreeHeight);
        if (room < units.Minimum(MinPreviewHeight))
            room = body - units.Minimum(PreviewSplitterThickness);
        // 余量向下取整到整 DIP，再与 520 取小；限额以 DIP 记录，行投影时再按物理像素对齐。
        double maximum = Math.Min(MaxPreviewHeight, units.FloorDip(room));
        bool available = maximum >= MinPreviewHeight;
        if (available != _previewAvailable)
        {
            _previewAvailable = available;
            UpdatePreviewPane(refreshPreview: true);
            return;
        }

        _previewHeightLimit = available ? maximum : 0;
        ProjectPreviewRow();
    }

    private void TrackPreviewResize()
    {
        PreviewSplitter.Started = OnPreviewDragStarted;
        PreviewSplitter.Moved = OnPreviewDragMoved;
        PreviewSplitter.Completed = OnPreviewDragCompleted;
        PreviewSplitter.Canceled = OnPreviewDragCanceled;
        PreviewSplitter.Stepped = OnPreviewStepped;
    }

    private void UntrackPreviewResize()
    {
        CancelPreviewGesture(project: false);
        PreviewSplitter.Started = null;
        PreviewSplitter.Moved = null;
        PreviewSplitter.Completed = null;
        PreviewSplitter.Canceled = null;
        PreviewSplitter.Stepped = null;
        PreviewSplitter.ResetState();
    }

    // 起拖基准取逻辑请求高（与保存值同口径）；请求高未被纵向预算夹住时候选 = 请求高 + 位移，夹在 [192, 520]；
    // 被夹住时按设计稿从可见高起算：向下（减高）立即从可见高跟进，向上（增高）无处可增则回到原请求（不把偏好悄悄改小）。
    // 纵向预算只夹可见高（行上限），不反写请求；向上拖动增高；拖动中只投影，完成后才反写偏好。
    private void OnPreviewDragStarted(int generation, int pointerId, Controls.PreviewPointerSample sample)
    {
        if (!double.IsFinite(sample.Y) || !double.IsFinite(sample.Scale) || sample.Scale <= 0 ||
            !_previewShown || !PreviewSplitter.IsVisible || _previewHeightLimit <= 0)
            return;

        double basis = _narrowLayout ? _narrowPreviewHeight : _previewHeight;
        _previewGesture = new PreviewGesture(generation, pointerId, _narrowLayout, basis, sample.Y, sample.Scale);
    }

    private void OnPreviewDragMoved(int generation, Controls.PreviewPointerSample sample)
    {
        if (_previewGesture is not { } g || g.Generation != generation ||
            !double.IsFinite(sample.Y) || !double.IsFinite(sample.Scale) || sample.Scale <= 0)
            return;

        double step = PreviewSplitter.DragIncrement;
        if (!double.IsFinite(step) || step <= 0)
            return;

        if (sample.Scale != g.Scale)
        {
            if (!ApplyPreviewScaleHandoff(g, sample.Scale, sample.Y))
                return;
        }
        else if (g.NeedsAnchor)
        {
            g.Anchor = sample.Y;
            g.LastY = sample.Y;
            g.NeedsAnchor = false;
            return;
        }

        g.LastY = sample.Y;
        double delta = Math.Round((g.Anchor - sample.Y) / step, MidpointRounding.ToEven) * step;
        double next = NextPreviewHeight(g.Basis, delta, _previewHeightLimit);
        if (next == g.Candidate)
            return;

        g.Candidate = next;
        g.Moved = true;
        ProjectPreviewRow();
    }

    // 候选高度（拖动与键盘共用）：位移为 0 保持请求；请求高未被预算夹住（可见 = 请求）时从请求起算；
    // 被夹住时减高从可见高起算、增高无处可增则保持原请求。
    private static double NextPreviewHeight(double requested, double delta, double limit)
    {
        if (delta == 0)
            return requested;
        double visible = Math.Min(requested, limit);
        if (visible >= requested)
            return Math.Clamp(requested + delta, MinPreviewHeight, MaxPreviewHeight);
        return delta < 0 ? Math.Clamp(visible + delta, MinPreviewHeight, visible) : requested;
    }

    private void OnPreviewDragCompleted(int generation) => EndPreviewGesture(generation, commit: true);

    private bool OnPreviewDragCanceled(int generation) => EndPreviewGesture(generation, commit: false);

    private bool EndPreviewGesture(int generation, bool commit, bool project = true)
    {
        var gesture = _previewGesture;
        if (gesture is null || gesture.Generation != generation)
            return false;

        _previewGesture = null;
        // 未移动或取消都保持原请求高，夹紧产生的可见值不反写偏好。
        if (commit && gesture.Moved)
        {
            if (gesture.Narrow)
                _narrowPreviewHeight = gesture.Candidate;
            else
                _previewHeight = gesture.Candidate;
        }
        if (project)
            ProjectPreviewRow();
        return true;
    }

    private void CancelPreviewGesture(bool project = true)
    {
        var gesture = _previewGesture;
        _previewGesture = null;
        PreviewSplitter.ResetActiveGeneration();
        if (gesture is not null && project)
            ProjectPreviewRow();
    }

    private void OnPreviewStepped(int direction)
    {
        if (_previewGesture is not null || !_previewShown || !PreviewSplitter.IsVisible || _previewHeightLimit <= 0)
            return;

        double step = PreviewSplitter.KeyboardIncrement;
        if (!double.IsFinite(step) || step <= 0)
            return;

        // 键步与拖动同口径：请求高未被预算夹住时从请求起算、夹在 [192, 520]；被夹住时 ↓ 从可见高起算立即见效，
        // ↑ 无处可增保持原请求。
        double current = _narrowLayout ? _narrowPreviewHeight : _previewHeight;
        double next = NextPreviewHeight(current, direction * step, _previewHeightLimit);
        if (next == current)
            return;

        if (_narrowLayout)
            _narrowPreviewHeight = next;
        else
            _previewHeight = next;
        ProjectPreviewRow();
    }

    private void ChangePreviewMode(bool narrow)
    {
        if (narrow)
        {
            CancelPreviewGesture(project: false);
            // 窄屏副本从宽窗偏好初始化；整栏显隐与预览开合在窄屏内只改副本。
            _narrowPreviewExpanded = !_previewCollapsed;
            _narrowPreviewHeight = Math.Clamp(_previewHeight, MinPreviewHeight, MaxPreviewHeight);
            return;
        }

        if (_previewGesture is not { Narrow: true } g)
            return;

        bool willShowPreview = !_previewCollapsed && _previewAvailable;
        if (willShowPreview && PreviewSplitter.IsFocused && PreviewSplitter.HasOwnerCapture)
        {
            double previousScale = g.Scale;
            double targetScale = double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : previousScale;
            g.Narrow = false;
            g.Rollback = _previewHeight;
            g.Basis = _previewHeight;
            g.Candidate = _previewHeight;
            g.Scale = targetScale;
            g.PendingScaleHandoff = false;
            if (PreviewSplitter.TryReanchor(g.LastY, previousScale, targetScale, out double anchorY))
            {
                g.Anchor = anchorY;
                g.LastY = anchorY;
                g.NeedsAnchor = false;
            }
            else
            {
                g.NeedsAnchor = true;
            }
        }
        else
        {
            CancelPreviewGesture(project: false);
        }
    }

    private void BeginPreviewScaleHandoff()
    {
        if (_previewGesture is { } g)
            g.PendingScaleHandoff = true;
    }

    private void CompletePreviewScaleHandoff()
    {
        if (_previewGesture is not { PendingScaleHandoff: true } g)
            return;

        double targetScale = double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : g.Scale;
        ApplyPreviewScaleHandoff(g, targetScale, fallbackSampleY: null);
    }

    private bool ApplyPreviewScaleHandoff(PreviewGesture g, double targetScale, double? fallbackSampleY)
    {
        double previousScale = g.Scale;
        g.Basis = g.Candidate;
        g.Scale = targetScale;
        g.PendingScaleHandoff = false;
        if (PreviewSplitter.TryReanchor(g.LastY, previousScale, targetScale, out double anchorY))
        {
            g.Anchor = anchorY;
            g.LastY = anchorY;
            g.NeedsAnchor = false;
            return true;
        }

        if (fallbackSampleY is { } sampleY)
        {
            g.Anchor = sampleY;
            g.LastY = sampleY;
            g.NeedsAnchor = false;
            return false;
        }

        g.NeedsAnchor = true;
        return false;
    }

    private void SetPreviewCollapsed(bool collapsed, bool animate = false)
    {
        _previewCollapsed = collapsed;
        UpdatePreviewPane(animate, refreshPreview: true);
    }

    private void OnToggleSettings(object? sender, RoutedEventArgs e) => SetSettingsOpen(!_settingsOpen);

    private void OnSettingsCloseRequested(object? sender, EventArgs e) => SetSettingsOpen(false);

    // 设置只开合右栏：不收起预览，不重置焦点文件、租约、缩放或预览高。
    private void SetSettingsOpen(bool open)
    {
        _settingsOpen = open;
        UpdateSettingsPane(animate: IsVisible && !_suspended);
    }

    private void OnFit(object? sender, RoutedEventArgs e) => SetPreviewZoom(PreviewZoomMode.Fit);
    private void OnActualSize(object? sender, RoutedEventArgs e) => SetPreviewZoom(PreviewZoomMode.Actual);
    private void OnZoomIn(object? sender, RoutedEventArgs e) => ChangePreviewZoom(1.2);
    private void OnZoomOut(object? sender, RoutedEventArgs e) => ChangePreviewZoom(1 / 1.2);
    private void OnPreviewSizeChanged(object? sender, SizeChangedEventArgs e) => UpdatePreviewTransform();

    // 缩放条按左栏有效宽换行：不足 204（步进器 96 + 组距 4 + 模式 46+4+46 + 内边距 8）时
    // 两组控件上下排列，208 默认左栏宽及更宽时保持单行紧凑排列（高 32）；两组控件本身不复制。
    private void OnPreviewZoomBarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        double available = Math.Max(0, e.NewSize.Width - ZoomBarHorizontalPadding);
        bool vertical = PreviewZoomControls.Orientation == Orientation.Vertical;
        if (!vertical && (e.NewSize.Width < ZoomBarWrapWidth || PreviewZoomControls.DesiredSize.Width > available))
            vertical = true;
        else if (vertical && e.NewSize.Width >= ZoomBarWrapWidth && ZoomBarMinimumHorizontalWidth <= available)
            vertical = false;
        PreviewZoomControls.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        PreviewZoomControls.Spacing = SpacingXS;
    }

    private const double ZoomBarMinimumHorizontalWidth = 96 + 4 + 46 + 4 + 46;
    private const double ZoomBarHorizontalPadding = 8;
    private const double SpacingXS = 4;

    private void SetPreviewZoom(PreviewZoomMode mode)
    {
        _previewZoomMode = mode;
        _pan = default;
        UpdatePreviewTransform();
    }

    private void ChangePreviewZoom(double factor)
    {
        if (_previewLease is not null)
        {
            _previewZoomMode = PreviewZoomMode.Custom;
            _previewScale = Math.Clamp(_previewScale * factor, 0.02, 16);
            UpdatePreviewTransform();
        }
    }

    private void UpdatePreviewTransform()
    {
        PreviewActual.IsChecked = _previewZoomMode == PreviewZoomMode.Actual;
        PreviewFit.IsChecked = _previewZoomMode == PreviewZoomMode.Fit;
        if (_previewLease is not { } image || PreviewStage.Bounds.Width <= 0 || PreviewStage.Bounds.Height <= 0)
        {
            return;
        }

        // 几何以原图尺寸（租约的 Width/Height）为准：位图可能只是分级预览的某一档，先按原图尺寸算适应比例、
        // 显示盒子与平移范围，再把当前档位位图铺满这个盒子，升级到更高档位时盒子与平移都不动。
        double fit = Math.Min(PreviewStage.Bounds.Width / image.Width, PreviewStage.Bounds.Height / image.Height);
        _previewScale = _previewZoomMode switch
        {
            PreviewZoomMode.Fit => fit,
            PreviewZoomMode.Actual => 1 / RenderScaling,
            _ => _previewScale
        };
        var maxPan = new Vector(Math.Abs(image.Width * _previewScale - PreviewStage.Bounds.Width) / 2,
            Math.Abs(image.Height * _previewScale - PreviewStage.Bounds.Height) / 2);
        _pan = new Vector(Math.Clamp(_pan.X, -maxPan.X, maxPan.X), Math.Clamp(_pan.Y, -maxPan.Y, maxPan.Y));
        PreviewImage.Width = image.Width * fit;
        PreviewImage.Height = image.Height * fit;
        var matrix = Matrix.CreateScale(_previewScale / fit, _previewScale / fit) *
            Matrix.CreateTranslation(_pan.X, _pan.Y);
        PreviewImage.RenderTransform = new MatrixTransform(matrix);
        ZoomLabel.Text = $"{_previewScale * RenderScaling:0%}";
        EnsurePreviewResolution();
    }

    // 当前显示需求：原图长边在屏幕上占的物理像素（缩放比例按 DIP 计，乘 DPI 得物理像素）。适应模式按舞台算。
    private int RequiredPreviewEdge(int width, int height)
    {
        if (_previewZoomMode == PreviewZoomMode.Actual)
            return Math.Max(width, height);
        double scale = _previewZoomMode == PreviewZoomMode.Fit
            ? Math.Min(PreviewStage.Bounds.Width / (double)width, PreviewStage.Bounds.Height / (double)height)
            : _previewScale;
        return (int)Math.Ceiling(Math.Max(width, height) * scale * RenderScaling);
    }

    // 按当前显示需求核对已显示位图是否足够；不够时只保留一次在途的更高档位解码，需求回落时立即取消它。
    private void EnsurePreviewResolution()
    {
        if (_previewLease is not { } current || _previewKey is not { } version || _previewResolutionCapped ||
            _closed || _suspended || !IsPreviewEffective)
        {
            return;
        }

        int required = RequiredPreviewEdge(current.Width, current.Height);
        if (current.IsFullResolution || DisplayedPreviewLongestEdge >= required)
        {
            if (_previewUpgrade is { } pending)
            {
                _previewUpgrade = null;
                pending.Cancel();
            }

            return;
        }

        if (_previewUpgrade is not null)
            return;

        int edge = BrowserImageDecoder.ChoosePreviewEdge(required, Math.Max(current.Width, current.Height));
        _ = UpgradePreviewResolutionAsync(current, version, edge);
    }

    // 升级期间旧位图继续显示；完成后核对仍是同一选择、同一位图、同一代次与同一文件版本，且只在位图确实变大时替换。
    private async Task UpgradePreviewResolutionAsync(BitmapLease current, ThumbnailKey version, int edge)
    {
        string path = version.FullPath;
        long generation = _model.Published.Generation;
        long started = Stopwatch.GetTimestamp();
        using var request = new CancellationTokenSource();
        _previewUpgrade = request;
        BitmapLease? lease = null;
        int previousLongest = Math.Max(current.Bitmap.PixelSize.Width, current.Bitmap.PixelSize.Height);
        try
        {
            var key = version with { TargetEdge = edge };
            lease = await _previews.GetAsync(key, generation, request.Token);
            if (!ReferenceEquals(_previewUpgrade, request) || !ReferenceEquals(_previewLease, current) || _closed ||
                _suspended || !IsPreviewEffective || !_model.Published.IsValid ||
                generation != _model.Published.Generation || _model.Published.SelectedPath is not { } selected ||
                !ImageSessionService.PathComparer.Equals(selected, path))
            {
                return;
            }

            if (!key.IsCurrent())
                throw new IOException(Strings.Browser_FileChangedRetry);

            int longest = Math.Max(lease.Bitmap.PixelSize.Width, lease.Bitmap.PixelSize.Height);
            if (longest <= previousLongest)
            {
                // 位图没有变大（工程受损时回退到内嵌缩略图，更高档位也解不出更多像素）：不再重复解码，旧位图继续显示。
                _previewResolutionCapped = true;
                return;
            }

            _previewLease = lease;
            lease = null;
            PreviewImage.Source = _previewLease.Bitmap;
            PreviewNotice.Text = _previewLease.Notice;
            PreviewNotice.IsVisible = _previewLease.Notice is not null;
            current.Dispose();
            LastPreviewUpgradeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            ReportPreviewTiming("preview-upgrade", edge);
            _previewUpgrade = null;
            UpdatePreviewTransform();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException)
        {
            if (ReferenceEquals(_previewUpgrade, request))
            {
                // 升级失败不影响已显示的位图：保留当前档位并记 Error 诊断，文件变化由目录监视触发重新加载。
                _previewResolutionCapped = true;
                EditorDiagnostics.Report(EditorDiagnosticLevel.Error, nameof(BrowserWindow),
                    () => Strings.Diagnostics_BrowserPreviewFailed,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "failed", path, FailureStage: "preview-upgrade"), ex);
            }
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_previewUpgrade, request))
                _previewUpgrade = null;
        }
    }

    // Debug 级预览计时：Result 承载阶段、耗时、档位与解码尺寸，供分级预览的延迟与内存核对；无文件以外信息。
    private void ReportPreviewTiming(string stage, int edge)
    {
        if (_previewLease is not { } lease)
            return;

        PreviewPeakCacheBytes = Math.Max(PreviewPeakCacheBytes, _previews.Bytes);
        string result =
            $"{stage};first={LastPreviewFirstVisibleMs:0}ms;upgrade={LastPreviewUpgradeMs:0}ms;edge={edge};decoded={lease.Bitmap.PixelSize.Width}x{lease.Bitmap.PixelSize.Height};original={lease.Width}x{lease.Height};cache={_previews.Bytes};peak={PreviewPeakCacheBytes}";
        EditorDiagnostics.Report(EditorDiagnosticLevel.Debug, nameof(BrowserWindow),
            () => string.Format(CultureInfo.CurrentCulture, DiagnosticsThumbnailDecodeFormat, Math.Max(lease.Width, lease.Height)),
            () => new EditorOperationContext(Guid.NewGuid().ToString("N"), DocumentPath: _previewKey?.FullPath) { Result = result });
    }

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        ChangePreviewZoom(Math.Pow(1.2, e.Delta.Y));
        e.Handled = true;
    }

    private void OnPreviewPressed(object? sender, PointerPressedEventArgs e)
    {
        PreviewStage.Focus();
        if (_previewLease is not null && e.GetCurrentPoint(PreviewStage).Properties.IsLeftButtonPressed)
        {
            _dragPoint = e.GetPosition(PreviewStage);
            e.Pointer.Capture(PreviewStage);
            e.Handled = true;
        }
    }

    private void OnPreviewMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Captured == PreviewStage)
        {
            Point current = e.GetPosition(PreviewStage);
            _pan += current - _dragPoint;
            _dragPoint = current;
            UpdatePreviewTransform();
        }
    }

    private void OnPreviewReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Captured == PreviewStage)
        {
            e.Pointer.Capture(null);
        }
    }

    private void OnPreviewCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _dragPoint = default;
}
