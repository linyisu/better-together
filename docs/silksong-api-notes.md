# Silksong 反编译 API 与 Harmony 接入契约笔记

> 基于《空洞骑士：丝之歌》`Assembly-CSharp.dll`（版本号 `1.0.30000`，`ilspycmd` 一次性反编译至本地 `.decompiled/Assembly-CSharp/`，已加入 `.gitignore`）整理。
> 后续新增或修改任何游戏钩子、存档/切图逻辑前，优先查阅本文档或直接检索 `.decompiled/Assembly-CSharp/`，避免凭猜测写反射和 Harmony Patch。

---

## 1. 主菜单进游戏 & 存档加载管线（`GameManager` + `UIManager`）

源码位置：`.decompiled/Assembly-CSharp/GameManager.cs`（L4500-L4666）、`UIManager.cs`

### 1.1 为什么不能在主菜单直接调 `BeginSceneTransition`
- 在主菜单场景（`Menu_Title`）中，大黄蜂 `HeroController` 与全局对象池 `GlobalPoolPrefab` **尚未加载和实例化**（它们通过 Addressables 仅在 `RunContinueGame` 内异步加载）。
- 正确的原版进图入口是公共方法 **`GameManager.LoadGameFromUI(int saveSlot, SaveGameData saveGameData)`**：
  ```text
  gm.LoadGameFromUI(saveSlot, hostSave)
    └─ StartCoroutine(LoadGameFromUIRoutine(saveSlot, hostSave))
         ├─ ui.ContinueGame()              // 停 UI 输入、停主菜单音频、播开始音效、必要时藏存档槽菜单
         ├─ SetLoadedGameData(hostSave, saveSlot)
         │    ├─ playerData.ResetNonSerializableFields()
         │    ├─ PlayerData.instance = gm.playerData = hostSave.playerData
         │    ├─ SceneData.instance  = gm.sceneData  = hostSave.sceneData
         │    ├─ gm.profileID = saveSlot; playerData.silk = 0; playerData.silkParts = 0
         │    ├─ playerData.SetupExistingPlayerData()
         │    ├─ inputHandler.RefreshPlayerData()
         │    ├─ QuestManager.UpgradeQuests()
         │    └─ Platform.Current?.OnSetGameData(profileID)
         └─ ContinueGame() -> RunContinueGame(fromMenu: true)
              ├─ UIManager.FadeScreenOut / FadeOutBlackThreadLoop / MakeMenuLean
              ├─ SaveDataUpgradeHandler.UpgradeSaveData / FixUpSaveState
              ├─ LoadGlobalPoolPrefab() -> Instantiate -> ObjectPool.CreateStartupPools()
              ├─ LoadHeroPrefab()       -> Instantiate (生成大黄蜂 HeroController!)
              ├─ SetupSceneRefs() & SetupHeroRefs()
              └─ ReadyForRespawn(isFirstLevelForPlayer: true) -> BeginSceneTransition(...)
  ```
- **Mod 联机用法**：客机在主菜单收到房主存档（`FullHostSave`）时，先开 `DiskSaveGuardActive = true`，调用 `gm.LoadGameFromUI(safeSlot, hostSave)`；待进入首图且 `GameState == GameState.PLAYING && HeroController.instance != null` 稳定 0.35s 后，再通过 `HazardRespawn` 汇合到房主精确坐标。

### 1.2 客机零写盘保护必须拦截的全部落盘入口（`GameManager.cs` L4075-L4480）
反编译确认《丝之歌》共有 **4 条**可能写盘的方法，缺一不可：
1. `private void SaveGame(int saveSlot, Action<bool> ogCallback, bool withAutoSave = false, AutoSaveName autoSaveName = AutoSaveName.NONE)`（L4263）— `SaveGame(callback)` 与 `SaveGameWithAutoSave(...)` 均汇入此方法。
2. `public void SaveGameData(int saveSlot, SaveGameData saveData, bool showSaveIcon, Action<bool> ogCallback)`（L4383）— 直接写 `Platform.Current.WriteSaveSlot` + `WriteSaveBackup`，**不经过 `SaveGame`**。
3. `public void CreateRestorePoint(int saveSlot, AutoSaveName autoSaveName, Action<bool> callback = null)`（L4129）— 触发自动恢复点（如章节里程碑），**不经过 `SaveGame`**。
4. `private void DoSaveRestorePoint(int saveSlot, AutoSaveName autoSaveName, SaveGameData saveData, Action<bool> callback)`（L4471）— 实际调用 `Platform.Current.CreateSaveRestorePoint`。

