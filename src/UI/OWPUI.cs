// OWPUI.cs — in-game mod menu for Open World Practice Mod.
// Layout, colors, behavior cloned from MaxPracticeUI.cs minus the
// PonceMods.Shared.ModMenuHub registration and the hub-return on close —
// this panel opens with F1 directly and Escape just closes it.

using System;
using System.Collections.Generic;
using System.IO;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    public partial class OWPUI : MonoBehaviour
    {
        // F1 opens/closes the panel.  Skip UI entirely on a dedicated server.
        private static readonly Key ToggleKey = Key.F1;

        private UITK.VisualElement _panel;
        private UITK.VisualElement _backdrop;
        private UITK.VisualElement _footerVE;
        private UITK.VisualElement _welcomeSectionVE;
        private UITK.VisualElement _activitiesSectionVE;
        private UITK.VisualElement _standingsSectionVE;
        private UITK.VisualElement _bindsSectionVE;
        private UITK.ScrollView _bindsScroll;
        private UITK.Button _tabWelcome;
        private UITK.Button _tabActivities;
        private UITK.Button _tabBinds;
        private UITK.VisualElement _captureOverlay;
        private UITK.Label _captureLabel;

        // Top-right "challenged to darts" popup.  Lives directly under
        // the UIDocument root (NOT inside _panel) so it shows even when
        // F1 is closed.  Doesn't take cursor control — buttons clickable
        // only when cursor is free; Y/N hotkeys work regardless.
        private UITK.VisualElement _challengePopup;
        private UITK.Label _challengePopupLabel;
        private bool _challengePopupVisible;

        // Floating records tooltip — parented to the UIDocument root (NOT
        // _panel) so it can render OVER the panel surface and follow the
        // cursor freely.  PickingMode.Ignore so it never blocks the row's
        // click handler.  Hidden by default; shown by row PointerEnter
        // callbacks in BuildActivityButtonRow.
        private UITK.VisualElement _recordsTooltip;
        private UITK.Label _recordsTooltipLabel;

        // Singleton accessor — PuckAttackBehaviour uses this to auto-open the
        // panel on the Welcome tab when a player joins an OWP server.
        public static OWPUI Instance { get; private set; }

        private bool _isVisible;

        // Game-wide input suppression flag.  Setting UIState.IsMouseRequired=true
        // gates PlayerInput.UpdateInputs and every InputAction handler in
        // PlayerInput.cs (jump, twist, dash, stick raycast, move) on the
        // !IsMouseRequired check, which is the game's intended pattern.  We
        // capture the previous value so closing the panel doesn't blindly
        // clear it when some other game UI was already holding it true.
        private bool _prevIsMouseRequired;
        private bool _savedMouseRequiredState;

        private bool _isCapturing;
        private UITK.Button _captureButton;
        private Action<string> _captureCommit;
        private bool _captureStarted;
        private float _captureWindowEnd;
        private float _captureLastBestAt;
        private int _captureBestWeight;
        private OWPKeybindManager.KeyChord _captureBestChord;

        // Tab order on the panel.  Welcome → Activities → Standings → Binds → Settings.
        // (Removed: Help.  Chat-command reference moved into Settings.)
        private enum UiTab { Welcome, Activities, Standings, Binds, Settings }
        private UiTab _activeTab = UiTab.Welcome;

        // Cached welcome image — loaded once from disk and reused for the
        // life of the session.  Texture2D is OK as a static cache because the
        // controller GameObject is DontDestroyOnLoad and re-enabling the mod
        // re-creates the OWPUI but reuses the same image bytes.
        private static Texture2D _welcomeTexture;
        // Footer link logos (assets/logos/*.png), loaded once and cached.
        // A null entry means "tried and missing" only until the next call,
        // so a late-installed asset still shows up on the next footer build.
        private static readonly Dictionary<string, Texture2D> _footerLogoTextures =
            new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        // SETTINGS tab references — built once, kept in sync with config.
        private UITK.VisualElement _settingsSectionVE;
        private UITK.Button _tabSettings;
        private UITK.Button _tabStandings;
        private float _nextStandingsRefreshAt;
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
        // everything else falls through to chat, which is subject to the
        // vanilla 3-ticket / 3-regen-per-sec rate limit (the IsChatAvailable
        // bypass was removed because it also defanged regular chat spam).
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

            // Client-side input toggle (handled locally, not sent to the server)
            { "FREE BLADE",        "/owp_freeblade" },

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
            { "/owp_freeblade","FREE BLADE"        },
            { "/spawnpoint",   "GO TO SPAWN"     },
            { "/rinkreturn",   "RETURN TO RINK"  },
            { "/worldreturn",  "RETURN TO WORLD" },
            { "/clearobjects", "CLEAR PROPS"       },
            { "/target",       "TARGET"            },
            { "/targeteasy",   "TARGET EASY"       },
            { "/targethard",   "TARGET HARD"       },
            { "/p1",           "OBSTACLE COURSE"   },
            { "/spawnzigzag",  "ZIGZAG DRILL"      },
            { "/randomgates",  "RANDOM GATES"      },
        };

        // BINDS tab — per-player puck/skating actions worth binding to a key.
        // Admin-gated server-side commands (RETURN TO RINK / RETURN TO WORLD
        // / CLEAR PROPS / OBSTACLE COURSE / ZIGZAG DRILL / RANDOM GATES) and
        // "start an activity" commands (TARGET / TARGET EASY / TARGET HARD)
        // both live in the new Activities tab instead.
        private static readonly List<string> BIND_LABELS = new List<string>
        {
            "SPAWN PUCK", "GROUND PASS FWD", "GROUND PASS BACK",
            "HIGH PASS FWD", "HIGH PASS BACK",
            "LIFT PUCK", "RANDOM HIT",
            "SET SPAWN POINT", "TELEPORT TO SPAWN",
        };

        // ACTIVITIES tab — buttons that "do something" when clicked: target
        // sessions, scene swaps, prop spawns, etc.  Click sends the command
        // to the server (CMM-routed via ChatBypassPatch) and closes the UI
        // so the player can immediately practice.  AdminOnly entries are
        // hidden from non-admins (server would reject them anyway).
        //
        // StopCommand: when non-null, the row toggles START ↔ STOP.  Click
        // START sends Command; click STOP sends StopCommand.  null = single-
        // shot button (no toggle), used for one-time actions like CLEAR
        // PROPS / RETURN TO RINK / RETURN TO WORLD.
        //
        // Click sentinel for the unified target-practice row.  Replaces
        // the per-difficulty command in ACTIVITY_BUTTONS; intercepted in
        // BuildActivityButtonRow to open the EASY/MEDIUM/HARD picker
        // instead of dispatching anything to the server.
        private const string TARGET_PICKER_SENTINEL = "__target_picker__";

        // TargetVariants: when non-null, the row's active flag is also driven
        // by ActivityHud's state — the row flips back to START when the HUD
        // reports the activity has ended (timer expiry, server-side
        // teardown, etc).  Membership test: row is "active" when the HUD
        // label matches ANY of the listed variants.  Variant strings are
        // what SpawnTargetForPlayer pushes through CMM_ACTIVITY.
        private static readonly (string Label, string Description, string Command,
                                  string StopCommand, string[] TargetVariants, bool AdminOnly)[] ACTIVITY_BUTTONS =
        {
            // Single target-practice row — clicking START opens a small
            // EASY / MEDIUM / HARD modal (see ShowTargetDifficultyModal)
            // instead of dispatching a command directly.  STOP works for
            // whichever difficulty is currently running.
            ("START TARGET",      "Spawn a target. Pick Easy, Medium, or Hard. 5-minute session.",
                                  TARGET_PICKER_SENTINEL, "/targetstop",
                                  new[] { "Target", "Target Easy", "Target Hard" }, false),
            // Lobby-flow rows.  START opens (or joins) the activity's
            // lobby — the host can then invite players and launch from
            // the side-panel QUEUE tab on the right edge of the F1
            // menu.  STOP leaves the lobby (or cancels it if you're
            // the host).  Active-flag state is driven by the lobby
            // snapshot (SyncActivityRowsFromLobby), so the pill flips
            // back to START when someone else cancels or the activity
            // launches.
            ("DARTS MINIGAME",    "Open a darts lobby.  1-4 players via the side panel.",                               "__lobby_darts__",    "__lobby_darts_stop__",    null, false),
            ("SKEEBALL MINIGAME", "Open a skeeball lobby. 1-4 players. 3-minute round, pink/blue/green zones score.", "__lobby_skeeball__", "__lobby_skeeball_stop__", null, false),
            ("CURLING MINIGAME",  "Open a curling lobby.  1-4 players via the side panel.",                             "__lobby_curling__",  "__lobby_curling_stop__",  null, false),
            ("TIME TRIAL",        "Open a time-trial lobby.  1-4 racers via the side panel.",                           "__lobby_timetrial__","__lobby_timetrial_stop__",null, false),
            ("PARKOUR",           "Open a Parkour lobby. 1-4 racers; finish above PFinish.",                            "__lobby_parkour__",  "__lobby_parkour_stop__",  null, false),
            ("PUCK OFF",          "Open a Puck Off lobby. Exactly 2 or 4 players; survive on your team platform.",      "__lobby_puckoff__",  "__lobby_puckoff_stop__",  null, false),
            // League Race rows are listed in their own LEAGUE RACE TRACKS
            // section (BuildLeagueRaceTracksSection), not the main list.
            ("LEAGUE RACE 1",     "", "__lobby_timetrial_race1__", "__lobby_timetrial_stop__", null, false),
            ("LEAGUE RACE 2",     "", "__lobby_timetrial_race2__", "__lobby_timetrial_stop__", null, false),
            ("LEAGUE RACE 3",     "", "__lobby_timetrial_race3__", "__lobby_timetrial_stop__", null, false),
            ("LEAGUE RACE 4",     "", "__lobby_timetrial_race4__", "__lobby_timetrial_stop__", null, false),
            ("OBSTACLE COURSE",   "Spawns the preset-1 obstacle course around the world.",                        "/p1",          "/clearobjects", null, true),
            ("ZIGZAG DRILL",      "Lays down a row of zigzag gates to weave through.",                            "/spawnzigzag", "/clearobjects", null, true),
            ("RANDOM GATES",      "Scatters 100 gates across the play area.",                                     "/randomgates", "/clearobjects", null, true),
            ("CLEAR PROPS",       "Removes every spawned prop in the world.",                                     "/clearobjects", null,           null, true),
            ("RETURN TO RINK",    "Tears down the open world and teleports everyone back to the rink.",           "/rinkreturn",   null,           null, true),
            ("RETURN TO WORLD",   "Re-applies open-world visuals and teleports everyone out into it.",            "/worldreturn",  null,           null, true),
        };

        // TELEPORT rows — single-click shortcuts that warp the player
        // to a known open-world spot.  Each dispatches /owp_tp_<name>
        // which the server resolves via ActivityTeleporter (avoids
        // stacking onto other players).  SPAWN is first because it's
        // the "go home" escape hatch.
        private static readonly (string Label, string Description, string Command)[] TELEPORT_BUTTONS =
        {
            ("SPAWN",           "Return to your team / role spawn point.",            "/owp_tp_spawn"),
            ("MINIGAMES",       "Teleport to the minigames hub (darts platform).",    "/owp_tp_minigames"),
            ("THEATRE",         "Sit in the theatre.",                                "/owp_tp_theatre"),
            ("WATERFALL",       "Visit the waterfall viewpoint.",                     "/owp_tp_waterfall"),
            ("LITTLE CREEK",    "Visit the little creek.",                            "/owp_tp_tinyriver"),
            ("RAPIDS",          "Visit the rapids.",                                  "/owp_tp_rapids"),
            ("TARGET PRACTICE", "Stand at the target practice area.",                 "/owp_tp_targetpractice"),
            ("CAVE",            "Visit the cave.",                                    "/owp_tp_cave"),
            ("RESTAURANT",      "Visit the restaurant.",                              "/owp_tp_restaurant"),
            ("CABINS",          "Visit the cabins.",                                  "/owp_tp_cabins"),
        };

        // Per-row "is currently running" state for toggleable Activities
        // (rows with a non-null StopCommand).  Index matches ACTIVITY_BUTTONS;
        // parallel storage rather than tuple-mutation because the tuple
        // array is `readonly`.  Reset on UI rebuild + on prop-clear / target
        // expiry events so the button can't drift out of sync with reality.
        private bool[] _activityActive;
        // Cached row UI handles so ActivityHud's OnStateChanged callback can
        // re-style the pill without rebuilding the whole tab.  Same indexing
        // as ACTIVITY_BUTTONS; entries are null until BuildActivitiesSection
        // creates the row (admin-only rows on a non-admin client stay null).
        private UITK.Button[] _activityPills;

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
            // Cached Unity object may have been destroyed by a scene reload —
            // Unity-null overload returns true in that case, so the != null
            // guard naturally re-resolves below.
            if (_uiFont != null) return _uiFont;
            _uiFont = null;
            try
            {
                var uiManager = GameApi.Find<UIManager>();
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
        private void Awake()
        {
            Instance = this;
            // Subscribe to ActivityHud's authoritative state changes so a
            // target session that auto-expires (5-min timer) or is ended by
            // a server-side teardown flips the corresponding Activities
            // row's STOP pill back to START without requiring a click.
            UI.ActivityHud.OnStateChanged += OnActivityHudStateChanged;
            Net.ClientLeaderboard.OnChanged += OnLeaderboardChanged;
        }

        private void Start()
        {
            // Skip UI on dedicated server (no display).
            if (Application.isBatchMode ||
                SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                enabled = false;
                return;
            }
            OwpInputCapture.Enable();
            OWPKeybindManager.Initialize();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            OwpInputCapture.Disable();
            UI.ActivityHud.OnStateChanged -= OnActivityHudStateChanged;
            Net.ClientLeaderboard.OnChanged -= OnLeaderboardChanged;
            // Network-sync event unsubs.  BuildLobbySideUI's -= / +=
            // pattern only protects against double-subscription on the
            // SAME instance — a destroyed-then-recreated OWPUI gets a
            // new bound method whose reference doesn't match the old
            // subscription, so the old binding lingers and fires into
            // a destroyed VisualElement.  Unsubscribe both events here.
            Net.OpenWorldNetworkSync.OnLobbySnapshotChanged   -= RefreshLobbyUI;
            Net.OpenWorldNetworkSync.OnLobbySnapshotChanged   -= RefreshQueuePrompt;
            Net.OpenWorldNetworkSync.OnActiveActivityChanged  -= RefreshLobbyUI;
            Net.OpenWorldNetworkSync.OnActiveActivityChanged  -= RefreshQueuePrompt;
            Net.OpenWorldNetworkSync.OnActiveActivityChanged  -= QueueUiCloseOnActivityStart;
            _panel?.RemoveFromHierarchy();
            _backdrop?.RemoveFromHierarchy();
            _captureOverlay?.RemoveFromHierarchy();
            _challengePopup?.RemoveFromHierarchy();
            _parkourRespawnPrompt?.RemoveFromHierarchy();
            _pucklympicsScoreboard?.RemoveFromHierarchy();
            _pucklympicsPrompt?.RemoveFromHierarchy();
            _targetPickerBackdrop?.RemoveFromHierarchy();
            _dartsModePickerBackdrop?.RemoveFromHierarchy();
            _timeTrialModePickerBackdrop?.RemoveFromHierarchy();
            _skeeballModePickerBackdrop?.RemoveFromHierarchy();
        }

        // ── Challenge popup (top-right, non-input-stealing) ────────────

        /// <summary>
        /// Show / refresh the top-right "X challenged you to darts!" popup.
        /// Called from <c>OpenWorldNetworkSync.ApplyDartsChallengePopupLocally</c>
        /// when the server announces a pending challenge for this client.
        /// Idempotent: subsequent calls with a new challenger name update
        /// the label without rebuilding the popup.
        /// </summary>
        public void ShowChallengePopup(string challengerName)
        {
            if (_challengePopup == null) return;
            if (_challengePopupLabel != null)
            {
                _challengePopupLabel.text = (string.IsNullOrEmpty(challengerName)
                    ? "Someone"
                    : challengerName) + " challenged you to darts (501).";
            }
            _challengePopup.style.display = UITK.DisplayStyle.Flex;
            _challengePopupVisible = true;
        }

        /// <summary>
        /// Hide the challenge popup.  Called by the CMM drain when the
        /// server announces accept / decline / cancel, and locally after
        /// the user clicks the popup's own ACCEPT / DECLINE buttons (the
        /// server will also re-confirm via the close CMM).
        /// </summary>
        // MMR / leaderboard broadcast landed — refresh the STANDINGS tab.
        private void OnLeaderboardChanged()
        {
            if (_standingsSectionVE != null) SafeRebuild("standings", BuildStandingsSection);
        }

        public void HideChallengePopup()
        {
            if (_challengePopup == null) return;
            _challengePopup.style.display = UITK.DisplayStyle.None;
            _challengePopupVisible = false;
        }

        // Constructs the popup once, parented to the UIDocument root so
        // it renders independent of the F1 panel's show/hide cycle.
        // Pointer events on the popup are STOPPED from propagating so
        // a click on a button doesn't leak through to whatever game UI
        // is sitting underneath.  No backdrop, no input suppression.
        private void BuildChallengePopup(UITK.VisualElement root)
        {
            _challengePopup = new UITK.VisualElement { name = "OWP_ChallengePopup" };
            _challengePopup.style.position = UITK.Position.Absolute;
            _challengePopup.style.top      = 16;
            _challengePopup.style.right    = 16;
            _challengePopup.style.width    = 320;
            _challengePopup.style.paddingLeft  = 14; _challengePopup.style.paddingRight  = 14;
            _challengePopup.style.paddingTop   = 12; _challengePopup.style.paddingBottom = 12;
            _challengePopup.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _challengePopup.style.borderTopLeftRadius = 10; _challengePopup.style.borderTopRightRadius = 10;
            _challengePopup.style.borderBottomLeftRadius = 10; _challengePopup.style.borderBottomRightRadius = 10;
            SetBorderColor(_challengePopup, Accent);
            SetBorderWidth(_challengePopup, 1f);
            _challengePopup.style.display = UITK.DisplayStyle.None;
            _challengePopup.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("DARTS CHALLENGE");
            title.style.fontSize = 11;
            title.style.color = TextDim;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _challengePopup.Add(title);

            _challengePopupLabel = new UITK.Label("Someone challenged you to darts (501).");
            _challengePopupLabel.style.fontSize = 12;
            _challengePopupLabel.style.color = TextPrimary;
            _challengePopupLabel.style.whiteSpace = UITK.WhiteSpace.Normal;
            _challengePopupLabel.style.marginBottom = 8;
            ForceUIFont(_challengePopupLabel);
            _challengePopup.Add(_challengePopupLabel);

            var btnRow = new UITK.VisualElement();
            btnRow.style.flexDirection = UITK.FlexDirection.Row;

            var acceptBtn = MakePopupButton("ACCEPT (Y)", Accent, AccentDim);
            acceptBtn.clicked += () => SendDartsResponse("/darts accept");
            btnRow.Add(acceptBtn);

            var declineBtn = MakePopupButton("DECLINE (N)", Danger,
                new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f));
            declineBtn.style.marginLeft = 6;
            declineBtn.clicked += () => SendDartsResponse("/darts decline");
            btnRow.Add(declineBtn);

            _challengePopup.Add(btnRow);

            // Hint: cursor-locked players can't click — tell them about
            // the hotkeys.  Sized small so it doesn't dominate.
            var hint = new UITK.Label("Hotkeys work even while skating.");
            hint.style.fontSize = 10;
            hint.style.color = TextDim;
            hint.style.marginTop = 6;
            hint.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(hint);
            _challengePopup.Add(hint);

            root.Add(_challengePopup);
        }

        private UITK.Button MakePopupButton(string label, Color borderColor, Color bg)
        {
            var b = new UITK.Button();
            b.text = label;
            b.style.flexGrow = 1; b.style.flexShrink = 1;
            b.style.height = 30;
            b.style.paddingLeft = 0; b.style.paddingRight = 0;
            b.style.paddingTop = 0; b.style.paddingBottom = 0;
            b.style.borderTopLeftRadius = 15; b.style.borderTopRightRadius = 15;
            b.style.borderBottomLeftRadius = 15; b.style.borderBottomRightRadius = 15;
            SetBorderWidth(b, 1f);
            SetBorderColor(b, borderColor);
            b.style.backgroundColor = new UITK.StyleColor(bg);
            b.style.color = TextPrimary;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.fontSize = 11;
            b.style.letterSpacing = 2;
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(b);
            AddButtonFlash(b);
            return b;
        }

        // Helper used by both popup-button clicks and the Y/N hotkey
        // handler.  Always hides the popup optimistically; the server
        // will re-confirm via the close-popup CMM shortly after, which
        // becomes a no-op because the popup's already hidden.
        private void SendDartsResponse(string command)
        {
            try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Darts response send failed: " + ex.Message); }
            HideChallengePopup();
        }

        private void OnActivityHudStateChanged() => SyncActivityRowsFromHud();

        /// <summary>
        /// Opens the panel on the Welcome tab.  Called from
        /// <c>PuckAttackBehaviour</c> on the per-join welcome trigger, so
        /// new players see the mod intro card the moment they connect.
        /// Safe to call any time: no-op on dedicated server (the UI is
        /// disabled there in <see cref="Start"/>).
        /// </summary>
        public void ShowOnWelcomeTab()
        {
            if (!enabled) return;
            ShowUI();
            ShowTab(UiTab.Welcome);
        }

        public void ToggleUI()
        {
            // Defensive — Update gates the F1 press too, but external callers
            // (skills, hotkey rebinds, future code) should also be a no-op on
            // vanilla servers where the mod is inert.  Don't bring the panel
            // up at all if ModPresence isn't active.
            if (!Net.ModPresence.Active) { if (_isVisible) HideUI(); return; }
            if (_isVisible) HideUI();
            else ShowUI();
        }

        private void ShowUI()
        {
            // Same gate at the Show entry point: covers ShowOnWelcomeTab and
            // any future code path that bypasses ToggleUI.  Without this the
            // welcome auto-popup could briefly flash if the per-join trigger
            // fired before ModPresence flipped on (it's gated upstream, but
            // belt + braces never hurts here).
            if (!Net.ModPresence.Active) return;

            if (_panel == null) CreateUI();
            if (_panel == null) return;

            // Show the cursor now; OwpInputCapture keeps it (via UIState) until
            // close, then hands it back to the game's own UI state.
            UnityEngine.Cursor.lockState = CursorLockMode.None;
            UnityEngine.Cursor.visible = true;

            SuppressPlayerInput();

            _backdrop.style.display = DisplayStyle.Flex;
            _panel.style.display    = DisplayStyle.Flex;
            // B1692 attaches game UIViews to the same root lazily (UIManager
            // AttachViewsAwaitingAttach), so a view attached after CreateUI
            // would draw over us. Re-stack on every open.
            _backdrop.BringToFront();
            _panel.BringToFront();
            if (_captureOverlay != null) _captureOverlay.BringToFront();
            _isVisible = true;
            SetLobbySideUIVisible(true);
            RepositionLobbyOnPanelGeometry();

            // Rebuild on every open so the admin-flag state at the moment of
            // viewing controls what's visible — covers the case where the
            // admin-status CMM message arrived after the panel was first
            // constructed.  Also picks up any persisted-config changes.
            // Each section is rebuilt under its own guard so a transient
            // failure in one (e.g. a section reading state mid-update) leaves
            // the others intact instead of aborting the whole rebuild and
            // leaving tabs half-built — the "settings tab sometimes doesn't
            // load" symptom.  Failures are logged, not swallowed silently.
            SafeRebuild("binds rows",  LoadRowsFromConfig);
            SafeRebuild("settings",    BuildSettingsSection);
            SafeRebuild("activities",  BuildActivitiesSection);
            SafeRebuild("standings",   BuildStandingsSection);
            // Re-rendering the welcome section + footer here lets cross-mod
            // registrations (RegisterFooterButton) that arrived after first
            // CreateUI still appear on the next open without forcing other
            // mods to time their registration before our CreateUI.
            SafeRebuild("welcome",     BuildWelcomeSection);
            SafeRebuild("footer",      BuildFooter);
        }

        // Runs one panel-rebuild step, logging (not swallowing) any failure so
        // a single section's exception can't cascade into a blank/partial menu.
        private static void SafeRebuild(string section, Action build)
        {
            try { build(); }
            catch (Exception e) { Debug.LogError("[OWP] UI rebuild '" + section + "' failed: " + e); }
        }

        private void HideUI()
        {
            if (_panel == null) return;
            if (_isCapturing) CancelCapture();

            _backdrop.style.display = DisplayStyle.None;
            _panel.style.display    = DisplayStyle.None;
            _isVisible = false;
            SetLobbySideUIVisible(false);
            // Tear down any open records tooltip — UI Toolkit doesn't
            // dispatch PointerLeave to hover targets when their ancestor
            // is hidden, so without this the tooltip can stay floating
            // over the in-world view after F1 closes mid-hover.
            HideRecordsTooltip();
            // Also hands the cursor back: whatever the game's UI wants once our
            // capture is gone (e.g. visible for team select, locked in play).
            RestorePlayerInput();
        }

        /// <summary>
        /// Sets <c>GlobalStateManager.UIState.IsMouseRequired</c> to true so
        /// the player's stick, movement, jump, twist, dash, blade-angle, slide,
        /// sprint, talk and stop inputs all gate off (every action handler in
        /// <c>PlayerInput.cs</c> checks <c>!IsMouseRequired</c>).  Snapshots
        /// the previous value so close can restore — important if another
        /// game UI was already holding the flag true when ours opened.
        /// </summary>
        // B1692: UIManager.RefreshUIState recomputes UIState every frame from
        // its own views, so the capture is held by OwpInputCapture's prefix
        // rather than a one-off write. Releasing just drops the flag; the next
        // vanilla RefreshUIState restores whatever the game's own views need.
        private void SuppressPlayerInput()
        {
            try
            {
                _prevIsMouseRequired = GlobalStateManager.UIState.IsMouseRequired;
                _savedMouseRequiredState = true;
                OwpInputCapture.Captured = true;
                OwpInputCapture.Apply();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SuppressPlayerInput failed: " + ex.Message);
            }
        }

        private void RestorePlayerInput()
        {
            if (!_savedMouseRequiredState) return;
            OwpInputCapture.Release();
            _savedMouseRequiredState = false;
        }

        // Set true while a standalone modal (no F1 panel open) is
        // holding cursor + input control on the player's behalf.  Lets
        // the modal-hide path know whether to release cursor/input
        // (true) or leave it for F1 to manage (false).
        private bool _modalOwnsCursor;

        /// <summary>
        /// Make a standalone modal (mode picker etc.) usable when the
        /// F1 panel ISN'T already open — the L-key launch path and
        /// queue-prompt button both invoke modals without the F1 panel
        /// having grabbed cursor + input first.  Idempotent + cheap to
        /// call from the F1-open path too (no-op when F1 is visible
        /// since F1 already owns cursor + input).
        ///
        /// Also creates the UI document if it hasn't been built yet
        /// (modals live under _doc.rootVisualElement, which is null
        /// until CreateUI runs for the first time).
        /// </summary>
        private void EnsureModalCursorAndDoc()
        {
            if (_panel == null) CreateUI();
            if (_isVisible) return;   // F1 already owns cursor + input
            if (_modalOwnsCursor) return;

            UnityEngine.Cursor.lockState = CursorLockMode.None;
            UnityEngine.Cursor.visible   = true;

            SuppressPlayerInput();
            _modalOwnsCursor = true;
        }

        /// <summary>
        /// Counterpart to <see cref="EnsureModalCursorAndDoc"/> — only
        /// releases cursor + input if THIS modal grabbed them (F1
        /// staying open would have meant we never grabbed in the first
        /// place, so no-op there).
        /// </summary>
        private void ReleaseModalCursorIfGrabbed()
        {
            if (!_modalOwnsCursor) return;
            // If the F1 panel opened while the modal was up, it now
            // owns cursor + input — bow out without releasing.
            if (_isVisible) { _modalOwnsCursor = false; return; }
            RestorePlayerInput();
            _modalOwnsCursor = false;
        }

        private void Update()
        {
            if (Net.ModPresence.Active) TrackLocalPlaytimeActivity();

            if (_activityStartUiClosePending)
            {
                _activityStartUiClosePending = false;
                CloseUiForActivityStart();
            }

            // Out-of-date Workshop popup: runs regardless of ModPresence (shows
            // on the menu / locker room too) and is modal — while it's up, block
            // F1 / keybinds / everything else this frame.
            if (TickVersionPopup()) return;

            // Mod is inert on vanilla servers / when offline.  Force-hide the
            // panel if it happened to be open when ModPresence flipped off, and
            // ignore F1 / keybind dispatch entirely until we're back on a
            // server that has the mod (or hosting one ourselves).
            if (!Net.ModPresence.Active)
            {
                if (_isVisible) HideUI();
                // Update early-returns here, so the per-frame TickRespawnTip
                // never runs while the mod is inert — clear any in-flight
                // respawn tip directly so a mid-tip disconnect can't strand
                // it on the menu / locker-room screen.
                HideRespawnTip();
                HideIdleSpawnPrompt();
                HideTheatrePrompt();
                FreeBlade.Suspend(); // keep free blade dormant while the mod is inert
                return;
            }

            // Free blade: maintain the local blade-angle clamp override each
            // active frame — a fresh PlayerInput spawns on every respawn, so the
            // override has to be re-applied when the instance changes.
            FreeBlade.Tick();

            if (_isVisible && _activeTab == UiTab.Standings && Time.unscaledTime >= _nextStandingsRefreshAt)
            {
                _nextStandingsRefreshAt = Time.unscaledTime + 10f;
                SafeRebuild("standings", BuildStandingsSection);
            }

            // Toggle UI with F1 (works even when panel is closed).
            // When a picker modal is up, F1 closes the MODAL first
            // rather than toggling the F1 panel underneath — a raw
            // F1 toggle would otherwise leave the modal orphaned and
            // (on the L-key open path) leak the cursor-grab state
            // into a half-open UI.
            var kb = Keyboard.current;
            if (kb != null && !IsChatOpen() && kb[ToggleKey].wasPressedThisFrame && !_isCapturing)
            {
                if (IsAnyPickerModalVisible) { HideAnyPickerModal(); return; }
                ToggleUI();
                return;
            }

            // Queue-area distance poll — drives the time-trial lobby
            // prompt's enter/exit transitions.  Cheap (one transform
            // lookup + XZ distance check), runs every frame so a player
            // stepping in/out of the queue gets immediate UI feedback.
            PollQueueAreaPresence();

            // Theatre F2 prompt — shows "press F2 to open the screen menu" when
            // a screen-menu mod is loaded and the player walks up to the screen.
            // Cheap per-frame poll, same shape as the queue-area presence check.
            PollTheatrePrompt();

            // Challenge popup hotkeys — Y accepts, N declines.  Active
            // ONLY when the popup is currently shown and the chat input
            // isn't capturing keystrokes.  Works while the cursor is
            // locked (player keeps control) — the buttons themselves
            // only respond to clicks when the cursor is unlocked.
            if (_challengePopupVisible && kb != null && !IsChatOpen() && !_isCapturing)
            {
                if (kb.yKey.wasPressedThisFrame)
                {
                    SendDartsResponse("/darts accept");
                    return;
                }
                if (kb.nKey.wasPressedThisFrame)
                {
                    SendDartsResponse("/darts decline");
                    return;
                }
            }

            // Queue-area prompt hotkeys — H/J/L/K dispatch the action
            // currently shown on the prompt.  Same activation rules as
            // the challenge popup (works while skating, not while chat
            // / capture is up).
            if (QueuePromptVisible && kb != null && !IsChatOpen() && !_isCapturing)
            {
                if (kb.hKey.wasPressedThisFrame && TryHandleQueuePromptHotkey(UnityEngine.InputSystem.Key.H)) return;
                if (kb.jKey.wasPressedThisFrame && TryHandleQueuePromptHotkey(UnityEngine.InputSystem.Key.J)) return;
                if (kb.lKey.wasPressedThisFrame && TryHandleQueuePromptHotkey(UnityEngine.InputSystem.Key.L)) return;
                if (kb.kKey.wasPressedThisFrame && TryHandleQueuePromptHotkey(UnityEngine.InputSystem.Key.K)) return;
            }

            // Leave-game prompt hotkey — K forfeits the running minigame
            // the player has skated away from.  The queue prompt is
            // hidden during a running game, so K never conflicts.
            // Parkour: CTRL+R respawns at the start while the prompt is up.
            if (kb != null && !IsChatOpen() && !_isCapturing && TryHandleParkourRespawnHotkey(kb)) return;

            if (LeaveGamePromptVisible && kb != null && !IsChatOpen() && !_isCapturing)
            {
                if (kb.kKey.wasPressedThisFrame && TryHandleLeaveGameHotkey(UnityEngine.InputSystem.Key.K)) return;
            }

            // Pucklympics TAB prompt (ready up / vote skip).
            if (TryHandlePucklympicsPromptHotkey(kb)) return;

            // Lobby-invite popup hotkeys — TAB accepts, N declines.  Same
            // gating as the darts-challenge popup: works while skating,
            // skipped while chat / capture is up.
            if (LobbyInvitePopupVisible && kb != null && !IsChatOpen() && !_isCapturing)
            {
                if (kb.tabKey.wasPressedThisFrame && TryHandleLobbyInviteHotkey(UnityEngine.InputSystem.Key.Tab)) return;
                if (kb.nKey.wasPressedThisFrame && TryHandleLobbyInviteHotkey(UnityEngine.InputSystem.Key.N)) return;
            }

            // ESC closes the topmost picker modal first, regardless of
            // whether the F1 panel itself is open.  Modals opened via
            // the L-key shortcut (no F1) need ESC to dismiss; modals
            // opened from F1 need ESC to close just the modal without
            // also closing F1.  Either way HideAnyPickerModal handles
            // cursor restoration via the picker's Hide path.
            if (IsAnyPickerModalVisible && kb != null && kb.escapeKey.wasPressedThisFrame)
            {
                HideAnyPickerModal();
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

            // Keep the capture flag up while the panel is open; OwpInputCapture's
            // RefreshUIState prefix turns it into the blocked-input UIState.
            OwpInputCapture.Captured = true;
        }

        // ── UI construction ────────────────────────────────────────────
        private void CreateUI()
        {
            try
            {
                // B1692: the game UI is a PanelRenderer owned by UIManager,
                // not a UIDocument; attach to UIManager.RootVisualElement.
                var root = GameApi.UIRoot;
                if (root == null) return;

                // Challenge popup lives directly under the UIDocument
                // root (NOT inside _panel) so it can render even when
                // the F1 panel is closed and the player is mid-play.
                // It also doesn't suppress input — clicks pass through
                // when the cursor is locked; popup buttons only react
                // when the cursor is unlocked (e.g. F1 is open).
                BuildChallengePopup(root);
                BuildLobbySideUI(root);
                BuildTheatrePromptPanel(root);
                BuildRecordsTooltip(root);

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

                // Keep the lobby tab + side panel pinned to the F1
                // panel's right edge as the panel resizes (initial
                // layout, screen resize, etc).
                _panel.RegisterCallback<UITK.GeometryChangedEvent>(_ => RepositionLobbyOnPanelGeometry());

                // Title row — two-tone for visual hierarchy: primary text in
                // white, accent word in the accent color, plus a thin accent
                // bar underneath the whole title block.
                var titleRow = new UITK.VisualElement();
                titleRow.style.flexDirection = UITK.FlexDirection.Row;
                titleRow.style.alignItems = UITK.Align.Center;
                titleRow.style.marginBottom = 4;

                var titlePrimary = new UITK.Label("r_607's PUCK");
                titlePrimary.style.fontSize = 42;
                titlePrimary.style.color = TextPrimary;
                titlePrimary.style.unityFontStyleAndWeight = FontStyle.Bold;
                titlePrimary.style.letterSpacing = 2;
                ForceUIFont(titlePrimary);
                titleRow.Add(titlePrimary);

                var titleAccent = new UITK.Label(" TRAINING MOD");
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

                _tabWelcome    = MakeTab("WELCOME",    () => ShowTab(UiTab.Welcome));
                _tabActivities = MakeTab("ACTIVITIES", () => ShowTab(UiTab.Activities));
                _tabStandings = MakeTab("STANDINGS", () => ShowTab(UiTab.Standings));
                _tabBinds      = MakeTab("BINDS",      () => ShowTab(UiTab.Binds));
                _tabSettings   = MakeTab("SETTINGS",   () => ShowTab(UiTab.Settings));
                tabBar.Add(_tabWelcome);
                tabBar.Add(_tabActivities);
                tabBar.Add(_tabStandings);
                tabBar.Add(_tabBinds);
                tabBar.Add(_tabSettings);
                AddTabHover(_tabWelcome,    () => _activeTab == UiTab.Welcome);
                AddTabHover(_tabActivities, () => _activeTab == UiTab.Activities);
                AddTabHover(_tabStandings, () => _activeTab == UiTab.Standings);
                AddTabHover(_tabBinds,      () => _activeTab == UiTab.Binds);
                AddTabHover(_tabSettings,   () => _activeTab == UiTab.Settings);

                var scroll = new UITK.ScrollView
                {
                    verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                    horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
                };
                scroll.style.flexGrow = 1;
                _panel.Add(scroll);

                _welcomeSectionVE    = new UITK.VisualElement();
                _activitiesSectionVE = new UITK.VisualElement();
                _standingsSectionVE = new UITK.VisualElement();
                _bindsSectionVE      = new UITK.VisualElement();
                _settingsSectionVE   = new UITK.VisualElement();
                scroll.Add(_welcomeSectionVE);
                scroll.Add(_activitiesSectionVE);
                scroll.Add(_standingsSectionVE);
                scroll.Add(_bindsSectionVE);
                scroll.Add(_settingsSectionVE);

                BuildWelcomeSection();
                BuildActivitiesSection();
                BuildStandingsSection();
                BuildBindsSection();
                BuildSettingsSection();

                _footerVE = new UITK.VisualElement();
                BuildFooter();
                _panel.Add(_footerVE);

                ShowTab(UiTab.Welcome);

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

        // Steam-blue palette for the workshop button — distinguishes the link
        // CTA from the neutral RESET / CLOSE on the right.  Self-contained
        // factory so the click-handler registration only happens once
        // (the regular MakeFooterButton would Flashable() with the green
        // accent tint, double-binding hover/leave/up callbacks).
        private static readonly Color WorkshopBg     = (Color)new Color32(46, 78, 110, 255);
        private static readonly Color WorkshopBorder = (Color)new Color32(102, 192, 244, 255);
        private static readonly Color WorkshopAccent = (Color)new Color32(102, 192, 244, 255);

        private UITK.Button MakeWorkshopButton(string text, Action onClick)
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
            SetBorderWidth(b, 1f);
            SetBorderColor(b, WorkshopBorder);
            b.style.backgroundColor = new UITK.StyleColor(WorkshopBg);
            b.style.color = TextPrimary;
            ForceUIFont(b);

            // Custom Flashable using the steam-blue accent so hover/click
            // tints stay in the same color family as the base.
            Color hoverBg = Lerp(WorkshopBg, WorkshopAccent, 0.45f);
            Color flashBg = Lerp(WorkshopBg, WorkshopAccent, 0.7f);
            bool hover = false, flashing = false;
            void SetBase() { b.style.backgroundColor = new UITK.StyleColor(WorkshopBg); }
            b.RegisterCallback<PointerEnterEvent>(_ => { hover = true;  b.style.backgroundColor = new UITK.StyleColor(hoverBg); });
            b.RegisterCallback<PointerLeaveEvent>(_ => { hover = false; if (!flashing) SetBase(); });
            b.RegisterCallback<PointerUpEvent>(_ =>
            {
                flashing = true;
                b.style.backgroundColor = new UITK.StyleColor(flashBg);
                b.schedule.Execute(() => { flashing = false; if (!hover) SetBase(); }).StartingIn(120);
            });
            return b;
        }

        /// <summary>
        /// Populate <see cref="_footerVE"/> with the workshop link, any
        /// externally-registered link buttons (see
        /// <see cref="RegisterFooterButton"/>), spacer, RESET, and CONFIRM.
        /// Called from <see cref="CreateUI"/> on first build and again from
        /// <see cref="ShowUI"/> on every open so registrations made after
        /// first build still appear.
        /// </summary>
        private void BuildFooter()
        {
            if (_footerVE == null) return;
            _footerVE.Clear();
            _footerVE.style.flexDirection = UITK.FlexDirection.Row;
            _footerVE.style.alignItems = UITK.Align.Center;
            _footerVE.style.marginTop = 8;

            // Left side — Steam Workshop link.  Application.OpenURL on
            // Windows hands the URL to the default browser via shell
            // execute; Steam's browser protocol handler would take it from
            // there too, but the https:// link works without it.
            var workshop = MakeWorkshopButton("WORKSHOP PAGE", () =>
            {
                try { Application.OpenURL("https://steamcommunity.com/sharedfiles/filedetails/?id=3675882707"); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OpenURL failed: " + ex.Message); }
            });
            _footerVE.Add(workshop);

            // Community links (RT Studios / regional Discords / Instagram).
            var rt = BuildImageLinkButton("RT Studios", "https://rtstudios.uk/",
                LoadFooterLogoTexture("rtstudios_logo.png"), "RT");
            rt.style.marginLeft = 8;
            _footerVE.Add(rt);
            _footerVE.Add(BuildDiscordLinkButton("EU Discord", "https://discord.gg/ShKGzcWgfk", "EU"));
            _footerVE.Add(BuildDiscordLinkButton("NA Discord", "https://discord.gg/G6bStf4WS7", "NA"));
            _footerVE.Add(BuildImageLinkButton("Instagram",
                "https://www.instagram.com/mhl__official?cplk=MXRrMWN2cTRlaGQ3Ng==",
                LoadFooterLogoTexture("Instagram Logo.png"), "IG"));

            // External link-style buttons from other mods (e.g. MOTD's
            // welcome-screen entry point).  Reuse the workshop palette
            // because they're conceptually peers of the workshop link —
            // "extra info / external surfaces" rather than panel actions.
            foreach (var ext in SnapshotExternalFooterButtons())
            {
                Action capturedClick = ext.OnClick;
                var btn = MakeWorkshopButton(ext.Text, () =>
                {
                    try { capturedClick?.Invoke(); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] External footer button '" + ext.Text + "' threw: " + ex.Message); }
                });
                btn.style.marginLeft = 8;
                _footerVE.Add(btn);
            }

            // Flexible spacer pushes the reset/close cluster to the right.
            var footerSpacer = new UITK.VisualElement();
            footerSpacer.style.flexGrow = 1;
            _footerVE.Add(footerSpacer);

            var reset = MakeFooterButton("RESET TO DEFAULT", () =>
            {
                ResetDefaults();
                LoadRowsFromConfig();
            });

            // CONFIRM (was "CLOSE") — same action as before: write
            // any pending binds back to disk and hide the panel.
            // Renamed because it's the affirmative "I'm done editing"
            // action, not just a dismissal.
            var confirm = MakeFooterButton("CONFIRM", () =>
            {
                if (TryApplyFromPanel())
                    OWPKeybindManager.SaveConfig();
                HideUI();
            });
            confirm.style.marginLeft = 8;

            _footerVE.Add(reset);
            _footerVE.Add(confirm);
        }

        /// <summary>
        /// Rebuild the footer in-place if it's already attached.  Used by
        /// <see cref="RegisterFooterButton"/> when a third-party mod
        /// registers while the panel is currently open, so the button
        /// shows up immediately rather than only on the next open.
        /// </summary>
        private void RebuildFooterIfBuilt()
        {
            if (_footerVE != null) BuildFooter();
        }

        private UITK.Button BuildDiscordLinkButton(string tooltip, string url, string region)
        {
            var btn = BuildImageLinkButton(tooltip, url, LoadFooterLogoTexture("discord-logo.png"), region);
            var tag = new UITK.Label(region);
            tag.style.position = UITK.Position.Absolute;
            tag.style.right = 0;
            tag.style.bottom = 0;
            tag.style.paddingLeft = 4; tag.style.paddingRight = 4;
            tag.style.paddingTop = 1;  tag.style.paddingBottom = 1;
            tag.style.fontSize = 11;
            tag.style.unityFontStyleAndWeight = FontStyle.Bold;
            tag.style.color = TextPrimary;
            tag.style.backgroundColor = new UITK.StyleColor((Color)new Color32(0, 0, 0, 13));
            tag.pickingMode = UITK.PickingMode.Ignore;
            ForceUIFont(tag);
            btn.Add(tag);
            return btn;
        }

        // 42px square link button showing a 40px logo.  When the logo file
        // is missing, falls back to a short text label so the link still
        // works and doesn't render as an empty grey square.
        private UITK.Button BuildImageLinkButton(string tooltip, string url, Texture2D texture, string fallbackText)
        {
            var btn = new UITK.Button(() =>
            {
                try { Application.OpenURL(url); }
                catch (Exception ex) { Debug.LogWarning("[OWP] " + tooltip + " link failed: " + ex.Message); }
            });
            btn.tooltip = tooltip;
            btn.style.width = 42; btn.style.height = 42; btn.style.minWidth = 42;
            btn.style.marginLeft = 6;
            btn.style.paddingLeft = 0; btn.style.paddingRight = 0;
            btn.style.paddingTop = 0;  btn.style.paddingBottom = 0;
            btn.style.borderTopWidth = 0; btn.style.borderBottomWidth = 0;
            btn.style.borderLeftWidth = 0; btn.style.borderRightWidth = 0;
            if (texture != null)
            {
                var img = new UITK.Image
                {
                    image = texture,
                    scaleMode = ScaleMode.ScaleToFit,
                    pickingMode = UITK.PickingMode.Ignore,
                };
                img.style.width = 40; img.style.height = 40;
                btn.Add(img);
            }
            else
            {
                btn.text = fallbackText;
                btn.style.fontSize = 12;
                btn.style.unityFontStyleAndWeight = FontStyle.Bold;
                btn.style.color = TextPrimary;
                btn.style.backgroundColor = new UITK.StyleColor(AccentDim);
                btn.style.unityTextAlign = TextAnchor.MiddleCenter;
                ForceUIFont(btn);
            }
            return btn;
        }

        private static Texture2D LoadFooterLogoTexture(string fileName)
        {
            if (_footerLogoTextures.TryGetValue(fileName, out var cached) && cached != null)
                return cached;
            try
            {
                string path = ModAssets.ResolvePath(Path.Combine("logos", fileName));
                if (path == null) return null;
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = "OWP_Logo_" + fileName;
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (ImageConversion.LoadImage(tex, File.ReadAllBytes(path)))
                {
                    _footerLogoTextures[fileName] = tex;
                    return tex;
                }
                UnityEngine.Object.Destroy(tex);
                Debug.LogWarning("[OWP] logos/" + fileName + " could not be decoded.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Loading logo " + fileName + " failed: " + ex.Message);
            }
            return null;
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

        // A two-click confirm button: the first click arms it (turns red, reads
        // "CONFIRM?"); a second click within ~3s runs onConfirm, otherwise it
        // auto-disarms.  Guards the destructive admin leaderboard actions so a
        // stray click can't wipe a board.
        private UITK.Button MakeConfirmButton(string label, Action onConfirm)
        {
            string up = label.ToUpperInvariant();
            UITK.Button b = null;
            bool armed = false;
            b = MakeFooterButton(label, () =>
            {
                if (!armed)
                {
                    armed = true;
                    b.text = "CONFIRM?";
                    b.style.backgroundColor = new UITK.StyleColor(new Color(0.55f, 0.16f, 0.16f, 1f));
                    b.schedule.Execute(() =>
                    {
                        if (!armed) return;
                        armed = false;
                        b.text = up;
                        b.style.backgroundColor = new UITK.StyleColor(FooterBtnBg);
                    }).StartingIn(3000);
                    return;
                }
                armed = false;
                b.text = up;
                b.style.backgroundColor = new UITK.StyleColor(FooterBtnBg);
                try { onConfirm?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] confirm action failed: " + ex.Message); }
            });
            return b;
        }

        // ── WELCOME tab ────────────────────────────────────────────────
        // Renders welcome.png from the mod folder.  If the file is missing,
        // falls back to a styled text card so the tab still renders cleanly.
        private void BuildWelcomeSection()
        {
            _welcomeSectionVE.Clear();
            _welcomeSectionVE.style.flexDirection = UITK.FlexDirection.Column;
            _welcomeSectionVE.style.alignItems = UITK.Align.Stretch;
            _welcomeSectionVE.style.paddingTop = 0;
            _welcomeSectionVE.style.paddingBottom = 0;

            var tex = LoadWelcomeTexture();
            if (tex != null)
            {
                // Frame clips the image to rounded corners and gives it a
                // 1px accent border so its own black bezel doesn't blend
                // into the dark panel.  Stretches to the full content width
                // (no max-width cap) so the image fills as much of the tab
                // as the source aspect allows.
                var frame = new UITK.VisualElement();
                frame.style.flexGrow = 1;
                frame.style.borderTopLeftRadius = 10; frame.style.borderTopRightRadius = 10;
                frame.style.borderBottomLeftRadius = 10; frame.style.borderBottomRightRadius = 10;
                frame.style.overflow = UITK.Overflow.Hidden;
                SetBorderWidth(frame, 1f);
                SetBorderColor(frame, AccentDim);
                frame.style.backgroundColor = new UITK.StyleColor(new Color32(12, 12, 14, 255));

                var image = new UITK.VisualElement();
                image.style.backgroundImage = new UITK.StyleBackground(tex);
                // Background draws at element bounds — recompute height on
                // resize so the source aspect is preserved without letterbox.
                image.RegisterCallback<GeometryChangedEvent>(_ =>
                {
                    float w = image.resolvedStyle.width;
                    if (w > 0 && tex.width > 0)
                    {
                        float aspect = (float)tex.height / tex.width;
                        image.style.height = w * aspect;
                    }
                });
                frame.Add(image);
                _welcomeSectionVE.Add(frame);
                MaybeAppendExternalDisclaimer();
                return;
            }

            // Fallback when the PNG isn't shipped alongside the DLL — we
            // still want the tab to be useful, so render the same content
            // as styled labels.
            var card = new UITK.VisualElement();
            card.style.flexDirection = UITK.FlexDirection.Column;
            card.style.backgroundColor = new UITK.StyleColor(RowBg);
            card.style.paddingLeft = 24; card.style.paddingRight = 24;
            card.style.paddingTop = 22;  card.style.paddingBottom = 22;
            card.style.borderTopLeftRadius = 10; card.style.borderTopRightRadius = 10;
            card.style.borderBottomLeftRadius = 10; card.style.borderBottomRightRadius = 10;

            var title = new UITK.Label("WELCOME TO r_607's PUCK TRAINING MOD");
            title.style.color = (Color)new Color32(220, 80, 80, 255);
            title.style.fontSize = 24;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 1;
            title.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(title);
            card.Add(title);

            var credit = new UITK.Label("This Mod was created by r_607 and Amikiir");
            credit.style.color = (Color)new Color32(200, 90, 90, 255);
            credit.style.fontSize = 13;
            credit.style.unityFontStyleAndWeight = FontStyle.Bold;
            credit.style.marginTop = 4; credit.style.marginBottom = 18;
            ForceUIFont(credit);
            card.Add(credit);

            void Line(string text, Color color, int marginBottom = 10)
            {
                var lbl = new UITK.Label(text);
                lbl.style.color = color;
                lbl.style.fontSize = 14;
                lbl.style.unityFontStyleAndWeight = FontStyle.Bold;
                lbl.style.marginBottom = marginBottom;
                lbl.style.whiteSpace = UITK.WhiteSpace.Normal;
                ForceUIFont(lbl);
                card.Add(lbl);
            }

            Color orange = (Color)new Color32(230, 140, 60, 255);
            Color blue   = (Color)new Color32(120, 180, 230, 255);

            Line("Press F1 to Open the UI Menu", orange, 4);
            Line("All Commands and Hotkeys can be Viewed and Rebinded via the UI Menu", orange, 18);
            Line("Freely Explore This Frozen River and be as Creative as you wish.", orange, 18);
            Line("Visit The Steam Workshop page for more info.", blue, 18);
            Line("Please consider Giving the mod a Thumbs Up on the workshop page.", orange, 0);

            _welcomeSectionVE.Add(card);
            MaybeAppendExternalDisclaimer();
        }

        /// <summary>
        /// Render server records and active-time standings from the client
        /// caches populated by the server. The section lives in the panel's
        /// ScrollView so the full hours list and per-event boards can scroll.
        /// </summary>
        private void BuildStandingsSection()
        {
            if (_standingsSectionVE == null) return;
            _standingsSectionVE.Clear();
            _standingsSectionVE.style.flexDirection = UITK.FlexDirection.Column;
            _standingsSectionVE.style.alignItems = UITK.Align.Stretch;

            var lb = Net.ClientLeaderboard.Snapshot ?? new Net.LeaderboardSnapshot();
            var mine = Net.ClientPlayerRecords.MyRecord;

            var section = new UITK.VisualElement();
            section.style.flexDirection = UITK.FlexDirection.Column;
            section.style.marginTop = 16;

            var header = new UITK.Label("PLAYER STANDINGS");
            header.style.color = Accent;
            header.style.fontSize = 16;
            header.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.style.letterSpacing = 3;
            ForceUIFont(header);
            section.Add(header);

            var sub = new UITK.Label("Server records and active playtime");
            sub.style.color = TextMuted;
            sub.style.fontSize = 11;
            sub.style.marginBottom = 8;
            ForceUIFont(sub);
            section.Add(sub);

            UITK.VisualElement Card(string title)
            {
                var card = new UITK.VisualElement();
                card.style.flexDirection = UITK.FlexDirection.Column;
                card.style.backgroundColor = new UITK.StyleColor(RowBg);
                card.style.paddingLeft = 14; card.style.paddingRight = 14;
                card.style.paddingTop = 10;  card.style.paddingBottom = 10;
                card.style.marginBottom = 8;
                card.style.borderTopLeftRadius = 10; card.style.borderTopRightRadius = 10;
                card.style.borderBottomLeftRadius = 10; card.style.borderBottomRightRadius = 10;
                var t = new UITK.Label(title);
                t.style.color = Accent;
                t.style.fontSize = 12;
                t.style.unityFontStyleAndWeight = FontStyle.Bold;
                t.style.letterSpacing = 2;
                t.style.marginBottom = 6;
                ForceUIFont(t);
                card.Add(t);
                section.Add(card);
                return card;
            }

            void Metric(UITK.VisualElement card, string label, bool has, string value, string who)
            {
                var row = new UITK.VisualElement();
                row.style.flexDirection = UITK.FlexDirection.Row;
                row.style.alignItems = UITK.Align.Center;
                row.style.marginTop = 2;

                var l = new UITK.Label(label);
                l.style.color = TextMuted;
                l.style.fontSize = 12;
                l.style.width = 92;
                l.style.flexShrink = 0;
                ForceUIFont(l);
                row.Add(l);

                var v = new UITK.Label(has ? value : "—");
                v.style.color = has ? TextPrimary : TextDim;
                v.style.fontSize = 12;
                v.style.unityFontStyleAndWeight = FontStyle.Bold;
                v.style.flexShrink = 0;
                v.style.minWidth = 64;
                ForceUIFont(v);
                row.Add(v);

                if (has && !string.IsNullOrEmpty(who))
                {
                    var n = new UITK.Label(who);
                    n.style.color = TextMuted;
                    n.style.fontSize = 12;
                    n.style.marginLeft = 8;
                    n.style.flexGrow = 1; n.style.flexShrink = 1; n.style.minWidth = 0;
                    n.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                    n.style.textOverflow = UITK.TextOverflow.Ellipsis;
                    n.style.overflow = UITK.Overflow.Hidden;
                    ForceUIFont(n);
                    row.Add(n);
                }
                card.Add(row);
            }

            void PersonalStanding(UITK.VisualElement card, string text)
            {
                var line = new UITK.Label("YOUR STANDING  ·  " + text);
                line.style.color = TextDim;
                line.style.fontSize = 11;
                line.style.marginTop = 8;
                line.style.paddingTop = 6;
                line.style.whiteSpace = UITK.WhiteSpace.Normal;
                ForceUIFont(line);
                card.Add(line);
            }

            string Personal(int rank, string record)
            {
                return rank > 0 ? "#" + rank + " · " + record : "No record yet";
            }

            var tt = Card("TIME TRIAL");
            Metric(tt, "Normal", lb.ttNormalSec > 0f, FormatPbTime(lb.ttNormalSec), lb.ttNormalName);
            Metric(tt, "Hard",   lb.ttHardSec   > 0f, FormatPbTime(lb.ttHardSec),   lb.ttHardName);
            PersonalStanding(tt, "Normal " + Personal(mine != null ? mine.timeTrialNormalRank : 0,
                mine != null ? FormatPbTime(mine.timeTrialBestNormal) : "—") + "  ·  Hard " +
                Personal(mine != null ? mine.timeTrialHardRank : 0,
                    mine != null ? FormatPbTime(mine.timeTrialBestHard) : "—"));

            var sk = Card("SKEEBALL");
            Metric(sk, "6 balls",  lb.sk6Score  > 0, lb.sk6Score.ToString(),  lb.sk6Name);
            Metric(sk, "9 balls",  lb.sk9Score  > 0, lb.sk9Score.ToString(),  lb.sk9Name);
            Metric(sk, "16 balls", lb.sk16Score > 0, lb.sk16Score.ToString(), lb.sk16Name);
            PersonalStanding(sk, "6 balls " + Personal(mine != null ? mine.skeeball6Rank : 0,
                mine != null ? mine.skeeballHigh6.ToString() : "—") + "  ·  9 balls " +
                Personal(mine != null ? mine.skeeball9Rank : 0, mine != null ? mine.skeeballHigh9.ToString() : "—") +
                "  ·  16 balls " + Personal(mine != null ? mine.skeeball16Rank : 0,
                    mine != null ? mine.skeeballHigh16.ToString() : "—"));

            var tg = Card("TARGET PRACTICE");
            Metric(tg, "Easy",   lb.tgEasyHits > 0, lb.tgEasyHits.ToString(), lb.tgEasyName);
            Metric(tg, "Medium", lb.tgMedHits  > 0, lb.tgMedHits.ToString(),  lb.tgMedName);
            Metric(tg, "Hard",   lb.tgHardHits > 0, lb.tgHardHits.ToString(), lb.tgHardName);
            PersonalStanding(tg, "Easy " + Personal(mine != null ? mine.targetEasyRank : 0,
                mine != null ? mine.targetEasyMaxHits.ToString() : "—") + "  ·  Medium " +
                Personal(mine != null ? mine.targetMediumRank : 0, mine != null ? mine.targetMaxHits.ToString() : "—") +
                "  ·  Hard " + Personal(mine != null ? mine.targetHardRank : 0,
                    mine != null ? mine.targetHardMaxHits.ToString() : "—"));

            var dt = Card("DARTS");
            Metric(dt, "High Score", lb.dtHiScore     > 0, lb.dtHiScore.ToString(),     lb.dtHiScoreName);
            Metric(dt, "Bust",       lb.dtBustDarts   > 0, lb.dtBustDarts   + " darts", lb.dtBustName);
            Metric(dt, "No Bust",    lb.dtNoBustDarts > 0, lb.dtNoBustDarts + " darts", lb.dtNoBustName);
            PersonalStanding(dt, "High Score " + Personal(mine != null ? mine.dartsHighScoreRank : 0,
                mine != null ? mine.dartsBestHighScore.ToString() : "—") + "  ·  Bust " +
                Personal(mine != null ? mine.dartsBustRank : 0,
                    mine != null ? mine.dartsBestDartsBust + " darts" : "—") + "  ·  No Bust " +
                Personal(mine != null ? mine.dartsNoBustRank : 0,
                    mine != null ? mine.dartsBestDartsNoBust + " darts" : "—"));

            // Rated boards (top 10 each).  Payload rows are "value|base64(name)".
            MmrBoard(Card("LEAGUE RACE MMR"),     lb.raceMmrTop10,     mine != null && mine.hasRaceMmr,     mine != null ? mine.raceMmr : 0f);
            MmrBoard(Card("DARTS BUST MMR"),      lb.dartsMmrTop10,    mine != null && mine.hasDartsMmr,    mine != null ? mine.dartsMmr : 0f);
            MmrBoard(Card("CURLING MMR"),         lb.curlingMmrTop10,  mine != null && mine.hasCurlingMmr,  mine != null ? mine.curlingMmr : 0f);
            MmrBoard(Card("SKEEBALL 9-BALL MMR"), lb.skeeballMmrTop10, mine != null && mine.hasSkeeballMmr, mine != null ? mine.skeeballMmr : 0f);
            var parkourTimes = Card("PARKOUR BEST TIMES");
            BoardRows(parkourTimes, lb.parkourTimeTop10, "No Parkour finishes recorded yet.",
                v => v > 0f ? FormatPbTime(v) : null);
            PersonalStanding(parkourTimes, mine != null && mine.parkourBestTime > 0f ? FormatPbTime(mine.parkourBestTime) : "No record yet");
            MmrBoard(Card("PARKOUR MMR"),         lb.parkourMmrTop10,  mine != null && mine.hasParkourMmr,  mine != null ? mine.parkourMmr : 0f);
            MmrBoard(Card("PUCK OFF MMR"),        lb.puckOffMmrTop10,  mine != null && mine.hasPuckOffMmr,  mine != null ? mine.puckOffMmr : 0f);

            void MmrBoard(UITK.VisualElement card, string payload, bool hasMine, float myMmr)
            {
                BoardRows(card, payload, "No rated results yet.", v => FormatMmrValue(v) + " MMR");
                PersonalStanding(card, hasMine ? FormatMmrValue(myMmr) + " MMR" : "Unrated");
            }

            void BoardRows(UITK.VisualElement card, string payload, string emptyText, Func<float, string> format)
            {
                int shown = 0;
                if (!string.IsNullOrEmpty(payload))
                {
                    string[] rows = payload.Split('\n');
                    for (int i = 0; i < rows.Length && shown < 10; i++)
                    {
                        string[] cols = rows[i].Split('|');
                        if (cols.Length != 2 || !float.TryParse(cols[0], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out float value)
                            || float.IsNaN(value) || float.IsInfinity(value))
                        {
                            Debug.LogWarning("[OWP] Skipping malformed leaderboard row.");
                            continue;
                        }
                        string valueText = format(value);
                        if (valueText == null) continue;
                        string who;
                        try { who = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cols[1])); }
                        catch (FormatException ex)
                        {
                            Debug.LogWarning("[OWP] Could not decode leaderboard name: " + ex.Message);
                            continue;
                        }
                        shown++;
                        Metric(card, shown + ".", true, valueText, who);
                    }
                }
                if (shown == 0)
                {
                    var none = new UITK.Label(emptyText);
                    none.style.color = TextDim;
                    none.style.fontSize = 12;
                    ForceUIFont(none);
                    card.Add(none);
                }
            }

            var hours = Card("HOURS IN SERVER");
            var names = lb.hoursNames ?? new string[0];
            var minutes = lb.hoursMinutes ?? new int[0];
            var ranks = lb.hoursRanks ?? new int[0];
            int count = Math.Min(names.Length, minutes.Length);
            for (int i = 0; i < count; i++)
                Metric(hours, "#" + (i < ranks.Length ? ranks[i] : i + 1),
                    true, FormatPlaytimeMinutes(minutes[i]), names[i]);
            if (count == 0) Metric(hours, "Players", false, "", "");
            PersonalStanding(hours, Personal(mine != null ? mine.playtimeRank : 0,
                mine != null ? FormatPlaytime(mine.playtimeSeconds) : "0h 0m"));

            _standingsSectionVE.Add(section);
        }

        private static string FormatMmrValue(float mmr)
            => mmr.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        private static string FormatPlaytime(float seconds)
        {
            int totalMinutes = Mathf.Max(0, Mathf.FloorToInt(seconds / 60f));
            return FormatPlaytimeMinutes(totalMinutes);
        }

        private static string FormatPlaytimeMinutes(int totalMinutes)
        {
            int hours = Mathf.Max(0, totalMinutes) / 60;
            int minutes = Mathf.Max(0, totalMinutes) % 60;
            return hours + "h " + minutes + "m";
        }

        /// <summary>
        /// Append a passive disclaimer line under the welcome content when any
        /// third-party mod has registered a footer button (e.g. MOTD). The
        /// wording is intentionally non-modal — closing this UI implies
        /// acceptance; the button is the way to actually read the rules.
        /// No-op when no external buttons are registered, so vanilla OWP
        /// looks identical to before.
        /// </summary>
        private void MaybeAppendExternalDisclaimer()
        {
            if (!HasExternalFooterButtons) return;
            var note = new UITK.Label(
                "By closing this menu you agree to the server's rules. " +
                "Use the buttons in the footer below to view them.");
            note.style.color = (Color)new Color32(170, 170, 180, 255);
            note.style.fontSize = 12;
            note.style.unityFontStyleAndWeight = FontStyle.Italic;
            note.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            note.style.marginTop = 10;
            note.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(note);
            _welcomeSectionVE.Add(note);
        }

        /// <summary>
        /// Loads welcome.png from the mod's plugin directory once and caches
        /// the resulting <see cref="Texture2D"/>.  Returns null (and logs a
        /// warning) if the file isn't present — the welcome tab falls back to
        /// a styled-text card in that case.
        /// </summary>
        private static Texture2D LoadWelcomeTexture()
        {
            if (_welcomeTexture != null) return _welcomeTexture;

            try
            {
                string p = ModAssets.ResolvePath("welcome.png");
                if (p == null)
                {
                    Debug.LogWarning("[OWP] welcome.png not found in assets/ next to mod DLL — Welcome tab will use text fallback.");
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(p);
                // mipChain=false / linear=false — these are UI assets, not
                // PBR textures; the default sRGB sampling renders them
                // exactly like the source file.
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = "OWP_WelcomeImage";
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (tex.LoadImage(bytes))
                {
                    _welcomeTexture = tex;
                    Debug.Log("[OWP] Welcome image loaded from " + p
                              + " (" + tex.width + "x" + tex.height + ").");
                    return _welcomeTexture;
                }
                Debug.LogWarning("[OWP] welcome.png found at " + p
                                 + " but Texture2D.LoadImage failed.");
                UnityEngine.Object.Destroy(tex);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] LoadWelcomeTexture failed: " + ex.Message);
            }
            return null;
        }

        // ── BINDS tab (rebindable) ─────────────────────────────────────
        private void BuildBindsSection()
        {
            _bindsSectionVE.Clear();
            _bindsSectionVE.Add(MakeSectionHeader("KEY BINDINGS",
                "Click BIND on a row, then press a key combo.  Click × on a chip to clear that binding."));

            _bindsScroll = new UITK.ScrollView
            {
                verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
            };
            _bindsScroll.style.flexGrow = 1;
            _bindsSectionVE.Add(_bindsScroll);
        }

        // ── SETTINGS tab ───────────────────────────────────────────────
        /// <summary>Rebuild the preferences section after the preset changed from outside the UI.</summary>
        public void RefreshPresetSettings()
        {
            if (_settingsSectionVE != null) BuildSettingsSection();
        }

        private void BuildSettingsSection()
        {
            _settingsSectionVE.Clear();
            _settingsSectionVE.Add(MakeSectionHeader("PREFERENCES",
                "Tweak how the bound actions behave."));

            // Read latest persisted values from config so the controls reflect
            // saved state when the panel re-opens.
            OWPKeybindManager.LoadConfig();
            _spawnModeOverStickUI = OWPKeybindManager.Config.SpawnPuckOverStick;
            _presetUI = OWPKeybindManager.Config.Preset;

            _settingsSectionVE.Add(BuildToggleRow(
                "SPAWN PUCK OVER STICK",
                "When on, SPAWN PUCK drops the puck over your stick, "
              + "carrying your velocity. When off, the puck spawns "
              + "2 m in front of you on the ice.",
                () => _spawnModeOverStickUI,
                v =>
                {
                    _spawnModeOverStickUI = v;
                    OWPKeybindManager.Config.SpawnPuckOverStick = v;
                    OWPKeybindManager.SaveConfig();
                }));

            _settingsSectionVE.Add(BuildToggleRow(
                "SHOW POI OVERLAY",
                "Draws the labelled points of interest on top of the minimap. "
              + "The minimap fill rides the vanilla Minimap Background Opacity slider. "
              + "Drop it to reveal just the outline.",
                () => OWPKeybindManager.Config.ShowPoiOverlay,
                v =>
                {
                    OWPKeybindManager.Config.ShowPoiOverlay = v;
                    OWPKeybindManager.SaveConfig();
                    MinimapToggle.ApplyPoiVisibility();
                }));

            // Mod-side minimap zoom, independent of the vanilla Minimap Scale
            // (Settings → Game): the two multiply, so 1.0× leaves the base size
            // untouched and this knob scales the open-world map on top of it.
            _settingsSectionVE.Add(BuildSliderRow(
                "MINIMAP SCALE",
                "Resize the open-world minimap. Multiplies on top of the base "
              + "game's Minimap Scale (Settings → Game), so it stays independent "
              + "of it — 1.0× is the vanilla size.",
                min: 0.5f, max: 2.5f, valueFormat: "0.00",
                getter: () => OWPKeybindManager.Config.MinimapScale,
                liveSetter: v =>
                {
                    OWPKeybindManager.Config.MinimapScale = v;
                    MinimapToggle.ApplyMinimapScale();
                },
                commitSetter: v =>
                {
                    OWPKeybindManager.Config.MinimapScale = v;
                    MinimapToggle.ApplyMinimapScale();
                    OWPKeybindManager.SaveConfig();
                },
                valueFormatter: v => v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "×"));

            // Day/night lighting source.  SERVER / LOCAL follow a real clock
            // 1:1; MANUAL reveals the time-of-day slider below so you can scrub
            // the sun across the sky and pin any look (day / dusk / night);
            // 24 MIN races a full day/night cycle past every 24 real minutes.
            // Applies live to the spawned DayNightCycle if one is active.
            _settingsSectionVE.Add(BuildChipChoiceRow(
                "DAY / NIGHT LIGHTING",
                "SERVER matches the host's clock so everyone sees the same sky. "
              + "LOCAL uses your own machine's time. MANUAL lets you set the "
              + "time of day with the slider below. 24 MIN runs an accelerated "
              + "cycle — a full day and night every 24 minutes.",
                ("SERVER", () => OWPKeybindManager.Config.LightingSource == DayNightSource.Server,
                           () => SetLightingSource(DayNightSource.Server)),
                ("LOCAL",  () => OWPKeybindManager.Config.LightingSource == DayNightSource.Local,
                           () => SetLightingSource(DayNightSource.Local)),
                ("MANUAL", () => OWPKeybindManager.Config.LightingSource == DayNightSource.Manual,
                           () => SetLightingSource(DayNightSource.Manual)),
                ("24 MIN", () => OWPKeybindManager.Config.LightingSource == DayNightSource.Cycle24,
                           () => SetLightingSource(DayNightSource.Cycle24))));

            // Manual time-of-day slider — only shown while MANUAL is selected.
            _dayNightSliderVE = new UITK.VisualElement();
            _settingsSectionVE.Add(_dayNightSliderVE);
            RebuildDayNightSlider();

            _settingsSectionVE.Add(BuildToggleRow(
                "PLAYER BODY SHADOWS",
                "Cast a shadow from each skater in the open world. Your own body "
              + "stays hidden in first person — only the shadow shows. Off keeps "
              + "the base-game look (no body shadow).",
                () => OWPKeybindManager.Config.BodyShadows,
                v =>
                {
                    OWPKeybindManager.Config.BodyShadows = v;
                    OWPKeybindManager.SaveConfig();
                    DayNightCycle.RefreshBodyShadowsNow();
                }));

            // Free blade: widen the stick blade-angle clamp so the blade can
            // rotate freely (toe-drags / deking practice) instead of the vanilla
            // fixed range.  Client-side + per-player; also bindable to a key as
            // FREE BLADE in the COMMANDS tab.
            _settingsSectionVE.Add(BuildToggleRow(
                "FREE BLADE",
                "Unlock the stick blade angle: instead of the game's small fixed "
              + "range, the blade can rotate freely for toe-drags and deking "
              + "practice. Applies to your own stick, while you're in the open "
              + "world. Off is the normal blade. (Can also be bound to a key.)",
                () => OWPKeybindManager.Config.FreeBlade,
                v =>
                {
                    OWPKeybindManager.Config.FreeBlade = v;
                    OWPKeybindManager.SaveConfig();
                    FreeBlade.Tick();
                }));

            // Snowfall weather: a particle system that follows you around the
            // open world.  The toggle turns it on/off and the SNOW AMOUNT slider
            // below scales how heavily it falls; both apply live to the spawned
            // SnowEffect if one is active.  The SNOW AMOUNT row only makes sense
            // while snow is on, so it's tied to the toggle below and hidden
            // when SNOWFALL is off.  Declared before the toggle so the toggle's
            // setter can show / hide it (closure captures the variable).
            UITK.VisualElement snowAmountRow = null;
            _settingsSectionVE.Add(BuildToggleRow(
                "SNOWFALL",
                "Make snow fall around you in the open world — it follows you "
              + "wherever you go. Off is clear weather. Use SNOW AMOUNT below to "
              + "set how heavily it falls.",
                () => OWPKeybindManager.Config.SnowEnabled,
                v =>
                {
                    OWPKeybindManager.Config.SnowEnabled = v;
                    OWPKeybindManager.SaveConfig();
                    SnowEffect.RefreshFromConfig();
                    if (snowAmountRow != null)
                        snowAmountRow.style.display = v
                            ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                }));

            snowAmountRow = BuildSliderRow(
                "SNOW AMOUNT",
                "How heavy the snowfall is, from a few stray flakes to a thick "
              + "blizzard. Takes effect while SNOWFALL is on.",
                min: 0f, max: 1f, valueFormat: "0%",
                getter: () => OWPKeybindManager.Config.SnowIntensity,
                liveSetter: v =>
                {
                    // Live: scale the emission as you drag (visible immediately
                    // when snow is on), but don't hit disk every pixel.
                    OWPKeybindManager.Config.SnowIntensity = v;
                    SnowEffect.RefreshFromConfig();
                },
                commitSetter: v =>
                {
                    OWPKeybindManager.Config.SnowIntensity = v;
                    SnowEffect.RefreshFromConfig();
                    OWPKeybindManager.SaveConfig();
                });
            // Initial visibility mirrors the current toggle state.
            snowAmountRow.style.display = OWPKeybindManager.Config.SnowEnabled
                ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _settingsSectionVE.Add(snowAmountRow);

            _settingsSectionVE.Add(BuildSliderRow(
                "SHOWCASE VOLUME",
                "Master gain for the theatre screen audio and the working speakers. "
              + "Slide left to mute the showcase loop without leaving the area.",
                min: 0f, max: 1f, valueFormat: "0%",
                getter: () => OWPKeybindManager.Config.ShowcaseVolume,
                liveSetter: v =>
                {
                    // Live: push to the audio pipeline so the user hears the
                    // change as they drag, but don't hit disk every frame.
                    OWPKeybindManager.Config.ShowcaseVolume = v;
                    TheatreVideoScreen.MasterVolume = v;
                },
                commitSetter: v =>
                {
                    OWPKeybindManager.Config.ShowcaseVolume = v;
                    TheatreVideoScreen.MasterVolume = v;
                    OWPKeybindManager.SaveConfig();
                }));

            _settingsSectionVE.Add(BuildPresetDropdownRow(
                "CONFIG PRESET",
                "Picks the physics ruleset for YOUR skater, stick, and puck. "
              + "Other players are unaffected. Vanilla is base game. "
              + "Ponce and PHL apply tournament feels. "
              + "Custom unlocks per-field sliders below.",
                getter: () => _presetUI,
                setter: p =>
                {
                    // A League Race locks the preset to Vanilla until it ends.
                    if (OWPKeybindManager.LeagueRacePresetOverrideActive)
                    {
                        _presetUI = ConfigPreset.Vanilla;
                        return;
                    }
                    _presetUI = p;
                    OWPKeybindManager.Config.Preset = p;
                    // Picking Custom for the first time seeds CustomValues
                    // from Ponce (the helper does this lazily) so the sliders
                    // below have a sensible starting point.  Also push the
                    // full values to the server so it has them before any
                    // body / stick / puck spawns.
                    if (p == ConfigPreset.Custom)
                    {
                        var values = OWPKeybindManager.GetOrCreateCustomValues();
                        OWPKeybindManager.SaveConfig();
                        try { OpenWorldNetworkSync.SendCustomConfigToServer(values); }
                        catch (Exception ex) { Debug.LogWarning("[OWP] CustomConfig push on select failed: " + ex.Message); }
                    }
                    else
                    {
                        OWPKeybindManager.SaveConfig();
                    }
                    string text = "/owp_config " + p.ToString().ToLowerInvariant() + " silent";
                    try { OpenWorldNetworkSync.SendCommandToServer(text); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] /owp_config send failed: " + ex.Message); }
                    // Refresh per-field rows below — they switch between
                    // editable (Custom) and read-only (other presets) and
                    // their display values come from the active preset.
                    RebuildCustomFieldsSection();
                }));

            // Per-field controls below the preset chips.  Always visible;
            // editable only when preset == Custom (greyed otherwise).
            _customFieldsSectionVE = new UITK.VisualElement();
            _customFieldsSectionVE.style.marginTop = 8;
            _settingsSectionVE.Add(_customFieldsSectionVE);
            RebuildCustomFieldsSection();

            // Admin-only: leaderboard management (reset boards / scrub one
            // player).  Gated on the server-confirmed admin flag; the SETTINGS
            // tab rebuilds on every open, so it appears the moment the flag
            // arrives.  Server re-checks IsHostOrAdmin on each command anyway.
            if (Net.OpenWorldNetworkSync.IsLocalAdmin)
                _settingsSectionVE.Add(BuildLeaderboardAdminSection());
        }

        private UITK.VisualElement BuildLeaderboardAdminSection()
        {
            var sec = new UITK.VisualElement();
            sec.style.marginTop = 14;
            sec.Add(MakeSectionHeader("LEADERBOARDS — ADMIN",
                "Reset a leaderboard or scrub one player's records on THIS server. "
              + "Each action needs a second click to confirm."));

            var resetRow = new UITK.VisualElement();
            resetRow.style.flexDirection = UITK.FlexDirection.Row;
            resetRow.style.flexWrap = UITK.Wrap.Wrap;
            resetRow.style.marginBottom = 10;
            var resets = new (string Label, string Cmd)[]
            {
                ("Reset Time Trial", "/lbreset tt"),
                ("Reset Skeeball",   "/lbreset skeeball"),
                ("Reset Darts",      "/lbreset darts"),
                ("Reset Target",     "/lbreset target"),
                ("Reset All",        "/lbreset all"),
            };
            foreach (var r in resets)
            {
                string cmd = r.Cmd;
                var b = MakeConfirmButton(r.Label, () =>
                {
                    try { Net.OpenWorldNetworkSync.SendCommandToServer(cmd); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] LB reset send failed: " + ex.Message); }
                });
                b.style.height = 36; b.style.fontSize = 12;
                b.style.paddingLeft = 12; b.style.paddingRight = 12;
                b.style.marginRight = 6; b.style.marginBottom = 6;
                resetRow.Add(b);
            }
            sec.Add(resetRow);

            var rmLabel = new UITK.Label("Remove one player's records (name or Steam ID — works for offline players):");
            rmLabel.style.fontSize = 12; rmLabel.style.color = TextMuted;
            rmLabel.style.whiteSpace = UITK.WhiteSpace.Normal; rmLabel.style.marginBottom = 4;
            ForceUIFont(rmLabel);
            sec.Add(rmLabel);

            var removeRow = new UITK.VisualElement();
            removeRow.style.flexDirection = UITK.FlexDirection.Row;
            removeRow.style.alignItems = UITK.Align.Center;

            var field = new UITK.TextField();
            field.style.flexGrow = 1; field.style.flexShrink = 1; field.style.minWidth = 0;
            field.style.marginRight = 6; field.style.height = 36;
            field.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
            ForceUIFont(field);

            var removeBtn = MakeConfirmButton("Remove", () =>
            {
                string t = field.value != null ? field.value.Trim() : "";
                if (string.IsNullOrEmpty(t)) return;
                try { Net.OpenWorldNetworkSync.SendCommandToServer("/lbremove " + t); }
                catch (Exception ex) { Debug.LogWarning("[OWP] LB remove send failed: " + ex.Message); }
            });
            removeBtn.style.height = 36; removeBtn.style.fontSize = 12;
            removeBtn.style.paddingLeft = 14; removeBtn.style.paddingRight = 14;
            removeBtn.style.flexShrink = 0;

            removeRow.Add(field);
            removeRow.Add(removeBtn);
            sec.Add(removeRow);

            return sec;
        }

        // Dropdown model field — mirrors the saved config value so the
        // BuildPresetDropdownRow getter sees a stable handle.
        private ConfigPreset _presetUI = ConfigPreset.Vanilla;

        // Container for the per-field stepper / toggle rows that live under
        // the preset dropdown.  Rebuilt on every preset change so display
        // values reflect the active preset and the enabled state matches
        // (editable on Custom, read-only otherwise).
        private UITK.VisualElement _customFieldsSectionVE;

        // ── Per-field definitions ─────────────────────────────────────
        // Data-driven row generation — each entry produces one slider or
        // toggle row in the Custom panel.  Reflection-based get/set via
        // System.Reflection FieldInfo against PresetValues.  Order in
        // this list = order in the UI; group with section breaks via
        // _customCategories below.

        private enum CustomFieldKind { Float, Int, Bool }

        private struct CustomFieldDef
        {
            public string Category;
            public string FieldName;     // matches PresetValues field name (reflection)
            public string Label;
            public string Description;
            public CustomFieldKind Kind;
            public float Min, Max, Step; // ignored for Bool
            public string Format;        // float display format, e.g. "0.00"
        }

        private static readonly CustomFieldDef[] _customFields = new[]
        {
            // ── Movement ─────────────────────────────────────────────
            F("Movement", "TurnAccelerationBase",          "TURN ACCEL BASE",          "Base turning acceleration.",                                            0f, 10f, 0.05f),
            F("Movement", "TurnBrakeAccelerationBase",     "TURN BRAKE ACCEL BASE",    "Counter-turn braking strength.",                                        0f, 20f, 0.1f),
            F("Movement", "TurnMaxSpeedBase",              "TURN MAX SPEED BASE",      "Cap on how fast the body can rotate.",                                  0f,  5f, 0.05f),
            F("Movement", "TurnAccelerationScaling",       "TURN ACCEL SCALING",       "How much turn-accel drops as linear speed grows.",                      0f,  2f, 0.01f),
            F("Movement", "TurnBrakeAccelerationScaling",  "TURN BRAKE SCALING",       "How much turn-brake drops as linear speed grows.",                      0f,  2f, 0.01f),
            F("Movement", "TurnMaxSpeedScaling",           "TURN MAX SPEED SCALING",   "How much turn-cap drops as linear speed grows.",                        0f,  1f, 0.01f),
            F("Movement", "TurnDrag",                      "TURN DRAG",                "Angular-velocity damping when not steering.",                           0f, 10f, 0.1f),
            F("Movement", "ForwardsAccelerationBase",      "FWD ACCEL BASE",           "Base forward acceleration.",                                            0f, 15f, 0.1f),
            F("Movement", "ForwardsSprintAccelerationBase","FWD SPRINT ACCEL BASE",    "Sprint forward acceleration.",                                          0f, 15f, 0.1f),
            F("Movement", "ForwardsAccelerationMin",       "FWD ACCEL MIN",            "Floor for forward accel after speed scaling.",                          0f, 10f, 0.1f),
            F("Movement", "ForwardsSprintAccelerationMin", "FWD SPRINT ACCEL MIN",     "Floor for forward sprint accel after speed scaling.",                   0f, 10f, 0.1f),
            F("Movement", "ForwardsAccelerationScaling",   "FWD ACCEL SCALING",        "How fast forward accel drops with speed.",                              0f,  5f, 0.05f),
            F("Movement", "ForwardsSprintAccelerationScaling","FWD SPRINT ACCEL SCALING","How fast sprint accel drops with speed.",                             0f,  5f, 0.05f),
            F("Movement", "BackwardsAccelerationBase",     "BACK ACCEL BASE",          "Base backward acceleration.",                                           0f, 15f, 0.1f),
            F("Movement", "BackwardsSprintAccelerationBase","BACK SPRINT ACCEL BASE",  "Sprint backward acceleration.",                                         0f, 15f, 0.1f),
            F("Movement", "BackwardsAccelerationMin",      "BACK ACCEL MIN",           "Floor for back accel after speed scaling.",                             0f, 10f, 0.1f),
            F("Movement", "BackwardsSprintAccelerationMin","BACK SPRINT ACCEL MIN",    "Floor for back sprint accel after speed scaling.",                      0f, 10f, 0.1f),
            F("Movement", "BackwardsAccelerationScaling",  "BACK ACCEL SCALING",       "How fast back accel drops with speed.",                                 0f,  5f, 0.05f),
            F("Movement", "BackwardsSprintAccelerationScaling","BACK SPRINT ACCEL SCALING","How fast back sprint accel drops with speed.",                      0f,  5f, 0.05f),
            F("Movement", "MaxForwardsSpeed",              "MAX FWD SPEED",            "Forward speed cap.",                                                    0f, 15f, 0.1f),
            F("Movement", "MaxForwardsSprintSpeed",        "MAX FWD SPRINT",           "Sprint forward cap.",                                                   0f, 15f, 0.1f),
            F("Movement", "MaxBackwardsSpeed",             "MAX BACK SPEED",           "Backward speed cap.",                                                   0f, 15f, 0.1f),
            F("Movement", "MaxBackwardsSprintSpeed",       "MAX BACK SPRINT",          "Sprint backward cap.",                                                  0f, 15f, 0.1f),
            F("Movement", "AngularForceMultiplier",        "ANGULAR FORCE MUL",        "Velocity-lean torque multiplier (carve depth).",                        0f, 15f, 0.1f),
            F("Movement", "SlideTurnMultiplier",           "SLIDE TURN MUL",           "Turn-rate multiplier while sliding.",                                   0f,  5f, 0.05f),
            F("Movement", "StopDrag",                      "STOP DRAG",                "Linear drag when neither moving nor sprinting.",                        0f, 10f, 0.05f),
            F("Movement", "SlideDrag",                     "SLIDE DRAG",               "Linear drag while sliding.",                                            0f,  2f, 0.01f),
            F("Movement", "BalanceRecoveryTime",           "BALANCE RECOVERY",         "Seconds to recover from a wobble (lower = stickier).",                  0f, 10f, 0.1f),
            F("Movement", "PostSlideTurnTime",             "POST-SLIDE TURN TIME",     "How long the post-slide turn boost lasts.",                             0f,  2f, 0.05f),
            F("Movement", "PostSlideTurnMax",              "POST-SLIDE TURN MAX",      "Cap on post-slide turn speed.",                                         0f,  5f, 0.05f),
            F("Movement", "PostSlideTurnAcceleration",     "POST-SLIDE TURN ACCEL",    "Post-slide turn accel.",                                                0f, 10f, 0.1f),
            F("Movement", "PostSlideBrakeAcceleration",    "POST-SLIDE BRAKE ACCEL",   "Post-slide counter-turn brake.",                                        0f, 20f, 0.1f),
            // ── Stamina ──────────────────────────────────────────────
            F("Stamina",  "StaminaRegenerationRate",       "STAMINA REGEN",            "Stamina regenerated per second.",                                       0f, 30f, 0.1f),
            F("Stamina",  "SprintStaminaDrainRate",        "SPRINT DRAIN",             "Stamina drained per second while sprinting.",                           0f,  5f, 0.05f),
            F("Stamina",  "SprintStaminaDrainRateOffset",  "SPRINT DRAIN OFFSET",      "Recovery offset added back every other physics tick.",                  0f,  2f, 0.01f),
            F("Stamina",  "JumpStaminaDrain",              "JUMP DRAIN",               "Stamina cost per jump.",                                                0f,  1f, 0.005f, "0.000"),
            // ── Stick ────────────────────────────────────────────────
            B("Stick",    "DisableStickCollision",         "DISABLE STICK COLLISION",  "Stored on preset but currently NOT applied (see code comment)."),
            B("Stick",    "DisableShaftCollision",         "DISABLE SHAFT COLLISION",  "Stored on preset but currently NOT applied (see code comment)."),
            B("Stick",    "EnableMidStickCollider",        "ENABLE MID-STICK COLLIDER","Stored on preset but currently NOT applied (see code comment)."),
            F("Stick",    "StickMass",                     "STICK MASS",               "Rigidbody mass of your stick.",                                         0f,  5f, 0.05f),
            F("Stick",    "StickOnPuckInverseMass",        "STICK-ON-PUCK INV MASS",   "Effective inverse-mass of your stick while it's touching a puck (lower = heavier stick during contact = puck bounces off harder).  0 disables the override.",           0f,  2f, 0.01f),
            B("Stick",    "AlterStickPositionerOutput",    "ALTER POSITIONER OUTPUT",  "Whether the StickPositioner output limits should be overridden."),
            F("Stick",    "ShaftHandleProportionalGain",   "SHAFT P-GAIN",             "PID proportional gain on the shaft handle.",                            0f, 2000f, 25f, "0"),
            F("Stick",    "StickPositionerOutputMax",      "POSITIONER OUTPUT MAX",    "Cap on the stick-positioner PID output.",                               0f, 3000f, 50f, "0"),
            B("Stick",    "EnableStickSpeedDecay",         "ENABLE SPEED DECAY",       "If on, fast stick swings auto-cap the positioner output."),
            I("Stick",    "StickSpeedDecaySpan",           "SPEED DECAY SPAN",         "Smoothing window in physics ticks.",                                    1, 200, 1),
            F("Stick",    "StickSpeedDecayLimit",          "SPEED DECAY LIMIT",        "Avg speed (m/s) above which the cap kicks in.",                         0f, 50f, 0.5f),
            F("Stick",    "StickSpeedDecayRate",           "SPEED DECAY RATE",         "How much to clamp per unit over the limit.",                            0f, 20f, 0.25f),
            F("Stick",    "StickSpeedDecayMin",            "SPEED DECAY FLOOR",        "Minimum output the decay branch will clamp DOWN to.",                   0f, 1000f, 25f, "0"),
            F("Stick",    "SoftCollisionForce",            "SOFT COLLISION FORCE",     "Push-out force when the stick hits the boards.",                        0f, 50f, 0.5f),
            F("Stick",    "BladeTargetFocusPointOffsetY",  "BLADE FOCUS Y-OFFSET",     "Vertical offset of the blade-target focus point.",                     -1f,  1f, 0.01f),
            // ── Puck ─────────────────────────────────────────────────
            F("Puck",     "PuckMaxSpeed",                  "PUCK MAX SPEED",           "Hard cap on the puck's velocity.",                                      0f, 100f, 0.5f),
            F("Puck",     "PuckScale",                     "PUCK SCALE",               "Uniform size of your puck (1.0 = vanilla). Multiplies the per-axis values below.", 0.5f, 1.5f, 0.01f),
            F("Puck",     "PuckScaleX",                    "PUCK SCALE X",             "Per-axis width scale (left/right). Multiplied by PUCK SCALE.",            0.5f, 1.5f, 0.01f),
            F("Puck",     "PuckScaleY",                    "PUCK SCALE Y",             "Per-axis height scale (thickness). Multiplied by PUCK SCALE.",            0.5f, 1.5f, 0.01f),
            F("Puck",     "PuckScaleZ",                    "PUCK SCALE Z",             "Per-axis length scale (front/back). Multiplied by PUCK SCALE.",           0.5f, 1.5f, 0.01f),
            F("Puck",     "PuckDrag",                      "PUCK DRAG",                "Linear drag (base).",                                                   0f,  2f, 0.01f),
            F("Puck",     "PuckMass",                      "PUCK MASS",                "Rigidbody mass of your puck (2.5 = curling stone).",                    0f,  3f, 0.005f, "0.000"),
            F("Puck",     "PuckStickTensorX",              "STICK TENSOR X",           "Inertia tensor for puck-on-stick contact (X axis).",                    0f, 0.05f, 0.0005f, "0.0000"),
            F("Puck",     "PuckStickTensorY",              "STICK TENSOR Y",           "Inertia tensor for puck-on-stick contact (Y axis).",                    0f, 0.05f, 0.0005f, "0.0000"),
            F("Puck",     "PuckStickTensorZ",              "STICK TENSOR Z",           "Inertia tensor for puck-on-stick contact (Z axis).",                    0f, 0.05f, 0.0005f, "0.0000"),
            B("Puck",     "PuckDragSpeedDependence",       "SPEED-DEPENDENT DRAG",     "If on, drag grows cubically when puck speed exceeds NOMINAL SPEED."),
            F("Puck",     "PuckNominalSpeed",              "PUCK NOMINAL SPEED",       "Reference speed where the cubic-drag curve crosses base drag.",         0f, 50f, 0.5f),
            F("Puck",     "PuckDragFactor",                "PUCK DRAG FACTOR",         "Strength of the cubic drag term above NOMINAL SPEED.",                  0f, 0.01f, 0.0001f, "0.0000"),
            B("Puck",     "EnablePuckThroughGroin",        "PUCK THROUGH GROIN",       "Puck phases through your groin collider. Skater-only."),
            // ── Goalie ───────────────────────────────────────────────
            // Movement caps + positioner-output applied ONLY when the
            // player is in the Goalie role.  Skater fields above don't
            // apply to goalies' movement (the reference mod branches at
            // Movement.Start / StickPositioner.FixedUpdate on Role).
            F("Goalie",   "GoalieMaxForwardsSpeed",        "GOALIE MAX FWD SPEED",     "Forward speed cap when wielder is a Goalie.",                           0f, 15f, 0.1f),
            F("Goalie",   "GoalieMaxForwardsSprintSpeed",  "GOALIE MAX FWD SPRINT",    "Sprint forward cap for a Goalie.",                                      0f, 15f, 0.1f),
            F("Goalie",   "GoalieMaxBackwardsSpeed",       "GOALIE MAX BACK SPEED",    "Backward speed cap for a Goalie.",                                      0f, 15f, 0.1f),
            F("Goalie",   "GoalieMaxBackwardsSprintSpeed", "GOALIE MAX BACK SPRINT",   "Sprint backward cap for a Goalie.",                                     0f, 15f, 0.1f),
            F("Goalie",   "GoalieTurnMaxSpeed",            "GOALIE TURN MAX SPEED",    "Cap on Goalie rotation speed.",                                         0f,  5f, 0.05f),
            F("Goalie",   "GoalieTurnAcceleration",        "GOALIE TURN ACCEL",        "Goalie turn acceleration.",                                             0f, 10f, 0.05f),
            F("Goalie",   "GoalieTurnBrakeAcceleration",   "GOALIE TURN BRAKE",        "Goalie counter-turn brake (static).",                                   0f, 20f, 0.1f),
            F("Goalie",   "GoalieTurnDrag",                "GOALIE TURN DRAG",         "Goalie angular-velocity damping.",                                      0f, 10f, 0.1f),
            F("Goalie",   "GoaliePositionerOutputMax",     "GOALIE POSITIONER OUT MAX","Stick-positioner PID output cap for goalies (replaces POSITIONER OUTPUT MAX in that role).", 0f, 3000f, 50f, "0"),
        };

        private static CustomFieldDef F(string cat, string field, string label, string desc, float min, float max, float step, string fmt = "0.00") =>
            new CustomFieldDef { Category = cat, FieldName = field, Label = label, Description = desc, Kind = CustomFieldKind.Float, Min = min, Max = max, Step = step, Format = fmt };

        private static CustomFieldDef I(string cat, string field, string label, string desc, int min, int max, int step) =>
            new CustomFieldDef { Category = cat, FieldName = field, Label = label, Description = desc, Kind = CustomFieldKind.Int, Min = min, Max = max, Step = step, Format = "0" };

        private static CustomFieldDef B(string cat, string field, string label, string desc) =>
            new CustomFieldDef { Category = cat, FieldName = field, Label = label, Description = desc, Kind = CustomFieldKind.Bool };

        // Active "view" PresetValues — what the rows display.  When the
        // user is on Custom, this is Config.CustomValues (read AND write).
        // For Vanilla / Ponce / PHL it's the matching baked constant (or
        // null for Vanilla, in which case rows display "—").
        private PresetValues GetActiveDisplayValues()
        {
            switch (_presetUI)
            {
                case ConfigPreset.Custom: return OWPKeybindManager.GetOrCreateCustomValues();
                case ConfigPreset.Ponce:  return ConfigPresets.Ponce;
                case ConfigPreset.PHL:    return ConfigPresets.PHL;
                default:                  return null; // Vanilla — display dashes
            }
        }

        private void RebuildCustomFieldsSection()
        {
            if (_customFieldsSectionVE == null) return;
            _customFieldsSectionVE.Clear();

            // Per-field rows are heavy (dozens of stepper rows) and were
            // visual noise on non-Custom presets where they were read-only
            // anyway.  Now they're only built when the active preset is
            // Custom; non-Custom presets just show a small hint banner.
            // Rebuilds on every preset change via the dropdown setter, so
            // selecting Custom from the dropdown reveals the rows.
            if (_presetUI != ConfigPreset.Custom)
            {
                var hint = new UITK.Label("Select CUSTOM above to view & edit per-field values.");
                hint.style.fontSize = 11;
                hint.style.color = TextDim;
                hint.style.unityFontStyleAndWeight = FontStyle.Bold;
                hint.style.letterSpacing = 1;
                hint.style.marginTop = 4; hint.style.marginBottom = 8;
                ForceUIFont(hint);
                _customFieldsSectionVE.Add(hint);
                return;
            }

            var banner = new UITK.Label("EDITING CUSTOM PRESET. Changes save and push to server live.");
            banner.style.fontSize = 11;
            banner.style.color = Accent;
            banner.style.unityFontStyleAndWeight = FontStyle.Bold;
            banner.style.letterSpacing = 1;
            banner.style.marginTop = 4; banner.style.marginBottom = 8;
            ForceUIFont(banner);
            _customFieldsSectionVE.Add(banner);

            // Save / load slots live above the per-field rows: load a
            // built-in starter or one of your saved configs into the
            // editable values below, or save the current values under a
            // name to switch back to later.
            _customFieldsSectionVE.Add(BuildSavedConfigsSection());

            string currentCategory = null;
            foreach (var def in _customFields)
            {
                if (def.Category != currentCategory)
                {
                    currentCategory = def.Category;
                    _customFieldsSectionVE.Add(MakeSectionHeader(currentCategory.ToUpperInvariant()));
                }
                _customFieldsSectionVE.Add(BuildCustomFieldRow(def, editable: true));
            }
        }

        // ── Saved Custom configs (named save slots) ────────────────────

        /// <summary>
        /// The save / load block shown at the top of the Custom panel:
        /// built-in starters (LOAD only), the player's saved slots
        /// (LOAD + DELETE), and a "SAVE CURRENT AS" name field.  Only ever
        /// built while the active preset is Custom (called from
        /// <see cref="RebuildCustomFieldsSection"/>), so loading / saving
        /// always targets the live editable values.
        /// </summary>
        private UITK.VisualElement BuildSavedConfigsSection()
        {
            var wrap = new UITK.VisualElement();
            wrap.style.marginBottom = 10;

            wrap.Add(MakeSectionHeader("SAVED CONFIGS",
                "Load a built-in starter or one of your saved configs into the editable "
              + "values below, or save the current values under a name to switch back to later."));

            // Built-in starters — LOAD only (can't be deleted; always present).
            foreach (var preset in ConfigPresets.BuiltInPresets)
                wrap.Add(BuildSavedConfigRow(preset.Name, preset.Values, builtIn: true));

            // User-saved slots — LOAD + DELETE.
            var saved = OWPKeybindManager.SavedCustomConfigs;
            int shown = 0;
            foreach (var slot in saved)
            {
                if (slot == null || string.IsNullOrEmpty(slot.Name)) continue;
                wrap.Add(BuildSavedConfigRow(slot.Name, slot.Values, builtIn: false));
                shown++;
            }
            if (shown == 0)
            {
                var none = new UITK.Label("No saved configs yet — tune the values below, then save them with a name.");
                none.style.fontSize = 10;
                none.style.color = TextDim;
                none.style.marginTop = 2; none.style.marginBottom = 4; none.style.marginLeft = 2;
                none.style.whiteSpace = UITK.WhiteSpace.Normal;
                ForceUIFont(none);
                wrap.Add(none);
            }

            // SAVE CURRENT AS [name] [SAVE]
            var saveRow = new UITK.VisualElement();
            saveRow.style.flexDirection = UITK.FlexDirection.Row;
            saveRow.style.alignItems = UITK.Align.Center;
            saveRow.style.marginTop = 6;

            var saveLabel = new UITK.Label("SAVE CURRENT AS");
            saveLabel.style.fontSize = 11;
            saveLabel.style.color = TextMuted;
            saveLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            saveLabel.style.letterSpacing = 1;
            saveLabel.style.marginRight = 8;
            saveLabel.style.flexShrink = 0;
            ForceUIFont(saveLabel);
            saveRow.Add(saveLabel);

            var nameField = new UITK.TextField();
            nameField.style.flexGrow = 1; nameField.style.flexShrink = 1; nameField.style.minWidth = 0;
            nameField.style.height = 28;
            nameField.style.fontSize = 12;
            nameField.style.marginRight = 8;
            nameField.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
            ForceUIFont(nameField);
            var innerName = nameField.Q(className: "unity-text-element");
            if (innerName != null)
            {
                innerName.style.color = TextPrimary;
                innerName.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
            }
            saveRow.Add(nameField);

            var saveBtn = new UITK.Button() { text = "SAVE" };
            StyleSlotButton(saveBtn, destructive: false);
            void DoSave()
            {
                string nm = nameField.value;
                if (string.IsNullOrWhiteSpace(nm)) return;
                OWPKeybindManager.SaveCurrentCustomAs(nm);
                ScheduleCustomFieldsRebuild();
            }
            saveBtn.clicked += DoSave;
            // Enter in the name field commits the save too.
            nameField.RegisterCallback<UITK.KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    DoSave();
                    evt.StopPropagation();
                }
            });
            saveRow.Add(saveBtn);

            wrap.Add(saveRow);
            return wrap;
        }

        /// <summary>
        /// One saved-config / starter row: name on the left, LOAD (and,
        /// for user slots, DELETE) on the right.  LOAD copies a deep clone
        /// of <paramref name="values"/> into the live Custom values, pushes
        /// to the server, and rebuilds the panel so the sliders below
        /// reflect the loaded config.
        /// </summary>
        private UITK.VisualElement BuildSavedConfigRow(string name, PresetValues values, bool builtIn)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 10;
            row.style.paddingTop = 6; row.style.paddingBottom = 6;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 12;

            var title = new UITK.Label(name);
            title.style.fontSize = 12;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 1;
            title.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            title.style.overflow = UITK.Overflow.Hidden;
            ForceUIFont(title);
            textCol.Add(title);

            if (builtIn)
            {
                var tag = new UITK.Label("BUILT-IN STARTER");
                tag.style.fontSize = 9;
                tag.style.color = TextDim;
                tag.style.letterSpacing = 1;
                tag.style.marginTop = 1;
                ForceUIFont(tag);
                textCol.Add(tag);
            }
            row.Add(textCol);

            var loadBtn = new UITK.Button() { text = "LOAD" };
            StyleSlotButton(loadBtn, destructive: false);
            loadBtn.clicked += () => LoadCustomFromValues(values);
            row.Add(loadBtn);

            if (!builtIn)
            {
                var delBtn = new UITK.Button() { text = "DEL" };
                StyleSlotButton(delBtn, destructive: true);
                delBtn.style.marginLeft = 6;
                delBtn.clicked += () =>
                {
                    OWPKeybindManager.DeleteSavedCustom(name);
                    RebuildCustomFieldsSection();
                };
                row.Add(delBtn);
            }

            return row;
        }

        /// <summary>
        /// Copy <paramref name="src"/> into the live Custom values, persist,
        /// push to the server (hot-applied while on Custom), and rebuild the
        /// Custom panel so the sliders show the loaded values.
        /// </summary>
        private void LoadCustomFromValues(PresetValues src)
        {
            var loaded = OWPKeybindManager.LoadCustomValues(src);
            try { OpenWorldNetworkSync.SendCustomConfigToServer(loaded); }
            catch (Exception ex) { Debug.LogWarning("[OWP] CustomConfig push on load failed: " + ex.Message); }
            ScheduleCustomFieldsRebuild();
        }

        // Rebuild the Custom panel a beat later instead of synchronously, so a
        // button that triggered the rebuild (LOAD / SAVE) isn't torn out from
        // under its own click flash.  LOAD used to rebuild immediately, which
        // destroyed the button mid-flash — so it "didn't click the same" as a
        // SAVE with an empty name field (that path returns early and never
        // rebuilds, letting its flash play fully).  Deferring past the ~120ms
        // flash window makes every click feel identical.  Scheduled on the
        // section container, which persists across rebuilds (Rebuild only
        // Clears its children), so the callback still fires.
        private void ScheduleCustomFieldsRebuild()
        {
            var host = _customFieldsSectionVE;
            if (host == null) { RebuildCustomFieldsSection(); return; }
            host.schedule.Execute(RebuildCustomFieldsSection).StartingIn(140);
        }

        // Shared styling for the small pill buttons on saved-config rows
        // (LOAD / SAVE / DEL).  Matches the rest of the menu's buttons: a
        // NEUTRAL base fill so the press flash — which always lerps the base
        // toward Accent — is actually visible.  The first version tinted the
        // base accent/danger, which washed the flash out and made these feel
        // "dead" next to the other buttons.  Destructive (DEL) reuses the
        // bind-remove "X" chips' danger hover so it behaves like the menu's
        // other destructive buttons.
        private void StyleSlotButton(UITK.Button b, bool destructive)
        {
            // Match the +/- stepper buttons that sit right below in this same
            // section: flat ButtonBg fill, NO border, BTN_RADIUS corners,
            // AddButtonFlash.  Earlier versions used a pill shape + a
            // permanent accent/danger border, which is why they stood out
            // from every other button in the menu.
            b.style.height = 30;
            b.style.minWidth = 56;
            b.style.paddingLeft = 14; b.style.paddingRight = 14;
            b.style.paddingTop = 0;   b.style.paddingBottom = 0;
            b.style.flexShrink = 0;
            b.style.fontSize = 12;
            b.style.letterSpacing = 1;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            b.style.borderTopLeftRadius = BTN_RADIUS; b.style.borderTopRightRadius = BTN_RADIUS;
            b.style.borderBottomLeftRadius = BTN_RADIUS; b.style.borderBottomRightRadius = BTN_RADIUS;
            SetBorderWidth(b, 0f);
            b.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            b.style.color = TextPrimary;
            ForceUIFont(b);

            if (destructive)
            {
                // Same neutral base as everything else; flips red only on
                // hover so it still reads as destructive (the bind-remove "X"
                // chips signal the same way).
                b.RegisterCallback<UITK.PointerEnterEvent>(_ =>
                {
                    b.style.backgroundColor = new UITK.StyleColor(Danger);
                    b.style.color = TextPrimary;
                });
                b.RegisterCallback<UITK.PointerLeaveEvent>(_ =>
                {
                    b.style.backgroundColor = new UITK.StyleColor(ButtonBg);
                    b.style.color = TextPrimary;
                });
            }
            else
            {
                // AddButtonFlash reads the ButtonBg base, so the hover/press
                // flash toward Accent reads exactly like the steppers.
                AddButtonFlash(b);
            }
        }

        /// <summary>
        /// One row for one custom-config field.  Steppers for floats / ints,
        /// toggle pill for bools.  When <paramref name="editable"/> is false
        /// the controls are still rendered (so the user can see the active
        /// preset's value) but greyed and unresponsive.
        /// </summary>
        private UITK.VisualElement BuildCustomFieldRow(CustomFieldDef def, bool editable)
        {
            var values = GetActiveDisplayValues();
            var field = values != null
                ? typeof(PresetValues).GetField(def.FieldName,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                : null;

            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 14;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 12;

            var title = new UITK.Label(def.Label);
            title.style.fontSize = 12;
            title.style.color = editable ? TextPrimary : TextMuted;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 1;
            ForceUIFont(title);
            textCol.Add(title);

            var desc = new UITK.Label(def.Description);
            desc.style.fontSize = 10;
            desc.style.color = TextDim;
            desc.style.marginTop = 1;
            desc.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(desc);
            textCol.Add(desc);

            row.Add(textCol);

            if (def.Kind == CustomFieldKind.Bool)
            {
                var pill = new UITK.Button();
                pill.style.height = 28; pill.style.minWidth = 64; pill.style.maxWidth = 64;
                pill.style.paddingLeft = 0; pill.style.paddingRight = 0;
                pill.style.paddingTop = 0; pill.style.paddingBottom = 0;
                pill.style.marginLeft = 8;
                pill.style.borderTopLeftRadius = 14; pill.style.borderTopRightRadius = 14;
                pill.style.borderBottomLeftRadius = 14; pill.style.borderBottomRightRadius = 14;
                SetBorderWidth(pill, 1f);
                pill.style.unityFontStyleAndWeight = FontStyle.Bold;
                pill.style.fontSize = 11;
                pill.style.letterSpacing = 1;
                pill.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                pill.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                ForceUIFont(pill);

                void RefreshPill()
                {
                    bool v = field != null && (bool)field.GetValue(values);
                    pill.text = field == null ? "-" : (v ? "ON" : "OFF");
                    pill.style.backgroundColor = new UITK.StyleColor(v && editable ? AccentDim : ButtonBg);
                    pill.style.color = editable ? (v ? TextPrimary : TextMuted) : TextDim;
                    SetBorderColor(pill, v && editable ? Accent : PanelBorder);
                }
                RefreshPill();

                if (editable && field != null)
                {
                    pill.clicked += () =>
                    {
                        bool cur = (bool)field.GetValue(values);
                        field.SetValue(values, !cur);
                        OnCustomValueEdited();
                        RefreshPill();
                    };
                }
                row.Add(pill);
            }
            else
            {
                // Numeric stepper: [-]  [value]  [+]
                var stepper = new UITK.VisualElement();
                stepper.style.flexDirection = UITK.FlexDirection.Row;
                stepper.style.alignItems = UITK.Align.Center;
                stepper.style.justifyContent = UITK.Justify.FlexEnd;
                stepper.style.flexShrink = 0;

                UITK.Button MakeBtn(string txt)
                {
                    var b = new UITK.Button() { text = txt };
                    b.style.width = 30; b.style.height = 28;
                    b.style.minWidth = 30; b.style.maxWidth = 30;
                    b.style.paddingLeft = 0; b.style.paddingRight = 0;
                    b.style.paddingTop = 0; b.style.paddingBottom = 0;
                    b.style.fontSize = 16;
                    b.style.unityFontStyleAndWeight = FontStyle.Bold;
                    b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                    b.style.borderTopLeftRadius = BTN_RADIUS; b.style.borderTopRightRadius = BTN_RADIUS;
                    b.style.borderBottomLeftRadius = BTN_RADIUS; b.style.borderBottomRightRadius = BTN_RADIUS;
                    SetBorderWidth(b, 0f);
                    b.style.backgroundColor = new UITK.StyleColor(editable ? ButtonBg : TabInactiveBg);
                    b.style.color = editable ? TextPrimary : TextDim;
                    ForceUIFont(b);
                    if (editable) AddButtonFlash(b);
                    return b;
                }

                var minus = MakeBtn("-");
                var plus  = MakeBtn("+");

                // Editable text field instead of a read-only label so users
                // can type values directly.  Commits on Enter or focus-out;
                // SetFloat clamps to the field's [Min, Max] so an out-of-range
                // typed value snaps back on display.
                var valueField = new UITK.TextField();
                valueField.style.minWidth = 84; valueField.style.maxWidth = 84;
                valueField.style.height = 28;
                valueField.style.fontSize = 12;
                valueField.style.color = editable ? Accent : TextDim;
                valueField.style.unityFontStyleAndWeight = FontStyle.Bold;
                valueField.style.letterSpacing = 1;
                valueField.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                valueField.style.marginLeft = 6; valueField.style.marginRight = 6;
                valueField.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
                valueField.isReadOnly = !editable;
                valueField.selectAllOnFocus = true;
                ForceUIFont(valueField);
                // The inner TextElement holds the actual text colour /
                // alignment in UITK 1.x — style on the outer field alone
                // doesn't reach the rendered glyphs in every Unity build.
                var inner = valueField.Q(className: "unity-text-element");
                if (inner != null)
                {
                    inner.style.color = editable ? Accent : TextDim;
                    inner.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                    inner.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
                }

                float GetFloat()
                {
                    if (field == null) return 0f;
                    if (def.Kind == CustomFieldKind.Int) return (int)field.GetValue(values);
                    return (float)field.GetValue(values);
                }
                void SetFloat(float v)
                {
                    v = Mathf.Clamp(v, def.Min, def.Max);
                    if (def.Kind == CustomFieldKind.Int)
                        field.SetValue(values, Mathf.RoundToInt(v));
                    else
                        field.SetValue(values, v);
                    OnCustomValueEdited();
                }
                void Refresh()
                {
                    string text;
                    if (field == null)
                    {
                        text = "-";
                    }
                    else
                    {
                        float v = GetFloat();
                        text = v.ToString(def.Format, System.Globalization.CultureInfo.InvariantCulture);
                    }
                    // SetValueWithoutNotify so this doesn't recurse into the
                    // change callback when stepper buttons drive the value.
                    valueField.SetValueWithoutNotify(text);
                }
                Refresh();

                if (editable && field != null)
                {
                    minus.clicked += () =>
                    {
                        float raw = GetFloat() - def.Step;
                        float snapped = Mathf.Round(raw / def.Step) * def.Step;
                        SetFloat(snapped);
                        Refresh();
                    };
                    plus.clicked += () =>
                    {
                        float raw = GetFloat() + def.Step;
                        float snapped = Mathf.Round(raw / def.Step) * def.Step;
                        SetFloat(snapped);
                        Refresh();
                    };

                    void CommitTyped()
                    {
                        string raw = valueField.value;
                        if (float.TryParse(raw,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out float parsed))
                        {
                            SetFloat(parsed);
                        }
                        // Always refresh: a parse failure (or an in-range
                        // typed value that needed format normalisation) both
                        // need the display reset to the canonical form.
                        Refresh();
                    }

                    valueField.RegisterCallback<UITK.FocusOutEvent>(_ => CommitTyped());
                    valueField.RegisterCallback<UITK.KeyDownEvent>(evt =>
                    {
                        if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                        {
                            CommitTyped();
                            valueField.Blur();
                            evt.StopPropagation();
                        }
                        else if (evt.keyCode == KeyCode.Escape)
                        {
                            // Revert: re-display the underlying value
                            // without committing the in-progress text.
                            Refresh();
                            valueField.Blur();
                            evt.StopPropagation();
                        }
                    });
                }

                stepper.Add(minus);
                stepper.Add(valueField);
                stepper.Add(plus);
                row.Add(stepper);
            }

            return row;
        }

        /// <summary>
        /// Called from every Custom slider / toggle change.  Persists the
        /// keybind config to disk and pushes the full bundle to the server
        /// so the patches pick up the new values on the next FixedUpdate
        /// tick (and immediately for the body / stick / puck one-shot fields
        /// via PerPlayerConfigManager.SetCustomValues).
        /// </summary>
        private void OnCustomValueEdited()
        {
            OWPKeybindManager.SaveConfig();
            try { OpenWorldNetworkSync.SendCustomConfigToServer(OWPKeybindManager.GetOrCreateCustomValues()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] CustomConfig push on edit failed: " + ex.Message); }
        }

        /// <summary>
        /// Three-option preset dropdown: label + description on the left,
        /// Vanilla / Ponce / PHL chips on the right.  Built as three styled
        /// buttons rather than a UITK <c>DropdownField</c> because that
        /// control's default stylesheet doesn't load in the mod context (same
        /// reason BuildSliderRow used buttons instead of <c>Slider</c>).
        /// Only the click path fires <paramref name="setter"/>; rebuilding
        /// the row from saved state never spuriously pushes a /owp_config to
        /// the server.
        /// </summary>
        private UITK.VisualElement BuildPresetDropdownRow(string label, string description,
            System.Func<ConfigPreset> getter, System.Action<ConfigPreset> setter)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 8;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 14;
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

            var chips = new UITK.VisualElement();
            chips.style.flexDirection = UITK.FlexDirection.Row;
            chips.style.alignItems = UITK.Align.Center;
            chips.style.justifyContent = UITK.Justify.FlexEnd;
            chips.style.flexShrink = 0;

            var buttons = new Dictionary<ConfigPreset, UITK.Button>();

            UITK.Button MakeChip(ConfigPreset preset, string text)
            {
                var b = new UITK.Button() { text = text };
                b.style.height = 32;
                b.style.minWidth = 72;
                b.style.paddingLeft = 12; b.style.paddingRight = 12;
                b.style.paddingTop = 0;   b.style.paddingBottom = 0;
                b.style.marginLeft = 6;
                b.style.fontSize = 12;
                b.style.letterSpacing = 2;
                b.style.unityFontStyleAndWeight = FontStyle.Bold;
                b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                b.style.borderTopLeftRadius = 16; b.style.borderTopRightRadius = 16;
                b.style.borderBottomLeftRadius = 16; b.style.borderBottomRightRadius = 16;
                SetBorderWidth(b, 1f);
                ForceUIFont(b);
                AddButtonFlash(b);
                b.clicked += () =>
                {
                    // Skip the setter (which sends a /owp_config) if nothing
                    // changed — clicking the already-selected chip shouldn't
                    // chatter on the wire.
                    if (getter() == preset) return;
                    setter(preset);
                    RefreshChipStyles();
                };
                buttons[preset] = b;
                return b;
            }

            // Local helper that re-paints every chip according to the current
            // selection.  Closes over `buttons` and `getter`.
            void RefreshChipStyles()
            {
                ConfigPreset active = getter();
                foreach (var kvp in buttons)
                {
                    bool on = kvp.Key == active;
                    kvp.Value.style.backgroundColor = new UITK.StyleColor(on ? AccentDim : ButtonBg);
                    kvp.Value.style.color = on ? TextPrimary : TextMuted;
                    SetBorderColor(kvp.Value, on ? Accent : PanelBorder);
                }
            }

            chips.Add(MakeChip(ConfigPreset.Vanilla, "VANILLA"));
            chips.Add(MakeChip(ConfigPreset.Ponce,   "PONCE"));
            chips.Add(MakeChip(ConfigPreset.PHL,     "PHL"));
            chips.Add(MakeChip(ConfigPreset.Custom,  "CUSTOM"));

            RefreshChipStyles();

            row.Add(chips);
            return row;
        }

        // ── Day/night lighting ───────────────────────────────────────────
        // Container for the manual time-of-day slider, shown only while the
        // MANUAL source is selected.  Rebuilt on every source change.
        private UITK.VisualElement _dayNightSliderVE;

        // Persist the source and push it to the live cycle (if the open world
        // is up) so the sky updates the instant the chip is tapped; then show
        // or hide the manual slider to match.
        private void SetLightingSource(DayNightSource src)
        {
            OWPKeybindManager.Config.LightingSource = src;
            OWPKeybindManager.SaveConfig();
            DayNightCycle.Active?.RefreshFromConfig();
            RebuildDayNightSlider();
        }

        // (Re)populate the manual-time slider container: a 0–24h scrubber when
        // MANUAL is active, empty otherwise.  Dragging applies live so the sun
        // visibly sweeps; commit persists to disk.
        private void RebuildDayNightSlider()
        {
            if (_dayNightSliderVE == null) return;
            _dayNightSliderVE.Clear();
            if (OWPKeybindManager.Config.LightingSource != DayNightSource.Manual)
                return;

            _dayNightSliderVE.Add(BuildSliderRow(
                "TIME OF DAY",
                "Scrub the sun across the sky — left is midnight, middle is "
              + "noon, right is the next midnight.",
                min: 0f, max: 24f, valueFormat: "0.0",
                getter: () => OWPKeybindManager.Config.ManualHour,
                liveSetter: v =>
                {
                    // Live: update the value + sweep the sun as you drag, but
                    // don't hit disk every pixel.
                    OWPKeybindManager.Config.ManualHour = v;
                    DayNightCycle.Active?.RefreshFromConfig();
                },
                commitSetter: v =>
                {
                    OWPKeybindManager.Config.ManualHour = v;
                    DayNightCycle.Active?.RefreshFromConfig();
                    OWPKeybindManager.SaveConfig();
                },
                valueFormatter: DayNightCycle.FormatHour));
        }

        // ── Generic chip-choice row ──────────────────────────────────────
        // Same visual language as BuildPresetDropdownRow (label + description
        // on the left, a row of pill chips on the right; the active one is
        // highlighted) but driven by a plain (text, isActive, onSelect) tuple
        // list so it works for any small mutually-exclusive choice without a
        // dedicated enum binding.  Buttons are used (not DropdownField) for the
        // same reason BuildPresetDropdownRow does: the default UITK dropdown
        // stylesheet doesn't load in the mod context.
        private UITK.VisualElement BuildChipChoiceRow(string label, string description,
            params (string Text, System.Func<bool> IsActive, System.Action OnSelect)[] choices)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 8;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 14;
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

            var chips = new UITK.VisualElement();
            chips.style.flexDirection = UITK.FlexDirection.Row;
            chips.style.alignItems = UITK.Align.Center;
            chips.style.justifyContent = UITK.Justify.FlexEnd;
            chips.style.flexShrink = 0;

            var buttons = new List<(UITK.Button Btn, System.Func<bool> IsActive)>();

            void RefreshChipStyles()
            {
                foreach (var entry in buttons)
                {
                    bool on = entry.IsActive();
                    entry.Btn.style.backgroundColor = new UITK.StyleColor(on ? AccentDim : ButtonBg);
                    entry.Btn.style.color = on ? TextPrimary : TextMuted;
                    SetBorderColor(entry.Btn, on ? Accent : PanelBorder);
                }
            }

            foreach (var choice in choices)
            {
                var b = new UITK.Button() { text = choice.Text };
                b.style.height = 32;
                b.style.minWidth = 64;
                b.style.paddingLeft = 12; b.style.paddingRight = 12;
                b.style.paddingTop = 0;   b.style.paddingBottom = 0;
                b.style.marginLeft = 6;
                b.style.fontSize = 12;
                b.style.letterSpacing = 2;
                b.style.unityFontStyleAndWeight = FontStyle.Bold;
                b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                b.style.borderTopLeftRadius = 16; b.style.borderTopRightRadius = 16;
                b.style.borderBottomLeftRadius = 16; b.style.borderBottomRightRadius = 16;
                SetBorderWidth(b, 1f);
                ForceUIFont(b);
                AddButtonFlash(b);

                var sel = choice.OnSelect;
                var act = choice.IsActive;
                b.clicked += () =>
                {
                    if (act()) return;   // already selected — no-op
                    sel();
                    RefreshChipStyles();
                };

                buttons.Add((b, choice.IsActive));
                chips.Add(b);
            }

            RefreshChipStyles();
            row.Add(chips);
            return row;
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

        // ── Slider row ────────────────────────────────────────────────
        // Custom slider built from a back track + fill + thumb because
        // UITK's <c>Slider</c> default stylesheet doesn't load in the
        // mod context (same reason BuildPresetDropdownRow uses buttons
        // instead of <c>DropdownField</c>).  The slider commits on
        // pointer-move while held and one final time on pointer-up so
        // setters that hit disk (SaveConfig) don't run on every pixel.
        private UITK.VisualElement BuildSliderRow(string label, string description,
            float min, float max, string valueFormat,
            System.Func<float> getter, System.Action<float> liveSetter, System.Action<float> commitSetter,
            System.Func<float, string> valueFormatter = null)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 8;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 14; row.style.paddingRight = 14;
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

            // Slider widget: [ track + thumb ]   [value]
            var sliderCol = new UITK.VisualElement();
            sliderCol.style.flexDirection = UITK.FlexDirection.Column;
            sliderCol.style.alignItems = UITK.Align.FlexEnd;
            sliderCol.style.flexShrink = 0;

            var track = new UITK.VisualElement();
            track.style.width = 160; track.style.height = 6;
            track.style.backgroundColor = new UITK.StyleColor(TextFieldBg);
            track.style.borderTopLeftRadius = 3; track.style.borderTopRightRadius = 3;
            track.style.borderBottomLeftRadius = 3; track.style.borderBottomRightRadius = 3;
            // Don't shrink — needs a stable width to map pointer x → value.
            track.style.flexShrink = 0;

            var fill = new UITK.VisualElement();
            fill.style.position = UITK.Position.Absolute;
            fill.style.left = 0; fill.style.top = 0; fill.style.bottom = 0;
            fill.style.backgroundColor = new UITK.StyleColor(AccentDim);
            fill.style.borderTopLeftRadius = 3; fill.style.borderTopRightRadius = 3;
            fill.style.borderBottomLeftRadius = 3; fill.style.borderBottomRightRadius = 3;
            track.Add(fill);

            var thumb = new UITK.VisualElement();
            thumb.style.position = UITK.Position.Absolute;
            thumb.style.width = 14; thumb.style.height = 14;
            thumb.style.top = -4;  // centres a 14px thumb on the 6px track
            thumb.style.backgroundColor = new UITK.StyleColor(Accent);
            thumb.style.borderTopLeftRadius = 7; thumb.style.borderTopRightRadius = 7;
            thumb.style.borderBottomLeftRadius = 7; thumb.style.borderBottomRightRadius = 7;
            track.Add(thumb);

            sliderCol.Add(track);

            var valueLabel = new UITK.Label();
            valueLabel.style.fontSize = 11;
            valueLabel.style.color = Accent;
            valueLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            valueLabel.style.letterSpacing = 1;
            valueLabel.style.marginTop = 4;
            ForceUIFont(valueLabel);
            sliderCol.Add(valueLabel);

            row.Add(sliderCol);

            const float TRACK_W = 160f;
            const float THUMB_W = 14f;
            float range = Mathf.Max(0.0001f, max - min);

            void Render(float v)
            {
                v = Mathf.Clamp(v, min, max);
                float t = (v - min) / range;
                float fillPx = t * TRACK_W;
                fill.style.width = fillPx;
                // Centre the thumb on the fill end without letting it
                // drift past the track edge.
                float thumbLeft = Mathf.Clamp(fillPx - THUMB_W * 0.5f, 0f, TRACK_W - THUMB_W);
                thumb.style.left = thumbLeft;
                valueLabel.text = valueFormatter != null
                    ? valueFormatter(v)
                    : v.ToString(valueFormat, System.Globalization.CultureInfo.InvariantCulture);
            }
            Render(getter());

            float ValueFromLocalX(float localX)
            {
                float t = Mathf.Clamp01(localX / TRACK_W);
                return min + t * range;
            }

            bool dragging = false;
            track.RegisterCallback<UITK.PointerDownEvent>(e =>
            {
                dragging = true;
                track.CapturePointer(e.pointerId);
                float v = ValueFromLocalX((float)e.localPosition.x);
                liveSetter(v);
                Render(v);
                e.StopPropagation();
            });
            track.RegisterCallback<UITK.PointerMoveEvent>(e =>
            {
                if (!dragging) return;
                float v = ValueFromLocalX((float)e.localPosition.x);
                liveSetter(v);
                Render(v);
            });
            void EndDrag(UITK.IPointerEvent e)
            {
                if (!dragging) return;
                dragging = false;
                track.ReleasePointer(e.pointerId);
                float v = ValueFromLocalX((float)e.localPosition.x);
                commitSetter(v);
                Render(v);
            }
            track.RegisterCallback<UITK.PointerUpEvent>(e => EndDrag(e));
            track.RegisterCallback<UITK.PointerCaptureOutEvent>(e =>
            {
                if (!dragging) return;
                dragging = false;
                commitSetter(getter());
            });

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
            _bindsScroll?.Clear();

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

            // Per-player puck/skating binds only — admin and "activity start"
            // commands moved to the Activities tab (buttons) so the Binds
            // list stays focused on hotkey-worthy actions.
            foreach (var label in BIND_LABELS)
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
            _bindsScroll.Add(row);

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

        // ── ACTIVITIES tab ─────────────────────────────────────────────
        // Click-to-start drill buttons.  Public buttons (target variants)
        // are visible to everyone; admin-only buttons (props / scene
        // swaps) are hidden from non-admins because the server-side
        // dispatcher rejects them anyway.  Every click dispatches via
        // SendCommandToServer (CMM-routed in ChatBypassPatch) and hides
        // the UI so the player can immediately practice.
        private void BuildActivitiesSection() => BuildActivitiesSection(Net.OpenWorldNetworkSync.IsLocalAdmin);

        private void BuildActivitiesSection(bool admin)
        {
            _activitiesSectionVE.Clear();
            _activitiesSectionVE.Add(MakeSectionHeader("ACTIVITIES",
                "Click to start.  Re-click while running to STOP."));

            // (Re)allocate the parallel state + handle arrays.  Sized to the
            // full button list (not the filtered admin view) so the index
            // arithmetic against ACTIVITY_BUTTONS stays clean.  Existing
            // active-state survives if the count hasn't changed (e.g. admin
            // status flipped between rebuilds) — otherwise reset.
            if (_activityActive == null || _activityActive.Length != ACTIVITY_BUTTONS.Length)
                _activityActive = new bool[ACTIVITY_BUTTONS.Length];
            _activityPills = new UITK.Button[ACTIVITY_BUTTONS.Length];

            // Two-pass: non-admin entries first, then TELEPORT section,
            // then (if admin) the ADMIN / HOST divider + admin entries.
            // Keeps SPAWN and the friendly teleports above the
            // potentially-destructive admin tools.
            for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
            {
                var entry = ACTIVITY_BUTTONS[i];
                if (entry.AdminOnly) continue;
                if (entry.Label.StartsWith("LEAGUE RACE ", StringComparison.Ordinal)) continue;
                _activitiesSectionVE.Add(BuildActivityButtonRow(i));
            }
            BuildLeagueRaceTracksSection();
            BuildPucklympicsSection();

            // TELEPORT section sits BETWEEN the public activities and
            // the admin section — everyone-friendly, no admin gate.
            BuildTeleportSection();

            if (admin)
            {
                bool drewAdminHeader = false;
                for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
                {
                    var entry = ACTIVITY_BUTTONS[i];
                    if (!entry.AdminOnly) continue;

                    if (!drewAdminHeader)
                    {
                        var divider = new UITK.Label("ADMIN / HOST");
                        divider.style.fontSize = 11;
                        divider.style.color = TextDim;
                        divider.style.unityFontStyleAndWeight = FontStyle.Bold;
                        divider.style.letterSpacing = 3;
                        divider.style.marginTop = 14;
                        divider.style.marginBottom = 6;
                        ForceUIFont(divider);
                        _activitiesSectionVE.Add(divider);
                        drewAdminHeader = true;
                    }

                    _activitiesSectionVE.Add(BuildActivityButtonRow(i));
                }
            }
        }

        private void BuildLeagueRaceTracksSection()
        {
            _activitiesSectionVE.Add(MakeSectionHeader("LEAGUE RACE TRACKS", "Choose a race to open its lobby."));
            for (int race = 1; race <= 4; race++)
            {
                string label = "LEAGUE RACE " + race;
                int idx = Array.FindIndex(ACTIVITY_BUTTONS, b => b.Label == label);
                if (idx >= 0) _activitiesSectionVE.Add(BuildActivityButtonRow(idx));
            }
        }

        private void BuildPucklympicsSection()
        {
            _activitiesSectionVE.Add(MakeSectionHeader("TOURNAMENT", "Invite-only events for 2, 4, or 8 players."));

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

            var title = new UITK.Label("PUCKLYMPICS");
            title.style.fontSize = 14;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 1;
            ForceUIFont(title);
            textCol.Add(title);

            var desc = new UITK.Label("League Races 1-4, Darts, Skeeball, Curling, Parkour, and Puck Off.");
            desc.style.fontSize = 11;
            desc.style.color = TextMuted;
            desc.style.marginTop = 2;
            desc.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(desc);
            textCol.Add(desc);
            row.Add(textCol);

            var host = new UITK.Button { text = "HOST" };
            host.style.height = 32;
            host.style.minWidth = 80; host.style.maxWidth = 80;
            host.style.marginLeft = 8;
            host.style.borderTopLeftRadius = 16; host.style.borderTopRightRadius = 16;
            host.style.borderBottomLeftRadius = 16; host.style.borderBottomRightRadius = 16;
            host.style.color = TextPrimary;
            host.style.backgroundColor = new UITK.StyleColor(AccentDim);
            host.style.unityFontStyleAndWeight = FontStyle.Bold;
            host.style.fontSize = 12;
            host.style.letterSpacing = 2;
            host.style.unityTextAlign = TextAnchor.MiddleCenter;
            SetBorderColor(host, Accent);
            SetBorderWidth(host, 1f);
            ForceUIFont(host);
            host.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendLobbyActionToServer(0, (byte)LobbyKind.Pucklympics, 0); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Pucklympics lobby open request failed: " + ex.Message); }
            };
            row.Add(host);
            _activitiesSectionVE.Add(row);
        }

        private void BuildTeleportSection()
        {
            var divider = new UITK.Label("TELEPORT");
            divider.style.fontSize = 11;
            divider.style.color = TextDim;
            divider.style.unityFontStyleAndWeight = FontStyle.Bold;
            divider.style.letterSpacing = 3;
            divider.style.marginTop = 14;
            divider.style.marginBottom = 6;
            ForceUIFont(divider);
            _activitiesSectionVE.Add(divider);

            var blurb = new UITK.Label("Warp to a known spot.  Picks an empty slot at two-player activities; offsets if everywhere's full so you don't spawn inside someone.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 6;
            ForceUIFont(blurb);
            _activitiesSectionVE.Add(blurb);

            for (int i = 0; i < TELEPORT_BUTTONS.Length; i++)
            {
                var entry = TELEPORT_BUTTONS[i];
                _activitiesSectionVE.Add(BuildTeleportRow(entry.Label, entry.Description, entry.Command));
            }
        }

        // Activity-row chrome with a "TP" pill instead of START/STOP.
        // No toggle state — every click is a fresh dispatch.
        private UITK.VisualElement BuildTeleportRow(string label, string description, string command)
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

            var pill = new UITK.Button();
            pill.text = "TP";
            pill.style.height = 32; pill.style.minWidth = 80; pill.style.maxWidth = 80;
            pill.style.paddingLeft = 0; pill.style.paddingRight = 0;
            pill.style.paddingTop = 0; pill.style.paddingBottom = 0;
            pill.style.marginLeft = 8;
            pill.style.borderTopLeftRadius = 16; pill.style.borderTopRightRadius = 16;
            pill.style.borderBottomLeftRadius = 16; pill.style.borderBottomRightRadius = 16;
            SetBorderWidth(pill, 1f);
            SetBorderColor(pill, Accent);
            pill.style.backgroundColor = new UITK.StyleColor(AccentDim);
            pill.style.color = TextPrimary;
            pill.style.unityFontStyleAndWeight = FontStyle.Bold;
            pill.style.fontSize = 12;
            pill.style.letterSpacing = 2;
            pill.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            pill.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(pill);
            AddButtonFlash(pill);
            row.Add(pill);

            pill.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Teleport send failed: " + ex.Message); }
                HideUI();
            };

            return row;
        }

        // ── Darts duel section ─────────────────────────────────────────
        // Per-activity picker sentinels.  When a row's Command equals
        // one of these, the row's click handler opens the picker
        // modal in INVITE mode for that activity instead of
        // dispatching a chat command directly.  The picker resolves
        // the chosen opponent and fires the activity's invite command
        // (e.g. /darts <name>).
        private const string DartsPickerSentinel    = "__darts_picker__";
        private const string SkeeballPickerSentinel = "__skeeball_picker__";
        private const string CurlingPickerSentinel  = "__curling_picker__";

        // Lobby sentinels — START opens the activity's lobby; STOP
        // leaves it (server-side Leave auto-cancels when the leaver is
        // the host).
        private const string LobbyDartsOpen        = "__lobby_darts__";
        private const string LobbySkeeballOpen     = "__lobby_skeeball__";
        private const string LobbyCurlingOpen      = "__lobby_curling__";
        private const string LobbyTimeTrialOpen    = "__lobby_timetrial__";
        private const string LobbyDartsStop        = "__lobby_darts_stop__";
        private const string LobbySkeeballStop     = "__lobby_skeeball_stop__";
        private const string LobbyCurlingStop      = "__lobby_curling_stop__";
        private const string LobbyTimeTrialStop    = "__lobby_timetrial_stop__";

        // Set when a sentinel-driven row click opens the picker so the
        // picker's INVITE button knows which chat command to dispatch.
        private string _pickerInviteCommandPrefix = "/darts";
        private string _pickerTitle               = "INVITE A PLAYER";
        // Per-row click handler.  Defaults to the legacy chat-command
        // path; the lobby flow overrides this to dispatch a lobby
        // action instead.  Set by OpenInvitePicker / OpenLobbyInvitePicker.
        private Action<ulong, string> _pickerOnInviteClick;
        // True when the picker was opened for a lobby Invite — controls
        // whether clicking INVITE closes the F1 menu (legacy behaviour)
        // or keeps it open so the host can keep watching the side panel.
        private bool _pickerIsLobbyMode;

        // ── Darts opponent-picker modal (invite-only) ─────────────────
        // Floating panel (with backdrop) that lists every connected
        // OPPONENT (skips self).  Each row has a single INVITE button
        // that dispatches /darts <name> to the server — which starts
        // the challenge flow (the invitee gets the top-right
        // accept-popup).  Lives directly under the UIDocument root
        // (parallel to _challengePopup) so the F1 panel can stay open
        // behind it.
        private UITK.VisualElement _duelPickerBackdrop;
        private UITK.VisualElement _duelPickerPanel;
        private UITK.VisualElement _duelPickerListVE;
        private UITK.Label         _duelPickerTitleLabel;
        // Lobby kind the picker is inviting into (only meaningful while
        // _pickerIsLobbyMode).  Drives the "INVITE TO FILL" button.
        private MyPuckMod.Lobby.LobbyKind _pickerLobbyKind;
        // "INVITE TO FILL" button — shown only in lobby-invite mode; blasts
        // an invite to every eligible player at once (op 10).
        private UITK.Button _pickerFillBtn;
        // Kick mode: the picker is being used to KICK a player from a running
        // game (op 11) rather than to invite.  Recolours the per-row button to
        // "KICK" and hides the fill button.
        private bool _pickerKickMode;
        // Per-row action button label ("INVITE" / "KICK").
        private string _pickerActionLabel = "INVITE";

        private void ShowDuelPickerModal()
        {
            if (_duelPickerBackdrop == null) BuildDuelPickerModal();
            if (_duelPickerBackdrop == null) return;
            if (_duelPickerTitleLabel != null) _duelPickerTitleLabel.text = _pickerTitle;
            // The fill button only makes sense for a lobby INVITE (a darts/
            // duel challenge is 1v1; kick mode invites nobody).
            if (_pickerFillBtn != null)
                _pickerFillBtn.style.display = (_pickerIsLobbyMode && !_pickerKickMode)
                    ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            RefreshDuelPickerList();
            _duelPickerBackdrop.style.display = UITK.DisplayStyle.Flex;
        }

        // Open the invite picker in a specific activity mode.  Updates
        // the title + the command prefix the INVITE button dispatches.
        private void OpenInvitePicker(string title, string commandPrefix)
        {
            _pickerTitle = title;
            _pickerInviteCommandPrefix = commandPrefix;
            _pickerIsLobbyMode = false;
            _pickerKickMode = false;
            _pickerActionLabel = "INVITE";
            _pickerOnInviteClick = (clientId, username) =>
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(commandPrefix + " " + username); }
                catch (Exception ex) { Debug.LogWarning("[OWP] " + commandPrefix + " invite send failed: " + ex.Message); }
            };
            ShowDuelPickerModal();
        }

        // Lobby-mode opener: invite-click sends a Lobby action targeting
        // the picked player's clientId.  Title reflects the activity.
        internal void ShowLobbyInvitePickerModal(MyPuckMod.Lobby.LobbyKind kind)
        {
            _pickerTitle = "INVITE TO " + kind.DisplayName().ToUpper();
            _pickerIsLobbyMode = true;
            _pickerKickMode = false;
            _pickerActionLabel = "INVITE";
            _pickerLobbyKind = kind;
            _pickerOnInviteClick = (clientId, username) =>
            {
                try { Net.OpenWorldNetworkSync.SendLobbyActionToServer(5, (byte)kind, clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Lobby invite send failed: " + ex.Message); }
            };
            ShowDuelPickerModal();
        }

        // Kick-mode opener: the picker lists connected players; clicking a row
        // sends a kick-from-running-game action (op 11) for that clientId.  The
        // server resolves which game they're in and enforces host/admin rights,
        // so listing everyone (not just participants) is harmless — a stray
        // pick just gets a "not in a running game" feedback.
        internal void ShowLobbyKickPickerModal(MyPuckMod.Lobby.LobbyKind kind)
        {
            _pickerTitle = "KICK FROM " + kind.DisplayName().ToUpper();
            _pickerIsLobbyMode = true;   // keep F1 open after the pick
            _pickerKickMode = true;
            _pickerActionLabel = "KICK";
            _pickerLobbyKind = kind;
            _pickerOnInviteClick = (clientId, username) =>
            {
                try { Net.OpenWorldNetworkSync.SendLobbyActionToServer(11, (byte)kind, clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Lobby kick send failed: " + ex.Message); }
            };
            ShowDuelPickerModal();
        }

        private void HideDuelPickerModal()
        {
            if (_duelPickerBackdrop != null)
                _duelPickerBackdrop.style.display = UITK.DisplayStyle.None;
        }

        private void BuildDuelPickerModal()
        {
            var root = GameApi.UIRoot;
            if (root == null) return;

            _duelPickerBackdrop = new UITK.VisualElement { name = "OWP_DuelPickerBackdrop" };
            _duelPickerBackdrop.style.position = UITK.Position.Absolute;
            _duelPickerBackdrop.style.left = 0; _duelPickerBackdrop.style.top = 0;
            _duelPickerBackdrop.style.right = 0; _duelPickerBackdrop.style.bottom = 0;
            _duelPickerBackdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
            _duelPickerBackdrop.style.display = UITK.DisplayStyle.None;
            _duelPickerBackdrop.pickingMode = UITK.PickingMode.Position;
            _duelPickerBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideDuelPickerModal());

            _duelPickerPanel = new UITK.VisualElement { name = "OWP_DuelPickerPanel" };
            _duelPickerPanel.style.position = UITK.Position.Absolute;
            _duelPickerPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _duelPickerPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _duelPickerPanel.style.translate = new UITK.Translate(
                new UITK.Length(-50, UITK.LengthUnit.Percent),
                new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
            _duelPickerPanel.style.width = 420;
            _duelPickerPanel.style.maxHeight = new UITK.Length(70, UITK.LengthUnit.Percent);
            _duelPickerPanel.style.paddingLeft = 18; _duelPickerPanel.style.paddingRight = 18;
            _duelPickerPanel.style.paddingTop  = 16; _duelPickerPanel.style.paddingBottom = 14;
            _duelPickerPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _duelPickerPanel.style.borderTopLeftRadius = 10; _duelPickerPanel.style.borderTopRightRadius = 10;
            _duelPickerPanel.style.borderBottomLeftRadius = 10; _duelPickerPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_duelPickerPanel, Accent);
            SetBorderWidth(_duelPickerPanel, 1f);
            _duelPickerPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            _duelPickerTitleLabel = new UITK.Label(_pickerTitle);
            _duelPickerTitleLabel.style.fontSize = 13;
            _duelPickerTitleLabel.style.color = TextPrimary;
            _duelPickerTitleLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            _duelPickerTitleLabel.style.letterSpacing = 3;
            _duelPickerTitleLabel.style.marginBottom = 4;
            ForceUIFont(_duelPickerTitleLabel);
            _duelPickerPanel.Add(_duelPickerTitleLabel);

            var blurb = new UITK.Label("Click INVITE next to an opponent. They'll see an accept-popup. Once accepted, both players teleport to the activity area.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 10;
            ForceUIFont(blurb);
            _duelPickerPanel.Add(blurb);

            _duelPickerListVE = new UITK.VisualElement();
            _duelPickerListVE.style.flexDirection = UITK.FlexDirection.Column;
            _duelPickerListVE.style.maxHeight = 320;
            _duelPickerPanel.Add(_duelPickerListVE);

            var btnRow = new UITK.VisualElement();
            btnRow.style.flexDirection = UITK.FlexDirection.Row;
            btnRow.style.marginTop = 10;
            btnRow.style.justifyContent = UITK.Justify.Center;

            // INVITE TO FILL — lobby-mode only (toggled in ShowDuelPickerModal).
            // Blasts an invite to every eligible player so the host doesn't
            // have to click each one; whoever accepts first claims the slots.
            _pickerFillBtn = MakePopupButton("INVITE TO FILL", Accent, AccentDim);
            _pickerFillBtn.style.minWidth = 150; _pickerFillBtn.style.maxWidth = 170;
            _pickerFillBtn.style.marginRight = 8;
            _pickerFillBtn.style.display = UITK.DisplayStyle.None;
            _pickerFillBtn.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendLobbyActionToServer(10, (byte)_pickerLobbyKind, 0); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Invite-to-fill send failed: " + ex.Message); }
                HideDuelPickerModal();
            };
            btnRow.Add(_pickerFillBtn);

            var cancelBtn = MakePopupButton("CLOSE", new Color(0.7f, 0.7f, 0.75f, 1f), ButtonBg);
            cancelBtn.style.minWidth = 120; cancelBtn.style.maxWidth = 120;
            cancelBtn.clicked += () => HideDuelPickerModal();
            btnRow.Add(cancelBtn);

            _duelPickerPanel.Add(btnRow);
            _duelPickerBackdrop.Add(_duelPickerPanel);
            root.Add(_duelPickerBackdrop);
        }

        // ── Target difficulty modal ──────────────────────────────────────
        // Lightweight EASY/MEDIUM/HARD picker opened from the single
        // unified "START TARGET" row.  Same backdrop / centered-panel
        // shape as the duel picker, just three buttons instead of a
        // player list.  Selection dispatches the matching /target*
        // command and hides both the modal and the F1 menu (matches
        // the normal Activity-row START flow, where the panel hides
        // so the player can see the spawned target).
        private UITK.VisualElement _targetPickerBackdrop;
        private UITK.VisualElement _targetPickerPanel;

        private void ShowTargetDifficultyModal()
        {
            if (_targetPickerBackdrop == null) BuildTargetDifficultyModal();
            if (_targetPickerBackdrop == null) return;
            _targetPickerBackdrop.style.display = UITK.DisplayStyle.Flex;
        }

        private void HideTargetDifficultyModal()
        {
            if (_targetPickerBackdrop != null)
                _targetPickerBackdrop.style.display = UITK.DisplayStyle.None;
        }

        private void BuildTargetDifficultyModal()
        {
            var root = GameApi.UIRoot;
            if (root == null) return;

            _targetPickerBackdrop = new UITK.VisualElement { name = "OWP_TargetPickerBackdrop" };
            _targetPickerBackdrop.style.position = UITK.Position.Absolute;
            _targetPickerBackdrop.style.left = 0; _targetPickerBackdrop.style.top = 0;
            _targetPickerBackdrop.style.right = 0; _targetPickerBackdrop.style.bottom = 0;
            _targetPickerBackdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
            _targetPickerBackdrop.style.display = UITK.DisplayStyle.None;
            _targetPickerBackdrop.pickingMode = UITK.PickingMode.Position;
            _targetPickerBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideTargetDifficultyModal());

            _targetPickerPanel = new UITK.VisualElement { name = "OWP_TargetPickerPanel" };
            _targetPickerPanel.style.position = UITK.Position.Absolute;
            _targetPickerPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _targetPickerPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _targetPickerPanel.style.translate = new UITK.Translate(
                new UITK.Length(-50, UITK.LengthUnit.Percent),
                new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
            _targetPickerPanel.style.width = 360;
            _targetPickerPanel.style.paddingLeft = 18; _targetPickerPanel.style.paddingRight = 18;
            _targetPickerPanel.style.paddingTop  = 16; _targetPickerPanel.style.paddingBottom = 14;
            _targetPickerPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _targetPickerPanel.style.borderTopLeftRadius = 10; _targetPickerPanel.style.borderTopRightRadius = 10;
            _targetPickerPanel.style.borderBottomLeftRadius = 10; _targetPickerPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_targetPickerPanel, Accent);
            SetBorderWidth(_targetPickerPanel, 1f);
            _targetPickerPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("TARGET DIFFICULTY");
            title.style.fontSize = 13;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _targetPickerPanel.Add(title);

            var blurb = new UITK.Label("Pick a difficulty. 5-minute session timer either way.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 12;
            ForceUIFont(blurb);
            _targetPickerPanel.Add(blurb);

            // Buttons stacked vertically — each gets its own description
            // line, since target size is the only thing distinguishing
            // the three and saying it out loud beats a colour cue.
            _targetPickerPanel.Add(BuildTargetDifficultyButton(
                "EASY", "Large target (~2 m)",
                "/targeteasy", Accent, AccentDim));
            _targetPickerPanel.Add(BuildTargetDifficultyButton(
                "MEDIUM", "Standard target (~1.5 m)",
                "/target",
                new Color32(255, 170, 60, 255),
                new Color32(120, 80, 30, 255)));
            _targetPickerPanel.Add(BuildTargetDifficultyButton(
                "HARD", "Small target (~1 m)",
                "/targethard", Danger,
                new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f)));

            var cancelRow = new UITK.VisualElement();
            cancelRow.style.flexDirection = UITK.FlexDirection.Row;
            cancelRow.style.justifyContent = UITK.Justify.Center;
            cancelRow.style.marginTop = 8;
            var cancelBtn = MakePopupButton("CANCEL", new Color(0.7f, 0.7f, 0.75f, 1f), ButtonBg);
            cancelBtn.style.minWidth = 120; cancelBtn.style.maxWidth = 120;
            cancelBtn.clicked += () => HideTargetDifficultyModal();
            cancelRow.Add(cancelBtn);
            _targetPickerPanel.Add(cancelRow);

            _targetPickerBackdrop.Add(_targetPickerPanel);
            root.Add(_targetPickerBackdrop);
        }

        private UITK.VisualElement BuildTargetDifficultyButton(
            string label, string sublabel, string command, Color borderColor, Color bg)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 10;

            var sub = new UITK.Label(sublabel);
            sub.style.fontSize = 11; sub.style.color = TextMuted;
            sub.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(sub);
            textCol.Add(sub);
            row.Add(textCol);

            var btn = MakePopupButton(label, borderColor, bg);
            btn.style.flexGrow = 0; btn.style.flexShrink = 0;
            btn.style.minWidth = 110; btn.style.maxWidth = 110;
            btn.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Target difficulty send failed: " + ex.Message); }
                HideTargetDifficultyModal();
                // Match the normal Activity-row START flow — close the
                // F1 panel so the spawning target is visible immediately.
                HideUI();
            };
            row.Add(btn);
            return row;
        }

        // ── Darts mode picker (High Score / Bust / No Bust) ────────────
        // Mirrors the target-difficulty modal pattern.  Shown when the
        // host clicks LAUNCH in the darts lobby — picks the rule set
        // (see DartsGameMode) and sends `/darts launch <mode>` to the
        // server.  The lobby is closed and the duel starts with the
        // chosen rules.

        private UITK.VisualElement _dartsModePickerBackdrop;
        private UITK.VisualElement _dartsModePickerPanel;

        private void ShowDartsModePickerModal()
        {
            EnsureModalCursorAndDoc();
            if (_dartsModePickerBackdrop == null) BuildDartsModePickerModal();
            if (_dartsModePickerBackdrop == null) { ReleaseModalCursorIfGrabbed(); return; }
            _dartsModePickerBackdrop.style.display = UITK.DisplayStyle.Flex;
        }

        private void HideDartsModePickerModal()
        {
            if (_dartsModePickerBackdrop != null)
                _dartsModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            ReleaseModalCursorIfGrabbed();
        }

        private void BuildDartsModePickerModal()
        {
            var root = GameApi.UIRoot;
            if (root == null) return;

            _dartsModePickerBackdrop = new UITK.VisualElement { name = "OWP_DartsModePickerBackdrop" };
            _dartsModePickerBackdrop.style.position = UITK.Position.Absolute;
            _dartsModePickerBackdrop.style.left = 0; _dartsModePickerBackdrop.style.top = 0;
            _dartsModePickerBackdrop.style.right = 0; _dartsModePickerBackdrop.style.bottom = 0;
            _dartsModePickerBackdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
            _dartsModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            _dartsModePickerBackdrop.pickingMode = UITK.PickingMode.Position;
            _dartsModePickerBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideDartsModePickerModal());

            _dartsModePickerPanel = new UITK.VisualElement { name = "OWP_DartsModePickerPanel" };
            _dartsModePickerPanel.style.position = UITK.Position.Absolute;
            _dartsModePickerPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _dartsModePickerPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _dartsModePickerPanel.style.translate = new UITK.Translate(
                new UITK.Length(-50, UITK.LengthUnit.Percent),
                new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
            _dartsModePickerPanel.style.width = 380;
            _dartsModePickerPanel.style.paddingLeft = 18; _dartsModePickerPanel.style.paddingRight = 18;
            _dartsModePickerPanel.style.paddingTop  = 16; _dartsModePickerPanel.style.paddingBottom = 14;
            _dartsModePickerPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _dartsModePickerPanel.style.borderTopLeftRadius = 10; _dartsModePickerPanel.style.borderTopRightRadius = 10;
            _dartsModePickerPanel.style.borderBottomLeftRadius = 10; _dartsModePickerPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_dartsModePickerPanel, Accent);
            SetBorderWidth(_dartsModePickerPanel, 1f);
            _dartsModePickerPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("DARTS MODE");
            title.style.fontSize = 13;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _dartsModePickerPanel.Add(title);

            var blurb = new UITK.Label("Pick the rules. 501 modes throw 3 per turn; choose your dart count for High Score.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 12;
            ForceUIFont(blurb);
            _dartsModePickerPanel.Add(blurb);

            // High Score uses a dart-count picker (3 / 6 / 9) rather than a
            // single button — the host chooses how many darts each player
            // throws in the one round.
            _dartsModePickerPanel.Add(BuildDartsHighScoreRow());
            _dartsModePickerPanel.Add(BuildDartsModeButton(
                "BUST", "Any dart finishes you at exactly 0.  Bust on overshoot only.",
                "/darts host bust",
                new Color32(255, 170, 60, 255),
                new Color32(120, 80, 30, 255)));
            _dartsModePickerPanel.Add(BuildDartsModeButton(
                "NO BUST", "Any dart at or below 0 wins. Overshoots count. No bust ever.",
                "/darts host nobust",
                new Color32(120, 200, 120, 255),
                new Color32(40, 80, 40, 255)));

            var cancelRow = new UITK.VisualElement();
            cancelRow.style.flexDirection = UITK.FlexDirection.Row;
            cancelRow.style.justifyContent = UITK.Justify.Center;
            cancelRow.style.marginTop = 8;
            var cancelBtn = MakePopupButton("CANCEL", new Color(0.7f, 0.7f, 0.75f, 1f), ButtonBg);
            cancelBtn.style.minWidth = 120; cancelBtn.style.maxWidth = 120;
            cancelBtn.clicked += () => HideDartsModePickerModal();
            cancelRow.Add(cancelBtn);
            _dartsModePickerPanel.Add(cancelRow);

            _dartsModePickerBackdrop.Add(_dartsModePickerPanel);
            root.Add(_dartsModePickerBackdrop);
        }

        // ── TimeTrial mode picker (Normal / Hard) ──────────────────────
        // Hard mode disables puck-spawning for the duration of the
        // trial — see TimeTrialMode.Hard.  Same modal pattern as the
        // darts picker; sends `/timetrial launch <mode>`.

        private UITK.VisualElement _timeTrialModePickerBackdrop;
        private UITK.VisualElement _timeTrialModePickerPanel;

        private void ShowTimeTrialModePickerModal()
        {
            EnsureModalCursorAndDoc();
            if (_timeTrialModePickerBackdrop == null) BuildTimeTrialModePickerModal();
            if (_timeTrialModePickerBackdrop == null) { ReleaseModalCursorIfGrabbed(); return; }
            _timeTrialModePickerBackdrop.style.display = UITK.DisplayStyle.Flex;
        }

        private void HideTimeTrialModePickerModal()
        {
            if (_timeTrialModePickerBackdrop != null)
                _timeTrialModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            ReleaseModalCursorIfGrabbed();
        }

        private void BuildTimeTrialModePickerModal()
        {
            var root = GameApi.UIRoot;
            if (root == null) return;

            _timeTrialModePickerBackdrop = new UITK.VisualElement { name = "OWP_TimeTrialModePickerBackdrop" };
            _timeTrialModePickerBackdrop.style.position = UITK.Position.Absolute;
            _timeTrialModePickerBackdrop.style.left = 0; _timeTrialModePickerBackdrop.style.top = 0;
            _timeTrialModePickerBackdrop.style.right = 0; _timeTrialModePickerBackdrop.style.bottom = 0;
            _timeTrialModePickerBackdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
            _timeTrialModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            _timeTrialModePickerBackdrop.pickingMode = UITK.PickingMode.Position;
            _timeTrialModePickerBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideTimeTrialModePickerModal());

            _timeTrialModePickerPanel = new UITK.VisualElement { name = "OWP_TimeTrialModePickerPanel" };
            _timeTrialModePickerPanel.style.position = UITK.Position.Absolute;
            _timeTrialModePickerPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _timeTrialModePickerPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _timeTrialModePickerPanel.style.translate = new UITK.Translate(
                new UITK.Length(-50, UITK.LengthUnit.Percent),
                new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
            _timeTrialModePickerPanel.style.width = 380;
            _timeTrialModePickerPanel.style.paddingLeft = 18; _timeTrialModePickerPanel.style.paddingRight = 18;
            _timeTrialModePickerPanel.style.paddingTop  = 16; _timeTrialModePickerPanel.style.paddingBottom = 14;
            _timeTrialModePickerPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _timeTrialModePickerPanel.style.borderTopLeftRadius = 10; _timeTrialModePickerPanel.style.borderTopRightRadius = 10;
            _timeTrialModePickerPanel.style.borderBottomLeftRadius = 10; _timeTrialModePickerPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_timeTrialModePickerPanel, Accent);
            SetBorderWidth(_timeTrialModePickerPanel, 1f);
            _timeTrialModePickerPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("TIME TRIAL MODE");
            title.style.fontSize = 13;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _timeTrialModePickerPanel.Add(title);

            var blurb = new UITK.Label("Pick a difficulty. 5-minute timeout either way.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 12;
            ForceUIFont(blurb);
            _timeTrialModePickerPanel.Add(blurb);

            _timeTrialModePickerPanel.Add(BuildTimeTrialModeButton(
                "NORMAL", "Lose the puck?  /owp_spawn for a fresh one (5s penalty per spawn).",
                "normal", Accent, AccentDim));
            _timeTrialModePickerPanel.Add(BuildTimeTrialModeButton(
                "HARD", "Puck spawning DISABLED. Lose the puck, go retrieve it.",
                "hard", Danger,
                new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f)));

            var cancelRow = new UITK.VisualElement();
            cancelRow.style.flexDirection = UITK.FlexDirection.Row;
            cancelRow.style.justifyContent = UITK.Justify.Center;
            cancelRow.style.marginTop = 8;
            var cancelBtn = MakePopupButton("CANCEL", new Color(0.7f, 0.7f, 0.75f, 1f), ButtonBg);
            cancelBtn.style.minWidth = 120; cancelBtn.style.maxWidth = 120;
            cancelBtn.clicked += () => HideTimeTrialModePickerModal();
            cancelRow.Add(cancelBtn);
            _timeTrialModePickerPanel.Add(cancelRow);

            _timeTrialModePickerBackdrop.Add(_timeTrialModePickerPanel);
            root.Add(_timeTrialModePickerBackdrop);
        }

        // Which course the next TT host request is for: 0 = classic Time
        // Trial, 1-4 = League Race N.  Set by RequestLobbyHost.
        private int _timeTrialRaceNumber;

        private static int LeagueRaceNumberForSentinel(string command)
        {
            switch (command)
            {
                case "__lobby_timetrial_race1__": return 1;
                case "__lobby_timetrial_race2__": return 2;
                case "__lobby_timetrial_race3__": return 3;
                case "__lobby_timetrial_race4__": return 4;
                default: return 0;
            }
        }

        private UITK.VisualElement BuildTimeTrialModeButton(
            string label, string sublabel, string mode, Color borderColor, Color bg)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 10;

            var sub = new UITK.Label(sublabel);
            sub.style.fontSize = 11; sub.style.color = TextMuted;
            sub.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(sub);
            textCol.Add(sub);
            row.Add(textCol);

            var btn = MakePopupButton(label, borderColor, bg);
            btn.style.flexGrow = 0; btn.style.flexShrink = 0;
            btn.style.minWidth = 110; btn.style.maxWidth = 110;
            btn.clicked += () =>
            {
                string arg = _timeTrialRaceNumber >= 1 ? "race" + _timeTrialRaceNumber + mode : mode;
                try { Net.OpenWorldNetworkSync.SendCommandToServer("/timetrial host " + arg); }
                catch (Exception ex) { Debug.LogWarning("[OWP] TimeTrial mode send failed: " + ex.Message); }
                // Just close the modal.  If F1 was already open
                // (mode-picker launched from the side panel), expand the
                // lobby pullout so the host sees their new lobby.  If
                // F1 was CLOSED (mode-picker launched from the queue
                // prompt while skating), leave it closed — the queue
                // prompt's own state-change refresh updates to show the
                // new lobby with Launch/Cancel hotkeys, and force-
                // opening F1 here would yank the player into a menu
                // they didn't ask for.
                HideTimeTrialModePickerModal();
                if (_isVisible) ExpandLobbyPanel();
            };
            row.Add(btn);
            return row;
        }

        // ── Skeeball mode picker (6 / 9 / 16 balls) ───────────────────
        // All modes are turn-based PvP with a 10s shot clock per turn;
        // mode just picks how many balls each player gets (6 / 9 / 16).
        // Solo (1-player) uses the chosen ball count but skips the
        // win/loss framing.  Same modal pattern as the darts /
        // time-trial pickers; sends `/skeeball host <count>` so the
        // server can lock the count into the lobby state.
        private UITK.VisualElement _skeeballModePickerBackdrop;
        private UITK.VisualElement _skeeballModePickerPanel;

        private void ShowSkeeballModePickerModal()
        {
            EnsureModalCursorAndDoc();
            if (_skeeballModePickerBackdrop == null) BuildSkeeballModePickerModal();
            if (_skeeballModePickerBackdrop == null) { ReleaseModalCursorIfGrabbed(); return; }
            _skeeballModePickerBackdrop.style.display = UITK.DisplayStyle.Flex;
        }

        private void HideSkeeballModePickerModal()
        {
            if (_skeeballModePickerBackdrop != null)
                _skeeballModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            ReleaseModalCursorIfGrabbed();
        }

        private void BuildSkeeballModePickerModal()
        {
            var root = GameApi.UIRoot;
            if (root == null) return;

            _skeeballModePickerBackdrop = new UITK.VisualElement { name = "OWP_SkeeballModePickerBackdrop" };
            _skeeballModePickerBackdrop.style.position = UITK.Position.Absolute;
            _skeeballModePickerBackdrop.style.left = 0; _skeeballModePickerBackdrop.style.top = 0;
            _skeeballModePickerBackdrop.style.right = 0; _skeeballModePickerBackdrop.style.bottom = 0;
            _skeeballModePickerBackdrop.style.backgroundColor = new UITK.StyleColor(Backdrop);
            _skeeballModePickerBackdrop.style.display = UITK.DisplayStyle.None;
            _skeeballModePickerBackdrop.pickingMode = UITK.PickingMode.Position;
            _skeeballModePickerBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideSkeeballModePickerModal());

            _skeeballModePickerPanel = new UITK.VisualElement { name = "OWP_SkeeballModePickerPanel" };
            _skeeballModePickerPanel.style.position = UITK.Position.Absolute;
            _skeeballModePickerPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _skeeballModePickerPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _skeeballModePickerPanel.style.translate = new UITK.Translate(
                new UITK.Length(-50, UITK.LengthUnit.Percent),
                new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
            _skeeballModePickerPanel.style.width = 380;
            _skeeballModePickerPanel.style.paddingLeft = 18; _skeeballModePickerPanel.style.paddingRight = 18;
            _skeeballModePickerPanel.style.paddingTop  = 16; _skeeballModePickerPanel.style.paddingBottom = 14;
            _skeeballModePickerPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _skeeballModePickerPanel.style.borderTopLeftRadius = 10; _skeeballModePickerPanel.style.borderTopRightRadius = 10;
            _skeeballModePickerPanel.style.borderBottomLeftRadius = 10; _skeeballModePickerPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_skeeballModePickerPanel, Accent);
            SetBorderWidth(_skeeballModePickerPanel, 1f);
            _skeeballModePickerPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("SKEEBALL MODE");
            title.style.fontSize = 13;
            title.style.color = TextPrimary;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _skeeballModePickerPanel.Add(title);

            var blurb = new UITK.Label("Pick how many balls each player gets. All modes are turn-based PvP with a 10s shot clock.");
            blurb.style.fontSize = 11;
            blurb.style.color = TextMuted;
            blurb.style.whiteSpace = UITK.WhiteSpace.Normal;
            blurb.style.marginBottom = 12;
            ForceUIFont(blurb);
            _skeeballModePickerPanel.Add(blurb);

            _skeeballModePickerPanel.Add(BuildSkeeballModeButton(
                "6 BALLS",
                "6 shots per player. Fast round — quick best-of-six between throwers.",
                "/skeeball host 6", Accent, AccentDim));
            _skeeballModePickerPanel.Add(BuildSkeeballModeButton(
                "9 BALLS",
                "9 shots per player. Classic round size.",
                "/skeeball host 9", Accent, AccentDim));
            _skeeballModePickerPanel.Add(BuildSkeeballModeButton(
                "16 BALLS",
                "16 shots per player. Long round — sustained focus required.",
                "/skeeball host 16", Accent, AccentDim));

            var cancelRow = new UITK.VisualElement();
            cancelRow.style.flexDirection = UITK.FlexDirection.Row;
            cancelRow.style.justifyContent = UITK.Justify.Center;
            cancelRow.style.marginTop = 8;
            var cancelBtn = MakePopupButton("CANCEL", new Color(0.7f, 0.7f, 0.75f, 1f), ButtonBg);
            cancelBtn.style.minWidth = 120; cancelBtn.style.maxWidth = 120;
            cancelBtn.clicked += () => HideSkeeballModePickerModal();
            cancelRow.Add(cancelBtn);
            _skeeballModePickerPanel.Add(cancelRow);

            _skeeballModePickerBackdrop.Add(_skeeballModePickerPanel);
            root.Add(_skeeballModePickerBackdrop);
        }

        private UITK.VisualElement BuildSkeeballModeButton(
            string label, string sublabel, string command, Color borderColor, Color bg)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 10;

            var sub = new UITK.Label(sublabel);
            sub.style.fontSize = 11; sub.style.color = TextMuted;
            sub.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(sub);
            textCol.Add(sub);
            row.Add(textCol);

            var btn = MakePopupButton(label, borderColor, bg);
            btn.style.flexGrow = 0; btn.style.flexShrink = 0;
            btn.style.minWidth = 110; btn.style.maxWidth = 110;
            btn.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Skeeball mode send failed: " + ex.Message); }
                // Same close-and-defer-to-queue-prompt pattern the darts /
                // time-trial modal use — see the matching comment in the
                // TimeTrial mode-picker button.
                HideSkeeballModePickerModal();
                if (_isVisible) ExpandLobbyPanel();
            };
            row.Add(btn);
            return row;
        }

        // True when any picker modal is currently displayed.  Used by
        // the Update loop's ESC handler so the key closes the topmost
        // picker first (instead of falling through to HideUI and
        // closing the whole F1 panel — which leaves the modal
        // orphaned visually).
        private bool IsAnyPickerModalVisible
        {
            get
            {
                if (_targetPickerBackdrop      != null && _targetPickerBackdrop.style.display      == UITK.DisplayStyle.Flex) return true;
                if (_dartsModePickerBackdrop   != null && _dartsModePickerBackdrop.style.display   == UITK.DisplayStyle.Flex) return true;
                if (_timeTrialModePickerBackdrop != null && _timeTrialModePickerBackdrop.style.display == UITK.DisplayStyle.Flex) return true;
                if (_skeeballModePickerBackdrop != null && _skeeballModePickerBackdrop.style.display == UITK.DisplayStyle.Flex) return true;
                return false;
            }
        }

        // Close whichever picker modal is currently up.  ESC handler
        // calls this before falling through to HideUI.  No-op if none
        // is visible.
        private void HideAnyPickerModal()
        {
            if (_targetPickerBackdrop != null && _targetPickerBackdrop.style.display == UITK.DisplayStyle.Flex)
                HideTargetDifficultyModal();
            if (_dartsModePickerBackdrop != null && _dartsModePickerBackdrop.style.display == UITK.DisplayStyle.Flex)
                HideDartsModePickerModal();
            if (_timeTrialModePickerBackdrop != null && _timeTrialModePickerBackdrop.style.display == UITK.DisplayStyle.Flex)
                HideTimeTrialModePickerModal();
            if (_skeeballModePickerBackdrop != null && _skeeballModePickerBackdrop.style.display == UITK.DisplayStyle.Flex)
                HideSkeeballModePickerModal();
        }

        // High Score row for the darts mode picker — a name + sublabel on
        // the left and a group of dart-count buttons (3 / 6 / 9) on the
        // right.  Each count hosts the darts lobby in High Score with that
        // many darts per player via "/darts host hiscore <n>", mirroring the
        // single-button modes' click behaviour (close modal, expand the
        // lobby pullout if F1 is open).
        private UITK.VisualElement BuildDartsHighScoreRow()
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 10;

            var name = new UITK.Label("HIGH SCORE");
            name.style.fontSize = 12; name.style.color = TextPrimary;
            name.style.unityFontStyleAndWeight = FontStyle.Bold;
            ForceUIFont(name);
            textCol.Add(name);

            var sub = new UITK.Label("1 round — pick your darts. Rack up the most points; no bust, no checkout.");
            sub.style.fontSize = 11; sub.style.color = TextMuted;
            sub.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(sub);
            textCol.Add(sub);
            row.Add(textCol);

            var btnGroup = new UITK.VisualElement();
            btnGroup.style.flexDirection = UITK.FlexDirection.Row;
            btnGroup.style.flexGrow = 0; btnGroup.style.flexShrink = 0;
            btnGroup.style.alignItems = UITK.Align.Center;

            foreach (int n in new[] { 3, 6, 9 })
            {
                var btn = MakePopupButton(n.ToString(), Accent, AccentDim);
                btn.style.flexGrow = 0; btn.style.flexShrink = 0;
                btn.style.minWidth = 34; btn.style.maxWidth = 34;
                btn.style.marginLeft = 4;
                string command = "/darts host hiscore " + n;
                btn.clicked += () =>
                {
                    try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] Darts hi-score send failed: " + ex.Message); }
                    HideDartsModePickerModal();
                    if (_isVisible) ExpandLobbyPanel();
                };
                btnGroup.Add(btn);
            }
            row.Add(btnGroup);
            return row;
        }

        private UITK.VisualElement BuildDartsModeButton(
            string label, string sublabel, string command, Color borderColor, Color bg)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 6;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 8; row.style.paddingBottom = 8;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            var textCol = new UITK.VisualElement();
            textCol.style.flexDirection = UITK.FlexDirection.Column;
            textCol.style.flexGrow = 1; textCol.style.flexShrink = 1; textCol.style.minWidth = 0;
            textCol.style.marginRight = 10;

            var sub = new UITK.Label(sublabel);
            sub.style.fontSize = 11; sub.style.color = TextMuted;
            sub.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(sub);
            textCol.Add(sub);
            row.Add(textCol);

            var btn = MakePopupButton(label, borderColor, bg);
            btn.style.flexGrow = 0; btn.style.flexShrink = 0;
            btn.style.minWidth = 110; btn.style.maxWidth = 110;
            btn.clicked += () =>
            {
                try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Darts mode send failed: " + ex.Message); }
                // Just close the modal.  See the matching comment in
                // the TimeTrial mode-picker button: if F1 was opened
                // from the side panel, expand the pullout to show the
                // new lobby; if it was launched from the queue prompt
                // while skating, leave F1 closed and let the queue
                // prompt itself reflect the new lobby state.
                HideDartsModePickerModal();
                if (_isVisible) ExpandLobbyPanel();
            };
            row.Add(btn);
            return row;
        }

        private void RefreshDuelPickerList()
        {
            if (_duelPickerListVE == null) return;
            _duelPickerListVE.Clear();

            var pm = GameApi.Players;
            var nm = Unity.Netcode.NetworkManager.Singleton;
            ulong localId = nm != null ? nm.LocalClientId : ulong.MaxValue;

            if (pm == null)
            {
                var err = new UITK.Label("PlayerManager unavailable.");
                err.style.fontSize = 11; err.style.color = TextDim;
                ForceUIFont(err);
                _duelPickerListVE.Add(err);
                return;
            }

            int added = 0;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null || p.Username == null) continue;
                if (p.OwnerClientId == localId) continue;   // skip self — can't duel yourself
                string name = p.Username.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                _duelPickerListVE.Add(BuildDuelPickerRow(name, p.Team, p.OwnerClientId));
                added++;
            }

            if (added == 0)
            {
                var empty = new UITK.Label("No other players connected.");
                empty.style.fontSize = 11; empty.style.color = TextDim;
                empty.style.marginTop = 4;
                ForceUIFont(empty);
                _duelPickerListVE.Add(empty);
            }
        }

        private UITK.VisualElement BuildDuelPickerRow(string username, PlayerTeam team, ulong clientId)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.marginBottom = 4;
            row.style.backgroundColor = new UITK.StyleColor(RowBg);
            row.style.paddingLeft = 12; row.style.paddingRight = 8;
            row.style.paddingTop = 6;   row.style.paddingBottom = 6;
            row.style.borderTopLeftRadius = ROW_RADIUS; row.style.borderTopRightRadius = ROW_RADIUS;
            row.style.borderBottomLeftRadius = ROW_RADIUS; row.style.borderBottomRightRadius = ROW_RADIUS;

            // Team chip — visual cue about who can actually duel (the
            // server enforces one Blue + one Red).
            var chip = new UITK.Label(team == PlayerTeam.Blue ? "B" : team == PlayerTeam.Red ? "R" : "·");
            chip.style.fontSize = 10;
            chip.style.unityFontStyleAndWeight = FontStyle.Bold;
            chip.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            chip.style.width = 18; chip.style.height = 18;
            chip.style.borderTopLeftRadius = 9; chip.style.borderTopRightRadius = 9;
            chip.style.borderBottomLeftRadius = 9; chip.style.borderBottomRightRadius = 9;
            chip.style.marginRight = 8;
            chip.style.color = TextPrimary;
            chip.style.backgroundColor = new UITK.StyleColor(
                team == PlayerTeam.Blue ? new Color(0.30f, 0.45f, 0.85f, 1f)
              : team == PlayerTeam.Red  ? new Color(0.80f, 0.30f, 0.30f, 1f)
                                         : (Color)ChipBg);
            ForceUIFont(chip);
            row.Add(chip);

            var nameLabel = new UITK.Label(username);
            nameLabel.style.fontSize = 13;
            nameLabel.style.color = TextPrimary;
            nameLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            nameLabel.style.flexGrow = 1; nameLabel.style.flexShrink = 1; nameLabel.style.minWidth = 0;
            ForceUIFont(nameLabel);
            row.Add(nameLabel);

            var invite = new UITK.Button();
            invite.text = _pickerActionLabel;
            invite.style.height = 26;
            invite.style.minWidth = 90; invite.style.maxWidth = 90;
            invite.style.paddingLeft = 0; invite.style.paddingRight = 0;
            invite.style.paddingTop = 0; invite.style.paddingBottom = 0;
            invite.style.borderTopLeftRadius = 13; invite.style.borderTopRightRadius = 13;
            invite.style.borderBottomLeftRadius = 13; invite.style.borderBottomRightRadius = 13;
            SetBorderWidth(invite, 1f);
            // Kick mode tints the action button red so it reads as destructive.
            Color rowAccent = _pickerKickMode ? Danger : Accent;
            SetBorderColor(invite, rowAccent);
            invite.style.backgroundColor = new UITK.StyleColor(_pickerKickMode
                ? new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f)
                : AccentDim);
            invite.style.color = TextPrimary;
            invite.style.unityFontStyleAndWeight = FontStyle.Bold;
            invite.style.fontSize = 11;
            invite.style.letterSpacing = 2;
            invite.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            invite.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(invite);
            AddButtonFlash(invite);
            ulong clientIdSnapshot = clientId;
            var clickHandler = _pickerOnInviteClick;
            bool isLobbyMode = _pickerIsLobbyMode;
            invite.clicked += () =>
            {
                try { clickHandler?.Invoke(clientIdSnapshot, username); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Picker invite handler threw: " + ex.Message); }
                HideDuelPickerModal();
                // Lobby mode keeps the F1 menu open so the host watches
                // the queue refresh in the side panel.  Legacy mode hides
                // the F1 menu (the player teleports immediately on accept).
                if (!isLobbyMode) HideUI();
            };
            row.Add(invite);
            return row;
        }

        // Restyle the pill on a single row to its current START/STOP state.
        // Pulled out of BuildActivityButtonRow so ActivityHud's state-change
        // callback can flip the pill without rebuilding the row from scratch
        // (which would lose the closure binding to the click handler).
        private void StyleActivityPill(UITK.Button pill, int rowIndex)
        {
            if (pill == null) return;
            bool active = rowIndex >= 0 && rowIndex < _activityActive.Length && _activityActive[rowIndex];
            bool hasStop = rowIndex >= 0 && rowIndex < ACTIVITY_BUTTONS.Length
                           && !string.IsNullOrEmpty(ACTIVITY_BUTTONS[rowIndex].StopCommand);

            if (active && hasStop)
            {
                pill.text = "STOP";
                pill.style.backgroundColor = new UITK.StyleColor(new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f));
                pill.style.color = TextPrimary;
                SetBorderColor(pill, Danger);
            }
            else
            {
                pill.text = "START";
                pill.style.backgroundColor = new UITK.StyleColor(AccentDim);
                pill.style.color = TextPrimary;
                SetBorderColor(pill, Accent);
            }
        }

        private UITK.VisualElement BuildActivityButtonRow(int rowIndex)
        {
            var entry = ACTIVITY_BUTTONS[rowIndex];
            string label       = entry.Label;
            switch (label)
            {
                case "LEAGUE RACE 1": label = "League Race 1 - Time Trial";    break;
                case "LEAGUE RACE 2": label = "League Race 2 - Full Map Loop"; break;
                case "LEAGUE RACE 3": label = "League Race 3 - Up The Rapids"; break;
                case "LEAGUE RACE 4": label = "League Race 4 - Into The Cave"; break;
            }
            string description = entry.Description;
            string command     = entry.Command;
            string stopCommand = entry.StopCommand;
            // Mirrors BuildToggleRow's visual language so the Activities tab
            // looks like Settings: RowBg card with title + description on the
            // left, and a right-aligned "START" pill button on the right.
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

            if (!string.IsNullOrEmpty(description))
            {
                var desc = new UITK.Label(description);
                desc.style.fontSize = 11;
                desc.style.color = TextMuted;
                desc.style.marginTop = 2;
                desc.style.whiteSpace = UITK.WhiteSpace.Normal;
                ForceUIFont(desc);
                textCol.Add(desc);
            }

            row.Add(textCol);

            // Floating records tooltip — only for rows that actually track
            // a persistent PB / high score.  Wired AFTER row.Add(textCol)
            // so the row's hit area is fully assembled before we attach
            // pointer callbacks.  The tooltip element itself lives under
            // the UIDocument root (built in BuildRecordsTooltip) so it can
            // float OVER the panel and follow the cursor freely.
            if (RowTracksRecords(entry.Label))
            {
                string rowLbl = entry.Label;
                row.RegisterCallback<PointerEnterEvent>(e =>
                {
                    ShowRecordsTooltipAt(e.position, BuildRecordsTooltipText(rowLbl));
                });
                row.RegisterCallback<PointerMoveEvent>(e =>
                {
                    if (_recordsTooltip != null && _recordsTooltip.style.display == UITK.DisplayStyle.Flex)
                        PositionRecordsTooltip(e.position);
                });
                row.RegisterCallback<PointerLeaveEvent>(_ =>
                {
                    HideRecordsTooltip();
                });
            }

            // START / STOP pill — same dimensions / colour treatment as the
            // ON toggle pill in BuildToggleRow so the two tabs feel like
            // one design system.  Colour and label flip via StyleActivityPill
            // depending on the row's active state (driven by local toggle +
            // ActivityHud.OnStateChanged for target rows).
            var pill = new UITK.Button();
            pill.style.height = 32; pill.style.minWidth = 80; pill.style.maxWidth = 80;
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
            AddButtonFlash(pill);
            row.Add(pill);

            _activityPills[rowIndex] = pill;
            StyleActivityPill(pill, rowIndex);

            pill.clicked += () =>
            {
                bool wasActive = _activityActive[rowIndex];
                bool hasStop   = !string.IsNullOrEmpty(stopCommand);

                // STOP path — send the row's stop command, flip back to
                // START locally, and keep the UI open so the user can
                // immediately start another activity.  Prop-spawn rows
                // share /clearobjects as their stop, which wipes EVERY
                // spawned prop — reset all prop-row flags so the visual
                // matches what the server just did.
                if (wasActive && hasStop)
                {
                    // Lobby stop = leave (server cancels if host).
                    if (TryGetLobbyKindForStopSentinel(stopCommand, out var stopKind))
                    {
                        SendLobbyAction(2, stopKind, 0);
                        _activityActive[rowIndex] = false;
                        StyleActivityPill(pill, rowIndex);
                        return;
                    }

                    try { Net.OpenWorldNetworkSync.SendCommandToServer(stopCommand); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] Activity stop send failed: " + ex.Message); }

                    _activityActive[rowIndex] = false;
                    StyleActivityPill(pill, rowIndex);

                    if (stopCommand == "/clearobjects")
                        ResetPropRowsOnClearObjects();
                    return;
                }

                // Lobby START sentinels — open the activity's lobby
                // and auto-expand the side panel so the host can
                // immediately invite players.  Server-side
                // ActivityLobby.Open rejects (with a chat feedback) if
                // a lobby of that kind is already open.
                if (TryGetLobbyKindForOpenSentinel(command, out var openKind))
                {
                    // Route through RequestLobbyHost so darts /
                    // time-trial get their mode picker modal at
                    // HOST time instead of opening the lobby
                    // immediately with no mode chosen.
                    RequestLobbyHost(openKind, LeagueRaceNumberForSentinel(command));
                    return;
                }

                // Target-picker sentinel — open the EASY/MEDIUM/HARD
                // modal instead of dispatching anything to the server.
                // The modal sends the actual /targetX command on
                // selection; ActivityHud's state-change then flips this
                // row's pill to STOP via SyncActivityRowsFromHud.
                if (command == TARGET_PICKER_SENTINEL)
                {
                    ShowTargetDifficultyModal();
                    return;
                }

                // START path — send the row's start command, flip to STOP
                // (only if this row supports stop), then close the panel
                // so the countdown / spawn is visible on the HUD.
                try { Net.OpenWorldNetworkSync.SendCommandToServer(command); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Activity send failed: " + ex.Message); }

                if (hasStop)
                {
                    _activityActive[rowIndex] = true;
                    StyleActivityPill(pill, rowIndex);
                }
                HideUI();
            };

            return row;
        }

        // ── Records tooltip helpers ─────────────────────────────────────

        // One-shot tooltip element.  Built once during F1 panel setup,
        // parented to the UIDocument root so it can render OVER the panel
        // surface (it would be clipped if parented to _panel because the
        // panel uses overflow:Hidden for the scroll region).  PickingMode
        // is Ignore so the tooltip itself never blocks the underlying
        // activity row's click handler — the cursor passes straight
        // through.
        private void BuildRecordsTooltip(UITK.VisualElement root)
        {
            if (_recordsTooltip != null || root == null) return;

            _recordsTooltip = new UITK.VisualElement { name = "OWP_RecordsTooltip" };
            _recordsTooltip.style.position = UITK.Position.Absolute;
            _recordsTooltip.style.left = 0; _recordsTooltip.style.top = 0;
            _recordsTooltip.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _recordsTooltip.style.paddingLeft = 12; _recordsTooltip.style.paddingRight = 12;
            _recordsTooltip.style.paddingTop  = 7;  _recordsTooltip.style.paddingBottom = 7;
            _recordsTooltip.style.borderTopLeftRadius = 6; _recordsTooltip.style.borderTopRightRadius = 6;
            _recordsTooltip.style.borderBottomLeftRadius = 6; _recordsTooltip.style.borderBottomRightRadius = 6;
            SetBorderColor(_recordsTooltip, PanelBorder);
            SetBorderWidth(_recordsTooltip, 1f);
            _recordsTooltip.style.display = UITK.DisplayStyle.None;
            _recordsTooltip.pickingMode = UITK.PickingMode.Ignore;

            _recordsTooltipLabel = new UITK.Label();
            _recordsTooltipLabel.style.fontSize = 12;
            _recordsTooltipLabel.style.color = TextPrimary;
            _recordsTooltipLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            _recordsTooltipLabel.style.letterSpacing = 1;
            _recordsTooltipLabel.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            _recordsTooltipLabel.pickingMode = UITK.PickingMode.Ignore;
            ForceUIFont(_recordsTooltipLabel);
            _recordsTooltip.Add(_recordsTooltipLabel);

            root.Add(_recordsTooltip);
            // Bring to front: appending last places it above siblings, but
            // BringToFront also guarantees it sits above any LATER-added
            // root children (e.g. the lobby invite popup).
            _recordsTooltip.BringToFront();
        }

        private void ShowRecordsTooltipAt(Vector2 panelPos, string text)
        {
            if (_recordsTooltip == null || _recordsTooltipLabel == null) return;
            _recordsTooltipLabel.text = text ?? "";
            _recordsTooltip.style.display = UITK.DisplayStyle.Flex;
            _recordsTooltip.BringToFront();
            PositionRecordsTooltip(panelPos);
        }

        private void HideRecordsTooltip()
        {
            if (_recordsTooltip == null) return;
            _recordsTooltip.style.display = UITK.DisplayStyle.None;
        }

        // Position the tooltip near the cursor with a small offset so the
        // cursor doesn't cover the text.  Clamps against the UIDocument
        // root's panel bounds (NOT Screen.width/Height) so the tooltip
        // stays correct even when the runtime panel uses match-resolution
        // scaling — in that case panel coords are different from screen
        // pixels and clamping with Screen.* would let the tooltip clip.
        private void PositionRecordsTooltip(Vector2 panelPos)
        {
            if (_recordsTooltip == null) return;
            const float offsetX = 16f, offsetY = 16f;
            float x = panelPos.x + offsetX;
            float y = panelPos.y + offsetY;

            // Tooltip layout is only valid after the first measure.  Use
            // the resolvedStyle width/height if layout is still NaN /
            // zero (first show), else use layout.
            var tipLayout = _recordsTooltip.layout;
            float w = float.IsNaN(tipLayout.width)  ? 0f : tipLayout.width;
            float h = float.IsNaN(tipLayout.height) ? 0f : tipLayout.height;

            // Panel-space bounds come from the document root's layout.
            // Falls back to Screen.* if the root isn't measured yet — same
            //1:1 assumption that's true for unscaled runtime panels.
            float panelW = Screen.width;
            float panelH = Screen.height;
            var uiRoot = GameApi.UIRoot;
            if (uiRoot != null)
            {
                var rootLayout = uiRoot.layout;
                if (!float.IsNaN(rootLayout.width)  && rootLayout.width  > 0f) panelW = rootLayout.width;
                if (!float.IsNaN(rootLayout.height) && rootLayout.height > 0f) panelH = rootLayout.height;
            }

            float maxX = panelW - w - 4f;
            float maxY = panelH - h - 4f;
            if (x > maxX) x = maxX;
            if (y > maxY) y = maxY;
            if (x < 4f) x = 4f;
            if (y < 4f) y = 4f;

            _recordsTooltip.style.left = x;
            _recordsTooltip.style.top  = y;
        }

        // Which Activities-tab rows have a persistent PB / high-score?
        // Anything not listed here skips the hover-tooltip wiring entirely.
        private static bool RowTracksRecords(string rowLabel)
        {
            return rowLabel == "START TARGET"
                || rowLabel == "DARTS DUEL"
                || rowLabel == "SKEEBALL DUEL"
                || rowLabel == "TIME TRIAL"
                || rowLabel == "PARKOUR"
                || rowLabel == "PUCK OFF";
        }

        // Format the inline tooltip text for one activity row.  Composed
        // of two lines: "YOUR PB · …" from the local-player record cache,
        // and "LEADER · …" from the server-broadcast leaderboard snapshot.
        // Either line shows "none yet" when nothing's stored on that side.
        private static string BuildRecordsTooltipText(string rowLabel)
        {
            string yours  = BuildYourPbLine(rowLabel);
            string leader = BuildLeaderLine(rowLabel);
            // Two-line tooltip with a Unicode line break so the floating
            // popup grows downward naturally.
            return yours + "\n" + leader;
        }

        private static string BuildYourPbLine(string rowLabel)
        {
            var r = Net.ClientPlayerRecords.MyRecord;
            var parts = new System.Collections.Generic.List<string>();
            if (r != null)
            {
                switch (rowLabel)
                {
                    case "START TARGET":
                        if (r.targetEasyMaxHits > 0) parts.Add("Easy " + r.targetEasyMaxHits);
                        if (r.targetMaxHits     > 0) parts.Add("Med "  + r.targetMaxHits);
                        if (r.targetHardMaxHits > 0) parts.Add("Hard " + r.targetHardMaxHits);
                        break;
                    case "DARTS DUEL":
                        if (r.dartsBestHighScore > 0) parts.Add("HiScore " + r.dartsBestHighScore);
                        if (r.dartsBestDartsBust      > 0) parts.Add("Bust "  + r.dartsBestDartsBust      + "d");
                        if (r.dartsBestDartsNoBust    > 0) parts.Add("NoBust " + r.dartsBestDartsNoBust   + "d");
                        break;
                    case "SKEEBALL DUEL":
                        if (r.skeeballHigh6  > 0) parts.Add("6 "  + r.skeeballHigh6);
                        if (r.skeeballHigh9  > 0) parts.Add("9 "  + r.skeeballHigh9);
                        if (r.skeeballHigh16 > 0) parts.Add("16 " + r.skeeballHigh16);
                        break;
                    case "TIME TRIAL":
                        if (r.timeTrialBestNormal > 0f) parts.Add("Normal " + FormatPbTime(r.timeTrialBestNormal));
                        if (r.timeTrialBestHard   > 0f) parts.Add("Hard "   + FormatPbTime(r.timeTrialBestHard));
                        break;
                    case "PARKOUR":
                        if (r.parkourBestTime > 0f) parts.Add(FormatPbTime(r.parkourBestTime));
                        if (r.hasParkourMmr) parts.Add(FormatMmrValue(r.parkourMmr) + " MMR");
                        break;
                    case "PUCK OFF":
                        if (r.hasPuckOffMmr) parts.Add(FormatMmrValue(r.puckOffMmr) + " MMR");
                        break;
                }
            }
            // Two prefixes ("YOUR PB" / "LEADER ") are padded to 7 chars
            // so the two-line tooltip's columns line up vertically.
            return parts.Count > 0 ? "YOUR PB · " + string.Join("   ", parts) : "YOUR PB · none yet";
        }

        private static string BuildLeaderLine(string rowLabel)
        {
            var lb = Net.ClientLeaderboard.Snapshot;
            var parts = new System.Collections.Generic.List<string>();
            if (lb != null)
            {
                switch (rowLabel)
                {
                    case "START TARGET":
                        if (lb.tgEasyHits > 0) parts.Add("Easy " + lb.tgEasyHits + " " + lb.tgEasyName);
                        if (lb.tgMedHits  > 0) parts.Add("Med "  + lb.tgMedHits  + " " + lb.tgMedName);
                        if (lb.tgHardHits > 0) parts.Add("Hard " + lb.tgHardHits + " " + lb.tgHardName);
                        break;
                    case "DARTS DUEL":
                        if (lb.dtHiScore > 0) parts.Add("HiScore " + lb.dtHiScore + " " + lb.dtHiScoreName);
                        if (lb.dtBustDarts      > 0) parts.Add("Bust "  + lb.dtBustDarts      + "d " + lb.dtBustName);
                        if (lb.dtNoBustDarts    > 0) parts.Add("NoBust " + lb.dtNoBustDarts   + "d " + lb.dtNoBustName);
                        break;
                    case "SKEEBALL DUEL":
                        if (lb.sk6Score  > 0) parts.Add("6 "  + lb.sk6Score  + " " + lb.sk6Name);
                        if (lb.sk9Score  > 0) parts.Add("9 "  + lb.sk9Score  + " " + lb.sk9Name);
                        if (lb.sk16Score > 0) parts.Add("16 " + lb.sk16Score + " " + lb.sk16Name);
                        break;
                    case "TIME TRIAL":
                        if (lb.ttNormalSec > 0f) parts.Add("Normal " + FormatPbTime(lb.ttNormalSec) + " " + lb.ttNormalName);
                        if (lb.ttHardSec   > 0f) parts.Add("Hard "   + FormatPbTime(lb.ttHardSec)   + " " + lb.ttHardName);
                        break;
                    case "PARKOUR":
                    case "PUCK OFF":
                        string board = rowLabel == "PARKOUR" ? lb.parkourMmrTop10 : lb.puckOffMmrTop10;
                        if (!string.IsNullOrEmpty(board)) parts.Add("MMR leaderboard in STANDINGS");
                        break;
                }
            }
            return parts.Count > 0 ? "LEADER  · " + string.Join("   ", parts) : "LEADER  · none yet";
        }

        private static string FormatPbTime(float seconds)
        {
            if (seconds >= 60f)
            {
                int total = Mathf.FloorToInt(seconds);
                return (total / 60) + ":" + (total % 60).ToString("D2");
            }
            return seconds.ToString("0.0") + "s";
        }

        // When the user (or a sibling row's stop) sends /clearobjects, the
        // server wipes every spawned prop — so every prop-spawn row's
        // toggle state goes false.  Walks the button table and resets any
        // row whose stop command is /clearobjects.
        private void ResetPropRowsOnClearObjects()
        {
            if (_activityActive == null || _activityPills == null) return;
            for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
            {
                if (ACTIVITY_BUTTONS[i].StopCommand != "/clearobjects") continue;
                _activityActive[i] = false;
                if (_activityPills[i] != null) StyleActivityPill(_activityPills[i], i);
            }
        }

        // Called from ActivityHud.OnStateChanged.  Walks the target rows
        // (those with a TargetVariants tag) and aligns their active flag
        // with whether the HUD is currently showing any of the listed
        // variants — so a target session that auto-expires (5-min timer)
        // or is ended by a server-side teardown flips the button back to
        // START without the user having to click STOP.
        internal void SyncActivityRowsFromHud()
        {
            if (_activityActive == null || _activityPills == null) return;
            string hudLabel = UI.ActivityHud.Instance != null ? UI.ActivityHud.Instance.ActiveLabel : null;
            for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
            {
                string[] variants = ACTIVITY_BUTTONS[i].TargetVariants;
                if (variants == null || variants.Length == 0) continue;
                bool shouldBeActive = false;
                if (!string.IsNullOrEmpty(hudLabel))
                {
                    for (int v = 0; v < variants.Length; v++)
                    {
                        if (variants[v] == hudLabel) { shouldBeActive = true; break; }
                    }
                }
                if (_activityActive[i] == shouldBeActive) continue;
                _activityActive[i] = shouldBeActive;
                if (_activityPills[i] != null) StyleActivityPill(_activityPills[i], i);
            }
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

        private void TrackLocalPlaytimeActivity()
        {
            if (!AnyPlayerInputThisFrame()) return;
            if (Time.unscaledTime < _nextPlaytimeActivityReportAt) return;
            _nextPlaytimeActivityReportAt = Time.unscaledTime + 2f;
            Net.OpenWorldNetworkSync.ReportLocalPlayerActivity();
        }

        private float _nextPlaytimeActivityReportAt;

        private static bool AnyPlayerInputThisFrame()
        {
            var kb = Keyboard.current;
            if (kb != null && (kb.anyKey.wasPressedThisFrame || kb.anyKey.isPressed)) return true;

            var mouse = Mouse.current;
            if (mouse != null &&
                ((mouse.delta.ReadValue().sqrMagnitude > 1f) ||
                 mouse.leftButton.isPressed || mouse.rightButton.isPressed ||
                 mouse.middleButton.isPressed ||
                 (mouse.forwardButton?.isPressed ?? false) ||
                 (mouse.backButton?.isPressed ?? false) ||
                 mouse.scroll.ReadValue().sqrMagnitude > 0f))
                return true;

            foreach (var gamepad in Gamepad.all)
            {
                if (gamepad.leftStick.ReadValue().sqrMagnitude > 0.04f ||
                   gamepad.rightStick.ReadValue().sqrMagnitude > 0.04f ||
                   gamepad.dpad.ReadValue().sqrMagnitude > 0f ||
                   gamepad.buttonSouth.isPressed || gamepad.buttonEast.isPressed ||
                   gamepad.buttonWest.isPressed || gamepad.buttonNorth.isPressed ||
                   gamepad.leftShoulder.isPressed || gamepad.rightShoulder.isPressed ||
                   gamepad.startButton.isPressed || gamepad.selectButton.isPressed ||
                   gamepad.leftTrigger.ReadValue() > 0.1f || gamepad.rightTrigger.ReadValue() > 0.1f)
                   return true;
            }

            var touchscreen = Touchscreen.current;
            return touchscreen != null &&
                   (touchscreen.primaryTouch.press.wasPressedThisFrame ||
                   touchscreen.primaryTouch.delta.ReadValue().sqrMagnitude > 1f);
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

                string cmd = kvp.Value;
                if (string.Equals(cmd, "/owp_freeblade", StringComparison.OrdinalIgnoreCase))
                {
                    // Client-side input toggle — handled locally, never sent to
                    // the server (unlike the CMM/chat-routed gameplay binds).
                    bool on = FreeBlade.Toggle();
                    Debug.Log("[OWP] Free blade toggled: " + (on ? "ON" : "OFF"));
                    continue;
                }
                TrySendChat(DecorateCommand(cmd));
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
            // Unity's Input System orders the Digit* values as Digit1..Digit9
            // then Digit0 (Digit0 is at the END, not the start), so the naive
            // `Digit0 + (Alpha - Alpha0)` arithmetic landed on garbage keys
            // for the 1-9 row digits — only the 0 key bound correctly.
            if (kc == KeyCode.Alpha0)                           return Key.Digit0;
            if (kc >= KeyCode.Alpha1 && kc <= KeyCode.Alpha9)   return (Key)((int)Key.Digit1  + (kc - KeyCode.Alpha1));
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
            if (t == UiTab.Standings) BuildStandingsSection();
            _welcomeSectionVE.style.display    = (t == UiTab.Welcome)    ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _activitiesSectionVE.style.display = (t == UiTab.Activities) ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _standingsSectionVE.style.display = (t == UiTab.Standings) ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _bindsSectionVE.style.display      = (t == UiTab.Binds)      ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _settingsSectionVE.style.display   = (t == UiTab.Settings)   ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            SetTabVisual(_tabWelcome,    _activeTab == UiTab.Welcome);
            SetTabVisual(_tabActivities, _activeTab == UiTab.Activities);
            SetTabVisual(_tabStandings, _activeTab == UiTab.Standings);
            SetTabVisual(_tabBinds,      _activeTab == UiTab.Binds);
            SetTabVisual(_tabSettings,   _activeTab == UiTab.Settings);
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
                var chat = GameApi.Find<UIChat>();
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
                GameApi.SendChatMessage(text);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Chat send failed: " + ex.Message);
            }
        }
    }
}
