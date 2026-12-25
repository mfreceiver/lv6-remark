using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Theming;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// D119 扁平虚拟化目录树的行列表与行外观。行列表是数据树的可见展开（一维、深度优先），
/// 行的缩进、展开器、图标、提示与自动化名按数据节点决定，并与容器模型时代逐项相同；回收复用的行也一样。
/// </summary>
public sealed class DirectoryTreeRowTests
{
    /// <summary>Fluent 主题给 <see cref="TreeViewItem"/> 的每级缩进与展开器边长（TreeViewItemIndent、TreeViewItemExpandCollapseChevronSize）。</summary>
    private const double Indent = 16;
    private const double ChevronSize = 12;

    /// <summary>
    /// 容器模型时代各深度行的落点（与旧实现逐项对照，记录在目录树虚拟化改造说明中）：
    /// 行高 28；展开器、表头、文字分别从 x = 13、37、57 起，每深一级各右移 16。
    /// </summary>
    private const double RowHeight = 28, ChevronX = 13, HeaderX = 37, IconAndGap = 20;

    /// <summary>无头平台的缩放为 1，布局坐标是精确的；留一点余量只为排除浮点舍入。</summary>
    private const double LayoutTolerance = 0.01;

    [AvaloniaFact]
    public async Task RowListAlwaysEqualsTheVisibleExpansionOfTheDataTree()
    {
        using var scene = new NavigationTests.TreeScene();
        Directory.CreateDirectory(scene.PathTo("b000", "c000", "d000"));
        Directory.CreateDirectory(scene.PathTo("b001"));
        Directory.CreateDirectory(scene.PathTo("b002", "c020"));
        await scene.LocateAsync(scene.PathTo("b000", "c000", "d000"));
        var computer = scene.Drive.Parent!;
        var drive = scene.Drive;
        var b000 = ChildNode(drive, "b000");
        var c000 = ChildNode(b000, "c000");
        var d000 = ChildNode(c000, "d000");
        var b001 = ChildNode(drive, "b001");
        var b002 = ChildNode(drive, "b002");

        // 定位把沿途的节点逐级展开：计算机、驱动器、b000、c000 各占一行，d000 之后是同级的 b001、b002。
        AssertRows(scene, computer, drive, b000, c000, d000, b001, b002);

        // 折叠只收起这个子树的行，节点自己的行留着；再展开原样放回（子节点已经加载，不再经过占位行）。
        b000.IsExpanded = false;
        AssertRows(scene, computer, drive, b000, b001, b002);
        b000.IsExpanded = true;
        AssertRows(scene, computer, drive, b000, c000, d000, b001, b002);

        // 没加载过的节点一展开，它的行后面先排一条「加载中」占位行；加载完发现没有子目录时自动折叠，占位行撤走。
        // 读取先攥住：不攥的话读取可能在看占位行之前就完成。
        using (NavigationTests.HoldChildLoad(b001))
        {
            b001.IsExpanded = true;
            var placeholder = Assert.IsType<DirectoryTreePlaceholder>(scene.Tree.Items[6]);
            Assert.Same(b001, placeholder.Owner);
        }
        await b001.LoadChildrenAsync();
        await NavigationTests.SettleAsync(scene.Tree);
        Assert.False(b001.IsExpanded);
        AssertRows(scene, computer, drive, b000, c000, d000, b001, b002);
    }

