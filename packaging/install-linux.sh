#!/usr/bin/env bash
# Better-Together 一键清理旧版并安装新版脚本 (支持 Linux x86_64 / ARM64(aarch64) / Box64 / FEX)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
GAME_BIN_NAME="Hollow Knight Silksong"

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

host_arch() {
    case "$(uname -m)" in
        x86_64|amd64)  echo "x86_64" ;;
        aarch64|arm64) echo "aarch64" ;;
        *)             uname -m ;;
    esac
}

# Atomically copy-and-replace a single file (safe when destination already exists,
# is read-only, is a symlink pointing to src, or is currently mmap'd / busy).
replace_file() {
    local src="$1"
    local dst="$2"
    local mode="${3:-}"
    mkdir -p "$(dirname "${dst}")"
    local tmp="${dst}.bt_tmp.$$"
    cp -L "${src}" "${tmp}"
    if [ -n "${mode}" ]; then
        chmod "${mode}" "${tmp}"
    fi
    mv -f "${tmp}" "${dst}"
}

# Recursively replace all files (and symlinks) from src_dir into dst_dir atomically.
replace_dir_files() {
    local src_dir="$1"
    local dst_dir="$2"
    mkdir -p "${dst_dir}"
    while IFS= read -r -d '' rel; do
        rel="${rel#./}"
        replace_file "${src_dir}/${rel}" "${dst_dir}/${rel}"
    done < <(cd "${src_dir}" && find . -mindepth 1 \( -type f -o -type l \) -print0)
}

# ---------------------------------------------------------------------------
# 1. 自动定位《空洞骑士：丝之歌》安装目录（支持自定义参数、环境变量、Steam 多库目录及 Flatpak）
# ---------------------------------------------------------------------------
find_silksong_dir() {
    if [ "${1:-}" != "" ] && [ -d "$1" ]; then
        cd "$1" && pwd
        return 0
    fi

    if [ "${SILKSONG_GAME_DIR:-}" != "" ] && [ -d "${SILKSONG_GAME_DIR}" ]; then
        cd "${SILKSONG_GAME_DIR}" && pwd
        return 0
    fi

    local steam_roots=(
        "$HOME/.local/share/Steam"
        "$HOME/.steam/steam"
        "$HOME/.steam/root"
        "$HOME/Steam"
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"
    )

    for root in "${steam_roots[@]}"; do
        local candidate="${root}/steamapps/common/${GAME_BIN_NAME}"
        if [ -f "${candidate}/${GAME_BIN_NAME}" ]; then
            cd "${candidate}" && pwd
            return 0
        fi

        local vdf="${root}/steamapps/libraryfolders.vdf"
        if [ -f "${vdf}" ]; then
            while IFS= read -r lib_path; do
                [ -z "${lib_path}" ] && continue
                local ext_candidate="${lib_path}/steamapps/common/${GAME_BIN_NAME}"
                if [ -f "${ext_candidate}/${GAME_BIN_NAME}" ]; then
                    cd "${ext_candidate}" && pwd
                    return 0
                fi
            done < <(grep -E '"path"' "${vdf}" | sed -E 's/.*"path"[[:space:]]+"([^"]+)".*/\1/' | sed 's/\\\\/\//g')
        fi
    done

    return 1
}

if ! GAME_DIR="$(find_silksong_dir "${1:-}")"; then
    echo "❌ 未能自动找到《空洞骑士：丝之歌》安装目录。" >&2
    echo "用法: $0 \"/path/to/Hollow Knight Silksong\"" >&2
    exit 1
fi

GAME_BIN="${GAME_DIR}/${GAME_BIN_NAME}"
if [ ! -f "${GAME_BIN}" ]; then
    echo "❌ 指定目录中未找到 Linux 原生可执行文件 '${GAME_BIN_NAME}': ${GAME_DIR}" >&2
    exit 1
fi

HOST_ARCH="$(host_arch)"
GAME_ARCH="$(detect_elf_arch "${GAME_BIN}")"
if [ "${GAME_ARCH}" = "unknown" ]; then
    GAME_ARCH="${HOST_ARCH}"
fi

# ---------------------------------------------------------------------------
# 2. 判断当前运行来源：解压后的发布包目录 vs 源码仓库目录
# ---------------------------------------------------------------------------
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." 2>/dev/null && pwd || true)"
SRC_NATIVE_X64=""
SRC_NATIVE_ARM64=""

if [ -d "${SCRIPT_DIR}/BepInEx/plugins/BetterTogether" ] && [ -f "${SCRIPT_DIR}/run_bepinex.sh" ]; then
    SRC_MODE="package"
    SRC_DOORSTOP="${SCRIPT_DIR}/libdoorstop.so"
    SRC_LAUNCHER="${SCRIPT_DIR}/run_bepinex.sh"
    SRC_BEPINEX_CORE="${SCRIPT_DIR}/BepInEx/core"
    SRC_PLUGIN_DIR="${SCRIPT_DIR}/BepInEx/plugins/BetterTogether"
