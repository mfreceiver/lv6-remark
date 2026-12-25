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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controllers;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Settings;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using SkiaSharp;
using System.ComponentModel;

namespace Lv6.Remark.Presentation.Views
{
    public partial class EditorView : UserControl
    {
        public static readonly StyledProperty<bool> UseBuiltInToolbarsProperty =
            AvaloniaProperty.Register<EditorView, bool>(nameof(UseBuiltInToolbars), defaultValue: true);

        private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
        private static readonly System.Text.CompositeFormat ReplaceSourceUndoFailedFormat =
            System.Text.CompositeFormat.Parse(Strings.ReplaceSource_UndoFailed);
        private static readonly System.Text.CompositeFormat ReplaceSourceRedoFailedFormat =
            System.Text.CompositeFormat.Parse(Strings.ReplaceSource_RedoFailed);
        internal const double OverlayCanvasBleed = 24;

        private readonly EditorZoomController _zoomController;
        private readonly EditorSelectionController _selectionController;
        private readonly EditorInputController _inputController;

        internal EditorCore EditorCore => _editorCore;

        public static readonly DirectProperty<EditorView, int> AnnotationCountProperty =
            AvaloniaProperty.RegisterDirect<EditorView, int>(nameof(AnnotationCount), view => view.AnnotationCount);

        private int _annotationCount;
        private bool _annotationListRefreshPending;

        public int AnnotationCount => _annotationCount;
        internal event EventHandler? SidebarPreferencesChanged;
        internal event EventHandler? BatchConversionRequested;

        // SIP0018: Hybrid Rendering
        private SKCanvasControl? _canvasControl;
        private readonly EditorCore _editorCore;

        private bool _suppressNextHistoryDirtyMark;
        private bool _pendingZoomToFitOnOpen;
        private int _pendingZoomToFitRetryCount;
        private bool _workspaceDisposed;
        private bool _overlayCanvasLayoutUpdatePending;
        private Rect? _lastOverlayCanvasRect;
        private double _lastOverlayCanvasZoom = -1;
        private double _lastRenderScaling = 1.0;
        private Cursor? _interactionCursorOverride;
        private CursorAssetLoader.CustomCursorKind? _interactionCursorAsset;
        private ContentControl _builtInToolbarsHost = null!;
        private EditorBuiltInToolbars? _builtInToolbars;
        private bool _narrowLayout;
        private bool _narrowPropertiesExpanded;

        // Window-level key handler reference (so shortcuts work regardless of focus)
        private Window? _parentWindow;
        private ShortcutHelpDialog? _shortcutHelp;

        // SIP-CLIPBOARD: Internal clipboard for shape deep-cloning
        private static Annotation? _clipboardAnnotation;

        public EditorView()
        {
            InitializeComponent();
            AddHandler(GotFocusEvent, OnCopyFocusChanged, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(LostFocusEvent, OnCopyFocusChanged, RoutingStrategies.Bubble, handledEventsToo: true);
            ShortcutHints.Scope = ShortcutScope.Editor;
            ShortcutHints.HelpRequested += (_, _) => _ = ShowShortcutHelpAsync();
            _builtInToolbarsHost = this.FindControl<ContentControl>("BuiltInToolbarsHost")!;
            AddHandler(PointerPressedEvent, KeepTextFocusOnDocumentAction, RoutingStrategies.Tunnel);
            AddHandler(PointerReleasedEvent, KeepTextFocusOnDocumentAction, RoutingStrategies.Tunnel);

            _editorCore = new EditorCore();

            _zoomController = new EditorZoomController(this);
            _selectionController = new EditorSelectionController(this);
            _inputController = new EditorInputController(this, _selectionController, _zoomController);

            // Subscribe to selection controller events
            _selectionController.RequestUpdateEffect += OnRequestUpdateEffect;
            _selectionController.SelectionChanged += OnSelectionChanged;
            _selectionController.TextEditingStateChanged += OnTextEditingStateChanged;
            LayoutUpdated += OnLayoutUpdated;

            _editorCore.InvalidateRequested += OnCoreInvalidated;
            _editorCore.AnnotationsRestored += ScheduleAnnotationsRestored;
            _editorCore.AnnotationOrderChanged += ScheduleAnnotationOrderChanged;
            _editorCore.RevisionChanged += PublishDocumentRevision;
            _editorCore.RevisionChanged += OnAnnotationListRevisionChanged;
            _editorCore.HistoryChanged += OnHistoryChanged;
            _editorCore.SourceChanged += OnCoreSourceChanged;

            // Capture wheel events in tunneling phase so ScrollViewer doesn't scroll when using Ctrl+wheel zoom.
            AddHandler(PointerWheelChangedEvent, OnPreviewPointerWheelChanged, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);

            // Enable drag-and-drop for image files
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DropEvent, OnDrop);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);

            AnnotationList.ActionRequested += OnAnnotationListAction;
            AnnotationList.ReorderRequested += OnAnnotationReorder;
            AnnotationListSplitter.DragCompleted += (_, _) => StoreAnnotationListSize();
            InitializeAnnotationFeedback();
            ApplicationSettings.CloseRequested += (_, _) =>
            {
                if (DataContext is MainViewModel model)
                    model.IsOptionsPanelOpen = false;
            };
            DataContextChanged += (_, _) => RestoreSidebarPreferences();
            UpdateBuiltInToolbars();
        }

