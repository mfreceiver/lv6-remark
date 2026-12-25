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
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.ViewModels;

/// <summary>快捷键所属窗口作用域。</summary>
internal enum ShortcutScope
{
    Browser,
    Editor
}

/// <summary>单条快捷键元数据，供底部提示条与 F1 速查卡片共用。</summary>
internal sealed record ShortcutEntry(
    ShortcutScope Scope,
    string Group,
    string Gesture,
    string Description,
    string? HintLabel = null,
    int HintPriority = int.MaxValue,
    string? Condition = null)
{
    internal bool IsPinnedHint => HintLabel is not null;
}

/// <summary>速查卡片中的快捷键分组。</summary>
internal sealed record ShortcutGroup(
    string Title,
    IReadOnlyList<ShortcutEntry> Entries,
    bool IsToolGrid = false);

/// <summary>
/// 浏览窗与编辑窗真实已绑定快捷键的唯一目录（D157）。
/// 工具字母快捷键从 <see cref="MainViewModel.ToolItems"/> 动态生成，不另行维护副本。
/// </summary>
internal static class ShortcutCatalog
{
    internal const string HelpGesture = "F1"; // i18n-ignore: 键盘按键名

    internal static IReadOnlyList<ShortcutEntry> GetBrowserEntries() =>
    [
        // 文件
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFiles, "Ctrl+O", Strings.Shortcut_DescOpenImage, Strings.Shortcut_HintOpen, HintPriority: 1), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFiles, "Ctrl+V", Strings.Shortcut_DescPasteFiles), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFiles, "F5", Strings.Shortcut_DescRefreshFolder, Strings.Shortcut_HintRefresh, HintPriority: 4), // i18n-ignore: 键盘按键名

        // 文件列表
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "Enter", Strings.Shortcut_DescEditSelectedImage, Strings.Shortcut_HintEdit, HintPriority: 2), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "← → ↑ ↓", Strings.Shortcut_DescMoveSelection, Condition: Strings.Shortcut_CondThumbnails),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "↑ ↓", Strings.Shortcut_DescMoveSelection, Condition: Strings.Shortcut_CondDetails),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "Delete", Strings.Shortcut_DescMoveToRecycleBin, Strings.Shortcut_HintDelete, HintPriority: 5), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "Shift+Delete", Strings.Shortcut_DescDeletePermanently), // i18n-ignore: 键盘按键名

        // 预览
        new(ShortcutScope.Browser, Strings.Shortcut_GroupPreview, "Ctrl+0", Strings.Shortcut_DescFitWindow), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupPreview, "Ctrl+1", Strings.Shortcut_DescActualSize), // i18n-ignore: 键盘按键名

        // 全屏
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFullscreen, "← / →", Strings.Shortcut_DescFullscreenPrevNext),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupFullscreen, "Esc", Strings.Shortcut_DescExitFullscreen), // i18n-ignore: 键盘按键名

        // 目录树
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, "↑ / ↓", Strings.Shortcut_DescTreePrevNext),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, "← / →", Strings.Shortcut_DescTreeCollapseExpand),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, "Enter", Strings.Shortcut_DescTreeOpenFolder), // i18n-ignore: 键盘按键名
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, Strings.Shortcut_KeyNumpadPlusMinus, Strings.Shortcut_DescTreeExpandCollapse),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, Strings.Shortcut_KeyNumpadMulDiv, Strings.Shortcut_DescTreeRecursiveExpandCollapse),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupDirectoryTree, "Ctrl+← / → / Enter", Strings.Shortcut_DescTreeRecursiveToggle), // i18n-ignore: 键盘按键名

        // 预览分隔条（D167：左栏底部预览的横向分隔条，上下调整高度）
        new(ShortcutScope.Browser, Strings.Shortcut_GroupPreviewSplitter, "↑ / ↓", Strings.Shortcut_DescSplitterResize),
        new(ShortcutScope.Browser, Strings.Shortcut_GroupPreviewSplitter, "Esc", Strings.Shortcut_DescSplitterCancel), // i18n-ignore: 键盘按键名

        // 帮助
        new(ShortcutScope.Browser, Strings.Shortcut_GroupHelp, HelpGesture, Strings.Shortcut_DescOpenHelp, Strings.Shortcut_HintAll, HintPriority: 0),
    ];

    internal static IReadOnlyList<ShortcutEntry> GetEditorEntries(IReadOnlyList<AnnotationToolItem> toolItems)
    {
        ArgumentNullException.ThrowIfNull(toolItems);

        var entries = new List<ShortcutEntry>
        {
            // 文件、导航与显示
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+O", Strings.Shortcut_DescOpenImage), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+S", Strings.Shortcut_DescSave, Strings.Shortcut_HintSave, HintPriority: 1), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+Shift+S", Strings.Shortcut_DescSaveAs), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+← / →", Strings.Shortcut_DescSwitchImage, Condition: Strings.Shortcut_CondCanvasFocus), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "F5", Strings.Shortcut_DescRefreshCurrentFolder), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+0", Strings.Shortcut_DescFitWindow), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+1", Strings.Shortcut_DescRestoreActualSize), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+H", Strings.Shortcut_DescToggleToolbars), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, HelpGesture, Strings.Shortcut_DescOpenHelp, Strings.Shortcut_HintAll, HintPriority: 0),

            // 编辑操作
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+Z", Strings.Shortcut_DescUndo, Strings.Shortcut_HintUndo, HintPriority: 2), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+Y / Ctrl+Shift+Z", Strings.Shortcut_DescRedo), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+X", Strings.Shortcut_DescCutAnnotation), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+C", Strings.Shortcut_DescCopySmart, Strings.Shortcut_HintCopy, HintPriority: 4), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+Shift+C", Strings.Shortcut_DescCopyAnnotation), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+V", Strings.Shortcut_DescPasteAnnotation), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+D", Strings.Shortcut_DescDuplicateAnnotation), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Delete", Strings.Shortcut_DescDeleteAnnotation), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, Strings.Shortcut_KeyArrows, Strings.Shortcut_DescNudge1px),
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, Strings.Shortcut_KeyShiftArrows, Strings.Shortcut_DescNudge10px),
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Tab", Strings.Shortcut_DescCycleSelection, Condition: Strings.Shortcut_CondCanvasFocus), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Home / End", Strings.Shortcut_DescBringFrontSendBack), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "PageUp / PageDown", Strings.Shortcut_DescForwardBackward), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Alt+↑ / ↓", Strings.Shortcut_DescReorderInList, Condition: Strings.Shortcut_CondAnnotationList), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Enter / Esc", Strings.Shortcut_DescTextEditConfirmCancel), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Esc", Strings.Shortcut_DescEscapeEditor), // i18n-ignore: 键盘按键名
        };

        entries.AddRange(GetToolEntries(toolItems));
        return entries;
    }

    internal static IReadOnlyList<ShortcutEntry> GetToolEntries(IReadOnlyList<AnnotationToolItem> toolItems)
    {
        ArgumentNullException.ThrowIfNull(toolItems);

        var result = new List<ShortcutEntry>(toolItems.Count);
        foreach (var item in toolItems)
        {
            result.Add(new ShortcutEntry(
                ShortcutScope.Editor,
                Strings.Shortcut_GroupTools,
                FormatKey(item.Hotkey),
                item.Title));
        }

        return result;
    }

    internal static IReadOnlyList<ShortcutEntry> GetHintEntries(ShortcutScope scope) => scope switch
    {
        ShortcutScope.Browser =>
        [
            new(ShortcutScope.Browser, Strings.Shortcut_GroupFiles, "Ctrl+O", Strings.Shortcut_DescOpenImage, Strings.Shortcut_HintOpen, HintPriority: 1), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "Enter", Strings.Shortcut_DescEditSelectedImage, Strings.Shortcut_HintEdit, HintPriority: 2), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, Strings.Shortcut_KeyArrows, Strings.Shortcut_DescMoveSelection, Strings.Shortcut_HintBrowse, HintPriority: 3),
            new(ShortcutScope.Browser, Strings.Shortcut_GroupFiles, "F5", Strings.Shortcut_DescRefreshFolder, Strings.Shortcut_HintRefresh, HintPriority: 4), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Browser, Strings.Shortcut_GroupFileList, "Delete", Strings.Shortcut_DescMoveToRecycleBin, Strings.Shortcut_HintDelete, HintPriority: 5), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Browser, Strings.Shortcut_GroupHelp, HelpGesture, Strings.Shortcut_DescOpenHelp, Strings.Shortcut_HintAll, HintPriority: 0),
        ],
        ShortcutScope.Editor =>
        [
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+S", Strings.Shortcut_DescSave, Strings.Shortcut_HintSave, HintPriority: 1), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+Z", Strings.Shortcut_DescUndo, Strings.Shortcut_HintUndo, HintPriority: 2), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+Y", Strings.Shortcut_DescRedo, Strings.Shortcut_HintRedo, HintPriority: 3), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorActions, "Ctrl+C", Strings.Shortcut_DescCopySmart, Strings.Shortcut_HintCopy, HintPriority: 4), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, "Ctrl+←/→", Strings.Shortcut_DescSwitchImage, Strings.Shortcut_HintSwitchImage, HintPriority: 5), // i18n-ignore: 键盘按键名
            new(ShortcutScope.Editor, Strings.Shortcut_GroupEditorFileNavView, HelpGesture, Strings.Shortcut_DescOpenHelp, Strings.Shortcut_HintAll, HintPriority: 0),
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null)
    };

    internal static IReadOnlyList<ShortcutGroup> GetBrowserGroups() => BuildGroups(GetBrowserEntries());

    internal static IReadOnlyList<ShortcutGroup> GetEditorGroups(IReadOnlyList<AnnotationToolItem> toolItems) =>
        BuildGroups(GetEditorEntries(toolItems));

    private static List<ShortcutGroup> BuildGroups(IReadOnlyList<ShortcutEntry> entries)
    {
        var groups = new List<ShortcutGroup>();
        var buckets = new Dictionary<string, List<ShortcutEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!buckets.TryGetValue(entry.Group, out var list))
            {
                list = [];
                buckets[entry.Group] = list;
            }
            list.Add(entry);
        }

        foreach (var (title, list) in buckets)
        {
            groups.Add(new ShortcutGroup(title, list, IsToolGrid: string.Equals(title, Strings.Shortcut_GroupTools, StringComparison.Ordinal)));
        }

        return groups;
    }

    internal static string FormatKey(Key key) => key.ToString();
}
