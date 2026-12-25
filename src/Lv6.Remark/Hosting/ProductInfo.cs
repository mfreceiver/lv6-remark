using Lv6.Remark.Localization;

namespace Lv6.Remark.Hosting;

internal static class ProductInfo
{
    internal const string Name = "六级截图标注工具";

    /// <summary>用于可执行文件、单实例、配置、日志与轨迹的稳定技术名。</summary>
    internal const string TechnicalName = "lv6-remark";

    /// <summary>程序集版本号（对应 Directory.Build.props 的 Version），如 0.9.0。</summary>
    internal static string Version { get; } = ReadVersion();

    /// <summary>应用名与版本号，用于窗口标题栏末尾，如“六级截图标注工具 v0.9.0”。</summary>
    internal static string NameWithVersion { get; } = $"{Name} v{Version}";

    internal static string WindowTitle(string label) => $"{label} — {NameWithVersion}";

    internal static string SingleImageUsage => string.Format(Strings.Product_SingleImageUsage, TechnicalName + ".exe");

    private static string ReadVersion()
    {
        var version = typeof(ProductInfo).Assembly.GetName().Version;
        return version is not null ? $"{version.Major}.{version.Minor}.{version.Build}" : "0.0.0";
    }
}
