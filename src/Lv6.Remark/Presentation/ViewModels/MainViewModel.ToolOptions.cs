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

using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;
using StrokeToolSettings = Lv6.Remark.Presentation.Services.StrokeToolSettings;

namespace Lv6.Remark.Presentation.ViewModels
{
    public partial class MainViewModel : ViewModelBase
    {
        private static EditorTool? _sessionLastUsedAnnotationTool;
        private const string DefaultAnnotationFontFamily = AnnotationFontFamilies.SimHei;
        private static readonly IReadOnlyList<TextHorizontalAlignment> _availableTextHorizontalAlignments = BuildAvailableTextHorizontalAlignments();
        private static readonly IReadOnlyList<BorderStyle> _availableBorderStyles = BuildAvailableBorderStyles();
        private static readonly IReadOnlyList<ArrowStyle> _availableArrowStyles = BuildAvailableArrowStyles();
        private static readonly IReadOnlyList<StepType> _availableStepTypes = BuildAvailableStepTypes();

        public IReadOnlyList<string> AvailableFontFamilies => AnnotationFontFamilies.Choices;
        public IReadOnlyList<TextHorizontalAlignment> AvailableTextHorizontalAlignments => _availableTextHorizontalAlignments;
        public IReadOnlyList<BorderStyle> AvailableBorderStyles => _availableBorderStyles;
        public IReadOnlyList<ArrowStyle> AvailableArrowStyles => _availableArrowStyles;
        public IReadOnlyList<StepType> AvailableStepTypes => _availableStepTypes;

        private string _selectedColor = StrokeToolSettings.OpaqueRed;

        public string SelectedColor
        {
            get => _selectedColor;
            set
            {
                if (!Color.TryParse(value, out var color)) return;
                value = ImageEditorOptions.ColorToHex(color);
                if (_selectedColor == value) return;
                _selectedColor = value;
                OnSelectedColorChanged(value);
                OnPropertyChanged();
            }
        }

        // Add a brush version for the dropdown control
        public IBrush SelectedColorBrush
        {
            get => new SolidColorBrush(Color.Parse(SelectedColor));
            set
            {
                if (value is SolidColorBrush solidBrush)
                {
                    SelectedColor = $"#{solidBrush.Color.A:X2}{solidBrush.Color.R:X2}{solidBrush.Color.G:X2}{solidBrush.Color.B:X2}";
                }
            }
        }

        // Color value for Avalonia ColorPicker binding
        public Color SelectedColorValue
        {
            get => Color.Parse(SelectedColor);
            set => SelectedColor = $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}";
        }

        private void OnSelectedColorChanged(string value)
        {
            OnPropertyChanged(nameof(SelectedColorBrush));
            OnPropertyChanged(nameof(SelectedColorValue));
            if (!_isLoadingOptions) UpdateOptionsFromSelectedColor();
        }

