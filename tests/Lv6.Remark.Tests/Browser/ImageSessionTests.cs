using Avalonia.Headless.XUnit;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed class ImageSessionTests
{
    [AvaloniaFact]
    public async Task SelectionSortingAndRefreshPreserveDirtyDocumentIdentity()
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("one/a.png");
        string b = files.Add("one/b.JPG");
        string sameName = files.Add("two/a.png");
        files.Add("one/ignore.txt");
        File.SetLastWriteTimeUtc(a, DateTime.UnixEpoch);
        var session = new ImageSessionService();

        await session.RefreshFolderAsync(Path.GetDirectoryName(a)!, TestContext.Current.CancellationToken);
        Assert.Equal([a, b], session.Folder.SortedPaths);
        session.BeginOpen(Path.Combine(Path.GetDirectoryName(a)!, ".", "a.png"));
        session.Install(new SessionDocument(a, false, false, false, SessionFileStamp.Read(a)), EntryOrigin.Browser);
        Assert.Null(session.PendingOpenPath);
        var identity = session.Active!.Id;
        long revision = session.RecordEdit(identity);

        session.SelectInBrowser(b);
        await session.RefreshFolderAsync(Path.GetDirectoryName(a)!,
            new BrowserSortOrder(BrowserSortKey.ModifiedTime, Descending: true), TestContext.Current.CancellationToken);
        Assert.Equal([b, a], session.Folder.SortedPaths);
        Assert.Equal(b, session.Selection.Path);
        await session.RefreshFolderAsync(Path.GetDirectoryName(sameName)!, TestContext.Current.CancellationToken);
        Assert.Null(session.Selection.Path);
        session.SelectInBrowser(sameName);

        Assert.Equal(sameName, session.Selection.Path);
        Assert.Equal(a, session.Active!.Path);
        Assert.Equal(identity, session.Active.Id);
        Assert.Equal(revision, session.Active.Revision);
        Assert.True(session.Active.IsDirty);
    }

    [Fact]
    public void CancelAndStaleCommitPreserveCurrentRevision()
    {
        using var files = new BrowserTestFiles();
        string a = files.Add("a.png");
        string b = files.Add("b.ftif");
        var session = new ImageSessionService();
        session.BeginOpen(a);
        session.Install(new SessionDocument(a, false, false, false, SessionFileStamp.Read(a)), EntryOrigin.DirectFile);
        var identity = session.Active!.Id;
        long first = session.RecordEdit(identity);
        long second = session.RecordEdit(identity);
        session.BeginOpen(b);
        Assert.Equal(b, session.PendingOpenPath);
        session.CancelOpen();

        var stamp = SessionFileStamp.Read(b);
        session.MarkCommitted(identity, first, b, stamp);
        Assert.Equal(a, session.Active!.Path);
        Assert.True(session.Active.IsDirty);

        (string, string)? committed = null;
        session.Committed += (oldPath, newPath) => committed = (oldPath, newPath);
        session.MarkCommitted(identity, second, b, stamp);
        Assert.Equal((a, b), committed);
        Assert.Equal(b, session.Active!.Path);
        Assert.Equal(stamp, session.Active.OpeningStamp);
        Assert.False(session.Active.IsDirty);
        Assert.True(session.Active.IsFtifProject);
        session.RestoreRevision(identity, first);
        Assert.True(session.Active.IsDirty);
        session.RestoreRevision(identity, second);
        Assert.False(session.Active.IsDirty);
        session.RestoreRevision(identity, first);
        Assert.True(session.RecordEdit(identity) > second);
    }

    [AvaloniaFact]
    public async Task GridMovesToLastItemOfShortRowAndStopsAtBoundaries()
    {
        using var files = new BrowserTestFiles();
        var paths = Enumerable.Range(1, 4).Select(index => files.Add($"{index}.bmp")).ToArray();
        var session = new ImageSessionService();
        await session.RefreshFolderAsync(files.Directory, TestContext.Current.CancellationToken);
        var vm = new BrowserViewModel(_ => Task.CompletedTask, path => session.SelectInBrowser(path));
        void Sync() => vm.Publish(new PublishedListing(session.Folder.Generation, session.Folder.Files, session.Selection.Path));
        session.Changed += Sync;
        Sync();
        const int width = 120;
        var rows = vm.CreateRows(BrowserViewModel.GetColumnCount(400, width), width,
            BrowserViewModel.GetThumbnailEdge(width, renderScaling: 2));
        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal(width, row.TileWidth);
            Assert.Equal(256, row.TargetEdge);
        });
        Assert.Equal(3, vm.Columns);
        session.SelectInBrowser(paths[1]);

        vm.Move(BrowserMove.Down);
        Assert.Equal(paths[3], session.Selection.Path);
        vm.Move(BrowserMove.Down);
        Assert.Equal(paths[3], session.Selection.Path);
        vm.Move(BrowserMove.Next);
        Assert.Equal(paths[3], session.Selection.Path);
        vm.Move(BrowserMove.Up);
        // paths[3] 落在末行首列（短行不足时取末项），向上即回到上一行的首列。
        Assert.Equal(paths[0], session.Selection.Path);
        vm.Move(BrowserMove.Previous);
        // Previous 到首个文件即停。
        Assert.Equal(paths[0], session.Selection.Path);
        vm.Move(BrowserMove.Previous);
        Assert.Equal(paths[0], session.Selection.Path);
    }

    [Fact]
    public async Task BeginOpenAsyncRereadsPendingFileIdWhenPublishCompletesDuringRead()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("published.png", [1, 2, 3]);
        var session = new ImageSessionService();
        var publishedId = new FileObjectId(1, 2, 3);
        int reads = 0;
        session.ReadPendingOpenFileId = _ =>
        {
            reads++;
            if (reads == 1)
            {
                // 模拟在读取文件 ID 期间一次传输发布完成：第一次读到的 null 必须作废并重读。
                Assert.True(session.TryReserveTransfer((null, null), TestContext.Current.CancellationToken));
                session.FinishTransfer();
                return null;
            }
            return publishedId;
        };

        await session.BeginOpenAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(2, reads);
        Assert.Equal(path, session.PendingOpenPath);
        Assert.Equal(publishedId, session.PendingOpenFileId);
        session.EndSession();
        Assert.Null(session.PendingOpenPath);
        Assert.Null(session.PendingOpenFileId);
    }
}

internal sealed class BrowserTestFiles : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), $"lv6-browser-{Guid.NewGuid():N}");

    internal IDriveProvider DriveProvider => new FixtureDriveProvider(Directory);

    private sealed class FixtureDriveProvider(string directory) : IDriveProvider
    {
        public IReadOnlyList<BrowserDrive> GetDrives() => [new(directory, "")];
    }

    public string Add(string relative, byte[]? contents = null)
    {
        string path = Path.Combine(Directory, relative);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, contents ?? []);
        return path;
    }

    public void Dispose()
    {
        if (System.IO.Directory.Exists(Directory))
        {
            System.IO.Directory.Delete(Directory, true);
        }
    }
}
