# 六级截图标注工具（lv6-remark）

Windows 10 及以上 x64 截图标注工具。打开图片，添加箭头、编号、模糊等标注；保存为 FTIF 后可继续编辑，也可导出 PNG、JPG 或 TIFF。

## 开始使用

1. 从维护者获取 Windows x64 桌面发布包，并完整解压。
2. 安装 **.NET 10 x64 运行时 Microsoft.NETCore.App 10.0.15 或更新的 10.0.x**，运行 `lv6-remark.exe`。请保持程序与同目录的原生 DLL 在一起，详见[运行环境](运行环境.txt)。
3. 打开或拖入图片进行标注；保存 FTIF 保留可编辑标注，导出普通图片用于分享。

当前仓库不附带预编译安装包。FTIF 可保留上一版标注并查看或恢复；含敏感信息的 FTIF 请只分发核验过的平面导出图。

## 其他入口

- [标注 CLI](cli/SKILL.md)：Windows/Linux x64 无界面标注、脚本处理和导出，需要相同的 .NET 运行时。
- [ftif2tif](cli/README.md)：Windows/Linux x64 导出已保存的合成图，不修改原工程。
- [批量转换](docs/batch-conversion.md)：桌面应用批量导出或检查 FTIF。
- [使用、开发与打包指南](docs/usage-development.md) · [项目文档](docs/README.md) · [发行说明规范](docs/release-notes.md)
- [安全说明](SECURITY.md) · [架构说明](ARCHITECTURE.md)

## 许可证

本项目基于 ShareX.ImageEditor（Copyright (c) 2007–2026 ShareX Team，GPL-2.0-or-later）及其衍生代码，整体按 **GPL-3.0-only** 分发。详见 [LICENSE](LICENSE) 和[第三方声明](THIRD_PARTY_NOTICES.md)。
