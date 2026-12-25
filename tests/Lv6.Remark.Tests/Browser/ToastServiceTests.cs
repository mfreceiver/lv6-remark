using System.Globalization;
using System.Text;
using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>全局 toast 能力：内容与时长由调用方决定，悬停时暂停，可被新提示取代或手动撤下。</summary>
public sealed class ToastServiceTests
{
    private static readonly CompositeFormat ToastLastErrorEntryFormat = CompositeFormat.Parse(Strings.Toast_LastErrorEntry);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task ShowExposesTheCallerContentAndClearsItselfAfterTheDuration()
    {
        var toast = new ToastService();
        int changes = 0;
        toast.Changed += (_, _) => changes++;
        Assert.Null(toast.Current);

        toast.Show(new ToastContent
        {
            Title = "已移到回收站",
            Text = "b.png",
            Icon = "Icon_Delete",
            Tone = ToastTone.Warning,
            Duration = TimeSpan.FromMilliseconds(60)
        });
        await WaitForAsync(() => toast.Current is not null, Ct);
        var state = toast.Current!;
        Assert.Equal("已移到回收站", state.Content.Title);
        Assert.Equal("b.png", state.Content.Text);
        Assert.Equal("Icon_Delete", state.Content.Icon);
        Assert.Equal(ToastTone.Warning, state.Tone);
        Assert.True(state.IsOpen);
        await WaitForAsync(() => toast.Current is null, Ct);
        // 显示 → 开始淡出 → 撤下，至少通知三次。
        Assert.True(changes >= 3);
    }

    [AvaloniaFact]
    public async Task IconDecidesTheToneUnlessTheCallerOverridesIt()
    {
        Assert.Equal(ToastTone.Success, ToastContent.ToneFor(EditorIcons.Success));
        Assert.Equal(ToastTone.Success, ToastContent.ToneFor(EditorIcons.ActionSave));
        Assert.Equal(ToastTone.Warning, ToastContent.ToneFor(EditorIcons.Warning));
        Assert.Equal(ToastTone.Error, ToastContent.ToneFor(EditorIcons.Error));
        Assert.Equal(ToastTone.Neutral, ToastContent.ToneFor(null));
        Assert.Equal(ToastTone.Neutral, ToastContent.ToneFor("Icon_Delete"));

        var toast = new ToastService();
        toast.Show(new ToastContent { Text = "已复制", Icon = EditorIcons.Warning, Tone = ToastTone.Success });
        await WaitForAsync(() => toast.Current is not null, Ct);
        Assert.Equal(ToastTone.Success, toast.Current!.Tone);
        toast.Show(new ToastContent { Text = "已保存", Icon = EditorIcons.ActionSave });
        await WaitForAsync(() => toast.Current?.Content.Text == "已保存", Ct);
        Assert.Equal(ToastTone.Success, toast.Current!.Tone);
    }

    [AvaloniaFact]
    public async Task ANewerToastReplacesTheCurrentOneAndDismissible()
    {
        var toast = new ToastService();
        toast.Show(new ToastContent { Title = "一", Duration = TimeSpan.FromSeconds(30) });
        await WaitForAsync(() => toast.Current?.Content.Title == "一", Ct);

        toast.Show(new ToastContent { Title = "二", Duration = TimeSpan.FromSeconds(30) });
        await WaitForAsync(() => toast.Current?.Content.Title == "二", Ct);
        await Task.Delay(100);
        Assert.Equal("二", toast.Current?.Content.Title);

        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
        await Task.Delay(100);
        Assert.Null(toast.Current);
    }

