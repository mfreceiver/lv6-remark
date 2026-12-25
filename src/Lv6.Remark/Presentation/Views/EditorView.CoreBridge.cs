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
using Avalonia.Media.Imaging;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Controls;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.ViewModels;

namespace Lv6.Remark.Presentation.Views
{
    public partial class EditorView : UserControl
    {
        private SkiaSharp.SKBitmap? _cachedEffectPreviewSource;
        private SkiaSharp.SKBitmap? _cachedEffectPreviewBitmap;
        private string? _cachedEffectPreviewKey;

        private void UpdateViewModelHistoryState(MainViewModel vm)
        {
            vm.UpdateCoreHistoryState(_editorCore.CanUndo, _editorCore.CanRedo);
        }

        private void RenderCore()
        {
            if (_workspaceDisposed || _canvasControl == null) return;
            // Hybrid rendering: Render only background + raster effects from Core
            // Vector annotations are handled by Avalonia Canvas
            _canvasControl.Draw(canvas => _editorCore.Render(canvas));
        }

        public SkiaSharp.SKBitmap? GetSource()
        {
            if (_editorCore.SourceImage != null)
            {
                return _editorCore.SourceImage.Copy();
            }

            return null;
        }

        public IReadOnlyList<Annotation> GetAnnotationSnapshot()
        {
            return _editorCore.GetAnnotationsSnapshotForPersistence();
        }

        public void RestoreAnnotations(IEnumerable<Annotation> annotations, bool resetHistory = true)
        {
            _editorCore.RestoreAnnotations(annotations, resetHistory);

            if (DataContext is MainViewModel vm)
            {
                vm.NextNumberConflict = null;
                vm.UpdateCoreHistoryState(_editorCore.CanUndo, _editorCore.CanRedo);
            }
        }

        public SkiaSharp.SKBitmap? GetSnapshot()
        {
            if (_editorCore.SourceImage == null) return null;

            var snapshotTarget = this.FindControl<Grid>("CanvasContainer");
            var overlayCanvas = this.FindControl<Canvas>("OverlayCanvas");
            if (snapshotTarget == null) return null;

            // Hide OverlayCanvas (selection handles) during capture
            bool overlayWasVisible = overlayCanvas?.IsVisible ?? false;
            if (overlayCanvas != null) overlayCanvas.IsVisible = false;

            try
            {
                snapshotTarget.Measure(Size.Infinity);

                int pixelWidth = _editorCore.SourceImage.Width;
                int pixelHeight = _editorCore.SourceImage.Height;

                // Force layout at native resolution (un-zoomed)
                snapshotTarget.Arrange(new Rect(0, 0, pixelWidth, pixelHeight));
                _selectionController.UpdateEffectLayerClips();

                // Render Avalonia visual tree to bitmap
                using var rtb = new RenderTargetBitmap(
                        new PixelSize(pixelWidth, pixelHeight),
                    new Vector(96, 96));
                rtb.Render(snapshotTarget);

                // Convert Avalonia RenderTargetBitmap → SKBitmap via direct pixel copy (no PNG encode/decode)
                var skBitmap = BitmapConversionHelpers.ToSKBitmap(rtb);

                return skBitmap;
            }
            finally
            {
                // Restore OverlayCanvas visibility
                if (overlayCanvas != null) overlayCanvas.IsVisible = overlayWasVisible;

                // Re-trigger layout with current zoom
                snapshotTarget.InvalidateMeasure();
                snapshotTarget.InvalidateArrange();
            }
        }

        public Task<Bitmap?> RenderSnapshot()
        {
            using var skBitmap = GetSnapshot();
            var snapshot = skBitmap != null ? BitmapConversionHelpers.ToAvaloniBitmap(skBitmap) : null;
            return Task.FromResult<Bitmap?>(snapshot);
        }

        private bool TryUpdateCachedEffectVisual(Control shape, BaseEffectAnnotation annotation, SkiaSharp.SKBitmap sourceBitmap, Rect? overrideBounds = null)
        {

            if (overrideBounds.HasValue)
            {
                var bounds = overrideBounds.Value;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    return false;
                }

                annotation.StartPoint = new SkiaSharp.SKPoint((float)bounds.X, (float)bounds.Y);
                annotation.EndPoint = new SkiaSharp.SKPoint((float)(bounds.X + bounds.Width), (float)(bounds.Y + bounds.Height));
            }

