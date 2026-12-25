using System.Globalization;
using System.Reflection;
using System.Resources;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Converters;
using Lv6.Remark.Presentation.Helpers;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests;

[Collection(UiTestCollection.Name)]
public sealed class SmokeTests
{
    [Fact]
    public void SingleImageUsageNamesTheActualExecutable()
    {
        Assert.Contains("lv6-remark.exe [图片路径]", ProductInfo.SingleImageUsage);
        Assert.DoesNotContain("六级截图标注工具.exe", ProductInfo.SingleImageUsage);
    }

    [AvaloniaFact]
    public async Task EditorLoadsResourcesAndInstallsSourceImage()
    {
        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var view = Assert.IsType<EditorView>(window.FindControl<EditorView>("EditorViewControl"));
            var viewModel = Assert.IsType<MainViewModel>(window.DataContext);
            // 效果工具共用一个按钮；马赛克和均色保留独立的标注类型与 EditorTool 值。
            var toolbarTools = Enum.GetValues<EditorTool>().Where(tool => tool is not (EditorTool.Pixelate or EditorTool.Average)).ToArray();
            Assert.Equal(14, Enum.GetValues<EditorTool>().Length);
            Assert.Equal(toolbarTools.Order(), viewModel.ToolItems.Select(item => item.Tool).Order());
            Assert.Same(viewModel.ToolItems, viewModel.ToolbarAdapter.ToolItems);
            var toolButtons = view.GetVisualDescendants().OfType<ToggleButton>()
                .Where(button => button.Tag is EditorTool).ToArray();
            Assert.Equal(toolbarTools.Order(), toolButtons.Select(button => (EditorTool)button.Tag!).Order());
            foreach (var button in toolButtons)
            {
                var item = Assert.Single(viewModel.ToolItems, item => item.Tool.Equals(button.Tag));
                var content = Assert.IsType<Grid>(button.Content);
                // 快捷键角标不再常驻：按键只出现在悬停提示里。
                Assert.Empty(content.Children.OfType<Border>());
                var icon = Assert.Single(content.Children.OfType<AppIcon>());
                Assert.Same(EditorIcons.GetGeometry(item.Icon), Assert.IsType<StreamGeometry>(icon.Data));
                if (item.IsMosaic)
                    Assert.Same(EditorIcons.GetGeometry("Icon_MosaicAlternate"), Assert.IsType<StreamGeometry>(icon.AlternateData));
                else
                    Assert.Null(icon.AlternateData);
            }
            var blurButton = Assert.Single(toolButtons, button => button.Tag is EditorTool.Blur);
            blurButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(EditorTool.Blur, viewModel.ActiveTool);
            Assert.False(string.IsNullOrEmpty(Strings.EditorView_OpenImage));

            using var input = new SKBitmap(64, 48);
            input.Erase(SKColors.CornflowerBlue);
            window.LoadImage(input.Copy());
            Assert.True(viewModel.HasPreviewImage);
            Assert.True(viewModel.CopyCommand.CanExecute(null));
            Assert.False(viewModel.SaveCommand.CanExecute(null));
            Assert.False(viewModel.SaveAsCommand.CanExecute(null));

            using var snapshot = window.GetResultBitmap();
            Assert.NotNull(snapshot);
            Assert.Equal(SKColors.CornflowerBlue, snapshot.GetPixel(0, 0));
            await viewModel.CopyCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Strings.MainViewModel_ImageCopiedToClipboard, viewModel.NotificationMessage);
            Assert.True(viewModel.JustCopied);
            Assert.False(viewModel.JustSaved);
            var clipboard = Assert.IsAssignableFrom<IClipboard>(window.Clipboard);
            var copied = await clipboard.TryGetBitmapAsync();
            Assert.NotNull(copied);

