using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Controls;

public class StepControl : Control
{
    public static readonly StyledProperty<NumberAnnotation?> AnnotationProperty =
        AvaloniaProperty.Register<StepControl, NumberAnnotation?>(nameof(Annotation));

    public NumberAnnotation? Annotation
    {
        get => GetValue(AnnotationProperty);
        set => SetValue(AnnotationProperty, value);
    }

    static StepControl()
    {
        AffectsRender<StepControl>(AnnotationProperty);
        AffectsMeasure<StepControl>(AnnotationProperty);
    }

    public StepControl()
    {
        ClipToBounds = false;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (Annotation == null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var visualBounds = Annotation.GetInteractionBounds();
        var bodyBounds = Annotation.GetBounds();
        var bodyGeometry = new EllipseGeometry(new Rect(
            bodyBounds.Left - visualBounds.Left,
            bodyBounds.Top - visualBounds.Top,
            Math.Max(bodyBounds.Width, 2),
            Math.Max(bodyBounds.Height, 2)));
        var tailGeometry = CreateTailGeometry(Annotation);
        Geometry geometry = tailGeometry != null
            ? new CombinedGeometry(GeometryCombineMode.Union, bodyGeometry, tailGeometry)
            : bodyGeometry;

        if (RenderGuard.TryParseColor(Annotation.FillColor, out var fillColor))
            context.DrawGeometry(new SolidColorBrush(fillColor), null, geometry);
        if (RenderGuard.TryParseColor(Annotation.StrokeColor, out var strokeColor)
            && strokeColor.A > 0 && Annotation.StrokeWidth > 0)
        {
            context.DrawGeometry(null, new Pen(new SolidColorBrush(strokeColor), Annotation.StrokeWidth), geometry);
        }

        // 字号无效（0、负数、NaN、无穷、超过排版上限）的标注保存不了，但保存被拒之前它仍在场景里，
        // 照样会被重画；轨迹校验又放行上限很高的字号（100000000），超过 FormattedText 上限的工程能加载。
        // 这时只画形状不画字：不能让 FormattedText 的异常冒进渲染循环。
        // 口径取并集——轨迹校验放行的范围内，FormattedText 不接受的字号都不画字。
        double emSize = Annotation.FontSize * 0.6;
        if (RenderGuard.IsValidFontSize(emSize)
            && RenderGuard.TryParseColor(Annotation.TextColor, out var textColor))
        {
            var formattedText = new FormattedText(
                Annotation.DisplayText,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(OutlinedTextControl.ResolveFontFamily(NumberAnnotation.DefaultFontFamily),
                    Annotation.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                    Annotation.IsBold ? FontWeight.Bold : FontWeight.Normal),
                emSize,
                new SolidColorBrush(textColor));

            var textX = bodyBounds.Left - visualBounds.Left + ((bodyBounds.Width - formattedText.Width) / 2);
            var textY = bodyBounds.Top - visualBounds.Top + ((bodyBounds.Height - formattedText.Height) / 2);
            OutlinedTextControl.DrawLabel(context, formattedText, new Point(textX, textY), textColor);
        }
    }

    private static Geometry? CreateTailGeometry(NumberAnnotation annotation)
    {
        return annotation.TailStyle switch
        {
            StepTailStyle.Arrow => CreateArrowTailGeometry(annotation),
            _ => CreateTriangleTailGeometry(annotation)
        };
    }

    private static Geometry? CreateTriangleTailGeometry(NumberAnnotation annotation)
    {
        if (!annotation.TryGetTailPolygon(out var tailBaseStart, out var tailTip, out var tailBaseEnd))
        {
            return null;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(ToRenderPoint(annotation, tailBaseStart), true);
            ctx.LineTo(ToRenderPoint(annotation, tailTip));
            ctx.LineTo(ToRenderPoint(annotation, tailBaseEnd));
            ctx.EndFigure(true);
        }

        return geometry;
    }

    private static Geometry? CreateArrowTailGeometry(NumberAnnotation annotation)
    {
        if (!annotation.TryGetArrowTailOutline(
            out var shaftStartLeft,
            out var shaftEndLeft,
            out var wingLeft,
            out var tailTip,
            out var wingRight,
            out var shaftEndRight,
            out var shaftStartRight))
        {
            return null;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(ToRenderPoint(annotation, shaftStartLeft), true);
            ctx.LineTo(ToRenderPoint(annotation, shaftEndLeft));
            ctx.LineTo(ToRenderPoint(annotation, wingLeft));
            ctx.LineTo(ToRenderPoint(annotation, tailTip));
            ctx.LineTo(ToRenderPoint(annotation, wingRight));
            ctx.LineTo(ToRenderPoint(annotation, shaftEndRight));
            ctx.LineTo(ToRenderPoint(annotation, shaftStartRight));
            ctx.EndFigure(true);
        }

        return geometry;
    }

    private static Point ToRenderPoint(NumberAnnotation annotation, SKPoint point)
    {
        var bounds = annotation.GetInteractionBounds();
        return new Point(point.X - bounds.Left, point.Y - bounds.Top);
    }
}
