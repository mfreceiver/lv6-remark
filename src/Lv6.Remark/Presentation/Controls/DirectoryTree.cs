using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>可浏览的逻辑驱动器及其卷标。</summary>
internal sealed record BrowserDrive(string Path, string Label);

/// <summary>提供目录树可浏览的逻辑驱动器。</summary>
internal interface IDriveProvider
{
    IReadOnlyList<BrowserDrive> GetDrives();
    BrowserDrive? GetLocationDrive(string directory) => null;
}

internal sealed class SystemDriveProvider : IDriveProvider
{
    public IReadOnlyList<BrowserDrive> GetDrives() => ReadDrives(DriveInfo.GetDrives(), drive =>
        drive.DriveType is (DriveType.Fixed or DriveType.Removable) && drive.IsReady
            ? new BrowserDrive(drive.RootDirectory.FullName, drive.VolumeLabel)
            : null);

    public BrowserDrive? GetLocationDrive(string directory) =>
        OperatingSystem.IsWindows() && Path.GetPathRoot(directory) is { Length: > 0 } path
            ? new BrowserDrive(path, string.Empty) : null;

    internal static IReadOnlyList<BrowserDrive> ReadDrives<T>(IEnumerable<T> drives, Func<T, BrowserDrive?> readDrive)
    {
        var result = new List<BrowserDrive>();
        foreach (var drive in drives)
        {
            try
            {
                if (readDrive(drive) is { } readable)
                    result.Add(readable);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                EditorServices.ReportWarning(nameof(SystemDriveProvider), Strings.Browser_DriveSkipped, ex);
            }
        }
        return result;
    }
}
/// <summary>按需展开目录并定位当前文件夹的树控件。</summary>
/// <remarks>
/// 数据驱动的扁平虚拟化树（D119）。目录信息、展开状态与子节点集合由 <see cref="DirectoryTreeItem"/> 数据节点持有；
/// 树的项源是一份按显示顺序排好的行列表（<see cref="RowList"/>）：收录根节点，以及每个已展开节点紧随其行之后的子节点
/// （子目录节点，或「加载中」「无法读取」占位）。整棵树只有一个 <see cref="VirtualizingStackPanel"/>，
/// 只为落入视口的行生成行容器（框架的 <see cref="TreeViewItem"/>），所以定位与退出的耗时不随同级目录数增长；
/// 节点的展开、折叠与子节点增删都在这里换算成行列表的增删。
/// <para>
/// 握着键盘焦点的行滚出视口时不能回收：<see cref="VirtualizingStackPanel"/> 只留着一个容器不回收，
/// 就是树的 Tab 回归点（<see cref="KeyboardNavigation.TabOnceActiveElementProperty"/>）所指的那一个。所以焦点落到哪一行，
/// 回归点就跟到哪一行；焦点还在行上时，框架因选区锚点变化改写回归点的动作一律不生效（改写的那一刻面板就会回收这一行）。
/// 焦点离开行之后回归点回到框架最后写的值，面板随即撤下它留着的那一行；行本身要离开列表之前先撤回归点。
/// </para>
/// </remarks>
public sealed class DirectoryTree : TreeView, ICustomKeyboardNavigation
{
    private readonly RowList _rows = new();
    private readonly RowWidths _widths = new();
    private readonly ConditionalWeakTable<Control, RowParts> _rowParts = new();
    private IDriveProvider _driveProvider = new SystemDriveProvider();
    private DirectoryTreeItem? _root;
    private CancellationTokenSource? _rootLoad;

    /// <summary>
    /// 连续追加的定位提示：节点、刚追加的子节点序号、那时的行末序号。目录枚举逐个追加子节点，
    /// 下一个子节点的行就落在行末，不必每次重新查节点、数前面的兄弟；其余任何行改动都让它作废。
    /// </summary>
    private (DirectoryTreeItem Node, int ChildIndex, int RowEnd)? _appendHint;

    /// <summary>树还没挂进可视树就完成定位时留下的收尾，挂进去之后执行。</summary>
    private RevealRequest? _pendingReveal;

    private int _locationRequest;
    private bool _syncingContainer;
    private bool _horizontalRevealPending;
    private bool _realizingRow;

    /// <summary>定位收尾时实现目标行的最多尝试次数：每次布局之后重试一次，面板完成首次布局后就能实现容器。</summary>
    private const int MaxRevealAttempts = 4;

    /// <summary>正在撤回归点：这期间回归点不加强制转换，写什么就是什么。</summary>
    private bool _releasingTabOnce;

    static DirectoryTree()
    {
        // 面板按回归点决定留着哪一行。焦点还在行上时把写进来的值换成这一行的容器：
        // 焦点所在行本来就是回归点，值不变就不会通知面板，面板也就不会把这一行回收掉。
        KeyboardNavigation.TabOnceActiveElementProperty.OverrideMetadata<DirectoryTree>(
            new StyledPropertyMetadata<IInputElement?>(coerce: (owner, value) =>
                owner is DirectoryTree tree ? tree.TabOnceTarget(value) : value));
    }

    /// <summary>创建目录树并接管目录节点的方向键和 Enter。</summary>
    public DirectoryTree()
    {
        // 选中项变化时框架会自己把它滚进视口，而这里的方向键已经按「刚够露出目标行」滚过了；
        // 再滚一次会把目标行直接滚到底边，所以关掉，滚动只由定位与方向键负责。
        AutoScrollToSelectedItem = false;
        AddHandler(KeyDownEvent, OnDirectoryKeyDown, RoutingStrategies.Tunnel);
        AddHandler(DoubleTappedEvent, OnHeaderDoubleTapped);
        AddHandler(TreeViewItem.ExpandedEvent, OnContainerExpandedChanged);
        AddHandler(TreeViewItem.CollapsedEvent, OnContainerExpandedChanged);
        // 行是扁平列表：模板只画表头，不给行挂子项视图，子节点各自的行由同一个虚拟面板生成。
        ItemTemplate = new FuncDataTemplate<object?>(_ => true, BuildHeader);
        _rows.CollectionChanged += _widths.RowsChanged;
        ItemsSource = _rows;
        // 行是扁平列表，由一个虚拟面板统一排布；主题没有给树指定面板，不设的话会落到不虚拟化的 StackPanel。
        ItemsPanel = new FuncTemplate<Panel?>(() =>
        {
            var panel = new DirectoryPanel(this);
            panel.AddHandler(RequestBringIntoViewEvent, OnRowBringIntoView);
            return panel;
        });
        SizeChanged += (_, _) => RequestHorizontalReveal();
    }

    protected override Type StyleKeyOverride => typeof(TreeView);

    internal event Action<string>? DirectoryInvoked;
    internal event Action<string, IReadOnlyList<string>>? DirectoryChildrenLoaded;

    internal void SetDriveProvider(IDriveProvider driveProvider) => _driveProvider = driveProvider;

    internal IReadOnlyList<string>? GetDirectChildDirectories(string directory)
    {
        if (SelectedItem is DirectoryTreeItem { ChildrenLoaded: true, DirectoryPath: { } path } current &&
            ImageSessionService.SamePath(path, directory))
        {
            return current.Children
                .OfType<DirectoryTreeItem>()
                .Where(child => child.DirectoryPath is not null)
                .Select(child => child.DirectoryPath!)
                .ToArray();
        }

        return null;
    }

    private void OnNodeChildrenLoaded(DirectoryTreeItem node, IReadOnlyList<string> children)
    {
        if (node.DirectoryPath is { } path)
        {
            DirectoryChildrenLoaded?.Invoke(path, children);
        }
    }

    /// <summary>
    /// 定位收尾要用的现场：选中的目标（没有则为 null，此时要收尾的是根行）、要实现出来并带入视口的行
    /// （有目标时就是目标，否则是根节点）、是否把焦点还回去、所属请求。
    /// </summary>
    private readonly record struct RevealRequest(DirectoryTreeItem? Current, DirectoryTreeItem Target, bool RestoreFocus, int Request);

