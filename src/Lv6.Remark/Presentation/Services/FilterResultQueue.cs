namespace Lv6.Remark.Presentation.Services;

/// <summary>队列槽位跟踪一次路径变更后的结果。</summary>
public enum FilterQueueTrackOutcome
{
    /// <summary>已按实际路径更新槽位，位置保留。</summary>
    Tracked,

    /// <summary>新路径不在队列来源目录内。</summary>
    OutsideDirectory,

    /// <summary>新路径与队列里的其他槽位重复。</summary>
    DuplicatePath
}

/// <summary>
/// 筛选结果连续标注队列（D154）：按编辑请求发出那一刻浏览窗已发布的可见顺序保存的路径快照。
/// 快照不随目录、筛选或缩略图进度变化；当前位置只在候选文档 <c>Applied</c> 且成功安装后移动，
/// 目标丢失、读取失败或取消都不推进也不跳过。首尾不循环。
/// </summary>
internal sealed class FilterResultQueue
{
    private readonly string[] _paths;

    private FilterResultQueue(string directory, string[] paths, int index)
    {
        Directory = directory;
        _paths = paths;
        Index = index;
    }

    /// <summary>队列来源目录（已规范化为不带末尾分隔符的完整路径）。</summary>
    public string Directory { get; }

    /// <summary>当前条目的下标，有效范围恒为 <c>0..Count-1</c>。</summary>
    public int Index { get; private set; }

    public int Count => _paths.Length;

    /// <summary>有序路径快照。槽位路径只在当前条目升级、另存或更名打开后按实际路径原位更新。</summary>
    public IReadOnlyList<string> Paths => _paths;

    public string CurrentPath => _paths[Index];

    public bool HasPrevious => Index > 0;

    public bool HasNext => Index + 1 < _paths.Length;

    /// <summary>当前位置按 1 起算的序号，用于「第 n 张，共 N 张」。</summary>
    public int Position => Index + 1;

    /// <summary>
    /// 从浏览窗已发布的可见投影建立队列。目录为空、投影为空、含空白或重复路径、触发项不在投影里
    /// 或触发项重复时返回 <see langword="null"/>；不凭同名或顺序推测位置，也不枚举磁盘。
    /// </summary>
    public static FilterResultQueue? TryCreate(
        string? directory, IReadOnlyList<string>? visiblePaths, string? triggerPath, StringComparer comparer)
    {
        if (string.IsNullOrWhiteSpace(directory) || visiblePaths is not { Count: > 0 } ||
            string.IsNullOrWhiteSpace(triggerPath))
        {
            return null;
        }

        string normalizedDirectory;
        try
        {
            normalizedDirectory = NormalizeDirectory(directory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var seen = new HashSet<string>(visiblePaths.Count, comparer);
        var paths = new string[visiblePaths.Count];
        int triggerIndex = -1;
        for (int i = 0; i < visiblePaths.Count; i++)
        {
            string? path = visiblePaths[i];
            if (string.IsNullOrWhiteSpace(path) || !seen.Add(path))
            {
                return null;
            }

            paths[i] = path;
            if (comparer.Equals(path, triggerPath))
            {
                if (triggerIndex >= 0)
                {
                    return null;
                }

                triggerIndex = i;
            }
        }

        return triggerIndex < 0 ? null : new FilterResultQueue(normalizedDirectory, paths, triggerIndex);
    }

    /// <summary>
    /// 按快照计算相邻条目。当前文档路径必须与队列当前位置一致，否则 <paramref name="identityLost"/>
    /// 为 true 并返回 <see langword="null"/>；首尾返回 <see langword="null"/>。
    /// </summary>
    public string? ResolveNeighbor(int step, string? activePath, StringComparer comparer, out bool identityLost)
    {
        identityLost = activePath is null || !comparer.Equals(activePath, CurrentPath);
        if (identityLost || step is not (-1) and not 1)
        {
            return null;
        }

        int target = Index + step;
        return target >= 0 && target < _paths.Length ? _paths[target] : null;
    }

    /// <summary>
    /// 候选文档已 <c>Applied</c> 并安装后确认位置：安装路径必须落在来源目录内，且不与目标槽以外的槽位重复。
    /// 满足时目标槽改记实际安装路径（打开过程中按实际格式更名，D165），当前位置移动到该槽。
    /// </summary>
    public FilterQueueTrackOutcome TryConfirmInstalled(int step, string? installedPath, StringComparer comparer)
    {
        if (installedPath is null || step is not (-1) and not 0 and not 1)
        {
            return FilterQueueTrackOutcome.OutsideDirectory;
        }

        int slot = Index + step;
        if (slot < 0 || slot >= _paths.Length)
        {
            return FilterQueueTrackOutcome.OutsideDirectory;
        }

        return Track(installedPath, slot, comparer);
    }

    /// <summary>
    /// 当前文档升级或工程另存成功后（会话身份已由会话服务按 Id 核对）更新当前槽：
    /// 仍在来源目录内且不与其他槽位重复时原位保留位置。
    /// </summary>
    public FilterQueueTrackOutcome TryRelocate(string? newPath, StringComparer comparer) =>
        Track(newPath, Index, comparer);

    /// <summary>相邻槽当前记录的路径（不核对身份），越界返回 <see langword="null"/>。</summary>
    public string? NeighborPath(int step)
    {
        int slot = Index + step;
        return slot >= 0 && slot < _paths.Length ? _paths[slot] : null;
    }

    /// <summary>
    /// 打开相邻条目时按实际格式更名（D165）已确认：把路径与 <paramref name="expectedPath"/> 完全一致的相邻槽
    /// 改记实际新路径，这样随后打开失败时，重试上一张／下一张仍能定位到更名后的文件。
    /// 不移动当前位置，只认路径完全一致的相邻槽，不凭同名、列表新顺序或旧下标推测。
    /// </summary>
    public bool TryTrackRenamedNeighbor(string? expectedPath, string? newPath, StringComparer comparer)
    {
        if (string.IsNullOrWhiteSpace(expectedPath) || string.IsNullOrWhiteSpace(newPath) || !IsInDirectory(newPath, comparer))
        {
            return false;
        }

        for (int step = -1; step <= 1; step += 2)
        {
            int slot = Index + step;
            if (slot < 0 || slot >= _paths.Length || !comparer.Equals(_paths[slot], expectedPath))
            {
                continue;
            }

            for (int i = 0; i < _paths.Length; i++)
            {
                if (i != slot && comparer.Equals(_paths[i], newPath))
                {
                    return false;
                }
            }

            _paths[slot] = newPath;
            return true;
        }

        return false;
    }

    private FilterQueueTrackOutcome Track(string? path, int slot, StringComparer comparer)
    {
        if (path is null || !IsInDirectory(path, comparer))
        {
            return FilterQueueTrackOutcome.OutsideDirectory;
        }

        for (int i = 0; i < _paths.Length; i++)
        {
            if (i != slot && comparer.Equals(_paths[i], path))
            {
                return FilterQueueTrackOutcome.DuplicatePath;
            }
        }

        _paths[slot] = path;
        Index = slot;
        return FilterQueueTrackOutcome.Tracked;
    }

    private bool IsInDirectory(string path, StringComparer comparer)
    {
        try
        {
            return comparer.Equals(NormalizeDirectory(Path.GetDirectoryName(path)), Directory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string NormalizeDirectory(string? directory) =>
        directory is null ? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
}
