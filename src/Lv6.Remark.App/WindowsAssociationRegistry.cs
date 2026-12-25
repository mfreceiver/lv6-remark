using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Lv6.Remark.App;

/// <summary>Windows 注册表实现：写 HKCU，合并视图读 HKCR。只在 Windows 上构造，非 Windows 平台由调用方保持未登记。</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAssociationRegistry : IAssociationRegistry
{
    public bool TryGetValue(AssociationHive hive, string keyPath, string name, [NotNullWhen(true)] out object? value)
    {
        value = null;
        using RegistryKey? key = (hive == AssociationHive.User ? Registry.CurrentUser : Registry.ClassesRoot).OpenSubKey(keyPath);
        if (key is null)
        {
            return false;
        }
        // OpenWithProgids 下的值是 REG_NONE 空数据，RegistryKey.GetValue 对它返回 null：值是否存在要看值名列表，
        // 否则刚写进去的「打开方式」会被当成不存在（登记后误报「需要修复」，撤销时也不会删掉）。
        value = key.GetValue(name);
        if (value is not null)
        {
            return true;
        }
        if (!key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
        value = Array.Empty<byte>();
        return true;
    }

    public bool KeyExists(AssociationHive hive, string keyPath)
    {
        using RegistryKey? key = (hive == AssociationHive.User ? Registry.CurrentUser : Registry.ClassesRoot).OpenSubKey(keyPath);
        return key is not null;
    }

    public bool IsEmpty(string keyPath)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key is { ValueCount: 0, SubKeyCount: 0 };
    }

    public void SetValue(string keyPath, string name, object value, AssociationValueKind kind)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new IOException($"无法创建注册表键 {keyPath}");
        key.SetValue(name, value, kind == AssociationValueKind.None ? RegistryValueKind.None : RegistryValueKind.String);
    }

    public void DeleteValue(string keyPath, string name)
    {
        using RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, writable: true)
            ?? throw new IOException($"注册表键不存在 {keyPath}");
        key.DeleteValue(name, throwOnMissingValue: false);
    }

    public void DeleteKey(string keyPath)
    {
        Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
    }
}

/// <summary>通知资源管理器关联已变化，图标与「打开方式」列表立即刷新；在后台线程调用。</summary>
internal static partial class ShellAssociationNotifier
{
    private const uint SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;

    public static void NotifyShell()
    {
        if (OperatingSystem.IsWindows())
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