    [AvaloniaFact]
    public async Task HoveringKeepsTheToastUntilThePointerLeaves()
    {
        var toast = new ToastService();
        var host = new object();
        toast.Show(new ToastContent { Text = "悬停", Duration = TimeSpan.FromMilliseconds(40) });
        await WaitForAsync(() => toast.Current is not null, Ct);
        toast.SetHovered(host, true);
        await Task.Delay(250);
        Assert.True(toast.Current?.IsOpen);

        toast.SetHovered(host, false);
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    [AvaloniaFact]
    public async Task AnotherHostLeavingDoesNotCancelTheHover()
    {
        var toast = new ToastService();
        var editor = new object();
        var browser = new object();
        toast.Show(new ToastContent { Text = "悬停", Duration = TimeSpan.FromMilliseconds(40) });
        await WaitForAsync(() => toast.Current is not null, Ct);

        // 两个窗口共用同一个服务：后登记的宿主最先移开指针，另一个仍停在提示上。
        toast.SetHovered(editor, true);
        toast.SetHovered(browser, true);
        toast.SetHovered(browser, false);
        await Task.Delay(250);
        Assert.True(toast.Current?.IsOpen);

        toast.SetHovered(editor, false);
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    [AvaloniaFact]
    public async Task ShowWithoutTitleOrIconUsesTheDefaultDuration()
    {
        var toast = new ToastService();
        toast.Show(new ToastContent { Text = "只有正文" });
        await WaitForAsync(() => toast.Current is not null, Ct);
        Assert.Null(toast.Current!.Content.Title);
        Assert.Null(toast.Current.Content.Icon);
        Assert.Equal(ToastTone.Neutral, toast.Current.Tone);
        await Task.Delay(1500);
        Assert.NotNull(toast.Current);
        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    [AvaloniaFact]
    public async Task DismissQueuedBeforeAShowCannotClearTheNewToast()
    {
        var toast = new ToastService();
        toast.Show(new ToastContent { Title = "旧", Duration = TimeSpan.FromSeconds(30) });
        await WaitForAsync(() => toast.Current?.Content.Title == "旧", Ct);

        // 后台线程撤下：版本号已变、清理动作已排进界面队列；界面线程不泵消息（否则 Wait 会把任务内联到界面线程执行），
        // 所以清理动作尚未执行。
        Task dismiss = Task.Run(() => toast.Dismiss());
        Assert.True(SpinWait.SpinUntil(() => dismiss.IsCompleted, TimeSpan.FromSeconds(5)));
        Assert.Equal("旧", toast.Current?.Content.Title);

        // 界面线程随即显示新提示，再执行排队中的清理。
        toast.Show(new ToastContent { Title = "新", Duration = TimeSpan.FromSeconds(30) });
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(100);

        Assert.Equal("新", toast.Current?.Content.Title);
        Assert.True(toast.Current!.IsOpen);
    }

    /// <summary>
    /// 较早排队的跨线程撤销等拿到计时锁时，界面线程已经显示了新提示：
    /// 它只能撤掉比自己更早的计时，新提示仍要完整停留自己的时长，不会提前进入淡出。
    /// </summary>
    [AvaloniaFact]
    public async Task AnOlderCrossThreadDismissCannotCancelTheTimerOfTheNewerToast()
    {
        using var motion = new MotionOverride(true);
        var entries = new ConcurrentQueue<(CancellationToken Token, TaskCompletionSource Gate)>();
        var toast = new ToastService((_, token) =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => gate.TrySetCanceled(token));
            entries.Enqueue((token, gate));
            return gate.Task;
        });

        toast.Show(new ToastContent { Title = "旧", Duration = TimeSpan.FromSeconds(30) });
        await WaitForAsync(() => entries.Count == 1 && toast.Current?.Content.Title == "旧", Ct);

        // 探针直接操作私有成员：占住计时锁，才能确定性地排出「撤销先推进版本、显示后登记计时、撤销最后清理」的次序。
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        // 产品侧的计时锁是 System.Threading.Lock；必须持有同一把锁，lock 语句对 object 的监视器锁与它互不阻塞。
        var timerGate = Assert.IsType<System.Threading.Lock>(
            typeof(ToastService).GetField("_timerGate", flags)!.GetValue(toast));
        var versionField = typeof(ToastService).GetField("_version", flags)!;

        Task dismiss;
        lock (timerGate)
        {
            // 后台线程撤销：版本已推进，清理计时卡在锁上。
            dismiss = Task.Run(() => toast.Dismiss());
            Assert.True(SpinWait.SpinUntil(() => (int)versionField.GetValue(toast)! == 2, TimeSpan.FromSeconds(5)));

            // 界面线程重入同一把锁并显示新提示（新计时已在锁内登记），然后才轮到撤销清理计时。
            toast.Show(new ToastContent { Title = "新", Duration = TimeSpan.FromSeconds(30) });
        }

        Assert.True(SpinWait.SpinUntil(() => dismiss.IsCompleted, TimeSpan.FromSeconds(5)));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, entries.Count);

        var recorded = entries.ToArray();
        // 被顶掉的旧提示计时照常取消；新提示的计时令牌仍然有效，不会提前淡出或清空。
        Assert.True(recorded[0].Token.IsCancellationRequested);
        Assert.False(recorded[1].Token.IsCancellationRequested);
        Assert.Equal("新", toast.Current?.Content.Title);
        Assert.True(toast.Current!.IsOpen);

        // 放行新提示的计时后正常收尾消失。
        recorded[1].Gate.TrySetResult();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    [AvaloniaFact]
    public async Task ReplacingTheToastUnderARestingPointerKeepsTheNewOneVisible()
    {
        using var motion = new MotionOverride(true);
        var toast = new ToastService();
        var window = new Window { Width = 600, Height = 400, Content = new ToastHost { Service = toast } };
        window.Show();
        try
        {
            // 第一条留足时间：机器负载高时指针移入之前提示不能已经撤下。
            toast.Show(new ToastContent { Title = "一", Duration = TimeSpan.FromSeconds(5) });
            await WaitForAsync(() => toast.Current?.Content.Title == "一", Ct);
            Dispatcher.UIThread.RunJobs();

            var surface = window.GetVisualDescendants().OfType<Border>().Single(item => item.Classes.Contains("toast-surface"));
            var point = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.True(surface.IsPointerOver);

            // 指针没有离开，也不会再有进入事件；第二条提示必须在停留时间走完后仍然可见。
            toast.Show(new ToastContent { Title = "二", Duration = TimeSpan.FromMilliseconds(60) });
            await WaitForAsync(() => toast.Current?.Content.Title == "二", Ct);
            await Task.Delay(200);
            Assert.Equal("二", toast.Current?.Content.Title);
            Assert.True(toast.Current!.IsOpen);

            window.MouseMove(new Point(5, 5), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            await WaitForAsync(() => toast.Current is null, Ct);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>结果不截断结果：第二条排在第一条之后，各自完整停留一次。</summary>
    [AvaloniaFact]
    public async Task AResultNeverTruncatesAnotherResult()
    {
        var toast = new ToastService();
        toast.ShowResult(new ToastContent { Title = "一", Text = "a.ftif", Duration = TimeSpan.FromMilliseconds(80) });
        await WaitForAsync(() => toast.Current?.Content.Title == "一", Ct);

        toast.ShowResult(new ToastContent { Title = "二", Text = "b.ftif", Duration = TimeSpan.FromSeconds(5) });
        await Task.Delay(40);
        Assert.Equal("一", toast.Current?.Content.Title);

        await WaitForAsync(() => toast.Current?.Content.Title == "二", Ct);
        Assert.Equal("b.ftif", toast.Current?.Content.Text);
        Assert.True(toast.Current!.IsOpen);
        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    /// <summary>文案相同的两条结果（同一张图先后保存两次）不会被合并成一条。</summary>
    [AvaloniaFact]
    public async Task TwoIdenticalResultsAreBothShown()
    {
        var toast = new ToastService();
        int changes = 0;
        toast.Changed += (_, _) => changes++;
        ToastContent Result(TimeSpan duration) => new() { Title = "已保存", Text = "a.ftif", Duration = duration };

        toast.ShowResult(Result(TimeSpan.FromMilliseconds(80)));
        toast.QueueResult(Result(TimeSpan.FromMilliseconds(80)));
        toast.QueueResult(Result(TimeSpan.FromSeconds(30)));

        // 前两条各经历“显示 → 开始淡出 → 撤下”三次变化，第三条显示是第七次。
        await WaitForAsync(() => changes >= 7, Ct);
        Assert.Equal("a.ftif", toast.Current?.Content.Text);
        Assert.True(toast.Current!.IsOpen);
        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    /// <summary>正在显示的只有一条打开提示时，保存结果立即顶掉它，被顶掉的提示不再回来。</summary>
    [AvaloniaFact]
    public async Task AResultReplacesTheOpenNoticeWhenNothingElseIsQueued()
    {
        var toast = new ToastService();
        toast.ShowNotice(new ToastContent { Text = "已打开 b.png", Key = "open-image", Duration = TimeSpan.FromSeconds(5) });
        Assert.Equal("已打开 b.png", toast.Current?.Content.Text);

        toast.ShowResult(new ToastContent { Title = "已保存", Text = "b.ftif", Duration = TimeSpan.FromMilliseconds(80) });
        Assert.Equal("已保存", toast.Current?.Content.Title);
        await WaitForAsync(() => toast.Current is null, Ct);
        await Task.Delay(150);
        Assert.Null(toast.Current);
    }

    /// <summary>打开提示正挡着一条排队中的结果时，新结果先让它让位：最早排队的结果上来，新结果排在后面。</summary>
    [AvaloniaFact]
    public async Task AResultDisplacesANoticeThatIsHidingAQueuedResult()
    {
        var toast = new ToastService();
        toast.ShowResult(new ToastContent { Title = "一", Duration = TimeSpan.FromMilliseconds(80) });
        toast.ShowNotice(new ToastContent { Text = "已打开 b.png", Key = "open-image", Duration = TimeSpan.FromSeconds(5) });
        await WaitForAsync(() => toast.Current?.Content.Key == "open-image", Ct);

        toast.QueueResult(new ToastContent { Title = "二", Duration = TimeSpan.FromMilliseconds(80) });
        Assert.Equal("open-image", toast.Current?.Content.Key);

        toast.ShowResult(new ToastContent { Title = "三", Duration = TimeSpan.FromSeconds(5) });
        await WaitForAsync(() => toast.Current?.Content.Title == "二", Ct);
        await WaitForAsync(() => toast.Current?.Content.Title == "三", Ct);
        Assert.True(toast.Current!.IsOpen);
        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    /// <summary>排队中的打开提示在文档已经换掉后不再显示。</summary>
    [AvaloniaFact]
    public async Task ANoticeThatIsNoLongerRelevantIsDropped()
    {
        var toast = new ToastService();
        bool stillCurrent = true;
        toast.ShowResult(new ToastContent { Title = "已保存", Text = "a.png", Duration = TimeSpan.FromMilliseconds(80) });
        toast.ShowNotice(new ToastContent { Text = "已打开 b.png", Key = "open-image", Duration = TimeSpan.FromSeconds(5) }, () => stillCurrent);
        Assert.Equal("已保存", toast.Current?.Content.Title);
        stillCurrent = false;

        await WaitForAsync(() => toast.Current is null, Ct);
        await Task.Delay(150);
        Assert.Null(toast.Current);
    }

    /// <summary>同类通知只保留最新一条：结果结束后直接提示最后打开的那张。</summary>
    [AvaloniaFact]
    public async Task OnlyTheLatestNoticeOfAKindIsKept()
    {
        var toast = new ToastService();
        var shown = new List<string?>();
        toast.Changed += (_, _) => shown.Add(toast.Current?.Content.Text);
        toast.ShowResult(new ToastContent { Title = "已保存", Duration = TimeSpan.FromMilliseconds(80) });
        toast.ShowNotice(new ToastContent { Text = "已打开 b.png", Key = "open-image", Duration = TimeSpan.FromSeconds(5) });
        toast.ShowNotice(new ToastContent { Text = "已打开 c.png", Key = "open-image", Duration = TimeSpan.FromSeconds(5) });

        await WaitForAsync(() => toast.Current?.Content.Text == "已打开 c.png", Ct);
        Assert.DoesNotContain("已打开 b.png", shown);
        Assert.True(toast.Current!.IsOpen);
    }

    [AvaloniaFact]
    public void UnkeyedNoticesKeepTheCurrentAndQueuedResults()
    {
        var toast = new ToastService();
        var first = new ToastContent { Title = "已保存", Text = "a.ftif" };
        var second = new ToastContent { Title = "已保存", Text = "b.ftif" };
        var notice = new ToastContent { Text = "已复制" };
        toast.ShowResult(first);
        toast.ShowResult(second);
        toast.ShowNotice(notice);
        toast.ShowNotice(notice);

        Assert.Same(first, toast.Current?.Content);
        toast.Dismiss();
        Assert.Same(second, toast.Current?.Content);
        toast.Dismiss();
        Assert.Same(notice, toast.Current?.Content);
        toast.Dismiss();
        Assert.Same(notice, toast.Current?.Content);
        toast.Dismiss();
        Assert.Null(toast.Current);
    }

    [AvaloniaFact]
    public void AnIrrelevantNoticeCannotReplaceTheCurrentNoticeWithTheSameKey()
    {
        var toast = new ToastService();
        var current = new ToastContent { Text = "b.png", Key = "open-image" };
        toast.ShowNotice(current);
        toast.ShowNotice(current with { Text = "c.png" }, stillRelevant: () => false);

        Assert.Same(current, toast.Current?.Content);
        toast.Dismiss();
        Assert.Null(toast.Current);
    }

    /// <summary>紧要提醒顶掉正在显示的结果，提醒结束后结果完整地再显示一次。</summary>
    [AvaloniaFact]
    public async Task AnUrgentNoticeReplaysTheResultItDisplaces()
    {
        var toast = new ToastService();
        toast.ShowResult(new ToastContent { Title = "已保存", Text = "a.ftif", Duration = TimeSpan.FromSeconds(5) });
        Assert.Equal("a.ftif", toast.Current?.Content.Text);

        toast.ShowUrgent(new ToastContent { Text = "图像数据损坏或不完整。", Icon = EditorIcons.Error, Duration = TimeSpan.FromMilliseconds(80) });
        Assert.Equal("图像数据损坏或不完整。", toast.Current?.Content.Text);

        await WaitForAsync(() => toast.Current?.Content.Text == "a.ftif", Ct);
        Assert.Equal("已保存", toast.Current?.Content.Title);
        Assert.True(toast.Current!.IsOpen);
        toast.Dismiss();
        await WaitForAsync(() => toast.Current is null, Ct);
    }

    [AvaloniaFact]
    public void AnInterruptedResultIsRecheckedWhenReplayed()
    {
        var toast = new ToastService();
        var first = new ToastContent { Title = "已保存", Text = "a.ftif" };
        var second = new ToastContent { Title = "已保存", Text = "b.ftif" };
        bool relevant = true;
        toast.ShowNotice(new ToastContent { Key = "open-image" });
        toast.ShowResult(first, stillRelevant: () => relevant);
        toast.ShowResult(second);
        Assert.Same(first, toast.Current?.Content);

        toast.ShowUrgent(new ToastContent { Text = "打开失败", Icon = EditorIcons.Error });
        relevant = false;
        toast.Dismiss();
        Assert.Same(second, toast.Current?.Content);
        toast.Dismiss();
        Assert.Null(toast.Current);
    }

    /// <summary>两个窗口共用一个服务：后到的结果排在正在显示的结果之后，不会把它截断。</summary>
    [AvaloniaFact]
    public async Task ResultsFromTwoWindowsShareOneQueue()
    {
        var toast = new ToastService();
        var editor = new Window { Width = 300, Height = 200, Content = new ToastHost { Service = toast } };
        var browser = new Window { Width = 300, Height = 200, Content = new ToastHost { Service = toast } };
        editor.Show();
        browser.Show();
        try
        {
            toast.ShowResult(new ToastContent { Title = "已保存", Text = "a.ftif", Duration = TimeSpan.FromMilliseconds(120) });
            toast.ShowResult(new ToastContent { Title = "已移到回收站", Text = "b.png", Duration = TimeSpan.FromMilliseconds(120) });
            await Task.Delay(40);
            Assert.Equal("已保存", toast.Current?.Content.Title);

            await WaitForAsync(() => toast.Current?.Content.Title == "已移到回收站", Ct);
            await WaitForAsync(() => toast.Current is null, Ct);
        }
        finally
        {
            browser.Close();
            editor.Close();
        }
    }

    /// <summary>
    /// 失败提示撤下后同位置留下入口：提示还在时不出现，之后的成功提示不覆盖它；
    /// 点开只用面向用户的文案（正文与说明行）重看。
    /// </summary>
    [AvaloniaFact]
    public async Task LastFailureStaysReviewableAfterItsToastDisappears()
    {
        var toast = new ToastService();
        var window = new Window { Width = 600, Height = 400, Content = new ToastHost { Service = toast } };
        window.Show();
        try
        {
            var host = Assert.IsType<ToastHost>(window.Content);
            var entry = host.FindControl<Button>("LastErrorEntry")!;
            var surface = host.FindControl<Border>("Surface")!;
            Assert.False(entry.IsVisible);

            toast.Show(new ToastContent
            {
                Title = "保存失败",
                Text = "a.ftif",
                Detail = "目标文件正在被其他程序占用。",
                Tone = ToastTone.Error,
                Duration = TimeSpan.FromSeconds(5)
            });
            await WaitForAsync(() => toast.Current?.Content.Title == "保存失败", Ct);
            Dispatcher.UIThread.RunJobs();
            // 提示还在时入口让位，同一位置不出现两份内容。
            Assert.True(surface.IsVisible);
            Assert.False(entry.IsVisible);

            toast.Dismiss();
            await WaitForAsync(() => toast.Current is null, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.False(surface.IsVisible);
            Assert.True(entry.IsVisible);
            var entryText = host.FindControl<TextBlock>("LastErrorText")!;
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, ToastLastErrorEntryFormat, "保存失败"), entryText.Text);

            // 之后的成功提示不覆盖可重看的失败。
            toast.Show(new ToastContent
            {
                Title = "已保存",
                Text = "b.png",
                Tone = ToastTone.Success,
                Duration = TimeSpan.FromMilliseconds(60)
            });
            await WaitForAsync(() => toast.Current is null, Ct);
            Dispatcher.UIThread.RunJobs();
            Assert.True(entry.IsVisible);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, ToastLastErrorEntryFormat, "保存失败"), entryText.Text);

            entry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible), Ct);
            var dialog = Assert.Single(window.OwnedWindows, dialog => dialog.IsVisible);
            // 重看的是当时的正文与说明行，不附带诊断信息。
            var message = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text?.Contains("目标文件正在被其他程序占用。") == true).Text;
            Assert.StartsWith("a.ftif", message);
            var confirm = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, Strings.Browser_Confirm));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !dialog.IsVisible, Ct);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>从入口重看失败后，焦点回到点开之前所在的位置；没有标题的失败用通用标题。</summary>
    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ReviewingTheLastFailureReturnsFocusToWhereItWas(bool originalVisible, bool entryVisible)
    {
        var toast = new ToastService();
        var nameBox = new TextBox
        {
            Width = 200,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var window = new Window
        {
            Width = 600,
            Height = 400,
            Content = new Panel { Children = { nameBox, new ToastHost { Service = toast } } }
        };
        window.Show();
        try
        {
            toast.Show(new ToastContent
            {
                Text = "目标文件正在被其他程序占用。",
                Tone = ToastTone.Error,
                Duration = TimeSpan.FromMilliseconds(60)
            });
            await WaitForAsync(() => toast.Current is null, Ct);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var host = window.GetVisualDescendants().OfType<ToastHost>().Single();
            var entry = host.FindControl<Button>("LastErrorEntry")!;
            Assert.True(entry.IsVisible);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, ToastLastErrorEntryFormat, "目标文件正在被其他程序占用。"),
                host.FindControl<TextBlock>("LastErrorText")!.Text);

            nameBox.Focus();
            Assert.True(nameBox.IsFocused);
            var point = entry.TranslatePoint(new Point(entry.Bounds.Width / 2, entry.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible), Ct);
            var dialog = Assert.Single(window.OwnedWindows, dialog => dialog.IsVisible);
            var texts = dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToArray();
            Assert.Contains(Strings.Toast_LastErrorTitle, texts);
            Assert.Contains("目标文件正在被其他程序占用。", texts);

            // 在模态框还打开时撤下原控件或整个提示区，避免靠关窗与异步续体的竞速触发回退。
            nameBox.IsVisible = originalVisible;
            host.IsVisible = entryVisible;
            Assert.Equal(originalVisible, nameBox.IsEffectivelyVisible);
            Assert.Equal(entryVisible, entry.IsEffectivelyVisible);

            var confirm = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, Strings.Browser_Confirm));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !dialog.IsVisible, Ct);
            Dispatcher.UIThread.RunJobs();
            if (originalVisible)
                Assert.True(nameBox.IsFocused);
            else if (entryVisible)
                Assert.True(entry.IsFocused);
            else
            {
                Assert.False(nameBox.IsFocused);
                Assert.False(entry.IsFocused);
            }
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>可重看的失败只属于当时的窗口：关窗即清，新窗口共用同一服务也不会重看旧失败。</summary>
    [AvaloniaFact]
    public async Task LastFailureEntryDoesNotOutliveItsWindow()
    {
        var toast = new ToastService();
        var first = new Window { Width = 600, Height = 400, Content = new ToastHost { Service = toast } };
        first.Show();
        var entry = Assert.IsType<ToastHost>(first.Content).FindControl<Button>("LastErrorEntry")!;
        toast.Show(new ToastContent
        {
            Title = "保存失败",
            Text = "a.ftif",
            Tone = ToastTone.Error,
            Duration = TimeSpan.FromMilliseconds(60)
        });
        await WaitForAsync(() => toast.Current is null, Ct);
        Dispatcher.UIThread.RunJobs();
        Assert.True(entry.IsVisible);

        first.Close();
        Assert.False(entry.IsVisible);

        var second = new Window { Width = 600, Height = 400, Content = new ToastHost { Service = toast } };
        try
        {
            second.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.False(Assert.IsType<ToastHost>(second.Content).FindControl<Button>("LastErrorEntry")!.IsVisible);
        }
        finally
        {
            second.Close();
        }
    }

    [AvaloniaFact]
    public void SharedToastQueueKeepsFailuresLocalToEachWindow()
    {
        var toast = new ToastService();
        var browser = new BrowserWindow { Toast = toast };
        var editorHost = new ToastHost { Service = toast };
        var editor = new Window { Content = editorHost };
        browser.Show();
        editor.Show();
        try
        {
            var browserHost = browser.FindControl<ToastHost>("ToastHost")!;
            var browserEntry = browserHost.FindControl<Button>("LastErrorEntry")!;
            toast.ShowUrgent(FileOutcomeToasts.SaveFailed("editor.ftif", "保存失败"));
            toast.Dismiss();
            Assert.True(editorHost.FindControl<Button>("LastErrorEntry")!.IsVisible);
            Assert.False(browserEntry.IsVisible);
            browser.ReportBrowserError("无法复制图片");
            browser.ReportBrowserError("");
            Assert.True(browserEntry.IsVisible);
            Assert.Contains("无法复制图片", browserHost.FindControl<TextBlock>("LastErrorText")!.Text);
            Assert.Contains("editor.ftif", ToolTip.GetTip(editorHost.FindControl<Button>("LastErrorEntry")!)?.ToString());
        }
        finally
        {
            editor.Close();
            browser.Close();
        }
    }

    [AvaloniaFact]
    public void PermanentDeleteAndAlreadyActiveErrorsAreNotNewFailures()
    {
        var toast = new ToastService();
        toast.ShowUrgent(FileOutcomeToasts.SaveFailed("old.ftif", "保存失败"));
        var host = new ToastHost { Service = toast };
        var window = new Window { Content = host };
        window.Show();
        try
        {
            toast.Dismiss();
            var entry = host.FindControl<Button>("LastErrorEntry")!;
            Assert.False(entry.IsVisible);
            toast.ShowResult(FileOutcomeToasts.Deleted("a.png", recycled: false));
            toast.Dismiss();
            Assert.False(entry.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ReplayedFailureDoesNotReplaceNewerFailure()
    {
        var toast = new ToastService();
        var host = new ToastHost { Service = toast };
        var window = new Window { Content = host };
        window.Show();
        try
        {
            toast.ShowUrgent(FileOutcomeToasts.SaveFailed("first.ftif", "失败"));
            toast.ShowUrgent(FileOutcomeToasts.SaveFailed("second.ftif", "失败"));
            toast.Dismiss();
            Assert.Equal("first.ftif", toast.Current?.Content.Detail);
            toast.Dismiss();
            Assert.Contains("second.ftif", ToolTip.GetTip(host.FindControl<Button>("LastErrorEntry")!)?.ToString());
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }
}
