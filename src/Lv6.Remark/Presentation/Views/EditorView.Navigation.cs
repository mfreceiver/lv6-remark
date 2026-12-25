using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Tiff;
using Lv6.Remark.Presentation.ViewModels;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Views;

/// <summary>窗口向文档切换组件转交的请求原因。</summary>
public enum NavigationReason
{
    OpenFile, Previous, Next, Drop, OpenFromBrowser, Pipe,
    ReturnToBrowser, OpenFolder, CloseEditor, CloseBrowser, Exit, RefreshFolder
}

public partial class EditorView
{
    internal static NavigationReason? ReadNavigationKey(Key key, KeyModifiers modifiers) =>
        (key, modifiers) switch
        {
            (Key.Left, KeyModifiers.Control) => NavigationReason.Previous,
            (Key.Right, KeyModifiers.Control) => NavigationReason.Next,
            _ => null
        };

    internal bool CanLeaveNavigationDocument =>
        DataContext is MainViewModel { IsModalOpen: false } && !_inputController.IsDrawingActive;

    internal bool CanRouteWindowInput(IInputElement? focused) =>
        CanLeaveNavigationDocument && !IsPropertyInput(focused);

    internal bool IsInputControlFocused(RoutedEventArgs e) =>
        IsPropertyInput(e.Source) || IsPropertyInput(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement());

    private static bool IsPropertyInput(object? element) => element is Avalonia.Visual visual &&
        visual.GetSelfAndVisualAncestors().Any(ancestor => ancestor is TextBox or ComboBox or NumericUpDown);

    internal bool HasCanvasFocus(IInputElement? focused) =>
        ReferenceEquals(focused, this) || (focused is Avalonia.Visual visual &&
            visual.GetSelfAndVisualAncestors().Any(ancestor => ancestor.Name == "CanvasScrollViewer"));

    private Func<string, Task>? _openDocument;
    private bool _installingDocument;
    private long _standaloneOpenRequest;
    private long _standaloneSavedRevision;
    private StandaloneDocumentSession? _standaloneSession;
    private bool _standaloneLeavePending;
    // 离开前保存的结果可能不止一条（目标图片还在后台导入时用户又改动画布并再次离开），每一条都要显示。
    private readonly Queue<ToastContent> _pendingSwitchToasts = new();
    private long _failedOpenRequest = -1;
    // 仅供测试替换独立编辑器的导入过程（例如让一次打开停在后台导入阶段）；生产环境始终为空。
    internal Func<string, Task<ImportedImage>>? StandaloneImportOverride { get; set; }
    internal event Action<long>? DocumentRevisionChanged;

    internal void ConfigureWindowFileRouting(Func<string, Task> openDocument)
    {
        _openDocument = openDocument;
        RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
        RemoveHandler(DragDrop.DropEvent, OnDrop);
    }

