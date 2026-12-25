using System.Text;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// 编辑窗的筛选结果队列条（D154）：只在队列激活时出现，显示「筛选结果 n / N」与读屏位置；
/// 队列上一张／下一张与 Ctrl+←/→ 共用同一个导航请求和可导航状态，首尾不发请求；退出队列只通知宿主，不经过切换闸门。
/// </summary>
public sealed class EditorFilterQueueBarTests
{
    private static readonly CompositeFormat WorkflowQueueProgressFormat = CompositeFormat.Parse(Strings.Workflow_QueueProgressFormat);
    private static readonly CompositeFormat WorkflowQueueProgressAnnouncementFormat = CompositeFormat.Parse(Strings.Workflow_QueueProgressAnnouncementFormat);

    private static EditorWindow CreateWindow(
        Func<NavigationReason, string?, Task<SwitchResult>>? gate = null,
        EventHandler? onExit = null)
    {
        var window = new EditorWindow();
        window.ConfigureNavigation((reason, path) => gate?.Invoke(reason, path) ?? Task.FromResult(SwitchResult.Stayed));
        if (onExit is not null)
        {
            window.FilterQueueExitRequested += onExit;
        }

        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void Click(EditorWindow window, string name)
    {
        var button = Assert.IsType<Button>(window.FindControl<Button>(name));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void QueueBarStaysHiddenWithoutAQueue()
    {
        var window = CreateWindow();
        try
        {
            Assert.False(window.IsFilterQueueVisible);
            Assert.False(Assert.IsType<StackPanel>(window.FindControl<StackPanel>("QueueStatusBar")).IsEffectivelyVisible);
            Assert.False(Assert.IsType<Button>(window.FindControl<Button>("QueueExitButton")).IsEffectivelyVisible);
            Assert.False(Assert.IsType<Button>(window.FindControl<Button>("QueuePreviousButton")).IsEffectivelyVisible);
            Assert.False(Assert.IsType<Button>(window.FindControl<Button>("QueueNextButton")).IsEffectivelyVisible);
            Assert.True(Assert.IsType<Border>(window.FindControl<Border>("NavigationStatusBar")).IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void QueueBarShowsTheProgressAndAnnouncesThePositionToScreenReaders()
    {
        var window = CreateWindow();
        try
        {
            window.SetFilterQueue((4, 12));

            Assert.True(window.IsFilterQueueVisible);
            Assert.Equal(
                string.Format(CultureInfo.CurrentCulture, WorkflowQueueProgressFormat, 4, 12),
                window.FilterQueueProgressText);
            Assert.Equal(
                string.Format(CultureInfo.CurrentCulture, WorkflowQueueProgressAnnouncementFormat, 4, 12),
                window.FilterQueueProgressName);
            Assert.Equal(Strings.Workflow_QueueExit, Assert.IsType<Button>(window.FindControl<Button>("QueueExitButton")).Content?.ToString());

            // 队列条挂在导航状态栏内：状态栏整体显示时才出现，随状态栏一起隐藏。
            var bar = Assert.IsType<StackPanel>(window.FindControl<StackPanel>("QueueStatusBar"));
            Assert.Contains(bar.GetVisualAncestors().OfType<Border>(), ancestor => ancestor.Name == "NavigationStatusBar");
            Assert.True(bar.IsEffectivelyVisible);

            window.SetFilterQueue(null);
            Assert.False(window.IsFilterQueueVisible);
            Assert.False(bar.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void QueueButtonsFollowTheNavigationAvailabilityAndStaySilentAtTheEnds()
    {
        var requests = new List<NavigationReason>();
        var window = CreateWindow((reason, _) =>
        {
            requests.Add(reason);
            return Task.FromResult(SwitchResult.Stayed);
        });
        try
        {
            window.SetFilterQueue((1, 2));
            window.SetNavigationAvailability(previous: false, next: true);
            Assert.False(window.IsQueuePreviousEnabled);
            Assert.True(window.IsQueueNextEnabled);

            window.SetNavigationAvailability(previous: true, next: false);
            Assert.True(window.IsQueuePreviousEnabled);
            Assert.False(window.IsQueueNextEnabled);

            // 可导航状态为假时即使收到点击也不发请求，与键盘、鼠标侧键的判断一致。
            window.SetNavigationAvailability(previous: false, next: false);
            Click(window, "QueuePreviousButton");
            Click(window, "QueueNextButton");
            Assert.Empty(requests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void QueueButtonsShareTheKeyboardNavigationRequest()
    {
        var requests = new List<(NavigationReason Reason, string? Path)>();
        var window = CreateWindow((reason, path) =>
        {
            requests.Add((reason, path));
            return Task.FromResult(SwitchResult.Stayed);
        });
        try
        {
            window.SetFilterQueue((2, 3));
            window.SetNavigationAvailability(previous: true, next: true);

            Click(window, "QueueNextButton");
            Click(window, "QueuePreviousButton");

            // 目标路径由宿主按队列快照解析，编辑窗不自带顺序（I2：不存在第二套排序状态）。
            Assert.Equal([(NavigationReason.Next, (string?)null), (NavigationReason.Previous, (string?)null)], requests);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ExitButtonNotifiesTheHostOnceWithoutNavigating()
    {
        var requests = new List<NavigationReason>();
        var exits = 0;
        var window = CreateWindow((reason, _) =>
        {
            requests.Add(reason);
            return Task.FromResult(SwitchResult.Stayed);
        }, (_, _) => exits++);
        try
        {
            window.SetFilterQueue((3, 5));
            Assert.True(window.IsQueueExitEnabled);

            Click(window, "QueueExitButton");

            Assert.Equal(1, exits);
            Assert.Empty(requests);
            // 编辑窗不自行隐藏队列条：宿主恢复普通导航后再收起，避免进度与实际导航范围短暂不一致。
            Assert.True(window.IsFilterQueueVisible);
        }
        finally
        {
            window.Close();
        }
    }
}
