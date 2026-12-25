using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

public partial class BrowserWindow
{
    private static readonly CompositeFormat TransferConflictMessageFormat = CompositeFormat.Parse(Strings.Transfer_ConflictMessage);

    internal BrowserTransferService TransferService { get; set; } = new();
    internal Func<BrowserTargetDirectory, BrowserTransferDirectory> OpenDirectory { get; set; } = BrowserTransferDirectory.Open;
    private CancellationTokenSource? _transfer;
    private long _transferBatchSeq;
    private long _activeTransferBatchId;
    private bool _transferNeedsConvergence;

    private TaskCompletionSource? _finished;
    private TaskCompletionSource? _editorReturn;
    private CancellationTokenSource? _question;
    private Action? _deferredResult;
    private bool _draining;
    private bool _refreshOnReturn;
    private (long Navigation, string Path, FileObjectId Id)? _returnDrop;

    internal bool HasPendingDirectoryChange => _coordinator.HasPendingDirectoryChange;
    internal bool HasPendingTreeReload => _coordinator.HasPendingTreeReload;
    internal event Action? PendingDirectoryChangeSettledForTest
    {
        add => _coordinator.PendingDirectoryChangeSettledForTest += value;
        remove => _coordinator.PendingDirectoryChangeSettledForTest -= value;
    }
    internal Func<Task>? AfterTreeReloadForTest { get; set; }

    /// <summary>用户导航的代次：打开或切换目录成功后递增，同一目录的重读不计入。</summary>
    internal long NavigationGeneration => _coordinator.NavigationGeneration;

    internal async Task<bool> RestoreDropAsync(long navigation, CancellationToken ct)
    {
        if (_returnDrop is not { } drop || drop.Navigation != navigation) return false;
        _returnDrop = null;
        string directory = Path.GetDirectoryName(drop.Path)!;
        if (await Task.Run(() => FileObjectId.Read(directory), ct) != drop.Id ||
            !await OpenFolderAsync(directory, ct)) return false;
        _session.SelectInBrowser(drop.Path);
        _coordinator.ClearHiddenWriteRefresh();
        return true;
    }

    private CancellationTokenSource StartTransfer()
    {
        _transferNeedsConvergence = false;
        _activeTransferBatchId = ++_transferBatchSeq;
        _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _transfer = new CancellationTokenSource();
    }

    private Task? _cancelling;
    private async Task FinishTransferAsync()
    {
        long batchId = _activeTransferBatchId;
        try
        {
            if (_cancelling != null) await _cancelling;
        }
        finally
        {
            _cancelling = null;
            _transfer = null;
            _activeTransferBatchId = 0;
            var completed = _finished!;
            _finished = null;
            try
            {
                RetireTransferStatus(batchId);
                FlushTransferResult();
            }
            finally { completed.SetResult(); }
        }
    }

    private void CancelTransfer()
    {
        // CancelAsync 立即置位，文件流的取消回调不在 UI 上运行。
        if (_transfer != null) _cancelling ??= _transfer.CancelAsync();
    }

