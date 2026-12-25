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
using Avalonia.Media;
using Lv6.Remark.Presentation.Helpers;

namespace Lv6.Remark.Core.Annotations;

public partial class SpeechBalloonAnnotation
{
    internal AnnotationTextBox CreateTextEditor()
    {
        var editor = new AnnotationTextBox
        {
            Text = Text,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinWidth = 0,
            MinHeight = 0,
            UseLayoutRounding = false,
            Padding = new Thickness(12),
            Tag = this
        };

        UpdateTextEditorAppearance(editor);
        return editor;
    }

    internal void UpdateTextEditorAppearance(AnnotationTextBox editor)
    {
        editor.FontSize = FontSize;
        editor.FontFamily = Presentation.Controls.OutlinedTextControl.ResolveFontFamily(FontFamily);
        editor.FontWeight = IsBold ? FontWeight.Bold : FontWeight.Normal;
        editor.FontStyle = IsItalic ? FontStyle.Italic : FontStyle.Normal;
        editor.TextAlignment = TextHorizontalAlignmentHelper.ToAvaloniaTextAlignment(HorizontalAlignment);

        editor.ApplyColors(new SolidColorBrush(Color.Parse(TextColor)),
            Brushes.Transparent, Brushes.Transparent, default);
    }
}
