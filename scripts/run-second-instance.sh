#!/usr/bin/env bash
# ============================================================================
# Better-Together 本机双开测试启动脚本 (Linux / Wayland / niri / X11)
#
# 彻底解决 Unity 6000 Linux 单实例锁与存档冲突（零拷贝软链目录，仅复制 15KB 启动桩，绝不修改原游戏目录）：
# 1. 零空间镜像目录 (game-dir)：复制 15KB 主程序桩 + 剔除 boot.config 中的 `single-instance=`，
#    彻底绕过 Unity 6000 在可执行文件旁创建的 `unity.lock` 单实例锁！
# 2. 独立 BepInEx/{config,cache,LogOutput.log} 与独立 $XDG_CONFIG_HOME：
#    隔离 2 号窗口的日志、Harmony 缓存及 Unity 存档，绝不触碰主窗口真实存档。
# 3. 独立联机身份 (Hornet-2 + 青色斗篷 CloakHueShift=0.55 + 默认直连 127.0.0.1:27102)
#    并设置 BT_DISABLE_STEAM=1 避免与主窗口争抢同一个 Steam 账号会话。
# 4. BT_RUN_IN_BACKGROUND=1：在 niri 分屏切换焦点时双窗口均保持满帧运行。
#
# 用法:
#   ./scripts/run-second-instance.sh [--no-gamepad] ["/path/to/Hollow Knight Silksong"]
# ============================================================================
set -euo pipefail

NO_GAMEPAD=0
CUSTOM_GAME_DIR=""

for arg in "$@"; do
    case "$arg" in
        --no-gamepad)
            NO_GAMEPAD=1
            ;;
        *)
            CUSTOM_GAME_DIR="$arg"
            ;;
    esac
done

GAME_BIN_NAME="Hollow Knight Silksong"

find_silksong_dir() {
    if [ -n "${CUSTOM_GAME_DIR}" ] && [ -d "${CUSTOM_GAME_DIR}" ]; then
        (cd "${CUSTOM_GAME_DIR}" && pwd)
        return 0
    fi
    if [ -n "${SILKSONG_GAME_DIR:-}" ] && [ -d "${SILKSONG_GAME_DIR}" ]; then
        (cd "${SILKSONG_GAME_DIR}" && pwd)
        return 0
    fi
    for root in "$HOME/.local/share/Steam" "$HOME/.steam/steam" "$HOME/.steam/root" "$HOME/Steam" "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam"; do
        if [ -f "${root}/steamapps/common/${GAME_BIN_NAME}/${GAME_BIN_NAME}" ]; then
            (cd "${root}/steamapps/common/${GAME_BIN_NAME}" && pwd)
            return 0
        fi
        local vdf="${root}/steamapps/libraryfolders.vdf"
        if [ -f "${vdf}" ]; then
            while IFS= read -r lib_path; do
                [ -z "${lib_path}" ] && continue
                if [ -f "${lib_path}/steamapps/common/${GAME_BIN_NAME}/${GAME_BIN_NAME}" ]; then
                    (cd "${lib_path}/steamapps/common/${GAME_BIN_NAME}" && pwd)
                    return 0
                fi
            done < <(grep -E '"path"' "${vdf}" | sed -E 's/.*"path"[[:space:]]+"([^"]+)".*/\1/' | sed 's/\\\\/\//g')
        fi
    done
    return 1
}

if ! GAME_DIR="$(find_silksong_dir)"; then
    echo "❌ 未找到《空洞骑士：丝之歌》安装目录，请传入路径参数。" >&2
    exit 1
fi

if [ ! -x "${GAME_DIR}/run_bepinex.sh" ]; then
    echo "❌ 未找到 ${GAME_DIR}/run_bepinex.sh，请先运行 ./packaging/install-linux.sh 安装 Mod。" >&2
    exit 1
fi

SANDBOX_ROOT="${HOME}/.local/share/better-together-dev/instance-2"
SANDBOX_TMP="/tmp/bt-silksong-inst2-${USER:-local}"
SANDBOX_CONFIG="${SANDBOX_ROOT}/xdg-config"
MIRROR_DIR="${SANDBOX_ROOT}/game-dir"
MIRROR_DATA="${MIRROR_DIR}/${GAME_BIN_NAME}_Data"
BT_CFG="${MIRROR_DIR}/BepInEx/config/com.bettertogether.silksong.cfg"
UNITY_LOG="${SANDBOX_ROOT}/Player-inst2.log"

mkdir -p "${SANDBOX_ROOT}" "${SANDBOX_TMP}" "${SANDBOX_CONFIG}" \
         "${MIRROR_DATA}" "${MIRROR_DIR}/BepInEx/config" "${MIRROR_DIR}/BepInEx/cache"

# 1. 构建零空间镜像目录（复制 15KB ELF 启动桩使 /proc/self/exe 指向镜像目录，其余大文件全部软链）
cp -f "${GAME_DIR}/${GAME_BIN_NAME}" "${MIRROR_DIR}/${GAME_BIN_NAME}"
cp -f "${GAME_DIR}/run_bepinex.sh" "${MIRROR_DIR}/run_bepinex.sh"
chmod +x "${MIRROR_DIR}/${GAME_BIN_NAME}" "${MIRROR_DIR}/run_bepinex.sh"

for so_file in UnityPlayer.so libdoorstop.so libdecor-0.so.0 libdecor-cairo.so; do
    if [ -e "${GAME_DIR}/${so_file}" ]; then
        ln -sfn "${GAME_DIR}/${so_file}" "${MIRROR_DIR}/${so_file}"
    fi
done

# 写入 steam_appid.txt 防止脱离 Steam 启动器直跑时触发 SteamAPI_RestartAppIfNecessary 秒退
echo "1030300" > "${MIRROR_DIR}/steam_appid.txt"

