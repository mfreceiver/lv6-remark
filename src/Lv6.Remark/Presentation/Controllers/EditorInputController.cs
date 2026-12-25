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
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Helpers;
using Lv6.Remark.Presentation.Rendering;
using StrokeToolSettings = Lv6.Remark.Presentation.Services.StrokeToolSettings;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Controllers;

/// <summary>处理编辑画布的绘制手势。</summary>
public class EditorInputController
{
    private readonly EditorView _view;
    private readonly EditorSelectionController _selectionController;
    private readonly EditorZoomController _zoomController;

    private Point _startPoint;
    private Point _lastDrawPoint;
    private Control? _currentShape;
    private bool _isDrawing;
    private bool _isCreatingEffect;
    private bool _isMovingShapeDuringCreation;
    private bool _wasCtrlHeldDuringDraw;
    private IPointer? _drawingPointer;
    private bool _cancelledByEscape;

    private static bool UsesCrosshairInteractionCapture(EditorTool tool)
        => tool != EditorTool.Select && tool != EditorTool.Text;

    public EditorInputController(EditorView view, EditorSelectionController selectionController, EditorZoomController zoomController)
    {
        _view = view;
        _selectionController = selectionController;
        _zoomController = zoomController;
        _view.EditorCore.NumberValuesChanged += _selectionController.RefreshNumberVisuals;
        _view.AddHandler(InputElement.KeyDownEvent, OnDrawingKeyDown, RoutingStrategies.Tunnel);
        _view.AddHandler(InputElement.KeyUpEvent, OnDrawingKeyUp, RoutingStrategies.Tunnel);
    }

