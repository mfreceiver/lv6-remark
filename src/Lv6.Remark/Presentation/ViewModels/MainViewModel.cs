#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lv6.Remark.Core.Abstractions;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using System.Collections.ObjectModel;

namespace Lv6.Remark.Presentation.ViewModels
{
    public partial class MainViewModel : ViewModelBase
    {
        private readonly ImageEditorOptions _options;
        private readonly ObservableCollection<string> _recentImageFiles;
        public ImageEditorOptions Options => _options;
        public IAnnotationToolbarAdapter ToolbarAdapter { get; }
        public ReadOnlyObservableCollection<string> RecentImageFiles { get; }
        public bool HasRecentImageFiles => RecentImageFiles.Count > 0;

        private bool _isDirty;
        public bool IsDirty
        {
            get => _isDirty;
            set
            {
                if (SetProperty(ref _isDirty, value))
                    OnIsDirtyChanged(value);
            }
        }

        private void OnIsDirtyChanged(bool value) => RefreshMtifCommands();

        // 打开图片时应用的“适应窗口/100% 取小”缩放策略，由打开流程置位。
        private bool _zoomToFitOnNextImageLoad;

        [ObservableProperty]
        private string _windowTitle = ProductInfo.NameWithVersion;

        [ObservableProperty]
        private string _applicationName = ProductInfo.Name;

        public string EditorTitle => ApplicationName;

        partial void OnApplicationNameChanged(string value)
        {
            OnPropertyChanged(nameof(EditorTitle));
        }

        [ObservableProperty]
        private bool _showFileMenu = true;

