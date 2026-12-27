# 六级截图标注工具（lv6-remark）

`lv6-remark` 是一款面向中文版 Windows 10 及以上 x64 系统的桌面截图标注工具。仓库、应用包、命名空间与可执行文件使用技术名 `lv6-remark`，界面显示名为「六级截图标注工具」。

[项目文档](README.md) · [架构说明](../ARCHITECTURE.md) · [安全说明](../SECURITY.md) · [第三方声明](../THIRD_PARTY_NOTICES.md)

发布包由维护者从本仓库干净源码构建；当前仓库不附带预编译安装包。

## 功能概览

- 浏览窗口按目录展示缩略图与文件夹，可预览图片，也可将文件拖到 `lv6-remark.exe` 直接进入编辑。缩略图右上角显示格式与分辨率；支持文件列表的“详细信息”视图、按文件名／格式／大小／修改时间排序和按格式分组。
- 按 `Ctrl+F` 筛选文件，从结果打开图片后可在编辑器中按可见顺序手动切图并查看进度；退出队列可恢复目录导航。
- 选中图片后按 `Delete` 或右键“删除”移入回收站（`Shift+Delete` 永久删除）；所在磁盘没有回收站时先确认再永久删除。操作结果以提示条显示。
- 支持矩形、椭圆、箭头、线条、文字、编号、高亮、模糊、马赛克、均色、放大镜、自由绘制等标注，可在批注清单中调序、显示／隐藏、锁定和删除。
- 保存为 FTIF（`.ftif`）可保留只读底图、可独立编辑的标注和合成图；分享时可导出标准 TIFF、PNG 或 JPG。FTIF 内保留至多一版旧标注，可查看差异、恢复或清除历史。
- 支持复制／粘贴标注、复制成图到系统剪贴板、全屏查看与操作提示（`F1`）；需要离屏或脚本化操作时可使用 `lv6-remark-cli`。
- 支持从 FTIF 批量转换输出，也可仅检查文件完整性；浏览器或批量转换只读取已保存 `.ftif` 中的成图，不改写原件。

## 运行要求

将 Windows x64 发布 ZIP 解压到任意文件夹后运行 `lv6-remark.exe`。框架依赖版需要 **.NET 10 x64 运行时 Microsoft.NETCore.App 10.0.15 或更高的 10.0.x**。请保持可执行文件与同目录的三个原生 DLL 在一起，启动时直接加载它们，无需解包。详细说明见[运行环境.txt](../运行环境.txt)。

设置优先写入程序旁的 `config/settings.json`；该目录不可写时改用 `%LocalAppData%\lv6-remark\settings.json`。日志独立选择程序旁的 `logs` 或用户目录下的 `logs`，以 UTF-8 逐行记录，按本地日期分文件，保留 14 天，可通过 `operationId` 关联同一次操作。

程序可在当前用户范围内把 `.ftif` 与 `.mtif` 登记到“打开方式”，两种格式各有专用图标，双击即可打开，无需管理员权限。可在设置页的「文件关联」中取消或重新关联，也可运行 `lv6-remark.exe --register-file-associations`／`--unregister-file-associations`。

## 无界面标注与导出（CLI）

解压完整的 `lv6-remark-cli` 框架依赖 ZIP，Windows x64 使用 `.\lv6-remark-cli.exe`，Linux x64 使用 `./lv6-remark-cli`。两个平台都需要 **.NET 10 x64 运行时 Microsoft.NETCore.App 10.0.15 或更新的 10.0.x**；包已启用局部裁剪，不携带完整运行时文件。Linux 还需要系统 fontconfig 等 Skia 依赖，无需显示服务；重绘字体随包提供。示例坐标单位为原图像素。

运行 `lv6-remark-cli --help` 查看概览，`--help --all` 查看完整手册，`add average --help` 查看单项参数；`--help --json` 返回机器可读的命令与参数说明，`--schema` 导出批处理 Schema。

