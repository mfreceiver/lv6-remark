using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lv6.Remark.App;
using Lv6.Remark.Hosting;
using Lv6.Remark.Presentation.Services;
using Xunit;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>验证文件关联登记逻辑（D166）：用内存注册表代替 HKCU / HKCR，不触碰真实系统。</summary>
public sealed class FileAssociationTests
{
    private const string Exe = @"C:\Apps\lv6-remark\lv6-remark.exe";
    private const string Classes = @"Software\Classes";
    private const string FileExts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    // 当前用户视图与系统合并视图分开存：合并视图读取时用户值优先，用来模拟 HKLM 里别的程序的登记。
    private sealed class MemoryRegistry : IAssociationRegistry
    {
        private readonly Dictionary<(AssociationHive, string, string), (object Value, AssociationValueKind Kind)> _values = [];
        // 注册表里键可以没有值而存在（撤销时删掉了值、键还在）；值字典表达不了这种状态，所以单独记键。
        private readonly HashSet<(AssociationHive Hive, string KeyPath)> _keys = [];
        public HashSet<string> FailingKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Writes { get; private set; }

        /// <summary>模拟真实注册表的一个陷阱：REG_NONE 的空值（OpenWithProgids 用的就是这种）GetValue 读回 null，
        /// 只看数据会把存在的值当成不存在。用来证明回读自检能把这种错误变成可见的失败。</summary>
        public bool DropEmptyNoneValues { get; set; }

        public bool TryGetValue(AssociationHive hive, string keyPath, string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? value)
        {
            if (_values.TryGetValue((hive, keyPath, name), out var found))
            {
                if (HidesEmptyNoneValue(found))
                {
                    value = null;
                    return false;
                }
                value = found.Value;
                return true;
            }
            if (hive == AssociationHive.Merged && _values.TryGetValue((AssociationHive.User, Classes + @"\" + keyPath, name), out found))
            {
                if (HidesEmptyNoneValue(found))
                {
                    value = null;
                    return false;
                }
                value = found.Value;
                return true;
            }
            value = null;
            return false;
        }

        private bool HidesEmptyNoneValue((object Value, AssociationValueKind Kind) entry) =>
            DropEmptyNoneValues && entry.Kind == AssociationValueKind.None && entry.Value is byte[] bytes && bytes.Length == 0;

        public bool KeyExists(AssociationHive hive, string keyPath) =>
            _keys.Any(k => k.Hive == hive && (k.KeyPath.Equals(keyPath, StringComparison.OrdinalIgnoreCase) || k.KeyPath.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase)))
            || _values.Keys.Any(k => k.Item1 == hive && (k.Item2.Equals(keyPath, StringComparison.OrdinalIgnoreCase) || k.Item2.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase)))
            || (hive == AssociationHive.Merged && KeyExists(AssociationHive.User, Classes + @"\" + keyPath));

        public bool IsEmpty(string keyPath) =>
            _keys.Any(k => k.Hive == AssociationHive.User && k.KeyPath.Equals(keyPath, StringComparison.OrdinalIgnoreCase))
            && !_values.Keys.Any(k => k.Item1 == AssociationHive.User && k.Item2.Equals(keyPath, StringComparison.OrdinalIgnoreCase))
            && !_keys.Any(k => k.Hive == AssociationHive.User && k.KeyPath.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase));

        public void SetValue(string keyPath, string name, object value, AssociationValueKind kind)
        {
            FailIfRequested(keyPath);
            _keys.Add((AssociationHive.User, keyPath));
            _values[(AssociationHive.User, keyPath, name)] = (value, kind);
            Writes++;
        }

        public void DeleteValue(string keyPath, string name)
        {
            FailIfRequested(keyPath);
            _values.Remove((AssociationHive.User, keyPath, name));
            Writes++;
        }

        public void DeleteKey(string keyPath)
        {
            FailIfRequested(keyPath);
            foreach (var key in _values.Keys.Where(k => k.Item1 == AssociationHive.User && (k.Item2.Equals(keyPath, StringComparison.OrdinalIgnoreCase) || k.Item2.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase))).ToList())
                _values.Remove(key);
            _keys.RemoveWhere(k => k.Hive == AssociationHive.User && (k.KeyPath.Equals(keyPath, StringComparison.OrdinalIgnoreCase) || k.KeyPath.StartsWith(keyPath + "\\", StringComparison.OrdinalIgnoreCase)));
            Writes++;
        }

        private void FailIfRequested(string keyPath)
        {
            if (FailingKeys.Contains(keyPath))
                throw new UnauthorizedAccessException("拒绝访问");
        }

        internal void Seed(AssociationHive hive, string keyPath, string name, object value, AssociationValueKind kind = AssociationValueKind.String)
        {
            _keys.Add((hive, keyPath));
            _values[(hive, keyPath, name)] = (value, kind);
        }

        internal string? String(AssociationHive hive, string keyPath, string name) =>
            TryGetValue(hive, keyPath, name, out object? value) && value is string text ? text : null;

        internal bool Has(AssociationHive hive, string keyPath, string name) => _values.ContainsKey((hive, keyPath, name));
    }

