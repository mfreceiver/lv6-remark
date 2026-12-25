using SkiaSharp;

namespace Lv6.Remark.Core.Annotations;

/// <summary>
/// 只从底图采样的高斯模糊标注。 - applies blur to the region
/// </summary>
public partial class BlurAnnotation : BaseEffectAnnotation
{
    internal const float MaxAmount = 25;

    public BlurAnnotation()
    {
        ToolType = EditorTool.Blur;
        StrokeColor = "#00000000"; // Transparent border
        StrokeWidth = 0;
        Amount = 10; // Default blur radius
    }

    internal static SKBitmap? CreateBlurredSourceCache(SKBitmap source, float blurAmount)
    {
        if (source == null || !IsEffectSizeSupported(source.Width, source.Height) || !float.IsFinite(blurAmount))
            return null;

        float blurSigma = Math.Max(0, blurAmount);
        if (blurSigma <= 0)
        {
            var copy = source.Copy();
            if (copy is null || copy.IsNull || copy.IsEmpty)
            {
                copy?.Dispose();
                return null;
            }
            return copy;
        }

        if (!TryGetPadding(blurSigma, source.Width, source.Height, out int padding))
            return null;

        int extendedWidth = source.Width + padding * 2;
        int extendedHeight = source.Height + padding * 2;

        using var extendedSurface = SKSurface.Create(new SKImageInfo(extendedWidth, extendedHeight));
        if (extendedSurface == null)
        {
            return null;
        }

        var extendedCanvas = extendedSurface.Canvas;

        using (var clampShader = source.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp))
        using (var fillPaint = new SKPaint { Shader = clampShader })
        {
            extendedCanvas.Save();
            extendedCanvas.Translate(padding, padding);
            extendedCanvas.DrawRect(new SKRect(-padding, -padding, source.Width + padding, source.Height + padding), fillPaint);
            extendedCanvas.Restore();
        }

        using var blurSurface = SKSurface.Create(new SKImageInfo(extendedWidth, extendedHeight));
        if (blurSurface == null)
        {
            return null;
        }

        using (var extendedImage = extendedSurface.Snapshot())
        using (var extendedBitmap = SKBitmap.FromImage(extendedImage))
        using (var ownedImageFilter1 = SKImageFilter.CreateBlur(blurSigma, blurSigma))
        using (var blurPaint = new SKPaint { ImageFilter = ownedImageFilter1 })
        {
            blurSurface.Canvas.DrawBitmap(extendedBitmap, 0, 0, blurPaint);
        }

        using var blurredImage = blurSurface.Snapshot();
        using var blurredBitmap = SKBitmap.FromImage(blurredImage);

        var fullSourceRect = new SKRectI(padding, padding, padding + source.Width, padding + source.Height);
        var cachedBlurredSource = new SKBitmap();

        if (!blurredBitmap.ExtractSubset(cachedBlurredSource, fullSourceRect))
        {
            cachedBlurredSource.Dispose();
            return null;
        }

