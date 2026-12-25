using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Media.Imaging;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Thumbnails;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views;

/// <summary>浏览列表的一行：按数据呈现缩略图磁贴、“详细信息”文件行或分组标题。</summary>
internal sealed class BrowserWindowThumbnailRow(BrowserWindow window) : StackPanel
{
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Rebind();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Children.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Rebind();
    }

    private void Rebind()
    {
        Children.Clear();
        if (!this.IsAttachedToVisualTree() || DataContext is not BrowserRow row)
        {
            return;
        }

        Orientation = Orientation.Horizontal;
        Spacing = 8;
        // 列表容器按行打包：容器名改为这一行的内容，不再把行记录的 ToString 暴露给自动化树与读屏。
        if (this.FindAncestorOfType<ListBoxItem>() is { } container)
        {
            AutomationProperties.SetName(container, row.Group is { } heading
                ? heading
                : string.Join("、", row.Entries.Select(entry => entry.FileName)));
        }

        if (row.Group is { } group)
        {
            Children.Add(new BrowserGroupHeader(group, row.GroupCount));
            return;
        }

        if (window.IsDetailsView)
        {
            foreach (var entry in row.Entries)
            {
                // 横向 StackPanel 不拉伸子级，文件行跟随整行宽度，表头才能与各列对齐。
                var details = new BrowserWindowDetailsRow(window, entry);
                details[!WidthProperty] = new Binding("Bounds.Width") { Source = this };
                Children.Add(details);
            }

            return;
        }

        foreach (var entry in row.Entries)
        {
            Children.Add(new BrowserWindowThumbnailTile(window, entry.Path, row.TileWidth, row.TargetEdge));
        }
    }
}

/// <summary>“按格式分组”时每组之前的标题行：格式图标、格式名与文件数。</summary>
internal sealed class BrowserGroupHeader : Border
{
    /// <summary>该组的格式短名，例如 “FTIF”。</summary>
    public string Format { get; }

    public BrowserGroupHeader(string format, int count)
    {
        Format = format;
        Classes.Add("browser-group-header");
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new BrowserFormatIcon(format, 16) { VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = format, Classes = { "subtitle" } },
                new TextBlock
                {
                    Text = string.Format(Strings.Browser_FolderImageCount, count), Classes = { "caption" },
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
    }
}

/// <summary>文件格式的图标：系统为该扩展名注册了图标时用系统图标，否则显示内置的格式徽章。</summary>
internal sealed class BrowserFormatIcon : Panel
{
    private readonly string _path;
    private readonly double _edge;
    private readonly AppIcon _fallback;

    /// <param name="path">用于查询系统图标的文件路径；只需扩展名有效。</param>
    /// <param name="format">格式短名，决定兜底徽章的字母与颜色。</param>
    public BrowserFormatIcon(string path, string format, double edge)
    {
        _path = path;
        _edge = edge;
        Width = Height = edge;
        var (badge, letters) = FormatIcons.Get(format);
        string token = BrowserFormats.BrushToken(format);
        _fallback = new AppIcon { Data = badge, AlternateData = letters, Width = edge, Height = edge };
        _fallback[!AppIcon.ForegroundProperty] = new DynamicResourceExtension($"Format{token}BackgroundBrush");
        _fallback[!AppIcon.AlternateForegroundProperty] = new DynamicResourceExtension($"Format{token}ForegroundBrush");
        Children.Add(_fallback);
    }

    /// <summary>只有格式、没有具体文件的图标（例如分组标题），按该格式的扩展名查询系统图标。</summary>
    public BrowserFormatIcon(string format, double edge)
        : this("format." + format.ToLowerInvariant(), format, edge)
    {
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyNativeIcon();
    }

    /// <summary>
    /// 系统图标在后台线程读取：已缓存时立即换上，否则先显示内置徽章，读到后再换。
    /// 控件在读取完成前已脱离可视化树（列表虚拟化回收了这一行）时不再处理。
    /// </summary>
    private async void ApplyNativeIcon()
    {
        if (Children.Count > 1)
        {
            return;
        }

        // 设备像素决定取系统小图标（通常 16px）还是大图标（通常 32px）；原生图标保持自带的像素，由 Image 高质量缩放到显示尺寸。
        int pixels = (int)Math.Ceiling(_edge * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1));
        Task<Bitmap?> pending = NativeFileIcons.GetAsync(_path, pixels);
        if (!pending.IsCompleted)
        {
            await pending;
        }

