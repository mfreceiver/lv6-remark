using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Controls;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// D119：目录树是数据驱动的虚拟化树，只为可视行生成行容器。同级目录成千上万时（真实 /tmp 曾积到 5400 多个），
/// 定位与关闭的耗时不得随同级目录数增长。
/// </summary>
public sealed class DirectoryTreeScaleTests
{
    /// <summary>定位后允许存在的行容器上限：与视口能显示的行数同一量级，远小于同级目录数。</summary>
    private const int RealizedRowLimit = 64;

    /// <summary>定位（含把目标行滚入视口）的耗时上限；容器模型下 5000 个同级目录约 10 s。</summary>
    private static readonly TimeSpan LocateBudget = TimeSpan.FromSeconds(3);

    /// <summary>关窗并清空树的耗时上限；容器模型下仅这棵树关闭就要 1 s 以上，装进 BrowserWindow 后 8 s 以上。</summary>
    private static readonly TimeSpan CloseBudget = TimeSpan.FromSeconds(1);

    private readonly ITestOutputHelper _output;

    public DirectoryTreeScaleTests(ITestOutputHelper output) => _output = output;

    [AvaloniaTheory]
    [InlineData(50)]
    [InlineData(5000)]
    public async Task LocatingADirectoryRealizesOnlyRowsNearTheViewport(int siblings)
    {
        using var files = new SiblingDirectories(siblings);
        var tree = ShowTree(files, out var window);
        try
        {
            await LocateAsync(tree, files);
            int realized = RealizedRows(tree).Count();
            _output.WriteLine($"{siblings} 个同级目录：定位后实现 {realized} 个行容器。");
            Assert.True(realized <= RealizedRowLimit,
                $"定位后实现了 {realized} 个行容器，超过上限 {RealizedRowLimit}（{siblings} 个同级目录）。");
        }
        finally
        {
            window.Close();
            tree.Close();
        }
    }

    [AvaloniaFact]
    public async Task LocatedDirectoryIsSelectedRealizedAndInsideTheViewport()
    {
        using var files = new SiblingDirectories(5000);
        var tree = ShowTree(files, out var window);
        try
        {
            var target = await LocateAsync(tree, files);
            Assert.Same(target, tree.SelectedItem);
            var row = Assert.IsAssignableFrom<TreeViewItem>(RowOf(tree, target));
            Assert.True(row.IsSelected);
            Point top = row.TranslatePoint(default, tree) is { } point
                ? point
                : throw new InvalidOperationException("目标行的容器不在可视树里。");
            double bottom = top.Y + row.Bounds.Height;
            _output.WriteLine($"目标行纵坐标 {top.Y:F0}–{bottom:F0}，树高 {tree.Bounds.Height:F0}。");
            // 布局取整可能差 1 px，其余必须整行落在视口内。
            Assert.True(top.Y >= -1 && bottom <= tree.Bounds.Height + 1,
                $"目标行位于纵坐标 {top.Y:F0}–{bottom:F0}，不在高 {tree.Bounds.Height:F0} 的视口内。");
        }
        finally
        {
            window.Close();
            tree.Close();
        }
    }