    [AvaloniaFact]
    public async Task PlaceholderRowSitsOneLevelBelowItsNodeAndLeavesNoTraceAfterLoading()
    {
        using var scene = new NavigationTests.TreeScene();
        Directory.CreateDirectory(scene.PathTo("b000", "c000"));
        Directory.CreateDirectory(scene.PathTo("b001"));
        await scene.LocateAsync(scene.PathTo("b001"));
        var b000 = ChildNode(scene.Drive, "b000");

        // b000 还没加载过：一展开，它的行后面先出现「加载中」占位行，占位行与它将来的子目录同一深度。
        // 读取攥在手里，占位行在释放之前一直存在，同步走一轮布局去看它。
        DirectoryTreePlaceholder placeholder;
        using (NavigationTests.HoldChildLoad(b000))
        {
            b000.IsExpanded = true;
            scene.Window.UpdateLayout();
            placeholder = Assert.IsType<DirectoryTreePlaceholder>(scene.Tree.Items[3]);
            Assert.Same(b000, placeholder.Owner);
            var placeholderRow = RealizedRow(scene.Tree, placeholder);
            AssertRowLayout(await RealizedRowAsync(scene.Tree, b000), 2, expanded: true, chevron: true);
            AssertRowLayout(placeholderRow, 3, expanded: false, chevron: false);
            Assert.False(placeholderRow.Focusable);
            Assert.False(placeholderRow.IsEnabled);
            Assert.Equal(placeholder.Text, HeaderText(placeholderRow));
            Assert.Null(AutomationProperties.GetName(placeholderRow));
        }

        // 加载完成：占位行让位给真实的子目录，列表里不再有任何占位行，新行是可交互的普通目录行。
        await b000.LoadChildrenAsync();
        await NavigationTests.SettleAsync(scene.Tree);
        var c000 = ChildNode(b000, "c000");
        AssertRows(scene, scene.Drive.Parent!, scene.Drive, b000, c000, ChildNode(scene.Drive, "b001"));
        Assert.Null(scene.Tree.ContainerOf(placeholder));
        var c000Row = await RealizedRowAsync(scene.Tree, c000);
        AssertRowLayout(c000Row, 3, expanded: false, chevron: true);
        Assert.True(c000Row.Focusable);
        Assert.True(c000Row.IsEnabled);
        Assert.Equal(c000.Name, DirectoryHeaderText(c000Row));
    }

    [AvaloniaFact]
    public async Task RowsAreIndentedOneLevelPerDepthLikeTheContainerModel()
    {
        using var scene = new NavigationTests.TreeScene();
        ScrollViewer.SetHorizontalScrollBarVisibility(scene.Tree, ScrollBarVisibility.Auto);
        Directory.CreateDirectory(scene.PathTo("b000", "c000", "d000"));
        Directory.CreateDirectory(scene.PathTo("b000", "c000", "c001"));
        Directory.CreateDirectory(scene.PathTo("b001"));
        await scene.LocateAsync(scene.PathTo("b000", "c000", "d000"));
        var computer = scene.Drive.Parent!;
        var drive = scene.Drive;
        var b000 = ChildNode(drive, "b000");
        var c000 = ChildNode(b000, "c000");
        var d000 = ChildNode(c000, "d000");
        var c001 = ChildNode(c000, "c001");
        var b001 = ChildNode(drive, "b001");

        // 定位沿途展开到 c000：展开器朝上；目标 d000（已加载、没有子目录）与还没加载过的 c001、b001 没有子项：展开器隐藏、位置保留。
        AssertRows(scene, computer, drive, b000, c000, c001, d000, b001);
        AssertDirectoryRow(scene, computer, 0, expanded: true, "Icon_Computer", toolTip: computer.Name);
        AssertDirectoryRow(scene, drive, 1, expanded: true, "Icon_Drive", toolTip: drive.Name);
        AssertDirectoryRow(scene, b000, 2, expanded: true, "Icon_Folder", toolTip: b000.DirectoryPath);
        AssertDirectoryRow(scene, c000, 3, expanded: true, "Icon_Folder", toolTip: c000.DirectoryPath);
        AssertDirectoryRow(scene, d000, 4, expanded: false, "Icon_Folder", toolTip: d000.DirectoryPath);
        AssertDirectoryRow(scene, c001, 4, expanded: false, "Icon_Folder", toolTip: c001.DirectoryPath);
        AssertDirectoryRow(scene, b001, 2, expanded: false, "Icon_Folder", toolTip: b001.DirectoryPath);

        // 最深一层还没加载过的节点（c001，深度 4）一展开，「加载中」占位行再深一级。读取攥住再看占位行。
        using (NavigationTests.HoldChildLoad(c001))
        {
            c001.IsExpanded = true;
            scene.Window.UpdateLayout();
            var placeholderRow = RealizedRow(scene.Tree, LoadingPlaceholder(c001));
            AssertRowLayout(placeholderRow, 5, expanded: false, chevron: false);
        }

        // c001 加载后发现没有子目录：自动折叠，占位行撤走，展开器隐藏，但表头仍与同深度的行对齐。
        await c001.LoadChildrenAsync();
        await NavigationTests.SettleAsync(scene.Tree);
        Assert.Empty(c001.Children);
        Assert.False(c001.IsExpanded);
        AssertRows(scene, computer, drive, b000, c000, c001, d000, b001);
        var leafRow = await RealizedRowAsync(scene.Tree, c001);
        AssertRowLayout(leafRow, 4, expanded: false, chevron: false);
        Assert.Equal(c001.Name, DirectoryHeaderText(leafRow));
    }

