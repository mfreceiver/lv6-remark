namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>
/// 等「图像解码完成」的护栏上限：基础时长与各测试类通用的等待上限相同，再按待解码的像素数留余量。
/// 到达上限时若仍未满足加载完成条件，就取消测试等待；上限独立于行为断言。
/// </summary>
/// <remarks>
/// 按带覆盖率的全量运行留余量（D137、D176）。SingleHit 下 3200×2400 布局用例最大约 0.85 秒，
/// 12000×8000 加载用例约 3.31 秒。按整项用时估算，包含窗口与样图开销。
/// 新增等待多百万像素解码的用例时用这里取上限，不要写死基础时长。
/// </remarks>
internal static class ImageLoadBudget
{
    private const double BaseSeconds = 5;

    /// <summary>每百万像素追加的余量，取带覆盖率实测耗时的 1.5 倍以上。</summary>
    private const double SecondsPerMegapixel = 0.25;

    public static TimeSpan ForPixels(long pixels) =>
        TimeSpan.FromSeconds(BaseSeconds + Math.Max(pixels, 0) / 1_000_000d * SecondsPerMegapixel);
}
