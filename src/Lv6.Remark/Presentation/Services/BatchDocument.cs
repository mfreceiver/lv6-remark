using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Presentation.Controls;
using Avalonia.Platform;
using SkiaSharp;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>无窗口宿主使用与编辑窗一致的合成、编码、回读和提交路径。仅显式原地编辑可替换打开的工程。</summary>
public static class BatchDocument
{
    public static Task<(ImportedDocument Document, PixelBuffer? Composite)> OpenAsync(string path, CancellationToken ct)
    {
        var limits = new FtifLimits();
        var importer = new ImageImportDispatcher(new FtifCodec(limits), new TraceSerializer(), limits);
        PixelBuffer? composite = null;
        var request = new ImportRequest(path, ImportPurpose.Edit) { CaptureComposite = pixels => composite = pixels };
        var document = (ImportedDocument)importer.Open(request, ct);
        return Task.FromResult((document, document.FlatReadOnly ? document.BaseOrFlat : composite));
    }

    public static byte[] Serialize(AnnotationTrace trace, PixelBuffer source)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var serializer = new TraceSerializer();
        var limits = new FtifLimits();
        if (!trace.Annotations.Any(annotation => annotation is AverageAnnotation))
            return serializer.Serialize(trace, limits);
        using var bitmap = PixelBridge.ToBitmap(source);
        return serializer.Serialize(TraceFallbacks.ForSave(trace, bitmap), limits);
    }

    public static AnnotationTrace Previous(ImportedDocument source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return TraceHistory.Previous(source.OpeningTrace,
            new TraceCanvas(source.BaseOrFlat.Width, source.BaseOrFlat.Height), new FtifLimits());
    }

    public static void Move(Annotation annotation, float dx, float dy)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        annotation.MoveBy(dx, dy);
    }

    public static PixelBuffer Render(PixelBuffer source, IReadOnlyList<Annotation> annotations, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(annotations);
        if (annotations.Count == 0) return source;
        using var typeface = OutlinedTextControl.BatchFont is not null && annotations.Any(a => a is NumberAnnotation)
            ? LoadNumberFont() : null;
        if (typeface is not null)
        {
            annotations = annotations.Select(a =>
            {
                if (a is not NumberAnnotation number) return a;
                var copy = (NumberAnnotation)number.Clone();
                copy.MeasurementTypeface = typeface;
                return copy;
            }).ToArray();
        }
        var view = new EditorView();
        try
        {
            var lease = DocumentSource.Create(PixelBridge.ToBitmap(source, ct), source, new Dpi(96, 96), null);
            view.EditorCore.InstallDocument(lease, annotations);
            return view.CaptureDocumentComposite(source, view.EditorCore.Annotations, ct);
        }
        finally
        {
            view.DisposeWorkspace();
        }
    }

    private static SKTypeface LoadNumberFont()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf"));
        return SKTypeface.FromStream(stream) ?? throw new InvalidDataException("无法读取编号字体。");
    }

    public static Task WriteProjectAsync(string path, ImportedDocument source, PixelBuffer composite,
        ReadOnlyMemory<byte> trace, bool inPlace, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (inPlace && (!source.IsFtifProject || source.FlatReadOnly ||
            !SaveFileTransaction.PathComparer.Equals(Path.GetFullPath(path), Path.GetFullPath(source.Path))))
            throw new InvalidOperationException("只能原地保存已打开的可编辑工程。");
        var limits = new FtifLimits();
        var codec = new FtifCodec(limits);
        var thumbnail = PixelBridge.OnWhite(PixelBridge.Resize(composite, 256, ct), ct);
        trace = TraceHistory.Attach(trace, source.OpeningTrace,
            new TraceCanvas(source.BaseOrFlat.Width, source.BaseOrFlat.Height), limits);
        var document = new FtifDocument(composite, source.BaseOrFlat, thumbnail, trace, source.Dpi, ProductInfo.Version);
        var expected = codec.ExpectedManifest(document, ct);
        return WriteAsync(path, inPlace ? source.OpeningStamp : null,
            output => SaveService.CheckManifest(expected, codec.Write(output, document, ct)),
            input => SaveService.CheckManifest(expected, codec.Verify(input, ct)), ct);
    }

    public static Task ExportAsync(string path, PixelBuffer composite, Dpi dpi, ExportFormat format,
        int quality, CancellationToken ct)
    {
        var writer = new EditorImageFileWriter(new FtifCodec(new FtifLimits()));
        return WriteAsync(path, null, stream => writer.Write(stream, composite, dpi, format, quality, ct),
            stream => writer.Verify(stream, composite, format, ct), ct);
    }

    private static async Task WriteAsync(string path, FileStamp? expected, Action<Stream> write, Action<Stream> verify, CancellationToken ct)
    {
        using var reservation = SaveFileTransaction.Reserve(Path.GetFullPath(path));
        await new SaveFileTransaction(new SaveFileSystem()).WriteAsync(reservation, expected, write, verify, () => true, ct);
    }
}
