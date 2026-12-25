using Avalonia.Headless.XUnit;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>按格式分组后的键盘导航：上下键跨过标题行、保持列位，上一张／下一张线性跨组。</summary>
public sealed class BrowserGroupedNavigationTests
{
    private const int Width = 120;

    /// <summary>五个文件：JPG 三个一组、PNG 两个一组。</summary>
    private static async Task<(ImageSessionService Session, BrowserViewModel Model, string[] Paths)> OpenAsync(
        BrowserTestFiles files, int columns, bool details)
    {
        string[] paths =
        [
            files.Add("1.jpg"), files.Add("2.jpg"), files.Add("3.jpg"), files.Add("4.png"), files.Add("5.png"),
        ];
        var session = new ImageSessionService();
        await session.RefreshFolderAsync(files.Directory, TestContext.Current.CancellationToken);
        var model = new BrowserViewModel(_ => Task.CompletedTask, path => session.SelectInBrowser(path));
        void Sync() => model.Publish(new PublishedListing(session.Folder.Generation, session.Folder.Files, session.Selection.Path));
        session.Changed += Sync;
        Sync();
        model.CreateRows(columns, Width, BrowserViewModel.GetThumbnailEdge(Width, renderScaling: 2), details, groupByFormat: true);
        return (session, model, paths);
    }

    [AvaloniaFact]
    public async Task UpAndDownSkipGroupHeadersAndKeepTheColumn()
    {
        using var files = new BrowserTestFiles();
        // 三列：[JPG 标题] [1 2 3] [PNG 标题] [4 5]。
        var (session, model, paths) = await OpenAsync(files, columns: 3, details: false);
        Assert.Equal(["1.jpg", "2.jpg", "3.jpg", "4.png", "5.png"], session.Folder.Files.Select(file => file.FileName));
        Assert.Equal(4, model.Rows.Length);
        Assert.Equal("JPG", model.Rows[0].Group);
        Assert.Equal("PNG", model.Rows[2].Group);

        session.SelectInBrowser(paths[1]);
        model.Move(BrowserMove.Down);
        // 越过 PNG 标题行，落在下一行同列（第二个 PNG）。
        Assert.Equal(paths[4], session.Selection.Path);
        model.Move(BrowserMove.Down);
        // 已是最后一行，停在原处。
        Assert.Equal(paths[4], session.Selection.Path);
        model.Move(BrowserMove.Up);
        // 向上同样越过标题行，回到同列的第二个 JPG。
        Assert.Equal(paths[1], session.Selection.Path);

        session.SelectInBrowser(paths[2]);
        model.Move(BrowserMove.Down);
        // 下一行只有两项，第三列落空时停在该行末项。
        Assert.Equal(paths[4], session.Selection.Path);
        model.Move(BrowserMove.Up);
        Assert.Equal(paths[1], session.Selection.Path);

        session.SelectInBrowser(paths[3]);
        model.Move(BrowserMove.Up);
        Assert.Equal(paths[0], session.Selection.Path);
        model.Move(BrowserMove.Up);
        // 上面只剩标题行，停在原处，不会落到标题上。
        Assert.Equal(paths[0], session.Selection.Path);
    }

    [AvaloniaFact]
    public async Task PreviousAndNextWalkLinearlyAcrossGroups()
    {
        using var files = new BrowserTestFiles();
        var (session, model, paths) = await OpenAsync(files, columns: 3, details: false);

        session.SelectInBrowser(paths[2]);
        model.Move(BrowserMove.Next);
        // 下一张直接进入下一个组，不被标题行拦住。
        Assert.Equal(paths[3], session.Selection.Path);
        model.Move(BrowserMove.Previous);
        Assert.Equal(paths[2], session.Selection.Path);

        session.SelectInBrowser(paths[0]);
        model.Move(BrowserMove.Previous);
        Assert.Equal(paths[0], session.Selection.Path);
        model.Move(BrowserMove.Next);
        Assert.Equal(paths[1], session.Selection.Path);
        session.SelectInBrowser(paths[4]);
        model.Move(BrowserMove.Next);
        Assert.Equal(paths[4], session.Selection.Path);
    }

    [AvaloniaFact]
    public async Task DetailsViewWalksOneEntryPerRowAcrossHeaders()
    {
        using var files = new BrowserTestFiles();
        var (session, model, paths) = await OpenAsync(files, columns: 3, details: true);
        Assert.Equal(1, model.Columns);
        Assert.Equal(7, model.Rows.Length);
        Assert.All(model.Rows.Where(row => row.Group is null), row => Assert.Single(row.Paths));

        session.SelectInBrowser(paths[2]);
        model.Move(BrowserMove.Down);
        // 详细信息视图里上下键即上一条／下一条，越过标题行。
        Assert.Equal(paths[3], session.Selection.Path);
        model.Move(BrowserMove.Up);
        Assert.Equal(paths[2], session.Selection.Path);
        model.Move(BrowserMove.Up);
        model.Move(BrowserMove.Up);
        model.Move(BrowserMove.Up);
        Assert.Equal(paths[0], session.Selection.Path);
    }
}
