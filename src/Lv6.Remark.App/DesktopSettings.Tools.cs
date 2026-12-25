using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using EditorEffectMode = Lv6.Remark.Core.Editor.EffectMode;
using StoredEffectMode = Lv6.Remark.Presentation.Services.EffectMode;

namespace Lv6.Remark.App;

internal static partial class DesktopSettings
{
    internal static ImageEditorOptions CreateEditorOptions(AppSettings settings)
    {
        var tools = settings.Tools;
        var text = tools.Text;
        var balloon = tools.SpeechBalloon;
        var number = tools.Number;
        var options = new ImageEditorOptions
        {
            ExportJpegQuality = settings.Export.JpegQuality,
            QuickExportFormat = settings.Export.QuickFormat,
            PropertyPanelCollapsed = settings.Windows.PropertyPanelCollapsed,
            AnnotationListRatio = settings.Windows.AnnotationListRatio,
            UseSystemTheme = settings.Theme.Mode == ThemeMode.System,
            Theme = settings.Theme.Mode == ThemeMode.Light ? "Light" : "Dark",
            RecentImageFiles = settings.Files.RecentFiles.ToList(),
            RecordRecentFiles = settings.Files.RecordRecentFiles,
            LastUsedAnnotationTool = tools.LastTool,
            ArrowStyle = tools.Arrow.Style,
            TextBorderColorHex = text.StrokeColor,
            TextThickness = (int)text.GlyphOutlineWidth,
            TextTextColorHex = text.Font.Color,
            TextFontSize = (float)text.Font.Size,
            TextFontFamily = text.Font.Family,
            TextHorizontalAlignment = text.Font.Alignment,
            TextBold = text.Font.Bold,
            TextItalic = text.Font.Italic,
            TextBackgroundColorHex = text.BackgroundColor,
            TextBackgroundPadding = (float)text.BackgroundPadding,
            TextBackgroundBorder = text.BackgroundBorder,
            TextBackgroundBorderWidth = (float)text.BackgroundBorderWidth,
            SpeechBalloonBorderColorHex = balloon.StrokeColor,
            SpeechBalloonFillColorHex = balloon.FillColor,
            SpeechBalloonTextColorHex = balloon.Font.Color,
            SpeechBalloonThickness = balloon.StrokeWidth,
            SpeechBalloonCornerRadius = balloon.CornerRadius,
            SpeechBalloonFontSize = (float)balloon.Font.Size,
            SpeechBalloonFontFamily = balloon.Font.Family,
            SpeechBalloonTextHorizontalAlignment = balloon.Font.Alignment,
            SpeechBalloonTextBold = balloon.Font.Bold,
            SpeechBalloonTextItalic = balloon.Font.Italic,
            SpeechBalloonTail = balloon.ShowTail,
            StepBorderColorHex = StrokeToolSettings.Transparent,
            StepFillColorHex = number.FillColor,
            StepTextColorHex = number.TextColor,
            StepThickness = number.StrokeWidth,
            StepFontSize = (float)number.FontSize,
            StepTextBold = true,
            StepTextItalic = number.Italic,
            StepType = number.Style,
            StepTail = number.ShowTail,
            HighlightFillColorHex = tools.Highlight.Color,
            BlurEffectMode = tools.Effect.Mode switch { StoredEffectMode.Pixelate => EditorEffectMode.Pixelate, StoredEffectMode.Average => EditorEffectMode.Average, _ => EditorEffectMode.GaussianBlur },
            BlurStrength = (float)tools.Effect.BlurStrength,
            PixelateStrength = (float)tools.Effect.PixelateStrength,
            MagnifyAmount = (float)tools.Magnify.Amount,
            MagnifyEllipse = tools.Magnify.IsEllipse
        };

        LoadStroke(options, EditorTool.Rectangle, tools.Rectangle, tools.Rectangle.CornerRadius);
        LoadStroke(options, EditorTool.Ellipse, tools.Ellipse);
        LoadStroke(options, EditorTool.Arrow, tools.Arrow);
        LoadStroke(options, EditorTool.Line, tools.Line);
        LoadStroke(options, EditorTool.Freehand, tools.Freehand);
        options.ShadowStyles[EditorTool.Text] = LoadShadow(text.Shadow);
        options.ShadowStyles[EditorTool.SpeechBalloon] = LoadShadow(balloon.Shadow);
        options.ShadowStyles[EditorTool.Step] = LoadShadow(number.Shadow);
        return options;
    }

    private static void LoadStroke(ImageEditorOptions options, EditorTool tool, StrokeToolSettings settings, int radius = 4)
    {
        options.ShapeStyles[tool] = new ShapeToolStyle
        {
            BorderColorHex = settings.StrokeColor,
            FillColorHex = settings.FillColor,
            LastFillColorHex = Color.Parse(settings.FillColor).A > 0 ? settings.FillColor : settings.LastFillColor,
            Thickness = settings.StrokeWidth,
            CornerRadius = radius,
            BorderStyle = settings.BorderStyle
        };
        options.ShadowStyles[tool] = LoadShadow(settings.Shadow);
    }

