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
    /// Once Active, gameplay is identical for any participant count:
    ///   - All start at <see cref="StartingScore"/> (501).
    ///   - Each turn, 3 darts.  SUBTRACT each dart's points.
    ///   - Round-robin turn order — index 0, 1, 2, … wraps mod count.
    ///   - BUST (revert to start-of-turn, end turn): remaining went
    ///     below 0; equals 1 (can't finish from 1); or hit 0 without
    ///     a double.
    ///   - FIRST player to check out (0 remaining on a double) WINS.
    /// </summary>
    /// <summary>
    /// Game-mode rule sets — picked at launch via the lobby's mode
    /// modal (Double Out / Bust / No Bust).  Affects bust + win
    /// detection inside <see cref="DartsDuel.OnScoringHit"/>.
    /// </summary>
    public enum DartsGameMode
    {
        /// Tournament 501 double-out: must finish on a double (outer
        /// ring or bullseye).  Bust on overshoot, landing on 1, or
        /// reaching 0 without a double.  Hardest variant.
        DoubleOut = 0,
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
        public const int   ThrowsPerTurn        = 3;
        public const float ResultsLingerSec     = 8f;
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
        // LaunchMulti from the picker modal; defaults to DoubleOut
        // when the chat /darts command path is used (no UI).
        private static DartsGameMode _mode = DartsGameMode.DoubleOut;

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
        }
        private static readonly List<Entry> _players = new List<Entry>();
        private static int _currentPlayerIdx;        // index into _players
        private static int _throwsRemainingThisTurn;
        private static int _startOfTurnRemaining;    // for bust revert
        // Index of the player who WON, set in EndDuel and read by the
        // HUD during the results linger so every viewer gets a correct
        // WIN/LOST line.
        private static int _winnerIdx;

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
        // Wall-clock at which the duel auto-cancels because every
        // participant has been out-of-area continuously.  0 means at
        // least one participant is still in-range (or we're not in
        // Active state) — checking >0 is the "warning visible" flag
        // the HUD reads.  Reset in Reset() so a fresh duel starts
        // clean.
        private static float _outOfAreaCancelAtAbs;

        // Throw spots used by the 1v1-with-teams chat path (Blue → A,
        // Red → B).  Solo / multi / lobby-1v1 paths all stack on
        // ThrowSpotA — no team alignment, no need for separate spots.
        public static readonly Vector3 ThrowSpotA = new Vector3(-86.857f, 0.338f, -71.113f);
        public static readonly Vector3 ThrowSpotB = new Vector3(-89.572f, 1.342f, -71.043f);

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
                        ? "A duel is already in progress."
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
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player pA = pm?.GetPlayerByClientId(_pendingChallengerId);
            Player pB = pm?.GetPlayerByClientId(_pendingOpponentId);
            if (pA == null || pB == null)
            {
                Feedback(_pendingChallengerId, "Couldn't resolve both players. Duel cancelled.");
                Feedback(_pendingOpponentId,   "Couldn't resolve both players. Duel cancelled.");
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
                Feedback(_pendingChallengerId, "Duel can't start: " + reason + ".");
                Feedback(_pendingOpponentId,   "Duel can't start: " + reason + ".");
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
            // Chat /darts challenge path always uses the tournament-
            // standard DoubleOut ruleset.  Lobby launches go through
            // LaunchMulti and pick the mode explicitly.
            StartGameInternal(participants, useTeamSpots: true, mode: DartsGameMode.DoubleOut);
        }

        /// <summary>
        /// Solo-practice entry point.  Called by the lobby launcher when
        /// a single player queues for darts.  Defaults to DoubleOut;
        /// the lobby's mode picker calls <see cref="LaunchMulti"/>
        /// directly with the chosen mode.
        /// </summary>
        public static void StartSoloPractice(ulong playerId, string playerName)
        {
            LaunchMulti(new List<(ulong, string)> { (playerId, playerName ?? "Player") }, DartsGameMode.DoubleOut);
        }

        /// <summary>
        /// Multi-player entry path (1 to 4 players) — called by the
        /// lobby launcher.  No team check; everyone teleports to
        /// ThrowSpotA (stacked).  Turn order is the participant list
        /// order (first member throws first).  <paramref name="mode"/>
        /// picks the rule set (DoubleOut / Bust / NoBust).
        /// </summary>
        public static void LaunchMulti(List<(ulong id, string name)> participants,
                                       DartsGameMode mode = DartsGameMode.DoubleOut)
        {
            if (!NetworkRoles.IsServer) return;
            if (participants == null || participants.Count == 0) return;
            if (_state != State.Idle)
            {
                foreach (var p in participants)
                    Feedback(p.id, _state == State.Active || _state == State.Ending
                        ? "A duel is already in progress."
                        : "A challenge is already pending.");
                return;
            }
            StartGameInternal(participants, useTeamSpots: false, mode: mode);
        }

        // Shared bootstrap for every entry path.  Populates _players,
        // resets turn / flash state, broadcasts the active-activity
        // flag, teleports everyone, and pushes the first HUD.
        private static void StartGameInternal(List<(ulong id, string name)> participants, bool useTeamSpots,
                                              DartsGameMode mode)
        {
            _players.Clear();
            foreach (var p in participants)
            {
                _players.Add(new Entry
                {
                    ClientId  = p.id,
                    Name      = string.IsNullOrEmpty(p.name) ? "Player" : p.name,
                    Remaining = StartingScore,
                });
            }

            _state                   = State.Active;
            _mode                    = mode;
            _currentPlayerIdx        = 0;
            _throwsRemainingThisTurn = ThrowsPerTurn;
            _startOfTurnRemaining    = StartingScore;
            _winnerIdx               = -1;
            _lastScorerId            = 0;
            _lastScoreEarned         = 0;
            _lastScoreWasDouble      = false;
            _scoreFlashUntilAbs      = 0f;
            _bustPlayerId            = 0;
            _bustFlashUntilAbs       = 0f;
            _nextHudBroadcastAbs     = 0f;
            _resultsEndAbs           = 0f;

            try { OpenWorldNetworkSync.BroadcastActiveActivity((byte)MyPuckMod.Lobby.LobbyKind.DartsDuel); } catch { }

            // Wipe any lingering markers from a previous duel
            // BEFORE the new game starts.  A recently-cancelled or
            // recently-completed duel can still have its 5-second
            // marker linger in flight; without this, those old markers
            // would bleed onto the new game's clean board.
            try { DartBoardSticker.ClearAllMarkersImmediate(); } catch { }

            TeleportParticipants(useTeamSpots);

            string modeLabel = ModeShortName(mode);
            string opener = _players.Count == 1
                ? ("Solo darts. 501 " + modeLabel + ". 3 darts per turn. /darts cancel to end.")
                : (_players.Count == 2
                    ? ("Duel started. 501 " + modeLabel + ". " + _players[0].Name + " throws first.")
                    : ("Darts started. " + _players.Count + " players, 501 " + modeLabel + ". "
                       + _players[0].Name + " throws first."));
            Announce(opener);
            BroadcastHud(Time.time);
        }

        // Short user-facing name for each mode — used in chat
        // announcements and the HUD time slot.
        private static string ModeShortName(DartsGameMode mode)
        {
            switch (mode)
            {
                case DartsGameMode.DoubleOut: return "double-out";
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
                case DartsGameMode.DoubleOut: return "D-OUT";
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
            if (_state == State.Idle) { Feedback(callerId, "No duel to cancel."); return; }

            bool isParticipant = (_state == State.PendingChallenge)
                ? (callerId == _pendingChallengerId || callerId == _pendingOpponentId)
                : (FindEntryIndex(callerId) >= 0);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isParticipant && !isAdmin)
            {
                Feedback(callerId, "Only the duellists or an admin can cancel.");
                return;
            }

            Announce("Duel cancelled.");
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }
            if (_state == State.PendingChallenge)
            {
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_pendingOpponentId, false, null); } catch { }
            }
            ClearAllHuds();
            Reset();
        }

        public static void OnClientDisconnect(ulong clientId)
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
            Announce(leaverName + " disconnected.");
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
                _throwsRemainingThisTurn = ThrowsPerTurn;
                _startOfTurnRemaining    = _players[_currentPlayerIdx].Remaining;
            }

            // Same fixup for _winnerIdx — only relevant when state is
            // Ending (a winner has been resolved and we're mid results
            // linger).  Without this, a winner disconnecting during
            // the 8s linger leaves _winnerIdx pointing at a different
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

            // ── Per-mode bust + win evaluation ───────────────────────
            // Three rule sets:
            //   DoubleOut — bust on <0, ==1, or 0-without-double; win
            //               on EXACTLY 0 with a double.
            //   Bust      — bust on <0; win on EXACTLY 0 any dart.
            //   NoBust    — NEVER bust; overshoot WINS (any dart that
            //               brings remaining to 0 OR BELOW finishes).
            bool bust = false;
            string bustReason = null;
            bool overshoot = newRemaining < 0;

            switch (_mode)
            {
                case DartsGameMode.DoubleOut:
                    if (overshoot)                          { bust = true; bustReason = "overshot " + newRemaining; }
                    else if (newRemaining == 1)             { bust = true; bustReason = "landed on 1 (can't finish)"; }
                    else if (newRemaining == 0 && !isDouble){ bust = true; bustReason = "finished without a double"; }
                    break;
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
                + " (dart " + (ThrowsPerTurn - _throwsRemainingThisTurn) + "/" + ThrowsPerTurn + ")");

            // ── Win check ────────────────────────────────────────────
            // DoubleOut requires the finishing dart to be a double; the
            // earlier bust check already rejected the 0-without-double
            // case so reaching 0 here means a valid checkout.  Bust
            // wins on EXACTLY 0; NoBust wins on 0 OR BELOW (overshoot
            // counts as a finish).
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
                _throwsRemainingThisTurn = ThrowsPerTurn;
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
            _throwsRemainingThisTurn = ThrowsPerTurn;
            _startOfTurnRemaining    = _players[_currentPlayerIdx].Remaining;

            var up = _players[_currentPlayerIdx];
            Announce("─── " + up.Name + "'s turn: " + up.Remaining + " left ───");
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
                        Announce("Duel cancelled. Everyone left the throw area.");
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

            if (now < _nextHudBroadcastAbs) return;
            _nextHudBroadcastAbs = now + HudBroadcastInterval;
            BroadcastHud(now);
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
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return false;
            Vector3 center = (ThrowSpotA + ThrowSpotB) * 0.5f;
            float sqLimit = OutOfAreaDistance * OutOfAreaDistance;
            int resolvable = 0;
            foreach (var e in _players)
            {
                Player p = pm.GetPlayerByClientId(e.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                Vector3 pos = p.PlayerBody.transform.position;
                float dx = pos.x - center.x;
                float dz = pos.z - center.z;
                if (dx * dx + dz * dz <= sqLimit) return false;
            }
            return resolvable > 0;
        }

        // ── Teleport ──────────────────────────────────────────────────

        private static void TeleportParticipants(bool useTeamSpots)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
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
                    return;
                }
            }

            // Default: stack everyone at ThrowSpotA.  Works for solo,
            // multi, and lobby-1v1 (no team alignment required).
            var boardObj = PuckAttackBehaviour.DartBoardServerObj;
            Vector3 facing = boardObj != null
                ? boardObj.transform.position
                : (ThrowSpotA + Vector3.forward);
            Quaternion look = SafeYawLook(facing, ThrowSpotA);
            foreach (var e in _players)
            {
                Player p = pm.GetPlayerByClientId(e.ClientId);
                if (p == null) continue;
                TeleportPlayerBody(p, ThrowSpotA, look);
                PerPlayerConfigManager.SpawnInFront(p);
            }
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
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { lifted, yOnly });
                    return;
                }
            }
            catch { }

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = lifted;
                rb.rotation = yOnly;
                rb.linearVelocity  = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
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
            try { Net.PlayerRecords.UpdateDartsCheckout(winner.ClientId, _mode, winner.DartsThrown); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.UpdateDartsCheckout failed: " + ex.Message); }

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
            string time = _state == State.Ending ? "FINAL" : ("501 " + ModeHudTag(_mode));
            foreach (var e in _players)
            {
                string phase = BuildPhase(e.ClientId, now);
                try { OpenWorldNetworkSync.SendScoreActivityToClient(e.ClientId, phase, time); } catch { }
            }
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

            // ── Ending state ─────────────────────────────────────────
            if (_state == State.Ending)
            {
                if (_players.Count == 1)
                    return "<color=#33FF66>CHECKED OUT!</color>";
                if (viewerIdx == _winnerIdx)
                    return "<color=#33FF66>WIN!</color> · " + JoinAllScores(viewerIdx);
                string winnerName = (_winnerIdx >= 0 && _winnerIdx < _players.Count) ? _players[_winnerIdx].Name : "?";
                return "<color=#999999>LOST · " + winnerName + " checked out</color> · "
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
                string head = showFlash
                    ? "<color=#33FF66>"
                        + (_lastScoreEarned > 0
                            ? (_lastScoreWasDouble ? "-" + _lastScoreEarned + " (D)" : "-" + _lastScoreEarned)
                            : "MISS")
                        + " → " + viewer.Remaining + "</color>"
                    : "<color=#33FF66>" + viewer.Remaining + "</color> left";
                return head
                    + " · dart " + (ThrowsPerTurn - _throwsRemainingThisTurn + 1)
                    + "/" + ThrowsPerTurn;
            }

            // Multi (2-4) — show every player's remaining + turn tag.
            bool yourTurn = viewerIdx == _currentPlayerIdx;
            Entry current = CurrentEntry();

            string youSegment;
            if (showFlash)
            {
                string verb = _lastScoreEarned > 0
                    ? (_lastScoreWasDouble ? "-" + _lastScoreEarned + " (D)" : "-" + _lastScoreEarned)
                    : "MISS";
                youSegment = "<color=#33FF66>YOU " + verb + " → " + viewer.Remaining + "</color>";
            }
            else
            {
                youSegment = "<color=#33FF66>YOU " + viewer.Remaining + "</color>";
            }

            string others = JoinOthersScores(viewerIdx);
            string body   = string.IsNullOrEmpty(others) ? youSegment : youSegment + " · " + others;

            string turnTag = yourTurn
                ? "<color=#33FF66>YOUR TURN</color>"
                : "<color=#FFD43B>" + (current != null ? current.Name : "?") + "'s turn</color>";
            string turnLine = yourTurn
                ? " (dart " + (ThrowsPerTurn - _throwsRemainingThisTurn + 1) + "/" + ThrowsPerTurn + ")"
                : "";

            return body + " · " + turnTag + turnLine;
        }

        // Join every OTHER player's "Name N" with " · " separators.
        // Current thrower's name is yellow-highlighted to track turn
        // order visually.  Viewer themselves are excluded (covered by
        // the "YOU N" segment).
        private static string JoinOthersScores(int viewerIdx)
        {
            if (_players.Count <= 1) return "";
            var parts = new List<string>(_players.Count - 1);
            for (int i = 0; i < _players.Count; i++)
            {
                if (i == viewerIdx) continue;
                string seg = _players[i].Name + " " + _players[i].Remaining;
                if (i == _currentPlayerIdx) seg = "<color=#FFD43B>" + seg + "</color>";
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
            _state                   = State.Idle;
            _mode                    = DartsGameMode.DoubleOut;   // default for the next duel's chat-command path
            _players.Clear();
            _currentPlayerIdx        = 0;
            _throwsRemainingThisTurn = 0;
            _startOfTurnRemaining    = 0;
            _winnerIdx               = -1;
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
            if (wasActive)
            {
                try { OpenWorldNetworkSync.BroadcastActiveActivity(OpenWorldNetworkSync.ActiveActivityNone); } catch { }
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
