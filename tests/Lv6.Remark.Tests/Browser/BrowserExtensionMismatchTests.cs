using System.Collections.Concurrent;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Infrastructure;
using SkiaSharp;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>
/// 缩略图与预览遇到“扩展名与实际格式不符”的图片时没有可征询的对话框：只给出清晰提示，
/// 保留编辑入口（打开编辑器时才更名），并且不记 Error 级诊断（D165）。
/// </summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class BrowserExtensionMismatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [AvaloniaFact]
    public async Task ThumbnailOfDisguisedImageKeepsEditEnabledAndExplainsTheMismatch()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var files = new BrowserTestFiles();
        files.Add("photo.tif", CreateSolidPng(32, 32, SKColors.Blue));
        var window = new BrowserWindow(new ImageSessionService())
        {
            Width = 1000,
            Height = 640,
            DisplayOptions = new BrowserDisplayOptions(ThumbnailSize: 2, PreviewCollapsed: true)
        };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));

            BrowserWindowThumbnailTile tile = await WaitUntilAsync(() => FindTile(window, "photo.tif"));
            await WaitUntilAsync(() => ThumbnailProgress(window) == ImportMessageFormats.Format(ImportMessageFormats.ThumbnailProgress, 1, 1));
            Dispatcher.UIThread.RunJobs();

            // 文件可读、只是扩展名不符：磁贴不算“不可用”，仍可进入编辑器完成更名。
            Assert.DoesNotContain("unavailable", tile.Classes);
            var edit = Assert.IsType<MenuItem>(tile.ContextMenu!.Items[0]);
            Assert.True(edit.IsEnabled);
            Assert.Contains(tile.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Strings.Browser_ThumbnailExtensionMismatch);
            Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.ThumbnailExtensionMismatchTip, "photo.tif", "PNG"), ToolTip.GetTip(tile));
            Assert.DoesNotContain(sink.Entries, entry => entry.Level == EditorDiagnosticLevel.Error);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PreviewOfDisguisedImageExplainsTheMismatchWithoutFullscreenOrErrorDiagnostic()
    {
        var sink = new RecordingSink();
        using var diagScope = DiagnosticsSinkScope.Install(sink);
        using var files = new BrowserTestFiles();
        files.Add("photo.tif", CreateSolidPng(32, 32, SKColors.Blue));
        var window = new BrowserWindow(new ImageSessionService()) { Width = 1000, Height = 640 };
        try
        {
            window.Show();
            Assert.True(await window.OpenFolderAsync(files.Directory, Ct));

            window.SelectTile(Path.Combine(files.Directory, "photo.tif"));
            TextBlock message = window.FindControl<TextBlock>("PreviewMessage")!;
            Button fullscreen = window.FindControl<Button>("PreviewFullscreen")!;
            await WaitUntilAsync(() => message.Text ==
                ImportMessageFormats.Format(ImportMessageFormats.PreviewExtensionMismatch, "PNG", ".tif"));
            Dispatcher.UIThread.RunJobs();

            Assert.False(fullscreen.IsVisible);
            Assert.False(fullscreen.IsEnabled);
            Assert.Null(window.FindControl<Image>("PreviewImage")!.Source);
            Assert.DoesNotContain(sink.Entries,
                entry => entry.Level == EditorDiagnosticLevel.Error && entry.Message == Strings.Diagnostics_BrowserPreviewFailed);
        }
        finally
        {
            window.Close();
        }
    }

    private static BrowserWindowThumbnailTile? FindTile(BrowserWindow window, string fileName)
    {
        Dispatcher.UIThread.RunJobs();
        return window.GetVisualDescendants().OfType<BrowserWindowThumbnailTile>()
            .SingleOrDefault(tile => tile.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == fileName));
    }

    private static string? ThumbnailProgress(BrowserWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        return window.FindControl<TextBlock>("ThumbnailProgress")?.Text;
    }

    private static async Task<T> WaitUntilAsync<T>(Func<T?> probe) where T : class
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (probe() is { } value) return value;
            await Task.Delay(10);
        }
        Assert.Fail("等待浏览窗状态超时。");
        return null!;
    }

    private static async Task WaitUntilAsync(Func<bool> probe)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (probe()) return;
            await Task.Delay(10);
        }
        Assert.Fail("等待浏览窗状态超时。");
    }

    private static byte[] CreateSolidPng(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class RecordingSink : IEditorDiagnosticsSink
    {
        public ConcurrentQueue<EditorDiagnosticEvent> Entries { get; } = new();

        public void Report(EditorDiagnosticEvent diagnosticEvent) => Entries.Enqueue(diagnosticEvent);
    }
}
