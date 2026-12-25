using Lv6.Remark.Hosting;

namespace Lv6.Remark.Presentation.Services;

internal static class UiAction
{
    internal static async Task RunAsync(Func<Task> action, string source, Action<string> showError, Action? settle = null)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            settle?.Invoke();
        }
        catch (Exception ex)
        {
            string message = ex is IOException or InvalidDataException or NotSupportedException
                ? ex.Message : "操作失败，请重试。";
            EditorServices.ReportError(source, message, ex);
            showError(message);
            settle?.Invoke();
        }
    }
}
