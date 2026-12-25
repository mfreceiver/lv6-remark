#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>底部低对比度常驻快捷键提示条：按可用宽度优先保留高频项与「全部快捷键」按钮。</summary>
public partial class ShortcutHintBar : UserControl
{
    private const double HintSpacing = 12;

    private readonly List<HintItem> _items = [];
    private readonly Dictionary<string, string?> _labelOverrides = new(StringComparer.Ordinal);
    private TopLevel? _topLevel;
    private ShortcutScope _scope;
    private bool _scopeInitialized;
    private bool _isAttached;
    private bool _recomputePending;
    private int _attachGeneration;

    public ShortcutHintBar()
    {
        InitializeComponent();
        HelpKeyText.Text = ShortcutCatalog.HelpGesture;
        Loaded += (_, _) => UpdateVisibleHints(HintsHost.Bounds.Width);
    }

    internal event EventHandler? HelpRequested;

    internal ShortcutScope Scope
    {
        get => _scope;
        set
        {
            if (_scopeInitialized && _scope == value)
                return;

            _scope = value;
            _scopeInitialized = true;
            BuildHints(value);
        }
    }

    internal int TotalHintCount => _items.Count;

    internal int VisibleHintCount
    {
        get
        {
            int count = 0;
            foreach (var item in _items)
            {
                if (item.Control.IsVisible)
                    count++;
            }

            return count;
        }
    }

    internal IReadOnlyList<string> GetVisibleGestures()
    {
        var result = new List<string>();
        foreach (var item in _items)
        {
            if (item.Control.IsVisible)
                result.Add(item.Entry.Gesture);
        }

        return result;
    }

    internal void ApplyAvailableWidth(double width) => UpdateVisibleHints(width);

    /// <summary>
    /// 按手势改写提示文字：非空值替换默认说明，空串收起该项，null 恢复默认。
    /// 供命令能力随选择状态变化的快捷键使用，调用方与按键处理共用同一套命令可用性判断。
    /// </summary>
    internal void SetHintLabel(string gesture, string? label)
    {
        if (_labelOverrides.TryGetValue(gesture, out string? current) && current == label)
            return;

        if (label is null)
            _labelOverrides.Remove(gesture);
        else
            _labelOverrides[gesture] = label;

        bool changed = false;
        foreach (var item in _items)
        {
            if (string.Equals(item.Entry.Gesture, gesture, StringComparison.Ordinal))
            {
                ApplyLabel(item);
                changed = true;
            }
        }

        if (changed)
            InvalidateMeasuredWidths();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _attachGeneration++;
        _recomputePending = false;
        if (_topLevel is not null)
            _topLevel.ScalingChanged -= OnTopLevelScalingChanged;

        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
            _topLevel.ScalingChanged += OnTopLevelScalingChanged;

        InvalidateMeasuredWidths();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        _attachGeneration++;
        _recomputePending = false;
        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= OnTopLevelScalingChanged;
            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == FontFamilyProperty ||
            change.Property == FontSizeProperty ||
            change.Property == FontStyleProperty ||
            change.Property == FontWeightProperty ||
            change.Property == FontStretchProperty ||
            change.Property == FlowDirectionProperty)
        {
            InvalidateMeasuredWidths();
        }
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e) => InvalidateMeasuredWidths();

    private void InvalidateMeasuredWidths()
    {
        foreach (var item in _items)
        {
            item.NaturalWidth = 0;
            item.Control.InvalidateMeasure();
        }

        ScheduleRecompute();
    }

    private void ScheduleRecompute()
    {
        if (!_isAttached || _recomputePending || _items.Count == 0)
            return;

        _recomputePending = true;
        int generation = _attachGeneration;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _attachGeneration)
                return;

            _recomputePending = false;
            if (!_isAttached || HintsHost is null || _items.Count == 0)
                return;

            UpdateVisibleHints(HintsHost.Bounds.Width);
        }, DispatcherPriority.Loaded);
    }

    private void BuildHints(ShortcutScope scope)
    {
        _items.Clear();
        HintsPanel.Children.Clear();

        foreach (var entry in ShortcutCatalog.GetHintEntries(scope))
        {
            if (string.Equals(entry.Gesture, ShortcutCatalog.HelpGesture, StringComparison.Ordinal))
            {
                HelpKeyText.Text = entry.Gesture;
                continue;
            }

            var labelText = new TextBlock
            {
                Classes = { "shortcut-desc-text" },
                Text = entry.HintLabel ?? entry.Description
            };
            var control = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock
                    {
                        Classes = { "shortcut-key-text" },
                        Text = entry.Gesture
                    },
                    labelText
                }
            };
            ToolTip.SetTip(control, $"{entry.Gesture}  {entry.Description}");

            var item = new HintItem(entry, control, labelText);
            ApplyLabel(item);
            _items.Add(item);
            HintsPanel.Children.Add(control);
        }

        UpdateVisibleHints(HintsHost.Bounds.Width);
    }

    /// <summary>把当前的手势改写应用到单项：空串收起，其余显示改写或默认说明。</summary>
    private void ApplyLabel(HintItem item)
    {
        _labelOverrides.TryGetValue(item.Entry.Gesture, out string? label);
        item.Label.Text = label is { Length: > 0 } ? label : item.Entry.HintLabel ?? item.Entry.Description;
        item.Suppressed = label is "";
        if (item.Suppressed)
            item.Control.IsVisible = false;
        else
            item.Control.IsVisible = true;
    }

    private void OnHintsHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            UpdateVisibleHints(e.NewSize.Width);
    }

    private void UpdateVisibleHints(double availableWidth)
    {
        if (_items.Count == 0)
            return;

        if (availableWidth <= 0 || double.IsNaN(availableWidth))
        {
            foreach (var item in _items)
                item.Control.IsVisible = false;
            return;
        }

        if (double.IsInfinity(availableWidth))
        {
            foreach (var item in _items)
                item.Control.IsVisible = !item.Suppressed;
            return;
        }

        // 先按无限宽度测得每个提示项的真实所需宽度，再按优先级从小到大依次保留。
        var infinite = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (var item in _items)
        {
            if (item.Suppressed || item.NaturalWidth > 0)
                continue;

            bool wasVisible = item.Control.IsVisible;
            item.Control.IsVisible = true;
            item.Control.Measure(infinite);
            item.NaturalWidth = item.Control.DesiredSize.Width;
            item.Control.IsVisible = wasVisible;
        }

        var visibleSet = new HashSet<HintItem>();
        double usedWidth = 0;

        foreach (var item in _items.OrderBy(i => i.Entry.HintPriority))
        {
            if (item.Suppressed)
                continue;

            double widthWithItem = visibleSet.Count == 0
                ? item.NaturalWidth
                : usedWidth + HintSpacing + item.NaturalWidth;

            if (widthWithItem <= availableWidth + 0.5)
            {
                visibleSet.Add(item);
                usedWidth = widthWithItem;
            }
        }

        foreach (var item in _items)
            item.Control.IsVisible = visibleSet.Contains(item);
    }

    private void OnAllShortcutsClick(object? sender, RoutedEventArgs e)
    {
        HelpRequested?.Invoke(this, EventArgs.Empty);
    }

    private sealed class HintItem(ShortcutEntry entry, Control control, TextBlock label)
    {
        internal ShortcutEntry Entry { get; } = entry;
        internal Control Control { get; } = control;
        internal TextBlock Label { get; } = label;
        internal double NaturalWidth { get; set; }
        internal bool Suppressed { get; set; }
    }
}
