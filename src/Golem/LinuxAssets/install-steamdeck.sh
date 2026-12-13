#!/usr/bin/env bash
set -euo pipefail

REPO="${GOLEM_REPO:-sheeshfr-mods/golem}"
TAG="${GOLEM_TAG:-golem-play-v0.1.0-beta}"
INSTALL_DIR="${GOLEM_INSTALL_DIR:-$HOME/GolemPlayApp}"
BASE_URL="https://github.com/$REPO/releases/download/$TAG"
DEFAULT_ASSET="GolemPlay-v0.1.0-beta-linux-x64.tar.gz"

AUTH_HEADER=""
TOKEN="${GH_TOKEN:-${GITHUB_TOKEN:-}}"
if [ -n "$TOKEN" ]; then
  AUTH_HEADER="Authorization: Bearer $TOKEN"
fi

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/golem_play_install.XXXXXX")"
cleanup() {
  rm -rf "$TMP_DIR"
}
trap cleanup EXIT

fetch_file() {
  local url="$1"
  local dest="$2"
  if [ -n "$AUTH_HEADER" ]; then
    curl -fsSL -H "$AUTH_HEADER" "$url" -o "$dest"
  else
    curl -fsSL "$url" -o "$dest"
  fi
}

echo "=== Golem Play SteamOS / Linux Installer ==="
echo "Install target : $INSTALL_DIR"
echo "User data kept : $HOME/GolemPlay (ROMs, Saves, controls untouched)"

MANIFEST_PATH="$TMP_DIR/golem-play-manifest.json"
ASSET_NAME="$DEFAULT_ASSET"
EXPECTED_SHA=""
EXPECTED_VER=""

if fetch_file "$BASE_URL/golem-play-manifest.json" "$MANIFEST_PATH" 2>/dev/null; then
  PARSED_VER="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  PARSED_ASSET="$(sed -n 's/.*"linuxAssetName"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  PARSED_SHA="$(sed -n 's/.*"linuxSha256"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  [ -n "$PARSED_VER" ] && EXPECTED_VER="$PARSED_VER"
  [ -n "$PARSED_ASSET" ] && ASSET_NAME="$PARSED_ASSET"
  [ -n "$PARSED_SHA" ] && EXPECTED_SHA="$PARSED_SHA"
fi

[ -n "$EXPECTED_VER" ] && echo "Latest release : v$EXPECTED_VER ($ASSET_NAME)"

ARCHIVE_PATH="$TMP_DIR/$ASSET_NAME"
echo "Downloading $ASSET_NAME..."
fetch_file "$BASE_URL/$ASSET_NAME" "$ARCHIVE_PATH"

if [ -n "$EXPECTED_SHA" ] && command -v sha256sum >/dev/null 2>&1; then
  ACTUAL_SHA="$(sha256sum "$ARCHIVE_PATH" | awk '{print tolower($1)}')"
  LOWER_EXP="$(printf '%s' "$EXPECTED_SHA" | tr '[:upper:]' '[:lower:]')"
  if [ "$ACTUAL_SHA" != "$LOWER_EXP" ]; then
    echo "ERROR: SHA-256 verification failed! Expected $LOWER_EXP, got $ACTUAL_SHA" >&2
    exit 1
  fi
  echo "Verified SHA-256."
fi

STAGE_DIR="$TMP_DIR/stage"
mkdir -p "$STAGE_DIR"
tar -xzf "$ARCHIVE_PATH" -C "$STAGE_DIR"

if [ -d "$STAGE_DIR/GolemPlay-linux-x64" ] && [ -f "$STAGE_DIR/GolemPlay-linux-x64/Golem.Play" ]; then
  STAGE_ROOT="$STAGE_DIR/GolemPlay-linux-x64"
else
  STAGE_ROOT="$STAGE_DIR"
fi

mkdir -p "$INSTALL_DIR"
cp -a "$STAGE_ROOT"/. "$INSTALL_DIR"/

chmod +x "$INSTALL_DIR/Golem.Play" "$INSTALL_DIR"/*.sh "$INSTALL_DIR/Install Golem Play.desktop" 2>/dev/null || true

"$INSTALL_DIR/install_golem_play.sh"

echo ""
echo "Golem Play is installed at: $INSTALL_DIR"
echo "Next steps on Steam Deck:"
echo "  1. Open Steam (Desktop Mode) -> Games -> Add a Non-Steam Game to My Library..."
echo "  2. Select 'Golem Play' and click Add Selected Programs."
echo "  3. Return to Gaming Mode, launch Golem Play, open Settings -> General -> Open ROMs Folder, and drop your ROMs/ISOs inside."
