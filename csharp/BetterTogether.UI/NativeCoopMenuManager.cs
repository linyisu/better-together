using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Logging;
using BetterTogether.Bridge;
using BetterTogether.Bridge.Sync;
using BetterTogether.Native;
using GlobalEnums;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    /// <summary>
    /// Native Silksong Menu Architecture modeled on Silksong's `UIManager` + `Silksong.ModMenu`'s
    /// `SimpleMenuScreen` & `MenuScreenNavigation` stack:
    ///
    /// 1. Clean `SimpleMenuScreen`-style layout: Both `_coopScreen` ("联机") and `_settingsScreen` ("联机设置")
    ///    clone `optionsMenuScreen`'s pure outer shell (`Title`, `topFleur`, `bottomFleur`, `backButton`),
    ///    strip `MenuButtonList` (preventing `Awake` from wiping `defaultHighlight` or `OnEnable` from spawning
    ///    competing `SelectDelayed` coroutines), and mount a mathematically centered `VerticalLayoutGroup`
    ///    with Silksong's exact native 1080p row pitch (`86px` for buttons, `72px` for settings).
    /// 2. Geometric bounds auto-centering on `MenuOptionHorizontal`: Measures the exact left-title `xMin` and
    ///    right-cursor/value `xMax` inside each slot so `无伤切磋碰撞 ...... < 开启 >` is 100% centered at `x = 0`.
    /// 3. Step-by-step debounced navigation stack: `ESC` / Gamepad `B` / `返回` always pops exactly ONE level
    ///    (`联机设置 -> 联机 -> 暂停菜单 / 主菜单`) with zero cursor jumping.
    /// 4. Self-healing scene/UIManager lifecycle: Re-injects automatically on `UIManager.Start`, `SceneInit`,
    ///    `SceneManager.activeSceneChanged`, and after returning from Credits (`Menu_Credits`) or Save-Quit.
    /// </summary>
    public sealed class NativeCoopMenuManager : MonoBehaviour
    {
        public static NativeCoopMenuManager? Instance { get; private set; }

        private static readonly FieldInfo? EntriesField =
            typeof(MenuButtonList).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? LastSelectedField =
            typeof(MenuButtonList).GetField("lastSelected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly Type? EntryType =
            typeof(MenuButtonList).GetNestedType("Entry", BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? EntrySelectableField =
            EntryType?.GetField("selectable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? MenuSelectableEventTriggerField =
            typeof(MenuSelectable).GetField("eventTrigger", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? MenuSelectableHasCancelField =
            typeof(MenuSelectable).GetField("hasCancelEventTrigger", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? PauseFlashEffectField =
            typeof(PauseMenuButton).GetField("flashEffect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly FieldInfo? PauseButtonTypeField =
            typeof(PauseMenuButton).GetField("pauseButtonType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo? ForceDeselectMethod =
            typeof(MenuSelectable).GetMethod("ForceDeselect", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo? PlaySubmitSoundMethod =
            typeof(MenuSelectable).GetMethod("PlaySubmitSound", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly MethodInfo? PlayCancelSoundMethod =
            typeof(MenuSelectable).GetMethod("PlayCancelSound", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private enum CoopScreenId
        {
            Lobby = 1,
            Settings = 2,
        }

        private readonly Stack<CoopScreenId> _screenStack = new Stack<CoopScreenId>(4);

        public bool IsAnyCoopScreenOpen => _screenStack.Count > 0 || _isTransitioning;

        private ManualLogSource _log = null!;
        private UIManager? _ui;
        private bool _isTransitioning;
        private float _transitionStartedAt;
        private bool _openedFromPause;
        private bool _pendingPopAfterTransition;
        private bool _lobbyDirty;
        private bool _sessionSubscribed;
        private bool _lobbyCenteredOnce;
        private bool _settingsCenteredOnce;
        private Coroutine? _titleFadeRoutine;

        private int _lastBackFrame = -100;
        private float _lastBackTime = -10f;
        private int _lastActionFrame = -100;
        private float _lastActionTime = -10f;
        private int _copyCount;
        private Task<string>? _pendingClipboardJoinTask;
        private bool _pendingClipboardJoinIsDirectLan;
        private bool _isEditingIp;
        private int _ipEditStartedFrame = -100;
        private string _ipInputBuffer = string.Empty;
        private Task<string>? _pendingIpPasteTask;
        private float _lastLifecycleCheckTime;
        private float _lastHudRefreshTime;

        // Main Menu & Pause Menu Native Entries
        private MenuButton? _mainMenuEntry;
        private MenuButtonList? _mainMenuList;
        private PauseMenuButton? _pauseMenuEntry;
        private MenuButtonList? _pauseMenuList;
        private float _pauseNativeStepY;

        // Shared Templates & Native Font (UICanvas reference resolution is 2732x1536, ~0.703x on 1080p)
        private GameObject? _buttonTemplate;
        private GameObject? _horizOptionTemplate;
        private Font? _nativeFont;
        private int _nativeButtonFontSize = 48;

        // Screen 1: Coop Lobby Screen
        private MenuScreen? _coopScreen;
        private RectTransform? _coopContentColumn;
        private MenuButton? _coopBackBtn;
        private Text? _bottomNoteText;

        private RectTransform? _slotMode;
        private RectTransform? _slotPrimary;
        private RectTransform? _slotDirectIp;
        private RectTransform? _slotSecondary;
        private RectTransform? _slotLanJoin;
        private RectTransform? _slotWarpPeer;
        private RectTransform? _slotOpenSettings;
        private RectTransform? _slotDisconnect;

        private MenuButton? _rowMode;
        private MenuButton? _rowPrimary;
        private MenuButton? _rowDirectIp;
        private MenuButton? _rowSecondary;
        private MenuButton? _rowLanJoin;
        private MenuButton? _rowWarpPeer;
        private MenuButton? _rowOpenSettings;
        private MenuButton? _rowDisconnect;
        private readonly List<Selectable> _lobbyVisibleSelectables = new List<Selectable>(8);

        // Screen 2: Coop Settings Screen
        private MenuScreen? _settingsScreen;
        private RectTransform? _settingsContentColumn;
        private MenuButton? _settingsBackBtn;
        private readonly List<(RectTransform Slot, Transform Inner, MenuOptionHorizontal Opt)> _settingsRowRecords =
            new List<(RectTransform, Transform, MenuOptionHorizontal)>(8);
        private readonly Dictionary<MenuOptionHorizontal, Action<int>> _optionCallbacks =
            new Dictionary<MenuOptionHorizontal, Action<int>>(8);
        private readonly List<Selectable> _settingsVisibleSelectables = new List<Selectable>(10);

        private MenuOptionHorizontal? _optSparring;
        private MenuOptionHorizontal? _optBossHp;
        private MenuOptionHorizontal? _optEnemyHp;
        private MenuOptionHorizontal? _optWorldSync;
        private MenuOptionHorizontal? _optAudio;
        private MenuOptionHorizontal? _optMap;
        private MenuOptionHorizontal? _optNameplates;
        private MenuOptionHorizontal? _optCloakColor;

        private static readonly float[] BossHpSteps = { 0f, 0.5f, 1.0f, 1.5f, 2.0f, 3.0f };
        private static readonly float[] EnemyHpSteps = { 0f, 0.5f, 1.0f, 1.5f, 2.0f };
        private static readonly float[] CloakHuePresets = { 0.00f, 0.56f, 0.34f, -0.24f, 0.11f, -0.10f, 0.45f, 0.05f };

        // Subtle Focus Recovery State (only if mouse clicks empty space)
        private Selectable? _lastValidLobbySelection;
        private Selectable? _lastValidSettingsSelection;
        private int _selectedLanIdx;
        private int _selectedSteamLobbyIdx;
        private int _selectedPeerIdx;

        // Minimal borderless in-game HUD
        private Text? _inGameHudText;

        public void Initialize(ManualLogSource log)
        {
            Instance = this;
            _log = log;
            SceneManager.activeSceneChanged += OnActiveSceneChanged;
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= OnActiveSceneChanged;
            if (BridgeRuntime.Instance != null && _sessionSubscribed)
            {
                BridgeRuntime.Instance.OnSessionChanged -= OnSessionStateChanged;
                BridgeRuntime.Instance.OnIrohRoomHosted -= OnIrohRoomHosted;
                BridgeRuntime.Instance.OnGameplayEntryStarting -= OnGameplayEntryStarting;
            }
            if (Instance == this) Instance = null;
        }

        public bool IsPauseCoopButton(PauseMenuButton btn) => btn != null && btn == _pauseMenuEntry;

        private void OnActiveSceneChanged(Scene oldScene, Scene newScene)
        {
            // Automatically close any open Coop overlay when transitioning into a gameplay scene
            if (IsAnyCoopScreenOpen && GameManager.instance != null && !GameManager.instance.IsMenuScene())
            {
                CloseAllCoopScreensForGameplay(unpauseIfNeeded: false);
            }

            // Force immediate re-check on scene transitions (e.g. Menu_Credits -> Menu_Title, Quit_To_Menu -> Menu_Title)
            _lastLifecycleCheckTime = -10f;
            EnsureLifecycleHealthy(UIManager.instance);
        }

        public void CloseAllCoopScreensForGameplay(bool unpauseIfNeeded)
        {
            if (_isEditingIp) ExitIpEditMode(cancelled: true);
            bool wasFromPause = _openedFromPause;
            StopAllCoroutines();
            _titleFadeRoutine = null;
            _isTransitioning = false;
            _pendingPopAfterTransition = false;
            _lobbyDirty = false;
            _screenStack.Clear();

            if (_settingsScreen != null && _settingsScreen.gameObject.activeSelf)
                _settingsScreen.gameObject.SetActive(false);
            if (_coopScreen != null && _coopScreen.gameObject.activeSelf)
                _coopScreen.gameObject.SetActive(false);

            EventSystem.current?.SetSelectedGameObject(null);

            if (unpauseIfNeeded && wasFromPause && GameManager.instance != null && GameManager.instance.isPaused)
            {
                // Run on GameManager so StopAllCoroutines on NativeCoopMenuManager never interrupts unpausing.
                GameManager.instance.StartCoroutine(GameManager.instance.PauseGameToggle(false));
            }
        }

        private void OnGameplayEntryStarting(bool unpauseIfNeeded)
        {
            if (IsAnyCoopScreenOpen)
            {
                CloseAllCoopScreensForGameplay(unpauseIfNeeded);
            }
            else if (unpauseIfNeeded && GameManager.instance != null && GameManager.instance.isPaused)
            {
                GameManager.instance.StartCoroutine(GameManager.instance.PauseGameToggle(false));
            }
        }

        internal void OnUIManagerReady(UIManager ui)
        {
            EnsureLifecycleHealthy(ui);
        }

        internal void OnMainMenuConfigured(MainMenuOptions mmo)
        {
            if (mmo == null) return;
            EnsureLifecycleHealthy(UIManager.instance);
            RepairMainMenuNavigation();
        }

        private void Update()
        {
            // 0. Transition timeout failsafe: if a yielded UIManager coroutine ever threw, never permanently lock UI input/ESC.
            if (_isTransitioning && Time.unscaledTime - _transitionStartedAt > 3.5f)
            {
                _log.LogWarning("Coop menu transition timed out; recovering UI input and state.");
                _isTransitioning = false;
                _pendingPopAfterTransition = false;
                InputHandler.Instance?.StartUIInput();
            }

            // 0b. Inline Direct LAN IP text input capture
            if (_isEditingIp)
            {
                TickInlineIpEditor();
                return;
            }

            // 0c. Poll non-blocking clipboard read for "Join from Clipboard"
            if (_pendingClipboardJoinTask != null && _pendingClipboardJoinTask.IsCompleted)
            {
                Task<string> task = _pendingClipboardJoinTask;
                bool isDirect = _pendingClipboardJoinIsDirectLan;
                _pendingClipboardJoinTask = null;
                var rt = BridgeRuntime.Instance;
                if (rt != null)
                {
                    string clip = task.IsFaulted ? string.Empty : (task.Result ?? string.Empty).Trim();
                    if (task.IsFaulted)
                        _ = task.Exception;

                    if (string.IsNullOrEmpty(clip))
                    {
                        rt.SetNotice(isDirect
                            ? NativeTextHelper.T("剪贴板为空，请先复制主机 IP（如 192.168.1.23）", "Clipboard empty")
                            : NativeTextHelper.T("剪贴板为空，请先复制 BT1-... 房码", "Clipboard empty"));
                    }
                    else if (isDirect)
                    {
                        _ipInputBuffer = clip;
                        rt.JoinDirectLanRoom(clip, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
                    }
                    else
                    {
                        rt.JoinIrohRoom(clip, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
                    }
                }
            }

            // 1. Continuous self-healing lifecycle check (never stops working after Credits or Save-Quit!)
            if (Time.unscaledTime - _lastLifecycleCheckTime >= 0.2f)
            {
                _lastLifecycleCheckTime = Time.unscaledTime;
                EnsureLifecycleHealthy(UIManager.instance);

                if (_screenStack.Count == 0 && !_isTransitioning)
                {
                    if (_ui?.mainMenuScreen != null && _ui.mainMenuScreen.gameObject.activeInHierarchy)
                        RepairMainMenuNavigation();
                    if (_ui?.pauseMenuScreen != null && _ui.pauseMenuScreen.gameObject.activeInHierarchy)
                        RepairPauseMenuNavigation();
                }
            }

            // 2. Gentle Focus Guardian ONLY when idle inside an open Coop screen (never fights transitions!)
            if (_screenStack.Count > 0 && !_isTransitioning && (_ui == null || !_ui.IsFadingMenu))
            {
                MaintainActiveCoopFocus();
            }

            // 3. Lightweight text-only refresh for subtle HUD & bottom note
            if (Time.unscaledTime - _lastHudRefreshTime >= 0.5f)
            {
                _lastHudRefreshTime = Time.unscaledTime;
                RefreshInGameHudTextOnly();
                if (_screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby && !_isTransitioning)
                    RefreshBottomNoteTextOnly();
            }
        }

        // =====================================================================
        // 1. Self-Healing Lifecycle (Survives Credits, Cutscenes, & Quit-to-Menu)
        // =====================================================================

        private void EnsureLifecycleHealthy(UIManager? ui)
        {
            var rt = BridgeRuntime.Instance;
            if (ui == null || rt == null) return;

            if (!_sessionSubscribed)
            {
                rt.OnSessionChanged += OnSessionStateChanged;
                rt.OnIrohRoomHosted += OnIrohRoomHosted;
                rt.OnGameplayEntryStarting += OnGameplayEntryStarting;
                _ipInputBuffer = rt.Config.LastDirectIp.Value ?? string.Empty;
                _sessionSubscribed = true;
            }

            // Detect UIManager replacement (happens after Menu_Credits or Quit_To_Menu!)
            if (_ui != ui)
            {
                bool wasTransitioning = _isTransitioning;
                StopAllCoroutines();
                _titleFadeRoutine = null;
                if (wasTransitioning)
                    InputHandler.Instance?.StartUIInput();
                if (_buttonTemplate != null) Destroy(_buttonTemplate);
                if (_horizOptionTemplate != null) Destroy(_horizOptionTemplate);
                _ui = ui;
                _screenStack.Clear();
                _isTransitioning = false;
                _pendingPopAfterTransition = false;
                _lobbyDirty = false;
                _lobbyCenteredOnce = false;
                _settingsCenteredOnce = false;
                _lastValidLobbySelection = null;
                _lastValidSettingsSelection = null;
                _coopScreen = null;
                _settingsScreen = null;
                _buttonTemplate = null;
                _horizOptionTemplate = null;
                _mainMenuEntry = null;
                _mainMenuList = null;
                _pauseMenuEntry = null;
                _pauseMenuList = null;
                _pauseNativeStepY = 0f;
                _inGameHudText = null;
                _settingsRowRecords.Clear();
                _optionCallbacks.Clear();
            }

            try
            {
                if (_coopScreen == null && ui.optionsMenuScreen != null)
                    BuildCoopLobbyScreen(ui);

                if (_settingsScreen == null && ui.optionsMenuScreen != null && ui.gameOptionsMenuScreen != null)
                    BuildCoopSettingsScreen(ui);

                if (_mainMenuEntry == null && ui.mainMenuButtons != null && ui.mainMenuButtons.optionsButton != null)
                    TryInjectMainMenu(ui);

                if (_pauseMenuEntry == null && ui.pauseMenuScreen != null)
                    TryInjectPauseMenu(ui);

                if (_inGameHudText == null && ui.UICanvas != null)
                    BuildInGameHud(ui);
            }
            catch (Exception ex)
            {
                _log.LogError($"NativeCoopMenuManager lifecycle init error: {ex}");
            }
        }

        private void OnIrohRoomHosted(string ticket)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || string.IsNullOrEmpty(ticket)) return;
            _copyCount = 1;
            ClipboardHelper.SetText(ticket, _log);
            if (rt.Session.ActiveBackend == TransportBackend.DirectLan)
            {
                rt.SetNotice(NativeTextHelper.T(
                    $"局域网地址 {ticket} 已复制到剪贴板",
                    $"LAN address {ticket} copied to clipboard"));
            }
            else
            {
                rt.SetNotice(NativeTextHelper.T("房间码已复制到剪贴板", "Room code copied to clipboard"));
            }
        }

        private void OnSessionStateChanged()
        {
            if (_coopScreen != null && _screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby)
            {
                if (_isTransitioning)
                    _lobbyDirty = true;
                else
                    RebuildLobbyRows(reselectIfHidden: true);
            }
            RefreshInGameHudTextOnly();
        }

        // =====================================================================
        // 2. Clean `SimpleMenuScreen`-Style Shell Builder
        // =====================================================================

        private void BuildCleanMenuScreenShell(
            UIManager ui,
            string screenName,
            string titleZh,
            string titleEn,
            float rowSpacing,
            out MenuScreen screen,
            out RectTransform contentColumn,
            out MenuButton? backBtn)
        {
            MenuScreen cloned = Instantiate(ui.optionsMenuScreen, ui.optionsMenuScreen.transform.parent);
            cloned.name = screenName;
            cloned.gameObject.SetActive(false);

            // Remove MenuButtonList so Awake/OnEnable NEVER wipes defaultHighlight or spawns competing SelectDelayed!
            var oldList = cloned.GetComponent<MenuButtonList>();
            if (oldList != null)
                DestroyImmediate(oldList);

            Transform? title = FindChildContains(cloned.transform, "Title");
            if (title != null)
                NativeTextHelper.SetLabel(title.gameObject, NativeTextHelper.T(titleZh, titleEn));

            backBtn = cloned.backButton;

            // Capture pristine MenuButton template & native Font once before cleaning old Options rows
            if (_buttonTemplate == null || _nativeFont == null)
            {
                var allBtns = cloned.GetComponentsInChildren<MenuButton>(true);
                for (int i = 0; i < allBtns.Length; i++)
                {
                    var b = allBtns[i];
                    if (b == null || (backBtn != null && b == backBtn)) continue;

                    Text? txt = b.GetComponentInChildren<Text>(true);
                    if (txt != null)
                    {
                        if (_nativeFont == null && txt.font != null)
                            _nativeFont = txt.font;
                        float scaleY = Mathf.Abs(txt.transform.localScale.y) > 0.1f ? Mathf.Abs(txt.transform.localScale.y) : 1f;
                        int eff = Mathf.RoundToInt(txt.fontSize * scaleY);
                        if (eff >= 32)
                            _nativeButtonFontSize = eff;
                    }

                    if (_buttonTemplate == null)
                    {
                        _buttonTemplate = Instantiate(b.gameObject, transform);
                        _buttonTemplate.name = "BT_PristineMenuButtonTemplate";
                        StripTriggersAndConditions(_buttonTemplate);
                        _buttonTemplate.SetActive(false);
                    }
                    break;
                }
            }

            // Strip everything inside cloned MenuScreen EXCEPT Title, topFleur, bottomFleur, and backButton!
            for (int i = cloned.transform.childCount - 1; i >= 0; i--)
            {
                Transform child = cloned.transform.GetChild(i);
                bool keep =
                    (title != null && (child == title || title.IsChildOf(child))) ||
                    (cloned.topFleur != null && (child == cloned.topFleur.transform || cloned.topFleur.transform.IsChildOf(child))) ||
                    (cloned.bottomFleur != null && (child == cloned.bottomFleur.transform || cloned.bottomFleur.transform.IsChildOf(child))) ||
                    (backBtn != null && (child == backBtn.transform || backBtn.transform.IsChildOf(child)));

                if (!keep)
                {
                    DestroyImmediate(child.gameObject);
                }
                else if (backBtn != null && backBtn.transform.IsChildOf(child) && child != backBtn.transform)
                {
                    // If backBtn sat inside Content alongside old Options buttons, delete its siblings inside Content!
                    for (int j = child.childCount - 1; j >= 0; j--)
                    {
                        Transform sub = child.GetChild(j);
                        bool keepSub =
                            (title != null && (sub == title || title.IsChildOf(sub))) ||
                            (cloned.topFleur != null && (sub == cloned.topFleur.transform || cloned.topFleur.transform.IsChildOf(sub))) ||
                            (cloned.bottomFleur != null && (sub == cloned.bottomFleur.transform || cloned.bottomFleur.transform.IsChildOf(sub))) ||
                            (sub == backBtn.transform || backBtn.transform.IsChildOf(sub));
                        if (!keepSub)
                            DestroyImmediate(sub.gameObject);
                    }
                    DisableAutoLayoutsOnTransform(child);
                }
            }

            if (backBtn != null)
            {
                MenuButton capturedBack = backBtn;
                StripTriggersAndConditions(capturedBack.gameObject);
                BindMenuButton(capturedBack, NativeTextHelper.T("返回", "BACK"),
                    () => PopScreenStack(fromCancelKey: false, sourceSelectable: capturedBack),
                    isProceed: false);
            }

            // Top-aligned (UpperCenter, pivot.y = 1.0) just like Silksong's native Options & Game Settings screens!
            var colGo = new GameObject("BT_ContentColumn", typeof(RectTransform), typeof(VerticalLayoutGroup));
            colGo.transform.SetParent(cloned.transform, false);

            var colRt = colGo.GetComponent<RectTransform>();
            colRt.anchorMin = new Vector2(0.5f, 0.5f);
            colRt.anchorMax = new Vector2(0.5f, 0.5f);
            colRt.pivot = new Vector2(0.5f, 1.0f);
            colRt.anchoredPosition = new Vector2(0f, 380f);
            colRt.sizeDelta = new Vector2(1000f, 760f);

            var vlg = colGo.GetComponent<VerticalLayoutGroup>();
            vlg.childAlignment = TextAnchor.UpperCenter;
            vlg.spacing = rowSpacing;
            vlg.childControlWidth = false;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = false;
            vlg.childForceExpandHeight = false;

            screen = cloned;
            contentColumn = colRt;
        }

        // =====================================================================
        // 3. Build Coop Lobby Screen ("联机") — Natural 86px Silksong Row Pitch
        // =====================================================================

        private void BuildCoopLobbyScreen(UIManager ui)
        {
            BuildCleanMenuScreenShell(
                ui,
                "BetterTogether_CoopScreen",
                "联机",
                "MULTIPLAYER",
                rowSpacing: 30f, // 74f slot + 30f spacing = 104f Canvas units = exact 73.1px native 1080p pitch!
                out _coopScreen,
                out _coopContentColumn,
                out _coopBackBtn);

            CreateSubtleBottomNote(_coopScreen.transform);

            (_slotMode, _rowMode) = SpawnLobbyButtonSlot("BT_Mode", OnToggleModeClicked, isProceed: false);
            (_slotPrimary, _rowPrimary) = SpawnLobbyButtonSlot("BT_Primary", OnPrimaryClicked, isProceed: false);
            (_slotDirectIp, _rowDirectIp) = SpawnLobbyButtonSlot("BT_DirectIp", OnDirectIpClicked, isProceed: false);
            (_slotSecondary, _rowSecondary) = SpawnLobbyButtonSlot("BT_Secondary", OnSecondaryClicked, isProceed: false);
            (_slotLanJoin, _rowLanJoin) = SpawnLobbyButtonSlot("BT_LanJoin", OnLanJoinClicked, isProceed: false);
            (_slotWarpPeer, _rowWarpPeer) = SpawnLobbyButtonSlot("BT_WarpPeer", OnWarpPeerClicked, isProceed: false);
            (_slotOpenSettings, _rowOpenSettings) = SpawnLobbyButtonSlot("BT_OpenSettings", OnOpenSettingsClicked, isProceed: true);
            (_slotDisconnect, _rowDisconnect) = SpawnLobbyButtonSlot("BT_Disconnect", OnDisconnectClicked, isProceed: false);

            RebuildLobbyRows(reselectIfHidden: false);
        }

        private (RectTransform Slot, MenuButton Button) SpawnLobbyButtonSlot(string name, Action onClick, bool isProceed)
        {
            var slotGo = new GameObject(name + "_Slot", typeof(RectTransform));
            slotGo.transform.SetParent(_coopContentColumn!, false);

            var slotRt = slotGo.GetComponent<RectTransform>();
            slotRt.anchorMin = new Vector2(0.5f, 0.5f);
            slotRt.anchorMax = new Vector2(0.5f, 0.5f);
            slotRt.pivot = new Vector2(0.5f, 0.5f);
            slotRt.sizeDelta = new Vector2(680f, 74f);

            GameObject btnGo = Instantiate(_buttonTemplate!, slotGo.transform, false);
            btnGo.name = name;
            btnGo.SetActive(true);
            StripTriggersAndConditions(btnGo);

            if (btnGo.transform is RectTransform btnRt)
            {
                Vector2 sz = btnRt.sizeDelta;
                if (sz.x < 100f) sz.x = 560f;
                if (sz.y < 30f) sz.y = 62f;
                btnRt.anchorMin = new Vector2(0.5f, 0.5f);
                btnRt.anchorMax = new Vector2(0.5f, 0.5f);
                btnRt.pivot = new Vector2(0.5f, 0.5f);
                btnRt.sizeDelta = sz;
                btnRt.anchoredPosition = Vector2.zero;
                btnRt.localScale = Vector3.one;
            }

            var btn = btnGo.GetComponent<MenuButton>();
            BindMenuButton(btn, string.Empty, onClick, isProceed);
            return (slotRt, btn);
        }

        private void CreateSubtleBottomNote(Transform screenRoot)
        {
            var go = new GameObject("BT_BottomNote", typeof(RectTransform));
            go.transform.SetParent(screenRoot, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(0f, -445f);
            rt.sizeDelta = new Vector2(1600f, 56f);

            var txt = go.AddComponent<Text>();
            txt.font = _nativeFont;
            // UICanvas is 1536p reference (~0.703x on 1080p); ~78% of native button height (~38-42pt -> crisp ~27-29px on 1080p)
            txt.fontSize = Mathf.Clamp(Mathf.RoundToInt(_nativeButtonFontSize * 0.78f), 36, 42);
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = new Color(0.94f, 0.95f, 0.97f, 0.92f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.82f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            _bottomNoteText = txt;
        }

        // =====================================================================
        // 4. Build Coop Settings Screen ("联机设置") — Top-Aligned Native Pitch
        // =====================================================================

        private void BuildCoopSettingsScreen(UIManager ui)
        {
            BuildCleanMenuScreenShell(
                ui,
                "BetterTogether_CoopSettingsScreen",
                "联机设置",
                "COOP SETTINGS",
                rowSpacing: 24f, // 68f slot + 24f spacing = 92f Canvas units = 64.7px clean 1080p pitch!
                out _settingsScreen,
                out _settingsContentColumn,
                out _settingsBackBtn);

            EnsureHorizontalOptionTemplate(ui);

            var cfg = BridgeRuntime.Instance!.Config;
            string[] onOff = { NativeTextHelper.T("关闭", "OFF"), NativeTextHelper.T("开启", "ON") };
            string[] bossSteps = FormatScaleStepLabels(BossHpSteps);
            string[] enemySteps = FormatScaleStepLabels(EnemyHpSteps);

            _settingsRowRecords.Clear();
            _settingsVisibleSelectables.Clear();

            _optSparring = SpawnHorizontalOptionSlot("BT_Opt_Sparring",
                NativeTextHelper.T("无伤切磋碰撞", "SPARRING HITBOX"),
                onOff, cfg.EnableSparringHitbox.Value ? 1 : 0,
                idx => { cfg.EnableSparringHitbox.Value = idx == 1; BridgeRuntime.Instance?.SyncHostRoomRules(); });

            _optBossHp = SpawnHorizontalOptionSlot("BT_Opt_BossHp",
                NativeTextHelper.T("Boss 血量倍率", "BOSS HP SCALE"),
                bossSteps, ClosestStepIndex(BossHpSteps, cfg.BossHpMultiplier.Value),
                idx => { cfg.BossHpMultiplier.Value = BossHpSteps[Mathf.Clamp(idx, 0, BossHpSteps.Length - 1)]; BridgeRuntime.Instance?.SyncHostRoomRules(); });

            _optEnemyHp = SpawnHorizontalOptionSlot("BT_Opt_EnemyHp",
                NativeTextHelper.T("小怪血量倍率", "ENEMY HP SCALE"),
                enemySteps, ClosestStepIndex(EnemyHpSteps, cfg.EnemyHpMultiplier.Value),
                idx => { cfg.EnemyHpMultiplier.Value = EnemyHpSteps[Mathf.Clamp(idx, 0, EnemyHpSteps.Length - 1)]; BridgeRuntime.Instance?.SyncHostRoomRules(); });

            _optWorldSync = SpawnHorizontalOptionSlot("BT_Opt_WorldSync",
                NativeTextHelper.T("世界机关同步", "SYNC WORLD"),
                onOff, cfg.SyncWorldProgress.Value ? 1 : 0,
                idx => { cfg.SyncWorldProgress.Value = idx == 1; BridgeRuntime.Instance?.SyncHostRoomRules(); });

            _optAudio = SpawnHorizontalOptionSlot("BT_Opt_Audio",
                NativeTextHelper.T("队友音效同步", "TEAMMATE SFX"),
                onOff, cfg.EnableRemoteAudio.Value ? 1 : 0,
                idx => cfg.EnableRemoteAudio.Value = idx == 1);

            _optMap = SpawnHorizontalOptionSlot("BT_Opt_Map",
                NativeTextHelper.T("地图队友标点", "MAP PINS"),
                onOff, cfg.EnableMapIcons.Value ? 1 : 0,
                idx => cfg.EnableMapIcons.Value = idx == 1);

            _optNameplates = SpawnHorizontalOptionSlot("BT_Opt_Nameplates",
                NativeTextHelper.T("队友头顶名牌", "NAMEPLATES"),
                onOff, cfg.ShowNameplates.Value ? 1 : 0,
                idx => cfg.ShowNameplates.Value = idx == 1);

            string[] cloakNames =
            {
                NativeTextHelper.T("原版绯红", "CRIMSON"),
                NativeTextHelper.T("冰川幽蓝", "GLACIER BLUE"),
                NativeTextHelper.T("翡翠苔绿", "EMERALD"),
                NativeTextHelper.T("灵丝紫罗兰", "SILK VIOLET"),
                NativeTextHelper.T("琥珀金焰", "AMBER GOLD"),
                NativeTextHelper.T("樱绯玫粉", "ROSE PINK"),
                NativeTextHelper.T("苍碧青瓷", "TEAL JADE"),
                NativeTextHelper.T("落日橘橙", "SUNSET"),
            };
            _optCloakColor = SpawnHorizontalOptionSlot("BT_Opt_CloakColor",
                NativeTextHelper.T("大黄蜂斗篷色", "CLOAK COLOR"),
                cloakNames, ClosestStepIndex(CloakHuePresets, cfg.CloakHueShift.Value),
                idx =>
                {
                    float hue = CloakHuePresets[Mathf.Clamp(idx, 0, CloakHuePresets.Length - 1)];
                    BridgeRuntime.Instance?.ApplyAndBroadcastCloakHue(hue);
                });

            _settingsVisibleSelectables.Add(_optSparring);
            _settingsVisibleSelectables.Add(_optBossHp);
            _settingsVisibleSelectables.Add(_optEnemyHp);
            _settingsVisibleSelectables.Add(_optWorldSync);
            _settingsVisibleSelectables.Add(_optAudio);
            _settingsVisibleSelectables.Add(_optMap);
            _settingsVisibleSelectables.Add(_optNameplates);
            _settingsVisibleSelectables.Add(_optCloakColor);
            if (_settingsBackBtn != null) _settingsVisibleSelectables.Add(_settingsBackBtn);

            LinkVerticalNavigationLoop(_settingsVisibleSelectables);
            _settingsScreen.defaultHighlight = _settingsVisibleSelectables[0];
        }

        private void EnsureHorizontalOptionTemplate(UIManager ui)
        {
            if (_horizOptionTemplate != null) return;

            // Prefer UIManager's direct exact MenuSetting -> MenuOptionHorizontal components
            MenuOptionHorizontal? sourceOpt = TryGetPlainHorizontal(ui.hudSetting)
                ?? TryGetPlainHorizontal(ui.cameraShakeSetting)
                ?? TryGetPlainHorizontal(ui.controllerRumbleSetting);

            if (sourceOpt == null)
            {
                var all = ui.gameOptionsMenuScreen.GetComponentsInChildren<MenuOptionHorizontal>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && all[i].GetType() == typeof(MenuOptionHorizontal))
                    {
                        sourceOpt = all[i];
                        break;
                    }
                }
            }

            if (sourceOpt == null)
                throw new InvalidOperationException("Could not locate plain MenuOptionHorizontal on UIManager.");

            // Walk up one level ONLY if the left-side title Text sits on sourceOpt.transform.parent rather than sourceOpt itself
            Transform sourceRoot = sourceOpt.transform;
            if (!HasSeparateTitleText(sourceRoot.gameObject, sourceOpt.optionText)
                && sourceRoot.parent != null
                && sourceRoot.parent != ui.gameOptionsMenuScreen.transform)
            {
                sourceRoot = sourceRoot.parent;
            }

            _horizOptionTemplate = Instantiate(sourceRoot.gameObject, transform);
            _horizOptionTemplate.name = "BT_PristineHorizOptionTemplate";
            StripTriggersAndConditions(_horizOptionTemplate);
            foreach (var ms in _horizOptionTemplate.GetComponentsInChildren<MenuSetting>(true))
            {
                if (ms != null) DestroyImmediate(ms);
            }
            var tplOpt = _horizOptionTemplate.GetComponentInChildren<MenuOptionHorizontal>(true);
            if (tplOpt != null)
            {
                if (tplOpt.descriptionText != null)
                {
                    DestroyImmediate(tplOpt.descriptionText.gameObject);
                    tplOpt.descriptionText = null;
                }
                tplOpt.localizeText = false;
                tplOpt.menuSetting = null;
                tplOpt.applyButton = null;
                tplOpt.refreshListOnChange = null;
            }
            _horizOptionTemplate.SetActive(false);
        }

        private static MenuOptionHorizontal? TryGetPlainHorizontal(MenuSetting? setting)
        {
            if (setting == null) return null;
            var opt = setting.GetComponent<MenuOptionHorizontal>() ?? setting.GetComponentInChildren<MenuOptionHorizontal>(true);
            return opt != null && opt.GetType() == typeof(MenuOptionHorizontal) ? opt : null;
        }

        private static bool HasSeparateTitleText(GameObject go, Text? optionText)
        {
            var texts = go.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i] != null && texts[i] != optionText)
                    return true;
            }
            return false;
        }

        private MenuOptionHorizontal SpawnHorizontalOptionSlot(
            string name, string title, string[] options, int initialIdx, Action<int> onChanged)
        {
            var slotGo = new GameObject(name + "_Slot", typeof(RectTransform));
            slotGo.transform.SetParent(_settingsContentColumn!, false);

            var slotRt = slotGo.GetComponent<RectTransform>();
            slotRt.anchorMin = new Vector2(0.5f, 0.5f);
            slotRt.anchorMax = new Vector2(0.5f, 0.5f);
            slotRt.pivot = new Vector2(0.5f, 0.5f);
            slotRt.sizeDelta = new Vector2(900f, 68f);

            GameObject innerGo = Instantiate(_horizOptionTemplate!, slotGo.transform, false);
            innerGo.name = name;
            innerGo.SetActive(true);
            StripTriggersAndConditions(innerGo);
            innerGo.transform.localScale = Vector3.one;
            innerGo.transform.localPosition = Vector3.zero;

            var opt = innerGo.GetComponentInChildren<MenuOptionHorizontal>(true);
            opt.enabled = true;
            opt.interactable = true;
            opt.cancelAction = CancelAction.LeaveOptionsMenu;
            NativeTextHelper.ConfigureHorizontalOption(opt, innerGo, title, options, initialIdx);

            _optionCallbacks[opt] = onChanged;
            _settingsRowRecords.Add((slotRt, innerGo.transform, opt));
            return opt;
        }

        /// <summary>
        /// Computes the exact geometric bounding box `[leftTitle.xMin, rightArrow.xMax]` of each cloned
        /// `MenuOptionHorizontal` row once `_settingsScreen` is active on `UICanvas`, shifting `inner`
        /// so `(leftEdge + rightEdge) / 2 == 0` (100% symmetric around screen center `x = 0`).
        /// </summary>
        private void CenterAllSettingsRowVisuals()
        {
            if (_settingsCenteredOnce || _settingsScreen == null || !_settingsScreen.gameObject.activeInHierarchy)
                return;

            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(_settingsContentColumn!);

            for (int i = 0; i < _settingsRowRecords.Count; i++)
            {
                var (slotRt, inner, opt) = _settingsRowRecords[i];
                if (slotRt == null || inner == null || opt == null) continue;

                inner.localPosition = Vector3.zero;

                RectTransform? leftTitleRt = null;
                var texts = inner.GetComponentsInChildren<Text>(true);
                for (int t = 0; t < texts.Length; t++)
                {
                    if (texts[t] != null && texts[t] != opt.optionText)
                    {
                        leftTitleRt = texts[t].rectTransform;
                        break;
                    }
                }

                RectTransform? optTxtRt = opt.optionText != null ? opt.optionText.rectTransform : null;
                if (leftTitleRt == null || optTxtRt == null) continue;

                // Left visual edge: start of left-aligned title text box
                Vector3 leftStartWorld = leftTitleRt.TransformPoint(new Vector3(leftTitleRt.rect.xMin, leftTitleRt.rect.center.y, 0f));
                Vector3 leftStartInSlot = slotRt.InverseTransformPoint(leftStartWorld);

                // Right visual edge: measure opt.rightCursor when available, fallback to optionText + 95px
                Vector3 optCenterInSlot = slotRt.InverseTransformPoint(optTxtRt.TransformPoint(optTxtRt.rect.center));
                float rightEndX = optCenterInSlot.x + 95f;
                if (opt.rightCursor != null && opt.rightCursor.transform is RectTransform rightCursorRt)
                {
                    Vector3 rcPos = slotRt.InverseTransformPoint(rightCursorRt.TransformPoint(rightCursorRt.rect.center));
                    if (rcPos.x > optCenterInSlot.x + 10f)
                        rightEndX = rcPos.x + Mathf.Abs(rightCursorRt.rect.width) * 0.5f;
                }

                float midX = (leftStartInSlot.x + rightEndX) * 0.5f;
                float midY = (leftStartInSlot.y + optCenterInSlot.y) * 0.5f;

                inner.localPosition = new Vector3(-midX, -midY, 0f);
            }

            _settingsCenteredOnce = true;
        }

        private void CenterAllLobbyRowVisuals()
        {
            if (_lobbyCenteredOnce || _coopScreen == null || !_coopScreen.gameObject.activeInHierarchy || _coopContentColumn == null)
                return;

            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(_coopContentColumn);

            RectTransform?[] slots = { _slotMode, _slotPrimary, _slotDirectIp, _slotSecondary, _slotLanJoin, _slotWarpPeer, _slotOpenSettings, _slotDisconnect };
            Vector3 sharedOffset = Vector3.zero;
            bool measured = false;

            for (int i = 0; i < slots.Length; i++)
            {
                RectTransform? slotRt = slots[i];
                if (slotRt == null || !slotRt.gameObject.activeInHierarchy || slotRt.childCount == 0) continue;
                Transform btnT = slotRt.GetChild(0);
                btnT.localPosition = Vector3.zero;

                Text? txt = btnT.GetComponentInChildren<Text>(true);
                if (txt == null) continue;
                Vector3 txtCenterInSlot = slotRt.InverseTransformPoint(txt.rectTransform.TransformPoint(txt.rectTransform.rect.center));
                sharedOffset = new Vector3(-txtCenterInSlot.x, -txtCenterInSlot.y, 0f);
                measured = true;
                break;
            }

            if (!measured) return;

            for (int i = 0; i < slots.Length; i++)
            {
                RectTransform? slotRt = slots[i];
                if (slotRt != null && slotRt.childCount > 0)
                    slotRt.GetChild(0).localPosition = sharedOffset;
            }

            _lobbyCenteredOnce = true;
        }

        /// <summary>
        /// Anchors the top edge of `columnRoot` (`pivot.y = 1.0`, `UpperCenter`) at Silksong's exact native
        /// Row-0 distance below `screen.topFleur` (`0.133 * (topFleurY - backBtnY)` = 98px on 1080p, matching
        /// native `optionsMenuScreen` to 0.0px!), and places `_bottomNoteText` cleanly above `backBtn`.
        /// </summary>
        private void CenterColumnBetweenFleurAndBack(MenuScreen? screen, RectTransform? columnRoot, MenuButton? backBtn)
        {
            if (screen == null || columnRoot == null || !screen.gameObject.activeInHierarchy) return;

            Canvas.ForceUpdateCanvases();

            float topY = 480f;
            if (screen.topFleur != null)
                topY = screen.transform.InverseTransformPoint(screen.topFleur.transform.position).y;

            float backY = -565f;
            if (backBtn != null)
                backY = screen.transform.InverseTransformPoint(backBtn.transform.position).y;

            float span = topY - backY;
            if (span > 240f)
            {
                float firstSlotHeight = screen == _settingsScreen ? 68f : 74f;
                // Native Silksong Row 0 center sits at topY - 0.133 * span (measured: 199.5 -> 297.5px on 1080p!)
                float row0CenterY = topY - span * 0.133f;
                float colTopY = row0CenterY + firstSlotHeight * 0.5f;
                float botSafe = backY + span * 0.14f;

                columnRoot.pivot = new Vector2(0.5f, 1.0f);
                columnRoot.localPosition = new Vector3(0f, colTopY, 0f);
                columnRoot.sizeDelta = new Vector2(1000f, Mathf.Max(420f, colTopY - botSafe));
            }

            LayoutRebuilder.ForceRebuildLayoutImmediate(columnRoot);

            if (screen == _coopScreen && _bottomNoteText != null && backBtn != null)
            {
                // Place status note ~115 Canvas units (~81px on 1080p) cleanly above "返回"
                float noteOffset = span > 240f ? span * 0.11f : 115f;
                _bottomNoteText.rectTransform.localPosition = new Vector3(0f, backY + noteOffset, 0f);
            }
        }

        internal void OnHorizontalOptionChanged(MenuOptionHorizontal opt)
        {
            if (opt != null && _optionCallbacks.TryGetValue(opt, out var cb))
            {
                cb(opt.selectedOptionIndex);
            }
        }

        // =====================================================================
        // 5. Main Menu & Pause Menu Injection (Idempotent + Natural Spacing)
        // =====================================================================

        private void TryInjectMainMenu(UIManager ui)
        {
            if (ui.mainMenuButtons == null || ui.mainMenuButtons.optionsButton == null) return;
            MenuButton optBtn = ui.mainMenuButtons.optionsButton;
            Transform parent = optBtn.transform.parent;
            if (parent == null) return;

            // Reuse if already present in hierarchy
            Transform? existing = parent.Find("BetterTogether_MainMenuButton");
            GameObject clone;
            if (existing != null)
            {
                clone = existing.gameObject;
            }
            else
            {
                clone = Instantiate(optBtn.gameObject, parent);
                clone.name = "BetterTogether_MainMenuButton";
            }

            StripTriggersAndConditions(clone);
            clone.transform.SetSiblingIndex(optBtn.transform.GetSiblingIndex() + 1);
            clone.SetActive(true);

            var mb = clone.GetComponent<MenuButton>();
            BindMenuButton(mb, NativeTextHelper.T("联机", "MULTIPLAYER"), () => PushCoopLobby(fromPause: false), isProceed: true);
            mb.cancelAction = optBtn.cancelAction;

            _mainMenuEntry = mb;
            _mainMenuList = (ui.mainMenuScreen != null ? ui.mainMenuScreen.GetComponentInChildren<MenuButtonList>(true) : null)
                ?? optBtn.GetComponentInParent<MenuButtonList>(true);

            if (_mainMenuList != null)
            {
                InsertEntryIntoList(_mainMenuList, optBtn, mb);
                MenuButtonList capturedList = _mainMenuList;
                mb.OnSelected += sel => LastSelectedField?.SetValue(capturedList, sel);
            }

            if (parent is RectTransform prt)
                LayoutRebuilder.ForceRebuildLayoutImmediate(prt);

            RepairMainMenuNavigation();
        }

        private void TryInjectPauseMenu(UIManager ui)
        {
            if (ui.pauseMenuScreen == null || _pauseMenuEntry != null) return;

            PauseMenuButton? optPmb = FindPauseOptionsButton(ui.pauseMenuScreen.transform);
            if (optPmb == null) return;

            Transform pauseContainer = optPmb.transform.parent;
            if (pauseContainer == null) return;

            // Measure original native Pause Menu button pitch BEFORE inserting our button!
            if (_pauseNativeStepY <= 1f)
                _pauseNativeStepY = MeasureNativeSiblingStep(pauseContainer);

            Transform optRowRoot = GetDirectChildUnder(optPmb.transform, pauseContainer);
            Transform? existing = pauseContainer.Find("BetterTogether_PauseMenuButton");
            GameObject clone = existing != null
                ? existing.gameObject
                : Instantiate(optRowRoot.gameObject, pauseContainer);

            clone.name = "BetterTogether_PauseMenuButton";
            StripTriggersAndConditions(clone);
            clone.transform.SetSiblingIndex(optRowRoot.GetSiblingIndex() + 1);
            clone.SetActive(true);

            var pmb = clone.GetComponent<PauseMenuButton>() ?? clone.GetComponentInChildren<PauseMenuButton>(true);
            pmb.enabled = true;
            pmb.interactable = true;
            NativeTextHelper.SetLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            _pauseMenuEntry = pmb;
            _pauseMenuList = ui.pauseMenuScreen.GetComponentInChildren<MenuButtonList>(true)
                ?? optPmb.GetComponentInParent<MenuButtonList>(true);
            if (_pauseMenuList != null)
            {
                InsertEntryIntoList(_pauseMenuList, optPmb, pmb);
                MenuButtonList capturedPauseList = _pauseMenuList;
                pmb.OnSelected += sel => LastSelectedField?.SetValue(capturedPauseList, sel);
            }

            ApplyPauseContainerSpacing(pauseContainer);
            RepairPauseMenuNavigation();
        }

        private static float MeasureNativeSiblingStep(Transform container)
        {
            var ys = new List<float>(container.childCount);
            for (int i = 0; i < container.childCount; i++)
            {
                Transform c = container.GetChild(i);
                if (!c.gameObject.activeSelf) continue;
                if (c.GetComponent<Selectable>() == null && c.GetComponentInChildren<Selectable>(false) == null) continue;
                ys.Add(c.localPosition.y);
            }
            ys.Sort((a, b) => b.CompareTo(a));
            if (ys.Count >= 2 && Mathf.Abs(ys[0] - ys[1]) > 20f)
                return Mathf.Abs(ys[0] - ys[1]);
            return 76f;
        }

        private void ApplyPauseContainerSpacing(Transform? pauseContainer)
        {
            if (pauseContainer == null) return;

            bool hasAutoLayout = pauseContainer.GetComponent<LayoutGroup>() != null;
            if (!hasAutoLayout)
            {
                foreach (var mb in pauseContainer.GetComponents<MonoBehaviour>())
                {
                    if (mb != null && mb.enabled && mb.GetType().Name.IndexOf("TransformLayout", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasAutoLayout = true;
                        mb.SendMessage("UpdatePositions", SendMessageOptions.DontRequireReceiver);
                    }
                }
            }

            if (hasAutoLayout)
            {
                if (pauseContainer is RectTransform prt)
                    LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
                return;
            }

            // Preserve native Pause button pitch instead of squeezing 4 buttons into 3 buttons' height!
            var activeRows = new List<Transform>(pauseContainer.childCount);
            float sumY = 0f;
            for (int i = 0; i < pauseContainer.childCount; i++)
            {
                Transform c = pauseContainer.GetChild(i);
                if (!c.gameObject.activeSelf) continue;
                if (c.GetComponent<Selectable>() == null && c.GetComponentInChildren<Selectable>(false) == null) continue;
                activeRows.Add(c);
                sumY += c.localPosition.y;
            }

            if (activeRows.Count >= 2)
            {
                float step = _pauseNativeStepY > 20f ? _pauseNativeStepY : 76f;
                float centerY = sumY / activeRows.Count;
                float startY = centerY + (activeRows.Count - 1) * step * 0.5f;
                for (int i = 0; i < activeRows.Count; i++)
                {
                    Vector3 lp = activeRows[i].localPosition;
                    activeRows[i].localPosition = new Vector3(lp.x, startY - i * step, lp.z);
                }
            }
        }

        internal void TriggerPauseCoopSubmit(PauseMenuButton pmb)
        {
            if (!pmb.interactable || _isTransitioning) return;

            Animator? flash = PauseFlashEffectField?.GetValue(pmb) as Animator;
            if (flash != null)
            {
                flash.ResetTrigger("Flash");
                flash.SetTrigger("Flash");
            }
            ForceDeselectMethod?.Invoke(pmb, null);
            PlaySubmitSoundMethod?.Invoke(pmb, null);

            PushCoopLobby(fromPause: true);
        }

        internal void OnBeforeMenuButtonListSetup(MenuButtonList list)
        {
            if (list == null) return;
            if (list == _mainMenuList && _mainMenuEntry != null && _ui?.mainMenuButtons?.optionsButton != null)
                InsertEntryIntoList(list, _ui.mainMenuButtons.optionsButton, _mainMenuEntry);
            else if (list == _pauseMenuList && _pauseMenuEntry != null && _ui?.pauseMenuScreen != null)
            {
                var opt = FindPauseOptionsButton(_ui.pauseMenuScreen.transform);
                if (opt != null) InsertEntryIntoList(list, opt, _pauseMenuEntry);
            }
        }

        internal void OnAfterMenuButtonListSetup(MenuButtonList list)
        {
            if (list == _mainMenuList) RepairMainMenuNavigation();
            else if (list == _pauseMenuList) RepairPauseMenuNavigation();
        }

        internal void RepairMainMenuNavigation()
        {
            if (_ui?.mainMenuButtons?.optionsButton == null) return;
            if (_mainMenuEntry == null)
                TryInjectMainMenu(_ui);
            if (_mainMenuEntry == null) return;

            Transform? container = _ui.mainMenuButtons.optionsButton.transform.parent;
            if (container == null) return;

            var active = CollectActiveSiblingSelectables(container);
            if (active.Count > 1)
                LinkVerticalNavigationLoop(active);
        }

        private void RepairPauseMenuNavigation()
        {
            if (_pauseMenuEntry == null) return;
            Transform? container = _pauseMenuEntry.transform.parent;
            while (container != null && container.parent != null && CollectActiveSiblingSelectables(container).Count <= 1)
                container = container.parent;
            if (container == null) return;

            ApplyPauseContainerSpacing(container);
            var active = CollectActiveSiblingSelectables(container);
            if (active.Count > 1)
                LinkVerticalNavigationLoop(active);
        }

        // =====================================================================
        // 6. Gentle Focus Recovery (Zero Cursor Jumping!)
        // =====================================================================

        private void MaintainActiveCoopFocus()
        {
            var es = EventSystem.current;
            if (es == null || _screenStack.Count == 0) return;

            // Respect native UI input locks (e.g., Steam Overlay or StopUIInput during modal transitions).
            if (!es.sendNavigationEvents)
                return;

            CoopScreenId top = _screenStack.Peek();
            MenuScreen? activeScreen = top == CoopScreenId.Settings ? _settingsScreen : _coopScreen;
            List<Selectable> validList = top == CoopScreenId.Settings ? _settingsVisibleSelectables : _lobbyVisibleSelectables;
            if (activeScreen == null || !activeScreen.gameObject.activeInHierarchy || validList.Count == 0) return;

            GameObject? curGo = es.currentSelectedGameObject;
            if (curGo != null && curGo.activeInHierarchy && curGo.transform.IsChildOf(activeScreen.transform))
            {
                var curSel = curGo.GetComponent<Selectable>();
                if (curSel != null && curSel.interactable)
                {
                    if (top == CoopScreenId.Settings) _lastValidSettingsSelection = curSel;
                    else _lastValidLobbySelection = curSel;
                    return;
                }
            }

            // Restore silently ONLY if focus fell completely outside activeScreen (e.g. clicking empty background)
            Selectable? fallback = top == CoopScreenId.Settings ? _lastValidSettingsSelection : _lastValidLobbySelection;
            if (fallback == null || !fallback.gameObject.activeInHierarchy || !fallback.interactable)
                fallback = validList[0];

            UIManager.HighlightSelectableNoSound(fallback);
        }

        // =====================================================================
        // 7. Debounced Step-By-Step Screen Stack Transitions (Zero Cursor Jump!)
        // =====================================================================

        public void PushCoopLobby(bool fromPause)
        {
            if (_screenStack.Count > 0 || _isTransitioning) return;
            EnsureLifecycleHealthy(UIManager.instance);
            if (_ui == null || _coopScreen == null) return;

            _openedFromPause = fromPause;
            _screenStack.Clear();
            _screenStack.Push(CoopScreenId.Lobby);
            StartCoroutine(CoEnterLobby(fromPause));
        }

        public void PushCoopSettings()
        {
            if (_isTransitioning || _screenStack.Count == 0 || _screenStack.Peek() != CoopScreenId.Lobby) return;
            if (_ui == null || _settingsScreen == null) return;

            _screenStack.Push(CoopScreenId.Settings);
            StartCoroutine(CoTransitionScreens(_coopScreen!, _settingsScreen, CoopScreenId.Settings, preselect: null));
        }

        /// <summary>
        /// Unified single-step Back / ESC / Gamepad-B handler.
        /// Frame- and time-debounced so pressing ESC once ALWAYS pops exactly ONE screen level:
        ///   Settings -> Lobby -> PauseMenu (or MainMenu).
        /// </summary>
        public void PopScreenStack(bool fromCancelKey, MenuSelectable? sourceSelectable)
        {
            // Debounce duplicate events fired on the same ESC keypress (e.g. OnCancel + PauseGameToggle)
            if (Time.frameCount == _lastBackFrame || Time.unscaledTime - _lastBackTime < 0.16f)
                return;

            _lastBackFrame = Time.frameCount;
            _lastBackTime = Time.unscaledTime;

            if (_isEditingIp)
            {
                ExitIpEditMode(cancelled: true);
                return;
            }

            if (_isTransitioning)
            {
                _pendingPopAfterTransition = true;
                return;
            }

            if (_screenStack.Count == 0) return;

            if (fromCancelKey)
            {
                PlayNativeCancelFeedback(sourceSelectable);
            }

            CoopScreenId popped = _screenStack.Pop();
            if (popped == CoopScreenId.Settings && _screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby)
            {
                // Pop Level 2 -> Level 1: Return from "联机设置" to "联机", highlighting "联机设置" seamlessly!
                Selectable? returnTarget = _rowOpenSettings != null ? (Selectable)_rowOpenSettings : null;
                StartCoroutine(CoTransitionScreens(_settingsScreen!, _coopScreen!, CoopScreenId.Lobby, preselect: returnTarget));
            }
            else
            {
                // Pop Level 1 -> Level 0: Return from "联机" to Pause Menu or Main Menu!
                _screenStack.Clear();
                StartCoroutine(CoLeaveToHostMenu());
            }
        }

        private void PlayNativeCancelFeedback(MenuSelectable? source)
        {
            if (source != null)
            {
                ForceDeselectMethod?.Invoke(source, null);
                PlayCancelSoundMethod?.Invoke(source, null);
                return;
            }

            var cur = EventSystem.current?.currentSelectedGameObject?.GetComponent<MenuSelectable>();
            if (cur != null)
            {
                ForceDeselectMethod?.Invoke(cur, null);
                PlayCancelSoundMethod?.Invoke(cur, null);
            }
            else if (_ui?.uiAudioPlayer != null)
            {
                _ui.uiAudioPlayer.PlayCancel();
            }
        }

        private IEnumerator CoEnterLobby(bool fromPause)
        {
            var ui = _ui!;
            _isTransitioning = true;
            _transitionStartedAt = Time.unscaledTime;
            _pendingPopAfterTransition = false;
            _lobbyDirty = false;

            InputHandler.Instance?.StopUIInput();

            if (ui.optionsMenuScreen != null && ui.optionsMenuScreen.gameObject.activeSelf)
                ui.optionsMenuScreen.gameObject.SetActive(false);

            if (!fromPause)
            {
                if (ui.gameTitle != null)
                {
                    if (_titleFadeRoutine != null) StopCoroutine(_titleFadeRoutine);
                    _titleFadeRoutine = StartCoroutine(FadeSpriteAlpha(ui.gameTitle, 0f, 0.2f));
                }
                if (ui.subtitleFSM != null)
                    ui.subtitleFSM.SendEvent("FADE OUT");
                if (ui.mainMenuScreen != null)
                {
                    ui.mainMenuScreen.interactable = false;
                    yield return StartCoroutine(ui.FadeOutCanvasGroup(ui.mainMenuScreen, true));
                }
            }
            else if (ui.pauseMenuScreen != null)
            {
                yield return StartCoroutine(ui.HideMenu(ui.pauseMenuScreen));
            }

            // Prepare _coopScreen BEFORE ShowMenu so ShowMenu highlights defaultHighlight ONCE with zero jump!
            EventSystem.current?.SetSelectedGameObject(null);
            _coopScreen!.gameObject.SetActive(true);
            RebuildLobbyRows(reselectIfHidden: false);
            CenterColumnBetweenFleurAndBack(_coopScreen, _coopContentColumn, _coopBackBtn);
            CenterAllLobbyRowVisuals();

            Selectable firstTarget = _lobbyVisibleSelectables.Count > 0 ? _lobbyVisibleSelectables[0] : _coopBackBtn!;
            _coopScreen.defaultHighlight = firstTarget;
            _lastValidLobbySelection = firstTarget;

            yield return StartCoroutine(ui.ShowMenu(_coopScreen));
            InputHandler.Instance?.StartUIInput();

            _isTransitioning = false;
            if (_lobbyDirty && _screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby)
            {
                _lobbyDirty = false;
                RebuildLobbyRows(reselectIfHidden: true);
            }
            ConsumePendingPopIfQueued();
        }

        private IEnumerator CoTransitionScreens(
            MenuScreen fromScreen,
            MenuScreen toScreen,
            CoopScreenId targetId,
            Selectable? preselect)
        {
            var ui = _ui!;
            _isTransitioning = true;
            _transitionStartedAt = Time.unscaledTime;
            _pendingPopAfterTransition = false;
            _lobbyDirty = false;

            InputHandler.Instance?.StopUIInput();
            EventSystem.current?.SetSelectedGameObject(null);

            if (fromScreen != null && fromScreen.gameObject.activeSelf)
            {
                yield return StartCoroutine(ui.HideMenu(fromScreen));
                fromScreen.gameObject.SetActive(false);
                // HideMenu calls StartUIInput internally; stop it again until toScreen finishes fading in!
                InputHandler.Instance?.StopUIInput();
            }

            EventSystem.current?.SetSelectedGameObject(null);
            toScreen.gameObject.SetActive(true);

            if (targetId == CoopScreenId.Settings)
            {
                RefreshSettingsOptionValuesFromConfig();
                CenterColumnBetweenFleurAndBack(_settingsScreen, _settingsContentColumn, _settingsBackBtn);
                CenterAllSettingsRowVisuals();
                LinkVerticalNavigationLoop(_settingsVisibleSelectables);

                Selectable? target = preselect != null && preselect.gameObject.activeInHierarchy
                    ? preselect
                    : (_settingsVisibleSelectables.Count > 0 ? _settingsVisibleSelectables[0] : (Selectable?)_settingsBackBtn);
                if (target != null)
                {
                    toScreen.defaultHighlight = target;
                    _lastValidSettingsSelection = target;
                }
            }
            else
            {
                RebuildLobbyRows(reselectIfHidden: false);
                CenterColumnBetweenFleurAndBack(_coopScreen, _coopContentColumn, _coopBackBtn);
                CenterAllLobbyRowVisuals();

                Selectable? target = preselect != null && preselect.gameObject.activeInHierarchy
                    ? preselect
                    : (_lobbyVisibleSelectables.Count > 0 ? _lobbyVisibleSelectables[0] : (Selectable?)_coopBackBtn);
                if (target != null)
                {
                    toScreen.defaultHighlight = target;
                    _lastValidLobbySelection = target;
                }
            }

            // UIManager.ShowMenu calls toScreen.HighlightDefault() ONCE at the exact native fade frame!
            yield return StartCoroutine(ui.ShowMenu(toScreen));
            InputHandler.Instance?.StartUIInput();

            _isTransitioning = false;
            if (_lobbyDirty && _screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby)
            {
                _lobbyDirty = false;
                RebuildLobbyRows(reselectIfHidden: true);
            }
            ConsumePendingPopIfQueued();
        }

        private IEnumerator CoLeaveToHostMenu()
        {
            var ui = _ui!;
            _isTransitioning = true;
            _transitionStartedAt = Time.unscaledTime;
            _pendingPopAfterTransition = false;

            if (_titleFadeRoutine != null)
            {
                StopCoroutine(_titleFadeRoutine);
                _titleFadeRoutine = null;
            }

            InputHandler.Instance?.StopUIInput();
            EventSystem.current?.SetSelectedGameObject(null);

            if (_settingsScreen != null && _settingsScreen.gameObject.activeSelf)
            {
                yield return StartCoroutine(ui.HideMenu(_settingsScreen));
                _settingsScreen.gameObject.SetActive(false);
                InputHandler.Instance?.StopUIInput();
            }

            if (_coopScreen != null && _coopScreen.gameObject.activeSelf)
            {
                yield return StartCoroutine(ui.HideMenu(_coopScreen));
                _coopScreen.gameObject.SetActive(false);
                InputHandler.Instance?.StopUIInput();
            }

            EventSystem.current?.SetSelectedGameObject(null);

            if (_openedFromPause)
            {
                if (_pauseMenuList == null && ui.pauseMenuScreen != null)
                    _pauseMenuList = ui.pauseMenuScreen.GetComponentInChildren<MenuButtonList>(true);
                if (_pauseMenuList != null && _pauseMenuEntry != null)
                    LastSelectedField?.SetValue(_pauseMenuList, _pauseMenuEntry);

                yield return StartCoroutine(ui.GoToPauseMenu());
                RepairPauseMenuNavigation();
            }
            else
            {
                if (_mainMenuList == null && ui.mainMenuScreen != null)
                    _mainMenuList = ui.mainMenuScreen.GetComponentInChildren<MenuButtonList>(true);
                if (_mainMenuList != null && _mainMenuEntry != null)
                    LastSelectedField?.SetValue(_mainMenuList, _mainMenuEntry);

                // Ensure blocksRaycasts is restored before/after GoToMainMenu (FadeInCanvasGroup(alwaysActive:false) does not restore it!)
                if (ui.mainMenuScreen != null)
                    ui.mainMenuScreen.blocksRaycasts = true;

                yield return StartCoroutine(ui.GoToMainMenu());

                if (ui.mainMenuScreen != null)
                {
                    ui.mainMenuScreen.interactable = true;
                    ui.mainMenuScreen.blocksRaycasts = true;
                }
                RepairMainMenuNavigation();
            }

            _isTransitioning = false;
        }

        private void ConsumePendingPopIfQueued()
        {
            if (!_pendingPopAfterTransition) return;
            _pendingPopAfterTransition = false;
            if (_screenStack.Count > 0)
            {
                _lastBackFrame = -100;
                _lastBackTime = -10f;
                PopScreenStack(fromCancelKey: true, sourceSelectable: null);
            }
        }

        // =====================================================================
        // 8. Event-Driven Lobby Row Updates
        // =====================================================================

        private void RebuildLobbyRows(bool reselectIfHidden)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || _coopContentColumn == null) return;
            var s = rt.Session;
            var cfg = rt.Config;

            Selectable? prevSelected = EventSystem.current?.currentSelectedGameObject?.GetComponent<Selectable>();

            bool showMode = false;
            bool showPrimary = false;
            bool showDirectIp = false;
            bool showSecondary = false;
            bool showLan = false;
            bool showWarp = false;
            bool showSettings = false;
            bool showDisconnect = false;

            if (!s.IsActive && s.ConnectionState != ConnectionState.Connecting)
            {
                TransportBackend backend = cfg.PreferredBackend.Value;
                bool isSteam = backend == TransportBackend.SteamSockets;
                bool isDirectLan = backend == TransportBackend.DirectLan;

                showMode = true;
                NativeTextHelper.SetLabel(_rowMode!.gameObject, isDirectLan
                    ? NativeTextHelper.T("联机方式：局域网直连 (IP)", "MODE: DIRECT LAN (IP)")
                    : (isSteam
                        ? NativeTextHelper.T("联机方式：Steam 好友", "MODE: STEAM FRIENDS")
                        : NativeTextHelper.T("联机方式：房码 / 局域网", "MODE: ROOM CODE / LAN")));

                showPrimary = true;
                NativeTextHelper.SetLabel(_rowPrimary!.gameObject, isDirectLan
                    ? NativeTextHelper.T("创建局域网房间 (复制 IP)", "HOST DIRECT LAN (COPY IP)")
                    : (isSteam
                        ? NativeTextHelper.T("创建 Steam 房间", "CREATE STEAM LOBBY")
                        : NativeTextHelper.T("创建房间并复制房码", "HOST ROOM & COPY CODE")));

                if (isDirectLan)
                {
                    showDirectIp = true;
                    UpdateDirectIpRowLabel();

                    showSecondary = true;
                    NativeTextHelper.SetLabel(_rowSecondary!.gameObject,
                        NativeTextHelper.T("从剪贴板 IP 加入", "JOIN IP FROM CLIPBOARD"));

                    if (s.DiscoveredLanRooms.Count > 0)
                    {
                        _selectedLanIdx %= s.DiscoveredLanRooms.Count;
                        var lan = s.DiscoveredLanRooms[_selectedLanIdx];
                        showLan = true;
                        NativeTextHelper.SetLabel(_rowLanJoin!.gameObject, NativeTextHelper.T(
                            $"加入局域网：{lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})",
                            $"JOIN LAN: {lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})"));
                    }
                }
                else if (isSteam)
                {
                    if (s.DiscoveredSteamLobbies.Count > 0)
                    {
                        _selectedSteamLobbyIdx %= s.DiscoveredSteamLobbies.Count;
                        var friendLobby = s.DiscoveredSteamLobbies[_selectedSteamLobbyIdx];
                        showSecondary = true;
                        NativeTextHelper.SetLabel(_rowSecondary!.gameObject, NativeTextHelper.T(
                            $"加入好友房间：{friendLobby.FriendName}",
                            $"JOIN FRIEND: {friendLobby.FriendName}"));
                    }
                }
                else
                {
                    showSecondary = true;
                    NativeTextHelper.SetLabel(_rowSecondary!.gameObject,
                        NativeTextHelper.T("从剪贴板加入房间", "JOIN FROM CLIPBOARD"));

                    if (s.DiscoveredLanRooms.Count > 0)
                    {
                        _selectedLanIdx %= s.DiscoveredLanRooms.Count;
                        var lan = s.DiscoveredLanRooms[_selectedLanIdx];
                        showLan = true;
                        NativeTextHelper.SetLabel(_rowLanJoin!.gameObject, NativeTextHelper.T(
                            $"加入局域网：{lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})",
                            $"JOIN LAN: {lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})"));
                    }
                }

                showSettings = true;
                NativeTextHelper.SetLabel(_rowOpenSettings!.gameObject,
                    NativeTextHelper.T("联机设置", "COOP SETTINGS"));
            }
            else if (s.ConnectionState == ConnectionState.Connecting)
            {
                showDisconnect = true;
                NativeTextHelper.SetLabel(_rowDisconnect!.gameObject,
                    NativeTextHelper.T("取消连接", "CANCEL CONNECTION"));
            }
            else
            {
                bool inMenu = GameManager.instance != null && GameManager.instance.IsMenuScene();
                showPrimary = true;
                if (s.IsHost)
                {
                    NativeTextHelper.SetLabel(_rowPrimary!.gameObject,
                        s.ActiveBackend == TransportBackend.SteamSockets
                            ? NativeTextHelper.T("邀请 Steam 好友", "INVITE STEAM FRIENDS")
                            : (s.ActiveBackend == TransportBackend.DirectLan
                                ? NativeTextHelper.T($"复制局域网 IP ({s.ActiveTicket})", $"COPY LAN IP ({s.ActiveTicket})")
                                : NativeTextHelper.T("复制房间码", "COPY ROOM CODE")));
                }
                else
                {
                    NativeTextHelper.SetLabel(_rowPrimary!.gameObject,
                        NativeTextHelper.T("载入房主存档并汇合", "LOAD HOST SAVE & WARP"));
                    if (!inMenu)
                    {
                        showSecondary = true;
                        NativeTextHelper.SetLabel(_rowSecondary!.gameObject,
                            NativeTextHelper.T("仅同步世界进度", "SYNC WORLD ONLY"));
                    }
                }

                if (!inMenu && s.RemotePeers.Count > 0)
                {
                    var peer = GetSelectedPeer(s);
                    if (peer != null)
                    {
                        showWarp = true;
                        NativeTextHelper.SetLabel(_rowWarpPeer!.gameObject, NativeTextHelper.T(
                            $"传送至队友：{peer.Name}",
                            $"WARP TO: {peer.Name}"));
                    }
                }

                showSettings = true;
                NativeTextHelper.SetLabel(_rowOpenSettings!.gameObject,
                    NativeTextHelper.T("联机设置", "COOP SETTINGS"));

                showDisconnect = true;
                NativeTextHelper.SetLabel(_rowDisconnect!.gameObject,
                    NativeTextHelper.T("断开联机", "DISCONNECT"));
            }

            SetSlotActive(_slotMode, showMode);
            SetSlotActive(_slotPrimary, showPrimary);
            SetSlotActive(_slotDirectIp, showDirectIp);
            SetSlotActive(_slotSecondary, showSecondary);
            SetSlotActive(_slotLanJoin, showLan);
            SetSlotActive(_slotWarpPeer, showWarp);
            SetSlotActive(_slotOpenSettings, showSettings);
            SetSlotActive(_slotDisconnect, showDisconnect);

            _lobbyVisibleSelectables.Clear();
            if (showMode && _rowMode != null) _lobbyVisibleSelectables.Add(_rowMode);
            if (showPrimary && _rowPrimary != null) _lobbyVisibleSelectables.Add(_rowPrimary);
            if (showDirectIp && _rowDirectIp != null) _lobbyVisibleSelectables.Add(_rowDirectIp);
            if (showSecondary && _rowSecondary != null) _lobbyVisibleSelectables.Add(_rowSecondary);
            if (showLan && _rowLanJoin != null) _lobbyVisibleSelectables.Add(_rowLanJoin);
            if (showWarp && _rowWarpPeer != null) _lobbyVisibleSelectables.Add(_rowWarpPeer);
            if (showSettings && _rowOpenSettings != null) _lobbyVisibleSelectables.Add(_rowOpenSettings);
            if (showDisconnect && _rowDisconnect != null) _lobbyVisibleSelectables.Add(_rowDisconnect);
            if (_coopBackBtn != null) _lobbyVisibleSelectables.Add(_coopBackBtn);

            LinkVerticalNavigationLoop(_lobbyVisibleSelectables);

            if (_coopScreen != null && _coopScreen.gameObject.activeInHierarchy)
                LayoutRebuilder.ForceRebuildLayoutImmediate(_coopContentColumn);

            RefreshBottomNoteTextOnly();

            if (reselectIfHidden && !_isTransitioning && _screenStack.Count > 0 && _screenStack.Peek() == CoopScreenId.Lobby)
            {
                if (prevSelected == null || !prevSelected.gameObject.activeInHierarchy || !_lobbyVisibleSelectables.Contains(prevSelected))
                {
                    if (_lobbyVisibleSelectables.Count > 0)
                    {
                        _lastValidLobbySelection = _lobbyVisibleSelectables[0];
                        UIManager.HighlightSelectableNoSound(_lobbyVisibleSelectables[0]);
                    }
                }
            }
        }

        private void RefreshBottomNoteTextOnly()
        {
            if (_bottomNoteText == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;

            if (_isEditingIp)
            {
                _bottomNoteText.text = NativeTextHelper.T(
                    "键入主机 IP（如 192.168.1.23 或 IP:端口） · Enter 连接 · Ctrl+V 粘贴 · ESC 取消",
                    "Type Host IP (e.g. 192.168.1.23) · Enter Join · Ctrl+V Paste · ESC Cancel");
                return;
            }

            if (s.IsActive)
            {
                string role = s.IsHost ? NativeTextHelper.T("房主", "Host") : NativeTextHelper.T("客机", "Guest");
                // Show the path *and* whether motion actually rides datagrams: a Direct LAN link that
                // silently fell back to TCP looks identical to UDP unless we surface it.
                string path = s.ActiveBackend == TransportBackend.DirectLan
                    ? (s.Datagram == DatagramState.StreamOnly ? "LAN TCP" : "LAN UDP")
                    : (s.PathKind == ConnectionPathKind.Direct ? "P2P" : (s.ActiveBackend == TransportBackend.SteamSockets ? "Steam SDR" : "Relay"));
                string guard = rt.WorldSaveSync.DiskSaveGuardActive ? NativeTextHelper.T(" · 存档写保护已开启", " · Save Protected") : string.Empty;
                string extra;
                if (!string.IsNullOrEmpty(s.StatusNotice))
                {
                    extra = $"  ·  {s.StatusNotice}";
                }
                else if (!s.IsHost)
                {
                    bool hostInMenu = !s.RemotePeers.TryGetValue(s.HostPlayerId, out var hostPeer)
                        || WorldSaveSyncBridge.IsMenuSceneName(hostPeer.SceneName);
                    bool localInMenu = GameManager.instance != null && GameManager.instance.IsMenuScene();
                    if (hostInMenu)
                    {
                        extra = NativeTextHelper.T("  ·  等待房主进入存档", "  ·  Waiting for host to enter game");
                    }
                    else if (localInMenu)
                    {
                        extra = NativeTextHelper.T("  ·  房主已在游戏中，点「载入房主存档并汇合」进入", "  ·  Host in-game — click Load Host Save & Warp");
                    }
                    else
                    {
                        extra = string.Empty;
                    }
                }
                else
                {
                    extra = string.Empty;
                }
                // `±jitter` is the number that predicts stutter; `buf` is the interpolation delay in use.
                string netHealth = NativeTextHelper.T($"抖动 {s.JitterMs}ms · 缓冲 {s.InterpDelayMs}ms", $"jit ±{s.JitterMs}ms · buf {s.InterpDelayMs}ms");
                _bottomNoteText.text = $"{role}  ·  {s.TotalPlayerCount}P  ·  {path} {s.RttMs}ms · {netHealth}{guard}{extra}";
            }
            else
            {
                _bottomNoteText.text = s.StatusNotice ?? string.Empty;
            }
        }

        private void RefreshSettingsOptionValuesFromConfig()
        {
            var cfg = BridgeRuntime.Instance?.Config;
            if (cfg == null) return;

            _optSparring?.SetOptionTo(cfg.EnableSparringHitbox.Value ? 1 : 0);
            _optBossHp?.SetOptionTo(ClosestStepIndex(BossHpSteps, cfg.BossHpMultiplier.Value));
            _optEnemyHp?.SetOptionTo(ClosestStepIndex(EnemyHpSteps, cfg.EnemyHpMultiplier.Value));
            _optWorldSync?.SetOptionTo(cfg.SyncWorldProgress.Value ? 1 : 0);
            _optAudio?.SetOptionTo(cfg.EnableRemoteAudio.Value ? 1 : 0);
            _optMap?.SetOptionTo(cfg.EnableMapIcons.Value ? 1 : 0);
            _optNameplates?.SetOptionTo(cfg.ShowNameplates.Value ? 1 : 0);
            _optCloakColor?.SetOptionTo(ClosestStepIndex(CloakHuePresets, cfg.CloakHueShift.Value));
        }

        // =====================================================================
        // 9. Lobby Button Actions
        // =====================================================================

        private bool ShouldIgnoreActionClick(float cooldownSec = 0.22f)
        {
            if (_isTransitioning || _screenStack.Count == 0 || _screenStack.Peek() != CoopScreenId.Lobby)
                return true;
            if (Time.frameCount == _lastActionFrame || Time.unscaledTime - _lastActionTime < cooldownSec)
                return true;
            _lastActionFrame = Time.frameCount;
            _lastActionTime = Time.unscaledTime;
            return false;
        }

        private void OnToggleModeClicked()
        {
            if (ShouldIgnoreActionClick(0.15f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            rt.Config.PreferredBackend.Value = rt.Config.PreferredBackend.Value switch
            {
                TransportBackend.IrohP2p => TransportBackend.DirectLan,
                TransportBackend.DirectLan => TransportBackend.SteamSockets,
                _ => TransportBackend.IrohP2p,
            };
            rt.SetNotice(string.Empty);
        }

        private void OnDirectIpClicked()
        {
            if (ShouldIgnoreActionClick(0.20f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            if (string.IsNullOrEmpty(_ipInputBuffer))
                _ipInputBuffer = rt.Config.LastDirectIp.Value ?? string.Empty;

            _isEditingIp = true;
            _ipEditStartedFrame = Time.frameCount;
            if (EventSystem.current != null)
                EventSystem.current.sendNavigationEvents = false;
            UpdateDirectIpRowLabel();
            RefreshBottomNoteTextOnly();
        }

        private void UpdateDirectIpRowLabel()
        {
            if (_rowDirectIp == null) return;
            if (_isEditingIp)
            {
                string caret = ((int)(Time.unscaledTime * 2f) % 2 == 0) ? "_" : " ";
                NativeTextHelper.SetLabel(_rowDirectIp.gameObject, NativeTextHelper.T(
                    $"输入主机 IP：{_ipInputBuffer}{caret}",
                    $"HOST IP: {_ipInputBuffer}{caret}"));
            }
            else
            {
                string shown = string.IsNullOrWhiteSpace(_ipInputBuffer)
                    ? NativeTextHelper.T("点击输入 (例 192.168.1.23)", "CLICK TO TYPE IP")
                    : _ipInputBuffer;
                NativeTextHelper.SetLabel(_rowDirectIp.gameObject, NativeTextHelper.T(
                    $"输入主机 IP：{shown}",
                    $"HOST IP: {shown}"));
            }
        }

        private void ExitIpEditMode(bool cancelled)
        {
            _isEditingIp = false;
            _pendingIpPasteTask = null;
            if (EventSystem.current != null)
                EventSystem.current.sendNavigationEvents = true;

            var rt = BridgeRuntime.Instance;
            if (!cancelled && rt != null)
            {
                string target = _ipInputBuffer.Trim();
                rt.Config.LastDirectIp.Value = target;
                UpdateDirectIpRowLabel();
                if (!string.IsNullOrEmpty(target))
                {
                    rt.JoinDirectLanRoom(target, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
                    return;
                }
                rt.SetNotice(NativeTextHelper.T("请输入有效的主机局域网 IP", "Please enter a valid host IP"));
            }
            else
            {
                UpdateDirectIpRowLabel();
                RefreshBottomNoteTextOnly();
            }

            if (_rowDirectIp != null && _rowDirectIp.gameObject.activeInHierarchy)
                UIManager.HighlightSelectableNoSound(_rowDirectIp);
        }

        private void TickInlineIpEditor()
        {
            // Poll async Ctrl+V paste result
            if (_pendingIpPasteTask != null && _pendingIpPasteTask.IsCompleted)
            {
                Task<string> t = _pendingIpPasteTask;
                _pendingIpPasteTask = null;
                if (!t.IsFaulted && !string.IsNullOrWhiteSpace(t.Result))
                {
                    string pasted = t.Result.Trim();
                    var sb = new System.Text.StringBuilder(Math.Min(pasted.Length, 64));
                    for (int i = 0; i < pasted.Length && sb.Length < 64; i++)
                    {
                        char c = pasted[i];
                        if (IsAllowedIpChar(c)) sb.Append(c);
                    }
                    if (sb.Length > 0)
                        _ipInputBuffer = sb.ToString();
                }
            }

            if (Time.frameCount == _ipEditStartedFrame)
                return;

            // Cancel on ESC
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _lastBackFrame = Time.frameCount;
                _lastBackTime = Time.unscaledTime;
                ExitIpEditMode(cancelled: true);
                return;
            }

            // Confirm & connect on Enter
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                _lastActionFrame = Time.frameCount;
                _lastActionTime = Time.unscaledTime;
                ExitIpEditMode(cancelled: false);
                return;
            }

            // Paste on Ctrl+V
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (ctrl && Input.GetKeyDown(KeyCode.V))
            {
                if (_pendingIpPasteTask == null || _pendingIpPasteTask.IsCompleted)
                    _pendingIpPasteTask = ClipboardHelper.GetTextAsync(_log);
                return;
            }

            // Process typed characters (numbers, dots, colons, hostnames, backspace)
            string typed = Input.inputString;
            if (!string.IsNullOrEmpty(typed))
            {
                for (int i = 0; i < typed.Length; i++)
                {
                    char c = typed[i];
                    if (c == '\b')
                    {
                        if (_ipInputBuffer.Length > 0)
                            _ipInputBuffer = _ipInputBuffer.Substring(0, _ipInputBuffer.Length - 1);
                    }
                    else if (c == '\r' || c == '\n')
                    {
                        _lastActionFrame = Time.frameCount;
                        _lastActionTime = Time.unscaledTime;
                        ExitIpEditMode(cancelled: false);
                        return;
                    }
                    else if (IsAllowedIpChar(c) && _ipInputBuffer.Length < 64)
                    {
                        _ipInputBuffer += c;
                    }
                }
            }

            UpdateDirectIpRowLabel();
        }

        private static bool IsAllowedIpChar(char c)
        {
            return (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || c == '.' || c == ':' || c == '-' || c == '[' || c == ']';
        }

        private void OnPrimaryClicked()
        {
            if (ShouldIgnoreActionClick(0.28f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;

            if (!s.IsActive)
            {
                string room = rt.Config.DefaultRoomName.Value;
                string pin = rt.Config.DefaultRoomPin.Value;
                string player = rt.Config.PlayerName.Value;

                if (rt.Config.PreferredBackend.Value == TransportBackend.SteamSockets)
                {
                    rt.HostSteamRoom(room, pin);
                }
                else if (rt.Config.PreferredBackend.Value == TransportBackend.DirectLan)
                {
                    rt.HostDirectLanRoom(room, pin, player);
                }
                else
                {
                    rt.HostIrohRoom(room, pin, player);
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
                    _copyCount++;
                    ClipboardHelper.SetText(s.ActiveTicket, _log);
                    if (s.ActiveBackend == TransportBackend.DirectLan)
                    {
                        rt.SetNotice(NativeTextHelper.T(
                            $"局域网地址 {s.ActiveTicket} 已复制 (#{_copyCount})",
                            $"LAN address {s.ActiveTicket} copied (#{_copyCount})"));
                    }
                    else
                    {
                        rt.SetNotice(NativeTextHelper.T(
                            $"房间码已复制到剪贴板 (#{_copyCount})",
                            $"Room code copied (#{_copyCount})"));
                    }
                }
            }
            else
            {
                // Keep Coop Lobby open with live status feedback until HostSaveData arrives and triggers gameplay entry.
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.FullHostSave);
            }
        }

        private void OnSecondaryClicked()
        {
            if (ShouldIgnoreActionClick(0.28f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive)
            {
                if (rt.Config.PreferredBackend.Value == TransportBackend.SteamSockets)
                {
                    if (rt.Session.DiscoveredSteamLobbies.Count > 0)
                    {
                        var friendLobby = rt.Session.DiscoveredSteamLobbies[
                            _selectedSteamLobbyIdx % rt.Session.DiscoveredSteamLobbies.Count];
                        _selectedSteamLobbyIdx++;
                        rt.JoinSteamLobby(friendLobby.LobbyId);
                    }
                }
                else
                {
                    if (_pendingClipboardJoinTask == null || _pendingClipboardJoinTask.IsCompleted)
                    {
                        _pendingClipboardJoinIsDirectLan =
                            rt.Config.PreferredBackend.Value == TransportBackend.DirectLan;
                        rt.SetNotice(NativeTextHelper.T("正在读取剪贴板...", "Reading clipboard..."));
                        _pendingClipboardJoinTask = ClipboardHelper.GetTextAsync(_log);
                    }
                }
            }
            else if (!rt.Session.IsHost)
            {
                // Keep Coop Lobby open until HostSaveData arrives (prevents blank-screen softlock if rejected/timed out).
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.HostWorldOnly);
            }
        }

        private void OnLanJoinClicked()
        {
            if (ShouldIgnoreActionClick(0.28f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null || rt.Session.DiscoveredLanRooms.Count == 0) return;
            var lan = rt.Session.DiscoveredLanRooms[_selectedLanIdx % rt.Session.DiscoveredLanRooms.Count];
            if (lan.Ticket.StartsWith("LAN:", StringComparison.OrdinalIgnoreCase))
                rt.JoinDirectLanRoom(lan.Ticket, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
            else
                rt.JoinIrohRoom(lan.Ticket, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
        }

        private void OnWarpPeerClicked()
        {
            if (ShouldIgnoreActionClick(0.28f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var peer = GetSelectedPeer(rt.Session);
            if (peer == null) return;
            // Keep Coop Lobby open until teleport is accepted/executed (same-scene or after TeleportResponse arrives).
            if (rt.WorldSaveSync.RequestTeleportTo(peer.PlayerId))
                _selectedPeerIdx++;
        }

        private void OnOpenSettingsClicked()
        {
            if (ShouldIgnoreActionClick(0.15f)) return;
            PushCoopSettings();
        }

        private void OnDisconnectClicked()
        {
            if (ShouldIgnoreActionClick(0.25f)) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            _copyCount = 0;
            rt.Disconnect("user disconnect");
            rt.SetNotice(string.Empty);
        }

        // =====================================================================
        // 10. Minimal Borderless In-Game HUD
        // =====================================================================

        private void BuildInGameHud(UIManager ui)
        {
            if (ui.UICanvas == null) return;
            Transform? existing = ui.UICanvas.transform.Find("BT_InGameHud");
            GameObject go = existing != null
                ? existing.gameObject
                : new GameObject("BT_InGameHud", typeof(RectTransform));

            go.transform.SetParent(ui.UICanvas.transform, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(28f, -20f);
            rt.sizeDelta = new Vector2(520f, 40f);

            var txt = go.GetComponent<Text>() ?? go.AddComponent<Text>();
            txt.font = _nativeFont != null ? _nativeFont : Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            txt.fontSize = Mathf.Max(34, Mathf.RoundToInt(_nativeButtonFontSize * 0.76f));
            txt.alignment = TextAnchor.UpperLeft;
            txt.color = new Color(0.94f, 0.95f, 0.97f, 0.88f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.GetComponent<Outline>() ?? go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            go.SetActive(false);
            _inGameHudText = txt;
        }

        private void RefreshInGameHudTextOnly()
        {
            if (_inGameHudText == null) return;
            var rt = BridgeRuntime.Instance;
            var gm = GameManager.instance;
            bool inMenu = gm != null && gm.IsMenuScene();
            bool isPaused = gm != null && gm.isPaused;
            bool show = rt != null && rt.Session.IsActive && !inMenu && !isPaused && _screenStack.Count == 0 && !_isTransitioning;
            if (_inGameHudText.gameObject.activeSelf != show)
                _inGameHudText.gameObject.SetActive(show);

            if (!show || rt == null) return;
            var s = rt.Session;
            string baseHud = NativeTextHelper.T(
                $"联机 {s.TotalPlayerCount}P · {s.RttMs}ms ±{s.JitterMs}ms",
                $"Coop {s.TotalPlayerCount}P · {s.RttMs}ms ±{s.JitterMs}ms");
            bool showToast = !string.IsNullOrEmpty(s.StatusNotice)
                && s.StatusNoticeUpdatedAt > 0f
                && Time.unscaledTime - s.StatusNoticeUpdatedAt <= 5.5f;
            _inGameHudText.text = showToast ? $"{baseHud}  |  {s.StatusNotice}" : baseHud;
        }

        // =====================================================================
        // Shared Utilities
        // =====================================================================

        private static Transform GetDirectChildUnder(Transform leaf, Transform container)
        {
            Transform t = leaf;
            while (t.parent != null && t.parent != container)
                t = t.parent;
            return t;
        }

        private static void DisableAutoLayoutsOnTransform(Transform? container)
        {
            if (container == null) return;
            foreach (var lg in container.GetComponents<LayoutGroup>())
            {
                if (lg != null) lg.enabled = false;
            }
            foreach (var csf in container.GetComponents<ContentSizeFitter>())
            {
                if (csf != null) csf.enabled = false;
            }
            foreach (var mb in container.GetComponents<MonoBehaviour>())
            {
                if (mb != null && mb.GetType().Name.IndexOf("TransformLayout", StringComparison.OrdinalIgnoreCase) >= 0)
                    mb.enabled = false;
            }
        }

        private static void SetSlotActive(RectTransform? slot, bool active)
        {
            if (slot != null && slot.gameObject.activeSelf != active)
                slot.gameObject.SetActive(active);
        }

        private static void BindMenuButton(MenuButton btn, string label, Action onClick, bool isProceed)
        {
            btn.enabled = true;
            btn.interactable = true;
            btn.buttonType = isProceed ? MenuButton.MenuButtonType.Proceed : MenuButton.MenuButtonType.Activate;
            btn.cancelAction = CancelAction.LeaveOptionsMenu;
            btn.OnSubmitPressed = new UnityEvent();
            btn.OnSubmitPressed.AddListener(() => onClick());

            if (!string.IsNullOrEmpty(label))
                NativeTextHelper.SetLabel(btn.gameObject, label);
        }

        private static void StripTriggersAndConditions(GameObject go)
        {
            if (go == null) return;
            foreach (var et in go.GetComponentsInChildren<EventTrigger>(true))
            {
                if (et != null) DestroyImmediate(et);
            }
            foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                if (mb.GetType().Name.IndexOf("Condition", StringComparison.OrdinalIgnoreCase) >= 0)
                    DestroyImmediate(mb);
            }
            foreach (var sel in go.GetComponentsInChildren<MenuSelectable>(true))
            {
                if (sel == null) continue;
                if (sel.descriptionText != null)
                {
                    DestroyImmediate(sel.descriptionText.gameObject);
                    sel.descriptionText = null;
                }
                MenuSelectableEventTriggerField?.SetValue(sel, null);
                MenuSelectableHasCancelField?.SetValue(sel, false);
            }
        }

        private static List<Selectable> CollectActiveSiblingSelectables(Transform container)
        {
            var list = new List<Selectable>(container.childCount);
            for (int i = 0; i < container.childCount; i++)
            {
                Transform child = container.GetChild(i);
                if (!child.gameObject.activeSelf) continue;
                var sel = child.GetComponent<Selectable>() ?? child.GetComponentInChildren<Selectable>(false);
                if (sel != null && sel.interactable && !list.Contains(sel))
                    list.Add(sel);
            }
            return list;
        }

        private static void LinkVerticalNavigationLoop(List<Selectable> items)
        {
            int n = items.Count;
            if (n == 0) return;
            for (int i = 0; i < n; i++)
            {
                Selectable cur = items[i];
                var nav = new Navigation
                {
                    mode = Navigation.Mode.Explicit,
                    selectOnUp = items[(i - 1 + n) % n],
                    selectOnDown = items[(i + 1) % n],
                    selectOnLeft = null,
                    selectOnRight = null,
                };
                cur.navigation = nav;
            }
        }

        private static void InsertEntryIntoList(MenuButtonList list, Selectable afterTarget, Selectable toInsert)
        {
            if (EntriesField == null || EntryType == null || EntrySelectableField == null) return;
            if (!(EntriesField.GetValue(list) is Array existing)) return;

            for (int i = 0; i < existing.Length; i++)
            {
                object? e = existing.GetValue(i);
                if (e != null && ReferenceEquals(EntrySelectableField.GetValue(e), toInsert))
                    return;
            }

            object newEntry = Activator.CreateInstance(EntryType)!;
            EntrySelectableField.SetValue(newEntry, toInsert);

            Array updated = Array.CreateInstance(EntryType, existing.Length + 1);
            int dst = 0;
            bool placed = false;
            for (int i = 0; i < existing.Length; i++)
            {
                object? e = existing.GetValue(i);
                updated.SetValue(e, dst++);
                if (!placed && e != null && ReferenceEquals(EntrySelectableField.GetValue(e), afterTarget))
                {
                    updated.SetValue(newEntry, dst++);
                    placed = true;
                }
            }
            if (!placed)
                updated.SetValue(newEntry, dst);

            EntriesField.SetValue(list, updated);
        }

        private static string[] FormatScaleStepLabels(float[] steps)
        {
            var labels = new string[steps.Length];
            for (int i = 0; i < steps.Length; i++)
            {
                labels[i] = steps[i] <= 0.001f
                    ? NativeTextHelper.T("不缩放", "1.0x")
                    : $"+{steps[i]:0.0}x";
            }
            return labels;
        }

        private static PauseMenuButton? FindPauseOptionsButton(Transform pauseRoot)
        {
            var pmbs = pauseRoot.GetComponentsInChildren<PauseMenuButton>(true);
            for (int i = 0; i < pmbs.Length; i++)
            {
                var p = pmbs[i];
                if (p == null) continue;
                if (p.pauseButtonType == PauseMenuButton.PauseButtonType.Options ||
                    p.gameObject.name.IndexOf("Options", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return p;
                }
            }
            return null;
        }

        private static int ClosestStepIndex(float[] steps, float val)
        {
            int best = 0;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < steps.Length; i++)
            {
                float d = Mathf.Abs(steps[i] - val);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    best = i;
                }
            }
            return best;
        }

        private RemotePeerState? GetSelectedPeer(SessionModel s)
        {
            if (s.RemotePeers.Count == 0) return null;
            int idx = _selectedPeerIdx % s.RemotePeers.Count;
            int i = 0;
            foreach (var kv in s.RemotePeers)
            {
                if (i == idx) return kv.Value;
                i++;
            }
            return null;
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

        private static Transform? FindChildContains(Transform root, string substr)
        {
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t != root && t.name.IndexOf(substr, StringComparison.OrdinalIgnoreCase) >= 0)
                    return t;
            }
            return null;
        }
    }
}
