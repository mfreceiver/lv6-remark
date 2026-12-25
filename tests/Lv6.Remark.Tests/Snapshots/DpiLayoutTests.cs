using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Snapshots;

[Collection(UiTestCollection.Name)]
public sealed class DpiLayoutTests
{
    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public async Task BrowserPanesCollapseAndReopenBelow960Dip(double scaling)
    {
        using var reducedMotion = new MotionOverride(true);
        using var files = new Browser.BrowserTestFiles();
        using var bitmap = new SKBitmap(320, 180);
        bitmap.Erase(SKColors.Navy);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        string shot = files.Add("截图.png", png.ToArray());
        var browser = new BrowserWindow { Width = 780, Height = 460 };
        try
        {
            browser.Show();
            browser.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();

            var directory = browser.FindControl<Border>("DirectoryPane")!;
            var preview = browser.FindControl<Grid>("PreviewPanel")!;
            var directoryToggle = browser.FindControl<Button>("DirectoryToggle")!;
            // D167：窄布局没有独立的预览开关，预览开关位于左栏内部，随整栏显隐。
            var previewToggle = browser.FindControl<Button>("PreviewToggle")!;
            var thumbnails = browser.FindControl<ListBox>("ThumbnailRows")!;
            Assert.Equal(scaling, browser.RenderScaling);
            Assert.True(browser.UseLayoutRounding);
            Assert.False(directory.IsVisible);
            // D167：预览在左栏内部，整栏收起时随栏隐藏（自身展开状态仍为展开）。
            Assert.False(preview.IsEffectivelyVisible);
            AssertContained(directoryToggle, browser);
            Assert.False(previewToggle.IsEffectivelyVisible);

            Click(directoryToggle);
            AssertContained(directory, browser);
            AssertContained(previewToggle, browser);
            AssertContained(preview, browser);
            AssertContained(thumbnails, browser);
            Assert.True(thumbnails.TranslatePoint(default, browser)!.Value.X >= directory.Bounds.Right - 1);
            Assert.True(thumbnails.Bounds.Width >= 220);
            var zoomBar = browser.FindControl<Border>("PreviewZoomBar")!;
            Assert.False(zoomBar.IsEffectivelyVisible);
            Assert.True(await browser.OpenFolderAsync(files.Directory, TestContext.Current.CancellationToken));
            browser.SelectTile(shot);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!zoomBar.IsEffectivelyVisible)
                await Task.Delay(10, timeout.Token);
            browser.UpdateLayout();
            Assert.Contains(preview.GetVisualDescendants().OfType<RadioButton>(), fit =>
                fit.Name == "PreviewFit" && Within(fit, preview));
            var directorySplitter = browser.FindControl<GridSplitter>("DirectorySplitter")!;
            Assert.Equal(6, directorySplitter.Width);
            AssertPixelAligned(directorySplitter, browser);
            // D167：预览分隔条是左栏内部的横向分隔条——在目录树之下、预览之上，整条落在左栏内。
            var tree = browser.FindControl<Control>("Folders")!;
            var previewSplitter = browser.FindControl<GridSplitter>("PreviewSplitter")!;
            Assert.Equal(6, previewSplitter.Height);
            AssertPixelAligned(previewSplitter, browser);
            AssertContained(previewSplitter, directory);
            Assert.True(previewSplitter.TranslatePoint(default, directory)!.Value.Y >= tree.Bounds.Height - 1);
            Assert.True(preview.TranslatePoint(default, browser)!.Value.Y >=
                previewSplitter.TranslatePoint(new Point(0, previewSplitter.Bounds.Height), browser)!.Value.Y - 1);

            browser.Width = 960;
            Dispatcher.UIThread.RunJobs();
            Assert.False(directoryToggle.IsEffectivelyVisible);
            Assert.True(directory.IsVisible);
            Assert.True(preview.IsEffectivelyVisible);
            browser.Width = 956;
            Dispatcher.UIThread.RunJobs();
            Assert.False(directory.IsVisible);
            Assert.False(preview.IsEffectivelyVisible);
            Assert.False(browser.DisplayOptions.PreviewCollapsed);
            Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, browser.DisplayOptions.PreviewHeight);
        }
        finally
        {
            browser.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void EditorRectanglePropertiesFitWhenReopenedAtNarrowWidth(double scaling)
    {
        using var reducedMotion = new MotionOverride(true);
        var editor = new EditorWindow(null, applyTheme: false) { Width = 832, Height = 480, WindowState = WindowState.Normal };
        try
        {
            editor.Show();
            editor.SetRenderScaling(scaling);
            using var bitmap = new SKBitmap(320, 240);
            editor.LoadImage(bitmap.Copy());
            editor.Model.ActiveTool = EditorTool.Rectangle;
            editor.Workspace.RestoreAnnotations([new RectangleAnnotation { StartPoint = new(20, 20), EndPoint = new(100, 80) }]);
            var workspace = editor.Workspace;
            var sidebar = workspace.FindControl<Border>("RightSidebar")!;
            Dispatcher.UIThread.RunJobs();

            var rail = workspace.FindControl<Button>("CollapsedPropertiesButton")!;
            var properties = workspace.FindControl<Grid>("PropertiesAndAnnotations")!;
            var toolbar = Assert.Single(workspace.GetVisualDescendants().OfType<AnnotationToolbar>());
            Assert.Equal(scaling, editor.RenderScaling);
            Assert.True(editor.UseLayoutRounding);
            AssertContained(rail, sidebar);
            Assert.True(rail.IsVisible);
            Assert.Equal(1, rail.Opacity);
            Assert.Equal(1, sidebar.Opacity);
            Assert.Equal(32, sidebar.Bounds.Width);
            Assert.False(properties.IsEffectivelyVisible);
            Assert.False(editor.Model.PropertyPanelCollapsed);

            Click(rail);
            Assert.False(rail.IsVisible);
            AssertContained(properties, sidebar);
            Assert.Equal(252, sidebar.Bounds.Width);
            AssertContained(toolbar.FindControl<Border>("AppearanceGroup")!, properties);
            AssertContained(toolbar.FindControl<Border>("BorderGroup")!, properties);
            AssertPixelAligned(sidebar, editor);
            var builtInToolbar = Assert.Single(workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            Click(builtInToolbar.PropertiesToggle);
            Assert.True(rail.IsVisible);

            editor.Width = 960;
            Dispatcher.UIThread.RunJobs();
            Assert.False(rail.IsVisible);
            Assert.True(properties.IsEffectivelyVisible);
            Assert.False(editor.Model.PropertyPanelCollapsed);
        }
        finally
        {
            editor.CloseAfterApproval();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public async Task DialogActionsRemainVisibleAndWorkWithLongMessages(double scaling)
    {
        using var reducedMotion = new MotionOverride(true);
        var owner = new Window { Width = 800, Height = 500 };
        var ct = TestContext.Current.CancellationToken;
        try
        {
            owner.Show();
            owner.SetRenderScaling(scaling);
            string path = "/" + string.Join("/", Enumerable.Repeat("很长的项目文件夹", 150)) + "/原图.png";
            var dialogs = new EditorSaveDialogs(owner);
            var pending = dialogs.ConfirmUpgradeAsync(path, Path.ChangeExtension(path, ".ftif"), ct);
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            dialog.Width = 360;
            Dispatcher.UIThread.RunJobs();

            var title = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), block => block.Classes.Contains("dialog-title"));
            var body = Assert.Single(dialog.GetVisualDescendants().OfType<ScrollViewer>(), scroll => scroll.Name == "DialogBody");
            var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("dialog-action")).ToArray();
            var main = Assert.Single(buttons, button => button.IsDefault);
            Assert.Equal(scaling, dialog.RenderScaling);
            Assert.True(dialog.UseLayoutRounding);
            Assert.Equal(16, title.FontSize);
            Assert.Equal(FontWeight.Bold, title.FontWeight);
            Assert.Same(main, dialog.FocusManager?.GetFocusedElement());
            foreach (var button in buttons)
            {
                AssertContained(button, dialog);
                AssertPixelAligned(button, dialog);
                Assert.True(button.TranslatePoint(default, dialog)!.Value.Y >= body.Bounds.Bottom - 1);
            }

            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal(SaveDecision.Proceed, await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));

            // 升级文案已精简为单句（不含路径），超长文案的滚动改用带完整路径的覆盖弹窗验证。
            pending = dialogs.ConfirmOverwriteAsync(path, ct);
            dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();
            var longBody = Assert.Single(dialog.GetVisualDescendants().OfType<ScrollViewer>(), scroll => scroll.Name == "DialogBody");
            Assert.True(longBody.Extent.Height > longBody.Viewport.Height);
            var cancel = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsCancel);
            Assert.Same(cancel, dialog.FocusManager?.GetFocusedElement());
            dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
            Assert.Equal(SaveDecision.Cancel, await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));

            pending = dialogs.ConfirmOverwriteAsync(path, ct);
            dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal(SaveDecision.Cancel, await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));

            pending = dialogs.ConfirmOverwriteAsync(path, ct);
            dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();
            dialog.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            dialog.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.Equal(SaveDecision.Cancel, await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));

            pending = dialogs.ConfirmOverwriteAsync(path, ct);
            dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            Dispatcher.UIThread.RunJobs();
            dialog.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "");
            var overwrite = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("danger"));
            Assert.Same(overwrite, dialog.FocusManager?.GetFocusedElement());
            dialog.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
            Assert.Equal(SaveDecision.Proceed, await pending.WaitAsync(TimeSpan.FromSeconds(2), ct));
        }
        finally
        {
            foreach (var dialog in owner.OwnedWindows.ToArray())
                dialog.Close();
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public async Task ExportDialogKeepsPathAndFormatVisible(double scaling)
    {
        var owner = new BrowserWindow();
        var ct = TestContext.Current.CancellationToken;
        try
        {
            owner.Show();
            string suggested = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "批注图像.tif"));
            var pending = new BrowserExportDialogs(owner).PickTargetAsync(suggested, ct);
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.SetRenderScaling(scaling);
            dialog.Width = 360;
            Dispatcher.UIThread.RunJobs();

            var format = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), box => box.Name == "ExportFormat");
            var path = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), box => box.Name == "ExportPath");
            var browse = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.Name == "BrowseExportPath");
            AssertContained(format, dialog);
            AssertContained(path, dialog);
            AssertContained(browse, dialog);
            Assert.Equal(suggested, path.Text);
            format.SelectedIndex = 1;
            Assert.Equal(Path.ChangeExtension(suggested, ".png"), path.Text);

            var main = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsDefault);
            Assert.Equal(Strings.Browser_ExportAction, main.Content);
            AssertContained(main, dialog);
            Click(main);
            Assert.Equal(new SaveTarget(Path.ChangeExtension(suggested, ".png"), SaveFormat.Png), await pending);
        }
        finally
        {
            foreach (var dialog in owner.OwnedWindows.ToArray())
                dialog.Close();
            owner.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void ToolBadgesAndThemeLabelsFitTheirContent(double scaling)
    {
        using var reducedMotion = new MotionOverride(true);
        var editor = new EditorWindow(null, applyTheme: false) { Width = 1120, Height = 680 };
        try
        {
            editor.Show();
            editor.SetRenderScaling(scaling);
            editor.LoadImage(new SKBitmap(320, 240));
            Dispatcher.UIThread.RunJobs();

            var toolbar = Assert.Single(editor.GetVisualDescendants().OfType<AnnotationToolbar>());
            var tools = toolbar.GetVisualDescendants().OfType<ToggleButton>()
                .Where(button => button.Classes.Contains("toolbar-tool")).ToArray();
            Assert.Equal(12, tools.Length);
            foreach (var button in tools)
            {
                var presenter = Assert.IsType<ContentPresenter>(Assert.IsType<Grid>(button.Content).GetVisualParent());
                // 快捷键角标已移除：工具按钮里只剩统一尺寸（24 DIP）的图标，完整落在按钮内。
                var icon = Assert.Single(button.GetVisualDescendants().OfType<AppIcon>(), path => path.Name == "ToolPath");
                AssertFits(icon, button, icon.Bounds.Width, icon.Bounds.Height);
                AssertFits(icon, presenter, icon.Bounds.Width, icon.Bounds.Height);
                Assert.True(icon.Bounds.Width <= 24 + 0.51 && icon.Bounds.Height <= 24 + 0.51, $"{icon.Bounds.Size}");
            }

            editor.Model.OpenOptionsPanelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var settings = editor.Workspace.EmbeddedSettings;
            foreach (string name in new[] { "SystemTheme", "LightTheme", "DarkTheme" })
            {
                var button = settings.FindControl<RadioButton>(name)!;
                var presenter = Assert.Single(button.GetVisualDescendants().OfType<ContentPresenter>());
                var text = Assert.IsAssignableFrom<TextBlock>(presenter.Child);
                Assert.Equal(button.Content, text.Text);
                AssertFits(text, presenter, text.TextLayout.Width, text.TextLayout.Height, presenter.Padding);
            }
        }
        finally
        {
            editor.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public void PreviewSplitterAndSavedHeightShareTheSameMinimum()
    {
        using var reducedMotion = new MotionOverride(true);
        var browser = new BrowserWindow { Width = 1120, Height = 680 };
        try
        {
            browser.Show();
            Dispatcher.UIThread.RunJobs();
            var row = browser.FindControl<Grid>("DirectoryPaneGrid")!.RowDefinitions[3];
            var toggle = browser.FindControl<Button>("PreviewToggle")!;
            browser.DisplayOptions = browser.DisplayOptions with { PreviewHeight = WindowGroupSettings.MinPreviewHeight };
            Dispatcher.UIThread.RunJobs();
            // 内容行 = 请求高 − 32 标题：保存值下限 192 对应内容行下限 160，三者共用同一口径
            //（保存范围与窗口范围同为 192–520，范围外的保存在设置层回落默认值，见 BrowserSettingsTests）。
            Assert.Equal(WindowGroupSettings.MinPreviewHeight - BrowserWindow.PreviewTitleHeight, row.MinHeight);
            Assert.Equal(row.MinHeight, row.ActualHeight);
            var preview = browser.FindControl<Grid>("PreviewPanel")!;
            Assert.Equal(row.ActualHeight, preview.Bounds.Height);

            Click(toggle);
            Click(toggle);
            Assert.Equal(WindowGroupSettings.MinPreviewHeight, browser.DisplayOptions.PreviewHeight);
        }
        finally
        {
            browser.Close();
        }
    }

    private static void AssertFits(Control content, Control parent, double width, double height, Thickness padding = default, double rightBleed = 0)
    {
        Assert.True(content.IsEffectivelyVisible);
        var origin = content.TranslatePoint(default, parent)!.Value;
        const double layoutRoundingTolerance = 0.51;
        Assert.True(width > 0 && height > 0 &&
            origin.X >= padding.Left - layoutRoundingTolerance &&
            origin.Y >= padding.Top - layoutRoundingTolerance &&
            origin.X + width <= parent.Bounds.Width - padding.Right + layoutRoundingTolerance + rightBleed &&
            origin.Y + height <= parent.Bounds.Height - padding.Bottom + layoutRoundingTolerance,
            $"{content.Name ?? content.GetType().Name}: {origin} + {width}×{height}, {parent.Bounds.Size}, {padding}");
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static bool Within(Control control, Visual root)
    {
        if (!control.IsEffectivelyVisible || control.TranslatePoint(default, root) is not { } origin)
            return false;

        return control.Bounds.Width > 0 && control.Bounds.Height > 0 && origin.X >= -1 && origin.Y >= -1 &&
            origin.X + control.Bounds.Width <= root.Bounds.Width + 1 &&
            origin.Y + control.Bounds.Height <= root.Bounds.Height + 1;
    }

    private static void AssertContained(Control control, Visual root) =>
        Assert.True(Within(control, root), $"{control.Name ?? control.GetType().Name}: {control.TranslatePoint(default, root)} {control.Bounds.Size} within {root.Bounds.Size}");

    private static void AssertPixelAligned(Control control, TopLevel root)
    {
        var origin = control.TranslatePoint(default, root)!.Value;
        var end = origin + new Vector(control.Bounds.Width, control.Bounds.Height);
        foreach (double edge in new[] { origin.X, origin.Y, end.X, end.Y })
        {
            double pixels = edge * root.RenderScaling;
            Assert.InRange(Math.Abs(pixels - Math.Round(pixels)), 0, 0.01);
        }
    }
}
