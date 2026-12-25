using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Lv6.Remark.StaticAudit;

/// <summary>一条带位置的事实：kind 与属性进 SARIF 的 customProperties，位置进 SARIF 的 physicalLocation。</summary>
internal readonly struct Fact
{
    public Fact(Location location, string kind, string message, ImmutableDictionary<string, string?> properties)
    {
        Location = location;
        Kind = kind;
        Message = message;
        Properties = properties;
    }

    public Location Location { get; }

    public string Kind { get; }

    public string Message { get; }

    public ImmutableDictionary<string, string?> Properties { get; }
}

/// <summary>
/// 单个源文件的分层事实：#define、using 指令、partial 声明；受限文件（非 Presentation）另有命名空间声明
/// 与对受看命名空间的全部语义引用。只提取、不裁定，哪些层禁止哪些命名空间由 tools/check_boundaries.py 判定。
/// 一切名字解析都交给 Roslyn 语义模型：global::、@ 前缀、别名、extern 别名、using static、#if 启用分支、
/// 字符串与注释里的文本都由编译器本体处理。
/// </summary>
internal sealed class FactScanner
{
    /// <summary>类型拆解的递归上限：真实的类型形状远浅于此，超过说明遇到了互相嵌套的泛型约束。</summary>
    private const int MaxTypeDepth = 64;

    private readonly SemanticModel _model;

    private readonly string _path;

    private readonly string[] _watchedRoots;

    private readonly Action<Fact> _report;

    /// <summary>同一文件里同一符号只登记一次（首个出现位置），各提取途径的重复命中在此归并。</summary>
    private readonly HashSet<(string Target, string Symbol)> _seen = new();

    public FactScanner(SemanticModel model, string path, string[] watchedRoots, Action<Fact> report)
    {
        _model = model;
        _path = path;
        _watchedRoots = watchedRoots;
        _report = report;
    }

    /// <param name="restricted">受限文件：非 Presentation 层，提取其全部上层引用与命名空间声明。</param>
    public void Scan(bool restricted)
    {
        var root = _model.SyntaxTree.GetRoot();
        ScanDefines(root);
        ScanUsings(root, restricted);
        ScanPartials(root);
        if (restricted)
        {
            ScanReferences(root);
        }
    }

    private bool Watched(string namespaceName) =>
        _watchedRoots.Any(root => namespaceName == root || namespaceName.StartsWith(root + ".", StringComparison.Ordinal));

    private static bool LooksWatched(string text)
    {
        var value = text.Trim();
        while (value.StartsWith("@", StringComparison.Ordinal) || value.StartsWith("global::", StringComparison.Ordinal))
        {
            value = value.StartsWith("@", StringComparison.Ordinal) ? value.Substring(1) : value.Substring("global::".Length);
        }

        return value.StartsWith("Lv6.", StringComparison.Ordinal) || value.StartsWith("Avalonia", StringComparison.Ordinal);
    }

    private static int LineOf(SyntaxNode node)
    {
        var location = node.GetLocation();
        return location is null ? 0 : location.GetLineSpan().StartLinePosition.Line + 1;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>符号的 DocCommentId（命名空间用 N: 前缀，解析失败为空串）。</summary>
    private static string DocId(ISymbol? symbol)
    {
        if (symbol is null || symbol is IErrorTypeSymbol)
        {
            return "";
        }

        if (symbol is INamespaceSymbol ns)
        {
            return "N:" + ns.ToDisplayString();
        }

        var original = symbol.OriginalDefinition;
        var id = original.GetDocumentationCommentId();
        if (id is not null && id.Length > 0)
        {
            return id;
        }

        return original.Kind + ":" + original.ToDisplayString();
    }

    private void Emit(SyntaxNode node, string kind, string message, params (string Key, string Value)[] properties)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, string?>();
        builder["kind"] = kind;
        builder["path"] = _path;
        builder["line"] = Number(LineOf(node));
        foreach (var (key, value) in properties)
        {
            builder[key] = value;
        }

        _report(new Fact(node.GetLocation(), kind, message, builder.ToImmutable()));
    }

    /// <summary>全工程硬规则的事实：真实预处理 #define。</summary>
    private void ScanDefines(SyntaxNode root)
    {
        foreach (var trivia in root.DescendantTrivia())
        {
            if (trivia.IsKind(SyntaxKind.DefineDirectiveTrivia) && trivia.GetStructure() is DefineDirectiveTriviaSyntax directive)
            {
                var text = directive.ToFullString().Trim();
                Emit(directive, "define", text, ("text", text));
            }
        }
    }

