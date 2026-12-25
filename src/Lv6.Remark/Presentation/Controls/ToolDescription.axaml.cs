using Avalonia;
using Avalonia.Controls;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>工具提示的标题与说明。</summary>
public partial class ToolDescription : UserControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<ToolDescription, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<ToolDescription, string?>(nameof(Description));

    public ToolDescription() => InitializeComponent();

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}
