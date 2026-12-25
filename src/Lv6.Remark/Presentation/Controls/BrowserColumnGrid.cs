using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Lv6.Remark.Presentation.Controls;

// 浏览窗两级列网格的无边距、拉伸列。Grid 负责测量、分隔条和星号分配。
// 跨列、修改拉伸或像素对齐设置、增加外边距或非常规宽度约束时，须重审此排列规则。
// 只在列边界对齐一次，避免 ArrangeCore 对槽宽再次向上取整并把受限内容居中。
internal static class BrowserColumnLayout
{
    public static Rect Slot(Control child, Rect slot)
    {
        double width = Math.Min(slot.Width, child.MaxWidth);
        if (!child.UseLayoutRounding)
            return slot.WithWidth(width);

        double scale = LayoutHelper.GetLayoutScale(child);
        double Pixels(double dip) => Math.Round(dip * scale);

        // 固定列达到上限时 Grid 可能留下半像素。先对齐前面的列，再加分隔条，
        // 否则奇数像素分隔条两侧按偶数舍入，会让末列和分隔条重叠。
        if (child.Parent is BrowserBodyGrid grid && Grid.GetColumn(child) == grid.ColumnDefinitions.Count - 1)
        {
            double start = 0;
            for (int i = 0; i < grid.ColumnDefinitions.Count - 1; i++)
                start += Pixels(grid.ColumnDefinitions[i].ActualWidth);
            // 末列直接用父级本轮剩余像素，不能再单独舍入槽宽。
            double remaining = Pixels(grid.ArrangingWidth) - start;
            // 分隔条变宽后目录可能尚未收窄。保留列下限，否则下一轮 Grid
            // 复用相同的排列槽时，文件区会停留在过渡中的过小宽度。
            double minimum = Pixels(grid.ColumnDefinitions[^1].MinWidth);
            return new Rect(start / scale, slot.Y, Math.Max(minimum, remaining) / scale, slot.Height);
        }
        return new Rect(0, slot.Y, Pixels(width) / scale, slot.Height);
    }

    // 固定长度像素对齐：先算 dip * scale - 0.5 并在距整数 8 ULP 内归一，再向上取整，使精确半像素
    // （含浮点换算微差，如 13/8、21/20、25/24、27/20）统一让给相邻的星号列；行/列下限仍由 Grid 与代码优先保证。
    public static double AlignWidth(double dip, double scale) => Math.Ceiling(Normalize(dip * scale - 0.5));

    // 向上取整到物理像素：与旧 Auto 列对固定宽度的测量口径一致（设置栏 252 在 106/96 下占 279 像素）。
    public static double CeilWidth(double dip, double scale) => Math.Ceiling(Normalize(dip * scale));

    // 只消除整点附近由换算产生的浮点误差（距整数 8 ULP 内归一），口径与 LayoutUnits.Normalize 一致。
    public static double Normalize(double value)
    {
        double nearest = Math.Round(value);
        return Math.Abs(value - nearest) <= 8 * (Math.BitIncrement(value) - value) ? nearest : value;
    }
}

internal class BrowserBodyGrid : Grid
{
    // 安排子项时 Bounds 仍可能是上一轮的值。
    internal double ArrangingWidth { get; private set; }

    protected override Size ArrangeOverride(Size finalSize)
    {
        ArrangingWidth = finalSize.Width;
        return base.ArrangeOverride(finalSize);
    }
}

internal sealed class BrowserColumnGrid : BrowserBodyGrid
{
    protected override void ArrangeCore(Rect finalRect)
    {
        if (!IsVisible)
            return;

        var slot = BrowserColumnLayout.Slot(this, finalRect);
        ArrangeOverride(slot.Size);
        Bounds = slot;
    }
}

internal sealed class BrowserColumnBorder : Border
{
    protected override void ArrangeCore(Rect finalRect)
    {
        if (!IsVisible)
            return;

        var slot = BrowserColumnLayout.Slot(this, finalRect);
        ArrangeOverride(slot.Size);
        Bounds = slot;
    }
}

