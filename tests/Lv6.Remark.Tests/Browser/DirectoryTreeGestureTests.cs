using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Controls;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// D119 扁平虚拟化目录树的键盘与鼠标手势。容器模型时代这些手势由 Avalonia 的 <see cref="TreeViewItem"/> 与
/// <see cref="TreeView"/> 挂在各层嵌套容器上处理；行列表扁平后由目录树按数据节点执行同一套规则
/// （<c>TreeViewItem.OnKeyDown</c>、<c>TreeView.OnKeyDown</c>、<c>OnHeaderDoubleTapped</c>），结果逐项相同
/// （新旧对照为目录树虚拟化改造的回归基线）。
/// </summary>
public sealed class DirectoryTreeGestureTests
{
    private const string Computer = "computer", Drive = "drive";

    /// <summary>
    /// Tab 进入场景用的行：驱动器下 100 个同级目录（b000…b004 与 <see cref="GestureScene.TailKeys"/> 的 b100…b194），
    /// 连计算机、驱动器共 102 行，行高 28；窗口高 240，树前后各一个按钮时视口高 184，整列滚到底的偏移是 2672。
    /// </summary>
    private const string LastSibling = "b194", PreviousSibling = "b193";

    /// <summary>带修饰键的方向键与回车：Shift、Ctrl、Alt、Ctrl+Shift。</summary>
    public static IEnumerable<object[]> ArrowModifiers() =>
    [
        [KeyModifiers.Shift],
        [KeyModifiers.Control],
        [KeyModifiers.Alt],
        [KeyModifiers.Shift | KeyModifiers.Control],
    ];

    /// <summary>带不带修饰键都一样的键：小键盘的 ＋ − ＊ ／ 不理会修饰键；Home、End、翻页与空格由别的控件处理。</summary>
    public static IEnumerable<object[]> AnyModifiers() =>
    [
        [KeyModifiers.None],
        [KeyModifiers.Shift],
        [KeyModifiers.Control],
        [KeyModifiers.Alt],
        [KeyModifiers.Shift | KeyModifiers.Control],
    ];

    /// <summary>目录树不处理的键：Home、End、翻页与空格。</summary>
    private static readonly Key[] UnhandledKeys = [Key.Home, Key.End, Key.PageUp, Key.PageDown, Key.Space];

    /// <summary>整棵树展开时的行，自上而下（深度优先、同级按名称）。</summary>
    private static readonly string[] AllRows =
    [
        Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
        "b001", "b001/c010", "b001/c011", "b002", "b003", "b003/c030", "b003/c031", "b003/c032", "b004",
    ];

    /// <summary>
    /// 带修饰键的上下方向键与不带修饰键时一样：焦点与选中一起移到相邻行，不展开也不折叠任何节点；
    /// 列表两头再往外没有行可去，按键不处理。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(ArrowModifiers))]
    public async Task UpAndDownWithModifiersMoveFocusAndSelectionToTheAdjacentRow(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: Computer, expanded: ["b000", "b000/c000", "b001", "b003"]);
        scene.AssertRows(AllRows);

        foreach (var (previous, next) in AllRows.Zip(AllRows.Skip(1)))
        {
            Assert.True(scene.Press(Key.Down, modifiers), $"从 {previous} 往下");
            scene.AssertFocusedAndSelected(next);
        }

        Assert.False(scene.Press(Key.Down, modifiers), "最后一行再往下没有行");
        scene.AssertFocusedAndSelected("b004");

        foreach (var (below, previous) in AllRows.Reverse().Zip(AllRows.Reverse().Skip(1)))
        {
            Assert.True(scene.Press(Key.Up, modifiers), $"从 {below} 往上");
            scene.AssertFocusedAndSelected(previous);
        }

