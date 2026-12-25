using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Theming;

namespace Lv6.Remark.Presentation.Services;

/// <summary>可持久化的应用配置快照。</summary>
public sealed record AppSettings
{
    internal const int CurrentSchemaVersion = 1;
    private static readonly ToolSettings DefaultTools = new()
    {
        Text = new TextToolSettings
        {
            StrokeColor = TextAnnotation.DefaultTextColor,
            Font = new FontSettings { Color = TextAnnotation.DefaultTextColor }
        }
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Language => "zh-CN";
    public WindowGroupSettings Windows { get; init; } = new();
    public ToolSettings Tools { get; init; } = DefaultTools;
    public ThemeSettings Theme { get; init; } = new();
    public FileSettings Files { get; init; } = new();
    public BrowserSettings Browser { get; init; } = new();
    public ExportSettings Export { get; init; } = new();
    public BatchConversionSettings BatchConversion { get; init; } = new();

    /// <summary>应用文件日志的详细程度。</summary>
    public EditorLogLevel LogLevel { get; init; }

    /// <summary>是否把 .ftif / .mtif 登记为当前用户的文件关联（D166）；只在 Windows 上生效。</summary>
    public bool RegisterFileAssociations { get; init; } = true;

    internal AppSettings Normalize() => this with
    {
        SchemaVersion = CurrentSchemaVersion,
        Windows = (Windows ?? new()).Normalize(),
        Tools = (Tools ?? DefaultTools).Normalize(),
        Theme = (Theme ?? new()).Normalize(),
        Files = (Files ?? new()).Normalize(),
        Browser = (Browser ?? new()).Normalize(),
        Export = (Export ?? new()).Normalize(),
        BatchConversion = (BatchConversion ?? new()).Normalize(),
        LogLevel = SettingValue.Enum(LogLevel, EditorLogLevel.Error)
    };
}

/// <summary>浏览窗、目录栏、预览区与属性面板的布局。</summary>
public sealed record WindowGroupSettings
{
    internal const double MinDirectoryWidth = 128;
    internal const double MaxDirectoryWidth = 640;
    internal const double DefaultDirectoryWidth = 208;
    internal const double MinPreviewHeight = 192;
    internal const double MaxPreviewHeight = 520;
    internal const double DefaultPreviewHeight = 268;

    public WindowSettings Browser { get; init; } = new();
    public bool PreviewCollapsed { get; init; }
    /// <summary>编辑器右侧栏是否折叠，沿用原属性面板设置键。</summary>
    public bool PropertyPanelCollapsed { get; init; }
    /// <summary>旧版清单折叠设置，仅用于兼容已有设置文件。</summary>
    public bool AnnotationListCollapsed { get; init; }
    /// <summary>批注清单在右侧栏可分配空间中占用的比例。</summary>
    public double AnnotationListRatio { get; init; } = 0.4;
    /// <summary>旧版右侧预览列宽（D116 起兼容读写一个发布周期）：合法值原样保留供回退，不折算成高度，也不与新键互写。</summary>
    public double PreviewWidth { get; init; } = 420;
    /// <summary>左栏焦点预览的请求高（DIP，含标题、舞台、警示与缩放条，不含分隔），73 号提案。布局只读本键。</summary>
    [JsonConverter(typeof(PreviewHeightConverter))]
    public double PreviewHeight { get; init; } = DefaultPreviewHeight;
    /// <summary>目录栏上次展开时的宽度（DIP），窄布局收起时保留。</summary>
    [JsonConverter(typeof(DirectoryWidthConverter))]
    public double DirectoryWidth { get; init; } = DefaultDirectoryWidth;

    internal static double NormalizeDirectoryWidth(double width) =>
        SettingValue.Number(width, MinDirectoryWidth, MaxDirectoryWidth, DefaultDirectoryWidth);

    // 越界、非有限或类型错误都局部回落默认值，不夹紧（夹紧只发生在窗口输入侧）。
    internal static double NormalizePreviewHeight(double height) =>
        SettingValue.Number(height, MinPreviewHeight, MaxPreviewHeight, DefaultPreviewHeight);

    internal WindowGroupSettings Normalize() => this with
    {
        Browser = (Browser ?? new()).Normalize(),
        PreviewWidth = SettingValue.Number(PreviewWidth, 1, 16_384, 420),
        PreviewHeight = NormalizePreviewHeight(PreviewHeight),
        DirectoryWidth = NormalizeDirectoryWidth(DirectoryWidth),
        AnnotationListRatio = SettingValue.Number(AnnotationListRatio, 0.1, 0.9, 0.4)
    };

