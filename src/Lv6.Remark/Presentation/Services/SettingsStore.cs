using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;

[assembly: InternalsVisibleTo("Lv6.Remark.Tests")]

namespace Lv6.Remark.Presentation.Services;

/// <summary>读写应用配置快照。</summary>
public interface ISettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken ct);
    Task SaveAsync(AppSettings snapshot, CancellationToken ct);
}

/// <summary>按启动时选定的位置读取设置，并合并、原子提交连续变更。</summary>
public sealed class SettingsStore : ISettingsStore
{
    private const string SaveFailed = "无法保存设置，本次修改仅在当前会话生效。";
    private const string BackupFailed = "设置文件无法读取，且无法备份。本次使用默认设置。";
    private const string FutureSchema = "设置版本过高，本次使用默认设置，原设置文件将保留。";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new SettingsEnumConverter() }
    };

    private readonly Action<string>? _notify;
    private readonly Action<string, string, bool> _move;
    private readonly SemaphoreSlim _access = new(1);
    private readonly object _queueLock = new();
    private PendingSave? _pendingSave;
    private bool _saveWorkerRunning;
    private bool _loaded;
    private bool _protectOriginal;
    private bool _saveWarningShown;

    /// <summary>使用可执行文件目录和当前用户的本地应用数据目录。</summary>
    /// <param name="notify">接收中文提示。回调可来自后台线程，由宿主调度到界面。</param>
    public SettingsStore(Action<string>? notify = null)
        : this(AppContext.BaseDirectory, SettingsDirectory.UserRoot, notify)
    {
    }

    internal SettingsStore(string executableDirectory, string userDirectory, Action<string>? notify = null,
        Func<string, Exception?>? probe = null, Action<string, string, bool>? move = null)
    {
        _notify = notify;
        _move = move ?? File.Move;
        probe ??= SettingsDirectory.Probe;

        string portable = Path.Combine(executableDirectory, "config");
        if (probe(portable) is not { } error)
        {
            SettingsPath = Path.Combine(portable, "settings.json");
            return;
        }

        SettingsPath = Path.Combine(userDirectory, "settings.json");
        Report("已回退到用户配置目录。" + error.Message, "probe", error, portable);
        if (probe(userDirectory) is { } userError)
            ReportSaveFailure(userError, "probe");
    }

    /// <summary>本次启动选定的配置文件路径。</summary>
    public string SettingsPath { get; }

    /// <summary>读取所选文件，应用默认值与 schema 迁移。</summary>
    public async Task<AppSettings> LoadAsync(CancellationToken ct)
    {
        await _access.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _access.Release();
        }
    }

    /// <summary>
    /// 提交快照。连续调用合并到最新快照，任务在提交完成后结束。
    /// 入队后的取消只停止调用方等待，已接受的设置仍会保存。
    /// 无法提交时任务返回文件异常，宿主仍可使用内存中的设置。
    /// </summary>
    public Task SaveAsync(AppSettings snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();

        lock (_queueLock)
        {
            var normalized = snapshot.Normalize();
            var completion = _pendingSave?.Completion ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingSave = new PendingSave(normalized, completion);
            if (!_saveWorkerRunning)
            {
                _saveWorkerRunning = true;
                _ = Task.Run(ProcessSavesAsync);
            }

            return completion.Task.WaitAsync(ct);
        }
    }

    private async Task ProcessSavesAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        while (true)
        {
            PendingSave save;
            lock (_queueLock)
            {
                if (_pendingSave is null)
                {
                    _saveWorkerRunning = false;
                    return;
                }

                save = _pendingSave;
                _pendingSave = null;
            }

            try
            {
                await _access.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_loaded)
                        await ReadAsync(CancellationToken.None).ConfigureAwait(false);

                    if (_protectOriginal)
                        throw new IOException("当前会话须保留原设置文件。");

                    await CommitAsync(save.Settings).ConfigureAwait(false);
                }
                finally
                {
                    _access.Release();
                }

                save.Completion.SetResult();
            }
            catch (Exception ex)
            {
                save.Completion.SetException(ex);
            }
        }
    }

    private async Task<AppSettings> ReadAsync(CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("设置根节点应为对象。");

            int version = ReadVersion(json.RootElement);
            if (version > AppSettings.CurrentSchemaVersion)
            {
                if (!_protectOriginal)
                    SettingsDirectory.Notify(_notify, FutureSchema);
                _protectOriginal = true;
                Report(FutureSchema, "schema");
                return new AppSettings();
            }

            return Migrate(json.RootElement, version).Normalize();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (JsonException ex) when (!_protectOriginal)
        {
            var defaults = new AppSettings();
            if (BackupCorruptSettings(ex))
            {
                try
                {
                    await CommitAsync(defaults).ConfigureAwait(false);
                }
                catch (Exception writeError) when (SettingsDirectory.IsFileError(writeError))
                {
                    // 坏件已保留在备份中，应用仍使用内存中的默认设置。
                }
            }

            return defaults;
        }
        catch (Exception ex) when (SettingsDirectory.IsFileError(ex) || ex is JsonException)
        {
            if (!_protectOriginal)
                SettingsDirectory.Notify(_notify, BackupFailed);
            _protectOriginal = true;
            Report(BackupFailed, "read", ex);
            return new AppSettings();
        }
        finally
        {
            // 取消或意外失败后，写入端仍须重新检查磁盘版本。
            if (!ct.IsCancellationRequested)
                _loaded = true;
        }
    }

    private static int ReadVersion(JsonElement root)
    {
        int version = 0;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)
                && (property.Value.ValueKind != JsonValueKind.Number
                    || !property.Value.TryGetInt32(out version) || version < 0))
                throw new JsonException("无效的设置版本。");
        }
        return version;
    }

    private static AppSettings Migrate(JsonElement root, int version)
    {
        // v0 是没有版本字段的初始布局，字段含义与 v1 相同。
        return version switch
        {
            0 or 1 => root.Deserialize<AppSettings>(JsonOptions) ?? throw new JsonException(),
            _ => throw new JsonException("无法迁移设置版本。")
        };
    }

    private bool BackupCorruptSettings(JsonException cause)
    {
        string directory = Path.GetDirectoryName(SettingsPath)!;
        string time = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
        string backup = Path.Combine(directory, $"settings.{time}.bak");
        try
        {
            _move(SettingsPath, backup, false);
        }
        catch (Exception ex) when (SettingsDirectory.IsFileError(ex))
        {
            _protectOriginal = true;
            Report(BackupFailed, "backup", ex);
            SettingsDirectory.Notify(_notify, BackupFailed);
            return false;
        }

        string message = $"设置文件损坏，已备份到“{backup}”。本次使用默认设置。";
        Report(message, "read", cause);
        SettingsDirectory.Notify(_notify, message);
        return true;
    }

    private async Task CommitAsync(AppSettings snapshot)
    {
        string directory = Path.GetDirectoryName(SettingsPath)!;
        string temporary = SettingsDirectory.TemporaryPath(directory, "settings");
        string stage = "write";
        try
        {
            Directory.CreateDirectory(directory);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            stage = "commit";
            _move(temporary, SettingsPath, true);
        }
        catch (Exception ex) when (SettingsDirectory.IsFileError(ex))
        {
            ReportSaveFailure(ex, stage);
            throw;
        }
        finally
        {
            SettingsDirectory.TryDelete(temporary);
        }
    }

    private void ReportSaveFailure(Exception error, string stage)
    {
        EditorDiagnostics.Report(EditorDiagnosticLevel.Error, nameof(SettingsStore),
            () => SaveFailed, () => new EditorOperationContext("settings", "failed", TargetPath: SettingsPath, FailureStage: stage), error);
        if (_saveWarningShown)
            return;

        _saveWarningShown = true;
        SettingsDirectory.Notify(_notify, SaveFailed);
    }

    private void Report(string message, string stage, Exception? error = null, string? target = null) =>
        EditorServices.ReportDiagnostic(EditorDiagnosticLevel.Warning, nameof(SettingsStore), message,
            new EditorOperationContext("settings", TargetPath: target ?? SettingsPath, FailureStage: stage), error);

    private sealed record PendingSave(AppSettings Settings, TaskCompletionSource Completion);

    private sealed class SettingsEnumConverter : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(EnumConverter<>).MakeGenericType(typeToConvert))!;
    }

    private sealed class EnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly T Unknown = (T)Enum.ToObject(typeof(T), -1);

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && Enum.TryParse(reader.GetString(), true, out T parsed))
                return parsed;
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int value))
                return (T)Enum.ToObject(typeof(T), value);

            reader.Skip();
            return Unknown;
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