        Assert.False(scene.Press(Key.Up, modifiers), "第一行再往上没有行");
        scene.AssertFocusedAndSelected(Computer);
        scene.AssertRows(AllRows);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>Shift/Alt+Right 与 Right 相同：收起的行先展开自己，已展开的行进到首个子项，没有子项的行落到下一行。</summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Alt)]
    public async Task RightWithShiftOrAltExpandsTheRowThenMovesIntoItsChildren(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000");

        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertFocusedAndSelected("b000");

        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertFocusedAndSelected("b000/c000");

        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        scene.AssertFocusedAndSelected("b000/c000");

        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertFocusedAndSelected("b000/c000/d000");

        // 叶子行没有子项，Right 与 Down 一样落到下一行。
        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertFocusedAndSelected("b000/c000/d001");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>带修饰键的 Left 作用在已展开的聚焦行上就是折叠它，焦点与选中都留在这一行。</summary>
    [AvaloniaTheory]
    [MemberData(nameof(ArrowModifiers))]
    public async Task LeftWithModifiersCollapsesTheExpandedRowAndKeepsFocusAndSelection(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        Assert.True(scene.Press(Key.Left, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c001", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000/c000");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>带修饰键的 Left 作用在收起的行上：不折叠任何节点，最近的已展开祖先取得焦点与选中。</summary>
    [AvaloniaTheory]
    [MemberData(nameof(ArrowModifiers))]
    public async Task LeftWithModifiersOnACollapsedRowMovesFocusAndSelectionToTheNearestExpandedAncestor(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b003/c031", expanded: ["b003"]);
        Assert.True(scene.Press(Key.Left, modifiers));
        scene.AssertExpanded(Computer, Drive, "b003");
        scene.AssertFocusedAndSelected("b003");

        // 中间的祖先也收起时一路冒泡：b001 收着，再上是展开着的驱动器。
        await scene.ShowAsync(focus: "b001");
        Assert.True(scene.Press(Key.Left, modifiers));
        scene.AssertExpanded(Computer, Drive);
        scene.AssertFocusedAndSelected(Drive);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// Ctrl+Left 作用在展开着的聚焦行上就是折叠它自己，焦点与选中留在原行；子树里其余展开着的节点不折叠，
    /// 展开状态原样保留，再展开时它们的行原样回来。容器模型时代也是这样：Avalonia 的 Ctrl+Left 对子树里的每个节点
    /// 用的是「聚焦的折叠自己，没聚焦的取焦点」，而它们这时已经随聚焦行一起收起，取不到焦点。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Control)]
    public async Task CtrlLeftCollapsesTheFocusedRowAndKeepsTheExpandedStateOfItsDescendants(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000", expanded: ["b000", "b000/c000"]);

        Assert.True(scene.Press(Key.Left, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000/c000");
        scene.AssertRows(Computer, Drive, "b000", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");

        // 再展开 b000：c000 还展开着，它的子行原样回来。
        Assert.True(scene.Press(Key.Right, KeyModifiers.None));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// 聚焦行自己折叠不了时，Ctrl+← 冒泡到父级，对父级起的整棵子树按文档顺序（深度优先）逐行处理：
    /// 子树里展开着的行依次取得焦点，最后聚焦并选中的是文档顺序上最后一个展开的分支（b001），
    /// 不是排在它前面、只是更深的那个分支的子节点（b000/child）。各分支深度不同时顺序才看得出来。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Control)]
    public async Task CtrlLeftOnACollapsedRowMovesFocusToTheLastExpandedBranchInDocumentOrder(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        Directory.CreateDirectory(scene.PathTo("b000", "child", "leaf"));
        Directory.CreateDirectory(scene.PathTo("b001", "leaf"));
        await scene.ShowAsync(focus: "b002", expanded: ["b000", "b000/child", "b001"]);

        // 14 行都在默认高度的视口里：处理过程中没有行因为滚出视口被回收，视口也不该动。
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c001", "b000/child", "b000/child/leaf", "b001",
            "b001/c010", "b001/c011", "b001/leaf", "b002", "b003", "b004");
        Assert.Equal(0, scene.OffsetY);

        Assert.True(scene.Press(Key.Left, modifiers));
        scene.AssertFocusedAndSelected("b001");
        scene.AssertExpanded(Computer, Drive, "b000", "b000/child", "b001");
        Assert.Equal(0, scene.OffsetY);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>Ctrl+Right 展开聚焦行起整棵子树（只向下，不碰兄弟分支），焦点与选中留在原行。</summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Control)]
    public async Task CtrlRightExpandsTheWholeSubtreeOfTheFocusedRow(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000");

        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");

        await scene.ShowAsync(focus: Drive);
        Assert.True(scene.Press(Key.Right, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000", "b001", "b003");
        scene.AssertFocusedAndSelected(Drive);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// Ctrl+回车按聚焦行当时的状态选定展开或折叠，作用于它起的整棵子树（子树里每个节点用同一个动作）；
    /// 与不带修饰键的回车不同，它不触发目录。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Control)]
    [InlineData(KeyModifiers.Shift | KeyModifiers.Control)]
    public async Task CtrlEnterTogglesTheWholeSubtreeWithoutInvokingTheDirectory(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000");

        Assert.True(scene.Press(Key.Enter, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");

        Assert.True(scene.Press(Key.Enter, modifiers));
        scene.AssertExpanded(Computer, Drive);
        scene.AssertRows(Computer, Drive, "b000", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// Shift/Alt+回车只切换聚焦行自己的展开状态，不触发目录；聚焦行切换不了时冒泡到最近的已展开祖先，
    /// 祖先折叠，选中仍留在原节点上（它的行只是暂时离开列表）。
    /// </summary>
    [AvaloniaTheory]
    [InlineData(KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Alt)]
    public async Task EnterWithShiftOrAltTogglesOnlyTheFocusedRowWithoutInvokingTheDirectory(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000");

        Assert.True(scene.Press(Key.Enter, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertFocusedAndSelected("b000");

        Assert.True(scene.Press(Key.Enter, modifiers));
        scene.AssertExpanded(Computer, Drive);
        scene.AssertFocusedAndSelected("b000");

        // 叶子上切换不了：冒泡到最近的已展开祖先，也就是驱动器（不是计算机），它折叠。
        await scene.ShowAsync(focus: "b002");
        Assert.True(scene.Press(Key.Enter, modifiers));
        scene.AssertExpanded(Computer);
        scene.AssertRows(Computer, Drive);
        Assert.Same(scene.Node("b002"), scene.Tree.SelectedItem);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// 小键盘 ＋ 只展开收起且有子项的聚焦行，不理会修饰键；行已展开或是没有子项的叶子时不处理
    /// （祖先也展开着，冒泡上去同样没事可做）。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(AnyModifiers))]
    public async Task AddExpandsOnlyACollapsedRowThatHasChildren(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000");

        Assert.True(scene.Press(Key.Add, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertFocusedAndSelected("b000");

        Assert.False(scene.Press(Key.Add, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");

        await scene.ShowAsync(focus: "b002");
        Assert.False(scene.Press(Key.Add, modifiers));
        scene.AssertExpanded(Computer, Drive);
        scene.AssertFocusedAndSelected("b002");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// 小键盘 − 在聚焦行展开着时折叠它（焦点不动）；聚焦行收起时冒泡到最近的已展开祖先，
    /// 祖先取得焦点与选中而不会被折叠。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(AnyModifiers))]
    public async Task SubtractCollapsesTheExpandedRowOrFocusesTheNearestExpandedAncestor(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        Assert.True(scene.Press(Key.Subtract, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertFocusedAndSelected("b000/c000");

        Assert.True(scene.Press(Key.Subtract, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertFocusedAndSelected("b000");

        await scene.ShowAsync(focus: "b003/c031", expanded: ["b003"]);
        Assert.True(scene.Press(Key.Subtract, modifiers));
        scene.AssertExpanded(Computer, Drive, "b003");
        scene.AssertFocusedAndSelected("b003");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// 小键盘 ＊ 从聚焦行起向上找第一个有可展开节点的子树，整棵展开；再上一层的兄弟分支不受影响。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(AnyModifiers))]
    public async Task MultiplyExpandsTheFirstSubtreeUpwardThatHasACollapsedNode(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000", expanded: ["b000"]);

        Assert.True(scene.Press(Key.Multiply, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");

        // 聚焦行自己的子树里没有收起的节点：冒泡到驱动器，它下面其余分支一并展开。
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);
        Assert.True(scene.Press(Key.Multiply, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000", "b001", "b003");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b001/c010", "b001/c011", "b002", "b003", "b003/c030", "b003/c031", "b003/c032", "b004");
        scene.AssertFocusedAndSelected("b000/c000");

        // 整棵树都展开后再按 ＊ 没有可展开的节点：不处理。
        await scene.ShowAsync(focus: "b000", expanded: ["b000", "b000/c000", "b001", "b003"]);
        Assert.False(scene.Press(Key.Multiply, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000", "b001", "b003");
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>
    /// 小键盘 ／ 从聚焦行起向上找第一个有可折叠节点的子树，整棵折叠；焦点与选中不动，
    /// 被折叠分支里的选中项只是行暂时离开列表。
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(AnyModifiers))]
    public async Task DivideCollapsesTheFirstSubtreeUpwardThatHasAnExpandedNode(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        Assert.True(scene.Press(Key.Divide, modifiers));
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c001", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000/c000");

        // 聚焦行自己的子树（叶子）里没有展开的节点：冒泡到父分支，父分支整个折叠。
        await scene.ShowAsync(focus: "b002", expanded: ["b000", "b000/c000"]);
        Assert.True(scene.Press(Key.Divide, modifiers));
        scene.AssertExpanded(Computer);
        scene.AssertRows(Computer, Drive);
        Assert.Same(scene.Node("b002"), scene.Tree.SelectedItem);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>Home、End、翻页与空格不是目录树的手势：焦点、选中与展开状态都不变，也不触发目录。</summary>
    [AvaloniaTheory]
    [MemberData(nameof(AnyModifiers))]
    public async Task HomeEndPageKeysAndSpaceAreLeftToOtherHandlers(KeyModifiers modifiers)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        foreach (var key in UnhandledKeys)
        {
            // Home、End、空格没人处理；PageUp/PageDown 由模板里的滚动视图消费（翻页），容器模型时代同样如此。
            Assert.True(scene.Press(key, modifiers) == (key is Key.PageUp or Key.PageDown), $"{key} 的处理情况");
            scene.AssertFocusedAndSelected("b000/c000");
            scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        }

        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>点展开器只切换展开：不触发目录，不改选中；点在别的行上时焦点跟着过去。</summary>
    [AvaloniaFact]
    public async Task ChevronClickTogglesExpansionWithoutInvokingTheDirectory()
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        await scene.ClickAsync("b000/c000", chevron: true);
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c001", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000/c000");

        await scene.ClickAsync("b001", chevron: true);
        scene.AssertExpanded(Computer, Drive, "b000", "b001");
        Assert.Equal("b001", scene.Focused);
        Assert.Same(scene.Node("b000/c000"), scene.Tree.SelectedItem);
        Assert.Equal(0, scene.Invocations);
    }

    /// <summary>单击表头触发一次目录，不切换展开；点在别的行上时焦点移过去，选中不变。</summary>
    [AvaloniaTheory]
    [InlineData("b000/c000")]
    [InlineData("b002")]
    public async Task HeaderClickInvokesTheDirectoryOnceWithoutTogglingExpansion(string target)
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        await scene.ClickAsync(target);
        Assert.Equal(1, scene.Invocations);
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b002", "b003", "b004");
        Assert.Equal(target, scene.Focused);
        Assert.Same(scene.Node("b000/c000"), scene.Tree.SelectedItem);
    }

    /// <summary>双击表头触发两次目录（两次单击各触发一次），展开只切换一次。</summary>
    [AvaloniaFact]
    public async Task HeaderDoubleClickInvokesTheDirectoryTwiceAndTogglesExpansionOnce()
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000/c000", expanded: ["b000", "b000/c000"]);

        await scene.ClickAsync("b001", twice: true);
        Assert.Equal(2, scene.Invocations);
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000", "b001");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001", "b000/c001",
            "b001", "b001/c010", "b001/c011", "b002", "b003", "b004");
        Assert.Equal("b001", scene.Focused);
        Assert.Same(scene.Node("b000/c000"), scene.Tree.SelectedItem);
    }

    /// <summary>双击展开器等于点两次：展开状态回到原样，目录始终不触发。</summary>
    [AvaloniaFact]
    public async Task ChevronDoubleClickEndsWhereItStartedWithoutInvokingTheDirectory()
    {
        using var scene = new GestureScene();
        await scene.ShowAsync(focus: "b000", expanded: ["b000"]);

        await scene.ClickAsync("b000", chevron: true, twice: true);
        scene.AssertExpanded(Computer, Drive, "b000");
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c001", "b001", "b002", "b003", "b004");
        scene.AssertFocusedAndSelected("b000");
        Assert.Equal(0, scene.Invocations);
    }

    // ───────────────────────── 视口滚动 ─────────────────────────
    // 下面四项把窗口压到 240 高（整棵树展开是 16 行 × 28 = 448）：离开视口的行会被撤掉容器，再滚回来时重新生成。
    // 期望：焦点跟到新行、聚焦行的表头（折叠箭头、图标、名称那一块，行容器高 28、表头占中间 26）完整落在视口里，并且只滚必要的量——
    // 向下走表头贴着视口底边、向上走贴着顶边，已经露出的行不动；聚焦行被翻页键、滚轮或上方子树的展开推到视口之外时焦点不丢。

    /// <summary>方向键把焦点移到视口外的行：只滚到聚焦行的表头刚完整露出。</summary>
    [AvaloniaFact]
    public async Task DirectionKeysScrollJustEnoughToRevealTheFocusedRow()
    {
        using var scene = new GestureScene(height: 240);
        await scene.ShowAsync(focus: "b002", expanded: ["b000", "b000/c000", "b001", "b003"]);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(67, scene.OffsetY);

        // 往下：每走一行，这一行都在视口底边之下，滚到表头贴着底边（b003 是第 11 行，表头 309–335，视口高 240）。
        (string Row, double Offset)[] down =
        [
            ("b003", 95), ("b003/c030", 123), ("b003/c031", 151), ("b003/c032", 179), ("b004", 207)
        ];
        foreach (var (row, offset) in down)
        {
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
            Assert.Equal(row, scene.Focused);
            scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
            Assert.Equal(offset, scene.OffsetY);
        }

        // 往上：从视口底边走回视口里的行不滚。
        foreach (string row in new[] { "b003/c032", "b003/c031", "b003/c030", "b003", "b002", "b001/c011", "b001/c010" })
        {
            Assert.True(scene.Press(Key.Up, KeyModifiers.None));
            Assert.Equal(row, scene.Focused);
            scene.AssertFocusedHeaderVisible();
            Assert.Equal(207, scene.OffsetY);
        }

        // 走出视口顶边后滚到表头贴着顶边，一直到列表头。
        (string Row, double Offset)[] up =
        [
            ("b001", 197), ("b000/c001", 169), ("b000/c000/d001", 141), ("b000/c000/d000", 113),
            ("b000/c000", 85), ("b000", 57), (Drive, 29), (Computer, 1)
        ];
        foreach (var (row, offset) in up)
        {
            Assert.True(scene.Press(Key.Up, KeyModifiers.None));
            Assert.Equal(row, scene.Focused);
            scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: false);
            Assert.Equal(offset, scene.OffsetY);
        }

        // 列表头上再往上：已处理但不滚（旧实现的键鼠对照也是「已处理」）。
        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal(Computer, scene.Focused);
        Assert.Equal(1, scene.OffsetY);
    }

    /// <summary>翻页键由滚动视图消费：聚焦行滚出视口、行容器被撤掉之后焦点不丢，方向键接着从这一行走并把它滚回来。</summary>
    [AvaloniaFact]
    public async Task PageKeysKeepTheFocusedRowWhileItScrollsOutOfView()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 30; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b129", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(795, scene.OffsetY);

        Assert.True(scene.Press(Key.PageUp, KeyModifiers.None));
        Assert.True(scene.Press(Key.PageUp, KeyModifiers.None));
        Assert.False(scene.IsRowInViewport("b129"));
        Assert.Equal("b129", scene.Focused);

        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal("b128", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(767, scene.OffsetY);
    }

    /// <summary>在聚焦行上按小键盘 ＊ 展开它上方的整棵子树，聚焦行被推到视口之外：焦点不丢，方向键接着走。</summary>
    [AvaloniaFact]
    public async Task ExpandingSubtreesAboveKeepsTheFocusedRowWhenItMovesOutOfView()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b100", scene.Focused);
        Assert.Equal(0, scene.OffsetY);

        // 展开后 b100 前面多出 9 行（第 7 行变成第 16 行，表头 449–475），落在视口之外；滚动位置不动。
        Assert.True(scene.Press(Key.Multiply, KeyModifiers.None));
        scene.AssertExpanded(Computer, Drive, "b000", "b000/c000", "b001", "b003");
        scene.AssertRows([.. AllRows, .. GestureScene.TailKeys(40)]);
        Assert.Equal("b100", scene.Focused);
        Assert.False(scene.IsRowInViewport("b100"));
        Assert.Equal(0, scene.OffsetY);

        // 往上回到 b004（第 15 行）：它在视口底边之下，滚到表头贴着底边。
        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal("b004", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(207, scene.OffsetY);

        // 再往下回到 b100：同样贴着底边。
        Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b100", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(235, scene.OffsetY);
    }

    /// <summary>鼠标滚轮把聚焦行滚出视口再滚回来：焦点一直在这一行上，方向键接着走。</summary>
    [AvaloniaFact]
    public async Task MouseWheelKeepsTheFocusedRowWhileItScrollsOutOfView()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b111", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(291, scene.OffsetY);

        scene.ScrollWheel(up: true, until: 0);
        Assert.Equal(0, scene.OffsetY);
        Assert.False(scene.IsRowInViewport("b111"));
        Assert.Equal("b111", scene.Focused);

        scene.ScrollWheel(up: false, until: 291);
        Assert.Equal("b111", scene.Focused);
        scene.AssertFocusedHeaderVisible();

        Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b112", scene.Focused);
        scene.AssertFocusedHeaderFlushWithViewportEdge(bottom: true);
        Assert.Equal(319, scene.OffsetY);
    }

    /// <summary>
    /// 焦点在视口外的行上时，它的上级被折叠（不是这一行上的按键触发的）：这一行连同容器一起离开——给回归点留着不回收的
    /// 那个容器也要收走——焦点随之清空，与任何被移除的聚焦控件一样；回归点不留在一个已经不代表任何行的容器上。
    /// </summary>
    [AvaloniaFact]
    public async Task CollapsingAnAncestorRemovesTheOffscreenFocusedRowAndItsContainer()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b111", scene.Focused);
        scene.ScrollWheel(up: true, until: 0);
        Assert.False(scene.IsRowInViewport("b111"));
        Assert.Same(Assert.Single(scene.ContainersOf("b111")), scene.KeyboardFocusedElement);

        scene.Node(Drive).IsExpanded = false;
        await NavigationTests.SettleAsync(scene.Tree);

        scene.AssertExpanded(Computer);
        scene.AssertRows(Computer, Drive);
        Assert.Null(scene.FocusedItem);
        Assert.Empty(scene.ContainersOf("b111"));
        scene.AssertEveryRowContainerIsCurrent();
        scene.AssertReturnPointIsCurrent();
    }

    /// <summary>
    /// 鼠标点上级的展开器把上级折叠：按下时焦点先落到点中的这一行，视口外的聚焦行交出回归点，它的容器随之收走，
    /// 折叠后面板里不留它的容器。
    /// </summary>
    [AvaloniaFact]
    public async Task CollapsingAnAncestorByPointerReleasesTheOffscreenFocusedRowAndItsContainer()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        scene.ResetClickCount();
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        Assert.Equal("b111", scene.Focused);
        scene.ScrollWheel(up: true, until: 0);
        Assert.Same(Assert.Single(scene.ContainersOf("b111")), scene.KeyboardFocusedElement);

        await scene.ClickRowAsync(Drive, chevron: true);

        scene.AssertExpanded(Computer);
        scene.AssertRows(Computer, Drive);
        Assert.Same(scene.Node(Drive), scene.FocusedItem);
        Assert.Empty(scene.ContainersOf("b111"));
        scene.AssertEveryRowContainerIsCurrent();
        scene.AssertReturnPointIsCurrent();
    }

    /// <summary>
    /// 焦点离开视口外的行之后，面板还给这一行留着容器（回归点仍是上次聚焦的行）。这时折叠它的上级，
    /// 留着的容器同样要收走，回归点不留在一个已经不代表任何行的容器上。
    /// </summary>
    [AvaloniaFact]
    public async Task CollapsingAnAncestorRemovesTheContainerKeptForAFocusedRowThatLostFocus()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        scene.ScrollWheel(up: true, until: 0);

        scene.Window.FocusManager!.Focus(null);
        scene.Settle();
        Assert.Null(scene.FocusedItem);
        Assert.Single(scene.ContainersOf("b111"));

        scene.Node(Drive).IsExpanded = false;
        await NavigationTests.SettleAsync(scene.Tree);

        scene.AssertRows(Computer, Drive);
        Assert.Empty(scene.ContainersOf("b111"));
        scene.AssertEveryRowContainerIsCurrent();
        scene.AssertReturnPointIsCurrent();
    }

    /// <summary>焦点在视口外的行上时刷新（重新定位）：面板里不留旧节点的容器，焦点还给定位到的行。</summary>
    [AvaloniaFact]
    public async Task ReloadingWithAnOffscreenFocusedRowLeavesNoContainerBehindAndRestoresFocus()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        scene.ScrollWheel(up: true, until: 0);
        Assert.Equal("b111", scene.Focused);
        var stale = scene.Node("b111");
        Assert.Single(scene.ContainersOf(stale));

        await scene.Tree.ShowLocationAsync(scene.PathTo("b000", "c001"), reload: true);
        await NavigationTests.SettleAsync(scene.Tree);

        Assert.Equal("b000/c001", scene.Focused);
        Assert.Same(scene.Node("b000/c001"), scene.Tree.SelectedItem);
        Assert.Empty(scene.ContainersOf(stale));
        scene.AssertEveryRowContainerIsCurrent();
        scene.AssertReturnPointIsCurrent();
    }

    /// <summary>
    /// 焦点已经离开目录树、面板还给上次聚焦的视口外行留着容器时刷新（重新定位）：这一行的节点随刷新换掉，
    /// 留着的容器要收走；刷新后没有聚焦的行，回归点也就为空，不留给一个不再代表任何行的容器。
    /// </summary>
    [AvaloniaFact]
    public async Task ReloadingWithNoFocusInTreeClearsTheContainerKeptForTheLastFocusedRow()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b004");
        for (var i = 0; i < 12; i++)
            Assert.True(scene.Press(Key.Down, KeyModifiers.None));
        scene.ScrollWheel(up: true, until: 0);

        scene.Window.FocusManager!.Focus(null);
        scene.Settle();
        Assert.Null(scene.FocusedItem);
        var stale = scene.Node("b111");
        Assert.Single(scene.ContainersOf(stale));

        await scene.Tree.ShowLocationAsync(scene.PathTo("b000", "c001"), reload: true);
        await NavigationTests.SettleAsync(scene.Tree);

        Assert.Null(scene.FocusedItem);
        Assert.Same(scene.Node("b000/c001"), scene.Tree.SelectedItem);
        Assert.Empty(scene.ContainersOf(stale));
        Assert.Null(scene.ReturnPoint);
        scene.AssertEveryRowContainerIsCurrent();
    }

    /// <summary>
    /// 业务代码直接给 <see cref="TreeView.SelectedItem"/> 赋值（焦点不在目标行上）时，目标行自己去实现并带入视口：
    /// 容器模型时代由 <c>AutoScrollToSelectedItem</c> 的同一套最小滚动完成（旧版实测 b004 半截在视口底边外 → 偏移 11）。
    /// 行高 28、表头 26（容器内 y=1），窗口 240、视口 240；b003/c030 是第 9 行，表头 225–251，只露出 15px。
    /// </summary>
    [AvaloniaFact]
    public async Task ProgrammaticSelectionBringsThePartiallyVisibleRowFullyIntoView()
    {
        using var scene = new GestureScene(height: 240);
        await scene.ShowAsync(focus: "b000", expanded: ["b000/c000", "b001", "b003"]);
        Assert.Equal(0, scene.OffsetY);

        var target = scene.Node("b003/c030");
        Assert.Single(scene.ContainersOf(target));
        Assert.False(scene.IsRowHeaderFullyVisible("b003/c030"), "表头应有一截在视口底边之外");

        scene.Tree.SelectedItem = target;
        scene.Settle();

        Assert.Same(target, scene.Tree.SelectedItem);
        Assert.Equal(11, scene.OffsetY);
        scene.AssertRowHeaderFullyVisible("b003/c030");
    }

    /// <summary>
    /// 同一次赋值但目标行整个在视口之外、容器已被回收：先实现行再带入视口（旧版实测：第 47 行滚到偏移 1075，
    /// 表头贴着视口底边）。视口外的行不实现的话，赋值既不滚也没有容器。
    /// </summary>
    [AvaloniaFact]
    public async Task ProgrammaticSelectionRealizesTheRowOutsideTheViewport()
    {
        using var scene = new GestureScene(height: 240, tail: 40);
        await scene.ShowAsync(focus: "b000");
        Assert.Equal(0, scene.OffsetY);

        var target = scene.Node("b139");
        Assert.Empty(scene.ContainersOf(target));

        scene.Tree.SelectedItem = target;
        scene.Settle();

        Assert.Same(target, scene.Tree.SelectedItem);
        Assert.Single(scene.ContainersOf(target));
        Assert.Equal(1075, scene.OffsetY);
        scene.AssertRowHeaderFullyVisible("b139");
    }

    /// <summary>
    /// 子节点集合里的移动（<see cref="ObservableCollection{T}.Move"/>）后，行列表与数据树的显示顺序一致：把带两行展开子树的
    /// b002 从第三位移到首位，要跨过 b000 与 b001（b000 带五行展开子树、b001 一行）。集合的通知到达时集合已经是新顺序，
    /// 旧实现按新顺序数旧位置，把被移动节点自己的行也算了进去，删到 b002 后面的兄弟上、末尾重复一项、丢掉最后两行。
    /// </summary>
    [AvaloniaFact]
    public async Task MovingAChildForwardAcrossUnevenBranchesKeepsTheRowOrder()
    {
        using var scene = new GestureScene();
        Directory.CreateDirectory(scene.PathTo("b002", "one"));
        Directory.CreateDirectory(scene.PathTo("b002", "two"));
        await scene.ShowAsync(focus: "b002", expanded: ["b000", "b000/c000", "b002"]);
        scene.AssertRows(Computer, Drive, "b000", "b000/c000", "b000/c000/d000", "b000/c000/d001",
            "b000/c001", "b001", "b002", "b002/one", "b002/two", "b003", "b004");

        scene.DriveItem.Children.Move(2, 0);
        scene.Settle();

        scene.AssertRows(Computer, Drive, "b002", "b002/one", "b002/two", "b000", "b000/c000",
            "b000/c000/d000", "b000/c000/d001", "b000/c001", "b001", "b003", "b004");
        scene.AssertEveryRowContainerIsCurrent();
    }

    /// <summary>向后移动：b000 带着五行展开子树移到 b002 之后，行序与数据树一致（向后移不改变被移动项之前的行位置）。</summary>
    [AvaloniaFact]
    public async Task MovingAChildBackwardKeepsTheRowOrder()
    {
        using var scene = new GestureScene();
        Directory.CreateDirectory(scene.PathTo("b002", "one"));
        Directory.CreateDirectory(scene.PathTo("b002", "two"));
        await scene.ShowAsync(focus: "b000", expanded: ["b000", "b000/c000", "b002"]);
        scene.DriveItem.Children.Move(0, 2);
        scene.Settle();

        scene.AssertRows(Computer, Drive, "b001", "b002", "b002/one", "b002/two", "b000", "b000/c000",
            "b000/c000/d000", "b000/c000/d001", "b000/c001", "b003", "b004");
        scene.AssertEveryRowContainerIsCurrent();
    }

    /// <summary>
    /// 移动之后继续往同一个父节点追加子节点：连续追加的定位提示在移动时已作废，新行落在行末，不挤进被移动的子树里。
    /// 新节点由测试直接构造（产品不调 <see cref="ObservableCollection{T}.Move"/>，也不从测试以外的路径追加行）。
    /// </summary>
    [AvaloniaFact]
    public async Task AppendingAfterAMoveKeepsTheRowOrder()
    {
        using var scene = new GestureScene();
        Directory.CreateDirectory(scene.PathTo("b002", "one"));
        Directory.CreateDirectory(scene.PathTo("b002", "two"));
        await scene.ShowAsync(focus: "b002", expanded: ["b000", "b000/c000", "b002"]);
        scene.DriveItem.Children.Move(2, 0);
        scene.Settle();

        scene.DriveItem.Children.Add(new DirectoryTreeItem(scene.PathTo("z000"), "z000", CancellationToken.None,
            _ => { }, (_, _) => { }));
        scene.Settle();

        object?[] rows = scene.Tree.Items.Cast<object?>().ToArray();
        Assert.Equal(14, rows.Length);
        Assert.Equal(["computer", "drive", "b002", "b002/one", "b002/two", "b000", "b000/c000",
            "b000/c000/d000", "b000/c000/d001", "b000/c001", "b001", "b003", "b004"],
            rows[..^1].Select(scene.KeyOfForProbe).ToArray());
        Assert.True(rows[^1] is DirectoryTreeItem { Name: "z000" },
            $"新追加的子节点应排在最后一行：{string.Join(",", rows.Select(scene.KeyOfForProbe))}");
        scene.AssertEveryRowContainerIsCurrent();
    }

    /// <summary>
    /// Tab 从树外进入时的落点（容器模型时代由框架的 Tab 导航给出，见目录树虚拟化改造记录）：
    /// 选中行与聚焦行不是同一行、视口又已经滚走时，Tab 离开再 Shift+Tab 回来落到选中行，并把它带进视口
    /// （旧版实测：焦点落末行、选中不变、偏移 2671、整行可见），不落在上一轮为回归点留着的聚焦行上；
    /// 从树前的按钮 Tab 进来也是同一个落点。
    /// </summary>
    [AvaloniaFact]
    public async Task TabBackAfterMovingFocusAndScrollingLandsOnTheSelectedRow()
    {
        using var scene = new GestureScene(height: 240, tail: 95, tabStops: true);
        await scene.ShowAsync(LastSibling);
        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal(PreviousSibling, scene.Focused);
        Assert.Same(scene.Node(LastSibling), scene.Tree.SelectedItem);
        await scene.ScrollToAsync(0);
        Assert.Equal(PreviousSibling, scene.Focused);
        Assert.False(scene.IsRowInViewport(LastSibling));

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);

        await scene.Tab(reverse: true);
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2671, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        // 选中行与聚焦行再次分开，视口回到顶部，这次从树前的按钮进入。
        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal(PreviousSibling, scene.Focused);
        await scene.ScrollToAsync(0);
        Assert.False(scene.IsRowInViewport(LastSibling));
        await scene.FocusEdge();

        await scene.Tab();
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2671, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();
        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
    }

    /// <summary>
    /// 进入时的落点行已经在视口里就不滚动：视口停在底部时，从树后 Shift+Tab 进入、从树前 Tab 进入都落回选中行，
    /// 偏移保持不动（旧版实测：偏移仍是 2672）。
    /// </summary>
    [AvaloniaFact]
    public async Task TabEntryKeepsTheViewportWhenTheSelectedRowIsAlreadyVisible()
    {
        using var scene = new GestureScene(height: 240, tail: 95, tabStops: true);
        await scene.ShowAsync(LastSibling);
        await scene.ScrollToAsync(double.MaxValue);
        Assert.Equal(2672, scene.OffsetY);
        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal(PreviousSibling, scene.Focused);
        Assert.True(scene.IsRowInViewport(LastSibling));

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await scene.Tab(reverse: true);
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2672, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        Assert.True(scene.Press(Key.Up, KeyModifiers.None));
        Assert.Equal(PreviousSibling, scene.Focused);
        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await scene.FocusEdge();
        await scene.Tab();
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2672, scene.OffsetY);
    }

    /// <summary>
    /// 选中行滚出了视口、它的容器也不在面板里时进入：先把它实现出来再带进视口，落点仍是这一行，整行可见。
    /// 回归点（面板留着不回收的那一行）指着选中行的容器时框架本来就能落对；这里盯的是回归点为空的那一种：
    /// 收起再展开选中行的祖先，选中项还在、回归点已撤、行还没有实现。
    /// </summary>
    [AvaloniaFact]
    public async Task TabEntryRealizesTheSelectedRowScrolledOutOfTheViewport()
    {
        using var scene = new GestureScene(height: 240, tail: 95, tabStops: true);
        await scene.ShowAsync(LastSibling);
        Assert.Equal(2671, scene.OffsetY);

        await CollapseAndExpandDriveAgain(scene);
        await scene.FocusEdge(after: true);
        await scene.Tab(reverse: true);
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2671, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await CollapseAndExpandDriveAgain(scene);
        await scene.FocusEdge();
        await scene.Tab();
        scene.AssertFocusedAndSelected(LastSibling);
        Assert.Equal(2671, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        static async Task CollapseAndExpandDriveAgain(GestureScene scene)
        {
            scene.Node(Drive).IsExpanded = false;
            await NavigationTests.SettleAsync(scene.Tree);
            scene.Node(Drive).IsExpanded = true;
            await NavigationTests.SettleAsync(scene.Tree);
            Assert.Same(scene.Node(LastSibling), scene.Tree.SelectedItem);
            Assert.Null(scene.Tree.ContainerOf(scene.Node(LastSibling)));
            Assert.Null(scene.ReturnPoint);
            Assert.Equal(0, scene.OffsetY);
        }
    }

    /// <summary>
    /// 没有选中项时进入落到首行（计算机）并滚回它那一行：从底部 Shift+Tab 进入、从树前的按钮 Tab 进入都一样
    /// （旧版实测：落 computer、偏移 1，选中项保持为空）。
    /// </summary>
    [AvaloniaFact]
    public async Task TabEntryWithoutSelectionLandsOnTheFirstRow()
    {
        using var scene = new GestureScene(height: 240, tail: 95, tabStops: true);
        await scene.ShowAsync(LastSibling);
        scene.Tree.SelectedItem = null;
        await scene.ScrollToAsync(double.MaxValue);
        Assert.Equal(2672, scene.OffsetY);
        Assert.Equal(LastSibling, scene.Focused);
        Assert.False(scene.IsRowInViewport(Computer));

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await scene.Tab(reverse: true);
        Assert.Equal(Computer, scene.Focused);
        Assert.Null(scene.Tree.SelectedItem);
        Assert.Equal(1, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await scene.FocusEdge();
        await scene.Tab();
        Assert.Equal(Computer, scene.Focused);
        Assert.Null(scene.Tree.SelectedItem);
        Assert.Equal(1, scene.OffsetY);
    }

    /// <summary>
    /// 选中节点位于收起的子树里（它的行不在行列表中）时进入同样落到首行、滚回首行，不把 Tab 吞掉。
    /// 容器模型时代框架在这一步拿着一个看不见的容器去聚焦，Tab 被树吃掉、焦点停在原处；这里改为落首行，
    /// 是新旧之间有意保留的差异（DECISIONS.md D119）。
    /// </summary>
    [AvaloniaFact]
    public async Task TabEntryWithTheSelectedNodeInsideACollapsedSubtreeLandsOnTheFirstRow()
    {
        using var scene = new GestureScene(height: 240, tail: 20, tabStops: true);
        await scene.ShowAsync("b000/c000/d000", "b000", "b000/c000");
        scene.Node("b000").IsExpanded = false;
        await NavigationTests.SettleAsync(scene.Tree);
        Assert.Null(NavigationTests.FocusedItem(scene.Tree, scene.Window));
        Assert.Same(scene.Node("b000/c000/d000"), scene.Tree.SelectedItem);
        Assert.Null(scene.Tree.ContainerOf(scene.Node("b000/c000/d000")));
        await scene.ScrollToAsync(double.MaxValue);
        Assert.False(scene.IsRowInViewport(Computer));

        await scene.FocusEdge(after: true);
        await scene.Tab(reverse: true);
        Assert.Equal(Computer, scene.Focused);
        Assert.Same(scene.Node("b000/c000/d000"), scene.Tree.SelectedItem);
        Assert.Equal(1, scene.OffsetY);
        scene.AssertFocusedHeaderVisible();

        await scene.Tab();
        Assert.Equal("after", scene.FocusKey);
        await scene.FocusEdge();
        await scene.Tab();
        Assert.Equal(Computer, scene.Focused);
        Assert.Same(scene.Node("b000/c000/d000"), scene.Tree.SelectedItem);
        Assert.Equal(1, scene.OffsetY);
    }

    /// <summary>
    /// 一棵放在加高窗口里的固定目录树（行高 28，整棵展开 16 行，默认窗口高到全部同时落在视口内，手势的断言不受滚动影响；
    /// <paramref name="height"/> 压低窗口后行会滚出视口，<paramref name="tail"/> 在 b004 之后再加几个空目录；
    /// <paramref name="tabStops"/> 为 true 时树前后各放一个按钮，窗口里的 Tab 顺序是 before → 树 → after）。
    /// 行用相对路径指代：computer、drive、b000/c000…。
    /// </summary>
    private sealed class GestureScene : IDisposable
    {
        private const string BeforeKey = "before", AfterKey = "after";

        private readonly NavigationTests.TreeScene _scene = new();
        private bool _loaded;

        internal GestureScene(double? height = null, int tail = 0, bool tabStops = false)
        {
            Directory.CreateDirectory(_scene.PathTo("b000", "c000", "d000"));
            Directory.CreateDirectory(_scene.PathTo("b000", "c000", "d001"));
            Directory.CreateDirectory(_scene.PathTo("b000", "c001"));
            Directory.CreateDirectory(_scene.PathTo("b001", "c010"));
            Directory.CreateDirectory(_scene.PathTo("b001", "c011"));
            Directory.CreateDirectory(_scene.PathTo("b002"));
            Directory.CreateDirectory(_scene.PathTo("b003", "c030"));
            Directory.CreateDirectory(_scene.PathTo("b003", "c031"));
            Directory.CreateDirectory(_scene.PathTo("b003", "c032"));
            Directory.CreateDirectory(_scene.PathTo("b004"));
            foreach (string name in TailKeys(tail))
                Directory.CreateDirectory(_scene.PathTo(name));
            _scene.Window.Height = height ?? AllRows.Length * 28 + 60;
            _scene.Tree.DirectoryInvoked += _ => Invocations++;
            if (tabStops)
            {
                Before = new Button { Content = BeforeKey };
                After = new Button { Content = AfterKey };
                // 树原本直接是窗口内容：先摘下来，再和前后的按钮一起放进三行的 Grid。
                _scene.Window.Content = null;
                var host = new Grid
                {
                    RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                    Children = { Before, Tree, After },
                };
                Grid.SetRow(Tree, 1);
                Grid.SetRow(After, 2);
                _scene.Window.Content = host;
            }
        }

        /// <summary>窗口里排在树前／后的按钮（<see cref="GestureScene(double?, int, bool)"/> 的 tabStops 模式才有）。</summary>
        internal Button? Before { get; }

        internal Button? After { get; }

        /// <summary>焦点当前在哪：树前后的按钮名（before／after），或焦点所在行的路径，都不在时为 null。</summary>
        internal string? FocusKey => ReferenceEquals(KeyboardFocusedElement, Before) ? BeforeKey
            : ReferenceEquals(KeyboardFocusedElement, After) ? AfterKey : Focused;

        /// <summary>按一次 Tab（<paramref name="reverse"/> 为 Shift+Tab），走窗口的按键管道，跑完一轮布局。</summary>
        internal async Task Tab(bool reverse = false)
        {
            var modifiers = reverse ? RawInputModifiers.Shift : RawInputModifiers.None;
            Window.KeyPress(Key.Tab, modifiers, PhysicalKey.Tab, "\t");
            Window.KeyRelease(Key.Tab, modifiers, PhysicalKey.Tab, "\t");
            await NavigationTests.SettleAsync(Tree);
        }

        /// <summary>把焦点交给树前（<paramref name="after"/> 时为树后）的按钮，跑完一轮布局。</summary>
        internal async Task FocusEdge(bool after = false)
        {
            Assert.True((after ? After : Before)!.Focus());
            await NavigationTests.SettleAsync(Tree);
            Assert.Equal(after ? AfterKey : BeforeKey, FocusKey);
        }

        /// <summary>把纵向滚动偏移设成 <paramref name="y"/>（超出范围时停在尽头），跑完一轮布局。</summary>
        internal async Task ScrollToAsync(double y)
        {
            _scene.Scroll.Offset = _scene.Scroll.Offset.WithY(y);
            await NavigationTests.SettleAsync(Tree);
        }

        /// <summary>驱动器下排在 b004 之后的前 <paramref name="count"/> 个空目录，自上而下（b100、b101…）。</summary>
        internal static string[] TailKeys(int count) =>
            Enumerable.Range(0, count).Select(index => $"b1{index:00}").ToArray();

        internal DirectoryTree Tree => _scene.Tree;

        /// <summary>根下的驱动器节点（驱动器下的子节点用 <see cref="ObservableCollection{T}.Move"/> 调整顺序）。</summary>
        internal DirectoryTreeItem DriveItem => DriveNode();

        /// <summary>目录被触发（回车、单击或双击表头）的累计次数。</summary>
        internal int Invocations { get; private set; }

        /// <summary>焦点所在行的路径；焦点不在任何行上时为 null。</summary>
        internal string? Focused => KeyOf(NavigationTests.FocusedItem(Tree, _scene.Window));

        /// <summary>
        /// 把树整棵收起，再展开计算机、驱动器与 <paramref name="expanded"/>，选中并聚焦 <paramref name="focus"/> 那一行。
        /// 子目录在第一次调用时全部预先加载好：手势的断言只谈展开状态，不受占位行换成真实子目录的时机影响。
        /// </summary>
        internal async Task ShowAsync(string focus, params string[] expanded)
        {
            // 根节点随首次定位建出来（产品里浏览器打开目录时走的就是这条路），之后各场景只改展开状态。
            if (!_loaded)
            {
                _loaded = true;
                await Tree.ShowLocationAsync(_scene.PathTo());
                await NavigationTests.SettleAsync(Tree);
            }

            var root = Root();
            foreach (var node in Nodes(root))
                node.IsExpanded = false;

            // 逐层加载：父节点加载完才有子节点可加载。
            for (var level = new List<DirectoryTreeItem> { root }; level.Count > 0;)
            {
                var children = new List<DirectoryTreeItem>();
                foreach (var node in level)
                {
                    await node.LoadChildrenAsync();
                    children.AddRange(node.Children.OfType<DirectoryTreeItem>());
                }

                level = children;
            }

            await NavigationTests.SettleAsync(Tree);

            string[] expandedPath = [Computer, Drive, .. expanded];
            foreach (string path in expandedPath)
                Node(path).IsExpanded = true;
            await NavigationTests.SettleAsync(Tree);

            var target = Node(focus);
            Tree.SelectedItem = target;
            // 窗口矮时目标行在视口之外、容器还没生成：先把它滚进视口，再等容器。
            Tree.ScrollIntoView(target);
            (await NavigationTests.RealizedRowAsync(Tree, target)).Focus();
            await NavigationTests.SettleAsync(Tree);
            Assert.Equal(focus, Focused);
        }

        /// <summary>
        /// 按相对路径取数据节点：computer 是根，drive 是驱动器，其余路径相对驱动器（b000/c000）。
        /// 找不到时在断言信息里列出整棵树，便于看出是哪一层没加载。
        /// </summary>
        internal DirectoryTreeItem Node(string path)
        {
            if (path == Computer)
                return Root();
            if (path == Drive)
                return DriveNode();

            var node = DriveNode();
            foreach (string name in path.Split('/'))
            {
                var child = node.Children.OfType<DirectoryTreeItem>().FirstOrDefault(item => item.Name == name);
                if (child is null)
                    Assert.Fail($"找不到 {path} 的 {name}；整棵树（路径[子项数，+ 为展开]）：{DescribeTree()}");
                node = child;
            }

            return node;
        }

        /// <summary>整棵数据树的快照，自上而下：路径[子项数，+ 为展开]。</summary>
        internal string DescribeTree() =>
            string.Join(", ", Nodes(Root()).Select(node => $"{KeyOf(node)}[{node.Children.Count}{(node.IsExpanded ? ", +" : "")}]"));

        /// <summary>从焦点所在的行按一次键，跑完一轮布局，返回事件是否被目录树处理。</summary>
        internal bool Press(Key key, KeyModifiers modifiers)
        {
            var source = Assert.IsAssignableFrom<Control>(_scene.Window.FocusManager?.GetFocusedElement());
            bool handled = NavigationTests.RaiseKey(source, key, modifiers);

            // 手势只改焦点、选中与展开状态：行容器在一轮布局里就跟着行列表补齐或撤走，不必等排队的作业。
            Dispatcher.UIThread.RunJobs();
            Tree.UpdateLayout();
            return handled;
        }

        /// <summary>
        /// 单击（<paramref name="twice"/> 为双击）行的表头，或它的展开器（<paramref name="chevron"/>）。
        /// 点之前先让跨场景累加的点击计数归位，这一下会落在滚动条上、可能翻动视口；要自己安排点击时机的场景用
        /// <see cref="ResetClickCount"/> 加 <see cref="ClickRowAsync"/>。
        /// </summary>
        internal async Task ClickAsync(string key, bool chevron = false, bool twice = false)
        {
            ResetClickCount();
            await Task.Delay(60);
            await ClickRowAsync(key, chevron, twice);
        }

        /// <summary>
        /// 单击（<paramref name="twice"/> 为双击）行的表头，或它的展开器（<paramref name="chevron"/>），不处理点击计数；
        /// 行必须已在视口内。无头环境的两次点击间隔远小于双击时限，连着两次落在同一处会被当成双击，
        /// 所以一个场景的第一次点击之前要先调一次 <see cref="ResetClickCount"/>。
        /// </summary>
        internal async Task ClickRowAsync(string key, bool chevron = false, bool twice = false)
        {
            var row = await NavigationTests.RealizedRowAsync(Tree, Node(key));
            row.UpdateLayout();
            var part = chevron
                ? (Control)row.GetVisualDescendants().OfType<ToggleButton>().First(control => control.Name == "PART_ExpandCollapseChevron")
                : row.GetVisualDescendants().OfType<ContentPresenter>().First(control => control.Name == "PART_HeaderPresenter");
            var point = part.TranslatePoint(new Point(part.Bounds.Width / 2, part.Bounds.Height / 2), _scene.Window)!.Value;
            Click(point);
            if (twice)
            {
                await Task.Delay(30);
                Click(point);
            }

            await NavigationTests.SettleAsync(Tree);
        }

        /// <summary>在树右下角的空白处点一下，让跨场景累加的点击计数归位。</summary>
        internal void ResetClickCount() =>
            Click(new Point(_scene.Window.Bounds.Width - 3, _scene.Window.Bounds.Height - 3));

        private void Click(Point point)
        {
            _scene.Window.MouseMove(point);
            _scene.Window.MouseDown(point, MouseButton.Left);
            _scene.Window.MouseUp(point, MouseButton.Left);
        }

        /// <summary>树里展开着的节点，自上而下。</summary>
        internal void AssertExpanded(params string[] expected)
        {
            var actual = Nodes(Root()).Where(node => node.IsExpanded).Select(KeyOf).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"展开的节点应是 [{string.Join(", ", expected)}]，实际是 [{string.Join(", ", actual)}]");
        }

        /// <summary>行列表（显示顺序）逐项等于给定的节点。</summary>
        internal void AssertRows(params string[] expected)
        {
            var actual = Tree.Items.Cast<object?>().Select(KeyOf).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"行列表应是 [{string.Join(", ", expected)}]，实际是 [{string.Join(", ", actual)}]");
        }

        internal void AssertFocusedAndSelected(string key)
        {
            Assert.Equal(key, Focused);
            Assert.Same(Node(key), Tree.SelectedItem);
        }

        internal Window Window => _scene.Window;

        internal string PathTo(params string[] parts) => _scene.PathTo(parts);

        /// <summary>键盘焦点所在的数据节点；焦点不在任何行上（含已清空）时为 null。</summary>
        internal DirectoryTreeItem? FocusedItem => NavigationTests.FocusedItem(Tree, Window);

        /// <summary>键盘焦点所在的元素；焦点已清空时为 null。</summary>
        internal Control? KeyboardFocusedElement => Window.FocusManager?.GetFocusedElement() as Control;

        /// <summary>跑完排队的作业并布局一轮。</summary>
        internal void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Tree.UpdateLayout();
        }

        /// <summary>面板里为这个节点生成的行容器：已实现的和为回归点留着的都在内。</summary>
        internal TreeViewItem[] ContainersOf(string key) => ContainersOf(Node(key));

        internal TreeViewItem[] ContainersOf(DirectoryTreeItem node) =>
            RowContainers().Where(row => ReferenceEquals(Tree.ItemOf(row), node)).ToArray();

        /// <summary>树的 Tab 回归点（面板靠它决定给哪一行留容器）不悬空：要么没有，要么是面板里现存的行容器。</summary>
        internal void AssertReturnPointIsCurrent()
        {
            var target = KeyboardNavigation.GetTabOnceActiveElement(Tree);
            Assert.True(target is null || RowContainers().Any(row => ReferenceEquals(row, target)),
                $"树的回归点应是空或面板里现存的行容器，实际是 {target?.GetType().Name ?? "null"}");
        }

        /// <summary>面板里的行容器个个对应行列表里还在的行，同一行不会有两个容器。</summary>
        internal void AssertEveryRowContainerIsCurrent()
        {
            var rows = Tree.Items.Cast<object?>().ToArray();
            var items = RowContainers().Select(Tree.ItemOf).ToArray();
            Assert.True(items.All(item => item is not null && rows.Any(row => ReferenceEquals(row, item))),
                "面板里的行容器应个个对应行列表里还在的行");
            Assert.Equal(items.Length, new HashSet<object?>(items, ReferenceEqualityComparer.Instance).Count);
        }

        /// <summary>虚拟面板里的行容器。</summary>
        private TreeViewItem[] RowContainers() =>
            Tree.GetVisualDescendants().OfType<VirtualizingStackPanel>().Single().Children.OfType<TreeViewItem>().ToArray();

        /// <summary>滚动偏移（像素）。</summary>
        internal double OffsetY => _scene.Scroll.Offset.Y;

        /// <summary>树的 Tab 回归点（面板留着不回收的那一行所指的容器）；为空时为 null。</summary>
        internal Control? ReturnPoint => KeyboardNavigation.GetTabOnceActiveElement(Tree) as Control;

        /// <summary>这一行的表头在可视树里，并且至少有一部分落在视口内。</summary>
        internal bool IsRowInViewport(string key) =>
            Tree.ContainerOf(Node(key)) is TreeViewItem row
            && HeaderBounds(row) is { } header && header.Bottom > 0 && header.Top < ScrollViewport().Bounds.Height;

        /// <summary>这一行的表头完整落在视口里（行容器与表头都已生成）。</summary>
        internal bool IsRowHeaderFullyVisible(string key) =>
            Tree.ContainerOf(Node(key)) is TreeViewItem row
            && HeaderBounds(row) is { } header && header.Top >= -0.5 && header.Bottom <= ScrollViewport().Bounds.Height + 0.5;

        /// <summary>这一行的表头完整落在视口里。</summary>
        internal void AssertRowHeaderFullyVisible(string key)
        {
            var row = Tree.ContainerOf(Node(key)) as TreeViewItem;
            Assert.True(row is not null, $"行 {key} 应已生成容器");
            var bounds = HeaderBounds(row!);
            Assert.True(bounds is not null, $"行 {key} 应已生成表头");
            var header = bounds!.Value;
            double height = ScrollViewport().Bounds.Height;
            Assert.True(header.Top >= -0.5 && header.Bottom <= height + 0.5,
                $"行 {key} 的表头应在视口内：表头 {header.Top:F0}–{header.Bottom:F0}，视口 0–{height:F0}，偏移 {OffsetY:F0}");
        }

        /// <summary>聚焦行的表头完整落在视口里。</summary>
        internal void AssertFocusedHeaderVisible() => AssertFocusedHeaderFlushWithViewportEdge(bottom: true, flush: false);

        /// <summary>
        /// 聚焦行的表头完整落在视口里；<paramref name="flush"/> 为 true 时还要求它贴着视口的底边（<paramref name="bottom"/>，向下走来）
        /// 或顶边（向上走来）：只滚了露出它必要的量。
        /// </summary>
        internal void AssertFocusedHeaderFlushWithViewportEdge(bool bottom, bool flush = true)
        {
            var row = Assert.IsAssignableFrom<TreeViewItem>(Tree.ContainerOf(
                Assert.IsType<DirectoryTreeItem>(NavigationTests.FocusedItem(Tree, _scene.Window))));
            var bounds = HeaderBounds(row);
            Assert.True(bounds is not null, "聚焦行应已生成容器和表头");
            var header = bounds.Value;
            double height = ScrollViewport().Bounds.Height;
            string detail = $"表头 {header.Top:F0}–{header.Bottom:F0}，视口 0–{height:F0}，偏移 {OffsetY:F0}";
            Assert.True(header.Top >= -0.5 && header.Bottom <= height + 0.5, $"聚焦行的表头应在视口内：{detail}");
            if (flush)
            {
                double gap = bottom ? header.Bottom - height : header.Top;
                Assert.True(Math.Abs(gap) <= 0.5, bottom ? $"聚焦行的表头应贴着视口底边：{detail}" : $"聚焦行的表头应贴着视口顶边：{detail}");
            }
        }

        /// <summary>表头（模板里的 PART_Header）相对滚动视口的位置；容器被撤掉或表头还没生成时为 null。</summary>
        private Rect? HeaderBounds(TreeViewItem row)
        {
            var header = row.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == "PART_Header");
            var top = header?.TranslatePoint(default, ScrollViewport())?.Y;
            return header is null || top is null ? null : new Rect(0, top.Value, header.Bounds.Width, header.Bounds.Height);
        }

        /// <summary>鼠标滚轮一格一格地向上（<paramref name="up"/>）或向下滚，直到偏移过了 <paramref name="until"/>（到头时停住）。</summary>
        internal void ScrollWheel(bool up, double until)
        {
            var point = Tree.TranslatePoint(new Point(Tree.Bounds.Width / 2, Tree.Bounds.Height / 2), _scene.Window)!.Value;
            _scene.Window.MouseMove(point);
            for (var notch = 0; notch < 200 && (up ? OffsetY > until : OffsetY < until); notch++)
            {
                _scene.Window.MouseWheel(point, new Vector(0, up ? 1 : -1));
                Dispatcher.UIThread.RunJobs();
                Tree.UpdateLayout();
            }
        }

        private ScrollContentPresenter ScrollViewport() =>
            Tree.GetVisualDescendants().OfType<ScrollContentPresenter>().First();

        private DirectoryTreeItem Root() =>
            Assert.Single(Tree.Items.Cast<object?>().OfType<DirectoryTreeItem>(), node => node.Parent is null);

        /// <summary>根下唯一的驱动器节点。</summary>
        private DirectoryTreeItem DriveNode() =>
            Assert.Single(Root().Children.OfType<DirectoryTreeItem>(), node => node.IsDrive);

        /// <summary>数据项在文档里的名字：根是 computer，驱动器是 drive，其余节点是相对驱动器的路径；占位行照实描述。</summary>
        internal string KeyOfForProbe(object? item) => KeyOf(item);

        private string KeyOf(object? item)
        {
            if (item is not DirectoryTreeItem node)
                return item is DirectoryTreePlaceholder placeholder ? $"「{placeholder.Text}」" : item?.ToString() ?? "null";
            if (node.Parent is null)
                return Computer;
            if (node.IsDrive)
                return Drive;
            var names = new List<string>();
            for (var current = node; current is { IsDrive: false, Parent: { } parent }; current = parent)
                names.Insert(0, current.Name);
            return string.Join('/', names);
        }

        public void Dispose() => _scene.Dispose();
    }

    /// <summary>先序遍历数据子树（不含占位行）。</summary>
    private static IEnumerable<DirectoryTreeItem> Nodes(DirectoryTreeItem node)
    {
        yield return node;
        foreach (var child in node.Children.OfType<DirectoryTreeItem>())
            foreach (var descendant in Nodes(child))
                yield return descendant;
    }
}
