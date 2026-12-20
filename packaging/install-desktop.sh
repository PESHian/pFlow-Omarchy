#!/bin/sh
set -eu
entry=dev.pesh.pflow.desktop
launcher="$1/usr/share/applications/$entry"
login="$1/etc/xdg/autostart/$entry"
install -Dm644 "$(dirname "$0")/$entry" "$launcher"
install -Dm644 "$launcher" "$login"
sed -i 's|^Exec=/usr/bin/pflow$|Exec=/usr/bin/pflow --background|' "$login"
