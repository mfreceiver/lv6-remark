using System.Globalization;
using System.Text;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Core.Persistence;

/// <summary>
/// Compares incoming <c>.mtif</c> metadata against a target document, plans Id / step-number allocation,
/// and validates saveability via <see cref="ITraceSerializer"/> before committing into <c>EditorCore</c>.
/// </summary>
internal sealed class MtifImportPlanner(ITraceSerializer traceSerializer)
{
    private static readonly CompositeFormat TooManyAnnotationsFormat = CompositeFormat.Parse(Strings.Trace_TooManyAnnotations);
    private static readonly CompositeFormat TooManyPenPointsFormat = CompositeFormat.Parse(Strings.Trace_TooManyPenPoints);
    internal MtifImportPlanner() : this(new TraceSerializer())
    {
    }

    internal static MtifImportComparison Compare(
        AnnotationTrace incoming,
        string targetFileName,
        TraceCanvas targetCanvas,
        IReadOnlyList<Annotation> existing)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(existing);

        var existingNumbers = existing.OfType<NumberAnnotation>().Select(n => n.Number).ToHashSet();
        bool hasNumberConflict = incoming.Annotations.OfType<NumberAnnotation>().Any(n => existingNumbers.Contains(n.Number));
        bool hasOutOfBounds = AnnotationGeometryScaler.HasOutOfBoundsPoints(incoming.Annotations, incoming.Header.Canvas);

        return new MtifImportComparison(
            incoming.Header.Source.FileName,
            targetFileName,
            incoming.Header.Canvas,
            targetCanvas,
            incoming.Annotations.Count,
            existing.Count,
            hasNumberConflict,
            hasOutOfBounds);
    }

    internal MtifImportPlan BuildPlan(
        AnnotationTrace incoming,
        IReadOnlyList<Annotation> existing,
        TraceHeader targetHeader,
        MtifGeometryMode geometryMode,
        MtifMergeMode mergeMode,
        FtifLimits limits)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(targetHeader);
        ArgumentNullException.ThrowIfNull(limits);

        if (incoming.Annotations.Count == 0)
            throw new InvalidOperationException(Strings.Mtif_EmptyAnnotations);

        var transformedIncoming = new List<Annotation>(incoming.Annotations.Count);
        bool scale = geometryMode == MtifGeometryMode.ScaleToFit && incoming.Header.Canvas != targetHeader.Canvas;
        foreach (var item in incoming.Annotations)
        {
            var copy = scale
                ? AnnotationGeometryScaler.ScaleGeometry(item, incoming.Header.Canvas, targetHeader.Canvas)
                : AnnotationGeometryScaler.CloneForImport(item);
            transformedIncoming.Add(copy);
        }

        var finalList = new List<Annotation>(
            mergeMode == MtifMergeMode.Append ? existing.Count + transformedIncoming.Count : transformedIncoming.Count);
        int adjustedNumbers = 0;

        if (mergeMode == MtifMergeMode.Append && existing.Count > 0)
        {
            var reservedIds = new HashSet<Guid>();
            var existingNumbers = new HashSet<int>();
            foreach (var item in existing)
            {
                var clonedExisting = item.Clone();
                clonedExisting.IsSelected = false;
                clonedExisting.ZIndex = 0;
                finalList.Add(clonedExisting);
                reservedIds.Add(clonedExisting.Id);
                if (clonedExisting is NumberAnnotation existingNumber)
                    existingNumbers.Add(existingNumber.Number);
            }

            // Also reserve original incoming Ids so regenerated Guids cannot collide with source Ids either.
            foreach (var item in incoming.Annotations)
                reservedIds.Add(item.Id);

            // Reassign ALL incoming Ids on Append (user-copy rule under I3).
            foreach (var item in transformedIncoming)
            {
                Guid nextId;
                do
                {
                    nextId = Guid.NewGuid();
                }
                while (nextId == Guid.Empty || !reservedIds.Add(nextId));
                item.Id = nextId;
            }

            adjustedNumbers = ResolveStepNumberConflicts(transformedIncoming, existingNumbers);
            finalList.AddRange(transformedIncoming);
        }
        else
        {
            // Replace or empty canvas: preserve source Ids and step numbers verbatim.
            finalList.AddRange(transformedIncoming);
        }

        if (finalList.Count > limits.MaxAnnotations)
            throw new MtifLimitException(string.Format(CultureInfo.CurrentCulture, TooManyAnnotationsFormat, finalList.Count, limits.MaxAnnotations));

        long totalPoints = finalList.OfType<FreehandAnnotation>().Sum(p => (long)p.Points.Count);
        if (totalPoints > limits.MaxPoints)
            throw new MtifLimitException(string.Format(CultureInfo.CurrentCulture, TooManyPenPointsFormat, limits.MaxPoints));

        // Preflight serialize with target header to guarantee the merged set can be saved as .ftif.
        var preflightHeader = targetHeader with { ModifiedAt = DateTimeOffset.UtcNow };
        _ = traceSerializer.Serialize(new AnnotationTrace(preflightHeader, finalList), limits);

        return new MtifImportPlan(finalList, transformedIncoming.Count, adjustedNumbers, mergeMode, geometryMode);
    }

    private static int ResolveStepNumberConflicts(List<Annotation> incoming, HashSet<int> existingNumbers)
    {
        var incomingNumbers = incoming.OfType<NumberAnnotation>().ToList();
        if (incomingNumbers.Count == 0)
            return 0;

        // First reserve all non-conflicting incoming numbers so conflicted ones never steal them.
        var reserved = new HashSet<int>(existingNumbers);
        var conflicting = new List<NumberAnnotation>();
        int maxUsed = existingNumbers.Count > 0 ? existingNumbers.Max() : 0;

        foreach (var number in incomingNumbers)
        {
            if (number.Number is <= 0 or int.MaxValue || !reserved.Add(number.Number))
            {
                conflicting.Add(number);
            }
            else if (number.Number > maxUsed)
            {
                maxUsed = number.Number;
            }
        }

        int adjusted = 0;
        int candidate = maxUsed < int.MaxValue - 1 ? maxUsed + 1 : 1;
        foreach (var number in conflicting)
        {
            int assigned = AllocateNextAvailableNumber(reserved, ref candidate);
            if (assigned == 0)
                throw new InvalidOperationException(Strings.EditorView_NumberRangeExhausted);

            number.Number = assigned;
            adjusted++;
        }

        return adjusted;
    }

    private static int AllocateNextAvailableNumber(HashSet<int> reserved, ref int candidate)
    {
        int start = candidate;
        if (start is <= 0 or >= int.MaxValue)
            start = 1;

        for (int n = start; n < int.MaxValue; n++)
        {
            if (reserved.Add(n))
            {
                candidate = n < int.MaxValue - 1 ? n + 1 : 1;
                return n;
            }
        }

        for (int n = 1; n < start; n++)
        {
            if (reserved.Add(n))
            {
                candidate = n < int.MaxValue - 1 ? n + 1 : 1;
                return n;
            }
        }

        return 0;
    }
}
