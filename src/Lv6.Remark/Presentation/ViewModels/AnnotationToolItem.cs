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
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.ViewModels;

/// <summary>编辑工具栏按钮及对应的键盘操作。</summary>
public sealed class AnnotationToolItem : ViewModelBase
{
    internal AnnotationToolItem(EditorTool tool, Key hotkey, string title, string description, bool startsToolGroup = false)
    {
        Tool = tool;
        StartsToolGroup = startsToolGroup;
        Hotkey = hotkey;
        Title = title;
        Description = description;
        _titleWithHotkey = string.Format(Strings.ToolTip_TitleWithHotkey, title, hotkey);
    }

    private readonly string _titleWithHotkey;
    private bool _isActive;
    private bool _showShortcut;

    public EditorTool Tool { get; }
    /// <summary>是否在按钮前显示分组分隔线。</summary>
    public bool StartsToolGroup { get; }
    public Key Hotkey { get; }
    public string Title { get; }
    public string Description { get; }
    public string ToolTipTitle => ShowShortcut ? _titleWithHotkey : Title;
    public string Icon => EditorIcons.ForTool(Tool);
    public bool IsMosaic => Tool == EditorTool.Blur;

    public bool ShowShortcut
    {
        get => _showShortcut;
        internal set
        {
            if (SetProperty(ref _showShortcut, value))
                OnPropertyChanged(nameof(ToolTipTitle));
        }
    }

    public bool IsActive
    {
        get => _isActive;
        internal set => SetProperty(ref _isActive, value);
    }
}
