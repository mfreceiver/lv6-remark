using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.App;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Presentation.Settings;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Tests.Editor;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

/// <summary>用桌面组合根、真实画布与 TIFF 文件验证文档生命周期。</summary>
public sealed partial class DesktopPersistenceTests
{
    [AvaloniaFact]
    public async Task DrawingHighlightAfterRectanglePreservesLayerOrderAndSaves()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("drawing.png");
        await app.StartAsync(source);
        app.Draw(EditorTool.Rectangle, new Point(9, 9), new Point(43, 35));
        app.Draw(EditorTool.Highlight, new Point(25, 16), new Point(55, 40));

        var status = app.Editor.FindControl<TextBlock>("ImageStatus")!;
        Assert.Equal(string.Format(Strings.EditorStatus_Image, 64, 48, 1.0), status.Text);
        Assert.Equal(source, app.Editor.Model.ImageFilePath);
        var annotations = app.Core.Annotations;
        Assert.Collection(annotations, a => Assert.IsType<RectangleAnnotation>(a),
            a => Assert.IsType<HighlightAnnotation>(a));
        var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
        Assert.Equal(annotations, canvas.Children.Select(child => Assert.IsAssignableFrom<Annotation>(child.Tag)));
        var sourcePixels = PixelBridge.FromBitmap(app.Core.SourceImage!);
        var capture = app.Editor.Workspace.CaptureDocumentComposite(sourcePixels, annotations, app.Ct);

        await app.SaveWithKeyboardAsync();

