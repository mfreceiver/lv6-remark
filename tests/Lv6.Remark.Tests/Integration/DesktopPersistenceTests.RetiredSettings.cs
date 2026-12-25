using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Lv6.Remark.App;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Snapshots;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaTheory]
    [InlineData(ThemeMode.Dark)]
    [InlineData(ThemeMode.Light)]
    public void RetiredSettingsDoNotAffectEditorRenderingOrLayout(ThemeMode mode)
    {
        var theme = mode == ThemeMode.Light ? ThemeVariant.Light : ThemeVariant.Dark;
        var baselineSettings = new AppSettings
        {
            Theme = new ThemeSettings
            {
                Mode = mode,
                AccentColor = ThemeTokens.DefaultAccentHex,
                UseSystemAccentColor = false
            },
            Windows = new WindowGroupSettings
            {
                AnnotationListCollapsed = false
            }
        };
        var variedSettings = baselineSettings with
        {
            Theme = baselineSettings.Theme with
            {
                AccentColor = "#E11D48",
                UseSystemAccentColor = true
            },
            Windows = baselineSettings.Windows with
            {
                AnnotationListCollapsed = true
            }
        };

        var optionsFromBaseline = DesktopSettings.CreateEditorOptions(baselineSettings);
        var optionsFromVaried = DesktopSettings.CreateEditorOptions(variedSettings);
        var optionsMutatedDirectly = DesktopSettings.CreateEditorOptions(baselineSettings);
        optionsMutatedDirectly.AccentColorHex = "#00C853";
        optionsMutatedDirectly.UseSystemAccentColor = false;
        optionsMutatedDirectly.AnnotationListCollapsed = true;

        using var renderBaseline = CaptureEditorRender(optionsFromBaseline, theme);
        using var renderVaried = CaptureEditorRender(optionsFromVaried, theme);
        using var renderDirect = CaptureEditorRender(optionsMutatedDirectly, theme);

        Assert.Equal(renderBaseline.Layout, renderVaried.Layout);
        Assert.Equal(renderBaseline.Layout, renderDirect.Layout);
        AssertSamePixels(renderBaseline.Frame, renderVaried.Frame, "不同退役设置（经 DesktopSettings）下编辑器渲染不一致。");
        AssertSamePixels(renderBaseline.Frame, renderDirect.Frame, "直接改写 ImageEditorOptions 退役字段后编辑器渲染不一致。");
    }

    [AvaloniaFact]
    public async Task DesktopSessionSavePreservesRetiredSettingsFromDisk()
    {
        await using var app = new DesktopFixture();
        var store = app.OpenSettings();
        string escapedFolder = JsonSerializer.Serialize(app.Root);
        await File.WriteAllTextAsync(store.SettingsPath, $$"""
            {
              "schemaVersion": 1,
              "windows": {
                "previewWidth": 410,
                "annotationListCollapsed": true
              },
              "theme": {
                "mode": "Dark",
                "accentColor": "#2288AA",
                "useSystemAccentColor": true
              },
              "files": {
                "lastFolder": {{escapedFolder}}
              },
              "export": {
                "jpegQuality": 88,
                "quickFormat": "Tiff"
              }
            }
            """, app.Ct);

        string source = app.WriteRaster("retired-compat.png");
        await app.StartAsync(source, reuseSavedSettings: true);

        // 退役字段未传入编辑器选项，选项本身保持默认值。
        var defaults = new ImageEditorOptions();
        Assert.Equal(defaults.AccentColorHex, app.Editor.Model.Options.AccentColorHex);
        Assert.Equal(defaults.UseSystemAccentColor, app.Editor.Model.Options.UseSystemAccentColor);
        Assert.Equal(defaults.AnnotationListCollapsed, app.Editor.Model.Options.AnnotationListCollapsed);

        // 通过真实界面模型改动其他设置并退出落盘。
        app.Editor.Model.ExportJpegQuality = 75;
        app.Editor.Model.EditorUseSystemTheme = false;
        app.Editor.Model.EditorTheme = Strings.OptionsPanel_ThemeLight;
        Dispatcher.UIThread.RunJobs();

        await app.Windows.EnqueueAsync(NavigationReason.Exit, null);
        await app.WaitForExitAsync();

        var reloaded = await app.OpenSettings().LoadAsync(app.Ct);
        Assert.Equal(1, reloaded.SchemaVersion);
        Assert.Equal("#2288AA", reloaded.Theme.AccentColor);
        Assert.True(reloaded.Theme.UseSystemAccentColor);
        Assert.True(reloaded.Windows.AnnotationListCollapsed);
        Assert.Equal(ThemeMode.Light, reloaded.Theme.Mode);
        Assert.Equal(75, reloaded.Export.JpegQuality);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, app.Ct));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("#2288AA", json.RootElement.GetProperty("theme").GetProperty("accentColor").GetString());
        Assert.True(json.RootElement.GetProperty("theme").GetProperty("useSystemAccentColor").GetBoolean());
        Assert.True(json.RootElement.GetProperty("windows").GetProperty("annotationListCollapsed").GetBoolean());
    }

    private static EditorRenderResult CaptureEditorRender(ImageEditorOptions options, ThemeVariant theme)
    {
        var window = new EditorWindow(options, applyTheme: false)
        {
            Width = 1120,
            Height = 680,
            RequestedThemeVariant = theme,
            ShowActivated = false
        };
        try
        {
            window.ConfigureNavigation((_, _) => Task.CompletedTask);
            window.Workspace.FindControl<Border>("RightSidebar")!.Transitions = null;
            window.Show();
            window.LoadImage(CreateDeterministicEditorImage());
            window.Model.ActiveTool = EditorTool.Rectangle;
            window.Workspace.RestoreAnnotations([new RectangleAnnotation
            {
                StartPoint = new(24, 24),
                EndPoint = new(144, 112),
                StrokeColor = "#EF4444"
            }]);
            Dispatcher.UIThread.RunJobs();
            SnapshotAssert.FreezeTransitions(window);
            Assert.Equal(theme, window.ActualThemeVariant);

            SKGraphics.PurgeResourceCache();
            var frame = SnapshotAssert.CaptureStableFrame(window);
            var layout = new EditorLayoutSnapshot(
                ControlRect(window, window.Workspace.FindControl<Border>("RightSidebar")!),
                ControlRect(window, window.Workspace.FindControl<AnnotationListPanel>("AnnotationList")!),
                ControlRect(window, window.Workspace.FindControl<Panel>("PropertyPanelSlot")!),
                ControlRect(window, window.Workspace.FindControl<Canvas>("AnnotationCanvas")!));
            return new EditorRenderResult(frame, layout);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rect ControlRect(TopLevel root, Control control)
    {
        var origin = control.TranslatePoint(default, root) ?? default;
        return new Rect(origin, control.Bounds.Size);
    }

    private static SKBitmap CreateDeterministicEditorImage()
    {
        var bitmap = new SKBitmap(240, 160);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(45, 78, 120));
        using var paint = new SKPaint { Color = new SKColor(220, 232, 248), IsAntialias = true };
        canvas.DrawRect(20, 20, 80, 60, paint);
        return bitmap;
    }

    private static void AssertSamePixels(SKBitmap expected, SKBitmap actual, string message)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        Assert.Equal(expected.RowBytes, actual.RowBytes);
        Assert.True(expected.GetPixelSpan().SequenceEqual(actual.GetPixelSpan()), message);
    }

    private sealed record EditorLayoutSnapshot(
        Rect RightSidebar,
        Rect AnnotationList,
        Rect PropertyPanelSlot,
        Rect AnnotationCanvas);

    private sealed class EditorRenderResult(SKBitmap frame, EditorLayoutSnapshot layout) : IDisposable
    {
        public SKBitmap Frame { get; } = frame;
        public EditorLayoutSnapshot Layout { get; } = layout;
        public void Dispose() => Frame.Dispose();
    }
}
