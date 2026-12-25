using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Presentation.Rendering;

/// <summary>在透明画布上让效果区域独占其原图范围。</summary>
internal sealed class EffectLayerClipping
{
    private readonly List<Layer> _layers = [];
    private readonly List<Layer> _previous = [];
    private Rect _previousImageBounds;

    private readonly record struct Layer(Control Visual, Matrix ToCanvas, Rect Bounds, bool IsEffect, bool IsEllipse);

    internal void Update(Canvas canvas, Control source, Rect imageBounds, bool opaque)
    {
        _layers.Clear();
        if (!opaque && canvas.Children.Any(visual => visual.Tag is BaseEffectAnnotation
            { IsVisible: true, EffectBitmap: not null }))
        {
            foreach (var visual in canvas.Children)
            {
                if (visual is TextBox || visual.Tag is not Annotation { IsVisible: true } annotation) continue;
                var transform = visual.TransformToVisual(canvas);
                if (transform is null) continue;
                var bounds = annotation.GetBounds();
                var effect = annotation as BaseEffectAnnotation;
                _layers.Add(new Layer(visual, transform.Value,
                    new Rect(bounds.Left, bounds.Top, bounds.Width, bounds.Height),
                    effect?.EffectBitmap != null, effect?.IsEllipse ?? false));
            }
        }

        if (_previousImageBounds == imageBounds && _previous.SequenceEqual(_layers)) return;
        _previousImageBounds = imageBounds;
        foreach (var layer in _previous) layer.Visual.Clip = null;
        source.Clip = null;
        _previous.Clear();
        _previous.AddRange(_layers);

        Geometry? covered = null;
        for (int i = _layers.Count - 1; i >= 0; i--)
        {
            var layer = _layers[i];
            if (!layer.ToCanvas.TryInvert(out var inverse)) continue;

            if (covered != null)
            {
                // 在控件局部坐标中裁剪，包括旋转和阴影。
                layer.Visual.Clip = BuildExclusion(imageBounds, covered, inverse);
            }

            if (!layer.IsEffect) continue;
            var size = new Size(layer.Bounds.Width, layer.Bounds.Height);
            Geometry region = layer.IsEllipse ? new EllipseGeometry(new Rect(size))
                : new RectangleGeometry(new Rect(size));
            region.Transform = new MatrixTransform(layer.ToCanvas);
            covered = covered == null ? region : new CombinedGeometry(GeometryCombineMode.Union, covered, region);
        }

        if (covered != null) source.Clip = BuildExclusion(imageBounds, covered, Matrix.Identity);
    }

    private static Geometry BuildExclusion(Rect canvasBounds, Geometry coverage, Matrix canvasToLocal) =>
        new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(canvasBounds), coverage)
        {
            Transform = new MatrixTransform(canvasToLocal)
        };
}
