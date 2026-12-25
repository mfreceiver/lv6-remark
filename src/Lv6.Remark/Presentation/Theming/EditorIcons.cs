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
using Avalonia.Data.Converters;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Presentation.Theming;

/// <summary>为运行时选定的图标提供资源键及对应几何。</summary>
public static class EditorIcons
{
    public const string ActionSave = "Icon_Save";
    public const string ActionSaveAs = "Icon_SaveAs";
    public const string FileOpen = "Icon_FolderOpen";
    public const string Success = "Icon_Success";
    public const string Warning = "Icon_Warning";
    public const string Error = "Icon_Error";
    public const string Delete = "Icon_Delete";
    public const string Question = "Icon_Question";
    public const string AlignLeft = "Icon_AlignLeft";
    public const string AlignCenter = "Icon_AlignCenter";
    public const string AlignRight = "Icon_AlignRight";

    public static readonly FuncValueConverter<string?, Geometry?> GeometryConverter = new(GetGeometry);

    public static readonly FuncValueConverter<bool, Geometry?> MosaicAlternateConverter =
        new(isMosaic => isMosaic ? GetGeometry("Icon_MosaicAlternate") : null);

    public static Geometry? GetGeometry(string? key) =>
        !string.IsNullOrEmpty(key) && Application.Current is { } app &&
        app.TryGetResource(key, app.ActualThemeVariant, out var value)
            ? value as Geometry
            : null;

    public static string ForTool(EditorTool tool) => tool switch
    {
        EditorTool.Rectangle => "Icon_Rectangle",
        EditorTool.Ellipse => "Icon_Ellipse",
        EditorTool.Line => "Icon_Line",
        EditorTool.Arrow => "Icon_Arrow",
        EditorTool.Freehand => "Icon_Freehand",
        EditorTool.Text => "Icon_Text",
        EditorTool.SpeechBalloon => "Icon_SpeechBalloon",
        EditorTool.Step => "Icon_Number",
        EditorTool.Blur or EditorTool.Pixelate or EditorTool.Average => "Icon_Mosaic",
        EditorTool.Magnify => "Icon_Magnify",
        EditorTool.Highlight => "Icon_Highlight",
        _ => "Icon_Select"
    };
}
