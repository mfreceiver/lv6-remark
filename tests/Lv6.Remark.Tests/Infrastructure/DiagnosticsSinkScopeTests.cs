using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Xunit;
using Xunit.v3;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>在真实可并行集合中验证 <see cref="DiagnosticsSinkScope"/> 在修改前拒绝安装。</summary>
public sealed class DiagnosticsSinkScopeParallelCollectionTests
{
    [Fact]
    public void RejectsRealParallelCollectionWithoutChangingSink()
    {
        var collection = Assert.IsType<IXunitTestCollection>(TestContext.Current.TestCollection, exactMatch: false);
        Assert.False(collection.DisableParallelization);

        var before = EditorServices.Diagnostics;
        var candidate = new DelegateEditorDiagnosticsSink(_ => { });

        var error = Assert.Throws<InvalidOperationException>(() => DiagnosticsSinkScope.Install(candidate));
        Assert.Same(before, EditorServices.Diagnostics);
        Assert.Contains(typeof(DiagnosticsSinkScopeParallelCollectionTests).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(RejectsRealParallelCollectionWithoutChangingSink), error.Message, StringComparison.Ordinal);
        Assert.Contains(collection.TestCollectionDisplayName, error.Message, StringComparison.Ordinal);
    }
}

/// <summary>在真实 <c>[Collection(typeof(...))]</c> 禁并行集合中验证非默认串行集合放行并恢复原值。</summary>
[Collection(typeof(TypeNamedSerialDefinition))]
public sealed class DiagnosticsSinkScopeTypeSerialCollectionTests
{
    [Fact]
    public void AllowsTypeBasedSerialCollectionAndRestoresOriginalSink()
    {
        var collection = Assert.IsType<IXunitTestCollection>(TestContext.Current.TestCollection, exactMatch: false);
        Assert.True(collection.DisableParallelization);

        var before = EditorServices.Diagnostics;
        var installed = new DelegateEditorDiagnosticsSink(_ => { });
        using (DiagnosticsSinkScope.Install(installed))
            Assert.Same(installed, EditorServices.Diagnostics);

        Assert.Same(before, EditorServices.Diagnostics);
    }
}

/// <summary>在真实 <c>[Collection&lt;...&gt;]</c> 禁并行集合中验证泛型串行集合放行并恢复原值。</summary>
[Collection<TypeNamedSerialDefinition>]
public sealed class DiagnosticsSinkScopeGenericSerialCollectionTests
{
    [Fact]
    public void AllowsGenericSerialCollectionAndRestoresOriginalSink()
    {
        var collection = Assert.IsType<IXunitTestCollection>(TestContext.Current.TestCollection, exactMatch: false);
        Assert.True(collection.DisableParallelization);

        var before = EditorServices.Diagnostics;
        var installed = new DelegateEditorDiagnosticsSink(_ => { });
        using (DiagnosticsSinkScope.Install(installed))
            Assert.Same(installed, EditorServices.Diagnostics);

        Assert.Same(before, EditorServices.Diagnostics);
    }
}

/// <summary>无显式名称的串行集合定义，用于验证 [Collection(typeof(...))] 与 [Collection&lt;...&gt;] 真实集合解析。</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class TypeNamedSerialDefinition;
