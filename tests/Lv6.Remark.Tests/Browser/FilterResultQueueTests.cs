using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// 筛选结果连续标注队列（D154）：快照按可见顺序建立、首尾不循环、位置只在目标成功安装后推进，
/// 升级／另存／更名只按实际路径原位更新槽位。全部用例不访问磁盘。
/// </summary>
public sealed class FilterResultQueueTests
{
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "lv6-queue-tests");

    private static string P(string name) => Path.Combine(Root, name);

    private static FilterResultQueue Create(params string[] names) =>
        Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(Root, names, names[0], Comparer));

    [Fact]
    public void TryCreateReturnsNullWhenTheTriggerIsMissingFromTheProjection()
    {
        string[] visible = [P("a.png"), P("b.png")];

        Assert.Null(FilterResultQueue.TryCreate(null, visible, visible[0], Comparer));
        Assert.Null(FilterResultQueue.TryCreate(" ", visible, visible[0], Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, null, visible[0], Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, [], visible[0], Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, visible, null, Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, visible, " ", Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, visible, P("missing.png"), Comparer));
    }

    [Fact]
    public void TryCreateRejectsBlankOrDuplicatePathsAndDuplicateTriggers()
    {
        Assert.Null(FilterResultQueue.TryCreate(Root, [P("a.png"), "  ", P("b.png")], P("a.png"), Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, [P("a.png"), P("b.png"), P("a.png")], P("a.png"), Comparer));
        Assert.Null(FilterResultQueue.TryCreate(Root, [P("a.png"), P("A.png")], P("a.png"), Comparer));
    }

    [Fact]
    public void TryCreateKeepsTheTriggerPositionAndTheVisibleOrderWithoutTouchingDisk()
    {
        string trigger = P("missing-on-disk.png");
        var queue = Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(
            Path.Combine(Root, "nested") + Path.DirectorySeparatorChar,
            [P("nested/a.png"), trigger, P("nested/c.png"), P("nested/d.png")],
            trigger, Comparer));

        Assert.Equal(Path.Combine(Root, "nested"), queue.Directory);
        Assert.Equal(4, queue.Count);
        Assert.Equal(1, queue.Index);
        Assert.Equal(2, queue.Position);
        Assert.Equal(trigger, queue.CurrentPath);
        Assert.Equal([P("nested/a.png"), trigger, P("nested/c.png"), P("nested/d.png")], queue.Paths);
        Assert.True(queue.HasPrevious);
        Assert.True(queue.HasNext);
        Assert.False(File.Exists(trigger));
    }

    [Fact]
    public void NeighborsNeverWrapAroundAtTheEnds()
    {
        string[] names = [P("a.png"), P("b.png"), P("c.png")];
        var first = Create(names);
        var last = FilterResultQueue.TryCreate(Root, names, names[2], Comparer)!;
        var single = Create(P("only.png"));

        Assert.False(first.HasPrevious);
        Assert.True(first.HasNext);
        Assert.True(last.HasPrevious);
        Assert.False(last.HasNext);
        Assert.False(single.HasPrevious);
        Assert.False(single.HasNext);

        Assert.Equal(names[1], first.ResolveNeighbor(1, first.CurrentPath, Comparer, out var lost));
        Assert.False(lost);
        Assert.Null(first.ResolveNeighbor(-1, first.CurrentPath, Comparer, out lost));
        Assert.False(lost);
        Assert.Equal(names[1], last.ResolveNeighbor(-1, last.CurrentPath, Comparer, out lost));
        Assert.False(lost);
        Assert.Null(last.ResolveNeighbor(1, last.CurrentPath, Comparer, out lost));
        Assert.False(lost);
        Assert.Null(single.ResolveNeighbor(1, single.CurrentPath, Comparer, out _));
        Assert.Null(single.ResolveNeighbor(-1, single.CurrentPath, Comparer, out _));
        Assert.Null(single.NeighborPath(1));
        Assert.Null(single.NeighborPath(-1));
    }

    [Fact]
    public void ResolveNeighborRefusesWhenTheActiveDocumentIsNotTheQueueCurrent()
    {
        var queue = Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(
            Root, [P("a.png"), P("b.png"), P("c.png")], P("b.png"), Comparer));

        Assert.Null(queue.ResolveNeighbor(1, null, Comparer, out var lost));
        Assert.True(lost);
        Assert.Null(queue.ResolveNeighbor(-1, P("elsewhere.png"), Comparer, out lost));
        Assert.True(lost);
        Assert.Equal(P("c.png"), queue.ResolveNeighbor(1, P("B.PNG"), Comparer, out lost));
        Assert.False(lost);
        Assert.Null(queue.ResolveNeighbor(0, queue.CurrentPath, Comparer, out lost));
        Assert.False(lost);
        Assert.Null(queue.ResolveNeighbor(2, queue.CurrentPath, Comparer, out _));
    }

    [Fact]
    public void TryConfirmInstalledMovesExactlyOneStepAndTracksTheInstalledPath()
    {
        var queue = Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(
            Root, [P("a.png"), P("b.png"), P("c.png")], P("b.png"), Comparer));

        // 打开相邻条目时按实际格式更名（D165）：槽位改记实际安装路径，位置推进一格。
        Assert.Equal(FilterQueueTrackOutcome.Tracked, queue.TryConfirmInstalled(1, P("c.ftif"), Comparer));
        Assert.Equal(2, queue.Index);
        Assert.Equal(P("c.ftif"), queue.CurrentPath);
        Assert.Equal(P("c.ftif"), queue.Paths[2]);
        Assert.Equal(P("b.png"), queue.NeighborPath(-1));

        Assert.Equal(FilterQueueTrackOutcome.Tracked, queue.TryConfirmInstalled(-1, P("b.png"), Comparer));
        Assert.Equal(1, queue.Index);
        Assert.True(queue.HasPrevious);
        Assert.True(queue.HasNext);

        // 越界、异目录或与别槽重复都不移动位置。
        Assert.Equal(FilterQueueTrackOutcome.OutsideDirectory, queue.TryConfirmInstalled(2, P("c.png"), Comparer));
        Assert.Equal(FilterQueueTrackOutcome.OutsideDirectory,
            queue.TryConfirmInstalled(1, Path.Combine(Root, "nested", "c.png"), Comparer));
        Assert.Equal(FilterQueueTrackOutcome.OutsideDirectory, queue.TryConfirmInstalled(1, null, Comparer));
        Assert.Equal(FilterQueueTrackOutcome.DuplicatePath, queue.TryConfirmInstalled(1, P("a.png"), Comparer));
        Assert.Equal(1, queue.Index);
        Assert.Equal(P("b.png"), queue.CurrentPath);
    }

    [Fact]
    public void TryConfirmInstalledOnTheCurrentSlotKeepsThePosition()
    {
        var queue = Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(
            Root, [P("a.png"), P("b.png"), P("c.png")], P("b.png"), Comparer));

        Assert.Equal(FilterQueueTrackOutcome.Tracked, queue.TryConfirmInstalled(0, P("b.ftif"), Comparer));
        Assert.Equal(1, queue.Index);
        Assert.Equal(P("b.ftif"), queue.CurrentPath);
    }

    [Fact]
    public void TryRelocateKeepsThePositionOnlyWhenTheNewPathStaysInTheDirectory()
    {
        var queue = Assert.IsType<FilterResultQueue>(FilterResultQueue.TryCreate(
            Root, [P("a.png"), P("b.png"), P("c.png")], P("b.png"), Comparer));

        Assert.Equal(FilterQueueTrackOutcome.Tracked, queue.TryRelocate(P("b.ftif"), Comparer));
        Assert.Equal(1, queue.Index);
        Assert.Equal(P("b.ftif"), queue.CurrentPath);
        Assert.Equal(P("b.ftif"), queue.Paths[1]);

        Assert.Equal(FilterQueueTrackOutcome.OutsideDirectory,
            queue.TryRelocate(Path.Combine(Root, "nested", "b.ftif"), Comparer));
        Assert.Equal(FilterQueueTrackOutcome.DuplicatePath, queue.TryRelocate(P("c.png"), Comparer));
        Assert.Equal(FilterQueueTrackOutcome.OutsideDirectory, queue.TryRelocate(null, Comparer));
        Assert.Equal(1, queue.Index);
        Assert.Equal(P("b.ftif"), queue.CurrentPath);
    }

    [Fact]
    public void TryTrackRenamedNeighborUpdatesOnlyTheExactAdjacentSlotWithoutMoving()
    {
        var queue = FilterResultQueue.TryCreate(
            Root, [P("a.png"), P("b.png"), P("c.png"), P("d.png")], P("b.png"), Comparer)!;

        // 下一张更名已确认：随后打开失败时，重试下一张仍能定位到更名后的文件。
        Assert.True(queue.TryTrackRenamedNeighbor(P("c.png"), P("c.ftif"), Comparer));
        Assert.Equal(P("c.ftif"), queue.NeighborPath(1));
        Assert.Equal(P("a.png"), queue.NeighborPath(-1));
        Assert.Equal(1, queue.Index);
        Assert.Equal(P("c.ftif"), queue.ResolveNeighbor(1, queue.CurrentPath, Comparer, out _));

        // 上一张同样处理。
        Assert.True(queue.TryTrackRenamedNeighbor(P("a.png"), P("a.tiff"), Comparer));
        Assert.Equal(P("a.tiff"), queue.NeighborPath(-1));
        Assert.Equal(1, queue.Index);

        // 非相邻槽、路径不符、异目录或与别槽重复都不改。
        Assert.False(queue.TryTrackRenamedNeighbor(P("d.png"), P("d.ftif"), Comparer));
        Assert.False(queue.TryTrackRenamedNeighbor(P("missing.png"), P("missing.ftif"), Comparer));
        Assert.False(queue.TryTrackRenamedNeighbor(null, P("c.tiff"), Comparer));
        Assert.False(queue.TryTrackRenamedNeighbor(P("c.ftif"), null, Comparer));
        Assert.False(queue.TryTrackRenamedNeighbor(P("c.ftif"), Path.Combine(Root, "nested", "c.tiff"), Comparer));
        Assert.False(queue.TryTrackRenamedNeighbor(P("c.ftif"), P("d.png"), Comparer));
        Assert.Equal([P("a.tiff"), P("b.png"), P("c.ftif"), P("d.png")], queue.Paths);
        Assert.Equal(1, queue.Index);
    }
}
