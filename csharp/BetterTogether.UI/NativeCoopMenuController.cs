using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using BetterTogether.Bridge;
using BetterTogether.Native;
using GlobalEnums;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BetterTogether.UI
{
    /// <summary>
    /// 100% Native Silksong Coop MenuScreen deconstructed from `UIManager`, `MenuScreen`,
    /// `MenuButtonList`, `MainMenuOptions`, `MenuButton`, and `PauseMenuButton`:
    /// - Strips serialized `EventTrigger` & `MenuButtonListCondition` from cloned buttons so clicking
    ///   "联机" NEVER triggers `UIGoToOptionsMenu` concurrently.
    /// - Registers genuine `MenuButtonList.Entry` items + Harmony navigation hooks so Keyboard (Up/Down/Enter/Esc)
    ///   and Gamepad (D-Pad/Stick/A/B) focus "联机" and every Coop option natively with animated silk cursors.
    /// - Positions Coop MenuButtons deterministically using Silksong's measured vertical rhythm so rows never overlap.
    /// </summary>
    public sealed class NativeCoopMenuController : MonoBehaviour
    {
        public static NativeCoopMenuController? Instance { get; private set; }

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

        public bool IsOpen => _isOpen;

        private ManualLogSource _log = null!;
        private bool _built;
        private bool _isOpen;
        private bool _isTransitioning;
        private bool _openedFromPause;
        private bool _showingSettingsSubPage;
        private bool _sessionHooked;
        private float _lastProbeTime;
        private float _lastHudRefresh;

        private UIManager? _ui;
        private MenuScreen? _coopScreen;
        private MenuButtonList? _coopButtonList;
        private Transform? _buttonContainer;
        private GameObject? _menuButtonTemplate;
        private MenuButton? _backButton;
        private Font? _nativeMenuFont;
        private Text? _statusBanner;

        // Measured native OptionsMenuScreen layout geometry
        private float _rowCenterX;
        private float _measuredTopY = 125f;
        private float _measuredBottomLimitY = -195f;
        private float _measuredStepY = 66f;
        private Vector2 _templateSizeDelta = new Vector2(600f, 56f);
        private Vector2 _templateAnchorMin = new Vector2(0.5f, 0.5f);
        private Vector2 _templateAnchorMax = new Vector2(0.5f, 0.5f);
        private Vector2 _templatePivot = new Vector2(0.5f, 0.5f);

        // Dynamic MenuButton rows inside our cloned MenuScreen
        private readonly List<MenuButton> _activeRows = new List<MenuButton>(12);
        private MenuButton? _btnBackend;
        private MenuButton? _btnPrimaryAction;
        private MenuButton? _btnSecondaryAction;
        private MenuButton? _btnTertiaryAction;
        private MenuButton? _btnWarpPeer;
        private MenuButton? _btnSettingsOrDisconnect;

        // Settings Sub-page rows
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
        private MenuButtonList? _mainMenuButtonList;
        private MenuButton? _pauseMenuEntry;
        private MenuButtonList? _pauseMenuButtonList;

        // Subtle borderless in-game HUD status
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

        private void Update()
        {
            if (!_built)
            {
                if (Time.unscaledTime - _lastProbeTime < 0.4f) return;
                _lastProbeTime = Time.unscaledTime;
                TryBuildNativeMenu();
                return;
            }

            // Lazily inject Pause Menu entry once pauseMenuScreen is instantiated
            if (_pauseMenuEntry == null && _ui != null && _ui.pauseMenuScreen != null)
            {
                InjectPauseMenuEntry(_ui);
            }

            if (Time.unscaledTime - _lastHudRefresh >= 0.35f)
            {
                _lastHudRefresh = Time.unscaledTime;
                RefreshInGameHud();
                if (_isOpen && !_isTransitioning)
                    RefreshCoopScreenRows(reselectIfMissing: false);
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
                if (_pauseMenuEntry == null && ui.pauseMenuScreen != null)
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
                    _log.LogInfo("Native Silksong Coop MenuScreen + Keyboard/Gamepad navigation installed.");
            }
            catch (Exception ex)
            {
                _log.LogError($"Failed to build native Coop MenuScreen: {ex}");
            }
        }

        private void OnSessionChanged()
        {
            if (_isOpen && !_isTransitioning)
                RefreshCoopScreenRows(reselectIfMissing: true);
            RefreshInGameHud();
        }

        // =====================================================================
        // 1. Clone & Sanitize Silksong's Genuine Options MenuScreen
        // =====================================================================

        private void BuildClonedCoopScreen(UIManager ui)
        {
            MenuScreen templateScreen = ui.optionsMenuScreen;
            MenuScreen cloned = Instantiate(templateScreen, templateScreen.transform.parent);
            cloned.name = "BetterTogether_CoopMenuScreen";
            cloned.gameObject.SetActive(false);

            _coopScreen = cloned;
            _coopButtonList = cloned.GetComponent<MenuButtonList>();

            // 1. Update screen title ("联机" / "MULTIPLAYER")
            Transform? titleObj = FindChildByNameContains(cloned.transform, "Title");
            if (titleObj != null)
            {
                NativeTextHelper.SetNativeButtonLabel(titleObj.gameObject, NativeTextHelper.T("联机", "MULTIPLAYER"));
            }

            // 2. Inspect existing Options MenuButtons BEFORE destroying them so we capture exact native geometry!
            MenuButton[] existingButtons = cloned.GetComponentsInChildren<MenuButton>(true);
            var contentButtons = new List<MenuButton>(8);
            for (int i = 0; i < existingButtons.Length; i++)
            {
                var b = existingButtons[i];
                if (b == null) continue;
                if (cloned.backButton != null && (b == cloned.backButton || b.gameObject == cloned.backButton.gameObject))
                {
                    _backButton = b;
                    continue;
                }
                contentButtons.Add(b);
            }

            if (contentButtons.Count == 0)
                throw new InvalidOperationException("Could not locate MenuButton template inside optionsMenuScreen.");

            // Sort top-to-bottom by local Y to measure exact native button spacing
            contentButtons.Sort((a, b) => b.transform.localPosition.y.CompareTo(a.transform.localPosition.y));

            MenuButton templateBtn = contentButtons[0];
            _buttonContainer = templateBtn.transform.parent;

            var tRect = templateBtn.GetComponent<RectTransform>();
            if (tRect != null)
            {
                _templateAnchorMin = tRect.anchorMin;
                _templateAnchorMax = tRect.anchorMax;
                _templatePivot = tRect.pivot;
                _templateSizeDelta = tRect.sizeDelta;
                _rowCenterX = tRect.anchoredPosition.x;

                float firstY = tRect.anchoredPosition.y;
                if (contentButtons.Count >= 2)
                {
                    var secondRect = contentButtons[1].GetComponent<RectTransform>();
                    if (secondRect != null)
                    {
                        float diff = Mathf.Abs(firstY - secondRect.anchoredPosition.y);
                        if (diff >= 36f && diff <= 120f)
                        {
                            _measuredTopY = firstY;
                            _measuredStepY = diff;
                        }
                    }
                }
            }

            if (_backButton != null)
            {
                var backRect = _backButton.GetComponent<RectTransform>();
                if (backRect != null && backRect.transform.parent == _buttonContainer && backRect.anchoredPosition.y < -80f)
                {
                    _measuredBottomLimitY = backRect.anchoredPosition.y + 76f;
                }
            }

            // Capture Silksong's authentic native menu Font directly from the cloned Options button
            Text? templateText = templateBtn.GetComponentInChildren<Text>(true);
            if (templateText != null && templateText.font != null)
                _nativeMenuFont = templateText.font;

            // Disable any automatic LayoutGroup / TransformLayout on _buttonContainer so rows never stack at (0,0)
            DisableAutoLayouts(_buttonContainer);

            // Keep an inactive, completely sanitized pristine template copy
            _menuButtonTemplate = Instantiate(templateBtn.gameObject, cloned.transform);
            _menuButtonTemplate.name = "BT_MenuButtonTemplate";
            SanitizeClonedButtonObject(_menuButtonTemplate);
            _menuButtonTemplate.SetActive(false);

            // Destroy all original Options buttons (Game/Audio/Video/Gamepad/Keyboard) except Back button
            for (int i = 0; i < contentButtons.Count; i++)
            {
                DestroyImmediate(contentButtons[i].gameObject);
            }

            // Sanitize & wire Back button so clicking it ONLY closes our Coop screen (never calls UILeaveOptionsMenu!)
            if (_backButton != null)
            {
                SanitizeClonedButtonObject(_backButton.gameObject);
                WireCoopRowButton(_backButton, NativeTextHelper.T("返回", "BACK"), OnBackPressed);
            }

            // Create wide horizontal status subtitle in the EXACT same _buttonContainer coordinate space!
            CreateStatusBanner(_buttonContainer!);

            // Create Lobby MenuButtons
            _btnBackend = CreateRowButton("BT_Row_Backend", OnToggleBackend);
            _btnPrimaryAction = CreateRowButton("BT_Row_Primary", OnPrimaryAction);
            _btnSecondaryAction = CreateRowButton("BT_Row_Secondary", OnSecondaryAction);
            _btnTertiaryAction = CreateRowButton("BT_Row_Tertiary", OnTertiaryAction);
            _btnWarpPeer = CreateRowButton("BT_Row_WarpPeer", OnWarpPeer);
            _btnSettingsOrDisconnect = CreateRowButton("BT_Row_SettingsOrDisconnect", OnSettingsOrDisconnect);

            // Create Inline Settings MenuButtons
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
                RefreshCoopScreenRows(reselectIfMissing: true);
            });

            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        /// <summary>
        /// Strips serialized EventTrigger callbacks (which otherwise fire UIGoToOptionsMenu!) and
        /// platform/controller MenuButtonListConditions from a cloned Silksong MenuButton.
        /// </summary>
        private static void SanitizeClonedButtonObject(GameObject go)
        {
            if (go == null) return;

            foreach (var et in go.GetComponents<EventTrigger>())
            {
                if (et != null) DestroyImmediate(et);
            }

            foreach (var mb in go.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.IndexOf("Condition", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    DestroyImmediate(mb);
                }
            }

            var sel = go.GetComponent<MenuSelectable>();
            if (sel != null)
            {
                MenuSelectableEventTriggerField?.SetValue(sel, null);
                MenuSelectableHasCancelField?.SetValue(sel, false);
            }
        }

        private static void DisableAutoLayouts(Transform? container)
        {
            if (container == null) return;
            foreach (var lg in container.GetComponents<LayoutGroup>())
            {
                if (lg != null) lg.enabled = false;
            }
            foreach (var mb in container.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                string tn = mb.GetType().Name;
                if (tn.IndexOf("TransformLayout", StringComparison.OrdinalIgnoreCase) >= 0)
                    mb.enabled = false;
            }
        }

        private void CreateStatusBanner(Transform container)
        {
            var go = new GameObject("BT_StatusBanner", typeof(RectTransform));
            go.transform.SetParent(container, false);

            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = _templateAnchorMin;
            rt.anchorMax = _templateAnchorMax;
            rt.pivot = _templatePivot;
            // Occupies the original top slot cleanly beneath topFleur, while MenuButtons start 64px below it
            rt.anchoredPosition = new Vector2(_rowCenterX, _measuredTopY + 8f);
            rt.sizeDelta = new Vector2(1200f, 44f);

            var txt = go.AddComponent<Text>();
            txt.font = _nativeMenuFont;
            txt.fontSize = 23;
            txt.alignment = TextAnchor.MiddleCenter;
            txt.color = new Color(0.92f, 0.84f, 0.64f, 0.92f);
            txt.horizontalOverflow = HorizontalWrapMode.Overflow;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;

            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.88f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            _statusBanner = txt;
        }

        private MenuButton CreateRowButton(string name, Action onClick)
        {
            GameObject go = Instantiate(_menuButtonTemplate!, _buttonContainer!);
            go.name = name;
            SanitizeClonedButtonObject(go);

            var rect = go.GetComponent<RectTransform>();
            if (rect != null)
            {
                rect.anchorMin = _templateAnchorMin;
                rect.anchorMax = _templateAnchorMax;
                rect.pivot = _templatePivot;
                rect.sizeDelta = _templateSizeDelta;
            }

            // Ensure label never wraps into narrow multi-line columns
            var legacyTxt = go.GetComponentInChildren<Text>(true);
            if (legacyTxt != null)
            {
                legacyTxt.horizontalOverflow = HorizontalWrapMode.Overflow;
                legacyTxt.verticalOverflow = VerticalWrapMode.Overflow;
            }

            go.SetActive(false);
            var btn = go.GetComponent<MenuButton>();
            WireCoopRowButton(btn, string.Empty, onClick);
            return btn;
        }

        private static void WireCoopRowButton(MenuButton btn, string label, Action onClick)
        {
            btn.enabled = true;
            btn.interactable = true;
            btn.buttonType = MenuButton.MenuButtonType.Activate;
            // LeaveOptionsMenu calls UIManager.UIGoBack() first, which our Harmony patch intercepts cleanly
            // and then MenuSelectable.OnCancel plays Silksong's native PlayCancelSound() + vibration!
            btn.cancelAction = CancelAction.LeaveOptionsMenu;

            btn.OnSubmitPressed = new UnityEvent();
            btn.OnSubmitPressed.AddListener(() => onClick());

            if (!string.IsNullOrEmpty(label))
                NativeTextHelper.SetNativeButtonLabel(btn.gameObject, label);
        }

        // =====================================================================
        // 2. Native Main Menu & Pause Menu Injection + Keyboard/Gamepad Nav Hooks
        // =====================================================================

        private void InjectMainMenuEntry(UIManager ui)
        {
            if (ui.mainMenuButtons == null || ui.mainMenuButtons.optionsButton == null) return;
            MenuButton optBtn = ui.mainMenuButtons.optionsButton;

            GameObject clone = Instantiate(optBtn.gameObject, optBtn.transform.parent);
            clone.name = "BetterTogether_MainMenuButton";
            SanitizeClonedButtonObject(clone);
            clone.transform.SetSiblingIndex(optBtn.transform.GetSiblingIndex() + 1);

            var mb = clone.GetComponent<MenuButton>();
            if (mb == null) return;

            mb.enabled = true;
            mb.interactable = true;
            mb.buttonType = MenuButton.MenuButtonType.Proceed;
            mb.OnSubmitPressed = new UnityEvent();
            mb.OnSubmitPressed.AddListener(() => OpenCoopMenu(fromPause: false));
            NativeTextHelper.SetNativeButtonLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            _mainMenuEntry = mb;
            _mainMenuButtonList = optBtn.GetComponentInParent<MenuButtonList>();

            if (_mainMenuButtonList != null)
            {
                InsertIntoMenuButtonList(_mainMenuButtonList, optBtn, mb);
                _mainMenuButtonList.SetupActive();
            }

            OnMainMenuConfigureNavigation(ui.mainMenuButtons);
        }

        private void InjectPauseMenuEntry(UIManager ui)
        {
            if (ui.pauseMenuScreen == null || _pauseMenuEntry != null) return;

            // Locate the exact PauseMenuButton for Options (pauseButtonType == 1)
            PauseMenuButton? optPmb = null;
            var pmbs = ui.pauseMenuScreen.GetComponentsInChildren<PauseMenuButton>(true);
            for (int i = 0; i < pmbs.Length; i++)
            {
                var p = pmbs[i];
                if (p == null) continue;
                int bType = PauseButtonTypeField != null ? Convert.ToInt32(PauseButtonTypeField.GetValue(p)) : -1;
                if (bType == 1 || p.gameObject.name.IndexOf("Options", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    optPmb = p;
                    break;
                }
            }
            if (optPmb == null) return;

            GameObject clone = Instantiate(optPmb.gameObject, optPmb.transform.parent);
            clone.name = "BetterTogether_PauseMenuButton";
            SanitizeClonedButtonObject(clone);
            clone.transform.SetSiblingIndex(optPmb.transform.GetSiblingIndex() + 1);

            // Preserve animated silk cursors & flashEffect before replacing PauseMenuButton with MenuButton
            var clonedPmb = clone.GetComponent<PauseMenuButton>();
            Animator? leftCur = clonedPmb != null ? clonedPmb.leftCursor : null;
            Animator? rightCur = clonedPmb != null ? clonedPmb.rightCursor : null;
            Animator? selHi = clonedPmb != null ? clonedPmb.selectHighlight : null;
            Animator? flash = clonedPmb != null && PauseFlashEffectField != null
                ? PauseFlashEffectField.GetValue(clonedPmb) as Animator
                : null;

            if (clonedPmb != null) DestroyImmediate(clonedPmb);

            var mb = clone.GetComponent<MenuButton>() ?? clone.AddComponent<MenuButton>();
            mb.leftCursor = leftCur;
            mb.rightCursor = rightCur;
            mb.selectHighlight = selHi;
            mb.flashEffect = flash;
            mb.enabled = true;
            mb.interactable = true;
            mb.buttonType = MenuButton.MenuButtonType.Proceed;
            mb.cancelAction = CancelAction.DoNothing;
            mb.OnSubmitPressed = new UnityEvent();
            mb.OnSubmitPressed.AddListener(() => OpenCoopMenu(fromPause: true));

            // Pressing Cancel (Esc/B) while highlighting "联机" in Pause Menu unpauses cleanly just like native Pause buttons
            var cancelTrig = clone.AddComponent<EventTrigger>();
            var cancelEntry = new EventTrigger.Entry { eventID = EventTriggerType.Cancel };
            cancelEntry.callback.AddListener(_ => ui.TogglePauseGame());
            cancelTrig.triggers.Add(cancelEntry);

            NativeTextHelper.SetNativeButtonLabel(clone, NativeTextHelper.T("联机", "MULTIPLAYER"));

            _pauseMenuEntry = mb;
            _pauseMenuButtonList = optPmb.GetComponentInParent<MenuButtonList>();
            if (_pauseMenuButtonList != null)
            {
                InsertIntoMenuButtonList(_pauseMenuButtonList, optPmb, mb);
                _pauseMenuButtonList.SetupActive();
            }
        }

        internal void EnsureRegisteredInMenuButtonList(MenuButtonList list)
        {
            if (list == null) return;
            if (list == _mainMenuButtonList && _mainMenuEntry != null && _ui?.mainMenuButtons?.optionsButton != null)
            {
                InsertIntoMenuButtonList(list, _ui.mainMenuButtons.optionsButton, _mainMenuEntry);
            }
            else if (list == _pauseMenuButtonList && _pauseMenuEntry != null)
            {
                var pmbs = list.GetComponentsInChildren<PauseMenuButton>(true);
                for (int i = 0; i < pmbs.Length; i++)
                {
                    if (pmbs[i] != null && pmbs[i].gameObject.name.IndexOf("Options", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        InsertIntoMenuButtonList(list, pmbs[i], _pauseMenuEntry);
                        break;
                    }
                }
            }
        }

        internal void OnMenuButtonListSetupComplete(MenuButtonList list)
        {
            if (list == _mainMenuButtonList && _ui?.mainMenuButtons != null)
            {
                OnMainMenuConfigureNavigation(_ui.mainMenuButtons);
            }
        }

        internal void OnMainMenuConfigureNavigation(MainMenuOptions mmo)
        {
            if (mmo == null || mmo.optionsButton == null || _mainMenuEntry == null) return;
            MenuButton optBtn = mmo.optionsButton;

            // Find the next active selectable below optionsButton (ignoring _mainMenuEntry itself)
            Selectable? below = optBtn.navigation.selectOnDown;
            if (below == _mainMenuEntry)
                below = _mainMenuEntry.navigation.selectOnDown;

            if (below == null || !below.gameObject.activeInHierarchy)
            {
                if (mmo.achievementsButton != null && mmo.achievementsButton.gameObject.activeInHierarchy)
                    below = mmo.achievementsButton;
                else if (mmo.extrasButton != null && mmo.extrasButton.gameObject.activeInHierarchy)
                    below = mmo.extrasButton;
                else if (mmo.quitButton != null && mmo.quitButton.gameObject.activeInHierarchy)
                    below = mmo.quitButton;
                else
                    below = mmo.startButton;
            }

            Navigation optNav = optBtn.navigation;
            optNav.mode = Navigation.Mode.Explicit;
            optNav.selectOnDown = _mainMenuEntry;
            optBtn.navigation = optNav;

            Navigation coopNav = _mainMenuEntry.navigation;
            coopNav.mode = Navigation.Mode.Explicit;
            coopNav.selectOnUp = optBtn;
            coopNav.selectOnDown = below;
            _mainMenuEntry.navigation = coopNav;

            if (below != null && below != optBtn)
            {
                Navigation belowNav = below.navigation;
                belowNav.mode = Navigation.Mode.Explicit;
                belowNav.selectOnUp = _mainMenuEntry;
                below.navigation = belowNav;
            }
        }

        private static void InsertIntoMenuButtonList(MenuButtonList list, Selectable afterTarget, Selectable toInsert)
        {
            if (EntriesField == null || EntryType == null || EntrySelectableField == null) return;
            if (!(EntriesField.GetValue(list) is Array existing)) return;

            for (int i = 0; i < existing.Length; i++)
            {
                object? elem = existing.GetValue(i);
                if (elem != null && ReferenceEquals(EntrySelectableField.GetValue(elem), toInsert))
                    return; // Already present
            }

            object newEntry = Activator.CreateInstance(EntryType)!;
            EntrySelectableField.SetValue(newEntry, toInsert);

            Array updated = Array.CreateInstance(EntryType, existing.Length + 1);
            int dst = 0;
            bool inserted = false;
            for (int i = 0; i < existing.Length; i++)
            {
                object? elem = existing.GetValue(i);
                updated.SetValue(elem, dst++);
                if (!inserted && elem != null && ReferenceEquals(EntrySelectableField.GetValue(elem), afterTarget))
                {
                    updated.SetValue(newEntry, dst++);
                    inserted = true;
                }
            }
            if (!inserted)
                updated.SetValue(newEntry, dst);

            EntriesField.SetValue(list, updated);
        }

        private static void SetCoopMenuButtonListEntries(MenuButtonList? list, List<MenuButton> rows, MenuButton? backBtn)
        {
            if (list == null || EntriesField == null || EntryType == null || EntrySelectableField == null)
                return;

            int total = rows.Count + (backBtn != null ? 1 : 0);
            Array arr = Array.CreateInstance(EntryType, total);
            int idx = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                object entry = Activator.CreateInstance(EntryType)!;
                EntrySelectableField.SetValue(entry, rows[i]);
                arr.SetValue(entry, idx++);
            }
            if (backBtn != null)
            {
                object backEntry = Activator.CreateInstance(EntryType)!;
                EntrySelectableField.SetValue(backEntry, backBtn);
                arr.SetValue(backEntry, idx);
            }

            EntriesField.SetValue(list, arr);
            list.ClearLastSelected();
            list.SetupActive();
        }

        // =====================================================================
        // 3. Native Silksong Menu Transitions (Zero Overlap!)
        // =====================================================================

        public void OpenCoopMenu(bool fromPause)
        {
            if (_isOpen || _isTransitioning || _ui == null || _coopScreen == null) return;
            _openedFromPause = fromPause;
            _showingSettingsSubPage = false;
            RefreshCoopScreenRows(reselectIfMissing: false);
            StartCoroutine(CoEnterCoopMenu(fromPause));
        }

        public void OnBackPressed()
        {
            if (!_isOpen || _isTransitioning) return;
            if (_showingSettingsSubPage)
            {
                _showingSettingsSubPage = false;
                RefreshCoopScreenRows(reselectIfMissing: true);
                return;
            }
            StartCoroutine(CoLeaveCoopMenu());
        }

        private IEnumerator CoEnterCoopMenu(bool fromPause)
        {
            var ui = _ui!;
            _isTransitioning = true;
            _isOpen = true;

            var ih = InputHandler.Instance;
            ih?.StopUIInput();

            // Guarantee original optionsMenuScreen is never active behind us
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
            RefreshCoopScreenRows(reselectIfMissing: false);

            // UIManager.ShowMenu fades in ScreenCanvasGroup, triggers topFleur/bottomFleur "show",
            // calls MenuButtonList.SetupActive(), starts UI input, and highlights defaultHighlight!
            yield return StartCoroutine(ui.ShowMenu(_coopScreen));

            SelectFirstActiveRow();
            _isTransitioning = false;
        }

        private IEnumerator CoLeaveCoopMenu()
        {
            var ui = _ui!;
            _isTransitioning = true;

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
                if (ui.mainMenuButtons != null)
                    OnMainMenuConfigureNavigation(ui.mainMenuButtons);
            }

            _isTransitioning = false;
        }

        private void SelectFirstActiveRow()
        {
            Selectable? target = _activeRows.Count > 0 ? (Selectable)_activeRows[0] : _backButton;
            if (target == null) return;

            if (_coopScreen != null)
                _coopScreen.defaultHighlight = target;

            if (EventSystem.current != null)
            {
                EventSystem.current.SetSelectedGameObject(null);
                UIManager.HighlightSelectableNoSound(target);
                foreach (Transform child in target.transform)
                {
                    var anim = child.GetComponent<Animator>();
                    if (anim != null)
                    {
                        anim.ResetTrigger("hide");
                        anim.SetTrigger("show");
                    }
                }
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

        // =====================================================================
        // 4. Deterministic Row Positioning & Native MenuButtonList Wiring
        // =====================================================================

        private void RefreshCoopScreenRows(bool reselectIfMissing)
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;
            var s = rt.Session;
            var cfg = rt.Config;

            UpdateStatusBanner(rt);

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
                    $"Boss 血量倍率：+{cfg.BossHpMultiplier.Value:F1}x",
                    $"BOSS HP: +{cfg.BossHpMultiplier.Value:F1}x"));
                ShowRow(_btnOptEnemyHp, NativeTextHelper.T(
                    $"小怪血量倍率：+{cfg.EnemyHpMultiplier.Value:F1}x",
                    $"ENEMY HP: +{cfg.EnemyHpMultiplier.Value:F1}x"));
                ShowRow(_btnOptSparring, NativeTextHelper.T(
                    $"无伤切磋碰撞：{(cfg.EnableSparringHitbox.Value ? "开启" : "关闭")}",
                    $"SPARRING HITBOX: {(cfg.EnableSparringHitbox.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptWorldSync, NativeTextHelper.T(
                    $"世界机关同步：{(cfg.SyncWorldProgress.Value ? "开启" : "关闭")}",
                    $"WORLD SYNC: {(cfg.SyncWorldProgress.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptAudio, NativeTextHelper.T(
                    $"队友音效同步：{(cfg.EnableRemoteAudio.Value ? "开启" : "关闭")}",
                    $"TEAMMATE SFX: {(cfg.EnableRemoteAudio.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptMap, NativeTextHelper.T(
                    $"地图队友标点：{(cfg.EnableMapIcons.Value ? "开启" : "关闭")}",
                    $"MAP PINS: {(cfg.EnableMapIcons.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptNameplates, NativeTextHelper.T(
                    $"队友头顶名牌：{(cfg.ShowNameplates.Value ? "开启" : "关闭")}",
                    $"NAMEPLATES: {(cfg.ShowNameplates.Value ? "ON" : "OFF")}"));
                ShowRow(_btnOptBackToLobby, NativeTextHelper.T("返回联机菜单", "BACK TO MULTIPLAYER"));
            }
            else if (!s.IsActive && s.ConnectionState != ConnectionState.Connecting)
            {
                bool isSteam = cfg.PreferredBackend.Value == TransportBackend.SteamSockets;
                ShowRow(_btnBackend, isSteam
                    ? NativeTextHelper.T("联机模式：Steam 好友", "MODE: STEAM FRIENDS")
                    : NativeTextHelper.T("联机模式：房码 / 局域网", "MODE: ROOM CODE / LAN"));

                ShowRow(_btnPrimaryAction, isSteam
                    ? NativeTextHelper.T("创建 Steam 房间", "CREATE STEAM LOBBY")
                    : NativeTextHelper.T("创建房间（自动复制房码）", "HOST ROOM (COPY CODE)"));

                if (!isSteam)
                {
                    ShowRow(_btnSecondaryAction, NativeTextHelper.T("粘贴房码加入房间", "JOIN FROM CLIPBOARD"));

                    if (s.DiscoveredLanRooms.Count > 0)
                    {
                        _selectedLanIndex %= s.DiscoveredLanRooms.Count;
                        var lan = s.DiscoveredLanRooms[_selectedLanIndex];
                        ShowRow(_btnTertiaryAction, NativeTextHelper.T(
                            $"加入局域网：{lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})",
                            $"JOIN LAN: {lan.HostName} ({lan.PlayerCount}/{lan.MaxPlayers})"));
                    }
                }

                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("玩法与同步设置", "GAMEPLAY SETTINGS"));
            }
            else if (s.ConnectionState == ConnectionState.Connecting)
            {
                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("取消连接", "CANCEL CONNECTION"));
            }
            else
            {
                if (s.IsHost)
                {
                    if (s.ActiveBackend == TransportBackend.SteamSockets)
                        ShowRow(_btnPrimaryAction, NativeTextHelper.T("邀请 Steam 好友", "INVITE STEAM FRIENDS"));
                    else
                        ShowRow(_btnPrimaryAction, NativeTextHelper.T("复制房间码", "COPY ROOM CODE"));
                }
                else
                {
                    ShowRow(_btnPrimaryAction, NativeTextHelper.T("载入房主存档并汇合", "LOAD HOST SAVE & WARP"));
                    ShowRow(_btnSecondaryAction, NativeTextHelper.T("仅同步房主世界进度", "SYNC HOST WORLD ONLY"));
                }

                if (s.RemotePeers.Count > 0)
                {
                    var peer = GetSelectedPeer(s);
                    if (peer != null)
                    {
                        ShowRow(_btnWarpPeer, NativeTextHelper.T(
                            $"传送至队友：{peer.Name}",
                            $"WARP TO: {peer.Name}"));
                    }
                }

                ShowRow(_btnTertiaryAction, NativeTextHelper.T("玩法与同步设置", "GAMEPLAY SETTINGS"));
                ShowRow(_btnSettingsOrDisconnect, NativeTextHelper.T("断开联机", "DISCONNECT"));
            }

            PositionActiveRowsDeterministically();
            SetCoopMenuButtonListEntries(_coopButtonList, _activeRows, _backButton);
            WireExplicitVerticalNavigation();

            if (reselectIfMissing && EventSystem.current != null)
            {
                var cur = EventSystem.current.currentSelectedGameObject;
                if (cur == null || !cur.activeInHierarchy)
                    SelectFirstActiveRow();
            }
        }

        private void PositionActiveRowsDeterministically()
        {
            int count = _activeRows.Count;
            if (count == 0) return;

            // Leave 68px below _statusBanner (which sits at _measuredTopY + 8f) so text never collides
            float firstRowMaxY = _measuredTopY - 60f;
            float availSpan = Mathf.Max(150f, firstRowMaxY - _measuredBottomLimitY);
            float step = count > 1
                ? Mathf.Min(_measuredStepY, availSpan / (count - 1))
                : _measuredStepY;

            float totalHeight = (count - 1) * step;
            float midY = (firstRowMaxY + _measuredBottomLimitY) * 0.5f;
            float startY = Mathf.Min(firstRowMaxY, midY + totalHeight * 0.5f + 16f);

            for (int i = 0; i < count; i++)
            {
                var rect = _activeRows[i].GetComponent<RectTransform>();
                if (rect != null)
                {
                    rect.anchoredPosition = new Vector2(_rowCenterX, startY - i * step);
                }
            }
        }

        private void WireExplicitVerticalNavigation()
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
                string role = s.IsHost ? NativeTextHelper.T("房主", "HOST") : NativeTextHelper.T("客机", "GUEST");
                string path = s.PathKind switch
                {
                    ConnectionPathKind.Direct => "P2P Direct",
                    ConnectionPathKind.Relay => "Relay",
                    ConnectionPathKind.Mixed => "Direct+Relay",
                    _ => s.ActiveBackend == TransportBackend.SteamSockets ? "Steam SDR" : "P2P",
                };
                string guard = rt.WorldSaveSync.DiskSaveGuardActive
                    ? NativeTextHelper.T(" · 本地存档写保护中", " · SAVE PROTECTED")
                    : string.Empty;
                string extra = string.IsNullOrEmpty(s.StatusNotice) ? string.Empty : $"  |  {s.StatusNotice}";
                _statusBanner.text = $"{role} · {s.TotalPlayerCount}人在线 · {path} · {s.RttMs}ms{guard}{extra}";
            }
            else if (!string.IsNullOrEmpty(s.StatusNotice))
            {
                _statusBanner.text = s.StatusNotice;
            }
            else
            {
                int lanCount = s.DiscoveredLanRooms.Count;
                _statusBanner.text = lanCount > 0
                    ? NativeTextHelper.T($"局域网已发现 {lanCount} 个房间", $"Discovered {lanCount} LAN room(s)")
                    : NativeTextHelper.T("未联机 · 键鼠与手柄原生控制 · 无伤切磋已启用", "Offline · Native Keyboard & Gamepad · Zero-Damage Sparring");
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
            RefreshCoopScreenRows(reselectIfMissing: true);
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
                    rt.SetNotice(NativeTextHelper.T("房间已创建，房码已复制到剪贴板", "Room hosted! Code copied to clipboard"));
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
                    rt.SetNotice(NativeTextHelper.T("房码已复制到剪贴板，发给好友即可加入", "Room code copied to clipboard"));
                }
            }
            else
            {
                rt.WorldSaveSync.RequestHostSave(HostSaveSyncMode.FullHostSave);
            }

            RefreshCoopScreenRows(reselectIfMissing: true);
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
                    rt.SetNotice(NativeTextHelper.T("剪贴板为空，请先复制 BT1-... 房码", "Clipboard empty. Copy a BT1-... code first"));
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

            RefreshCoopScreenRows(reselectIfMissing: true);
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
                RefreshCoopScreenRows(reselectIfMissing: true);
                SelectFirstActiveRow();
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
            RefreshCoopScreenRows(reselectIfMissing: true);
        }

        private void OnSettingsOrDisconnect()
        {
            var rt = BridgeRuntime.Instance;
            if (rt == null) return;

            if (!rt.Session.IsActive && rt.Session.ConnectionState != ConnectionState.Connecting)
            {
                _showingSettingsSubPage = true;
                RefreshCoopScreenRows(reselectIfMissing: true);
                SelectFirstActiveRow();
            }
            else
            {
                rt.Disconnect("user disconnect");
                RefreshCoopScreenRows(reselectIfMissing: true);
                SelectFirstActiveRow();
            }
        }

        private void OnCycleBossHp()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            float next = cfg.BossHpMultiplier.Value + 0.5f;
            if (next > 3.01f) next = 0f;
            cfg.BossHpMultiplier.Value = (float)Math.Round(next, 1);
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnCycleEnemyHp()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            float next = cfg.EnemyHpMultiplier.Value + 0.5f;
            if (next > 3.01f) next = 0f;
            cfg.EnemyHpMultiplier.Value = (float)Math.Round(next, 1);
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnToggleSparring()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableSparringHitbox.Value = !cfg.EnableSparringHitbox.Value;
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnToggleWorldSync()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.SyncWorldProgress.Value = !cfg.SyncWorldProgress.Value;
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnToggleAudio()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableRemoteAudio.Value = !cfg.EnableRemoteAudio.Value;
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnToggleMap()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.EnableMapIcons.Value = !cfg.EnableMapIcons.Value;
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        private void OnToggleNameplates()
        {
            var cfg = BridgeRuntime.Instance!.Config;
            cfg.ShowNameplates.Value = !cfg.ShowNameplates.Value;
            RefreshCoopScreenRows(reselectIfMissing: false);
        }

        // =====================================================================
        // 6. Subtle Borderless In-Game HUD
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
