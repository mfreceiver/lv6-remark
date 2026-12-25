using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class AverageAnnotationTests
{
    [Fact]
    public void MeanCompositesTransparencyOnWhiteAndRoundsHalfUp()
    {
        using var source = new SKBitmap(2, 1);
        source.SetPixel(0, 0, new SKColor(0, 0, 0, 255));
        source.SetPixel(1, 0, new SKColor(0, 0, 0, 0));
        using var effect = new AverageAnnotation { StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(2, 1) };

        effect.UpdateEffect(source);
        Assert.Equal(new SKColor(128, 128, 128), effect.EffectBitmap!.GetPixel(0, 0));
        Assert.Equal("#FF808080", effect.CreateFallback(source)!.FillColor);
    }

    [Fact]
    public void RotatedRegionSamplesOnlyPixelCentersInsideAndClipsToSource()
    {
        using var source = new SKBitmap(6, 6);
        source.Erase(SKColors.Red);
        for (int y = 2; y < 4; y++)
            for (int x = 1; x < 5; x++)
                source.SetPixel(x, y, SKColors.Blue);
        using var effect = new AverageAnnotation
        {
            StartPoint = new SKPoint(2, 1),
            EndPoint = new SKPoint(4, 5),
            RotationAngle = 90
        };
        effect.UpdateEffect(source);
        Assert.Equal(SKColors.Blue, effect.EffectBitmap!.GetPixel(0, 0));

        effect.RotationAngle = 0;
        effect.StartPoint = new SKPoint(-2, 0);
        effect.EndPoint = new SKPoint(1, 2);
        effect.UpdateEffect(source);
        Assert.Equal(SKColors.Red, effect.EffectBitmap!.GetPixel(0, 0));
        effect.StartPoint = new SKPoint(-3, -3);
        effect.EndPoint = new SKPoint(-1, -1);
        effect.UpdateEffect(source);
        Assert.Null(effect.CreateFallback(source));
        Assert.Equal(new SKColor(0, 0, 0, 0), effect.EffectBitmap!.GetPixel(0, 0));
    }

    [Fact]
    public void FractionalBoundsUsePixelCentersAndFallbackPreservesIdentity()
    {
        using var source = new SKBitmap(3, 2);
        source.Erase(SKColors.Red);
        source.SetPixel(1, 0, SKColors.Blue);
        source.SetPixel(1, 1, SKColors.Blue);
        using var effect = new AverageAnnotation
        {
            StartPoint = new SKPoint(0.6f, 0),
            EndPoint = new SKPoint(1.6f, 2),
            IsLocked = true,
            ZIndex = 7
        };
        var fallback = Assert.IsType<RectangleAnnotation>(effect.CreateFallback(source));
        Assert.Equal(effect.Id, fallback.Id);
        Assert.Equal(effect.StartPoint, fallback.StartPoint);
        Assert.Equal(effect.EndPoint, fallback.EndPoint);
        Assert.Equal(effect.ZIndex, fallback.ZIndex);
        Assert.True(fallback.IsLocked);
        Assert.Equal(0, fallback.StrokeWidth);
        Assert.Equal(0, fallback.CornerRadius);
        Assert.Equal("#FF0000FF", fallback.FillColor);
    }

    [Fact]
    public void MovingAndResizingRecomputeInsteadOfReusingInteractionCache()
    {
        using var source = new SKBitmap(4, 2);
        source.Erase(SKColors.Red);
        source.SetPixel(2, 0, SKColors.Blue);
        source.SetPixel(3, 0, SKColors.Blue);
        source.SetPixel(2, 1, SKColors.Blue);
        source.SetPixel(3, 1, SKColors.Blue);
        using var effect = new AverageAnnotation { StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(2, 2) };
        using var cache = effect.CreateInteractionCacheBitmap(source)!;
        effect.UpdateEffectFromInteractionCache(source, cache);
        Assert.Equal(SKColors.Red, effect.EffectBitmap!.GetPixel(0, 0));
        effect.StartPoint = new SKPoint(2, 0);
        effect.EndPoint = new SKPoint(4, 2);
        effect.UpdateEffectFromInteractionCache(source, cache);
        Assert.Equal(SKColors.Blue, effect.EffectBitmap!.GetPixel(0, 0));
        effect.StartPoint = new SKPoint(0, 0);
        effect.UpdateEffectFromInteractionCache(source, cache);
        Assert.Equal(new SKColor(128, 0, 128), effect.EffectBitmap!.GetPixel(0, 0));
    }

    [Fact]
    public void SwitchingModesPreservesIdentityOrderAndHistory()
    {
        using var source = new SKBitmap(16, 16);
        source.Erase(SKColors.Red);
        using var core = new EditorCore();
        core.LoadSource(DocumentSource.Create(source.Copy(), null, new Dpi(96, 96), null));
        var first = new RectangleAnnotation { StartPoint = new SKPoint(0, 0), EndPoint = new SKPoint(2, 2) };
        var blur = new BlurAnnotation { StartPoint = new SKPoint(2, 2), EndPoint = new SKPoint(8, 8) };
        core.AddAnnotation(first);
        core.AddAnnotation(blur);
        Assert.True(core.ReplaceEffectMode(blur.Id, EffectMode.Average, float.NaN));
        Assert.Equal(blur.Id, Assert.IsType<AverageAnnotation>(core.Annotations[1]).Id);
        Assert.Same(first, core.Annotations[0]);
        Assert.True(core.ReplaceEffectMode(blur.Id, EffectMode.Pixelate, 4));
        Assert.Equal(blur.Id, Assert.IsType<PixelateAnnotation>(core.Annotations[1]).Id);
        core.Undo();
        Assert.Equal(blur.Id, Assert.IsType<AverageAnnotation>(core.Annotations[1]).Id);
        core.Redo();
        Assert.Equal(blur.Id, Assert.IsType<PixelateAnnotation>(core.Annotations[1]).Id);
    }

    [Fact]
    public void SwitchingNonRectangularEffectsToAverageIsRejected()
    {
        using var core = new EditorCore();
        core.LoadSource(DocumentSource.Create(new SKBitmap(12, 12), null, new Dpi(96, 96), null));
        var blur = new BlurAnnotation { StartPoint = new SKPoint(1, 1), EndPoint = new SKPoint(8, 8), IsEllipse = true };
        core.AddAnnotation(blur);
        Assert.False(core.ReplaceEffectMode(blur.Id, EffectMode.Average, 10));
        Assert.Same(blur, core.Annotations[0]);
    }
}
