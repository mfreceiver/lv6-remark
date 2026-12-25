# 设计与工程决策记录

本文件记录对项目架构、工程门禁和许可边界有约束力的决策。新增或修改会影响架构边界、诊断基线或第三方许可的决策时，应在此登记并同步更新相关文档与基线。

## D1 本地离线与只读原件

`lv6-remark` 不包含账号、遥测、自动更新或网络上传。打开的原图始终只读；标注保存在 `.ftif` 轨迹中，其他导出格式都是平面图片。所有落盘写入经临时文件、回读校验和原子提交，失败不损坏原文件。

## D2 FTIF 作为唯一可编辑格式

`.ftif` 保存只读底图、可编辑标注轨迹与最新成图，并在文件内至多保留一版旧标注。批量转换和浏览器导出只读取已保存 `.ftif` 的成图，不写入轨迹；编辑器对普通图片“另存为”时写出当前捕获的合成结果，同样不改写原件。

## D3 许可边界

项目整体按 **GPL-3.0-only** 分发。衍生自 ShareX.ImageEditor 的 95 个 C# 源文件保留原始版权声明与 GPL-2.0-or-later 授权正文；GPL-2.0-or-later 与 GPL-3.0-only 兼容，整体组合作品按 GPL-3.0-only 分发。第三方依赖、字体与图标来源见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## D4 原创通用视觉资产

应用图标、文件关联图标、格式图标和界面水印使用原创、通用的几何与标注主题设计，不包含任何 ShareX 商标素材，也不包含任何医疗机构名称、标识或代码。示例截图只使用明显占位内容。

## D117 快检与全量门禁

`bash build/check.sh --fast` 用于日常快速反馈，运行审计构建、界面中文化扫描、格式校验、架构边界检查、快检集测试与发布预演；`--fast` 不替代合入前的全量门禁 `bash build/check.sh`（含完整测试、覆盖率与诊断基线）。覆盖率配置文件 `build/coverage.runsettings` 与 `build/test.runsettings` 中的 RunConfiguration 保持同步。快检集在 `build/check.sh` 的 `fast_classes` 登记，并与 [SMOKE_TESTS.md](SMOKE_TESTS.md) 保持同步。

## D129 架构边界门禁

`tools/check_boundaries.py` 在统一门禁 `bash build/check.sh` 的真实 Release 构建上运行，依据 [ARCHITECTURE.md](ARCHITECTURE.md) §1、§5 与 §7 核对工程引用、内部反向依赖例外、跨目录 partial、未分层文件、分析器与编译器配置来源。例外必须先在 §5 逐符号登记；未登记的新增反向依赖、跨目录 partial 或未分层文件直接失败。基线差分写入必须提供本文件中已登记的决策号和原因。

## D130 诊断基线门禁

`tools/check_diagnostics.py` 使用独立的 Recommended 编译、随机令牌和 `artifacts/recommended/` 输出根核对分析器诊断，并把可接受的既有告警按物理文件、声明、调用站位与语法记号指纹登记在 `build/diagnostics-baseline.json`。全量门禁运行该阶段，快检默认跳过；可通过 `LV6_CHECK_RECOMMENDED=1` 显式为快检开启。基线迁移或写入必须在命令行提供 `D130: <原因>`。

## D167 浏览器预览诊断与布局

浏览器预览缩略图布局与输入交互的诊断基线随布局迁移刷新。预览缩略图行与编辑会话的访问由运行时静态守卫约束：白名单额度只归具名成员，窗口外部不得引用内部缩略图行实现；输入捕获与触摸取消行为由 Headless 回归测试守护。修改 Avalonia 版本或预览布局后，应重新运行相关 Headless 测试并核对诊断基线。

## D168 CLI 与测试资产隔离

标注 CLI 与 `ftif2tif` 是解决方案外的 .NET 文件应用，按警告即错误编译并独立验包。标注 CLI 包允许携带 `Avalonia.Headless` 与 Skia/HarfBuzz 原生库，但所有发布包均不得包含 xUnit 适配器、测试程序集、覆盖率采集器或静态门禁工具；发布脚本与 `build/check.sh --verify-package` 负责核对。
