using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Tiff;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Settings;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.App;

internal sealed class DesktopWindows : IDocumentSwitchHost, ITransferHost, IDisposable
{
    private static readonly CompositeFormat FolderUnreadableFormat = CompositeFormat.Parse(Strings.Browser_FolderUnreadable);
    private static readonly CompositeFormat MtifImportSucceededFormat = CompositeFormat.Parse(Strings.Mtif_ImportSucceededFormat);
    private static readonly CompositeFormat MtifExportSucceededFormat = CompositeFormat.Parse(Strings.Mtif_ExportSucceededFormat);
    private static readonly CompositeFormat ReplaceSourceSucceededFormat = CompositeFormat.Parse(Strings.ReplaceSource_SucceededFormat);
    private static readonly CompositeFormat AssociationStatusFailedFormat = CompositeFormat.Parse(Strings.Association_StatusFailed);
    private static readonly CompositeFormat AssociationStatusIncompleteFormat = CompositeFormat.Parse(Strings.Association_StatusIncomplete);
    private static readonly CompositeFormat QueueHeldFormat = CompositeFormat.Parse(Strings.Workflow_QueueHeldFormat);

    ImageSessionService ITransferHost.TransferSession => _session;
    private sealed record Work(
        NavigationReason Reason,
        string? Path,
        Guid? Source,
        TaskCompletionSource Completion,
        ReplaceSourceRequest? ReplaceRequest = null,
        FilterResultQueue? Queue = null);

