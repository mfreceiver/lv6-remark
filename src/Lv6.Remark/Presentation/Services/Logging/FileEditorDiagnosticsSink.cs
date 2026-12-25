using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services.Logging;

/// <summary>将诊断写入可按操作标识检索的 UTF-8 滚动日志。</summary>
public sealed class FileEditorDiagnosticsSink : IEditorDiagnosticsSink, IAsyncDisposable
{
    private const string LogPrefix = ProductInfo.TechnicalName + "-";
    private const int RetentionDays = 14;
    internal const long MaxDailyBytes = 32 * 1024 * 1024;
    internal const long ReservedErrorBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _userDirectory;
    private readonly string _version;
    private readonly Action<string>? _notify;
    private readonly TimeProvider _clock;
    private readonly Channel<LogEntry> _queue;
    private readonly Task _writer;
    private string? _directory;
    private DateOnly? _lastPruneDate;
    private string? _lastWrittenFile;
    private volatile EditorLogLevel _logLevel;
    private bool _warningShown;

    /// <summary>使用应用版本和宿主提示回调创建文件日志。</summary>
    /// <param name="version">写入每条记录的应用版本。</param>
    /// <param name="notify">接收中文提示。回调可来自后台线程，由宿主调度到界面。</param>
    public FileEditorDiagnosticsSink(string version, Action<string>? notify = null)
        : this(AppContext.BaseDirectory, SettingsDirectory.UserRoot, version, notify)
    {
    }

    internal FileEditorDiagnosticsSink(string executableDirectory, string userDirectory, string version,
        Action<string>? notify = null, TimeProvider? clock = null, Func<string, Exception?>? probe = null)
    {
        _userDirectory = Path.Combine(userDirectory, "logs");
        _version = version;
        _notify = notify;
        _clock = clock ?? TimeProvider.System;

        probe ??= SettingsDirectory.Probe;
        string portable = Path.Combine(executableDirectory, "logs");
        if (probe(portable) is null)
            _directory = portable;
        else if (probe(_userDirectory) is null)
            _directory = _userDirectory;
        else
            WarnOnce();

        _queue = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions { SingleReader = true });
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>后续操作使用的日志等级。</summary>
    public EditorLogLevel LogLevel
    {
        get => _logLevel;
        set => _logLevel = SettingValue.Enum(value, EditorLogLevel.Error);
    }

    /// <summary>按当前设置筛选错误、关键操作和逐次调试事件。</summary>
    public bool IsEnabled(EditorDiagnosticLevel level) => level switch
    {
        EditorDiagnosticLevel.Error => true,
        EditorDiagnosticLevel.Information or EditorDiagnosticLevel.Warning => LogLevel != EditorLogLevel.Error,
        EditorDiagnosticLevel.Debug => LogLevel == EditorLogLevel.Debug,
        _ => false
    };

    /// <summary>按操作发生的本地日期将启用的日志入队。</summary>
    public void Report(EditorDiagnosticEvent diagnosticEvent)
    {
        if (!IsEnabled(diagnosticEvent.Level))
            return;

        var time = _clock.GetUtcNow();
        _queue.Writer.TryWrite(new LogEntry(diagnosticEvent, null, time, GetLocalDate(time)));
    }

