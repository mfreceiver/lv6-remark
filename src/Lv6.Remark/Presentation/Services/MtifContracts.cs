using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Persistence;

namespace Lv6.Remark.Presentation.Services;

/// <summary>Snapshot of the target document state used to detect concurrent changes during <c>.mtif</c> import.</summary>
public sealed record MtifTargetStamp(
    Guid SessionId,
    string Path,
    long Revision,
    TraceCanvas Canvas,
    int AnnotationCount);

/// <summary>Minimal read-only metadata snapshot for exporting the active document as <c>.mtif</c>.</summary>
public sealed record MtifActiveExportSnapshot(
    Guid SessionId,
    string Path,
    long Revision,
    TraceHeader Header,
    IReadOnlyList<Annotation> Annotations);

/// <summary>Outcome of exporting annotations to a <c>.mtif</c> file.</summary>
public abstract record MtifExportOutcome
{
    public sealed record Exported(string TargetPath, int AnnotationCount) : MtifExportOutcome;
    public sealed record Cancelled : MtifExportOutcome;
    public sealed record Failed(string UserMessage, string? OperationId = null) : MtifExportOutcome
    {
        public string? TargetPath { get; init; }
    }
}

/// <summary>Outcome of importing annotations from a <c>.mtif</c> file.</summary>
public abstract record MtifImportOutcome
{
    public sealed record Imported(
        string SourcePath,
        int AnnotationCount,
        int AdjustedNumberCount,
        MtifGeometryMode GeometryMode,
        MtifMergeMode MergeMode) : MtifImportOutcome;

    public sealed record Cancelled : MtifImportOutcome;

    public sealed record Failed(string UserMessage, string? OperationId = null) : MtifImportOutcome
    {
        public string? SourcePath { get; init; }
    }
}

/// <summary>Dialogs required by <see cref="MtifExportService"/>.</summary>
public interface IMtifExportDialogs
{
    Task<bool> ConfirmOverwriteAsync(string targetPath, CancellationToken ct);
}

/// <summary>Dialogs required by <see cref="MtifImportService"/>.</summary>
public interface IMtifImportDialogs
{
    Task<string?> PickImportFileAsync(string? suggestedDirectory, CancellationToken ct);
    Task<bool> ConfirmFileNameMismatchAsync(MtifImportComparison comparison, CancellationToken ct);
    Task<MtifGeometryMode?> ConfirmResolutionMismatchAsync(MtifImportComparison comparison, CancellationToken ct);
    Task<MtifMergeMode?> ConfirmConflictAsync(MtifImportComparison comparison, CancellationToken ct);
}

/// <summary>Read-only access to the active editor document for <c>.mtif</c> export.</summary>
public interface IMtifExportSource
{
    string? GetExportBlockReason();
    MtifActiveExportSnapshot? CaptureActiveSnapshot(Guid sessionId);
    IDisposable? LockEditing() => null;
}

/// <summary>Bridge between <see cref="MtifImportService"/> and the active editor workspace.</summary>
public interface IMtifImportTarget
{
    bool HasDocument { get; }
    bool IsReadOnly { get; }
    string? GetImportBlockReason();
    MtifTargetStamp? CaptureStamp();
    bool IsCurrent(MtifTargetStamp stamp);
    TraceHeader? GetTargetHeader(MtifTargetStamp stamp);
    IReadOnlyList<Annotation> ReadExistingAnnotations(MtifTargetStamp stamp);
    void ApplyImport(MtifTargetStamp stamp, IReadOnlyList<Annotation> candidates);
}
