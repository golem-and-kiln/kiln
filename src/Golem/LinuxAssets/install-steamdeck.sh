#!/usr/bin/env bash
set -euo pipefail

REPO="${GOLEM_REPO:-Golem-and-Kiln/golem}"
LEGACY_REPO="sheeshfr-mods/golem"
TAG="${GOLEM_TAG:-golem-v0.1.0-beta}"
LEGACY_TAG="golem-play-v0.1.0-beta"

if [ -n "${GOLEM_INSTALL_DIR:-}" ]; then
  INSTALL_DIR="$GOLEM_INSTALL_DIR"
elif [ -d "$HOME/GolemPlayApp" ] && [ ! -d "$HOME/GolemApp" ]; then
  INSTALL_DIR="$HOME/GolemPlayApp"
else
  INSTALL_DIR="$HOME/GolemApp"
fi

if [ -d "$HOME/GolemPlay" ] && [ ! -d "$HOME/Golem" ]; then
  DATA_DIR="$HOME/GolemPlay"
else
  DATA_DIR="$HOME/Golem"
fi

DEFAULT_ASSET="Golem-v0.1.0-beta-linux-x64.tar.gz"

AUTH_HEADER=""
TOKEN="${GH_TOKEN:-${GITHUB_TOKEN:-}}"
if [ -n "$TOKEN" ]; then
  AUTH_HEADER="Authorization: Bearer $TOKEN"
fi

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/golem_install.XXXXXX")"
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

echo "=== Golem SteamOS / Linux Installer ==="
echo "Install target : $INSTALL_DIR"
echo "User data kept : $DATA_DIR (ROMs, Saves, controls untouched)"

MANIFEST_PATH="$TMP_DIR/golem-manifest.json"
ASSET_NAME="$DEFAULT_ASSET"
EXPECTED_SHA=""
EXPECTED_VER=""
RESOLVED_BASE=""

for cand_repo in "$REPO" "$LEGACY_REPO"; do
  for cand_tag in "$TAG" "$LEGACY_TAG"; do
    cand_base="https://github.com/$cand_repo/releases/download/$cand_tag"
    for cand_manifest in "golem-manifest.json" "golem-play-manifest.json"; do
      if fetch_file "$cand_base/$cand_manifest" "$MANIFEST_PATH" 2>/dev/null; then
        RESOLVED_BASE="$cand_base"
        break 3
      fi
    done
  done
done

if [ -n "$RESOLVED_BASE" ]; then
  PARSED_VER="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  PARSED_ASSET="$(sed -n 's/.*"linuxAssetName"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  PARSED_SHA="$(sed -n 's/.*"linuxSha256"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$MANIFEST_PATH" | head -n1)"
  [ -n "$PARSED_VER" ] && EXPECTED_VER="$PARSED_VER"
  [ -n "$PARSED_ASSET" ] && ASSET_NAME="$PARSED_ASSET"
  [ -n "$PARSED_SHA" ] && EXPECTED_SHA="$PARSED_SHA"
else
  RESOLVED_BASE="https://github.com/$REPO/releases/download/$TAG"
fi

[ -n "$EXPECTED_VER" ] && echo "Latest release : v$EXPECTED_VER ($ASSET_NAME)"

ARCHIVE_PATH="$TMP_DIR/$ASSET_NAME"
echo "Downloading $ASSET_NAME..."
if ! fetch_file "$RESOLVED_BASE/$ASSET_NAME" "$ARCHIVE_PATH"; then
  FALLBACK_BASE="https://github.com/$LEGACY_REPO/releases/download/$LEGACY_TAG"
  fetch_file "$FALLBACK_BASE/GolemPlay-v0.1.0-beta-linux-x64.tar.gz" "$ARCHIVE_PATH"
fi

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

if [ -d "$STAGE_DIR/Golem-linux-x64" ] && [ -f "$STAGE_DIR/Golem-linux-x64/Golem" ]; then
  STAGE_ROOT="$STAGE_DIR/Golem-linux-x64"
elif [ -d "$STAGE_DIR/GolemPlay-linux-x64" ] && [ -f "$STAGE_DIR/GolemPlay-linux-x64/Golem.Play" ]; then
  STAGE_ROOT="$STAGE_DIR/GolemPlay-linux-x64"
else
  STAGE_ROOT="$STAGE_DIR"
fi

mkdir -p "$INSTALL_DIR"
cp -a "$STAGE_ROOT"/. "$INSTALL_DIR"/

chmod +x "$INSTALL_DIR/Golem" "$INSTALL_DIR/Golem.Play" "$INSTALL_DIR"/*.sh "$INSTALL_DIR/Install Golem.desktop" 2>/dev/null || true

if [ -f "$INSTALL_DIR/install_golem.sh" ]; then
  "$INSTALL_DIR/install_golem.sh"
elif [ -f "$INSTALL_DIR/install_golem_play.sh" ]; then
  "$INSTALL_DIR/install_golem_play.sh"
fi

echo ""
echo "Golem is installed at: $INSTALL_DIR"
echo "Next steps on Steam Deck:"
echo "  1. Open Steam (Desktop Mode) -> Games -> Add a Non-Steam Game to My Library..."
echo "  2. Select 'Golem' and click Add Selected Programs."
echo "  3. Return to Gaming Mode, launch Golem, open Settings -> General -> Open ROMs Folder, and drop your ROMs/ISOs inside."
