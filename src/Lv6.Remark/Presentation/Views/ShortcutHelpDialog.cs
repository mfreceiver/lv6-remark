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
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views;

/// <summary>F1 完整快捷键速查卡片：复用 DialogWindow 风格，支持滚动、深浅主题、高 DPI 与 Esc 关闭恢复焦点。</summary>
internal sealed class ShortcutHelpDialog : DialogWindow
{
    private readonly Button _closeButton;
    private bool _closed;

    internal ShortcutHelpDialog(ShortcutScope scope, IReadOnlyList<AnnotationToolItem>? toolItems = null)
    {
        this[!WidthProperty] = new DynamicResourceExtension("DialogWidthWide");
        this[!MaxWidthProperty] = new DynamicResourceExtension("DialogWidthWide");

        string title = scope == ShortcutScope.Browser
            ? Strings.ShortcutHelp_BrowserTitle
            : Strings.ShortcutHelp_EditorTitle;
        Title = ProductInfo.WindowTitle(title);

        IReadOnlyList<ShortcutGroup> groups = scope == ShortcutScope.Browser
            ? ShortcutCatalog.GetBrowserGroups()
            : ShortcutCatalog.GetEditorGroups(toolItems ?? throw new ArgumentNullException(nameof(toolItems)));

        var content = new StackPanel { Spacing = 14 };
        foreach (var group in groups)
            content.Children.Add(BuildGroupSection(group));

        content.Children.Add(new TextBlock
        {
            Text = scope == ShortcutScope.Browser
                ? Strings.ShortcutHelp_Footnote_Browser
                : Strings.Review_EditorHelpFootnote,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeCaption"),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextTertiaryBrush")
        });

        _closeButton = ActionButton(Strings.ShortcutHelp_Close, CloseSelf, isDefault: true, isCancel: true);
        SetDialogContent(title, DialogTone.Question, content, _closeButton, _closeButton);

        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnDialogKeyUp, RoutingStrategies.Tunnel);
        Closed += (_, _) => _closed = true;
    }

    internal async Task ShowAsync(Window owner)
    {
        var previousFocus = owner.FocusManager?.GetFocusedElement();
        try
        {
            await ShowModalAsync<object?>(owner, null, CancellationToken.None);
        }
        finally
        {
            RestoreFocus(owner, previousFocus);
        }
    }

    private void CloseSelf()
    {
        if (_closed)
            return;

        _closed = true;
        CloseModal(null);
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseSelf();
        }
        else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F1)
        {
            e.Handled = true;
        }
    }

    private void OnDialogKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Escape or Key.F1)
            e.Handled = true;
    }

    private static void RestoreFocus(Window owner, IInputElement? previousFocus)
    {
        if (!owner.IsVisible || previousFocus is null)
            return;

        if (previousFocus is Control control && (!control.IsEffectivelyVisible || !control.IsEnabled || !control.Focusable))
            return;

        if (ReferenceEquals(owner.FocusManager?.GetFocusedElement(), previousFocus))
            return;

        previousFocus.Focus();
    }

    private static StackPanel BuildGroupSection(ShortcutGroup group)
    {
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = group.Title,
            FontWeight = FontWeight.SemiBold,
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeCaption"),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush")
        });

        section.Children.Add(group.IsToolGrid
            ? BuildToolGrid(group.Entries)
            : BuildEntryTable(group.Entries));

        return section;
    }

    private static Grid BuildEntryTable(IReadOnlyList<ShortcutEntry> entries)
    {
        var table = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("148,*"),
            RowSpacing = 5,
            ColumnSpacing = 12
        };

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            table.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

            var keycap = CreateKeycap(entry.Gesture);
            keycap.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetRow(keycap, i);
            Grid.SetColumn(keycap, 0);
            table.Children.Add(keycap);

            Control description = entry.Condition is null
                ? CreateDescriptionText(entry.Description)
                : new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        CreateDescriptionText(entry.Description),
                        new TextBlock
                        {
                            Text = $"（{entry.Condition}）",
                            VerticalAlignment = VerticalAlignment.Center,
                            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeCaption"),
                            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextTertiaryBrush")
                        }
                    }
                };
            Grid.SetRow(description, i);
            Grid.SetColumn(description, 1);
            table.Children.Add(description);
        }

        return table;
    }

    private static Grid BuildToolGrid(IReadOnlyList<ShortcutEntry> entries)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("36,*,16,36,*"),
            RowSpacing = 5,
            ColumnSpacing = 8
        };

        int rowCount = (entries.Count + 1) / 2;
        for (int row = 0; row < rowCount; row++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int i = 0; i < entries.Count; i++)
        {
            int row = i / 2;
            int colOffset = (i % 2) * 3;
            var entry = entries[i];

            var keycap = CreateKeycap(entry.Gesture);
            keycap.HorizontalAlignment = HorizontalAlignment.Left;
            keycap.MinWidth = 28;
            Grid.SetRow(keycap, row);
            Grid.SetColumn(keycap, colOffset);
            grid.Children.Add(keycap);

            var desc = CreateDescriptionText(entry.Description);
            Grid.SetRow(desc, row);
            Grid.SetColumn(desc, colOffset + 1);
            grid.Children.Add(desc);
        }

        return grid;
    }

    private static Border CreateKeycap(string gesture) => new()
    {
        Padding = new Thickness(6, 2),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        VerticalAlignment = VerticalAlignment.Center,
        [!Border.BackgroundProperty] = new DynamicResourceExtension("BadgeBackgroundBrush"),
        [!Border.BorderBrushProperty] = new DynamicResourceExtension("BadgeBorderBrush"),
        Child = new TextBlock
        {
            Text = gesture,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeCaption"),
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimaryBrush")
        }
    };

    private static TextBlock CreateDescriptionText(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center,
        [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeCaption"),
        [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimaryBrush")
    };
}
