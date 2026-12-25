using System.Diagnostics;
using System.Globalization;
using System.Text;
using Lv6.Remark.Hosting;

namespace Lv6.Remark.Presentation.Services;

internal interface ISaveFileSystem
{
    FileStamp? GetStamp(string path);
    Stream CreateTemp(string path);
    Stream OpenRead(string path);
    void FlushToDisk(Stream stream);
    void MoveNew(string temporary, string target);
    void Replace(string temporary, string target);
    void Delete(string path);
}

internal sealed class SaveFileSystem : ISaveFileSystem
{
    public FileStamp? GetStamp(string path)
    {
        var file = new FileInfo(path);
        try
        {
            return new FileStamp(file.Length, file.LastWriteTimeUtc);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public Stream CreateTemp(string path) => new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    public Stream OpenRead(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    public void FlushToDisk(Stream stream) => ((FileStream)stream).Flush(flushToDisk: true);
    public void MoveNew(string temporary, string target) => File.Move(temporary, target, overwrite: false);
    public void Replace(string temporary, string target) => File.Replace(temporary, target, destinationBackupFileName: null);
    public void Delete(string path) => File.Delete(path);
}

internal enum SaveFileStage { Create, Encode, Verify, Commit, Conflict, Revision }

internal sealed class SaveFileException(SaveFileStage stage, Exception? inner = null)
    : IOException(stage.ToString(), inner)
{
    public SaveFileStage Stage { get; } = stage;
}

/// <summary>一次保存内的检查点，按发生顺序排列；相邻检查点之差即该阶段耗时。</summary>
internal enum SaveMark
{
    /// <summary>目标已确定，开始捕获。</summary>
    Started,

    /// <summary>捕获器交出快照。</summary>
    Captured,

    /// <summary>临时文件已创建。</summary>
    Opened,

    /// <summary>轨迹与缩略图已就绪。</summary>
    Thumbnail,

    /// <summary>预期清单已计算。</summary>
    Manifest,

    /// <summary>临时文件编码完成。</summary>
    Encoded,

    /// <summary>临时文件已刷盘并关闭。</summary>
    Flushed,

    /// <summary>临时文件回读校验通过。</summary>
    Verified,

    /// <summary>文档修订检查通过。</summary>
    RevisionChecked,

    /// <summary>目标文件戳与受保护路径检查通过。</summary>
    ConflictChecked,

    /// <summary>临时文件已原子替换目标。</summary>
    Committed,

    /// <summary>操作结束（成功、失败或取消）。</summary>
    Finished
}

/// <summary>捕获器交出快照前的内部各阶段耗时。</summary>
internal readonly record struct CaptureStageTiming(TimeSpan ActiveEdit, TimeSpan Trace, TimeSpan Build,
    TimeSpan Render, TimeSpan Convert);

/// <summary>由支持分段计时的捕获器实现，保存服务在每次捕获后读取。</summary>
internal interface ICaptureStageTiming
{
    /// <summary>最近一次成功捕获的各阶段耗时；平坦只读会话不经过轨迹与合成，各项为零。</summary>
    CaptureStageTiming LastCapture { get; }
}

/// <summary>
/// 一次保存操作的分段计时。只记录单调时钟时间戳，不改变保存、取消或提交的结果；
/// 诊断文本只在接收端启用调试级别时生成，且不含文档、批注与目标路径。
/// </summary>
internal sealed class SaveStageClock
{
    private static readonly (SaveMark End, string Name)[] Stages =
    [
        (SaveMark.Captured, "捕获"),
        (SaveMark.Opened, "准备"),
        (SaveMark.Thumbnail, "轨迹与缩略图"),
        (SaveMark.Manifest, "清单"),
        (SaveMark.Encoded, "编码"),
        (SaveMark.Flushed, "刷盘"),
        (SaveMark.Verified, "回读"),
        (SaveMark.RevisionChecked, "修订检查"),
        (SaveMark.ConflictChecked, "冲突检查"),
        (SaveMark.Committed, "提交"),
        (SaveMark.Finished, "提交后通知")
    ];

    private readonly long[] _stamps = new long[(int)SaveMark.Finished + 1];

    internal SaveStageClock() => OperationId = Guid.NewGuid().ToString("N");

    /// <summary>关联同一次保存的结果事件与计时事件。</summary>
    internal string OperationId { get; }

    /// <summary>捕获器交出的捕获内部各阶段耗时；捕获器不支持分段计时或未经过时为零。</summary>
    internal CaptureStageTiming Capture { get; set; }

    /// <summary>失败或取消时记录的阶段，与结果事件中的阶段一致。</summary>
    internal string? FailureStage { get; set; }

    /// <summary>是否已开始捕获或写出；只询问了目标（如另存为对话框）时为否。</summary>
    internal bool Started => _stamps[(int)SaveMark.Started] != 0;

    /// <summary>尚未完成的阶段名称；全部完成时为空。</summary>
    internal string? PendingStage
    {
        get
        {
            foreach (var (end, name) in Stages)
            {
                if (Applies(end) && _stamps[(int)end] == 0)
                    return name;
            }

            return null;
        }
    }

    private bool _captures;
    private bool _project;

    internal void Start(SaveFormat format, bool captures)
    {
        _captures = captures;
        _project = format == SaveFormat.Ftif;
        Mark(SaveMark.Started);
    }

    private bool Applies(SaveMark mark) => mark switch
    {
        SaveMark.Captured => _captures,
        SaveMark.Thumbnail or SaveMark.Manifest => _project,
        _ => true
    };

    internal void Mark(SaveMark mark) => _stamps[(int)mark] = Stopwatch.GetTimestamp();

    /// <summary>生成分段耗时说明；失败或取消时标明中断所处的阶段。</summary>
    internal string Describe(SaveOutcome outcome)
    {
        long started = _stamps[(int)SaveMark.Started];
        long finished = _stamps[(int)SaveMark.Finished];
        bool succeeded = outcome is SaveOutcome.Committed or SaveOutcome.ExportedOnly;
        var text = new StringBuilder(192);
        text.Append("保存分段耗时（毫秒）：");
        long previous = started;
        bool first = true;
        foreach (var (end, name) in Stages)
        {
            if (!Applies(end))
                continue;
            long stamp = _stamps[(int)end];
            if (stamp == 0)
            {
                if (!succeeded)
                    break;

                // 成功路径上不适用的阶段（如平面导出没有缩略图与清单）跳过，耗时并入下一阶段。
                continue;
            }

            if (end == SaveMark.Finished && !succeeded)
                break;

            if (!first)
                text.Append('，');

            first = false;
            text.Append(name).Append('=').Append(Format(previous, stamp));
            if (end == SaveMark.Captured)
                DescribeCapture(text);
            previous = stamp;
        }

        if (!first)
            text.Append('；');
        if (succeeded)
        {
            text.Append("总计=").Append(Format(started, finished));
        }
        else
        {
            text.Append(outcome is SaveOutcome.Cancelled ? "已取消于「" : "失败于「")
                .Append(PendingStage ?? "收尾").Append("」，至中断=").Append(Format(started, finished));
        }

        return text.ToString();
    }

    private void DescribeCapture(StringBuilder text)
    {
        if (Capture == default)
            return;

        text.Append('〔').Append("提交编辑=").Append(Format(Capture.ActiveEdit))
            .Append("，轨迹=").Append(Format(Capture.Trace))
            .Append("，合成=").Append(Format(Capture.Build + Capture.Render + Capture.Convert))
            .Append("（构建=").Append(Format(Capture.Build))
            .Append("，渲染=").Append(Format(Capture.Render))
            .Append("，转换=").Append(Format(Capture.Convert)).Append("）〕");
    }

    private static string Format(TimeSpan value) => value.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture);

    private static string Format(long from, long to) => Format(Stopwatch.GetElapsedTime(from, to));
}

internal sealed class SaveFileTransaction(ISaveFileSystem files)
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly Dictionary<string, TargetVersion> TargetVersions = new(PathComparer);

    public static TargetReservation Reserve(string target)
    {
        lock (TargetVersions)
        {
            if (!TargetVersions.TryGetValue(target, out var version))
            {
                version = new TargetVersion();
                TargetVersions.Add(target, version);
            }
            version.Users++;
            return new TargetReservation(target, version);
        }
    }

    public async Task<FileStamp> WriteAsync(TargetReservation reservation, FileStamp? expected, Action<Stream> encode,
        Action<Stream> verify, Func<bool> isCurrent, CancellationToken ct, Action? validateBeforeCommit = null,
        SaveStageClock? clock = null)
    {
        string target = reservation.Path;
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        string cleanupTemporary = temporary;
        bool ownsTemporary = false;
        try
        {
            var stamp = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var stage = SaveFileStage.Create;
                try
                {
                    using (var output = files.CreateTemp(temporary))
                    {
                        ownsTemporary = true;
                        cleanupTemporary = CompositeExporter.ResolveFilePath(temporary);
                        stage = SaveFileStage.Encode;
                        clock?.Mark(SaveMark.Opened);
                        encode(output);
                        ct.ThrowIfCancellationRequested();
                        clock?.Mark(SaveMark.Encoded);
                        files.FlushToDisk(output);
                    }
                    clock?.Mark(SaveMark.Flushed);
                    stage = SaveFileStage.Verify;
                    using (var input = files.OpenRead(temporary))
                        verify(input);
                    clock?.Mark(SaveMark.Verified);

                    return files.GetStamp(temporary) ?? throw new IOException("临时文件已消失。");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new SaveFileException(stage, ex);
                }
            }, ct);

            ct.ThrowIfCancellationRequested();
            if (!isCurrent())
                throw new SaveFileException(SaveFileStage.Revision);
            clock?.Mark(SaveMark.RevisionChecked);

            await Task.Run(() => reservation.Commit(() =>
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (files.GetStamp(target) != expected)
                        throw new SaveFileException(SaveFileStage.Conflict);

                    validateBeforeCommit?.Invoke();
                    clock?.Mark(SaveMark.ConflictChecked);

                    ct.ThrowIfCancellationRequested();
                    if (expected is null)
                        files.MoveNew(temporary, target);
                    else
                        files.Replace(temporary, target);
                    clock?.Mark(SaveMark.Committed);
                }
                catch (IOException ex) when (ex is not SaveFileException && TargetChanged(target, expected))
                {
                    throw new SaveFileException(SaveFileStage.Conflict, ex);
                }
                catch (Exception ex) when (ex is not (SaveFileException or OperationCanceledException))
                {
                    throw new SaveFileException(SaveFileStage.Commit, ex);
                }
                ownsTemporary = false;
                try
                {
                    stamp = files.GetStamp(target) ?? stamp;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 文件已提交，仍可使用已验证临时文件的文件戳。
                    EditorServices.ReportWarning(nameof(SaveFileTransaction), $"无法读取已提交文件“{target}”的状态。", ex);
                }
            }), ct);

            return stamp;
        }
        finally
        {
            if (ownsTemporary)
            {
                await Task.Run(() =>
                {
                    try { files.Delete(cleanupTemporary); }
                    catch (Exception ex)
                    {
                        EditorServices.ReportWarning(nameof(SaveFileTransaction), $"无法清理临时文件“{cleanupTemporary}”。", ex);
                    }
                });
            }
        }
    }

    // 除磁盘文件戳外，记录同一进程内并发提交，覆盖同长度、同时间戳的极短间隔写入。
    internal sealed class TargetVersion
    {
        public int Users;
        public long Commits;
    }

    internal sealed class TargetReservation(string path, TargetVersion version) : IDisposable
    {
        private readonly long _confirmed = Volatile.Read(ref version.Commits);
        private bool _disposed;

        public string Path { get; } = path;

        public void Commit(Action write)
        {
            lock (version)
            {
                if (version.Commits != _confirmed)
                    throw new SaveFileException(SaveFileStage.Conflict);
                write();
                Volatile.Write(ref version.Commits, version.Commits + 1);
            }
        }

        public void Dispose()
        {
            lock (TargetVersions)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (--version.Users == 0)
                    TargetVersions.Remove(Path);
            }
        }
    }

    private bool TargetChanged(string target, FileStamp? expected)
    {
        try { return files.GetStamp(target) != expected; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
