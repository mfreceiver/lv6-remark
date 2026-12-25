using Lv6.Remark.Core.Persistence;
using SkiaSharp;

namespace Lv6.Remark.Core.Annotations;

/// <summary>
/// Performs pure geometry scaling anchored at (0, 0) for <c>.mtif</c> imports.
/// Does NOT reuse <see cref="Annotation.Scale"/> because styles (stroke width, font size,
/// corner radius, shadow, effect strength) must stay unchanged.
/// </summary>
internal static class AnnotationGeometryScaler
{
    internal const double MaxCoordinate = 100_000_000;

    internal static double ComputeScaleFactor(TraceCanvas source, TraceCanvas target)
    {
        if (source.Width <= 0 || source.Height <= 0 || target.Width <= 0 || target.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(target), "画布尺寸必须大于零。");

        double scale = Math.Min((double)target.Width / source.Width, (double)target.Height / source.Height);
        if (!double.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(target), "缩放比例无效。");

        return scale;
    }

    internal static Annotation ScaleGeometry(Annotation source, double scale)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!double.IsFinite(scale) || scale <= 0)
            throw new ArgumentOutOfRangeException(nameof(scale), "缩放比例无效。");

        return ScaleGeometryCore(source, scale, sourceCanvas: null, targetCanvas: null);
    }

    internal static Annotation ScaleGeometry(Annotation source, TraceCanvas sourceCanvas, TraceCanvas targetCanvas)
    {
        ArgumentNullException.ThrowIfNull(source);
        double scale = ComputeScaleFactor(sourceCanvas, targetCanvas);
        return ScaleGeometryCore(source, scale, sourceCanvas, targetCanvas);
    }

    internal static Annotation CloneForImport(Annotation source)
    {
        ArgumentNullException.ThrowIfNull(source);
        VerifyKnownType(source);
        var copy = source.Clone();
        copy.IsSelected = false;
        copy.ZIndex = 0;
        return copy;
    }

    private static Annotation ScaleGeometryCore(
        Annotation source,
        double scale,
        TraceCanvas? sourceCanvas,
        TraceCanvas? targetCanvas)
    {
        VerifyKnownType(source);

        // Capture geometry derived from original endpoints before modifying StartPoint/EndPoint.
        SKPoint? originalBalloonTail = source is SpeechBalloonAnnotation sourceBalloon
            ? sourceBalloon.GetEffectiveTailPoint()
            : null;
        SKPoint? originalMagnifySource = source is MagnifyAnnotation sourceMagnify
            ? sourceMagnify.SourcePoint
            : null;
        SKPoint? originalNumberTail = source is NumberAnnotation { HasTailPoint: true } sourceNumber
            ? sourceNumber.TailPoint
            : null;

        var result = source.Clone();

        SKPoint Transform(SKPoint point) => ScalePoint(point, scale, sourceCanvas, targetCanvas);

        result.StartPoint = Transform(source.StartPoint);
        result.EndPoint = Transform(source.EndPoint);

        switch (result)
        {
            case RectangleAnnotation:
            case EllipseAnnotation:
            case TextAnnotation:
            case HighlightAnnotation:
            case BlurAnnotation:
            case PixelateAnnotation:
            case AverageAnnotation:
                break;

            case LineAnnotation line:
                line.CurvePoint = Transform(line.CurvePoint);
                break;

            case ArrowAnnotation arrow:
                // Never assign arrow.Style here so Modern arrows keep their curved control point.
                arrow.CurvePoint = Transform(arrow.CurvePoint);
                break;

            case FreehandAnnotation freehand:
                for (int i = 0; i < freehand.Points.Count; i++)
                    freehand.Points[i] = Transform(freehand.Points[i]);
                break;

            case SpeechBalloonAnnotation balloon:
                balloon.SetTailPoint(Transform(originalBalloonTail!.Value));
                break;

            case NumberAnnotation number:
                if (originalNumberTail is { } tail)
                    number.SetTailPoint(Transform(tail));
                break;

            case MagnifyAnnotation magnify:
                magnify.SourcePoint = Transform(originalMagnifySource!.Value);
                break;

            default:
                throw new NotSupportedException($"不支持的标注类型：{source.GetType().FullName}");
        }

        result.IsSelected = false;
        result.ZIndex = 0;
        return result;
    }

    internal static void VerifyKnownType(Annotation annotation)
    {
        switch (annotation)
        {
            case RectangleAnnotation:
            case EllipseAnnotation:
            case LineAnnotation:
            case ArrowAnnotation:
            case FreehandAnnotation:
            case TextAnnotation:
            case SpeechBalloonAnnotation:
            case NumberAnnotation:
            case HighlightAnnotation:
            case BlurAnnotation:
            case PixelateAnnotation:
            case AverageAnnotation:
            case MagnifyAnnotation:
                return;
            default:
                throw new NotSupportedException($"不支持的标注类型：{annotation.GetType().FullName}");
        }
    }

    private static SKPoint ScalePoint(SKPoint point, double scale, TraceCanvas? sourceCanvas, TraceCanvas? targetCanvas)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
            throw new InvalidDataException("批注坐标包含非有限数值。");

        double x = point.X * scale;
        double y = point.Y * scale;

        if (!double.IsFinite(x) || !double.IsFinite(y) ||
            Math.Abs(x) > MaxCoordinate || Math.Abs(y) > MaxCoordinate)
        {
            throw new InvalidDataException("缩放后的批注坐标超出允许范围。");
        }

        // Clamp only tiny floating-point rounding overshoot for points that originated inside the source canvas.
        if (sourceCanvas is { } sc && targetCanvas is { } tc)
        {
            if (point.X >= 0 && point.X <= sc.Width)
                x = Math.Clamp(x, 0, tc.Width);
            if (point.Y >= 0 && point.Y <= sc.Height)
                y = Math.Clamp(y, 0, tc.Height);
        }

        float fx = (float)x;
        float fy = (float)y;
        if (!float.IsFinite(fx) || !float.IsFinite(fy))
            throw new InvalidDataException("缩放后的批注坐标超出允许范围。");

        return new SKPoint(fx, fy);
    }

    internal static bool HasOutOfBoundsPoints(IEnumerable<Annotation> annotations, TraceCanvas canvas)
    {
        foreach (var annotation in annotations)
        {
            if (IsOutside(annotation.StartPoint, canvas) || IsOutside(annotation.EndPoint, canvas))
                return true;

            switch (annotation)
            {
                case ICurvedSegmentAnnotation curve when curve.CurvePointActivated && IsOutside(curve.CurvePoint, canvas):
                    return true;
                case FreehandAnnotation pen when pen.Points.Any(p => IsOutside(p, canvas)):
                    return true;
                case SpeechBalloonAnnotation balloon when IsOutside(balloon.GetEffectiveTailPoint(), canvas):
                    return true;
                case NumberAnnotation number when number.HasTailPoint && IsOutside(number.TailPoint, canvas):
                    return true;
                case MagnifyAnnotation magnify when IsOutside(magnify.SourcePoint, canvas):
                    return true;
            }
        }

        return false;
    }

    private static bool IsOutside(SKPoint point, TraceCanvas canvas) =>
        point.X < 0 || point.Y < 0 || point.X > canvas.Width || point.Y > canvas.Height;
}
