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
using Avalonia.Controls;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Views;

/// <summary>「第三方库与上游」明细弹窗（设置面板关于分组）。</summary>
internal sealed class ThirdPartyDialog : DialogWindow
{
    public ThirdPartyDialog(string details)
    {
        var text = new TextBlock
        {
            Text = details,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var body = new ScrollViewer { Content = text };
        var close = ActionButton(Strings.Browser_Confirm, () => CloseModal(null), isDefault: true, isCancel: true);
        SetDialogContent(Strings.Settings_ThirdPartyTitle, DialogTone.Question, body, close, close);
    }

    public Task ShowAsync(Window owner) => ShowModalAsync<object?>(owner, null, CancellationToken.None);
}
