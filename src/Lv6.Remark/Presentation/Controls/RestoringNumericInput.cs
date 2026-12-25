using Avalonia.Controls;
using Avalonia.Input;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>失焦时将空白或无效输入恢复为最近一次有效数值。</summary>
public class RestoringNumericInput : NumericUpDown
{
    private decimal? _lastValue;

    protected override Type StyleKeyOverride => typeof(NumericUpDown);

    protected override void OnValueChanged(decimal? oldValue, decimal? newValue)
    {
        if (newValue.HasValue)
            _lastValue = newValue;
        base.OnValueChanged(oldValue, newValue);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (IsKeyboardFocusWithin || _lastValue is not { } last ||
            Value.HasValue && !DataValidationErrors.GetHasErrors(this))
            return;

        SetCurrentValue(ValueProperty, last);
        SetCurrentValue(TextProperty, last.ToString(FormatString, NumberFormat));
        DataValidationErrors.ClearErrors(this);
    }
}
