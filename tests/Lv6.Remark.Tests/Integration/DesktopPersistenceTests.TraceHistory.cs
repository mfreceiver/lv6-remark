using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Tests.Persistence;
using Lv6.Remark.Tiff;
using Xunit;

namespace Lv6.Remark.Tests.Integration;

public sealed partial class DesktopPersistenceTests
{
    [AvaloniaTheory]
    [InlineData("{\"version\":99}", "clear")]
    [InlineData("null", "clear")]
    [InlineData("{\"version\":99}", "cancel")]
    [InlineData("{\"version\":99}", "conflict")]
    [InlineData("{\"version\":99}", "revision")]
    public async Task TraceHistoryInvalidPreviousCanBeExplicitlyCleared(string previous, string action)
    {
        await using var app = new DesktopFixture();
        string path = Path.Combine(app.Root, "history.ftif");
        var pixels = PersistenceFixture.Pixels;
        var root = JsonNode.Parse(PersistenceFixture.Trace(16, 16, []))!;
        root["previous"] = JsonNode.Parse(previous);
        using (var output = File.Create(path))
            FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                Encoding.UTF8.GetBytes(root.ToJsonString()), PersistenceFixture.DefaultDpi, "1.0.0"),
                new FtifWriteOptions(Limits), app.Ct);
        byte[] original = await File.ReadAllBytesAsync(path, app.Ct);
        await app.StartAsync(path);
        var annotation = new RectangleAnnotation { StartPoint = new(1, 1), EndPoint = new(8, 8) };
        app.SetAnnotations(annotation);

        var opening = app.Editor.Model.OpenHistoryCommand.ExecuteAsync(null);
        var dialog = await WaitForDialogAsync(app.Editor, Strings.SavedHistory_Title, app.Ct);
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, Strings.SavedHistory_Restore));
        bool canClear = dialog.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, Strings.SavedHistory_Clear));
        if (!canClear)
        {
            await app.ClickDialogAsync(Strings.Browser_Confirm);
            await opening;
        }
        Assert.True(canClear, "无法读取的历史应提供清除操作。");
        if (action == "revision")
            app.SetAnnotations(new EllipseAnnotation { StartPoint = new(2, 2), EndPoint = new(9, 9) });
        if (action == "conflict")
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(-5));
        await app.ClickDialogAsync(action == "cancel" ? Strings.Confirm_Cancel : Strings.SavedHistory_Clear);
        if (action == "conflict")
        {
            var failure = await Task.WhenAny(opening, Task.Delay(1000, app.Ct));
            if (failure != opening)
                await app.ClickDialogAsync(Strings.Browser_Confirm);
        }
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        if (action == "clear")
        {
            var saved = ReadProject(path);
            Assert.Equal(annotation.Id, Assert.Single(ReadTrace(saved).Annotations).Id);
            using var trace = JsonDocument.Parse(saved.TraceUtf8);
            Assert.False(trace.RootElement.TryGetProperty("previous", out _));
            Assert.False(app.Editor.Model.IsDirty);
        }
        else
        {
            Assert.Equal(original, await File.ReadAllBytesAsync(path, app.Ct));
            Assert.True(app.Editor.Model.IsDirty);
        }
    }
    [AvaloniaFact]
    public async Task TraceHistoryAbsentStillShowsUnavailable()
    {
        await using var app = new DesktopFixture();
        string path = Path.Combine(app.Root, "no-history.ftif");
        WriteProject(path);
        await app.StartAsync(path);
        byte[] original = await File.ReadAllBytesAsync(path, app.Ct);
        var opening = app.Editor.Model.OpenHistoryCommand.ExecuteAsync(null);
        var dialog = await WaitForDialogAsync(app.Editor, Strings.SavedHistory_Title, app.Ct);
        Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Strings.SavedHistory_Unavailable);
        Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, Strings.SavedHistory_Clear));
        await app.ClickDialogAsync(Strings.Browser_Confirm);
        await opening.WaitAsync(TimeSpan.FromSeconds(5), app.Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, app.Ct));
    }

    [AvaloniaFact]
    public async Task TraceHistoryInvalidDoesNotPromptOnOrdinarySave()
    {
        await using var app = new DesktopFixture();
        string path = Path.Combine(app.Root, "ordinary.ftif");
        var pixels = PersistenceFixture.Pixels;
        var root = JsonNode.Parse(PersistenceFixture.Trace(16, 16, []))!;
        root["previous"] = JsonNode.Parse("{\"version\":99}");
        using (var output = File.Create(path))
            FtifWriter.Write(output, new FtifDocument(pixels, pixels, PixelBridge.OnWhite(pixels),
                Encoding.UTF8.GetBytes(root.ToJsonString()), PersistenceFixture.DefaultDpi, "1.0.0"),
                new FtifWriteOptions(Limits), app.Ct);
        await app.StartAsync(path);
        var annotation = new RectangleAnnotation { StartPoint = new(1, 1), EndPoint = new(8, 8) };
        app.SetAnnotations(annotation);
        await app.SaveWithKeyboardAsync();
        Assert.DoesNotContain(app.Editor.OwnedWindows, window => window.IsVisible);
        Assert.Equal(annotation.Id, Assert.Single(ReadTrace(ReadProject(path)).Annotations).Id);
    }

}
