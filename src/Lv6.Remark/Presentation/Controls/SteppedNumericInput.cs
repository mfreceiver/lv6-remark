using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>在回车、失焦或步进时将输入规范化为指定档位。</summary>
public class SteppedNumericInput : RestoringNumericInput
{
    private TextBox? _input;

    public SteppedNumericInput()
    {
        Minimum = 1;
        Increment = 1;
        FormatString = "0";
        ParsingNumberStyle = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite |
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _input = e.NameScope.Find<TextBox>("PART_TextBox");
    }

    // 推迟文本到数值的同步，以免输入中间状态时提交多次标注编辑。
    protected override void OnTextChanged(string? oldValue, string? newValue) { }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None)
        {
            base.OnKeyDown(e);
            return;
        }

        CommitText();
        e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        if (IsKeyboardFocusWithin)
            return;

        CommitText();
        base.OnLostFocus(e);
    }

    protected override void OnSpin(SpinEventArgs e)
    {
        var current = ReadDraft() ?? Value;
        var candidate = current is { } value
            ? value + (e.Direction == SpinDirection.Increase ? Increment : -Increment)
            : Minimum;
        ApplyInput(Normalize(candidate));
    }

    protected virtual decimal? InvalidInputValue => Minimum;

    protected virtual void ApplyInput(decimal value) => DisplayValue(value);

    protected void DisplayValue(decimal value)
    {
        SetCurrentValue(ValueProperty, value);
        RefreshText(value.ToString(FormatString, NumberFormat));
    }

    private void CommitText()
    {
        string? raw = _input?.Text ?? Text;
        string? formatted = Value?.ToString(FormatString, NumberFormat);
        if (raw == formatted || IsReadOnly)
            return;

        if (ReadDraft() is { } draft)
            ApplyInput(Normalize(draft));
        else if (!string.IsNullOrWhiteSpace(raw) && InvalidInputValue is { } fallback)
            ApplyInput(fallback);
        else if (Value is { } previous)
            DisplayValue(previous);
    }

    private decimal? ReadDraft()
    {
        string? raw = _input?.Text ?? Text;
        return decimal.TryParse(raw, ParsingNumberStyle, NumberFormat, out var parsed) ? parsed : null;
    }

    private decimal Normalize(decimal value)
    {
        value = Math.Clamp(value, Minimum, Maximum);
        var steps = decimal.Round((value - Minimum) / Increment, 0, MidpointRounding.AwayFromZero);
        return Math.Clamp(Minimum + steps * Increment, Minimum, Maximum);
    }

    private void RefreshText(string text)
    {
        SetCurrentValue(TextProperty, text);
        if (_input is { } input && input.Text != text)
            input.SetCurrentValue(TextBox.TextProperty, text);
        DataValidationErrors.ClearErrors(this);
    }
}
