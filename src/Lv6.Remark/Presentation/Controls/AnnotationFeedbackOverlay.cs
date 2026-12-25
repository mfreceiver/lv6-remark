using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Rendering;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>
/// Non-persistent visual overlay for annotation list hover previews and selection highlight pulses.
/// Always hit-test transparent and mounted outside the document canvas so it never enters exports or composites.
/// </summary>
public sealed class AnnotationFeedbackOverlay : Control
{
    private static readonly Color DefaultAccentColor = Color.FromRgb(0x2F, 0x6F, 0xE4);
    private const double HoverStrokeThicknessDip = 1.75;
    private const double HoverPaddingDip = 3.0;
    private const double HoverCornerRadiusDip = 3.0;
    private const double HoverStrokeAlpha = 0.78;
    private const double HoverFillAlpha = 0.06;

    private const double StaticPulseStrokeThicknessDip = 2.0;
    private const double StaticPulsePaddingDip = 3.0;
    private const double StaticPulseStrokeAlpha = 0.85;

    private Annotation? _hoveredAnnotation;
    private bool _hoveredIsSelected;
    private Annotation? _pulsedAnnotation;
    private double _pulseProgress;
    private bool _pulseStatic;
    private Func<Point, Point?>? _imageToOverlayPoint;
    private Func<double>? _zoomProvider;

    public AnnotationFeedbackOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    internal Guid? HoveredAnnotationId => _hoveredAnnotation?.Id;
    internal bool HoveredIsSelected => _hoveredIsSelected;
    internal Guid? PulsedAnnotationId => _pulsedAnnotation?.Id;
    internal bool IsPulseActive => _pulsedAnnotation is { IsVisible: true };
    internal bool IsPulseAnimating => IsPulseActive && !_pulseStatic;
    internal double PulseProgress => _pulseProgress;

    internal static bool IsRenderableHover(Annotation? annotation, bool isSelected) =>
        annotation is { IsVisible: true } && !isSelected;

    internal void ConfigureTransform(Func<Point, Point?>? imageToOverlayPoint, Func<double>? zoomProvider)
    {
        _imageToOverlayPoint = imageToOverlayPoint;
        _zoomProvider = zoomProvider;
        InvalidateVisual();
    }

    internal void SetHovered(Annotation? annotation, bool isSelected)
    {
        if (ReferenceEquals(_hoveredAnnotation, annotation) && _hoveredIsSelected == isSelected)
            return;

        _hoveredAnnotation = annotation;
        _hoveredIsSelected = isSelected;
        InvalidateVisual();
    }

    internal void SetPulse(Annotation? annotation, double progress, bool isStatic)
    {
        _pulsedAnnotation = annotation;
        _pulseProgress = Math.Clamp(progress, 0.0, 1.0);
        _pulseStatic = isStatic;
        InvalidateVisual();
    }

    internal void ClearPulse()
    {
        if (_pulsedAnnotation is null && _pulseProgress == 0.0 && !_pulseStatic)
            return;

        _pulsedAnnotation = null;
        _pulseProgress = 0.0;
        _pulseStatic = false;
        InvalidateVisual();
    }

    internal void ClearAll()
    {
        _hoveredAnnotation = null;
        _hoveredIsSelected = false;
        _pulsedAnnotation = null;
        _pulseProgress = 0.0;
        _pulseStatic = false;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        bool drawHover = IsRenderableHover(_hoveredAnnotation, _hoveredIsSelected);
        bool drawPulse = IsPulseActive;
        if (!drawHover && !drawPulse)
            return;

        Color accent = ResolveAccentColor();

        if (drawHover && TryMapBounds(_hoveredAnnotation!, out var hoverRect))
        {
            var expanded = hoverRect.Inflate(HoverPaddingDip);
            var fill = new SolidColorBrush(Color.FromArgb(ToAlphaByte(HoverFillAlpha), accent.R, accent.G, accent.B));
            var pen = new Pen(
                new SolidColorBrush(Color.FromArgb(ToAlphaByte(HoverStrokeAlpha), accent.R, accent.G, accent.B)),
                HoverStrokeThicknessDip);
            context.DrawRectangle(fill, pen, expanded, HoverCornerRadiusDip, HoverCornerRadiusDip);
        }

        if (drawPulse && TryMapBounds(_pulsedAnnotation!, out var pulseRect))
        {
            if (_pulseStatic)
            {
                var expanded = pulseRect.Inflate(StaticPulsePaddingDip);
                var pen = new Pen(
                    new SolidColorBrush(Color.FromArgb(ToAlphaByte(StaticPulseStrokeAlpha), accent.R, accent.G, accent.B)),
                    StaticPulseStrokeThicknessDip);
                context.DrawRectangle(null, pen, expanded, HoverCornerRadiusDip, HoverCornerRadiusDip);
            }
            else
            {
                double t = Math.Clamp(_pulseProgress, 0.0, 1.0);
                double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                double inflate = 2.0 + 6.0 * eased;
                double fade = 1.0 - eased;
                double thickness = 2.5 - 1.0 * eased;
                double cornerRadius = HoverCornerRadiusDip + 2.0 * eased;

                var expanded = pulseRect.Inflate(inflate);
                var fill = new SolidColorBrush(Color.FromArgb(ToAlphaByte(0.12 * fade), accent.R, accent.G, accent.B));
                var pen = new Pen(
                    new SolidColorBrush(Color.FromArgb(ToAlphaByte(0.92 * fade), accent.R, accent.G, accent.B)),
                    thickness);
                context.DrawRectangle(fill, pen, expanded, cornerRadius, cornerRadius);
            }
        }
    }

