using System.Reflection;
using MyPuckMod.Lobby;
using UnityEngine;
using UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    /// <summary>
    /// Client-side singleton that overlays per-player activity info on the
    /// vanilla scoreboard's PhaseLabel + TimeLabel (the top-of-screen HUD
    /// pair vanilla normally shows as "WARMUP" / "01:00" etc).
    ///
    /// Vanilla writes those labels only on Event_Everyone_OnGameStateChanged
    /// (every server tick update), so a per-frame override here wins the
    /// race for everything except that one event's window.  Writes go via
    /// reflected FieldInfo against the UIGameState's private Label fields
    /// — and DIRECTLY to label.text (not SetTick) so we can show
    /// time-of-day when idle instead of the SetTick formatter's forced
    /// "MM:SS".
    ///
    /// States:
    ///   Idle (spectator)  — phase = "SPECTATING",  time = local clock
    ///   Idle (in-world)   — phase = area name + " · PB X" suffix,
    ///                       time = local clock
    ///   Countdown         — phase = "3" / "2" / "1" / "GO!"  (1 s each),
    ///                       time = "--:--"
    ///   Active            — phase = label (e.g. "Target"),
    ///                       time = MM:SS countdown
    ///
    /// Use BeginActivity / EndActivity from anywhere (server-side for
    /// host, CMM handler for remote clients).
    /// </summary>
    public class ActivityHud : MonoBehaviour
    {
        public static ActivityHud Instance { get; private set; }

        // Reflected handles to UIGameState's private labels.  Cached on
        // first successful resolve so subsequent ticks are zero-overhead.
        private static FieldInfo _fiPhase;
        private static FieldInfo _fiTime;
        private static FieldInfo _fiBlueScore;
        private static FieldInfo _fiRedScore;

        private UIGameState _ui;
        private Label _phaseLabel;
        private Label _timeLabel;
        private Label _blueScoreLabel;
        private Label _redScoreLabel;

        // Active activity state.  Times are Time.unscaledTime stamps so
        // the activity isn't affected by paused / replay timeScale.
        private string _activeLabel;    // null when idle
        private float  _activeEndsAt;   // absolute Time.unscaledTime
        private float  _countdownEndsAt; // absolute Time.unscaledTime; <= now means countdown finished

        // Score-display mode (no countdown, no MM:SS).  Used by
        // DartsDuel to push live scores into the phase + time labels
        // without the 3-2-1-GO countdown and the auto-decrementing
        // MM:SS clock.  When true, LateUpdate writes _activeLabel
        // verbatim to PhaseLabel and _scoreTimeText verbatim to
        // TimeLabel, then returns early.
        private bool   _scoreMode;
        private string _scoreTimeText;

        // Warning overlay — temporary banner that REPLACES the phase /
        // time labels for a fixed duration without touching the
        // underlying activity state.  Used by MovingTarget's no-target
        // zone grace timer: "NO TARGET ZONE" + "10s" countdown.  When
        // <see cref="ClearWarning"/> fires (or the countdown expires)
        // LateUpdate goes back to the regular activity / idle rendering
        // — the target's MM:SS resumes from where it left off because
        // _activeLabel and _activeEndsAt are never touched by the
        // warning path.
        private string _warningLabel;
        private float  _warningEndsAt;
        // Tracks whether we've applied the red warning tint to the
        // phase/time labels so we know to revert their colour to the
        // cascaded default after the overlay clears.  Without this,
        // the labels stayed red into the next idle/active frame and
        // every subsequent area transition looked alarming.
        private bool   _warningColorApplied;
        // Bright crimson — high enough red channel to read clearly
        // against the HUD's dark backdrop, low enough green/blue so it
        // doesn't wash out into orange under TMP's outline / bloom.
        private static readonly Color WarningColor = new Color(1.0f, 0.25f, 0.25f, 1f);

        public bool IsActive => _activeLabel != null;

        // Which lobby minigame the local player is currently a participant
        // of, or -1 when idle / in a non-lobby activity (e.g. solo target
        // practice).  Set from the per-participant score-HUD message
        // (BeginScoreActivity) and cleared on EndActivity / a non-lobby
        // BeginActivity.  The lobby UI's "leave the play area" prompt reads
        // this to know which game to offer a LEAVE button for.
        private int _participantKind = -1;

        /// <summary>
        /// The lobby minigame the local player is participating in, or
        /// null when idle or in a non-lobby activity.  Used by the
        /// Leave-Game prompt to decide visibility + which queue area to
        /// watch.
        /// </summary>
        public LobbyKind? ParticipantKind =>
            _participantKind < 0 ? (LobbyKind?)null : (LobbyKind)_participantKind;

        /// <summary>
        /// Label of the currently-active activity (e.g. "Target" / "Target
        /// Easy" / "Target Hard"), or null when idle.  Read-only snapshot;
        /// subscribe to <see cref="OnStateChanged"/> to react to flips.
        /// </summary>
        public string ActiveLabel => _activeLabel;

        /// <summary>
        /// Fires after BeginActivity / EndActivity flips the HUD state.
        /// The OWPUI Activities tab subscribes so a target row's START/STOP
        /// button flips back to START when the session auto-expires or is
        /// ended by another path (e.g. a server-side teardown).
        /// </summary>
        public static event System.Action OnStateChanged;

        // ── Lifecycle ──────────────────────────────────────────────────

        public static void EnsureCreated()
        {
            if (Instance != null) return;
            // Headless dedicated servers have no UIGameState to overlay, no
            // local player to label, and no display to render to.  Creating
            // the MonoBehaviour anyway leaves a DontDestroyOnLoad object
            // doing a FindFirstObjectByType<UIGameState> scan every frame
            // for the lifetime of the server.  Skip entirely.
            if (Net.NetworkRoles.IsDedicatedServer) return;
            var go = new GameObject("OWP_ActivityHud");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<ActivityHud>();
        }

        public static void Shutdown()
        {
            if (Instance == null) return;
            // Release the score-label hide so the vanilla scoreboard
            // restores its 0/0 (or the actual server score) on the next
            // GameState event after Shutdown.  Set display back to its
            // initial cascade value via StyleKeyword.Null.
            Instance.ShowScoreLabels();
            Destroy(Instance.gameObject);
            Instance = null;
        }

        private void ShowScoreLabels()
        {
            if (_blueScoreLabel != null) _blueScoreLabel.style.display = StyleKeyword.Null;
            if (_redScoreLabel  != null) _redScoreLabel.style.display  = StyleKeyword.Null;
        }

        // ── Public API ─────────────────────────────────────────────────

        /// <summary>
        /// Start a new activity with the given label + total duration.
        /// Prepends a 3-2-1-GO countdown (4 s) for visual feel; the
        /// countdown shares the same Total duration window — it doesn't
        /// add time on top.  Re-callable: replacing an active activity is
        /// fine, just overwrites state.
        /// </summary>
        public void BeginActivity(string label, float durationSeconds)
        {
            _activeLabel    = label ?? "Activity";
            _activeEndsAt   = Time.unscaledTime + durationSeconds;
            _countdownEndsAt = Time.unscaledTime + 4f;  // 3,2,1,GO ~ 4 s
            _scoreMode      = false;
            _scoreTimeText  = null;
            // Countdown-mode activities are the non-lobby ones (solo
            // target practice); they're not leaveable via the play-area
            // prompt, so clear any stale participant kind.
            _participantKind = -1;
            FireStateChanged();
        }

        /// <summary>
        /// Score-display mode — write the two strings verbatim into
        /// PhaseLabel and TimeLabel, skip the 3-2-1-GO countdown, skip
        /// the auto-decrementing MM:SS clock.  Used by DartsDuel to
        /// push live scores per dart hit.  Idempotent: subsequent calls
        /// just update the text without restarting any countdown.
        /// </summary>
        public void BeginScoreActivity(string phaseText, string timeText, byte participantKind = 0xFF)
        {
            bool wasActive = _activeLabel != null && _scoreMode;
            _activeLabel    = phaseText ?? "";
            _scoreTimeText  = timeText ?? "";
            _scoreMode      = true;
            // Refresh the participant kind every score tick — cheap, and
            // self-heals if a late-join client missed the first message.
            _participantKind = participantKind == 0xFF ? -1 : participantKind;
            // Push the countdown into the past so the LateUpdate's
            // "secsToCountdownEnd > 0" branch never fires for score
            // mode.  Belt and braces — _scoreMode short-circuits anyway.
            _countdownEndsAt = 0f;
            _activeEndsAt    = 0f;
            // Force the phase / time labels visible.  Vanilla hides them
            // outside a real period (warmup / P1-P3 / overtime); in
            // open-world mode the GameManager never enters those states
            // so the labels stay collapsed and our text writes go to
            // an invisible element.  We resolve them lazily in
            // LateUpdate, so resolve now (or no-op if already cached)
            // and set display=Flex unconditionally.
            EnsureLabelsVisible();
            if (!wasActive) FireStateChanged();
        }

        // Resolve phase + time labels via reflection (same path as
        // LateUpdate's TryResolveLabels) and set them to visible.
        // Safe to call repeatedly; cached _phaseLabel / _timeLabel are
        // reused.  No-op if UIGameState isn't in the scene yet — the
        // LateUpdate path will retry next frame.
        private void EnsureLabelsVisible()
        {
            if (_phaseLabel == null || _timeLabel == null)
            {
                if (!TryResolveLabels()) return;
            }
            if (_phaseLabel != null) _phaseLabel.style.display = DisplayStyle.Flex;
            if (_timeLabel  != null) _timeLabel.style.display  = DisplayStyle.Flex;
        }

        public void EndActivity()
        {
            bool wasActive = _activeLabel != null;
            _activeLabel     = null;
            _activeEndsAt    = 0f;
            _countdownEndsAt = 0f;
            _scoreMode       = false;
            _scoreTimeText   = null;
            // Score mode lets the time slot wrap (multi-line scoreboards);
            // put it back to single-line for timer activities.
            if (_timeLabel != null) _timeLabel.style.whiteSpace = StyleKeyword.Null;
            _participantKind = -1;
            // Clear any warning overlay too — if the activity itself
            // ends (target expired, server-side teardown) the warning
            // banner has nothing left to warn about.
            _warningLabel    = null;
            _warningEndsAt   = 0f;
            if (wasActive) FireStateChanged();
        }

        /// <summary>
        /// Show a temporary "warning" banner over the phase/time labels
        /// for <paramref name="durationSeconds"/> seconds.  The banner
        /// COEXISTS with any active activity — it does not clear
        /// <see cref="_activeLabel"/> or change the activity's deadline,
        /// so when the warning expires (or <see cref="ClearWarning"/>
        /// fires) the underlying target / minigame HUD resumes exactly
        /// where it was.  Re-callable: subsequent calls update the
        /// text + extend the deadline without flicker.
        /// </summary>
        public void ShowWarning(string label, float durationSeconds)
        {
            _warningLabel  = label ?? "";
            _warningEndsAt = Time.unscaledTime + Mathf.Max(0f, durationSeconds);
            EnsureLabelsVisible();
        }

        /// <summary>
        /// Explicit clear of the warning overlay.  Used when the
        /// condition that triggered the warning resolves (player leaves
        /// no-target zone) before the countdown reaches zero.
        /// </summary>
        public void ClearWarning()
        {
            _warningLabel  = null;
            _warningEndsAt = 0f;
        }

        private static void FireStateChanged()
        {
            // Wrapped so any UI subscriber that throws can't take down the
            // server-driven state machine.  All subscribers are on the main
            // thread (BeginActivity / EndActivity are called from CMM drain
            // or host-local short-circuit, both main-thread).
            try { OnStateChanged?.Invoke(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] ActivityHud.OnStateChanged handler threw: " + ex.Message);
            }
        }

        // ── Per-frame write ────────────────────────────────────────────

        void LateUpdate()
        {
            // Resolve labels lazily — the UI singleton may not exist yet on
            // first Awake (scene still loading).  Re-resolve every frame
            // until found; cheap, and self-heals across scene transitions
            // that recreate the panel.
            if (_phaseLabel == null || _timeLabel == null)
            {
                if (!TryResolveLabels()) return;
            }

            // Defensive re-hide of the team score boxes.  Vanilla's
            // OnGameStateChanged path can flip display back to Flex when
            // the period state mutates (warmup → game → overtime), and
            // a one-shot hide in TryResolveLabels lets the boxes re-pop
            // up briefly between server ticks.  Cheap StyleEnum write
            // when already None, so re-applying every frame is fine.
            if (_blueScoreLabel != null && _blueScoreLabel.style.display != DisplayStyle.None)
                _blueScoreLabel.style.display = DisplayStyle.None;
            if (_redScoreLabel != null && _redScoreLabel.style.display != DisplayStyle.None)
                _redScoreLabel.style.display = DisplayStyle.None;

            // Spectator / left-the-playfield override.  The warning, score,
            // and active branches below all paint their minigame HUD
            // regardless of team state — only the idle branch consults
            // IsLocalSpectator.  So a player who switches to spectator (or
            // leaves a team) mid-activity, most visibly during a minigame's
            // "FINAL" results linger, would keep that banner stuck on screen
            // until the server's per-player teardown reaches them (and, for a
            // game that forgets to send it, indefinitely).  Short-circuit to
            // the idle "SPECTATING" label so the HUD follows the spectator
            // immediately.  The underlying activity state is left untouched,
            // so it resumes if they rejoin before the server clears it.
            if (IsLocalSpectator())
            {
                // Drop any lingering warning tint so SPECTATING doesn't
                // paint red (the warning branch below is skipped now).
                if (_warningColorApplied)
                {
                    _phaseLabel.style.color = UnityEngine.UIElements.StyleKeyword.Null;
                    _timeLabel.style.color  = UnityEngine.UIElements.StyleKeyword.Null;
                    _warningColorApplied = false;
                }
                ApplyIdleLabels();
                return;
            }

            // Warning overlay takes precedence over both active + idle
            // rendering so the no-target-zone countdown is visible even
            // when the target's normal MM:SS HUD is running underneath
            // it.  Auto-expires when the countdown hits zero; the
            // underlying activity state is left untouched so it resumes
            // naturally on the next LateUpdate.  Text is tinted red so
            // the warning is unmistakable against the regular white-ish
            // phase / time labels — colour is reverted to the cascaded
            // default (StyleKeyword.Null) when the overlay clears.
            if (_warningLabel != null)
            {
                float warnRemaining = _warningEndsAt - Time.unscaledTime;
                if (warnRemaining > 0f)
                {
                    _phaseLabel.style.display = DisplayStyle.Flex;
                    _timeLabel.style.display  = DisplayStyle.Flex;
                    _phaseLabel.style.color   = new UnityEngine.UIElements.StyleColor(WarningColor);
                    _timeLabel.style.color    = new UnityEngine.UIElements.StyleColor(WarningColor);
                    _phaseLabel.text = _warningLabel;
                    _timeLabel.text  = Mathf.CeilToInt(warnRemaining).ToString() + "s";
                    _warningColorApplied = true;
                    return;
                }
                _warningLabel  = null;
                _warningEndsAt = 0f;
            }
            // Restore label colours once the overlay has cleared so the
            // idle / active branches paint in the cascaded default
            // instead of a lingering red.
            if (_warningColorApplied)
            {
                _phaseLabel.style.color = UnityEngine.UIElements.StyleKeyword.Null;
                _timeLabel.style.color  = UnityEngine.UIElements.StyleKeyword.Null;
                _warningColorApplied = false;
            }

            if (_activeLabel == null)
            {
                ApplyIdleLabels();
                return;
            }

            // Score-display mode: write the supplied strings verbatim,
            // bypass the countdown + MM:SS logic entirely.  Re-force
            // visibility every frame — vanilla's GameState event handler
            // can collapse phaseLabel between server ticks (e.g. when
            // the period state resets), and a one-shot show in
            // BeginScoreActivity isn't enough.
            if (_scoreMode)
            {
                _phaseLabel.style.display = DisplayStyle.Flex;
                _timeLabel.style.display  = DisplayStyle.Flex;
                _phaseLabel.text = _activeLabel;
                _timeLabel.text  = _scoreTimeText ?? "";
                _timeLabel.style.whiteSpace = WhiteSpace.Normal;
                return;
            }

            float now = Time.unscaledTime;
            float secsToCountdownEnd = _countdownEndsAt - now;

            if (secsToCountdownEnd > 0f)
            {
                // Countdown window — show "3" / "2" / "1" / "GO!" on
                // PhaseLabel, leave time as "--:--" so the activity
                // duration doesn't start ticking visually until GO!.
                // 4 s window: t∈(3,4] = "3", (2,3] = "2", (1,2] = "1", (0,1] = "GO!"
                string txt;
                if      (secsToCountdownEnd > 3f) txt = "3";
                else if (secsToCountdownEnd > 2f) txt = "2";
                else if (secsToCountdownEnd > 1f) txt = "1";
                else                              txt = "GO!";
                _phaseLabel.text = txt;
                _timeLabel.text  = "--:--";
                return;
            }

            // Active window — show the label + remaining MM:SS.
            float remaining = _activeEndsAt - now;
            if (remaining <= 0f)
            {
                // Activity ended client-side — server should have sent an
                // EndActivity by now but as a safety go back to idle.  Apply
                // the idle labels inline so the one frame between this
                // safety teardown and the next LateUpdate's idle path
                // doesn't flash a bare area name + "--:--" pair.
                EndActivity();
                ApplyIdleLabels();
                return;
            }
            int totalSec = Mathf.CeilToInt(remaining);
            int mm = totalSec / 60;
            int ss = totalSec % 60;
            _phaseLabel.text = _activeLabel;
            _timeLabel.text  = mm.ToString("D2") + ":" + ss.ToString("D2");
        }

        // ── Reflection helpers ─────────────────────────────────────────

        private bool TryResolveLabels()
        {
            if (_ui == null)
            {
                _ui = Object.FindFirstObjectByType<UIGameState>(FindObjectsInactive.Include);
                if (_ui == null) return false;
            }

            if (_fiPhase == null)
                _fiPhase = typeof(UIGameState).GetField("phaseLabel",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            if (_fiTime == null)
                _fiTime  = typeof(UIGameState).GetField("timeLabel",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            if (_fiBlueScore == null)
                _fiBlueScore = typeof(UIGameState).GetField("blueScoreLabel",
                    BindingFlags.Instance | BindingFlags.NonPublic);
            if (_fiRedScore == null)
                _fiRedScore  = typeof(UIGameState).GetField("redScoreLabel",
                    BindingFlags.Instance | BindingFlags.NonPublic);

            if (_fiPhase == null || _fiTime == null)
            {
                Debug.LogWarning("[OWP] ActivityHud: couldn't resolve UIGameState.phaseLabel / timeLabel via reflection — HUD overlay disabled.");
                return false;
            }

            _phaseLabel      = _fiPhase.GetValue(_ui) as Label;
            _timeLabel       = _fiTime.GetValue(_ui)  as Label;
            _blueScoreLabel  = _fiBlueScore != null ? _fiBlueScore.GetValue(_ui) as Label : null;
            _redScoreLabel   = _fiRedScore  != null ? _fiRedScore.GetValue(_ui)  as Label : null;

            // Score numbers are meaningless during open-world practice —
            // hide them inline so only the timer + activity label show.
            // Released on Shutdown so the vanilla scoreboard reappears on
            // the next server after disconnect.
            if (_blueScoreLabel != null) _blueScoreLabel.style.display = DisplayStyle.None;
            if (_redScoreLabel  != null) _redScoreLabel.style.display  = DisplayStyle.None;

            return _phaseLabel != null && _timeLabel != null;
        }

        // Debounce for the area-PB suffix in the idle phase label.  The
        // suffix is appended ONLY when the player has been in the same
        // area for a continuous window (≥ AREA_PB_SUFFIX_DELAY_SEC).
        // Without this, walking between two AreaIndicators makes the
        // closest-centre Voronoi lookup briefly flip into TARGET
        // PRACTICE / DARTS / etc. and the suffix " · PB 5" pops on
        // for a frame — which the player reads as "the target HUD
        // came back" because the label says TARGET + a number.  A
        // ~2 s dwell threshold is short enough not to feel laggy when
        // genuinely entering an area and long enough to filter every
        // walk-through I tried.
        private string _idleAreaLastName;
        private float  _idleAreaEnteredAt;
        private const float AREA_PB_SUFFIX_DELAY_SEC = 2.0f;

        // Writes the idle-state phase + time labels.  Centralised so the
        // active-end safety fallback and the regular idle branch render
        // identically — no one-frame flash of bare area name + "--:--"
        // between the safety teardown and the next LateUpdate.
        //
        //   Spectator → "SPECTATING" + local clock.
        //   In-world  → area name + " · PB X" suffix + local clock.
        //
        // "t" = ShortTimePattern from the OS regional settings (e.g.
        // "HH:mm" in DE, "h:mm tt" in US).
        private void ApplyIdleLabels()
        {
            if (_phaseLabel == null || _timeLabel == null) return;
            if (IsLocalSpectator())
            {
                _phaseLabel.text = "SPECTATING";
            }
            else
            {
                string area = ResolveIdleLabel();
                // Track dwell time in the current area.  Reset on any
                // area-name change so a brief walk-through never
                // accumulates enough dwell to surface the PB suffix.
                if (!string.Equals(area, _idleAreaLastName))
                {
                    _idleAreaLastName = area;
                    _idleAreaEnteredAt = Time.unscaledTime;
                }
                bool dwellMet = (Time.unscaledTime - _idleAreaEnteredAt) >= AREA_PB_SUFFIX_DELAY_SEC;
                string suffix = dwellMet ? Net.ClientPlayerRecords.SuffixForArea(area) : "";
                _phaseLabel.text = area + suffix;
            }
            _timeLabel.text = System.DateTime.Now.ToString("t");
        }

        // Idle-state location label.  Asks AreaRegistry which named
        // AreaIndicator centre the local player is closest to (XZ
        // Voronoi lookup; see AreaRegistry).  Returns "Spawn" when
        // nothing is registered (e.g. before /openworld) so the HUD
        // stays sensible.
        private static string ResolveIdleLabel()
        {
            try
            {
                var p = ResolveLocalPlayer();
                if (p != null && p.PlayerBody != null)
                {
                    Vector3 pos = p.PlayerBody.transform.position;
                    if (AreaRegistry.TryFindClosest(pos, out var name))
                        return name;
                }
            }
            catch { /* never let HUD polling tear down the frame */ }
            return "Spawn";
        }

        // True when the local player is spectating or hasn't yet picked a
        // team.  Covers three cases:
        //   • Team == None — pre-team-select window, or the brief slot
        //     between leaving a team and entering spectator mode.
        //   • IsSpectatorCameraSpawned — actively flying the spectator
        //     camera.  Team stays Blue/Red after picking Spectator from
        //     the team menu, so this is the only reliable signal.
        //   • No PlayerBody while not on team None — between PositionSelect
        //     and Play (no character to be "at" a location).
        // False when the player isn't resolvable yet (very early in scene
        // load) so the HUD doesn't blink to empty during join.
        private static bool IsLocalSpectator()
        {
            try
            {
                var p = ResolveLocalPlayer();
                if (p == null) return false;
                if (p.Team == PlayerTeam.None) return true;
                if (p.IsSpectatorCameraSpawned) return true;
                if (p.PlayerBody == null) return true;
                return false;
            }
            catch { return false; }
        }

        private static Player ResolveLocalPlayer()
        {
            var nm = Unity.Netcode.NetworkManager.Singleton;
            if (nm == null) return null;
            var pm = GameApi.Players;
            if (pm == null) return null;
            return pm.GetPlayerByClientId(nm.LocalClientId);
        }
    }
}
