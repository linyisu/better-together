# 远端玩家平滑度：抖动、插值缓冲与诊断

> 本文回答三个问题：为什么"局域网"也会闪现；`SnapshotInterpolator` 现在怎么处理抖动；
> 出问题时看哪几个数字。原理部分与代码一一对应，改插值器前先读完。

## 1. 问题本质：数据离散且不准时，画面连续且准时

本地 120 fps，每 8.3 ms 画一帧，每帧都需要队友的一个**确定坐标**；但队友坐标是每 33 ms
（30 Hz）一个包寄来的，而且到达时间忽早忽晚。远端玩家渲染的全部问题就是：
**用过去的、稀疏的、不准时的采样点，算出此刻的位置。**

每个快照带三个时间：

| 时间 | 含义 | 代码 |
|---|---|---|
| 发送时刻 `t` | 这个位置什么时候为真 | `MotionSnapshot.timestamp_ms`（发送方 `Time.unscaledTime`） |
| 到达时刻 `a` | 本机处理到它的那一刻 | `Engine.Tick(now_ms)` 传入的 `now_sec` |
| 渲染时刻 `r` | 这一帧画"队友时间轴上的哪一点" | `r = now − clock_offset − delay` |

`a − t` = 单程延迟 + 两台机器的时钟差，两者都测不出来，只能估一个合并值 **clock offset**。

## 2. 为什么必须"活在过去"

在两个已知点 A、B 之间插值，前提是 A 和 B 都已到手，B 又比渲染时刻新，所以
`A.t ≤ r ≤ B.t`。`r` 一旦越过最新收到的点就只能**猜**（外推）。因此
`delay` 不能为 0：最新数据永远比"现在"旧至少一个单程延迟。

平滑条件：**当某个快照的 `r` 到来时，比它新的那个快照已经到了。** 写成式子：

```
delay ≥ 发送间隔 + 抖动峰值
```

- **延迟**（latency）：平均多久到。决定队友画面比你晚多少，是常数，不卡。
- **抖动**（jitter）：到达时间忽早忽晚的程度。决定你会不会突然没数据可用。**卡的原因是它。**

"局域网"只保证低延迟，不保证低抖动。两台 2.4 GHz Wi-Fi 机器之间，ICMP 实测
`min 5.7 / avg 83.6 / max 278 / mdev 67 ms`，游戏内 RTT 9 → 1060 ms。这种链路上
30 ms 的缓冲必然每个周期都在外推。

## 3. `delay` 不够时发生什么（闪现的来源）

```
发送:  S1 --- S2 --- S3 --- S4 --- S5 --- S6 ---      每 33 ms
到达:  S1 --- S2 --- S3 .................. S4 S5 S6    S4 起堵了 200 ms，然后一起到
                        ↑                    ↑
                   r 越过 S3               r 已经在 S5 附近
                   没有新点 → 外推           从"S3 + 外推上限的猜测位置"
                   到上限后定住             直接画到 S5 → 跳
```

**闪现 = 一个瞬间完成的修正。** 旧实现里三处会产生瞬间修正：

| 旧逻辑 | 位置 | 症状 |
|---|---|---|
| 外推到上限（120 ms）后定住，数据一到下一帧直接落位 | `sample()` | 前跳 |
| `diff < -0.015 → offset = measured`（更"新鲜"的包瞬间下拉） | `push()` | 前跳 |
| `diff.abs() > 0.5 → offset = measured`（硬重同步） | `push()` | 先向后闪再向前闪 |
| DirectLan 后端 `interpolation_delay_ms.min(30)` | `engine.rs make_interpolator` | 让用户配置形同虚设 |

## 4. 新实现（`crates/bt-core/src/interpolator.rs`）

四个机制，分别对应上面四个问题：

### 4.1 时钟偏移 min-filter（不再被迟到的包拖回去）

窗口（128 个包 ≈ 4 s）内取 `a − t` 的**最小值**作为 offset 目标。迟到的包只会让样本变大，
永远拉不动目标，所以堵塞之后的突发包不再把渲染时钟往回拽。

### 4.2 限速渲染时钟

无论目标怎么变，`render_offset` 每秒最多变 25%（渲染时钟 0.75×–1.25×）。offset 或 delay
的变化都变成一小段慢放/快进，而不是瞬移。硬重同步只在两种情况：
- 渲染端自己卡了 ≥ 100 ms（切场景、GC），中间没画过东西，没有连续性可保护；
- 时钟真的跳了 ≥ 500 ms（休眠恢复、换主机）。

### 4.3 自适应 delay + 输出平滑

- 每个包计算**迟滞**（相对上一个包节奏的偏差），维护 64 个样本的 **p90**。
- `delay_target = clamp(基线 + 1.5 × p90, 基线, 上限)`；**涨立刻、降每秒最多 20 ms**。
- 单个孤立尖峰（1/64）不会抬高 p90，由"有界外推 + 输出平滑"吃掉；持续抖动（≥10% 的包）
  才会付"队友更晚一点"的代价。
- 输出平滑：原始插值位置与上一帧输出位置的差，用 τ = 50 ms 的指数趋近代替瞬跳；
  相邻快照距离 ≥ 16 units 视为真传送，仍然直接 snap。

### 4.4 配置项

| BepInEx 配置 | 默认 | 含义 |
|---|---|---|
| `Sync.InterpolationDelayMs` | 60 | **基线**（下限）。必须大于一个发送间隔（30 Hz → 33 ms） |
| `Sync.AdaptiveInterpolation` | true | 随抖动抬高缓冲 |
| `Sync.InterpolationDelayMaxMs` | 250 | 缓冲上限（60–600） |
| `Sync.RustLogLevel` | Info | Rust 核心日志转发级别 |

