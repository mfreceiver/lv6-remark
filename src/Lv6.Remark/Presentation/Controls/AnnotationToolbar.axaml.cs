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
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Core.Abstractions;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using System.ComponentModel;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>编辑工具栏与标注属性区。</summary>
public partial class AnnotationToolbar : UserControl
{
    public static readonly StyledProperty<bool> ShowEditingActionsProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(ShowEditingActions), true);

    /// <summary>顶栏是否显示保存和另存为。</summary>
    public static readonly StyledProperty<bool> ShowDocumentActionsProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(ShowDocumentActions), true);

    public static readonly StyledProperty<bool> ShowToolOptionsPanelProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(ShowToolOptionsPanel), true);

    /// <summary>属性面板是否收起为窄栏。</summary>
    public static readonly StyledProperty<bool> PropertyPanelCollapsedProperty =
        AvaloniaProperty.Register<AnnotationToolbar, bool>(nameof(PropertyPanelCollapsed));

    public static readonly StyledProperty<Thickness> MainToolbarBorderThicknessProperty =
        AvaloniaProperty.Register<AnnotationToolbar, Thickness>(nameof(MainToolbarBorderThickness), new Thickness(1));

    public static readonly StyledProperty<CornerRadius> MainToolbarCornerRadiusProperty =
        AvaloniaProperty.Register<AnnotationToolbar, CornerRadius>(nameof(MainToolbarCornerRadius), new CornerRadius(0, 0, 4, 4));

    /// <summary>顶栏右侧的操作控件。</summary>
    public static readonly StyledProperty<Control?> MainToolbarActionsContentProperty =
        AvaloniaProperty.Register<AnnotationToolbar, Control?>(nameof(MainToolbarActionsContent));

    /// <summary>顶栏右侧的缩放控件。</summary>
    public static readonly StyledProperty<Control?> MainToolbarZoomContentProperty =
        AvaloniaProperty.Register<AnnotationToolbar, Control?>(nameof(MainToolbarZoomContent));

    private IAnnotationToolbarAdapter? _toolbarAdapter;
    private readonly ContentControl _mainToolbarTrailingContentHost;

    internal event PropertyChangedEventHandler? ToolOptionChanged;
    internal event Action<string?>? SliderEditChanged;

    public event EventHandler<IBrush>? ColorChanged;
    public event EventHandler<IBrush>? FillColorChanged;
    public event EventHandler<IBrush>? TextColorChanged;
    public event EventHandler<int>? WidthChanged;
    public event EventHandler<BorderStyle>? BorderStyleChanged;
    public event EventHandler<int>? CornerRadiusChanged;
    public event EventHandler<float>? FontSizeChanged;
    public event EventHandler<string>? FontFamilyChanged;
    public event EventHandler<ArrowStyle>? ArrowStyleChanged;
    public event EventHandler<float>? StrengthChanged;
    public event EventHandler<bool>? TextBoldChanged;
    public event EventHandler<bool>? SpeechBalloonTailChanged;

    public AnnotationToolbar()
    {
        InitializeComponent();
        InitializeToolIndicator();
        _mainToolbarTrailingContentHost = this.FindControl<ContentControl>("MainToolbarTrailingContentHost")!;
        WireCompatibilityEvents();
        TrackSlider(this.FindControl<StrengthSlider>("EffectStrengthSlider")!.Slider, nameof(MainViewModel.EffectStrength));
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool ShowEditingActions
    {
        get => GetValue(ShowEditingActionsProperty);
        set => SetValue(ShowEditingActionsProperty, value);
    }

    /// <summary>获取或设置保存和另存为按钮的可见状态。</summary>
    public bool ShowDocumentActions
    {
        get => GetValue(ShowDocumentActionsProperty);
        set => SetValue(ShowDocumentActionsProperty, value);
    }

    public bool ShowToolOptionsPanel
    {
        get => GetValue(ShowToolOptionsPanelProperty);
        set => SetValue(ShowToolOptionsPanelProperty, value);
    }

    /// <summary>获取或设置属性面板的折叠状态。</summary>
    public bool PropertyPanelCollapsed
    {
        get => GetValue(PropertyPanelCollapsedProperty);
        set => SetValue(PropertyPanelCollapsedProperty, value);
    }

    public Thickness MainToolbarBorderThickness
    {
        get => GetValue(MainToolbarBorderThicknessProperty);
        set => SetValue(MainToolbarBorderThicknessProperty, value);
    }

    public CornerRadius MainToolbarCornerRadius
    {
        get => GetValue(MainToolbarCornerRadiusProperty);
        set => SetValue(MainToolbarCornerRadiusProperty, value);
    }

    /// <summary>获取或设置固定在顶栏右侧的操作控件。</summary>
    public Control? MainToolbarActionsContent
    {
        get => GetValue(MainToolbarActionsContentProperty);
        set => SetValue(MainToolbarActionsContentProperty, value);
    }

    /// <summary>获取或设置固定在顶栏右侧的缩放控件。</summary>
    public Control? MainToolbarZoomContent
    {
        get => GetValue(MainToolbarZoomContentProperty);
        set => SetValue(MainToolbarZoomContentProperty, value);
    }

    /// <summary>获取或设置固定在顶栏最右端的内容。</summary>
    public Control? MainToolbarTrailingContent
    {
        get => _mainToolbarTrailingContentHost.Content as Control;
        set => _mainToolbarTrailingContentHost.Content = value;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void WireCompatibilityEvents()
    {
        foreach (var name in new[] { "StrokeColorPicker", "TextBackgroundBorderColorPicker" })
        {
            if (this.FindControl<ColorPickerDropdown>(name) is { } picker)
                picker.ColorChanged += (_, brush) => ColorChanged?.Invoke(this, brush);
        }

        foreach (var name in new[] { "FillColorPicker", "StandaloneFillColorPicker" })
        {
            if (this.FindControl<ColorPickerDropdown>(name) is { } fillPicker)
                fillPicker.ColorChanged += (_, brush) => FillColorChanged?.Invoke(this, brush);
        }

        if (this.FindControl<ColorPickerDropdown>("TextColorPicker") is ColorPickerDropdown textColorPicker)
        {
            textColorPicker.ColorChanged += (_, brush) => TextColorChanged?.Invoke(this, brush);
        }

        if (this.FindControl<WidthPickerDropdown>("StrokeWidthPicker") is WidthPickerDropdown widthPicker)
        {
            widthPicker.WidthChanged += (_, width) => WidthChanged?.Invoke(this, width);
        }

        if (this.FindControl<BorderStylePickerDropdown>("BorderStylePicker") is BorderStylePickerDropdown borderStylePicker)
        {
            borderStylePicker.BorderStyleChanged += (_, borderStyle) => BorderStyleChanged?.Invoke(this, borderStyle);
        }

        if (this.FindControl<CornerRadiusPickerDropdown>("CornerRadiusPicker") is CornerRadiusPickerDropdown cornerRadiusPicker)
        {
            cornerRadiusPicker.CornerRadiusChanged += (_, cornerRadius) => CornerRadiusChanged?.Invoke(this, cornerRadius);
        }

        if (this.FindControl<FontFamilyPickerDropdown>("FontFamilyPicker") is FontFamilyPickerDropdown fontFamilyPicker)
        {
            fontFamilyPicker.FontFamilyChanged += (_, fontFamily) => FontFamilyChanged?.Invoke(this, fontFamily);
        }

        if (this.FindControl<ArrowStylePickerDropdown>("ArrowStylePicker") is ArrowStylePickerDropdown arrowStylePicker)
        {
            arrowStylePicker.ArrowStyleChanged += (_, arrowStyle) => ArrowStyleChanged?.Invoke(this, arrowStyle);
        }

        if (this.FindControl<StrengthSlider>("EffectStrengthSlider") is StrengthSlider strengthSlider)
        {
            strengthSlider.StrengthChanged += (_, strength) => StrengthChanged?.Invoke(this, strength);
        }
    }

    private void TrackSlider(Slider slider, string property)
    {
        slider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed)
                SliderEditChanged?.Invoke(property);
        }, RoutingStrategies.Tunnel);
        slider.AddHandler(PointerReleasedEvent, (_, _) => SliderEditChanged?.Invoke(null),
            RoutingStrategies.Bubble, handledEventsToo: true);
        slider.AddHandler(PointerCaptureLostEvent, (_, _) => SliderEditChanged?.Invoke(null),
            RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private TopLevel? _propertyPanelWindow;
    private bool _propertyPanelDetached;

    internal Border DetachPropertyPanel()
    {
        var panel = this.FindControl<Border>("PropertyPanelSurface")!;
        _propertyPanelDetached = true;
        ((Panel)panel.Parent!).Children.Remove(panel);
        panel.ClearValue(WidthProperty);
        panel.ClearValue(MaxHeightProperty);
        panel.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
        panel.BorderThickness = default;
        return panel;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _propertyPanelWindow = TopLevel.GetTopLevel(this);
        if (!_propertyPanelDetached && _propertyPanelWindow is { } window)
        {
            SetPropertyPanelHeight(window.ClientSize.Height);
            window.SizeChanged += OnPropertyPanelWindowSizeChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_propertyPanelWindow is { } window)
            window.SizeChanged -= OnPropertyPanelWindowSizeChanged;
        _propertyPanelWindow = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPropertyPanelWindowSizeChanged(object? sender, SizeChangedEventArgs e) =>
        SetPropertyPanelHeight(e.NewSize.Height);

    private void SetPropertyPanelHeight(double windowHeight)
    {
        if (!_propertyPanelDetached)
            this.FindControl<Border>("PropertyPanelSurface")!.MaxHeight = windowHeight * 0.55;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        SetToolbarAdapter(DataContext as IAnnotationToolbarAdapter);
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        SliderEditChanged?.Invoke(null);
        SetToolbarAdapter(null);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        SetToolbarAdapter(DataContext as IAnnotationToolbarAdapter);
    }

    private void SetToolbarAdapter(IAnnotationToolbarAdapter? toolbarAdapter)
    {
        if (ReferenceEquals(_toolbarAdapter, toolbarAdapter))
        {
            return;
        }

        if (_toolbarAdapter != null)
        {
            _toolbarAdapter.PropertyChanged -= OnToolbarAdapterPropertyChanged;
        }

        _toolbarAdapter = toolbarAdapter;

        if (_toolbarAdapter != null)
        {
            _toolbarAdapter.PropertyChanged += OnToolbarAdapterPropertyChanged;
        }
    }

    private void OnToolbarAdapterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        ToolOptionChanged?.Invoke(this, e);
    }

    private void OnSelectToolClick(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: EditorTool tool } button && DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SelectTool(tool);
            button.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        }
    }

    private void OnUndoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.Undo();
        }
    }

    private void OnRedoClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.Redo();
        }
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.DeleteSelection();
        }
    }

    private void OnTextAlignmentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: TextHorizontalAlignment alignment } &&
            DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SelectedTextHorizontalAlignment = alignment;
        }
    }

    private void OnEffectModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: int mode } && DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.EffectModeIndex = mode;
        }
    }

    private void OnFontSizeChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue is >= 1 and <= 500 && DataContext is IAnnotationToolbarAdapter toolbar)
        {
            float size = (float)e.NewValue.Value;
            if (size == toolbar.FontSize)
                return;

            toolbar.FontSize = size;
            FontSizeChanged?.Invoke(this, size);
        }
    }

    private void OnTextBoldClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.TextBold = !toolbar.TextBold;
            TextBoldChanged?.Invoke(this, toolbar.TextBold);
        }
    }

    private void OnTogglePropertiesClick(object? sender, RoutedEventArgs e)
    {
        SetCurrentValue(PropertyPanelCollapsedProperty, !PropertyPanelCollapsed);
        this.FindAncestorOfType<EditorView>()?.Focus();
    }

    private void OnNumberTailClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is IAnnotationToolbarAdapter toolbar)
        {
            toolbar.SpeechBalloonTail = !toolbar.SpeechBalloonTail;
            SpeechBalloonTailChanged?.Invoke(this, toolbar.SpeechBalloonTail);
        }
    }
}
