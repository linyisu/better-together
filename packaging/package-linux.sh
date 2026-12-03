#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
GAME_DIR="${SILKSONG_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/Hollow Knight Silksong}"
OUT_DIR="${ROOT_DIR}/dist"
STAGE="${OUT_DIR}/stage-linux"
ARCHIVE="${OUT_DIR}/better-together-linux-client.tar.gz"

rm -rf "${STAGE}"
mkdir -p "${STAGE}/BepInEx/core" "${STAGE}/BepInEx/plugins/BetterTogether"

# 1. Linux Doorstop + BepInEx 5 runtime
cp "${GAME_DIR}/libdoorstop.so" "${STAGE}/libdoorstop.so"
cp -r "${GAME_DIR}/BepInEx/core/." "${STAGE}/BepInEx/core/"
cp "${ROOT_DIR}/packaging/linux/run_bepinex.sh" "${STAGE}/run_bepinex.sh"
chmod +x "${STAGE}/run_bepinex.sh"

# 2. Rust native core (.so) + C# Bridge / Native / UI DLLs
cp "${ROOT_DIR}/target/release/libbetter_together_core.so" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"

cat > "${STAGE}/README-LINUX.txt" <<'EOF'
Better-Together (Hollow Knight: Silksong) - Native Linux Package
================================================================
1. Extract this archive into your Hollow Knight: Silksong game root directory
   (next to the "Hollow Knight Silksong" executable).
2. In Steam -> Hollow Knight: Silksong -> Properties -> Launch Options, set:
   "/path/to/Hollow Knight Silksong/run_bepinex.sh" %command%
3. Launch the game. Open "联机 / MULTIPLAYER" from the Main Menu or Pause Menu!
   - Supports iroh QUIC P2P (Room Ticket + Auto Relay + LAN) AND Steam Friends (Valve SDR).
   - 100% native Silksong MenuScreen with full Gamepad support (zero IMGUI).
   - Zero-damage teammate sparring hitboxes (pogo & sword clashes enabled, strictly no PvP damage).
EOF

mkdir -p "${OUT_DIR}"
tar -czf "${ARCHIVE}" -C "${STAGE}" .
rm -rf "${STAGE}"
ls -lh "${ARCHIVE}"
