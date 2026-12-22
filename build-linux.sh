#!/usr/bin/env bash
set -euo pipefail

# Build a native self-contained Linux server binary (defaults to current arch: linux-x64 or linux-arm64).
ARCH="$(uname -m)"
DEFAULT_RID="linux-x64"
if [[ "$ARCH" == "aarch64" || "$ARCH" == "arm64" ]]; then
  DEFAULT_RID="linux-arm64"
fi

RID="${1:-$DEFAULT_RID}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${SCRIPT_DIR}/dist/${RID}"

echo "=== Publishing standalone native executable for ${RID} -> ${OUT_DIR} ==="
rm -rf "${OUT_DIR}"
dotnet publish "${SCRIPT_DIR}/AtlasRoguesServer.csproj" \
  -c Release \
  -r "${RID}" \
  -o "${OUT_DIR}"

chmod +x "${OUT_DIR}/AtlasRoguesServer"
echo "Done! Run with: ${OUT_DIR}/AtlasRoguesServer"