    private void OnDrawingKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_isDrawing || e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None)
            return;

        CancelDrawing();
        _cancelledByEscape = true;
        e.Handled = true;
    }

    private void OnDrawingKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_cancelledByEscape || e.Key != Key.Escape) return;
        _cancelledByEscape = false;
        e.Handled = true;
    }

    private void CancelDrawing()
    {
        _isDrawing = _isCreatingEffect = _isMovingShapeDuringCreation = _wasCtrlHeldDuringDraw = false;
        if (_currentShape is { Parent: Canvas canvas } shape)
        {
            canvas.Children.Remove(shape);
            (shape.Tag as IDisposable)?.Dispose();
        }
        _currentShape = null;
        var pointer = _drawingPointer;
        _drawingPointer = null;
        if (!_zoomController.IsPanning && pointer?.Captured is Control { Name: "InteractionCaptureLayer" })
            pointer.Capture(null);
        _view.ClearInteractiveEffectPreviewCache();
        _view.RestoreEditorSurfaceCursorForActiveTool();
    }

    internal void OnCaptureLost(IPointer pointer)
    {
        if (ReferenceEquals(_drawingPointer, pointer)) CancelDrawing();
    }

    public bool IsDrawingActive => _isDrawing;

    private MainViewModel? ViewModel => _view.DataContext as MainViewModel;
    private static bool ShouldClearSelectionOnMouseDrawStart(EditorTool tool)
        => tool != EditorTool.Select;

    public void OnCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var vm = ViewModel;
        if (vm is not { HasPreviewImage: true, IsModalOpen: false }) return;

        var canvas = _view.FindControl<Canvas>("AnnotationCanvas") ?? sender as Canvas;
        if (canvas == null) return;

        var props = e.GetCurrentPoint(canvas).Properties;
        if (props.IsMiddleButtonPressed)
        {
            _zoomController.OnScrollViewerPointerPressed(_view.FindControl<ScrollViewer>("CanvasScrollViewer"), e);
            return;
        }

        if (props.IsRightButtonPressed)
        {
            var contextPoint = e.GetPosition(canvas);
            var hitTarget = vm.CanEditDocument ? _selectionController.HitTestShape(canvas, contextPoint) : null;
            if (hitTarget is null)
                _selectionController.ClearSelection();
            else
                _selectionController.SetSelectedShape(hitTarget);

            _view.OpenContextMenu(hitTarget ?? canvas, hitTarget is null ? null : contextPoint);
            e.Handled = true;
            return;
        }

        if (!vm.CanEditDocument) return;

        var selectionSender = sender ?? canvas;
        if (_selectionController.OnPointerPressed(selectionSender, e))
        {
            return;
        }

        if (!ShouldClearSelectionOnMouseDrawStart(vm.ActiveTool))
        {
            _selectionController.ClearHoverFeedback();
            return;
        }

        if (vm.ActiveTool == EditorTool.Step && !_view.EditorCore.CanAddNumber)
        {
            vm.ShowNotification(Strings.EditorView_NumberRangeExhausted);
            e.Handled = true;
            return;
        }

        _selectionController.ClearSelection();

        _startPoint = e.GetPosition(canvas);
        _lastDrawPoint = _startPoint;
        _isMovingShapeDuringCreation = false;
        _wasCtrlHeldDuringDraw = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        _isDrawing = true;
        if (UsesCrosshairInteractionCapture(vm.ActiveTool))
        {
            _drawingPointer = e.Pointer;
            _view.BeginInteractionCursorCapture(e.Pointer, CursorAssetLoader.CustomCursorKind.Crosshair);
        }

        e.Handled = true;

        var brush = new SolidColorBrush(Color.Parse(vm.SelectedColor));

        switch (vm.ActiveTool)
        {
            case EditorTool.Rectangle:
                var rectAnnotation = new RectangleAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, BorderStyle = vm.SelectedBorderStyle, FillColor = vm.FillColor, CornerRadius = vm.CornerRadius, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) };
                ApplyShadowOptions(rectAnnotation, vm);
                _currentShape = rectAnnotation.CreateVisual();
                break;
            case EditorTool.Ellipse:
                var ellipseAnnotation = new EllipseAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, BorderStyle = vm.SelectedBorderStyle, FillColor = vm.FillColor, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) };
                ApplyShadowOptions(ellipseAnnotation, vm);
                _currentShape = ellipseAnnotation.CreateVisual();
                break;
            case EditorTool.Line:
                var lineAnnotation = new LineAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, BorderStyle = vm.SelectedBorderStyle, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) };
                ApplyShadowOptions(lineAnnotation, vm);
                _currentShape = lineAnnotation.CreateVisual();
                _currentShape.IsHitTestVisible = false;
                break;
            case EditorTool.Arrow:
                var arrowAnnotation = new ArrowAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, Style = vm.SelectedArrowStyle, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) };
                ApplyShadowOptions(arrowAnnotation, vm);
                _currentShape = arrowAnnotation.CreateVisual();
                _currentShape.IsHitTestVisible = false;
                break;
            case EditorTool.Text:
                HandleTextTool(canvas);
                return;
            case EditorTool.Blur:
            case EditorTool.Pixelate:
            case EditorTool.Average:
                BaseEffectAnnotation effect = vm.CurrentEffectMode switch
                {
                    EffectMode.Pixelate => new PixelateAnnotation(),
                    EffectMode.Average => new AverageAnnotation(),
                    _ => new BlurAnnotation()
                };
                if (effect is not AverageAnnotation) effect.Amount = vm.EffectStrength;
                effect.StartPoint = effect.EndPoint = ToSKPoint(_startPoint);
                _currentShape = AnnotationVisualFactory.CreateVisualControl(effect);
                _isCreatingEffect = true;
                break;
            case EditorTool.Magnify:
                var magnify = new MagnifyAnnotation
                {
                    Amount = vm.MagnifyAmount,
                    IsEllipse = vm.MagnifyShapeIndex == 1,
                    StartPoint = ToSKPoint(_startPoint),
                    EndPoint = ToSKPoint(_startPoint)
                };
                _currentShape = magnify.CreateVisual();
                _isCreatingEffect = true;
                break;
            case EditorTool.Highlight:
                _currentShape = new HighlightAnnotation { FillColor = vm.FillColor, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) }.CreateVisual();
                _isCreatingEffect = true;
                break;
            case EditorTool.SpeechBalloon:
                var balloonAnnotation = new SpeechBalloonAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, FillColor = vm.FillColor, TextColor = vm.TextColor, FontSize = vm.FontSize, FontFamily = vm.SelectedFontFamily, IsBold = vm.TextBold, IsItalic = vm.TextItalic, HorizontalAlignment = vm.SelectedTextHorizontalAlignment, CornerRadius = vm.CornerRadius, StartPoint = ToSKPoint(_startPoint), EndPoint = ToSKPoint(_startPoint) };
                ApplyShadowOptions(balloonAnnotation, vm);
                var balloonControl = balloonAnnotation.CreateVisual();
                balloonControl.Width = 0;
                balloonControl.Height = 0;
                Canvas.SetLeft(balloonControl, _startPoint.X);
                Canvas.SetTop(balloonControl, _startPoint.Y);
                _currentShape = balloonControl;
                break;
            case EditorTool.Step:
                var numberAnnotation = new NumberAnnotation
                {
                    StrokeColor = StrokeToolSettings.Transparent,
                    StrokeWidth = vm.StrokeWidth,
                    FillColor = vm.FillColor,
                    TextColor = vm.TextColor,
                    FontSize = vm.FontSize,
                    IsBold = true,
                    IsItalic = vm.TextItalic,
                    StepType = vm.SelectedStepType,
                    TailEnabled = vm.SpeechBalloonTail,
                    StartPoint = ToSKPoint(_startPoint),
                    Number = _view.EditorCore.NumberCounter
                };
                ApplyShadowOptions(numberAnnotation, vm);

                _currentShape = numberAnnotation.CreateVisual();

                // Center the number on the click point using calculated radius
                var numberRadius = numberAnnotation.Radius;
                Canvas.SetLeft(_currentShape, _startPoint.X - numberRadius);
                Canvas.SetTop(_currentShape, _startPoint.Y - numberRadius);

                break;
            case EditorTool.Freehand:
                var path = new global::Avalonia.Controls.Shapes.Path
                {
                    Stroke = brush,
                    StrokeThickness = vm.StrokeWidth,
                    StrokeDashArray = BorderStyleDashHelper.CreateStrokeDashArray(vm.SelectedBorderStyle),
                    StrokeLineCap = BorderStyleDashHelper.CreateStrokeLineCap(vm.SelectedBorderStyle),
                    StrokeJoin = PenLineJoin.Round,
                    UseLayoutRounding = false,
                    IsHitTestVisible = false
                    // Data will be set on move
                };

                var freehand = new FreehandAnnotation { StrokeColor = vm.SelectedColor, StrokeWidth = vm.StrokeWidth, BorderStyle = vm.SelectedBorderStyle, Points = new List<SKPoint> { ToSKPoint(_startPoint) } };
                ApplyShadowOptions(freehand, vm);
                if (freehand.ShadowEnabled)
                {
                    path.Effect = Lv6.Remark.Presentation.Helpers.ShadowEffectHelper.CreateDropShadow(freehand);
                }

                path.Tag = freehand;
                path.Data = freehand.CreateSmoothedGeometry();
                _currentShape = path;
                break;
        }

        if (_currentShape != null)
        {
            _currentShape.Cursor = _view.GetCrosshairCursor();

            var currentLeft = Canvas.GetLeft(_currentShape);
            var currentTop = Canvas.GetTop(_currentShape);

            // Check for 0 OR NaN (default can be either depending on platform/version)
            bool isPositionUnset = (currentLeft == 0 || double.IsNaN(currentLeft)) &&
                                   (currentTop == 0 || double.IsNaN(currentTop));

            if (isPositionUnset
                && vm.ActiveTool != EditorTool.SpeechBalloon
                && vm.ActiveTool != EditorTool.Line
                && vm.ActiveTool != EditorTool.Arrow
                && vm.ActiveTool != EditorTool.Freehand
                && vm.ActiveTool != EditorTool.Step)
            {
                Canvas.SetLeft(_currentShape, _startPoint.X);
                Canvas.SetTop(_currentShape, _startPoint.Y);
            }

            canvas.Children.Add(_currentShape);

        }
    }

    public void OnCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        bool wasPanning = _zoomController.IsPanning;
        _zoomController.OnScrollViewerPointerMoved(_view.FindControl<ScrollViewer>("CanvasScrollViewer"), e);

        if (wasPanning && !_zoomController.IsPanning)
        {
            RestoreInteractionCaptureAfterPanning(e.Pointer);
        }

        var selectionSender = sender ?? _view;
        if (!_isDrawing && _selectionController.OnPointerMoved(selectionSender, e))
        {
            return;
        }

        if (!_isDrawing || _currentShape == null) return;

        var canvas = _view.FindControl<Canvas>("AnnotationCanvas") ?? sender as Canvas;
        if (canvas == null) return;

        var currentPoint = e.GetPosition(canvas);

        bool ctrlHeld = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (!ctrlHeld)
        {
            _isMovingShapeDuringCreation = false;
        }
        else if (CanMoveShapeDuringCreation(_currentShape) && (_isMovingShapeDuringCreation || !_wasCtrlHeldDuringDraw))
        {
            MoveShapeDuringCreation(currentPoint);
            _isMovingShapeDuringCreation = true;
            _lastDrawPoint = currentPoint;
            _wasCtrlHeldDuringDraw = true;
            return;
        }

        if (_currentShape is global::Avalonia.Controls.Shapes.Path freehandPath && freehandPath.Tag is FreehandAnnotation freehand)
        {
            freehand.Points.Add(ToSKPoint(currentPoint));
            freehandPath.Data = freehand.CreateSmoothedGeometry();
            freehandPath.InvalidateVisual();
            _lastDrawPoint = currentPoint;
            _wasCtrlHeldDuringDraw = ctrlHeld;
            return;
        }

        // Standard shape resizing
        var left = Math.Min(_startPoint.X, currentPoint.X);
        var top = Math.Min(_startPoint.Y, currentPoint.Y);
        var width = Math.Abs(currentPoint.X - _startPoint.X);
        var height = Math.Abs(currentPoint.Y - _startPoint.Y);

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            width = Math.Max(width, height);
            height = width;
            if (currentPoint.X < _startPoint.X) left = _startPoint.X - width;
            if (currentPoint.Y < _startPoint.Y) top = _startPoint.Y - height;
        }

        if (_currentShape is global::Avalonia.Controls.Shapes.Rectangle || _currentShape is global::Avalonia.Controls.Shapes.Ellipse)
        {
            Canvas.SetLeft(_currentShape, left);
            Canvas.SetTop(_currentShape, top);
            _currentShape.Width = width;
            _currentShape.Height = height;

            UpdateEffectVisual(_currentShape, left, top, width, height);

            if (_currentShape.Tag is RectangleAnnotation rectAnn) { rectAnn.StartPoint = ToSKPoint(new Point(left, top)); rectAnn.EndPoint = ToSKPoint(new Point(left + width, top + height)); }
            else if (_currentShape.Tag is EllipseAnnotation ellAnn) { ellAnn.StartPoint = ToSKPoint(new Point(left, top)); ellAnn.EndPoint = ToSKPoint(new Point(left + width, top + height)); }
            else if (_currentShape.Tag is BaseEffectAnnotation effectAnn) { effectAnn.StartPoint = ToSKPoint(new Point(left, top)); effectAnn.EndPoint = ToSKPoint(new Point(left + width, top + height)); }
        }
        else if (_currentShape is global::Avalonia.Controls.Shapes.Path linePath && linePath.Tag is LineAnnotation lineAnn)
        {
            var lineEnd = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                ? SnapTo45Degrees(_startPoint, currentPoint)
                : currentPoint;
            lineAnn.EndPoint = ToSKPoint(lineEnd);
            AnnotationVisualFactory.UpdateVisualControl(linePath, lineAnn);
        }
        else if (_currentShape is global::Avalonia.Controls.Shapes.Path arrowPath && arrowPath.Tag is ArrowAnnotation arrowAnn)
        {
            var arrowEnd = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                ? SnapTo45Degrees(_startPoint, currentPoint)
                : currentPoint;
            arrowAnn.EndPoint = ToSKPoint(arrowEnd);
            AnnotationVisualFactory.UpdateVisualControl(arrowPath, arrowAnn);
        }
        else if (_currentShape is SpeechBalloonControl balloon)
        {
            if (balloon.Annotation is SpeechBalloonAnnotation balloonAnn)
            {
                balloonAnn.StartPoint = ToSKPoint(new Point(left, top));
                balloonAnn.EndPoint = ToSKPoint(new Point(left + width, top + height));
                AnnotationVisualFactory.UpdateVisualControl(
                    balloon,
                    balloonAnn,
                    AnnotationVisualMode.Persisted,
                    _view.EditorCore.CanvasSize.Width,
                    _view.EditorCore.CanvasSize.Height);
            }
        }
        else if (_currentShape is StepControl && _currentShape.Tag is NumberAnnotation numberAnn)
        {
            // Allow dragging the step shape immediately after inserting it
            var numberRadius = numberAnn.Radius;
            Canvas.SetLeft(_currentShape, currentPoint.X - numberRadius);
            Canvas.SetTop(_currentShape, currentPoint.Y - numberRadius);
            numberAnn.StartPoint = ToSKPoint(currentPoint);
        }

        _lastDrawPoint = currentPoint;
        _wasCtrlHeldDuringDraw = ctrlHeld;
    }

    public void OnCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        bool wasPanning = _zoomController.IsPanning;
        _zoomController.OnScrollViewerPointerReleased(_view.FindControl<ScrollViewer>("CanvasScrollViewer"), e);

        if (wasPanning && !_zoomController.IsPanning)
        {
            RestoreInteractionCaptureAfterPanning(e.Pointer);
            return;
        }

        var selectionSender = sender ?? _view;
        if (_selectionController.OnPointerReleased(selectionSender, e)) return;

        if (_isDrawing)
        {
            var canvas = _view.FindControl<Canvas>("AnnotationCanvas") ?? sender as Canvas;
            if (canvas == null) return;

            _isDrawing = false;
            _drawingPointer = null;
            e.Pointer.Capture(null);
            _isMovingShapeDuringCreation = false;
            _wasCtrlHeldDuringDraw = false;
            _view.RestoreEditorSurfaceCursorForActiveTool();

            var vm = ViewModel;
            if (vm != null)
            {
                if (_currentShape != null)
                {
                    _view.SyncAnnotationCursor(_currentShape);
                }

                if (_currentShape is { Tag: Annotation annotation } shape)
                {
                    if (!_view.EditorCore.CanCommitDrawing(annotation))
                    {
                        canvas.Children.Remove(shape);
                        (annotation as IDisposable)?.Dispose();
                    }
                    else if (shape is SpeechBalloonControl balloonControl && annotation is SpeechBalloonAnnotation balloon)
                    {
                        if (!_selectionController.EditCreatedBalloon(balloonControl, text =>
                            {
                                if (text is null)
                                {
                                    canvas.Children.Remove(balloonControl);
                                    return;
                                }

                                balloon.Text = text;
                                balloonControl.InvalidateVisual();
                                FinalizeDrawing(balloonControl, balloon, vm);
                            }))
                        {
                            canvas.Children.Remove(balloonControl);
                        }
                    }
                    else
                    {
                        FinalizeDrawing(shape, annotation, vm);
                    }
                }
            }

            _currentShape = null;
            _isCreatingEffect = false;
            _view.ClearInteractiveEffectPreviewCache();
        }
    }

    public void OnKeyDown(object sender, KeyEventArgs e)
    {
        // Do not re-arm shape movement here. Ctrl KeyDown events can repeat while
        // the key remains held, so movement must only be re-armed by OnKeyUp.
    }

    public void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (!_isDrawing || e.Key is not Key.LeftCtrl and not Key.RightCtrl)
        {
            return;
        }

        _isMovingShapeDuringCreation = false;
        _wasCtrlHeldDuringDraw = false;
    }

    private void RestoreInteractionCaptureAfterPanning(IPointer pointer)
    {
        if (_isDrawing)
        {
            var vm = ViewModel;
            if (vm != null && UsesCrosshairInteractionCapture(vm.ActiveTool))
            {
                _view.BeginInteractionCursorCapture(pointer, CursorAssetLoader.CustomCursorKind.Crosshair);
            }
        }
    }

    private void UpdateEffectVisual(Control shape, double x, double y, double width, double height)
    {
        var sourceBitmap = _view.EditorCore.SourceImage;
        if (!_isCreatingEffect || shape.Tag is not BaseEffectAnnotation || sourceBitmap == null) return;

        if (width <= 0 || height <= 0) return;

        try
        {
            _view.UpdateInteractiveEffectVisual(shape, sourceBitmap, new Rect(x, y, width, height));
        }
        catch (Exception ex)
        {
            EditorServices.ReportWarning(nameof(EditorInputController), "更新效果标注预览失败。", ex);
        }
    }

    private static bool CanMoveShapeDuringCreation(Control? shape)
    {
        return shape is global::Avalonia.Controls.Shapes.Rectangle
            or global::Avalonia.Controls.Shapes.Ellipse
            or SpeechBalloonControl
            || shape is global::Avalonia.Controls.Shapes.Path { Tag: FreehandAnnotation }
            || shape is global::Avalonia.Controls.Shapes.Path { Tag: LineAnnotation }
            || shape is global::Avalonia.Controls.Shapes.Path { Tag: ArrowAnnotation };
    }

    private void MoveShapeDuringCreation(Point currentPoint)
    {
        if (_currentShape == null)
        {
            return;
        }

        double deltaX = currentPoint.X - _lastDrawPoint.X;
        double deltaY = currentPoint.Y - _lastDrawPoint.Y;

        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }

        _startPoint = new Point(_startPoint.X + deltaX, _startPoint.Y + deltaY);

        if (_currentShape is global::Avalonia.Controls.Shapes.Rectangle or global::Avalonia.Controls.Shapes.Ellipse)
        {
            double left = Canvas.GetLeft(_currentShape);
            double top = Canvas.GetTop(_currentShape);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;

            double newLeft = left + deltaX;
            double newTop = top + deltaY;
            Canvas.SetLeft(_currentShape, newLeft);
            Canvas.SetTop(_currentShape, newTop);

            UpdateEffectVisual(_currentShape, newLeft, newTop, _currentShape.Width, _currentShape.Height);

            if (_currentShape.Tag is RectangleAnnotation rectAnn)
            {
                rectAnn.StartPoint = ToSKPoint(new Point(newLeft, newTop));
                rectAnn.EndPoint = ToSKPoint(new Point(newLeft + _currentShape.Width, newTop + _currentShape.Height));
            }
            else if (_currentShape.Tag is EllipseAnnotation ellAnn)
            {
                ellAnn.StartPoint = ToSKPoint(new Point(newLeft, newTop));
                ellAnn.EndPoint = ToSKPoint(new Point(newLeft + _currentShape.Width, newTop + _currentShape.Height));
            }
            else if (_currentShape.Tag is BaseEffectAnnotation effectAnn)
            {
                effectAnn.StartPoint = ToSKPoint(new Point(newLeft, newTop));
                effectAnn.EndPoint = ToSKPoint(new Point(newLeft + _currentShape.Width, newTop + _currentShape.Height));
            }

            return;
        }

        if (_currentShape is SpeechBalloonControl balloon && balloon.Annotation is SpeechBalloonAnnotation balloonAnn)
        {
            balloonAnn.StartPoint = new SKPoint(balloonAnn.StartPoint.X + (float)deltaX, balloonAnn.StartPoint.Y + (float)deltaY);
            balloonAnn.EndPoint = new SKPoint(balloonAnn.EndPoint.X + (float)deltaX, balloonAnn.EndPoint.Y + (float)deltaY);

            if (balloonAnn.HasTailPoint)
            {
                balloonAnn.SetTailPoint(new SKPoint(balloonAnn.TailPoint.X + (float)deltaX, balloonAnn.TailPoint.Y + (float)deltaY));
            }

            AnnotationVisualFactory.UpdateVisualControl(
                balloon,
                balloonAnn,
                AnnotationVisualMode.Persisted,
                _view.EditorCore.CanvasSize.Width,
                _view.EditorCore.CanvasSize.Height);
            return;
        }

        if (_currentShape is global::Avalonia.Controls.Shapes.Path freehandPath && freehandPath.Tag is FreehandAnnotation freehand)
        {
            for (int index = 0; index < freehand.Points.Count; index++)
            {
                var point = freehand.Points[index];
                freehand.Points[index] = new SKPoint(point.X + (float)deltaX, point.Y + (float)deltaY);
            }

            freehandPath.Data = freehand.CreateSmoothedGeometry();
            freehandPath.InvalidateVisual();
            return;
        }

        if (_currentShape is global::Avalonia.Controls.Shapes.Path linePath && linePath.Tag is LineAnnotation lineAnn)
        {
            lineAnn.StartPoint = new SKPoint(lineAnn.StartPoint.X + (float)deltaX, lineAnn.StartPoint.Y + (float)deltaY);
            lineAnn.EndPoint = new SKPoint(lineAnn.EndPoint.X + (float)deltaX, lineAnn.EndPoint.Y + (float)deltaY);
            AnnotationVisualFactory.UpdateVisualControl(linePath, lineAnn);
            return;
        }

        if (_currentShape is global::Avalonia.Controls.Shapes.Path arrowPath && arrowPath.Tag is ArrowAnnotation arrowAnn)
        {
            arrowAnn.StartPoint = new SKPoint(arrowAnn.StartPoint.X + (float)deltaX, arrowAnn.StartPoint.Y + (float)deltaY);
            arrowAnn.EndPoint = new SKPoint(arrowAnn.EndPoint.X + (float)deltaX, arrowAnn.EndPoint.Y + (float)deltaY);
            AnnotationVisualFactory.UpdateVisualControl(arrowPath, arrowAnn);
            return;
        }

    }

    private void HandleTextTool(Canvas canvas)
    {
        _isDrawing = false;
        if (ViewModel is not { } vm) return;

        var annotation = new TextAnnotation
        {
            StrokeColor = vm.SelectedColor,
            TextColor = vm.TextColor,
            StrokeWidth = vm.StrokeWidth,
            FontSize = vm.FontSize,
            FontFamily = vm.SelectedFontFamily,
            HorizontalAlignment = vm.SelectedTextHorizontalAlignment,
            IsBold = vm.TextBold,
            IsItalic = vm.TextItalic,
            BackgroundColor = ImageEditorOptions.ColorToHex(vm.TextBackgroundColor),
            BackgroundPadding = (float)vm.TextBackgroundPadding,
            BackgroundBorder = vm.TextBackgroundBorder,
            BackgroundBorderWidth = (float)vm.TextBackgroundBorderWidth,
            StartPoint = ToSKPoint(_startPoint),
            EndPoint = ToSKPoint(_startPoint)
        };
        ApplyShadowOptions(annotation, vm);
        _selectionController.CreateTextAnnotation(canvas, annotation);
    }

    private void FinalizeDrawing(Control shape, Annotation annotation, MainViewModel vm)
    {
        if (annotation is MagnifyAnnotation magnify)
        {
            var bounds = magnify.GetBounds();
            var canvas = _view.EditorCore.CanvasSize;
            magnify.SourcePoint = new SKPoint(
                Math.Clamp(bounds.Left - bounds.Width / 4, 0, canvas.Width - 1),
                Math.Clamp(bounds.Bottom + bounds.Height / 4, 0, canvas.Height - 1));
        }

        if (annotation is BaseEffectAnnotation)
        {
            UpdateEffectVisual(shape, Canvas.GetLeft(shape), Canvas.GetTop(shape), shape.Width, shape.Height);
        }

        _view.EditorCore.AddAnnotation(annotation);
        if (annotation is not FreehandAnnotation)
        {
            shape.IsHitTestVisible = true;
            _selectionController.SetSelectedShape(shape);
        }
        vm.HasAnnotations = true;
    }

    private static void ApplyShadowOptions(Annotation annotation, MainViewModel vm)
    {
        annotation.ShadowEnabled = vm.ShadowEnabled;
        annotation.ShadowColor = vm.ShadowColor;
        annotation.ShadowBlurRadius = vm.ShadowBlurRadius;
        annotation.ShadowOpacity = vm.ShadowOpacity;
        annotation.ShadowOffsetX = vm.ShadowOffsetX;
        annotation.ShadowOffsetY = vm.ShadowOffsetY;
    }

    private static SKPoint ToSKPoint(Point point) => new((float)point.X, (float)point.Y);

    /// <summary>
    /// Snaps the endpoint so the line from <paramref name="start"/> to <paramref name="end"/>
    /// is locked to the nearest 45-degree increment (0°, 45°, 90°, 135°, etc.).
    /// The distance from start to end is preserved.
    /// </summary>
    internal static Point SnapTo45Degrees(Point start, Point end)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance < 0.001) return end;

        double angle = Math.Atan2(dy, dx);
        double snapped = Math.Round(angle / (Math.PI / 4)) * (Math.PI / 4);

        return new Point(
            start.X + distance * Math.Cos(snapped),
            start.Y + distance * Math.Sin(snapped));
    }
}
