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
/// Memento pattern implementation for storing editor state.
/// Owns a document source lease, cloned annotations, selection id, revision, and optional operation label.
/// </summary>
internal sealed class EditorMemento : IDisposable
{
    private DocumentSourceLease? _source;
    private int _annotationsTransferred;
    private int _ownedByHistory;
    private int _disposed;

    /// <summary>
    /// Optional lease to the immutable document source active at this state.
    /// </summary>
    internal DocumentSourceLease? Source => Volatile.Read(ref _source);

    /// <summary>
    /// Duplicated list of annotations owned by this memento until <see cref="TakeAnnotations"/> is called.
    /// </summary>
    public List<Annotation> Annotations { get; }

    /// <summary>
    /// ID of the selected annotation at this state (for undo/redo selection restoration).
    /// </summary>
    public Guid? SelectedAnnotationId { get; }

    public long Revision { get; }

    /// <summary>
    /// Optional summary label describing the edit associated with this snapshot (reserved for undo/redo hints).
    /// </summary>
    public string? Label { get; }

    /// <summary>
    /// Creates a new memento taking ownership of <paramref name="annotations"/> and <paramref name="source"/>.
    /// </summary>
    public EditorMemento(
        List<Annotation> annotations,
        Guid? selectedAnnotationId,
        long revision,
        DocumentSourceLease? source = null,
        string? label = null)
    {
        Annotations = annotations ?? throw new ArgumentNullException(nameof(annotations));
        SelectedAnnotationId = selectedAnnotationId;
        Revision = revision;
        _source = source;
        Label = label;
    }

    /// <summary>
    /// Transfers ownership of the annotation instances out of this memento so <see cref="Dispose"/> will not dispose them.
    /// </summary>
    internal List<Annotation> TakeAnnotations()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        Interlocked.Exchange(ref _annotationsTransferred, 1);
        var items = new List<Annotation>(Annotations);
        Annotations.Clear();
        return items;
    }

    internal void MarkOwnedByHistory()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        Interlocked.Exchange(ref _ownedByHistory, 1);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _ownedByHistory) != 0)
            return;

        DisposeCore();
    }

    internal void DisposeFromHistory() => DisposeCore();

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (Volatile.Read(ref _annotationsTransferred) == 0)
        {
            foreach (var annotation in Annotations)
                (annotation as IDisposable)?.Dispose();
        }

        Annotations.Clear();
        Interlocked.Exchange(ref _source, null)?.Dispose();
    }
}
