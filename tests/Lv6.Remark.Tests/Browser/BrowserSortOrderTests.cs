using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>浏览列表的排序、分组规则与格式工具函数。</summary>
public sealed class BrowserSortOrderTests
{
    private static BrowserFileEntry Entry(string name, long size, int minute) =>
        new(Path.Combine("/样张", name), BrowserFormats.Label(name), size,
            new DateTime(2026, 1, 1, 10, minute, 0, DateTimeKind.Utc));

    private static string[] Names(IEnumerable<BrowserFileEntry> files, BrowserSortOrder order) =>
        BrowserSortOrder.Sort(files, order).Select(file => file.FileName).ToArray();

    [Fact]
    public void SortsByEveryKeyInBothDirections()
    {
        BrowserFileEntry[] files =
        [
            Entry("b.png", 10, 0), Entry("a.jpg", 30, 5), Entry("c.bmp", 20, 10),
        ];

        Assert.Equal(["a.jpg", "b.png", "c.bmp"], Names(files, new BrowserSortOrder(BrowserSortKey.FileName)));
        Assert.Equal(["c.bmp", "b.png", "a.jpg"], Names(files, new BrowserSortOrder(BrowserSortKey.FileName, Descending: true)));
        // 格式按短名的序数顺序：BMP < JPG < PNG。
        Assert.Equal(["c.bmp", "a.jpg", "b.png"], Names(files, new BrowserSortOrder(BrowserSortKey.Format)));
        Assert.Equal(["b.png", "a.jpg", "c.bmp"], Names(files, new BrowserSortOrder(BrowserSortKey.Format, Descending: true)));
        Assert.Equal(["b.png", "c.bmp", "a.jpg"], Names(files, new BrowserSortOrder(BrowserSortKey.Size)));
        Assert.Equal(["a.jpg", "c.bmp", "b.png"], Names(files, new BrowserSortOrder(BrowserSortKey.Size, Descending: true)));
        Assert.Equal(["b.png", "a.jpg", "c.bmp"], Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime)));
        Assert.Equal(["c.bmp", "a.jpg", "b.png"], Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: true)));
        // 输入顺序不被改动。
        Assert.Equal(["b.png", "a.jpg", "c.bmp"], files.Select(file => file.FileName));
    }

    [Fact]
    public void DescendingOnlyAppliesToThePrimaryKeyAndEqualValuesStayInNameOrder()
    {
        BrowserFileEntry[] files =
        [
            Entry("z.png", 10, 3), Entry("a.png", 10, 3), Entry("m.png", 5, 0), Entry("b.png", 10, 3),
        ];

        // 大小或时间相同的文件始终按文件名升序，保证降序列表里顺序稳定。
        Assert.Equal(["a.png", "b.png", "z.png", "m.png"], Names(files, new BrowserSortOrder(BrowserSortKey.Size, Descending: true)));
        Assert.Equal(["m.png", "a.png", "b.png", "z.png"], Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime)));
    }

    [Fact]
    public void GroupingKeepsEachFormatTogetherInShortNameOrder()
    {
        BrowserFileEntry[] files =
        [
            Entry("d.png", 1, 9), Entry("a.png", 9, 1), Entry("b.jpg", 5, 5), Entry("c.tif", 3, 3), Entry("e.bmp", 7, 7),
        ];

        // 分组时组按格式短名排序，组内沿用主排序（修改时间新的在前）。
        Assert.Equal(["e.bmp", "b.jpg", "d.png", "a.png", "c.tif"],
            Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: true, GroupByFormat: true)));
        Assert.Equal(["d.png", "e.bmp", "b.jpg", "c.tif", "a.png"],
            Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: true)));
        // 按格式排序本身就是分组：组按短名升序，组内再按文件名。
        Assert.Equal(["e.bmp", "b.jpg", "a.png", "d.png", "c.tif"],
            Names(files, new BrowserSortOrder(BrowserSortKey.Format)));
    }

    [Fact]
    public void DescendingFormatOrderReversesTheGroupsTooWhileOtherKeysKeepThemAlphabetical()
    {
        BrowserFileEntry[] files =
        [
            Entry("d.png", 1, 9), Entry("a.png", 9, 1), Entry("b.jpg", 5, 5), Entry("c.tif", 3, 3),
        ];

        // 口径：主排序是“格式”且降序时，格式组整体倒序（与资源管理器一致）；组内同格式，再按文件名升序。
        Assert.Equal(["c.tif", "a.png", "d.png", "b.jpg"],
            Names(files, new BrowserSortOrder(BrowserSortKey.Format, Descending: true, GroupByFormat: true)));
        // 其他键升降序只影响组内顺序，组始终按格式短名升序。
        Assert.Equal(["b.jpg", "a.png", "d.png", "c.tif"],
            Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: false, GroupByFormat: true)));
        // 修改时间新的在前: a.png(1) < c.tif(3) < b.jpg(5) < d.png(9)。
        Assert.Equal(["b.jpg", "d.png", "a.png", "c.tif"],
            Names(files, new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: true, GroupByFormat: true)));
    }

    [Fact]
    public void DefaultDirectionIsNewestFirstOnlyForModifiedTime()
    {
        Assert.False(BrowserSortOrder.IsDefaultDescending(BrowserSortKey.FileName));
        Assert.False(BrowserSortOrder.IsDefaultDescending(BrowserSortKey.Format));
        Assert.False(BrowserSortOrder.IsDefaultDescending(BrowserSortKey.Size));
        Assert.True(BrowserSortOrder.IsDefaultDescending(BrowserSortKey.ModifiedTime));
    }

    [Fact]
    public void FormatHelpersFollowExplorerConventions()
    {
        Assert.Equal(["TIF", "FTIF", "JPG", "PNG", "BMP", ""],
            new[] { ".tiff", ".FTIF", ".jpeg", ".png", ".bmp", ".gif" }.Select(extension => BrowserFormats.Label("截图" + extension)).ToArray());
        Assert.Equal(new[] { "BMP", "FTIF", "JPG", "PNG", "TIF" }, BrowserFormats.All);
        Assert.Equal("Ftif", BrowserFormats.BrushToken("FTIF"));
        Assert.Equal("Png", BrowserFormats.BrushToken("PNG"));
        Assert.Equal("", BrowserFormats.BrushToken(""));

        Assert.Equal("0 B", BrowserFormats.FormatSize(0));
        Assert.Equal("1023 B", BrowserFormats.FormatSize(1023));
        Assert.Equal("1 KB", BrowserFormats.FormatSize(1024));
        Assert.Equal("1.5 KB", BrowserFormats.FormatSize(1536));
        Assert.Equal("2 MB", BrowserFormats.FormatSize(2 * 1024 * 1024));
        Assert.Equal("1 GB", BrowserFormats.FormatSize(1024L * 1024 * 1024));

        var local = new DateTime(2026, 1, 1, 10, 4, 0, DateTimeKind.Local);
        Assert.Equal("2026-01-01 10:04", BrowserFormats.FormatModified(local.ToUniversalTime()));
    }

    [Fact]
    public void LargeDirectorySortsIdenticallyToTheOriginalImplementationForEveryOrder()
    {
        // 10000 项：大小与修改时间只有少量取值以制造大量并列，名称混排大小写，覆盖每种键 × 方向 × 分组。
        BrowserFileEntry[] files = BuildLargeDirectory(10_000);
        BrowserSortOrder[] orders =
        [
            new(BrowserSortKey.FileName), new(BrowserSortKey.FileName, Descending: true),
            new(BrowserSortKey.Format), new(BrowserSortKey.Format, Descending: true),
            new(BrowserSortKey.Size), new(BrowserSortKey.Size, Descending: true),
            new(BrowserSortKey.ModifiedTime), new(BrowserSortKey.ModifiedTime, Descending: true),
            new(BrowserSortKey.FileName, Descending: true, GroupByFormat: true),
            new(BrowserSortKey.Size, Descending: true, GroupByFormat: true),
            new(BrowserSortKey.Size, Descending: false, GroupByFormat: true),
            new(BrowserSortKey.ModifiedTime, Descending: true, GroupByFormat: true),
            new(BrowserSortKey.ModifiedTime, Descending: false, GroupByFormat: true),
            new(BrowserSortKey.Format, Descending: true, GroupByFormat: true),
        ];
        var shuffle = new Random(20261219);
        BrowserFileEntry[] shuffled = files.OrderBy(_ => shuffle.Next()).ToArray();

        foreach (BrowserSortOrder order in orders)
        {
            var expected = files.ToList();
            expected.Sort((x, y) => OriginalCompare(order, x, y));
            string[] expectedPaths = expected.Select(file => file.Path).ToArray();

            // 与原实现逐项一致；比较器是全序，输入顺序打乱后结果不变（稳定性）。
            Assert.Equal(expectedPaths, BrowserSortOrder.Sort(files, order).Select(file => file.Path));
            Assert.Equal(expectedPaths, BrowserSortOrder.Sort(shuffled, order).Select(file => file.Path));
        }
    }

    [Fact]
    public void FileNameIsCachedPerEntryInsteadOfBeingReparsedOnEveryAccess()
    {
        var entry = Entry("shot-001.PNG", 1, 0);
        Assert.Equal("shot-001.PNG", entry.FileName);

        // 每次访问返回同一实例：排序比较期间不再重复 Path.GetFileName。
        Assert.True(ReferenceEquals(entry.FileName, entry.FileName));

        // with 表达式改路径后文件名随之更新，不会残留旧值；记录相等性仍只看公开字段。
        var renamed = entry with { Path = Path.Combine("/样张", "renamed.jpg") };
        Assert.Equal("renamed.jpg", renamed.FileName);
        Assert.Equal("shot-001.PNG", entry.FileName);
        Assert.NotEqual(entry, renamed);
        Assert.Equal(entry, entry with { });
    }

    [Fact]
    public void SortedPathsProjectsTheCurrentFileListWithoutAnExtraPathArray()
    {
        var files = new List<BrowserFileEntry> { Entry("b.png", 1, 0), Entry("a.png", 2, 1) };
        var listing = new FolderListing("/样张", [], files, 3);

        IReadOnlyList<string> paths = listing.SortedPaths;
        Assert.Equal(files.Select(file => file.Path).ToArray(), paths.ToArray());
        // 只读投影而非复制：不再是独立分配的字符串数组，同一快照上取到的是同一实例。
        Assert.IsNotType<string[]>(paths);
        Assert.Same(paths, listing.SortedPaths);
        Assert.Equal(files[1].Path, paths[1]);

        // 空列表与非空列表口径一致：都是当前 Files 的投影，而不是一处固定空数组、另一处随列表变化。
        Assert.Empty(new FolderListing(string.Empty, [], [], 1).SortedPaths);
        Assert.Empty((listing with { Files = [] }).SortedPaths);

        // with 表达式改写 Files 后投影立即重新绑定到新列表；原快照不受影响。
        var replacement = new List<BrowserFileEntry> { Entry("c.png", 1, 0), Entry("d.png", 1, 0) };
        var rebound = listing with { Files = replacement };
        Assert.Same(replacement, rebound.Files);
        Assert.Equal(["c.png", "d.png"], rebound.SortedPaths.Select(path => Path.GetFileName(path)));
        Assert.Same(files, listing.Files);
        Assert.Equal(["b.png", "a.png"], listing.SortedPaths.Select(path => Path.GetFileName(path)));

        // 投影是只读视图而非快照副本：已提交的 Files 列表发布后不再改动，因此视图等价于快照；
        // 这里明确断言“随后改动列表，投影同步可见”，避免把视图误当作独立副本。
        replacement.Add(Entry("e.png", 1, 0));
        Assert.Equal(3, rebound.SortedPaths.Count);
        Assert.Equal(replacement[2].Path, rebound.SortedPaths[2]);
    }

    [Fact]
    public void FolderListingKeepsItsPositionalRecordShape()
    {
        var files = new List<BrowserFileEntry> { Entry("b.png", 1, 0) };
        var listing = new FolderListing("/样张", ["子目录"], files, 7);

        // 位置构造、具名实参构造与 Deconstruct 与原位置记录完全一致。
        var named = new FolderListing(Directory: "/样张", Directories: ["子目录"], Files: files, Generation: 7);
        (string directory, var children, var bound, long generation) = named;
        Assert.Equal("/样张", directory);
        Assert.Equal(["子目录"], children.ToArray());
        Assert.Same(files, bound);
        Assert.Equal(7, generation);
        listing.Deconstruct(out string directory2, out var children2, out var files2, out long generation2);
        Assert.Equal(("/样张", 7L, 1), (directory2, generation2, children2.Count));
        Assert.Same(files, files2);

        // with 表达式改写回同一个列表实例时沿用已有投影：与原实现一致（副本共享同一份路径投影），不重新分配。
        var sameList = listing with { Files = files, Generation = 7 };
        Assert.Same(listing.SortedPaths, sameList.SortedPaths);
        Assert.Equal(listing, sameList);

        // 记录相等性只看字段：同一实例的副本相等，内容相同但各自构造的快照沿用它原先的引用语义（互不相等）。
        Assert.Equal(listing, listing with { });
        Assert.NotEqual(listing, named);
        var rebound = listing with { Files = [], Generation = 8 };
        Assert.Equal(8, rebound.Generation);
        Assert.Empty(rebound.SortedPaths);
        Assert.Equal("/样张", rebound.Directory);
    }

    [Fact]
    public void FolderListingEqualityIgnoresTheSortedPathProjection()
    {
        var directories = new List<string> { "子目录" };
        BrowserFileEntry[] emptyFiles = [];

        // 空 Files 复用同一实例：每个快照各自生成的路径投影是不同对象，两个快照仍相等且哈希一致。
        // 这是显式 Equals 对公开记录相等性的有意修订（编译器合成的相等性会把各自生成的投影当作不同状态），
        // 不声称与合成相等性逐项一致。
        var firstEmpty = new FolderListing("/样张", directories, emptyFiles, 3);
        var secondEmpty = new FolderListing("/样张", directories, emptyFiles, 3);
        Assert.NotSame(firstEmpty.SortedPaths, secondEmpty.SortedPaths);
        Assert.Equal(firstEmpty, secondEmpty);
        Assert.Equal(firstEmpty.GetHashCode(), secondEmpty.GetHashCode());

        // 非空 Files 复用同一列表实例同理。
        var files = new List<BrowserFileEntry> { Entry("b.png", 1, 0), Entry("a.png", 2, 1) };
        var first = new FolderListing("/样张", directories, files, 3);
        var second = new FolderListing("/样张", directories, files, 3);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(first, first with { });
        Assert.Equal(first.GetHashCode(), (first with { }).GetHashCode());

        // with 表达式改写 Files：与用新列表直接构造的快照相等，投影随之重新绑定。
        var replacement = new List<BrowserFileEntry> { Entry("c.png", 1, 0) };
        var rebound = first with { Files = replacement };
        Assert.Same(replacement, rebound.Files);
        Assert.Equal(new FolderListing("/样张", directories, replacement, 3), rebound);
        Assert.Equal(rebound.GetHashCode(), new FolderListing("/样张", directories, replacement, 3).GetHashCode());
        Assert.NotEqual(first, rebound);
        Assert.Equal(new FolderListing("/样张", directories, [], 3), first with { Files = [] });

        // 引用语义与其余字段照旧参与比较：Directories / Files 是不同实例、代次或排序设置不同时仍不相等。
        Assert.NotEqual(first, new FolderListing("/样张", ["子目录"], files, 3));
        Assert.NotEqual(first, new FolderListing("/样张", directories, [.. files], 3));
        Assert.NotEqual(first, first with { Generation = 4 });
        Assert.NotEqual(first, first with { SampleEpoch = 5 });
        Assert.NotEqual(first, first with { SortOrder = new BrowserSortOrder(BrowserSortKey.Size) });
        Assert.NotEqual(first, first with { Directory = "/样张/子目录" });

        // 内部目录标识同样是原始字段：取值相同（record struct 值相等）的快照相等，取值不同或缺失时不相等。
        var identified = first with { DirectoryId = new FileObjectId(1, 2, 3) };
        Assert.NotEqual(first, identified);
        Assert.Equal(identified, second with { DirectoryId = new FileObjectId(1, 2, 3) });
        Assert.NotEqual(identified, first with { DirectoryId = new FileObjectId(1, 2, 4) });

        // 哈希集合查找与相等性保持一致：复用同一列表的快照互相命中，任一原始字段不同则查不到。
        var set = new HashSet<FolderListing> { firstEmpty, first, rebound };
        Assert.Contains(secondEmpty, set);
        Assert.Contains(second, set);
        Assert.True(set.Remove(new FolderListing("/样张", directories, replacement, 3)));
        Assert.DoesNotContain(first with { Directory = "/样张/子目录" }, set);
        Assert.DoesNotContain(first with { DirectoryId = new FileObjectId(1, 2, 3) }, set);
        Assert.DoesNotContain(first with { Generation = 4 }, set);
        Assert.Equal(2, set.Count);
    }

    [Fact]
    public void IdenticalFileNamesInDifferentFoldersAreTieBrokenByFullPath()
    {
        var stamp = new DateTime(2026, 1, 1, 10, 4, 0, DateTimeKind.Utc);
        var first = new BrowserFileEntry("/shots/a/shot.png", "PNG", 5, stamp);
        var second = new BrowserFileEntry("/shots/b/shot.png", "PNG", 5, stamp);
        // 文件名、格式、大小、修改时间全部相同：唯一能区分两项的是完整路径。
        Assert.Equal(first.FileName, second.FileName);
        BrowserSortOrder[] orders =
        [
            new(BrowserSortKey.FileName), new(BrowserSortKey.FileName, Descending: true),
            new(BrowserSortKey.Format), new(BrowserSortKey.Format, Descending: true),
            new(BrowserSortKey.Size), new(BrowserSortKey.Size, Descending: true),
            new(BrowserSortKey.ModifiedTime), new(BrowserSortKey.ModifiedTime, Descending: true),
            new(BrowserSortKey.Size, Descending: true, GroupByFormat: true),
            new(BrowserSortKey.ModifiedTime, Descending: true, GroupByFormat: true),
        ];

        // 路径决胜不受升降序影响，始终按完整路径序数升序；输入顺序打乱后结果不变。
        string[] expected = [first.Path, second.Path];
        foreach (BrowserSortOrder order in orders)
        {
            var reference = new List<BrowserFileEntry> { second, first };
            reference.Sort((x, y) => OriginalCompare(order, x, y));
            Assert.Equal(expected, reference.Select(file => file.Path));
            Assert.Equal(expected, BrowserSortOrder.Sort([second, first], order).Select(file => file.Path));
            Assert.Equal(expected, BrowserSortOrder.Sort([first, second], order).Select(file => file.Path));
        }
    }

    [Fact]
    public void EntryKeepsItsPublicShapeNamedArgumentsDeconstructAndEquality()
    {
        var stamp = new DateTime(2026, 1, 1, 10, 4, 0, DateTimeKind.Utc);
        var entry = new BrowserFileEntry(Path: "/样张/a.png", Format: "PNG", Size: 5, LastWriteTimeUtc: stamp);
        Assert.Equal("a.png", entry.FileName);

        // 具名实参与位置实参可互换；Deconstruct 与位置记录一致。
        Assert.Equal(entry, new BrowserFileEntry("/样张/a.png", "PNG", 5, stamp));
        entry.Deconstruct(out string path, out string format, out long size, out DateTime modified);
        Assert.Equal(("/样张/a.png", "PNG", 5L, stamp), (path, format, size, modified));
        (string tuplePath, string tupleFormat, long tupleSize, DateTime tupleModified) = entry;
        Assert.Equal((path, format, size, modified), (tuplePath, tupleFormat, tupleSize, tupleModified));

        // 缓存的文件名不参与相等性判定以外的任何状态：值相同即相等，改任一字段即不等。
        Assert.NotEqual(entry, entry with { Size = 6 });
        Assert.NotEqual(entry, entry with { Format = "JPG" });
        Assert.NotEqual(entry, entry with { LastWriteTimeUtc = stamp.AddMinutes(1) });
        var renamed = entry with { Path = "/样张/b.png" };
        Assert.NotEqual(entry, renamed);
        Assert.Equal(renamed, new BrowserFileEntry("/样张/b.png", "PNG", 5, stamp));
        Assert.Equal("b.png", renamed.FileName);
    }

    /// <summary>原实现（D138 之前）的比较器：每次比较都重新 <see cref="Path.GetFileName(string)"/>，作为排序结果的基准。</summary>
    private static int OriginalCompare(BrowserSortOrder order, BrowserFileEntry x, BrowserFileEntry y)
    {
        static string FileName(BrowserFileEntry file) => Path.GetFileName(file.Path);
        static int Directed(int value, bool descending) => descending ? -value : value;
        static int Key(BrowserFileEntry x, BrowserFileEntry y, BrowserSortKey key) => key switch
        {
            BrowserSortKey.Size => x.Size.CompareTo(y.Size),
            BrowserSortKey.ModifiedTime => x.LastWriteTimeUtc.CompareTo(y.LastWriteTimeUtc),
            _ => ImageSessionService.PathComparer.Compare(FileName(x), FileName(y))
        };

        int compared = 0;
        if (order.GroupByFormat || order.Key == BrowserSortKey.Format)
            compared = Directed(string.CompareOrdinal(x.Format, y.Format),
                order.Key == BrowserSortKey.Format && order.Descending);
        if (compared == 0 && order.Key != BrowserSortKey.Format)
            compared = Directed(Key(x, y, order.Key), order.Descending);
        if (compared != 0)
            return compared;

        int byName = ImageSessionService.PathComparer.Compare(FileName(x), FileName(y));
        return byName != 0 ? byName : string.CompareOrdinal(x.Path, y.Path);
    }

    private static BrowserFileEntry[] BuildLargeDirectory(int count)
    {
        string[] extensions = ["bmp", "ftif", "jpg", "jpeg", "png", "tif", "tiff"];
        var files = new BrowserFileEntry[count];
        for (int i = 0; i < count; i++)
        {
            // 名称混排大小写；每 97 项出现一对仅大小写不同的名称，覆盖同名列按路径兜底的分支。
            string stem = i % 97 == 0 ? "IMG-" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture)
                : i % 97 == 1 ? "img-" + (i - 1).ToString("D5", System.Globalization.CultureInfo.InvariantCulture)
                : "img-" + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
            files[i] = Entry(stem + "." + extensions[i % extensions.Length], i % 7, i % 11);
        }

        return files;
    }
}

