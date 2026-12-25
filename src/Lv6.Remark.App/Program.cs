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
using Avalonia.Media;
using Lv6.Remark.Hosting;
using Lv6.Remark.Localization;
using System.Runtime.InteropServices;

namespace Lv6.Remark.App;

internal static class Program
{
    internal const string RegisterAssociationsSwitch = "--register-file-associations";
    internal const string UnregisterAssociationsSwitch = "--unregister-file-associations";

    internal static string? InitialPath { get; private set; }
    internal static InstanceBroker? Instances { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] is RegisterAssociationsSwitch or UnregisterAssociationsSwitch)
        {
            return RunAssociationSwitch(args[0] == RegisterAssociationsSwitch);
        }
        if (args.Length > 1 || (args.Length == 1 && string.IsNullOrWhiteSpace(args[0])))
        {
            return ShowStartupError(ProductInfo.SingleImageUsage);
        }

        try
        {
            InitialPath = args.Length == 1 ? Path.GetFullPath(args[0]) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return ShowStartupError($"无法读取“{args[0]}”：{ex.Message}");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool disconnected = false;
        while (!timeout.IsCancellationRequested)
        {
            using var mutex = new Mutex(false, InstanceBroker.MutexName, out bool firstInstance);
            if (firstInstance)
            {
                using var broker = new InstanceBroker();
                Instances = broker;
                return BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
            }

            // After a broken exchange, re-elect only if the old primary is gone.
            // Re-sending to a live primary could duplicate a request whose ACK was lost.
            if (disconnected)
            {
                break;
            }

            mutex.Dispose();
            try
            {
                var request = InstanceRequest.ForPath(InitialPath);
                if (InstanceBroker.TryForwardAsync(request, timeout.Token).GetAwaiter().GetResult() is byte status)
                {
                    string? error = InstanceBroker.ExplainStatus(status, InitialPath);
                    return error is null ? 0 : ShowStartupError(error);
                }
            }
            catch (IOException)
            {
                disconnected = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or OperationCanceledException)
            {
                break;
            }
        }

        return ShowStartupError("已有实例暂未响应，请稍后重试。");
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                FontFallbacks =
                [
                    new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI") },
                    new FontFallback { FontFamily = new FontFamily("SimHei") },
                    // i18n-ignore: 系统字体族名
                    new FontFallback { FontFamily = new FontFamily("Noto Sans CJK SC") },
                    new FontFallback { FontFamily = new FontFamily("avares://Avalonia.Fonts.Inter/Assets#Inter") }
                ]
            });
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }

    /// <summary>供脚本与实机验收使用：登记或撤销文件关联后立即退出，不启动界面、不弹窗，失败以退出码 1 表示。</summary>
    private static int RunAssociationSwitch(bool register)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine(Strings.Association_WindowsOnly);
            return 2;
        }
        var service = new FileAssociationService(new WindowsAssociationRegistry(), ProductInfo.TechnicalName, ProductInfo.Name,
            Strings.Association_Description, File.Exists, FileAssociationService.UserIconDirectory, FileAssociationService.InstallIcon);
        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ProductInfo.TechnicalName + ".exe");
        AssociationChangeSet changes = register ? service.Register(exePath) : service.Unregister(exePath);
        if (changes.Changed)
        {
            ShellAssociationNotifier.NotifyShell();
        }
        foreach (string failure in changes.Failures)
        {
            Console.Error.WriteLine(failure);
        }
        return changes.Success ? 0 : 1;
    }

    internal static int ShowStartupError(string message)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = MessageBoxW(IntPtr.Zero, message, ProductInfo.Name, 0x00000010);
        }
        else
        {
            Console.Error.WriteLine(message);
        }
        return 1;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);
}
