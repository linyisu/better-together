#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
GAME_DIR="${SILKSONG_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/Hollow Knight Silksong}"
OUT_DIR="${ROOT_DIR}/dist"
STAGE="${OUT_DIR}/stage-linux/better-together-linux"
ARCHIVE="${OUT_DIR}/better-together-linux-client.tar.gz"

rm -rf "${OUT_DIR}/stage-linux"
mkdir -p "${STAGE}/BepInEx/core" "${STAGE}/BepInEx/plugins/BetterTogether"

# 1. Linux Doorstop + BepInEx 5 runtime + 一键自动清理/安装脚本 install.sh
cp "${GAME_DIR}/libdoorstop.so" "${STAGE}/libdoorstop.so"
cp -r "${GAME_DIR}/BepInEx/core/." "${STAGE}/BepInEx/core/"
cp "${ROOT_DIR}/packaging/linux/run_bepinex.sh" "${STAGE}/run_bepinex.sh"
cp "${ROOT_DIR}/packaging/install-linux.sh" "${STAGE}/install.sh"
chmod +x "${STAGE}/run_bepinex.sh" "${STAGE}/install.sh"

# 2. Rust native core (.so) + C# Bridge / Native / UI DLLs
cp "${ROOT_DIR}/target/release/libbetter_together_core.so" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp "${ROOT_DIR}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"

cat > "${STAGE}/README-LINUX.txt" <<'EOF'
Better-Together (Hollow Knight: Silksong) - Native Linux Package
================================================================

【推荐方式：一键自动清理旧版并安装】
解压后在当前目录直接运行：
  ./install.sh
（若游戏安装在特殊位置，可传入路径：./install.sh "/path/to/Hollow Knight Silksong"）
脚本会自动清除旧版联机 Mod 残留，并将新版文件完整部署进《丝之歌》目录。

【Steam 启动项设置】
在 Steam -> 空洞骑士：丝之歌 -> 属性 -> 通用 -> 启动选项 中填入 install.sh 输出的命令：
  "/path/to/Hollow Knight Silksong/run_bepinex.sh" %command%
EOF

mkdir -p "${OUT_DIR}"
tar -czf "${ARCHIVE}" -C "${OUT_DIR}/stage-linux" .
rm -rf "${OUT_DIR}/stage-linux"
ls -lh "${ARCHIVE}"