    [AvaloniaFact]
    public async Task LocatingAmongThousandsOfSiblingsIsFast()
    {
        using var files = new SiblingDirectories(5000);
        var tree = ShowTree(files, out var window);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await LocateAsync(tree, files);
            stopwatch.Stop();
            _output.WriteLine($"定位耗时 {stopwatch.ElapsedMilliseconds} ms。");
            Assert.True(stopwatch.Elapsed <= LocateBudget,
                $"5000 个同级目录时定位耗时 {stopwatch.Elapsed.TotalSeconds:F1} s，超过 {LocateBudget.TotalSeconds:F0} s 上限。");
        }
        finally
        {
            window.Close();
            tree.Close();
        }
    }

    [AvaloniaFact]
    public async Task DeepLongNameAmongThousandsOfSiblingsKeepsTheLocateBudget()
    {
        using var files = new SiblingDirectories(5000);
        string path = files.Target;
        for (int i = 0; i < 12; i++)
            path = Path.Combine(path, $"第{i}层目录");
        path = Directory.CreateDirectory(Path.Combine(path, new string('W', 90))).FullName;

        var tree = ShowTree(files, out var window);
        ScrollViewer.SetHorizontalScrollBarVisibility(tree, ScrollBarVisibility.Auto);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            await tree.ShowLocationAsync(path);
            Dispatcher.UIThread.RunJobs();
            tree.UpdateLayout();
            stopwatch.Stop();
            int count = RealizedRows(tree).Count();
            _output.WriteLine($"5000 个同级目录后深层长名定位耗时 {stopwatch.ElapsedMilliseconds} ms，实现 {count} 行。");
            Assert.True(stopwatch.Elapsed <= LocateBudget);
            Assert.InRange(count, 1, RealizedRowLimit);
            var target = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
            Assert.Equal(path, target.DirectoryPath);
            var row = Assert.IsType<TreeViewItem>(RowOf(tree, target));
            var text = Assert.IsType<TextBlock>(Assert.IsType<Grid>(NavigationTests.HeaderVisual(row)).Children[1]);
            var view = tree.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
            var position = text.TranslatePoint(default, view)!.Value;
            Assert.True(text.TextLayout.Width > view.Viewport.Width);
            Assert.Equal(0, position.X, 3);
            Assert.InRange(position.Y, 0, view.Viewport.Height - text.Bounds.Height + 1);
        }
        finally
        {
            window.Close();
            tree.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClosingAfterLocatingAmongThousandsOfSiblingsIsFast()
    {
        using var files = new SiblingDirectories(5000);
        var tree = ShowTree(files, out var window);
        await LocateAsync(tree, files);
        var stopwatch = Stopwatch.StartNew();
        // 与 BrowserWindow 的关闭顺序一致：先关窗（拆除可视树），再清空树。
        window.Close();
        tree.Close();
        Dispatcher.UIThread.RunJobs();
        stopwatch.Stop();
        _output.WriteLine($"关闭耗时 {stopwatch.ElapsedMilliseconds} ms。");
        Assert.True(stopwatch.Elapsed <= CloseBudget,
            $"5000 个同级目录时关闭耗时 {stopwatch.Elapsed.TotalSeconds:F1} s，超过 {CloseBudget.TotalSeconds:F0} s 上限。");
    }

    /// <summary>建一棵只认测试目录树的树控件并显示出来；视口很矮，容不下几行。</summary>
    private static DirectoryTree ShowTree(SiblingDirectories files, out Window window)
    {
        var tree = new DirectoryTree();
        tree.SetDriveProvider(new SingleDriveProvider(new BrowserDrive(files.Root, string.Empty)));
        window = new Window { Content = tree, Width = 320, Height = 240 };
        window.Show();
        return tree;
    }

    /// <summary>定位到目标目录，等到它的行容器实现（定位把这一步登记到 Loaded 优先级执行）。</summary>
    private static async Task<DirectoryTreeItem> LocateAsync(DirectoryTree tree, SiblingDirectories files)
    {
        await tree.ShowLocationAsync(files.Target);
        var target = Assert.IsType<DirectoryTreeItem>(tree.SelectedItem);
        Assert.Equal(files.Target, target.DirectoryPath);
        for (int attempt = 0; ; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            tree.UpdateLayout();
            if (RowOf(tree, target) is not null)
                return target;
            Assert.True(attempt < 250, "定位后目标行的容器没有实现。");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// 目标数据节点当前对应的行容器：虚拟化树的行容器以数据节点为 DataContext，节点自己充当行时就是它本身；
    /// 尚未实现时为 null。
    /// </summary>
    private static TreeViewItem? RowOf(DirectoryTree tree, DirectoryTreeItem target) =>
        RealizedRows(tree).FirstOrDefault(row => ReferenceEquals(row, target) || ReferenceEquals(row.DataContext, target));

    private static IEnumerable<TreeViewItem> RealizedRows(DirectoryTree tree) =>
        tree.GetVisualDescendants().OfType<TreeViewItem>();

    private sealed class SingleDriveProvider(BrowserDrive drive) : IDriveProvider
    {
        public IReadOnlyList<BrowserDrive> GetDrives() => [drive];
    }

    /// <summary>在临时目录下造 <see cref="Count"/> 个同级子目录；目标取排序最后一个，离视口最远。</summary>
    private sealed class SiblingDirectories : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"lv6-scale-{Guid.NewGuid():N}");
        public int Count { get; }
        public string Target { get; }

        public SiblingDirectories(int count)
        {
            Count = count;
            Directory.CreateDirectory(Root);
            for (int i = 0; i < count; i++)
                Directory.CreateDirectory(Path.Combine(Root, NameOf(i)));
            Target = Path.Combine(Root, NameOf(count - 1));
        }

        private static string NameOf(int index) => $"d{index:D5}";

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, true);
        }
    }
}
