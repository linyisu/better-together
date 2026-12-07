#!/usr/bin/env bash
# Space-safe, multi-arch (x86_64 / aarch64 + Box64/FEX aware) & Steam-Linux-Runtime-safe
# BepInEx launcher for Better-Together (Hollow Knight: Silksong)
set -euo pipefail

SELF="$(cd "$(dirname "$0")" && pwd)/$(basename "$0")"
BASEDIR="$(cd "$(dirname "$0")" && pwd)"
GAME_BIN_NAME="Hollow Knight Silksong"
GAME_BIN="${BASEDIR}/${GAME_BIN_NAME}"

# Steam Launch Options: "/path/to/run_bepinex.sh" %command%
if [ "$#" -gt 0 ] && [ "$(basename -- "$1")" != "${GAME_BIN_NAME}" ]; then
    new_args=()
    inserted=0
    for arg in "$@"; do
        if [ "$inserted" -eq 0 ] && [ "$(basename -- "$arg" 2>/dev/null || true)" = "${GAME_BIN_NAME}" ]; then
            new_args+=("${SELF}")
            inserted=1
        fi
        new_args+=("$arg")
    done
    if [ "$inserted" -eq 1 ]; then
        exec "${new_args[@]}"
    fi
fi

if [ "$#" -gt 0 ] && [ "$(basename -- "$1")" = "${GAME_BIN_NAME}" ]; then
    target_cmd=("$@")
else
    target_cmd=("${GAME_BIN}" "$@")
fi

# Detect actual ELF e_machine of the game executable (handles ARM64 running x86_64 via Box64/FEX!)
detect_target_arch() {
    local bin="$1"
    if [ -f "${bin}" ] && command -v od >/dev/null 2>&1; then
        # ELF header bytes 18-19 (little-endian uint16): 62 (0x3e) = x86_64, 183 (0xb7) = aarch64
        local e_machine
        e_machine="$(od -An -t u2 -j 18 -N 2 "${bin}" 2>/dev/null | tr -d '[:space:]' || true)"
        case "${e_machine}" in
            62)  echo "x86_64"; return 0 ;;
            183) echo "aarch64"; return 0 ;;
        esac
    fi
    case "$(uname -m)" in
        x86_64|amd64)  echo "x86_64" ;;
        aarch64|arm64) echo "aarch64" ;;
        *)             uname -m ;;
    esac
}

TARGET_ARCH="$(detect_target_arch "${GAME_BIN}")"

export DOORSTOP_ENABLED="1"
export DOORSTOP_TARGET_ASSEMBLY="${BASEDIR}/BepInEx/core/BepInEx.Preloader.dll"
export DOORSTOP_IGNORE_DISABLED_ENV="0"
# Prevent BepInEx 5.4 LinuxConsoleDriver / Mono TermInfoDriver CStreamWriter InvalidCastException when launched from interactive terminals (ghostty/xterm)
export TERM="dumb"

# Expose arch-specific native dir first (native/x86_64 or native/aarch64), then plugin dir and game root
PLUGIN_DIR="${BASEDIR}/BepInEx/plugins/BetterTogether"
NATIVE_ARCH_DIR="${PLUGIN_DIR}/native/${TARGET_ARCH}"
LIB_PATHS=""
if [ -d "${NATIVE_ARCH_DIR}" ]; then
    LIB_PATHS="${NATIVE_ARCH_DIR}:"
fi
LIB_PATHS="${LIB_PATHS}${BASEDIR}:${PLUGIN_DIR}"

export LD_LIBRARY_PATH="${LIB_PATHS}${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export LD_PRELOAD="libdoorstop.so${LD_PRELOAD:+:$LD_PRELOAD}"

cd "${BASEDIR}"
exec "${target_cmd[@]}"
