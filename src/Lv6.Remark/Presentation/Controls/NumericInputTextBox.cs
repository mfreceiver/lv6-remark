using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>将数值文本框的键盘焦点环绘制在整个数值控件外侧。</summary>
internal sealed class NumericInputTextBox : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override Control GetTemplateFocusTarget() =>
        this.FindAncestorOfType<NumericUpDown>() ?? base.GetTemplateFocusTarget();
}
