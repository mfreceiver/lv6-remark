using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    /// <summary>Creates a lightweight read-only export source for <see cref="MtifExportService"/>.</summary>
    public IMtifExportSource CreateMtifExportSource(ISaveSession sessions, Func<ImportedDocument?> currentDocument) =>
        new EditorMtifExportSource(this, sessions, currentDocument);

    internal IMtifExportSource CreateSessionMtifExportSource(ISaveSession sessions) =>
        new EditorMtifExportSource(this, sessions, null);

    /// <summary>Creates a transactional import target backed by <c>EditorCore.ImportAnnotations</c>.</summary>
    public IMtifImportTarget CreateMtifImportTarget(ISaveSession sessions, Func<ImportedDocument?> currentDocument) =>
        new EditorMtifImportTarget(this, sessions, currentDocument);

    internal IMtifImportTarget CreateSessionMtifImportTarget(ISaveSession sessions) =>
        new EditorMtifImportTarget(this, sessions, null);

    internal string? GetMtifBlockReason() =>
        _editorCore.HasActiveInteraction ? Localization.Strings.Save_ActiveGesture : GetPersistenceBlockReason();

    internal void OnTextEditingStateChanged(bool isEditing) =>
        _builtInToolbars?.SetDocumentToolbarFocusable(!isEditing);

    internal bool TryAllowOpenMtifMenu()
    {
        if (!_selectionController.HasActiveTextEditor)
            return true;

        if (DataContext is MainViewModel vm)
            vm.ShowNotification(Localization.Strings.Save_ActiveEdit);
        return false;
    }

    private static TraceHeader CreateDocumentTraceHeader(DocumentSource source, ImportedDocument? fallbackDocument, string path)
    {
        if (source.Header is { } existing)
            return existing;
        if (fallbackDocument?.Header is { } fallbackHeader)
            return fallbackHeader;

        var now = DateTimeOffset.UtcNow;
        var pixels = source.Pixels ?? fallbackDocument?.BaseOrFlat;
        string pixelFormat = pixels is not null && pixels.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32";
        return new TraceHeader(
            TraceSerializer.CurrentVersion,
            ProductInfo.TechnicalName,
            now,
            now,
            new TraceSource(Path.GetFileName(path), pixelFormat),
            new TraceCanvas(source.Width, source.Height));
    }

    private sealed class EditorMtifExportSource(
        EditorView view,
        ISaveSession sessions,
        Func<ImportedDocument?>? currentDocument) : IMtifExportSource
    {
        public string? GetExportBlockReason() => view.GetMtifBlockReason();

        public IDisposable? LockEditing() => view.LockPersistenceEditing();

        public MtifActiveExportSnapshot? CaptureActiveSnapshot(Guid sessionId)
        {
            if (view._workspaceDisposed || sessions.Active is not { } active || active.Id != sessionId)
                return null;
            using var sourceLease = view._editorCore.AcquireSourceLease();
            if (sourceLease is null)
                return null;

            var annotations = view._editorCore.GetAnnotationsSnapshotForPersistence();
            var fallback = currentDocument?.Invoke();
            var baseHeader = CreateDocumentTraceHeader(sourceLease.Source, fallback, active.Path);
            var header = baseHeader with
            {
                Canvas = new TraceCanvas(sourceLease.Source.Width, sourceLease.Source.Height)
            };
            return new MtifActiveExportSnapshot(active.Id, active.Path, active.Revision, header, annotations);
        }
    }

    private sealed class EditorMtifImportTarget(
        EditorView view,
        ISaveSession sessions,
        Func<ImportedDocument?>? currentDocument) : IMtifImportTarget
    {
        public bool HasDocument => !view._workspaceDisposed && sessions.Active is not null && view._editorCore.SourceImage is not null;

        public bool IsReadOnly => sessions.Active is { FlatReadOnly: true };

        public string? GetImportBlockReason() => view.GetMtifBlockReason();

        public MtifTargetStamp? CaptureStamp()
        {
            if (view._workspaceDisposed || sessions.Active is not { } active || view._editorCore.SourceImage is not { } source)
                return null;

            return new MtifTargetStamp(
                active.Id,
                active.Path,
                view._editorCore.Revision,
                new TraceCanvas(source.Width, source.Height),
                view._editorCore.Annotations.Count);
        }

        public bool IsCurrent(MtifTargetStamp stamp)
        {
            if (view._workspaceDisposed || sessions.Active is not { } active || view._editorCore.SourceImage is not { } source)
                return false;

            return active.Id == stamp.SessionId &&
                   !active.FlatReadOnly &&
                   string.Equals(active.Path, stamp.Path, StringComparison.Ordinal) &&
                   view._editorCore.Revision == stamp.Revision &&
                   source.Width == stamp.Canvas.Width &&
                   source.Height == stamp.Canvas.Height &&
                   view._editorCore.Annotations.Count == stamp.AnnotationCount;
        }

        public TraceHeader? GetTargetHeader(MtifTargetStamp stamp)
        {
            if (!IsCurrent(stamp))
                return null;
            using var sourceLease = view._editorCore.AcquireSourceLease();
            if (sourceLease is null)
                return null;

            var fallback = currentDocument?.Invoke();
            return CreateDocumentTraceHeader(sourceLease.Source, fallback, stamp.Path) with { Canvas = stamp.Canvas };
        }

        public IReadOnlyList<Annotation> ReadExistingAnnotations(MtifTargetStamp stamp) =>
            IsCurrent(stamp) ? view._editorCore.GetAnnotationsSnapshotForPersistence() : [];

        public void ApplyImport(MtifTargetStamp stamp, IReadOnlyList<Annotation> candidates)
        {
            if (!IsCurrent(stamp))
                throw new InvalidOperationException(Localization.Strings.Mtif_InvalidTarget);

            List<Exception>? notificationErrors = null;
            try
            {
                view._editorCore.ImportAnnotations(candidates, stamp.Revision);
            }
            catch (EditorCore.MtifPostCommitNotificationException ex)
            {
                AppendNotificationException(ex, ref notificationErrors);
            }
            finally
            {
                if (view.DataContext is MainViewModel vm && view._editorCore.Revision != stamp.Revision)
                {
                    InvokePostCommitRefresh(() => vm.NextNumberConflict = null, ref notificationErrors);
                    InvokePostCommitRefresh(() => vm.UpdateCoreHistoryState(view._editorCore.CanUndo, view._editorCore.CanRedo), ref notificationErrors);
                    InvokePostCommitRefresh(() => vm.HasAnnotations = view._editorCore.Annotations.Count > 0, ref notificationErrors);
                    InvokePostCommitRefresh(() => vm.RefreshMtifCommands(), ref notificationErrors);
                }
            }

            if (notificationErrors is { Count: > 0 })
            {
                Exception inner = notificationErrors.Count == 1
                    ? notificationErrors[0]
                    : new AggregateException(notificationErrors);
                throw new EditorCore.MtifPostCommitNotificationException(inner);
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
            EditorCore.MtifPostCommitNotificationException ex,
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
