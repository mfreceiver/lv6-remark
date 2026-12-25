using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Lv6.Remark.StaticAudit;

/// <summary>用本轮编译的预处理符号解析 SARIF 命中的源文件。每个文件只建一棵语法树。</summary>
public sealed class DiagnosticFingerprintTask : ITask
{
    [Required] public string RequestFile { get; set; } = "";
    [Required] public string OutputFile { get; set; } = "";
    public IBuildEngine? BuildEngine { get; set; }
    public ITaskHost? HostObject { get; set; }

    public bool Execute()
    {
        var request = XDocument.Load(RequestFile).Root!;
        var result = new JsonArray();
        foreach (var project in request.Elements("project"))
        {
            var symbols = ((string)project.Attribute("defines")!).Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (!LanguageVersionFacts.TryParse((string)project.Attribute("language")!, out var language))
            {
                throw new InvalidDataException("无法解析编译器语言版本。");
            }
            var options = new CSharpParseOptions(language, preprocessorSymbols: symbols);
            foreach (var file in project.Elements("file"))
            {
                var path = (string)file.Attribute("path")!;
                using var stream = new MemoryStream(Convert.FromBase64String(file.Element("source")!.Value));
                var tree = CSharpSyntaxTree.ParseText(SourceText.From(stream, Encoding.UTF8), options, path);
                if (Lv6AuditAnalyzer.Sha256(tree.GetText().ToString()) != (string)file.Attribute("sha256")!)
                {
                    throw new InvalidDataException("源文件与编译时摘要不符：" + path);
                }
                var root = tree.GetRoot();
                var partials = file.Elements("partial").ToDictionary(p => (int)p.Attribute("position")!, p => (string)p.Attribute("identity")!);
                foreach (var hit in file.Elements("hit"))
                foreach (var position in PhysicalPositions(tree, hit).Distinct())
                {
                    var node = root.FindToken(position).Parent!;
                    var member = node.AncestorsAndSelf().FirstOrDefault(n => n is MemberDeclarationSyntax or AccessorDeclarationSyntax) ?? root;
                    var site = node.AncestorsAndSelf().TakeWhile(n => n != member)
                        .FirstOrDefault(n => Callee(n) is not null) ?? node;
                    var scope = ScopePath(site, member);
                    var callee = Callee(site);
                    var tokens = site == member ? Header(member) : Tokens(site);
                    int ordinal = 0;
                    foreach (var candidate in member.DescendantNodes(n => n == member || n is not (MemberDeclarationSyntax or AccessorDeclarationSyntax)))
                    {
                        if (candidate == site || candidate.SpanStart > site.SpanStart)
                        {
                            break;
                        }
                        var same = callee is null ? candidate.RawKind == site.RawKind && Tokens(candidate) == tokens : Callee(candidate) == callee;
                        if (same && ScopePath(candidate, member) == scope)
                        {
                            ordinal++;
                        }
                    }
                    var physical = tree.GetText().Lines.GetLinePosition(position);
                    result.Add(new JsonObject().Add("index", (int)hit.Attribute("index")!)
                        .Add("file", (string)file.Attribute("relative")!).Add("line", physical.Line + 1).Add("column", physical.Character + 1)
                        .Add("member", MemberId(member, partials)).Add("scope", scope).Add("tokens", tokens).Add("ordinal", ordinal));
                }
            }
        }
        Json.WriteAtomic(OutputFile, Json.Serialize(new JsonObject().Add("nonce", (string)request.Attribute("nonce")!).Add("sites", result)));
        return true;
    }

