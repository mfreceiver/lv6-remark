using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Rendering;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tiff;
using SkiaSharp;
using Shape = Avalonia.Controls.Shapes.Shape;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private bool _persistenceEditLocked;
    private Func<CancellationToken, Task<PixelBuffer?>>? _captureForCopy;
    private CompositeStageTiming _lastCompositeTiming;

    /// <summary>合成图生成内部各检查点的单调时钟时间戳，供保存分段计时换算构建、渲染与转换耗时。</summary>
    private readonly record struct CompositeStageTiming(long Built, long Rendered, long Converted);

    internal void ConfigureDocumentCopy(Func<CancellationToken, Task<PixelBuffer?>> capture) =>
        _captureForCopy = capture;

    /// <summary>创建使用活动文档底图及修订的保存捕获器。</summary>
    /// <remarks>保留 appVersion 参数以兼容现有宿主。新建轨迹使用固定的应用标识。</remarks>
    public IDocumentCapture CreateDocumentCapture(ISaveSession sessions, Func<ImportedDocument?> currentDocument,
        Func<CancellationToken, Task<bool>> commitActiveEdit, ITraceSerializer serializer, FtifLimits limits,
        string appVersion) =>
        new EditorDocumentCapture(this, sessions, currentDocument, null, commitActiveEdit, serializer, limits);

    internal IDocumentCapture CreateSessionDocumentCapture(ISaveSession sessions, Func<bool> hasDocument,
        Func<CancellationToken, Task<bool>> commitActiveEdit, ITraceSerializer serializer, FtifLimits limits) =>
        new EditorDocumentCapture(this, sessions, null, hasDocument, commitActiveEdit, serializer, limits);

    /// <summary>保存写盘期间暂停工作区的键盘与鼠标编辑。</summary>
    public IDisposable LockPersistenceEditing()
    {
        Dispatcher.UIThread.VerifyAccess();
        bool wasEnabled = IsEnabled;
        _persistenceEditLocked = true;
        SetCurrentValue(IsEnabledProperty, false);
        return new EditingLock(this, wasEnabled);
    }

    private static readonly object SuspectAnnotationIndex = new();

    internal PixelBuffer CaptureDocumentComposite(PixelBuffer source, IReadOnlyList<Annotation> annotations,
        CancellationToken ct, SKBitmap? leasedSourceBitmap = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        ct.ThrowIfCancellationRequested();
        if (_workspaceDisposed || (leasedSourceBitmap ?? _editorCore.SourceImage) is not { } editorSource ||
            editorSource.Width != source.Width || editorSource.Height != source.Height)
            throw new InvalidOperationException("无法读取当前文档的原图。");

        IReadOnlyList<Annotation> activeAnnotations = _editorCore.Annotations;
        if (activeAnnotations.Count != annotations.Count)
            throw new InvalidDataException($"合成标注数量与模型不一致：快照 {annotations.Count}，模型 {activeAnnotations.Count}。");

        // 同步构建原图坐标下的视觉层。画布刷新、叠放顺序和窗口布局可继续独立更新。
        var size = new Size(source.Width, source.Height);
        using var sourceBitmap = BitmapConversionHelpers.ToAvaloniBitmap(editorSource);
        var sourceVisual = new Image { Source = sourceBitmap, Stretch = Stretch.None };
        var annotationLayer = new Canvas();
        var root = new Grid { Children = { sourceVisual, annotationLayer } };
        var effectBitmaps = new List<Bitmap>();
        var visuals = new List<(int Index, Control Visual)>();
        try
        {
            for (int i = 0; i < annotations.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var annotation = activeAnnotations[i];
                try
                {
                    ValidateCompositeAnnotation(i, annotation, annotations[i]);
                    if (!annotation.IsVisible)
                        continue;
                    var effect = annotation as BaseEffectAnnotation;
                    if (effect is not null)
                    {
                        if (!BaseEffectAnnotation.HasRenderableArea(effect.GetBounds()))
                            continue;
                        if (effect.EffectBitmap is null)
                            effect.UpdateEffect(editorSource);
                        if (effect.EffectBitmap is null)
                            throw new InvalidDataException($"标注 {i + 1}（{annotation.ToolType}，{annotation.Id}）无法从底图生成效果位图。");
                    }

                    var visual = AnnotationVisualFactory.CreateVisualControl(annotation)
                        ?? throw new InvalidDataException($"标注 {i + 1}（{annotation.ToolType}，{annotation.Id}）无法建立视觉。");
                    AnnotationVisualFactory.UpdateVisualControl(visual, annotation, AnnotationVisualMode.Persisted,
                        size.Width, size.Height);
                    if (effect is not null)
                    {
                        AnnotationEffectVisualUpdater.ApplyEffectBrush(visual, effect);
                        if (visual is Shape { Fill: ImageBrush { Source: Bitmap bitmap } })
                            effectBitmaps.Add(bitmap);
                    }
                    annotationLayer.Children.Add(visual);
                    visuals.Add((i, visual));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ex.Data[SuspectAnnotationIndex] = i;
                    throw;
                }
            }

            root.Measure(size);
            root.Arrange(new Rect(size));
            if (root.Bounds.Size != size || annotationLayer.Bounds.Size != size || sourceVisual.Bounds.Size != size)
                throw new InvalidDataException($"合成布局尺寸不一致：应为 {size}，内容根 {root.Bounds.Size}，标注层 {annotationLayer.Bounds.Size}，底图层 {sourceVisual.Bounds.Size}。");
            foreach (var (index, visual) in visuals)
            {
                if (!HasFiniteBounds(visual.Bounds))
                {
                    var annotation = activeAnnotations[index];
                    var error = new InvalidDataException($"标注 {index + 1}（{annotation.ToolType}，{annotation.Id}）的合成布局边界无效：{visual.Bounds}。");
                    error.Data[SuspectAnnotationIndex] = index;
                    throw error;
                }
            }
            new EffectLayerClipping().Update(annotationLayer, sourceVisual, new Rect(size),
                editorSource.AlphaType == SkiaSharp.SKAlphaType.Opaque);
            long built = Stopwatch.GetTimestamp();

            using var renderTarget = new RenderTargetBitmap(new PixelSize(source.Width, source.Height), new Vector(96, 96));
            renderTarget.Render(root);
            long rendered = Stopwatch.GetTimestamp();
            using var composite = BitmapConversionHelpers.ToSKBitmap(renderTarget);
            if (composite.Width != source.Width || composite.Height != source.Height)
                throw new InvalidDataException($"合成位图尺寸不一致：应为 {source.Width}×{source.Height}，实际为 {composite.Width}×{composite.Height}。");
            var pixels = PixelBridge.FromBitmap(composite, source.Layout, ct: ct);
            _lastCompositeTiming = new CompositeStageTiming(built, rendered, Stopwatch.GetTimestamp());
            return pixels;
        }
        finally
        {
            foreach (var bitmap in effectBitmaps)
                bitmap.Dispose();
        }
    }

    private static void ValidateCompositeAnnotation(int index, Annotation active, Annotation snapshot)
    {
        string? difference = (active, snapshot) switch
        {
            _ when active.Id != snapshot.Id => $"标识或顺序：快照 {snapshot.Id}，模型 {active.Id}",
            _ when active.GetType() != snapshot.GetType() => $"类型：快照 {snapshot.GetType().Name}，模型 {active.GetType().Name}",
            _ when active.IsVisible != snapshot.IsVisible => $"可见：快照 {snapshot.IsVisible}，模型 {active.IsVisible}",
            _ when active.IsLocked != snapshot.IsLocked => $"锁定：快照 {snapshot.IsLocked}，模型 {active.IsLocked}",
            _ => null
        };
        if (difference is not null)
            throw new InvalidDataException($"合成标注 {index + 1}（{active.GetType().Name}，{active.Id}）与模型不一致（{difference}）。");
    }

    private CaptureDiagnosticContext DescribeCaptureFailure(string phase, Exception error)
    {
        var annotations = _editorCore.Annotations;
        var visuals = this.FindControl<Canvas>("AnnotationCanvas")?.Children
            .Where(control => control is not TextBox && control.Tag is Annotation).ToArray();
        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        int? suspect = TraceSerializer.GetAnnotationErrorIndex(error) ?? error.Data[SuspectAnnotationIndex] as int?;
        for (int i = 0; i < annotations.Count; i++)
        {
            var annotation = annotations[i];
            string type = annotation.GetType().Name;
            types[type] = types.GetValueOrDefault(type) + 1;
            if (suspect is null && (visuals is null || i >= visuals.Length ||
                !ReferenceEquals(visuals[i].Tag, annotation) || visuals[i].IsVisible != annotation.IsVisible ||
                annotation is BaseEffectAnnotation { IsVisible: true, EffectBitmap: null } effect &&
                BaseEffectAnnotation.HasRenderableArea(effect.GetBounds())))
                suspect = i;
        }

        CaptureAnnotationDiagnostic? firstSuspect = null;
        if (suspect is int index && index >= 0 && index < annotations.Count)
            firstSuspect = DescribeAnnotation(annotations[index], index);

        return new CaptureDiagnosticContext(phase, annotations.Count, types, visuals?.Length, firstSuspect);
    }

    private static CaptureAnnotationDiagnostic DescribeAnnotation(Annotation annotation, int index)
    {
        float? width = null;
        float? height = null;
        try
        {
            var bounds = annotation.GetBounds();
            if (float.IsFinite(bounds.Width)) width = bounds.Width;
            if (float.IsFinite(bounds.Height)) height = bounds.Height;
        }
        catch (Exception)
        {
            // 轨迹已经损坏时，几何诊断可能不可用。仍保留原始保存异常。
        }
        return new CaptureAnnotationDiagnostic(index + 1, annotation.Id, annotation.GetType().Name, width, height);
    }

    private static bool HasFiniteBounds(Rect bounds) =>
        double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
        double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height);

    private sealed class EditorDocumentCapture(EditorView view, ISaveSession sessions,
        Func<ImportedDocument?>? currentDocument, Func<bool>? hasDocument,
        Func<CancellationToken, Task<bool>> commitActiveEdit,
        ITraceSerializer serializer, FtifLimits limits) : IDocumentCapture, ICaptureStageTiming
    {
        private Guid _headerSession;
        private DocumentSource? _headerSource;
        private TraceHeader? _generatedHeader;

        /// <summary>最近一次成功捕获的各阶段耗时；在修订检查通过后写入。</summary>
        public CaptureStageTiming LastCapture { get; private set; }

        public async Task<string?> GetSaveBlockReasonAsync(CancellationToken ct)
        {
            return await Dispatcher.UIThread.InvokeAsync(view.GetPersistenceBlockReason, DispatcherPriority.Normal, ct);
        }

        public async Task<DocumentSnapshot> CaptureAsync(Guid sessionId, CancellationToken ct)
        {
            return await Dispatcher.UIThread.InvokeAsync(() => CaptureOnUiAsync(sessionId, ct));
        }

        private async Task<DocumentSnapshot> CaptureOnUiAsync(Guid sessionId, CancellationToken ct)
        {
            string phase = "session";
            long started = Stopwatch.GetTimestamp();
            long activeEdit = started;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (sessions.Active?.Id != sessionId)
                    throw new InvalidOperationException("没有可捕获的活动文档。");

                phase = "active-edit";
                if (!await commitActiveEdit(ct))
                    throw new ActiveEditException();
                activeEdit = Stopwatch.GetTimestamp();

                phase = "session";
                ct.ThrowIfCancellationRequested();
                var fallbackDocument = currentDocument?.Invoke();
                bool documentPresent = hasDocument is not null ? hasDocument() : fallbackDocument is not null;
                if (sessions.Active is not { } active || active.Id != sessionId || !documentPresent)
                    throw new InvalidOperationException("没有可捕获的活动文档。");

                phase = "source";
                using var sourceLease = view._editorCore.AcquireSourceLease();
                if (view._workspaceDisposed || sourceLease is null)
                    throw new InvalidOperationException("无法读取当前文档的原图。");

                DocumentSource currentSource = sourceLease.Source;
                var source = currentSource.Pixels ?? fallbackDocument?.BaseOrFlat
                    ?? throw new InvalidOperationException("无法读取当前文档的原图。");
                var dpi = currentSource.Pixels is not null
                    ? currentSource.Dpi
                    : fallbackDocument?.Dpi ?? currentSource.Dpi;
                var editorSource = currentSource.Bitmap;
                if (editorSource.Width != source.Width || editorSource.Height != source.Height)
                    throw new InvalidOperationException("无法读取当前文档的原图。");

                if (active.FlatReadOnly || fallbackDocument is { FlatReadOnly: true })
                {
                    // 平坦只读会话不经过轨迹与合成，各阶段耗时为零。
                    LastCapture = default;
                    return new DocumentSnapshot(sessionId, active.Revision, source, source,
                        ReadOnlyMemory<byte>.Empty, dpi);
                }

                phase = "identity";
                view._editorCore.RepairAnnotationIdentities();
                if (sessions.Active is not { } repaired || repaired.Id != sessionId ||
                    !view._editorCore.IsSameSource(currentSource))
                    throw new InvalidOperationException("捕获期间活动文档已更改。");
                active = repaired;

                phase = "trace";
                var now = DateTimeOffset.UtcNow;
                if (_headerSession != sessionId || !ReferenceEquals(_headerSource, currentSource))
                {
                    _headerSession = sessionId;
                    _headerSource = currentSource;
                    _generatedHeader = null;
                }

                var header = currentSource.Header ?? fallbackDocument?.Header ?? (_generatedHeader ??= new TraceHeader(
                    TraceSerializer.CurrentVersion,
                    ProductInfo.TechnicalName,
                    now,
                    now,
                    new TraceSource(Path.GetFileName(currentSource.OriginalPath ?? active.Path),
                        source.Layout == PixelLayout.Rgb24 ? "RGB24" : "RGBA32"),
                    new TraceCanvas(source.Width, source.Height)));
                // 捕获剩余部分在同一次 UI 调用中完成，底图、轨迹与视觉共享相同修订与底图身份。
                var annotations = view._editorCore.Annotations.ToArray();
                var captured = new AnnotationTrace(header with { ModifiedAt = now }, annotations);
                byte[] trace = serializer.Serialize(TraceFallbacks.ForSave(captured, editorSource), limits);
                long traced = Stopwatch.GetTimestamp();

                phase = "composite";
                var composite = view.CaptureDocumentComposite(source, annotations, ct, editorSource);
                var timing = view._lastCompositeTiming;

                phase = "revision";
                if (sessions.Active is not { } after || after.Id != sessionId || after.Revision != active.Revision ||
                    !view._editorCore.IsSameSource(currentSource))
                    throw new InvalidOperationException("捕获期间活动文档已更改。");

                LastCapture = new CaptureStageTiming(
                    Stopwatch.GetElapsedTime(started, activeEdit),
                    Stopwatch.GetElapsedTime(activeEdit, traced),
                    Stopwatch.GetElapsedTime(traced, timing.Built),
                    Stopwatch.GetElapsedTime(timing.Built, timing.Rendered),
                    Stopwatch.GetElapsedTime(timing.Rendered, timing.Converted));
                return new DocumentSnapshot(sessionId, active.Revision, source, composite, trace, dpi)
                {
                    SavedTrace = currentSource.SavedTrace
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ex.Data[typeof(CaptureDiagnosticContext)] = view.DescribeCaptureFailure(phase, ex);
                throw;
            }
        }
    }

    private sealed class EditingLock(EditorView view, bool wasEnabled) : IDisposable
    {
        public void Dispose()
        {
            view._persistenceEditLocked = false;
            view.SetCurrentValue(IsEnabledProperty, wasEnabled);
        }
    }
}
