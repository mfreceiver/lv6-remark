using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>显示当前颜色并打开取色器弹层。</summary>
    public partial class ColorPickerDropdown : UserControl
    {
        public static readonly StyledProperty<IBrush> SelectedColorProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, IBrush>(
                nameof(SelectedColor),
                defaultValue: new SolidColorBrush(Color.Parse(StrokeToolSettings.Red)));

        public static readonly StyledProperty<Color> SelectedColorValueProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, Color>(
                nameof(SelectedColorValue),
                defaultValue: Color.Parse(StrokeToolSettings.Red));

        public static readonly StyledProperty<HsvColor> SelectedHsvColorProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, HsvColor>(
                nameof(SelectedHsvColor));

        public static readonly StyledProperty<bool> ShowBorderHoleProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, bool>(
                nameof(ShowBorderHole));

        public static readonly StyledProperty<bool> ShowTextLabelProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, bool>(
                nameof(ShowTextLabel));

        public static readonly StyledProperty<IBrush> IconForegroundProperty =
            AvaloniaProperty.Register<ColorPickerDropdown, IBrush>(
                nameof(IconForeground),
                defaultValue: ThemeTokens.SwatchForeground(isLight: false));

        public IBrush SelectedColor
        {
            get => GetValue(SelectedColorProperty);
            set => SetValue(SelectedColorProperty, value);
        }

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

        public bool ShowBorderHole
        {
            get => GetValue(ShowBorderHoleProperty);
            set => SetValue(ShowBorderHoleProperty, value);
        }

        public bool ShowTextLabel
        {
            get => GetValue(ShowTextLabelProperty);
            set => SetValue(ShowTextLabelProperty, value);
        }

        public IBrush IconForeground
        {
            get => GetValue(IconForegroundProperty);
            set => SetValue(IconForegroundProperty, value);
        }

        public event EventHandler<IBrush>? ColorChanged;

        static ColorPickerDropdown()
        {
            // Sync SelectedColor -> SelectedColorValue
            SelectedColorProperty.Changed.AddClassHandler<ColorPickerDropdown>((s, e) =>
            {
                if (e.NewValue is SolidColorBrush brush)
                {
                    s.SelectedColorValue = brush.Color;
                }
            });

            // Sync SelectedColorValue -> SelectedColor
            SelectedColorValueProperty.Changed.AddClassHandler<ColorPickerDropdown>((s, e) =>
            {
                if (e.NewValue is Color color)
                {
                    var newBrush = new SolidColorBrush(color);
                    s.SelectedColor = newBrush;
                    s.UpdateIconForeground(color);
                    s.ColorChanged?.Invoke(s, newBrush);
                }
            });
        }

        public ColorPickerDropdown()
        {
            AvaloniaXamlLoader.Load(this);

            Loaded += (s, e) =>
            {
                UpdateIconForeground(SelectedColorValue);
            };
        }

        private void UpdateIconForeground(Color color)
        {
            IconForeground = ThemeTokens.SwatchForeground(IsLightColor(color));
        }

        public static bool IsLightColor(Color color)
        {
            // Low-alpha colors show the checkered background through, treat as light
            if (color.A < 128)
            {
                return true;
            }

            double luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
            return luminance > 128;
        }

        private void OnDropdownButtonClick(object? sender, RoutedEventArgs e)
        {
            var popup = this.FindControl<Popup>("ColorPopup");
            if (popup != null)
            {
                popup.IsOpen = !popup.IsOpen;
            }
        }

    }
}
