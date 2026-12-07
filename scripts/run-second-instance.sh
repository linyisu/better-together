#!/usr/bin/env bash
# ============================================================================
# Better-Together 本机双开测试启动脚本 (Linux / Wayland / niri / X11)
#
# 解决了 Unity Linux 单机单实例锁与存档冲突的 4 个底层限制，无需修改任何游戏原文件：
# 1. 独立 $TEMP 目录：绕过 boot.config 中 `single-instance=` 在 /tmp 下的文件锁
# 2. 独立 $XDG_CONFIG_HOME：隔离第二个窗口的 Unity 存档与 prefs，绝不触碰主号真实存档
# 3. 独立 $BT_CONFIG_FILE + BT_DISABLE_STEAM=1：拥有独立昵称(Hornet-2)、独立 UUID、
#    青色斗篷(CloakHueShift=0.55) 与默认直连地址 127.0.0.1:27102，不与主窗口争抢同一个 Steam IPC
# 4. BT_RUN_IN_BACKGROUND=1：双窗口并排切换焦点时双方均保持满帧运行，不掉到 1.5 FPS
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

LAUNCHER="${GAME_DIR}/run_bepinex.sh"
if [ ! -x "${LAUNCHER}" ]; then
    echo "❌ 未找到 ${LAUNCHER}，请先运行 ./packaging/install-linux.sh 安装 Mod。" >&2
    exit 1
fi

SANDBOX_ROOT="${HOME}/.local/share/better-together-dev/instance-2"
SANDBOX_TMP="/tmp/bt-silksong-inst2-${USER:-local}"
SANDBOX_CONFIG="${SANDBOX_ROOT}/xdg-config"
BT_CFG="${SANDBOX_ROOT}/com.bettertogether.silksong.cfg"
UNITY_LOG="${SANDBOX_ROOT}/Player-inst2.log"

mkdir -p "${SANDBOX_ROOT}" "${SANDBOX_TMP}" "${SANDBOX_CONFIG}"

# 首次运行时自动同步一份真实窗口的按键/画质 prefs（不复制任何 .dat 存档文件），方便直接窗口化游玩
REAL_UNITY_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/unity3d/Team Cherry/Hollow Knight Silksong"
SANDBOX_UNITY_DIR="${SANDBOX_CONFIG}/unity3d/Team Cherry/Hollow Knight Silksong"
if [ ! -f "${SANDBOX_UNITY_DIR}/prefs" ] && [ -f "${REAL_UNITY_DIR}/prefs" ]; then
    mkdir -p "${SANDBOX_UNITY_DIR}"
    cp -f "${REAL_UNITY_DIR}/prefs" "${SANDBOX_UNITY_DIR}/prefs"
fi

# 首次生成 2 号实例专属联机配置（青色斗篷 + 默认局域网直连 127.0.0.1:27102）
if [ ! -f "${BT_CFG}" ]; then
    UUID2="$(cat /proc/sys/kernel/random/uuid 2>/dev/null | tr -d '-' || date +%s%N)"
    cat > "${BT_CFG}" <<EOF
[General]
PlayerName = Hornet-2
PersistentPlayerUuid = ${UUID2}
DefaultRoomName = LocalTest

[Network]
LastDirectIp = 127.0.0.1:27102
PreferredBackend = DirectLan

[Gameplay]
CloakHueShift = 0.55
EOF
fi

export TEMP="${SANDBOX_TMP}"
export TMP="${SANDBOX_TMP}"
export TMPDIR="${SANDBOX_TMP}"
export XDG_CONFIG_HOME="${SANDBOX_CONFIG}"
export BT_CONFIG_FILE="${BT_CFG}"
export BT_DISABLE_STEAM="1"
export BT_RUN_IN_BACKGROUND="1"
export SteamAppId="1030300"
export SteamGameId="1030300"

if [ "${NO_GAMEPAD}" -eq 1 ]; then
    # 屏蔽副窗口手柄设备，实现「主窗口用手柄、副窗口用键盘」同机双人操作！
    export SDL_JOYSTICK_DEVICE="/dev/null"
    export SDL_GAMECONTROLLERCONFIG=""
fi

echo "============================================================"
echo " 🚀 启动《丝之歌》本地 2 号测试实例 (Hornet-2)"
echo " • 独立锁目录  : ${SANDBOX_TMP}"
echo " • 独立配置/存档: ${SANDBOX_ROOT}"
echo " • 联机建议    : 主窗口在「联机 -> 局域网直连 (IP)」或「房间码 (iroh)」建房；"
echo "                 2 号窗口进入「联机 -> 局域网直连」直接连 127.0.0.1:27102 即可！"
if [ "${NO_GAMEPAD}" -eq 1 ]; then
    echo " • 输入隔离    : 已禁用 2 号窗口手柄输入 (--no-gamepad)"
fi
echo "============================================================"

exec "${LAUNCHER}" \
    -screen-fullscreen 0 \
    -screen-width 1280 \
    -screen-height 720 \
    -logfile "${UNITY_LOG}"