    internal async Task ShowLocationAsync(string directory, bool reload = false, FileObjectId? directoryId = null)
    {
        int request = ++_locationRequest;
        bool restoreFocus = reload && IsKeyboardFocusWithin;
        bool restoreSelectedExpanded = reload &&
            directory.Length > 0 &&
            SelectedItem is DirectoryTreeItem { IsExpanded: true, DirectoryPath: { } prevPath } &&
            ImageSessionService.SamePath(prevPath, directory);
        if (reload || _root is null)
        {
            bool expanded = _root?.IsExpanded ?? false;
            Clear();
            _rootLoad = new CancellationTokenSource();
            _root = new DirectoryTreeItem(null, Strings.Browser_Computer, _rootLoad.Token,
                OnNodeExpandedChanged, OnChildrenChanged, _driveProvider, childrenLoaded: OnNodeChildrenLoaded);
            _appendHint = null;
            _rows.Reset([_root]);
            _root.IsExpanded = expanded;
        }

        var root = _root;
        var current = directory.Length == 0 ? null : await FindDirectoryAsync(root, directory, request);
        if (request != _locationRequest)
            return;

        if (current is not null && directoryId.HasValue)
            current.DirectoryId = directoryId;

        if (restoreSelectedExpanded && current is not null)
        {
            current.IsExpanded = true;
            await current.LoadChildrenAsync();
            if (request != _locationRequest)
                return;
        }

        SelectedItem = current;
        if (current is null && !restoreFocus)
            return;

        Dispatcher.UIThread.Post(() => Reveal(new(current, current ?? root, restoreFocus, request), MaxRevealAttempts),
            DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 定位收尾：把目标行滚进视口；刷新前焦点在树里的话再还给目标行。面板尚未完成首次布局时实现不出容器，
    /// 留到下一次布局后再试，<see cref="MaxRevealAttempts"/> 次内仍未实现就放弃（选择已经落到位）。
    /// </summary>
    private void Reveal(RevealRequest reveal, int attempts)
    {
        if (reveal.Request != _locationRequest || !ReferenceEquals(SelectedItem, reveal.Current))
            return;
        if (VisualRoot is null)
        {
            _pendingReveal = reveal;
            return;
        }

        if (RealizeRow(reveal.Target) is not { } row)
        {
            if (attempts > 1)
                Dispatcher.UIThread.Post(() => Reveal(reveal, attempts - 1), DispatcherPriority.Loaded);
            return;
        }

        if (reveal.RestoreFocus && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null or DirectoryTree)
            FocusRow(row);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_pendingReveal is { } pending)
        {
            _pendingReveal = null;
            Dispatcher.UIThread.Post(() => Reveal(pending, MaxRevealAttempts), DispatcherPriority.Loaded);
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        // TreeView.OnGotFocus 不调基类，漏了 ItemsControl 那句「焦点落在哪个容器上，回归点就记到它上面」；这里补上。
        if (RowOf(e.Source) is { } row)
            KeyboardNavigation.SetTabOnceActiveElement(this, row);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        // 焦点离开这一行之后不再钉住：按现在的附加值重算一次，回到框架最后写的值，面板随即撤下它留着的那一行。
        if (RowOf(e.Source) is not null)
            CoerceValue(KeyboardNavigation.TabOnceActiveElementProperty);
    }

    /// <summary>回归点该取的值：有行握着键盘焦点时恒为那一行的容器，否则是写进来的值。</summary>
    private IInputElement? TabOnceTarget(IInputElement? value) =>
        !_releasingTabOnce && RowOf(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()) is { } row ? row : value;

    /// <summary>
    /// 程序化改选中项（业务代码直接给 <see cref="TreeView.SelectedItem"/> 赋值）：容器模型时代框架按
    /// <c>AutoScrollToSelectedItem</c> 把选中的行带入视口，扁平列表里选中的行可能还没有容器、框架也不会为它
    /// 做任何事（这个属性在构造函数里关掉了，见那里的注释）。所以由树自己实现目标行并带入视口，滚动规则与旧版
    /// 相同：只滚到表头刚够露出。方向键与鼠标点选时目标行本来就握着焦点、行已实现，定位另有收尾，都不在这里滚第二遍。
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedItemProperty && change.GetNewValue<object?>() is DirectoryTreeItem item)
        {
            RevealSelection(item);
            RequestHorizontalReveal();
        }
    }

    /// <summary>选中项换了、焦点又不在它上面时，把它实现出来并带入视口；焦点已经在目标行上时不重复滚。</summary>
    private void RevealSelection(DirectoryTreeItem item)
    {
        if (RowOf(TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement()) is { } focused &&
            ReferenceEquals(ItemOf(focused), item))
            return;

        RealizeRow(item);
    }

    /// <summary>
    /// 经过行时框架已把带入请求改写成整个表头，短行的底色也会延伸到最宽行末端。
    /// 在请求到达滚动视口前把横向范围收成视口内的一点，原样保留纵向范围。
    /// 只给当前行安排横向定位，焦点经过别的行不打断手动横滚。
    /// </summary>
    private void OnRowBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        if (e.TargetObject is not Visual target ||
            Presenter?.FindAncestorOfType<ScrollContentPresenter>() is not { CanHorizontallyScroll: true } view ||
            view.TranslatePoint(new Point(view.Viewport.Width / 2, 0), target) is not { } center)
            return;

