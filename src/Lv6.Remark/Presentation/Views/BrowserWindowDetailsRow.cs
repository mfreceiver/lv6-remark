using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Reactive;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

/// <summary>
/// “详细信息”视图中的一个文件行：格式图标与文件名、格式、大小、分辨率、修改时间、标注数。
/// 列宽与表头共用同一组星号比例。
/// </summary>
internal sealed class BrowserWindowDetailsRow : Border
{
    /// <summary>各列的序号。</summary>
    internal const int NameColumn = 0;
    internal const int FormatColumn = 1;
    internal const int SizeColumn = 2;
    internal const int ResolutionColumn = 3;
    internal const int ModifiedColumn = 4;
    internal const int AnnotationsColumn = 5;

    /// <summary>
    /// 各列的星号权重与最小宽度。最小宽度按 13px 字号下最常见的内容留出（“2026-01-01 10:04”约 116px，
    /// “1600 × 1000”／“3840 × 2160”约 89px，加上右侧 12px 留白约 108px），
    /// 数据列不会被截到相互贴合；窗口较窄时先压缩“名称”列（带省略号），窄到放不下这些最小宽度时
    /// 行宽固定为最小宽度之和，列表改为横向滚动（表头与数据行共用这一策略，见 BrowserWindow.UpdateDetailsScroll）。
    /// </summary>
    private static readonly (double Weight, double MinWidth)[] Columns =
    [
        (2.4, 96),    // 名称
        (0.5, 40),    // 格式
        (0.7, 52),    // 大小
        (1.2, 108),   // 分辨率
        (1.5, 124),   // 修改时间
        (0.4, 28),    // 标注
    ];

    private readonly BrowserWindow _window;
    private readonly string _path;
    private readonly bool _showAnnotations;
    private IDisposable? _viewportSubscription;
    private IDisposable? _menuGuard;
    private readonly TextBlock _resolution = new() { TextAlignment = TextAlignment.Right };
    private readonly TextBlock _annotations = new()
    {
        TextAlignment = TextAlignment.Right,
        IsVisible = false,
        Classes = { "details-secondary" }
    };

    public BrowserWindowDetailsRow(BrowserWindow window, BrowserFileEntry entry)
    {
        _window = window;
        _path = entry.Path;
        Classes.Add("browser-details-row");
        AutomationProperties.SetName(this, entry.FileName);
        AutomationProperties.SetAutomationId(this, BrowserFileItemAutomationPeer.ItemId);
        ToolTip.SetTip(this, entry.FileName);

        bool showAnnotations = window.ShowAnnotationColumn;
        _showAnnotations = showAnnotations;
        var grid = new Grid { ColumnDefinitions = CreateColumns(showAnnotations) };
        // 名称单元格用 Auto,* 两列：图标按自然宽度，文件名占余下的宽度并带省略号。
        // 横向 StackPanel 会用无限宽度测量文件名，省略号得不到列宽约束，所以不能用。
        var name = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var icon = new BrowserFormatIcon(entry.Path, entry.Format, 16)
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        var fileName = new TextBlock
        {
            Text = entry.FileName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(fileName, 1);
        name.Children.Add(icon);
        name.Children.Add(fileName);
        Add(grid, name, NameColumn, HorizontalAlignment.Stretch);
        Add(grid, Secondary(entry.Format, TextAlignment.Left), FormatColumn, HorizontalAlignment.Left);
        Add(grid, Secondary(BrowserFormats.FormatSize(entry.Size), TextAlignment.Right), SizeColumn, HorizontalAlignment.Stretch);
        Add(grid, _resolution, ResolutionColumn, HorizontalAlignment.Stretch);
        Add(grid, Secondary(BrowserFormats.FormatModified(entry.LastWriteTimeUtc), TextAlignment.Left), ModifiedColumn, HorizontalAlignment.Left);
        if (showAnnotations)
            Add(grid, _annotations, AnnotationsColumn, HorizontalAlignment.Stretch);
        Child = grid;

        PointerPressed += OnRowPressed;
        ContextMenu = BrowserEntryMenu.Create(window, entry.Path).Menu;
        ContextMenu.Opened += OnMenuOpened;
        ContextMenu.Closed += OnMenuClosed;

        static TextBlock Secondary(string text, TextAlignment alignment) => new()
        {
            Text = text,
            TextAlignment = alignment,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "details-secondary" }
        };
    }

