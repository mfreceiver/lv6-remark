#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia.Media;
using Avalonia.Styling;
using System.Text.Json.Serialization;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Hosting
{
    /// <summary>编辑器工具样式及窗口偏好。</summary>
    public class ImageEditorOptions
    {
        public static readonly Color PrimaryColor = Color.Parse("#EF4444");
        public static readonly Color SecondaryColor = Colors.White;
        public static readonly Color DefaultShadowColor = Color.Parse(Annotation.DefaultShadowColorHex);

        internal static string ColorToHex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        private static Color HexToColor(string hex) => Color.Parse(hex);

        // Editor
        public EditorTool LastUsedAnnotationTool { get; set; } = EditorTool.Rectangle;
        public string Theme { get; set; } = "Dark";
        public bool UseSystemTheme { get; set; } = true;
        internal ThemeVariant GetThemeVariant() => UseSystemTheme ? ThemeVariant.Default :
            Theme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        public string AccentColorHex { get; set; } = ThemeTokens.DefaultAccentHex;
        [JsonIgnore]
        public Color AccentColor { get => HexToColor(AccentColorHex); set => AccentColorHex = ColorToHex(value); }
        public bool UseSystemAccentColor { get; set; } = true;
        /// <summary>编辑器属性面板是否折叠。</summary>
        public bool PropertyPanelCollapsed { get; set; }
        public bool AnnotationListCollapsed { get; set; }
        public double AnnotationListRatio { get; set; } = 0.4;

        /// <summary>导出 JPEG 的编码质量，范围为 0 至 100。</summary>
        public int ExportJpegQuality { get; set; } = Presentation.Services.ExportSettings.DefaultJpegQuality;

        /// <summary>快速导出使用的目标格式，默认标准 TIFF。</summary>
        public Presentation.Services.ExportFormat QuickExportFormat { get; set; } = Presentation.Services.ExportFormat.Tiff;

        // Shared
        public string BorderColorHex { get; set; } = ColorToHex(PrimaryColor);
        [JsonIgnore]
        public Color BorderColor { get => HexToColor(BorderColorHex); set => BorderColorHex = ColorToHex(value); }

        public string FillColorHex { get; set; } = "#00000000";
        [JsonIgnore]
        public Color FillColor { get => HexToColor(FillColorHex); set => FillColorHex = ColorToHex(value); }

        public int Thickness { get; set; } = 4;
        public int CornerRadius { get; set; } = 4;
        public bool Shadow { get; set; } = false;
        public string ShadowColorHex { get; set; } = Annotation.DefaultShadowColorHex;
        [JsonIgnore]
        public Color ShadowColor { get => HexToColor(ShadowColorHex); set => ShadowColorHex = ColorToHex(value); }
        public double ShadowBlurRadius { get; set; } = Annotation.DefaultShadowBlurRadius;
        public double ShadowOpacity { get; set; } = Annotation.DefaultShadowOpacity;
        public double ShadowOffsetX { get; set; } = Annotation.DefaultShadowOffsetX;
        public double ShadowOffsetY { get; set; } = Annotation.DefaultShadowOffsetY;
        public BorderStyle BorderStyle { get; set; } = BorderStyle.Solid;
        public ArrowStyle ArrowStyle { get; set; } = ArrowStyle.Classic;

        // Text
        public string TextBorderColorHex { get; set; } = TextAnnotation.DefaultTextColor;
        [JsonIgnore]
        public Color TextBorderColor { get => HexToColor(TextBorderColorHex); set => TextBorderColorHex = ColorToHex(value); }

        public string TextTextColorHex { get; set; } = TextAnnotation.DefaultTextColor;
        [JsonIgnore]
        public Color TextTextColor { get => HexToColor(TextTextColorHex); set => TextTextColorHex = ColorToHex(value); }

        public int TextThickness { get; set; } = 0;
        public float TextFontSize { get; set; } = 48;
        public string TextFontFamily { get; set; } = "SimHei";
        public TextHorizontalAlignment TextHorizontalAlignment { get; set; } = TextHorizontalAlignment.Center;
        public bool TextBold { get; set; } = true;
        public bool TextItalic { get; set; } = false;

        public string TextBackgroundColorHex { get; set; } = "#FFFFFFFF";
        public float TextBackgroundPadding { get; set; } = 8;
        public bool TextBackgroundBorder { get; set; } = true;
        public float TextBackgroundBorderWidth { get; set; } = 2;

        // Speech Balloon
        public string SpeechBalloonBorderColorHex { get; set; } = ColorToHex(PrimaryColor);
        [JsonIgnore]
        public Color SpeechBalloonBorderColor { get => HexToColor(SpeechBalloonBorderColorHex); set => SpeechBalloonBorderColorHex = ColorToHex(value); }

        public string SpeechBalloonFillColorHex { get; set; } = ColorToHex(SecondaryColor);
        [JsonIgnore]
        public Color SpeechBalloonFillColor { get => HexToColor(SpeechBalloonFillColorHex); set => SpeechBalloonFillColorHex = ColorToHex(value); }

        public string SpeechBalloonTextColorHex { get; set; } = ColorToHex(PrimaryColor);
        [JsonIgnore]
        public Color SpeechBalloonTextColor { get => HexToColor(SpeechBalloonTextColorHex); set => SpeechBalloonTextColorHex = ColorToHex(value); }

        public int SpeechBalloonThickness { get; set; } = 2;
        public int SpeechBalloonCornerRadius { get; set; } = SpeechBalloonAnnotation.DefaultCornerRadius;
        public float SpeechBalloonFontSize { get; set; } = 48;
        public string SpeechBalloonFontFamily { get; set; } = "SimHei";
        public TextHorizontalAlignment SpeechBalloonTextHorizontalAlignment { get; set; } = TextHorizontalAlignment.Center;
        public bool SpeechBalloonTextBold { get; set; } = true;
        public bool SpeechBalloonTextItalic { get; set; } = false;
        public bool SpeechBalloonTail { get; set; } = true;

        // Step
        public string StepBorderColorHex { get; set; } = "#00000000";
        [JsonIgnore]
        public Color StepBorderColor { get => HexToColor(StepBorderColorHex); set => StepBorderColorHex = ColorToHex(value); }

        public string StepFillColorHex { get; set; } = ColorToHex(PrimaryColor);
        [JsonIgnore]
        public Color StepFillColor { get => HexToColor(StepFillColorHex); set => StepFillColorHex = ColorToHex(value); }

        public string StepTextColorHex { get; set; } = ColorToHex(SecondaryColor);
        [JsonIgnore]
        public Color StepTextColor { get => HexToColor(StepTextColorHex); set => StepTextColorHex = ColorToHex(value); }

        public int StepThickness { get; set; } = 4;
        public float StepFontSize { get; set; } = 30;
        public bool StepTextBold { get; set; } = true;
        /// <summary>新建编号默认是否使用斜体。</summary>
        public bool StepTextItalic { get; set; }
        public StepType StepType { get; set; } = StepType.Numeric;
        public bool StepTail { get; set; } = true;

        // Highlight
        public string HighlightFillColorHex { get; set; } = ColorToHex(Colors.Yellow);
        [JsonIgnore]
        public Color HighlightFillColor { get => HexToColor(HighlightFillColorHex); set => HighlightFillColorHex = ColorToHex(value); }

        // Effects
        public EffectMode BlurEffectMode { get; set; } = EffectMode.GaussianBlur;
        public float BlurStrength { get; set; } = 10;
        public float PixelateStrength { get; set; } = 10;

        /// <summary>新建放大镜的倍率。</summary>
        public float MagnifyAmount { get; set; } = MagnifyAnnotation.DefaultAmount;

        /// <summary>新建放大镜是否使用椭圆区域。</summary>
        public bool MagnifyEllipse { get; set; }

        public Dictionary<EditorTool, ShapeToolStyle> ShapeStyles { get; set; } = new();
        public Dictionary<EditorTool, ShadowToolStyle> ShadowStyles { get; set; } = new();

        internal ShapeToolStyle GetShapeStyle(EditorTool tool)
        {
            if (!ShapeStyles.TryGetValue(tool, out var style))
            {
                style = new ShapeToolStyle
                {
                    BorderColorHex = BorderColorHex,
                    FillColorHex = FillColorHex,
                    LastFillColorHex = Color.TryParse(FillColorHex, out var fill) && fill.A > 0
                        ? FillColorHex : ColorToHex(PrimaryColor),
                    Thickness = Thickness,
                    CornerRadius = CornerRadius,
                    BorderStyle = BorderStyle
                };
                ShapeStyles.Add(tool, style);
            }
            return style;
        }

        internal ShadowToolStyle GetShadowStyle(EditorTool tool)
        {
            if (!ShadowStyles.TryGetValue(tool, out var style))
            {
                style = new ShadowToolStyle
                {
                    Enabled = Shadow,
                    ColorHex = ShadowColorHex,
                    BlurRadius = ShadowBlurRadius,
                    Opacity = ShadowOpacity,
                    OffsetX = ShadowOffsetX,
                    OffsetY = ShadowOffsetY
                };
                ShadowStyles.Add(tool, style);
            }
            return style;
        }

        // Recent image files
        public List<string> RecentImageFiles { get; set; } = new List<string>();
        public int MaxRecentImageFiles { get; set; } = 10;
        public bool RecordRecentFiles { get; set; } = true;

        public void AddRecentImageFile(string filePath)
        {
            if (!RecordRecentFiles || string.IsNullOrEmpty(filePath)) return;

            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            RecentImageFiles.RemoveAll(path => comparer.Equals(path, filePath));
            RecentImageFiles.Insert(0, filePath);

            if (RecentImageFiles.Count > MaxRecentImageFiles)
            {
                RecentImageFiles.RemoveRange(MaxRecentImageFiles, RecentImageFiles.Count - MaxRecentImageFiles);
            }
        }
    }

    /// <summary>独立记忆一个形状工具的外观。</summary>
    public sealed class ShapeToolStyle
    {
        public string BorderColorHex { get; set; } = "#FFEF4444";
        public string FillColorHex { get; set; } = "#00000000";
        public string LastFillColorHex { get; set; } = "#FFEF4444";
        public int Thickness { get; set; } = 4;
        public int CornerRadius { get; set; } = 4;
        public BorderStyle BorderStyle { get; set; } = BorderStyle.Solid;
    }

    /// <summary>独立记忆一个工具的阴影。</summary>
    public sealed class ShadowToolStyle
    {
        public bool Enabled { get; set; }
        public string ColorHex { get; set; } = Annotation.DefaultShadowColorHex;
        public double BlurRadius { get; set; } = Annotation.DefaultShadowBlurRadius;
        public double Opacity { get; set; } = Annotation.DefaultShadowOpacity;
        public double OffsetX { get; set; } = Annotation.DefaultShadowOffsetX;
        public double OffsetY { get; set; } = Annotation.DefaultShadowOffsetY;
    }
}
