using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Lv6.Remark.Presentation.Services;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>供设置面板绑定的日志等级选择行。</summary>
public partial class LogLevelSettingRow : UserControl
{
    /// <summary>当前日志等级的双向绑定属性。</summary>
    public static readonly StyledProperty<EditorLogLevel> LogLevelProperty =
        AvaloniaProperty.Register<LogLevelSettingRow, EditorLogLevel>(nameof(LogLevel),
            defaultBindingMode: BindingMode.TwoWay, validate: Enum.IsDefined);

    /// <summary>创建日志等级选择行。</summary>
    public LogLevelSettingRow()
    {
        InitializeComponent();
        LevelPicker.SelectedIndex = (int)LogLevel;
        LevelPicker.SelectionChanged += (_, _) =>
        {
            if (LevelPicker.SelectedIndex >= 0)
                SetCurrentValue(LogLevelProperty, (EditorLogLevel)LevelPicker.SelectedIndex);
        };
    }

    /// <summary>当前选择的日志等级。</summary>
    public EditorLogLevel LogLevel
    {
        get => GetValue(LogLevelProperty);
        set => SetValue(LogLevelProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LogLevelProperty)
            LevelPicker.SelectedIndex = (int)LogLevel;
    }
}
