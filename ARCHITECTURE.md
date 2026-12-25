# lv6-remark 架构说明

本文记录项目的架构不变量与现状事实。版本号以 `Directory.Build.props` 的 `<Version>` 为唯一来源（当前 `1.0.0`），目标框架 `net10.0`，平台 `x64`，NuGet 版本集中在 `Directory.Packages.props`。相关文档见 [README.md](README.md)、[DECISIONS.md](DECISIONS.md)、[SMOKE_TESTS.md](SMOKE_TESTS.md) 与 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 1. 工程依赖图

`lv6-remark` 是一个本地离线的截图标注桌面应用，包含桌面入口、共享编辑器库、FTIF/TIFF 编解码库及两个解决方案外的命令行入口：

- 桌面应用入口 `cli/lv6-remark-cli.cs → Lv6.Remark → Lv6.Remark.Tiff` 是 .NET 文件应用，负责批量标注与导出协议，借助 `Presentation/Services/BatchDocument` 复用导入、核心安装、合成、轨迹序列化、原子写入与回读。它只初始化 Avalonia.Headless + Skia，不建立窗口，也不运行桌面单实例、文件关联或设置逻辑。CLI 仅在发布时按 RID 编译并验包，不纳入五个解决方案工程的静态边界审计。
- 两个平台的标注 CLI 均为框架依赖发布，仅对 CLI 入口与 `Avalonia.Headless` 做局部 ILLink 裁剪；共享 `Lv6.Remark` 与 `Lv6.Remark.Tiff` 保留完整程序集，避免裁剪其中依赖反射与 JSON 的路径。发布包不携带 CLR、hostfxr、hostpolicy 等运行时文件，也不发布 `Avalonia.DesignerSupport.dll`。标注 CLI 包可在根目录包含 `Avalonia.Headless.dll`、`Avalonia.Skia.dll` 及 Skia/HarfBuzz 原生库；xUnit 适配器与其他测试资产禁止随包分发。
- 独立命令行入口 `cli/ftif2tif.cs → Lv6.Remark.Tiff` 是 .NET 文件应用，不引入桌面依赖。它只允许新建输出，不涉及编辑会话；通过同目录唯一临时文件写入、关闭回读比对与禁止覆盖的移动提交保护原件。
- CLI 和验包脚本不在解决方案审计范围内，由发布脚本按警告即错误编译，并对默认包执行端到端回归。

```text
Lv6.Remark.App ──► Lv6.Remark ──► Lv6.Remark.Tiff ──► BitMiracle.LibTiff.NET
```

| 工程 | 职责 | 允许依赖 |
|---|---|---|
| `src/Lv6.Remark.App` | 可执行入口 `lv6-remark`（`WinExe`）：`Program`、`App`、`InstanceBroker`、`DesktopWindows`、`DesktopSettings`，只做组合与窗口协调，不含业务逻辑 | `Lv6.Remark`、Avalonia.Desktop、Avalonia.Themes.Fluent、Avalonia.Fonts.Inter |
| `src/Lv6.Remark` | 编辑器主体：`Core`（批注模型、历史、持久化契约）、`Hosting`（选项、诊断、产品信息）、`Localization`、`Presentation`（视图、ViewModel、服务） | `Lv6.Remark.Tiff`、Avalonia 12 及主题/字体/取色器包、SkiaSharp、CommunityToolkit.Mvvm |
| `src/Lv6.Remark.Tiff` | FTIF/TIFF 读写库：`FtifReader`、`FtifWriter`、`TiffEncoder`、`FtifLimits` | 仅 `BitMiracle.LibTiff.NET` |
| `tests/Lv6.Remark.Tests` | 编辑器、保存、导航、配置、批量转换、N13 静态守卫与 Avalonia Headless 渲染测试 | `Lv6.Remark.App` |
| `tests/Lv6.Remark.Tiff.Tests` | 纯托管 TIFF 单测 | `Lv6.Remark.Tiff` |

