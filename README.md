# 小沐 OCR (ShawMuOCR)

<p align="center">
  <a href="README.md">中文</a> | <a href="README.en.md">English</a>
</p>

<p align="center">
  <img src="Assets/logo.png" alt="小沐 OCR Logo" width="96" height="96" />
</p>

<p align="center">
  <strong>轻量 · 极速 · 纯离线 · 现代化的 Windows 桌面 OCR 文字识别、截图标注翻译与屏幕录制、剪贴板同步一体利器</strong>
</p>

<p align="center">
  <a href="https://www.23771139.xyz/ShawMuOCR/"><img src="https://img.shields.io/badge/官网-ShawMuOCR-0078D4?logo=google-chrome&logoColor=white" alt="Official Website" /></a>
  <a href="https://dotnet.microsoft.com/download/dotnet/11.0"><img src="https://img.shields.io/badge/.NET-11.0-512BD4?logo=dotnet&logoColor=white" alt=".NET 11" /></a>
  <a href="https://avaloniaui.net/"><img src="https://img.shields.io/badge/UI-Avalonia%2012-7A43B6?logo=avalonia&logoColor=white" alt="Avalonia UI" /></a>
  <a href="https://github.com/sdcb/SimdPaddleOCR"><img src="https://img.shields.io/badge/Inference-CPU%20SIMD%20%2F%20Vulkan%20GPU-0078D4" alt="Sdcb.SimdPaddleOCR" /></a>
  <a href="https://learn.microsoft.com/dotnet/core/deploying/native-aot/"><img src="https://img.shields.io/badge/Publish-Native%20AOT%20Ready-success" alt="Native AOT" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT" /></a>
  <a href="https://www.microsoft.com/windows"><img src="https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6?logo=windows&logoColor=white" alt="Windows" /></a>
  <a href="tests/ShawMuOCR.Tests"><img src="https://img.shields.io/badge/Tests-247%20Passing-brightgreen" alt="247 Tests Passing" /></a>
</p>

---

## 📖 项目简介

**小沐 OCR (ShawMuOCR)** 是一款专为 Windows 用户量身打造的开源桌面 OCR 文字识别与办公协作利器。

