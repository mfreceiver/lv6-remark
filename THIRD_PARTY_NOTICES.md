# 第三方声明与许可证说明

本项目整体按 **GNU General Public License v3.0 only（GPL-3.0-only）** 分发。仓库根目录的 [LICENSE](LICENSE) 为 GPL-3.0 全文。以下列出来源、第三方依赖与随包字体的版权和许可信息。

## 上游来源：ShareX / ShareX.ImageEditor

本项目的编辑与图像处理部分衍生自 **ShareX.ImageEditor**（ShareX 项目的 UI 无关编辑器库）：

- 上游项目：ShareX / ShareX.ImageEditor（<https://github.com/ShareX/ShareX>）
- 版权：Copyright (c) 2007–2026 ShareX Team
- 上游许可：**GNU General Public License v2.0 or later（GPL-2.0-or-later）**

仓库内 95 个衍生 C# 源文件保留了上游原有的 ShareX 版权声明与 GPL-2.0-or-later 授权正文，未做删除或改写。GPL-2.0-or-later 允许按 GPL-3.0 的条款组合与再分发；本项目将包含这些衍生代码及其余原创代码的整体组合作品按 **GPL-3.0-only** 分发。上游保留其原始版权与许可声明。

## 随包字体

### Droid Sans Fallback

- 文件：`cli/fonts/DroidSansFallbackFull.ttf`
- 版权：Copyright © 2006–2010 Google Corp.；Droid 是 Google Corp. 的商标
- 许可：**Apache License 2.0**
- 包内附带完整许可证文本：[`cli/fonts/LICENSE.txt`](cli/fonts/LICENSE.txt) 与 [`cli/fonts/NOTICE`](cli/fonts/NOTICE)

### Inter

- 文件：通过 NuGet 包 `Avalonia.Fonts.Inter` 12.1.0 随应用嵌入
- 版权：The Inter Project Authors（Rasmus Andersson 及贡献者）
- 许可：**SIL Open Font License 1.1**

## NuGet 依赖

版本由 [`Directory.Packages.props`](Directory.Packages.props) 集中管理。运行时应用、桌面程序集或 CLI 包会包含下列依赖的相应部分（测试与静态门禁工具依赖不随产品发布包分发）。

| 包 | 版本 | 用途 | 许可 | 版权／上游 |
| --- | --- | --- | --- | --- |
| `Avalonia`、`Avalonia.Desktop`、`Avalonia.Controls.ColorPicker`、`Avalonia.Fonts.Inter`、`Avalonia.Themes.Fluent`、`Avalonia.Skia` | 12.1.0 | 跨平台桌面界面、主题、字体与 Skia 渲染 | MIT | Avalonia Team（AvaloniaUI OÜ）及贡献者；Inter 字体另见上方 SIL OFL 1.1 |
| `Avalonia.Headless`、`Avalonia.Headless.XUnit` | 12.1.0 | 无显示服务测试与标注 CLI 宿主（仅开发测试及 CLI 包） | MIT | Avalonia Team |
| `SkiaSharp`、`SkiaSharp.NativeAssets.Win32`、`SkiaSharp.NativeAssets.Linux` | 3.119.4 | 2D 图形与图像编解码 | MIT | Microsoft Corporation；原生资产包含 Skia、HarfBuzz 等组件，其许可见 NuGet 包内声明 |
| `BitMiracle.LibTiff.NET` | 2.4.660 | TIFF 与 FTIF 底层编解码 | BSD 3-Clause（含 libtiff 的 BSD 风格许可；以包和上游页面为准） | Bit Miracle 与 libtiff 贡献者 |
| `CommunityToolkit.Mvvm` | 8.4.2 | MVVM 辅助组件 | MIT | Microsoft Corporation 及贡献者 |
| `xunit.v3`、`xunit.runner.visualstudio` | 3.2.2 / 3.1.4 | 单元测试（仅测试工程） | Apache-2.0 | jnewkirk、bradwilson 及贡献者 |
| `Microsoft.NET.Test.Sdk` | 17.14.1 | 测试运行支撑（仅测试工程） | MIT | Microsoft Corporation |
| `coverlet.collector` | 6.0.4 | 测试覆盖率（仅测试工程，不随包分发） | MIT | tonerdo 及贡献者 |
| `Microsoft.CodeAnalysis.CSharp`、`Microsoft.Build.Framework` | 5.12.0 / 17.14.28 | 架构边界静态门禁工具（仅开发工具） | MIT | Microsoft Corporation |

各 NuGet 包的完整许可文本和声明随其分发文件提供；再分发时请保留对应的版权与许可声明。

## 图标与示例资源

仓库内的应用图标、文件关联图标、格式图标、界面示例水印与示例资源为本项目原创或通用几何设计，不包含 ShareX 商标素材，也不包含任何医疗机构名称或标识。图片示例中的姓名、号码、邮箱均为明显占位内容。

## 免责声明

本软件按“现状”提供，不附带任何明示或暗示的担保。完整法律条款以 [LICENSE](LICENSE) 为准。若需报告安全问题，请参阅 [SECURITY.md](SECURITY.md)。