- **`Lv6.Remark.Tiff` 是纯托管库，零 UI 依赖**：不引用 Avalonia，也不引用 `Lv6.Remark`；唯一 NuGet 依赖是 `BitMiracle.LibTiff.NET`。
- `Lv6.Remark.Tiff.csproj` 声明 `<InternalsVisibleTo Include="Lv6.Remark" />`：主库可以使用小库的 `internal` 成员。引用方向仍是 `Lv6.Remark → Lv6.Remark.Tiff`，小库不得反向引用主库。
- 不变量：引用方向只允许 `App → Lv6.Remark → Tiff → LibTiff`；测试工程的项目引用只指向各自的被测工程。新增工程、引用或包时必须保持该方向。
- 两个测试工程以 `PrivateAssets="all"` 私有引用 `coverlet.collector`，只供统一门禁 `bash build/check.sh` 全量模式采集覆盖率。它不进入任何 `src/` 工程，也不得随发布包分发：`build/package-release.py` 拒绝含 `coverlet`、`xunit`、`testhost`、`avalonia.headless`（标注 CLI 的运行时 DLL 除外）以及名称带 `.tests.` 的任何文件（测试程序集及其附属文件），`bash build/check.sh --verify-package` 负责核对。
- `Lv6.Remark` 内部的期望分层：`Presentation → Hosting → Core`。`Core` 不引用 `Hosting`、`Presentation` 和 Avalonia 控件；`Hosting` 不引用 `Presentation`。现有例外见 §5。
- 解决方案之外的静态门禁工具工程 `tools/Lv6.Remark.StaticAudit`（`netstandard2.0`，同一程序集既是编译期分析器 `Lv6AuditAnalyzer` 又是 MSBuild 任务）不进入 `lv6-remark.sln`，零项目引用，只引用 `Microsoft.CodeAnalysis.CSharp` 与 `Microsoft.Build.Framework`（版本同样集中在 `Directory.Packages.props`）。它独立于产品和测试工程，不是产品依赖，不进入任何 `src/`、`tests/` 工程，也不得随发布包分发：`bash build/check.sh --verify-package` 核对发布 ZIP 不含 `Microsoft.CodeAnalysis*`、`Lv6.Remark.StaticAudit*`、`Microsoft.Build*`。

关键类型定位（均为相对仓库根目录的路径）：

| 类型 | 位置 |
|---|---|
| `Program`、`App`、`InstanceBroker` | `src/Lv6.Remark.App/Program.cs`、`App.axaml.cs`、`InstanceBroker.cs` |
| `DesktopWindows`、`DesktopSettings` | `src/Lv6.Remark.App/DesktopWindows.cs`、`DesktopSettings.cs` |
| `FtifReader`、`FtifWriter`、`TiffEncoder`、`FtifLimits` | `src/Lv6.Remark.Tiff/FtifReader.cs`、`FtifWriter.cs`、`TiffEncoder.cs`、`FtifTypes.cs` |
| `EditorCore`、`ITraceSerializer` | `src/Lv6.Remark/Core/Editor/EditorCore.cs`、`src/Lv6.Remark/Core/Persistence/TraceSerializer.cs` |
| `MtifSerializer`、`MtifImportPlanner`、`AnnotationGeometryScaler` | `src/Lv6.Remark/Core/Persistence/MtifSerializer.cs`、`MtifImportPlanner.cs`、`src/Lv6.Remark/Core/Annotations/AnnotationGeometryScaler.cs` |
| `MtifExportService`、`MtifImportService`、`MtifDialogs` | `src/Lv6.Remark/Presentation/Services/MtifExportService.cs`、`MtifImportService.cs`、`src/Lv6.Remark/Presentation/Views/MtifDialogs.cs` |
| `ImageEditorOptions`、`EditorServices`、`EditorDiagnostics` | `src/Lv6.Remark/Hosting/ImageEditorOptions.cs`、`EditorServices.cs`、`Diagnostics/EditorDiagnostics.cs` |
| `BrowserWindow`、`EditorWindow`、`EditorView`、`BatchConversionDialog` | `src/Lv6.Remark/Presentation/Views/` |
| `ImageSessionService`、`ImageImportDispatcher`、`DocumentSwitchService` | `src/Lv6.Remark/Presentation/Services/` 同名文件 |
| `SaveService`、`SaveContracts`（`ISaveService`、`DocumentOperationGate`）、`SaveFileTransaction` | `src/Lv6.Remark/Presentation/Services/` 同名文件 |
| `FtifCodec`、`PixelBridge`、`BatchConversionService`、`CompositeExporter`（在 `BrowserExportService.cs`） | `src/Lv6.Remark/Presentation/Services/` |
| `SettingsStore`、`SettingsDirectory`、`AppSettings` | `src/Lv6.Remark/Presentation/Services/` 同名文件 |
| `FileEditorDiagnosticsSink` | `src/Lv6.Remark/Presentation/Services/Logging/FileEditorDiagnosticsSink.cs` |
| `FileRecycler`、`ToastService`、`FileOutcomeToasts` | `src/Lv6.Remark/Presentation/Services/` 同名文件 |

