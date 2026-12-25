using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>显示圆角轮廓并提供常用半径档位。</summary>
    public partial class CornerRadiusPickerDropdown : UserControl
    {
        public static readonly StyledProperty<int> SelectedCornerRadiusProperty =
            AvaloniaProperty.Register<CornerRadiusPickerDropdown, int>(
                nameof(SelectedCornerRadius),
                defaultValue: 4);

        public static readonly StyledProperty<IEnumerable<int>> CornerRadiusOptionsProperty =
            AvaloniaProperty.Register<CornerRadiusPickerDropdown, IEnumerable<int>>(
                nameof(CornerRadiusOptions),
                defaultValue: GetDefaultCornerRadiusOptions());

        public int SelectedCornerRadius
        {
            get => GetValue(SelectedCornerRadiusProperty);
            set => SetValue(SelectedCornerRadiusProperty, value);
        }

        public IEnumerable<int> CornerRadiusOptions
        {
            get => GetValue(CornerRadiusOptionsProperty);
            set => SetValue(CornerRadiusOptionsProperty, value);
        }

        public event EventHandler<int>? CornerRadiusChanged;

        public CornerRadiusPickerDropdown()
        {
            AvaloniaXamlLoader.Load(this);

            var popup = this.FindControl<Popup>("CornerRadiusPopup");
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
            var popup = this.FindControl<Popup>("CornerRadiusPopup");
            if (popup?.Child is Border border && border.Child is ItemsControl itemsControl)
            {
                foreach (var item in itemsControl.GetRealizedContainers())
                {
                    if (item is ContentPresenter presenter && presenter.Child is Button button)
                    {
                        button.Classes.Set("selected", button.CommandParameter is int radius && radius == SelectedCornerRadius);
                    }
                }
            }
        }

        private void OnDropdownButtonClick(object? sender, RoutedEventArgs e)
        {
            var popup = this.FindControl<Popup>("CornerRadiusPopup");
            if (popup != null)
            {
                popup.IsOpen = !popup.IsOpen;
            }
        }

        private void OnCornerRadiusSelected(object? sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.CommandParameter is int selectedRadius)
            {
                SetCurrentValue(SelectedCornerRadiusProperty, selectedRadius);
                CornerRadiusChanged?.Invoke(this, selectedRadius);
                UpdateSelectedItems();

                var popup = this.FindControl<Popup>("CornerRadiusPopup");
                if (popup != null)
                {
                    popup.IsOpen = false;
                }
            }
        }

        private static IEnumerable<int> GetDefaultCornerRadiusOptions()
        {
            return new List<int> { 0, 2, 4, 6, 8, 10, 15, 20, 25, 30 };
        }
    }
}
