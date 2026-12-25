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

namespace Lv6.Remark.Presentation.ViewModels
{
    public partial class MainViewModel : IDisposable
    {
        private bool _disposed;

        /// <summary>解除设置订阅并分离工具栏与借用的编辑器核心。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _savedFeedbackTimer?.Dispose();
            _copiedFeedbackTimer?.Dispose();
            // 共享的提示服务比单个视图模型活得久：解除订阅并撤掉自己的悬停登记，别让服务留住这个实例。
            Toast.Changed -= OnToastChanged;
            Toast.SetHovered(this, false);
            (ToolbarAdapter as IDisposable)?.Dispose();
            _editorCore = null;
            ModalContent = null;
            IsModalOpen = false;
        }
    }
}
