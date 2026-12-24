#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

chmod +x "$DIR/Kiln" 2>/dev/null || true

_APPS_DIR="$HOME/.local/share/applications"
_DESKTOP_FILE="$_APPS_DIR/kiln.desktop"
_ICON_DIR="$HOME/.local/share/icons/hicolor/256x256/apps"
_ICON_FILE="$_ICON_DIR/kiln.png"

mkdir -p "$_APPS_DIR" "$_ICON_DIR" 2>/dev/null || true
if [ -f "$DIR/kiln.png" ]; then
  cp -f "$DIR/kiln.png" "$_ICON_FILE" 2>/dev/null || true
elif [ -f "$DIR/src/Assets/kiln-icon.png" ]; then
  cp -f "$DIR/src/Assets/kiln-icon.png" "$_ICON_FILE" 2>/dev/null || true
fi

if [ ! -f "$_DESKTOP_FILE" ] || ! grep -Fq "Exec=\"$DIR/launch_kiln.sh\"" "$_DESKTOP_FILE" 2>/dev/null; then
  cat > "$_DESKTOP_FILE" <<EOF
[Desktop Entry]
Version=1.0
Type=Application
Name=Kiln
GenericName=Kiln Decompilation & PC Port Workbench
Comment=Multi-platform semantic C99 decompilation and native PC port forge for Golem
Exec="$DIR/launch_kiln.sh"
Path=$DIR
Icon=${_ICON_FILE}
Terminal=false
Categories=Development;Utility;
StartupNotify=true
StartupWMClass=Kiln
EOF
  chmod +x "$_DESKTOP_FILE" 2>/dev/null || true
  command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$_APPS_DIR" >/dev/null 2>&1 || true
fi

exec "$DIR/Kiln" "$@"
