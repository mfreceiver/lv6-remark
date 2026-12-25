using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Lv6.Remark.StaticAudit;

/// <summary>
/// 架构边界审计分析器（D129）：在真实编译里提取事实，不做任何裁定。
/// 门禁（tools/check_boundaries.py）挂上本分析器后，每个编译恰好产出一条心跳 <see cref="HeartbeatId"/>；
/// 源文件里的分层事实逐条报成 <see cref="FactId"/>，落到 SARIF 后由门禁按策略裁定。
/// 构建没有带 <c>build_property.Lv6AuditNonce</c> 时，本分析器什么都不报。
/// 两条诊断都是 Info 且不可配置：没有任何编辑器配置或命令行开关能把它们调成静默。
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class Lv6AuditAnalyzer : DiagnosticAnalyzer
{
    public const string HeartbeatId = "LV6A000";

    public const string FactId = "LV6B001";

    /// <summary>心跳属性的 schema：门禁按它校验字段，字段只追加不改名。</summary>
    public const string HeartbeatSchema = "lv6-remark.audit-heartbeat/1";

    /// <summary>受看根命名空间：对它们的引用才登记。</summary>
    public static readonly string[] WatchedRoots = { "Lv6.Remark.Hosting", "Lv6.Remark.Presentation", "Avalonia" };

    private static readonly string[] DiagnosticIds = { HeartbeatId, FactId };

    private const string Category = "lv6-audit";
    private const string NonceOption = "build_property.Lv6AuditNonce";
    private const string ProjectOption = "build_property.Lv6AuditProject";
    private const string FactRootOption = "build_property.Lv6AuditFactRoot";
    private const string PresentationRootOption = "build_property.Lv6AuditPresentationRoot";
    private const string InternalsVisibleToTypeName = "System.Runtime.CompilerServices.InternalsVisibleToAttribute";
    private const string SuppressMessageTypeName = "System.Diagnostics.CodeAnalysis.SuppressMessageAttribute";

    private const string UnconditionalSuppressMessageTypeName = "System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessageAttribute";
    private const string GeneratedCodeTypeName = "System.CodeDom.Compiler.GeneratedCodeAttribute";

    private static readonly DiagnosticDescriptor HeartbeatDescriptor = new DiagnosticDescriptor(
        HeartbeatId,
        "lv6-remark 架构边界审计心跳",
        "lv6-audit heartbeat: project={0} nonce={1} trees={2} facts={3}",
        Category,
        DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "每个被审计的编译恰好一条，tools/check_boundaries.py 用它核对本轮令牌、诊断选项与完整性.",
        helpLinkUri: null,
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable, WellKnownDiagnosticTags.CompilationEnd });

    private static readonly DiagnosticDescriptor FactDescriptor = new DiagnosticDescriptor(
        FactId,
        "lv6-remark 架构边界事实",
        "lv6-audit {0}: {1}",
        Category,
        DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "源文件里与分层有关的事实（using、引用、命名空间声明、#define、反射字符串、partial），只提取不裁定.",
        helpLinkUri: null,
        customTags: new[] { WellKnownDiagnosticTags.NotConfigurable });

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(HeartbeatDescriptor, FactDescriptor);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(start =>
        {
            var global = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
            var nonce = Option(global, NonceOption);
            if (nonce.Length == 0)
            {
                // 不是被门禁审计的构建。
                return;
            }

            var audit = new CompilationAudit
            {
                Nonce = nonce,
                Project = Option(global, ProjectOption),
                Recommended = string.Equals(Option(global, "build_property.Lv6AuditMode"), "recommended", StringComparison.OrdinalIgnoreCase),
                FactRoot = WithTrailingSlash(Option(global, FactRootOption)),
                PresentationRoot = WithTrailingSlash(Option(global, PresentationRootOption)),
            };

            start.RegisterSyntaxNodeAction(audit.ScanTree, SyntaxKind.CompilationUnit);
            start.RegisterCompilationEndAction(audit.ScanCompilationEnd);
        });
    }

    private static string Option(AnalyzerConfigOptions options, string key) =>
        options.TryGetValue(key, out var value) && value is not null ? value.Trim() : "";

    private static string WithTrailingSlash(string path) =>
        path.Length == 0 || path.EndsWith("/", StringComparison.Ordinal) ? path : path + "/";

    private static string Slash(string path) => path.Replace('\\', '/');

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static int LineOf(Location location) =>
        location.SourceTree is null ? 0 : location.GetLineSpan().StartLinePosition.Line + 1;

    internal static string Sha256(string text)
    {
        using (var hash = SHA256.Create())
        {
            var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(text));
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var value in bytes)
            {
                builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }
    }

    private static Fact MakeFact(Location location, string kind, string message, params (string Key, string Value)[] properties)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string?>();
        builder["kind"] = kind;
        foreach (var (key, value) in properties)
        {
            builder[key] = value;
        }

        return new Fact(location, kind, message, builder.ToImmutable());
    }

    /// <summary>
    /// 编译期配置里针对本分析器两条诊断的全部条目：全局一条 + 逐文件条目，取自编译器自己的选项提供者
    /// （.editorconfig、.globalconfig、命令行在这里合流后的最终视图）。
    /// </summary>
    private static IEnumerable<(string File, string Key, string Severity)> ConfiguredOptions(Compilation compilation)
    {
        var result = new List<(string, string, string)>();
        foreach (var pair in compilation.Options.SpecificDiagnosticOptions)
        {
            if (pair.Key.StartsWith("LV6", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(("commandline", pair.Key, pair.Value.ToString()));
            }
        }

        var provider = compilation.Options.SyntaxTreeOptionsProvider;
        if (provider is not null)
        {
            foreach (var id in DiagnosticIds)
            {
                if (provider.TryGetGlobalDiagnosticValue(id, default, out var globalSeverity))
                {
                    result.Add(("", id, globalSeverity.ToString()));
                }

                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (provider.TryGetDiagnosticValue(tree, id, default, out var severity))
                    {
                        result.Add((Slash(tree.FilePath ?? ""), id, severity.ToString()));
                    }
                }
            }
        }

        result.Sort((left, right) => string.CompareOrdinal(left.Item1 + "\0" + left.Item2, right.Item1 + "\0" + right.Item2));
        return result;
    }

    /// <summary>
    /// 受看命名空间里全部类型的显示名：用于把字符串字面量判定为「精确类型全名的反射目标」。
    /// 只在存在像上层类型全名的字符串时才枚举一次。
    /// </summary>
    private static Dictionary<string, string> CollectWatchedTypeNames(Compilation compilation)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = WatchedRoots;
        VisitNamespaces(compilation.Assembly.GlobalNamespace);
        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
            {
                VisitNamespaces(assembly.GlobalNamespace);
            }
        }

        return names;

        bool Watched(string namespaceName) =>
            roots.Any(root => namespaceName == root || namespaceName.StartsWith(root + ".", StringComparison.Ordinal));

        bool PrefixOfWatched(string namespaceName) => roots.Any(root => root.StartsWith(namespaceName + ".", StringComparison.Ordinal));

        void VisitNamespaces(INamespaceSymbol ns)
        {
            foreach (var child in ns.GetNamespaceMembers())
            {
                var name = child.ToDisplayString();
                if (Watched(name) || PrefixOfWatched(name))
                {
                    VisitNamespaces(child);
                }
            }

            if (ns.IsGlobalNamespace || !Watched(ns.ToDisplayString()))
            {
                return;
            }

            foreach (var type in ns.GetTypeMembers())
            {
                VisitType(type);
            }
        }

        void VisitType(INamedTypeSymbol type)
        {
            names[type.ToDisplayString()] = type.TypeKind.ToString();
            foreach (var nested in type.GetTypeMembers())
            {
                VisitType(nested);
            }
        }
    }

    private sealed class CompilationAudit
    {
        private readonly ConcurrentQueue<Suppression> _suppressions = new();
        private readonly ConcurrentQueue<ReflectionCandidate> _reflectionCandidates = new();
        private readonly ConcurrentQueue<ScanFailure> _scanFailures = new();
        private int _factCount;
        private int _fileCount;
        private int _generatedCount;

        public string Nonce = "";

        public string Project = "";

        public bool Recommended;

        /// <summary>事实根（绝对路径、正斜杠、以 / 结尾）：只有它下面的源文件才提取带位置的事实。</summary>
        public string FactRoot = "";

        /// <summary>Presentation 目录：它下面的文件不受限，只登记 global using 与 partial。</summary>
        public string PresentationRoot = "";

        public void ScanTree(SyntaxNodeAnalysisContext context)
        {
            var tree = context.Node.SyntaxTree;
            var path = Slash(tree.FilePath ?? "");
            var root = (CompilationUnitSyntax)context.Node;
            try
            {
                var generated = ClassifyGenerated(
                    context.Compilation.Options!.SyntaxTreeOptionsProvider!.IsGenerated(tree, context.CancellationToken),
                    tree,
                    root);
                ScanSuppressions(root, context.SemanticModel, path);
                var inFactRoot = InFactRoot(path);
                var restricted = inFactRoot && !IsPresentation(path);
                if (inFactRoot && !IsGeneratedCodeDirectory(path))
                {
                    var scanner = new FactScanner(context.SemanticModel, path, WatchedRoots, fact => ReportFact(fact, diagnostic => context.ReportDiagnostic(diagnostic)));
                    scanner.Scan(restricted);
                    CollectReflectionCandidates(root, path);
                }

                if (generated != "no")
                {
                    Interlocked.Increment(ref _generatedCount);
                }

                // file 事实最后报：它在 SARIF 里出现即表示这棵树已经整棵扫完。
                var properties = new List<(string Key, string Value)>
                {
                    ("path", path), ("sha256", Sha256(tree.GetText().ToString())), ("generated", generated),
                };
                if (Recommended)
                {
                    var config = context.Options.AnalyzerConfigOptionsProvider.GetOptions(tree);
                    properties.Add(("generated_by_config", Option(config, "generated_code").ToLowerInvariant()));
                    // 仅标出命中虚拟行号时需要打开的物理文件；指纹任务再用 Roslyn 做精确逆映射。
                    var mappings = tree.GetLineMappings().Where(m => m.MappedSpan.IsValid)
                        .Select(m => new JsonObject().Add("path", m.MappedSpan.Path)
                            .Add("start", m.MappedSpan.StartLinePosition.Line + 1).Add("end", m.MappedSpan.EndLinePosition.Line + 1));
                    properties.Add(("line_mappings", Json.Compact(new JsonArray().With(mappings))));
                    // 两个 partial 部件共享 docid，直接沿用抑制事实对当前声明、实现及其访问器的绑定。
                    properties.Add(("partial_members", Json.Compact(SuppressionScope.PartialMembers(root, context.SemanticModel))));
                }
                ReportFact(MakeFact(Location.None, "file", path, properties.ToArray()), diagnostic => context.ReportDiagnostic(diagnostic));
                Interlocked.Increment(ref _fileCount);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // 不报 file 事实：这棵树在 SARIF 里缺席，门禁的完整性检查判 2。
                _scanFailures.Enqueue(new ScanFailure(path, exception.GetType().Name + ": " + exception.Message));
            }
        }

        /// <summary>
        /// 生成代码分类，供门禁豁免使用，顺序为强证据优先：<c>marked</c>（editorconfig 的
        /// <c>generated_code = true</c>，只有编译器看得到）、<c>name</c>（编译器自己的生成文件名约定）、
        /// <c>header</c>（文件首部的 auto-generated 注释）、<c>no</c>。
        /// </summary>
        private static string ClassifyGenerated(GeneratedKind kind, SyntaxTree tree, CompilationUnitSyntax root)
        {
            if (kind == GeneratedKind.MarkedGenerated)
            {
                return "marked";
            }

            var name = Path.GetFileName(tree.FilePath ?? "");
            if (name.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase))
            {
                return "name";
            }

            var leading = root.GetLeadingTrivia().ToFullString();
            return leading.IndexOf("<auto-generated", StringComparison.OrdinalIgnoreCase) >= 0 ? "header" : "no";
        }

        /// <summary>登记源码指令和有语义绑定的抑制特性。生成器的虚拟树由消费者与 Compile 清单区分。</summary>
        private void ScanSuppressions(CompilationUnitSyntax root, SemanticModel model, string path)
        {
            if (IsGeneratedCodeDirectory(path))
            {
                return;
            }

            void Record(string kind, Location location, string codes, string scope, string detail = "") =>
                _suppressions.Enqueue(new Suppression(kind, path, LineOf(location), codes, detail, scope));

            foreach (var trivia in root.GetLeadingTrivia())
            {
                if ((trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                    && trivia.ToString().IndexOf("<auto-generated", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Record("auto_generated", trivia.GetLocation(), "", "file");
                    break;
                }
            }

            foreach (var (kind, directive, codes, scope) in SuppressionScope.Directives(root, model))
            {
                Record(kind, directive.GetLocation(), codes, scope);
            }

            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                var constructor = model.GetSymbolInfo(attribute).Symbol as IMethodSymbol;
                var type = constructor?.ContainingType.ToDisplayString();
                if (type == GeneratedCodeTypeName)
                {
                    foreach (var scope in SuppressionScope.AttributeTargets(attribute, model))
                    {
                        Record("generated_code_attribute", attribute.GetLocation(), "", scope);
                    }
                    continue;
                }

                if (type is not (SuppressMessageTypeName or UnconditionalSuppressMessageTypeName)
                    || model.GetOperation(attribute) is not IAttributeOperation { Operation: IObjectCreationOperation creation })
                {
                    continue;
                }

                string Argument(string name) => creation.Arguments
                    .First(arg => string.Equals(arg.Parameter?.Name, name, StringComparison.OrdinalIgnoreCase))
                    .Value.ConstantValue.Value as string ?? "";
                var detail = new JsonArray().Add(Argument("category"));
                foreach (var arg in attribute.ArgumentList!.Arguments.Where(arg => arg.NameEquals is not null)
                             .OrderBy(arg => arg.NameEquals!.Name.Identifier.ValueText, StringComparer.Ordinal))
                {
                    var property = arg.NameEquals!.Name.Identifier.ValueText;
                    if (property != "Justification")
                    {
                        detail.Add(property).Add(model.GetConstantValue(arg.Expression).Value as string);
                    }
                }

                var kind = type == SuppressMessageTypeName ? "suppressmessage" : "unconditional_suppressmessage";
                var rule = Argument("checkId").Split(':')[0];
                foreach (var scope in SuppressionScope.AttributeTargets(attribute, model))
                {
                    Record(kind, attribute.GetLocation(), rule, scope, Json.Compact(detail));
                }
            }
        }

        private void CollectReflectionCandidates(SyntaxNode root, string path)
        {
            foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>()
                         .Where(literal => literal.IsKind(SyntaxKind.StringLiteralExpression) && literal.Token.Value is string))
            {
                var value = (string)literal.Token.Value!;
                if (LooksWatched(value))
                {
                    _reflectionCandidates.Enqueue(new ReflectionCandidate(value, path, LineOf(literal.GetLocation()), literal.GetLocation()));
                }
            }
        }

        private static bool LooksWatched(string text)
        {
            var value = text.Trim();
            while (value.StartsWith("@", StringComparison.Ordinal) || value.StartsWith("global::", StringComparison.Ordinal))
            {
                value = value.StartsWith("@", StringComparison.Ordinal) ? value.Substring(1) : value.Substring("global::".Length);
            }

            return value.StartsWith("Lv6.", StringComparison.Ordinal) || value.StartsWith("Avalonia", StringComparison.Ordinal);
        }

        public void ScanCompilationEnd(CompilationAnalysisContext context)
        {
            var compilation = context.Compilation;

            // 程序集级与模块级属性不挂在任何树的动作之外：按声明位置逐个登记。
            var ivt = new JsonArray();
            foreach (var attribute in compilation.Assembly.GetAttributes())
            {
                AddInternalsVisibleTo(attribute, ivt);
            }

            foreach (var module in compilation.Assembly.Modules)
            {
                foreach (var attribute in module.GetAttributes())
                {
                    AddInternalsVisibleTo(attribute, ivt);
                }
            }

            if (!_reflectionCandidates.IsEmpty)
            {
                var watchedTypeNames = CollectWatchedTypeNames(compilation);
                foreach (var candidate in _reflectionCandidates.OrderBy(item => item.Path, StringComparer.Ordinal).ThenBy(item => item.Line))
                {
                    if (watchedTypeNames.TryGetValue(candidate.Text, out var kind))
                    {
                        ReportFact(MakeFact(candidate.Location, "reflection", candidate.Path + ":" + Number(candidate.Line), ("path", candidate.Path), ("line", Number(candidate.Line)), ("text", candidate.Text), ("target_kind", kind)), diagnostic => context.ReportDiagnostic(diagnostic));
                    }
                }
            }

            var options = new JsonArray();
            foreach (var entry in ConfiguredOptions(compilation))
            {
                options.Add(new JsonObject().Add("file", entry.File).Add("key", entry.Key).Add("severity", entry.Severity));
            }

            var suppressions = new JsonArray();
            foreach (var suppression in _suppressions.OrderBy(item => item.File, StringComparer.Ordinal).ThenBy(item => item.Line).ThenBy(item => item.Kind, StringComparer.Ordinal))
            {
                suppressions.Add(new JsonObject().Add("kind", suppression.Kind).Add("file", suppression.File)
                    .Add("line", Number(suppression.Line)).Add("codes", suppression.Codes)
                    .Add("detail", suppression.Detail).Add("scope", suppression.Scope));
            }

            var failures = new JsonArray();
            foreach (var failure in _scanFailures.OrderBy(item => item.File, StringComparer.Ordinal))
            {
                failures.Add(new JsonObject().Add("file", failure.File).Add("error", failure.Error));
            }

            var watchedRoots = new JsonArray();
            foreach (var root in WatchedRoots)
            {
                watchedRoots.Add(root);
            }

            var trees = compilation.SyntaxTrees.Count();
            var heartbeat = new JsonObject()
                .Add("schema", HeartbeatSchema)
                .Add("nonce", Nonce)
                .Add("project", Project)
                .Add("assembly", compilation.AssemblyName ?? "")
                .Add("sdk", typeof(CSharpCompilation).Assembly.GetName().Version?.ToString() ?? "")
                .Add("trees", trees)
                .Add("files", _fileCount)
                .Add("generated", _generatedCount)
                .Add("facts", _factCount)
                .Add("watched_roots", Json.Compact(watchedRoots))
                .Add("fact_root", FactRoot)
                .Add("presentation_root", PresentationRoot)
                .Add("options", Json.Compact(options))
                .Add("suppressions", Json.Compact(suppressions))
                .Add("ivt", Json.Compact(ivt))
                .Add("scan_failures", Json.Compact(failures));

            if (Recommended)
            {
                heartbeat.Add("diagnostic_options", Json.Compact(new JsonArray().With(compilation.Options.SpecificDiagnosticOptions
                    .Where(pair => pair.Value != ReportDiagnostic.Default)
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new JsonObject().Add("id", pair.Key).Add("value", pair.Value.ToString())))));
                heartbeat.Add("general_diagnostic_option", compilation.Options.GeneralDiagnosticOption.ToString());
            }
            var properties = ImmutableDictionary.CreateBuilder<string, string?>();
            foreach (var member in heartbeat.Members)
            {
                properties[member.Key] = member.Value as string ?? Json.Compact(member.Value);
            }

            context.ReportDiagnostic(Diagnostic.Create(HeartbeatDescriptor, Location.None, properties.ToImmutable(), Project, Nonce, trees, _factCount));
        }

        private static void AddInternalsVisibleTo(AttributeData attribute, JsonArray ivt)
        {
            if (attribute.AttributeClass is null
                || !string.Equals(attribute.AttributeClass.OriginalDefinition.ToDisplayString(), InternalsVisibleToTypeName, StringComparison.Ordinal))
            {
                return;
            }

            var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? Location.None;
            ivt.Add(new JsonObject()
                .With(("target", attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value?.ToString() ?? "" : ""),
                    ("file", location.SourceTree is null ? "" : Slash(location.SourceTree.FilePath)),
                    ("line", Number(LineOf(location)))));
        }

        private bool InFactRoot(string path) =>
            FactRoot.Length > 0 && path.StartsWith(FactRoot, StringComparison.OrdinalIgnoreCase);

        /// <summary>工程目录下 obj/、bin/ 里的树（生成器输出、程序集信息）不出分层事实，不扫描其裸 pragma，只出 file 事实。</summary>
        private static bool IsGeneratedCodeDirectory(string path)
        {
            var segments = path.Split('/');
            return segments.Any(segment => segment == "obj" || segment == "bin");
        }

        private bool IsPresentation(string path) =>
            PresentationRoot.Length > 0 && path.StartsWith(PresentationRoot, StringComparison.OrdinalIgnoreCase);

        private void ReportFact(Fact fact, Action<Diagnostic> report)
        {
            Interlocked.Increment(ref _factCount);
            report(Diagnostic.Create(FactDescriptor, fact.Location, fact.Properties, fact.Kind, fact.Message));
        }

        private readonly struct Suppression
        {
            public Suppression(string kind, string file, int line, string codes, string detail, string scope)
            {
                Kind = kind;
                File = file;
                Line = line;
                Codes = codes;
                Detail = detail;
                Scope = scope;
            }

            public string Kind { get; }

            public string File { get; }

            public int Line { get; }

            public string Codes { get; }

            public string Detail { get; }

            public string Scope { get; }
        }

        private readonly struct ReflectionCandidate
        {
            public ReflectionCandidate(string text, string path, int line, Location location)
            {
                Text = text;
                Path = path;
                Line = line;
                Location = location;
            }

            public string Text { get; }

            public string Path { get; }

            public int Line { get; }

            public Location Location { get; }
        }

        private readonly struct ScanFailure
        {
            public ScanFailure(string file, string error)
            {
                File = file;
                Error = error;
            }

            public string File { get; }

            public string Error { get; }
        }
    }
}
