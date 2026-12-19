using System;
using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// 1-to-4-player dartboard duel.  Server-authoritative; one duel
    /// per server at a time (static singleton state).
    ///
    /// Three entry paths:
    ///   - <see cref="Challenge"/> + <see cref="Accept"/> — 1v1 from
    ///     the /darts chat command.  Requires Blue + Red teams.
    ///   - <see cref="StartSoloPractice"/> — single player from lobby.
    ///   - <see cref="LaunchMulti"/> — 1 to 4 players from lobby.  No
    ///     team check.
    ///
    /// Once Active, gameplay depends on the mode:
    ///   - 501 modes (Bust / No Bust): start at 501, SUBTRACT each
    ///     dart, round-robin turns; FIRST player to check out (0
    ///     remaining) WINS.  Bust reverts the turn on overshoot.
    ///   - High Score: start at 0, ADD each dart, ONE round of a
    ///     host-picked number of darts each (default 3); HIGHEST total
    ///     when everyone has thrown WINS.
    /// </summary>
    /// <summary>
    /// Game-mode rule sets — picked at launch via the lobby's mode
    /// modal (High Score / Bust / No Bust).  Affects scoring + win
    /// detection inside <see cref="DartsDuel.OnScoringHit"/>.
    /// </summary>
    public enum DartsGameMode
    {
        /// 1-round high score: each player throws ONE turn of 3 darts,
        /// accumulating points from 0.  Highest total once everyone has
        /// thrown wins.  No bust, no checkout — just rack up points.
        HighScore = 0,
        /// 501 with bust on overshoot.  Any dart that brings you to
        /// EXACTLY 0 finishes you (no double required).  Bust ONLY
        /// when you go below 0 — single 1 finishes from 1, no
        /// "landed on 1" rule.
        Bust = 1,
        /// 501 with no bust.  Any dart that brings remaining to 0
        /// OR BELOW finishes — overshoot is a win, not a discard.
        /// Most forgiving variant; you can swing for the fences.
        NoBust = 2,
    }

    public static class DartsDuel
    {
        private enum State { Idle, PendingChallenge, Active, Ending }

        public const int   StartingScore        = 501;
        // Default darts-per-turn — the 501 modes (Bust / No Bust) always use
        // this.  High Score's per-player dart count is host-configurable at
        // launch (see _throwsPerTurn / StartGameInternal); this stays the
        // fallback for the chat /darts challenge path and as the default
        // count when the host doesn't specify one.
        public const int   ThrowsPerTurn        = 3;
        // Bounds for the host-picked High Score dart count, so a stray
        // command argument can't ask for 0 darts (instant finish) or an
        // absurdly long round.
        public const int   MinHighScoreDarts    = 1;
        public const int   MaxHighScoreDarts    = 12;
        public const float ResultsLingerSec     = 5f;
        private const float HudBroadcastInterval = 0.25f;
        private const float ScoreFlashSec       = 2f;
        // Auto-cancel: if EVERY participant strays beyond this XZ
        // distance from the throw-area centroid for OutOfAreaGracePeriod
        // consecutive seconds, force-cancel the duel.  Generous radius
        // so a player stepping a little behind the line doesn't
        // trigger; only genuinely walking off does.  Reset the moment
        // anyone returns — partial drift doesn't penalise the rest.
        public const float OutOfAreaDistance    = 20f;
        public const float OutOfAreaGracePeriod = 15f;

        private static State _state = State.Idle;
        // Rule set for the CURRENT duel.  Set on Accept / StartSolo /
        // LaunchMulti from the picker modal; defaults to Bust when the
        // chat /darts command path is used (no UI).
        private static DartsGameMode _mode = DartsGameMode.Bust;

        // ── Pending-challenge state (1v1 chat-command path only) ───────
        private static ulong  _pendingChallengerId;
        private static string _pendingChallengerName;
        private static ulong  _pendingOpponentId;
        private static string _pendingOpponentName;

        // ── Active/Ending state ────────────────────────────────────────
        private class Entry
        {
            public ulong  ClientId;
            public string Name;
            public int    Remaining;
            // Total darts thrown by this player so far in the duel, across
            // all turns (busted darts still count — they were committed).
            // Incremented in OnScoringHit; passed to PlayerRecords on a
            // winning checkout so the persistent "fewest darts to win" PB
            // reflects the real dart count, not just hits.
            public int    DartsThrown;
            // Cross-cutting last-touch-in-queue gate flash — when in
            // the future, the HUD overrides this viewer's phase line
            // with an orange RETRY banner instead of normal text.
            public float  RetryFlashUntilAbs;
        }
        private static readonly List<Entry> _players = new List<Entry>();
        private static int _currentPlayerIdx;        // index into _players
        private static int _throwsRemainingThisTurn;
        private static int _startOfTurnRemaining;    // for bust revert
        // Darts per turn for the CURRENT duel.  Set in StartGameInternal:
        // the 501 modes always use ThrowsPerTurn (3); High Score uses the
        // host-picked count (clamped to Min/MaxHighScoreDarts).  All the
        // turn bookkeeping + HUD "dart X/Y" readouts key off this rather
        // than the const so a longer High Score round is reflected
        // everywhere.  Reset to ThrowsPerTurn in Reset().
        private static int _throwsPerTurn = ThrowsPerTurn;
        // Index of the player who WON, set in EndDuel and read by the
        // HUD during the results linger so every viewer gets a correct
        // WIN/LOST line.
        private static int _winnerIdx;
        // Darts MMR only moves on a full 4-player 501 Bust game.
        private static bool _bustMmrEligible;

        // Per-hit HUD flash bookkeeping.
        private static ulong _lastScorerId;
        private static int   _lastScoreEarned;
        private static bool  _lastScoreWasDouble;
        private static float _scoreFlashUntilAbs;
        private static ulong _bustPlayerId;
        private static float _bustFlashUntilAbs;

        // Driven by Update_Server — throttled HUD broadcast + the
        // results-linger timer.
        private static float _nextHudBroadcastAbs;
        private static float _resultsEndAbs;
        // Wall-clock at which the duel went Active — drives the lobby
        // panel's LIVE-card "elapsed" readout (see TryGetRunningSnapshot).
        private static float _startTimeAbs;
        // Wall-clock at which the duel auto-cancels because every
        // participant has been out-of-area continuously.  0 means at
        // least one participant is still in-range (or we're not in
        // Active state) — checking >0 is the "warning visible" flag
        // the HUD reads.  Reset in Reset() so a fresh duel starts
        // clean.
        private static float _outOfAreaCancelAtAbs;

        // Throw spots used by the 1v1-with-teams CHAT path (Blue → A,
        // Red → B).  Lobby-launched solo / multi-player paths use the
        // LobbySpots array below instead so up to 4 participants land
        // at distinct positions (no stacking).
        public static readonly Vector3 ThrowSpotA = new Vector3(-86.857f, 0.338f, -71.113f);
        public static readonly Vector3 ThrowSpotB = new Vector3(-89.572f, 1.342f, -71.043f);

        // Lobby-launched spread: one slot per join index (idx 0 → [0],
        // idx 1 → [1], …).  Four "body" coords first (ice-level
        // stands) then four "blade" coords (slightly elevated
        // positions) — all eight are body-teleport destinations.  With
        // MaxPlayers=4 only the first four are used in practice; the
        // last four are kept available in case the cap is raised
        // later.  Names mirror the ActivityTeleports source labels.
        public static readonly Vector3[] LobbySpots = new[]
        {
            ActivityTeleports.Darts1_Body,
            ActivityTeleports.Darts2_Body,
            ActivityTeleports.Darts3_Body,
            ActivityTeleports.Darts4_Body,
            ActivityTeleports.Darts1_Blade,
            ActivityTeleports.Darts2_Blade,
            ActivityTeleports.Darts3_Blade,
            ActivityTeleports.Darts4_Blade,
        };

        // Every valid darts thrower stand: A and B (chat-1v1 path) +
        // every LobbySpots entry (lobby-launched path).  Used by the
        // /owp_spawn stand-proximity gate and the nearest-stand
        // repositioning fallback so a thrower at ANY known slot is
        // recognised regardless of which launch route was taken.
        public static readonly Vector3[] AllStands = BuildAllStands();
        private static Vector3[] BuildAllStands()
        {
            var arr = new Vector3[2 + LobbySpots.Length];
            arr[0] = ThrowSpotA;
            arr[1] = ThrowSpotB;
            for (int i = 0; i < LobbySpots.Length; i++) arr[2 + i] = LobbySpots[i];
            return arr;
        }
        // Tight XZ radius around a throw stand within which the body,
        // stick blade, AND the puck's spawn position must all sit for
        // /owp_spawn to drop the puck in front; otherwise it's
        // repositioned onto the stand.  Deliberately small (the in-front
        // spawn sits ~2.1 m out, so this must clear that but stay well
        // under the ~6 m shot-detection queue).  Tunable.
        public const float StandSpawnRadius = 3f;

        // How far PAST the dartboard (along the throw axis) a puck has
        // to travel before we count the throw as a MISS.  Lowered to
        // 0.3 m after reports that pucks lobbed over the board never
        // reached the 1 m threshold before falling out of the world.
        // Buffer is still > 0 so a puck mid-collision that briefly
        // protrudes behind the board face doesn't pre-emptively
        // register MISS.
        public const float PastBoardMissDistance = 0.3f;
        // Additional safety net: if the puck dropped meaningfully
        // below the throw-spot Y, count as MISS too.  The throw-spot
        // sits at Y ≈ 0.34 (platform top) and a puck that misses the
        // dartboard rolls off the platform edge to Y ≈ 0.05 (~0.29 m
        // drop, captured in the user's in-world repro at
        // (-88.674, 0.050, -50.726) compared to the stand at
        // (-88.540, 0.335, -68.286)).  0.15 m delta puts the trigger
        // just below the platform surface but well above the
        // fall-off floor, so a puck rolling around on the platform
        // doesn't spuriously MISS but one that's left the board
        // tumbling into the void does within a frame.
        public const float FallOffYDelta = 0.15f;
        // Per-thrower "already counted as MISS this throw" gate, so
        // the per-frame past-board check doesn't fire OnScoringHit(0)
        // every tick a puck spends behind the board.  Reset when the
        // player calls /owp_spawn (next throw) or on Reset / turn
        // advance.
        private static readonly HashSet<ulong> _missCountedForThrower = new HashSet<ulong>();

        public static bool IsActive  => _state == State.Active || _state == State.Ending;
        public static bool IsPending => _state == State.PendingChallenge;

        /// <summary>
        /// Strict turn check — true only for the player whose turn it
        /// currently is.  Used by <see cref="DartBoardSticker"/> to gate
        /// both marker placement and the OnScoringHit callback so an
        /// off-turn player's puck doesn't steal points or markers.
        /// </summary>
        public static bool IsThrowersTurn(ulong throwerId)
        {
            if (_state != State.Active) return false;
            if (_currentPlayerIdx < 0 || _currentPlayerIdx >= _players.Count) return false;
            return _players[_currentPlayerIdx].ClientId == throwerId;
        }

        // ── Lookups into _players ──────────────────────────────────────

        private static Entry CurrentEntry()
            => (_currentPlayerIdx >= 0 && _currentPlayerIdx < _players.Count)
                ? _players[_currentPlayerIdx]
                : null;

        private static int FindEntryIndex(ulong clientId)
        {
            for (int i = 0; i < _players.Count; i++)
                if (_players[i].ClientId == clientId) return i;
            return -1;
        }

        /// <summary>True if <paramref name="clientId"/> is currently a
        /// participant in an active darts duel.  Matches the
        /// IsParticipant convention used by the other duel managers
        /// (CurlingDuel, SkeeballDuel, TimeTrial) so the
        /// "in-an-activity" gate can ask each one uniformly.</summary>
        public static bool IsParticipant(ulong clientId) =>
            IsActive && FindEntryIndex(clientId) >= 0;

        /// <summary>
        /// Turn-immunity collector: add the current active thrower to
        /// <paramref name="set"/> so their body + puck become untouchable
        /// by everyone else for the duration of their turn.  No-op unless
        /// a duel is actively running.
        /// </summary>
        public static void CollectProtectedThrowers(System.Collections.Generic.HashSet<ulong> set)
        {
            if (set == null || _state != State.Active) return;
            if (_currentPlayerIdx < 0 || _currentPlayerIdx >= _players.Count) return;
            set.Add(_players[_currentPlayerIdx].ClientId);
        }

        /// <summary>
        /// Lobby-panel LIVE-card data for a running darts duel.  Returns
        /// false unless Active/Ending.  <paramref name="scoreText"/> is a
        /// short standings line ("Alice 120 · Bob 47"); names are the
        /// participants in turn order; mode is the DartsGameMode byte.
        /// </summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec,
            out List<string> names, out string scoreText)
        {
            mode = (byte)_mode; elapsedSec = 0; names = null; scoreText = null;
            if (_state != State.Active && _state != State.Ending) return false;
            elapsedSec = _startTimeAbs > 0f ? Mathf.Max(0, Mathf.FloorToInt(Time.time - _startTimeAbs)) : 0;
            names = new List<string>(_players.Count);
            var parts = new List<string>(_players.Count);
            foreach (var e in _players) { names.Add(e.Name); parts.Add(e.Name + " " + e.Remaining); }
            scoreText = string.Join(" · ", parts);
            return true;
        }

        /// <summary>
        /// Handle a participant's /owp_spawn during an active darts duel.
        /// Called directly from the /owp_spawn command (no deferred delay
        /// any more — see below).  Three behaviours rolled in:
        ///
        ///   * Teleport-back = MISS — if the player still has an
        ///     unresolved valid attempt (their thrown dart never scored
        ///     or missed), respawning it counts as a MISS so a thrown
        ///     dart can't be retried for free.  This is what lets us drop
        ///     the old 0.5 s spawn delay: we no longer need to wait for
        ///     the dart to resolve before warping the puck back.
        ///   * Out-of-queue → reposition to the throw spot — if the
        ///     player has wandered outside the darts queue area, the puck
        ///     is placed back at the throw stand (inside the queue) so
        ///     they can take a normal valid attempt instead of being
        ///     stuck with a useless puck out of bounds.  Inside the
        ///     queue, the puck spawns in front of them as usual.
        ///   * Re-arm — clears the per-thrower miss-counted flag for the
        ///     next throw.
        ///
        /// Returns true when a puck was (re)spawned.
        /// </summary>
        public static bool HandleSpawnRequest(Player player, bool overStick)
        {
            if (!NetworkRoles.IsServer || player == null) return false;
            ulong clientId = player.OwnerClientId;
            if (_state != State.Active || FindEntryIndex(clientId) < 0) return false;

            // Off-turn spawn is blocked — only the active thrower can
            // (re)spawn their puck.  Without this, a darts opponent
            // could spam /owp_spawn while the other player is at the
            // stand, dropping pucks onto the throw area and disrupting
            // the active attempt.  IsThrowersTurn returns true iff
            // this player is _players[_currentPlayerIdx] and the round
            // is Active.
            if (!IsThrowersTurn(clientId))
            {
                Feedback(clientId, "Not your turn.");
                return false;
            }

            // Teleport-back on an unresolved attempt = MISS.  OnScoringHit
            // no-ops unless this player is the current thrower AND the puck
            // is still a valid unresolved attempt, so this only fires for a
            // real outstanding throw — a pre-attempt fumble off the
            // platform leaves ShotValid clear, so it's a free do-over.
            var puck = PerPlayerConfigManager.TryGetPuck(player);
            if (ShotDetector.IsValidAttempt(puck))
            {
                Debug.Log("[OWP] DartsDuel — " + clientId
                          + " teleported puck back on an unresolved attempt; counting as MISS.");
                OnScoringHit(clientId, 0, isDouble: false);
            }

            // Darts TELEPORTS the existing puck (it doesn't respawn): the
            // teleport path runs UnstickIfStuck, cleanly releasing a dart
            // that scored and is stuck kinematic on the board before
            // repositioning it — a respawn would just despawn the stuck
            // dart, which is blunter.  The lock state / ShotValid reset
            // themselves when the puck re-enters the queue.
            bool inside = PerPlayerConfigManager.IsSpawnNearStand(
                player, overStick, StandSpawnRadius, AllStands);
            bool spawned;
            if (inside)
            {
                spawned = PerPlayerConfigManager.SpawnInFront(player, overStick);
            }
            else
            {
                // Outside the queue — drop the puck at the player's
                // NEAREST known throw stand so the next throw is a
                // normal valid attempt.  Walks AllStands (A, B, and
                // every lobby spot) so a 4-player lobby thrower at
                // Darts3_Body still gets repositioned to their own
                // slot rather than to A.
                Vector3 stand = NearestStandTo(player);
                PerPlayerConfigManager.TeleportPuck(player,
                    stand + Vector3.up * 0.5f, Vector3.zero, Vector3.zero);
                spawned = true;
            }

            if (spawned) _missCountedForThrower.Remove(clientId);
            return spawned;
        }

        // ── Public API (server-side; chat command handlers call these) ──

        public static void Challenge(ulong challengerId, string challengerName,
                                     ulong opponentId,   string opponentName)
        {
            if (!NetworkRoles.IsServer) return;
            if (challengerId == opponentId) { Feedback(challengerId, "Can't challenge yourself."); return; }
            if (_state != State.Idle)
            {
                Feedback(challengerId,
                    _state == State.Active || _state == State.Ending
                        ? "A minigame is already in progress."
                        : "A challenge is already pending.");
                return;
            }

            _state = State.PendingChallenge;
            _pendingChallengerId   = challengerId; _pendingChallengerName = challengerName ?? "Player A";
            _pendingOpponentId     = opponentId;   _pendingOpponentName   = opponentName   ?? "Player B";

            Feedback(challengerId,
                "Challenge sent to " + _pendingOpponentName + ".  They have to /darts accept.");
            Feedback(opponentId,
                _pendingChallengerName + " challenged you to darts.  /darts accept or /darts decline.");

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(opponentId, true, _pendingChallengerName); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-open send failed: " + ex.Message); }
        }

        public static void Accept(ulong responderId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.PendingChallenge || responderId != _pendingOpponentId)
            {
                Feedback(responderId, "No pending challenge for you.");
                return;
            }

            // Team validation — chat-challenge path requires Blue + Red.
            // Lobby-launched 1v1 goes through LaunchMulti and skips this.
            var pm = GameApi.Players;
            Player pA = pm?.GetPlayerByClientId(_pendingChallengerId);
            Player pB = pm?.GetPlayerByClientId(_pendingOpponentId);
            if (pA == null || pB == null)
            {
                Feedback(_pendingChallengerId, "Couldn't resolve both players. Minigame cancelled.");
                Feedback(_pendingOpponentId,   "Couldn't resolve both players. Minigame cancelled.");
                Reset();
                return;
            }
            PlayerTeam teamA = pA.Team, teamB = pB.Team;
            bool oneOfEach = (teamA == PlayerTeam.Blue && teamB == PlayerTeam.Red)
                          || (teamA == PlayerTeam.Red  && teamB == PlayerTeam.Blue);
            if (!oneOfEach)
            {
                string reason = (teamA == PlayerTeam.None || teamB == PlayerTeam.None)
                    ? "both players must have picked a team (Blue or Red) first"
                    : "both players are on the same team. Pick opposite teams";
                Feedback(_pendingChallengerId, "Minigame can't start: " + reason + ".");
                Feedback(_pendingOpponentId,   "Minigame can't start: " + reason + ".");
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); } catch { }
                Reset();
                return;
            }

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-close on accept failed: " + ex.Message); }

            var participants = new List<(ulong, string)>
            {
                (_pendingChallengerId, _pendingChallengerName),
                (_pendingOpponentId,   _pendingOpponentName),
            };
            // Chat /darts challenge path always uses the standard 501
            // Bust ruleset.  Lobby launches go through LaunchMulti and
            // pick the mode explicitly.
            StartGameInternal(participants, useTeamSpots: true, mode: DartsGameMode.Bust);
        }

        /// <summary>
        /// Solo-practice entry point.  Called by the lobby launcher when
        /// a single player queues for darts.  Defaults to Bust; the
        /// lobby's mode picker calls <see cref="LaunchMulti"/> directly
        /// with the chosen mode.
        /// </summary>
        public static void StartSoloPractice(ulong playerId, string playerName)
        {
            LaunchMulti(new List<(ulong, string)> { (playerId, playerName ?? "Player") }, DartsGameMode.Bust);
        }

        /// <summary>
        /// Multi-player entry path (1 to 4 players) — called by the
        /// lobby launcher.  No team check; everyone teleports to
        /// ThrowSpotA (stacked).  Turn order is the participant list
        /// order (first member throws first).  <paramref name="mode"/>
        /// picks the rule set (HighScore / Bust / NoBust).
        /// <paramref name="highScoreDarts"/> is the host-picked darts-per-
        /// player count for High Score (ignored by the 501 modes, which
        /// always throw <see cref="ThrowsPerTurn"/>).
        /// </summary>
        public static void LaunchMulti(List<(ulong id, string name)> participants,
                                       DartsGameMode mode = DartsGameMode.Bust,
                                       int highScoreDarts = ThrowsPerTurn)
        {
            if (!NetworkRoles.IsServer) return;
            if (participants == null || participants.Count == 0) return;
            if (_state != State.Idle)
            {
                foreach (var p in participants)
                    Feedback(p.id, _state == State.Active || _state == State.Ending
                        ? "A minigame is already in progress."
                        : "A challenge is already pending.");
                return;
            }
            StartGameInternal(participants, useTeamSpots: false, mode: mode,
                              highScoreDarts: highScoreDarts);
        }

        // Shared bootstrap for every entry path.  Populates _players,
        // resets turn / flash state, broadcasts the active-activity
        // flag, teleports everyone, and pushes the first HUD.
        private static void StartGameInternal(List<(ulong id, string name)> participants, bool useTeamSpots,
                                              DartsGameMode mode, int highScoreDarts = ThrowsPerTurn)
        {
            _players.Clear();
            // High Score counts UP from 0; the 501 modes count DOWN from 501.
            int startScore = mode == DartsGameMode.HighScore ? 0 : StartingScore;
            foreach (var p in participants)
            {
                _players.Add(new Entry
                {
                    ClientId  = p.id,
                    Name      = string.IsNullOrEmpty(p.name) ? "Player" : p.name,
                    Remaining = startScore,
                });
            }

            var ids = new List<ulong>(participants.Count);
            foreach (var p in participants) ids.Add(p.id);
            PlayerRecords.CacheIdentities(ids);
            _bustMmrEligible = mode == DartsGameMode.Bust && _players.Count == 4;

            // 501 modes always throw 3 per turn; High Score uses the
            // host-picked count, clamped to a sane range.
            _throwsPerTurn = mode == DartsGameMode.HighScore
                ? Mathf.Clamp(highScoreDarts, MinHighScoreDarts, MaxHighScoreDarts)
                : ThrowsPerTurn;

            _state                   = State.Active;
            _startTimeAbs            = Time.time;
            _mode                    = mode;
            _currentPlayerIdx        = 0;
            _throwsRemainingThisTurn = _throwsPerTurn;
            _startOfTurnRemaining    = startScore;
            _winnerIdx               = -1;
            _lastScorerId            = 0;
            _lastScoreEarned         = 0;
            _lastScoreWasDouble      = false;
            _scoreFlashUntilAbs      = 0f;
            _bustPlayerId            = 0;
            _bustFlashUntilAbs       = 0f;
            _nextHudBroadcastAbs     = 0f;
            _resultsEndAbs           = 0f;

            try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.DartsDuel, true); } catch { }

            // Wipe any lingering markers from a previous duel
            // BEFORE the new game starts.  A recently-cancelled or
            // recently-completed duel can still have its 5-second
            // marker linger in flight; without this, those old markers
            // would bleed onto the new game's clean board.
            try { DartBoardSticker.ClearAllMarkersImmediate(); } catch { }

            TeleportParticipants(useTeamSpots);

            // Anti-cheese is two layers that share the ShotDetector signal:
            //   1. Valid-attempt gate (OnScoringHit / TickMissDetection)
            //      — only a puck thrown out of the queue with speed can
            //      score or count as a MISS.
            //   2. PuckPlayerCollisionLock — once that shot is validated,
            //      the puck goes body-untouchable so nobody can bump it
            //      mid-flight.  The lock's Tick waits for ShotValid before
            //      engaging, so a dribble / fumble is neither a valid
            //      attempt nor locked.
            // Marking here just registers the participants' pucks with the
            // lock; collisions aren't disabled until a real shot fires.
            var pids = new List<ulong>(_players.Count);
            foreach (var entry in _players) pids.Add(entry.ClientId);
            PuckPlayerCollisionLock.MarkParticipantsForActivity(
                MyPuckMod.Lobby.LobbyKind.DartsDuel, pids);

            string modeLabel = ModeShortName(mode);
            string opener;
            if (mode == DartsGameMode.HighScore)
            {
                opener = _players.Count == 1
                    ? ("Solo darts. High Score — 1 round, " + _throwsPerTurn
                       + " darts. Rack up the most points! /darts cancel to end.")
                    : ("Darts: High Score. " + _players.Count + " players, 1 round of "
                       + _throwsPerTurn + " darts each. " + _players[0].Name + " throws first.");
            }
            else
            {
                opener = _players.Count == 1
                    ? ("Solo darts. 501 " + modeLabel + ". 3 darts per turn. /darts cancel to end.")
                    : (_players.Count == 2
                        ? ("Minigame started. 501 " + modeLabel + ". " + _players[0].Name + " throws first.")
                        : ("Darts started. " + _players.Count + " players, 501 " + modeLabel + ". "
                           + _players[0].Name + " throws first."));
            }
            Announce(opener);
            BroadcastHud(Time.time);

            // Brief "press X to respawn your puck" tip on each participant's
            // HUD as the duel starts.  /owp_spawn drops a fresh throwing
            // puck here (DartsDuel.HandleSpawnRequest), so it always applies.
            foreach (var entry in _players)
                OpenWorldNetworkSync.Server_AnnounceRespawnTip(
                    entry.ClientId, (byte)MyPuckMod.Lobby.LobbyKind.DartsDuel);
        }

        // Short user-facing name for each mode — used in chat
        // announcements and the HUD time slot.
        private static string ModeShortName(DartsGameMode mode)
        {
            switch (mode)
            {
                case DartsGameMode.HighScore: return "high score";
                case DartsGameMode.Bust:      return "bust";
                case DartsGameMode.NoBust:    return "no-bust";
                default:                       return mode.ToString();
            }
        }

        // 9-char-max version for the right-hand HUD time slot.
        private static string ModeHudTag(DartsGameMode mode)
        {
            switch (mode)
            {
                case DartsGameMode.HighScore: return "HI-SCORE";
                case DartsGameMode.Bust:      return "BUST";
                case DartsGameMode.NoBust:    return "NO-BUST";
                default:                       return "DARTS";
            }
        }

        public static void Decline(ulong responderId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.PendingChallenge || responderId != _pendingOpponentId)
            {
                Feedback(responderId, "No pending challenge for you.");
                return;
            }

            Feedback(_pendingChallengerId, _pendingOpponentName + " declined your challenge.");
            Feedback(_pendingOpponentId,   "Challenge declined.");

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-close on decline failed: " + ex.Message); }

            Reset();
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == State.Idle) { Feedback(callerId, "No minigame to cancel."); return; }

            bool isParticipant = (_state == State.PendingChallenge)
                ? (callerId == _pendingChallengerId || callerId == _pendingOpponentId)
                : (FindEntryIndex(callerId) >= 0);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isParticipant && !isAdmin)
            {
                Feedback(callerId, "Only the players or an admin can cancel.");
                return;
            }

            Announce("Minigame cancelled.");
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }
            if (_state == State.PendingChallenge)
            {
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); } catch { }
            }
            ClearAllHuds();
            Reset();
        }

        // <paramref name="voluntary"/> distinguishes a player who pressed
        // LEAVE on the play-area prompt (forfeit) from a hard disconnect
        // — only the announce wording changes; the rotation / end-of-duel
        // fix-up is identical.
        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == State.Idle) return;

            if (_state == State.PendingChallenge)
            {
                if (clientId != _pendingChallengerId && clientId != _pendingOpponentId) return;
                if (_pendingOpponentId != clientId)
                {
                    try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); } catch { }
                }
                Reset();
                return;
            }

            // Active / Ending — find the entry by clientId.  If the
            // disconnecter wasn't a participant, ignore.  Otherwise
            // pull them from the rotation; if 0 or 1 players remain
            // we end the duel.
            int leavingIdx = FindEntryIndex(clientId);
            if (leavingIdx < 0) return;
            string leaverName = _players[leavingIdx].Name;
            Announce(leaverName + (voluntary ? " left the game." : " disconnected."));
            // Clear the leaver's HUD before pulling them from the
            // _players list — ClearAllHuds below iterates _players,
            // so without an explicit per-leaver End the player who
            // just went spectator would keep seeing the darts score
            // banner forever.  Cheap CMM send; idempotent if they
            // already disconnected hard.
            try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
            _players.RemoveAt(leavingIdx);

            if (_players.Count == 0)
            {
                try { DartBoardSticker.ClearDuelMarkers(); } catch { }
                ClearAllHuds();
                Reset();
                return;
            }

            // Fix up the turn index — if the leaver WAS the current
            // thrower, the next player in the (now shorter) list takes
            // over.  If the leaver was before the current thrower in
            // the list, the index has shifted up by one.
            //
            // Turn STATE (_throwsRemainingThisTurn / _startOfTurnRemaining)
            // only resets when the current thrower itself dropped — a
            // non-current leaver must not clobber the live thrower's
            // mid-turn dart count or their start-of-turn snapshot (which
            // a bust would revert to).
            bool currentThrowerLeft = (leavingIdx == _currentPlayerIdx);
            if (leavingIdx < _currentPlayerIdx) _currentPlayerIdx--;
            if (_currentPlayerIdx >= _players.Count) _currentPlayerIdx = 0;
            if (currentThrowerLeft)
            {
                _throwsRemainingThisTurn = _throwsPerTurn;
                _startOfTurnRemaining    = _players[_currentPlayerIdx].Remaining;
            }

            // Same fixup for _winnerIdx — only relevant when state is
            // Ending (a winner has been resolved and we're mid results
            // linger).  Without this, a winner disconnecting during
            // the results linger leaves _winnerIdx pointing at a different
            // player, so the HUD attributes the win to whoever now
            // occupies that slot.  Setting to -1 makes BuildPhase fall
            // back to "?".
            if (_winnerIdx >= 0)
            {
                if (leavingIdx == _winnerIdx)       _winnerIdx = -1;
                else if (leavingIdx < _winnerIdx)   _winnerIdx--;
            }

            // Solo collapse — if only one player remains in a multi,
            // they automatically win by default (no opponents left).
            if (_players.Count == 1 && _state == State.Active)
            {
                _winnerIdx = 0;
                EndDuelByDefault();
                return;
            }

            _nextHudBroadcastAbs = 0f;
        }

        /// <summary>
        /// Cross-cutting last-touch-in-queue gate failure hook.  Called
        /// from <see cref="DartBoardSticker"/> when an active-turn
        /// player's hit gets voided because their last own touch of
        /// the puck happened outside the darts queue area.  Sets a
        /// 2-second HUD flash on the offender and forces an immediate
        /// HUD push so the banner lands the same tick.
        /// </summary>
        public static void FireRetryFlash(ulong throwerId)
        {
            if (!NetworkRoles.IsServer) return;
            int idx = FindEntryIndex(throwerId);
            if (idx < 0) return;
            _players[idx].RetryFlashUntilAbs = Time.time + ScoreFlashSec;
            _nextHudBroadcastAbs = 0f;
        }

        /// <summary>
        /// Called by <see cref="DartBoardSticker"/> when an active-turn
        /// player's puck contacts a scoring segment.  Applies 501
        /// double-out rules: subtract, check bust, check win.
        /// </summary>
        public static void OnScoringHit(ulong throwerId, int points, bool isDouble)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.Active) return;
            var current = CurrentEntry();
            if (current == null || current.ClientId != throwerId) return;

            // Valid-attempt gate.  A board hit OR a MISS only counts when
            // the thrower's puck was actually thrown out of the queue
            // area with speed (ShotDetector latched ShotValid).  A
            // dropped / dribbled puck is ignored entirely — it doesn't
            // deduct points and doesn't burn a dart.  This is the
            // anti-cheese that replaces the puck-player collision lock
            // for darts; the last-touch-in-queue gate still applies on
            // top of it via DartBoardSticker for the chase-and-tap case.
            var spm = GameApi.Players;
            var throwerPlayer = spm != null ? spm.GetPlayerByClientId(throwerId) : null;
            var throwPuck = throwerPlayer != null ? PerPlayerConfigManager.TryGetPuck(throwerPlayer) : null;
            if (!ShotDetector.IsValidAttempt(throwPuck))
            {
                Debug.Log("[OWP] DartsDuel — hit/miss from " + current.Name
                          + " ignored: no valid thrown attempt (puck never left the queue with speed).");
                return;
            }
            // This throw is now being resolved (scored or missed) — clear
            // ShotValid so a later teleport-back can't double-count it, and
            // so the collision lock releases on the puck's next queue
            // re-entry.
            ShotDetector.Resolve(throwPuck);

            int credited     = points > 0 ? points : 0;
            int oldRemaining = current.Remaining;
            int newRemaining = oldRemaining - credited;
            string throwerName = current.Name;

            _lastScorerId       = throwerId;
            _lastScoreEarned    = credited;
            _lastScoreWasDouble = credited > 0 && isDouble;
            _scoreFlashUntilAbs = Time.time + ScoreFlashSec;
            _throwsRemainingThisTurn--;
            current.DartsThrown++;

            // ── High Score: accumulate from 0, no bust, no checkout ──
            // 1 round only — each player throws a single turn of 3 darts;
            // highest total once everyone has thrown wins.  Remaining
            // doubles as the running total in this mode (counts UP).
            if (_mode == DartsGameMode.HighScore)
            {
                current.Remaining += credited;
                string hsVerb = credited > 0
                    ? (isDouble ? "+" + credited + " (D)" : "+" + credited)
                    : "MISS";
                Debug.Log("[OWP] DartsDuel HighScore " + hsVerb + " to " + throwerName
                          + " (total " + current.Remaining + ", "
                          + _throwsRemainingThisTurn + " darts left)");
                Feedback(throwerId, hsVerb + "  →  " + current.Remaining + " pts"
                    + " (dart " + (_throwsPerTurn - _throwsRemainingThisTurn) + "/" + _throwsPerTurn + ")");
                if (_throwsRemainingThisTurn <= 0) EndTurnHighScore();
                _nextHudBroadcastAbs = 0f;
                return;
            }

            // ── Per-mode bust + win evaluation ───────────────────────
            // Two rule sets reach here:
            //   Bust   — bust on <0; win on EXACTLY 0 any dart.
            //   NoBust — NEVER bust; overshoot WINS (any dart that
            //            brings remaining to 0 OR BELOW finishes).
            bool bust = false;
            string bustReason = null;
            bool overshoot = newRemaining < 0;

            switch (_mode)
            {
                case DartsGameMode.Bust:
                    if (overshoot)                          { bust = true; bustReason = "overshot " + newRemaining; }
                    break;
                case DartsGameMode.NoBust:
                    // NoBust never busts.  Overshoot is fine — the
                    // win check below treats any newRemaining ≤ 0 as
                    // a checkout.
                    break;
            }

            if (bust)
            {
                current.Remaining   = _startOfTurnRemaining;
                _bustPlayerId       = throwerId;
                _bustFlashUntilAbs  = Time.time + ScoreFlashSec;
                _scoreFlashUntilAbs = 0f;
                Debug.Log("[OWP] DartsDuel BUST — " + throwerName + " (" + bustReason
                          + ").  Remaining reverted to " + _startOfTurnRemaining + ".");
                Feedback(throwerId, "BUST. " + bustReason + ". Back to " + _startOfTurnRemaining + ".");
                EndCurrentTurn();
                return;
            }

            // ── Apply the dart ───────────────────────────────────────
            current.Remaining = newRemaining;

            string verb = credited > 0
                ? (isDouble ? "+" + credited + " (D)" : "+" + credited)
                : "MISS";
            Debug.Log("[OWP] DartsDuel " + verb + " to " + throwerName
                      + " (remaining " + newRemaining + ", "
                      + _throwsRemainingThisTurn + " darts left)");
            Feedback(throwerId, verb + "  →  " + newRemaining + " left"
                + " (dart " + (_throwsPerTurn - _throwsRemainingThisTurn) + "/" + _throwsPerTurn + ")");

            // ── Win check ────────────────────────────────────────────
            // Bust wins on EXACTLY 0; NoBust wins on 0 OR BELOW
            // (overshoot counts as a finish).
            bool checkoutReached = (_mode == DartsGameMode.NoBust)
                ? (newRemaining <= 0)
                : (newRemaining == 0);
            if (checkoutReached)
            {
                _winnerIdx = _currentPlayerIdx;
                EndDuelByCheckout();
                return;
            }

            // ── Turn rollover ────────────────────────────────────────
            if (_throwsRemainingThisTurn <= 0) EndCurrentTurn();

            _nextHudBroadcastAbs = 0f;
        }

        // End-of-turn handler.  Solo (1 player): just resets throws + snapshot.
        // Multi (≥2 players): advance to the next player in round-robin.
        private static void EndCurrentTurn()
        {
            if (_players.Count <= 1)
            {
                _throwsRemainingThisTurn = _throwsPerTurn;
                _startOfTurnRemaining    = _players[0].Remaining;
                _nextHudBroadcastAbs     = 0f;
                return;
            }

            // Wipe the previous thrower's cluster (per-player marker
            // tracking handles batches; this is for the chat-path
            // 1v1 flow that still calls ClearDuelMarkers globally —
            // harmless extra clear).
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }

            _currentPlayerIdx        = (_currentPlayerIdx + 1) % _players.Count;
            _throwsRemainingThisTurn = _throwsPerTurn;
            _startOfTurnRemaining    = _players[_currentPlayerIdx].Remaining;

            // New thrower's slate clear of miss-counted state so their
            // first dart can fire its own MISS detection if it sails past.
            _missCountedForThrower.Clear();

            var up = _players[_currentPlayerIdx];
            Announce("─── " + up.Name + "'s turn: " + up.Remaining + " left ───");
            _nextHudBroadcastAbs = 0f;
        }

        // High Score end-of-turn: advance to the next thrower, or finish
        // the 1-round duel once everyone (or the solo player) has thrown.
        private static void EndTurnHighScore()
        {
            // Solo, or the last thrower in the order just finished → the
            // single round is complete; highest total wins.
            if (_players.Count <= 1 || _currentPlayerIdx >= _players.Count - 1)
            {
                FinishHighScore();
                return;
            }
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }
            _currentPlayerIdx++;
            _throwsRemainingThisTurn = _throwsPerTurn;
            _startOfTurnRemaining    = _players[_currentPlayerIdx].Remaining;
            _missCountedForThrower.Clear();
            var up = _players[_currentPlayerIdx];
            Announce("─── " + up.Name + "'s turn: " + _throwsPerTurn + " darts ───");
            _nextHudBroadcastAbs = 0f;
        }

        // Resolve the 1-round High Score result (highest total wins; ties
        // resolve to the earliest thrower) and enter the results linger.
        // Every participant's score is offered as a personal-best update.
        private static void FinishHighScore()
        {
            int bestIdx = 0, bestScore = int.MinValue;
            for (int i = 0; i < _players.Count; i++)
                if (_players[i].Remaining > bestScore) { bestScore = _players[i].Remaining; bestIdx = i; }
            _winnerIdx = bestIdx;

            var winner = _players[_winnerIdx];
            Announce(_players.Count == 1
                ? ("─── Final score: " + winner.Remaining + " ───")
                : ("─── " + winner.Name + " WINS with " + winner.Remaining + "! ───"));

            // PB metric for High Score is HIGHEST total (higher is better),
            // recorded for every thrower regardless of win/loss.  ERROR (not
            // warning): server-side writes are the only persistence.
            foreach (var e in _players)
            {
                try { Net.PlayerRecords.UpdateDartsHighScore(e.ClientId, e.Remaining); }
                catch (System.Exception ex) { Debug.LogError("[OWP] PlayerRecords.UpdateDartsHighScore failed — PB not persisted: " + ex); }
            }

            _state         = State.Ending;
            _resultsEndAbs = Time.time + ResultsLingerSec;
            _nextHudBroadcastAbs = 0f;
        }

        // ── Update loop ────────────────────────────────────────────────

        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.Active && _state != State.Ending) return;

            float now = Time.time;

            if (_state == State.Ending && now >= _resultsEndAbs)
            {
                ClearAllHuds();
                try { DartBoardSticker.ClearDuelMarkers(); } catch { }
                Reset();
                return;
            }

            // Out-of-area auto-cancel — only during Active (the Ending
            // results linger is short and players are free to wander
            // while the leaderboard reads).  All-participants check
            // resets the timer the moment anyone steps back into the
            // throw area; the HUD picks the warning up next broadcast.
            if (_state == State.Active)
            {
                if (AllParticipantsOutOfArea())
                {
                    if (_outOfAreaCancelAtAbs <= 0f)
                    {
                        _outOfAreaCancelAtAbs = now + OutOfAreaGracePeriod;
                        _nextHudBroadcastAbs  = 0f;
                    }
                    else if (now >= _outOfAreaCancelAtAbs)
                    {
                        Announce("Minigame cancelled. Everyone left the throw area.");
                        try { DartBoardSticker.ClearDuelMarkers(); } catch { }
                        ClearAllHuds();
                        Reset();
                        return;
                    }
                }
                else if (_outOfAreaCancelAtAbs > 0f)
                {
                    _outOfAreaCancelAtAbs = 0f;
                    _nextHudBroadcastAbs  = 0f;
                }
            }

            // Miss-on-passthrough: if the active thrower's puck has
            // sailed past the dartboard without sticking, count it as
            // a 0-point dart (MISS) — same effect as a non-scoring
            // segment hit (consumes a dart, advances if it was the
            // last in the turn).  Gated to fire once per throw via
            // _missCountedForThrower so a puck rolling around behind
            // the board doesn't drain the rest of the turn.
            if (_state == State.Active)
            {
                // Detect valid throws first so ShotValid is current when
                // the miss check (and any board hit this frame) consults
                // it — only a puck thrown out of the queue with speed can
                // score or count as a MISS.
                TickShotDetection();
                TickMissDetection();
            }

            if (now < _nextHudBroadcastAbs) return;
            _nextHudBroadcastAbs = now + HudBroadcastInterval;
            BroadcastHud(now);
        }

        /// <summary>
        /// Per-frame check: if the active thrower's puck has crossed
        /// past the dartboard (along the throw axis from
        /// <see cref="ThrowSpotA"/>) by more than
        /// <see cref="PastBoardMissDistance"/> and hasn't stuck
        /// (Rigidbody not kinematic), fire OnScoringHit(0, false)
        /// once.  The miss-counted flag prevents re-firing for the
        /// same puck on subsequent frames.
        /// </summary>
        private static void TickMissDetection()
        {
            var current = CurrentEntry();
            if (current == null) return;
            if (_throwsRemainingThisTurn <= 0) return;
            if (_missCountedForThrower.Contains(current.ClientId)) return;

            var board = PuckAttackBehaviour.DartBoardServerObj;
            if (board == null) return;

            var pm = GameApi.Players;
            if (pm == null) return;
            var player = pm.GetPlayerByClientId(current.ClientId);
            if (player == null) return;

            var puck = PerPlayerConfigManager.TryGetPuck(player);
            if (puck == null || puck.Rigidbody == null) return;
            // A kinematic puck means DartBoardSticker already stuck it
            // (real scoring hit handled).  Skip — no miss to fire.
            if (puck.Rigidbody.isKinematic) return;
            // Valid-attempt gate: a puck that wasn't thrown out of the
            // queue with speed isn't a MISS — a fumble off the platform
            // shouldn't burn a dart.  Gating here (not just in
            // OnScoringHit) avoids latching the miss-counted flag for a
            // non-shot.
            if (!ShotDetector.IsValidAttempt(puck)) return;

            Vector3 boardPos = board.transform.position;
            Vector3 throwSpot = ThrowSpotA;        // both spots stack at A in lobby launches
            Vector3 throwDir = boardPos - throwSpot;
            throwDir.y = 0f;
            if (throwDir.sqrMagnitude < 0.01f) return;
            throwDir.Normalize();
            Vector3 puckPos = puck.Rigidbody.position;
            Vector3 fromBoard = puckPos - boardPos;
            fromBoard.y = 0f;
            float projection = Vector3.Dot(fromBoard, throwDir);
            bool pastBoard = projection > PastBoardMissDistance;
            bool fellOff   = puckPos.y < throwSpot.y - FallOffYDelta;
            if (!pastBoard && !fellOff) return;

            _missCountedForThrower.Add(current.ClientId);
            Debug.Log("[OWP] DartsDuel — puck "
                      + (fellOff ? "fell off the platform" : "passed the dartboard")
                      + " without scoring (proj=" + projection.ToString("0.00")
                      + ", y=" + puckPos.y.ToString("0.00") + "); counting as MISS.");
            // Off-board miss: place a duel marker at the puck's current
            // position so the throw is visible on the board batch (and
            // counts toward the 3-dart cap → round-end wipe).  Without
            // this, off-board misses silently advanced the turn with
            // no on-board record.
            try { DartBoardSticker.PlaceOffBoardMissMarker(current.ClientId, puckPos); }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] DartBoardSticker.PlaceOffBoardMissMarker threw: " + ex.Message); }
            OnScoringHit(current.ClientId, 0, isDouble: false);
        }

        /// <summary>
        /// Per-frame: latch <see cref="PuckExtras.ShotValid"/> on any
        /// participant puck that has just been thrown out of the darts
        /// queue area with speed (see <see cref="ShotDetector"/>).  Darts
        /// scoring is already turn-gated (OnScoringHit rejects off-turn
        /// throwers; TickMissDetection only runs for the active thrower),
        /// so every detected shot is accepted unconditionally — the
        /// flag's only job here is the valid-attempt gate: a fumble that
        /// dribbles or drops off the platform without a real throw never
        /// latches ShotValid, so it neither scores nor burns a dart.
        /// </summary>
        private static void TickShotDetection()
        {
            var pm = GameApi.Players;
            if (pm == null) return;
            foreach (var entry in _players)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null) continue;
                var puck = PerPlayerConfigManager.TryGetPuck(p);
                if (puck == null) continue;
                if (!ShotDetector.JustLeftQueueWithSpeed(puck, MyPuckMod.Lobby.LobbyKind.DartsDuel))
                    continue;
                // Only the current thrower's throw is a scoring attempt.
                // Off-turn throws are still tracked above (so a queue
                // re-entry re-arms cleanly) but not validated — they can't
                // score or lock, and won't later cost the thrower a dart
                // as a teleport-back MISS when their own turn comes up.
                if (!IsThrowersTurn(entry.ClientId)) continue;
                ShotDetector.Accept(puck);
                Debug.Log("[OWP] DartsDuel — valid throw registered for " + entry.Name + ".");
            }
        }

        // True when every resolvable participant is more than
        // OutOfAreaDistance from the throw-area centroid on the XZ
        // plane.  Centroid is the midpoint of ThrowSpotA / ThrowSpotB —
        // covers both the lobby-launch (stacked at A) and the chat
        // /darts challenge layout (split A/B).  Players whose Player or
        // PlayerBody can't be resolved this frame are skipped; returns
        // false when nobody resolves so a PlayerManager hiccup doesn't
        // trip the timer.
        private static bool AllParticipantsOutOfArea()
        {
            var pm = GameApi.Players;
            if (pm == null) return false;
            int resolvable = 0;
            foreach (var e in _players)
            {
                Player p = pm.GetPlayerByClientId(e.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                if (IsPositionInPlayArea(p.PlayerBody.transform.position)) return false;
            }
            return resolvable > 0;
        }

        /// <summary>
        /// True when <paramref name="pos"/> is within
        /// <see cref="OutOfAreaDistance"/> of the throw-area centroid
        /// (midpoint of ThrowSpotA / ThrowSpotB) on the XZ plane.  Single
        /// source of truth shared by the all-participants auto-cancel
        /// above and the client-side leave-game prompt, so the popup
        /// fires on exactly the same boundary that drives the cancel
        /// countdown when everyone leaves.
        /// </summary>
        public static bool IsPositionInPlayArea(Vector3 pos)
        {
            Vector3 center = (ThrowSpotA + ThrowSpotB) * 0.5f;
            float dx = pos.x - center.x;
            float dz = pos.z - center.z;
            return dx * dx + dz * dz <= OutOfAreaDistance * OutOfAreaDistance;
        }

        // ── Teleport ──────────────────────────────────────────────────

        private static void TeleportParticipants(bool useTeamSpots)
        {
            var pm = GameApi.Players;
            if (pm == null) return;

            // Team-spot mode (1v1 chat path): Blue → A, Red → B.  Falls
            // through to stack-at-A if team lookups fail.
            if (useTeamSpots && _players.Count == 2)
            {
                Player p0 = pm.GetPlayerByClientId(_players[0].ClientId);
                Player p1 = pm.GetPlayerByClientId(_players[1].ClientId);
                if (p0 != null && p1 != null)
                {
                    Player playerForA = p0.Team == PlayerTeam.Blue ? p0 : p1;
                    Player playerForB = p0.Team == PlayerTeam.Red  ? p0 : p1;

                    var board = PuckAttackBehaviour.DartBoardServerObj;
                    Vector3 facingTarget = board != null
                        ? board.transform.position
                        : (ThrowSpotA + Vector3.forward);
                    Quaternion lookA = SafeYawLook(facingTarget, ThrowSpotA);
                    Quaternion lookB = SafeYawLook(facingTarget, ThrowSpotB);

                    TeleportPlayerBody(playerForA, ThrowSpotA, lookA);
                    TeleportPlayerBody(playerForB, ThrowSpotB, lookB);
                    PerPlayerConfigManager.SpawnInFront(playerForA);
                    PerPlayerConfigManager.SpawnInFront(playerForB);
                    // Player-teleport stick-collision grace on the refreshed pucks.
                    PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(playerForA), PuckStickGrace.DefaultSeconds);
                    PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(playerForB), PuckStickGrace.DefaultSeconds);
                    return;
                }
            }

            // Default: spread participants across LobbySpots by join
            // index so up to 4 players land at distinct positions
            // instead of stacking.  Each player's facing is computed
            // toward the dartboard from THEIR slot, so they're all
            // aimed at the board regardless of where they ended up.
            var boardObj = PuckAttackBehaviour.DartBoardServerObj;
            Vector3 facing = boardObj != null
                ? boardObj.transform.position
                : (LobbySpots[0] + Vector3.forward);
            for (int i = 0; i < _players.Count; i++)
            {
                Player p = pm.GetPlayerByClientId(_players[i].ClientId);
                if (p == null) continue;
                Vector3 spot = LobbySpots[i % LobbySpots.Length];
                Quaternion look = SafeYawLook(facing, spot);
                TeleportPlayerBody(p, spot, look);
                PerPlayerConfigManager.SpawnInFront(p);
                // Player-teleport stick-collision grace on the refreshed puck.
                PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(p), PuckStickGrace.DefaultSeconds);
            }
        }

        // Walk AllStands and return the slot whose XZ distance to the
        // player's body is smallest.  Falls back to ThrowSpotA when
        // the body is missing.  Y is ignored — the elevated "blade"
        // slots (Y ≈ 1.4) shouldn't be filtered out by an XZ-only
        // comparison.
        private static Vector3 NearestStandTo(Player player)
        {
            if (player == null || player.PlayerBody == null) return ThrowSpotA;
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

        private static Quaternion SafeYawLook(Vector3 target, Vector3 from)
        {
            Vector3 toTarget = target - from;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude < 0.0001f) return Quaternion.identity;
            return Quaternion.LookRotation(toTarget.normalized);
        }

        private static void TeleportPlayerBody(Player player, Vector3 pos, Quaternion rot)
        {
            if (player == null || player.PlayerBody == null) return;
            Quaternion yOnly = Quaternion.Euler(0f, rot.eulerAngles.y, 0f);
            Vector3 lifted   = pos + Vector3.up * 1f;
            GameApi.TeleportPlayerBody(player.PlayerBody, lifted, yOnly);
        }

        // ── End of duel ────────────────────────────────────────────────

        private static void EndDuelByCheckout()
        {
            var winner = _players[_winnerIdx];
            if (_players.Count == 1)
                Announce("─── " + winner.Name + " CHECKED OUT! ───");
            else
                Announce("─── " + winner.Name + " WINS! ───");

            // Real-checkout wins only — default / disconnect wins go through
            // EndDuelByDefault and intentionally don't count toward the
            // persistent stat (the player didn't actually finish on a dart).
            // PB metric is FEWEST darts thrown to win (lower is better).
            // ERROR (not warning): see SkeeballDuel — server-side PB writes
            // are the only persistence, so a swallowed failure must surface
            // loudly in dedicated-server logs.
            try { Net.PlayerRecords.UpdateDartsCheckout(winner.ClientId, _mode, winner.DartsThrown); }
            catch (System.Exception ex) { Debug.LogError("[OWP] PlayerRecords.UpdateDartsCheckout failed — PB not persisted: " + ex); }

            // MMR placements: the winner first, then everyone else by points
            // left (fewer is better; equal remaining ties).
            if (_bustMmrEligible && _players.Count == 4)
            {
                var placements = new List<ulong[]> { new[] { winner.ClientId } };
                var rest = new List<Entry>();
                foreach (var e in _players) if (e.ClientId != winner.ClientId) rest.Add(e);
                rest.Sort((a, b) => a.Remaining.CompareTo(b.Remaining));
                var group = new List<ulong>();
                int groupRemaining = int.MinValue;
                foreach (var e in rest)
                {
                    if (group.Count > 0 && e.Remaining != groupRemaining)
                    {
                        placements.Add(group.ToArray());
                        group.Clear();
                    }
                    group.Add(e.ClientId);
                    groupRemaining = e.Remaining;
                }
                if (group.Count > 0) placements.Add(group.ToArray());
                foreach (string line in PlayerRecords.ApplyMmrPlacements(MmrCategory.DartsBust, placements))
                    Announce(line);
            }

            _state         = State.Ending;
            _resultsEndAbs = Time.time + ResultsLingerSec;
            _nextHudBroadcastAbs = 0f;
        }

        // Solo collapse on disconnect — the last-remaining player wins
        // by default (everyone else dropped).  Distinct from a real
        // checkout so we can phrase the announcement clearly.
        private static void EndDuelByDefault()
        {
            string winnerName = _players[_winnerIdx].Name;
            Announce("─── " + winnerName + " wins by default (opponents disconnected) ───");
            _state         = State.Ending;
            _resultsEndAbs = Time.time + ResultsLingerSec;
            _nextHudBroadcastAbs = 0f;
        }

        // ── HUD ───────────────────────────────────────────────────────

        private static void BroadcastHud(float now)
        {
            if (_state != State.Active && _state != State.Ending) return;
            string time;
            if (_state == State.Ending)
            {
                // Match the curling + skeeball ending label so the
                // results banner reads identically across games:
                // "FINAL · Xs" with the countdown to teardown.
                int secs = Mathf.CeilToInt(Mathf.Max(0f, _resultsEndAbs - now));
                time = "FINAL · " + secs + "s";
            }
            else
            {
                time = _mode == DartsGameMode.HighScore
                    ? "HI-SCORE"
                    : "501 " + ModeHudTag(_mode);
            }
            // Tag as a leaveable participant only while the duel is live;
            // during the results linger (Ending) send the 0xFF "none"
            // sentinel so the leave-game prompt doesn't pop over the
            // results — the round auto-finalises on its own.
            byte hudKind = _state == State.Ending
                ? (byte)0xFF : (byte)MyPuckMod.Lobby.LobbyKind.DartsDuel;
            foreach (var e in _players)
            {
                string phase = BuildPhase(e.ClientId, now);
                try { OpenWorldNetworkSync.SendScoreActivityToClient(e.ClientId, phase, time, hudKind); } catch { }
            }
        }

        // Per-dart flash verb: "+12" / "+40 (D)" for High Score (counts
        // up), "-12" / "-40 (D)" for the 501 modes (counts down), or
        // "MISS" for a 0-point dart.  Reads the last-scored bookkeeping.
        private static string ScoreVerb()
        {
            if (_lastScoreEarned <= 0) return "MISS";
            string sign = _mode == DartsGameMode.HighScore ? "+" : "-";
            return sign + _lastScoreEarned + (_lastScoreWasDouble ? " (D)" : "");
        }

        // Per-viewer phase line.  Colour codes:
        //   green  (#33FF66) — good (your turn, you won, score flash)
        //   yellow (#FFD43B) — neutral attention (someone else's turn)
        //   red    (#FF5252) — BUST flash
        //   grey   (#999999) — loss readout during the results linger
        private static string BuildPhase(ulong viewerId, float now)
        {
            int viewerIdx = FindEntryIndex(viewerId);
            if (viewerIdx < 0) return "";
            Entry viewer = _players[viewerIdx];

            // Out-of-area warning takes priority over normal phase text
            // (BUST flash, score flash, turn label) — the duel is
            // seconds from forfeiting, players need to see the
            // countdown.  Only fires while Active; Ending preserves the
            // WIN / LOST / CHECKED OUT readout.
            if (_outOfAreaCancelAtAbs > 0f && _state == State.Active)
            {
                int secs = Mathf.CeilToInt(_outOfAreaCancelAtAbs - now);
                if (secs < 0) secs = 0;
                return "<color=#FF5252>RETURN TO AREA · " + secs + "s</color>";
            }

            // Cross-cutting last-touch-in-queue gate flash.  Sits below
            // the out-of-area warning (forfeit is more urgent) but
            // above every other status line so a voided throw is
            // unmistakable.
            if (now < viewer.RetryFlashUntilAbs)
                return "<color=#FF8800>RETRY — last touch outside queue</color>";

            // ── Ending state ─────────────────────────────────────────
            if (_state == State.Ending)
            {
                bool hiScore = _mode == DartsGameMode.HighScore;
                if (_players.Count == 1)
                    return hiScore
                        ? "<color=#33FF66>FINAL " + viewer.Remaining + "</color>"
                        : "<color=#33FF66>CHECKED OUT!</color>";
                if (viewerIdx == _winnerIdx)
                    return "<color=#33FF66>WIN!</color> · " + JoinAllScores(viewerIdx);
                string winnerName = (_winnerIdx >= 0 && _winnerIdx < _players.Count) ? _players[_winnerIdx].Name : "?";
                // Red (not grey) for the loss readout so it's
                // unmistakable at a glance which side dropped.
                string lostVerb = hiScore ? " won" : " checked out";
                return "<color=#FF5252>LOST · " + winnerName + lostVerb + "</color> · "
                       + JoinAllScores(viewerIdx);
            }

            // ── BUST flash (highest priority) ────────────────────────
            bool showBust = now < _bustFlashUntilAbs && _bustPlayerId == viewerId;
            if (showBust)
            {
                return "<color=#FF5252>BUST · back to " + viewer.Remaining + "</color>"
                       + (_players.Count > 1 ? " · " + JoinAllScoresExceptViewer(viewerIdx) : "");
            }

            // ── Score flash ──────────────────────────────────────────
            bool showFlash = now < _scoreFlashUntilAbs && _lastScorerId == viewerId;

            // Solo branch — single player, no opponents on HUD.
            if (_players.Count == 1)
            {
                string scoreNoun = _mode == DartsGameMode.HighScore ? " pts" : " left";
                string head = showFlash
                    ? "<color=#33FF66>" + ScoreVerb() + " → " + viewer.Remaining + "</color>"
                    : "<color=#33FF66>" + viewer.Remaining + "</color>" + scoreNoun;
                return head
                    + " · dart " + (_throwsPerTurn - _throwsRemainingThisTurn + 1)
                    + "/" + _throwsPerTurn;
            }

            // Multi (2-4) — show every player's remaining + turn tag.
            bool yourTurn = viewerIdx == _currentPlayerIdx;
            Entry current = CurrentEntry();

            string youSegment;
            if (showFlash)
            {
                youSegment = "<color=#33FF66>YOU " + ScoreVerb() + " → " + viewer.Remaining + "</color>";
            }
            else
            {
                youSegment = "<color=#33FF66>YOU " + viewer.Remaining + "</color>";
            }

            string others = JoinOthersScores(viewerIdx, now);
            string body   = string.IsNullOrEmpty(others) ? youSegment : youSegment + " · " + others;

            string turnTag = yourTurn
                ? "<color=#33FF66>YOUR TURN</color>"
                : "<color=#FFD43B>" + (current != null ? current.Name : "?") + "'s turn</color>";
            string turnLine = yourTurn
                ? " (dart " + (_throwsPerTurn - _throwsRemainingThisTurn + 1) + "/" + _throwsPerTurn + ")"
                : "";

            return body + " · " + turnTag + turnLine;
        }

        // Join every OTHER player's "Name N" with " · " separators.
        // Current thrower's name is yellow-highlighted to track turn
        // order visually.  Viewer themselves are excluded (covered by
        // the "YOU N" segment).
        //
        // While the score flash is active for a non-viewer thrower,
        // their entry surfaces the "-X" deduction so every viewer
        // sees who just scored and how much.  Without this only the
        // scorer saw their own deduction — opponents had no visual
        // feedback that the dart had counted, which made spectating
        // a multi-player match feel disconnected.
        private static string JoinOthersScores(int viewerIdx, float now)
        {
            if (_players.Count <= 1) return "";
            var parts = new List<string>(_players.Count - 1);
            bool flashing = now < _scoreFlashUntilAbs;
            for (int i = 0; i < _players.Count; i++)
            {
                if (i == viewerIdx) continue;
                var other = _players[i];
                string seg;
                if (flashing && other.ClientId == _lastScorerId)
                {
                    seg = "<color=#33FF66>" + other.Name + " " + ScoreVerb() + " → " + other.Remaining + "</color>";
                }
                else
                {
                    seg = other.Name + " " + other.Remaining;
                    if (i == _currentPlayerIdx) seg = "<color=#FFD43B>" + seg + "</color>";
                }
                parts.Add(seg);
            }
            return string.Join(" · ", parts);
        }

        // Same as JoinOthersScores but for the bust/ending strings —
        // no yellow highlight on the current thrower (we're in a
        // state-change line, not a live-turn line).
        private static string JoinAllScoresExceptViewer(int viewerIdx)
        {
            if (_players.Count <= 1) return "";
            var parts = new List<string>(_players.Count - 1);
            for (int i = 0; i < _players.Count; i++)
            {
                if (i == viewerIdx) continue;
                parts.Add(_players[i].Name + " " + _players[i].Remaining);
            }
            return string.Join(" · ", parts);
        }

        // Whole-board snapshot string (viewer's own segment included).
        // Used by the Ending readout.
        private static string JoinAllScores(int viewerIdx)
        {
            var parts = new List<string>(_players.Count);
            for (int i = 0; i < _players.Count; i++)
            {
                string label = (i == viewerIdx) ? "YOU" : _players[i].Name;
                parts.Add(label + " " + _players[i].Remaining);
            }
            return string.Join(" · ", parts);
        }

        private static void ClearAllHuds()
        {
            foreach (var e in _players)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(e.ClientId, false, null, 0f); } catch { }
            }
        }

        // ── Internals ──

        private static void Reset()
        {
            bool wasActive = _state == State.Active || _state == State.Ending;
            // A High Score game that ran to completion counts for Pucklympics.
            if (_state == State.Ending && _mode == DartsGameMode.HighScore)
            {
                foreach (var e in _players)
                    Pucklympics.RecordEventResult(MyPuckMod.Lobby.LobbyKind.DartsDuel, e.ClientId, e.Remaining);
            }
            _state                   = State.Idle;
            _mode                    = DartsGameMode.Bust;   // default for the next duel's chat-command path
            _throwsPerTurn           = ThrowsPerTurn;        // default until the next duel sets it
            _players.Clear();
            _currentPlayerIdx        = 0;
            _throwsRemainingThisTurn = 0;
            _startOfTurnRemaining    = 0;
            _winnerIdx               = -1;
            _bustMmrEligible         = false;
            _pendingChallengerId     = 0; _pendingChallengerName = null;
            _pendingOpponentId       = 0; _pendingOpponentName   = null;
            _lastScorerId            = 0;
            _lastScoreEarned         = 0;
            _lastScoreWasDouble      = false;
            _scoreFlashUntilAbs      = 0f;
            _bustPlayerId            = 0;
            _bustFlashUntilAbs       = 0f;
            _nextHudBroadcastAbs     = 0f;
            _resultsEndAbs           = 0f;
            _outOfAreaCancelAtAbs    = 0f;
            _missCountedForThrower.Clear();
            if (wasActive)
            {
                try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.DartsDuel, false); } catch { }
                try { MyPuckMod.Lobby.ActivityLobby.OnActivityEnded(MyPuckMod.Lobby.LobbyKind.DartsDuel); } catch { }
                // Drop the activity mark + re-enable body collisions on
                // any darts still in play.  Stuck darts are about to be
                // cleared; freshly-spawned post-Finalize pucks won't carry
                // the mark, so they stay normally collidable.
                PuckPlayerCollisionLock.ClearForKind(MyPuckMod.Lobby.LobbyKind.DartsDuel);
            }
        }

        // ── Chat helpers ──

        private static void Feedback(ulong clientId, string msg)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            try { inst.SendOwpFeedbackPublic(msg, clientId); } catch { }
        }

        private static void Announce(string msg)
        {
            if (_state == State.PendingChallenge)
            {
                Feedback(_pendingChallengerId, msg);
                Feedback(_pendingOpponentId,   msg);
                return;
            }
            foreach (var e in _players) Feedback(e.ClientId, msg);
        }
    }
}
