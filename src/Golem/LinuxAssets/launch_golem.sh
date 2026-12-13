#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

chmod +x "$DIR/Golem" 2>/dev/null || true

# Ensure Golem is registered in ~/.local/share/applications for Steam Non-Steam Games
_APPS_DIR="$HOME/.local/share/applications"
_DESKTOP_FILE="$_APPS_DIR/golem.desktop"
_ICON_DIR="$HOME/.local/share/icons/hicolor/256x256/apps"
_ICON_FILE="$_ICON_DIR/golem.png"

mkdir -p "$_APPS_DIR" "$_ICON_DIR" 2>/dev/null || true
if [ -f "$DIR/golem.png" ]; then
  cp -f "$DIR/golem.png" "$_ICON_FILE" 2>/dev/null || true
elif [ -f "$DIR/golem-play.png" ]; then
  cp -f "$DIR/golem-play.png" "$_ICON_FILE" 2>/dev/null || true
fi

if [ ! -f "$_DESKTOP_FILE" ] || ! grep -Fq "Exec=\"$DIR/launch_golem.sh\"" "$_DESKTOP_FILE" 2>/dev/null; then
  cat > "$_DESKTOP_FILE" <<EOF
[Desktop Entry]
Version=1.0
Type=Application
Name=Golem
GenericName=Golem Handheld Launcher
Comment=Play and sync Kiln PC ports over LAN
Exec="$DIR/launch_golem.sh"
Path=$DIR
Icon=${_ICON_FILE}
Terminal=false
Categories=Game;Utility;
StartupNotify=true
StartupWMClass=Golem
EOF
  chmod +x "$_DESKTOP_FILE" 2>/dev/null || true
  command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$_APPS_DIR" >/dev/null 2>&1 || true
fi

if [ -n "${GAMESCOPE_WAYLAND_DISPLAY:-}" ] || [ "${SteamGamepadUI:-0}" = "1" ] || [ "${SteamTenfoot:-0}" = "1" ]; then
  if [ -z "${AVALONIA_GLOBAL_SCALE_FACTOR:-}" ]; then
    _GOLEM_SETTINGS=""
    for _cand in \
      "$HOME/Golem/play_settings.json" \
      "$HOME/GolemPlay/play_settings.json" \
      "${XDG_DATA_HOME:-$HOME/.local/share}/Golem/settings.json" \
      "${XDG_DATA_HOME:-$HOME/.local/share}/GolemPlay/settings.json"; do
      if [ -f "$_cand" ]; then
        _GOLEM_SETTINGS="$_cand"
        break
      fi
    done
    _UI_MODE=""
    if [ -n "$_GOLEM_SETTINGS" ] && [ -f "$_GOLEM_SETTINGS" ]; then
      _UI_MODE=$(awk -F'"' '/"UiScaleMode"/ { print tolower($4); exit }' "$_GOLEM_SETTINGS" 2>/dev/null || true)
    fi
    _GOLEM_SCALE=""
    case "$_UI_MODE" in
      100) _GOLEM_SCALE="1.0" ;;
      115) _GOLEM_SCALE="1.15" ;;
      125) _GOLEM_SCALE="1.25" ;;
      140) _GOLEM_SCALE="1.4" ;;
      150) _GOLEM_SCALE="1.5" ;;
      175) _GOLEM_SCALE="1.75" ;;
      188) _GOLEM_SCALE="1.875" ;;
      200) _GOLEM_SCALE="2.0" ;;
      *)
        if command -v xrandr >/dev/null 2>&1; then
          _RES=$(xrandr --current 2>/dev/null | sed -n 's/.*current \([0-9][0-9]*\) x \([0-9][0-9]*\).*/\1 \2/p' | head -n 1 || true)
          if [ -n "$_RES" ]; then
            _W=${_RES%% *}
            _H=${_RES##* }
            _GOLEM_SCALE=$(awk -v w="$_W" -v h="$_H" 'BEGIN {
              if (w <= 0 || h <= 0) exit;
              sx = w / 1024.0;
              sy = h / 640.0;
              raw = (sx < sy) ? sx : sy;
              q = int(raw * 16.0 + 0.5) / 16.0;
              if (q < 1.0) q = 1.0;
              if (q > 3.0) q = 3.0;
              printf "%.4f", q;
            }' 2>/dev/null || true)
          fi
        fi
        ;;
    esac
    if [ -n "${_GOLEM_SCALE:-}" ]; then
      export AVALONIA_GLOBAL_SCALE_FACTOR="$_GOLEM_SCALE"
    fi
  fi
fi

_ISOLATED_MODE=0
_FORCE_REPLACE=0
for _arg in "$@"; do
  case "$_arg" in
    --self-test|--render-png|--data-dir) _ISOLATED_MODE=1 ;;
    --post-update) _FORCE_REPLACE=1 ;;
  esac
done

if [ "$_ISOLATED_MODE" -eq 0 ] && command -v pgrep >/dev/null 2>&1; then
  _UID=$(id -u 2>/dev/null || echo "")
  _EXISTING_PIDS=""
  for _pname in Golem Golem.Play; do
    if [ -n "$_UID" ]; then
      _FOUND=$(pgrep -u "$_UID" -x "$_pname" 2>/dev/null || true)
    else
      _FOUND=$(pgrep -x "$_pname" 2>/dev/null || true)
    fi
    [ -n "$_FOUND" ] && _EXISTING_PIDS="$_EXISTING_PIDS $_FOUND"
  done

  _KILLED_ANY=0
  for _pid in $_EXISTING_PIDS; do
    [ "$_pid" = "$$" ] && continue
    [ -r "/proc/$_pid/cmdline" ] || continue
    _CMD=$(tr '\0' ' ' < "/proc/$_pid/cmdline" 2>/dev/null || true)
    case " $_CMD " in
      *" --self-test "*|*" --render-png "*|*" --data-dir "*) continue ;;
    esac

    _AGE=999
    if command -v ps >/dev/null 2>&1; then
      _AGE_RAW=$(ps -o etimes= -p "$_pid" 2>/dev/null | tr -d '[:space:]' || true)
      case "$_AGE_RAW" in
        ''|*[!0-9]*) ;;
        *) _AGE="$_AGE_RAW" ;;
      esac
    fi

    if [ "$_FORCE_REPLACE" -eq 0 ] && [ "$_AGE" -lt 3 ]; then
      exit 0
    fi

    _KILLED_ANY=1
    kill -TERM "$_pid" 2>/dev/null || true
    _i=0
    while [ "$_i" -lt 12 ] && kill -0 "$_pid" 2>/dev/null; do
      sleep 0.1
      _i=$((_i + 1))
    done
    if kill -0 "$_pid" 2>/dev/null; then
      kill -KILL "$_pid" 2>/dev/null || true
      sleep 0.15
    fi
  done
  if [ "$_KILLED_ANY" -eq 1 ]; then
    sleep 0.2
  fi
fi

exec "$DIR/Golem" "$@"
