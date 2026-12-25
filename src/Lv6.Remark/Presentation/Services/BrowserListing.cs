using System.IO;

namespace Lv6.Remark.Presentation.Services;

/// <summary>浏览器展示的图片格式及其短名。</summary>
public static class BrowserFormats
{
    /// <summary>按短名的序数顺序排列的全部格式，分组标题沿用此顺序。</summary>
    public static IReadOnlyList<string> All { get; } = ["BMP", "FTIF", "JPG", "PNG", "TIF"];

    /// <summary>返回文件对应的格式短名；不支持的扩展名返回空字符串。</summary>
    public static string Label(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".ftif" => "FTIF",
        ".tiff" or ".tif" => "TIF",
        ".jpg" or ".jpeg" => "JPG",
        ".png" => "PNG",
        ".bmp" => "BMP",
        _ => string.Empty
    };

    /// <summary>格式短名对应的主题画刷记号，例如 FTIF 对应 Ftif。</summary>
    public static string BrushToken(string format) =>
        format.Length == 0 ? string.Empty : char.ToUpperInvariant(format[0]) + format[1..].ToLowerInvariant();

    /// <summary>把字节数写成带单位的短文本，例如 1.4 MB；与资源管理器的进位方式一致（1024）。</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }

    /// <summary>“详细信息”视图里的修改时间文本（本地时间，精确到分钟）。</summary>
    public static string FormatModified(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>浏览列表中的一个图片文件及其列表元数据。</summary>
/// <remarks>
/// 文件名在构造时计算一次并缓存；排序与筛选期间不再重复解析路径。
/// 公开形状与原位置记录完全一致：构造参数名与顺序、<see cref="Deconstruct"/>、记录相等性与
/// <see langword="with"/> 表达式都不变；缓存只在 <see cref="Path"/> 赋值时重算，改路径后不会残留旧文件名。
/// </remarks>
public sealed record BrowserFileEntry
{
    public BrowserFileEntry(string Path, string Format, long Size, DateTime LastWriteTimeUtc)
    {
        this.Path = Path;
        this.Format = Format;
        this.Size = Size;
        this.LastWriteTimeUtc = LastWriteTimeUtc;
    }

    private string _path = null!;
    private string _fileName = null!;

    public string Path
    {
        get => _path;
        init
        {
            _path = value;
            _fileName = System.IO.Path.GetFileName(value) ?? string.Empty;
        }
    }

    public string Format { get; init; }

    public long Size { get; init; }

    public DateTime LastWriteTimeUtc { get; init; }

    /// <summary>含扩展名的文件名。</summary>
    public string FileName => _fileName;

    public void Deconstruct(out string Path, out string Format, out long Size, out DateTime LastWriteTimeUtc)
    {
        Path = _path;
        Format = this.Format;
        Size = this.Size;
        LastWriteTimeUtc = this.LastWriteTimeUtc;
    }
}

/// <summary>文件夹内容的有序快照；子文件夹按名称排序，文件按浏览列表的当前顺序排列。</summary>
/// <remarks>
/// 公开形状与原位置记录一致：构造参数名与顺序、<see cref="Deconstruct"/> 与 <see langword="with"/> 表达式都不变。
/// <see cref="SortedPaths"/> 是 <see cref="Files"/> 的只读投影，在构造或 <see langword="with"/> 改写
/// <see cref="Files"/> 时重新绑定，因此始终对应当前的文件列表，且不额外复制一份完整路径数组。
/// 相等性则是显式实现的有意修订，见 <see cref="Equals(FolderListing?)"/>。
/// </remarks>
public sealed record FolderListing
{
    public FolderListing(string Directory, IReadOnlyList<string> Directories, IReadOnlyList<BrowserFileEntry> Files, long Generation)
    {
        this.Directory = Directory;
        this.Directories = Directories;
        this.Files = Files;
        this.Generation = Generation;
    }

    private IReadOnlyList<BrowserFileEntry> _files = null!;
    private IReadOnlyList<string> _sortedPaths = null!;

    public string Directory { get; init; }

    public IReadOnlyList<string> Directories { get; init; }

    public long Generation { get; init; }

    public IReadOnlyList<BrowserFileEntry> Files
    {
        get => _files;
        init
        {
            // 改写成同一个列表实例时沿用已有投影（不重新分配）；换成别的列表才重新绑定。
            if (!ReferenceEquals(_files, value))
            {
                _files = value;
                _sortedPaths = new SortedPathList(value);
            }
        }
    }

    /// <summary>按列表顺序排列的文件完整路径（<see cref="Files"/> 的只读投影，不额外复制；随 <see cref="Files"/> 一起绑定）。</summary>
    public IReadOnlyList<string> SortedPaths => _sortedPaths;

    /// <summary>枚举该目录时读取到的目录对象标识；读取失败或枚举期间变化时为 null。</summary>
    internal FileObjectId? DirectoryId { get; init; }

    /// <summary>枚举该目录时采用的排序与分组规则。</summary>
    internal BrowserSortOrder SortOrder { get; init; } = new();

    /// <summary>枚举开始前采集的单调取样时钟。</summary>
    internal long SampleEpoch { get; init; }

    public void Deconstruct(out string Directory, out IReadOnlyList<string> Directories,
        out IReadOnlyList<BrowserFileEntry> Files, out long Generation)
    {
        Directory = this.Directory;
        Directories = this.Directories;
        Files = _files;
        Generation = this.Generation;
    }

    /// <summary>
    /// 相等性只看原始记录字段：目录、子目录列表、文件列表、代次与内部取样信息。
    /// <see cref="SortedPaths"/> 只是随 <see cref="Files"/> 一起生成的只读投影，不是独立状态，
    /// 每次构造都会产生新的包装对象，因此不参与比较。
    /// </summary>
    /// <remarks>
    /// 这是对公开记录相等性的一次有意修订，而不是与旧版完全一致的复刻：编译器为 record 合成的相等性
    /// 逐个实例字段比较，会把各自生成的投影包装对象当作不同状态。显式实现排除投影后，复用同一子目录列表
    /// 与同一文件列表（含空列表）构造的两个快照相等且哈希一致；除此之外仍沿用各字段原有的引用／值语义。
    /// </remarks>
    public bool Equals(FolderListing? other) =>
        other is not null
        && EqualityContract == other.EqualityContract
        && EqualityComparer<string>.Default.Equals(Directory, other.Directory)
        && EqualityComparer<IReadOnlyList<string>>.Default.Equals(Directories, other.Directories)
        && EqualityComparer<IReadOnlyList<BrowserFileEntry>>.Default.Equals(Files, other.Files)
        && EqualityComparer<long>.Default.Equals(Generation, other.Generation)
        && EqualityComparer<FileObjectId?>.Default.Equals(DirectoryId, other.DirectoryId)
        && EqualityComparer<BrowserSortOrder>.Default.Equals(SortOrder, other.SortOrder)
        && EqualityComparer<long>.Default.Equals(SampleEpoch, other.SampleEpoch);

    /// <summary>与 <see cref="Equals(FolderListing?)"/> 配套：哈希只由原始记录字段决定，同样不含 <see cref="SortedPaths"/> 投影。</summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.Add(Directory);
        hash.Add(Directories);
        hash.Add(Files);
        hash.Add(Generation);
        hash.Add(DirectoryId);
        hash.Add(SortOrder);
        hash.Add(SampleEpoch);
        return hash.ToHashCode();
    }

    private sealed class SortedPathList(IReadOnlyList<BrowserFileEntry> files) : IReadOnlyList<string>
    {
        public int Count => files.Count;

        public string this[int index] => files[index].Path;

        public IEnumerator<string> GetEnumerator()
        {
            for (int i = 0; i < files.Count; i++)
            {
                yield return files[i].Path;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary>浏览列表的排序、分组规则。</summary>
/// <remarks>降序只作用于主字段，取值相同的文件始终按文件名升序，保证顺序稳定。</remarks>
public sealed record BrowserSortOrder(BrowserSortKey Key = BrowserSortKey.FileName, bool Descending = false,
    bool GroupByFormat = false)
{
    private static readonly BrowserSortOrder DefaultOrder = new();
    private static readonly EntryComparer DefaultOrderComparer = new(DefaultOrder);

    /// <summary>首次改按某个字段排序时采用的方向：修改时间最新的在前（与资源管理器一致），其余升序。</summary>
    public static bool IsDefaultDescending(BrowserSortKey key) => key == BrowserSortKey.ModifiedTime;

    /// <summary>按该顺序排列文件；分组时同格式的文件相邻，各组按格式短名排序。</summary>
    internal static List<BrowserFileEntry> Sort(IEnumerable<BrowserFileEntry> files, BrowserSortOrder order)
    {
        // 输入集合保持原样（调用方可能复用），排序在副本上进行；比较器只读缓存的文件名，不再解析路径。
        var sorted = files.ToList();
        sorted.Sort(order.Equals(DefaultOrder) ? DefaultOrderComparer : new EntryComparer(order));
        return sorted;
    }

    private sealed class EntryComparer(BrowserSortOrder order) : IComparer<BrowserFileEntry>
    {
        public int Compare(BrowserFileEntry? x, BrowserFileEntry? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            int compared = 0;
            if (order.GroupByFormat || order.Key == BrowserSortKey.Format)
                compared = Directed(string.CompareOrdinal(x.Format, y.Format),
                    order.Key == BrowserSortKey.Format && order.Descending);
            if (compared == 0 && order.Key != BrowserSortKey.Format)
                compared = Directed(Key(x, y, order.Key), order.Descending);
            if (compared != 0)
                return compared;

            int byName = ImageSessionService.PathComparer.Compare(x.FileName, y.FileName);
            return byName != 0 ? byName : string.CompareOrdinal(x.Path, y.Path);
        }

        private static int Directed(int value, bool descending) => descending ? -value : value;

        private static int Key(BrowserFileEntry x, BrowserFileEntry y, BrowserSortKey key) => key switch
        {
            BrowserSortKey.Size => x.Size.CompareTo(y.Size),
            BrowserSortKey.ModifiedTime => x.LastWriteTimeUtc.CompareTo(y.LastWriteTimeUtc),
            _ => ImageSessionService.PathComparer.Compare(x.FileName, y.FileName)
        };
    }
}
