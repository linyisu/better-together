#!/usr/bin/env bash
# 生成 Linux 客户端发布包（支持 x86_64、ARM64/aarch64，以及双架构合一 Universal 包）
# 用法:
#   ./packaging/package-linux.sh [GAME_DIR]
#   BT_LINUX_ARCH=aarch64 ./packaging/package-linux.sh [GAME_DIR]
#   BT_LINUX_ARCH=universal ./packaging/package-linux.sh [GAME_DIR]
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")/.." && pwd)"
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
GAME_DIR="$(find_silksong_dir "${1:-}" || echo "${SILKSONG_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/Hollow Knight Silksong}")"
REQ_ARCH="${BT_LINUX_ARCH:-auto}"
OUT_DIR="${ROOT_DIR}/dist"

detect_elf_arch() {
    local bin="$1"
    if [ -f "${bin}" ] && command -v od >/dev/null 2>&1; then
        local e_machine
        e_machine="$(od -An -t u2 -j 18 -N 2 "${bin}" 2>/dev/null | tr -d '[:space:]' || true)"
        case "${e_machine}" in
            62)  echo "x86_64"; return 0 ;;
            183) echo "aarch64"; return 0 ;;
        esac
    fi
    echo "unknown"
}

find_so_for_arch() {
    local arch="$1"
    local triple="${arch}-unknown-linux-gnu"
    if [ -f "${ROOT_DIR}/target/${triple}/release/libbetter_together_core.so" ]; then
        echo "${ROOT_DIR}/target/${triple}/release/libbetter_together_core.so"
        return 0
    fi
    if [ -f "${ROOT_DIR}/target/release/libbetter_together_core.so" ]; then
        if [ "$(detect_elf_arch "${ROOT_DIR}/target/release/libbetter_together_core.so")" = "${arch}" ]; then
            echo "${ROOT_DIR}/target/release/libbetter_together_core.so"
            return 0
        fi
    fi
    return 1
}

SO_X64="$(find_so_for_arch x86_64 || true)"
SO_ARM64="$(find_so_for_arch aarch64 || true)"

if [ "${REQ_ARCH}" = "auto" ]; then
    if [ -n "${SO_X64}" ] && [ -n "${SO_ARM64}" ]; then
        MODE="universal"
    elif [ -n "${SO_X64}" ]; then
        MODE="x86_64"
    elif [ -n "${SO_ARM64}" ]; then
        MODE="aarch64"
    else
        echo "❌ 未找到任何已编译的 Linux Release 动态库 (libbetter_together_core.so)。" >&2
        echo "   x86_64: cargo build --release -p bt-ffi" >&2
        echo "   ARM64 : ./scripts/build-linux-arm64.sh" >&2
        exit 1
    fi
else
    MODE="${REQ_ARCH}"
fi

case "${MODE}" in
    x86_64)
        [ -n "${SO_X64}" ] || { echo "❌ 缺少 x86_64 动态库，请先执行 cargo build --release -p bt-ffi" >&2; exit 1; }
        ARCHIVE="${OUT_DIR}/better-together-linux-client.tar.gz"
        STAGE_NAME="better-together-linux"
        ARCH_DESC="Linux x86_64"
        ;;
    aarch64|arm64)
        MODE="aarch64"
        [ -n "${SO_ARM64}" ] || { echo "❌ 缺少 ARM64 动态库，请先执行 ./scripts/build-linux-arm64.sh" >&2; exit 1; }
        ARCHIVE="${OUT_DIR}/better-together-linux-arm64-client.tar.gz"
        STAGE_NAME="better-together-linux-arm64"
        ARCH_DESC="Linux ARM64 (aarch64)"
        ;;
    universal)
        [ -n "${SO_X64}" ] && [ -n "${SO_ARM64}" ] || {
            echo "❌ universal 模式需要同时存在 x86_64 与 aarch64 动态库。" >&2
            exit 1
        }
        ARCHIVE="${OUT_DIR}/better-together-linux-client.tar.gz"
        STAGE_NAME="better-together-linux"
        ARCH_DESC="Linux Universal (x86_64 + ARM64/aarch64)"
        ;;
    *)
        echo "❌ 未知的 BT_LINUX_ARCH='${MODE}'（可选：auto | x86_64 | aarch64 | universal）" >&2
        exit 1
        ;;
esac

