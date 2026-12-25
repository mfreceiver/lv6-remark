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
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Services
{
    /// <summary>提示的语气，决定图标的颜色。</summary>
    public enum ToastTone
    {
        Neutral,
        Success,
        Warning,
        Error
    }

    /// <summary>一条提示的内容：标题、文本、图标、语气和持续时间，全部由调用方决定。</summary>
    public sealed record ToastContent
    {
        // 两窗共用瞬时提示队列，持久的重看入口只归操作发起窗口。
        internal bool FromBrowser { get; init; }
        internal bool IsCompletion { get; init; }
        internal Action? CopyComposite { get; init; }

        /// <summary>可选的标题行；为空时只显示文本。</summary>
        public string? Title { get; init; }

        /// <summary>正文。</summary>
        public string Text { get; init; } = string.Empty;

        /// <summary>可选的同行省略后缀：跟在 <see cref="Text"/> 后同一行显示，放不下时只在后缀里做中间省略。为空时沿用多行正文。</summary>
        public string? InlineEllipsis { get; init; }

        /// <summary>可选的说明行（小字、次要色，单行），常用于文件路径；放不下时在中间省略。为空时不显示。</summary>
        public string? Detail { get; init; }

        /// <summary>图标键（见 <see cref="EditorIcons"/>）；为空时不显示图标。</summary>
        public string? Icon { get; init; }

        /// <summary>语气；为空时按图标推断。</summary>
        public ToastTone? Tone { get; init; }

        /// <summary>停留时间；为空时使用 <see cref="ToastService.DefaultDuration"/>。</summary>
        public TimeSpan? Duration { get; init; }

        /// <summary>
        /// 可选的类别键：同类的低优先级通知只保留最新一条，后到的会取代排队中或正在显示的上一条，
        /// 例如连续打开图片时的“已打开图片”。结果提示不设键。
        /// </summary>
        public string? Key { get; init; }

        /// <summary>按图标推断语气：保存、复制等成功类图标为成功，警告图标为警告，错误图标为错误。</summary>
        public static ToastTone ToneFor(string? icon) => icon switch
        {
            EditorIcons.Success or EditorIcons.ActionSave or EditorIcons.ActionSaveAs => ToastTone.Success,
            EditorIcons.Warning => ToastTone.Warning,
            EditorIcons.Error => ToastTone.Error,
            _ => ToastTone.Neutral
        };
    }

    /// <summary>提示在某一时刻的显示状态。</summary>
    public sealed record ToastState(ToastContent Content, ToastTone Tone, bool IsOpen)
    {
        internal bool IsReplay { get; init; }
    }

    /// <summary>
    /// 全局统一的提示能力；窗口只负责把 <see cref="Current"/> 画出来。
    /// 提示共用同一个位置，同一时刻只能显示一条，所以带标题的结果在这里排队，
    /// 两个窗口共用一个服务时规则也一致：结果每一条都完整停留一次，后来的不顶掉先来的。
    /// </summary>
    public interface IToastService
    {
        /// <summary>当前提示；为空表示没有提示。</summary>
        ToastState? Current { get; }

        /// <summary><see cref="Current"/> 变化时触发。</summary>
        event EventHandler? Changed;

        /// <summary>立即显示并取代当前提示。普通通知用 <see cref="ShowNotice"/> 排队，结果用 <see cref="ShowResult"/>。</summary>
        void Show(ToastContent content);

        /// <summary>
        /// 显示一条带标题的结果（已保存、已移到回收站……）。结果不截断另一条正在显示或排队的结果：
        /// 按先后顺序排到它们之后，各自完整停留一次。只有正在显示的是低优先级的同类通知（“已打开图片”）时才立即顶掉它。
        /// <paramref name="stillRelevant"/> 在真正显示之前判断，返回 false 时丢弃这条提示。
        /// </summary>
        void ShowResult(ToastContent content, Func<bool>? stillRelevant = null);

        /// <summary>把结果排到当前提示之后（例如紧跟着显示的错误原因），不顶掉它；没有提示时立即显示。</summary>
        void QueueResult(ToastContent content);

        /// <summary>
        /// 低优先级通知排在当前提示和待显示的结果之后。
        /// 有类别键时，同键的待显示通知被它取代，正在显示的同键通知直接换成它。
        /// <paramref name="stillRelevant"/> 在真正显示之前判断（例如文档已经换掉时不再提示上一张）。
        /// </summary>
        void ShowNotice(ToastContent content, Func<bool>? stillRelevant = null);

        /// <summary>
        /// 立即显示一条紧要的提醒（打开图片时的警告、打开失败的原因）：它比正在显示的结果更紧要，直接顶掉。
        /// 被顶掉的结果还在停留时会排回队列，提醒结束后完整地再显示一次。
        /// </summary>
        void ShowUrgent(ToastContent content);

        /// <summary>立即撤下当前提示；队列里还有提示时接着显示下一条。</summary>
        void Dismiss();

        /// <summary>
        /// 指针悬停在提示上时暂停消失计时。宿主以自身作为键登记：多个窗口共用同一个服务时，
        /// 一个窗口移开指针不会清掉另一个窗口的悬停。
        /// </summary>
        void SetHovered(object host, bool isHovered);
    }

    /// <summary>
    /// 提示的计时、排队与状态机：显示 → 停留指定时长（悬停时暂停）→ 淡出 → 撤下 → 接着显示排队中的下一条。
    /// 状态只在界面线程上更新；在界面线程上调用时立即可见。
    /// </summary>
    public sealed class ToastService : IToastService
    {
        public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(2.4);
        private static readonly TimeSpan HoverPollInterval = TimeSpan.FromMilliseconds(50);

        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private int _version;
        private bool _isHovered;
        private ToastState? _current;
        private QueuedToast? _currentItem;
        private readonly HashSet<object> _hoveredHosts = [];
        private readonly object _hoverGate = new();
        private readonly Lock _timerGate = new();
        private CancellationTokenSource? _timerCts;
        private int _timerVersion;

        public ToastService() : this(static (duration, ct) => Task.Delay(duration, ct))
        {
        }

        internal ToastService(Func<TimeSpan, CancellationToken, Task> delay)
        {
            _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        }

        public ToastState? Current => _current;

        public event EventHandler? Changed;

        public void Show(ToastContent content)
        {
            ArgumentNullException.ThrowIfNull(content);
            Start(new QueuedToast(content, null));
        }

        private void Start(QueuedToast item)
        {
            TimeSpan duration = item.Content.Duration ?? DefaultDuration;
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            // 悬停状态由宿主按指针的实际位置维护：指针停在同一条提示上直接换内容时，新提示仍然处于悬停。
            int version = Interlocked.Increment(ref _version);
            var timer = new CancellationTokenSource();
            RegisterTimer(timer, version);
            _ = RunAsync(item, duration, version, timer);
        }

        // 排队规则：
        //  · 带标题的结果（已保存、已移到回收站……）每一条都要完整停留一次，按先后顺序显示，后来的不顶掉先来的；
        //  · 不带标题的通知是低优先级反馈，排在结果之后；
        //  · 带类别键的通知（已打开图片）只保留最新一条。
        // 队列只在界面线程上读写。
        private sealed record QueuedToast(ToastContent Content, Func<bool>? StillRelevant, bool IsReplay = false)
        {
            public bool IsRelevant() => StillRelevant?.Invoke() ?? true;
        }

        private readonly Queue<QueuedToast> _queue = new();

        public void ShowResult(ToastContent content, Func<bool>? stillRelevant = null)
        {
            ArgumentNullException.ThrowIfNull(content);
            RunOnInterfaceThread(() =>
            {
                var item = new QueuedToast(content, stillRelevant);
                if (!item.IsRelevant())
                {
                    return;
                }

                if (_current is { Content.Key: not null })
                {
                    if (!_queue.Any(queued => queued.Content.Title is not null))
                    {
                        Start(item);
                        return;
                    }

                    // 前面还有结果在排队：先撤下这条通知，让最早的那条结果上来，本条排在它们之后。
                    Retire();
                }

                EnqueueResult(item);
            });
        }

        public void QueueResult(ToastContent content)
        {
            ArgumentNullException.ThrowIfNull(content);
            RunOnInterfaceThread(() => EnqueueResult(new QueuedToast(content, null)));
        }

        public void ShowNotice(ToastContent content, Func<bool>? stillRelevant = null)
        {
            ArgumentNullException.ThrowIfNull(content);
            RunOnInterfaceThread(() =>
            {
                var item = new QueuedToast(content, stillRelevant);
                if (content.Key is { } key)
                {
                    bool replacesCurrent = _current?.Content.Key == key;
                    if (replacesCurrent && !item.IsRelevant())
                        return;

                    ReplaceQueue(_queue.Where(queued => queued.Content.Key != key));
                    if (replacesCurrent)
                    {
                        Start(item);
                        return;
                    }
                }

                _queue.Enqueue(item);
                FlushQueue();
            });
        }

        public void ShowUrgent(ToastContent content)
        {
            ArgumentNullException.ThrowIfNull(content);
            RunOnInterfaceThread(() =>
            {
                if (_current is { Content.Title: not null, IsOpen: true } && _currentItem is { } result)
                {
                    // 它比队列里的结果都发生得更早，排回队首，提醒结束后先重放它。
                    EnqueueResult(result with { IsReplay = true }, first: true);
                }

                Show(content);
            });
        }

        /// <summary>把一条结果排进队列：排在已排队的结果之后、不带标题的通知之前。<paramref name="first"/> 为 true 时排到最前。</summary>
        private void EnqueueResult(QueuedToast item, bool first = false)
        {
            var kept = _queue.ToList();
            int index = 0;
            while (!first && index < kept.Count && kept[index].Content.Title is not null)
            {
                index++;
            }

            kept.Insert(index, item);
            ReplaceQueue(kept);
            FlushQueue();
        }

        /// <summary>当前没有提示时显示队列里的下一条：跳过已经无关的，显示第一条仍然相关的。</summary>
        private void FlushQueue()
        {
            while (_current is null && _queue.Count > 0)
            {
                QueuedToast next = _queue.Dequeue();
                if (next.IsRelevant())
                {
                    Start(next);
                    return;
                }
            }
        }

        private void ReplaceQueue(IEnumerable<QueuedToast> items)
        {
            // 先取出快照再清空：调用方传入的可能是对 _queue 本身的惰性筛选，清空后再枚举就什么都不剩了。
            QueuedToast[] kept = items.ToArray();
            _queue.Clear();
            foreach (QueuedToast item in kept)
            {
                _queue.Enqueue(item);
            }
        }

        /// <summary>在界面线程上立即执行（已在界面线程时同步生效）。</summary>
        private static void RunOnInterfaceThread(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
                return;
            }

            _ = Dispatcher.UIThread.InvokeAsync(action);
        }

        public void Dismiss()
        {
            // 撤下也要带版本检查：从别的线程调用时这个动作会排队，等它执行时界面线程可能已经显示了新的提示。
            int version = Interlocked.Increment(ref _version);
            CancelCurrentTimer(version);
            _ = RunOnInterfaceThreadAsync(() =>
            {
                if (version == Volatile.Read(ref _version))
                {
                    Set(null);
                }
            });
        }

        /// <summary>界面线程上立即撤下当前提示（不带版本检查），队列里还有提示时接着显示下一条。</summary>
        private void Retire()
        {
            int version = Interlocked.Increment(ref _version);
            CancelCurrentTimer(version);
            Set(null);
        }

        public void SetHovered(object host, bool isHovered)
        {
            ArgumentNullException.ThrowIfNull(host);
            // 集合与标志在同一个临界区里更新：否则并发的两个宿主会按各自锁内算出的计数互相覆盖。
            lock (_hoverGate)
            {
                if (isHovered)
                {
                    _hoveredHosts.Add(host);
                }
                else
                {
                    _hoveredHosts.Remove(host);
                }

                Volatile.Write(ref _isHovered, _hoveredHosts.Count > 0);
            }
        }

        private async Task RunAsync(QueuedToast item, TimeSpan duration, int version, CancellationTokenSource timer)
        {
            ToastContent content = item.Content;
            var state = new ToastState(content, content.Tone ?? ToastContent.ToneFor(content.Icon), IsOpen: true) { IsReplay = item.IsReplay };
            bool IsCurrent() => version == Volatile.Read(ref _version) && !timer.IsCancellationRequested;
            try
            {
                await RunOnInterfaceThreadAsync(() =>
                {
                    if (IsCurrent())
                    {
                        _currentItem = item;
                        Set(state);
                    }
                });
                if (!IsCurrent())
                {
                    return;
                }

                await WaitDelayAsync(duration, timer.Token);
                while (IsCurrent() && Volatile.Read(ref _isHovered))
                {
                    await WaitDelayAsync(HoverPollInterval, timer.Token);
                }
                if (!IsCurrent())
                {
                    return;
                }

                await RunOnInterfaceThreadAsync(() =>
                {
                    if (IsCurrent())
                    {
                        Set(state with { IsOpen = false });
                    }
                });
                TimeSpan fade = Motion.Duration(Motion.ToastFade);
                if (fade > TimeSpan.Zero)
                {
                    await WaitDelayAsync(fade, timer.Token);
                }
                if (!IsCurrent())
                {
                    return;
                }

                // 提示消失后宿主会收到状态变化并把悬停状态清掉。
                await RunOnInterfaceThreadAsync(() =>
                {
                    if (IsCurrent())
                    {
                        Set(null);
                    }
                });
            }
            finally
            {
                ClearTimer(timer);
                timer.Dispose();
            }
        }

        private void RegisterTimer(CancellationTokenSource timer, int version)
        {
            lock (_timerGate)
            {
                // 代次隔离：只允许比当前计时器代次更新的提示接管计时所有权，避免乱序覆盖或取消最新计时。
                if (version != Volatile.Read(ref _version) || unchecked(version - _timerVersion) <= 0)
                {
                    timer.Cancel();
                    return;
                }

                _timerCts?.Cancel();
                _timerCts = timer;
                _timerVersion = version;
            }
        }

        private void CancelCurrentTimer(int version)
        {
            lock (_timerGate)
            {
                // 较早的跨线程撤销拿到锁时若已有更新版本登记了计时，跳过取消，不伤及最新提示的计时。
                if (unchecked(version - _timerVersion) <= 0)
                {
                    return;
                }

                _timerCts?.Cancel();
                _timerCts = null;
                _timerVersion = version;
            }
        }

        private void ClearTimer(CancellationTokenSource timer)
        {
            lock (_timerGate)
            {
                if (ReferenceEquals(_timerCts, timer))
                {
                    _timerCts = null;
                }
            }
        }

        private async Task WaitDelayAsync(TimeSpan duration, CancellationToken ct)
        {
            try
            {
                await _delay(duration, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        /// <summary>已在界面线程上时直接执行，调用返回时状态即已更新；否则排到界面线程。</summary>
        private static Task RunOnInterfaceThreadAsync(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            return Dispatcher.UIThread.InvokeAsync(action).GetTask();
        }

        private void Set(ToastState? state)
        {
            if (state is null)
                _currentItem = null;

            _current = state;
            Changed?.Invoke(this, EventArgs.Empty);
            // 一条提示结束（或被撤下）后接着显示排队中的下一条。
            if (state is null)
            {
                FlushQueue();
            }
        }
    }
}
