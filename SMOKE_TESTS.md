# 冒烟测试与快检集清单

本文件记录统一门禁快检集与发布前的人工桌面冒烟步骤。自动测试以程序化逻辑、几何、像素与交互断言为准；界面视觉与真实桌面行为按本文人工核对。

## 1. 快检集测试类

`bash build/check.sh --fast` 运行 `Lv6.Remark.Tiff.Tests` 全量，以及下表 `Lv6.Remark.Tests` 测试类。该清单与 `build/check.sh` 的 `fast_classes` 保持一致：

| 测试类 |
| --- |
| `Lv6.Remark.Tests.Persistence.CaptureTests` |
| `Lv6.Remark.Tests.Persistence.DocumentSwitchTests` |
| `Lv6.Remark.Tests.Persistence.ImageImportTests` |
| `Lv6.Remark.Tests.Persistence.PixelBridgeVectorTests` |
| `Lv6.Remark.Tests.Persistence.MtifExportServiceTests` |
| `Lv6.Remark.Tests.Persistence.MtifImportServiceTests` |
| `Lv6.Remark.Tests.Persistence.MtifSerializerTests` |
| `Lv6.Remark.Tests.Persistence.SaveCaptureRegressionTests` |
| `Lv6.Remark.Tests.Persistence.SaveTransactionTests` |
| `Lv6.Remark.Tests.Persistence.TraceSerializerTests` |
| `Lv6.Remark.Tests.BatchConversion.BatchConversionDialogTests` |
| `Lv6.Remark.Tests.BatchConversion.BatchConversionTests` |
| `Lv6.Remark.Tests.Editor.AnnotationGeometryScalerTests` |
| `Lv6.Remark.Tests.Editor.EditorCoreMtifImportTests` |
| `Lv6.Remark.Tests.Editor.EditorCoreTests` |
| `Lv6.Remark.Tests.Editor.ProjectRecoveryTests` |
| `Lv6.Remark.Tests.Infrastructure.CaptureFixtureTests` |
| `Lv6.Remark.Tests.Infrastructure.SettingsStoreTests` |
| `Lv6.Remark.Tests.Infrastructure.FileAssociationTests` |
| `Lv6.Remark.Tests.Infrastructure.ThemeTokensTests` |
| `Lv6.Remark.Tests.Browser.BrowserTransferTests` |
| `Lv6.Remark.Tests.Browser.BrowserTransferInputTests` |
| `Lv6.Remark.Tests.Browser.BrowserExportTests` |
| `Lv6.Remark.Tests.Browser.BrowserFullscreenTests` |
| `Lv6.Remark.Tests.Browser.BrowserGroupedNavigationTests` |
| `Lv6.Remark.Tests.Browser.BrowserSettingsTests` |
| `Lv6.Remark.Tests.Browser.BrowserSortOrderTests` |
| `Lv6.Remark.Tests.Browser.DirectoryTreeGestureTests` |
| `Lv6.Remark.Tests.Browser.DirectoryTreeRowTests` |
| `Lv6.Remark.Tests.Browser.DirectoryTreeScaleTests` |
| `Lv6.Remark.Tests.Browser.FileEditorDiagnosticsTests` |
| `Lv6.Remark.Tests.Browser.FileOutcomeToastsTests` |
| `Lv6.Remark.Tests.Browser.FileRecyclerLayoutTests` |
| `Lv6.Remark.Tests.Browser.ImageSessionTests` |
| `Lv6.Remark.Tests.Browser.MiddleEllipsisTextTests` |
| `Lv6.Remark.Tests.Browser.NativeFileIconPixelTests` |
| `Lv6.Remark.Tests.Integration.InstanceBrokerTests` |
| `Lv6.Remark.Tests.Snapshots.SnapshotCaptureDeterminismTests` |

> 旧版像素快照基线（104 张 PNG）与仅做旧 PNG 像素比对的 `StyleSnapshotTests` 已移除；纯布局断言的 `DpiLayoutTests` 与 `SnapshotCaptureDeterminismTests`（Headless 捕获确定性、缩放步进与渲染稳定性）保留。

## 2. 自动化门禁

1. `bash build/check.sh --fast`：Release x64 构建、架构边界、格式、界面文案、TIFF 与快检测试、分片调度及发布预演，退出码须为 0。
2. `LV6_CHECK_RECOMMENDED=1 bash build/check.sh --fast`：额外运行 Recommended 诊断基线。
3. `bash build/check.sh`：全量测试与覆盖率门禁；需要模拟器/真机或真实发布产物时按仓库脚本说明执行。

## 3. 发布前人工桌面冒烟

在 Windows 10/11 x64 且已安装 .NET 10 x64 运行时的环境中，从干净构建/发布包验证：

1. 解压框架依赖版 ZIP 后直接运行 `lv6-remark.exe`，确认窗口标题与关于信息不含任何机构标识，许可证显示 GPL-3.0-only。
2. 打开或拖入 PNG/JPG/TIFF，确认截图显示正常，选框、箭头、文字、高亮、马赛克、放大镜、序号等标注工具可创建、选择、移动、缩放、撤销与重做。
3. 保存普通图片时确认原图字节不变并生成同名 `.ftif`；重新打开 `.ftif` 可继续编辑；再次保存只覆盖 `.ftif`。
4. 在浏览器批量转换中转换为 PNG/JPG/TIFF，确认输出为平面成图且“仅检查完整性”不写文件；检查同名策略与失败提示。
5. 检查设置保存位置与回退、日志写入、单实例转发、文件关联/打开方式与图标显示。
6. 使用 `cli/README.md` 的示例运行 `lv6-remark-cli` 与 `ftif2tif`，确认无网络请求且退出码符合预期。
7. 核对应用图标、格式图标与示例水印均为通用标注主题视觉，无 ShareX 商标或机构标识。
