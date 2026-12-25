using Lv6.Remark.Hosting;
using Lv6.Remark.Hosting.Diagnostics;
using Xunit;
using Xunit.v3;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>
/// 统一安装并在释放时恢复进程级全局诊断接收端 <see cref="EditorServices.Diagnostics"/>。
/// 安装前核验当前 xUnit 实际运行集合已禁并行（<see cref="IXunitTestCollection.DisableParallelization"/>），
/// 在可并行集合或脱离 xUnit 测试上下文时于任何修改前直接拒绝。
/// </summary>
internal sealed class DiagnosticsSinkScope : IDisposable
{
    private readonly IEditorDiagnosticsSink? _previous;
    private int _disposed;

    private DiagnosticsSinkScope(IEditorDiagnosticsSink? sink)
    {
        EnsureSerialCollection();
        _previous = EditorServices.Diagnostics;
        EditorServices.Diagnostics = sink;
    }

    /// <summary>安装指定诊断接收端，返回的作用域在释放时恢复原值。</summary>
    public static DiagnosticsSinkScope Install(IEditorDiagnosticsSink? sink) => new(sink);

    /// <summary>安装委托式诊断接收端，返回的作用域在释放时恢复原值。</summary>
    public static DiagnosticsSinkScope Install(Action<EditorDiagnosticEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return new(new DelegateEditorDiagnosticsSink(handler));
    }

    /// <summary>恢复安装前的诊断接收端；重复释放无副作用，且不依赖当前测试上下文。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        EditorServices.Diagnostics = _previous;
    }

    private static void EnsureSerialCollection()
    {
        ITestContext? context = TestContext.Current;
        if (context?.TestCollection is IXunitTestCollection { DisableParallelization: true })
            return;

        string className = (context?.TestClass as IXunitTestClass)?.Class.FullName
            ?? context?.TestClass?.TestClassName
            ?? "<无测试类>";
        string methodName = context?.TestMethod?.MethodName ?? "<无测试方法>";
        string collectionInfo = context?.TestCollection switch
        {
            IXunitTestCollection xunitCollection =>
                $"{xunitCollection.TestCollectionDisplayName}（DisableParallelization={xunitCollection.DisableParallelization}）",
            { } otherCollection =>
                $"{otherCollection.TestCollectionDisplayName}（类型={otherCollection.GetType().FullName}，无法确认 DisableParallelization）",
            null => "<无测试集合>",
        };

        throw new InvalidOperationException(
            $"禁止在未禁并行的集合或脱离 xUnit 测试上下文时修改全局诊断接收端 EditorServices.Diagnostics。" +
            $"测试类={className}，测试方法={methodName}，当前集合={collectionInfo}。" +
            $"请将测试类归入禁并行集合（默认 [Collection({nameof(SettingsDiagnosticCollection)}.{nameof(SettingsDiagnosticCollection.Name)})]）。");
    }
}
