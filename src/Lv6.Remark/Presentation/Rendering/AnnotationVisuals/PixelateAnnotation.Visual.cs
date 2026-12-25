using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Lv6.Remark.Core.Annotations;

public partial class PixelateAnnotation
{
    /// <summary>
    /// Creates the Avalonia visual for this annotation.
    /// </summary>
    public Control CreateVisual()
    {
        Shape visual = IsEllipse ? new Ellipse() : new Rectangle();
        visual.Stroke = Brushes.Transparent;
        visual.StrokeThickness = StrokeWidth;
        visual.Fill = new SolidColorBrush(Color.Parse("#2000FF00"));
        visual.Tag = this;
        return visual;
    }

    internal Control CreatePreviewVisual()
    {
        return new Rectangle
        {
            Fill = new SolidColorBrush(Color.Parse("#2000FF00")),
            Stroke = new SolidColorBrush(Color.FromArgb(80, 0, 255, 0)),
            StrokeThickness = 1,
            Tag = this
        };
    }
}
