using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Reactive;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Views;

/// <summary>按文件夹浏览图片和只读预览的独立窗口。</summary>
public partial class BrowserWindow : Window
{
    internal const long ThumbnailByteBudget = 128L << 20;
    internal const long PreviewByteBudget = 512L << 20;
    /// <summary>详细信息表头的上边距与高度，缩略图列表在详细信息视图下从表头下方开始。</summary>
    private const double DetailsHeaderTopMargin = 8;
    private const double DetailsHeaderHeight = 28;
    private static readonly int[] TileWidths = [120, 168, 232];
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly string[] TileIcons = ["Icon_GridDense", "Icon_Grid", "Icon_Rectangle"];
    private static readonly CompositeFormat ExportFailedFormat = CompositeFormat.Parse(Strings.Browser_ExportFailedFormat);
    private static readonly CompositeFormat MtifExportSucceededFormat = CompositeFormat.Parse(Strings.Mtif_ExportSucceededFormat);
    private readonly ImageSessionService _session;
    private readonly BrowserViewModel _model;
    private readonly BrowserFolderCoordinator _coordinator;
    private IBrowserDirectoryWatcher _directoryWatcher;
    private TimeProvider _watchTimeProvider;
    private readonly ThumbnailCache _thumbnails;
    private readonly ThumbnailCache _previews;
    private readonly BrowserImageDecoder _previewDecoder;
    private readonly BrowserExportService _export;
    private readonly BrowserImageCopyService _imageCopy;
    private MtifExportService? _mtifExport;
    private ISourceReplacementDialogs? _sourceReplacementDialogs;
    private Func<string, CancellationToken, Task<(FileStamp? Stamp, FileObjectId? FileId, string? Error)>>? _sourceReplacementPrecheck;
    private readonly FtifLimits _ftifLimits;
    private readonly IFtifCodec _ftifCodec;
    private readonly HashSet<string> _finishedThumbnails = new(ImageSessionService.PathComparer);
    private CancellationTokenSource? _previewRequest;
    private BitmapLease? _previewLease;
    private long _displayedGeneration = -1;
    private string? _displayedSelection;
    private int _thumbnailSize = (int)BrowserThumbnailSize.Medium;
    private int _tileWidth;
    private int _targetEdge;
    private int _builtColumns = -1;
    private bool _builtDetails;
    private bool _builtGroup;
    private double _previewHeight = WindowGroupSettings.DefaultPreviewHeight;
    private double _previewWidth = 420;
    private bool _ready;
    private bool _closed;
    private bool _suspended;
    private bool _previewCollapsed;
    private bool _narrowLayout;
    private bool _narrowDirectoryExpanded;
    private bool _narrowPreviewExpanded;
    private double _directoryWidth = WindowGroupSettings.DefaultDirectoryWidth;
    private BrowserSortKey _sortKey;
    private bool _descending;
    private bool _groupByFormat;
    private BrowserViewMode _view;
    private readonly ImageImportDispatcher? _annotationProbe;
    // 缩略图角标的有界探测：同一窗口最多同时读这么多个文件，其余排队并随磁贴回收取消。
    private const int AnnotationProbeConcurrency = 4;
    private readonly SemaphoreSlim _annotationProbeGate = new(AnnotationProbeConcurrency);
    private IToastService _toast = new ToastService();
    private bool _exporting;
    private MainViewModel? _settingsModel;
    private ShortcutHelpDialog? _shortcutHelp;
    private readonly CancellationTokenSource _windowLifetime = new();

    private enum StatusBarKind
    {
        None,
        FolderCount,
        TransferInProgress,
        OperationError,

        /// <summary>一次性状态提示（如导出成功）：显示到下一次列表提交，不参与读中错误的保留规则。</summary>
        StatusNotice
    }

    private StatusBarKind _statusKind;
    private long _statusTransferBatchId;
    private long _statusNoticeReadId;
    private string? _statusNoticeText;
    private long? _operationErrorPinnedReadId;
    private long _nonCountStatusSeq;
    private (long Generation, string Text)? _previewReadFailed;
    private string? _operationErrorText;
    private long _operationErrorSeq;

    /// <summary>创建独立的浏览窗口。</summary>
    public BrowserWindow() : this(new ImageSessionService())
    {
    }

    /// <summary>创建窗口并共享图片导入分派与文件夹会话。</summary>
    public BrowserWindow(ImageSessionService session, IImageImportDispatcher? importer = null)
        : this(session, importer, null)
    {
    }

    internal BrowserWindow(ImageSessionService session, IImageImportDispatcher? importer, IDriveProvider? driveProvider)
        : this(session, importer, driveProvider, null, null)
    {
    }

