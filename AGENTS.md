# Better-Together — Agent & Contributor Guide

## Project Overview

`better-together` is a co-op multiplayer mod for *Hollow Knight: Silksong* split into two layers:

- **Rust Core (`crates/`)**:
  - `bt-protocol`: Wire protocol (`WirePacket`), C#↔Rust bridge messages (`BridgeEvent` / `BridgeCommand`), `WorldFlagFilter`, deterministic IDs, postcard/zstd codec.
  - `bt-core`: Async networking engine (`DirectLan` TCP+UDP, `iroh` QUIC P2P/Relay, `SteamSockets` SDR), `RoomState` host authority, `SnapshotInterpolator`, packet batching.
  - `bt-ffi`: C ABI boundary (`libbetter_together_core.so` / `.dll`), `csbindgen` bindings.
  - `bt-cli`: Standalone headless CLI host/client for automated and solo testing.
- **C# BepInEx Mod (`csharp/`)**:
  - `BetterTogether.Native`: Thin P/Invoke wrapper and postcard codec mirroring `bt-protocol`.
  - `BetterTogether.Bridge`: Unity runtime, Harmony patches, player/enemy/VFX/audio/map/save sync bridges.
  - `BetterTogether.UI`: Native Silksong menu integration (`MenuScreen`, `MenuOptionHorizontal`, Wayland/X11/Windows clipboard).

---

## Mandatory Documentation Rule (Design & Decision Persistence)

Whenever a discussion, brainstorming session, debugging investigation, or architectural review produces a **valuable idea, agreed design, tradeoff conclusion, or newly discovered Silksong internal API**:

1. **Always persist it to local markdown under `docs/`** — never leave important design decisions buried only in chat history so future sessions and teammates can review, audit, and build on them directly.
2. Put each type of knowledge in its canonical document:
   - `docs/coop-feature-proposals.md`: Detailed feature designs, technical feasibility analyses, data schemas, and agreed player-experience proposals (e.g. MC-style per-player saves, map markers, procedural cloak recoloring, off-screen indicators).
   - `docs/coop-improvement-roadmap.md`: Prioritized co-op roadmap (`P0` / `P1` / `P2`) and milestone tracking.
   - `docs/architecture-proposal.md`: High-level Rust + C# networking and FFI architecture reference.
   - `docs/silksong-api-notes.md`: Verified *Hollow Knight: Silksong* decompiled classes, method signatures, shader keywords, and Harmony patch caveats (update whenever inspecting `.decompiled/Assembly-CSharp/`).
3. Include **why** a design was chosen (including rejected alternatives and Silksong engine constraints), not just **what** was decided.

---

## VCS (`jj`) & Collaboration Hygiene

- This repository uses **Jujutsu (`jj`)**. Always pass `--no-pager` in automated/non-interactive commands (`jj --no-pager status`, `jj --no-pager log -n 10`).
- **Commit incrementally**: Commit each self-contained feature or bugfix once compiled and tested; do not accumulate large mixed changesets.
- **Concurrent editing guard**: Before running `jj commit`, inspect `jj --no-pager status` to confirm no other agent or editor has unrelated in-flight modifications in `@`. If concurrent edits exist, do not sweep them into your commit.
- Never commit `.decompiled/` (kept local and gitignored for inspecting `Assembly-CSharp.dll`).

---

## Engineering Guardrails

1. **Vanilla Save Safety**:
   - **Never** modify *Hollow Knight: Silksong*'s native `user*.dat` format or schema. Store co-op extensions in sidecar files (e.g. `<SilksongSaveDir>/better_together/slot_<N>/`).
   - Keep Guest Disk Save Guard sealed across all 4 native write entrypoints (`SaveGame`, `SaveGameData`, `CreateRestorePoint`, `DoSaveRestorePoint`) whenever a Guest plays on a Host's save.
2. **Frame-Time Performance (Hot Path)**:
   - Never call `FindObjectOfType`, `FindObjectsByType`, or `HeroController.instance` (which falls back to `FindFirstObjectByType` in menus) on per-frame paths. Use `HeroController.SilentInstance` and event/lifecycle Harmony hooks instead.
   - Keep `[PERF]` profiler metrics healthy (`mod_avg < 0.3ms`, no periodic GC/scan spikes).
3. **Protocol & FFI Compatibility**:
   - Preserve existing `BridgeEvent` and `BridgeCommand` enum discriminants and `tests/golden/*.postcard` byte-for-byte compatibility by appending new variants at the end.
   - Bump `PROTOCOL_VERSION` in `crates/bt-protocol/src/messages.rs` whenever changing wire packet layouts so mismatched clients receive an explicit version-mismatch error.
4. **Local-First Action Feel**:
   - Movement, jumping, dashing, slashing, pogoing, and sparring feedback must execute with zero network round-trip latency locally.

---

## Build, Test & Packaging Commands

Run all three checks before committing code changes or shipping a new client bundle:

```bash
# 1. Rust workspace unit + integration tests
cargo test --workspace

# 2. Release build (Rust + C#), local Silksong BepInEx deploy, and Linux client archive
./scripts/build-and-install.sh

# 3. C# <-> Rust FFI golden & live P2P conformance tests
LD_LIBRARY_PATH=target/release dotnet run --project csharp/BetterTogether.Native.Tests/BetterTogether.Native.Tests.csproj -c Release
```
