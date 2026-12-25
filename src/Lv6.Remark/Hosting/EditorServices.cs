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

using Lv6.Remark.Hosting.Diagnostics;
using System.Diagnostics;

namespace Lv6.Remark.Hosting;

/// <summary>
/// 由应用宿主提供的编辑器服务入口。
/// </summary>
public static class EditorServices
{
    /// <summary>
    /// Clipboard service for copy/paste operations.
    /// Host applications should set this before using clipboard functionality.
    /// </summary>
    public static IClipboardService? Clipboard { get; set; }

    /// <summary>
    /// Optional diagnostics sink for exception/messages emitted by ImageEditor.
    /// </summary>
    public static IEditorDiagnosticsSink? Diagnostics { get; set; }

    public static void ReportInformation(string source, string message)
    {
        ReportDiagnostic(EditorDiagnosticLevel.Information, source, message, null);
    }

    public static void ReportWarning(string source, string message, Exception? exception = null)
    {
        ReportDiagnostic(EditorDiagnosticLevel.Warning, source, message, exception);
    }

    public static void ReportError(string source, string message, Exception? exception = null)
    {
        ReportDiagnostic(EditorDiagnosticLevel.Error, source, message, exception);
    }

    /// <summary>
    /// Emits a debug-level diagnostic for effect UI / preview tracing. Uses <see cref="Diagnostics"/> when set;
    /// otherwise writes to <see cref="Debug"/> so standalone runs still get console output.
    /// </summary>
    public static void ReportDebug(string source, string message)
    {
        if (Diagnostics != null)
        {
            ReportDiagnostic(EditorDiagnosticLevel.Debug, source, message, null);
            return;
        }

        Debug.WriteLine($"[ImageEditor:Debug:{source}] {message}"); // i18n-ignore: 内部调试日志前缀
    }

    public static void ReportDiagnostic(EditorDiagnosticLevel level, string source, string message, Exception? exception = null)
    {
        ReportDiagnostic(level, source, message, null, exception);
    }

    /// <summary>发送带文档操作上下文的诊断事件。</summary>
    public static void ReportDiagnostic(EditorDiagnosticLevel level, string source, string message,
        EditorOperationContext? operation, Exception? exception)
    {
        IEditorDiagnosticsSink? sink = Diagnostics;
        if (sink == null)
        {
            return;
        }

        try
        {
            if (!sink.IsEnabled(level))
                return;

            sink.Report(new EditorDiagnosticEvent(level, source, message, operation, exception));
        }
        catch
        {
            // Diagnostics must never break editor functionality.
        }
    }
}