    internal BrowserWindow(
        ImageSessionService session,
        IImageImportDispatcher? importer,
        IDriveProvider? driveProvider,
        IBrowserDirectoryWatcher? directoryWatcher,
        TimeProvider? timeProvider)
    {
        _session = session;
        _directoryWatcher = directoryWatcher ?? FileSystemBrowserDirectoryWatcher.Instance;
        _watchTimeProvider = timeProvider ?? TimeProvider.System;
        _model = new BrowserViewModel(
            path => RunUiActionAsync(() => EditRequested?.Invoke(path, false) ?? Task.CompletedTask),
            path => _session.SelectInBrowser(path));
        _coordinator = new BrowserFolderCoordinator(
            session,
            () => IsVisible,
            () => _suspended,
            () => _draining,
            () => _closed,
            () => _model.Published.IsValid,
            _windowLifetime.Token,
            ProjectListing,
            () => CloseFullscreen(syncSelection: false),
            ReportBrowserError,
            ReloadTreeForCoordinatorAsync,
            action => _ = RunUiActionAsync(action),
            () => IsExternalRefreshDeferred);
        _coordinator.ReadCommitted += OnFolderReadCommitted;
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        _ftifLimits = limits;
        _ftifCodec = codec;
        if (importer is null)
        {
            importer = new ImageImportDispatcher(codec, new TraceSerializer(), limits);
        }
        _export = new BrowserExportService(limits, codec, new BrowserExportDialogs(this));
        _imageCopy = new BrowserImageCopyService(limits, codec);
        var decoder = new BrowserImageDecoder(importer);
        _thumbnails = new ThumbnailCache(decoder.DecodeThumbnailAsync, ThumbnailByteBudget);
        _previews = new ThumbnailCache(decoder.DecodePreviewAsync, PreviewByteBudget, entryLimit: 2);
        _previewDecoder = decoder;
        // 只有默认的分派器能读取 FTIF 轨迹；测试替身下“标注”列留空。
        _annotationProbe = importer as ImageImportDispatcher;
        InitializeComponent();
        Title = ProductInfo.WindowTitle(Strings.BrowserWindow_TitleLabel);
        ShortcutHints.Scope = ShortcutScope.Browser;
        ShortcutHints.HelpRequested += (_, _) => _ = RunUiActionAsync(ShowShortcutHelpAsync);
        TrackPreviewResize();
        ToastHost.IsBrowserHost = true;
        ToastHost.Service = _toast;
        BuildDetailsHeader();
        SetThumbnailSize(_thumbnailSize, notify: false);
        ApplyView();
        if (driveProvider is not null)
            Folders.SetDriveProvider(driveProvider);

        Folders.DirectoryInvoked += OnDirectoryInvoked;
        Folders.DirectoryChildrenLoaded += OnTreeDirectoryChildrenLoaded;
        ThumbnailRows.ItemTemplate = new FuncDataTemplate<BrowserRow>(
            (_, _) => new BrowserWindowThumbnailRow(this), supportsRecycling: true);

        ThumbnailRows.AddHandler(PointerWheelChangedEvent, OnGridWheel, RoutingStrategies.Tunnel);
        FilterKeywordBox.AddHandler(KeyDownEvent, OnFilterKeywordKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnBrowserKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnBrowserPointerPressed, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnBrowserDragEnter);
        AddHandler(DragDrop.DragLeaveEvent, OnBrowserDragLeave);
        AddHandler(DragDrop.DragOverEvent, OnBrowserDragOver);
        AddHandler(DragDrop.DropEvent, OnBrowserDrop);

        UpdatePreviewPane();
        UpdateSettingsPane();
        _ready = true;
        _session.Changed += ProjectListing;
        _session.Committed += OnCommitted;
        _session.OpenStarting += OnSessionOpenStarting;
        Opened += (_, _) => ResumeBrowsing();
        PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty)
            {
                if (!IsVisible)
                    OnHidden();
                else if (!_suspended && !_closed)
                {
                    OnWatchVisibleResumed();
                    FlushTransferResult();
                    _coordinator.Reconcile();
                }
            }
        };
        Deactivated += (_, _) => _deactivatedSinceActive = true;
        Activated += (_, _) =>
        {
            MotionSettings.RefreshSystemPreference();
            OnWindowActivatedForWatch();
        };
        ScalingChanged += OnScalingChanged;
    }

    /// <summary>请求编辑当前路径，布尔值指示请求来自拖放。</summary>
    public Func<string, bool, Task>? EditRequested { get; set; }

    internal Func<ReplaceSourceRequest, Task>? ReplaceSourceRequested { get; set; }
    internal Func<string, FileObjectId?, bool>? RenameProtectedCheck { get; set; }

    internal Func<string, Task>? FolderRequested { get; set; }
    internal event Action? ThumbnailSizeChanged;

    internal void ConfigureSettings(Presentation.Settings.SettingsPanel panel, MainViewModel model)
    {
        _settingsModel = model;
        SettingsPanel.Child = panel;
        panel.CloseRequested += OnSettingsCloseRequested;
        SettingsToggle.IsEnabled = true;
    }

    /// <summary>浏览窗口共用的提示服务；桌面外壳注入与编辑器相同的实例。</summary>
    internal IToastService Toast
    {
        get => _toast;
        set
        {
            _toast = value;
            ToastHost.Service = value;
        }
    }

    /// <summary>当前是否处于“详细信息”视图。</summary>
    internal bool IsDetailsView => _view == BrowserViewMode.Details;

    /// <summary>目录中含 FTIF 工程时才显示“标注”列。</summary>
    internal bool ShowAnnotationColumn { get; private set; }

    /// <summary>当前的排序、方向与分组，供会话服务枚举目录时使用。</summary>
    private BrowserSortOrder SortOrder => new(_sortKey, _descending, _groupByFormat);

    /// <summary>读取及恢复浏览窗口的显示选项。</summary>
    public BrowserDisplayOptions DisplayOptions
    {
        get
        {
            return new BrowserDisplayOptions(SortKey: _sortKey, SortDescending: _descending, GroupByFormat: _groupByFormat,
                View: _view, ThumbnailSize: _thumbnailSize,
                PreviewCollapsed: _previewCollapsed,
                PreviewWidth: _previewWidth,
                PreviewHeight: CurrentPreviewHeight,
                ActualSize: _previewZoomMode == PreviewZoomMode.Actual,
                DirectoryWidth: CurrentDirectoryWidth);
        }
        set
        {
            _sortKey = value.SortKey;
            _descending = value.SortDescending;
            _groupByFormat = value.GroupByFormat;
            _coordinator.SetDesiredSortOrder(SortOrder, preemptMaintenance: false);
            SetThumbnailSize(Math.Clamp(value.ThumbnailSize, 0, TileWidths.Length - 1), notify: false);
            CancelPreviewGesture(project: false);
            // D167：旧宽度键只原样透传供回退，不参与布局，也不折算成高度。
            _previewWidth = value.PreviewWidth;
            _previewHeight = WindowGroupSettings.NormalizePreviewHeight(value.PreviewHeight);
            SetPreviewZoom(value.ActualSize ? PreviewZoomMode.Actual : PreviewZoomMode.Fit);
            SetPreviewCollapsed(value.PreviewCollapsed);
            _directoryWidth = WindowGroupSettings.NormalizeDirectoryWidth(value.DirectoryWidth);
            UpdateDirectoryPane();
            SetView(value.View);
            RebuildRows();
        }
    }

    internal bool HasActiveFolderRead => _coordinator.HasActiveFolderRead;

    /// <summary>仅限测试：任意目录读取占槽启动时触发，参数为读取序号与目标路径。</summary>
    internal event Action<long, string>? FolderReadStartedForTest
    {
        add => _coordinator.ReadStartedForTest += value;
        remove => _coordinator.ReadStartedForTest -= value;
    }

    /// <summary>仅限测试：任意目录读取退出 finally 块时触发，参数为读取序号、目标路径与退出时是否仍持有当前槽。</summary>
    internal event Action<long, string, bool>? FolderReadExitedForTest
    {
        add => _coordinator.ReadExitedForTest += value;
        remove => _coordinator.ReadExitedForTest -= value;
    }

    /// <summary>仅限测试：任意目录读取占槽启动时触发，参数为读取序号、目标路径与读取种类。</summary>
    internal event Action<long, string, FolderReadKind>? FolderReadStartedKindForTest
    {
        add => _coordinator.ReadStartedKindForTest += value;
        remove => _coordinator.ReadStartedKindForTest -= value;
    }

    /// <summary>仅限测试：读取协调器当前为目标目录记录的最小因果时钟（未登记时为 0）。</summary>
    internal long GetRequiredEpochForTest(string directory) => _coordinator.GetRequiredEpochForTest(directory);

    /// <summary>仅限测试：普通重读因让位登记新鲜度需求与等待者时触发。</summary>
    internal event Action<string>? ReloadDemandRegisteredForTest
    {
        add => _coordinator.ReloadDemandRegisteredForTest += value;
        remove => _coordinator.ReloadDemandRegisteredForTest -= value;
    }

    /// <summary>仅限测试：读取成功提交时转发协调器的提交通知，参数为提交序号、读取种类与是否阻塞列表。</summary>
    internal event Action<FolderReadCommit>? FolderReadCommittedForTest
    {
        add => _coordinator.ReadCommitted += value;
        remove => _coordinator.ReadCommitted -= value;
    }

    /// <summary>仅限测试：状态栏当前显示的是活动批次传输提示时返回该文案，否则为 null。</summary>
    internal string? RetainedTransferStatusForTest =>
        _statusKind == StatusBarKind.TransferInProgress && _activeTransferBatchId != 0 &&
        _statusTransferBatchId == _activeTransferBatchId ? Strings.Transfer_InProgress : null;

    /// <summary>仅限测试：状态栏当前显示操作错误时返回该文案，否则为 null。</summary>
    internal string? RetainedOperationErrorStatusForTest =>
        _statusKind == StatusBarKind.OperationError ? _operationErrorText : null;

    /// <summary>
    /// 仅限测试：状态栏登记了一次性状态提示，且提示公布时已在途的那次阻塞读取仍未退出时返回公布时登记的
    /// 文案（不回读控件），否则为 null。该读取提交或被取代后，提示不再属于任何在途读取。
    /// </summary>
    internal string? InFlightStatusNoticeForTest =>
        StatusNoticeOwnsActiveRead ? _statusNoticeText : null;

    /// <summary>自窗口创建起发出过的换目录读取（显式导航，或重读到不同目录）次数。</summary>
    internal long NavigationRequests => _coordinator.NavigationRequests;

    /// <summary>仅限测试：迟到的默认位置（启动默认目录、失败恢复目录）回投之前触发，用来把这次回投扣到导航之后。</summary>
    internal Func<Task>? DefaultLocationReentryForTest { get; set; }

    /// <summary>
    /// 仅限测试：上一次成功建行时采用的布局参数（列数、磁贴宽、视图、是否分组）。
    /// 用来区分「按新参数重建了行」与「因待验早退、参数与缓存原样未动」。
    /// </summary>
    internal (int Columns, int TileWidth, bool Details, bool GroupByFormat) BuiltRowLayoutForTest =>
        (_builtColumns, _tileWidth, _builtDetails, _builtGroup);

    /// <summary>读取目录，成功后保持仍存在的选中路径。</summary>
    public Task<bool> OpenFolderAsync(string directory, CancellationToken ct = default) =>
        _coordinator.OpenFolderAsync(directory, ct);

    /// <summary>
    /// 重新读取目录。仍是当前目录时只换列表，不算用户导航，隐藏期间记下的拖放目标得以保留；
    /// 目录已经不同则属于导航，用户后来的位置优先。
    /// </summary>
    internal Task<bool> ReloadFolderAsync(string directory, CancellationToken ct) =>
        _coordinator.ReloadFolderAsync(directory, ct);

    /// <summary>
    /// 迟到的默认位置：启动默认目录、失败恢复目录在后台核对完目录后回投。调用方在核对之前记下
    /// <paramref name="navigation"/>（<see cref="NavigationRequests"/>），回投时若此后已有新的导航请求，
    /// 或已有换目录的读取在途，就让位并返回 false；否则等同于 <see cref="OpenFolderAsync"/>。
    /// </summary>
    internal async Task<bool> OpenFolderUnlessNavigatedAsync(string directory, long navigation, CancellationToken ct)
    {
        if (DefaultLocationReentryForTest is { } reentry)
            await reentry();
        return await _coordinator.OpenFolderUnlessNavigatedAsync(directory, navigation, ct);
    }

    private void RefreshListedFolderAfterExport(string directoryOfExported) =>
        _coordinator.RefreshListedFolderAfterExport(directoryOfExported);

    private Task<OrdinaryRefreshOutcome> RefreshFolderAfterDeleteAsync() =>
        _coordinator.RefreshFolderAfterDeleteAsync();

    private async Task ReloadTreeForCoordinatorAsync(string directory, FileObjectId? directoryId, bool hasPendingChange)
    {
        await Folders.ShowLocationAsync(directory, reload: true, directoryId: directoryId);
        SyncKnownDirectoriesFromTree(directory);
        if (hasPendingChange && AfterTreeReloadForTest is { } afterTree)
            await afterTree();
    }

    // D138（R13）：待验／阻塞撤行时一并撤下旧选中项的元数据与提示文案。
    // 折叠预览下旧图的尺寸与修改时间写在 SelectionStatus，取消预览不清它；
    // 预览区的旧错误文案同理复位为“请选择图片”；状态栏清空旧目录计数（含预览读取失败计数态）与不属于
    // 在途读取的一次性状态提示，保留活动传输提示、操作错误文案以及仍属于在途读取的一次性提示，
    // 但始终清除指向旧目录的 ToolTip 与 HelpText。
    private void ClearStaleSelectionDisplay()
    {
        SelectionStatus.Text = null;
        PreviewMessage.Text = Strings.Browser_SelectImage;
        if (_coordinator.HasStalePendingListing || IsBlockingReadPending)
        {
            bool retained = _statusKind is StatusBarKind.TransferInProgress or StatusBarKind.OperationError ||
                            StatusNoticeOwnsActiveRead;
            if (!retained)
            {
                _statusKind = StatusBarKind.None;
                _statusNoticeReadId = 0;
                _statusNoticeText = null;
                StatusText.Text = string.Empty;
            }
            ToolTip.SetTip(StatusText, null);
            AutomationProperties.SetHelpText(StatusText, string.Empty);
        }
    }

    /// <summary>
    /// 一次性状态提示只属于公布时已在途的那次阻塞读取（导出先触发同目录刷新再公布文案）。
    /// 该读取提交或被取代后，提示不再属于任何在途读取，下一次撤行与旧目录计数一起清掉。
    /// </summary>
    private bool StatusNoticeOwnsActiveRead =>
        _statusKind == StatusBarKind.StatusNotice && _statusNoticeReadId != 0 &&
        _statusNoticeReadId == _coordinator.ActiveBlockingReadId;

    private bool IsBlockingReadPending => _coordinator.IsBlockingReadPending;

    private bool CanDisplayCommittedListing =>
        _ready && !_closed && !_suspended && !_coordinator.HasStalePendingListing &&
        !IsBlockingReadPending && _session.Folder.Directory.Length > 0;

    private void OnHidden()
    {
        if (_editorReturn == null)
        {
            CancelTransfer();
        }
        OnWatchPaused();
        _coordinator.OnHidden();
    }

    /// <summary>暂停图像请求并释放控件借用的位图。</summary>
    public void SuspendBrowsing()
    {
        _suspended = true;
        OnWatchPaused();
        CancelPreviewGesture();
        CloseFullscreen(syncSelection: false);
        if (_settingsOpen)
            SetSettingsOpen(false);
        _coordinator.OnSuspended();
        ProjectListing();
    }

    /// <summary>恢复可见缩略图和选中项的只读预览。</summary>
    public void ResumeBrowsing()
    {
        if (_closed)
        {
            return;
        }

        CloseFullscreen(syncSelection: false);
        if (_refreshOnReturn && _transfer != null)
        {
            // 批次未返回，尚不知道已落盘的项。等长同写时的替换也不得复用旧位图。
            _thumbnails.Clear();
            _previews.Clear();
        }
        _suspended = false;
        _displayedGeneration = -1;
        FlushPendingFilter(project: false);
        OnWatchVisibleResumed();
        _coordinator.OnResumed();
        FlushPendingDeleteSelection();
        ThumbnailRows.Focus();
        ResumeTransfer();
    }

    /// <summary>在浏览状态栏报告可恢复的操作错误。</summary>
    public void ReportBrowserError(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            _statusKind = StatusBarKind.None;
            _statusTransferBatchId = 0;
            _statusNoticeReadId = 0;
            _statusNoticeText = null;
            _operationErrorPinnedReadId = null;
            _operationErrorText = null;
            _nonCountStatusSeq++;
            StatusText.Text = string.Empty;
            return;
        }

        // D143：操作错误文案记下公布顺序；排队更早的传输结果在公布时不得覆盖其后报告的操作错误。
        _statusKind = StatusBarKind.OperationError;
        _statusTransferBatchId = 0;
        _statusNoticeReadId = 0;
        _statusNoticeText = null;
        _operationErrorPinnedReadId = _coordinator.ActiveBlockingReadId;
        ToastHost.RememberBrowserError(message);
        _operationErrorText = message;
        _operationErrorSeq = ++_nonCountStatusSeq;
        StatusText.Text = message;
    }

    /// <summary>
    /// 显示一次性状态提示（如导出成功）。提示不进入读中错误的保留规则：它记下公布时已在途的阻塞读取
    /// （导出先触发同目录刷新再公布文案），只跨过这次读取：读取提交前，同代选图与侧栏刷新触发的撤行
    /// 保留该提示；读取提交后由列表提交恢复目录计数；读取被取代或没有在途读取时，下一次撤行与旧目录
    /// 计数一样被清掉，不再恢复。提示文案在公布时登记，不回读控件当前文本。
    /// </summary>
    private void ShowStatusNotice(string message)
    {
        if (!_ready || _closed || _suspended)
        {
            return;
        }

        _statusKind = StatusBarKind.StatusNotice;
        _statusTransferBatchId = 0;
        _statusNoticeReadId = _coordinator.ActiveBlockingReadId ?? 0;
        _statusNoticeText = message;
        _operationErrorPinnedReadId = null;
        _operationErrorText = null;
        _nonCountStatusSeq++;
        StatusText.Text = message;
    }

    private void ReportTransferInProgressStatus()
    {
        if (_activeTransferBatchId == 0)
        {
            return;
        }

        _statusKind = StatusBarKind.TransferInProgress;
        _statusTransferBatchId = _activeTransferBatchId;
        _statusNoticeReadId = 0;
        _statusNoticeText = null;
        _operationErrorPinnedReadId = null;
        _operationErrorText = null;
        _nonCountStatusSeq++;
        StatusText.Text = Strings.Transfer_InProgress;
    }

    private void RetireTransferStatus(long batchId)
    {
        if (batchId == 0 || _statusKind != StatusBarKind.TransferInProgress || _statusTransferBatchId != batchId)
        {
            return;
        }

        _statusTransferBatchId = 0;
        RestoreFolderCountOrClearStatus();
    }

    private void OnFolderReadCommitted(FolderReadCommit commit)
    {
        if (!commit.BlocksListing)
        {
            return;
        }

        if (_statusKind != StatusBarKind.OperationError)
        {
            return;
        }

        if (_operationErrorPinnedReadId == commit.Id)
        {
            // 读中报错跨过该请求自身的提交；清掉请求锚点，交由下一次独立成功阻塞读退役。
            _operationErrorPinnedReadId = null;
            return;
        }

        _operationErrorPinnedReadId = null;
        RestoreFolderCountOrClearStatus();
    }

    private void RestoreFolderCountOrClearStatus()
    {
        if (!_ready || _closed || _suspended || _coordinator.HasStalePendingListing || IsBlockingReadPending)
        {
            _statusKind = StatusBarKind.None;
            _statusNoticeReadId = 0;
            _statusNoticeText = null;
            _operationErrorText = null;
            StatusText.Text = string.Empty;
            return;
        }

        _statusKind = StatusBarKind.FolderCount;
        _statusNoticeReadId = 0;
        _statusNoticeText = null;
        _operationErrorText = null;
        StatusText.Text = FormatCurrentFolderStatus(_model.Published);
    }

    private void SyncFolderCountStatus(PublishedListing published)
    {
        if (_statusKind is StatusBarKind.None or StatusBarKind.FolderCount or StatusBarKind.StatusNotice)
        {
            _statusKind = StatusBarKind.FolderCount;
            _statusNoticeReadId = 0;
            _statusNoticeText = null;
            StatusText.Text = FormatCurrentFolderStatus(published);
        }
    }

    // D143：预览读取失败只更新缓存；状态栏归属计数时按当前结果展示。
    // 传输收尾先于预览失败到达时状态栏同样回到该文案，不再依赖请求启动时的非计数提示序号。
    // 显式取消预览（CancelPreview）会换掉请求身份，已取消的预览失败不写缓存也不改状态栏。
    private void SetPreviewReadFailedStatus(long generation, string failedStatus)
    {
        _previewReadFailed = (generation, failedStatus);
        if (_statusKind is StatusBarKind.None or StatusBarKind.FolderCount)
        {
            _statusKind = StatusBarKind.FolderCount;
            StatusText.Text = failedStatus;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // 先退订提交通知：后续清理步骤可能同步调用测试订阅者，关闭后不得再投影读取结果。
        _coordinator.ReadCommitted -= OnFolderReadCommitted;
        CancelTransfer();
        _closed = true;
        CancelFilterDebounce();
        _pendingFilter = null;
        _pendingDeleteSelection = null;
        DisposeDirectoryWatch();
        UntrackPreviewResize();
        if (_awaitingScaledLayout)
        {
            BrowserBody.LayoutUpdated -= OnScaledLayoutUpdated;
            _awaitingScaledLayout = false;
        }

        _coordinator.Close();
        ResetDrag();
        _windowLifetime.Cancel();
        _windowLifetime.Dispose();
        if (SettingsPanel.Child is Presentation.Settings.SettingsPanel panel)
            panel.CloseRequested -= OnSettingsCloseRequested;
        ScalingChanged -= OnScalingChanged;
        SuspendBrowsing();
        _session.Changed -= ProjectListing;
        _session.Committed -= OnCommitted;
        _session.OpenStarting -= OnSessionOpenStarting;
        Folders.DirectoryInvoked -= OnDirectoryInvoked;
        Folders.DirectoryChildrenLoaded -= OnTreeDirectoryChildrenLoaded;
        Folders.Close();
        _previews.Dispose();
        _thumbnails.Dispose();
        base.OnClosed(e);
    }

    private void SetListingRows(BrowserRow[]? rows) => ThumbnailRows.ItemsSource = rows;

    private void ProjectListing()
    {
        if (!_ready)
        {
            return;
        }

        _coordinator.PruneResolvedPendingListing();

        if (_closed || _suspended || _coordinator.HasStalePendingListing || IsBlockingReadPending)
        {
            SetListingRows(null);
            _model.Publish(PublishedListing.Empty, notify: false);
            CloseFullscreen(syncSelection: false);
            CancelPreview();
            _thumbnails.SetGeneration(-1);
            _previews.SetGeneration(-1);
            _displayedGeneration = -1;
            _displayedSelection = null;
            ClearStaleSelectionDisplay();
            UpdateProgress();
            if (!_closed && !_suspended)
            {
                FilterEmptyPanel.IsVisible = false;
                SetFolderMessageState(Strings.Browser_LoadingThumbnails, showChooseAction: false);
                UpdateFilterResultAnnouncement();
            }
            _model.NotifyPublishedChanged();
            TileSelectionChanged?.Invoke();
            return;
        }

        var folder = _session.Folder;
        if (folder.Directory.Length == 0)
        {
            SyncDirectoryWatch();
            SetListingRows(null);
            _model.Publish(PublishedListing.Empty, notify: false);
            UpdateNarrowCurrentFolder(string.Empty);
            if (folder.Generation != _displayedGeneration)
            {
                CloseFullscreen(syncSelection: false);
                _displayedGeneration = folder.Generation;
                _displayedSelection = null;
                _thumbnails.SetGeneration(folder.Generation);
                _previews.SetGeneration(folder.Generation);
                _finishedThumbnails.Clear();
                UpdateProgress();
                if (!_coordinator.HasAnyPendingTreeReload)
                {
                    _ = RunUiActionAsync(() => Folders.ShowLocationAsync(string.Empty, directoryId: null));
                }
                ToolTip.SetTip(StatusText, null);
                AutomationProperties.SetHelpText(StatusText, string.Empty);
                SyncFolderCountStatus(_model.Published);
                FilterEmptyPanel.IsVisible = false;
                SetFolderMessageState(Strings.Browser_SelectOrDropDirectory, showChooseAction: true);
                UpdateFilterResultAnnouncement();
                ShowAnnotationColumn = false;
                UpdateDetailsLayout();
                _model.NotifyPublishedChanged();
                TileSelectionChanged?.Invoke();
                _ = LoadPreviewAsync();
                return;
            }
            _model.NotifyPublishedChanged();
            return;
        }

        UpdateNarrowCurrentFolder(folder.Directory);
        var visibleFiles = _appliedFilter.Apply(folder.Files, folder.SortedPaths);
        string? sel = _session.Selection.Generation == folder.Generation &&
            _session.Selection.Path is { } raw &&
            visibleFiles.Any(file => ImageSessionService.PathComparer.Equals(file.Path, raw))
            ? raw : null;

        _model.Publish(new PublishedListing(folder.Generation, visibleFiles, sel), notify: false);

        bool folderChanged = folder.Generation != _displayedGeneration;
        bool filterChanged = _filterVersion != _displayedFilterVersion;
        bool externalAuto = _coordinator.IsExternalAutoReadInFlight;
        if (folderChanged)
        {
            SyncDirectoryWatch();
            if (!externalAuto)
                CloseFullscreen(syncSelection: false);
            _displayedGeneration = folder.Generation;
            _displayedFilterVersion = _filterVersion;
            _displayedSelection = null;
            _thumbnails.SetGeneration(folder.Generation);
            _previews.SetGeneration(folder.Generation);
            _finishedThumbnails.Clear();
            UpdateProgress();
            if (!externalAuto && !_coordinator.HasAnyPendingTreeReload)
            {
                _ = RunUiActionAsync(() => Folders.ShowLocationAsync(folder.Directory, directoryId: folder.DirectoryId));
            }
            ToolTip.SetTip(StatusText, folder.Directory);
            AutomationProperties.SetHelpText(StatusText, folder.Directory);
            SyncFolderCountStatus(_model.Published);
            UpdateEmptyState(folder.Files.Count, visibleFiles.Count);
            UpdateFilterResultAnnouncement();
            ShowAnnotationColumn = folder.Files.Any(file => file.Format == "FTIF");
            if (ThumbnailRows.Bounds.Width <= 0)
            {
                SetListingRows(null);
            }
            else
            {
                RebuildRows(force: true);
            }
            if (_model.Published.Files.Count > 0 && !ShowAnnotationColumn)
            {
                _ = ProbeProjectColumnAsync(folder.Generation);
            }
        }
        else if (filterChanged)
        {
            _displayedFilterVersion = _filterVersion;
            _model.ResetCursor();
            UpdateProgress();
            SyncFolderCountStatus(_model.Published);
            UpdateEmptyState(folder.Files.Count, visibleFiles.Count);
            UpdateFilterResultAnnouncement();
            if (ThumbnailRows.Bounds.Width <= 0)
            {
                SetListingRows(null);
            }
            else
            {
                RebuildRows(force: true);
            }
        }
        else if (ThumbnailRows.ItemsSource is null && ThumbnailRows.Bounds.Width > 0)
        {
            RebuildRows(force: true);
        }

        _model.NotifyPublishedChanged();

        bool selectionChanged = folderChanged || !ImageSessionService.PathComparer.Equals(sel, _displayedSelection);
        if (selectionChanged)
        {
            _displayedSelection = sel;
            TileSelectionChanged?.Invoke();
            if (!externalAuto)
                ScrollToSelection();
            _ = LoadPreviewAsync();
        }
    }

    /// <summary>
    /// “标注”列在目录里出现 .ftif 文件时立即显示；工程也可能以 .tif 扩展名保存，
    /// 这里在后台只读文件头确认一次，发现工程后再把这一列补上。
    /// </summary>
    private async Task ProbeProjectColumnAsync(long generation)
    {
        var published = _model.Published;
        if (_annotationProbe is null || _closed || !published.IsValid)
        {
            return;
        }

        var candidates = published.Files
            .Where(file => file.Format is "FTIF" or "TIF")
            .Select(file => file.Path)
            .ToArray();
        if (candidates.Length == 0)
        {
            return;
        }

        bool found;
        try
        {
            found = await Task.Run(() => candidates.Any(_annotationProbe.IsLv6Project), _windowLifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!found || _closed || _suspended || !_model.Published.IsValid || generation != _model.Published.Generation
            || ShowAnnotationColumn)
        {
            return;
        }

        ShowAnnotationColumn = true;
        RebuildRows(force: true);
        UpdateDetailsLayout();
    }

    private void OnCommitted(string oldPath, string newPath)
    {
        _thumbnails.Invalidate(oldPath);
        _thumbnails.Invalidate(newPath);
        _previews.Invalidate(oldPath);
        _previews.Invalidate(newPath);
    }

    private void RebuildRows(bool force = false)
    {
        // D138（R14）：唯一的列表行建行入口，仅从已发布投影建行；不可展示时早退且不改布局缓存。
        if (!CanDisplayCommittedListing || ThumbnailRows.Bounds.Width <= 0)
        {
            return;
        }

        int tileWidth = TileWidths[_thumbnailSize];
        int columns = BrowserViewModel.GetColumnCount(Math.Max(0, ThumbnailRows.Bounds.Width - 20), tileWidth);
        int targetEdge = BrowserViewModel.GetThumbnailEdge(tileWidth, RenderScaling);
        bool edgeChanged = targetEdge != _targetEdge;
        bool layoutChanged = _builtDetails != IsDetailsView || _builtGroup != _groupByFormat;
        if (!force && ThumbnailRows.ItemsSource is not null && !edgeChanged && !layoutChanged &&
            columns == _builtColumns && tileWidth == _tileWidth)
            return;

        if (edgeChanged)
        {
            _targetEdge = targetEdge;
            _thumbnails.Clear();
            _finishedThumbnails.Clear();
            UpdateProgress();
        }

        bool suppressScroll = _coordinator.IsExternalAutoReadInFlight;
        Vector? savedScrollOffset = suppressScroll ? FindListingScrollViewer()?.Offset : null;
        _tileWidth = tileWidth;
        _builtColumns = columns;
        _builtDetails = IsDetailsView;
        _builtGroup = _groupByFormat;
        SetListingRows(_model.CreateRows(columns, tileWidth, targetEdge, IsDetailsView, _groupByFormat));
        UpdateDetailsLayout();
        if (suppressScroll)
            RestoreScrollOffset(savedScrollOffset);
        else
            ScrollToSelection();
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        BeginPreviewScaleHandoff();
        // 等待新比例下的整轮布局，避免用旧 Bounds 永久缩窄目录栏。
        if (!_awaitingScaledLayout)
        {
            _awaitingScaledLayout = true;
            BrowserBody.LayoutUpdated += OnScaledLayoutUpdated;
        }
        BrowserBody.InvalidateMeasure();
        RebuildRows();
        UpdatePreviewTransform();
    }

    private void OnScaledLayoutUpdated(object? sender, EventArgs e)
    {
        BrowserBody.LayoutUpdated -= OnScaledLayoutUpdated;
        _awaitingScaledLayout = false;
        RefreshBrowserLayout();
    }

    private void ScrollToSelection()
    {
        var rows = ThumbnailRows.ItemsSource;
        int row = _model.CurrentRow;
        if (row < 0 || rows is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ThumbnailRows.ItemsSource, rows) && _model.CurrentRow == row &&
                row >= 0 && row < ThumbnailRows.Items.Count)
            {
                ThumbnailRows.ScrollIntoView(row);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnThumbnailViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        double minEdge = Math.Min(e.NewSize.Width, e.NewSize.Height);
        double edge = minEdge >= WatermarkMinViewportEdge ? minEdge * 0.75 : 0;
        BrowserWatermark.Width = edge;
        BrowserWatermark.Height = edge;
        UpdateWatermarkVisibility();
    }

    private const double WatermarkMinViewportEdge = 96;

    private void UpdateWatermarkVisibility()
    {
        bool hasFiles = _model.Published.IsValid && _model.Published.Files.Count > 0;
        bool hasEmptyOverlay = FolderMessage.IsVisible || FilterEmptyPanel.IsVisible;
        bool bigEnough = FileListSurface.Bounds.Width <= 0 || FileListSurface.Bounds.Height <= 0 ||
                         Math.Min(FileListSurface.Bounds.Width, FileListSurface.Bounds.Height) >= WatermarkMinViewportEdge;
        BrowserWatermark.Opacity = hasFiles ? 0.16 : 0.5;
        BrowserWatermark.IsVisible = !IsDetailsView && hasFiles && !hasEmptyOverlay && bigEnough;
    }

    private void SetFolderMessageState(string text, bool showChooseAction)
    {
        FolderMessage.Text = text;
        FolderMessage.IsVisible = true;
        FolderChooseButton.IsVisible = showChooseAction;
        FolderMessage.Cursor = showChooseAction ? HandCursor : Cursor.Default;
        UpdateWatermarkVisibility();
    }

    private void UpdateNarrowCurrentFolder(string directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            NarrowCurrentFolder.Text = Strings.He_Browser_NoFolderSelected;
            ToolTip.SetTip(NarrowCurrentFolder, null);
            AutomationProperties.SetHelpText(NarrowCurrentFolder, Strings.He_Browser_NoFolderSelected);
            return;
        }

        NarrowCurrentFolder.Text = directory;
        AutomationProperties.SetHelpText(NarrowCurrentFolder, directory);
    }

    private void OnFolderMessagePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!FolderChooseButton.IsVisible || !e.GetCurrentPoint(FolderMessage).Properties.IsLeftButtonPressed)
            return;

        e.Handled = true;
        _ = RunUiActionAsync(ChooseFolderAsync);
    }

    private void OnChooseFolderClick(object? sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(ChooseFolderAsync);

    private async Task ChooseFolderAsync()
    {
        if (_closed || _suspended)
            return;

        if (!StorageProvider.CanOpen)
        {
            if (_narrowLayout && !_narrowDirectoryExpanded)
            {
                _narrowDirectoryExpanded = true;
                UpdateDirectoryPane();
            }
            Folders.Focus();
            return;
        }

        using var interactionGuard = BeginInteractionGuard();
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = ProductInfo.WindowTitle(Strings.He_Browser_ChooseFolder),
            AllowMultiple = false
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } path)
            await OpenFolderAsync(path);
        else if (folders.Count > 0)
            ReportBrowserError(Strings.He_Browser_LocalFolderOnly);
    }

    private void OnGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            RebuildRows();
        UpdateDetailsLayout();
    }

    private void OnContentSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateDirectoryWidthLimit();
    }

    private void OnGridWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0 && ThumbnailRows.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll &&
            ThumbnailRows.GetRealizedContainers().OfType<ListBoxItem>().FirstOrDefault() is { Bounds.Height: > 0 } row)
        {
            scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y - e.Delta.Y * row.Bounds.Height);
            e.Handled = true;
        }
    }

    private void OnCycleThumbnailSize(object? sender, RoutedEventArgs e) =>
        SetThumbnailSize((_thumbnailSize + 1) % TileWidths.Length);

    private void SetThumbnailSize(int size, bool notify = true)
    {
        if (notify && size == _thumbnailSize)
            return;

        _thumbnailSize = size;
        string[] labels = [Strings.Browser_ThumbnailSmall, Strings.Browser_ThumbnailMedium, Strings.Browser_ThumbnailLarge];
        string hint = string.Format(Strings.Browser_ThumbnailCycleHint, labels[size]);
        ThumbnailSizeIcon.Data = EditorIcons.GetGeometry(TileIcons[size]);
        ToolTip.SetTip(ThumbnailSize, hint);
        AutomationProperties.SetName(ThumbnailSize, hint);

        if (notify)
        {
            RebuildRows();
            ThumbnailSizeChanged?.Invoke();
        }
    }

    internal Task RunUiActionAsync(Func<Task> action) =>
        UiAction.RunAsync(action, nameof(BrowserWindow), ReportBrowserError);

    private void OnThumbnailGridMenuOpened(object? sender, RoutedEventArgs e)
    {
        _blankMenuInteractionGuard ??= BeginInteractionGuard();
        bool hasImages = _model.Published.Files.Count > 0;
        GridSortMenu.IsEnabled = GridViewMenu.IsEnabled = hasImages;
        SyncMenuSelection(GridSortMenu, (int)_sortKey);
        GridSortAscending.IsChecked = !_descending;
        GridSortDescending.IsChecked = _descending;
        GridGroupByFormat.IsChecked = _groupByFormat;
        SyncMenuSelection(GridViewMenu, (int)_view);
        SyncMenuSelection(GridThumbnailSizeMenu, _thumbnailSize);
    }

    /// <summary>按出现顺序勾选第 <paramref name="selectedIndex"/> 个单选项，其余单选项取消勾选。</summary>
    private static void SyncMenuSelection(MenuItem menu, int selectedIndex)
    {
        int index = 0;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.ToggleType == MenuItemToggleType.Radio)
                item.IsChecked = index++ == selectedIndex;
        }
    }

    private void OnGridSortClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<BrowserSortKey>(tag, out var key) && key != _sortKey)
        {
            _sortKey = key;
            _descending = BrowserSortOrder.IsDefaultDescending(key);
            DisplayChanged?.Invoke();
            UpdateDetailsLayout();
            _coordinator.SetDesiredSortOrder(SortOrder, preemptMaintenance: true);
        }
    }

    private void OnGridDirectionClick(object? sender, RoutedEventArgs e)
    {
        bool descending = ReferenceEquals(sender, GridSortDescending);
        if (descending != _descending)
        {
            _descending = descending;
            DisplayChanged?.Invoke();
            UpdateDetailsLayout();
            _coordinator.SetDesiredSortOrder(SortOrder, preemptMaintenance: true);
        }
    }

    private void OnGridGroupByFormatClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { IsChecked: var grouped } && grouped != _groupByFormat)
        {
            _groupByFormat = grouped;
            DisplayChanged?.Invoke();
            _coordinator.SetDesiredSortOrder(SortOrder, preemptMaintenance: true);
        }
    }

    private void OnGridViewClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<BrowserViewMode>(tag, out var view))
            SetView(view);
    }

    private void OnToggleView(object? sender, RoutedEventArgs e) =>
        SetView(IsDetailsView ? BrowserViewMode.Thumbnails : BrowserViewMode.Details);

    /// <summary>切换缩略图与详细信息视图；两种视图共用同一份目录数据与选中项。</summary>
    private void SetView(BrowserViewMode view)
    {
        if (view == _view)
        {
            return;
        }

        _view = view;
        ApplyView();
        RebuildRows();
        DisplayChanged?.Invoke();
    }

    private void ApplyView()
    {
        bool details = IsDetailsView;
        DetailsHeaderClip.IsVisible = details;
        DetailsHeader.IsVisible = details;
        // 详细信息视图是连续的文字行，水印会压在文字下面影响阅读，只在缩略图视图显示。
        UpdateWatermarkVisibility();
        ThumbnailRows.Margin = details ? new Thickness(12, DetailsHeaderTopMargin + DetailsHeaderHeight, 4, 8) : new Thickness(12, 8, 4, 8);
        // 详细信息行按“视口宽度与各列最小宽度之和的较大者”给定宽度：宽裕时铺满视口，窄时保留最小列宽并允许横向滚动。
        ScrollViewer.SetHorizontalScrollBarVisibility(ThumbnailRows, ScrollBarVisibility.Auto);
        ThumbnailRows.Classes.Set("details", details);
        ThumbnailSize.IsVisible = !details;
        ViewToggleIcon.Data = EditorIcons.GetGeometry(details ? "Icon_Grid" : "Icon_List");
        string hint = details ? Strings.Browser_SwitchToThumbnails : Strings.Browser_SwitchToDetails;
        ToolTip.SetTip(ViewToggle, hint);
        AutomationProperties.SetName(ViewToggle, hint);
        UpdateDetailsLayout();
        UpdateProgress();
    }

    private void OnDetailsHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BrowserSortKey key })
        {
            return;
        }

        // 点别的列按该列的默认方向（修改时间最新在前，其余升序）；点当前列切换升降序。
        _descending = key == _sortKey ? !_descending : BrowserSortOrder.IsDefaultDescending(key);
        _sortKey = key;
        DisplayChanged?.Invoke();
        UpdateDetailsLayout();
        _coordinator.SetDesiredSortOrder(SortOrder, preemptMaintenance: true);
    }

    /// <summary>让详细信息表头的列、排序列箭头与滚动条留白跟上行布局。</summary>
    private void UpdateDetailsLayout()
    {
        if (!IsDetailsView)
        {
            return;
        }

        TrackDetailsScroll();
        DetailsHeaderGrid.ColumnDefinitions = BrowserWindowDetailsRow.CreateColumns(ShowAnnotationColumn);
        _annotationsHeader.IsVisible = ShowAnnotationColumn;
        foreach (var cell in _sortCells)
        {
            bool active = cell.Key == _sortKey;
            cell.Chevron.IsVisible = active;
            if (active)
                cell.Chevron.Data = EditorIcons.GetGeometry(_descending ? "Icon_ChevronDown" : "Icon_ChevronUp");
        }

        UpdateDetailsScroll();
    }

    /// <summary>详细信息列表的滚动视口；找到后跟踪它的滚动位置与视口大小，让表头与数据行保持对齐。</summary>
    private ScrollViewer? _detailsScroll;

    private void TrackDetailsScroll()
    {
        if (_detailsScroll is not null)
        {
            return;
        }

        _detailsScroll = ThumbnailRows.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(scroll => scroll.Name == "PART_ScrollViewer");
        if (_detailsScroll is not { } scroll)
        {
            return;
        }

        scroll.GetObservable(ScrollViewer.OffsetProperty).Subscribe(new AnonymousObserver<Vector>(_ => UpdateDetailsScroll()));
        scroll.GetObservable(ScrollViewer.ViewportProperty).Subscribe(new AnonymousObserver<Size>(_ => UpdateDetailsScroll()));
    }

    /// <summary>
    /// 表头与数据行同宽（视口宽度与列最小宽度之和取大者）；列表横向滚动时表头跟着平移，
    /// 右侧留出竖滚动条的宽度，裁剪容器只露出视口范围内的部分。
    /// </summary>
    private void UpdateDetailsScroll()
    {
        TrackDetailsScroll();
        if (_detailsScroll is not { } scroll)
        {
            return;
        }

        double viewport = scroll.Viewport.Width;
        double scrollbar = Math.Max(0, scroll.Bounds.Width - viewport);
        DetailsHeaderClip.Margin = new Thickness(12, DetailsHeaderTopMargin, 4 + scrollbar, 0);
        DetailsHeader.Width = Math.Max(viewport, BrowserWindowDetailsRow.MinimumWidth(ShowAnnotationColumn));
        DetailsHeader.RenderTransform = new TranslateTransform(-scroll.Offset.X, 0);
    }

    private readonly List<SortHeaderCell> _sortCells = [];
    private readonly TextBlock _annotationsHeader = new()
    {
        Classes = { "caption" },
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private sealed record SortHeaderCell(Button Button, AppIcon Chevron, BrowserSortKey Key);

    /// <summary>详细信息的表头：可排序的列是按钮，点当前列切换升降序；分辨率与标注两列不参与排序。</summary>
    private void BuildDetailsHeader()
    {
        (string Text, BrowserSortKey? Key)[] cells =
        [
            (Strings.Browser_ColumnName, BrowserSortKey.FileName),
            (Strings.Browser_ColumnFormat, BrowserSortKey.Format),
            (Strings.Browser_ColumnSize, BrowserSortKey.Size),
            (Strings.Browser_ColumnResolution, null),
            (Strings.Browser_ColumnModified, BrowserSortKey.ModifiedTime),
        ];
        for (int column = 0; column < cells.Length; column++)
        {
            var (text, key) = cells[column];
            HorizontalAlignment align = BrowserWindowDetailsRow.ColumnAlignment(column);
            // 表头单元格的留白与数据行同一列一致，列标题才与内容对齐。
            Thickness margin = BrowserWindowDetailsRow.ColumnMargin(column);
            Control cell;
            if (key is { } sortKey)
            {
                var chevron = new AppIcon { Classes = { "small-icon" }, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
                var button = new Button
                {
                    Classes = { "ghost", "details-header-cell" },
                    Tag = sortKey,
                    // 按钮铺满整列，点击整列都能排序；留白放在内容面板上，标题与数据对齐。
                    Margin = default,
                    Padding = default,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 4,
                        Margin = margin,
                        Children =
                        {
                            new TextBlock { Text = text, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center },
                            chevron,
                        },
                    },
                };
                if (align == HorizontalAlignment.Right)
                    ((StackPanel)button.Content).HorizontalAlignment = HorizontalAlignment.Right;
                button.Click += OnDetailsHeaderClick;
                _sortCells.Add(new SortHeaderCell(button, chevron, sortKey));
                cell = button;
            }
            else
            {
                cell = new TextBlock
                {
                    Text = text,
                    Classes = { "caption" },
                    Margin = margin,
                    HorizontalAlignment = align,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }

            Grid.SetColumn(cell, column);
            DetailsHeaderGrid.Children.Add(cell);
        }

        _annotationsHeader.Text = Strings.Browser_ColumnAnnotations;
        _annotationsHeader.Margin = BrowserWindowDetailsRow.ColumnMargin(BrowserWindowDetailsRow.AnnotationsColumn);
        Grid.SetColumn(_annotationsHeader, BrowserWindowDetailsRow.AnnotationsColumn);
        DetailsHeaderGrid.Children.Add(_annotationsHeader);
    }

    private void OnGridThumbnailSizeClick(object? sender, RoutedEventArgs e)
    {
        if (GridThumbnailSizeMenu.Items.IndexOf(sender) is >= 0 and var size)
            SetThumbnailSize(size);
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => _ = RunUiActionAsync(RefreshAsync);

    private void OnDirectoryInvoked(string path)
    {
        if (!_suspended && (_coordinator.HasActiveFolderRead || !ImageSessionService.PathComparer.Equals(path, _session.Folder.Directory)))
            _ = RunUiActionAsync(() => OpenFolderAsync(path));
    }

    private async Task ChooseImageAsync()
    {
        if (EditRequested is not { } edit || !StorageProvider.CanOpen)
            return;

        using var interactionGuard = BeginInteractionGuard();
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = ProductInfo.WindowTitle("打开图片"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("支持的图片") { Patterns = ImageImportDispatcher.SupportedPatterns }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await edit(path, false);
        else if (files.Count > 0)
            ReportBrowserError("请选择本地文件。");
    }

    /// <summary>
    /// F5：普通刷新，经协调器对账——遇到在途的换目录读取时让位，待提交后按需补读并刷新目录树。
    /// </summary>
    internal Task<bool> RefreshAsync() => _coordinator.RequestRefreshAsync(_windowLifetime.Token);

    private Task EditSelectedAsync() => _model.EditCommand.CanExecute(null)
        ? _model.EditCommand.ExecuteAsync(null) : Task.CompletedTask;

    private void OnBrowserKeyDown(object? sender, KeyEventArgs e) => _ = RunUiActionAsync(async () =>
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F1)
        {
            if (_shortcutHelp is not null)
            {
                e.Handled = true;
                return;
            }

            if (CanOpenShortcutHelp())
            {
                e.Handled = true;
                await ShowShortcutHelpAsync();
            }
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F)
        {
            var focusedForFind = FocusManager?.GetFocusedElement();
            if (!CanFocusFilterBox() || (focusedForFind is TextBox findTextBox && IsImeComposing(findTextBox)))
                return;

            e.Handled = true;
            FocusFilterKeywordBox();
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if (IsImeKey(e.Key) || (focused is TextBox composingTextBox && IsImeComposing(composingTextBox)))
        {
            return;
        }

        if (focused is TextBox || focused is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.V && (CanTransfer || _transfer != null))
        {
            e.Handled = true;
            if (_transfer != null) ReportTransferInProgressStatus();
            else await PasteFilesAsync();
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.O)
        {
            e.Handled = true;
            await ChooseImageAsync();
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.D0 or Key.NumPad0 or Key.D1 or Key.NumPad1)
        {
            // 预览折叠、窄栏或整栏隐藏时没有可缩放的对象（D167）：快捷键不生效，也不吞掉按键。
            if (!IsPreviewEffective)
                return;
            e.Handled = true;
            SetPreviewZoom(e.Key is Key.D0 or Key.NumPad0 ? PreviewZoomMode.Fit : PreviewZoomMode.Actual);
            return;
        }

        if (e.Key == Key.Delete)
        {
            // 只响应文件列表里的 Delete：待验、加载期间（已发布列表为空）和浏览暂停时不删，
            // 焦点在目录树、设置面板、预览区等处时也不动列表的选中项。
            if (!IsWithin(e.Source as Visual, ThumbnailRows) || !_model.Published.IsValid)
            {
                return;
            }

            // Delete 移入回收站；Shift+Delete 与资源管理器一致，确认后彻底删除。
            if (e.KeyModifiers != KeyModifiers.None && e.KeyModifiers != KeyModifiers.Shift)
            {
                return;
            }

            e.Handled = true;
            if (_model.Published.SelectedPath is { } selected)
                await DeleteEntryAsync(selected, permanently: e.KeyModifiers == KeyModifiers.Shift);
            return;
        }

        if (e.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            await RefreshAsync();
            return;
        }

        if (focused is ComboBox or Button or GridSplitter ||
            (e.Source as Visual)?.FindAncestorOfType<DirectoryTree>(includeSelf: true) is not null ||
            Folders.IsKeyboardFocusWithin)
        {
            return;
        }

        // 详细信息视图里左右方向键不移动，与资源管理器一致。
        BrowserMove? move = e.Key switch
        {
            Key.Left when !IsDetailsView => BrowserMove.Previous,
            Key.Right when !IsDetailsView => BrowserMove.Next,
            Key.Up => BrowserMove.Up,
            Key.Down => BrowserMove.Down,
            _ => null
        };
        if (move is { } direction)
        {
            e.Handled = true;
            _model.Move(direction);
        }
        else if (e.Key == Key.Enter && focused != PreviewStage && e.Source != PreviewStage)
        {
            if (HasUncommittedFilter || IsFilterComposing)
                return;
            e.Handled = true;
            await EditSelectedAsync();
        }
    });

    private void OnBrowserPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
        {
            e.Handled = true;
            _model.Move(kind == PointerUpdateKind.XButton1Pressed ? BrowserMove.Previous : BrowserMove.Next);
        }
    }

    private static bool IsWithin(Visual? source, Visual ancestor)
    {
        for (Visual? current = source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }

        return false;
    }

    internal ShortcutHelpDialog? ShortcutHelpDialogForTest => _shortcutHelp;
    internal ShortcutHintBar ShortcutHintsForTest => ShortcutHints;

    private bool CanOpenShortcutHelp() =>
        !_closed && !_suspended && !_draining && IsVisible &&
        _fullscreen is null && _shortcutHelp is null &&
        !OwnedWindows.Any(window => window.IsVisible);

    internal Task ShowShortcutHelpAsync()
    {
        if (!CanOpenShortcutHelp())
            return Task.CompletedTask;

        return ShowShortcutHelpCoreAsync();
    }

    private async Task ShowShortcutHelpCoreAsync()
    {
        using var interactionGuard = BeginInteractionGuard();
        var dialog = new ShortcutHelpDialog(ShortcutScope.Browser);
        _shortcutHelp = dialog;
        try
        {
            await dialog.ShowAsync(this);
        }
        finally
        {
            if (ReferenceEquals(_shortcutHelp, dialog))
                _shortcutHelp = null;
        }
    }

    internal long Generation => _session.Folder.Generation;
    internal string? SelectedPath => _session.Selection.Path;
    internal long PublishedGeneration => _model.Published.Generation;
    internal string? PublishedSelectedPath => _model.Published.SelectedPath;
    internal PublishedListing PublishedListingForTest => _model.Published;
    internal string? DisplayedSelectionForTest => _displayedSelection;
    internal BrowserViewModel ViewModelForTest => _model;
    internal bool HasFailedSuppressionForTest => _coordinator.HasFailedSuppressionForTest;
    internal int PendingWaiterCountForTest => _coordinator.PendingWaiterCountForTest;
    internal bool IsSuspendedForTest => _suspended;
    internal bool IsClosedForTest => _closed;
    internal bool IsBlockingReadPendingForTest => IsBlockingReadPending;
    internal bool HasStalePendingListingForTest => _coordinator.HasStalePendingListing;
    internal bool CanDisplayCommittedListingForTest => CanDisplayCommittedListing;
    internal bool HasAnyPendingTreeReloadForTest => _coordinator.HasAnyPendingTreeReload;
    internal event Action? TileSelectionChanged;

    /// <summary>排序、分组或视图被用户改变，需要保存设置。</summary>
    internal event Action? DisplayChanged;

    /// <summary>读取 FTIF 工程的标注数；其他格式、读取失败或使用测试替身分派器时为 null。</summary>
    internal int? ProbeAnnotationCount(string path) => ProbeAnnotationCount(path, _windowLifetime.Token);

    /// <summary>角标探测的替身：探测统一经它取值，测试用来阻塞或改写结果。</summary>
    internal Func<string, CancellationToken, int?>? AnnotationProbeStub { get; set; }

    private int? ProbeAnnotationCount(string path, CancellationToken ct) =>
        _closed
            ? null
            : AnnotationProbeStub is { } stub
                ? stub(path, ct)
                : _annotationProbe?.ProbeAnnotationCount(path, ct);

    /// <summary>
    /// 缩略图角标的探测入口（73 号提案 §4）：并发不超过 <see cref="AnnotationProbeConcurrency"/>，
    /// 排队与进行中的探测都随 <paramref name="ct"/>（磁贴回收）和窗口关闭一起取消；
    /// 返回时复核文件版本，探测期间文件被替换则 <c>Current</c> 为 false，调用方不得把计数落到缩略图上。
    /// </summary>
    internal async Task<(int? Count, bool Current)> ProbeTileAnnotationCountAsync(ThumbnailKey key, CancellationToken ct)
    {
        if (_closed)
        {
            return (null, false);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token, ct);
        await _annotationProbeGate.WaitAsync(lifetime.Token);
        try
        {
            int? count = await Task.Run(() => ProbeAnnotationCount(key.FullPath, lifetime.Token), lifetime.Token);
            return (count, key.IsCurrent());
        }
        finally
        {
            _annotationProbeGate.Release();
        }
    }

    internal void SelectTile(string path) => _session.SelectInBrowser(path);

    internal async Task SelectTileAsync(string path, bool edit)
    {
        SelectTile(path);
        ThumbnailRows.Focus();
        if (edit)
        {
            await EditSelectedAsync();
        }
    }

    internal void ConfigureMtifExport(MtifExportService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _mtifExport = service;
    }

    internal void ConfigureSourceReplacement(
        ISourceReplacementDialogs dialogs,
        Func<string, CancellationToken, Task<(FileStamp? Stamp, FileObjectId? FileId, string? Error)>>? precheck = null)
    {
        ArgumentNullException.ThrowIfNull(dialogs);
        _sourceReplacementDialogs = dialogs;
        _sourceReplacementPrecheck = precheck;
    }

    internal async Task ReplaceSourceAsync(string targetPath)
    {
        if (_closed || _exporting || !BrowserExportService.CanExport(targetPath))
            return;

        string fullTargetPath = Path.GetFullPath(targetPath);
        FileObjectId? targetFileId = FileObjectId.Read(fullTargetPath);
        var ct = _windowLifetime.Token;
        using var interactionGuard = BeginInteractionGuard();
        try
        {
            var dialogs = _sourceReplacementDialogs ?? new MtifDialogs(this);
            string? suggestedDirectory = Path.GetDirectoryName(fullTargetPath);
            string? pickedPath;
            try
            {
                pickedPath = await dialogs.PickSourceImageAsync(suggestedDirectory, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                string message = ex.Message.Length > 0 ? ex.Message : Strings.ReplaceSource_LocalFileOnly;
                ReportBrowserError(message);
                if (IsVisible)
                    await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, message, ct);
                return;
            }

            if (string.IsNullOrWhiteSpace(pickedPath) || ct.IsCancellationRequested)
                return;

            string fullPickedPath = Path.GetFullPath(pickedPath);
            if (targetFileId is null && BrowserFileLocation.ProbePresence(fullTargetPath) != FilePresence.Missing)
            {
                string message = Strings.ReplaceSource_IdentityUnknown;
                ReportBrowserError(message);
                if (IsVisible)
                    await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, message, ct);
                return;
            }

            var precheck = await PrecheckAsync(fullPickedPath, ct);
            if (ct.IsCancellationRequested)
                return;

            if (precheck.Mismatch is { } mismatch)
            {
                // 自替换与当前活动/待打开文档保护：绝不先更名再发现目标是受保护文件。
                if (IsReplaceSourceProtected(mismatch.SourcePath, mismatch.SourceFileId))
                {
                    string protectedMessage = ImportMessageFormats.Format(ImportMessageFormats.RenameInUse, Path.GetFileName(mismatch.SourcePath));
                    ReportBrowserError(protectedMessage);
                    if (IsVisible)
                        await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, protectedMessage, ct);
                    return;
                }

                // 扩展名与实际格式不符（D165）：征询更名；成功后重读浏览目录并用新路径再预检一次。
                var rename = await EditorSaveDialogs.ConfirmExtensionRenameAsync(this, mismatch,
                    IsReplaceSourceProtected,
                    forReplaceSource: true, ct);
                if (ct.IsCancellationRequested || rename.Status == ExtensionRenameStatus.Cancelled)
                    return;
                if (rename.Status != ExtensionRenameStatus.Renamed || string.IsNullOrWhiteSpace(rename.NewPath))
                {
                    string message = rename.Message ?? Strings.ReplaceSource_DecodeFailed;
                    ReportBrowserError(message);
                    if (IsVisible)
                        await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, message, ct);
                    return;
                }

                fullPickedPath = rename.NewPath!;
                await ReloadFolderAsync(Path.GetDirectoryName(fullPickedPath) ?? _session.Folder.Directory, ct);
                precheck = await PrecheckAsync(fullPickedPath, ct);
                if (ct.IsCancellationRequested)
                    return;
                if (precheck.Mismatch is null && precheck.Error is null
                    && !ImageExtensionRenameHelper.MatchesExpectedVersion(
                        precheck.Stamp ?? default, precheck.FileId, mismatch.SourceStamp, mismatch.SourceFileId))
                {
                    string changed = Strings.ReplaceSource_SourceFileChanged;
                    ReportBrowserError(changed);
                    if (IsVisible)
                        await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, changed, ct);
                    return;
                }
            }

            var (stamp, fileId, error, _) = precheck;
            if (error is not null || stamp is null || fileId is null)
            {
                string message = error ?? (stamp is not null ? Strings.ReplaceSource_IdentityUnknown : Strings.ReplaceSource_DecodeFailed);
                ReportBrowserError(message);
                if (IsVisible)
                    await MtifDialogs.ShowFailureAsync(this, Strings.ReplaceSource_FailedTitle, message, ct);
                return;
            }

            // 浏览器预检已完成本请求唯一的更名机会，编辑器服务不得二次弹出更名框。
            var request = new ReplaceSourceRequest(fullTargetPath, targetFileId, fullPickedPath, stamp, fileId,
                AllowExtensionRename: false);
            if (ReplaceSourceRequested is { } handler)
                await handler(request);

            bool IsReplaceSourceProtected(string candidatePath, FileObjectId? candidateId)
            {
                FileObjectId? resolvedId = candidateId ?? FileObjectId.Read(candidatePath);
                if (RenameProtectedCheck?.Invoke(candidatePath, resolvedId) == true)
                    return true;
                List<FileObjectId> protectedIds = [];
                if (targetFileId is { } targetId)
                    protectedIds.Add(targetId);
                if (_session.PendingOpenFileId is { } pendingId)
                    protectedIds.Add(pendingId);
                return ImageExtensionRenameHelper.IsProtectedTarget(
                    candidatePath,
                    resolvedId,
                    [fullTargetPath, _session.Active?.Path, _session.PendingOpenPath],
                    protectedIds);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        async Task<SourceReplacementService.ImagePrecheckDetails> PrecheckAsync(string candidatePath, CancellationToken token)
        {
            if (_sourceReplacementPrecheck is { } injected)
            {
                var (injectedStamp, injectedFileId, injectedError) = await injected(candidatePath, token);
                return new SourceReplacementService.ImagePrecheckDetails(injectedStamp, injectedFileId, injectedError, null);
            }

            return await SourceReplacementService.PrecheckImageDetailedAsync(
                _ftifCodec, new TraceSerializer(), _ftifLimits, candidatePath, token);
        }
    }

    internal async Task ExportMtifAsync(string path)
    {
        if (_closed || _exporting)
            return;

        _exporting = true;
        var ct = _windowLifetime.Token;
        using var interactionGuard = BeginInteractionGuard();
        try
        {
            var service = _mtifExport ?? CreateFallbackMtifExportService();
            var result = await service.ExportPathAsync(path, ct);
            if (ct.IsCancellationRequested)
                return;

            switch (result)
            {
                case MtifExportOutcome.Failed failure:
                    {
                        string target = failure.TargetPath ?? path;
                        string message = string.Format(CultureInfo.CurrentCulture, ExportFailedFormat, target, failure.UserMessage);
                        ReportBrowserError(message);
                        if (IsVisible)
                            await MtifDialogs.ShowFailureAsync(this, Strings.Mtif_ExportFailedTitle, message, ct);
                        ShowFailure(FileOutcomeToasts.ExportFailed(target, failure.UserMessage));
                        break;
                    }
                case MtifExportOutcome.Exported exported:
                    {
                        string notice = string.Format(CultureInfo.CurrentCulture, MtifExportSucceededFormat, exported.TargetPath);
                        ShowStatusNotice(notice);
                        Toast.ShowResult(FileOutcomeToasts.Exported(exported.TargetPath));
                        break;
                    }
            }
        }
        finally
        {
            _exporting = false;
        }
    }

    private MtifExportService CreateFallbackMtifExportService()
    {
        var traceSerializer = new TraceSerializer();
        return new MtifExportService(
            new DocumentOperationGate(),
            new NoActiveSaveSession(),
            new EmptyMtifExportSource(),
            new MtifDialogs(this),
            _ftifCodec,
            traceSerializer,
            new MtifSerializer(traceSerializer),
            _ftifLimits);
    }

    private sealed class NoActiveSaveSession : ISaveSession
    {
        public SaveSession? Active => null;
        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp) { }
    }

    private sealed class EmptyMtifExportSource : IMtifExportSource
    {
        public string? GetExportBlockReason() => null;
        public MtifActiveExportSnapshot? CaptureActiveSnapshot(Guid sessionId) => null;
    }

    internal async Task CopyImageAsync(string path)
    {
        if (_closed || _windowLifetime.IsCancellationRequested || _imageCopy.IsBusy)
            return;

        using var interactionGuard = BeginInteractionGuard();
        var ct = _windowLifetime.Token;
        var result = await _imageCopy.CopyAsync(
            path,
            () => Clipboard,
            () => !_closed && !_windowLifetime.IsCancellationRequested,
            ct);
        if (ct.IsCancellationRequested)
            return;

        switch (result)
        {
            case BrowserImageCopyOutcome.Succeeded succeeded:
                Toast.ShowResult(new ToastContent
                {
                    Title = Strings.Browser_CopyImageSucceeded,
                    Text = Path.GetFileName(succeeded.Path),
                    Detail = succeeded.Path,
                    Icon = EditorIcons.Success,
                    Tone = ToastTone.Success,
                    Duration = FileOutcomeToasts.StandardDuration
                });
                break;
            case BrowserImageCopyOutcome.Failed failure:
                ReportBrowserError(failure.UserMessage);
                break;
        }
    }

    internal async Task ExportTileAsync(string path, bool quick)
    {
        if (_closed || _exporting)
            return;

        _exporting = true;
        var ct = _windowLifetime.Token;
        using var interactionGuard = BeginInteractionGuard();
        try
        {
            int jpegQuality = _settingsModel?.ExportJpegQuality ?? ExportSettings.DefaultJpegQuality;
            var result = await _export.ExportAsync(path, quick, jpegQuality, ct, quickFormat: _settingsModel?.QuickExportFormat);
            if (ct.IsCancellationRequested)
                return;

            if (result is SaveOutcome.Failed failure)
            {
                string target = failure.TargetPath ?? path;
                string message = string.Format(Strings.Browser_ExportFailedFormat, target, failure.DialogMessage);
                // 窗口可能已经隐藏（快速导出后进入编辑器）：失败必须走共享提示条，不能只写状态栏。
                ReportBrowserError(message);
                // 窗口可见时先给出失败对话框；提示条等对话框关掉再计时，免得对着被遮住的窗口消失。
                if (IsVisible)
                    await BrowserExportDialogs.ShowFailureAsync(this, message, ct);
                ShowFailure(FileOutcomeToasts.ExportFailed(target, failure.UserMessage));
            }
            else if (result is SaveOutcome.ExportedOnly exported)
            {
                EditorDiagnostics.Report(EditorDiagnosticLevel.Information, nameof(BrowserWindow),
                    () => Strings.Diagnostics_BrowserExport,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "exported", path, exported.Path));
                if (Path.GetDirectoryName(exported.Path) is { } exportedDirectory)
                    RefreshListedFolderAfterExport(exportedDirectory);
                // D143：成功文案走一次性状态提示，不进入读中错误的保留规则。
                ShowStatusNotice(string.Format(Strings.MainViewModel_ExportedToPathFormat, exported.Path, string.Empty));
                // 状态栏留一份记录；结果提示与编辑器的导出使用同一套说法。
                Toast.ShowResult(FileOutcomeToasts.Exported(exported.Path));
            }
        }
        finally
        {
            _exporting = false;
        }
    }

    internal ValueTask<BitmapLease> LoadThumbnailAsync(ThumbnailKey key, long generation, CancellationToken ct)
    {
        if (key.TargetEdge != _targetEdge)
            throw new OperationCanceledException();

        return _thumbnails.GetAsync(key, generation, ct);
    }

    internal void OnThumbnailFinished(string path, long generation, int targetEdge)
    {
        if (!_closed && !_suspended && targetEdge == _targetEdge &&
            _model.Published.IsValid && _model.Published.Generation == generation && _finishedThumbnails.Add(path))
        {
            UpdateProgress();
        }
    }

    private void UpdateProgress()
    {
        // 详细信息视图不加载缩略图，没有进度可报。
        int count = IsDetailsView ? 0 : _model.Published.Files.Count;
        ThumbnailProgress.Text = count > 0
            ? string.Format(Strings.Browser_ThumbnailProgress, CountFinishedVisibleThumbnails(), count) : string.Empty;
    }
}

/// <summary>浏览排序、分组、视图、缩略图大小和左右栏布局的设置投影；<see cref="PreviewWidth"/> 只为旧设置键的兼容读写保留，布局只读 <see cref="PreviewHeight"/>。</summary>
public sealed record BrowserDisplayOptions(BrowserSortKey SortKey = BrowserSortKey.FileName,
    bool SortDescending = false, bool GroupByFormat = false, BrowserViewMode View = BrowserViewMode.Thumbnails,
    int ThumbnailSize = 1, bool PreviewCollapsed = false, double PreviewWidth = 420,
    double PreviewHeight = WindowGroupSettings.DefaultPreviewHeight, bool ActualSize = false,
    double DirectoryWidth = WindowGroupSettings.DefaultDirectoryWidth);
