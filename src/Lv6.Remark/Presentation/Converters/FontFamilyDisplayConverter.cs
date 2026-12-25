using Avalonia.Data.Converters;
using Avalonia.Media;
using System.Collections.Concurrent;
using System.Globalization;

namespace Lv6.Remark.Presentation.Converters;

/// <summary>显示字体的简体中文名称，保留绑定使用的不变字体名称。</summary>
public sealed class FontFamilyDisplayConverter : IValueConverter
{
    internal static readonly CultureInfo ChineseCulture = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly CultureInfo[] ChineseCultures = [ChineseCulture, CultureInfo.GetCultureInfo("zh-Hans")];
    private static readonly ConcurrentDictionary<string, string> DisplayNames = new(StringComparer.Ordinal);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string family ? GetDisplayName(family) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static string GetDisplayName(string family) => DisplayNames.GetOrAdd(family, ResolveDisplayName);

    private static string ResolveDisplayName(string family)
    {
        if (FontManager.Current.TryGetGlyphTypeface(new Typeface(family), out var typeface) &&
            (MatchesFamily(typeface.FamilyName) || MatchesFamily(typeface.TypographicFamilyName) ||
             typeface.FamilyNames.Values.Any(MatchesFamily)))
        {
            return GetDisplayName(family, typeface.FamilyNames);
        }

        return family;

        bool MatchesFamily(string? name) => string.Equals(name, family, StringComparison.OrdinalIgnoreCase);
    }

    internal static string GetDisplayName(string family, IReadOnlyDictionary<CultureInfo, string> familyNames)
    {
        foreach (var culture in ChineseCultures)
        {
            if (familyNames.TryGetValue(culture, out var localizedName) && !string.IsNullOrWhiteSpace(localizedName))
                return localizedName;
        }

        return family;
    }
}