        if (pending.Status != TaskStatus.RanToCompletion || !this.IsAttachedToVisualTree() || Children.Count > 1
            || pending.Result is not { } native)
        {
            return;
        }

        _fallback.IsVisible = false;
        var image = new Image { Source = native, Width = _edge, Height = _edge, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
        Children.Add(image);
    }
}

/// <summary>文件条目（缩略图磁贴或详细信息行）共用的右键菜单。</summary>
internal static class BrowserEntryMenu
{
    internal static (ContextMenu Menu, MenuItem Edit) Create(BrowserWindow window, string path,
        Func<string, Task>? setText = null)
    {
        var edit = new MenuItem { Header = Strings.Browser_Edit, InputGesture = new KeyGesture(Key.Enter), Classes = { "primary" } };
        edit.Click += (_, _) => _ = window.RunUiActionAsync(() => window.SelectTileAsync(path, true));
        var reveal = new MenuItem { Header = Strings.Browser_RevealInExplorer };
        reveal.Click += (_, _) => _ = window.RunUiActionAsync(() => BrowserWindow.RevealInExplorerAsync(path));
        var copyPath = new MenuItem { Header = Strings.Browser_CopyPath };
        copyPath.Click += (_, _) => _ = window.RunUiActionAsync(async () =>
        {
            if (window.Clipboard is not { } clipboard) return;
            try { await (setText?.Invoke(path) ?? clipboard.SetTextAsync(path)); }
            catch (System.Runtime.InteropServices.ExternalException ex) when (ExternalTransferPlatform.IsClipboardBusy(ex))
            {
                window.ReportBrowserError(Strings.Transfer_ClipboardBusy);
            }
        });
        var refresh = new MenuItem { Header = Strings.Browser_Refresh, InputGesture = new KeyGesture(Key.F5) };
        refresh.Click += (_, _) => _ = window.RunUiActionAsync(window.RefreshAsync);
        var delete = new MenuItem
        {
            Header = Strings.Browser_Delete,
            InputGesture = new KeyGesture(Key.Delete),
            Classes = { "danger" }
        };
        delete.Click += (_, _) => _ = window.RunUiActionAsync(() => window.DeleteEntryAsync(path));
        var menu = new ContextMenu { Items = { edit, new Separator() } };
        if (BrowserExportService.CanExport(path))
        {
            var export = new MenuItem { Header = Strings.Browser_Export };
            export.Click += (_, _) => _ = window.RunUiActionAsync(() => window.ExportTileAsync(path, quick: false));
            var quickExport = new MenuItem { Header = Strings.Browser_QuickExport };
            quickExport.Click += (_, _) => _ = window.RunUiActionAsync(() => window.ExportTileAsync(path, quick: true));
            var exportMtif = new MenuItem
            {
                Header = Strings.Mtif_Export,
                Name = "ExportMtifMenuItem"
            };
            AutomationProperties.SetName(exportMtif, Strings.Mtif_Export);
            exportMtif.Click += (_, _) => _ = window.RunUiActionAsync(() => window.ExportMtifAsync(path));
            var replaceSource = new MenuItem
            {
                Header = Strings.ReplaceSource_Menu,
                Name = "ReplaceSourceMenuItem"
            };
            AutomationProperties.SetName(replaceSource, Strings.ReplaceSource_Menu);
            replaceSource.Click += (_, _) => _ = window.RunUiActionAsync(() => window.ReplaceSourceAsync(path));
            menu.Items.Add(export);
            menu.Items.Add(quickExport);
            menu.Items.Add(exportMtif);
            menu.Items.Add(replaceSource);
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(reveal);
        menu.Items.Add(copyPath);
        var copyImage = new MenuItem
        {
            Header = Strings.Browser_CopyImage,
            Name = "CopyImageMenuItem"
        };
        AutomationProperties.SetName(copyImage, Strings.Browser_CopyImage);
        copyImage.Click += (_, _) => _ = window.RunUiActionAsync(() => window.CopyImageAsync(path));
        menu.Items.Add(copyImage);
        menu.Items.Add(new Separator());

        // 转换当前可见 FTIF(n)…：针对当前可见顺序而不是这一个文件；数量在菜单打开时按可见投影刷新，过滤掉非 FTIF（D154）。
        var convertVisible = new MenuItem
        {
            Header = Strings.Workflow_ConvertVisible,
            Name = "ConvertVisibleMenuItem"
        };
        AutomationProperties.SetName(convertVisible, Strings.Workflow_ConvertVisible);
        convertVisible.IsEnabled = false;
        convertVisible.Click += (_, _) => _ = window.RunUiActionAsync(window.ConvertVisibleFilterResultsAsync);
        menu.Opened += (_, _) => window.RefreshConvertVisibleMenuItem(convertVisible);
        menu.Items.Add(convertVisible);
        var paste = new MenuItem { Header = Strings.Transfer_Paste, InputGesture = new KeyGesture(Key.V, KeyModifiers.Control) };
        paste.Click += window.OnPaste;
        menu.Items.Add(paste);
        menu.Items.Add(new Separator());
        menu.Items.Add(refresh);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);
        return (menu, edit);
    }
}

/// <summary>缩略图磁贴：图片、分辨率与格式角标、两行文件名。</summary>
internal sealed partial class BrowserWindowThumbnailTile : Border
{
    private readonly BrowserWindow _window;
    private readonly string _path;
    private readonly int _targetEdge;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _placeholder;
    private readonly MenuItem _edit;
    private readonly Border _resolutionBadge = new()
    {
        Classes = { "format-badge" },
        IsVisible = false
    };
    private readonly TextBlock _annotationText = new();
    private readonly Border _annotationBadge = new()
    {
        Classes = { "format-badge" },
        IsVisible = false,
        IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(4)
    };
    private bool _canEdit = true;
    private IDisposable? _menuGuard;
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _annotationRequest;
    // 磁贴的生命周期令牌：角标探测在排队与进行中都挂在它上面，磁贴一回收就取消并释放；重新挂载时换新的。
    private CancellationTokenSource? _lifetime;
    private CancellationToken LifetimeToken => (_lifetime ??= new CancellationTokenSource()).Token;
    private BitmapLease? _lease;
    private ThumbnailKey _thumbnailKey;
    private string? _availabilityNote;
    private string? _countPhrase;

