---
name: lv6-remark-cli
description: 在 Windows 或 Linux 上无交互地创建、检查、修改 FTIF 标注，预览或导出 PNG、JPEG 和 TIFF。
---

# lv6-remark-cli：无交互标注

运行环境：Windows 与 Linux x64 均为框架依赖发布，需要 .NET 10 x64 运行时（Microsoft.NETCore.App 10.0.15 或更新的 10.0.x）。Linux 还需要系统 fontconfig 等 Skia 依赖，无需显示服务；重绘字体已随包提供。

## 发现能力

首次接入先运行 `lv6-remark-cli --help --json`，识别 `helpVersion`、`protocolVersion` 与 `version`。机器可读帮助为单行 UTF-8 JSON。按 `commands` 选择命令，在 `annotationTypes` 中选标注。新增时从 `requiredOnAdd` 选择一组完整几何字段，按 `allowedFields` 和 `defaults` 补充属性。`fields` 给出 JSON 字段与 CLI 参数的对应，`options` 给出命令选项。使用 `schema` 校验批处理结构，再运行 `apply --dry-run` 检查操作与实际工程的关系。

```sh
lv6-remark-cli --help
lv6-remark-cli --help --all
lv6-remark-cli help apply
lv6-remark-cli add average --help
lv6-remark-cli update text --help --json
lv6-remark-cli --schema
lv6-remark-cli --version --json
```

帮助中的 `update TYPE` 用于查询属性。实际更新使用 `update INPUT --id UUID`。仅在切换效果时指定 `--type`。帮助、版本和 Schema 无需输入文件，不启动图形环境。`--schema` 输出 JSON Schema Draft 2020-12，内容与随包文件一致。

## 执行业务命令

Windows 与 Linux 使用相同命令和 JSON 协议。坐标为原图像素；数值不随预览尺寸缩放。默认只创建新文件。不接受 `.mtif`。父目录必须存在。成功时 stdout 输出一行 JSON；失败时 stderr 输出一行 JSON，退出码为 2（参数或操作错误）或 1（读取、渲染、写入错误）。`operationIndex` 是从 0 开始的操作序号，非操作错误时为 null。`document` 在工程成功提交后填入路径；如果随后导出失败，错误结果仍报告已提交的工程路径。成功结果含画布尺寸、标注数组、数量、ref 到 UUID 的映射及导入警告。业务命令默认 JSON，`--json` 可省略。

```
lv6-remark-cli list input.ftif
lv6-remark-cli list input.ftif --previous
lv6-remark-cli restore input.ftif -o recovered.ftif
lv6-remark-cli restore input.ftif --in-place
lv6-remark-cli create input.png -o project.ftif
lv6-remark-cli add input.ftif rectangle --x 10 --y 20 --width 100 --height 60 --color '#ff0000' -o marked.ftif
lv6-remark-cli move marked.ftif --id UUID --dx 10 --dy 5 -o moved.ftif
lv6-remark-cli move marked.ftif --id UUID --dx 10 --dy 5 --in-place
lv6-remark-cli apply marked.ftif --script operations.json --in-place --dry-run
lv6-remark-cli update marked.ftif --id UUID --type average -o averaged.ftif
lv6-remark-cli reorder marked.ftif --id UUID --front -o front.ftif
lv6-remark-cli delete marked.ftif --id UUID -o deleted.ftif
lv6-remark-cli preview marked.ftif -o preview.png --max-size 1600
lv6-remark-cli export marked.ftif -o export.jpg --quality 95
lv6-remark-cli apply input.png --script operations.json -o marked.ftif --export marked.png
cat operations.json | lv6-remark-cli apply input.png --script - -o marked.ftif --dry-run
```

`add/update/move/delete/reorder` 和非空 `apply` 可以用 `--in-place` 代替 `-o`，仅限已有可编辑 FTIF，拒绝只读文件、符号链接和重解析点。原地保存会替换原文件。检测到打开后的文件戳变化时提交失败，先重新读取再决定是否重试。`--export` 仍须指定新路径。若失败响应中 `document` 已有值，工程已提交，不要重复应用操作。