            var rectangleButton = Assert.Single(toolButtons, button => button.Tag is EditorTool.Rectangle);
            rectangleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var canvas = Assert.IsType<Canvas>(view.FindControl<Canvas>("AnnotationCanvas"));
            var start = canvas.TranslatePoint(new Point(8, 8), window);
            var end = canvas.TranslatePoint(new Point(36, 30), window);
            Assert.NotNull(start);
            Assert.NotNull(end);

            var original = view.EditorCore.SourceImage;
            window.MouseDown(start.Value, MouseButton.Left);
            window.MouseMove(end.Value, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end.Value, MouseButton.Left);
            Assert.IsType<RectangleAnnotation>(Assert.Single(view.EditorCore.Annotations));

            Dispatcher.UIThread.RunJobs();
            viewModel.UndoCommand.Execute(null);
            Assert.Empty(view.EditorCore.Annotations);
            Dispatcher.UIThread.RunJobs();
            viewModel.RedoCommand.Execute(null);
            Assert.IsType<RectangleAnnotation>(Assert.Single(view.EditorCore.Annotations));

            var target = canvas.TranslatePoint(new Point(8, 8), window)!.Value;
            window.MouseDown(target, MouseButton.Right);
            window.MouseUp(target, MouseButton.Right);
            Dispatcher.UIThread.RunJobs();
            var canvasMenu = Assert.IsType<ContextMenu>(view.Resources["EditorContextMenu"]);
            Assert.True(canvasMenu.IsOpen);
            var menuItems = canvasMenu.Items.OfType<MenuItem>().ToArray();
            Assert.True(Assert.Single(menuItems, item => item.Name == "CycleSelectionItem").IsEffectivelyEnabled);
            Assert.False(Assert.Single(menuItems, item => item.Name == "BringToFrontItem").IsEffectivelyEnabled);
            canvasMenu.Close();

