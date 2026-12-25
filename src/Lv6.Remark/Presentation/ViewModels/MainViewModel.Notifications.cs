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

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using System.Globalization;

namespace Lv6.Remark.Presentation.ViewModels
{
    public partial class MainViewModel : ViewModelBase
    {
        /// <summary>全局统一的提示能力；编辑器的通知全部经由它显示。</summary>
        public IToastService Toast { get; }
        private ToastState? Notification => Toast.Current;

        /// <summary>当前提示的正文（含淡出期间）；没有提示时为空字符串。</summary>
        public string NotificationMessage => Notification?.Content.Text ?? string.Empty;

        /// <summary>当前提示的图标键；没有提示时为空字符串。</summary>
        public string NotificationIcon => Notification?.Content.Icon ?? string.Empty;

        public bool IsNotificationVisible => Notification is not null;
        public bool IsNotificationOpen => Notification?.IsOpen == true;

        public bool HasNotificationIcon => !string.IsNullOrWhiteSpace(NotificationIcon);

        public bool IsSuccessNotification => Notification?.Tone == ToastTone.Success;
        public bool IsWarningNotification => Notification?.Tone == ToastTone.Warning;
        public bool IsErrorNotification => Notification?.Tone == ToastTone.Error;

        private void OnToastChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(NotificationMessage));
            OnPropertyChanged(nameof(NotificationIcon));
            OnPropertyChanged(nameof(IsNotificationVisible));
            OnPropertyChanged(nameof(IsNotificationOpen));
            OnPropertyChanged(nameof(HasNotificationIcon));
            OnPropertyChanged(nameof(IsSuccessNotification));
            OnPropertyChanged(nameof(IsWarningNotification));
            OnPropertyChanged(nameof(IsErrorNotification));
        }

        /// <summary>
        /// 显示一条带标题的结果（保存结果、删除结果等）。结果不截断另一条正在显示或排队的结果：按先后顺序排到它们之后，
        /// 各自完整停留一次。只有正在显示的是低优先级的同类通知（“已打开图片”）时才立即顶掉它。
        /// <paramref name="stillRelevant"/> 返回 false 时丢弃这条提示。
        /// </summary>
        public void QueueToast(ToastContent content, Func<bool>? stillRelevant = null) =>
            Toast.ShowResult(content, stillRelevant);

        /// <summary>把结果排到当前提示之后（例如紧跟着显示的错误原因），不顶掉它；没有提示时立即显示。</summary>
        public void QueueToastAfterCurrent(ToastContent content) => Toast.QueueResult(content);

        /// <summary>
        /// 立即显示一条紧要的提醒（打开图片时的警告、打开失败的原因）：它比正在显示的结果更紧要，直接顶掉。
        /// 被顶掉的结果还在停留时会排回队列，提醒结束后完整地再显示一次，不会因为紧跟其后的提醒而丢失。
        /// </summary>
        public void ShowUrgentNotification(string message, string? icon = null, TimeSpan? duration = null)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            Toast.ShowUrgent(new ToastContent { Text = message, Icon = icon, Duration = duration });
        }

        public void ShowNotification(string message, string? icon = null, TimeSpan? duration = null)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            Toast.ShowNotice(new ToastContent { Text = message, Icon = icon, Duration = duration });
        }

        /// <summary>显示带标题的提示；标题、文本、图标与持续时间均由调用方指定，说明行可附完整路径。</summary>
        public void ShowToast(string? title, string message, string? icon = null, ToastTone? tone = null,
            TimeSpan? duration = null, string? detail = null)
        {
            if (string.IsNullOrWhiteSpace(message) && string.IsNullOrWhiteSpace(title))
            {
                return;
            }

            var content = new ToastContent
            {
                Title = string.IsNullOrWhiteSpace(title) ? null : title,
                Text = message ?? string.Empty,
                Icon = icon,
                Tone = tone,
                Duration = duration,
                Detail = detail
            };
            if (content.Title is null)
                Toast.ShowNotice(content);
            else
                Toast.ShowResult(content);
        }

        internal void ShowSaveFailureToast(SaveOutcome.Failed failed) =>
            Toast.ShowUrgent(FileOutcomeToasts.SaveFailed(failed.TargetPath, failed.UserMessage));

        internal async Task ReportSaveFailureAsync(SaveOutcome.Failed failed, Func<string, Task>? showDialog)
        {
            if (failed.KeepEditorFocus)
            {
                ShowSaveFailureToast(failed);
                return;
            }

            if (showDialog is null)
            {
                Toast.ShowUrgent(FileOutcomeToasts.SaveFailed(failed.TargetPath, failed.DialogMessage));
                return;
            }

            await showDialog(failed.DialogMessage);
            ShowSaveFailureToast(failed);
        }

        /// <summary>
        /// 提示一次已提交的保存（已保存／已升级为专有格式／已另存为），并让保存按钮短暂给出成功反馈。
        /// 手动保存与离开文档前的保存都经由这里，说法保持一致。
        /// </summary>
        public void ShowCommittedToast(SaveOutcome.Committed committed, SaveIntent intent = SaveIntent.BeforeSwitch)
        {
            MarkJustSaved();
            // 手动保存与切换后的保存结果一样排队：上一条结果还在显示时不截断它。
            Toast.ShowResult(FileOutcomeToasts.Committed(committed, intent));
        }

        /// <summary>
        /// 切换完成后显示已提交的保存：上一次切换的结果还在显示时排到它之后，两次结果各自完整停留一次。
        /// </summary>
        public void QueueCommittedToast(SaveOutcome.Committed committed, SaveIntent intent = SaveIntent.BeforeSwitch)
        {
            MarkJustSaved();
            QueueToast(FileOutcomeToasts.Committed(committed, intent));
        }
        /// <summary>让保存按钮短暂给出成功反馈（由宿主代为显示保存结果时使用）。</summary>
        public void MarkCommitted() => MarkJustSaved();

        private IDisposable? _savedFeedbackTimer;
        private IDisposable? _copiedFeedbackTimer;

        [ObservableProperty]
        private bool _justSaved;

        /// <summary>最近一次保存到文件的时间；切换图片后清除（编辑状态栏显示）。</summary>
        private DateTime? _lastSavedAt;
        public DateTime? LastSavedAt
        {
            get => _lastSavedAt;
            set => SetProperty(ref _lastSavedAt, value);
        }

        [ObservableProperty]
        private bool _justCopied;

        /// <summary>保存按钮的图标换成对勾一小会儿，并记下保存时间。</summary>
        private void MarkJustSaved()
        {
            _savedFeedbackTimer?.Dispose();
            JustSaved = true;
            LastSavedAt = DateTime.Now;
            _savedFeedbackTimer = DispatcherTimer.RunOnce(() => JustSaved = false, Motion.SuccessFeedbackHold);
        }

        internal void ShowCopySuccess()
        {
            _copiedFeedbackTimer?.Dispose();
            JustCopied = true;
            _copiedFeedbackTimer = DispatcherTimer.RunOnce(() => JustCopied = false, Motion.SuccessFeedbackHold);
            ShowNotification(Strings.MainViewModel_ImageCopiedToClipboard, EditorIcons.Success, Motion.SuccessFeedbackHold);
        }

        public void DismissNotification()
        {
            Toast.Dismiss();
        }

        internal void SetNotificationHoverState(bool isHovered)
        {
            Toast.SetHovered(this, isHovered);
        }

        private void ShowTaskActionNotification(string message, string icon)
        {
            ShowNotification(message, icon);
        }

        public void ShowOpenImageNotification(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            long generation = _documentGeneration;
            Toast.ShowNotice(new ToastContent
            {
                Text = BuildFilePathNotification(Strings.MainViewModel_ImageOpened, filePath),
                Icon = EditorIcons.FileOpen,
                Key = OpenImageNoticeKey
            }, stillRelevant: () => generation == _documentGeneration &&
                ImageFilePath is { } current && ImageSessionService.PathComparer.Equals(current, filePath));
        }

        /// <summary>“已打开图片”通知的类别键：连续打开时只保留最新一条。</summary>
        private const string OpenImageNoticeKey = "open-image";

        /// <summary>撤销/重做操作摘要提示的类别键：连续触发时覆盖上一条避免堆积。</summary>
        private const string HistoryFeedbackNoticeKey = "history-feedback";

        internal static readonly TimeSpan HistoryFeedbackDuration = TimeSpan.FromSeconds(1.8);

        internal void ShowHistoryFeedback(bool isRedo, string? label)
        {
            Toast.ShowNotice(new ToastContent
            {
                Text = FormatHistoryFeedback(isRedo, label),
                Icon = isRedo ? "Icon_Redo" : "Icon_Undo",
                Key = HistoryFeedbackNoticeKey,
                Duration = HistoryFeedbackDuration
            });
        }

        private static readonly System.Text.CompositeFormat HistoryRedoneFormat =
            System.Text.CompositeFormat.Parse(Strings.History_RedoneFormat);
        private static readonly System.Text.CompositeFormat HistoryUndoneFormat =
            System.Text.CompositeFormat.Parse(Strings.History_UndoneFormat);

        internal static string FormatHistoryFeedback(bool isRedo, string? label)
        {
            bool hasLabel = !string.IsNullOrWhiteSpace(label);
            if (isRedo)
            {
                return hasLabel
                    ? string.Format(CultureInfo.CurrentCulture, HistoryRedoneFormat, label)
                    : Strings.History_Redone;
            }

            return hasLabel
                ? string.Format(CultureInfo.CurrentCulture, HistoryUndoneFormat, label)
                : Strings.History_Undone;
        }

        private long _documentGeneration;

        internal void AdvanceDocumentGeneration() => _documentGeneration++;

        private static string BuildFilePathNotification(string headline, string filePath)
        {
            return $"{headline}\n{string.Format(Strings.MainViewModel_FilePathFormat, filePath)}";
        }

        private static async Task InvokeRequestedHandlersAsync(Func<Task>? handlers)
        {
            if (handlers == null)
            {
                return;
            }

            Delegate[] invocationList = handlers.GetInvocationList();

            for (int i = 0; i < invocationList.Length; i++)
            {
                Func<Task> handler = (Func<Task>)invocationList[i];
                await handler();
            }
        }

        private static async Task<string?> InvokeRequestedHandlersAsync(Func<Task<string?>>? handlers)
        {
            if (handlers == null)
            {
                return null;
            }

            string? result = null;
            Delegate[] invocationList = handlers.GetInvocationList();

            for (int i = 0; i < invocationList.Length; i++)
            {
                Func<Task<string?>> handler = (Func<Task<string?>>)invocationList[i];
                string? currentResult = await handler();

                if (!string.IsNullOrWhiteSpace(currentResult))
                {
                    result = currentResult;
                }
            }

            return result;
        }
    }
}
