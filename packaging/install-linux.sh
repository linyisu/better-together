#!/usr/bin/env bash
# Better-Together 一键清理旧版并安装新版脚本 (支持从解压包运行或从源码仓库运行)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
GAME_BIN_NAME="Hollow Knight Silksong"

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

        # 解析 libraryfolders.vdf 查找其他硬盘挂载的 Steam 库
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

if [ ! -f "${GAME_DIR}/${GAME_BIN_NAME}" ]; then
    echo "❌ 指定目录中未找到 Linux 原生可执行文件 '${GAME_BIN_NAME}': ${GAME_DIR}" >&2
    exit 1
fi

# ---------------------------------------------------------------------------
# 2. 判断当前运行来源：解压后的发布包目录 vs 源码仓库目录
# ---------------------------------------------------------------------------
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." 2>/dev/null && pwd || true)"

if [ -d "${SCRIPT_DIR}/BepInEx/plugins/BetterTogether" ] && [ -f "${SCRIPT_DIR}/run_bepinex.sh" ]; then
    # 模式 A：从解压后的发布包根目录运行 (./install.sh)
    SRC_MODE="package"
    SRC_DOORSTOP="${SCRIPT_DIR}/libdoorstop.so"
    SRC_LAUNCHER="${SCRIPT_DIR}/run_bepinex.sh"
    SRC_BEPINEX_CORE="${SCRIPT_DIR}/BepInEx/core"
    SRC_PLUGIN_DIR="${SCRIPT_DIR}/BepInEx/plugins/BetterTogether"
elif [ -f "${REPO_ROOT}/Cargo.toml" ] && [ -d "${REPO_ROOT}/csharp/BetterTogether.UI" ]; then
    # 模式 B：从源码仓库运行 (./packaging/install-linux.sh)
    SRC_MODE="repo"
    SRC_DOORSTOP="${GAME_DIR}/libdoorstop.so"
    SRC_LAUNCHER="${REPO_ROOT}/packaging/linux/run_bepinex.sh"
    SRC_BEPINEX_CORE=""
    SRC_NATIVE_SO="${REPO_ROOT}/target/release/libbetter_together_core.so"
    SRC_CS_NATIVE="${REPO_ROOT}/csharp/BetterTogether.Native/bin/Release/netstandard2.1/BetterTogether.Native.dll"
    SRC_CS_BRIDGE="${REPO_ROOT}/csharp/BetterTogether.Bridge/bin/Release/netstandard2.1/BetterTogether.Bridge.dll"
    SRC_CS_UI="${REPO_ROOT}/csharp/BetterTogether.UI/bin/Release/netstandard2.1/BetterTogether.UI.dll"

    for f in "${SRC_NATIVE_SO}" "${SRC_CS_NATIVE}" "${SRC_CS_BRIDGE}" "${SRC_CS_UI}"; do
        if [ ! -f "$f" ]; then
            echo "❌ 缺少构建产物: $f" >&2
            echo "请先运行 ./scripts/build-and-install.sh 进行完整编译。" >&2
            exit 1
        fi
    done
else
    echo "❌ 无法识别安装源目录（既不是解压后的发布包，也不是源码仓库）。" >&2
    exit 1
fi

echo "============================================================"
echo " Better-Together 自动清理旧版 & 部署安装脚本"
echo " 目标游戏目录: ${GAME_DIR}"
echo "============================================================"

# ---------------------------------------------------------------------------
# 3. 自动清理所有旧版联机 Mod、残留 DLL 与冲突的 Windows Proton 注入文件
# ---------------------------------------------------------------------------
echo "🧹 [1/3] 清理旧版联机 Mod 与残留文件..."

OLD_PATHS=(
    # 旧版原型 SilksongCoop
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.Mod.dll"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.Protocol.dll"
    "${GAME_DIR}/BepInEx/plugins/SilksongCoop.ServerCore.dll"
    "${GAME_DIR}/BepInEx/config/com.silksongcoop.linux.cfg"
    "${GAME_DIR}/BepInEx/config/SilksongCoop.cfg"
    # Nexus 原版 Steam 联机 Mod (XvX / SilksongMultiplayer)
    "${GAME_DIR}/BepInEx/plugins/XvX"
    "${GAME_DIR}/BepInEx/plugins/SilksongMultiplayer"
    "${GAME_DIR}/BepInEx/plugins/SilksongMultiplayer.dll"
    # 旧版 Better-Together 二进制（保留玩家自己的配置文件 com.bettertogether.silksong.cfg）
    "${GAME_DIR}/BepInEx/plugins/BetterTogether"
    # Windows Proton Doorstop 残留（避免与 Linux 原生 libdoorstop.so 混杂）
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

mkdir -p "${GAME_DIR}/BepInEx/core" "${GAME_DIR}/BepInEx/plugins/BetterTogether"

if [ "${SRC_MODE}" = "package" ]; then
    cp -f "${SRC_DOORSTOP}" "${GAME_DIR}/libdoorstop.so"
    cp -rf "${SRC_BEPINEX_CORE}/." "${GAME_DIR}/BepInEx/core/"
    cp -rf "${SRC_PLUGIN_DIR}/." "${GAME_DIR}/BepInEx/plugins/BetterTogether/"
else
    cp -f "${SRC_NATIVE_SO}" "${GAME_DIR}/BepInEx/plugins/BetterTogether/"
    cp -f "${SRC_CS_NATIVE}" "${GAME_DIR}/BepInEx/plugins/BetterTogether/"
    cp -f "${SRC_CS_BRIDGE}" "${GAME_DIR}/BepInEx/plugins/BetterTogether/"
    cp -f "${SRC_CS_UI}" "${GAME_DIR}/BepInEx/plugins/BetterTogether/"
fi

cp -f "${SRC_LAUNCHER}" "${GAME_DIR}/run_bepinex.sh"
chmod +x "${GAME_DIR}/run_bepinex.sh" "${GAME_DIR}/libdoorstop.so" \
         "${GAME_DIR}/BepInEx/plugins/BetterTogether/libbetter_together_core.so"

# ---------------------------------------------------------------------------
# 5. 校验安装结果并打印 Steam 启动项
# ---------------------------------------------------------------------------
echo "✅ [3/3] 校验已安装文件:"
ls -lh "${GAME_DIR}/BepInEx/plugins/BetterTogether/"

echo ""
echo "🎉 安装完成！请确保 Steam 启动选项（属性 -> 通用 -> 启动选项）设置为："
echo "   \"${GAME_DIR}/run_bepinex.sh\" %command%"