    internal async Task<bool> DrainTransferAsync(TimeSpan? timeout = null)
    {
        _draining = true;
        OnWatchDrainStarted();
        _coordinator.OnDrainStarted();
        if (_finished == null) return true;
        var done = _finished.Task;
        CancelTransfer();
        try { await done.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)); }
        catch (TimeoutException)
        {
            _draining = false;
            OnWatchDrainCancelled();
            _coordinator.Reconcile();
            return false;
        }
        return true;
    }

    internal void HideForEditor()
    {
        if (_transfer != null)
        {
            _refreshOnReturn = true;
            _editorReturn ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            _question?.Cancel();
            DropMenu?.Close();
        }
        SuspendBrowsing();
        Hide();
    }

    internal bool RefreshOnReturn => _refreshOnReturn;
    internal long TransferRevision { get; private set; }

    private void ResumeTransfer()
    {
        _returnDrop = null;
        _refreshOnReturn = false;
        _editorReturn?.TrySetResult();
        _editorReturn = null;
        FlushTransferResult();
        _coordinator.Reconcile();
    }

    // 目录释放也是批次的一部分。公布结果和选中项时应已能立即粘贴重试。
    private void FlushTransferResult()
    {
        if (_transfer != null || _editorReturn != null || !IsVisible) return;
        var result = _deferredResult;
        _deferredResult = null;
        if (!_closed && !_draining) result?.Invoke();
    }

    private void Present(Action show)
    {
        if (!_closed && !_draining) _deferredResult += show;
    }

    // D143：传输错误入队时即登记公布顺序，公布时沿用该顺序。公布时若其后已报告新的操作错误，保留新错误；
    // 多条排队的传输错误按入队顺序依次公布，最终显示最后一条，与可见时逐条覆盖的结果一致。
    // 该批次的结果通知（提示框、选中项与重试入口）与收尾逻辑不受影响。
    private void TransferError(string message)
    {
        long queuedSeq = ++_nonCountStatusSeq;
        Present(() => FlushTransferError(message, queuedSeq));
    }

    private void FlushTransferError(string message, long queuedSeq)
    {
        if (_statusKind == StatusBarKind.OperationError && _operationErrorSeq > queuedSeq)
        {
            return;
        }

        _statusKind = StatusBarKind.OperationError;
        _statusTransferBatchId = 0;
        _statusNoticeReadId = 0;
        _statusNoticeText = null;
        _operationErrorPinnedReadId = _coordinator.ActiveBlockingReadId;
        _operationErrorText = message;
        _operationErrorSeq = queuedSeq;
        StatusText.Text = message;
    }

    private sealed record HoverRequest(TransferItem[] Files, string Directory, TransferMode Mode,
        (string? Active, string? Pending) Protected);
    private HoverRequest? _hover;
    private CancellationTokenSource? _hoverLifetime;
    private TransferMode? _effect;
    private (string Path, string Directory, TransferMode Mode, (string? Active, string? Pending) Protected)? _blockedDrop;

    private void ClearHover()
    {
        _hoverLifetime?.Cancel();
        _hoverLifetime?.Dispose();
        _hoverLifetime = null;
        _hover = null;
    }

    // OLE 要求同步返回光标。先按路径给出意图，后台解析物理别名，松手仍从头预检。
    private TransferMode? HoverEffect(HoverRequest request)
    {
        if (_hover == request) return _effect;
        ClearHover();
        _hover = request;
        var (files, directory, mode, paths) = request;
        bool Listed(string path) => ImageSessionService.PathComparer.Equals(path, paths.Active) ||
            ImageSessionService.PathComparer.Equals(path, paths.Pending);
        _effect = files is [{ Path: { } source }] && _blockedDrop == (source, directory, mode, paths)
            ? null : new BrowserTransferService().Hover(files, directory, mode, Listed, new(pathsOnly: true));
        _hoverLifetime = new();
        _ = RunUiActionAsync(() => ResolveHoverAsync(request, _hoverLifetime.Token));
        return _effect;
    }

    private async Task ResolveHoverAsync(HoverRequest request, CancellationToken ct)
    {
        var service = TransferService;
        var effect = await Task.Run(() =>
        {
            var cache = new BrowserHoverCache { Cancellation = ct };
            var editor = new Dictionary<string, BrowserFileLocation>(ImageSessionService.PathComparer);
            BrowserFileLocation Locate(string path) => cache.FindCandidate(path) ?? BrowserFileLocation.Cached(path, editor);
            bool Protected(string path) => BrowserFileLocation.SameFile(path, request.Protected.Active, Locate) ||
                BrowserFileLocation.SameFile(path, request.Protected.Pending, Locate);
            return service.Hover(request.Files, request.Directory, request.Mode, Protected, cache);
        }, ct);
        if (ReferenceEquals(request, _hover))
        {
            _blockedDrop = null;
            _effect = effect;
        }
    }

    private DispatcherOperation? _dragLeave;
    private bool _rightDrag;
    private IDataTransfer? _dragData;
    private TransferItem[] _dragItems = [];
    internal IExternalTransferPlatform TransferPlatform { get; set; } = new ExternalTransferPlatform();
    internal ContextMenu? DropMenu { get; private set; }

    internal bool CanTransfer => !_closed && !_draining && !_suspended && _model.Published.IsValid &&
        _transfer == null && !_settingsOpen && Path.IsPathFullyQualified(_session.Folder.Directory);

    private void ResetDrag()
    {
        _dragLeave?.Abort();
        _dragLeave = null;
        ClearHover();
        ReleaseDragGuard();
        _rightDrag = false;
        _dragData = null;
        _dragItems = [];
    }

    private static TransferItem FileItem(IStorageItem? item) => new(item?.TryGetLocalPath(), item is IStorageFolder);

    internal static async Task<TransferItem[]> ClipboardFilesAsync(IAsyncDataTransfer? data)
    {
        if (data == null) return [];
        var files = new List<TransferItem>();
        // TryGetFilesAsync 会省略读取不到的文件项。清剪切态前必须能核对原清单中的每一项。
        foreach (var item in data.GetItems(DataFormat.File))
        {
            try
            {
                // Win32 OLE 元数据项误报 File，原始值为整批数组。单项读不到时仍须保留槽位。
                var raw = await item.TryGetRawAsync(DataFormat.File);
                if (raw is IStorageItem[] && item.Formats.Count > 1) continue;
                files.Add(FileItem(raw as IStorageItem));
            }
            catch (Exception ex) when (BrowserFileFailure.Handles(ex))
            {
                EditorServices.ReportWarning(nameof(BrowserWindow), "剪贴板中有无法读取的文件项。", ex);
                files.Add(new(null));
            }
        }
        return files.ToArray();
    }

    private TransferItem[] DragFiles(IDataTransfer data)
    {
        if (!ReferenceEquals(data, _dragData))
        {
            ClearHover();
            _dragItems = data.TryGetFiles()?.Select(FileItem).ToArray() ?? [];
            _dragData = data;
        }
        return _dragItems;
    }

    private void OnBrowserDragEnter(object? sender, DragEventArgs e)
    {
        if (!ReferenceEquals(_dragData, e.DataTransfer)) ResetDrag();
        _dragLeave?.Abort();
        _dragLeave = null;
        OnBrowserDragOver(sender, e);
    }

    private void OnBrowserDragLeave(object? sender, DragEventArgs e)
    {
        // 同一次原始 DragOver 换子控件时，Leave 和 Enter 同步冒泡。
        // 推迟到本轮输入结束，只有真正离开窗口才丢弃手势与路径缓存。
        _dragLeave?.Abort();
        _dragLeave = Dispatcher.UIThread.InvokeAsync(ResetDrag, DispatcherPriority.Send);
    }

    private void OnBrowserDragOver(object? sender, DragEventArgs e)
    {
        try
        {
            AcquireDragGuard();
            _rightDrag |= TransferPlatform.IsRightButtonDown();
            var files = DragFiles(e.DataTransfer);
            bool allowsCopy = (e.DragEffects & DragDropEffects.Copy) != 0;
            e.DragEffects = DragDropEffects.None;
            if (!_closed && !_suspended && _transfer == null && files is [{ Folder: true, Path: not null }])
                e.DragEffects = DragDropEffects.Copy;
            else if (allowsCopy && CanTransfer && TargetDirectory(e) is { } target)
            {
                var mode = _rightDrag ? TransferMode.Copy : DragMode(e.KeyModifiers);
                e.DragEffects = HoverEffect(new(files, target.Path, mode, _session.ProtectedPaths())) switch
                {
                    TransferMode.Copy => DragDropEffects.Copy,
                    _ => DragDropEffects.None
                };
            }
            else ClearHover();
            e.Handled = true;
        }
        catch
        {
            e.DragEffects = DragDropEffects.None;
            ResetDrag();
            throw;
        }
    }

    private BrowserTargetDirectory? TargetDirectory(DragEventArgs e)
    {
        var source = this.InputHitTest(e.GetPosition(this)) as Visual;
        if (IsWithin(source, Folders))
            return source?.FindAncestorOfType<TreeViewItem>(includeSelf: true)?.DataContext is DirectoryTreeItem { DirectoryPath: { } path } node
                ? new BrowserTargetDirectory(path, node.DirectoryId)
                : null;
        return IsWithin(source, FileListSurface) || IsWithin(source, PreviewPanel) ? CurrentTargetDirectory() : null;
    }

    private BrowserTargetDirectory CurrentTargetDirectory() =>
        new(_session.Folder.Directory, _session.Folder.DirectoryId);

    private static TransferMode DragMode(KeyModifiers keys) =>
        BrowserTransferService.RequestedMode(keys.HasFlag(KeyModifiers.Control), keys.HasFlag(KeyModifiers.Shift));

    private void OnBrowserDrop(object? sender, DragEventArgs e)
    {
        TransferItem[] files;
        bool right;
        bool allowsCopy;
        try
        {
            files = DragFiles(e.DataTransfer);
            right = _rightDrag;
            allowsCopy = (e.DragEffects & DragDropEffects.Copy) != 0;
        }
        catch
        {
            e.DragEffects = DragDropEffects.None;
            ResetDrag();
            throw;
        }
        ResetDrag();
        // 本版只执行复制且由后台异步完成，固定向 OLE 源报告 None，避免源端删源。
        e.DragEffects = DragDropEffects.None;
        e.Handled = true;
        if (_closed || _draining || _suspended || _transfer != null) return;
        if (files is [{ Folder: true, Path: { } folder }])
        {
            _ = RunUiActionAsync(() => FolderRequested?.Invoke(folder) ?? OpenFolderAsync(folder));
            return;
        }
        if (!allowsCopy || !CanTransfer || TargetDirectory(e) is not { } target || files.Length == 0 ||
            (!right && DragMode(e.KeyModifiers) == TransferMode.Move)) return;
        var point = e.GetPosition(this);
        var mode = DragMode(e.KeyModifiers);
        _ = RunUiActionAsync(() => DropFilesAsync(files, target, mode, right, point));
    }

    internal async Task DropFilesAsync(TransferItem[] files, BrowserTargetDirectory target, TransferMode mode, bool right, Point point)
    {
        // 同一时段只允许一个批次：交叠会覆写批次身份与收尾信号，后到的批次在建批前直接拒绝。
        if (_transfer != null)
        {
            return;
        }

        using var interactionGuard = BeginInteractionGuard();
        using var lifetime = StartTransfer();
        var browsingSnapshot = _session.Snapshot;
        try
        {
            long generation = browsingSnapshot.Generation;
            long navigation = NavigationGeneration;
            await using var destination = await OpenTransferDirectoryAsync(target, files.Length, browsingSnapshot, lifetime.Token);
            if (destination == null || lifetime.IsCancellationRequested) return;
            if (right)
            {
                await Avalonia.Threading.Dispatcher.Yield(DispatcherPriority.Background);
                if (lifetime.IsCancellationRequested || !IsVisible) return;
                var choice = await ChooseDropAsync(point, lifetime.Token);
                if (!choice.HasValue) return;
                mode = choice.Value;
            }
            await TransferAsync(files, destination, mode, generation, navigation, browsingSnapshot, lifetime.Token);
        }
        finally
        {
            bool waitForConvergence = _transferNeedsConvergence;
            _transferNeedsConvergence = false;
            await FinishTransferAsync();
            await _coordinator.SettlePendingAfterTransferAsync(waitForConvergence);
        }
    }

    private async Task<TransferMode?> ChooseDropAsync(Point point, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<TransferMode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var menu = new ContextMenu
        {
            Placement = PlacementMode.AnchorAndGravity,
            PlacementRect = new Rect(point, new Size(1, 1)),
            PlacementAnchor = PopupAnchor.TopLeft,
            PlacementGravity = PopupGravity.BottomRight
        };
        (string Label, TransferMode? Mode)[] choices =
            [(Strings.Transfer_Copy, TransferMode.Copy), (Strings.Confirm_Cancel, null)];
        foreach (var (label, mode) in choices)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => { answer.TrySetResult(mode); menu.Close(); };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => answer.TrySetResult(null);
        using var registration = ct.Register(() => answer.TrySetResult(null));
        DropMenu = menu;
        try
        {
            menu.Open(this);
            return await answer.Task;
        }
        finally { menu.Close(); DropMenu = null; }
    }

    internal void OnPaste(object? sender, RoutedEventArgs e) => _ = RunUiActionAsync(PasteFilesAsync);

    internal async Task PasteFilesAsync()
    {
        if (!CanTransfer || Clipboard is not { } clipboard) return;
        using var interactionGuard = BeginInteractionGuard();
        using var lifetime = StartTransfer();
        var target = CurrentTargetDirectory();
        var browsingSnapshot = _session.Snapshot;
        try
        {
            long generation = browsingSnapshot.Generation;
            var platform = TransferPlatform;
            ClipboardTransferState state;
            try
            {
                state = await Task.Run(platform.ReadClipboardState, lifetime.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5), lifetime.Token);
            }
            catch (TimeoutException) { TransferError(Strings.Transfer_ClipboardBusy); return; }
            catch (System.Runtime.InteropServices.ExternalException ex) when (ExternalTransferPlatform.IsClipboardBusy(ex))
            {
                TransferError(Strings.Transfer_ClipboardBusy);
                return;
            }
            catch (IOException ex) { TransferError(ex.Message); return; }
            if (state.Mode == TransferMode.Move)
            {
                TransferError(Strings.Transfer_CutUnsupported);
                return;
            }
            TransferItem[] files;
            if (state.FilePaths is { } paths)
                files = await TransferService.ResolveClipboardPathsAsync(paths, lifetime.Token).WaitAsync(lifetime.Token);
            else
            {
                try
                {
                    using var data = await clipboard.TryGetDataAsync();
                    files = await ClipboardFilesAsync(data);
                }
                catch (System.Runtime.InteropServices.ExternalException ex) when (ExternalTransferPlatform.IsClipboardBusy(ex))
                {
                    TransferError(Strings.Transfer_ClipboardBusy);
                    return;
                }
            }
            if (lifetime.IsCancellationRequested || (_suspended && _editorReturn == null)) return;
            if (state.Sequence != TransferPlatform.ClipboardSequence)
            {
                TransferError(Strings.Transfer_ClipboardChanged);
                return;
            }
            if (files.Length == 0)
            {
                TransferError(Strings.Transfer_EmptyClipboard);
                return;
            }

            // 清单数量已知后再绑定目标目录，保证目录核验失败时气泡汇总的跳过数与拖放入口一致。
            await using var destination = await OpenTransferDirectoryAsync(target, files.Length, browsingSnapshot, lifetime.Token);
            if (destination == null || lifetime.IsCancellationRequested || (_suspended && _editorReturn == null)) return;
            if (state.Sequence != TransferPlatform.ClipboardSequence)
            {
                TransferError(Strings.Transfer_ClipboardChanged);
                return;
            }
            await TransferAsync(files, destination, state.Mode, generation, NavigationGeneration, browsingSnapshot, lifetime.Token, state);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            bool waitForConvergence = _transferNeedsConvergence;
            _transferNeedsConvergence = false;
            await FinishTransferAsync();
            await _coordinator.SettlePendingAfterTransferAsync(waitForConvergence);
        }
    }

    private async Task<BrowserTransferDirectory?> OpenTransferDirectoryAsync(BrowserTargetDirectory target, int itemCount,
        FolderSnapshot browsingSnapshot, CancellationToken ct)
    {
        var open = Task.Run(() => OpenDirectory(target), ct);
        try { return await open.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // WaitAsync 只取消等待。未交给调用者的目录仍归后台任务所有。
            _ = ReleaseLateDirectoryAsync(open);
            throw;
        }
        catch (BrowserTransferDirectory.DirectoryChangedException ex)
        {
            EditorServices.ReportWarning(nameof(BrowserWindow), $"传输目标目录“{target.Path}”在打开前已变化或无法核实。", ex);
            var skipped = new TransferResult();
            int count = Math.Max(1, itemCount);
            for (int i = 0; i < count; i++) skipped.Skipped.Add(Strings.Transfer_DirectoryChanged);
            Present(() => Show(FileOutcomeToasts.Transferred(skipped, target.Path)));
            RegisterPendingDirectoryChange(browsingSnapshot, needTreeReload: true);
            return null;
        }
        catch (Exception ex) when (BrowserFileFailure.Handles(ex))
        {
            EditorServices.ReportWarning(nameof(BrowserWindow), $"无法绑定传输目标目录“{target.Path}”。", ex);
            TransferError(BrowserFileFailure.Reason(ex));
            return null;
        }
    }

    private void RegisterPendingDirectoryChange(FolderSnapshot capturedSnapshot, bool needTreeReload) =>
        _transferNeedsConvergence |= _coordinator.RegisterPendingDirectoryChange(capturedSnapshot, needTreeReload);

    private static async Task ReleaseLateDirectoryAsync(Task<BrowserTransferDirectory> open)
    {
        try
        {
            var late = await open.ConfigureAwait(false);
            await late.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (open.IsCanceled) { }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(BrowserWindow), "取消后打开或释放目标文件夹失败。", ex);
        }
    }

    private async Task TransferAsync(TransferItem[] files, BrowserTransferDirectory destination, TransferMode mode, long generation,
        long navigation, FolderSnapshot browsingSnapshot, CancellationToken ct, ClipboardTransferState? clipboard = null)
    {
        string directory = destination.DisplayPath;
        async Task<TransferConflictChoice> Ask(string path)
        {
            while (true)
            {
                while (_editorReturn != null) await _editorReturn.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                using var question = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _question = question;
                try
                {
                    var answer = await SaveChoiceDialog<TransferConflictChoice>.ShowAsync(this, Strings.BatchConversion_ConflictTitle,
                        string.Format(CultureInfo.CurrentCulture, TransferConflictMessageFormat, path),
                        [(Strings.Transfer_KeepBoth, TransferConflictChoice.KeepBoth), (Strings.BatchConversion_Skip, TransferConflictChoice.Skip),
                            (Strings.Confirm_Cancel, TransferConflictChoice.Cancel)], TransferConflictChoice.Cancel, question.Token,
                        initialChoice: TransferConflictChoice.Skip);
                    if (!question.IsCancellationRequested) return answer;
                }
                finally { _question = null; }
            }
        }

        async Task<TransferConflictChoice> AskOnUi(string path)
        {
            ct.ThrowIfCancellationRequested();
            var choice = await Dispatcher.UIThread.InvokeAsync<Task<TransferConflictChoice>>(
                () => Ask(path), DispatcherPriority.Normal, ct);
            return await choice;
        }

        TransferResult result;
        try
        {
            result = await TransferService.ExecuteWindowAsync(files, destination, mode, _session, TransferPlatform,
                clipboard, AskOnUi, ct);
        }
        catch (ClipboardRejected ex)
        {
            if (ex.LeftoverTemps.Count > 0)
            {
                var leftover = new TransferResult();
                leftover.LeftoverTemps.AddRange(ex.LeftoverTemps);
                Present(() => Show(FileOutcomeToasts.Transferred(leftover, directory)));
            }
            if (!ct.IsCancellationRequested) TransferError(ex.Message);
            return;
        }
        if (clipboard == null)
            _blockedDrop = files is [{ Path: { } path }] && result.Skipped.Contains(Strings.Transfer_InUse)
                ? (path, directory, mode, _session.ProtectedPaths()) : null;
        bool hasLeftover = result.LeftoverTemps.Count > 0;
        if (_closed || (result.Cancelled && result.Written.Count == 0 && !hasLeftover)) return;
        if (result.Written.Count == 0 && result.Skipped.Count == 0 && !hasLeftover) return;
        Present(() => Show(FileOutcomeToasts.Transferred(result, directory)));
        bool directoryChanged = result.Skipped.Contains(Strings.Transfer_DirectoryChanged);
        if (result.Written.Count == 0)
        {
            if (directoryChanged)
                RegisterPendingDirectoryChange(browsingSnapshot, needTreeReload: true);
            return;
        }
        if (directoryChanged)
            RegisterPendingDirectoryChange(browsingSnapshot, needTreeReload: true);
        TransferRevision++;
        foreach (var file in result.Written)
        {
            _thumbnails.Invalidate(file.Source);
            _previews.Invalidate(file.Source);
            _thumbnails.Invalidate(file.Target);
            _previews.Invalidate(file.Target);
        }
        if ((!IsVisible && _editorReturn == null) || (_suspended && !_draining))
        {
            if (clipboard == null && _editorReturn != null &&
                !ImageSessionService.PathComparer.Equals(directory, _session.Folder.Directory))
                _returnDrop = (navigation, result.Written[0].Target, destination.Id);
            if (_session.Snapshot.HasDirectory)
                _coordinator.MarkHiddenWriteRefresh(_session.Snapshot);
            return;
        }
        if (_draining) return;
        bool selected = await Task.Run(destination.StillSelected);
        if (!selected || _suspended || _closed || _draining) return;
        bool original = generation == _session.Folder.Generation;
        if ((!_coordinator.HasActiveFolderRead || _coordinator.IsHiddenWriteRefreshInFlight) &&
            (original || ImageSessionService.PathComparer.Equals(directory, _session.Folder.Directory)) &&
            await ReloadFolderAsync(directory, _windowLifetime.Token) && original && ImageSessionService.PathComparer.Equals(directory, _session.Folder.Directory))
        {
            SchedulePostTransferSelection(result.Written[0].Target);
        }
    }

    private void SchedulePostTransferSelection(string targetPath)
    {
        long refreshed = _session.Folder.Generation;
        BrowserSelection selection = _session.Selection;
        Present(() => SelectTransferredIfUnchanged(refreshed, selection, targetPath));
    }

    private void SelectTransferredIfUnchanged(long refreshed, BrowserSelection selection, string targetPath)
    {
        if (!_suspended && refreshed == _session.Folder.Generation && ReferenceEquals(selection, _session.Selection))
            _session.SelectInBrowser(targetPath);
    }
}
