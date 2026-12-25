using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lv6.Remark.StaticAudit;

public sealed partial class ManifestTask
{
    private const string Stage = "TargetsTriggeredByCompilation";
    private string SnapshotPath => Path.Combine(OutputDirectory, $"{Nonce}.{ProjectName}.{TargetFramework}.snapshot");

    private XElement Identity() => new(Stage, new XAttribute("nonce", Nonce),
        new XAttribute("project", ProjectFullPath), new XAttribute("tfm", TargetFramework));

    [SuppressMessage("RoslynAnalysis", "RS1035", Justification = "MSBuild 在编译回调读取输入并封存一次性快照。")]
    private string CaptureSnapshot()
    {
        var snapshot = Identity();
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in AuditReceipt.Properties(this).Members)
            snapshot.Add(new XElement(pair.Key, pair.Value));
        void Collect(string group, ITaskItem[]? items, bool consumed)
        {
            foreach (var item in items ?? Array.Empty<ITaskItem>())
            {
                var path = item.GetMetadata("FullPath");
                var row = new XElement(group, new XAttribute("include", item.ItemSpec),
                    new XAttribute("path", path), new XAttribute("defining_project", item.GetMetadata("DefiningProjectFullPath")));
                if (consumed)
                {
                    if (!hashes.TryGetValue(path, out var hash))
                    {
                        using var stream = File.OpenRead(path);
                        hashes.Add(path, hash = AuditReceipt.Digest(stream));
                    }
                    row.Add(new XAttribute("sha256", hash));
                }
                snapshot.Add(row);
            }
        }
        Collect("EditorConfigFiles", EditorConfigFiles, true);
        Collect("GlobalAnalyzerConfigFiles", GlobalAnalyzerConfigFiles, false);
        if (File.Exists(SnapshotPath))
            throw new InvalidOperationException("本轮配置快照重复。");
        Json.WriteAtomic(SnapshotPath, snapshot.ToString(SaveOptions.DisableFormatting));
        return SnapshotPath;
    }

    [SuppressMessage("RoslynAnalysis", "RS1035", Justification = "MSBuild 仍封存未匹配到快照项的实际输入，交由来源规则判定。")]
    internal void SealSnapshot(JsonObject receipt, JsonObject items, string[] args)
    {
        var snapshot = XElement.Load(SnapshotPath, LoadOptions.PreserveWhitespace);
        if (snapshot.Name != Stage || Identity().Attributes().Any(a => (string?)snapshot.Attribute(a.Name) != a.Value))
            throw new InvalidOperationException("配置快照身份不符。");
        var identity = new JsonObject().Add("stage", Stage);
        foreach (var attr in snapshot.Attributes())
            identity.Add(attr.Name.LocalName, attr.Value);
        receipt.Add("snapshot", identity);
        var props = new JsonObject();
        foreach (var field in AuditReceipt.Properties(this).Members)
            props.Add(field.Key, snapshot.Element(field.Key)?.Value);
        receipt.Add("properties", props);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in new[] { "EditorConfigFiles", "GlobalAnalyzerConfigFiles" })
        {
            var entries = new JsonArray();
            foreach (var row in snapshot.Elements(group))
            {
                var entry = new JsonObject().Add("metadata", new JsonObject());
                foreach (var attr in row.Attributes())
                    entry.Add(attr.Name.LocalName, attr.Value);
                if (row.Attribute("sha256") is { } hash)
                    hashes[row.Attribute("path")!.Value] = hash.Value;
                entries.Add(entry);
            }
            items.Add(group, entries);
        }
        receipt.Add("compiler", CompilerIdentity(snapshot));
        var paths = new JsonArray();
        var warnings = new List<string>();
        var explicitIds = new JsonArray();
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg[0] != '/' && arg[0] != '-') continue;
            var option = arg.Substring(1).Split(':')[0].ToLowerInvariant();
            if (option == "analyzerconfig")
            {
                var raw = arg.Substring(arg.IndexOf(':') + 1);
                int index = 0;
                foreach (var expanded in Parse(new[] { arg }).AnalyzerConfigPaths)
                {
                    // Roslyn 保留 ..，FullPath 已折叠。词法键只用于匹配，另封存实际展开路径供物理核验。
                    var path = Path.GetFullPath(expanded);
                    if (!hashes.TryGetValue(path, out var hash))
                    {
                        using var stream = File.OpenRead(path);
                        hashes.Add(path, hash = AuditReceipt.Digest(stream));
                    }
                    paths.Add(new JsonObject().Add("argv", i).Add("index", index++).Add("raw", raw)
                        .Add("path", expanded).Add("sha256", hash));
                }
            }
            if (option is "warn" or "w" or "nowarn" or "warnaserror" or "warnaserror+" or "warnaserror-"
                or "nullable" or "nullable+" or "nullable-")
            {
                warnings.Add(arg);
                if (arg.IndexOf("LV6", StringComparison.OrdinalIgnoreCase) >= 0)
                    foreach (var id in Parse(new[] { arg }).CompilationOptions.SpecificDiagnosticOptions.Keys)
                        if (id.StartsWith("LV6", StringComparison.OrdinalIgnoreCase)) explicitIds.Add(id);
            }
        }
        receipt.Add("csc_config_inputs", paths).Add("explicit_lv6", explicitIds);
        var options = Parse(warnings).CompilationOptions;
        var specific = new JsonObject();
        foreach (var pair in options.SpecificDiagnosticOptions.OrderBy(p => p.Key, StringComparer.Ordinal))
            specific.Add(pair.Key, pair.Value.ToString());
        receipt.Add("warning_options", new JsonObject().Add("level", options.WarningLevel)
            .Add("nullable", options.NullableContextOptions.ToString()).Add("general", options.GeneralDiagnosticOption.ToString())
            .Add("specific", specific));
    }

    private CSharpCommandLineArguments Parse(IEnumerable<string> args)
    {
        var parsed = CSharpCommandLineParser.Default.Parse(args.Concat(new[] { "Audit.cs" }), ProjectDirectory, null);
        if (parsed.Errors.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidOperationException("无法解析本轮 Csc 参数：" + string.Join(", ", parsed.Errors));
        return parsed;
    }

    private static JsonObject CompilerIdentity(XElement snapshot)
    {
        string Value(string name) => snapshot.Element(name)!.Value;
        var sdk = Value("MSBuildToolsPath");
        var roslyn = Path.Combine(sdk, "Roslyn");
        var csc = Path.Combine(roslyn, "bincore", "csc.dll");
        var parser = typeof(CSharpCommandLineParser).Assembly.Location;
        var version = FileVersionInfo.GetVersionInfo(csc).ProductVersion;
        if (string.IsNullOrEmpty(version) || FileVersionInfo.GetVersionInfo(parser).ProductVersion != version
            || Path.GetDirectoryName(parser) != sdk || Path.GetFullPath(Value("RoslynTargetsPath")) != roslyn
            || Path.GetFullPath(Value("CSharpCoreTargetsPath")) != Path.Combine(roslyn, "Microsoft.CSharp.Core.targets")
            || Value("CscToolPath") != "" || Value("CscToolExe") != "")
            throw new InvalidOperationException($"无法确认 Csc 与解析器的 SDK 身份：{parser}，{version}，{sdk}。");
        return new JsonObject().Add("parser", parser).Add("csc", csc).Add("version", version);
    }
}
