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
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.ViewModels;
using SkiaSharp;
using System.Globalization;

namespace Lv6.Remark.Presentation.Controllers;

public partial class EditorSelectionController
{
    private TextBox? _activeTextEditor;
    private Action<bool>? _finishTextEdit;
    private Action? _refreshActiveTextEditor;
    private bool _consumeEditorEscapeUp;

    internal bool HasActiveTextEditor => _activeTextEditor is not null;

    internal event Action<bool>? TextEditingStateChanged;

    internal void RefocusActiveTextEditor() => _activeTextEditor?.Focus();

    private void OnTextEditorKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_consumeEditorEscapeUp || e.Key != Key.Escape) return;
        _consumeEditorEscapeUp = false;
        e.Handled = true;
    }

    private static bool IsComposing(TextBox editor) =>
        editor.GetVisualDescendants().OfType<TextPresenter>()
            .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    /// <summary>提交当前文字输入，待输入法完成组合后才能继续。</summary>
    public async Task<bool> TryCommitActiveEditAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_activeTextEditor is null) return true;

        // A platform text input notification or a queued LostFocus may be pending.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
        if (_activeTextEditor is not { } editor) return true;
        if (IsComposing(editor))
        {
            editor.Focus();
            return false;
        }

        _finishTextEdit?.Invoke(true);
        return true;
    }

    private bool OpenTextEditor(TextBox editor, Canvas canvas, Action<string?> finish, Action? refresh = null)
    {
        if (_activeTextEditor is { } active)
        {
            if (IsComposing(active)) return false;
            _finishTextEdit?.Invoke(true);
        }

        var source = _view.EditorCore.SourceImage;

        void EndEdit(bool save)
        {
            if (_activeTextEditor != editor) return;
            _activeTextEditor = null;
            _finishTextEdit = null;
            _refreshActiveTextEditor = null;
            TextEditingStateChanged?.Invoke(false);
            editor.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            editor.LostFocus -= OnLostFocus;
            var text = editor.Text ?? string.Empty;
            canvas.Children.Remove(editor);
            finish(save && ReferenceEquals(source, _view.EditorCore.SourceImage) ? text : null);
        }

        void OnLostFocus(object? sender, FocusChangedEventArgs args)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_activeTextEditor == editor && !editor.IsFocused)
                {
                    if (IsComposing(editor)) editor.Focus();
                    else EndEdit(true);
                }
            }, DispatcherPriority.Input);
        }

        void OnKeyDown(object? sender, KeyEventArgs args)
        {
            if (args.Handled || args.KeyModifiers != KeyModifiers.None || IsComposing(editor)) return;
            if (args.Key is Key.Enter or Key.Escape)
            {
                args.Handled = true;
                _consumeEditorEscapeUp = args.Key == Key.Escape;
                EndEdit(args.Key == Key.Enter);
                _view.Focus();
            }
        }

        _activeTextEditor = editor;
        _finishTextEdit = EndEdit;
        _refreshActiveTextEditor = refresh;
        TextEditingStateChanged?.Invoke(true);
        editor.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        editor.LostFocus += OnLostFocus;
        canvas.Children.Add(editor);
        editor.ApplyTemplate();
        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
        editor.SelectionStart = editor.SelectionEnd = editor.CaretIndex;
        return true;
    }

    internal void CreateTextAnnotation(Canvas canvas, TextAnnotation annotation)
    {
        var editor = annotation.CreateTextEditor(creating: true);
        Canvas.SetLeft(editor, annotation.StartPoint.X);
        Canvas.SetTop(editor, annotation.StartPoint.Y);

        void MeasureEditor()
        {
            var size = OutlinedTextControl.MeasureNaturalSize(annotation, text: editor.Text ?? "");
            editor.Width = string.IsNullOrEmpty(editor.Text) ? Math.Max(30, size.Width) : size.Width;
            editor.Height = size.Height;
        }

        editor.TextChanged += (_, _) => MeasureEditor();
        MeasureEditor();
        OpenTextEditor(editor, canvas, text =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            annotation.SetCreatedText(text);
            AddCreatedTextVisual(canvas, annotation);
        }, () =>
        {
            if (_view.DataContext is not MainViewModel model) return;

            annotation.FontSize = model.FontSize;
            annotation.UpdateTextEditorAppearance(editor);
            MeasureEditor();
        });
    }

    private void AddCreatedTextVisual(Canvas canvas, TextAnnotation annotation)
    {
        var control = annotation.CreateVisual();
        AnnotationVisualFactory.UpdateVisualControl(control, annotation);
        _view.EditorCore.AddAnnotation(annotation);
        canvas.Children.Add(control);
        _view.SyncAnnotationCursor(control);
        SetSelectedShape(control);
        if (_view.DataContext is ViewModels.MainViewModel vm) vm.HasAnnotations = true;
    }

    internal bool EditCreatedBalloon(SpeechBalloonControl control, Action<string?> finish) =>
        ShowSpeechBalloonTextEditor(control, finish);

    private bool ShowSpeechBalloonTextEditor(SpeechBalloonControl control, Action<string?>? completeCreation = null)
    {
        if (control.Annotation is not { } annotation || _view.FindControl<Canvas>("OverlayCanvas") is not { } overlay)
            return false;

        var editor = annotation.CreateTextEditor();

        void Refresh()
        {
            // 由原气泡视觉绘制底色、边线与拖尾，避免半透明底色叠绘。
            var preview = (SpeechBalloonAnnotation)annotation.Clone();
            preview.Text = string.Empty;
            control.Annotation = preview;
            annotation.UpdateTextEditorAppearance(editor);
            SetTextEditorBounds(editor, annotation);
        }

        bool opened = OpenTextEditor(editor, overlay, text =>
        {
            control.Annotation = annotation;
            if (completeCreation != null) completeCreation(text);
            else if (text != null && text != annotation.Text)
            {
                var before = _view.EditorCore.CaptureAnnotationEdit(Localization.Strings.History_EditText);
                bool committed = false;
                try
                {
                    annotation.Text = text;
                    control.InvalidateVisual();
                    committed = true;
                    _view.EditorCore.CommitAnnotationEdit(before);
                }
                finally
                {
                    if (!committed)
                        before.Dispose();
                }
            }
            UpdateSelectionHandles();
        }, Refresh);
        if (opened) Refresh();
        return opened;
    }

    internal void RefreshNumberVisuals(NumberAnnotation number, NumberAnnotation? exchanged)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => RefreshNumberVisuals(number, exchanged));
            return;
        }

        if (_detached || _view.FindControl<Canvas>("AnnotationCanvas") is not { } canvas)
            return;

        foreach (var control in canvas.Children.OfType<StepControl>())
        {
            if (control.Tag is NumberAnnotation annotation && (annotation == number || annotation == exchanged))
                annotation.UpdateVisual(control, ensureMinimumSize: false);
        }
        if (_activeTextEditor is { Tag: NumberAnnotation editing } editor && (editing == number || editing == exchanged))
            editor.Text = editing.Number.ToString(CultureInfo.InvariantCulture);

        UpdateSelectionHandles();
    }

    private void ShowNumberTextEditor(StepControl control)
    {
        if (control.Tag is not NumberAnnotation annotation || _view.FindControl<Canvas>("OverlayCanvas") is not { } overlay)
            return;

        var editor = new AnnotationTextBox
        {
            Text = annotation.Number.ToString(CultureInfo.InvariantCulture),
            FontFamily = OutlinedTextControl.ResolveFontFamily(NumberAnnotation.DefaultFontFamily),
            VerticalContentAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            MinWidth = 0,
            MinHeight = 0,
            UseLayoutRounding = false,
            Tag = annotation
        };

        static bool TryParseNumber(string? text, out int number) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number is > 0 and < int.MaxValue;

        void Refresh()
        {
            var preview = (NumberAnnotation)annotation.Clone();
            preview.TextColor = Brushes.Transparent.Color.ToString();
            if (TryParseNumber(editor.Text, out int number))
                preview.Number = number;
            preview.UpdateVisual(control, ensureMinimumSize: true);
            editor.FontSize = annotation.FontSize * 0.6;
            editor.FontWeight = annotation.IsBold ? FontWeight.Bold : FontWeight.Normal;
            editor.FontStyle = annotation.IsItalic ? FontStyle.Italic : FontStyle.Normal;
            editor.Padding = new Thickness(annotation.TextPadding);
            editor.ApplyColors(new SolidColorBrush(Color.Parse(annotation.TextColor)),
                Brushes.Transparent, Brushes.Transparent, default);
            SetTextEditorBounds(editor, preview);
        }

        if (OpenTextEditor(editor, overlay, text =>
        {
            annotation.UpdateVisual(control, ensureMinimumSize: false);
            if (TryParseNumber(text, out int number) && _view.DataContext is MainViewModel vm &&
                ReferenceEquals(vm.SelectedAnnotation, annotation))
                vm.SelectedNumber = number;
            UpdateSelectionHandles();
        }, Refresh))
        {
            editor.TextChanged += (_, _) => Refresh();
            Refresh();
            editor.SelectAll();
        }
    }

    public void UpdateActiveTextEditorProperties() => _refreshActiveTextEditor?.Invoke();

    private static void SetTextEditorBounds(TextBox editor, Annotation annotation)
    {
        var bounds = annotation.GetBounds();
        Canvas.SetLeft(editor, ToOverlayCoordinate(bounds.Left));
        Canvas.SetTop(editor, ToOverlayCoordinate(bounds.Top));
        editor.Width = bounds.Width;
        editor.Height = bounds.Height;
        AnnotationVisualHelpers.ApplyRotationTransform(editor, annotation.RotationAngle);
    }

    private static void MeasureExistingTextEditor(TextBox editor, TextAnnotation annotation)
    {
        var bounds = annotation.GetBounds();
        var size = OutlinedTextControl.MeasureNaturalSize(annotation, bounds.Width, editor.Text ?? "");
        editor.Height = Math.Max(bounds.Height, size.Height);
    }

    private void ShowTextEditor(OutlinedTextControl control)
    {
        if (control.Annotation is not { } annotation || _view.FindControl<Canvas>("OverlayCanvas") is not { } overlay)
            return;

        var editor = annotation.CreateTextEditor();
        void Refresh()
        {
            annotation.UpdateTextEditorAppearance(editor);
            SetTextEditorBounds(editor, annotation);
            MeasureExistingTextEditor(editor, annotation);
        }

        Refresh();
        editor.TextChanged += (_, _) => MeasureExistingTextEditor(editor, annotation);
        bool opened = OpenTextEditor(editor, overlay, text =>
        {
            if (!string.IsNullOrWhiteSpace(text) && text != annotation.Text)
            {
                var before = _view.EditorCore.CaptureAnnotationEdit(Localization.Strings.History_EditText);
                bool committed = false;
                try
                {
                    annotation.Text = text;
                    var bounds = annotation.GetBounds();
                    annotation.EndPoint = new SKPoint(bounds.Right, bounds.Top + (float)editor.Height);
                    annotation.StartPoint = new SKPoint(bounds.Left, bounds.Top);
                    AnnotationVisualFactory.UpdateVisualControl(control, annotation);
                    committed = true;
                    _view.EditorCore.CommitAnnotationEdit(before);
                }
                finally
                {
                    if (!committed)
                        before.Dispose();
                }
            }

            control.IsVisible = true;
            UpdateSelectionHandles();
            UpdateHoverOutline();
        }, Refresh);

        if (opened) control.IsVisible = false;
    }
}
