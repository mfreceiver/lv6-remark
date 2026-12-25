using CommunityToolkit.Mvvm.Input;
using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.ViewModels
{
    public partial class MainViewModel : ViewModelBase
    {
        public event EventHandler? OpenOptionsPanelRequested;

        /// <summary>获取或设置编辑器属性面板的折叠状态。</summary>
        public bool PropertyPanelCollapsed
        {
            get => Options.PropertyPanelCollapsed;
            set
            {
                if (Options.PropertyPanelCollapsed == value)
                    return;

                Options.PropertyPanelCollapsed = value;
                OnPropertyChanged();
            }
        }

        public bool EditorUseSystemTheme
        {
            get => Options.UseSystemTheme;
            set
            {
                if (Options.UseSystemTheme == value)
                {
                    return;
                }

                Options.UseSystemTheme = value;
                OnPropertyChanged(nameof(EditorUseSystemTheme));
            }
        }

        public string EditorTheme
        {
            get => NormalizeEditorTheme(Options.Theme) == "Light" ? Strings.OptionsPanel_ThemeLight : Strings.OptionsPanel_ThemeDark;
            set
            {
                string normalizedTheme = NormalizeEditorTheme(value);
                if (string.Equals(Options.Theme, normalizedTheme, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                Options.Theme = normalizedTheme;
                OnPropertyChanged(nameof(EditorTheme));
            }
        }

        /// <summary>导出 JPEG 时使用的编码质量。</summary>
        public int ExportJpegQuality
        {
            get => Options.ExportJpegQuality;
            set
            {
                int quality = Math.Clamp(value, 0, 100);
                if (Options.ExportJpegQuality == quality) return;

                Options.ExportJpegQuality = quality;
                OnPropertyChanged(nameof(ExportJpegQuality));
            }
        }

        /// <summary>快速导出格式在设置面板中的序号：0 = TIF，1 = PNG，2 = JPG。</summary>
        public int QuickExportFormatIndex
        {
            get => Options.QuickExportFormat switch
            {
                Presentation.Services.ExportFormat.Png => 1,
                Presentation.Services.ExportFormat.Jpeg => 2,
                _ => 0
            };
            set
            {
                var format = value switch
                {
                    1 => Presentation.Services.ExportFormat.Png,
                    2 => Presentation.Services.ExportFormat.Jpeg,
                    _ => Presentation.Services.ExportFormat.Tiff
                };
                if (Options.QuickExportFormat == format) return;

                Options.QuickExportFormat = format;
                OnPropertyChanged(nameof(QuickExportFormatIndex));
            }
        }

        /// <summary>快速导出（右键）使用的格式。</summary>
        public Presentation.Services.ExportFormat QuickExportFormat => Options.QuickExportFormat;

        [RelayCommand]
        private void OpenOptionsPanel()
        {
            OpenOptionsPanelRequested?.Invoke(this, EventArgs.Empty);
        }

        private static string NormalizeEditorTheme(string? theme)
        {
            return !string.IsNullOrWhiteSpace(theme) &&
                (theme == Strings.OptionsPanel_ThemeLight || theme.Contains("Light", StringComparison.OrdinalIgnoreCase))
                ? "Light"
                : "Dark";
        }
    }
}
