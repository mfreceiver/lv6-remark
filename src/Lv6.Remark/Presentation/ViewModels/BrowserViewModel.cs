using CommunityToolkit.Mvvm.Input;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.ViewModels;

internal enum BrowserMove { Previous, Next, Up, Down }

/// <summary>界面与命令可消费的已发布目录列表投影；撤行、阻塞读取或挂起时为 <see cref="Empty"/>。</summary>
internal sealed record PublishedListing(long Generation, IReadOnlyList<BrowserFileEntry> Files, string? SelectedPath)
{
    internal static PublishedListing Empty { get; } = new(-1, [], null);

    internal bool IsValid => Generation >= 0;
}

/// <summary>浏览列表的一行：缩略图视图为若干磁贴，详细信息视图为单个文件。</summary>
/// <param name="Group">分组标题行的格式短名；为 null 表示本行是文件行。</param>
/// <param name="GroupCount">分组标题行对应分组的文件数。</param>
internal sealed record BrowserRow(IReadOnlyList<string> Paths, int TileWidth, int TargetEdge,
    string? Group = null, int GroupCount = 0)
{
    /// <summary>本行各文件对应的条目，与 <see cref="Paths"/> 一一对应。</summary>
    public IReadOnlyList<BrowserFileEntry> Entries { get; init; } = [];
}

