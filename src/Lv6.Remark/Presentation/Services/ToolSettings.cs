using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Presentation.Services;

/// <summary>最后使用的工具及每个绘制工具独立的默认属性。</summary>
public sealed record ToolSettings
{
    public EditorTool LastTool { get; init; } = EditorTool.Rectangle;
    public RectangleToolSettings Rectangle { get; init; } = new();
    public StrokeToolSettings Ellipse { get; init; } = new();
    public ArrowToolSettings Arrow { get; init; } = new();
    public TextToolSettings Text { get; init; } = new();
    public EffectToolSettings Effect { get; init; } = new();
    public MagnifyToolSettings Magnify { get; init; } = new();
    public StrokeToolSettings Line { get; init; } = new();
    public HighlightToolSettings Highlight { get; init; } = new();
    public StrokeToolSettings Freehand { get; init; } = new();
    public SpeechBalloonToolSettings SpeechBalloon { get; init; } = new();
    public NumberToolSettings Number { get; init; } = new();

    internal ToolSettings Normalize() => this with
    {
        LastTool = LastTool switch
        {
            EditorTool.Select or EditorTool.Rectangle or EditorTool.Ellipse or EditorTool.Arrow
                or EditorTool.Text or EditorTool.Blur or EditorTool.Line or EditorTool.Highlight
                or EditorTool.Freehand or EditorTool.SpeechBalloon or EditorTool.Step or EditorTool.Magnify => LastTool,
            EditorTool.Pixelate or EditorTool.Average => EditorTool.Blur,
            _ => EditorTool.Rectangle
        },
        Rectangle = (Rectangle ?? new()).NormalizeRectangle(),
        Ellipse = (Ellipse ?? new()).Normalize(new()),
        Arrow = (Arrow ?? new()).NormalizeArrow(),
        Text = (Text ?? new()).Normalize(),
        Effect = (Effect ?? new()).Normalize(),
        Magnify = (Magnify ?? new()).Normalize(),
        Line = (Line ?? new()).Normalize(new()),
        Highlight = (Highlight ?? new()).Normalize(),
        Freehand = (Freehand ?? new()).Normalize(new()),
        SpeechBalloon = (SpeechBalloon ?? new()).NormalizeBalloon(),
        Number = (Number ?? new()).NormalizeNumber()
    };
}

/// <summary>线条、填充与阴影的共用默认属性。</summary>
public record StrokeToolSettings
{
    private const string RedRgb = "EF4444";
    internal const string Red = "#" + RedRgb;
    internal const string OpaqueRed = "#FF" + RedRgb;
    internal const string SoftRed = "#80" + RedRgb;
    internal const string White = "#FFFFFF";
    internal const string Transparent = "#00000000";

    public string StrokeColor { get; init; } = Red;
    public string FillColor { get; init; } = Transparent;
    public string LastFillColor { get; init; } = Red;
    public int StrokeWidth { get; init; } = 4;
    public BorderStyle BorderStyle { get; init; } = BorderStyle.Solid;
    public ShadowSettings Shadow { get; init; } = new();

    internal StrokeToolSettings Normalize(StrokeToolSettings defaults) => this with
    {
        StrokeColor = SettingValue.Color(StrokeColor, defaults.StrokeColor),
        FillColor = SettingValue.Color(FillColor, defaults.FillColor),
        LastFillColor = SettingValue.Color(LastFillColor, defaults.LastFillColor),
        StrokeWidth = (int)SettingValue.Number(StrokeWidth, 0, 1000, defaults.StrokeWidth),
        BorderStyle = SettingValue.Enum(BorderStyle, defaults.BorderStyle),
        Shadow = (Shadow ?? new()).Normalize()
    };
}

/// <summary>矩形描边、填充及圆角。</summary>
public sealed record RectangleToolSettings : StrokeToolSettings
{
    public int CornerRadius { get; init; } = 4;

    internal RectangleToolSettings NormalizeRectangle() => ((RectangleToolSettings)Normalize(new RectangleToolSettings())) with
    {
        CornerRadius = (int)SettingValue.Number(CornerRadius, 0, 1000, 4)
    };
}

/// <summary>箭头描边及样式。</summary>
public sealed record ArrowToolSettings : StrokeToolSettings
{
    public ArrowStyle Style { get; init; } = ArrowStyle.Classic;

    internal ArrowToolSettings NormalizeArrow() => ((ArrowToolSettings)Normalize(new ArrowToolSettings())) with
    {
        Style = SettingValue.Enum(Style, ArrowStyle.Classic)
    };
}

/// <summary>阴影开关、颜色、不透明度、半径和偏移。</summary>
public sealed record ShadowSettings
{
    public bool Enabled { get; init; }
    public string Color { get; init; } = Annotation.DefaultShadowColorHex;
    public double BlurRadius { get; init; } = Annotation.DefaultShadowBlurRadius;
    public double Opacity { get; init; } = Annotation.DefaultShadowOpacity;
    public double OffsetX { get; init; } = Annotation.DefaultShadowOffsetX;
    public double OffsetY { get; init; } = Annotation.DefaultShadowOffsetY;

    internal ShadowSettings Normalize() => this with
    {
        Color = SettingValue.Color(Color, Annotation.DefaultShadowColorHex),
        BlurRadius = SettingValue.Number(BlurRadius, 0, 1000, Annotation.DefaultShadowBlurRadius),
        Opacity = SettingValue.Number(Opacity, 0, 1, Annotation.DefaultShadowOpacity),
        OffsetX = SettingValue.Number(OffsetX, -1000, 1000, Annotation.DefaultShadowOffsetX),
        OffsetY = SettingValue.Number(OffsetY, -1000, 1000, Annotation.DefaultShadowOffsetY)
    };
}

