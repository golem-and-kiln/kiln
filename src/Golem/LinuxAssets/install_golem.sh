#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

chmod +x "$DIR/Golem" "$DIR/Golem.Play" "$DIR/launch_golem.sh" "$DIR/launch_golem_play.sh" "$DIR/install_golem.sh" "$DIR/install_golem_play.sh" "$DIR/setup_wired_link.sh" "$DIR/Install Golem.desktop" 2>/dev/null || true

APPS_DIR="$HOME/.local/share/applications"
DESKTOP_FILE="$APPS_DIR/golem.desktop"
ICON_DIR="$HOME/.local/share/icons/hicolor/256x256/apps"
ICON_FILE="$ICON_DIR/golem.png"

mkdir -p "$APPS_DIR" "$ICON_DIR"

if [ -f "$DIR/golem.png" ]; then
  cp -f "$DIR/golem.png" "$ICON_FILE"
  ICON_ENTRY="$ICON_FILE"
elif [ -f "$DIR/golem-play.png" ]; then
  cp -f "$DIR/golem-play.png" "$ICON_FILE"
  ICON_ENTRY="$ICON_FILE"
else
  ICON_ENTRY="applications-games"
fi

cat > "$DESKTOP_FILE" <<EOF
[Desktop Entry]
Version=1.0
Type=Application
Name=Golem
GenericName=Golem Handheld Launcher
Comment=Play and sync Kiln PC ports over LAN
Exec="$DIR/launch_golem.sh"
Path=$DIR
Icon=$ICON_ENTRY
Terminal=false
Categories=Game;Utility;
StartupNotify=true
StartupWMClass=Golem
EOF

chmod +x "$DESKTOP_FILE"

if [ -d "$HOME/Desktop" ]; then
  cp -f "$DESKTOP_FILE" "$HOME/Desktop/Golem.desktop"
  chmod +x "$HOME/Desktop/Golem.desktop"
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$APPS_DIR" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache "$HOME/.local/share/icons/hicolor" >/dev/null 2>&1 || true
fi

echo "Golem registered at: $DESKTOP_FILE"
echo "Now open Steam -> Games -> Add a Non-Steam Game to My Library... and select 'Golem'."

if [ "${1:-}" = "--launch" ]; then
  if command -v notify-send >/dev/null 2>&1; then
    notify-send "Golem Installed" "Ready to add via Steam -> Games -> Add a Non-Steam Game." >/dev/null 2>&1 || true
  fi
  nohup "$DIR/launch_golem.sh" >/dev/null 2>&1 &
fi
