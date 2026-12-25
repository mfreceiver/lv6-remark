using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

// 73 号提案：预览在左栏底部自下滑入，设置在右栏自右滑入。两块表面各自动效、各自记状态，
// 设置开合不再收起预览。入场一次分配最终槽位，退场保留预算到过渡结束才释放，不逐帧改行高或列宽。
public partial class BrowserWindow
{
    private static readonly SurfaceSlide PreviewSlide = new(Motion.PreviewSlideOffset, Motion.SidebarOpen, Motion.SidebarClose);
    private static readonly SurfaceSlide SettingsSlide = new(Motion.SettingsSlideOffset, Motion.SidebarOpen, Motion.SidebarClose);

    private readonly SurfaceMotion _previewMotion = new();
    private readonly SurfaceMotion _settingsMotion = new();
    private bool _settingsOpen;
    private bool _previewShown;
    private bool _settingsShown;

    private bool IsPreviewExpanded => _narrowLayout ? _narrowPreviewExpanded : !_previewCollapsed;

    // 窄屏预览状态只存内存副本，不进设置；测试据此核对面板显隐。
    internal bool IsPreviewExpandedForTest => IsPreviewExpanded;

    /// <summary>左栏可见、预览展开且纵向预算容得下最小高：加载、全屏、快捷键与取消手势共用的有效条件。</summary>
    private bool IsPreviewEffective => DirectoryPane.IsVisible && IsPreviewExpanded && _previewAvailable;

    private void UpdatePreviewPane(bool animate = false, bool refreshPreview = false)
    {
        bool show = IsPreviewExpanded && _previewAvailable;
        UpdatePreviewToggle(show);
        if (animate && _previewShown && !show)
        {
            // 退场：槽位保留到过渡结束再释放；按住的拖动在槽位释放前仍可完成（矩阵 20），图像租约立即释放，
            // 状态栏改喂元数据。
            _previewMotion.SetOpen(PreviewPanel, false, true, visible =>
            {
                if (!visible)
                    ApplyPreviewLayout(show: false, animate: false, refreshPreview: false);
            }, slide: PreviewSlide);
            if (refreshPreview)
                RefreshPreview();
            return;
        }

        ApplyPreviewLayout(show, animate, refreshPreview);
    }

    private void ApplyPreviewLayout(bool show, bool animate, bool refreshPreview)
    {
        _previewShown = show;
        if (show)
        {
            // 入场先分配槽位再挂载表面，避免新表面在零高行里闪一帧。
            UpdatePreviewHeightLimit();
        }
        else
        {
            CancelPreviewGesture(project: false);
        }

        PreviewSplitter.IsVisible = show;
        _previewMotion.SetOpen(PreviewPanel, show, animate, visible => PreviewPanel.IsVisible = visible, slide: PreviewSlide);
        if (!show)
        {
            // 退场：表面隐藏后才释放行，过渡期间目录树不提前变高。
            UpdatePreviewHeightLimit();
            ReleaseFocusFromPreview();
        }

        if (refreshPreview)
            RefreshPreview();
    }

    // 预览不再有效时只读文件头继续喂状态栏，而不是停在旧图；挂起时只释放。
    private void RefreshPreview()
    {
        if (_suspended)
            CancelPreview();
        else
            _ = LoadPreviewAsync();
    }

    // 焦点在即将隐藏的内容上时先交还标题，隐藏内容不进入 Tab 序。
    private void ReleaseFocusFromPreview()
    {
        if (PreviewPanel.IsKeyboardFocusWithin || PreviewSplitter.IsFocused)
            PreviewToggle.Focus();
    }

    private void UpdatePreviewToggle(bool expanded)
    {
        string hint = expanded ? Strings.Browser_CollapsePreview : Strings.Browser_ExpandPreview;
        PreviewToggle.IsEnabled = _previewAvailable;
        ToolTip.SetTip(PreviewToggle, hint);
        AutomationProperties.SetName(PreviewToggle, hint);
        AutomationProperties.SetItemStatus(PreviewToggle,
            expanded ? Strings.Browser_PreviewExpandedState : Strings.Browser_PreviewCollapsedState);
        PreviewChevron.Data = EditorIcons.GetGeometry(expanded ? "Icon_ChevronDown" : "Icon_ChevronUp");
        // 收起后分隔为 0，标题顶边画单线；展开时由分隔条承担分隔。
        PreviewToggle.BorderThickness = expanded ? default : new Thickness(0, 1, 0, 0);
    }

