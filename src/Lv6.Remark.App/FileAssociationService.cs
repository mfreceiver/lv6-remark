using System.Diagnostics.CodeAnalysis;
using Lv6.Remark.Localization;

namespace Lv6.Remark.App;

/// <summary>一种由本程序登记文件关联的格式：扩展名、专用 ProgId 与内嵌图标文件名。</summary>
internal sealed record AssociationFormat(string Extension, string ProgId, string IconFile);

/// <summary>读取注册表的视图：当前用户（HKCU）或系统合并视图（HKCR，HKCU 叠加 HKLM）。</summary>
internal enum AssociationHive
{
    User,
    Merged
}

internal enum AssociationValueKind
{
    String,
    None
}

/// <summary>文件关联登记读写注册表的最小抽象。写入只落在当前用户；读取路径相对于所选根键，HKCR 路径不含 Software\Classes 前缀。</summary>
internal interface IAssociationRegistry
{
    /// <summary>读取 <paramref name="name"/>（空串为默认值）；键或值不存在时返回 false。</summary>
    bool TryGetValue(AssociationHive hive, string keyPath, string name, [NotNullWhen(true)] out object? value);

    bool KeyExists(AssociationHive hive, string keyPath);

    /// <summary>当前用户下的键存在且既没有值也没有子键；键不存在时返回 false。</summary>
    bool IsEmpty(string keyPath);

    /// <summary>写入当前用户；键不存在时逐级创建。</summary>
    void SetValue(string keyPath, string name, object value, AssociationValueKind kind);

    /// <summary>删除当前用户下的值；值不存在时静默返回。</summary>
    void DeleteValue(string keyPath, string name);

    /// <summary>递归删除当前用户下的键；键不存在时静默返回。</summary>
    void DeleteKey(string keyPath);
}

internal enum AssociationState
{
    /// <summary>本程序没有登记过这种格式。</summary>
    NotRegistered,
    /// <summary>登记存在，但命令、图标或登记项与当前安装不一致。</summary>
    Outdated,
    /// <summary>命令、图标、打开方式与已注册应用都与当前安装一致。</summary>
    Registered
}

/// <summary>一种格式的登记现状。<see cref="EffectiveDefault"/> 是资源管理器实际采用的默认程序：null 表示尚未指定。</summary>
internal sealed record FormatAssociationStatus(
    AssociationFormat Format,
    AssociationState State,
    bool OpenWithListed,
    bool IsDefault,
    bool OtherAppIsDefault)
{
    internal bool IsCurrent => State == AssociationState.Registered;
}

internal sealed record AssociationStatus(IReadOnlyList<FormatAssociationStatus> Formats)
{
    internal bool IsCurrent => Formats.All(format => format.IsCurrent);
    internal bool HasAnyRegistration => Formats.Any(format => format.State != AssociationState.NotRegistered);
    internal bool OtherAppIsDefault => Formats.Any(format => format.OtherAppIsDefault);
}

/// <summary>一次登记或撤销写入了什么、哪里失败了；失败按项记录，其余项照常写入。</summary>
internal sealed record AssociationChangeSet(IReadOnlyList<string> Operations, IReadOnlyList<string> Failures)
{
    internal bool Success => Failures.Count == 0;
    internal bool Changed => Operations.Count > 0;
}

/// <summary>
/// 把 .ftif / .mtif 登记到当前用户的「打开方式」（D166）：专用 ProgId 带独立图标与打开命令，
/// 同时登记为「已注册的应用」，让 .ftif / .mtif 默认落到本程序。只写 HKCU，不需要管理员权限；
/// 用户在资源管理器里另行选择的默认程序（UserChoice）只在它指向「通过浏览选中本程序」这一
/// 失去图标的登记项、且本程序即将成为默认程序时才移除，其他程序的选择原样保留。
/// </summary>
internal sealed class FileAssociationService
{
    internal const string ClassesRoot = @"Software\Classes";
    internal const string FileExtsRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";
    internal const string RegisteredApplicationsPath = @"Software\RegisteredApplications";
    private const string UserChoiceValue = "ProgId";

