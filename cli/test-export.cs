#:project ../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property TreatWarningsAsErrors=true

using System.Diagnostics;
using System.IO.Compression;
using Lv6.Remark.Tiff;

var directory = Directory.CreateTempSubdirectory("ftif2tif-");
try
{
    var source = Path.Combine(directory.FullName, "中文 示例.ftif");
    var target = Path.ChangeExtension(source, ".tif");
    var limits = new FtifLimits();
    PixelBuffer color(byte r) => new(1, 1, PixelLayout.Rgb24, new byte[] { r, 23, 42 });
    var composite = color(151);
    var dpi = new Dpi(144, 120);
    using (var stream = File.Create(source))
        FtifWriter.Write(stream, new(composite, color(0), composite, "{}"u8.ToArray(), dpi, "1.0.0"),
            new(limits), CancellationToken.None);
    var original = File.ReadAllBytes(source);

    foreach (var rid in new[] { "linux-x64", "win-x64" })
    {
        var zip = Directory.GetFiles(args.Single(), $"lv6-remark-ftif2tif-*-{rid}.zip").Single();
        var bin = Path.Combine(directory.FullName, rid);
        ZipFile.ExtractToDirectory(zip, bin);
        var host = Path.Combine(bin, rid == "win-x64" ? "ftif2tif.exe" : "ftif2tif");
        var native = OperatingSystem.IsWindows() ? rid == "win-x64" : rid == "linux-x64";
        void Run(int expected, params string[] parameters)
        {
            var start = new ProcessStartInfo(native ? host : "dotnet") { UseShellExecute = false };
            if (!native)
                start.ArgumentList.Add(Path.Combine(bin, "ftif2tif.dll"));
            foreach (var parameter in parameters)
                start.ArgumentList.Add(parameter);
            using var child = Process.Start(start)!;
            child.WaitForExit();
            if (child.ExitCode != expected)
                throw new InvalidOperationException($"{rid} 退出码 {child.ExitCode}，预期 {expected}");
        }

        Run(0, "--help");
        Run(2);
        Run(2, source, source);
        Run(0, source);
        using (var result = File.OpenRead(target))
        {
            var options = new FtifReadOptions(limits);
            if (FtifReader.Probe(result, options) != TiffKind.Standard)
                throw new InvalidOperationException("输出仍带工程签名");
            result.Position = 0;
            var image = FtifReader.ReadFirstPage(result, options, out var actualDpi, CancellationToken.None);
            if (actualDpi != dpi || image.ComputeSha256() != composite.ComputeSha256())
                throw new InvalidOperationException("导出成图或 DPI 不符");
        }
        var renamed = Path.Combine(bin, "伪装.ftif");
        File.Move(target, renamed);
        Run(1, renamed, target);
        Run(0, source, Path.Combine(bin, "结果.tiff"));
        File.WriteAllText(target, "保留");
        Run(1, source);
        if (File.ReadAllText(target) != "保留" || !File.ReadAllBytes(source).SequenceEqual(original))
            throw new InvalidOperationException("覆盖了已有文件");
        File.Delete(target);
        Directory.CreateDirectory(target);
        Run(1, source);
        Directory.Delete(target);
        if (Directory.EnumerateFiles(directory.FullName, "*.tmp").Any())
            throw new InvalidOperationException("提交失败后遗留临时文件");

        // 多条带 RGBA 成图（300×200，默认 64 KiB 条带 → 每条 54 行、共 4 条，含半透明像素）：
        // CLI 内部回读改为逐条带计算摘要后，导出结果仍须与成图逐位一致。
        var wide = Path.Combine(directory.FullName, "宽图 示例.ftif");
        const int width = 300, height = 200;
        var rows = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rows[i * 4] = (byte)i;
            rows[i * 4 + 1] = (byte)(i * 7);
            rows[i * 4 + 2] = (byte)(i * 13);
            rows[i * 4 + 3] = i % 3 == 0 ? (byte)128 : (byte)255;
        }

        var wideComposite = new PixelBuffer(width, height, PixelLayout.Rgba32Straight, rows);
        var thumbnail = new PixelBuffer(256, 171, PixelLayout.Rgb24, new byte[256 * 171 * 3]);
        using (var stream = File.Create(wide))
            FtifWriter.Write(stream, new(wideComposite, wideComposite, thumbnail, "{}"u8.ToArray(), dpi, "1.0.0"),
                new(limits), CancellationToken.None);
        var wideTarget = Path.Combine(bin, "宽图结果.tif");
        Run(0, wide, wideTarget);
        using (var result = File.OpenRead(wideTarget))
        {
            var digest = FtifReader.DigestFirstPage(result, new(limits), CancellationToken.None);
            if (digest.Width != width || digest.Height != height || digest.Layout != PixelLayout.Rgba32Straight ||
                digest.Sha256 != wideComposite.ComputeSha256())
                throw new InvalidOperationException("多条带导出成图摘要不符");
            result.Position = 0;
            if (FtifReader.ReadFirstPage(result, new(limits), out _, CancellationToken.None).ComputeSha256() != digest.Sha256)
                throw new InvalidOperationException("多条带导出成图整幅解码摘要不符");
        }

        if (Directory.EnumerateFiles(bin, "*.tmp").Any())
            throw new InvalidOperationException("导出后遗留临时文件");
        Console.WriteLine($"{rid} 导出验证通过（{(native ? "本机入口" : "托管入口")}）");
    }
}
finally
{
    directory.Delete(true);
}