## 2. 四条核心业务链路

### 2.1 启动与单实例

1. `Program.Main` 校验参数（至多一个图片路径），用命名 `Mutex`（按应用、用户与会话隔离）判定是否首实例。
2. 首实例创建 `InstanceBroker`（命名管道服务端，`PipeOptions.CurrentUserOnly`）后启动 Avalonia；`App` 依次建立 `FileEditorDiagnosticsSink`、`SettingsStore` 与组合根 `DesktopWindows`。
3. 次实例把路径封装为 `InstanceRequest`，经 `InstanceBroker.TryForwardAsync` 转发给首实例后立即退出；转发超时则提示“已有实例暂未响应”，不得再开第二个编辑窗。
4. `DesktopWindows.RunAsync` 恢复浏览窗位置；带文件直接进入编辑窗，否则显示浏览窗并打开启动目录（上次目录 → 桌面 → 系统所在分区根）。
5. `ProcessCommandsAsync` 与 `ProcessInstanceRequestsAsync` 把界面命令和管道请求排入同一个导航队列，后台线程不直接操作窗口。

### 2.2 浏览与编辑

1. `BrowserWindow` 列出目录树与缩略图，缩略图由 `ThumbnailCache` 解码缓存（字节上限 128 MiB）。
2. `ImageSessionService` 保存当前目录、浏览选中与活动文档，是浏览窗与编辑窗共享的会话状态；`ImageImportDispatcher` 经 `FtifReader` 或解码器装入底图与轨迹。
3. `EditorWindow` 承载 `EditorView`；`EditorCore` 维护批注模型、命中测试与撤销栈，绘制与渲染使用 SkiaSharp。
4. 底图与标注的像素读写经 `FtifCodec`、`PixelBridge` 进入 `Lv6.Remark.Tiff`。

浏览文件传输沿用 App → Presentation 方向。桌面宿主通过内部 `ITransferHost` 提供共享会话。开图及保存目标登记由文档操作队列串行协调。`ImageSessionService.TransferGate` 只保护活动路径、待登记文档与一次文件动作的占位。传输服务在锁外解析别名、验证文件和操作磁盘，结束后释放占位并异步唤醒登记者。窗口拒绝剪切粘贴，只新增副本，同名时询问“保留两份／跳过／取消”并展示结果，桌面宿主负责进入编辑时保留传输、返回时刷新、退出前取消并等待清理。这条链路搬运已有文件，不生成工程或导出像素。

### 2.3 保存与切换

1. 切换或关闭前，`DocumentSwitchService` 向宿主（`IDocumentSwitchHost`）询问未保存修改并协调 `SaveService`。
2. `SaveService` 在 `DocumentOperationGate` 内串行执行保存、另存与导出，同一时刻只有一个写者。
3. `SaveFileTransaction` 负责目标预留、临时文件、回读校验与原子提交；任一步失败都保留原文件字节。
4. `FtifCodec` 调用 `Lv6.Remark.Tiff` 的 `FtifWriter` 写出成图与轨迹，写后回读校验。

### 2.4 批量转换

1. `BatchConversionDialog` 收集文件清单、输出格式/位置与同名策略，并在后台预检签名与容器版本。
2. `BatchConversionService` 逐文件转换或“仅检查完整性”，支持停止、跳过与逐文件结果报告。
3. `CompositeExporter` 把已保存的成图编码为 TIFF/PNG/JPG，同样先写临时文件、回读后原子提交。

## 3. 状态与原件所有权

