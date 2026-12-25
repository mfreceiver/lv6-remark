using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>显示线宽预览并提供常用线宽档位。</summary>
    public partial class WidthPickerDropdown : UserControl
    {
        public static readonly StyledProperty<double> SelectedWidthProperty =
            AvaloniaProperty.Register<WidthPickerDropdown, double>(
                nameof(SelectedWidth),
                defaultValue: 4);

        public static readonly DirectProperty<WidthPickerDropdown, bool> HasPositiveWidthProperty =
            AvaloniaProperty.RegisterDirect<WidthPickerDropdown, bool>(nameof(HasPositiveWidth), picker => picker.HasPositiveWidth);

        public static readonly StyledProperty<IEnumerable<int>> WidthOptionsProperty =
            AvaloniaProperty.Register<WidthPickerDropdown, IEnumerable<int>>(
                nameof(WidthOptions),
                defaultValue: GetDefaultWidthOptions());

        public double SelectedWidth
        {
            get => GetValue(SelectedWidthProperty);
            set => SetValue(SelectedWidthProperty, value);
        }

        public bool HasPositiveWidth => double.IsFinite(SelectedWidth) && SelectedWidth > 0;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == SelectedWidthProperty && change.OldValue is double oldWidth)
                RaisePropertyChanged(HasPositiveWidthProperty, double.IsFinite(oldWidth) && oldWidth > 0, HasPositiveWidth);
        }

        public IEnumerable<int> WidthOptions
        {
            get => GetValue(WidthOptionsProperty);
            set => SetValue(WidthOptionsProperty, value);
        }

        public event EventHandler<int>? WidthChanged;

        public WidthPickerDropdown()
        {
            AvaloniaXamlLoader.Load(this);

            var popup = this.FindControl<Popup>("WidthPopup");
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
            var popup = this.FindControl<Popup>("WidthPopup");
            if (popup?.Child is Border border && border.Child is ItemsControl itemsControl)
            {
                foreach (var item in itemsControl.GetRealizedContainers())
                {
                    if (item is ContentPresenter presenter && presenter.Child is Button button)
                    {
                        button.Classes.Set("selected", button.CommandParameter is int width && width == SelectedWidth);
                    }
                }
            }
        }

        private void OnDropdownButtonClick(object? sender, RoutedEventArgs e)
        {
            var popup = this.FindControl<Popup>("WidthPopup");
            if (popup != null)
            {
                popup.IsOpen = !popup.IsOpen;
            }
        }

        private void OnWidthSelected(object? sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.CommandParameter is int selectedWidth)
            {
                SetCurrentValue(SelectedWidthProperty, selectedWidth);
                WidthChanged?.Invoke(this, selectedWidth);

                // Update selection before closing
                UpdateSelectedItems();

                // Close the popup
                var popup = this.FindControl<Popup>("WidthPopup");
                if (popup != null)
                {
                    popup.IsOpen = false;
                }
            }
        }

        private static IEnumerable<int> GetDefaultWidthOptions()
        {
            return new List<int> { 1, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20 };
        }
    }
}
