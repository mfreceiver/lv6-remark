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

using System.Globalization;
using System.Text;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Services
{
    /// <summary>
    /// 文件操作结果的提示内容。标题说出结果，正文是文件名，说明行是完整路径。
    /// 保存、升级为专有格式、另存为、导出、删除的提示只在这里定义一次，编辑器与浏览窗口共用。
    /// </summary>
    public static class FileOutcomeToasts
    {
        private static readonly CompositeFormat TransferReasonCountFormat = CompositeFormat.Parse(Strings.Transfer_ReasonCount);
        private static readonly CompositeFormat TransferLeftoverTempFormat = CompositeFormat.Parse(Strings.Transfer_LeftoverTemp);
        private static readonly CompositeFormat TransferSummaryFormat = CompositeFormat.Parse(Strings.Transfer_Summary);
        /// <summary>一般结果的停留时间。</summary>
        public static readonly TimeSpan StandardDuration = ToastService.DefaultDuration;

        /// <summary>需要多看一眼的结果：升级为专有格式、导出后仍有未保存的标注。</summary>
        public static readonly TimeSpan AttentionDuration = TimeSpan.FromSeconds(4);

        /// <summary>失败：用户需要读完原因。</summary>
        public static readonly TimeSpan FailureDuration = TimeSpan.FromSeconds(6);

        /// <summary>一次已提交的保存：升级为专有格式优先，其次是另存为，其余是普通的保存。</summary>
        public static ToastContent Committed(SaveOutcome.Committed committed, SaveIntent intent = SaveIntent.Save)
        {
            if (committed.Upgraded)
                return Succeeded(Strings.Toast_Upgraded, committed.FtifPath, AttentionDuration);

            return intent == SaveIntent.SaveAs ? SavedAs(committed.FtifPath) : Saved(committed.FtifPath);
        }

        public static ToastContent Saved(string path) => Succeeded(Strings.Toast_Saved, path);

        public static ToastContent SavedAs(string path) => Succeeded(Strings.Toast_SavedAs, path);

        /// <summary>导出完成；导出后文档仍有未保存的标注时改为提醒，并把说明行换成这件事。</summary>
        public static ToastContent Exported(string path, bool hasUnsavedAnnotations = false)
        {
            if (!hasUnsavedAnnotations)
                return Succeeded(Strings.Toast_Exported, path);

            return new ToastContent
            {
                Title = Strings.Toast_Exported,
                Text = FileName(path),
                Detail = Strings.Toast_ExportedUnsavedDetail,
                Icon = EditorIcons.Warning,
                Tone = ToastTone.Warning,
                Duration = AttentionDuration
            };
        }

        internal static ToastContent Transferred(TransferResult result, string directory)
        {
            var details = result.Skipped.GroupBy(reason => reason)
                .Select(group => string.Format(CultureInfo.CurrentCulture, TransferReasonCountFormat, group.Key, group.Count()))
                .Concat(result.LeftoverTemps.Select(path => string.Format(CultureInfo.CurrentCulture, TransferLeftoverTempFormat, path)));
            bool warning = result.Skipped.Count != 0 || result.LeftoverTemps.Count != 0;
            return new ToastContent
            {
                Title = string.Format(CultureInfo.CurrentCulture, TransferSummaryFormat, result.Written.Count, result.Skipped.Count),
                Text = string.Join(Environment.NewLine, details),
                Detail = directory,
                Icon = warning ? EditorIcons.Warning : EditorIcons.Success,
                Tone = warning ? ToastTone.Warning : ToastTone.Success,
                Duration = warning ? FailureDuration : StandardDuration
            };
        }

        /// <summary>删除完成：<paramref name="recycled"/> 为 true 时文件进了回收站，否则已彻底删除。</summary>
        public static ToastContent Deleted(string path, bool recycled) => new()
        {
            IsCompletion = true,
            Title = recycled ? Strings.Browser_DeleteRecycledTitle : Strings.Browser_DeletePermanentTitle,
            Text = FileName(path),
            Detail = path,
            Icon = EditorIcons.Delete,
            Tone = recycled ? ToastTone.Warning : ToastTone.Error
        };

        public static ToastContent DeleteCancelled(string path) => new()
        {
            Title = Strings.Browser_DeleteCancelledTitle,
            Text = FileName(path),
            Detail = path,
            Icon = EditorIcons.Warning,
            Tone = ToastTone.Neutral
        };

        /// <summary>导出失败：处理方式与保存失败一致，正文是目标文件名和原因。</summary>
        public static ToastContent ExportFailed(string path, string? reason) =>
            Failed(Strings.Browser_ExportFailedTitle, path, reason);

        /// <summary>删除失败：正文是文件名和原因。</summary>
        public static ToastContent DeleteFailed(string path, string? reason) =>
            Failed(Strings.Browser_DeleteFailedTitle, path, reason);

        /// <summary>
        /// 保存（含另存为、导出）失败：正文是目标文件名和原因，说明行是目标路径。
        /// 还没有目标文件时（例如正在标注、没能开始保存）正文只有原因。
        /// </summary>
        public static ToastContent SaveFailed(string? path, string? reason) =>
            string.IsNullOrEmpty(path)
                ? new ToastContent
                {
                    Title = Strings.Toast_SaveFailed,
                    Text = reason ?? string.Empty,
                    Icon = EditorIcons.Error,
                    Tone = ToastTone.Error,
                    Duration = FailureDuration
                }
                : Failed(Strings.Toast_SaveFailed, path, reason);

        private static ToastContent Succeeded(string title, string path, TimeSpan? duration = null) => new()
        {
            Title = title,
            Text = FileName(path),
            Detail = path,
            Icon = EditorIcons.Success,
            Tone = ToastTone.Success,
            Duration = duration
        };

        private static ToastContent Failed(string title, string path, string? reason) => new()
        {
            Title = title,
            Text = reason is { Length: > 0 } note ? $"{FileName(path)}\n{note}" : FileName(path),
            Detail = path,
            Icon = EditorIcons.Error,
            Tone = ToastTone.Error,
            Duration = FailureDuration
        };

        private static string FileName(string path) => Path.GetFileName(path);
    }
}
