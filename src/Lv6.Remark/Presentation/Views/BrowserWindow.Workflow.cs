using System.Globalization;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Views;

/// <summary>
/// 筛选结果的连续标注入口与浏览批转入口（D154）。两者都只消费 UI 线程上浏览窗当前已发布的可见投影：
/// 不枚举磁盘、不用缩略图完成顺序；投影正在更新时拒绝，而不是给出与屏幕不一致的路径。
/// </summary>
public partial class BrowserWindow
{
    private static readonly CompositeFormat ConvertVisibleFormat = CompositeFormat.Parse(Strings.Workflow_ConvertVisibleFormat);
    private static readonly CompositeFormat ConvertVisibleHintFormat = CompositeFormat.Parse(Strings.Workflow_ConvertVisibleHintFormat);

    /// <summary>浏览窗发起批转：参数为 UI 线程按可见顺序复制的 FTIF 路径；宿主以浏览窗为 owner 复用同一个批转任务。</summary>
    internal event Func<IReadOnlyList<string>, Task>? VisibleConversionRequested;

    /// <summary>
    /// 编辑请求发出时按当前可见顺序建立连续标注队列。先把筛选框里防抖中的查询立即应用（与按 Enter 相同），
    /// 再确认触发项仍属于应用后的投影；投影不可信或触发项不在投影里时返回 <see langword="null"/>，按普通打开处理。
    /// </summary>
    internal FilterResultQueue? CaptureFilterResultQueue(string triggerPath)
    {
        ApplyPendingFilterQuery();
        return TryCaptureVisiblePaths() is { } paths
            ? FilterResultQueue.TryCreate(_session.Folder.Directory, paths, triggerPath, ImageSessionService.PathComparer)
            : null;
    }

    /// <summary>防抖计时器还在走时立即应用筛选框里的查询；被交互守卫或挂起推迟时只登记不应用，随后的捕获会被拒绝。</summary>
    private void ApplyPendingFilterQuery()
    {
        if (_filterDebounceTimer is null)
        {
            return;
        }

        CancelFilterDebounce();
        var target = new BrowserFilter(FilterKeywordBox.Text ?? string.Empty, _requestedFilter.Kind);
        _requestedFilter = target;
        CommitOrDeferFilter(target);
    }

    /// <summary>已发布投影可以代表屏幕上的可见顺序：目录已就绪、没有待应用的筛选、投影对应当前目录代次。</summary>
    private bool CanCaptureFilterProjection =>
        CanDisplayCommittedListing && !_draining && _pendingFilter is null &&
        _model.Published.IsValid && _model.Published.Generation == _session.Folder.Generation;

    /// <summary>按显示顺序复制当前可见投影的路径（含因虚拟化尚未生成控件的行）；投影不可信时返回 <see langword="null"/>。</summary>
    private string[]? TryCaptureVisiblePaths()
    {
        if (!CanCaptureFilterProjection)
        {
            return null;
        }

        var files = _model.Published.Files;
        var paths = new string[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            paths[i] = files[i].Path;
        }

        return paths;
    }

    /// <summary>当前可见顺序里可转换的 FTIF 路径（与批转输入规范化同一判定）；筛选仍在防抖或投影不可信时返回 <see langword="null"/>。</summary>
    private List<string>? TryCaptureConvertVisiblePaths()
    {
        if (_filterDebounceTimer is not null || TryCaptureVisiblePaths() is not { } visible)
        {
            return null;
        }

        var convertible = new List<string>(visible.Length);
        foreach (string path in visible)
        {
            if (BrowserExportService.CanExport(path))
            {
                convertible.Add(path);
            }
        }

        return convertible;
    }

    /// <summary>
    /// 右键菜单打开时刷新「转换当前可见 FTIF(n)…」：数量取当前可见投影里可转换的 FTIF；
    /// 没有可转换项或范围正在更新（筛选仍在防抖、目录切换中）时禁用，说明原因，不拿旧结果猜测。
    /// </summary>
    internal void RefreshConvertVisibleMenuItem(MenuItem item)
    {
        var paths = _closed ? null : TryCaptureConvertVisiblePaths();
        string header = Strings.Workflow_ConvertVisible;
        string hint;
        if (paths is null)
        {
            hint = Strings.Workflow_ConvertVisibleUnavailable;
        }
        else if (paths.Count == 0)
        {
            hint = Strings.Workflow_ConvertVisibleNone;
        }
        else
        {
            header = string.Format(CultureInfo.CurrentCulture, ConvertVisibleFormat, paths.Count);
            hint = string.Format(CultureInfo.CurrentCulture, ConvertVisibleHintFormat, paths.Count);
        }

        item.Header = header;
        item.IsEnabled = paths is { Count: > 0 };
        ToolTip.SetTip(item, hint);
        AutomationProperties.SetName(item, hint);
    }

    /// <summary>把当前可见顺序里的 FTIF 交给宿主批转（复用编辑窗同一个批转对话框与任务）；范围正在更新时提示而不猜测。</summary>
    internal async Task ConvertVisibleFilterResultsAsync()
    {
        var paths = TryCaptureConvertVisiblePaths();
        if (paths is null)
        {
            ReportBrowserError(Strings.Workflow_ConvertVisibleUnavailable);
            return;
        }

        if (paths.Count == 0)
        {
            ReportBrowserError(Strings.Workflow_ConvertVisibleNone);
            return;
        }

        if (VisibleConversionRequested is { } convert)
        {
            await convert(paths);
        }
    }
}
