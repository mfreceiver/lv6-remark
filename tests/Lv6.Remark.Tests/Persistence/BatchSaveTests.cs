using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Browser;
using Lv6.Remark.Tests.Editor;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

public sealed class BatchSaveTests
{
    [Fact]
    public async Task InPlaceSaveRejectsExternalChangeAfterOpen()
    {
        var ct = TestContext.Current.CancellationToken;
        using var files = new BrowserTestFiles();
        string path = files.Add("原地编辑.ftif", ProjectRecoveryTests.CreateProject(ct));
        var (doc, _) = await BatchDocument.OpenAsync(path, ct);
        var trace = BatchDocument.Serialize(new AnnotationTrace(doc.Header!, []), doc.BaseOrFlat);
        var other = ProjectRecoveryTests.CreateProject(ct, width: 32);
        await File.WriteAllBytesAsync(path, other, ct);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        var error = await Assert.ThrowsAsync<SaveFileException>(() =>
            BatchDocument.WriteProjectAsync(path, doc, doc.BaseOrFlat, trace, true, ct));
        Assert.Equal(SaveFileStage.Conflict, error.Stage);
        Assert.Equal(other, await File.ReadAllBytesAsync(path, ct));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }
}
