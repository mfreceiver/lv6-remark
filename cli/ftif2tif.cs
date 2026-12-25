#:project ../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property TreatWarningsAsErrors=true

using Lv6.Remark.Tiff;

const string Usage = "用法：ftif2tif 输入.ftif [输出.tif|输出.tiff]（默认同目录同名 .tif，不覆盖已有文件）";
if (args is ["--help" or "-h"])
{
    Console.WriteLine(Usage);
    return 0;
}

if (args.Length is < 1 or > 2 ||
    !args[0].EndsWith(".ftif", StringComparison.OrdinalIgnoreCase) ||
    (args.Length == 2 && !args[1].EndsWith(".tif", StringComparison.OrdinalIgnoreCase) &&
        !args[1].EndsWith(".tiff", StringComparison.OrdinalIgnoreCase)))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

try
{
    var target = Path.GetFullPath(args.Length == 2 ? args[1] : Path.ChangeExtension(args[0], ".tif"));
    Export(args[0], target);
    Console.WriteLine(target);
    return 0;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
{
    Console.Error.WriteLine($"ftif2tif：{ex.Message}");
    return 1;
}

static void Export(string source, string target)
{
    if (File.Exists(target))
        throw new IOException($"目标已存在：{target}");

    var limits = new FtifLimits();
    var options = new FtifReadOptions(limits);
    using var input = File.OpenRead(source);
    var image = FtifReader.ReadVerifiedComposite(input, options, out var dpi, out var manifest, CancellationToken.None);
    var temp = Path.Combine(Path.GetDirectoryName(target)!, $".ftif2tif-{Guid.NewGuid():N}.tmp");
    var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    try
    {
        using (output)
            TiffEncoder.Write(output, image, dpi, new(limits), CancellationToken.None);

        // 清单的成图摘要已在读取时与像素核对一致；回读按相同的目录校验流式计算导出文件的摘要再比对，
        // 不再为校验整幅解码第二份像素。
        using (var check = File.OpenRead(temp))
        {
            var digest = FtifReader.DigestFirstPage(check, options, CancellationToken.None);
            if (digest.Width != image.Width || digest.Height != image.Height ||
                digest.Layout != image.Layout || digest.Sha256 != manifest.Composite)
                throw new IOException("导出文件像素校验失败。");
        }

        File.Move(temp, target, overwrite: false);
    }
    catch
    {
        try { File.Delete(temp); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"清理临时文件失败：{ex.Message}");
        }
        throw;
    }
}
