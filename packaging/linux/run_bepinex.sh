#!/usr/bin/env bash
# Space-safe & Steam-Linux-Runtime-safe BepInEx launcher for Better-Together (Hollow Knight: Silksong)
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

export DOORSTOP_ENABLED="1"
export DOORSTOP_TARGET_ASSEMBLY="${BASEDIR}/BepInEx/core/BepInEx.Preloader.dll"
export DOORSTOP_IGNORE_DISABLED_ENV="0"

# Expose both game root (libdoorstop.so) and plugin native dir (libbetter_together_core.so)
PLUGIN_DIR="${BASEDIR}/BepInEx/plugins/BetterTogether"
export LD_LIBRARY_PATH="${BASEDIR}:${PLUGIN_DIR}${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export LD_PRELOAD="libdoorstop.so${LD_PRELOAD:+:$LD_PRELOAD}"

cd "${BASEDIR}"
exec "${target_cmd[@]}"
