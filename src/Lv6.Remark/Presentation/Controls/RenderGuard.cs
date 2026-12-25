using Avalonia.Media;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>
/// 渲染边界对标注值的守卫。标注值在保存校验拒绝之前仍留在场景里并被重画，
/// 这里只判断「能不能画」，非法值让对应部分不画，不回退默认值。
/// </summary>
internal static class RenderGuard
{
    // Avalonia 的 FormattedText 接受的字号上限（内部常量未公开）；TextLayout 构造时不校验上限，
    // 但同样的数值在 FormattedText 路径会抛异常，且会产生非有限度量，所以两种文字路径共用这个上限。
    internal const double MaxFontSize = 35791.39406666667;

    /// <summary>字号是否可交给 Avalonia 的文字排版：有限、大于 0、不超过共用上限。</summary>
    internal static bool IsValidFontSize(double fontSize) =>
        double.IsFinite(fontSize) && fontSize > 0 && fontSize <= MaxFontSize;

    /// <summary>颜色串是否能解析；失败时调用方跳过对应部分的绘制。</summary>
    internal static bool TryParseColor(string? value, out Color color) =>
        Color.TryParse(value, out color);
}
