#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
WIN_DLL="${1:-${ROOT_DIR}/target/x86_64-pc-windows-msvc/release/better_together_core.dll}"
OUT_DIR="${ROOT_DIR}/dist"
STAGE="${OUT_DIR}/stage-windows"
ARCHIVE="${OUT_DIR}/better-together-windows-client.zip"

if [ ! -f "${WIN_DLL}" ]; then
    echo "Windows native core DLL not found at: ${WIN_DLL}" >&2
    echo "Build via GitHub Actions windows-latest job or pass path to better_together_core.dll." >&2
    exit 1
fi

rm -rf "${STAGE}"
mkdir -p "${STAGE}/BepInEx/plugins/BetterTogether"

cp -f "${ROOT_DIR}/packaging/windows/doorstop_config.ini" "${STAGE}/doorstop_config.ini"
cp -f "${WIN_DLL}" "${STAGE}/BepInEx/plugins/BetterTogether/better_together_core.dll"
cp -f "${ROOT_DIR}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp -f "${ROOT_DIR}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp -f "${ROOT_DIR}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"

mkdir -p "${OUT_DIR}"
(cd "${STAGE}" && zip -rq "${ARCHIVE}" .)
rm -rf "${STAGE}"
ls -lh "${ARCHIVE}"
