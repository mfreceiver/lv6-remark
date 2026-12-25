using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Snapshots;

/// <summary>为界面测试提供确定性的无头渲染取帧工具。</summary>
internal static class SnapshotAssert
{
    internal static void FreezeTransitions(Visual root)
    {
        foreach (var visual in root.GetSelfAndVisualDescendants())
            visual.Transitions = null;
    }

    // 合成器只重绘脏矩形。Skia 对被裁剪边界切过的圆角路径会换一种抗锯齿光栅化方式，同一像素的覆盖率取决于
    // 最后一遍重绘它的脏矩形。取帧因此定义为“同一棵可视树在全新画布上单遍完整绘制”：每条路径都在完整裁剪内
    // 光栅化，结果只取决于当前布局与主题，与之前发生过哪些局部重绘无关。
    //
    // 文字同理：Skia 的字形掩码按（字体、字号、矩阵、颜色）缓存并跨画布共用。取帧画布落笔前清空缓存，
    // 保证每个字形都由这一遍完整绘制首次光栅化，不受合成器之前是否重绘过同一字形的影响。
    internal static SKBitmap CaptureFrame(TopLevel root)
    {
        var dpi = new Vector(96 * root.RenderScaling, 96 * root.RenderScaling);
        using var render = new RenderTargetBitmap(PixelSize.FromSizeWithDpi(root.Bounds.Size, dpi), dpi);
        SKGraphics.PurgeResourceCache();
        render.Render(root);
        using var png = new MemoryStream();
        render.Save(png, PngBitmapEncoderOptions.Default);
        png.Position = 0;
        var bitmap = SKBitmap.Decode(png);
        Assert.NotNull(bitmap);
        return bitmap;
    }

    // 可视树在静止的指针下方变化时（例如重新列目录后生成了新磁贴），悬停状态不会立刻跟随：合成器提交并渲染
    // 这一帧之后才发出 SceneInvalidated，Avalonia 的 PointerOverPreProcessor 在那时重新命中测试。无头平台的渲染
    // 节拍来自按真实时间走的 DispatcherTimer，只靠排空调度队列时它是否走过取决于机器负载。这里改为显式推进：
    // 排空队列 → 强制渲染一帧 → 再排空这一帧触发的后续工作。
    internal static void Settle(TopLevel root)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    // 取“走稳后”的帧：每轮推进一遍上述流程后按 CaptureFrame 取帧，连续两轮逐像素一致才算稳定；
    // 超过轮数上限说明画面仍在变化（例如有未冻结的动画），此时报错而不是返回一张碰巧的帧。
    private const int MaxSettleRounds = 12;

    internal static SKBitmap CaptureStableFrame(TopLevel root)
    {
        SKBitmap? previous = null;
        for (int round = 0; round < MaxSettleRounds; round++)
        {
            Settle(root);
            var frame = CaptureFrame(root);
            if (previous is not null && SamePixels(previous, frame))
            {
                previous.Dispose();
                return frame;
            }

            previous?.Dispose();
            previous = frame;
        }

        previous?.Dispose();
        Assert.Fail($"画面在 {MaxSettleRounds} 轮内没有走稳。");
        return null!;
    }

    private static bool SamePixels(SKBitmap left, SKBitmap right) =>
        left.Width == right.Width && left.Height == right.Height && left.RowBytes == right.RowBytes &&
        left.GetPixelSpan().SequenceEqual(right.GetPixelSpan());
}
