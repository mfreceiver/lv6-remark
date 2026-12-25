using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Controls;

public partial class AnnotationToolbar
{
    private void InitializeToolIndicator()
    {
        var rail = this.FindControl<Border>("ToolRailSurface")!;
        if (rail.Child is not ScrollViewer { Content: ItemsControl tools } scroller)
            return;

        var indicator = new Border
        {
            Name = "ToolSelectionIndicator",
            Width = 1.5,
            UseLayoutRounding = false,
            Height = 20,
            CornerRadius = new CornerRadius(0.75),
            IsVisible = false,
            IsHitTestVisible = false,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("SelectionBorderBrush")
        };
        var overlay = new Canvas { IsHitTestVisible = false, Children = { indicator } };
        scroller.Content = null;
        scroller.Content = new Grid { Children = { tools, overlay } };

        Button CreateScrollIndicator(string name, string iconKey, string label, double direction)
        {
            var cue = new Button
            {
                Name = name,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                IsVisible = false,
                Classes = { "compact", "ghost" },
                Content = new AppIcon
                {
                    Data = EditorIcons.GetGeometry(iconKey),
                    Width = 12,
                    Height = 12,
                    [!AppIcon.ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush")
                }
            };
            ToolTip.SetTip(cue, label);
            AutomationProperties.SetName(cue, label);
            cue.Click += (_, _) => scroller.Offset = scroller.Offset.WithY(
                Math.Clamp(scroller.Offset.Y + direction * 44, 0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height)));
            return cue;
        }

        var scrollUpIndicator = CreateScrollIndicator(
            "ToolRailScrollUpIndicator", "Icon_ChevronUp", Strings.He_ToolRail_ScrollUp, -1);
        var scrollDownIndicator = CreateScrollIndicator(
            "ToolRailScrollDownIndicator", "Icon_ChevronDown", Strings.He_ToolRail_ScrollDown, 1);

        rail.Child = null;
        var railLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(scroller, 1);
        Grid.SetRow(scrollDownIndicator, 2);
        railLayout.Children.Add(scrollUpIndicator);
        railLayout.Children.Add(scroller);
        railLayout.Children.Add(scrollDownIndicator);
        rail.Child = railLayout;

        void UpdateScrollIndicators()
        {
            bool overflows = scroller.Extent.Height > scroller.Viewport.Height + 0.5;
            scrollUpIndicator.IsVisible = overflows;
            scrollDownIndicator.IsVisible = overflows;
            scrollUpIndicator.IsEnabled = scroller.Offset.Y > 0.5;
            scrollDownIndicator.IsEnabled = scroller.Offset.Y + scroller.Viewport.Height < scroller.Extent.Height - 0.5;
        }
        tools.AddHandler(InputElement.GotFocusEvent, (_, e) =>
        {
            if (e.Source is ToggleButton button)
                button.BringIntoView();
        }, RoutingStrategies.Bubble);

        Point? position = null;
        ToggleButton? lastActive = null;
        void UpdateIndicator()
        {
            UpdateScrollIndicators();
            var active = tools.GetVisualDescendants().OfType<ToggleButton>()
                .FirstOrDefault(button => button.IsChecked == true && button.IsEffectivelyEnabled);
            if (active?.TranslatePoint(default, overlay) is not { } origin || active.Bounds.Height <= 0)
            {
                indicator.IsVisible = false;
                position = null;
                lastActive = null;
                return;
            }

            if (!ReferenceEquals(active, lastActive))
            {
                lastActive = active;
                if (scroller.Extent.Height > scroller.Viewport.Height + 0.5 &&
                    active.TranslatePoint(default, scroller) is { } inViewport &&
                    (inViewport.Y < 0 || inViewport.Y + active.Bounds.Height > scroller.Viewport.Height))
                {
                    active.BringIntoView();
                }
            }

            var target = new Point(origin.X + 1, origin.Y + (active.Bounds.Height - indicator.Height) / 2);
            if (position == target)
                return;

            var duration = position.HasValue ? Motion.Duration(Motion.ToolIndicator) : TimeSpan.Zero;
            Motion.SetTransitions(indicator, duration, opacity: false);
            var translation = TransformOperations.CreateBuilder(1);
            translation.AppendTranslate(target.X, target.Y);
            indicator.RenderTransform = translation.Build();
            indicator.IsVisible = true;
            position = target;
        }

        LayoutUpdated += (_, _) => UpdateIndicator();
        scroller.ScrollChanged += (_, _) => UpdateScrollIndicators();
        scroller.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ExtentProperty ||
                e.Property == ScrollViewer.ViewportProperty ||
                e.Property == ScrollViewer.OffsetProperty)
            {
                UpdateScrollIndicators();
            }
        };
        tools.AddHandler(ToggleButton.IsCheckedChangedEvent, (_, _) =>
            Dispatcher.UIThread.Post(UpdateIndicator, DispatcherPriority.Render));
        tools.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsEffectivelyEnabledProperty)
                UpdateIndicator();
        };
    }
}