> 拦截规则：当 `DiskSaveGuardActive == true` 时，上述 4 个方法的 Harmony `Prefix` 均直接调用 `callback?.Invoke(true)` 并返回 `false`。

---

## 2. 局内切图、传送与暂停恢复（`GameManager` + `HeroController`）

- **同场景瞬移**：设置 `PlayerData.instance.hazardRespawnLocation = new Vector3(x, y, heroZ)` 后调用 `gm.HazardRespawn()`（无扣血、自动贴地 `HeroController.TryFindGroundPoint`、带短暂无敌帧）。
- **跨场景传送（仅限已在局内）**：反射设置私有字段 `GameManager.hazardRespawningHero = true`（已确认字段名存在），调用 `gm.BeginSceneTransition(SceneLoadInfo)`（`EntryGateName = ""`、`EntrySkip = true`、`IsFirstLevelForPlayer = false`）。
- **暂停与解除暂停**：
  - `public IEnumerator PauseGameToggle(bool playSound)`（L461 状态机）
  - `public IEnumerator PauseGameToggleByMenu()`
  - 必须在 `GameManager.instance.StartCoroutine(...)` 上启动，避免被菜单管理器的 `StopAllCoroutines()` 意外中断。

---

## 3. 世界进度与场景数据（`SceneData` + `PlayerData`）

源码位置：`.decompiled/Assembly-CSharp/SceneData.cs`（L31-L219）

- `SceneData.PersistentBools` 的实际声明类型为嵌套泛型类 `SceneData.PersistentItemDataCollection<bool, SceneData.SerializableBoolData>`（私有子类 `PersistentBoolCollection` 为空壳）。
- `SceneData.PersistentInts` 与 `SceneData.geoRocks` **共用** `SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData>`！
  - **关键坑点**：
    1. Harmony 应直接 Patch 闭合泛型声明类 `SceneData.PersistentItemDataCollection<bool, SceneData.SerializableBoolData>.SetValue` 和 `SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData>.SetValue`。
    2. Int 集合的 Postfix 必须检查 `ReferenceEquals(__instance, SceneData.instance?.PersistentInts)`，避免把 `geoRocks` 的写入误同步进 `PersistentInts`。
- `PlayerData.SetBool(string, bool)`、`PlayerData.SetInt(string, int)` 均直接定义在 `PlayerData` 上。

---

## 4. 敌人 AI、战斗与 PlayMaker 钩子（`EnemyPatches`）

全部经真实 DLL 校验的方法/字段签名：

| 目标类 | 方法 / 字段 | 所在 DLL | 说明 |
|---|---|---|---|
| `FsmState` | `ActivateActions(int)` | `PlayMaker.dll` | 同步 SceneOwner FSM 状态切换 |
| `HealthManager` | `Awake()`、`OnEnable()`、`Start()`、`TakeDamage(HitInstance)`、`Die(8参重载)`、`SendDeathEvent()`、字段 `evasionByHitRemaining` / `sendDamageTo` | `Assembly-CSharp.dll` | 伤害权威与多人血量缩放；`Awake()` 捕获不可变初始出生坐标 + 层级路径以保证跨机 `EntityId` 一致；Non-Owner 利用原版 `HitInstance.NonLethal = true` + 临时托底血量保留本地受击/回丝/下劈弹跳手感且防止提前假死；SceneOwner 收到远程伤害时重置 `evasionByHitRemaining = -1f` 防同帧吞刀、以攻击者替身为 `Source` 修正方向格挡、并必须广播 `LocalEnemyDie` |
| `HeroController` | `NailHitEnemy(HealthManager, HitInstance)`、`SilkGain(HitInstance)` | `Assembly-CSharp.dll` | SceneOwner 代执行客机转发的远程伤害时屏蔽这两处，防止房主获得幽灵回丝/后坐力 |
| `BattleScene` | `StartBattle()`、`WaveEnd()`、字段 `started` / `completed` | `Assembly-CSharp.dll` | 车轮战波次同步 |
| `AlertRange` | `IsHeroInRange()` | `Assembly-CSharp.dll` | 允许远程替身触发警戒 |
| `LineOfSightDetector` | `get_CanSeeHero()` | `Assembly-CSharp.dll` | 允许远程替身触发视线 |
| `ChaseObject` | **`DoBuzz()`**、字段 `target` | `Assembly-CSharp.dll` | **注意不是 `DoChase`！** |
| `ChaseObjectV2` / `V3` / `Ground` / `Vertical` | `DoChase()`、字段 `target` | `Assembly-CSharp.dll` | 仇恨重定向 |
| `FaceObject` / `FaceObjectV2` | `DoFace()`、字段 `objectB` | `Assembly-CSharp.dll` | 朝向重定向 |
| `FaceObjectV3` / `FaceObjectV4` | `DoFace()`、字段 `ObjectB` | `Assembly-CSharp.dll` | 注意首字母大写 `ObjectB` |
| `GetDistance` / `GetXDistance` | `DoGetDistance()`、字段 `target` | `Assembly-CSharp.dll` | 距离检测重定向 |
| `CheckTargetDirection` | `DoCheckDirection()`、字段 `target` | `Assembly-CSharp.dll` | 方向检测重定向 |

