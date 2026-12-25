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
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using System.Globalization;

namespace Lv6.Remark.Presentation.Controls
{
    public partial class FontFamilyPickerDropdown : UserControl
    {
        public static readonly StyledProperty<string> SelectedFontFamilyProperty =
            AvaloniaProperty.Register<FontFamilyPickerDropdown, string>(
                nameof(SelectedFontFamily),
                defaultValue: AnnotationFontFamilies.SimHei);

        public static IValueConverter FamilyNameConverter { get; } =
            new FuncValueConverter<string, string>(GetDisplayName);

        public static IValueConverter IsSupportedFamilyConverter { get; } =
            new FuncValueConverter<string, bool>(family => AnnotationFontFamilies.FindChoice(family) is not null);

        public string SelectedFontFamily
        {
            get => GetValue(SelectedFontFamilyProperty);
            set => SetValue(SelectedFontFamilyProperty, value);
        }

        public IReadOnlyList<string> FontFamilyOptions => AnnotationFontFamilies.Choices;

        public event EventHandler<string>? FontFamilyChanged;

        public FontFamilyPickerDropdown()
        {
            AvaloniaXamlLoader.Load(this);

            var popup = this.FindControl<Popup>("FontFamilyPopup");
            if (popup != null)
            {
                popup.Opened += OnPopupOpened;
            }
        }

        private void OnPopupOpened(object? sender, EventArgs e)
        {
            UpdateSelectedItems();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property != SelectedFontFamilyProperty ||
                this.FindControl<Popup>("FontFamilyPopup") is not { IsOpen: true } popup)
                return;

            if (AnnotationFontFamilies.FindChoice(SelectedFontFamily) is null)
                popup.IsOpen = false;
            else
                UpdateSelectedItems();
        }

        private static string GetDisplayName(string? family) => AnnotationFontFamilies.FindChoice(family) switch
        {
            AnnotationFontFamilies.SimHei => Strings.PropertyPanel_FontSimHei,
            AnnotationFontFamilies.SimSun => Strings.PropertyPanel_FontSimSun,
            AnnotationFontFamilies.FangSong => Strings.PropertyPanel_FontFangSong,
            AnnotationFontFamilies.KaiTi => Strings.PropertyPanel_FontKaiTi,
            _ => string.Format(CultureInfo.CurrentCulture, Strings.PropertyPanel_FontOther, family)
        };

        private void UpdateSelectedItems()
        {
            var popup = this.FindControl<Popup>("FontFamilyPopup");
            if (popup?.Child is Border border && border.Child is ScrollViewer viewer && viewer.Content is ItemsControl itemsControl)
            {
                foreach (var item in itemsControl.GetRealizedContainers())
                {
                    if (item is ContentPresenter presenter && presenter.Child is Button button)
                    {
                        button.Classes.Set("selected", button.CommandParameter is string fontFamily &&
                            string.Equals(fontFamily, SelectedFontFamily, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
        }

        private void OnDropdownButtonClick(object? sender, RoutedEventArgs e)
        {
            var popup = this.FindControl<Popup>("FontFamilyPopup");
            if (popup != null && AnnotationFontFamilies.FindChoice(SelectedFontFamily) is not null)
                popup.IsOpen = !popup.IsOpen;
        }

        private void OnFontFamilySelected(object? sender, RoutedEventArgs e)
        {
            if (sender is Button { CommandParameter: string family } &&
                AnnotationFontFamilies.FindChoice(family) is { } selectedFontFamily &&
                AnnotationFontFamilies.FindChoice(SelectedFontFamily) is not null)
            {
                SetCurrentValue(SelectedFontFamilyProperty, selectedFontFamily);

                Dispatcher.UIThread.Post(() =>
                {
                    var popup = this.FindControl<Popup>("FontFamilyPopup");
                    if (popup != null)
                    {
                        popup.IsOpen = false;
                    }

                    FontFamilyChanged?.Invoke(this, selectedFontFamily);
                }, DispatcherPriority.Input);
            }
        }
    }
}
