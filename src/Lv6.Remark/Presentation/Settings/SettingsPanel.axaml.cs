using Avalonia.Input.Platform;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.ViewModels;
using Lv6.Remark.Presentation.Views;
using System.ComponentModel;
using System.Reflection;

namespace Lv6.Remark.Presentation.Settings;

/// <summary>浏览窗口与编辑器右侧栏可共用的应用设置。</summary>
public partial class SettingsPanel : UserControl
{
    private MainViewModel? _subscribedModel;

    public event EventHandler? CloseRequested;

    /// <summary>用户在设置面板切换日志等级时触发，由宿主负责应用并保存。</summary>
    internal event EventHandler<EditorLogLevel>? LogLevelChanged;

    /// <summary>用户按下文件关联按钮时触发，参数是期望的新状态（true 登记关联，false 撤销），由宿主执行并保存；不触发时保持隐藏。</summary>
    internal event EventHandler<bool>? FileAssociationToggleChanged;

    private bool _fileAssociationsEnabled;

    /// <summary>显示文件关联组并同步按钮文字与状态说明，不触发登记。设置页不放开关（D112），操作用一个随状态改名的按钮表达。</summary>
    internal void SetFileAssociationState(bool enabled, string caption)
    {
        _fileAssociationsEnabled = enabled;
        FileAssociationsGroup.IsVisible = true;
        string actionText = enabled ? Strings.Settings_FileAssociationsUnregister : Strings.Settings_FileAssociationsRegister;
        FileAssociationAction.Content = actionText;
        AutomationProperties.SetName(FileAssociationAction, actionText);
        FileAssociationsStatus.Text = caption;
    }

    internal void SetFileAssociationCaption(string caption) => FileAssociationsStatus.Text = caption;

    private void OnFileAssociationAction(object? sender, RoutedEventArgs e) =>
        FileAssociationToggleChanged?.Invoke(this, !_fileAssociationsEnabled);

    internal void SetFileAssociationFailure(string? details)
    {
        FileAssociationDetails.IsVisible = !string.IsNullOrWhiteSpace(details);
        FileAssociationDetailText.Text = details;
        FileAssociationsStatus.Classes.Set("association-failed", FileAssociationDetails.IsVisible);
        if (FileAssociationDetails.IsVisible)
            FileAssociationsStatus.Text = Strings.Settings_AssociationFailure;
        else
            FileAssociationDetails.IsExpanded = false;
    }

    private async void OnCopyAssociationDetails(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && FileAssociationDetailText.Text is { } details)
        {
            try { await clipboard.SetTextAsync(details); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (DataContext is MainViewModel model)
                    model.ShowNotification(Strings.Settings_CopyFailed, Theming.EditorIcons.Error);
            }
        }
    }

    private void OnRecentRecording(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
        {
            model.RecordRecentFiles = !model.RecordRecentFiles;
            Refresh();
        }
    }

    private void OnClearRecent(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ClearRecentImageFiles();
    }

    private bool _settingLogLevel;

    public SettingsPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (IsLoaded)
                AttachModel();
            else
                Refresh();
        };
        Loaded += (_, _) => AttachModel();
        Unloaded += (_, _) => DetachModel();
        LogLevelRow.PropertyChanged += OnLogLevelRowChanged;
        var assembly = Assembly.GetEntryAssembly() ?? typeof(SettingsPanel).Assembly;
        SetBuildInfo(assembly.GetName().Version?.ToString() ?? "", assembly);
    }

    /// <summary>用已保存的日志等级初始化选择行，不触发保存。</summary>
    internal void SetLogLevel(EditorLogLevel level)
    {
        _settingLogLevel = true;
        try
        {
            LogLevelRow.LogLevel = level;
            LogLevelRow.IsVisible = true;
        }
        finally
        {
            _settingLogLevel = false;
        }
    }

    private void OnLogLevelRowChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (!_settingLogLevel && change.Property == Controls.LogLevelSettingRow.LogLevelProperty)
            LogLevelChanged?.Invoke(this, LogLevelRow.LogLevel);
    }

    internal void SetBuildInfo(string version, Assembly assembly)
    {
        string build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? version;
        int separator = build.IndexOf('+');
        if (separator >= 0)
            build = build[(separator + 1)..];
        AboutDetails.Text = string.Format(Strings.Settings_AboutSummary, version.TrimStart('v'));
        _buildDetail = string.Format(Strings.Settings_ThirdPartyDetails, build, Environment.Version);
    }

    private string? _buildDetail;

    private async void OnThirdParty(object? sender, RoutedEventArgs e)
    {
        if (_buildDetail is not { } detail)
            return;
        var dialog = new ThirdPartyDialog(detail);
        if (TopLevel.GetTopLevel(this) is Window owner)
            await dialog.ShowAsync(owner);
    }

    internal void Refresh()
    {
        if (DataContext is not MainViewModel model)
            return;

        var options = model.Options;
        JpegLowWarning.IsVisible = model.ExportJpegQuality < 50;
        RecentStatus.Text = model.RecordRecentFiles ? Strings.Settings_RecentRecording : Strings.Settings_RecentStopped;
        RecentRecordingAction.Content = model.RecordRecentFiles ? Strings.Settings_RecentStop : Strings.Settings_RecentStart;
        AutomationProperties.SetName(RecentRecordingAction, (string)RecentRecordingAction.Content);
        SystemTheme.IsChecked = options.UseSystemTheme;
        LightTheme.IsChecked = !options.UseSystemTheme && options.Theme == "Light";
        DarkTheme.IsChecked = !options.UseSystemTheme && options.Theme != "Light";
    }

    private void AttachModel()
    {
        DetachModel();
        if (DataContext is MainViewModel model)
        {
            _subscribedModel = model;
            model.PropertyChanged += OnModelChanged;
        }
        Refresh();
    }

    private void DetachModel()
    {
        if (_subscribedModel is { } model)
        {
            model.PropertyChanged -= OnModelChanged;
        }
        _subscribedModel = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.EditorUseSystemTheme) or nameof(MainViewModel.EditorTheme)
            or nameof(MainViewModel.RecordRecentFiles) or nameof(MainViewModel.ExportJpegQuality))
            Refresh();
    }

    private void OnThemeSelected(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model)
            return;

        bool system = ReferenceEquals(sender, SystemTheme);
        if (!system)
            model.EditorTheme = ReferenceEquals(sender, LightTheme) ? "Light" : "Dark";
        model.EditorUseSystemTheme = system;
        Refresh();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
