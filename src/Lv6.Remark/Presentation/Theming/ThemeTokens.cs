using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Lv6.Remark.Hosting;

namespace Lv6.Remark.Presentation.Theming;

/// <summary>从应用资源与应用加载的主题样式中读取代码使用的颜色令牌。</summary>
internal static class ThemeTokens
{
    // 此值供主题尚未加载时的设置序列化，与 CSS 的 Accent 令牌一致。
    internal const string DefaultAccentHex = "#2F6FE4";

    private static readonly ConcurrentDictionary<string, byte> ReportedMissingTokens = new(StringComparer.Ordinal);

    internal static IBrush SelectionOutlineDark => GetBrush("SelectionOutlineDarkBrush", 0xFF000000);
    internal static IBrush SelectionOutlineLight => GetBrush("SelectionOutlineLightBrush", 0xFFFFFFFF);

    internal static IBrush SwatchForeground(bool isLight) => isLight
        ? GetBrush("SwatchForegroundOnLightBrush", 0xFF1C1F23)
        : GetBrush("SwatchForegroundOnDarkBrush", 0xFFFFFFFF);

    internal static bool TryGetColor(string key, out Color color, ThemeVariant? variant = null)
    {
        switch (FindResource(key, variant))
        {
            case Color resourceColor:
                color = resourceColor;
                return true;
            case ISolidColorBrush brush:
                color = brush.Color;
                return true;
            default:
                color = default;
                return false;
        }
    }

    internal static Color GetColor(string key, uint fallbackArgb) =>
        TryGetColor(key, out var color) ? color : MissingColor(key, fallbackArgb);

    internal static IBrush GetBrush(string key, uint fallbackArgb) => FindResource(key) switch
    {
        IBrush brush => brush,
        Color color => new ImmutableSolidColorBrush(color),
        _ => new ImmutableSolidColorBrush(MissingColor(key, fallbackArgb))
    };

    internal static BoxShadows SelectionHandleShadow =>
        FindResource("SelectionHandleShadow") is BoxShadows shadow
            ? shadow
            : new BoxShadows(new BoxShadow { OffsetY = 1, Blur = 4, Color = Color.FromUInt32(0x66000000) });

    private static object? FindResource(string key, ThemeVariant? variant = null) =>
        Application.Current is { } app && app.CheckAccess() &&
        app.TryGetResource(key, variant ?? app.ActualThemeVariant, out var value)
            ? value
            : null;

    private static Color MissingColor(string key, uint fallbackArgb)
    {
        if (ReportedMissingTokens.TryAdd(key, 0))
        {
            string message = $"无法读取主题颜色令牌“{key}”，使用原色值。";
            if (EditorServices.Diagnostics is not null)
                EditorServices.ReportWarning(nameof(ThemeTokens), message);
            else
                Trace.TraceWarning(message);
        }
        return Color.FromUInt32(fallbackArgb);
    }
}