    /// <summary>
    /// extern 别名与 using 指令（别名目标、using static）：目标一律取语义模型给出的符号，不看文本。
    /// global using 只要暴露受看命名空间（导入它、导入它的祖先命名空间、或引入受看命名空间里的类型）就在任何层登记：
    /// 它让上层名字在全工程所有文件里可见。Presentation 层的非 global using 不登记（上层允许依赖任意层）。
    /// </summary>
    private void ScanUsings(SyntaxNode root, bool restricted)
    {
        foreach (var externAlias in root.DescendantNodes().OfType<ExternAliasDirectiveSyntax>())
        {
            var target = (_model.GetDeclaredSymbol(externAlias) as IAliasSymbol)?.Target;
            if (target is INamespaceSymbol targetNamespace && ExposesWatched(targetNamespace))
            {
                Directive(externAlias, "extern-alias", targetNamespace.ToDisplayString(), "", false, false);
            }
            else if (target is null)
            {
                Directive(externAlias, "extern-alias", "", "", false, true);
            }
        }

        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var isGlobal = !directive.GlobalKeyword.IsKind(SyntaxKind.None);
            if (!restricted && !isGlobal)
            {
                continue;
            }

            var resolved = ResolveDirective(directive);
            if (resolved.Symbol is INamespaceSymbol ns && (Watched(ns.ToDisplayString()) || (isGlobal && ExposesWatched(ns))))
            {
                Directive(directive, SyntaxOf(directive), ns.ToDisplayString(), "", isGlobal, false);
            }
            else if (resolved.Symbol is ITypeSymbol { TypeKind: not TypeKind.Error } type)
            {
                var targets = CollectWatchedTypes(type);
                foreach (var (target, symbol) in targets)
                {
                    Directive(directive, SyntaxOf(directive), target, symbol, isGlobal, false);
                }
            }
            else if (!resolved.Resolved && LooksWatched(resolved.Text))
            {
                Directive(directive, SyntaxOf(directive), "", "", isGlobal, true);
            }
        }
    }

    private (ISymbol? Symbol, bool Resolved, string Text) ResolveDirective(UsingDirectiveSyntax directive)
    {
        var text = directive.NamespaceOrType?.ToString() ?? "";
        if (directive.Alias is not null && _model.GetDeclaredSymbol(directive) is IAliasSymbol alias)
        {
            return (alias.Target, true, text);
        }

        if (directive.NamespaceOrType is not null)
        {
            var symbol = SymbolOf(directive.NamespaceOrType);
            if (symbol is INamespaceSymbol or ITypeSymbol { TypeKind: not TypeKind.Error })
            {
                return (symbol, true, text);
            }
        }

        return (null, false, text);
    }

    /// <summary>拆解别名指向的任意类型（含构造泛型、数组、指针、元组、嵌套类型），返回其中全部受看类型的 (命名空间, DocId)。</summary>
    private List<(string Target, string Symbol)> CollectWatchedTypes(ITypeSymbol rootType)
    {
        var results = new List<(string Target, string Symbol)>();
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        var emitted = new HashSet<(string Target, string Symbol)>();
        Walk(rootType, 0);
        return results;

        void Walk(ITypeSymbol? current, int depth)
        {
            if (current is null || current.TypeKind == TypeKind.Error || depth > MaxTypeDepth)
            {
                return;
            }

            var key = current.TypeKind + ":" + current.ToDisplayString();
            if (!seenTypes.Add(key))
            {
                return;
            }

            switch (current)
            {
                case IArrayTypeSymbol array:
                    Walk(array.ElementType, depth + 1);
                    return;
                case IPointerTypeSymbol pointer:
                    Walk(pointer.PointedAtType, depth + 1);
                    return;
                case IFunctionPointerTypeSymbol functionPointer:
                    Walk(functionPointer.Signature.ReturnType, depth + 1);
                    foreach (var parameter in functionPointer.Signature.Parameters)
                    {
                        Walk(parameter.Type, depth + 1);
                    }

                    return;
                case ITypeParameterSymbol typeParameter:
                    foreach (var constraint in typeParameter.ConstraintTypes)
                    {
                        Walk(constraint, depth + 1);
                    }

                    return;
            }

            if (current is INamedTypeSymbol named)
            {
                if (named.IsTupleType)
                {
                    foreach (var element in named.TupleElements)
                    {
                        Walk(element.Type, depth + 1);
                    }
                }

                var ns = named.ContainingNamespace?.ToDisplayString() ?? "";
                if (Watched(ns))
                {
                    var id = DocId(named);
                    if (id.Length > 0 && emitted.Add((ns, id)))
                    {
                        results.Add((ns, id));
                    }
                }

                if (named.ContainingType is not null)
                {
                    Walk(named.ContainingType, depth + 1);
                }

                foreach (var argument in named.TypeArguments)
                {
                    Walk(argument, depth + 1);
                }
            }
        }
    }

    private static string SyntaxOf(UsingDirectiveSyntax directive)
    {
        var builder = new System.Text.StringBuilder();
        if (!directive.GlobalKeyword.IsKind(SyntaxKind.None))
        {
            builder.Append("global-");
        }

        if (!directive.StaticKeyword.IsKind(SyntaxKind.None))
        {
            builder.Append("static-");
        }

        builder.Append(directive.Alias is not null ? "alias" : "using");
        return builder.ToString();
    }

    private void Directive(SyntaxNode node, string syntax, string target, string symbol, bool isGlobal, bool unresolved)
    {
        var text = node.ToString();
        var message = unresolved ? syntax + " (unresolved) " + text : syntax + " " + text;
        Emit(node, "using", message, ("syntax", syntax), ("target", target), ("symbol", symbol), ("text", text), ("global", Bool(isGlobal)), ("unresolved", Bool(unresolved)));
    }

    /// <summary>extern 别名指向目标程序集的全局命名空间：其中出现受看根命名空间即视为导入上层。</summary>
    private bool ExposesWatched(INamespaceSymbol target)
    {
        foreach (var constituent in target.ConstituentNamespaces)
        {
            foreach (var member in constituent.GetNamespaceMembers())
            {
                if (Watched(member.ToDisplayString()))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>带 partial 修饰符的类型声明：门禁按完整文档 ID 跨文件归并，核对跨层 partial 是否在 ARCHITECTURE.md §5 登记。</summary>
    private void ScanPartials(SyntaxNode root)
    {
        foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (!declaration.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.PartialKeyword)))
            {
                continue;
            }

            if (_model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol || symbol.TypeKind == TypeKind.Error)
            {
                continue;
            }

            var original = symbol.OriginalDefinition;
            var id = DocId(original);
            if (id.Length == 0 || !id.StartsWith("T:", StringComparison.Ordinal))
            {
                continue;
            }

            Emit(declaration, "partial", id, ("symbol", id), ("namespace", original.ContainingNamespace.ToDisplayString()), ("type", original.Name), ("arity", Number(original.TypeParameters.Length)));
        }
    }

    /// <summary>
    /// 非 Presentation 层文件里对受看命名空间的全部语义引用。完整性判据是「全语法节点遍采 + 隐式语义查询」：
    /// 不按节点类型设白名单，也不对成员访问链剪枝。除 using／extern 别名指令与命名空间声明的名字（由专用扫描处理）
    /// 之外，每个语法节点都做五项提取，任何一项解析出受看命名空间里的符号都登记：
    /// ① 节点上的符号信息；② 节点声明出的符号；③ 节点的类型与转换后类型；④ 节点上的用户自定义转换；
    /// ⑤ 语言隐式绑定（foreach、解构、await）。名字的解析只有一个来源：Roslyn 语义模型。
    /// </summary>
    private void ScanReferences(SyntaxNode root)
    {
        var excluded = new HashSet<SyntaxNode>();
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            foreach (var inner in directive.DescendantNodesAndSelf())
            {
                excluded.Add(inner);
            }
        }

        foreach (var declaration in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
        {
            foreach (var inner in declaration.Name.DescendantNodesAndSelf())
            {
                excluded.Add(inner);
            }
        }

        foreach (var node in root.DescendantNodes())
        {
            if (excluded.Contains(node))
            {
                continue;
            }

            if (node is BaseNamespaceDeclarationSyntax namespaceDeclaration)
            {
                // 非 Presentation 层文件声明上层命名空间是硬规则。
                var symbol = _model.GetDeclaredSymbol(namespaceDeclaration);
                Emit(namespaceDeclaration, "namespace", symbol?.ToDisplayString() ?? namespaceDeclaration.Name.ToString(), ("namespace", symbol?.ToDisplayString() ?? namespaceDeclaration.Name.ToString()));
            }

            CollectSymbolInfo(node);
            CollectDeclaredSymbol(node);
            if (node is ExpressionSyntax expression)
            {
                var info = _model.GetTypeInfo(expression);
                CollectType(info.Type, "type", node);
                CollectType(info.ConvertedType, "converted", node);
                if (_model.GetConversion(expression).MethodSymbol is { } conversion)
                {
                    CollectMethod(conversion, "conversion", node);
                }
            }

            switch (node)
            {
                case CollectionExpressionSyntax collection when _model.GetOperation(collection) is ICollectionExpressionOperation operation:
                    CollectMethod(operation.ConstructMethod, "collection-expression", node);
                    break;

                case ForEachStatementSyntax statement:
                    {
                        var info = _model.GetForEachStatementInfo(statement);
                        CollectType(info.ElementType, "foreach", node);
                        CollectMethod(info.GetEnumeratorMethod, "foreach", node);
                        CollectMember(info.CurrentProperty, "foreach", node);
                        CollectMethod(info.MoveNextMethod, "foreach", node);
                        break;
                    }

                case ForEachVariableStatementSyntax statement:
                    {
                        var info = _model.GetForEachStatementInfo(statement);
                        CollectType(info.ElementType, "foreach", node);
                        CollectMethod(info.GetEnumeratorMethod, "foreach", node);
                        CollectMember(info.CurrentProperty, "foreach", node);
                        CollectMethod(info.MoveNextMethod, "foreach", node);
                        CollectDeconstruction(_model.GetDeconstructionInfo(statement), node);
                        break;
                    }

                case AssignmentExpressionSyntax assignment:
                    CollectDeconstruction(_model.GetDeconstructionInfo(assignment), node);
                    break;

                case QueryClauseSyntax queryClause:
                    {
                        var info = _model.GetQueryClauseInfo(queryClause);
                        CollectSymbolInfoStruct(info.CastInfo, "query", node);
                        CollectSymbolInfoStruct(info.OperationInfo, "query", node);
                        break;
                    }

                case SelectOrGroupClauseSyntax selectOrGroup:
                    CollectSymbolInfoStruct(_model.GetSymbolInfo(selectOrGroup), "query", node);
                    break;

                case OrderingSyntax ordering:
                    CollectSymbolInfoStruct(_model.GetSymbolInfo(ordering), "query", node);
                    break;

                case InitializerExpressionSyntax initializer:
                    foreach (var item in initializer.Expressions)
                    {
                        CollectSymbolInfoStruct(_model.GetCollectionInitializerSymbolInfo(item), "collection-initializer", item);
                    }

                    break;

                case AwaitExpressionSyntax awaitExpression:
                    {
                        var info = _model.GetAwaitExpressionInfo(awaitExpression);
                        CollectMethod(info.GetAwaiterMethod, "await", node);
                        CollectMethod(info.GetResultMethod, "await", node);
                        break;
                    }
            }
        }
    }

    /// <summary>
    /// ① 节点上的符号信息：取 Symbol；为空时取全部候选；重载候选不止一个时每个候选都算引用。
    /// 什么都没解析出来、而文本像上层名字的名字节点登记为未解析（成功构建里应为空）。
    /// </summary>
    private void CollectSymbolInfo(SyntaxNode node)
    {
        if (node is not ExpressionSyntax and not AttributeSyntax)
        {
            return;
        }

        var info = _model.GetSymbolInfo(node);
        if (info.Symbol is { } symbol)
        {
            CollectSymbol(symbol, "symbol", node);
            return;
        }

        if (info.CandidateSymbols.Length > 0)
        {
            foreach (var candidate in info.CandidateSymbols)
            {
                CollectSymbol(candidate, "symbol", node);
            }

            return;
        }

        if (node is NameSyntax or AttributeSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or InvocationExpressionSyntax)
        {
            var type = _model.GetTypeInfo(node).Type;
            if ((type is null || type.TypeKind == TypeKind.Error) && LooksWatched(node.ToString()))
            {
                Emit(node, "unresolved", node.ToString(), ("text", node.ToString()));
            }
        }
    }

    private void CollectSymbolInfoStruct(SymbolInfo info, string via, SyntaxNode node)
    {
        if (info.Symbol is { } symbol)
        {
            CollectSymbol(symbol, via, node);
            return;
        }

        foreach (var candidate in info.CandidateSymbols)
        {
            CollectSymbol(candidate, via, node);
        }
    }

    /// <summary>② 节点声明出的符号：局部变量、形参、foreach 变量、解构变量、字段、属性、方法、类型等，连同其类型一起登记。</summary>
    private void CollectDeclaredSymbol(SyntaxNode node)
    {
        ISymbol? symbol;
        try
        {
            symbol = _model.GetDeclaredSymbol(node);
        }
        catch (ArgumentException)
        {
            return;
        }

        var variableType = symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            IDiscardSymbol discard => discard.Type,
            _ => null,
        };
        if (variableType is not null)
        {
            CollectType(variableType, "declared", node);
            return;
        }

        switch (symbol)
        {
            case null or INamespaceSymbol:
                break;
            case IFieldSymbol or IPropertySymbol or IEventSymbol:
                CollectMember(symbol, "declared", node);
                break;
            case IMethodSymbol method:
                CollectMethod(method, "declared", node);
                break;
            case INamedTypeSymbol type:
                CollectType(type, "declared", node);
                break;
            case ITypeParameterSymbol typeParameter:
                foreach (var constraint in typeParameter.ConstraintTypes)
                {
                    CollectType(constraint, "declared", node);
                }

                break;
            case IAliasSymbol alias:
                CollectSymbol(alias.Target, "declared", node);
                break;
        }
    }

    private void CollectSymbol(ISymbol symbol, string via, SyntaxNode node)
    {
        switch (symbol)
        {
            case ITypeSymbol type:
                CollectType(type, via, node);
                break;
            case IMethodSymbol method:
                CollectMethod(method, via, node);
                break;
            case IPropertySymbol or IFieldSymbol or IEventSymbol:
                CollectMember(symbol, via, node);
                break;
            case INamespaceSymbol ns when !IsQualifierPlaceholder(node) && Watched(ns.ToDisplayString()):
                AddReference(via, ns.ToDisplayString(), "N:" + ns.ToDisplayString(), "namespace", node);
                break;
            case IAliasSymbol alias:
                CollectSymbol(alias.Target, via, node);
                break;
        }
    }

    /// <summary>
    /// 点分链里的站位名字：作为左半部分出现的（`Avalonia.Controls.Button` 里的 `Avalonia.Controls`），
    /// 以及位于更长链内部的名字（`Presentation.Services.ExportSettings.X` 里的 `Services`）。链末端名字的解析
    /// 已覆盖整条链，站位名字不再单独登记；`nameof(Avalonia.Controls)` 这种独立出现的命名空间仍登记。
    /// </summary>
    private static bool IsQualifierPlaceholder(SyntaxNode node)
    {
        for (SyntaxNode? current = node, parent = node.Parent; parent is MemberAccessExpressionSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax; current = parent, parent = parent.Parent)
        {
            var isLeft = parent switch
            {
                MemberAccessExpressionSyntax { Expression: var receiver } => receiver == current,
                QualifiedNameSyntax { Left: var left } => left == current,
                AliasQualifiedNameSyntax { Alias: var alias } => alias == current,
                _ => false,
            };
            if (isLeft)
            {
                return true;
            }

            // current 是这一段的右侧名字：只有这一段还在向上延续时才算站位。
            if (parent.Parent is not (MemberAccessExpressionSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 方法引用：扩展方法归到声明它的静态类，访问器归到它所属的属性或事件（避免 `+=` 同时产出 `E:` 与 `M:add_` 两份），
    /// 随后拆解所在类型、类型实参与返回类型。
    /// </summary>
    private void CollectMethod(IMethodSymbol? method, string via, SyntaxNode node)
    {
        if (method is null)
        {
            return;
        }

        var target = method.ReducedFrom ?? method;
        if (target.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove)
        {
            CollectMember(target.AssociatedSymbol, via, node);
        }
        else
        {
            CollectMember(target, via, node);
        }

        foreach (var argument in target.TypeArguments)
        {
            CollectType(argument, via, node);
        }

        CollectType(target.ReturnType, via, node);
        foreach (var parameter in target.Parameters)
        {
            CollectType(parameter.Type, via, node);
        }
    }

    /// <summary>成员引用：登记成员 docid（所在命名空间受看时），并拆解所在类型与成员自身的类型。</summary>
    private void CollectMember(ISymbol? member, string via, SyntaxNode node)
    {
        if (member is null)
        {
            return;
        }

        if (member.ContainingType is { } container)
        {
            CollectType(container, via, node);
            var namespaceName = container.ContainingNamespace.ToDisplayString();
            if (Watched(namespaceName))
            {
                AddReference(via, namespaceName, DocId(member.OriginalDefinition), "member", node);
            }
        }

        var memberType = member switch
        {
            IPropertySymbol property => property.Type,
            IFieldSymbol field => field.Type,
            IEventSymbol eventSymbol => eventSymbol.Type,
            _ => null,
        };
        if (memberType is not null)
        {
            CollectType(memberType, via, node);
        }
    }

    private ISymbol? SymbolOf(SyntaxNode node)
    {
        var info = _model.GetSymbolInfo(node);
        if (info.Symbol is not null)
        {
            return info.Symbol;
        }

        return info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null;
    }

    /// <summary>
    /// 递归拆解一个类型：本体、ContainingType、全部类型实参、数组元素、指针指向类型、函数指针签名、类型参数的约束类型。
    /// 约束与类型实参会互相指回（`where T : IEnumerable<T>`），所以每种类型在一次拆解里只访问一次；
    /// Roslyn 的公开符号包装对象不保证引用稳定，这里按类型的完整显示名去重。
    /// </summary>
    private void CollectType(ITypeSymbol? type, string via, SyntaxNode node)
    {
        CollectType(type, via, node, new HashSet<string>(StringComparer.Ordinal), 0);
    }

    private void CollectType(ITypeSymbol? type, string via, SyntaxNode node, HashSet<string> seen, int depth)
    {
        if (type is null || type is IDynamicTypeSymbol || depth > MaxTypeDepth || !seen.Add(type.TypeKind + ":" + type.ToDisplayString()))
        {
            return;
        }

        switch (type)
        {
            case IArrayTypeSymbol { ElementType: var element }:
                CollectType(element, via, node, seen, depth + 1);
                return;
            case IPointerTypeSymbol { PointedAtType: var pointed }:
                CollectType(pointed, via, node, seen, depth + 1);
                return;
            case IFunctionPointerTypeSymbol { Signature: var signature }:
                CollectType(signature.ReturnType, via, node, seen, depth + 1);
                foreach (var parameter in signature.Parameters)
                {
                    CollectType(parameter.Type, via, node, seen, depth + 1);
                }

                return;
            case ITypeParameterSymbol typeParameter:
                foreach (var constraint in typeParameter.ConstraintTypes)
                {
                    CollectType(constraint, via, node, seen, depth + 1);
                }

                return;
            case INamedTypeSymbol:
                break;
            default:
                return;
        }

        var namespaceName = type.ContainingNamespace.ToDisplayString();
        if (type.TypeKind != TypeKind.Error && Watched(namespaceName))
        {
            AddReference(via, namespaceName, DocId(type.OriginalDefinition), "type", node);
        }

        if (type.ContainingType is { } outer)
        {
            CollectType(outer, via, node, seen, depth + 1);
        }

        if (type is INamedTypeSymbol { TypeArguments: var arguments })
        {
            foreach (var argument in arguments)
            {
                CollectType(argument, via, node, seen, depth + 1);
            }
        }
    }

    /// <summary>解构赋值绑定的 Deconstruct 方法（含嵌套解构与扩展方法）。</summary>
    private void CollectDeconstruction(DeconstructionInfo info, SyntaxNode node)
    {
        if (info.Method is { } method)
        {
            CollectMethod(method, "deconstruct", node);
        }

        foreach (var nested in info.Nested)
        {
            CollectDeconstruction(nested, node);
        }
    }

    private void AddReference(string via, string target, string symbol, string symbolKind, SyntaxNode node)
    {
        if (!_seen.Add((target, symbol)))
        {
            return;
        }

        Emit(node, "reference", target + " " + symbol + " (" + via + ")", ("target", target), ("symbol", symbol), ("symbol_kind", symbolKind), ("via", via), ("syntax", node.ToString()));
    }
}
