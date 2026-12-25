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

using Avalonia.Controls;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.ViewModels;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;

namespace Lv6.Remark.Core.Abstractions;

/// <summary>
/// 标注工具栏的状态和命令。
/// </summary>
public interface IAnnotationToolbarAdapter : INotifyPropertyChanged
{
    EditorTool ActiveTool { get; set; }
    string StrokeColor { get; set; }
    string FillColor { get; set; }
    string TextColor { get; set; }
    string SelectedFontFamily { get; set; }
    TextHorizontalAlignment SelectedTextHorizontalAlignment { get; set; }
    BorderStyle SelectedBorderStyle { get; set; }
    ArrowStyle SelectedArrowStyle { get; set; }
    StepType SelectedStepType { get; set; }
    IReadOnlyList<string> AvailableFontFamilies { get; }
    IReadOnlyList<TextHorizontalAlignment> AvailableTextHorizontalAlignments { get; }
    IReadOnlyList<BorderStyle> AvailableBorderStyles { get; }
    IReadOnlyList<ArrowStyle> AvailableArrowStyles { get; }
    IReadOnlyList<StepType> AvailableStepTypes { get; }
    IBrush SelectedColorBrush { get; set; }
    IBrush FillColorBrush { get; set; }
    IBrush TextColorBrush { get; set; }
    float StrokeWidth { get; set; }
    int CornerRadius { get; set; }
    float FontSize { get; set; }
    float EffectStrength { get; set; }
    float EffectStrengthMaximum { get; }
    /// <summary>放大倍率。</summary>
    float MagnifyAmount { get; set; }
    /// <summary>区域形状在矩形、椭圆选项中的位置。</summary>
    int MagnifyShapeIndex { get; set; }
    /// <summary>当前工具或对象是否为放大镜。</summary>
    bool ShowMagnify { get; }
    /// <summary>当前图片的像素尺寸。</summary>
    string ImageDimensions { get; }
    bool ShadowEnabled { get; set; }
    IBrush ShadowColorBrush { get; set; }
    double ShadowBlurRadius { get; set; }
    double ShadowOpacity { get; set; }
    double ShadowOffsetX { get; set; }
    double ShadowOffsetY { get; set; }
    bool SpeechBalloonTail { get; set; }
    bool TextBold { get; set; }
    bool TextItalic { get; set; }
    /// <summary>编号工具或所选编号是否使用斜体。</summary>
    bool NumberIsItalic
    {
        get => TextItalic;
        set => TextItalic = value;
    }
    string ActiveToolIcon { get; }
    string ActiveToolName { get; }
    bool CanUndo { get; }
    bool CanRedo { get; }
    bool HasSelection { get; }
    bool HasAnnotations { get; }
    bool ShowBorderColor { get; }
    /// <summary>是否使用独立的边框或描边颜色行。</summary>
    bool ShowStandaloneBorderColor { get; }
    bool ShowFillColor { get; }
    bool ShowTextColor { get; }
    bool ShowThickness { get; }
    bool ShowFontSize { get; }
    bool ShowStepStartNumber { get; }
    bool ShowStepType { get; }
    bool ShowTextHorizontalAlignment { get; }
    bool ShowFontFamily { get; }
    bool ShowBorderStyle { get; }
    bool ShowArrowStyle { get; }
    bool ShowCornerRadius { get; }
    bool ShowStrength { get; }
    bool ShowEffectStrength { get; }
    bool ShowTextStyle { get; }
    bool ShowShadow { get; }
    bool ShowToolOptions { get; }
    bool ShowToolOptionsSeparator { get; }
    bool ShowFileMenu { get; }
    IReadOnlyList<AnnotationToolItem> ToolItems { get; }
    ReadOnlyObservableCollection<MenuItem> RecentImageMenuItems { get; }
    ReadOnlyObservableCollection<string> RecentImageFiles { get; }
    bool HasRecentImageFiles { get; }
    int NumberCounter { get; }
    /// <summary>下一编号被占用时显示的替换结果。</summary>
    string? NextNumberConflict { get; }
    /// <summary>提交下一编号，跳过已占用的号码。</summary>
    void SetNextNumber(int number);
    /// <summary>清除下一编号的冲突提示。</summary>
    void ClearNextNumberConflict();
    /// <summary>编号工具固定字体的显示名称。</summary>
    string NumberFontFamilyDisplayName { get; }
    /// <summary>提示用户通过画布手柄调整气泡尾巴。</summary>

    /// <summary>当前所选标注是否为编号。</summary>
    bool HasSelectedNumber { get; }

    /// <summary>所选标注的编号。与其他标注冲突时交换编号。</summary>
    int SelectedNumber { get; set; }
    int EffectModeIndex { get; set; }
    bool ShowTextBackground { get; }
    bool ShowEmptyProperties { get; }

    /// <summary>属性面板的标题。</summary>
    string PropertyPanelTitle { get; }

    /// <summary>是否显示多选操作提示。</summary>
    bool ShowMultipleSelectionHint { get; }
    string EffectStrengthLabel { get; }
    string StrokeColorLabel { get; }
    string StrokeWidthLabel { get; }
    string FillColorLabel { get; }
    bool ShowFillToggle { get; }
    bool FillEnabled { get; set; }
    Color TextBackgroundColor { get; set; }
    double TextBackgroundPadding { get; set; }
    bool TextBackgroundBorder { get; set; }
    double TextBackgroundBorderWidth { get; set; }
    bool HasPreviewImage { get; }

    /// <summary>画布是否可编辑标注。</summary>
    bool CanEditDocument => HasPreviewImage;
    IReadOnlyList<int> WidthOptions { get; }
    ICommand OpenImageCommand { get; }
    ICommand SaveCommand { get; }
    ICommand SaveAsCommand { get; }
    ICommand OpenRecentImageCommand { get; }
    void SelectTool(EditorTool tool);
    void Undo();
    void Redo();
    void DeleteSelection();
}