# 软链 Data 下除 boot.config 外的全部资源目录，并生成去掉 `single-instance=` 的独立 boot.config
for entry in "${GAME_DIR}/${GAME_BIN_NAME}_Data"/*; do
    base="$(basename "${entry}")"
    if [ "${base}" = "boot.config" ]; then
        grep -v '^single-instance' "${entry}" > "${MIRROR_DATA}/boot.config" || true
    else
        ln -sfn "${entry}" "${MIRROR_DATA}/${base}"
    fi
done

# 拷贝 BepInEx core，软链 plugins，保留独立的 config / cache / LogOutput.log
rm -rf "${MIRROR_DIR}/BepInEx/core" "${MIRROR_DIR}/BepInEx/LogOutput.log" "${MIRROR_DIR}"/preloader_*.log "${MIRROR_DIR}"/mono_crash.*
cp -rf "${GAME_DIR}/BepInEx/core" "${MIRROR_DIR}/BepInEx/core"
ln -sfn "${GAME_DIR}/BepInEx/plugins" "${MIRROR_DIR}/BepInEx/plugins"
if [ -d "${GAME_DIR}/BepInEx/patchers" ]; then
    ln -sfn "${GAME_DIR}/BepInEx/patchers" "${MIRROR_DIR}/BepInEx/patchers"
fi

# 写入 BepInEx.cfg 并强制开启 ForceBepInExTTYDriver = true（修复从交互式终端 PTY 启动时 Mono TermInfoDriver CStreamWriter InvalidCastException）
BEP_CFG="${MIRROR_DIR}/BepInEx/config/BepInEx.cfg"
if [ -f "${GAME_DIR}/BepInEx/config/BepInEx.cfg" ]; then
    sed 's/^ForceBepInExTTYDriver = false/ForceBepInExTTYDriver = true/' \
        "${GAME_DIR}/BepInEx/config/BepInEx.cfg" > "${BEP_CFG}"
else
    cat > "${BEP_CFG}" <<EOF
[Logging.Console]
Enabled = false
ForceBepInExTTYDriver = true
[Logging.Disk]
Enabled = true
EOF
fi

# 2. 首次运行时同步一份按键 prefs（绝不复制任何 .dat 存档文件），并将副窗口默认设为窗口化 1280x720
REAL_UNITY_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/unity3d/Team Cherry/Hollow Knight Silksong"
SANDBOX_UNITY_DIR="${SANDBOX_CONFIG}/unity3d/Team Cherry/Hollow Knight Silksong"
if [ ! -f "${SANDBOX_UNITY_DIR}/prefs" ] && [ -f "${REAL_UNITY_DIR}/prefs" ]; then
    mkdir -p "${SANDBOX_UNITY_DIR}"
    cp -f "${REAL_UNITY_DIR}/prefs" "${SANDBOX_UNITY_DIR}/prefs"
fi

# 3. 首次生成 2 号实例专属联机配置（Hornet-2 + 青色斗篷 + 默认局域网直连 127.0.0.1:27102）
if [ ! -f "${BT_CFG}" ]; then
    OLD_CFG="${SANDBOX_ROOT}/com.bettertogether.silksong.cfg"
    if [ -f "${OLD_CFG}" ]; then
        cp -f "${OLD_CFG}" "${BT_CFG}"
    else
        UUID2="$(cat /proc/sys/kernel/random/uuid 2>/dev/null | tr -d '-' || date +%s%N)"
        cat > "${BT_CFG}" <<EOF
[General]
PlayerName = Hornet-2
PersistentPlayerUuid = ${UUID2}
DefaultRoomName = LocalTest

[Network]
LastDirectIp = 127.0.0.1:27102
PreferredBackend = DirectLan

[UI]
CloakHueShift = 0.55
EOF
    fi
elif grep -q '^CloakHueShift = 0$' "${BT_CFG}" 2>/dev/null && grep -q '^CloakHueShift = 0\.55$' "${BT_CFG}" 2>/dev/null; then
    # 自动修正早期写入到 [Gameplay] 而未生效的默认 0.55 青色斗篷偏移
    sed -i 's/^CloakHueShift = 0$/CloakHueShift = 0.55/' "${BT_CFG}"
fi

export TEMP="${SANDBOX_TMP}"
export TMP="${SANDBOX_TMP}"
export TMPDIR="${SANDBOX_TMP}"
export TERM="dumb"
export vblank_mode="0"
export __GL_SYNC_TO_VBLANK="0"
export XDG_CONFIG_HOME="${SANDBOX_CONFIG}"
export BT_CONFIG_FILE="${BT_CFG}"
export BT_DISABLE_STEAM="1"
export BT_RUN_IN_BACKGROUND="1"
export SteamAppId="1030300"
export SteamGameId="1030300"

if [ "${NO_GAMEPAD}" -eq 1 ]; then
    export SDL_JOYSTICK_DEVICE="/dev/null"
    export SDL_GAMECONTROLLERCONFIG=""
fi

echo "============================================================"
echo " 🚀 启动《丝之歌》本地 2 号测试实例 (Hornet-2)"
echo " • 镜像运行目录: ${MIRROR_DIR}"
echo " • 独立日志    : ${MIRROR_DIR}/BepInEx/LogOutput.log"
echo " • 连接方法    : 2 号窗口主菜单 -> 联机 -> 局域网直连 -> 连接 (127.0.0.1:27102)"
echo "============================================================"

exec "${MIRROR_DIR}/run_bepinex.sh" \
    -screen-fullscreen 0 \
    -screen-width 1280 \
    -screen-height 720 \
    -logfile "${UNITY_LOG}" \
    </dev/null >"${SANDBOX_ROOT}/stdout-inst2.log" 2>&1