```sh
./lv6-remark-cli add input.png average --x 20 --y 30 --width 160 --height 40 -o marked.ftif --export marked.png
./lv6-remark-cli list marked.ftif
./lv6-remark-cli apply marked.ftif --script examples/operations.json -o revised.ftif
./lv6-remark-cli preview revised.ftif -o preview.png --max-size 1200
```

默认只新建输出。编辑已有 FTIF 时可用 `--in-place` 代替 `-o`：

```sh
./lv6-remark-cli apply project.ftif --script operations.json --in-place
```

批量编辑可从标准输入读取 JSON。详见 [CLI 操作说明](../cli/SKILL.md) 和 [JSON Schema](../cli/operations.schema.json)。使用 `lv6-remark-cli list project.ftif --previous` 查看上一版标注，使用 `lv6-remark-cli restore project.ftif -o recovered.ftif` 另存恢复结果。涉及隐私的 FTIF 请只分发核验过的平面导出图。

## 命令行导出 TIFF

发布包同时提供 Linux x64 与 Windows x64 的独立 `ftif2tif` 工具。解压后运行 `./ftif2tif "截图.ftif"`（Windows 为 `.\ftif2tif.exe "截图.ftif"`），在原文件旁生成同名 `.tif`。可追加输出路径；已有文件不会被覆盖。详见 [ftif2tif 说明](../cli/README.md)。

## 批量转换 FTIF

在浏览窗口右键选择转换当前可见的 FTIF，或在编辑窗口顶栏点「批量转换…」，将一组 FTIF 文件拖入清单或点「添加文件…」。可一次输出为标准 TIFF、PNG 或 JPG，也可选择「仅检查完整性」。窗口显示逐文件结果，支持停止、复制报告，以及跳过失败项或继续未处理项。详见[批量转换用法](batch-conversion.md)。

## 开发与测试

安装 x64 .NET SDK 10 或 11 及 .NET 10 x64 运行时。Linux 像素测试还需要 Skia 使用的系统字体和字体库（例如 Debian 的 `libfontconfig1`、`libfreetype6` 与 `fonts-dejavu-core`）；测试项目会还原对应的 Linux Skia 原生依赖。

Linux 桌面界面通过 Fontconfig 使用系统字体：界面字体栈依次为 Segoe UI、Microsoft YaHei UI、SimHei、Noto Sans CJK SC、Inter，启动时同时注册 Microsoft YaHei UI、SimHei、Noto Sans CJK SC 与内置 Inter 的回退；文字标注可选 SimHei、SimSun、FangSong、KaiTi，缺字时回退 Microsoft YaHei、Microsoft YaHei UI 与系统默认字体。建议安装 `fonts-noto-cjk` 并确保 Fontconfig 可见。CLI 重绘固定使用随包的 Inter 与 Droid Sans Fallback，不依赖系统中文字体。

```sh
dotnet build lv6-remark.sln -c Release
dotnet test lv6-remark.sln -c Release
bash build/check.sh          # 全量门禁：审计构建、界面中文化扫描、格式校验、架构边界与诊断基线、全部测试、覆盖率、发布预演
bash build/check.sh --fast   # 快检：同样的构建与静态检查、快检集测试、发布预演，不含覆盖率
python3 tools/test_static_gates.py  # 静态门禁自检
```

`build/check.sh` 是统一门禁：任一步失败即非零退出，构建警告按错误处理；Release x64 构建挂载架构边界门禁的构建钩子与编译期分析器，由 `tools/check_boundaries.py` 消费本轮产物。设置 `LV6_CHECK_RECOMMENDED=1` 可为快检增加 Recommended 诊断基线检查。`--fast` 只运行 `Lv6.Remark.Tiff.Tests` 全量与 [SMOKE_TESTS.md](../SMOKE_TESTS.md) 登记的 `Lv6.Remark.Tests` 快检集，不替代合入前的全量门禁。`--verify-package` 会实际出包到暂存区并核对 ZIP 不含测试、Coverlet 或静态门禁工具资产。`build/test.sh` 可单独运行测试并输出 TRX；详见 [SMOKE_TESTS.md](../SMOKE_TESTS.md)。

