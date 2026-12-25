# ftif2tif

将一个 .ftif 工程中已保存的合成图导出为普通单页 TIFF。保留原始尺寸、像素和 DPI。标注已合并到图像中，输出不含底图副本、缩略图或可编辑轨迹。只校验合成图，不修复损坏的工程。请保留原工程。

按平台解压整个 ZIP。框架依赖版需要 .NET 10 x64 运行时（10.0.15 或更新的 10.0 补丁）。

Linux x64

```sh
./ftif2tif "截图 1.ftif"
```

Windows x64（PowerShell）

```powershell
.\ftif2tif.exe "截图 1.ftif" "D:\导出\结果.tiff"
```

若 Linux 解压后没有执行权限，运行 `chmod +x ftif2tif`。框架依赖版也可用 `dotnet ftif2tif.dll "截图 1.ftif"`。

省略输出路径时在源文件旁生成同名 .tif。指定输出时目录须存在，扩展名为 .tif 或 .tiff。拒绝覆盖。成功时输出绝对路径并返回 0，读取、校验或写入失败返回 1，参数错误返回 2。错误消息写入标准错误。使用 `--help` 查看用法。
