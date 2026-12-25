namespace Lv6.Remark.Core.Annotations;

internal static class AnnotationFontFamilies
{
    internal const string SimHei = "SimHei";
    internal const string SimSun = "SimSun";
    internal const string FangSong = "FangSong";
    internal const string KaiTi = "KaiTi";

    internal static IReadOnlyList<string> Choices { get; } =
        Array.AsReadOnly(new[] { SimHei, SimSun, FangSong, KaiTi });

    internal static string? FindChoice(string? family) =>
        Choices.FirstOrDefault(choice => string.Equals(choice, family, StringComparison.OrdinalIgnoreCase));
}
