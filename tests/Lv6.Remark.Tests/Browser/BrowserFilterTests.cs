using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

public sealed class BrowserFilterTests
{
    private static readonly DateTime SampleTime = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static BrowserFileEntry Entry(string name, string format, long size = 100, int minuteOffset = 0) =>
        new(Path.Combine("/tmp/filter-samples", name), format, size, SampleTime.AddMinutes(minuteOffset));

    [Fact]
    public void EmptyFilterIsInactiveAndMatchesEverything()
    {
        var filter = BrowserFilter.Empty;
        Assert.False(filter.IsActive);
        Assert.True(filter.Matches(Entry("a.png", "PNG")));
        Assert.True(filter.Matches(Entry("b.ftif", "FTIF")));

        var whitespace = new BrowserFilter("   ", BrowserFilterKind.All);
        Assert.False(whitespace.IsActive);
    }

    [Fact]
    public void MatchesFileNameIgnoringCase()
    {
        var filter = new BrowserFilter("ChEsT", BrowserFilterKind.All);
        Assert.True(filter.Matches(Entry("01_chest_ct.png", "PNG")));
        Assert.True(filter.Matches(Entry("CHEST-XRAY.ftif", "FTIF")));
        Assert.False(filter.Matches(Entry("brain_mri.png", "PNG")));
    }

    [Fact]
    public void TrimsKeywordAndMatchesExtension()
    {
        var filter = new BrowserFilter("  .png  ", BrowserFilterKind.All);
        Assert.Equal(".png", filter.NormalizedKeyword);
        Assert.True(filter.Matches(Entry("report.PNG", "PNG")));
        Assert.False(filter.Matches(Entry("report.ftif", "FTIF")));
    }

    [Fact]
    public void FtifOnlyMatchesOnlyFtifEntries()
    {
        var filter = new BrowserFilter(string.Empty, BrowserFilterKind.FtifOnly);
        Assert.True(filter.IsActive);
        Assert.True(filter.Matches(Entry("case1.ftif", "FTIF")));
        Assert.True(filter.Matches(Entry("case2.FTIF", "ftif")));
        Assert.False(filter.Matches(Entry("case1.png", "PNG")));
        Assert.False(filter.Matches(Entry("case1.tif", "TIF")));
    }

    [Fact]
    public void OriginalOnlyMatchesNonFtifSupportedImagesEvenWithSameNameFtif()
    {
        BrowserFileEntry[] files =
        [
            Entry("same.ftif", "FTIF"),
            Entry("same.png", "PNG"),
            Entry("other.jpg", "JPG"),
            Entry("scan.tif", "TIF"),
            Entry("raw.bmp", "BMP")
        ];

        var filter = new BrowserFilter(string.Empty, BrowserFilterKind.OriginalOnly);
        var result = filter.Apply(files);

        Assert.Equal(
            ["same.png", "other.jpg", "scan.tif", "raw.bmp"],
            result.Select(file => file.FileName).ToArray());
    }

    [Fact]
    public void OriginalOnlyExcludesUnsupportedEmptyFormat()
    {
        var filter = new BrowserFilter(string.Empty, BrowserFilterKind.OriginalOnly);
        Assert.False(filter.Matches(Entry("notes.txt", string.Empty)));
    }

    [Fact]
    public void PreservesExistingSortOrder()
    {
        BrowserFileEntry[] files =
        [
            Entry("z-item.png", "PNG", size: 500, minuteOffset: 1),
            Entry("a-item.ftif", "FTIF", size: 400, minuteOffset: 2),
            Entry("m-item.jpg", "JPG", size: 300, minuteOffset: 3),
            Entry("b-item.tif", "TIF", size: 200, minuteOffset: 4)
        ];

        var filter = new BrowserFilter("item", BrowserFilterKind.OriginalOnly);
        var result = filter.Apply(files);

        Assert.Equal(
            ["z-item.png", "m-item.jpg", "b-item.tif"],
            result.Select(file => file.FileName).ToArray());
    }

    [Fact]
    public void ReturnsOriginalInstanceWhenInactive()
    {
        BrowserFileEntry[] files =
        [
            Entry("a.png", "PNG"),
            Entry("b.ftif", "FTIF")
        ];

        var result = new BrowserFilter("   ", BrowserFilterKind.All).Apply(files);
        Assert.Same(files, result);
    }

    [Fact]
    public void UsesSortedPathsWhenLengthMatches()
    {
        BrowserFileEntry[] files =
        [
            Entry("a.png", "PNG"),
            Entry("b.png", "PNG")
        ];
        string[] sortedPaths =
        [
            "/tmp/filter-samples/override-match.png",
            "/tmp/filter-samples/other.png"
        ];

        var result = new BrowserFilter("OVERRIDE", BrowserFilterKind.All).Apply(files, sortedPaths);
        var single = Assert.Single(result);
        Assert.Equal("a.png", single.FileName);
    }

    [Fact]
    public void ReturnsEmptyWhenNoEntryMatches()
    {
        BrowserFileEntry[] files =
        [
            Entry("a.png", "PNG"),
            Entry("b.ftif", "FTIF")
        ];

        var result = new BrowserFilter("missing", BrowserFilterKind.All).Apply(files);
        Assert.Empty(result);
    }
}
