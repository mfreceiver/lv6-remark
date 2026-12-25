using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Core.Editor;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Tests.Infrastructure;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Services.Logging;
using Lv6.Remark.Presentation.Views;
using Lv6.Remark.Tests.Editor;
using Xunit;

namespace Lv6.Remark.Tests.Browser;

/// <summary>验证文件诊断的目录、UTF-8 记录、轮换和故障隔离。</summary>
[Collection(SettingsDiagnosticCollection.Name)]
public sealed class FileEditorDiagnosticsTests
{
    [Fact]
    public async Task DailyLogCapReservesSpaceForErrorsAndResetsTheNextDay()
    {
        using var root = new TemporaryDirectory();
        var clock = new TestClock();
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: clock);
        sink.LogLevel = EditorLogLevel.Debug;
        var ct = TestContext.Current.CancellationToken;
        string dir = Path.Combine(root.Executable, "logs");
        string path = Path.Combine(dir, "lv6-remark-20261203.log");
        long nearLimit = FileEditorDiagnosticsSink.MaxDailyBytes - FileEditorDiagnosticsSink.ReservedErrorBytes - 1;
        SeedLength(nearLimit);

        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Debug, "test", "调试不越过保留空间"));
        await sink.FlushAsync(ct);
        Assert.Equal(nearLimit, new FileInfo(path).Length);
        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "错误仍可写入"));
        await sink.FlushAsync(ct);
        Assert.True(new FileInfo(path).Length > nearLimit);
        using (var log = File.OpenRead(path))
        {
            log.Position = nearLimit;
            using var entry = JsonDocument.Parse(log);
            Assert.Equal("错误仍可写入", entry.RootElement.GetProperty("message").GetString());
        }

        SeedLength(FileEditorDiagnosticsSink.MaxDailyBytes - 1);
        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "错误也遵循总上限"));
        await sink.FlushAsync(ct);
        Assert.Equal(FileEditorDiagnosticsSink.MaxDailyBytes - 1, new FileInfo(path).Length);

        clock.UtcNow = clock.UtcNow.AddDays(1);
        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Debug, "test", "次日重新写入"));
        await sink.FlushAsync(ct);
        Assert.Contains("次日重新写入", File.ReadAllText(Path.Combine(dir, "lv6-remark-20261204.log")));

        void SeedLength(long length)
        {
            using var file = File.Create(path);
            file.SetLength(length);
        }
    }

    [Fact]
    public async Task EditorServicesDoesNotFormatExceptionsForFilteredEvents()
    {
        using var root = new TemporaryDirectory();
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3");
        var exception = new CountingException();
        using var diagnosticsScope = DiagnosticsSinkScope.Install(sink);
        EditorServices.ReportInformation("test", "信息");
        EditorServices.ReportWarning("test", "警告", exception);
        Assert.Equal(0, exception.Formats);
        EditorServices.ReportError("test", "错误", exception);
        Assert.Equal(1, exception.Formats);
    }

    private sealed class CountingException : Exception
    {
        public int Formats { get; private set; }

        public override string ToString()
        {
            Formats++;
            return base.ToString();
        }
    }

    [Fact]
    public async Task FileLogPreservesJsonFormatAndOperationContext()
    {
        using var root = new TemporaryDirectory();
        var directory = Path.Combine(root.Executable, "logs");
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock());

        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "保存", "请稍后再试\n另存为",
            new EditorOperationContext("save-42", "Failed", "原图.png", "合成图.ftif", "commit"),
            new IOException("私有异常正文")));
        await sink.FlushAsync(TestContext.Current.CancellationToken);

        string active = Assert.Single(Directory.GetFiles(directory, "*.log"));
        Assert.Equal("lv6-remark-20261203.log", Path.GetFileName(active));
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadLines(active)));
        var data = entry.RootElement;
        Assert.Equal("1.2.3", data.GetProperty("version").GetString());
        Assert.Equal("save-42", data.GetProperty("operationId").GetString());
        Assert.Equal("Failed", data.GetProperty("result").GetString());
        Assert.Equal("commit", data.GetProperty("failureStage").GetString());
        Assert.Equal("原图.png", data.GetProperty("documentPath").GetString());
        Assert.Equal("合成图.ftif", data.GetProperty("targetPath").GetString());
        Assert.Equal("System.IO.IOException", data.GetProperty("exceptionType").GetString());
        Assert.Equal("请稍后再试\n另存为", data.GetProperty("message").GetString());
        Assert.Equal(TimeSpan.Zero, data.GetProperty("time").GetDateTimeOffset().Offset);
        Assert.DoesNotContain("私有异常正文", data.GetRawText());
    }

    [Fact]
    public async Task FileLogIncludesStackWithoutExceptionMessage()
    {
        using var root = new TemporaryDirectory();
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock());
        try
        {
            throw new InvalidDataException("用户输入不得写入文件日志");
        }
        catch (InvalidDataException ex)
        {
            sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "测试", "读取失败。", ex));
        }
        await sink.FlushAsync(TestContext.Current.CancellationToken);

        string path = Path.Combine(root.Executable, "logs", "lv6-remark-20261203.log");
        using var entry = JsonDocument.Parse(Assert.Single(File.ReadLines(path)));
        Assert.Contains(nameof(FileLogIncludesStackWithoutExceptionMessage),
            entry.RootElement.GetProperty("exceptionStackTrace").GetString());
        Assert.DoesNotContain("用户输入不得写入文件日志", entry.RootElement.GetRawText());
    }

    [Fact]
    public async Task FileLog_RotatesByDayAndDrainsAtExit()
    {
        using var root = new TemporaryDirectory();
        var clock = new TestClock { UtcNow = new DateTimeOffset(2026, 12, 3, 15, 59, 0, TimeSpan.Zero) };
        var directory = Path.Combine(root.Executable, "logs");
        await using (var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: clock))
        {
            sink.LogLevel = EditorLogLevel.Information;
            sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Information, "test", "第一天"));
            clock.UtcNow = clock.UtcNow.AddMinutes(2);
            sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Information, "test", "第二天"));
        }

        Assert.Equal(2, Directory.GetFiles(directory, "*.log").Length);
        Assert.Contains("第一天", File.ReadAllText(Path.Combine(directory, "lv6-remark-20261203.log")));
        Assert.Contains("第二天", File.ReadAllText(Path.Combine(directory, "lv6-remark-20261204.log")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileLog_ChoiceIsIndependentFromSettings(bool blockPortableLogs)
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User, probe: path =>
            !blockPortableLogs && Path.GetFileName(path) == "config"
                ? new UnauthorizedAccessException()
                : SettingsDirectory.Probe(path));

        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock(), probe: path =>
            blockPortableLogs && path == Path.Combine(root.Executable, "logs")
                ? new UnauthorizedAccessException()
                : SettingsDirectory.Probe(path));

        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "ready"));
        await sink.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal(blockPortableLogs ? root.PortableSettings : root.UserSettings, store.SettingsPath);
        Assert.True(File.Exists(Path.Combine(blockPortableLogs ? root.User : root.Executable, "logs", "lv6-remark-20261203.log")));
    }

    [Fact]
    public async Task FileLog_FallsBackWhenPortableFileCannotBeOpened()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(root.Executable, "logs", "lv6-remark-20261203.log"));
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock());

        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "fallback"));
        await sink.FlushAsync(TestContext.Current.CancellationToken);

        var userLog = Path.Combine(root.User, "logs", "lv6-remark-20261203.log");
        Assert.Contains("fallback", File.ReadAllText(userLog));
    }

    [Fact]
    public async Task FileLog_BothUnwritableWarnsOnceAndKeepsRunning()
    {
        using var root = new TemporaryDirectory();
        var notices = new ConcurrentQueue<string>();
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", notices.Enqueue,
            probe: _ => new UnauthorizedAccessException());

        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "first"));
        sink.Report(new EditorDiagnosticEvent(EditorDiagnosticLevel.Error, "test", "second"));
        await sink.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal("无法写入日志，请检查目录权限。", Assert.Single(notices));
    }

    [Theory]
    [InlineData(EditorLogLevel.Error, 1)]
    [InlineData(EditorLogLevel.Information, 3)]
    [InlineData(EditorLogLevel.Debug, 4)]
    public async Task FileLogFiltersAndOnlyBuildsEnabledRecords(EditorLogLevel level, int expected)
    {
        using var root = new TemporaryDirectory();
        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock());
        Assert.Equal(EditorLogLevel.Error, sink.LogLevel);
        sink.LogLevel = level;
        int messages = 0;
        int contexts = 0;
        using (DiagnosticsSinkScope.Install(sink))
        {
            foreach (var item in Enum.GetValues<EditorDiagnosticLevel>())
            {
                EditorDiagnostics.Report(item, "test", () =>
                {
                    messages++;
                    return item.ToString();
                }, () =>
                {
                    contexts++;
                    return new EditorOperationContext("log-level");
                });
            }
        }

        await sink.FlushAsync(TestContext.Current.CancellationToken);
        var path = Path.Combine(root.Executable, "logs", "lv6-remark-20261203.log");
        var actual = File.ReadLines(path).Select(line =>
        {
            using var json = JsonDocument.Parse(line);
            return Enum.Parse<EditorDiagnosticLevel>(json.RootElement.GetProperty("level").GetString()!);
        });
        Assert.Equal(Enum.GetValues<EditorDiagnosticLevel>().Where(sink.IsEnabled), actual);
        Assert.Equal(expected, messages);
        Assert.Equal(expected, contexts);
    }

    [Fact]
    public async Task FileLogPrunesAtStartupEvenWithoutEvents()
    {
        using var root = new TemporaryDirectory();
        var directory = Directory.CreateDirectory(Path.Combine(root.Executable, "logs")).FullName;
        string[] names = ["lv6-remark-20261119.log", "lv6-remark-20261120.log", "lv6-remark-20261203.log",
            "lv6-remark-20261199.log", "other-20261119.log"];
        foreach (string name in names)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, "现有记录");
            File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        }

        await using var sink = new FileEditorDiagnosticsSink(root.Executable, root.User, "1.2.3", clock: new TestClock());
        await sink.FlushAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(Path.Combine(directory, names[0])));
        Assert.All(names.Skip(1), name => Assert.True(File.Exists(Path.Combine(directory, name))));
    }

    [AvaloniaFact]
    public void EditorActionObserverReportsEachCommittedEditAndHistoryMove()
    {
        using var files = new BrowserTestFiles();
        string path = files.Add("编辑样图.png");
        var session = new ImageSessionService();
        var window = new EditorWindow();
        var records = new List<EditorDiagnosticEvent>();
        try
        {
            window.Show();
            window.LoadImage(EditorCoreTests.CreateSource());
            var workspace = window.Workspace;
            var core = workspace.EditorCore;
            using var diagnosticsScope = DiagnosticsSinkScope.Install(records.Add);
            EditorDiagnostics.ObserveEditorActions(workspace, window.Model, session);
            session.BeginOpen(path);
            session.Install(new SessionDocument(path, false, false, false, SessionFileStamp.Read(path)),
                EntryOrigin.Browser, core.Revision);

            var annotation = new RectangleAnnotation();
            core.AddAnnotation(annotation);
            core.ToggleAnnotationVisibility(annotation);
            core.RemoveAnnotation(annotation);
            core.Undo();
            core.Redo();

            Assert.Equal(new[] { "add", "edit", "remove", "undo", "redo" },
                records.Where(item => item.Source == nameof(EditorView) &&
                        item.Operation?.Result is "add" or "edit" or "remove" or "undo" or "redo")
                    .Select(item => item.Operation!.Result));
            Assert.All(records.Where(item => item.Source == nameof(EditorView)),
                item => Assert.Equal(path, item.Operation!.DocumentPath));
        }
        finally
        {
            window.CloseAfterApproval();
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override TimeZoneInfo LocalTimeZone { get; } =
            TimeZoneInfo.CreateCustomTimeZone("test-local", TimeSpan.FromHours(8), "test-local", "test-local");
    }
}
