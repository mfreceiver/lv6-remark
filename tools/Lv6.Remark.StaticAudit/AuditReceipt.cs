using System;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Lv6.Remark.StaticAudit;

/// <summary>构建回执的文档形状。字段只增不改义；tools/check_boundaries.py 与 tools/static_gate_common.py 按同一形状读取。</summary>
internal static class AuditReceipt
{
    public const string Schema = "lv6-remark.build-audit";

    public const int Version = 6;

    [SuppressMessage("RoslynAnalysis", "RS1035:Do not do file IO in analyzers", Justification = "回执要如实记录输出程序集是否真的落盘，这是构建期证据的一部分。")]
    public static JsonObject Build(ManifestTask task, string[] commandLine)
    {
        var repoRelative = new RepoRelative(Path.GetFullPath(task.RepositoryRoot));
        var projectDirectory = ManifestTask.Require(task.ProjectDirectory, nameof(task.ProjectDirectory));
        // 回执在 CoreCompile 之后立刻写：这时程序集还在 obj 里、尚未复制到输出目录，所以只核对编译器 /out: 指向的那个文件。
        var compiled = CompileOutput(commandLine, projectDirectory);
        var sarif = string.IsNullOrWhiteSpace(task.ErrorLog) ? null : SarifPath(task.ErrorLog);
        var receipt = new JsonObject()
            .Add("schema", Schema)
            .Add("version", Version)
            .Add("nonce", task.Nonce)
            .Add("written_at_utc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture))
            .Add("project", new JsonObject()
                .Add("name", task.ProjectName)
                .Add("path", repoRelative.Convert(ManifestTask.Require(task.ProjectFullPath, nameof(task.ProjectFullPath))))
                .Add("directory", repoRelative.Convert(projectDirectory))
                .Add("sdk_root", string.IsNullOrWhiteSpace(task.SdkRoot) ? null : repoRelative.Convert(Path.GetFullPath(task.SdkRoot.TrimEnd('/', '\\'))))
                .Add("assembly_name", task.AssemblyName)
                .Add("output_type", task.OutputType)
                .Add("target_framework", task.TargetFramework)
                .Add("lang_version", task.LangVersion)
                .Add("define_constants", task.DefineConstants)
                .Add("nullable", task.Nullable)
                .Add("generate_documentation_file", task.GenerateDocumentationFile)
                .Add("allow_unsafe_blocks", task.AllowUnsafeBlocks)
                .Add("is_test_project", task.IsTestProject)
                .Add("sdk_version", task.SDKVersion)
                .Add("msbuild_version", task.MSBuildVersion)
                .Add("configuration", task.Configuration)
                .Add("platform", task.Platform)
                .Add("intermediate_output_path", repoRelative.Convert(Path.GetFullPath(Path.Combine(projectDirectory, task.IntermediateOutputPath))))
                .Add("output_assembly", string.IsNullOrWhiteSpace(task.TargetPath) ? null : repoRelative.Convert(Path.GetFullPath(task.TargetPath)))
                .Add("compile_output_assembly", compiled is null ? null : repoRelative.Convert(compiled))
                .Add("compile_output_assembly_exists", compiled is not null && File.Exists(compiled))
                .Add("csc_command_line_args", new JsonArray().With(commandLine.Select(argument => (object?)argument))));

        receipt.Add("sarif", sarif);
        // 此时 Csc 已经关闭 ErrorLog。把整份字节的摘要写入独立回执，保留所有文件、事实及心跳的绑定。
        using (var stream = sarif is null ? null : File.OpenRead(sarif))
        {
            receipt.Add("sarif_sha256", stream is null ? null : Digest(stream));
        }

        var items = Items(task, repoRelative);
        task.SealSnapshot(receipt, items, commandLine);
        receipt.Add("analyzer_assembly", ManifestTask.OptionalPath(task.AnalyzerAssembly, repoRelative));
        receipt.Add("fact_root", repoRelative.Convert(task.FactRoot));
        receipt.Add("presentation_root", repoRelative.Convert(task.PresentationRoot));
        receipt.Add("items", items);
        return receipt;
    }

    internal static string Digest(Stream stream)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    internal static JsonObject Properties(ManifestTask task) =>
        new JsonObject()
            .Add("GeneratedMSBuildEditorConfigFile", task.GeneratedMSBuildEditorConfigFile)
            .Add("NoWarn", task.NoWarn)
            .Add("AnalysisMode", task.AnalysisMode)
            .Add("AnalysisLevel", task.AnalysisLevel)
            .Add("RunAnalyzers", task.RunAnalyzers)
            .Add("RunAnalyzersDuringBuild", task.RunAnalyzersDuringBuild)
            .Add("RunAnalyzersDuringLiveAnalysis", task.RunAnalyzersDuringLiveAnalysis)
            .Add("EnforceCodeStyleInBuild", task.EnforceCodeStyleInBuild)
            .Add("TreatWarningsAsErrors", task.TreatWarningsAsErrors)
            .Add("WarningsAsErrors", task.WarningsAsErrors)
            .Add("WarningsNotAsErrors", task.WarningsNotAsErrors)
            .Add("CodeAnalysisRuleSet", task.CodeAnalysisRuleSet)
            .Add("ResolvedCodeAnalysisRuleSet", task.ResolvedCodeAnalysisRuleSet)
            .Add("CompilerResponseFile", task.CompilerResponseFile)
            .Add("Features", task.Features)
            .Add("SkipAnalyzers", task.SkipAnalyzers)
            .Add("CheckForOverflowUnderflow", task.CheckForOverflowUnderflow)
            .Add("WarningLevel", task.WarningLevel)
            .Add("PlatformName", task.PlatformName)
            .Add("BaseIntermediateOutputPath", task.BaseIntermediateOutputPath)
            .Add("AppendPlatformToOutputPath", task.AppendPlatformToOutputPath)
            .Add("AppendTargetFrameworkToOutputPath", task.AppendTargetFrameworkToOutputPath)
            .Add("AppendRuntimeIdentifierToOutputPath", task.AppendRuntimeIdentifierToOutputPath)
            .Add("RuntimeIdentifier", task.RuntimeIdentifier)
            .Add("ProjectAssetsFile", task.ProjectAssetsFile)
            .Add("MSBuildProjectExtensionsPath", task.MSBuildProjectExtensionsPath)
            .Add("ArtifactsPath", task.ArtifactsPath)
            .Add("UseArtifactsOutput", task.UseArtifactsOutput)
            .Add("UseArtifactsIntermediateOutput", task.UseArtifactsIntermediateOutput)
            .Add("IncludeProjectNameInArtifactsPaths", task.IncludeProjectNameInArtifactsPaths)
            .Add("ArtifactsProjectName", task.ArtifactsProjectName)
            .Add("ArtifactsPivots", task.ArtifactsPivots)
            .Add("CscToolPath", task.CscToolPath)
            .Add("CscToolExe", task.CscToolExe)
            .Add("RoslynTargetsPath", task.RoslynTargetsPath)
            .Add("CSharpCoreTargetsPath", task.CSharpCoreTargetsPath)
            .Add("MSBuildToolsPath", task.MSBuildToolsPath)
            .Add("EnableNETAnalyzers", task.EnableNETAnalyzers)
            .Add("AuditMode", task.AuditMode)
            .Add("Configuration", task.Configuration)
            .Add("Platform", task.Platform)
            .Add("IntermediateOutputPath", task.IntermediateOutputPath);

    private static JsonObject Items(ManifestTask task, RepoRelative repoRelative) =>
        new JsonObject()
            .Add("ProjectReference", ManifestTask.CollectItems("ProjectReference", task.ProjectReference, repoRelative))
            .Add("_TransitiveProjectReferences", ManifestTask.CollectItems("_TransitiveProjectReferences", task.TransitiveProjectReferences, repoRelative))
            .Add("_ResolvedProjectReferencePaths", ManifestTask.CollectItems("_ResolvedProjectReferencePaths", task.ResolvedProjectReferencePaths, repoRelative))
            .Add("PackageReference", ManifestTask.CollectItems("PackageReference", task.PackageReference, repoRelative))
            .Add("FrameworkReference", ManifestTask.CollectItems("FrameworkReference", task.FrameworkReference, repoRelative))
            .Add("Reference", ManifestTask.CollectItems("Reference", task.Reference, repoRelative))
            .Add("Using", ManifestTask.CollectItems("Using", task.Using, repoRelative))
            .Add("InternalsVisibleTo", ManifestTask.CollectItems("InternalsVisibleTo", task.InternalsVisibleTo, repoRelative))
            .Add("Compile", ManifestTask.CollectItems("Compile", task.Compile, repoRelative))
            .Add("ReferencePathWithRefAssemblies", ManifestTask.CollectItems("ReferencePathWithRefAssemblies", task.ReferencePathWithRefAssemblies, repoRelative))
            .Add("ReferencePath", ManifestTask.CollectItems("ReferencePath", task.ReferencePathItems, repoRelative))
            .Add("Analyzer", ManifestTask.CollectItems("Analyzer", task.Analyzer, repoRelative))
            .Add("AdditionalFiles", ManifestTask.CollectItems("AdditionalFiles", task.AdditionalFiles, repoRelative));

    /// <summary>从 csc 命令行里取 <c>/out:</c>（可能带引号、相对工程目录）：这是编译器实际写出的程序集。</summary>
    private static string? CompileOutput(string[] commandLine, string projectDirectory)
    {
        string? output = null;
        foreach (var argument in commandLine)
        {
            if (argument.StartsWith("/out:", StringComparison.OrdinalIgnoreCase))
            {
                output = argument.Substring(5).Trim('"');
            }
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        return Path.GetFullPath(Path.Combine(projectDirectory, output));
    }

    /// <summary>ErrorLog 的值形如“路径,version=2.1”：去掉逗号之后的选项部分，只留路径。</summary>
    private static string SarifPath(string errorLog)
    {
        var comma = errorLog.IndexOf(',');
        return comma < 0 ? errorLog : errorLog.Substring(0, comma);
    }
}
