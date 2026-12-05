# Better-Together 联机功能设计方案汇总（备忘与评审基准）

> 本文档沉淀团队讨论通过的核心联机体验设计方案与《丝之歌》引擎可行性调研结论，作为后续开发、复查与迭代的权威参考。

---

## 一、MC 式「房主世界 + 按玩家持久化档案」（已拍板：方案 A）

### 1.1 背景与目标
当前客机加入房主世界时，每次都会完整复制房主的 `PlayerData`，导致客机自己的纹章搭配、工具组合、念珠/甲壳碎片、个人成长与复活点在下一次进房时全部丢失，无法支撑多人长期一起开荒。

目标是对标 Minecraft 的 `world/playerdata/<uuid>.json` 机制：
- **房主持有权威世界进度**；
- **每位加入过的客机拥有独立的持久化角色档案**；
- **绝不污染房主原版单机存档，也不污染客机本地单机存档槽位**。

### 1.2 存储格式：侧车目录（Sidecar），零侵入原版 `user*.dat`
**关键约束**：禁止直接向《丝之歌》原版 `user*.dat` 写入自定义字段（避免卸载 Mod、官方热更或 Steam Cloud 同步时损坏原版存档）。

在房主存档目录旁创建独立联机侧车目录：
```text
<SilksongSaveDir>/better_together/
  slot_<profileID>/
    world_meta.json                      # 世界标识、创建时间、最近房规快照
    players/
      steam_76561199511686169.json       # 按稳定玩家身份索引的个人档案
      steam_76561199511686169.json.bak   # 上一次成功写入的自动备份
      lan_<persistent_uuid>.json         # 无 Steam 时的局域网持久化 UUID
```

- **稳定玩家标识 (`player_key`)**：
  - 优先使用 `steam:<SteamID64>`；
  - 无 Steam 环境时在客机 BepInEx 配置生成并持久化一次性的 `lan:<uuid>`；
  - **严禁**使用随进房顺序分配的临时 `PlayerId`（`#2/#3`）。
- **原子写入**：先写 `.tmp`，成功后轮转 `.bak` 再原子重命名覆盖目标文件，防止游戏强退写坏 JSON。

### 1.3 字段拆分策略（已拍板：方案 A）
基于反编译 `PlayerData.cs` 与 `crates/bt-protocol/src/world_filter.rs` 的真实字段，划分为两类：

1. **跟随房主世界（进房时统一取房主最新值）**：
   - `SceneData`（开关、大门、捷径、可破坏墙体、场景机关状态）；
   - 世界进度标志（Boss 击杀、主线/NPC 剧情事件、长椅/钟道解锁、地图区域解锁）；
   - **关键移动/探索能力**（`hasDash`、`hasDoubleJump`、`hasHarpoonDash`、`hasWalljump`、`hasNeedleThrow`、`hasBrolly` 等）——避免一起开荒时某人捡了二段跳而队友卡图无法跟进。
2. **按玩家独立持久化（存进 `players/<player_key>.json`，进房时覆盖到世界快照上）**：
   - **配装与纹章**：`CurrentCrestID`、`PreviousCrestID`、`ToolEquips`（各纹章槽位配装与解锁）、`ExtraToolEquips`（额外浮动槽位）、`Tools`（拥有工具与弹药计数）；
   - **货币与即时状态**：`geo`（念珠）、`ShellShards`（甲壳碎片）、`health`、`healthBlue`、`silk`；
   - **个人养成数值**：`maxHealth`、`maxHealthBase`、`heartPieces`、`silkMax`、`silkRegenMax`、`silkParts`、`silkSpoolParts`、`nailUpgrades`、`silkSpecialLevel`（首次建档时继承房主当前基线，之后各自独立持久化）；
   - **个人复活与死亡茧**：`respawnScene`、`respawnMarkerName`、`respawnType`、`HeroCorpseScene`、`HeroCorpseMarkerGuid`、`HeroCorpseType`、`HeroCorpseMoneyPool`、`HeroDeathScenePos`、`IsSilkSpoolBroken`；
   - **联机外观偏好**：自定义斗篷色相偏移 `cloak_hue_shift`（见第三节）。