    private static readonly CompositeFormat AnnotationBadgeFormat = CompositeFormat.Parse(Strings.Browser_AnnotationBadge);
    private static readonly CompositeFormat AnnotationCountFormat = CompositeFormat.Parse(Strings.Browser_PreviewAnnotationCount);

    public BrowserWindowThumbnailTile(BrowserWindow window, string path, int width, int targetEdge)
    {
        _window = window;
        _path = path;
        _targetEdge = targetEdge;
        Width = width;
        Classes.Add("browser-thumb");
        PointerPressed += OnTilePressed;
        PointerReleased += (_, _) => Classes.Set("pressed", false);
        PointerExited += (_, _) => Classes.Set("pressed", false);
        PointerCaptureLost += (_, _) => Classes.Set("pressed", false);

        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);

        string fileName = Path.GetFileName(path);
        string label = BrowserFormats.Label(path);
        string token = BrowserFormats.BrushToken(label);
        var badgeText = new TextBlock { Text = label };
        badgeText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension($"Format{token}ForegroundBrush");
        var badge = new Border { Classes = { "format-badge" }, Child = badgeText };
        badge[!BackgroundProperty] = new DynamicResourceExtension($"Format{token}BackgroundBrush");
        // FTIF 标注数角标（73 号提案 §4）：锚定在 4:3 缩略图面右下角，不拦截输入。
        _annotationText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("FormatFtifForegroundBrush");
        _annotationBadge[!BackgroundProperty] = new DynamicResourceExtension("FormatFtifBackgroundBrush");
        _annotationBadge.Child = _annotationText;
        _placeholder = new TextBlock
        {
            Text = Strings.Browser_LoadingThumbnail,
            Classes = { "caption" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4),
            Children = { _resolutionBadge, badge }
        };
        // 文件名区固定两行高度：一行时留白，超过两行才截断。
        var caption = new TextBlock
        {
            Text = fileName,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Classes = { "thumb-caption" }
        };
        caption[!HeightProperty] = new DynamicResourceExtension("ThumbCaptionHeight");
        var content = new StackPanel
        {
            Margin = new Thickness(6),
            Spacing = 4,
            Children =
            {
                new Border
                {
                    Height = (width - 12) * 0.75, ClipToBounds = true,
                    Classes = { "thumb-surface" },
                    Child = new Grid { Children = { _image, _placeholder, badges, _annotationBadge } }
                },
                caption
            }
        };
        Child = new Grid
        {
            Children =
            {
                new Border { Classes = { "thumbnail-outline" }, IsHitTestVisible = false },
                content
            }
        };
        ToolTip.SetTip(this, fileName);
        AutomationProperties.SetName(this, fileName);
        AutomationProperties.SetAutomationId(this, BrowserFileItemAutomationPeer.ItemId);
        UpdateHelpText();

