using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>支持连续微调撤销和空输入恢复的放大倍率输入框。</summary>
public sealed class MagnifyAmountInput : SteppedNumericInput
{
    private long? _lastSpin;

    internal bool? ContinuesSpin { get; private set; }

    public MagnifyAmountInput()
    {
        Minimum = (decimal)MagnifyAnnotation.MinAmount;
        Maximum = (decimal)MagnifyAnnotation.MaxAmount;
        Increment = (decimal)MagnifyAnnotation.AmountStep;
        FormatString = "0.#";
    }

    protected override decimal? InvalidInputValue => null;

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        if (!IsKeyboardFocusWithin)
            _lastSpin = null;
        base.OnLostFocus(e);
    }

    protected override void OnSpin(SpinEventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        ContinuesSpin = _lastSpin is { } last && Stopwatch.GetElapsedTime(last, now).TotalMilliseconds <= 600;
        _lastSpin = now;
        try
        {
            base.OnSpin(e);
        }
        finally
        {
            ContinuesSpin = null;
        }
    }
}