    private static ShadowToolStyle LoadShadow(ShadowSettings settings) => new()
    {
        Enabled = settings.Enabled,
        ColorHex = settings.Color,
        BlurRadius = settings.BlurRadius,
        Opacity = settings.Opacity,
        OffsetX = settings.OffsetX,
        OffsetY = settings.OffsetY
    };

    private static ShadowSettings CaptureShadow(ImageEditorOptions options, EditorTool tool)
    {
        var style = options.GetShadowStyle(tool);
        return new ShadowSettings
        {
            Enabled = style.Enabled,
            Color = style.ColorHex,
            BlurRadius = style.BlurRadius,
            Opacity = style.Opacity,
            OffsetX = style.OffsetX,
            OffsetY = style.OffsetY
        };
    }

    private static T CaptureStroke<T>(ImageEditorOptions options, EditorTool tool, T settings) where T : StrokeToolSettings
    {
        var style = options.GetShapeStyle(tool);
        return (T)(settings with
        {
            StrokeColor = style.BorderColorHex,
            FillColor = style.FillColorHex,
            LastFillColor = style.LastFillColorHex,
            StrokeWidth = style.Thickness,
            BorderStyle = style.BorderStyle,
            Shadow = CaptureShadow(options, tool)
        });
    }

    private static ToolSettings CaptureTools(ToolSettings tools, ImageEditorOptions options) => tools with
    {
        LastTool = options.LastUsedAnnotationTool,
        Rectangle = CaptureStroke(options, EditorTool.Rectangle, tools.Rectangle) with
        {
            CornerRadius = options.GetShapeStyle(EditorTool.Rectangle).CornerRadius
        },
        Ellipse = CaptureStroke(options, EditorTool.Ellipse, tools.Ellipse),
        Arrow = CaptureStroke(options, EditorTool.Arrow, tools.Arrow) with { Style = options.ArrowStyle },
        Line = CaptureStroke(options, EditorTool.Line, tools.Line),
        Freehand = CaptureStroke(options, EditorTool.Freehand, tools.Freehand),
        Text = new TextToolSettings
        {
            StrokeColor = options.TextBorderColorHex,
            GlyphOutlineWidth = options.TextThickness,
            BackgroundColor = options.TextBackgroundColorHex,
            BackgroundPadding = options.TextBackgroundPadding,
            BackgroundBorder = options.TextBackgroundBorder,
            BackgroundBorderWidth = options.TextBackgroundBorderWidth,
            Shadow = CaptureShadow(options, EditorTool.Text),
            Font = new FontSettings
            {
                Color = options.TextTextColorHex,
                Family = options.TextFontFamily,
                Size = options.TextFontSize,
                Alignment = options.TextHorizontalAlignment,
                Bold = options.TextBold,
                Italic = options.TextItalic
            }
        },
        SpeechBalloon = tools.SpeechBalloon with
        {
            StrokeColor = options.SpeechBalloonBorderColorHex,
            FillColor = options.SpeechBalloonFillColorHex,
            StrokeWidth = options.SpeechBalloonThickness,
            CornerRadius = options.SpeechBalloonCornerRadius,
            ShowTail = options.SpeechBalloonTail,
            Shadow = CaptureShadow(options, EditorTool.SpeechBalloon),
            Font = new FontSettings
            {
                Color = options.SpeechBalloonTextColorHex,
                Family = options.SpeechBalloonFontFamily,
                Size = options.SpeechBalloonFontSize,
                Alignment = options.SpeechBalloonTextHorizontalAlignment,
                Bold = options.SpeechBalloonTextBold,
                Italic = options.SpeechBalloonTextItalic
            }
        },
        Number = tools.Number with
        {
            StrokeColor = StrokeToolSettings.Transparent,
            FillColor = options.StepFillColorHex,
            StrokeWidth = options.StepThickness,
            TextColor = options.StepTextColorHex,
            FontSize = options.StepFontSize,
            Bold = true,
            Italic = options.StepTextItalic,
            Style = options.StepType,
            ShowTail = options.StepTail,
            Shadow = CaptureShadow(options, EditorTool.Step)
        },
        Magnify = new MagnifyToolSettings { Amount = options.MagnifyAmount, IsEllipse = options.MagnifyEllipse },
        Effect = new EffectToolSettings
        {
            Mode = options.BlurEffectMode switch { EditorEffectMode.Pixelate => StoredEffectMode.Pixelate, EditorEffectMode.Average => StoredEffectMode.Average, _ => StoredEffectMode.Gaussian },
            BlurStrength = options.BlurStrength,
            PixelateStrength = options.PixelateStrength
        },
        Highlight = new HighlightToolSettings { Color = options.HighlightFillColorHex }
    };
}
