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
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.Presentation.Controllers;

public class EditorZoomController
{
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private readonly EditorView _view;
    private bool _isPointerZooming;
    private double _lastZoom = 1.0;
    private IPointer? _panPointer;
    private Point _panStart;
    private Vector _panOrigin;

    // Throttle zoom changes to prevent rapid consecutive events
    private DateTime _lastZoomChangeTime = DateTime.MinValue;
    private const int ZoomThrottleMilliseconds = 150; // Minimum time between zoom changes

    // Predefined zoom levels matching the dropdown
    private static readonly double[] ZoomLevels = { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0 };

    public EditorZoomController(EditorView view)
    {
        _view = view;
    }

    public bool IsPanning => _panPointer is not null;

    public void InitLastZoom(double zoom)
    {
        _lastZoom = zoom;
    }

    public void OnPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_view.DataContext is not MainViewModel vm) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;

        // Throttle: Ignore events that come too quickly after the last zoom change
        var now = DateTime.UtcNow;
        if ((now - _lastZoomChangeTime).TotalMilliseconds < ZoomThrottleMilliseconds)
        {
            e.Handled = true;
            return;
        }

        var oldZoom = vm.Zoom;

        // Use Sign to get only the direction (1 or -1), ignoring the magnitude
        // This ensures we only move one zoom level at a time regardless of scroll speed settings
        var direction = Math.Sign(e.Delta.Y);

        // If delta is 0, do nothing
        if (direction == 0) return;

        // Find the current zoom level index or nearest one
        int currentIndex = FindNearestZoomLevelIndex(oldZoom);

        // Move to next or previous zoom level (only by 1)
        int newIndex = Math.Clamp(currentIndex + direction, 0, ZoomLevels.Length - 1);

        // If we're already at the min/max, don't do anything
        if (newIndex == currentIndex) return;

        var newZoom = ZoomLevels[newIndex];
        if (Math.Abs(newZoom - oldZoom) < 0.0001) return;

        // Update the last zoom change time
        _lastZoomChangeTime = now;

        var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
        if (scrollViewer != null)
        {
            var pointerPosition = e.GetPosition(scrollViewer);
            var offsetBefore = scrollViewer.Offset;
            if (scrollViewer.Extent.Width <= scrollViewer.Viewport.Width)
                offsetBefore = offsetBefore.WithX(0);
            if (scrollViewer.Extent.Height <= scrollViewer.Viewport.Height)
                offsetBefore = offsetBefore.WithY(0);
            var logicalPoint = new Vector(
               (offsetBefore.X + pointerPosition.X) / oldZoom,
               (offsetBefore.Y + pointerPosition.Y) / oldZoom);

            _isPointerZooming = true;
            _lastZoom = oldZoom;
            vm.Zoom = newZoom;

            Dispatcher.UIThread.Post(() =>
            {
                var targetOffset = new Vector(
                    logicalPoint.X * newZoom - pointerPosition.X,
                    logicalPoint.Y * newZoom - pointerPosition.Y);

                var maxX = Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
                var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);

                if (scrollViewer.Extent.Width <= scrollViewer.Viewport.Width)
                    targetOffset = targetOffset.WithX(0);
                if (scrollViewer.Extent.Height <= scrollViewer.Viewport.Height)
                    targetOffset = targetOffset.WithY(0);

                scrollViewer.Offset = new Vector(
                    Math.Clamp(targetOffset.X, 0, maxX),
                    Math.Clamp(targetOffset.Y, 0, maxY));
            }, DispatcherPriority.Render);
        }
        else
        {
            _lastZoom = oldZoom;
            vm.Zoom = newZoom;
        }

        _isPointerZooming = false;
        _lastZoom = vm.Zoom;
        e.Handled = true;
    }

    private static int FindNearestZoomLevelIndex(double currentZoom)
    {
        // Find the index of the zoom level closest to the current zoom
        int nearestIndex = 0;
        double minDifference = Math.Abs(ZoomLevels[0] - currentZoom);

        for (int i = 1; i < ZoomLevels.Length; i++)
        {
            double difference = Math.Abs(ZoomLevels[i] - currentZoom);
            if (difference < minDifference)
            {
                minDifference = difference;
                nearestIndex = i;
            }
        }

        return nearestIndex;
    }

    public void AdjustZoomToAnchor(double oldZoom, double newZoom, Point anchor)
    {
        var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
        if (scrollViewer == null || oldZoom <= 0) return;

        var offsetBefore = scrollViewer.Offset;
        if (scrollViewer.Extent.Width <= scrollViewer.Viewport.Width)
            offsetBefore = offsetBefore.WithX(0);
        if (scrollViewer.Extent.Height <= scrollViewer.Viewport.Height)
            offsetBefore = offsetBefore.WithY(0);
        var logicalPoint = new Vector(
            (offsetBefore.X + anchor.X) / oldZoom,
            (offsetBefore.Y + anchor.Y) / oldZoom);

        Dispatcher.UIThread.Post(() =>
        {
            var targetOffset = new Vector(
                logicalPoint.X * newZoom - anchor.X,
                logicalPoint.Y * newZoom - anchor.Y);

            var maxX = Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
            var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);

            if (scrollViewer.Extent.Width <= scrollViewer.Viewport.Width)
                targetOffset = targetOffset.WithX(0);
            if (scrollViewer.Extent.Height <= scrollViewer.Viewport.Height)
                targetOffset = targetOffset.WithY(0);

            scrollViewer.Offset = new Vector(
                Math.Clamp(targetOffset.X, 0, maxX),
                Math.Clamp(targetOffset.Y, 0, maxY));
        }, DispatcherPriority.Render);
    }

    public void CenterCanvasOnZoomChange()
    {
        var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
        if (scrollViewer == null) return;

        Dispatcher.UIThread.Post(() =>
        {
            var extent = scrollViewer.Extent;
            var viewport = scrollViewer.Viewport;
            var targetOffset = new Vector(
                Math.Max(0, (extent.Width - viewport.Width) / 2),
                Math.Max(0, (extent.Height - viewport.Height) / 2));

            scrollViewer.Offset = targetOffset;
        }, DispatcherPriority.Render);
    }

    public void OnScrollViewerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;

        var properties = e.GetCurrentPoint(scrollViewer).Properties;
        if (!properties.IsMiddleButtonPressed) return;

        _panPointer = e.Pointer;
        _panStart = e.GetPosition(scrollViewer);
        _panOrigin = scrollViewer.Offset;
        _view.BeginInteractionCursorCapture(e.Pointer, CursorAssetLoader.CustomCursorKind.ClosedHand);
        UpdateCanvasCursorsForPanning(true);
        e.Handled = true;
    }

    public void OnScrollViewerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;

        var properties = e.GetCurrentPoint(scrollViewer).Properties;

        if (IsPanning && !properties.IsMiddleButtonPressed)
        {
            StopPanning(scrollViewer, e.Pointer);
            return;
        }

        if (!IsPanning)
        {
            if (!properties.IsMiddleButtonPressed)
            {
                return;
            }

            _panPointer = e.Pointer;
            _panStart = e.GetPosition(scrollViewer);
            _panOrigin = scrollViewer.Offset;
            _view.BeginInteractionCursorCapture(e.Pointer, CursorAssetLoader.CustomCursorKind.ClosedHand);
            UpdateCanvasCursorsForPanning(true);
            e.Handled = true;
            return;
        }

        var current = e.GetPosition(scrollViewer);
        var delta = current - _panStart;

        var target = new Vector(
            _panOrigin.X - delta.X,
            _panOrigin.Y - delta.Y);

        var maxX = Math.Max(0, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
        var maxY = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);

        scrollViewer.Offset = new Vector(
            Math.Clamp(target.X, 0, maxX),
            Math.Clamp(target.Y, 0, maxY));

        e.Handled = true;
    }

    public void OnScrollViewerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;

        if (IsPanning)
        {
            var properties = e.GetCurrentPoint(scrollViewer).Properties;
            if (properties.IsMiddleButtonPressed)
            {
                return;
            }

            StopPanning(scrollViewer, e.Pointer);
            e.Handled = true;
        }
    }

    private void StopPanning(ScrollViewer scrollViewer, IPointer pointer)
    {
        FinishPanning(scrollViewer);
        if (!_view.HasActiveDrawingOrSelection)
            pointer.Capture(null);
    }

    internal void OnCaptureLost(IPointer pointer)
    {
        if (ReferenceEquals(_panPointer, pointer))
            FinishPanning(_view.FindControl<ScrollViewer>("CanvasScrollViewer"));
    }

    private void FinishPanning(ScrollViewer? scrollViewer)
    {
        _panPointer = null;
        if (scrollViewer is not null) scrollViewer.Cursor = null;
        UpdateCanvasCursorsForPanning(false);
    }

    private void UpdateCanvasCursorsForPanning(bool isPanning)
    {
        if (isPanning)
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
            return ArrowCursor;
        }

        return vm.ActiveTool switch
        {
            EditorTool.Select => ArrowCursor,
            _ => _view.GetCrosshairCursor()
        };
    }

    public void ResetScrollViewerOffset()
    {
        var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
        if (scrollViewer == null) return;

        Dispatcher.UIThread.Post(() => scrollViewer.Offset = new Vector(0, 0), DispatcherPriority.Render);
    }

    public void HandleZoomPropertyChanged(MainViewModel vm)
    {
        if (!_isPointerZooming)
        {
            var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
            if (scrollViewer != null)
            {
                var anchor = new Point(scrollViewer.Viewport.Width / 2, scrollViewer.Viewport.Height / 2);
                AdjustZoomToAnchor(_lastZoom, vm.Zoom, anchor);
            }
            _lastZoom = vm.Zoom;
        }
        else
        {
            _lastZoom = vm.Zoom;
        }
    }

    /// <summary>适应窗口；<paramref name="maxZoom"/> 允许把缩放上限压到指定倍数（打开图片时取适应与 100% 的较小者）。</summary>
    public bool ZoomToFit(double maxZoom = double.PositiveInfinity)
    {
        if (_view.DataContext is not MainViewModel vm || !vm.HasPreviewImage)
        {
            return false;
        }

        var viewport = _view.FindControl<ScrollViewer>("CanvasScrollViewer")?.Bounds.Size;
        if (viewport is not { Width: > 0, Height: > 0 } size || vm.ImageWidth <= 0 || vm.ImageHeight <= 0)
            return false;

        // 使用滚动条占位前的尺寸，并向下取整到物理像素，避免适应后仍出现滚动条。
        double width = Math.Floor(size.Width * vm.DpiScale);
        double height = Math.Floor(size.Height * vm.DpiScale);
        double fitZoom = Math.Min(width / vm.ImageWidth, height / vm.ImageHeight);
        if (fitZoom <= 0)
            return false;

        vm.SetFitZoom(Math.Min(fitZoom, maxZoom));
        CenterCanvasOnZoomChange();
        return true;
    }

    /// <summary>
    /// Ensures the given image-coordinate bounding box is visible in the canvas ScrollViewer,
    /// panning minimally when partially clipped or centering when larger than the viewport without changing zoom.
    /// Returns <see langword="true"/> if the scroll offset changed.
    /// </summary>
    internal bool EnsureAnnotationVisible(Rect imageBounds, double marginDip = 24)
    {
        if (!double.IsFinite(imageBounds.X) || !double.IsFinite(imageBounds.Y) ||
            !double.IsFinite(imageBounds.Width) || !double.IsFinite(imageBounds.Height) ||
            imageBounds.Width < 0 || imageBounds.Height < 0)
        {
            return false;
        }

        var scrollViewer = _view.FindControl<ScrollViewer>("CanvasScrollViewer");
        var canvasContainer = _view.FindControl<Grid>("CanvasContainer");
        if (scrollViewer is null || canvasContainer is null || _view.DataContext is not MainViewModel vm)
            return false;

        Size viewport = scrollViewer.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0)
            viewport = scrollViewer.Bounds.Size;
        if (viewport.Width <= 0 || viewport.Height <= 0)
            return false;

        Size extent = scrollViewer.Extent;
        if (extent.Width <= viewport.Width && extent.Height <= viewport.Height)
            return false;

        double zoom = vm.EffectiveZoom > 0 ? vm.EffectiveZoom : vm.Zoom;
        if (!double.IsFinite(zoom) || zoom <= 0)
            return false;

        Point? origin = canvasContainer.TranslatePoint(new Point(0, 0), scrollViewer);
        if (!origin.HasValue)
            return false;

        var rectInViewport = new Rect(
            origin.Value.X + imageBounds.X * zoom,
            origin.Value.Y + imageBounds.Y * zoom,
            imageBounds.Width * zoom,
            imageBounds.Height * zoom);

        Vector nextOffset = ComputePanOffsetForVisibleRect(
            rectInViewport,
            viewport,
            scrollViewer.Offset,
            extent,
            marginDip);

        if (Math.Abs(nextOffset.X - scrollViewer.Offset.X) <= 0.5 &&
            Math.Abs(nextOffset.Y - scrollViewer.Offset.Y) <= 0.5)
        {
            return false;
        }

        scrollViewer.Offset = nextOffset;
        return true;
    }

    internal static Vector ComputePanOffsetForVisibleRect(
        Rect rectInViewport,
        Size viewportSize,
        Vector currentOffset,
        Size extentSize,
        double marginDip = 24)
    {
        double maxX = Math.Max(0, extentSize.Width - viewportSize.Width);
        double maxY = Math.Max(0, extentSize.Height - viewportSize.Height);
        double deltaX = ComputeAxisPanDelta(rectInViewport.X, rectInViewport.Width, viewportSize.Width, marginDip);
        double deltaY = ComputeAxisPanDelta(rectInViewport.Y, rectInViewport.Height, viewportSize.Height, marginDip);

        double nextX = Math.Clamp(currentOffset.X + deltaX, 0, maxX);
        double nextY = Math.Clamp(currentOffset.Y + deltaY, 0, maxY);
        return new Vector(nextX, nextY);
    }

    private static double ComputeAxisPanDelta(double start, double size, double viewSize, double marginDip)
    {
        if (!double.IsFinite(start) || !double.IsFinite(size) || !double.IsFinite(viewSize) || viewSize <= 0)
            return 0;

        double margin = Math.Max(0, marginDip);
        double innerMin = margin;
        double innerMax = viewSize - margin;

        if (size > viewSize)
        {
            return (start + size / 2.0) - (viewSize / 2.0);
        }

        // Already completely visible in the viewport: do not pan just to add margin.
        if (start >= 0 && start + size <= viewSize)
            return 0;

        if (innerMax > innerMin && size <= innerMax - innerMin)
        {
            if (start < innerMin)
                return start - innerMin;
            if (start + size > innerMax)
                return (start + size) - innerMax;
            return 0;
        }

        if (start < 0)
            return start;
        if (start + size > viewSize)
            return (start + size) - viewSize;
        return 0;
    }
}