            if (!EnsureEffectPreviewCache(annotation, sourceBitmap) || _cachedEffectPreviewBitmap == null)
            {
                return false;
            }

            annotation.UpdateEffectFromInteractionCache(sourceBitmap, _cachedEffectPreviewBitmap);
            AnnotationEffectVisualUpdater.ApplyEffectBrush(shape, annotation);
            return true;
        }

        private bool EnsureEffectPreviewCache(BaseEffectAnnotation annotation, SkiaSharp.SKBitmap sourceBitmap)
        {
            string cacheKey = annotation.GetInteractionCacheKey();

            if (_cachedEffectPreviewBitmap != null
                && ReferenceEquals(_cachedEffectPreviewSource, sourceBitmap)
                && string.Equals(_cachedEffectPreviewKey, cacheKey, StringComparison.Ordinal))
            {
                return true;
            }

            ClearEffectPreviewCache();

            _cachedEffectPreviewBitmap = annotation.CreateInteractionCacheBitmap(sourceBitmap);
            if (_cachedEffectPreviewBitmap == null)
            {
                return false;
            }

            _cachedEffectPreviewSource = sourceBitmap;
            _cachedEffectPreviewKey = cacheKey;
            return true;
        }

        private void ClearEffectPreviewCache()
        {
            _cachedEffectPreviewBitmap?.Dispose();
            _cachedEffectPreviewBitmap = null;
            _cachedEffectPreviewSource = null;
            _cachedEffectPreviewKey = null;
        }

        internal void ClearInteractiveEffectPreviewCache()
        {
            ClearEffectPreviewCache();
        }

        internal void UpdateInteractiveEffectVisual(Control shape, SkiaSharp.SKBitmap sourceBitmap, Rect? overrideBounds = null)
        {
            if (shape?.Tag is not BaseEffectAnnotation effectAnnotation || sourceBitmap == null)
            {
                return;
            }

            if (TryUpdateCachedEffectVisual(shape, effectAnnotation, sourceBitmap, overrideBounds))
            {
                return;
            }

            AnnotationEffectVisualUpdater.UpdateEffectVisual(shape, sourceBitmap, overrideBounds);
        }

        // This is called by SelectionController/InputController via event when an effect logic needs update
        // We replicate the UpdateEffectVisual logic here or expose it
        internal Func<Annotation, Control?>? AnnotationControlFactoryForTest { get; set; }