- **底图只读**：打开的原图永不改写。标注保存在轨迹中；对非 FTIF 保存时弹出“升级为专有格式”，在原文件旁另写同名 `.ftif`（底图 + 轨迹 + 成图），原文件字节不变。原位覆盖只作用于 `.ftif` 自身；浏览器或批量转换导出只读取**已保存 `.ftif`** 的成图并输出平面图片，而编辑器对标准 TIFF／PNG／JPG 执行「另存为…」则写出**当前捕获的 `DocumentSnapshot.Composite`**（含未保存编辑），同样不改写原文件或轨迹。
- **设置回退路径**：程序旁 `config/` 可写时使用 `config/settings.json`，否则使用 `%LocalAppData%\lv6-remark\settings.json`（其他平台为 `LocalApplicationData` 下的 `lv6-remark/`）。损坏的配置先备份为 `settings.<时间>.bak`，再恢复默认值。
- **日志独立回退**：日志目录与设置目录分别选取，优先程序旁 `logs/`，否则 `%LocalAppData%\lv6-remark\logs\`。文件名 `lv6-remark-yyyymmdd.log`，逐行 JSON，保留 14 天、每天 32 MiB（末尾 1 MiB 留给错误）。属于同一次操作的记录共享一个 `operationId`，用于把这次操作的保存、切换、导出、删除记录串起来。
- **窗口状态**：记住浏览窗的位置、大小与最大化，恢复前校正到可见工作区。预览区布局和目录栏展开宽度随浏览显示选项保存。编辑窗不记忆窗口状态，每次全新。启动目录总是恢复上次目录，没有配置开关。
- **单实例**：同一用户会话只有一个进程，所有窗口属于该进程；真正退出时停止接收请求、取消加载、写配置后关闭窗口。

## 4. 不变量清单

1. 原图不被修改；`.ftif` 是唯一带轨迹的格式，其他格式一律是导出的平面图。
2. 桌面应用的所有工程保存与平面图导出落盘都必须经过 `SaveFileTransaction` 提交，界面不得绕过它直接写文件：编辑器内保存／另存为经 `SaveService → SaveFileTransaction`（`.ftif` 走 `FtifCodec → FtifWriter`，平面 TIFF/PNG/JPG 写出当前捕获的 `DocumentSnapshot.Composite`），浏览器与批量转换导出经 `CompositeExporter → SaveFileTransaction`（只读取已保存 `.ftif` 的成图，不走 `SaveService`，不写轨迹）。
3. 任何保存失败（占用、磁盘错误、并发修改、取消）都不损坏已有文件。
4. 设置与日志的回退互相独立；两处都不可写时应用仍可运行，只是在内存中生效并提示一次。
5. 所有用户可见文案经 `Localization/Strings.resx`，默认语言 zh-CN。
6. Headless 渲染测试使用程序化几何与样式断言，不依赖仓库内预置的旧截图快照基线；界面视觉验收由 `SMOKE_TESTS.md` 的人工步骤补充。

## 5. 已知的内部反向依赖例外

期望方向是 `Presentation → Hosting → Core`。以下是当前代码里违反该方向的例外，供第 4 阶段逐条评估消除；新代码不得扩大此清单。

例外表是架构边界门禁（§7）的准入依据，由 `tools/check_boundaries.py` 直接解析，格式受约束：每个文件对每个上层命名空间单独占一行；「位置」恰好一个反引号包裹的仓库相对路径，「反向引用」恰好一个反引号包裹的完整命名空间；「允许符号」逐项列出该文件允许的 `using` 与精确 Roslyn docid。新增的反向引用必须先逐符号写进这张表，`--write-baseline` 才接受（`--force` 也不例外）。

| # | 位置 | 反向引用 | 允许符号 | 现状 |
|---|---|---|---|---|
| 1 | `src/Lv6.Remark/Core/Abstractions/IAnnotationToolbarAdapter.cs` | `Avalonia.Controls` | `using`、`T:Avalonia.Controls.MenuItem` | 接口成员含 `ReadOnlyObservableCollection<MenuItem>` |
| 1 | `src/Lv6.Remark/Core/Abstractions/IAnnotationToolbarAdapter.cs` | `Avalonia.Media` | `using`、`T:Avalonia.Media.Color`、`T:Avalonia.Media.IBrush` | 接口成员含 `IBrush` 与 `Color` |
| 1 | `src/Lv6.Remark/Core/Abstractions/IAnnotationToolbarAdapter.cs` | `Lv6.Remark.Presentation.ViewModels` | `using`、`T:Lv6.Remark.Presentation.ViewModels.AnnotationToolItem` | 工具栏适配器直接使用 ViewModel 层的工具项类型 |
| 3 | `src/Lv6.Remark/Hosting/Diagnostics/EditorDiagnostics.cs` | `Lv6.Remark.Presentation.Services` | `using`、`E:Lv6.Remark.Presentation.Services.ImageSessionService.Changed`、`P:Lv6.Remark.Presentation.Services.EditorSession.Id`、`P:Lv6.Remark.Presentation.Services.EditorSession.Path`、`P:Lv6.Remark.Presentation.Services.EditorSession.Revision`、`P:Lv6.Remark.Presentation.Services.ImageSessionService.Active`、`T:Lv6.Remark.Presentation.Services.EditorSession`、`T:Lv6.Remark.Presentation.Services.ImageSessionService` | `ObserveEditorActions(EditorView, MainViewModel, ImageSessionService)` 直接依赖视图与 ViewModel |
| 3 | `src/Lv6.Remark/Hosting/Diagnostics/EditorDiagnostics.cs` | `Lv6.Remark.Presentation.ViewModels` | `using`、`P:Lv6.Remark.Presentation.ViewModels.MainViewModel.ActiveTool`、`P:Lv6.Remark.Presentation.ViewModels.MainViewModel.ActiveToolName`、`P:Lv6.Remark.Presentation.ViewModels.MainViewModel.SelectedAnnotation`、`P:Lv6.Remark.Presentation.ViewModels.MainViewModel.SelectedAnnotationCount`、`T:Lv6.Remark.Presentation.ViewModels.MainViewModel` | 同上 |
| 3 | `src/Lv6.Remark/Hosting/Diagnostics/EditorDiagnostics.cs` | `Lv6.Remark.Presentation.Views` | `using`、`E:Lv6.Remark.Presentation.Views.EditorView.DocumentRevisionChanged`、`P:Lv6.Remark.Presentation.Views.EditorView.EditorCore`、`T:Lv6.Remark.Presentation.Views.EditorView` | 同上 |
| 4 | `src/Lv6.Remark/Hosting/ImageEditorOptions.cs` | `Lv6.Remark.Presentation.Services` | `T:Lv6.Remark.Presentation.Services.ExportFormat`、`F:Lv6.Remark.Presentation.Services.ExportFormat.Tiff`、`T:Lv6.Remark.Presentation.Services.ExportSettings`、`F:Lv6.Remark.Presentation.Services.ExportSettings.DefaultJpegQuality` | 使用 `ExportSettings.DefaultJpegQuality` 与 `ExportFormat`，以相对限定名写出 |
| 4 | `src/Lv6.Remark/Hosting/ImageEditorOptions.cs` | `Lv6.Remark.Presentation.Theming` | `using`、`F:Lv6.Remark.Presentation.Theming.ThemeTokens.DefaultAccentHex`、`T:Lv6.Remark.Presentation.Theming.ThemeTokens` | 使用 `ThemeTokens.DefaultAccentHex` |
| 5 | `src/Lv6.Remark/Hosting/AvaloniaApp.cs` | `Lv6.Remark.Presentation.Theming` | `using`、`M:Lv6.Remark.Presentation.Theming.MotionSettings.Initialize(Avalonia.Application)`、`T:Lv6.Remark.Presentation.Theming.MotionSettings` | `Initialize` 中加载 `Presentation/Theming/Lv6RemarkTheme.axaml`、`Icons.axaml` 并调用 `MotionSettings.Initialize(this)` |

**跨目录 partial 类型**（部件分别位于 Core/Annotations/Shapes/ 与 Presentation/Rendering/AnnotationVisuals/：模型在 Core、渲染在 Presentation）：`T:Lv6.Remark.Core.Annotations.ArrowAnnotation`、`T:Lv6.Remark.Core.Annotations.BaseEffectAnnotation`、`T:Lv6.Remark.Core.Annotations.BlurAnnotation`、`T:Lv6.Remark.Core.Annotations.EllipseAnnotation`、`T:Lv6.Remark.Core.Annotations.FreehandAnnotation`、`T:Lv6.Remark.Core.Annotations.HighlightAnnotation`、`T:Lv6.Remark.Core.Annotations.LineAnnotation`、`T:Lv6.Remark.Core.Annotations.MagnifyAnnotation`、`T:Lv6.Remark.Core.Annotations.NumberAnnotation`、`T:Lv6.Remark.Core.Annotations.PixelateAnnotation`、`T:Lv6.Remark.Core.Annotations.RectangleAnnotation`、`T:Lv6.Remark.Core.Annotations.SpeechBalloonAnnotation`、`T:Lv6.Remark.Core.Annotations.TextAnnotation`。新增跨目录 partial 必须按**含命名空间与泛型元数的完整 docid** 在本段登记；只写裸类型名不算登记，泛型元数不同的同名类型（例如带一个类型参数的 ArrowAnnotation）也按新类型另行登记。

**未分层文件**（直接位于 `src/Lv6.Remark/` 下的 `Helpers/`、`Localization/`、`Properties/`，共 3 个，清单冻结在 `tools/check_boundaries.py`）：`Helpers/SkiaCompat.cs`、`Localization/Strings.Designer.cs`、`Properties/AssemblyInfo.cs`。它们不得引用 `Hosting`、`Presentation` 与 Avalonia，也不得新增同类文件。

测试工程通过运行时反射/元数据扫描守护浏览器预览缩略图与编辑会话的访问边界：白名单额度只归具名成员，ViewModel 的会话禁止引用同时检查特性元数据，窗口外部禁止引用实际的 `BrowserWindow.ThumbnailRows`。两处私有方法抽取留在 Presentation 层，测试工程从实际构建产物读取 BCL 元数据，§1 的产品依赖方向和本节例外表均适用。

## 6. 更新触发规则

出现以下任一情况时必须同步修改本文：

- 工程、项目引用或 NuGet 依赖发生变化（§1）。
- 公开契约发生变化：`ISaveService`、`IDocumentSwitchService`、`IFtifCodec`、`IEditorDiagnosticsSink`、`IAnnotationToolbarAdapter` 等接口的职责或调用方向。
- §5 的例外清单增加、消除或位置变更；跨目录 partial 与未分层文件清单变化。
- 仓内 `.targets` 文件清单、工程清单、静态门禁钩子或工具工程的引用发生变化（§7）。
- 设置/日志路径、`operationId` 语义、原件所有权或窗口状态记忆规则发生变化。

## 7. 架构边界门禁与已知局限

`tools/check_boundaries.py` 是 §1 与 §5 的执行者，在统一门禁 `bash build/check.sh` 的 Release x64 构建与静态检查阶段运行。它以**真实构建的输入**为准，不做重放构建：

- **钩子**：`tools/Lv6.Remark.StaticAudit/Audit.targets` 经全局属性 `CustomAfterDirectoryBuildTargets` 挂进每个工程。只有同时给出非空 `Lv6AuditNonce`（本轮随机令牌）与 `Lv6AuditDir` 时才生效；日常手工 `dotnet build` 不带这两个属性，行为与没有钩子时完全一致。
- **编译期分析器**：同一工具工程里的 `Lv6AuditAnalyzer` 在五个解决方案工程的真实编译中提取事实，各写一份 SARIF v2.1。编译结束时输出心跳诊断 `LV6A000`，回显令牌与编译选项。工具工程和五个解决方案工程各由 MSBuild 任务写出一份构建回执（`Compile`、引用、`<Csc>` 真实命令行、分析器与编辑器配置等）。
- **事实来源**：工程、包、框架及程序集引用、MSBuild 的 `Using`、`InternalsVisibleTo` 项、`DefineConstants` 和 Csc 参数取自构建回执。源码的 `#define`、程序集属性 `InternalsVisibleTo`、跨层符号与源码抑制取自编译期分析器。查询子句与 foreach 用语义模型读取实际方法和属性，集合表达式从 `ICollectionExpressionOperation.ConstructMethod` 提取构造器。
- **证据完整性**：构建元信息 `lv6-remark.audit-build/3` 登记启动语境和回执摘要。每份回执按原顺序封存 CoreCompile 收到的每条 `/analyzerconfig:` 实参、宿主路径与文件 SHA-256，包括工具工程；五份回执还封存整份 SARIF 的摘要，构建元信息封存全部六份回执的摘要。复核在同一份文件字节上复算摘要和解析内容，交叉核对 Compile 源文件、每棵树的 file 事实以及心跳的树数、文件数、事实数。旧回执、缺字段、无效摘要、错误令牌、原输入缺失或字节不符退出 2；删减语义事实、替换符号、改写已封存的整份 SARIF 或结构完整的回执退出 1。
- **配置来源**：SDK 沿 Compile 的目录链发现 EditorConfig，Csc 返回后，`TargetsTriggeredByCompilation` 首项就地记录 `EditorConfigFiles` 和 `GlobalAnalyzerConfigFiles` 的 ItemSpec、路径和定义方，只为消费项读取摘要。按令牌、工程和 TFM 暂存，`ManifestTask` 在编译后合入唯一回执，移除暂存。晚于挂载的追加会被记录，编译后清理不会撤销绑定。逐工程按实参顺序、重数与最终项交叉核对，SDK 转交的项回查 `GlobalAnalyzerConfigFiles` 定义方。仓内非输出目录的实际输入可使用任意后缀。仓内常规配置另作预防性 LV6 检查，候选项的存在与生效工程分别取证。仓外 SDK 配置只准当前 SDK 的 NetAnalyzers 与 C# CodeStyle 的 `build/config` 资产及对应声明 targets。NuGet 配置和定义它的导入须同时命中当前 TFM 还原闭包中同一包的精确文件清单。来源核对包含符号链接的实际目的地。
- **生成配置与离线复核**：SDK 配置须命中该工程、TFM 的默认中间路径和 `Microsoft.Managed.Core.targets`，内容限生成模板的全局头、分段及 `build_property.*`／`build_metadata.*`。审计配置须命中回执所记 SARIF 原目录、工程名、TFM、`Audit.targets`、固定键和值及本轮令牌。启动方指定严格 Release 或 Debug，五工程 x64、工具 AnyCPU。Recommended 限独立 ArtifactsPath 的 Release，五工程采用全局 Default 且须实际选中 Recommended 和 CodeStyle，工具仍为 Error。逐工程核中间路径、平台、还原资产与单 TFM 布局。严格边界入口拒收 Recommended 归档。发布后从当前 `audit/` 取该工程同名审计配置与 SARIF。其余配置、Compile 文件、NuGet 资产和工具依赖从原构建环境核对。缺必要审计生成实参退出 2，来源或模板违规退出 1。
- **硬规则**：§1 的引用方向、产品与工具依赖、全局 using、友元、工程与 targets 清单、分析器与配置来源均受核验。六工程禁止规则集、响应文件、关闭分析器及显式 LV6 覆写，要求实际 `/noconfig`，严格语境要求全局警告即错误。特性按编译器绑定的 checkId 判定。违反硬规则的检查及全部写入均退出 1。
- **基线准入**：基线登记工程与工具引用图、§5 逐符号例外、跨目录 partial、未分层文件与源码抑制。抑制按工程、文件、种类、规则、参数和生效范围计数，partial 成员与访问器区分声明部件和实现部件，展示行号可以刷新。受管配置按仓内词法路径、SDK 相对身份或包 ID／版本／包内路径登记，包括生效工程、root、全局身份与有效整数优先级、分段与选项顺序。保留重复项、普通与同级全局实参的顺序、其他分析器键的原值以及陌生载体的字节摘要。确切生成物登记角色和存在性。由本轮 SDK 的 CSharpCommandLineParser 展开每个配置参数并计算告警级别、nullable、全局处置和逐 ID 最终处置。原命令和定义方单独封存。保留选中的 SDK 分析器、配置资产及有效次序。未知语法保留原值和字节摘要，详见 [DECISIONS.md](DECISIONS.md)。
- **写入与迁移**：配置策略变化及新增源码抑制须经 `--write-baseline --force --note "Dxxx: 原因"`，决策须在 `DECISIONS.md` 登记且原因非空。基线迁移须使用对应决策原因显式执行；损坏或缺失时从 HEAD 的登记恢复。未显式迁移退出 2，完整证据下的漂移与准入拒绝退出 1，拒绝保留原基线字节。

