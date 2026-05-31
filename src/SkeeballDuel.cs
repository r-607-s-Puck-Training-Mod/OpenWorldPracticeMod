using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Game-mode rule sets for multi-player skeeball.  Picked at launch
    /// via the lobby's mode modal.  All modes are turn-based PvP — the
    /// only difference is shot count per player (see
    /// <see cref="SkeeballDuel.ShotsForMode"/>).  Solo (1 player) uses
    /// the chosen mode's shot count but skips the win/loss framing.
    /// </summary>
    public enum SkeeballGameMode
    {
        /// 6-ball PvP: 6 shots per player, fastest round.
        Balls6  = 0,
        /// 9-ball PvP: 9 shots per player (the legacy default round size).
        Balls9  = 1,
        /// 16-ball PvP: 16 shots per player, longest round.
        Balls16 = 2,
    }

    /// <summary>
    /// Single-instance server-side skeeball-duel controller.  Counterpart
    /// to <see cref="TimeTrial"/>: a lobby of 1–4 players is teleported to
    /// the skeeball lane, a 3-minute round runs, and any puck a player
    /// owns that enters one of the three coloured scoring zones (see
    /// <see cref="SkeeballZone"/>) awards them the matching point value.
    ///
    /// Three mode profiles, all turn-based PvP, differing only in
    /// shots-per-player:
    ///   * Balls6   — 6 shots per player, fast round.
    ///   * Balls9   — 9 shots per player (legacy default).
    ///   * Balls16  — 16 shots per player, long round.
    ///
    /// HUD: per-participant score-display CMM, pushed every ~250 ms.
    ///   Phase  → position-aware status (see <see cref="BuildPhase"/>)
    ///            — solo "Score · 1500"; multi "1ST · 1500 (+500)" /
    ///            "1500 · Alice 5000 (-3500)"; coloured WIN! / TIED /
    ///            FINAL strings during the results linger.
    ///   Time   → MM:SS remaining while running; "FINAL" once ended.
    ///
    /// Puck-spawn (/owp_spawn) stays UNBLOCKED throughout — players
    /// whose puck rolls off the lane need a way to fetch a fresh one
    /// without forfeiting the round.  Scoring is capped at ONCE PER TURN
    /// (per shot) via <see cref="Entry.ScoredOnShot"/>, so a settled puck
    /// re-firing OnTriggerEnter — or a player spawning extra pucks — can't
    /// stack multiple scores onto a single throw.
    /// </summary>
    public static class SkeeballDuel
    {
        // Each player gets a fixed number of SHOTS (a shot = a puck thrown
        // out of the queue with speed, see ShotDetector), instead of a
        // round timer.  The round ends once every player has used all
        // their shots.  A shot is consumed on a valid throw, on a
        // teleport-back of an unresolved throw, or on a turn-clock
        // timeout.  ShotsPerPlayer is set per-round from the chosen
        // SkeeballGameMode in Start (see ShotsForMode below) — was a
        // hard-coded const (9) before the 6/9/16 mode picker.
        public static int  ShotsPerPlayer       { get; private set; } = 9;
        /// <summary>Per-mode shot-count lookup.</summary>
        public static int ShotsForMode(SkeeballGameMode m)
        {
            switch (m)
            {
                case SkeeballGameMode.Balls6:  return 6;
                case SkeeballGameMode.Balls16: return 16;
                case SkeeballGameMode.Balls9:
                default:                       return 9;
            }
        }
        // Brief window after the LAST shot is taken during which in-flight
        // pucks can still reach a zone and score before the round tallies.
        public const float ShotDrainGraceSec      = 4f;
        // Tight XZ radius around the lane stand within which the body,
        // stick blade, AND the puck's spawn position must all sit for
        // /owp_spawn to drop the puck in front; otherwise it's
        // repositioned onto the stand.  Must clear the ~2.1 m in-front
        // spawn offset but stay well under the broad shot-detection
        // queue.  Tunable.
        public const float StandSpawnRadius       = 3f;
        // 1-4 player cap matches the rest of the activity lobbies — solo
        // practice or up to a 4-way duel.
        public const int   MaxPlayers            = 4;
        // Results-linger window — keeps each participant's final score on
        // their HUD after the round ends so they can see who won before
        // the panel clears.  Matches the TimeTrial convention.
        public const float ResultsLingerSec      = 5f;
        // How long the colour-coded "+N pts → total" HUD flash sits on a
        // scorer's phase line after a hit.  Mirrors TimeTrial's penalty
        // flash — keeps the per-hit feedback on the HUD where the player
        // is already looking instead of chat-spamming during fast play.
        public const float ScoreFlashSec         = 2f;
        // Auto-cancel: if EVERY participant strays beyond this XZ
        // distance from the skeeball queue centroid (Skeeball_Body) for
        // OutOfAreaGracePeriod consecutive seconds, force-cancel the
        // round.  Generous radius so a player chasing a stray puck a
        // few metres off the lane doesn't trigger; only a genuine
        // wander-off counts.  Reset the moment any participant comes
        // back in range — partial drift doesn't penalise the others.
        public const float OutOfAreaDistance     = 20f;
        public const float OutOfAreaGracePeriod  = 15f;
        private const float HudBroadcastInterval = 0.25f;
        // PvP shot clock: seconds each player has on their turn before
        // the rotation advances.  10s is the user-chosen value — short
        // enough that a single 3-minute round produces many turns
        // (4 players × 10s = ~4 turns each in 3 min) without feeling
        // glacial.  Turn also auto-advances the moment the active
        // player scores, so accurate throws are rewarded with more
        // chances to score in the round.
        public const float TurnSeconds           = 10f;

        // Lobby-launched spread: one slot per join index (idx 0 → [0],
        // idx 1 → [1], …).  Four "body" coords first (ice-level
        // stands) then four "blade" coords (slightly elevated
        // positions) — all eight are body-teleport destinations.
        // Mirrors the DartsDuel.LobbySpots pattern; with MaxPlayers=4
        // only the first four are used in practice.
        public static readonly Vector3[] LobbySpots = new[]
        {
            ActivityTeleports.Skeeball1_Body,
            ActivityTeleports.Skeeball2_Body,
            ActivityTeleports.Skeeball3_Body,
            ActivityTeleports.Skeeball4_Body,
            ActivityTeleports.Skeeball1_Blade,
            ActivityTeleports.Skeeball2_Blade,
            ActivityTeleports.Skeeball3_Blade,
            ActivityTeleports.Skeeball4_Blade,
        };
        // Every valid skeeball thrower stand: the legacy single
        // Skeeball_Body + every LobbySpots entry.  Used by /owp_spawn
        // stand-proximity check so a thrower at any known slot is
        // recognised as "near a stand".
        public static readonly Vector3[] AllStands = BuildAllStands();
        private static Vector3[] BuildAllStands()
        {
            var arr = new Vector3[1 + LobbySpots.Length];
            arr[0] = ActivityTeleports.Skeeball_Body;
            for (int i = 0; i < LobbySpots.Length; i++) arr[1 + i] = LobbySpots[i];
            return arr;
        }

        private enum GlobalState { Idle, Running, Ending }
        private static GlobalState _state = GlobalState.Idle;
        // Rule set for the CURRENT round.  Set once in Start and read
        // throughout Update_Server / OnPuckHit / BuildPhase.  Solo
        // (1 participant) ignores this — the solo branch in every code
        // path falls through to the time-based path regardless of mode.
        private static SkeeballGameMode _mode = SkeeballGameMode.Balls9;

        private class Entry
        {
            public ulong  ClientId;
            public string Name;
            public int    Score;
            // Count of valid thrown shots (puck left the queue area with
            // speed) this round.  Defines "a shot" for skeeball — used
            // to drive the PvP turn rollover and available for stats.
            public int    Shots;
            // The shot index (value of Shots) on which this player last
            // SCORED.  Skeeball scores at most once per shot/turn: a hit is
            // only credited when ScoredOnShot != Shots, i.e. they haven't
            // already scored since their last throw.  -1 = never scored.
            // A puck that clips a lower zone then a higher one within the
            // same shot still upgrades (see OnPuckHit) — that's one score,
            // not two.  Resets implicitly each turn because Shots ticks up
            // on every throw.
            public int    ScoredOnShot = -1;
            // Per-hit HUD flash: while ScoreFlashUntilAbs is in the
            // future, BuildPhase replaces the normal line with a
            // colour-coded "+LastScoreEarned → Score" so the player sees
            // their hit and the new total at once.  Set in OnPuckHit.
            public int    LastScoreEarned;
            public float  ScoreFlashUntilAbs;
            // 2-second HUD flash window for the cross-cutting
            // "last-touch-in-queue" gate.  When in the future, BuildPhase
            // overrides the normal phase text with an orange RETRY
            // banner so the player understands their hit didn't count.
            public float  RetryFlashUntilAbs;
        }

        private static readonly Dictionary<ulong, Entry> _players
            = new Dictionary<ulong, Entry>();
        // Drain deadline — armed (set > 0) once every player is out of
        // shots; when it elapses the round tallies.  0 = not yet armed.
        private static float _drainUntilAbs;
        private static float _resultsEndAbs;     // Time.time results-linger expiry
        private static float _nextHudBroadcastAbs;
        // Wall-clock at which the round went Running — drives the lobby
        // panel's LIVE-card "elapsed" readout (see TryGetRunningSnapshot).
        private static float _startTimeAbs;
        // ── "MISS" pop bookkeeping ──────────────────────────────────────
        // When a shot leaves the queue we arm a per-player miss watch; if
        // the shot hasn't scored within MissPopDelaySec the puck gets a
        // floating "MISS".  Keyed by client id and overwritten on each new
        // shot (a fresh throw supersedes the prior one).  Cleared on a
        // score (OnPuckHit) and on teardown.
        private struct ShotMiss { public ushort PuckId; public Vector3 Pos; public float Deadline; }
        private static readonly Dictionary<ulong, ShotMiss> _shotMiss
            = new Dictionary<ulong, ShotMiss>();
        // Delay before a no-score shot shows "MISS" — long enough for a
        // slow puck to still reach a zone first.  User-chosen ~3 s.
        public const float MissPopDelaySec = 3f;
        // Wall-clock at which the round auto-cancels because every
        // participant has been out-of-area continuously.  0 means at
        // least one participant is still in-range (or we're not yet
        // running) — checking >0 is the "warning is active" flag the
        // HUD reads.
        private static float _outOfAreaCancelAtAbs;

        // ── PvP turn state ───────────────────────────────────────────
        // Round-robin rotation populated in Start when mode==PvP && count>1.
        // _turnOrder mirrors the participant insertion order; _currentTurnIdx
        // walks through it modulo Count.  _turnEndAbs is the wall-clock at
        // which the active turn rolls over even if the player hasn't scored
        // yet.  All three are cleared in FinalizeDuel.
        private static readonly List<ulong> _turnOrder = new List<ulong>();
        private static int   _currentTurnIdx;
        private static float _turnEndAbs;
        // True iff the current round is multi-player (turn-based) —
        // shorthand the HUD + OnPuckHit + Update_Server all gate on.
        // Solo (1 player) evaluates this false so it keeps free-form
        // play; all multi-player rounds are now turn-based regardless
        // of mode (Co-op was removed when the 6/9/16 ball-count modes
        // landed — they're all PvP variants).
        private static bool IsTurnBasedRound =>
            _state == GlobalState.Running
            && _players.Count > 1;

        public static bool IsActive => _state != GlobalState.Idle;
        public static bool IsParticipant(ulong clientId) => _players.ContainsKey(clientId);

        /// <summary>
        /// Lobby-panel LIVE-card data for a running skeeball round.
        /// Returns false when Idle.  <paramref name="scoreText"/> is a
        /// short standings line ("Alice 120 · Bob 80"); names are the
        /// participants; mode is the SkeeballGameMode byte.
        /// </summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec,
            out List<string> names, out string scoreText)
        {
            mode = (byte)_mode; elapsedSec = 0; names = null; scoreText = null;
            if (_state == GlobalState.Idle) return false;
            elapsedSec = _startTimeAbs > 0f ? Mathf.Max(0, Mathf.FloorToInt(Time.time - _startTimeAbs)) : 0;
            names = new List<string>(_players.Count);
            var parts = new List<string>(_players.Count);
            foreach (var e in _players.Values) { names.Add(e.Name); parts.Add(e.Name + " " + e.Score); }
            scoreText = string.Join(" · ", parts);
            return true;
        }

        /// <summary>
        /// Turn-immunity collector.  Multi-player (turn-based): only
        /// the active turn's player is protected.  Solo (no rotation):
        /// everyone is "up", so every participant is protected from
        /// outside interference.  No-op unless the round is running.
        /// </summary>
        public static void CollectProtectedThrowers(System.Collections.Generic.HashSet<ulong> set)
        {
            if (set == null || _state != GlobalState.Running) return;
            if (IsTurnBasedRound && _turnOrder.Count > 0)
                set.Add(_turnOrder[_currentTurnIdx]);
            else
                foreach (var id in _players.Keys) set.Add(id);
        }

        // ── Public API ──────────────────────────────────────────────

        public static void Start(IList<ulong> participantIds,
                                  SkeeballGameMode mode = SkeeballGameMode.Balls9)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != GlobalState.Idle)
            {
                if (participantIds != null)
                    foreach (var id in participantIds)
                        Feedback(id, "A skeeball minigame is already running.");
                return;
            }
            if (participantIds == null || participantIds.Count == 0)
            {
                Debug.LogWarning("[OWP] SkeeballDuel.Start — empty participant list.");
                return;
            }

            _players.Clear();
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            foreach (var id in participantIds)
            {
                if (_players.ContainsKey(id)) continue;
                if (_players.Count >= MaxPlayers) break;
                Player p = pm?.GetPlayerByClientId(id);
                if (p == null)
                {
                    Debug.LogWarning("[OWP] SkeeballDuel.Start — no player for clientId " + id + ".");
                    continue;
                }
                _players[id] = new Entry
                {
                    ClientId = id,
                    Name = p.Username != null ? p.Username.Value.ToString() : "Player",
                    Score = 0,
                };
            }
            if (_players.Count == 0)
            {
                Debug.LogWarning("[OWP] SkeeballDuel.Start aborted — no resolvable players.");
                return;
            }

            _mode = mode;
            ShotsPerPlayer = ShotsForMode(mode);

            // Teleport everyone to the skeeball lane.  ActivityTeleporter
            // spawns a fresh per-player puck via SpawnInFront as part of
            // the teleport.  Spawning is intentionally NOT blocked during
            // the round — if a player's puck rolls off the lane they
            // need a way to fetch a fresh one (/owp_spawn).  Scoring is
            // capped at once per turn (per shot) in OnPuckHit, so chaining
            // multiple pucks can't stack extra points onto one throw.
            TeleportParticipants();

            // Anti-cheese is two layers that share the ShotDetector signal:
            //   1. Valid-attempt gate (OnPuckHit / TickShotDetection) —
            //      a zone hit only counts when the puck was thrown out of
            //      the queue area with speed.
            //   2. PuckPlayerCollisionLock — once that shot is validated,
            //      the puck goes body-untouchable so a bystander can't bump
            //      a rolling puck into a higher-scoring zone.  The lock's
            //      Tick waits for ShotValid before engaging, so a puck the
            //      player is still lining up (in the queue) stays normally
            //      collidable.
            // Marking here just registers the pucks with the lock;
            // collisions aren't disabled until a real shot fires.
            PuckPlayerCollisionLock.MarkParticipantsForActivity(
                MyPuckMod.Lobby.LobbyKind.SkeeballDuel, _players.Keys);

            _state               = GlobalState.Running;
            _startTimeAbs        = Time.time;
            _drainUntilAbs       = 0f;
            // Schedule first throttled broadcast just past now so the
            // direct BroadcastHud below doesn't double-fire next tick.
            _nextHudBroadcastAbs = Time.time + HudBroadcastInterval;

            // Turn rotation — spun up for every multi-player round
            // (all modes are PvP now; Co-op was removed).  Solo
            // leaves the list empty; IsTurnBasedRound gates every
            // code path that reads turn state, so empty list is safe.
            // First turn assigned to the first participant in
            // insertion order (deterministic across hosts).
            _turnOrder.Clear();
            _currentTurnIdx = 0;
            _turnEndAbs     = 0f;
            if (_players.Count > 1)
            {
                foreach (var id in _players.Keys) _turnOrder.Add(id);
                _turnEndAbs = Time.time + TurnSeconds;
            }

            // Tell every client a skeeball duel is now live — drives
            // the "RUNNING — CANCEL" row in the lobby UI.
            try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.SkeeballDuel, true); } catch { }

            string opener;
            if (_players.Count == 1)
            {
                opener = "Skeeball practice. " + ShotsPerPlayer
                       + " shots. Aim for the green zone!";
            }
            else
            {
                string firstName = _players[_turnOrder[0]].Name;
                opener = "Skeeball PvP. " + ShotsPerPlayer + " shots each, "
                       + Mathf.RoundToInt(TurnSeconds) + "s per turn. "
                       + firstName + " throws first.";
            }
            Announce(opener);
            BroadcastHud(Time.time);

            // Brief "press X to respawn your puck" tip on each participant's
            // HUD as the round starts.  /owp_spawn stays unblocked in
            // skeeball so a player whose puck rolls off the lane can fetch
            // a fresh one — exactly what this reminds them of.
            foreach (var id in _players.Keys)
                OpenWorldNetworkSync.Server_AnnounceRespawnTip(
                    id, (byte)MyPuckMod.Lobby.LobbyKind.SkeeballDuel);
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle)
            {
                Feedback(callerId, "No skeeball minigame running.");
                return;
            }
            bool isParticipant = _players.ContainsKey(callerId);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isParticipant && !isAdmin)
            {
                Feedback(callerId, "Only a participant or admin can cancel.");
                return;
            }

            Announce("Skeeball minigame cancelled.");
            if (!isParticipant) Feedback(callerId, "Skeeball minigame cancelled.");
            FinalizeDuel();
        }

        /// <summary>
        /// Force-cancel from server-side teardown paths (open-world
        /// despawn, scene reload).  Skips the participant/admin check.
        /// </summary>
        public static void ForceCancel()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            Announce("Skeeball minigame cancelled (world teardown).");
            FinalizeDuel();
        }

        // <paramref name="voluntary"/> = the player pressed LEAVE on the
        // play-area prompt (forfeit) rather than hard-disconnecting; only
        // the announce wording differs.
        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            if (!_players.TryGetValue(clientId, out var leaving)) return;
            string leavingName = leaving.Name;
            // Clear the leaver's HUD BEFORE pulling them from _players.
            // FinalizeDuel and the throttled HUD push both iterate
            // _players, so once removed the leaver would never receive the
            // teardown — a player who switched to spectator (or soft-
            // disconnected) mid-round, most visibly during the FINAL
            // results linger, would keep the skeeball score / FINAL banner
            // stuck on screen forever.  Mirrors DartsDuel.OnClientDisconnect.
            try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
            _players.Remove(clientId);
            if (_players.Count == 0)
            {
                FinalizeDuel();
                return;
            }

            // PvP turn fix-up: pull the leaver from _turnOrder and
            // adjust _currentTurnIdx so it keeps pointing at the same
            // player (or rolls forward if the leaver WAS the current
            // thrower).  Without this, the rotation would either skip
            // a player (leaver was before current) or get stuck on a
            // non-existent slot (leaver was current).  Mirrors the
            // pattern DartsDuel.OnClientDisconnect uses.
            bool wasTurnBased = _turnOrder.Count > 0;
            int leavingIdx = _turnOrder.IndexOf(clientId);
            if (leavingIdx >= 0)
            {
                bool wasCurrent = (leavingIdx == _currentTurnIdx);
                _turnOrder.RemoveAt(leavingIdx);
                if (_turnOrder.Count == 0)
                {
                    _currentTurnIdx = 0;
                    _turnEndAbs     = 0f;
                }
                else
                {
                    if (leavingIdx < _currentTurnIdx) _currentTurnIdx--;
                    if (_currentTurnIdx >= _turnOrder.Count) _currentTurnIdx = 0;
                    if (wasCurrent)
                    {
                        // Fresh clock for the new active player so they
                        // get a full 10s, not whatever was left on the
                        // departed player's countdown.
                        _turnEndAbs = Time.time + TurnSeconds;
                    }
                }
            }

            // Tell the remaining participants who dropped — silent
            // drops left them wondering whether their HUD opponent
            // had crashed or just lost track of the round.
            Announce(leavingName + (voluntary ? " left the game." : " disconnected."));

            // PvP-to-solo collapse: if we WERE turn-based and now have
            // <2 players, the rotation is silently moot — IsTurnBasedRound
            // flips false, HUD switches to the solo display, and the
            // remaining player would otherwise just see their "YOUR TURN"
            // indicator disappear with no context for why.  Surface it.
            if (wasTurnBased && _players.Count < 2)
                Announce("Last opponent left — continuing solo.");

            // Force-push so the HUD reflects the new turn / score
            // layout on the next tick.
            _nextHudBroadcastAbs = 0f;
        }

        /// <summary>
        /// Called by <see cref="SkeeballZone.OnTriggerEnter"/> when a puck
        /// enters one of the scoring volumes.  Awards the points to the
        /// puck's owner if they're a participant in the active duel.
        /// <paramref name="zoneCenter"/> / <paramref name="zoneDiameter"/>
        /// describe the disc that was hit, so a credited score can light it
        /// up with a glow halo (see <see cref="SkeeballZone.EmitZoneGlow"/>).
        /// </summary>
        public static void OnPuckHit(Puck puck, int points, Vector3 zoneCenter, float zoneDiameter)
        {
            if (!NetworkRoles.IsServer) return;
            if (puck == null || points <= 0) return;

            // Loud per-hit log so the user can see exactly which step
            // is rejecting the score when zones fire but no points
            // appear.  Cheap (one log per zone entry) and easy to grep.
            if (_state != GlobalState.Running)
            {
                Debug.Log("[OWP] SkeeballDuel hit ignored — state=" + _state
                          + " (duel not running)");
                return;
            }
            if (!PerPlayerConfigManager.TryGetPuckOwner(puck, out var ownerId))
            {
                Debug.Log("[OWP] SkeeballDuel hit ignored — puck '" + puck.name
                          + "' has no registered owner (face-off or non-mod puck?).  "
                          + "Use /owp_spawn or skate near the lane to get a per-player puck.");
                return;
            }
            if (!_players.TryGetValue(ownerId, out var entry))
            {
                Debug.Log("[OWP] SkeeballDuel hit ignored — puck owner " + ownerId
                          + " isn't a participant in this duel.");
                return;
            }

            // Cross-cutting "last-touch in queue" gate.  Reject scoring
            // shots whose owner's last touch happened outside the
            // skeeball queue volume — closes the chase-and-tap exploit
            // where a player nudges a slow puck into a high-value zone
            // after release.  Retry semantics: silently void this score,
            // don't lock the turn's score, HUD-flash the offender.
            if (!LastTouchGate.Passes(puck, ownerId, MyPuckMod.Lobby.LobbyKind.SkeeballDuel))
            {
                entry.RetryFlashUntilAbs = Time.time + ScoreFlashSec;
                _nextHudBroadcastAbs = 0f;
                Debug.Log("[OWP] SkeeballDuel hit voided by LastTouchGate — owner " + ownerId
                          + " last touched the puck outside the queue.");
                return;
            }

            // Valid-attempt gate.  The puck must have been thrown out of
            // the queue area with speed (ShotDetector latched ShotValid)
            // — the anti-cheese that replaces the puck-player collision
            // lock: a puck nudged or carried into a zone without a real
            // throw doesn't score.  It also subsumes the old PvP "only
            // the active player scores" check — TickShotDetection only
            // latches ShotValid for the active thrower's shot, so an
            // off-turn puck arrives here unvalidated and is rejected,
            // even though by now the turn has rolled to the shooter.
            if (!ShotDetector.IsValidAttempt(puck))
            {
                Debug.Log("[OWP] SkeeballDuel hit ignored — puck for owner " + ownerId
                          + " has no valid thrown attempt (never left the queue with speed).");
                return;
            }

            // Score AT MOST ONCE PER TURN (per shot).  A player's Shots
            // counter ticks up on every throw (see TickShotDetection), so
            // "already scored this shot" is simply ScoredOnShot == Shots.
            // EXCEPTION — the UPGRADE case: when the new hit is HIGHER than
            // the score already credited this shot, the puck rolled from a
            // lower zone onto a higher one within the SAME throw (the big
            // 1000 base disc trigger overlaps the smaller 5000/10000 discs,
            // so a real 5000 hit usually fires ~100 ms AFTER an incidental
            // 1000 entry).  Refund the lower and credit the higher — that's
            // still one score for the turn, just corrected upward.  Anything
            // equal-or-lower while already scored is ignored, which also
            // absorbs Unity's OnTriggerEnter re-fires on a settled puck.
            float now = Time.time;
            bool alreadyScoredThisShot = entry.ScoredOnShot == entry.Shots;
            if (alreadyScoredThisShot)
            {
                int prevScore = entry.LastScoreEarned;
                if (points <= prevScore) return;
                int delta = points - prevScore;
                entry.Score             += delta;
                entry.LastScoreEarned    = points;
                entry.ScoreFlashUntilAbs = now + ScoreFlashSec;
                Debug.Log("[OWP] SkeeballDuel upgrade — replaced earlier "
                          + prevScore + " with " + points + " for " + entry.Name
                          + " (now " + entry.Score + ")");
                EmitScorePop(puck, points);
                SkeeballZone.EmitZoneGlow(zoneCenter, zoneDiameter, points);
                _shotMiss.Remove(ownerId);   // scored — cancel the MISS watch
                _nextHudBroadcastAbs = 0f;
                return;
            }

            entry.ScoredOnShot       = entry.Shots;   // lock scoring for this turn
            entry.Score             += points;
            entry.LastScoreEarned    = points;
            entry.ScoreFlashUntilAbs = now + ScoreFlashSec;
            Debug.Log("[OWP] SkeeballDuel +" + points + " to " + entry.Name
                      + " (now " + entry.Score + ")");
            EmitScorePop(puck, points);
            SkeeballZone.EmitZoneGlow(zoneCenter, zoneDiameter, points);
            _shotMiss.Remove(ownerId);   // scored — cancel the MISS watch
            // Force an immediate HUD push so the scorer sees the flash on
            // the same frame the puck enters the zone instead of waiting
            // up to HudBroadcastInterval (~250 ms) for the next throttle.
            _nextHudBroadcastAbs = 0f;

            // PvP turn rotation is driven by TickShotDetection (the turn
            // ends the moment the active player THROWS), not by scoring —
            // so there's no AdvanceTurn here.  By the time a puck reaches
            // a zone the turn has usually already rolled to the shooter,
            // and the puck still scores for its owner via the ShotValid
            // gate above.
        }

        // ── Update loop ─────────────────────────────────────────────

        /// <summary>
        /// Called from PuckAttackBehaviour.Update on the server every
        /// frame.  Drives the round-end timer, the results-linger
        /// transition, and HUD broadcasts.
        /// </summary>
        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            float now = Time.time;

            if (_state == GlobalState.Running)
            {
                // Out-of-area auto-cancel.  If every participant has
                // drifted past OutOfAreaDistance from the queue
                // centroid, start the grace timer; reset it the moment
                // anyone returns.  Forces an immediate HUD push on
                // both edges so the RETURN! warning appears / clears
                // without the ~250ms throttle.
                if (AllParticipantsOutOfArea())
                {
                    if (_outOfAreaCancelAtAbs <= 0f)
                    {
                        _outOfAreaCancelAtAbs = now + OutOfAreaGracePeriod;
                        _nextHudBroadcastAbs  = 0f;
                    }
                    else if (now >= _outOfAreaCancelAtAbs)
                    {
                        Announce("Skeeball minigame cancelled. Everyone left the queue area.");
                        FinalizeDuel();
                        return;
                    }
                }
                else if (_outOfAreaCancelAtAbs > 0f)
                {
                    _outOfAreaCancelAtAbs = 0f;
                    _nextHudBroadcastAbs  = 0f;
                }

                // Detect valid shots (puck thrown out of the queue with
                // speed).  This both latches ShotValid for scoring and,
                // in PvP, ends the active player's turn the moment they
                // take their shot.
                TickShotDetection();

                // Fire "MISS" over any shot that's gone MissPopDelaySec
                // without scoring.
                TickMissPops(now);

                // PvP shot-clock expiry — the active player didn't throw
                // in time, so that shot is FORFEITED (counts toward their
                // total) and the turn rolls over.  Forfeiting on timeout
                // is what guarantees the round always reaches the
                // all-players-done end state instead of stalling on an
                // afk thrower.
                if (IsTurnBasedRound && now >= _turnEndAbs)
                    ForfeitActiveTurnShot(now);

                // End condition: every player has used all their shots.
                // Arm a short drain window first so a still-rolling final
                // puck can reach a zone and score before we tally.
                if (AllPlayersOutOfShots())
                {
                    if (_drainUntilAbs <= 0f)
                    {
                        _drainUntilAbs = now + ShotDrainGraceSec;
                        _nextHudBroadcastAbs = 0f;
                    }
                    else if (now >= _drainUntilAbs)
                    {
                        EndRound();
                        return;
                    }
                }

                BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.Ending)
            {
                if (now >= _resultsEndAbs) { FinalizeDuel(); return; }
                BroadcastHudThrottled(now);
            }
        }

        // ── Internals ───────────────────────────────────────────────

        // Roll the PvP rotation forward to the next player who still has
        // shots left.  Resets the shot clock and forces an immediate HUD
        // push so the new turn indicator lands the same tick.  If nobody
        // has shots remaining the index is left as-is — the
        // AllPlayersOutOfShots drain in Update_Server takes over and ends
        // the round.  No-op for empty / single-entry orders (defended
        // against because OnClientDisconnect can drain the list).
        private static void AdvanceTurn(float now)
        {
            if (_turnOrder.Count <= 0) return;
            for (int i = 0; i < _turnOrder.Count; i++)
            {
                _currentTurnIdx = (_currentTurnIdx + 1) % _turnOrder.Count;
                if (_players.TryGetValue(_turnOrder[_currentTurnIdx], out var e)
                    && e.Shots < ShotsPerPlayer)
                {
                    _turnEndAbs          = now + TurnSeconds;
                    _nextHudBroadcastAbs = 0f;
                    return;
                }
            }
            // Everyone's out of shots — let the round-end drain handle it.
            _nextHudBroadcastAbs = 0f;
        }

        // PvP shot-clock timeout: the active player didn't throw, so burn
        // one of their shots (forfeit) and advance.  Keeps the round
        // progressing toward the all-done end state even if a player
        // stands idle on their turn.
        private static void ForfeitActiveTurnShot(float now)
        {
            if (_turnOrder.Count > 0
                && _players.TryGetValue(_turnOrder[_currentTurnIdx], out var e)
                && e.Shots < ShotsPerPlayer)
            {
                e.Shots++;
                Debug.Log("[OWP] SkeeballDuel — " + e.Name + " ran out the shot clock; shot "
                          + e.Shots + "/" + ShotsPerPlayer + " forfeited.");
                AdvanceTurn(now);
                return;
            }
            // Active slot has no shots left to burn — everyone's done and
            // the end-of-round drain is running.  Push the clock out so
            // this timeout doesn't re-fire every frame during the drain.
            _turnEndAbs = now + TurnSeconds;
        }

        // True once every participant has used all ShotsPerPlayer shots.
        private static bool AllPlayersOutOfShots()
        {
            if (_players.Count == 0) return false;
            foreach (var e in _players.Values)
                if (e.Shots < ShotsPerPlayer) return false;
            return true;
        }

        /// <summary>
        /// Handle a participant's /owp_spawn during a skeeball round.
        /// Mirrors the darts spawn handler's out-of-queue behaviour: if
        /// the player has wandered outside the queue area, drop the puck
        /// back at the lane stand (inside the queue) so their next throw
        /// is a normal valid attempt instead of a wasted out-of-bounds
        /// puck.  Inside the queue, spawn in front as usual.  No
        /// teleport-back MISS bookkeeping is needed here — a skeeball shot
        /// is counted the instant the puck leaves the queue, so a puck
        /// teleported back was already tallied (and yanking it out of
        /// flight simply forfeits its score).
        /// </summary>
        public static bool HandleSpawnRequest(Player player, bool overStick)
        {
            if (!NetworkRoles.IsServer || player == null) return false;
            if (_state != GlobalState.Running || !_players.ContainsKey(player.OwnerClientId))
                return false;

            // Multi-player (turn-based) round: only the active
            // thrower may (re)spawn their puck.  Solo (1-player) has
            // no turn rotation — everyone's always "up", so no gate.
            // Without this, an off-turn opponent could spam
            // /owp_spawn and drop a fresh puck onto the stand while
            // another player is mid-attempt.
            if (IsTurnBasedRound
                && _turnOrder.Count > 0
                && _turnOrder[_currentTurnIdx] != player.OwnerClientId)
            {
                Feedback(player.OwnerClientId, "Not your turn.");
                return false;
            }

            // Spawn a FRESH puck rather than teleporting the old one, so
            // tracking state resets cleanly.  A skeeball shot is counted
            // the instant the puck leaves the queue, so despawning a
            // still-rolling shot here just forfeits its score — the shot
            // already counted toward the player's total.  EnsurePuckFor
            // (inside the spawn calls) re-marks the fresh puck for the
            // collision lock.
            PerPlayerConfigManager.DespawnPuckFor(player.OwnerClientId);

            bool inside = PerPlayerConfigManager.IsSpawnNearStand(
                player, overStick, StandSpawnRadius, AllStands);
            if (inside) return PerPlayerConfigManager.SpawnInFront(player, overStick);

            // Wandered off the lane — drop the puck at the player's
            // NEAREST known stand so the next throw is a normal valid
            // attempt.  Walks AllStands (the legacy Skeeball_Body +
            // every LobbySpots entry) so a lobby-launched thrower at
            // Skeeball3_Body still gets repositioned to their own slot.
            Vector3 stand = NearestStandTo(player);
            PerPlayerConfigManager.TeleportPuck(player,
                stand + Vector3.up * 0.5f, Vector3.zero, Vector3.zero);
            return true;
        }

        // Walk AllStands and return the slot whose XZ distance to the
        // player's body is smallest.  Falls back to the legacy
        // Skeeball_Body when the body is missing.  Y ignored so the
        // elevated "blade" slots aren't filtered out.
        private static Vector3 NearestStandTo(Player player)
        {
            if (player == null || player.PlayerBody == null)
                return ActivityTeleports.Skeeball_Body;
            Vector3 bp = player.PlayerBody.transform.position;
            Vector3 best = AllStands[0];
            float bestSq = float.MaxValue;
            for (int i = 0; i < AllStands.Length; i++)
            {
                Vector3 s = AllStands[i];
                float dx = bp.x - s.x;
                float dz = bp.z - s.z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestSq) { bestSq = d2; best = s; }
            }
            return best;
        }

        private static void TeleportParticipants()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Per-spot facing toward the skeeball goal.  We don't have
            // an authored goal position, so derive a throw-direction
            // target from the original (single-stand) body→blade
            // vector and project it ~20 m forward.  Each lobby spot
            // then SafeYawLooks at that target so all four throwers
            // are aimed roughly at the same goal regardless of which
            // slot they're in.
            Vector3 throwDir = ActivityTeleports.Skeeball_Blade - ActivityTeleports.Skeeball_Body;
            throwDir.y = 0f;
            if (throwDir.sqrMagnitude < 1e-4f) throwDir = Vector3.forward;
            else throwDir.Normalize();
            Vector3 goalTarget = ActivityTeleports.Skeeball_Body + throwDir * 20f;

            var ordered = new List<ulong>(_players.Keys);
            for (int i = 0; i < ordered.Count; i++)
            {
                Player p = pm.GetPlayerByClientId(ordered[i]);
                if (p == null) continue;
                Vector3 spot = LobbySpots[i % LobbySpots.Length];
                Vector3 toGoal = goalTarget - spot;
                toGoal.y = 0f;
                Quaternion look = toGoal.sqrMagnitude > 1e-4f
                    ? Quaternion.LookRotation(toGoal.normalized)
                    : Quaternion.identity;
                TeleportPlayerBody(p, spot, look);
                // Refresh the per-player puck so it spawns in front
                // of the new location — same pattern ActivityTeleporter
                // uses, so a leftover puck at the old spot doesn't
                // confuse the round.
                PerPlayerConfigManager.SpawnInFront(p);
                PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(p), PuckStickGrace.DefaultSeconds);
            }
        }

        // Same reflective Server_Teleport → Rigidbody fallback pattern
        // DartsDuel and CurlingDuel use.  Lifts the body 1 m above the
        // slot so it settles onto the ice instead of clipping.
        private static void TeleportPlayerBody(Player player, Vector3 pos, Quaternion rot)
        {
            if (player == null || player.PlayerBody == null) return;
            Quaternion yOnly = Quaternion.Euler(0f, rot.eulerAngles.y, 0f);
            Vector3 lifted   = pos + Vector3.up * 1f;
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null) { mi.Invoke(player.PlayerBody, new object[] { lifted, yOnly }); return; }
            }
            catch { }
            var rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = lifted;
                rb.rotation = yOnly;
                rb.linearVelocity  = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }

        /// <summary>
        /// Every player has spent their shots (and the drain grace has
        /// elapsed) — announce the leaderboard, enter the results-linger
        /// phase, then FinalizeDuel takes over when the linger expires.
        /// </summary>
        private static void EndRound()
        {
            var sorted = new List<Entry>(_players.Values);
            sorted.Sort((a, b) => b.Score.CompareTo(a.Score));

            if (sorted.Count == 1)
            {
                // Solo session — no leaderboard or "wins!" line, just the
                // final score readout.  Avoids the "X wins with N points!"
                // phrasing that reads as nonsense when X is the only
                // player on the lane.
                Announce("Skeeball complete. Final score " + sorted[0].Score + ".");
            }
            else
            {
                Announce("─── Skeeball Results ───");
                for (int i = 0; i < sorted.Count; i++)
                    Announce((i + 1) + ". " + sorted[i].Name + ": " + sorted[i].Score);

                // Tie / winner announce.  Multi-leader ties get every
                // tied name called out instead of picking one arbitrarily.
                int top = sorted[0].Score;
                var winners = new List<string>();
                foreach (var e in sorted) if (e.Score == top) winners.Add(e.Name);
                if (winners.Count == 1)
                    Announce(winners[0] + " wins with " + top + " points!");
                else
                    Announce("Tie at " + top + ": " + string.Join(", ", winners));
            }

            // Record everyone's individual score to the server-side PB
            // file, partitioned by mode (Balls6 / Balls9 / Balls16) so
            // each ball-count has its own leaderboard slot.
            try
            {
                foreach (var e in sorted)
                    Net.PlayerRecords.UpdateSkeeball(e.ClientId, _mode, e.Score);
            }
            // ERROR (not warning): the PB write is the *only* place the
            // result is persisted on the dedicated server.  A swallowed
            // failure means the player's best score is silently lost — log
            // loudly so it shows up in server-side log scrapes.
            catch (System.Exception ex) { Debug.LogError("[OWP] PlayerRecords.UpdateSkeeball failed — PB not persisted: " + ex); }

            _state               = GlobalState.Ending;
            _resultsEndAbs       = Time.time + ResultsLingerSec;
            _nextHudBroadcastAbs = 0f;       // force the first Ending-state HUD push
        }

        /// <summary>
        /// Hard teardown — clears each participant's HUD, drops the
        /// participant + miss-watch tables, and returns the state machine
        /// to Idle.  Safe to call from any state (Idle is a no-op).
        /// </summary>
        private static void FinalizeDuel()
        {
            if (_state == GlobalState.Idle) return;
            foreach (var entry in _players.Values)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(entry.ClientId, false, null, 0f); }
                catch { }
            }

            // Clear our active-activity bit so the UI's RUNNING row for
            // this kind disappears.  Then notify the lobby manager so
            // any queued same-kind lobby can start its match-ready
            // countdown.
            try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.SkeeballDuel, false); } catch { }
            try { MyPuckMod.Lobby.ActivityLobby.OnActivityEnded(MyPuckMod.Lobby.LobbyKind.SkeeballDuel); } catch { }

            // Drop the activity mark + re-enable body collisions on any
            // skeeball pucks still locked, so a participant's puck is
            // normally collidable again on the open rink after the round.
            PuckPlayerCollisionLock.ClearForKind(MyPuckMod.Lobby.LobbyKind.SkeeballDuel);

            _players.Clear();
            _shotMiss.Clear();
            _turnOrder.Clear();
            _currentTurnIdx       = 0;
            _turnEndAbs           = 0f;
            _mode                 = SkeeballGameMode.Balls9; // default for the next round's chat-cmd path
            _state                = GlobalState.Idle;
            _drainUntilAbs        = 0f;
            _resultsEndAbs        = 0f;
            _outOfAreaCancelAtAbs = 0f;
        }

        // True when every resolvable participant is more than
        // OutOfAreaDistance from the queue centroid on the XZ plane.
        // Players whose Player or PlayerBody can't be resolved this
        // frame are skipped — if everyone resolvable is out, the round
        // still cancels.  Returns false when nobody could be resolved
        // so a transient PlayerManager hiccup doesn't trip the timer.
        private static bool AllParticipantsOutOfArea()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return false;
            int resolvable = 0;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                if (IsPositionInPlayArea(p.PlayerBody.transform.position)) return false;
            }
            return resolvable > 0;
        }

        /// <summary>
        /// True when <paramref name="pos"/> is within
        /// <see cref="OutOfAreaDistance"/> of the queue centroid
        /// (Skeeball_Body) on the XZ plane.  Single source of truth
        /// shared by the all-participants auto-cancel above and the
        /// client-side leave-game prompt, so the popup fires on exactly
        /// the same boundary that drives the cancel countdown.
        /// </summary>
        public static bool IsPositionInPlayArea(Vector3 pos)
        {
            Vector3 center = ActivityTeleports.Skeeball_Body;
            float dx = pos.x - center.x;
            float dz = pos.z - center.z;
            return dx * dx + dz * dz <= OutOfAreaDistance * OutOfAreaDistance;
        }

        /// <summary>
        /// Per-frame: latch <see cref="PuckExtras.ShotValid"/> on any
        /// participant puck just thrown out of the skeeball queue area
        /// with speed (see <see cref="ShotDetector"/>), and drive the
        /// PvP turn rollover.
        ///
        ///   * Solo (free-form, 1 player): every shot is accepted —
        ///     the flag simply gates scoring in <see cref="OnPuckHit"/>.
        ///   * Multi (turn-based): only the ACTIVE player's shot is
        ///     accepted; an off-turn throw is vetoed (ShotValid stays
        ///     false so it can't score) and the turn does NOT advance.
        ///     Taking your shot ends your turn immediately — the puck
        ///     keeps rolling and still scores for you when it reaches a
        ///     zone, because OnPuckHit now gates on ShotValid rather than
        ///     on whose turn it currently is.
        /// </summary>
        private static void TickShotDetection()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            float now = Time.time;
            bool turnBased = IsTurnBasedRound;
            ulong activeId = (turnBased && _turnOrder.Count > 0)
                ? _turnOrder[_currentTurnIdx] : 0;

            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null) continue;
                var puck = PerPlayerConfigManager.TryGetPuck(p);
                if (puck == null) continue;
                if (!ShotDetector.JustLeftQueueWithSpeed(puck, MyPuckMod.Lobby.LobbyKind.SkeeballDuel))
                    continue;

                // Shot cap — a player who's used all their shots can't
                // take more.  Multi-player is already protected by
                // AdvanceTurn skipping finished players, but solo has
                // no turn rotation, so without this guard a finished
                // player could keep throwing (and scoring) during the
                // end-of-round drain window and push Shots past the cap.
                if (entry.Shots >= ShotsPerPlayer) continue;

                // PvP off-turn veto — only the active player's throw is a
                // shot; everyone else's puck stays unvalidated so it
                // can't score out of turn.
                if (turnBased && entry.ClientId != activeId)
                {
                    Debug.Log("[OWP] SkeeballDuel — ignoring off-turn throw by " + entry.Name + ".");
                    continue;
                }

                ShotDetector.Accept(puck);
                entry.Shots++;
                Debug.Log("[OWP] SkeeballDuel — shot " + entry.Shots + " registered for "
                          + entry.Name + (turnBased ? " (turn ends)." : "."));

                // Arm the miss watch for this shot — fires "MISS" over the
                // puck if it hasn't scored within MissPopDelaySec.  A new
                // shot by the same player overwrites the prior watch.
                _shotMiss[entry.ClientId] = new ShotMiss
                {
                    PuckId   = (ushort)puck.NetworkObjectId,
                    Pos      = puck.transform.position,
                    Deadline = now + MissPopDelaySec,
                };

                // Turn ends on the taken shot in PvP.  Advance and stop
                // for this frame so the freshly-active player isn't also
                // processed against the now-stale activeId snapshot.
                if (turnBased)
                {
                    AdvanceTurn(now);
                    return;
                }
            }
        }

        // ── HUD broadcast ───────────────────────────────────────────

        private static void BroadcastHudThrottled(float now)
        {
            if (now < _nextHudBroadcastAbs) return;
            _nextHudBroadcastAbs = now + HudBroadcastInterval;
            BroadcastHud(now);
        }

        private static void BroadcastHud(float now)
        {
            Entry leader = ResolveLeader();
            bool multi = _players.Count > 1;
            bool ending = _state == GlobalState.Ending;
            // Match the darts + curling ending label so all three games'
            // results banner reads identically: "FINAL · Xs".
            int endingSecs = ending ? Mathf.CeilToInt(Mathf.Max(0f, _resultsEndAbs - now)) : 0;
            int turnSecs   = (!ending && IsTurnBasedRound)
                ? Mathf.CeilToInt(Mathf.Max(0f, _turnEndAbs - now)) : 0;

            foreach (var entry in _players.Values)
            {
                string phase = BuildPhase(entry, leader, multi);
                // Right-hand slot now shows SHOTS remaining for this
                // viewer (the round is shot-limited, not timed).  PvP also
                // surfaces the active player's per-turn clock seconds.
                string timeText;
                if (ending)
                {
                    timeText = "FINAL · " + endingSecs + "s";
                }
                else
                {
                    int shotsLeft = Mathf.Max(0, ShotsPerPlayer - entry.Shots);
                    timeText = IsTurnBasedRound
                        ? shotsLeft + " left · " + turnSecs + "s"
                        : shotsLeft + " shots left";
                }
                // 0xFF "none" during the results linger so the leave-game
                // prompt doesn't pop over the FINAL banner — the round
                // auto-finalises on its own.
                byte hudKind = ending ? (byte)0xFF : (byte)MyPuckMod.Lobby.LobbyKind.SkeeballDuel;
                try { OpenWorldNetworkSync.SendScoreActivityToClient(entry.ClientId, phase, timeText, hudKind); }
                catch { }
            }
        }

        private static Entry ResolveLeader()
        {
            Entry best = null;
            foreach (var e in _players.Values)
            {
                if (best == null || e.Score > best.Score) best = e;
            }
            return best;
        }

        private static int CountAtScore(int target)
        {
            int n = 0;
            foreach (var e in _players.Values) if (e.Score == target) n++;
            return n;
        }

        // Phase string per entry.  Multi-player HUDs list EVERY
        // participant's score so each player can see the whole field
        // (not just the leader they're chasing).
        //
        //   score-flash (2s after a hit)  → "<green>YOU +1000 → 1500</green> · Alice 5000 · Bob 800"
        //                                   (priority over everything below; viewer's own slot only)
        //   solo + running              → "Score · 1500"
        //   solo + ending               → "<green>FINAL · 1500</green>"
        //   multi PvP + running         → "<green>YOUR TURN 1500</green> · Alice 5000* · Bob 800" (* leader)
        //                                  off-turn viewers: "<yellow>Alice's turn · YOU 1500</yellow> · ..."
        //   multi PvP + ending, win/tie/loss as before.
        private static string BuildPhase(Entry self, Entry leader, bool multi)
        {
            // Out-of-area warning takes priority over normal phase text
            // — the round is about to forfeit, players need to see it
            // even mid score-flash.  Only fires while Running; the
            // ending-state branch keeps the FINAL / WIN / TIED display.
            if (_outOfAreaCancelAtAbs > 0f && _state == GlobalState.Running)
            {
                int secs = Mathf.CeilToInt(_outOfAreaCancelAtAbs - Time.time);
                if (secs < 0) secs = 0;
                return "<color=#FF5252>RETURN TO AREA · " + secs + "s</color>";
            }

            // Cross-cutting last-touch-in-queue gate flash.  Sits between
            // out-of-area (kept top — round is forfeiting) and the
            // normal score banners so a voided hit is visible mid-play
            // but doesn't drown the more urgent forfeit warning.
            if (Time.time < self.RetryFlashUntilAbs)
                return "<color=#FF8800>RETRY — last touch outside queue</color>";

            int score = self.Score;
            bool ending = _state == GlobalState.Ending;
            float now = Time.time;

            // Solo branch — no other players to list.
            if (!multi)
            {
                if (now < self.ScoreFlashUntilAbs && self.LastScoreEarned > 0)
                    return "<color=#33FF66>+" + self.LastScoreEarned + " → " + score + "</color>";
                return ending
                    ? "<color=#33FF66>FINAL · " + score + "</color>"
                    : "Score · " + score;
            }

            // ── Ending state (multi PvP) ─────────────────────────────
            if (ending)
            {
                int topScore = leader != null ? leader.Score : 0;
                bool tiedAtTop = CountAtScore(topScore) > 1;
                bool isLeaderEnd = leader != null && leader == self;
                string lead;
                if (isLeaderEnd && !tiedAtTop)
                    lead = "<color=#33FF66>WIN! " + score + "</color>";
                else if (isLeaderEnd && tiedAtTop)
                    lead = "<color=#FFD43B>TIED · " + score + "</color>";
                else
                    // Red (not grey) for the loss line — matches
                    // the darts + curling ending palette so the
                    // losing side is unmistakable across every game.
                    lead = "<color=#FF5252>LOST · " + leader.Name + " won " + leader.Score + "</color>";
                string others = JoinOthersScores(self);
                return string.IsNullOrEmpty(others) ? lead : lead + " · " + others;
            }

            // ── Running (multi PvP — turn-based) ─────────────────────
            // Viewer's own slot — green, with optional score-flash banner.
            // YOUR TURN / opponent's turn label folded into the same
            // segment so the active state is always the first thing
            // the viewer reads.
            bool yourTurn = IsTurnBasedRound
                          && _turnOrder.Count > 0
                          && _turnOrder[_currentTurnIdx] == self.ClientId;
            string activeName = (IsTurnBasedRound && _turnOrder.Count > 0)
                ? (_players.TryGetValue(_turnOrder[_currentTurnIdx], out var act) ? act.Name : "?")
                : null;

            // The score-flash and the turn-indicator are independent
            // signals.  When the active player scores, AdvanceTurn fires
            // synchronously — they're already off-turn before their 2s
            // flash clears.  Keeping the "Alice's turn" prefix in the
            // off-turn flash branch means the just-scored player sees
            // both "+1000 → 1000" AND who's up next, instead of two
            // disorienting seconds of just a points blob.
            bool flashing = now < self.ScoreFlashUntilAbs && self.LastScoreEarned > 0;
            string scoreText = flashing
                ? ("+" + self.LastScoreEarned + " → " + score)
                : score.ToString();
            string youSegment;
            if (yourTurn)
            {
                youSegment = flashing
                    ? "<color=#33FF66>YOUR TURN " + scoreText + "</color>"
                    : "<color=#33FF66>YOUR TURN · " + score + "</color>";
            }
            else if (activeName != null)
            {
                youSegment = "<color=#FFD43B>" + activeName + "'s turn</color>"
                           + " · <color=#33FF66>YOU " + scoreText + "</color>";
            }
            else
            {
                youSegment = "<color=#33FF66>YOU " + scoreText + "</color>";
            }

            string othersList = JoinOthersScores(self);
            return string.IsNullOrEmpty(othersList) ? youSegment : youSegment + " · " + othersList;
        }

        // Comma-join every OTHER player's "Name N", with the current
        // leader yellow-highlighted to mark the score to beat.  Viewer
        // themselves are excluded — they're covered by the "YOU N"
        // segment in BuildPhase.
        private static string JoinOthersScores(Entry viewer)
        {
            if (_players.Count <= 1) return "";
            Entry leader = ResolveLeader();
            var parts = new List<string>(_players.Count - 1);
            foreach (var e in _players.Values)
            {
                if (e == viewer) continue;
                string seg = e.Name + " " + e.Score;
                if (leader != null && e == leader)
                    seg = "<color=#FFD43B>" + seg + "</color>";
                parts.Add(seg);
            }
            return string.Join(" · ", parts);
        }

        // ── Chat helpers ────────────────────────────────────────────

        private static void Feedback(ulong clientId, string msg)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            try { inst.SendOwpFeedbackPublic(msg, clientId); } catch { }
        }

        private static void Announce(string msg)
        {
            foreach (var entry in _players.Values) Feedback(entry.ClientId, msg);
        }

        // ── Floating score pops ─────────────────────────────────────────

        /// <summary>Zone-tinted colour for a floating "+N" skeeball pop —
        /// pink 1000, cyan 5000, green 10000.  Public so the open-world
        /// (no-duel) path in <see cref="SkeeballZone"/> shares the palette.</summary>
        public static Color PopColor(int points)
        {
            if (points >= 10000) return new Color(0.40f, 1.00f, 0.55f);   // green
            if (points >= 5000)  return new Color(0.45f, 0.80f, 1.00f);   // blue/cyan
            return new Color(1.00f, 0.55f, 0.85f);                        // pink
        }

        // Fire a floating "MISS" over any shot whose miss-watch deadline has
        // passed without a score.  Anchored to the puck by id so it appears
        // wherever the puck ended up.
        private static void TickMissPops(float now)
        {
            if (_shotMiss.Count == 0) return;
            List<ulong> fire = null;
            foreach (var kv in _shotMiss)
                if (now >= kv.Value.Deadline)
                    (fire ?? (fire = new List<ulong>())).Add(kv.Key);
            if (fire == null) return;
            foreach (var id in fire)
            {
                ShotMiss w = _shotMiss[id];
                _shotMiss.Remove(id);
                try
                {
                    OpenWorldNetworkSync.PopOverPuck(w.PuckId, w.Pos, "MISS",
                        new Color(0.80f, 0.80f, 0.82f));
                }
                catch (System.Exception ex)
                { Debug.LogWarning("[OWP] SkeeballDuel miss-pop failed: " + ex.Message); }
            }
        }

        // Float a "+N" over the scoring puck (in-duel path).
        private static void EmitScorePop(Puck puck, int points)
        {
            if (puck == null || points <= 0) return;
            try
            {
                OpenWorldNetworkSync.PopOverPuck((ushort)puck.NetworkObjectId,
                    puck.transform.position, "+" + points, PopColor(points));
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] SkeeballDuel score-pop failed: " + ex.Message); }
        }
    }
}