        public bool UseBuiltInToolbars
        {
            get => GetValue(UseBuiltInToolbarsProperty);
            set => SetValue(UseBuiltInToolbarsProperty, value);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == UseBuiltInToolbarsProperty && _builtInToolbarsHost != null)
            {
                UpdateBuiltInToolbars();
                RefreshSidebar();
            }
        }

        private void UpdateBuiltInToolbars()
        {
            if (UseBuiltInToolbars)
            {
                if (_builtInToolbars == null)
                {
                    _builtInToolbars = new EditorBuiltInToolbars();
                    _builtInToolbars.SidebarToggleRequested += OnToggleProperties;
                    _builtInToolbars.BatchConversionRequested += (_, _) => BatchConversionRequested?.Invoke(this, EventArgs.Empty);
                    _builtInToolbars.CanOpenMtifMenu = TryAllowOpenMtifMenu;
                    _builtInToolbars.RestoreBlockedMtifMenuFocus = () => _selectionController.RefocusActiveTextEditor();
                    _builtInToolbars.SetDocumentToolbarFocusable(!_selectionController.HasActiveTextEditor);
                    _builtInToolbarsHost.Content = _builtInToolbars;
                    PropertyPanelSlot.Children.Add(_builtInToolbars.AnnotationToolbar.DetachPropertyPanel());

                    if (IsLoaded)
                    {
                        HookAnnotationToolbarEvents();
                    }
                }
            }
            else if (_builtInToolbars != null)
            {
                UnhookAnnotationToolbarEvents();
                _builtInToolbarsHost.Content = null;
                PropertyPanelSlot.Children.Clear();
                _builtInToolbars = null;
            }
        }

        internal SettingsPanel EmbeddedSettings => ApplicationSettings;

        internal void SetSettingsBuildInfo(string version, System.Reflection.Assembly assembly) =>
            ApplicationSettings.SetBuildInfo(version, assembly);

        private void RestoreSidebarPreferences()
        {
            if (DataContext is not MainViewModel model)
                return;
            UpdateSidebarRows(model.Options.AnnotationListRatio);
            RefreshSidebar();
        }

        internal void UpdateLayoutWidth(double width)
        {
            bool narrow = DpiBreakpoints.IsNarrow(width);
            if (_narrowLayout == narrow)
                return;
            _narrowLayout = narrow;
            _narrowPropertiesExpanded = false;
            RefreshSidebar();
        }

        private void OnToggleProperties(object? sender, RoutedEventArgs e)
        {
            if (DataContext is not MainViewModel { IsOptionsPanelOpen: false } model)
                return;

            if (_narrowLayout)
            {
                _narrowPropertiesExpanded = !_narrowPropertiesExpanded;
                RefreshSidebar();
                var next = _narrowPropertiesExpanded ? _builtInToolbars?.PropertiesToggle : CollapsedPropertiesButton;
                next?.Focus();
            }
            else
            {
                model.PropertyPanelCollapsed = !model.PropertyPanelCollapsed;
            }
        }

        private void RefreshSidebar()
        {
            if (DataContext is not MainViewModel model)
                return;
            bool canShowProperties = UseBuiltInToolbars && model.ShowToolbars;
            bool propertiesShown = canShowProperties &&
                (_narrowLayout ? _narrowPropertiesExpanded : !model.PropertyPanelCollapsed);
            bool open = model.IsOptionsPanelOpen || propertiesShown;
            UpdateEditorSidebarMotion(open, model.IsOptionsPanelOpen);
            bool iconOnly = _narrowLayout && canShowProperties && !open;
            RightSidebar.Classes.Set("icon-only", iconOnly);
            RightSidebar.IsHitTestVisible = open || iconOnly;
            CollapsedPropertiesButton.IsVisible = iconOnly;
            if (_builtInToolbars is { } toolbars)
                toolbars.PropertiesToggle.IsVisible = !iconOnly;
            if (!open || model.IsOptionsPanelOpen)
                AnnotationList.CancelDrag();
        }

        private void UpdateSidebarRows(double ratio)
        {
            var rows = PropertiesAndAnnotations.RowDefinitions;
            rows[0].Height = new GridLength(1 - ratio, GridUnitType.Star);
            rows[2].Height = new GridLength(ratio, GridUnitType.Star);
        }

        private void StoreAnnotationListSize()
        {
            if (DataContext is not MainViewModel model || !PropertiesAndAnnotations.IsEffectivelyVisible)
                return;
            double list = AnnotationList.Bounds.Height;
            double total = list + PropertyPanelSlot.Bounds.Height;
            if (total <= 0)
                return;
            model.Options.AnnotationListRatio = Math.Clamp(list / total, 0.1, 0.9);
            UpdateSidebarRows(model.Options.AnnotationListRatio);
            SidebarPreferencesChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnAnnotationListRevisionChanged(long revision)
        {
            // 数组仍是绘制顺序的唯一来源，ZIndex 只反映当前位置。
            var annotations = _editorCore.Annotations;
            for (int i = 0; i < annotations.Count; i++)
                annotations[i].ZIndex = i;
            QueueAnnotationListRefresh();
        }

        private Guid? _listOnlySelection;

        private void QueueAnnotationListRefresh()
        {
            if (_annotationListRefreshPending)
                return;

            _annotationListRefreshPending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _annotationListRefreshPending = false;
                if (_workspaceDisposed)
                    return;
                var annotations = _editorCore.Annotations;
                SetAndRaise(AnnotationCountProperty, ref _annotationCount, annotations.Count);
                var selected = _editorCore.SelectedAnnotation?.Id ??
                    annotations.FirstOrDefault(annotation => annotation.Id == _listOnlySelection && !annotation.CanSelect)?.Id;
                AnnotationList.Show(annotations, selected, DataContext is MainViewModel { CanEditDocument: true });
            });
        }

        private void OnAnnotationReorder(Guid id, Guid anchorId, bool inFront) => _ = RunUiActionAsync(async () =>
        {
            var document = _openDocument;
            if (DataContext is not MainViewModel { CanEditDocument: true } ||
                !await TryCommitActiveEditAsync(CancellationToken.None) || !ReferenceEquals(document, _openDocument))
                return;

            _editorCore.MoveAnnotationRelativeTo(id, anchorId, inFront);
        });

        private void OnAnnotationListAction(Guid id, AnnotationListAction action) =>
            _ = RunUiActionAsync(() => ApplyAnnotationListActionAsync(id, action));

        internal Action<Control, BaseEffectAnnotation>? ApplyEffectBrushForTest { get; set; }

        private bool TryPrepareEffectBeforeUnhide(MainViewModel model, BaseEffectAnnotation effect, Control? visual)
        {
            if (_editorCore.SourceImage is not { } source || !BaseEffectAnnotation.HasRenderableArea(effect.GetBounds()))
                return true;

            bool createdBitmap = false;
            if (effect.EffectBitmap is null)
            {
                var estimate = effect.EstimateEffectBudget(
                    source.Width,
                    source.Height,
                    out int width,
                    out int height,
                    out long peakPixels,
                    out long peakBytes);
                switch (estimate)
                {
                    case BaseEffectAnnotation.EffectBudgetEstimate.Degenerate:
                        return true;
                    case BaseEffectAnnotation.EffectBudgetEstimate.Oversized:
                        model.ShowNotification(Strings.ReplaceSource_EffectBudgetExceeded, EditorIcons.Warning);
                        return false;
                    case BaseEffectAnnotation.EffectBudgetEstimate.Invalid:
                        model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                        return false;
                    case BaseEffectAnnotation.EffectBudgetEstimate.Renderable:
                        if (!BaseEffectAnnotation.TryCalculateArea(width, height, out long outputPixels) ||
                            !BaseEffectAnnotation.TryCalculateRgbaBytes(outputPixels, out long outputBytes) ||
                            peakPixels > _editorCore.MaxBatchEffectPixelsForTest ||
                            peakBytes > _editorCore.MaxBatchEffectBytesForTest ||
                            outputPixels > _editorCore.MaxBatchEffectPixelsForTest ||
                            outputBytes > _editorCore.MaxBatchEffectBytesForTest)
                        {
                            model.ShowNotification(Strings.ReplaceSource_EffectBudgetExceeded, EditorIcons.Warning);
                            return false;
                        }
                        break;
                    default:
                        model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                        return false;
                }

                try
                {
                    var result = _editorCore.EffectPreparerForTest is { } preparer
                        ? preparer(effect, source)
                        : effect.PrepareEffect(source);
                    if (result != BaseEffectAnnotation.EffectPreparationResult.Succeeded || effect.EffectBitmap is null)
                    {
                        effect.DisposeEffect();
                        model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                        return false;
                    }

                    createdBitmap = true;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException or ObjectDisposedException)
                {
                    effect.DisposeEffect();
                    EditorServices.ReportWarning(nameof(EditorView), "取消隐藏效果标注时准备位图失败。", ex);
                    model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                    return false;
                }
            }

            if (visual is not Avalonia.Controls.Shapes.Shape shapeControl)
            {
                if (createdBitmap)
                    effect.DisposeEffect();
                EditorServices.ReportWarning(nameof(EditorView), $"取消隐藏效果标注时未找到对应控件（{effect.ToolType}，{effect.Id}）。");
                model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                return false;
            }

            if (effect.EffectBitmap is not null)
            {
                IBrush? previousFill = shapeControl.Fill;
                try
                {
                    var applyBrush = ApplyEffectBrushForTest ?? AnnotationEffectVisualUpdater.ApplyEffectBrush;
                    applyBrush(shapeControl, effect);
                    if (shapeControl.Fill is not ImageBrush { Source: not null })
                        throw new InvalidOperationException("效果画刷未生成有效位图。");
                }
                catch (Exception ex)
                {
                    shapeControl.Fill = previousFill;
                    if (createdBitmap)
                        effect.DisposeEffect();
                    EditorServices.ReportWarning(nameof(EditorView), "取消隐藏效果标注时应用画刷失败。", ex);
                    model.ShowNotification(Strings.ReplaceSource_EffectPrepareFailed, EditorIcons.Warning);
                    return false;
                }
            }

            return true;
        }

        internal List<Control> PrepareInstallControls(IReadOnlyList<Annotation> annotations, int width, int height)
        {
            var rebuilt = new List<Control>(annotations.Count);
            if (annotations.Count == 0)
                return rebuilt;

            var factory = AnnotationControlFactoryForTest ?? (a => CreateControlForPreparedAnnotation(a, width, height));
            var applyBrush = ApplyEffectBrushForTest ?? AnnotationEffectVisualUpdater.ApplyEffectBrush;
            int visibleAnnotationCount = 0;
            int visibleSucceededCount = 0;

            for (int i = 0; i < annotations.Count; i++)
            {
                var annotation = annotations[i];
                if (annotation.IsVisible)
                    visibleAnnotationCount++;

                try
                {
                    Control? shape = factory(annotation);
                    if (shape is null)
                    {
                        EditorServices.ReportWarning(
                            nameof(EditorView),
                            $"准备标注控件返回空（{annotation.ToolType}，{annotation.Id}）。");
                        continue;
                    }

                    if (annotation is BaseEffectAnnotation { IsVisible: true, EffectBitmap: not null } effect &&
                        shape is Avalonia.Controls.Shapes.Shape shapeControl)
                    {
                        applyBrush(shapeControl, effect);
                        if (shapeControl.Fill is not ImageBrush { Source: not null })
                            throw new InvalidOperationException("效果画刷未生成有效位图。");
                    }

                    rebuilt.Add(shape);
                    if (annotation.IsVisible)
                        visibleSucceededCount++;
                }
                catch (Exception ex)
                {
                    EditorServices.ReportWarning(
                        nameof(EditorView),
                        $"准备标注控件失败（{annotation.ToolType}，{annotation.Id}）。",
                        ex);
                }
            }

            if (rebuilt.Count == 0 || (visibleAnnotationCount > 0 && visibleSucceededCount == 0))
                throw new InvalidOperationException("无法重建新文档的标注控件。");

            return rebuilt;
        }

        private Control? CreateControlForPreparedAnnotation(Annotation annotation, int canvasWidth, int canvasHeight)
        {
            var control = AnnotationVisualFactory.CreateVisualControl(annotation, AnnotationVisualMode.Persisted);
            if (control is null)
                return null;

            AnnotationVisualFactory.UpdateVisualControl(
                control,
                annotation,
                AnnotationVisualMode.Persisted,
                canvasWidth,
                canvasHeight);
            control.IsVisible = annotation.IsVisible;
            SyncAnnotationCursor(control);
            return control;
        }

        internal async Task ApplyAnnotationListActionAsync(Guid id, AnnotationListAction action)
        {
            if (DataContext is not MainViewModel { CanEditDocument: true } model ||
                !await TryCommitActiveEditAsync(CancellationToken.None) ||
                _editorCore.Annotations.FirstOrDefault(annotation => annotation.Id == id) is not { } annotation)
            {
                QueueAnnotationListRefresh();
                return;
            }

            var visual = this.FindControl<Canvas>("AnnotationCanvas")?.Children
                .FirstOrDefault(child => ReferenceEquals(child.Tag, annotation));
            if (action is AnnotationListAction.ToggleVisibility or AnnotationListAction.ToggleLock)
            {
                if (action == AnnotationListAction.ToggleVisibility)
                {
                    if (!annotation.IsVisible && annotation is BaseEffectAnnotation effect &&
                        !TryPrepareEffectBeforeUnhide(model, effect, visual))
                    {
                        QueueAnnotationListRefresh();
                        return;
                    }

                    _editorCore.ToggleAnnotationVisibility(annotation);
                }
                else
                {
                    _editorCore.ToggleAnnotationLock(annotation);
                }
                if (visual is not null)
                {
                    visual.IsVisible = annotation.IsVisible;
                    if (!annotation.CanSelect)
                        _selectionController.RemoveFromSelection(visual);
                }
                if (_listOnlySelection == id && annotation.CanSelect)
                    _listOnlySelection = null;
                _selectionController.UpdateEffectLayerClips();
                return;
            }

            if (action == AnnotationListAction.Delete)
            {
                if (_editorCore.RemoveAnnotations([annotation]))
                    OnAnnotationsRestored();
                return;
            }

            if (!annotation.CanSelect)
            {
                _selectionController.ClearSelection();
                _listOnlySelection = id;
                FocusAnnotationFeedback(annotation, panIntoView: annotation.IsVisible);
                QueueAnnotationListRefresh();
                return;
            }
            if (visual is null)
                return;

            if (model.ActiveTool != EditorTool.Select)
                model.ActiveTool = EditorTool.Select;
            _selectionController.SetSelectedShape(visual);
            FocusAnnotationFeedback(annotation, panIntoView: annotation.IsVisible);
            QueueAnnotationListRefresh();
        }

        private void OnLayoutUpdated(object? sender, EventArgs e)
        {
            UpdateDpiScaleFromTopLevel();
            RequestOverlayCanvasLayoutUpdate();
        }

        /// <summary>
        /// Reads the current render scaling from the host TopLevel and propagates it to the
        /// ViewModel so that <see cref="MainViewModel.EffectiveZoom"/> can compensate for the
        /// Windows display scale factor.  Called on every layout pass so that a move to a
        /// different-DPI monitor is picked up without a dedicated event subscription.
        /// </summary>
        private void UpdateDpiScaleFromTopLevel()
        {
            double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            if (Math.Abs(scaling - _lastRenderScaling) <= 0.0001)
            {
                return;
            }

            _lastRenderScaling = scaling;
            if (DataContext is MainViewModel vm)
            {
                vm.DpiScale = scaling;
                if (vm.IsFitZoom)
                    _zoomController.ZoomToFit();
            }

            UpdateCursorForTool();

            // Force an immediate overlay canvas refresh after the DPI change so that
            // selection handles reposition correctly on the rescaled canvas.
            RequestOverlayCanvasLayoutUpdate();
        }

        private void OnCanvasSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            if (DataContext is MainViewModel { IsFitZoom: true })
                _zoomController.ZoomToFit();
        }

        private void OnCanvasScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            RequestOverlayCanvasLayoutUpdate();
            RefreshAnnotationFeedbackOverlay();
        }

        private void RequestOverlayCanvasLayoutUpdate()
        {
            if (_overlayCanvasLayoutUpdatePending)
            {
                return;
            }

            _overlayCanvasLayoutUpdatePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _overlayCanvasLayoutUpdatePending = false;
                UpdateOverlayCanvasLayout();
            }, DispatcherPriority.Render);
        }

        private void UpdateOverlayCanvasLayout()
        {
            var overlayCanvas = this.FindControl<Canvas>("OverlayCanvas");
            var overlayHost = this.FindControl<Canvas>("OverlayHost");
            var canvasContainer = this.FindControl<Grid>("CanvasContainer");
            var vm = DataContext as MainViewModel;

            if (overlayCanvas == null || overlayHost == null || canvasContainer == null)
            {
                return;
            }

            double contentWidth = canvasContainer.Bounds.Width;
            double contentHeight = canvasContainer.Bounds.Height;

            if (contentWidth <= 0 || contentHeight <= 0)
            {
                return;
            }

            var contentOrigin = canvasContainer.TranslatePoint(default, overlayHost);
            if (!contentOrigin.HasValue)
            {
                return;
            }

            double zoom = vm?.EffectiveZoom ?? (vm?.Zoom ?? 1.0);
            var overlayRect = new Rect(
                contentOrigin.Value.X - (OverlayCanvasBleed * zoom),
                contentOrigin.Value.Y - (OverlayCanvasBleed * zoom),
                contentWidth + (OverlayCanvasBleed * 2),
                contentHeight + (OverlayCanvasBleed * 2));

            Rect? previousOverlayRect = _lastOverlayCanvasRect;
            bool zoomChanged = Math.Abs(_lastOverlayCanvasZoom - zoom) >= 0.0001;

            if (previousOverlayRect == overlayRect && !zoomChanged)
            {
                return;
            }

            _lastOverlayCanvasRect = overlayRect;
            _lastOverlayCanvasZoom = zoom;

            if (!previousOverlayRect.HasValue || Math.Abs(previousOverlayRect.Value.Width - overlayRect.Width) >= 0.0001)
            {
                overlayCanvas.Width = overlayRect.Width;
            }

            if (!previousOverlayRect.HasValue || Math.Abs(previousOverlayRect.Value.Height - overlayRect.Height) >= 0.0001)
            {
                overlayCanvas.Height = overlayRect.Height;
            }

            if (!previousOverlayRect.HasValue || Math.Abs(previousOverlayRect.Value.Left - overlayRect.Left) >= 0.0001)
            {
                Canvas.SetLeft(overlayCanvas, overlayRect.Left);
            }

            if (!previousOverlayRect.HasValue || Math.Abs(previousOverlayRect.Value.Top - overlayRect.Top) >= 0.0001)
            {
                Canvas.SetTop(overlayCanvas, overlayRect.Top);
            }

            if (zoomChanged || overlayCanvas.RenderTransform is null)
            {
                overlayCanvas.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
                overlayCanvas.RenderTransform = new ScaleTransform(zoom, zoom);
            }

            RefreshAnnotationFeedbackOverlay();
        }

        private void OnSelectionChanged(bool hasSelection)
        {
            _listOnlySelection = null;
            if (!hasSelection)
                ClearSelectionPulse();
            QueueAnnotationListRefresh();
            RefreshAnnotationFeedbackOverlay();
            if (DataContext is MainViewModel vm)
            {
                vm.HasSelectedAnnotation = hasSelection;
                var annotation = _selectionController.SelectedShape?.Tag as Annotation;
                vm.SelectedAnnotation = annotation;
                vm.SelectedAnnotationCount = _selectionController.SelectedCount;

                // Sync selection to EditorCore so z-order operations work
                if (annotation != null)
                {
                    _editorCore.Select(annotation);
                }
                else
                {
                    _editorCore.Deselect();
                }

                // Sync VM properties with selected annotation to update UI
                if (vm.SelectedAnnotation != null)
                {
                    // Prevent feedback loop: UI update -> VM Property Changed -> Apply to Annotation (redundant)
                    // But Apply... methods limit damage.

                    if (vm.SelectedAnnotation is not BaseEffectAnnotation)
                    {
                        vm.SelectedColor = vm.SelectedAnnotation.StrokeColor;
                        vm.StrokeWidth = vm.SelectedAnnotation.StrokeWidth;
                        vm.ShadowEnabled = vm.SelectedAnnotation.ShadowEnabled;
                        vm.ShadowColorValue = Avalonia.Media.Color.Parse(vm.SelectedAnnotation.ShadowColor);
                        vm.ShadowBlurRadius = vm.SelectedAnnotation.ShadowBlurRadius;
                        vm.ShadowOpacity = vm.SelectedAnnotation.ShadowOpacity;
                        vm.ShadowOffsetX = vm.SelectedAnnotation.ShadowOffsetX;
                        vm.ShadowOffsetY = vm.SelectedAnnotation.ShadowOffsetY;
                    }

                    if (vm.SelectedAnnotation is NumberAnnotation num)
                    {
                        vm.FontSize = num.FontSize;
                        vm.TextBold = num.IsBold;
                        vm.TextItalic = num.IsItalic;
                        vm.FillColor = num.FillColor;
                        vm.SpeechBalloonTail = num.TailEnabled;
                        if (!string.IsNullOrEmpty(num.TextColor))
                            vm.TextColorValue = Avalonia.Media.Color.Parse(num.TextColor);
                    }
                    else if (vm.SelectedAnnotation is TextAnnotation text)
                    {
                        vm.FontSize = text.FontSize;
                        vm.SelectedFontFamily = text.FontFamily;
                        vm.SelectedTextHorizontalAlignment = text.HorizontalAlignment;
                        vm.TextBold = text.IsBold;
                        vm.TextItalic = text.IsItalic;
                        if (!string.IsNullOrEmpty(text.TextColor))
                            vm.TextColorValue = Avalonia.Media.Color.Parse(text.TextColor);
                    }
                    else if (vm.SelectedAnnotation is SpeechBalloonAnnotation balloon)
                    {
                        vm.FontSize = balloon.FontSize;
                        vm.SelectedFontFamily = balloon.FontFamily;
                        vm.SelectedTextHorizontalAlignment = balloon.HorizontalAlignment;
                        vm.TextBold = balloon.IsBold;
                        vm.TextItalic = balloon.IsItalic;
                        vm.FillColor = balloon.FillColor;
                        vm.CornerRadius = balloon.CornerRadius;
                        vm.SpeechBalloonTail = balloon.TailEnabled;
                        if (!string.IsNullOrEmpty(balloon.TextColor))
                            vm.TextColorValue = Avalonia.Media.Color.Parse(balloon.TextColor);
                    }
                    else if (vm.SelectedAnnotation is RectangleAnnotation rect)
                    {
                        vm.SelectedBorderStyle = rect.BorderStyle;
                        vm.FillColor = rect.FillColor;
                        vm.CornerRadius = rect.CornerRadius;
                    }
                    else if (vm.SelectedAnnotation is LineAnnotation line)
                    {
                        vm.SelectedBorderStyle = line.BorderStyle;
                    }
                    else if (vm.SelectedAnnotation is FreehandAnnotation freehand)
                    {
                        vm.SelectedBorderStyle = freehand.BorderStyle;
                    }
                    else if (vm.SelectedAnnotation is ArrowAnnotation arrow)
                    {
                        vm.SelectedArrowStyle = arrow.Style;
                    }
                    else if (vm.SelectedAnnotation is EllipseAnnotation ellipse)
                    {
                        vm.SelectedBorderStyle = ellipse.BorderStyle;
                        vm.FillColor = ellipse.FillColor;
                    }
                    else if (vm.SelectedAnnotation is HighlightAnnotation highlight)
                    {
                        vm.FillColor = highlight.FillColor;
                    }
                }
            }
        }

        protected override void OnLoaded(RoutedEventArgs e)
        {
            base.OnLoaded(e);

            if (_workspaceDisposed) return;

            // Attach key handlers to the parent Window so shortcuts work
            // regardless of which child control has focus (buttons, dropdowns, etc.).
            DetachParentWindow();
            _parentWindow = TopLevel.GetTopLevel(this) as Window;
            if (_parentWindow != null)
            {
                _parentWindow.KeyDown += OnKeyDown;
                _parentWindow.AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Bubble, handledEventsToo: true);
                _parentWindow.Deactivated += OnWindowDeactivated;
                _parentWindow.Activated += OnWindowActivated;
            }

            // Give the editor initial focus
            this.Focus();

            if (DataContext is MainViewModel vm)
            {
                AttachViewModel(vm);
                vm.CanPaste = _clipboardAnnotation != null;
                _editorCore.ActiveTool = vm.ActiveTool;
                HookAnnotationToolbarEvents();

                // Initialize zoom
                _zoomController.InitLastZoom(vm.Zoom);
                UpdateCursorForTool();
            }
        }

        protected override void OnUnloaded(RoutedEventArgs e)
        {
            base.OnUnloaded(e);

            DetachParentWindow();
            DetachViewModel();

            UnhookAnnotationToolbarEvents();
            CancelAnnotationFeedback();
            ClearEffectPreviewCache();
        }

        private bool _escapeKeyDownInEditor;

        private void OnWindowDeactivated(object? sender, EventArgs e) => _escapeKeyDownInEditor = false;

        private void OnWindowActivated(object? sender, EventArgs e)
        {
            if (DataContext is MainViewModel vm) vm.CanPaste = _clipboardAnnotation != null;
        }

        private void OnCopyFocusChanged(object? sender, RoutedEventArgs e)
        {
            if (DataContext is MainViewModel vm)
                UpdateCopyHint(vm);
        }

        /// <summary>Ctrl+C 的提示与按键处理共用同一套命令可用性判断：有可复制标注时是「复制标注」，否则能复制成图才是「复制成图」。</summary>
        private void UpdateCopyHint(MainViewModel vm)
        {
            if (IsPropertyInput(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()))
            {
                ShortcutHints.SetHintLabel("Ctrl+C", "");
                return;
            }

            bool annotation = !vm.IsDocumentReadOnly && vm.CopyAnnotationCommand.CanExecute(null);
            bool image = vm.CopyCommand.CanExecute(null);
            ShortcutHints.SetHintLabel("Ctrl+C",
                annotation ? Strings.Shortcut_HintCopyAnnotation : image ? Strings.Shortcut_HintCopyImage : "");
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (sender is MainViewModel vm)
            {
                if (e.PropertyName is nameof(MainViewModel.PropertyPanelCollapsed) or nameof(MainViewModel.IsOptionsPanelOpen)
                    or nameof(MainViewModel.ShowToolbars))
                {
                    RefreshSidebar();
                }
                else if (e.PropertyName == nameof(MainViewModel.SelectedColor))
                {
                    ApplySelectedColor(vm.SelectedColor);
                }
                else if (e.PropertyName == nameof(MainViewModel.StrokeWidth))
                {
                    ApplySelectedStrokeWidth(vm.StrokeWidth);
                }
                else if (e.PropertyName == nameof(MainViewModel.FillColorValue))
                {
                    ApplySelectedFillColor(vm.FillColor);
                }
                else if (e.PropertyName == nameof(MainViewModel.TextColorValue))
                {
                    ApplySelectedTextColor(vm.TextColor);
                }
                else if (e.PropertyName == nameof(MainViewModel.CornerRadius))
                {
                    ApplySelectedCornerRadius(vm.CornerRadius);
                }
                else if (e.PropertyName is nameof(MainViewModel.HasSelectedAnnotation)
                    or nameof(MainViewModel.IsDocumentReadOnly)
                    or nameof(MainViewModel.HasPreviewImage))
                {
                    UpdateCopyHint(vm);
                }
                else if (e.PropertyName == nameof(MainViewModel.Zoom))
                {
                    _zoomController.HandleZoomPropertyChanged(vm);
                }
                else if (e.PropertyName == nameof(MainViewModel.ActiveTool))
                {
                    _editorCore.ActiveTool = vm.ActiveTool;

                    _selectionController.ClearSelection();
                    UpdateCursorForTool();
                }
                else if (e.PropertyName == nameof(MainViewModel.SelectedTextHorizontalAlignment))
                {
                    ApplySelectedTextHorizontalAlignment(vm.SelectedTextHorizontalAlignment);
                }
                else if (e.PropertyName == nameof(MainViewModel.SelectedStepType))
                {
                    ApplyStepTypeToAnnotations(vm.SelectedStepType);
                }
            }
        }

        private void OnOpenOptionsPanelRequested(object? sender, EventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.IsOptionsPanelOpen = !vm.IsOptionsPanelOpen;
            }
        }

        /// <summary>
        /// ISSUE-018 fix: Updates the editor canvas cursor based on the active tool.
        /// The overlay canvas sits on top of the annotation canvas, so both must stay in sync.
        /// </summary>
        internal Cursor GetCursorForActiveTool()
        {
            if (DataContext is not MainViewModel vm)
            {
                return ArrowCursor;
            }

            return vm.ActiveTool switch
            {
                EditorTool.Select => ArrowCursor,
                _ => GetCrosshairCursor()
            };
        }

        internal Cursor GetCrosshairCursor()
        {
            return CursorAssetLoader.GetCrosshairCursor(GetCurrentRenderScaling());
        }

        internal Cursor GetOpenHandCursor()
        {
            return CursorAssetLoader.GetOpenHandCursor(GetCurrentRenderScaling());
        }

        internal Cursor GetClosedHandCursor()
        {
            return CursorAssetLoader.GetClosedHandCursor(GetCurrentRenderScaling());
        }

        private Cursor GetCustomCursor(CursorAssetLoader.CustomCursorKind cursorAsset)
        {
            return cursorAsset switch
            {
                CursorAssetLoader.CustomCursorKind.ClosedHand => GetClosedHandCursor(),
                CursorAssetLoader.CustomCursorKind.Crosshair => GetCrosshairCursor(),
                _ => GetOpenHandCursor()
            };
        }

        private double GetCurrentRenderScaling()
        {
            double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? _lastRenderScaling;
            return double.IsFinite(scaling) && scaling > 0 ? scaling : 1.0;
        }

        internal void ApplyAnnotationCursor(Control? control, Cursor cursor)
        {
            if (control == null || control.Tag is not Annotation)
            {
                return;
            }

            ApplyCursorToControlTree(control, cursor);
        }

        internal void SyncAnnotationCursor(Control? control)
        {
            ApplyAnnotationCursor(control, GetCursorForActiveTool());
        }

        private void UpdateCursorForTool()
        {
            if (DataContext is not MainViewModel vm) return;

            if (_interactionCursorOverride != null)
            {
                if (_selectionController.IsInteractionActive || _zoomController.IsPanning || _inputController.IsDrawingActive)
                {
                    if (_interactionCursorAsset is CursorAssetLoader.CustomCursorKind interactionCursorAsset)
                    {
                        ApplyInteractionCursor(GetCustomCursor(interactionCursorAsset), interactionCursorAsset);
                    }
                    else
                    {
                        ApplyInteractionCursor(_interactionCursorOverride);
                    }
                }
                else
                {
                    _interactionCursorOverride = null;
                    _interactionCursorAsset = null;
                    HideInteractionCaptureLayer();
                }
            }

            var canvasScrollViewer = this.FindControl<ScrollViewer>("CanvasScrollViewer");
            var previewFrame = this.FindControl<Border>("PreviewFrame");
            var annotationCanvas = this.FindControl<Canvas>("AnnotationCanvas");
            var overlayCanvas = this.FindControl<Canvas>("OverlayCanvas");
            if (canvasScrollViewer == null && previewFrame == null && annotationCanvas == null && overlayCanvas == null) return;

            Cursor cursor = GetCursorForActiveTool();
            Cursor surfaceCursor = vm.HasPreviewImage ? cursor : ArrowCursor;

            if (canvasScrollViewer != null)
            {
                canvasScrollViewer.Cursor = surfaceCursor;
            }

            if (previewFrame != null)
            {
                previewFrame.Cursor = surfaceCursor;
            }

            if (annotationCanvas != null)
            {
                annotationCanvas.Cursor = cursor;
                UpdateAnnotationCanvasChildCursors(annotationCanvas, cursor);
            }

            if (overlayCanvas != null)
            {
                overlayCanvas.Cursor = cursor;
            }

            _selectionController.RefreshHoveredShapeCursor();
        }

        private void UpdateAnnotationCanvasChildCursors(Canvas annotationCanvas, Cursor cursor)
        {
            foreach (var child in annotationCanvas.Children)
            {
                if (child is Control control && control.Tag is Annotation)
                {
                    ApplyCursorToControlTree(control, cursor);
                }
            }
        }

        private static void ApplyCursorToControlTree(Control control, Cursor cursor)
        {
            control.Cursor = cursor;

            foreach (var descendant in control.GetVisualDescendants())
            {
                if (descendant is InputElement inputElement)
                {
                    inputElement.Cursor = cursor;
                }
            }
        }

        internal void ApplyInteractionCursor(Cursor cursor, CursorAssetLoader.CustomCursorKind? cursorAsset = null)
        {
            _interactionCursorOverride = cursor;
            _interactionCursorAsset = cursorAsset;
            var interactionLayer = this.FindControl<Border>("InteractionCaptureLayer");
            if (interactionLayer != null)
            {
                interactionLayer.Cursor = cursor;
                interactionLayer.IsHitTestVisible = true;
                interactionLayer.IsVisible = true;
            }
        }

        internal void ApplyInteractionCursor(CursorAssetLoader.CustomCursorKind cursorAsset)
        {
            ApplyInteractionCursor(GetCustomCursor(cursorAsset), cursorAsset);
        }

        internal void BeginInteractionCursorCapture(IPointer pointer, Cursor cursor, CursorAssetLoader.CustomCursorKind? cursorAsset = null)
        {
            ApplyInteractionCursor(cursor, cursorAsset);

            var interactionLayer = this.FindControl<Border>("InteractionCaptureLayer");
            if (interactionLayer != null)
            {
                pointer.Capture(interactionLayer);
            }
        }

        internal void BeginInteractionCursorCapture(IPointer pointer, CursorAssetLoader.CustomCursorKind cursorAsset)
        {
            ApplyInteractionCursor(cursorAsset);

            var interactionLayer = this.FindControl<Border>("InteractionCaptureLayer");
            if (interactionLayer != null)
            {
                pointer.Capture(interactionLayer);
            }
        }

        private void OnInteractionCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            _inputController.OnCaptureLost(e.Pointer);
            _selectionController.OnCaptureLost(e.Pointer);
            _zoomController.OnCaptureLost(e.Pointer);
        }

        internal void RestoreEditorSurfaceCursorForActiveTool()
        {
            if (_selectionController.IsInteractionActive || _zoomController.IsPanning || _inputController.IsDrawingActive)
            {
                return;
            }

            _interactionCursorOverride = null;
            _interactionCursorAsset = null;
            HideInteractionCaptureLayer();
            UpdateCursorForTool();
        }

        private void HideInteractionCaptureLayer()
        {
            var interactionLayer = this.FindControl<Border>("InteractionCaptureLayer");
            if (interactionLayer != null)
            {
                interactionLayer.IsHitTestVisible = false;
                interactionLayer.IsVisible = false;
                interactionLayer.Cursor = ArrowCursor;
            }
        }

        // --- Public/Internal Methods for Controllers ---

        protected override void OnInitialized()
        {
            base.OnInitialized();
            _canvasControl = this.FindControl<SKCanvasControl>("CanvasControl");
        }

        /// <summary>Releases event subscriptions and the large raster buffers owned by this editor.</summary>
        public void DisposeWorkspace()
        {
            if (_workspaceDisposed)
            {
                return;
            }

            _workspaceDisposed = true;
            DetachParentWindow();
            DetachViewModel();
            UnhookAnnotationToolbarEvents();
            LayoutUpdated -= OnLayoutUpdated;
            _selectionController.RequestUpdateEffect -= OnRequestUpdateEffect;
            _selectionController.SelectionChanged -= OnSelectionChanged;
            _selectionController.TextEditingStateChanged -= OnTextEditingStateChanged;
            _selectionController.Detach();
            _editorCore.InvalidateRequested -= OnCoreInvalidated;
            _editorCore.AnnotationsRestored -= ScheduleAnnotationsRestored;
            _editorCore.AnnotationOrderChanged -= ScheduleAnnotationOrderChanged;
            _editorCore.RevisionChanged -= PublishDocumentRevision;
            _editorCore.RevisionChanged -= OnAnnotationListRevisionChanged;
            _editorCore.HistoryChanged -= OnHistoryChanged;
            _editorCore.SourceChanged -= OnCoreSourceChanged;
            DisposeAnnotationFeedback();
            ClearEffectPreviewCache();
            _canvasControl?.Dispose();
            _editorCore.Dispose();
        }

        private void QueueZoomToFitOnOpenIfNeeded(MainViewModel vm)
        {
            if (!vm.ConsumeZoomToFitOnNextImageLoad())
            {
                return;
            }

            _pendingZoomToFitOnOpen = true;
            _pendingZoomToFitRetryCount = 4;
            TryApplyPendingZoomToFitOnOpen();
        }

        private void TryApplyPendingZoomToFitOnOpen()
        {
            if (!_pendingZoomToFitOnOpen)
            {
                return;
            }

            if (_zoomController.ZoomToFit(maxZoom: 1.0))
            {
                _pendingZoomToFitOnOpen = false;
                return;
            }

            if (_pendingZoomToFitRetryCount-- <= 0)
            {
                _pendingZoomToFitOnOpen = false;
                return;
            }

            Dispatcher.UIThread.Post(TryApplyPendingZoomToFitOnOpen, DispatcherPriority.Render);
        }

        // --- Event Handlers Delegated to Controllers ---

        private void KeepTextFocusOnDocumentAction(object? sender, PointerEventArgs e)
        {
            if (!_selectionController.HasActiveTextEditor ||
                e.Source is not Visual source ||
                source.FindAncestorOfType<Button>(includeSelf: true) is not { } action ||
                !action.Classes.Contains("document-action"))
                return;

            // 拦在按钮接管焦点前，避免文字框失焦提交或结束输入法组合。
            if (e is PointerPressedEventArgs && e.GetCurrentPoint(action).Properties.IsLeftButtonPressed)
            {
                if (DataContext is MainViewModel vm) vm.ShowNotification(Strings.Save_ActiveEdit);
                e.Handled = true;
            }
            else if (e is PointerReleasedEventArgs { InitialPressMouseButton: MouseButton.Left })
            {
                e.Handled = true;
            }
        }

        private void OnPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
        {
            if (AnnotationList.HasDragCapture)
                e.Handled = true;
            else
                _zoomController.OnPreviewPointerWheelChanged(sender, e);
        }

        private void OnScrollViewerPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            _zoomController.OnScrollViewerPointerPressed(sender, e);

            if (!e.Handled)
            {
                _inputController.OnCanvasPointerPressed(sender, e);
            }
        }

        private void OnScrollViewerPointerMoved(object? sender, PointerEventArgs e)
        {
            _zoomController.OnScrollViewerPointerMoved(sender, e);
        }

        private void OnScrollViewerPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _zoomController.OnScrollViewerPointerReleased(sender, e);
        }

        private void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            _inputController.OnCanvasPointerPressed(sender, e);
        }

        private void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
        {
            _inputController.OnCanvasPointerMoved(sender, e);
        }

        private void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _inputController.OnCanvasPointerReleased(sender, e);
        }

        private void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Handled) return;
            if (AnnotationList.HasDragCapture && e.Key == Key.Escape)
            {
                AnnotationList.CancelDrag();
                e.Handled = true;
                return;
            }
            if (_persistenceEditLocked)
            {
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F1 && e.KeyModifiers == KeyModifiers.None)
            {
                if (_shortcutHelp is not null)
                {
                    e.Handled = true;
                    return;
                }

                if (DataContext is MainViewModel helpModel)
                {
                    var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                    if (focused is not ComboBox { IsDropDownOpen: true } &&
                        CanOpenShortcutHelp(TopLevel.GetTopLevel(this) as Window, helpModel))
                    {
                        e.Handled = true;
                        _ = ShowShortcutHelpAsync();
                    }
                }
                return;
            }

            if (e.Key == Key.Escape)
                _escapeKeyDownInEditor = e.KeyModifiers == KeyModifiers.None;

            if (e.Key == Key.S && DataContext is MainViewModel { IsModalOpen: false } saveModel &&
                e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
            {
                var command = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? saveModel.SaveAsCommand : saveModel.SaveCommand;
                if (command.CanExecute(null))
                {
                    command.Execute(null);
                    e.Handled = true;
                    return;
                }
            }

            if (IsInputControlFocused(e)) return;

            if (DataContext is MainViewModel { IsDocumentReadOnly: true } readOnly)
            {
                if (e.KeyModifiers == KeyModifiers.Control)
                {
                    if (e.Key == Key.O) readOnly.OpenImageCommand.Execute(null);
                    if (e.Key == Key.C && readOnly.CopyCommand.CanExecute(null)) readOnly.CopyCommand.Execute(null);
                }
                return;
            }

            _inputController.OnKeyDown(sender ?? this, e);

            // Skip shortcuts when a modal dialog is open
            if (DataContext is MainViewModel { IsModalOpen: true }) return;


            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && !_inputController.IsDrawingActive)
            {
                _selectionController.RefreshHoverFeedback(e.KeyModifiers);
            }

            if (DataContext is MainViewModel vm)
            {
                if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
                {
                    vm.DeleteSelectedCommand.Execute(null);
                    e.Handled = true;
                }
                else if (e.KeyModifiers.HasFlag(KeyModifiers.Control | KeyModifiers.Shift))
                {
                    switch (e.Key)
                    {
                        case Key.Z: vm.RedoCommand.Execute(null); e.Handled = true; break;
                        case Key.C:
                            if (vm.CopyAnnotationCommand.CanExecute(null))
                            {
                                vm.CopyAnnotationCommand.Execute(null);
                                e.Handled = true;
                            }
                            break;
                    }
                }
                else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                {
                    switch (e.Key)
                    {
                        case Key.Z: vm.UndoCommand.Execute(null); e.Handled = true; break;
                        case Key.Y: vm.RedoCommand.Execute(null); e.Handled = true; break;
                        case Key.H: vm.ToggleToolbarsCommand.Execute(null); e.Handled = true; break;
                        case Key.X: vm.CutAnnotationCommand.Execute(null); e.Handled = true; break;
                        case Key.C:
                            if (vm.CopyAnnotationCommand.CanExecute(null))
                            {
                                vm.CopyAnnotationCommand.Execute(null);
                                e.Handled = true;
                            }
                            else if (vm.CopyCommand.CanExecute(null))
                            {
                                vm.CopyCommand.Execute(null);
                                e.Handled = true;
                            }
                            break;
                        case Key.V: vm.PasteCommand.Execute(null); e.Handled = true; break;
                        case Key.D: DuplicateSelectedAnnotation(); e.Handled = true; break;
                        case Key.O: vm.OpenImageCommand.Execute(null); e.Handled = true; break;
                    }
                }
                else if (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == KeyModifiers.Shift)
                {
                    double step = e.KeyModifiers == KeyModifiers.Shift ? 10 : 1;

                    if ((e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Left || e.Key == Key.Right) && _selectionController.SelectedCount > 0)
                    {
                        double dx = e.Key == Key.Left ? -step : (e.Key == Key.Right ? step : 0);
                        double dy = e.Key == Key.Up ? -step : (e.Key == Key.Down ? step : 0);
                        _selectionController.MoveSelectedShape(dx, dy);
                        e.Handled = true;
                    }
                    else if (e.KeyModifiers == KeyModifiers.None)
                    {
                        if (vm.TrySelectToolForToolbarHotkey(e.Key))
                        {
                            e.Handled = true;
                            return;
                        }

                        // Tool shortcuts
                        switch (e.Key)
                        {
                            case Key.Home: _editorCore.BringToFront(); e.Handled = true; break;
                            case Key.End: _editorCore.SendToBack(); e.Handled = true; break;
                            case Key.PageUp: _editorCore.BringForward(); e.Handled = true; break;
                            case Key.PageDown: _editorCore.SendBackward(); e.Handled = true; break;
                        }
                    }
                }
            }
        }

        private void OnKeyUp(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.F1 && _shortcutHelp is not null)
            {
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                bool receivedKeyDown = _escapeKeyDownInEditor;
                _escapeKeyDownInEditor = false;
                if (!receivedKeyDown) return;
            }
            if (e.Handled) return;

            if (_persistenceEditLocked)
            {
                e.Handled = true;
                return;
            }

            _inputController.OnKeyUp(sender ?? this, e);

            if (DataContext is MainViewModel vm && e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                // Close the modal dialog on Escape (before TextBox short-circuit)
                if (vm.IsModalOpen)
                {
                    vm.CloseModalCommand.Execute(null);
                    e.Handled = true;
                    return;
                }

                if (vm.IsOptionsPanelOpen)
                {
                    vm.IsOptionsPanelOpen = false;
                    e.Handled = true;
                    return;
                }
            }

            if (IsInputControlFocused(e)) return;

            if (e.Key is Key.LeftCtrl or Key.RightCtrl && !_inputController.IsDrawingActive)
            {
                _selectionController.RefreshHoverFeedback(e.KeyModifiers);
            }

            if (DataContext is MainViewModel vm2 && e.KeyModifiers == KeyModifiers.None)
            {
                switch (e.Key)
                {
                    case Key.Escape:
                        if (_selectionController.CancelSelectionBox())
                        {
                            e.Handled = true;
                            break;
                        }
                        if (_selectionController.SelectedCount > 0)
                        {
                            _selectionController.ClearSelection();
                            e.Handled = true;
                        }
                        else
                        {
                            vm2.RequestClose();
                            e.Handled = true;
                        }
                        break;
                }
            }
        }

        // --- Private Helpers (Undo/Redo, Delete, etc that involve view state) ---

        internal ShortcutHelpDialog? ShortcutHelpDialogForTest => _shortcutHelp;
        internal ShortcutHintBar ShortcutHintsForTest => ShortcutHints;

        private bool CanOpenShortcutHelp(Window? owner, MainViewModel vm) =>
            !_workspaceDisposed && owner is { IsVisible: true } &&
            !vm.IsModalOpen && !_persistenceEditLocked && _shortcutHelp is null &&
            !owner.OwnedWindows.Any(window => window.IsVisible);

        internal async Task ShowShortcutHelpAsync()
        {
            if (DataContext is not MainViewModel vm)
                return;

            var owner = TopLevel.GetTopLevel(this) as Window;
            if (!CanOpenShortcutHelp(owner, vm) || owner is null)
                return;

            _escapeKeyDownInEditor = false;
            var dialog = new ShortcutHelpDialog(ShortcutScope.Editor, vm.ToolItems);
            _shortcutHelp = dialog;
            try
            {
                await dialog.ShowAsync(owner);
            }
            finally
            {
                _escapeKeyDownInEditor = false;
                if (ReferenceEquals(_shortcutHelp, dialog))
                    _shortcutHelp = null;
            }
        }

        private void PerformUndo()
        {
            OnSliderEditChanged(null);
            if (!_editorCore.CanUndo)
                return;

            try
            {
                if (_editorCore.TryUndo(out string? label) && DataContext is MainViewModel vm)
                    vm.ShowHistoryFeedback(isRedo: false, label);
                // AnnotationsRestored / SourceChanged events handle UI sync
            }
            catch (EditorCore.SourceReplacementNotificationException ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), "撤销已提交，但通知失败。", ex);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Lv6.Remark.Core.Persistence.MtifLimitException
                or ObjectDisposedException or OutOfMemoryException)
            {
                EditorServices.ReportWarning(nameof(EditorView), "撤销失败。", ex);
                if (DataContext is MainViewModel vm)
                    vm.ShowNotification(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ReplaceSourceUndoFailedFormat, ex.Message), EditorIcons.Warning);
            }
        }

        private void PerformRedo()
        {
            OnSliderEditChanged(null);
            if (!_editorCore.CanRedo)
                return;

            try
            {
                if (_editorCore.TryRedo(out string? label) && DataContext is MainViewModel vm)
                    vm.ShowHistoryFeedback(isRedo: true, label);
            }
            catch (EditorCore.SourceReplacementNotificationException ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), "重做已提交，但通知失败。", ex);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Lv6.Remark.Core.Persistence.MtifLimitException
                or ObjectDisposedException or OutOfMemoryException)
            {
                EditorServices.ReportWarning(nameof(EditorView), "重做失败。", ex);
                if (DataContext is MainViewModel vm)
                    vm.ShowNotification(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ReplaceSourceRedoFailedFormat, ex.Message), EditorIcons.Warning);
            }
        }

        private void OnDeselectRequested(object? sender, EventArgs e)
        {
            _selectionController.ClearSelection();
        }

        private Control? CreateControlForAnnotation(Annotation annotation)
        {
            var control = AnnotationVisualFactory.CreateVisualControl(annotation, AnnotationVisualMode.Persisted);
            if (control == null)
            {
                return null;
            }

            AnnotationVisualFactory.UpdateVisualControl(
                control,
                annotation,
                AnnotationVisualMode.Persisted,
                _editorCore.CanvasSize.Width,
                _editorCore.CanvasSize.Height);
            control.IsVisible = annotation.IsVisible;

            // Effect annotations require bitmap-backed fills from current source image.
            if (annotation is BaseEffectAnnotation)
            {
                OnRequestUpdateEffect(control);
            }

            SyncAnnotationCursor(control);

            return control;
        }

        private void PerformDelete()
        {
            _selectionController.PerformDelete();
            UpdateHasAnnotationsState();
        }

        /// <summary>
        /// Handles DragOver event to show appropriate drag cursor.
        /// </summary>
        private void OnDragOver(object? sender, DragEventArgs e)
        {
            // Keep DragOver lightweight and non-consuming; resolve concrete files in OnDrop.
            e.DragEffects = DataContext is MainViewModel { HasPreviewImage: false } &&
                e.DataTransfer.Formats.Contains(DataFormat.File)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        private Task RunUiActionAsync(Func<Task> action, Action? settle = null) =>
            UiAction.RunAsync(action, nameof(EditorView), message =>
            {
                // 失败原因立即显示；被它顶掉的保存结果排回队列，在它之后完整地再显示一次。
                if (DataContext is MainViewModel vm) vm.ShowUrgentNotification(message);
            }, settle);

        private void SettlePendingToastAfterOpenError(MainViewModel model)
        {
            // 旧请求的异常收尾不能取走新请求刚留下的保存结果。
            if (_failedOpenRequest == _standaloneOpenRequest)
                SettlePendingSwitchToast(model);
        }

        private void OnDrop(object? sender, DragEventArgs e) => _ = RunUiActionAsync(async () =>
        {
            if (DataContext is not MainViewModel { HasPreviewImage: false } vm ||
                !e.DataTransfer.Formats.Contains(DataFormat.File))
                return;

            e.Handled = true;
            if (e.DataTransfer.TryGetFiles() is not [IStorageFile file] || file.TryGetLocalPath() is not { } path)
            {
                vm.ShowNotification(ProductInfo.SingleImageUsage);
                return;
            }

            await OpenDocumentAsync(vm, path, emptyOnly: true);
        }, () => { if (DataContext is MainViewModel vm) SettlePendingToastAfterOpenError(vm); });

        private void OnOpenImageRequested(object? sender, EventArgs e) => _ = RunUiActionAsync(async () =>
        {
            if (DataContext is not MainViewModel vm || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
                return;

            if (GetPersistenceBlockReason() is { } reasonToStay)
            {
                vm.ShowNotification(reasonToStay);
                return;
            }

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = ProductInfo.WindowTitle(Strings.EditorView_OpenImage),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(Strings.EditorView_SupportedImagesFilter) { Patterns = ImageImportDispatcher.SupportedPatterns }]
            });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
                await OpenDocumentAsync(vm, path);
            else if (files.Count > 0)
                vm.ShowNotification("请选择本地文件。");
        }, () => { if (DataContext is MainViewModel vm) SettlePendingToastAfterOpenError(vm); });

        private void OnLoadRecentFileRequested(object? sender, string filePath)
        {
            if (DataContext is MainViewModel vm)
                _ = RunUiActionAsync(() => OpenDocumentAsync(vm, filePath), () => SettlePendingToastAfterOpenError(vm));
        }

        internal void LoadBitmapIntoEditor(MainViewModel vm, SKBitmap bitmap, string? filePath)
        {
            if (_workspaceDisposed)
            {
                bitmap.Dispose();
                return;
            }

            var lease = DocumentSource.Create(bitmap, null, new Lv6.Remark.Tiff.Dpi(96, 96), null, filePath);
            LoadSourceIntoEditor(vm, lease, filePath);
        }

        internal void LoadSourceIntoEditor(MainViewModel vm, DocumentSourceLease sourceLease, string? filePath)
        {
            if (_workspaceDisposed)
            {
                sourceLease.Dispose();
                return;
            }

            Interlocked.Increment(ref _visualRefreshGeneration);
            CancelAnnotationFeedback();
            var annotationCanvas = this.FindControl<Canvas>("AnnotationCanvas");
            annotationCanvas?.Children.Clear();
            _selectionController.ClearSelection();
            ClearEffectPreviewCache();

            _suppressNextHistoryDirtyMark = true;
            vm.NextNumberConflict = null;
            int width = sourceLease.Source.Width;
            int height = sourceLease.Source.Height;
            _editorCore.LoadSource(sourceLease);
            vm.AdvanceDocumentGeneration();
            _standaloneSession = null;
            _standaloneSavedRevision = _editorCore.Revision;

            vm.ImageFilePath = filePath;
            vm.SyncImageDimensions(width, height);
            vm.IsDirty = false;
            vm.HasAnnotations = false;
            UpdateViewModelHistoryState(vm);
            vm.Zoom = 1.0;

            _canvasControl?.Initialize(width, height);
            RenderCore();
            UpdateCursorForTool();
            _zoomController.ResetScrollViewerOffset();
            vm.RequestZoomToFitOnNextImageLoad();
            QueueZoomToFitOnOpenIfNeeded(vm);

            if (_openDocument is null && !string.IsNullOrEmpty(filePath))
            {
                vm.AddRecentImageFile(filePath);
            }
        }

        private async Task OnCopyImageRequested()
        {
            try
            {
                if (!await ConfirmHiddenEffectsForOutputAsync()) return;
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                    ?? throw new InvalidOperationException("剪贴板不可用。");
                SKBitmap? captured;
                if (_captureForCopy is { } capture)
                {
                    if (await capture(CancellationToken.None) is not { } pixels)
                    {
                        if (DataContext is MainViewModel cancelledModel)
                            cancelledModel.ShowUrgentNotification(Strings.EditorView_CopyImageCancelled, EditorIcons.Warning);
                        return;
                    }
                    captured = PixelBridge.ToStraightBitmap(pixels, CancellationToken.None);
                }
                else
                {
                    captured = GetSnapshot();
                }

                using var bitmap = captured;
                if (bitmap is null) return;

                await ImageClipboardWriter.CopyBitmapAsync(clipboard, bitmap);
                if (DataContext is MainViewModel model)
                    model.ShowCopySuccess();
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), Strings.EditorView_CopyImageFailed, ex);
                if (DataContext is MainViewModel model)
                    model.ShowNotification(ex is ActiveEditException ? ex.Message : Strings.EditorView_CopyImageFailed, EditorIcons.Error);
            }
        }

        private void OnZoomToFitRequested(object? sender, EventArgs e)
        {
            _zoomController.ZoomToFit();
        }

        private void OnModalBackgroundPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Source == sender && DataContext is MainViewModel vm)
            {
                vm.CloseModalCommand.Execute(null);
                e.Handled = true;
            }
        }

        /// <summary>打开画布的标注命令菜单。</summary>
        public void OpenContextMenu(Control target) => OpenContextMenu(target, null);

        internal void OpenContextMenu(Control target, Point? contextPoint)
        {
            if (this.Resources["EditorContextMenu"] is not ContextMenu menu ||
                DataContext is not MainViewModel model)
                return;

            var annotations = _editorCore.Annotations;
            bool canEdit = model.CanEditDocument;
            var selected = canEdit ? _editorCore.SelectedAnnotation : null;
            bool canMoveForward = selected is not null && selected != annotations[^1];
            bool canMoveBackward = selected is not null && selected != annotations[0];
            menu.DataContext = model;
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                item.IsEnabled = item.Name switch
                {
                    "BringToFrontItem" or "BringForwardItem" => canMoveForward,
                    "SendToBackItem" or "SendBackwardItem" => canMoveBackward,
                    "CycleSelectionItem" => canEdit && contextPoint.HasValue,
                    _ => canEdit || ReferenceEquals(item.Command, model.CopyCommand)
                };
                if (item.Name == "CycleSelectionItem")
                    item.Tag = contextPoint;
            }

            menu.Open(target);
        }

        private void OnCycleSelectionClick(object? sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: Point point } &&
                DataContext is MainViewModel { CanEditDocument: true })
                _selectionController.TryCycleSelection(point);
        }
    }
}
