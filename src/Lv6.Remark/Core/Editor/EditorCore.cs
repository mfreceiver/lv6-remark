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

using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.History;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;
using SkiaSharp;

namespace Lv6.Remark.Core.Editor;

/// <summary>
/// 管理标注、绘制交互和会话历史的编辑器核心。
/// Handles editing logic including:
/// - Annotation management (create, select, delete)
/// - Mouse/pointer input processing
/// - Undo/redo operations
/// - Rendering to SKCanvas
///
/// Platform hosts (Avalonia, WinForms) provide:
/// - SKCanvas surface for rendering
/// - Forward input events to this core
/// - Display rendered results
///
/// <para><strong>THREADING CONTRACT (ISSUE-007 fix):</strong></para>
/// <para>
/// All events (<see cref="InvalidateRequested"/>,
/// <see cref="AnnotationsRestored"/>, <see cref="HistoryChanged"/>, etc.) are fired
/// on the calling thread, which may NOT be the UI thread.
/// </para>
/// <para>
/// Subscribers MUST dispatch to the UI thread when performing UI operations.
/// Example: <c>Dispatcher.UIThread.Post(() => { /* UI update */ });</c>
/// </para>
/// </summary>
public class EditorCore : IDisposable
{
    private static readonly System.Text.CompositeFormat ImportAnnotationsLabelFormat =
        System.Text.CompositeFormat.Parse(Strings.History_ImportAnnotationsFormat);

    #region Events

    /// <summary>
    /// Raised when the editor state changes and a redraw is needed
    /// </summary>
    public event Action? InvalidateRequested;

    /// <summary>
    /// Raised when the z-order of annotations changes
    /// </summary>
    public event Action? AnnotationOrderChanged;

    public event Action<Annotation>? EditAnnotationRequested;

    /// <summary>
    /// Raised when annotations are restored from history and the UI needs to fully sync
    /// </summary>
    public event Action? AnnotationsRestored;

    internal event Action<NumberAnnotation, NumberAnnotation?>? NumberValuesChanged;

    /// <summary>
    /// Raised when undo/redo history state changes
    /// </summary>
    public event Action? HistoryChanged;

    /// <summary>当前标注修订变更，撤销和重做恢复原修订号。</summary>
    public event Action<long>? RevisionChanged;

    /// <summary>当前标注状态的修订号。</summary>
    public long Revision { get; private set; }

    internal readonly record struct SourceChangedInfo(
        int OldWidth,
        int OldHeight,
        int NewWidth,
        int NewHeight,
        bool IsHistoryRestore);

    /// <summary>Raised when the active immutable document source instance changes (replace, undo, or redo).</summary>
    internal event Action<SourceChangedInfo>? SourceChanged;

    private long _lastRevision;

    private void SetRevision(long revision)
    {
        Revision = revision;
        RevisionChanged?.Invoke(revision);
    }

    private void CompleteAnnotationEdit()
    {
        SetRevision(++_lastRevision);
        HistoryChanged?.Invoke();
    }

    internal EditorMemento CaptureAnnotationEdit(string? label = null) => _history.Capture(label: label);

    internal void CommitAnnotationEdit(EditorMemento before, Action? afterCommit = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        _history.AddMemento(before);
        RaisePostCommitEditNotifications(++_lastRevision, afterCommit);
    }

    private void RaisePostCommitEditNotifications(long committedRevision, Action? afterCommit = null)
    {
        Revision = committedRevision;

        List<Exception>? notificationErrors = null;
        InvokePostCommit(() => RevisionChanged?.Invoke(committedRevision), ref notificationErrors);
        InvokePostCommit(() => HistoryChanged?.Invoke(), ref notificationErrors);
        InvokePostCommit(() => InvalidateRequested?.Invoke(), ref notificationErrors);
        if (afterCommit is not null)
            InvokePostCommit(afterCommit, ref notificationErrors);

        if (notificationErrors is { Count: > 0 })
        {
            if (notificationErrors.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(notificationErrors[0]);
            throw new AggregateException(notificationErrors);
        }
    }

    internal void UpdateAnnotationEdit()
    {
        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
    }

    #endregion

    #region State

    private DocumentSourceLease? _sourceLease;

    /// <summary>
    /// Borrowed read-only view of the active source image. Callers must NOT dispose this bitmap.
    /// </summary>
    internal SKBitmap? SourceImage => _sourceLease?.Source.Bitmap;

    internal DocumentSource? CurrentSource => _sourceLease?.Source;

    internal DocumentSourceLease? AcquireSourceLease() => _sourceLease?.Acquire();

    internal bool IsSameSource(DocumentSource? source) => ReferenceEquals(_sourceLease?.Source, source);

    internal int UndoCount => _history.UndoCount;
    internal int RedoCount => _history.RedoCount;
    internal string? PeekUndoLabel => _history.PeekUndoLabel();
    internal string? PeekRedoLabel => _history.PeekRedoLabel();
    internal long RetainedSourceBytes => _history.ComputeRetainedSourceBytes();
    private long _maxRetainedSourceBytes = EditorHistory.DefaultMaxRetainedSourceBytes;

    internal long MaxRetainedSourceBytes
    {
        get => _maxRetainedSourceBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxRetainedSourceBytes = value;
            _history.MaxRetainedSourceBytes = value;
        }
    }

    internal Func<BaseEffectAnnotation, SKBitmap, BaseEffectAnnotation.EffectPreparationResult>? EffectPreparerForTest { get; set; }
    internal long MaxBatchEffectPixelsForTest { get; set; } = BaseEffectAnnotation.MaxBatchEffectPixels;
    internal long MaxBatchEffectBytesForTest { get; set; } = BaseEffectAnnotation.MaxBatchEffectBytes;

    /// <summary>
    /// Current active tool
    /// </summary>
    public EditorTool ActiveTool { get; set; } = EditorTool.Select;

    /// <summary>
    /// Current stroke color (hex string)
    /// </summary>
    public string StrokeColor { get; set; } = "#ef4444";

    /// <summary>
    /// Current stroke width
    /// </summary>
    public float StrokeWidth { get; set; } = 4;

    /// <summary>
    /// Current zoom level (1.0 = 100%)
    /// </summary>
    public float Zoom { get; set; } = 1.0f;

    /// <summary>
    /// Canvas size for rendering
    /// </summary>
    public SKSize CanvasSize { get; private set; }

    /// <summary>
    /// 下次放置或复制编号时使用的号码。
    /// </summary>
    public int NumberCounter { get; private set; } = 1;
    internal bool CanAddNumber => NumberCounter < int.MaxValue;

    internal int SetNextNumber(int requestedNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestedNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(requestedNumber, int.MaxValue);
        NumberCounter = FindAvailableNumber(requestedNumber);
        return NumberCounter;
    }

    private int FindAvailableNumber(int start)
    {
        var occupied = _annotations.OfType<NumberAnnotation>().Select(annotation => annotation.Number).ToHashSet();
        int number = start;
        while (number < int.MaxValue && occupied.Contains(number))
            number++;
        if (number < int.MaxValue)
            return number;

        number = 1;
        while (number < start && occupied.Contains(number))
            number++;
        return number == start ? int.MaxValue : number;
    }

    private void AdvanceNumberCounter(int number)
    {
        if (NumberCounter == number)
            NumberCounter = FindAvailableNumber(number + 1);
    }

    #endregion

    #region Annotations

    private List<Annotation> _annotations = new();
    private EditorHistory _history;

    private Annotation? _currentAnnotation;
    private EditorMemento? _pointerEdit;
    private Annotation? _selectedAnnotation;
    private bool _isDrawing;
    private SKPoint _lastDragPoint;
    private bool _isDragging;
    private bool _isResizing;
    private HandleType _activeHandle;
    private SKRect _initialBounds;
    private SKPoint _rotationCenter;

    private const float HandleSize = 10f;
    private const float RotationHandleOffset = 30f;
    private enum HandleType { None, TopLeft, TopMiddle, TopRight, MiddleRight, BottomRight, BottomMiddle, BottomLeft, MiddleLeft, Start, End, Rotate }

    /// <summary>
    /// All annotations in the editor
    /// </summary>
    public IReadOnlyList<Annotation> Annotations => _annotations;

    /// <summary>
    /// Currently selected annotation
    /// </summary>
    public Annotation? SelectedAnnotation => _selectedAnnotation is { CanSelect: true } ? _selectedAnnotation : null;

    #endregion

    #region Initialization

    /// <summary>
    /// Initialize the editor core
    /// </summary>
    public EditorCore()
    {
        _history = new EditorHistory(this);
    }