    [AvaloniaFact]
    public async Task RecycledRowsShowTheLayoutOfTheirNewNode()
    {
        using var scene = new NavigationTests.TreeScene();
        ScrollViewer.SetHorizontalScrollBarVisibility(scene.Tree, ScrollBarVisibility.Auto);
        scene.MakeSiblings(40);
        Directory.CreateDirectory(scene.PathTo("b005", "c050"));
        Directory.CreateDirectory(scene.PathTo("b010", "c100"));
        await scene.LocateAsync(scene.PathTo("b005", "c050"));
        var drive = scene.Drive;

        // 滚到底再滚回顶：视口里的行容器全部经过回收复用，外观必须跟着新的数据节点走。
        scene.Scroll.Offset = new Vector(0, scene.Scroll.Extent.Height);
        await NavigationTests.SettleAsync(scene.Tree);
        var scrolled = NavigationTests.VisibleRows(scene).ToList();
        Assert.True(scrolled.Count >= 2);
        foreach (var row in scrolled)
        {
            var node = Assert.IsType<DirectoryTreeItem>(scene.Tree.ItemOf(row));
            AssertRowLayout(row, 2, expanded: false, chevron: true);
            Assert.Equal(node.Name, DirectoryHeaderText(row));
        }

        scene.Scroll.Offset = default;
        await NavigationTests.SettleAsync(scene.Tree);
        AssertDirectoryRow(scene, drive.Parent!, 0, expanded: true, "Icon_Computer", toolTip: drive.Parent!.Name);
        AssertDirectoryRow(scene, drive, 1, expanded: true, "Icon_Drive", toolTip: drive.Name);
        AssertDirectoryRow(scene, ChildNode(drive, "b000"), 2, expanded: false, "Icon_Folder",
            toolTip: ChildNode(drive, "b000").DirectoryPath);

        // 没加载过的节点展开加载后，它的子目录行是从「加载中」占位行的容器回收来的（定位流程里每个节点都走这条路）。
        // 读取攥住再看占位行，否则读取可能抢先完成。
        var b010 = ChildNode(drive, "b010");
        scene.Tree.ScrollIntoView(b010);
        scene.Window.UpdateLayout();
        using (NavigationTests.HoldChildLoad(b010))
        {
            b010.IsExpanded = true;
            scene.Tree.ScrollIntoView(LoadingPlaceholder(b010));
            scene.Window.UpdateLayout();
            var placeholder = LoadingPlaceholder(b010);
            var placeholderRow = RealizedRow(scene.Tree, placeholder);
            Assert.Same(placeholder, scene.Tree.ItemOf(placeholderRow));
            AssertRowLayout(placeholderRow, 3, expanded: false, chevron: false);
        }
        await b010.LoadChildrenAsync();
        await NavigationTests.SettleAsync(scene.Tree);
        var c100 = ChildNode(b010, "c100");
        AssertDirectoryRow(scene, b010, 2, expanded: true, "Icon_Folder", toolTip: b010.DirectoryPath);
        AssertDirectoryRow(scene, c100, 3, expanded: false, "Icon_Folder", toolTip: c100.DirectoryPath);
    }

