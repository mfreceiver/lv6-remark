using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>原生文件图标位图的 alpha 判定与预乘。</summary>
public sealed class NativeFileIconPixelTests
{
    [Fact]
    public void AnAllZeroAlphaChannelMeansALegacyMaskIcon()
    {
        // 旧式图标虽然也是 32 位，但 alpha 全为 0，透明度来自 AND/XOR 遮罩，像素颜色不能直接使用。
        Assert.False(NativeFileIcons.HasAlpha(new byte[] { 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 255, 0 }));
        Assert.False(NativeFileIcons.HasAlpha([]));

        // 只要有一个非零的 alpha 字节，系统就按带 alpha 的图标绘制。
        Assert.True(NativeFileIcons.HasAlpha(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }));
        Assert.True(NativeFileIcons.HasAlpha(new byte[] { 10, 20, 30, 128, 40, 50, 60, 255 }));
    }

    [Fact]
    public void ColorsArePremultipliedAndRoundedWhileAlphaStays()
    {
        var pixels = new byte[] { 200, 100, 50, 128, 200, 100, 50, 255, 200, 100, 50, 0, 255, 255, 255, 1 };
        NativeFileIcons.Premultiply(pixels);
        Assert.Equal(new byte[] { 100, 50, 25, 128, 200, 100, 50, 255, 0, 0, 0, 0, 1, 1, 1, 1 }, pixels);
    }

    [Fact]
    public void APremultipliedBitmapIsOpaqueWhereAlphaIsFull()
    {
        // 资源管理器给的完全不透明的像素不应被改动（四舍五入不能让 255 变成 254）。
        var pixels = new byte[] { 1, 254, 127, 255 };
        NativeFileIcons.Premultiply(pixels);
        Assert.Equal(new byte[] { 1, 254, 127, 255 }, pixels);
    }
}
