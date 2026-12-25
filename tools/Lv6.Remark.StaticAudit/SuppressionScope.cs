using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lv6.Remark.StaticAudit;

/// <summary>抑制所作用的声明和源码区间。物理位置只用来选出区间中的语法，绝不写入身份。</summary>
internal static class SuppressionScope
{
    /// <summary>让纯语法诊断定位复用真实编译绑定的部件角色。偏移量仅用于在同一源码中找到声明。</summary>
    public static JsonArray PartialMembers(CompilationUnitSyntax root, SemanticModel model) =>
        new JsonArray().With(root.DescendantNodes().OfType<MemberDeclarationSyntax>()
            .Where(m => m is not BaseTypeDeclarationSyntax && m.Modifiers.Any(SyntaxKind.PartialKeyword))
            .Select(m => new JsonObject().Add("position", m.SpanStart).Add("identity", Address(m, model))));

    public static IEnumerable<string> AttributeTargets(AttributeSyntax attribute, SemanticModel model)
    {
        var list = (AttributeListSyntax)attribute.Parent!;
        var owner = list.Parent!;
        var target = list.Target?.Identifier.ValueText ?? owner switch
        {
            BaseTypeDeclarationSyntax or DelegateDeclarationSyntax => "type",
            PropertyDeclarationSyntax or IndexerDeclarationSyntax => "property",
            EventFieldDeclarationSyntax or EventDeclarationSyntax => "event",
            FieldDeclarationSyntax or EnumMemberDeclarationSyntax => "field",
            ParameterSyntax => "param",
            TypeParameterSyntax => "typevar",
            _ => "method",
        };

        if (owner is BaseFieldDeclarationSyntax field)
        {
            foreach (var variable in field.Declaration.Variables)
            {
                yield return target + " " + Address(variable, model);
            }
        }
        else
        {
            yield return target + " " + Address(owner, model);
        }
    }

