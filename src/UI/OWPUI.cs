// OWPUI.cs — in-game mod menu for Open World Practice Mod.
// Layout, colors, behavior cloned from MaxPracticeUI.cs minus the
// PonceMods.Shared.ModMenuHub registration and the hub-return on close —
// this panel opens with F1 directly and Escape just closes it.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    public class OWPUI : MonoBehaviour
    {
        // F1 opens/closes the panel.  Skip UI entirely on a dedicated server.
        private static readonly Key ToggleKey = Key.F1;

        private UITK.UIDocument _doc;
        private UITK.VisualElement _panel;
        private UITK.VisualElement _backdrop;
        private UITK.VisualElement _commandsSectionVE;
        private UITK.VisualElement _helpSectionVE;
        private UITK.ScrollView _commandsScroll;
        private UITK.Button _tabCommands;
        private UITK.Button _tabHelp;
        private UITK.VisualElement _captureOverlay;
        private UITK.Label _captureLabel;

        private bool _isVisible;
        private bool _savedCursorState;
        private CursorLockMode _prevLockState = CursorLockMode.None;
        private bool _prevCursorVisible;

        private bool _isCapturing;
        private UITK.Button _captureButton;
        private Action<string> _captureCommit;
        private bool _captureStarted;
        private float _captureWindowEnd;
        private float _captureLastBestAt;
        private int _captureBestWeight;
        private OWPKeybindManager.KeyChord _captureBestChord;

        private enum UiTab { Commands, Settings, Help }
        private UiTab _activeTab = UiTab.Commands;

        // SETTINGS tab references — built once, kept in sync with config.
        private UITK.VisualElement _settingsSectionVE;
        private UITK.Button _tabSettings;
        private bool _spawnModeOverStickUI;

        private class CmdRow
        {
            // Fixed command (one row per command label) — no longer user-selectable.
            public string Command;
            public List<string> Chords = new List<string>();
            public UITK.VisualElement Chips;
            public UITK.VisualElement Row;
        }
        private readonly List<CmdRow> _cmdRows = new List<CmdRow>();

        // ── Bindable command list ──────────────────────────────────────
        // Display label → command string.  Every entry here renders as one
        // row in the COMMANDS tab.  /owp_* commands ride the CMM channel;
        // everything else falls through to chat (server-side IsChatAvailable
        // patch defangs the rate limiter so this still works on heavy spam).
        private static readonly Dictionary<string, string> LABEL_TO_COMMAND = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Per-player puck binds (CMM-routed)
            { "SPAWN PUCK",        "/owp_spawn"   },
            { "GROUND PASS FWD",   "/owp_fpfwd"   },
            { "GROUND PASS BACK",  "/owp_fpback"  },
            { "HIGH PASS FWD",     "/owp_apfwd"   },
            { "HIGH PASS BACK",    "/owp_apback"  },
            { "LIFT PUCK",         "/owp_lift"    },
            { "RANDOM HIT",        "/owp_rhit"    },
            { "SET SPAWN POINT",   "/owp_setspawn"},
            { "TELEPORT TO SPAWN", "/owp_tpspawn" },

            // Movement / scene
            { "GO TO SPAWN",       "/spawnpoint"     },
            { "RETURN TO RINK",    "/rinkreturn"     },
            { "RETURN TO WORLD",   "/worldreturn"    },

            // Practice props (chat-routed; only fully visible on host)
            { "CLEAR PROPS",       "/clearobjects"},
            { "TARGET",            "/target"      },
            { "TARGET EASY",       "/targeteasy"  },
            { "TARGET HARD",       "/targethard"  },
            { "OBSTACLE COURSE",   "/p1"          },
            { "GRID REFERENCE",    "/gr"          },
            { "ZIGZAG DRILL",      "/spawnzigzag" },
            { "RANDOM GATES",      "/randomgates" },
        };

        private static readonly Dictionary<string, string> COMMAND_TO_LABEL = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "/owp_spawn",    "SPAWN PUCK"        },
            { "/owp_fpfwd",    "GROUND PASS FWD"   },
            { "/owp_fpback",   "GROUND PASS BACK"  },
            { "/owp_apfwd",    "HIGH PASS FWD"     },
            { "/owp_apback",   "HIGH PASS BACK"    },
            { "/owp_lift",     "LIFT PUCK"         },
            { "/owp_rhit",     "RANDOM HIT"        },
            { "/owp_setspawn", "SET SPAWN POINT"   },
            { "/owp_tpspawn",  "TELEPORT TO SPAWN" },
            { "/spawnpoint",   "GO TO SPAWN"     },
            { "/rinkreturn",   "RETURN TO RINK"  },
            { "/worldreturn",  "RETURN TO WORLD" },
            { "/clearobjects", "CLEAR PROPS"       },
            { "/target",       "TARGET"            },
            { "/targeteasy",   "TARGET EASY"       },
            { "/targethard",   "TARGET HARD"       },
            { "/p1",           "OBSTACLE COURSE"   },
            { "/gr",           "GRID REFERENCE"    },
            { "/spawnzigzag",  "ZIGZAG DRILL"      },
            { "/randomgates",  "RANDOM GATES"      },
        };

        private static readonly List<string> ALL_COMMAND_LABELS = new List<string>
        {
            "SPAWN PUCK", "GROUND PASS FWD", "GROUND PASS BACK",
            "HIGH PASS FWD", "HIGH PASS BACK",
            "LIFT PUCK", "RANDOM HIT",
            "SET SPAWN POINT", "TELEPORT TO SPAWN",
            "GO TO SPAWN", "RETURN TO RINK", "RETURN TO WORLD",
            "CLEAR PROPS",
            "TARGET", "TARGET EASY", "TARGET HARD",
            "OBSTACLE COURSE", "GRID REFERENCE",
            "ZIGZAG DRILL", "RANDOM GATES",
        };

        // ── Styling ─────────────────────────────────────────────────────
        // Modern dark palette — deeper blacks, single saturated accent for
        // active states, soft borders for definition without "boxy" lines.
        // Stored as Color (not Color32) because Color → StyleColor has an
        // implicit conversion; Color32 → StyleColor does not.
        private static readonly Color PanelBg        = (Color)new Color32(20, 20, 24, 245);
        private static readonly Color PanelBorder    = (Color)new Color32(48, 48, 56, 255);
        private static readonly Color RowBg          = (Color)new Color32(34, 34, 40, 255);
        private static readonly Color RowBgHover     = (Color)new Color32(44, 44, 52, 255);
        private static readonly Color TextFieldBg    = (Color)new Color32(28, 28, 34, 255);
        private static readonly Color ButtonBg       = (Color)new Color32(48, 48, 56, 255);
        private static readonly Color FooterBtnBg    = (Color)new Color32(40, 40, 48, 255);
        private static readonly Color TabActiveBg    = (Color)new Color32(34, 34, 40, 255);
        private static readonly Color TabInactiveBg  = (Color)new Color32(24, 24, 30, 255);
        private static readonly Color ChipBg         = (Color)new Color32(48, 48, 56, 255);
        private static readonly Color ChipXBg        = (Color)new Color32(70, 70, 80, 255);
        private static readonly Color Backdrop       = (Color)new Color32(0, 0, 0, 140);

        // Accent — emerald/teal.
        private static readonly Color Accent         = (Color)new Color32(64, 196, 160, 255);
        private static readonly Color AccentDim      = (Color)new Color32(36, 130, 108, 255);
        private static readonly Color Capture        = (Color)new Color32(220, 150, 70, 255);
        private static readonly Color Danger         = (Color)new Color32(220, 80, 80, 255);

        private static readonly Color TextPrimary    = (Color)new Color32(240, 240, 245, 255);
        private static readonly Color TextMuted      = (Color)new Color32(155, 155, 165, 255);
        private static readonly Color TextDim        = (Color)new Color32(110, 110, 120, 255);

        private const float BTN_H    = 38f;
        private const float BTN_W    = 124f;
        private const float BTN_W_RM = 110f;
        private const float GAP      = 8f;
        private const float ROW_RADIUS = 6f;
        private const float BTN_RADIUS = 5f;

        private static Font _uiFont;

        private static Font GetUIFont()
        {
            if (_uiFont != null) return _uiFont;
            try
            {
                var uiManager = MonoBehaviourSingleton<UIManager>.Instance;
                if (uiManager != null && uiManager.PanelSettings != null)
                {
                    var textSettings = uiManager.PanelSettings.textSettings;
                    if (textSettings != null && textSettings.defaultFontAsset != null)
                    {
                        _uiFont = textSettings.defaultFontAsset.sourceFontFile;
                        if (_uiFont != null) return _uiFont;
                    }
                }
            }
            catch { }

            try { _uiFont = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { }
            if (_uiFont == null)
            {
                try
                {
                    _uiFont = Font.CreateDynamicFontFromOSFont(
                        new[] { "Arial", "Helvetica Neue", "Segoe UI", "Liberation Sans", "Noto Sans" }, 16);
                }
                catch { }
            }
            return _uiFont;
        }

        private static void ForceUIFont(UITK.VisualElement ve)
        {
            var f = GetUIFont();
            if (f == null) return;
            ve.style.unityFont = f;
        }

        private static void MakeReadable(UITK.Label l)
        {
            l.style.color = Color.white;
            l.style.unityFont = GetUIFont();
        }

        private static void MakeReadable(UITK.Button b)
        {
            b.style.color = Color.white;
            b.style.unityFont = GetUIFont();
        }

        // ── Lifecycle ──────────────────────────────────────────────────
        private void Start()
        {
            // Skip UI on dedicated server (no display).
            if (Application.isBatchMode ||
                SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                enabled = false;
                return;
            }
            OWPKeybindManager.Initialize();
        }

        private void OnDestroy()
        {
            _panel?.RemoveFromHierarchy();
            _backdrop?.RemoveFromHierarchy();
            _captureOverlay?.RemoveFromHierarchy();
        }

        public void ToggleUI()
        {
            if (_isVisible) HideUI();
            else ShowUI();
        }

        private void ShowUI()
        {
            if (_panel == null) CreateUI();
            if (_panel == null) return;

            _prevLockState     = UnityEngine.Cursor.lockState;
            _prevCursorVisible = UnityEngine.Cursor.visible;
            _savedCursorState  = true;

            UnityEngine.Cursor.lockState = CursorLockMode.None;
            UnityEngine.Cursor.visible = true;

            _backdrop.style.display = DisplayStyle.Flex;
            _panel.style.display    = DisplayStyle.Flex;
            _isVisible = true;

            LoadRowsFromConfig();
        }

        private void HideUI()
        {
            if (_panel == null) return;
            if (_isCapturing) CancelCapture();

            _backdrop.style.display = DisplayStyle.None;
            _panel.style.display    = DisplayStyle.None;
            _isVisible = false;
            RestoreCursor();
        }

        private void RestoreCursor()
        {
            if (!_savedCursorState) return;
            UnityEngine.Cursor.lockState = _prevLockState;
            UnityEngine.Cursor.visible = _prevCursorVisible;
            _savedCursorState = false;
        }

        private void Update()
        {
            // Mod is inert on vanilla servers / when offline.  Force-hide the
            // panel if it happened to be open when ModPresence flipped off, and
            // ignore F1 / keybind dispatch entirely until we're back on a
            // server that has the mod (or hosting one ourselves).
            if (!Net.ModPresence.Active)
            {
                if (_isVisible) HideUI();
                return;
            }

            // Toggle UI with F1 (works even when panel is closed).
            var kb = Keyboard.current;
            if (kb != null && !IsChatOpen() && kb[ToggleKey].wasPressedThisFrame && !_isCapturing)
            {
                ToggleUI();
                return;
            }

            if (!_isVisible && !_isCapturing)
            {
                ProcessKeybindInputs();
                return;
            }

            if (!_isVisible) return;
            if (kb == null && !_isCapturing) return;

            if (_isCapturing)
            {
                if (kb != null && kb.escapeKey.wasPressedThisFrame) { CancelCapture(); return; }

                if (!_captureStarted)
                {
                    if (AnyInputPressedThisFrame())
                    {
                        _captureStarted = true;
                        _captureWindowEnd = Time.unscaledTime + 1.0f;
                        if (_captureLabel != null)
                            _captureLabel.text = "Release keys/buttons to confirm binding...";
                    }
                }
                else
                {
                    var chord = SnapshotCurrentChord();
                    bool any = (chord.Keys != null && chord.Keys.Length > 0) || chord.Ctrl || chord.Shift || chord.Alt;
                    if (any)
                    {
                        int w = ChordWeight(chord);
                        if (w > _captureBestWeight)
                        {
                            _captureBestChord = chord;
                            _captureBestWeight = w;
                            _captureLastBestAt = Time.unscaledTime;
                            if (_captureLabel != null)
                                _captureLabel.text = OWPKeybindManager.ChordToString(chord) + " - release to confirm";
                        }
                    }

                    bool allReleased = !HasAnyInputDown();
                    if (_captureBestWeight >= 0 &&
                        (allReleased || Time.unscaledTime >= _captureWindowEnd || Time.unscaledTime - _captureLastBestAt > 0.15f))
                    {
                        FinishCapture(OWPKeybindManager.ChordToString(_captureBestChord));
                        return;
                    }
                }
            }
            else if (kb != null && kb.escapeKey.wasPressedThisFrame)
            {
                HideUI();
                return;
            }

            if (UnityEngine.Cursor.lockState != CursorLockMode.None)
                UnityEngine.Cursor.lockState = CursorLockMode.None;
            if (!UnityEngine.Cursor.visible)
                UnityEngine.Cursor.visible = true;
        }

        // ── UI construction ────────────────────────────────────────────
        private void CreateUI()
        {
            try
            {
                var uiMgr = FindFirstObjectByType<UIManager>(FindObjectsInactive.Include);
                _doc = uiMgr != null ? uiMgr.UIDocument : FindFirstObjectByType<UITK.UIDocument>(FindObjectsInactive.Include);
                var root = _doc != null ? _doc.rootVisualElement : null;
                if (root == null) return;

                _backdrop = new UITK.VisualElement { name = "OWP_Backdrop" };
                _backdrop.style.position = Position.Absolute;
                _backdrop.style.left = 0; _backdrop.style.top = 0;
                _backdrop.style.right = 0; _backdrop.style.bottom = 0;
                _backdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
                _backdrop.style.display = UITK.DisplayStyle.None;
                _backdrop.pickingMode = UITK.PickingMode.Position;
                _backdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideUI());

                _panel = new UITK.VisualElement { name = "OWP_Panel" };
                _panel.style.position = UITK.Position.Absolute;
                _panel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
                _panel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
                _panel.style.translate = new UITK.Translate(
                    new UITK.Length(-50, UITK.LengthUnit.Percent),
                    new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
                int targetW = Mathf.Clamp(Mathf.RoundToInt(Screen.width * 0.58f), 720, 1040);
                _panel.style.width  = targetW;
                _panel.style.height    = new UITK.Length(84, UITK.LengthUnit.Percent);
                _panel.style.minHeight = new UITK.Length(60, UITK.LengthUnit.Percent);
                _panel.style.maxHeight = new UITK.Length(78, UITK.LengthUnit.Percent);
                _panel.style.overflow = UITK.Overflow.Hidden;
                _panel.style.flexDirection = UITK.FlexDirection.Column;
                _panel.style.backgroundColor = new UITK.StyleColor(PanelBg);
                _panel.style.paddingLeft = 18; _panel.style.paddingRight = 18;
                _panel.style.paddingTop  = 16; _panel.style.paddingBottom = 14;
                _panel.style.borderTopLeftRadius = 12; _panel.style.borderTopRightRadius = 12;
                _panel.style.borderBottomLeftRadius = 12; _panel.style.borderBottomRightRadius = 12;
                SetBorderColor(_panel, PanelBorder);
                SetBorderWidth(_panel, 1f);
                _panel.style.display = UITK.DisplayStyle.None;
                _panel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

                // Title row — two-tone for visual hierarchy: primary text in
                // white, accent word in the accent color, plus a thin accent
                // bar underneath the whole title block.
                var titleRow = new UITK.VisualElement();
                titleRow.style.flexDirection = UITK.FlexDirection.Row;
                titleRow.style.alignItems = UITK.Align.Center;
                titleRow.style.marginBottom = 4;

                var titlePrimary = new UITK.Label("OPEN WORLD");
                titlePrimary.style.fontSize = 42;
                titlePrimary.style.color = TextPrimary;
                titlePrimary.style.unityFontStyleAndWeight = FontStyle.Bold;
                titlePrimary.style.letterSpacing = 2;
                ForceUIFont(titlePrimary);
                titleRow.Add(titlePrimary);

                var titleAccent = new UITK.Label(" PRACTICE");
                titleAccent.style.fontSize = 42;
                titleAccent.style.color = Accent;
                titleAccent.style.unityFontStyleAndWeight = FontStyle.Bold;
                titleAccent.style.letterSpacing = 2;
                ForceUIFont(titleAccent);
                titleRow.Add(titleAccent);

                _panel.Add(titleRow);

                var subtitleRow = new UITK.Label("Mod Menu  ·  F1 to toggle  ·  Esc to close");
                subtitleRow.style.fontSize = 12;
                subtitleRow.style.color = TextDim;
                subtitleRow.style.marginBottom = 12;
                subtitleRow.style.letterSpacing = 1;
                ForceUIFont(subtitleRow);
                _panel.Add(subtitleRow);

                // Thin accent line under the title for visual separation.
                var titleAccentBar = new UITK.VisualElement();
                titleAccentBar.style.height = 2;
                titleAccentBar.style.backgroundColor = new UITK.StyleColor(AccentDim);
                titleAccentBar.style.marginBottom = 14;
                titleAccentBar.style.borderTopLeftRadius = 1; titleAccentBar.style.borderTopRightRadius = 1;
                _panel.Add(titleAccentBar);

                var tabBar = new UITK.VisualElement();
                tabBar.style.flexDirection = UITK.FlexDirection.Row;
                tabBar.style.marginBottom = 8;
                _panel.Add(tabBar);
                ForceUIFont(_panel);

                _tabCommands = MakeTab("COMMANDS", () => ShowTab(UiTab.Commands));
                _tabSettings = MakeTab("SETTINGS", () => ShowTab(UiTab.Settings));
                _tabHelp     = MakeTab("HELP",     () => ShowTab(UiTab.Help));
                tabBar.Add(_tabCommands);
                tabBar.Add(_tabSettings);
                tabBar.Add(_tabHelp);
                AddTabHover(_tabCommands, () => _activeTab == UiTab.Commands);
                AddTabHover(_tabSettings, () => _activeTab == UiTab.Settings);
                AddTabHover(_tabHelp,     () => _activeTab == UiTab.Help);

                var scroll = new UITK.ScrollView
                {
                    verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                    horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
                };
                scroll.style.flexGrow = 1;
                _panel.Add(scroll);

                _commandsSectionVE = new UITK.VisualElement();
                _settingsSectionVE = new UITK.VisualElement();
                _helpSectionVE     = new UITK.VisualElement();
                scroll.Add(_commandsSectionVE);
                scroll.Add(_settingsSectionVE);
                scroll.Add(_helpSectionVE);

                BuildCommandsSection();
                BuildSettingsSection();
                BuildHelpSection();

                var footer = new UITK.VisualElement();
                footer.style.flexDirection = UITK.FlexDirection.Row;
                footer.style.justifyContent = UITK.Justify.FlexEnd;
                footer.style.marginTop = 8;

                var reset = MakeFooterButton("RESET TO DEFAULT", () =>
                {
                    ResetDefaults();
                    LoadRowsFromConfig();
                });

                var close = MakeFooterButton("CLOSE", () =>
                {
                    if (TryApplyFromPanel())
                        OWPKeybindManager.SaveConfig();
                    HideUI();
                });
                close.style.marginLeft = 8;

                footer.Add(reset);
                footer.Add(close);
                _panel.Add(footer);

                ShowTab(UiTab.Commands);

                root.Add(_backdrop);
                root.Add(_panel);

                // Capture overlay (full-screen key rebind prompt)
                _captureOverlay = new UITK.VisualElement { name = "OWP_CaptureOverlay" };
                _captureOverlay.style.position = UITK.Position.Absolute;
                _captureOverlay.style.left = 0; _captureOverlay.style.right = 0;
                _captureOverlay.style.top  = 0; _captureOverlay.style.bottom = 0;
                _captureOverlay.style.backgroundColor = new UITK.StyleColor(new Color(0.06f, 0.07f, 0.1f, 0.97f));
                _captureOverlay.style.display = UITK.DisplayStyle.None;
                _captureOverlay.pickingMode = UITK.PickingMode.Position;
                _captureOverlay.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());
                ForceUIFont(_captureOverlay);

                var captureCenter = new UITK.VisualElement();
                captureCenter.style.position = UITK.Position.Absolute;
                captureCenter.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
                captureCenter.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
                captureCenter.style.translate = new UITK.Translate(
                    new UITK.Length(-50, UITK.LengthUnit.Percent),
                    new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
                captureCenter.style.alignItems = UITK.Align.Center;
                captureCenter.style.justifyContent = UITK.Justify.Center;
                captureCenter.style.flexDirection = UITK.FlexDirection.Column;
                captureCenter.style.paddingLeft = 60; captureCenter.style.paddingRight = 60;
                captureCenter.style.paddingTop = 40; captureCenter.style.paddingBottom = 40;
                captureCenter.style.backgroundColor = new UITK.StyleColor(new Color32(20, 20, 26, 230));
                captureCenter.style.borderTopLeftRadius = 16; captureCenter.style.borderTopRightRadius = 16;
                captureCenter.style.borderBottomLeftRadius = 16; captureCenter.style.borderBottomRightRadius = 16;
                SetBorderWidth(captureCenter, 2f);
                SetBorderColor(captureCenter, AccentDim);

                var captureKicker = new UITK.Label("REBIND");
                captureKicker.style.fontSize = 14;
                captureKicker.style.color = Accent;
                captureKicker.style.unityFontStyleAndWeight = FontStyle.Bold;
                captureKicker.style.letterSpacing = 6;
                captureKicker.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                captureKicker.style.marginBottom = 8;
                ForceUIFont(captureKicker);
                captureCenter.Add(captureKicker);

                var captureTitle = new UITK.Label("PRESS A KEY");
                captureTitle.style.fontSize = 56;
                captureTitle.style.color = TextPrimary;
                captureTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
                captureTitle.style.letterSpacing = 4;
                captureTitle.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                captureTitle.style.marginBottom = 18;
                ForceUIFont(captureTitle);
                captureCenter.Add(captureTitle);

                _captureLabel = new UITK.Label("Press a key or combination of keys to rebind.");
                _captureLabel.style.fontSize = 16;
                _captureLabel.style.color = TextMuted;
                _captureLabel.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                _captureLabel.style.whiteSpace = UITK.WhiteSpace.Normal;
                _captureLabel.style.maxWidth = 520;
                ForceUIFont(_captureLabel);
                captureCenter.Add(_captureLabel);

                var captureHint = new UITK.Label("ESC to cancel");
                captureHint.style.fontSize = 11;
                captureHint.style.color = TextDim;
                captureHint.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                captureHint.style.letterSpacing = 2;
                captureHint.style.marginTop = 22;
                ForceUIFont(captureHint);
                captureCenter.Add(captureHint);

                _captureOverlay.Add(captureCenter);
                root.Add(_captureOverlay);
            }
            catch (Exception e)
            {
                Debug.LogError("[OWP] CreateUI failed: " + e);
            }
        }

        private UITK.Button MakeTab(string text, Action onClick)
        {
            var b = new UITK.Button(onClick) { text = text.ToUpperInvariant() };
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.height = 44;
            b.style.flexGrow = 1;
            b.style.paddingLeft = 14; b.style.paddingRight = 14;
            b.style.marginRight = 6; b.style.marginBottom = 14;
            b.style.fontSize = 17;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.letterSpacing = 2;
            b.style.borderTopLeftRadius = 8; b.style.borderTopRightRadius = 8;
            b.style.borderBottomLeftRadius = 0; b.style.borderBottomRightRadius = 0;
            b.style.borderTopWidth = 0; b.style.borderLeftWidth = 0; b.style.borderRightWidth = 0;
            b.style.borderBottomWidth = 0;
            b.style.borderBottomColor = new UITK.StyleColor(Accent);
            b.style.backgroundColor = new UITK.StyleColor(TabInactiveBg);
            b.style.color = TextMuted;
            ForceUIFont(b);
            return b;
        }

        private UITK.Button MakeFooterButton(string text, Action onClick)
        {
            var b = new UITK.Button(onClick) { text = text.ToUpperInvariant() };
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.height = 42;
            b.style.fontSize = 13;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.letterSpacing = 2;
            b.style.paddingLeft = 18; b.style.paddingRight = 18;
            b.style.borderTopLeftRadius = BTN_RADIUS; b.style.borderTopRightRadius = BTN_RADIUS;
            b.style.borderBottomLeftRadius = BTN_RADIUS; b.style.borderBottomRightRadius = BTN_RADIUS;
            SetBorderWidth(b, 0f);
            b.style.backgroundColor = new UITK.StyleColor(FooterBtnBg);
            b.style.color = TextPrimary;
            ForceUIFont(b);
            AddButtonFlash(b);
            return b;
        }

        // ── COMMANDS tab (rebindable) ──────────────────────────────────
        private void BuildCommandsSection()
        {
            _commandsSectionVE.Clear();
            _commandsSectionVE.Add(MakeSectionHeader("KEY BINDINGS",
                "Click BIND on a row, then press a key combo.  Click × on a chip to clear that binding."));

            _commandsScroll = new UITK.ScrollView
            {
                verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
            };
            _commandsScroll.style.flexGrow = 1;
            _commandsSectionVE.Add(_commandsScroll);
        }

        // ── SETTINGS tab ───────────────────────────────────────────────
        private void BuildSettingsSection()
        {
            _settingsSectionVE.Clear();
            _settingsSectionVE.Add(MakeSectionHeader("PREFERENCES",
                "Tweak how the bound actions behave."));

            // Read latest persisted value from config so the toggle reflects
            // saved state when the panel re-opens.
            OWPKeybindManager.LoadConfig();
            _spawnModeOverStickUI = OWPKeybindManager.Config.SpawnPuckOverStick;

            _settingsSectionVE.Add(BuildToggleRow(
                "SPAWN PUCK OVER STICK",
                "When on, SPAWN PUCK drops the puck right over your stick "
              + "carrying your velocity — MaxPractice-style.  When off, the "
              + "puck spawns 2 m in front of you on the ice.",
                () => _spawnModeOverStickUI,
                v =>
                {
                    _spawnModeOverStickUI = v;
                    OWPKeybindManager.Config.SpawnPuckOverStick = v;
                    OWPKeybindManager.SaveConfig();
                }));
        }

        // Reusable bool toggle row — label + description on the left, a
        // tap-to-flip indicator on the right that re-styles based on state.
        private UITK.VisualElement BuildToggleRow(string label, string description,
            System.Func<bool> getter, System.Action<bool> setter)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 8;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 10;
            row.style.paddingTop  = 10; row.style.paddingBottom = 10;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 12;

            var title = new UITK.Label(label);
            title.style.fontSize = 14;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 1;
            ForceUIFont(title);
            textCol.Add(title);

            var desc = new UITK.Label(description);
            desc.style.fontSize = 11;
            desc.style.color = TextMuted;
            desc.style.marginTop = 2;
            desc.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(desc);
            textCol.Add(desc);

            row.Add(textCol);

            // Toggle pill — flips colour on click.  Wrapping in a Button gives
            // us the click event + automatic focus handling without writing a
            // PointerUp callback manually.
            var pill = new UITK.Button();
            pill.style.height = 32; pill.style.minWidth = 72; pill.style.maxWidth = 72;
            pill.style.paddingLeft = 0; pill.style.paddingRight = 0;
            pill.style.paddingTop = 0; pill.style.paddingBottom = 0;
            pill.style.marginLeft = 8;
            pill.style.borderTopLeftRadius = 16; pill.style.borderTopRightRadius = 16;
            pill.style.borderBottomLeftRadius = 16; pill.style.borderBottomRightRadius = 16;
            SetBorderWidth(pill, 1f);
            pill.style.unityFontStyleAndWeight = FontStyle.Bold;
            pill.style.fontSize = 12;
            pill.style.letterSpacing = 2;
            pill.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            pill.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(pill);
            row.Add(pill);

            void Refresh()
            {
                bool v = getter();
                pill.text = v ? "ON" : "OFF";
                pill.style.backgroundColor = new UITK.StyleColor(v ? AccentDim : ButtonBg);
                pill.style.color = v ? TextPrimary : TextMuted;
                SetBorderColor(pill, v ? Accent : PanelBorder);
            }
            Refresh();

            pill.clicked += () =>
            {
                setter(!getter());
                Refresh();
            };

            return row;
        }

        // Section header used by both tabs.
        private UITK.VisualElement MakeSectionHeader(string label, string subtitle = null)
        {
            var wrap = new UITK.VisualElement();
            wrap.style.flexDirection = UITK.FlexDirection.Column;
            wrap.style.marginBottom = 12;

            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 4;

            var bar = new UITK.VisualElement();
            bar.style.width = 4;
            bar.style.height = 18;
            bar.style.backgroundColor = new UITK.StyleColor(Accent);
            bar.style.marginRight = 10;
            bar.style.borderTopLeftRadius = 2; bar.style.borderBottomLeftRadius = 2;
            bar.style.borderTopRightRadius = 2; bar.style.borderBottomRightRadius = 2;
            row.Add(bar);

            var head = new UITK.Label(label.ToUpperInvariant());
            head.style.color = TextPrimary;
            head.style.fontSize = 16;
            head.style.unityFontStyleAndWeight = FontStyle.Bold;
            head.style.letterSpacing = 3;
            ForceUIFont(head);
            row.Add(head);

            wrap.Add(row);

            if (!string.IsNullOrEmpty(subtitle))
            {
                var sub = new UITK.Label(subtitle);
                sub.style.color = TextMuted;
                sub.style.fontSize = 12;
                sub.style.marginLeft = 14;
                ForceUIFont(sub);
                wrap.Add(sub);
            }

            return wrap;
        }

        private void LoadRowsFromConfig()
        {
            _cmdRows.Clear();
            _commandsScroll?.Clear();

            OWPKeybindManager.LoadConfig();

            // Group existing config entries by command so each fixed row gets
            // its chord list pre-populated.
            var existing = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in OWPKeybindManager.Config.commandBinds)
            {
                if (!OWPKeybindManager.ParseCommandEntry(raw, out var cmd, out var chord)) continue;
                if (string.IsNullOrWhiteSpace(chord)) continue;
                string key = cmd.StartsWith("/") ? cmd : "/" + cmd.TrimStart('/');
                if (!existing.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    existing[key] = list;
                }
                list.Add(chord);
            }

            // One fixed row per known command, in the order ALL_COMMAND_LABELS declares.
            foreach (var label in ALL_COMMAND_LABELS)
            {
                if (!LABEL_TO_COMMAND.TryGetValue(label, out var cmd)) continue;
                existing.TryGetValue(cmd, out var chords);
                AddCommandRow(cmd, label, chords ?? new List<string>());
            }
        }

        private void AddCommandRow(string command, string displayLabel, List<string> chordSpecs)
        {
            var model = new CmdRow { Command = command, Chords = new List<string>(chordSpecs) };

            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.height = 44;
            row.style.marginBottom = 5;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;
            SetBorderWidth(row, 1f);
            SetBorderColor(row, PanelBorder);

            // Command name on the left — fixed width so chips line up across rows.
            var labelEl = new UITK.Label(displayLabel);
            labelEl.style.color = TextPrimary;
            labelEl.style.fontSize = 13;
            labelEl.style.unityFontStyleAndWeight = FontStyle.Bold;
            labelEl.style.letterSpacing = 2;
            labelEl.style.minWidth = 200; labelEl.style.maxWidth = 200;
            labelEl.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleLeft);
            labelEl.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(labelEl);
            row.Add(labelEl);

            // Chip area takes the flexible middle.  Empty = blank space, which
            // is the visual "no binding" state.
            var chipsRoot = new UITK.VisualElement();
            chipsRoot.style.flexDirection = UITK.FlexDirection.Row;
            chipsRoot.style.justifyContent = UITK.Justify.FlexStart;
            chipsRoot.style.alignItems = UITK.Align.Center;
            chipsRoot.style.flexGrow = 1; chipsRoot.style.flexShrink = 1;
            chipsRoot.style.minWidth = 0;
            chipsRoot.style.marginLeft = 4; chipsRoot.style.marginRight = 8;
            row.Add(chipsRoot);
            model.Chips = chipsRoot;

            // BIND button on the right — captures a chord and APPENDS it to
            // this row's binding list (so a single command can be bound to
            // multiple keys).
            var bind = new UITK.Button();
            bind.clicked += () =>
            {
                StartCapture(bind, spec =>
                {
                    if (string.IsNullOrWhiteSpace(spec)) return;
                    if (!model.Chords.Contains(spec)) model.Chords.Add(spec);
                    RefreshChips(model);
                });
            };
            StyleRowButton(bind, BTN_W, "BIND");
            bind.style.marginLeft = 0;
            bind.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            row.Add(bind);

            model.Row = row;
            _cmdRows.Add(model);
            _commandsScroll.Add(row);

            RefreshChips(model);
        }

        private void RefreshChips(CmdRow model)
        {
            model.Chips.Clear();
            if (model.Chords == null || model.Chords.Count == 0) return;

            foreach (var chord in model.Chords.ToArray())
            {
                var localChord = chord;
                model.Chips.Add(MakeChip(localChord, () =>
                {
                    model.Chords.Remove(localChord);
                    RefreshChips(model);
                }));
            }
        }

        private UITK.VisualElement MakeChip(string text, Action onRemove)
        {
            var chip = new UITK.VisualElement();
            chip.style.flexDirection = UITK.FlexDirection.Row;
            chip.style.alignItems = UITK.Align.Center;
            chip.style.backgroundColor = new UITK.StyleColor(ChipBg);
            chip.style.paddingLeft = 10; chip.style.paddingRight = 6;
            chip.style.paddingTop  = 4; chip.style.paddingBottom = 4;
            chip.style.marginRight = 4;
            chip.style.borderTopLeftRadius = 6; chip.style.borderTopRightRadius = 6;
            chip.style.borderBottomLeftRadius = 6; chip.style.borderBottomRightRadius = 6;
            SetBorderWidth(chip, 1f);
            SetBorderColor(chip, AccentDim);

            var label = new UITK.Label(text);
            label.style.fontSize = 13;
            label.style.color = TextPrimary;
            label.style.unityFontStyleAndWeight = FontStyle.Bold;
            label.style.letterSpacing = 1;
            ForceUIFont(label);
            chip.Add(label);

            var xBtn = new UITK.Button(() => onRemove?.Invoke()) { text = "×" };
            xBtn.style.width = 22; xBtn.style.height = 22;
            xBtn.style.marginLeft = 6;
            xBtn.style.backgroundColor = new UITK.StyleColor(ChipXBg);
            xBtn.style.fontSize = 16;
            xBtn.style.unityFontStyleAndWeight = FontStyle.Bold;
            xBtn.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            xBtn.style.paddingLeft = 0; xBtn.style.paddingRight = 0;
            xBtn.style.paddingTop  = 0; xBtn.style.paddingBottom = 0;
            xBtn.style.borderTopLeftRadius = 4; xBtn.style.borderTopRightRadius = 4;
            xBtn.style.borderBottomLeftRadius = 4; xBtn.style.borderBottomRightRadius = 4;
            SetBorderWidth(xBtn, 0f);
            xBtn.style.color = TextPrimary;
            ForceUIFont(xBtn);
            AddChipButtonFlash(xBtn);
            chip.Add(xBtn);

            return chip;
        }

        // ── HELP tab ───────────────────────────────────────────────────
        private void BuildHelpSection()
        {
            _helpSectionVE.Clear();
            _helpSectionVE.Add(MakeSectionHeader("CHAT COMMANDS",
                "Type these directly in chat, or bind them on the Commands tab."));

            // Group commands so the help reads as a logical reference.
            AddHelpGroup("PUCK CONTROLS");
            AddHelpRow("/owp_spawn",     "Spawn a puck in front of you.");
            AddHelpRow("/owp_fpfwd",     "Ground pass — forward.");
            AddHelpRow("/owp_fpback",    "Ground pass — backward.");
            AddHelpRow("/owp_apfwd",     "High pass — forward.");
            AddHelpRow("/owp_apback",    "High pass — backward.");
            AddHelpRow("/owp_lift",      "Lift the puck.");
            AddHelpRow("/owp_rhit",      "Random hit.");

            AddHelpGroup("MOVEMENT");
            AddHelpRow("/owp_setspawn",  "Save current spot as your spawn point.");
            AddHelpRow("/owp_tpspawn",   "Teleport back to your saved spawn point.");
            AddHelpRow("/spawnpoint",    "Teleport back to original spawn (keeps sun + lights).");
            AddHelpRow("/rinkreturn",    "Admin/host: return to rink, tear down open-world visuals.");
            AddHelpRow("/worldreturn",   "Admin/host: re-apply open-world visuals after /rinkreturn.");

            AddHelpGroup("PRACTICE PROPS");
            AddHelpRow("/p1",            "Spawn obstacle course preset.");
            AddHelpRow("/gr",            "Spawn grid reference.");
            AddHelpRow("/spawnzigzag /szz", "Spawn zigzag drill (warmup only).");
            AddHelpRow("/target /targeteasy /targethard", "Spawn shooting targets.");
            AddHelpRow("/randomgates /rg", "Spawn 100 random gates.");
            AddHelpRow("/clearobjects /co", "Clear spawned practice props.");

            AddHelpGroup("MISC");
            AddHelpRow("/modhelp",       "Print this help text into chat.");
        }

        private void AddHelpGroup(string title)
        {
            var lbl = new UITK.Label(title);
            lbl.style.fontSize = 11;
            lbl.style.color = Accent;
            lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
            lbl.style.letterSpacing = 3;
            lbl.style.marginTop = 14;
            lbl.style.marginBottom = 6;
            ForceUIFont(lbl);
            _helpSectionVE.Add(lbl);
        }

        private void AddHelpRow(string command, string description)
        {
            // Outer row: row-direction so the accent left-bar sits flush
            // with the content card on the right.
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Stretch;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;
            row.style.overflow = UITK.Overflow.Hidden;

            var bar = new UITK.VisualElement();
            bar.style.width = 3;
            bar.style.backgroundColor = new UITK.StyleColor(AccentDim);
            row.Add(bar);

            var content = new UITK.VisualElement();
            content.style.flexDirection = UITK.FlexDirection.Column;
            content.style.flexGrow = 1;
            content.style.paddingLeft = 12; content.style.paddingRight = 12;
            content.style.paddingTop  = 8;  content.style.paddingBottom = 8;

            var cmd = new UITK.Label(command);
            cmd.style.fontSize = 14;
            cmd.style.color = Accent;
            cmd.style.unityFontStyleAndWeight = FontStyle.Bold;
            cmd.style.letterSpacing = 1;
            ForceUIFont(cmd);
            content.Add(cmd);

            var desc = new UITK.Label(description);
            desc.style.fontSize = 12;
            desc.style.color = TextMuted;
            desc.style.marginTop = 2;
            ForceUIFont(desc);
            content.Add(desc);

            row.Add(content);
            _helpSectionVE.Add(row);
        }

        // ── Apply / reset ──────────────────────────────────────────────
        private bool TryApplyFromPanel()
        {
            try
            {
                var outBinds = new List<string>();
                foreach (var row in _cmdRows)
                {
                    if (string.IsNullOrWhiteSpace(row.Command)) continue;
                    if (row.Chords == null) continue;
                    foreach (var chord in row.Chords)
                    {
                        var trimmed = chord?.Trim();
                        if (string.IsNullOrWhiteSpace(trimmed)) continue;
                        outBinds.Add(row.Command + ":" + trimmed);
                    }
                }

                OWPKeybindManager.Config.commandBinds = outBinds;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[OWP] Failed applying UI changes: " + e.Message);
                return false;
            }
        }

        private void ResetDefaults()
        {
            if (_isCapturing) CancelCapture();
            OWPKeybindManager.Config.commandBinds = OWPKeybindManager.DefaultBinds();
            OWPKeybindManager.SaveConfig();
        }

        // ── Capture state machine ─────────────────────────────────────
        private void StartCapture(UITK.Button button, Action<string> onCommit)
        {
            _isCapturing = true;
            _captureButton = button;
            _captureCommit = onCommit;
            _captureStarted = false;
            _captureWindowEnd = 0f;
            _captureLastBestAt = 0f;
            _captureBestWeight = -1;
            _captureBestChord = default;

            if (_captureButton != null)
            {
                _captureButton.text = "...";
                _captureButton.style.backgroundColor = new UITK.StyleColor(Capture);
                _captureButton.style.color = new UITK.StyleColor(new Color32(20, 20, 25, 255));
            }

            if (_captureLabel != null)
                _captureLabel.text = "Press a key or combination of modifier + key to rebind.";
            if (_captureOverlay != null)
            {
                _captureOverlay.style.display = UITK.DisplayStyle.Flex;
                _captureOverlay.BringToFront();
            }
        }

        private void FinishCapture(string spec)
        {
            _isCapturing = false;
            if (_captureOverlay != null) _captureOverlay.style.display = UITK.DisplayStyle.None;
            _captureCommit?.Invoke(spec);

            if (_captureButton != null)
            {
                _captureButton.text = "BIND";
                _captureButton.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            }
            _captureButton = null;
            _captureCommit = null;
        }

        private void CancelCapture()
        {
            if (!_isCapturing) return;
            _isCapturing = false;
            if (_captureOverlay != null) _captureOverlay.style.display = UITK.DisplayStyle.None;

            if (_captureButton != null)
            {
                _captureButton.text = "BIND";
                _captureButton.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            }
            _captureButton = null;
            _captureCommit = null;
        }

        private int ChordWeight(OWPKeybindManager.KeyChord chord)
        {
            int w = chord.Keys != null ? chord.Keys.Length : 0;
            if (chord.Ctrl)  w++;
            if (chord.Shift) w++;
            if (chord.Alt)   w++;
            return w;
        }

        private OWPKeybindManager.KeyChord SnapshotCurrentChord()
        {
            var keys = new List<KeyCode>();
            bool ctrl  = (Keyboard.current?.leftCtrlKey?.isPressed  ?? false) || (Keyboard.current?.rightCtrlKey?.isPressed  ?? false);
            bool shift = (Keyboard.current?.leftShiftKey?.isPressed ?? false) || (Keyboard.current?.rightShiftKey?.isPressed ?? false);
            bool alt   = (Keyboard.current?.leftAltKey?.isPressed   ?? false) || (Keyboard.current?.rightAltKey?.isPressed   ?? false);

            foreach (KeyCode k in Enum.GetValues(typeof(KeyCode)))
            {
                if (!OWPKeybindManager.IsAllowedKey(k)) continue;
                if (OWPKeybindManager.IsModifierKey(k)) continue;
                if (IsKeyPressed(k)) keys.Add(k);
            }

            keys.Sort((a, b) => a.CompareTo(b));
            return new OWPKeybindManager.KeyChord
            {
                Keys = keys.ToArray(),
                Ctrl = ctrl, Shift = shift, Alt = alt,
            };
        }

        private static bool AnyInputPressedThisFrame()
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            return (kb != null && kb.anyKey.wasPressedThisFrame) ||
                   (mouse?.leftButton.wasPressedThisFrame   ?? false) ||
                   (mouse?.rightButton.wasPressedThisFrame  ?? false) ||
                   (mouse?.middleButton.wasPressedThisFrame ?? false) ||
                   (mouse?.forwardButton?.wasPressedThisFrame ?? false) ||
                   (mouse?.backButton?.wasPressedThisFrame    ?? false);
        }

        private static bool HasAnyInputDown()
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            return (kb != null && kb.anyKey.isPressed) ||
                   (mouse != null &&
                    (mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed ||
                     (mouse.forwardButton?.isPressed ?? false) || (mouse.backButton?.isPressed ?? false)));
        }

        private void ProcessKeybindInputs()
        {
            var kb = Keyboard.current;
            if (kb == null && Mouse.current == null) return;
            if (IsChatOpen()) return;

            var bindings = OWPKeybindManager.GetBindings();
            foreach (var kvp in bindings)
            {
                var chord = kvp.Key;
                if (chord.Ctrl  != kb.ctrlKey.isPressed)  continue;
                if (chord.Shift != kb.shiftKey.isPressed) continue;
                if (chord.Alt   != kb.altKey.isPressed)   continue;

                bool hasKeys = chord.Keys != null && chord.Keys.Length > 0;
                bool allPressed = true;
                bool anyPressedThisFrame = false;

                if (hasKeys)
                {
                    for (int i = 0; i < chord.Keys.Length; i++)
                    {
                        var key = chord.Keys[i];
                        if (!IsKeyPressed(key)) { allPressed = false; break; }
                        if (WasKeyPressedThisFrame(key)) anyPressedThisFrame = true;
                    }
                    if (!allPressed || !anyPressedThisFrame) continue;
                }
                else
                {
                    bool modPressed =
                        (chord.Ctrl  && (kb.leftCtrlKey.wasPressedThisFrame  || kb.rightCtrlKey.wasPressedThisFrame)) ||
                        (chord.Shift && (kb.leftShiftKey.wasPressedThisFrame || kb.rightShiftKey.wasPressedThisFrame)) ||
                        (chord.Alt   && (kb.leftAltKey.wasPressedThisFrame   || kb.rightAltKey.wasPressedThisFrame));
                    if (!modPressed) continue;
                }

                TrySendChat(DecorateCommand(kvp.Value));
            }
        }

        /// <summary>
        /// Per-config decoration for /owp_* commands sent over the wire.
        /// Currently only /owp_spawn carries an optional " stick" arg that
        /// flips the server-side spawn behaviour to MaxPractice-style.
        /// </summary>
        private static string DecorateCommand(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            if (string.Equals(raw, "/owp_spawn", StringComparison.OrdinalIgnoreCase)
                && OWPKeybindManager.Config != null
                && OWPKeybindManager.Config.SpawnPuckOverStick)
            {
                return "/owp_spawn stick";
            }
            return raw;
        }

        private static bool IsKeyPressed(KeyCode kc)
        {
            var mouse = Mouse.current;
            switch (kc)
            {
                case KeyCode.Mouse0: return mouse?.leftButton.isPressed   ?? false;
                case KeyCode.Mouse1: return mouse?.rightButton.isPressed  ?? false;
                case KeyCode.Mouse2: return mouse?.middleButton.isPressed ?? false;
                case KeyCode.Mouse3: return mouse?.forwardButton?.isPressed ?? false;
                case KeyCode.Mouse4: return mouse?.backButton?.isPressed    ?? false;
            }
            var kb = Keyboard.current;
            if (kb == null) return false;
            var key = KeyCodeToKey(kc);
            return key != Key.None && kb[key].isPressed;
        }

        private static bool WasKeyPressedThisFrame(KeyCode kc)
        {
            var mouse = Mouse.current;
            switch (kc)
            {
                case KeyCode.Mouse0: return mouse?.leftButton.wasPressedThisFrame   ?? false;
                case KeyCode.Mouse1: return mouse?.rightButton.wasPressedThisFrame  ?? false;
                case KeyCode.Mouse2: return mouse?.middleButton.wasPressedThisFrame ?? false;
                case KeyCode.Mouse3: return mouse?.forwardButton?.wasPressedThisFrame ?? false;
                case KeyCode.Mouse4: return mouse?.backButton?.wasPressedThisFrame    ?? false;
            }
            var kb = Keyboard.current;
            if (kb == null) return false;
            var key = KeyCodeToKey(kc);
            return key != Key.None && kb[key].wasPressedThisFrame;
        }

        private static Key KeyCodeToKey(KeyCode kc)
        {
            if (kc >= KeyCode.A && kc <= KeyCode.Z)             return (Key)((int)Key.A       + (kc - KeyCode.A));
            if (kc >= KeyCode.Alpha0 && kc <= KeyCode.Alpha9)   return (Key)((int)Key.Digit0  + (kc - KeyCode.Alpha0));
            if (kc >= KeyCode.Keypad0 && kc <= KeyCode.Keypad9) return (Key)((int)Key.Numpad0 + (kc - KeyCode.Keypad0));
            if (kc >= KeyCode.F1 && kc <= KeyCode.F12)          return (Key)((int)Key.F1      + (kc - KeyCode.F1));
            switch (kc)
            {
                case KeyCode.Space: return Key.Space;
                case KeyCode.Tab: return Key.Tab;
                case KeyCode.Escape: return Key.Escape;
                case KeyCode.Backspace: return Key.Backspace;
                case KeyCode.Return: return Key.Enter;
                case KeyCode.CapsLock: return Key.CapsLock;
                case KeyCode.LeftControl: return Key.LeftCtrl;
                case KeyCode.RightControl: return Key.RightCtrl;
                case KeyCode.LeftShift: return Key.LeftShift;
                case KeyCode.RightShift: return Key.RightShift;
                case KeyCode.LeftAlt: return Key.LeftAlt;
                case KeyCode.RightAlt: return Key.RightAlt;
                case KeyCode.UpArrow: return Key.UpArrow;
                case KeyCode.DownArrow: return Key.DownArrow;
                case KeyCode.LeftArrow: return Key.LeftArrow;
                case KeyCode.RightArrow: return Key.RightArrow;
                case KeyCode.LeftBracket: return Key.LeftBracket;
                case KeyCode.RightBracket: return Key.RightBracket;
                case KeyCode.Semicolon: return Key.Semicolon;
                case KeyCode.Quote: return Key.Quote;
                case KeyCode.Comma: return Key.Comma;
                case KeyCode.Period: return Key.Period;
                case KeyCode.Slash: return Key.Slash;
                case KeyCode.Backslash: return Key.Backslash;
                case KeyCode.BackQuote: return Key.Backquote;
                case KeyCode.Minus: return Key.Minus;
                case KeyCode.Equals: return Key.Equals;
                default: return Key.None;
            }
        }

        // ── Tab visuals + hover ────────────────────────────────────────
        private void ShowTab(UiTab t)
        {
            _activeTab = t;
            _commandsSectionVE.style.display = (t == UiTab.Commands) ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _settingsSectionVE.style.display = (t == UiTab.Settings) ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _helpSectionVE.style.display     = (t == UiTab.Help)     ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            SetTabVisual(_tabCommands, _activeTab == UiTab.Commands);
            SetTabVisual(_tabSettings, _activeTab == UiTab.Settings);
            SetTabVisual(_tabHelp,     _activeTab == UiTab.Help);
        }

        private static void SetTabVisual(UITK.Button b, bool active)
        {
            if (b == null) return;
            b.style.backgroundColor = new UITK.StyleColor(active ? TabActiveBg : TabInactiveBg);
            b.style.color = active ? TextPrimary : TextMuted;
            b.style.borderBottomWidth = active ? 3 : 0;
            b.style.borderBottomColor = new UITK.StyleColor(Accent);
        }

        private static void AddTabHover(UITK.Button b, Func<bool> isActive)
        {
            b.focusable = false;
            void Apply() => SetTabVisual(b, isActive());
            Apply();
            b.RegisterCallback<PointerEnterEvent>(_ =>
            {
                if (!isActive())
                {
                    // Subtle hover — lift bg + brighten text, no full invert.
                    b.style.backgroundColor = new UITK.StyleColor(RowBgHover);
                    b.style.color = TextPrimary;
                }
            });
            b.RegisterCallback<PointerLeaveEvent>(_ => Apply());
            b.RegisterCallback<AttachToPanelEvent>(_ => Apply());
            b.RegisterCallback<GeometryChangedEvent>(_ => Apply());
        }

        private void StyleDropdown(UITK.DropdownField dd)
        {
            dd.style.height = BTN_H;
            dd.style.marginRight = GAP;
            dd.style.flexGrow = 0; dd.style.flexShrink = 1; dd.style.flexBasis = 0;
            dd.style.minWidth = 220;
            // Pad right enough to leave room for the chevron we add below
            // without it overlapping the centered label text.
            dd.style.paddingLeft = 12; dd.style.paddingRight = 28;
            dd.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
            dd.style.color = TextPrimary;
            dd.style.borderTopLeftRadius = BTN_RADIUS; dd.style.borderTopRightRadius = BTN_RADIUS;
            dd.style.borderBottomLeftRadius = BTN_RADIUS; dd.style.borderBottomRightRadius = BTN_RADIUS;
            SetBorderWidth(dd, 1f);
            SetBorderColor(dd, PanelBorder);
            dd.style.unityFont = GetUIFont();
            var lbl = dd.Q<UITK.Label>();
            if (lbl != null)
            {
                lbl.style.color = TextPrimary;
                lbl.style.fontSize = 13;
                lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                lbl.style.letterSpacing = 1;
                lbl.style.unityFont = GetUIFont();
                lbl.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                lbl.style.flexGrow = 1;
            }

            // Append a visible chevron so the dropdown reads as a dropdown.
            // We position it absolutely on the right edge so it doesn't push
            // the centered label off-center.  The DropdownField's built-in
            // arrow element is hard to style reliably across Unity versions;
            // overlaying our own keeps it consistent.
            if (dd.Q<UITK.Label>("OWP_DropdownChevron") == null)
            {
                var chevron = new UITK.Label("▼") { name = "OWP_DropdownChevron" };
                chevron.style.position = UITK.Position.Absolute;
                chevron.style.right = 8;
                chevron.style.top = 0; chevron.style.bottom = 0;
                chevron.style.color = TextMuted;
                chevron.style.fontSize = 10;
                chevron.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                chevron.pickingMode = UITK.PickingMode.Ignore;
                ForceUIFont(chevron);
                dd.Add(chevron);
            }
        }

        private void StyleRowButton(UITK.Button b, float w, string label = null)
        {
            if (!string.IsNullOrEmpty(label)) b.text = label;
            b.style.height = BTN_H;
            b.style.minWidth = w; b.style.maxWidth = w;
            b.style.fontSize = 12;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.letterSpacing = 2;
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            b.style.flexShrink = 0;
            b.style.marginLeft = GAP;
            b.style.paddingLeft = 10; b.style.paddingRight = 10;
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.borderTopLeftRadius = BTN_RADIUS; b.style.borderTopRightRadius = BTN_RADIUS;
            b.style.borderBottomLeftRadius = BTN_RADIUS; b.style.borderBottomRightRadius = BTN_RADIUS;
            SetBorderWidth(b, 0f);
            b.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            b.style.color = TextPrimary;
            ForceUIFont(b);
            AddButtonFlashWhiteHover(b, (Color)ButtonBg);
        }

        // ── Border helpers ─────────────────────────────────────────────
        private static void SetBorderWidth(UITK.VisualElement ve, float w)
        {
            ve.style.borderTopWidth = w;
            ve.style.borderBottomWidth = w;
            ve.style.borderLeftWidth = w;
            ve.style.borderRightWidth = w;
        }

        private static void SetBorderColor(UITK.VisualElement ve, Color c)
        {
            var sc = new UITK.StyleColor(c);
            ve.style.borderTopColor = sc;
            ve.style.borderBottomColor = sc;
            ve.style.borderLeftColor = sc;
            ve.style.borderRightColor = sc;
        }

        private static void Flashable(UITK.Button b, Color baseBg, int flashMs = 120)
        {
            b.focusable = true;
            // Hover/flash brightens with the accent color tint instead of
            // washing to pure white — modern dark-UI feel.
            Color hoverBg = Lerp(baseBg, (Color)Accent, 0.35f);
            Color flashBg = Lerp(baseBg, (Color)Accent, 0.6f);

            void SetBase()
            {
                b.style.backgroundColor = new UITK.StyleColor(baseBg);
                b.style.color = TextPrimary;
            }
            SetBase();
            bool hover = false, flashing = false;

            b.RegisterCallback<PointerEnterEvent>(_ =>
            {
                hover = true;
                b.style.backgroundColor = new UITK.StyleColor(hoverBg);
                b.style.color = TextPrimary;
            });
            b.RegisterCallback<PointerLeaveEvent>(_ =>
            {
                hover = false;
                if (!flashing) SetBase();
            });
            b.RegisterCallback<GeometryChangedEvent>(_ => SetBase());
            b.RegisterCallback<PointerUpEvent>(_ =>
            {
                flashing = true;
                b.style.backgroundColor = new UITK.StyleColor(flashBg);
                b.style.color = TextPrimary;
                b.schedule.Execute(() =>
                {
                    flashing = false;
                    if (!hover) SetBase();
                }).StartingIn(flashMs);
            });
        }

        private static Color Lerp(Color a, Color b, float t) => Color.Lerp(a, b, Mathf.Clamp01(t));

        private static void AddButtonFlash(UITK.Button b, int flashMs = 120)
        {
            var baseBg = b.style.backgroundColor.keyword != UITK.StyleKeyword.Null
                ? b.style.backgroundColor.value
                : b.resolvedStyle.backgroundColor;
            Flashable(b, baseBg, flashMs);
        }

        private static void AddButtonFlashWhiteHover(UITK.Button b, Color baseBg, int flashMs = 120)
        {
            Flashable(b, baseBg, flashMs);
        }

        private static void AddChipButtonFlash(UITK.Button btn)
        {
            btn.RegisterCallback<UITK.PointerEnterEvent>(_ =>
            {
                btn.style.backgroundColor = new UITK.StyleColor(Danger);
                btn.style.color = TextPrimary;
            });
            btn.RegisterCallback<UITK.PointerLeaveEvent>(_ =>
            {
                btn.style.backgroundColor = new UITK.StyleColor(ChipXBg);
                btn.style.color = TextPrimary;
            });
        }

        // ── Chat sink ──────────────────────────────────────────────────
        private static bool IsChatOpen()
        {
            try
            {
                var chat = MonoBehaviourSingleton<UIManager>.Instance?.Chat;
                if (chat != null && chat.IsFocused) return true;
            }
            catch { }
            return false;
        }

        private static void TrySendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            // /owp_* commands bypass chat: the server rate-limits ChatManager
            // at 3 tickets / 3 regen-per-sec, and a player tapping ground-pass
            // bindings exhausts that in under a second ("Chat disabled for 3
            // seconds" toasts).  Route them through our own CMM channel — the
            // server runs HandleOwpBindCommand directly with the sender's id.
            if (text.StartsWith("/owp_", StringComparison.OrdinalIgnoreCase))
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(text); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OWP cmd send failed: " + ex.Message); }
                return;
            }

            try
            {
                var chatMgr = NetworkBehaviourSingleton<ChatManager>.Instance;
                if (chatMgr != null) chatMgr.Client_SendChatMessage(text, false, false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Chat send failed: " + ex.Message);
            }
        }
    }
}
