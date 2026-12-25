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
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Presentation.Controls
{
    public partial class StepTypePickerDropdown : UserControl
    {
        public static readonly StyledProperty<StepType> SelectedStepTypeProperty =
            AvaloniaProperty.Register<StepTypePickerDropdown, StepType>(
                nameof(SelectedStepType),
                defaultValue: StepType.Numeric);

        public static readonly StyledProperty<IEnumerable<StepType>> StepTypeOptionsProperty =
            AvaloniaProperty.Register<StepTypePickerDropdown, IEnumerable<StepType>>(
                nameof(StepTypeOptions),
                defaultValue: Array.Empty<StepType>());

        public StepType SelectedStepType
        {
            get => GetValue(SelectedStepTypeProperty);
            set => SetValue(SelectedStepTypeProperty, value);
        }

        public IEnumerable<StepType> StepTypeOptions
        {
            get => GetValue(StepTypeOptionsProperty);
            set => SetValue(StepTypeOptionsProperty, value);
        }

        public StepTypePickerDropdown()
        {
            AvaloniaXamlLoader.Load(this);

            var popup = this.FindControl<Popup>("StepTypePopup");
            if (popup != null)
            {
                popup.Opened += OnPopupOpened;
            }
        }

        private void OnPopupOpened(object? sender, EventArgs e)
        {
            UpdateSelectedItems();
        }

        private void UpdateSelectedItems()
        {
            var popup = this.FindControl<Popup>("StepTypePopup");
            if (popup?.Child is Border border && border.Child is ItemsControl itemsControl)
            {
                foreach (var item in itemsControl.GetRealizedContainers())
                {
                    if (item is ContentPresenter presenter && presenter.Child is Button button)
                    {
                        button.Classes.Set("selected", button.CommandParameter is StepType stepType && stepType == SelectedStepType);
                    }
                }
            }
        }

        private void OnDropdownButtonClick(object? sender, RoutedEventArgs e)
        {
            var popup = this.FindControl<Popup>("StepTypePopup");
            if (popup != null)
            {
                popup.IsOpen = !popup.IsOpen;
            }
        }

        private void OnStepTypeSelected(object? sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.CommandParameter is StepType selectedStepType)
            {
                SelectedStepType = selectedStepType;
                UpdateSelectedItems();

                Dispatcher.UIThread.Post(() =>
                {
                    var popup = this.FindControl<Popup>("StepTypePopup");
                    if (popup != null)
                    {
                        popup.IsOpen = false;
                    }
                }, DispatcherPriority.Input);
            }
        }
    }
}
