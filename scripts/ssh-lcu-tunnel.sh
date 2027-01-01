#!/usr/bin/env bash
set -euo pipefail

# Mac development bridge. The Windows host keeps the LCU token; only the
# loopback port is forwarded to the Mac running the Tauri UI.
target="${1:-}"
local_port="${2:-}"
identity_file="${3:-}"

if [[ -z "$target" ]]; then
  printf 'usage: %s user@windows-host [local-port] [identity-file]\n' "$0" >&2
  exit 2
fi

ssh_args=(-o BatchMode=yes -o ExitOnForwardFailure=yes)
if [[ -n "$identity_file" ]]; then
  ssh_args+=(-i "$identity_file")
fi

command_line="$(ssh "${ssh_args[@]}" "$target" powershell.exe -NoProfile -NonInteractive -Command "(Get-CimInstance Win32_Process -Filter 'Name=\"LeagueClientUx.exe\"' | Select-Object -First 1 -ExpandProperty CommandLine)")"
remote_port="$(printf '%s\n' "$command_line" | sed -nE 's/.*--app-port[= ]([0-9]+).*/\1/p' | head -n 1)"

if [[ -z "$remote_port" ]]; then
  printf 'LeagueClientUx.exe was not found on %s\n' "$target" >&2
  exit 1
fi

if [[ -z "$local_port" || "$local_port" == "0" ]]; then
  for candidate in $(seq 29999 30049); do
    if (echo >/dev/tcp/127.0.0.1:"$candidate") >/dev/null 2>&1; then
      continue
    fi
    local_port="$candidate"
    break
  done
fi

if [[ -z "$local_port" ]]; then
  printf 'No free local port found in 29999-30049\n' >&2
  exit 1
fi

printf 'Forwarding 127.0.0.1:%s -> %s:127.0.0.1:%s\n' "$local_port" "$target" "$remote_port"
exec ssh "${ssh_args[@]}" -N -L "${local_port}:127.0.0.1:${remote_port}" "$target"