    /// <summary>表头与各行共用的列定义；标注列只在该目录含 FTIF 工程时出现。</summary>
    internal static ColumnDefinitions CreateColumns(bool annotations)
    {
        var columns = new ColumnDefinitions();
        for (int column = 0; column < (annotations ? Columns.Length : Columns.Length - 1); column++)
            columns.Add(new ColumnDefinition
            {
                Width = new GridLength(Columns[column].Weight, GridUnitType.Star),
                MinWidth = Columns[column].MinWidth,
            });
        return columns;
    }

    /// <summary>各列最小宽度之和：行宽的下限，视口比它还窄时列表横向滚动。</summary>
    internal static double MinimumWidth(bool annotations)
    {
        double total = 0;
        for (int column = 0; column < (annotations ? Columns.Length : Columns.Length - 1); column++)
            total += Columns[column].MinWidth;
        return total;
    }

    /// <summary>各列的对齐：数值列（大小、分辨率、标注）右对齐，其余左对齐。</summary>
    internal static HorizontalAlignment ColumnAlignment(int column) =>
        column is SizeColumn or ResolutionColumn or AnnotationsColumn ? HorizontalAlignment.Right : HorizontalAlignment.Left;

    /// <summary>各列的留白：左对齐列左边 8px，右对齐列右边 12px；名称列留 5px（行的 1px 边框 + 4px 内边距），表头与行首对齐。</summary>
    internal static Thickness ColumnMargin(int column) => ColumnAlignment(column) == HorizontalAlignment.Right
        ? new Thickness(0, 0, 12, 0)
        : column == NameColumn ? new Thickness(5, 0, 0, 0) : new Thickness(8, 0, 0, 0);

    private static void Add(Grid grid, Control control, int column, HorizontalAlignment alignment)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = alignment;
        control.Margin = ColumnMargin(column);
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        _ = _window.RunUiActionAsync(() => _window.SelectTileAsync(_path, e.ClickCount == 2));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window.TileSelectionChanged += UpdateSelection;
        UpdateSelection();
        TrackViewport();
        _ = LoadMetadataAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _window.TileSelectionChanged -= UpdateSelection;
        ReleaseMenuGuard();
        _viewportSubscription?.Dispose();
        _viewportSubscription = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMenuOpened(object? sender, RoutedEventArgs e)
    {
        _menuGuard ??= _window.BeginInteractionGuard();
        _window.SelectTile(_path);
    }

    private void OnMenuClosed(object? sender, RoutedEventArgs e) => ReleaseMenuGuard();

    private void ReleaseMenuGuard()
    {
        var guard = _menuGuard;
        _menuGuard = null;
        guard?.Dispose();
    }

    /// <summary>
    /// 行宽取“视口宽度与列最小宽度之和”的较大者，与表头一致：宽裕时铺满，窄时保留最小列宽并由列表横向滚动。
    /// 列表按无限宽度测量各行，不给定宽度的话每一行会各有各的宽度。
    /// </summary>
    private void TrackViewport()
    {
        if (this.FindAncestorOfType<ScrollViewer>() is not { } scroll)
        {
            return;
        }

        void Apply() => Width = Math.Max(scroll.Viewport.Width, MinimumWidth(_showAnnotations));
        Apply();
        _viewportSubscription = scroll.GetObservable(ScrollViewer.ViewportProperty).Subscribe(new AnonymousObserver<Size>(_ => Apply()));
    }

    // 文件节点进自动化树：名称是文件名，ItemStatus 是已发布的选中状态，与缩略图磁贴同一套语义。
    protected override AutomationPeer OnCreateAutomationPeer() => new BrowserFileItemAutomationPeer(this);

    // 选中态同时发布到自动化节点的 ItemStatus：实机脚本与读屏按“文件名 + 已选择”定位当前焦点文件。
    private void UpdateSelection()
    {
        bool selected = ImageSessionService.PathComparer.Equals(_path, _window.PublishedSelectedPath);
        Classes.Set("selected", selected);
        AutomationProperties.SetItemStatus(this, selected ? Strings.Browser_SelectionItemStatus : null);
    }

    /// <summary>后台读取分辨率与标注数；文件在读取期间被删除或替换时保持空白。</summary>
    private async Task LoadMetadataAsync()
    {
        long generation = _window.PublishedGeneration;
        var (size, annotations) = await Task.Run(() =>
        {
            string path = _path;
            return (ImageDimensions.Probe(path), _window.ProbeAnnotationCount(path));
        });
        if (_window.PublishedGeneration != generation)
        {
            return;
        }

        if (size is { } dims)
            _resolution.Text = $"{dims.Width} × {dims.Height}";
        if (annotations is > 0)
        {
            _annotations.Text = annotations.Value.ToString();
            _annotations.IsVisible = true;
        }
    }
}