            using var source = window.GetSourceBitmap();
            Assert.NotNull(source);
            Assert.Same(original, view.EditorCore.SourceImage);
            Assert.Equal(SKColors.CornflowerBlue, source.GetPixel(0, 0));
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public void TopToolbarKeepsNavigationToTheRightOfDocumentActions()
    {
        var window = new EditorWindow(new ImageEditorOptions())
        {
            WindowState = WindowState.Normal,
            Width = 780,
            Height = 460
        };
        try
        {
            NavigationReason? requested = null;
            window.ConfigureNavigation((reason, _) =>
            {
                requested = reason;
                return Task.CompletedTask;
            });
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = Assert.IsType<MainViewModel>(window.DataContext);
            var toolbar = Assert.Single(window.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var trailing = toolbar.FindControl<ContentControl>("NavigationHost")!;
            var back = Assert.IsType<Button>(trailing.Content);
            var backIcon = AssertAction(back, "Icon_Grid", Strings.EditorWindow_ReturnShort);
            Assert.Equal(Strings.EditorWindow_ReturnToBrowser, AutomationProperties.GetName(back));
            Assert.True(back.IsEffectivelyVisible);

            var open = toolbar.FindControl<Button>("OpenImageButton")!;
            var recent = toolbar.FindControl<Button>("RecentImagesButton")!;
            var batch = toolbar.FindControl<Button>("BatchConversionButton")!;
            var save = toolbar.FindControl<Button>("SaveImageButton")!;
            var saveAs = toolbar.FindControl<Button>("SaveImageAsButton")!;
            var export = toolbar.FindControl<Button>("ExportImageButton")!;
            var preview = toolbar.FindControl<Button>("PreviewCompositeButton")!;
            var mtif = toolbar.FindControl<Button>("MtifMenuButton")!;
            var replaceSource = toolbar.FindControl<Button>("ReplaceSourceButton")!;
            var copy = toolbar.FindControl<Button>("CopyImageButton")!;
            var delete = toolbar.FindControl<Button>("DeleteSelectionButton")!;
            var undo = editActionsAt(toolbar)[10];
            var redo = editActionsAt(toolbar)[11];
            var actions = toolbar.FindControl<ScrollViewer>("PrimaryToolbarScrollViewer")!;
            var editActions = editActionsAt(toolbar);
            Assert.Equal(new[] { open, recent, batch, save, saveAs, export, preview, mtif, replaceSource, copy, undo, redo, delete }, editActions.Take(13));
            // 顶栏动作：统一尺寸的图标 + 两字操作名。
            var openIcon = AssertAction(open, "Icon_FolderOpen", Strings.Toolbar_OpenShort);
            AssertAction(recent, "Icon_FolderRecent", Strings.Toolbar_RecentShort);
            AssertAction(batch, "Icon_Convert", Strings.Toolbar_ConvertShort);
            AssertSwapAction(save, "Icon_Save", Strings.Output_SaveProject);
            AssertAction(saveAs, "Icon_SaveAs", Strings.Output_SaveAs);
            AssertAction(export, "Icon_ExportImage", Strings.Output_ExportImage);
            AssertAction(preview, "Icon_Magnify", Strings.Output_PreviewComposite);
            AssertAction(mtif, "Icon_Mtif", Strings.Output_AnnotationsMenu);
            AssertAction(replaceSource, "Icon_ReplaceSource", Strings.Toolbar_ReplaceSourceShort);
            AssertSwapAction(copy, "Icon_Copy", Strings.Output_CopyImage);
            AssertAction(undo, "Icon_Undo", Strings.Toolbar_UndoShort);
            AssertAction(redo, "Icon_Redo", Strings.Toolbar_RedoShort);
            AssertAction(delete, "Icon_Delete", Strings.Toolbar_DeleteShort);
            var sidebarButton = toolbar.FindControl<Button>("ToggleSidebarButton")!;
            AssertAction(sidebarButton, "Icon_Sidebar", Strings.Toolbar_SidebarShort);
            Assert.Same(vm.OpenImageCommand, open.Command);
            Assert.Same(vm.SaveCommand, save.Command);
            Assert.Same(vm.SaveAsCommand, saveAs.Command);
            Assert.Same(vm.ExportImageCommand, export.Command);
            Assert.Same(vm.PreviewCompositeCommand, preview.Command);
            Assert.Same(vm.ReplaceSourceCommand, replaceSource.Command);
            Assert.Same(vm.CopyCommand, copy.Command);
            Assert.Equal(Strings.AnnotationToolbar_DeleteDelete, ToolTip.GetTip(delete));
            // 长文案按内容扩宽，动作按钮等高且图标统一为 24 DIP。
            var sized = new[] { open, recent, batch, save, saveAs, replaceSource, copy, undo, redo, delete, sidebarButton, back };
            Assert.All(sized, button => Assert.True(button.Bounds.Width >= 40));
            Assert.True(batch.Bounds.Width > open.Bounds.Width);
            Assert.True(export.Bounds.Width > open.Bounds.Width);
            Assert.All(sized, button => Assert.Equal(open.Bounds.Height, button.Bounds.Height));
            Assert.Equal(24, openIcon.Bounds.Width);
            Assert.Equal(24, openIcon.Bounds.Height);
            Assert.Equal(4, recent.Bounds.X - open.Bounds.Right);

            var recentMenu = Assert.IsType<MenuFlyout>(recent.Flyout);
            Assert.False(recent.IsEnabled);
            string path = Path.Combine(Path.GetTempPath(), "近期图片.png");
            vm.AddRecentImageFile(path);
            Assert.True(recent.IsEnabled);
            var recentItem = Assert.Single(recentMenu.Items.OfType<MenuItem>());
            Assert.Same(vm.OpenRecentImageCommand, recentItem.Command);
            Assert.Equal(path, recentItem.CommandParameter);

            Assert.Empty(toolbar.GetVisualDescendants().OfType<ZoomPickerDropdown>());
            var zoom = window.FindControl<Button>("StatusZoomButton")!;
            window.LoadImage(new SKBitmap(32, 32));
            Dispatcher.UIThread.RunJobs();
            Assert.True(zoom.IsEffectivelyVisible);
            Assert.IsType<MenuFlyout>(zoom.Flyout);
            Assert.True(zoom.TranslatePoint(default, window)!.Value.Y > back.TranslatePoint(default, window)!.Value.Y);

            var sidebar = sidebarButton;
            Assert.Equal(back.TranslatePoint(new Point(back.Bounds.Width + 4, 0), window)!.Value.X,
                sidebar.TranslatePoint(default, window)!.Value.X);
            var before = sidebar.Bounds.X;
            vm.IsOptionsPanelOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(sidebar.IsEffectivelyVisible);
            Assert.False(sidebar.IsEffectivelyEnabled);
            Assert.Equal(before, sidebar.Bounds.X);
            vm.IsOptionsPanelOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(sidebar.IsEffectivelyEnabled);
            Assert.Equal(before, sidebar.Bounds.X);

            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(NavigationReason.ReturnToBrowser, requested);
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    private static void AssertIcon(string key, AppIcon icon) =>
        Assert.Same(EditorIcons.GetGeometry(key), Assert.IsType<StreamGeometry>(icon.Data));

    private static Button[] editActionsAt(EditorBuiltInToolbars toolbar) =>
        [.. toolbar.FindControl<ScrollViewer>("PrimaryToolbarScrollViewer")!.GetVisualDescendants().OfType<Button>()];

    /// <summary>顶栏动作按钮：纵向排布的单个图标 + 一行操作名。</summary>
    private static AppIcon AssertAction(Button button, string iconKey, string label)
    {
        var content = Assert.IsType<StackPanel>(button.Content);
        Assert.Equal(Orientation.Vertical, content.Orientation);
        var icon = Assert.Single(content.Children.OfType<AppIcon>());
        AssertIcon(iconKey, icon);
        Assert.Equal(label, Assert.Single(content.Children.OfType<TextBlock>()).Text);
        return icon;
    }

    /// <summary>保存/复制：两个图标叠放换肤（完成后短暂换成成功图标），操作名不变。</summary>
    private static void AssertSwapAction(Button button, string iconKey, string label)
    {
        var content = Assert.IsType<StackPanel>(button.Content);
        var stack = Assert.Single(content.Children.OfType<Panel>());
        var icons = stack.Children.OfType<AppIcon>().ToArray();
        Assert.Equal(2, icons.Length);
        AssertIcon("Icon_Success", Assert.Single(icons, icon => icon.Classes.Contains("action-success")));
        AssertIcon(iconKey, Assert.Single(icons, icon => !icon.Classes.Contains("action-success")));
        Assert.Equal(label, Assert.Single(content.Children.OfType<TextBlock>()).Text);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void CheckedRailToolUsesBodyForegroundWithOrWithoutHover(bool dark)
    {
        var window = new EditorWindow { RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        try
        {
            window.LoadImage(new SKBitmap(32, 32));
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = Assert.IsType<MainViewModel>(window.DataContext);
            var tool = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                button => button.Tag is EditorTool.Step);
            var content = Assert.IsType<Grid>(tool.Content);
            var icon = Assert.Single(content.Children.OfType<AppIcon>(), path => path.Name == "ToolPath");
            Assert.Single(content.Children);
            Assert.False(tool.IsChecked);
            Assert.True(tool.TryFindResource("AccentTextBrush", window.ActualThemeVariant, out var accent));
            Assert.True(tool.TryFindResource("TextPrimaryBrush", window.ActualThemeVariant, out var primary));
            Assert.True(tool.TryFindResource("TextSecondaryBrush", window.ActualThemeVariant, out var secondary));
            var bodyColor = Assert.IsAssignableFrom<ISolidColorBrush>(primary).Color;
            var restingColor = Assert.IsAssignableFrom<ISolidColorBrush>(secondary).Color;
            tool.Transitions = null;
            AssertForeground(restingColor);

            vm.ActiveTool = EditorTool.Step;
            Dispatcher.UIThread.RunJobs();
            Assert.True(tool.IsChecked);
            AssertForeground(bodyColor);
            Assert.NotEqual(Assert.IsAssignableFrom<ISolidColorBrush>(accent).Color, bodyColor);

            window.MouseMove(tool.TranslatePoint(new Point(18, 20), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.True(tool.IsPointerOver);
            AssertForeground(bodyColor);

            void AssertForeground(Color expected)
            {
                Assert.Equal(expected, Assert.IsAssignableFrom<ISolidColorBrush>(tool.Foreground).Color);
                Assert.Equal(expected, Assert.IsAssignableFrom<ISolidColorBrush>(icon.Foreground).Color);
            }
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public void RailShortcutBadgeIsHiddenAndTooltipShowsHotkey()
    {
        var window = new EditorWindow(new ImageEditorOptions());
        try
        {
            window.LoadImage(new SKBitmap(32, 32));
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var tool = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                button => button.Tag is EditorTool.Select);
            var neighbor = Assert.Single(window.GetVisualDescendants().OfType<ToggleButton>(),
                button => button.Tag is EditorTool.Rectangle);
            // 快捷键角标不常驻：工具按钮里只有图标，悬停前后都不出现按键文字。
            NoBadge(tool);
            NoBadge(neighbor);

            window.MouseMove(tool.TranslatePoint(new Point(18, 20), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.True(tool.IsPointerOver);
            NoBadge(tool);

            ToolTip.SetIsOpen(tool, true);
            Dispatcher.UIThread.RunJobs();
            var tip = Assert.IsType<ToolTip>(ToolTip.GetTip(tool));
            var description = Assert.IsType<ToolDescription>(tip.Content);
            var lines = description.GetVisualDescendants().OfType<TextBlock>().ToArray();
            Assert.True(ToolTip.GetIsOpen(tool));
            Assert.Equal(280, tip.MaxWidth);
            Assert.Collection(lines,
                title =>
                {
                    Assert.Equal(string.Format(Strings.ToolTip_TitleWithHotkey, Strings.ToolTip_Select_Title, Key.V), title.Text);
                    Assert.Equal(13, title.FontSize);
                    Assert.Equal(FontWeight.Bold, title.FontWeight);
                },
                detail =>
                {
                    Assert.Equal(Strings.ToolTip_Select_Description, detail.Text);
                    Assert.Equal(12, detail.FontSize);
                    Assert.Single(detail.TextLayout.TextLines);
                });
            ToolTip.SetIsOpen(tool, false);

            window.MouseMove(neighbor.TranslatePoint(new Point(18, 20), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.False(tool.IsPointerOver);
            NoBadge(tool);
            NoBadge(neighbor);

            var model = Assert.IsType<MainViewModel>(window.DataContext);
            // 提示仍带快捷键：ShowShortcut 继续控制提示标题里的按键。
            Assert.All(model.ToolItems, item => Assert.True(item.ShowShortcut));

            static void NoBadge(ToggleButton button) =>
                Assert.Empty(Assert.IsType<Grid>(button.Content).Children.OfType<Border>());
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    [AvaloniaFact]
    public void SharedResourcesAndControlsLoadInBothThemeVariants()
    {
        var application = Application.Current!;
        var previousTheme = application.RequestedThemeVariant;
        var editor = new EditorWindow();
        var browser = new BrowserWindow();
        try
        {
            browser.Show();
            editor.Show();
            foreach (var (theme, background) in new[]
            {
                (ThemeVariant.Dark, Color.Parse("#181B20")),
                (ThemeVariant.Light, Color.Parse("#F2F4F8"))
            })
            {
                application.RequestedThemeVariant = theme;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(theme, browser.ActualThemeVariant);
                Assert.Equal(theme, editor.ActualThemeVariant);
                var view = Assert.IsType<EditorView>(editor.FindControl<EditorView>("EditorViewControl"));
                Assert.True(view.TryFindResource("AppBackgroundBrush", theme, out var surface));
                Assert.Equal(background, Assert.IsAssignableFrom<ISolidColorBrush>(surface).Color);
                Assert.Equal(background, Assert.IsAssignableFrom<ISolidColorBrush>(browser.Background).Color);
                Assert.Equal(background, Assert.IsAssignableFrom<ISolidColorBrush>(editor.Background).Color);
                Assert.True(view.TryFindResource("AccentBrush", theme, out var accent));
                Assert.Equal(Color.Parse("#2F6FE4"), Assert.IsAssignableFrom<ISolidColorBrush>(accent).Color);
                Assert.True(view.TryFindResource("CheckerBrush", theme, out var checker));
                Assert.IsType<DrawingBrush>(checker);
                Assert.True(view.TryFindResource("ShadowDialog", theme, out var shadow));
                Assert.IsType<BoxShadows>(shadow);
                Assert.True(view.TryFindResource("Icon_Folder", theme, out var folderIcon));
                Assert.IsType<StreamGeometry>(folderIcon);
                foreach (string key in new[]
                {
                    "ToggleSwitchContainerBackgroundPointerOver", "ToggleSwitchContainerBackgroundPressed",
                    "ToggleSwitchFillOffPointerOver", "ToggleSwitchFillOffPressed",
                    "ToggleSwitchKnobFillOffPointerOver", "ToggleSwitchKnobFillOffPressed",
                    "ToggleSwitchStrokeOffPointerOver", "ToggleSwitchStrokeOffPressed"
                })
                    Assert.True(view.TryFindResource(key, theme, out _), key);
                Assert.Contains(view.GetVisualDescendants(), control => control is ToggleButton { Tag: EditorTool.Rectangle });
                Assert.NotNull(browser.FindControl<Button>("PreviewToggle"));
            }
        }
        finally
        {
            editor.CloseAfterApproval();
            browser.Close();
            application.RequestedThemeVariant = previousTheme;
        }
    }

    [Fact]
    public void LocalizationResourcesAndConvertersResolveChinese()
    {
        var neutral = typeof(Strings).Assembly.GetCustomAttribute<NeutralResourcesLanguageAttribute>();
        Assert.NotNull(neutral);
        Assert.Equal("zh-CN", neutral.CultureName);

        var stringProps = typeof(Strings).GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(prop => prop.PropertyType == typeof(string))
            .ToArray();
        Assert.True(stringProps.Length >= 150);
        foreach (var prop in stringProps)
        {
            string? value = (string?)prop.GetValue(null);
            Assert.False(string.IsNullOrWhiteSpace(value), $"Strings.{prop.Name} 为空。");
        }

        Assert.Equal(ProductInfo.Name, Strings.Application_Name);
        Assert.Equal("打开图片", Strings.EditorView_OpenImage);
        Assert.Equal("数字", StepTypeDisplayConverter.Instance.Convert(StepType.Numeric, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Equal("实线", new BorderStyleDisplayConverter().Convert(BorderStyle.Solid, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Equal("经典", ArrowStyleDisplayNameConverter.Instance.Convert(ArrowStyle.Classic, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Equal("双箭头", ArrowStyleDisplayNameConverter.Instance.Convert(ArrowStyle.Double, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Equal("直线", ArrowStyleDisplayNameConverter.Instance.Convert(ArrowStyle.Line, typeof(string), null, CultureInfo.CurrentCulture));
        Assert.Equal("居中", TextHorizontalAlignmentHelper.GetDisplayName(TextHorizontalAlignment.Center));
    }
}
