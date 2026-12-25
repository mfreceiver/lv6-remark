using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace Lv6.Remark.Core.Annotations;

public partial class BlurAnnotation
{
    /// <summary>
    /// Creates the Avalonia visual for this annotation.
    /// </summary>
    public Control CreateVisual()
    {
        Shape visual = IsEllipse ? new Ellipse() : new Rectangle();
        visual.Stroke = Brushes.Transparent;
        visual.StrokeThickness = StrokeWidth;
        visual.Fill = new SolidColorBrush(Color.Parse("#200000FF"));
        visual.Tag = this;
        return visual;
    }

    internal Control CreatePreviewVisual()
    {
        return new Rectangle
        {
            Fill = new SolidColorBrush(Color.Parse("#200000FF")),
            Stroke = new SolidColorBrush(Color.FromArgb(80, 0, 0, 255)),
            StrokeThickness = 1,
            Tag = this
        };
    }
}