`--dry-run` 校验、合成但不写文件；`-o` 可省略。`preview` 默认最长边 1600，`export` 默认原尺寸；`--max-size` 为正整数，`--quality` 仅适用于 JPEG，为 1–100，默认 95。导出支持 PNG、JPEG、TIFF。工程及导出各自原子提交，工程提交后导出失败不会撤销工程。可编辑工程无操作时使用同次读取、验证的已保存成图；损坏成图需要重建时使用轨迹重绘。只读工程只允许预览和导出。

## 上一版标注

FTIF 对同一底图只保留最近一次标注变化前的已保存版本。批量操作只轮换一次。用 `list --previous` 读取，`restore` 将整套旧标注连同 Id 和顺序恢复到当前底图，重新合成。支持 `-o` 或 `--in-place`、`--export` 和 `--dry-run`。原地恢复再次执行会交换两个版本。没有可用历史时这两个命令返回 2，不写文件。首次保存、替换底图、旧程序重新保存或轨迹总量超过 16 MiB 时可能没有历史。

FTIF 可能含已删除的文字与标注。MTIF 只迁移当前标注。对外分享前请检查平面导出图。

## JSON v1

见 [operations.schema.json](operations.schema.json) 和 [示例](examples/operations.json)。`apply` 必须提供 `version: 1` 与 `operations` 数组；禁止未知字段和重复 JSON 字段。全部操作及轨迹在落盘前验证；逐项验证失败报告该操作序号，全局轨迹验证失败时序号为 null。`add` 可指定唯一的 `ref`，后续操作用 `ref` 或已有 `id`（二者择一）定位；保存和更新保持 UUID，新增生成 UUID。列表顺序就是绘制顺序，`reorder` 的 `back` 和 `front` 分别是底层和顶层，字符串数字表示从底层起的零基位置。

支持 `rectangle`、`ellipse`、`line`、`arrow`、`freehand`、`text`、`speechBalloon`、`number`、`highlight`、`blur`、`pixelate`、`magnify`、`average`。`average` 是自动从底图取样的正式效果，不接受 `amount`。`update` 的 `type` 仅可在 blur、pixelate、average 间切换并保留 UUID。

新增几何用 `x,y,width,height`（宽高为正）或 `from,to` 两个 `[x,y]`，自由画需 `points`（至少两个点）。文字仅给 `x,y` 时默认尺寸为 200×60。序号用 `x,y` 表示圆心，由字号决定尺寸。直线与箭头用 `from,to` 指定端点。`update` 可单独修改 `x`、`y`、`width`、`height`；修改位置会移动附属点。效果必须至少有 1×1 像素并与原图相交，线段两端不能重合。锁定的标注只允许先通过 `update` 显式设 `locked: false` 解锁。`move` 使用 `dx,dy` 并平移附属点。属性可按类型提供：`color`、`fill`、`strokeWidth`、`rotation`、`visible`、`locked`，但不适用的效果属性会报错；文字、气泡、序号的 `color` 设置文字颜色；非均色效果可用 `ellipse`，blur、pixelate、magnify 可用正数 `amount`；文字或气泡可用 `text`，文字、气泡、序号可用 `fontSize`；序号可用 `number`；放大镜可用 `source`；序号和气泡可用 `tail`。不适用字段会报错。CLI 单项命令采用同名参数，驼峰字段改为短横线（如 `--font-size`；`--stroke` 也是 `--stroke-width` 的别名），点用 `--from 1,2`，自由画点用 JSON 字符串 `--points '[[1,2],[3,4]]'`，布尔属性需显式传 `true` 或 `false`。

## 字体和安全

CLI 重绘统一使用随包提供的 Inter 和 Droid Sans Fallback，保留原轨迹字体名供桌面编辑。系统特有字形、平台抗锯齿和桌面字体可能影响重绘像素。需要保留已保存的版面时直接用 export。FTIF 内含可恢复底图，即使使用均色遮盖也不能把工程当作脱敏成图分发。导出后检查遮盖范围及叠放顺序。
