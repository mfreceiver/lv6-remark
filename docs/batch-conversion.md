# 批量转换

应用内批量转换把一组已保存的 `.ftif` 成图导出为平面图片，或只检查工程完整性而不写文件。它不会改写源文件，也不会把平面图片重新变成可编辑工程。

## 使用方式

1. 在浏览窗口右键选择「转换当前可见的 FTIF」，或在编辑窗口顶栏点击「批量转换…」。
2. 在清单中拖入或点击「添加文件…」选择 `.ftif` 文件。
3. 选择输出格式：
   - **TIFF**：平面多页/位深按成图编码；适合归档与继续排版。
   - **PNG**：无损平面图，适合插入文档或演示文稿。
   - **JPG**：有损压缩平面图，可配置 JPEG 质量。
4. 选择输出位置（源文件旁或自定义目录）与同名策略（覆盖前询问、自动改名或跳过）。
5. 点击开始后，窗口逐文件显示结果；可随时停止，或复制结果报告。失败的文件不会被删除，也不会留下半成品目标文件。

若只需要验证工程文件是否完整，选择「仅检查完整性」。该模式只读检查 FTIF 容器、底图/轨迹/成图校验值与可解码性，不生成输出。

## 输出与安全保证

- 每个输出先写入目标目录内的唯一临时文件，关闭并回读验证后，再以禁止覆盖的原子方式提交到目标路径。
- 输出直接从源 `.ftif` 中保存的成图读取；不包含未保存的编辑状态，因为批量转换只处理磁盘上的工程文件。
- 源 `.ftif` 始终只读；批量转换不修改源文件的时间戳与字节。
- 若源文件不是有效的 `.ftif` 或不含成图，该文件记为失败并保留原因，其余文件继续或按停止指令结束。

## 命令行等价入口

批量与单文件自动化可以使用解决方案外的 CLI，完整协议见 [cli/SKILL.md](../cli/SKILL.md)；`ftif2tif` 的独立导出用法见 [cli/README.md](../cli/README.md)：

```bash
# 单个图片标注并导出为可编辑工程与平面成图
dotnet run --file cli/lv6-remark-cli.cs -- apply input.png --script operations.json -o marked.ftif --export marked.png

# 校验操作脚本与实际工程，但不写文件
dotnet run --file cli/lv6-remark-cli.cs -- apply project.ftif --script operations.json --dry-run

# 从 FTIF 导出平面 TIFF（只读，不修改原工程）
dotnet run --file cli/ftif2tif.cs -- project.ftif output.tif
```

`operations.json` 的结构与示例见 [`cli/operations.schema.json`](../cli/operations.schema.json) 与 [`cli/examples/operations.json`](../cli/examples/operations.json)。