不同于传统 OCR 软件对 Python 环境、CUDA 显卡驱动或庞大外部运行时的笨重依赖，小沐 OCR 基于 **.NET 11 + Avalonia UI 12 + SkiaSharp + Sdcb.SimdPaddleOCR 2.2 + Rust (MuClip + MuRecorder)** 构建：
- **CPU SIMD / GPU Vulkan 双轨引擎**：既支持 AVX2 指令集内存级推理，也支持基于 Vulkan 计算着色器的 GPU 高速推理，并在多显卡环境下支持智能识别与手动切换；
- **全链路零拷贝直通**：截图像素通过 `Bgra32` 直通神经网络张量，无中间格式转换与临时位图缓冲；
- **纯离线隐私安全**：文字识别、排版整理及剪贴板管理完全在本地物理机执行；
- **高集成生态**：深度整合系统级快速截图、专业截图标注编辑器、自主控速长截屏、高性能屏幕录制（[MuRecorder](https://github.com/katomegumi1999/MuRecorder)）、随动选区即时翻译、批量 OCR 转换、图片 / PDF / 视频实用工具箱、局域网 HTTP API 服务，以及基于纯 Rust 底层驱动的跨设备剪贴板同步系统（[MuClip](https://github.com/katomegumi1999/MuClip)）。

---

## ✨ 核心特性

### 1. ⚡ CPU SIMD / GPU 双轨极速推理与位图零拷贝
- **双轨加速**：
  - **CPU 模式**：x64 AVX2 / SIMD 硬件指令集就地色彩解包，冷启动与常驻内存开销极低；
  - **GPU 模式**：基于 Vulkan 着色器优化的高性能并行推理，长图与大批量识别更高效；
  - **独显 / 核显智能探测与手动切换**：原生枚举所有物理显卡并标注 `[独显]` / `[核显]`，默认优先独立显卡，支持在设置页随时手动指定；
- **全链路零拷贝直通 (Zero-Copy Pixel Direct Pass)**：截图像素直接供给模型输入张量，中间分配归零；
- **模型开箱即用与动态扫描**：直接以同级 `models/` 目录为模型库，默认 `PP-OCRv6_small`，支持 `PP-OCRv6_tiny`、`PP-OCRv6_medium` 及任意自定义 Paddle 模型，提供一键 🔄 刷新与 📂 打开目录。
- **开箱即用与增量发布**：发布时采用 `<CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>` 策略，目标目录已有相同模型文件时自动跳过重复拷贝，既避免模型被发布清理误删，又保持极速增量发布。

### 2. ✂️ 全场景截图与长截屏生态
- **截图 OCR 识别 (`Alt+Z`)**：全屏高分屏 1:1 物理像素无损裁剪 ➔ 自动提取文字 ➔ 自动复制到剪贴板 ➔ 屏幕底部轻量气泡卡片提醒；
- **表格智能分列**：识别到表格时，剪贴板同时写入 HTML 表格与纯文本两种格式——Excel / WPS / Word 粘贴即还原为真正的单元格（空单元格留空、合并表头保留跨列、列不错位），聊天窗口、搜索框、记事本则只拿到干净的纯文本，无制表符副作用。分列优先按图像中的**表格竖线**切分，没有竖线时才回退到检测框投影推断，紧凑排版、长数字并排的坐标表也能稳定分列；
- **快速截图复制 (`Alt+X`)**：媲美系统级剪贴体验，框选后直接将图像写入系统剪贴板；
- **高级截图标注编辑器 (`Alt+C`)**：
  - 支持矩形、椭圆、箭头、自由画笔、荧光笔、文本输入、序号徽章（递增气泡）、马赛克与高斯模糊；
  - 标注选区工具条集成 **长截屏** 与 **区域录制** 快捷按钮，支持从当前框选区域无缝启动；
  - 支持无损撤销/重做、贴图置顶（钉在屏幕桌面）、一键保存（PNG/JPG/WEBP/BMP，自定义画质与缩放比例）、一键送检翻译；
- **自主控速长截图 (`Alt+L`)**：
  - 框选区域后照平时习惯平滑滚动页面，采用**动态对比度特征带嗅探与零位移优先匹配**算法，逐帧无缝拼接；
  - 默认不注入滚动事件；也可点浮窗【⚡ 自动滚动】注入**小步高频**滚轮（平均速度对齐旧版，只认整格的程序会自动回退），滚到页面底部自动停止；
  - **随时可停止**：中途可随时暂停阅读，支持浮窗点击【✓ 完成】、按 <kbd>Enter</kbd>/<kbd>Space</kbd> 或再次按下快捷键快速完成并写入系统剪贴板；
- **贴图置顶细节**：1:1 纯净无缝贴图，精准还原至截图物理坐标；贴图瞬间触发电光蓝定位提示，平时零边框、零遮挡；
- **跨 DPI 严密对齐**：完整适配 Windows 多显示器、混杂 DPI 缩放环境，彻底杜绝模糊与错位。

### 3. 📝 智能文本排版解析（三链路共用，配置独立）

PaddleOCR 的检测框是「一行一框」，一个完整句子常被切成多行。排版层把这些框重新拼成符合阅读习惯的文本——**纯几何判读，不触发第二次模型推理**：

| 模式 | 行为 | 适用场景 |
| :--- | :--- | :--- |
| **智能分段**（默认） | 折行接回、段落间换行；自动识别代码版面并保留缩进 | 正文、网页、文档 |
| **逐行保留** | 一个视觉行输出一行 | 核对数据、地址、表单 |
| **合并为单行** | 所有行接成一行 | 粘贴到搜索框、标题栏 |
| **代码段** | 强制保留行首缩进与行内空格 | 代码、配置片段 |
| **无（不处理）** | 按引擎原始顺序逐块输出，不排序不合并 | 排查引擎原始结果 |

- **处理流水线**：旋转矫正（四点框角度取中位数，>3° 才整体转正）→ 聚行（按左边界贪心链式合并）→ 段内切分（几何三条件 + 句末标点 / 短条目否决）→ 代码识别分派 → 接缝处理（中文之间不加空格、英文补空格、断词连字符吃掉）；
- **UI 文案不粘连**：连续两行都满足「宽度 ≤ 12 倍行高且无句末标点」时各自独立——表单标签、按钮、列表项不会被拼成一整句；
- **代码缩进靠几何重建**：PaddleOCR 的检测框贴着字形切，识别文本里本就没有前导空格。缩进由左边界差值按行高量化成层级（每级两个空格），行内空格由框间隙换算；≥3 行 + 左/右边界各 ≥3 层 + 符号密度 ≥8% 或行首关键字命中时，智能分段会自动切到代码段；
- **三链路独立配置**：截图、批量转换、HTTP 服务各有自己的排版方案（设置页 / 批量页 / HTTP 页），共用同一个 `IOcrTextSorter` 实现，互不干扰；表格分列（TSV）强制逐行保列，不受排版方案影响；
- **开销可忽略**：200 框约 0.35 ms，相对一次 OCR 推理（100–300 ms）占比 0.1%~0.4%。

### 4. 🎥 高性能屏幕录制 ([MuRecorder](https://github.com/katomegumi1999/MuRecorder))
- **纯 Rust 硬件加速录屏引擎**：由自研的 [MuRecorder](https://github.com/katomegumi1999/MuRecorder) 核心提供超轻量、低延迟的音视频录制支持（编译产物为 `Libs/x64/recorder_core.dll`）；
- **全屏与自定义区域录制 (`Alt+R`)**：支持全屏幕捕获与框选局部任意矩形录制，并可直接从截图标注选区一键转入区域录屏；
- **多音频设备平铺勾选与智能预设**：
  - 平铺遍历全量系统输入输出音频设备（扬声器/耳机/麦克风），采用 100% Native AOT 兼容的 Win32 Direct COM VTable 枚举；
  - 支持设备独立多选勾选（不勾选即静音录制）；
  - 提供「静音 / 仅系统声音 / 仅麦克风 / 系统声音+麦克风」预设模式，并与设备勾选状态实时双向智能联动；
- **极简悬浮录制控制栏**：半透明流光控制条、实时录制计时器、支持录制中随时展开荧光笔涂鸦标注。

### 5. 🌐 选区随动即时翻译与多源大模型接入
- **随动翻译浮窗 (`Alt+T`)**：框选屏幕任意段落，翻译浮窗就地停靠展开，OCR 提取与翻译单向流水线推送，零闪烁、不遮挡视线；
- **浮窗位置自锁**：浮窗调整后自动保持坐标不跳动；支持悬浮 Hover 展开原文与一键复制；
- **多翻译提供商深度适配**：
  - **阿里云翻译 (Aliyun)**：接入阿里云机器翻译 (Alibaba Cloud MT)，支持自定义 API Endpoint 与 AccessKey 签名鉴权；
  - **火山引擎 (Volcengine)**：接入字节跳动火山引擎机器翻译 API，支持多可用区部署与 HMAC-SHA256 签名校验；
  - **百度翻译**：全面支持最新百度大模型翻译 (`aiTextTranslate`) 与通用文本翻译；
  - **谷歌翻译**：接入 Google Cloud NMT v2，自动处理 HTML 实体转义编码；
  - **OpenAI 兼容接口**：兼容 GPT-4o-mini、DeepSeek、Qwen、通义千问、Kimi 等各种兼容端点；
- **月度额度保护硬拦截**：本地精确统计字符与 Token 消耗，超限即时拦截，绝不多发一次云端调用。

### 6. 🚀 批量 OCR 转换与 HTTP API 服务
- **批量 OCR 转换 (Batch OCR)**：支持多文件、多文件夹批量导入图片与多页 PDF，支持排队并行处理，导出 TXT/JSON/Markdown 或一键复制；PDF 兼容三种形态——带文字层的直接取文本、扫描件提取内嵌位图、矢量型/文字转路径型（GIS、CAD 导出）整页栅格化后识别，不再出现"整页空白"；
- **局域网 HTTP API 服务 (Http Api Server)**：内置轻量 HTTP 服务器，支持标准 RESTful POST 请求，便于外部脚本、自动化流程或第三方软件联动调用；局域网模式强制 Bearer 令牌鉴权，单请求体 20MB 上限、并发超限快速 429，且不接受服务端本地文件路径。

### 7. 🧰 实用工具箱：图片 / PDF / 视频一站式本地处理
- **图片批量转换与压缩**：支持 PNG、JPG、WebP、BMP、ICO 互转，压缩质量 10%–100%、等比尺寸缩放 20%–150%，可跟随原文件路径或指定自定义输出目录，追加后缀、同名文件 `_1/_2` 自动避让，并按 CPU 多核并发批量处理，失败项单独记录日志；
- **PDF 转换与压缩**：
  - **PDF 转图片**：逐页栅格化导出为常见图片格式，内嵌图片优先直接解码，兼容 zlib 压缩的 JPEG 等特殊编码；
  - **图片转 PDF**：多选图片按列表顺序合并输出，可合并为单个完整 PDF 并自定义文件名；
  - **PDF 瘦身压缩**：先判断文档类型，仅扫描件 / 整页位图按质量重采样，纯文字与矢量 PDF 保留原始结构；压缩未减小体积时自动保留原文件，绝不会让结果变大；
  - **PDF 分页拆分**：按每 N 页拆分为一份（N=0 时保持整份输出），适合长文档切分归档；
- **视频无损极速秒切**：复用自研 Rust MuRecorder 核心管线，按 IDR 关键帧直接提取媒体字节、零重编码流式导出，画质 100% 无损；内置硬件硬解实时预览、可拖动时间轴、独立浮动播放窗口，并支持从截图选区直接转入；
  - **单段截取**：输入开始 / 结束时间（支持 `00:01:20`、`80` 等格式）精确裁剪，也可一键把当前播放时刻设为起点或终点；
  - **标记模式多段切分**：在时间轴上打上多个标记点，一键按标记切成多段，0 秒与视频结尾自动作为首尾边界；
  - **标记点队列**：标记后自动生成可编辑队列，可直接修改每个标记点的时间、单独移除或撤销 / 清除，非法格式、超出首尾或重复标记会即时提示并自动还原，与时间轴、预计输出段数实时同步；
- **统一输出规则**：图片 / PDF / 视频三个子页面均支持跟随原路径或自定义目录、追加后缀、同名避让与 CPU 并发核心数调节；视频页新增「自动移除已完成」开关（默认开启），切分成功后自动把该视频移出待切分队列，失败或取消的任务保留以便重试。

### 8. 📋 跨设备剪贴板同步与协同 ([MuClip](https://github.com/katomegumi1999/MuClip))
- **纯 Rust 高性能底层驱动**：由 [MuClip](https://github.com/katomegumi1999/MuClip) 提供跨设备发现、配对与传输，编译产物为 `Libs/x64/muclip_core.dll`；
- **端到端加密安全传输**：SPAKE2 口令认证握手（PIN 不上线）+ XChaCha20-Poly1305，每条连接使用独立的前向保密会话密钥；
- **极速剪贴板面板 (`Alt+Q`)** 与 **常用语快捷面板 (`Alt+W`)**：随时随地呼出悬浮快捷面板，实时历史检索，双击快速上屏常用语；
- **独立口令的加密备份与还原 (`.mubc`)**：XChaCha20-Poly1305 + PBKDF2-HMAC-SHA256（10 万轮）把历史记录、常用语、条件规则与配置归档为单个文件，口令与本地库密钥分离；导入支持「增量合并去重」与「完全覆盖」两种模式，换机迁移不必手动搬数据库；
- **大文件安全分片传输**：128 KiB 分块流转 + 全文件 SHA-256 完整性校验。

### 9. 🛡 内核级全局热键与现代设计
- **RegisterHotKey 内核机制**：热键由 Windows 内核直接维护，抗休眠、防系统拔除，零 CPU 占用，不误报；
- **Fluent 现代磨砂界面**：基于 Avalonia 12 Fluent 主题，支持深色/浅色自适应与彩色 Emoji 字体栈；
- **静默自动保存 (Auto-Save)**：任何配置修改后台即刻防抖落盘，不抢焦点，绝不打断当前工作流。

---

## ⌨️ 默认全局快捷键

| 功能 | 默认快捷键 | 说明 |
| :--- | :---: | :--- |
| **截图 OCR 识别** | `Alt + Z` | 唤起全屏框选，自动提取文字、复制并弹出通知 |
| **截图复制** | `Alt + X` | 唤起全屏框选，直接将选中截图复制入剪贴板 |
| **截图标注** | `Alt + C` | 唤起截图标注编辑器，涂鸦批注、保存或钉在桌面（支持直接发起长截屏与录屏） |
| **长截图** | `Alt + L` | 框选区域后平滑滚动自主拼接，浮窗按钮、Enter 键或再次按快捷键完成并复制 |
| **屏幕录制** | `Alt + R` | 唤起录屏桌面悬浮栏或开始录制（MuRecorder 硬件加速核心，支持选区/全屏/音频多选） |
| **选区翻译** | `Alt + T` | 框选屏幕段落，唤起随动浮窗就地进行多源双语翻译 |
| **OCR 窗格** | `Alt + D` | 框选屏幕区域，识别结果在悬浮窗格中展示，不自动复制 |
| **随手便笺** | `Alt + N` | 呼出随手便笺浮窗，随时记录临时笔记与灵感 |
| **小沐剪贴板** | `Alt + Q` | 呼出极速悬浮剪贴板面板，实时历史检索与一键粘贴 |
| **常用语快速面板** | `Alt + W` | 唤起 MuClip 常用语面板，单击或按键即刻粘贴 |

> 💡 **提示**：所有快捷键均可在【系统设置】中自由修改或清空禁用（输入 `Backspace` 清空）。

---

## 🏗 项目架构设计

本项目遵循分层解耦与 NativeAOT 安全规范：

```
ShawMuOCR
├── ShawMuOCR (主应用层 / Avalonia 12 MVVM)
│   ├── ViewModels/          # MainViewModel, SettingsViewModel, BatchOcrViewModel, HttpApiViewModel 等
│   ├── Views/               # MainWindow, SettingsWindow, ScreenshotEditorWindow, Pages 等
│   ├── OCR/                 # OcrEngineFactory, OcrModelProvider 模型解析与管理
│   ├── Assets/              # 图标、Logo、矢量资源与样式字典
│   └── Libs/x64/            # muclip_core.dll 与 recorder_core.dll 唯一权威原生依赖
│
├── src/ShawMuOCR.Core (核心领域模型与通用服务抽象)
│   ├── OCR/                 # IOcrEngine 契约、PaddleOcrV6Engine 推理
│   ├── Sorting/             # OcrLayoutParser 文本排版解析、OcrTextLayoutMode 五种方案、默认排序器
│   ├── Translation/         # ITranslationService、阿里云/火山引擎/百度/谷歌/OpenAI 翻译 Provider、额度管理
│   ├── Capture/             # 截屏契约、ScreenRect 物理边界、长截图 VerticalShiftEstimator
│   ├── Hotkey/              # 跨平台快捷键手势与解析定义
│   └── Settings/            # AppSettings 配置模型与 JsonSettingsService
│
├── src/ShawMuOCR.Windows (Windows 原生底层集成)
│   ├── ScreenCapture/       # Win32 GDI+ 原生截图、LongScreenshotCapturer 自适应长截屏
│   ├── Hotkey/              # Win32 RegisterHotKey 内核级全局热键与消息循环线程
│   └── Clipboard/           # 托管与 Win32 原生剪贴板通信服务
│
├── src/MuRecorder (高性能硬件加速屏幕录制系统)
│   ├── Interop/             # Rust 原生 FFI 绑定 (recorder_core.dll)
│   ├── Audio/               # 纯 Win32 Direct COM VTable 音频设备枚举与选择模型
│   └── ViewModels/ & Views/ # 录屏配置界面、悬浮控制条与屏幕标注涂鸦层
│
├── src/MuClip (局域网跨设备剪贴板与文件同步系统)
│   ├── Interop/             # Rust 原生 FFI 绑定 (MuClipNative, MuClipSync, BinarySpanReader)
│   ├── Services/            # 剪贴板监听、历史缓存、单流加密配对与分片文件传输
│   └── ViewModels/ & Views/ # 剪贴板视图与快捷呼出面板
│
├── docs/ (架构与开发指南)
│   ├── index.md             # 文档索引概览
│   └── agents.md            # AI 协同开发与代码维护指南 (必读)
│
└── tests/ShawMuOCR.Tests (自动化单元测试套件)
    └── 涵盖 OCR 推理、GPU/CPU 引擎、长截屏位移估计、音频枚举、翻译拦截、截图标注图层与 MuClip 握手等全绿测试
```

---

## 🛠 编译与运行指南

### 1. 环境准备
- 操作系统：**Windows 10 / Windows 11 (x64)**
- 开发环境：[.NET 11.0 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) 或更高版本
- IDE 推荐：Visual Studio 2022 / 2026、JetBrains Rider 或 VS Code (配合 C# Dev Kit)

### 2. 获取源码与编译运行
```bash
# 克隆仓库
git clone https://github.com/katomegumi1999/ShawMuOCR.git
cd ShawMuOCR

# 还原依赖并编译
dotnet build -c Release

# 运行程序
dotnet run -c Release
```

### 3. 执行自动化单元测试
```bash
# 日常改动用快档：跳过真实推理与内存池压力测试，约 4 秒
dotnet test --filter "Category!=Slow"

# 只跑受影响的模块（示例）
dotnet test --filter "FullyQualifiedName~LongScreenshot|FullyQualifiedName~AudioDeviceEnumerator"

# 发布 / 提交前跑全量（含推理速度基准与网络配对测试，约 2 分钟）
dotnet test
```

### 4. Native AOT 独立发布 (便携绿色版)
项目已原生支持 Native AOT，发布时不包含任何冗余符号文件，也不自动捆绑超大模型：

```bash
# 发布高度优化的 Windows x64 Native AOT 绿色单目录/单文件版本
dotnet publish ShawMuOCR.csproj -c Release -r win-x64 --self-contained
```
发布产物位于 `bin/Release/net11.0-windows/win-x64/publish/`，将所需模型放入同级 `models/` 目录，直接双击 `ShawMuOCR.exe` 即可毫秒级闪电启动！

---

## 🧩 模型下载与管理说明

程序运行时自动扫描同目录下的 `models/` 文件夹：

1. **默认模型结构**：
   - `models/PP-OCRv6_small/`（默认内置推荐）：兼顾准确率与极速响应；
   - `models/PP-OCRv6_tiny/`：极速轻量模型；
   - `models/PP-OCRv6_medium/`：高精度大模型；
   - 字典文件（`ppocrv6_dict.txt`）与方向分类模型（`ch_ppocr_mobile_v2.0_cls.onnx`）可置于 `models/` 根目录由各子模型复用；
2. **外部自定义 Paddle 模型**：
   - 直接在 `models/` 下新建任意名称的子文件夹，放入对应的 `*det*.onnx` 和 `*rec*.onnx` 文件；
   - 打开小沐 OCR【设置】➔ 点击模型选择右侧的 🔄 刷新按钮，即可直接在下拉列表中切换！

---

## 🤝 贡献与开发者文档

- 开发者与 AI 协作规范请参阅：**[docs/agents.md](docs/agents.md)**
- 欢迎提交 Issue 与 Pull Request！请确保提交前执行测试门禁并保证用例全部通过。

---

## 💖 致谢与开源生态

小沐 OCR 的诞生离不开开源社区的强大基石，在此对以下优秀项目表示由衷感谢：

- [Avalonia UI](https://github.com/AvaloniaUI/Avalonia) - 卓越的跨平台 XAML .NET UI 框架
- [Sdcb.SimdPaddleOCR](https://github.com/sdcb/SimdPaddleOCR) - 纯 C# SIMD / Vulkan GPU 优化 PP-OCR 推理库
- [PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR) - 百度优秀的开源飞桨深度学习 OCR 工具库
- [SkiaSharp](https://github.com/mono/SkiaSharp) - 强大的 2D 矢量图形渲染跨平台引擎
- [PdfPig](https://github.com/UglyToad/PdfPig) - 纯托管的高性能 PDF 文档解析利器
- [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) - 简洁高效的现代化 MVVM 工具箱
- [MuClip](https://github.com/katomegumi1999/MuClip) - 本项目自研的纯 Rust 跨设备剪贴板同步与加密文件互传引擎（已开源）
- [MuRecorder](https://github.com/katomegumi1999/MuRecorder) - 本项目自研的纯 Rust 高性能硬件加速桌面屏幕录制引擎（已开源）

---

## 👤 作者与社区

- **开发作者**：沐洵羽
- **官方网站**：[https://www.23771139.xyz/ShawMuOCR/](https://www.23771139.xyz/ShawMuOCR/)
- **哔哩哔哩 (B站)**：[@沐洵羽](https://space.bilibili.com/192158726)
- **GitHub 仓库**：[katomegumi1999/ShawMuOCR](https://github.com/katomegumi1999/ShawMuOCR)
- 欢迎在 GitHub 点上一颗 ⭐️ **Star**，您的支持是持续维护与迭代的最大动力！

---

## 📜 开源协议

本项目基于 [MIT License](LICENSE) 协议开源。
你可以自由地使用、修改、分发与商用本软件，但请保留原作者版权信息与开源声明。
