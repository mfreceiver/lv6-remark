namespace Lv6.Remark.Core.Annotations;

/// <summary>
/// Groups annotation types by functional category.
/// Each concrete <see cref="Annotation"/> subclass returns its category via the <see cref="Annotation.Category"/> property.
/// </summary>
public enum AnnotationCategory
{
    Shapes,

    /// <summary>Pixel-level effects applied to a region: Blur, Highlight, Pixelate.</summary>
    Effects,

    /// <summary>Text-based overlays: Number, SpeechBalloon, Text.</summary>
    Text
}
