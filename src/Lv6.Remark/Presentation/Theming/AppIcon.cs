using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Lv6.Remark.Presentation.Theming;

/// <summary>使用当前前景色绘制统一坐标系中的矢量图标。</summary>
public sealed class AppIcon : Control
{
    private const double CanvasSize = 24;
    private const double StrokeWidth = 1.75;

    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<AppIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<AppIcon>();

    public static readonly StyledProperty<Geometry?> AlternateDataProperty =
        AvaloniaProperty.Register<AppIcon, Geometry?>(nameof(AlternateData));

    public static readonly StyledProperty<IBrush?> AlternateForegroundProperty =
        AvaloniaProperty.Register<AppIcon, IBrush?>(nameof(AlternateForeground));

    static AppIcon() => AffectsRender<AppIcon>(DataProperty, ForegroundProperty,
        AlternateDataProperty, AlternateForegroundProperty);

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Geometry? AlternateData
    {
        get => GetValue(AlternateDataProperty);
        set => SetValue(AlternateDataProperty, value);
    }

    public IBrush? AlternateForeground
    {
        get => GetValue(AlternateForegroundProperty);
        set => SetValue(AlternateForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Data is not { } geometry || Foreground is not { } foreground)
            return;

        double size = Math.Min(Bounds.Width, Bounds.Height);
        double scale = size / CanvasSize;
        var offset = new Vector((Bounds.Width - size) / 2, (Bounds.Height - size) / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
        {
            if (AlternateData is { } alternate)
            {
                context.DrawGeometry(foreground, null, geometry);
                context.DrawGeometry(AlternateForeground, null, alternate);
            }
            else
            {
                var pen = new Pen(foreground, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                context.DrawGeometry(null, pen, geometry);
            }
        }
    }
}
