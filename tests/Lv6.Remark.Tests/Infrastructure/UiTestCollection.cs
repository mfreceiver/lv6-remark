using Xunit;

namespace Lv6.Remark.Tests.Infrastructure;

/// <summary>让共享 Avalonia 应用和 UI 线程的测试顺序运行。</summary>
[CollectionDefinition(Name)]
public sealed class UiTestCollection
{
    public const string Name = "Avalonia UI";
}