### 1.4 同步与合并流程
1. **入房身份上报**：客机收到 `Connected` 后，在有序 `Reliable` 通道立即发送 `PeerIdentity { player_key, mod_version }`，确保在任何存档请求之前房主已知其稳定 `player_key`。
2. **进房建档 / 读档合并（房主侧合并）**：
   - 客机请求 `RequestHostSave`；
   - 房主从内存序列化当前 `SaveGameData` 后反序列化为独立克隆对象（绝不修改房主自身活体 `PlayerData.instance`）；
   - 若 `players/<player_key>.json` 存在，将其个人字段覆盖到克隆对象的 `playerData` 上再序列化压缩下发；
   - 若不存在（首次加入该世界），按当前基线初始化并落盘一份初始 `players/<player_key>.json`；
   - 客机收到后照常走 `GameManager.LoadGameFromUI` 载入，同时保持本地磁盘写保护开启。
3. **游玩中增量存盘**：
   - 触发时机：客机**坐长椅** / **更换纹章或工具** / **每 30 秒（仅在个人字段有脏变更时）** / **主动退出或断连前**；
   - 客机仅提取个人状态 JSON（约 `2~8 KB`，经 Rust `zstd` 压缩后约 `1~3 KB`），通过 `UploadPlayerProfile` 上传给房主落盘。

### 1.5 协议扩展（Protocol v3）
为保持 `tests/golden/*.postcard` 字节级兼容，新枚举项统一**追加在末尾**：
- `BridgeEvent` 新增：`SetLocalIdentity`、`SyncRoomRules`、`UploadPlayerProfile`；
- `BridgeCommand` 新增：`PeerIdentityUpdated`、`ApplyRoomRules`、`SaveGuestProfile`；
- `WirePacket` 新增：`PeerIdentity`、`RoomRulesSync`、`UploadPlayerProfile`（全部走 `ChannelKind::Reliable`）。

---

## 二、大地图 & 快捷地图实时队友标记

### 2.1 现有实现的问题定位
通过反编译 `.decompiled/Assembly-CSharp/GameMap.cs` 查明，现有 `AudioAndMapBridge.cs` 存在 3 个局限：
1. 直接读取 `compassIcon.localPosition`——但原版 `GameMap` 仅在**装备指南针且地图处于打开态**时才更新该坐标，导致未戴指南针或未开地图时发出的坐标过期或为 `(0, 0)`；
2. 队友图标可见性绑定了 `compassIcon.activeInHierarchy`，导致本地未装备指南针时完全看不到队友；
3. 缺少队友名字标签与多玩家配色区分。

### 2.2 改进方案
- **精准坐标投影（免指南针）**：直接调用原版 `GameMap.GetMapPosition(heroPos, currentScene, currentSceneObj, currentScenePos, currentSceneSize)`（每 `0.4s` 或坐标变化时上报），无论是否装备指南针、是否打开地图，都能得到精确的地图坐标；
- **全景总览图支持**：结合 `GameMap.GetCompassPositionLocalBounds(out MapZone)` 支持在缩放后的区域/王国总览图上显示跨区队友；
- **独立渲染与视觉区分**：本地打开 Quick Map 或 Wide Map 时，渲染每个队友的**专属配色图标 + 小号名字标签**（配色与斗篷色保持一致）；
- **进阶联动**：支持地图打开时或通过快捷热键一键传送到指定队友身边。

---

## 三、程序化大黄蜂斗篷换色（零贴图修改，原生 GPU HSV 滤镜）

### 3.1 技术可行性（已由反编译源码验证）
反编译 `PoisonTintBase.cs` 与 `PoisonTintTk2dSprite.cs` 证实，《丝之歌》原版 `tk2dSprite` Shader 已内置 HSV 色相旋转支持：
```csharp
sprite.EnableKeyword("CAN_HUESHIFT");
sprite.SetFloat(PoisonTintBase.HueShiftPropId, hueShift); // "_HueShift", 范围 [-1.0, 1.0]
```

