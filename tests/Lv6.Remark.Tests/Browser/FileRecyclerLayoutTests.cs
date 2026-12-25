using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>回收站删除的结果分类与错误说明。</summary>
public sealed class FileRecyclerLayoutTests
{
    [Fact]
    public void OnlyAZeroPerItemResultCountsAsDeleted()
    {
        Assert.Equal(FileDeleteOutcome.Recycled, Result(0, recycled: true));
        Assert.Equal(FileDeleteOutcome.PermanentlyDeleted, Result(0, recycled: false));
    }

    [Fact]
    public void SkippedAndCancelledItemsAreNotReportedAsDeleted()
    {
        // COPYENGINE_S_USER_IGNORED：正数成功码，但用户跳过了这个文件。
        Assert.Equal(FileDeleteOutcome.Cancelled, Result(0x00270005, recycled: false));
        Assert.Equal(FileDeleteOutcome.Cancelled, Result(unchecked((int)0x80270000), recycled: false));
        // 旧式文件操作接口的取消码是 0x75（shellapi.h 的 DE_OPCANCELLED），不是 0xC5。
        Assert.Equal(FileDeleteOutcome.Cancelled,
            SystemFileRecycler.ToResult(new DeleteSink(), 0x0075, aborted: false, sourceStillExists: true).Outcome);
        Assert.Equal(FileDeleteOutcome.Failed,
            SystemFileRecycler.ToResult(new DeleteSink(), 0x00C5, aborted: false, sourceStillExists: true).Outcome);
    }

    [Fact]
    public void MissingRecycleBinAndFailuresKeepTheirOwnOutcomes()
    {
        Assert.Equal(FileDeleteOutcome.Unavailable, Result(unchecked((int)0x8027003A), recycled: false));
        Assert.Equal(FileDeleteOutcome.Unavailable, Result(unchecked((int)0x80270036), recycled: false));

        FileDeleteResult failed = Classify(unchecked((int)0x80270027), recycled: false);
        Assert.Equal(FileDeleteOutcome.Failed, failed.Outcome);
        Assert.Equal(
            string.Format(Strings.Recycle_FailureFormat, Strings.Recycle_InUse, "0x80270027"),
            failed.Error);
    }

    [Fact]
    public void AnOverallSuccessWithoutAPerItemResultIsNotTrusted()
    {
        // 没有逐项回调时，即使整体结果码是成功、系统也没有报告中止，不能报告“已删除”，也不能说用户取消了。
        FileDeleteResult unconfirmed = SystemFileRecycler.ToResult(new DeleteSink(), 0, aborted: false, sourceStillExists: false);
        Assert.Equal(FileDeleteOutcome.Failed, unconfirmed.Outcome);
        Assert.Equal(string.Format(Strings.Recycle_Unconfirmed, "0x00000000"), unconfirmed.Error);

        // 取不到中止标志时同样只能报告结果未确认。
        Assert.Equal(string.Format(Strings.Recycle_Unconfirmed, "0x00000000"),
            SystemFileRecycler.ToResult(new DeleteSink(), 0, aborted: null, sourceStillExists: true).Error);

        // 没有逐项结果时，回收站不可用仍应交给应用内确认，其余失败码给出诊断。
        Assert.Equal(FileDeleteOutcome.Unavailable,
            SystemFileRecycler.ToResult(new DeleteSink(), unchecked((int)0x8027003A), aborted: true, sourceStillExists: true).Outcome);
        Assert.Equal(FileDeleteOutcome.Unavailable,
            SystemFileRecycler.ToResult(new DeleteSink(), unchecked((int)0x80270036), aborted: false, sourceStillExists: false).Outcome);

        Assert.Equal(FileDeleteOutcome.Failed,
            SystemFileRecycler.ToResult(new DeleteSink(), unchecked((int)0x80270027), aborted: false, sourceStillExists: true).Outcome);
    }

