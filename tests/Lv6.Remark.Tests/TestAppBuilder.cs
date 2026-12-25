using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Lv6.Remark.Hosting;

[assembly: AvaloniaTestApplication(typeof(Lv6.Remark.Tests.TestAppBuilder))]

namespace Lv6.Remark.Tests;

/// <summary>使用编辑器的真实主题、样式和 Skia 光栅后端运行无窗体测试。</summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<AvaloniaApp>()
        .UseSkia()
        // 与正式应用一样注册内嵌 Inter，供缺少 Windows 字体的 Linux 测试环境回退。
        .WithInterFont()
        // 测试环境的默认字体固定为内嵌 Inter：Linux 上 fontconfig 的默认字体可能是只含常规字重的 .ttc，
        // 粗体回退会抛 Could not create glyphTypeface；标注字体 SimHei/微软雅黑 在 Windows 实机上才存在。
        .With(new FontManagerOptions
        {
            DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
            FontFallbacks = new[] { new FontFallback { FontFamily = "avares://Avalonia.Fonts.Inter/Assets#Inter" } },
        })
        .UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = false,
            // 与 Skia 在目标平台的本机布局一致，避免每次输入触发的合成帧再交换红蓝通道。
            FrameBufferFormat = Avalonia.Platform.PixelFormat.Bgra8888,
        });
}