    internal static readonly AssociationFormat Ftif = new(".ftif", "Lv6.Remark.Ftif", "file-ftif.ico");
    internal static readonly AssociationFormat Mtif = new(".mtif", "Lv6.Remark.Mtif", "file-mtif.ico");
    internal static IReadOnlyList<AssociationFormat> Formats { get; } = [Ftif, Mtif];

    private readonly IAssociationRegistry _registry;
    private readonly string _applicationName;
    private readonly string _displayName;
    private readonly string _description;
    private readonly Func<string, bool> _fileExists;
    private readonly string _iconDirectory;
    private readonly Action<string>? _installIcon;

    internal static string UserIconDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "lv6-remark", "icons");

    internal static void InstallIcon(string path)
    {
        using var icon = typeof(FileAssociationService).Assembly.GetManifestResourceStream(Path.GetFileName(path))
            ?? throw new IOException($"缺少图标文件：{path}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                icon.CopyTo(output);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <param name="applicationName">已注册应用的稳定技术名（lv6-remark），同时是 ProgId 与能力键的命名空间。</param>
    /// <param name="displayName">面向用户的程序名，用于「打开方式」列表与默认程序设置。</param>
    /// <param name="fileExists">判断关联图标是否存在；缺图标时整次登记失败，不写任何键。</param>
    /// <param name="iconDirectory">当前用户的关联图标目录。</param>
    /// <param name="installIcon">登记前将嵌入的图标写入目标路径。</param>
    internal FileAssociationService(IAssociationRegistry registry, string applicationName, string displayName,
        string description, Func<string, bool> fileExists, string iconDirectory, Action<string>? installIcon = null)
    {
        _registry = registry;
        _applicationName = applicationName;
        _displayName = displayName;
        _description = description;
        _fileExists = fileExists;
        _iconDirectory = iconDirectory;
        _installIcon = installIcon;
    }

    internal static string TypeNames(AssociationFormat format) => format == Ftif ? Strings.Association_FtifTypeName : Strings.Association_MtifTypeName;

    internal string CapabilitiesKey => $@"Software\{_applicationName}\Capabilities";

    /// <summary>用户在「打开方式 → 浏览」里直接选中本程序时，系统写入的 ProgId。</summary>
    internal static string BrowsedApplicationProgId(string exePath) => @"Applications\" + FileName(exePath);

    internal AssociationStatus Probe(string exePath)
    {
        string command = OpenCommand(exePath);
        string browsed = BrowsedApplicationProgId(exePath);
        bool registeredApp = _registry.TryGetValue(AssociationHive.User, RegisteredApplicationsPath, _applicationName, out object? cap)
            && Same(cap, CapabilitiesKey);
        var formats = new List<FormatAssociationStatus>();
        foreach (AssociationFormat format in Formats)
        {
            string icon = IconValue(format);
            string classKey = $@"{ClassesRoot}\{format.ProgId}";
            bool classExists = _registry.KeyExists(AssociationHive.User, classKey);
            bool openWith = _registry.TryGetValue(AssociationHive.User, $@"{ClassesRoot}\{format.Extension}\OpenWithProgids", format.ProgId, out _);
            bool capability = _registry.TryGetValue(AssociationHive.User, CapabilitiesKey + @"\FileAssociations", format.Extension, out object? progId)
                && Same(progId, format.ProgId);
            bool commandCurrent = _registry.TryGetValue(AssociationHive.Merged, format.ProgId + @"\shell\open\command", "", out object? cmd)
                && Same(cmd, command);
            bool iconCurrent = _registry.TryGetValue(AssociationHive.Merged, format.ProgId + @"\DefaultIcon", "", out object? ico)
                && Same(ico, icon) && _fileExists(IconPath(format));
            bool touched = classExists || openWith || capability;
            AssociationState state = !touched ? AssociationState.NotRegistered
                : commandCurrent && iconCurrent && openWith && capability && registeredApp ? AssociationState.Registered
                : AssociationState.Outdated;
            string? effective = EffectiveDefault(format);
            bool isDefault = Same(effective, format.ProgId);
            bool other = !isDefault && effective is not null && !Same(effective, browsed);
            formats.Add(new FormatAssociationStatus(format, state, openWith, isDefault, other));
        }
        return new AssociationStatus(formats);
    }

    internal AssociationChangeSet Register(string exePath)
    {
        var operations = new List<string>();
        var failures = new List<string>();
        foreach (AssociationFormat format in Formats)
        {
            string iconPath = IconPath(format);
            try
            {
                _installIcon?.Invoke(iconPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"{iconPath}：{ex.Message}");
                continue;
            }
            if (!_fileExists(iconPath))
            {
                failures.Add($"缺少图标文件：{iconPath}");
            }
        }
        if (failures.Count > 0)
        {
            return new AssociationChangeSet([], failures);
        }

        string command = OpenCommand(exePath);
        string browsed = BrowsedApplicationProgId(exePath);
        foreach (AssociationFormat format in Formats)
        {
            string classKey = $@"{ClassesRoot}\{format.ProgId}";
            string typeName = TypeNames(format);
            Write(classKey, "", typeName, operations, failures);
            Write(classKey, "FriendlyTypeName", typeName, operations, failures);
            Write(classKey + @"\DefaultIcon", "", IconValue(format), operations, failures);
            Write(classKey + @"\shell\open", "FriendlyAppName", _displayName, operations, failures);
            Write(classKey + @"\shell\open\command", "", command, operations, failures);
            Write($@"{ClassesRoot}\{format.Extension}\OpenWithProgids", format.ProgId, Array.Empty<byte>(), operations, failures, AssociationValueKind.None);

            // 默认程序只在尚未指定或已属于本程序时才写；别的程序登记的默认值原样保留。
            string extKey = $@"{ClassesRoot}\{format.Extension}";
            string? effective = EffectiveDefault(format);
            if (string.IsNullOrEmpty(effective) || Same(effective, format.ProgId))
            {
                Write(extKey, "", format.ProgId, operations, failures);
            }

            // 「打开方式 → 浏览 → 选本程序」留下的是 Applications\lv6-remark.exe，它没有专用图标；
            // 本程序即将成为默认程序时才清掉这条选择，让资源管理器改用带图标的 ProgId。
            string userChoiceKey = $@"{FileExtsRoot}\{format.Extension}\UserChoice";
            if (_registry.TryGetValue(AssociationHive.User, userChoiceKey, UserChoiceValue, out object? choice)
                && Same(choice, browsed)
                && Same(EffectiveDefault(format), format.ProgId))
            {
                DeleteKey(userChoiceKey, operations, failures);
            }
        }

        Write(CapabilitiesKey, "ApplicationName", _displayName, operations, failures);
        Write(CapabilitiesKey, "ApplicationDescription", _description, operations, failures);
        foreach (AssociationFormat format in Formats)
        {
            Write(CapabilitiesKey + @"\FileAssociations", format.Extension, format.ProgId, operations, failures);
        }
        Write(RegisteredApplicationsPath, _applicationName, CapabilitiesKey, operations, failures);
        // 写完回读自检：值写进去了却读不回同一状态（例如 REG_NONE 空值被当成不存在）要当场记失败，不能让界面显示「需要修复」却查不出原因。
        if (failures.Count == 0)
        {
            Verify(exePath, AssociationState.Registered, "登记后", failures);
        }
        return new AssociationChangeSet(operations, failures);
    }

    internal AssociationChangeSet Unregister(string exePath)
    {
        var operations = new List<string>();
        var failures = new List<string>();
        string browsed = BrowsedApplicationProgId(exePath);
        foreach (AssociationFormat format in Formats)
        {
            DeleteKey($@"{ClassesRoot}\{format.ProgId}", operations, failures);
            string openWithKey = $@"{ClassesRoot}\{format.Extension}\OpenWithProgids";
            if (DeleteValue(openWithKey, format.ProgId, operations, failures))
            {
                // 本程序是这条「打开方式」的唯一登记者时连空键一起清掉；别的程序登记的值仍在时保留键。
                DeleteEmptyKey(openWithKey, operations, failures);
            }
            if (_registry.TryGetValue(AssociationHive.User, $@"{ClassesRoot}\{format.Extension}", "", out object? own) && Same(own, format.ProgId))
            {
                DeleteValue($@"{ClassesRoot}\{format.Extension}", "", operations, failures);
            }
            // 指向本程序的默认程序选择一并清掉，否则资源管理器会拿着一个已不存在的 ProgId 弹「如何打开」。
            string userChoiceKey = $@"{FileExtsRoot}\{format.Extension}\UserChoice";
            if (_registry.TryGetValue(AssociationHive.User, userChoiceKey, UserChoiceValue, out object? choice)
                && (Same(choice, format.ProgId) || Same(choice, browsed)))
            {
                DeleteKey(userChoiceKey, operations, failures);
            }
        }
        DeleteKey(CapabilitiesKey, operations, failures);
        DeleteValue(RegisteredApplicationsPath, _applicationName, operations, failures);
        if (failures.Count == 0)
        {
            Verify(exePath, AssociationState.NotRegistered, "撤销后", failures);
        }
        return new AssociationChangeSet(operations, failures);
    }

    // 回读自检：逐格式核对 Probe 的状态，与预期不符记成一条失败，由调用方按失败处理（脚本退出 1、界面显示原因）。
    private void Verify(string exePath, AssociationState expected, string stage, List<string> failures)
    {
        foreach (FormatAssociationStatus format in Probe(exePath).Formats)
        {
            if (format.State != expected)
            {
                failures.Add($"{stage}回读 {format.Format.Extension} 的登记状态为 {format.State}，预期 {expected}");
            }
        }
    }

    private void DeleteEmptyKey(string keyPath, List<string> operations, List<string> failures)
    {
        try
        {
            if (_registry.IsEmpty(keyPath))
            {
                _registry.DeleteKey(keyPath);
                operations.Add(keyPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            failures.Add($"{keyPath}：{ex.Message}");
        }
    }

    private string? EffectiveDefault(AssociationFormat format) =>
        _registry.TryGetValue(AssociationHive.Merged, format.Extension, "", out object? value)
            && value is string text && text.Length > 0 ? text : null;

    private void Write(string keyPath, string name, object value, List<string> operations, List<string> failures,
        AssociationValueKind kind = AssociationValueKind.String)
    {
        try
        {
            if (_registry.TryGetValue(AssociationHive.User, keyPath, name, out object? current)
                && ((kind == AssociationValueKind.None && current is byte[] bytes && bytes.Length == 0)
                    || Same(current, value)))
            {
                return;
            }
            _registry.SetValue(keyPath, name, value, kind);
            operations.Add($"{keyPath}\\{name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            failures.Add($"{keyPath}\\{name}：{ex.Message}");
        }
    }

    private bool DeleteValue(string keyPath, string name, List<string> operations, List<string> failures)
    {
        try
        {
            if (_registry.TryGetValue(AssociationHive.User, keyPath, name, out _))
            {
                _registry.DeleteValue(keyPath, name);
                operations.Add($"{keyPath}\\{name}");
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            failures.Add($"{keyPath}\\{name}：{ex.Message}");
        }
        return false;
    }

    private void DeleteKey(string keyPath, List<string> operations, List<string> failures)
    {
        try
        {
            if (_registry.KeyExists(AssociationHive.User, keyPath))
            {
                _registry.DeleteKey(keyPath);
                operations.Add(keyPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            failures.Add($"{keyPath}：{ex.Message}");
        }
    }

    private string IconPath(AssociationFormat format) => Path.Combine(_iconDirectory, format.IconFile);

    private static string FileName(string exePath)
    {
        int cut = exePath.LastIndexOfAny(['\\', '/']);
        return cut >= 0 ? exePath[(cut + 1)..] : exePath;
    }

    private string IconValue(AssociationFormat format) => $"\"{IconPath(format)}\",0";

    private static string OpenCommand(string exePath) => $"\"{exePath}\" \"%1\"";

    /// <summary>注册表里的路径与 ProgId 不区分大小写。</summary>
    private static bool Same(object? left, object? right) =>
        left is string a && right is string b
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : Equals(left, right);
}