    [Fact]
    public void AnAbortedOperationIsNeverReportedAsAUserCancellation()
    {
        // 启用 FOF_NOERRORUI 后，系统静默遇错时也会置中止标志，所以“被中止 + 源文件还在”不能证明是用户取消。
        // 只有显式的取消码（见上面的用例）才报告“已取消删除”。
        FileDeleteResult aborted = SystemFileRecycler.ToResult(new DeleteSink(), 0, aborted: true, sourceStillExists: true);
        Assert.Equal(FileDeleteOutcome.Failed, aborted.Outcome);
        Assert.Equal(string.Format(Strings.Recycle_Aborted, "0x00000000"), aborted.Error);

        // 系统说中止了，但源文件已经不在：不知道文件去了哪里，只能报告结果未确认。
        FileDeleteResult unconfirmed = SystemFileRecycler.ToResult(new DeleteSink(), 0, aborted: true, sourceStillExists: false);
        Assert.Equal(FileDeleteOutcome.Failed, unconfirmed.Outcome);
        Assert.Equal(string.Format(Strings.Recycle_Unconfirmed, "0x00000000"), unconfirmed.Error);

        // 整体结果是失败码时，中止标志不能把它变成“已取消”：先给出具体诊断。
        FileDeleteResult failed = SystemFileRecycler.ToResult(new DeleteSink(), unchecked((int)0x80270027), aborted: true, sourceStillExists: true);
        Assert.Equal(FileDeleteOutcome.Failed, failed.Outcome);
        Assert.Equal(string.Format(Strings.Recycle_FailureFormat, Strings.Recycle_InUse, "0x80270027"), failed.Error);
    }

    [Fact]
    public void OtherSuccessCodesAreNotCancellations()
    {
        // 逐项回调里只有“用户跳过”（COPYENGINE_S_USER_IGNORED）和取消码才算取消；
        // COPYENGINE_S_YES、COPYENGINE_S_PENDING_DELETE 之类的正数成功码不是“已删除”，也不是“已取消”，只能附诊断码报告失败。
        Assert.Equal(FileDeleteOutcome.Cancelled, Result(0x00270005, recycled: false));

        foreach (int code in new[] { 0x00270001, 0x0027000B, 0x00270010 })
        {
            FileDeleteResult failed = Classify(code, recycled: false);
            Assert.Equal(FileDeleteOutcome.Failed, failed.Outcome);
            Assert.Equal(SystemFileRecycler.Describe(code), failed.Error);
        }

        // Windows 11 将文件移入回收站时 PostDeleteItem 常返回 COPYENGINE_S_DONT_PROCESS_CHILDREN (0x00270008)，
        // 仅当源文件确认已不在原处时才判定为成功；若源文件仍在则仍按失败处理。
        var recycledSink = new DeleteSink();
        recycledSink.Record(0x00270008, recycled: true);
        Assert.Equal(FileDeleteOutcome.Recycled,
            SystemFileRecycler.ToResult(recycledSink, 0, aborted: false, sourceStillExists: false).Outcome);
        Assert.Equal(FileDeleteOutcome.Failed,
            SystemFileRecycler.ToResult(recycledSink, 0, aborted: false, sourceStillExists: true).Outcome);
    }

    [Fact]
    public void APerItemResultWinsOverTheAbortFlag()
    {
        // 逐项回调是关于这个文件最直接的结论：文件已经进了回收站，就不因为整体被中止（例如后面的文件被取消）而改口。
        Assert.Equal(FileDeleteOutcome.Recycled, Classify(0, recycled: true).Outcome);
        Assert.Equal(FileDeleteOutcome.Cancelled, Classify(unchecked((int)0x80270000), recycled: false).Outcome);
    }

    [Fact]
    public void CopyEngineFailuresAreExplainedInChineseWithTheDiagnosticCode()
    {
        Assert.Equal(
            string.Format(Strings.Recycle_FailureFormat, Strings.Recycle_InUse, "0x80270027"),
            SystemFileRecycler.Describe(unchecked((int)0x80270027)));
        Assert.Equal(
            string.Format(Strings.Recycle_FailureFormat, Strings.Recycle_NoBin, "0x8027003A"),
            SystemFileRecycler.Describe(unchecked((int)0x8027003A)));
        // 没有专门说法的码只保留诊断码。
        Assert.Contains("0x8027FFFF", SystemFileRecycler.Describe(unchecked((int)0x8027FFFF)));
    }

    private static FileDeleteOutcome Result(int hr, bool recycled) => Classify(hr, recycled).Outcome;

    private static FileDeleteResult Classify(int hr, bool recycled)
    {
        var sink = new DeleteSink();
        sink.Record(hr, recycled);
        return SystemFileRecycler.ToResult(sink, 0, aborted: true, sourceStillExists: true);
    }
}