        e.TargetRect = new Rect(center.X, e.TargetRect.Y, 0, e.TargetRect.Height);
        if (!_realizingRow && RowOf(target)?.DataContext is DirectoryTreeItem node && ReferenceEquals(node, SelectedItem))
            RequestHorizontalReveal();
    }

    /// <summary>合并同一轮布局里的请求，读取布局后的视口和本轮行度量。滚动本身不触发定位。</summary>
    internal void RequestHorizontalReveal()
    {
        if (_horizontalRevealPending || SelectedItem is null)
            return;

        _horizontalRevealPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _horizontalRevealPending = false;
            if (!IsEffectivelyVisible || SelectedItem is not DirectoryTreeItem item ||
                !_widths.TryGetRange(item, out var range) ||
                Presenter?.FindAncestorOfType<ScrollViewer>() is not { Viewport.Width: > 0 } scroll)
                return;

            double width = scroll.Viewport.Width;
            double offset = range.NearestOffset(scroll.Offset.X, width);
            offset = Math.Clamp(offset, 0, Math.Max(0, scroll.Extent.Width - width));
            if (offset != scroll.Offset.X)
                scroll.Offset = scroll.Offset.WithX(offset);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>焦点事件（或焦点）的来源所在的行容器；不是本树的行则为 null。</summary>
    private TreeViewItem? RowOf(object? source) =>
        source is Visual visual &&
        visual.FindAncestorOfType<TreeViewItem>(includeSelf: true) is { } row &&
        ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(row), this) ? row : null;

    /// <summary>
    /// 回归点指着要删的行时先把回归点撤掉。行还在列表里时面板认得这个容器，撤回归点会连带把它从面板里取下来
    /// （它握着焦点的话焦点随之清掉，与任何被移除的聚焦控件一样）；等行删掉之后再撤，面板已经不认得它，
    /// 容器会留在面板里却不再参与布局。焦点还在这一行上时回归点是被钉住的，所以要先放开钉住再撤。
    /// </summary>
    private void ReleaseTabOnceRow(int index, int count)
    {
        if (KeyboardNavigation.GetTabOnceActiveElement(this) is not Control container || ItemOf(container) is not { } item)
            return;
        for (int i = index; i < index + count; i++)
        {
            if (!ReferenceEquals(_rows[i], item))
                continue;
            _releasingTabOnce = true;
            try
            {
                KeyboardNavigation.SetTabOnceActiveElement(this, null);
            }
            finally
            {
                _releasingTabOnce = false;
            }
            return;
        }
    }

    private async Task<DirectoryTreeItem?> FindDirectoryAsync(DirectoryTreeItem root, string directory, int request)
    {
        root.IsExpanded = true;
        await root.LoadChildrenAsync();
        if (request != _locationRequest)
            return null;

        var current = root.Children.OfType<DirectoryTreeItem>()
            .OrderByDescending(item => item.DirectoryPath!.Length)
            .FirstOrDefault(item => IsUnderDrive(item.DirectoryPath!, directory));
        if (current is null && _driveProvider.GetLocationDrive(directory) is { } drive)
        {
            string locationDrivePath = Path.TrimEndingDirectorySeparator(drive.Path);
            var driveId = await Task.Run(() => FileObjectId.Read(locationDrivePath), _rootLoad!.Token);
            if (request != _locationRequest)
                return null;
            current = root.AddLocationChild(locationDrivePath, drive.Path, driveId);
        }
        if (current?.DirectoryPath is not { } drivePath)
            return null;

        string remaining = Path.GetRelativePath(drivePath, directory);
        if (remaining == ".")
            return current;

        string path = drivePath;
        foreach (string part in remaining.Split(Path.DirectorySeparatorChar))
        {
            current.IsExpanded = true;
            await current.LoadChildrenAsync();
            if (request != _locationRequest)
                return null;

            path = Path.Combine(path, part);
            current = await current.FindLocationChildAsync(path);
            if (request != _locationRequest || current is null)
                return null;
        }
        return current;
    }

    private static bool IsUnderDrive(string drivePath, string directory)
    {
        string relative = Path.GetRelativePath(drivePath, directory);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal void Close()
    {
        ++_locationRequest;
        Clear();
    }

    private void Clear()
    {
        _rootLoad?.Cancel();
        _rootLoad?.Dispose();
        _rootLoad = null;
        _root = null;
        _pendingReveal = null;
        SelectedItem = null;
        _appendHint = null;
        ReleaseTabOnceRow(0, _rows.Count);
        _rows.Reset([]);
    }

    /// <summary>生成与容器模型时代逐项相同的表头：图标加名称，提示为目录路径。</summary>
    private static Control BuildHeader(object? item)
    {
        if (item is not DirectoryTreeItem node)
            return new TextBlock { Text = (item as DirectoryTreePlaceholder)?.Text ?? item?.ToString() };

        var icon = node.DirectoryPath is null ? "Icon_Computer" : node.IsDrive ? "Icon_Drive" : "Icon_Folder";
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 6,
            Children =
            {
                new AppIcon { Data = EditorIcons.GetGeometry(icon), Classes = { "small-icon" } },
                new TextBlock
                {
                    [Grid.ColumnProperty] = 1, Text = node.Name,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        ToolTip.SetTip(header, node.DirectoryPath is null || node.IsDrive ? node.Name : node.DirectoryPath);
        return header;
    }

    /// <summary>
    /// 容器准备（含回收复用）时先与上一个数据项切断关系，再由基类按新数据项准备。回收容器的行可能带过选中值；
    /// 留着的话基类会按它改写选择，所以趁容器尚未实现（改动不会回传选择）时清掉。
    /// </summary>
    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        container.ClearValue(SelectingItemsControl.IsSelectedProperty);
        base.PrepareContainerForItemOverride(container, item, index);
    }

    /// <summary>
    /// 行容器就是框架的 <see cref="TreeViewItem"/>，不派生子类：套上模板时框架会通知（<see cref="TemplatedControl.TemplateApplied"/>），
    /// 树据此取模板部件（<see cref="RowParts"/>）。
    /// </summary>
    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey)
    {
        var container = new TreeViewItem();
        container.TemplateApplied += OnRowTemplateApplied;
        return container;
    }

    /// <summary>
    /// 容器实现（含回收复用）时从数据节点同步容器状态。Avalonia 不会把 <see cref="TreeViewItem.IsExpanded"/>
    /// 同步到数据项，回收容器的展开状态也会残留，所以每次都重新同步。
    /// </summary>
    protected override void ContainerForItemPreparedOverride(Control container, object? item, int index)
    {
        if (container is TreeViewItem row)
        {
            AutomationProperties.SetName(row, (item as DirectoryTreeItem)?.Name);
            row.SetCurrentValue(IsEnabledProperty, item is DirectoryTreeItem);
            row.SetCurrentValue(InputElement.FocusableProperty, item is DirectoryTreeItem);
            _syncingContainer = true;
            try { row.SetCurrentValue(TreeViewItem.IsExpandedProperty, item is DirectoryTreeItem { IsExpanded: true }); }
            finally { _syncingContainer = false; }
            SyncRowVisuals(row, item);
        }
        base.ContainerForItemPreparedOverride(container, item, index);
    }

    private void OnRowTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        var container = (Control)sender!;
        _rowParts.AddOrUpdate(container, new RowParts(e.NameScope));
        // 套模板发生在容器刚创建、面板把它登记进已实现列表之前，按下标反查不到数据项；
        // 框架在准备阶段已经把数据项设给容器（ItemsControl.PrepareContainerForItem），这里用它。
        SyncRowVisuals(container, container.DataContext);
    }

    /// <summary>
    /// 按容器当前的数据项同步行外观，数据项由调用方给出：容器准备与套模板都发生在面板把它登记进已实现列表之前，
    /// 这时 <see cref="ItemOf"/> 的下标反查得到 null（回收复用的行会因此按深度 0 画）。
    /// 新建的容器在准备阶段还没套模板，没有部件可同步，留给套模板时的通知；回收复用的容器模板已在，准备阶段直接同步。
    /// </summary>
    private void SyncRowVisuals(Control container, object? item)
    {
        if (!_rowParts.TryGetValue(container, out var parts))
            return;

        // 两个资源取自 Fluent 主题（TreeViewItem.xaml）；取不到时用它给出的默认值。
        double chevronSize = container.TryFindResource("TreeViewItemExpandCollapseChevronSize", out object? sizeValue) &&
                             sizeValue is double s ? s : 12;
        parts.SyncVisuals(DepthOf(item), item is DirectoryTreeItem { Children.Count: > 0 }, Indent(container), chevronSize);
    }

    private static double Indent(Control row) =>
        row.TryFindResource("TreeViewItemIndent", out object? value) && value is double indent ? indent : 16;

    /// <summary>一项数据的深度：目录节点是它的父链长度（根为 0）；占位行是所属节点的子项，比所属节点深一级。</summary>
    private static int DepthOf(object? item)
    {
        int depth = 0;
        for (DirectoryTreeItem? node = item as DirectoryTreeItem ?? (item as DirectoryTreePlaceholder)?.Owner;
             node is not null; node = node.Parent)
            depth++;
        return item is DirectoryTreePlaceholder ? depth : depth - 1;
    }

    /// <summary>一项数据挂在上面的节点：目录节点挂在其父节点下，占位行挂在所属节点下。</summary>
    private static DirectoryTreeItem? ParentOf(object? item) =>
        item is DirectoryTreeItem node ? node.Parent : (item as DirectoryTreePlaceholder)?.Owner;

    /// <summary>用户经容器展开或折叠某一行时，把容器状态写回数据节点；展开会触发子目录加载。</summary>
    private void OnContainerExpandedChanged(object? sender, RoutedEventArgs e)
    {
        if (!_syncingContainer && e.Source is Control source && ItemOf(source) is DirectoryTreeItem node)
            node.IsExpanded = e.RoutedEvent == TreeViewItem.ExpandedEvent;
    }

    /// <summary>
    /// 节点展开状态变化：它的行在列表里时，把子树各行插进来或摘出去（行不在列表里说明祖先折叠着，
    /// 等祖先行回来时由 <see cref="RowsOf"/> 一并补上）；已实现的容器同步展开状态，展开会触发子目录加载。
    /// </summary>
    private void OnNodeExpandedChanged(DirectoryTreeItem node)
    {
        int index = _rows.IndexOf(node);
        if (index >= 0)
        {
            if (node.IsExpanded)
                InsertRows(index + 1, ChildRows(node));
            else
                RemoveRows(index + 1, DescendantCount(node, index + 1));
        }

        if (TreeContainerFromItem(node) is { } container)
            container.SetCurrentValue(TreeViewItem.IsExpandedProperty, node.IsExpanded);
        if (node.IsExpanded)
            _ = node.LoadChildrenAsync();
        RequestHorizontalReveal();
    }

    /// <summary>节点的子节点集合变化时换算成行的增删；节点折叠着时子节点不占行。</summary>
    private void OnChildrenChanged(DirectoryTreeItem node, NotifyCollectionChangedEventArgs e)
    {
        // 子节点被删掉、换掉或整体重置后，随之离开树的节点（连同各自的后代）退出选中。它们可能因为祖先折叠着而没有行，
        // 所以不分节点是否展开，先于行的增删处理。
        if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Reset)
            DropDetachedSelection();

        if (!node.IsExpanded)
            return;

        var added = e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace
            ? RowsOf(e.NewItems![0])
            : null;

        // 目录枚举逐个追加子节点：连续追加时上一次的行末就是这次的位置，不必重新查节点、数前面的兄弟。
        if (added is not null && e.Action == NotifyCollectionChangedAction.Add && _appendHint is { } sequence &&
            ReferenceEquals(sequence.Node, node) && sequence.ChildIndex + 1 == e.NewStartingIndex)
        {
            InsertRows(sequence.RowEnd, added);
            _appendHint = (node, e.NewStartingIndex, sequence.RowEnd + added.Count);
        }
        else if (_rows.IndexOf(node) + 1 is var first && first > 0)
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    int appended = first + RowsBefore(node, e.NewStartingIndex);
                    InsertRows(appended, added!);
                    _appendHint = (node, e.NewStartingIndex, appended + added!.Count);
                    break;
                case NotifyCollectionChangedAction.Remove:
                    RemoveRows(first + RowsBefore(node, e.OldStartingIndex), RowsOf(e.OldItems![0]).Count);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    int replaced = first + RowsBefore(node, e.NewStartingIndex);
                    RemoveRows(replaced, RowsOf(e.OldItems![0]).Count);
                    InsertRows(replaced, added!);
                    break;
                case NotifyCollectionChangedAction.Move:
                    // 事件到达时集合已经是新顺序：新位置取 e.NewStartingIndex，旧位置不能在集合上重数——
                    // 向前移时新位置前面的兄弟里混着被移动的节点自己，会把它的行也算进去，删到后面的兄弟上。
                    // 行列表还是旧顺序，被移动节点的行在哪儿直接去行列表里查。
                    var moved = RowsOf(e.OldItems![0]);
                    RemoveRows(_rows.IndexOf(moved[0]!), moved.Count);
                    InsertRows(first + RowsBefore(node, e.NewStartingIndex), moved);
                    break;
                case NotifyCollectionChangedAction.Reset:
                    // 旧子节点已经不在集合里，只留有一条指回这个节点的父链：按它找出列表里残留的后代行。
                    RemoveRows(first, DescendantCount(node, first));
                    break;
            }
        }

        // 子节点数决定这一行有没有展开器：占位换成真实子目录、或加载完发现没有子目录时，已实现的行要跟着改。
        if (TreeContainerFromItem(node) is { } container)
            SyncRowVisuals(container, node);
    }

    /// <summary>一项数据占的行：它自己，加上它展开着的后代的行。</summary>
    private static List<object?> RowsOf(object? item)
    {
        var rows = new List<object?> { item };
        if (item is DirectoryTreeItem { IsExpanded: true } node)
        {
            foreach (var child in node.Children)
                rows.AddRange(RowsOf(child));
        }
        return rows;
    }

    /// <summary>节点各个子节点占的行，按显示顺序首尾相接。</summary>
    private static List<object?> ChildRows(DirectoryTreeItem node)
    {
        var rows = new List<object?>();
        foreach (var child in node.Children)
            rows.AddRange(RowsOf(child));
        return rows;
    }

    /// <summary>节点前 <paramref name="childIndex"/> 个子节点占的行数。</summary>
    private static int RowsBefore(DirectoryTreeItem node, int childIndex)
    {
        int rows = 0;
        for (int i = 0; i < childIndex; i++)
            rows += RowsOf(node.Children[i]).Count;
        return rows;
    }

    /// <summary>从 <paramref name="first"/> 起连续属于 <paramref name="node"/> 后代的行数。</summary>
    private int DescendantCount(DirectoryTreeItem node, int first)
    {
        int count = 0;
        while (first + count < _rows.Count && IsUnder(_rows[first + count], node))
            count++;
        return count;
    }

    private static bool IsUnder(object? row, DirectoryTreeItem node)
    {
        for (DirectoryTreeItem? parent = ParentOf(row); parent is not null; parent = parent.Parent)
            if (ReferenceEquals(parent, node))
                return true;
        return false;
    }

    private void InsertRows(int index, List<object?> rows)
    {
        _appendHint = null;
        _rows.InsertRange(index, rows);
    }

    private void RemoveRows(int index, int count)
    {
        if (count <= 0)
            return;
        _appendHint = null;
        var selected = SelectedItems.Cast<object?>().ToArray();
        ReleaseTabOnceRow(index, count);
        _rows.RemoveRange(index, count);
        RestoreSelection(selected);
    }

    /// <summary>
    /// 行离开行列表时 Avalonia 把它们从选中集合里去掉。折叠与挪动只是让行暂时离开，数据还挂在树上：容器模型的树在这种情况下
    /// 选中不变，这里把选中按原来的相对顺序放回去，行回到列表时由基类在容器准备阶段按当前选中标记。已经不在树上的
    /// （随父节点一起删掉）不再放回。多选模式下不能经 <see cref="SelectedItem"/> 恢复：它的 setter 是单选语义，会先清掉其余选中项。
    /// </summary>
    private void RestoreSelection(object?[] selected)
    {
        for (int i = 0; i < selected.Length; i++)
        {
            var item = selected[i];
            if (item is null || SelectedItems.Contains(item) || !IsInTree(item))
                continue;

            int at = 0;
            for (int j = 0; j < i; j++)
                if (SelectedItems.Contains(selected[j]))
                    at++;
            SelectedItems.Insert(at, item);
        }
    }

    /// <summary>把已经不在树上的项从选中集合里去掉。</summary>
    private void DropDetachedSelection()
    {
        for (int i = SelectedItems.Count - 1; i >= 0; i--)
            if (!IsInTree(SelectedItems[i]))
                SelectedItems.RemoveAt(i);
    }

    /// <summary>一项数据是否还挂在树上：它和它的每一级祖先都还在各自父节点的子节点集合里，顶上是当前的根。</summary>
    private bool IsInTree(object? item)
    {
        var current = item;
        while (true)
        {
            if (ReferenceEquals(current, _root))
                return true;
            if (current is null)
                return false;

            // 这一项挂在哪个节点的子节点集合里；不挂在任何集合里的是根节点（或已经离开树的东西）。
            var (owner, children) = current switch
            {
                DirectoryTreeItem node => (node.Parent, node.Parent?.Children),
                DirectoryTreePlaceholder placeholder => (placeholder.Owner, placeholder.Owner.Children),
                _ => (null, null),
            };
            if (children is null || !children.Contains(current))
                return false;
            current = owner;
        }
    }

    /// <summary>取容器（或它内部的视觉）所在行的数据项。</summary>
    internal object? ItemOf(Control container) =>
        ItemsControl.ItemsControlFromItemContainer(container)?.ItemFromContainer(container);

    /// <summary>取数据节点当前已实现的行容器；尚未实现的行返回 null。</summary>
    internal Control? ContainerOf(object? item) => item is null ? null : TreeContainerFromItem(item);

    /// <summary>
    /// 保证 <paramref name="node"/> 的行已实现并落在视口里，返回行容器。未实现的行由面板按估计高度创建容器、走一轮布局再带入视口
    /// （容器级带入视口由框架折算成表头的范围，表头贴着视口边缘），面板尚未完成首次布局（或节点的祖先折叠着）时返回 null。
    /// 返回时布局与滚动偏移已经一致，随后的聚焦不会再挪动偏移。
    /// </summary>
    private TreeViewItem? RealizeRow(DirectoryTreeItem node)
    {
        if (Presenter?.Panel is not VirtualizingStackPanel)
            return null;

        // 行列表刚增删时面板还没按新位置排过：先把挂起的布局走完，带入视口才按新位置算。
        UpdateLayout();
        // 同目录排序也会经定位收尾重新实现行。这里仅负责纵向定位，横向由选中变化或之后的聚焦带入负责。
        _realizingRow = true;
        try { ScrollIntoView(_rows.IndexOf(node)); }
        finally { _realizingRow = false; }
        if (ContainerFromItem(node) is not TreeViewItem row)
            return null;

        // 带入视口只改滚动偏移，内容要到下一轮布局才挪到位。不走完就聚焦，框架在获得焦点时补的那次带入视口
        // 会按过期坐标算位置，把偏移再带偏一次；连续调用偏移会一步步偏离。
        UpdateLayout();
        return row;
    }

    /// <summary>
    /// Tab 从树外进入时的落点，与容器模型时代逐场景一致：选中行，没有选中项时是首行。那时选中项的容器一定在，
    /// 框架的 Tab 导航拿得到就聚焦；现在只为落在视口里的行生成容器，选中行多半还没实现，交出去聚焦不了，
    /// Tab 会落到视口里碰巧已实现的某一行。所以这里先把目标行实现出来、带进视口，再交给框架聚焦。
    /// <para>
    /// 焦点已经在树里时树内没有别的 Tab 停靠点，交给框架从树往后（或往前）找。选中节点在折叠的子树里时列表中没有它的行，
    /// 按没有选中项处理：容器模型时代框架此时拿着一个看不见的容器去聚焦，Tab 被树吃掉、焦点停在原处。
    /// 目标行实现不出来（面板还没完成首次布局）就交给框架的默认导航。
    /// </para>
    /// </summary>
    (bool handled, IInputElement? next) ICustomKeyboardNavigation.GetNext(IInputElement element, NavigationDirection direction)
    {
        if (direction is not (NavigationDirection.Next or NavigationDirection.Previous))
            return (false, null);
        if (element is Visual visual && this.IsVisualAncestorOf(visual))
            return (true, null);

        var target = SelectedItem as DirectoryTreeItem;
        if (target is null || _rows.IndexOf(target) < 0)
            target = _root;
        return target is not null && RealizeRow(target) is { } row ? (true, row) : (false, null);
    }

    private void FocusItem(DirectoryTreeItem? item)
    {
        if (item is null)
            return;

        if (RealizeRow(item) is { } row)
        {
            FocusRow(row);
            return;
        }

        // 面板尚未完成首次布局时无法立即实现容器，等布局后再试一次。
        Dispatcher.UIThread.Post(() =>
        {
            if (RealizeRow(item) is { } later)
                FocusRow(later);
        }, DispatcherPriority.Loaded);
    }

    private static void FocusRow(TreeViewItem row)
    {
        bool got = row.Focus(NavigationMethod.Tab);
        if (got)
            row.BringIntoView();
    }

    /// <inheritdoc/>
    public override bool UpdateSelectionFromEvent(Control container, RoutedEventArgs eventArgs)
    {
        if (eventArgs.Handled || container is not TreeViewItem row || ItemOf(row) is not DirectoryTreeItem item ||
            eventArgs is not PointerEventArgs pointer || !ShouldTriggerSelection(row, pointer) ||
            eventArgs.Source is not Visual source ||
            !ReferenceEquals(source.FindAncestorOfType<TreeViewItem>(includeSelf: true), row))
        {
            return false;
        }

        bool isLeft = pointer is PointerReleasedEventArgs released
            ? released.InitialPressMouseButton == MouseButton.Left
            : pointer.Properties.IsLeftButtonPressed;
        if (!isLeft)
            return false;

        eventArgs.Handled = true;
        InvokeDirectory(item);
        return true;
    }

    private void InvokeDirectory(DirectoryTreeItem item)
    {
        if (item.DirectoryPath is { } path)
            DirectoryInvoked?.Invoke(path);
        else
            item.IsExpanded = !item.IsExpanded;
    }

    /// <summary>
    /// 双击表头切换展开，与 <see cref="TreeViewItem.OnHeaderDoubleTapped"/> 相同。框架的处理器挂在行内表头内容
    /// （<c>PART_HeaderPresenter</c>）的双击事件上，且要求行自己挂着子项（<c>ItemCount &gt; 0</c>）；扁平行的子项不挂在行上，
    /// 所以由树按数据节点代为判断。表头内容的双击会一路冒泡到树，这里先于树上的其他处理器处理。
    /// </summary>
    private void OnHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Handled || e.Source is not Visual source ||
            source.FindAncestorOfType<TreeViewItem>(includeSelf: true) is not { } row ||
            ItemOf(row) is not DirectoryTreeItem { Children.Count: > 0 } node ||
            !(_rowParts.TryGetValue(row, out var parts) && parts.IsInHeader(source)))
            return;

        node.IsExpanded = !node.IsExpanded;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // 不调用基类：方向键与递归手势已在 OnDirectoryKeyDown 里按数据节点处理完。基类按「行自己挂着的子容器」找目标，
        // 扁平行没有子容器，它要么找不到，要么在同一层里错位。基类剩下的分支只有多选模式的全选快捷键，也在那里照搬。
    }

    private void OnDirectoryKeyDown(object? sender, KeyEventArgs e)
    {
        if (_root is not { } root)
            return;

        // 原实现自己的处理器：无修饰键的方向键与回车，在隧道阶段先于 Avalonia 处理。
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter)
        {
            e.Handled = true;
            var item = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true) is { } row &&
                       ItemOf(row) is DirectoryTreeItem node ? node : SelectedItem as DirectoryTreeItem ?? root;

            switch (e.Key)
            {
                case Key.Enter:
                    InvokeDirectory(item);
                    break;
                case Key.Left when item.IsExpanded:
                    item.IsExpanded = false;
                    break;
                case Key.Left:
                    FocusItem(item.Parent);
                    break;
                case Key.Right when item.Children.Count > 0 && !item.IsExpanded:
                    item.IsExpanded = true;
                    break;
                case Key.Right when item.IsExpanded:
                    FocusItem(item.Children.OfType<DirectoryTreeItem>().FirstOrDefault());
                    break;
                case Key.Up:
                case Key.Down:
                    var visible = VisibleItems(root).ToList();
                    int next = visible.IndexOf(item) + (e.Key == Key.Up ? -1 : 1);
                    if (next >= 0 && next < visible.Count)
                        FocusItem(visible[next]);
                    break;
            }

            return;
        }

        // 其余按键原实现交给 Avalonia。Avalonia 的处理器只认「行自己挂着的子容器」，扁平行的子项不挂在行上，
        // 这里把同一段逻辑按数据节点执行一遍；规则逐条对应 TreeViewItem.OnKeyDown 与 TreeView.OnKeyDown。
        var source = (e.Source as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true) is { } sourceRow &&
                     ItemOf(sourceRow) is DirectoryTreeItem sourceNode ? sourceNode : null;

        if (e.Key is Key.Left or Key.Right or Key.Enter or Key.Add or Key.Subtract or Key.Multiply or Key.Divide)
            HandleItemGesture(e, source);

        // 行级手势没有处理时，Avalonia 让 Right 与 Down 一样按「首个子项、下一个兄弟、父级的下一个兄弟」走（TreeView.OnKeyDown）；
        // Left 与 Home/End/Page 键到这一步没有可去的行。
        if (!e.Handled && e.Key is Key.Up or Key.Down or Key.Right)
            HandleDirectionalKey(e, source, e.Key == Key.Right ? Key.Down : e.Key);

        // 行级手势与方向键都没有处理时，Avalonia 的树级处理器只在多选模式下认全选快捷键（TreeView.OnKeyDown）；
        // 本树恒为单选，这一条在产品配置下不会触发。全选的结果是行列表里的每一行各选一次。
        if (!e.Handled && SelectionMode == SelectionMode.Multiple &&
            Application.Current?.PlatformSettings?.HotkeyConfiguration?.SelectAll is { } selectAll &&
            selectAll.Any(g => g.Matches(e)))
        {
            SelectAll();
            e.Handled = true;
        }
    }

    /// <summary>
    /// <see cref="TreeViewItem.OnKeyDown"/> 的行级手势：聚焦的行先执行；没有处理时事件冒泡到每个祖先行再执行同一个手势，
    /// 直到有行处理为止。Left/Right/Enter 只在 Ctrl 下作用于整棵子树，小键盘 * 与 / 固定作用于整棵子树，+ 与 − 不理 Ctrl、只作用于本行。
    /// 递归手势在子树根上选定「展开」还是「折叠」，整棵子树用同一个（Enter 按子树根当时的状态选）；冒泡到上一层时重新选。
    /// 「有子项」按数据节点的子项集合判断，加载中与无法读取的占位行也算一项，与容器模型时代的 ItemCount 一致。
    /// </summary>
    private void HandleItemGesture(KeyEventArgs e, DirectoryTreeItem? source)
    {
        bool ctrl = (e.KeyModifiers & KeyModifiers.Control) == KeyModifiers.Control;

        bool Expand(DirectoryTreeItem item)
        {
            if (item.Children.Count == 0 || item.IsExpanded)
                return false;
            item.IsExpanded = true;
            return true;
        }

        bool Collapse(DirectoryTreeItem item)
        {
            if (item.Children.Count == 0 || !item.IsExpanded)
                return false;
            item.IsExpanded = false;
            return true;
        }

        // 聚焦的行折叠自己；子树里其余已展开的行依次取得焦点，选择随之过去。
        bool FocusAwareCollapse(DirectoryTreeItem item)
        {
            if (item.Children.Count == 0 || !item.IsExpanded)
                return false;
            if (ContainerOf(item) is { IsFocused: true })
                item.IsExpanded = false;
            else if (RealizeRow(item) is { } row)
                row.Focus(NavigationMethod.Directional);
            return true;
        }

        Func<DirectoryTreeItem, bool> GestureAt(DirectoryTreeItem item) => e.Key switch
        {
            Key.Left or Key.Subtract => FocusAwareCollapse,
            Key.Right or Key.Add => Expand,
            Key.Enter => item.IsExpanded ? Collapse : Expand,
            Key.Multiply => Expand,
            _ => Collapse,
        };
        bool recursive = e.Key is Key.Multiply or Key.Divide || ctrl && e.Key is Key.Left or Key.Right or Key.Enter;

        for (var item = source; item is not null && !e.Handled; item = item.Parent)
            e.Handled = recursive ? ApplyToSubtree(item, GestureAt(item)) : GestureAt(item)(item);
    }

    /// <summary>
    /// <see cref="TreeView.OnKeyDown"/> 的方向键规则，按数据节点执行：目标行先实现出来再移焦点，选择随焦点走仍由 Avalonia
    /// 的焦点处理完成。没有选中项时 Avalonia 只选中首行，不移焦点。
    /// </summary>
    private void HandleDirectionalKey(KeyEventArgs e, DirectoryTreeItem? source, Key direction)
    {
        if (SelectedItem is null)
        {
            if (ItemsView.Count > 0)
                SelectedItem = ItemsView[0]!;
            return;
        }

        if (source is not null && RowInDirection(source, direction, intoChildren: true) is { } target && RealizeRow(target) is { } row)
            e.Handled = row.Focus(NavigationMethod.Directional);
    }

    /// <summary>
    /// 先序遍历 <paramref name="root"/> 的整棵数据子树，对每个节点执行 <paramref name="apply"/>，任一返回 true 即为 true。
    /// 子树先收齐再执行：手势触发的加载完成以后才出现的子节点不在本次范围内，与容器模型时代「先枚举完子树、再逐个执行」
    /// 一致（Avalonia 的注释：惰性加载的树一次展开不完，每按一次多展开一层）。
    /// 顺序是深度优先：节点本身，然后依次是各个子节点的整棵子树（<c>TreeViewItem.SubTree</c>）。递归折叠会给子树里
    /// 展开着的行逐个移焦点，最后停在哪一行取决于这个顺序——按层遍历会停到更靠前、更深的那条分支上。
    /// </summary>
    private static bool ApplyToSubtree(DirectoryTreeItem root, Func<DirectoryTreeItem, bool> apply)
    {
        var items = new List<DirectoryTreeItem>();
        Collect(root);

        bool handled = false;
        foreach (var item in items)
            handled |= apply(item);

        return handled;

        void Collect(DirectoryTreeItem node)
        {
            items.Add(node);

            // 占位行不是目录节点，没有可展开或折叠的东西，不在遍历范围内。
            for (int j = 0; j < node.Children.Count; j++)
                if (node.Children[j] is DirectoryTreeItem child)
                    Collect(child);
        }
    }

    /// <summary>
    /// 按 Avalonia 的规则算出方向键将要聚焦的行：上一行先取上一个兄弟，它展开着则取它最后一个子项，本层第一个则到父节点；
    /// 下一行先取首个子项（<paramref name="intoChildren"/>），再取下一个兄弟，本层最后一个则到父节点那里接着找下一个兄弟。
    /// 已展开节点的子项是占位行（加载中、无法读取）时取不到可聚焦的行，Avalonia 到此为止，不再往下找。
    /// </summary>
    private DirectoryTreeItem? RowInDirection(DirectoryTreeItem current, Key key, bool intoChildren)
    {
        // 根节点没有兄弟：列表里它之后的行是它的后代，不是同级。
        IReadOnlyList<object?> siblings = current.Parent is { } owner ? owner.Children : [current];
        int index = 0;
        while (index < siblings.Count && !ReferenceEquals(siblings[index], current))
            index++;
        if (key == Key.Up)
        {
            if (index > 0 && siblings[index - 1] is DirectoryTreeItem previous)
                return previous.IsExpanded && previous.Children.Count > 0 ? previous.Children[^1] as DirectoryTreeItem : previous;
            return current.Parent;
        }

        if (current.IsExpanded && intoChildren && current.Children.Count > 0)
            return current.Children[0] as DirectoryTreeItem;
        if (index < siblings.Count - 1 && siblings[index + 1] is DirectoryTreeItem next)
            return next;
        return current.Parent is { } parent ? RowInDirection(parent, key, intoChildren: false) : null;
    }

    private static IEnumerable<DirectoryTreeItem> VisibleItems(DirectoryTreeItem item)
    {
        yield return item;
        if (item.IsExpanded)
        {
            foreach (var child in item.Children.OfType<DirectoryTreeItem>().SelectMany(VisibleItems))
                yield return child;
        }
    }

    /// <summary>
    /// 纵向测量、回收和排布仍由同一个虚拟面板完成。只把横向期望宽度扩到列表中最宽的一行，
    /// 面板会把所有已实现的行（包括选中和悬停底色）排到同样宽。
    /// </summary>
    private sealed class DirectoryPanel(DirectoryTree tree) : VirtualizingStackPanel
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            var size = base.MeasureOverride(availableSize);
            if (!double.IsPositiveInfinity(availableSize.Width))
                return size;

            foreach (var row in Children)
            {
                if (!row.IsVisible || row.DataContext is not DirectoryTreeItem ||
                    !tree._rowParts.TryGetValue(row, out var parts) || parts.DirectoryHeader is not { } header)
                    continue;

                tree._widths.Measure(tree._rows, row, header, parts.RightBorder);
                break;
            }
            return size.WithWidth(Math.Max(size.Width, tree._widths.Extent));
        }
    }

    private readonly record struct RowRange(double Start, double NameStart, double NameWidth)
    {
        internal double End => NameStart + NameWidth;

        internal double NearestOffset(double offset, double width)
        {
            if (NameWidth > width)
                return NameStart;
            double left = End - Start <= width ? Start : NameStart;
            return Math.Min(left, Math.Max(offset, End - width));
        }
    }

    /// <summary>
    /// 整张扁平列表共用一套表头度量。取一行实测的非文字宽度，包含按当前 DPI 取整的边框、展开器、图标和间距。
    /// 仅在行加入时测量其文字，移除最宽行时从其余缓存重取最大值。纵滚和回收不遍历数据列表。
    /// </summary>
    private sealed class RowWidths
    {
        private readonly record struct Metrics(Typeface Face, double Size, double Scale, double Indent,
            double NameInset, double IconAndGap, double RightBorder);

        private readonly Dictionary<object, RowRange> _ranges = [];
        private Metrics? _metrics;
        private double _right;
        internal double Extent => _right + (_metrics?.RightBorder ?? 0);
        internal bool TryGetRange(object row, out RowRange range) => _ranges.TryGetValue(row, out range);

        internal void Measure(RowList rows, Control row, Grid header, double rightBorder)
        {
            var name = (TextBlock)header.Children[1];
            double scale = TopLevel.GetTopLevel(row)?.RenderScaling ?? 1;
            double indent = Indent(row);
            double border = LayoutHelper.RoundLayoutValue(rightBorder, scale);
            double inset = row.DesiredSize.Width - name.DesiredSize.Width - DepthOf(row.DataContext) * indent - border;
            double iconAndGap = header.DesiredSize.Width - name.DesiredSize.Width;
            var metrics = new Metrics(new Typeface(name.FontFamily, name.FontStyle, name.FontWeight, name.FontStretch),
                name.FontSize, scale, indent, LayoutHelper.RoundLayoutValue(inset, scale),
                LayoutHelper.RoundLayoutValue(iconAndGap, scale), border);
            if (_metrics == metrics)
                return;

            _metrics = metrics;
            _ranges.Clear();
            _right = 0;
            foreach (object item in rows)
                Add(item, metrics);
        }

        internal void RowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                _ranges.Clear();
                _metrics = null;
                _right = 0;
                return;
            }
            if (_metrics is not { } metrics)
                return;

            if (e.OldItems is { } removed)
            {
                bool removedWidest = false;
                foreach (object item in removed)
                    removedWidest |= _ranges.Remove(item, out var range) && range.End == _right;
                if (removedWidest)
                    _right = _ranges.Count == 0 ? 0 : _ranges.Values.Max(range => range.End);
            }
            if (e.NewItems is { } added)
                foreach (object item in added)
                    Add(item, metrics);
        }

        private void Add(object item, Metrics metrics)
        {
            string text = item is DirectoryTreeItem node ? node.Name : ((DirectoryTreePlaceholder)item).Text;
            using var layout = new TextLayout(text, metrics.Face, metrics.Size, null);
            double start = LayoutHelper.RoundLayoutValue(DepthOf(item) * metrics.Indent, metrics.Scale);
            double nameStart = start + metrics.NameInset - (item is DirectoryTreePlaceholder ? metrics.IconAndGap : 0);
            var range = new RowRange(start, nameStart,
                LayoutHelper.RoundLayoutValueUp(layout.WidthIncludingTrailingWhitespace, metrics.Scale));
            _ranges[item] = range;
            _right = Math.Max(_right, range.End);
        }
    }

    /// <summary>
    /// 树的项源：按显示顺序排好的行，对外只读，改动全部经由这里的方法并发集合通知。
    /// 通知里的项列表不能为空，增删都按「一批行 + 起始序号」发出。
    /// </summary>
    private sealed class RowList : IList, INotifyCollectionChanged
    {
        private readonly List<object?> _rows = [];

        public event NotifyCollectionChangedEventHandler? CollectionChanged;

        public int Count => _rows.Count;
        public bool IsReadOnly => true;
        public bool IsFixedSize => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;

        public IEnumerator GetEnumerator() => _rows.GetEnumerator();

        /// <summary>整体换成新的行（空数组即清空）。</summary>
        internal void Reset(object?[] rows)
        {
            _rows.Clear();
            _rows.AddRange(rows);
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        internal void InsertRange(int index, List<object?> rows)
        {
            _rows.InsertRange(index, rows);
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows, index));
        }

        internal void RemoveRange(int index, int count)
        {
            var removed = _rows.GetRange(index, count);
            _rows.RemoveRange(index, count);
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove, removed, index));
        }

        public bool Contains(object? value) => _rows.Contains(value);
        public int IndexOf(object? value) => _rows.IndexOf(value);

        public object? this[int index]
        {
            get => _rows[index];
            set => throw new NotSupportedException();
        }

        public void CopyTo(Array array, int index) => ((ICollection)_rows).CopyTo(array, index);

        public int Add(object? value) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public void Insert(int index, object? value) => throw new NotSupportedException();
        public void Remove(object? value) => throw new NotSupportedException();
        public void RemoveAt(int index) => throw new NotSupportedException();
    }

    /// <summary>
    /// 一行容器的模板部件。行在扁平列表里都是树的直接子节点，框架按逻辑层级算的缩进、按「行自己有没有子项」
    /// 算的展开器都不再适用：这两样改由数据节点的深度和子节点数决定，套模板时和每次容器准备时在部件上本地覆盖。
    /// 覆盖值与 Fluent 主题对嵌套行算出的值相同（缩进 = 层级 × <c>TreeViewItemIndent</c>；
    /// 没有子项时展开器隐藏、它的位置留出一个 <c>TreeViewItemExpandCollapseChevronSize</c> 宽度）。
    /// </summary>
    private sealed class RowParts
    {
        private readonly Panel _header;
        private readonly Panel? _chevronHost;
        private readonly Control? _chevron;
        private readonly ContentPresenter? _headerPresenter;
        private readonly Border? _layoutRoot;
        internal Grid? DirectoryHeader => _headerPresenter?.Child as Grid;
        internal double RightBorder => _layoutRoot?.BorderThickness.Right ?? 0;

        internal RowParts(INameScope scope)
        {
            _header = scope.Find<Panel>("PART_Header") ?? throw new InvalidOperationException("TreeViewItem 模板缺少 PART_Header。");
            _chevronHost = scope.Find<Panel>("PART_ExpandCollapseChevronContainer");
            _chevron = scope.Find<Control>("PART_ExpandCollapseChevron");
            _headerPresenter = scope.Find<ContentPresenter>("PART_HeaderPresenter");
            _layoutRoot = scope.Find<Border>("PART_LayoutRoot");
        }

        /// <summary>按数据节点同步外观：深度决定缩进，有没有子节点决定展开器。</summary>
        internal void SyncVisuals(int depth, bool hasChildren, double indent, double chevronSize)
        {
            _header.Margin = new Thickness(indent * depth, 0, 0, 0);
            if (_chevron is not null)
                _chevron.IsVisible = hasChildren;
            if (_chevronHost is not null)
                _chevronHost.Width = hasChildren ? double.NaN : chevronSize;
        }

        /// <summary>事件源是否落在表头内容里（与 <see cref="TreeViewItem.OnHeaderDoubleTapped"/> 的判定相同）。</summary>
        internal bool IsInHeader(Visual source) =>
            _headerPresenter is { } header && (ReferenceEquals(header, source) || header.IsVisualAncestorOf(source));
    }
}

