using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Avalonia;
using Lv6.Remark.App;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Xunit;
using Xunit.v3;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>串行使用宿主的全局诊断接收端。</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SettingsDiagnosticCollection
{
    public const string Name = "Settings diagnostics";
}

/// <summary>验证设置默认值、路径选择、恢复、故障和并发保存。</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class SettingsStoreTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecentFileRecordingDefaultsOnAndPersistsWithClearedList()
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        await File.WriteAllTextAsync(store.SettingsPath, "{\"files\":{\"recentFiles\":[]}}", _ct);
        var legacy = await store.LoadAsync(_ct);
        Assert.True(legacy.Files.RecordRecentFiles);
        var options = DesktopSettings.CreateEditorOptions(legacy);
        using var model = new MainViewModel(options);
        model.AddRecentImageFile(Path.Combine(root.Root, "first.png"));
        Assert.Single(model.RecentImageFiles);
        model.RecordRecentFiles = false;
        model.AddRecentImageFile(Path.Combine(root.Root, "second.png"));
        Assert.Single(model.RecentImageFiles);
        model.ClearRecentImageFiles();
        Assert.Empty(model.RecentImageFiles);
        var captured = DesktopSettings.Capture(legacy, options, DesktopSettings.GetBrowserDisplay(legacy), null, null, legacy.LogLevel);
        await store.SaveAsync(captured, _ct);
        var loaded = await new SettingsStore(root.Executable, root.User).LoadAsync(_ct);
        Assert.False(loaded.Files.RecordRecentFiles);
        Assert.Empty(loaded.Files.RecentFiles);
        var resumedOptions = DesktopSettings.CreateEditorOptions(loaded);
        resumedOptions.AddRecentImageFile(Path.Combine(root.Root, "ignored.png"));
        Assert.Empty(resumedOptions.RecentImageFiles);
        resumedOptions.RecordRecentFiles = true;
        resumedOptions.AddRecentImageFile(Path.Combine(root.Root, "recorded.png"));
        Assert.Single(resumedOptions.RecentImageFiles);
    }

    [Theory]
    [InlineData(null, 208)]
    [InlineData("127.99", 208)]
    [InlineData("127.698113", 208)]
    [InlineData("640.301887", 208)]
    [InlineData("640.01", 208)]
    [InlineData("1e500", 208)]
    [InlineData("null", 208)]
    [InlineData("\"非数字\"", 208)]
    [InlineData("{}", 208)]
    [InlineData("128", 128)]
    [InlineData("640", 640)]
    [InlineData("325.5", 325.5)]
    public async Task DirectoryWidthFallsBackIndependentlyAndKeepsLegacySettings(string? value, double expected)
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        string field = value is null ? "" : $",\"directoryWidth\":{value}";
        await File.WriteAllTextAsync(store.SettingsPath,
            "{\"windows\":{\"previewCollapsed\":true,\"previewWidth\":511" + field + "}}", _ct);
        var loaded = await store.LoadAsync(_ct);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.True(loaded.Windows.PreviewCollapsed);
        Assert.Equal(511, loaded.Windows.PreviewWidth);
        // 73 号提案：缺失 previewHeight 时局部回落 268，旧 previewWidth 原样保留。
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, loaded.Windows.PreviewHeight);
        var display = DesktopSettings.GetBrowserDisplay(loaded);
        Assert.Equal(expected, loaded.Windows.DirectoryWidth);
        Assert.Equal(expected, display.DirectoryWidth);
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, display.PreviewHeight);
        await store.SaveAsync(DesktopSettings.Capture(loaded, DesktopSettings.CreateEditorOptions(loaded),
            display, null, null, loaded.LogLevel), _ct);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        var windows = saved.RootElement.GetProperty("windows");
        Assert.Equal(1, saved.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(expected, windows.GetProperty("directoryWidth").GetDouble());
        Assert.Equal(511, windows.GetProperty("previewWidth").GetDouble());
        Assert.True(windows.GetProperty("previewCollapsed").GetBoolean());
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, windows.GetProperty("previewHeight").GetDouble());
        var reloaded = await new SettingsStore(root.Executable, root.User).LoadAsync(_ct);
        Assert.Equivalent(loaded, reloaded, strict: true);
        Assert.Equal(expected, reloaded.Windows.DirectoryWidth);
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, reloaded.Windows.PreviewHeight);
    }

    [Theory]
    [InlineData(null, WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("null", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("\"非数字\"", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("{}", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("[]", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("-4", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("191.5", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("520.5", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("1e400", WindowGroupSettings.DefaultPreviewHeight)]
    [InlineData("192", 192)]
    [InlineData("268", 268)]
    [InlineData("325.5", 325.5)]
    [InlineData("520", 520)]
    public async Task PreviewHeightFallsBackIndependentlyAndKeepsLegacyPreviewWidth(string? value, double expected)
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        string field = value is null ? "" : $",\"previewHeight\":{value}";
        await File.WriteAllTextAsync(store.SettingsPath,
            "{\"windows\":{\"previewCollapsed\":true,\"previewWidth\":511,\"directoryWidth\":312" + field + "}}", _ct);
        var loaded = await store.LoadAsync(_ct);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.True(loaded.Windows.PreviewCollapsed);
        Assert.Equal(511, loaded.Windows.PreviewWidth);
        Assert.Equal(312, loaded.Windows.DirectoryWidth);
        Assert.Equal(expected, loaded.Windows.PreviewHeight);
        var display = DesktopSettings.GetBrowserDisplay(loaded);
        Assert.Equal(expected, display.PreviewHeight);
        Assert.Equal(511, display.PreviewWidth);

        // 两键不互写：旧键合法值原样回写供回退，新键按规格范围写回。
        await store.SaveAsync(DesktopSettings.Capture(loaded, DesktopSettings.CreateEditorOptions(loaded),
            display, null, null, loaded.LogLevel), _ct);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        var windows = saved.RootElement.GetProperty("windows");
        Assert.Equal(511, windows.GetProperty("previewWidth").GetDouble());
        Assert.Equal(expected, windows.GetProperty("previewHeight").GetDouble());
        var reloaded = await new SettingsStore(root.Executable, root.User).LoadAsync(_ct);
        Assert.Equivalent(loaded, reloaded, strict: true);
        Assert.Equal(511, reloaded.Windows.PreviewWidth);
        Assert.Equal(expected, reloaded.Windows.PreviewHeight);
    }

    [Fact]
    public async Task SettingsStore_DefaultsAndAllGroups()
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        var defaults = await store.LoadAsync(_ct);
        Assert.Equal(1, defaults.SchemaVersion);
        Assert.Equal("zh-CN", defaults.Language);
        Assert.Equal(90, defaults.Export.JpegQuality);
        Assert.Equal(ExportFormat.Tiff, defaults.Export.QuickFormat);
        Assert.False(defaults.Windows.PreviewCollapsed);
        Assert.Equal(ThemeMode.System, defaults.Theme.Mode);
        Assert.Equal(BrowserThumbnailSize.Medium, defaults.Browser.ThumbnailSize);
        Assert.Equal(BrowserSortKey.FileName, defaults.Browser.SortKey);
        Assert.False(defaults.Browser.IsSortedDescending);
        Assert.False(defaults.Browser.GroupByFormat);
        Assert.Equal(BrowserViewMode.Thumbnails, defaults.Browser.View);
        Assert.Equal(BrowserZoomMode.Fit, defaults.Browser.Zoom);
        Assert.Equal("#EF4444", defaults.Tools.Rectangle.StrokeColor);
        Assert.Equal(4, defaults.Tools.Rectangle.CornerRadius);
        Assert.Equal("#00000000", defaults.Tools.Ellipse.FillColor);
        Assert.Equal(ArrowStyle.Classic, defaults.Tools.Arrow.Style);
        Assert.Equal("SimHei", defaults.Tools.Text.Font.Family);
        Assert.Equal(48, defaults.Tools.Text.Font.Size);
        Assert.Equal("#FFFF0000", defaults.Tools.Text.Font.Color);
        Assert.Equal("#FFFF0000", defaults.Tools.Text.StrokeColor);
        Assert.True(defaults.Tools.Text.BackgroundBorder);
        Assert.Equal(0, defaults.Tools.Text.GlyphOutlineWidth);
        Assert.Equal(10, defaults.Tools.Effect.BlurStrength);
        Assert.Equal(10, defaults.Tools.Effect.PixelateStrength);
        Assert.Equal(2, defaults.Tools.Magnify.Amount);
        Assert.Equal(2, defaults.Tools.SpeechBalloon.StrokeWidth);
        Assert.Equal("#FFFFFF", defaults.Tools.SpeechBalloon.FillColor);
        Assert.Equal("#FFFFFF", defaults.Tools.Number.TextColor);
        Assert.True(defaults.Tools.Number.ShowTail);

        string recent = Path.Combine(root.Root, "最近.png");
        string folder = Path.Combine(root.Root, "上一文件夹");
        var windows = new WindowGroupSettings
        {
            Browser = new() { X = 100, Y = -77, Width = 900, Height = 600, IsMaximized = true },
            PreviewWidth = 555,
            PreviewHeight = 300,
            PreviewCollapsed = true
        };
        var shadow = new ShadowSettings
        {
            Enabled = true,
            Color = "#126699",
            BlurRadius = 11,
            Opacity = 0.6,
            OffsetX = -5,
            OffsetY = 7
        };
        var font = new FontSettings
        {
            Family = "Microsoft YaHei",
            Size = 56,
            Bold = false,
            Italic = true,
            Alignment = TextHorizontalAlignment.Right,
            Color = "#123456"
        };
        var tools = new ToolSettings
        {
            LastTool = EditorTool.SpeechBalloon,
            Rectangle = new() { StrokeWidth = 11, StrokeColor = "#123456", FillColor = "#85111111", BorderStyle = BorderStyle.Dot, CornerRadius = 9, Shadow = shadow },
            Ellipse = new() { StrokeWidth = 12, FillColor = "#AABBCC" },
            Arrow = new() { StrokeWidth = 13, Style = ArrowStyle.Double },
            Line = new() { StrokeWidth = 14, BorderStyle = BorderStyle.Dash },
            Freehand = new() { StrokeWidth = 15, StrokeColor = "#664422" },
            Text = new() { Font = font, StrokeColor = "#00AABB", BackgroundColor = "#F0F0F0", BackgroundPadding = 12, BackgroundBorder = false, BackgroundBorderWidth = 3, GlyphOutlineWidth = 1, Shadow = shadow },
            Effect = new() { Mode = EffectMode.Pixelate, BlurStrength = 12, PixelateStrength = 19 },
            Magnify = new() { Amount = 3.5, IsEllipse = true },
            Highlight = new() { Color = "#80ABCDEF" },
            SpeechBalloon = new() { Font = font, StrokeWidth = 3, CornerRadius = 5, FillColor = "#556699", ShowTail = false },
            Number = new() { Style = StepType.UppercaseRoman, StrokeColor = "#001100", FillColor = "#FF00FF", FontSize = 32, Bold = false, TextColor = "#012345", ShowTail = false }
        };
        var settings = new AppSettings
        {
            Windows = windows,
            Tools = tools,
            Theme = new() { Mode = ThemeMode.Dark, AccentColor = "#607000" },
            Files = new()
            {
                RecentFiles = [recent, Path.Combine(root.Root, ".", "最近.PNG"),
                    .. Enumerable.Range(1, 12).Select(i => Path.Combine(root.Root, $"f{i}.png"))],
                LastFolder = folder + Path.DirectorySeparatorChar
            },
            Browser = new()
            {
                ThumbnailSize = BrowserThumbnailSize.Large,
                SortKey = BrowserSortKey.ModifiedTime,
                SortDescending = true,
                GroupByFormat = true,
                View = BrowserViewMode.Details,
                Zoom = BrowserZoomMode.ActualSize
            },
            Export = new() { JpegQuality = 0, QuickFormat = ExportFormat.Jpeg }
        };

        await store.SaveAsync(settings, _ct);
        var loaded = await new SettingsStore(root.Executable, root.User).LoadAsync(_ct);
        Assert.Equal(windows, loaded.Windows);
        var migratedNumber = tools.Number with { StrokeColor = StrokeToolSettings.Transparent, Bold = true };
        Assert.Equal(tools with { Number = migratedNumber }, loaded.Tools);
        Assert.Equal(settings.Theme, loaded.Theme);
        Assert.Equal(settings.Browser, loaded.Browser);
        Assert.Equal(BrowserSortKey.ModifiedTime, loaded.Browser.SortKey);
        Assert.True(loaded.Browser.SortDescending);
        Assert.True(loaded.Browser.GroupByFormat);
        Assert.Equal(BrowserViewMode.Details, loaded.Browser.View);
        Assert.Equal(settings.Export, loaded.Export);
        Assert.Equal(ExportFormat.Jpeg, loaded.Export.QuickFormat);
        Assert.Equal(recent, loaded.Files.RecentFiles[0]);
        Assert.Equal(Path.Combine(root.Root, "f9.png"), loaded.Files.RecentFiles[^1]);
        Assert.Equal(10, loaded.Files.RecentFiles.Count);
        Assert.Equal(folder, loaded.Files.LastFolder);
        Assert.Equal(Path.Combine(root.Root, "f9.png"), loaded.Files.WithRecentFile(loaded.Files.RecentFiles[^1]).RecentFiles[0]);

        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("zh-CN", json.RootElement.GetProperty("language").GetString());
        Assert.False(json.RootElement.TryGetProperty("prompts", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task SettingsStoreResetsInvalidMagnifyAmount(int amount)
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        await File.WriteAllTextAsync(store.SettingsPath,
            $$"""
            {
              "tools": {
                "magnify": { "amount": {{amount}}, "isEllipse": true }
              }
            }
            """, _ct);

        var loaded = await store.LoadAsync(_ct);

        Assert.Equal(2, loaded.Tools.Magnify.Amount);
        Assert.True(loaded.Tools.Magnify.IsEllipse);
    }

    [Fact]
    public async Task SettingsStore_PartialLegacyConfigurationNormalizesAndIgnoresUnknownFields()
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        await File.WriteAllTextAsync(store.SettingsPath, """
            {
              "language":"en-US", "futureField":{},
              "windows":{"previewWidth":-4,"editor":{"width":128,"height":-1}},
              "theme":{"mode":"LIGHT","accentColor":"purple"},
              "tools":{
                "lastTool":"FutureTool","text":{"font":{"italic":true},"backgroundPadding":-2},
                "speechBalloon":{"strokeColor":"oops"},"effect":{"mode":"removed","blurStrength":300,"pixelateStrength":17},
                "number":{"showTail":false,"strokeWidth":-4},
                "rectangle":{"strokeWidth":9,"shadow":{"opacity":1.1}}
              },
              "browser":{"thumbnailSize":400,"sort":"modifiedTime"},
              "export":{"jpegQuality":101},"prompts":{"confirmUnsavedChanges":false}
            }
            """, _ct);
        var loaded = await store.LoadAsync(_ct);
        Assert.Equal(1, loaded.SchemaVersion);
        Assert.Equal("zh-CN", loaded.Language);
        Assert.Equal(420, loaded.Windows.PreviewWidth);
        Assert.Equal(WindowGroupSettings.DefaultPreviewHeight, loaded.Windows.PreviewHeight);
        Assert.Equal(ThemeMode.Light, loaded.Theme.Mode);
        Assert.Equal("#2F6FE4", loaded.Theme.AccentColor);
        Assert.Equal(EditorTool.Rectangle, loaded.Tools.LastTool);
        Assert.True(loaded.Tools.Text.Font.Italic);
        Assert.Equal(8, loaded.Tools.Text.BackgroundPadding);
        Assert.Equal(2, loaded.Tools.SpeechBalloon.StrokeWidth);
        Assert.Equal("#EF4444", loaded.Tools.SpeechBalloon.StrokeColor);
        Assert.Equal(EffectMode.Gaussian, loaded.Tools.Effect.Mode);
        Assert.Equal(10, loaded.Tools.Effect.BlurStrength);
        Assert.Equal(17, loaded.Tools.Effect.PixelateStrength);
        Assert.False(loaded.Tools.Number.ShowTail);
        Assert.Equal(4, loaded.Tools.Number.StrokeWidth);
        Assert.Equal(9, loaded.Tools.Rectangle.StrokeWidth);
        Assert.Equal(1, loaded.Tools.Rectangle.Shadow.Opacity);
        Assert.Equal(BrowserThumbnailSize.Medium, loaded.Browser.ThumbnailSize);
        // 0.6.0 的 sort=modifiedTime 表示最新在前；没有记录方向时沿用这一行为，其余新字段取默认值。
        Assert.Equal(BrowserSortKey.ModifiedTime, loaded.Browser.SortKey);
        Assert.True(loaded.Browser.IsSortedDescending);
        Assert.True(loaded.Browser.SortDescending);
        Assert.False(loaded.Browser.GroupByFormat);
        Assert.Equal(BrowserViewMode.Thumbnails, loaded.Browser.View);
        Assert.Equal(90, loaded.Export.JpegQuality);
    }

    [Fact]
    public async Task SettingsStore_PathsCorruptionAtomicity()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.User);
        const string userJson = """{"theme":{"mode":"Dark"}}""";
        await File.WriteAllTextAsync(root.UserSettings, userJson, _ct);

        var portable = new SettingsStore(root.Executable, root.User);
        Assert.Equal(root.PortableSettings, portable.SettingsPath);
        Assert.Equal(ThemeMode.System, (await portable.LoadAsync(_ct)).Theme.Mode);
        await portable.SaveAsync(new AppSettings { Theme = new() { Mode = ThemeMode.Light } }, _ct);
        string before = await File.ReadAllTextAsync(root.PortableSettings, _ct);
        Assert.Equal(userJson, await File.ReadAllTextAsync(root.UserSettings, _ct));

        var log = new ConcurrentQueue<EditorDiagnosticEvent>();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(log.Enqueue);
        var fallback = new SettingsStore(root.Executable, root.User, probe: ReadOnlyConfig);
        Assert.Equal(root.UserSettings, fallback.SettingsPath);
        Assert.Equal(ThemeMode.Dark, (await fallback.LoadAsync(_ct)).Theme.Mode);
        await fallback.SaveAsync(new AppSettings { Theme = new() { Mode = ThemeMode.System } }, _ct);
        Assert.Equal(ThemeMode.System, (await fallback.LoadAsync(_ct)).Theme.Mode);
        var reason = Assert.Single(log);
        Assert.Contains("模拟只读", reason.Message);
        Assert.Equal("probe", reason.Operation?.FailureStage);
        Assert.Equal(before, await File.ReadAllTextAsync(root.PortableSettings, _ct));

        var nextLaunch = new SettingsStore(root.Executable, root.User, probe: ReadOnlyConfig);
        Assert.Equal(ThemeMode.System, (await nextLaunch.LoadAsync(_ct)).Theme.Mode);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task SettingsStore_CorruptSettingsBackedUpAndRecreated()
    {
        using var root = new TemporaryDirectory();
        var notices = new List<string>();
        var store = new SettingsStore(root.Executable, root.User, notices.Add);
        const string corrupt = """{"theme":""";
        await File.WriteAllTextAsync(store.SettingsPath, corrupt, _ct);

        Assert.Equal(ThemeMode.System, (await store.LoadAsync(_ct)).Theme.Mode);
        string backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.SettingsPath)!, "settings.*.bak"));
        Assert.Equal(corrupt, await File.ReadAllTextAsync(backup, _ct));
        Assert.Contains(backup, Assert.Single(notices));
        using var recreated = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.Equal(1, recreated.RootElement.GetProperty("schemaVersion").GetInt32());
        await store.SaveAsync(new AppSettings { Theme = new() { Mode = ThemeMode.Light } }, _ct);
        Assert.Equal(ThemeMode.Light, (await store.LoadAsync(_ct)).Theme.Mode);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"theme":{"mode":"Dark"}}""", "设置版本过高")]
    [InlineData("{", "无法备份")]
    public async Task SettingsStore_ProtectsFutureAndUnbackedFiles(string contents, string notice)
    {
        using var root = new TemporaryDirectory();
        var notices = new List<string>();
        var store = new SettingsStore(root.Executable, root.User, notices.Add, move: (_, _, _) =>
            throw new UnauthorizedAccessException("模拟无法备份"));
        await File.WriteAllTextAsync(store.SettingsPath, contents, _ct);

        // 直接尝试保存也必须先检查现有文件。
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(new AppSettings(), _ct));
        Assert.Equal(ThemeMode.System, (await store.LoadAsync(_ct)).Theme.Mode);
        Assert.Contains(notice, Assert.Single(notices));
        Assert.Equal(contents, await File.ReadAllTextAsync(store.SettingsPath, _ct));
    }

    [Fact]
    public async Task SettingsStore_CommitFailurePreservesOldBytesAndCanRetry()
    {
        using var root = new TemporaryDirectory();
        var notices = new List<string>();
        bool fail = true;
        var store = new SettingsStore(root.Executable, root.User, notices.Add, move: (from, to, overwrite) =>
        {
            if (fail)
                throw new IOException("模拟提交失败");
            File.Move(from, to, overwrite);
        });
        const string old = """{"export":{"jpegQuality":88}}""";
        await File.WriteAllTextAsync(store.SettingsPath, old, _ct);
        var next = new AppSettings { Export = new() { JpegQuality = 99 } };
        for (int attempt = 0; attempt < 2; attempt++)
            await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(next, _ct));

        Assert.Contains("仅在当前会话生效", Assert.Single(notices));
        Assert.Equal(old, await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.Equal(store.SettingsPath, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.SettingsPath)!)));
        fail = false;
        await store.SaveAsync(next, _ct);
        Assert.Equal(99, (await store.LoadAsync(_ct)).Export.JpegQuality);
    }

    [Fact]
    public async Task SettingsStore_TemporaryWriteFailureKeepsOldFile()
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        const string old = """{"export":{"jpegQuality":88}}""";
        await File.WriteAllTextAsync(store.SettingsPath, old, _ct);
        Assert.Equal(88, (await store.LoadAsync(_ct)).Export.JpegQuality);

        string config = Path.GetDirectoryName(store.SettingsPath)!;
        string original = Path.Combine(root.Root, "preserved-config");
        Directory.Move(config, original);
        await File.WriteAllTextAsync(config, "目录原位置已被文件占用", _ct);
        await Assert.ThrowsAnyAsync<IOException>(() => store.SaveAsync(new AppSettings(), _ct));
        File.Delete(config);
        Directory.Move(original, config);

        Assert.Equal(old, await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.False(File.Exists(root.UserSettings));
    }

    [Fact]
    public async Task SettingsStore_UnwritableUserDirectoryStillLoadsUserFile()
    {
        using var root = new TemporaryDirectory();
        var notices = new List<string>();
        Directory.CreateDirectory(root.User);
        await File.WriteAllTextAsync(root.UserSettings, """{"theme":{"mode":"Dark"}}""", _ct);
        var store = new SettingsStore(root.Executable, root.User, notices.Add,
            probe: _ => new UnauthorizedAccessException("模拟只读"),
            move: (_, _, _) => throw new UnauthorizedAccessException("模拟只读"));

        Assert.Equal(ThemeMode.Dark, (await store.LoadAsync(_ct)).Theme.Mode);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.SaveAsync(new AppSettings(), _ct));
        Assert.Single(notices);
    }

    [Fact]
    public async Task SettingsStore_QueueCommitsLatestSnapshot()
    {
        using var root = new TemporaryDirectory();
        var moveBegun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim();
        var store = new SettingsStore(root.Executable, root.User, move: (from, to, overwrite) =>
        {
            moveBegun.TrySetResult();
            if (!unblock.Wait(TimeSpan.FromSeconds(10), _ct))
                throw new TimeoutException();
            File.Move(from, to, overwrite);
        });

        var earlier = store.SaveAsync(new AppSettings { Export = new() { JpegQuality = 50 } }, _ct);
        try
        {
            await moveBegun.Task.WaitAsync(_ct);
            var saves = Enumerable.Range(51, 43)
                .Select(quality => store.SaveAsync(new AppSettings { Export = new() { JpegQuality = quality } }, _ct))
                .ToArray();

            unblock.Set();
            await Task.WhenAll([earlier, .. saves]);
            Assert.Equal(93, (await store.LoadAsync(_ct)).Export.JpegQuality);
        }
        finally
        {
            unblock.Set();
            await earlier;
        }
    }

    [Fact]
    public void SettingsStore_OffscreenWindow()
    {
        var primary = new WindowWorkArea(new PixelRect(0, 0, 1920, 1040), 1.5);
        var secondary = new WindowWorkArea(new PixelRect(-1920, 0, 1920, 1040), 1);
        var windows = new WindowGroupSettings
        {
            Browser = new() { X = -1750, Y = 60, Width = 600, Height = 400, IsMaximized = true }
        };
        Assert.Equal(windows.Browser, windows.Browser.Restore([primary, secondary]));
        var restored = windows.Browser.Restore([primary]);
        Assert.Equal(0, restored.X);
        Assert.Equal(0, restored.Y);
        Assert.Equal(1280, restored.Width);
        Assert.Equal(1040 / 1.5, restored.Height);
        Assert.False(restored.IsMaximized);
        Assert.Null(windows.Browser.Restore([]).X);
    }

    [Theory]
    [InlineData("#123456", true, true)]
    [InlineData("#ABCDEF", false, false)]
    public async Task SettingsStore_RetiredSettingsRoundTripPreservesValuesAndLeavesOtherSettingsUnchanged(
        string accentColor, bool useSystemAccentColor, bool annotationListCollapsed)
    {
        using var baselineDir = new TemporaryDirectory();
        using var legacyDir = new TemporaryDirectory();
        var baselineStore = new SettingsStore(baselineDir.Executable, baselineDir.User);
        var legacyStore = new SettingsStore(legacyDir.Executable, legacyDir.User);

        await File.WriteAllTextAsync(baselineStore.SettingsPath, """
            {
              "schemaVersion": 1,
              "windows": {
                "previewCollapsed": true,
                "previewWidth": 380,
                "propertyPanelCollapsed": true,
                "annotationListRatio": 0.55
              },
              "theme": {
                "mode": "Dark"
              },
              "export": {
                "jpegQuality": 82,
                "quickFormat": "Png"
              },
              "tools": {
                "lastTool": "Arrow"
              }
            }
            """, _ct);

        string useSystemJson = useSystemAccentColor ? "true" : "false";
        string collapsedJson = annotationListCollapsed ? "true" : "false";
        await File.WriteAllTextAsync(legacyStore.SettingsPath, $$"""
            {
              "schemaVersion": 1,
              "windows": {
                "previewCollapsed": true,
                "previewWidth": 380,
                "propertyPanelCollapsed": true,
                "annotationListCollapsed": {{collapsedJson}},
                "annotationListRatio": 0.55
              },
              "theme": {
                "mode": "Dark",
                "accentColor": "{{accentColor}}",
                "useSystemAccentColor": {{useSystemJson}}
              },
              "export": {
                "jpegQuality": 82,
                "quickFormat": "Png"
              },
              "tools": {
                "lastTool": "Arrow"
              }
            }
            """, _ct);

        var baseline = await baselineStore.LoadAsync(_ct);
        var legacy = await legacyStore.LoadAsync(_ct);

        Assert.Equal(1, legacy.SchemaVersion);
        Assert.Equal(accentColor, legacy.Theme.AccentColor);
        Assert.Equal(useSystemAccentColor, legacy.Theme.UseSystemAccentColor);
        Assert.Equal(annotationListCollapsed, legacy.Windows.AnnotationListCollapsed);

        Assert.Equal(baseline.SchemaVersion, legacy.SchemaVersion);
        Assert.Equal(baseline.Language, legacy.Language);
        Assert.Equal(baseline.Windows, legacy.Windows with { AnnotationListCollapsed = baseline.Windows.AnnotationListCollapsed });
        Assert.Equal(baseline.Tools, legacy.Tools);
        Assert.Equal(baseline.Theme, legacy.Theme with
        {
            AccentColor = baseline.Theme.AccentColor,
            UseSystemAccentColor = baseline.Theme.UseSystemAccentColor
        });
        Assert.Equal(baseline.Files.LastFolder, legacy.Files.LastFolder);
        Assert.Equal(baseline.Files.RecentFiles, legacy.Files.RecentFiles);
        Assert.Equal(baseline.Browser, legacy.Browser);
        Assert.Equal(baseline.Export, legacy.Export);
        Assert.Equal(baseline.BatchConversion, legacy.BatchConversion);
        Assert.Equal(baseline.LogLevel, legacy.LogLevel);

        var options = DesktopSettings.CreateEditorOptions(legacy);
        var defaultOptions = new ImageEditorOptions();
        Assert.Equal(defaultOptions.AccentColorHex, options.AccentColorHex);
        Assert.Equal(defaultOptions.UseSystemAccentColor, options.UseSystemAccentColor);
        Assert.Equal(defaultOptions.AnnotationListCollapsed, options.AnnotationListCollapsed);

        // 模拟用户修改其他设置，并刻意改写 options 上的退役字段，验证 Capture 不再回读退役字段。
        options.ExportJpegQuality = 73;
        options.Theme = "Light";
        options.UseSystemTheme = false;
        options.AccentColorHex = "#FF0000";
        options.UseSystemAccentColor = !useSystemAccentColor;
        options.AnnotationListCollapsed = !annotationListCollapsed;

        var display = DesktopSettings.GetBrowserDisplay(legacy) with { PreviewWidth = 510, PreviewHeight = 510 };
        var captured = DesktopSettings.Capture(legacy, options, display, null, legacyDir.Root, legacy.LogLevel);
        await legacyStore.SaveAsync(captured, _ct);

        using var savedJson = JsonDocument.Parse(await File.ReadAllTextAsync(legacyStore.SettingsPath, _ct));
        var root = savedJson.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        var savedTheme = root.GetProperty("theme");
        Assert.Equal("Light", savedTheme.GetProperty("mode").GetString());
        Assert.Equal(accentColor, savedTheme.GetProperty("accentColor").GetString());
        Assert.Equal(useSystemAccentColor, savedTheme.GetProperty("useSystemAccentColor").GetBoolean());
        var savedWindows = root.GetProperty("windows");
        Assert.Equal(annotationListCollapsed, savedWindows.GetProperty("annotationListCollapsed").GetBoolean());
        Assert.Equal(510, savedWindows.GetProperty("previewWidth").GetDouble());
        Assert.Equal(510, savedWindows.GetProperty("previewHeight").GetDouble());
        Assert.Equal(73, root.GetProperty("export").GetProperty("jpegQuality").GetInt32());

        var reloaded = await new SettingsStore(legacyDir.Executable, legacyDir.User).LoadAsync(_ct);
        Assert.Equal(1, reloaded.SchemaVersion);
        Assert.Equal(accentColor, reloaded.Theme.AccentColor);
        Assert.Equal(useSystemAccentColor, reloaded.Theme.UseSystemAccentColor);
        Assert.Equal(annotationListCollapsed, reloaded.Windows.AnnotationListCollapsed);
        Assert.Equal(ThemeMode.Light, reloaded.Theme.Mode);
        Assert.Equal(73, reloaded.Export.JpegQuality);
        Assert.Equal(510, reloaded.Windows.PreviewWidth);
        Assert.Equal(510, reloaded.Windows.PreviewHeight);
    }

    [Fact]
    public void DesktopSettings_CreateEditorOptions_IgnoresRetiredSettings()
    {
        var baseSettings = new AppSettings
        {
            Theme = new ThemeSettings { Mode = ThemeMode.Dark, AccentColor = "#112233", UseSystemAccentColor = false },
            Windows = new WindowGroupSettings { PreviewWidth = 400, PreviewHeight = 400, PropertyPanelCollapsed = true, AnnotationListCollapsed = false },
            Export = new ExportSettings { JpegQuality = 85, QuickFormat = ExportFormat.Png }
        };
        var variedRetired = baseSettings with
        {
            Theme = baseSettings.Theme with { AccentColor = "#EE5500", UseSystemAccentColor = true },
            Windows = baseSettings.Windows with { AnnotationListCollapsed = true }
        };

        var optionsA = DesktopSettings.CreateEditorOptions(baseSettings);
        var optionsB = DesktopSettings.CreateEditorOptions(variedRetired);

        AssertPublicMembersEqual(optionsA, optionsB);
        Assert.Equal(JsonSerializer.Serialize(optionsA), JsonSerializer.Serialize(optionsB));

        var defaults = new ImageEditorOptions();
        Assert.Equal(defaults.AccentColorHex, optionsA.AccentColorHex);
        Assert.Equal(defaults.AccentColor, optionsA.AccentColor);
        Assert.Equal(defaults.UseSystemAccentColor, optionsA.UseSystemAccentColor);
        Assert.Equal(defaults.AnnotationListCollapsed, optionsA.AnnotationListCollapsed);
    }

    [Fact]
    public void MainViewModel_DoesNotExposeRetiredAccentProperties()
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        string[] retired = ["EditorUseSystemAccentColor", "CanEditEditorAccentColor", "EditorAccentColor", "EditorAccentColorHex"];
        foreach (string name in retired)
            Assert.Null(typeof(MainViewModel).GetProperty(name, Flags));
    }

    [Fact]
    public void OnlyDiagnosticsSinkScopeMayWriteGlobalSink()
    {
        var assembly = typeof(SettingsStoreTests).Assembly;
        var setter = typeof(EditorServices).GetProperty(nameof(EditorServices.Diagnostics))?.SetMethod;
        Assert.NotNull(setter);

        var scopeType = typeof(DiagnosticsSinkScope);
        var expectedCtor = scopeType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(IEditorDiagnosticsSink)],
            modifiers: null);
        var expectedDispose = scopeType.GetMethod(
            nameof(IDisposable.Dispose),
            BindingFlags.Instance | BindingFlags.Public,
            binder: null,
            types: Type.EmptyTypes,
            modifiers: null);
        Assert.NotNull(expectedCtor);
        Assert.NotNull(expectedDispose);

        // 防止运行时上下文读取失效：校验本测试类自身处于任意真实禁并行集合（不硬编码集合名）。
        var selfCollection = Assert.IsType<IXunitTestCollection>(TestContext.Current.TestCollection, exactMatch: false);
        Assert.True(selfCollection.DisableParallelization);

        var (singleByteOps, twoByteOps) = BuildOpCodeTables();
        var actualCallers = new HashSet<MethodBase>();
        const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var member in assembly.ManifestModule.GetMethods(DeclaredMembers))
        {
            if (CallsMethod(member, setter, singleByteOps, twoByteOps))
                actualCallers.Add(member);
        }

        foreach (var type in assembly.GetTypes())
        {
            var members = type.GetMethods(DeclaredMembers).Cast<MethodBase>()
                .Concat(type.GetConstructors(DeclaredMembers));
            foreach (var member in members)
            {
                if (CallsMethod(member, setter, singleByteOps, twoByteOps))
                    actualCallers.Add(member);
            }
        }

        var expectedCallers = new HashSet<MethodBase> { expectedCtor, expectedDispose };
        var missing = expectedCallers.Except(actualCallers)
            .Select(FormatMember)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var unexpected = actualCallers.Except(expectedCallers)
            .Select(FormatMember)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.True(missing.Length == 0 && unexpected.Length == 0,
            $"全局诊断接收端 EditorServices.Diagnostics 仅允许由 {nameof(DiagnosticsSinkScope)} 的指定构造器与 Dispose 写入。" +
            (missing.Length > 0 ? $" 缺失预期写入成员：{string.Join(", ", missing)}。" : string.Empty) +
            (unexpected.Length > 0 ? $" 发现绕过入口的直接写入成员：{string.Join(", ", unexpected)}。" : string.Empty));
    }

    [Fact]
    public void RejectsMissingContextBeforeMutation()
    {
        var sentinel = new DelegateEditorDiagnosticsSink(_ => { });
        var candidate = new DelegateEditorDiagnosticsSink(_ => { });
        using var outer = DiagnosticsSinkScope.Install(sentinel);
        Assert.Same(sentinel, EditorServices.Diagnostics);

        RunWithoutTestContext(() =>
        {
            Assert.Null(TestContext.Current.TestCollection);
            var error = Assert.Throws<InvalidOperationException>(() => DiagnosticsSinkScope.Install(candidate));
            Assert.Contains("<无测试集合>", error.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(EditorServices.Diagnostics), error.Message, StringComparison.Ordinal);
        });

        Assert.Same(sentinel, EditorServices.Diagnostics);
    }

    [Fact]
    public void RejectsParallelCollectionWithoutChangingSink()
    {
        var sentinel = new DelegateEditorDiagnosticsSink(_ => { });
        var candidate = new DelegateEditorDiagnosticsSink(_ => { });
        using var outer = DiagnosticsSinkScope.Install(sentinel);
        Assert.Same(sentinel, EditorServices.Diagnostics);

        var assembly = typeof(SettingsStoreTests).Assembly;
        var testAssembly = new XunitTestAssembly(assembly);
        var collectionFactory = (testAssembly.CollectionBehavior?.CollectionFactoryType is { } factoryType
                ? ExtensibilityPointFactory.GetXunitTestCollectionFactory(factoryType, testAssembly)
                : null)
            ?? new CollectionPerClassTestCollectionFactory(testAssembly);

        Type[] parallelProbeTypes = [typeof(ParallelCollectionScopeProbe), typeof(NamedDefinitionByTypeScopeProbe)];
        foreach (var probeType in parallelProbeTypes)
        {
            var collection = collectionFactory.Get(probeType);
            Assert.False(collection.DisableParallelization, collection.TestCollectionDisplayName);
            var probeMethod = probeType.GetMethod(nameof(ParallelCollectionScopeProbe.ProbeMethod),
                BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(probeMethod);

            RunWithoutTestContext(() =>
            {
                TestContext.SetForInitialization(null, diagnosticMessages: false, internalDiagnosticMessages: false);
                TestContext.SetForTestAssembly(testAssembly, TestEngineStatus.Running, CancellationToken.None);
                TestContext.SetForTestCollection(collection, TestEngineStatus.Running, CancellationToken.None);
                var testClass = new XunitTestClass(probeType, collection, uniqueID: probeType.FullName!);
                var fixtures = new FixtureMappingManager("probe");
                TestContext.SetForTestClass(testClass, TestEngineStatus.Running, CancellationToken.None, fixtures);
                var testMethod = new XunitTestMethod(testClass, probeMethod, [], uniqueID: $"{probeType.FullName}.{probeMethod.Name}");
                TestContext.SetForTestMethod(testMethod, TestEngineStatus.Running, CancellationToken.None);

                var error = Assert.Throws<InvalidOperationException>(() => DiagnosticsSinkScope.Install(candidate));
                Assert.Contains(probeType.FullName!, error.Message, StringComparison.Ordinal);
                Assert.Contains(probeMethod.Name, error.Message, StringComparison.Ordinal);
                Assert.Contains(collection.TestCollectionDisplayName, error.Message, StringComparison.Ordinal);
                Assert.Same(sentinel, EditorServices.Diagnostics);
            });
        }

        Assert.Same(sentinel, EditorServices.Diagnostics);
    }

    [Fact]
    public void RestoresOriginalSinkAfterException()
    {
        var sentinel = new DelegateEditorDiagnosticsSink(_ => { });
        var innerSink = new DelegateEditorDiagnosticsSink(_ => { });
        using var outer = DiagnosticsSinkScope.Install(sentinel);
        Assert.Same(sentinel, EditorServices.Diagnostics);

        Action failInsideScope = () =>
        {
            using var inner = DiagnosticsSinkScope.Install(innerSink);
            Assert.Same(innerSink, EditorServices.Diagnostics);
            throw new InvalidOperationException("simulated-scope-failure");
        };
        var thrown = Assert.Throws<InvalidOperationException>(failInsideScope);

        Assert.Equal("simulated-scope-failure", thrown.Message);
        Assert.Same(sentinel, EditorServices.Diagnostics);
    }

    [Fact]
    public void NestedScopesRestoreInReverseOrder()
    {
        var original = EditorServices.Diagnostics;
        var first = new DelegateEditorDiagnosticsSink(_ => { });
        var second = new DelegateEditorDiagnosticsSink(_ => { });

        using (DiagnosticsSinkScope.Install(first))
        {
            Assert.Same(first, EditorServices.Diagnostics);
            using (DiagnosticsSinkScope.Install(second))
            {
                Assert.Same(second, EditorServices.Diagnostics);
                using (DiagnosticsSinkScope.Install((IEditorDiagnosticsSink?)null))
                    Assert.Null(EditorServices.Diagnostics);

                Assert.Same(second, EditorServices.Diagnostics);
            }

            Assert.Same(first, EditorServices.Diagnostics);
        }

        Assert.Same(original, EditorServices.Diagnostics);
    }

    [Fact]
    public void SecondDisposeDoesNotOverwriteCurrentSink()
    {
        var sentinel = new DelegateEditorDiagnosticsSink(_ => { });
        var firstSink = new DelegateEditorDiagnosticsSink(_ => { });
        var secondSink = new DelegateEditorDiagnosticsSink(_ => { });
        using var outer = DiagnosticsSinkScope.Install(sentinel);

        var first = DiagnosticsSinkScope.Install(firstSink);
        Assert.Same(firstSink, EditorServices.Diagnostics);
        first.Dispose();
        Assert.Same(sentinel, EditorServices.Diagnostics);

        var second = DiagnosticsSinkScope.Install(secondSink);
        try
        {
            Assert.Same(secondSink, EditorServices.Diagnostics);
            first.Dispose();
            Assert.Same(secondSink, EditorServices.Diagnostics);
        }
        finally
        {
            // 释放不依赖当前测试上下文，即使在无 TestContext 的线程上也能正常恢复原值。
            RunWithoutTestContext(second.Dispose);
        }

        Assert.Same(sentinel, EditorServices.Diagnostics);
    }

    private static void RunWithoutTestContext(Action action)
    {
        Exception? failure = null;
        Thread worker;
        using (ExecutionContext.SuppressFlow())
        {
            worker = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            })
            {
                IsBackground = true,
            };
            worker.Start();
        }

        worker.Join();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static string FormatMember(MethodBase member) =>
        $"{member.DeclaringType?.FullName ?? "<module>"}.{member.Name}({string.Join(", ", member.GetParameters().Select(p => p.ParameterType.Name))})";

    [Collection(UiTestCollection.Name)]
    private sealed class ParallelCollectionScopeProbe
    {
        public static void ProbeMethod()
        {
        }
    }

    [Collection(typeof(SettingsDiagnosticCollection))]
    private sealed class NamedDefinitionByTypeScopeProbe
    {
        public static void ProbeMethod()
        {
        }
    }

    private static (OpCode[] SingleByte, OpCode[] TwoByte) BuildOpCodeTables()
    {
        var singleByte = new OpCode[256];
        var twoByte = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op)
                continue;
            ushort value = unchecked((ushort)op.Value);
            if (value < 0x100)
                singleByte[value] = op;
            else if ((value & 0xFF00) == 0xFE00)
                twoByte[value & 0xFF] = op;
        }

        return (singleByte, twoByte);
    }

    private static bool CallsMethod(MethodBase member, MethodInfo target, OpCode[] singleByte, OpCode[] twoByte)
    {
        var body = member.GetMethodBody();
        byte[]? il = body?.GetILAsByteArray();
        if (il is null || il.Length == 0)
            return false;

        var typeArgs = member.DeclaringType is { IsGenericType: true } declaring
            ? declaring.GetGenericArguments()
            : Type.EmptyTypes;
        var methodArgs = member is MethodInfo { IsGenericMethod: true } methodInfo
            ? methodInfo.GetGenericArguments()
            : Type.EmptyTypes;

        int offset = 0;
        while (offset < il.Length)
        {
            byte code = il[offset++];
            OpCode op = code == 0xFE ? twoByte[il[offset++]] : singleByte[code];
            if (op.Size == 0)
                throw new InvalidOperationException($"无法解析 IL 指令 0x{(code == 0xFE ? 0xFE00 | il[offset - 1] : code):X}（成员：{FormatMember(member)}）。");

            switch (op.OperandType)
            {
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    offset += 1;
                    break;
                case OperandType.InlineVar:
                    offset += 2;
                    break;
                case OperandType.InlineMethod:
                    int token = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4;
                    var resolved = member.Module.ResolveMethod(token, typeArgs, methodArgs)
                        ?? throw new InvalidOperationException($"无法解析成员 {FormatMember(member)} 中的方法元数据令牌 0x{token:X8}。");
                    if (resolved == target)
                        return true;
                    break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineI:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR:
                    offset += 4;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    offset += 8;
                    break;
                case OperandType.InlineSwitch:
                    int count = BinaryPrimitives.ReadInt32LittleEndian(il.AsSpan(offset, 4));
                    offset += 4 + (count * 4);
                    break;
                default:
                    throw new InvalidOperationException($"不支持的 IL 操作数类型 {op.OperandType}（成员：{FormatMember(member)}）。");
            }
        }

        return false;
    }

    private static void AssertPublicMembersEqual(object expected, object actual, string path = nameof(ImageEditorOptions))
    {
        var type = expected.GetType();
        Assert.Equal(type, actual.GetType());

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            AssertMemberValueEqual(field.GetValue(expected), field.GetValue(actual), $"{path}.{field.Name}");

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
                continue;
            AssertMemberValueEqual(property.GetValue(expected), property.GetValue(actual), $"{path}.{property.Name}");
        }
    }

    private static void AssertMemberValueEqual(object? expected, object? actual, string path)
    {
        if (expected is null || actual is null)
        {
            Assert.True(expected is null && actual is null, $"{path} 不一致：{expected} vs {actual}");
            return;
        }

        if (expected is Dictionary<EditorTool, ShapeToolStyle> expectedShapes &&
            actual is Dictionary<EditorTool, ShapeToolStyle> actualShapes)
        {
            Assert.Equal(expectedShapes.Keys.OrderBy(k => k), actualShapes.Keys.OrderBy(k => k));
            foreach (var (tool, style) in expectedShapes)
                AssertPublicMembersEqual(style, actualShapes[tool], $"{path}[{tool}]");
            return;
        }

        if (expected is Dictionary<EditorTool, ShadowToolStyle> expectedShadows &&
            actual is Dictionary<EditorTool, ShadowToolStyle> actualShadows)
        {
            Assert.Equal(expectedShadows.Keys.OrderBy(k => k), actualShadows.Keys.OrderBy(k => k));
            foreach (var (tool, style) in expectedShadows)
                AssertPublicMembersEqual(style, actualShadows[tool], $"{path}[{tool}]");
            return;
        }

        if (expected is IEnumerable<string> expectedStrings && actual is IEnumerable<string> actualStrings)
        {
            Assert.Equal(expectedStrings, actualStrings);
            return;
        }

        Assert.True(Equals(expected, actual), $"{path} 不一致：{expected} vs {actual}");
    }

    private static Exception? ReadOnlyConfig(string directory) =>
        Path.GetFileName(directory) == "config"
            ? new UnauthorizedAccessException("模拟只读")
            : SettingsDirectory.Probe(directory);
}