        private void UpdateOptionsFromSelectedColor()
        {
            var color = SelectedColorValue;
            switch (EffectiveTool)
            {
                case EditorTool.SpeechBalloon: Options.SpeechBalloonBorderColor = color; break;
                case EditorTool.Text: Options.TextBorderColor = color; break;
                default:
                    if (ShapeStyle is { } style) style.BorderColorHex = SelectedColor;
                    break;
            }
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowStandaloneBorderColor))]
        private float _strokeWidth = 4;

        partial void OnStrokeWidthChanged(float value)
        {
            if (_isLoadingOptions || !float.IsFinite(value) || value is < 0 or > 200) return;
            int thickness = (int)MathF.Round(value, MidpointRounding.AwayFromZero);
            switch (EffectiveTool)
            {
                case EditorTool.SpeechBalloon: Options.SpeechBalloonThickness = thickness; break;
                case EditorTool.Text: Options.TextThickness = thickness; break;
                default:
                    if (ShapeStyle is { } style) style.Thickness = thickness;
                    break;
            }
        }

        [ObservableProperty]
        private int _cornerRadius = 4;

        partial void OnCornerRadiusChanged(int value)
        {
            if (_isLoadingOptions || value is < 0 or > 200) return;
            if (EffectiveTool == EditorTool.Rectangle && ShapeStyle is { } style)
                style.CornerRadius = value;
        }

        // Tool-specific options
        private string _fillColor = StrokeToolSettings.Transparent;

        public string FillColor
        {
            get => _fillColor;
            set
            {
                if (!Color.TryParse(value, out var color)) return;
                value = ImageEditorOptions.ColorToHex(color);
                if (_fillColor == value) return;
                _fillColor = value;
                OnFillColorChanged(value);
                OnPropertyChanged();
            }
        }

        // Add a brush version for the fill color dropdown control
        public IBrush FillColorBrush
        {
            get => new SolidColorBrush(Color.Parse(FillColor));
            set
            {
                if (value is SolidColorBrush solidBrush)
                {
                    FillColor = $"#{solidBrush.Color.A:X2}{solidBrush.Color.R:X2}{solidBrush.Color.G:X2}{solidBrush.Color.B:X2}";
                }
            }
        }

        // Color value for Avalonia ColorPicker binding
        public Color FillColorValue
        {
            get => Color.Parse(FillColor);
            set => FillColor = $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}";
        }

        private void OnFillColorChanged(string value)
        {
            OnPropertyChanged(nameof(FillColorBrush));
            OnPropertyChanged(nameof(FillColorValue));
            OnPropertyChanged(nameof(FillEnabled));
            if (!_isLoadingOptions) UpdateOptionsFromFillColor();
        }

        private void UpdateOptionsFromFillColor()
        {
            var color = FillColorValue;
            switch (EffectiveTool)
            {
                case EditorTool.Step: Options.StepFillColor = color; break;
                case EditorTool.SpeechBalloon: Options.SpeechBalloonFillColor = color; break;
                case EditorTool.Highlight: Options.HighlightFillColor = color; break;
                default:
                    if (ShowFillToggle && ShapeStyle is { } style)
                    {
                        style.FillColorHex = FillColor;
                        if (color.A > 0) style.LastFillColorHex = FillColor;
                    }
                    break;
            }
        }

        private string _textColor = StrokeToolSettings.OpaqueRed;

        public string TextColor
        {
            get => _textColor;
            set
            {
                if (!Color.TryParse(value, out var color)) return;
                value = ImageEditorOptions.ColorToHex(color);
                if (_textColor == value) return;
                _textColor = value;
                OnTextColorChanged(value);
                OnPropertyChanged();
            }
        }

        public IBrush TextColorBrush
        {
            get => new SolidColorBrush(Color.Parse(TextColor));
            set
            {
                if (value is SolidColorBrush solidBrush)
                {
                    TextColor = $"#{solidBrush.Color.A:X2}{solidBrush.Color.R:X2}{solidBrush.Color.G:X2}{solidBrush.Color.B:X2}";
                }
            }
        }

        public Color TextColorValue
        {
            get => Color.Parse(TextColor);
            set => TextColor = $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}";
        }

        private void OnTextColorChanged(string value)
        {
            OnPropertyChanged(nameof(TextColorBrush));
            OnPropertyChanged(nameof(TextColorValue));
            if (!_isLoadingOptions) UpdateOptionsFromTextColor();
        }

        private void UpdateOptionsFromTextColor()
        {
            switch (EffectiveTool)
            {
                case EditorTool.Text: Options.TextTextColor = TextColorValue; break;
                case EditorTool.SpeechBalloon: Options.SpeechBalloonTextColor = TextColorValue; break;
                case EditorTool.Step: Options.StepTextColor = TextColorValue; break;
            }
        }

        [ObservableProperty]
        private float _fontSize = 30;

        [ObservableProperty]
        private StepType _selectedStepType = StepType.Numeric;

        [ObservableProperty]
        private TextHorizontalAlignment _selectedTextHorizontalAlignment = TextHorizontalAlignment.Center;

        partial void OnSelectedStepTypeChanged(StepType value)
        {
            StepType normalizedStepType = NormalizeStepType(value);
            if (normalizedStepType != value)
            {
                SelectedStepType = normalizedStepType;
                return;
            }

            if (!_isLoadingOptions) Options.StepType = normalizedStepType;
        }

        partial void OnSelectedTextHorizontalAlignmentChanged(TextHorizontalAlignment value)
        {
            if (_isLoadingOptions || !Enum.IsDefined(value)) return;
            if (EffectiveTool == EditorTool.Text) Options.TextHorizontalAlignment = value;
            else if (EffectiveTool == EditorTool.SpeechBalloon) Options.SpeechBalloonTextHorizontalAlignment = value;
        }

        partial void OnFontSizeChanged(float value)
        {
            if (_isLoadingOptions || !float.IsFinite(value) || value is < 1 or > 500) return;
            switch (EffectiveTool)
            {
                case EditorTool.Text: Options.TextFontSize = value; break;
                case EditorTool.SpeechBalloon: Options.SpeechBalloonFontSize = value; break;
                case EditorTool.Step: Options.StepFontSize = value; break;
            }
        }

        [ObservableProperty]
        private string _selectedFontFamily = DefaultAnnotationFontFamily;

        [ObservableProperty]
        private BorderStyle _selectedBorderStyle = BorderStyle.Solid;

        [ObservableProperty]
        private ArrowStyle _selectedArrowStyle = ArrowStyle.Classic;

        partial void OnSelectedFontFamilyChanged(string value)
        {
            if (_isLoadingOptions || AnnotationFontFamilies.FindChoice(value) is not { } family) return;
            if (EffectiveTool == EditorTool.Text) Options.TextFontFamily = family;
            else if (EffectiveTool == EditorTool.SpeechBalloon) Options.SpeechBalloonFontFamily = family;
        }

        partial void OnSelectedBorderStyleChanged(BorderStyle value)
        {
            if (!_isLoadingOptions && Enum.IsDefined(value) && ShowBorderStyle && ShapeStyle is { } style)
                style.BorderStyle = value;
        }

        partial void OnSelectedArrowStyleChanged(ArrowStyle value)
        {
            if (!_isLoadingOptions && Enum.IsDefined(value) && ShowArrowStyle) Options.ArrowStyle = value;
        }

        private bool _isLoadingOptions;

        internal bool IsSynchronizingToolOptions => _isLoadingOptions;

        private EditorTool EffectiveTool => SelectedAnnotation?.ToolType ?? ActiveTool;

        private ShapeToolStyle? ShapeStyle => EffectiveTool is EditorTool.Rectangle or EditorTool.Ellipse or
            EditorTool.Line or EditorTool.Arrow or EditorTool.Freehand
            ? GetShapeStyle(EffectiveTool) : null;

        private ShapeToolStyle GetShapeStyle(EditorTool tool)
        {
            bool useDefaultFill = tool is EditorTool.Rectangle or EditorTool.Ellipse &&
                !Options.ShapeStyles.ContainsKey(tool) && Options.FillColor.A == 0;
            var style = Options.GetShapeStyle(tool);
            if (useDefaultFill)
                style.LastFillColorHex = StrokeToolSettings.SoftRed;
            return style;
        }

        private ShadowToolStyle? ShadowStyle => ShowShadow ? Options.GetShadowStyle(EffectiveTool) : null;

        internal void SyncToolOptions(Action update)
        {
            bool wasLoading = _isLoadingOptions;
            _isLoadingOptions = true;
            try
            {
                update();
                switch (SelectedAnnotation)
                {
                    case TextAnnotation text:
                        TextBackgroundColor = Color.Parse(text.BackgroundColor);
                        TextBackgroundPadding = text.BackgroundPadding;
                        TextBackgroundBorder = text.BackgroundBorder;
                        TextBackgroundBorderWidth = text.BackgroundBorderWidth;
                        break;
                    case NumberAnnotation number:
                        SelectedStepType = number.StepType;
                        break;
                    case BlurAnnotation blur:
                        CurrentEffectMode = EffectMode.GaussianBlur;
                        EffectStrength = blur.Amount;
                        break;
                    case PixelateAnnotation mosaic:
                        CurrentEffectMode = EffectMode.Pixelate;
                        EffectStrength = mosaic.Amount;
                        break;
                    case AverageAnnotation:
                        CurrentEffectMode = EffectMode.Average;
                        break;
                    case MagnifyAnnotation magnify:
                        MagnifyAmount = magnify.Amount;
                        MagnifyShapeIndex = magnify.IsEllipse ? 1 : 0;
                        break;
                    case null:
                        LoadOptionsForTool(ActiveTool);
                        break;
                }
            }
            finally
            {
                _isLoadingOptions = wasLoading;
            }
        }

        private EffectMode _currentEffectMode;

        public EffectMode CurrentEffectMode
        {
            get => _currentEffectMode;
            set
            {
                if (!Enum.IsDefined(value) || _currentEffectMode == value) return;
                _currentEffectMode = value;
                bool wasLoading = _isLoadingOptions;
                if (!wasLoading)
                    Options.BlurEffectMode = value;

                _isLoadingOptions = true;
                try
                {
                    OnPropertyChanged(nameof(EffectStrengthMaximum));
                    if (!wasLoading && SelectedAnnotation is not (BlurAnnotation or PixelateAnnotation or AverageAnnotation))
                        EffectStrength = GetConfiguredEffectAmount(value);
                }
                finally
                {
                    _isLoadingOptions = wasLoading;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(EffectModeIndex));
                OnPropertyChanged(nameof(EffectStrengthLabel));
                OnPropertyChanged(nameof(ShowEffectStrength));
            }
        }

        public int EffectModeIndex
        {
            get => (int)CurrentEffectMode;
            set { if (value >= 0) CurrentEffectMode = (EffectMode)value; }
        }

        internal float GetConfiguredEffectAmount(EffectMode mode)
        {
            var amount = mode == EffectMode.Pixelate ? Options.PixelateStrength : Options.BlurStrength;
            var tool = mode == EffectMode.Pixelate ? EditorTool.Pixelate : EditorTool.Blur;
            return float.IsFinite(amount)
                ? Math.Clamp(MathF.Round(amount, MidpointRounding.AwayFromZero), MinEffectStrength, GetMaxEffectStrength(tool))
                : 10;
        }

        private float _magnifyAmount = MagnifyAnnotation.DefaultAmount;
        private int _magnifyShapeIndex;

        /// <summary>当前放大镜或下一次新建的放大倍率。</summary>
        public float MagnifyAmount
        {
            get => _magnifyAmount;
            set
            {
                if (!float.IsFinite(value)) return;

                float amount = _isLoadingOptions ? value : NormalizeMagnifyAmount(value);
                if (SetProperty(ref _magnifyAmount, amount))
                {
                    if (!_isLoadingOptions && ShowMagnify)
                        Options.MagnifyAmount = amount;
                }
                else if (amount != value)
                {
                    OnPropertyChanged();
                }
            }
        }

        private static float NormalizeMagnifyAmount(float amount) =>
            Math.Clamp(MathF.Round(amount / MagnifyAnnotation.AmountStep, MidpointRounding.AwayFromZero) *
                MagnifyAnnotation.AmountStep, MagnifyAnnotation.MinAmount, MagnifyAnnotation.MaxAmount);

        /// <summary>矩形区域为 0，椭圆区域为 1。</summary>
        public int MagnifyShapeIndex
        {
            get => _magnifyShapeIndex;
            set
            {
                if (value is not (0 or 1)) return;
                if (SetProperty(ref _magnifyShapeIndex, value) && !_isLoadingOptions && ShowMagnify)
                    Options.MagnifyEllipse = value == 1;
            }
        }

        public string EffectStrengthLabel => CurrentEffectMode == EffectMode.Pixelate
            ? Strings.PropertyPanel_BlockSizeLabel
            : Strings.PropertyPanel_BlurStrengthLabel;
        public string StrokeWidthLabel => EffectiveTool switch
        {
            EditorTool.Line or EditorTool.Arrow or EditorTool.Freehand => Strings.PropertyPanel_LineWidthLabel,
            EditorTool.Text => Strings.PropertyPanel_GlyphStrokeWidthLabel,
            EditorTool.SpeechBalloon => Strings.PropertyPanel_Border,
            _ => Strings.PropertyPanel_TextBackgroundBorderWidth
        };
        public string StrokeColorLabel => EffectiveTool switch
        {
            EditorTool.Text => Strings.PropertyPanel_TextBorderStrokeColorLabel,
            EditorTool.Line or EditorTool.Arrow or EditorTool.Freehand => Strings.PropertyPanel_LineColorLabel,
            _ => Strings.PropertyPanel_BorderColorLabel
        };
        public string FillColorLabel => EffectiveTool == EditorTool.Highlight
            ? Strings.PropertyPanel_HighlightColorLabel
            : Strings.PropertyPanel_FillColorLabel;
        public bool ShowTextBackground => EffectiveTool == EditorTool.Text;
        public bool ShowEmptyProperties => EffectiveTool == EditorTool.Select && SelectedAnnotationCount == 0;

        [ObservableProperty]
        private Color _textBackgroundColor = Color.Parse(StrokeToolSettings.White);

        private Color _lastTextBackgroundColor = Color.Parse(StrokeToolSettings.White);

        /// <summary>文字底色是否可见。</summary>
        public bool TextBackgroundEnabled
        {
            get => TextBackgroundColor.A > 0;
            set
            {
                if (value != TextBackgroundEnabled)
                    TextBackgroundColor = value ? _lastTextBackgroundColor : Color.Parse(StrokeToolSettings.Transparent);
            }
        }

        partial void OnTextBackgroundColorChanged(Color value)
        {
            if (value.A > 0)
                _lastTextBackgroundColor = value;
            if (!_isLoadingOptions)
                Options.TextBackgroundColorHex = ImageEditorOptions.ColorToHex(value);
            OnPropertyChanged(nameof(TextBackgroundEnabled));
        }

        [ObservableProperty]
        private double _textBackgroundPadding = 8;

        partial void OnTextBackgroundPaddingChanged(double value)
        {
            if (!_isLoadingOptions && double.IsFinite(value) && value is >= 0 and <= 200)
                Options.TextBackgroundPadding = (float)value;
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowStandaloneBorderColor))]
        private bool _textBackgroundBorder = true;

        partial void OnTextBackgroundBorderChanged(bool value)
        {
            if (!_isLoadingOptions) Options.TextBackgroundBorder = value;
        }

        [ObservableProperty]
        private double _textBackgroundBorderWidth = 2;

        partial void OnTextBackgroundBorderWidthChanged(double value)
        {
            if (!_isLoadingOptions && double.IsFinite(value) && value is >= 0 and <= 200)
                Options.TextBackgroundBorderWidth = (float)value;
        }

        [ObservableProperty]
        private float _effectStrength = 10;

        private const float MinEffectStrength = 1;
        private const float MaxPixelateStrength = 200;

        public static float GetMaxEffectStrength(EditorTool tool) => tool switch
        {
            EditorTool.Blur => BlurAnnotation.MaxAmount,
            EditorTool.Pixelate => MaxPixelateStrength,
            _ => 30
        };

        public float EffectStrengthMaximum => GetMaxEffectStrength(CurrentEffectMode == EffectMode.Pixelate
            ? EditorTool.Pixelate : EditorTool.Blur);

        partial void OnEffectStrengthChanged(float value)
        {
            if (_isLoadingOptions || CurrentEffectMode == EffectMode.Average || !float.IsFinite(value) || value < MinEffectStrength || value > EffectStrengthMaximum) return;
            if (CurrentEffectMode == EffectMode.Pixelate) Options.PixelateStrength = value;
            else Options.BlurStrength = value;
        }

        [ObservableProperty]
        private bool _shadowEnabled = true;

        partial void OnShadowEnabledChanged(bool value)
        {
            if (_isLoadingOptions) return;
            if (ShadowStyle is { } style) style.Enabled = value;
        }

        [ObservableProperty]
        private string _shadowColor = Annotation.DefaultShadowColorHex;

        public IBrush ShadowColorBrush
        {
            get => new SolidColorBrush(Color.Parse(ShadowColor));
            set
            {
                if (value is SolidColorBrush solidBrush)
                {
                    ShadowColor = $"#{solidBrush.Color.A:X2}{solidBrush.Color.R:X2}{solidBrush.Color.G:X2}{solidBrush.Color.B:X2}";
                }
            }
        }

        public Color ShadowColorValue
        {
            get => Color.Parse(ShadowColor);
            set => ShadowColor = $"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}";
        }

        partial void OnShadowColorChanged(string value)
        {
            OnPropertyChanged(nameof(ShadowColorBrush));
            OnPropertyChanged(nameof(ShadowColorValue));

            if (!_isLoadingOptions && Color.TryParse(value, out _) && ShadowStyle is { } style)
                style.ColorHex = value;
        }

        [ObservableProperty]
        private double _shadowBlurRadius = Annotation.DefaultShadowBlurRadius;

        partial void OnShadowBlurRadiusChanged(double value)
        {
            if (_isLoadingOptions) return;
            double clamped = Math.Max(0, value);
            if (Math.Abs(clamped - value) > double.Epsilon)
            {
                ShadowBlurRadius = clamped;
                return;
            }

            if (double.IsFinite(clamped) && ShadowStyle is { } style) style.BlurRadius = clamped;
        }

        [ObservableProperty]
        private double _shadowOpacity = Annotation.DefaultShadowOpacity;

        partial void OnShadowOpacityChanged(double value)
        {
            if (_isLoadingOptions) return;
            double clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(clamped - value) > double.Epsilon)
            {
                ShadowOpacity = clamped;
                return;
            }

            if (double.IsFinite(clamped) && ShadowStyle is { } style) style.Opacity = clamped;
        }

        [ObservableProperty]
        private double _shadowOffsetX = Annotation.DefaultShadowOffsetX;

        partial void OnShadowOffsetXChanged(double value)
        {
            if (_isLoadingOptions) return;
            if (double.IsFinite(value) && ShadowStyle is { } style) style.OffsetX = value;
        }

        [ObservableProperty]
        private double _shadowOffsetY = Annotation.DefaultShadowOffsetY;

        partial void OnShadowOffsetYChanged(double value)
        {
            if (_isLoadingOptions) return;
            if (double.IsFinite(value) && ShadowStyle is { } style) style.OffsetY = value;
        }

        [ObservableProperty]
        private bool _speechBalloonTail = true;

        partial void OnSpeechBalloonTailChanged(bool value)
        {
            if (!_isLoadingOptions && EffectiveTool == EditorTool.Step)
                Options.StepTail = value;
        }

        [ObservableProperty]
        private bool _textBold = true;

        partial void OnTextBoldChanged(bool value)
        {
            if (_isLoadingOptions) return;
            switch (EffectiveTool)
            {
                case EditorTool.Text: Options.TextBold = value; break;
                case EditorTool.SpeechBalloon: Options.SpeechBalloonTextBold = value; break;
            }
        }

        [ObservableProperty]
        private bool _textItalic;

        public bool ShowBorderColor => EffectiveTool is EditorTool.Rectangle or EditorTool.Ellipse
            or EditorTool.Line or EditorTool.Arrow or EditorTool.Freehand or EditorTool.Text or EditorTool.SpeechBalloon or EditorTool.Step;

        /// <summary>是否使用独立的颜色行，包括只有字形描边的文字。</summary>
        public bool ShowStandaloneBorderColor => ShowBorderColor &&
            (!ShowTextBackground || !TextBackgroundBorder && StrokeWidth > 0);

        public bool ShowFillToggle => EffectiveTool is EditorTool.Rectangle or EditorTool.Ellipse;

        public bool ShowFillColor => ShowFillToggle || EffectiveTool is EditorTool.SpeechBalloon or EditorTool.Step or EditorTool.Highlight;

        public bool FillEnabled
        {
            get => FillColorValue.A > 0;
            set
            {
                if (!ShowFillToggle || FillEnabled == value || ShapeStyle is not { } style)
                    return;

                if (value)
                    FillColor = Color.TryParse(style.LastFillColorHex, out var previous) && previous.A > 0
                        ? style.LastFillColorHex : StrokeToolSettings.SoftRed;
                else
                {
                    style.LastFillColorHex = FillColor;
                    FillColor = StrokeToolSettings.Transparent;
                }
            }
        }

        public bool ShowTextColor => EffectiveTool is EditorTool.Text or EditorTool.SpeechBalloon or EditorTool.Step;
        public bool ShowThickness => ShowBorderColor && !ShowTextBackground;
        public bool ShowFontSize => ShowTextColor;
        public bool ShowStepStartNumber => EffectiveTool == EditorTool.Step;
        public bool ShowStepType => EffectiveTool == EditorTool.Step;
        public bool ShowTextHorizontalAlignment => ShowFontFamily;
        public bool ShowFontFamily => EffectiveTool is EditorTool.Text or EditorTool.SpeechBalloon;
        internal static string NumberFontFamilyDisplayName => Strings.PropertyPanel_FontSimHei;
        public bool ShowBorderStyle => EffectiveTool is EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Line or EditorTool.Freehand;
        public bool ShowArrowStyle => EffectiveTool == EditorTool.Arrow;
        public bool ShowCornerRadius => EffectiveTool == EditorTool.Rectangle;
        public bool ShowStrength => EffectiveTool is EditorTool.Blur or EditorTool.Pixelate or EditorTool.Average;
        public bool ShowEffectStrength => CurrentEffectMode != EffectMode.Average;

        /// <summary>是否应显示放大镜专用属性。</summary>
        public bool ShowMagnify => EffectiveTool == EditorTool.Magnify;
        public bool ShowShadow => ShowBorderColor;
        public bool ShowSpeechBalloonTail => false;
        public bool ShowTextStyle => ShowTextColor;
        public string ActiveToolIcon
        {
            get
            {
                var tool = ActiveTool;
                if (tool == EditorTool.Select && _selectedAnnotation != null)
                {
                    tool = _selectedAnnotation.ToolType;
                }

                return EditorIcons.ForTool(tool);
            }
        }

        /// <summary>
        /// Returns the display name of the active tool (or selected shape's tool in Select mode).
        /// </summary>
        public string ActiveToolName
        {
            get
            {
                var tool = ActiveTool;
                if (tool == EditorTool.Select && _selectedAnnotation != null)
                {
                    tool = _selectedAnnotation.ToolType;
                }

                return tool switch
                {
                    EditorTool.Select => Strings.ToolbarCustomizationItemViewModel_Select,
                    EditorTool.Rectangle => Strings.ToolbarCustomizationItemViewModel_Rectangle,
                    EditorTool.Ellipse => Strings.ToolbarCustomizationItemViewModel_Ellipse,
                    EditorTool.Line => Strings.ToolbarCustomizationItemViewModel_Line,
                    EditorTool.Arrow => Strings.ToolbarCustomizationItemViewModel_Arrow,
                    EditorTool.Freehand => Strings.ToolbarCustomizationItemViewModel_Freehand,
                    EditorTool.Text => Strings.ToolbarCustomizationItemViewModel_Text,
                    EditorTool.SpeechBalloon => Strings.ToolbarCustomizationItemViewModel_SpeechBalloon,
                    EditorTool.Step => Strings.ToolbarCustomizationItemViewModel_Step,
                    EditorTool.Blur => Strings.ToolbarCustomizationItemViewModel_Blur,
                    EditorTool.Magnify => Strings.ToolbarCustomizationItemViewModel_Magnify,
                    EditorTool.Pixelate => Strings.ToolbarCustomizationItemViewModel_Pixelate,
                    EditorTool.Average => Strings.PropertyPanel_Average,
                    EditorTool.Highlight => Strings.ToolbarCustomizationItemViewModel_Highlight,
                    _ => Strings.ToolbarCustomizationItemViewModel_Select
                };
            }
        }

        // Track selected annotation for Select tool visibility logic
        private int _selectedAnnotationCount;

        internal int SelectedAnnotationCount
        {
            get => _selectedAnnotationCount;
            set
            {
                if (SetProperty(ref _selectedAnnotationCount, value))
                {
                    OnPropertyChanged(nameof(ShowEmptyProperties));
                    DeleteSelectedCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private Annotation? _selectedAnnotation;
        public Annotation? SelectedAnnotation
        {
            get => _selectedAnnotation;
            set
            {
                if (SetProperty(ref _selectedAnnotation, value))
                {
                    UpdateToolOptionsVisibility();
                    OnPropertyChanged(nameof(SelectedNumber));
                    OnPropertyChanged(nameof(HasSelectedNumber));
                }
            }
        }

        /// <summary>当前所选标注是否为编号。</summary>
        public bool HasSelectedNumber => SelectedAnnotation is NumberAnnotation;

        /// <summary>所选标注的编号。与其他标注冲突时交换编号。</summary>
        public int SelectedNumber
        {
            get => (SelectedAnnotation as NumberAnnotation)?.Number ?? 1;
            set
            {
                if (CanEditDocument && SelectedAnnotation is NumberAnnotation annotation &&
                    _editorCore?.ChangeNumber(annotation, value) == true)
                    OnPropertyChanged();
            }
        }

        [ObservableProperty]
        private string? _nextNumberConflict;

        partial void OnNumberCounterChanged(int value) => NextNumberConflict = null;

        internal void SetNextNumber(int value)
        {
            if (!CanEditDocument || _editorCore is not { } editor)
                return;

            int requested = Math.Clamp(value, 1, int.MaxValue - 1);
            if (requested != editor.NumberCounter)
                NumberCounter = editor.SetNextNumber(requested);
            NextNumberConflict = requested == NumberCounter ? null
                : string.Format(Strings.PropertyPanel_NextNumberConflict, requested, NumberCounter);
        }

        private void UpdateToolOptionsVisibility()
        {
            OnPropertyChanged(nameof(ShowTextBackground));
            OnPropertyChanged(nameof(ShowEmptyProperties));
            OnPropertyChanged(nameof(StrokeWidthLabel));
            OnPropertyChanged(nameof(StrokeColorLabel));
            OnPropertyChanged(nameof(FillColorLabel));
            OnPropertyChanged(nameof(ShowBorderColor));
            OnPropertyChanged(nameof(ShowStandaloneBorderColor));
            OnPropertyChanged(nameof(ShowFillColor));
            OnPropertyChanged(nameof(ShowFillToggle));
            OnPropertyChanged(nameof(FillEnabled));
            OnPropertyChanged(nameof(ShowTextColor));
            OnPropertyChanged(nameof(ShowThickness));
            OnPropertyChanged(nameof(ShowFontSize));
            OnPropertyChanged(nameof(ShowStepStartNumber));
            OnPropertyChanged(nameof(ShowStepType));
            OnPropertyChanged(nameof(ShowTextHorizontalAlignment));
            OnPropertyChanged(nameof(ShowFontFamily));
            OnPropertyChanged(nameof(ShowBorderStyle));
            OnPropertyChanged(nameof(ShowArrowStyle));
            OnPropertyChanged(nameof(ShowCornerRadius));
            OnPropertyChanged(nameof(ShowStrength));
            OnPropertyChanged(nameof(ShowMagnify));
            OnPropertyChanged(nameof(ShowTextStyle));
            OnPropertyChanged(nameof(ShowShadow));
            OnPropertyChanged(nameof(ActiveToolIcon));
            OnPropertyChanged(nameof(ActiveToolName));
            OnPropertyChanged(nameof(EffectStrengthMaximum));
            OnPropertyChanged(nameof(ShowToolOptionsSeparator));
        }

        public bool ShowToolOptionsSeparator => ShowBorderColor || ShowFillColor || ShowTextColor || ShowThickness || ShowFontSize || ShowStepStartNumber || ShowStepType || ShowTextHorizontalAlignment || ShowFontFamily || ShowBorderStyle || ShowArrowStyle || ShowCornerRadius || ShowStrength || ShowMagnify || ShowTextStyle || ShowShadow;

        [ObservableProperty]
        private EditorTool _activeTool = EditorTool.Rectangle;

        partial void OnActiveToolChanged(EditorTool value)
        {
            NextNumberConflict = null;
            RememberAnnotationToolIfEligible(value);
            UpdateToolbarActiveStates();

            _isLoadingOptions = true;
            try
            {
                // Update the maximum FIRST so the UI control (slider/numeric)
                // accepts the new tool's value range before we set the value.
                OnPropertyChanged(nameof(EffectStrengthMaximum));

                LoadOptionsForTool(value);
                UpdateToolOptionsVisibility();
            }
            finally
            {
                _isLoadingOptions = false;
            }
        }

        private static bool IsRememberableAnnotationTool(EditorTool tool) => tool is
            EditorTool.Rectangle or
            EditorTool.Ellipse or
            EditorTool.Line or
            EditorTool.Arrow or
            EditorTool.Freehand or
            EditorTool.Text or
            EditorTool.SpeechBalloon or
            EditorTool.Step or
            EditorTool.Highlight or
            EditorTool.Blur or
            EditorTool.Pixelate or
            EditorTool.Average or
            EditorTool.Magnify;

        private static EditorTool SanitizeRememberedAnnotationTool(EditorTool tool)
        {
            if (tool is EditorTool.Pixelate or EditorTool.Average) return EditorTool.Blur;
            return IsRememberableAnnotationTool(tool) ? tool : EditorTool.Rectangle;
        }

        private EditorTool GetInitialAnnotationTool()
        {
            EditorTool rememberedTool = Options.LastUsedAnnotationTool;

            if (rememberedTool == EditorTool.Pixelate)
                Options.BlurEffectMode = EffectMode.Pixelate;
            else if (rememberedTool == EditorTool.Average)
                Options.BlurEffectMode = EffectMode.Average;

            if (!IsRememberableAnnotationTool(rememberedTool) && _sessionLastUsedAnnotationTool.HasValue)
            {
                rememberedTool = _sessionLastUsedAnnotationTool.Value;
            }

            return SanitizeRememberedAnnotationTool(rememberedTool);
        }

        private void RememberAnnotationToolIfEligible(EditorTool tool)
        {
            if (!IsRememberableAnnotationTool(tool))
            {
                return;
            }

            Options.LastUsedAnnotationTool = SanitizeRememberedAnnotationTool(tool);
            _sessionLastUsedAnnotationTool = Options.LastUsedAnnotationTool;
        }

        private void LoadOptionsForTool(EditorTool tool)
        {
            if (tool == EditorTool.Select) return;

            var shadow = Options.GetShadowStyle(tool);
            ShadowEnabled = shadow.Enabled;
            ShadowColor = shadow.ColorHex;
            ShadowBlurRadius = shadow.BlurRadius;
            ShadowOpacity = shadow.Opacity;
            ShadowOffsetX = shadow.OffsetX;
            ShadowOffsetY = shadow.OffsetY;

            switch (tool)
            {
                case EditorTool.Rectangle:
                case EditorTool.Ellipse:
                case EditorTool.Line:
                case EditorTool.Freehand:
                case EditorTool.Arrow:
                    var shape = GetShapeStyle(tool);
                    SelectedColor = shape.BorderColorHex;
                    FillColor = shape.FillColorHex;
                    StrokeWidth = shape.Thickness;
                    CornerRadius = shape.CornerRadius;
                    SelectedBorderStyle = NormalizeBorderStyle(shape.BorderStyle);
                    SelectedArrowStyle = NormalizeArrowStyle(Options.ArrowStyle);
                    break;
                case EditorTool.Text:
                    SelectedColorValue = Options.TextBorderColor;
                    TextColorValue = Options.TextTextColor;
                    StrokeWidth = Options.TextThickness;
                    FontSize = Options.TextFontSize;
                    SelectedFontFamily = NormalizeFontFamily(Options.TextFontFamily);
                    SelectedTextHorizontalAlignment = NormalizeTextHorizontalAlignment(Options.TextHorizontalAlignment);
                    TextBold = Options.TextBold;
                    TextItalic = false;
                    TextBackgroundColor = Color.TryParse(Options.TextBackgroundColorHex, out var bg) ? bg : Color.Parse(StrokeToolSettings.White);
                    TextBackgroundPadding = Options.TextBackgroundPadding;
                    TextBackgroundBorder = Options.TextBackgroundBorder;
                    TextBackgroundBorderWidth = Options.TextBackgroundBorderWidth;
                    break;
                case EditorTool.SpeechBalloon:
                    SelectedColorValue = Options.SpeechBalloonBorderColor;
                    FillColorValue = Options.SpeechBalloonFillColor;
                    TextColorValue = Options.SpeechBalloonTextColor;
                    StrokeWidth = Options.SpeechBalloonThickness;
                    CornerRadius = SpeechBalloonAnnotation.DefaultCornerRadius;
                    SpeechBalloonTail = true;
                    FontSize = Options.SpeechBalloonFontSize;
                    SelectedFontFamily = NormalizeFontFamily(Options.SpeechBalloonFontFamily);
                    SelectedTextHorizontalAlignment = NormalizeTextHorizontalAlignment(Options.SpeechBalloonTextHorizontalAlignment);
                    TextBold = Options.SpeechBalloonTextBold;
                    TextItalic = false;
                    break;
                case EditorTool.Step:
                    SelectedColor = StrokeToolSettings.Transparent;
                    FillColorValue = Options.StepFillColor;
                    TextColorValue = Options.StepTextColor;
                    StrokeWidth = Options.StepThickness;
                    SpeechBalloonTail = Options.StepTail;
                    FontSize = Options.StepFontSize;
                    SelectedStepType = NormalizeStepType(Options.StepType);
                    TextBold = true;
                    TextItalic = false;
                    break;
                case EditorTool.Highlight:
                    FillColorValue = Options.HighlightFillColor;
                    break;
                case EditorTool.Magnify:
                    MagnifyAmount = float.IsFinite(Options.MagnifyAmount)
                        ? NormalizeMagnifyAmount(Options.MagnifyAmount) : MagnifyAnnotation.DefaultAmount;
                    MagnifyShapeIndex = Options.MagnifyEllipse ? 1 : 0;
                    break;
                case EditorTool.Blur:
                case EditorTool.Pixelate:
                case EditorTool.Average:
                    CurrentEffectMode = tool switch { EditorTool.Pixelate => EffectMode.Pixelate, EditorTool.Average => EffectMode.Average, _ => Options.BlurEffectMode };
                    EffectStrength = GetConfiguredEffectAmount(CurrentEffectMode);
                    break;
            }
        }

        private static IReadOnlyList<ArrowStyle> BuildAvailableArrowStyles()
        {
            return new[]
            {
                ArrowStyle.Classic,
                ArrowStyle.Modern,
                ArrowStyle.Double,
                ArrowStyle.Basic,
                ArrowStyle.Line
            };
        }

        private static IReadOnlyList<BorderStyle> BuildAvailableBorderStyles()
        {
            return new[]
            {
                BorderStyle.Solid,
                BorderStyle.Dash,
                BorderStyle.Dot,
                BorderStyle.DashDot,
                BorderStyle.DashDotDot
            };
        }

        private static IReadOnlyList<TextHorizontalAlignment> BuildAvailableTextHorizontalAlignments()
        {
            return new[]
            {
                TextHorizontalAlignment.Left,
                TextHorizontalAlignment.Center,
                TextHorizontalAlignment.Right
            };
        }

        private static IReadOnlyList<StepType> BuildAvailableStepTypes()
        {
            return new[]
            {
                StepType.Numeric,
                StepType.UppercaseLetter,
                StepType.LowercaseLetter,
                StepType.UppercaseRoman,
                StepType.LowercaseRoman
            };
        }

        private static string NormalizeFontFamily(string? fontFamily)
        {
            return AnnotationFontFamilies.FindChoice(fontFamily) ?? DefaultAnnotationFontFamily;
        }

        private static ArrowStyle NormalizeArrowStyle(ArrowStyle arrowStyle)
        {
            return Enum.IsDefined(arrowStyle) ? arrowStyle : ArrowStyle.Classic;
        }

        private static BorderStyle NormalizeBorderStyle(BorderStyle borderStyle)
        {
            return Enum.IsDefined(borderStyle) ? borderStyle : BorderStyle.Solid;
        }

        private static TextHorizontalAlignment NormalizeTextHorizontalAlignment(TextHorizontalAlignment alignment)
        {
            return Enum.IsDefined(alignment) ? alignment : TextHorizontalAlignment.Center;
        }

        private static StepType NormalizeStepType(StepType stepType)
        {
            return Enum.IsDefined(stepType) ? stepType : StepType.Numeric;
        }

    }
}
