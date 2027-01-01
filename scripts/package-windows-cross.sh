#!/usr/bin/env bash
# 在 macOS 上交叉编译 Windows x86_64 可执行文件。
# 方案：cargo-zigbuild（Zig 作链接器）+ x86_64-pc-windows-gnu 目标。
# 产物：dist/windows/桌上英雄联盟.exe（.exe.manifest 一并复制，可选）。
set -euo pipefail

repo_dir="$(cd "$(dirname "$0")/.." && pwd)"
cd "$repo_dir"

echo "[交叉编译 Windows] 检查工具链..."
for cmd in cargo zig; do
  command -v "$cmd" >/dev/null 2>&1 || { echo "缺少 $cmd，请先安装：brew install zig / mise install zig" >&2; exit 1; }
done
command -v cargo-zigbuild >/dev/null 2>&1 || { echo "缺少 cargo-zigbuild，请先安装：cargo install cargo-zigbuild" >&2; exit 1; }

target="x86_64-pc-windows-gnu"
if ! rustup target list --installed | grep -qx "$target"; then
  echo "[交叉编译 Windows] 安装 Rust 目标 $target..."
  rustup target add "$target"
fi

echo "[交叉编译 Windows] 构建前端..."
pnpm build

echo "[交叉编译 Windows] cargo-zigbuild 交叉编译..."
# 关键：tauri 的 dev 标志由 `custom-protocol` feature 决定（tauri/build.rs 里 dev = !custom_protocol）。
# 缺了这个 feature 会产出 dev 二进制：运行时去连 devUrl（localhost:1420），不内嵌 dist 前端资源 → 白屏。
# 注意要用 `tauri/custom-protocol` 显式限定到 tauri 依赖（--features 解析到本 crate 的 feature 表）。
cargo zigbuild --target "$target" --release -p lol-desktop --features tauri/custom-protocol

exe="target/$target/release/lol-desktop.exe"
loader="target/$target/release/WebView2Loader.dll"
out="$repo_dir/dist/windows"
mkdir -p "$out"
cp "$exe" "$out/桌上英雄联盟.exe"
if [[ -f "$exe.manifest" ]]; then
  cp "$exe.manifest" "$out/桌上英雄联盟.exe.manifest"
fi

# WebView2Loader.dll：webview2-com-sys 的 build.rs 会把它拷到 release 目录（tauri-build 对 gnu
# 目标同样做了此拷贝），它是运行时必须的加载器 shim。这里取 release 目录那份，保证与当前
# webview2-com-sys 版本严格匹配（不要用手抄的 public/ 拷贝，版本可能漂移）。
# Windows 会先在 exe 同目录查找 DLL，所以把它放到同一目录即可解决 “找不到 WebView2Loader.dll”。
if [[ -f "$loader" ]]; then
  cp "$loader" "$out/WebView2Loader.dll"
  echo "✔ 已随附 WebView2Loader.dll（与 webview2-com-sys 版本匹配）：$out/WebView2Loader.dll"
else
  echo "⚠ 未找到 $loader（tauri-build 未复制），请手动将 WebView2Loader.dll 放到 exe 同目录。" >&2
fi

echo "✔ Windows 可执行文件：$out/桌上英雄联盟.exe"
echo "提示：真正的 NSIS 安装包需在 Windows 上运行 scripts/package-windows.ps1 生成。"
