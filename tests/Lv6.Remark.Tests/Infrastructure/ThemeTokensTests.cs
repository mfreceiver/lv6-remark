using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Theming;
using Xunit;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>验证代码能读取应用的颜色资源，并在令牌缺失时回退。</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class ThemeTokensTests
{
    /// <summary>读取随应用样式加载的颜色和画刷资源。</summary>
    [AvaloniaFact]
    public void ReadsColorAndBrushResourcesFromApplicationStyles()
    {
        Assert.True(ThemeTokens.TryGetColor("SelectionHandleFillColor", out var fill));
        Assert.Equal(0xFFFFFFFFu, fill.ToUInt32());
        Assert.Equal(BoxShadows.Parse("0 1 4 0 #66000000"), ThemeTokens.SelectionHandleShadow);

        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(ThemeTokens.SwatchForeground(isLight: true));
        Assert.Equal(0xFF1C1F23u, brush.Color.ToUInt32());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccentTextAndBadgeMeetContrastInBothThemes(bool dark)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Assert.True(ThemeTokens.TryGetColor("AccentColor", out var accent, theme));
        Assert.Equal(Color.Parse(ThemeTokens.DefaultAccentHex), accent);
        foreach (var (foreground, background) in new[]
        {
            ("TextOnAccentBrush", "AccentBrush"),
            ("TextOnAccentBrush", "AccentHoverBrush"),
            ("TextOnAccentBrush", "AccentPressedBrush"),
            ("TextOnAccentBrush", "DangerBrush"),
            ("AccentTextBrush", "SurfaceL4Brush"),
            ("TextTertiaryBrush", "SurfaceL4Brush"),
            ("TextTertiaryBrush", "SurfaceL1Brush"),
            ("FormatFtifForegroundBrush", "FormatFtifBackgroundBrush")
        })
        {
            Assert.True(ThemeTokens.TryGetColor(foreground, out var text, theme));
            Assert.True(ThemeTokens.TryGetColor(background, out var surface, theme));
            double first = Luminance(text);
            double second = Luminance(surface);
            double contrast = (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
            Assert.True(contrast >= 4.5, $"{theme} {foreground} / {background}: {contrast:F2}");
        }

        static double Luminance(Color color) =>
            0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        static double Linear(byte component)
        {
            double value = component / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }

    /// <summary>同一缺失令牌在颜色与画刷查找共用一次诊断。</summary>
    [AvaloniaFact]
    public void ReportsEachMissingTokenOnceAndKeepsCallerFallback()
    {
        string key = $"MissingThemeToken-{Guid.NewGuid():N}";
        var diagnostics = new List<EditorDiagnosticEvent>();
        var diagnosticsScope = DiagnosticsSinkScope.Install(item =>
        {
            if (item.Source == nameof(ThemeTokens))
                diagnostics.Add(item);
        });
        try
        {
            Assert.False(ThemeTokens.TryGetColor(key, out _));
            Assert.Equal(0xFF123456u, ThemeTokens.GetColor(key, 0xFF123456).ToUInt32());
            var brush = Assert.IsAssignableFrom<ISolidColorBrush>(ThemeTokens.GetBrush(key, 0xFFABCDEF));
            Assert.Equal(0xFFABCDEFu, brush.Color.ToUInt32());
            var warning = Assert.Single(diagnostics);
            Assert.Equal(EditorDiagnosticLevel.Warning, warning.Level);
            Assert.Contains(key, warning.Message);
        }
        finally
        {
            diagnosticsScope.Dispose();
        }
    }
}