        [ObservableProperty]
        private bool _showDocumentActions = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AreToolbarsHidden))]
        [NotifyPropertyChangedFor(nameof(ToggleToolbarsMenuHeader))]
        private bool _showToolbars = true;

        public bool AreToolbarsHidden => !ShowToolbars;

        public string ToggleToolbarsMenuHeader => ShowToolbars ? Strings.MainViewModel_HideToolbars : Strings.MainViewModel_ShowToolbars;

        // Events to signal View to perform canvas operations
        public event EventHandler? UndoRequested;
        public event EventHandler? RedoRequested;
        public event EventHandler? DeleteRequested;
        public event EventHandler? DeselectRequested;
        public event EventHandler? PasteRequested;
        public event EventHandler? DuplicateRequested;
        public event EventHandler? CutAnnotationRequested;
        public event EventHandler? CopyAnnotationRequested;
        public event EventHandler? ZoomToFitRequested;
        public event EventHandler? CloseRequested;
        // File menu events (Image Editor Mode)
        public event EventHandler? OpenImageRequested;
        public event EventHandler<string>? LoadRecentFileRequested;

        [RelayCommand]
        private void ToggleToolbars()
        {
            ShowToolbars = !ShowToolbars;
        }

        public void RequestClose(bool ignoreModal = false)
        {
            if (IsModalOpen && !ignoreModal)
            {
                return;
            }

            if (IsModalOpen && ignoreModal)
            {
                CloseModal();
            }

            if (_requestClose is { } close)
            {
                _ = close();
                return;
            }

            if (_documentSwitchService is { } switches)
            {
                _ = switches.RequestSwitchAsync(null, SwitchReason.CloseEditor, CancellationToken.None);
                return;
            }

            CloseRequested?.Invoke(this, EventArgs.Empty);
        }

        public void RequestCopyToClipboard()
        {
            _ = RequestCopyToClipboardAsync();
        }

        public Task RequestCopyToClipboardAsync()
        {
            return InvokeRequestedHandlersAsync(_copyRequested);
        }

        private Func<Task>? _copyRequested;
        public event Func<Task>? CopyRequested
        {
            add { _copyRequested += value; CopyCommand.NotifyCanExecuteChanged(); }
            remove { _copyRequested -= value; CopyCommand.NotifyCanExecuteChanged(); }
        }
        public bool CanCopy() => _copyRequested != null && HasPreviewImage;

        private ISaveService? _saveService;
        private IDocumentSwitchService? _documentSwitchService;
        private Func<SaveSession?>? _activeSaveSession;
        private Func<string, Task>? _showSaveFailure;
        private bool _saveInProgress;
        private Func<Task>? _requestClose;
        private Func<Task>? _importMtif;
        private Func<Task>? _exportMtif;
        private Func<Task>? _replaceSource;
        private Func<Task>? _openHistory;
        private Func<bool>? _canImportMtif;
        private Func<bool>? _canExportMtif;
        private Func<bool>? _canReplaceSource;
        private bool _mtifInProgress;

        internal void ConfigureHistory(Func<Task> action)
        {
            _openHistory = action;
            RefreshMtifCommands();
        }

        internal Guid? ActiveHistorySessionId => _activeSaveSession?.Invoke() is { IsFtifProject: true, FlatReadOnly: false } session ? session.Id : null;

        internal Task SaveHistoryClearAsync(Guid sessionId, HistoryClearApproval approval) =>
            RunSaveAsync(SaveIntent.ClearHistory, sessionId, approval);

        private bool CanOpenHistory() => HasPreviewImage && !IsDocumentReadOnly && !_mtifInProgress &&
            !_saveInProgress && _openHistory is not null && ActiveHistorySessionId is not null;

        /// <summary>Configures editor toolbar commands for importing and exporting <c>.mtif</c> annotation files.</summary>
        public void ConfigureMtif(
            Func<Task> importAction,
            Func<Task> exportAction,
            Func<bool>? canImport = null,
            Func<bool>? canExport = null)
        {
            _importMtif = importAction;
            _exportMtif = exportAction;
            _canImportMtif = canImport;
            _canExportMtif = canExport;
            RefreshMtifCommands();
        }

        /// <summary>Configures the editor toolbar command for replacing the active base image.</summary>
        public void ConfigureReplaceSource(Func<Task> replaceAction, Func<bool>? canReplace = null)
        {
            _replaceSource = replaceAction;
            _canReplaceSource = canReplace;
            RefreshMtifCommands();
        }

        public bool CanImportMtif =>
            HasPreviewImage && !IsDocumentReadOnly && !_mtifInProgress && !_saveInProgress &&
            _importMtif != null && (_canImportMtif?.Invoke() ?? true);

        public bool CanExportMtif =>
            HasPreviewImage && !IsDocumentReadOnly && !IsDirty && HasAnnotations && !_mtifInProgress && !_saveInProgress &&
            _exportMtif != null && (_canExportMtif?.Invoke() ?? true);

        public bool CanReplaceSource =>
            HasPreviewImage && !IsDocumentReadOnly && !_mtifInProgress && !_saveInProgress &&
            _replaceSource != null && (_canReplaceSource?.Invoke() ?? true);

        private bool CanExecuteImportMtif() => CanImportMtif;

        private bool CanExecuteExportMtif() => CanExportMtif;

        private bool CanExecuteReplaceSource() => CanReplaceSource;

        public void RefreshMtifCommands()
        {
            OnPropertyChanged(nameof(CanImportMtif));
            OnPropertyChanged(nameof(CanExportMtif));
            OnPropertyChanged(nameof(CanReplaceSource));
            ImportMtifCommand.NotifyCanExecuteChanged();
            ExportMtifCommand.NotifyCanExecuteChanged();
            ReplaceSourceCommand.NotifyCanExecuteChanged();
            OpenHistoryCommand.NotifyCanExecuteChanged();
        }

        /// <summary>将保存命令及关闭入口接到活动会话的协调服务。</summary>
        public void ConfigurePersistence(ISaveService save, IDocumentSwitchService? switches,
            Func<SaveSession?> active, Func<string, Task>? showFailure = null, Func<Task>? requestClose = null)
        {
            _saveService = save;
            _documentSwitchService = switches;
            _activeSaveSession = active;
            _showSaveFailure = showFailure;
            _requestClose = requestClose;
            RefreshSaveCommands();
        }

        /// <summary>使用已提交工程路径更新标题、脏状态和最近文件。</summary>
        public void ApplyCommittedDocument(string path, bool isDirty)
        {
            ImageFilePath = path;
            IsDirty = isDirty;
            AddRecentImageFile(path);
            RefreshSaveCommands();
        }

        /// <summary>活动会话或只读状态变更后刷新保存命令。</summary>
        public void RefreshSaveCommands()
        {
            SaveCommand.NotifyCanExecuteChanged();
            SaveAsCommand.NotifyCanExecuteChanged();
            ExportImageCommand.NotifyCanExecuteChanged();
            RefreshMtifCommands();
        }

        public bool CanSave() => HasPreviewImage && !_saveInProgress && _saveService != null &&
            _activeSaveSession?.Invoke() is { FlatReadOnly: false };

        public bool CanSaveAs() => HasPreviewImage && !_saveInProgress && _saveService != null &&
            _activeSaveSession?.Invoke() is not null;

        /// <summary>当前文档仅能查看或另存平面图。</summary>
        public bool IsDocumentReadOnly { get; private set; }

        /// <summary>当前文档允许创建或修改标注。</summary>
        public bool CanEditDocument => HasPreviewImage && !IsDocumentReadOnly;

        internal readonly record struct DocumentStateChanges(
            bool ReadOnlyChanged,
            bool PathChanged,
            bool DirtyChanged,
            bool LastSavedAtChanged);

        internal DocumentStateChanges CommitDocumentState(string? path, bool readOnly, bool dirty)
        {
            bool readOnlyChanged = IsDocumentReadOnly != readOnly;
            bool pathChanged = !string.Equals(_imageFilePath, path, StringComparison.Ordinal);
            bool dirtyChanged = _isDirty != dirty;
            bool lastSavedAtChanged = _lastSavedAt.HasValue;

            IsDocumentReadOnly = readOnly;
            _imageFilePath = path;
            _isDirty = dirty;
            _lastSavedAt = null;

            return new DocumentStateChanges(readOnlyChanged, pathChanged, dirtyChanged, lastSavedAtChanged);
        }

        internal void NotifyDocumentState(DocumentStateChanges changes)
        {
            List<Exception>? errors = null;

            if (changes.ReadOnlyChanged)
            {
                RunStateNotification(() => OnPropertyChanged(nameof(IsDocumentReadOnly)), ref errors);
                RunStateNotification(() => OnPropertyChanged(nameof(CanEditDocument)), ref errors);
                RunStateNotification(PasteCommand.NotifyCanExecuteChanged, ref errors);
                RunStateNotification(RefreshMtifCommands, ref errors);
            }

            if (changes.PathChanged)
            {
                RunStateNotification(() => OnPropertyChanged(nameof(ImageFilePath)), ref errors);
                RunStateNotification(SaveCommand.NotifyCanExecuteChanged, ref errors);
                RunStateNotification(() => OnImageFilePathChanged(_imageFilePath), ref errors);
            }

            if (changes.DirtyChanged)
            {
                RunStateNotification(() => OnPropertyChanged(nameof(IsDirty)), ref errors);
                RunStateNotification(() => OnIsDirtyChanged(_isDirty), ref errors);
            }

            if (changes.LastSavedAtChanged)
                RunStateNotification(() => OnPropertyChanged(nameof(LastSavedAt)), ref errors);

            RunStateNotification(RefreshSaveCommands, ref errors);

            if (errors is { Count: > 0 })
            {
                EditorServices.ReportWarning(
                    nameof(MainViewModel),
                    "更新文档界面状态时通知失败。",
                    errors.Count == 1 ? errors[0] : new AggregateException(errors));
            }
        }

        internal void SetDocumentState(EditorSession? session)
        {
            var changes = CommitDocumentState(
                session?.Path,
                session?.FlatReadOnly == true,
                session?.IsDirty == true);
            NotifyDocumentState(changes);
        }

        internal void SetDocumentReadOnly(bool readOnly)
        {
            if (IsDocumentReadOnly == readOnly) return;

            IsDocumentReadOnly = readOnly;
            List<Exception>? errors = null;
            RunStateNotification(() => OnPropertyChanged(nameof(IsDocumentReadOnly)), ref errors);
            RunStateNotification(() => OnPropertyChanged(nameof(CanEditDocument)), ref errors);
            RunStateNotification(PasteCommand.NotifyCanExecuteChanged, ref errors);
            RunStateNotification(RefreshMtifCommands, ref errors);

            if (errors is { Count: > 0 })
            {
                EditorServices.ReportWarning(
                    nameof(MainViewModel),
                    "更新文档只读状态时通知失败。",
                    errors.Count == 1 ? errors[0] : new AggregateException(errors));
            }
        }

        private static void RunStateNotification(Action action, ref List<Exception>? errors)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }
        }

        private bool _hasPreviewImage;
        public bool HasPreviewImage
        {
            get => _hasPreviewImage;
            set
            {
                if (SetProperty(ref _hasPreviewImage, value))
                {
                    OnPropertyChanged(nameof(CanEditDocument));
                    PasteCommand.NotifyCanExecuteChanged();
                    CopyCommand.NotifyCanExecuteChanged();
                    PreviewCompositeCommand.NotifyCanExecuteChanged();
                    ExportImageCommand.NotifyCanExecuteChanged();
                    SaveCommand.NotifyCanExecuteChanged();
                    SaveAsCommand.NotifyCanExecuteChanged();
                    ZoomInCommand.NotifyCanExecuteChanged();
                    ZoomOutCommand.NotifyCanExecuteChanged();
                    ResetZoomCommand.NotifyCanExecuteChanged();
                    ZoomToFitCommand.NotifyCanExecuteChanged();
                    RefreshMtifCommands();
                }
            }
        }

        private bool _hasSelectedAnnotation;
        /// <summary>
        /// Whether there is a currently selected annotation (shape). Used for Delete button CanExecute.
        /// </summary>
        public bool HasSelectedAnnotation
        {
            get => _hasSelectedAnnotation;
            set
            {
                if (SetProperty(ref _hasSelectedAnnotation, value))
                {
                    DeleteSelectedCommand.NotifyCanExecuteChanged();
                    DuplicateSelectedCommand.NotifyCanExecuteChanged();
                    BringToFrontCommand.NotifyCanExecuteChanged();
                    SendToBackCommand.NotifyCanExecuteChanged();
                    BringForwardCommand.NotifyCanExecuteChanged();
                    SendBackwardCommand.NotifyCanExecuteChanged();
                    CutAnnotationCommand.NotifyCanExecuteChanged();
                    CopyAnnotationCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private bool _hasAnnotations;
        /// <summary>画布是否具有标注。</summary>
        public bool HasAnnotations
        {
            get => _hasAnnotations;
            set
            {
                if (SetProperty(ref _hasAnnotations, value))
                {
                    RefreshMtifCommands();
                }
            }
        }

        [ObservableProperty]
        private double _imageWidth;

        [ObservableProperty]
        private double _imageHeight;

        [ObservableProperty]
        private bool _isOptionsPanelOpen;

        internal void SyncImageDimensions(double width, double height)
        {
            bool hasImage = width > 0 && height > 0;

            if (ImageWidth == width && ImageHeight == height && HasPreviewImage == hasImage)
            {
                return;
            }

            ImageWidth = width;
            ImageHeight = height;
            HasPreviewImage = hasImage;

            ImageDimensions = hasImage ? $"{width} x {height}" : Strings.MainViewModel_NoImage;
            WindowTitle = BuildWindowTitle(width, height, GetFileNameFromPath(ImageFilePath));
        }

        private const double MinZoom = 0.25;
        private const double MaxZoom = 4.0;
        private const double ZoomStep = 0.1;

        private double _zoom = 1.0;
        private bool _isFitZoom;

        /// <summary>当前缩放比例，以原图像素与屏幕物理像素的比例计。</summary>
        public double Zoom
        {
            get => _zoom;
            set => SetZoom(Math.Clamp(value, MinZoom, MaxZoom), fit: false);
        }

        /// <summary>画布是否随可用区域自动适应。</summary>
        public bool IsFitZoom => _isFitZoom;

        /// <summary>是否选用实际大小显示。</summary>
        public bool IsActualSizeZoom => !_isFitZoom && Zoom == 1;

        internal void SetFitZoom(double zoom) => SetZoom(zoom, fit: true);

        private void SetZoom(double zoom, bool fit)
        {
            bool wasActualSize = IsActualSizeZoom;
            bool modeChanged = _isFitZoom != fit;
            _isFitZoom = fit;

            if (SetProperty(ref _zoom, zoom, nameof(Zoom)))
                OnPropertyChanged(nameof(EffectiveZoom));
            if (modeChanged)
                OnPropertyChanged(nameof(IsFitZoom));
            if (wasActualSize != IsActualSizeZoom)
                OnPropertyChanged(nameof(IsActualSizeZoom));
        }

        // DPI scale reported by the host window (1.0 at 100 %, 1.5 at 150 %, etc.).
        // Set by EditorView when the window is loaded or moved to a different monitor.
        private double _dpiScale = 1.0;
        public double DpiScale
        {
            get => _dpiScale;
            set
            {
                double safe = Math.Max(0.01, value);
                if (Math.Abs(_dpiScale - safe) <= 0.0001) return;
                _dpiScale = safe;
                OnPropertyChanged(nameof(DpiScale));
                OnPropertyChanged(nameof(EffectiveZoom));
            }
        }

        /// <summary>
        /// The scale factor applied to the LayoutTransformControl.
        /// Combines the user-selected zoom with an inverse DPI compensation so that
        /// 100 % zoom always shows one image pixel per physical screen pixel,
        /// regardless of the Windows display scaling setting.
        /// </summary>
        public double EffectiveZoom => Zoom / _dpiScale;

        [ObservableProperty]
        private string _imageDimensions = Strings.MainViewModel_NoImage;

        [ObservableProperty]
        private bool _isPngFormat = true;

        [ObservableProperty]
        private string _appVersion;

        [ObservableProperty]
        private int _numberCounter = 1;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(UndoCommand))]
        private bool _canUndo;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(RedoCommand))]
        private bool _canRedo;

        private bool _isCoreUndoAvailable;
        private bool _isCoreRedoAvailable;
        private EditorCore? _editorCore;

        public void UpdateCoreHistoryState(bool canUndo, bool canRedo)
        {
            _isCoreUndoAvailable = canUndo;
            _isCoreRedoAvailable = canRedo;
            UpdateUndoRedoProperties();
        }

        private void UpdateUndoRedoProperties()
        {
            CanUndo = _isCoreUndoAvailable;
            CanRedo = _isCoreRedoAvailable;
        }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(PasteCommand))]
        private bool _canPaste;

        private bool CanPasteAnnotation() => CanPaste && !IsDocumentReadOnly;

        [RelayCommand(CanExecute = nameof(CanPasteAnnotation))]
        private void Paste()
        {
            PasteRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void CutAnnotation()
        {
            CutAnnotationRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void CopyAnnotation()
        {
            CopyAnnotationRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void DuplicateSelected()
        {
            DuplicateRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void BringToFront()
        {
            _editorCore?.BringToFront();
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void SendToBack()
        {
            _editorCore?.SendToBack();
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void BringForward()
        {
            _editorCore?.BringForward();
        }

        [RelayCommand(CanExecute = nameof(HasSelectedAnnotation))]
        private void SendBackward()
        {
            _editorCore?.SendBackward();
        }

        // Modal Overlay Properties
        [ObservableProperty]
        private bool _isModalOpen;

        [ObservableProperty]
        private object? _modalContent;

        partial void OnIsModalOpenChanged(bool value) => NotifyModalHostProperties();

        partial void OnModalContentChanged(object? value) => NotifyModalHostProperties();

        /// <summary>
        /// Editor dialogs paint their own surface and stay in the editor overlay.
        /// App dialogs, including the update prompt, are hosted by the shell card.
        /// </summary>
        public bool IsEditorModalOpen => IsModalOpen && IsEditorOwnedModal(ModalContent);

        public object? EditorModalContent => IsEditorModalOpen ? ModalContent : null;

        public object? ShellModalContent =>
            IsModalOpen && !IsEditorOwnedModal(ModalContent) ? ModalContent : null;

        public static bool IsEditorOwnedModal(object? modalContent)
        {
            string? ns = modalContent?.GetType().Namespace;
            return ns != null && ns.StartsWith("Lv6.Remark.", StringComparison.Ordinal);
        }

        private void NotifyModalHostProperties()
        {
            OnPropertyChanged(nameof(IsEditorModalOpen));
            OnPropertyChanged(nameof(EditorModalContent));
            OnPropertyChanged(nameof(ShellModalContent));
        }

        [RelayCommand]
        private void CloseModal()
        {
            IsModalOpen = false;
            ModalContent = null;
        }

        private string? _imageFilePath;
        public string? ImageFilePath
        {
            get => _imageFilePath;
            set
            {
                if (SetProperty(ref _imageFilePath, value))
                {
                    SaveCommand.NotifyCanExecuteChanged();
                    OnImageFilePathChanged(value);
                }
            }
        }

        public static MainViewModel Current { get; private set; } = null!;

        public MainViewModel(ImageEditorOptions? options = null, IToastService? toast = null)
        {
            _options = options ?? new ImageEditorOptions();
            Toast = toast ?? new ToastService();
            Toast.Changed += OnToastChanged;
            _recentImageFiles = new ObservableCollection<string>(_options.RecentImageFiles);
            _recentImageFiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasRecentImageFiles));
            RecentImageFiles = new ReadOnlyObservableCollection<string>(_recentImageFiles);
            _activeTool = GetInitialAnnotationTool();
            RefreshToolShortcuts();
            UpdateToolbarActiveStates();
            ToolbarAdapter = new EditorToolbarAdapter(this);

            // Initialize values from options
            _textColor = $"#{_options.TextTextColor.A:X2}{_options.TextTextColor.R:X2}{_options.TextTextColor.G:X2}{_options.TextTextColor.B:X2}";
            _fillColor = $"#{_options.FillColor.A:X2}{_options.FillColor.R:X2}{_options.FillColor.G:X2}{_options.FillColor.B:X2}";
            _selectedColor = $"#{_options.BorderColor.A:X2}{_options.BorderColor.R:X2}{_options.BorderColor.G:X2}{_options.BorderColor.B:X2}";
            _strokeWidth = _options.Thickness;
            _cornerRadius = _options.CornerRadius;
            _fontSize = _options.TextFontSize;
            _selectedFontFamily = NormalizeFontFamily(_options.TextFontFamily);
            _selectedBorderStyle = NormalizeBorderStyle(_options.BorderStyle);
            _selectedArrowStyle = NormalizeArrowStyle(_options.ArrowStyle);
            _shadowEnabled = _options.Shadow;
            _shadowColor = _options.ShadowColorHex;
            _shadowBlurRadius = _options.ShadowBlurRadius;
            _shadowOpacity = _options.ShadowOpacity;
            _shadowOffsetX = _options.ShadowOffsetX;
            _shadowOffsetY = _options.ShadowOffsetY;
            _textBold = _options.TextBold;
            _textItalic = _options.TextItalic;

            // Get version from ProductInfo (single source of truth matching Directory.Build.props)
            _appVersion = $"v{ProductInfo.Version}";

            _isLoadingOptions = true;
            try
            {
                OnPropertyChanged(nameof(EffectStrengthMaximum));
                LoadOptionsForTool(_activeTool);
                UpdateToolOptionsVisibility();
            }
            finally
            {
                _isLoadingOptions = false;
            }
        }

        public bool RecordRecentFiles
        {
            get => _options.RecordRecentFiles;
            set
            {
                if (_options.RecordRecentFiles == value) return;
                _options.RecordRecentFiles = value;
                OnPropertyChanged(nameof(RecordRecentFiles));
            }
        }

        public void ClearRecentImageFiles()
        {
            _options.RecentImageFiles.Clear();
            SyncRecentImageFiles();
            OnPropertyChanged(nameof(RecentImageFiles));
        }

        public void AddRecentImageFile(string filePath)
        {
            if (!RecordRecentFiles || string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            _options.AddRecentImageFile(filePath);
            SyncRecentImageFiles();
        }

        public void RemoveRecentImageFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            if (_options.RecentImageFiles.Remove(filePath))
            {
                SyncRecentImageFiles();
            }
        }

        private void SyncRecentImageFiles()
        {
            _recentImageFiles.Clear();

            foreach (string filePath in _options.RecentImageFiles)
            {
                _recentImageFiles.Add(filePath);
            }
        }

        private string BuildWindowTitle(double width, double height, string? fileName)
        {
            if (!string.IsNullOrEmpty(fileName))
                return ProductInfo.WindowTitle(fileName);

            return width > 0 && height > 0 ? ProductInfo.WindowTitle($"{width}×{height}") : ProductInfo.NameWithVersion;
        }

        private static string? GetFileNameFromPath(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return null;
            try
            {
                return Path.GetFileName(filePath);
            }
            catch
            {
                return null;
            }
        }

        private void OnImageFilePathChanged(string? value)
        {
            // Refresh window title when file path changes (after Save / Save As)
            var fileName = GetFileNameFromPath(value);
            WindowTitle = BuildWindowTitle(ImageWidth, ImageHeight, fileName);
        }

        public void AttachEditorCore(EditorCore editorCore)
        {
            _editorCore = editorCore;
            NextNumberConflict = null;
            NumberCounter = editorCore.NumberCounter;
            UpdateCoreHistoryState(editorCore.CanUndo, editorCore.CanRedo);
        }

        internal void DetachEditorCore(EditorCore editorCore)
        {
            if (ReferenceEquals(_editorCore, editorCore))
            {
                _editorCore = null;
            }
        }

        /// <summary>打开图片时按「适应窗口与 100% 中显示面积较小者」缩放，见编辑器缩放策略。</summary>
        public void RequestZoomToFitOnNextImageLoad()
        {
            _zoomToFitOnNextImageLoad = true;
        }

        public bool ConsumeZoomToFitOnNextImageLoad()
        {
            if (!_zoomToFitOnNextImageLoad)
            {
                return false;
            }

            _zoomToFitOnNextImageLoad = false;
            return true;
        }

        // Static color palette for annotation toolbar
        public static string[] ColorPalette => new[]
        {
            "#EF4444", "#F97316", "#EAB308", "#22C55E",
            "#0EA5E9", "#6366F1", "#A855F7", "#EC4899",
            "#FFFFFF", "#000000", "#64748B", "#1E293B"
        };

        // Static stroke widths
        public static int[] StrokeWidths => new[] { 2, 4, 6, 8, 10 };

        public event EventHandler<EditorTool>? ToolSelectionRequested;

        [RelayCommand]
        private void SelectTool(EditorTool tool)
        {
            ToolSelectionRequested?.Invoke(this, tool);
            DeselectRequested?.Invoke(this, EventArgs.Empty);
            ActiveTool = tool;
        }

        [RelayCommand]
        private void SetColor(string color)
        {
            SelectedColor = color;
        }

        [RelayCommand]
        private void SetStrokeWidth(int width)
        {
            StrokeWidth = width;
        }

        [RelayCommand(CanExecute = nameof(CanUndo))]
        private void Undo()
        {
            UndoRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(CanRedo))]
        private void Redo()
        {
            RedoRequested?.Invoke(this, EventArgs.Empty);
        }

        private bool CanDeleteSelected() => HasSelectedAnnotation || SelectedAnnotationCount > 1;

        [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
        private void DeleteSelected()
        {
            DeleteRequested?.Invoke(this, EventArgs.Empty);
        }

        private bool CanZoom() => HasPreviewImage;

        [RelayCommand(CanExecute = nameof(CanZoom))]
        private void ZoomIn()
        {
            Zoom = Math.Clamp(Math.Round((Zoom + ZoomStep) * 100) / 100, MinZoom, MaxZoom);
        }

        [RelayCommand(CanExecute = nameof(CanZoom))]
        private void ZoomOut()
        {
            Zoom = Math.Clamp(Math.Round((Zoom - ZoomStep) * 100) / 100, MinZoom, MaxZoom);
        }

        [RelayCommand(CanExecute = nameof(CanZoom))]
        private void ResetZoom()
        {
            Zoom = 1.0;
        }

        [RelayCommand(CanExecute = nameof(CanZoom))]
        private void ZoomToFit()
        {
            ZoomToFitRequested?.Invoke(this, EventArgs.Empty);
        }

        [RelayCommand(CanExecute = nameof(CanCopy))]
        private Task Copy() => RequestCopyToClipboardAsync();

        [RelayCommand(CanExecute = nameof(CanSave))]
        private Task Save() => RunSaveAsync(SaveIntent.Save);

        [RelayCommand(CanExecute = nameof(CanSaveAs))]
        private Task SaveAs() => RunSaveAsync(SaveIntent.SaveAs);

        [RelayCommand(CanExecute = nameof(CanSaveAs))]
        private Task ExportImage() => RunSaveAsync(SaveIntent.ExportImage);

        private Func<Task>? _previewCompositeRequested;
        public event Func<Task>? PreviewCompositeRequested
        {
            add { _previewCompositeRequested += value; PreviewCompositeCommand.NotifyCanExecuteChanged(); }
            remove { _previewCompositeRequested -= value; PreviewCompositeCommand.NotifyCanExecuteChanged(); }
        }

        [RelayCommand(CanExecute = nameof(CanCopy))]
        private Task PreviewComposite() => InvokeRequestedHandlersAsync(_previewCompositeRequested);

        [RelayCommand(CanExecute = nameof(CanExecuteImportMtif))]
        private Task ImportMtif() => RunMtifAsync(_importMtif);

        [RelayCommand(CanExecute = nameof(CanExecuteExportMtif))]
        private Task ExportMtif() => RunMtifAsync(_exportMtif);

        [RelayCommand(CanExecute = nameof(CanExecuteReplaceSource))]
        private Task ReplaceSource() => RunMtifAsync(_replaceSource);

        [RelayCommand(CanExecute = nameof(CanOpenHistory))]
        private Task OpenHistory() => RunMtifAsync(_openHistory);

        private async Task RunMtifAsync(Func<Task>? action)
        {
            if (_mtifInProgress || action is null)
                return;

            _mtifInProgress = true;
            RefreshMtifCommands();
            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                // Expected when document switches or window closes mid-operation.
            }
            finally
            {
                _mtifInProgress = false;
                RefreshMtifCommands();
            }
        }

        private async Task RunSaveAsync(SaveIntent intent, Guid? confirmedSessionId = null, HistoryClearApproval? approval = null)
        {
            if (_saveInProgress || _saveService is not { } service || _activeSaveSession?.Invoke() is not { } active)
                return;

            _saveInProgress = true;
            RefreshSaveCommands();
            try
            {
                var outcome = await service.SaveAsync(new SaveRequest(confirmedSessionId ?? active.Id, intent)
                {
                    HistoryApproval = approval
                }, CancellationToken.None);
                switch (outcome)
                {
                    case SaveOutcome.Committed committed:
                        ShowCommittedToast(committed, intent);
                        break;
                    case SaveOutcome.ExportedOnly exported:
                        Toast.ShowResult(FileOutcomeToasts.Exported(exported.Path, IsDirty));
                        break;
                    case SaveOutcome.Failed failed:
                        await ReportSaveFailureAsync(failed, _showSaveFailure);
                        break;
                }
            }
            finally
            {
                _saveInProgress = false;
                RefreshSaveCommands();
            }
        }

        [RelayCommand]
        private void OpenImage()
        {
            OpenImageRequested?.Invoke(this, EventArgs.Empty);
        }

        public void RequestLoadRecentFile(string filePath)
        {
            LoadRecentFileRequested?.Invoke(this, filePath);
        }

        [RelayCommand]
        private void OpenRecentImage(string? filePath)
        {
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                RequestLoadRecentFile(filePath);
            }
        }

    }
}
