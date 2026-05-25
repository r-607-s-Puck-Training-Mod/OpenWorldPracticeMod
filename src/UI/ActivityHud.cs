using System.Reflection;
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
    /// — and DIRECTLY to label.text (not SetTick) so we can show "--:--"
    /// when idle instead of the SetTick formatter's forced "MM:SS".
    ///
    /// States:
    ///   Idle      — phase = "Spawn", time = "--:--"
    ///   Countdown — phase = "3" / "2" / "1" / "GO!"  (1 s each)
    ///   Active    — phase = label (e.g. "Target"), time = MM:SS countdown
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

        public bool IsActive => _activeLabel != null;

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
            FireStateChanged();
        }

        /// <summary>
        /// Score-display mode — write the two strings verbatim into
        /// PhaseLabel and TimeLabel, skip the 3-2-1-GO countdown, skip
        /// the auto-decrementing MM:SS clock.  Used by DartsDuel to
        /// push live scores per dart hit.  Idempotent: subsequent calls
        /// just update the text without restarting any countdown.
        /// </summary>
        public void BeginScoreActivity(string phaseText, string timeText)
        {
            bool wasActive = _activeLabel != null && _scoreMode;
            _activeLabel    = phaseText ?? "";
            _scoreTimeText  = timeText ?? "";
            _scoreMode      = true;
            // Push the countdown into the past so the LateUpdate's
            // "secsToCountdownEnd > 0" branch never fires for score
            // mode.  Belt and braces — _scoreMode short-circuits anyway.
            _countdownEndsAt = 0f;
            _activeEndsAt    = 0f;
            if (!wasActive) FireStateChanged();
        }

        public void EndActivity()
        {
            bool wasActive = _activeLabel != null;
            _activeLabel     = null;
            _activeEndsAt    = 0f;
            _countdownEndsAt = 0f;
            _scoreMode       = false;
            _scoreTimeText   = null;
            if (wasActive) FireStateChanged();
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

            if (_activeLabel == null)
            {
                // Idle: "Spawn" / "--:--"
                _phaseLabel.text = "Spawn";
                _timeLabel.text  = "--:--";
                return;
            }

            // Score-display mode: write the supplied strings verbatim,
            // bypass the countdown + MM:SS logic entirely.
            if (_scoreMode)
            {
                _phaseLabel.text = _activeLabel;
                _timeLabel.text  = _scoreTimeText ?? "";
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
                // EndActivity by now but as a safety go back to idle.
                EndActivity();
                _phaseLabel.text = "Spawn";
                _timeLabel.text  = "--:--";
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
    }
}
