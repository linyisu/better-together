#!/usr/bin/env bash
# 编译 Linux ARM64 (aarch64-unknown-linux-gnu) 原生核心库 libbetter_together_core.so 与 bt-cli
# 支持：
#   1) ARM64 Linux 本机原生编译
#   2) x86_64 Linux 通过 aarch64-linux-gnu-gcc 交叉编译
#   3) x86_64 Linux 通过 zig + cargo-zigbuild 交叉编译
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
TARGET="aarch64-unknown-linux-gnu"
HOST_ARCH="$(uname -m)"

cd "${REPO_ROOT}"

if command -v rustup >/dev/null 2>&1; then
    if ! rustup target list --installed | grep -qx "${TARGET}"; then
        echo "📦 正在安装 Rust 目标 ${TARGET} ..."
        rustup target add "${TARGET}"
    fi
fi

if [ "${HOST_ARCH}" = "aarch64" ] || [ "${HOST_ARCH}" = "arm64" ]; then
    echo "=== [ARM64 本机] 编译 bt-ffi 与 bt-cli (${TARGET}) ==="
    cargo build --release --target "${TARGET}" -p bt-ffi -p bt-cli
elif command -v aarch64-linux-gnu-gcc >/dev/null 2>&1; then
    echo "=== [交叉编译: aarch64-linux-gnu-gcc] 编译 bt-ffi 与 bt-cli (${TARGET}) ==="
    export CARGO_TARGET_AARCH64_UNKNOWN_LINUX_GNU_LINKER="aarch64-linux-gnu-gcc"
    export CC_aarch64_unknown_linux_gnu="aarch64-linux-gnu-gcc"
    export CXX_aarch64_unknown_linux_gnu="aarch64-linux-gnu-g++"
    export AR_aarch64_unknown_linux_gnu="aarch64-linux-gnu-ar"
    cargo build --release --target "${TARGET}" -p bt-ffi -p bt-cli
elif command -v cargo-zigbuild >/dev/null 2>&1 && command -v zig >/dev/null 2>&1; then
    echo "=== [交叉编译: cargo-zigbuild] 编译 bt-ffi 与 bt-cli (${TARGET}) ==="
    cargo zigbuild --release --target "${TARGET}.2.28" -p bt-ffi -p bt-cli
else
    echo "❌ 当前主机为 ${HOST_ARCH}，缺少 ARM64 Linux C 交叉编译工具链（ring / zstd-sys 需要 C 编译器与链接器）。" >&2
    echo "" >&2
    echo "请任选一种方式安装后重新运行本脚本：" >&2
    echo "  Arch Linux:" >&2
    echo "    sudo pacman -S aarch64-linux-gnu-gcc" >&2
    echo "  Debian / Ubuntu:" >&2
    echo "    sudo apt install gcc-aarch64-linux-gnu" >&2
    echo "  或者通用方案 (zig + cargo-zigbuild):" >&2
    echo "    sudo pacman -S zig && cargo install cargo-zigbuild" >&2
    exit 1
fi

echo "✅ ARM64 构建完成:"
ls -lh "${REPO_ROOT}/target/${TARGET}/release/libbetter_together_core.so" \
       "${REPO_ROOT}/target/${TARGET}/release/bt-cli"
