# Windows 构建与发布手册

本文说明桌上英雄联盟 2.0 的本地打包、GitHub Actions 自动构建和标签发布流程。

## 1. 产物

一次 Windows 发布会生成：

| 文件 | 用途 |
| --- | --- |
| `桌上英雄联盟.exe` | 便携版，可直接运行 |
| `*_2.0.0_*-setup.exe` | NSIS 安装包 |
| `checksums-sha256.txt` | 两个 EXE 的 SHA-256 |
| `*.nsis.zip` + `*.nsis.zip.sig` | Tauri 自动更新包及签名（标签构建） |
| `latest.json` | Tauri 更新清单（标签构建） |

GitHub Actions 中的 Artifact 名称为 `lol-desktop-windows-v2.0.0`。

## 2. GitHub Actions 工作流

工作流文件：

```text
.github/workflows/windows-build.yml
```

运行环境为 `windows-latest`，主要步骤：

1. 检出代码。
2. 安装 pnpm 10.17.1、Node.js 22 和 Rust stable MSVC。
3. 校验 Cargo、package.json 和 Tauri 版本一致。
4. 运行前端测试、Lint、Rust 格式检查和工作区测试。
5. 调用 `scripts/package-windows.ps1`。
6. 生成便携版 EXE、NSIS 安装包和 SHA-256。
7. 标签构建使用 Actions Secret 生成签名 updater 压缩包、`.sig` 和 `latest.json`。
8. 上传 Artifact。
9. 标签构建成功时创建 GitHub Release。

### 2.1 触发规则

| 操作 | 结果 |
| --- | --- |
| 推送到 `main` | 自动构建，上传 Artifact，保留 30 天 |
| Actions 页面手动运行 | 构建所选分支，上传 Artifact |
| 推送 `v*` 标签 | 构建 Artifact，并创建 GitHub Release |

### 2.2 仓库权限

首次使用前，在 GitHub 仓库检查：

1. 打开 **Settings → Actions → General**。
2. 确认允许仓库运行 Actions。
3. 在 **Workflow permissions** 中允许工作流申请 `contents: write`。

标签发布需要写入 Release。普通 `main` 构建即使不发布 Release，也仍会上传 Artifact。

## 3. 推送后生成测试版

提交并推送到 `main`：

```bash
git add .
git commit -m "build: prepare windows build"
git push origin main
```

下载步骤：

1. 打开仓库的 **Actions**。
2. 选择 **Windows Build**。
3. 打开对应提交的成功任务。
4. 在页面底部 **Artifacts** 下载 `lol-desktop-windows-v2.0.0`。
5. 解压后得到便携版、安装包和校验文件。

Artifact 是 ZIP 压缩包，GitHub 登录用户可下载，默认保留 30 天。

## 4. 手动触发构建

当不想提交空改动时：

1. 打开 **Actions → Windows Build**。
2. 点击 **Run workflow**。
3. 选择需要构建的分支。
4. 点击绿色 **Run workflow**。

手动构建只产生 Artifact，不会创建 Release。

## 5. 发布 2.0.0

当前项目版本为 `2.0.0`，以下文件必须保持一致：

```text
Cargo.toml
package.json
src-tauri/tauri.conf.json
```

先推送发布提交，再创建标签：

```bash
git push origin main
git tag -a v2.0.0 -m "桌上英雄联盟 2.0.0"
git push origin v2.0.0
```

工作流会校验标签必须等于 `v` 加项目版本。以下情况会直接失败：

- 项目三个版本字段不一致。
- 项目版本是 `2.0.0`，却推送 `v2.0.1`。
- 打包目录没有生成 EXE。
- NSIS 安装包版本不是当前版本。

标签构建成功后，在仓库 **Releases** 页面会出现 `桌上英雄联盟 v2.0.0`，并附带自动生成的变更说明、两个 EXE 和校验文件。

不要重复使用或强制移动已经公开发布的版本标签。需要修复时升级补丁版本，例如 `2.0.1`。