/// <summary>浏览列表的光标、行布局与键盘导航；只消费 <see cref="PublishedListing"/>。</summary>
internal sealed class BrowserViewModel
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Action<string> _select;
    private PublishedListing _published = PublishedListing.Empty;

    internal BrowserViewModel(Func<string, Task> edit, Action<string> select)
    {
        _select = select;
        EditCommand = new AsyncRelayCommand(
            () => _published.SelectedPath is { } path ? edit(path) : Task.CompletedTask,
            () => _published.SelectedPath is not null);
    }

    internal IAsyncRelayCommand EditCommand { get; }

    internal PublishedListing Published => _published;

    internal int Columns { get; private set; } = 1;

    /// <summary>当前已发布列表的文件条目，顺序与列表一致；撤行、阻塞或挂起时为空。</summary>
    internal IReadOnlyList<BrowserFileEntry> Entries { get; private set; } = [];

    /// <summary>最近一次布局的行；分组时每组之前有一行标题。</summary>
    internal BrowserRow[] Rows { get; private set; } = [];

    private bool _details;
    private int[][] _rowEntries = [];
    private int[] _rowOf = [];
    private int[] _columnOf = [];

    /// <summary>没有选中项时保留的列表光标，键盘导航从它继续。</summary>
    private int _cursor = -1;

    internal void Publish(PublishedListing listing, bool notify = true)
    {
        bool resetCursor = listing.Generation != _published.Generation;
        _published = listing;
        Entries = listing.Files;
        if (!listing.IsValid)
        {
            Rows = [];
            _rowEntries = [];
            _rowOf = [];
            _columnOf = [];
            _cursor = -1;
        }
        else if (resetCursor)
        {
            _cursor = -1;
        }

        if (notify)
        {
            NotifyPublishedChanged();
        }
    }

    internal void NotifyPublishedChanged() => EditCommand.NotifyCanExecuteChanged();

    /// <summary>清空键盘导航游标，筛选变化后首次方向键从第一条可见项开始。</summary>
    internal void ResetCursor() => _cursor = -1;

    internal int SelectedIndex
    {
        get
        {
            var entries = _published.Files;
            string? selected = _published.SelectedPath;
            for (int i = 0; i < entries.Count; i++)
            {
                if (PathComparer.Equals(entries[i].Path, selected))
                {
                    _cursor = i;
                    return i;
                }
            }

            return _cursor >= 0 && _cursor < entries.Count ? _cursor : -1;
        }
    }

    /// <summary>选中项所在的行号，没有选中项时为 -1。</summary>
    internal int CurrentRow
    {
        get
        {
            int index = SelectedIndex;
            return index >= 0 && index < _rowOf.Length ? _rowOf[index] : -1;
        }
    }

    internal static int GetColumnCount(double availableWidth, int thumbnailWidth)
    {
        const int gap = 8;
        return Math.Max(1, (int)((availableWidth + gap) / (thumbnailWidth + gap)));
    }

    /// <summary>按已发布列表重新分行：缩略图视图每行若干磁贴，详细信息视图每行一个文件。</summary>
    internal BrowserRow[] CreateRows(int columns, int tileWidth, int targetEdge, bool details = false, bool groupByFormat = false)
    {
        var entries = _published.Files;
        Entries = entries;
        _details = details;
        int width = details ? 1 : Math.Max(1, columns);
        Columns = width;
        if (!_published.IsValid)
        {
            _rowEntries = [];
            _rowOf = [];
            _columnOf = [];
            return Rows = [];
        }

        var rows = new List<BrowserRow>();
        var rowEntries = new List<int[]>();
        var rowOf = new int[entries.Count];
        var columnOf = new int[entries.Count];
        for (int start = 0; start < entries.Count;)
        {
            string group = entries[start].Format;
            int end = start;
            while (end < entries.Count && (!groupByFormat || entries[end].Format == group))
                end++;

            if (groupByFormat)
            {
                rows.Add(new BrowserRow([], 0, 0, group, end - start));
                rowEntries.Add([]);
            }

            for (int offset = start; offset < end; offset += width)
            {
                int count = Math.Min(width, end - offset);
                var paths = new string[count];
                var files = new BrowserFileEntry[count];
                var indices = new int[count];
                for (int i = 0; i < count; i++)
                {
                    files[i] = entries[offset + i];
                    paths[i] = files[i].Path;
                    indices[i] = offset + i;
                    rowOf[indices[i]] = rows.Count;
                    columnOf[indices[i]] = i;
                }

                rows.Add(new BrowserRow(paths, tileWidth, targetEdge) { Entries = files });
                rowEntries.Add(indices);
            }

            start = end;
        }

        _rowEntries = [.. rowEntries];
        _rowOf = rowOf;
        _columnOf = columnOf;
        return Rows = [.. rows];
    }

    internal static int GetThumbnailEdge(int thumbnailWidth, double renderScaling)
    {
        double scale = double.IsFinite(renderScaling) && renderScaling > 0 ? renderScaling : 1;
        return (int)Math.Clamp(Math.Ceiling(thumbnailWidth * scale / 64) * 64, 256, 1024);
    }

    internal void Move(BrowserMove move)
    {
        var entries = _published.Files;
        if (!_published.IsValid || entries.Count == 0)
        {
            return;
        }

        int index = SelectedIndex;
        int target = index < 0 ? 0 : move switch
        {
            BrowserMove.Previous => Math.Max(0, index - 1),
            BrowserMove.Next => Math.Min(entries.Count - 1, index + 1),
            _ when _details => move == BrowserMove.Down ? Math.Min(entries.Count - 1, index + 1) : Math.Max(0, index - 1),
            BrowserMove.Up => Neighbor(index, -1),
            _ => Neighbor(index, 1)
        };
        if (target < 0)
        {
            return;
        }

        _cursor = target;
        _select(entries[target].Path);
    }

    /// <summary>上下移动到相邻行同列的磁贴；该行较短时落在末项，越过分组标题，遇边界则不动。</summary>
    private int Neighbor(int index, int rowDelta)
    {
        if (index >= _rowOf.Length)
            return -1;

        int next = _rowOf[index] + rowDelta;
        // 分组标题行不承载文件，上下键直接越过它。
        while (next >= 0 && next < _rowEntries.Length && _rowEntries[next].Length == 0)
            next += rowDelta;
        if (next < 0 || next >= _rowEntries.Length)
            return -1;

        int[] candidates = _rowEntries[next];
        return candidates[Math.Min(_columnOf[index], candidates.Length - 1)];
    }
}
