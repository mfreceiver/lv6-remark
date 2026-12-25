using Lv6.Remark.Core.Annotations;

namespace Lv6.Remark.Core.Persistence;

/// <summary>Resolution mismatch handling mode when importing a <c>.mtif</c> file.</summary>
public enum MtifGeometryMode
{
    Original,
    ScaleToFit
}

/// <summary>Merge handling mode when the target document already has annotations.</summary>
public enum MtifMergeMode
{
    Replace,
    Append
}

/// <summary>Format constants and error metadata for <c>.mtif</c> annotation migration files.</summary>
public static class MtifFormat
{
    public const string Extension = ".mtif";
    public const string FormatId = "lv6-remark.mtif";
    public const int CurrentVersion = 1;
    public const int MaxFileBytes = 64 << 20;
    public const int MaxEnvelopeDepth = 65;

    public static bool IsMtifPath(string? path) =>
        !string.IsNullOrEmpty(path) &&
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Raised when a <c>.mtif</c> file uses an unsupported envelope version or annotation discriminator.</summary>
public sealed class MtifCompatibilityException : System.Text.Json.JsonException
{
    public MtifCompatibilityException(int? version, string? discriminator, Exception? inner = null)
        : base(version is int v ? $"不支持的批注文件版本 {v}。" : $"不支持的标注类型“{discriminator}”。", inner)
    {
        Version = version;
        Discriminator = discriminator;
    }

    public int? Version { get; }
    public string? Discriminator { get; }
}

/// <summary>Raised when a <c>.mtif</c> file exceeds configured size, count, or canvas limits.</summary>
public sealed class MtifLimitException(string message, Exception? inner = null)
    : System.Text.Json.JsonException(message, inner);

/// <summary>Comparison summary between an incoming <c>.mtif</c> trace and the target document.</summary>
public sealed record MtifImportComparison(
    string SourceFileName,
    string TargetFileName,
    TraceCanvas SourceCanvas,
    TraceCanvas TargetCanvas,
    int IncomingCount,
    int ExistingCount,
    bool HasNumberConflict = false,
    bool HasOutOfBoundsAnnotations = false)
{
    public bool SameFileName =>
        string.Equals(
            Path.GetFileNameWithoutExtension(SourceFileName),
            Path.GetFileNameWithoutExtension(TargetFileName),
            StringComparison.Ordinal);

    public bool SameCanvas =>
        SourceCanvas == TargetCanvas;

    public bool HasExistingAnnotations =>
        ExistingCount > 0;

    public double ScaleFactor =>
        SourceCanvas.Width > 0 && SourceCanvas.Height > 0
            ? Math.Min((double)TargetCanvas.Width / SourceCanvas.Width, (double)TargetCanvas.Height / SourceCanvas.Height)
            : 1.0;
}

/// <summary>Prepared annotation list and summary ready to commit into <c>EditorCore</c>.</summary>
internal sealed record MtifImportPlan(
    IReadOnlyList<Annotation> FinalAnnotations,
    int ImportedCount,
    int AdjustedNumberCount,
    MtifMergeMode MergeMode,
    MtifGeometryMode GeometryMode);