/// <summary>目录树里「加载中」「无法读取」占位行的数据。</summary>
internal sealed class DirectoryTreePlaceholder(string text, DirectoryTreeItem owner)
{
    internal string Text { get; } = text;

    /// <summary>占位行所属的节点。</summary>
    internal DirectoryTreeItem Owner { get; } = owner;
}

/// <summary>目录树的数据节点：承载目录信息与子节点集合，本身不是控件。</summary>
internal sealed class DirectoryTreeItem
{
    private static readonly CompositeFormat DriveLabelFormat = CompositeFormat.Parse(Strings.Browser_DriveLabelFormat);
    private const int ChildBatchSize = 64;
    private readonly Action<DirectoryTreeItem> _expandedChanged;
    private readonly Action<DirectoryTreeItem, NotifyCollectionChangedEventArgs> _childrenChanged;
    private readonly Action<DirectoryTreeItem, IReadOnlyList<string>>? _childrenLoaded;
    private readonly IDriveProvider? _driveProvider;
    private readonly CancellationToken _cancellationToken;
    private Task<bool>? _childrenLoad;
    private bool _isExpanded;

    internal DirectoryTreeItem(string? path, string name, CancellationToken cancellationToken,
        Action<DirectoryTreeItem> expandedChanged, Action<DirectoryTreeItem, NotifyCollectionChangedEventArgs> childrenChanged,
        IDriveProvider? driveProvider = null, bool isDrive = false, FileObjectId? directoryId = null,
        Action<DirectoryTreeItem, IReadOnlyList<string>>? childrenLoaded = null)
    {
        DirectoryPath = path;
        DirectoryId = directoryId;
        Name = name;
        _cancellationToken = cancellationToken;
        _expandedChanged = expandedChanged;
        _childrenChanged = childrenChanged;
        _childrenLoaded = childrenLoaded;
        _driveProvider = driveProvider;
        IsDrive = isDrive;
        Children = [];
        Children.CollectionChanged += OnChildrenCollectionChanged;
        SetPlaceholder(Strings.Browser_DirectoryLoading);
    }

