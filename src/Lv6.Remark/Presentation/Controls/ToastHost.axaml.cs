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

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.VisualTree;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Theming;
using Lv6.Remark.Presentation.Views;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>
    /// 把 <see cref="IToastService"/> 的当前提示画在窗口底部居中的位置。
    /// 悬停时提示不消失，点击即撤下；每个窗口各放一个宿主，它们共用同一个服务。
    /// 提示撤下后，同位置留下「最近一次失败」入口，点开可用已有的面向用户文案重看。
    /// </summary>
    public partial class ToastHost : UserControl
    {
        private static readonly System.Text.CompositeFormat LastErrorEntryFormat = System.Text.CompositeFormat.Parse(Strings.Toast_LastErrorEntry);

        public static readonly StyledProperty<IToastService?> ServiceProperty =
            AvaloniaProperty.Register<ToastHost, IToastService?>(nameof(Service));

        public static readonly StyledProperty<double> MaxSurfaceWidthProperty =
            AvaloniaProperty.Register<ToastHost, double>(nameof(MaxSurfaceWidth), double.PositiveInfinity);

        private IToastService? _subscribed;
        private Control? _parent;
        private DockPanel? _inlineRow;
        private TextBlock? _inlinePrefix;
        private MiddleEllipsisText? _inlineEllipsisText;
        internal bool IsBrowserHost { get; set; }
        private ToastContent? _lastError;
        private ToastContent? _seenToast;
        private Control? _focusBeforeEntry;

        public ToastHost()
        {
            InitializeComponent();
            LastErrorIcon.Data = EditorIcons.GetGeometry(EditorIcons.Error);
            // 隧道阶段先于按钮拿到焦点：按下时的焦点就是用户点开详情前所在的位置，关闭详情后归还给它。
            LastErrorEntry.AddHandler(PointerPressedEvent, OnLastErrorEntryPointerPressed, RoutingStrategies.Tunnel);
        }

        /// <summary>提示服务；为空时宿主不显示任何内容。</summary>
        public IToastService? Service
        {
            get => GetValue(ServiceProperty);
            set => SetValue(ServiceProperty, value);
        }

        /// <summary>气泡最大宽度上限；默认不额外设限，由宿主父容器决定。</summary>
        public double MaxSurfaceWidth
        {
            get => GetValue(MaxSurfaceWidthProperty);
            set => SetValue(MaxSurfaceWidthProperty, value);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == ServiceProperty)
            {
                Attach(change.GetNewValue<IToastService?>());
            }
            else if (change.Property == MaxSurfaceWidthProperty)
            {
                UpdateMaxWidth();
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            TrackParent(Parent as Control);
            Attach(Service);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            // 关窗即清理：可重看的失败不跨窗口会话保留，避免在新窗口里重看旧失败或被重复播报。
            _lastError = null;
            _seenToast = null;
            _focusBeforeEntry = null;
            LastErrorEntry.IsVisible = false;
            Attach(null);
            TrackParent(null);
            base.OnDetachedFromVisualTree(e);
        }

        private void Attach(IToastService? service)
        {
            if (ReferenceEquals(service, _subscribed))
            {
                return;
            }

            // 先对旧服务解除订阅并撤掉本宿主的悬停登记，再订阅新服务。
            if (_subscribed is { } previous)
            {
                previous.Changed -= OnToastChanged;
                previous.SetHovered(this, false);
            }

            // 只在进入可视化树后订阅，离开时解除；解除时不再保持悬停，提示才能按时消失。
            IToastService? next = this.IsAttachedToVisualTree() ? service : null;
            _lastError = null;
            _seenToast = next?.Current?.Content;
            _subscribed = next;
            if (next is not null)
            {
                next.Changed += OnToastChanged;
            }

            Refresh();
        }

        private void OnToastChanged(object? sender, EventArgs e) => Refresh();

        private void Refresh()
        {
            ToastState? state = _subscribed?.Current;

            // 每条提示只登记一次：失败留作可重看的最近一次失败，成功等其它提示不覆盖它。
            if (!ReferenceEquals(state?.Content, _seenToast))
            {
                _seenToast = state?.Content;
                if (state is { Tone: ToastTone.Error, IsReplay: false, Content.IsCompletion: false } && state.Content.FromBrowser == IsBrowserHost)
                    _lastError = state.Content;
            }

            Surface.IsVisible = state is not null;
            UpdateLastErrorEntry();
            if (state is null)
            {
                // 提示隐藏后指针不会再发出离开事件，这里直接清掉本宿主的悬停状态。
                _subscribed?.SetHovered(this, false);
                return;
            }

            {
                ToastContent content = state.Content;
                Surface.Classes.Set("open", state.IsOpen);
                Surface.Classes.Set("success", state.Tone == ToastTone.Success);
                Surface.Classes.Set("warning", state.Tone == ToastTone.Warning);
                Surface.Classes.Set("danger", state.Tone == ToastTone.Error);
                CopyCompositeAction.IsVisible = !IsBrowserHost && content.CopyComposite is not null;
                CopyCompositeAction.Content = Strings.Output_CopyImage;
                TitleText.Text = content.Title;
                TitleText.IsVisible = !string.IsNullOrWhiteSpace(content.Title);
                bool hasInline = !string.IsNullOrEmpty(content.InlineEllipsis);
                MessageText.Text = hasInline ? string.Empty : content.Text;
                MessageText.IsVisible = !hasInline;
                UpdateInlineRow(hasInline ? content.Text : null, hasInline ? content.InlineEllipsis : null);
                DetailText.Text = content.Detail;
                DetailText.IsVisible = !string.IsNullOrWhiteSpace(content.Detail);
                bool hasIcon = !string.IsNullOrWhiteSpace(content.Icon);
                Icon.IsVisible = hasIcon;
                Icon.Data = EditorIcons.GetGeometry(content.Icon);
            }

            // 指针停在这条提示上时直接换了内容：没有新的进入事件，按指针的实际位置重新告诉服务。
            _subscribed?.SetHovered(this, Surface.IsPointerOver);
        }

        private void UpdateInlineRow(string? prefix, string? ellipsisText)
        {
            if (string.IsNullOrEmpty(ellipsisText))
            {
                if (_inlineRow is not null)
                {
                    TextStack.Children.Remove(_inlineRow);
                }

                return;
            }

            if (_inlineRow is null)
            {
                _inlinePrefix = new TextBlock
                {
                    Name = "InlinePrefix",
                    VerticalAlignment = VerticalAlignment.Center
                };
                _inlinePrefix.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));

                _inlineEllipsisText = new MiddleEllipsisText
                {
                    Name = "InlineEllipsisText",
                    VerticalAlignment = VerticalAlignment.Center
                };
                _inlineEllipsisText.Classes.Add("body");
                DockPanel.SetDock(_inlinePrefix, Dock.Left);

                // 同 ContentDock：不用带定义的 Grid，理由见 ToastHost.axaml。
                _inlineRow = new DockPanel
                {
                    Name = "InlineRow"
                };
                _inlineRow.Children.Add(_inlinePrefix);
                _inlineRow.Children.Add(_inlineEllipsisText);
            }

            _inlinePrefix!.Text = prefix ?? string.Empty;
            _inlineEllipsisText!.Text = ellipsisText;

            if (!TextStack.Children.Contains(_inlineRow))
            {
                int insertIndex = TextStack.Children.IndexOf(DetailText);
                TextStack.Children.Insert(insertIndex >= 0 ? insertIndex : TextStack.Children.Count, _inlineRow);
            }
        }

        private void TrackParent(Control? parent)
        {
            if (ReferenceEquals(parent, _parent))
            {
                return;
            }

            if (_parent is not null)
            {
                _parent.PropertyChanged -= OnParentPropertyChanged;
            }

            _parent = parent;
            if (_parent is not null)
            {
                _parent.PropertyChanged += OnParentPropertyChanged;
                UpdateMaxWidth();
            }
        }

        private void OnParentPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.BoundsProperty)
            {
                UpdateMaxWidth();
            }
        }

        /// <summary>提示最宽与所在的层一样宽（扣掉自身外边距），并受 <see cref="MaxSurfaceWidth"/> 约束。</summary>
        private void UpdateMaxWidth()
        {
            double width = _parent?.Bounds.Width ?? 0;
            double available = width > 0 ? Math.Max(0, width - Margin.Left - Margin.Right) : double.PositiveInfinity;
            double cap = MaxSurfaceWidth > 0 ? MaxSurfaceWidth : double.PositiveInfinity;
            MaxWidth = Math.Min(available, cap);
        }

        private void OnPointerEntered(object? sender, PointerEventArgs e) => _subscribed?.SetHovered(this, true);

        private void OnPointerExited(object? sender, PointerEventArgs e) => _subscribed?.SetHovered(this, false);

        private void OnCopyComposite(object? sender, RoutedEventArgs e)
        {
            var copy = _seenToast?.CopyComposite;
            _subscribed?.Dismiss();
            copy?.Invoke();
        }

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            _subscribed?.Dismiss();
            e.Handled = true;
        }

        /// <summary>错误重看入口只在提示撤下后出现（提示显示期间让位）；没有可重看的失败或尚未订阅服务时收起。</summary>
        internal void RememberBrowserError(string message)
        {
            _lastError = new ToastContent { Text = message, FromBrowser = true, Tone = ToastTone.Error };
            UpdateLastErrorEntry();
        }

        private void UpdateLastErrorEntry()
        {
            if (_lastError is not { } error || Surface.IsVisible || _subscribed is null)
            {
                LastErrorEntry.IsVisible = false;
                return;
            }

            LastErrorEntry.IsVisible = true;
            string label = LastErrorLabel(error);
            LastErrorText.Text = label;
            ToolTip.SetTip(LastErrorEntry, Describe(error));
            AutomationProperties.SetName(LastErrorEntry, label);
        }

        private static string LastErrorLabel(ToastContent error)
        {
            string headline = !string.IsNullOrWhiteSpace(error.Title)
                ? error.Title!
                : error.Text is { Length: > 0 } text ? FirstLine(text) : "";
            return headline.Length > 0 ? string.Format(System.Globalization.CultureInfo.CurrentCulture, LastErrorEntryFormat, headline) : Strings.Toast_LastErrorTitle;
        }

        private static string FirstLine(string text)
        {
            int lineBreak = text.IndexOf('\n');
            return (lineBreak >= 0 ? text[..lineBreak] : text).TrimEnd('\r');
        }

        /// <summary>只用已有的面向用户文案重看：正文（含同行省略的后缀）与说明行，不附带诊断信息。</summary>
        private static string Describe(ToastContent error)
        {
            var lines = new List<string>();
            string text = string.Concat(error.Text, error.InlineEllipsis);
            if (!string.IsNullOrWhiteSpace(text))
                lines.Add(text);
            if (!string.IsNullOrWhiteSpace(error.Detail))
                lines.Add(error.Detail);
            return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : Strings.Toast_LastErrorTitle;
        }

        private void OnLastErrorEntryPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            // 入口自己已持焦点时没有别的位置可归还，关闭详情后仍留在入口上。
            _focusBeforeEntry = LastErrorEntry.IsFocused
                ? null
                : TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        }

        private void OnLastErrorEntryClick(object? sender, RoutedEventArgs e) => _ = ShowLastErrorAsync();

        private async Task ShowLastErrorAsync()
        {
            if (_lastError is not { } error || TopLevel.GetTopLevel(this) is not Window owner)
                return;

            // 模态框关闭后焦点不会自己回来：还给打开详情前的位置；那个位置已不在时留在入口上。
            Control? previous = _focusBeforeEntry ?? LastErrorEntry;
            _focusBeforeEntry = null;
            string title = !string.IsNullOrWhiteSpace(error.Title) ? error.Title! : Strings.Toast_LastErrorTitle;
            await SaveChoiceDialog<bool>.ShowAsync(owner, title, Describe(error),
                [(Strings.Browser_Confirm, true)], true, CancellationToken.None, DialogTone.Danger);

            Control? target = previous.IsEffectivelyVisible
                ? previous
                : LastErrorEntry.IsEffectivelyVisible ? LastErrorEntry : null;
            target?.Focus();
        }
    }
}
