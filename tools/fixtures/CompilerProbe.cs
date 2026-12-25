// 编译进隔离探针，与产品工程、分析器挂载及基线无关。
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Lv6.Remark.StaticAudit;
using Microsoft.CodeAnalysis.CSharp;

var sdk = args[0];
System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    var path = Path.Combine(sdk, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Run(sdk);

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static void Run(string sdk)
{
    var directory = Directory.GetCurrentDirectory();
    var task = new ManifestTask
    {
        Nonce = "probe", OutputDirectory = directory, ProjectName = "Probe", TargetFramework = "test",
        ProjectFullPath = Path.Combine(directory, "Probe.csproj"), ProjectDirectory = directory,
        RoslynTargetsPath = Path.Combine(sdk, "Roslyn"), MSBuildToolsPath = sdk,
        CSharpCoreTargetsPath = Path.Combine(sdk, "Roslyn", "Microsoft.CSharp.Core.targets"),
        Capture = true,
    };
    if (!task.Execute()) throw new InvalidOperationException("capture");
    var inputs = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd())!;
    foreach (var input in inputs)
    {
        var parsed = CSharpCommandLineParser.Default.Parse(input.Prepend("Source.cs"), directory, null);
        var expected = parsed.CompilationOptions;
        var receipt = new JsonObject();
        task.SealSnapshot(receipt, new JsonObject(), input);
        using var document = JsonDocument.Parse(Json.Compact(receipt));
        var root = document.RootElement;
        var policy = root.GetProperty("warning_options");
        var map = policy.GetProperty("specific").EnumerateObject().Select(p => (p.Name, p.Value.GetString()));
        if (policy.GetProperty("level").GetInt32() != expected.WarningLevel ||
            policy.GetProperty("nullable").GetString() != expected.NullableContextOptions.ToString() ||
            policy.GetProperty("general").GetString() != expected.GeneralDiagnosticOption.ToString() ||
            !map.SequenceEqual(expected.SpecificDiagnosticOptions.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => (p.Key, (string?)p.Value.ToString()))) ||
            !root.GetProperty("csc_config_inputs").EnumerateArray().Select(p => p.GetProperty("path").GetString())
                .SequenceEqual(parsed.AnalyzerConfigPaths))
            throw new InvalidOperationException(string.Join(" ", input));
        Console.WriteLine(JsonSerializer.Serialize(root));
    }
}