外推上限（120 ms）与传送阈值（16 units）在 `EngineConfig` 里（`max_extrapolation_ms`、
`teleport_distance`），暂未暴露到 BepInEx 配置。

## 5. 流量形状

- **合包**（`transport/batching.rs`）：同一 tick 发往同一端的小的 Unreliable 包
  （PlayerMotion / EnemyMotion / VfxMove / PlayerAudio / PlayerMapPos / PlayerAnim）
  合成一个 `WirePacket::Batch` 数据报，≤ 20 个或 ≤ 1000 字节；接收端（host 路由前、
  client 应用前）拆开逐个处理。10 个动着的敌人从 200 包/s 降到 20 包/s。
- **PlayerAnim 改走 Unreliable + 带 `seq` + 250 ms 内重复发送**，接收端按 seq 去重。
  之前动画走 TCP、位移走 UDP，堵塞时"人到了动作没到"。
- VfxMove 本来就有 25 Hz 上限（`VfxSyncBridge.TickCollect`），无需改动。
- 协议版本 `PROTOCOL_VERSION = 2`：新旧版本握手时会被明确拒绝，而不是静默丢包。

## 6. 诊断：出问题看哪几个数字

`[PERF]` 行每 3 秒一行：

```
[PERF] Guest fps=120.0 rtt=12ms link=udp jit=85ms buf=180ms | mod_avg=... | ev=... cmd=... | net(extrap=42ms resync=0 stale=0 batch=120pk/8dg)
```

| 字段 | 含义 | 健康值 |
|---|---|---|
| `link` | `udp` / `tcp`（DirectLan 是否确认了 UDP）/ `quic` / `steam` | DirectLan 必须是 `udp`，否则看 BepInEx 日志里 `bt_core::transport::direct` 的回退原因 |
| `jit` | 最近 2 s 内 p90 包迟滞（ms） | 有线 < 5；这条 Wi-Fi 100–280 |
| `buf` | 当前插值缓冲（ms） | 跟着 `jit` 涨 |
| `extrap` | 本窗口内越过最新快照外推的总毫秒 | 越接近 0 越好；持续 > 0 说明 `buf` 盖不住 `jit` |
| `resync` | 渲染端卡顿/时钟跳变导致的硬重同步次数 | 稳定游戏时 0 |
| `stale` | 因 seq 过期丢掉的包 | 乱序链路上非 0 属正常 |
| `batch` | 合包数 / 实际数据报数 | 两者之比就是省下来的包数 |

Rust 侧 `tracing` 日志（UDP 绑定、UDP 确认、回退 TCP、转发失败、重连）现在通过
`bt_set_log_callback` 转发到 BepInEx 日志，前缀 `[bt_core]`。此前 `crates/` 里没有
subscriber，这些信息全部丢失。

HUD 底栏显示 `LAN UDP/TCP · {rtt}ms · 抖动 {jit}ms · 缓冲 {buf}ms`，游戏内 HUD 显示 `{rtt}ms ±{jit}ms`。

## 7. 环境（不是代码能解决的）

- **host 走有线或 5 GHz** 最要紧：星形拓扑，host 链路承载所有人的流量。
- 两端关 Wi-Fi 省电：Linux `iw dev <if> set power_save off`；Windows 网卡属性去掉
  "允许计算机关闭此设备以节约电源"。省电模式是 100–300 ms 抖动的常见来源。
- 2.4 GHz 固定 20 MHz 频宽，选 1/6/11 里干净的信道。
- 验收：`ping -i 0.03 -c 200 <host>` 看 mdev（< 3 ms 为佳）。

## 8. 验证方法

- `cargo test -p bt-core`：`interpolator::tests::late_packet_burst_does_not_rubber_band`
  （200 ms 堵塞 + 突发：渲染时钟不倒退、单帧位移 < 0.6 units、突发后 ≤ 2 帧仍在 extrapolating）、
  `renderer_stall_resyncs_instantly`（本地卡顿后立即追上）、
  `adaptive_delay_grows_with_jitter_and_shrinks_slowly`。
- `cargo test -p bt-core --test integration coalesced`：合包端到端 + anim 重复只应用一次。
- 实机：同一 Wi-Fi 上对比旧包，看 `extrap` 是否明显下降、`resync` 是否为 0。
- 想复现坏链路：有线上 `tc qdisc add dev <if> root netem delay 5ms 70ms distribution normal`。

## 9. 相关文件

- `crates/bt-core/src/interpolator.rs`：插值器（含单测）。
- `crates/bt-core/src/transport/batching.rs`：合包 + anim 重复（含单测）。
- `crates/bt-core/src/engine.rs`：`EngineConfig`、`LinkStats`、`make_interpolator`、`link_stats`、
  anim seq 分配与去重、`Batch` 拆包。
- `crates/bt-protocol/src/messages.rs`：`WirePacket::Batch`、`PlayerAnim.seq`、`PROTOCOL_VERSION = 2`。
- `crates/bt-ffi/src/lib.rs`：`BtStatus` 链路字段、`bt_set_log_callback` / `bt_set_log_level`。
- `csharp/BetterTogether.Bridge/BridgeRuntime.cs`：`[PERF]` 行、Rust 日志主线程转发。
- `csharp/BetterTogether.UI/NativeCoopMenuManager.cs`：HUD 链路信息。