STAGE="${OUT_DIR}/stage-${MODE}/${STAGE_NAME}"
rm -rf "${OUT_DIR}/stage-${MODE}"
mkdir -p "${STAGE}/BepInEx/core" "${STAGE}/BepInEx/plugins/BetterTogether"

# 1. Linux Doorstop + BepInEx 5 runtime + 一键自动清理/安装脚本 install.sh
if [ -f "${GAME_DIR}/libdoorstop.so" ]; then
    DOORSTOP_ARCH="$(detect_elf_arch "${GAME_DIR}/libdoorstop.so")"
    if [ "${MODE}" != "aarch64" ] || [ "${DOORSTOP_ARCH}" = "aarch64" ]; then
        cp -f "${GAME_DIR}/libdoorstop.so" "${STAGE}/libdoorstop.so"
    fi
fi
if [ -d "${GAME_DIR}/BepInEx/core" ]; then
    cp -rf "${GAME_DIR}/BepInEx/core/." "${STAGE}/BepInEx/core/"
fi
cp -f "${ROOT_DIR}/packaging/linux/run_bepinex.sh" "${STAGE}/run_bepinex.sh"
cp -f "${ROOT_DIR}/packaging/install-linux.sh" "${STAGE}/install.sh"
chmod +x "${STAGE}/run_bepinex.sh" "${STAGE}/install.sh"

# 2. Rust native core (.so) — 支持单架构与双架构目录 native/{x86_64,aarch64}（顶层使用相对软链避免体积翻倍）
if [ "${MODE}" = "x86_64" ] || [ "${MODE}" = "universal" ]; then
    mkdir -p "${STAGE}/BepInEx/plugins/BetterTogether/native/x86_64"
    cp -f "${SO_X64}" "${STAGE}/BepInEx/plugins/BetterTogether/native/x86_64/libbetter_together_core.so"
    ln -sf "native/x86_64/libbetter_together_core.so" "${STAGE}/BepInEx/plugins/BetterTogether/libbetter_together_core.so"
fi
if [ "${MODE}" = "aarch64" ] || [ "${MODE}" = "universal" ]; then
    mkdir -p "${STAGE}/BepInEx/plugins/BetterTogether/native/aarch64"
    cp -f "${SO_ARM64}" "${STAGE}/BepInEx/plugins/BetterTogether/native/aarch64/libbetter_together_core.so"
    if [ "${MODE}" = "aarch64" ]; then
        ln -sf "native/aarch64/libbetter_together_core.so" "${STAGE}/BepInEx/plugins/BetterTogether/libbetter_together_core.so"
    fi
fi

# 3. C# Managed DLLs (AnyCPU netstandard2.1，x86_64 / ARM64 通用)
cp -f "${ROOT_DIR}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp -f "${ROOT_DIR}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"
cp -f "${ROOT_DIR}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll" "${STAGE}/BepInEx/plugins/BetterTogether/"

cat > "${STAGE}/README-LINUX.txt" <<EOF
Better-Together (Hollow Knight: Silksong) - ${ARCH_DESC} Package
================================================================

【推荐方式：一键自动清理旧版并安装】
解压后在当前目录直接运行：
  ./install.sh
（若游戏安装在特殊位置，可传入路径：./install.sh "/path/to/Hollow Knight Silksong"）
脚本会自动识别游戏可执行文件架构（x86_64 / ARM64，兼容 Box64 / FEX 转译），
自动清除旧版联机 Mod 残留，并将新版文件完整部署进《丝之歌》目录。

【Steam 启动项设置】
在 Steam -> 空洞骑士：丝之歌 -> 属性 -> 通用 -> 启动选项 中填入 install.sh 输出的命令：
  "/path/to/Hollow Knight Silksong/run_bepinex.sh" %command%

【ARM64 Linux 说明】
- 若在 ARM64 Linux 上通过 Box64 / FEX 运行 x86_64 版《丝之歌》，run_bepinex.sh
  会自动按游戏主程序 ELF 架构加载 native/x86_64/libbetter_together_core.so。
- 若在 ARM64 Linux 上运行原生 aarch64 二进制，则会加载 native/aarch64/libbetter_together_core.so
  （需要对应的 aarch64 版 BepInEx libdoorstop.so）。
EOF

mkdir -p "${OUT_DIR}"
tar -czf "${ARCHIVE}" -C "${OUT_DIR}/stage-${MODE}" .
rm -rf "${OUT_DIR}/stage-${MODE}"
echo "📦 已打包 (${ARCH_DESC}):"
ls -lh "${ARCHIVE}"
