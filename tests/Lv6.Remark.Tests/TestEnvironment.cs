using System.Runtime.CompilerServices;

namespace Lv6.Remark.Tests;

/// <summary>
/// 测试进程级环境固定。Linux 上 fontconfig 的回退字体顺序取决于区域设置：
/// <c>LANG=zh_CN.UTF-8</c> 下全角标点会回退到不同的 CJK 字体，导致同一份快照基线
/// 在不同终端里逐像素比较结果不同。这里在任何 Avalonia/Skia 字体管理器初始化之前
/// 把区域固定为 C，使截图快照在开发机之间可复现（Windows 不受影响）。
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void PinLocaleForDeterministicFontFallback()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Environment.SetEnvironmentVariable("LC_ALL", "C");
        Environment.SetEnvironmentVariable("LANG", "C");
        Environment.SetEnvironmentVariable("LC_CTYPE", "C");
    }
}
