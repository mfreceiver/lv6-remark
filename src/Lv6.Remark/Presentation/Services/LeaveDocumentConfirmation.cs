using Avalonia.Controls;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.Presentation.Services;

/// <summary>在离开当前文档前确认如何处理未保存的修改。</summary>
internal sealed class LeaveDocumentConfirmation(Window owner)
{
    internal Task<SwitchDecision> ConfirmAsync(SaveSession active, SwitchReason reason, CancellationToken ct)
    {
        string action = reason switch
        {
            SwitchReason.ReturnToBrowser => Strings.LeaveDocument_Return,
            SwitchReason.OpenFolder => Strings.LeaveDocument_Folder,
            SwitchReason.CloseEditor or SwitchReason.CloseBrowser => Strings.LeaveDocument_Close,
            SwitchReason.Exit => Strings.LeaveDocument_Exit,
            _ => Strings.LeaveDocument_Switch
        };
        string message = string.Format(active.IsFtifProject
            ? Strings.LeaveDocument_ProjectMessage : Strings.LeaveDocument_ImportedMessage,
            Path.GetFileName(active.Path), action);
        return SaveChoiceDialog<SwitchDecision>.ShowAsync(owner, Strings.LeaveDocument_Title, message,
            [(Strings.AnnotationToolbar_Save, SwitchDecision.Save),
             (Strings.Confirm_DiscardChanges, SwitchDecision.Discard),
             (Strings.Confirm_Cancel, SwitchDecision.Cancel)], SwitchDecision.Cancel, ct, DialogTone.Warning,
            secondaryDanger: SwitchDecision.Discard);
    }
}
