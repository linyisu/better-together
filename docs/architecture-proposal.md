# Better-Together：《丝之歌》联机 Mod 架构方案

更新：2026-12-03。状态：已确认（定稿）。

## 1. 背景、目标与边界

现有原型 `SilksongCoop`（v0.1.0）存在明显工程隐患：实体 ID 依赖易错位的场景树路径字符串、Boss 与世界进度靠硬编码关键字黑名单猜、31 个 PlayMaker Action 每帧走反射与临时对象分配、网络层为无加密阻塞 TCP / 明文 UDP 且公网必须自建 VPS，UI 采用 `IMGUI` 导致严重出戏且手柄不可用。

**目标**：从零构建一套 **Rust 核心（双后端 P2P 网络 + 协议 + 同步状态机）+ 极薄 C# BepInEx 桥接层 + 复用游戏原生 UGUI 菜单** 的《空洞骑士：丝之歌》联机 Mod，同步支持 **Linux / Windows 双平台**，实现免 VPS 房码直连与 Steam 好友直连、低 GC 抖动同步及原版一致的手柄/键鼠交互。

**边界（明确不做）**：
- **不做纯 Rust 注入**：不绕过 Mono 在 Rust 里手写 Mono Embedding API 或原生 JIT 汇编 Hook，Unity 托管对象操作严格收敛在 C# 薄桥接层。
- **不做重型中心服与账号体系**：不维护账号、排行榜或云存档，中继仅作极端 NAT 穿透失败时的无状态加密转发兜底。
- **不做 PVP / 友伤 / 旧协议兼容**：聚焦 2~4 人合作 PVE，不兼容旧版 `SilksongCoop` 协议。
- **不修改游戏本体文件**：完全依托 BepInEx + Doorstop 运行时注入，卸除 Mod 后游戏与本地存档零残留。

---

## 2. 整体方案

```text
+-----------------------------------------------------------------------------+
|  Hollow Knight: Silksong (Unity / Mono 进程，Linux x86_64 / Windows x86_64) |
|                                                                             |
|  +-------------------------------+   +-----------------------------------+  |
|  | BetterTogether.UI (C#)        |   | BetterTogether.Bridge (C#)        |  |
|  | 克隆原生 MenuScreen / Button  |   | Harmony Hooks (预编译委托零反射)  |  |
|  | 挂载主菜单/暂停菜单+手柄导航  |   | 玩家替身 / 敌人AI / 写盘拦截保护  |  |
|  +---------------+---------------+   +-----------------+-----------------+  |
|                  |                                     |                    |
|                  +------------------+------------------+                    |
|                                     | C ABI (每帧仅 1~2 次批量缓冲交换)     |
|                                     v                                       |
|  +-----------------------------------------------------------------------+  |
|  | better_together_core (Rust cdylib: .so / .dll，独立 Tokio 后台线程)   |  |
|  | [bt-protocol: postcard+zstd] [bt-core: 实体ID / 插值 / SceneOwner]    |  |
|  | [Transport Trait 抽象层]                                              |  |
|  |   ├── Backend A: iroh (QUIC P2P 打洞 + Relay 兜底 + LAN 发现)         |  |
|  |   └── Backend B: Steam Networking Sockets (Steam 好友邀请 + SDR 中继) |  |
|  +-----------------------------------------------------------------------+  |
+-----------------------------------------------------------------------------+
```

职责切分原则：
1. **Rust 核心（`bt-protocol` + `bt-core` + `bt-ffi`）**：独占网络传输、双后端抽象、加密、协议编解码、实体映射、插值算法与 SceneOwner 权威选举；运行在独立异步线程，不阻塞 Unity 主线程。
2. **极薄 C# 桥接层（`BetterTogether.Bridge`）**：`netstandard2.1` 跨平台代码，仅负责“采集游戏事件 → 批量喂给 Rust”和“消费 Rust 指令 → 驱动 Unity 对象”。
3. **原生 UI 模块（`BetterTogether.UI`）**：直接克隆原版 `UIManager` 的 UGUI 预制体并接入 `EventSystem` 与手柄导航，彻底淘汰 `IMGUI`。

---

## 3. 核心内容

