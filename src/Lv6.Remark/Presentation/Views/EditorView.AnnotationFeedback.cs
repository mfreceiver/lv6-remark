using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private const double SelectionPulseDurationMs = 420.0;
    private static readonly TimeSpan SelectionPulseDuration = TimeSpan.FromMilliseconds(SelectionPulseDurationMs);
    private static readonly TimeSpan SelectionPulseInterval = TimeSpan.FromMilliseconds(16);

    private Guid? _hoveredListAnnotationId;
    private Guid? _pulsedAnnotationId;
    private long _feedbackGeneration;
    private DispatcherTimer? _pulseTimer;
    private IDisposable? _staticPulseStopper;
    private Stopwatch? _pulseStopwatch;

    internal long FeedbackGeneration => Volatile.Read(ref _feedbackGeneration);

    private void InitializeAnnotationFeedback()
    {
        FeedbackOverlay.ConfigureTransform(MapImagePointToFeedbackOverlay, GetCurrentEffectiveZoom);
        AnnotationList.HoveredAnnotationChanged += OnAnnotationListHoverChanged;
    }

    private void DisposeAnnotationFeedback()
    {
        AnnotationList.HoveredAnnotationChanged -= OnAnnotationListHoverChanged;
        CancelAnnotationFeedback();
    }

    private Point? MapImagePointToFeedbackOverlay(Point imagePoint)
    {
        var canvasContainer = this.FindControl<Grid>("CanvasContainer");
        if (canvasContainer is null)
            return null;

        return canvasContainer.TranslatePoint(imagePoint, FeedbackOverlay);
    }

    private double GetCurrentEffectiveZoom()
    {
        if (DataContext is MainViewModel vm)
            return vm.EffectiveZoom > 0 ? vm.EffectiveZoom : vm.Zoom;

        return 1.0;
    }

    private void OnAnnotationListHoverChanged(Guid? id)
    {
        _hoveredListAnnotationId = id;
        RefreshAnnotationFeedbackOverlay();
    }

    private void RefreshAnnotationFeedbackOverlay()
    {
        if (_workspaceDisposed)
            return;

        var annotations = _editorCore.Annotations;
        Annotation? hovered = _hoveredListAnnotationId is { } hoveredId
            ? annotations.FirstOrDefault(annotation => annotation.Id == hoveredId)
            : null;
        bool hoveredSelected = hovered is not null && IsAnnotationSelectedAnywhere(hovered.Id);
        FeedbackOverlay.SetHovered(hovered, hoveredSelected);

        if (_pulsedAnnotationId is { } pulsedId)
        {
            var pulsed = annotations.FirstOrDefault(annotation => annotation.Id == pulsedId);
            if (pulsed is not { IsVisible: true })
                ClearSelectionPulse();
            else
                FeedbackOverlay.InvalidateVisual();
        }
    }

    private bool IsAnnotationSelectedAnywhere(Guid id) =>
        _editorCore.SelectedAnnotation?.Id == id ||
        _listOnlySelection == id ||
        _selectionController.IsAnnotationSelected(id);

    internal void FocusAnnotationFeedback(Annotation annotation, bool panIntoView)
    {
        if (_workspaceDisposed)
            return;

        long generation = Interlocked.Increment(ref _feedbackGeneration);
        StopPulseTimers();

        if (!annotation.IsVisible)
        {
            _pulsedAnnotationId = null;
            FeedbackOverlay.ClearPulse();
            RefreshAnnotationFeedbackOverlay();
            return;
        }

        if (panIntoView)
        {
            var imageBounds = AnnotationFeedbackOverlay.GetEffectiveImageBounds(annotation);
            _zoomController.EnsureAnnotationVisible(imageBounds);
        }

        if (generation != Volatile.Read(ref _feedbackGeneration))
            return;

        _pulsedAnnotationId = annotation.Id;
        bool reduced = MotionSettings.Reduced;
        FeedbackOverlay.SetPulse(annotation, progress: 0.0, isStatic: reduced);
        RefreshAnnotationFeedbackOverlay();

        if (reduced)
        {
            _staticPulseStopper = DispatcherTimer.RunOnce(() =>
            {
                if (generation != Volatile.Read(ref _feedbackGeneration))
                    return;

                ClearSelectionPulse();
            }, SelectionPulseDuration, DispatcherPriority.Render);
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        _pulseStopwatch = stopwatch;
        var timer = new DispatcherTimer { Interval = SelectionPulseInterval };
        _pulseTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (_workspaceDisposed || generation != Volatile.Read(ref _feedbackGeneration))
            {
                StopPulseTimers();
                return;
            }

            var current = _editorCore.Annotations.FirstOrDefault(item => item.Id == annotation.Id);
            if (current is not { IsVisible: true })
            {
                ClearSelectionPulse();
                return;
            }

            double progress = stopwatch.Elapsed.TotalMilliseconds / SelectionPulseDurationMs;
            if (progress >= 1.0)
            {
                ClearSelectionPulse();
                return;
            }

            FeedbackOverlay.SetPulse(current, progress, isStatic: false);
        };
        timer.Start();
    }

    private void ClearSelectionPulse()
    {
        StopPulseTimers();
        _pulsedAnnotationId = null;
        FeedbackOverlay.ClearPulse();
    }

    internal void CancelAnnotationFeedback()
    {
        Interlocked.Increment(ref _feedbackGeneration);
        StopPulseTimers();
        _hoveredListAnnotationId = null;
        _pulsedAnnotationId = null;
        AnnotationList.ClearHover();
        FeedbackOverlay.ClearAll();
    }

    private void StopPulseTimers()
    {
        if (_pulseTimer is { } timer)
        {
            _pulseTimer = null;
            timer.Stop();
        }

        if (_staticPulseStopper is { } stopper)
        {
            _staticPulseStopper = null;
            stopper.Dispose();
        }

        _pulseStopwatch = null;
    }
}
