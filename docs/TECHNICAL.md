# 技术文档

## 数据链路

- LCU 连接由 `crates/lcu-client` 负责，Rust 侧缓存 30 秒，避免每次轮询都重新发现进程。
- `src-tauri/src/live.rs` 是实时对局数据核心：
  - 选人阶段读取 `/lol-champ-select/v1/session`。
  - 游戏开始后读取 `/lol-gameflow/v1/session`。
  - 观战场景回退 `/lol-spectator/v1/spectator/metadata`。
- 玩家身份统一走 LCU：
  - 当前玩家使用 `current_summoner`。
  - 队友/敌方有 `puuid` 时走 `/lol-summoner/v2/summoners/puuid/{puuid}`。
  - 只有旧字段时用 `summonerId` 回退。
- 选人期的 `obfuscatedPuuid` 会在 `live.rs` 内还原成真实 PUUID，保证敌方也能查到段位和战绩。

## 对局补全

- `gameflow_rosters` 优先保留 `teamOne` / `teamTwo` 的真实成员。
- 若 LCU 在游戏刚开始时只返回不完整的队伍，会用 `playerChampionSelections` 补足十人，且不会覆盖已有成员。
- `spectator_rosters` 支持 `teamOne/teamTwo`、`playerRoster`、`participants` 等多种观战数据形态。

## 战绩获取

- 匹配历史固定首次请求 `0..49`，本地分页。
- 对局页的本人仍拉满 `0..49`，队友/敌方只拉 `0..19`，接近 Seraphine 的轻量请求量。
- 历史响应按 `puuid + 窗口 + hideUnfinishedMatches` 做 60 秒进程内缓存。
- 本地 SQLite 只用于历史快照、英雄缓存和导出；对局页当前十人数据不会用 SQLite 作为主数据源。对局页本人同样从 LCU 拉取 `0..49`，避免本地训练/自定义记录干扰真实统计。
- 自定义局会额外把最近一次完整阵容写入 `live-lobby/last-custom-v2`；每个账号还会按 PUUID 写入 `last-live-v2:{puuid}`。同数字 game ID 的游戏内数据不完整时用于补回人机席位、英雄头像、组队关系和游戏内位置顺序。
- 磁盘写入使用进程 epoch 与请求序号防止旧请求晚到覆盖；应用重启后不会拿上一进程的序号阻塞新快照。

## 发送链路

- 选人阶段：`/lol-chat/v1/conversations/{id}/messages`，每条间隔 1 秒。
- 游戏内：Rust 侧 `SendInput` 模拟 `Enter -> Unicode 文本 -> Enter`，不主动激活任何窗口。
- Windows 发布构建通过 `src-tauri/windows/app.manifest` 请求 `requireAdministrator`，与 NPhoenix 保持同一权限级别；调试/测试构建不提权，游戏窗口仍必须处于前台。
- 对局页顶部“评估”只调用预览命令生成我方文本，不进入发送链路；状态栏按钮和全局快捷键才会发送。
- 默认快捷键由 `src-tauri/src/config.rs` 的 `default_shortcuts` 定义，配置升级会迁移旧模板。
- `Ctrl+F9` 不按玩家模板逐条发送，而是固定输出两行：`敌方开黑：[...]` 与 `我方开黑：[...]`；没有组队时显示空数组，不会因为无结果而无响应。
- 选人/对局模板中的 `{position}` 由后端统一翻译为中文位置，未选择英雄时 `{current_champion}` 输出“未选择”。

## 前端

- `src/views/LiveView.vue`：对局页主查询，可见对局阶段每 5 秒轮询；LCU WebSocket 事件到达后立即请求轻量阵容，并在 900ms 防抖后刷新完整资料。
- `src/components/PlayerCard.vue`：玩家大卡片；近 10 场显示胜负数，位置列显示主要位置前 2 个及场次，最近对局标记 MVP/SVP。
- 开黑组队颜色在前端按 `gameName + premadeWith` 排序后的 key 做哈希，同一 key 使用同一组颜色。
- 首页账号大区通过 `src/utils/format.ts` 的 `platformRegionName` 提供悬浮提示，合并大区会列出包含的服务器。

## 构建与发布

- Windows 本地和 GitHub Actions 都调用 `scripts/package-windows.ps1`，生成便携版 EXE 与 NSIS 安装包。
- 脚本使用 `vswhere.exe` 发现 Visual Studio 2022 的 MSVC/Windows SDK 环境。
- `.github/workflows/windows-build.yml` 在推送 `main`、手动触发或推送 `v*` 标签时运行。
- 工作流先校验 Cargo、package.json 与 Tauri 版本一致，再运行测试和打包。
- 普通构建上传 30 天 Artifact；版本标签构建还会创建 GitHub Release 并附带 SHA-256。

操作步骤见 [BUILD_AND_RELEASE.md](BUILD_AND_RELEASE.md)。