    /// <summary>倒序经过生效的指令，分别追踪每个警告的 restore、两种可空上下文和下一条行映射。</summary>
    public static IEnumerable<(string Kind, DirectiveTriviaSyntax Node, string Codes, string Scope)> Directives(
        CompilationUnitSyntax root, SemanticModel model)
    {
        int endOfFile = root.FullSpan.End;
        int allWarningsEnd = endOfFile;
        int lineEnd = endOfFile;
        var warningEnds = new Dictionary<string, int>(StringComparer.Ordinal);
        var nullableEnds = new Dictionary<string, int> { ["warnings"] = endOfFile, ["annotations"] = endOfFile };
        var directives = root.DescendantTrivia().Where(t => t.IsDirective)
            .Select(t => t.GetStructure()).OfType<DirectiveTriviaSyntax>().Where(d => d.IsActive);
        foreach (var directive in directives.Reverse())
        {
            string Region(int end) => RegionIdentity(root, model, directive.Span.End, end);

            switch (directive)
            {
                case PragmaWarningDirectiveTriviaSyntax warning:
                    foreach (var code in warning.ErrorCodes.Select(WarningCode).DefaultIfEmpty(""))
                    {
                        if (warning.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword))
                        {
                            yield return ("pragma", directive, code, Region(warningEnds.TryGetValue(code, out var end) ? end : allWarningsEnd));
                        }
                        else if (code.Length == 0)
                        {
                            warningEnds.Clear();
                            allWarningsEnd = directive.SpanStart;
                        }
                        else
                        {
                            warningEnds[code] = directive.SpanStart;
                        }
                    }
                    break;
                case NullableDirectiveTriviaSyntax nullable:
                    var targets = nullable.TargetToken.RawKind == 0
                        ? new[] { "warnings", "annotations" } : new[] { nullable.TargetToken.ValueText };
                    foreach (var target in targets)
                    {
                        yield return ("nullable", directive, nullable.SettingToken.ValueText + " " + target, Region(nullableEnds[target]));
                        nullableEnds[target] = directive.SpanStart;
                    }
                    break;
                case LineDirectiveTriviaSyntax:
                case LineSpanDirectiveTriviaSyntax:
                    yield return ("line", directive, string.Join(" ", directive.DescendantTokens().Select(t => t.Text)).Trim(), Region(lineEnd));
                    lineEnd = directive.SpanStart;
                    break;
            }
        }
    }

    private static string WarningCode(ExpressionSyntax code) => code switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        LiteralExpressionSyntax { Token.Value: int number } => "CS" + number.ToString("D4", CultureInfo.InvariantCulture),
        LiteralExpressionSyntax { Token.Value: string text } => text,
        _ => code.ToString(),
    };

    // 取完整落入区间的最外层语法节点。整段覆盖方法时只记方法身份；切进方法时才细化到语句或词元。
    private static string RegionIdentity(CompilationUnitSyntax root, SemanticModel model, int start, int end)
    {
        var covered = new List<string>();
        foreach (var child in root.ChildNodesAndTokens())
        {
            Visit(child);
        }
        return Json.Compact(new JsonArray().With(covered.OrderBy(id => id, StringComparer.Ordinal)));

        void Visit(SyntaxNodeOrToken part)
        {
            var span = part.Span;
            if (span.IsEmpty || span.End <= start || span.Start >= end)
            {
                return;
            }
            if (span.Start >= start && span.End <= end)
            {
                covered.Add(Address(part, model));
                // 同一命名空间或 partial 类型在一个文件里可以有多个声明块，指令只覆盖这个块内的成员。
                if (part.AsNode() is BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax)
                {
                    foreach (var member in part.ChildNodesAndTokens().Where(child => child.AsNode() is MemberDeclarationSyntax))
                    {
                        Visit(member);
                    }
                }
                return;
            }
            foreach (var child in part.ChildNodesAndTokens())
            {
                Visit(child);
            }
        }
    }

    private static string Address(SyntaxNodeOrToken part, SemanticModel model)
    {
        if (part.Parent is null)
        {
            return "file";
        }
        var node = part.AsNode();
        if (node is BaseFieldDeclarationSyntax field)
        {
            return Json.Compact(new JsonArray().With(field.Declaration.Variables.Select(v => Address(v, model))
                .OrderBy(id => id, StringComparer.Ordinal)));
        }
        if ((node is MemberDeclarationSyntax or AccessorDeclarationSyntax || node is VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax })
            && model.GetDeclaredSymbol(node) is { } symbol && symbol.GetDocumentationCommentId() is string id)
        {
            // GetDeclaredSymbol 绑定当前语法部件。partial 两端共享 docid，访问器则取其所属属性或事件的部件。
            var owner = node is AccessorDeclarationSyntax { Parent.Parent: BasePropertyDeclarationSyntax property }
                ? model.GetDeclaredSymbol(property) : symbol;
            return owner switch
            {
                IMethodSymbol { IsPartialDefinition: true } or IPropertySymbol { IsPartialDefinition: true }
                    or IEventSymbol { IsPartialDefinition: true } => id + "/definition",
                IMethodSymbol { PartialDefinitionPart: not null } or IPropertySymbol { PartialDefinitionPart: not null }
                    or IEventSymbol { PartialDefinitionPart: not null } => id + "/implementation",
                _ => id,
            };
        }
        if (node is LocalFunctionStatementSyntax local && model.GetDeclaredSymbol(local) is IMethodSymbol method)
        {
            return Address(part.Parent, model) + "/local:" + method.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }

        // 局部语法可能没有 docid。在所属声明中定位；相同语句另计次序，前面插入无关语句不影响其身份。
        var key = PartKey(part);
        int occurrence = part.Parent.ChildNodesAndTokens().TakeWhile(sibling => sibling != part)
            .Count(sibling => sibling.RawKind == part.RawKind && PartKey(sibling) == key);
        return Address(part.Parent, model) + "/" + key + "[" + occurrence.ToString(CultureInfo.InvariantCulture) + "]";
    }

    private static string PartKey(SyntaxNodeOrToken part)
    {
        var kind = part.Kind().ToString();
        if (part.AsNode() is not StatementSyntax statement || statement is BlockSyntax)
        {
            return kind;
        }
        // 复合语句用自身的头部区分，子语句另有各自的位置。词元数组保留字面量和词界，忽略排版与注释。
        var tokens = statement.DescendantTokens(n => n == statement || n is not (StatementSyntax or AnonymousFunctionExpressionSyntax or AttributeListSyntax))
            .Select(t => t.Text);
        return kind + "-" + Lv6AuditAnalyzer.Sha256(Json.Compact(new JsonArray().With(tokens)));
    }
}
