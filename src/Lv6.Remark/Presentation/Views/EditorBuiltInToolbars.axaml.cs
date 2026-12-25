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
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lv6.Remark.Presentation.Controls;

namespace Lv6.Remark.Presentation.Views;

/// <summary>编辑器自带的工具区、属性区和缩放控件。</summary>
public partial class EditorBuiltInToolbars : UserControl
{
    public AnnotationToolbar AnnotationToolbar { get; private set; } = null!;

    internal Control? NavigationContent
    {
        get => this.FindControl<ContentControl>("NavigationHost")!.Content as Control;
        set => this.FindControl<ContentControl>("NavigationHost")!.Content = value;
    }

    public EditorBuiltInToolbars()
    {
        AvaloniaXamlLoader.Load(this);
        AnnotationToolbar = this.FindControl<AnnotationToolbar>("AnnotationToolbarControl")!;
        if (this.FindControl<Button>("MtifMenuButton") is { } mtifButton)
        {
            mtifButton.AddHandler(PointerPressedEvent, OnMtifMenuPointerPressed, RoutingStrategies.Tunnel);
            mtifButton.AddHandler(KeyDownEvent, OnMtifMenuKeyDown, RoutingStrategies.Tunnel);
            if (mtifButton.Flyout is MenuFlyout flyout)
            {
                flyout.Opening += (_, _) =>
                {
                    if (CanOpenMtifMenu?.Invoke() == false)
                    {
                        flyout.Hide();
                        // MenuFlyout.ShowAt finishes opening the popup after Opening returns;
                        // re-close and restore focus at Send priority before LostFocus posts EndEdit at Input priority.
                        Dispatcher.UIThread.Post(() =>
                        {
                            flyout.Hide();
                            RestoreBlockedMtifMenuFocus?.Invoke();
                        }, DispatcherPriority.Send);
                    }
                };
                flyout.Opened += (_, _) =>
                {
                    if (CanOpenMtifMenu?.Invoke() == false)
                        return;

                    // Ensure keyboard users land inside the opened menu immediately rather than on EditorView.
                    var firstItem = flyout.Items.OfType<MenuItem>().FirstOrDefault(item => item.Focusable && item.IsEffectivelyEnabled);
                    if (firstItem is not null && !flyout.Items.OfType<MenuItem>().Any(item => item.IsFocused))
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (flyout.IsOpen && CanOpenMtifMenu?.Invoke() != false &&
                                !flyout.Items.OfType<MenuItem>().Any(item => item.IsFocused))
                            {
                                firstItem.Focus(NavigationMethod.Directional);
                            }
                        }, DispatcherPriority.Input);
                    }
                };
            }
        }
    }

    internal Button PropertiesToggle => this.FindControl<Button>("ToggleSidebarButton")!;
    internal Func<bool>? CanOpenMtifMenu { get; set; }
    internal Action? RestoreBlockedMtifMenuFocus { get; set; }
    internal event EventHandler<RoutedEventArgs>? SidebarToggleRequested;

    internal event EventHandler<RoutedEventArgs>? BatchConversionRequested;

    internal void SetDocumentToolbarFocusable(bool focusable)
    {
        if (this.FindControl<Button>("ReplaceSourceButton") is { } replaceButton)
            replaceButton.Focusable = focusable;

        if (this.FindControl<Button>("MtifMenuButton") is not { } mtifButton)
            return;

        mtifButton.Focusable = focusable;
        if (mtifButton.Flyout is MenuFlyout flyout)
        {
            foreach (var item in flyout.Items.OfType<MenuItem>())
                item.Focusable = focusable;
        }
    }

    private void OnMtifMenuPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (CanOpenMtifMenu?.Invoke() == false)
            e.Handled = true;
    }

    private void OnMtifMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && CanOpenMtifMenu?.Invoke() == false)
        {
            e.Handled = true;
            RestoreBlockedMtifMenuFocus?.Invoke();
        }
    }

    private void OnBatchConversion(object? sender, RoutedEventArgs e) => BatchConversionRequested?.Invoke(this, e);

    private void OnToggleSidebar(object? sender, RoutedEventArgs e) => SidebarToggleRequested?.Invoke(this, e);
}
