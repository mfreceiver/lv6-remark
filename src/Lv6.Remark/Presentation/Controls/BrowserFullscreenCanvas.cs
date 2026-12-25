using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>全屏查看画布：按物理像素适应并居中显示图像，支持左键长按 2 倍局部放大。</summary>
internal sealed class BrowserFullscreenCanvas : Control
{
    internal static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(300);
    internal const double LongPressMoveTolerance = 4.0;
    internal const double ZoomFactor = 2.0;

    private Bitmap? _source;
    private bool _pressing;
    private IPointer? _capturedPointer;
    private Point _pressOrigin;
    private Point _lastPosition;
    private CancellationTokenSource? _longPressCts;
    private int _pressVersion;

    public BrowserFullscreenCanvas()
    {
        ClipToBounds = true;
        UseLayoutRounding = true;
        Focusable = false;
    }

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } =
        static (duration, ct) => Task.Delay(duration, ct);

    internal Bitmap? Source
    {
        get => _source;
        set
        {
            CancelZoom();
            _source = value;
            UpdateLayoutMetrics();
            InvalidateVisual();
        }
    }

    internal bool IsZoomed { get; private set; }
    internal Point ZoomCenter { get; private set; }
    internal Rect FitRect { get; private set; }
    internal PixelRect FitPixelRect { get; private set; }
    internal Rect DrawRect { get; private set; }
    internal bool UsesExactPixelBlit { get; private set; }

    internal static PixelRect CalculateFitPixelRect(PixelSize imageSize, PixelSize viewportSize)
    {
        if (imageSize.Width <= 0 || imageSize.Height <= 0 || viewportSize.Width <= 0 || viewportSize.Height <= 0)
            return default;

        int width;
        int height;
        if (imageSize.Width <= viewportSize.Width && imageSize.Height <= viewportSize.Height)
        {
            // 小于或等于视口时按 100% 物理像素显示，不放大。
            width = imageSize.Width;
            height = imageSize.Height;
        }
        else
        {
            double scale = Math.Min(
                (double)viewportSize.Width / imageSize.Width,
                (double)viewportSize.Height / imageSize.Height);
            width = Math.Clamp((int)Math.Round(imageSize.Width * scale), 1, viewportSize.Width);
            height = Math.Clamp((int)Math.Round(imageSize.Height * scale), 1, viewportSize.Height);
        }

        int x = (viewportSize.Width - width) / 2;
        int y = (viewportSize.Height - height) / 2;
        return new PixelRect(x, y, width, height);
    }

    internal static Point ClampToRect(Point point, Rect rect) => new(
        Math.Clamp(point.X, rect.Left, rect.Right),
        Math.Clamp(point.Y, rect.Top, rect.Bottom));

    internal static Rect CalculateDrawRect(Rect fitRect, bool zoomed, Point zoomCenter)
    {
        if (fitRect.Width <= 0 || fitRect.Height <= 0)
            return default;

        if (!zoomed)
            return fitRect;

        Point clamped = ClampToRect(zoomCenter, fitRect);
        double left = clamped.X - (clamped.X - fitRect.Left) * ZoomFactor;
        double top = clamped.Y - (clamped.Y - fitRect.Top) * ZoomFactor;
        return new Rect(left, top, fitRect.Width * ZoomFactor, fitRect.Height * ZoomFactor);
    }

    internal void RefreshScaling()
    {
        UpdateLayoutMetrics();
        InvalidateVisual();
    }

    internal void BeginKeyboardZoom()
    {
        if (_source is null || FitRect.Width <= 0 || FitRect.Height <= 0 || IsZoomed)
            return;

        CancelZoom();
        _lastPosition = FitRect.Center;
        ZoomCenter = _lastPosition;
        IsZoomed = true;
        UpdateDrawMetrics();
        InvalidateVisual();
    }

    internal void CancelZoom()
    {
        _pressVersion++;
        _pressing = false;
        CancelLongPressTimer();
        ReleasePointerCapture();

        if (!IsZoomed && ZoomCenter == default)
            return;

        IsZoomed = false;
        ZoomCenter = default;
        UpdateDrawMetrics();
        InvalidateVisual();
    }

    internal void UpdateLayoutMetrics()
    {
        if (_source is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            FitPixelRect = default;
            FitRect = default;
            DrawRect = default;
            UsesExactPixelBlit = false;
            return;
        }

        double scale = GetRenderScaling();
        int viewWidth = Math.Max(1, (int)Math.Round(Bounds.Width * scale));
        int viewHeight = Math.Max(1, (int)Math.Round(Bounds.Height * scale));
        FitPixelRect = CalculateFitPixelRect(_source.PixelSize, new PixelSize(viewWidth, viewHeight));
        FitRect = new Rect(
            FitPixelRect.X / scale,
            FitPixelRect.Y / scale,
            FitPixelRect.Width / scale,
            FitPixelRect.Height / scale);

        if (IsZoomed)
            ZoomCenter = ClampToRect(_lastPosition, FitRect);

        UpdateDrawMetrics();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        if (_source is null || DrawRect.Width <= 0 || DrawRect.Height <= 0)
            return;

        var mode = UsesExactPixelBlit ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
        {
            context.DrawImage(_source, DrawRect);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        UpdateLayoutMetrics();
        return arranged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateLayoutMetrics();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelZoom();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty)
        {
            UpdateLayoutMetrics();
            InvalidateVisual();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_source is null || FitRect.Width <= 0 || FitRect.Height <= 0)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        CancelZoom();
        _pressing = true;
        _pressOrigin = e.GetPosition(this);
        _lastPosition = _pressOrigin;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(this);

        int version = ++_pressVersion;
        var cts = new CancellationTokenSource();
        _longPressCts = cts;
        _ = WaitForLongPressAsync(version, cts);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_pressing)
            return;

        Point current = e.GetPosition(this);
        _lastPosition = current;

        if (!IsZoomed)
        {
            double dx = current.X - _pressOrigin.X;
            double dy = current.Y - _pressOrigin.Y;
            if (dx * dx + dy * dy > LongPressMoveTolerance * LongPressMoveTolerance)
            {
                // 等待长按期间移动超过 4 DIP，取消长按计时。
                CancelZoom();
            }
            return;
        }

        ZoomCenter = ClampToRect(current, FitRect);
        UpdateDrawMetrics();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressing)
            return;

        if (e.InitialPressMouseButton == MouseButton.Left ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            CancelZoom();
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _capturedPointer = null;
        CancelZoom();
    }

    private async Task WaitForLongPressAsync(int version, CancellationTokenSource cts)
    {
        try
        {
            await Delay(LongPressDuration, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_longPressCts, cts))
                _longPressCts = null;
            cts.Dispose();
        }

        if (Dispatcher.UIThread.CheckAccess())
            ActivateZoom(version);
        else
            Dispatcher.UIThread.Post(() => ActivateZoom(version));
    }

    private void ActivateZoom(int version)
    {
        if (!_pressing || version != _pressVersion || _source is null || FitRect.Width <= 0 || FitRect.Height <= 0)
            return;

        IsZoomed = true;
        ZoomCenter = ClampToRect(_lastPosition, FitRect);
        UpdateDrawMetrics();
        InvalidateVisual();
    }

    private void UpdateDrawMetrics()
    {
        DrawRect = CalculateDrawRect(FitRect, IsZoomed, ZoomCenter);
        UsesExactPixelBlit = _source is not null && !IsZoomed &&
            FitPixelRect.Width == _source.PixelSize.Width &&
            FitPixelRect.Height == _source.PixelSize.Height;
    }

    private void CancelLongPressTimer()
    {
        var cts = _longPressCts;
        _longPressCts = null;
        cts?.Cancel();
    }

    private void ReleasePointerCapture()
    {
        var pointer = _capturedPointer;
        _capturedPointer = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, this))
            pointer.Capture(null);
    }

    private double GetRenderScaling()
    {
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
    }
}
