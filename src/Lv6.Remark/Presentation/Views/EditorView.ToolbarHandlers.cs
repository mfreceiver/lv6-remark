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
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Helpers;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.ViewModels;
using System.ComponentModel;
using static Lv6.Remark.Hosting.ImageEditorOptions;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private string? _sliderEditProperty;
    private long? _sliderEditRevision;
    private (Guid Id, long Revision)? _magnifySpinEdit;

    private void OnSliderEditChanged(string? property)
    {
        _sliderEditProperty = property;
        _sliderEditRevision = null;
    }

    private void HookAnnotationToolbarEvents()
    {
        if (_builtInToolbars?.AnnotationToolbar is { } toolbar) AttachHostAnnotationToolbar(toolbar);
    }

    private void UnhookAnnotationToolbarEvents()
    {
        if (_builtInToolbars?.AnnotationToolbar is { } toolbar) DetachHostAnnotationToolbar(toolbar);
    }

    public void AttachHostAnnotationToolbar(AnnotationToolbar toolbar)
    {
        ArgumentNullException.ThrowIfNull(toolbar);
        toolbar.ToolOptionChanged += OnToolbarToolOptionChanged;
        toolbar.SliderEditChanged += OnSliderEditChanged;
    }

    public void DetachHostAnnotationToolbar(AnnotationToolbar toolbar)
    {
        ArgumentNullException.ThrowIfNull(toolbar);
        toolbar.ToolOptionChanged -= OnToolbarToolOptionChanged;
        toolbar.SliderEditChanged -= OnSliderEditChanged;
        OnSliderEditChanged(null);
    }

    internal bool HasActiveDrawingOrSelection => _inputController.IsDrawingActive || _selectionController.IsInteractionActive;

    private bool HasActivePointerGesture =>
        HasActiveDrawingOrSelection || _zoomController.IsPanning || AnnotationList.HasDragCapture;

    internal string? GetPersistenceBlockReason()
    {
        if (_selectionController.HasActiveTextEditor) return Strings.Save_ActiveEdit;
        return HasActivePointerGesture ? Strings.Save_ActiveGesture : null;
    }

    /// <summary>保存前完成活动文字编辑，等待输入法组合完成。</summary>
    public async Task<bool> TryCommitActiveEditAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        OnSliderEditChanged(null);
        _magnifySpinEdit = null;
        if (HasActivePointerGesture) return false;
        if (!await _selectionController.TryCommitActiveEditAsync(ct))
        {
            if (DataContext is MainViewModel vm) vm.ShowNotification(Strings.EditorView_CommitTextFirst);
            return false;
        }

        _selectionController.UpdateEffectLayerClips();
        return true;
    }

    private void OnToolbarToolOptionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not MainViewModel { IsSynchronizingToolOptions: false } vm) return;

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SelectedColor): ApplySelectedColor(vm.SelectedColor); break;
            case nameof(MainViewModel.FillColor): ApplySelectedFillColor(vm.FillColor); break;
            case nameof(MainViewModel.TextColor): ApplySelectedTextColor(vm.TextColor); break;
            case nameof(MainViewModel.StrokeWidth): ApplySelectedStrokeWidth(vm.StrokeWidth); break;
            case nameof(MainViewModel.CornerRadius): ApplySelectedCornerRadius(vm.CornerRadius); break;
            case nameof(MainViewModel.SelectedTextHorizontalAlignment):
                ApplySelectedTextHorizontalAlignment(vm.SelectedTextHorizontalAlignment); break;
            case nameof(MainViewModel.SelectedStepType): ApplyStepTypeToAnnotations(vm.SelectedStepType); break;
            case nameof(MainViewModel.FontSize): ApplySelectedFontSize(vm.FontSize); break;
            case nameof(MainViewModel.SelectedFontFamily): ApplySelectedFontFamily(vm.SelectedFontFamily); break;
            case nameof(MainViewModel.SelectedBorderStyle): ApplySelectedBorderStyle(vm.SelectedBorderStyle); break;
            case nameof(MainViewModel.SelectedArrowStyle):
                ChangeSelected<ArrowAnnotation, ArrowStyle>(a => a.Style, (a, v) => a.Style = v, vm.SelectedArrowStyle);
                break;
            case nameof(MainViewModel.EffectStrength):
                if (vm.CurrentEffectMode != EffectMode.Average && float.IsFinite(vm.EffectStrength) && vm.EffectStrength is >= 1 and <= 200)
                    ChangeSelected<BaseEffectAnnotation, float>(a => a.Amount, (a, v) => a.Amount = v, vm.EffectStrength, sliderProperty: e.PropertyName);
                break;
            case nameof(MainViewModel.MagnifyAmount):
                ChangeSelected<MagnifyAnnotation, float>(a => a.Amount, (a, v) => a.Amount = v, vm.MagnifyAmount,
                    continuesSpin: (sender as AnnotationToolbar)?.FindControl<MagnifyAmountInput>("MagnifyAmountInput")?.ContinuesSpin);
                break;
            case nameof(MainViewModel.MagnifyShapeIndex):
                ChangeSelected<MagnifyAnnotation, bool>(a => a.IsEllipse, (a, v) => a.IsEllipse = v, vm.MagnifyShapeIndex == 1);
                break;
            case nameof(MainViewModel.CurrentEffectMode): ApplyEffectMode(vm); break;
            case nameof(MainViewModel.TextBackgroundColor):
                ChangeSelected<TextAnnotation, Color>(a => Color.Parse(a.BackgroundColor),
                    (a, v) => a.BackgroundColor = ColorToHex(v), vm.TextBackgroundColor);
                break;
            case nameof(MainViewModel.TextBackgroundPadding):
                if (double.IsFinite(vm.TextBackgroundPadding) && vm.TextBackgroundPadding is >= 0 and <= 200)
                    ChangeSelected<TextAnnotation, float>(a => a.BackgroundPadding,
                        (a, v) => a.BackgroundPadding = v, (float)vm.TextBackgroundPadding, reflowText: true);
                break;
            case nameof(MainViewModel.TextBackgroundBorder):
                ChangeSelected<TextAnnotation, bool>(a => a.BackgroundBorder,
                    (a, v) => a.BackgroundBorder = v, vm.TextBackgroundBorder, reflowText: true);
                break;
            case nameof(MainViewModel.TextBackgroundBorderWidth):
                if (double.IsFinite(vm.TextBackgroundBorderWidth) && vm.TextBackgroundBorderWidth is >= 0 and <= 200)
                    ChangeSelected<TextAnnotation, float>(a => a.BackgroundBorderWidth,
                        (a, v) => a.BackgroundBorderWidth = v, (float)vm.TextBackgroundBorderWidth, reflowText: true);
                break;
            case nameof(MainViewModel.TextBold): ApplySelectedTextBold(vm.TextBold); break;
            case nameof(MainViewModel.TextItalic): ApplySelectedTextItalic(vm.TextItalic); break;
            case nameof(MainViewModel.SpeechBalloonTail): ApplySelectedTail(vm.SpeechBalloonTail); break;
            case nameof(MainViewModel.ShadowEnabled):
                ChangeSelected<Annotation, bool>(a => a.ShadowEnabled, (a, v) => a.ShadowEnabled = v, vm.ShadowEnabled);
                break;
            case nameof(MainViewModel.ShadowColor):
                if (Color.TryParse(vm.ShadowColor, out var color))
                    ChangeSelected<Annotation, Color>(a => Color.Parse(a.ShadowColor), (a, v) => a.ShadowColor = ColorToHex(v), color);
                break;
            case nameof(MainViewModel.ShadowBlurRadius):
                if (double.IsFinite(vm.ShadowBlurRadius) && vm.ShadowBlurRadius is >= 0 and <= 200)
                    ChangeSelected<Annotation, double>(a => a.ShadowBlurRadius, (a, v) => a.ShadowBlurRadius = v, vm.ShadowBlurRadius, sliderProperty: e.PropertyName);
                break;
            case nameof(MainViewModel.ShadowOpacity):
                if (double.IsFinite(vm.ShadowOpacity) && vm.ShadowOpacity is >= 0 and <= 1)
                    ChangeSelected<Annotation, double>(a => a.ShadowOpacity, (a, v) => a.ShadowOpacity = v, vm.ShadowOpacity, sliderProperty: e.PropertyName);
                break;
            case nameof(MainViewModel.ShadowOffsetX):
                if (double.IsFinite(vm.ShadowOffsetX) && vm.ShadowOffsetX is >= -200 and <= 200)
                    ChangeSelected<Annotation, double>(a => a.ShadowOffsetX, (a, v) => a.ShadowOffsetX = v, vm.ShadowOffsetX, sliderProperty: e.PropertyName);
                break;
            case nameof(MainViewModel.ShadowOffsetY):
                if (double.IsFinite(vm.ShadowOffsetY) && vm.ShadowOffsetY is >= -200 and <= 200)
                    ChangeSelected<Annotation, double>(a => a.ShadowOffsetY, (a, v) => a.ShadowOffsetY = v, vm.ShadowOffsetY, sliderProperty: e.PropertyName);
                break;
        }
    }

    private void ChangeSelected<TAnnotation, TValue>(
        Func<TAnnotation, TValue> get, Action<TAnnotation, TValue> set, TValue value,
        bool reflowText = false, string? sliderProperty = null, bool? continuesSpin = null)
        where TAnnotation : Annotation
    {
        if (DataContext is MainViewModel { IsSynchronizingToolOptions: true } ||
            _selectionController.SelectedShape is not { Tag: TAnnotation annotation } control ||
            !_editorCore.Annotations.Contains(annotation) ||
            EqualityComparer<TValue>.Default.Equals(get(annotation), value)) return;

        bool sliderEdit = sliderProperty is not null && sliderProperty == _sliderEditProperty;
        // 撤销之后重做栈非空：此时再合并会绕过 CommitAnnotationEdit 而不清空重做栈，必须开启新的编辑
        bool merge = !_editorCore.CanRedo && (sliderEdit && _sliderEditRevision == _editorCore.Revision ||
            continuesSpin == true && _magnifySpinEdit == (annotation.Id, _editorCore.Revision));
        var before = merge
            ? null : _editorCore.CaptureAnnotationEdit(Strings.History_EditStyle);
        bool committed = before is null;
        try
        {
            if (reflowText && annotation is TextAnnotation text)
            {
                var bounds = text.GetBounds();
                var oldNatural = OutlinedTextControl.MeasureNaturalSize(text);
                var oldWrapped = OutlinedTextControl.MeasureNaturalSize(text, bounds.Width);
                set(annotation, value);
                double? width = Math.Abs(bounds.Width - oldNatural.Width) <= 1 ? null : bounds.Width;
                var size = OutlinedTextControl.MeasureNaturalSize(text, width);
                var height = Math.Abs(bounds.Height - oldWrapped.Height) <= 1 ? size.Height : Math.Max(bounds.Height, size.Height);
                text.StartPoint = new SkiaSharp.SKPoint(bounds.Left, bounds.Top);
                text.EndPoint = new SkiaSharp.SKPoint(bounds.Left + (float)size.Width, bounds.Top + (float)height);
            }
            else
            {
                set(annotation, value);
            }

            RefreshSelectedStyle(control, annotation);
            if (before is null)
            {
                _editorCore.UpdateAnnotationEdit();
            }
            else
            {
                committed = true;
                _editorCore.CommitAnnotationEdit(before);
            }
        }
        finally
        {
            if (!committed)
                before?.Dispose();
        }
        if (sliderEdit)
            _sliderEditRevision = _editorCore.Revision;
        if (continuesSpin.HasValue)
            _magnifySpinEdit = (annotation.Id, _editorCore.Revision);
    }

    private void RefreshSelectedStyle(Control control, Annotation annotation)
    {
        if (control is Shape shape && annotation is not BaseEffectAnnotation)
        {
            shape.Stroke = new SolidColorBrush(Color.Parse(annotation.StrokeColor));
            shape.StrokeThickness = annotation.StrokeWidth;
            if (annotation is RectangleAnnotation or EllipseAnnotation)
                shape.Fill = new SolidColorBrush(Color.Parse(annotation.FillColor));
        }

        AnnotationVisualFactory.UpdateVisualControl(control, annotation, AnnotationVisualMode.Persisted,
            _editorCore.CanvasSize.Width, _editorCore.CanvasSize.Height);
        if (annotation is BaseEffectAnnotation)
        {
            ClearInteractiveEffectPreviewCache();
            OnRequestUpdateEffect(control);
        }
        else
        {
            control.Effect = annotation.ShadowEnabled ? ShadowEffectHelper.CreateDropShadow(annotation) : null;
        }
        _selectionController.UpdateActiveTextEditorProperties();
        _selectionController.UpdateSelectionHandles();
    }

    private void ApplyEffectMode(MainViewModel vm)
    {
        if (_selectionController.SelectedShape is not { Tag: BlurAnnotation or PixelateAnnotation or AverageAnnotation } oldVisual ||
            oldVisual.Tag is not BaseEffectAnnotation previous || oldVisual.Parent is not Canvas canvas)
            return;

        var oldMode = previous switch
        {
            PixelateAnnotation => EffectMode.Pixelate,
            AverageAnnotation => EffectMode.Average,
            _ => EffectMode.GaussianBlur
        };
        var mode = vm.CurrentEffectMode;
        if (mode == oldMode) return;

        int visualIndex = canvas.Children.IndexOf(oldVisual);
        if (visualIndex < 0 || !_editorCore.ReplaceEffectMode(previous.Id, mode, vm.GetConfiguredEffectAmount(mode)))
        {
            vm.Options.BlurEffectMode = oldMode;
            vm.SyncToolOptions(() => vm.CurrentEffectMode = oldMode);
            return;
        }

        var replacement = (BaseEffectAnnotation)_editorCore.Annotations.Single(a => a.Id == previous.Id);
        var visual = AnnotationVisualFactory.CreateVisualControl(replacement)!;
        AnnotationVisualFactory.UpdateVisualControl(visual, replacement);
        ClearInteractiveEffectPreviewCache();
        AnnotationEffectVisualUpdater.ApplyEffectBrush(visual, replacement);
        canvas.Children[visualIndex] = visual;
        SyncAnnotationCursor(visual);
        _selectionController.SetSelectedShape(visual);
    }

    private void ApplySelectedColor(string value)
    {
        if (_selectionController.SelectedShape?.Tag is not NumberAnnotation && Color.TryParse(value, out var color))
            ChangeSelected<Annotation, Color>(a => Color.Parse(a.StrokeColor), (a, v) => a.StrokeColor = ColorToHex(v), color);
    }

    private void ApplySelectedFillColor(string value)
    {
        if (Color.TryParse(value, out var color))
            ChangeSelected<Annotation, Color>(a => Color.Parse(a.FillColor), (a, v) => a.FillColor = ColorToHex(v), color);
    }

    private void ApplySelectedTextColor(string value)
    {
        if (!Color.TryParse(value, out var color)) return;
        ChangeSelected<TextAnnotation, Color>(a => Color.Parse(a.TextColor), (a, v) => a.TextColor = ColorToHex(v), color);
        ChangeSelected<SpeechBalloonAnnotation, Color>(a => Color.Parse(a.TextColor), (a, v) => a.TextColor = ColorToHex(v), color);
        ChangeSelected<NumberAnnotation, Color>(a => Color.Parse(a.TextColor), (a, v) => a.TextColor = ColorToHex(v), color);
    }

    private void ApplySelectedStrokeWidth(float width)
    {
        if (_selectionController.SelectedShape?.Tag is not NumberAnnotation && width is >= 0 and <= 200)
        {
            ChangeSelected<Annotation, float>(a => a.StrokeWidth, (a, v) => a.StrokeWidth = v, width,
                reflowText: true);
        }
    }

    private void ApplySelectedCornerRadius(int radius)
    {
        if (radius is < 0 or > 200) return;
        ChangeSelected<RectangleAnnotation, int>(a => a.CornerRadius, (a, v) => a.CornerRadius = v, radius);
        ChangeSelected<SpeechBalloonAnnotation, int>(a => a.CornerRadius, (a, v) => a.CornerRadius = v, radius);
    }

    private void ApplySelectedFontSize(float size)
    {
        if (!float.IsFinite(size) || size is < 1 or > 500) return;
        ChangeSelected<TextAnnotation, float>(a => a.FontSize, (a, v) => a.FontSize = v, size, reflowText: true);
        ChangeSelected<SpeechBalloonAnnotation, float>(a => a.FontSize, (a, v) => a.FontSize = v, size);
        ChangeSelected<NumberAnnotation, float>(a => a.FontSize, (a, v) => a.FontSize = v, size);
        if (_selectionController.SelectedCount == 0)
            _selectionController.UpdateActiveTextEditorProperties();
    }

    private void ApplySelectedTextHorizontalAlignment(TextHorizontalAlignment alignment)
    {
        ChangeSelected<TextAnnotation, TextHorizontalAlignment>(a => a.HorizontalAlignment, (a, v) => a.HorizontalAlignment = v, alignment);
        ChangeSelected<SpeechBalloonAnnotation, TextHorizontalAlignment>(a => a.HorizontalAlignment, (a, v) => a.HorizontalAlignment = v, alignment);
    }

    private void ApplyStepTypeToAnnotations(StepType style)
    {
        ChangeSelected<NumberAnnotation, StepType>(a => a.StepType, (a, v) => a.StepType = v, style);
    }

    private void ApplySelectedFontFamily(string family)
    {
        if (string.IsNullOrWhiteSpace(family)) return;
        ChangeSelected<TextAnnotation, string>(a => a.FontFamily, (a, v) => a.FontFamily = v, family, reflowText: true);
        ChangeSelected<SpeechBalloonAnnotation, string>(a => a.FontFamily, (a, v) => a.FontFamily = v, family);
    }

    private void ApplySelectedBorderStyle(BorderStyle style)
    {
        ChangeSelected<RectangleAnnotation, BorderStyle>(a => a.BorderStyle, (a, v) => a.BorderStyle = v, style);
        ChangeSelected<EllipseAnnotation, BorderStyle>(a => a.BorderStyle, (a, v) => a.BorderStyle = v, style);
        ChangeSelected<LineAnnotation, BorderStyle>(a => a.BorderStyle, (a, v) => a.BorderStyle = v, style);
        ChangeSelected<FreehandAnnotation, BorderStyle>(a => a.BorderStyle, (a, v) => a.BorderStyle = v, style);
    }

    private void ApplySelectedTail(bool enabled)
    {
        ChangeSelected<SpeechBalloonAnnotation, bool>(a => a.TailEnabled, (a, v) => a.TailEnabled = v, enabled);
        ChangeSelected<NumberAnnotation, bool>(a => a.TailEnabled, (a, v) => a.TailEnabled = v, enabled);
    }

    private void ApplySelectedTextBold(bool bold)
    {
        ChangeSelected<TextAnnotation, bool>(a => a.IsBold, (a, v) => a.IsBold = v, bold, reflowText: true);
        ChangeSelected<SpeechBalloonAnnotation, bool>(a => a.IsBold, (a, v) => a.IsBold = v, bold);
    }

    private void ApplySelectedTextItalic(bool italic)
    {
        ChangeSelected<TextAnnotation, bool>(a => a.IsItalic, (a, v) => a.IsItalic = v, italic, reflowText: true);
        ChangeSelected<SpeechBalloonAnnotation, bool>(a => a.IsItalic, (a, v) => a.IsItalic = v, italic);
        ChangeSelected<NumberAnnotation, bool>(a => a.IsItalic, (a, v) => a.IsItalic = v, italic);
    }

    private void OnZoomChanged(object? sender, double zoom)
    {
        if (DataContext is MainViewModel vm) vm.Zoom = zoom;
    }

    private void OnZoomPickerZoomToFitRequested(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.ZoomToFitCommand.Execute(null);
    }
}
