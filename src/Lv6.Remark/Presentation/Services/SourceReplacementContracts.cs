using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Services;

/// <summary>One-shot request handed from the browser window to the editor to replace a project's base image.</summary>
internal sealed record ReplaceSourceRequest(
    string TargetFtifPath,
    FileObjectId? TargetFileId,
    string NewSourcePath,
    FileStamp? NewSourceStamp = null,
    FileObjectId? NewSourceFileId = null,
    bool AllowExtensionRename = true);

/// <summary>Comparison summary between the current document base image and a replacement candidate image.</summary>
public sealed record SourceReplacementComparison(
    string OldSourceFileName,
    string NewSourceFileName,
    TraceCanvas OldCanvas,
    TraceCanvas NewCanvas,
    int AnnotationCount,
    bool HasOutOfBoundsAnnotations = false)
{
    public bool SameCanvas => OldCanvas == NewCanvas;

    public double ScaleFactor =>
        OldCanvas.Width > 0 && OldCanvas.Height > 0
            ? Math.Min((double)NewCanvas.Width / OldCanvas.Width, (double)NewCanvas.Height / OldCanvas.Height)
            : 1.0;
}

/// <summary>Snapshot of the active target document used to reject stale replacements after dialogs.</summary>
internal sealed record SourceReplacementStamp(
    Guid SessionId,
    string Path,
    long Revision,
    TraceCanvas Canvas,
    int AnnotationCount,
    DocumentSource? SourceIdentity);

/// <summary>Decoded candidate image prepared for source replacement (never merges a second trace).</summary>
internal sealed record DecodedReplacementImage(
    string Path,
    PixelBuffer Pixels,
    Dpi Dpi,
    FileStamp Stamp);

/// <summary>Outcome of replacing the active document's base image.</summary>
public abstract record SourceReplacementOutcome
{
    public sealed record Replaced(
        string NewSourcePath,
        TraceCanvas OldCanvas,
        TraceCanvas NewCanvas,
        int AnnotationCount,
        MtifGeometryMode GeometryMode) : SourceReplacementOutcome;

    public sealed record Cancelled : SourceReplacementOutcome;

    public sealed record Failed(string UserMessage, string? OperationId = null) : SourceReplacementOutcome
    {
        public string? SourcePath { get; init; }
    }
}

/// <summary>Dialogs required by <see cref="SourceReplacementService"/>.</summary>
public interface ISourceReplacementDialogs
{
    Task<string?> PickSourceImageAsync(string? suggestedDirectory, CancellationToken ct);
    Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(SourceReplacementComparison comparison, CancellationToken ct);

    /// <summary>新底图的扩展名与实际格式不符：征询是否更名后使用，默认静默取消（D165）。</summary>
    Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(
        ExtensionMismatchException mismatch,
        Func<string, bool>? isPathProtected,
        CancellationToken ct) =>
        Task.FromResult(ExtensionRenameOutcome.Cancelled());
}

/// <summary>供生产对话框接收句柄级已核验文件对象 ID 的内部扩展接口。</summary>
internal interface IIdentityAwareRenameDialogs
{
    Task<ExtensionRenameOutcome> ConfirmExtensionRenameAsync(
        ExtensionMismatchException mismatch,
        Func<string, FileObjectId?, bool>? isPathProtected,
        CancellationToken ct);
}

/// <summary>Bridge between <see cref="SourceReplacementService"/> and the active editor workspace.</summary>
internal interface ISourceReplacementTarget
{
    bool HasDocument { get; }
    bool IsReadOnly { get; }
    string? GetReplaceBlockReason();
    SourceReplacementStamp? CaptureStamp();
    bool IsCurrent(SourceReplacementStamp stamp);
    IReadOnlyList<string?> GetProtectedPaths() => [];
    IReadOnlyList<FileObjectId> GetProtectedIds() => [];
    TraceHeader? GetCurrentHeader(SourceReplacementStamp stamp);
    IReadOnlyList<Annotation> ReadExistingAnnotations(SourceReplacementStamp stamp);
    void ApplyReplacement(
        SourceReplacementStamp stamp,
        DocumentSourceLease newSourceLease,
        IReadOnlyList<Annotation> candidates,
        string historyLabel,
        FileObjectId? newSourceFileId = null,
        Func<string?>? validateBeforeCommit = null);
}
