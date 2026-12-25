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

using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.Hosting.Diagnostics;

/// <summary>编辑器诊断级别。</summary>
public enum EditorDiagnosticLevel
{
    /// <summary>关键操作及状态变化。</summary>
    Information,
    /// <summary>允许操作继续的异常情况。</summary>
    Warning,
    /// <summary>操作失败或不可恢复的错误。</summary>
    Error,
    /// <summary>
    /// 用于详细排查的调试信息。
    /// </summary>
    Debug
}

/// <summary>
/// 编辑器和宿主发送的不可变诊断事件。
/// </summary>
public sealed class EditorDiagnosticEvent
{
    public EditorDiagnosticEvent(EditorDiagnosticLevel level, string source, string message, Exception? exception = null)
        : this(level, source, message, null, exception)
    {
    }

    /// <summary>创建带操作上下文的事件。</summary>
    public EditorDiagnosticEvent(EditorDiagnosticLevel level, string source, string message,
        EditorOperationContext? operation, Exception? exception)
    {
        Level = level;
        Source = source;
        Message = message;
        Operation = operation;
        ExceptionType = exception?.GetType().FullName;
        ExceptionMessage = exception?.Message;
        ExceptionText = exception?.ToString();
        ExceptionStackTrace = exception?.StackTrace;
        InnerException = exception?.InnerException;
        TimestampUtc = DateTimeOffset.UtcNow;
    }

    public EditorDiagnosticLevel Level { get; }
    public string Source { get; }
    public string Message { get; }
    public EditorOperationContext? Operation { get; }
    public string? ExceptionType { get; }
    internal string? ExceptionMessage { get; }
    public string? ExceptionText { get; }
    internal string? ExceptionStackTrace { get; }
    internal Exception? InnerException { get; }
    public DateTimeOffset TimestampUtc { get; }
}

/// <summary>可按操作标识关联用户提示的文档诊断信息。</summary>
public sealed record EditorOperationContext(
    string OperationId, string? Result = null, string? DocumentPath = null,
    string? TargetPath = null, string? FailureStage = null)
{
    internal CaptureDiagnosticContext? Capture { get; init; }
}

internal sealed record CaptureDiagnosticContext(string Phase, int? AnnotationCount = null,
    IReadOnlyDictionary<string, int>? AnnotationTypes = null, int? VisualCount = null,
    CaptureAnnotationDiagnostic? FirstSuspect = null);

internal sealed record CaptureAnnotationDiagnostic(int Position, Guid Id, string Type, float? Width, float? Height);

/// <summary>
/// 宿主提供的诊断接收端。
/// </summary>
public interface IEditorDiagnosticsSink
{
    /// <summary>判断是否需要构造指定级别的诊断记录。</summary>
    bool IsEnabled(EditorDiagnosticLevel level) => true;

    /// <summary>接收已创建的诊断事件。</summary>
    void Report(EditorDiagnosticEvent diagnosticEvent);
}

/// <summary>将诊断事件转发给委托。</summary>
public sealed class DelegateEditorDiagnosticsSink : IEditorDiagnosticsSink
{
    private readonly Action<EditorDiagnosticEvent> _handler;

    public DelegateEditorDiagnosticsSink(Action<EditorDiagnosticEvent> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public void Report(EditorDiagnosticEvent diagnosticEvent)
    {
        _handler(diagnosticEvent);
    }
}

/// <summary>通过宿主的诊断接收端发送按需构造的编辑和浏览事件。</summary>
public static class EditorDiagnostics
{
    /// <summary>仅在接收端启用此级别时生成消息和操作上下文。</summary>
    public static void Report(EditorDiagnosticLevel level, string source, Func<string> message,
        Func<EditorOperationContext>? operation = null, Exception? exception = null)
    {
        try
        {
            if (EditorServices.Diagnostics is { } sink && sink.IsEnabled(level))
                sink.Report(new EditorDiagnosticEvent(level, source, message(), operation?.Invoke(), exception));
        }
        catch
        {
            // 诊断失败不能中断文档操作。
        }
    }

    // 订阅既有文档修订和模型事件，编辑控件仍使用原有操作入口。
    internal static void ObserveEditorActions(EditorView workspace, MainViewModel model, ImageSessionService session)
    {
        Guid? documentId = null;
        long currentRevision = 0;
        long latestRevision = 0;
        int annotationCount = 0;

        session.Changed += () =>
        {
            if (session.Active?.Id == documentId)
                return;

            documentId = session.Active?.Id;
            currentRevision = latestRevision = session.Active?.Revision ?? 0;
            annotationCount = workspace.EditorCore.Annotations.Count;
        };

        workspace.DocumentRevisionChanged += revision =>
        {
            if (session.Active is null || revision == currentRevision)
                return;

            int currentCount = workspace.EditorCore.Annotations.Count;
            string action = revision < currentRevision ? "undo"
                : revision <= latestRevision ? "redo"
                : currentCount > annotationCount ? "add"
                : currentCount < annotationCount ? "remove" : "edit";

            currentRevision = revision;
            latestRevision = Math.Max(latestRevision, revision);
            annotationCount = currentCount;
            Report(EditorDiagnosticLevel.Debug, nameof(EditorView),
                () => string.Format(action switch
                {
                    "undo" => Strings.Diagnostics_EditorUndo,
                    "redo" => Strings.Diagnostics_EditorRedo,
                    "add" => Strings.Diagnostics_EditorAdd,
                    "remove" => Strings.Diagnostics_EditorRemove,
                    _ => Strings.Diagnostics_EditorEdit
                }, revision, currentCount),
                () => new EditorOperationContext(Guid.NewGuid().ToString("N"), action, session.Active?.Path));
        };

        model.PropertyChanged += (_, e) =>
        {
            if (session.Active is null)
                return;

            if (e.PropertyName == nameof(MainViewModel.ActiveTool))
                Report(EditorDiagnosticLevel.Debug, nameof(EditorView),
                    () => string.Format(Strings.Diagnostics_EditorTool, model.ActiveToolName),
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "tool", session.Active?.Path));
            else if (e.PropertyName == nameof(MainViewModel.SelectedAnnotation))
                Report(EditorDiagnosticLevel.Debug, nameof(EditorView),
                    () => model.SelectedAnnotation is { } annotation
                        ? string.Format(Strings.Diagnostics_EditorSelected, annotation.Id)
                        : Strings.Diagnostics_EditorSelectionCleared,
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "selection", session.Active?.Path));
            else if (e.PropertyName == nameof(MainViewModel.SelectedAnnotationCount) && model.SelectedAnnotationCount > 1)
                Report(EditorDiagnosticLevel.Debug, nameof(EditorView),
                    () => string.Format(Strings.Diagnostics_EditorGroupSelected, model.SelectedAnnotationCount),
                    () => new EditorOperationContext(Guid.NewGuid().ToString("N"), "selection", session.Active?.Path));
        };
    }

}