    // 设置只影响右栏：开合不收起预览，不重置焦点文件、租约、缩放或预览高。
    private void UpdateSettingsPane(bool animate = false)
    {
        bool show = _settingsOpen;
        if (animate && _settingsShown && !show)
        {
            _settingsMotion.SetOpen(SettingsPanel, false, true, visible =>
            {
                if (!visible)
                    ApplySettingsLayout(show: false, animate: false);
            }, slide: SettingsSlide);
            ReleaseFocusFromSettings();
            return;
        }

        ApplySettingsLayout(show, animate);
    }

    private void ApplySettingsLayout(bool show, bool animate)
    {
        _settingsShown = show;
        // 入场先占位再挂载表面；退场等表面隐藏后才把列释放为 0，过渡期间目录上限不跳变。
        if (show)
            ProjectSettingsColumn(show: true);
        _settingsMotion.SetOpen(SettingsPanel, show, animate, visible => SettingsPanel.IsVisible = visible, slide: SettingsSlide);
        if (!show)
        {
            ProjectSettingsColumn(show: false);
            ReleaseFocusFromSettings();
        }

        UpdateDirectoryWidthLimit();
    }

    // 设置列投影：打开时为 252 物理对齐（与预览行同一口径），关闭时为 0；文件列拿余量。
    private void ProjectSettingsColumn(bool show)
    {
        var units = new LayoutUnits(RenderScaling, UseLayoutRounding);
        var column = (Controls.BrowserSettingsColumn)ContentGrid.ColumnDefinitions[1];
        column.SetScale(units.Round ? units.Scale : 0);
        column.Project(show ? SettingsPanel.Width : 0);
    }

    // 关闭设置回到顶栏设置按钮。
    private void ReleaseFocusFromSettings()
    {
        if (SettingsPanel.IsKeyboardFocusWithin)
            SettingsToggle.Focus();
    }

    private bool _projectingPreview;
    private bool _previewProjectionPending;

    // 把逻辑请求高投影到左栏行（只写行声明，不反写偏好）；活动窄屏手势取候选 Q，其余取已确认的请求。
    private void ProjectPreviewRow()
    {
        if (_projectingPreview)
        {
            _previewProjectionPending = true;
            return;
        }

        _projectingPreview = true;
        try
        {
            do
            {
                _previewProjectionPending = false;
                double height = _previewShown
                    ? (_narrowLayout
                        ? (_previewGesture is { Narrow: true } g ? g.Candidate : _narrowPreviewHeight)
                        : CurrentPreviewHeight)
                    : 0;
                ProjectPreviewRows(height, _previewHeightLimit);
                UpdateSplitterStatus();
            } while (_previewProjectionPending);
        }
        finally
        {
            _projectingPreview = false;
        }
    }

    // 行声明 [*, 6|0, 32, 内容高|0]：分隔与标题为固定行，内容高 = 请求高 − 标题；
    // 预览行按物理像素取整（恰半像素让目录树多得一个），树高为父高减分隔和预览。
    // 请求高不经预算改写（RequestedHeight 与保存值同口径）；纵向预算通过行上限夹可见高，与旧列的 MaxWidth 口径一致。
    private void ProjectPreviewRows(double height, double limit)
    {
        var units = new LayoutUnits(RenderScaling, UseLayoutRounding);
        double title = units.Dip(units.Minimum(PreviewTitleHeight));
        var row = (Controls.BrowserPreviewRow)DirectoryPaneGrid.RowDefinitions[3];
        row.SetScale(units.Round ? units.Scale : 0);
        // 展开且可用高度够 192 时内容行下限为 MinPreviewHeight − 标题（与分隔条、保存值共用同一口径），收起或不够时为 0。
        bool available = _previewShown && limit > 0;
        row.MinHeight = available ? Math.Max(0, MinPreviewHeight - title) : 0;
        // 行上限 = 预算 − 标题，按物理像素对齐后由 Grid 夹住绝对行高；预算不足时为 0（只留标题）。
        double maximum = available && limit - title > 0
            ? units.Dip(Controls.BrowserColumnLayout.AlignWidth(limit - title, units.Scale))
            : (available ? double.PositiveInfinity : 0);
        row.MaxHeight = maximum;
        row.Project(new GridLength(Math.Max(0, height)), title);
        DirectoryPaneGrid.RowDefinitions[1].Height = new GridLength(
            units.Dip(height > 0 ? units.Minimum(PreviewSplitterThickness) : 0));
    }
}
