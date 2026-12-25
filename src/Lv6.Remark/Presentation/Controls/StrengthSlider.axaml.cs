using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;

namespace Lv6.Remark.Presentation.Controls
{
    public partial class StrengthSlider : UserControl
    {
        public static readonly StyledProperty<float> SelectedStrengthProperty =
            AvaloniaProperty.Register<StrengthSlider, float>(
                nameof(SelectedStrength),
                defaultValue: 10);

        public static readonly StyledProperty<float> MinimumProperty =
            AvaloniaProperty.Register<StrengthSlider, float>(
                nameof(Minimum),
                defaultValue: 1);

        public static readonly StyledProperty<float> MaximumProperty =
            AvaloniaProperty.Register<StrengthSlider, float>(
                nameof(Maximum),
                defaultValue: 30);

        public float SelectedStrength
        {
            get => GetValue(SelectedStrengthProperty);
            set => SetValue(SelectedStrengthProperty, value);
        }

        public float Minimum
        {
            get => GetValue(MinimumProperty);
            set => SetValue(MinimumProperty, value);
        }

        public float Maximum
        {
            get => GetValue(MaximumProperty);
            set => SetValue(MaximumProperty, value);
        }

        public event EventHandler<float>? StrengthChanged;

        internal Slider Slider { get; }

        private bool _updatingSlider;

        public StrengthSlider()
        {
            AvaloniaXamlLoader.Load(this);
            Slider = this.FindControl<Slider>("StrengthSliderControl")!;
            Slider.ValueChanged += OnSliderValueChanged;
            UpdateSlider();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == SelectedStrengthProperty || change.Property == MinimumProperty ||
                change.Property == MaximumProperty)
            {
                UpdateSlider();
            }

            if (change.Property == SelectedStrengthProperty)
                StrengthChanged?.Invoke(this, SelectedStrength);
        }

        private void UpdateSlider()
        {
            if (Slider is not { } slider)
                return;

            // A saved strength can exceed the editing range. Fit it without publishing a slider edit.
            _updatingSlider = true;
            try
            {
                slider.Minimum = Minimum;
                slider.Maximum = Math.Max(Maximum, SelectedStrength);
                slider.Value = SelectedStrength;
            }
            finally
            {
                _updatingSlider = false;
            }
        }

        private void OnSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_updatingSlider)
                SetCurrentValue(SelectedStrengthProperty, (float)Math.Clamp(e.NewValue, Minimum, Maximum));
        }
    }
}
