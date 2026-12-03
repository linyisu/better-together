using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using BetterTogether.Bridge;
using BetterTogether.Native;
using GlobalEnums;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    /// <summary>
    /// Complete native Silksong UI manager built on two genuine cloned `MenuScreen`s:
    /// 1. `_coopScreen` (cloned from `UIManager.optionsMenuScreen` — pure white `MenuButton`s,
    ///    zero yellow banners, native topFleur/bottomFleur/backButton, deterministic vertical spacing).
    /// 2. `_settingsScreen` (cloned from `UIManager.gameOptionsMenuScreen` — genuine `typeof(MenuOptionHorizontal)`
    ///    `< 左右切换 >` rows with native slider audio, arrow clicks, and deterministic vertical spacing).
    ///
    /// Guarantees 100% uninterrupted Keyboard & Gamepad focus on Main Menu, Pause Menu, and both Coop screens.
    /// </summary>
    public sealed class NativeCoopMenuManager : MonoBehaviour
    {
        public static NativeCoopMenuManager? Instance { get; private set; }

        private static readonly FieldInfo? EntriesField =
            typeof(MenuButtonList).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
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

        private enum ActiveCoopView
        {
            None = 0,
            Lobby = 1,
            Settings = 2,
        }

        public bool IsAnyCoopScreenOpen => _view != ActiveCoopView.None;

        private ManualLogSource _log = null!;
        private UIManager? _ui;
        private bool _built;
        private bool _isTransitioning;
        private bool _openedFromPause;
        private bool _sessionSubscribed;
        private ActiveCoopView _view = ActiveCoopView.None;

        private float _lastProbeTime;
        private float _lastNavCheckTime;
        private float _lastHudRefreshTime;

        // Main Menu & Pause Menu Native Entries
        private MenuButton? _mainMenuEntry;
        private MenuButtonList? _mainMenuList;
        private PauseMenuButton? _pauseMenuEntry;
        private MenuButtonList? _pauseMenuList;

        // Screen 1: Coop Lobby Screen (cloned from optionsMenuScreen)
        private MenuScreen? _coopScreen;
        private MenuButtonList? _coopList;
        private RectTransform? _coopContentRoot;
        private GameObject? _buttonTemplate;
        private float _lobbyTemplateLocalX;
        private float _lobbyTemplateHeight = 56f;
        private MenuButton? _coopBackBtn;
        private Font? _nativeFont;
        private Text? _bottomNoteText;

        private MenuButton? _rowMode;
        private MenuButton? _rowPrimary;
        private MenuButton? _rowSecondary;
        private MenuButton? _rowLanJoin;
        private MenuButton? _rowWarpPeer;
        private MenuButton? _rowOpenSettings;
        private MenuButton? _rowDisconnect;
        private readonly List<Selectable> _lobbyVisibleSelectables = new List<Selectable>(8);

        // Screen 2: Coop Settings Screen (cloned from gameOptionsMenuScreen with genuine MenuOptionHorizontal)
        private MenuScreen? _settingsScreen;
        private MenuButtonList? _settingsList;
        private RectTransform? _settingsContentRoot;
        private GameObject? _horizOptionTemplate;
        private float _settingsTemplateLocalX;
        private float _settingsTemplateHeight = 50f;
        private MenuButton? _settingsBackBtn;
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

        private static readonly float[] BossHpSteps = { 0f, 0.5f, 1.0f, 1.5f, 2.0f, 3.0f };
        private static readonly float[] EnemyHpSteps = { 0f, 0.5f, 1.0f, 1.5f, 2.0f };

        // Focus Guardian State
        private Selectable? _lastValidLobbySelection;
        private Selectable? _lastValidSettingsSelection;
        private int _selectedLanIdx;
        private int _selectedPeerIdx;

        // Minimal borderless in-game HUD (only during active gameplay when connected)
        private Text? _inGameHudText;

        public void Initialize(ManualLogSource log)
        {
            Instance = this;
            _log = log;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        public bool IsPauseCoopButton(PauseMenuButton btn) => btn != null && btn == _pauseMenuEntry;

        private void Update()
        {
            if (!_built)
            {
                if (Time.unscaledTime - _lastProbeTime < 0.35f) return;
                _lastProbeTime = Time.unscaledTime;
                TryInitializeAll();
                return;
            }

            if (_pauseMenuEntry == null && _ui != null && _ui.pauseMenuScreen != null)
            {
                TryInjectPauseMenu(_ui);
            }

            // 1. Per-frame Focus Guardian while Coop Lobby or Coop Settings screen is open
            if (_view != ActiveCoopView.None && !_isTransitioning)
            {
                MaintainActiveCoopFocus();
            }
            else if (_view == ActiveCoopView.None && Time.unscaledTime - _lastNavCheckTime >= 0.25f)
            {
                // 2. Periodic Navigation Guardian for Main Menu & Pause Menu so Up/Down ALWAYS reaches "联机"
                _lastNavCheckTime = Time.unscaledTime;
                if (_ui?.mainMenuScreen != null && _ui.mainMenuScreen.gameObject.activeInHierarchy)
                    RepairMainMenuNavigation();
                if (_ui?.pauseMenuScreen != null && _ui.pauseMenuScreen.gameObject.activeInHierarchy)
                    RepairPauseMenuNavigation();
            }

            // 3. Lightweight text-only refresh for subtle HUD & bottom note (never toggles button active states)
            if (Time.unscaledTime - _lastHudRefreshTime >= 0.5f)
            {
                _lastHudRefreshTime = Time.unscaledTime;
                RefreshInGameHudTextOnly();
                if (_view == ActiveCoopView.Lobby && !_isTransitioning)
                    RefreshBottomNoteTextOnly();
            }
        }

        private void TryInitializeAll()
        {
            var ui = UIManager.instance;
            var rt = BridgeRuntime.Instance;
            if (ui == null || rt == null || ui.optionsMenuScreen == null || ui.gameOptionsMenuScreen == null)
                return;

            _ui = ui;

            try
            {
                if (_coopScreen == null)
                    BuildCoopLobbyScreen(ui);
                if (_settingsScreen == null)
                    BuildCoopSettingsScreen(ui);
                if (_mainMenuEntry == null)
                    TryInjectMainMenu(ui);
                if (_pauseMenuEntry == null && ui.pauseMenuScreen != null)
                    TryInjectPauseMenu(ui);
                if (_inGameHudText == null)
                    BuildInGameHud(ui);

                if (!_sessionSubscribed)
                {
                    rt.OnSessionChanged += OnSessionStateChanged;
                    _sessionSubscribed = true;
                }

                _built = _coopScreen != null && _settingsScreen != null && _mainMenuEntry != null;
                if (_built)
                    _log.LogInfo("Native Silksong Coop Lobby & Settings MenuScreens initialized cleanly.");
            }
            catch (Exception ex)
            {
                _log.LogError($"NativeCoopMenuManager init error: {ex}");
            }
        }

        private void OnSessionStateChanged()
        {
            if (_view == ActiveCoopView.Lobby && !_isTransitioning)
                RebuildLobbyRows();
            RefreshInGameHudTextOnly();
        }

        // =====================================================================
        // 1. Build Native Coop Lobby Screen (Cloned from optionsMenuScreen)
        // =====================================================================

        private void BuildCoopLobbyScreen(UIManager ui)
        {
            MenuScreen cloned = Instantiate(ui.optionsMenuScreen, ui.optionsMenuScreen.transform.parent);
            cloned.name = "BetterTogether_CoopScreen";
            cloned.gameObject.SetActive(false);

            try
            {
                _coopScreen = cloned;
                _coopList = cloned.GetComponent<MenuButtonList>();

                Transform? title = FindChildContains(cloned.transform, "Title");
                if (title != null)
                    NativeTextHelper.SetLabel(title.gameObject, NativeTextHelper.T("联机", "MULTIPLAYER"));

                var allBtns = cloned.GetComponentsInChildren<MenuButton>(true);
                var contentBtns = new List<MenuButton>(8);
                for (int i = 0; i < allBtns.Length; i++)
                {
                    var b = allBtns[i];
                    if (b == null) continue;
                    if (cloned.backButton != null && (b == cloned.backButton || b.gameObject == cloned.backButton.gameObject))
                    {
                        _coopBackBtn = b;
                        continue;
                    }
                    contentBtns.Add(b);
                }

                if (contentBtns.Count == 0)
                    throw new InvalidOperationException("No MenuButton found in optionsMenuScreen.");

                // Find true common container of all Options MenuButtons (handles wrapper GameObjects automatically!)
                var btnTransforms = new List<Transform>(contentBtns.Count);
                for (int i = 0; i < contentBtns.Count; i++)
                    btnTransforms.Add(contentBtns[i].transform);

                _coopContentRoot = FindLowestCommonContainer(btnTransforms, cloned.transform);

                // Disable any LayoutGroup / ContentSizeFitter / TransformLayout on _coopContentRoot so rows NEVER stack!
                DisableConflictingAutoLayouts(_coopContentRoot);

                MenuButton firstBtn = contentBtns[0];
                Transform firstRowRoot = GetDirectChildUnderContainer(firstBtn.transform, _coopContentRoot);

                _lobbyTemplateLocalX = firstRowRoot.localPosition.x;
                if (firstRowRoot is RectTransform firstRt && firstRt.rect.height > 10f)
                    _lobbyTemplateHeight = firstRt.rect.height;

                Text? sampleTxt = firstBtn.GetComponentInChildren<Text>(true);
                if (sampleTxt != null && sampleTxt.font != null)
                    _nativeFont = sampleTxt.font;

                // Save clean inactive row template outside _coopContentRoot
                _buttonTemplate = Instantiate(firstRowRoot.gameObject, cloned.transform);
                _buttonTemplate.name = "BT_ButtonTemplate";
                StripTriggersAndConditions(_buttonTemplate);
                _buttonTemplate.SetActive(false);

                // Remove all original Options row children from _coopContentRoot (preserving Back/Fleurs/Title if inside)
                CleanContainerRows(_coopContentRoot, cloned, _coopBackBtn);

                if (_coopBackBtn != null)
                {
                    StripTriggersAndConditions(_coopBackBtn.gameObject);
                    BindMenuButton(_coopBackBtn, NativeTextHelper.T("返回", "BACK"), HandleBackNavigation, isProceed: false);
                }

                CreateSubtleBottomNote(cloned.transform);

                _rowMode = SpawnLobbyButton("BT_Mode", OnToggleModeClicked, isProceed: false);
                _rowPrimary = SpawnLobbyButton("BT_Primary", OnPrimaryClicked, isProceed: false);
                _rowSecondary = SpawnLobbyButton("BT_Secondary", OnSecondaryClicked, isProceed: false);
                _rowLanJoin = SpawnLobbyButton("BT_LanJoin", OnLanJoinClicked, isProceed: false);
                _rowWarpPeer = SpawnLobbyButton("BT_WarpPeer", OnWarpPeerClicked, isProceed: false);
                _rowOpenSettings = SpawnLobbyButton("BT_OpenSettings", OnOpenSettingsClicked, isProceed: true);
                _rowDisconnect = SpawnLobbyButton("BT_Disconnect", OnDisconnectClicked, isProceed: false);

                RebuildLobbyRows();
            }
            catch
            {
                _coopScreen = null;
                DestroyImmediate(cloned.gameObject);
                throw;
            }
        }

        private void CreateSubtleBottomNote(Transform screenRoot)
        {
            var go = new GameObject("BT_BottomNote", typeof(RectTransform));
            go.transform.SetParent(screenRoot, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 0f);
            rt.anchorMax = new Vector2(0.5f, 0f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(0f, 185f);
            rt.sizeDelta = new Vector2(1200f, 34f);

            var txt = go.AddComponent<Text>();
            txt.font = _nativeFont;
            txt.fontSize = 20;
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = new Color(0.88f, 0.89f, 0.92f, 0.82f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            _bottomNoteText = txt;
        }

        private MenuButton SpawnLobbyButton(string name, Action onClick, bool isProceed)
        {
            GameObject go = Instantiate(_buttonTemplate!, _coopContentRoot!);
            go.name = name;
            StripTriggersAndConditions(go);
            NormalizeRowVerticalAnchor(go.transform as RectTransform, _lobbyTemplateHeight);
            var btn = go.GetComponent<MenuButton>() ?? go.GetComponentInChildren<MenuButton>(true);
            BindMenuButton(btn, string.Empty, onClick, isProceed);
            return btn;
        }

        // =====================================================================
        // 2. Build Native Coop Settings Screen (Cloned from gameOptionsMenuScreen)
        // =====================================================================

        private void BuildCoopSettingsScreen(UIManager ui)
        {
            MenuScreen cloned = Instantiate(ui.gameOptionsMenuScreen, ui.gameOptionsMenuScreen.transform.parent);
            cloned.name = "BetterTogether_CoopSettingsScreen";
            cloned.gameObject.SetActive(false);

            try
            {
                // Remove GameMenuOptions / MenuScroller controllers so they never mutate our cloned Settings screen
                foreach (var gmo in cloned.GetComponentsInChildren<GameMenuOptions>(true))
                {
                    if (gmo != null) DestroyImmediate(gmo);
                }
                foreach (var scroller in cloned.GetComponentsInChildren<MenuScroller>(true))
                {
                    if (scroller != null) DestroyImmediate(scroller);
                }
                foreach (var sr in cloned.GetComponentsInChildren<ScrollRect>(true))
                {
                    if (sr != null) sr.enabled = false;
                }

                _settingsScreen = cloned;
                _settingsList = cloned.GetComponent<MenuButtonList>();
                if (cloned.backButton != null)
                    _settingsBackBtn = cloned.backButton;

                Transform? title = FindChildContains(cloned.transform, "Title");
                if (title != null)
                    NativeTextHelper.SetLabel(title.gameObject, NativeTextHelper.T("联机设置", "COOP SETTINGS"));

                // IMPORTANT: Pick an exact typeof(MenuOptionHorizontal) (NOT MenuLanguageSetting / MenuResolutionSetting,
                // whose virtual UpdateText() overrides expect GameSettings / language tables!).
                var existingHoriz = cloned.GetComponentsInChildren<MenuOptionHorizontal>(true);
                if (existingHoriz.Length == 0)
                    throw new InvalidOperationException("No MenuOptionHorizontal found in gameOptionsMenuScreen.");

                MenuOptionHorizontal? sampleHoriz = null;
                var horizTransforms = new List<Transform>(existingHoriz.Length);
                for (int i = 0; i < existingHoriz.Length; i++)
                {
                    var h = existingHoriz[i];
                    if (h == null) continue;
                    horizTransforms.Add(h.transform);
                    if (sampleHoriz == null && h.GetType() == typeof(MenuOptionHorizontal))
                        sampleHoriz = h;
                }

                if (sampleHoriz == null)
                    sampleHoriz = ReplaceSubclassWithPlainHorizontal(existingHoriz[0]);

                // Find true common container of all option rows (handles per-option wrapper GameObjects!)
                _settingsContentRoot = FindLowestCommonContainer(horizTransforms, cloned.transform);
                DisableConflictingAutoLayouts(_settingsContentRoot);

                Transform templateRoot = GetDirectChildUnderContainer(sampleHoriz.transform, _settingsContentRoot);
                _settingsTemplateLocalX = templateRoot.localPosition.x;
                if (templateRoot is RectTransform tRt && tRt.rect.height > 10f)
                    _settingsTemplateHeight = tRt.rect.height;

                _horizOptionTemplate = Instantiate(templateRoot.gameObject, cloned.transform);
                _horizOptionTemplate.name = "BT_HorizOptionTemplate";
                StripTriggersAndConditions(_horizOptionTemplate);
                foreach (var ms in _horizOptionTemplate.GetComponentsInChildren<MenuSetting>(true))
                {
                    if (ms != null) DestroyImmediate(ms);
                }
                var tplOpt = _horizOptionTemplate.GetComponentInChildren<MenuOptionHorizontal>(true);
                if (tplOpt != null)
                {
                    tplOpt.localizeText = false;
                    tplOpt.menuSetting = null;
                    tplOpt.applyButton = null;
                    tplOpt.refreshListOnChange = null;
                }
                _horizOptionTemplate.SetActive(false);

                // Clean all original option rows from _settingsContentRoot
                CleanContainerRows(_settingsContentRoot, cloned, _settingsBackBtn);

                // Hide any leftover Reset/Apply MenuButtons cloned outside _settingsContentRoot except _settingsBackBtn
                foreach (var mb in cloned.GetComponentsInChildren<MenuButton>(true))
                {
                    if (mb == null) continue;
                    if (_horizOptionTemplate != null && mb.transform.IsChildOf(_horizOptionTemplate.transform)) continue;
                    if (_settingsBackBtn != null && mb == _settingsBackBtn) continue;
                    mb.gameObject.SetActive(false);
                }

                // Also hide any leftover description texts (e.g. languageOptionDescription) outside _settingsContentRoot
                foreach (var txt in cloned.GetComponentsInChildren<Text>(true))
                {
                    if (txt == null) continue;
                    if (title != null && txt.transform.IsChildOf(title)) continue;
                    if (_settingsBackBtn != null && txt.transform.IsChildOf(_settingsBackBtn.transform)) continue;
                    if (_horizOptionTemplate != null && txt.transform.IsChildOf(_horizOptionTemplate.transform)) continue;
                    if (_settingsContentRoot != null && txt.transform.IsChildOf(_settingsContentRoot)) continue;
                    txt.gameObject.SetActive(false);
                }

                if (_settingsBackBtn != null)
                {
                    StripTriggersAndConditions(_settingsBackBtn.gameObject);
                    BindMenuButton(_settingsBackBtn, NativeTextHelper.T("返回", "BACK"), HandleBackNavigation, isProceed: false);
                }

                var cfg = BridgeRuntime.Instance!.Config;
                string[] onOff = { NativeTextHelper.T("关闭", "OFF"), NativeTextHelper.T("开启", "ON") };
                string[] bossSteps =
                {
                    NativeTextHelper.T("不缩放", "1.0x"),
                    "+0.5x", "+1.0x", "+1.5x", "+2.0x", "+3.0x"
                };
                string[] enemySteps =
                {
                    NativeTextHelper.T("不缩放", "1.0x"),
                    "+0.5x", "+1.0x", "+1.5x", "+2.0x"
                };

                _optSparring = SpawnHorizontalOption("BT_Opt_Sparring",
                    NativeTextHelper.T("无伤切磋碰撞", "SPARRING HITBOX"),
                    onOff, cfg.EnableSparringHitbox.Value ? 1 : 0,
                    idx => cfg.EnableSparringHitbox.Value = idx == 1);

                _optBossHp = SpawnHorizontalOption("BT_Opt_BossHp",
                    NativeTextHelper.T("Boss 血量倍率", "BOSS HP SCALE"),
                    bossSteps, ClosestStepIndex(BossHpSteps, cfg.BossHpMultiplier.Value),
                    idx => cfg.BossHpMultiplier.Value = BossHpSteps[Mathf.Clamp(idx, 0, BossHpSteps.Length - 1)]);

                _optEnemyHp = SpawnHorizontalOption("BT_Opt_EnemyHp",
                    NativeTextHelper.T("小怪血量倍率", "ENEMY HP SCALE"),
                    enemySteps, ClosestStepIndex(EnemyHpSteps, cfg.EnemyHpMultiplier.Value),
                    idx => cfg.EnemyHpMultiplier.Value = EnemyHpSteps[Mathf.Clamp(idx, 0, EnemyHpSteps.Length - 1)]);

                _optWorldSync = SpawnHorizontalOption("BT_Opt_WorldSync",
                    NativeTextHelper.T("世界机关同步", "SYNC WORLD"),
                    onOff, cfg.SyncWorldProgress.Value ? 1 : 0,
                    idx => cfg.SyncWorldProgress.Value = idx == 1);

                _optAudio = SpawnHorizontalOption("BT_Opt_Audio",
                    NativeTextHelper.T("队友音效同步", "TEAMMATE SFX"),
                    onOff, cfg.EnableRemoteAudio.Value ? 1 : 0,
                    idx => cfg.EnableRemoteAudio.Value = idx == 1);

                _optMap = SpawnHorizontalOption("BT_Opt_Map",
                    NativeTextHelper.T("地图队友标点", "MAP PINS"),
                    onOff, cfg.EnableMapIcons.Value ? 1 : 0,
                    idx => cfg.EnableMapIcons.Value = idx == 1);

                _optNameplates = SpawnHorizontalOption("BT_Opt_Nameplates",
                    NativeTextHelper.T("队友头顶名牌", "NAMEPLATES"),
                    onOff, cfg.ShowNameplates.Value ? 1 : 0,
                    idx => cfg.ShowNameplates.Value = idx == 1);

                _settingsVisibleSelectables.Clear();
                _settingsVisibleSelectables.Add(_optSparring);
                _settingsVisibleSelectables.Add(_optBossHp);
                _settingsVisibleSelectables.Add(_optEnemyHp);
                _settingsVisibleSelectables.Add(_optWorldSync);
                _settingsVisibleSelectables.Add(_optAudio);
                _settingsVisibleSelectables.Add(_optMap);
                _settingsVisibleSelectables.Add(_optNameplates);
                if (_settingsBackBtn != null) _settingsVisibleSelectables.Add(_settingsBackBtn);

                LayoutRowsBetweenFleurAndBack(
                    _settingsScreen,
                    _settingsContentRoot,
                    _settingsVisibleSelectables,
                    _settingsBackBtn,
                    _settingsTemplateLocalX,
                    preferredStep: 54f);

                LinkVerticalNavigationLoop(_settingsVisibleSelectables);
                SyncMenuButtonListEntries(_settingsList, _settingsVisibleSelectables);
                if (_settingsScreen != null && _settingsVisibleSelectables.Count > 0)
                    _settingsScreen.defaultHighlight = _settingsVisibleSelectables[0];
            }
            catch
            {
                _settingsScreen = null;
                _optionCallbacks.Clear();
                DestroyImmediate(cloned.gameObject);
                throw;
            }
        }

        private static MenuOptionHorizontal ReplaceSubclassWithPlainHorizontal(MenuOptionHorizontal sub)
        {
            GameObject go = sub.gameObject;
            Text optTxt = sub.optionText;
            Animator left = sub.leftCursor;
            Animator right = sub.rightCursor;
            Animator hi = sub.selectHighlight;
            DestroyImmediate(sub);

            var plain = go.AddComponent<MenuOptionHorizontal>();
            plain.optionText = optTxt;
            plain.leftCursor = left;
            plain.rightCursor = right;
            plain.selectHighlight = hi;
            plain.localizeText = false;
            return plain;
        }

        private MenuOptionHorizontal SpawnHorizontalOption(
            string name, string title, string[] options, int initialIdx, Action<int> onChanged)
        {
            GameObject go = Instantiate(_horizOptionTemplate!, _settingsContentRoot!);
            go.name = name;
            StripTriggersAndConditions(go);
            NormalizeRowVerticalAnchor(go.transform as RectTransform, _settingsTemplateHeight);
            go.SetActive(true);

            var opt = go.GetComponentInChildren<MenuOptionHorizontal>(true);
            opt.enabled = true;
            opt.interactable = true;
            opt.cancelAction = CancelAction.LeaveOptionsMenu;
            NativeTextHelper.ConfigureHorizontalOption(opt, go, title, options, initialIdx);
            _optionCallbacks[opt] = onChanged;
            return opt;
        }

        internal void OnHorizontalOptionChanged(MenuOptionHorizontal opt)
        {
            if (opt != null && _optionCallbacks.TryGetValue(opt, out var cb))
            {
                cb(opt.selectedOptionIndex);
            }
        }

        // =====================================================================
        // 3. Main Menu & Pause Menu Injection + Sibling Navigation Repair
        // =====================================================================

        private void TryInjectMainMenu(UIManager ui)
        {
            if (ui.mainMenuButtons == null || ui.mainMenuButtons.optionsButton == null) return;
            MenuButton optBtn = ui.mainMenuButtons.optionsButton;

            GameObject clone = Instantiate(optBtn.gameObject, optBtn.transform.parent);
            clone.name = "BetterTogether_MainMenuButton";
            StripTriggersAndConditions(clone);
            clone.transform.SetSiblingIndex(optBtn.transform.GetSiblingIndex() + 1);
            clone.SetActive(true);

            var mb = clone.GetComponent<MenuButton>();
            BindMenuButton(mb, NativeTextHelper.T("联机", "MULTIPLAYER"), () => OpenCoopLobby(fromPause: false), isProceed: true);
            mb.cancelAction = optBtn.cancelAction;

            _mainMenuEntry = mb;
            _mainMenuList = optBtn.GetComponentInParent<MenuButtonList>();
            if (_mainMenuList != null)
                InsertEntryIntoList(_mainMenuList, optBtn, mb);

            RepairMainMenuNavigation();
        }

        private void TryInjectPauseMenu(UIManager ui)
        {
            if (ui.pauseMenuScreen == null || _pauseMenuEntry != null) return;

            PauseMenuButton? optPmb = FindPauseOptionsButton(ui.pauseMenuScreen.transform);
            if (optPmb == null) return;

            Transform pauseContainer = optPmb.transform.parent;
            Transform optRowRoot = GetDirectChildUnderContainer(optPmb.transform, pauseContainer as RectTransform);

            GameObject clone = Instantiate(optRowRoot.gameObject, pauseContainer);
            clone.name = "BetterTogether_PauseMenuButton";
            StripTriggersAndConditions(clone);
            clone.transform.SetSiblingIndex(optRowRoot.GetSiblingIndex() + 1);
            clone.SetActive(true);

            var pmb = clone.GetComponent<PauseMenuButton>() ?? clone.GetComponentInChildren<PauseMenuButton>(true);
            pmb.enabled = true;
            pmb.interactable = true;
            NativeTextHelper.SetLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            _pauseMenuEntry = pmb;
            _pauseMenuList = ui.pauseMenuScreen.GetComponentInChildren<MenuButtonList>(true);
            if (_pauseMenuList != null)
                InsertEntryIntoList(_pauseMenuList, optPmb, pmb);

            EnsurePauseContainerSpacing(pauseContainer);
            RepairPauseMenuNavigation();
        }

        private static void EnsurePauseContainerSpacing(Transform? pauseContainer)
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

            // Manual sibling coordinates: space active children evenly between top and bottom Y
            var activeRows = new List<Transform>(pauseContainer.childCount);
            float topY = float.MinValue;
            float botY = float.MaxValue;
            for (int i = 0; i < pauseContainer.childCount; i++)
            {
                Transform c = pauseContainer.GetChild(i);
                if (!c.gameObject.activeSelf) continue;
                if (c.GetComponent<Selectable>() == null && c.GetComponentInChildren<Selectable>(false) == null) continue;
                activeRows.Add(c);
                if (c.localPosition.y > topY) topY = c.localPosition.y;
                if (c.localPosition.y < botY) botY = c.localPosition.y;
            }

            if (activeRows.Count >= 3 && topY - botY > 40f)
            {
                float step = (topY - botY) / (activeRows.Count - 1);
                for (int i = 0; i < activeRows.Count; i++)
                {
                    Vector3 lp = activeRows[i].localPosition;
                    activeRows[i].localPosition = new Vector3(lp.x, topY - i * step, lp.z);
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

            OpenCoopLobby(fromPause: true);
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
            if (list == _mainMenuList)
                RepairMainMenuNavigation();
            else if (list == _pauseMenuList)
                RepairPauseMenuNavigation();
            else if (list == _coopList && _lobbyVisibleSelectables.Count > 1)
                LinkVerticalNavigationLoop(_lobbyVisibleSelectables);
            else if (list == _settingsList && _settingsVisibleSelectables.Count > 1)
                LinkVerticalNavigationLoop(_settingsVisibleSelectables);
        }

        internal void RepairMainMenuNavigation()
        {
            if (_mainMenuEntry == null || _ui?.mainMenuButtons?.optionsButton == null) return;
            Transform container = _ui.mainMenuButtons.optionsButton.transform.parent;
            if (container == null) return;

            var active = CollectActiveSiblingSelectables(container);
            if (active.Count > 1)
                LinkVerticalNavigationLoop(active);
        }

        private void RepairPauseMenuNavigation()
        {
            if (_pauseMenuEntry == null) return;
            Transform? container = _pauseMenuList != null ? _pauseMenuEntry.transform.parent : _pauseMenuEntry.transform.parent;
            while (container != null && container.parent != null && CollectActiveSiblingSelectables(container).Count <= 1)
                container = container.parent;
            if (container == null) return;

            EnsurePauseContainerSpacing(container);
            var active = CollectActiveSiblingSelectables(container);
            if (active.Count > 1)
                LinkVerticalNavigationLoop(active);
        }

        // =====================================================================
        // 4. Per-Frame Focus Guardian (Guarantees Keyboard/Gamepad NEVER Dies)
        // =====================================================================

        private void MaintainActiveCoopFocus()
        {
            var es = EventSystem.current;
            if (es == null) return;

            if (!es.sendNavigationEvents)
                es.sendNavigationEvents = true;

            MenuScreen? activeScreen = _view == ActiveCoopView.Settings ? _settingsScreen : _coopScreen;
            List<Selectable> validList = _view == ActiveCoopView.Settings ? _settingsVisibleSelectables : _lobbyVisibleSelectables;
            if (activeScreen == null || validList.Count == 0) return;

            GameObject? curGo = es.currentSelectedGameObject;
            if (curGo != null && curGo.activeInHierarchy && curGo.transform.IsChildOf(activeScreen.transform))
            {
                var curSel = curGo.GetComponent<Selectable>();
                if (curSel != null && curSel.interactable)
                {
                    if (_view == ActiveCoopView.Settings) _lastValidSettingsSelection = curSel;
                    else _lastValidLobbySelection = curSel;
                    return;
                }
            }

            Selectable? fallback = _view == ActiveCoopView.Settings ? _lastValidSettingsSelection : _lastValidLobbySelection;
            if (fallback == null || !fallback.gameObject.activeInHierarchy || !fallback.interactable)
                fallback = validList[0];

            SelectSelectableWithCursors(fallback);
        }

        private static void SelectSelectableWithCursors(Selectable target)
        {
            if (target == null || EventSystem.current == null) return;
            EventSystem.current.firstSelectedGameObject = target.gameObject;
            EventSystem.current.SetSelectedGameObject(null);
            UIManager.HighlightSelectableNoSound(target);

            var ms = target as MenuSelectable;
            if (ms != null)
            {
                TriggerShowAnimator(ms.leftCursor);
                TriggerShowAnimator(ms.rightCursor);
                TriggerShowAnimator(ms.selectHighlight);
            }
        }

        private static void TriggerShowAnimator(Animator? anim)
        {
            if (anim == null || !anim.gameObject.activeInHierarchy) return;
            anim.ResetTrigger("hide");
            anim.SetTrigger("show");
        }

        // =====================================================================
        // 5. Native Silksong Screen Transitions
        // =====================================================================

        public void OpenCoopLobby(bool fromPause)
        {
            if (_view != ActiveCoopView.None || _isTransitioning || _ui == null || _coopScreen == null) return;
            _openedFromPause = fromPause;
            StartCoroutine(CoEnterLobby(fromPause));
        }

        public void HandleBackNavigation()
        {
            if (_isTransitioning || _view == ActiveCoopView.None) return;
            if (_view == ActiveCoopView.Settings)
                StartCoroutine(CoSettingsToLobby());
            else
                StartCoroutine(CoLeaveLobby());
        }

        private IEnumerator CoEnterLobby(bool fromPause)
        {
            var ui = _ui!;
            _isTransitioning = true;
            _view = ActiveCoopView.Lobby;

            InputHandler.Instance?.StopUIInput();

            if (ui.optionsMenuScreen != null && ui.optionsMenuScreen.gameObject.activeSelf)
                ui.optionsMenuScreen.gameObject.SetActive(false);

            if (!fromPause)
            {
                if (ui.gameTitle != null)
                    StartCoroutine(FadeSpriteAlpha(ui.gameTitle, 0f, 0.2f));
                if (ui.subtitleFSM != null)
                    ui.subtitleFSM.SendEvent("FADE OUT");
                if (ui.mainMenuScreen != null)
                {
                    ui.mainMenuScreen.interactable = false;
                    ui.mainMenuScreen.blocksRaycasts = false;
                    yield return StartCoroutine(ui.FadeOutCanvasGroup(ui.mainMenuScreen));
                }
            }
            else if (ui.pauseMenuScreen != null)
            {
                yield return StartCoroutine(ui.HideMenu(ui.pauseMenuScreen));
            }

            _coopScreen!.gameObject.SetActive(true);
            Canvas.ForceUpdateCanvases();
            RebuildLobbyRows();
            AnchorBottomNoteAboveBack();

            yield return StartCoroutine(ui.ShowMenu(_coopScreen));
            InputHandler.Instance?.StartUIInput();

            LinkVerticalNavigationLoop(_lobbyVisibleSelectables);
            if (_lobbyVisibleSelectables.Count > 0)
            {
                _lastValidLobbySelection = _lobbyVisibleSelectables[0];
                SelectSelectableWithCursors(_lobbyVisibleSelectables[0]);
            }

            _isTransitioning = false;
        }

        private IEnumerator CoLobbyToSettings()
        {
            var ui = _ui!;
            _isTransitioning = true;
            InputHandler.Instance?.StopUIInput();

            if (_coopScreen != null)
                yield return StartCoroutine(ui.HideMenu(_coopScreen));

            _view = ActiveCoopView.Settings;
            _settingsScreen!.gameObject.SetActive(true);
            Canvas.ForceUpdateCanvases();
            RefreshSettingsOptionValuesFromConfig();
            LayoutRowsBetweenFleurAndBack(
                _settingsScreen,
                _settingsContentRoot,
                _settingsVisibleSelectables,
                _settingsBackBtn,
                _settingsTemplateLocalX,
                preferredStep: 54f);

            yield return StartCoroutine(ui.ShowMenu(_settingsScreen));
            InputHandler.Instance?.StartUIInput();

            LinkVerticalNavigationLoop(_settingsVisibleSelectables);
            if (_settingsVisibleSelectables.Count > 0)
            {
                _lastValidSettingsSelection = _settingsVisibleSelectables[0];
                SelectSelectableWithCursors(_settingsVisibleSelectables[0]);
            }

            _isTransitioning = false;
        }

        private IEnumerator CoSettingsToLobby()
        {
            var ui = _ui!;
            _isTransitioning = true;
            InputHandler.Instance?.StopUIInput();

            if (_settingsScreen != null)
                yield return StartCoroutine(ui.HideMenu(_settingsScreen));

            _view = ActiveCoopView.Lobby;
            _coopScreen!.gameObject.SetActive(true);
            Canvas.ForceUpdateCanvases();
            RebuildLobbyRows();
            AnchorBottomNoteAboveBack();

            yield return StartCoroutine(ui.ShowMenu(_coopScreen));
            InputHandler.Instance?.StartUIInput();

            LinkVerticalNavigationLoop(_lobbyVisibleSelectables);
            Selectable target = _rowOpenSettings != null && _rowOpenSettings.gameObject.activeInHierarchy
                ? (Selectable)_rowOpenSettings
                : _lobbyVisibleSelectables[0];
            _lastValidLobbySelection = target;
            SelectSelectableWithCursors(target);

            _isTransitioning = false;
        }

        private IEnumerator CoLeaveLobby()
        {
            var ui = _ui!;
            _isTransitioning = true;
            InputHandler.Instance?.StopUIInput();

            if (_coopScreen != null)
                yield return StartCoroutine(ui.HideMenu(_coopScreen));

            _view = ActiveCoopView.None;

            if (_openedFromPause)
            {
                yield return StartCoroutine(ui.GoToPauseMenu());
                RepairPauseMenuNavigation();
                if (_pauseMenuEntry != null)
                    SelectSelectableWithCursors(_pauseMenuEntry);
            }
            else
            {
                yield return StartCoroutine(ui.GoToMainMenu());
                RepairMainMenuNavigation();
                if (_mainMenuEntry != null)
                    SelectSelectableWithCursors(_mainMenuEntry);
            }

            _isTransitioning = false;
        }

        // =====================================================================
        // 6. Event-Driven Lobby Row Updates & Deterministic Vertical Layout
        // =====================================================================

        private void RebuildLobbyRows()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;
            var cfg = rt.Config;

            Selectable? prevSelected = EventSystem.current?.currentSelectedGameObject?.GetComponent<Selectable>();

            bool showMode = false;
            bool showPrimary = false;
            bool showSecondary = false;
            bool showLan = false;
            bool showWarp = false;
            bool showSettings = false;
            bool showDisconnect = false;

            if (!s.IsActive && s.ConnectionState != ConnectionState.Connecting)
            {
                bool isSteam = cfg.PreferredBackend.Value == TransportBackend.SteamSockets;
                showMode = true;
                NativeTextHelper.SetLabel(_rowMode!.gameObject, isSteam
                    ? NativeTextHelper.T("联机方式：Steam 好友", "MODE: STEAM FRIENDS")
                    : NativeTextHelper.T("联机方式：房码 / 局域网", "MODE: ROOM CODE / LAN"));

                showPrimary = true;
                NativeTextHelper.SetLabel(_rowPrimary!.gameObject, isSteam
                    ? NativeTextHelper.T("创建 Steam 房间", "CREATE STEAM LOBBY")
                    : NativeTextHelper.T("创建房间并复制房码", "HOST ROOM & COPY CODE"));

                if (!isSteam)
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
                showPrimary = true;
                if (s.IsHost)
                {
                    NativeTextHelper.SetLabel(_rowPrimary!.gameObject,
                        s.ActiveBackend == TransportBackend.SteamSockets
                            ? NativeTextHelper.T("邀请 Steam 好友", "INVITE STEAM FRIENDS")
                            : NativeTextHelper.T("复制房间码", "COPY ROOM CODE"));
                }
                else
                {
                    NativeTextHelper.SetLabel(_rowPrimary!.gameObject,
                        NativeTextHelper.T("载入房主存档并汇合", "LOAD HOST SAVE & WARP"));
                    showSecondary = true;
                    NativeTextHelper.SetLabel(_rowSecondary!.gameObject,
                        NativeTextHelper.T("仅同步世界进度", "SYNC WORLD ONLY"));
                }

                if (s.RemotePeers.Count > 0)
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

            SetActiveRowWrapper(_rowMode, _coopContentRoot, showMode);
            SetActiveRowWrapper(_rowPrimary, _coopContentRoot, showPrimary);
            SetActiveRowWrapper(_rowSecondary, _coopContentRoot, showSecondary);
            SetActiveRowWrapper(_rowLanJoin, _coopContentRoot, showLan);
            SetActiveRowWrapper(_rowWarpPeer, _coopContentRoot, showWarp);
            SetActiveRowWrapper(_rowOpenSettings, _coopContentRoot, showSettings);
            SetActiveRowWrapper(_rowDisconnect, _coopContentRoot, showDisconnect);

            _lobbyVisibleSelectables.Clear();
            if (showMode && _rowMode != null) _lobbyVisibleSelectables.Add(_rowMode);
            if (showPrimary && _rowPrimary != null) _lobbyVisibleSelectables.Add(_rowPrimary);
            if (showSecondary && _rowSecondary != null) _lobbyVisibleSelectables.Add(_rowSecondary);
            if (showLan && _rowLanJoin != null) _lobbyVisibleSelectables.Add(_rowLanJoin);
            if (showWarp && _rowWarpPeer != null) _lobbyVisibleSelectables.Add(_rowWarpPeer);
            if (showSettings && _rowOpenSettings != null) _lobbyVisibleSelectables.Add(_rowOpenSettings);
            if (showDisconnect && _rowDisconnect != null) _lobbyVisibleSelectables.Add(_rowDisconnect);
            if (_coopBackBtn != null) _lobbyVisibleSelectables.Add(_coopBackBtn);

            LayoutRowsBetweenFleurAndBack(
                _coopScreen,
                _coopContentRoot,
                _lobbyVisibleSelectables,
                _coopBackBtn,
                _lobbyTemplateLocalX,
                preferredStep: 66f);

            LinkVerticalNavigationLoop(_lobbyVisibleSelectables);
            SyncMenuButtonListEntries(_coopList, _lobbyVisibleSelectables);
            if (_coopScreen != null && _lobbyVisibleSelectables.Count > 0)
                _coopScreen.defaultHighlight = _lobbyVisibleSelectables[0];

            RefreshBottomNoteTextOnly();

            if (_view == ActiveCoopView.Lobby && !_isTransitioning)
            {
                if (prevSelected != null && prevSelected.gameObject.activeInHierarchy && _lobbyVisibleSelectables.Contains(prevSelected))
                {
                    _lastValidLobbySelection = prevSelected;
                }
                else if (_lobbyVisibleSelectables.Count > 0)
                {
                    _lastValidLobbySelection = _lobbyVisibleSelectables[0];
                    SelectSelectableWithCursors(_lobbyVisibleSelectables[0]);
                }
            }
        }

        private void AnchorBottomNoteAboveBack()
        {
            if (_bottomNoteText == null || _coopScreen == null || _coopBackBtn == null) return;
            Vector3 backInScreen = _coopScreen.transform.InverseTransformPoint(_coopBackBtn.transform.position);
            var rt = _bottomNoteText.rectTransform;
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.localPosition = new Vector3(backInScreen.x, backInScreen.y + 58f, 0f);
        }

        private void RefreshBottomNoteTextOnly()
        {
            if (_bottomNoteText == null) return;
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;

            if (s.IsActive)
            {
                string role = s.IsHost ? NativeTextHelper.T("房主", "Host") : NativeTextHelper.T("客机", "Guest");
                string path = s.PathKind == ConnectionPathKind.Direct ? "P2P" : (s.ActiveBackend == TransportBackend.SteamSockets ? "Steam SDR" : "Relay");
                string guard = rt.WorldSaveSync.DiskSaveGuardActive ? NativeTextHelper.T(" · 存档写保护已开启", " · Save Protected") : string.Empty;
                string extra = string.IsNullOrEmpty(s.StatusNotice) ? string.Empty : $"  ·  {s.StatusNotice}";
                _bottomNoteText.text = $"{role}  ·  {s.TotalPlayerCount}P  ·  {path} {s.RttMs}ms{guard}{extra}";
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
        }

        // =====================================================================
        // 7. Lobby Button Handlers
        // =====================================================================

        private void OnToggleModeClicked()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            rt.Config.PreferredBackend.Value =
                rt.Config.PreferredBackend.Value == TransportBackend.IrohP2p
                    ? TransportBackend.SteamSockets
                    : TransportBackend.IrohP2p;
            rt.SetNotice(string.Empty);
            RebuildLobbyRows();
        }

        private void OnPrimaryClicked()
        {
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
                else if (rt.HostIrohRoom(room, pin, player))
                {
                    SetClipboardText(s.ActiveTicket);
                    rt.SetNotice(NativeTextHelper.T("房间码已复制到剪贴板", "Room code copied to clipboard"));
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
                    rt.SetNotice(NativeTextHelper.T("房间码已复制到剪贴板", "Room code copied to clipboard"));
                }
            }
            else
            {
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.FullHostSave);
            }

            RebuildLobbyRows();
        }

        private void OnSecondaryClicked()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive)
            {
                string clip = GetClipboardText().Trim();
                if (string.IsNullOrEmpty(clip))
                    rt.SetNotice(NativeTextHelper.T("剪贴板为空，请先复制 BT1-... 房码", "Clipboard empty"));
                else
                    rt.JoinIrohRoom(clip, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
            }
            else if (!rt.Session.IsHost)
            {
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.HostWorldOnly);
            }

            RebuildLobbyRows();
        }

        private void OnLanJoinClicked()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null || rt.Session.DiscoveredLanRooms.Count == 0) return;
            var lan = rt.Session.DiscoveredLanRooms[_selectedLanIdx % rt.Session.DiscoveredLanRooms.Count];
            rt.JoinIrohRoom(lan.Ticket, rt.Config.DefaultRoomPin.Value, rt.Config.PlayerName.Value);
            RebuildLobbyRows();
        }

        private void OnWarpPeerClicked()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var peer = GetSelectedPeer(rt.Session);
            if (peer == null) return;
            rt.WorldSaveSync.RequestTeleportTo(peer.PlayerId);
            _selectedPeerIdx++;
            RebuildLobbyRows();
        }

        private void OnOpenSettingsClicked()
        {
            if (_isTransitioning || _view != ActiveCoopView.Lobby) return;
            StartCoroutine(CoLobbyToSettings());
        }

        private void OnDisconnectClicked()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            rt.Disconnect("user disconnect");
            rt.SetNotice(string.Empty);
            RebuildLobbyRows();
        }

        // =====================================================================
        // 8. Minimal Borderless In-Game HUD
        // =====================================================================

        private void BuildInGameHud(UIManager ui)
        {
            if (ui.UICanvas == null) return;
            var go = new GameObject("BT_InGameHud", typeof(RectTransform));
            go.transform.SetParent(ui.UICanvas.transform, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(28f, -20f);
            rt.sizeDelta = new Vector2(520f, 40f);

            var txt = go.AddComponent<Text>();
            txt.font = _nativeFont;
            txt.fontSize = 22;
            txt.alignment = TextAnchor.UpperLeft;
            txt.color = new Color(0.92f, 0.93f, 0.95f, 0.78f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            go.SetActive(false);
            _inGameHudText = txt;
        }

        private void RefreshInGameHudTextOnly()
        {
            if (_inGameHudText == null) return;
            var rt = BridgeRuntime.Instance;
            bool inMenu = GameManager.instance != null && GameManager.instance.IsMenuScene();
            bool show = rt != null && rt.Session.IsActive && !inMenu && _view == ActiveCoopView.None;
            if (_inGameHudText.gameObject.activeSelf != show)
                _inGameHudText.gameObject.SetActive(show);

            if (!show || rt == null) return;
            var s = rt.Session;
            _inGameHudText.text = NativeTextHelper.T(
                $"联机 {s.TotalPlayerCount}P · {s.RttMs}ms",
                $"Coop {s.TotalPlayerCount}P · {s.RttMs}ms");
        }

        // =====================================================================
        // Shared Native UI & Deterministic Layout Utilities
        // =====================================================================

        /// <summary>
        /// Computes the Lowest Common Ancestor container of a set of menu items so per-row wrapper
        /// GameObjects (such as LanguageOptionWrapper -> MenuOptionHorizontal) are preserved intact.
        /// </summary>
        private static RectTransform FindLowestCommonContainer(List<Transform> items, Transform fallbackScreenRoot)
        {
            if (items.Count == 0)
                return (RectTransform)fallbackScreenRoot;
            if (items.Count == 1)
                return (items[0].parent as RectTransform) ?? (RectTransform)fallbackScreenRoot;

            var chain = new List<Transform>(16);
            Transform? cur = items[0].parent;
            while (cur != null)
            {
                chain.Add(cur);
                if (cur == fallbackScreenRoot) break;
                cur = cur.parent;
            }

            for (int c = 0; c < chain.Count; c++)
            {
                Transform candidate = chain[c];
                bool allUnder = true;
                for (int i = 1; i < items.Count; i++)
                {
                    if (!items[i].IsChildOf(candidate))
                    {
                        allUnder = false;
                        break;
                    }
                }
                if (allUnder && candidate is RectTransform rt)
                    return rt;
            }

            return (items[0].parent as RectTransform) ?? (RectTransform)fallbackScreenRoot;
        }

        private static Transform GetDirectChildUnderContainer(Transform leaf, RectTransform? container)
        {
            if (container == null) return leaf;
            Transform t = leaf;
            while (t.parent != null && t.parent != container)
                t = t.parent;
            return t;
        }

        private static void DisableConflictingAutoLayouts(RectTransform? container)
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

        private static void NormalizeRowVerticalAnchor(RectTransform? rt, float fallbackHeight)
        {
            if (rt == null) return;
            rt.localScale = Vector3.one;
            if (Mathf.Abs(rt.anchorMin.y - rt.anchorMax.y) > 0.01f)
            {
                float h = rt.rect.height > 10f ? rt.rect.height : fallbackHeight;
                rt.anchorMin = new Vector2(rt.anchorMin.x, 0.5f);
                rt.anchorMax = new Vector2(rt.anchorMax.x, 0.5f);
                rt.pivot = new Vector2(rt.pivot.x, 0.5f);
                rt.sizeDelta = new Vector2(rt.sizeDelta.x, h);
            }
        }

        private static void CleanContainerRows(RectTransform? container, MenuScreen screen, MenuButton? backBtn)
        {
            if (container == null) return;
            Transform? title = FindChildContains(screen.transform, "Title");
            for (int i = container.childCount - 1; i >= 0; i--)
            {
                Transform child = container.GetChild(i);
                if (backBtn != null && (child == backBtn.transform || backBtn.transform.IsChildOf(child))) continue;
                if (screen.topFleur != null && (child == screen.topFleur.transform || screen.topFleur.transform.IsChildOf(child))) continue;
                if (screen.bottomFleur != null && (child == screen.bottomFleur.transform || screen.bottomFleur.transform.IsChildOf(child))) continue;
                if (title != null && (child == title || title.IsChildOf(child))) continue;
                DestroyImmediate(child.gameObject);
            }
        }

        /// <summary>
        /// Deterministically spaces all visible content rows inside `container` between `screen.topFleur`
        /// and `backBtn` using `InverseTransformPoint`, guaranteeing zero overlap regardless of container
        /// pivot/anchors or resolution scaling while preserving each row's horizontal layout.
        /// </summary>
        private static void LayoutRowsBetweenFleurAndBack(
            MenuScreen? screen,
            RectTransform? container,
            List<Selectable> visibleSelectables,
            MenuButton? backBtn,
            float rowLocalX,
            float preferredStep)
        {
            if (screen == null || container == null) return;

            var rows = new List<Transform>(visibleSelectables.Count);
            for (int i = 0; i < visibleSelectables.Count; i++)
            {
                Selectable sel = visibleSelectables[i];
                if (sel == null || sel == backBtn) continue;
                Transform rowRoot = GetDirectChildUnderContainer(sel.transform, container);
                if (rowRoot.parent == container && !rows.Contains(rowRoot))
                    rows.Add(rowRoot);
            }

            int count = rows.Count;
            if (count == 0) return;

            float fleurY = 135f;
            if (screen.topFleur != null)
            {
                fleurY = container.InverseTransformPoint(screen.topFleur.transform.position).y;
            }
            else
            {
                Transform? title = FindChildContains(screen.transform, "Title");
                if (title != null)
                    fleurY = container.InverseTransformPoint(title.position).y - 80f;
            }

            float backY = -350f;
            if (backBtn != null)
            {
                backY = container.InverseTransformPoint(backBtn.transform.position).y;
            }

            // Fallback if RectTransforms have not been laid out yet prior to first activation
            if (fleurY - backY < 180f)
            {
                fleurY = 135f;
                backY = -350f;
            }

            float span = fleurY - backY;
            float topClearance = Mathf.Max(68f, span * 0.14f);
            float bottomClearance = Mathf.Max(96f, span * 0.20f);

            float maxTopY = fleurY - topClearance;
            float minBotY = backY + bottomClearance;
            float usableHeight = Mathf.Max(160f, maxTopY - minBotY);

            float step = count > 1
                ? Mathf.Min(preferredStep, usableHeight / (count - 1))
                : preferredStep;

            // Start right in Silksong's native top-row band below topFleur (nudged slightly down when <= 3 rows)
            float startY = count <= 3 ? maxTopY - 12f : maxTopY;

            for (int i = 0; i < count; i++)
            {
                Transform row = rows[i];
                row.localScale = Vector3.one;
                row.localPosition = new Vector3(rowLocalX, startY - i * step, 0f);
            }
        }

        private static void SetActiveRowWrapper(Component? comp, RectTransform? container, bool active)
        {
            if (comp == null) return;
            Transform wrapper = GetDirectChildUnderContainer(comp.transform, container);
            if (wrapper.gameObject.activeSelf != active)
                wrapper.gameObject.SetActive(active);
            if (comp.gameObject.activeSelf != active)
                comp.gameObject.SetActive(active);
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

        private static void SyncMenuButtonListEntries(MenuButtonList? list, List<Selectable> items)
        {
            if (list == null || EntriesField == null || EntryType == null || EntrySelectableField == null) return;
            Array arr = Array.CreateInstance(EntryType, items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                object entry = Activator.CreateInstance(EntryType)!;
                EntrySelectableField.SetValue(entry, items[i]);
                arr.SetValue(entry, i);
            }
            EntriesField.SetValue(list, arr);
            list.ClearLastSelected();
        }

        private static PauseMenuButton? FindPauseOptionsButton(Transform pauseRoot)
        {
            var pmbs = pauseRoot.GetComponentsInChildren<PauseMenuButton>(true);
            for (int i = 0; i < pmbs.Length; i++)
            {
                var p = pmbs[i];
                if (p == null) continue;
                int bType = PauseButtonTypeField != null ? Convert.ToInt32(PauseButtonTypeField.GetValue(p)) : -1;
                if (bType == 1 || p.gameObject.name.IndexOf("Options", StringComparison.OrdinalIgnoreCase) >= 0)
                    return p;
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

        private static readonly PropertyInfo? ClipboardProp =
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