    private bool TryMapBounds(Annotation annotation, out Rect overlayRect)
    {
        overlayRect = default;
        if (_imageToOverlayPoint is null || _zoomProvider is null)
            return false;

        var imageBounds = GetEffectiveImageBounds(annotation);
        if (!IsFiniteNonNegativeRect(imageBounds))
            return false;

        double zoom = _zoomProvider();
        if (!double.IsFinite(zoom) || zoom <= 0)
            return false;

        if (_imageToOverlayPoint(new Point(0, 0)) is not { } origin)
            return false;

        overlayRect = new Rect(
            origin.X + imageBounds.X * zoom,
            origin.Y + imageBounds.Y * zoom,
            imageBounds.Width * zoom,
            imageBounds.Height * zoom);
        return IsFiniteNonNegativeRect(overlayRect);
    }

    private Color ResolveAccentColor()
    {
        if (this.TryFindResource("AccentBrush", ActualThemeVariant, out object? resource) &&
            resource is ISolidColorBrush brush)
        {
            return brush.Color;
        }

        return DefaultAccentColor;
    }

    private static byte ToAlphaByte(double alpha) =>
        (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);

    private static bool IsFiniteNonNegativeRect(Rect rect) =>
        double.IsFinite(rect.X) && double.IsFinite(rect.Y) &&
        double.IsFinite(rect.Width) && double.IsFinite(rect.Height) &&
        rect.Width >= 0 && rect.Height >= 0;

    /// <summary>
    /// Computes the effective visual bounding box of an annotation in logical image pixels,
    /// accounting for rotation, arrowheads, text, speech balloon/step tails, freehand stroke width, and magnify lens bounds.
    /// </summary>
    internal static Rect GetEffectiveImageBounds(Annotation annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);

        Rect rect;
        switch (annotation)
        {
            case SpeechBalloonAnnotation balloon:
                {
                    var interaction = balloon.GetInteractionBounds();
                    var body = balloon.GetBounds();
                    rect = ToRotatedBounds(interaction, body.MidX, body.MidY, balloon.RotationAngle);
                    break;
                }
            case NumberAnnotation number:
                {
                    var interaction = number.GetInteractionBounds();
                    rect = ToAvaloniaRect(interaction);
                    break;
                }
            case ArrowAnnotation arrow:
                {
                    var raw = ToAvaloniaRect(CurvedSegmentHelper.GetBounds(arrow));
                    double stroke = Math.Max(0, arrow.StrokeWidth);
                    double pad = Math.Max(stroke / 2.0, stroke * ArrowAnnotation.GetArrowHeadWidthMultiplier(arrow.Style));
                    rect = raw.Inflate(pad);
                    break;
                }
            case LineAnnotation line:
                {
                    var raw = ToAvaloniaRect(CurvedSegmentHelper.GetBounds(line));
                    rect = raw.Inflate(Math.Max(0, line.StrokeWidth) / 2.0);
                    break;
                }
            case FreehandAnnotation freehand:
                {
                    var raw = ToAvaloniaRect(freehand.GetBounds());
                    rect = raw.Inflate(Math.Max(0, freehand.StrokeWidth) / 2.0);
                    break;
                }
            case TextAnnotation text:
                {
                    var raw = text.GetBounds();
                    rect = ToRotatedBounds(raw, raw.MidX, raw.MidY, text.RotationAngle);
                    break;
                }
            case BaseEffectAnnotation effect:
                {
                    var raw = effect.GetBounds();
                    rect = ToRotatedBounds(raw, raw.MidX, raw.MidY, effect.RotationAngle);
                    break;
                }
            default:
                {
                    var raw = annotation.GetBounds();
                    double pad = Math.Max(0, annotation.StrokeWidth) / 2.0;
                    var inflated = new SkiaSharp.SKRect(
                        raw.Left - (float)pad,
                        raw.Top - (float)pad,
                        raw.Right + (float)pad,
                        raw.Bottom + (float)pad);
                    rect = ToRotatedBounds(inflated, raw.MidX, raw.MidY, annotation.RotationAngle);
                    break;
                }
        }

        return IsFiniteNonNegativeRect(rect) ? rect : default;
    }

    private static Rect ToAvaloniaRect(SkiaSharp.SKRect rect) =>
        new(rect.Left, rect.Top, Math.Max(0, rect.Width), Math.Max(0, rect.Height));

    private static Rect ToRotatedBounds(SkiaSharp.SKRect raw, float centerX, float centerY, float angleDeg)
    {
        if (angleDeg == 0 || !float.IsFinite(angleDeg))
            return ToAvaloniaRect(raw);

        Point center = new(centerX, centerY);
        Point[] corners =
        [
            AnnotationCoordinateHelper.RotatePoint(new Point(raw.Left, raw.Top), center, angleDeg),
            AnnotationCoordinateHelper.RotatePoint(new Point(raw.Right, raw.Top), center, angleDeg),
            AnnotationCoordinateHelper.RotatePoint(new Point(raw.Right, raw.Bottom), center, angleDeg),
            AnnotationCoordinateHelper.RotatePoint(new Point(raw.Left, raw.Bottom), center, angleDeg)
        ];

        double minX = corners[0].X;
        double maxX = corners[0].X;
        double minY = corners[0].Y;
        double maxY = corners[0].Y;
        for (int i = 1; i < corners.Length; i++)
        {
            minX = Math.Min(minX, corners[i].X);
            maxX = Math.Max(maxX, corners[i].X);
            minY = Math.Min(minY, corners[i].Y);
            maxY = Math.Max(maxY, corners[i].Y);
        }

        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }
}
