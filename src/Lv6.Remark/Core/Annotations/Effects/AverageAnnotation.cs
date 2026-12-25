using SkiaSharp;

namespace Lv6.Remark.Core.Annotations;

/// <summary>以底图选区像素的均色覆盖矩形区域。</summary>
public sealed class AverageAnnotation : BaseEffectAnnotation
{
    public AverageAnnotation()
    {
        ToolType = EditorTool.Average;
        StrokeColor = "#00000000";
        StrokeWidth = 0;
    }

    // The preview infrastructure requires a cache bitmap. Its contents are deliberately
    // unused: the mean depends on the current position, dimensions and rotation.
    internal override SKBitmap? CreateInteractionCacheBitmap(SKBitmap source) => TryAllocEffectBitmap(1, 1);

    internal override void UpdateEffectFromInteractionCache(SKBitmap source, SKBitmap cachedEffectBitmap) => UpdateEffect(source);

    internal override EffectBudgetEstimate EstimateEffectBudget(
        int sourceWidth, int sourceHeight, out int width, out int height,
        out long peakWorkingPixels, out long peakWorkingBytes)
    {
        var bounds = GetBounds();
        if (!float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) ||
            !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom) ||
            !float.IsFinite(RotationAngle) || IsEllipse || IsFreehand || sourceWidth <= 0 || sourceHeight <= 0)
        {
            width = height = 0;
            peakWorkingPixels = peakWorkingBytes = 0;
            return EffectBudgetEstimate.Invalid;
        }

        var estimate = base.EstimateEffectBudget(sourceWidth, sourceHeight, out width, out height,
            out peakWorkingPixels, out peakWorkingBytes);
        if (estimate == EffectBudgetEstimate.Renderable)
        {
            // ImageBrush 使用 Stretch.Fill，一块均色只需一个像素。
            width = height = 1;
            peakWorkingPixels = 1;
            peakWorkingBytes = 4;
        }
        return estimate;
    }

    internal override EffectPreparationResult PrepareEffect(SKBitmap source)
    {
        if (source is null || source.IsNull || source.IsEmpty)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        var estimate = EstimateEffectBudget(source.Width, source.Height, out int width, out int height, out _, out _);
        if (estimate != EffectBudgetEstimate.Renderable)
        {
            DisposeEffect();
            return estimate == EffectBudgetEstimate.Degenerate ? EffectPreparationResult.DegenerateBlank : EffectPreparationResult.Failed;
        }

        var bitmap = TryAllocEffectBitmap(width, height);
        if (bitmap is null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        bitmap.Erase(TrySample(source, out var color) ? color : SKColors.Transparent);
        EffectBitmap?.Dispose();
        EffectBitmap = bitmap;
        return EffectPreparationResult.Succeeded;
    }

    /// <summary>将当前均色转为同身份的普通矩形；没有采样像素时返回 null。</summary>
    public RectangleAnnotation? CreateFallback(SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!TrySample(source, out var color))
            return null;

        return new RectangleAnnotation
        {
            Id = Id,
            StartPoint = StartPoint,
            EndPoint = EndPoint,
            RotationAngle = RotationAngle,
            IsSelected = IsSelected,
            IsVisible = IsVisible,
            IsLocked = IsLocked,
            ZIndex = ZIndex,
            StrokeWidth = 0,
            StrokeColor = "#00000000",
            CornerRadius = 0,
            FillColor = $"#FF{color.Red:X2}{color.Green:X2}{color.Blue:X2}"
        };
    }

    private bool TrySample(SKBitmap source, out SKColor color)
    {
        color = default;
        var bounds = GetBounds();
        if (source.IsNull || source.IsEmpty || IsEllipse || IsFreehand ||
            !float.IsFinite(bounds.Left) || !float.IsFinite(bounds.Top) ||
            !float.IsFinite(bounds.Right) || !float.IsFinite(bounds.Bottom) ||
            !float.IsFinite(RotationAngle) || !HasRenderableArea(bounds))
            return false;

        double centerX = ((double)bounds.Left + bounds.Right) / 2;
        double centerY = ((double)bounds.Top + bounds.Bottom) / 2;
        var (sin, cos) = Math.SinCos(RotationAngle * Math.PI / 180);
        double halfWidth = bounds.Width / 2d, halfHeight = bounds.Height / 2d;
        double rx = Math.Abs(cos) * halfWidth + Math.Abs(sin) * halfHeight;
        double ry = Math.Abs(sin) * halfWidth + Math.Abs(cos) * halfHeight;
        int left = (int)Math.Clamp(Math.Floor(centerX - rx), 0, source.Width);
        int top = (int)Math.Clamp(Math.Floor(centerY - ry), 0, source.Height);
        int right = (int)Math.Clamp(Math.Ceiling(centerX + rx), 0, source.Width);
        int bottom = (int)Math.Clamp(Math.Ceiling(centerY + ry), 0, source.Height);
        long red = 0, green = 0, blue = 0, weight = 0;
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                double dx = x + 0.5 - centerX, dy = y + 0.5 - centerY;
                double u = dx * cos + dy * sin, v = dy * cos - dx * sin;
                if (u < -halfWidth || u >= halfWidth || v < -halfHeight || v >= halfHeight)
                    continue;
                var pixel = source.GetPixel(x, y);
                int white = 255 * (255 - pixel.Alpha);
                red += pixel.Red * pixel.Alpha + white;
                green += pixel.Green * pixel.Alpha + white;
                blue += pixel.Blue * pixel.Alpha + white;
                weight += 255;
            }
        }

        if (weight == 0)
            return false;
        color = new SKColor((byte)((red + weight / 2) / weight),
            (byte)((green + weight / 2) / weight), (byte)((blue + weight / 2) / weight));
        return true;
    }
}