        private void OnRequestUpdateEffect(Control shape)
        {
            if (shape.Tag is not BaseEffectAnnotation { IsVisible: true } || _editorCore.SourceImage is not { } source)
            {
                return;
            }

            try
            {
                UpdateInteractiveEffectVisual(shape, source);
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), "更新效果标注预览失败。", ex);
            }
        }

        private void OnCoreInvalidated() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            RenderCore();
            RefreshAnnotationFeedbackOverlay();
        });

        private void ScheduleAnnotationsRestored()
        {
            if (_workspaceDisposed || _installingDocument)
                return;

            long generation = Volatile.Read(ref _visualRefreshGeneration);
            IReadOnlyList<Annotation> expectedAnnotations = _editorCore.Annotations;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_workspaceDisposed ||
                    generation != Volatile.Read(ref _visualRefreshGeneration) ||
                    !ReferenceEquals(_editorCore.Annotations, expectedAnnotations))
                    return;

                OnAnnotationsRestored();
            });
        }

        internal void ApplyPreparedInstallControls(List<Control> preparedControls)
        {
            if (_workspaceDisposed)
                return;

            try
            {
                _listOnlySelection = null;
                QueueAnnotationListRefresh();
                OnSliderEditChanged(null);

                var canvas = this.FindControl<Canvas>("AnnotationCanvas");
                if (canvas == null)
                    return;

                _selectionController.ClearSelection();
                canvas.Children.Clear();
                if (preparedControls.Count > 0)
                    canvas.Children.AddRange(preparedControls);

                RenderCore();
                RefreshAnnotationFeedbackOverlay();
                UpdateHasAnnotationsState();
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), "应用已准备的标注控件失败。", ex);
            }
        }

        private void ScheduleAnnotationOrderChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(OnAnnotationOrderChanged);

        private void OnHistoryChanged()
        {
            if (_workspaceDisposed) return;

            bool suppressDirtyMark = _suppressNextHistoryDirtyMark || _installingDocument;
            _suppressNextHistoryDirtyMark = false;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_workspaceDisposed || DataContext is not MainViewModel vm) return;

                UpdateViewModelHistoryState(vm);
                if (!suppressDirtyMark && _openDocument is null)
                    vm.IsDirty = _editorCore.Revision != _standaloneSavedRevision;
            });
        }

        private void OnAnnotationsRestored()
        {
            if (_workspaceDisposed) return;
            try
            {
                _listOnlySelection = null;
                QueueAnnotationListRefresh();
                OnSliderEditChanged(null);

                var canvas = this.FindControl<Canvas>("AnnotationCanvas");
                if (canvas == null) return;

                var factory = AnnotationControlFactoryForTest ?? CreateControlForAnnotation;
                var coreAnnotations = _editorCore.Annotations;
                var rebuilt = new List<Control>(coreAnnotations.Count);
                for (int i = 0; i < coreAnnotations.Count; i++)
                {
                    var annotation = coreAnnotations[i];
                    try
                    {
                        Control? shape = factory(annotation);
                        if (shape != null)
                        {
                            rebuilt.Add(shape);
                        }
                    }
                    catch (Exception ex)
                    {
                        EditorServices.ReportWarning(
                            nameof(EditorView),
                            $"重建标注控件失败（{annotation.ToolType}，{annotation.Id}）。",
                            ex);
                    }
                }

                // Swap canvas children only after all rebuildable controls are constructed.
                _selectionController.ClearSelection();
                canvas.Children.Clear();
                if (rebuilt.Count > 0)
                    canvas.Children.AddRange(rebuilt);

                RenderCore();
                RefreshAnnotationFeedbackOverlay();
                UpdateHasAnnotationsState();
            }
            catch (Exception ex)
            {
                EditorServices.ReportWarning(nameof(EditorView), "重建标注画布失败。", ex);
            }
        }

        private void OnAnnotationOrderChanged()
        {
            if (_workspaceDisposed) return;
            var canvas = this.FindControl<Canvas>("AnnotationCanvas");
            if (canvas == null) return;

            var children = canvas.Children.OfType<Control>().ToList();
            if (children.Count == 0) return;

            var coreAnnotations = _editorCore.Annotations;
            // Create a lookup for O(1) index access
            var indexLookup = new Dictionary<Annotation, int>();
            for (int i = 0; i < coreAnnotations.Count; i++)
            {
                indexLookup[coreAnnotations[i]] = i;
            }

            children.Sort((a, b) =>
            {
                int indexA = int.MaxValue;
                if (a.Tag is Annotation tagA && indexLookup.TryGetValue(tagA, out var ia))
                {
                    indexA = ia;
                }

                int indexB = int.MaxValue;
                if (b.Tag is Annotation tagB && indexLookup.TryGetValue(tagB, out var ib))
                {
                    indexB = ib;
                }

                return indexA.CompareTo(indexB);
            });

            canvas.Children.Clear();
            canvas.Children.AddRange(children);
            _selectionController.UpdateEffectLayerClips();
        }

        /// <summary>
        /// Updates the ViewModel's HasAnnotations property based on current annotation count.
        /// </summary>
        private void UpdateHasAnnotationsState()
        {
            if (DataContext is MainViewModel vm)
            {
                var canvas = this.FindControl<Canvas>("AnnotationCanvas");
                int coreAnnotationCount = _editorCore.Annotations.Count;
                int canvasChildCount = canvas?.Children.Count ?? 0;
                vm.HasAnnotations = coreAnnotationCount > 0 || canvasChildCount > 0;
            }
        }
    }
}
