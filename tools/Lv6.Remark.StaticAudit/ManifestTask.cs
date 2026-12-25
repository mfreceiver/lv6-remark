using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Build.Framework;

namespace Lv6.Remark.StaticAudit;

/// <summary>
/// 构建回执任务（D129）：CoreCompile 之后由 Audit.targets 调用，把这次编译的真实输入写成 JSON 回执
/// （Csc 任务回传的完整命令行、全部相关项连元数据、最终属性）。由 SDK Roslyn 解释告警与配置参数，
/// 不做任何判断；判断在 tools/check_boundaries.py。
/// </summary>
public sealed partial class ManifestTask : ITask
{
    /// <summary>Identity 是文件路径、且 FullPath 有意义的项类型（其余项只登记 Include 与元数据）。</summary>
    private static readonly HashSet<string> FileItemTypes = new(StringComparer.Ordinal)
    {
        "ProjectReference", "_TransitiveProjectReferences", "_ResolvedProjectReferencePaths", "Compile",
        "ReferencePathWithRefAssemblies", "ReferencePath", "EditorConfigFiles", "GlobalAnalyzerConfigFiles",
        "Analyzer", "AdditionalFiles",
    };

    public IBuildEngine? BuildEngine { get; set; }

    public ITaskHost? HostObject { get; set; }

    /// <summary>本轮随机令牌：门禁脚本按它区分“本轮产物”与陈旧文件。</summary>
    [Required]
    public string Nonce { get; set; } = "";

    [Required]
    public string RepositoryRoot { get; set; } = "";

    [Required]
    public string OutputDirectory { get; set; } = "";

    /// <summary>SDK 根目录（NETCoreSdkRoot）：区分 SDK 定义的项与用户或包定义的项。</summary>
    public string SdkRoot { get; set; } = "";

    public string ProjectName { get; set; } = "";

    public string ProjectFullPath { get; set; } = "";

    public string ProjectDirectory { get; set; } = "";

    public string TargetPath { get; set; } = "";

    public string IntermediateOutputPath { get; set; } = "";

    public string GeneratedMSBuildEditorConfigFile { get; set; } = "";

    public string OutputType { get; set; } = "";

    public string AssemblyName { get; set; } = "";

    public string TargetFramework { get; set; } = "";

    public string LangVersion { get; set; } = "";

    public string DefineConstants { get; set; } = "";

    public string Nullable { get; set; } = "";

    public string GenerateDocumentationFile { get; set; } = "";

    public string AllowUnsafeBlocks { get; set; } = "";

    public string IsTestProject { get; set; } = "";

    public string SDKVersion { get; set; } = "";

    public string MSBuildVersion { get; set; } = "";

    public string Configuration { get; set; } = "";

    public string Platform { get; set; } = "";

    public bool Capture { get; set; }

