#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using SkiaSharp;

namespace Lv6.Remark.Core.Annotations;

/// <summary>
/// 只从底图采样的马赛克标注。 - applies pixelation to the region
/// </summary>
public partial class PixelateAnnotation : BaseEffectAnnotation
{
    public PixelateAnnotation()
    {
        ToolType = EditorTool.Pixelate;
        StrokeColor = "#00000000";
        StrokeWidth = 0;
        Amount = 10; // Default pixel size
    }

    internal static SKBitmap? CreatePixelatedSourceCache(SKBitmap source, float pixelAmount)
    {
        if (source == null || !float.IsFinite(pixelAmount) || !IsEffectSizeSupported(source.Width, source.Height))
            return null;

        var pixelSize = (int)Math.Clamp(Math.Max(1, pixelAmount), 1, int.MaxValue);
        int w = Math.Max(1, source.Width / pixelSize);
        int h = Math.Max(1, source.Height / pixelSize);

        using var small = TryAllocEffectBitmap(w, h);
        if (small is null || !source.ScalePixels(small, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
            return null;

        var result = TryAllocEffectBitmap(source.Width, source.Height);
        if (result is null || small.ScalePixels(result, new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)))
            return result;

        result.Dispose();
        return null;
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

        if (!IsEffectSizeSupported(sourceWidth, sourceHeight))
            return EffectBudgetEstimate.Oversized;

        if (!TryCalculateArea(width, height, out long outputPixels) ||
            !TryCalculateArea(sourceWidth, sourceHeight, out long sourcePixels))
            return EffectBudgetEstimate.Oversized;

        int pixelSize = (int)Math.Clamp(Math.Max(1, Amount), 1, int.MaxValue);
        int smallW = Math.Max(1, sourceWidth / pixelSize);
        int smallH = Math.Max(1, sourceHeight / pixelSize);
        if (!TryCalculateArea(smallW, smallH, out long smallPixels) ||
            !TryAddPixels(sourcePixels, Math.Max(smallPixels, outputPixels), out long peakPixels) ||
            !TryCalculateRgbaBytes(peakPixels, out peakWorkingBytes))
            return EffectBudgetEstimate.Oversized;

        peakWorkingPixels = peakPixels;
        return EffectBudgetEstimate.Renderable;
    }

    internal override SKBitmap? CreateInteractionCacheBitmap(SKBitmap source)
    {
        return CreatePixelatedSourceCache(source, Amount);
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

    internal override EffectPreparationResult PrepareEffect(SKBitmap source)
    {
        if (source == null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        if (!TryGetEffectBounds(out _))
            return HasRenderableArea(GetBounds()) ? EffectPreparationResult.Failed : EffectPreparationResult.DegenerateBlank;

        if (!float.IsFinite(Amount))
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        using var pixelatedSource = CreatePixelatedSourceCache(source, Amount);
        if (pixelatedSource == null)
        {
            DisposeEffect();
            return EffectPreparationResult.Failed;
        }

        return RotationAngle != 0
            ? TryUpdateEffectFromProcessedSource(source, pixelatedSource)
            : TryUpdateEffectFromAlignedCache(source, pixelatedSource);
    }
}
