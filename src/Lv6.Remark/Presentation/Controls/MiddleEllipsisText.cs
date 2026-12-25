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

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Lv6.Remark.Presentation.Controls
{
    /// <summary>
    /// 单行文本，放不下时在中间省略而保留开头和结尾，适合显示路径。
    /// 排版按完整文本的字体度量进行，只在排版结果超过可用宽度时换成“开头…结尾”；
    /// 悬停提示始终是完整文本。
    /// </summary>
    public sealed class MiddleEllipsisText : Control
    {
        private const string Ellipsis = "…";

        public static readonly StyledProperty<string?> TextProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, string?>(nameof(Text));

        public static readonly StyledProperty<FontFamily> FontFamilyProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, FontFamily>(nameof(FontFamily), FontFamily.Default);

        public static readonly StyledProperty<double> FontSizeProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, double>(nameof(FontSize), 12);

        public static readonly StyledProperty<FontStyle> FontStyleProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, FontStyle>(nameof(FontStyle), FontStyle.Normal);

        public static readonly StyledProperty<FontWeight> FontWeightProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, FontWeight>(nameof(FontWeight), FontWeight.Normal);

        public static readonly StyledProperty<IBrush?> ForegroundProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, IBrush?>(nameof(Foreground));

        /// <summary>行高；0 表示取文本自身的自然高度。</summary>
        public static readonly StyledProperty<double> LineHeightProperty =
            AvaloniaProperty.Register<MiddleEllipsisText, double>(nameof(LineHeight));

        private string? _source;
        private double _availableWidth = double.PositiveInfinity;
        private string _fitted = string.Empty;
        private TextLayout? _layout;

        public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
        public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
        public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
        public FontStyle FontStyle { get => GetValue(FontStyleProperty); set => SetValue(FontStyleProperty, value); }
        public FontWeight FontWeight { get => GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
        public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
        public double LineHeight { get => GetValue(LineHeightProperty); set => SetValue(LineHeightProperty, value); }

        /// <summary>实际参与排版的文本：放得下时是原文，否则是“开头…结尾”；没有文本时为空串。</summary>
        internal string FittedText => _fitted;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == TextProperty)
                ToolTip.SetTip(this, change.GetNewValue<string?>());

            if (change.Property == TextProperty || change.Property == FontFamilyProperty || change.Property == FontSizeProperty ||
                change.Property == FontStyleProperty || change.Property == FontWeightProperty || change.Property == ForegroundProperty ||
                change.Property == LineHeightProperty)
            {
                _source = null;
                InvalidateMeasure();
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (string.IsNullOrEmpty(Text))
            {
                ReleaseLayout();
                return default;
            }

            double available = double.IsInfinity(availableSize.Width) ? double.MaxValue : Math.Max(0, availableSize.Width);
            UpdateLayout(available);
            return new Size(Math.Min(_layout!.Width, available), _layout.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // 星号列等场景会在排列阶段给出与测量阶段不同的宽度，这里按最终宽度重新裁剪。
            if (!string.IsNullOrEmpty(Text))
            {
                UpdateLayout(finalSize.Width);
                return new Size(Math.Min(_layout!.Width, finalSize.Width), Math.Min(_layout.Height, finalSize.Height));
            }

            ReleaseLayout();
            return new Size(0, 0);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            ReleaseLayout();
        }

        /// <summary>丢掉排版结果；下次测量时按当前文本与宽度重新排版。</summary>
        private void ReleaseLayout()
        {
            _layout?.Dispose();
            _layout = null;
            _source = null;
            _fitted = string.Empty;
        }

        public override void Render(DrawingContext context)
        {
            if (_layout is null)
                return;

            // 行高大于文本自身高度时，把文本在行框内垂直居中。
            double top = Math.Max(0, (Bounds.Height - _layout.Height) / 2);
            _layout.Draw(context, new Point(0, top));
        }

        private void UpdateLayout(double available)
        {
            string text = Text ?? string.Empty;
            if (ReferenceEquals(text, _source) && Math.Abs(available - _availableWidth) <= 0.01)
                return;

            _source = text;
            _availableWidth = available;
            _fitted = Fit(text, available);
            _layout?.Dispose();
            _layout = Create(_fitted);
        }

        /// <summary>返回不超过 <paramref name="available"/> 宽度的“开头…结尾”；放得下时返回原文。</summary>
        private string Fit(string text, double available)
        {
            double full = Measure(text);
            if (full <= available)
                return text;
            if (text.Length < 2)
                return Ellipsis;

            // 二分最多能保留的字符数：保留得越多越宽。
            int best = 0;
            int low = 1;
            int high = Math.Max(0, text.Length - 1);
            while (low <= high)
            {
                int keep = low + (high - low) / 2;
                string candidate = Head(text, keep) + Ellipsis + Tail(text, keep);
                if (Measure(candidate) <= available)
                {
                    best = keep;
                    low = keep + 1;
                }
                else
                {
                    high = keep - 1;
                }
            }

            return best == 0 ? Ellipsis : Head(text, best) + Ellipsis + Tail(text, best);
        }

        private double Measure(string text)
        {
            using TextLayout layout = Create(text);
            return layout.Width;
        }

        private TextLayout Create(string text)
        {
            var typeface = new Typeface(FontFamily, FontStyle, FontWeight);
            return new TextLayout(text, typeface, FontSize, Foreground, lineHeight: LineHeight > 0 ? LineHeight : double.NaN);
        }

        // 开头保留约 45%，结尾约 55%：路径里更有区分度的部分在末尾。
        // 边界不切开代理对。
        private static string Head(string text, int keep)
        {
            int length = Math.Clamp(keep * 45 / 100, 1, text.Length - 1);
            while (length > 0 && char.IsLowSurrogate(text[length]))
                length--;
            return text[..length];
        }

        private static string Tail(string text, int keep)
        {
            int length = Math.Clamp(keep - keep * 45 / 100, 1, text.Length - 1);
            int start = text.Length - length;
            while (start < text.Length && char.IsLowSurrogate(text[start]))
                start++;
            return text[start..];
        }
    }
}
#endregion License Information (GPL v3)
