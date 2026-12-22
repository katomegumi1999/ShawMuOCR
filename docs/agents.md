# AI 协同开发与代码维护指南 (AI Agents Guide)

> 📌 **致未来的 AI Coding Assistant (如 Claude, Gemini, GPT 等)**：
> 欢迎接手 **小沐 OCR (ShawMuOCR)** 的代码开发与重构任务！在开始编写或修改任何代码前，请务必完整阅读本指南，它记录了本项目经过反复验证的架构边界、核心技术机制与“踩坑避雷”法则，能帮助你在 0 破坏原有功能的前提下快速推进需求。

---

## 1. 核心技术栈与开发环境

- **运行环境**：.NET 11.0-windows (x64)
- **UI 框架**：Avalonia UI 12.1.3 (FluentTheme, 纯托管跨平台 XAML)
- **MVVM 库**：CommunityToolkit.Mvvm 8.4.2 (基于 Source Generators 的 `[ObservableProperty]`, `[RelayCommand]`)
- **图形与排版**：SkiaSharp (高性能 2D 绘图与位图操作), PdfPig (纯托管多页 PDF 解析)
- **OCR 推理底座**：`Sdcb.SimdPaddleOCR 2.2.0` (支持 x64 AVX2/SIMD 纯 C# 神经网络计算与 Vulkan GPU 着色器加速推理)
- **剪贴板同步底座 (MuClip)**：C# P/Invoke + 纯 Rust 高性能多线程引擎 (`Libs/x64/muclip_core.dll`)
- **屏幕录制底座 (MuRecorder)**：C# P/Invoke + Rust 引擎（DXGI 桌面复制 / OpenH264 / MP4 封装 / WASAPI 音频，`Libs/x64/murecorder_core.dll`），Rust 工程独立在 `C:\Rust\MuRecorder`
- **构建目标**：支持 Native AOT 提前编译，零未裁剪运行时依赖，毫秒级冷启动。

---

## 2. 关键目录结构与文件职责

```
ShawMuOCR/
├── ShawMuOCR.csproj                 # 主发布工程：配置 NativeAOT、应用清单、静态资源与发布排除规则
├── App.axaml / App.axaml.cs         # 应用生命周期、系统托盘、全局单例协调 (OcrCoordinator, IdleSleepService)
├── Program.cs                       # 启动入口、Win32 控制台与未捕获异常过滤器、Avalonia 初始化
├── OCR/                             # 主程序专属 OCR 工厂与适配层
│   ├── OcrEngineFactory.cs          # 根据 AppSettings（CPU/GPU、设备ID、模型名称）安全实例化引擎
│   └── OcrModelProvider.cs          # 动态扫描同级 models/ 目录下的可用模型（small, tiny, medium, 外部目录）
├── ViewModels/                      # 主应用各个页面 ViewModel (Main, Settings, Translate, BatchOcr, HttpApi)
├── Views/                           # 主窗口与各个功能页 View (XAML / C#)
├── Models/                          # 默认 OCR 运行模型目录（包含 PP-OCRv6_small/tiny/medium, cls, dict）
├── Libs/x64/muclip_core.dll         # 【唯一权威】原生 64 位 Rust 动态链接库，禁止在根目录冗余复制
├── Libs/x64/murecorder_core.dll     # 【唯一权威】录屏引擎原生库（由 C:\Rust\MuRecorder 构建产出）
├── src/
│   ├── ShawMuOCR.Core/              # 核心业务接口与模型（IOcrEngine, ITranslationService, AppSettings 等）
│   ├── ShawMuOCR.Windows/           # Win32 原生集成（RegisterHotKey 消息循环泵, GDI+ DPI 自适应截图）
│   ├── MuRecorder/                  # 录屏子系统（Interop / Services / ViewModels / Views，原生活全在 Rust 侧）
│   └── MuClip/                      # 局域网跨设备剪贴板同步子系统（纯 C# MVVM + Rust FFI）
└── tests/ShawMuOCR.Tests/           # 单元测试工程（包含 351 项自动化测试，其中 36 项标记 Category=Slow）
```

---

## 3. 必须坚守的设计铁律与避坑指南 (Critical Invariants)

### 3.1 模型发布规则：增量同步 Models 文件夹 (PreserveNewest)
- 在 `ShawMuOCR.csproj` 中，`Models\**` 必须保持：
  ```xml
  <None Update="Models\**">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    <CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>
  </None>
  ```
- **原因**：`PreserveNewest` 会在发布时自动比对文件时间戳与大小，如果发布目录里已经有相同的模型文件，MSBuild 会直接跳过复制（0 额外开销）；而如果设为 `Never`，发布时的目录同步清理逻辑会把目标发布目录里原本存在的 `models/` 文件夹直接删除。因此统一使用 `PreserveNewest`，既避免重复复制耗时，又防止发布目录中的模型被清空。

### 3.2 模型加载与 ComboBox 绑定的 Null 崩溃陷阱
- **Avalonia 机制陷阱**：在 Avalonia MVVM 中，当 `ComboBox.ItemsSource` 绑定的集合执行 `.Clear()` 时，Avalonia 会强制将 `SelectedItem` 触发置为 `null`！
- **严重后果**：若 View 绑定了双向属性 `SelectedModel`，置 `null` 会立即触发 `SettingsViewModel.OnSelectedModelChanged` 并写入 `AppSettings.Model = null`，导致随后触发的 AutoSave 保存了 `null`，使得底层 `OcrEngineFactory.Create` 在解析模型名称时抛出 `NullReferenceException` 闪退。
- **强制解法**：
  1. `OcrEngineFactory.cs` 内部任何时候访问 `settings.Model`，必须使用保底逻辑：
     ```csharp
     string modelName = string.IsNullOrWhiteSpace(settings?.Model) ? "PP-OCRv6_small" : settings.Model.Trim();
     ```
  2. `SettingsViewModel.cs` 在更新 `AvailableModels` 时，**严禁直接调用 `.Clear()`**，必须使用集合增量差量比对更新（保持已有选项不变，仅添加/删除变动项）。
  3. 在 `SelectedModel` setter 中添加防护：
     ```csharp
     if (string.IsNullOrWhiteSpace(value)) return;
     ```

### 3.3 Avalonia XAML 布局中的 Grid 默认列覆盖陷阱
- 在 Avalonia XAML 中，`<Grid ColumnDefinitions="*,Auto">` 下的子控件如果**遗漏了** `Grid.Column="1"`，默认都会绘制在 `Column 0`！
- 这会导致左侧文本（如“硬件与推理加速”）与右侧徽标（如状态 Border）在同一坐标完全重叠。
- **强制规范**：在包含 `ColumnDefinitions` 或 `RowDefinitions` 的 Grid 中，每个直接子控件必须显式指明 `Grid.Column` 与 `Grid.Row`。

### 3.4 GPU 推理与着色器拓扑规整化
- 小沐 OCR 支持 CPU SIMD 与 GPU (Vulkan Compute) 双轨引擎：
  - GPU 推理依赖基于着色器的融合注意力与卷积优化；
  - ONNX 模型的卷积中间通道数必须为 4 的倍数（$C \pmod 4 = 0$），且转置（Transpose）算子不能有多余的 5 维动态冗余拓扑，否则 GPU 着色器构建失败将发生静默回退（Silent CPU Fallback）；
  - 原生直连 `vulkan-1.dll` (`vkEnumeratePhysicalDevices`) 枚举所有物理显卡并识别 **[独显]** / **[核显]** 类型；
  - **GPU 选择器显隐规则与反射调用保护铁律**：
    1. **显隐规则**：`SettingsViewModel.ShowGpuDeviceSelector` 在纯 `CPU` 模式下必须隐藏（`false`）；在 `GPU` 模式下当检测到物理显卡时显示（`true`）；在 `Auto` 模式下仅当 `PaddleOcrV6Engine.ProbeBackendInfo().AutoSelectsGpu == true` 时显示。
    2. **反射与 Vulkan 设备生命周期保护**：`PaddleOcrV6Engine.SetSelectedGpuIndex` 必须提前校验 `deviceIndex` 合法性（越界或不在已枚举物理设备列表中直接安全 `return`），内层反射调用 `VkDevice.Create` 与后端构造必须包裹 `try-catch` 兜底；切换显卡时新建后端实例并接管 `VkBackend.s_default` 与 `OcrSessionFactory` 的 Lazy 缓存，旧 `VkDevice` 严禁直接 `Dispose`（否则旧 `PaddleOcrAll` 仍持有 `VkBuffer`/`VkPipeline` 时会触发 `0xC0000005` 原生闪退）；`SettingsViewModel.OnSelectedGpuIndexChanged` 同样必须包裹 `try-catch` 并通过 `StatusMessage` 反馈异常。
    3. **版本迁移坑**：`Sdcb.SimdPaddleOCR 2.2.0` 将 Vulkan 内部类型从 `Sdcb.SimdPaddleOCR.Backends.Vulkan.GpuBackend/VkDevice` 迁移到 `Sdcb.SimdOnnx.Backends.Vulkan.VkBackend/VkDevice`；升级依赖时若不同步反射类型名，会出现“检测不到 GPU、Auto 静默回落 CPU”的假故障。库内 2.2.0 的 Auto 判定为 `CoopMat16 || SubgroupMin>=64`，本项目产品策略仍为 `SubgroupMin>=32`：`ProbeBackendInfo` 按 ≥32 报告可用性，`PaddleOcrV6Engine` 构造时对 Auto 且探测可用的情况显式传入 `OcrBackend.Vulkan`，以覆盖 Wave32（RDNA1/2、NVIDIA 老卡）设备。
  - 位图直通必须保持“零拷贝直通”（Zero-Copy Pixel Direct Pass），截图像素直接写入引擎，严禁二次缓冲复制。

### 3.5 Native AOT 裁剪安全性
- 全局使用 Native AOT 编译，禁止无约束的反射调用。
- 数据持久化一律使用强类型序列化（如 `System.Text.Json` 代码生成器，或 `BinarySpanReader` 二进制紧凑读写器）。
- 原生 Native 互操作严禁使用过时的 `[DllImport]`，一律使用 .NET 7+ 编译期源代码生成属性 `[LibraryImport]`。

### 3.6 MuClip 局域网协议规范
- `Libs/x64/muclip_core.dll` 是唯一的原生 DLL 存放地，严禁在项目根目录复制冗余文件。
- **配对协议**：最新 Rust 核心使用安全的单流 Diffie-Hellman + PIN 协商机制：
  - 发起端调用 `_sync.RequestPair(addr, pin, timeout)`；
  - 响应端接收 `IncomingPairRequestReceived` 事件，并通过 `_sync.RespondPair(reqId, pin, accept)` 确认；
  - 旧版的 `SyncSendPairRequest` 在底层原生库中已作为 stub 返回 -1，**不要在业务逻辑中依赖它**。
- **双向解除配对**：只有在两端已建立网络心跳或活跃对端连接的前提下，调用 `RemovePairedDevice` 才会向对端发送 `UnpairNoticePayload` 并触发 `RemotePeerUnpaired`。

### 3.7 单文件代码规模红线与高内聚服务/UI组件化规范
为避免单个源文件代码膨胀（例如原先单文件接近 2000 行导致阅读困难、维护性降低与并发编辑冲突），项目全面推行高内聚模块化拆分规范：
1. **单文件规模红线**：
   - 业务逻辑文件（`.cs`）与 XAML 页面文件（`.axaml`）建议控制在 800 行以内，严禁无节制堆砌代码超过 1200 行。
2. **大型服务领域分部类与契约下沉**：
   - 对于职责丰富的大型核心服务（如 `MuClipService`），必须抽离细粒度接口契约（如 `IClipboardHistoryService`、`IClipboardPhraseService`、`IClipboardSyncService`、`IClipboardFileTransferService`），主服务接口（如 `IMuClipService`）继承所有子接口作为门面（Facade），确保对既有外部依赖注入调用 100% 零破坏兼容；
   - 实现端采用 `partial class` 按业务领域物理拆分文件（例如 `MuClipService.cs`、`MuClipService.History.cs`、`MuClipService.Phrases.cs`、`MuClipService.Sync.cs`、`MuClipService.FileTransfer.cs`），共享原生引擎句柄与同步锁，消除各子功能间循环引用与多锁死锁隐患。
3. **庞大 UI 视图的组件化抽离**：
   - 包含多子 Tab、复杂二级配置或浮动面板的 View（如 `ClipboardView.axaml`），必须将独立的二级面板提取为独立的 `UserControl` 组件（置于 `Views/Components/` 目录，如 `ClipboardLanSyncPanel.axaml`、`ClipboardFileTransferPanel.axaml`）；
   - 主视图直接通过 xmlns 命名空间引入并嵌入子组件标签，极大精简主视图树层级，提升 XAML 渲染性能与可视化维护体验。

### 3.8 剪贴板纯中间层（Core）与主工程统一 UI/主题规范
为了解决过去剪贴板独立分发导致的 UI 割裂、资源重复与循环引用问题，工程采用了**整洁分层架构（Clean Architecture）**：
1. **MuClip 职责下沉为纯核心中间层**：
   - `src/MuClip` 项目定位为纯 Class Library（`MuClip.Core`），仅承载 Rust `muclip_core.dll` 的原生互操作（P/Invoke）、数据模型契约、分部业务服务（History / Sync / FileTransfer）和无重型 UI 的 ViewModels；
   - 移除 MuClip 中所有具体的 Window 窗体和视图实现，彻底解除 Avalonia UI 框架对核心逻辑的侵入。
2. **UI 视图收归主工程与主题大一统**：
   - 所有剪贴板视图统一归纳在主工程 `Views/Clipboard/`（包含 `ClipboardView`、`ClipboardQuickPanelWindow`、`PairRequestDialog` 等）；
   - `ClipboardQuickPanelWindow` 直接复用主软件的 `ThemeService` 和 `AppSettings.ThemeFloatingWindowBackgroundColorHex`，与 `TranslateFloatingWindow` 同步换肤，完全消除了两套调色盘和各画各的割裂；
3. **单程序自适应独立剪贴板模式**：
   - 主程序 `Program.cs` 原生支持 `--clip` 或 `--muclip` 启动参数（或者 exe 改名为 `MuClip.exe`）；
   - 命中时直接启动轻量剪贴板独立模式（仅驻留托盘 + 响应快捷键，不加载庞大的 PaddleOCR 模型，零多余内存开销），无需维护双重打包流水线。

### 3.9 安全边界铁律（HTTP API / 凭据落盘 / 配置持久化）
内置 HTTP 服务与本地凭据是外部可触达面，以下规则为**不可回退的硬约束**，改动相关代码前必须逐条对照：

1. **禁止任何"由服务端按路径读取文件"的入参**。
   - `?path=` 与 JSON 体 `imagePath` 已在 2026-10 移除，保留分支仅为返回明确的 400 提示；新增接口同样禁止接受文件路径、URL 或目录参数。
   - 原因：这类入参会把接口变成未授权的任意文件读取入口，且浏览器页面可借 CORS 直接消费返回值。

2. **CORS 仅放行本机来源**（`localhost` / `127.0.0.1` / `[::1]`），**禁止 `Access-Control-Allow-Origin: *`**。
   - 非本机 `Origin` 一律 403 且不下发任何 CORS 响应头（防 DNS 重绑定与任意网页跨域调用）。
   - 无 `Origin` 的直连客户端（curl / HttpClient）不受限制。

3. **局域网暴露默认必须令牌鉴权，失败即关闭（Fail-Closed）**。
   - `HttpOcrServer.StartAsync` 在 `allowRemote = true` 且令牌为空时直接抛异常，不允许"默认无鉴权的局域网暴露"。
   - `HttpApiViewModel` 在用户勾选局域网访问时自动生成 48 位十六进制令牌并持久化到 `AppSettings.HttpApiAccessToken`。
   - 令牌非空即全局强制 `Authorization: Bearer <token>`，比较使用 `CryptographicOperations.FixedTimeEquals`。
   - **唯一例外**：用户显式勾选"允许局域网无令牌访问"（`HttpApiAllowAnonymousRemote = true` + `StartAsync(..., allowAnonymousRemote: true)`）时，允许空令牌开放局域网。该选项默认 `false`，仅在设置页可见于局域网开关打开后，且开启时令牌必须清空（两者互斥）。这是给"临时分享给同网段同事"留的口子，**不得改为默认行为**。
   - 无令牌模式只放开鉴权，**不得**因此放宽第 1、2 条（路径参数与 CORS 限制照旧生效，见 `StartAsync_RemoteAnonymous_WorksWhenExplicitlyAllowed`）。

4. **请求体必须有硬上限，并发必须有非阻塞准入**。
   - 单请求体上限 `MaxRequestBodyBytes = 20MB`：先看 `ContentLength64`，读取过程中再累计校验，超出抛 `PayloadTooLargeException` → 413。
   - 准入闸门 `SemaphoreSlim` 配额 = `max(2, MaxCores × 2)`，使用 `Wait(0)` 非阻塞获取，取不到直接 429；**严禁**把请求排进无界队列。
   - 位图解码必须放在 `scheduler.ExecuteAsync(...)` **内部**，保证排队等待期间不持有解码后的位图内存。

5. **所有云厂商凭据必须加密落盘**。
   - 当前加密字段清单：`BaiduAppId`、`BaiduSecretKey`、`BaiduApiKey`、`GoogleApiKey`、`OpenAiApiKey`、`VolcengineAccessKey`、`VolcengineSecretKey`、`AliyunAccessKeyId`、`AliyunAccessKeySecret`、`HttpApiAccessToken`，以及 **AI 节点池里每个 `AiApiProfile.ApiKey`**。
   - 节点池密钥的密文索引是 `AiProfile:{节点Id}:ApiKey`（见 `JsonSettingsService.ProfileKeyField`），**必须按节点 `Id` 索引，绝不能按列表下标**：用下标时删除首条会让全部密文错位，表现为「B 节点静默拿到 A 的密钥」，不报任何错、无日志。`SettingsPersistenceSecurityTests` 有专门用例守这条（删首节点后其余节点密钥不得错位）。
   - 节点被删除后，`EncryptSensitiveFields` 通过 `PruneStaleProfileCiphertexts` 清掉其密文副本，否则"不可解密文"字典会随编辑次数无限增长。
   - **新增任何凭据字段时，必须同时加入 `JsonSettingsService.DecryptSensitiveFields` 与 `EncryptSensitiveFields` 两处**，否则就是明文落盘。
   - 兼容规则：无 `enc:` 前缀的旧明文原样读入（下次保存自动加密升级）；`enc:` 密文解不开时（换机/换账户）内存返回空但**落盘原样写回**，绝不销毁用户凭据。

6. **配置持久化必须原子写，失败不得静默**。
   - 写入路径固定为「同目录 `.tmp` + `FileOptions.WriteThrough` + `File.Replace`」，禁止直接 `File.WriteAllText` 覆盖目标文件。
   - 加载失败：设置 `LastLoadError`、备份为 `settings.json.bad-<时间戳>`、触发 `LoadFailed` 事件（`App.axaml.cs` 已接到日志）。
   - 保存失败：设置 `LastSaveError` 并触发 `SaveFailed`，先回退 AppData，两处都失败时留痕而非静默吞掉。

7. **回归测试位置**：`tests/ShawMuOCR.Tests/HttpOcrServerTests.cs`（路径参数拒绝 / CORS / 令牌 / 413 / 429）与
   `SettingsPersistenceSecurityTests.cs`（原子写 / 凭据加密 / 旧明文升级 / 不可解密文保全 / 损坏配置备份）。**改动上述任一处逻辑必须同步维护这些用例**。

### 3.10 录屏引擎（MuRecorder）构建约定与桌面复制语义

1. **DLL 只能由脚本产出**，禁止手工拷贝：
   ```powershell
   powershell -ExecutionPolicy Bypass -File C:\Rust\MuRecorder\scripts\build.ps1 -Configuration release
   ```
   脚本用**绝对路径** `-ShawMuOCRDir`（默认 `C:\ShawMuOCR`）定位目标，并在复制后比对 SHA256。
   历史坑：早期用 `..\ShawMuOCR` 相对路径推算，静默复制到 `C:\Rust\ShawMuOCR` 影子目录，
   真正的 `Libs/x64` 一直留旧 DLL，表现为「测试全是 0 帧」的假故障。**怀疑产物没生效时先比哈希**：
   `Get-FileHash target\release\murecorder_core.dll` vs `Get-FileHash Libs\x64\murecorder_core.dll`。
2. **DXGI 桌面复制只在画面变化时交付帧**：完全静止的桌面连首帧都没有，光标移动也不算变化
   （光标不在复制帧内）。因此 `capture/gdi.rs` 保留一条 GDI 首帧兜底（启动 300ms 无帧时触发），
   之后用「重发上一帧副本」维持 CFR。**改动采集循环时不要删掉这两条保命逻辑**。
3. **不要写依赖真实桌面活动的测试**：进程内自建窗口在本机（无桌面 VM）不会出现在被捕获的桌面上。
   「编码 → 封装」的确定性覆盖在 Rust `recorder::tests::pipeline_encodes_synthetic_frames_into_valid_mp4`
   （合成帧驱动真实 encode/mux 线程）；C# 侧 `RecordingServiceIntegrationTests` 的真实录制项做成双路径
   （有帧校验产物结构 / 无帧校验「失败并清理残留文件」）。
4. **暂停/继续是原生时间轴冻结，不是分段录制**：`recorder_pause` / `recorder_resume` 只冻结
   `TimelineClock`（视频 PTS、音频目标时间轴、`stats.elapsed_ms` 共用同一个时钟），编码器与文件
   保持打开；暂停期间音频包被消费但不入队（暂停前的 pending 保留），恢复后 PTS 从冻结点续上。
   最终仍产出一个**连续 MP4**，暂停时长天然被剔除，宿主**不需要**再做分段拼接。
   C# 入口是 `RecordingService.PauseAsync/ResumeAsync`，页面与悬浮条共用 `TogglePauseRecordingCommand`。
   守卫：Rust `TimelineClock` / 状态机单测 + C# `Record_PauseResume_FreezesStatsAndExcludesPauseFromFile`（Slow）。

---

### 3.11 启动顺序：窗口优先，重活靠后（性能红线）

**铁律：主窗口呈现之前，只允许做「毫秒级」的事。** 用户能感知到的启动时间 = 进程启动 → 主窗口可见，
任何放在 `Show()` 之前的同步耗时都会 1:1 变成"点了图标没反应"。

Release AOT 实测（本机，含自定义背景图）：

| 环节 | 耗时 | 处置 |
| --- | --- | --- |
| OCR 引擎实例化（3 个 ONNX 会话） | 105~160 ms | **必须**在后台线程，`OcrCoordinator.EnsureEngineAsync()` 惰性加载 |
| 小沐剪贴板服务（sqlite + 局域网监听） | 100~200 ms | **必须**后台，`EnsureMuClipServiceInitialized()` 默认异步 |
| 主题背景图「解码→模糊→JPEG 重编码」 | 50~90 ms | 结果按「路径+大小+mtime+模糊半径」落盘缓存，命中即跳过 |
| 物理显卡枚举 | 20~80 ms | `SettingsViewModel.EnsureGpuDevicesLoaded()` 后台枚举后回填 |
| 其余页面装配 | 数百 ms | 首帧后逐页装配，页间让出一帧（`MainWindow.TryPreloadNextPage`）；标注窗口**不在启动期预热**，见 3.11.1 |

落地后的关键约束，改动时不要破坏：

1. `OcrCoordinator` **构造函数禁止**创建引擎。首次识别与启动预载共用同一次后台加载，
   靠 `Task<IOcrEngine>? _engineReadyTask` 去重；`IsEngineFaulted` 在引擎未就绪时返回 `false`
   （未就绪 ≠ 故障），`TryRecoverFaultedEngine` 也必须对 null 放行。
   守卫测试：`OcrEngineLazyInitTests`（构造函数不加载 / 并发识别只加载一次 / 预载不影响识别）。
2. 启动预热统一走 `App.RunStartupWarmup`：先起引擎预载（后台），`Task.Delay` 让出首帧，
   再做剪贴板服务 → 模型缺失提醒 → 逐页装配（每页间隔）→ 最后才是截图编辑器预热。
   **不要把这些步骤合并成一个 `Dispatcher.Post`**，那等于把分帧的卡顿重新拼成一次长阻塞。
3. 全局热键在 `Show()` 之前注册（只是一组 `RegisterHotKey`），但热键回调**不得**依赖
   `_muClipService` 非空 —— 剪贴板服务是启动后异步就绪的，回调里再触发 `EnsureMuClipServiceInitialized()`。
4. 诊断入口：日志里的 `[启动] ... +N ms` 里程碑（基础服务 / ViewModel / 窗口对象 / 主窗口呈现 /
   后台预热全部完成）就是量化依据。改启动路径后请贴这组数字做前后对比，不要凭感觉。

#### 3.11.1 截图标注窗口的遮罩期预热（不常驻）

「第一次截图后要等一会儿才出工具栏」的根因：Avalonia 在 `new Window()` 阶段不建 HWND、不分配渲染表面，
首次 `Show()` 才一次性付掉「平台窗口 + 表面 + 控件树首次布局/排版」。因此**预热必须真的 `Show()`**，
只构造不呈现等于没预热。

**为什么只在遮罩期预热、绝不常驻**：透明 + 离屏并不等于「不存在」。一个 `IsVisible=true` 的隐形窗口
仍在 z 序与任务栏里有实体，会参与焦点切换，实测现象就是「前台焦点莫名被占着 / 任务栏多了个空项」。
所以实例的生命周期严格等于一次截图：遮罩期隐形 Show → 松手交付 → 用户关闭即真 `Close()`。

落地约束：

- 唯一入口 `OcrCoordinator.PrewarmAnnotationEditor(scene, virtualBounds)`（协调器知道当前标注模式与虚拟桌面边界），
  内部落到 `ScreenshotEditorWindow.Prewarm`。**整个进程只预热一次**（`_annotationEditorWarmed` 一次性闸门）：
  建窗口那一下焐热的是 Skia 字形缓存、渲染管线与 IL，之后同样板窗口只剩几十毫秒，重复预热纯属白占 UI 线程。
  **启动路径（含静默启动）一律不预热**，只在截屏遮罩期调用；同一时刻最多一个待命实例。
- 预热必须排在 `SelectRegionExAsync` **之后**：原生遮罩跑在自己的 STA 消息循环 + GDI 自绘线程上，
  框选期间 UI 线程空闲；排在之前会把遮罩的出现时间一起推迟。
- 停放态（`ApplyParkGeometry`）四件套缺一不可：`ShowActivated=false`（`SW_SHOWNOACTIVATE`，不抢焦点）、
  `Opacity=0`、`Position=(-32000,-32000)`、`ShowInTaskbar=false`。待命期 `IsVisible` 仍是 `true`，
  所以 `QuickSaveHelper.ResolveTopLevel()` 一类「挑一个可见窗口当宿主」的逻辑必须额外过滤 `Opacity > 0.01`。
- **取消框选、流程异常都必须 `ScreenshotEditorWindow.CancelPrewarm()`** 真关闭待命实例，否则留下的就是
  上面那种看不见、却占着任务栏与焦点的窗口。交付路径不需要额外处理：用户关编辑器就是真 `Close()`。
- `ShowInTaskbar` 在 Avalonia 12 只有创建期语义（无属性变更回调），待命期是工具窗，交付时要改任务栏归属
  只能直接动 `GWL_EXSTYLE` 的 `WS_EX_TOOLWINDOW`/`WS_EX_APPWINDOW` + `SetWindowPos(SWP_FRAMECHANGED)`，
  见 `SetTaskbarPresence`（与 `RecordingAnnotationWindow.ApplyWindowStyles` 同一套路）。已可见的窗口改样式后
  按钮未必补上，交付时靠一次 `Hide()/Show()` 刷新——此刻仍是透明离屏态，用户看不见。
- **原位模式的遮罩交接必须连等 3 帧**（`ScheduleHeldOverlayRelease`）：被交付的窗口如果来自遮罩期预热，
  它从一开始就在渲染，帧回调会在「新尺寸 + 解除透明」真正合成出来之前就连着触发，两帧判断会提前销毁原生遮罩，
  露出未遮罩的桌面后再等标注遮罩画出来——就是用户看到的「遮罩闪两次」。原生遮罩显示的是同一张冻结画面，
  多留一帧不可见、抢跑一帧才可见，所以判定一律偏晚。
- `SetTaskbarPresence` 必须**先比对 `GWL_EXSTYLE` 再决定要不要写**：无条件的 `SetWindowLongPtr` +
  `SWP_FRAMECHANGED` 会让一个已经可见的窗口重算非客户区并整屏重画，在位模式下本身就是一次可见闪动。
- 预热按 `ScreenshotAnnotationMode`（0=弹窗 / 1=原位）分形态：原位模式的 `SetupInPlaceLayout` 会把画布与底栏
  重挂到 `InPlaceCanvas`，没有可逆操作，所以**模式变了就重建**，不要试图原地换形。
- 关闭一律真关闭：控件 `RequestClose` 直连 `Window.Close()`，`OnClosed` 里的 `DisposeResources()` 会连显示用
  `WriteableBitmap` 一起释放。**不要再加回收/复用常驻逻辑**（否决理由见上）。
- `AcquirePrewarmed` 交付前会校验实例仍在 `desktop.Windows` 里，`OnClosed` 负责摘掉 `s_warmInstance`；
  用户松手太快、预热还没好时返回 `null`，自动回退到「新建窗口 + Show」老路径，这条兜底不许删。
- 量化：日志 `[遮罩期预热] 截图标注窗口预热完成，首帧合计 N ms`、`[截图标注] 命中遮罩期预热实例`、
  `[截图标注] 复用预热窗口装配 N ms，激活 N ms`。守卫测试：
  `ScreenshotEditorWindow_PrewarmShowsInvisiblyAndNeverStaysResident`。

---

### 3.12 退出路径：UI 先消失，清理限时

**铁律：托盘图标与窗口的消失时机，不能依赖进程结束。** 托盘图标（`Shell_NotifyIcon`）只有在显式
`Dispose` / `IsVisible=false` 时才立即从通知区域移除；否则要等进程真正退出后由资源管理器代为清理
—— 进程活多久，图标就残留多久。历史现象"退出后图标过几秒才消失"就是这条链路：
`OnDesktopExit` 里 `.Wait(2s)` 等录屏 + `MuClipService.Dispose()` 同步 800ms + 热键线程 `Join(1s)`。

现行顺序（`App.OnTrayExitClick` → `OnDesktopExit`）：

1. `RemoveTrayIconsNow()` → 托盘图标立即消失（实测 42 ms 内完成）。
2. 关闭所有浮动窗 / 便笺窗 → `_mainWindow.ExplicitExit()`（任务栏按钮同时消失）。
3. 重活全部改为**后台并行任务**（幂等，只发起一次）：
   - `StartRecordingShutdown()`：停录制 + 回填 moov，**必须等**（预算 1500 ms，否则 mp4 不可播）。
   - `StartMuClipShutdown()`：Rust 侧释放，**不必等**（sqlite 每笔写入即提交），预算 250 ms。
4. `StartShutdownWatchdog()`：总预算 2500 ms，超时 `Environment.Exit(0)`，杜绝"僵尸退出"。
5. `OnDesktopExit` 只做剩余预算等待 + 同步释放（`>=50ms` 的步骤会打 `[退出] ... 释放耗时 N ms`）。

改动时的注意点：

- `OnDesktopExit` 阶段 dispatcher 已停止，**不要新建窗口或 Post 到 UI 线程**；`_coordinator.Dispose()`
  是例外（它要关浮窗，必须在 UI 线程执行）。
- 新增任何服务清理前先问一句：**它需不需要"完整性保证"**？需要才进阻塞预算，否则一律后台 + 短预算。
- 已知未优化项：`MuClipNative.SyncStop`（`muclip_core.dll`）单次约 800 ms，属 Rust 侧线程收尾，
  要压下去得改 `C:\Rust\MuClip` 并重出 DLL，不要试图在 C# 侧绕。
- 验证方式：日志里的 `[退出]` 系列时间戳。Debug 实测（含剪贴板服务）：图标 42 ms、清理全部完成 332 ms。

---

### 3.13 统一 AI 接口池（单一节点池 + 公共额度）

**铁律：AI 接口的连接信息只有一个事实来源 —— `AppSettings.Ai.Profiles`。** 翻译与 OCR 都只保存
「选了哪一个节点」（`OcrSettings.AiProfileId` / `TranslateProvider = "ai:<节点Id>"`），
**禁止**为某个功能单开一套 baseUrl/apiKey/model 配置，也**禁止**在功能模块里各自发 HTTP。

分层：

| 层 | 文件 | 职责 |
| --- | --- | --- |
| 数据 | `Settings/Sections/AiSettings.cs` | `AiApiProfile` 节点池 + 全局用量月份标记 |
| 协议 | `Ai/OpenAiCompatibleClient.cs` | `/chat/completions`、Bearer、重试、限流、JSON 读写 |
| 额度 | `Ai/AiQuotaService.cs` | `TryCheck` / `Commit` / `GetSnapshot`，跨月统一清零 |
| 消费 | `OCR/AiApiOcrEngine.cs`、`Translation/Providers/AiNodeTranslator.cs` | 只做「准备输入 + 调客户端 + 记账」 |

不可破坏的约束：

1. **凭据按节点 `Id` 索引**（`AiProfile:{Id}:ApiKey`），不得用列表下标 —— 用下标时删除首条会让全部密文错位，
   B 节点静默拿到 A 的密钥且不报错。见 3.9 与 `SettingsPersistenceSecurityTests`。
2. **迁移用 `AiSettings.Migrated` 做幂等标记**，不能用「池子为空」判断，否则用户删光节点后迁移会复活节点。
3. **限流信号量必须按节点 Id 静态共享**（`OpenAiCompatibleClient.s_gates`）。批量 OCR 会按 CPU 核数创建多个
   引擎实例，实例级信号量会把并发放大到「实例数 × 上限」，直接撞供应商 429。
4. **AI 引擎必须声明 `UsesLocalCpu => false`**。否则 `CpuThrottleScheduler` 把 3 秒网络延迟当成 CPU 占用，
   再空等 3 秒（`CalculateDutyCyclePauseMs(3000, 50) == 3000`），批量速度直接腰斩。
5. **AI 引擎不给坐标**：`Blocks` 恒为空。大模型的位置不可靠，伪造坐标会污染对外 HTTP 接口的框选结果；
   下游批量导出会自动退化为纯文本路径。
6. **用量只能由 `IAiQuotaService` 写**。界面持有的是加载时快照，保存设置时**不得**回写 `UsedTokens`
   （`SettingsViewModel` 已改为从 `_settingsService.Current` 取实时值），否则设置页开着时会把期间产生的
   用量覆盖掉。`SettingsViewModel` 对节点 `UsedTokens` 的变更也不触发自动保存。
7. **图片上传前统一 JPEG q85 + 最长边 1536**（`AiMaxImageSide` / `AiJpegQuality`）。PNG 截图上 MB 很常见，
   base64 后体积再乘 1.33，直接决定延迟与图片 token 数；透明区必须先铺白底，否则 JPEG 里成黑块。
8. **超时/断网/401 要给可执行的中文提示**，不能笼统报「调用异常」：401/403 立即失败不重试，
   429/5xx 退避 1.2 秒重试一次，本地超时报「超过 N 秒未响应」。

消费端一致性（改动时必须同步）：

- 设置页与翻译页的下拉框都要包含节点（`SettingsViewModel.AvailableTranslateProviders`、
  `TranslateViewModel.AvailableProviders`）。翻译页若只列内置厂商，设置里选了 AI 节点后本页会显示成
  「百度翻译」，而实际调用的是 AI 接口 —— 显示与行为不一致，且用户在此页改选会静默改掉全局设置。
- `TranslationService.GetQuotaInfo("ai:<id>")` 必须返回该节点的 Token 用量，否则会落到百度默认分支，
  额度条显示成百度的数。
- 节点选择变化要能被 `OcrCoordinator.SelectedAiNodeChanged` 感知（比对 BaseUrl/ApiKey/Model），
  否则改完密钥不重建引擎，用户会以为没生效。

---

### 3.14 录屏页与浮窗的三个交互约束

1. **开录后的两个界面开关，各管各的**：`StartRecordingAsync` 成功后按设置分别处理，**互不联动**。
   - `MinimizeOnStart`（设置项 `RecordingMinimizeOnStart`，**默认 true**）→ 为真时发
     `HostWindowMinimizeRequested`，由 `RecordingPageView` 设 `WindowState.Minimized`
     （VM 不持有 Window）。为假时主窗口留在原地，适合边看界面边讲解、或录制目标就是本程序。
   - `IsFloatingBarEnabled`（设置项 `RecordingShowFloatingBar`，**默认 false**）→ 为真时才发
     `FloatingBarShowRequested`。历史实现是 `IsFloatingBarEnabled || minimizeHost`，
     等于把用户关掉的开关在开录瞬间强行打开一次，屏幕上凭空多出一条控制栏 —— 已改掉，别再耦合回去。
   - 有 <b>两个开关</b>是用户 2026-11-07 的裁定：先要求「最小化后别自动弹东西」，
     再补「干脆最小化也让我自己决定」。两个开关都在录屏页「开录后的桌面行为」里。
   - **录屏热键（默认 `Alt+R`）的语义是「呼出 / 收起悬浮控制条」，不是直接停止录制**。
     它是用户主动行为，因此「不自动弹」不限制它；控制条关着时按一次热键仍能临时叫出来停止。
   - 录制目标是本窗口时（窗口模式下勾选了自己）页面会跳过最小化，否则会录出一段空画面。
   - 顺带收益：最小化后 `ShouldPreviewBeActive()` 为 false，预览 HWND 归零，预览画面不会被录进 MP4；
     恢复窗口时靠 `WindowStateProperty` / `LayoutUpdated` 自动重新激活。

2. **随动浮窗（选区翻译 / OCR）背景不得透明**：`TranslateFloatingWindow` 的窗口本身是
   `Background="Transparent"`，实色底由 `FloatingWindowBackground` 资源提供。未自定义时必须回落
   `ThemeDefaults.GetDefaultFloatingWindowBackgroundHex(...)`（浅色 `#F3F3F3` / 深色 `#1F1F1F`），
   **不能清空资源** —— 一清空整个浮窗就完全透明，桌面内容直接透上来、文字糊在背景上。
   守卫测试：`ThemeViewModel_FloatingWindowBackground_DefaultsToOpaqueGrey`、
   `RecordingStartUiPolicyTests`。

3. **编码器探针必须与 Rust 候选表同规则**：`MuRecorder/Services/EncoderProbe.cs` 在开录前把
   「自动检测」的落点算出来显示。判定规则是取第一个 `!= Some(false)` 的格式，顺序 AV1 → HEVC → H.264，
   三者都明确不可用才写软编。三个坑：
   - **`null`（未探测 / 问不出来）必须当作"可能可用"继续尝试**，与 Rust
     `filter_candidates_by_cached_probe` 一致；当成 `false` 会把「还没探完」错报成「不支持」。
   - 探针**只读缓存**（`RecordingService.TryGetHardwareEncoder`），绝不现场枚举 —— 单次
     `MFTEnumEx` 100–430 ms，压在下拉框切换上就是肉眼可见的卡顿。
   - 录制中隐藏探针：那时统计区显示的是真实 `stats.encoder_type`，探针仍写「预计」会与事实打架。
   - **提示文案必须体现「分片优先」**：真实候选表是「编码器 × 容器」的 7 项展开，分片档全试完
     才进普通 MP4，所以 AV1 的普通 MP4 排在 H.264 的分片之后。写成「AV1 → HEVC → H.264 → 软编」
     会让用户以为 AV1 会一路试到底。文案由 `AutoCodecChain` + `ChainFrom()` 生成，起点随判定裁剪
     （AV1 已确认不可用时链里不再出现 AV1）。
   守卫测试：`EncoderProbeTests`（含「未知不跳过 AV1」「全不可用才告警」「文案含分片优先」三条关键分支）。

### 3.15 长截图：高度上限与「截断必须说出来」

1. **上限是像素而不是帧数**。`LongScreenshotStitcher.DefaultMaxHeight = 16_000`，触顶后
   `IsFull = true` → 采集循环退出。用户看到的现象常是「到 160 帧左右就停」，
   因为 16000 ÷ 160 = 100 px/帧，正好等于滚轮一格的位移 —— **帧数只是巧合**。
   真正的帧数上限是 `LongScreenshotTimings.MaxFrames`（1500），远够不到。
2. **图仍然有效，只是后面没进来**。所以结果里必须带 `Truncated` 标记，
   面向用户的文案统一走 `LongScreenshotResult.Describe(copied)`，截断时追加
   「⚠️ 已达高度上限 N 像素，后续内容未收入」，toast 标题也换成「长截图完成（已达高度上限）」。
   历史 bug：`OcrCoordinator` 自己拼「✓ 已复制（N 帧 / M 像素高）」，把 capturer 生成的
   「达到高度上限」整句丢了，用户只看到图莫名短一截。**别在调用方重新拼状态文案。**
3. **上限可配**（`OcrSettings.LongScreenshotMaxHeight`，设置页给固定档位 12000/16000/24000/32000）。
   拼接器构造时 `Math.Clamp(..., 视口高, MaxCustomMaxHeight)` 兜住手改 settings.json 的越界值；
   下限取视口高，否则首帧就"满"。内存代价：16000 × 1920 宽 ≈ 123 MB，32000 翻倍，
   扩容（×1.5）瞬间还要再涨一半 —— 这是上限不能随便放开的唯一原因。
   守卫测试：`LongScreenshotCapturerTests`（触顶标记 + 两种文案）、
   `LongScreenshotStitcherTests.Constructor_ClampsMaxHeightIntoSupportedRange`、
   `SettingsAutoSaveTests.SettingsViewModel_LongScreenshotMaxHeight_*`。

### 3.16 录屏文字标注：输入期必须就是最终效果

1. **Avalonia 的 TextBox 不能给文字描边**。不要给它加阴影/底色来"模拟"，也不要试图用
   `FormattedText` 在输入框上方再画一层（偏移文字会盖住填充）。正确做法：
   `InlineTextBox` 自身保持透明、只负责光标/选区/输入法/文字填充；编辑框原来的深色半透明底
   （聚焦 `#45000000` / 基础 `#35000000`）和蓝色描边（聚焦 `#FF40A9FF` / 基础 `#CC40A9FF`，圆角 3）
   由 `InlineTextOutlineControl` 按原配色在描边之前绘制，视觉上与原编辑框一致。
   八向描边再画在底色之上。层级必须是
   `已完成笔迹 → 编辑框底色/描边 → 文字描边预览 → OverlayCanvas(TextBox)`；
   不要把底色放回 TextBox 的模板 Border，否则会挡在描边预览之上。
2. **预览与提交共用 TextBox 的真实排版**。预览直接取
   `TextPresenter.TextLayout` 的 `MaxWidth/MaxHeight/LineHeight/LetterSpacing/TextAlignment`；
   提交时把 `TextPresenter` 原点与这些参数一起存进 `ScreenAnnotationStroke`，
   禁止再回到"用 FormattedText 估算宽度、围绕点击点重新居中"的老路 —— 那会让文字在回车瞬间跳一下。
3. **提交绘制用 `TextLayout + TextWrapping.NoWrap`，不要用 FormattedText 设宽度**：
   `FormattedText` 的默认换行是 `WrapWithOverflow`，一旦给它有限 `MaxTextWidth` 就会折行，
   与 TextBox 的 `NoWrap` 不一致。文字描边与填充各建一个 `TextLayout`，八向偏移后先描边、后填充。
   **两个 `TextLayout` 绝不能共用 `TextRunCache`**：该缓存只按文本起始索引缓存已排版字形，不区分前景色，
   共用会让填充层复用描边层的白色画刷，表现为提交后整段文字变成描边色（一次性绘制直接传 `null` 即可）。
4. **输入法组合串不在 `TextBox.Text` 里**，`TextChanged` 不会触发。描边层需监听
   `TextPresenter.PreeditTextProperty` 并主动失效，否则中文输入法拼音阶段没有描边预览。
   该行为只能靠手动输入中文验证（现有测试套件不覆盖 UI 渲染）。

---

## 4. 常用构建与验证命令

验证分**快档**与**全量**两档。**不要每次改动都跑全量** —— 全量约 2 分钟，而其中 98% 的耗时来自真实推理/内存池测试，其余纯逻辑测试只需 4 秒。

### 4.1 改动期间：快档（约 8 秒 / 422 项）

```bash
# 1. 编译（必须 0 警告、0 错误）
dotnet build

# 2. 跳过慢测试跑一遍，确认没伤到别处
dotnet test --filter "Category!=Slow"
```

迭代更快的做法是按 4.2 的映射表**只跑受影响的那部分**：

```bash
dotnet test --filter "FullyQualifiedName~OcrTableLayout"
dotnet test --filter "FullyQualifiedName~TableLineDetector"
```

`--filter` 支持 `~`（包含）、`!~`（不包含）与 `&`/`|` 组合，例如 `--filter "FullyQualifiedName~OcrCoordinator&Category!=Slow"`。

### 4.2 改动区域 → 应跑的测试

| 改动位置 | 必跑测试类 |
| --- | --- |
| `src/ShawMuOCR.Core/Sorting/` | `OcrTableLayoutBuilderTests`、`OcrTableLayoutHtmlTests`、`TableLineDetectorTests`、`OcrTableLayoutLineAwareTests`、`DefaultOcrTextSorterTests` |
| `src/ShawMuOCR.Core/Clipboard/`、`src/ShawMuOCR.Windows/Clipboard/` | `CfHtmlBuilderTests`、`OcrCoordinatorTableCopyTests`、`OcrCoordinatorSelectionTests` |
| `src/ShawMuOCR.Core/Settings/`、`ViewModels/SettingsViewModel.cs` | `SettingsAndLoggingPathTests`、`SettingsAutoSaveTests`、`SettingsPersistenceSecurityTests` |
| `Services/OcrCoordinator.cs` | `OcrCoordinatorTableCopyTests`、`OcrCoordinatorSelectionTests` |
| `Services/Pdf/`、PDF 分支 | `PdfPageRendererTests`（慢）、`FileOcrTests` |
| `Services/Batch/` | `BatchOcrTests`、`BatchExportHelperTests`、`CpuThrottleSchedulerTests` |
| `OCR/`、`src/ShawMuOCR.Core/OCR/` | `PaddleOcrV6EngineTests`（慢）、`ModelSelectionTests`、`ExternalApiOcrEngineTests` |
| `Services/Http/`、HTTP 服务端 | `HttpOcrServerTests` |
| 翻译相关 | `TranslationServiceTests`、`PhraseReorderAndConditionalRuleTests` |
| MuClip 同步 | `MuClipMemoryPoolTests`（慢） |
| `src/ShawMuOCR.Windows/ScreenCapture/`、`src/ShawMuOCR.Windows/Win32/` | `ScreenCaptureServiceTests`、`DibBufferPackerTests`、`ScreenRectTests`（含 GDI 句柄泄漏校验，需真实桌面会话） |
| 长截图（位移估计 / 拼接 / 采集循环） | `LongScreenshotStitcherTests`、`LongScreenshotCapturerTests`、`OcrCoordinatorLongScreenshotTests` |
| `src/MuRecorder/`、录屏页与浮窗 | `EncoderProbeTests`、`RecordingStartUiPolicyTests`、`RecordingServiceIntegrationTests`（真机链路为 `Category=Slow`） |
| `.axaml` / 纯样式 | 只需 `dotnet build`；行为改动再看对应 ViewModel 的测试 |

### 4.3 收尾：全量（约 2 分钟 / 345 项）

以下三种情况**必须**跑全量 `dotnet test`：

1. `dotnet publish` 发布前；
2. 提交 / 合并前；
3. 改动了跨模块公共契约（`IClipboardService`、`OcrTextBlock`、`OcrResult`、`AppSettings`、`ISettingsService` 等）或测试工程配置。

### 4.4 慢测试清单（`Category=Slow`）

| 测试类 | 项数 | 耗时 | 慢的原因 |
| --- | --- | --- | --- |
| `PaddleOcrV6EngineTests` | 9 | ~84s | 真实 onnx 模型加载 + 推理 |
| `MuClipMemoryPoolTests` | 18 | ~19s | 大块内存分配与 GC 压力测试 |
| `PdfPageRendererTests` | 2 | ~4s | PDF 栅格化 + 真实 OCR |
| `OcrTableLayoutRealOcrTests` | 4 | ~2s | 真实 OCR 端到端 |
| `OcrTableLayoutLineAwareTests.RecognizeAsync_*` | 1 | ~0.6s | 真实 OCR 端到端 |

**新增测试如果单次超过 1 秒，必须打上 `[Trait("Category", "Slow")]`**（可以打在类上，也可以只打在某个方法上），否则快档会逐渐退化成全量。

### 4.5 验证 Native AOT 发布（发布前）

```bash
dotnet publish ShawMuOCR.csproj -c Release -r win-x64
```

发布前若 `ShawMuOCR.exe` 正在运行会报 `MSB3027`（文件被占用），需先关闭该进程。

---

## 5. 给后续 AI Agent 的行为守则

1. **保持文档与注释完整性**：绝不随意删除既有的功能说明、架构注释与中英双语文档。
2. **测试门禁（分层执行，不要每次全量）**：
   - 改动期间跑 `dotnet test --filter "Category!=Slow"`（约 3 秒），或按 4.2 映射表只跑受影响的类；
   - 发布 / 提交前跑全量 `dotnet test`（约 2 分钟）；
   - 引入新功能需补齐对应的 xUnit 单元测试，耗时超过 1 秒的记得打 `Category=Slow`。
3. **输出清晰的引用链接**：与用户交流时，涉及代码文件与符号时必须使用标准 Markdown 链接（如 `[OcrEngineFactory.cs](file:///c:/ShawMuOCR/OCR/OcrEngineFactory.cs)`）。