elif [ -f "${REPO_ROOT}/Cargo.toml" ] && [ -d "${REPO_ROOT}/csharp/BetterTogether.UI" ]; then
    SRC_MODE="repo"
    SRC_LAUNCHER="${REPO_ROOT}/packaging/linux/run_bepinex.sh"
    SRC_CS_NATIVE="${REPO_ROOT}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll"
    SRC_CS_BRIDGE="${REPO_ROOT}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll"
    SRC_CS_UI="${REPO_ROOT}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll"

    # 定位各架构的 Rust 原生动态库
    if [ -f "${REPO_ROOT}/target/x86_64-unknown-linux-gnu/release/libbetter_together_core.so" ]; then
        SRC_NATIVE_X64="${REPO_ROOT}/target/x86_64-unknown-linux-gnu/release/libbetter_together_core.so"
    elif [ -f "${REPO_ROOT}/target/release/libbetter_together_core.so" ] && [ "$(detect_elf_arch "${REPO_ROOT}/target/release/libbetter_together_core.so")" = "x86_64" ]; then
        SRC_NATIVE_X64="${REPO_ROOT}/target/release/libbetter_together_core.so"
    fi

    if [ -f "${REPO_ROOT}/target/aarch64-unknown-linux-gnu/release/libbetter_together_core.so" ]; then
        SRC_NATIVE_ARM64="${REPO_ROOT}/target/aarch64-unknown-linux-gnu/release/libbetter_together_core.so"
    elif [ -f "${REPO_ROOT}/target/release/libbetter_together_core.so" ] && [ "$(detect_elf_arch "${REPO_ROOT}/target/release/libbetter_together_core.so")" = "aarch64" ]; then
        SRC_NATIVE_ARM64="${REPO_ROOT}/target/release/libbetter_together_core.so"
    fi

    if [ "${GAME_ARCH}" = "aarch64" ]; then
        SRC_NATIVE_PRIMARY="${SRC_NATIVE_ARM64}"
    else
        SRC_NATIVE_PRIMARY="${SRC_NATIVE_X64}"
    fi

    for f in "${SRC_NATIVE_PRIMARY}" "${SRC_CS_NATIVE}" "${SRC_CS_BRIDGE}" "${SRC_CS_UI}"; do
        if [ -z "$f" ] || [ ! -f "$f" ]; then
            echo "❌ 缺少目标架构 (${GAME_ARCH}) 的构建产物: ${f:-libbetter_together_core.so}" >&2
            if [ "${GAME_ARCH}" = "aarch64" ]; then
                echo "请先运行 ./scripts/build-linux-arm64.sh 编译 ARM64 动态库。" >&2
            else
                echo "请先运行 ./scripts/build-and-install.sh 进行完整编译。" >&2
            fi
            exit 1
        fi
    done
else
    echo "❌ 无法识别安装源目录（既不是解压后的发布包，也不是源码仓库）。" >&2
    exit 1
fi

echo "============================================================"
echo " Better-Together 自动清理旧版 & 部署安装脚本"
echo " 主机架构: ${HOST_ARCH} | 游戏可执行文件架构: ${GAME_ARCH}"
echo " 目标游戏目录: ${GAME_DIR}"
echo "============================================================"

# ---------------------------------------------------------------------------
# 3. 自动清理所有旧版联机 Mod、残留 DLL 与冲突的 Windows Proton 注入文件
# ---------------------------------------------------------------------------
echo "🧹 [1/3] 清理旧版联机 Mod 与残留文件..."

OLD_PATHS=(
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.Mod.dll"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.Protocol.dll"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.ServerCore.dll"
    "${GAME_DIR}/BepInEx/config/com.silksongcoop.linux.cfg"
    "${GAME_DIR}/BepInEx/config/SilksongCoop.cfg"
    "${GAME_DIR}/BepInEx/plugins/XvX"
    "${GAME_DIR}/BepInEx/plugins/SilksongMultiplayer"
    "${GAME_DIR}/BepInEx/plugins/SilksongMultiplayer.dll"
    "${GAME_DIR}/BepInEx/plugins/BetterTogether"
    "${GAME_DIR}/winhttp.dll"
    "${GAME_DIR}/doorstop_config.ini"
    "${GAME_DIR}/.doorstop_version"
)

removed_count=0
for p in "${OLD_PATHS[@]}"; do
    if [ -e "$p" ] || [ -L "$p" ]; then
        rm -rf "$p"
        echo "   已移除旧文件: ${p#${GAME_DIR}/}"
        removed_count=$((removed_count + 1))
    fi
done