    /// <summary>
    /// 行离开行列表不等于取消选中：折叠祖先只是把行收起来，选中（单选的 <see cref="TreeView.SelectedItem"/>、
    /// 多选的 <see cref="TreeView.SelectedItems"/> 与顺序）原样保留，行回到列表时重新标成选中；
    /// 节点随数据一起离开树（连同它收起的子树被删掉）才退出选中。容器模型的树不挪动容器，选中天然不变。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(SelectionMode.Single)]
    [InlineData(SelectionMode.Multiple)]
    public async Task RowsLeavingTheListKeepTheSelectionUntilTheirNodeLeavesTheTree(SelectionMode mode)
    {
        using var scene = new NavigationTests.TreeScene();
        Directory.CreateDirectory(scene.PathTo("b000", "c000", "d000"));
        Directory.CreateDirectory(scene.PathTo("b001"));
        Directory.CreateDirectory(scene.PathTo("b002", "c020"));
        scene.Tree.SelectionMode = mode;
        var far = await scene.LocateAsync(scene.PathTo("b000", "c000", "d000"));
        var computer = scene.Drive.Parent!;
        var drive = scene.Drive;
        var b000 = ChildNode(drive, "b000");
        var c000 = ChildNode(b000, "c000");
        var b001 = ChildNode(drive, "b001");
        var b002 = ChildNode(drive, "b002");
        // b002 收着的时候先加载它的子目录（不改变行列表），后面展开时不再经过占位行。
        await b002.LoadChildrenAsync();
        var other = ChildNode(b002, "c020");
        var tree = scene.Tree;
        DirectoryTreeItem[] expected = [far];
        if (mode == SelectionMode.Multiple)
        {
            tree.SelectedItems.Add(b002);
            expected = [far, b002];
        }

        // 折叠祖先：选中的行被收起，选中留在原节点上，顺序不变。
        b000.IsExpanded = false;
        AssertSelection(tree, mode, expected);
        b000.IsExpanded = true;
        await NavigationTests.SettleAsync(tree);
        AssertSelection(tree, mode, expected);
        Assert.True(RealizedRow(tree, far).IsSelected, "回到列表的行应重新标成选中");
        Assert.Equal(mode == SelectionMode.Multiple, RealizedRow(tree, b002).IsSelected);
        Assert.False(RealizedRow(tree, c000).IsSelected);

        // 连计算机这一层都折叠，再展开：选中仍然不变，行回来后照样标成选中。
        computer.IsExpanded = false;
        AssertSelection(tree, mode, expected);
        computer.IsExpanded = true;
        await NavigationTests.SettleAsync(tree);
        AssertSelection(tree, mode, expected);
        Assert.True(RealizedRow(tree, far).IsSelected);
        Assert.Equal(mode == SelectionMode.Multiple, RealizedRow(tree, b002).IsSelected);
        AssertRows(scene, computer, drive, b000, c000, far, b001, b002);

        // 选中项收起期间，带着它的子树一起从数据里删掉：它离开树，退出选中，不留下悬空的选中项。
        b000.IsExpanded = false;
        b000.Children.Remove(c000);
        b000.IsExpanded = true;
        await NavigationTests.SettleAsync(tree);
        AssertRows(scene, computer, drive, b000, b001, b002);
        expected = mode == SelectionMode.Multiple ? [b002] : [];
        AssertSelection(tree, mode, expected);

        // 多选里另一个选中项的子目录没被选中：展开它、再把它自己删掉，选中随之清空。
        if (mode == SelectionMode.Multiple)
        {
            b002.IsExpanded = true;
            await NavigationTests.SettleAsync(tree);
            AssertSelection(tree, mode, expected);
            Assert.False(RealizedRow(tree, other).IsSelected);
            drive.Children.Remove(b002);
            await NavigationTests.SettleAsync(tree);
            AssertRows(scene, computer, drive, b000, b001);
            AssertSelection(tree, mode, []);
        }
    }

    /// <summary>
    /// 全选快捷键（Ctrl+A）与 Avalonia <see cref="TreeView"/> 的基类一致：只在多选模式下生效，选中行列表里的每一行
    /// （不展开节点）；单选模式下这个按键不归目录树处理，选中不变。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(SelectionMode.Single)]
    [InlineData(SelectionMode.Multiple)]
    public async Task SelectAllShortcutSelectsEveryRowOnlyInMultipleMode(SelectionMode mode)
    {
        using var scene = new NavigationTests.TreeScene();
        Directory.CreateDirectory(scene.PathTo("b000", "c000", "d000"));
        Directory.CreateDirectory(scene.PathTo("b001"));
        Directory.CreateDirectory(scene.PathTo("b002", "c020"));
        scene.Tree.SelectionMode = mode;
        var far = await scene.LocateAsync(scene.PathTo("b000", "c000", "d000"));
        var tree = scene.Tree;
        var computer = scene.Drive.Parent!;
        var drive = scene.Drive;
        var b000 = ChildNode(drive, "b000");
        var c000 = ChildNode(b000, "c000");
        var b001 = ChildNode(drive, "b001");
        var b002 = ChildNode(drive, "b002");
        var row = await RealizedRowAsync(tree, far);
        Assert.True(row.Focus());

        var selectAll = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A, KeyModifiers = KeyModifiers.Control };
        row.RaiseEvent(selectAll);