    // 只有用户图标目录里的两个专用图标算存在。
    private static FileAssociationService CreateService(MemoryRegistry registry) =>
        new(registry, "lv6-remark", "六级截图标注工具", "描述", IconsExist, "icons");

    private static bool IconsExist(string path) => path.EndsWith("file-ftif.ico", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("file-mtif.ico", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void EmbeddedIconsAreInstalledAndMissingFilesTriggerRepair()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new FileAssociationService(new MemoryRegistry(), "lv6-remark", "名称", "描述",
                File.Exists, root.FullName, FileAssociationService.InstallIcon);
            Assert.True(service.Register(Exe).Success);
            string ftif = Path.Combine(root.FullName, "file-ftif.ico");
            string mtif = Path.Combine(root.FullName, "file-mtif.ico");
            byte[] original = File.ReadAllBytes(ftif);
            Assert.NotEmpty(original);
            Assert.NotEqual(original, File.ReadAllBytes(mtif));
            File.Delete(ftif);
            Assert.False(service.Probe(Exe).IsCurrent);
            Assert.True(service.Register(Exe).Success);
            Assert.Equal(original, File.ReadAllBytes(ftif));
            Assert.True(service.Probe(Exe).IsCurrent);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RegisterPreservesMachineDefaultReadRelativeToClassesRoot()
    {
        var registry = new MemoryRegistry();
        registry.Seed(AssociationHive.Merged, ".ftif", "", "Other.Ftif");
        var service = CreateService(registry);

        AssociationChangeSet changes = service.Register(Exe);

        Assert.False(registry.Has(AssociationHive.User, Classes + @"\.ftif", ""));
        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.True(service.Probe(Exe).OtherAppIsDefault);
    }

    [Fact]
    public void RegisterFromEmptyWritesProgIdIconsOpenWithAndRegisteredApplication()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);

        AssociationChangeSet changes = service.Register(Exe);

        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.True(changes.Changed);
        Assert.Equal("FTIF 标注文件", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Ftif", ""));
        Assert.Equal("MTIF 批注文件", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Mtif", ""));
        Assert.Equal($"\"{Path.Combine("icons", "file-ftif.ico")}\",0", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Ftif\DefaultIcon", ""));
        Assert.Equal($"\"{Path.Combine("icons", "file-mtif.ico")}\",0", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Mtif\DefaultIcon", ""));
        Assert.Equal("\"" + Exe + "\" \"%1\"", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Mtif\shell\open\command", ""));
        Assert.Equal("六级截图标注工具", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Ftif\shell\open", "FriendlyAppName"));
        Assert.True(registry.TryGetValue(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids", "Lv6.Remark.Ftif", out object? openWith));
        Assert.Equal(Array.Empty<byte>(), Assert.IsType<byte[]>(openWith));
        Assert.Equal("Lv6.Remark.Ftif", registry.String(AssociationHive.User, Classes + @"\.ftif", ""));
        Assert.Equal("Lv6.Remark.Mtif", registry.String(AssociationHive.User, Classes + @"\.mtif", ""));
        Assert.Equal(@"Software\lv6-remark\Capabilities", registry.String(AssociationHive.User, FileAssociationService.RegisteredApplicationsPath, "lv6-remark"));
        Assert.Equal("Lv6.Remark.Mtif", registry.String(AssociationHive.User, @"Software\lv6-remark\Capabilities\FileAssociations", ".mtif"));

        AssociationStatus status = service.Probe(Exe);
        Assert.True(status.IsCurrent);
        Assert.True(status.HasAnyRegistration);
        Assert.False(status.OtherAppIsDefault);
        Assert.All(status.Formats, format => Assert.True(format.IsDefault && format.OpenWithListed));
    }

    [Fact]
    public void RegisterWhenAlreadyCurrentWritesNothing()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        service.Register(Exe);
        int writes = registry.Writes;

        AssociationChangeSet changes = service.Register(Exe);

        Assert.Empty(changes.Operations);
        Assert.False(changes.Changed);
        Assert.Equal(writes, registry.Writes);
        Assert.True(service.Probe(Exe).IsCurrent);
    }

    [Fact]
    public void ProbeAfterMovingInstallFolderReportsOutdatedUntilRegisteredAgain()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        service.Register(@"C:\Old\lv6-remark.exe");

        AssociationStatus stale = service.Probe(Exe);
        Assert.False(stale.IsCurrent);
        Assert.True(stale.HasAnyRegistration);
        Assert.All(stale.Formats, format => Assert.Equal(AssociationState.Outdated, format.State));

        AssociationChangeSet changes = service.Register(Exe);
        Assert.True(changes.Success);
        Assert.Equal("\"" + Exe + "\" \"%1\"", registry.String(AssociationHive.User, Classes + @"\Lv6.Remark.Ftif\shell\open\command", ""));
        Assert.True(service.Probe(Exe).IsCurrent);
    }

    [Fact]
    public void UnregisterRemovesOnlyThisApplicationAndKeepsOtherPrograms()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        registry.Seed(AssociationHive.User, Classes + @"\Other.Ftif", "", "其他程序");
        registry.Seed(AssociationHive.User, Classes + @"\.ftif", "", "Other.Ftif");
        registry.Seed(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids", "Other.Ftif", Array.Empty<byte>(), AssociationValueKind.None);
        service.Register(Exe);
        AssociationStatus status = service.Probe(Exe);
        Assert.True(status.IsCurrent);
        Assert.True(status.OtherAppIsDefault);
        Assert.Equal("Other.Ftif", registry.String(AssociationHive.User, Classes + @"\.ftif", ""));

        AssociationChangeSet changes = service.Unregister(Exe);

        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.False(registry.Has(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids", "Lv6.Remark.Ftif"));
        Assert.True(registry.Has(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids", "Other.Ftif"));
        // 别的程序还登记着「打开方式」，键与它的值都保留；.mtif 只有本程序登记过，空键一并清掉。
        Assert.True(registry.KeyExists(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids"));
        Assert.False(registry.KeyExists(AssociationHive.User, Classes + @"\.mtif\OpenWithProgids"));
        Assert.False(registry.KeyExists(AssociationHive.User, Classes + @"\Lv6.Remark.Ftif"));
        Assert.False(registry.KeyExists(AssociationHive.User, Classes + @"\Lv6.Remark.Mtif"));
        Assert.Equal("Other.Ftif", registry.String(AssociationHive.User, Classes + @"\.ftif", ""));
        Assert.Null(registry.String(AssociationHive.User, Classes + @"\.mtif", ""));
        Assert.Null(registry.String(AssociationHive.User, FileAssociationService.RegisteredApplicationsPath, "lv6-remark"));
        Assert.False(registry.KeyExists(AssociationHive.User, @"Software\lv6-remark\Capabilities"));
        AssociationStatus after = service.Probe(Exe);
        Assert.False(after.HasAnyRegistration);
        Assert.All(after.Formats, format => Assert.Equal(AssociationState.NotRegistered, format.State));
    }

    [Fact]
    public void UnregisterRemovesOpenWithKeyThatOnlyHeldThisProgram()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        service.Register(Exe);
        Assert.True(registry.KeyExists(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids"));
        Assert.True(registry.KeyExists(AssociationHive.User, Classes + @"\.mtif\OpenWithProgids"));

        AssociationChangeSet changes = service.Unregister(Exe);

        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.False(registry.KeyExists(AssociationHive.User, Classes + @"\.ftif\OpenWithProgids"));
        Assert.False(registry.KeyExists(AssociationHive.User, Classes + @"\.mtif\OpenWithProgids"));
    }

    [Fact]
    public void RegisterReportsFailureWhenOpenWithValueCannotBeReadBack()
    {
        // 真实注册表里 OpenWithProgids 的值是 REG_NONE 空数据，RegistryKey.GetValue 读回 null：注册表实现若据此
        // 判定「值不存在」，登记就会写成功却读回「需要修复」（Win11 实机 S01b 暴露的问题）。回读自检要把它变成
        // 可见的失败，而不是静默成功。
        var registry = new MemoryRegistry { DropEmptyNoneValues = true };
        var service = CreateService(registry);

        AssociationChangeSet changes = service.Register(Exe);

        Assert.False(changes.Success);
        Assert.Contains(changes.Failures, failure => failure.Contains(".ftif") && failure.Contains("登记后"));
        Assert.Contains(changes.Failures, failure => failure.Contains(".mtif") && failure.Contains("登记后"));
    }

    [Fact]
    public void RegisterClearsBrowsedUserChoiceOnlyWhenThisProgramBecomesDefault()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        string ftifChoice = FileExts + @"\.ftif\UserChoice";
        string mtifChoice = FileExts + @"\.mtif\UserChoice";
        registry.Seed(AssociationHive.User, ftifChoice, "ProgId", @"Applications\lv6-remark.exe");
        registry.Seed(AssociationHive.User, mtifChoice, "ProgId", "Other.Mtif");
        registry.Seed(AssociationHive.User, Classes + @"\.mtif", "", "Other.Mtif");

        AssociationChangeSet changes = service.Register(Exe);

        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.False(registry.KeyExists(AssociationHive.User, ftifChoice));
        Assert.True(registry.KeyExists(AssociationHive.User, mtifChoice));
        Assert.Equal("Other.Mtif", registry.String(AssociationHive.User, Classes + @"\.mtif", ""));
        AssociationStatus status = service.Probe(Exe);
        Assert.True(status.IsCurrent);
        Assert.False(status.Formats[0].OtherAppIsDefault);
        Assert.True(status.Formats[1].OtherAppIsDefault);
    }

    [Fact]
    public void RegisterKeepsBrowsedUserChoiceWhileAnotherProgramStaysDefault()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        string ftifChoice = FileExts + @"\.ftif\UserChoice";
        registry.Seed(AssociationHive.User, ftifChoice, "ProgId", @"Applications\lv6-remark.exe");
        registry.Seed(AssociationHive.User, Classes + @"\.ftif", "", "Other.Ftif");

        service.Register(Exe);

        Assert.True(registry.KeyExists(AssociationHive.User, ftifChoice));
        Assert.Equal("Other.Ftif", registry.String(AssociationHive.User, Classes + @"\.ftif", ""));
    }

    [Fact]
    public void UnregisterClearsUserChoicePointingAtThisProgram()
    {
        var registry = new MemoryRegistry();
        var service = CreateService(registry);
        service.Register(Exe);
        string choice = FileExts + @"\.ftif\UserChoice";
        registry.Seed(AssociationHive.User, choice, "ProgId", "Lv6.Remark.Ftif");

        AssociationChangeSet changes = service.Unregister(Exe);

        Assert.True(changes.Success, string.Join("; ", changes.Failures));
        Assert.False(registry.KeyExists(AssociationHive.User, choice));
        Assert.False(registry.Has(AssociationHive.User, Classes + @"\.ftif", ""));
    }

    [Fact]
    public void RegisterWithMissingIconFailsWithoutWritingAnything()
    {
        var registry = new MemoryRegistry();
        var service = new FileAssociationService(registry, "lv6-remark", "名称", "描述", path => path.EndsWith("file-ftif.ico", StringComparison.OrdinalIgnoreCase), "icons");

        AssociationChangeSet changes = service.Register(Exe);

        Assert.False(changes.Success);
        Assert.False(changes.Changed);
        Assert.Empty(changes.Operations);
        Assert.Single(changes.Failures, failure => failure.Contains("file-mtif.ico"));
        Assert.Equal(0, registry.Writes);
        Assert.False(service.Probe(Exe).HasAnyRegistration);
    }

    [Fact]
    public void RegisterRecordsDeniedKeyAndContinuesWithTheRest()
    {
        var registry = new MemoryRegistry();
        registry.FailingKeys.Add(Classes + @"\Lv6.Remark.Mtif\DefaultIcon");
        var service = CreateService(registry);

        AssociationChangeSet changes = service.Register(Exe);

        Assert.False(changes.Success);
        Assert.Single(changes.Failures, failure => failure.Contains("DefaultIcon"));
        Assert.Contains(changes.Operations, operation => operation.Contains("Lv6.Remark.Ftif"));
        Assert.False(service.Probe(Exe).IsCurrent);
        Assert.True(service.Probe(Exe).Formats[0].IsCurrent);
        Assert.Equal(AssociationState.Outdated, service.Probe(Exe).Formats[1].State);
    }

    [Fact]
    public async Task SettingsStorePersistsFileAssociationSwitch()
    {
        using var root = new TemporaryDirectory();
        var store = new SettingsStore(root.Executable, root.User);
        Assert.True((await store.LoadAsync(_ct)).RegisterFileAssociations);
        await File.WriteAllTextAsync(store.SettingsPath, "{\"registerFileAssociations\":false}", _ct);

        var loaded = await store.LoadAsync(_ct);

        Assert.False(loaded.RegisterFileAssociations);
        var display = DesktopSettings.GetBrowserDisplay(loaded);
        await store.SaveAsync(DesktopSettings.Capture(loaded, DesktopSettings.CreateEditorOptions(loaded), display, null, null, loaded.LogLevel, false), _ct);
        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.False(saved.RootElement.GetProperty("registerFileAssociations").GetBoolean());
        Assert.Equivalent(loaded, await new SettingsStore(root.Executable, root.User).LoadAsync(_ct), strict: true);

        await store.SaveAsync(DesktopSettings.Capture(loaded with { RegisterFileAssociations = true }, DesktopSettings.CreateEditorOptions(loaded), display, null, null, loaded.LogLevel), _ct);
        using var enabled = JsonDocument.Parse(await File.ReadAllTextAsync(store.SettingsPath, _ct));
        Assert.True(enabled.RootElement.GetProperty("registerFileAssociations").GetBoolean());
    }

    [AvaloniaFact]
    public void SettingsPanelFileAssociationButtonFollowsStateAndRaisesOnlyForUserClicks()
    {
        var panel = new Lv6.Remark.Presentation.Settings.SettingsPanel();
        var group = panel.FindControl<Border>("FileAssociationsGroup")!;
        var action = panel.FindControl<Button>("FileAssociationAction")!;
        var caption = panel.FindControl<TextBlock>("FileAssociationsStatus")!;
        var raised = new List<bool>();
        panel.FileAssociationToggleChanged += (_, enabled) => raised.Add(enabled);
        Assert.False(group.IsVisible);
        // D112：设置页不放开关或复选框，文件关联用随状态改名的按钮表达。
        Assert.Empty(panel.GetVisualDescendants().OfType<CheckBox>());
        Assert.Empty(panel.GetVisualDescendants().OfType<ToggleSwitch>());

        panel.SetFileAssociationState(true, "正在更新…");

        Assert.True(group.IsVisible);
        Assert.Equal("取消文件关联", action.Content);
        Assert.Equal("正在更新…", caption.Text);
        Assert.Empty(raised);

        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal([false], raised);

        panel.SetFileAssociationState(false, "已关闭");
        Assert.Equal("关联 .ftif 与 .mtif 到本程序", action.Content);
        Assert.Equal("已关闭", caption.Text);
        Assert.Single(raised);
        panel.SetFileAssociationCaption("文件关联登记失败：拒绝访问");
        Assert.Equal("文件关联登记失败：拒绝访问", caption.Text);
    }
    [AvaloniaFact]
    public void SettingsPanelShowsActionableAssociationFailureWithExpandableDetails()
    {
        var panel = new Lv6.Remark.Presentation.Settings.SettingsPanel();
        panel.SetFileAssociationState(true, "正在更新");
        panel.SetFileAssociationFailure("拒绝访问：C:\\example");
        var status = panel.FindControl<TextBlock>("FileAssociationsStatus")!;
        var details = panel.FindControl<Expander>("FileAssociationDetails")!;
        var text = panel.FindControl<TextBlock>("FileAssociationDetailText")!;
        Assert.Contains("权限", status.Text);
        Assert.True(details.IsVisible);
        Assert.False(details.IsExpanded);
        Assert.Contains("example", text.Text);
        panel.SetFileAssociationFailure(null);
        Assert.False(details.IsVisible);
    }

    [AvaloniaFact]
    public void RecentControlsShareModelAndLowQualityWarningTracksValue()
    {
        using var model = new Lv6.Remark.Presentation.ViewModels.MainViewModel();
        var panel = new Lv6.Remark.Presentation.Settings.SettingsPanel { DataContext = model };
        var toggle = panel.FindControl<Button>("RecentRecordingAction")!;
        var clear = panel.FindControl<Button>("RecentClearAction")!;
        var warning = panel.FindControl<TextBlock>("JpegLowWarning")!;
        model.AddRecentImageFile("first.png");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        model.AddRecentImageFile("second.png");
        Assert.Single(model.RecentImageFiles);
        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(model.RecentImageFiles);
        model.ExportJpegQuality = 0;
        panel.Refresh();
        Assert.True(warning.IsVisible);
        model.ExportJpegQuality = 100;
        panel.Refresh();
        Assert.False(warning.IsVisible);
    }

}
