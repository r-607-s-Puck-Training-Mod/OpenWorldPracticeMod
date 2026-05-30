using System;
using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Single-instance server-side time-trial controller.  Drives the
    /// open-world time-trial course (CheckPoint mid, FinishLine end):
    ///
    ///   1. <see cref="Start"/> teleports the participant(s) to their
    ///      start slots, spawns each a fresh puck, blocks further puck
    ///      spawn, and enters the Countdown state with a 10..1-GO HUD
    ///      push.
    ///   2. At GO! the freeze releases and every participant's personal
    ///      timer starts.  Each must:
    ///        - cross CheckPoint with BOTH their body AND puck.
    ///        - cross FinishLine with BOTH their body AND puck.
    ///      Losing the puck mid-course is NOT a DNF — the run just
    ///      can't finish until the puck makes it through each gate.
    ///   3. DNF triggers: 5-minute total timeout, or client disconnect.
    ///   4. When every participant is Finished or DNF, the trial ends
    ///      with an announcement of placings + best times, and
    ///      puck-spawn is unblocked.
    ///
    /// HUD: per-participant, pushed via the Activity score-display CMM
    /// throttled to ~4 Hz.  Countdown shows "10 / 9 / ... / 1 / GO!" in
    /// the phase slot and "GET READY" in the time slot; running shows
    /// the per-player objective in the phase slot and MM:SS.mmm in the
    /// time slot.
    /// </summary>
    /// <summary>
    /// Time-trial rule sets.  Picked at launch via the lobby's mode
    /// modal.
    /// </summary>
    public enum TimeTrialMode
    {
        /// Default rules — puck spawning allowed (with a 5s penalty
        /// per spawn).  Losing the puck is recoverable.
        Normal = 0,
        /// Hard rules — puck spawning BLOCKED for the duration of
        /// the trial.  If you lose your puck off the course, you have
        /// to skate over and physically retrieve it.  No reset.
        Hard   = 1,
    }

    public static class TimeTrial
    {
        public const float DNFTimeoutSeconds  = 300f;   // 5-minute total cap
        // Countdown is 10 numbers (10, 9, ..., 1) at 1 sec each.  The
        // "GO!" text is shown AFTER the transition to Running for
        // GoDisplaySeconds so it coincides EXACTLY with the unfreeze /
        // timer start — previous design held GO! in the Countdown HUD
        // for an extra second while players were still frozen, which
        // felt like a 1-second lag between "GO!" and being able to move.
        public const float CountdownSeconds   = 10f;
        public const float GoDisplaySeconds   = 1f;
        public const int   MaxPlayers         = 4;
        // Puck-too-far penalty: if a participant's body and puck drift
        // further than this apart during a run, add PenaltySeconds and
        // teleport the puck back to the player.  Cooldown stops the
        // penalty from re-firing every server tick.
        public const float MaxPuckDistance     = 40f;
        public const float PenaltySeconds      = 10f;
        // Penalty added every time a participant spawns a fresh puck
        // mid-run (via the puck-spawn key → SpawnInFront).  Players can
        // re-spawn freely now that SpawnBlocked is no longer set; the
        // penalty exists so it's a deliberate cost, not a free reset.
        public const float SpawnPenaltySeconds = 5f;
        private const float PenaltyCooldownSec = 3f;
        // How long the red "Wrong way!" HUD warning sticks before
        // auto-clearing — so a player who turns around and skates away
        // doesn't have to actually re-cross the checkpoint trigger for
        // the warning to disappear.
        private const float WrongWayAutoClearSec = 4f;
        // How long the orange "+10s penalty!" HUD flash stays up after a
        // puck-too-far hit.  Long enough to register, short enough that
        // the normal objective is back before the next interesting moment.
        private const float PenaltyFlashSec      = 2.5f;
        // How long the green "FINISHED 00:48" / DNF results screen sticks
        // around on each participant's HUD after a natural completion,
        // before the trial actually tears down.  Cancel / ForceCancel skip
        // the linger and tear down immediately.
        private const float ResultsLingerSec     = 10f;
        // Auto-cancel: when every still-racing participant has been
        // outside the AreaRegistry "TIME TRIAL" area for this many
        // consecutive seconds, force-cancel the trial.  The boundary
        // matches the idle-state location label the HUD already shows
        // — a player who can see "CAVE" / "SPAWN" / etc. on their HUD
        // has definitionally left the course area.  Reset the moment
        // anyone returns; finished / DNF / not-started entries are
        // skipped so a finisher wandering off doesn't strand the
        // still-racing players.
        public const float OutOfAreaGracePeriod  = 15f;
        // The start slots sit outside the "TIME TRIAL" area, so racers
        // are technically out-of-area the moment GO! fires.  Skip the
        // out-of-area cancel check entirely for this long after the
        // Running state begins, giving everyone time to skate into the
        // zone before the cancel timer can even arm.
        private const float StartupGracePeriod   = 15f;
        // AreaRegistry display name for the TimeTrial area — output of
        // AreaRegistry.FormatAreaName("TimeTrialAI").  Used by the
        // out-of-area auto-cancel check.  Keep in sync with the
        // AreaIndicators prefab's child name.
        private const string TimeTrialAreaName   = "TIME TRIAL";
        // Spawn facing for time-trial slots, derived from a body→blade
        // sample taken at slot B (Body (-126.201, 0.054, -76.223) →
        // Blade (-128.879, 1.480, -77.445)).  All slots line up with
        // the same first checkpoint, so the one rotation works for
        // everyone.
        private static readonly Quaternion TimeTrialFacingRot =
            Quaternion.LookRotation(new Vector3(-2.678f, 0f, -1.222f));
        // HUD broadcast cadence — pushing per-frame floods CMM and
        // makes the time label tear-y on remote clients.  Once every
        // ~250 ms still feels live without spamming.
        private const float HudBroadcastInterval = 0.25f;

        private enum GlobalState { Idle, Countdown, Running, Ending }
        private static GlobalState _state = GlobalState.Idle;
        // Rule set for the CURRENT trial.  Hard mode blocks puck
        // spawning via PerPlayerConfigManager.SpawnBlocked for the
        // duration; cleared in FinalizeTrial.
        private static TimeTrialMode _mode = TimeTrialMode.Normal;

        private enum PlayerState
        {
            NotStarted,    // waiting to cross QueueArea
            InProgress,    // crossed QueueArea, hasn't hit CheckPoint
            HitCheckpoint, // CheckPoint hit, racing to finish
            Finished,      // crossed FinishLine with puck + CheckPoint
            DNF,           // failed (timeout / lost puck / disconnect)
        }

        private class Entry
        {
            public ulong  ClientId;
            public string Name;
            public PlayerState State;
            public float StartTimeAbs;   // Time.time when they crossed QueueArea
            public float FinishTimeAbs;  // Time.time when they crossed FinishLine
            public string DNFReason;

            // Per-gate, per-body crossings.  Completion now requires
            // BOTH the player body AND their puck to cross each gate
            // (checkpoint + finish).  Losing the puck is no longer a
            // DNF — you just can't finish until the puck makes it too.
            public bool BodyCrossedCheckpoint;
            public bool PuckCrossedCheckpoint;
            public bool BodyCrossedFinish;
            public bool PuckCrossedFinish;

            // True while the player has crossed the finish line without
            // hitting the checkpoint first — flips the HUD phase title to
            // a red "Wrong way!" warning.  Cleared either when they hit
            // the checkpoint, or after WrongWayAutoClearSec elapses (a
            // player who just turns around and skates off shouldn't have
            // to physically re-cross a trigger to clear the warning).
            public bool WrongWay;
            public float WrongWaySetAtAbs;

            // Wall-clock the last puck-too-far penalty fired, to avoid
            // stacking +10s penalties every server tick while the puck is
            // out of range.  Zero = never penalised.
            public float LastPenaltyAbs;
            // While this is in the future, the HUD phase shows the
            // orange "+Ns penalty!" flash instead of the normal
            // objective.  Set by ApplyPuckPenalties / OnParticipantPuckSpawn.
            public float PenaltyFlashUntilAbs;
            // Seconds the last penalty added — drives the HUD flash text
            // so puck-too-far (+10) and spawn (+5) read accurately.
            public float LastPenaltyAmount;

            public bool CheckpointPassed => BodyCrossedCheckpoint && PuckCrossedCheckpoint;
            // Finish requires only the body — the puck no longer has to
            // cross the finish line (it might be 40 m away and still
            // legal).  Checkpoint still needs both, so players can't
            // skip the puck-handling segment by sending the body alone.
            public bool FinishPassed     => BodyCrossedFinish;

            public float Elapsed(float now)
            {
                if (State == PlayerState.NotStarted) return 0f;
                if (State == PlayerState.Finished) return FinishTimeAbs - StartTimeAbs;
                if (State == PlayerState.DNF)
                {
                    // For DNF, show however long they were running (or 0 if they never started).
                    return StartTimeAbs > 0f ? Mathf.Max(0f, now - StartTimeAbs) : 0f;
                }
                return Mathf.Max(0f, now - StartTimeAbs);
            }

            public bool IsDone => State == PlayerState.Finished || State == PlayerState.DNF;
        }

        private static readonly Dictionary<ulong, Entry> _players = new Dictionary<ulong, Entry>();
        private static float _countdownEndAbs;   // Time.time when countdown ends
        private static float _trialEndAbs;       // Time.time when 5-min DNF timeout fires
        private static float _runningStartedAtAbs; // Time.time at the GO! → Running transition
        private static float _resultsEndAbs;     // Time.time when the post-finish results linger ends
        private static float _nextHudBroadcastAbs;
        // Wall-clock at which the trial auto-cancels because every
        // still-racing participant has been outside the AreaRegistry
        // "TIME TRIAL" area continuously.  0 when at least one racer
        // is in-area (or we're not in Running) — checking >0 is the
        // "warning visible" flag the HUD reads.  Cleared in
        // FinalizeTrial so a fresh trial starts clean.
        private static float _outOfAreaCancelAtAbs;

        public static bool IsActive       => _state != GlobalState.Idle;
        public static bool IsParticipant(ulong clientId) => _players.ContainsKey(clientId);

        /// <summary>
        /// Lobby-panel LIVE-card data for a running time trial.  Returns
        /// false when Idle.  <paramref name="scoreText"/> is a short
        /// per-racer line ("Alice 00:45 · Bob DNF"); names are the
        /// participants; mode is the TimeTrialMode byte.  Elapsed counts
        /// from the GO! → Running transition (0 during the countdown).
        /// </summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec,
            out System.Collections.Generic.List<string> names, out string scoreText)
        {
            mode = (byte)_mode; elapsedSec = 0; names = null; scoreText = null;
            if (_state == GlobalState.Idle) return false;
            float now = Time.time;
            elapsedSec = _runningStartedAtAbs > 0f
                ? Mathf.Max(0, Mathf.FloorToInt(now - _runningStartedAtAbs)) : 0;
            names = new System.Collections.Generic.List<string>(_players.Count);
            var parts = new System.Collections.Generic.List<string>(_players.Count);
            foreach (var e in _players.Values)
            {
                names.Add(e.Name);
                string status;
                if (e.State == PlayerState.DNF)              status = "DNF";
                else if (e.State == PlayerState.NotStarted)  status = "--:--";
                else
                {
                    int t = Mathf.Max(0, Mathf.FloorToInt(e.Elapsed(now)));
                    status = (t / 60).ToString("D2") + ":" + (t % 60).ToString("D2");
                    // "DONE" suffix marks a finished racer (their clock is
                    // frozen).  Plain ASCII — the lobby card font's glyph
                    // coverage for symbols like ✓ isn't guaranteed.
                    if (e.State == PlayerState.Finished) status += " DONE";
                }
                parts.Add(e.Name + " " + status);
            }
            scoreText = string.Join(" · ", parts);
            return true;
        }

        /// <summary>
        /// Puck-shield collector: while the trial is in Countdown or
        /// Running, add every still-racing participant so their puck is
        /// made untouchable by other players' bodies + sticks (see
        /// <see cref="TimeTrialPuckShield"/>).  Finished / DNF runners
        /// are skipped — their run is over and there's nothing to
        /// protect.  Unlike the turn-immunity collectors used by the
        /// turn-based activities, this protects the PUCK only — racers
        /// can still bump into each other physically.
        /// </summary>
        public static void CollectProtectedRunners(System.Collections.Generic.HashSet<ulong> set)
        {
            if (set == null) return;
            if (_state != GlobalState.Countdown && _state != GlobalState.Running) return;
            foreach (var kvp in _players)
            {
                if (kvp.Value == null || kvp.Value.IsDone) continue;
                set.Add(kvp.Key);
            }
        }

        // ── Public API ──────────────────────────────────────────────

        /// <summary>
        /// Server-side: start a time trial for the listed participants
        /// (1–4 players).  Refuses if a trial is already in flight, no
        /// participants, or the QueueArea isn't spawned.
        /// </summary>
        public static void Start(IList<ulong> participantIds, TimeTrialMode mode = TimeTrialMode.Normal)
        {
            if (!NetworkRoles.IsServer) return;
            _mode = mode;
            Debug.Log("[OWP] TimeTrial.Start — participants=" + (participantIds?.Count ?? 0)
                      + " state=" + _state
                      + " queueGate=" + (PuckAttackBehaviour.QueueAreaServerObj != null)
                      + " checkpointGate=" + (PuckAttackBehaviour.CheckPointServerObj != null)
                      + " finishGate=" + (PuckAttackBehaviour.FinishLineServerObj != null));

            if (_state != GlobalState.Idle)
            {
                if (participantIds != null)
                    foreach (var id in participantIds) Feedback(id, "A time trial is already running.");
                return;
            }
            if (participantIds == null || participantIds.Count == 0)
            {
                Debug.LogWarning("[OWP] TimeTrial.Start — empty participant list.");
                return;
            }
            // Identify which gate is missing so the player can act on it
            // (typical fix: /worldreturn to respawn the open world).
            string missing = null;
            if (PuckAttackBehaviour.QueueAreaServerObj  == null) missing = "Start Lobby";
            else if (PuckAttackBehaviour.CheckPointServerObj == null) missing = "Checkpoint";
            else if (PuckAttackBehaviour.FinishLineServerObj == null) missing = "Finish Line";
            if (missing != null)
            {
                foreach (var id in participantIds)
                    Feedback(id, "Time trial gate '" + missing + "' isn't spawned. /worldreturn first.");
                Debug.LogWarning("[OWP] TimeTrial.Start aborted — missing gate '" + missing + "'.");
                return;
            }

            // Build participant entries.  Cap at MaxPlayers; ignore
            // duplicates + unresolvable ids.
            _players.Clear();
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            foreach (var id in participantIds)
            {
                if (_players.ContainsKey(id)) continue;
                if (_players.Count >= MaxPlayers) break;
                Player p = pm?.GetPlayerByClientId(id);
                if (p == null)
                {
                    Debug.LogWarning("[OWP] TimeTrial.Start — PlayerManager has no player for clientId " + id + ".");
                    continue;
                }
                _players[id] = new Entry
                {
                    ClientId = id,
                    Name = p.Username != null ? p.Username.Value.ToString() : "Player",
                    State = PlayerState.NotStarted,
                };
            }
            if (_players.Count == 0)
            {
                foreach (var id in participantIds)
                    Feedback(id, "Couldn't resolve any participants. Try again.");
                Debug.LogWarning("[OWP] TimeTrial.Start aborted — no resolvable players from "
                                 + participantIds.Count + " ids.");
                return;
            }

            // Teleport each participant to their start slot and spawn
            // them a fresh puck.  Puck spawning stays UNBLOCKED for the
            // rest of the trial — losing a puck isn't a DNF, the player
            // can spawn a new one at a 5s penalty (applied via
            // OnParticipantPuckSpawn when SpawnInFront fires).
            TeleportParticipantsToStart();

            // Apply the faceoff-style freeze ONCE — the game handles
            // the rest until we unfreeze at "GO!".  Constraints leave
            // Y-position and Y-rotation free, so players settle onto
            // the ice from the teleport lift and can still turn to
            // line up their shot — they just can't skate.
            FreezeParticipantsForCountdown();

            _state = GlobalState.Countdown;
            _countdownEndAbs       = Time.time + CountdownSeconds;
            _trialEndAbs           = 0f;        // set when Running starts
            _nextHudBroadcastAbs   = 0f;        // force first-frame broadcast

            // HARD mode: block puck spawning for the duration of the
            // trial.  If a player loses their puck off the course they
            // have to skate over and retrieve it — no /owp_spawn reset.
            // Cleared in FinalizeTrial regardless of mode (safe — Normal
            // mode never sets it, so clearing it is a no-op there).
            if (_mode == TimeTrialMode.Hard)
            {
                var blockedIds = new List<ulong>();
                foreach (var kv in _players) blockedIds.Add(kv.Key);
                PerPlayerConfigManager.SetSpawnBlockedFor(MyPuckMod.Lobby.LobbyKind.TimeTrial, blockedIds);
            }

            // Set the active-activity bit so the lobby UI shows a
            // "TIME TRIAL IN PROGRESS — CANCEL" row.  Other plots stay
            // interactive; any new same-kind launch queues server-side.
            try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.TimeTrial, true); } catch { }

            string opener = _mode == TimeTrialMode.Hard
                ? "Time Trial. HARD mode, no puck respawn. Get ready!"
                : "Time Trial. Get ready!";
            Announce(opener);
            BroadcastHud(Time.time);            // push initial "3" frame
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle)
            {
                Feedback(callerId, "No time trial running.");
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

            Announce("Time trial cancelled.");
            // Announce only reaches participants — make sure a non-
            // participant admin caller also sees confirmation.
            if (!isParticipant) Feedback(callerId, "Time trial cancelled.");
            FinalizeTrial();
        }

        /// <summary>
        /// Force-cancel from server-side teardown paths (open-world
        /// despawn, scene reload).  Skips the participant / admin
        /// check that Cancel uses.
        /// </summary>
        public static void ForceCancel()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            Announce("Time trial cancelled (world teardown).");
            FinalizeTrial();
        }

        public static void OnClientDisconnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.IsDone) return;

            entry.State = PlayerState.DNF;
            entry.DNFReason = "disconnected";
            CheckAllDone();
        }

        // ── Trigger hooks (server-side, from TimeTrialTrigger) ──────

        /// <summary>
        /// Fired when a participant LEAVES the queue area.  Kept for
        /// backwards compatibility with the QueueArea gate prefab —
        /// timers now start at GO! (see <see cref="Update_Server"/>),
        /// so this is a no-op unless an entry is still NotStarted
        /// (shouldn't happen once countdown ends, but treated as a
        /// late safety net).
        /// </summary>
        public static void OnTrigger_QueueAreaExit(ulong clientId)
        {
            if (_state != GlobalState.Running) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.State != PlayerState.NotStarted) return;
            entry.State = PlayerState.InProgress;
            entry.StartTimeAbs = Time.time;
        }

        /// <summary>
        /// Hook fired by <see cref="PerPlayerConfigManager.SpawnInFront"/>
        /// after a successful puck spawn.  If the player is a Running
        /// trial participant, charge <see cref="SpawnPenaltySeconds"/>
        /// to their elapsed time and flash the HUD.  No-op outside an
        /// active trial or for non-participants — safe to call
        /// unconditionally from the spawn path.
        /// </summary>
        public static void OnParticipantPuckSpawn(Player player)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != GlobalState.Running) return;
            if (player == null) return;
            if (!_players.TryGetValue(player.OwnerClientId, out var entry)) return;
            if (entry.IsDone) return;
            // Pre-timer entries (NotStarted) shouldn't be possible once
            // _state == Running, but guard anyway — no point penalising
            // a clock that hasn't started.
            if (entry.State == PlayerState.NotStarted) return;

            entry.StartTimeAbs        -= SpawnPenaltySeconds;
            entry.PenaltyFlashUntilAbs = Time.time + PenaltyFlashSec;
            entry.LastPenaltyAmount    = SpawnPenaltySeconds;
        }

        public static void OnTrigger_CheckPoint(ulong clientId, TriggerBodyKind kind)
        {
            if (_state != GlobalState.Running) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.IsDone) return;
            // Pre-start crossings are ignored — must skate out of queue first.
            if (entry.State == PlayerState.NotStarted) return;

            bool wasPassed = entry.CheckpointPassed;
            if (kind == TriggerBodyKind.Player) entry.BodyCrossedCheckpoint = true;
            else                                 entry.PuckCrossedCheckpoint = true;

            if (!wasPassed && entry.CheckpointPassed)
            {
                entry.State = PlayerState.HitCheckpoint;
                // Clear any prior "Wrong way!" HUD warning — they've
                // corrected course.
                entry.WrongWay = false;
            }
        }

        public static void OnTrigger_FinishLine(ulong clientId, TriggerBodyKind kind)
        {
            if (_state != GlobalState.Running) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.IsDone) return;
            if (entry.State == PlayerState.NotStarted) return;

            if (kind == TriggerBodyKind.Player) entry.BodyCrossedFinish = true;
            else                                 entry.PuckCrossedFinish = true;

            // Finish requires: checkpoint passed (still body+puck) AND
            // BODY crossing the finish line (puck no longer required).
            // Puck-only crossings of the finish are ignored entirely —
            // they don't finish, and they don't trigger wrong-way.
            if (kind != TriggerBodyKind.Player) return;

            if (entry.FinishPassed && entry.CheckpointPassed && entry.State != PlayerState.Finished)
            {
                entry.State = PlayerState.Finished;
                entry.FinishTimeAbs = Time.time;
                Announce(entry.Name + " finished in " + FormatTime(entry.Elapsed(Time.time)) + ".");
                // ERROR (not warning): see SkeeballDuel — server-side PB
                // writes are the only persistence.  Surface failures loudly.
                try { Net.PlayerRecords.UpdateTimeTrial(entry.ClientId, _mode, entry.Elapsed(Time.time)); }
                catch (System.Exception ex) { Debug.LogError("[OWP] PlayerRecords.UpdateTimeTrial failed — PB not persisted: " + ex); }
                CheckAllDone();
            }
            else if (!entry.CheckpointPassed)
            {
                // Body crossed the finish without hitting the checkpoint
                // — flip the HUD into the red "Wrong way!" state.  Cleared
                // once they hit the checkpoint OR after WrongWayAutoClearSec
                // (in case they just turn around and skate off without
                // physically re-crossing any trigger).
                entry.WrongWay = true;
                entry.WrongWaySetAtAbs = Time.time;
            }
        }

        // ── Update loop ─────────────────────────────────────────────

        /// <summary>
        /// Called from PuckAttackBehaviour.Update on the server every
        /// frame.  Handles the countdown freeze, the countdown→running
        /// transition, the 5-minute DNF cap, and HUD broadcasts.
        /// </summary>
        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            float now = Time.time;

            if (_state == GlobalState.Countdown)
            {
                if (now >= _countdownEndAbs)
                {
                    // Release the faceoff freeze and start every
                    // participant's personal timer the same tick we
                    // flip to Running — timer begins at GO!, no
                    // intermediate skate-out phase.
                    UnfreezeParticipants();
                    foreach (var entry in _players.Values)
                    {
                        if (entry.State != PlayerState.NotStarted) continue;
                        entry.State        = PlayerState.InProgress;
                        entry.StartTimeAbs = now;
                    }
                    _state = GlobalState.Running;
                    _trialEndAbs        = now + DNFTimeoutSeconds;
                    _runningStartedAtAbs = now;
                    // Force-broadcast the GO! frame so the HUD doesn't
                    // sit on the last "1" for up to one throttle window
                    // (250 ms) before swapping in.  Matches the
                    // force-broadcast pattern used by every other
                    // edge-trigger in this file (out-of-area arm/clear,
                    // Ending entry).
                    _nextHudBroadcastAbs = 0f;
                    Debug.Log("[OWP] TimeTrial state → Running (countdown finished). "
                              + "Timers started; head for the checkpoint.");
                }
                BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.Running)
            {
                // Auto-clear stale "Wrong way!" warnings before any
                // other Running-state work, so the HUD reflects the
                // expiry the same tick.
                foreach (var entry in _players.Values)
                {
                    if (entry.WrongWay && now - entry.WrongWaySetAtAbs > WrongWayAutoClearSec)
                        entry.WrongWay = false;
                }

                // Out-of-area auto-cancel.  If every still-racing
                // participant has wandered outside the AreaRegistry
                // "TIME TRIAL" area, start the grace timer; reset the
                // moment any racer returns.  Force an immediate HUD
                // push on both edges so the RETURN! warning appears /
                // clears without the ~250ms broadcast throttle.
                //
                // Suppress entirely during the startup grace window —
                // the start slots are outside the TIME TRIAL area, so
                // without this every trial would arm the cancel timer
                // the instant GO! fires.
                bool inStartupGrace = now - _runningStartedAtAbs < StartupGracePeriod;
                if (!inStartupGrace && AllRacersOutOfArea())
                {
                    if (_outOfAreaCancelAtAbs <= 0f)
                    {
                        _outOfAreaCancelAtAbs = now + OutOfAreaGracePeriod;
                        _nextHudBroadcastAbs  = 0f;
                    }
                    else if (now >= _outOfAreaCancelAtAbs)
                    {
                        Announce("Time trial cancelled. Everyone left the course area.");
                        FinalizeTrial();
                        return;
                    }
                }
                else if (_outOfAreaCancelAtAbs > 0f)
                {
                    // Either someone re-entered the area, or we're still
                    // inside the startup grace window — either way the
                    // cancel timer needs to clear and the HUD needs a
                    // forced push to drop the RETURN! warning.
                    _outOfAreaCancelAtAbs = 0f;
                    _nextHudBroadcastAbs  = 0f;
                }

                // Puck-too-far penalty: +10s and a puck warp-back for
                // anyone whose puck has drifted out of MaxPuckDistance
                // mid-run.  Cooldown stops the same drift from
                // re-firing every tick.
                ApplyPuckPenalties(now);

                // 5-minute DNF cap — anyone still not Done flips to DNF.
                // Losing the puck itself is NOT a DNF (the penalty
                // above is the only consequence).  Timeout is the only
                // auto-DNF.
                if (now >= _trialEndAbs)
                {
                    bool any = false;
                    foreach (var entry in _players.Values)
                    {
                        if (entry.IsDone) continue;
                        entry.State     = PlayerState.DNF;
                        entry.DNFReason = "5-minute timeout";
                        any = true;
                    }
                    if (any) Announce("Time trial: 5-minute timeout.");
                }

                CheckAllDone();
                if (_state != GlobalState.Idle) BroadcastHudThrottled(now);
                return;
            }

            if (_state == GlobalState.Ending)
            {
                // Results linger: trial is over, HUD keeps showing each
                // participant's "FINISHED 00:48" / "DNF · reason" frame
                // until the linger window ends, then we tear down.
                if (now >= _resultsEndAbs) { FinalizeTrial(); return; }
                BroadcastHudThrottled(now);
            }
        }

        // ── Internals ───────────────────────────────────────────────

        private static void TeleportParticipantsToStart()
        {
            // Four authored start spots — cap is 4 players, one per slot.
            var slotBases = new[]
            {
                ActivityTeleports.TimeTrialsA_Body,
                ActivityTeleports.TimeTrialsB_Body,
                ActivityTeleports.TimeTrialsC_Body,
                ActivityTeleports.TimeTrialsD_Body,
            };

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            int idx = 0;
            foreach (var entry in _players.Values)
            {
                Player p = pm?.GetPlayerByClientId(entry.ClientId);
                if (p == null) { idx++; continue; }
                int slotIdx = Mathf.Min(idx, slotBases.Length - 1);
                Vector3 spot = slotBases[slotIdx];
                // All slots share the same facing — derived from the
                // body→blade sample at slot B.
                TeleportPlayer(p, spot, TimeTrialFacingRot);
                // Fresh puck — initial spawn happens while _state is
                // still Idle (we're between TeleportParticipantsToStart
                // and the assignment to Countdown).  OnParticipantPuckSpawn
                // only penalises during Running, so this initial spawn
                // is free.
                PerPlayerConfigManager.SpawnInFront(p);
                // Player-teleport stick-collision grace on the refreshed puck.
                PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(p), PuckStickGrace.DefaultSeconds);
                idx++;
            }
        }

        // Constraints that mirror the vanilla faceoff freeze: you can
        // still turn (Y rotation free) and gravity still settles you on
        // the ice (Y position free), but you can't skate forward or fall
        // over while the countdown ticks.
        private const RigidbodyConstraints CountdownFreezeConstraints =
              RigidbodyConstraints.FreezePositionX
            | RigidbodyConstraints.FreezePositionZ
            | RigidbodyConstraints.FreezeRotationX
            | RigidbodyConstraints.FreezeRotationZ;

        /// <summary>
        /// Apply a one-shot faceoff-style freeze (via PlayerBody.Server_Freeze)
        /// to every participant.  Released by <see cref="UnfreezeParticipants"/>
        /// when the countdown elapses.
        /// </summary>
        private static void FreezeParticipantsForCountdown()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                InvokeServerFreeze(p.PlayerBody, CountdownFreezeConstraints);
            }
        }

        private static void UnfreezeParticipants()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var entry in _players.Values)
            {
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                InvokeServerUnfreeze(p.PlayerBody);
            }
        }

        // Reflection wrappers match the same defensive pattern as
        // TeleportPlayer above — if a future game update renames or
        // removes Server_Freeze/Unfreeze the trial degrades gracefully
        // (no freeze) instead of crashing the mod on load.
        private static void InvokeServerFreeze(object playerBody, RigidbodyConstraints c)
        {
            if (playerBody == null) return;
            try
            {
                var mi = playerBody.GetType().GetMethod(
                    "Server_Freeze",
                    new[] { typeof(RigidbodyConstraints) });
                if (mi != null) mi.Invoke(playerBody, new object[] { c });
            }
            catch { }
        }

        private static void InvokeServerUnfreeze(object playerBody)
        {
            if (playerBody == null) return;
            try
            {
                var mi = playerBody.GetType().GetMethod("Server_Unfreeze", Type.EmptyTypes);
                if (mi != null) mi.Invoke(playerBody, null);
            }
            catch { }
        }

        /// <summary>
        /// Scan every running participant; if their puck has drifted
        /// further than <see cref="MaxPuckDistance"/> from their body,
        /// add <see cref="PenaltySeconds"/> to their elapsed time and
        /// warp the puck back to them.  Cooldown prevents the same
        /// drift from re-firing each tick.
        /// </summary>
        private static void ApplyPuckPenalties(float now)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var entry in _players.Values)
            {
                if (entry.IsDone) continue;
                // No timer running yet → nothing to penalise.
                if (entry.State == PlayerState.NotStarted) continue;
                if (now - entry.LastPenaltyAbs < PenaltyCooldownSec) continue;

                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                Puck puck = PerPlayerConfigManager.TryGetPuck(p);
                if (puck == null || puck.Rigidbody == null) continue;

                Vector3 bodyPos = p.PlayerBody.transform.position;
                Vector3 puckPos = puck.Rigidbody.position;
                if (Vector3.Distance(bodyPos, puckPos) <= MaxPuckDistance) continue;

                // Shift StartTimeAbs backwards so Elapsed jumps by the
                // penalty — keeps the HUD MM:SS field honest without
                // needing a separate "penalty" accumulator.
                entry.StartTimeAbs        -= PenaltySeconds;
                entry.LastPenaltyAbs       = now;
                entry.PenaltyFlashUntilAbs = now + PenaltyFlashSec;
                entry.LastPenaltyAmount    = PenaltySeconds;

                // Drop the puck just in front of the player so it lands
                // within stick range, not on top of them.
                Vector3 forward = p.PlayerBody.transform.forward;
                forward.y = 0f;
                if (forward.sqrMagnitude < 1e-4f) forward = Vector3.forward;
                else forward.Normalize();
                Vector3 dropPos = bodyPos + forward * 1f + Vector3.up * 0.1f;
                puck.Rigidbody.position        = dropPos;
                puck.Rigidbody.linearVelocity  = Vector3.zero;
                puck.Rigidbody.angularVelocity = Vector3.zero;
            }
        }

        // True when every still-racing participant is closer to some
        // OTHER AreaRegistry entry than to the TimeTrial one — i.e.,
        // they've physically left the course area as the HUD location
        // label would show it.  Finished / DNF / NotStarted entries
        // are skipped so a finisher wandering off doesn't strand the
        // still-racing players.  Players whose Player / PlayerBody
        // can't be resolved this frame are skipped too; returns false
        // when nobody resolves so a transient PlayerManager hiccup or
        // an unpopulated AreaRegistry (prefab missing) doesn't trip
        // the cancel timer.
        private static bool AllRacersOutOfArea()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return false;
            int resolvable = 0;
            foreach (var entry in _players.Values)
            {
                if (entry.IsDone) continue;
                if (entry.State == PlayerState.NotStarted) continue;
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                Vector3 pos = p.PlayerBody.transform.position;
                if (!AreaRegistry.TryFindClosest(pos, out var areaName)) return false;
                if (string.Equals(areaName, TimeTrialAreaName,
                                  System.StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return resolvable > 0;
        }

        private static void TeleportPlayer(Player player, Vector3 pos, Quaternion rot)
        {
            if (player == null || player.PlayerBody == null) return;
            Vector3 lifted = pos + Vector3.up * 1f;
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null) { mi.Invoke(player.PlayerBody, new object[] { lifted, rot }); return; }
            }
            catch { }
            var rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = lifted;
                rb.rotation = rot;
                rb.linearVelocity  = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }

        private static void CheckAllDone()
        {
            if (_state != GlobalState.Running) return;
            foreach (var entry in _players.Values)
                if (!entry.IsDone) return;
            EndTrial();
        }

        /// <summary>
        /// Natural-completion exit: announce the leaderboard, unfreeze,
        /// then enter the Ending state so each participant's HUD keeps
        /// showing their "FINISHED 00:48" / DNF frame for
        /// <see cref="ResultsLingerSec"/> seconds before the actual
        /// teardown.  Cancel paths call <see cref="FinalizeTrial"/>
        /// directly instead — they don't want the results linger.
        /// </summary>
        private static void EndTrial()
        {
            // Build leaderboard: finished (asc by time), then DNF.
            float now = Time.time;
            var finished = new List<Entry>();
            var dnfs     = new List<Entry>();
            foreach (var e in _players.Values)
            {
                if (e.State == PlayerState.Finished) finished.Add(e);
                else dnfs.Add(e);
            }
            finished.Sort((a, b) => a.Elapsed(now).CompareTo(b.Elapsed(now)));

            Announce("─── Time Trial Results ───");
            for (int i = 0; i < finished.Count; i++)
            {
                Announce((i + 1) + ". " + finished[i].Name + ": " + FormatTime(finished[i].Elapsed(now)));
            }
            foreach (var e in dnfs)
            {
                Announce("DNF: " + e.Name + ", " + (e.DNFReason ?? "incomplete"));
            }

            // Unfreeze immediately so the player can move around during
            // the results linger — only the HUD lingers, not the freeze.
            UnfreezeParticipants();

            _state                = GlobalState.Ending;
            _resultsEndAbs        = now + ResultsLingerSec;
            _nextHudBroadcastAbs  = 0f;  // force the first Ending-state broadcast this frame
        }

        /// <summary>
        /// Hard teardown of the trial — clears the per-participant HUD,
        /// drops the spawn block, empties the participant table and
        /// returns the state machine to Idle.  Safe to call from any
        /// state (Idle is a no-op).  Used by Cancel / ForceCancel paths
        /// AND by Update_Server once the results-linger window ends.
        /// </summary>
        private static void FinalizeTrial()
        {
            if (_state == GlobalState.Idle) return;

            // Belt-and-braces unfreeze — Cancel mid-countdown would
            // otherwise leave the participants stuck unable to skate.
            UnfreezeParticipants();

            foreach (var entry in _players.Values)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(entry.ClientId, false, null, 0f); } catch { }
            }

            // Trial fully torn down — clear our active-activity bit so
            // the side panel's RUNNING row disappears for everyone, and
            // release any queued same-kind lobby into its match-ready
            // countdown.
            try { OpenWorldNetworkSync.SetActivityActive(MyPuckMod.Lobby.LobbyKind.TimeTrial, false); } catch { }
            try { MyPuckMod.Lobby.ActivityLobby.OnActivityEnded(MyPuckMod.Lobby.LobbyKind.TimeTrial); } catch { }

            // Release the puck-spawn block (set by Hard mode in Start).
            // Always clear regardless of mode — Clear is idempotent for
            // kinds that never blocked, so this is a free no-op for
            // Normal mode.
            PerPlayerConfigManager.ClearSpawnBlockFor(MyPuckMod.Lobby.LobbyKind.TimeTrial);

            _players.Clear();
            _state                = GlobalState.Idle;
            _mode                 = TimeTrialMode.Normal;
            _resultsEndAbs        = 0f;
            _outOfAreaCancelAtAbs = 0f;
            _runningStartedAtAbs  = 0f;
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
            // PHASE slot — what each participant should be DOING right
            // now (objective), optionally prefixed with leader info
            // when there are 2+ participants.
            //
            // TIME slot — MM:SS second-resolution stopwatch.  Only ticks
            // once the player has crossed out of the queue area (state
            // >= InProgress); before that it shows static "00:00" so
            // they have a clear reference frame.
            Entry leader = ResolveLeader(now);
            bool multi   = _players.Count > 1;

            foreach (var entry in _players.Values)
            {
                string phase;
                string time;

                if (_state == GlobalState.Countdown)
                {
                    // CeilToInt(left) on 10..0 → shows 10, 9, ..., 1
                    // each for exactly 1 sec.  "GO!" intentionally does
                    // NOT appear here — it's shown in the Running
                    // branch below so the visual GO! coincides with the
                    // unfreeze (was previously 1 sec out of sync,
                    // making GO! feel laggy).
                    float left = _countdownEndAbs - now;
                    phase = Mathf.Max(1, Mathf.CeilToInt(left)).ToString();
                    time = "GET READY";
                }
                else if (_state == GlobalState.Running
                         && now - _runningStartedAtAbs < GoDisplaySeconds)
                {
                    // GO! linger window — players are already unfrozen
                    // and timers are ticking (started at the transition
                    // tick).  Keeps the GO! cue visible on the HUD for
                    // a beat while racers push off, then falls through
                    // to the per-player objective.
                    phase = "GO!";
                    time  = BuildTimeForEntry(entry, now);
                }
                else
                {
                    phase = BuildPhaseForEntry(entry, leader, multi);
                    time  = BuildTimeForEntry(entry, now);
                }

                try { OpenWorldNetworkSync.SendScoreActivityToClient(entry.ClientId, phase, time); }
                catch { }
            }
        }

        // Pick the currently-leading entry: highest progression rank
        // (Finished > HitCheckpoint > InProgress > NotStarted > DNF),
        // tie-broken by lowest elapsed time.  Returns null if no
        // participants are in a comparable state (all NotStarted /
        // DNF).
        private static Entry ResolveLeader(float now)
        {
            Entry best = null;
            int  bestRank = int.MinValue;
            float bestTime = float.MaxValue;
            foreach (var e in _players.Values)
            {
                int rank = StateRank(e.State);
                float t  = e.Elapsed(now);
                if (best == null || rank > bestRank
                    || (rank == bestRank && t < bestTime))
                {
                    best = e;
                    bestRank = rank;
                    bestTime = t;
                }
            }
            return best;
        }

        private static int StateRank(PlayerState s)
        {
            switch (s)
            {
                case PlayerState.Finished:      return 4;
                case PlayerState.HitCheckpoint: return 3;
                case PlayerState.InProgress:    return 2;
                case PlayerState.NotStarted:    return 1;
                case PlayerState.DNF:           return 0;
                default:                         return -1;
            }
        }

        // Phase string per entry: objective for self, plus leader
        // name+time when there are 2+ runners.  Priority order
        // (highest → lowest, all "loud" states bypass the leader prefix):
        //   penalty flash (active for ~2.5s after a puck-too-far hit)
        //   wrong-way warning (until checkpoint OR auto-clear)
        //   finished (green + finish time)
        //   normal objective (with leader prefix in multi)
        private static string BuildPhaseForEntry(Entry self, Entry leader, bool multi)
        {
            float now = Time.time;

            // Out-of-area warning takes priority over every other phase
            // text — the trial is seconds from forfeiting, racers need
            // to see the countdown even mid penalty-flash or wrong-way.
            // Skip for done players so a late wander-off doesn't
            // overwrite the "FINISHED 00:48" headline during the
            // results linger.
            if (!self.IsDone && _outOfAreaCancelAtAbs > 0f && _state == GlobalState.Running)
            {
                int secs = Mathf.CeilToInt(_outOfAreaCancelAtAbs - now);
                if (secs < 0) secs = 0;
                return "<color=#FF5252>RETURN TO COURSE · " + secs + "s</color>";
            }

            // Penalty flash takes priority — it just happened, and the
            // MM:SS field jumping back 10s by itself isn't obvious.  Skip
            // for already-done players so a late penalty doesn't overwrite
            // the "FINISHED 00:48" headline during the results linger.
            if (!self.IsDone && now < self.PenaltyFlashUntilAbs)
            {
                int amt = Mathf.RoundToInt(self.LastPenaltyAmount > 0f
                    ? self.LastPenaltyAmount : PenaltySeconds);
                return "<color=#FF9933>+" + amt + "s penalty!</color>";
            }

            // Wrong-way warning is the next-most actionable thing — show
            // it regardless of phase until cleared.  Same red as every
            // other "danger" banner across the HUDs (RETURN TO AREA /
            // LOST / BUST / INVALID).
            if (self.WrongWay && !self.IsDone)
                return "<color=#FF5252>Wrong way!</color>";

            // Finished gets a celebratory green title + the finish time
            // baked in, since the TIME slot alone is easy to miss in the
            // moment.
            if (self.State == PlayerState.Finished)
                return "<color=#33FF66>FINISHED " + FormatTime(self.Elapsed(now)) + "</color>";

            string objective;
            switch (self.State)
            {
                case PlayerState.NotStarted:    objective = "Get to Checkpoint!"; break;
                case PlayerState.InProgress:    objective = "Get to Checkpoint!"; break;
                case PlayerState.HitCheckpoint: objective = "Get to Finish!";     break;
                case PlayerState.DNF:           objective = "DNF · " + (self.DNFReason ?? ""); break;
                default:                         objective = "";                    break;
            }
            if (!multi || leader == null || leader == self) return objective;
            return objective + " · LEADER " + leader.Name + " " + FormatTime(leader.Elapsed(now));
        }

        // Time string per entry: MM:SS.  Shows the personal time
        // (frozen at finish, 00:00 before the first lap-start gate
        // crossing, "DNF" for failures).
        private static string BuildTimeForEntry(Entry entry, float now)
        {
            if (entry.State == PlayerState.DNF) return "DNF";
            return FormatTime(entry.Elapsed(now));
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int total = Mathf.FloorToInt(seconds);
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
