#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
bundle="${1:-app}"
if [[ "$bundle" == "app" ]]; then
  exec pnpm tauri build --bundles app
fi
exec pnpm tauri build --bundles "$bundle"
