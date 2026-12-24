#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
KILN_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
HUB_ROOT="$(cd "$KILN_ROOT/.." && pwd)"
LINUX_OUT_DIR="$HUB_ROOT/Shared/Releases/Kiln-linux-x64"
WIN_OUT_DIR="$HUB_ROOT/Shared/Releases/Kiln-win-x64"

if [ -d "$HOME/.dotnet" ]; then
  export DOTNET_ROOT="$HOME/.dotnet"
  export PATH="$HOME/.dotnet:$PATH"
fi

echo "=== 1. Building Kiln.sln (Release) ==="
dotnet build "$KILN_ROOT/Kiln.sln" -c Release

echo "=== 2. Publishing Kiln linux-x64 single-file binary ==="
mkdir -p "$LINUX_OUT_DIR"
dotnet publish "$KILN_ROOT/src/Kiln/Kiln.csproj" \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o "$LINUX_OUT_DIR"

cp -f "$LINUX_OUT_DIR/Kiln" "$KILN_ROOT/Kiln"
chmod +x "$KILN_ROOT/Kiln" "$LINUX_OUT_DIR/Kiln" "$KILN_ROOT/launch_kiln.sh" "$KILN_ROOT/tools/verify_port.py"
cp -f "$KILN_ROOT/launch_kiln.sh" "$LINUX_OUT_DIR/launch_kiln.sh"
chmod +x "$LINUX_OUT_DIR/launch_kiln.sh"
[ -f "$KILN_ROOT/src/Assets/kiln-icon.png" ] && cp -f "$KILN_ROOT/src/Assets/kiln-icon.png" "$LINUX_OUT_DIR/kiln.png"
[ -f "$KILN_ROOT/LICENSE" ] && cp -f "$KILN_ROOT/LICENSE" "$LINUX_OUT_DIR/LICENSE"

echo "=== 3. Publishing Kiln win-x64 single-file binary ==="
mkdir -p "$WIN_OUT_DIR"
dotnet publish "$KILN_ROOT/src/Kiln/Kiln.csproj" \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o "$WIN_OUT_DIR"

cp -f "$WIN_OUT_DIR/Kiln.exe" "$KILN_ROOT/Kiln.exe"
[ -f "$KILN_ROOT/LICENSE" ] && cp -f "$KILN_ROOT/LICENSE" "$WIN_OUT_DIR/LICENSE"
[ -f "$KILN_ROOT/README.md" ] && cp -f "$KILN_ROOT/README.md" "$WIN_OUT_DIR/README.md"

echo "=== 4. Running Kiln --self-test ==="
"$KILN_ROOT/Kiln" --self-test
echo "=== DONE: Linux=$KILN_ROOT/Kiln  Windows=$KILN_ROOT/Kiln.exe ==="
