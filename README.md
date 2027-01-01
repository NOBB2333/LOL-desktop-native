> **分支说明**：当前分支 `rust-v2.0.0` 为 **Rust / Tauri 2 v2.0.0** 冻结分支（导入自 `NOBB2333/LOL-desktop@1b852c2`，包含最新按键发送修复；出于安全考虑已移除原仓库中的 `.tauri/myapp.key` 私钥）。主线（C# / AwAUI v4.0.0）位于 `main` 分支，Zig / Native SDK v3.2.0 位于 `zig-v3.2.0` 分支。

# 桌上英雄联盟

[![Windows Build](https://github.com/NOBB2333/LOL-desktop/actions/workflows/windows-build.yml/badge.svg)](https://github.com/NOBB2333/LOL-desktop/actions/workflows/windows-build.yml)

桌上英雄联盟是一个基于 League Client LCU 的 Windows 战绩与实时对局工具。应用使用 Tauri 2、Rust、Vue 3 和 SQLite，能够在选人、游戏进行中、观战及结算阶段读取阵容，并展示玩家段位、近期战绩、主要位置、常用英雄和组队关系。

## 主要功能

- **首页**：显示当前账号、等级、客户端阶段、最近战绩和服务器大区说明。
- **战绩**：查询自己或其他玩家的在线战绩、对局详情、装备、符文和同局玩家。
- **实时对局**：选人阶段通过 LCU WebSocket 及时同步英雄和阵容；游戏开始后切换到 gameflow/观战数据。
- **玩家分析**：展示单双排、灵活排位、近期胜负、KDA、主要位置和常用英雄。
- **组队识别**：同一组队的玩家整张卡片使用相同醒目颜色；同局快照会保留到结算后。
- **快捷发送**：向客户端聊天或游戏聊天发送我方、敌方及组队评估。
- **自动更新**：标签版 Release 可附带 Tauri 签名更新包；首次启用需要配置签名公钥和 GitHub Actions 私钥。
- **历史记录**：保存最终 BP、英雄头像、遇到的玩家和对局日期。
- **自动化**：支持自动接受等功能；默认总开关和自动接受开启，建议模式关闭。

## 界面预览

<p align="center">
  <img src="docs/assert/icon.png" alt="桌上英雄联盟" width="128" />
</p>

<p align="center">
  <img src="docs/assert/首页.png" alt="首页" width="45%" />
  <img src="docs/assert/战绩.png" alt="战绩" width="45%" />
</p>

<p align="center">
  <img src="docs/assert/对局-我方.png" alt="对局-我方" width="45%" />
  <img src="docs/assert/对局-敌方.png" alt="对局-敌方" width="45%" />
</p>

<p align="center">
  <img src="docs/assert/英雄.png" alt="英雄" width="45%" />
  <img src="docs/assert/自动化.png" alt="自动化" width="45%" />
</p>

## 下载与安装

推荐从 [GitHub Releases](https://github.com/NOBB2333/LOL-desktop/releases) 下载最新版本：

- **安装版**：文件名包含 `setup.exe`，适合日常使用。
- **便携版**：`桌上英雄联盟.exe`，无需安装，放到固定目录后直接运行。
- **校验文件**：`checksums-sha256.txt`，用于确认下载文件完整。

每次推送到 `main` 后也会自动生成测试构建，可在仓库的 **Actions → Windows Build → Artifacts** 中下载，Actions 构建产物保留 30 天。

系统要求：

- Windows 10/11 64 位。
- 已安装英雄联盟客户端。
- Microsoft Edge WebView2 Runtime。Windows 10/11 通常已自带。
- 安装包目前未进行商业代码签名，Windows SmartScreen 首次运行时可能显示安全提示。

## 快速使用

1. 先启动英雄联盟客户端并登录账号。
2. 启动桌上英雄联盟，首页显示“已连接”后即可使用。
3. 进入选人后打开“对局”页，阵容会随 LCU 事件自动更新。
4. 点击玩家卡片查看抽屉详情；点击抽屉里的头像或“查看更多战绩”可跳转到战绩页。
5. 默认快捷键：
   - `Ctrl+F9`：发送双方组队信息。
   - `Ctrl+F11`：发送敌方评估。
   - `Ctrl+F12`：发送我方评估。

选人阶段使用 LCU 聊天接口，不要求客户端窗口保持前台。进入游戏后没有 LCU 聊天发送接口，快捷发送会使用 Windows 模拟按键，此时英雄联盟游戏窗口必须处于前台。发布版 EXE 会像 NPhoenix 一样请求管理员权限，启动时需要确认 UAC。

对局页顶部“清空”只会收起当前面板，不删除阵容、组队关系或快照。设置中的“游戏结束后自动清空对局面板”默认开启；结算、点赞和确认界面仍会显示，回到大厅或空闲阶段后才自动收起，可随时点击“查看上一局”恢复。

完整说明见 [用户使用手册](docs/USER_GUIDE.md)。

## 数据与隐私

- LCU 认证信息只在 Rust 后端内使用，不会进入前端页面，也不会写入配置文件。
- 当前对局玩家数据优先从在线接口获取，本人数据不会使用本地自定义对局统计替代。
- 配置和 SQLite 数据默认保存在 `%USERPROFILE%\.lol_desktop`。
- 导出的 CSV/JSON 默认保存在 `%USERPROFILE%\.lol_desktop\exports`。

## 本地开发

需要 Node.js 22、pnpm 10.17.1、Rust stable 和 Tauri 2 的 Windows 构建依赖。

```powershell
pnpm install --frozen-lockfile
pnpm dev:desktop
```

仅运行浏览器前端：

```powershell
pnpm dev
```

运行完整检查：

```powershell
pnpm test
pnpm lint
pnpm build
cargo fmt --all -- --check
cargo test --workspace
```

## Windows 本地打包

安装 Visual Studio 2022 的“使用 C++ 的桌面开发”工作负载和 Windows SDK 后执行：

```powershell
pnpm install --frozen-lockfile
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-windows.ps1
```

产物位于 `dist\windows`，包含便携版 EXE 和 NSIS 安装包。需要清理旧的 Rust 编译缓存时增加 `-Clean`。

## GitHub Actions 自动构建

仓库包含 [Windows Build 工作流](.github/workflows/windows-build.yml)：

- 推送到 `main`：构建并上传 Windows Artifacts。
- Actions 页面手动运行：构建当前分支。
- 推送 `v*` 标签：构建 Artifacts，并自动创建 GitHub Release、上传 EXE 和校验文件。

发布当前 2.0.0 版本：

```bash
git push origin main
git tag -a v2.0.0 -m "桌上英雄联盟 2.0.0"
git push origin v2.0.0
```

详细的版本同步、仓库权限、下载位置和失败排查见 [构建与发布手册](docs/BUILD_AND_RELEASE.md)。

## 文档

- [用户使用手册](docs/USER_GUIDE.md)
- [构建与发布手册](docs/BUILD_AND_RELEASE.md)
- [技术文档](docs/TECHNICAL.md)
- [实机 QA 清单](docs/QA-TODO.md)

## 许可证

本项目的 Cargo 工作区声明为 `AGPL-3.0-only`。