---

## 5. 角色动画、VFX、染色、音效、地图与原版 UI 钩子

- **动画 (`TeamCherry.TK2D.dll` & `HeroAnimationController.cs`)**：
  - `tk2dSpriteAnimator.Play(tk2dSpriteAnimationClip, float, float)` 在 `clipStartTime == 0f && IsPlaying(clip)` 时会直接 early-return（no-op）。PlayMaker 动作（如 `tk2dPlayAnimationOptionalReset`，默认 `EveryFrame = true`）在 `sprintFSM` / `harpoonDashFSM` 中会每帧调用 `Play(clip)`，因此 Harmony 钩子必须通过 `Prefix` 过滤 no-op 重复调用。
  - `HeroAnimationController.GetClip(string)` 查表顺序：`HeroControllerConfig.GetAnimationClip`（当前纹章覆盖库）→ 私有字段 `windyAnimLib` → `animator.GetClipByName`。
- **对象池 VFX (`ObjectPool.cs` & `DashEffect.cs`)**：
  - `ObjectPool.Spawn(GameObject prefab, Transform parent, Vector3 position, Quaternion rotation, bool stealActiveSpawned)` 的 `position` / `rotation` 参数是写入 `localPosition` / `localRotation` 的（带 `parent` 时如 `doubleJumpEffectPrefab.Spawn(transform, Vector3.zero)` 为局部零点），捕获坐标必须读 `__result.transform.position`。
  - `HeroController.ThrowTool` / `HeroController.Dash` 在 `Spawn` 返回后才设置 `localScale.x` 翻转方向和调用 `DashEffect.Play()`；且 `AudioEvent.SpawnAndPlayOneShot` 也会走 `ObjectPool.Spawn` 生成无 `Renderer` 的纯音频对象，同步层需过滤非视觉对象并延迟到帧末捕获最终姿态。
- **原生 HSV 染色 (`PoisonTintBase.cs` & `PoisonTintTk2dSprite.cs`)**：
  - 原版 `tk2dSprite` Shader 支持关键词 `"CAN_HUESHIFT"` 与浮点属性 `_HueShift`（`PoisonTintBase.HueShiftPropId`，范围 `-1.0 ~ 1.0`），可零贴图无损旋转大黄蜂红斗篷色相而保持白面具和黑身体不变（需对独立材质实例设置，避免污染共享材质及与 `SpriteFlash` 冲突）。
- **地图坐标 (`GameMap.cs`)**：
  - `GameManager.instance.gameMap` 字段 `compassIcon` 仅在 `Gameplay.CompassTool.IsEquipped && displayingCompass`（装备指南针且打开地图）时才更新和显示。
  - 无指南针实时坐标应调用 `GameMap.GetMapPosition(Vector2 positionInScene, GameMapScene scene, GameObject sceneObj, Vector2 scenePos, Vector2 sceneSize)`；王国全景缩略图范围换算对应 `GetCompassPositionLocalBounds(out MapZone)`。
- **个人角色状态字段 (`PlayerData.cs`)**：
  - 纹章与工具：`CurrentCrestID`、`PreviousCrestID`、`ToolEquips`（`ToolCrestsData`）、`ExtraToolEquips`（`FloatingCrestSlotsData`）、`Tools`（`ToolItemsData`）；
  - 货币/血丝/养成：`geo`、`ShellShards`、`health`、`maxHealth`、`maxHealthBase`、`healthBlue`、`heartPieces`、`silk`、`silkMax`、`silkRegenMax`、`silkParts`、`silkSpoolParts`、`nailUpgrades`、`silkSpecialLevel`；
  - 个人复活与死亡茧：`respawnScene`、`respawnMarkerName`、`respawnType`、`HeroCorpseScene`、`HeroCorpseMarkerGuid`、`HeroCorpseType`、`HeroCorpseMoneyPool`、`HeroDeathScenePos`、`IsSilkSpoolBroken`。
