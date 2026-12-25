using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Core.Persistence;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Tiff;

namespace Lv6.Remark.Presentation.Views;

public partial class EditorView
{
    private static readonly CompositeFormat SavedHistoryDifferenceFormat = CompositeFormat.Parse(Strings.SavedHistory_Difference);

    internal async Task OpenHistoryAsync(Window owner, MainViewModel vm)
    {
        if (GetMtifBlockReason() is { } block)
        {
            vm.ShowNotification(block);
            return;
        }

        using var lease = _editorCore.AcquireSourceLease();
        if (lease is null || vm.ActiveHistorySessionId is not { } sessionId)
            return;
        var source = lease.Source;
        var saved = source.SavedTrace;
        var bytes = saved.Bytes.ToArray();
        long revision = _editorCore.Revision;
        var limits = new FtifLimits();
        var canvas = new TraceCanvas(source.Width, source.Height);
        AnnotationTrace? previous = null;
        List<Annotation>? current = null;
        try
        {
            bool hasPrevious = TraceHistory.HasPrevious(bytes);
            try
            {
                previous = TraceHistory.Previous(bytes, canvas, limits);
            }
            catch (Exception ex) when (hasPrevious && ex is (JsonException or InvalidOperationException or ArgumentException or IOException))
            {
                // The field exists but cannot be restored; clearing it still uses the normal save transaction.
            }

            int choice;
            if (previous is null)
            {
                choice = await MtifChoiceDialog<int>.ShowAsync(owner, Strings.SavedHistory_Title,
                    Strings.SavedHistory_InvalidClear,
                    [(Strings.Confirm_Cancel, 0), (Strings.SavedHistory_Clear, 2)],
                    0, DialogTone.Warning, true, 2, CancellationToken.None);
            }
            else
            {
                current = _editorCore.GetAnnotationsSnapshotForPersistence();
                string message = DescribeHistory(previous, current, limits);
                var items = previous.Annotations.Reverse().Select((item, index) =>
                {
                    var bounds = item.GetBounds();
                    var label = Controls.AnnotationListPanel.GetItemLabel(item);
                    return $"{index + 1}. {label}  ({bounds.Left:0}, {bounds.Top:0})";
                }).ToArray();
                choice = await new MtifChoiceDialog<int>(Strings.SavedHistory_Title, message,
                    [(Strings.Confirm_Cancel, 0), (Strings.SavedHistory_Restore, 1), (Strings.SavedHistory_Clear, 2)],
                    0, DialogTone.Warning, true, 2, items).ShowChoicesAsync(owner, 0, CancellationToken.None);
            }
            if (choice == 0)
                return;

            using var active = _editorCore.AcquireSourceLease();
            if (active is null || !ReferenceEquals(active.Source, source) ||
                vm.ActiveHistorySessionId != sessionId || _editorCore.Revision != revision ||
                !saved.Bytes.Span.SequenceEqual(bytes) || GetMtifBlockReason() is not null)
            {
                vm.ShowNotification(Strings.Mtif_InvalidTarget);
                return;
            }

            if (choice == 1)
            {
                _editorCore.ImportAnnotations(previous!.Annotations, revision, historyLabel: Strings.SavedHistory_Restore);
                vm.ShowNotification(Strings.SavedHistory_Restored);
                return;
            }

            await vm.SaveHistoryClearAsync(sessionId, new HistoryClearApproval(revision, saved, bytes));
        }
        catch (EditorCore.MtifPostCommitNotificationException)
        {
            // The edit is already committed; do not report it as a failed restore.
            vm.ShowNotification(Strings.SavedHistory_Restored);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or IOException)
        {
            await MtifDialogs.ShowFailureAsync(owner, Strings.SavedHistory_Title, Strings.SavedHistory_Unavailable, CancellationToken.None);
        }
        finally
        {
            if (previous is not null)
                foreach (var item in previous.Annotations) (item as IDisposable)?.Dispose();
            if (current is not null)
                foreach (var item in current) (item as IDisposable)?.Dispose();
        }
    }

    internal static string DescribeHistory(AnnotationTrace previous, IReadOnlyList<Annotation> current, FtifLimits limits)
    {
        var serializer = new TraceSerializer();
        using var oldDocument = JsonDocument.Parse(serializer.Serialize(previous, limits));
        using var newDocument = JsonDocument.Parse(serializer.Serialize(new AnnotationTrace(previous.Header, current), limits));
        var oldItems = oldDocument.RootElement.GetProperty("annotations").EnumerateArray().ToArray();
        var newItems = newDocument.RootElement.GetProperty("annotations").EnumerateArray().ToArray();
        var oldById = oldItems.ToDictionary(item => item.GetProperty("id").GetGuid());
        var newById = newItems.ToDictionary(item => item.GetProperty("id").GetGuid());
        int added = newById.Keys.Count(id => !oldById.ContainsKey(id));
        int removed = oldById.Keys.Count(id => !newById.ContainsKey(id));
        int changed = oldById.Keys.Count(id => newById.TryGetValue(id, out var item) && !JsonElement.DeepEquals(oldById[id], item));
        bool reordered = !oldItems.Select(item => item.GetProperty("id").GetGuid())
            .SequenceEqual(newItems.Select(item => item.GetProperty("id").GetGuid()));
        return string.Format(CultureInfo.CurrentCulture, SavedHistoryDifferenceFormat,
            oldItems.Length, newItems.Length, added, removed, changed,
            reordered ? Strings.SavedHistory_OrderChanged : Strings.SavedHistory_OrderSame);
    }
}