if [ "${removed_count}" -eq 0 ]; then
    echo "   未发现旧版残留。"
fi

# ---------------------------------------------------------------------------
# 4. 部署新版 Doorstop、BepInEx 核心与 Better-Together 插件文件
# ---------------------------------------------------------------------------
echo "📦 [2/3] 写入新版 Better-Together 文件..."

DST_PLUGIN_DIR="${GAME_DIR}/BepInEx/plugins/BetterTogether"
mkdir -p "${GAME_DIR}/BepInEx/core" "${DST_PLUGIN_DIR}"

if [ "${SRC_MODE}" = "package" ]; then
    if [ -f "${SRC_DOORSTOP}" ]; then
        replace_file "${SRC_DOORSTOP}" "${GAME_DIR}/libdoorstop.so" "+x"
    fi
    if [ -d "${SRC_BEPINEX_CORE}" ]; then
        replace_dir_files "${SRC_BEPINEX_CORE}" "${GAME_DIR}/BepInEx/core"
    fi
    replace_dir_files "${SRC_PLUGIN_DIR}" "${DST_PLUGIN_DIR}"

    # 若是多架构包，确保顶层 libbetter_together_core.so 同步指向当前游戏架构版本（原子替换，避免同名软链冲突）
    if [ -f "${DST_PLUGIN_DIR}/native/${GAME_ARCH}/libbetter_together_core.so" ]; then
        replace_file "${DST_PLUGIN_DIR}/native/${GAME_ARCH}/libbetter_together_core.so" \
                     "${DST_PLUGIN_DIR}/libbetter_together_core.so" "+x"
    fi
else
    replace_file "${SRC_NATIVE_PRIMARY}" "${DST_PLUGIN_DIR}/libbetter_together_core.so" "+x"
    if [ -n "${SRC_NATIVE_X64}" ]; then
        replace_file "${SRC_NATIVE_X64}" "${DST_PLUGIN_DIR}/native/x86_64/libbetter_together_core.so" "+x"
    fi
    if [ -n "${SRC_NATIVE_ARM64}" ]; then
        replace_file "${SRC_NATIVE_ARM64}" "${DST_PLUGIN_DIR}/native/aarch64/libbetter_together_core.so" "+x"
    fi
    replace_file "${SRC_CS_NATIVE}" "${DST_PLUGIN_DIR}/BetterTogether.Native.dll"
    replace_file "${SRC_CS_BRIDGE}" "${DST_PLUGIN_DIR}/BetterTogether.Bridge.dll"
    replace_file "${SRC_CS_UI}" "${DST_PLUGIN_DIR}/BetterTogether.UI.dll"
fi

replace_file "${SRC_LAUNCHER}" "${GAME_DIR}/run_bepinex.sh" "+x"
find "${DST_PLUGIN_DIR}" -name 'libbetter_together_core.so' -exec chmod +x {} +

if [ -f "${GAME_DIR}/libdoorstop.so" ]; then
    chmod +x "${GAME_DIR}/libdoorstop.so"
    DOORSTOP_ARCH="$(detect_elf_arch "${GAME_DIR}/libdoorstop.so")"
    if [ "${DOORSTOP_ARCH}" != "unknown" ] && [ "${DOORSTOP_ARCH}" != "${GAME_ARCH}" ]; then
        echo "⚠️  警告：libdoorstop.so 架构 (${DOORSTOP_ARCH}) 与游戏可执行文件架构 (${GAME_ARCH}) 不一致！" >&2
        echo "    请替换为对应 ${GAME_ARCH} 架构的 BepInEx 5 Linux libdoorstop.so。" >&2
    fi
else
    echo "⚠️  警告：游戏目录缺少 libdoorstop.so / BepInEx 核心，请先安装对应 ${GAME_ARCH} 的 BepInEx 5 Linux 原生版。" >&2
fi

SO_ARCH="$(detect_elf_arch "${DST_PLUGIN_DIR}/libbetter_together_core.so")"
if [ "${SO_ARCH}" != "unknown" ] && [ "${SO_ARCH}" != "${GAME_ARCH}" ]; then
    echo "⚠️  警告：libbetter_together_core.so 架构 (${SO_ARCH}) 与游戏可执行文件架构 (${GAME_ARCH}) 不一致！" >&2
fi

# ---------------------------------------------------------------------------
# 5. 校验安装结果并打印 Steam 启动项
# ---------------------------------------------------------------------------
echo "✅ [3/3] 校验已安装文件 (目标架构: ${GAME_ARCH}, native .so: ${SO_ARCH}):"
ls -lh "${DST_PLUGIN_DIR}/"

echo ""
echo "🎉 安装完成！请确保 Steam 启动选项（属性 -> 通用 -> 启动选项）设置为："
echo "   \"${GAME_DIR}/run_bepinex.sh\" %command%"