### 3.2 为什么视觉效果极佳
大黄蜂原版精灵图的色彩分布天然适合 HSV 色相旋转：
- **面具/头部**：纯白/浅灰（低饱和度 `S ≈ 0`）→ 旋转后依然纯白；
- **躯干/四肢/骨钉**：纯黑/深灰（低亮度 `V ≈ 0`、`S ≈ 0`）→ 旋转后依然纯黑；
- **红色斗篷**：全角色唯一高饱和度区域 → 旋转 `_HueShift` 会**精准、只把红斗篷无损变换为任意颜色**（冰蓝、翡翠绿、紫罗兰、琥珀金、樱花粉、橙红等），100% 保留手绘笔触与明暗折痕。

### 3.3 实现注意点
1. **材质隔离**：必须在克隆后的独立材质实例（或 `MaterialPropertyBlock`）上启用 `CAN_HUESHIFT` 与设置 `_HueShift`，绝不直接修改共享图集材质；若大黄蜂主材质默认 Shader 未包含 `CAN_HUESHIFT` 变体，则克隆一份使用原版支持 `CAN_HUESHIFT` 的同系列 Sprite Shader 材质。
2. **状态冲突保护**：与原版 `SpriteFlash`（受击闪白）及毒囊/中毒染色逻辑隔离，受击闪光结束后自动恢复玩家自定义斗篷色相。
3. **全局视觉统一**：玩家在联机设置中选择的斗篷色（预设色板 + 可选微调滑条）同步 4 字节 `cloak_hue_shift` 给房间内所有成员，并持久化至 `players/<player_key>.json`；**角色斗篷、大地图标记、同屏边缘方向箭头统一使用同一配色**，彻底解决混战时分不清敌我/自己位置的问题。

---

## 四、其他高性价比「顺滑体验」增强

1. **同图边缘方向指示器（Off-screen Indicator）**：
   - 当队友与本地玩家在同一场景但超出镜头视野时，在屏幕边缘显示轻量方向箭头 + 队友名字 + 距离（如 `linyisu 24m →`），纯屏幕投影计算，几乎零性能开销。
2. **队友动态轻提示 + 一键跟进**：
   - 队友切到相邻房间、发现新长椅、开启关键捷径/大门、或进入 Boss 战时，屏幕角落弹 3 秒轻提示；
   - 提供快捷热键（如 `F8`）及暂停菜单置顶按钮一键传送到房主/指定队友。
3. **入房版本校验与房规自动对齐**：
   - 握手阶段通过 `PeerIdentity` + `RoomRulesSync` 校验 Mod/协议版本，并由房主下发临时房规（Boss/小怪血量倍率、Boss 血量阈值、世界进度同步开关、无伤切磋开关），不覆写客机本地持久化配置文件。
4. **后台无感断线重连（中期）**：
   - 结合 `DirectLan` TCP+UDP 混合通道与 `BatchingTransport` 合并发包，短时网络抖动时不踢回主菜单，原地保留场景状态并在后台重连后自动补发 `SceneChange` 与增量状态。

---

## 五、落地进度

1. **阶段 1（基线整理 + P0）— ✅ 已完成**：修复多发送者 `Batch` 串号、旧动画重发覆盖、1200B 预算前置校验与 FFI clamp 安全，落地名牌原生字体回退与启动版本日志。
2. **阶段 2（核心开荒闭环）— ✅ 已完成**：落地 Protocol v3（`PeerIdentity`、`RoomRulesSync`、`UploadPlayerProfile`）+ MC 式房主侧车持久化档案（`better_together/slot_<N>/players/<player_key>.json`，坐长椅/每 30 秒/断连自动增量保存，再进房克隆合并）。
3. **阶段 3（视觉辨识与导航）— ✅ 已完成**：落地免指南针大地图/快捷地图实时队友标记（配色图标 + 名字）、原生 `CAN_HUESHIFT` 程序化 8 色斗篷换色（全房间实时同步 + 原版设置页切换）、同图屏幕边缘方向箭头与距离提示。
4. **阶段 4（长时联机韧性）— 待开发**：后台无感断线重连 + 队友动态轻提示与一键跟进热键。
