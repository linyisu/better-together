#!/usr/bin/env bash
# 开发者一键编译（Rust + C#）、清理旧版、自动部署进《丝之歌》目录并重打发布包
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GAME_BIN_NAME="${SILKSONG_BIN_NAME:-Hollow Knight Silksong}"

find_silksong_dir() {
    if [ "${1:-}" != "" ] && [ -d "$1" ]; then (cd "$1" && pwd); return 0; fi
    if [ "${SILKSONG_GAME_DIR:-}" != "" ] && [ -d "${SILKSONG_GAME_DIR}" ]; then (cd "${SILKSONG_GAME_DIR}" && pwd); return 0; fi
    for root in "$HOME/.local/share/Steam" "$HOME/.steam/steam" "$HOME/.steam/root" "$HOME/Steam" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"; do
        [ -f "${root}/steamapps/common/${GAME_BIN_NAME}/${GAME_BIN_NAME}" ] && { (cd "${root}/steamapps/common/${GAME_BIN_NAME}" && pwd); return 0; }
        local vdf="${root}/steamapps/libraryfolders.vdf"
        if [ -f "${vdf}" ]; then
            while IFS= read -r lib_path; do
                [ -z "${lib_path}" ] && continue
                [ -f "${lib_path}/steamapps/common/${GAME_BIN_NAME}/${GAME_BIN_NAME}" ] && { (cd "${lib_path}/steamapps/common/${GAME_BIN_NAME}" && pwd); return 0; }
            done < <(grep -E '"path"' "${vdf}" | sed -E 's/.*"path"[[:space:]]+"([^"]+)".*/\1/' | sed 's/\\\\/\//g')
        fi
    done
    return 1
}

GAME_DIR="$(find_silksong_dir "${1:-}" || true)"
if [ -z "${GAME_DIR}" ]; then
    echo "❌ 未能自动找到《空洞骑士：丝之歌》安装目录，请传入路径参数或设置 SILKSONG_GAME_DIR。" >&2
    exit 1
fi
export SILKSONG_GAME_DIR="${GAME_DIR}"

echo "=== [1/4] 编译 Rust 核心动态库 (bt-ffi release) ==="
(cd "${REPO_ROOT}" && cargo build --release -p bt-ffi)
if [ "${BUILD_ARM64:-auto}" != "0" ]; then
    if [ "$(uname -m)" != "aarch64" ] && { command -v aarch64-linux-gnu-gcc >/dev/null 2>&1 || { command -v cargo-zigbuild >/dev/null 2>&1 && command -v zig >/dev/null 2>&1; }; }; then
        echo "=== [1b/4] 检测到 ARM64 交叉工具链，同步编译 aarch64 动态库 ==="
        "${REPO_ROOT}/scripts/build-linux-arm64.sh"
    fi
fi

echo "=== [2/4] 编译 C# 桥接层与原版菜单 UI (Release) ==="
dotnet build "${REPO_ROOT}/csharp/BetterTogether.UI/BetterTogether.UI.csproj" -c Release -p:SilksongGameDir="${GAME_DIR}"

echo "=== [3/4] 自动清理旧版并安装至《丝之歌》目录 ==="
"${REPO_ROOT}/packaging/install-linux.sh" "${GAME_DIR}"

echo "=== [4/4] 生成包含自动安装脚本的 Linux 客户端压缩包 ==="
"${REPO_ROOT}/packaging/package-linux.sh" "${GAME_DIR}"