    public string PlatformName { get; set; } = "";
    public string BaseIntermediateOutputPath { get; set; } = "";
    public string AppendPlatformToOutputPath { get; set; } = "";
    public string AppendTargetFrameworkToOutputPath { get; set; } = "";
    public string AppendRuntimeIdentifierToOutputPath { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string ProjectAssetsFile { get; set; } = "";
    public string MSBuildProjectExtensionsPath { get; set; } = "";
    public string ArtifactsPath { get; set; } = "";
    public string UseArtifactsOutput { get; set; } = "";
    public string UseArtifactsIntermediateOutput { get; set; } = "";
    public string IncludeProjectNameInArtifactsPaths { get; set; } = "";
    public string ArtifactsProjectName { get; set; } = "";
    public string ArtifactsPivots { get; set; } = "";
    public string CscToolPath { get; set; } = "";
    public string CscToolExe { get; set; } = "";
    public string RoslynTargetsPath { get; set; } = "";
    public string CSharpCoreTargetsPath { get; set; } = "";
    public string MSBuildToolsPath { get; set; } = "";
    public string EnableNETAnalyzers { get; set; } = "";
    public string AuditMode { get; set; } = "";

    public string NoWarn { get; set; } = "";

    public string AnalysisMode { get; set; } = "";

    public string AnalysisLevel { get; set; } = "";

    public string RunAnalyzers { get; set; } = "";

    public string RunAnalyzersDuringBuild { get; set; } = "";

    public string RunAnalyzersDuringLiveAnalysis { get; set; } = "";

    public string EnforceCodeStyleInBuild { get; set; } = "";

    public string TreatWarningsAsErrors { get; set; } = "";

    public string WarningsAsErrors { get; set; } = "";

    public string WarningsNotAsErrors { get; set; } = "";

    public string CodeAnalysisRuleSet { get; set; } = "";

    public string ResolvedCodeAnalysisRuleSet { get; set; } = "";

    public string CompilerResponseFile { get; set; } = "";

    public string Features { get; set; } = "";

    public string SkipAnalyzers { get; set; } = "";

    public string CheckForOverflowUnderflow { get; set; } = "";

    public string WarningLevel { get; set; } = "";

    public string ErrorLog { get; set; } = "";

    /// <summary>事实根与 Presentation 根：分析器据此决定给哪些源文件出事实；回执留一份，门禁核对两边一致。</summary>
    public string FactRoot { get; set; } = "";

    public string PresentationRoot { get; set; } = "";

    /// <summary>本轮挂上去的分析器程序集；空表示这个工程没有挂分析器（工具自身的构建）。</summary>
    public string AnalyzerAssembly { get; set; } = "";

    /// <summary>Csc 任务经 ProvideCommandLineArgs 回传的完整命令行（原样记录）。</summary>
    public string[]? CscCommandLineArgs { get; set; }

    public ITaskItem[]? ProjectReference { get; set; }

    public ITaskItem[]? TransitiveProjectReferences { get; set; }

    public ITaskItem[]? ResolvedProjectReferencePaths { get; set; }

    public ITaskItem[]? PackageReference { get; set; }

    public ITaskItem[]? FrameworkReference { get; set; }

    public ITaskItem[]? Reference { get; set; }

    public ITaskItem[]? Using { get; set; }

    public ITaskItem[]? InternalsVisibleTo { get; set; }

    public ITaskItem[]? Compile { get; set; }

    public ITaskItem[]? ReferencePathWithRefAssemblies { get; set; }

    public ITaskItem[]? ReferencePathItems { get; set; }

    public ITaskItem[]? EditorConfigFiles { get; set; }

    public ITaskItem[]? GlobalAnalyzerConfigFiles { get; set; }

    public ITaskItem[]? Analyzer { get; set; }

    public ITaskItem[]? AdditionalFiles { get; set; }

    public bool Execute()
    {
        try
        {
            var file = Capture ? CaptureSnapshot() : Write();
            LogMessage("lv6-audit: receipt=" + file);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            LogError($"构建回执写出失败（{ProjectName}）：{exception.Message}");
            return false;
        }
    }

    private void LogMessage(string text)
        => BuildEngine?.LogMessageEvent(new BuildMessageEventArgs(text, "Lv6Audit", nameof(ManifestTask), MessageImportance.Low));

    private void LogError(string text)
        => BuildEngine?.LogErrorEvent(new BuildErrorEventArgs("Lv6Audit", "AuditReceiptWriteFailed", ProjectFullPath, 0, 0, 0, 0, text, "Lv6Audit", nameof(ManifestTask)));

    [SuppressMessage("RoslynAnalysis", "RS1035:Do not do file IO in analyzers", Justification = "MSBuild 任务不是分析器代码：写构建回执是它的职责，运行在 MSBuild 进程里而不是编译器里。")]
    private string Write()
    {
        // 失败关闭：没有拿到编译器命令行，就没有可信的编译器输入。
        var commandLine = CscCommandLineArgs?.Where(argument => !string.IsNullOrEmpty(argument)).ToArray() ?? Array.Empty<string>();
        if (commandLine.Length == 0)
        {
            throw new InvalidOperationException("没有拿到 Csc 命令行（@(CscCommandLineArgs) 为空）：CoreCompile 没有运行，或 Csc 任务被覆盖且未回传 CommandLineArgs。");
        }

        if (string.IsNullOrWhiteSpace(ProjectName) || ProjectName.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            throw new InvalidOperationException("ProjectName 缺失或含路径分隔符。");
        }

        var outputDirectory = Require(OutputDirectory, nameof(OutputDirectory));
        Directory.CreateDirectory(outputDirectory);
        var receipt = AuditReceipt.Build(this, commandLine);
        var file = Path.Combine(outputDirectory, ProjectName + "." + TargetFramework + ".receipt.json");
        Json.WriteAtomic(file, Json.Serialize(receipt));
        File.Delete(SnapshotPath);
        return file;
    }

    internal static string Require(string value, string name)
        => string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException($"{name} 缺失。") : value;

    /// <summary>把单个项类型展开成回执里的数组。</summary>
    internal static JsonArray CollectItems(string itemType, ITaskItem[]? source, RepoRelative repoRelative)
    {
        var array = new JsonArray();
        if (source is null)
        {
            return array;
        }

        foreach (var item in source)
        {
            var metadata = new JsonObject();
            foreach (var name in item.MetadataNames.OfType<string>())
            {
                metadata.Add(name, item.GetMetadata(name));
            }

            var entry = new JsonObject().Add("include", item.ItemSpec);
            if (FileItemTypes.Contains(itemType))
            {
                var fullPath = item.GetMetadata("FullPath");
                entry.Add("path", string.IsNullOrWhiteSpace(fullPath) ? null : repoRelative.Convert(fullPath));
            }

            var definingProject = item.GetMetadata("DefiningProjectFullPath");
            entry.Add("defining_project", string.IsNullOrWhiteSpace(definingProject) ? null : repoRelative.Convert(definingProject));
            entry.Add("metadata", metadata);
            array.Add(entry);
        }

        return array;
    }

    internal static string? OptionalPath(string value, RepoRelative repoRelative)
        => string.IsNullOrWhiteSpace(value) ? null : repoRelative.Convert(Path.GetFullPath(value));
}

/// <summary>仓库内的路径写成仓库相对路径（正斜杠），仓库外的保留绝对路径：回执里不出现本机仓库的绝对路径前缀。</summary>
internal sealed class RepoRelative
{
    private readonly string _root;

    public RepoRelative(string root) => _root = root.Replace('\\', '/').TrimEnd('/') + "/";

    public string? Convert(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return path!.Replace('\\', '/');
        }

        var normalized = full.Replace('\\', '/');
        var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return normalized.StartsWith(_root, comparison) ? normalized.Substring(_root.Length) : normalized;
    }
}
