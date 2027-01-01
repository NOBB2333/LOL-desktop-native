#!/usr/bin/env bash
# 跨平台打 Windows 包的统一入口：
#   - Windows / WSL：转给 PowerShell 跑 NSIS 构建（MSVC 工具链，单文件 exe）
#   - macOS：自动 fallback 到 cargo-zigbuild 交叉编译（gnu + 随附 WebView2Loader.dll）
set -euo pipefail

repo_dir="$(cd "$(dirname "$0")/.." && pwd)"

if command -v powershell.exe >/dev/null 2>&1; then
  exec powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w "$repo_dir/scripts/package-windows.ps1" 2>/dev/null || printf '%s' "$repo_dir/scripts/package-windows.ps1")" "$@"
fi

if command -v pwsh >/dev/null 2>&1 && [[ "$(uname -s)" == "MINGW"* || "$(uname -s)" == "MSYS"* || "$(uname -s)" == "CYGWIN"* ]]; then
  exec pwsh -NoProfile -File "$repo_dir/scripts/package-windows.ps1" "$@"
fi

echo "[package-windows] macOS 上交叉编译 Windows 可执行文件..."
exec "$repo_dir/scripts/package-windows-cross.sh" "$@"