- **音效**：`AudioSource.PlayOneShot(AudioClip, float)`（`UnityEngine.AudioModule.dll`）
- **原版 UI 菜单**：`UIManager.Start/SceneInit/UIGoBack/UILeaveOptionsMenu/ContinueGame`、`MainMenuOptions.ConfigureNavigation`、`MenuButtonList.SetupActive`（字段 `entries`、`lastSelected`）、`PauseMenuButton.OnSubmit`（字段 `flashEffect`）、`MenuOptionHorizontal.UpdateSetting`、`MenuSelectable.OnCancel/ForceDeselect/PlaySubmitSound/PlayCancelSound`（字段 `eventTrigger`、`hasCancelEventTrigger`）、`MenuPreventDeselect.OnCancel`。
  - 注意：原版菜单文字大多使用 `UnityEngine.UI.Text`（`UnityEngine.Font`），游戏内早期可能没有带有效材质的 `TMP_FontAsset`，世界空间文本（如队友头顶名牌）应先查 `TMP_Text.fontSharedMaterial ?? font.material`，再回退到 `UIManager` 的本地化 `Font` + `TextMesh`。
- **世界机关、藤蔓门与可破坏物 (`PersistentItem.cs`、`Breakable.cs`、`Lever.cs`、`Lever_tk2d.cs`、`Gate.cs`、`UnlockablePropBase.cs`、`VariableExtensionsGeneric.cs`)**：
  - **延迟落盘机制**：`PersistentItem<T>` 在 `Awake()` 订阅 `GameManager.SavePersistentObjects += SaveState`。绝大多数机关与可破坏门（`Breakable`、`Lever`、`Lever_tk2d`、`Gate`、`PersistentActivator`、`BellBench` 等 50+ 类）在被破坏或激活瞬间仅修改内存字段（`isBroken` / `activated`），直到切房调用 `SaveLevelState()` 才写入 `SceneData.PersistentBools`。因此联机触发瞬间需主动调用 `persistent.SaveState()` 立即广播。
  - **接收端活体刷新**：`PersistentItem<T>` 仅在进房 `Start()` 读取一次 `SceneData`；收到远程 `PersistentBool` / `PersistentInt` 后，需对当前房间内匹配 `ItemData.ID` 的活体 `PersistentBoolItem` / `PersistentIntItem` 调用公开方法 `PreSetup()`（重跑 `Start()` 触发全部 `OnSetSaveState` 与 `SetValueOnFSM` 回调）。
  - **绕过 `PlayerData.SetBool` 的反射写入**：`Lever.Hit` 与 `PersistentPressurePlate.Activate` 通过 `GenericVariableExtension.VariableExtensionsGeneric.SetVariable(object, string, object, Type)` 直接反射改写 `PlayerData` 字段，必须补 Hook 该方法才能即时同步。
  - **非持久化同房机关同步（Protocol v4 `SceneObjectTrigger`）**：序章藤蔓门等未挂载 `PersistentBoolItem` 的 `Breakable` / `BreakableObject` / `BreakableInfectedVine` / `BreakablePole` / `Gate` 通过「层级名路径 + 0.5 单位量化坐标」生成稳定 `object_key`，由房主 `RoomState::SceneAuthority.triggered_objects` 转发同房并重放给后进房玩家（房间清空时自动清除，完美匹配原版重置语义）。

---

## 6. 单机本地验证命令

- **当假队友连本机游戏（测替身/动作/拼刀/切图）**：
  ```bash
  cargo run -p bt-cli -- join 127.0.0.1:27102 --follow
  ```
- **当假房主测试客机从主菜单载入房主存档进游戏**：
  ```bash
  cargo run -p bt-cli -- host --direct --scene <场景名> --x <X> --y <Y> --save <存档json路径>
  ```
  然后在游戏主菜单进入「联机」→ 切到「局域网直连 (IP)」→ 输入 `127.0.0.1:27102` → 点「载入房主存档并汇合」。
