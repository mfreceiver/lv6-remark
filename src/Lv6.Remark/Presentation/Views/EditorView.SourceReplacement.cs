using Avalonia.Controls;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private long _visualRefreshGeneration;

    internal long VisualRefreshGeneration => Volatile.Read(ref _visualRefreshGeneration);

    /// <summary>Creates a transactional source-replacement target backed by <c>EditorCore.ReplaceSource</c>.</summary>
    internal ISourceReplacementTarget CreateSourceReplacementTarget(
        ISaveSession sessions,
        Action<string>? onSourcePathUsed = null,
        Action<string, FileObjectId?>? onSourceIdentityUsed = null) =>
        new EditorSourceReplacementTarget(this, sessions, onSourcePathUsed, onSourceIdentityUsed);

    internal string? GetSourceReplacementBlockReason() =>
        _editorCore.HasActiveInteraction ? Strings.Save_ActiveGesture : GetPersistenceBlockReason();

    private void OnCoreSourceChanged(EditorCore.SourceChangedInfo info)
    {
        long generation = Interlocked.Increment(ref _visualRefreshGeneration);
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplySourceChangedOnUi(info, generation);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplySourceChangedOnUi(info, generation));
        }
    }

    private void ApplySourceChangedOnUi(EditorCore.SourceChangedInfo info, long generation)
    {
        if (_workspaceDisposed || generation != Volatile.Read(ref _visualRefreshGeneration))
            return;

        ClearEffectPreviewCache();
        if (info.NewWidth > 0 && info.NewHeight > 0)
        {
            _canvasControl?.Initialize(info.NewWidth, info.NewHeight);
        }
        else
        {
            _canvasControl?.Initialize(1, 1);
        }

        if (DataContext is MainViewModel vm)
        {
            vm.SyncImageDimensions(info.NewWidth, info.NewHeight);
            if (info.OldWidth != info.NewWidth || info.OldHeight != info.NewHeight)
            {
                _zoomController.ResetScrollViewerOffset();
                if (info.NewWidth > 0 && info.NewHeight > 0)
                {
                    vm.RequestZoomToFitOnNextImageLoad();
                    QueueZoomToFitOnOpenIfNeeded(vm);
                }
            }

            vm.UpdateCoreHistoryState(_editorCore.CanUndo, _editorCore.CanRedo);
            vm.RefreshMtifCommands();
            vm.RefreshSaveCommands();
        }
    }

    private sealed class EditorSourceReplacementTarget(
        EditorView view,
        ISaveSession sessions,
        Action<string>? onSourcePathUsed,
        Action<string, FileObjectId?>? onSourceIdentityUsed) : ISourceReplacementTarget
    {
        public bool HasDocument =>
            !view._workspaceDisposed && sessions.Active is not null && view._editorCore.CurrentSource is not null;

        public bool IsReadOnly => sessions.Active is { FlatReadOnly: true };

        public string? GetReplaceBlockReason() => view.GetSourceReplacementBlockReason();

        public SourceReplacementStamp? CaptureStamp()
        {
            if (view._workspaceDisposed || sessions.Active is not { } active || view._editorCore.CurrentSource is not { } source)
                return null;

            return new SourceReplacementStamp(
                active.Id,
                active.Path,
                view._editorCore.Revision,
                new TraceCanvas(source.Width, source.Height),
                view._editorCore.Annotations.Count,
                source);
        }

        public bool IsCurrent(SourceReplacementStamp stamp)
        {
            if (view._workspaceDisposed || sessions.Active is not { } active || view._editorCore.CurrentSource is not { } source)
                return false;

            return active.Id == stamp.SessionId &&
                   !active.FlatReadOnly &&
                   string.Equals(active.Path, stamp.Path, StringComparison.Ordinal) &&
                   view._editorCore.Revision == stamp.Revision &&
                   source.Width == stamp.Canvas.Width &&
                   source.Height == stamp.Canvas.Height &&
                   view._editorCore.Annotations.Count == stamp.AnnotationCount &&
                   ReferenceEquals(source, stamp.SourceIdentity);
        }

        public IReadOnlyList<string?> GetProtectedPaths()
        {
            if (sessions.Active is not { } active)
                return [];
            return [active.Path, active.ProtectedSourcePath, .. (active.ProtectedSourcePaths ?? [])];
        }

        public IReadOnlyList<FileObjectId> GetProtectedIds()
        {
            if (sessions.Active is not { } active)
                return [];
            List<FileObjectId> ids = [];
            if (active.ActiveFileId is { } activeId)
                ids.Add(activeId);
            if (active.ProtectedSourceIds is { } protectedIds)
                ids.AddRange(protectedIds);
            return ids;
        }

        public TraceHeader? GetCurrentHeader(SourceReplacementStamp stamp)
        {
            if (!IsCurrent(stamp) || view._editorCore.CurrentSource is not { } source)
                return null;

            if (source.Header is { } existing)
                return existing with { Canvas = stamp.Canvas };

            var now = DateTimeOffset.UtcNow;
            var pixels = source.Pixels;
            string pixelFormat = pixels is not null && pixels.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32";
            string fileName = Path.GetFileName(source.OriginalPath ?? stamp.Path);
            return new TraceHeader(
                TraceSerializer.CurrentVersion,
                ProductInfo.TechnicalName,
                now,
                now,
                new TraceSource(fileName, pixelFormat),
                stamp.Canvas);
        }

        public IReadOnlyList<Annotation> ReadExistingAnnotations(SourceReplacementStamp stamp) =>
            IsCurrent(stamp) ? view._editorCore.GetAnnotationsSnapshotForPersistence() : [];

        public void ApplyReplacement(
            SourceReplacementStamp stamp,
            DocumentSourceLease newSourceLease,
            IReadOnlyList<Annotation> candidates,
            string historyLabel,
            FileObjectId? newSourceFileId = null,
            Func<string?>? validateBeforeCommit = null)
        {
            if (!IsCurrent(stamp))
                throw new InvalidOperationException(Strings.ReplaceSource_TargetChanged);

            string? newOriginalPath = newSourceLease.Source.OriginalPath;
            List<Exception>? notificationErrors = null;
            try
            {
                view._editorCore.ReplaceSource(
                    newSourceLease,
                    candidates,
                    stamp.Revision,
                    historyLabel,
                    validateBeforeCommit: validateBeforeCommit);
            }
            catch (EditorCore.SourceReplacementNotificationException ex)
            {
                AppendNotificationException(ex, ref notificationErrors);
            }
            finally
            {
                if (view._editorCore.Revision != stamp.Revision)
                {
                    if (!string.IsNullOrEmpty(newOriginalPath))
                    {
                        InvokePostCommitRefresh(() =>
                        {
                            if (onSourceIdentityUsed is not null)
                                onSourceIdentityUsed(newOriginalPath, newSourceFileId);
                            else
                                onSourcePathUsed?.Invoke(newOriginalPath);
                        }, ref notificationErrors);
                    }

                    if (view.DataContext is MainViewModel vm)
                    {
                        InvokePostCommitRefresh(() => vm.NextNumberConflict = null, ref notificationErrors);
                        InvokePostCommitRefresh(() => vm.UpdateCoreHistoryState(view._editorCore.CanUndo, view._editorCore.CanRedo), ref notificationErrors);
                        InvokePostCommitRefresh(() => vm.HasAnnotations = view._editorCore.Annotations.Count > 0, ref notificationErrors);
                        InvokePostCommitRefresh(() => vm.RefreshMtifCommands(), ref notificationErrors);
                        InvokePostCommitRefresh(() => vm.RefreshSaveCommands(), ref notificationErrors);
                    }
                }
            }

            if (notificationErrors is { Count: > 0 })
            {
                Exception inner = notificationErrors.Count == 1
                    ? notificationErrors[0]
                    : new AggregateException(notificationErrors);
                throw new EditorCore.SourceReplacementNotificationException(inner);
            }
        }

        private static void InvokePostCommitRefresh(Action action, ref List<Exception>? errors)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                errors ??= [];
                errors.Add(ex);
            }
        }

        private static void AppendNotificationException(
            EditorCore.SourceReplacementNotificationException ex,
            ref List<Exception>? errors)
        {
            errors ??= [];
            if (ex.InnerException is AggregateException aggregate)
                errors.AddRange(aggregate.InnerExceptions);
            else if (ex.InnerException is not null)
                errors.Add(ex.InnerException);
            else
                errors.Add(ex);
        }
    }
}
