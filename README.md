# 桌上英雄联盟 · AwAUI (v4.2.1)

[![Version](https://img.shields.io/badge/version-4.2.1-2563eb)](#)
[![.NET 11](https://img.shields.io/badge/.NET-11%20%7C%20C%23%2015-512bd4)](#环境准备推荐-mise-零污染管理)
[![AwAUI](https://img.shields.io/badge/AwAUI-0.4.4%20GPU%20RHI-0f766e)](#核心架构与-v42-亮点)
[![AwA.Arc](https://img.shields.io/badge/AwA.Arc-0.4.2-7c3aed)](#核心架构与-v42-亮点)
[![Single File](https://img.shields.io/badge/NativeAOT-~35MB%20零依赖单文件-059669)](#发布打包windows)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64%20%7C%20arm64-0284c7)](#快速开发验证与发布打包)
[![Linux.do](https://img.shields.io/badge/社区-Linux.do-2563eb)](https://linux.do)
[![抄了么联盟](https://img.shields.io/badge/联盟-抄了么%20(Chaoleme--Studio)-f59e0b)](https://github.com/Chaoleme-Studio)

> 基于 **`.NET 11` / `C# 15` + `AwAUI 0.4.4`（纯 C# GPU 自绘，无 WebView2）+ `AwA.Arc 0.4.2`** 的《英雄联盟》本地桌面伴侣。  
> 真正**零依赖、~35 MB 单文件原生 NativeAOT 可执行程序**，双击即用，不读内存、不注入、不修改任何客户端文件。

> **分支说明与许可证**
>
> | 分支 | 技术栈 | 版本 | 状态 |
> | :--- | :--- | :--- | :--- |
> | `main` | .NET 11 / C# 15 + AwAUI 0.4.4 | **v4.2.1** | 当前主线（Active） |
> | `zig-v3.2.0` | Zig 0.16 + Native SDK + Vue 3 | **v3.2.0** | 冻结归档 |
> | `rust-v2.0.0` | Rust + Tauri 2 + Vue 3 | **v2.0.0** | 冻结归档（导入自 `LOL-desktop@1b852c2`，已移除原私钥） |
>
> 本仓库统一采用 **[AGPL-3.0-only](LICENSE)** 许可证；根目录 `announcements/` 保留用于公告读取。

---

## 界面预览（v4.2.1 实拍）

> 以下截图均来自应用内置 `--fixture` 演示模式实拍（无需启动游戏客户端即可复现）。

### 1. 首页工作台：隐藏分 MMR 与默认「每日胜负日历」
![首页工作台](docs/screenshots/01-dashboard.png)

账号 KPI、隐藏分 MMR 与国服双倍胜点卡识别、LP 走势图、默认展示的多周 **每日胜负斜杠日历（`2/0`、`0/2`、`1/1`）**（可切换至 `24h × 7d` 时段热力图）、国服 8 大区切换与版本公告。

### 2. 对局工作台（第一、二屏）：十人情报与开黑识别
![对局工作台](docs/screenshots/02-live-workbench.png)

Plan B 统一 `1px` 细边 + 浮动圆角胶囊指示条，单行 Top 3 常用英雄与成就熟练度（抽屉内展开 Top 8），开黑车队分组、BSI 均衡度、打野路线、历史相遇、一键评估与快捷发送、专注视图。

### 3. 对局工作台（第三屏）：局中整体实况与实时胜率曲线
![局中整体实况](docs/screenshots/03-live-screen3.png)

向下滚动直达（无需切页）：基于官方 `127.0.0.1:2999` 实时采集（**无需开启落盘录制**），提供三段式比分与目标物、本人可用金币、**已出装装备价值差 + 16 特征实时估算胜率双轨曲线**、5v5 实时 K/D/A / 补刀 / 装备 / 阵亡倒计时，以及最近关键事件条。

### 4. 战绩查询与十人完整记分板
![战绩查询双栏索引](docs/screenshots/04-matches-detail.png)
![十人完整数据与禁选](docs/screenshots/04b-match-spectate.png)

双栏快速检索、筛选、常排队友统计、禁选圆点栏、11 列完整记分板与 JSON / 29 列 UTF-8 BOM CSV 导出。

### 5. 深度对局回放：七维评分与 16 特征胜率走势
![七维评分与胜率走势](docs/screenshots/04c-winprob-minimap.png)

`.rofl` 回放预检与一键拉起、七维相对均值 Z 分评分、可交互 **曲线 / 双轨 / 波动** 三视图胜率模型与 ①②③ 防抖转折点。

### 6. 28 建筑 GPU 小地图复盘与时间轴拖拽
![小地图复盘](docs/screenshots/04d-minimap-replay.png)

输出 / 承伤 / 推塔 / 装备多维对比、蓝红双方 10 人实时同步坐标插值、三形状事件时间轴与点击/拖拽定位。

### 7. 英雄与技能库、自动化工具箱、好友与客户端急救
![英雄与技能库](docs/screenshots/05-champions.png)
![自动化与快捷消息](docs/screenshots/06-automation.png)
![客户端与工具箱](docs/screenshots/09-client-personalize.png)
![好友与观战](docs/screenshots/10-friends.png)

排位 / 大乱斗 / 斗魂 / 海克斯大乱斗四模式、171 位英雄俗称拼音搜索、三态自动化与优先池、好友观战与软删除回收站、客户端启动器探测与急救、生涯背景预览、战利品分解与 5v5 内战分队。

### 8. AI 深度复盘（DeepSeek Flash）与本地 SQLite 存储透明统计
![AI 复盘配置](docs/screenshots/08-settings-ai.png)
![关于与本地存储统计](docs/screenshots/07-settings-about.png)

BYOK 本地直连（默认已迁移至官方 **`deepseek-flash`**，支持 OpenAI / Gemini / Ollama / 自定义，旧配置中的 `deepseek-chat` 自动升级）。  
**AI 分析使用入口**：`设置 → AI 与隐私` 开启并保存 API Key → **`战绩页` → 点击展开任意一场对局（或首页/对局抽屉展开对局明细）→ 往下滚动到 `.rofl 回放` 条下方 → 切换至「AI 教练」页签** 即可流式生成复盘报告。  
「关于与更新」页签内置实时文件与 SQLite 分类占用统计（含 `-wal` / `-shm`、空闲页与一键复制路径）。

---

## 核心架构与 v4.2 亮点

| 维度 | 实现方案 |
| :--- | :--- |
| **~35 MB 零依赖单文件** | 纯 C# GPU RHI 自绘，无 WebView2 / Chromium 内核，NativeAOT 单文件直出，无需安装 .NET 运行时或 VC++ 依赖库。 |
| **第三屏实时实况（免录制）** | `LiveClientDataRespawnClient` 内存态轮询 `127.0.0.1:2999/liveclientdata/allgamedata`，诚实标注已出装装备价值差与实时 16 特征估算胜率；退出对局或时钟回退自动清空。 |
| **深度回放与 16 特征模型** | `WinProbEngine`（9,216 局训练权重）、防抖转折点、7 维分路 Z 分、28 建筑 GPU 小地图、经济差面积图与三形状时间轴。 |
| **每日胜负日历 & 隐藏分** | 首页默认展示多周 `W/L` 斜杠日历（可切换 24h×7d 热力图），搭配隐藏分 MMR 估算与国服双倍胜点卡识别。 |
| **Plan B 去碗化视觉规范** | 升级至 `AwAUI 0.4.4` + `AwA.Arc 0.4.2`，全站采用统一 `1px` 圆角细边 + 浮动圆角胶囊指示条 + 柔和阵营底带，明暗双主题 OKLCH 对比度一致。 |
| **本地优先 & 存储透明** | 全量数据存放在本机 SQLite WAL 数据库，支持大区 / `ownerPuuid` 隔离作用域；「关于与更新」页可实时查看总占用与各分类条数/体积。 |
| **DeepSeek Flash AI 教练** | BYOK 本地直连不中转，在「战绩 → 展开任意对局 → AI 教练」流式生成复盘报告，旧 `deepseek-chat` 配置自动升级为 `deepseek-flash`。 |

---

## 工程结构与延伸阅读

- **深度博客（已同步收录于 `docs/blog/`）**：
  - [篇一：打完这把还敢说队友坑？我用 35MB 单文件工具把实时胜率、小地图回放和每日胜负日历全搬到了桌面上](docs/blog/01-realtime-match-and-replay.md)
  - [篇二：揉了 5 个开源项目的精华，只打包出一个 35MB 零依赖的桌上英雄联盟工具箱（v4.2 全功能盘点）](docs/blog/02-lol-desktop-toolbox-overview.md)

```text
LolDesktop.slnx
├── src/
│   ├── LolDesktop.Core/      # 领域模型、SQLite WAL 与 StorageUsageInspector、单一真源算法与确定性 Fixture
│   ├── LolDesktop.Lcu/       # 3 池 SocketsHttpHandler、OriginBudget 限流熔断、LiveClient 实时快照、SGP/LCU/AiCoachClient
│   ├── LolDesktop.Platform/  # 条件编译 Win32 原生能力（LibraryImport：SendInput、全局热键、客户端探测）
│   ├── LolDesktop.Services/  # Live/Fixture 双后端、时间线合并、本机录制、自动化引擎、打野分析
│   └── LolDesktop.App/       # AwAUI 0.4.4 + AwA.Arc 0.4.2 + 9 个 .awaui 页面 + 公共组件与 GPU 观战叶子
└── tests/
    └── LolDesktop.Tests/     # xUnit 单元测试与不变量回归套件（135 项全绿）
```

---

## 环境准备（推荐 `mise` 零污染管理）

仓库根目录提供了 [`mise.toml`](mise.toml)，一行命令即可准备全部构建与便携式链接工具链，**无需安装数 GB 的 Visual Studio Installer**：

```sh
mise install
dotnet --version
```

---

## 快速开发、验证与发布打包

```sh
awaui check src/LolDesktop.App
dotnet build LolDesktop.slnx -c Release
dotnet test tests/LolDesktop.Tests/LolDesktop.Tests.csproj -c Release --no-build
dotnet run --project src/LolDesktop.App/LolDesktop.App.csproj -- --fixture
```

### 发布打包（Windows）

默认生成**真正单文件 NativeAOT 可执行程序**（无外部 `Assets/` 目录、无伴随 `e_sqlite3.dll`，体积约 ~35 MB）：

```powershell
pwsh -NoProfile -File scripts/package-release.ps1
# 输出：dist/LolDesktop-4.2.1-win-x64.exe 与 dist/LolDesktop-4.2.1-win-x64.exe.sha256
```

---

## 产品边界、社区与致谢

- **只使用官方只读接口**（LCU、Live Client Data `127.0.0.1:2999`、Riot Client、SGP、OP.GG、CommunityDragon），绝不读游戏内存、不注入、不修改任何客户端文件。
- **本机对局录制默认关闭**；局号严格取自 `/lol-gameflow/v1/session`；`retentionDays == 0` 表示永久保留。
- **社区与组织**：
  - **[Linux.do](https://linux.do)** — 真诚、友善、团结、专业的开发者社区，感谢各位佬友的反馈与交流。
  - **[抄了么联盟 · Chaoleme-Studio](https://github.com/Chaoleme-Studio)** — *想借就借，不问就借，上来就借*；本仓库已归入该组织统一维护。
- **开源致谢**：`LOL-desktop-native`、`OpenCap`、`rank-analysis`、`LeagueAkari`、`Seraphine`。

## 许可证

本项目采用 [GNU Affero General Public License v3.0 (AGPL-3.0-only)](LICENSE)。
