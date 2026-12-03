#!/usr/bin/env bash
# 开发者一键编译（Rust + C#）、清理旧版、自动部署进《丝之歌》目录并重打发布包
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GAME_DIR="${1:-${SILKSONG_GAME_DIR:-}}"

echo "=== [1/4] 编译 Rust 核心动态库 (bt-ffi release) ==="
(cd "${REPO_ROOT}" && cargo build --release -p bt-ffi)

echo "=== [2/4] 编译 C# 桥接层与原版菜单 UI (Release) ==="
dotnet build "${REPO_ROOT}/csharp/BetterTogether.sln" -c Release

echo "=== [3/4] 自动清理旧版并安装至《丝之歌》目录 ==="
if [ -n "${GAME_DIR}" ]; then
    "${REPO_ROOT}/packaging/install-linux.sh" "${GAME_DIR}"
else
    "${REPO_ROOT}/packaging/install-linux.sh"
fi

echo "=== [4/4] 生成包含自动安装脚本的 Linux 客户端压缩包 ==="
"${REPO_ROOT}/packaging/package-linux.sh"