    /// <summary>
    /// Installs a new document's source bitmap and takes ownership.
    /// </summary>
    internal void LoadImage(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (_sourceLease is { } existing && ReferenceEquals(existing.Source.Bitmap, bitmap))
        {
            CanvasSize = new SKSize(bitmap.Width, bitmap.Height);
            ResetAnnotations();
            return;
        }

        var lease = DocumentSource.Create(bitmap, null, new Dpi(96, 96), null);
        LoadSource(lease);
    }

    /// <summary>
    /// Installs a document source lease and takes ownership of the passed lease.
    /// Resets annotations and history for a fresh document session.
    /// </summary>
    internal void LoadSource(DocumentSourceLease sourceLease)
    {
        ArgumentNullException.ThrowIfNull(sourceLease);
        if (_sourceLease is { } existing && ReferenceEquals(existing.Source, sourceLease.Source))
        {
            sourceLease.Dispose();
            CanvasSize = new SKSize(existing.Source.Width, existing.Source.Height);
            ResetAnnotations();
            return;
        }

        var oldLease = _sourceLease;
        _sourceLease = sourceLease;
        CanvasSize = new SKSize(sourceLease.Source.Width, sourceLease.Source.Height);
        ResetAnnotations();
        oldLease?.Dispose();
    }

    /// <summary>
    /// Exception thrown after <see cref="InstallDocument"/> has already committed the new document
    /// source and annotation layer, when one or more post-commit event subscribers throw.
    /// </summary>
    internal sealed class DocumentInstallNotificationException(Exception innerException)
        : InvalidOperationException(innerException.Message, innerException);

    /// <summary>
    /// Transactionally installs a new document source lease and optional persisted annotation layer,
    /// taking ownership of <paramref name="sourceLease"/>.
    /// All candidate annotations and effect caches are cloned, validated, and prepared before any
    /// active state is mutated. On preparation failure, the candidate lease (if distinct from the
    /// active lease) and all prepared candidates are disposed while the previous source, annotations,
    /// order, history, selection, revision, and number counter remain completely unchanged.
    /// Post-commit subscriber exceptions never roll back the commit and are surfaced via
    /// <see cref="DocumentInstallNotificationException"/>.
    /// </summary>
    internal void InstallDocument(
        DocumentSourceLease sourceLease,
        IEnumerable<Annotation>? annotations = null,
        Func<BaseEffectAnnotation, SKBitmap, BaseEffectAnnotation.EffectPreparationResult>? effectPreparer = null,
        long? maxBatchEffectPixels = null,
        long? maxBatchEffectBytes = null,
        Action<long, IReadOnlyList<Annotation>>? beforeStateSwap = null)
    {
        ArgumentNullException.ThrowIfNull(sourceLease);

        bool sameLease = ReferenceEquals(_sourceLease, sourceLease);
        bool sameSource = _sourceLease is { } existing && ReferenceEquals(existing.Source, sourceLease.Source);
        PreparedAnnotationBatch? prepared = null;
        EditorHistory? nextHistory = null;
        bool committed = false;

        try
        {
            var targetBitmap = sourceLease.Source.Bitmap;
            var candidateList = annotations is null
                ? null
                : annotations as IReadOnlyList<Annotation> ?? annotations.ToList();

            if (candidateList is { Count: > 0 })
            {
                prepared = PrepareAnnotationsForSource(
                    candidateList,
                    targetBitmap,
                    resetSelectionAndZIndex: true,
                    oversizedMessage: Strings.ReplaceSource_EffectBudgetExceeded,
                    prepareFailedMessage: Strings.ReplaceSource_EffectPrepareFailed,
                    effectPreparer: effectPreparer ?? EffectPreparerForTest,
                    maxBatchEffectPixels: maxBatchEffectPixels ?? MaxBatchEffectPixelsForTest,
                    maxBatchEffectBytes: maxBatchEffectBytes ?? MaxBatchEffectBytesForTest,
                    enforceWholeBatchBudget: false,
                    skipHiddenEffects: true);
            }
            else
            {
                prepared = new PreparedAnnotationBatch([]);
            }

            // Prepare everything that can allocate or throw BEFORE mutating any active state.
            int nextNumberCounter = ComputeNumberCounter(prepared.Annotations);
            var nextCanvasSize = new SKSize(targetBitmap.Width, targetBitmap.Height);
            long nextRevision = checked(_lastRevision + 1);
            bool hasAnnotations = prepared.Annotations.Count > 0;
            var oldAnnotations = _annotations.ToArray();
            var oldSourceLease = sameSource ? null : _sourceLease;
            var oldHistory = _history;
            var oldPointerEdit = _pointerEdit;

            nextHistory = new EditorHistory(this) { MaxRetainedSourceBytes = _maxRetainedSourceBytes };

            // Invoked directly BEFORE prepared.Transfer() and state swap: any failure here aborts
            // installation cleanly with old document intact and candidate resources disposed.
            beforeStateSwap?.Invoke(nextRevision, prepared.Annotations);

            var nextAnnotations = prepared.Transfer();

            // Pure-assignment atomic commit point (single reference swap for _annotations; no allocations or throwing calls).
            if (!sameSource)
                _sourceLease = sourceLease;
            CanvasSize = nextCanvasSize;
            _annotations = nextAnnotations;
            _history = nextHistory;
            nextHistory = null;
            _currentAnnotation = null;
            _pointerEdit = null;
            _selectedAnnotation = null;
            _isDrawing = false;
            _isDragging = false;
            _isResizing = false;
            NumberCounter = nextNumberCounter;
            _lastRevision = nextRevision;
            Revision = nextRevision;
            committed = true;

            List<Exception>? notificationErrors = null;
            try
            {
                if (sameSource && !sameLease)
                    InvokePostCommit(sourceLease.Dispose, ref notificationErrors);

                InvokePostCommit(() => InvalidateRequested?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => RevisionChanged?.Invoke(nextRevision), ref notificationErrors);
                if (hasAnnotations)
                    InvokePostCommit(() => AnnotationsRestored?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => HistoryChanged?.Invoke(), ref notificationErrors);
            }
            finally
            {
                if (oldHistory is not null)
                    InvokePostCommit(oldHistory.Dispose, ref notificationErrors);
                if (oldPointerEdit is not null)
                    InvokePostCommit(oldPointerEdit.Dispose, ref notificationErrors);
                if (oldSourceLease is not null)
                    InvokePostCommit(oldSourceLease.Dispose, ref notificationErrors);
                for (int i = 0; i < oldAnnotations.Length; i++)
                {
                    if (oldAnnotations[i] is IDisposable disposable)
                        InvokePostCommit(disposable.Dispose, ref notificationErrors);
                }
            }

            if (notificationErrors is { Count: > 0 })
            {
                Exception inner = notificationErrors.Count == 1
                    ? notificationErrors[0]
                    : new AggregateException(notificationErrors);
                throw new DocumentInstallNotificationException(inner);
            }
        }
        finally
        {
            if (!committed)
            {
                nextHistory?.Dispose();
                prepared?.Dispose();
                if (!sameLease)
                    sourceLease.Dispose();
            }
        }
    }

    private static int ComputeNumberCounter(List<Annotation> annotations)
    {
        int last = 0;
        for (int i = 0; i < annotations.Count; i++)
        {
            if (annotations[i] is NumberAnnotation number && number.Number > last)
                last = number.Number;
        }

        if (last < int.MaxValue - 1)
            return last + 1;

        var occupied = new HashSet<int>();
        for (int i = 0; i < annotations.Count; i++)
        {
            if (annotations[i] is NumberAnnotation number)
                occupied.Add(number.Number);
        }

        for (int candidate = 1; candidate < int.MaxValue; candidate++)
        {
            if (!occupied.Contains(candidate))
                return candidate;
        }

        return int.MaxValue;
    }

    internal void UnloadImage()
    {
        var oldLease = Interlocked.Exchange(ref _sourceLease, null);
        CanvasSize = SKSize.Empty;
        ResetAnnotations();
        oldLease?.Dispose();
    }

    private void ResetAnnotations()
    {
        ReleaseAnnotations();
        _history?.Dispose();
        _history = new EditorHistory(this) { MaxRetainedSourceBytes = _maxRetainedSourceBytes };

        _currentAnnotation = null;
        _pointerEdit?.Dispose();
        _pointerEdit = null;
        _selectedAnnotation = null;
        _isDrawing = false;
        NumberCounter = 1;
        _isDragging = false;
        _isResizing = false;
        InvalidateRequested?.Invoke();
        CompleteAnnotationEdit();
    }

    private void ReleaseAnnotations()
    {
        foreach (var effect in _annotations.OfType<BaseEffectAnnotation>())
        {
            effect.Dispose();
        }

        _annotations.Clear();
    }

