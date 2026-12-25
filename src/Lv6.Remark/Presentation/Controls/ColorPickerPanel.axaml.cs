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
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>提供调色板和屏幕取色入口。</summary>
    public partial class ColorPickerPanel : UserControl
    {
        public static readonly StyledProperty<Color> SelectedColorValueProperty =
            AvaloniaProperty.Register<ColorPickerPanel, Color>(
                nameof(SelectedColorValue),
                defaultValue: Color.Parse(StrokeToolSettings.Red));

        public static readonly StyledProperty<HsvColor> SelectedHsvColorProperty =
            AvaloniaProperty.Register<ColorPickerPanel, HsvColor>(
                nameof(SelectedHsvColor));

        public static readonly StyledProperty<Popup?> HostPopupProperty =
            AvaloniaProperty.Register<ColorPickerPanel, Popup?>(nameof(HostPopup));

        private bool _isScreenColorPickerOpen;

        public Color SelectedColorValue
        {
            get => GetValue(SelectedColorValueProperty);
            set => SetValue(SelectedColorValueProperty, value);
        }

        public HsvColor SelectedHsvColor
        {
            get => GetValue(SelectedHsvColorProperty);
            set => SetValue(SelectedHsvColorProperty, value);
        }

        public Popup? HostPopup
        {
            get => GetValue(HostPopupProperty);
            set => SetValue(HostPopupProperty, value);
        }

        public ColorPickerPanel()
        {
            AvaloniaXamlLoader.Load(this);
            Loaded += OnLoaded;
        }

        private void OnLoaded(object? sender, RoutedEventArgs e)
        {
            var colorView = this.FindControl<ColorView>("ColorViewControl");
            if (colorView?.PaletteColors == null)
            {
                return;
            }

            var paletteColors = colorView.PaletteColors.ToList();
            int count = paletteColors.Count;
            if (count < 13)
            {
                return;
            }

            paletteColors[count - 13] = Color.FromRgb(235, 235, 235);
            paletteColors[count - 7] = Color.FromRgb(20, 20, 20);
            paletteColors[count - 1] = Colors.Transparent;
            colorView.PaletteColors = paletteColors;
        }

        private void OnScreenColorPickerClick(object? sender, RoutedEventArgs e)
        {
            if (_isScreenColorPickerOpen)
            {
                return;
            }

            Window? owner = HostPopup?.PlacementTarget is Visual placementTarget
                ? TopLevel.GetTopLevel(placementTarget) as Window
                : TopLevel.GetTopLevel(this) as Window;

            _ = UiAction.RunAsync(async () =>
            {
                if (HostPopup != null)
                    HostPopup.IsOpen = false;

                _isScreenColorPickerOpen = true;
                try
                {
                    var picker = new ScreenColorPickerWindow();
                    if (await picker.PickAsync(owner) is { } color)
                        SelectedColorValue = color;
                }
                finally
                {
                    _isScreenColorPickerOpen = false;
                }
            }, nameof(ColorPickerPanel), message => (owner?.DataContext as MainViewModel)?.ShowNotification(message));
        }
    }
}