    // 预览高键可选：缺失取默认，类型错误、非有限同样只回退本项，不拖垮整份配置。
    private sealed class PreviewHeightConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double height) && double.IsFinite(height))
                return height;
            reader.Skip();
            return DefaultPreviewHeight;
        }

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }

    // 可选键类型错误只回退本项，避免反序列化抛错导致整份旧配置被当成坏件。
    private sealed class DirectoryWidthConverter : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double width))
                return width;
            reader.Skip();
            return DefaultDirectoryWidth;
        }

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }
}

/// <summary>屏幕的像素工作区及设备无关单位到像素的缩放比例。</summary>
public readonly record struct WindowWorkArea(PixelRect WorkingArea, double Scaling);

/// <summary>窗口的正常位置（像素）、正常尺寸（设备无关单位）和最大化状态。</summary>
public sealed record WindowSettings
{
    public int? X { get; init; }
    public int? Y { get; init; }
    public double Width { get; init; } = 1280;
    public double Height { get; init; } = 720;
    public bool IsMaximized { get; init; }

    internal WindowSettings Normalize() => this with
    {
        Width = SettingValue.Number(Width, 1, 32_768, 1280),
        Height = SettingValue.Number(Height, 1, 32_768, 720)
    };

    /// <summary>恢复可见的正常边界。将首选屏幕放在工作区列表的第一项。</summary>
    public WindowSettings Restore(IReadOnlyList<WindowWorkArea> screens)
    {
        var settings = Normalize();
        var hasPosition = X.HasValue && Y.HasValue;
        WindowWorkArea? preferred = null;
        foreach (var screen in screens)
        {
            var area = screen.WorkingArea;
            if (area.Width <= 0 || area.Height <= 0 || !double.IsFinite(screen.Scaling) || screen.Scaling <= 0)
                continue;

            preferred ??= screen;
            if (hasPosition && X < (double)area.X + area.Width && Y < (double)area.Y + area.Height
                && X + settings.Width * screen.Scaling > area.X
                && Y + settings.Height * screen.Scaling > area.Y)
                return settings;
        }

        if (hasPosition)
            settings = new WindowSettings();
        if (preferred is not { } target)
            return settings with { X = null, Y = null };

        var width = Math.Min(settings.Width, target.WorkingArea.Width / target.Scaling);
        var height = Math.Min(settings.Height, target.WorkingArea.Height / target.Scaling);
        return settings with
        {
            X = target.WorkingArea.X + (int)((target.WorkingArea.Width - width * target.Scaling) / 2),
            Y = target.WorkingArea.Y + (int)((target.WorkingArea.Height - height * target.Scaling) / 2),
            Width = width,
            Height = height
        };
    }
}

/// <summary>应用的主题模式。</summary>
public enum ThemeMode { System, Light, Dark }

/// <summary>主题模式和强调色。</summary>
public sealed record ThemeSettings
{

    public ThemeMode Mode { get; init; }
    public string AccentColor { get; init; } = ThemeTokens.DefaultAccentHex;
    public bool UseSystemAccentColor { get; init; }

    internal ThemeSettings Normalize() => this with
    {
        Mode = SettingValue.Enum(Mode, ThemeMode.System),
        AccentColor = SettingValue.Color(AccentColor, ThemeTokens.DefaultAccentHex)
    };
}

/// <summary>最近使用的文件及启动目录。</summary>
public sealed record FileSettings
{
    public IReadOnlyList<string> RecentFiles { get; init; } = Array.Empty<string>();
    public bool RecordRecentFiles { get; init; } = true;
    public string? LastFolder { get; init; }

    /// <summary>把成功打开或提交的工程路径移到最近列表的首位。</summary>
    public FileSettings WithRecentFile(string path) =>
        RecordRecentFiles ? (this with { RecentFiles = [path, .. RecentFiles] }).Normalize() : this;

    internal FileSettings Normalize()
    {
        var paths = new List<string>(10);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in RecentFiles ?? [])
        {
            if (NormalizePath(path) is { } fullPath && seen.Add(fullPath))
                paths.Add(fullPath);
            if (paths.Count == 10)
                break;
        }

        return this with { RecentFiles = paths.AsReadOnly(), LastFolder = NormalizePath(LastFolder) };
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }
}

/// <summary>应用的三个文件日志等级。</summary>
public enum EditorLogLevel
{
    /// <summary>仅记录错误。</summary>
    Error,
    /// <summary>记录错误、警告及关键操作。</summary>
    Information,
    /// <summary>记录所有诊断和逐次操作。</summary>
    Debug
}

