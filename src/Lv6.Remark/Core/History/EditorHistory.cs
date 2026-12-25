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
using Lv6.Remark.Core.Editor;

namespace Lv6.Remark.Core.History;

/// <summary>
/// Manages undo/redo history for the editor using the Memento pattern.
/// Adapted from ShareX's ImageEditorHistory implementation.
/// </summary>
internal sealed class EditorHistory : IDisposable
{
    public bool CanUndo => _undoMementoStack.Count > 0;
    public bool CanRedo => _redoMementoStack.Count > 0;

    internal int UndoCount => _undoMementoStack.Count;
    internal int RedoCount => _redoMementoStack.Count;

    /// <summary>
    /// Maximum number of history snapshots.
    /// </summary>
    internal const int MaxMementos = 50;

    /// <summary>
    /// Default retained memory budget across distinct document sources (active + history stacks).
    /// </summary>
    internal const long DefaultMaxRetainedSourceBytes = 512L * 1024 * 1024;

    internal long MaxRetainedSourceBytes { get; set; } = DefaultMaxRetainedSourceBytes;

    private readonly EditorCore _editorCore;
    private readonly Stack<EditorMemento> _undoMementoStack = new();
    private readonly Stack<EditorMemento> _redoMementoStack = new();

    public EditorHistory(EditorCore editorCore)
    {
        _editorCore = editorCore;
    }

    /// <summary>
    /// Add a memento to the undo stack, clear redo stack, and enforce count and source-memory budgets.
    /// Trimming always happens after commit and preserves the most recent undo entry.
    /// </summary>
    internal void AddMemento(EditorMemento memento)
    {
        memento.MarkOwnedByHistory();
        _undoMementoStack.Push(memento);
        ClearStack(_redoMementoStack);
        TrimUndoHistory();
    }

    private void TrimUndoHistory()
    {
        // Stack enumeration runs from newest (0) to oldest (Length - 1).
        EditorMemento[] mementos = _undoMementoStack.ToArray();
        int keepCount = Math.Min(mementos.Length, MaxMementos);
        var toDispose = new List<EditorMemento>();

        for (int i = keepCount; i < mementos.Length; i++)
        {
            toDispose.Add(mementos[i]);
        }

        if (keepCount > 1)
        {
            var sourceCounts = new Dictionary<DocumentSource, int>(ReferenceEqualityComparer.Instance);
            var activeSource = _editorCore.CurrentSource;
            long totalBytes = 0;

            if (activeSource is not null)
            {
                sourceCounts[activeSource] = 1;
                totalBytes = SaturatingAdd(totalBytes, activeSource.EstimatedBytes);
            }

            for (int i = 0; i < keepCount; i++)
            {
                if (mementos[i].Source?.Source is { } source)
                {
                    if (sourceCounts.TryGetValue(source, out int count))
                    {
                        sourceCounts[source] = count + 1;
                    }
                    else
                    {
                        sourceCounts[source] = 1;
                        totalBytes = SaturatingAdd(totalBytes, source.EstimatedBytes);
                    }
                }
            }

            while (keepCount > 1 && totalBytes > MaxRetainedSourceBytes && sourceCounts.Count > 1)
            {
                var oldest = mementos[keepCount - 1];
                keepCount--;
                toDispose.Add(oldest);

                if (oldest.Source?.Source is { } source && sourceCounts.TryGetValue(source, out int count))
                {
                    if (count <= 1)
                    {
                        sourceCounts.Remove(source);
                        totalBytes -= source.EstimatedBytes;
                    }
                    else
                    {
                        sourceCounts[source] = count - 1;
                    }
                }
            }
        }

        if (toDispose.Count > 0)
        {
            _undoMementoStack.Clear();
            for (int i = keepCount - 1; i >= 0; i--)
            {
                _undoMementoStack.Push(mementos[i]);
            }

            foreach (var evicted in toDispose)
            {
                evicted.DisposeFromHistory();
            }
        }
    }

    internal long ComputeRetainedSourceBytes()
    {
        var seen = new HashSet<DocumentSource>(ReferenceEqualityComparer.Instance);
        long total = 0;

        if (_editorCore.CurrentSource is { } active && seen.Add(active))
            total = SaturatingAdd(total, active.EstimatedBytes);

        foreach (var memento in _undoMementoStack)
        {
            if (memento.Source?.Source is { } source && seen.Add(source))
                total = SaturatingAdd(total, source.EstimatedBytes);
        }

        foreach (var memento in _redoMementoStack)
        {
            if (memento.Source?.Source is { } source && seen.Add(source))
                total = SaturatingAdd(total, source.EstimatedBytes);
        }

        return total;
    }

    internal bool CanAccommodateReplacementPair(DocumentSource currentSource, DocumentSource candidateSource)
    {
        if (ReferenceEquals(currentSource, candidateSource))
            return true;

        long required = SaturatingAdd(currentSource.EstimatedBytes, candidateSource.EstimatedBytes);
        return required <= MaxRetainedSourceBytes;
    }

    private static long SaturatingAdd(long first, long second)
    {
        if (second > long.MaxValue - first)
            return long.MaxValue;
        return first + second;
    }

    /// <summary>
    /// Captures the annotation order, source lease, selection, and revision before an edit.
    /// </summary>
    public void CreateAnnotationsMemento(Annotation? excludeAnnotation = null, string? label = null)
    {
        AddMemento(Capture(excludeAnnotation, label));
    }

    internal EditorMemento Capture(Annotation? excludeAnnotation = null, string? label = null)
    {
        List<Annotation> annotations = _editorCore.GetAnnotationsSnapshot(excludeAnnotation);
        DocumentSourceLease? sourceLease = _editorCore.AcquireSourceLease();
        return new EditorMemento(annotations, _editorCore.SelectedAnnotation?.Id, _editorCore.Revision, sourceLease, label);
    }

    internal string? PeekUndoLabel() => _undoMementoStack.TryPeek(out var memento) ? memento.Label : null;
    internal string? PeekRedoLabel() => _redoMementoStack.TryPeek(out var memento) ? memento.Label : null;

    /// <summary>
    /// Undo the last operation
    /// </summary>
    public void Undo()
    {
        TryUndo(out _);
    }

    /// <summary>
    /// Redo the last undone operation
    /// </summary>
    public void Redo()
    {
        TryRedo(out _);
    }

    internal bool TryUndo(out string? label) =>
        RestoreMemento(_undoMementoStack, _redoMementoStack, out label);

    internal bool TryRedo(out string? label) =>
        RestoreMemento(_redoMementoStack, _undoMementoStack, out label);

    private bool RestoreMemento(Stack<EditorMemento> source, Stack<EditorMemento> destination, out string? label)
    {
        if (!source.TryPeek(out EditorMemento? target))
        {
            label = null;
            return false;
        }

        string? restoredLabel = target.Label;
        _editorCore.RestoreStateTransactional(target, () =>
        {
            // Commit point callback: execute stack transfer before post-commit notifications fire.
            source.Pop();
            return target;
        }, memento =>
        {
            memento.MarkOwnedByHistory();
            destination.Push(memento);
        });
        label = restoredLabel;
        return true;
    }

    /// <summary>
    /// Clear all history and dispose resources
    /// </summary>
    public void Dispose()
    {
        ClearStack(_undoMementoStack);
        ClearStack(_redoMementoStack);
    }

    private static void ClearStack(Stack<EditorMemento> stack)
    {
        while (stack.TryPop(out EditorMemento? memento))
        {
            memento.DisposeFromHistory();
        }
    }
}