        var (menu, edit) = BrowserEntryMenu.Create(window, path);
        ContextMenu = menu;
        _edit = edit;
        menu.Opened += OnMenuOpened;
        menu.Closed += OnMenuClosed;
    }

    // 文件节点进自动化树：名称、ItemStatus（选中）与 HelpText（可用性、标注数）都挂在这个节点上。
    protected override AutomationPeer OnCreateAutomationPeer() => new BrowserFileItemAutomationPeer(this);

    // HelpText 由文件名、可用性说明与标注数三段拼成：后两段只在有内容时出现，不覆盖前一段。
    private void UpdateHelpText() =>
        AutomationProperties.SetHelpText(this, string.Join("\n",
            new[] { Path.GetFileName(_path), _availabilityNote, _countPhrase }
                .Where(part => !string.IsNullOrEmpty(part))));

    private void OnMenuOpened(object? sender, RoutedEventArgs e)
    {
        _menuGuard ??= _window.BeginInteractionGuard();
        _edit.IsEnabled = _canEdit;
        _window.SelectTile(_path);
    }

    private void OnMenuClosed(object? sender, RoutedEventArgs e) => ReleaseMenuGuard();

    private void ReleaseMenuGuard()
    {
        var guard = _menuGuard;
        _menuGuard = null;
        guard?.Dispose();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _window.TileSelectionChanged += UpdateSelection;
        _window.ThumbnailsInvalidated += OnThumbnailsInvalidated;
        UpdateSelection();
        _ = LoadAsync();
        _ = LoadResolutionAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _window.TileSelectionChanged -= UpdateSelection;
        _window.ThumbnailsInvalidated -= OnThumbnailsInvalidated;
        ReleaseMenuGuard();
        _request?.Cancel();
        _request = null;
        ClearAnnotationBadge();
        // 先取消再清租约：探测回调里不再引用这版缩略图。
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _image.Source = null;
        _lease?.Dispose();
        _lease = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThumbnailsInvalidated(string? invalidatedPath)
    {
        if (invalidatedPath is null || ImageSessionService.PathComparer.Equals(_path, invalidatedPath))
        {
            _request?.Cancel();
            _ = LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        long generation = _window.PublishedGeneration;
        using var request = new CancellationTokenSource();
        _request = request;
        _canEdit = _edit.IsEnabled = true;
        Classes.Set("unavailable", false);
        _placeholder.Text = Strings.Browser_LoadingThumbnail;
        _placeholder.IsVisible = true;
        ClearAnnotationBadge();
        BitmapLease? lease = null;
        try
        {
            var key = ThumbnailKey.FromFile(_path, _targetEdge);
            lease = await _window.LoadThumbnailAsync(key, generation, request.Token);
            if (!ReferenceEquals(_request, request) || _window.PublishedGeneration != generation)
            {
                return;
            }

            if (!key.IsCurrent())
            {
                throw new IOException(Strings.Browser_FileChangedRetry);
            }

            var previousLease = _lease;
            _thumbnailKey = key;
            ApplyThumbnail(lease);
            _lease = lease;
            lease = null;
            previousLease?.Dispose();
            _placeholder.IsVisible = false;
            _availabilityNote = null;
            UpdateHelpText();
            if (_lease.IsFtifProject)
                _ = LoadAnnotationCountAsync(_lease, key);
            _window.OnThumbnailFinished(_path, generation, _targetEdge);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ExtensionMismatchException ex)
        {
            // 扩展名与实际格式不符（D165）：文件本身可读，保持可编辑，提示打开后可更名。
            if (ReferenceEquals(_request, request) && _window.PublishedGeneration == generation)
            {
                _placeholder.Text = Strings.Browser_ThumbnailExtensionMismatch;
                _availabilityNote = Strings.Browser_ThumbnailExtensionMismatch;
                ToolTip.SetTip(this, ImportMessageFormats.Format(ImportMessageFormats.ThumbnailExtensionMismatchTip,
                    Path.GetFileName(_path), ex.DetectedFormat));
                UpdateHelpText();
                _window.OnThumbnailFinished(_path, generation, _targetEdge);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            if (ReferenceEquals(_request, request) && _window.PublishedGeneration == generation)
            {
                _canEdit = _edit.IsEnabled = false;
                Classes.Set("unavailable", true);
                _placeholder.Text = Strings.Browser_ThumbnailUnreadable;
                _availabilityNote = Strings.Browser_ThumbnailUnreadable;
                ToolTip.SetTip(this, $"{Path.GetFileName(_path)}\n{ex.Message}");
                UpdateHelpText();
                _window.OnThumbnailFinished(_path, generation, _targetEdge);
            }
        }
        finally
        {
            lease?.Dispose();
            if (ReferenceEquals(_request, request))
            {
                _request = null;
            }
        }
    }

    // 选中态同时发布到自动化节点的 ItemStatus：实机脚本与读屏按“文件名 + 已选择”定位当前焦点文件。
    private void UpdateSelection()
    {
        bool selected = ImageSessionService.PathComparer.Equals(_path, _window.PublishedSelectedPath);
        Classes.Set("selected", selected);
        AutomationProperties.SetItemStatus(this, selected ? Strings.Browser_SelectionItemStatus : null);
    }

    // 角标数据源以租约确认的工程签名为准（不是扩展名）：带签名的 .tif 显示，无签名的 .ftif 不显示。
    // 数量优先取缩略图解码结果；缩略图边长不带轨迹时后台只读探测，不在界面线程读文件。
    // 探测挂在磁贴生命周期上（回收即取消）、经窗口限并发，返回时复核文件仍是缩略图那一版；
    // 换图、失效、重载与卸载时清空并取消，迟到结果一律丢弃。
    private async Task LoadAnnotationCountAsync(BitmapLease lease, ThumbnailKey key)
    {
        long generation = _window.PublishedGeneration;
        var request = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        _annotationRequest?.Cancel();
        _annotationRequest = request;
        try
        {
            int? count = lease.AnnotationCount;
            if (count is null)
            {
                var (probed, current) = await _window.ProbeTileAnnotationCountAsync(key, request.Token);
                if (!current)
                {
                    // 探测期间文件已被替换：这版缩略图不能挂另一版的计数，等失效刷新后的新磁贴重新探测。
                    return;
                }

                count = probed;
            }

            if (!ReferenceEquals(_annotationRequest, request) || !ReferenceEquals(_lease, lease) ||
                _window.PublishedGeneration != generation)
            {
                return;
            }

            ShowAnnotationCount(count);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_annotationRequest, request))
            {
                _annotationRequest?.Dispose();
                _annotationRequest = null;
            }

            request.Dispose();
        }
    }

    // 文案不加千分位、不做 99+ 截断；未知显示“? 标注”，完整短语并入磁贴 HelpText（保留文件名与可用性说明）。
    internal void ShowAnnotationCount(int? count)
    {
        _annotationText.Text = count is { } total
            ? string.Format(CultureInfo.CurrentCulture, AnnotationBadgeFormat, total)
            : Strings.Browser_AnnotationBadgeUnknown;
        _annotationBadge.IsVisible = true;
        _countPhrase = count is { } known
            ? string.Format(CultureInfo.CurrentCulture, AnnotationCountFormat, known)
            : Strings.Browser_PreviewAnnotationCountUnknown;
        UpdateHelpText();
    }

    internal void ClearAnnotationBadge()
    {
        _annotationRequest?.Cancel();
        _annotationRequest?.Dispose();
        _annotationRequest = null;
        _annotationBadge.IsVisible = false;
        _annotationText.Text = null;
        _countPhrase = null;
        UpdateHelpText();
    }

    internal bool IsAnnotationBadgeVisible => _annotationBadge.IsVisible;
    internal string? AnnotationBadgeText => _annotationText.Text;

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        Classes.Set("pressed", true);
        e.Handled = true;
        _ = _window.RunUiActionAsync(() => _window.SelectTileAsync(_path, e.ClickCount == 2 && _canEdit));
    }

    /// <summary>后台探测像素尺寸并显示分辨率角标。</summary>
    private async Task LoadResolutionAsync()
    {
        long generation = _window.PublishedGeneration;
        var size = await Task.Run(() => ImageDimensions.Probe(_path));
        if (size is not { } dims || _window.PublishedGeneration != generation)
        {
            return;
        }

        bool wideScreen = (long)dims.Width * 9 == (long)dims.Height * 16;
        string text = wideScreen ? $"{dims.Height}P" : $"{dims.Width} × {dims.Height}";
        string token = wideScreen
            ? dims.Height switch { 900 => "Ftif", 720 or 1080 => "Tif", _ => "Png" }
            : "Png";
        var label = new TextBlock { Text = text };
        label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension($"Format{token}ForegroundBrush");
        _resolutionBadge[!BackgroundProperty] = new DynamicResourceExtension($"Format{token}BackgroundBrush");
        _resolutionBadge.Child = label;
        _resolutionBadge.IsVisible = true;
    }
}
