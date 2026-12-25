using System.Security;
using Lv6.Remark.Hosting;

namespace Lv6.Remark.Presentation.Services;

internal static class SettingsDirectory
{
    internal static string UserRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), ProductInfo.TechnicalName);

    internal static Exception? Probe(string directory)
    {
        string path = TemporaryPath(directory, "probe");
        try
        {
            Directory.CreateDirectory(directory);
            using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }
            File.Delete(path);
            return null;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            TryDelete(path);
            return ex;
        }
    }

    internal static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException;

    internal static string TemporaryPath(string directory, string prefix) =>
        Path.Combine(directory, $".{prefix}.{Guid.NewGuid():N}.tmp");

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
        }
    }

    internal static void Notify(Action<string>? notify, string message)
    {
        try
        {
            notify?.Invoke(message);
        }
        catch (Exception)
        {
            // 界面回调的异常不得打断配置或日志操作。
        }
    }
}