## 6. 发布后续版本

例如从 `2.0.0` 升级到 `2.0.1`：

1. 修改 `Cargo.toml` 的 `workspace.package.version`。
2. 修改 `package.json` 的 `version`。
3. 修改 `src-tauri/tauri.conf.json` 的 `version`。
4. 运行 `cargo check --workspace` 更新 `Cargo.lock`。
5. 运行完整测试并提交。
6. 推送 `main`，确认普通构建成功。
7. 创建并推送 `v2.0.1` 标签。

推荐检查命令：

```powershell
pnpm install --frozen-lockfile
pnpm test
pnpm lint
pnpm build
cargo fmt --all -- --check
cargo test --workspace
git diff --check
```

## 6.1 配置自动更新签名

自动更新不是普通的 SHA-256 校验。Tauri 客户端会校验 updater 包的签名，因此发布标签前需要在仓库配置两个 Actions Secret：

```text
TAURI_SIGNING_PRIVATE_KEY
TAURI_SIGNING_PRIVATE_KEY_PASSWORD
```

生成密钥（只在自己的电脑执行一次，私钥不要提交到 Git；当前仓库公钥已写入配置）：

```powershell
pnpm tauri signer generate -w "$env:USERPROFILE\.tauri\lol-desktop.key"
```

命令输出的公钥填入 `src-tauri/tauri.conf.json` 的 `plugins.updater.pubkey`；本仓库已经预置当前公钥。私钥文件内容填入 `TAURI_SIGNING_PRIVATE_KEY`，如果生成时设置了密码再填入另一个 Secret。没有私钥 Secret 时，普通 `main` 构建仍可生成 EXE，但标签发布会明确失败，不会发布一个无法校验的更新包。

标签发布会额外上传 `latest.json`、`.nsis.zip` 和 `.sig`。`latest.json` 中的下载地址指向同一 GitHub Release，客户端只会接受版本号高于当前安装版本的签名更新。

## 7. 本地 Windows 打包

### 7.1 环境

- Windows 10/11 64 位。
- Node.js 22。
- pnpm 10.17.1。
- Rust stable，目标 `x86_64-pc-windows-msvc`。
- Visual Studio 2022“使用 C++ 的桌面开发”工作负载。
- Windows 10/11 SDK。

`package-windows.ps1` 会通过 `vswhere.exe` 自动查找 Visual Studio Enterprise、Professional、Community 或 BuildTools。

### 7.2 命令

```powershell
pnpm install --frozen-lockfile
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-windows.ps1
```

清理旧前端、Bundle 和 Rust 编译缓存后重新构建：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-windows.ps1 -Clean
```

输出目录：

```text
dist\windows
```

## 8. 校验下载文件

PowerShell：

```powershell
Get-FileHash ".\桌上英雄联盟.exe" -Algorithm SHA256
Get-Content ".\checksums-sha256.txt"
```

输出哈希应与校验文件中对应文件名的一行完全一致。

## 9. 常见失败

### 找不到 VsDevCmd.bat 或 link.exe

在 Visual Studio Installer 中安装“使用 C++ 的桌面开发”和 Windows SDK。GitHub Runner 已预装这些组件；若 Runner 镜像变化，先查看脚本打印的 Visual Studio 检测路径。

### pnpm lockfile 不一致

不要在 CI 中关闭 frozen lockfile。先在本地运行 `pnpm install`，确认依赖变更合理，再提交 `pnpm-lock.yaml`。

### 标签构建没有创建 Release

检查：

- 工作流是否由 `v*` 标签触发。
- 标签是否与项目版本完全一致。
- 仓库 Actions 的 Workflow permissions 是否允许写入 contents。
- Release 步骤是否被仓库或组织策略阻止。

### 安装包被 SmartScreen 拦截

自动构建不会自动获得可信代码签名。要消除未知发布者提示，需要购买 Windows 代码签名证书，并在工作流中安全配置证书和密码。不要把证书或密码直接提交到仓库。