```sh
# 需要 Python 3.11+ 与启用 libtiff 的 Pillow。
python3 tools/make_samples.py --out artifacts/fixtures
python3 tools/make_samples.py --real-4k /path/to/desensitized.png --out artifacts/fixtures
python3 tools/verify_ftif.py artifacts/F-A.ftif --expected artifacts/fixtures/manifest.json --sample F-A
python3 tools/verify_ftif.py artifacts/clean.tif --clean-tiff
python3 tools/check_ui_language.py
```

Linux 桌面烟测额外需要 `xvfb`、`xauth`、`openbox`、`wmctrl`、`xdotool` 和 Fontconfig 可见的 CJK 字体。构建 Release 后运行 `xvfb-run -a bash tools/smoke-desktop.sh`。参见 [SMOKE_TESTS.md](../SMOKE_TESTS.md)。

## 打包

Linux 需要 Bash、Python 3.11+ 和 SDK；Windows PowerShell 可直接运行 `build/publish.ps1`。

```sh
bash build/publish.sh --dry-run
bash build/publish.sh
bash build/publish.sh --output /tmp/lv6-remark-release
```

```powershell
.\build\publish.ps1 -DryRun
.\build\publish.ps1
.\build\publish.ps1 -WithSymbols -OutputDirectory .\dist
```

正式发布入口 `bash build/publish.sh` 默认在 `dist/` 生成桌面包、同版本的 `lv6-remark-cli-<版本>-{linux,win}-x64.zip` 和 `lv6-remark-ftif2tif-<版本>-{linux,win}-x64.zip`。Windows PowerShell 脚本只打桌面包，验包需要 Python 3.11+。请解压整个 ZIP，保持可执行文件与依赖库的相对位置。

| 默认发布物 | 用途 |
| --- | --- |
| `lv6-remark-1.0.0-win-x64.zip` | 框架依赖版图片标注应用，附运行环境说明、许可证与第三方声明。 |
| `lv6-remark-cli-1.0.0-win-x64.zip`、`lv6-remark-cli-1.0.0-linux-x64.zip` | 框架依赖标注 CLI（局部裁剪），含字体、脚本协议与示例。 |
| `lv6-remark-ftif2tif-1.0.0-win-x64.zip`、`lv6-remark-ftif2tif-1.0.0-linux-x64.zip` | 独立 TIFF 导出命令行工具。 |

需要调试符号时，加 `--with-symbols`（PowerShell 为 `-WithSymbols`），脚本会为每个包另产出 `*-symbols.zip`。发布脚本检查包内容与运行时配置，并打印 ZIP 的 SHA-256。

应用图标、文件关联图标和图标源文件位于 [assets/icons/](../assets/icons/)，生成脚本也在该目录中。

## 源码目录

| 目录 | 内容 |
| --- | --- |
| `src/Lv6.Remark.App/` | Avalonia 桌面程序入口、单实例与窗口协调 |
| `src/Lv6.Remark/` | 批注模型、画布、编辑界面与应用服务 |
| `src/Lv6.Remark.Tiff/` | FTIF 与标准 TIFF 编解码 |
| `cli/` | 无界面标注 CLI 与 ftif2tif 工具 |
| `docs/` | 公开技术文档 |
| `tests/` | 纯托管格式测试与编辑器／浏览／持久化／快照确定性测试 |
| `assets/`、`build/`、`tools/` | 图标资源、构建脚本、门禁与测试辅助工具 |

## 许可证与上游声明

本项目基于 ShareX.ImageEditor（Copyright (c) 2007–2026 ShareX Team，GPL-2.0-or-later）及其衍生代码，整体按 **GPL-3.0-only** 分发：见 [LICENSE](../LICENSE) 与 [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md)。第三方 NuGet 包与随包字体的版权和许可证说明见同一文件。
