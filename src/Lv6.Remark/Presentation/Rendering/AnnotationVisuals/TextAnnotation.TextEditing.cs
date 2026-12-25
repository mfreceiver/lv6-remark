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
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Helpers;
using SkiaSharp;

namespace Lv6.Remark.Core.Annotations;

public partial class TextAnnotation
{
    internal AnnotationTextBox CreateTextEditor(bool creating = false)
    {
        var editor = new AnnotationTextBox
        {
            Text = Text,
            CornerRadius = new CornerRadius(0),
            HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            AcceptsReturn = true,
            TextWrapping = creating ? TextWrapping.NoWrap : TextWrapping.Wrap,
            MinWidth = 0,
            MinHeight = 0,
            UseLayoutRounding = false,
            Tag = this
        };

        UpdateTextEditorAppearance(editor);
        Presentation.Rendering.AnnotationVisualHelpers.ApplyRotationTransform(editor, RotationAngle);
        return editor;
    }

    internal void UpdateTextEditorAppearance(AnnotationTextBox editor)
    {
        editor.ApplyColors(new SolidColorBrush(Color.Parse(TextColor)),
            new SolidColorBrush(Color.Parse(BackgroundColor)), new SolidColorBrush(Color.Parse(StrokeColor)),
            new Thickness(OutlinedTextControl.BorderWidth(this)));
        editor.Padding = new Thickness(OutlinedTextControl.TextPadding(this));
        editor.FontSize = FontSize;
        editor.FontFamily = OutlinedTextControl.ResolveFontFamily(FontFamily);
        editor.FontWeight = IsBold ? FontWeight.Bold : FontWeight.Normal;
        editor.FontStyle = IsItalic ? FontStyle.Italic : FontStyle.Normal;
        editor.TextAlignment = TextHorizontalAlignmentHelper.ToAvaloniaTextAlignment(HorizontalAlignment);

        editor.Effect = ShadowEnabled ? ShadowEffectHelper.CreateDropShadow(this) : null;
    }

    internal void SetCreatedText(string text)
    {
        Text = text;
        var size = OutlinedTextControl.MeasureNaturalSize(this);
        EndPoint = new SKPoint(StartPoint.X + (float)size.Width, StartPoint.Y + (float)size.Height);
    }
}

internal sealed class AnnotationTextBox : TextBox
{
    private Border? _border;
    private TextPresenter? _presenter;
    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _border = e.NameScope.Find<Border>("PART_BorderElement");
        _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        ApplyTemplateColors();
    }

    internal void ApplyColors(IBrush foreground, IBrush background, IBrush border, Thickness thickness)
    {
        Foreground = foreground;
        CaretBrush = foreground;
        Background = background;
        BorderBrush = border;
        BorderThickness = thickness;
        ApplyTemplateColors();
    }

    private void ApplyTemplateColors()
    {
        // 应用主题直接设置模板部件，使用本地值保留标注的底框和字色。
        if (_border is not null)
        {
            _border.Background = Background;
            _border.BorderBrush = BorderBrush;
            _border.BorderThickness = BorderThickness;
            _border.CornerRadius = default;
        }
        if (_presenter is not null)
            _presenter.Foreground = Foreground;
    }
}
