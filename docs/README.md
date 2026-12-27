# 项目文档

面向使用者与开发者的入口：

- [README](../README.md)：功能概览、运行要求与入口。
- [使用、开发与打包指南](usage-development.md)：配置、CLI 示例、构建测试与发布包。
- [发行说明规范](release-notes.md)：后续版本的说明与校验要求。
- [架构说明](../ARCHITECTURE.md)：工程依赖、核心业务链路、状态与原件所有权、不变量、内部边界例外与静态门禁。
- [设计与工程决策](../DECISIONS.md)：离线与只读原件、FTIF、许可边界、图标原创性与门禁规则。
- [冒烟测试清单](../SMOKE_TESTS.md)：统一门禁快检集测试类与发布前人工桌面冒烟步骤。
- [批量转换](batch-conversion.md)：应用内批量导出/完整性检查的行为、输出保证与命令行等价入口。
- [安全说明](../SECURITY.md)：离线边界、文件与截图隐私、漏洞报告渠道与 Issue 脱敏提醒。
- [第三方声明](../THIRD_PARTY_NOTICES.md)：ShareX.ImageEditor 上游来源、NuGet 依赖与随包字体许可。
- [CLI 使用说明](../cli/README.md) 与 [CLI 技能说明](../cli/SKILL.md)：标注 CLI、FTIF 检查/转换与 `operations.json` 协议。
- [操作协议 Schema](../cli/operations.schema.json) 与 [示例](../cli/examples/operations.json)：供脚本生成与校验标注操作。

开发与验证命令：

```bash
# 统一门禁（快检）
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
bash build/check.sh --fast

# 生成示例图片（用于手动复现，不依赖真实截图）
python3 tools/make_samples.py

# 重新生成图标资源
python3 assets/icons/generate.py
```

图标生成脚本位于 [`assets/icons/generate.py`](../assets/icons/generate.py)，依赖 Python 3 与 Pillow。
