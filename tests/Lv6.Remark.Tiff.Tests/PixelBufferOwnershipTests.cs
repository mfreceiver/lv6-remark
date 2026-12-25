using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Xunit;

namespace Lv6.Remark.Tiff.Tests;

// 覆盖 PixelBuffer 对调用方新分配数组的零复制接管：校验与公开构造器完全一致、透明像素就地规范化、
// 支持取消且不产生第二次整图分配。测试工程不在 Lv6.Remark.Tiff 的友元列表内，经反射调用内部工厂。
public sealed class PixelBufferOwnershipTests
{
    private const int Width = 1024;
    private const int Height = 1024;

    // 每个全透明像素后的隐藏颜色必须被清零，半透明与不透明像素保持原样。
    private static readonly byte[] Rgba = [17, 99, 31, 0, 128, 64, 32, 128, 255, 4, 5, 255, 1, 2, 3, 0];
    private static readonly byte[] Canonical = [0, 0, 0, 0, 128, 64, 32, 128, 255, 4, 5, 255, 0, 0, 0, 0];

    private static readonly MethodInfo FromOwnedMethod = typeof(PixelBuffer).GetMethod("FromOwnedRows",
        BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo HashMethod = typeof(PixelBuffer)
        .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
        .Single(m => m.Name == "ComputeSha256" && m.GetParameters().Length == 1)!;

    private static readonly FieldInfo RowsField = typeof(PixelBuffer).GetField("_rows",
        BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Fact]
    public void FromOwnedRowsStaysInternalSoSharedArraysCannotEnterTheBuffer()
    {
        // 公开构造器的防御性复制保护底图只读（I1）；接管所有权的工厂只供已分配好数组的内部调用方使用。
        Assert.NotNull(FromOwnedMethod);
        Assert.True(FromOwnedMethod.IsAssembly);
        Assert.True(FromOwnedMethod.IsStatic);
        Assert.Equal(typeof(PixelBuffer), FromOwnedMethod.ReturnType);
    }

    [Fact]
    public void FromOwnedRowsTakesTheCallerArrayWithoutCopying()
    {
        var rows = new byte[Width * Height * 4];
        var ct = TestContext.Current.CancellationToken;
        FromOwnedRows(4, 1, PixelLayout.Rgba32Straight, (byte[])Rgba.Clone(), ct);
        long before = GC.GetAllocatedBytesForCurrentThread();

        PixelBuffer buffer = FromOwnedRows(Width, Height, PixelLayout.Rgba32Straight, rows, ct);

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Same(rows, RowsField.GetValue(buffer));
        Assert.Equal((Width, Height, Width * 4, PixelLayout.Rgba32Straight),
            (buffer.Width, buffer.Height, buffer.Stride, buffer.Layout));
        // 再复制一次整图至少多分配 4 MiB；反射调用的固定开销只有几 KB。
        Assert.InRange(allocated, 0, rows.Length / 8);
    }

    [Fact]
    public void FromOwnedRowsNormalizesTransparentPixelsInPlaceLikeTheConstructor()
    {
        var rows = (byte[])Rgba.Clone();

        PixelBuffer buffer = FromOwnedRows(4, 1, PixelLayout.Rgba32Straight, rows,
            TestContext.Current.CancellationToken);

        Assert.Equal(Canonical, rows);
        Assert.Equal(Canonical, TiffFixture.Rows(buffer));
        Assert.Equal(new PixelBuffer(4, 1, PixelLayout.Rgba32Straight, Rgba).ComputeSha256(),
            buffer.ComputeSha256());
    }

    [Fact]
    public void FromOwnedRowsLeavesRgbRowsUntouched()
    {
        byte[] rgb = [10, 0, 20, 0, 30, 0];

        PixelBuffer buffer = FromOwnedRows(2, 1, PixelLayout.Rgb24, rgb, TestContext.Current.CancellationToken);

        Assert.Same(rgb, RowsField.GetValue(buffer));
        Assert.Equal(rgb, TiffFixture.Rows(buffer));
    }

    [Theory]
    [InlineData(PixelLayout.Rgb24, 0)]
    [InlineData(PixelLayout.Rgb24, 11)]
    [InlineData(PixelLayout.Rgb24, 13)]
    [InlineData(PixelLayout.Rgba32Straight, 0)]
    [InlineData(PixelLayout.Rgba32Straight, 15)]
    [InlineData(PixelLayout.Rgba32Straight, 17)]
    public void FromOwnedRowsRejectsMismatchedLengths(PixelLayout layout, int length)
    {
        var rows = new byte[length];
        var ct = TestContext.Current.CancellationToken;

        ArgumentException owned = Assert.Throws<ArgumentException>(() => FromOwnedRows(4, 1, layout, rows, ct));

        ArgumentException copied = Assert.Throws<ArgumentException>(() => new PixelBuffer(4, 1, layout, rows));
        Assert.Equal(copied.GetType(), owned.GetType());
        Assert.Equal("ownedRows", owned.ParamName);
    }

    [Fact]
    public void FromOwnedRowsRejectsNullRows()
    {
        Assert.Throws<ArgumentNullException>(() => FromOwnedRows(4, 1, PixelLayout.Rgb24, null!,
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0, 1, PixelLayout.Rgb24, FtifError.UnsupportedPixels)]
    [InlineData(1, 0, PixelLayout.Rgb24, FtifError.UnsupportedPixels)]
    [InlineData(-1, 4, PixelLayout.Rgba32Straight, FtifError.UnsupportedPixels)]
    [InlineData(10001, 10000, PixelLayout.Rgb24, FtifError.LimitExceeded)]
    [InlineData(int.MaxValue, int.MaxValue, PixelLayout.Rgb24, FtifError.LimitExceeded)]
    [InlineData(4, 1, (PixelLayout)2, FtifError.UnsupportedPixels)]
    [InlineData(4, 1, (PixelLayout)(-1), FtifError.UnsupportedPixels)]
    public void FromOwnedRowsRejectsInvalidInputsLikeTheConstructor(int width, int height, PixelLayout layout,
        FtifError code)
    {
        var ct = TestContext.Current.CancellationToken;

        FtifException owned = Assert.Throws<FtifException>(() =>
            FromOwnedRows(width, height, layout, Array.Empty<byte>(), ct));

        FtifException copied = Assert.Throws<FtifException>(() =>
            new PixelBuffer(width, height, layout, ReadOnlyMemory<byte>.Empty));
        Assert.Equal(code, owned.Code);
        Assert.Equal((copied.Code, copied.Message), (owned.Code, owned.Message));
    }

    [Fact]
    public void FromOwnedRowsHonoursCancellationBeforeTouchingPixels()
    {
        var rows = (byte[])Rgba.Clone();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => FromOwnedRows(4, 1, PixelLayout.Rgba32Straight, rows,
            cancelled.Token));

        Assert.Equal(Rgba, rows);
    }

    [Fact]
    public void ComputeSha256HonoursACancelledToken()
    {
        // 导出校验把调用方的令牌传进像素哈希（EditorImageFileWriter.Verify）：哈希读第一行之前就必须因已取消的令牌中止。
        var buffer = new PixelBuffer(4, 1, PixelLayout.Rgba32Straight, Rgba);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => ComputeSha256(buffer, cancelled.Token));

        Assert.Equal(buffer.ComputeSha256(), ComputeSha256(buffer, TestContext.Current.CancellationToken));
    }

    private static PixelBuffer FromOwnedRows(int width, int height, PixelLayout layout, byte[] rows,
        CancellationToken ct) =>
        Unwrap(() => (PixelBuffer)FromOwnedMethod.Invoke(null, [width, height, layout, rows, ct])!);

    private static string ComputeSha256(PixelBuffer buffer, CancellationToken ct) =>
        Unwrap(() => (string)HashMethod.Invoke(buffer, [ct])!);

    private static T Unwrap<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw new UnreachableException();
        }
    }
}