    private async Task OpenDocumentAsync(MainViewModel model, string path, bool emptyOnly = false)
    {
        if (_workspaceDisposed || !ReferenceEquals(DataContext, model))
            return;

        if (_openDocument is { } openDocument)
        {
            await openDocument(path);
            return;
        }

        if (_standaloneLeavePending || (emptyOnly && model.HasPreviewImage))
            return;

        long requestId = ++_standaloneOpenRequest;
        if (!await TryLeaveStandaloneAsync(SwitchReason.OpenFile))
        {
            // 保存成功但这次打开没有进行（例如离开对话框被取消）：保存结果也要显示。
            SettlePendingSwitchToast(model);
            return;
        }

        long approvedRevision = _editorCore.Revision;
        var limits = new FtifLimits();
        var importer = new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
        bool installed = false;
        bool superseded = false;
        bool failed = false;
        try
        {
            ImportedDocument document;
            try
            {
                document = (ImportedDocument)await ImportAsync(path);
            }
            catch (ExtensionMismatchException) when (requestId != _standaloneOpenRequest)
            {
                superseded = true;
                return;
            }
            catch (ExtensionMismatchException mismatch) when (TopLevel.GetTopLevel(this) is Window renameOwner)
            {
                if (!IsStandaloneOpenStillValid())
                    return;

                // 扩展名与实际格式不符（D165）：征询更名后用新路径重走一次导入，最多重试一次；
                // 过期请求在弹窗前、提交前与重试前都静默退出，不产生副作用或错误弹窗。
                try
                {
                    var outcome = await EditorSaveDialogs.ConfirmExtensionRenameAsync(renameOwner, mismatch,
                        IsProtectedSource, forReplaceSource: false, CancellationToken.None);
                    if (requestId != _standaloneOpenRequest)
                    {
                        superseded = true;
                        return;
                    }
                    if (!IsStandaloneOpenStillValid() || outcome.Status == ExtensionRenameStatus.Cancelled)
                        return;
                    if (outcome.Status != ExtensionRenameStatus.Renamed || string.IsNullOrWhiteSpace(outcome.NewPath))
                        throw new NotSupportedException(outcome.Message ?? Strings.Import_RenameInvalidTarget);

                    string renamedNotice = ImportMessageFormats.Format(ImportMessageFormats.RenamedAndOpened, Path.GetFileName(outcome.NewPath));
                    document = (ImportedDocument)await ImportAsync(outcome.NewPath);
                    if (requestId != _standaloneOpenRequest)
                    {
                        superseded = true;
                        return;
                    }
                    if (!IsStandaloneOpenStillValid())
                        return;
                    if (!ImageExtensionRenameHelper.MatchesExpectedVersion(
                            document.OpeningStamp, document.OpeningFileId, mismatch.SourceStamp, mismatch.SourceFileId))
                    {
                        throw new IOException(ImportMessageFormats.Format(ImportMessageFormats.RenameSourceChanged,
                            Path.GetFileName(outcome.NewPath)));
                    }

                    document = document with
                    {
                        Notice = document.Notice is { } existing ? renamedNotice + Environment.NewLine + existing : renamedNotice
                    };
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception) when (requestId != _standaloneOpenRequest || !IsStandaloneOpenStillValid())
                {
                    superseded = requestId != _standaloneOpenRequest;
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (requestId != _standaloneOpenRequest)
            {
                // 被更新的打开请求取代：旧请求的失败原因不再显示（用户看的是新打开的那一张），
                // 保存结果也留给新请求显示，避免刚出现就被它的提示顶掉。
                superseded = true;
                return;
            }

            if (requestId != _standaloneOpenRequest)
            {
                superseded = true;
                return;
            }

            if (_workspaceDisposed || !ReferenceEquals(DataContext, model) ||
                _editorCore.Revision != approvedRevision || _standaloneLeavePending ||
                GetPersistenceBlockReason() is not null)
            {
                // 本次打开没有生效（例如导入期间画布被平移放大），保存结果仍要结算并显示。
                return;
            }

            InstallDocument(model, document);
            installed = true;
            if (TopLevel.GetTopLevel(this) is Window owner)
                ConfigureStandaloneSession(owner, model, document, hasSourcePath: true);
            model.SetDocumentReadOnly(document.FlatReadOnly);
            // 有警告时警告立即显示，离开前保存的结果排到警告后面；没有警告时显示“已打开图片”，
            // 保存结果（更重要）直接顶掉它。
            if (document.Notice is { } notice)
            {
                model.ShowUrgentNotification(notice, EditorIcons.Warning);
                // 已经落盘的保存结果不能因为随后又打开了别的图就丢掉。
                SettlePendingSwitchToast(model);
            }
            else
            {
                model.ShowOpenImageNotification(document.Path);
                FlushPendingSwitchToast(model);
            }
        }
        catch (OperationCanceledException)
        {
            // 取消被外层静默吞掉，不会出现提示；保存结果照常在下面结算。
            throw;
        }
        catch (Exception)
        {
            failed = true;
            _failedOpenRequest = requestId;
            throw;
        }
        finally
        {
            // 打开失败时外层先显示错误提示，再由 UiAction 的收尾回调结算保存结果（排在错误之后）。
            if (!installed && !failed && !superseded)
            {
                SettlePendingSwitchToast(model);
            }
        }

        Task<ImportedImage> ImportAsync(string candidatePath) => StandaloneImportOverride is { } import
            ? import(candidatePath)
            : importer.OpenAsync(new ImportRequest(candidatePath, ImportPurpose.Edit), CancellationToken.None);

        bool IsStandaloneOpenStillValid() =>
            !_workspaceDisposed && ReferenceEquals(DataContext, model) &&
            _editorCore.Revision == approvedRevision && !_standaloneLeavePending &&
            GetPersistenceBlockReason() is null;

        // 当前独立编辑会话的活动文档与受保护来源文件（路径 + 文件对象 ID）均不能被更名；
        // 若请求已失效或修订变化也阻止落盘。
        bool IsProtectedSource(string candidate, FileObjectId? candidateId)
        {
            if (requestId != _standaloneOpenRequest || !IsStandaloneOpenStillValid())
                return true;
            if (_standaloneSession?.Active is not { } active)
                return false;
            List<FileObjectId> protectedIds = [.. (active.ProtectedSourceIds ?? [])];
            if (active.ActiveFileId is { } activeId)
                protectedIds.Add(activeId);
            return ImageExtensionRenameHelper.IsProtectedTarget(
                candidate,
                candidateId ?? FileObjectId.Read(candidate),
                [active.Path, active.ProtectedSourcePath, .. (active.ProtectedSourcePaths ?? [])],
                protectedIds);
        }
    }

    /// <summary>结算离开前已经落盘的保存结果：没有提示时立即显示，有提示（例如刚显示的警告或错误原因）时排在它之后。</summary>
    private void SettlePendingSwitchToast(MainViewModel model) =>
        QueuePendingSwitchToast(model, stillRelevant: null, afterCurrent: true);

    /// <summary>
    /// 离开前保存的结果先记在这里，等切换完成后由还可见的界面显示：切换后紧接着会显示“已打开图片”，
    /// 两条提示共用同一个位置，立即显示会被顶掉。
    /// </summary>
    private void FlushPendingSwitchToast(MainViewModel model)
    {
        while (_pendingSwitchToasts.TryDequeue(out ToastContent? toast))
        {
            model.QueueToast(toast);
        }
    }

    /// <summary>把离开前保存的结果逐条排进提示队列；<paramref name="afterCurrent"/> 为真时不顶掉当前提示。</summary>
    private void QueuePendingSwitchToast(MainViewModel model, Func<bool>? stillRelevant, bool afterCurrent = false)
    {
        while (_pendingSwitchToasts.TryDequeue(out ToastContent? toast))
        {
            if (afterCurrent)
            {
                model.QueueToastAfterCurrent(toast);
            }
            else
            {
                model.QueueToast(toast, stillRelevant);
            }
        }
    }

    internal async Task<bool> TryLeaveStandaloneAsync(SwitchReason reason)
    {
        if (_standaloneLeavePending || DataContext is not MainViewModel model)
            return false;
        _standaloneLeavePending = true;
        try
        {
            if (GetPersistenceBlockReason() is { } reasonToStay)
            {
                model.ShowNotification(reasonToStay);
                return false;
            }
            if (!await TryCommitActiveEditAsync(CancellationToken.None))
                return false;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (_workspaceDisposed || !ReferenceEquals(DataContext, model))
                return false;
            if (_editorCore.Revision == _standaloneSavedRevision)
                return true;
            if (TopLevel.GetTopLevel(this) is not Window owner || _editorCore.SourceImage is not { } source)
                return false;

            if (_standaloneSession is null)
            {
                var pixels = PixelBridge.FromBitmap(source);
                var document = new ImportedDocument(new ImageInfo(pixels.Width, pixels.Height, 0, null),
                    Strings.LeaveDocument_Untitled, pixels, [], new Dpi(96, 96), false, false, false, null);
                ConfigureStandaloneSession(owner, model, document, hasSourcePath: false);
            }

            var session = _standaloneSession!;
            var active = session.Active;
            var confirmation = new LeaveDocumentConfirmation(owner);
            var decision = await confirmation.ConfirmAsync(active, reason, CancellationToken.None);
            if (!ReferenceEquals(session, _standaloneSession) || session.Active != active)
                return false;
            if (decision == SwitchDecision.Discard)
                return true;
            if (decision != SwitchDecision.Save)
                return false;

            var outcome = await session.Save.SaveAsync(new SaveRequest(active.Id, SaveIntent.BeforeSwitch),
                CancellationToken.None);
            if (outcome is SaveOutcome.Failed failed)
                await model.ReportSaveFailureAsync(failed, message => new EditorSaveDialogs(owner).ShowFailureAsync(
                    Strings.LeaveDocument_ErrorTitle, message, CancellationToken.None));
            else if (outcome is SaveOutcome.Committed committed)
            {
                model.MarkCommitted();
                _pendingSwitchToasts.Enqueue(FileOutcomeToasts.Committed(committed));
            }
            return outcome is SaveOutcome.Committed saved && ReferenceEquals(session, _standaloneSession) &&
                session.Active.Revision == saved.Revision && !session.Active.IsDirty;
        }
        finally
        {
            _standaloneLeavePending = false;
        }
    }

    private void ConfigureStandaloneSession(Window owner, MainViewModel model, ImportedDocument document, bool hasSourcePath)
    {
        _standaloneSession = new StandaloneDocumentSession(this, owner, model, document, hasSourcePath);
        model.ConfigurePersistence(_standaloneSession.Save, null, () => _standaloneSession?.Active);
    }

    private sealed class StandaloneDocumentSession : ISaveSession
    {
        private readonly EditorView _view;
        private readonly MainViewModel _model;
        private readonly HashSet<FileObjectId> _protectedSourceIds = [];
        private FileObjectId? _activeFileId;
        private readonly bool _hasUnknownProtectedSource;
        private SaveSession _active;

        internal StandaloneDocumentSession(EditorView view, Window owner, MainViewModel model,
            ImportedDocument document, bool hasSourcePath)
        {
            _view = view;
            _model = model;
            _activeFileId = hasSourcePath ? document.OpeningFileId : null;
            if (!document.IsFtifProject && hasSourcePath)
            {
                if (document.OpeningFileId is { } id)
                    _protectedSourceIds.Add(id);
                else
                    _hasUnknownProtectedSource = true;
            }
            _active = new SaveSession(Guid.NewGuid(), document.Path, document.IsFtifProject, document.FlatReadOnly,
                view._editorCore.Revision, view._standaloneSavedRevision, document.OpeningStamp,
                document.IsFtifProject || !hasSourcePath ? null : document.Path)
            { HasSourcePath = hasSourcePath };
            var limits = new FtifLimits();
            var serializer = new TraceSerializer();
            var version = typeof(EditorView).Assembly.GetName().Version!.ToString();
            var capture = view.CreateSessionDocumentCapture(this, () => ReferenceEquals(_view._standaloneSession, this),
                view.TryCommitActiveEditAsync, serializer, limits);
            Save = new SaveService(new DocumentOperationGate(), this, new EditorSaveDialogs(owner, view),
                capture, new FtifCodec(limits), serializer, limits, version,
                () => model.ExportJpegQuality, view.LockPersistenceEditing)
            {
                ProtectedSourceIdsProvider = () => _protectedSourceIds.Count > 0 ? _protectedSourceIds.ToArray() : [],
                HasUnknownProtectedSourceProvider = () => _hasUnknownProtectedSource
            };
        }

        public SaveSession Active
        {
            get
            {
                string? currentOriginal = _view._editorCore.CurrentSource?.OriginalPath;
                var protectedPaths = new HashSet<string>(SaveFileTransaction.PathComparer);
                if (_active.ProtectedSourcePath is { } orig)
                    protectedPaths.Add(orig);
                if (currentOriginal is not null && !string.Equals(Path.GetExtension(currentOriginal), ".ftif", StringComparison.OrdinalIgnoreCase))
                    protectedPaths.Add(currentOriginal);
                return _active with
                {
                    Revision = _view._editorCore.Revision,
                    ProtectedSourcePaths = protectedPaths.Count > 0 ? protectedPaths.ToArray() : null,
                    ActiveFileId = _activeFileId,
                    ProtectedSourceIds = _protectedSourceIds.Count > 0 ? _protectedSourceIds.ToArray() : null
                };
            }
        }
        internal SaveService Save { get; }

        public void MarkCommitted(Guid sessionId, long revision, string path, FileStamp stamp)
        {
            if (!ReferenceEquals(_view._standaloneSession, this) || _active.Id != sessionId)
                return;
            _active = _active with
            {
                Path = path,
                HasSourcePath = true,
                IsFtifProject = true,
                OpeningStamp = stamp,
                SavedRevision = revision
            };
            _activeFileId = FileObjectId.Read(path);
            _view._standaloneSavedRevision = revision;
            _model.ApplyCommittedDocument(path, Active.IsDirty);
        }
    }

    internal long InstallDocument(
        MainViewModel model,
        ImportedDocument document,
        Action<long, IReadOnlyList<Lv6.Remark.Core.Annotations.Annotation>>? onBeforeStateSwap = null)
    {
        ObjectDisposedException.ThrowIf(_workspaceDisposed, nameof(EditorView));

        SKBitmap? bitmap = null;
        DocumentSourceLease? sourceLease = null;
        bool transferredToCore = false;
        List<Control>? preparedControls = null;
        MainViewModel.DocumentStateChanges vmChanges = default;
        bool committed = false;

        try
        {
            bitmap = PixelBridge.ToBitmap(document.BaseOrFlat);
            sourceLease = DocumentSource.Create(
                bitmap,
                document.BaseOrFlat,
                document.Dpi,
                document.Header,
                document.IsFtifProject ? null : document.Path);
            sourceLease.Source.SavedTrace.Bytes = document.OpeningTrace;
            bitmap = null; // Ownership transferred into sourceLease.

            int width = sourceLease.Source.Width;
            int height = sourceLease.Source.Height;
            bool previousSuppressDirtyMark = _suppressNextHistoryDirtyMark;
            _installingDocument = true;
            _suppressNextHistoryDirtyMark = true;
            try
            {
                transferredToCore = true;
                try
                {
                    _editorCore.InstallDocument(
                        sourceLease,
                        document.Objects,
                        beforeStateSwap: (nextRevision, preparedAnnotations) =>
                        {
                            if (_workspaceDisposed)
                                throw new InvalidOperationException("编辑工作区已释放。");

                            // 1. Build detached candidate controls using candidate canvas size.
                            preparedControls = PrepareInstallControls(preparedAnnotations, width, height);

                            // 2. Host session preparation/commit (last point allowed to fail) & protection swap.
                            onBeforeStateSwap?.Invoke(nextRevision, preparedAnnotations);

                            // 3. Silent VM field commit (no PropertyChanging/PropertyChanged yet).
                            vmChanges = model.CommitDocumentState(
                                document.Path,
                                document.FlatReadOnly,
                                document.NeedsCompositeRebuild);
                            _standaloneSession = null;
                            _standaloneSavedRevision = document.NeedsCompositeRebuild ? -1 : nextRevision;
                            Interlocked.Increment(ref _visualRefreshGeneration);
                        });
                }
                catch (EditorCore.DocumentInstallNotificationException ex)
                {
                    // Commit has already succeeded in EditorCore; log and finish UI/session sync
                    // so EditorCore, EditorView, and DesktopWindows never diverge.
                    EditorServices.ReportWarning(nameof(EditorView), "安装文档后的界面通知失败。", ex);
                }
                finally
                {
                    sourceLease = null; // Ownership transferred to EditorCore.InstallDocument (disposed on failure).
                }

                committed = true;
                ApplyInstalledDocumentUi(model, document.Path, width, height, preparedControls ?? [], vmChanges);
                return _editorCore.Revision;
            }
            finally
            {
                if (!committed)
                    _suppressNextHistoryDirtyMark = previousSuppressDirtyMark;
                _installingDocument = false;
            }
        }
        finally
        {
            if (!transferredToCore)
            {
                sourceLease?.Dispose();
                bitmap?.Dispose();
            }
        }
    }

    private void ApplyInstalledDocumentUi(
        MainViewModel model,
        string? filePath,
        int width,
        int height,
        List<Control> preparedControls,
        MainViewModel.DocumentStateChanges vmChanges)
    {
        List<Exception>? uiErrors = null;
        void Run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                uiErrors ??= [];
                uiErrors.Add(ex);
            }
        }

        Run(() => model.NotifyDocumentState(vmChanges));
        Run(CancelAnnotationFeedback);
        Run(ClearEffectPreviewCache);
        Run(() => ApplyPreparedInstallControls(preparedControls));

        Run(model.AdvanceDocumentGeneration);
        Run(() => model.NextNumberConflict = null);
        Run(() => model.SyncImageDimensions(width, height));
        Run(() => model.HasAnnotations = _editorCore.Annotations.Count > 0);
        Run(() => UpdateViewModelHistoryState(model));
        Run(() => model.Zoom = 1.0);

        Run(() => _canvasControl?.Initialize(width, height));
        Run(RenderCore);
        Run(UpdateCursorForTool);
        Run(_zoomController.ResetScrollViewerOffset);
        Run(model.RequestZoomToFitOnNextImageLoad);
        Run(() => QueueZoomToFitOnOpenIfNeeded(model));

        if (_openDocument is null && !string.IsNullOrEmpty(filePath))
            Run(() => model.AddRecentImageFile(filePath));

        if (uiErrors is { Count: > 0 })
        {
            Exception inner = uiErrors.Count == 1 ? uiErrors[0] : new AggregateException(uiErrors);
            EditorServices.ReportWarning(nameof(EditorView), "安装文档后的界面刷新失败。", inner);
        }
    }

    private void PublishDocumentRevision(long revision)
    {
        if (DataContext is MainViewModel model)
            model.NumberCounter = _editorCore.NumberCounter;

        if (!_installingDocument)
            DocumentRevisionChanged?.Invoke(revision);
    }

    internal void ResetNavigationDocument(MainViewModel model)
    {
        if (!_workspaceDisposed)
        {
            Interlocked.Increment(ref _visualRefreshGeneration);
            CancelAnnotationFeedback();
            this.FindControl<Canvas>("AnnotationCanvas")?.Children.Clear();
            _selectionController.ClearSelection();
            ClearEffectPreviewCache();
            _pendingZoomToFitOnOpen = false;
            _suppressNextHistoryDirtyMark = true;
            _installingDocument = true;
            try
            {
                _editorCore.UnloadImage();
                model.AdvanceDocumentGeneration();
            }
            finally
            {
                _installingDocument = false;
            }
            _canvasControl?.Initialize(1, 1);
            model.NextNumberConflict = null;
            model.ImageFilePath = null;
            model.SyncImageDimensions(0, 0);
            model.IsDirty = false;
            model.HasAnnotations = false;
            UpdateViewModelHistoryState(model);
            model.Zoom = 1;
            RenderCore();
        }
    }
}