    // #line 既可映射行号，也可映射列。用 Roslyn 的正向映射复核候选位置，可处理增强型行指令。
    // 直接坐标和行映射可能重合，也可能指向不同声明。保留所有不同位置，交给索引检查拒绝歧义。
    private static IEnumerable<int> PhysicalPositions(SyntaxTree tree, XElement hit)
    {
        var line = (int)hit.Attribute("line")! - 1;
        var column = (int)hit.Attribute("column")! - 1;
        var lines = tree.GetText().Lines;
        if ((bool)hit.Attribute("direct")! && line < lines.Count && column <= lines[line].Span.Length)
        {
            var position = lines[line].Start + column;
            if (Matches(position))
            {
                yield return position;
            }
        }
        foreach (var mapping in tree.GetLineMappings())
        {
            var mapped = mapping.MappedSpan;
            if (!mapped.IsValid || line < mapped.StartLinePosition.Line || line > mapped.EndLinePosition.Line)
            {
                continue;
            }
            var physical = mapping.Span.Start.Line + line - mapped.StartLinePosition.Line;
            if (physical >= lines.Count)
            {
                continue;
            }
            var sourceLine = lines[physical];
            for (var i = sourceLine.Start; i <= sourceLine.End; i++)
            {
                if (Matches(i))
                {
                    yield return i;
                }
            }
        }

        bool Matches(int position)
        {
            var mapped = tree.GetMappedLineSpan(new TextSpan(position, 0));
            var path = mapped.Path.Replace('\\', '/');
            var expected = (string)hit.Attribute("mapped")!;
            return mapped.StartLinePosition == new LinePosition(line, column)
                && (expected == path || (!Path.IsPathRooted(path) && expected.EndsWith("/" + path, StringComparison.Ordinal)));
        }
    }

    private static string Tokens(SyntaxNode node) => string.Join("\u001f", node.DescendantTokens().Select(t => t.Text));

    private static string Header(SyntaxNode node)
    {
        // 类型、方法和属性只取声明头，命名空间和外层类型不会因兄弟成员变动而改键。
        return string.Join("\u001f", node.DescendantTokens(n => n == node || n is not (MemberDeclarationSyntax or BlockSyntax
                or AccessorListSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax))
            .TakeWhile(t => !t.IsKind(SyntaxKind.OpenBraceToken) && !t.IsKind(SyntaxKind.SemicolonToken)).Select(t => t.Text));
    }

    private static string MemberId(SyntaxNode member, Dictionary<int, string> partials)
    {
        var parts = new Stack<string>();
        foreach (var ancestor in member.AncestorsAndSelf())
        {
            if (ancestor is MemberDeclarationSyntax or AccessorDeclarationSyntax)
            {
                if (partials.TryGetValue(ancestor.SpanStart, out var identity))
                {
                    parts.Push(identity);
                    break;
                }
                parts.Push(ancestor.Kind() + ":" + Header(ancestor));
            }
        }
        return parts.Count == 0 ? "file" : string.Join("/", parts);
    }

    // 一个调用/构造语法只计一次。限定名和非限定名共用最右名称，类型别名见 ARCHITECTURE.md §7 B3。
    private static string? Callee(SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax call => call.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax m => m.Name.Identifier.ValueText,
            SimpleNameSyntax n => n.Identifier.ValueText,
            _ => null,
        },
        ObjectCreationExpressionSyntax creation => "new:" + (creation.Type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
            SimpleNameSyntax n => n.Identifier.ValueText,
            _ => Tokens(creation.Type),
        }),
        ImplicitObjectCreationExpressionSyntax => "new:()",
        _ => null,
    };

    private static bool IsScope(SyntaxNode n) => n is IfStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax
        or ConditionalExpressionSyntax or ConditionalAccessExpressionSyntax or TryStatementSyntax or CatchClauseSyntax
        or ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax
        or UsingStatementSyntax or LockStatementSyntax or FixedStatementSyntax or AnonymousFunctionExpressionSyntax
        or LocalFunctionStatementSyntax || n.IsKind(SyntaxKind.LogicalAndExpression) || n.IsKind(SyntaxKind.LogicalOrExpression)
        || n.IsKind(SyntaxKind.CoalesceExpression);

    private static string ScopePath(SyntaxNode node, SyntaxNode member)
    {
        var parts = new Stack<string>();
        for (var child = node; child != member && child.Parent is { } owner; child = owner)
        {
            if (!IsScope(owner))
            {
                continue;
            }
            var container = owner.Ancestors().FirstOrDefault(n => n == member || IsScope(n)) ?? member;
            var occurrence = container.DescendantNodes(n => n == container || !IsScope(n))
                .TakeWhile(n => n != owner).Count(n => n.RawKind == owner.RawKind);
            int branch = owner.ChildNodes().TakeWhile(n => n != child).Count();
            parts.Push(FormattableString.Invariant($"{owner.Kind()}[{occurrence}].{branch}"));
        }
        return parts.Count == 0 ? "Decl" : string.Join("/", parts);
    }
}
