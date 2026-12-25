using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Lv6.Remark.Core.Annotations;

public partial class HighlightAnnotation
{
    /// <summary>
    /// Creates the Avalonia visual for this annotation.
    /// </summary>
    public Control CreateVisual()
    {
        var baseColor = Color.Parse(FillColor ?? "#FFFF00");
        var highlightColor = Color.FromArgb(0x55, baseColor.R, baseColor.G, baseColor.B);

        Shape visual = IsEllipse ? new Ellipse() : new Rectangle();
        visual.Fill = new SolidColorBrush(highlightColor);
        visual.Stroke = Brushes.Transparent;
        visual.StrokeThickness = 0;
        visual.Tag = this;
        return visual;
    }

    internal Control CreatePreviewVisual()
    {
        Color baseColor = Color.Parse(StrokeColor);
        Color highlightColor = Color.FromArgb(0x55, baseColor.R, baseColor.G, baseColor.B);
        return new Rectangle
        {
            Fill = new SolidColorBrush(highlightColor),
            Stroke = Brushes.Transparent,
            StrokeThickness = 0,
            Tag = this
        };
    }
}