        return cachedBlurredSource;
    }

    private static bool TryGetPadding(float sigma, int width, int height, out int padding)
    {
        double edge = Math.Ceiling(Math.Max(0, sigma) * 3d);
        padding = 0;
        if (!IsEffectSizeSupported(width + 2 * edge, height + 2 * edge))
            return false;

        padding = (int)edge;
        return true;
    }

    internal override SKBitmap? CreateInteractionCacheBitmap(SKBitmap source)
    {
        return CreateBlurredSourceCache(source, Amount);
    }

    internal override void UpdateEffectFromInteractionCache(SKBitmap source, SKBitmap cachedEffectBitmap)
    {
        if (RotationAngle != 0)
        {
            UpdateEffectFromProcessedSource(source, cachedEffectBitmap);
            return;
        }

        UpdateEffectFromAlignedCache(source, cachedEffectBitmap);
    }

    internal override EffectBudgetEstimate EstimateEffectBudget(
        int sourceWidth,
        int sourceHeight,
        out int width,
        out int height,
        out long peakWorkingPixels,
        out long peakWorkingBytes)
    {
        peakWorkingPixels = 0;
        peakWorkingBytes = 0;
        var baseEstimate = EstimateEffectBitmapSize(out width, out height);
        if (baseEstimate != EffectBudgetEstimate.Renderable)
            return baseEstimate;

        if (!float.IsFinite(Amount))
            return EffectBudgetEstimate.Invalid;

        if (!TryCalculateArea(width, height, out long outputPixels))
            return EffectBudgetEstimate.Oversized;

        float blurSigma = Math.Max(0, Amount);
        long peakPixels;

        if (RotationAngle != 0)
        {
            if (!IsEffectSizeSupported(sourceWidth, sourceHeight))
                return EffectBudgetEstimate.Oversized;
            if (!TryCalculateArea(sourceWidth, sourceHeight, out long sourcePixels))
                return EffectBudgetEstimate.Oversized;

            if (blurSigma <= 0)
            {
                if (!TryAddPixels(outputPixels, sourcePixels, out peakPixels))
                    return EffectBudgetEstimate.Oversized;
            }
            else
            {
                if (!TryGetPadding(blurSigma, sourceWidth, sourceHeight, out int padding))
                    return EffectBudgetEstimate.Oversized;

                long extW = sourceWidth + padding * 2L;
                long extH = sourceHeight + padding * 2L;
                // In CreateBlurredSourceCache, extendedSurface, blurSurface, and one SKBitmap.FromImage
                // copy (first extendedBitmap, then blurredBitmap after extendedBitmap is disposed) are alive
                // simultaneously: 3 * extPixels. ExtractSubset shares blurredBitmap's backing pixel storage,
                // so TryUpdateEffectFromProcessedSource holds extPixels alongside outputPixels.
                if (!TryCalculateArea(extW, extH, out long extPixels) ||
                    !TryAddPixels(extPixels, extPixels, out long twoSurfaces) ||
                    !TryAddPixels(twoSurfaces, extPixels, out long threeBuffers) ||
                    !TryAddPixels(extPixels, outputPixels, out long cacheAndOutput))
                    return EffectBudgetEstimate.Oversized;

                peakPixels = Math.Max(threeBuffers, cacheAndOutput);
            }
        }
        else if (!TryGetAlignedIntersection(GetBounds(), sourceWidth, sourceHeight, out var validRect))
        {
            peakPixels = outputPixels;
        }
        else
        {
            if (!TryGetPadding(blurSigma, validRect.Width, validRect.Height, out int padding))
                return EffectBudgetEstimate.Oversized;

            long extW = validRect.Width + padding * 2L;
            long extH = validRect.Height + padding * 2L;
            // In the non-rotated path, result (outputPixels), extendedSurface, extendedBitmap,
            // blurSurface, and blurredBitmap (both SKBitmap.FromImage copies) are all alive together.
            if (!TryCalculateArea(extW, extH, out long extPixels) ||
                !TryAddPixels(extPixels, extPixels, out long twoBuffers) ||
                !TryAddPixels(twoBuffers, twoBuffers, out long fourBuffers) ||
                !TryAddPixels(outputPixels, fourBuffers, out peakPixels))
                return EffectBudgetEstimate.Oversized;
        }

        if (!TryCalculateRgbaBytes(peakPixels, out peakWorkingBytes))
            return EffectBudgetEstimate.Oversized;

        peakWorkingPixels = peakPixels;
        return EffectBudgetEstimate.Renderable;
    }

    /// <summary>
    /// Update the internal blurred bitmap based on the source image
    /// </summary>
    /// <param name="source">The full source image (SKBitmap)</param>
    internal override EffectPreparationResult PrepareEffect(SKBitmap source)
    {
        if (source == null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        if (!TryGetEffectBounds(out var rect))
            return HasRenderableArea(GetBounds()) ? EffectPreparationResult.Failed : EffectPreparationResult.DegenerateBlank;

        if (!float.IsFinite(Amount))
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        if (RotationAngle != 0)
        {
            using var blurredSource = CreateBlurredSourceCache(source, Amount);
            if (blurredSource == null)
            {
                DisposeEffect();
                return EffectPreparationResult.Failed;
            }

            return TryUpdateEffectFromProcessedSource(source, blurredSource);
        }

        int fullW = (int)rect.Width;
        int fullH = (int)rect.Height;

        // Convert annotation bounds to integer rect
        var annotationRect = new SKRectI((int)rect.Left, (int)rect.Top, (int)rect.Right, (int)rect.Bottom);

        // Find intersection with source image bounds
        var validRect = annotationRect;
        validRect.Intersect(new SKRectI(0, 0, source.Width, source.Height));

        // Create result bitmap at FULL annotation size (including out-of-bounds areas)
        var result = TryAllocEffectBitmap(fullW, fullH);
        if (result is null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }
        result.Erase(SKColors.Transparent);

        // If no valid intersection, return empty bitmap
        if (validRect.Width <= 0 || validRect.Height <= 0)
        {
            EffectBitmap?.Dispose();
            EffectBitmap = result;
            return EffectPreparationResult.Succeeded;
        }

        // Calculate blur parameters
        var blurSigma = Math.Max(0, Amount);
        if (!TryGetPadding(blurSigma, validRect.Width, validRect.Height, out int padding))
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        // Calculate padded region for blur context (around the valid region)
        var wantedPaddedRect = new SKRectI(
            validRect.Left - padding,
            validRect.Top - padding,
            validRect.Right + padding,
            validRect.Bottom + padding
        );

        // Clamp padded region to source bounds
        var actualPaddedRect = wantedPaddedRect;
        actualPaddedRect.Intersect(new SKRectI(0, 0, source.Width, source.Height));

        if (actualPaddedRect.Width <= 0 || actualPaddedRect.Height <= 0)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        // Extract padded region from source
        using var paddedCrop = new SKBitmap();
        if (!source.ExtractSubset(paddedCrop, actualPaddedRect))
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        // Step 1: Create extended surface with clamped edges
        using var extendedSurface = SKSurface.Create(new SKImageInfo(wantedPaddedRect.Width, wantedPaddedRect.Height));
        if (extendedSurface is null)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        var extendedCanvas = extendedSurface.Canvas;

        // Use clamp shader to extend edge pixels where padding was clipped
        using var clampShader = paddedCrop.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        using var fillPaint = new SKPaint { Shader = clampShader };

        float cropOffsetX = actualPaddedRect.Left - wantedPaddedRect.Left;
        float cropOffsetY = actualPaddedRect.Top - wantedPaddedRect.Top;

        extendedCanvas.Save();
        extendedCanvas.Translate(cropOffsetX, cropOffsetY);
        extendedCanvas.DrawRect(new SKRect(-cropOffsetX, -cropOffsetY, wantedPaddedRect.Width - cropOffsetX, wantedPaddedRect.Height - cropOffsetY), fillPaint);
        extendedCanvas.Restore();

        // Step 2: Apply blur to the extended surface
        using var extendedImage = extendedSurface.Snapshot();
        using var extendedBitmap = SKBitmap.FromImage(extendedImage);
        if (extendedBitmap is null || extendedBitmap.IsNull || extendedBitmap.IsEmpty)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        using var blurSurface = SKSurface.Create(new SKImageInfo(wantedPaddedRect.Width, wantedPaddedRect.Height));
        if (blurSurface is null)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        var blurCanvas = blurSurface.Canvas;

        using var blurPaint = new SKPaint();
        using var ownedImageFilter2 = SKImageFilter.CreateBlur(blurSigma, blurSigma);
        blurPaint.ImageFilter = ownedImageFilter2;
        blurCanvas.DrawBitmap(extendedBitmap, 0, 0, blurPaint);

        // Step 3: Extract the valid region from blurred result
        using var blurredImage = blurSurface.Snapshot();
        using var blurredBitmap = SKBitmap.FromImage(blurredImage);
        if (blurredBitmap is null || blurredBitmap.IsNull || blurredBitmap.IsEmpty)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        // The valid region within the blurred bitmap
        var validInBlurred = new SKRectI(
            padding,
            padding,
            padding + validRect.Width,
            padding + validRect.Height
        );
        validInBlurred.Intersect(new SKRectI(0, 0, blurredBitmap.Width, blurredBitmap.Height));

        if (validInBlurred.Width <= 0 || validInBlurred.Height <= 0)
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        using var blurredRegion = new SKBitmap();
        if (!blurredBitmap.ExtractSubset(blurredRegion, validInBlurred))
        {
            result.Dispose();
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        // Step 4: Draw blurred region into result at correct offset
        // The offset is where the valid region starts within the full annotation bounds
        int drawX = validRect.Left - annotationRect.Left;
        int drawY = validRect.Top - annotationRect.Top;

        using (var resultCanvas = new SKCanvas(result))
        {
            resultCanvas.DrawBitmap(blurredRegion, drawX, drawY);
        }

        EffectBitmap?.Dispose();
        EffectBitmap = result;
        return EffectPreparationResult.Succeeded;
    }
}
