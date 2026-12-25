using Avalonia.Input;
using Lv6.Remark.Core.Abstractions;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>在确认或步进时提交编号，并显示分配结果。</summary>
public sealed class NumberInput : SteppedNumericInput
{
    /// <summary>编辑工具的下一编号。</summary>
    public bool IsNextNumber { get; set; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None &&
            DataContext is IAnnotationToolbarAdapter toolbar && GetCommittedNumber(toolbar) is { } committed)
        {
            DisplayValue(committed);
            if (IsNextNumber)
                toolbar.ClearNextNumberConflict();
            e.Handled = true;
            return;
        }
        if (IsNextNumber && e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None &&
            DataContext is IAnnotationToolbarAdapter nextToolbar)
            nextToolbar.ClearNextNumberConflict();

        base.OnKeyDown(e);
    }

    protected override void ApplyInput(decimal value)
    {
        if (DataContext is not IAnnotationToolbarAdapter toolbar || GetCommittedNumber(toolbar) is not { } committed)
            return;

        if (IsNextNumber)
            toolbar.SetNextNumber((int)value);
        else if (value != committed)
            toolbar.SelectedNumber = (int)value;

        DisplayValue(GetCommittedNumber(toolbar) ?? committed);
    }

    private int? GetCommittedNumber(IAnnotationToolbarAdapter toolbar) => IsNextNumber
        ? (toolbar.ShowStepStartNumber ? toolbar.NumberCounter : null)
        : (toolbar.HasSelectedNumber ? toolbar.SelectedNumber : null);
}
