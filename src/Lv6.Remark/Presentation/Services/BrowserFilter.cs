using System.IO;

namespace Lv6.Remark.Presentation.Services;

/// <summary>浏览窗文件类型筛选模式。</summary>
internal enum BrowserFilterKind
{
    All,
    FtifOnly,
    OriginalOnly
}

/// <summary>浏览窗纯内存筛选条件。</summary>
/// <remarks>
/// <see cref="BrowserFilterKind.OriginalOnly"/> 表示当前目录支持的非 <c>.ftif</c> 普通图片；
/// 不读取文件内部轨迹，也不会因为旁边存在同名 <c>.ftif</c> 而隐藏普通原图。
/// 关键词按含扩展名的文件名进行首尾空白裁剪后的 <see cref="StringComparison.OrdinalIgnoreCase"/> 子串匹配。
/// </remarks>
internal readonly record struct BrowserFilter(string Keyword, BrowserFilterKind Kind)
{
    internal static BrowserFilter Empty { get; } = new(string.Empty, BrowserFilterKind.All);

    internal string NormalizedKeyword => (Keyword ?? string.Empty).Trim();

    internal bool IsActive => Kind != BrowserFilterKind.All || NormalizedKeyword.Length > 0;

    internal bool Matches(BrowserFileEntry entry)
    {
        if (!MatchesKind(entry.Format, Kind))
            return false;

        string keyword = NormalizedKeyword;
        return keyword.Length == 0 || entry.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    internal IReadOnlyList<BrowserFileEntry> Apply(
        IReadOnlyList<BrowserFileEntry> files,
        IReadOnlyList<string>? sortedPaths = null)
    {
        if (!IsActive || files.Count == 0)
            return files;

        int count = files.Count;
        bool hasSortedPaths = sortedPaths is not null && sortedPaths.Count == count;
        string keyword = NormalizedKeyword;
        List<BrowserFileEntry>? matched = null;

        for (int i = 0; i < count; i++)
        {
            BrowserFileEntry entry = files[i];
            if (!MatchesKind(entry.Format, Kind))
                continue;

            if (keyword.Length > 0)
            {
                string fileName = hasSortedPaths ? Path.GetFileName(sortedPaths![i]) : entry.FileName;
                if (!fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            matched ??= [];
            matched.Add(entry);
        }

        return matched is null ? [] : matched;
    }

    private static bool MatchesKind(string format, BrowserFilterKind kind) => kind switch
    {
        BrowserFilterKind.FtifOnly => string.Equals(format, "FTIF", StringComparison.OrdinalIgnoreCase),
        BrowserFilterKind.OriginalOnly => format.Length > 0 && !string.Equals(format, "FTIF", StringComparison.OrdinalIgnoreCase),
        _ => true
    };
}