    private void RefreshAnnotationsForCurrentImage()
    {
        if (SourceImage == null)
        {
            return;
        }

        foreach (Annotation annotation in _annotations)
        {
            if (annotation is BaseEffectAnnotation effect)
            {
                effect.UpdateEffect(SourceImage);
            }
        }
    }

    #endregion

    #region Input Handling

    /// <summary>
    /// Handle pointer/mouse press
    /// </summary>
    /// <param name="point">Position in canvas coordinates</param>
    /// <param name="isRightButton">True if right mouse button</param>
    public void OnPointerPressed(SKPoint point, bool isRightButton = false)
    {
        // Right-click deletes annotation under cursor
        if (isRightButton)
        {
            var hitAnnotation = HitTest(point);
            if (hitAnnotation != null)
            {
                RemoveAnnotation(hitAnnotation);
            }
            return;
        }


        // Interact with currently selected annotation first so users can resize/move immediately after drawing
        if (SelectedAnnotation is { } selected)
        {
            var handle = GetHitHandle(point);
            if (handle != HandleType.None)
            {
                BeginResize(handle, point);
                return;
            }

            if (ActiveTool == EditorTool.Select && selected.HitTest(point))
            {
                _isDragging = true;
                _lastDragPoint = point;
                return;
            }
        }

        bool isSelecting = ActiveTool == EditorTool.Select;
        var existing = isSelecting ? HitTest(point) : HitTest(point, ActiveTool);
        if (isSelecting || existing is not null)
        {
            if (existing is not null)
            {
                ActiveTool = EditorTool.Select;
                _lastDragPoint = point;
                _isDragging = true;
            }
            Select(existing);
            return;
        }

        // Create new annotation based on active tool
        if (ActiveTool == EditorTool.Step)
        {
            NumberCounter = FindAvailableNumber(NumberCounter);
            if (!CanAddNumber) return;
        }

        _currentAnnotation = CreateAnnotation(ActiveTool);
        if (_currentAnnotation != null)
        {
            _currentAnnotation.StartPoint = point;
            _currentAnnotation.EndPoint = point;
            if (_currentAnnotation is not (NumberAnnotation or BaseEffectAnnotation))
                _currentAnnotation.StrokeColor = StrokeColor;
            if (_currentAnnotation is not (TextAnnotation or SpeechBalloonAnnotation or NumberAnnotation or BaseEffectAnnotation))
                _currentAnnotation.StrokeWidth = StrokeWidth;

            if (_currentAnnotation is FreehandAnnotation freehand)
            {
                freehand.Points.Add(point);
            }
            else if (_currentAnnotation is NumberAnnotation num)
            {
                num.Number = NumberCounter;
            }

            _annotations.Add(_currentAnnotation);
            _isDrawing = true;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>
    /// Handle pointer/mouse move
    /// </summary>
    public void OnPointerMoved(SKPoint point)
    {
        if (_isResizing && SelectedAnnotation is { } resizing)
        {
            if (point == _lastDragPoint) return;
            _pointerEdit ??= CaptureAnnotationEdit(
                _activeHandle == HandleType.Rotate
                    ? Strings.History_RotateAnnotation
                    : Strings.History_ResizeAnnotation);
            _lastDragPoint = point;
            if (_activeHandle == HandleType.Start)
            {
                resizing.StartPoint = point;
                UpdateAnnotationState(resizing);
                InvalidateRequested?.Invoke();
                return;
            }
            if (_activeHandle == HandleType.End)
            {
                resizing.EndPoint = point;
                UpdateAnnotationState(resizing);
                InvalidateRequested?.Invoke();
                return;
            }
            if (_activeHandle == HandleType.Rotate)
            {
                // Compute rotation angle from center to mouse position
                float dx = point.X - _rotationCenter.X;
                float dy = point.Y - _rotationCenter.Y;
                float angleRad = (float)Math.Atan2(dx, -dy); // 0 = up, clockwise positive
                float angleDeg = angleRad * 180f / (float)Math.PI;
                resizing.RotationAngle = angleDeg;
                UpdateAnnotationState(resizing);
                InvalidateRequested?.Invoke();
                return;
            }

            ApplyResize(point);
            InvalidateRequested?.Invoke();
            return;
        }

        if (_isDragging && SelectedAnnotation is { } selected)
        {
            if (point == _lastDragPoint) return;
            _pointerEdit ??= CaptureAnnotationEdit(Strings.History_MoveAnnotation);
            selected.MoveBy(point.X - _lastDragPoint.X, point.Y - _lastDragPoint.Y);

            UpdateAnnotationState(selected);

            _lastDragPoint = point;
            InvalidateRequested?.Invoke();
            return;
        }

        if (!_isDrawing || _currentAnnotation == null) return;

        if (_currentAnnotation is FreehandAnnotation freehandDraw)
        {
            freehandDraw.Points.Add(point);
        }
        else
        {
            _currentAnnotation.EndPoint = point;
        }


        UpdateAnnotationState(_currentAnnotation);

        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Handle pointer/mouse release
    /// </summary>
    public void OnPointerReleased(SKPoint point)
    {
        if (_isResizing || _isDragging)
        {
            _isResizing = _isDragging = false;
            _activeHandle = HandleType.None;
            if (_pointerEdit is { } before)
            {
                _pointerEdit = null;
                if (SelectedAnnotation is { } selected)
                    CommitGeometryEdit(before, selected);
                else before.Dispose();
            }
            return;
        }

        if (!_isDrawing || _currentAnnotation is not { } annotation) return;

        _isDrawing = false;
        _currentAnnotation = null;
        annotation.EndPoint = point;
        if (annotation is FreehandAnnotation freehand && freehand.Points[^1] != point)
        {
            freehand.Points.Add(point);
        }

        if (annotation is TextAnnotation or SpeechBalloonAnnotation)
            EditAnnotationRequested?.Invoke(annotation);

        if (!CanCommitDrawing(annotation))
        {
            _annotations.Remove(annotation);
            (annotation as IDisposable)?.Dispose();
            InvalidateRequested?.Invoke();
            return;
        }

        _history.CreateAnnotationsMemento(excludeAnnotation: annotation, label: GetAddAnnotationLabel(annotation.ToolType));
        if (annotation is NumberAnnotation number)
            AdvanceNumberCounter(number.Number);
        if (annotation is not FreehandAnnotation) _selectedAnnotation = annotation;
        UpdateAnnotationState(annotation);
        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
    }

    internal bool CanCommitDrawing(Annotation annotation)
    {
        var bounds = annotation.GetBounds();
        return annotation switch
        {
            NumberAnnotation number => number.Number is > 0 and < int.MaxValue,
            TextAnnotation text => !string.IsNullOrWhiteSpace(text.Text),
            FreehandAnnotation freehand => freehand.Points.Count > 1 && freehand.Points.Any(p => p != freehand.Points[0]),
            ICurvedSegmentAnnotation => annotation.StartPoint != annotation.EndPoint,
            BaseEffectAnnotation => bounds.Width >= 1 && bounds.Height >= 1 &&
                bounds.IntersectsWith(new SKRect(0, 0, CanvasSize.Width, CanvasSize.Height)),
            _ => annotation.StartPoint.X != annotation.EndPoint.X && annotation.StartPoint.Y != annotation.EndPoint.Y
        };
    }

    internal void CommitGeometryEdit(EditorMemento before, Annotation edited)
    {
        var previous = before.Annotations.FirstOrDefault(a => a.Id == edited.Id);
        if (previous != null && edited.HasSameGeometry(previous))
            before.Dispose();
        else
            CommitAnnotationEdit(before);
    }

    private HandleType GetHitHandle(SKPoint point)
    {
        if (_selectedAnnotation == null) return HandleType.None;

        var handles = GetAnnotationHandles(_selectedAnnotation);
        float halfSize = HandleSize / 2;

        foreach (var handle in handles)
        {
            var r = new SKRect(
                handle.Position.X - halfSize,
                handle.Position.Y - halfSize,
                handle.Position.X + halfSize,
                handle.Position.Y + halfSize);

            if (r.Contains(point)) return handle.Type;
        }

        return HandleType.None;
    }

    private void BeginResize(HandleType handle, SKPoint point)
    {
        _isResizing = true;
        _activeHandle = handle;
        _initialBounds = _selectedAnnotation!.GetBounds();
        _lastDragPoint = point;

        // Store center of bounds for rotation calculations
        _rotationCenter = new SKPoint(_initialBounds.MidX, _initialBounds.MidY);

        InvalidateRequested?.Invoke();
    }

    private void ApplyResize(SKPoint point)
    {
        if (_selectedAnnotation == null) return;

        // Rotation is handled directly in OnPointerMoved
        if (_activeHandle == HandleType.Rotate) return;

        // Lines/arrows resize via start/end handles only
        if (_selectedAnnotation is LineAnnotation || _selectedAnnotation is ArrowAnnotation)
        {
            return;
        }

        // Freehand is not resizable in the Avalonia editor
        if (_selectedAnnotation is FreehandAnnotation)
        {
            return;
        }

        var newBounds = CalculateResizeBounds(point);

        _selectedAnnotation.StartPoint = new SKPoint(newBounds.Left, newBounds.Top);
        _selectedAnnotation.EndPoint = new SKPoint(newBounds.Right, newBounds.Bottom);

        UpdateAnnotationState(_selectedAnnotation);
    }

    private SKRect CalculateResizeBounds(SKPoint point)
    {
        float left = _initialBounds.Left;
        float right = _initialBounds.Right;
        float top = _initialBounds.Top;
        float bottom = _initialBounds.Bottom;

        switch (_activeHandle)
        {
            case HandleType.TopLeft:
                left = point.X;
                top = point.Y;
                break;
            case HandleType.TopMiddle:
                top = point.Y;
                break;
            case HandleType.TopRight:
                right = point.X;
                top = point.Y;
                break;
            case HandleType.MiddleRight:
                right = point.X;
                break;
            case HandleType.BottomRight:
                right = point.X;
                bottom = point.Y;
                break;
            case HandleType.BottomMiddle:
                bottom = point.Y;
                break;
            case HandleType.BottomLeft:
                left = point.X;
                bottom = point.Y;
                break;
            case HandleType.MiddleLeft:
                left = point.X;
                break;
        }

        return new SKRect(
            Math.Min(left, right),
            Math.Min(top, bottom),
            Math.Max(left, right),
            Math.Max(top, bottom));
    }

    private void UpdateAnnotationState(Annotation annotation)
    {
        if (annotation is BaseEffectAnnotation effect && SourceImage != null)
        {
            effect.UpdateEffect(SourceImage);
        }
    }

    public string? SampleCanvasColor(SKPoint point)
    {
        using var snapshot = GetSnapshot();
        if (snapshot == null) return null;

        int x = (int)Math.Round(point.X);
        int y = (int)Math.Round(point.Y);

        if (x < 0 || y < 0 || x >= snapshot.Width || y >= snapshot.Height)
        {
            x = 0;
            y = 0;
        }

        var color = snapshot.GetPixel(x, y);
        return $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";
    }

    #endregion

    #region Selection & HitTest

    private Annotation? HitTest(SKPoint point, EditorTool? tool = null)
    {
        // Test in reverse order (top-most first)
        for (int i = _annotations.Count - 1; i >= 0; i--)
        {
            var annotation = _annotations[i];
            if (annotation.CanSelect && (tool is not { } drawingTool || MatchesDrawingTool(annotation, drawingTool)) &&
                annotation.HitTest(point))
            {
                return annotation;
            }
        }
        return null;
    }

    internal static bool MatchesDrawingTool(Annotation annotation, EditorTool tool) =>
        tool != EditorTool.Freehand && (annotation.ToolType == tool ||
            tool is EditorTool.Blur or EditorTool.Pixelate or EditorTool.Average && annotation is BlurAnnotation or PixelateAnnotation or AverageAnnotation);

    /// <summary>
    /// Select an annotation
    /// </summary>
    public void Select(Annotation? annotation)
    {
        if (annotation == null || (annotation.CanSelect && _annotations.Contains(annotation)))
        {
            _selectedAnnotation = annotation;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>
    /// Deselect current annotation
    /// </summary>
    public void Deselect()
    {
        _selectedAnnotation = null;
        InvalidateRequested?.Invoke();
    }

    internal void ToggleAnnotationVisibility(Annotation annotation) => ChangeAnnotationAvailability(annotation, toggleLock: false);

    internal void ToggleAnnotationLock(Annotation annotation) => ChangeAnnotationAvailability(annotation, toggleLock: true);

    private void ChangeAnnotationAvailability(Annotation annotation, bool toggleLock)
    {
        if (!_annotations.Contains(annotation)) return;

        if (ReferenceEquals(_selectedAnnotation, annotation) && (_isResizing || _isDragging))
            OnPointerReleased(_lastDragPoint);
        string label = toggleLock
            ? (annotation.IsLocked ? Strings.History_UnlockAnnotation : Strings.History_LockAnnotation)
            : (annotation.IsVisible ? Strings.History_HideAnnotation : Strings.History_ShowAnnotation);
        _history.CreateAnnotationsMemento(label: label);
        if (toggleLock)
            annotation.IsLocked = !annotation.IsLocked;
        else
            annotation.IsVisible = !annotation.IsVisible;

        if (!annotation.CanSelect && ReferenceEquals(_selectedAnnotation, annotation))
            _selectedAnnotation = null;
        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Delete the selected annotation
    /// </summary>
    public void DeleteSelected()
    {
        if (_selectedAnnotation != null)
        {
            RemoveAnnotation(_selectedAnnotation);
        }
    }

    /// <summary>
    /// Bring the selected annotation to the front (render last)
    /// </summary>
    public void BringToFront()
    {
        MoveSelectedAnnotation(_annotations.Count - 1);
    }

    /// <summary>
    /// Send the selected annotation to the back (render first)
    /// </summary>
    public void SendToBack()
    {
        MoveSelectedAnnotation(0);
    }

    /// <summary>
    /// Bring the selected annotation forward one step
    /// </summary>
    public void BringForward()
    {
        if (_selectedAnnotation != null)
        {
            MoveSelectedAnnotation(_annotations.IndexOf(_selectedAnnotation) + 1);
        }
    }

    /// <summary>
    /// Send the selected annotation backward one step
    /// </summary>
    public void SendBackward()
    {
        if (_selectedAnnotation != null)
        {
            MoveSelectedAnnotation(_annotations.IndexOf(_selectedAnnotation) - 1);
        }
    }

    private void MoveSelectedAnnotation(int targetIndex)
    {
        if (SelectedAnnotation is { } selected)
            MoveAnnotation(selected, targetIndex);
    }

    internal void MoveAnnotationRelativeTo(Guid id, Guid anchorId, bool inFront)
    {
        int source = _annotations.FindIndex(annotation => annotation.Id == id);
        int anchor = _annotations.FindIndex(annotation => annotation.Id == anchorId);
        if (source < 0 || anchor < 0 || source == anchor)
            return;

        int target = anchor - (source < anchor ? 1 : 0) + (inFront ? 1 : 0);
        MoveAnnotation(_annotations[source], target);
    }

    private void MoveAnnotation(Annotation annotation, int targetIndex)
    {
        if (annotation.IsLocked || targetIndex < 0 || targetIndex >= _annotations.Count)
            return;

        int index = _annotations.IndexOf(annotation);
        if (index < 0 || index == targetIndex)
        {
            return;
        }

        _history.CreateAnnotationsMemento(label: Strings.History_ReorderAnnotation);
        _annotations.RemoveAt(index);
        _annotations.Insert(targetIndex, annotation);
        AnnotationOrderChanged?.Invoke();
        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Removes a specific annotation and handles history/renumbering
    /// </summary>
    public void RemoveAnnotation(Annotation annotation)
    {
        RemoveAnnotations([annotation]);
    }

    internal bool RemoveAnnotations(IEnumerable<Annotation> annotations)
    {
        var removal = annotations.Where(annotation => !annotation.IsLocked).ToHashSet();
        var removed = _annotations.Where(removal.Contains).ToArray();
        if (removed.Length == 0) return false;

        _history.CreateAnnotationsMemento(label: Strings.History_DeleteAnnotation);

        _annotations.RemoveAll(removal.Contains);
        foreach (var annotation in removed)
            (annotation as IDisposable)?.Dispose();
        if (_selectedAnnotation is not null && removal.Contains(_selectedAnnotation))
            _selectedAnnotation = null;

        var deletedNumbers = removed.OfType<NumberAnnotation>().Select(number => number.Number).Order().ToArray();
        if (deletedNumbers.Length > 0)
        {
            int deleted = 0;
            int beforeLocked = 0;
            foreach (var number in _annotations.OfType<NumberAnnotation>().OrderBy(number => number.Number))
            {
                while (deleted < deletedNumbers.Length && deletedNumbers[deleted] < number.Number)
                    deleted++;
                if (number.IsLocked)
                    beforeLocked = deleted;
                else
                    number.Number -= deleted - beforeLocked;
            }

            SyncNumberCounterFromAnnotations();
        }

        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();

        if (deletedNumbers.Length > 0)
            AnnotationsRestored?.Invoke();

        return true;
    }

    private void SyncNumberCounterFromAnnotations()
    {
        int last = _annotations.OfType<NumberAnnotation>().Select(annotation => annotation.Number).DefaultIfEmpty(0).Max();
        NumberCounter = last < int.MaxValue - 1 ? last + 1 : FindAvailableNumber(int.MaxValue);
    }

    /// <summary>修改编号，必要时交换两个标注的编号，记为一次撤销操作。</summary>
    public bool ChangeNumber(NumberAnnotation annotation, int number)
    {
        if (!annotation.CanSelect || number is <= 0 or int.MaxValue ||
            annotation.Number == number || !_annotations.Contains(annotation))
            return false;

        var other = _annotations.OfType<NumberAnnotation>().FirstOrDefault(candidate => candidate.Number == number);
        if (other is { IsLocked: true }) return false;
        var before = CaptureAnnotationEdit(Strings.History_ChangeNumber);
        bool committed = false;
        try
        {
            if (other != null)
                other.Number = annotation.Number;
            annotation.Number = number;
            AdvanceNumberCounter(number);
            committed = true;
            CommitAnnotationEdit(before, () => NumberValuesChanged?.Invoke(annotation, other));
            return true;
        }
        finally
        {
            if (!committed)
                before.Dispose();
        }
    }

    /// <summary>
    /// Add an annotation from an external controller (e.g. InputController)
    /// This captures the history state BEFORE adding the annotation.
    /// </summary>
    public void AddAnnotation(Annotation annotation)
    {
        InsertAnnotation(annotation, select: false, label: GetAddAnnotationLabel(annotation.ToolType));
    }

    /// <summary>复制标注并置于顶层，分配独立身份及下一个编号。</summary>
    public Annotation DuplicateForUser(Annotation source) => DuplicateForUser(source, 0);

    internal Annotation DuplicateForUser(Annotation source, float offset)
    {
        var copy = source.Clone();
        copy.Id = Guid.NewGuid();
        copy.IsSelected = false;
        if (offset != 0) copy.MoveBy(offset, offset);
        InsertAnnotation(copy, select: true, label: Strings.History_DuplicateAnnotation);
        return copy;
    }

    private void InsertAnnotation(Annotation annotation, bool select, string? label = null)
    {
        if (annotation.Id == Guid.Empty || _annotations.Any(a => a.Id == annotation.Id))
            throw new ArgumentException("标注身份已存在。", nameof(annotation));

        if (annotation is NumberAnnotation number)
        {
            NumberCounter = FindAvailableNumber(NumberCounter);
            if (!CanAddNumber)
                throw new InvalidOperationException(Strings.EditorView_NumberRangeExhausted);
            number.Number = NumberCounter;
        }
        if (annotation is BaseEffectAnnotation { EffectBitmap: null })
            UpdateAnnotationState(annotation);

        _history.CreateAnnotationsMemento(label: label ?? GetAddAnnotationLabel(annotation.ToolType));
        _annotations.Add(annotation);
        if (select && annotation.CanSelect) _selectedAnnotation = annotation;
        if (annotation is NumberAnnotation addedNumber)
            AdvanceNumberCounter(addedNumber.Number);

        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
    }

    /// <summary>在原位置替换模糊模式，保留其身份和几何。</summary>
    public bool ReplaceEffectMode(Guid id, EffectMode mode, float amount)
    {
        if ((mode != EffectMode.Average && (!float.IsFinite(amount) || amount is < 1 or > 200)) || SourceImage is not { } source)
            return false;

        int index = _annotations.FindIndex(a => a.Id == id);
        if (index < 0 || _annotations[index] is not BaseEffectAnnotation { IsLocked: false } previous)
            return false;

        if (mode == EffectMode.Average && (previous.IsEllipse || previous.IsFreehand))
            return false;

        BaseEffectAnnotation? replacement = (previous, mode) switch
        {
            (BlurAnnotation, EffectMode.Pixelate) => new PixelateAnnotation(),
            (PixelateAnnotation or AverageAnnotation, EffectMode.GaussianBlur) => new BlurAnnotation(),
            (AverageAnnotation, EffectMode.Pixelate) => new PixelateAnnotation(),
            (BlurAnnotation or PixelateAnnotation, EffectMode.Average) => new AverageAnnotation(),
            _ => null
        };
        if (replacement is null) return false;

        replacement.Id = previous.Id;
        replacement.StartPoint = previous.StartPoint;
        replacement.EndPoint = previous.EndPoint;
        replacement.RotationAngle = previous.RotationAngle;
        replacement.IsEllipse = previous.IsEllipse;
        replacement.IsFreehand = previous.IsFreehand;
        replacement.StrokeColor = previous.StrokeColor;
        replacement.StrokeWidth = previous.StrokeWidth;
        replacement.FillColor = previous.FillColor;
        replacement.IsSelected = previous.IsSelected;
        replacement.IsVisible = previous.IsVisible;
        replacement.IsLocked = previous.IsLocked;
        replacement.ZIndex = previous.ZIndex;
        replacement.TailStyle = previous.TailStyle;
        replacement.ShadowEnabled = previous.ShadowEnabled;
        replacement.ShadowColor = previous.ShadowColor;
        replacement.ShadowBlurRadius = previous.ShadowBlurRadius;
        replacement.ShadowOpacity = previous.ShadowOpacity;
        replacement.ShadowOffsetX = previous.ShadowOffsetX;
        replacement.ShadowOffsetY = previous.ShadowOffsetY;
        if (mode != EffectMode.Average) replacement.Amount = amount;
        try
        {
            replacement.UpdateEffect(source);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            replacement.Dispose();
            return false;
        }

        if (replacement.EffectBitmap is null)
        {
            replacement.Dispose();
            return false;
        }

        _history.CreateAnnotationsMemento(label: Strings.History_EditStyle);
        _annotations[index] = replacement;
        if (ReferenceEquals(_selectedAnnotation, previous)) _selectedAnnotation = replacement;
        previous.Dispose();

        CompleteAnnotationEdit();
        InvalidateRequested?.Invoke();
        return true;
    }

    #endregion

    #region Undo/Redo

    public bool CanUndo => _history?.CanUndo ?? false;
    public bool CanRedo => _history?.CanRedo ?? false;

    public void Undo()
    {
        TryUndo(out _);
    }

    public void Redo()
    {
        TryRedo(out _);
    }

    internal bool TryUndo(out string? label)
    {
        if (!CanUndo)
        {
            label = null;
            return false;
        }

        return _history.TryUndo(out label);
    }

    internal bool TryRedo(out string? label)
    {
        if (!CanRedo)
        {
            label = null;
            return false;
        }

        return _history.TryRedo(out label);
    }

    internal static string GetAddAnnotationLabel(EditorTool tool) => tool switch
    {
        EditorTool.Rectangle => Strings.History_AddRectangle,
        EditorTool.Ellipse => Strings.History_AddEllipse,
        EditorTool.Line => Strings.History_AddLine,
        EditorTool.Arrow => Strings.History_AddArrow,
        EditorTool.Freehand => Strings.History_AddFreehand,
        EditorTool.Text => Strings.History_AddText,
        EditorTool.SpeechBalloon => Strings.History_AddSpeechBalloon,
        EditorTool.Step => Strings.History_AddStep,
        EditorTool.Highlight => Strings.History_AddHighlight,
        EditorTool.Blur => Strings.History_AddBlur,
        EditorTool.Pixelate => Strings.History_AddPixelate,
        EditorTool.Average => Strings.History_AddAverage,
        EditorTool.Magnify => Strings.History_AddMagnify,
        _ => Strings.History_AddAnnotation
    };

    /// <summary>
    /// Get a snapshot of current annotations (deep copy for memento)
    /// </summary>
    /// <param name="excludeAnnotation">Optional annotation to exclude from the snapshot (e.g. current one being drawn)</param>
    internal List<Annotation> GetAnnotationsSnapshot(Annotation? excludeAnnotation = null)
    {
        var source = excludeAnnotation != null
            ? _annotations.Where(a => a != excludeAnnotation)
            : _annotations;
        return source.Select(a => a.Clone()).ToList();
    }

    /// <summary>
    /// Get a persistence-safe snapshot of current annotations.
    /// </summary>
    public List<Annotation> GetAnnotationsSnapshotForPersistence()
    {
        return GetAnnotationsSnapshot();
    }

    internal void RepairAnnotationIdentities()
    {
        var seen = new HashSet<Guid>();
        HashSet<Guid>? reserved = null;
        foreach (var annotation in _annotations)
        {
            if (annotation.Id != Guid.Empty && seen.Add(annotation.Id))
                continue;

            reserved ??= _annotations.Select(item => item.Id).ToHashSet();
            Guid replacement;
            do replacement = Guid.NewGuid();
            while (!reserved.Add(replacement));
            annotation.Id = replacement;
            seen.Add(replacement);
        }

        if (reserved is not null)
            CompleteAnnotationEdit();
    }

    internal bool HasActiveInteraction => _isDrawing || _isDragging || _isResizing || _pointerEdit is not null;

    internal sealed class MtifPostCommitNotificationException(Exception innerException)
        : Exception("批注已提交，但提交后界面通知失败。", innerException);

    internal sealed class SourceReplacementNotificationException(Exception innerException)
        : Exception("底图已提交，但提交后界面通知失败。", innerException);

    private sealed class PreparedAnnotationBatch(List<Annotation> annotations) : IDisposable
    {
        private bool _transferred;

        internal List<Annotation> Annotations { get; } = annotations;

        internal List<Annotation> Transfer()
        {
            _transferred = true;
            return Annotations;
        }

        public void Dispose()
        {
            if (_transferred)
                return;

            foreach (var candidate in Annotations)
                (candidate as IDisposable)?.Dispose();
            Annotations.Clear();
        }
    }

    private static PreparedAnnotationBatch PrepareAnnotationsForSource(
        IReadOnlyList<Annotation> candidates,
        SKBitmap targetBitmap,
        bool resetSelectionAndZIndex,
        string oversizedMessage,
        string prepareFailedMessage,
        Func<BaseEffectAnnotation, SKBitmap, BaseEffectAnnotation.EffectPreparationResult>? effectPreparer,
        long maxBatchEffectPixels,
        long maxBatchEffectBytes,
        bool enforceWholeBatchBudget = true,
        bool skipHiddenEffects = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchEffectPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchEffectBytes);

        var ids = new HashSet<Guid>();
        var numbers = new HashSet<int>();
        var effectExpectations = new bool[candidates.Count];
        long estimatedPixels = 0;
        long estimatedBytes = 0;

        // First pass: validate identities, numbers, geometry sanity, and whole-batch peak effect budget
        // (including temporary working bitmaps/surfaces) before allocating any candidate effect bitmaps.
        for (int i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (item is null)
                throw new ArgumentException("批注对象不能为空。", nameof(candidates));

            AnnotationGeometryScaler.VerifyKnownType(item);

            if (item.Id == Guid.Empty || !ids.Add(item.Id))
                throw new ArgumentException("标注身份缺失或重复。", nameof(candidates));

            if (item is NumberAnnotation num)
            {
                if (num.Number is <= 0 or int.MaxValue || !numbers.Add(num.Number))
                    throw new ArgumentException("步骤编号无效或重复。", nameof(candidates));
            }

            if (item is BaseEffectAnnotation effect)
            {
                if (skipHiddenEffects && !item.IsVisible)
                {
                    effectExpectations[i] = false;
                    continue;
                }

                var estimate = effect.EstimateEffectBudget(
                    targetBitmap.Width,
                    targetBitmap.Height,
                    out int width,
                    out int height,
                    out long peakWorkingPixels,
                    out long peakWorkingBytes);
                switch (estimate)
                {
                    case BaseEffectAnnotation.EffectBudgetEstimate.Degenerate:
                        // Subpixel / degenerate regions (< 1 px finite) are allowed to retain null EffectBitmap.
                        effectExpectations[i] = false;
                        break;
                    case BaseEffectAnnotation.EffectBudgetEstimate.Oversized:
                        throw new MtifLimitException(oversizedMessage);
                    case BaseEffectAnnotation.EffectBudgetEstimate.Invalid:
                        throw new InvalidOperationException(prepareFailedMessage);
                    case BaseEffectAnnotation.EffectBudgetEstimate.Renderable:
                        effectExpectations[i] = true;
                        if (!BaseEffectAnnotation.TryCalculateArea(width, height, out long pixels) ||
                            !BaseEffectAnnotation.TryCalculateRgbaBytes(pixels, out long bytes))
                        {
                            throw new MtifLimitException(oversizedMessage);
                        }

                        // Cumulative batch peak and single-effect peak (including temporary working buffers)
                        // are enforced for new imports and source replacements. History restores re-prepare
                        // states that were already allowed into the undo/redo stacks one effect at a time,
                        // so they only reject an effect whose retained output itself exceeds the limit.
                        if (enforceWholeBatchBudget)
                        {
                            if (peakWorkingPixels > maxBatchEffectPixels ||
                                peakWorkingPixels > maxBatchEffectPixels - estimatedPixels ||
                                peakWorkingBytes > maxBatchEffectBytes ||
                                peakWorkingBytes > maxBatchEffectBytes - estimatedBytes ||
                                pixels > maxBatchEffectPixels - estimatedPixels ||
                                bytes > maxBatchEffectBytes - estimatedBytes)
                            {
                                throw new MtifLimitException(oversizedMessage);
                            }
                            estimatedPixels += pixels;

                            if (bytes > maxBatchEffectBytes - estimatedBytes)
                                throw new MtifLimitException(oversizedMessage);
                            estimatedBytes += bytes;
                        }
                        else if (pixels > maxBatchEffectPixels || bytes > maxBatchEffectBytes)
                        {
                            throw new MtifLimitException(oversizedMessage);
                        }
                        break;
                    default:
                        throw new InvalidOperationException(prepareFailedMessage);
                }
            }
        }

        var batch = new PreparedAnnotationBatch(new List<Annotation>(candidates.Count));
        long actualPixels = 0;
        long actualBytes = 0;
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var copy = candidates[i].Clone();
                copy.IsSelected = false;
                if (resetSelectionAndZIndex)
                    copy.ZIndex = 0;
                batch.Annotations.Add(copy);

                if (copy is BaseEffectAnnotation effect)
                {
                    if (!effectExpectations[i])
                    {
                        effect.DisposeEffect();
                        continue;
                    }

                    var prepResult = effectPreparer is not null
                        ? effectPreparer(effect, targetBitmap)
                        : effect.PrepareEffect(targetBitmap);

                    if (prepResult != BaseEffectAnnotation.EffectPreparationResult.Succeeded ||
                        effect.EffectBitmap is not { } bitmap)
                    {
                        effect.DisposeEffect();
                        throw new InvalidOperationException(prepareFailedMessage);
                    }

                    long pixels = (long)bitmap.Width * bitmap.Height;
                    long bytes = Math.Max(0L, checked((long)bitmap.RowBytes * bitmap.Height));
                    if (enforceWholeBatchBudget)
                    {
                        if (pixels > maxBatchEffectPixels - actualPixels || bytes > maxBatchEffectBytes - actualBytes)
                            throw new MtifLimitException(oversizedMessage);

                        actualPixels += pixels;
                        actualBytes += bytes;
                    }
                    else if (pixels > maxBatchEffectPixels || bytes > maxBatchEffectBytes)
                    {
                        throw new MtifLimitException(oversizedMessage);
                    }
                }
            }

            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Atomically replaces the active annotation collection with a pre-validated candidate list
    /// as a single undoable edit with one revision increment. Any validation, batch effect-budget,
    /// or effect-preparation failure disposes only the candidates and leaves the active document
    /// and history untouched. Post-commit subscriber exceptions never roll back the commit or
    /// leak disposed resources from the previous collection.
    /// </summary>
    internal void ImportAnnotations(
        IReadOnlyList<Annotation> candidates,
        long expectedRevision,
        Func<BaseEffectAnnotation, SKBitmap, BaseEffectAnnotation.EffectPreparationResult>? effectPreparer = null,
        long maxBatchEffectPixels = BaseEffectAnnotation.MaxBatchEffectPixels,
        long maxBatchEffectBytes = BaseEffectAnnotation.MaxBatchEffectBytes,
        string? historyLabel = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (SourceImage is not { } source)
            throw new InvalidOperationException("没有可导入批注的活动底图。");
        if (Revision != expectedRevision)
            throw new InvalidOperationException(Strings.Mtif_InvalidTarget);
        if (HasActiveInteraction)
            throw new InvalidOperationException(Strings.Save_ActiveGesture);

        using var prepared = PrepareAnnotationsForSource(
            candidates,
            source,
            resetSelectionAndZIndex: true,
            oversizedMessage: "导入批注的效果位图总内存（含临时工作位图）超过允许上限，当前文档未做任何更改。",
            prepareFailedMessage: Strings.Mtif_ImportPrepareFailed,
            effectPreparer: effectPreparer ?? EffectPreparerForTest,
            maxBatchEffectPixels: maxBatchEffectPixels,
            maxBatchEffectBytes: maxBatchEffectBytes);

        string importLabel = historyLabel ?? string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            ImportAnnotationsLabelFormat,
            candidates.Count);
        var before = CaptureAnnotationEdit(importLabel);
        var oldAnnotations = _annotations.ToArray();
        _annotations.Clear();
        _annotations.AddRange(prepared.Transfer());
        _currentAnnotation = null;
        _selectedAnnotation = null;
        SyncNumberCounterFromAnnotations();
        long committedRevision = ++_lastRevision;
        Revision = committedRevision;
        _history.AddMemento(before);

        List<Exception>? notificationErrors = null;
        try
        {
            InvokePostCommit(() => RevisionChanged?.Invoke(committedRevision), ref notificationErrors);
            InvokePostCommit(() => HistoryChanged?.Invoke(), ref notificationErrors);
            InvokePostCommit(() => InvalidateRequested?.Invoke(), ref notificationErrors);
            InvokePostCommit(() => AnnotationsRestored?.Invoke(), ref notificationErrors);
        }
        finally
        {
            foreach (var old in oldAnnotations)
                (old as IDisposable)?.Dispose();
        }

        if (notificationErrors is { Count: > 0 })
        {
            Exception inner = notificationErrors.Count == 1
                ? notificationErrors[0]
                : new AggregateException(notificationErrors);
            throw new MtifPostCommitNotificationException(inner);
        }
    }

    /// <summary>
    /// Atomically replaces the active document source and its migrated annotation layer as a single undoable edit.
    /// Caller retains ownership of <paramref name="newSourceLease"/>; this method acquires its own lease.
    /// Any validation, memory-budget, or effect-preparation failure leaves active state and history untouched.
    /// </summary>
    internal void ReplaceSource(
        DocumentSourceLease newSourceLease,
        IReadOnlyList<Annotation> candidates,
        long expectedRevision,
        string? historyLabel = null,
        Func<BaseEffectAnnotation, SKBitmap, BaseEffectAnnotation.EffectPreparationResult>? effectPreparer = null,
        long? maxBatchEffectPixels = null,
        long? maxBatchEffectBytes = null,
        Func<string?>? validateBeforeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(newSourceLease);
        ArgumentNullException.ThrowIfNull(candidates);

        if (_sourceLease is not { } currentLease)
            throw new InvalidOperationException(Strings.ReplaceSource_OpenImageFirst);
        if (Revision != expectedRevision)
            throw new InvalidOperationException(Strings.ReplaceSource_TargetChanged);
        if (HasActiveInteraction)
            throw new InvalidOperationException(Strings.Save_ActiveGesture);

        DocumentSourceLease? candidateLease = null;
        PreparedAnnotationBatch? prepared = null;
        EditorMemento? before = null;
        bool committed = false;

        try
        {
            candidateLease = newSourceLease.Acquire();
            if (!_history.CanAccommodateReplacementPair(currentLease.Source, candidateLease.Source))
                throw new MtifLimitException(Strings.ReplaceSource_MemoryBudgetExceeded);

            prepared = PrepareAnnotationsForSource(
                candidates,
                candidateLease.Source.Bitmap,
                resetSelectionAndZIndex: true,
                oversizedMessage: Strings.ReplaceSource_EffectBudgetExceeded,
                prepareFailedMessage: Strings.ReplaceSource_EffectPrepareFailed,
                effectPreparer: effectPreparer ?? EffectPreparerForTest,
                maxBatchEffectPixels: maxBatchEffectPixels ?? MaxBatchEffectPixelsForTest,
                maxBatchEffectBytes: maxBatchEffectBytes ?? MaxBatchEffectBytesForTest);

            before = CaptureAnnotationEdit(historyLabel ?? Strings.ReplaceSource_HistoryLabel);
            if (Revision != expectedRevision || HasActiveInteraction)
                throw new InvalidOperationException(Strings.ReplaceSource_TargetChanged);
            if (validateBeforeCommit?.Invoke() is { } commitBlockReason)
                throw new InvalidOperationException(commitBlockReason);

            int oldWidth = currentLease.Source.Width;
            int oldHeight = currentLease.Source.Height;
            int newWidth = candidateLease.Source.Width;
            int newHeight = candidateLease.Source.Height;
            bool sourceChanged = !ReferenceEquals(currentLease.Source, candidateLease.Source);

            var oldSourceLease = _sourceLease;
            var oldAnnotations = _annotations.ToArray();
            _sourceLease = candidateLease;
            candidateLease = null;
            CanvasSize = new SKSize(newWidth, newHeight);

            _annotations.Clear();
            _annotations.AddRange(prepared.Transfer());
            _currentAnnotation = null;
            _selectedAnnotation = null;
            SyncNumberCounterFromAnnotations();

            long committedRevision = ++_lastRevision;
            Revision = committedRevision;
            var committedBefore = before;
            before = null;
            _history.AddMemento(committedBefore);
            committed = true;

            List<Exception>? notificationErrors = null;
            try
            {
                InvokePostCommit(() => RevisionChanged?.Invoke(committedRevision), ref notificationErrors);
                if (sourceChanged)
                {
                    var changeInfo = new SourceChangedInfo(oldWidth, oldHeight, newWidth, newHeight, IsHistoryRestore: false);
                    InvokePostCommit(() => SourceChanged?.Invoke(changeInfo), ref notificationErrors);
                }
                InvokePostCommit(() => HistoryChanged?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => InvalidateRequested?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => AnnotationsRestored?.Invoke(), ref notificationErrors);
            }
            finally
            {
                oldSourceLease?.Dispose();
                foreach (var old in oldAnnotations)
                    (old as IDisposable)?.Dispose();
            }

            if (notificationErrors is { Count: > 0 })
            {
                Exception inner = notificationErrors.Count == 1
                    ? notificationErrors[0]
                    : new AggregateException(notificationErrors);
                throw new SourceReplacementNotificationException(inner);
            }
        }
        finally
        {
            if (!committed)
            {
                before?.Dispose();
                prepared?.Dispose();
                candidateLease?.Dispose();
            }
        }
    }

    /// <summary>
    /// Transactionally restores editor state (source lease + annotations + selection + revision) from a peeked memento.
    /// Pops from source stack and pushes the captured reverse memento onto destination only after preparation succeeds.
    /// </summary>
    internal void RestoreStateTransactional(
        EditorMemento target,
        Func<EditorMemento> popSource,
        Action<EditorMemento> pushDestination)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(popSource);
        ArgumentNullException.ThrowIfNull(pushDestination);

        DocumentSourceLease? candidateLease = null;
        PreparedAnnotationBatch? prepared = null;
        EditorMemento? reverse = null;
        EditorMemento? consumed = null;
        bool committed = false;

        try
        {
            candidateLease = target.Source?.Acquire();
            SKBitmap? targetBitmap = candidateLease?.Source.Bitmap;

            if (targetBitmap is not null)
            {
                prepared = PrepareAnnotationsForSource(
                    target.Annotations,
                    targetBitmap,
                    resetSelectionAndZIndex: false,
                    oversizedMessage: Strings.ReplaceSource_RestoreEffectBudgetExceeded,
                    prepareFailedMessage: Strings.ReplaceSource_RestoreEffectPrepareFailed,
                    effectPreparer: EffectPreparerForTest,
                    maxBatchEffectPixels: MaxBatchEffectPixelsForTest,
                    maxBatchEffectBytes: MaxBatchEffectBytesForTest,
                    enforceWholeBatchBudget: false,
                    skipHiddenEffects: true);
            }
            else
            {
                prepared = new PreparedAnnotationBatch(target.Annotations.Select(a => a.Clone()).ToList());
            }

            reverse = CaptureAnnotationEdit(target.Label);

            int oldWidth = _sourceLease?.Source.Width ?? 0;
            int oldHeight = _sourceLease?.Source.Height ?? 0;
            int newWidth = candidateLease?.Source.Width ?? 0;
            int newHeight = candidateLease?.Source.Height ?? 0;
            bool sourceChanged = !ReferenceEquals(_sourceLease?.Source, candidateLease?.Source);

            var oldSourceLease = _sourceLease;
            var oldAnnotations = _annotations.ToArray();

            consumed = popSource();
            var committedReverse = reverse;
            reverse = null;
            pushDestination(committedReverse);

            _sourceLease = candidateLease;
            candidateLease = null;
            CanvasSize = newWidth > 0 && newHeight > 0 ? new SKSize(newWidth, newHeight) : SKSize.Empty;

            _annotations.Clear();
            _annotations.AddRange(prepared.Transfer());
            _currentAnnotation = null;
            SyncNumberCounterFromAnnotations();

            _selectedAnnotation = target.SelectedAnnotationId.HasValue
                ? _annotations.FirstOrDefault(a => a.CanSelect && a.Id == target.SelectedAnnotationId.Value)
                : null;

            long committedRevision = target.Revision;
            Revision = committedRevision;
            committed = true;

            List<Exception>? notificationErrors = null;
            try
            {
                InvokePostCommit(() => RevisionChanged?.Invoke(committedRevision), ref notificationErrors);
                if (sourceChanged)
                {
                    var changeInfo = new SourceChangedInfo(oldWidth, oldHeight, newWidth, newHeight, IsHistoryRestore: true);
                    InvokePostCommit(() => SourceChanged?.Invoke(changeInfo), ref notificationErrors);
                }
                InvokePostCommit(() => HistoryChanged?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => InvalidateRequested?.Invoke(), ref notificationErrors);
                InvokePostCommit(() => AnnotationsRestored?.Invoke(), ref notificationErrors);
            }
            finally
            {
                oldSourceLease?.Dispose();
                foreach (var old in oldAnnotations)
                    (old as IDisposable)?.Dispose();
                consumed?.DisposeFromHistory();
            }

            if (notificationErrors is { Count: > 0 })
            {
                Exception inner = notificationErrors.Count == 1
                    ? notificationErrors[0]
                    : new AggregateException(notificationErrors);
                throw new SourceReplacementNotificationException(inner);
            }
        }
        finally
        {
            if (!committed)
            {
                reverse?.Dispose();
                prepared?.Dispose();
                candidateLease?.Dispose();
            }
        }
    }

    private static void InvokePostCommit(Action action, ref List<Exception>? errors)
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

    /// <summary>
    /// Replace the active annotation layer from persisted project data.
    /// </summary>
    public void RestoreAnnotations(IEnumerable<Annotation> annotations, bool resetHistory = true)
    {
        var snapshot = annotations.Select(annotation => annotation.Clone()).ToList();
        var ids = new HashSet<Guid>();
        if (snapshot.Any(annotation => annotation.Id == Guid.Empty || !ids.Add(annotation.Id)))
            throw new ArgumentException("标注身份缺失或重复。", nameof(annotations));

        ReleaseAnnotations();
        _annotations.AddRange(snapshot);

        _currentAnnotation = null;
        _selectedAnnotation = null;
        _pointerEdit?.Dispose();
        _pointerEdit = null;
        _isDrawing = _isDragging = _isResizing = false;
        SyncNumberCounterFromAnnotations();

        RefreshAnnotationsForCurrentImage();

        if (resetHistory)
        {
            _history?.Dispose();
            _history = new EditorHistory(this) { MaxRetainedSourceBytes = _maxRetainedSourceBytes };
        }

        SetRevision(++_lastRevision);
        InvalidateRequested?.Invoke();
        AnnotationsRestored?.Invoke();
        HistoryChanged?.Invoke();
    }

    #endregion

    #region Rendering

    /// <summary>
    /// Render the source image to an SKCanvas.
    /// Annotations are rendered by the Avalonia visual tree (hybrid rendering).
    /// </summary>
    /// <param name="canvas">Target canvas</param>
    public void Render(SKCanvas canvas)
    {
        canvas.Clear(SKColors.Transparent);

        // Draw source image only — annotations are handled by Avalonia controls
        if (SourceImage != null)
        {
            canvas.DrawBitmap(SourceImage, 0, 0);
        }
    }

    /// <summary>
    /// Get a snapshot of the source image (without annotations) as an SKBitmap.
    /// For full export with annotations, use EditorView.GetSnapshot() which
    /// renders the Avalonia visual tree via RenderTargetBitmap.
    /// </summary>
    public SKBitmap? GetSnapshot()
    {
        if (SourceImage == null) return null;

        var bitmap = new SKBitmap(SourceImage.Width, SourceImage.Height);
        using var canvas = new SKCanvas(bitmap);
        canvas.DrawBitmap(SourceImage, 0, 0);

        return bitmap;
    }

    private IEnumerable<(HandleType Type, SKPoint Position)> GetAnnotationHandles(Annotation annotation)
    {
        if (annotation is FreehandAnnotation)
        {
            yield break;
        }
        else if (annotation is LineAnnotation || annotation is ArrowAnnotation)
        {
            yield return (HandleType.Start, annotation.StartPoint);
            yield return (HandleType.End, annotation.EndPoint);
        }
        else
        {
            var bounds = annotation.GetBounds();
            var center = new SKPoint(bounds.MidX, bounds.MidY);
            float angle = annotation.RotationAngle;
            bool rotate = angle != 0;

            var tl = new SKPoint(bounds.Left, bounds.Top);
            var tm = new SKPoint(bounds.MidX, bounds.Top);
            var tr = new SKPoint(bounds.Right, bounds.Top);
            var mr = new SKPoint(bounds.Right, bounds.MidY);
            var br = new SKPoint(bounds.Right, bounds.Bottom);
            var bm = new SKPoint(bounds.MidX, bounds.Bottom);
            var bl = new SKPoint(bounds.Left, bounds.Bottom);
            var ml = new SKPoint(bounds.Left, bounds.MidY);

            yield return (HandleType.TopLeft, rotate ? RotatePoint(tl, center, angle) : tl);
            yield return (HandleType.TopMiddle, rotate ? RotatePoint(tm, center, angle) : tm);
            yield return (HandleType.TopRight, rotate ? RotatePoint(tr, center, angle) : tr);
            yield return (HandleType.MiddleRight, rotate ? RotatePoint(mr, center, angle) : mr);
            yield return (HandleType.BottomRight, rotate ? RotatePoint(br, center, angle) : br);
            yield return (HandleType.BottomMiddle, rotate ? RotatePoint(bm, center, angle) : bm);
            yield return (HandleType.BottomLeft, rotate ? RotatePoint(bl, center, angle) : bl);
            yield return (HandleType.MiddleLeft, rotate ? RotatePoint(ml, center, angle) : ml);

            // Rotation handle above the top-center for annotations that support node rotation.
            if (SupportsRotationHandle(annotation))
            {
                var rotHandle = new SKPoint(bounds.MidX, bounds.Top - RotationHandleOffset);
                yield return (HandleType.Rotate, rotate ? RotatePoint(rotHandle, center, angle) : rotHandle);
            }
        }
    }

    private static bool SupportsRotationHandle(Annotation annotation)
    {
        return annotation switch
        {
            BaseEffectAnnotation => true,
            TextAnnotation => true,
            SpeechBalloonAnnotation => true,
            RectangleAnnotation => true,
            EllipseAnnotation => true,
            _ => false
        };
    }

    /// <summary>
    /// Rotates a point around a center by the given angle in degrees (clockwise).
    /// </summary>
    private static SKPoint RotatePoint(SKPoint point, SKPoint center, float angleDeg)
    {
        float rad = angleDeg * (float)Math.PI / 180f;
        float cos = (float)Math.Cos(rad);
        float sin = (float)Math.Sin(rad);
        float dx = point.X - center.X;
        float dy = point.Y - center.Y;
        return new SKPoint(
            center.X + dx * cos - dy * sin,
            center.Y + dx * sin + dy * cos);
    }

    #endregion

    #region Annotation Factory

    private Annotation? CreateAnnotation(EditorTool tool)
    {
        return tool switch
        {
            EditorTool.Rectangle => new RectangleAnnotation(),
            EditorTool.Ellipse => new EllipseAnnotation(),
            EditorTool.Line => new LineAnnotation(),
            EditorTool.Arrow => new ArrowAnnotation(),
            EditorTool.Text => new TextAnnotation(),
            EditorTool.Freehand => new FreehandAnnotation(),
            EditorTool.Step => new NumberAnnotation(),
            EditorTool.Blur => new BlurAnnotation(),
            EditorTool.Pixelate => new PixelateAnnotation(),
            EditorTool.Average => new AverageAnnotation(),
            EditorTool.Magnify => new MagnifyAnnotation(),
            EditorTool.Highlight => new HighlightAnnotation(),
            EditorTool.SpeechBalloon => new SpeechBalloonAnnotation(),
            _ => null
        };
    }

    #endregion


    #region IDisposable

    /// <summary>
    /// Dispose editor resources
    /// </summary>
    public void Dispose()
    {
        _history.Dispose();
        _pointerEdit?.Dispose();
        _pointerEdit = null;
        ReleaseAnnotations();
        Interlocked.Exchange(ref _sourceLease, null)?.Dispose();
    }

    #endregion
}
