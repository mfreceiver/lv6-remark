using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Infrastructure;

[Collection(UiTestCollection.Name)]
public sealed class MotionTests
{

    [AvaloniaFact]
    public void ReducedMotionMakesTransitionDurationsZero()
    {
        int[] durations = [Motion.Fade, Motion.ToolIndicator, Motion.SidebarClose, Motion.SidebarOpen,
            Motion.DialogOpen, Motion.ToastFade];

        using var normalMotion = new MotionOverride(false);
        Assert.All(durations, milliseconds => Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), Motion.Duration(milliseconds)));
        using var reducedMotion = new MotionOverride(true);
        Assert.All(durations, milliseconds => Assert.Equal(TimeSpan.Zero, Motion.Duration(milliseconds)));
        Assert.Equal(TimeSpan.FromSeconds(1.2), Motion.SuccessFeedbackHold);
    }

    [AvaloniaFact]
    public void MotionResourcesRefreshForExistingControls()
    {
        using var normal = new MotionOverride(false);
        var window = new EditorWindow(null, applyTheme: false);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var toast = window.Workspace.FindControl<ToastHost>("ToastHost")!.FindControl<Border>("Surface")!;
            var transition = Assert.Single(toast.Transitions!.OfType<DoubleTransition>());
            Assert.Equal(TimeSpan.FromMilliseconds(160), transition.Duration);
            using (new MotionOverride(true))
            {
                foreach (string key in new[] { "DurationPress", "DurationHover", "DurationFast", "DurationNormal", "DurationDrag" })
                {
                    Assert.True(toast.TryFindResource(key, toast.ActualThemeVariant, out var value));
                    Assert.Equal(TimeSpan.Zero, Assert.IsType<TimeSpan>(value));
                }
                Assert.Equal(TimeSpan.Zero, transition.Duration);
            }
            Assert.Equal(TimeSpan.FromMilliseconds(160), transition.Duration);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SidebarKeepsItsLayoutUntilTheCloseTransitionCompletes(bool editor)
    {
        using var normal = new MotionOverride(false);
        var window = editor
            ? (Window)new EditorWindow(null, applyTheme: false) { Width = 1120, Height = 680 }
            : new BrowserWindow { Width = 1120, Height = 680 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var (surface, toggle, sidebar) = window switch
            {
                EditorWindow edit => (
                    (Control)edit.Workspace.FindControl<Panel>("SidebarContent")!,
                    Assert.Single(edit.Workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>()).PropertiesToggle,
                    (Control)edit.Workspace.FindControl<Border>("RightSidebar")!),
                BrowserWindow browser => (
                    (Control)browser.FindControl<Grid>("PreviewPanel")!,
                    browser.FindControl<Button>("PreviewToggle")!,
                    browser.FindControl<Grid>("PreviewPanel")!),
                _ => throw new InvalidOperationException()
            };
            double expandedWidth = sidebar.Bounds.Width;
            Assert.True(expandedWidth > 0);
            Assert.True(surface.IsVisible);

            Click(toggle);
            Assert.True(surface.IsVisible);
            Assert.False(surface.IsHitTestVisible);
            Assert.Equal(expandedWidth, sidebar.Bounds.Width);
            AssertTransition(Motion.SidebarClose);
            await WaitForAsync(() => !surface.IsVisible);
            if (editor)
            {
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, sidebar.Bounds.Width);
            }

            Click(toggle);
            Assert.True(surface.IsVisible);
            Assert.True(surface.IsHitTestVisible);
            AssertTransition(Motion.SidebarOpen);
            await WaitForAsync(() => surface.Opacity == 1);
            Assert.Equal(expandedWidth, sidebar.Bounds.Width);

            void AssertTransition(int duration)
            {
                var transitions = Assert.IsType<Transitions>(surface.Transitions);
                Assert.Equal(TimeSpan.FromMilliseconds(duration), Assert.Single(transitions.OfType<DoubleTransition>()).Duration);
                Assert.Equal(TimeSpan.FromMilliseconds(duration), Assert.Single(transitions.OfType<TransformOperationsTransition>()).Duration);
            }
        }
        finally
        {
            if (window is EditorWindow edit)
                edit.CloseAfterApproval();
            else
                window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ThumbnailCacheHitShowsImageWithoutFade()
    {
        using var normal = new MotionOverride(false);
        using var files = new TemporaryDirectory();
        string path = Path.Combine(files.Root, "001.png");
        using var bitmap = new SKBitmap(16, 16);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.ToArray());

        var browser = new BrowserWindow { Width = 1120, Height = 680 };
        var host = new Window();
        try
        {
            browser.Show();
            Assert.True(await browser.OpenFolderAsync(files.Root, TestContext.Current.CancellationToken));
            var image = await WaitForImageAsync(browser);
            Assert.Equal(TimeSpan.FromMilliseconds(Motion.Fade),
                Assert.Single(image.Transitions!.OfType<DoubleTransition>()).Duration);

            var tile = Assert.Single(browser.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>());
            int width = (int)tile.Width;
            host.Content = new BrowserWindowThumbnailTile(browser, path, width,
                BrowserViewModel.GetThumbnailEdge(width, browser.RenderScaling));
            host.Show();
            var cached = await WaitForImageAsync(host);
            Assert.Null(cached.Transitions);
            Assert.Equal(1, cached.Opacity);
        }
        finally
        {
            host.Close();
            browser.Close();
        }

        static async Task<Image> WaitForImageAsync(Window window)
        {
            Image? result = null;
            await WaitForAsync(() =>
            {
                result = window.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
                    .SelectMany(tile => tile.GetVisualDescendants().OfType<Image>())
                    .SingleOrDefault(image => image.Source is not null);
                return result is not null;
            });
            return result!;
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CopySuccessShowsCheckOnTheToolbar(bool reduced)
    {
        using var motion = new MotionOverride(reduced);
        var window = new EditorWindow(new ImageEditorOptions(), applyTheme: false);
        try
        {
            window.Show();
            window.LoadImage(new SKBitmap(64, 64));
            Dispatcher.UIThread.RunJobs();
            var toolbar = Assert.Single(window.Workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var copy = toolbar.FindControl<Button>("CopyImageButton")!;
            var icons = Assert.Single(Assert.IsType<StackPanel>(copy.Content).Children.OfType<Panel>())
                .Children.OfType<AppIcon>().ToArray();
            var original = Assert.Single(icons, icon => !icon.Classes.Contains("action-success"));
            var success = Assert.Single(icons, icon => icon.Classes.Contains("action-success"));
            Assert.True(original.IsVisible);
            Assert.Equal(0, success.Opacity);

            await window.Model.CopyCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.Model.IsNotificationVisible);
            Assert.False(original.IsVisible);
            Assert.Same(EditorIcons.GetGeometry(EditorIcons.Success), success.Data);
            Assert.Contains("active", success.Classes);
            Assert.Equal(Motion.Duration(Motion.ToastFade), Assert.Single(success.Transitions!.OfType<DoubleTransition>()).Duration);
            await WaitForAsync(() => original.IsVisible);
            await WaitForAsync(() => success.Opacity == 0);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var ct = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    [AvaloniaFact]
    public void ToolIndicatorTracksSelectedToolImmediatelyWithReducedMotion()
    {
        using var reducedMotion = new MotionOverride(true);
        var window = new EditorWindow { Width = 1040, Height = 680 };
        try
        {
            window.Show();
            window.LoadImage(new SKBitmap(64, 64));
            Dispatcher.UIThread.RunJobs();

            var model = Assert.IsType<MainViewModel>(window.DataContext);
            var toolbar = Assert.Single(window.GetVisualDescendants().OfType<AnnotationToolbar>());
            var indicator = Assert.Single(toolbar.GetVisualDescendants().OfType<Border>(),
                border => border.Name == "ToolSelectionIndicator");

            model.ActiveTool = EditorTool.Rectangle;
            Dispatcher.UIThread.RunJobs();
            double previousY = AssertPosition(EditorTool.Rectangle);
            model.ActiveTool = EditorTool.Arrow;
            Dispatcher.UIThread.RunJobs();
            Assert.NotEqual(previousY, AssertPosition(EditorTool.Arrow));
            Assert.Equal(1.5, indicator.Bounds.Width);
            Assert.Null(indicator.Transitions);

            double AssertPosition(EditorTool tool)
            {
                var button = Assert.Single(toolbar.GetVisualDescendants().OfType<ToggleButton>(),
                    candidate => candidate.Tag is EditorTool value && value == tool);
                Assert.True(button.IsChecked);
                Assert.True(indicator.IsEffectivelyVisible);
                var layer = Assert.IsType<Canvas>(indicator.GetVisualParent());
                var buttonOrigin = button.TranslatePoint(default, layer)!.Value;
                double y = indicator.RenderTransform!.Value.M32;
                Assert.Equal(buttonOrigin.Y + (button.Bounds.Height - indicator.Bounds.Height) / 2, y, 4);
                return y;
            }
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DialogIsVisibleAndFocusesSafeChoiceWhenOpened(bool reduced)
    {
        using var motion = new MotionOverride(reduced);
        var owner = new Window();
        owner.Show();
        try
        {
            var completion = SaveChoiceDialog<int>.ShowAsync(owner, "覆盖确认", "要覆盖这个文件吗？",
                [("覆盖", 1), ("取消", 0)], 0, TestContext.Current.CancellationToken, destructive: true);
            var dialog = Assert.Single(owner.OwnedWindows);
            Assert.True(dialog.IsVisible);
            var cancel = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "取消"));
            Assert.True(cancel.IsFocused);

            var confirm = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("danger"));
            confirm.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(!reduced, dialog.IsVisible);
            Assert.Equal(1, await completion);
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            owner.Close();
        }
    }
}

internal sealed class MotionOverride : IDisposable
{
    private readonly bool? _previous = MotionSettings.ReducedOverride;

    internal MotionOverride(bool reduced) => MotionSettings.ReducedOverride = reduced;

    public void Dispose() => MotionSettings.ReducedOverride = _previous;
}
