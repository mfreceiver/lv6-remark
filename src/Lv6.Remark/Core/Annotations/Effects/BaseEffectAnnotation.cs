using SkiaSharp;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Lv6.Remark.Core.Annotations;

/// <summary>
/// Base class for effect annotations (Blur, Pixelate, Highlight)
/// </summary>
public abstract partial class BaseEffectAnnotation : Annotation, IDisposable
{
    public override AnnotationCategory Category => AnnotationCategory.Effects;

    /// <summary>
    /// Effect radius / strength
    /// </summary>
    public float Amount { get; set; } = 10;

    /// <summary>
    /// Whether the effect is applied as a region (rectangle) or freehand
    /// </summary>
    public bool IsFreehand { get; set; }

    /// <summary>
    /// Whether the effect region is rendered as an ellipse instead of a rectangle.
    /// </summary>
    public bool IsEllipse { get; set; }

    /// <summary>
    /// The generated bitmap for the effect (pre-rendered effect result)
    /// </summary>
    [JsonIgnore]
    public SKBitmap? EffectBitmap { get; protected set; }

    public override bool HitTest(SKPoint point, float tolerance = 5)
    {
        var bounds = GetBounds();

        point = GetUnrotatedPoint(point, bounds);

        var inflatedBounds = SKRect.Inflate(bounds, tolerance, tolerance);

        if (!IsEllipse)
        {
            return inflatedBounds.Contains(point);
        }

        float radiusX = inflatedBounds.Width / 2f;
        float radiusY = inflatedBounds.Height / 2f;
        if (radiusX <= 0 || radiusY <= 0)
        {
            return false;
        }

        float normalizedX = (point.X - inflatedBounds.MidX) / radiusX;
        float normalizedY = (point.Y - inflatedBounds.MidY) / radiusY;
        return normalizedX * normalizedX + normalizedY * normalizedY <= 1f;
    }

    public override Annotation Clone()
    {
        var clone = (BaseEffectAnnotation)base.Clone();
        // Don't copy the bitmap - it will be regenerated when needed
        // This avoids shared bitmap references and potential disposal issues
        clone.EffectBitmap = null;
        return clone;
    }

    /// <summary>
    /// Updates the effect bitmap based on the source image
    /// </summary>
    public virtual void UpdateEffect(SKBitmap source) => _ = PrepareEffect(source);

    internal virtual EffectPreparationResult PrepareEffect(SKBitmap source) => EffectPreparationResult.Failed;

