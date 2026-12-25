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
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.History;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;
using static Lv6.Remark.Presentation.Rendering.AnnotationCoordinateHelper;

namespace Lv6.Remark.Presentation.Controllers;

/// <summary>处理标注命中、选择和几何编辑。</summary>
public partial class EditorSelectionController
{
    private static readonly Cursor SelectToolCursor = new(StandardCursorType.Arrow);
    private const string SegmentStartHandleTag = "SegmentStart";
    private const string SegmentEndHandleTag = "SegmentEnd";
    private const string SegmentCenterHandleTag = "SegmentCenter";
    private const string MagnifySourceHandleTag = "MagnifySource";
    private static double ToOverlayCoordinate(double value) => value + EditorView.OverlayCanvasBleed;
    private static Point ToOverlayPoint(Point value) => new(ToOverlayCoordinate(value.X), ToOverlayCoordinate(value.Y));

    private readonly EffectLayerClipping _effectClipping = new();
    private readonly EditorView _view;
    private readonly List<Control> _selectedShapes = new();
    private Control? _selectedShape => _selectedShapes.Count == 1 ? _selectedShapes[0] : null;
    private List<Control> _selectionHandles = new();
    private bool _isDraggingHandle;
    private Control? _draggedHandle;
    private Point _lastDragPoint;
    private Point _startPoint; // Used for resizing deltas
    private bool _isDraggingShape;
    private Rectangle? _selectionBox;
    private IPointer? _selectionBoxPointer;
    private Point _pressPoint;
    private int _pressClickCount;
    private IPointer? _selectionDragPointer;
    private bool _cycleOnRelease;
    private Point? _cyclePoint;
    private long _cycleRevision;
    private EditorMemento? _beforeGesture;
    private double ImageClickTolerance => 4 / Math.Max(0.01,
        (_view.DataContext as MainViewModel)?.Zoom ?? 1);

    private global::Avalonia.Controls.Shapes.Line? _rotationLine; // Dotted line connecting top-center to rotation handle

    // Reactive bounds tracking for text annotations
    private Control? _observedShape;
    private EventHandler<AvaloniaPropertyChangedEventArgs>? _boundsHandler;

    // Hover tracking for ant lines
    private Control? _hoveredShape;
    private global::Avalonia.Controls.Shapes.Rectangle? _hoverOutlineBlack;
    private global::Avalonia.Controls.Shapes.Rectangle? _hoverOutlineWhite;
    private global::Avalonia.Controls.Shapes.Polyline? _hoverPolylineBlack;
    private global::Avalonia.Controls.Shapes.Polyline? _hoverPolylineWhite;
    private global::Avalonia.Controls.Shapes.Ellipse? _hoverEllipseBlack;
    private global::Avalonia.Controls.Shapes.Ellipse? _hoverEllipseWhite;
    private Point _lastPointerCanvasPoint;
    private bool _hasLastPointerCanvasPoint;
    private KeyModifiers _currentKeyModifiers;

    public Control? SelectedShape => _selectedShape;
    internal int SelectedCount => _selectedShapes.Count;
    internal bool IsAnnotationSelected(Guid id) =>
        _selectedShapes.Any(shape => shape.Tag is Annotation annotation && annotation.Id == id);
    public bool IsInteractionActive => IsSelectionInteractionActive();

    // Event invoked when visual needs update (for Effects)
    public event Action<Control>? RequestUpdateEffect;

    // Event invoked when selection state changes (shape selected or deselected)
    public event Action<bool>? SelectionChanged;

    public EditorSelectionController(EditorView view)
    {
        _view = view;
        _view.AddHandler(InputElement.KeyDownEvent, OnCanvasKeyDown, RoutingStrategies.Tunnel);
        _view.AddHandler(InputElement.KeyUpEvent, OnTextEditorKeyUp, RoutingStrategies.Tunnel);
        _view.EditorCore.AnnotationsRestored += OnAnnotationsRestored;
        _view.LayoutUpdated += OnLayoutUpdated;
    }

    private bool _detached;

    internal void Detach()
    {
        _detached = true;
        _view.RemoveHandler(InputElement.KeyDownEvent, OnCanvasKeyDown);
        _view.RemoveHandler(InputElement.KeyUpEvent, OnTextEditorKeyUp);
        _view.EditorCore.AnnotationsRestored -= OnAnnotationsRestored;
        _view.LayoutUpdated -= OnLayoutUpdated;
        _finishTextEdit?.Invoke(false);
        ClearSelection();
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => UpdateEffectLayerClips();

    internal void UpdateEffectLayerClips()
    {
        if (_view.FindControl<Canvas>("AnnotationCanvas") is not { } canvas ||
            _view.FindControl<SKCanvasControl>("CanvasControl") is not { } source)
            return;

        var bitmap = _view.EditorCore.SourceImage;
        var imageBounds = bitmap == null ? default : new Rect(0, 0, bitmap.Width, bitmap.Height);
        _effectClipping.Update(canvas, source, imageBounds, bitmap == null || bitmap.AlphaType == SKAlphaType.Opaque);
    }

    private void OnCanvasKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || _view.DataContext is not MainViewModel { IsModalOpen: false } ||
            _activeTextEditor != null || _view.IsInputControlFocused(e)) return;

