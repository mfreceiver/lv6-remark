using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Editor;

public sealed class OutputChecksTests
{
    [Fact]
    public void HiddenEffectCountExcludesVisibleEffectsAndOtherHiddenAnnotations()
    {
        Annotation[] annotations =
        [
            new BlurAnnotation { IsVisible = false },
            new PixelateAnnotation { IsVisible = false },
            new BlurAnnotation { IsVisible = true },
            new RectangleAnnotation { IsVisible = false }
        ];

        Assert.Equal(2, EditorView.CountHiddenEffects(annotations));
        annotations[0].IsVisible = true;
        Assert.Equal(1, EditorView.CountHiddenEffects(annotations));
    }
}
