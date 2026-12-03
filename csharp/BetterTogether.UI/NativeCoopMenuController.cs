using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Logging;
using BetterTogether.Bridge;
using BetterTogether.Native;
using GlobalEnums;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    /// <summary>
    /// Clones Silksong's genuine `UIManager.optionsMenuScreen` (`MenuScreen`, `topFleur`, `bottomFleur`,
    /// `MenuButton`, gothic cursors, flash effect, native sounds, gamepad navigation) so entering
    /// "联机" from Main Menu or Pause Menu feels 100% identical to entering Silksong's native Settings menu.
    /// Zero IMGUI, zero floating windows, 100% gamepad & keyboard & mouse operable.
    /// </summary>
    public sealed class NativeCoopMenuController : MonoBehaviour
    {
        private ManualLogSource _log = null!;
        private bool _built;
        private bool _isOpen;
        private bool _openedFromPause;
        private bool _showingSettingsSubPage;
        private float _lastProbeTime;
        private float _lastHudRefresh;

        private UIManager? _ui;
        private MenuScreen? _coopScreen;
        private Transform? _buttonContainer;
        private GameObject? _menuButtonTemplate;
        private MenuButton? _backButton;
        private Font? _nativeMenuFont;
        private Text? _statusBanner;

        // Dynamic MenuButton rows inside our cloned MenuScreen
        private readonly List<MenuButton> _activeRows = new List<MenuButton>(12);
        private MenuButton? _btnBackend;
        private MenuButton? _btnPrimaryAction;
        private MenuButton? _btnSecondaryAction;
        private MenuButton? _btnTertiaryAction;
        private MenuButton? _btnWarpPeer;
        private MenuButton? _btnSettingsOrDisconnect;

        // Settings Sub-page rows (inline inside the same native MenuScreen, just like Game Options!)
        private MenuButton? _btnOptBossHp;
        private MenuButton? _btnOptEnemyHp;
        private MenuButton? _btnOptSparring;
        private MenuButton? _btnOptWorldSync;
        private MenuButton? _btnOptAudio;
        private MenuButton? _btnOptMap;
        private MenuButton? _btnOptNameplates;
        private MenuButton? _btnOptBackToLobby;

        private int _selectedLanIndex;
        private int _selectedPeerIndex;

        // Injected native entry buttons on Main Menu & Pause Menu
        private MenuButton? _mainMenuEntry;
        private GameObject? _pauseMenuEntry;

        // Subtle borderless in-game HUD status (native UI Text using Silksong's menu font)
        private Text? _inGameHudText;
        private bool _sessionHooked;

        public void Initialize(ManualLogSource log)
        {
            _log = log;
        }

        private void Update()
        {
            if (!_built)
            {
                if (Time.unscaledTime - _lastProbeTime < 0.5f) return;
                _lastProbeTime = Time.unscaledTime;
                TryBuildNativeMenu();
                return;
            }

            if (Time.unscaledTime - _lastHudRefresh >= 0.35f)
            {
                _lastHudRefresh = Time.unscaledTime;
                RefreshInGameHud();
                if (_isOpen)
                    RefreshCoopScreenRows();
            }
        }

        private void TryBuildNativeMenu()
        {
            var ui = UIManager.instance;
            var rt = BridgeRuntime.Instance;
            if (ui == null || rt == null || ui.optionsMenuScreen == null)
                return;

            _ui = ui;

            try
            {
                if (_coopScreen == null)
                    BuildClonedCoopScreen(ui);
                if (_mainMenuEntry == null)
                    InjectMainMenuEntry(ui);
                if (_pauseMenuEntry == null)
                    InjectPauseMenuEntry(ui);
                if (_inGameHudText == null)
                    BuildInGameHud(ui);

                if (!_sessionHooked)
                {
                    rt.OnSessionChanged += OnSessionChanged;
                    _sessionHooked = true;
                }

                _built = _coopScreen != null && _mainMenuEntry != null;
                if (_built)
                    _log.LogInfo("Native cloned Silksong Coop MenuScreen installed (Main Menu + Pause Menu).");
            }
            catch (Exception ex)
            {
                _log.LogError($"Failed to build native Coop MenuScreen: {ex}");
            }
        }

        private void OnSessionChanged()
        {
            if (_isOpen)
                RefreshCoopScreenRows();
            RefreshInGameHud();
        }

        // =====================================================================
        // 1. Clone Silksong's Genuine Options MenuScreen
        // =====================================================================

        private void BuildClonedCoopScreen(UIManager ui)
        {
            MenuScreen templateScreen = ui.optionsMenuScreen;
            MenuScreen cloned = Instantiate(templateScreen, templateScreen.transform.parent);
            cloned.name = "BetterTogether_CoopMenuScreen";
            cloned.gameObject.SetActive(false);

            _coopScreen = cloned;

            // Update screen title ("联机" / "MULTIPLAYER")
            Transform? titleObj = FindChildByNameContains(cloned.transform, "Title");
            if (titleObj != null)
            {
                NativeTextHelper.SetNativeButtonLabel(titleObj.gameObject, NativeTextHelper.T("联 机", "MULTIPLAYER"));
            }

            // Locate the cloned Options MenuButton container & grab a pristine MenuButton template
            MenuButton[] existingButtons = cloned.GetComponentsInChildren<MenuButton>(true);
            MenuButton? templateBtn = null;
            for (int i = 0; i < existingButtons.Length; i++)
            {
                var b = existingButtons[i];
                if (b == null) continue;
                if (cloned.backButton != null && (b == cloned.backButton || b.gameObject == cloned.backButton.gameObject))
                {
                    _backButton = b;
                    continue;
                }
                if (templateBtn == null)
                {
                    templateBtn = b;
                    _buttonContainer = b.transform.parent;
                }
            }

            if (templateBtn == null || _buttonContainer == null)
                throw new InvalidOperationException("Could not locate MenuButton template inside optionsMenuScreen.");

            // Capture Silksong's authentic native menu Font directly from the cloned Options button
            Text? templateText = templateBtn.GetComponentInChildren<Text>(true);
            if (templateText != null && templateText.font != null)
                _nativeMenuFont = templateText.font;

            // Keep an inactive pristine template copy for instantiating our rows
            _menuButtonTemplate = Instantiate(templateBtn.gameObject, cloned.transform);
            _menuButtonTemplate.name = "BT_MenuButtonTemplate";
            _menuButtonTemplate.SetActive(false);

            // Destroy all original Options buttons (Audio/Video/Game/Keyboard/Controller) except our Back button
            for (int i = 0; i < existingButtons.Length; i++)
            {
                var b = existingButtons[i];
                if (b == null) continue;
                if (_backButton != null && b == _backButton) continue;
                Destroy(b.gameObject);
            }

            // Wire Back button to close our Coop MenuScreen with native fade transition
            if (_backButton != null)
            {
                WireNativeButton(_backButton, NativeTextHelper.T("返回", "BACK"), OnBackPressed);
            }

            // Add a clean Silksong-styled native TMP status line directly above the button stack
            CreateStatusBanner(cloned.transform, _buttonContainer);

            // Create Lobby MenuButtons (exact clones of native Options MenuButtons!)
            _btnBackend = CreateRowButton("BT_Row_Backend", OnToggleBackend);
            _btnPrimaryAction = CreateRowButton("BT_Row_Primary", OnPrimaryAction);
            _btnSecondaryAction = CreateRowButton("BT_Row_Secondary", OnSecondaryAction);
            _btnTertiaryAction = CreateRowButton("BT_Row_Tertiary", OnTertiaryAction);
            _btnWarpPeer = CreateRowButton("BT_Row_WarpPeer", OnWarpPeer);
            _btnSettingsOrDisconnect = CreateRowButton("BT_Row_SettingsOrDisconnect", OnSettingsOrDisconnect);

            // Create Inline Settings MenuButtons (accessible via "玩法设置" right inside the same native screen!)
            _btnOptBossHp = CreateRowButton("BT_Opt_BossHp", OnCycleBossHp);
            _btnOptEnemyHp = CreateRowButton("BT_Opt_EnemyHp", OnCycleEnemyHp);
            _btnOptSparring = CreateRowButton("BT_Opt_Sparring", OnToggleSparring);
            _btnOptWorldSync = CreateRowButton("BT_Opt_WorldSync", OnToggleWorldSync);
            _btnOptAudio = CreateRowButton("BT_Opt_Audio", OnToggleAudio);
            _btnOptMap = CreateRowButton("BT_Opt_Map", OnToggleMap);
            _btnOptNameplates = CreateRowButton("BT_Opt_Nameplates", OnToggleNameplates);
            _btnOptBackToLobby = CreateRowButton("BT_Opt_BackToLobby", () =>
            {
                _showingSettingsSubPage = false;
                RefreshCoopScreenRows();
                SelectDefaultHighlight();
            });

            RefreshCoopScreenRows();
        }

        private void CreateStatusBanner(Transform screenRoot, Transform buttonContainer)
        {
            var go = new GameObject("BT_StatusBanner", typeof(RectTransform));
            go.transform.SetParent(buttonContainer, false);
            go.transform.SetAsFirstSibling();

            var le = go.AddComponent<LayoutElement>();
            le.minHeight = 46f;
            le.preferredHeight = 46f;

            var txt = go.AddComponent<Text>();
            txt.font = _nativeMenuFont;
            txt.fontSize = 24;
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = new Color(0.95f, 0.86f, 0.62f, 0.94f);
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            _statusBanner = txt;
        }

        private MenuButton CreateRowButton(string name, Action onClick)
        {
            GameObject go = Instantiate(_menuButtonTemplate!, _buttonContainer!);
            go.name = name;
            go.SetActive(true);
            var btn = go.GetComponent<MenuButton>();
            WireNativeButton(btn, string.Empty, onClick);
            return btn;
        }

        private void WireNativeButton(MenuButton btn, string label, Action onClick)
        {
            btn.enabled = true;
            btn.interactable = true;
            btn.buttonType = MenuButton.MenuButtonType.Activate;
            btn.cancelAction = CancelAction.DoNothing;

            // Replace OnSubmitPressed cleanly so native cursors, flashEffect, and MenuAudioController all work!
            btn.OnSubmitPressed = new UnityEvent();
            btn.OnSubmitPressed.AddListener(() => onClick());

            // Wire Gamepad B / Keyboard Esc cancel via EventTrigger (plays native cancel sound!)
            var trigger = btn.GetComponent<EventTrigger>();
            if (trigger == null) trigger = btn.gameObject.AddComponent<EventTrigger>();
            trigger.triggers.RemoveAll(e => e.eventID == EventTriggerType.Cancel);
            var cancelEntry = new EventTrigger.Entry { eventID = EventTriggerType.Cancel };
            cancelEntry.callback.AddListener(_ => OnBackPressed());
            trigger.triggers.Add(cancelEntry);

            if (!string.IsNullOrEmpty(label))
                NativeTextHelper.SetNativeButtonLabel(btn.gameObject, label);
        }

        // =====================================================================
        // 2. Inject Native "联机" Entry into Main Menu & Pause Menu
        // =====================================================================

        private void InjectMainMenuEntry(UIManager ui)
        {
            if (ui.mainMenuButtons == null || ui.mainMenuButtons.optionsButton == null) return;
            MenuButton optBtn = ui.mainMenuButtons.optionsButton;

            GameObject clone = Instantiate(optBtn.gameObject, optBtn.transform.parent);
            clone.name = "BetterTogether_MainMenuButton";
            clone.transform.SetSiblingIndex(optBtn.transform.GetSiblingIndex() + 1);

            var mb = clone.GetComponent<MenuButton>();
            if (mb == null) return;

            mb.enabled = true;
            mb.interactable = true;
            mb.buttonType = MenuButton.MenuButtonType.Proceed;
            mb.OnSubmitPressed = new UnityEvent();
            mb.OnSubmitPressed.AddListener(() => OpenCoopMenu(fromPause: false));
            NativeTextHelper.SetNativeButtonLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            // Splice cleanly into Silksong's explicit Gamepad vertical navigation!
            Navigation optNav = optBtn.navigation;
            Selectable? belowOpt = optNav.selectOnDown;

            Navigation coopNav = mb.navigation;
            coopNav.mode = Navigation.Mode.Explicit;
            coopNav.selectOnUp = optBtn;
            coopNav.selectOnDown = belowOpt;
            mb.navigation = coopNav;

            optNav.selectOnDown = mb;
            optBtn.navigation = optNav;

            if (belowOpt != null)
            {
                Navigation belowNav = belowOpt.navigation;
                belowNav.selectOnUp = mb;
                belowOpt.navigation = belowNav;
            }

            _mainMenuEntry = mb;
        }

        private void InjectPauseMenuEntry(UIManager ui)
        {
            if (ui.pauseMenuScreen == null) return;
            Transform? optT = FindChildByNameContains(ui.pauseMenuScreen.transform, "Options");
            if (optT == null) return;

            GameObject clone = Instantiate(optT.gameObject, optT.parent);
            clone.name = "BetterTogether_PauseMenuButton";
            clone.transform.SetSiblingIndex(optT.GetSiblingIndex() + 1);

            // Remove PauseMenuButton if present so clicking opens Coop Menu instead of Options
            var pmb = clone.GetComponent<PauseMenuButton>();
            if (pmb != null) DestroyImmediate(pmb);

            var mb = clone.GetComponent<MenuButton>() ?? clone.AddComponent<MenuButton>();
            mb.enabled = true;
            mb.interactable = true;
            mb.buttonType = MenuButton.MenuButtonType.Proceed;
            mb.OnSubmitPressed = new UnityEvent();
            mb.OnSubmitPressed.AddListener(() => OpenCoopMenu(fromPause: true));
            NativeTextHelper.SetNativeButtonLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            // Splice into Pause Menu gamepad navigation
            var optSel = optT.GetComponent<Selectable>();
            if (optSel != null)
            {
                Navigation optNav = optSel.navigation;
                Selectable? below = optNav.selectOnDown;

                Navigation myNav = mb.navigation;
                myNav.mode = Navigation.Mode.Explicit;
                myNav.selectOnUp = optSel;
                myNav.selectOnDown = below;
                mb.navigation = myNav;

                optNav.selectOnDown = mb;
                optSel.navigation = optNav;

                if (below != null)
                {
                    Navigation bNav = below.navigation;
                    bNav.selectOnUp = mb;
                    below.navigation = bNav;
                }
            }

            _pauseMenuEntry = clone;
        }

        // =====================================================================
        // 3. Native Silksong Menu Transitions (Identical to Entering Settings!)
        // =====================================================================

        public void OpenCoopMenu(bool fromPause)
        {
            if (_isOpen || _ui == null || _coopScreen == null) return;
            _openedFromPause = fromPause;
            _showingSettingsSubPage = false;
            RefreshCoopScreenRows();
            StartCoroutine(CoEnterCoopMenu(fromPause));
        }

        private void OnBackPressed()
        {
            if (!_isOpen) return;
            if (_showingSettingsSubPage)
            {
                _showingSettingsSubPage = false;
                RefreshCoopScreenRows();
                SelectDefaultHighlight();
                return;
            }
            StartCoroutine(CoLeaveCoopMenu());
        }

        private IEnumerator CoEnterCoopMenu(bool fromPause)
        {
            var ui = _ui!;
            _isOpen = true;
            var ih = InputHandler.Instance;
            ih?.StopUIInput();

            if (!fromPause)
            {
                if (ui.gameTitle != null)
                    StartCoroutine(FadeSpriteAlpha(ui.gameTitle, 0f, 0.22f));
                if (ui.subtitleFSM != null)
                    ui.subtitleFSM.SendEvent("FADE OUT");
                if (ui.mainMenuScreen != null)
                    yield return StartCoroutine(ui.FadeOutCanvasGroup(ui.mainMenuScreen));
            }
            else if (ui.pauseMenuScreen != null)
            {
                yield return StartCoroutine(ui.HideMenu(ui.pauseMenuScreen));
            }

            yield return StartCoroutine(ui.ShowMenu(_coopScreen!));
            ih?.StartUIInput();
            SelectDefaultHighlight();
        }

        private IEnumerator CoLeaveCoopMenu()
        {
            var ui = _ui!;
            var ih = InputHandler.Instance;
            ih?.StopUIInput();

            if (_coopScreen != null)
                yield return StartCoroutine(ui.HideMenu(_coopScreen));

            _isOpen = false;

            if (_openedFromPause)
            {
                yield return StartCoroutine(ui.GoToPauseMenu());
            }
            else
            {
                yield return StartCoroutine(ui.GoToMainMenu());
            }
        }

        private static IEnumerator FadeSpriteAlpha(SpriteRenderer sr, float targetAlpha, float duration)
        {
            if (sr == null) yield break;
            Color c = sr.color;
            float start = c.a;
            float elapsed = 0f;
            while (elapsed < duration && sr != null)
            {
                elapsed += Time.unscaledDeltaTime;
                c.a = Mathf.Lerp(start, targetAlpha, Mathf.Clamp01(elapsed / duration));
                sr.color = c;
                yield return null;
            }
            if (sr != null)
            {
                c.a = targetAlpha;
                sr.color = c;
            }
        }

        private void SelectDefaultHighlight()
        {
            if (_coopScreen == null) return;
            Selectable? first = _activeRows.Count > 0 ? _activeRows[0] : _backButton;
            if (first != null)
            {
                _coopScreen.defaultHighlight = first;
                if (EventSystem.current != null)
                    EventSystem.current.SetSelectedGameObject(first.gameObject);
            }
        }

        // =====================================================================
        // 4. Dynamic Row Refresh & Gamepad Explicit Navigation Wiring
        // =====================================================================

        private void RefreshCoopScreenRows()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;
            var cfg = rt.Config;

            UpdateStatusBanner(rt);

            // Hide all rows first, then selectively activate and wire navigation
            SetRowActive(_btnBackend, false);
            SetRowActive(_btnPrimaryAction, false);
            SetRowActive(_btnSecondaryAction, false);
            SetRowActive(_btnTertiaryAction, false);
            SetRowActive(_btnWarpPeer, false);
            SetRowActive(_btnSettingsOrDisconnect, false);

            SetRowActive(_btnOptBossHp, false);
            SetRowActive(_btnOptEnemyHp, false);
            SetRowActive(_btnOptSparring, false);
            SetRowActive(_btnOptWorldSync, false);
            SetRowActive(_btnOptAudio, false);
            SetRowActive(_btnOptMap, false);
            SetRowActive(_btnOptNameplates, false);
            SetRowActive(_btnOptBackToLobby, false);

            _activeRows.Clear();

            if (_showingSettingsSubPage)
            {
                ShowRow(_btnOptBossHp, NativeTextHelper.T(
                    $"Boss 血量倍率：+{cfg.BossHpMultiplier.Value:F1}x / 人",
                    $"BOSS HP SCALE: +{cfg.BossHpMultiplier.Value:F1}x / P"));
                ShowRow(_btnOptEnemyHp, NativeTextHelper.T(
                    $"小怪血量倍率：+{cfg.EnemyHpMultiplier.Value:F1}x / 人",
                    $"ENEMY HP SCALE: +{cfg.EnemyHpMultiplier.Value:F1}x / P"));
                ShowRow(_btnOptSparring, NativeTextHelper.T(
                    $"队友切磋碰撞箱（无伤害）：{(cfg.EnableSparringHitbox.Value ? "开启" : "关闭")}",
                    $"ZERO-DAMAGE SPARRING HITBOX: {(cfg.EnableSparringHitbox.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptWorldSync, NativeTextHelper.T(
                    $"世界机关进度同步：{(cfg.SyncWorldProgress.Value ? "开启" : "关闭")}",
                    $"SYNC WORLD PROGRESS: {(cfg.SyncWorldProgress.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptAudio, NativeTextHelper.T(
                    $"队友音效同步：{(cfg.EnableRemoteAudio.Value ? "开启" : "关闭")}",
                    $"TEAMMATE SFX: {(cfg.EnableRemoteAudio.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptMap, NativeTextHelper.T(
                    $"地图队友标点：{(cfg.EnableMapIcons.Value ? "开启" : "关闭")}",
                    $"MAP COMPASS PINS: {(cfg.EnableMapIcons.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptNameplates, NativeTextHelper.T(
                    $"队友头顶名牌：{(cfg.ShowNameplates.Value ? "开启" : "关闭")}",
                    $"OVERHEAD NAMEPLATES: {(cfg.ShowNameplates.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptBackToLobby, NativeTextHelper.T("返回联机大厅", "BACK TO LOBBY"));
            }
            else if (!s.IsActive && s.ConnectionState != ConnectionState.Connecting)
            {
                bool isSteam = cfg.PreferredBackend.Value == TransportBackend.SteamSockets;
                ShowRow(_btnBackend, isSteam
                    ? NativeTextHelper.T("联机方式：Steam 好友 (Valve SDR)", "BACKEND: STEAM FRIENDS (SDR)")
                    : NativeTextHelper.T("联机方式：房码 / 局域网 (iroh P2P)", "BACKEND: ROOM CODE / LAN (IROH)"));

                ShowRow(_btnPrimaryAction, isSteam
                    ? NativeTextHelper.T("创建 Steam 好友房间", "CREATE STEAM LOBBY")
                    : NativeTextHelper.T("创建房间（自动复制房码）", "HOST ROOM (COPY CODE)"));

                if (!isSteam)
                {
                    ShowRow(_btnSecondaryAction, NativeTextHelper.T("从剪贴板粘贴房码加入", "JOIN FROM CLIPBOARD CODE"));

                    if (s.DiscoveredLanRooms.Count > 0)
                    {
                        _selectedLanIndex %= s.DiscoveredLanRooms.Count;
                        var lan = s.DiscoveredLanRooms[_selectedLanIndex];
                        ShowRow(_btnTertiaryAction, NativeTextHelper.T(
                            $"加入局域网房间：{lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})",
                            $"JOIN LAN: {lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})"));
                    }
                }

                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("联机玩法设置", "COOP GAMEPLAY SETTINGS"));
            }
            else if (s.ConnectionState == ConnectionState.Connecting)
            {
                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("取消连接", "CANCEL CONNECTION"));
            }
            else
            {
                // Connected or Hosting
                if (s.IsHost)
                {
                    if (s.ActiveBackend == TransportBackend.SteamSockets)
                        ShowRow(_btnPrimaryAction, NativeTextHelper.T("邀请 Steam 好友", "INVITE STEAM FRIENDS"));
                    else
                        ShowRow(_btnPrimaryAction, NativeTextHelper.T("复制房间码到剪贴板", "COPY ROOM CODE"));
                }
                else
                {
                    ShowRow(_btnPrimaryAction, NativeTextHelper.T(
                        "载入房主存档并汇合（本地写保护）",
                        "LOAD HOST SAVE & WARP (SAFE)"));
                    ShowRow(_btnSecondaryAction, NativeTextHelper.T(
                        "仅同步房主世界进度",
                        "SYNC HOST WORLD ONLY"));
                }

                if (s.RemotePeers.Count > 0)
                {
                    var peer = GetSelectedPeer(s);
                    if (peer != null)
                    {
                        ShowRow(_btnWarpPeer, NativeTextHelper.T(
                            $"传送至队友：{peer.Name} ({peer.SceneName})",
                            $"WARP TO: {peer.Name} ({peer.SceneName})"));
                    }
                }

                ShowRow(_btnTertiaryAction, NativeTextHelper.T("联机玩法设置", "COOP GAMEPLAY SETTINGS"));
                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("断开联机", "DISCONNECT"));
            }

            WireVerticalNavigation();
        }

        private void WireVerticalNavigation()
        {
            var navList = new List<Selectable>(_activeRows.Count + 1);
            for (int i = 0; i < _activeRows.Count; i++) navList.Add(_activeRows[i]);
            if (_backButton != null) navList.Add(_backButton);

            for (int i = 0; i < navList.Count; i++)
            {
                Selectable cur = navList[i];
                Navigation nav = cur.navigation;
                nav.mode = Navigation.Mode.Explicit;
                nav.selectOnUp = navList[(i - 1 + navList.Count) % navList.Count];
                nav.selectOnDown = navList[(i + 1) % navList.Count];
                cur.navigation = nav;
            }

            if (_coopScreen != null && navList.Count > 0)
                _coopScreen.defaultHighlight = navList[0];
        }

        private void UpdateStatusBanner(BridgeRuntime rt)
        {
            if (_statusBanner == null) return;
            var s = rt.Session;

            if (s.IsActive)
            {
                string role = s.IsHost ? NativeTextHelper.T("房主", "HOST") : NativeTextHelper.T("队友", "GUEST");
                string path = s.PathKind switch
                {
                    ConnectionPathKind.Direct => "Direct P2P",
                    ConnectionPathKind.Relay => "Relay",
                    ConnectionPathKind.Mixed => "Direct+Relay",
                    _ => s.ActiveBackend == TransportBackend.SteamSockets ? "Steam SDR" : "P2P",
                };
                string guard = rt.WorldSaveSync.DiskSaveGuardActive
                    ? NativeTextHelper.T(" · 本地存档写保护中", " · LOCAL SAVE PROTECTED")
                    : string.Empty;
                string notice = string.IsNullOrEmpty(s.StatusNotice) ? string.Empty : $"\n{s.StatusNotice}";
                _statusBanner.text = $"{role} · {s.TotalPlayerCount}P · {path} · {s.RttMs}ms{guard}{notice}";
            }
            else if (!string.IsNullOrEmpty(s.StatusNotice))
            {
                _statusBanner.text = s.StatusNotice;
            }
            else
            {
                int lanCount = s.DiscoveredLanRooms.Count;
                _statusBanner.text = lanCount > 0
                    ? NativeTextHelper.T($"已自动发现 {lanCount} 个局域网房间", $"Found {lanCount} LAN room(s)")
                    : NativeTextHelper.T("未联机 · 支持手柄全流程操作 · 零伤害切磋碰撞箱已启用", "Offline · Full Gamepad Support · Zero-Damage Sparring Enabled");
            }
        }

        // =====================================================================
        // 5. Button Actions
        // =====================================================================

        private void OnToggleBackend()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            rt.Config.PreferredBackend.Value =
                rt.Config.PreferredBackend.Value == TransportBackend.IrohP2p
                    ? TransportBackend.SteamSockets
                    : TransportBackend.IrohP2p;
            RefreshCoopScreenRows();
        }

        private void OnPrimaryAction()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;

            if (!s.IsActive)
            {
                string roomName = rt.Config.DefaultRoomName.Value;
                string pin = rt.Config.DefaultRoomPin.Value;
                string playerName = rt.Config.PlayerName.Value;

                if (rt.Config.PreferredBackend.Value == TransportBackend.SteamSockets)
                {
                    rt.HostSteamRoom(roomName, pin);
                }
                else if (rt.HostIrohRoom(roomName, pin, playerName))
                {
                    SetClipboardText(s.ActiveTicket);
                    rt.SetNotice(NativeTextHelper.T("房间已创建，房码已复制到剪贴板！", "Room hosted! Ticket copied to clipboard."));
                }
            }
            else if (s.IsHost)
            {
                if (s.ActiveBackend == TransportBackend.SteamSockets)
                {
                    rt.SteamAdapter.OpenSteamInviteOverlay();
                }
                else if (!string.IsNullOrEmpty(s.ActiveTicket))
                {
                    SetClipboardText(s.ActiveTicket);
                    rt.SetNotice(NativeTextHelper.T("房码已复制到剪贴板！发给好友粘贴即可加入", "Ticket copied to clipboard!"));
                }
            }
            else
            {
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.FullHostSave);
            }

            RefreshCoopScreenRows();
        }

        private void OnSecondaryAction()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive)
            {
                string clip = GetClipboardText().Trim();
                if (string.IsNullOrEmpty(clip))
                {
                    rt.SetNotice(NativeTextHelper.T("剪贴板为空，请先复制房主发来的 BT1-... 房码", "Clipboard is empty. Copy a BT1-... ticket first."));
                }
                else
                {
                    rt.JoinIrohRoom(clip, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
                }
            }
            else if (!rt.Session.IsHost)
            {
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.HostWorldOnly);
            }

            RefreshCoopScreenRows();
        }

        private void OnTertiaryAction()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive)
            {
                if (rt.Session.DiscoveredLanRooms.Count > 0)
                {
                    var lan = rt.Session.DiscoveredLanRooms[_selectedLanIndex % rt.Session.DiscoveredLanRooms.Count];
                    rt.JoinIrohRoom(lan.Ticket, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
                }
            }
            else
            {
                _showingSettingsSubPage = true;
                RefreshCoopScreenRows();
                SelectDefaultHighlight();
            }
        }

        private void OnWarpPeer()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var peer = GetSelectedPeer(rt.Session);
            if (peer == null) return;

            rt.WorldSaveSync.RequestTeleportTo(peer.PlayerId);
            _selectedPeerIndex++;
            RefreshCoopScreenRows();
        }

        private void OnSettingsOrDisconnect()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive && rt.Session.ConnectionState != ConnectionState.Connecting)
            {
                _showingSettingsSubPage = true;
                RefreshCoopScreenRows();
                SelectDefaultHighlight();
            }
            else
            {
                rt.Disconnect("user disconnect");
                RefreshCoopScreenRows();
            }
        }

        private void OnCycleBossHp()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            float next = cfg.BossHpMultiplier.Value + 0.5f;
            if (next > 3.01f) next = 0f;
            cfg.BossHpMultiplier.Value = (float)Math.Round(next, 1);
            RefreshCoopScreenRows();
        }

        private void OnCycleEnemyHp()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            float next = cfg.EnemyHpMultiplier.Value + 0.5f;
            if (next > 3.01f) next = 0f;
            cfg.EnemyHpMultiplier.Value = (float)Math.Round(next, 1);
            RefreshCoopScreenRows();
        }

        private void OnToggleSparring()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableSparringHitbox.Value = !cfg.EnableSparringHitbox.Value;
            RefreshCoopScreenRows();
        }

        private void OnToggleWorldSync()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.SyncWorldProgress.Value = !cfg.SyncWorldProgress.Value;
            RefreshCoopScreenRows();
        }

        private void OnToggleAudio()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableRemoteAudio.Value = !cfg.EnableRemoteAudio.Value;
            RefreshCoopScreenRows();
        }

        private void OnToggleMap()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableMapIcons.Value = !cfg.EnableMapIcons.Value;
            RefreshCoopScreenRows();
        }

        private void OnToggleNameplates()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.ShowNameplates.Value = !cfg.ShowNameplates.Value;
            RefreshCoopScreenRows();
        }

        // =====================================================================
        // 6. Subtle Borderless Native TMP In-Game HUD
        // =====================================================================

        private void BuildInGameHud(UIManager ui)
        {
            if (ui.UICanvas == null) return;
            var go = new GameObject("BT_InGameHudStatus", typeof(RectTransform));
            go.transform.SetParent(ui.UICanvas.transform, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(28f, -20f);
            rt.sizeDelta = new Vector2(560f, 44f);

            var txt = go.AddComponent<Text>();
            txt.font = _nativeMenuFont;
            txt.fontSize = 24;
            txt.alignment = TextAnchor.UpperLeft;
            txt.color = new Color(0.95f, 0.87f, 0.65f, 0.88f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.88f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            go.SetActive(false);
            _inGameHudText = txt;
        }

        private void RefreshInGameHud()
        {
            if (_inGameHudText == null) return;
            var rt = BridgeRuntime.Instance;
            bool inMenu = GameManager.instance != null && GameManager.instance.IsMenuScene();
            bool show = rt != null && rt.Session.IsActive && !inMenu && !_isOpen;
            if (_inGameHudText.gameObject.activeSelf != show)
                _inGameHudText.gameObject.SetActive(show);

            if (!show || rt == null) return;
            var s = rt.Session;
            string path = s.PathKind == ConnectionPathKind.Direct ? "P2P" : "Relay";
            _inGameHudText.text = NativeTextHelper.T(
                $"联机 {s.TotalPlayerCount}人 · {path} {s.RttMs}ms",
                $"Coop {s.TotalPlayerCount}P · {path} {s.RttMs}ms");
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        private void ShowRow(MenuButton? btn, string text)
        {
            if (btn == null) return;
            btn.gameObject.SetActive(true);
            NativeTextHelper.SetNativeButtonLabel(btn.gameObject, text);
            _activeRows.Add(btn);
        }

        private static void SetRowActive(MenuButton? btn, bool active)
        {
            if (btn != null && btn.gameObject.activeSelf != active)
                btn.gameObject.SetActive(active);
        }

        private RemotePeerState? GetSelectedPeer(SessionModel s)
        {
            if (s.RemotePeers.Count == 0) return null;
            int idx = _selectedPeerIndex % s.RemotePeers.Count;
            int i = 0;
            foreach (var kv in s.RemotePeers)
            {
                if (i == idx) return kv.Value;
                i++;
            }
            return null;
        }

        private static Transform? FindChildByNameContains(Transform root, string substr)
        {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t != root && t.name.IndexOf(substr, StringComparison.OrdinalIgnoreCase) >= 0)
                    return t;
            }
            return null;
        }

        private static readonly System.Reflection.PropertyInfo? ClipboardProp =
            Type.GetType("UnityEngine.GUIUtility, UnityEngine.IMGUIModule")?.GetProperty("systemCopyBuffer");

        private static string GetClipboardText()
        {
            try { return ClipboardProp?.GetValue(null) as string ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static void SetClipboardText(string value)
        {
            try { ClipboardProp?.SetValue(null, value ?? string.Empty); }
            catch { }
        }
    }
}