internal sealed class BrowserFileColumn : DockPanel
{
    protected override void ArrangeCore(Rect finalRect)
    {
        if (!IsVisible)
            return;

        var slot = BrowserColumnLayout.Slot(this, finalRect);
        ArrangeOverride(slot.Size);
        Bounds = slot;
    }
}

// 设置列：向上取整到物理像素的绝对列（口径与旧 Auto 列测量固定宽一致）。只承接浏览窗单向投影后的列声明
// （RequestedWidth 仅由 Project 记录），关闭时为 0；换屏时按原值重算。
internal sealed class BrowserSettingsColumn : ColumnDefinition
{
    private double _scale;
    private double _requested;

    static BrowserSettingsColumn()
    {
        WidthProperty.OverrideMetadata<BrowserSettingsColumn>(new StyledPropertyMetadata<GridLength>(
            defaultValue: new GridLength(0, GridUnitType.Pixel),
            coerce: (owner, width) => ((BrowserSettingsColumn)owner).Align(width)));
    }

    // RequestedWidth 记录逻辑请求的设置栏宽（DIP），关闭时为 0；列本身承接像素对齐后的宽。
    internal double RequestedWidth => _requested;

    internal void Project(double width)
    {
        var length = new GridLength(width, GridUnitType.Pixel);
        if (_requested == width && GetBaseValue(WidthProperty) is { HasValue: true, Value: var current } && current == length)
            return;

        _requested = width;
        Width = length;
    }

    internal void SetScale(double scale)
    {
        if (_scale == scale)
            return;
        _scale = scale;
        CoerceValue(WidthProperty);
    }

    private GridLength Align(GridLength width)
    {
        if (_scale <= 0 || !width.IsAbsolute || width.Value <= 0)
            return width;

        double pixels = BrowserColumnLayout.CeilWidth(width.Value, _scale);
        return new GridLength(pixels <= 0 ? 0 : pixels / _scale);
    }
}

// Grid 分配星号余量前先对齐固定预览高：先算 height * scale - 0.5 并在距整数 8 ULP 内归一，
// 再向上取整，使精确半像素（含浮点换算微差，如 13/8、21/20、25/24、27/20）统一让给目录树；
// 行下限（MinHeight）仍由 Grid 与代码优先保证。
// 本行只承接浏览窗单向投影后的行声明 L（RequestedHeight 仅由 Project 记录，Align 不带登记副作用），
// 换屏时按原值重算；收起与只留标题时的零高不变。
internal sealed class BrowserPreviewRow : RowDefinition
{
    private double _scale;
    private GridLength _requested = GridLength.Star;

    static BrowserPreviewRow()
    {
        HeightProperty.OverrideMetadata<BrowserPreviewRow>(new StyledPropertyMetadata<GridLength>(
            defaultValue: GridLength.Star,
            coerce: (owner, height) => ((BrowserPreviewRow)owner).Align(height)));
    }

    // RequestedHeight 记录整块预览的请求高（标题 32 + 内容），与保存值同口径；行本身只承接扣掉标题后的内容高。
    internal GridLength RequestedHeight => _requested;

    internal void Project(GridLength total, double title)
    {
        var height = total.IsAbsolute ? new GridLength(Math.Max(0, total.Value - title)) : total;
        if (_requested == total && GetBaseValue(HeightProperty) is { HasValue: true, Value: var current } && current == height)
            return;

        _requested = total;
        Height = height;
    }

    internal void SetScale(double scale)
    {
        if (_scale == scale)
            return;
        _scale = scale;
        CoerceValue(HeightProperty);
    }

    private GridLength Align(GridLength height)
    {
        if (_scale <= 0 || !height.IsAbsolute || height.Value <= 0)
            return height;

        double pixels = BrowserColumnLayout.AlignWidth(height.Value, _scale);
        return new GridLength(pixels <= 0 ? 0 : pixels / _scale);
    }
}
