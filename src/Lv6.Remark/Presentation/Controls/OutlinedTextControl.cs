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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Helpers;

namespace Lv6.Remark.Presentation.Controls;

/// <summary>绘制文字标注的底框及独立的字形描边。</summary>
public class OutlinedTextControl : Control
{
    public static readonly StyledProperty<TextAnnotation?> AnnotationProperty =
        AvaloniaProperty.Register<OutlinedTextControl, TextAnnotation?>(nameof(Annotation));

    public TextAnnotation? Annotation
    {
        get => GetValue(AnnotationProperty);
        set => SetValue(AnnotationProperty, value);
    }

    static OutlinedTextControl()
    {
        AffectsRender<OutlinedTextControl>(AnnotationProperty);
        AffectsMeasure<OutlinedTextControl>(AnnotationProperty);
    }

    public OutlinedTextControl() => ClipToBounds = true;

    internal static double BorderWidth(TextAnnotation annotation) =>
        annotation.BackgroundBorder ? Math.Max(0, annotation.BackgroundBorderWidth) : 0;

    internal static double TextPadding(TextAnnotation annotation) =>
        Math.Max(0, annotation.BackgroundPadding) + Math.Max(0, annotation.StrokeWidth) / 2;

    internal static FontFamily? BatchFont =>
        Application.Current?.Resources.TryGetValue("BatchAnnotationFont", out var batch) == true ? batch as FontFamily : null;

    internal static void DrawLabel(DrawingContext context, FormattedText text, Point origin, Color color)
    {
        if (BatchFont is null)
            context.DrawText(text, origin);
        else if (text.BuildGeometry(origin) is { } geometry)
            context.DrawGeometry(new SolidColorBrush(color), null, geometry);
    }

    internal static FontFamily ResolveFontFamily(string? family)
    {
        if (BatchFont is { } fixedFamily) return fixedFamily;
        var requested = string.IsNullOrWhiteSpace(family) ? "SimHei" : family;
        return new FontFamily($"{requested}, Microsoft YaHei, Microsoft YaHei UI, {FontFamily.DefaultFontFamilyName}"); // i18n-ignore: 字体回退链名称
    }

    private static TextLayout? CreateLayout(TextAnnotation annotation, string text, double width, IBrush foreground)
    {
        if (!RenderGuard.IsValidFontSize(annotation.FontSize)) return null;

        var typeface = new Typeface(ResolveFontFamily(annotation.FontFamily),
            annotation.IsItalic ? FontStyle.Italic : FontStyle.Normal,
            annotation.IsBold ? FontWeight.Bold : FontWeight.Normal);
        return new TextLayout(text, typeface, annotation.FontSize, foreground,
            TextHorizontalAlignmentHelper.ToAvaloniaTextAlignment(annotation.HorizontalAlignment),
            TextWrapping.Wrap, maxWidth: width);
    }

    internal static Size MeasureNaturalSize(TextAnnotation annotation, double? outerWidth = null, string? text = null)
    {
        double insets = 2 * (BorderWidth(annotation) + TextPadding(annotation));
        double width = outerWidth is double fixedWidth ? Math.Max(0.01, fixedWidth - insets) : double.PositiveInfinity;
        using var layout = CreateLayout(annotation, text ?? annotation.Text, width, Brushes.Black);
        if (layout is null)
        {
            // 字号无效时不排版文字，保留标注自身的底框尺寸，避免把 NaN／无穷度量带进布局。
            var bounds = annotation.GetBounds();
            return new Size(Math.Max(0.01, outerWidth ?? bounds.Width), Math.Max(0, bounds.Height));
        }

        return new Size(outerWidth ?? Math.Ceiling(layout.WidthIncludingTrailingWhitespace + insets),
            Math.Ceiling(layout.Height + insets));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Annotation is not { } annotation) return;

        var box = new Rect(Bounds.Size);
        double borderWidth = Math.Min(BorderWidth(annotation), Math.Min(box.Width, box.Height));
        if (RenderGuard.TryParseColor(annotation.BackgroundColor, out var backgroundColor))
        {
            context.DrawRectangle(new SolidColorBrush(backgroundColor), null, box);
        }

        bool hasStroke = RenderGuard.TryParseColor(annotation.StrokeColor, out var strokeColor);
        if (borderWidth > 0 && hasStroke)
        {
            context.DrawRectangle(null, new Pen(new SolidColorBrush(strokeColor), borderWidth), box.Deflate(borderWidth / 2));
        }

        double inset = BorderWidth(annotation) + TextPadding(annotation);
        double contentWidth = box.Width - 2 * inset;
        if (contentWidth <= 0 || box.Height <= 2 * inset || string.IsNullOrEmpty(annotation.Text)) return;
        if (!RenderGuard.IsValidFontSize(annotation.FontSize)
            || !RenderGuard.TryParseColor(annotation.TextColor, out var textColor))
        {
            return;
        }

        var foreground = new SolidColorBrush(textColor);
        using var layout = CreateLayout(annotation, annotation.Text, contentWidth, foreground);
        if (layout is null) return;
        var origin = new Point(inset, Math.Max(inset, (box.Height - layout.Height) / 2));

        bool outlines = BatchFont is not null;
        if (outlines || annotation.StrokeWidth > 0 && hasStroke)
        {
            var pen = annotation.StrokeWidth > 0 && hasStroke
                ? new Pen(new SolidColorBrush(strokeColor), annotation.StrokeWidth, lineJoin: PenLineJoin.Round)
                : null;
            double y = origin.Y;
            foreach (var line in layout.TextLines)
            {
                double x = origin.X + line.Start;
                foreach (var run in line.TextRuns)
                {
                    if (run is ShapedTextRun shaped)
                    {
                        var glyphs = shaped.GlyphRun;
                        // 字形轮廓自带基线偏移。桌面保留现有描边位置。
                        double baseline = y + line.Baseline - (outlines ? glyphs.BaselineOrigin.Y : 0);
                        using (context.PushTransform(Matrix.CreateTranslation(x, baseline)))
                        {
                            context.DrawGeometry(outlines ? foreground : null, pen, glyphs.BuildGeometry());
                        }
                        x += shaped.Size.Width;
                    }
                    else if (run is DrawableTextRun drawable)
                    {
                        x += drawable.Size.Width;
                    }
                }
                y += line.Height;
            }
        }

        if (!outlines) layout.Draw(context, origin);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Annotation is not { } annotation) return default;
        var bounds = annotation.GetBounds();
        var size = MeasureNaturalSize(annotation, bounds.Width);
        return new Size(size.Width, Math.Max(bounds.Height, size.Height));
    }
}
