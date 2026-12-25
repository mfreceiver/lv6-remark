using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Lv6.Remark.Presentation.Views;

/// <summary>
/// 浏览列表里一个文件（缩略图磁贴或详细信息行）的自动化节点：名称是文件名，
/// <see cref="AutomationProperties.ItemStatus"/> 承载已发布的选中状态，HelpText 承载可用性与标注数说明。
/// 缩略图列表的容器是按行打包的 <see cref="ListBoxItem"/>，选中落在文件上而不是行上，
/// 所以每个文件单独暴露一个节点；实机脚本与读屏按“名称 + ItemStatus”定位当前焦点文件。
/// </summary>
internal sealed class BrowserFileItemAutomationPeer(Control owner) : ControlAutomationPeer(owner)
{
    public const string ItemId = "BrowserFileItem";

    protected override string GetClassNameCore() => nameof(BrowserFileItemAutomationPeer);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    // 文件节点是可交互内容：即使宿主控件是 Border／StackPanel 这类默认不进自动化树的类型，也要暴露。
    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;
}
