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

using Avalonia.Input;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.ViewModels;

public partial class MainViewModel
{
    /// <summary>编辑工具栏与键盘快捷键共用的工具项。</summary>
    public IReadOnlyList<AnnotationToolItem> ToolItems { get; } =
    [
        new(EditorTool.Select, Key.V, Strings.ToolTip_Select_Title, Strings.ToolTip_Select_Description),
        new(EditorTool.Rectangle, Key.R, Strings.ToolTip_Rectangle_Title, Strings.ToolTip_Rectangle_Description, startsToolGroup: true),
        new(EditorTool.Ellipse, Key.E, Strings.ToolTip_Ellipse_Title, Strings.ToolTip_Ellipse_Description),
        new(EditorTool.Line, Key.L, Strings.ToolTip_Line_Title, Strings.ToolTip_Line_Description),
        new(EditorTool.Arrow, Key.A, Strings.ToolTip_Arrow_Title, Strings.ToolTip_Arrow_Description),
        new(EditorTool.Freehand, Key.F, Strings.ToolTip_Freehand_Title, Strings.ToolTip_Freehand_Description),
        new(EditorTool.Text, Key.T, Strings.ToolTip_Text_Title, Strings.ToolTip_Text_Description, startsToolGroup: true),
        new(EditorTool.SpeechBalloon, Key.O, Strings.ToolTip_SpeechBalloon_Title, Strings.ToolTip_SpeechBalloon_Description),
        new(EditorTool.Step, Key.N, Strings.ToolTip_Step_Title, Strings.ToolTip_Step_Description),
        new(EditorTool.Highlight, Key.H, Strings.ToolTip_Highlight_Title, Strings.ToolTip_Highlight_Description, startsToolGroup: true),
        new(EditorTool.Blur, Key.B, Strings.ToolTip_Blur_Title, Strings.ToolTip_Blur_Description),
        new(EditorTool.Magnify, Key.M, Strings.ToolTip_Magnify_Title, Strings.ToolTip_Magnify_Description),
    ];

    private void RefreshToolShortcuts()
    {
        // 快捷键徽标恒开（不提供“显示工具快捷键”设置）。
        foreach (var item in ToolItems)
            item.ShowShortcut = true;
    }

    internal bool TrySelectToolForToolbarHotkey(Key key)
    {
        foreach (var item in ToolItems)
        {
            if (item.Hotkey == key)
            {
                SelectTool(item.Tool);
                return true;
            }
        }

        return false;
    }

    private void UpdateToolbarActiveStates()
    {
        foreach (var item in ToolItems)
        {
            item.IsActive = item.Tool == ActiveTool || item.Tool == EditorTool.Blur && ActiveTool is (EditorTool.Pixelate or EditorTool.Average);
        }
    }
}