    private DateOnly GetLocalDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).DateTime);

    /// <summary>等待已入队的日志写出并尽力刷盘。</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await _queue.Writer.WriteAsync(new LogEntry(null, completion), ct).ConfigureAwait(false);
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            await _writer.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>关闭队列，等待剩余日志写出并尽力刷盘。</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }

    private async Task WriteLoopAsync()
    {
        WriteWithFallback(directory => Prune(directory, GetLocalDate(_clock.GetUtcNow())));
        await foreach (var item in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (item.Event is { } diagnosticEvent)
                WriteWithFallback(path => Append(path, diagnosticEvent, item.Time, item.Date));
            else
            {
                WriteWithFallback(FlushFile);
                item.Completion!.SetResult();
            }
        }

        WriteWithFallback(FlushFile);
    }

    private void WriteWithFallback(Action<string> write)
    {
        while (_directory is { } directory)
        {
            try
            {
                write(directory);
                return;
            }
            catch (Exception ex) when (SettingsDirectory.IsFileError(ex))
            {
                _lastPruneDate = null;
                _lastWrittenFile = null;
                _directory = null;
                if (directory != _userDirectory && SettingsDirectory.Probe(_userDirectory) is null)
                    _directory = _userDirectory;
            }
        }

        WarnOnce();
    }

    private void Append(string directory, EditorDiagnosticEvent diagnosticEvent, DateTimeOffset time, DateOnly date)
    {
        Prune(directory, GetLocalDate(_clock.GetUtcNow()));

        bool isError = diagnosticEvent.Level == EditorDiagnosticLevel.Error;
        long limit = isError ? MaxDailyBytes : MaxDailyBytes - ReservedErrorBytes;
        string path = Path.Combine(directory, LogPrefix + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        if (stream.Length >= limit)
            return;

        var operation = diagnosticEvent.Operation;
        var line = new DiagnosticLine(time, _version, diagnosticEvent.Level.ToString(),
            diagnosticEvent.Source, diagnosticEvent.Message, operation?.OperationId, operation?.Result,
            operation?.DocumentPath, operation?.TargetPath, operation?.FailureStage, diagnosticEvent.ExceptionType,
            LimitExceptionText(diagnosticEvent.ExceptionStackTrace),
            operation?.Capture is null ? null : LimitExceptionText(diagnosticEvent.ExceptionMessage),
            operation?.Capture is null ? null : DescribeInnerException(diagnosticEvent.InnerException),
            operation?.Capture);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(line, JsonOptions);
        if (json.Length + 1L > limit - stream.Length)
            return;

        stream.Write(json);
        stream.WriteByte((byte)'\n');
        if (isError)
            stream.Flush(flushToDisk: true);
        _lastWrittenFile = path;
    }

    private void Prune(string directory, DateOnly today)
    {
        if (today == _lastPruneDate || !Directory.Exists(directory))
            return;

        var cutoff = today.AddDays(1 - RetentionDays);
        foreach (string path in Directory.EnumerateFiles(directory, LogPrefix + "*.log"))
        {
            // 仅清理本应用的合法日期日志。
            var name = Path.GetFileNameWithoutExtension(path).AsSpan(LogPrefix.Length);
            if (DateOnly.TryParseExact(name, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                date < cutoff)
            {
                SettingsDirectory.TryDelete(path);
            }
        }
        _lastPruneDate = today;
    }

    private void FlushFile(string directory)
    {
        if (_lastWrittenFile is { } path && File.Exists(path))
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.Flush(flushToDisk: true);
        }
    }

    private void WarnOnce()
    {
        if (_warningShown)
            return;

        _warningShown = true;
        SettingsDirectory.Notify(_notify, Strings.Diagnostics_LogUnavailable);
    }

    private sealed record LogEntry(EditorDiagnosticEvent? Event, TaskCompletionSource? Completion,
        DateTimeOffset Time = default, DateOnly Date = default);
    private sealed record DiagnosticLine(DateTimeOffset Time, string Version, string Level, string Source,
        string Message, string? OperationId, string? Result, string? DocumentPath, string? TargetPath,
        string? FailureStage, string? ExceptionType, string? ExceptionStackTrace, string? ExceptionMessage,
        InnerExceptionLine? InnerException, CaptureDiagnosticContext? Capture);

    private sealed record InnerExceptionLine(string? Type, string? Message, InnerExceptionLine? InnerException);

    private static string? LimitExceptionText(string? value) =>
        value?.Length > 4096 ? value[..4096] + "…" : value;

    private static InnerExceptionLine? DescribeInnerException(Exception? exception, int remaining = 4) =>
        exception is null || remaining == 0 ? null :
            new InnerExceptionLine(exception.GetType().FullName, LimitExceptionText(exception.Message),
                DescribeInnerException(exception.InnerException, remaining - 1));
}
