using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Rendering;

namespace Lv6.Remark.Core.Annotations;

public partial class MagnifyAnnotation
{
    /// <summary>创建绘制放大镜各部分的编辑画布控件。</summary>
    public Control CreateVisual() => new RegionShape(this)
    {
        Fill = Brushes.Transparent,
        StrokeThickness = 0,
        Tag = this
    };

    internal Control CreatePreviewVisual() => new RegionShape(this)
    {
        Fill = new SolidColorBrush(Color.FromArgb(30, 211, 211, 211)),
        StrokeThickness = 0,
        Tag = this
    };

    internal void UpdateRegionVisual(Shape effectControl, bool ensureMinimumSize)
    {
        UpdateVisual(effectControl, ensureMinimumSize);
        if (effectControl is RegionShape region)
            region.InvalidateContent();
    }

    // 控件边界仍对应显示器，使透明底图的图层裁剪与选择手柄沿用原有布局。
    private sealed class RegionShape : Rectangle, ICustomHitTest
    {
        private readonly RegionContent _content;
        private readonly MagnifyAnnotation _annotation;

        public RegionShape(MagnifyAnnotation annotation)
        {
            _annotation = annotation;
            _content = new RegionContent(this, annotation) { IsHitTestVisible = false };
            VisualChildren.Add(_content);
        }

        internal void InvalidateContent() => _content.InvalidateVisual();

        // 效果更新器通过 Shape.Fill 提供位图笔刷，由子控件按标注内部顺序绘制。
        protected override Geometry CreateDefiningGeometry() => new StreamGeometry();

        bool ICustomHitTest.HitTest(Point point) =>
            CreateRegionGeometry(new Rect(Bounds.Size), _annotation.IsEllipse).FillContains(point);

        protected override Size MeasureOverride(Size availableSize)
        {
            _content.Measure(availableSize);
            return base.MeasureOverride(availableSize);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _content.Arrange(new Rect(finalSize));
            return base.ArrangeOverride(finalSize);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == FillProperty)
                InvalidateContent();
        }
    }

    private sealed class RegionContent(RegionShape shape, MagnifyAnnotation annotation) : Control
    {
        public override void Render(DrawingContext context)
        {
            var display = new Rect(Bounds.Size);
            if (display.Width <= 0 || display.Height <= 0)
                return;

            var displayGeometry = CreateRegionGeometry(display, annotation.IsEllipse);
            var color = ParseColor(annotation.StrokeColor);
            Pen? pen = null;
            if (annotation.StrokeWidth > 0 && color.Alpha != 0)
            {
                pen = new Pen(new SolidColorBrush(Color.FromUInt32((uint)color)), annotation.StrokeWidth);
                var bounds = annotation.GetBounds();
                var localSource = annotation.GetUnrotatedPoint(annotation.SourcePoint, bounds);
                var sourceCenter = new Point(localSource.X - bounds.Left, localSource.Y - bounds.Top);
                double sourceWidth = display.Width / annotation.Zoom;
                double sourceHeight = display.Height / annotation.Zoom;
                var source = new Rect(sourceCenter.X - sourceWidth / 2, sourceCenter.Y - sourceHeight / 2,
                    sourceWidth, sourceHeight);
                var sourceGeometry = CreateRegionGeometry(source, annotation.IsEllipse);

                // 连线只绘制在两个框外。显示源轮廓仍由显示器遮挡。
                var decorationBounds = display.Union(source).Inflate(pen.Thickness);
                var outsideDisplay = new CombinedGeometry(GeometryCombineMode.Exclude,
                    new RectangleGeometry(decorationBounds), displayGeometry);
                var connectorClip = new CombinedGeometry(GeometryCombineMode.Exclude, outsideDisplay, sourceGeometry);
                using (context.PushGeometryClip(connectorClip))
                    context.DrawLine(pen, sourceCenter, display.Center);

                using (context.PushGeometryClip(outsideDisplay))
                    context.DrawGeometry(null, pen, sourceGeometry);
            }

            context.DrawGeometry(shape.Fill, pen, displayGeometry);
        }
    }

    private static Geometry CreateRegionGeometry(Rect bounds, bool isEllipse) =>
        isEllipse ? new EllipseGeometry(bounds) : new RectangleGeometry(bounds);
}
