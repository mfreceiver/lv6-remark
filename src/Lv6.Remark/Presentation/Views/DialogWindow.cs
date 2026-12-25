using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Views;

internal enum DialogTone { Question, Warning, Danger, Success }

internal class DialogWindow : Window
{
    private DialogMotion _motion = null!;

    protected DialogWindow()
    {
        Title = ProductInfo.NameWithVersion;
        this[!BackgroundProperty] = new DynamicResourceExtension("DialogBackgroundBrush");
        this[!WidthProperty] = new DynamicResourceExtension("DialogWidth");
        this[!MinWidthProperty] = new DynamicResourceExtension("DialogMinWidth");
        this[!MaxWidthProperty] = new DynamicResourceExtension("DialogMaxWidth");
        UseLayoutRounding = true;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Activated += (_, _) => MotionSettings.RefreshSystemPreference();
    }

    protected void SetDialogContent(string title, DialogTone tone, Control body, Button initialFocus, params Button[] actions)
    {
        var (icon, foreground, background) = tone switch
        {
            DialogTone.Warning => (EditorIcons.Warning, "WarningTextBrush", "WarningSubtleBrush"),
            DialogTone.Danger => (EditorIcons.Error, "DangerTextBrush", "DangerSubtleBrush"),
            DialogTone.Success => (EditorIcons.Success, "SuccessTextBrush", "SuccessSubtleBrush"),
            _ => (EditorIcons.Question, "AccentTextBrush", "AccentSubtleBrush")
        };

        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            [!Grid.ColumnSpacingProperty] = new DynamicResourceExtension("SpacingM"),
            Children =
            {
                new Border
                {
                    Classes = { "dialog-icon" },
                    [!Border.BackgroundProperty] = new DynamicResourceExtension(background),
                    Child = new AppIcon
                    {
                        Classes = { "dialog-icon" },
                        [!AppIcon.DataProperty] = new DynamicResourceExtension(icon),
                        [!AppIcon.ForegroundProperty] = new DynamicResourceExtension(foreground)
                    }
                },
                new TextBlock
                {
                    [Grid.ColumnProperty] = 1,
                    Classes = { "dialog-title" },
                    Text = title,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            [!StackPanel.SpacingProperty] = new DynamicResourceExtension("SpacingS")
        };
        buttons.Children.AddRange(actions);
        var surface = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children =
            {
                new Border { Classes = { "dialog-heading" }, Child = heading },
                new ScrollViewer
                {
                    [Grid.RowProperty] = 1,
                    Name = "DialogBody",
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content = new Border { Classes = { "dialog-body" }, Child = body }
                },
                new Border { [Grid.RowProperty] = 2, Classes = { "dialog-actions" }, Child = buttons }
            }
        };
        Content = surface;
        _motion = new DialogMotion(this, surface, initialFocus);

    }

    protected async Task<TResult> ShowModalAsync<TResult>(Window owner, TResult cancel, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequestedThemeVariant = owner.RequestedThemeVariant;
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
            MaxHeight = Math.Max(0, screen.WorkingArea.Height / screen.Scaling - 48);

        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                CloseModal(cancel);
        }));
        return await _motion.ShowAsync<TResult>(owner);
    }

    protected void CloseModal(object? result) => _motion.Close(result);

    protected static Button ActionButton(string label, Action action, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button { Content = label, IsDefault = isDefault, IsCancel = isCancel, Classes = { "dialog-action" } };
        button.Click += (_, _) => action();
        return button;
    }
}
