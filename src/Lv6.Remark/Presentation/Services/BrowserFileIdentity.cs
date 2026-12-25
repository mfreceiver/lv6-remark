using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lv6.Remark.Presentation.Services;

/// <summary>文件版本用于确认期复核。文件对象标识还可识别不同路径指向的同一文件。</summary>
internal readonly record struct BrowserFileVersion(SessionFileStamp Stamp, FileObjectId? Id)
{
    internal static BrowserFileVersion ReadHandle(SafeFileHandle handle) =>
        new(new SessionFileStamp(RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle)),
            FileObjectId.ReadHandle(handle));

    internal static BrowserFileVersion ReadRequired(string path, Func<string, FileObjectId?> readId)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var stamp = new SessionFileStamp(RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle));
        var id = readId == FileObjectId.Read ? FileObjectId.ReadHandle(handle) : readId(path);
        return new(stamp, id);
    }

    internal static BrowserFileVersion? Read(string path, Func<string, FileObjectId?> readId)
    {
        try { return ReadRequired(path, readId); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FileObjectId(ulong Volume, ulong Low, ulong High)
{
    // 仅比较卷标识以判断是否位于同一物理卷；本版外部传输统一执行复制。
    internal static bool OnSameVolume(FileObjectId? source, FileObjectId? directory) =>
        source is { } from && directory is { } to && from.Volume == to.Volume;

    internal static FileObjectId? Read(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // 只查询元数据，跟随重解析点，且允许原有句柄继续读、写、删除。
            using var handle = CreateFileW(path, 0x80 /* FILE_READ_ATTRIBUTES */, FileShare.ReadWrite | FileShare.Delete, 0,
                FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, 0);
            return ReadWindowsHandle(handle);
        }
        else if (OperatingSystem.IsLinux() && statx(-100 /* AT_FDCWD */, path, 0, 0x100 /* STATX_INO */, out var stat) == 0
                 && (stat.Mask & 0x100) != 0)
        {
            return new(((ulong)stat.DeviceMajor << 32) | stat.DeviceMinor, stat.Inode, 0);
        }
        return null;
    }

    internal static FileObjectId? ReadHandle(SafeFileHandle handle) =>
        OperatingSystem.IsWindows() ? ReadWindowsHandle(handle) : Read($"/proc/self/fd/{handle.DangerousGetHandle()}");

    internal static FileObjectId? ReadWindowsHandle(SafeFileHandle handle) =>
        !handle.IsInvalid && GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var id, 24) &&
        (id.Low != 0 || id.High != 0) ? id : null;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode creation, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        out FileObjectId info, uint size);

    // Linux statx 的固定 UAPI 布局。设备号与 inode 在绑定挂载下仍指向同一对象。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }

    [DllImport("libc")]
    private static extern int statx(int directory, string path, int flags, uint mask, out Statx stat);
}

/// <summary>路径存在性探测结果：只有明确不存在时才能回退父目录身份。</summary>
internal enum FilePresence
{
    Missing,
    Exists,
    Unknown
}