        if (e.Key == Key.Tab && ReferenceEquals(e.Source, _view) && TryCycleSelection())
        {
            e.Handled = true;
        }
    }

    private void OnAnnotationsRestored()
    {
        _cyclePoint = null;
        var core = _view.EditorCore;
        var selection = core.SelectedAnnotation;
        var revision = core.Revision;
        if (selection == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && core.Revision == revision && SelectedCount == 0 &&
                (core.SelectedAnnotation == null || ReferenceEquals(core.SelectedAnnotation, selection)) &&
                _view.FindControl<Canvas>("AnnotationCanvas")?.Children
                    .FirstOrDefault(control => ReferenceEquals(control.Tag, selection)) is { } visual)
            {
                SetSelectedShape(visual);
            }
        }, DispatcherPriority.Background);
    }

    public void ClearSelection()
    {
        var wasSelected = SelectedCount > 0;
        CancelSelectionBox();
        _selectedShapes.Clear();
        _cyclePoint = null;
        _beforeGesture?.Dispose();
        _beforeGesture = null;
        _isDraggingHandle = false;
        _draggedHandle = null;
        _isDraggingShape = false;
        UpdateBoundsObserver(); // Clear observer
        ClearHoverOutline();
        UpdateSelectionHandles();
        if (wasSelected)
        {
            NotifySelectionChanged(false);
        }
    }

    internal void ClearHoverFeedback()
    {
        ClearHoverOutline();
    }

    public void SetSelectedShape(Control shape)
    {
        if (shape.Tag is not Annotation { CanSelect: true } || ReferenceEquals(_selectedShape, shape)) return;
        _selectedShapes.Clear();
        _selectedShapes.Add(shape);
        UpdateSelectionFeedback();
    }

    internal void RemoveFromSelection(Control shape)
    {
        _cyclePoint = null;
        if (_selectedShapes.Remove(shape))
            UpdateSelectionFeedback();
        else if (ReferenceEquals(_hoveredShape, shape))
            ClearHoverOutline();
    }

    private void ToggleSelectedShape(Control shape)
    {
        _cyclePoint = null;
        if (!_selectedShapes.Remove(shape))
            _selectedShapes.Add(shape);
        UpdateSelectionFeedback();
    }

    private void UpdateSelectionFeedback()
    {
        UpdateBoundsObserver();
        ClearHoverOutline();
        _hoveredShape = _selectedShape;
        ApplyHoveredShapeCursor();
        UpdateHoverOutline();
        UpdateSelectionHandles();
        NotifySelectionChanged(_selectedShape != null);
    }

    private void NotifySelectionChanged(bool hasSelection)
    {
        if (_view.DataContext is MainViewModel vm)
        {
            vm.SyncToolOptions(() => SelectionChanged?.Invoke(hasSelection));
        }
        else
        {
            SelectionChanged?.Invoke(hasSelection);
        }
    }

    public bool OnPointerPressed(object sender, PointerPressedEventArgs e)
    {
        var canvas = _view.FindControl<Canvas>("AnnotationCanvas");
        if (canvas == null) return false;

        var point = e.GetPosition(canvas);
        if (_activeTextEditor is { } editor &&
            (ReferenceEquals(e.Source, editor) ||
                e.Source is Visual source && source.GetVisualAncestors().Contains(editor)))
        {
            return true;
        }

        if (_activeTextEditor is { } active)
        {
            if (IsComposing(active))
            {
                e.Handled = true;
                return true;
            }
            _finishTextEdit?.Invoke(true);
        }
        _view.Focus();

        _currentKeyModifiers = e.KeyModifiers;
        if (_view.DataContext is MainViewModel { ActiveTool: EditorTool.Select } &&
            e.KeyModifiers == KeyModifiers.Control && e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed)
        {
            if (HitTestShape(canvas, point) is { } shape)
                ToggleSelectedShape(shape);
            e.Handled = true;
            return true;
        }

        if (_view.DataContext is MainViewModel ignoreVm && ShouldIgnoreSelection(ignoreVm, e.KeyModifiers))
        {
            UpdateSelectionHandles();
            return false;
        }

        // Check if clicked on a handle
        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay != null)
        {
            var handleSource = e.Source as Control;
            if (handleSource != null && overlay.Children.Contains(handleSource) && handleSource is Border)
            {
                _cyclePoint = null;
                _pressPoint = point;
                _isDraggingHandle = true;
                _selectionDragPointer = e.Pointer;
                _draggedHandle = handleSource;
                _startPoint = point; // Capture start for resize delta
                _view.BeginInteractionCursorCapture(e.Pointer, SelectionResizeNode.GetResizeCursor(handleSource.Tag));
                e.Handled = true;
                return true;
            }
        }

        if (_view.DataContext is not MainViewModel vm)
            return false;

        var hits = HitStack(point);
        Control? hitTarget;
        if (vm.ActiveTool == EditorTool.Select)
        {
            hitTarget = hits.Select(id => FindAnnotationVisual(canvas, id)).FirstOrDefault(control => control != null);
        }
        else
        {
            if (!e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed ||
                FindToolHit(canvas, hits, vm.ActiveTool) is not { } match)
                return false;

            // 工具切换会清空旧选区，随后用本次按下的目标建立新选区。
            vm.ActiveTool = EditorTool.Select;
            hitTarget = match;
        }

        _lastPointerCanvasPoint = point;
        _hasLastPointerCanvasPoint = true;
        if (hitTarget == null)
        {
            ClearSelection();
            if (overlay is not null && e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed)
            {
                _pressPoint = point;
                _selectionBoxPointer = e.Pointer;
                _selectionBox = new Rectangle { IsHitTestVisible = false, StrokeThickness = 1 };
                _selectionBox[!Shape.StrokeProperty] = new DynamicResourceExtension("SelectionBorderBrush");
                _selectionBox[!Shape.FillProperty] = new DynamicResourceExtension("SelectionBackgroundBrush");
                overlay.Children.Add(_selectionBox);
                UpdateSelectionBox(point);
                _view.BeginInteractionCursorCapture(e.Pointer, SelectToolCursor);
                e.Handled = true;
                return true;
            }
            return false;
        }

        _cycleOnRelease = _cyclePoint is { } previous &&
            IsWithinClickTolerance(previous, point) && _cycleRevision == _view.EditorCore.Revision &&
            _selectedShape?.Tag is Annotation selected && hits.Contains(selected.Id);
        if (e.ClickCount == 2 && !_cycleOnRelease && TryHandleDoubleClickEdit(hitTarget))
        {
            e.Handled = true;
            return true;
        }

        if (!_cycleOnRelease) SetSelectedShape(hitTarget);
        _pressClickCount = e.ClickCount;
        _pressPoint = _lastDragPoint = point;
        _isDraggingShape = true;
        _selectionDragPointer = e.Pointer;
        _view.BeginInteractionCursorCapture(e.Pointer, CursorAssetLoader.CustomCursorKind.ClosedHand);
        e.Handled = true;
        return true;
    }

    private bool IsWithinClickTolerance(Point a, Point b) =>
        ((Vector)a - (Vector)b).SquaredLength <= ImageClickTolerance * ImageClickTolerance;

    private static Control? FindAnnotationVisual(Canvas canvas, Guid id) =>
        canvas.Children.FirstOrDefault(control => control is not TextBox &&
            control.Tag is Annotation annotation && annotation.Id == id);

    internal bool TryCycleSelection(Point? contextPoint = null)
    {
        if (IsInteractionActive || _activeTextEditor != null ||
            (contextPoint is null && (!_hasLastPointerCanvasPoint ||
                _view.DataContext is not MainViewModel { ActiveTool: EditorTool.Select })) ||
            _view.FindControl<Canvas>("AnnotationCanvas") is not { } canvas) return false;

        var point = contextPoint ?? _lastPointerCanvasPoint;
        var hits = HitStack(point);
        if (hits.Count == 0) return false;

        int previous = -1;
        if (_selectedShape?.Tag is Annotation selected &&
            (contextPoint.HasValue || (_cyclePoint is { } anchor && IsWithinClickTolerance(anchor, point) &&
                _cycleRevision == _view.EditorCore.Revision)))
        {
            for (int i = 0; i < hits.Count; i++)
            {
                if (hits[i] == selected.Id) { previous = i; break; }
            }
        }

        if (FindAnnotationVisual(canvas, hits[(previous + 1) % hits.Count]) is not { } visual)
            return false;

        SetSelectedShape(visual);
        _cyclePoint = point;
        _cycleRevision = _view.EditorCore.Revision;
        return true;
    }

    private bool TryHandleDoubleClickEdit(Control hitTarget)
    {
        switch (hitTarget)
        {
            case OutlinedTextControl otc:
                SetSelectedShape(otc);
                ShowTextEditor(otc);
                return true;
            case SpeechBalloonControl balloon:
                SetSelectedShape(balloon);
                ShowSpeechBalloonTextEditor(balloon);
                return true;
            case StepControl step:
                SetSelectedShape(step);
                ShowNumberTextEditor(step);
                return true;
            default:
                return false;
        }
    }

    public bool OnPointerMoved(object sender, PointerEventArgs e)
    {
        var canvas = _view.FindControl<Canvas>("AnnotationCanvas");
        if (canvas == null) return false;

        var currentPoint = e.GetPosition(canvas);
        _currentKeyModifiers = e.KeyModifiers;
        _lastPointerCanvasPoint = currentPoint;
        _hasLastPointerCanvasPoint = true;
        if (_cyclePoint is { } anchor && !IsWithinClickTolerance(anchor, currentPoint))
            _cyclePoint = null;

        if (_selectionBox is not null)
        {
            UpdateSelectionBox(currentPoint);
            e.Handled = true;
            return true;
        }

        if (_isDraggingHandle && _draggedHandle != null && _selectedShape != null)
        {
            UpdateCanvasCursorForSelectionInteraction();
            RefreshSelectionHandleCursors();
            if (_beforeGesture != null || currentPoint != _pressPoint)
            {
                if (_beforeGesture is null)
                {
                    string handleLabel = string.Equals(_draggedHandle.Tag?.ToString(), "Rotate", StringComparison.Ordinal)
                        ? Localization.Strings.History_RotateAnnotation
                        : Localization.Strings.History_ResizeAnnotation;
                    _beforeGesture = _view.EditorCore.CaptureAnnotationEdit(handleLabel);
                    if (_draggedHandle.Tag?.ToString() == SegmentCenterHandleTag &&
                        _selectedShape.Tag is ICurvedSegmentAnnotation segment &&
                        CurvedSegmentHelper.SupportsCurve(segment))
                    {
                        CurvedSegmentHelper.EnsureCurveActivated(segment);
                    }
                }
                HandleResize(currentPoint, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }
            e.Handled = true;
            return true;
        }

        if (_isDraggingShape && _selectedShape != null)
        {
            UpdateCanvasCursorForSelectionInteraction();
            if (_beforeGesture != null || !IsWithinClickTolerance(_pressPoint, currentPoint))
            {
                _beforeGesture ??= _view.EditorCore.CaptureAnnotationEdit(Localization.Strings.History_MoveAnnotation);
                _cyclePoint = null;
                HandleMove(currentPoint);
            }
            e.Handled = true;
            return true;
        }

        if (_view.DataContext is MainViewModel ignoreVm && ShouldIgnoreSelection(ignoreVm, e.KeyModifiers))
        {
            ClearHoverOutline();
            return false;
        }

        // Update hover state when not dragging
        UpdateHoverState(canvas, currentPoint);

        return false;
    }

    internal void RefreshHoverFeedback(KeyModifiers keyModifiers)
    {
        _currentKeyModifiers = keyModifiers;

        if (IsSelectionInteractionActive())
        {
            return;
        }

        UpdateSelectionHandles();

        if (_view.DataContext is not MainViewModel vm)
        {
            return;
        }

        if (ShouldIgnoreSelection(vm, keyModifiers))
        {
            ClearHoverOutline();
            return;
        }

        if (!_hasLastPointerCanvasPoint)
        {
            return;
        }

        var canvas = _view.FindControl<Canvas>("AnnotationCanvas");
        if (canvas == null)
        {
            return;
        }

        UpdateHoverState(canvas, _lastPointerCanvasPoint);
    }

    public bool OnPointerReleased(object sender, PointerReleasedEventArgs e)
    {
        _currentKeyModifiers = e.KeyModifiers;
        if (_selectionBox is not null && _view.FindControl<Canvas>("AnnotationCanvas") is { } selectionCanvas)
        {
            var point = e.GetPosition(selectionCanvas);
            CancelSelectionBox();
            if (!IsWithinClickTolerance(_pressPoint, point))
            {
                var bounds = new Rect(_pressPoint, point).Normalize();
                _selectedShapes.AddRange(selectionCanvas.Children.Where(control =>
                    control is not TextBox && control.Tag is Annotation { CanSelect: true } &&
                    bounds.Contains(GetLogicalRect(control))));
                UpdateSelectionFeedback();
            }
            return true;
        }

        if (!_isDraggingHandle && !_isDraggingShape) return false;

        bool wasDraggingShape = _isDraggingShape;
        bool hadGeometryEdit = _beforeGesture is not null;
        FinishSelectionDrag();
        e.Pointer.Capture(null);

        if (!hadGeometryEdit && wasDraggingShape && _view.DataContext is MainViewModel { ActiveTool: EditorTool.Select } &&
            _view.FindControl<Canvas>("AnnotationCanvas") is { } canvas)
        {
            _lastPointerCanvasPoint = e.GetPosition(canvas);
            if (_cycleOnRelease && _pressClickCount == 2 && _selectedShape is { } shape && TryHandleDoubleClickEdit(shape))
            {
                _cyclePoint = null;
            }
            else if (_cycleOnRelease)
            {
                if (TryCycleSelection() && _activeTextEditor is null && SelectedCount == 1 &&
                    _selectedShape?.Tag is Annotation cycledAnnotation)
                {
                    _view.FocusAnnotationFeedback(cycledAnnotation, panIntoView: true);
                }
            }
            else
            {
                _cyclePoint = _pressPoint;
                _cycleRevision = _view.EditorCore.Revision;
                if (_activeTextEditor is null && SelectedCount == 1 &&
                    _selectedShape?.Tag is Annotation clickedAnnotation)
                {
                    _view.FocusAnnotationFeedback(clickedAnnotation, panIntoView: true);
                }
            }
        }
        return true;
    }

    private void UpdateSelectionBox(Point point)
    {
        if (_selectionBox is not { } box) return;
        var bounds = new Rect(_pressPoint, point).Normalize();
        Canvas.SetLeft(box, ToOverlayCoordinate(bounds.Left));
        Canvas.SetTop(box, ToOverlayCoordinate(bounds.Top));
        box.Width = bounds.Width;
        box.Height = bounds.Height;
    }

    internal bool CancelSelectionBox()
    {
        if (_selectionBox is not { } box) return false;
        var pointer = _selectionBoxPointer;
        _selectionBox = null;
        _selectionBoxPointer = null;
        if (box.Parent is Canvas overlay)
            overlay.Children.Remove(box);
        _view.RestoreEditorSurfaceCursorForActiveTool();
        if (pointer?.Captured is Control { Name: "InteractionCaptureLayer" })
            pointer.Capture(null);
        return true;
    }

    internal void OnCaptureLost(IPointer pointer)
    {
        if (ReferenceEquals(_selectionBoxPointer, pointer))
            CancelSelectionBox();
        if (ReferenceEquals(_selectionDragPointer, pointer))
            FinishSelectionDrag();
    }

    private void FinishSelectionDrag()
    {
        _selectionDragPointer = null;
        _isDraggingHandle = false;
        _draggedHandle = null;
        _isDraggingShape = false;
        UpdateCanvasCursorForSelectionInteraction();
        RefreshSelectionHandleCursors();

        if (_beforeGesture is not { } before) return;
        _beforeGesture = null;
        if (_selectedShape?.Tag is Annotation edited)
        {
            if (edited is BaseEffectAnnotation) RequestUpdateEffect?.Invoke(_selectedShape);
            _view.EditorCore.CommitGeometryEdit(before, edited);
        }
        else before.Dispose();
    }

    private void HandleResize(Point currentPoint, bool isShiftHeld = false)
    {
        if (_selectedShape == null || _draggedHandle == null)
        {
            return;
        }

        var handleTag = _draggedHandle.Tag?.ToString();
        if (string.IsNullOrEmpty(handleTag))
        {
            return;
        }

        var deltaX = currentPoint.X - _startPoint.X;
        var deltaY = currentPoint.Y - _startPoint.Y;

        // Special handling for line/arrow endpoints and curve control point.
        if (_selectedShape is global::Avalonia.Controls.Shapes.Path segmentPath
            && segmentPath.Tag is Annotation segmentAnnotation
            && segmentPath.Tag is ICurvedSegmentAnnotation curvedSegment)
        {
            var startPoint = new Point(curvedSegment.StartPoint.X, curvedSegment.StartPoint.Y);
            var endPoint = new Point(curvedSegment.EndPoint.X, curvedSegment.EndPoint.Y);

            if (handleTag == SegmentStartHandleTag)
            {
                startPoint = isShiftHeld
                    ? EditorInputController.SnapTo45Degrees(endPoint, currentPoint)
                    : currentPoint;
                CurvedSegmentHelper.SetEndpoints(curvedSegment, ToSKPoint(startPoint), ToSKPoint(endPoint));
            }
            else if (handleTag == SegmentEndHandleTag)
            {
                endPoint = isShiftHeld
                    ? EditorInputController.SnapTo45Degrees(startPoint, currentPoint)
                    : currentPoint;
                CurvedSegmentHelper.SetEndpoints(curvedSegment, ToSKPoint(startPoint), ToSKPoint(endPoint));
            }
            else if (handleTag == SegmentCenterHandleTag)
            {
                CurvedSegmentHelper.SetCurvePoint(curvedSegment, ToSKPoint(currentPoint));
            }

            AnnotationVisualFactory.UpdateVisualControl(segmentPath, segmentAnnotation);
            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        // Special handling for SpeechBalloonControl tail dragging
        if (_selectedShape is SpeechBalloonControl balloonControl && balloonControl.Annotation is SpeechBalloonAnnotation balloon && balloon.TailEnabled && handleTag == "BalloonTail")
        {
            balloon.SetTailPoint(balloon.GetTailPointFromVisual(currentPoint));
            AnnotationVisualFactory.UpdateVisualControl(
                balloonControl,
                balloon,
                AnnotationVisualMode.Persisted,
                _view.EditorCore.CanvasSize.Width,
                _view.EditorCore.CanvasSize.Height);
            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        if (_selectedShape is StepControl stepControl && stepControl.Annotation is NumberAnnotation number && number.TailEnabled && handleTag == "StepTail")
        {
            number.SetTailPoint(new SKPoint((float)currentPoint.X, (float)currentPoint.Y));
            AnnotationVisualFactory.UpdateVisualControl(
                stepControl,
                number,
                AnnotationVisualMode.Persisted,
                _view.EditorCore.CanvasSize.Width,
                _view.EditorCore.CanvasSize.Height);
            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        if (_selectedShape.Tag is MagnifyAnnotation magnify && handleTag == MagnifySourceHandleTag)
        {
            magnify.SourcePoint = ToSKPoint(currentPoint);
            RequestUpdateEffect?.Invoke(_selectedShape);
            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        if (handleTag == "Rotate"
            && TryGetRotatableAnnotation(_selectedShape, out Annotation? rotatableAnnotation)
            && rotatableAnnotation != null)
        {
            ApplyRotationToSelectedShape(currentPoint, rotatableAnnotation, isShiftHeld);
            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        if (TryGetRotatableAnnotation(_selectedShape, out Annotation? resizableRotatedAnnotation)
            && resizableRotatedAnnotation is not null
            && resizableRotatedAnnotation.RotationAngle != 0
            && TryResizeRotatedAnnotation(resizableRotatedAnnotation, currentPoint, handleTag))
        {
            _startPoint = currentPoint;
            UpdateSelectionHandles();

            if (_selectedShape?.Tag is BaseEffectAnnotation)
            {
                RequestUpdateEffect?.Invoke(_selectedShape);
            }

            return;
        }

        // Regular shapes
        var shapeRect = GetLogicalRect(_selectedShape);
        var left = shapeRect.Left;
        var top = shapeRect.Top;
        var width = shapeRect.Width;
        var height = shapeRect.Height;

        // Special handling for SpeechBalloonControl resizing
        if (_selectedShape is SpeechBalloonControl resizeBalloonControl && resizeBalloonControl.Annotation is SpeechBalloonAnnotation resizeBalloon)
        {
            double newLeft = left;
            double newTop = top;
            double newWidth = width;
            double newHeight = height;

            if (handleTag.Contains("Right")) newWidth = Math.Max(20, width + deltaX);
            else if (handleTag.Contains("Left")) { var change = Math.Min(width - 20, deltaX); newLeft += change; newWidth -= change; }

            if (handleTag.Contains("Bottom")) newHeight = Math.Max(20, height + deltaY);
            else if (handleTag.Contains("Top")) { var change = Math.Min(height - 20, deltaY); newTop += change; newHeight -= change; }

            ApplyResizedBounds(resizeBalloon, newLeft, newTop, newWidth, newHeight);

            _startPoint = currentPoint;
            UpdateSelectionHandles();
            return;
        }

        if (_selectedShape is global::Avalonia.Controls.Shapes.Rectangle
            || _selectedShape is global::Avalonia.Controls.Shapes.Ellipse
            || _selectedShape is Grid
            || _selectedShape is OutlinedTextControl)
        {
            Rect resized = SelectionResizeNode.Resize(shapeRect, handleTag, new Vector(deltaX, deltaY));

            Canvas.SetLeft(_selectedShape, resized.Left);
            Canvas.SetTop(_selectedShape, resized.Top);
            _selectedShape.Width = resized.Width;
            _selectedShape.Height = resized.Height;

            // Sync annotation points for hit testing
            if (_selectedShape.Tag is Annotation annotation)
            {
                var bounds = GetResizedModelBounds(annotation, resized.Left, resized.Top, resized.Width, resized.Height);
                annotation.StartPoint = new SKPoint(bounds.Left, bounds.Top);
                annotation.EndPoint = new SKPoint(bounds.Right, bounds.Bottom);
                if (annotation is BaseEffectAnnotation)
                    AnnotationVisualFactory.UpdateVisualControl(_selectedShape, annotation);
            }
        }

        _startPoint = currentPoint;
        UpdateSelectionHandles();

        // Real-time effect update during resize
        if (_selectedShape?.Tag is BaseEffectAnnotation)
        {
            RequestUpdateEffect?.Invoke(_selectedShape);
        }
    }

    private bool TryResizeRotatedAnnotation(Annotation annotation, Point currentPoint, string handleTag)
    {
        if (_selectedShape == null || !TryGetHandleDirection(handleTag, out int horizontalDirection, out int verticalDirection))
        {
            return false;
        }

        var bounds = GetLogicalRect(_selectedShape);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return false;
        }

        double minWidth = annotation is TextAnnotation ? 10 : 1;
        double minHeight = annotation is TextAnnotation ? 10 : 1;
        Point origin = default;

        // Project the drag point into the annotation's local axes so resize follows the rotated frame.
        Point localCenter = UnrotatePoint(bounds.Center, origin, annotation.RotationAngle);
        Point localPointer = UnrotatePoint(currentPoint, origin, annotation.RotationAngle);

        double halfWidth = bounds.Width / 2.0;
        double halfHeight = bounds.Height / 2.0;
        double anchorX = localCenter.X - (horizontalDirection * halfWidth);
        double anchorY = localCenter.Y - (verticalDirection * halfHeight);
        double newLocalCenterX = localCenter.X;
        double newLocalCenterY = localCenter.Y;
        double newWidth = bounds.Width;
        double newHeight = bounds.Height;

        if (horizontalDirection != 0)
        {
            double clampedPointerX = horizontalDirection < 0
                ? Math.Min(localPointer.X, anchorX - minWidth)
                : Math.Max(localPointer.X, anchorX + minWidth);

            newWidth = Math.Abs(anchorX - clampedPointerX);
            newLocalCenterX = (anchorX + clampedPointerX) / 2.0;
        }

        if (verticalDirection != 0)
        {
            double clampedPointerY = verticalDirection < 0
                ? Math.Min(localPointer.Y, anchorY - minHeight)
                : Math.Max(localPointer.Y, anchorY + minHeight);

            newHeight = Math.Abs(anchorY - clampedPointerY);
            newLocalCenterY = (anchorY + clampedPointerY) / 2.0;
        }

        Point newWorldCenter = RotatePoint(new Point(newLocalCenterX, newLocalCenterY), origin, annotation.RotationAngle);
        ApplyResizedBounds(annotation, newWorldCenter.X - (newWidth / 2.0), newWorldCenter.Y - (newHeight / 2.0), newWidth, newHeight);
        return true;
    }

    private void ApplyResizedBounds(Annotation annotation, double left, double top, double width, double height)
    {
        if (_selectedShape == null)
        {
            return;
        }

        var previousBounds = annotation.GetBounds();
        var newBounds = GetResizedModelBounds(annotation, left, top, width, height);

        Canvas.SetLeft(_selectedShape, left);
        Canvas.SetTop(_selectedShape, top);
        _selectedShape.Width = Math.Max(1, width);
        _selectedShape.Height = Math.Max(1, height);

        annotation.StartPoint = new SKPoint(newBounds.Left, newBounds.Top);
        annotation.EndPoint = new SKPoint(newBounds.Right, newBounds.Bottom);

        if (annotation is SpeechBalloonAnnotation balloon)
        {
            balloon.ResizeTail(previousBounds, newBounds);
        }

        if (annotation.RotationAngle != 0)
        {
            _selectedShape.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);
            _selectedShape.RenderTransform = new RotateTransform(annotation.RotationAngle);
        }

        AnnotationVisualFactory.UpdateVisualControl(
            _selectedShape,
            annotation,
            AnnotationVisualMode.Persisted,
            _view.EditorCore.CanvasSize.Width,
            _view.EditorCore.CanvasSize.Height);

        _selectedShape.InvalidateVisual();
        _selectedShape.InvalidateMeasure();
    }

    private static SKRect GetResizedModelBounds(Annotation annotation, double left, double top, double width, double height)
    {
        var bounds = new SKRect((float)left, (float)top, (float)(left + width), (float)(top + height));
        if (annotation is BaseEffectAnnotation)
        {
            // 两端分别舍入为单精度时，可能把手柄已限制为 1 px 的一边缩到 1 px 以下。
            if (width >= 1 && bounds.Width < 1)
                bounds.Right = GetMinimumEffectEnd(bounds.Left);
            if (height >= 1 && bounds.Height < 1)
                bounds.Bottom = GetMinimumEffectEnd(bounds.Top);
        }

        return bounds;
    }

    private static float GetMinimumEffectEnd(float start)
    {
        float end = (float)((double)start + 1);
        return end - start >= 1 ? end : MathF.BitIncrement(end);
    }

    private static bool TryGetHandleDirection(string handleTag, out int horizontalDirection, out int verticalDirection)
    {
        return SelectionResizeNode.TryGetDirection(handleTag, out horizontalDirection, out verticalDirection);
    }

    /// <summary>以单次撤销操作微移所有选中的标注。</summary>
    public void MoveSelectedShape(double deltaX, double deltaY)
    {
        if (SelectedCount == 0 || deltaX == 0 && deltaY == 0) return;

        var before = _view.EditorCore.CaptureAnnotationEdit(Localization.Strings.History_MoveAnnotation);
        bool committed = false;
        try
        {
            foreach (var shape in _selectedShapes)
                MoveShape(shape, deltaX, deltaY);

            UpdateSelectionHandles();
            committed = true;
            _view.EditorCore.CommitAnnotationEdit(before);
        }
        finally
        {
            if (!committed)
                before.Dispose();
        }
    }

    private void HandleMove(Point currentPoint)
    {
        if (_selectedShape is not { } shape) return;

        MoveShape(shape, currentPoint.X - _lastDragPoint.X, currentPoint.Y - _lastDragPoint.Y);
        _lastDragPoint = currentPoint;
        UpdateSelectionHandles();
    }

    private void MoveShape(Control shape, double deltaX, double deltaY)
    {
        if (shape.Tag is not Annotation annotation) return;

        annotation.MoveBy((float)deltaX, (float)deltaY);
        AnnotationVisualFactory.UpdateVisualControl(shape, annotation);
        if (annotation is BaseEffectAnnotation)
            RequestUpdateEffect?.Invoke(shape);
    }

    public void UpdateSelectionHandles()
    {
        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay == null) return;

        foreach (var handle in _selectionHandles)
        {
            overlay.Children.Remove(handle);
        }
        _selectionHandles.Clear();

        if (SelectedCount > 1)
        {
            foreach (var shape in _selectedShapes)
            {
                var bounds = GetLogicalRect(shape).Inflate(2);
                var outline = new Rectangle
                {
                    Width = bounds.Width,
                    Height = bounds.Height,
                    StrokeThickness = 1,
                    StrokeDashArray = [3, 3],
                    IsHitTestVisible = false,
                    RenderTransform = shape.RenderTransform,
                    RenderTransformOrigin = shape.RenderTransformOrigin
                };
                outline[!Shape.StrokeProperty] = new DynamicResourceExtension("SelectionBorderBrush");
                Canvas.SetLeft(outline, ToOverlayCoordinate(bounds.Left));
                Canvas.SetTop(outline, ToOverlayCoordinate(bounds.Top));
                _selectionHandles.Add(outline);
                overlay.Children.Add(outline);
            }
            return;
        }

        if (_selectedShape == null) return;

        if (ShouldSuppressSelectionHandles()) return;

        if (_selectedShape is global::Avalonia.Controls.Shapes.Path segmentPath
            && segmentPath.Tag is ICurvedSegmentAnnotation curvedSegment)
        {
            CreateHandle(curvedSegment.StartPoint.X, curvedSegment.StartPoint.Y, SegmentStartHandleTag);
            CreateHandle(curvedSegment.EndPoint.X, curvedSegment.EndPoint.Y, SegmentEndHandleTag);

            if (CurvedSegmentHelper.SupportsCurve(curvedSegment))
            {
                var curvePoint = CurvedSegmentHelper.GetEffectiveCurvePoint(curvedSegment);
                CreateHandle(curvePoint.X, curvePoint.Y, SegmentCenterHandleTag);
            }

            UpdateHoverOutline();
            return;
        }

        if (_selectedShape is SpeechBalloonControl balloonControl && balloonControl.Annotation is SpeechBalloonAnnotation balloon)
        {
            if (balloon.TailEnabled)
            {
                if (!balloon.HasTailPoint)
                {
                    balloon.EnsureTailPointInitialized();
                    AnnotationVisualFactory.UpdateVisualControl(
                        balloonControl,
                        balloon,
                        AnnotationVisualMode.Persisted,
                        _view.EditorCore.CanvasSize.Width,
                        _view.EditorCore.CanvasSize.Height);
                }
            }

            if (TryCreateRotatableSelectionHandles(balloonControl, overlay))
            {
                if (balloon.TailEnabled)
                {
                    Point rotatedTailHandle = balloon.GetTailHandlePoint();
                    CreateHandle(rotatedTailHandle.X, rotatedTailHandle.Y, "BalloonTail");
                }

                UpdateHoverOutline();
                return;
            }

            UpdateHoverOutline();
            return;
        }

        if (_selectedShape is StepControl stepControl && stepControl.Annotation is NumberAnnotation number)
        {
            if (number.TailEnabled)
            {
                var tailHandlePoint = number.GetTailHandlePoint();
                CreateHandle(tailHandlePoint.X, tailHandlePoint.Y, "StepTail");
            }

            UpdateHoverOutline();
            return;
        }

        if (_selectedShape is Polyline
            || _selectedShape is global::Avalonia.Controls.Shapes.Path { Tag: FreehandAnnotation })
        {
            UpdateHoverOutline();
            return;
        }

        if (TryCreateRotatableSelectionHandles(_selectedShape, overlay))
        {
            return;
        }

        if (_selectedShape is Grid)
        {
            UpdateHoverOutline();
            return;
        }

        var boundsRect = GetLogicalRect(_selectedShape);
        var width = boundsRect.Width;
        var height = boundsRect.Height;

        if (width <= 0 || height <= 0) return;

        var shapeLeft = boundsRect.Left;
        var shapeTop = boundsRect.Top;

        Rect selectionBounds = new(shapeLeft, shapeTop, width, height);
        foreach (SelectionResizeNodeKind node in SelectionResizeNode.RectangleNodes)
        {
            Point position = SelectionResizeNode.GetPosition(selectionBounds, node);
            CreateHandle(position.X, position.Y, node.ToString());
        }
        UpdateHoverOutline();
    }

    private bool TryCreateRotatableSelectionHandles(Control shape, Canvas overlay)
    {
        if (!TryGetRotatableAnnotation(shape, out Annotation? annotation))
        {
            return false;
        }

        if (annotation == null)
        {
            return false;
        }

        var bounds = GetLogicalRect(shape);
        double left = bounds.Left;
        double top = bounds.Top;
        double width = bounds.Width;
        double height = bounds.Height;

        if (double.IsNaN(width) || width <= 0) width = 20;
        if (double.IsNaN(height) || height <= 0) height = 20;

        Point center = new(left + width / 2, top + height / 2);
        double rotationAngle = annotation.RotationAngle;

        var topLeft = RotatePoint(new Point(left, top), center, rotationAngle);
        var topCenter = RotatePoint(new Point(left + width / 2, top), center, rotationAngle);
        var topRight = RotatePoint(new Point(left + width, top), center, rotationAngle);
        var rightCenter = RotatePoint(new Point(left + width, top + height / 2), center, rotationAngle);
        var bottomRight = RotatePoint(new Point(left + width, top + height), center, rotationAngle);
        var bottomCenter = RotatePoint(new Point(left + width / 2, top + height), center, rotationAngle);
        var bottomLeft = RotatePoint(new Point(left, top + height), center, rotationAngle);
        var leftCenter = RotatePoint(new Point(left, top + height / 2), center, rotationAngle);

        CreateHandle(topLeft.X, topLeft.Y, "TopLeft");
        CreateHandle(topCenter.X, topCenter.Y, "TopCenter");
        CreateHandle(topRight.X, topRight.Y, "TopRight");
        CreateHandle(rightCenter.X, rightCenter.Y, "RightCenter");
        CreateHandle(bottomRight.X, bottomRight.Y, "BottomRight");
        CreateHandle(bottomCenter.X, bottomCenter.Y, "BottomCenter");
        CreateHandle(bottomLeft.X, bottomLeft.Y, "BottomLeft");
        CreateHandle(leftCenter.X, leftCenter.Y, "LeftCenter");

        var rotateHandlePoint = RotatePoint(new Point(left + width / 2, top - 30), center, rotationAngle);
        _rotationLine = new global::Avalonia.Controls.Shapes.Line
        {
            StartPoint = ToOverlayPoint(topCenter),
            EndPoint = ToOverlayPoint(rotateHandlePoint),
            Stroke = ThemeTokens.SelectionOutlineDark,
            StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 },
            IsHitTestVisible = false
        };
        _rotationLine.SetValue(Panel.ZIndexProperty, 1);

        var rotationLineWhite = new global::Avalonia.Controls.Shapes.Line
        {
            StartPoint = ToOverlayPoint(topCenter),
            EndPoint = ToOverlayPoint(rotateHandlePoint),
            Stroke = ThemeTokens.SelectionOutlineLight,
            StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 },
            StrokeDashOffset = 3,
            IsHitTestVisible = false
        };
        rotationLineWhite.SetValue(Panel.ZIndexProperty, 1);

        overlay.Children.Add(_rotationLine);
        overlay.Children.Add(rotationLineWhite);
        _selectionHandles.Add(_rotationLine);
        _selectionHandles.Add(rotationLineWhite);

        CreateHandle(rotateHandlePoint.X, rotateHandlePoint.Y, "Rotate");
        if (annotation is MagnifyAnnotation magnify)
        {
            var source = magnify.SourcePoint;
            CreateHandle(source.X, source.Y, MagnifySourceHandleTag);
        }
        UpdateHoverOutline();
        return true;
    }

    private static bool TryGetRotatableAnnotation(Control? control, out Annotation? annotation)
    {
        switch (control)
        {
            case SpeechBalloonControl { Annotation: SpeechBalloonAnnotation balloonAnnotation }:
                annotation = balloonAnnotation;
                return true;
            case global::Avalonia.Controls.Shapes.Rectangle { Tag: BaseEffectAnnotation effectAnnotation }:
                annotation = effectAnnotation;
                return true;
            case global::Avalonia.Controls.Shapes.Rectangle { Tag: RectangleAnnotation rectangleAnnotation }:
                annotation = rectangleAnnotation;
                return true;
            case global::Avalonia.Controls.Shapes.Ellipse { Tag: EllipseAnnotation ellipseAnnotation }:
                annotation = ellipseAnnotation;
                return true;
            case OutlinedTextControl { Tag: TextAnnotation textAnnotation }:
                annotation = textAnnotation;
                return true;
            default:
                annotation = null;
                return false;
        }
    }

    private void ApplyRotationToSelectedShape(Point currentPoint, Annotation annotation, bool isShiftHeld)
    {
        if (_selectedShape == null)
        {
            return;
        }

        var bounds = GetLogicalRect(_selectedShape);
        double centerX = bounds.Left + bounds.Width / 2;
        double centerY = bounds.Top + bounds.Height / 2;
        double dx = currentPoint.X - centerX;
        double dy = currentPoint.Y - centerY;
        double angleRad = Math.Atan2(dx, -dy);
        double angleDeg = angleRad * 180.0 / Math.PI;

        if (isShiftHeld)
        {
            angleDeg = Math.Round(angleDeg / 45.0) * 45.0;
        }

        annotation.RotationAngle = (float)angleDeg;

        AnnotationVisualFactory.UpdateVisualControl(
            _selectedShape,
            annotation,
            AnnotationVisualMode.Persisted,
            _view.EditorCore.CanvasSize.Width,
            _view.EditorCore.CanvasSize.Height);

        if (annotation is BaseEffectAnnotation)
        {
            RequestUpdateEffect?.Invoke(_selectedShape);
        }
    }

    private void CreateHandle(double x, double y, string tag)
    {
        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay == null) return;

        Border handleBorder = SelectionResizeNode.Create(
            x,
            y,
            tag,
            SelectionResizeNode.GetResizeCursor(tag),
            EditorView.OverlayCanvasBleed);

        overlay.Children.Add(handleBorder);
        _selectionHandles.Add(handleBorder);
    }

    private bool IsSelectionInteractionActive()
    {
        return _isDraggingHandle || _isDraggingShape || _selectionBox is not null;
    }

    private void RefreshSelectionHandleCursors()
    {
        foreach (var handle in _selectionHandles)
        {
            if (handle is Border border)
            {
                border.Cursor = SelectionResizeNode.GetResizeCursor(border.Tag);
            }
        }
    }

    private void UpdateCanvasCursorForSelectionInteraction()
    {
        if (IsSelectionInteractionActive())
        {
            _view.ApplyInteractionCursor(CursorAssetLoader.CustomCursorKind.ClosedHand);
        }
        else
        {
            _view.RestoreEditorSurfaceCursorForActiveTool();
        }
    }

    private Cursor GetDefaultCanvasCursor()
    {
        if (_view.DataContext is not MainViewModel vm)
        {
            return SelectToolCursor;
        }

        return vm.ActiveTool switch
        {
            EditorTool.Select => SelectToolCursor,
            _ => _view.GetCrosshairCursor()
        };
    }

    /// <summary>以单次撤销操作删除所有选中的标注。</summary>
    public void PerformDelete()
    {
        if (SelectedCount == 0) return;

        var visuals = _selectedShapes.ToArray();
        var annotations = visuals.Select(visual => visual.Tag).OfType<Annotation>().ToArray();
        if (_activeTextEditor?.Tag is Annotation edited && annotations.Contains(edited))
            _finishTextEdit?.Invoke(false);

        if (!_view.EditorCore.RemoveAnnotations(annotations)) return;

        foreach (var visual in visuals)
        {
            if (visual.Parent is Canvas canvas)
                canvas.Children.Remove(visual);
        }
        ClearSelection();
    }

    private void UpdateHoverState(Canvas canvas, Point currentPoint)
    {
        var tool = (_view.DataContext as MainViewModel)?.ActiveTool ?? EditorTool.Select;
        var hitShape = tool == EditorTool.Select
            ? HitTestShape(canvas, currentPoint)
            : FindToolHit(canvas, HitStack(currentPoint), tool);

        // If we're hovering over the selected shape, keep showing ant lines on it
        // Otherwise, show ant lines on the hovered (unselected) shape
        if (hitShape == _selectedShape && _selectedShape != null)
        {
            // Keep showing ant lines on selected shape
            if (_hoveredShape != _selectedShape)
            {
                ClearHoverOutline();
                _hoveredShape = _selectedShape;
            }
            ApplyHoveredShapeCursor();
            UpdateHoverOutline();
        }
        else if (hitShape != _hoveredShape)
        {
            // Hovering over a different shape (or no shape)
            ClearHoverOutline();
            _hoveredShape = hitShape;

            if (_hoveredShape != null)
            {
                ApplyHoveredShapeCursor();
                UpdateHoverOutline();
            }
        }
        else if (_hoveredShape != null)
        {
            // Shape is still hovered, update outline position (in case shape moved)
            ApplyHoveredShapeCursor();
            UpdateHoverOutline();
        }
    }

    private static Control? FindToolHit(Canvas canvas, IReadOnlyList<Guid> hits, EditorTool tool) =>
        hits.Select(id => FindAnnotationVisual(canvas, id))
            .FirstOrDefault(control => control?.Tag is Annotation annotation && EditorCore.MatchesDrawingTool(annotation, tool));

    private static bool ShouldIgnoreSelection(MainViewModel vm, KeyModifiers keyModifiers)
    {
        return vm.ActiveTool == EditorTool.Freehand ||
            vm.ActiveTool != EditorTool.Select && keyModifiers.HasFlag(KeyModifiers.Control);
    }

    private bool ShouldSuppressSelectionHandles()
    {
        return !IsSelectionInteractionActive()
            && _selectedShape != null
            && _view.DataContext is MainViewModel vm
            && ShouldIgnoreSelection(vm, _currentKeyModifiers);
    }

    /// <summary>按从上到下的绘制顺序返回原图坐标下的标注身份。</summary>
    public IReadOnlyList<Guid> HitStack(Point imagePoint)
    {
        var annotations = _view.EditorCore.Annotations;
        var hits = new List<Guid>();
        var point = ToSKPoint(imagePoint);
        var tolerance = (float)ImageClickTolerance;
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            if (annotations[i].CanSelect && annotations[i].HitTest(point, tolerance))
            {
                hits.Add(annotations[i].Id);
            }
        }
        return hits;
    }

    public Control? HitTestShape(Canvas canvas, Point currentPoint)
    {
        foreach (var id in HitStack(currentPoint))
        {
            if (FindAnnotationVisual(canvas, id) is { } control) return control;
        }
        return null;
    }

    private void ClearHoverOutline()
    {
        if (_hoveredShape != null)
        {
            _view.SyncAnnotationCursor(_hoveredShape);
        }

        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (_hoverOutlineBlack != null)
        {
            overlay?.Children.Remove(_hoverOutlineBlack);
            _hoverOutlineBlack = null;
        }
        if (_hoverOutlineWhite != null)
        {
            overlay?.Children.Remove(_hoverOutlineWhite);
            _hoverOutlineWhite = null;
        }
        if (_hoverPolylineBlack != null)
        {
            overlay?.Children.Remove(_hoverPolylineBlack);
            _hoverPolylineBlack = null;
        }
        if (_hoverPolylineWhite != null)
        {
            overlay?.Children.Remove(_hoverPolylineWhite);
            _hoverPolylineWhite = null;
        }
        if (_hoverEllipseBlack != null)
        {
            overlay?.Children.Remove(_hoverEllipseBlack);
            _hoverEllipseBlack = null;
        }
        if (_hoverEllipseWhite != null)
        {
            overlay?.Children.Remove(_hoverEllipseWhite);
            _hoverEllipseWhite = null;
        }
        _hoveredShape = null;
    }

    internal void RefreshHoveredShapeCursor()
    {
        ApplyHoveredShapeCursor();
    }

    private void ApplyHoveredShapeCursor()
    {
        if (_hoveredShape == null)
        {
            return;
        }

        _view.ApplyAnnotationCursor(_hoveredShape, SelectToolCursor);
    }

    private void UpdateHoverOutline()
    {
        if (_hoveredShape == null) return;

        var overlay = _view.FindControl<Canvas>("OverlayCanvas");
        if (overlay == null) return;

        // 1. Path-based Outline (Polyline)
        // Used for Line, Arrow (Path), and Freehand (Polyline) to show outline along the stroke
        IList<Point>? outlinePoints = null;

        if (_hoveredShape is global::Avalonia.Controls.Shapes.Path curvedPath && curvedPath.Tag is ICurvedSegmentAnnotation curvedSegment)
        {
            outlinePoints = CurvedSegmentHelper.GetPathPoints(curvedSegment)
                .Select(point => new Point(point.X, point.Y))
                .ToList();
        }
        else if (_hoveredShape is global::Avalonia.Controls.Shapes.Path pointPath && pointPath.Tag is IPointBasedAnnotation pointAnnotation)
        {
            // Convert SKPoints to Avalonia Points for the outline
            outlinePoints = new List<Point>();
            foreach (var pt in pointAnnotation.Points)
            {
                outlinePoints.Add(new Point(pt.X, pt.Y));
            }
        }
        else if (_hoveredShape is Polyline polyline)
        {
            outlinePoints = polyline.Points;
        }

        if (outlinePoints != null)
        {
            if (_hoverPolylineBlack == null)
            {
                _hoverPolylineBlack = new Polyline
                {
                    Stroke = ThemeTokens.SelectionOutlineDark,
                    StrokeThickness = 1,
                    StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                    IsHitTestVisible = false
                };
                overlay.Children.Add(_hoverPolylineBlack);
            }
            if (_hoverPolylineWhite == null)
            {
                _hoverPolylineWhite = new Polyline
                {
                    Stroke = ThemeTokens.SelectionOutlineLight,
                    StrokeThickness = 1,
                    StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                    StrokeDashOffset = 3,
                    IsHitTestVisible = false
                };
                overlay.Children.Add(_hoverPolylineWhite);
            }

            var overlayPoints = new Avalonia.Collections.AvaloniaList<Point>(outlinePoints.Select(ToOverlayPoint));
            _hoverPolylineBlack.Points = overlayPoints;
            _hoverPolylineWhite.Points = overlayPoints;
            return;
        }

        // 2. Bounds-based Calculation
        double left, top, width, height;

        if (_hoveredShape is StepControl hoveredStep && hoveredStep.Annotation is NumberAnnotation hoveredNumber && hoveredNumber.IsTailVisible())
        {
            var b = hoveredNumber.GetInteractionBounds();
            left = b.Left; top = b.Top; width = b.Width; height = b.Height;
        }
        else
        {
            var hoveredRect = GetLogicalRect(_hoveredShape);
            left = hoveredRect.Left;
            top = hoveredRect.Top;
            width = hoveredRect.Width;
            height = hoveredRect.Height;
        }

        if (width <= 0 || height <= 0) return;

        // 3. Ellipse Outline (for Ellipse, Step/Number, and ellipse effect regions)
        if (_hoveredShape is Ellipse || _hoveredShape?.Tag is MagnifyAnnotation { IsEllipse: true } ||
            (_hoveredShape is StepControl hoveredStepControl && hoveredStepControl.Annotation is NumberAnnotation hoveredNumberAnnotation && !hoveredNumberAnnotation.IsTailVisible()))
        {
            if (_hoverEllipseBlack == null)
            {
                _hoverEllipseBlack = new Ellipse
                {
                    Stroke = ThemeTokens.SelectionOutlineDark,
                    StrokeThickness = 1,
                    StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                    IsHitTestVisible = false
                };
                overlay.Children.Add(_hoverEllipseBlack);
            }
            if (_hoverEllipseWhite == null)
            {
                _hoverEllipseWhite = new Ellipse
                {
                    Stroke = ThemeTokens.SelectionOutlineLight,
                    StrokeThickness = 1,
                    StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                    StrokeDashOffset = 3,
                    IsHitTestVisible = false
                };
                overlay.Children.Add(_hoverEllipseWhite);
            }

            Canvas.SetLeft(_hoverEllipseBlack, ToOverlayCoordinate(left - 2));
            Canvas.SetTop(_hoverEllipseBlack, ToOverlayCoordinate(top - 2));
            _hoverEllipseBlack.Width = width + 4;
            _hoverEllipseBlack.Height = height + 4;

            Canvas.SetLeft(_hoverEllipseWhite, ToOverlayCoordinate(left - 2));
            Canvas.SetTop(_hoverEllipseWhite, ToOverlayCoordinate(top - 2));
            _hoverEllipseWhite.Width = width + 4;
            _hoverEllipseWhite.Height = height + 4;
            ApplyHoverRotation(_hoverEllipseBlack, _hoverEllipseWhite);
            return;
        }

        // 4. Rectangle Outline (Default)
        if (_hoverOutlineBlack == null)
        {
            _hoverOutlineBlack = new global::Avalonia.Controls.Shapes.Rectangle
            {
                Stroke = ThemeTokens.SelectionOutlineDark,
                StrokeThickness = 1,
                StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                Fill = null,
                IsHitTestVisible = false
            };
            overlay.Children.Add(_hoverOutlineBlack);
        }

        if (_hoverOutlineWhite == null)
        {
            _hoverOutlineWhite = new global::Avalonia.Controls.Shapes.Rectangle
            {
                Stroke = ThemeTokens.SelectionOutlineLight,
                StrokeThickness = 1,
                StrokeDashArray = new global::Avalonia.Collections.AvaloniaList<double> { 3, 3 },
                StrokeDashOffset = 3,
                Fill = null,
                IsHitTestVisible = false
            };
            overlay.Children.Add(_hoverOutlineWhite);
        }

        Canvas.SetLeft(_hoverOutlineBlack, ToOverlayCoordinate(left - 2));
        Canvas.SetTop(_hoverOutlineBlack, ToOverlayCoordinate(top - 2));
        _hoverOutlineBlack.Width = width + 4;
        _hoverOutlineBlack.Height = height + 4;

        Canvas.SetLeft(_hoverOutlineWhite, ToOverlayCoordinate(left - 2));
        Canvas.SetTop(_hoverOutlineWhite, ToOverlayCoordinate(top - 2));
        _hoverOutlineWhite.Width = width + 4;
        _hoverOutlineWhite.Height = height + 4;

        ApplyHoverRotation(_hoverOutlineBlack, _hoverOutlineWhite);
    }

    private void ApplyHoverRotation(Control black, Control white)
    {
        var transform = TryGetRotatableAnnotation(_hoveredShape, out var annotation) &&
            annotation is { RotationAngle: not 0 }
            ? new RotateTransform(annotation.RotationAngle) : null;
        black.RenderTransformOrigin = white.RenderTransformOrigin = RelativePoint.Center;
        black.RenderTransform = white.RenderTransform = transform;
    }

    private static SKPoint ToSKPoint(Point point) => new((float)point.X, (float)point.Y);

    private void UpdateBoundsObserver()
    {
        if (_observedShape != null && _boundsHandler != null)
        {
            _observedShape.PropertyChanged -= _boundsHandler;
            _observedShape = null;
            _boundsHandler = null;
        }

        if (_selectedShape is OutlinedTextControl tb && tb.Tag is TextAnnotation textAnn)
        {
            _observedShape = tb;
            _boundsHandler = (s, args) =>
            {
                if (args.Property == Visual.BoundsProperty)
                {
                    var textRect = GetLogicalRect(tb);
                    // Handle valid size (ignore 0x0 or uninitialized)
                    if (textRect.Width > 0 && textRect.Height > 0)
                    {
                        var left = textRect.Left;
                        var top = textRect.Top;

                        // Sync visual bounds to annotation model
                        // This ensures hit tests (which rely on annotation start/end points) are accurate
                        textAnn.StartPoint = new SKPoint((float)left, (float)top);
                        textAnn.EndPoint = new SKPoint((float)(left + textRect.Width), (float)(top + textRect.Height));

                        // Refresh selection handles to match new bounds
                        UpdateSelectionHandles();
                    }
                }
            };
            _observedShape.PropertyChanged += _boundsHandler;
        }
    }

    private static Rect GetLogicalRect(Control control)
    {
        if (control is SpeechBalloonControl balloonControl && balloonControl.Annotation is SpeechBalloonAnnotation balloonAnnotation)
        {
            return ToRect(balloonAnnotation.GetBounds());
        }

        if (control.Tag is Annotation annotation)
        {
            var annotationRect = ToRect(annotation.GetBounds());
            if (annotationRect.Width > 0 && annotationRect.Height > 0)
            {
                return annotationRect;
            }
        }

        var left = Canvas.GetLeft(control);
        var top = Canvas.GetTop(control);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        if (control.Parent is Canvas parent && parent.Name == "OverlayCanvas")
        {
            left -= EditorView.OverlayCanvasBleed;
            top -= EditorView.OverlayCanvasBleed;
        }

        var width = control.Width;
        var height = control.Height;

        if (double.IsNaN(width) || width <= 0) width = control.DesiredSize.Width;
        if (double.IsNaN(height) || height <= 0) height = control.DesiredSize.Height;

        // Last-resort fallback for controls that have not been initialized with explicit size.
        if (width <= 0 || height <= 0)
        {
            width = control.Bounds.Width;
            height = control.Bounds.Height;
        }

        if (double.IsNaN(width) || width < 0) width = 0;
        if (double.IsNaN(height) || height < 0) height = 0;

        return new Rect(left, top, width, height);
    }

    private static Rect ToRect(SKRect rect)
        => new Rect(rect.Left, rect.Top, rect.Width, rect.Height);
}
