using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Game-mode rule sets for multi-player skeeball.  Picked at launch
    /// via the lobby's mode modal.  Solo (1 player) ignores this — it
    /// always runs the time-based personal-best loop.
    /// </summary>
    public enum SkeeballGameMode
    {
        /// Turn-based: players rotate; each gets a <see cref="SkeeballDuel.TurnSeconds"/>
        /// shot clock to throw before the turn passes.  Off-turn pucks
        /// don't score.  Highest individual total at round end wins.
        PvP  = 0,
        /// Simultaneous: everyone throws at once and every player's score
        /// folds into a single team total.  Collaborative best-effort —
        /// no win / lose readout, just the combined number.
        CoOp = 1,
    }

    /// <summary>
    /// Single-instance server-side skeeball-duel controller.  Counterpart
    /// to <see cref="TimeTrial"/>: a lobby of 1–4 players is teleported to
    /// the skeeball lane, a 3-minute round runs, and any puck a player
    /// owns that enters one of the three coloured scoring zones (see
    /// <see cref="SkeeballZone"/>) awards them the matching point value.
    ///
    /// Three rule profiles, picked at launch:
    ///   * Solo (1 player)    — time-based personal-best, no mode picker.
    ///   * Multi PvP          — turn-based round-robin, 10s shot clock,
    ///                          off-turn hits don't score, highest wins.
    ///   * Multi Co-op        — simultaneous, all scores sum into a team
    ///                          total, no win / lose just FINAL readout.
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
    /// without forfeiting the round.  The scoring rate limit is a
    /// per-PLAYER cooldown (<see cref="PlayerCooldownSec"/>), not a
    /// per-puck one, so alternating between two pucks can't be used
    /// to bypass it.
    /// </summary>
    public static class SkeeballDuel
    {
        public const float DurationSeconds       = 180f;   // 3-minute round
        // 1-4 player cap matches the rest of the activity lobbies — solo
        // practice or up to a 4-way duel.
        public const int   MaxPlayers            = 4;
        // Results-linger window — keeps each participant's final score on
        // their HUD after the round ends so they can see who won before
        // the panel clears.  Matches the TimeTrial convention.
        public const float ResultsLingerSec      = 10f;
        // Per-PLAYER cooldown: once a player has scored, ignore further
        // zone hits from any of their pucks for this many seconds.
        // Stops a puck that settles inside a trigger volume from
        // awarding the same points on every OnTriggerEnter re-fire
        // (Unity sometimes re-emits on sub-collider transitions), stops
        // a single throw from double-counting when the puck clips
        // through one zone into another within the same physics frame,
        // and — critically — stops the abuse vector where a player
        // spawns multiple pucks to chain hits past the cooldown.
        // Player-keyed instead of puck-keyed for that last reason: it
        // means we can leave /owp_spawn unblocked so a player whose
        // puck falls off the lane can fetch a fresh one without us
        // freezing them out of the round.
        public const float PlayerCooldownSec     = 1.5f;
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

        private enum GlobalState { Idle, Running, Ending }
        private static GlobalState _state = GlobalState.Idle;
        // Rule set for the CURRENT round.  Set once in Start and read
        // throughout Update_Server / OnPuckHit / BuildPhase.  Solo
        // (1 participant) ignores this — the solo branch in every code
        // path falls through to the time-based path regardless of mode.
        private static SkeeballGameMode _mode = SkeeballGameMode.PvP;

        private class Entry
        {
            public ulong  ClientId;
            public string Name;
            public int    Score;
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
        private static float _roundEndAbs;       // Time.time round timer expiry
        private static float _resultsEndAbs;     // Time.time results-linger expiry
        private static float _nextHudBroadcastAbs;
        // Per-PLAYER score-cooldown table.  Keyed by client id — the
        // value is the wall-clock at which that player becomes eligible
        // for scoring again.  See the PlayerCooldownSec comment for why
        // player-keyed instead of puck-keyed.  Cleared in FinalizeDuel
        // so a fresh duel doesn't inherit stale entries from the last.
        private static readonly Dictionary<ulong, float> _playerCooldownUntil
            = new Dictionary<ulong, float>();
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
        // True iff the current round is multi-player PvP (turn-based) —
        // shorthand the HUD + OnPuckHit + Update_Server all gate on.
        // Solo and Co-op evaluate this false so they keep simultaneous
        // free-form play.
        private static bool IsTurnBasedRound =>
            _state == GlobalState.Running
            && _mode == SkeeballGameMode.PvP
            && _players.Count > 1;

        public static bool IsActive => _state != GlobalState.Idle;
        public static bool IsParticipant(ulong clientId) => _players.ContainsKey(clientId);

        // ── Public API ──────────────────────────────────────────────

        public static void Start(IList<ulong> participantIds,
                                  SkeeballGameMode mode = SkeeballGameMode.PvP)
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

            // Teleport everyone to the skeeball lane.  ActivityTeleporter
            // spawns a fresh per-player puck via SpawnInFront as part of
            // the teleport.  Spawning is intentionally NOT blocked during
            // the round — if a player's puck rolls off the lane they
            // need a way to fetch a fresh one (/owp_spawn).  The
            // PER-PLAYER cooldown on OnPuckHit rate-limits scoring so
            // chaining multiple pucks doesn't bypass the rate.
            TeleportParticipants();

            // Mark each participant's puck so PuckPlayerCollisionLock
            // makes it body-untouchable once it leaves the skeeball
            // queue area.  Stops bystanders from bumping a rolling
            // puck into a higher-scoring zone.
            PuckPlayerCollisionLock.MarkParticipantsForActivity(
                MyPuckMod.Lobby.LobbyKind.SkeeballDuel, _players.Keys);

            _state               = GlobalState.Running;
            _roundEndAbs         = Time.time + DurationSeconds;
            // Schedule first throttled broadcast just past now so the
            // direct BroadcastHud below doesn't double-fire next tick.
            _nextHudBroadcastAbs = Time.time + HudBroadcastInterval;

            // PvP turn rotation — only spun up for multi-player PvP.
            // Solo + Co-op leave the list empty; IsTurnBasedRound gates
            // every code path that reads turn state, so empty list is
            // safe.  First turn assigned to the first participant in
            // insertion order (deterministic across hosts).
            _turnOrder.Clear();
            _currentTurnIdx = 0;
            _turnEndAbs     = 0f;
            if (_mode == SkeeballGameMode.PvP && _players.Count > 1)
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
                opener = "Skeeball practice. " + Mathf.RoundToInt(DurationSeconds)
                       + "s. Aim for the green zone!";
            }
            else if (_mode == SkeeballGameMode.CoOp)
            {
                opener = "Skeeball CO-OP. " + Mathf.RoundToInt(DurationSeconds)
                       + "s. Combined team score — go!";
            }
            else
            {
                string firstName = _players[_turnOrder[0]].Name;
                opener = "Skeeball PvP. " + Mathf.RoundToInt(DurationSeconds)
                       + "s. " + Mathf.RoundToInt(TurnSeconds) + "s per turn. "
                       + firstName + " throws first.";
            }
            Announce(opener);
            BroadcastHud(Time.time);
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

        public static void OnClientDisconnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            if (!_players.TryGetValue(clientId, out var leaving)) return;
            string leavingName = leaving.Name;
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
            Announce(leavingName + " disconnected.");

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
        /// </summary>
        public static void OnPuckHit(Puck puck, int points)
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
            // don't consume cooldown, HUD-flash the offender.
            if (!LastTouchGate.Passes(puck, ownerId, MyPuckMod.Lobby.LobbyKind.SkeeballDuel))
            {
                entry.RetryFlashUntilAbs = Time.time + ScoreFlashSec;
                _nextHudBroadcastAbs = 0f;
                Debug.Log("[OWP] SkeeballDuel hit voided by LastTouchGate — owner " + ownerId
                          + " last touched the puck outside the queue.");
                return;
            }

            // PvP gate: only the active turn's player can score.  Off-turn
            // pucks still trigger the zone (we can't prevent throws) but
            // they're silently dropped — keeps the rotation honest and
            // prevents a non-active player from racking up points while
            // waiting their turn.
            if (IsTurnBasedRound && _turnOrder.Count > 0
                && _turnOrder[_currentTurnIdx] != ownerId)
            {
                Debug.Log("[OWP] SkeeballDuel hit ignored — owner " + ownerId
                          + " isn't the active turn player ("
                          + _turnOrder[_currentTurnIdx] + ").");
                return;
            }

            // Per-player cooldown: if this player just scored, drop the
            // re-entry quietly (no log spam — it's expected).  Keyed by
            // player rather than puck so /owp_spawn can't be used to
            // chain hits past the cooldown by alternating fresh pucks.
            float now = Time.time;
            if (_playerCooldownUntil.TryGetValue(ownerId, out var until) && now < until) return;
            _playerCooldownUntil[ownerId] = now + PlayerCooldownSec;

            entry.Score             += points;
            entry.LastScoreEarned    = points;
            entry.ScoreFlashUntilAbs = now + ScoreFlashSec;
            Debug.Log("[OWP] SkeeballDuel +" + points + " to " + entry.Name
                      + " (now " + entry.Score + ")");
            // Force an immediate HUD push so the scorer sees the flash on
            // the same frame the puck enters the zone instead of waiting
            // up to HudBroadcastInterval (~250 ms) for the next throttle.
            _nextHudBroadcastAbs = 0f;

            // PvP turn rotation: scoring ends the turn early.  Rewards
            // accurate throws with more turns in the round (a slow
            // thrower burns the full 10s; a fast scorer cycles in
            // seconds).  The per-player cooldown above stops the same
            // hit from cycling turns multiple times via re-fired
            // OnTriggerEnter callbacks.
            if (IsTurnBasedRound) AdvanceTurn(now);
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

                if (now >= _roundEndAbs)
                {
                    EndRound();
                    return;
                }

                // PvP shot-clock expiry — turn rolls over even if the
                // active player hasn't scored.  Force-pushes the HUD
                // so the new turn indicator lands the same frame.
                if (IsTurnBasedRound && now >= _turnEndAbs)
                    AdvanceTurn(now);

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

        // Roll the PvP rotation forward.  Resets the shot clock and
        // forces an immediate HUD push so the new turn indicator lands
        // the same tick.  No-op for empty / single-entry orders (which
        // shouldn't happen in PvP mode, but defended against because
        // OnClientDisconnect can drain the list).
        private static void AdvanceTurn(float now)
        {
            if (_turnOrder.Count <= 0) return;
            _currentTurnIdx = (_currentTurnIdx + 1) % _turnOrder.Count;
            _turnEndAbs     = now + TurnSeconds;
            _nextHudBroadcastAbs = 0f;
        }

        private static void TeleportParticipants()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null) continue;
                ActivityTeleporter.TeleportTo(p, ActivityKind.Skeeball);
            }
        }

        /// <summary>
        /// Round timer hit zero — announce the leaderboard, enter the
        /// results-linger phase, then FinalizeDuel takes over when the
        /// linger expires.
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
            else if (_mode == SkeeballGameMode.CoOp)
            {
                // Co-op: one number, every contribution called out, no
                // winner / loser framing.  Mirrors the "team's best run"
                // feel the user described — the round is a collaborative
                // score chase, not a duel.
                int total = 0;
                foreach (var e in sorted) total += e.Score;
                Announce("─── Skeeball Co-op Results ───");
                Announce("TEAM TOTAL: " + total);
                foreach (var e in sorted)
                    Announce("• " + e.Name + ": " + e.Score);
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

            // Record everyone's final score to the server-side PB file.
            // PvP keeps each player's individual score; CoOp stores the
            // team total against every participant so they all share the
            // best team round they were part of.
            try
            {
                int coopTotal = 0;
                if (_mode == SkeeballGameMode.CoOp)
                    foreach (var e in sorted) coopTotal += e.Score;
                foreach (var e in sorted)
                {
                    int recordedScore = (_mode == SkeeballGameMode.CoOp) ? coopTotal : e.Score;
                    Net.PlayerRecords.UpdateSkeeball(e.ClientId, _mode, recordedScore);
                }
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
        /// participant + cooldown tables, and returns the state machine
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

            // Drop the activity-kind mark on any pucks still tracked
            // for skeeball.  The lock itself stays (the puck's
            // colliders are still ignored vs every body) — the
            // participant's puck will respawn fresh on the next
            // /owp_spawn, which is the cleanest way to restore
            // body-puck collisions without per-pair restoration.
            PuckPlayerCollisionLock.ClearForKind(MyPuckMod.Lobby.LobbyKind.SkeeballDuel);

            _players.Clear();
            _playerCooldownUntil.Clear();
            _turnOrder.Clear();
            _currentTurnIdx       = 0;
            _turnEndAbs           = 0f;
            _mode                 = SkeeballGameMode.PvP;   // default for the next round's chat-cmd path
            _state                = GlobalState.Idle;
            _roundEndAbs          = 0f;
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
            Vector3 center = ActivityTeleports.Skeeball_Body;
            float sqLimit = OutOfAreaDistance * OutOfAreaDistance;
            int resolvable = 0;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                Vector3 pos = p.PlayerBody.transform.position;
                float dx = pos.x - center.x;
                float dz = pos.z - center.z;
                if (dx * dx + dz * dz <= sqLimit) return false;
            }
            return resolvable > 0;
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
            // Right-hand time slot.  Running shows the round timer
            // (FormatTime → MM:SS).  PvP overlays the per-turn shot
            // clock so the active player always knows what they're
            // working with; co-op / solo / ending fall through to the
            // round clock or the FINAL marker.
            string timeText;
            if (_state == GlobalState.Running)
            {
                if (IsTurnBasedRound)
                {
                    int turnSecs = Mathf.CeilToInt(Mathf.Max(0f, _turnEndAbs - now));
                    int roundSecs = Mathf.CeilToInt(Mathf.Max(0f, _roundEndAbs - now));
                    timeText = turnSecs + "s · " + FormatTime(roundSecs);
                }
                else
                {
                    timeText = FormatTime(Mathf.Max(0f, _roundEndAbs - now));
                }
            }
            else
            {
                // Match the darts + curling ending label so all three
                // games' results banner reads identically: "FINAL · Xs"
                // with the countdown to teardown.
                int secs = Mathf.CeilToInt(Mathf.Max(0f, _resultsEndAbs - now));
                timeText = "FINAL · " + secs + "s";
            }

            foreach (var entry in _players.Values)
            {
                string phase = BuildPhase(entry, leader, multi);
                try { OpenWorldNetworkSync.SendScoreActivityToClient(entry.ClientId, phase, timeText); }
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
        //   multi Co-op + running       → "<cyan>TEAM 7300</cyan> · YOU 1500 · Alice 5000 · Bob 800"
        //   multi Co-op + ending        → "<cyan>TEAM FINAL 7300</cyan> · YOU 1500 · ..."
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

            // ── Co-op branch (multi) ─────────────────────────────────
            // Everyone collaborates; HUD leads with the team total so
            // it's the headline number, then lists individual
            // contributions for context.
            if (_mode == SkeeballGameMode.CoOp)
            {
                int teamTotal = 0;
                foreach (var e in _players.Values) teamTotal += e.Score;
                string head = ending
                    ? "<color=#33CCFF>TEAM FINAL " + teamTotal + "</color>"
                    : "<color=#33CCFF>TEAM " + teamTotal + "</color>";
                // Per-player breakdown — viewer's own slot in green
                // (with optional score-flash), others plain.
                var parts = new List<string>(_players.Count);
                foreach (var e in _players.Values)
                {
                    if (e == self)
                    {
                        if (!ending && now < self.ScoreFlashUntilAbs && self.LastScoreEarned > 0)
                            parts.Add("<color=#33FF66>YOU +" + self.LastScoreEarned + " → " + score + "</color>");
                        else
                            parts.Add("<color=#33FF66>YOU " + score + "</color>");
                    }
                    else
                    {
                        parts.Add(e.Name + " " + e.Score);
                    }
                }
                return head + " · " + string.Join(" · ", parts);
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

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int total = Mathf.CeilToInt(seconds);
            int mm = total / 60;
            int ss = total % 60;
            return mm.ToString("D2") + ":" + ss.ToString("D2");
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
    }
}