/// <summary>浏览网格的缩略图大小。</summary>
public enum BrowserThumbnailSize { Small, Medium, Large }

/// <summary>浏览列表的排序字段。</summary>
public enum BrowserSortKey { FileName, Format, Size, ModifiedTime }

/// <summary>浏览列表的呈现方式。</summary>
public enum BrowserViewMode { Thumbnails, Details }

/// <summary>浏览预览的默认缩放。</summary>
public enum BrowserZoomMode { Fit, ActualSize }

/// <summary>浏览列表和只读预览的首选项。</summary>
public sealed record BrowserSettings
{
    public BrowserThumbnailSize ThumbnailSize { get; init; } = BrowserThumbnailSize.Medium;

    /// <summary>排序字段。沿用 0.6.0 的键名 sort，旧设置的 fileName/modifiedTime 可直接读取。</summary>
    [JsonPropertyName("sort")]
    public BrowserSortKey SortKey { get; init; }

    /// <summary>排序方向。0.6.0 的设置只记录 sort=modifiedTime（当时固定为最新在前）而没有这一项，
    /// 因此为空时沿用旧行为：修改时间降序，其余升序。读取后总会被 <see cref="Normalize"/> 定成具体值。</summary>
    public bool? SortDescending { get; init; }

    /// <summary>实际的排序方向（见 <see cref="SortDescending"/>）。</summary>
    [JsonIgnore]
    public bool IsSortedDescending => SortDescending ?? BrowserSortOrder.IsDefaultDescending(SortKey);

    public bool GroupByFormat { get; init; }
    public BrowserViewMode View { get; init; } = BrowserViewMode.Thumbnails;
    public BrowserZoomMode Zoom { get; init; }

    internal BrowserSettings Normalize()
    {
        BrowserSortKey sortKey = SettingValue.Enum(SortKey, BrowserSortKey.FileName);
        return this with
        {
            ThumbnailSize = SettingValue.Enum(ThumbnailSize, BrowserThumbnailSize.Medium),
            SortKey = sortKey,
            SortDescending = SortDescending ?? BrowserSortOrder.IsDefaultDescending(sortKey),
            View = SettingValue.Enum(View, BrowserViewMode.Thumbnails),
            Zoom = SettingValue.Enum(Zoom, BrowserZoomMode.Fit)
        };
    }
}

/// <summary>平面图导出的首选项。</summary>
public sealed record ExportSettings
{
    internal const int DefaultJpegQuality = 90;

    public int JpegQuality { get; init; } = DefaultJpegQuality;

    /// <summary>快速导出使用的格式（右键「快速导出」）。</summary>
    public ExportFormat QuickFormat { get; init; } = ExportFormat.Tiff;

    internal ExportSettings Normalize() => this with
    {
        JpegQuality = JpegQuality is >= 0 and <= 100 ? JpegQuality : DefaultJpegQuality,
        QuickFormat = SettingValue.Enum(QuickFormat, ExportFormat.Tiff)
    };
}

public enum BatchOutputLocation { InPlace, Flatten, PreserveStructure }
public enum BatchExistingTarget { Ask, Overwrite, AddSuffix }

/// <summary>批量转换选项。输入文件清单只保留在对话框内。</summary>
public sealed record BatchConversionSettings
{
    public ExportFormat Format { get; init; }
    public BatchOutputLocation Location { get; init; }
    public string? Directory { get; init; }
    public BatchExistingTarget ExistingTarget { get; init; }

    internal BatchConversionSettings Normalize() => this with
    {
        Format = SettingValue.Enum(Format, ExportFormat.Tiff),
        Location = SettingValue.Enum(Location, BatchOutputLocation.InPlace),
        Directory = string.IsNullOrWhiteSpace(Directory) ? null : Directory.Trim(),
        ExistingTarget = SettingValue.Enum(ExistingTarget, BatchExistingTarget.Ask)
    };
}

internal static class SettingValue
{
    internal static double Number(double value, double minimum, double maximum, double fallback) =>
        value >= minimum && value <= maximum ? value : fallback;

    internal static T Enum<T>(T value, T fallback) where T : struct, Enum =>
        System.Enum.IsDefined(value) ? value : fallback;

    internal static string Color(string? value, string fallback) =>
        value is { Length: 7 or 9 } && value[0] == '#' && Avalonia.Media.Color.TryParse(value, out _)
            ? value
            : fallback;
}
