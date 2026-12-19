using System;
using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    /// <summary>
    /// Lobby UI partial of <see cref="OWPUI"/>.  Adds:
    ///   - A pull-out side tab anchored to the screen's right edge
    ///     that lists every open activity lobby.  Hosts can invite
    ///     players + launch; non-members can join.  All actions go
    ///     through <see cref="OpenWorldNetworkSync.SendLobbyActionToServer"/>.
    ///   - A top-right "you've been invited" popup that mirrors the
    ///     existing darts-challenge popup but is lobby-kind aware.
    ///
    /// State refreshes from <see cref="OpenWorldNetworkSync.OnLobbySnapshotChanged"/>;
    /// the server broadcasts on every state mutation so the UI never
    /// polls.
    /// </summary>
    public partial class OWPUI
    {
        // ── Side panel + tab ────────────────────────────────────────

        private UITK.VisualElement _lobbyTab;       // collapsed strip on screen edge
        private UITK.Label         _lobbyTabLabel;  // always reads "LOBBIES"
        private UITK.Label         _lobbyTabCount;  // activity-count badge: open lobbies + live games (hidden when 0)
        private UITK.VisualElement _lobbyPanel;     // expanded content panel
        private UITK.VisualElement _lobbyList;      // scrollview content host
        private bool               _lobbyPanelExpanded;
        // Tracks whether the local player hosted any lobby on the LAST
        // snapshot, so RefreshLobbyUI can fire a one-shot "you just became
        // a host" action (auto-open F1 + expand the lobby panel) on the
        // false→true edge rather than every snapshot while hosting.
        private bool               _wasHostingAnyLobby;

        // Live-card dynamic labels, keyed by activity kind.  Populated by
        // BuildRunningActivityRow and updated IN PLACE by
        // RefreshRunningActivityDetail so the ~1s running-activity
        // broadcast refreshes elapsed / score / players without a full
        // _lobbyList rebuild (which would reset the ScrollView offset).
        private readonly Dictionary<LobbyKind, UITK.Label> _runningElapsedLabels = new Dictionary<LobbyKind, UITK.Label>();
        private readonly Dictionary<LobbyKind, UITK.Label> _runningScoreLabels   = new Dictionary<LobbyKind, UITK.Label>();
        private readonly Dictionary<LobbyKind, UITK.Label> _runningPlayersLabels = new Dictionary<LobbyKind, UITK.Label>();
        private readonly Dictionary<LobbyKind, UITK.Label> _runningModeLabels    = new Dictionary<LobbyKind, UITK.Label>();
        // Whether each LIVE card was built with a KICK button (host/admin).
        // The host-id that grants kick rights arrives in the detail packet,
        // which can land AFTER the card was first built — so a change here
        // forces a rebuild (see RefreshRunningActivityDetail) instead of the
        // button silently never appearing for the whole match.
        private readonly Dictionary<LobbyKind, bool> _runningCardCanKick = new Dictionary<LobbyKind, bool>();
        // Same idea for the Pucklympics host's SKIP button.
        private readonly Dictionary<LobbyKind, bool> _runningCardCanRequestSkip = new Dictionary<LobbyKind, bool>();

        // ── Pucklympics overlays (top-right) ────────────────────────
        private UITK.VisualElement _pucklympicsScoreboard;
        private UITK.Label         _pucklympicsScoreboardText;
        private UITK.VisualElement _pucklympicsPrompt;
        private UITK.Label         _pucklympicsPromptText;
        private byte               _pucklympicsPromptMode;   // Pucklympics.Prompt*; 0 = hidden

        // ── Parkour "CTRL R to respawn" prompt ──────────────────────
        private UITK.VisualElement _parkourRespawnPrompt;
        public bool ParkourRespawnPromptVisible => _parkourRespawnPrompt != null
            && _parkourRespawnPrompt.style.display == UITK.DisplayStyle.Flex;

        // Close the UI when an activity starts (set from the network
        // callback, acted on in Update on the main thread).
        private volatile bool _activityStartUiClosePending;
        private byte _lastObservedActivityMask;

        // ── Invite popup (sibling of darts challenge popup) ─────────
        private UITK.VisualElement _lobbyInvitePopup;
        private UITK.Label         _lobbyInviteLabel;
        private LobbyKind          _lobbyInviteKind;

        // ── Queue-area prompt (floating popup shown while the local
        //    player is standing inside an activity's QueueArea OR is
        //    currently a member/host of any open lobby).  Mirrors the
        //    lobby-invite popup styling but lives at bottom-center.
        //    Buttons rebuild on every state change.
        private UITK.VisualElement _queuePromptPanel;
        private UITK.Label         _queuePromptTitle;
        private UITK.Label         _queuePromptStatus;
        private UITK.VisualElement _queuePromptButtonRow;
        private UITK.Label         _queuePromptHint;
        // Which activity's queue volume the local player is currently
        // inside, if any.  null when outside every authored area.
        private LobbyKind?         _queuePromptCurrentKind;
        // The kind currently being rendered in the popup.  May be set
        // even when _queuePromptCurrentKind is null — e.g. when the
        // player has joined a lobby and walked away from the queue
        // area, the popup still shows that lobby's info so they can
        // launch / leave from anywhere.  Hotkey handling reads this.
        private LobbyKind?         _queuePromptShownKind;
        // User-dismissed-via-× state.  The dismissal sticks until the
        // underlying (kind, lobby state) signature changes, at which
        // point the popup re-appears so the player notices state
        // transitions (someone joined, host launched, etc.).
        private bool               _queuePromptDismissed;
        private string             _queuePromptDismissedSig;
        // Tracks what action each hotkey currently maps to — set by
        // RefreshQueuePrompt and consumed by Update's keyboard handler.
        public bool QueuePromptHostAvailable    { get; private set; }
        public bool QueuePromptJoinAvailable    { get; private set; }
        public bool QueuePromptLaunchAvailable  { get; private set; }
        public bool QueuePromptLeaveAvailable   { get; private set; }
        public bool QueuePromptCancelAvailable  { get; private set; }
        public bool QueuePromptVisible => _queuePromptPanel != null
                                           && _queuePromptPanel.style.display == UITK.DisplayStyle.Flex;

        // ── Leave-Game prompt (floating popup shown while the local
        //    player is a PARTICIPANT in a running minigame but has
        //    skated out of that game's queue/play area).  Mirrors the
        //    queue-prompt styling + position (bottom-center).  The two
        //    never overlap: the queue prompt hard-hides during a running
        //    activity, and this one only shows during one.
        private UITK.VisualElement _leaveGamePanel;
        private UITK.Label         _leaveGameTitle;
        private UITK.Label         _leaveGameStatus;
        // The kind currently rendered (read by the K hotkey).  null when
        // the prompt is hidden.
        private LobbyKind?         _leaveGameShownKind;
        // User-dismissed-via-× state.  Resets when the player re-enters
        // their play area (so leaving again re-prompts) or the game ends.
        private bool               _leaveGameDismissed;
        // Wallclock (unscaled) the player first crossed out of the play
        // area; 0 while inside.  Drives the short anti-flicker debounce.
        private float              _leaveGameOutsideSinceAbs;
        private const float        LeaveGameDebounceSec = 1.0f;
        public bool LeaveGamePromptVisible => _leaveGamePanel != null
                                              && _leaveGamePanel.style.display == UITK.DisplayStyle.Flex;

        // ── Respawn-puck start tip (transient floating popup shown for a
        //    few seconds when a minigame begins, reminding the player how
        //    to get a fresh puck).  Same bottom-center popup styling as the
        //    queue / leave-game prompts, sat a notch higher so it never
        //    overlaps them.  Driven entirely by a server-sent CMM
        //    (OpenWorldNetworkSync.RespawnTip) routed through ShowRespawnTip;
        //    auto-hides on its own timer.
        private UITK.VisualElement _respawnTipPanel;
        private UITK.Label         _respawnTipTitle;
        private UITK.Label         _respawnTipStatus;
        // Unscaled-time wallclock at which the tip auto-hides; 0 when hidden.
        private float              _respawnTipHideAtAbs;

        // ── Idle-puck nudge (server-driven; "press [key] to spawn a puck"
        //    shown after >10s with no puck touch, plus a "don't show again"
        //    opt-out checkbox).  Distinct from the respawn-tip above: it's
        //    INTERACTIVE (the checkbox is clickable when the cursor is free
        //    — i.e. when F1 is open) and stays visible whether or not F1 is
        //    open so the checkbox is reachable.  Opt-out persists locally in
        //    PlayerPrefs, so the server's cheap, infrequent push is simply
        //    ignored once the player ticks the box.
        private UITK.VisualElement _idleSpawnPromptPanel;
        private UITK.Label         _idleSpawnPromptStatus;
        private UITK.Label         _idleSpawnPromptCheckMark;   // "✓" shown when opted out
        private float              _idleSpawnPromptHideAtAbs;
        private const string       IdleSpawnPromptOptOutKey = "OWP_HideIdleSpawnPrompt";
        private static bool IdleSpawnPromptOptedOut
            => PlayerPrefs.GetInt(IdleSpawnPromptOptOutKey, 0) == 1;

        // ── Invite-picker modal (host clicks INVITE → picks a player) ─
        // Reuses the existing duel-picker overlay (BuildDuelPickerRow
        // etc.) by routing through OpenLobbyInvitePicker.

        private void BuildLobbySideUI(UITK.VisualElement root)
        {
            BuildPucklympicsScoreboard(root);
            BuildPucklympicsPrompt(root);
            BuildLobbyInvitePopup(root);
            BuildQueuePromptPanel(root);
            BuildLeaveGamePanel(root);
            BuildRespawnTipPanel(root);
            BuildParkourRespawnPrompt(root);
            BuildIdleSpawnPromptPanel(root);
            BuildLobbySidePanel(root);

            // Subscribe to server snapshots — fires every time someone
            // joins / leaves / launches / cancels.  Idempotent
            // subscribe: -= then += so multiple BuildUI calls don't
            // pile up handlers (re-binds happen on scene change).
            OpenWorldNetworkSync.OnLobbySnapshotChanged -= RefreshLobbyUI;
            OpenWorldNetworkSync.OnLobbySnapshotChanged += RefreshLobbyUI;
            OpenWorldNetworkSync.OnLobbySnapshotChanged -= RefreshQueuePrompt;
            OpenWorldNetworkSync.OnLobbySnapshotChanged += RefreshQueuePrompt;

            // Active-activity state — drives the "RUNNING — Cancel" row
            // and suppresses the queue prompt during a live trial.
            OpenWorldNetworkSync.OnActiveActivityChanged -= RefreshLobbyUI;
            OpenWorldNetworkSync.OnActiveActivityChanged += RefreshLobbyUI;
            OpenWorldNetworkSync.OnActiveActivityChanged -= RefreshQueuePrompt;
            OpenWorldNetworkSync.OnActiveActivityChanged += RefreshQueuePrompt;
            _lastObservedActivityMask = OpenWorldNetworkSync.ActiveActivityMask;
            OpenWorldNetworkSync.OnActiveActivityChanged -= QueueUiCloseOnActivityStart;
            OpenWorldNetworkSync.OnActiveActivityChanged += QueueUiCloseOnActivityStart;

            // Leave-game prompt: driven by the per-frame PollQueueAreaPresence
            // (main thread) plus ActivityHud.OnStateChanged for instant
            // teardown when the local player's game ends.  Deliberately NOT
            // subscribed to OnActiveActivityChanged — that event fires from
            // the CMM handler on the NETWORK thread (unlike the deferred
            // lobby-snapshot path), and RefreshLeaveGamePrompt reads a
            // Unity transform + mutates UI Toolkit, neither of which is
            // safe off the main thread.  The prompt never reads the
            // active-activity mask anyway, so nothing is lost.  OnStateChanged
            // fires from the main-thread PendingActivities drain, so it's safe.
            UI.ActivityHud.OnStateChanged -= RefreshLeaveGamePrompt;
            UI.ActivityHud.OnStateChanged += RefreshLeaveGamePrompt;
            // Rebuild the side panel too when the local player's participant
            // state flips: the LIVE-card LEAVE button is gated on
            // ActivityHud.ParticipantKind, which the per-client activity
            // message sets — and that can land AFTER the active-activity mask
            // (which built the card).  Without this the card stays stale and
            // the participant never sees their LEAVE button.  OnStateChanged
            // fires only on activity begin/end (not per score tick), so the
            // extra rebuild is cheap and won't churn the scroll position.
            UI.ActivityHud.OnStateChanged -= RefreshLobbyUI;
            UI.ActivityHud.OnStateChanged += RefreshLobbyUI;

            // Admin status can arrive via CMM after the panel is built —
            // rebuild so the running-activity CANCEL button (admin-only)
            // appears / disappears the moment it flips.
            OpenWorldNetworkSync.OnLocalAdminChanged -= RefreshLobbyUI;
            OpenWorldNetworkSync.OnLocalAdminChanged += RefreshLobbyUI;

            // Running-activity detail (players / mode / score / elapsed)
            // arrives ~1s while a match runs.  Update the LIVE cards in
            // place rather than rebuilding the list, so a live match
            // doesn't reset the player's scroll position every second.
            OpenWorldNetworkSync.OnRunningActivitiesChanged -= RefreshRunningActivityDetail;
            OpenWorldNetworkSync.OnRunningActivitiesChanged += RefreshRunningActivityDetail;

            RefreshLobbyUI();
            RefreshQueuePrompt();
        }

        // ─────────────────────────────────────────────────────────────
        // Side panel
        // ─────────────────────────────────────────────────────────────

        // Heights of the tab strip + panel.  Used by
        // UpdateLobbyTranslate to position both via translate from
        // the screen-center anchor the F1 panel itself uses, so the
        // tab + panel stay flush against the F1 menu regardless of
        // any UIDocument PanelScaler.
        private const float LobbyTabHeight = 180f;
        private const float LobbyTabWidth  = 28f;

        private void BuildLobbySidePanel(UITK.VisualElement root)
        {
            // Anchor scheme: both the tab and the expanded panel
            // sit at left=50%/top=50% of the root, then shift to
            // their final position via translate.  This matches the
            // _panel's own positioning (translate(-50%, -50%)) so
            // they stay aligned through any panel-scale transform.
            // UpdateLobbyTranslate computes the correct translate
            // for the current collapsed/expanded state.
            _lobbyTab = new UITK.VisualElement { name = "OWP_LobbyTab" };
            _lobbyTab.style.position = UITK.Position.Absolute;
            _lobbyTab.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyTab.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyTab.style.width  = LobbyTabWidth;
            _lobbyTab.style.height = LobbyTabHeight;
            _lobbyTab.style.paddingTop = 12; _lobbyTab.style.paddingBottom = 12;
            _lobbyTab.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyTab.style.borderTopRightRadius = 10; _lobbyTab.style.borderBottomRightRadius = 10;
            SetBorderColor(_lobbyTab, Accent);
            SetBorderWidth(_lobbyTab, 1f);
            _lobbyTab.style.display = UITK.DisplayStyle.None;
            _lobbyTab.style.alignItems = UITK.Align.Center;
            _lobbyTab.style.justifyContent = UITK.Justify.Center;
            _lobbyTab.pickingMode = UITK.PickingMode.Position;

            _lobbyTabLabel = new UITK.Label("LOBBIES");
            _lobbyTabLabel.style.color = Accent;
            _lobbyTabLabel.style.fontSize = 12;
            _lobbyTabLabel.style.letterSpacing = 4;
            _lobbyTabLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            // Rotate the label so the text reads vertically.
            _lobbyTabLabel.style.rotate = new UITK.StyleRotate(new UITK.Rotate(-90f));
            _lobbyTabLabel.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(_lobbyTabLabel);

            // Activity count (open lobbies + live games), shown as a small
            // pill at the TOP of the tab — a separate element so the "LOBBIES"
            // label below never has to change.  Hidden entirely when there's
            // no activity.
            _lobbyTabCount = new UITK.Label("");
            _lobbyTabCount.style.color = new UITK.StyleColor(new Color(0.06f, 0.07f, 0.09f, 1f));
            _lobbyTabCount.style.fontSize = 11;
            _lobbyTabCount.style.unityFontStyleAndWeight = FontStyle.Bold;
            _lobbyTabCount.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            _lobbyTabCount.style.backgroundColor = new UITK.StyleColor(Accent);
            _lobbyTabCount.style.borderTopLeftRadius = 8; _lobbyTabCount.style.borderTopRightRadius = 8;
            _lobbyTabCount.style.borderBottomLeftRadius = 8; _lobbyTabCount.style.borderBottomRightRadius = 8;
            // Pin to the TOP of the tab (absolute) so the rotated LOBBIES
            // label — whose layout box is short but whose text is visually
            // ~80px tall — can't overlap it.  left+right both set centre it.
            _lobbyTabCount.style.position = UITK.Position.Absolute;
            _lobbyTabCount.style.top = 5; _lobbyTabCount.style.left = 4; _lobbyTabCount.style.right = 4;
            _lobbyTabCount.style.paddingTop = 1; _lobbyTabCount.style.paddingBottom = 1;
            _lobbyTabCount.style.display = UITK.DisplayStyle.None;
            ForceUIFont(_lobbyTabCount);
            _lobbyTab.Add(_lobbyTabCount);

            _lobbyTab.Add(_lobbyTabLabel);

            _lobbyTab.RegisterCallback<UITK.PointerUpEvent>(evt =>
            {
                _lobbyPanelExpanded = !_lobbyPanelExpanded;
                if (_lobbyPanel != null)
                    _lobbyPanel.style.display = _lobbyPanelExpanded ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                UpdateLobbyTranslate();
                _lobbyTab.BringToFront();
                _lobbyPanel?.BringToFront();
                evt.StopPropagation();
            });

            root.Add(_lobbyTab);

            // Expanded panel: ~340px wide, sits just right of the tab.
            // Same anchor-and-translate scheme as _lobbyTab so it
            // stays flush against the F1 menu regardless of scaling.
            _lobbyPanel = new UITK.VisualElement { name = "OWP_LobbyPanel" };
            _lobbyPanel.style.position = UITK.Position.Absolute;
            _lobbyPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyPanel.style.width  = LobbyPanelWidth;
            // Compact mode — 1/4 smaller than the F1 panel's height
            // clamps (84% × 0.75 = 63%, 60% × 0.75 = 45%, 78% × 0.75 =
            // 58.5%).  Width drops by the same ratio in LobbyPanelWidth.
            _lobbyPanel.style.height    = new UITK.Length(63, UITK.LengthUnit.Percent);
            _lobbyPanel.style.minHeight = new UITK.Length(45, UITK.LengthUnit.Percent);
            _lobbyPanel.style.maxHeight = new UITK.Length(58.5f, UITK.LengthUnit.Percent);
            _lobbyPanel.style.paddingLeft = 14; _lobbyPanel.style.paddingRight = 14;
            _lobbyPanel.style.paddingTop  = 12; _lobbyPanel.style.paddingBottom = 12;
            _lobbyPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyPanel.style.borderTopRightRadius = 12; _lobbyPanel.style.borderBottomRightRadius = 12;
            SetBorderColor(_lobbyPanel, PanelBorder);
            SetBorderWidth(_lobbyPanel, 1f);
            _lobbyPanel.style.display = UITK.DisplayStyle.None;
            _lobbyPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var hdr = new UITK.Label("ACTIVITY LOBBIES");
            hdr.style.fontSize = 12;
            hdr.style.color = TextDim;
            hdr.style.unityFontStyleAndWeight = FontStyle.Bold;
            hdr.style.letterSpacing = 3;
            hdr.style.marginBottom = 8;
            ForceUIFont(hdr);
            _lobbyPanel.Add(hdr);

            var scroll = new UITK.ScrollView
            {
                verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
            };
            // Bound the ScrollView to the panel's leftover height so it
            // actually SCROLLS when there are many open / queued / live
            // rows.  With an auto flex-basis the ScrollView would resolve
            // to its full content height and merely get clipped by the
            // panel's maxHeight — no scrollbar, rows lost off the bottom.
            // flexBasis:0 + flexGrow:1 + flexShrink:1 + minHeight:0 make
            // it fill the space between the header and footer and scroll
            // its overflow instead.
            scroll.style.flexGrow   = 1;
            scroll.style.flexShrink = 1;
            scroll.style.flexBasis  = 0;
            scroll.style.minHeight  = 0;
            _lobbyPanel.Add(scroll);

            _lobbyList = new UITK.VisualElement();
            // Content host must not stretch — it sizes to its children so
            // the ScrollView sees real overflow to scroll.
            _lobbyList.style.flexShrink = 0;
            scroll.Add(_lobbyList);

            // Footer help text — explains the "open" buttons on the
            // Activities tab.  Small, dim.
            var help = new UITK.Label("Open a lobby from the ACTIVITIES tab.");
            help.style.fontSize = 10;
            help.style.color = TextDim;
            help.style.marginTop = 8;
            help.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(help);
            _lobbyPanel.Add(help);

            root.Add(_lobbyPanel);
        }

        /// <summary>
        /// Show/hide the lobby side UI to match the F1 menu visibility.
        /// Called from <see cref="ShowUI"/> / <see cref="HideUI"/>.
        /// </summary>
        internal void SetLobbySideUIVisible(bool visible)
        {
            if (_lobbyTab != null)
                _lobbyTab.style.display = visible ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (!visible && _lobbyPanel != null)
            {
                _lobbyPanel.style.display = UITK.DisplayStyle.None;
                _lobbyPanelExpanded = false;
            }
            if (visible)
            {
                UpdateLobbyTranslate();
                _lobbyTab?.BringToFront();
                _lobbyPanel?.BringToFront();
            }
            // F1-visibility flip changes the queue prompt's suppression
            // gate.  The per-frame PollQueueAreaPresence early-returns
            // when the player's queue-area kind hasn't changed, so
            // without an explicit refresh here the prompt would stay
            // visible through an F1 open (or invisible through a close)
            // until the next state mutation or area transition.
            RefreshQueuePrompt();
        }

        /// <summary>
        /// Computes the X/Y translate for both the tab and the
        /// expanded panel.  Both elements are anchored at left=50%,
        /// top=50% of the root (same as the F1 panel itself), so the
        /// translate just shifts them rightwards by half the F1
        /// panel's width — keeping them flush against the F1 menu
        /// without ever needing to read its layout.  Y centring is
        /// done via a percentage translate of the element's own
        /// height (the standard UITK centring trick).
        /// </summary>
        private void UpdateLobbyTranslate()
        {
            // Same clamp the F1 panel uses for its width (see
            // OWPUI.CreateUI).  Mirroring it keeps the lobby UI
            // glued to whatever width _panel resolves to.
            int panelWidth = Mathf.Clamp(Mathf.RoundToInt(Screen.width * 0.58f), 720, 1040);
            float halfW = panelWidth * 0.5f;

            if (_lobbyTab != null)
            {
                float xOffset = _lobbyPanelExpanded ? halfW + LobbyPanelWidth : halfW;
                _lobbyTab.style.translate = new UITK.Translate(
                    xOffset, -LobbyTabHeight * 0.5f, 0f);
            }

            if (_lobbyPanel != null)
            {
                _lobbyPanel.style.translate = new UITK.Translate(
                    halfW,
                    new UITK.Length(-50, UITK.LengthUnit.Percent),
                    0f);
            }
        }

        /// <summary>
        /// Re-render the side panel from the cached lobby snapshot.
        /// Called on snapshot CMM receipt + on side-panel build.
        /// </summary>
        private void RefreshLobbyUI()
        {
            // Keep the ACTIVITIES tab pills in sync first — that runs
            // even when the side panel hasn't been built yet.
            SyncActivityRowsFromLobby();

            // Auto-open when you START hosting.  Detect the false→true edge
            // of "do I host any open lobby" off the fresh snapshot, then
            // open F1 + expand the lobby panel so the host immediately sees
            // their lobby (and the INVITE / INVITE ALL / LAUNCH controls) —
            // even if they hosted with the menu closed (e.g. from the queue
            // prompt or a chat command).  Runs on the main thread (snapshot
            // drain) so the UI calls are safe.
            MaybeAutoOpenOnBecomingHost();

            if (_lobbyList == null) return;
            _lobbyList.Clear();
            // Cards are recreated below — drop the stale in-place label
            // handles so RefreshRunningActivityDetail rebinds to the new
            // ones (and detects structural changes correctly).
            _runningElapsedLabels.Clear();
            _runningScoreLabels.Clear();
            _runningPlayersLabels.Clear();
            _runningModeLabels.Clear();
            _runningCardCanKick.Clear();
            _runningCardCanRequestSkip.Clear();

            var snaps = OpenWorldNetworkSync.LobbySnapshots;
            int openCount = snaps != null ? snaps.Length : 0;
            byte runningMask = OpenWorldNetworkSync.ActiveActivityMask;
            bool anyRunning = runningMask != OpenWorldNetworkSync.ActiveActivityNone;

            // The tab label is FIXED at "LOBBIES" — the open count lives in
            // its own badge above it (set below), so the strip reads
            // consistently whether or not lobbies are open or a match is
            // running.  The tab deliberately never flips to "LIVE"; a running
            // activity gets its own LIVE card inside the panel.
            if (_lobbyTabLabel != null)
                _lobbyTabLabel.text = "LOBBIES";
            if (_lobbyTabCount != null)
            {
                // Count everything the panel shows — open lobbies PLUS live
                // games — so the badge reflects activity even when a match is
                // running (its lobby is already closed, so openCount is 0).
                int liveCount = 0;
                for (int b = 0; b < 8; b++)
                    if ((runningMask & (1 << b)) != 0) liveCount++;
                int badge = openCount + liveCount;
                _lobbyTabCount.text = badge.ToString();
                _lobbyTabCount.style.display = badge > 0
                    ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            }

            // One LIVE row per running activity — bits of the mask map
            // 1:1 to LobbyKind enum values (DartsDuel=0, SkeeballDuel=1,
            // CurlingDuel=2, TimeTrial=3).  Concurrent kinds each get
            // their own card (with an admin-only CANCEL) so the right one
            // can be stopped.
            if (anyRunning)
            {
                for (int b = 0; b < 8; b++)
                {
                    if ((runningMask & (1 << b)) == 0) continue;
                    _lobbyList.Add(BuildRunningActivityRow((byte)b));
                }
            }

            if (openCount == 0 && !anyRunning)
            {
                var empty = new UITK.Label("No lobbies open.");
                empty.style.fontSize = 11;
                empty.style.color = TextMuted;
                empty.style.marginTop = 4; empty.style.marginBottom = 4;
                empty.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                ForceUIFont(empty);
                _lobbyList.Add(empty);
                return;
            }

            ulong selfId = ResolveLocalClientId();

            for (int i = 0; i < snaps.Length; i++)
            {
                _lobbyList.Add(BuildLobbyRow(snaps[i], selfId));
            }
        }

        // Top-of-list card shown while an activity is RUNNING.  The CANCEL
        // button is admin-only (see below) — participants can still stop
        // their own match via the in-world prompt / chat command, but the
        // side-panel cancel is reserved for admins so a bystander can't
        // kill a match they aren't in.
        private UITK.VisualElement BuildRunningActivityRow(byte kindByte)
        {
            LobbyKind kind = (LobbyKind)kindByte;

            var card = new UITK.VisualElement();
            card.style.marginBottom = 8;
            card.style.backgroundColor = new UITK.StyleColor(RowBg);
            card.style.paddingLeft = 10; card.style.paddingRight = 10;
            card.style.paddingTop  = 8;  card.style.paddingBottom = 8;
            card.style.borderTopLeftRadius = 8; card.style.borderTopRightRadius = 8;
            card.style.borderBottomLeftRadius = 8; card.style.borderBottomRightRadius = 8;
            SetBorderColor(card, Accent);
            SetBorderWidth(card, 1f);

            var headerRow = new UITK.VisualElement();
            headerRow.style.flexDirection = UITK.FlexDirection.Row;
            headerRow.style.alignItems = UITK.Align.Center;
            headerRow.style.marginBottom = 4;

            var live = new UITK.Label("● LIVE");
            live.style.color = Accent;
            live.style.fontSize = 11;
            live.style.unityFontStyleAndWeight = FontStyle.Bold;
            live.style.letterSpacing = 2;
            live.style.marginRight = 8;
            ForceUIFont(live);
            headerRow.Add(live);

            // "● LIVE" already conveys "in progress", so the title is just
            // the activity name — keeps room on the 255px panel for the
            // elapsed clock on the right without wrapping.
            var title = new UITK.Label(kind.DisplayName().ToUpper());
            title.style.color = TextPrimary;
            title.style.fontSize = 12;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 2;
            title.style.flexGrow = 1;
            ForceUIFont(title);
            headerRow.Add(title);

            // Pull the rich detail (players / mode / score / elapsed) for
            // this kind, if it's arrived yet.  Cards are built off the
            // ActiveActivityMask which may land a beat before the detail
            // broadcast, so hasDetail gates the fields that would otherwise
            // render a misleading DEFAULT (mode byte 0 is a *valid* value —
            // HighScore / PvP / Normal — so we must not show it until the
            // real mode arrives).  The first RefreshRunningActivityDetail
            // in-place update fills everything in.
            bool hasDetail = TryGetRunningDetail(kind, out var detail);

            // Elapsed clock — right side of the header.
            var elapsed = new UITK.Label(hasDetail ? FormatElapsed(detail.ElapsedSec) : "");
            elapsed.style.color = TextDim;
            elapsed.style.fontSize = 11;
            elapsed.style.unityFontStyleAndWeight = FontStyle.Bold;
            ForceUIFont(elapsed);
            headerRow.Add(elapsed);
            _runningElapsedLabels[kind] = elapsed;

            card.Add(headerRow);

            // Mode badge (Darts / Skeeball / TimeTrial; empty for Curling).
            // Always created + tracked so RefreshRunningActivityDetail can
            // set it once the real mode byte arrives — without this it
            // would freeze on the default-0 mode shown at build time.
            var modeLabel = new UITK.Label();
            modeLabel.style.color = Accent;
            modeLabel.style.fontSize = 10;
            modeLabel.style.letterSpacing = 2;
            modeLabel.style.marginBottom = 2;
            ForceUIFont(modeLabel);
            ApplyRunningModeLabel(modeLabel, kind, detail.Mode, hasDetail);
            card.Add(modeLabel);
            _runningModeLabels[kind] = modeLabel;

            // Players line.
            var players = new UITK.Label(FormatPlayers(detail.PlayerNames));
            players.style.color = TextDim;
            players.style.fontSize = 11;
            players.style.whiteSpace = UITK.WhiteSpace.Normal;
            players.style.marginBottom = 2;
            ForceUIFont(players);
            card.Add(players);
            _runningPlayersLabels[kind] = players;

            // Live standings line.
            var score = new UITK.Label(detail.ScoreText ?? "");
            score.style.color = TextPrimary;
            score.style.fontSize = 11;
            score.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(score);
            card.Add(score);
            _runningScoreLabels[kind] = score;

            // Action row:
            //   • A PARTICIPANT in this running game gets LEAVE — forfeits
            //     their spot (op 8) straight from the panel, so they no
            //     longer have to walk out of the play area to get the prompt.
            //   • An ADMIN gets CANCEL — stops the whole match.  Reserved
            //     for admins so a bystander can't kill a game they aren't in.
            var hud = UI.ActivityHud.Instance;
            bool selfParticipating = hud != null && hud.IsActive && hud.ParticipantKind == kind;
            bool isAdmin = OpenWorldNetworkSync.IsLocalAdmin;
            // The launch host (preserved server-side, sent in the detail) and
            // admins can kick a player mid-match.  Tracked so a host-id that
            // arrives after this card was built triggers a rebuild.
            bool canKick = LiveCardCanKick(kind);
            _runningCardCanKick[kind] = canKick;
            bool canRequestSkip = LiveCardCanRequestPucklympicsSkip(kind, hasDetail, detail);
            _runningCardCanRequestSkip[kind] = canRequestSkip;
            if (selfParticipating || canKick || canRequestSkip)
            {
                var actionRow = new UITK.VisualElement();
                actionRow.style.flexDirection = UITK.FlexDirection.Row;
                actionRow.style.flexWrap = UITK.Wrap.Wrap;
                actionRow.style.marginTop = 6;

                if (selfParticipating)
                    AddLobbyAction(actionRow, "LEAVE",
                        Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                        () => SendLobbyAction(8, kind, 0));

                // Host / admin: pick a player to kick out of the running game.
                if (canKick)
                    AddLobbyAction(actionRow, "KICK",
                        Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                        () => ShowLobbyKickPickerModal(kind));

                // Pucklympics host: skip the current event outright, or
                // start a vote among the competitors.
                if (canRequestSkip)
                    AddLobbyAction(actionRow, detail.PromptMode == Pucklympics.PromptHostSkip ? "SKIP EVENT" : "START SKIP VOTE",
                        Accent, new Color(Accent.r * 0.25f, Accent.g * 0.25f, Accent.b * 0.25f, 1f),
                        () => SendLobbyAction(14, LobbyKind.Pucklympics, 0));

                if (isAdmin)
                    AddLobbyAction(actionRow, "CANCEL",
                        Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                        () => CancelRunningActivity(kind));

                card.Add(actionRow);
            }
            return card;
        }

        /// <summary>
        /// In-place update of the LIVE cards' dynamic labels (elapsed,
        /// players, standings) from the latest running-activity broadcast.
        /// Avoids a full _lobbyList rebuild so a live match doesn't reset
        /// the scroll position every ~1s.  Falls back to a full rebuild
        /// only when the SET of running kinds changed (a match started or
        /// ended), which alters the card structure.
        /// </summary>
        private void RefreshRunningActivityDetail()
        {
            RefreshPucklympicsScoreboard();
            RefreshPucklympicsPrompt();
            if (_lobbyList == null) return;
            var rows = OpenWorldNetworkSync.RunningActivities
                       ?? System.Array.Empty<OpenWorldNetworkSync.RunningActivitySnapshot>();

            // Structural check: if the detail rows don't line up 1:1 with
            // the cards we built, the running-kind set changed — rebuild.
            bool structuralMismatch = rows.Length != _runningElapsedLabels.Count;
            if (!structuralMismatch)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    if (!_runningElapsedLabels.ContainsKey((LobbyKind)rows[i].Kind))
                    {
                        structuralMismatch = true;
                        break;
                    }
                }
            }
            if (structuralMismatch) { RefreshLobbyUI(); return; }

            // KICK-eligibility can flip after a card was built — the host-id
            // that grants it rides the detail packet, which may land a beat
            // after the card first appeared.  If it changed for any card, do a
            // full rebuild so the button is added/removed (the in-place pass
            // below only touches text labels, not the action row).
            for (int i = 0; i < rows.Length; i++)
            {
                var kind = (LobbyKind)rows[i].Kind;
                if (_runningCardCanRequestSkip.TryGetValue(kind, out var wasSkip)
                    && wasSkip != LiveCardCanRequestPucklympicsSkip(kind, true, rows[i]))
                {
                    RefreshLobbyUI();
                    return;
                }
                if (_runningCardCanKick.TryGetValue(kind, out var was) && was != LiveCardCanKick(kind))
                {
                    RefreshLobbyUI();
                    return;
                }
            }

            for (int i = 0; i < rows.Length; i++)
            {
                var r = rows[i];
                var kind = (LobbyKind)r.Kind;
                if (_runningElapsedLabels.TryGetValue(kind, out var el)) el.text = FormatElapsed(r.ElapsedSec);
                if (_runningPlayersLabels.TryGetValue(kind, out var pl)) pl.text = FormatPlayers(r.PlayerNames);
                if (_runningScoreLabels.TryGetValue(kind, out var sl))   sl.text = r.ScoreText ?? "";
                if (_runningModeLabels.TryGetValue(kind, out var ml))    ApplyRunningModeLabel(ml, kind, r.Mode, true);
            }
        }

        // Set a running card's MODE line text + visibility.  Hidden when
        // no detail has arrived yet (hasDetail false) or the kind has no
        // mode picker (Curling → DescribeMode null), so we never flash a
        // misleading default-mode label.
        private static void ApplyRunningModeLabel(UITK.Label ml, LobbyKind kind, byte mode, bool hasDetail)
        {
            string m = hasDetail ? ActivityLobby.DescribeMode(kind, mode) : null;
            if (string.IsNullOrEmpty(m))
            {
                ml.text = "";
                ml.style.display = UITK.DisplayStyle.None;
            }
            else
            {
                ml.text = "MODE: " + m.ToUpper();
                ml.style.display = UITK.DisplayStyle.Flex;
            }
        }

        // Whether the local player may KICK from the running game of this
        // kind: any admin, or the launch host carried in the detail's HostId.
        // The TryGetRunningDetail gate (false when no detail has arrived) also
        // avoids the default-HostId-0 matching a server-host whose localId is
        // 0 before the real host-id lands.
        private bool LiveCardCanKick(LobbyKind kind)
        {
            if (OpenWorldNetworkSync.IsLocalAdmin) return true;
            if (!TryGetRunningDetail(kind, out var d)) return false;
            ulong localId = Unity.Netcode.NetworkManager.Singleton != null
                ? Unity.Netcode.NetworkManager.Singleton.LocalClientId : ulong.MaxValue;
            return d.HostId == localId;
        }

        // Find the running-activity detail row for a kind.  Returns a
        // zeroed snapshot (and false) when none has arrived yet, so
        // callers can render empty defaults without null checks.
        // The Pucklympics host gets a SKIP / START SKIP VOTE button while
        // the server says one is available (PromptMode host-skip / vote).
        private bool LiveCardCanRequestPucklympicsSkip(LobbyKind kind, bool hasDetail,
                                                      OpenWorldNetworkSync.RunningActivitySnapshot detail)
        {
            if (kind != LobbyKind.Pucklympics || !hasDetail) return false;
            if (detail.PromptMode != Pucklympics.PromptHostSkip && detail.PromptMode != Pucklympics.PromptHostStartVote) return false;
            return detail.HostId == ResolveLocalClientId();
        }

        private static bool TryGetRunningDetail(LobbyKind kind, out OpenWorldNetworkSync.RunningActivitySnapshot detail)
        {
            var rows = OpenWorldNetworkSync.RunningActivities;
            if (rows != null)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    if (rows[i].Kind == (byte)kind) { detail = rows[i]; return true; }
                }
            }
            detail = default;
            return false;
        }

        private static string FormatElapsed(int sec)
        {
            if (sec < 0) sec = 0;
            return (sec / 60).ToString("D2") + ":" + (sec % 60).ToString("D2");
        }

        private static string FormatPlayers(string[] names)
        {
            if (names == null || names.Length == 0) return "";
            return (names.Length == 1 ? "Player: " : "Players: ") + string.Join(", ", names);
        }

        private void CancelRunningActivity(LobbyKind kind)
        {
            // Use the existing chat-command paths — each activity's
            // Cancel(callerId) does the participant / admin check
            // server-side, so we don't need to gate the button here.
            try
            {
                switch (kind)
                {
                    case LobbyKind.TimeTrial:
                        OpenWorldNetworkSync.SendCommandToServer("/owp_timetrial_cancel");
                        break;
                    case LobbyKind.SkeeballDuel:
                        OpenWorldNetworkSync.SendCommandToServer("/owp_skeeball_cancel");
                        break;
                    case LobbyKind.DartsDuel:
                        OpenWorldNetworkSync.SendCommandToServer("/darts cancel");
                        break;
                    case LobbyKind.CurlingDuel:
                        OpenWorldNetworkSync.SendCommandToServer("/owp_curling_cancel");
                        break;
                    case LobbyKind.Parkour:
                        OpenWorldNetworkSync.SendCommandToServer("/owp_parkour_cancel");
                        break;
                    case LobbyKind.PuckOff:
                        OpenWorldNetworkSync.SendCommandToServer("/owp_puckoff_cancel");
                        break;
                    case LobbyKind.Pucklympics:
                        SendLobbyAction(13, kind, 0);
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] CancelRunningActivity failed: " + ex.Message);
            }
        }

        private UITK.VisualElement BuildLobbyRow(OpenWorldNetworkSync.LobbySnapshot snap, ulong selfId)
        {
            LobbyKind kind = (LobbyKind)snap.Kind;
            int max = kind.MaxMembers();
            bool selfIsMember = false;
            bool selfIsHost   = snap.HostId == selfId;
            for (int i = 0; i < snap.Members.Length; i++)
            {
                if (snap.Members[i].ClientId == selfId) { selfIsMember = true; break; }
            }
            // Kind-specific roster rules, mirrored from ActivityLobby so the
            // card can show whether LAUNCH would be accepted.
            bool puckOffCountOk = kind != LobbyKind.PuckOff || snap.Members.Length == 2 || snap.Members.Length == 4;
            bool pucklympicsCountOk = kind != LobbyKind.Pucklympics
                || (snap.Members.Length == 1
                    ? Pucklympics.IsValidPlayerCount(1, snap.Members[0].ClientId)
                    : Pucklympics.IsValidPlayerCount(snap.Members.Length));
            bool canLaunchNow = puckOffCountOk && pucklympicsCountOk && snap.Members.Length >= kind.MinMembers();
            // Puck Off / Pucklympics colour the roster green when it's a valid size, red otherwise.
            Color validColor = new Color(0.3f, 0.9f, 0.4f, 1f);
            bool rosterColored = kind == LobbyKind.PuckOff || kind == LobbyKind.Pucklympics;
            Color rosterColor = canLaunchNow ? validColor : Danger;

            var card = new UITK.VisualElement();
            card.style.marginBottom = 8;
            card.style.backgroundColor = new UITK.StyleColor(RowBg);
            card.style.paddingLeft = 10; card.style.paddingRight = 10;
            card.style.paddingTop  = 8;  card.style.paddingBottom = 8;
            card.style.borderTopLeftRadius = 8; card.style.borderTopRightRadius = 8;
            card.style.borderBottomLeftRadius = 8; card.style.borderBottomRightRadius = 8;

            // Header: activity name + N/MAX count.
            var headerRow = new UITK.VisualElement();
            headerRow.style.flexDirection = UITK.FlexDirection.Row;
            headerRow.style.alignItems = UITK.Align.Center;
            headerRow.style.marginBottom = 4;

            var title = new UITK.Label(kind.DisplayName().ToUpper());
            title.style.color = TextPrimary;
            title.style.fontSize = 13;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 2;
            title.style.flexGrow = 1;
            ForceUIFont(title);
            headerRow.Add(title);

            var count = new UITK.Label(snap.Members.Length + "/" + max);
            count.style.color = TextDim;
            count.style.fontSize = 11;
            ForceUIFont(count);
            headerRow.Add(count);

            card.Add(headerRow);

            // Mode badge (Darts / TimeTrial only).  Subtitle line
            // below the activity name so joiners can see what rule
            // set they're signing up for.  Empty for kinds with no
            // mode (Skeeball / Curling).
            string modeText = ActivityLobby.DescribeMode(kind, snap.Mode);
            if (!string.IsNullOrEmpty(modeText))
            {
                var modeLabel = new UITK.Label("MODE: " + modeText.ToUpper());
                modeLabel.style.color = Accent;
                modeLabel.style.fontSize = 10;
                modeLabel.style.letterSpacing = 2;
                modeLabel.style.marginBottom = 2;
                ForceUIFont(modeLabel);
                card.Add(modeLabel);
            }

            // Member list.  Host highlighted in accent color.
            for (int i = 0; i < snap.Members.Length; i++)
            {
                var m = snap.Members[i];
                bool isHost = m.ClientId == snap.HostId;
                var row = new UITK.VisualElement();
                row.style.flexDirection = UITK.FlexDirection.Row;
                row.style.alignItems = UITK.Align.Center;
                row.style.marginTop = 2;

                var dot = new UITK.Label(isHost ? "★" : "•");
                dot.style.color = rosterColored ? rosterColor : (isHost ? Accent : TextMuted);
                dot.style.fontSize = 11;
                dot.style.marginRight = 6;
                ForceUIFont(dot);
                row.Add(dot);

                var name = new UITK.Label(string.IsNullOrEmpty(m.Name) ? "Player" : m.Name);
                name.style.color = rosterColored ? rosterColor : (isHost ? Accent : TextPrimary);
                name.style.fontSize = 11;
                name.style.flexGrow = 1;
                ForceUIFont(name);
                row.Add(name);

                // Host gets a compact KICK button on every OTHER member's row.
                if (selfIsHost && !isHost)
                {
                    ulong targetId = m.ClientId;   // capture for the closure
                    var kick = new UITK.Button { text = "KICK" };
                    kick.style.fontSize = 9;
                    kick.style.unityFontStyleAndWeight = FontStyle.Bold;
                    kick.style.letterSpacing = 1;
                    kick.style.color = Danger;
                    kick.style.backgroundColor = new UITK.StyleColor(
                        new Color(Danger.r * 0.3f, Danger.g * 0.18f, Danger.b * 0.18f, 1f));
                    kick.style.marginLeft = 6;
                    kick.style.marginTop = 0; kick.style.marginBottom = 0;
                    kick.style.paddingLeft = 6; kick.style.paddingRight = 6;
                    kick.style.paddingTop = 1; kick.style.paddingBottom = 1;
                    SetBorderColor(kick, Danger); SetBorderWidth(kick, 1f);
                    kick.style.borderTopLeftRadius = 6; kick.style.borderTopRightRadius = 6;
                    kick.style.borderBottomLeftRadius = 6; kick.style.borderBottomRightRadius = 6;
                    ForceUIFont(kick);
                    kick.clicked += () => SendLobbyAction(9, kind, targetId);
                    row.Add(kick);
                }

                card.Add(row);
            }

            // Empty slot placeholders so the lobby's max capacity is visible.
            for (int i = snap.Members.Length; i < max; i++)
            {
                var empty = new UITK.Label("• (open slot)");
                empty.style.color = TextDim;
                empty.style.fontSize = 11;
                empty.style.marginTop = 2;
                empty.style.marginLeft = 0;
                ForceUIFont(empty);
                card.Add(empty);
            }

            // Action row.
            var actionRow = new UITK.VisualElement();
            actionRow.style.flexDirection = UITK.FlexDirection.Row;
            actionRow.style.marginTop = 6;
            actionRow.style.flexWrap = UITK.Wrap.Wrap;

            // Queue / countdown label shown in place of LAUNCH once a
            // host has pressed it:
            //   QUEUE_WAITING (0xFE) → "QUEUED"
            //   0..200               → "STARTS IN Ns"
            //   QUEUE_OPEN (0xFF)    → null (normal LAUNCH button)
            string queueLaunchLabel = null;
            if (snap.QueueByte == OpenWorldNetworkSync.QUEUE_WAITING)
                queueLaunchLabel = "QUEUED";
            else if (snap.QueueByte != OpenWorldNetworkSync.QUEUE_OPEN)
                queueLaunchLabel = "STARTS IN " + snap.QueueByte + "s";

            if (selfIsHost)
            {
                AddLobbyAction(actionRow, "INVITE", Accent, AccentDim, () => OpenLobbyInvitePicker(kind));
                if (queueLaunchLabel != null)
                {
                    // Replace LAUNCH with a non-interactive queue label —
                    // pressing LAUNCH while already queued is a no-op
                    // server-side, but disabling the button avoids
                    // confusing repeated taps and reads cleaner.
                    AddLobbyAction(actionRow, queueLaunchLabel,
                        AccentDim, new Color(Accent.r * 0.25f, Accent.g * 0.25f, Accent.b * 0.25f, 1f),
                        () => { });
                }
                else
                {
                    string launchLabel = kind == LobbyKind.PuckOff && !puckOffCountOk ? "2 OR 4 PLAYERS"
                        : canLaunchNow || kind == LobbyKind.Pucklympics ? "LAUNCH"
                        : "NEED " + kind.MinMembers() + " PLAYERS";
                    AddLobbyAction(actionRow, launchLabel,
                        canLaunchNow ? Accent : new Color(0.4f, 0.4f, 0.45f, 1f),
                        AccentDim,
                        canLaunchNow ? (Action)(() => RequestLobbyLaunch(kind)) : () => { });
                }
                // LEAVE hands the lobby off to the next member (server-side
                // host handoff); CANCEL disbands it for everyone.
                AddLobbyAction(actionRow, "LEAVE",
                    Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                    () => SendLobbyAction(2, kind, 0));
                AddLobbyAction(actionRow, "CANCEL",
                    Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                    () => SendLobbyAction(3, kind, 0));
            }
            else if (selfIsMember)
            {
                if (queueLaunchLabel != null)
                {
                    AddLobbyAction(actionRow, queueLaunchLabel,
                        AccentDim, new Color(Accent.r * 0.25f, Accent.g * 0.25f, Accent.b * 0.25f, 1f),
                        () => { });
                }
                AddLobbyAction(actionRow, "LEAVE",
                    Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                    () => SendLobbyAction(2, kind, 0));
            }
            else if (snap.Members.Length < max)
            {
                if (kind.InviteOnly())
                    AddLobbyAction(actionRow, "INVITE ONLY", TextDim, ButtonBg, () => { });
                else
                    AddLobbyAction(actionRow, "JOIN", Accent, AccentDim, () => SendLobbyAction(1, kind, 0));
            }
            else
            {
                var full = new UITK.Label("FULL");
                full.style.color = Danger;
                full.style.fontSize = 11;
                full.style.unityFontStyleAndWeight = FontStyle.Bold;
                full.style.letterSpacing = 2;
                ForceUIFont(full);
                actionRow.Add(full);
            }

            card.Add(actionRow);
            return card;
        }

        private void AddLobbyAction(UITK.VisualElement row, string label,
                                    Color borderColor, Color bg, Action onClick)
        {
            var b = new UITK.Button();
            b.text = label;
            b.style.height = 26;
            // Share the action-row width evenly between the buttons (host
            // gets three: INVITE / LAUNCH / CANCEL) so they fit on one
            // line in the compact pullout instead of wrapping CANCEL to
            // its own row.  flexBasis: 0 lets flexGrow split the row
            // purely by ratio; minWidth: 0 lets buttons shrink past the
            // text's natural size if needed (whiteSpace = NoWrap still
            // keeps the label uncut at typical sizes).
            b.style.flexGrow = 1; b.style.flexShrink = 1;
            b.style.flexBasis = 0;
            b.style.minWidth = 0;
            b.style.marginRight = 4;
            b.style.marginTop = 3;
            b.style.paddingLeft = 4; b.style.paddingRight = 4;
            b.style.paddingTop = 0; b.style.paddingBottom = 0;
            b.style.borderTopLeftRadius = 13; b.style.borderTopRightRadius = 13;
            b.style.borderBottomLeftRadius = 13; b.style.borderBottomRightRadius = 13;
            SetBorderWidth(b, 1f);
            SetBorderColor(b, borderColor);
            b.style.backgroundColor = new UITK.StyleColor(bg);
            b.style.color = TextPrimary;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.fontSize = 10;
            b.style.letterSpacing = 2;
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(b);
            AddButtonFlash(b);
            b.clicked += onClick;
            row.Add(b);
        }

        private void SendLobbyAction(byte op, LobbyKind kind, ulong targetId)
        {
            try { OpenWorldNetworkSync.SendLobbyActionToServer(op, (byte)kind, targetId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Lobby action send failed: " + ex.Message); }
        }

        /// <summary>
        /// Central LAUNCH dispatcher.  Mode/difficulty is now picked at
        /// HOST time (see <see cref="RequestLobbyHost"/>) and stored
        /// on the server's lobby State, so LAUNCH just dispatches the
        /// generic op=4 and the server uses the stored mode.
        /// </summary>
        private void RequestLobbyLaunch(LobbyKind kind)
        {
            SendLobbyAction(4, kind, 0);
            CollapseLobbyPanel();
            SetLobbySideUIVisible(false);
            if (_isVisible) HideUI();
        }

        private void CollapseLobbyPanel()
        {
            _lobbyPanelExpanded = false;
            if (_lobbyPanel != null) _lobbyPanel.style.display = UITK.DisplayStyle.None;
            UpdateLobbyTranslate();
        }

        /// <summary>
        /// Central HOST dispatcher.  Activities with a mode picker
        /// (Darts / TimeTrial) open their modal here; the modal sends
        /// `/darts host <mode>` / `/timetrial host <mode>` on selection
        /// which calls <see cref="ActivityLobby.OpenWithMode"/> and the
        /// mode gets locked in for the lobby.  Anything else uses the
        /// generic open opcode (0) and expands the lobby pullout.
        /// </summary>
        private void RequestLobbyHost(LobbyKind kind, int timeTrialRaceNumber = 0)
        {
            if (kind == LobbyKind.DartsDuel)    { ShowDartsModePickerModal();    return; }
            if (kind == LobbyKind.TimeTrial)
            {
                // 0 = the classic Time Trial; 1-4 = League Race N.
                _timeTrialRaceNumber = timeTrialRaceNumber;
                ShowTimeTrialModePickerModal();
                return;
            }
            if (kind == LobbyKind.SkeeballDuel) { ShowSkeeballModePickerModal();  return; }
            SendLobbyAction(0, kind, 0);
            // Only expand the side pullout if F1 is already open.
            // Hosting from the queue prompt (F1 closed) shouldn't drag
            // the side panel onto a skating player's screen — the queue
            // prompt itself updates to "Your lobby" on the server's
            // snapshot broadcast and provides Launch/Cancel hotkeys.
            if (_isVisible) ExpandLobbyPanel();
        }

        // ─────────────────────────────────────────────────────────────
        // Invite picker (host clicks INVITE → modal lists eligible players)
        // ─────────────────────────────────────────────────────────────

        private void OpenLobbyInvitePicker(LobbyKind kind)
        {
            // Re-use the existing player-picker modal.  See
            // OWPUI.ShowLobbyInvitePickerModal — it sets the row
            // click handler to dispatch a lobby Invite action.
            ShowLobbyInvitePickerModal(kind);
        }

        // ─────────────────────────────────────────────────────────────
        // Invite popup (server → invited client)
        // ─────────────────────────────────────────────────────────────

        private void BuildLobbyInvitePopup(UITK.VisualElement root)
        {
            _lobbyInvitePopup = new UITK.VisualElement { name = "OWP_LobbyInvitePopup" };
            _lobbyInvitePopup.style.position = UITK.Position.Absolute;
            // Sits below the darts challenge popup (top:16, height ~110)
            // so they can co-exist without overlapping.
            _lobbyInvitePopup.style.top   = 140;
            _lobbyInvitePopup.style.right = 16;
            _lobbyInvitePopup.style.width = 320;
            _lobbyInvitePopup.style.paddingLeft  = 14; _lobbyInvitePopup.style.paddingRight  = 14;
            _lobbyInvitePopup.style.paddingTop   = 12; _lobbyInvitePopup.style.paddingBottom = 12;
            _lobbyInvitePopup.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyInvitePopup.style.borderTopLeftRadius = 10; _lobbyInvitePopup.style.borderTopRightRadius = 10;
            _lobbyInvitePopup.style.borderBottomLeftRadius = 10; _lobbyInvitePopup.style.borderBottomRightRadius = 10;
            SetBorderColor(_lobbyInvitePopup, Accent);
            SetBorderWidth(_lobbyInvitePopup, 1f);
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.None;
            _lobbyInvitePopup.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("LOBBY INVITE");
            title.style.fontSize = 11;
            title.style.color = TextDim;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _lobbyInvitePopup.Add(title);

            _lobbyInviteLabel = new UITK.Label("Someone invited you to a lobby.");
            _lobbyInviteLabel.style.fontSize = 12;
            _lobbyInviteLabel.style.color = TextPrimary;
            _lobbyInviteLabel.style.whiteSpace = UITK.WhiteSpace.Normal;
            _lobbyInviteLabel.style.marginBottom = 8;
            ForceUIFont(_lobbyInviteLabel);
            _lobbyInvitePopup.Add(_lobbyInviteLabel);

            var btnRow = new UITK.VisualElement();
            btnRow.style.flexDirection = UITK.FlexDirection.Row;

            var acceptBtn = MakePopupButton("ACCEPT (TAB)", Accent, AccentDim);
            acceptBtn.clicked += () => TryAcceptLobbyInvite();
            btnRow.Add(acceptBtn);

            var declineBtn = MakePopupButton("DECLINE (N)", Danger,
                new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f));
            declineBtn.style.marginLeft = 6;
            declineBtn.clicked += () => DeclineLobbyInvite();
            btnRow.Add(declineBtn);

            _lobbyInvitePopup.Add(btnRow);

            root.Add(_lobbyInvitePopup);
        }

        public void ShowLobbyInvitePopup(LobbyKind kind, string hostName)
        {
            if (_lobbyInvitePopup == null) return;
            // Don't surface invites at all while the player is in a
            // running activity — accepting from inside a match would
            // either fail server-side or strand the other participants.
            // The server's AcceptInvite path also rejects, but suppressing
            // the popup keeps the UX clean (no flashing accept button
            // that does nothing).
            if (UI.ActivityHud.Instance != null && UI.ActivityHud.Instance.IsActive)
                return;
            _lobbyInviteKind = kind;
            if (_lobbyInviteLabel != null)
            {
                _lobbyInviteLabel.text = (string.IsNullOrEmpty(hostName) ? "Someone" : hostName)
                    + " invited you to " + kind.DisplayName() + ".";
            }
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.Flex;
        }

        public void HideLobbyInvitePopup()
        {
            if (_lobbyInvitePopup == null) return;
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.None;
        }

        public bool LobbyInvitePopupVisible => _lobbyInvitePopup != null
            && _lobbyInvitePopup.style.display == UITK.DisplayStyle.Flex;

        /// <summary>
        /// Send Accept for the currently-shown lobby invite, unless the
        /// local player is already mid-activity — accepting an invite
        /// from inside a curling round / trial would either fail
        /// server-side (already a participant in another lobby) or
        /// silently warp the player out of their current match.  Block
        /// at the source with a small status flash so the player knows
        /// why nothing happened.
        /// </summary>
        private void TryAcceptLobbyInvite()
        {
            if (UI.ActivityHud.Instance != null && UI.ActivityHud.Instance.IsActive)
            {
                if (_lobbyInviteLabel != null)
                    _lobbyInviteLabel.text = "Can't accept — finish your current activity first.";
                return;
            }
            SendLobbyAction(6, _lobbyInviteKind, 0);
            HideLobbyInvitePopup();
        }

        private void DeclineLobbyInvite()
        {
            SendLobbyAction(7, _lobbyInviteKind, 0);
            HideLobbyInvitePopup();
        }

        /// <summary>
        /// Y / N hotkey handler for the lobby-invite popup.  Returns
        /// true if the key fired an action (so the caller can
        /// early-return).  Mirrors the darts-challenge popup pattern.
        /// </summary>
        public bool TryHandleLobbyInviteHotkey(UnityEngine.InputSystem.Key key)
        {
            if (!LobbyInvitePopupVisible) return false;
            switch (key)
            {
                case UnityEngine.InputSystem.Key.Tab:
                    TryAcceptLobbyInvite();
                    return true;
                case UnityEngine.InputSystem.Key.N:
                    DeclineLobbyInvite();
                    return true;
            }
            return false;
        }

        // ─────────────────────────────────────────────────────────────
        // Queue-area prompt
        //
        // Floating popup shown when the local player is either
        // (a) physically inside an activity's QueueArea volume, or
        // (b) a host/member of any open lobby.  In case (b) the popup
        // follows the player anywhere so they can launch / leave from
        // the rink, the bench, or across the map.
        //
        // Buttons rebuild every refresh so the action reflects the
        // current lobby state (no lobby → HOST; lobby exists, not in
        // it → JOIN; in lobby as host → LAUNCH/CANCEL; in lobby as
        // member → LEAVE).  A × in the top-right dismisses the popup
        // until the underlying lobby state changes.
        // ─────────────────────────────────────────────────────────────

        private void BuildQueuePromptPanel(UITK.VisualElement root)
        {
            _queuePromptPanel = new UITK.VisualElement { name = "OWP_QueuePromptPanel" };
            _queuePromptPanel.style.position = UITK.Position.Absolute;
            // Bottom-center — doesn't collide with the top-right invite
            // popup or the top-right challenge popup if those are also
            // up.  Stays out of the way of the F1 menu (centered).
            _queuePromptPanel.style.left   = new UITK.Length(50, UITK.LengthUnit.Percent);
            _queuePromptPanel.style.bottom = 140;
            _queuePromptPanel.style.translate = new UITK.StyleTranslate(
                new UITK.Translate(new UITK.Length(-50, UITK.LengthUnit.Percent), 0));
            _queuePromptPanel.style.width  = 360;
            _queuePromptPanel.style.paddingLeft  = 14; _queuePromptPanel.style.paddingRight  = 14;
            _queuePromptPanel.style.paddingTop   = 12; _queuePromptPanel.style.paddingBottom = 12;
            _queuePromptPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _queuePromptPanel.style.borderTopLeftRadius = 10; _queuePromptPanel.style.borderTopRightRadius = 10;
            _queuePromptPanel.style.borderBottomLeftRadius = 10; _queuePromptPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_queuePromptPanel, Accent);
            SetBorderWidth(_queuePromptPanel, 1f);
            _queuePromptPanel.style.display = UITK.DisplayStyle.None;
            _queuePromptPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            _queuePromptTitle = new UITK.Label("TIME TRIAL");
            _queuePromptTitle.style.fontSize = 11;
            _queuePromptTitle.style.color = TextDim;
            _queuePromptTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            _queuePromptTitle.style.letterSpacing = 3;
            _queuePromptTitle.style.marginBottom = 4;
            _queuePromptTitle.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_queuePromptTitle);
            _queuePromptPanel.Add(_queuePromptTitle);

            _queuePromptStatus = new UITK.Label("No lobby open.");
            _queuePromptStatus.style.fontSize = 12;
            _queuePromptStatus.style.color = TextPrimary;
            _queuePromptStatus.style.whiteSpace = UITK.WhiteSpace.Normal;
            _queuePromptStatus.style.marginBottom = 8;
            _queuePromptStatus.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_queuePromptStatus);
            _queuePromptPanel.Add(_queuePromptStatus);

            _queuePromptButtonRow = new UITK.VisualElement();
            _queuePromptButtonRow.style.flexDirection = UITK.FlexDirection.Row;
            _queuePromptPanel.Add(_queuePromptButtonRow);

            _queuePromptHint = new UITK.Label("Hotkeys work even while skating.");
            _queuePromptHint.style.fontSize = 10;
            _queuePromptHint.style.color = TextDim;
            _queuePromptHint.style.marginTop = 6;
            _queuePromptHint.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_queuePromptHint);
            _queuePromptPanel.Add(_queuePromptHint);

            // Dismiss × — absolutely positioned in the top-right corner.
            // Sticky until the underlying lobby state changes (see
            // RefreshQueuePrompt's signature comparison), so it won't
            // hide indefinitely through someone joining or the host
            // launching.
            var dismissBtn = new UITK.Button { text = "×" };
            dismissBtn.style.position = UITK.Position.Absolute;
            dismissBtn.style.top = 2; dismissBtn.style.right = 4;
            dismissBtn.style.width = 22; dismissBtn.style.height = 22;
            dismissBtn.style.marginLeft = 0; dismissBtn.style.marginRight = 0;
            dismissBtn.style.marginTop = 0; dismissBtn.style.marginBottom = 0;
            dismissBtn.style.paddingLeft = 0; dismissBtn.style.paddingRight = 0;
            dismissBtn.style.paddingTop = 0; dismissBtn.style.paddingBottom = 0;
            dismissBtn.style.backgroundColor = new UITK.StyleColor(new Color(0, 0, 0, 0));
            dismissBtn.style.color = TextDim;
            dismissBtn.style.fontSize = 18;
            dismissBtn.style.unityFontStyleAndWeight = FontStyle.Bold;
            dismissBtn.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            SetBorderWidth(dismissBtn, 0f);
            ForceUIFont(dismissBtn);
            AddButtonFlash(dismissBtn);
            dismissBtn.clicked += DismissQueuePrompt;
            _queuePromptPanel.Add(dismissBtn);

            root.Add(_queuePromptPanel);
        }

        private void DismissQueuePrompt()
        {
            _queuePromptDismissed = true;
            _queuePromptDismissedSig = BuildQueuePromptSig();
            if (_queuePromptPanel != null)
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
        }

        // Snapshot of everything that would change the popup's contents.
        // When this signature differs from the one captured at dismiss,
        // the popup re-shows on the next refresh.
        private string BuildQueuePromptSig()
        {
            LobbyKind? showKind = FindLocalLobbyKind() ?? _queuePromptCurrentKind;
            if (!showKind.HasValue) return "none";
            var kind = showKind.Value;
            ResolveLobbyView(kind, out var exists, out var selfIsHost, out var selfIsMember,
                              out int count, out string hostName, out byte queueByte);
            // Coalesce countdown bytes (0..200) into a single bucket so
            // the once-per-second tick doesn't auto-undismiss the prompt
            // every time the seconds change.  QUEUE_OPEN / QUEUE_WAITING
            // stay distinct so a transition into / out of queue still
            // resurfaces the popup.
            byte qsig = queueByte;
            if (qsig != OpenWorldNetworkSync.QUEUE_OPEN
                && qsig != OpenWorldNetworkSync.QUEUE_WAITING) qsig = 0;
            return ((int)kind) + "|" + (exists ? 1 : 0) + "|" + (selfIsHost ? 1 : 0)
                   + "|" + (selfIsMember ? 1 : 0) + "|" + count + "|" + (hostName ?? "")
                   + "|" + qsig;
        }

        // Walk the current LobbySnapshots and return the kind of any
        // lobby the local player is a host or member of.  null when
        // not in any lobby.
        private static LobbyKind? FindLocalLobbyKind()
        {
            var snaps = OpenWorldNetworkSync.LobbySnapshots;
            if (snaps == null) return null;
            ulong selfId = ResolveLocalClientId();
            if (selfId == ulong.MaxValue) return null;
            for (int i = 0; i < snaps.Length; i++)
            {
                if (snaps[i].HostId == selfId) return (LobbyKind)snaps[i].Kind;
                var members = snaps[i].Members;
                if (members == null) continue;
                for (int j = 0; j < members.Length; j++)
                    if (members[j].ClientId == selfId) return (LobbyKind)snaps[i].Kind;
            }
            return null;
        }

        // Last spectator-status observed by PollQueueAreaPresence.  Tracked
        // so a team-None / spectator-cam transition while the player stays
        // inside the same queue area still triggers a prompt refresh — the
        // visibility check in RefreshQueuePrompt depends on it.
        private bool _lastPolledSpectator;

        private void OnQueueAreaPresenceChanged(LobbyKind? newKind, bool isSpectator)
        {
            if (_queuePromptCurrentKind == newKind && _lastPolledSpectator == isSpectator) return;
            _queuePromptCurrentKind = newKind;
            _lastPolledSpectator    = isSpectator;
            RefreshQueuePrompt();
        }

        /// <summary>
        /// Called every frame from <see cref="OWPUI.Update"/>.  Walks
        /// the <see cref="QueueAreaRegistry"/> to find which (if any)
        /// authored queue volume the local player is currently inside,
        /// then drives the prompt-presence transitions.
        /// </summary>
        internal void PollQueueAreaPresence()
        {
            LobbyKind? insideKind = null;
            bool isSpectator = false;
            try
            {
                var pm = GameApi.Players;
                ulong selfId = ResolveLocalClientId();
                if (pm != null && selfId != ulong.MaxValue)
                {
                    isSpectator = PuckAttackBehaviour.IsPlayerEffectivelyDisconnected(selfId);
                    var p = pm.GetPlayerByClientId(selfId);
                    if (p != null && p.PlayerBody != null)
                    {
                        Vector3 pos = p.PlayerBody.transform.position;
                        if (QueueAreaRegistry.TryFindContaining(pos, out var k))
                            insideKind = k;
                    }
                }
            }
            catch { /* never let UI polling tear down the frame */ }

            OnQueueAreaPresenceChanged(insideKind, isSpectator);

            // Leave-game prompt depends on both queue-area presence
            // (refreshed just above) and live ActivityHud state, so drive
            // it every frame here rather than off snapshot events.
            RefreshLeaveGamePrompt();

            // Respawn-puck start tip — transient; auto-hide on its timer.
            TickRespawnTip();
            TickParkourRespawnPrompt();

            // Idle-puck nudge — transient; auto-hide on its timer.  Stays up
            // through an F1 open (unlike the respawn tip) so its checkbox is
            // clickable while the cursor is free.
            TickIdleSpawnPrompt();
        }

        /// <summary>
        /// Recomputes the queue prompt's visibility, status text, and
        /// button row.  Shown when self is in a lobby (anywhere on the
        /// map) OR standing inside an authored QueueArea volume; hidden
        /// otherwise, while the F1 panel is open, or while the user has
        /// dismissed the popup for the current lobby state.  Surfaces
        /// the QUEUED / STARTS IN Ns state when the lobby is in line
        /// behind a running same-kind minigame.  Called from
        /// BuildLobbySideUI, the queue-area presence poller, and both
        /// snapshot subscriptions.
        /// </summary>
        private void RefreshQueuePrompt()
        {
            if (_queuePromptPanel == null) return;

            // Reset availability flags every refresh — Update's hotkey
            // handler reads them, so stale values would let H/J/L/K
            // dispatch into nothing.
            QueuePromptHostAvailable    = false;
            QueuePromptJoinAvailable    = false;
            QueuePromptLaunchAvailable  = false;
            QueuePromptLeaveAvailable   = false;
            QueuePromptCancelAvailable  = false;

            // Hard-hide whenever the mod isn't presence-active — covers
            // main menu, locker room, vanilla-server connection, etc.
            // Without this, walking out of a queue area + disconnecting
            // could leave the prompt floating on the title screen until
            // the next session activated ModPresence.
            if (!Net.ModPresence.Active)
            {
                _queuePromptShownKind = null;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Hard-hide while the local player is mid-activity.  Their
            // ActivityHud overlay confirms they're already in a running
            // minigame (target session / curling stand / trial start),
            // so a "HOST" button on the same plot would either reject
            // server-side (already a participant) or worse, queue
            // another lobby behind their own running activity.  Also
            // covers the "during trial start I got prompted to host a
            // trial" report.
            if (UI.ActivityHud.Instance != null && UI.ActivityHud.Instance.IsActive)
            {
                _queuePromptShownKind = null;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Effective kind to display:
            //   - If self is in a lobby, show that lobby's info (so
            //     the player can launch / leave / cancel from anywhere
            //     in the world, not just the queue area).
            //   - Else if standing inside a queue area, show that
            //     activity's host/join prompt.
            //   - Otherwise hide.
            LobbyKind? showKind = FindLocalLobbyKind() ?? _queuePromptCurrentKind;
            if (!showKind.HasValue)
            {
                _queuePromptShownKind = null;
                _queuePromptDismissed = false;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Hide the host prompt for the kind currently RUNNING server-
            // side (TimeTrial mid-match, CurlingDuel mid-round, etc.)
            // when the player isn't a member/host of an open lobby of
            // that kind — they can't usefully host another one until
            // the existing match ends.  We do still allow the prompt
            // when self IS in a lobby (queue countdown / launch path)
            // because that state has its own CANCEL / LEAVE buttons.
            byte runningMask = OpenWorldNetworkSync.ActiveActivityMask;
            bool selfInLobby = FindLocalLobbyKind().HasValue;
            if (!selfInLobby
                && (runningMask & (1 << (int)showKind.Value)) != 0)
            {
                _queuePromptShownKind = null;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Suppress while the F1 panel is open — the lobby side tab
            // is already visible there with the same Launch/Cancel/Invite
            // buttons (plus more), and the prompt is positioned over the
            // F1 panel's content where it's both redundant and visually
            // crowded.  The prompt's whole point is "hotkey access while
            // skating"; once the menu is up, the player can drive the
            // lobby from the side panel directly.
            if (_isVisible)
            {
                _queuePromptShownKind = null;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Suppress for the local spectator / team-None player.  The
            // server-side spectator tick would auto-kick them from any
            // lobby they joined within ~0.5s anyway; offering a HOST /
            // JOIN button that flickers a lobby in and out is worse UX
            // than just hiding the prompt while they're between teams.
            // Mirrors the location-label blank in ActivityHud's idle path.
            ulong selfId = ResolveLocalClientId();
            if (selfId != ulong.MaxValue
                && PuckAttackBehaviour.IsPlayerEffectivelyDisconnected(selfId))
            {
                _queuePromptShownKind = null;
                _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                return;
            }

            // Honor user dismissal until the signature changes.  Any
            // lobby state transition (join, leave, host change, etc.)
            // re-shows the popup so the player notices.
            string sig = BuildQueuePromptSig();
            if (_queuePromptDismissed)
            {
                if (sig == _queuePromptDismissedSig)
                {
                    _queuePromptShownKind = null;
                    _queuePromptPanel.style.display = UITK.DisplayStyle.None;
                    return;
                }
                _queuePromptDismissed = false;
            }

            LobbyKind kind = showKind.Value;
            _queuePromptShownKind = kind;
            ResolveLobbyView(kind, out var exists, out var selfIsHost, out var selfIsMember,
                              out int memberCount, out string hostName, out byte queueByte);

            _queuePromptButtonRow.Clear();
            if (_queuePromptTitle != null) _queuePromptTitle.text = kind.DisplayName().ToUpper();

            int max = kind.MaxMembers();
            int min = kind.MinMembers();
            Color disabled = new Color(0.4f, 0.4f, 0.45f, 1f);
            Color dangerBg = new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f);

            // Queued / countdown state shared between host + member views.
            bool isQueued    = exists && queueByte == OpenWorldNetworkSync.QUEUE_WAITING;
            bool isCountdown = exists && queueByte != OpenWorldNetworkSync.QUEUE_WAITING
                                      && queueByte != OpenWorldNetworkSync.QUEUE_OPEN;
            string queueStatus = isCountdown
                ? "Match ready — starts in " + queueByte + "s."
                : (isQueued ? "Queued — waiting for the current minigame to end." : null);

            if (!exists)
            {
                _queuePromptStatus.text = "No lobby open. Host one to start " + kind.DisplayName() + ".";
                AddQueuePromptButton("HOST (H)", Accent, AccentDim,
                    () => RequestLobbyHost(kind));
                QueuePromptHostAvailable = true;
            }
            else if (selfIsHost)
            {
                if (queueStatus != null)
                {
                    _queuePromptStatus.text = queueStatus;
                    AddQueuePromptButton(isCountdown ? ("STARTS IN " + queueByte + "s") : "QUEUED",
                        disabled, new Color(Accent.r * 0.25f, Accent.g * 0.25f, Accent.b * 0.25f, 1f),
                        () => { });
                    AddQueuePromptButton("CANCEL (K)", Danger, dangerBg,
                        () => SendLobbyAction(3, kind, 0));
                    QueuePromptCancelAvailable = true;
                }
                else
                {
                    _queuePromptStatus.text = "Your lobby. " + memberCount + "/" + max
                                              + " ready. Launch when everyone's in.";
                    bool countOk = kind != LobbyKind.Pucklympics
                        || Pucklympics.IsValidPlayerCount(memberCount, ResolveLocalClientId());
                    bool canLaunch = memberCount >= min && countOk;
                    AddQueuePromptButton("LAUNCH (L)",
                        canLaunch ? Accent : disabled, AccentDim,
                        () =>
                        {
                            if (!canLaunch) return;
                            // Route through RequestLobbyLaunch so darts /
                            // time-trial get their mode picker modal
                            // instead of skipping straight to the game.
                            RequestLobbyLaunch(kind);
                        });
                    QueuePromptLaunchAvailable = canLaunch;
                    AddQueuePromptButton("CANCEL (K)", Danger, dangerBg,
                        () => SendLobbyAction(3, kind, 0));
                    QueuePromptCancelAvailable = true;
                }
            }
            else if (selfIsMember)
            {
                _queuePromptStatus.text = queueStatus
                    ?? ((string.IsNullOrEmpty(hostName) ? "Host" : hostName)
                        + "'s lobby. " + memberCount + "/" + max + ". Waiting for launch.");
                if (isCountdown)
                {
                    AddQueuePromptButton("STARTS IN " + queueByte + "s",
                        disabled, new Color(Accent.r * 0.25f, Accent.g * 0.25f, Accent.b * 0.25f, 1f),
                        () => { });
                }
                AddQueuePromptButton("LEAVE (K)", Danger, dangerBg,
                    () => SendLobbyAction(2, kind, 0));
                QueuePromptLeaveAvailable = true;
            }
            else if (memberCount < max)
            {
                _queuePromptStatus.text = (string.IsNullOrEmpty(hostName) ? "A host" : hostName)
                                          + " has a lobby open. " + memberCount + "/" + max + ".";
                if (kind.InviteOnly())
                {
                    _queuePromptStatus.text += " Invite-only.";
                }
                else
                {
                    AddQueuePromptButton("JOIN (J)", Accent, AccentDim,
                        () => SendLobbyAction(1, kind, 0));
                    QueuePromptJoinAvailable = true;
                }
            }
            else
            {
                _queuePromptStatus.text = (string.IsNullOrEmpty(hostName) ? "A host" : hostName)
                                          + "'s lobby is FULL (" + memberCount + "/" + max + ").";
                // No buttons — full lobby, nothing for a non-member to do.
            }

            _queuePromptPanel.style.display = UITK.DisplayStyle.Flex;
            _queuePromptPanel.BringToFront();
        }

        private void AddQueuePromptButton(string label, Color borderColor, Color bg, Action onClick)
        {
            var b = MakePopupButton(label, borderColor, bg);
            if (_queuePromptButtonRow.childCount > 0) b.style.marginLeft = 6;
            b.clicked += onClick;
            _queuePromptButtonRow.Add(b);
        }

        // ─────────────────────────────────────────────────────────────
        // Leave-Game prompt — bottom-center popup shown to a participant
        // of a running minigame who has skated out of that game's play
        // area.  Same styling as the queue prompt but danger-tinted, with
        // a single LEAVE GAME (K) button that forfeits the player's spot.
        // ─────────────────────────────────────────────────────────────

        private void BuildLeaveGamePanel(UITK.VisualElement root)
        {
            Color dangerBg = new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f);

            _leaveGamePanel = new UITK.VisualElement { name = "OWP_LeaveGamePanel" };
            _leaveGamePanel.style.position = UITK.Position.Absolute;
            // Bottom-center, same slot as the queue prompt (they never
            // show at the same time — queue prompt hides during a running
            // activity, this only shows during one).
            _leaveGamePanel.style.left   = new UITK.Length(50, UITK.LengthUnit.Percent);
            _leaveGamePanel.style.bottom = 140;
            _leaveGamePanel.style.translate = new UITK.StyleTranslate(
                new UITK.Translate(new UITK.Length(-50, UITK.LengthUnit.Percent), 0));
            _leaveGamePanel.style.width  = 360;
            _leaveGamePanel.style.paddingLeft  = 14; _leaveGamePanel.style.paddingRight  = 14;
            _leaveGamePanel.style.paddingTop   = 12; _leaveGamePanel.style.paddingBottom = 12;
            _leaveGamePanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _leaveGamePanel.style.borderTopLeftRadius = 10; _leaveGamePanel.style.borderTopRightRadius = 10;
            _leaveGamePanel.style.borderBottomLeftRadius = 10; _leaveGamePanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_leaveGamePanel, Danger);
            SetBorderWidth(_leaveGamePanel, 1f);
            _leaveGamePanel.style.display = UITK.DisplayStyle.None;
            _leaveGamePanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            _leaveGameTitle = new UITK.Label("MINIGAME");
            _leaveGameTitle.style.fontSize = 11;
            _leaveGameTitle.style.color = TextDim;
            _leaveGameTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            _leaveGameTitle.style.letterSpacing = 3;
            _leaveGameTitle.style.marginBottom = 4;
            _leaveGameTitle.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_leaveGameTitle);
            _leaveGamePanel.Add(_leaveGameTitle);

            _leaveGameStatus = new UITK.Label("You've left the play area. Leave the game?");
            _leaveGameStatus.style.fontSize = 12;
            _leaveGameStatus.style.color = TextPrimary;
            _leaveGameStatus.style.whiteSpace = UITK.WhiteSpace.Normal;
            _leaveGameStatus.style.marginBottom = 8;
            _leaveGameStatus.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_leaveGameStatus);
            _leaveGamePanel.Add(_leaveGameStatus);

            var btnRow = new UITK.VisualElement();
            btnRow.style.flexDirection = UITK.FlexDirection.Row;
            btnRow.style.justifyContent = UITK.Justify.Center;
            var leaveBtn = MakePopupButton("LEAVE GAME (K)", Danger, dangerBg);
            leaveBtn.clicked += LeaveRunningGameFromPrompt;
            btnRow.Add(leaveBtn);
            _leaveGamePanel.Add(btnRow);

            var hint = new UITK.Label("Hotkey works even while skating.");
            hint.style.fontSize = 10;
            hint.style.color = TextDim;
            hint.style.marginTop = 6;
            hint.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(hint);
            _leaveGamePanel.Add(hint);

            // Dismiss × — top-right.  Sticks until the player re-enters
            // their play area or the game ends (see RefreshLeaveGamePrompt).
            var dismissBtn = new UITK.Button { text = "×" };
            dismissBtn.style.position = UITK.Position.Absolute;
            dismissBtn.style.top = 2; dismissBtn.style.right = 4;
            dismissBtn.style.width = 22; dismissBtn.style.height = 22;
            dismissBtn.style.marginLeft = 0; dismissBtn.style.marginRight = 0;
            dismissBtn.style.marginTop = 0; dismissBtn.style.marginBottom = 0;
            dismissBtn.style.paddingLeft = 0; dismissBtn.style.paddingRight = 0;
            dismissBtn.style.paddingTop = 0; dismissBtn.style.paddingBottom = 0;
            dismissBtn.style.backgroundColor = new UITK.StyleColor(new Color(0, 0, 0, 0));
            dismissBtn.style.color = TextDim;
            dismissBtn.style.fontSize = 18;
            dismissBtn.style.unityFontStyleAndWeight = FontStyle.Bold;
            dismissBtn.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            SetBorderWidth(dismissBtn, 0f);
            ForceUIFont(dismissBtn);
            AddButtonFlash(dismissBtn);
            dismissBtn.clicked += DismissLeaveGamePrompt;
            _leaveGamePanel.Add(dismissBtn);

            root.Add(_leaveGamePanel);
        }

        private void HideLeaveGamePrompt()
        {
            if (_leaveGamePanel != null && _leaveGamePanel.style.display != UITK.DisplayStyle.None)
                _leaveGamePanel.style.display = UITK.DisplayStyle.None;
        }

        private void DismissLeaveGamePrompt()
        {
            _leaveGameDismissed = true;
            HideLeaveGamePrompt();
        }

        private void LeaveRunningGameFromPrompt()
        {
            if (!_leaveGameShownKind.HasValue) return;
            // Op 8 = leave running game.  Kind is informational only —
            // the server resolves which game the sender is in.
            SendLobbyAction(8, _leaveGameShownKind.Value, 0);
            // Suppress re-showing until the server's removal lands and
            // clears our ParticipantKind.  On a remote client that's a
            // round-trip; without this the prompt re-appears for the
            // frames between the click and the EndActivity.  Mark
            // dismissed (NOT null the shown kind — a null would make the
            // next refresh see a "kind change" and reset the dismissal,
            // re-showing the prompt).  The dismissal clears automatically
            // when the game ends (pk → null) or the player re-enters.
            _leaveGameDismissed = true;
            HideLeaveGamePrompt();
        }

        /// <summary>
        /// Recomputes the leave-game prompt's visibility.  Shown when the
        /// local player is a participant in a running lobby minigame
        /// (<see cref="UI.ActivityHud.ParticipantKind"/> is set) AND has
        /// skated out of that game's queue/play area.  Hidden while the
        /// F1 panel is open, for spectators, and once the user dismisses
        /// it (until they re-enter their area or the game ends).  Called
        /// every frame from <see cref="PollQueueAreaPresence"/>.
        /// </summary>
        private void RefreshLeaveGamePrompt()
        {
            if (_leaveGamePanel == null) return;

            // Inert on the title screen / vanilla servers.
            if (!Net.ModPresence.Active) { HideLeaveGamePrompt(); return; }

            // F1 open — the lobby side panel already lives here and would
            // overlap the prompt; the player can leave from there.
            if (_isVisible) { HideLeaveGamePrompt(); return; }

            var hud = UI.ActivityHud.Instance;
            LobbyKind? pk = (hud != null && hud.IsActive) ? hud.ParticipantKind : null;
            if (!pk.HasValue)
            {
                // Not in a lobby minigame (idle, or solo target practice).
                _leaveGameShownKind = null;
                _leaveGameDismissed = false;
                HideLeaveGamePrompt();
                return;
            }

            // Suppress for spectator / team-None — the server's per-player
            // teardown removes them from the game within ~0.5s anyway.
            ulong selfId = ResolveLocalClientId();
            if (selfId != ulong.MaxValue
                && PuckAttackBehaviour.IsPlayerEffectivelyDisconnected(selfId))
            {
                HideLeaveGamePrompt();
                return;
            }

            LobbyKind kind = pk.Value;

            // League Races 2-4 span the whole map — there's no "outside" to warn about.
            if (kind == LobbyKind.TimeTrial
                && OpenWorldNetworkSync.ActiveLeagueRaceNumber >= 2 && OpenWorldNetworkSync.ActiveLeagueRaceNumber <= 4)
            {
                _leaveGameOutsideSinceAbs = 0f;
                _leaveGameDismissed = false;
                _leaveGameShownKind = kind;
                HideLeaveGamePrompt();
                return;
            }

            // Test the SAME out-of-area boundary each game uses to drive
            // its all-players auto-cancel countdown (<Game>.IsPositionInPlayArea):
            // when a single player crosses it, prompt just them.  If we
            // can't resolve the body this frame, assume in-area (hide) so
            // a transient lookup miss never flashes the prompt.
            bool insideArea = true;
            try
            {
                var pm = GameApi.Players;
                if (pm != null && selfId != ulong.MaxValue)
                {
                    var p = pm.GetPlayerByClientId(selfId);
                    if (p != null && p.PlayerBody != null)
                        insideArea = IsInsidePlayEnvelope(kind, p.PlayerBody.transform.position);
                }
            }
            catch { insideArea = true; }

            if (insideArea)
            {
                // Actively playing — reset the debounce + dismissal so the
                // next exit re-prompts.
                _leaveGameOutsideSinceAbs = 0f;
                _leaveGameDismissed = false;
                _leaveGameShownKind = kind;
                HideLeaveGamePrompt();
                return;
            }

            // Outside the play area.  A new game since last render drops a
            // stale dismissal + restarts the debounce.
            if (_leaveGameShownKind != kind)
            {
                _leaveGameDismissed = false;
                _leaveGameOutsideSinceAbs = 0f;
            }
            _leaveGameShownKind = kind;

            // Grace before the prompt appears.  Time trial matches its
            // own out-of-area cancel grace (you skate away from the start
            // to race, so a brief excursion off the course shouldn't nag);
            // the fixed throw-stand games keep a short anti-flicker
            // debounce since leaving their tight area is deliberate.
            if (_leaveGameOutsideSinceAbs <= 0f) _leaveGameOutsideSinceAbs = Time.unscaledTime;
            if (Time.unscaledTime - _leaveGameOutsideSinceAbs < LeaveGameGraceSec(kind))
            {
                HideLeaveGamePrompt();
                return;
            }

            if (_leaveGameDismissed) { HideLeaveGamePrompt(); return; }

            if (_leaveGameTitle  != null) _leaveGameTitle.text = kind.DisplayName().ToUpper();
            if (_leaveGameStatus != null)
                _leaveGameStatus.text = "You've left the play area. Leave the game?";
            _leaveGamePanel.style.display = UITK.DisplayStyle.Flex;
            _leaveGamePanel.BringToFront();
        }

        // Seconds the local player must be continuously outside the play
        // area before the prompt appears.  Time trial uses its own
        // out-of-area cancel grace so racing the course never nags;
        // the others use a short anti-flicker debounce.
        private static float LeaveGameGraceSec(LobbyKind kind)
        {
            switch (kind)
            {
                case LobbyKind.TimeTrial: return TimeTrial.OutOfAreaGracePeriod;
                default:                  return LeaveGameDebounceSec;
            }
        }

        // Mirror of each game's own out-of-area boundary (the one that
        // drives its all-players cancel countdown) for a single position.
        // Keeps the leave prompt's trigger identical to the auto-cancel's.
        private static bool IsInsidePlayEnvelope(LobbyKind kind, Vector3 pos)
        {
            switch (kind)
            {
                case LobbyKind.DartsDuel:    return DartsDuel.IsPositionInPlayArea(pos);
                case LobbyKind.SkeeballDuel: return SkeeballDuel.IsPositionInPlayArea(pos);
                case LobbyKind.CurlingDuel:  return CurlingDuel.IsPositionInPlayArea(pos);
                case LobbyKind.TimeTrial:    return TimeTrial.IsPositionInPlayArea(pos);
            }
            return true;
        }

        /// <summary>
        /// K-hotkey handler for the leave-game prompt.  Returns true when
        /// the key fired (so Update can early-return).  Only active while
        /// the prompt is visible.
        /// </summary>
        public bool TryHandleLeaveGameHotkey(UnityEngine.InputSystem.Key key)
        {
            if (!LeaveGamePromptVisible) return false;
            if (!_leaveGameShownKind.HasValue) return false;
            if (key == UnityEngine.InputSystem.Key.K)
            {
                LeaveRunningGameFromPrompt();
                return true;
            }
            return false;
        }

        // Walk the current LobbySnapshots for the given activity kind.
        // Returns false-default values when no matching lobby exists.
        private static void ResolveLobbyView(LobbyKind kind, out bool exists, out bool selfIsHost,
            out bool selfIsMember, out int memberCount, out string hostName, out byte queueByte)
        {
            exists = false; selfIsHost = false; selfIsMember = false;
            memberCount = 0; hostName = null; queueByte = OpenWorldNetworkSync.QUEUE_OPEN;

            var snaps = OpenWorldNetworkSync.LobbySnapshots;
            if (snaps == null) return;
            ulong selfId = ResolveLocalClientId();
            for (int i = 0; i < snaps.Length; i++)
            {
                if ((LobbyKind)snaps[i].Kind != kind) continue;
                exists       = true;
                hostName     = snaps[i].HostName;
                memberCount  = snaps[i].Members != null ? snaps[i].Members.Length : 0;
                selfIsHost   = snaps[i].HostId == selfId;
                queueByte    = snaps[i].QueueByte;
                if (snaps[i].Members != null)
                {
                    for (int j = 0; j < snaps[i].Members.Length; j++)
                    {
                        if (snaps[i].Members[j].ClientId == selfId) { selfIsMember = true; break; }
                    }
                }
                return;
            }
        }

        /// <summary>
        /// Dispatch a queue-prompt hotkey.  Returns true if the key
        /// fired an action (so Update can early-return).  Mapping:
        ///   H → Host, J → Join, L → Launch, K → Leave OR Cancel.
        /// Only the action currently shown on the prompt fires, and
        /// the action targets the activity currently rendered on the
        /// popup — that's the queue area when standing inside one, or
        /// the player's own lobby when they've already joined / hosted.
        /// </summary>
        public bool TryHandleQueuePromptHotkey(UnityEngine.InputSystem.Key key)
        {
            if (!QueuePromptVisible) return false;
            // _queuePromptShownKind reflects what's currently rendered
            // (which may be a lobby the player is in even when they're
            // outside the queue area), so hotkeys keep working from
            // anywhere they can see the popup.
            if (!_queuePromptShownKind.HasValue) return false;
            LobbyKind kind = _queuePromptShownKind.Value;
            switch (key)
            {
                case UnityEngine.InputSystem.Key.H:
                    if (!QueuePromptHostAvailable) return false;
                    RequestLobbyHost(kind);
                    return true;
                case UnityEngine.InputSystem.Key.J:
                    if (!QueuePromptJoinAvailable) return false;
                    SendLobbyAction(1, kind, 0);
                    return true;
                case UnityEngine.InputSystem.Key.L:
                    if (!QueuePromptLaunchAvailable) return false;
                    // Route through RequestLobbyLaunch so darts /
                    // time-trial get their mode picker modal instead
                    // of skipping straight to the game.
                    RequestLobbyLaunch(kind);
                    return true;
                case UnityEngine.InputSystem.Key.K:
                    if (QueuePromptCancelAvailable) { SendLobbyAction(3, kind, 0); return true; }
                    if (QueuePromptLeaveAvailable)  { SendLobbyAction(2, kind, 0); return true; }
                    return false;
            }
            return false;
        }

        // ─────────────────────────────────────────────────────────────
        // Respawn-puck start tip — transient bottom-center popup shown to
        // a participant for a few seconds when their minigame begins.
        // Same styling as the queue / leave-game prompts; no buttons (it's
        // informational and self-dismisses).  Sat a notch above the
        // queue/leave slot so the rare overlap with a leave prompt can't
        // hide either.
        // ─────────────────────────────────────────────────────────────

        private void BuildRespawnTipPanel(UITK.VisualElement root)
        {
            _respawnTipPanel = new UITK.VisualElement { name = "OWP_RespawnTipPanel" };
            _respawnTipPanel.style.position = UITK.Position.Absolute;
            _respawnTipPanel.style.left   = new UITK.Length(50, UITK.LengthUnit.Percent);
            // Higher than the queue/leave prompts (bottom: 140) so it never
            // overlaps a leave-game prompt that could appear in the same
            // window if the player skates out of the play area at the start.
            _respawnTipPanel.style.bottom = 290;
            _respawnTipPanel.style.translate = new UITK.StyleTranslate(
                new UITK.Translate(new UITK.Length(-50, UITK.LengthUnit.Percent), 0));
            _respawnTipPanel.style.width  = 360;
            _respawnTipPanel.style.paddingLeft  = 14; _respawnTipPanel.style.paddingRight  = 14;
            _respawnTipPanel.style.paddingTop   = 12; _respawnTipPanel.style.paddingBottom = 12;
            _respawnTipPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _respawnTipPanel.style.borderTopLeftRadius = 10; _respawnTipPanel.style.borderTopRightRadius = 10;
            _respawnTipPanel.style.borderBottomLeftRadius = 10; _respawnTipPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_respawnTipPanel, Accent);
            SetBorderWidth(_respawnTipPanel, 1f);
            _respawnTipPanel.style.display = UITK.DisplayStyle.None;
            // Don't steal clicks — purely informational.
            _respawnTipPanel.pickingMode = UITK.PickingMode.Ignore;

            _respawnTipTitle = new UITK.Label("PRACTICE");
            _respawnTipTitle.style.fontSize = 11;
            _respawnTipTitle.style.color = TextDim;
            _respawnTipTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            _respawnTipTitle.style.letterSpacing = 3;
            _respawnTipTitle.style.marginBottom = 4;
            _respawnTipTitle.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_respawnTipTitle);
            _respawnTipPanel.Add(_respawnTipTitle);

            _respawnTipStatus = new UITK.Label("Press [MMB] to respawn your puck");
            _respawnTipStatus.style.fontSize = 13;
            _respawnTipStatus.style.color = TextPrimary;
            _respawnTipStatus.style.whiteSpace = UITK.WhiteSpace.Normal;
            _respawnTipStatus.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_respawnTipStatus);
            _respawnTipPanel.Add(_respawnTipStatus);

            root.Add(_respawnTipPanel);
        }

        /// <summary>
        /// Show the respawn-puck start tip for <paramref name="seconds"/>.
        /// Called from the CMM drain (OpenWorldNetworkSync.ApplyRespawnTipLocally)
        /// when the server announces a minigame start for this client.
        /// <paramref name="participantKind"/> is the LobbyKind byte, or 0xFF
        /// for solo target practice.
        /// </summary>
        public void ShowRespawnTip(byte participantKind, float seconds)
        {
            if (_respawnTipPanel == null) return;
            // Inert on the title screen / vanilla servers.
            if (!Net.ModPresence.Active) return;

            string title = participantKind == 0xFF
                ? "PRACTICE"
                : ((LobbyKind)participantKind).DisplayName().ToUpper();
            // Curling resets a stone rather than respawning a puck — match
            // the in-game "Stone reset" wording so the tip reads true there.
            string action = participantKind == (byte)LobbyKind.CurlingDuel
                ? "reset your stone"
                : "respawn your puck";
            string keyText = ResolveSpawnKeyText();

            if (_respawnTipTitle != null) _respawnTipTitle.text = title;
            if (_respawnTipStatus != null)
                _respawnTipStatus.text = keyText != null
                    ? ("Press [" + keyText + "] to " + action)
                    : ("Bind a Spawn Puck key to " + action);

            _respawnTipHideAtAbs = Time.unscaledTime + Mathf.Max(0.5f, seconds);
            // Actual show/hide is tick-managed (see TickRespawnTip) so the
            // tip respects the F1 menu without being dropped: when the HOST
            // launches from the F1 panel the launch runs synchronously and
            // ShowRespawnTip fires BEFORE HideUI closes the menu, so showing
            // here unconditionally would either draw over F1 or — with an
            // _isVisible guard — drop the tip outright.  Reveal immediately
            // only when the menu is already closed; otherwise the next tick
            // shows it the instant F1 closes (same frame, for the host).
            if (!_isVisible)
            {
                _respawnTipPanel.style.display = UITK.DisplayStyle.Flex;
                _respawnTipPanel.BringToFront();
            }
        }

        private void HideRespawnTip()
        {
            _respawnTipHideAtAbs = 0f;
            if (_respawnTipPanel != null && _respawnTipPanel.style.display != UITK.DisplayStyle.None)
                _respawnTipPanel.style.display = UITK.DisplayStyle.None;
        }

        // Per-frame upkeep for the respawn tip.  Ends it once its window
        // elapses (or the mod goes inert); while the window is live, the
        // tip is visible only when the F1 menu is closed — opening F1
        // merely parks it (without resetting the timer) and closing F1
        // brings it back for whatever time remains.  Called from
        // PollQueueAreaPresence (runs every frame).
        private void TickRespawnTip()
        {
            if (_respawnTipHideAtAbs <= 0f) return;
            if (!Net.ModPresence.Active || Time.unscaledTime >= _respawnTipHideAtAbs)
            {
                HideRespawnTip();
                return;
            }
            if (_respawnTipPanel == null) return;
            var want = _isVisible ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
            if (_respawnTipPanel.style.display != want)
            {
                _respawnTipPanel.style.display = want;
                if (want == UITK.DisplayStyle.Flex) _respawnTipPanel.BringToFront();
            }
        }

        // Friendly name of the key currently bound to /owp_spawn (Spawn
        // Puck), e.g. "MMB" or "Ctrl+G".  null when the command is unbound.
        private static string ResolveSpawnKeyText()
        {
            try
            {
                var binds = OWPKeybindManager.Config != null ? OWPKeybindManager.Config.commandBinds : null;
                if (binds == null) return null;
                foreach (var entry in binds)
                {
                    if (!OWPKeybindManager.ParseCommandEntry(entry, out var cmd, out var keySpec)) continue;
                    if (!string.Equals(cmd, "/owp_spawn", StringComparison.OrdinalIgnoreCase)) continue;
                    return OWPKeybindManager.TryParseChord(keySpec, out var kc)
                        ? OWPKeybindManager.ChordToString(kc)
                        : keySpec;
                }
            }
            catch { /* fall through to null */ }
            return null;
        }

        // ── Idle-puck nudge UI ───────────────────────────────────────────

        private void BuildIdleSpawnPromptPanel(UITK.VisualElement root)
        {
            _idleSpawnPromptPanel = new UITK.VisualElement { name = "OWP_IdleSpawnPromptPanel" };
            _idleSpawnPromptPanel.style.position = UITK.Position.Absolute;
            _idleSpawnPromptPanel.style.left   = new UITK.Length(50, UITK.LengthUnit.Percent);
            // Above the respawn tip (bottom: 290) so the two never overlap if
            // both happen to be live (e.g. during solo target practice, which
            // isn't a gated "activity").
            _idleSpawnPromptPanel.style.bottom = 380;
            _idleSpawnPromptPanel.style.translate = new UITK.StyleTranslate(
                new UITK.Translate(new UITK.Length(-50, UITK.LengthUnit.Percent), 0));
            _idleSpawnPromptPanel.style.width  = 360;
            _idleSpawnPromptPanel.style.paddingLeft  = 14; _idleSpawnPromptPanel.style.paddingRight  = 14;
            _idleSpawnPromptPanel.style.paddingTop   = 12; _idleSpawnPromptPanel.style.paddingBottom = 12;
            _idleSpawnPromptPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _idleSpawnPromptPanel.style.borderTopLeftRadius = 10; _idleSpawnPromptPanel.style.borderTopRightRadius = 10;
            _idleSpawnPromptPanel.style.borderBottomLeftRadius = 10; _idleSpawnPromptPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_idleSpawnPromptPanel, Accent);
            SetBorderWidth(_idleSpawnPromptPanel, 1f);
            _idleSpawnPromptPanel.style.display = UITK.DisplayStyle.None;
            // Interactive — the checkbox needs clicks (works whenever the
            // cursor is free, i.e. while F1 is open).
            _idleSpawnPromptPanel.pickingMode = UITK.PickingMode.Position;

            var title = new UITK.Label("TIP");
            title.style.fontSize = 11;
            title.style.color = TextDim;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            title.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(title);
            _idleSpawnPromptPanel.Add(title);

            _idleSpawnPromptStatus = new UITK.Label("Press [MMB] to spawn a puck");
            _idleSpawnPromptStatus.style.fontSize = 13;
            _idleSpawnPromptStatus.style.color = TextPrimary;
            _idleSpawnPromptStatus.style.whiteSpace = UITK.WhiteSpace.Normal;
            _idleSpawnPromptStatus.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_idleSpawnPromptStatus);
            _idleSpawnPromptPanel.Add(_idleSpawnPromptStatus);

            // "Don't show this again" checkbox row.  Manual box + label
            // (rather than a UITK Toggle) for styling consistency.  Clicking
            // anywhere on the row toggles the opt-out and persists it.
            var checkRow = new UITK.VisualElement();
            checkRow.style.flexDirection = UITK.FlexDirection.Row;
            checkRow.style.alignItems = UITK.Align.Center;
            checkRow.style.justifyContent = UITK.Justify.Center;
            checkRow.style.marginTop = 8;

            var box = new UITK.VisualElement();
            box.style.width = 16; box.style.height = 16;
            box.style.marginRight = 8;
            box.style.backgroundColor = new UITK.StyleColor(ButtonBg);
            box.style.borderTopLeftRadius = 4; box.style.borderTopRightRadius = 4;
            box.style.borderBottomLeftRadius = 4; box.style.borderBottomRightRadius = 4;
            box.style.alignItems = UITK.Align.Center;
            box.style.justifyContent = UITK.Justify.Center;
            SetBorderColor(box, Accent);
            SetBorderWidth(box, 1f);

            _idleSpawnPromptCheckMark = new UITK.Label("✓");   // ✓
            _idleSpawnPromptCheckMark.style.fontSize = 12;
            _idleSpawnPromptCheckMark.style.color = Accent;
            _idleSpawnPromptCheckMark.style.unityFontStyleAndWeight = FontStyle.Bold;
            _idleSpawnPromptCheckMark.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            _idleSpawnPromptCheckMark.style.display = IdleSpawnPromptOptedOut
                ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            ForceUIFont(_idleSpawnPromptCheckMark);
            box.Add(_idleSpawnPromptCheckMark);
            checkRow.Add(box);

            var checkLabel = new UITK.Label("Don't show again  ·  or press [Backspace]");
            checkLabel.style.fontSize = 12;
            checkLabel.style.color = TextMuted;
            ForceUIFont(checkLabel);
            checkRow.Add(checkLabel);

            checkRow.RegisterCallback<UITK.PointerUpEvent>(_ => ToggleIdleSpawnPromptOptOut());
            _idleSpawnPromptPanel.Add(checkRow);

            root.Add(_idleSpawnPromptPanel);
        }

        /// <summary>
        /// Show the idle "press [key] to spawn a puck" nudge for
        /// <paramref name="seconds"/>.  Routed from the CMM drain
        /// (OpenWorldNetworkSync.ApplyIdleSpawnPromptLocally) when the server
        /// detects this client has gone idle.  No-op when the player has
        /// opted out locally, or on a vanilla / title screen.
        /// </summary>
        public void ShowIdleSpawnPrompt(float seconds)
        {
            if (_idleSpawnPromptPanel == null) return;
            if (!Net.ModPresence.Active) return;
            if (IdleSpawnPromptOptedOut) return;

            string keyText = ResolveSpawnKeyText();
            if (_idleSpawnPromptStatus != null)
                _idleSpawnPromptStatus.text = keyText != null
                    ? ("Press [" + keyText + "] to spawn a puck")
                    : "Bind a Spawn Puck key to spawn a puck";

            _idleSpawnPromptHideAtAbs = Time.unscaledTime + Mathf.Max(0.5f, seconds);
            _idleSpawnPromptPanel.style.display = UITK.DisplayStyle.Flex;
            _idleSpawnPromptPanel.BringToFront();
        }

        private void HideIdleSpawnPrompt()
        {
            _idleSpawnPromptHideAtAbs = 0f;
            if (_idleSpawnPromptPanel != null
                && _idleSpawnPromptPanel.style.display != UITK.DisplayStyle.None)
                _idleSpawnPromptPanel.style.display = UITK.DisplayStyle.None;
        }

        // Per-frame upkeep.  Ends the nudge once its window elapses (or the
        // mod goes inert).  Unlike the respawn tip it stays visible through
        // an F1 open so the checkbox is reachable — we just keep it on top.
        private void TickIdleSpawnPrompt()
        {
            if (_idleSpawnPromptHideAtAbs <= 0f) return;
            if (!Net.ModPresence.Active || Time.unscaledTime >= _idleSpawnPromptHideAtAbs)
            {
                HideIdleSpawnPrompt();
                return;
            }
            if (_idleSpawnPromptPanel != null
                && _idleSpawnPromptPanel.style.display == UITK.DisplayStyle.Flex)
                _idleSpawnPromptPanel.BringToFront();

            // Hotkey opt-out.  The "don't show again" checkbox only works with
            // a free cursor (F1 open), but the nudge fires during normal play
            // when the cursor is locked to the camera — so the mouse can't
            // reach it.  Backspace (not a gameplay/movement key) while the
            // nudge is visible sets the opt-out and hides it.  Skipped while
            // chat is open so it doesn't swallow a backspace mid-message.
            if (!IsChatOpen() && WasKeyPressedThisFrame(KeyCode.Backspace))
                ToggleIdleSpawnPromptOptOut();
        }

        // Flip the "don't show again" opt-out and persist it.  Ticking it
        // hides the current nudge immediately; future server pushes are
        // ignored by ShowIdleSpawnPrompt while the box stays ticked.
        private void ToggleIdleSpawnPromptOptOut()
        {
            bool optedOut = !IdleSpawnPromptOptedOut;
            PlayerPrefs.SetInt(IdleSpawnPromptOptOutKey, optedOut ? 1 : 0);
            try { PlayerPrefs.Save(); } catch { }
            if (_idleSpawnPromptCheckMark != null)
                _idleSpawnPromptCheckMark.style.display = optedOut
                    ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (optedOut) HideIdleSpawnPrompt();
        }

        // ─────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────

        private static ulong ResolveLocalClientId()
        {
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null) return nm.LocalClientId;
            }
            catch { }
            return ulong.MaxValue;
        }

        // Force the side panel open (called from the ACTIVITIES START
        // click).  Idempotent.  Refuses when F1 isn't open — the side
        // tab/panel only makes sense alongside the F1 menu (tab
        // visibility is gated on F1 via SetLobbySideUIVisible), and
        // showing the panel without it would leave a floating widget
        // on a skating player's screen.
        internal void ExpandLobbyPanel()
        {
            if (_lobbyPanel == null) return;
            if (!_isVisible) return;
            _lobbyPanelExpanded = true;
            _lobbyPanel.style.display = UITK.DisplayStyle.Flex;
            UpdateLobbyTranslate();
            _lobbyTab?.BringToFront();
            _lobbyPanel?.BringToFront();
        }

        /// <summary>
        /// One-shot auto-open when the local player transitions INTO hosting
        /// a lobby.  Reads the current snapshot for "am I the host of any
        /// open lobby"; on the false→true edge, opens the F1 menu (if it was
        /// closed) and expands the side lobby panel so the host immediately
        /// sees their lobby and its INVITE / INVITE ALL / LAUNCH controls.
        /// No-op while already hosting (so it doesn't re-grab focus on every
        /// snapshot); going back to not-hosting just re-arms the edge.
        /// </summary>
        private void MaybeAutoOpenOnBecomingHost()
        {
            ulong selfId = ResolveLocalClientId();
            bool nowHosting = false;
            var snaps = OpenWorldNetworkSync.LobbySnapshots;
            if (snaps != null)
            {
                for (int i = 0; i < snaps.Length; i++)
                {
                    if (snaps[i].HostId == selfId) { nowHosting = true; break; }
                }
            }

            if (nowHosting && !_wasHostingAnyLobby)
            {
                // Open the menu first — ExpandLobbyPanel refuses while F1 is
                // closed (the side panel only makes sense alongside it).
                if (!_isVisible) ShowUI();
                ExpandLobbyPanel();
            }
            _wasHostingAnyLobby = nowHosting;
        }

        // Compact pullout — 1/4 smaller than the original 340 px so it
        // takes less of the screen edge without losing readability.
        private const float LobbyPanelWidth = 255f;

        /// <summary>
        /// Legacy hook still wired to <c>_panel</c>'s GeometryChangedEvent
        /// + <see cref="OWPUI.ShowUI"/>.  Now just re-runs translate
        /// math + BringToFront — no layout reading needed, so it works
        /// on the very first frame before Yoga has measured anything.
        /// </summary>
        internal void RepositionLobbyOnPanelGeometry()
        {
            UpdateLobbyTranslate();
            _lobbyTab?.BringToFront();
            _lobbyPanel?.BringToFront();
        }

        // Map "__lobby_darts__" → LobbyKind.DartsDuel, etc.  Returns
        // false on unrecognised sentinels so the legacy chat-command
        // path can continue handling them.
        internal static bool TryGetLobbyKindForOpenSentinel(string cmd, out LobbyKind kind)
        {
            switch (cmd)
            {
                case "__lobby_darts__":     kind = LobbyKind.DartsDuel;    return true;
                case "__lobby_skeeball__":  kind = LobbyKind.SkeeballDuel; return true;
                case "__lobby_curling__":   kind = LobbyKind.CurlingDuel;  return true;
                case "__lobby_timetrial__": kind = LobbyKind.TimeTrial;    return true;
                case "__lobby_parkour__":   kind = LobbyKind.Parkour;      return true;
                case "__lobby_puckoff__":   kind = LobbyKind.PuckOff;      return true;
                case "__lobby_timetrial_race1__":
                case "__lobby_timetrial_race2__":
                case "__lobby_timetrial_race3__":
                case "__lobby_timetrial_race4__":
                                            kind = LobbyKind.TimeTrial;    return true;
                default:                    kind = LobbyKind.DartsDuel;    return false;
            }
        }

        internal static bool TryGetLobbyKindForStopSentinel(string cmd, out LobbyKind kind)
        {
            switch (cmd)
            {
                case "__lobby_darts_stop__":     kind = LobbyKind.DartsDuel;    return true;
                case "__lobby_skeeball_stop__":  kind = LobbyKind.SkeeballDuel; return true;
                case "__lobby_curling_stop__":   kind = LobbyKind.CurlingDuel;  return true;
                case "__lobby_timetrial_stop__": kind = LobbyKind.TimeTrial;    return true;
                case "__lobby_parkour_stop__":   kind = LobbyKind.Parkour;      return true;
                case "__lobby_puckoff_stop__":   kind = LobbyKind.PuckOff;      return true;
                default:                         kind = LobbyKind.DartsDuel;    return false;
            }
        }

        // Sync the START/STOP pill state for the lobby rows based on
        // whether the local client is a member of each lobby.  Wired
        // to OnLobbySnapshotChanged via RefreshLobbyUI.
        private void SyncActivityRowsFromLobby()
        {
            if (_activityActive == null || _activityPills == null) return;
            ulong selfId = ResolveLocalClientId();

            var snaps = OpenWorldNetworkSync.LobbySnapshots ?? System.Array.Empty<OpenWorldNetworkSync.LobbySnapshot>();
            // For each row that's a lobby OPEN sentinel, mark active if
            // self is a member of that kind's lobby.
            for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
            {
                if (!TryGetLobbyKindForOpenSentinel(ACTIVITY_BUTTONS[i].Command, out var kind)) continue;

                bool inLobby = false;
                for (int s = 0; s < snaps.Length; s++)
                {
                    if (snaps[s].Kind != (byte)kind) continue;
                    var members = snaps[s].Members;
                    for (int m = 0; m < members.Length; m++)
                    {
                        if (members[m].ClientId == selfId) { inLobby = true; break; }
                    }
                    break;
                }

                if (_activityActive[i] != inLobby)
                {
                    _activityActive[i] = inLobby;
                    if (_activityPills[i] != null) StyleActivityPill(_activityPills[i], i);
                }
            }
        }
            // ─────────────────────────────────────────────────────────────
        // Activity start: close the F1 UI and every prompt
        // ─────────────────────────────────────────────────────────────

        // Network callback (may run off the main thread): flag a close when
        // any activity bit turns on.  Update performs it.
        private void QueueUiCloseOnActivityStart()
        {
            byte mask = OpenWorldNetworkSync.ActiveActivityMask;
            if ((mask & ~_lastObservedActivityMask) != 0) _activityStartUiClosePending = true;
            _lastObservedActivityMask = mask;
        }

        private void CloseUiForActivityStart()
        {
            HideAnyPickerModal();
            if (_isVisible) HideUI();
            SetLobbySideUIVisible(false);
            HideChallengePopup();
            HideLobbyInvitePopup();
            HideRecordsTooltip();
            HideLeaveGamePrompt();
            HideRespawnTip();
            HideIdleSpawnPrompt();
            if (_queuePromptPanel != null) _queuePromptPanel.style.display = UITK.DisplayStyle.None;
            if (_parkourRespawnPrompt != null) _parkourRespawnPrompt.style.display = UITK.DisplayStyle.None;
        }

        // ─────────────────────────────────────────────────────────────
        // Pucklympics overlays
        // ─────────────────────────────────────────────────────────────

        private UITK.VisualElement MakeTopRightOverlay(string name, float top)
        {
            var ve = new UITK.VisualElement { name = name };
            ve.style.position = UITK.Position.Absolute;
            ve.style.top = top;
            ve.style.right = 18;
            ve.style.width = 300;
            ve.style.paddingLeft = 12; ve.style.paddingRight = 12;
            ve.style.paddingTop = 9;   ve.style.paddingBottom = 9;
            ve.style.backgroundColor = new UITK.StyleColor(PanelBg);
            ve.style.borderTopLeftRadius = 8; ve.style.borderTopRightRadius = 8;
            ve.style.borderBottomLeftRadius = 8; ve.style.borderBottomRightRadius = 8;
            SetBorderColor(ve, Accent);
            SetBorderWidth(ve, 1f);
            ve.style.display = UITK.DisplayStyle.None;
            ve.pickingMode = UITK.PickingMode.Ignore;
            return ve;
        }

        private void BuildPucklympicsScoreboard(UITK.VisualElement root)
        {
            _pucklympicsScoreboard = MakeTopRightOverlay("OWP_PucklympicsScoreboard", 18);
            var title = new UITK.Label("PUCKLYMPICS");
            title.style.color = Accent;
            title.style.fontSize = 11;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 2;
            ForceUIFont(title);
            _pucklympicsScoreboard.Add(title);

            _pucklympicsScoreboardText = new UITK.Label();
            _pucklympicsScoreboardText.style.color = TextPrimary;
            _pucklympicsScoreboardText.style.fontSize = 11;
            _pucklympicsScoreboardText.style.whiteSpace = UITK.WhiteSpace.Normal;
            _pucklympicsScoreboardText.style.marginTop = 4;
            ForceUIFont(_pucklympicsScoreboardText);
            _pucklympicsScoreboard.Add(_pucklympicsScoreboardText);
            root.Add(_pucklympicsScoreboard);
        }

        private void BuildPucklympicsPrompt(UITK.VisualElement root)
        {
            _pucklympicsPrompt = MakeTopRightOverlay("OWP_PucklympicsPrompt", 185);
            _pucklympicsPromptText = new UITK.Label();
            _pucklympicsPromptText.style.color = TextPrimary;
            _pucklympicsPromptText.style.fontSize = 12;
            _pucklympicsPromptText.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(_pucklympicsPromptText);
            _pucklympicsPrompt.Add(_pucklympicsPromptText);
            root.Add(_pucklympicsPrompt);
        }

        private void RefreshPucklympicsScoreboard()
        {
            if (_pucklympicsScoreboard == null) return;
            if (!TryGetRunningDetail(LobbyKind.Pucklympics, out var detail))
            {
                _pucklympicsScoreboard.style.display = UITK.DisplayStyle.None;
                return;
            }
            // The server joins standings with "  |  "; one per line here.
            _pucklympicsScoreboardText.text = (detail.ScoreText ?? "").Replace("  |  ", "\n");
            _pucklympicsScoreboard.style.display = UITK.DisplayStyle.Flex;
            _pucklympicsScoreboard.BringToFront();
        }

        // Competitor-only TAB prompt: "ready for the next event" or "vote to skip".
        private void RefreshPucklympicsPrompt()
        {
            if (_pucklympicsPrompt == null) return;
            _pucklympicsPromptMode = 0;
            if (!TryGetRunningDetail(LobbyKind.Pucklympics, out var detail))
            {
                _pucklympicsPrompt.style.display = UITK.DisplayStyle.None;
                return;
            }
            ulong self = ResolveLocalClientId();
            bool competing = detail.PlayerIds != null && Array.IndexOf(detail.PlayerIds, self) >= 0;
            byte mode = detail.PromptMode;
            if (!competing || (mode != Pucklympics.PromptReady && mode != Pucklympics.PromptVote))
            {
                _pucklympicsPrompt.style.display = UITK.DisplayStyle.None;
                return;
            }
            _pucklympicsPromptMode = mode;
            _pucklympicsPromptText.text = detail.PromptText ?? "";
            _pucklympicsPrompt.style.display = UITK.DisplayStyle.Flex;
            _pucklympicsPrompt.BringToFront();
        }

        private bool TryHandlePucklympicsPromptHotkey(UnityEngine.InputSystem.Keyboard keyboard)
        {
            if (keyboard == null || IsChatOpen() || _isCapturing) return false;
            if (_pucklympicsPromptMode == 0 || !keyboard.tabKey.wasPressedThisFrame) return false;
            byte op;
            if (_pucklympicsPromptMode == Pucklympics.PromptVote)   op = 15;   // vote skip
            else if (_pucklympicsPromptMode == Pucklympics.PromptReady) op = 16;   // ready for next event
            else return false;
            OpenWorldNetworkSync.SendLobbyActionToServer(op, (byte)LobbyKind.Pucklympics, 0);
            return true;
        }

        // ─────────────────────────────────────────────────────────────
        // Parkour respawn prompt
        // ─────────────────────────────────────────────────────────────

        private void BuildParkourRespawnPrompt(UITK.VisualElement root)
        {
            _parkourRespawnPrompt = new UITK.VisualElement { name = "OWP_ParkourRespawnPrompt" };
            var st = _parkourRespawnPrompt.style;
            st.position = UITK.Position.Absolute;
            st.left = new UITK.Length(50f, UITK.LengthUnit.Percent);
            st.bottom = 140;
            st.translate = new UITK.StyleTranslate(new UITK.Translate(new UITK.Length(-50f, UITK.LengthUnit.Percent), 0));
            st.width = 360;
            st.paddingLeft = 14; st.paddingRight = 14;
            st.paddingTop = 12;  st.paddingBottom = 12;
            st.backgroundColor = new UITK.StyleColor(PanelBg);
            st.borderTopLeftRadius = 10; st.borderTopRightRadius = 10;
            st.borderBottomLeftRadius = 10; st.borderBottomRightRadius = 10;
            SetBorderColor(_parkourRespawnPrompt, Accent);
            SetBorderWidth(_parkourRespawnPrompt, 1f);
            st.display = UITK.DisplayStyle.None;
            _parkourRespawnPrompt.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("PARKOUR");
            title.style.fontSize = 11;
            title.style.color = TextDim;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _parkourRespawnPrompt.Add(title);

            var body = new UITK.Label("Press CTRL R to Respawn");
            body.style.fontSize = 12;
            body.style.color = TextPrimary;
            ForceUIFont(body);
            _parkourRespawnPrompt.Add(body);
            root.Add(_parkourRespawnPrompt);
        }

        // Shown while racing Parkour and fallen below the course.
        private void TickParkourRespawnPrompt()
        {
            if (_parkourRespawnPrompt == null) return;
            var hud = UI.ActivityHud.Instance;
            bool show = Net.ModPresence.Active && !_isVisible
                        && hud != null && hud.IsActive && hud.ParticipantKind == LobbyKind.Parkour;
            try
            {
                if (show)
                {
                    ulong self = ResolveLocalClientId();
                    Player p = self != ulong.MaxValue ? GameApi.Players?.GetPlayerByClientId(self) : null;
                    show = p != null && p.PlayerBody != null
                           && ParkourMinigame.IsAtRespawnPromptPosition(p.PlayerBody.transform.position);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Parkour respawn prompt update failed: " + ex.Message);
                show = false;
            }
            var want = show ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (_parkourRespawnPrompt.style.display == want) return;
            _parkourRespawnPrompt.style.display = want;
            if (show) _parkourRespawnPrompt.BringToFront();
        }

        public bool TryHandleParkourRespawnHotkey(UnityEngine.InputSystem.Keyboard keyboard)
        {
            if (!ParkourRespawnPromptVisible || keyboard == null) return false;
            bool ctrl = keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed;
            if (!ctrl || !keyboard.rKey.wasPressedThisFrame) return false;
            SendLobbyAction(12, LobbyKind.Parkour, 0);
            return true;
        }
    }
}