        var saved = ReadProject(Path.ChangeExtension(source, ".ftif"));
        Assert.Equal(capture.ComputeSha256(), saved.Composite!.ComputeSha256());
        var trace = ReadTrace(saved);
        Assert.Equal("lv6-remark", trace.Header.App);
        Assert.Equal(annotations.Select(a => a.Id), trace.Annotations.Select(a => a.Id));
    }

    [AvaloniaFact]
    public async Task SettingsPanelPersistsAndAppliesExportQualityAndStartupFolder()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("quality.png");
        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Red));
        var model = app.Editor.Model;
        var toolbar = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var toggle = toolbar.FindControl<Button>("ToggleSidebarButton")!;
        var sidebar = app.Editor.Workspace.FindControl<Border>("RightSidebar")!;
        sidebar.Transitions = null;
        Dispatcher.UIThread.RunJobs();
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.Equal(252, sidebar.Bounds.Width);
        Assert.Equal(40, toggle.Bounds.Width);
        Assert.DoesNotContain(toolbar.GetVisualDescendants().OfType<Button>(), button =>
            button.Content is AppIcon icon && icon.Data == EditorIcons.GetGeometry("Icon_Settings"));
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(model.PropertyPanelCollapsed);
        var before = toggle.Bounds.X;
        model.OpenOptionsPanelCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(toggle.IsEffectivelyVisible);
        Assert.False(toggle.IsEffectivelyEnabled);
        Assert.Equal(before, toggle.Bounds.X);
        Assert.Equal(252, sidebar.Bounds.Width);

        var panel = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<SettingsPanel>());
        var quality = panel.FindControl<NumericUpDown>("JpegQualityInput")!;
        var quickFormat = panel.FindControl<ComboBox>("QuickExportFormatInput")!;
        var light = panel.FindControl<RadioButton>("LightTheme")!;
        light.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(light.IsChecked);
        Assert.False(model.Options.UseSystemTheme);
        var tool = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>(),
            button => button.Tag is EditorTool.Select);
        // 快捷键角标不再常驻，悬停提示标题仍带按键。
        Assert.Empty(Assert.IsType<Grid>(tool.Content).Children.OfType<Border>());
        var description = Assert.IsType<ToolDescription>(Assert.IsType<ToolTip>(ToolTip.GetTip(tool)).Content);
        Assert.Equal(string.Format(Strings.ToolTip_TitleWithHotkey, Strings.ToolTip_Select_Title, Key.V), description.Title);
        Assert.Equal(0, quickFormat.SelectedIndex);
        Assert.Equal(90m, quality.Value);

        quickFormat.SelectedIndex = 1;
        Assert.Equal(ExportFormat.Png, model.QuickExportFormat);
        quality.SetCurrentValue(NumericUpDown.ValueProperty, 100m);
        string high = Path.Combine(app.Root, "high.jpg");
        app.Dialogs.Targets.Enqueue(new SaveTarget(high, SaveFormat.Jpeg));
        await model.SaveAsCommand.ExecuteAsync(null);

        quickFormat.SelectedIndex = 2;
        Assert.Equal(ExportFormat.Jpeg, model.QuickExportFormat);
        quality.SetCurrentValue(NumericUpDown.ValueProperty, 5m);
        Assert.Equal(5, model.ExportJpegQuality);
        string low = Path.Combine(app.Root, "low.jpg");
        app.Dialogs.Targets.Enqueue(new SaveTarget(low, SaveFormat.Jpeg));
        await model.SaveAsCommand.ExecuteAsync(null);
        Assert.True(new FileInfo(low).Length < new FileInfo(high).Length);

        var exiting = app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        await app.ClickDialogAsync(Strings.Confirm_DiscardChanges);
        await exiting;
        await app.WaitForExitAsync();
        var saved = await app.OpenSettings().LoadAsync(app.Ct);
        Assert.Equal(5, saved.Export.JpegQuality);
        Assert.Equal(ExportFormat.Jpeg, saved.Export.QuickFormat);
        Assert.Equal(app.Root, saved.Files.LastFolder);
        Assert.True(saved.Windows.PropertyPanelCollapsed);
        Assert.Equal(ThemeMode.Light, saved.Theme.Mode);

        await app.StartAsync(null, reuseSavedSettings: true);
        Assert.Equal(5, app.Editor.Model.ExportJpegQuality);
        Assert.Equal(ExportFormat.Jpeg, app.Editor.Model.QuickExportFormat);
        Assert.True(app.Editor.Model.PropertyPanelCollapsed);
    }

    [AvaloniaFact]
    public async Task BrowserSettingsCycleAndPersistAllThemeModes()
    {
        var application = Application.Current!;
        var previousTheme = application.RequestedThemeVariant;
        try
        {
            await using var app = new DesktopFixture();
            await app.StartAsync(null);
            var gear = app.Browser.FindControl<Button>("SettingsToggle")!;
            Assert.True(gear.IsEnabled);
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var panel = Assert.Single(app.Browser.GetVisualDescendants().OfType<SettingsPanel>());
            Assert.True(panel.IsEffectivelyVisible);
            Assert.True(panel.FindControl<RadioButton>("SystemTheme")!.IsChecked);

            var store = app.OpenSettings();
            foreach (var (name, variant, mode) in new[]
            {
                ("LightTheme", ThemeVariant.Light, ThemeMode.Light),
                ("DarkTheme", ThemeVariant.Dark, ThemeMode.Dark),
                ("SystemTheme", ThemeVariant.Default, ThemeMode.System)
            })
            {
                var option = panel.FindControl<RadioButton>(name)!;
                option.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(option.IsChecked);
                Assert.Equal(variant, application.RequestedThemeVariant);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                while ((await store.LoadAsync(timeout.Token)).Theme.Mode != mode)
                    await Task.Delay(20, timeout.Token);
            }

            await app.Windows.EnqueueAsync(NavigationReason.Exit, null);
            await app.WaitForExitAsync();
            application.RequestedThemeVariant = ThemeVariant.Dark;
            await app.StartAsync(null, reuseSavedSettings: true);
            Assert.Equal(ThemeVariant.Default, application.RequestedThemeVariant);
            Assert.True(app.Editor.Model.Options.UseSystemTheme);
        }
        finally
        {
            application.RequestedThemeVariant = previousTheme;
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupRestoresTheLastFolderOrFallsBackWhenItIsMissing(bool folderExists)
    {
        await using var app = new DesktopFixture();
        await app.OpenSettings().SaveAsync(new AppSettings
        {
            Files = new FileSettings
            {
                LastFolder = folderExists ? app.Root : Path.Combine(app.Root, "missing")
            }
        }, app.Ct);
        await app.StartAsync(null, reuseSavedSettings: true);

        Assert.True(app.Browser.IsVisible);
        Assert.True(app.Browser.Generation > 0);
    }

    [AvaloniaFact]
    public async Task D85_D86_D88_AnnotationListReordersAndSharesSidebarState()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("layers.png");
        await app.StartAsync(source);
        var panel = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!;
        var rows = panel.FindControl<StackPanel>("Rows")!;
        var count = panel.FindControl<TextBlock>("AnnotationCountText")!;
        Assert.Equal("（0）", count.Text);

        var lower = Rectangle(SKColors.Red);
        var middle = Rectangle(SKColors.Lime);
        var upper = Rectangle(SKColors.Blue);
        app.SetAnnotations(lower, middle, upper);
        Assert.Equal("（3）", count.Text);
        AssertOrder(lower.Id, middle.Id, upper.Id);
        var lowerRow = Assert.IsType<Border>(rows.Children[2]);
        var lowerContent = Assert.IsType<Grid>(lowerRow.Child);
        var select = Assert.IsType<Avalonia.Controls.Primitives.ToggleButton>(lowerContent.Children[1]);
        select.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(lower.Id, app.Core.SelectedAnnotation?.Id);

        var grip = Assert.IsType<Border>(lowerContent.Children[0]);
        var indicator = panel.FindControl<Border>("InsertionIndicator")!;
        var point = grip.TranslatePoint(new Rect(grip.Bounds.Size).Center, app.Editor)!.Value;
        var viewport = panel.FindControl<Grid>("ListViewport")!;
        var targetY = rows.Children[0].TranslatePoint(new Point(0, 3), app.Editor)!.Value.Y;
        var target = new Point(viewport.TranslatePoint(default, app.Editor)!.Value.X - 12, targetY);
        app.Editor.MouseDown(point, MouseButton.Left);
        app.Editor.MouseMove(target, RawInputModifiers.LeftMouseButton);
        Assert.True(indicator.IsVisible);
        var scroll = panel.FindControl<ScrollViewer>("RowScrollViewer")!;
        var offset = scroll.Offset;
        double zoom = app.Editor.Model.Zoom;
        app.Editor.MouseWheel(target, new Vector(0, -1), RawInputModifiers.Control | RawInputModifiers.LeftMouseButton);
        Assert.Equal(offset, scroll.Offset);
        Assert.Equal(zoom, app.Editor.Model.Zoom);
        AssertOrder(lower.Id, middle.Id, upper.Id);
        Assert.False(app.Core.CanUndo);
        app.Editor.MouseUp(target, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(indicator.IsVisible);
        AssertOrder(middle.Id, upper.Id, lower.Id);
        Assert.Equal(lower.Id, app.Core.SelectedAnnotation?.Id);

        app.Core.Undo();
        Dispatcher.UIThread.RunJobs();
        AssertOrder(lower.Id, middle.Id, upper.Id);
        Assert.False(app.Core.CanUndo);
        app.Core.Redo();
        Dispatcher.UIThread.RunJobs();
        AssertOrder(middle.Id, upper.Id, lower.Id);

        Assert.True(select.Focus());
        app.Editor.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, "");
        Dispatcher.UIThread.RunJobs();
        AssertOrder(middle.Id, lower.Id, upper.Id);
        Assert.True(select.IsFocused);
        app.Editor.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, "");
        Dispatcher.UIThread.RunJobs();
        AssertOrder(middle.Id, upper.Id, lower.Id);

        // 拖出清单再松手会取消，插入线随捕获一起清除。
        point = grip.TranslatePoint(new Rect(grip.Bounds.Size).Center, app.Editor)!.Value;
        target = rows.Children[2].TranslatePoint(new Point(grip.Bounds.Width / 2, 25), app.Editor)!.Value;
        app.Editor.MouseDown(point, MouseButton.Left);
        app.Editor.MouseMove(target, RawInputModifiers.LeftMouseButton);
        Assert.True(indicator.IsVisible);
        var outside = new Point(100, 100);
        app.Editor.MouseMove(outside, RawInputModifiers.LeftMouseButton);
        app.Editor.MouseUp(outside, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.False(indicator.IsVisible);
        AssertOrder(middle.Id, upper.Id, lower.Id);

        var splitter = app.Editor.Workspace.FindControl<GridSplitter>("AnnotationListSplitter")!;
        var start = splitter.TranslatePoint(new Rect(splitter.Bounds.Size).Center, app.Editor)!.Value;
        var end = start + new Point(0, -40);
        double ratio = app.Editor.Model.Options.AnnotationListRatio;
        app.Editor.MouseDown(start, MouseButton.Left);
        app.Editor.MouseMove(end, RawInputModifiers.LeftMouseButton);
        app.Editor.MouseUp(end, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(app.Editor.Model.Options.AnnotationListRatio > ratio);

        var toolbar = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var properties = toolbar.AnnotationToolbar.FindControl<Border>("PropertyPanelSurface")!;
        var sidebar = app.Editor.Workspace.FindControl<Border>("RightSidebar")!;
        Assert.True(sidebar.IsVisualAncestorOf(properties));
        Assert.True(sidebar.IsVisualAncestorOf(panel));
        var toggle = toolbar.FindControl<Button>("ToggleSidebarButton")!;
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var sidebarTimeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        sidebarTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (sidebar.Classes.Contains("open"))
            await Task.Delay(10, sidebarTimeout.Token);
        app.Editor.UpdateLayout();
        Assert.Equal(0, sidebar.Bounds.Width);
        Assert.False(properties.IsEffectivelyVisible);
        Assert.False(panel.IsEffectivelyVisible);
        Assert.False(splitter.IsEffectivelyVisible);
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(properties.IsEffectivelyVisible);
        Assert.True(panel.IsEffectivelyVisible);
        Assert.True(splitter.IsEffectivelyVisible);
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        await app.SaveWithKeyboardAsync();
        var saved = ReadProject(Path.ChangeExtension(source, ".ftif"));
        Assert.Equal(new[] { middle.Id, upper.Id, lower.Id }, ReadTrace(saved).Annotations.Select(annotation => annotation.Id));
        await app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        await app.WaitForExitAsync();
        var settings = await app.OpenSettings().LoadAsync(app.Ct);
        Assert.True(settings.Windows.PropertyPanelCollapsed);
        Assert.Equal(app.Editor.Model.Options.AnnotationListRatio, settings.Windows.AnnotationListRatio);

        await app.StartAsync(Path.ChangeExtension(source, ".ftif"), reuseSavedSettings: true);
        var reloadedSidebar = app.Editor.Workspace.FindControl<Border>("RightSidebar")!;
        Assert.Equal(0, reloadedSidebar.Bounds.Width);
        Assert.Equal(settings.Windows.AnnotationListRatio, app.Editor.Model.Options.AnnotationListRatio);

        void AssertOrder(params Guid[] backToFront)
        {
            Assert.Equal(backToFront, app.Core.Annotations.Select(annotation => annotation.Id));
            Assert.Equal(Enumerable.Range(0, backToFront.Length), app.Core.Annotations.Select(annotation => annotation.ZIndex));
            Assert.Equal(backToFront.Reverse(), rows.Children.Select(row => Assert.IsType<Guid>(row.Tag)));
            var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
            Assert.Equal(app.Core.Annotations, canvas.Children.Select(visual => Assert.IsAssignableFrom<Annotation>(visual.Tag)));
        }
    }

    [Fact]
    public void D67_TraceFlagsRoundTripAndOldTracesDefaultToVisibleAndUnlocked()
    {
        var trace = new TraceSerializer();
        var canvas = new TraceCanvas(64, 64);
        var annotation = Rectangle(SKColors.Red);
        annotation.IsVisible = false;
        annotation.IsLocked = true;
        byte[] bytes = PersistenceFixture.Trace(canvas.Width, canvas.Height, [annotation]);
        var current = Assert.Single(trace.Deserialize(bytes, canvas, Limits).Annotations);
        Assert.False(current.IsVisible);
        Assert.True(current.IsLocked);

        var legacy = Encoding.UTF8.GetString(bytes)
            .Replace("\"isVisible\":false,", "", StringComparison.Ordinal)
            .Replace("\"isLocked\":true,", "", StringComparison.Ordinal);
        var restored = Assert.Single(trace.Deserialize(Encoding.UTF8.GetBytes(legacy), canvas, Limits).Annotations);
        Assert.True(restored.IsVisible);
        Assert.False(restored.IsLocked);
    }

    [AvaloniaFact]
    public async Task D67_HideLockUndoAndReopenUseTheSameCanvasAndExport()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("flags.png", transparent: true);
        await app.StartAsync(source);
        var hidden = Rectangle(SKColors.Red);
        hidden.EndPoint = new(25, 29);
        var locked = Rectangle(SKColors.Blue);
        locked.StartPoint = new(32, 8);
        var selectable = Rectangle(SKColors.Lime);
        selectable.StartPoint = new(49, 8);
        selectable.EndPoint = new(59, 29);
        var effect = new PixelateAnnotation { StartPoint = new(32, 8), EndPoint = new(46, 37), Amount = 4 };
        app.SetAnnotations(hidden, locked, selectable, effect);
        app.Editor.Model.ActiveTool = EditorTool.Select;
        var list = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!;
        var rows = list.FindControl<StackPanel>("Rows")!;
        Button Action(Guid id, int index) =>
            (Button)((Grid)((Border)rows.Children.Single(row => Equals(row.Tag, id))).Child!).Children[index];
        void ClickAction(Guid id, int index)
        {
            var button = Action(id, index);
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }
        Annotation Find(Guid id) => app.Core.Annotations.Single(annotation => annotation.Id == id);

        ClickAction(hidden.Id, 1);
        Assert.Equal(hidden.Id, app.Core.SelectedAnnotation?.Id);
        ClickAction(hidden.Id, 2);
        Assert.False(Find(hidden.Id).IsVisible);
        Assert.Null(app.Core.SelectedAnnotation);
        Assert.False(app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!.Children
            .Single(visual => ReferenceEquals(visual.Tag, Find(hidden.Id))).IsVisible);
        Assert.Equal(Strings.AnnotationList_Show, ToolTip.GetTip(Action(hidden.Id, 2)));
        app.Click(17, 17);
        Assert.Null(app.Core.SelectedAnnotation);
        app.Core.Undo();
        Dispatcher.UIThread.RunJobs();
        Assert.True(Find(hidden.Id).IsVisible);
        app.Core.Redo();
        Dispatcher.UIThread.RunJobs();
        Assert.False(Find(hidden.Id).IsVisible);

        ClickAction(effect.Id, 2);
        ClickAction(locked.Id, 1);
        ClickAction(locked.Id, 3);
        Assert.True(Find(locked.Id).IsLocked);
        Assert.Equal(Strings.AnnotationList_Unlock, ToolTip.GetTip(Action(locked.Id, 3)));
        ClickAction(locked.Id, 1);
        Assert.True(((Avalonia.Controls.Primitives.ToggleButton)Action(locked.Id, 1)).IsChecked);
        Assert.Null(app.Core.SelectedAnnotation);
        Assert.Empty(app.Editor.Workspace.FindControl<Canvas>("OverlayCanvas")!.Children);
        Assert.False(Action(locked.Id, 4).IsEnabled);
        Assert.True(Action(locked.Id, 1).Focus());
        app.Editor.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, "");
        Assert.True(Find(locked.Id).IsLocked);
        app.Core.RemoveAnnotation(Find(locked.Id));
        app.Draw(EditorTool.Select, new Point(37, 20), new Point(43, 30));
        Assert.Equal(locked.StartPoint, Find(locked.Id).StartPoint);
        Assert.Null(app.Core.SelectedAnnotation);
        app.Draw(EditorTool.Select, new Point(1, 1), new Point(62, 42));
        Assert.Equal(selectable.Id, app.Core.SelectedAnnotation?.Id);
        app.Core.Undo();
        Dispatcher.UIThread.RunJobs();
        Assert.False(Find(locked.Id).IsLocked);
        app.Core.Redo();
        Dispatcher.UIThread.RunJobs();
        Assert.True(Find(locked.Id).IsLocked);

        await app.SaveWithKeyboardAsync();
        string project = Path.ChangeExtension(source, ".ftif");
        var saved = ReadProject(project);
        var composite = saved.Composite!;
        Assert.Equal((byte)0, Pixel(composite, 17, 17).Alpha);
        Assert.Equal(SKColors.Blue, Pixel(composite, 37, 20));
        Assert.Equal(SKColors.Lime, Pixel(composite, 55, 20));
        var trace = ReadTrace(saved).Annotations.ToDictionary(annotation => annotation.Id);
        Assert.False(trace[hidden.Id].IsVisible);
        Assert.False(trace[effect.Id].IsVisible);
        Assert.True(trace[locked.Id].IsLocked);

        var cancelledCopy = app.Editor.Model.CopyCommand.ExecuteAsync(null);
        await app.ClickDialogAsync(Strings.Output_ReturnToCheck, Strings.Output_HiddenEffectsTitle);
        await cancelledCopy.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        var allowedCopy = app.Editor.Model.CopyCommand.ExecuteAsync(null);
        await app.ClickDialogAsync(Strings.Output_ContinueOutput, Strings.Output_HiddenEffectsTitle);
        await allowedCopy.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        var clipboard = Assert.IsAssignableFrom<IClipboard>(app.Editor.Clipboard);
        var bitmap = await clipboard.TryGetBitmapAsync();
        Assert.NotNull(bitmap);
        using var copied = BitmapConversionHelpers.ToSKBitmap(bitmap);
        Assert.Equal(composite.ComputeSha256(), PixelBridge.FromBitmap(copied, composite.Layout).ComputeSha256());
        var exporter = new BrowserExportService(Limits, new FtifCodec(Limits), new NoQuickExportDialogs());
        var exported = Assert.IsType<SaveOutcome.ExportedOnly>(await exporter.ExportAsync(project, true, 90, app.Ct));
        using (var input = File.OpenRead(exported.Path))
            Assert.Equal(composite.ComputeSha256(), FtifReader.ReadFirstPage(input, new FtifReadOptions(Limits),
                out _, app.Ct).ComputeSha256());

        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        await app.Windows.EnqueueAsync(NavigationReason.OpenFromBrowser, project);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Find(hidden.Id).IsVisible);
        Assert.True(Find(locked.Id).IsLocked);
        ClickAction(locked.Id, 3);
        ClickAction(hidden.Id, 2);
        Assert.False(Find(locked.Id).IsLocked);
        Assert.True(Find(hidden.Id).IsVisible);
    }

    private sealed class NoQuickExportDialogs : IBrowserExportDialogs
    {
        public Task<SaveTarget?> PickTargetAsync(string suggestedPath, CancellationToken ct) =>
            throw new InvalidOperationException();

        public Task<bool> ConfirmOverwriteAsync(string path, CancellationToken ct) =>
            throw new InvalidOperationException();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task D63_StandaloneWindowConfirmsAndStaysOnSaveFailure(bool failSave)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("standalone.png");
        string next = app.WriteRaster("standalone-next.png");
        string target = Path.ChangeExtension(source, ".ftif");
        var window = new EditorWindow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        async Task WaitForAsync(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, timeout.Token);
        }
        async Task ChooseAsync(string label, string title)
        {
            await WaitForAsync(() => window.OwnedWindows.Any(dialog => dialog.IsVisible));
            var dialog = Assert.Single(window.OwnedWindows, dialog => dialog.IsVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == title);
            Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(label, button.Content))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForAsync(() => !dialog.IsVisible);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Model.RequestLoadRecentFile(source);
            await WaitForAsync(() => window.Model.HasPreviewImage);
            var red = Rectangle(SKColors.Red);
            window.Workspace.RestoreAnnotations([red]);
            Dispatcher.UIThread.RunJobs();
            window.Model.RequestLoadRecentFile(next);
            await ChooseAsync(Strings.Confirm_Cancel, Strings.LeaveDocument_Title);
            Assert.Equal(source, window.Model.ImageFilePath);
            Assert.Equal(red.Id, Assert.Single(window.Workspace.EditorCore.Annotations).Id);

            window.Close();
            await ChooseAsync(Strings.Confirm_Cancel, Strings.LeaveDocument_Title);
            Assert.True(window.IsVisible);
            Assert.False(File.Exists(target));

            if (failSave) Directory.CreateDirectory(target);
            window.Close();
            await ChooseAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
            if (failSave)
            {
                await ChooseAsync("确定", Strings.LeaveDocument_ErrorTitle);
                Assert.True(window.IsVisible);
                Assert.Equal(source, window.Model.ImageFilePath);
                Assert.True(window.Model.IsDirty);
                Assert.Equal(red.Id, Assert.Single(window.Workspace.EditorCore.Annotations).Id);
                window.Close();
                await ChooseAsync(Strings.Confirm_DiscardChanges, Strings.LeaveDocument_Title);
            }

            await WaitForAsync(() => !window.IsVisible);
            if (!failSave)
                Assert.Equal(red.Id, Assert.Single(ReadTrace(ReadProject(target)).Annotations).Id);
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray())
                dialog.Close();
            if (window.IsVisible)
                window.CloseAfterApproval();
        }
    }

    [AvaloniaTheory]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".bmp")]
    [InlineData(".tif")]
    public async Task I1_ImportUpgradeReopenDeleteAndSaveKeepTheBase(string extension)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("原图" + extension);
        byte[] sourceBytes = File.ReadAllBytes(source);
        await app.StartAsync(source);
        Assert.True(app.Editor.IsVisible);
        Assert.False(app.Browser.IsVisible);
        var lower = Rectangle(SKColors.Red);
        var upper = Rectangle(SKColors.Blue);
        var baseHash = app.SourceHash();
        Assert.True(app.Core.SourceImage!.IsImmutable);
        app.SetAnnotations(lower, upper);
        Assert.True(app.Editor.Model.IsDirty);

        var toolbar = Assert.Single(app.Editor.Workspace.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
        var save = toolbar.FindControl<Button>("SaveImageButton")!;
        var dirtyDot = Assert.Single(toolbar.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>(),
            dot => dot.Classes.Contains("dirty-dot"));
        Assert.True(save.IsEnabled);
        Assert.Contains("save-dirty", save.Classes);
        Assert.True(dirtyDot.IsEffectivelyVisible);

        await app.SaveWithKeyboardAsync();
        string project = Path.ChangeExtension(source, ".ftif");
        Assert.Equal(project, app.Editor.Model.ImageFilePath);
        Assert.False(app.Editor.Model.IsDirty);
        Assert.DoesNotContain("save-dirty", save.Classes);
        Assert.False(dirtyDot.IsEffectivelyVisible);
        Assert.Equal(baseHash, ReadProject(project).BaseImage!.ComputeSha256());
        Assert.Equal(1, app.Dialogs.Upgrades);

        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.True(app.Browser.IsVisible);
        Assert.False(app.Editor.IsVisible);
        Assert.Null(app.Core.SourceImage);
        Assert.Equal(project, app.Browser.SelectedPath);

        await app.Browser.SelectTileAsync(project, edit: true);
        Assert.Equal(new[] { lower.Id, upper.Id }, app.Core.Annotations.Select(annotation => annotation.Id));
        Assert.False(app.Core.CanUndo);
        app.Editor.Model.ActiveTool = EditorTool.Select;
        app.Click(27, 24);
        app.Click(27, 24);
        Assert.Equal(lower.Id, app.Core.SelectedAnnotation?.Id);
        app.Editor.Model.DeleteSelectedCommand.Execute(null);
        await app.SaveWithKeyboardAsync();

        var saved = ReadProject(project);
        Assert.Equal(upper.Id, Assert.Single(ReadTrace(saved).Annotations).Id);
        Assert.Equal(baseHash, app.SourceHash());
        Assert.Equal(baseHash, saved.BaseImage!.ComputeSha256());
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
        Assert.Equal(1, app.Dialogs.Upgrades);
        Assert.Equal(0, app.Dialogs.OverwriteCount);

        await app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null);
        Assert.True(app.Browser.IsVisible);
        Assert.False(app.Exited);
    }

    [AvaloniaFact]
    public async Task UpgradingIntoAnotherFolderRetargetsBrowserAndKeepsTheImportProtected()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("original.png");
        byte[] sourceBytes = File.ReadAllBytes(source);
        string folder = Directory.CreateDirectory(Path.Combine(app.Root, "其他目录")).FullName;
        string project = Path.Combine(folder, "工程.ftif");
        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Red));
        app.Dialogs.Upgrade = SaveDecision.SaveAs;
        app.Dialogs.Targets.Enqueue(new SaveTarget(project, SaveFormat.Ftif));
        await app.SaveWithKeyboardAsync();

        Assert.Equal(project, app.Editor.Model.ImageFilePath);
        Assert.Equal(project, app.Editor.Model.RecentImageFiles[0]);
        Assert.Single(ReadTrace(ReadProject(project)).Annotations);

        app.Dialogs.Targets.Enqueue(new SaveTarget(source, SaveFormat.Png));
        await app.Editor.Model.SaveAsCommand.ExecuteAsync(null);
        Assert.Equal(1, app.Dialogs.Protections);
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));

        await app.Windows.EnqueueAsync(NavigationReason.ReturnToBrowser, null);
        Assert.Equal(project, app.Browser.SelectedPath);
        Assert.True(app.Browser.IsVisible);
    }

    [AvaloniaFact]
    public async Task I2_TrajectoryArrayAndCompositeFollowTheSameLayerOrder()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("layers.png");
        await app.StartAsync(source);
        var red = Rectangle(SKColors.Red);
        var blue = Rectangle(SKColors.Blue);
        red.ZIndex = 99;
        blue.ZIndex = -99;
        app.SetAnnotations(red, blue);
        app.Core.Select(app.Core.Annotations[0]);
        app.Core.BringToFront();
        await app.SaveWithKeyboardAsync();

        var saved = ReadProject(Path.ChangeExtension(source, ".ftif"));
        Assert.Equal(new[] { blue.Id, red.Id }, ReadTrace(saved).Annotations.Select(annotation => annotation.Id));
        Assert.Equal(SKColors.Red, Pixel(saved.Composite!, 27, 24));
    }

    [AvaloniaFact]
    public async Task LegacyProjectCanSaveAfterListEditsAndHistory()
    {
        await using var app = new DesktopFixture();
        const int width = 64, height = 48;
        string project = Path.Combine(app.Root, "legacy.ftif");
        var red = Rectangle(SKColors.Red);
        var blue = Rectangle(SKColors.Blue);
        var pixels = new PixelBuffer(width, height, PixelLayout.Rgb24, new byte[width * height * 3]);
        var legacy = JsonNode.Parse(PersistenceFixture.Trace(width, height, [red, blue]))!;
        legacy["app"] = "lv6-remark 0.1.0";
        legacy["source"]!["pixelFormat"] = "RGB24";
        foreach (var item in legacy["annotations"]!.AsArray())
        {
            item!.AsObject().Remove("isVisible");
            item.AsObject().Remove("isLocked");
        }
        using (var file = File.Create(project))
        {
            var legacyDocument = new FtifDocument(pixels, pixels, pixels, Encoding.UTF8.GetBytes(legacy.ToJsonString()),
                PersistenceFixture.DefaultDpi, "0.1.0");
            new FtifCodec(Limits).Write(file, legacyDocument, app.Ct);
        }

        await app.StartAsync(project);
        Assert.All(app.Core.Annotations, annotation =>
        {
            Assert.True(annotation.IsVisible);
            Assert.False(annotation.IsLocked);
        });
        app.Draw(EditorTool.Ellipse, new Point(50, 10), new Point(61, 30));
        Guid added = app.Core.Annotations[^1].Id;
        var panel = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!;
        var rows = panel.FindControl<StackPanel>("Rows")!;

        Reorder(red, up: true);
        Assert.Equal(new[] { blue.Id, red.Id, added }, app.Core.Annotations.Select(a => a.Id));
        Reorder(red, up: false);
        Assert.Equal(new[] { red.Id, blue.Id, added }, app.Core.Annotations.Select(a => a.Id));
        Reorder(red, up: true);
        ClickAction(blue.Id, Strings.AnnotationList_Hide);
        ClickAction(red.Id, Strings.AnnotationList_Lock);
        ClickAction(added, Strings.AnnotationList_Delete);
        app.Core.Undo();
        Assert.Contains(app.Core.Annotations, a => a.Id == added);
        app.Core.Redo();
        Assert.DoesNotContain(app.Core.Annotations, a => a.Id == added);
        await app.SaveWithKeyboardAsync();

        Assert.False(app.Editor.Model.IsDirty);
        var saved = ReadProject(project);
        var trace = ReadTrace(saved);
        Assert.Equal("lv6-remark 0.1.0", trace.Header.App);
        Assert.Equal(new[] { blue.Id, red.Id }, trace.Annotations.Select(a => a.Id));
        Assert.False(trace.Annotations[0].IsVisible);
        Assert.True(trace.Annotations[1].IsLocked);
        Assert.Equal(pixels.ComputeSha256(), saved.BaseImage!.ComputeSha256());
        Assert.Equal(SKColors.Red, Pixel(saved.Composite!, 27, 24));

        // D85 之后清单行 = [拖拽手柄, 选择, 显隐, 锁定, 删除]，按提示文案定位动作按钮。
        void ClickAction(Guid id, string toolTip)
        {
            var rowBorder = Assert.IsType<Border>(Assert.Single(rows.Children, control => Equals(control.Tag, id)));
            var row = Assert.IsType<Grid>(rowBorder.Child);
            var button = Assert.IsType<Button>(Assert.Single(row.Children, control =>
                control is Button { Content: not null } && Equals(ToolTip.GetTip(control), toolTip)));
            Assert.True(button.IsEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        void Reorder(Annotation annotation, bool up)
        {
            var row = Assert.IsType<Border>(Assert.Single(rows.Children, item => Equals(item.Tag, annotation.Id)));
            ReorderThroughList(app.Editor, Assert.IsType<Grid>(row.Child), up);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task I3_PastedObjectGetsNewIdentityAndUndoRestoresSavedRevision()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("identity.png");
        await app.StartAsync(source);
        var red = Rectangle(SKColors.Red);
        app.SetAnnotations(red);
        await app.SaveWithKeyboardAsync();

        app.Editor.Model.ActiveTool = EditorTool.Select;
        app.Click(24, 24);
        app.Editor.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, "c");
        app.Editor.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
        Assert.Equal(2, app.Core.Annotations.Count);
        Guid copy = app.Core.Annotations[1].Id;
        Assert.NotEqual(red.Id, copy);
        Assert.True(app.Editor.Model.IsDirty);

        app.Editor.Model.UndoCommand.Execute(null);
        Assert.False(app.Editor.Model.IsDirty);
        Assert.Equal(red.Id, Assert.Single(app.Core.Annotations).Id);
        app.Editor.Model.RedoCommand.Execute(null);
        await app.SaveWithKeyboardAsync();

        var saved = ReadProject(Path.ChangeExtension(source, ".ftif"));
        Assert.Equal(new[] { red.Id, copy }, ReadTrace(saved).Annotations.Select(annotation => annotation.Id));
    }

    [AvaloniaFact]
    public async Task I4_ProjectAndFlatExportsUseOriginalCoordinatesAtDifferentZoom()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("transparent.png", transparent: true);
        await app.StartAsync(source);
        var red = Rectangle(SKColors.Red);
        app.SetAnnotations(red);
        app.Editor.Model.ActiveTool = EditorTool.Select;
        app.Click(24, 24);
        app.Editor.Model.Zoom = 2.5;
        int sourceWidth = app.Core.SourceImage!.Width, sourceHeight = app.Core.SourceImage.Height;
        await app.SaveWithKeyboardAsync();
        string project = Path.ChangeExtension(source, ".ftif");
        var saved = ReadProject(project);
        var composite = saved.Composite!;
        Assert.Equal((sourceWidth, sourceHeight), (composite.Width, composite.Height));
        Assert.Equal(SKColors.Transparent.Alpha, Pixel(composite, 0, 0).Alpha);
        Assert.Equal(SKColors.Red, Pixel(composite, 24, 24));
        Assert.Equal(saved.Manifest!.Composite, composite.ComputeSha256());

        app.Editor.Model.Zoom = 0.6;
        await app.Editor.Model.CopyCommand.ExecuteAsync(null);
        var clipboard = Assert.IsAssignableFrom<IClipboard>(app.Editor.Clipboard);
        var copied = await clipboard.TryGetBitmapAsync();
        Assert.NotNull(copied);
        using var copiedPixels = BitmapConversionHelpers.ToSKBitmap(copied);
        Assert.Equal(composite.ComputeSha256(), PixelBridge.FromBitmap(copiedPixels, composite.Layout).ComputeSha256());
        Assert.False(app.Editor.Model.IsDirty);

        foreach (var (extension, format) in new[] { (".tif", SaveFormat.Tiff), (".png", SaveFormat.Png), (".jpg", SaveFormat.Jpeg) })
        {
            string target = Path.Combine(app.Root, "成图" + extension);
            app.Dialogs.Targets.Enqueue(new SaveTarget(target, format));
            await app.Editor.Model.SaveAsCommand.ExecuteAsync(null);
            Assert.Equal(project, app.Editor.Model.ImageFilePath);
            Assert.DoesNotContain(target, app.Editor.Model.RecentImageFiles);
            Assert.False(app.Editor.Model.IsDirty);
            if (format == SaveFormat.Tiff)
            {
                using var input = File.OpenRead(target);
                Assert.Equal(TiffKind.Standard, FtifReader.Probe(input, new FtifReadOptions(Limits)));
                input.Position = 0;
                Assert.Equal(composite.ComputeSha256(),
                    FtifReader.ReadFirstPage(input, new FtifReadOptions(Limits), out _, app.Ct).ComputeSha256());
            }
            else
            {
                using var exported = SKBitmap.Decode(target);
                Assert.NotNull(exported);
                Assert.Equal((sourceWidth, sourceHeight), (exported.Width, exported.Height));
                if (format == SaveFormat.Png)
                    Assert.Equal(composite.ComputeSha256(), PixelBridge.FromBitmap(exported, composite.Layout).ComputeSha256());
                else
                    Assert.True(exported.GetPixel(0, 0).Red >= 245);
            }
        }
    }

    [AvaloniaFact]
    public async Task D63_AllDirtySourcesPromptBeforeLeaving()
    {
        await using var app = new DesktopFixture();
        string first = app.WriteRaster("a.png");
        string second = app.WriteRaster("b.jpg");
        string third = app.WriteRaster("c.tif");
        await app.StartAsync(null);
        Assert.True(app.Browser.IsVisible);
        await app.Browser.SelectTileAsync(first, edit: true);
        app.SetAnnotations(Rectangle(SKColors.Red));
        app.Editor.KeyPress(Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "");
        await app.ClickDialogAsync(Strings.Confirm_DiscardChanges);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null);
        Assert.Equal(second, app.Editor.Model.ImageFilePath);
        Assert.False(File.Exists(Path.ChangeExtension(first, ".ftif")));
        Assert.Empty(app.Core.Annotations);

        var red = Rectangle(SKColors.Red);
        var blue = Rectangle(SKColors.Blue);
        app.SetAnnotations(red);
        await app.SaveWithKeyboardAsync();
        string project = Path.ChangeExtension(second, ".ftif");
        app.SetAnnotations(red, blue);
        var drop = app.Windows.EnqueueAsync(NavigationReason.Drop, third);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await drop;
        Assert.Equal(third, app.Editor.Model.ImageFilePath);
        Assert.Equal(new[] { red.Id, blue.Id }, ReadTrace(ReadProject(project)).Annotations.Select(annotation => annotation.Id));

        app.SetAnnotations(blue);
        app.Editor.Model.RequestLoadRecentFile(project);
        await app.ClickDialogAsync(Strings.Confirm_DiscardChanges);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null);
        Assert.Equal(project, app.Editor.Model.ImageFilePath);
        Assert.False(File.Exists(Path.ChangeExtension(third, ".ftif")));

        app.SetAnnotations(blue);
        var closing = app.Windows.EnqueueAsync(NavigationReason.CloseEditor, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await closing;
        Assert.True(app.Browser.IsVisible);
        Assert.Equal(blue.Id, Assert.Single(ReadTrace(ReadProject(project)).Annotations).Id);

        await app.Windows.EnqueueAsync(NavigationReason.Pipe, project);
        app.SetAnnotations(red);
        var exiting = app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await exiting;
        await app.WaitForExitAsync();
        Assert.True(app.Exited);
        Assert.Equal(red.Id, Assert.Single(ReadTrace(ReadProject(project)).Annotations).Id);
        Assert.Equal(1, app.Dialogs.Upgrades);
    }

    [AvaloniaTheory]
    [InlineData(NavigationReason.ReturnToBrowser, false, false)]
    [InlineData(NavigationReason.ReturnToBrowser, false, true)]
    [InlineData(NavigationReason.ReturnToBrowser, true, false)]
    [InlineData(NavigationReason.ReturnToBrowser, true, true)]
    [InlineData(NavigationReason.CloseEditor, false, false)]
    [InlineData(NavigationReason.CloseEditor, false, true)]
    [InlineData(NavigationReason.CloseEditor, true, false)]
    [InlineData(NavigationReason.CloseEditor, true, true)]
    [InlineData(NavigationReason.Next, false, false)]
    [InlineData(NavigationReason.Next, false, true)]
    [InlineData(NavigationReason.Next, true, false)]
    [InlineData(NavigationReason.Next, true, true)]
    public async Task D63_OnlyDirtyDocumentsPromptOnEveryLeavePath(NavigationReason reason, bool project, bool dirty)
    {
        await using var app = new DesktopFixture();
        string source = project ? Path.Combine(app.Root, "a.png") : app.WriteRaster("a.png");
        string target = Path.ChangeExtension(source, ".ftif");
        string next = app.WriteRaster("b.png");
        if (project)
            File.WriteAllBytes(target, ProjectRecoveryTests.CreateProject(app.Ct));

        await app.StartAsync(null);
        await app.Browser.SelectTileAsync(project ? target : source, edit: true);
        if (dirty)
            app.SetAnnotations(Rectangle(SKColors.Blue));

        Task leaving;
        if (reason == NavigationReason.ReturnToBrowser)
            leaving = app.ClickReturnToBrowserAsync();
        else
        {
            if (reason == NavigationReason.CloseEditor)
                app.Editor.Close();
            else
            {
                Assert.True(app.Editor.Workspace.Focus());
                app.Editor.KeyPress(Key.Right, RawInputModifiers.Control, PhysicalKey.ArrowRight, "");
            }
            leaving = app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null);
        }

        if (dirty)
            await app.ClickDialogAsync(Strings.Confirm_DiscardChanges, Strings.LeaveDocument_Title);
        await leaving.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.DoesNotContain(app.Editor.OwnedWindows, window => window.IsVisible);
        if (reason == NavigationReason.Next)
        {
            Assert.True(app.Editor.IsVisible);
            Assert.Equal(next, app.Editor.Model.ImageFilePath);
        }
        else
        {
            Assert.True(app.Browser.IsVisible);
            Assert.False(app.Editor.IsVisible);
        }
        Assert.Equal(project, File.Exists(target));
    }

    [AvaloniaFact]
    public async Task D63_ReturnToBrowserFromImportCanStayOrUpgradeAndOverwrite()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("original.png");
        byte[] sourceBytes = File.ReadAllBytes(source);
        string target = Path.ChangeExtension(source, ".ftif");
        File.WriteAllBytes(target, "现有文件"u8.ToArray());
        await app.StartAsync(source);
        var latest = Rectangle(SKColors.Red);
        app.SetAnnotations(latest);

        var leaving = app.ClickReturnToBrowserAsync();
        await app.ClickDialogAsync(Strings.Confirm_Cancel, Strings.LeaveDocument_Title);
        await leaving;
        Assert.True(app.Editor.IsVisible);
        Assert.True(app.Editor.Model.IsDirty);
        Assert.Equal(0, app.Dialogs.Upgrades);

        app.Dialogs.Overwrite = SaveDecision.Cancel;
        leaving = app.ClickReturnToBrowserAsync();
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await leaving;
        Assert.True(app.Editor.IsVisible);
        Assert.True(app.Editor.Model.IsDirty);
        Assert.Equal("现有文件", File.ReadAllText(target));

        app.Dialogs.Overwrite = SaveDecision.Proceed;
        leaving = app.ClickReturnToBrowserAsync();
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        await leaving;
        Assert.True(app.Browser.IsVisible);
        Assert.False(app.Editor.IsVisible);
        Assert.Equal(target, app.Browser.SelectedPath);
        Assert.Equal(latest.Id, Assert.Single(ReadTrace(ReadProject(target)).Annotations).Id);
        Assert.Equal(0, app.Dialogs.Upgrades);
        Assert.Equal(2, app.Dialogs.OverwriteCount);
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
    }

    [AvaloniaTheory]
    [InlineData(NavigationReason.CloseEditor, false)]
    [InlineData(NavigationReason.Next, false)]
    [InlineData(NavigationReason.ReturnToBrowser, true)]
    public async Task D63_RealSaveDialogsWriteAfterOneConfirmationOrStayOnFailure(
        NavigationReason reason, bool failSave)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("a.png");
        string next = app.WriteRaster("b.png");
        string target = Path.ChangeExtension(source, ".ftif");
        byte[] sourceBytes = File.ReadAllBytes(source);
        if (failSave)
            Directory.CreateDirectory(target);

        await app.StartAsync(source, useRealSaveDialogs: true);
        var annotation = Rectangle(SKColors.Blue);
        app.SetAnnotations(annotation);

        var leaving = app.Windows.EnqueueAsync(reason, null);
        await app.ClickDialogAsync(Strings.AnnotationToolbar_Save, Strings.LeaveDocument_Title);
        string? failureReason = failSave ? await AcknowledgeSaveFailureAsync(app, Strings.LeaveDocument_ErrorTitle) : null;

        await leaving.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.DoesNotContain(app.Editor.OwnedWindows, window => window.IsVisible);
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
        if (failSave)
        {
            AssertSaveFailureToast(app, target, failureReason!);
            Assert.True(app.Editor.IsVisible);
            Assert.True(app.Editor.Model.IsDirty);
            Assert.Equal(source, app.Editor.Model.ImageFilePath);
            Assert.False(File.Exists(target));
        }
        else
        {
            Assert.Equal(annotation.Id, Assert.Single(ReadTrace(ReadProject(target)).Annotations).Id);
            if (reason == NavigationReason.Next)
                Assert.Equal(next, app.Editor.Model.ImageFilePath);
            else
                Assert.True(app.Exited);
        }
    }

    [AvaloniaFact]
    public async Task D63_ReturnToBrowserCanDiscardAnImportWithoutCreatingAProject()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("original.png");
        await app.StartAsync(source);
        app.SetAnnotations(Rectangle(SKColors.Red));

        var leaving = app.ClickReturnToBrowserAsync();
        await app.ClickDialogAsync(Strings.Confirm_DiscardChanges, Strings.LeaveDocument_Title);
        await leaving;

        Assert.True(app.Browser.IsVisible);
        Assert.False(app.Editor.IsVisible);
        Assert.Equal(source, app.Browser.SelectedPath);
        Assert.False(File.Exists(Path.ChangeExtension(source, ".ftif")));
    }

    /// <summary>目录树的唯一根节点「计算机」；行列表是扁平的，按「不属于任何节点的子项」找根（原先断言 tree.Items 恰好一项）。</summary>
    private static DirectoryTreeItem RootNode(DirectoryTree tree) =>
        Assert.IsType<DirectoryTreeItem>(Assert.Single(tree.Items.Cast<object?>(), item => item is DirectoryTreeItem { Parent: null }));

    [AvaloniaFact]
    public async Task DroppingADescendantOnTheHostedBrowserKeepsTheComputerRootAndLocatesTheDirectory()
    {
        await using var app = new DesktopFixture();
        string directory = Directory.CreateDirectory(Path.Combine(app.Root, "子目录")).FullName;
        await app.StartAsync(null);
        Assert.True(await app.Browser.OpenFolderAsync(directory, app.Ct));
        var tree = app.Browser.FindControl<DirectoryTree>("Folders")!;
        Assert.Null(RootNode(tree).DirectoryPath);

        using var storageFolder = await app.Browser.StorageProvider.TryGetFolderFromPathAsync(directory);
        Assert.NotNull(storageFolder);
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateFile(storageFolder));
        var drop = new DragEventArgs(DragDrop.DropEvent, transfer, app.Browser, new Point(30, 30), KeyModifiers.None);
        app.Browser.RaiseEvent(drop);
        Assert.True(drop.Handled);
        await app.Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (tree.SelectedItem is not DirectoryTreeItem item || item.DirectoryPath != directory)
            await Task.Delay(20, timeout.Token);

        // D60：根始终是「计算机」（虚拟根，无路径），拖放只在树中定位目录。
        var root = RootNode(tree);
        Assert.Null(root.DirectoryPath);
        Assert.True(root.IsExpanded);
        Assert.Equal(directory, Assert.IsType<DirectoryTreeItem>(tree.SelectedItem).DirectoryPath);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAndSwitchPreserveTextAndPreeditUntilTheUserCommits(bool composing)
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("text.png");
        await app.StartAsync(source);
        app.Editor.Model.ActiveTool = EditorTool.Text;
        app.Click(12, 12);
        var canvas = app.Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
        var edit = Assert.Single(canvas.Children.OfType<TextBox>());
        edit.Text = "中文";
        var presenter = Assert.Single(edit.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.TextPresenter>());
        presenter.PreeditText = composing ? "pinyin" : null;
        string next = app.WriteRaster("next.png");
        try
        {
            Assert.True(edit.IsFocused);
            app.Editor.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            await app.Editor.Model.SaveCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            app.Editor.KeyRelease(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            await app.Windows.EnqueueAsync(NavigationReason.OpenFile, next).WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
            Assert.Equal(source, app.Editor.Model.ImageFilePath);
            AssertSaveBlockedToast(app.Editor.Model, Strings.Save_ActiveEdit);
            app.Editor.Model.Toast.Dismiss();
            Assert.Equal(Strings.Save_ActiveEdit, app.Editor.Model.NotificationMessage);
            Assert.Empty(app.Editor.OwnedWindows);
            Assert.Equal(0, app.Dialogs.Upgrades);
            Assert.True(edit.IsFocused);
            Assert.Equal("中文", edit.Text);
            Assert.Equal(composing ? "pinyin" : null, presenter.PreeditText);
            Assert.Empty(app.Core.Annotations);
            Assert.False(File.Exists(Path.ChangeExtension(source, ".ftif")));
        }
        finally
        {
            presenter.PreeditText = null;
            app.Editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
        }

        await app.SaveWithKeyboardAsync();
        var saved = ReadProject(Path.ChangeExtension(source, ".ftif"));
        var text = Assert.IsType<TextAnnotation>(Assert.Single(ReadTrace(saved).Annotations));
        Assert.Equal("中文", text.Text);
        Assert.Empty(canvas.Children.OfType<TextBox>());
        Assert.False(app.Editor.Model.IsDirty);
    }

    [AvaloniaFact]
    public async Task ReadOnly_RequiresConsentAndOnlyOffersFlatExport()
    {
        await using var app = new DesktopFixture();
        string original = app.WriteRaster("current.png");
        await app.StartAsync(original);
        string future = Path.Combine(app.Root, "future.ftif");
        using (var output = File.Create(future))
        {
            var pixels = PersistenceFixture.Pixels;
            byte[] trace = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(
                PersistenceFixture.Trace(pixels.Width, pixels.Height, [Rectangle(SKColors.Red)]))
                .Replace("\"Rectangle\"", "\"future-object\"", StringComparison.Ordinal));
            FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                trace, PersistenceFixture.DefaultDpi, "0.1.0"), new FtifWriteOptions(Limits), app.Ct);
        }
        byte[] before = File.ReadAllBytes(future);

        var opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, future);
        await app.ClickDialogAsync("取消");
        await opening;
        Assert.Equal(original, app.Editor.Model.ImageFilePath);

        opening = app.Windows.EnqueueAsync(NavigationReason.OpenFile, future);
        await app.ClickDialogAsync("只读打开");
        await opening;
        Assert.True(app.Editor.Model.IsDocumentReadOnly);
        Assert.False(app.Editor.Model.SaveCommand.CanExecute(null));
        Assert.False(app.Editor.Model.CanEditDocument);
        app.Click(12, 12);
        Assert.Empty(app.Core.Annotations);
        string target = Path.Combine(app.Root, "只读导出.png");
        app.Dialogs.Targets.Enqueue(new SaveTarget(target, SaveFormat.Png));
        await app.Editor.Model.SaveAsCommand.ExecuteAsync(null);
        Assert.True(app.Dialogs.FlatOnly);
        Assert.True(File.Exists(target));
        Assert.Equal(before, File.ReadAllBytes(future));
    }

    [AvaloniaFact]
    public async Task ReadOnlyContainerNoticeSurvivesCancelledNavigation()
    {
        await using var app = new DesktopFixture();
        string original = app.WriteRaster("01.png");
        var data = ProjectRecoveryTests.CreateProject(app.Ct);
        BinaryPrimitives.WriteUInt16LittleEndian(ProjectRecoveryTests.FindFieldValue(data, 65001), 3);
        string current = Path.Combine(app.Root, "02.ftif");
        File.WriteAllBytes(current, data);
        BinaryPrimitives.WriteUInt16LittleEndian(ProjectRecoveryTests.FindFieldValue(data, 65001), 4);
        File.WriteAllBytes(Path.Combine(app.Root, "03.ftif"), data);
        await app.StartAsync(original);

        var opening = app.Windows.EnqueueAsync(NavigationReason.Next, null);
        await app.ClickDialogAsync("只读打开");
        await opening;
        var status = app.Editor.FindControl<TextBlock>("NavigationStatus")!;
        const string expected = "只读（容器版本 3 高于本程序支持的 1）";
        Assert.Equal(expected, status.Text);

        var next = app.Windows.EnqueueAsync(NavigationReason.Next, null);
        await app.ClickDialogAsync("取消");
        await next;
        Assert.Equal(current, app.Editor.Model.ImageFilePath);
        Assert.Equal(expected, status.Text);

        await app.Windows.EnqueueAsync(NavigationReason.Previous, null);
        Assert.Equal(original, app.Editor.Model.ImageFilePath);
        Assert.Null(status.Text);
    }

    [Theory]
    [InlineData(Presentation.Services.EffectMode.Gaussian)]
    [InlineData(Presentation.Services.EffectMode.Pixelate)]
    [InlineData(Presentation.Services.EffectMode.Average)]
    public async Task DesktopSettingsRoundTripPreservesToolDefaultsAndWindowPreferences(Presentation.Services.EffectMode effectMode)
    {
        using var directory = new TemporaryDirectory();
        var store = new SettingsStore(directory.Executable, directory.User);
        var ct = TestContext.Current.CancellationToken;
        var settings = new AppSettings
        {
            Tools = new ToolSettings
            {
                LastTool = EditorTool.Blur,
                Rectangle = new RectangleToolSettings { CornerRadius = 11, LastFillColor = "#AA1122" },
                Ellipse = new StrokeToolSettings { StrokeWidth = 6 },
                Arrow = new ArrowToolSettings { Style = ArrowStyle.Double },
                Text = new TextToolSettings { BackgroundPadding = 12, GlyphOutlineWidth = 3 },
                Effect = new EffectToolSettings
                {
                    Mode = effectMode,
                    BlurStrength = 14,
                    PixelateStrength = 28
                },
                Line = new StrokeToolSettings { BorderStyle = BorderStyle.Dot },
                Highlight = new HighlightToolSettings { Color = "#BBAA11" },
                Freehand = new StrokeToolSettings { StrokeColor = "#112233" },
                SpeechBalloon = new SpeechBalloonToolSettings { ShowTail = false },
                Number = new NumberToolSettings { Style = StepType.UppercaseRoman }
            },
            Browser = new BrowserSettings
            {
                SortKey = BrowserSortKey.ModifiedTime,
                SortDescending = true,
                GroupByFormat = true,
                View = BrowserViewMode.Details,
                ThumbnailSize = BrowserThumbnailSize.Large,
                Zoom = BrowserZoomMode.ActualSize
            },
            Windows = new WindowGroupSettings { PreviewCollapsed = true, PreviewWidth = 360, PreviewHeight = 300 },
            Theme = new ThemeSettings { Mode = ThemeMode.Dark, AccentColor = "#445566" },
            Export = new ExportSettings { JpegQuality = 78, QuickFormat = ExportFormat.Png }
        };
        await store.SaveAsync(settings, ct);
        var loaded = await store.LoadAsync(ct);
        var options = DesktopSettings.CreateEditorOptions(loaded);
        var display = DesktopSettings.GetBrowserDisplay(loaded);
        var captured = DesktopSettings.Capture(loaded, options, display, null, directory.Root, loaded.LogLevel);
        await store.SaveAsync(captured, ct);

        var restored = await store.LoadAsync(ct);
        Assert.Equal(settings.Tools, restored.Tools);
        Assert.Equal(settings.Browser, restored.Browser);
        Assert.Equal(settings.Theme, restored.Theme);
        Assert.Equal(settings.Export, restored.Export);
        Assert.True(restored.Windows.PreviewCollapsed);
        Assert.Equal(360, restored.Windows.PreviewWidth);
        // 73 号提案：新键 previewHeight 经 Capture → Save → Load 往返保持，旧键不互写。
        Assert.Equal(300, restored.Windows.PreviewHeight);
        Assert.Equal(300, display.PreviewHeight);
        Assert.Equal(ExportFormat.Png, options.QuickExportFormat);
    }

    private static void ReorderThroughList(EditorWindow editor, Grid row, bool up)
    {
        var label = Assert.IsType<Avalonia.Controls.Primitives.ToggleButton>(row.Children[1]);
        Assert.True(label.Focus());
        editor.KeyPress(up ? Key.Up : Key.Down, RawInputModifiers.Alt,
            up ? PhysicalKey.ArrowUp : PhysicalKey.ArrowDown, "");
    }

    [AvaloniaFact]
    public async Task LockedAnnotationRejectsGripKeyboardAndCoreReorderWithoutHistory()
    {
        await using var app = new DesktopFixture();
        await app.StartAsync(app.WriteRaster("locked.png"));
        var lower = Rectangle(SKColors.Red);
        var locked = Rectangle(SKColors.Lime);
        var upper = Rectangle(SKColors.Blue);
        locked.IsLocked = true;
        app.SetAnnotations(lower, locked, upper);
        long revision = app.Core.Revision;

        var list = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!;
        var rows = list.FindControl<StackPanel>("Rows")!;
        var row = Assert.IsType<Grid>(Assert.IsType<Border>(rows.Children[1]).Child);
        var grip = Assert.IsType<Border>(row.Children[0]);
        Assert.False(grip.IsEnabled);
        var label = Assert.IsType<Avalonia.Controls.Primitives.ToggleButton>(row.Children[1]);
        label.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(label.IsChecked);

        var from = grip.TranslatePoint(new Rect(grip.Bounds.Size).Center, app.Editor)!.Value;
        var to = rows.Children[0].TranslatePoint(new Point(grip.Bounds.Width / 2, 3), app.Editor)!.Value;
        app.Editor.MouseDown(from, MouseButton.Left);
        app.Editor.MouseMove(to, RawInputModifiers.LeftMouseButton);
        Assert.False(list.FindControl<Border>("InsertionIndicator")!.IsVisible);
        app.Editor.MouseUp(to, MouseButton.Left);
        ReorderThroughList(app.Editor, row, up: true);
        ReorderThroughList(app.Editor, row, up: false);
        app.Core.MoveAnnotationRelativeTo(locked.Id, upper.Id, inFront: true);
        app.Core.Select(app.Core.Annotations[1]);
        app.Core.BringForward();
        app.Core.SendBackward();

        Assert.Equal(new[] { lower.Id, locked.Id, upper.Id }, app.Core.Annotations.Select(a => a.Id));
        Assert.False(app.Core.CanUndo);
        Assert.Equal(revision, app.Core.Revision);
    }

    [AvaloniaFact]
    public async Task SidebarSplitterGivesPropertiesTheFullRowAndScrollsWhenShrunk()
    {
        await using var app = new DesktopFixture();
        await app.StartAsync(app.WriteRaster("property-height.png"));
        app.Editor.Model.ActiveTool = EditorTool.Text;
        var slot = app.Editor.Workspace.FindControl<Panel>("PropertyPanelSlot")!;
        var surface = Assert.IsType<Border>(Assert.Single(slot.Children));
        var splitter = app.Editor.Workspace.FindControl<GridSplitter>("AnnotationListSplitter")!;
        var list = app.Editor.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!;
        var scroll = Assert.IsType<ScrollViewer>(surface.Child);
        Dispatcher.UIThread.RunJobs();

        DragToRatio(0.15);
        Assert.InRange(app.Editor.Model.Options.AnnotationListRatio, 0.14, 0.16);
        Assert.True(surface.Bounds.Height > app.Editor.ClientSize.Height * 0.55);
        Assert.Equal(slot.Bounds.Height, surface.Bounds.Height);

        DragToRatio(0.8);
        Assert.InRange(app.Editor.Model.Options.AnnotationListRatio, 0.79, 0.81);
        Assert.Equal(slot.Bounds.Height, surface.Bounds.Height);
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
        Assert.True(scroll.Offset.Y > 0);

        void DragToRatio(double listRatio)
        {
            double rowsHeight = slot.Bounds.Height + list.Bounds.Height;
            var start = splitter.TranslatePoint(new Rect(splitter.Bounds.Size).Center, app.Editor)!.Value;
            var end = start + new Vector(0, rowsHeight * (1 - listRatio) - slot.Bounds.Height);
            app.Editor.MouseDown(start, MouseButton.Left);
            app.Editor.MouseMove(end, RawInputModifiers.LeftMouseButton);
            app.Editor.UpdateLayout();
            app.Editor.MouseUp(end, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task DesktopLogLevelAppliesImmediatelyAndRestoresInBothSettingsPanels()
    {
        await using var app = new DesktopFixture();
        string source = app.WriteRaster("log-level.png");
        await app.StartAsync(path: null);
        app.Browser.FindControl<Button>("SettingsToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var browser = Assert.Single(app.Browser.GetVisualDescendants().OfType<SettingsPanel>());
        var editor = app.Editor.Workspace.EmbeddedSettings;
        var browserRow = browser.FindControl<LogLevelSettingRow>("LogLevelRow")!;
        var editorRow = editor.FindControl<LogLevelSettingRow>("LogLevelRow")!;
        Assert.True(browserRow.IsEffectivelyVisible);

        var store = app.OpenSettings();
        foreach (var level in new[] { EditorLogLevel.Information, EditorLogLevel.Debug, EditorLogLevel.Error })
        {
            browserRow.FindControl<ComboBox>("LevelPicker")!.SelectedIndex = (int)level;
            Assert.Equal(level, app.Diagnostics.LogLevel);
            Assert.Equal(level, editorRow.LogLevel);
            foreach (var severity in Enum.GetValues<EditorDiagnosticLevel>())
                app.Diagnostics.Report(new EditorDiagnosticEvent(severity, "diagnostics-level-test", $"{level}/{severity}"));

            await app.Diagnostics.FlushAsync(app.Ct);
            string log = File.ReadAllText(Assert.Single(Directory.GetFiles(app.LogDirectory, "*.log")));
            Assert.Contains($"{level}/Error", log);
            Assert.Equal(level != EditorLogLevel.Error, log.Contains($"{level}/Information", StringComparison.Ordinal));
            Assert.Equal(level != EditorLogLevel.Error, log.Contains($"{level}/Warning", StringComparison.Ordinal));
            Assert.Equal(level == EditorLogLevel.Debug, log.Contains($"{level}/Debug", StringComparison.Ordinal));
            await WaitForSavedLevelAsync(level);
        }

        // Apply from the editor as well and wait for the selection itself to reach disk.
        editorRow.FindControl<ComboBox>("LevelPicker")!.SelectedIndex = (int)EditorLogLevel.Debug;
        Assert.Equal(EditorLogLevel.Debug, app.Diagnostics.LogLevel);
        Assert.Equal(EditorLogLevel.Debug, browserRow.LogLevel);
        await WaitForSavedLevelAsync(EditorLogLevel.Debug);

        await app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        await app.WaitForExitAsync();
        app.Diagnostics.LogLevel = EditorLogLevel.Error;
        await app.StartAsync(source, reuseSavedSettings: true);
        Assert.Equal(EditorLogLevel.Debug, app.Diagnostics.LogLevel);
        Assert.Equal(EditorLogLevel.Debug, app.Editor.Workspace.EmbeddedSettings
            .FindControl<LogLevelSettingRow>("LogLevelRow")!.LogLevel);
        var browserHost = app.Browser.FindControl<Border>("SettingsPanel")!;
        Assert.Equal(EditorLogLevel.Debug, Assert.IsType<SettingsPanel>(browserHost.Child)
            .FindControl<LogLevelSettingRow>("LogLevelRow")!.LogLevel);

        async Task WaitForSavedLevelAsync(EditorLogLevel level)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(app.Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while ((await store.LoadAsync(timeout.Token)).LogLevel != level)
                await Task.Delay(20, timeout.Token);
        }
    }

    private static readonly FtifLimits Limits = new();

    private static RectangleAnnotation Rectangle(SKColor color) => new()
    {
        StartPoint = new(8, 8),
        EndPoint = new(46, 37),
        FillColor = color.ToString(),
        StrokeWidth = 0
    };

    private static SKColor Pixel(PixelBuffer pixels, int x, int y)
    {
        var row = pixels.GetRow(y);
        int channels = pixels.Stride / pixels.Width;
        int offset = x * channels;
        return new SKColor(row[offset], row[offset + 1], row[offset + 2], channels == 4 ? row[offset + 3] : (byte)255);
    }

    private static FtifReadResult ReadProject(string path)
    {
        using var input = File.OpenRead(path);
        FtifReader.Verify(input, new FtifReadOptions(Limits), CancellationToken.None);
        input.Position = 0;
        var result = FtifReader.Read(input, new FtifReadOptions(Limits), CancellationToken.None);
        Assert.Equal(FtifState.Editable, result.State);
        return result;
    }

    private static AnnotationTrace ReadTrace(FtifReadResult file) => new TraceSerializer().Deserialize(
        file.TraceUtf8, new TraceCanvas(file.BaseImage!.Width, file.BaseImage.Height), Limits);

    private sealed class DesktopFixture : IAsyncDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly FileEditorDiagnosticsSink _logs;
        private Task? _run;

        public DesktopFixture()
        {
            _logs = new FileEditorDiagnosticsSink(_directory.Executable, _directory.User, "0.1.0");
        }

        public string Root => _directory.Root;
        public CancellationToken Ct => TestContext.Current.CancellationToken;
        public TestDialogs Dialogs { get; } = new();
        public bool Exited { get; private set; }
        public DesktopWindows Windows { get; private set; } = null!;
        public EditorWindow Editor => Windows.Editor;
        public BrowserWindow Browser => Windows.Browser;
        public Lv6.Remark.Core.Editor.EditorCore Core => Editor.Workspace.EditorCore;

        public FileEditorDiagnosticsSink Diagnostics => _logs;
        public string LogDirectory => Path.Combine(_directory.Executable, "logs");

        public SettingsStore OpenSettings() => new(_directory.Executable, _directory.User);

        public async Task StartAsync(string? path, bool reuseSavedSettings = false, bool useRealSaveDialogs = false,
            ISaveDialogs? saveDialogs = null, IBatchConversionDialogs? batchDialogs = null)
        {
            var store = OpenSettings();
            if (!reuseSavedSettings)
            {
                await store.SaveAsync(new AppSettings
                {
                    Files = new FileSettings { LastFolder = Root }
                }, Ct);
            }

            Exited = false;
            Windows = new DesktopWindows(() => Exited = true, null, store, _logs, await store.LoadAsync(Ct), "0.1.0",
                useRealSaveDialogs ? null : saveDialogs ?? Dialogs, batchDialogs);
            _run = Windows.RunAsync(path);
            await Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Dispatcher.UIThread.RunJobs();
        }

        public string WriteRaster(string name, bool transparent = false)
        {
            const int width = 64, height = 48;
            string path = Path.Combine(Root, name);
            switch (Path.GetExtension(path))
            {
                case ".tif":
                    using (var output = File.Create(path))
                    {
                        var rows = new byte[width * height * 3];
                        Array.Fill(rows, (byte)220);
                        TiffEncoder.Write(output, new PixelBuffer(width, height, PixelLayout.Rgb24, rows),
                            PersistenceFixture.DefaultDpi, new FtifWriteOptions(Limits), Ct);
                    }
                    break;
                case ".bmp":
                    var bytes = new byte[54 + width * height * 3];
                    bytes[0] = (byte)'B';
                    bytes[1] = (byte)'M';
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
                    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
                    BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 24);
                    bytes.AsSpan(54).Fill(220);
                    File.WriteAllBytes(path, bytes);
                    break;
                default:
                    using (var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888,
                               transparent ? SKAlphaType.Premul : SKAlphaType.Opaque))
                    {
                        bitmap.Erase(transparent ? SKColors.Transparent : new SKColor(220, 220, 220));
                        var format = Path.GetExtension(path) == ".jpg" ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png;
                        using var data = bitmap.Encode(format, 100);
                        File.WriteAllBytes(path, data.ToArray());
                    }
                    break;
            }
            return path;
        }

        public void SetAnnotations(params Annotation[] objects)
        {
            Editor.Workspace.RestoreAnnotations(objects);
            Dispatcher.UIThread.RunJobs();
        }

        public string SourceHash() => PixelBridge.FromBitmap(Core.SourceImage!).ComputeSha256();

        public void Click(double x, double y)
        {
            var canvas = Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
            var position = canvas.TranslatePoint(new Point(x, y), Editor);
            Assert.NotNull(position);
            Editor.MouseDown(position.Value, MouseButton.Left);
            Editor.MouseUp(position.Value, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Draw(EditorTool tool, Point start, Point end)
        {
            Editor.Model.ActiveTool = tool;
            var canvas = Editor.Workspace.FindControl<Canvas>("AnnotationCanvas")!;
            Dispatcher.UIThread.RunJobs();
            var from = canvas.TranslatePoint(start, Editor);
            var to = canvas.TranslatePoint(end, Editor);
            Assert.NotNull(from);
            Assert.NotNull(to);
            Editor.MouseDown(from.Value, MouseButton.Left);
            Editor.MouseMove(to.Value, RawInputModifiers.LeftMouseButton);
            Editor.MouseUp(to.Value, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public async Task SaveWithKeyboardAsync()
        {
            Assert.True(Editor.Workspace.Focus());
            Assert.True(Editor.Model.SaveCommand.CanExecute(null));
            Editor.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");
            var save = Editor.Model.SaveCommand.ExecutionTask ?? throw new InvalidOperationException("Ctrl+S 未触发保存。");
            await save.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        public Task ClickReturnToBrowserAsync()
        {
            var toolbar = Assert.Single(Editor.GetVisualDescendants().OfType<EditorBuiltInToolbars>());
            var host = toolbar.FindControl<ContentControl>("NavigationHost")!;
            var button = Assert.IsType<Button>(host.Content);
            Assert.Equal("ReturnToBrowserButton", button.Name);
            Assert.True(button.IsEffectivelyVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Windows.EnqueueAsync(NavigationReason.RefreshFolder, null).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        public async Task ClickDialogAsync(string caption, string? title = null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (Editor.OwnedWindows.FirstOrDefault(window => window.IsVisible) is null)
                await Task.Delay(10, timeout.Token);
            var activeDialog = Editor.OwnedWindows.First(window => window.IsVisible);
            if (title is not null)
                Assert.Contains(activeDialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == title);
            var button = Assert.Single(activeDialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, caption));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (activeDialog.IsVisible)
                await Task.Delay(10, timeout.Token);
        }

        public Task WaitForExitAsync() => _run!.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        public async ValueTask DisposeAsync()
        {
            if (_run is not null && !Exited)
            {
                foreach (var dialog in Editor.OwnedWindows.ToArray())
                    dialog.Close();
                var exiting = Windows.EnqueueAsync(NavigationReason.Exit, null);
                if (Editor.Model.IsDirty)
                    await ClickDialogAsync(Strings.Confirm_DiscardChanges);
                await exiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
                await WaitForExitAsync();
            }
            EditorView.ClearAnnotationClipboard();
            await _logs.DisposeAsync();
            _directory.Dispose();
        }
    }

}