/// <summary>缺失的待打开文件也有位置：以最近可解析的父目录和剩余文件名为准。</summary>
internal readonly record struct BrowserFileLocation(FileObjectId? Id, string Suffix)
{
    internal static BrowserFileLocation Resolve(string path)
    {
        string full = Path.GetFullPath(path);
        if (FileObjectId.Read(full) is { } id) return new(id, string.Empty);

        var info = new FileInfo(full);
        var target = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
        if (target != null && !ImageSessionService.PathComparer.Equals(target.FullName, full))
            return Resolve(target.FullName);

        string? parent = Path.GetDirectoryName(full);
        if (parent is null) return new(null, full);
        var directory = Resolve(parent);
        return new(directory.Id, Path.Combine(directory.Suffix, info.Name));
    }

    /// <summary>
    /// 解析用于安全覆盖判断的物理文件身份：
    /// 只有确认路径不存在时才回退父目录 ID + 文件名；已存在但无法读取文件 ID 或存在性未知时返回 false。
    /// </summary>
    internal static bool TryResolveIdentity(
        string path,
        out BrowserFileLocation location,
        Func<string, FileObjectId?>? readId = null,
        Func<string, FilePresence>? probePresence = null)
    {
        string full = Path.GetFullPath(path);
        readId ??= FileObjectId.Read;
        probePresence ??= ProbePresence;

        if (readId(full) is { } id)
        {
            location = new BrowserFileLocation(id, string.Empty);
            return true;
        }

        var info = new FileInfo(full);
        if (info.LinkTarget is not null)
        {
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null || ImageSessionService.PathComparer.Equals(target.FullName, full))
            {
                location = default;
                return false;
            }

            return TryResolveIdentity(target.FullName, out location, readId, probePresence);
        }

        if (probePresence(full) != FilePresence.Missing)
        {
            location = default;
            return false;
        }

        string? parent = Path.GetDirectoryName(full);
        if (parent is null || !TryResolveIdentity(parent, out var directory, readId, probePresence) || directory.Id is null)
        {
            location = default;
            return false;
        }

        location = new BrowserFileLocation(directory.Id, Path.Combine(directory.Suffix, info.Name));
        return true;
    }

    internal static FilePresence ProbePresence(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return FilePresence.Exists;
        }
        catch (FileNotFoundException)
        {
            return FilePresence.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            string? parent = Path.GetDirectoryName(path);
            if (parent is null)
                return FilePresence.Unknown;

            return ProbePresence(parent) == FilePresence.Missing
                ? FilePresence.Missing
                : FilePresence.Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return FilePresence.Unknown;
        }
    }

    internal static bool SameFile(string first, string? second, Func<string, BrowserFileLocation>? locate = null)
    {
        if (second == null) return false;
        if (ImageSessionService.PathComparer.Equals(first, second)) return true;
        locate ??= Resolve;
        return locate(first).Matches(locate(second));
    }

    internal bool Matches(BrowserFileLocation other) =>
        Id == other.Id && ImageSessionService.PathComparer.Equals(Suffix, other.Suffix);

    internal static BrowserFileLocation Cached(string path, Dictionary<string, BrowserFileLocation> cache)
    {
        if (!cache.TryGetValue(path, out var location))
            cache[path] = location = Resolve(path);
        return location;
    }
}

/// <summary>一次外部拖动的源身份和当前目录的目标身份。解析失败也只在该条目的生命周期内缓存。</summary>
internal sealed class BrowserHoverCache(bool pathsOnly = false)
{
    private sealed class Entry(string path)
    {
        internal readonly Lazy<BrowserFileLocation> Location = new(() => BrowserFileLocation.Resolve(path),
            LazyThreadSafetyMode.None);
        internal bool Warned;
    }

    private readonly Dictionary<string, Entry> _sources = new(ImageSessionService.PathComparer);
    private readonly Dictionary<string, Entry> _targets = new(ImageSessionService.PathComparer);
    private string? _directory;
    internal CancellationToken Cancellation { get; init; }
    internal int Count => _sources.Count + _targets.Count;

    internal void EnterDirectory(string? directory)
    {
        if (ImageSessionService.PathComparer.Equals(_directory, directory)) return;
        _targets.Clear();
        _directory = directory;
    }

    internal bool SameFile(string source, string target)
    {
        if (pathsOnly) return ImageSessionService.PathComparer.Equals(source, target);
        var from = EntryFor(_sources, source);
        var to = EntryFor(_targets, target);
        return ImageSessionService.PathComparer.Equals(source, target) || from.Location.Value.Matches(to.Location.Value);
    }

    internal BrowserFileLocation? FindCandidate(string path) =>
        _sources.TryGetValue(path, out var entry) || _targets.TryGetValue(path, out entry) ? entry.Location.Value : null;

    internal bool FirstWarning(string source)
    {
        var entry = EntryFor(_sources, source);
        if (entry.Warned) return false;
        entry.Warned = true;
        return true;
    }

    private static Entry EntryFor(Dictionary<string, Entry> entries, string path)
    {
        if (!entries.TryGetValue(path, out var entry))
            entries.Add(path, entry = new(path));
        return entry;
    }
}