/// <summary>文字和气泡通用的字体与字色属性。</summary>
public sealed record FontSettings
{
    public string Family { get; init; } = "SimHei";
    public double Size { get; init; } = 48;
    public bool Bold { get; init; } = true;
    public bool Italic { get; init; }
    public TextHorizontalAlignment Alignment { get; init; } = TextHorizontalAlignment.Center;
    public string Color { get; init; } = StrokeToolSettings.Red;

    internal FontSettings Normalize(string defaultColor = StrokeToolSettings.Red) => this with
    {
        Family = string.IsNullOrWhiteSpace(Family) ? "SimHei" : Family,
        Size = SettingValue.Number(Size, 1, 1000, 48),
        Alignment = SettingValue.Enum(Alignment, TextHorizontalAlignment.Center),
        Color = SettingValue.Color(Color, defaultColor)
    };
}

/// <summary>文字的字体、底框、字形描边和阴影属性。</summary>
public sealed record TextToolSettings
{
    public FontSettings Font { get; init; } = new() { Color = TextAnnotation.DefaultTextColor };
    public string BackgroundColor { get; init; } = StrokeToolSettings.White;
    public double BackgroundPadding { get; init; } = 8;
    public bool BackgroundBorder { get; init; } = true;
    public double BackgroundBorderWidth { get; init; } = 2;
    public string StrokeColor { get; init; } = TextAnnotation.DefaultTextColor;
    public double GlyphOutlineWidth { get; init; }
    public ShadowSettings Shadow { get; init; } = new();

    internal TextToolSettings Normalize() => this with
    {
        Font = (Font ?? new() { Color = TextAnnotation.DefaultTextColor }).Normalize(TextAnnotation.DefaultTextColor),
        BackgroundColor = SettingValue.Color(BackgroundColor, StrokeToolSettings.White),
        BackgroundPadding = SettingValue.Number(BackgroundPadding, 0, 1000, 8),
        BackgroundBorderWidth = SettingValue.Number(BackgroundBorderWidth, 0, 1000, 2),
        StrokeColor = SettingValue.Color(StrokeColor, TextAnnotation.DefaultTextColor),
        GlyphOutlineWidth = SettingValue.Number(GlyphOutlineWidth, 0, 1000, 0),
        Shadow = (Shadow ?? new()).Normalize()
    };
}

/// <summary>模糊工具的效果模式。</summary>
public enum EffectMode { Gaussian, Pixelate, Average }

/// <summary>模糊工具的模式及两种效果各自的参数。</summary>
public sealed record EffectToolSettings
{
    public EffectMode Mode { get; init; }
    public double BlurStrength { get; init; } = 10;
    public double PixelateStrength { get; init; } = 10;

    internal EffectToolSettings Normalize() => this with
    {
        Mode = SettingValue.Enum(Mode, EffectMode.Gaussian),
        BlurStrength = SettingValue.Number(BlurStrength, 1, 200, 10),
        PixelateStrength = SettingValue.Number(PixelateStrength, 1, 200, 10)
    };
}

/// <summary>放大镜的默认倍率与区域形状。</summary>
public sealed record MagnifyToolSettings
{
    /// <summary>放大倍率。</summary>
    public double Amount { get; init; } = MagnifyAnnotation.DefaultAmount;

    /// <summary>使用椭圆区域。</summary>
    public bool IsEllipse { get; init; }

    internal MagnifyToolSettings Normalize() => this with
    {
        Amount = SettingValue.Number(Amount, MagnifyAnnotation.MinAmount,
            MagnifyAnnotation.MaxAmount, MagnifyAnnotation.DefaultAmount)
    };
}

/// <summary>高亮色。</summary>
public sealed record HighlightToolSettings
{
    public string Color { get; init; } = "#FFFF00";

    internal HighlightToolSettings Normalize() => this with { Color = SettingValue.Color(Color, "#FFFF00") };
}

/// <summary>气泡的字体、轮廓、填充和尾部设置。</summary>
public sealed record SpeechBalloonToolSettings : StrokeToolSettings
{
    public SpeechBalloonToolSettings()
    {
        FillColor = White;
        StrokeWidth = 2;
    }

    public FontSettings Font { get; init; } = new();
    public int CornerRadius { get; init; } = 4;
    public bool ShowTail { get; init; } = true;

    internal SpeechBalloonToolSettings NormalizeBalloon() => ((SpeechBalloonToolSettings)Normalize(new SpeechBalloonToolSettings())) with
    {
        Font = (Font ?? new()).Normalize(),
        CornerRadius = (int)SettingValue.Number(CornerRadius, 0, 1000, 4)
    };
}

/// <summary>编号的样式、字体外观、轮廓、填充和尾部设置。</summary>
public sealed record NumberToolSettings : StrokeToolSettings
{
    public NumberToolSettings()
    {
        StrokeColor = Transparent;
        FillColor = Red;
    }

    public StepType Style { get; init; } = StepType.Numeric;
    public bool ShowTail { get; init; } = true;
    public double FontSize { get; init; } = 30;
    public bool Bold { get; init; } = true;
    /// <summary>新建编号默认是否使用斜体。</summary>
    public bool Italic { get; init; }
    public string TextColor { get; init; } = White;

    internal NumberToolSettings NormalizeNumber() => ((NumberToolSettings)Normalize(new NumberToolSettings())) with
    {
        StrokeColor = Transparent,
        Bold = true,
        Style = SettingValue.Enum(Style, StepType.Numeric),
        FontSize = SettingValue.Number(FontSize, 1, 1000, 30),
        TextColor = SettingValue.Color(TextColor, White)
    };
}