    internal static bool HasRenderableArea(SKRect bounds) =>
        float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height) &&
        bounds.Width >= 1 && bounds.Height >= 1;

    internal enum EffectBudgetEstimate
    {
        Renderable,
        Degenerate,
        Oversized,
        Invalid
    }

    internal enum EffectPreparationResult
    {
        Succeeded,
        DegenerateBlank,
        Failed
    }

    internal const long MaxEffectPixels = 100_000_000;
    internal const long MaxBatchEffectPixels = MaxEffectPixels;
    internal const long MaxBatchEffectBytes = MaxBatchEffectPixels * 4L;

    internal static bool TryCalculateArea(long width, long height, out long pixels)
    {
        pixels = 0;
        if (width <= 0 || height <= 0)
            return false;
        try
        {
            pixels = checked(width * height);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal static bool TryCalculateRgbaBytes(long pixels, out long bytes)
    {
        bytes = 0;
        if (pixels < 0)
            return false;
        try
        {
            bytes = checked(pixels * 4L);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal static bool TryAddPixels(long first, long second, out long total)
    {
        total = 0;
        if (first < 0 || second < 0)
            return false;
        try
        {
            total = checked(first + second);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    internal virtual EffectBudgetEstimate EstimateEffectBitmapSize(out int width, out int height)
    {
        width = 0;
        height = 0;
        var bounds = GetBounds();
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height))
            return EffectBudgetEstimate.Invalid;
        if (!HasRenderableArea(bounds))
            return EffectBudgetEstimate.Degenerate;
        if (!IsEffectSizeSupported(bounds.Width, bounds.Height))
            return EffectBudgetEstimate.Oversized;

        width = (int)bounds.Width;
        height = (int)bounds.Height;
        return width >= 1 && height >= 1 ? EffectBudgetEstimate.Renderable : EffectBudgetEstimate.Degenerate;
    }

    /// <summary>
    /// Estimates the retained output size and peak working buffer size (including temporary
    /// bitmaps/surfaces alive simultaneously during <see cref="PrepareEffect"/>).
    /// </summary>
    internal virtual EffectBudgetEstimate EstimateEffectBudget(
        int sourceWidth,
        int sourceHeight,
        out int width,
        out int height,
        out long peakWorkingPixels,
        out long peakWorkingBytes)
    {
        peakWorkingPixels = 0;
        peakWorkingBytes = 0;
        var estimate = EstimateEffectBitmapSize(out width, out height);
        if (estimate != EffectBudgetEstimate.Renderable)
            return estimate;

        if (!TryCalculateArea(width, height, out long outputPixels) ||
            !TryCalculateRgbaBytes(outputPixels, out long outputBytes))
            return EffectBudgetEstimate.Oversized;

        peakWorkingPixels = outputPixels;
        peakWorkingBytes = outputBytes;
        return EffectBudgetEstimate.Renderable;
    }

    protected static bool TryGetAlignedIntersection(SKRect rect, int sourceWidth, int sourceHeight, out SKRectI validRect)
    {
        validRect = default;
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return false;

        if (rect.Right <= 0 || rect.Left >= sourceWidth || rect.Bottom <= 0 || rect.Top >= sourceHeight)
            return false;

        int left = (int)Math.Clamp(rect.Left, 0, sourceWidth);
        int top = (int)Math.Clamp(rect.Top, 0, sourceHeight);
        int right = (int)Math.Clamp(rect.Right, 0, sourceWidth);
        int bottom = (int)Math.Clamp(rect.Bottom, 0, sourceHeight);
        validRect = new SKRectI(left, top, right, bottom);
        return validRect.Width > 0 && validRect.Height > 0;
    }

    protected static bool IsEffectSizeSupported(double width, double height) =>
        width >= 1 && height >= 1 && width * height <= MaxEffectPixels;

    protected static SKBitmap? TryAllocEffectBitmap(int width, int height)
    {
        if (!IsEffectSizeSupported(width, height))
            return null;

        var bitmap = new SKBitmap();
        if (bitmap.TryAllocPixels(new SKImageInfo(width, height)))
            return bitmap;

        bitmap.Dispose();
        return null;
    }

    protected bool TryGetEffectBounds(out SKRect bounds)
    {
        bounds = GetBounds();
        if (IsEffectSizeSupported(bounds.Width, bounds.Height))
            return true;

        DisposeEffect();
        return false;
    }

    internal virtual string GetInteractionCacheKey()
    {
        return $"{GetType().FullName}:{Amount.ToString("R", CultureInfo.InvariantCulture)}";
    }

    internal virtual SKBitmap? CreateInteractionCacheBitmap(SKBitmap source)
    {
        return null;
    }

    internal virtual void UpdateEffectFromInteractionCache(SKBitmap source, SKBitmap cachedEffectBitmap)
    {
        UpdateEffectFromAlignedCache(source, cachedEffectBitmap);
    }

    protected void UpdateEffectFromProcessedSource(SKBitmap source, SKBitmap processedSource) =>
        _ = TryUpdateEffectFromProcessedSource(source, processedSource);

    internal EffectPreparationResult TryUpdateEffectFromProcessedSource(SKBitmap source, SKBitmap processedSource)
    {
        if (source == null || processedSource == null ||
            processedSource.Width != source.Width || processedSource.Height != source.Height)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        if (!TryGetEffectBounds(out var rect))
            return HasRenderableArea(GetBounds()) ? EffectPreparationResult.Failed : EffectPreparationResult.DegenerateBlank;

        int fullW = (int)rect.Width;
        int fullH = (int)rect.Height;

        var result = TryAllocEffectBitmap(fullW, fullH);
        if (result is null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }
        result.Erase(SKColors.Transparent);

        using (var canvas = new SKCanvas(result))
        {
            if (RotationAngle != 0)
            {
                float localCenterX = fullW / 2f;
                float localCenterY = fullH / 2f;
                canvas.Translate(localCenterX, localCenterY);
                canvas.RotateDegrees(-RotationAngle);
                canvas.Translate(-localCenterX, -localCenterY);
            }

            canvas.DrawBitmap(processedSource, -rect.Left, -rect.Top);
        }

        EffectBitmap?.Dispose();
        EffectBitmap = result;
        return EffectPreparationResult.Succeeded;
    }

    protected void UpdateEffectFromAlignedCache(SKBitmap source, SKBitmap cachedEffectBitmap) =>
        _ = TryUpdateEffectFromAlignedCache(source, cachedEffectBitmap);

    internal EffectPreparationResult TryUpdateEffectFromAlignedCache(SKBitmap source, SKBitmap cachedEffectBitmap)
    {
        if (source == null || cachedEffectBitmap == null ||
            cachedEffectBitmap.Width != source.Width || cachedEffectBitmap.Height != source.Height)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        if (!TryGetEffectBounds(out var rect))
            return HasRenderableArea(GetBounds()) ? EffectPreparationResult.Failed : EffectPreparationResult.DegenerateBlank;

        int fullW = (int)rect.Width;
        int fullH = (int)rect.Height;

        var annotationRect = new SKRectI((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom);
        var validRect = annotationRect;
        validRect.Intersect(new SKRectI(0, 0, source.Width, source.Height));

        var result = TryAllocEffectBitmap(fullW, fullH);
        if (result is null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }
        result.Erase(SKColors.Transparent);

        if (validRect.Width <= 0 || validRect.Height <= 0)
        {
            EffectBitmap?.Dispose();
            EffectBitmap = result;
            return EffectPreparationResult.Succeeded;
        }

        using var cachedRegion = new SKBitmap();
        if (!cachedEffectBitmap.ExtractSubset(cachedRegion, validRect))
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        int drawX = validRect.Left - annotationRect.Left;
        int drawY = validRect.Top - annotationRect.Top;

        using (var resultCanvas = new SKCanvas(result))
        {
            resultCanvas.DrawBitmap(cachedRegion, drawX, drawY);
        }

        EffectBitmap?.Dispose();
        EffectBitmap = result;
        return EffectPreparationResult.Succeeded;
    }

    /// <summary>
    /// Disposes the effect bitmap
    /// </summary>
    public void DisposeEffect()
    {
        EffectBitmap?.Dispose();
        EffectBitmap = null;
    }

    /// <summary>
    /// Dispose unmanaged resources (EffectBitmap)
    /// </summary>
    public void Dispose()
    {
        DisposeEffect();
        GC.SuppressFinalize(this);
    }
}
