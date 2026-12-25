#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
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
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.App;

/// <summary>六级截图标注工具的桌面应用入口。</summary>
public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        MotionSettings.Initialize(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Dispatcher.UIThread.Post(() => _ = RunDesktopAsync(desktop));
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task RunDesktopAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        DesktopWindows? windows = null;
        var startupNotices = new List<string>();
        void Notify(string message) => Dispatcher.UIThread.Post(() =>
        {
            if (windows is null || !windows.HasVisibleWindow)
                startupNotices.Add(message);
            else
                windows.Report(message);
        });

        string version = typeof(App).Assembly.GetName().Version!.ToString(3);
        await using var diagnostics = new FileEditorDiagnosticsSink(version, Notify);
        EditorServices.Diagnostics = diagnostics;
        try
        {
            var store = new SettingsStore(Notify);
            var settings = await store.LoadAsync(CancellationToken.None);
            windows = new DesktopWindows(() => desktop.Shutdown(), Program.Instances, store, diagnostics, settings, version);
            desktop.ShutdownRequested += windows.OnShutdownRequested;
            await windows.RunAsync(Program.InitialPath, startupNotices);
        }
        catch (Exception ex)
        {
            EditorServices.ReportError(nameof(App), "应用无法启动。", ex);
            await diagnostics.FlushAsync();
            Program.ShowStartupError($"无法启动 {ProductInfo.Name}。{ex.Message}");
            desktop.Shutdown(1);
        }
        finally
        {
            if (windows is not null)
            {
                desktop.ShutdownRequested -= windows.OnShutdownRequested;
                windows.Dispose();
            }
            EditorServices.Diagnostics = null;
        }
    }
}
