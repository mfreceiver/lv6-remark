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
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Presentation.Views
{
    public partial class EditorView : UserControl
    {
        private static readonly FtifLimits ClipboardTraceLimits = new();

        /// <summary>Clears the shared annotation clipboard and releases its owned bitmap.</summary>
        public static void ClearAnnotationClipboard() => ReplaceClipboardAnnotation(null);

        private static void ReplaceClipboardAnnotation(Annotation? annotation)
        {
            if (ReferenceEquals(_clipboardAnnotation, annotation)) return;
            var previous = _clipboardAnnotation;
            _clipboardAnnotation = annotation;
            (previous as IDisposable)?.Dispose();
        }

        private void OnCutRequested(object? sender, EventArgs e)
        {
            if (_selectionController.SelectedShape?.Tag is Annotation annotation &&
                DataContext is MainViewModel vm)
            {
                ReplaceClipboardAnnotation(annotation.Clone());
                vm.CanPaste = true;
                vm.DeleteSelectedCommand.Execute(null);
            }
        }

        private void OnCopyRequested(object? sender, EventArgs e)
        {
            if (_selectionController.SelectedShape?.Tag is Annotation annotation &&
                DataContext is MainViewModel vm)
            {
                ReplaceClipboardAnnotation(annotation.Clone());
                vm.CanPaste = true;
                long revision = _editorCore.Revision;
                var source = _editorCore.CurrentSource;
                vm.Toast.ShowNotice(new Services.ToastContent
                {
                    Key = nameof(Strings.Output_CopyAnnotationDone),
                    Text = Strings.Output_CopyAnnotationDone,
                    CopyComposite = () =>
                    {
                        if (ReferenceEquals(source, _editorCore.CurrentSource) && revision == _editorCore.Revision
                            && ReferenceEquals(DataContext, vm) && vm.CopyCommand.CanExecute(null))
                            vm.CopyCommand.Execute(null);
                        else
                            vm.ShowNotification(Strings.Mtif_InvalidTarget);
                    }
                });
            }
        }

        private void OnPasteRequested(object? sender, EventArgs e)
        {
            if (_editorCore.SourceImage != null && DataContext is not MainViewModel { IsDocumentReadOnly: true })
            {
                PasteInternalShape();
            }
        }

        private void PasteInternalShape()
        {
            if (_clipboardAnnotation is { } source)
            {
                InsertUserCopy(source);
            }
        }

        private void DuplicateSelectedAnnotation()
        {
            if (_selectionController.SelectedShape?.Tag is Annotation source)
            {
                InsertUserCopy(source);
            }
        }

        private void InsertUserCopy(Annotation source)
        {
            var canvas = this.FindControl<Canvas>("AnnotationCanvas");
            if (canvas == null) return;

            if (source is NumberAnnotation)
            {
                string? message = _editorCore.Annotations.Count >= ClipboardTraceLimits.MaxAnnotations
                    ? Strings.EditorView_AnnotationLimitReached
                    : !_editorCore.CanAddNumber ? Strings.EditorView_NumberRangeExhausted : null;
                if (message != null)
                {
                    (DataContext as MainViewModel)?.ShowNotification(message);
                    return;
                }
            }

            var copy = _editorCore.DuplicateForUser(source, offset: 20);
            if (CreateControlForAnnotation(copy) is { } control)
            {
                canvas.Children.Add(control);
                _selectionController.SetSelectedShape(control);
            }

            UpdateHasAnnotationsState();
        }

        private void OnDuplicateRequested(object? sender, EventArgs e)
        {
            DuplicateSelectedAnnotation();
        }
    }
}
