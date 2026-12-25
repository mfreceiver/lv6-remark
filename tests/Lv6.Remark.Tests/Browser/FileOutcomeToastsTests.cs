using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>文件操作结果的提示内容：标题、正文、说明行、图标、色调与停留时间。</summary>
public sealed class FileOutcomeToastsTests
{
    // 文件名按当前平台的路径规则截取，所以用平台自己的分隔符拼路径。
    private static readonly string Project = Path.Combine(Path.GetTempPath(), "pics", "报告", "capture.ftif");
    private static readonly string Export = Path.Combine(Path.GetTempPath(), "pics", "export.png");

    [Fact]
    public void CommittedReportsTheUpgradeAheadOfTheSaveIntent()
    {
        // 口径：只要这次提交把文档从普通图片变成了 .ftif 工程，就说“已升级为专有格式”，
        // 不论用户用的是“保存”还是“另存为”；另存为到其他位置时才说“已另存为”。
        var toast = FileOutcomeToasts.Committed(new SaveOutcome.Committed(Project, 1) { Upgraded = true }, SaveIntent.SaveAs);

        Assert.Equal(Strings.Toast_Upgraded, toast.Title);
        Assert.Equal("capture.ftif", toast.Text);
        Assert.Equal(Project, toast.Detail);
        Assert.Equal(EditorIcons.Success, toast.Icon);
        Assert.Equal(ToastTone.Success, toast.Tone);
        Assert.Equal(FileOutcomeToasts.AttentionDuration, toast.Duration);
    }

    [Theory]
    [InlineData(SaveIntent.Save, nameof(Strings.Toast_Saved))]
    [InlineData(SaveIntent.BeforeSwitch, nameof(Strings.Toast_Saved))]
    [InlineData(SaveIntent.SaveAs, nameof(Strings.Toast_SavedAs))]
    public void CommittedDistinguishesAnInPlaceSaveFromSaveAs(SaveIntent intent, string titleKey)
    {
        var toast = FileOutcomeToasts.Committed(new SaveOutcome.Committed(Project, 2), intent);

        Assert.Equal(Strings.ResourceManager.GetString(titleKey), toast.Title);
        Assert.Equal("capture.ftif", toast.Text);
        Assert.Equal(Project, toast.Detail);
        Assert.Equal(ToastTone.Success, toast.Tone);
        Assert.Equal(EditorIcons.Success, toast.Icon);
        Assert.Null(toast.Duration);
    }

    [Fact]
    public void SaveFailedNamesTheFileWhenItIsKnownAndStaysShortOtherwise()
    {
        var known = FileOutcomeToasts.SaveFailed(Project, "请先结束当前的手势。");

        Assert.Equal(Strings.Toast_SaveFailed, known.Title);
        Assert.Equal($"capture.ftif\n请先结束当前的手势。", known.Text);
        Assert.Equal(Project, known.Detail);
        Assert.Equal(EditorIcons.Error, known.Icon);
        Assert.Equal(ToastTone.Error, known.Tone);
        Assert.Equal(FileOutcomeToasts.FailureDuration, known.Duration);

        var unknown = FileOutcomeToasts.SaveFailed(null, "无法保存：没有权限。");

        Assert.Equal(Strings.Toast_SaveFailed, unknown.Title);
        Assert.Equal("无法保存：没有权限。", unknown.Text);
        Assert.Null(unknown.Detail);
        Assert.Equal(ToastTone.Error, unknown.Tone);
        Assert.Equal(FileOutcomeToasts.FailureDuration, unknown.Duration);
    }

    [Fact]
    public void ExportedStaysQuietUnlessAnnotationsAreLeftUnsaved()
    {
        var plain = FileOutcomeToasts.Exported(Export);
        Assert.Equal(Strings.Toast_Exported, plain.Title);
        Assert.Equal("export.png", plain.Text);
        Assert.Equal(Export, plain.Detail);
        Assert.Equal(ToastTone.Success, plain.Tone);
        Assert.Null(plain.Duration);

        var warned = FileOutcomeToasts.Exported(Export, hasUnsavedAnnotations: true);
        Assert.Equal(Strings.Toast_Exported, warned.Title);
        Assert.Equal("export.png", warned.Text);
        Assert.Equal(Strings.Toast_ExportedUnsavedDetail, warned.Detail);
        Assert.Equal(EditorIcons.Warning, warned.Icon);
        Assert.Equal(ToastTone.Warning, warned.Tone);
        Assert.Equal(FileOutcomeToasts.AttentionDuration, warned.Duration);
    }

