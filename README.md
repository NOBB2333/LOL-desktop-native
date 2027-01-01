# 桌上英雄联盟 · AwAUI (v4.0.0)

[![Version](https://img.shields.io/badge/version-4.0.0-2563eb)](#)
[![.NET 11](https://img.shields.io/badge/.NET-11%20%7C%20C%23%2015-512bd4)](#环境准备推荐-mise-零污染管理)
[![AwAUI](https://img.shields.io/badge/AwAUI-0.3.32%20GPU%20RHI-0f766e)](#v40-第一性原理重构与核心亮点)
[![AwA.Arc](https://img.shields.io/badge/AwA.Arc-0.3.11-7c3aed)](#v40-第一性原理重构与核心亮点)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20arm64-0284c7)](#快速开发验证与发布打包)

> 基于 **`.NET 11` / `C# 15` + `AwAUI 0.3.32`（纯 C# GPU 自绘，无 WebView2）+ `AwA.Arc 0.3.11`** 的《英雄联盟》本地桌面伴侣重构版。  
> 由 `LOL-desktop-native`（Zig + Vue 3）以**第一性原理**重写架构与交互体验，工程布局与开发规范对齐 `OpenCap`。

> **分支说明与许可证**
>
> | 分支 | 技术栈 | 版本 | 状态 |
> | :--- | :--- | :--- | :--- |
> | `main` | .NET 11 / C# 15 + AwAUI 0.3.32 | **v4.0.0** | 当前主线（Active） |
> | `zig-v3.2.0` | Zig 0.16 + Native SDK + Vue 3 | **v3.2.0** | 冻结归档 |
> | `rust-v2.0.0` | Rust + Tauri 2 + Vue 3 | **v2.0.0** | 冻结归档（导入自 `LOL-desktop@1b852c2`，已移除原私钥） |
>
> 本仓库统一采用 **[AGPL-3.0-only](LICENSE)** 许可证；根目录 `announcements/` 保留用于公告读取。

---

## 界面预览

> 以下截图均来自应用内置 `--fixture` 演示模式实拍（无需启动游戏客户端即可复现）。

### 1. 首页工作台
![首页工作台](docs/screenshots/01-dashboard.png)

KPI 走势、隐藏分 MMR 与国服双倍胜点卡识别、国服 8 大区概览、常用英雄 Top 3、国服版本公告。

### 2. 对局工作台
![对局工作台](docs/screenshots/02-live-workbench.png)

BSI 队伍均衡度、AD/AP 物理法伤比例、BP 实时倒计时、2 列近战卡片、GPU 打野路线图。

### 3. 玩家详情抽屉
![玩家详情抽屉](docs/screenshots/03-player-drawer.png)

双行蓝红 5v5 切换条、评分维度拆解、自定义备注、历史相遇。

### 4. 深度观战复盘
![深度观战复盘](docs/screenshots/04-match-spectate.png)

`.rofl` 回放预检、7 维分路评分、16 特征胜率走势与防抖转折点、28 建筑 GPU 小地图。

### 5. 战绩查询双栏索引
![战绩查询双栏索引](docs/screenshots/05-matches-detail.png)

11 列完整记分板、禁选详情、JSON / 29 列 CSV 导出。

### 6. 英雄与技能库
![英雄与技能库](docs/screenshots/06-champions-aram.png)

排位 / 大乱斗 / 斗魂三模式、OP.GG 大乱斗 9 项平衡修正、152+ 俗称与动态别名同步、对位克制。

### 7. 自动化与快捷消息
![自动化与快捷消息](docs/screenshots/07-automation.png)

三态模式不丢配置、三页签工作台、可搜索 Pick/Ban/ARAM 优先级池、内联热键录制与冲突检测、一键领奖。

### 8. 公共 `MatchDetailCard` 复盘卡片
![公共 MatchDetailCard 复盘卡片](docs/screenshots/08-match-cards.png)

召唤师技能/符文双堆叠、伤害占比条、7 格出装与右侧 5v5 迷你阵容。

---

## v4.0 第一性原理重构与核心亮点

| 维度 | 重构方案 |
| :--- | :--- |
| **零 WebView2 / 零跨进程 JSON 桥接** | 从 Zig ↔ WebView2 的跨进程命令序列化迁移至进程内强类型 C# 15 记录，直接驱动 AwAUI 响应式 `State<T>`；全应用使用纯 C# GPU RHI 自绘，消除浏览器内核常驻内存与进程间通信开销。 |
| **`LolDesktop.Core` 单一真源** | 将原本分散在 Zig 与 TypeScript 中的重复逻辑收口为单一真源，包含 `JungleCampCatalog`、`PlayerTagEngine`、`AppConfigDefaults` v25、`LineupPairing`、`StructuresMap`（28 建筑）、`TeamfightAnalyzer`、`RecordingLineup`、`WinProbEngine`（16 特征逻辑回归胜率模型 + 防抖转折点）、`HiddenMmrEstimator` 与 `MatchExportFormatter`（JSON / 29 列 UTF-8 BOM CSV）。 |
| **连接池 + WAMP 实时推送 + 熔断诊断** | `LcuHttpClient` 维护 3 条持久化 `SocketsHttpHandler` 连接池（LCU/Riot Loopback、Live Client Data `127.0.0.1:2999` 900ms 超时、公网 HTTPS / Bearer SGP），配合 `OriginBudget` 分域限流与 HTTP 429 冷却熔断、`LcuWebSocketClient` WAMP 事件推送，以及 32 条失败请求环形诊断缓冲区（`RecentFailureCapacity = 32`）。 |
| **DRY 公共组件与 GPU 高频叶子** | 战绩/历史/相遇视图复用 `MatchDetailCard`、`MatchParticipantTable`、`BanDetailsStrip`、`TenPlayerSwitcher`、`PlayerDetailDrawer`、`EmptyStateView` 等公共组件；小地图（`MinimapSurfaceLeaf`）、经济差面积图（`GoldDiffChartLeaf`）、三形状事件时间轴（`TimelineSliderLeaf`）与打野路线图（`JungleRouteMapLeaf`）隔离在独立 GPU `DrawingSurface` 叶子中，并完整修复深色模式 `[data-arc-theme="dark"]` 全语义 OKLCH 对比度。 |
| **NativeAOT / 裁剪友好** | 全链采用 `System.Text.Json` 源生成（`LolJsonContext` / `LolPrettyJsonContext`）、`[LibraryImport]` 源生成 Win32 P/Invoke 与 `partial` 自定义组件，支持零依赖发布。 |
| **内置 Fixture 边界实验室** | 无需启动游戏即可在「客户端」页实时切换 `红方视角 (selfSide=red)`、`房间阶段 (phase=room)`、`帧含伤害数据 (frameDamage)`、`含本机录制 (recording=1)`，直接回归验证核心显示与不变量。 |

---

## 工程结构（6 个工程）

与 [`LolDesktop.slnx`](LolDesktop.slnx) 完全一致：

```text
LolDesktop.slnx
├── src/
│   ├── LolDesktop.Core/      # 领域模型、SQLite WAL 分域存储、单一真源算法与确定性 Fixture
│   ├── LolDesktop.Lcu/       # 3 池 SocketsHttpHandler、OriginBudget 限流熔断、32 条诊断缓冲、Lockfile 发现、SGP 8 子区路由、WAMP WebSocket、24 MB LCU 资产缓存
│   ├── LolDesktop.Platform/  # 条件编译 Win32 原生能力（LibraryImport：SendInput、WH_KEYBOARD_LL 全局热键、客户端探测与启动）
│   ├── LolDesktop.Services/  # Live/Fixture 双后端、时间线 SGP 合并、技能解析、本机对局录制、自动化引擎、打野分析
│   └── LolDesktop.App/       # AwAUI 0.3.32 + 9 个 .awaui 页面 + Tailwind v4 + AwA.Arc 0.3.11 + 公共组件与 GPU 观战叶子
└── tests/
    └── LolDesktop.Tests/     # xUnit v3 单元测试与不变量回归套件
```

---

## 环境准备（推荐 `mise` 零污染管理）

仓库根目录提供了 [`mise.toml`](mise.toml)，一行命令即可在隔离环境中准备好全部构建与便携式链接工具链，**无需安装动辄数 GB 的 Visual Studio Installer**：

```toml
# mise.toml
[tools]
dotnet = "11"
"github:Jake-Shadle/xwin" = "0.10.0"
"conda:lld" = "23.1.7"
```

```sh
# 1. 安装/激活工具链（.NET 11 SDK + xwin 0.10.0 + LLVM lld 23.1.7）
mise install

# 2. 验证 SDK 版本（global.json 锁定 11.0.100，rollForward: latestFeature）
dotnet --version
```

> 说明：`xwin` 与 `conda:lld`（`lld-link`）用于拉取并链接便携式 Windows CRT/SDK 布局，使本机在无 Visual Studio C++ 工作负载的情况下也能执行 NativeAOT 编译链接。

---

## 快速开发、验证与发布打包

### 常用开发与验证命令

```sh
# 静态检查（.awaui 标记 + Tailwind v4 / CSS 诊断）
awaui check src/LolDesktop.App

# 编译整个解决方案
dotnet build LolDesktop.slnx

# 运行单元测试与不变量回归
dotnet test tests/LolDesktop.Tests/LolDesktop.Tests.csproj

# 启动桌面应用（默认连接本机 LCU；加 --fixture 直接进入演示预览模式）
dotnet run --project src/LolDesktop.App/LolDesktop.App.csproj -- --fixture
```

### 发布打包（Windows）

默认生成**真正单文件 NativeAOT 可执行程序**（无外部 `Assets/` 目录、无伴随 `e_sqlite3.dll`，可直接双击运行）：

```powershell
# 零参数一键打包（自动识别本机架构与 Directory.Build.props 中的版本号）
.\scripts\package-release.ps1
pwsh -NoProfile -File scripts/package-release.ps1
mise run pack

# 输出：dist/LolDesktop-4.0.0-win-x64.exe 与 dist/LolDesktop-4.0.0-win-x64.exe.sha256
```

常用参数与环境变量（见 [`scripts/package-release.ps1`](scripts/package-release.ps1)）：

| 选项 / 环境变量 | 说明 |
| :--- | :--- |
| `-Rid win-x64 \| win-arm64` | 目标平台（可选，默认按本机架构自动识别）。本机同架构默认启用单文件 NativeAOT，跨架构自动回退为自包含 + 部分裁剪（`PublishTrimmed=true`、`TrimMode=partial`）。 |
| `-Version 4.0.0` | 覆盖产物版本号（可选，默认读取 [`Directory.Build.props`](Directory.Build.props) 中的 `<Version>`）。 |
| `-Archive` | 在单文件 NativeAOT 模式下同时生成 `.zip` 压缩包与 `.zip.sha256`。 |
| `-SkipArchive` | 在非 AOT 多文件回退模式下跳过 zip 压缩，仅输出独立可运行目录。 |
| `$env:LOLDESKTOP_AOT='false'` | 未安装 VC++ 链接器且未准备 `xwin` 时，显式回退为自包含 + 裁剪多文件模式打包（可选值：`auto` / `true` / `false`）。 |
| `$env:LOLDESKTOP_XWIN_DIR='<path>'` | 指向由 `xwin` 生成的便携式 Windows CRT/SDK 目录，启用无 Visual Studio 的 `lld-link` NativeAOT 链接（未设置时自动探测 `%LOCALAPPDATA%\lol-desktop-xwin`）。 |
| `$env:LOLDESKTOP_LINKER='<path>'` | 可选，显式指定 `lld-link.exe` 完整路径。 |

示例：

```powershell
# 同时输出单文件 exe 与 zip 归档
pwsh -NoProfile -File scripts/package-release.ps1 -Archive

# 无 VC++ / xwin 时的自包含裁剪多文件回退打包
$env:LOLDESKTOP_AOT = 'false'
pwsh -NoProfile -File scripts/package-release.ps1

# 使用便携式 xwin SDK + mise 的 lld-link 执行单文件 NativeAOT 打包
$env:LOLDESKTOP_AOT = 'true'
$env:LOLDESKTOP_XWIN_DIR = 'C:\path\to\xwin-sdk'
pwsh -NoProfile -File scripts/package-release.ps1
```

---

## 产品边界与隐私红线

- **只使用官方只读接口**（LCU、Live Client Data、Riot Client、SGP、OP.GG、CommunityDragon），绝不读取游戏内存、绝不注入进程、绝不修改任何客户端文件。
- **明确不做**：自动荣誉、自动接受好友/房间邀请、自动秒退、自动开局、自动写入符文页、常驻悬浮窗。
- **本机对局录制默认关闭**：局号严格取自 `/lol-gameflow/v1/session`（不使用 `allgamedata.gameData`），`retentionDays == 0` 表示永久保留，且在系统时钟不可靠（`now <= 0`）时不执行清理。
- **数据本地优先**：配置、备注、相遇记录与缓存全部保存在本机 SQLite WAL 数据库（按大区与 `ownerPuuid` 隔离作用域），不会上传任何个人对局数据至第三方服务。

### 致谢与设计参考

本项目的部分领域模型、交互理念与算法权重参考了以下优秀开源项目，特此致谢：

- **`LOL-desktop-native`**：前代 Zig + Vue 3 实现，沉淀了核心领域不变量、界面信息架构与 Fixture 回归规范。
- **`OpenCap`**：多工程分层布局、`.awaui` + `AwA.Arc` 工程实践与发布脚本规范。
- **`rank-analysis`**：16 特征胜率走势模型（基于 9,216 局训练权重）、防抖转折点算法与国服版本公告数据源思路。
- **`LeagueAkari`**：玩家标签导出格式与开黑/同行证据计算（`team-up-calc`）参考。
- **`Seraphine`**：战绩查询与客户端伴侣交互体验参考。

---

## 许可证

本项目采用 [GNU Affero General Public License v3.0 (AGPL-3.0-only)](LICENSE)。
