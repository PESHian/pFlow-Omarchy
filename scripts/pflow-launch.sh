#!/usr/bin/env bash
set -euo pipefail

# Preload libgtk4-layer-shell.so.0 before libwayland-client.so on wlroots/Hyprland sessions.
PFLOW_BIN="${PFLOW_BIN:-/usr/lib/pflow/pflow}"
if [[ -n "${WAYLAND_DISPLAY:-}" ]]; then
  for lib in \
    /usr/lib/libgtk4-layer-shell.so.0 \
    /usr/lib/x86_64-linux-gnu/libgtk4-layer-shell.so.0 \
    /usr/lib/aarch64-linux-gnu/libgtk4-layer-shell.so.0; do
    if [[ -f "$lib" ]]; then
      export LD_PRELOAD="${lib}${LD_PRELOAD:+:$LD_PRELOAD}"
      break
    fi
  done
fi

export DOTNET_DbgEnableMiniDump=0 COMPlus_DbgEnableMiniDump=0
exec "$PFLOW_BIN" "$@"