    [Fact]
    public void DeleteToastsSayWhereTheFileWent()
    {
        var recycled = FileOutcomeToasts.Deleted(Project, recycled: true);
        Assert.Equal(Strings.Browser_DeleteRecycledTitle, recycled.Title);
        Assert.Equal("capture.ftif", recycled.Text);
        Assert.Equal(Project, recycled.Detail);
        Assert.Equal(EditorIcons.Delete, recycled.Icon);
        Assert.Equal(ToastTone.Warning, recycled.Tone);

        var removed = FileOutcomeToasts.Deleted(Project, recycled: false);
        Assert.Equal(Strings.Browser_DeletePermanentTitle, removed.Title);
        Assert.Equal(EditorIcons.Delete, removed.Icon);
        Assert.Equal(ToastTone.Error, removed.Tone);

        var cancelled = FileOutcomeToasts.DeleteCancelled(Project);
        Assert.Equal(Strings.Browser_DeleteCancelledTitle, cancelled.Title);
        Assert.Equal(ToastTone.Neutral, cancelled.Tone);

        var failed = FileOutcomeToasts.DeleteFailed(Project, "0x00000005");
        Assert.Equal(Strings.Browser_DeleteFailedTitle, failed.Title);
        Assert.Equal("capture.ftif\n0x00000005", failed.Text);
        Assert.Equal(Project, failed.Detail);
        Assert.Equal(EditorIcons.Error, failed.Icon);
        Assert.Equal(ToastTone.Error, failed.Tone);
        Assert.Equal(FileOutcomeToasts.FailureDuration, failed.Duration);

        var failedWithoutReason = FileOutcomeToasts.DeleteFailed(Project, null);
        Assert.Equal("capture.ftif", failedWithoutReason.Text);
    }

    [Fact]
    public void EveryOutcomeToastNamesTheFileAndCarriesItsPath()
    {
        ToastContent[] toasts =
        [
            FileOutcomeToasts.Committed(new SaveOutcome.Committed(Project, 1) { Upgraded = true }),
            FileOutcomeToasts.Committed(new SaveOutcome.Committed(Project, 1), SaveIntent.SaveAs),
            FileOutcomeToasts.Exported(Export),
            FileOutcomeToasts.Exported(Export, hasUnsavedAnnotations: true),
            FileOutcomeToasts.Deleted(Project, recycled: true),
            FileOutcomeToasts.Deleted(Project, recycled: false),
            FileOutcomeToasts.DeleteCancelled(Project),
            FileOutcomeToasts.DeleteFailed(Project, "原因")
        ];

        Assert.All(toasts, toast => Assert.False(string.IsNullOrWhiteSpace(toast.Title), toast.Title));
        Assert.All(toasts, toast => Assert.False(string.IsNullOrWhiteSpace(toast.Detail), toast.Title));
        Assert.All(toasts, toast => Assert.False(string.IsNullOrWhiteSpace(toast.Icon), toast.Title));
        Assert.All(toasts.Where(toast => toast.Text!.StartsWith("capture.ftif", StringComparison.Ordinal)),
            toast => Assert.Equal(Project, toast.Detail));
        Assert.Equal(Export, toasts[2].Detail);
        Assert.Equal(Strings.Toast_ExportedUnsavedDetail, toasts[3].Detail);
    }
}

/// <summary>说明行控件：放不下时在中间省略，文本属性与悬停提示保持完整。</summary>
public sealed class MiddleEllipsisTextTests
{
    private const string LongPath = @"%USERPROFILE%\Documents\六级截图标注工具\2026-01-05\值班记录\capture-2026-01-05-10-04-33.ftif";

    [AvaloniaTheory]
    [InlineData(220)]
    [InlineData(4000)]
    public async Task FitsInsideTheHostWhileKeepingTheFullText(double hostWidth)
    {
        var text = new MiddleEllipsisText
        {
            Text = LongPath,
            FontSize = 12,
            LineHeight = 16,
            FontFamily = FontFamily.Default
        };
        var window = new Window { Width = hostWidth, SizeToContent = SizeToContent.Height, Content = new Border { Child = text } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(LongPath, text.Text);
            Assert.Equal(LongPath, ToolTip.GetTip(text));
            Assert.Equal(16, text.Bounds.Height);
            Assert.InRange(text.Bounds.Width, 1, hostWidth);
            if (hostWidth < 1000)
                Assert.True(text.Bounds.Width <= hostWidth, $"{text.Bounds.Width} 超过宿主宽度 {hostWidth}");
            else
                Assert.True(text.Bounds.Width < hostWidth, "放得下时不应占满宿主");

            // 绘制不抛异常，并且能画出东西。
            using var render = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)hostWidth, 32), new Vector(96, 96));
            render.Render(text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void NarrowWidthKeepsTheHeadAndTailAndWideLayoutRestoresTheFullText()
    {
        var text = new MiddleEllipsisText { Text = LongPath, FontSize = 12, LineHeight = 16, FontFamily = FontFamily.Default };
        var window = new Window { Width = 220, SizeToContent = SizeToContent.Height, Content = new Border { Child = text } };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            string fitted = text.FittedText;
            Assert.Contains("…", fitted);
            Assert.StartsWith(LongPath[..6], fitted);
            Assert.EndsWith(LongPath[^8..], fitted);
            Assert.True(fitted.Length < LongPath.Length, "放不下时应当裁短");

            window.Width = 4000;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(LongPath, text.FittedText);

            text.Text = null;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(string.Empty, text.FittedText);
            Assert.Equal(new Size(0, 0), text.Bounds.Size);
        }
        finally
        {
            window.Close();
        }

        // 脱离可视化树后排版结果已释放。
        Assert.Equal(string.Empty, text.FittedText);
    }

    [AvaloniaFact]
    public void ShortTextKeepsItsNaturalWidth()
    {
        var text = new MiddleEllipsisText { Text = "a.ftif", FontSize = 12, LineHeight = 16 };
        var window = new Window { Width = 400, SizeToContent = SizeToContent.Height, Content = text };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(16, text.Bounds.Height);
            Assert.InRange(text.Bounds.Width, 10, 200);
        }
        finally
        {
            window.Close();
        }
    }
}
