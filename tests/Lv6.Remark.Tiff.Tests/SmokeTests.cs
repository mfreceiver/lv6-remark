using Xunit;

namespace Lv6.Remark.Tiff.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void TiffAssemblyLoads()
    {
        Assert.Equal("Lv6.Remark.Tiff", typeof(FtifReader).Assembly.GetName().Name);
    }
}
