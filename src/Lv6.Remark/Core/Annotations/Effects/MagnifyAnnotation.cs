#region License Information (GPL v3)

/*
    ShareX.ImageEditor - The UI-agnostic Editor library for ShareX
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
using System.Text.Json.Serialization;

namespace Lv6.Remark.Core.Annotations;

/// <summary>从独立的显示源取样，并在显示器内放大底图细节。</summary>
public partial class MagnifyAnnotation : BaseEffectAnnotation, IJsonOnDeserialized
{
    internal const float DefaultAmount = 2;
    internal const float MinAmount = 1;
    internal const float MaxAmount = 5;
    internal const float AmountStep = 0.5f;
    internal const float MaxPersistedAmount = 10;
    private static readonly SKSamplingOptions Sampling = new(SKCubicResampler.Mitchell);
    private SKPoint? _sourcePoint;

    /// <summary>创建矩形区域的 2 倍放大镜。</summary>
    public MagnifyAnnotation()
    {
        ToolType = EditorTool.Magnify;
        Amount = DefaultAmount;
    }

    /// <summary>显示源中心在原图坐标系中的位置。</summary>
    public SKPoint SourcePoint
    {
        get
        {
            if (_sourcePoint is { } source)
                return source;

            var bounds = GetBounds();
            return new SKPoint(bounds.MidX, bounds.MidY);
        }
        set => _sourcePoint = value;
    }

    internal float Zoom => Math.Clamp(Amount, MinAmount, MaxPersistedAmount);

    void IJsonOnDeserialized.OnDeserialized()
    {
        // 0.1.0 的轨迹没有源点。等待端点均已读取，再固定显示源位置。
        if (_sourcePoint is not null)
            return;

        _sourcePoint = SourcePoint;
        if (StrokeWidth == 0 && StrokeColor == "#00000000")
        {
            StrokeColor = DefaultStrokeColor;
            StrokeWidth = DefaultStrokeWidth;
        }
    }

    /// <summary>测试显示器及源点手柄是否命中。</summary>
    public override bool HitTest(SKPoint point, float tolerance = 5) =>
        SKPoint.Distance(point, SourcePoint) <= tolerance || base.HitTest(point, tolerance);

    internal override void TransformAdditionalPoints(Func<SKPoint, SKPoint> transformPoint)
    {
        if (_sourcePoint is { } source)
        {
            SourcePoint = transformPoint(source);
        }
    }

    internal override void MoveBy(float deltaX, float deltaY)
    {
        base.MoveBy(deltaX, deltaY);
        TransformAdditionalPoints(point => new SKPoint(point.X + deltaX, point.Y + deltaY));
    }

    private static bool TryGetTargetBitmapSize(SKRect bounds, out int width, out int height)
    {
        width = 0;
        height = 0;
        double area = (double)bounds.Width * bounds.Height;
        if (!double.IsFinite(area) || area < 1)
            return false;

        // 大区域按比例降低缓存分辨率，几何与取样范围仍由原始边界决定。
        double scale = Math.Min(1, Math.Sqrt(MaxEffectPixels / area));
        width = (int)Math.Clamp(bounds.Width * scale, 1, MaxEffectPixels);
        height = (int)Math.Clamp(bounds.Height * scale, 1, MaxEffectPixels);
        return width >= 1 && height >= 1;
    }

    internal override EffectBudgetEstimate EstimateEffectBitmapSize(out int width, out int height)
    {
        width = 0;
        height = 0;
        var bounds = GetBounds();
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) || !float.IsFinite(Amount))
            return EffectBudgetEstimate.Invalid;
        if (!HasRenderableArea(bounds))
            return EffectBudgetEstimate.Degenerate;
        if (!TryGetTargetBitmapSize(bounds, out width, out height))
            return EffectBudgetEstimate.Invalid;

        return EffectBudgetEstimate.Renderable;
    }

    /// <summary>根据只读底图生成放大镜的局部位图。</summary>
    internal override EffectPreparationResult PrepareEffect(SKBitmap source)
    {
        DisposeEffect();
        if (source == null)
            return EffectPreparationResult.Failed;

        var bounds = GetBounds();
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) || !float.IsFinite(Amount))
            return EffectPreparationResult.Failed;
        if (!HasRenderableArea(bounds))
            return EffectPreparationResult.DegenerateBlank;

        if (!TryGetTargetBitmapSize(bounds, out int width, out int height))
            return EffectPreparationResult.Failed;

        var result = new SKBitmap();
        if (!result.TryAllocPixels(new SKImageInfo(width, height)))
        {
            result.Dispose();
            return EffectPreparationResult.Failed;
        }

        try
        {
            using var canvas = new SKCanvas(result);
            using var image = SKImage.FromBitmap(source);
            using var shader = image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, Sampling);
            using var paint = new SKPaint { Shader = shader, BlendMode = SKBlendMode.Src };
            var sourcePoint = SourcePoint;
            canvas.Translate(width / 2f, height / 2f);
            canvas.Scale(width / bounds.Width, height / bounds.Height);
            // 显示源与显示器保持同一角度，画布旋转后取样像素仍与底图方向一致。
            canvas.RotateDegrees(-RotationAngle);
            canvas.Scale(Zoom, Zoom);
            canvas.Translate(-sourcePoint.X, -sourcePoint.Y);
            canvas.DrawPaint(paint);
            EffectBitmap = result;
            return EffectPreparationResult.Succeeded;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