浏览器预览快检类内的静态守卫用 `System.Reflection.Metadata` 扫描测试实际加载的 `Lv6.Remark.dll` 与 `lv6-remark.dll`（`Lv6.Remark.App` 的产物名）。按完整程序集身份、全限定类型、结构化 CLI 成员签名及目标符号核对精确次数。状态机特性按实际类型定义关联具名方法，支持显式接口实现和异步迭代器。匿名函数与局部函数额度为零。ViewModel 检查特性构造器、泛型实参及位置和命名参数中的类型值。两类特性类型名共用 512 节点的解析预算，闭合泛型内的枚举参数按其底层类型读取。归档变异矩阵使用 TRX 中独立输出的结构化键，按签名中每个具名类型的程序集身份区分同名重载。Avalonia 生成的八个既有填充方法仅登记各两次 `ItemsSourceProperty` 读取，六个具名 setter 写点分别结算。

诊断基线门禁使用独立的 Recommended 编译、随机令牌和 `artifacts/recommended/` 输出根。审计工具和五个工程在该根下单独还原、构建。五份 SARIF 各解析一次，核对同轮回执、心跳、配置、抑制、文件摘要和原始诊断，再把命中位置交给 Roslyn 纯语法任务。行映射与 partial 声明部件取自同轮编译。直接坐标与所有行映射的候选按物理文件和偏移去重，无法唯一定位时以证据错误退出 2。指纹按物理文件、声明、域内调用站位与语法记号计数。生成器虚拟树在独立输出根具现，正常诊断与 SARIF 标记的抑制均按物理源码、生成状态与重复次数核对。定位在 AdditionalFiles 的结果按 UTF-16 文本区段及其同文序号登记，工程级诊断按工程和消息登记。离线复核读取已封存的指纹索引并核对摘要。统一门禁的测试与发布使用先前通过严格编译的 Release 产物。全量执行诊断阶段，快检默认跳过；`LV6_CHECK_RECOMMENDED=1` 可显式为快检增加该阶段。基线迁移须显式强制；恢复损坏文件时仍核对 HEAD 的已登记状态。