    private readonly Action _exit;
    private readonly InstanceBroker? _instances;
    private readonly ISettingsStore _settingsStore;
    private readonly FileEditorDiagnosticsSink _diagnostics;
    private readonly EditorSaveDialogs _dialogs;
    private readonly LeaveDocumentConfirmation _leaveConfirmation;
    private readonly DocumentSwitchService _switch;
    private string? _originalSourcePath;
    private HashSet<string> _protectedSourcePaths = new(SaveFileTransaction.PathComparer);
    private HashSet<FileObjectId> _protectedSourceIds = [];
    private bool _hasUnknownProtectedSource;
    private FileObjectId? _activeFileId;
    private readonly ImageSessionService _session = new();
    private readonly BrowserWindow _browser;
    private readonly EditorWindow _editor;
    private readonly WindowPlacementTracker _browserPlacement;
    private readonly Channel<Work> _commands = Channel.CreateUnbounded<Work>(
        new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly AppSettings _settings;
    private readonly BatchConversionService _batchConversion;
    private readonly IBatchConversionDialogs _batchDialogs;
    private readonly MtifExportService _mtifExport;
    private readonly MtifImportService _mtifImport;
    private readonly SourceReplacementService _sourceReplacement;
    private readonly Action<Window> _activateWindow;
    private BatchConversionSettings _batchConversionSettings;
    private Task _batchConversionTask = Task.CompletedTask;
    private readonly SettingsPanel _browserSettings;
    private readonly FileAssociationService? _fileAssociations;
    private readonly SemaphoreSlim _fileAssociationGate = new(1, 1);
    private bool _registerFileAssociations;
    private bool _shuttingDown;
    private bool _browserClosePending;
    private readonly Queue<SaveOutcome.Committed> _pendingCommits = new();
    /// <summary>筛选结果连续标注队列（D154）：浏览打开时按可见顺序捕获；返回浏览、拖入或其它独立来源打开时释放。</summary>
    private FilterResultQueue? _queue;
    private FilterResultQueue? _openingQueue;
    private CancellationTokenSource? _queueSwitch;

    public DesktopWindows(Action exit, InstanceBroker? instances,
        ISettingsStore settingsStore, FileEditorDiagnosticsSink diagnostics, AppSettings settings, string version,
        ISaveDialogs? saveDialogs = null, IBatchConversionDialogs? batchDialogs = null,
        Action<Window>? activateWindow = null)
    {
        _exit = exit;
        _instances = instances;
        _settingsStore = settingsStore;
        _diagnostics = diagnostics;
        _settings = settings;
        _batchConversionSettings = settings.BatchConversion;
        _batchDialogs = batchDialogs ?? new BatchConversionDialogs();
        _activateWindow = activateWindow ?? Activate;
        _diagnostics.LogLevel = settings.LogLevel;

        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        _batchConversion = new BatchConversionService(limits, codec);
        var serializer = new TraceSerializer();
        var importer = new ImageImportDispatcher(codec, serializer, limits);
        var toast = new ToastService();
        _browser = new BrowserWindow(_session, importer) { Toast = toast };
        _browser.SuspendBrowsing();
        _editor = new EditorWindow(DesktopSettings.CreateEditorOptions(settings), applyTheme: false, toast);
        _browserSettings = new SettingsPanel { DataContext = _editor.Model };
        _browser.ConfigureSettings(_browserSettings, _editor.Model);
        _browserSettings.SetBuildInfo(version, typeof(DesktopWindows).Assembly);
        _browser.ThumbnailSizeChanged += () => _ = SaveSettingsAsync();
        _browser.DisplayChanged += () => _ = SaveSettingsAsync();
        _dialogs = new EditorSaveDialogs(_editor);
        _leaveConfirmation = new LeaveDocumentConfirmation(_editor);
        var workspace = _editor.Workspace;
        workspace.SetSettingsBuildInfo(version, typeof(DesktopWindows).Assembly);
        foreach (var panel in new[] { _browserSettings, workspace.EmbeddedSettings })
        {
            panel.SetLogLevel(_diagnostics.LogLevel);
            panel.LogLevelChanged += OnLogLevelChanged;
        }
        _fileAssociations = CreateFileAssociations();
        _registerFileAssociations = settings.RegisterFileAssociations;
        foreach (var panel in new[] { _browserSettings, workspace.EmbeddedSettings })
        {
            panel.FileAssociationToggleChanged += OnFileAssociationToggleChanged;
            if (_fileAssociations is not null)
                panel.SetFileAssociationState(_registerFileAssociations, Strings.Association_StatusPending);
        }
        workspace.SidebarPreferencesChanged += (_, _) => _ = SaveSettingsAsync();
        var capture = workspace.CreateSessionDocumentCapture(this, () => _session.Active is not null,
            workspace.TryCommitActiveEditAsync, serializer, limits);
        var gate = new DocumentOperationGate();
        workspace.ConfigureDocumentCopy(ct => gate.CaptureCompositeAsync(this, capture, ct));
        var save = new SaveService(gate, this, saveDialogs ?? _dialogs, capture, codec, serializer, limits,
            version, () => _editor.Model.ExportJpegQuality, workspace.LockPersistenceEditing)
        {
            OnQueuePathConflict = () => ExitFilterQueue(Strings.Workflow_QueueExitedDuplicate),
            IsReservedQueuePath = path => _queue is { } queue && !PathEquals(queue.CurrentPath, path) &&
                queue.Paths.Contains(path, ImageSessionService.PathComparer),
            ProtectedSourceIdsProvider = () => _protectedSourceIds.Count > 0 ? _protectedSourceIds.ToArray() : [],
            HasUnknownProtectedSourceProvider = () => _hasUnknownProtectedSource
        };
        var mtifSerializer = new MtifSerializer(serializer);
        var mtifDialogs = new MtifDialogs(_editor);
        var browserMtifDialogs = new MtifDialogs(_browser);
        _mtifExport = new MtifExportService(gate, this,
            workspace.CreateSessionMtifExportSource(this),
            browserMtifDialogs, codec, serializer, mtifSerializer, limits);
        var editorMtifExport = new MtifExportService(gate, this,
            workspace.CreateSessionMtifExportSource(this),
            mtifDialogs, codec, serializer, mtifSerializer, limits);
        _mtifImport = new MtifImportService(gate,
            workspace.CreateSessionMtifImportTarget(this),
            mtifDialogs, mtifSerializer, serializer, limits);
        _sourceReplacement = new SourceReplacementService(gate,
            workspace.CreateSourceReplacementTarget(
                this,
                onSourceIdentityUsed: (path, fileId) =>
                {
                    var nextPaths = new HashSet<string>(_protectedSourcePaths, SaveFileTransaction.PathComparer)
                    {
                        Path.GetFullPath(path)
                    };
                    _protectedSourcePaths = nextPaths;
                    if (fileId is { } id)
                    {
                        var nextIds = new HashSet<FileObjectId>(_protectedSourceIds) { id };
                        _protectedSourceIds = nextIds;
                    }
                    else
                    {
                        _hasUnknownProtectedSource = true;
                    }
                }),
            mtifDialogs, codec, serializer, limits);
        _browser.ConfigureMtifExport(_mtifExport);
        _browser.ConfigureSourceReplacement(browserMtifDialogs);
        _browser.RenameProtectedCheck = IsRenameProtectedPath;
        _browser.ReplaceSourceRequested = EnqueueReplaceSourceAsync;
        _editor.ConfigureMtifDrop(path => HandleMtifImportAsync(_mtifImport.ImportAsync(path, _stop.Token)));
        _editor.Model.ConfigureMtif(
            () => HandleMtifImportAsync(_mtifImport.PickAndImportAsync(_stop.Token)),
            () => HandleMtifExportAsync(editorMtifExport),
            canImport: () => _session.Active is { FlatReadOnly: false },
            canExport: () => _session.Active is { IsFtifProject: true, FlatReadOnly: false, IsDirty: false });
        _editor.Model.ConfigureReplaceSource(
            () => HandleReplaceSourceAsync(_sourceReplacement.PickAndReplaceAsync(_stop.Token)),
            canReplace: () => _session.Active is { FlatReadOnly: false });
        _switch = new DocumentSwitchService(this, save, importer);
        _editor.Model.ConfigurePersistence(save, _switch, () => ((ISaveSession)this).Active,
            message => _dialogs.ShowFailureAsync(Strings.Toast_SaveFailed, message, _stop.Token),
            () => EnqueueAsync(NavigationReason.CloseEditor, null));
        workspace.DocumentRevisionChanged += revision =>
        {
            if (_session.Active is { } active)
                _session.TrackEditorRevision(active.Id, revision);
        };
        EditorDiagnostics.ObserveEditorActions(workspace, _editor.Model, _session);
        _browserPlacement = new WindowPlacementTracker(_browser);

        _editor.ConfigureNavigation((reason, path) => EnqueueAsync(reason, path));
        _editor.BatchConversionRequested += OnBatchConversionRequested;
        _editor.FilterQueueExitRequested += OnFilterQueueExitRequested;
        _browser.EditRequested = (path, dropped) => EnqueueBrowserEditAsync(path, dropped);
        _browser.VisibleConversionRequested += ShowBrowserBatchConversionAsync;
        _browser.FolderRequested = path => EnqueueAsync(NavigationReason.OpenFolder, path);
        _browser.Closing += OnBrowserClosing;
        _session.Changed += UpdateNavigation;
        _session.Committed += OnCommitted;
    }

    public async Task RunAsync(string? initialPath, IReadOnlyList<string>? startupNotices = null)
    {
        try
        {
            _browserPlacement.Restore(_settings.Windows.Browser);
            _browser.DisplayOptions = DesktopSettings.GetBrowserDisplay(_settings);
            ApplyTheme();
            _editor.Model.PropertyChanged += OnEditorSettingChanged;

            if (initialPath is not null)
            {
                await ExecuteSafelyAsync(NavigationReason.OpenFile, initialPath, null);
            }
            else
            {
                ShowBrowser();
                await OpenStartupFolderAsync();
            }

            foreach (string notice in startupNotices ?? [])
                Report(notice);

            _ = ApplyFileAssociationsAsync();
            // The lifetime owns the two pumps until explicit shutdown completes.
            await Task.WhenAll(ProcessCommandsAsync(), ProcessInstanceRequestsAsync());
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose() => _stop.Dispose();

    internal Task EnqueueAsync(NavigationReason reason, string? path, FilterResultQueue? queue = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid? source = reason is NavigationReason.Previous or NavigationReason.Next ? _session.Active?.Id : null;
        if (source.HasValue)
            queue = _queue;
        if (!_commands.Writer.TryWrite(new Work(reason, path, source, completion, Queue: queue)))
        {
            completion.SetResult();
        }
        return completion.Task;
    }

    /// <summary>浏览窗打开：在 UI 线程按当前可见顺序捕获筛选结果队列后进入串行命令；拖入是独立来源，不建队列。</summary>
    private Task EnqueueBrowserEditAsync(string path, bool dropped) =>
        EnqueueAsync(dropped ? NavigationReason.Drop : NavigationReason.OpenFromBrowser, path,
            dropped ? null : _browser.CaptureFilterResultQueue(path));

    internal Task EnqueueReplaceSourceAsync(ReplaceSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_commands.Writer.TryWrite(new Work(NavigationReason.OpenFromBrowser, request.TargetFtifPath, null, completion, request)))
        {
            completion.SetResult();
        }
        return completion.Task;
    }

    private async Task ProcessCommandsAsync()
    {
        await foreach (var work in _commands.Reader.ReadAllAsync())
        {
            try
            {
                if (!_shuttingDown)
                {
                    if (work.ReplaceRequest is { } replaceRequest)
                        await ExecuteReplaceSourceSafelyAsync(replaceRequest);
                    else
                        await ExecuteSafelyAsync(work.Reason, work.Path, work.Source, work.Queue);
                }
            }
            finally
            {
                work.Completion.SetResult();
            }
        }
    }

    private async Task ExecuteReplaceSourceSafelyAsync(ReplaceSourceRequest request)
    {
        try
        {
            bool alreadyOpen = _session.Active is { FlatReadOnly: false } existing &&
                               ImageSessionService.SamePath(existing.Path, request.TargetFtifPath);
            if (!alreadyOpen)
            {
                if (request.TargetFileId is { } expectedBeforeOpen)
                {
                    var currentId = await Task.Run(() => FileObjectId.Read(request.TargetFtifPath), _stop.Token);
                    if (currentId != expectedBeforeOpen)
                    {
                        Report(Strings.ReplaceSource_TargetFileChanged);
                        return;
                    }
                }

                await ExecuteAsync(NavigationReason.OpenFromBrowser, request.TargetFtifPath, null);
            }
            else
            {
                if (!_editor.IsVisible)
                    _editor.Show();
                _activateWindow(_editor);
                _editor.FocusCanvas();
            }

            if (_session.Active is not { FlatReadOnly: false } opened ||
                !ImageSessionService.SamePath(opened.Path, request.TargetFtifPath))
            {
                // Navigation was cancelled, failed, or opened read-only; one-shot request is discarded.
                return;
            }

            if (request.TargetFileId is { } expectedAfterOpen)
            {
                var openedId = await Task.Run(() => FileObjectId.Read(opened.Path), _stop.Token);
                if (openedId != expectedAfterOpen)
                {
                    _editor.ReportNavigationStatus(Strings.ReplaceSource_TargetFileChanged);
                    _editor.Model.ShowNotification(Strings.ReplaceSource_TargetFileChanged, Presentation.Theming.EditorIcons.Warning);
                    return;
                }
            }

            await HandleReplaceSourceAsync(_sourceReplacement.ReplaceWithPathAsync(
                request.NewSourcePath, request.NewSourceStamp, request.NewSourceFileId,
                request.AllowExtensionRename, _stop.Token));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            EditorServices.ReportError(nameof(DesktopWindows), Strings.Diagnostics_ReplaceSource, ex);
            Report(ex.Message);
        }
    }

    private async Task ProcessInstanceRequestsAsync()
    {
        if (_instances is null)
        {
            return;
        }

        try
        {
            await foreach (var request in _instances.Incoming.ReadAllAsync(_stop.Token))
            {
                InstanceForegroundReport.ReportGrant(request.Foreground);
                await EnqueueAsync(NavigationReason.Pipe, request.Path);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    private async Task ExecuteSafelyAsync(NavigationReason reason, string? path, Guid? source, FilterResultQueue? queue = null)
    {
        try
        {
            await ExecuteAsync(reason, path, source, queue);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            EditorServices.ReportError(nameof(DesktopWindows), $"窗口操作失败（{reason}）。", ex);
            if (!_editor.IsVisible && !_browser.IsVisible)
            {
                await RecoverBrowserAsync(path);
            }
            Report(path is null ? ex.Message : $"无法读取“{path}”：{ex.Message}");
        }
    }

    private async Task ExecuteAsync(NavigationReason reason, string? path, Guid? source, FilterResultQueue? queue = null)
    {
        if (reason == NavigationReason.Pipe)
        {
            // 无参请求只求把程序带回前台：浏览模式开着全屏或到头确认框时激活它们，而不是把浏览窗盖到全屏窗之上。
            // 带文件路径的请求照旧先提前浏览窗，再走下面的导航。
            Window? activationTarget = _editor.IsVisible
                ? _editor
                : _browser.IsVisible ? (path is null ? _browser.GetActivationTarget() : _browser) : null;
            if (activationTarget is not null)
            {
                _activateWindow(activationTarget);
                InstanceForegroundReport.ReportActivationOutcome(activationTarget);
            }
            if (path is null || await IsAlreadyOpenAsync(path))
            {
                return;
            }
        }

        if (reason == NavigationReason.RefreshFolder)
        {
            await RefreshActiveFolderAsync(path);
            return;
        }

        if (reason is NavigationReason.Previous or NavigationReason.Next)
        {
            if (_session.Active is not { } current || current.Id != source || !ReferenceEquals(queue, _queue))
            {
                return;
            }

            path = ResolveNeighbor(reason == NavigationReason.Previous ? -1 : 1, current);
            if (path is null)
            {
                return;
            }
        }

        if (reason == NavigationReason.Drop && path is null)
        {
            Report(ProductInfo.SingleImageUsage);
            return;
        }

        if (reason == NavigationReason.CloseEditor && !_editor.IsVisible)
        {
            return;
        }

        if (path is not null && MtifFormat.IsMtifPath(path))
        {
            await OpenMtifFromExplorerAsync(path);
            return;
        }

        _editor.ReportNavigationStatus(null);
        var switchReason = Enum.Parse<SwitchReason>(reason.ToString());
        using var lifetime = queue is not null && reason is NavigationReason.Previous or NavigationReason.Next
            ? CancellationTokenSource.CreateLinkedTokenSource(_stop.Token) : null;
        _openingQueue = reason == NavigationReason.OpenFromBrowser ? queue : null;
        _queueSwitch = lifetime;
        SwitchResult result;
        try
        {
            result = await _switch.RequestSwitchAsync(path, switchReason, lifetime?.Token ?? _stop.Token);
        }
        finally
        {
            _queueSwitch = null;
            _openingQueue = null;
        }
        if (result == SwitchResult.Applied)
        {
            // 队列位置只在候选文档 Applied 且安装成功后移动；返回浏览等释放文档的动作同时释放队列（D154）。
            ApplyQueueAfterSwitch(reason, queue);
            if (path is not null && _editor.IsVisible && _session.Active is { } opened)
            {
                // 打开过程中按实际格式更名过：目录内容已变，重读浏览目录并选中新文件（D165）。
                await LocateInBrowserAsync(opened.Path, refresh: !PathEquals(opened.Path, path));
            }
            return;
        }

        if (result == SwitchResult.Failed && reason is NavigationReason.Previous or NavigationReason.Next &&
            path is not null && !await Task.Run(() => File.Exists(path), _stop.Token))
        {
            await RefreshActiveFolderAsync();
        }
        if (_queue is { } held && reason is NavigationReason.Previous or NavigationReason.Next && path is not null)
        {
            // 队列内切换失败、目标丢失或用户取消：不推进也不跳过，状态栏点明停在哪一份并指出退出入口。
            // 更名打开（D165）后目标槽已改记实际路径，提示按队列当前记录的路径报文件名。
            string target = held.NeighborPath(reason == NavigationReason.Previous ? -1 : 1) ?? path;
            _editor.ReportNavigationStatus(string.Format(CultureInfo.CurrentCulture, QueueHeldFormat, Path.GetFileName(target)));
        }
        if (!_editor.IsVisible && !_browser.IsVisible)
            await RecoverBrowserAsync(path);
    }

    /// <summary>队列激活时沿队列快照计算相邻项（身份对不上就退出并拒绝这次过期操作），否则沿当前目录排序；两者共用同一个切换流程。</summary>
    private string? ResolveNeighbor(int step, EditorSession current)
    {
        if (_queue is not { } queue)
        {
            return FindNeighbor(step);
        }

        string? target = queue.ResolveNeighbor(step, current.Path, ImageSessionService.PathComparer, out bool identityLost);
        if (identityLost)
        {
            ExitFilterQueue(Strings.Workflow_QueueExitedIdentity);
            return null;
        }

        return target;
    }

    /// <summary>候选文档 Applied 后同步队列：浏览打开绑定本次捕获的队列，队列内切换按安装路径确认位置，其它来源释放旧队列。</summary>
    private void ApplyQueueAfterSwitch(NavigationReason reason, FilterResultQueue? requested)
    {
        if (_session.Active is not { } installed)
        {
            ExitFilterQueue(notice: null);
            return;
        }

        var comparer = ImageSessionService.PathComparer;
        switch (reason)
        {
            case NavigationReason.OpenFromBrowser when requested is { } captured:
                if (captured.TryConfirmInstalled(0, installed.Path, comparer) == FilterQueueTrackOutcome.Tracked)
                {
                    _queue = captured;
                    UpdateNavigation();
                }
                else
                {
                    // 安装路径不在来源目录或与队列其他条目重复：按普通打开处理，不建队列。
                    ExitFilterQueue(notice: null);
                }

                return;
            case NavigationReason.Previous or NavigationReason.Next when _queue is { } queue:
                if (queue.TryConfirmInstalled(reason == NavigationReason.Previous ? -1 : 1, installed.Path, comparer) ==
                    FilterQueueTrackOutcome.Tracked)
                {
                    UpdateNavigation();
                    return;
                }

                ExitFilterQueue(Strings.Workflow_QueueExitedIdentity);
                return;
            default:
                // 直接打开、管道、拖入、返回浏览、打开目录等独立来源沿用既有目录导航，旧队列释放。
                ExitFilterQueue(Strings.Workflow_QueueExited);
                return;
        }
    }

    /// <summary>释放队列并恢复当前文档所属目录的普通导航；没有队列时什么都不做。</summary>
    private void ExitFilterQueue(string? notice)
    {
        if (_queue is null)
        {
            return;
        }

        _queue = null;
        _queueSwitch?.Cancel();
        UpdateNavigation();
        if (notice is not null)
        {
            _editor.ReportNavigationStatus(notice);
        }
    }

    /// <summary>编辑状态栏「退出队列」：只恢复普通导航，文档、脏状态与撤销栈都不动，也不经过文档切换闸门；进行中的切换完成时发现队列已释放就不再移动位置。</summary>
    private void OnFilterQueueExitRequested(object? sender, EventArgs e) => ExitFilterQueue(Strings.Workflow_QueueExited);

    /// <summary>升级或另存成功后按实际路径更新队列当前槽；跨目录或与队列其他条目重复时退出队列并提示。</summary>
    private void TrackCommittedPathInQueue(string path)
    {
        if (_queue is null)
        {
            return;
        }

        switch (_queue.TryRelocate(path, ImageSessionService.PathComparer))
        {
            case FilterQueueTrackOutcome.Tracked:
                return;
            case FilterQueueTrackOutcome.OutsideDirectory:
                ExitFilterQueue(Strings.Workflow_QueueExitedCrossFolder);
                return;
            default:
                ExitFilterQueue(Strings.Workflow_QueueExitedDuplicate);
                return;
        }
    }

    async Task<ExtensionRenameOutcome> IDocumentSwitchHost.ConfirmExtensionRenameAsync(
        ExtensionMismatchException mismatch, CancellationToken ct)
    {
        if (!HasVisibleWindow)
            ShowBrowser();
        Window owner = _editor.IsVisible ? _editor : _browser;
        var outcome = await EditorSaveDialogs.ConfirmExtensionRenameAsync(owner, mismatch, IsRenameProtectedPath,
            forReplaceSource: false, ct, target =>
            {
                if ((_openingQueue ?? _queue) is not { } current || !current.Paths.Contains(target, ImageSessionService.PathComparer))
                    return false;
                ExitFilterQueue(Strings.Workflow_QueueExitedDuplicate);
                return true;
            });

        // D165：用户确认更名后磁盘上已是新路径，队列里对应的相邻槽立刻改记实际路径；
        // 即使随后打开失败，重试上一张／下一张也能重新定位到更名后的文件。
        if (outcome.Status == ExtensionRenameStatus.Renamed && _queue is { } queue)
            queue.TryTrackRenamedNeighbor(mismatch.SourcePath, outcome.NewPath, ImageSessionService.PathComparer);
        return outcome;
    }

    /// <summary>当前文档、待打开文档与受保护的来源文件（含路径与文件对象 ID）正被本窗口使用，不能被更名。</summary>
    private bool IsRenameProtectedPath(string path, FileObjectId? fileId)
    {
        List<FileObjectId> protectedIds = [.. _protectedSourceIds];
        if (_activeFileId is { } activeId)
            protectedIds.Add(activeId);
        if (_session.PendingOpenFileId is { } pendingId)
            protectedIds.Add(pendingId);
        return ImageExtensionRenameHelper.IsProtectedTarget(
            path,
            fileId ?? FileObjectId.Read(path),
            [_session.Active?.Path, _session.PendingOpenPath, .. _protectedSourcePaths],
            protectedIds);
    }

    SaveSession? ISaveSession.Active => _session.Active is { } active
        ? new SaveSession(active.Id, active.Path, active.IsFtifProject, active.FlatReadOnly, active.Revision,
            active.SavedRevision, new FileStamp(active.OpeningStamp.Length, active.OpeningStamp.LastWriteTimeUtc),
            _originalSourcePath)
        {
            ProtectedSourcePaths = _protectedSourcePaths.Count > 0 ? _protectedSourcePaths.ToArray() : null,
            ActiveFileId = _activeFileId,
            ProtectedSourceIds = _protectedSourceIds.Count > 0 ? _protectedSourceIds.ToArray() : null
        }
        : null;

    void ISaveSession.MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
    {
        _session.MarkCommitted(sessionId, revision, path, new SessionFileStamp(stamp.Length, stamp.LastWriteTimeUtc));
        if (_session.Active is { } active && active.Id == sessionId)
            _activeFileId = FileObjectId.Read(path);
    }

    string? IDocumentSwitchHost.GetSwitchBlockReason() => _editor.Workspace.GetPersistenceBlockReason();

    void IDocumentSwitchHost.ShowSwitchBlocked(string userMessage) => _editor.Model.ShowNotification(userMessage);

    void IDocumentSwitchHost.ShowSaveBlocked(SaveOutcome.Failed failed) =>
        _editor.Model.ShowSaveFailureToast(failed);

    // 离开编辑器前的保存结果先记下来，等切换完成后由还可见的窗口显示（见 FlushPendingCommit）。
    void IDocumentSwitchHost.NotifyCommitted(SaveOutcome.Committed committed) => _pendingCommits.Enqueue(committed);

    void IDocumentSwitchHost.NotifySaveFailed(SaveOutcome.Failed failed) =>
        _editor.Model.ShowSaveFailureToast(failed);

    // 切换没有发生（用户取消、被输入挡下或只读确认被拒绝）：这次离开流程结束，已落盘的保存结果照常显示。
    void IDocumentSwitchHost.NotifyStayed() => FlushPendingCommit();

    Task<bool> IDocumentSwitchHost.TryCommitActiveEditAsync(CancellationToken ct) =>
        _editor.Model.IsModalOpen ? Task.FromResult(false) : _editor.Workspace.TryCommitActiveEditAsync(ct);

    Task<SwitchDecision> IDocumentSwitchHost.ConfirmDirtyAsync(SaveSession active, SwitchReason reason, CancellationToken ct) =>
        _leaveConfirmation.ConfirmAsync(active, reason, ct);

    /// <summary>队列激活时沿队列快照取相邻项，否则沿当前目录排序；上一张、下一张与键盘共用这一个计算。</summary>
    string? IDocumentSwitchHost.ResolveAdjacentPath(string currentPath, SwitchReason reason)
    {
        int step = reason == SwitchReason.Previous ? -1 : 1;
        return _queue is { } queue
            ? queue.ResolveNeighbor(step, currentPath, ImageSessionService.PathComparer, out _)
            : FindNeighbor(step);
    }

    void IDocumentSwitchHost.BeginOpen(string path) => _session.BeginOpen(path);

    void IDocumentSwitchHost.CancelOpen() => _session.CancelOpen();

    async Task<bool> IDocumentSwitchHost.PrepareOpenAsync(ImportedDocument candidate, CancellationToken ct)
    {
        if (!candidate.FlatReadOnly)
            return true;

        if (!_editor.IsVisible && !_browser.IsVisible)
            ShowBrowser();
        return await EditorSaveDialogs.ConfirmReadOnlyAsync(_editor.IsVisible ? _editor : _browser, candidate, ct);
    }

    void IDocumentSwitchHost.Install(ImportedDocument candidate, SwitchReason reason)
    {
        var origin = reason switch
        {
            SwitchReason.Pipe => EntryOrigin.DirectFile,
            SwitchReason.OpenFromBrowser => EntryOrigin.Browser,
            SwitchReason.Drop => _session.Active?.Origin ?? EntryOrigin.Browser,
            _ => _session.Active?.Origin ?? EntryOrigin.DirectFile
        };

        string fullPath = Path.GetFullPath(candidate.Path);
        _session.EnsurePendingOpenMatches(fullPath);
        string? originalSourcePath = candidate.IsFtifProject ? null : fullPath;
        FileObjectId? originalSourceId = candidate.IsFtifProject ? null : candidate.OpeningFileId;
        var nextProtectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
        var nextProtectedIds = new HashSet<FileObjectId>();
        bool nextHasUnknown = false;
        if (originalSourcePath is not null)
        {
            nextProtectedPaths.Add(originalSourcePath);
            if (originalSourceId is { } id)
                nextProtectedIds.Add(id);
            else
                nextHasUnknown = true;
        }

        var stamp = new SessionFileStamp(candidate.OpeningStamp.Length, candidate.OpeningStamp.LastWriteTimeUtc);
        var sessionDoc = new SessionDocument(fullPath, candidate.IsFtifProject, candidate.FlatReadOnly,
            candidate.NeedsCompositeRebuild, stamp);
        string? previousPath = null;
        bool sessionCommitted = false;

        _editor.Workspace.InstallDocument(
            _editor.Model,
            candidate,
            onBeforeStateSwap: (nextRevision, _) =>
            {
                var preparedSession = ImageSessionService.PrepareInstall(sessionDoc, origin, nextRevision);
                // CommitInstall is the last step allowed to fail before swapping Core/Session/VM/protection state.
                previousPath = _session.CommitInstall(preparedSession);
                sessionCommitted = true;

                // Pure reference swap for protection state.
                _protectedSourcePaths = nextProtectedPaths;
                _protectedSourceIds = nextProtectedIds;
                _hasUnknownProtectedSource = nextHasUnknown;
                _originalSourcePath = originalSourcePath;
                _activeFileId = candidate.OpeningFileId;
            });

        // Post-commit notifications and window synchronization: isolate errors so a committed switch always returns Applied.
        if (sessionCommitted)
            RunPostCommit("通知文档会话切换状态失败。", () => _session.NotifyInstalled(previousPath, fullPath));
        RunPostCommit("更新最近文件列表失败。", () => _editor.Model.AddRecentImageFile(fullPath));
        RunPostCommit("保存最近目录设置失败。", () => _ = SaveSettingsAsync(Path.GetDirectoryName(fullPath)));
        RunPostCommit("隐藏浏览窗口失败。", _browser.HideForEditor);
        RunPostCommit("显示编辑窗口失败。", () =>
        {
            if (!_editor.IsVisible)
                _editor.Show();
        });
        RunPostCommit("激活编辑窗口失败。", () => _activateWindow(_editor));
        RunPostCommit("聚焦画布失败。", _editor.FocusCanvas);
        RunPostCommit("更新文档提示失败。", () => _editor.SetDocumentNotice(candidate.FlatReadOnly ? candidate.Notice : null));
        if (!candidate.FlatReadOnly)
            RunPostCommit("更新导航状态失败。", () => _editor.ReportNavigationStatus(candidate.Notice));
        RunPostCommit("显示已提交保存提示失败。", FlushPendingCommit);

        static void RunPostCommit(string message, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(DesktopWindows), message, ex);
            }
        }
    }

    async Task IDocumentSwitchHost.ApplyWindowActionAsync(string? nextPath, SwitchReason reason, CancellationToken ct)
    {
        if (_shuttingDown)
            return;

        bool closeDirectEditor = reason == SwitchReason.CloseEditor && _session.Active?.Origin == EntryOrigin.DirectFile;
        if (closeDirectEditor || reason is SwitchReason.CloseBrowser or SwitchReason.Exit)
        {
            await ShutdownAsync();
            return;
        }

        using var editingLock = _editor.Workspace.LockPersistenceEditing();
        if (reason == SwitchReason.OpenFolder && nextPath is not null &&
            !await _browser.OpenFolderAsync(nextPath, ct))
            throw new IOException(string.Format(CultureInfo.CurrentCulture, FolderUnreadableFormat, nextPath));

        string? lastPath = _session.Active?.Path;
        if (reason != SwitchReason.OpenFolder && lastPath is not null)
        {
            long before = _browser.TransferRevision;
            long navigation = _browser.NavigationGeneration;
            if (!await _browser.RestoreDropAsync(navigation, ct))
                await LocateInBrowserAsync(lastPath, _browser.RefreshOnReturn);
            // 目录枚举已经读过文件清单、但尚未完成时，隐藏的批次可能刚好结算。
            if (before != _browser.TransferRevision && !await _browser.RestoreDropAsync(navigation, ct))
                await LocateInBrowserAsync(lastPath, refresh: true);
        }

        if (_session.Active is not null)
        {
            _editor.ResetDocument();
            _originalSourcePath = null;
            _protectedSourcePaths = new HashSet<string>(SaveFileTransaction.PathComparer);
            _protectedSourceIds = [];
            _hasUnknownProtectedSource = false;
            _activeFileId = null;
            _session.EndSession();
            _editor.Hide();
        }
        ShowBrowser();
        FlushPendingCommit();
        if (reason == SwitchReason.OpenFolder)
            _ = SaveSettingsAsync();
    }

    async Task IDocumentSwitchHost.ShowFailureAsync(string userMessage, CancellationToken ct)
    {
        if (!_editor.IsVisible && !_browser.IsVisible)
            await RecoverBrowserAsync(_session.PendingOpenPath);
        Report(userMessage);
        if (_editor.IsVisible)
        {
            // 先关掉错误对话框再显示保存结果：对话框开着时提示条对着被遮住的窗口计时，关掉时可能已经消失。
            await _dialogs.ShowFailureAsync(Strings.LeaveDocument_ErrorTitle, userMessage, ct);
        }

        FlushPendingCommit();
    }

    /// <summary>
    /// 两个窗口共用同一个提示服务。离开编辑器前保存的结果要等到切换完成后再显示：编辑器里紧接着会出现
    /// 打开下一张的提示，回到浏览窗口则要先等窗口显示出来，否则提示会立刻被顶掉或者对着看不见的窗口计时。
    /// </summary>
    private void FlushPendingCommit()
    {
        // 每一次已落盘的保存各提示一次；上一次切换的结果还在显示时排到它之后，两次结果各自完整停留一次。
        while (_pendingCommits.TryDequeue(out SaveOutcome.Committed? committed))
        {
            _editor.Model.QueueCommittedToast(committed);
        }
    }

    private async Task RefreshActiveFolderAsync(string? committedPath = null)
    {
        string? directory = _session.Active is { } active
            ? Path.GetDirectoryName(active.Path) : _session.Folder.Directory;
        if (!string.IsNullOrEmpty(directory))
        {
            bool refreshed = await _browser.ReloadFolderAsync(directory, _stop.Token);
            if (refreshed && committedPath is not null && _session.Active is { } opened &&
                PathEquals(opened.Path, committedPath))
            {
                _session.SelectInBrowser(committedPath);
            }
            else if (!refreshed && _editor.IsVisible)
            {
                _editor.ReportNavigationStatus($"无法打开文件夹“{directory}”。");
            }
        }
    }

    private async Task LocateInBrowserAsync(string path, bool refresh = false)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (refresh || !PathEquals(_session.Folder.Directory, directory) || IndexOfPath(path) < 0)
        {
            await _browser.OpenFolderAsync(directory, _stop.Token);
        }
        _session.SelectInBrowser(path);
    }

    private string? FindNeighbor(int step)
    {
        if (_session.Active is not { } active)
        {
            return null;
        }
        var paths = _session.Folder.SortedPaths;
        int index = IndexOfPath(active.Path);
        int target = index + step;
        return index >= 0 && target >= 0 && target < paths.Count ? paths[target] : null;
    }

    private int IndexOfPath(string path)
    {
        var paths = _session.Folder.SortedPaths;
        for (int i = 0; i < paths.Count; i++)
        {
            if (PathEquals(paths[i], path))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool PathEquals(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private async Task<bool> IsAlreadyOpenAsync(string path)
    {
        if (_session.Active is not { } active || !PathEquals(path, active.Path))
        {
            return false;
        }
        try
        {
            var stamp = await Task.Run(() => SessionFileStamp.Read(path), _stop.Token);
            return _session.Active?.Id == active.Id && active.OpeningStamp == stamp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void UpdateNavigation()
    {
        var active = _session.Active;
        var queue = active is not null ? _queue : null;
        int index;
        int count;
        if (queue is not null)
        {
            // 队列激活时上一张/下一张沿队列快照推进、首尾不循环，进度按队列位置显示（D154）。
            index = queue.Index;
            count = queue.Count;
        }
        else
        {
            index = active is null ? -1 : IndexOfPath(active.Path);
            count = _session.Folder.SortedPaths.Count;
        }

        _editor.SetNavigationAvailability(index > 0, index >= 0 && index < count - 1);
        _editor.SetActiveDocument(active);
        _editor.SetFilterQueue(active is not null && queue is not null ? (queue.Position, queue.Count) : null);
    }

    private void OnCommitted(string oldPath, string path)
    {
        TrackCommittedPathInQueue(path);
        _editor.Model.ApplyCommittedDocument(path, _session.Active?.IsDirty == true);
        _ = SaveSettingsAsync(Path.GetDirectoryName(path));
        _ = EnqueueAsync(NavigationReason.RefreshFolder, path);
    }

    private void OnEditorSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(_editor.Model.EditorUseSystemTheme) or nameof(_editor.Model.EditorTheme))
            ApplyTheme();

        if (e.PropertyName is nameof(_editor.Model.EditorTheme)
            or nameof(_editor.Model.EditorUseSystemTheme) or nameof(_editor.Model.PropertyPanelCollapsed)
            or nameof(_editor.Model.ExportJpegQuality) or nameof(_editor.Model.QuickExportFormatIndex)
            or nameof(_editor.Model.RecordRecentFiles) or nameof(_editor.Model.RecentImageFiles))
            _ = SaveSettingsAsync();
    }

    /// <summary>启动目录：上次目录（存在时）→ 桌面 → 系统所在分区根。</summary>
    private async Task OpenStartupFolderAsync()
    {
        // 启动目录：上次目录 → 桌面 → 系统所在分区（总是恢复，无配置项）。
        // 核对目录期间用户可能已经自己打开了别处：记下核对前的导航次数，迟到的默认目录让位，不把用户拉回来。
        string? last = _settings.Files.LastFolder;
        long navigation = _browser.NavigationRequests;
        string? folder = await Task.Run(() =>
        {
            if (Directory.Exists(last)) return last;
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            if (Directory.Exists(desktop)) return desktop;
            string root = GetSystemRoot();
            return Directory.Exists(root) ? root : null;
        }, _stop.Token);
        if (folder != null)
            await _browser.OpenFolderUnlessNavigatedAsync(folder, navigation, _stop.Token);
    }

    private static string GetSystemRoot() => OperatingSystem.IsWindows()
        ? Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty
        : "/";


    private void ApplyTheme()
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = _editor.Model.Options.GetThemeVariant();
    }

    private void OnBatchConversionRequested(object? sender, EventArgs e)
    {
        if (!_shuttingDown && _batchConversionTask.IsCompleted)
            _batchConversionTask = RunUiActionAsync(() => ShowBatchConversionAsync(_editor));
    }

    /// <summary>浏览窗的「转换当前可见 FTIF(n)…」：与编辑入口共用同一个批转任务与互斥（上一轮未结束则忽略），owner 为浏览窗（D154）。</summary>
    private Task ShowBrowserBatchConversionAsync(IReadOnlyList<string> paths)
    {
        if (_shuttingDown || !_batchConversionTask.IsCompleted)
            return Task.CompletedTask;
        _batchConversionTask = RunUiActionAsync(() => ShowBatchConversionAsync(_browser, paths));
        return _batchConversionTask;
    }

    private async Task HandleMtifImportAsync(Task<MtifImportOutcome> task)
    {
        var outcome = await task;
        switch (outcome)
        {
            case MtifImportOutcome.Imported imported:
                {
                    string message = string.Format(CultureInfo.CurrentCulture, MtifImportSucceededFormat, imported.AnnotationCount);
                    _editor.ReportNavigationStatus(message);
                    _editor.Model.ShowNotification(message);
                    break;
                }
            case MtifImportOutcome.Failed failed:
                {
                    _editor.ReportNavigationStatus(failed.UserMessage);
                    await MtifDialogs.ShowFailureAsync(_editor, Strings.Mtif_ImportFailedTitle, failed.UserMessage, _stop.Token);
                    break;
                }
        }
    }

    private async Task HandleReplaceSourceAsync(Task<SourceReplacementOutcome> task)
    {
        var outcome = await task;
        switch (outcome)
        {
            case SourceReplacementOutcome.Replaced replaced:
                {
                    string message = string.Format(
                        CultureInfo.CurrentCulture,
                        ReplaceSourceSucceededFormat,
                        Path.GetFileName(replaced.NewSourcePath));
                    _editor.ReportNavigationStatus(message);
                    _editor.Model.ShowNotification(message);
                    break;
                }
            case SourceReplacementOutcome.Failed failed:
                {
                    _editor.ReportNavigationStatus(failed.UserMessage);
                    await MtifDialogs.ShowFailureAsync(_editor, Strings.ReplaceSource_FailedTitle, failed.UserMessage, _stop.Token);
                    break;
                }
        }
    }

    private async Task HandleMtifExportAsync(MtifExportService exportService)
    {
        if (_session.Active is not { } active)
            return;
        if (!await MtifDialogs.ConfirmAnnotationExportAsync(_editor, _stop.Token) ||
            _session.Active?.Id != active.Id)
            return;

        var outcome = await exportService.ExportActiveAsync(active.Id, _stop.Token);
        switch (outcome)
        {
            case MtifExportOutcome.Exported exported:
                {
                    string message = string.Format(CultureInfo.CurrentCulture, MtifExportSucceededFormat, exported.TargetPath);
                    _editor.ReportNavigationStatus(message);
                    _editor.Model.ShowNotification(message);
                    break;
                }
            case MtifExportOutcome.Failed failed:
                {
                    _editor.ReportNavigationStatus(failed.UserMessage);
                    await MtifDialogs.ShowFailureAsync(_editor, Strings.Mtif_ExportFailedTitle, failed.UserMessage, _stop.Token);
                    break;
                }
        }
    }

    /// <summary>批转对话框：编辑入口以编辑窗为 owner、列表初始为空；浏览入口以浏览窗为 owner 并按可见顺序预填，两条入口复用同一任务（D154）。</summary>
    private async Task ShowBatchConversionAsync(Window owner, IReadOnlyList<string>? initialPaths = null)
    {
        var dialog = new BatchConversionDialog(_batchConversion, _batchConversionSettings,
            _editor.Model.ExportJpegQuality,
            () => _session.Active is { IsDirty: true } active ? active.Path : null,
            _batchDialogs, _stop.Token, initialPaths);
        var result = await dialog.ShowAsync(owner);
        var settings = dialog.Settings;
        if (_batchConversionSettings != settings)
        {
            _batchConversionSettings = settings;
            if (!_shuttingDown)
                await SaveSettingsAsync();
        }

        string folder = _session.Folder.Directory;
        if (!_shuttingDown && settings.Location == BatchOutputLocation.InPlace &&
            result is { VerifyOnly: false } && result.Files.Any(file => file.IsSuccess &&
                ImageSessionService.PathComparer.Equals(Path.GetDirectoryName(file.Target), folder)))
            await _browser.ReloadFolderAsync(folder, _stop.Token);
    }

    private async Task SaveSettingsAsync(string? folder = null)
    {
        var snapshot = DesktopSettings.Capture(_settings, _editor.Model.Options, _browser.DisplayOptions,
            _browserPlacement.Snapshot,
            folder ?? (_session.Folder.Directory.Length > 0 ? _session.Folder.Directory : _settings.Files.LastFolder),
            _diagnostics.LogLevel, _registerFileAssociations) with
        { BatchConversion = _batchConversionSettings };
        try
        {
            await _settingsStore.SaveAsync(snapshot, CancellationToken.None);
        }
        catch (Exception ex)
        {
            EditorServices.ReportError(nameof(DesktopWindows), "无法保存设置，本次修改仅在当前会话生效。", ex);
        }
    }

    private async Task RecoverBrowserAsync(string? path)
    {
        ShowBrowser();
        // 核对目录期间用户可能已经自己打开了别处：迟到的恢复目录让位，不把用户拉回来。
        long navigation = _browser.NavigationRequests;
        if (path is not null && Path.GetDirectoryName(path) is { } folder && await Task.Run(() => Directory.Exists(folder), _stop.Token))
        {
            await _browser.OpenFolderUnlessNavigatedAsync(folder, navigation, _stop.Token);
        }
    }

    private void ShowBrowser()
    {
        if (!_browser.IsVisible)
        {
            _browser.Show();
        }
        _activateWindow(_browser);
        _browser.ResumeBrowsing();
    }

    private static void Activate(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
        window.Activate();
    }

    internal EditorWindow Editor => _editor;
    internal BrowserWindow Browser => _browser;

    private void OnLogLevelChanged(object? sender, EditorLogLevel level)
    {
        _diagnostics.LogLevel = level;
        _browserSettings.SetLogLevel(_diagnostics.LogLevel);
        _editor.Workspace.EmbeddedSettings.SetLogLevel(_diagnostics.LogLevel);
        _ = SaveSettingsAsync();
    }

    /// <summary>从资源管理器双击 .mtif：有已打开的图片就导入到当前文档，否则只定位到所在目录并提示。</summary>
    private async Task OpenMtifFromExplorerAsync(string path)
    {
        if (_editor.IsVisible && _session.Active is not null)
        {
            _activateWindow(_editor);
            await HandleMtifImportAsync(_mtifImport.ImportAsync(path, _stop.Token));
            return;
        }
        await RecoverBrowserAsync(path);
        Report(Strings.Mtif_OpenFromExplorerHint);
    }

    private static FileAssociationService? CreateFileAssociations()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        return new FileAssociationService(new WindowsAssociationRegistry(), ProductInfo.TechnicalName, ProductInfo.Name,
            Strings.Association_Description, File.Exists, FileAssociationService.UserIconDirectory, FileAssociationService.InstallIcon);
    }

    private static string ExecutablePath =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ProductInfo.TechnicalName + ".exe");

    /// <summary>按当前设置核对登记（D166）：启用但不一致就登记，停用但仍有残留就撤销，一致时什么都不写。</summary>
    private async Task ApplyFileAssociationsAsync()
    {
        if (_fileAssociations is null)
        {
            return;
        }
        bool locked = false;
        try
        {
            await _fileAssociationGate.WaitAsync(_stop.Token);
            locked = true;
            string exePath = ExecutablePath;
            bool register = _registerFileAssociations;
            AssociationStatus status = await Task.Run(() => _fileAssociations.Probe(exePath), _stop.Token);
            if (register ? status.IsCurrent : !status.HasAnyRegistration)
            {
                ShowFileAssociationStatus(status);
                return;
            }
            foreach (var panel in new[] { _browserSettings, _editor.Workspace.EmbeddedSettings })
            {
                panel.SetFileAssociationFailure(null);
                panel.SetFileAssociationCaption(Strings.Association_StatusPending);
            }
            AssociationChangeSet changes = await Task.Run(() => register ? _fileAssociations.Register(exePath) : _fileAssociations.Unregister(exePath), _stop.Token);
            if (changes.Changed)
            {
                await Task.Run(ShellAssociationNotifier.NotifyShell, _stop.Token);
            }
            if (!changes.Success)
            {
                EditorServices.ReportError(nameof(DesktopWindows), string.Format(CultureInfo.CurrentCulture, AssociationStatusFailedFormat, changes.Failures[0]));
            }
            ShowFileAssociationStatus(await Task.Run(() => _fileAssociations.Probe(exePath), _stop.Token));
            if (!changes.Success)
                foreach (var panel in new[] { _browserSettings, _editor.Workspace.EmbeddedSettings })
                    panel.SetFileAssociationFailure(string.Join(Environment.NewLine, changes.Failures));
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // 关闭中：登记留在原处，下次启动再核对。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EditorServices.ReportError(nameof(DesktopWindows), string.Format(CultureInfo.CurrentCulture, AssociationStatusFailedFormat, ex.Message), ex);
            ShowFileAssociationStatus(_fileAssociations.Probe(ExecutablePath));
            foreach (var panel in new[] { _browserSettings, _editor.Workspace.EmbeddedSettings })
                panel.SetFileAssociationFailure(ex.Message);
        }
        finally
        {
            if (locked)
            {
                _fileAssociationGate.Release();
            }
        }
    }

    private void ShowFileAssociationStatus(AssociationStatus status)
    {
        string caption = !_registerFileAssociations ? Strings.Association_StatusOff
            : !status.IsCurrent ? string.Format(CultureInfo.CurrentCulture, AssociationStatusIncompleteFormat, string.Join("、", status.Formats.Where(f => !f.IsCurrent).Select(f => f.Format.Extension)))
            : status.OtherAppIsDefault ? Strings.Association_StatusOnOtherDefault
            : Strings.Association_StatusOn;
        foreach (var panel in new[] { _browserSettings, _editor.Workspace.EmbeddedSettings })
        {
            panel.SetFileAssociationFailure(null);
            panel.SetFileAssociationCaption(caption);
        }
    }

    private void OnFileAssociationToggleChanged(object? sender, bool enabled)
    {
        _registerFileAssociations = enabled;
        _ = ApplyFileAssociationToggleAsync();
    }

    private async Task ApplyFileAssociationToggleAsync()
    {
        await ApplyFileAssociationsAsync();
        await SaveSettingsAsync();
    }

    internal bool HasVisibleWindow => _editor.IsVisible || _browser.IsVisible;

    internal void Report(string message)
    {
        if (_editor.IsVisible)
        {
            _editor.ReportNavigationStatus(message);
        }
        else
        {
            _browser.ReportBrowserError(message);
        }
    }

    private Task RunUiActionAsync(Func<Task> action) =>
        UiAction.RunAsync(action, nameof(DesktopWindows), Report);

    private void OnBrowserClosing(object? sender, WindowClosingEventArgs e) => _ = RunUiActionAsync(async () =>
    {
        if (_shuttingDown)
        {
            return;
        }

        e.Cancel = true;
        if (!_browserClosePending)
        {
            _browserClosePending = true;
            try
            {
                await EnqueueAsync(NavigationReason.CloseBrowser, null);
            }
            finally
            {
                _browserClosePending = false;
            }
        }
    });

    internal void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (!_shuttingDown)
        {
            e.Cancel = true;
            _ = EnqueueAsync(NavigationReason.Exit, null);
        }
    }

    private async Task ShutdownAsync()
    {
        if (!await _browser.DrainTransferAsync())
        {
            Report(Strings.Transfer_ExitPending);
            return;
        }
        _shuttingDown = true;
        _instances?.StopAccepting();
        _commands.Writer.TryComplete();
        await _stop.CancelAsync();
        await _batchConversionTask;
        await SaveSettingsAsync(_session.Active is { } active ? Path.GetDirectoryName(active.Path) : null);
        await _diagnostics.FlushAsync();

        _editor.BatchConversionRequested -= OnBatchConversionRequested;
        _editor.FilterQueueExitRequested -= OnFilterQueueExitRequested;
        _browser.VisibleConversionRequested -= ShowBrowserBatchConversionAsync;
        _editor.Model.PropertyChanged -= OnEditorSettingChanged;
        _session.Changed -= UpdateNavigation;
        _session.Committed -= OnCommitted;
        // A button or a Closing event may be the source of the request.
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _editor.CloseAfterApproval();
            _browser.Close();
            _exit();
        }, DispatcherPriority.Background);
    }
}