        Assert.Equal(mode == SelectionMode.Multiple, selectAll.Handled);
        if (mode == SelectionMode.Multiple)
        {
            // 基类的全选只保证集合相等、不保证顺序：行列表里的每一行恰好各选一次。
            var rows = tree.Items.Cast<object?>().ToArray();
            var selected = tree.SelectedItems.Cast<object?>().ToArray();
            Assert.Equal(rows.Length, selected.Length);
            Assert.All(rows, row => Assert.Equal(1, selected.Count(item => ReferenceEquals(item, row))));
        }
        else
        {
            Assert.Equal([far], tree.SelectedItems.Cast<object?>().ToArray());
        }
        DirectoryTreeItem[] marked = mode == SelectionMode.Multiple ? [computer, drive, b000, c000, far, b001, b002] : [far];
        foreach (var node in marked)
            Assert.True(RealizedRow(tree, node).IsSelected, $"「{node.Name}」的行应是选中");
        Assert.Same(far, tree.SelectedItem);
    }

    /// <summary>选中集合逐项（含顺序）等于预期；单选时 <see cref="TreeView.SelectedItem"/> 就是它唯一的一项。</summary>
    private static void AssertSelection(DirectoryTree tree, SelectionMode mode, params DirectoryTreeItem[] expected)
    {
        Assert.True(expected.SequenceEqual(tree.SelectedItems.Cast<object?>()),
            $"选中应为 [{string.Join(", ", expected.Select(node => node.Name))}]，实际是 [{string.Join(", ", tree.SelectedItems.Cast<object?>().Select(Describe))}]");
        if (mode == SelectionMode.Single)
            Assert.Same(expected.FirstOrDefault(), tree.SelectedItem);
        else if (expected.Length == 0)
            Assert.Null(tree.SelectedItem);
        else
            Assert.Contains(tree.SelectedItem, expected);
    }

    /// <summary>节点当前的「加载中」占位行数据（没加载过的节点，或者刚展开还没加载完的节点）。</summary>
    private static DirectoryTreePlaceholder LoadingPlaceholder(DirectoryTreeItem node) =>
        Assert.Single(node.Children.OfType<DirectoryTreePlaceholder>());

    private static DirectoryTreeItem ChildNode(DirectoryTreeItem parent, string name) =>
        Assert.Single(parent.Children.OfType<DirectoryTreeItem>(), node => node.Name == name);

    /// <summary>树的行列表逐项（按引用）等于给定的数据项。</summary>
    private static void AssertRows(NavigationTests.TreeScene scene, params object?[] expected)
    {
        var actual = scene.Tree.Items.Cast<object?>().ToArray();
        Assert.True(expected.SequenceEqual(actual),
            $"行列表应为 [{string.Join(", ", expected.Select(Describe))}]，实际是 [{string.Join(", ", actual.Select(Describe))}]");
    }

    private static string Describe(object? item) => item switch
    {
        DirectoryTreeItem node => node.Name,
        DirectoryTreePlaceholder placeholder => $"「{placeholder.Text}」",
        null => "null",
        _ => item.ToString() ?? item.GetType().Name,
    };

    /// <summary>
    /// 目录行的整套外观：布局（缩进、展开器）、图标、名称与截断、提示、自动化名。
    /// </summary>
    private static void AssertDirectoryRow(NavigationTests.TreeScene scene, DirectoryTreeItem node, int depth, bool expanded,
        string iconKey, string? toolTip)
    {
        var row = scene.Tree.ContainerOf(node);
        Assert.True(row is not null, $"节点 {node.Name} 的行应当已经实现");
        var itemView = Assert.IsType<TreeViewItem>(row);
        AssertRowLayout(itemView, depth, expanded, chevron: node.Children.Count > 0);
        var header = Assert.IsType<Grid>(NavigationTests.HeaderVisual(itemView));
        Assert.Same(EditorIcons.GetGeometry(iconKey), Assert.IsType<AppIcon>(header.Children[0]).Data);
        var text = Assert.IsType<TextBlock>(header.Children[1]);
        Assert.Equal(node.Name, text.Text);
        Assert.Equal(TextTrimming.None, text.TextTrimming);
        Assert.True(text.Bounds.Width >= text.TextLayout.Width);
        Assert.Equal(toolTip, ToolTip.GetTip(header));
        Assert.Equal(node.Name, AutomationProperties.GetName(itemView));
    }

    /// <summary>等到数据项的行容器出现为止（与 <see cref="NavigationTests.RealizedRowAsync"/> 相同，也适用于占位行）。</summary>
    private static async Task<TreeViewItem> RealizedRowAsync(DirectoryTree tree, object item)
    {
        for (int attempt = 0; attempt < 20 && tree.ContainerOf(item) is null; attempt++)
            await NavigationTests.SettleAsync(tree);
        return RealizedRow(tree, item);
    }

    /// <summary>同步走一轮布局后取数据项当前已实现的行容器（占位行在后台加载完成前只存在于这一轮里）。</summary>
    private static TreeViewItem RealizedRow(DirectoryTree tree, object item) =>
        Assert.IsType<TreeViewItem>(tree.ContainerOf(item));

    /// <summary>
    /// 行的布局与容器模型时代相同：行高 28，表头缩进 = 深度 × 16，展开器、表头、文字分别在 x = 13、37、57 加上同样的缩进；
    /// 有子项的行显示展开器且箭头朝向与展开状态一致，没有子项的行隐藏展开器但保留它的位置。
    /// </summary>
    private static void AssertRowLayout(TreeViewItem row, int depth, bool expanded, bool chevron)
    {
        var header = Part<Panel>(row, "PART_Header");
        var presenter = Part<ContentPresenter>(row, "PART_HeaderPresenter");
        var expander = Part<ToggleButton>(row, "PART_ExpandCollapseChevron");
        var headerVisual = NavigationTests.HeaderVisual(row);
        string? caption = headerVisual is Grid grid ? Assert.IsType<TextBlock>(grid.Children[1]).Text : Assert.IsType<TextBlock>(headerVisual).Text;
        string detail = $"深度 {depth} 的行「{caption}」";

        Assert.True(Math.Abs(RowHeight - row.Bounds.Height) <= LayoutTolerance, $"{detail}：行高 {row.Bounds.Height}");
        Assert.True(Math.Abs(Indent * depth - header.Margin.Left) <= LayoutTolerance, $"{detail}：表头缩进 {header.Margin.Left}");
        Assert.True(Math.Abs(HeaderX + Indent * depth - X(presenter, row)) <= LayoutTolerance, $"{detail}：表头位置 {X(presenter, row)}");
        // 目录行的表头是「图标 + 6 间距 + 文字」的 Grid，文字在表头后面 20；占位行的表头就是文字本身。
        var text = presenter.GetVisualDescendants().OfType<TextBlock>().First();
        double expectedTextX = X(presenter, row) + (headerVisual is Grid ? IconAndGap : 0);
        Assert.True(Math.Abs(expectedTextX - X(text, row)) <= LayoutTolerance, $"{detail}：文字位置 {X(text, row)}");
        Assert.True(Math.Abs(ChevronX + Indent * depth - X(expander, row)) <= LayoutTolerance, $"{detail}：展开器位置 {X(expander, row)}");
        // 隐藏的展开器不参与布局（Bounds 是陈旧值），只对可见的展开器量尺寸。
        Assert.True(chevron == expander.IsVisible, $"{detail}：展开器可见 {expander.IsVisible}");
        if (chevron)
            Assert.True(Math.Abs(ChevronSize - expander.Bounds.Width) <= LayoutTolerance && Math.Abs(ChevronSize - expander.Bounds.Height) <= LayoutTolerance,
                $"{detail}：展开器尺寸 {expander.Bounds.Size}");
        Assert.True(expanded == expander.IsChecked, $"{detail}：展开器箭头 {expander.IsChecked}");
    }

    private static T Part<T>(Control row, string name) where T : Control =>
        Assert.Single(row.GetVisualDescendants().OfType<T>(), part => part.Name == name);

    private static double X(Visual visual, Visual relativeTo) => visual.TranslatePoint(default, relativeTo)!.Value.X;

    private static string? HeaderText(TreeViewItem row) => Assert.IsType<TextBlock>(NavigationTests.HeaderVisual(row)).Text;

    private static string? DirectoryHeaderText(TreeViewItem row) =>
        Assert.IsType<TextBlock>(Assert.IsType<Grid>(NavigationTests.HeaderVisual(row)).Children[1]).Text;
}