### 已知局限

- **B1 门禁与手工构建分叉**：保证范围为统一门禁的这次真实编译。仓内 targets 冻结为工具目录的 `Audit.targets` 和 `Directory.Build.targets`，csproj 冻结为 §1 的五个解决方案工程及工具工程。回调被覆盖、SDK 编译器构建身份无法核实或语境不符时退出 2。SDK 升级须重跑编译时点与解析探针。上级 MSBuild／NuGet 环境、SDK 选择、编译期间文件与证据的保全由维护者负责。来自这些环境的实际配置仍逐项核验。
- **B2 动态反射**：静态核对编译期符号和精确的受看类型名常量。字符串数据流、`Assembly.LoadFrom` 和 XAML 运行时引用由运行时验证覆盖。
- **B3 别名换位**：跨类型别名识别带 Obsolete 的构造重载超出本门禁范围。
- **B4 SDK 与包环境**：SDK 版本变化单独提示。受管配置、告警策略与架构事实按真实变化比较。SDK／包二进制内的规则实现及其诊断结果由离线复核和人工检查。
- **B5 响应文件**：仓内 `.rsp` 扫描忽略后缀大小写，跳过 `.git`、`.vs`、`bin`、`obj`、`artifacts`。六工程硬禁 `CompilerResponseFile` 和 Csc `@` 参数，并核对 `/noconfig`。外部 MSBuild 启动环境见 B1。
- **B6 分析器与生成器私有输入**：核验来源、实际配置、生成角色与静态事实。分析器程序集按实际路径核对本轮工具、当前 SDK 与引用包的分析器目录或还原闭包中的精确分析器资产。完整 Analyzer 集合、AdditionalFiles 内容、生成器对属性的私有处理及虚拟树全部诊断由离线复核和人工审查。
- **B7 第三方私有 API**：架构边界检查（`tools/check_boundaries.py`）只在字符串精确等于受看上层类型全名时对反射字符串报 HARD，按接口实现扫描类型不在它的核对范围内，所以这一处依赖只靠本条登记和运行时回归把关。Avalonia 12.1.0 把 `IInputManager` 的实现类及其取值途径标为 `[PrivateApi]`，在仓库当前的引用程序集和零警告构建约束下编译期不可见。`src/Lv6.Remark/Presentation/Controls/PreviewGridSplitter.cs` 的 `RawTouchCancelBridge` 在运行时按 `IInputManager` 的唯一实现类型定位并订阅 `PreProcess`，用于区分明确 `TouchCancel` 与普通丢捕获。这是产品代码（`src/`）里唯一一处对 Avalonia 私有成员的运行时反射；测试工程另有同类反射（`WindowBase.HandleDeactivated`、`TopLevel.InputRoot`、`ITopLevelImpl.Input`），只用于投递输入和模拟失活。运行时守护是 `PreviewHeightInputTests` 的 Headless 理论测试 `RawTouchCancelRollsBackInsteadOfCommittingViaCaptureLoss`（三组数据用例）和 `RawTouchCancelSubscriptionScopedStrictlyToActiveTouchGesture`。升级 Avalonia 后必须先跑这两条测试，新增同类依赖先在本条登记。