    internal string? DirectoryPath { get; }
    internal FileObjectId? DirectoryId { get; set; }
    internal string Name { get; }
    internal bool IsDrive { get; }
    internal bool ChildrenLoaded { get; private set; }

    /// <summary>
    /// 读取子目录之前在后台线程上执行的动作。产品代码不设置；测试用它把「加载中」占位行的存在时间攥在自己手里，
    /// 否则测试看占位行时要和后台读取比先后，机器负载高时读取先完成，断言就不稳定。
    /// </summary>
    internal Action? BeforeReadChildren { get; set; }
    internal DirectoryTreeItem? Parent { get; private set; }
    internal ObservableCollection<object> Children { get; }

    /// <summary>展开状态由数据节点持有；变为 true 时触发子目录加载，已实现的容器随之同步。</summary>
    internal bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            _expandedChanged(this);
        }
    }

    private void OnChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => _childrenChanged(this, e);

    internal async Task LoadChildrenAsync()
    {
        var load = _childrenLoad ??= LoadChildrenCoreAsync();
        if (!await load && ReferenceEquals(_childrenLoad, load))
            _childrenLoad = null;
    }

    internal async Task<DirectoryTreeItem?> FindLocationChildAsync(string path)
    {
        var existing = FindChild(path);
        if (existing is not null)
            return existing;

        // A newly created directory can be missing from the cached child list.
        var found = await Task.Run<(bool Visible, FileObjectId? Id)>(() =>
        {
            var directory = new DirectoryInfo(path);
            bool visible = directory.Exists && (directory.Attributes & FileAttributes.Hidden) == 0;
            return (visible, visible ? FileObjectId.Read(path) : null);
        }, _cancellationToken);
        return found.Visible && !_cancellationToken.IsCancellationRequested
            ? FindChild(path) ?? AddLocationChild(path, Path.GetFileName(path), found.Id) : null;
    }

    private DirectoryTreeItem? FindChild(string path) => Children.OfType<DirectoryTreeItem>()
        .FirstOrDefault(item => ImageSessionService.PathComparer.Equals(item.DirectoryPath, path));

    internal DirectoryTreeItem AddLocationChild(string path, string name, FileObjectId? directoryId = null)
    {
        var child = new DirectoryTreeItem(path, name, _cancellationToken, _expandedChanged, _childrenChanged,
            isDrive: _driveProvider is not null, directoryId: directoryId, childrenLoaded: _childrenLoaded);
        int index = 0;
        while (index < Children.Count && Children[index] is DirectoryTreeItem sibling &&
               ImageSessionService.PathComparer.Compare(sibling.DirectoryPath, path) < 0)
            index++;

        child.Parent = this;
        Children.Insert(index, child);
        IsExpanded = true;
        return child;
    }

    private async Task<bool> LoadChildrenCoreAsync()
    {
        try
        {
            var (selfId, children) = await Task.Run(ReadChildren, _cancellationToken);
            _cancellationToken.ThrowIfCancellationRequested();
            if (DirectoryPath is not null)
                DirectoryId = selfId;

            Children.Clear();
            var loadedPaths = new List<string>(children.Length);
            for (int i = 0; i < children.Length; i++)
            {
                if (i > 0 && i % ChildBatchSize == 0)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    _cancellationToken.ThrowIfCancellationRequested();
                }
                var (path, name, childId) = children[i];
                loadedPaths.Add(path);
                var child = new DirectoryTreeItem(path, name, _cancellationToken, _expandedChanged, _childrenChanged,
                    isDrive: _driveProvider is not null, directoryId: childId, childrenLoaded: _childrenLoaded);
                child.Parent = this;
                Children.Add(child);
            }
            ChildrenLoaded = true;
            if (Children.Count == 0 && DirectoryPath is not null)
                IsExpanded = false;
            _childrenLoaded?.Invoke(this, loadedPaths);
            return true;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            ChildrenLoaded = false;
            if (!_cancellationToken.IsCancellationRequested)
                SetPlaceholder(Strings.Browser_DirectoryUnreadable);
        }
        return false;
    }

    private (FileObjectId? SelfId, (string Path, string Name, FileObjectId? Id)[] Children) ReadChildren()
    {
        BeforeReadChildren?.Invoke();
        if (_driveProvider is not null)
        {
            var drives = _driveProvider.GetDrives()
                .OrderBy(drive => drive.Path, ImageSessionService.PathComparer)
                .Select(drive =>
                {
                    string path = Path.TrimEndingDirectorySeparator(drive.Path);
                    string label = string.IsNullOrWhiteSpace(drive.Label)
                        ? drive.Path : string.Format(CultureInfo.CurrentCulture, DriveLabelFormat, drive.Label, drive.Path);
                    return (path, label, FileObjectId.Read(path));
                })
                .ToArray();
            return (null, drives);
        }

        var selfBefore = FileObjectId.Read(DirectoryPath!);
        var paths = new List<DirectoryInfo>();
        foreach (var child in new DirectoryInfo(DirectoryPath!).EnumerateDirectories())
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if ((child.Attributes & FileAttributes.Hidden) == 0)
                paths.Add(child);
        }
        var items = paths.OrderBy(child => child.Name, ImageSessionService.PathComparer)
            .ThenBy(child => child.Name, StringComparer.Ordinal)
            .Select(child =>
            {
                _cancellationToken.ThrowIfCancellationRequested();
                return (child.FullName, child.Name, FileObjectId.Read(child.FullName));
            }).ToArray();
        var selfAfter = FileObjectId.Read(DirectoryPath!);
        return (selfBefore.HasValue && selfBefore == selfAfter ? selfBefore : null, items);
    }

    private void SetPlaceholder(string text)
    {
        Children.Clear();
        Children.Add(new DirectoryTreePlaceholder(text, this));
    }
}