| 维度 | 做什么 | 核心验收点 |
|---|---|---|
| ① **双后端 P2P 传输（Rust）** | 在 `bt-core` 定义统一 `Transport` Trait（提供可靠消息通道 + 不可靠高频通道 + 房间/好友事件），同时实现 **Backend A（`iroh` QUIC P2P + Relay + LAN 自动发现，支持 6 位短房码）** 与 **Backend B（Steam Networking Sockets，支持 Steam 好友邀请与 Valve SDR 中继）**；协议统一用 `postcard` + `zstd`。 | 两套后端对上层同步逻辑完全透明；Steam 用户可直接好友邀请/加入，非 Steam 或跨平台好友可凭房码/局域网直连，全程加密且无需自建 VPS。 |
| ② **FFI 边界与同步内核（Rust）** | 用 `csbindgen` 自动生成 C# P/Invoke 绑定；暴露 `bt_push_events` / `bt_tick` 批量字节缓冲接口；用确定性 `u32` `NetEntityId`（场景出生坐标 + 类型哈希）替代场景树路径字符串；内置 SceneOwner 选举移交与 Hermite 插值器。 | 每帧跨 FFI 调用 ≤ 2 次；主线程 FFI 耗时 < 0.3ms；房主切图/掉线时 SceneOwner 自动移交且无僵死。 |
| ③ **零分配游戏桥接（C#）** | 用 `AccessTools.FieldRefAccess` / 预编译委托替换 `TargetRedirectPatches` 每帧反射；玩家替身同步动作、纹章与对象池 VFX；敌人走 SceneOwner 权威、仇恨重定向与多人血量缩放；客机使用房主存档时拦截 `GameManager.SaveGame`。 | 4 人同屏 Boss 战下 C# 热路径每帧 GC 分配为 0（除一次性场景切换）；客机触发坐椅/自动保存时本地存档文件零变动。 |
| ④ **原生 UGUI 菜单（C#）** | 启动后从 `UIManager` 克隆原生 `MenuScreen`、`MenuButton`、花纹光标与按钮音效，在主菜单与暂停菜单插入「联机」入口；提供「Steam 好友 / 房码联机」切换、建房/复制房码/剪贴板加入/队友传送；局内名牌复用游戏内置 `TMP_FontAsset`。 | 仅用手柄即可走完建房、邀请/输码、加入、传送、断开全流程；字体、动效、音效与原版一致，无 `IMGUI` 残留与系统字体扫描。 |
| ⑤ **Linux / Windows 双平台同步构建** | Rust 侧同步构建 `x86_64-unknown-linux-gnu`（`libbetter_together_core.so`）与 `x86_64-pc-windows-gnu/msvc`（`better_together_core.dll`）；C# 侧 P/Invoke 统一声明库名 `better_together_core` 由运行时按平台解析；打包脚本分别输出 Linux Doorstop（`libdoorstop.so` + `run_bepinex.sh`）与 Windows Doorstop（`winhttp.dll` + `doorstop_config.ini`）两套发布包。 | 一次提交可同步产出 Linux 与 Windows 两个可直接解压运行的发布包，且 Linux 与 Windows 客户端可跨平台进同一房间联机。 |

---

## 4. 验收标准

1. **双后端连通与跨平台**：`iroh` 房码模式与 Steam 好友模式均可正常建房/加入；Linux 与 Windows 客户端通过同一房间稳定跨平台联机。
2. **流畅度与稳定性**：LAN 下 30~60Hz 位置同步平滑无明显回拉；模拟 5% 丢包 / 80ms 抖动持续游玩 30 分钟不断连、不崩溃、无幽灵残影或僵尸敌人。
3. **性能与资源红线**：热路径（`Update`/`FixedUpdate`）C# 桥接层单帧耗时 < 1.0ms、热路径反射调用数为 0；断开连接或退出游戏后 Rust 后台线程、Socket fd / 句柄全部归零无泄漏。
4. **存档安全红线**：客机以「加入房主存档」模式游玩并多次坐椅/切图后，本地存档目录全部文件 SHA-256 与进房前完全一致。
5. **原生交互红线**：全程不碰鼠标、仅使用手柄可操作全部联机菜单项；中英文环境下均使用游戏内置 `TMP_FontAsset` 渲染，零乱码。

---

## 5. 改动面、风险与分步计划

### 仓库布局与开发前置项

| 目录 / 模块 | 职责 | 兼容性 / 说明 |
|---|---|---|
| `crates/bt-protocol` | 强类型协议、编解码、世界进度白名单 | 纯 Rust，独立单测与 Fuzz |
| `crates/bt-core` | `Transport` Trait、`iroh` 后端、Steam Sockets 后端、房间/插值/权威内核 | 纯 Rust，与 Unity 解耦 |
| `crates/bt-ffi` | `cdylib` 导出扁平 C ABI + `csbindgen` | 同步产出 `.so` 与 `.dll` |
| `csharp/BetterTogether.Bridge` | BepInEx 入口、Harmony 补丁、同步执行器 | `netstandard2.1`，单套代码兼容双平台 |
| `csharp/BetterTogether.UI` | 克隆原生 UGUI 菜单、手柄导航、原版字体名牌 | 依赖游戏 `Assembly-CSharp.dll` 与 `UnityEngine` 引用 |
| `packaging/` | Linux / Windows Doorstop + BepInEx 打包脚本 | 分别输出两平台一键解压包 |

