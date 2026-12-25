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
using Lv6.Remark.Core.Abstractions;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;

namespace Lv6.Remark.Presentation.ViewModels;

/// <summary>
/// 将编辑器视图模型接入标注工具栏。
/// </summary>
public sealed class EditorToolbarAdapter : IAnnotationToolbarAdapter, IDisposable
{
    private static readonly IReadOnlyList<int> ShapeStrokeWidths = [1, 2, 4, 6, 8, 10, 12, 16, 20];
    private readonly MainViewModel _viewModel;
    private readonly ObservableCollection<MenuItem> _recentImageMenuItems = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public EditorToolbarAdapter(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        RecentImageMenuItems = new ReadOnlyObservableCollection<MenuItem>(_recentImageMenuItems);

        if (_viewModel.RecentImageFiles is INotifyCollectionChanged recentFiles)
        {
            recentFiles.CollectionChanged += OnRecentImageFilesChanged;
        }

        SyncRecentImageMenuItems();
    }

    public void Dispose()
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_viewModel.RecentImageFiles is INotifyCollectionChanged recentFiles)
            recentFiles.CollectionChanged -= OnRecentImageFilesChanged;
        PropertyChanged = null;
        _recentImageMenuItems.Clear();
    }

    public ReadOnlyObservableCollection<MenuItem> RecentImageMenuItems { get; }
    /// <summary>编辑工具栏与键盘快捷键共用的工具项。</summary>
    public IReadOnlyList<AnnotationToolItem> ToolItems => _viewModel.ToolItems;

    public int NumberCounter => _viewModel.NumberCounter;
    /// <inheritdoc/>
    public string? NextNumberConflict => _viewModel.NextNumberConflict;
    /// <inheritdoc/>
    public void SetNextNumber(int number) => _viewModel.SetNextNumber(number);
    /// <inheritdoc/>
    public void ClearNextNumberConflict() => _viewModel.NextNumberConflict = null;
    /// <inheritdoc/>
    public string NumberFontFamilyDisplayName => MainViewModel.NumberFontFamilyDisplayName;
    /// <inheritdoc/>

    /// <inheritdoc/>
    public bool HasSelectedNumber => _viewModel.HasSelectedNumber;

    /// <inheritdoc/>
    public int SelectedNumber
    {
        get => _viewModel.SelectedNumber;
        set => _viewModel.SelectedNumber = value;
    }

    public int EffectModeIndex
    {
        get => _viewModel.EffectModeIndex;
        set => _viewModel.EffectModeIndex = value;
    }

    public bool ShowTextBackground => _viewModel.ShowTextBackground;

    public bool ShowEmptyProperties => _viewModel.ShowEmptyProperties;

    /// <summary>选择了多个标注时显示操作提示。</summary>
    public bool ShowMultipleSelectionHint => _viewModel.SelectedAnnotationCount > 1;

    public string EffectStrengthLabel => _viewModel.EffectStrengthLabel;

    public string StrokeColorLabel => _viewModel.StrokeColorLabel;

    public string StrokeWidthLabel => _viewModel.StrokeWidthLabel;

    public string FillColorLabel => _viewModel.FillColorLabel;

    public bool ShowFillToggle => _viewModel.ShowFillToggle;

    public bool FillEnabled
    {
        get => _viewModel.FillEnabled;
        set => _viewModel.FillEnabled = value;
    }

    public Color TextBackgroundColor
    {
        get => _viewModel.TextBackgroundColor;
        set => _viewModel.TextBackgroundColor = value;
    }

    public double TextBackgroundPadding
    {
        get => _viewModel.TextBackgroundPadding;
        set => _viewModel.TextBackgroundPadding = value;
    }

    /// <summary>文字底色开关。重新开启时恢复上次显示的底色。</summary>
    public bool TextBackgroundEnabled
    {
        get => _viewModel.TextBackgroundEnabled;
        set => _viewModel.TextBackgroundEnabled = value;
    }

    public bool TextBackgroundBorder
    {
        get => _viewModel.TextBackgroundBorder;
        set => _viewModel.TextBackgroundBorder = value;
    }

    public double TextBackgroundBorderWidth
    {
        get => _viewModel.TextBackgroundBorderWidth;
        set => _viewModel.TextBackgroundBorderWidth = value;
    }

    public bool HasPreviewImage => _viewModel.HasPreviewImage;
    public bool CanEditDocument => _viewModel.CanEditDocument;

    public IReadOnlyList<int> WidthOptions => ShapeStrokeWidths;

    public EditorTool ActiveTool
    {
        get => _viewModel.ActiveTool;
        set => _viewModel.ActiveTool = value;
    }

    public string StrokeColor
    {
        get => _viewModel.SelectedColor;
        set => _viewModel.SelectedColor = value;
    }

    public string FillColor
    {
        get => _viewModel.FillColor;
        set => _viewModel.FillColor = value;
    }

    public string TextColor
    {
        get => _viewModel.TextColor;
        set => _viewModel.TextColor = value;
    }

    public string SelectedFontFamily
    {
        get => _viewModel.SelectedFontFamily;
        set => _viewModel.SelectedFontFamily = value;
    }

    public TextHorizontalAlignment SelectedTextHorizontalAlignment
    {
        get => _viewModel.SelectedTextHorizontalAlignment;
        set => _viewModel.SelectedTextHorizontalAlignment = value;
    }

    public BorderStyle SelectedBorderStyle
    {
        get => _viewModel.SelectedBorderStyle;
        set => _viewModel.SelectedBorderStyle = value;
    }

    public ArrowStyle SelectedArrowStyle
    {
        get => _viewModel.SelectedArrowStyle;
        set => _viewModel.SelectedArrowStyle = value;
    }

    public StepType SelectedStepType
    {
        get => _viewModel.SelectedStepType;
        set => _viewModel.SelectedStepType = value;
    }

    public IReadOnlyList<string> AvailableFontFamilies => _viewModel.AvailableFontFamilies;

    public IReadOnlyList<TextHorizontalAlignment> AvailableTextHorizontalAlignments => _viewModel.AvailableTextHorizontalAlignments;

    public IReadOnlyList<BorderStyle> AvailableBorderStyles => _viewModel.AvailableBorderStyles;

    public IReadOnlyList<ArrowStyle> AvailableArrowStyles => _viewModel.AvailableArrowStyles;


    public IReadOnlyList<StepType> AvailableStepTypes => _viewModel.AvailableStepTypes;

    public float StrokeWidth
    {
        get => _viewModel.StrokeWidth;
        set => _viewModel.StrokeWidth = value;
    }

    public int CornerRadius
    {
        get => _viewModel.CornerRadius;
        set => _viewModel.CornerRadius = value;
    }

    public float FontSize
    {
        get => _viewModel.FontSize;
        set => _viewModel.FontSize = value;
    }

    public float EffectStrength
    {
        get => _viewModel.EffectStrength;
        set => _viewModel.EffectStrength = value;
    }

    public float EffectStrengthMaximum => _viewModel.EffectStrengthMaximum;

    /// <inheritdoc />
    public float MagnifyAmount
    {
        get => _viewModel.MagnifyAmount;
        set => _viewModel.MagnifyAmount = value;
    }

    /// <inheritdoc />
    public int MagnifyShapeIndex
    {
        get => _viewModel.MagnifyShapeIndex;
        set => _viewModel.MagnifyShapeIndex = value;
    }

    /// <inheritdoc />
    public bool ShowMagnify => _viewModel.ShowMagnify;

    /// <inheritdoc />
    public string ImageDimensions => _viewModel.ImageDimensions;

    public bool ShadowEnabled
    {
        get => _viewModel.ShadowEnabled;
        set => _viewModel.ShadowEnabled = value;
    }

    public IBrush ShadowColorBrush
    {
        get => _viewModel.ShadowColorBrush;
        set => _viewModel.ShadowColorBrush = value;
    }

    public double ShadowBlurRadius
    {
        get => _viewModel.ShadowBlurRadius;
        set => _viewModel.ShadowBlurRadius = value;
    }

    public double ShadowOpacity
    {
        get => _viewModel.ShadowOpacity;
        set => _viewModel.ShadowOpacity = value;
    }

    public double ShadowOffsetX
    {
        get => _viewModel.ShadowOffsetX;
        set => _viewModel.ShadowOffsetX = value;
    }

    public double ShadowOffsetY
    {
        get => _viewModel.ShadowOffsetY;
        set => _viewModel.ShadowOffsetY = value;
    }

    public bool SpeechBalloonTail
    {
        get => _viewModel.SpeechBalloonTail;
        set => _viewModel.SpeechBalloonTail = value;
    }

    public bool TextBold
    {
        get => _viewModel.TextBold;
        set => _viewModel.TextBold = value;
    }

    public bool TextItalic
    {
        get => _viewModel.TextItalic;
        set => _viewModel.TextItalic = value;
    }

    /// <summary>编号工具或所选编号是否使用斜体。</summary>
    public bool NumberIsItalic
    {
        get => _viewModel.TextItalic;
        set => _viewModel.TextItalic = value;
    }

    public bool CanUndo => _viewModel.CanUndo;

    public bool CanRedo => _viewModel.CanRedo;

    public bool HasSelection => _viewModel.HasSelectedAnnotation || _viewModel.SelectedAnnotationCount > 1;

    public bool HasAnnotations => _viewModel.HasAnnotations;

    public bool ShowBorderColor => _viewModel.ShowBorderColor;
    /// <inheritdoc/>
    public bool ShowStandaloneBorderColor => _viewModel.ShowStandaloneBorderColor;

    public bool ShowFillColor => _viewModel.ShowFillColor;

    public bool ShowTextColor => _viewModel.ShowTextColor;

    public bool ShowThickness => _viewModel.ShowThickness;

    public bool ShowFontSize => _viewModel.ShowFontSize;

    public bool ShowStepStartNumber => _viewModel.ShowStepStartNumber;

    public bool ShowStepType => _viewModel.ShowStepType;

    public bool ShowTextHorizontalAlignment => _viewModel.ShowTextHorizontalAlignment;

    public bool ShowFontFamily => _viewModel.ShowFontFamily;

    public bool ShowBorderStyle => _viewModel.ShowBorderStyle;

    public bool ShowArrowStyle => _viewModel.ShowArrowStyle;

    public bool ShowCornerRadius => _viewModel.ShowCornerRadius;

    public bool ShowStrength => _viewModel.ShowStrength;
    public bool ShowEffectStrength => _viewModel.ShowEffectStrength;

    public bool ShowTextStyle => _viewModel.ShowTextStyle;


    public bool ShowShadow => _viewModel.ShowShadow;


    public bool ShowToolOptions => _viewModel.ShowToolOptionsSeparator;

    public bool ShowToolOptionsSeparator => _viewModel.ShowToolOptionsSeparator;

    // Compatibility surface for existing toolbar bindings
    public IBrush SelectedColorBrush
    {
        get => _viewModel.SelectedColorBrush;
        set => _viewModel.SelectedColorBrush = value;
    }

    public IBrush FillColorBrush
    {
        get => _viewModel.FillColorBrush;
        set => _viewModel.FillColorBrush = value;
    }

    public IBrush TextColorBrush
    {
        get => _viewModel.TextColorBrush;
        set => _viewModel.TextColorBrush = value;
    }

    public string ActiveToolIcon => _viewModel.ActiveToolIcon;

    public string ActiveToolName => _viewModel.ActiveToolName;

    /// <summary>属性面板显示的选择数量、标注类型或绘制工具名称。</summary>
    public string PropertyPanelTitle => _viewModel.SelectedAnnotationCount > 1
        ? string.Format(Strings.PropertyPanel_SelectedCount, _viewModel.SelectedAnnotationCount)
        : (_viewModel.SelectedAnnotation?.ToolType ?? ActiveTool) switch
        {
            EditorTool.Rectangle => Strings.ToolbarCustomizationItemViewModel_Rectangle,
            EditorTool.Ellipse => Strings.ToolbarCustomizationItemViewModel_Ellipse,
            EditorTool.Line => Strings.ToolbarCustomizationItemViewModel_Line,
            EditorTool.Arrow => Strings.ToolbarCustomizationItemViewModel_Arrow,
            EditorTool.Freehand => Strings.ToolbarCustomizationItemViewModel_Freehand,
            EditorTool.Text => Strings.ToolbarCustomizationItemViewModel_Text,
            EditorTool.SpeechBalloon => Strings.ToolbarCustomizationItemViewModel_SpeechBalloon,
            EditorTool.Step => Strings.ToolbarCustomizationItemViewModel_Step,
            EditorTool.Blur or EditorTool.Pixelate or EditorTool.Average => Strings.Review_RegionEffects,
            EditorTool.Magnify => Strings.ToolbarCustomizationItemViewModel_Magnify,
            EditorTool.Highlight => Strings.ToolbarCustomizationItemViewModel_Highlight,
            _ => Strings.ToolbarCustomizationItemViewModel_Select
        };

    public double Zoom
    {
        get => _viewModel.Zoom;
        set => _viewModel.Zoom = value;
    }

    public ICommand SelectToolCommand => _viewModel.SelectToolCommand;

    public ICommand UndoCommand => _viewModel.UndoCommand;

    public ICommand RedoCommand => _viewModel.RedoCommand;

    public ICommand DeleteSelectedCommand => _viewModel.DeleteSelectedCommand;

    public bool ShowFileMenu => _viewModel.ShowFileMenu;


    public ReadOnlyObservableCollection<string> RecentImageFiles => _viewModel.RecentImageFiles;

    public bool HasRecentImageFiles => _viewModel.HasRecentImageFiles;

    public ICommand OpenImageCommand => _viewModel.OpenImageCommand;

    public ICommand OpenRecentImageCommand => _viewModel.OpenRecentImageCommand;

    public ICommand SaveCommand => _viewModel.SaveCommand;

    public ICommand SaveAsCommand => _viewModel.SaveAsCommand;



    private void OnRecentImageFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncRecentImageMenuItems();
    }

    private void SyncRecentImageMenuItems()
    {
        _recentImageMenuItems.Clear();

        foreach (string filePath in _viewModel.RecentImageFiles)
        {
            var menuItem = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = filePath,
                    MaxWidth = 300,
                    TextTrimming = TextTrimming.LeadingCharacterEllipsis
                },
                Command = _viewModel.OpenRecentImageCommand,
                CommandParameter = filePath
            };

            menuItem.SetValue(ToolTip.TipProperty, filePath);
            _recentImageMenuItems.Add(menuItem);
        }
    }

    public void SelectTool(EditorTool tool) => _viewModel.SelectToolCommand.Execute(tool);

    public void Undo() => _viewModel.UndoCommand.Execute(null);

    public void Redo() => _viewModel.RedoCommand.Execute(null);

    public void DeleteSelection() => _viewModel.DeleteSelectedCommand.Execute(null);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            return;
        }

        PropertyChanged?.Invoke(this, e);

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SelectedAnnotationCount):
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(ShowMultipleSelectionHint));
                OnPropertyChanged(nameof(PropertyPanelTitle));
                break;
            case nameof(MainViewModel.ActiveToolName):
                OnPropertyChanged(nameof(PropertyPanelTitle));
                break;
            case nameof(MainViewModel.TextItalic):
                OnPropertyChanged(nameof(NumberIsItalic));
                break;
            case nameof(MainViewModel.ShowTextBackground):
                OnPropertyChanged(nameof(WidthOptions));
                break;
            case nameof(MainViewModel.SelectedColor):
                OnPropertyChanged(nameof(StrokeColor));
                OnPropertyChanged(nameof(SelectedColorBrush));
                break;
            case nameof(MainViewModel.FillColor):
                OnPropertyChanged(nameof(FillColor));
                OnPropertyChanged(nameof(FillColorBrush));
                break;
            case nameof(MainViewModel.TextColor):
                OnPropertyChanged(nameof(TextColor));
                OnPropertyChanged(nameof(TextColorBrush));
                break;
            case nameof(MainViewModel.ShadowColor):
                OnPropertyChanged(nameof(ShadowColorBrush));
                break;
            case nameof(MainViewModel.HasSelectedAnnotation):
                OnPropertyChanged(nameof(HasSelection));
                break;
            case nameof(MainViewModel.HasAnnotations):
                OnPropertyChanged(nameof(HasAnnotations));
                break;
            case nameof(MainViewModel.ShowTextColor):
                OnPropertyChanged(nameof(ShowTextColor));
                break;
            case nameof(MainViewModel.ShowToolOptionsSeparator):
                OnPropertyChanged(nameof(ShowToolOptions));
                OnPropertyChanged(nameof(ShowToolOptionsSeparator));
                break;
            case nameof(MainViewModel.ShowFileMenu):
                OnPropertyChanged(nameof(ShowFileMenu));
                break;
            case nameof(MainViewModel.HasRecentImageFiles):
                OnPropertyChanged(nameof(HasRecentImageFiles));
                break;
        }
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