**开发环境前置检查（开工前准备）**：
- Rust 工具链（`cargo` / `rustc`）本机已就绪；需补充 Windows 交叉编译目标（或配置 GitHub Actions 双平台 CI）。
- 需安装 `.NET SDK`（用于构建 `netstandard2.1` C# 项目）。
- 需从已安装的《丝之歌》目录提取 `Managed/` 下引用 DLL（`Assembly-CSharp.dll`、`PlayMaker.dll`、`TeamCherry.TK2D.dll`、`UnityEngine.*.dll`、`Unity.TextMeshPro.dll` 等）作为编译引用，并反编译核对 `UIManager` / `MenuScreen` / `HeroController` 精确签名。

**主要风险与应对**：
- **Steam Networking Sockets 集成方式**：Steam 联机依赖游戏进程内已初始化的 `Steamworks`（如游戏自带 `Facepunch.Steamworks` / `Steamworks.NET` 或 `libsteam_api.so` / `steam_api64.dll`）。开工前先核查游戏自带的 Steamworks 接口形态，避免在 Rust 侧重复调用 `SteamAPI_Init` 冲突；若游戏已占用原生 Steam API，则通过 `Transport` 后端桥接已有句柄或 C# 侧透传 Steam Networking 回调进统一状态机。
- **原生 UGUI 自由输入限制**：若原版菜单无现成文本输入框样式，房码加入退化为「剪贴板一键粘贴 + 原生滚轮字符槽」，保持 100% 原生视觉与手柄友好。
- **对称 NAT 穿透失败**：`iroh` 自动回退 Relay，Steam 后端自动走 Valve SDR，对玩家透明。

### 分步计划

| 阶段 | 主要工作 | 阶段验收标准 |
|---|---|---|
| **Phase 1：骨架、双平台与最小闭环** | 建好 Rust Workspace（`bt-protocol`/`bt-core`/`bt-ffi`）+ `Transport` Trait + `iroh` 后端 + C# 薄桥接；完成 Linux/Windows 双平台构建；接入暂停菜单原生 UGUI 入口；跑通同场景玩家替身移动与基础动画同步。 | Linux 与 Windows 客户端仅凭手柄通过原生菜单进房，同场景可见彼此平滑移动、跳跃与挥砍，退出无线程/fd 泄漏。 |
| **Phase 2：Steam 后端与战斗权威** | 接入 Steam Networking Sockets 后端（好友邀请/SDR）；补齐 SceneOwner 选举移交、PlayMaker FSM 同步、预编译委托仇恨重定向、伤害权威与多人血量缩放、对象池 VFX 与纹章同步。 | Steam 好友模式与房码模式均可用；双人同场景完整击杀至少 2 个多阶段 Boss（含锁门车轮战），状态机/死亡一致且热路径零反射。 |
| **Phase 3：世界进度、存档与发布打磨** | 补齐世界进度白名单同步、房主存档压缩下发 + 客机写盘拦截、队友传送、局内原版字体名牌、断线自动重连与双平台打包脚本。 | 客机载入房主存档通关一片区域后本地存档 SHA-256 零变化，所有机关/捷径双端一致，双平台发布包解压即用。 |

---

## 6. 已确认决策记录

1. **P2P 联机方案**：`iroh`（QUIC 打洞 + Relay + LAN）与 Steam Networking Sockets **双后端均实现**，底层通过 `Transport` Trait 统一抽象。
2. **目标平台**：**Linux (`x86_64`) + Windows (`x86_64`) 同步开发与构建**，支持跨平台联机。
3. **UI 策略**：**完全放弃 IMGUI**，克隆游戏原生 UGUI 菜单并完整支持手柄导航。
4. **后续待补信息（开工前）**：安装 `.NET SDK`，提供《丝之歌》游戏 `Managed/` 目录以提取编译引用并核对 `UIManager` / `Steamworks` 实际签名。
5. **远端玩家平滑度（2026-12-05）**：插值器采用"时钟偏移 min-filter + 渲染时钟限速 + 缓冲随 p90 抖动自适应 + 修正平滑"，放弃"新鲜包瞬间下拉 offset"与"抖动时 Snap"（两者都是闪现的来源）；DirectLan 不再把插值缓冲钳到 30 ms，基线/上限由 `Sync.InterpolationDelayMs` / `Sync.InterpolationDelayMaxMs` 控制。否决方案：确定性锁步（Unity 物理/动画跨机器不确定）、提高发送频率（对抖动峰值无效）。完整推导、诊断字段与环境清单见 `docs/netcode-latency.md`。
6. **协议 v2（同日）**：Unreliable 小包在传输出口合包为 `WirePacket::Batch`（≤20 个/≤1000 B），`PlayerAnim` 改走 Unreliable 并携带 `seq`、250 ms 内重复发送、接收端去重；`PROTOCOL_VERSION` 升到 2，旧版本握手时被明确拒绝。Rust `tracing` 日志经 `bt_set_log_callback` 转发到 BepInEx（此前无 subscriber，传输层回退完全不可见）。
