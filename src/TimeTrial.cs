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
    ///      spawn, and enters the Countdown state with a 5..1-GO HUD
    ///      push.
    ///   2. At GO! the freeze releases and every participant's personal
    ///      timer starts.  Each must:
    ///        - cross CheckPoint with BOTH their body AND puck.
    ///        - cross FinishLine with BOTH their body AND puck.
    ///      Losing the puck mid-course is NOT a DNF — the run just
    ///      can't finish until the puck makes it through each gate.
    ///   3. DNF triggers: 3-minute timeout (on penalised elapsed time),
    ///      or client disconnect.
    ///   4. When every participant is Finished or DNF, the trial ends
    ///      with an announcement of placings + best times, and
    ///      puck-spawn is unblocked.
    ///
    /// HUD: per-participant, pushed via the Activity score-display CMM
    /// throttled to ~4 Hz.  Countdown shows "5 / 4 / ... / 1 / GO!" in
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
        // Auto-DNF cap, measured against each racer's PENALISED elapsed
        // time (the MM:SS they actually see), not raw wall-clock — so
        // accrued penalties bring the timeout forward.  3 minutes.
        public const float DNFTimeoutSeconds  = 180f;
        // League Races 2-4 are longer courses with their own caps.
        public const float LeagueRace2DNFTimeoutSeconds = 360f;
        public const float LeagueRace3DNFTimeoutSeconds = 240f;
        public const float LeagueRace4DNFTimeoutSeconds = 300f;
        // Countdown is 5 numbers (5, 4, ..., 1) at 1 sec each.  The
        // "GO!" text is shown AFTER the transition to Running for
        // GoDisplaySeconds so it coincides EXACTLY with the unfreeze /
        // timer start — previous design held GO! in the Countdown HUD
        // for an extra second while players were still frozen, which
        // felt like a 1-second lag between "GO!" and being able to move.
        public const float CountdownSeconds   = 5f;
        public const float GoDisplaySeconds   = 1f;
        public const int   MaxPlayers         = 4;
        // Puck-too-far penalty: if a participant's body and puck drift
        // further than this apart during a run, add PenaltySeconds to
        // their clock — and KEEP adding it every PenaltyCooldownSec for
        // as long as the puck stays out of range.  The puck is NOT warped
        // back: the racer has to go retrieve it (or respawn it at the
        // spawn penalty, Normal mode), which is what stops them smashing
        // it away / leaving it behind and finishing on body alone now
        // that the puck must also cross the finish line.
        public const float MaxPuckDistance     = 15f;
        public const float PenaltySeconds      = 5f;
        // Penalty added every time a participant spawns a fresh puck
        // mid-run (via the puck-spawn key → SpawnInFront).  Players can
        // re-spawn freely now that SpawnBlocked is no longer set; the
        // penalty exists so it's a deliberate cost, not a free reset.
        public const float SpawnPenaltySeconds = 5f;
        // Minimum gap between successive puck-too-far penalties — the
        // "+5s every 2.5s" bleed cadence while the puck is abandoned.
        private const float PenaltyCooldownSec = 2.5f;
        // How long the orange "+5s penalty!" HUD flash stays up after a
        // penalty hit.  Matched to the puck-too-far cooldown so it reads
        // as a steady warning while the puck stays out of range, then
        // clears back to the normal objective once it's recovered.
        private const float PenaltyFlashSec      = 2.5f;
        // Anti-shortcut (loop course): a checkpoint crossing's heading is only
        // trusted above this body speed (m²/s², i.e. 0.5 m/s), and a later
        // crossing counts as a turn-around when its heading dots the recorded
        // forward below CheckpointBackwardDot (clearly backward, not a glancing
        // near-perpendicular pass).
        private const float CheckpointMinDirSpeedSq = 0.25f;
        private const float CheckpointBackwardDot   = -0.25f;
        // Net forward distance (m, along the entry heading) the body must gain
        // from entering the checkpoint to fully leaving it for the crossing to
        // count as a real through-pass.  Backing out the same side nets ≤0.
        private const float CheckpointMinThroughDist = 0.1f;
        // How long the red "WRONG WAY" HUD banner stays up after a bad
        // checkpoint crossing (matched to the head-pop lifetime).
        private const float WrongWayFlashSec = 2.5f;
        // How long the green "FINISHED 00:48" / DNF results screen sticks
        // around on each participant's HUD after a natural completion,
        // before the trial actually tears down.  Cancel / ForceCancel skip
        // the linger and tear down immediately.
        private const float ResultsLingerSec     = 5f;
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
        // Spawn facing for the start slots of each course.  All slots of a
        // course share one rotation (they line up on the same first gate).
        private static readonly Quaternion TimeTrialFacingRot   = Quaternion.Euler(0f, 285f, 0f);
        private static readonly Quaternion LeagueRace2FacingRot = Quaternion.Euler(0f, 180f, 0f);
        private static readonly Quaternion LeagueRace3FacingRot = Quaternion.Euler(0f, 0f, 0f);
        private static readonly Quaternion LeagueRace4FacingRot = Quaternion.Euler(0f, 15f, 0f);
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
        // 1 = the classic Time Trial course; 2-4 = League Races.
        private static int _raceNumber = 1;
        // League Race MMR only moves on a full 4-player race.
        private static bool _leagueRaceMmrEligible;
        // Each racer's own preset, restored after a League Race forces Vanilla.
        private static readonly Dictionary<ulong, ConfigPreset> _leagueRaceOriginalPresets = new Dictionary<ulong, ConfigPreset>();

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
            // Gates this course has before the finish (1 for race 1).
            public int CheckpointCount = 1;
            public float StartTimeAbs;   // Time.time when they crossed QueueArea
            public float FinishTimeAbs;  // Time.time when they crossed FinishLine
            public string DNFReason;

            // Per-gate, per-body crossings.  Completion requires BOTH the
            // player body AND their puck to cross each gate (checkpoints +
            // finish).  Losing the puck is no longer a DNF — you just can't
            // finish until the puck makes it too.  Checkpoint K is bit K-1;
            // race 1 only uses bit 0.
            public uint BodyCheckpointMask;
            public uint PuckCheckpointMask;
            public bool BodyCrossedFinish;
            public bool PuckCrossedFinish;

            // Anti-shortcut (the course is a loop).  The direction the body
            // first crossed the checkpoint, horizontal + normalized.  A legit
            // run crosses the checkpoint once moving this way; the "go through
            // then turn around" cheat re-crosses it BACKWARD on the way back to
            // the finish.  A backward through-crossing revokes the checkpoint
            // (see OnCheckpointTrigger), so the shortcut finish fails the
            // CheckpointPassed gate and the racer has to skate the full loop.
            public Vector3 CheckpointForward;
            public bool    CheckpointForwardSet;
            // Through-crossing tracking for the checkpoint gate.  The body is
            // only credited once it ENTERS one side and LEAVES the far side —
            // turning around while still inside the trigger and backing out the
            // same side nets ~zero forward progress and doesn't count.  The gate
            // can be several colliders, so reference-count the body's presence
            // and judge the crossing once it has fully left.
            public int     CpBodyInside;
            public Vector3 CpEnterPos;
            public Vector3 CpEnterVel;
            // While in the future, the HUD objective shows a red "WRONG WAY"
            // banner (set by EmitWrongWay when a checkpoint crossing is bad).
            public float   WrongWayFlashUntilAbs;

            // Wall-clock the last puck-too-far penalty fired, to space
            // the +5s penalties to one per PenaltyCooldownSec while the
            // puck is out of range.  Zero = never penalised.
            public float LastPenaltyAbs;
            // While this is in the future, the HUD phase shows the
            // orange "+Ns penalty!" flash instead of the normal
            // objective.  Set by ApplyPuckPenalties / OnParticipantPuckSpawn.
            public float PenaltyFlashUntilAbs;
            // Seconds the last penalty added — drives the HUD flash text
            // so puck-too-far (+5) and spawn (+5) read accurately.
            public float LastPenaltyAmount;
            // True when the most recent penalty was a puck-too-far hit
            // (vs a respawn).  Both cost +5s now, so the amount alone
            // can't tell them apart — this drives the HUD wording so an
            // abandoned-puck racer reads "PUCK TOO FAR" (go get it) and a
            // respawner reads the plain "penalty!" cost.
            public bool LastPenaltyPuckFar;

            public uint AllCheckpointsMask => (uint)((1 << CheckpointCount) - 1);
            public bool CheckpointPassed
                => (BodyCheckpointMask & AllCheckpointsMask) == AllCheckpointsMask
                && (PuckCheckpointMask & AllCheckpointsMask) == AllCheckpointsMask;
            public bool BodyCrossedCheckpoint => (BodyCheckpointMask & 1u) != 0;
            // Finish requires BOTH the body AND the puck across the line
            // — same as the checkpoint.  You can't skip the puck-handling
            // by smashing the puck away and sending the body alone; the
            // puck has to be shepherded all the way to the finish.
            public bool FinishPassed     => BodyCrossedFinish && PuckCrossedFinish;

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
        // Floating "Leader" head-label bookkeeping.  We only re-broadcast
        // when the leading clientId CHANGES — the client-side label follows
        // the head itself, so no per-tick refresh is needed.  _active gates
        // the clear in FinalizeTrial so we don't send a clear when nothing
        // was ever shown.
        private static ulong _leaderLabelClientId;
        private static bool  _leaderLabelActive;

        public static bool IsActive       => _state != GlobalState.Idle;
        public static int  ActiveRaceNumber => _raceNumber;
        public static bool IsRaceActive(int raceNumber) => _state != GlobalState.Idle && _raceNumber == raceNumber;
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
        public static void Start(IList<ulong> participantIds, TimeTrialMode mode = TimeTrialMode.Normal,
                                 int raceNumber = 1, bool isLeagueRace = false)
        {
            if (!NetworkRoles.IsServer) return;
            if (raceNumber < 1 || raceNumber > 4)
            {
                Debug.LogWarning("[OWP] TimeTrial.Start rejected unsupported race " + raceNumber + ".");
                return;
            }
            _mode = mode;
            Debug.Log("[OWP] TimeTrial.Start — participants=" + (participantIds?.Count ?? 0)
                      + " state=" + _state
                      + " race=" + raceNumber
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
            if (raceNumber >= 2)
            {
                if (!LeagueRaceTracks.IsRaceReady(raceNumber)) missing = "Race " + raceNumber + " route gates";
            }
            else if (PuckAttackBehaviour.QueueAreaServerObj  == null) missing = "Start Lobby";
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
            var pm = GameApi.Players;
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
                    Name = p.Username != null ? p.Username.ToString() : "Player",
                    State = PlayerState.NotStarted,
                    CheckpointCount = raceNumber >= 2 ? LeagueRaceTracks.GetCheckpointCount(raceNumber) : 1,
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

            PlayerRecords.CacheIdentities(_players.Keys);
            _raceNumber = raceNumber;
            _leagueRaceMmrEligible = isLeagueRace && _players.Count == MaxPlayers;
            _leagueRaceOriginalPresets.Clear();
            if (isLeagueRace)
            {
                foreach (var e in _players.Values)
                {
                    ConfigPreset preset = PerPlayerConfigManager.GetPresetFor(e.ClientId);
                    _leagueRaceOriginalPresets[e.ClientId] = preset;
                    if (preset != ConfigPreset.Vanilla)
                    {
                        PerPlayerConfigManager.SetPreset(e.ClientId, ConfigPreset.Vanilla);
                        Feedback(e.ClientId, "League Races use the Vanilla config. Your previous preset will be restored when the race ends.");
                    }
                    OpenWorldNetworkSync.SetLeagueRacePresetOverrideForClient(e.ClientId, active: true);
                }
            }
            OpenWorldNetworkSync.BroadcastLeagueRaceTrack((byte)raceNumber);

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

            // Brief "press X to respawn your puck" tip — Normal mode only.
            // HARD mode blocks puck respawn (SetSpawnBlockedFor above), so
            // the tip would be misleading there; skip it.
            if (_mode != TimeTrialMode.Hard)
            {
                foreach (var id in _players.Keys)
                    OpenWorldNetworkSync.Server_AnnounceRespawnTip(
                        id, (byte)MyPuckMod.Lobby.LobbyKind.TimeTrial);
            }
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

        // <paramref name="voluntary"/> = forfeit via the play-area LEAVE
        // prompt rather than a hard disconnect.  The two diverge: a hard
        // disconnect parks the racer on a DNF leaderboard frame (so the
        // others still see "DNF: X, disconnected" in the results), while
        // a voluntary leave pulls them out cleanly.
        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == GlobalState.Idle) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            // Already finished or DNF → their result stands; there's
            // nothing to leave or forfeit (the broadcast also stops
            // tagging them as leaveable, so the prompt shouldn't even
            // appear — this is the matching server-side guard).
            if (entry.IsDone) return;

            // Voluntary forfeit: clear the leaver's HUD and drop them
            // from the trial entirely.  Marking DNF (the hard-disconnect
            // path below) would keep them a participant with a live HUD,
            // which re-fires the leave prompt every frame and holds the
            // results-linger open — exactly the "kept prompting me / DNF
            // screen won't end" report.  If they were the last racer, tear
            // the trial down immediately (FinalizeTrial — no linger).
            if (voluntary)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
                _players.Remove(clientId);
                if (_players.Count == 0)
                {
                    FinalizeTrial();
                    return;
                }
                Announce(entry.Name + " left the time trial.");
                CheckAllDone();   // remaining racers may now all be done
                return;
            }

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
            entry.LastPenaltyPuckFar   = false;
            if (player.PlayerBody != null)
                EmitPenaltyPop(entry.ClientId, player.PlayerBody.transform.position, SpawnPenaltySeconds);
        }

        /// <summary>
        /// Checkpoint gate handler — fires on BOTH enter and exit (the body
        /// path needs the exit to confirm a real through-crossing).
        ///
        /// Anti-shortcut (the course is a loop): the body is credited only when
        /// it enters one side of the gate and fully leaves the FAR side.
        /// Turning around while still inside and backing out the same side nets
        /// ~zero forward progress and is ignored — that was the "turn around
        /// without leaving the trigger" exploit.  A genuine BACKWARD through-
        /// crossing (a full U-turn re-cross) revokes the checkpoint so the
        /// shortcut finish fails the CheckpointPassed gate.  Players may run the
        /// loop either direction; only reversing through the checkpoint is
        /// caught.  The puck just latches on entry — the body's through-gate is
        /// what blocks the cheat (both are required to pass).
        /// </summary>
        public static void OnCheckpointTrigger(ulong clientId, TriggerBodyKind kind, bool entering)
        {
            if (_state != GlobalState.Running) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.IsDone) return;
            // Pre-start crossings are ignored — must skate out of queue first.
            if (entry.State == PlayerState.NotStarted) return;

            if (kind == TriggerBodyKind.Puck)
            {
                if (!entering) return;
                bool wasPassedP = entry.CheckpointPassed;
                entry.PuckCheckpointMask |= 1u;
                if (!wasPassedP && entry.CheckpointPassed) entry.State = PlayerState.HitCheckpoint;
                return;
            }

            // Body enter: record where + how fast it entered (first contact of
            // a possibly multi-collider gate).
            if (entering)
            {
                if (entry.CpBodyInside == 0)
                {
                    entry.CpEnterPos = GetBodyPos(clientId);
                    entry.CpEnterVel = GetBodyHorizVel(clientId);
                }
                entry.CpBodyInside++;
                return;
            }

            // Body exit — only judge once it has fully left the whole gate.
            if (entry.CpBodyInside > 0) entry.CpBodyInside--;
            if (entry.CpBodyInside > 0) return;

            Vector3 enterVel = entry.CpEnterVel; enterVel.y = 0f;
            if (enterVel.sqrMagnitude < CheckpointMinDirSpeedSq) return; // too slow to judge
            Vector3 enterDir = enterVel.normalized;

            Vector3 through = GetBodyPos(clientId) - entry.CpEnterPos; through.y = 0f;
            float net = Vector3.Dot(through, enterDir);
            if (net < CheckpointMinThroughDist)
            {
                // Entered the checkpoint but backed out the same side without
                // passing through (the "turn around without leaving the
                // trigger" trick).  Warn them they haven't cleared it — but
                // only if they hadn't already passed it legitimately.
                if (!entry.BodyCrossedCheckpoint) EmitWrongWay(entry);
                return;
            }

            if (!entry.CheckpointForwardSet)
            {
                entry.CheckpointForward = enterDir;
                entry.CheckpointForwardSet = true;
                MarkBodyCheckpoint(entry);
            }
            else if (Vector3.Dot(enterDir, entry.CheckpointForward) < CheckpointBackwardDot)
            {
                // Backward through-crossing = turned around → revoke checkpoint.
                if (entry.BodyCheckpointMask != 0 || entry.PuckCheckpointMask != 0)
                {
                    entry.BodyCheckpointMask = 0;
                    entry.PuckCheckpointMask = 0;
                    if (entry.State == PlayerState.HitCheckpoint)
                        entry.State = PlayerState.InProgress;
                }
                EmitWrongWay(entry);
            }
            else
            {
                MarkBodyCheckpoint(entry);
            }
        }

        private static void MarkBodyCheckpoint(Entry entry)
        {
            bool wasPassed = entry.CheckpointPassed;
            entry.BodyCheckpointMask |= 1u;
            if (!wasPassed && entry.CheckpointPassed) entry.State = PlayerState.HitCheckpoint;
        }

        // League Races 2-4 have no trigger volumes: Update_Server polls
        // which overhead gate each racer is under (LeagueRaceTracks) and
        // credits body + puck together.  Gates must be cleared in order.
        private static void OnLeagueRacePlayerAboveCheckpoint(Entry entry, int checkpointIndex)
        {
            if (entry == null || entry.IsDone || entry.State == PlayerState.NotStarted) return;
            if (checkpointIndex < 1 || checkpointIndex > entry.CheckpointCount) return;
            uint earlier = (uint)((1 << (checkpointIndex - 1)) - 1);
            if ((entry.BodyCheckpointMask & earlier) != earlier) return;
            uint bit = 1u << (checkpointIndex - 1);
            entry.BodyCheckpointMask |= bit;
            entry.PuckCheckpointMask |= bit;
            if (entry.CheckpointPassed) entry.State = PlayerState.HitCheckpoint;
        }

        private static void OnLeagueRacePlayerAboveFinish(Entry entry)
        {
            if (entry == null || entry.IsDone || entry.State == PlayerState.NotStarted) return;
            if (!entry.CheckpointPassed) return;
            entry.BodyCrossedFinish = true;
            entry.PuckCrossedFinish = true;
            entry.State = PlayerState.Finished;
            entry.FinishTimeAbs = Time.time;
            // League Race times are not Time Trial times — no TT PB write here.
            Announce(entry.Name + " finished in " + FormatTime(entry.Elapsed(Time.time)) + ".");
            CheckAllDone();
        }

        private static void PollLeagueRaceGates()
        {
            var pm = GameApi.Players;
            if (pm == null) return;
            foreach (var entry in _players.Values)
            {
                if (entry.IsDone || entry.State == PlayerState.NotStarted) continue;
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                byte above = LeagueRaceTracks.GetRaceGatesAboveMask(p, _raceNumber);
                for (int i = 1; i <= entry.CheckpointCount; i++)
                    if ((above & (1 << (i - 1))) != 0) OnLeagueRacePlayerAboveCheckpoint(entry, i);
                if ((above & 0x80) != 0) OnLeagueRacePlayerAboveFinish(entry);
                if (_state != GlobalState.Running) return;   // the last finisher ended the race
            }
        }

        private static float CurrentTimeoutSeconds()
        {
            switch (_raceNumber)
            {
                case 2:  return LeagueRace2DNFTimeoutSeconds;
                case 3:  return LeagueRace3DNFTimeoutSeconds;
                case 4:  return LeagueRace4DNFTimeoutSeconds;
                default: return DNFTimeoutSeconds;
            }
        }

        public static void OnTrigger_FinishLine(ulong clientId, TriggerBodyKind kind)
        {
            if (_state != GlobalState.Running) return;
            if (!_players.TryGetValue(clientId, out var entry)) return;
            if (entry.IsDone) return;
            if (entry.State == PlayerState.NotStarted) return;
            // A finish crossing only counts once the checkpoint is cleared.
            // Without this, a puck shot across the finish BEFORE reaching the
            // checkpoint would latch PuckCrossedFinish permanently and
            // pre-satisfy the both-crossed rule below — letting a run complete
            // without the puck ever crossing the finish after the checkpoint.
            if (!entry.CheckpointPassed) return;

            if (kind == TriggerBodyKind.Player) entry.BodyCrossedFinish = true;
            else                                 entry.PuckCrossedFinish = true;

            // Finish requires: checkpoint passed (body+puck) AND BOTH the
            // body and the puck across the finish line.  Either crossing
            // can be the one that completes the run (puck shot across
            // first, or body last), so re-check after every crossing —
            // don't early-out on puck-only crossings the way the old
            // body-only rule did.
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
        }

        // ── Update loop ─────────────────────────────────────────────

        /// <summary>
        /// Called from PuckAttackBehaviour.Update on the server every
        /// frame.  Handles the countdown freeze, the countdown→running
        /// transition, the 3-minute DNF cap, and HUD broadcasts.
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
                if (_raceNumber >= 2)
                {
                    PollLeagueRaceGates();
                    if (_state != GlobalState.Running) return;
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
                // Race 1 only: the League Race courses aren't AreaRegistry areas.
                bool inStartupGrace = now - _runningStartedAtAbs < StartupGracePeriod;
                if (_raceNumber == 1 && !inStartupGrace && AllRacersOutOfArea())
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

                // Puck-too-far penalty: +5s every 2.5s for anyone whose
                // puck has drifted out of MaxPuckDistance mid-run, for as
                // long as it stays out of range.  No warp-back — they
                // have to go retrieve the puck (it must cross the finish
                // too, so they can't just abandon it).
                ApplyPuckPenalties(now);

                // Hop the persistent "Leader" head-label to whoever's
                // currently winning (re-sent only when the leader changes).
                UpdateLeaderLabel(now);

                // 3-minute DNF cap, PER RACER and measured against their
                // PENALISED elapsed time (Elapsed already folds penalties
                // in via StartTimeAbs) — so a racer bleeding puck-too-far
                // / respawn penalties times out sooner in wall-clock than
                // a clean one, and the cap matches the MM:SS they see.
                // Losing the puck itself is NOT a DNF (the penalty above
                // is the only consequence); the timeout is the only
                // auto-DNF.
                //
                // hardCap is a wall-clock backstop: a clean racer hits it
                // exactly when Elapsed hits the cap (Elapsed == wall-clock
                // with no penalties), so it changes nothing for them, but
                // it guarantees the trial ALWAYS terminates by the cap in
                // wall-clock — even for an entry whose Elapsed can't reach
                // it (e.g. a pre-start state that would otherwise read 0
                // and hang the trial forever).
                float timeout = CurrentTimeoutSeconds();
                int timeoutMin = Mathf.RoundToInt(timeout / 60f);
                bool hardCap = now - _runningStartedAtAbs >= timeout;
                foreach (var entry in _players.Values)
                {
                    if (entry.IsDone) continue;
                    if (!hardCap && entry.Elapsed(now) < timeout) continue;
                    entry.State     = PlayerState.DNF;
                    entry.DNFReason = timeoutMin + "-minute timeout";
                    Announce(entry.Name + " timed out (" + timeoutMin + ":00).");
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
            // Four authored start spots per course — cap is 4 players, one per slot.
            Vector3[] slotBases;
            Quaternion facing;
            switch (_raceNumber)
            {
                case 2:
                    slotBases = new[] { ActivityTeleports.LeagueRace2A_Body, ActivityTeleports.LeagueRace2B_Body,
                                        ActivityTeleports.LeagueRace2C_Body, ActivityTeleports.LeagueRace2D_Body };
                    facing = LeagueRace2FacingRot;
                    break;
                case 3:
                    slotBases = new[] { ActivityTeleports.LeagueRace3A_Body, ActivityTeleports.LeagueRace3B_Body,
                                        ActivityTeleports.LeagueRace3C_Body, ActivityTeleports.LeagueRace3D_Body };
                    facing = LeagueRace3FacingRot;
                    break;
                case 4:
                    slotBases = new[] { ActivityTeleports.LeagueRace4A_Body, ActivityTeleports.LeagueRace4B_Body,
                                        ActivityTeleports.LeagueRace4C_Body, ActivityTeleports.LeagueRace4D_Body };
                    facing = LeagueRace4FacingRot;
                    break;
                default:
                    slotBases = new[] { ActivityTeleports.TimeTrialsA_Body, ActivityTeleports.TimeTrialsB_Body,
                                        ActivityTeleports.TimeTrialsC_Body, ActivityTeleports.TimeTrialsD_Body };
                    facing = TimeTrialFacingRot;
                    break;
            }

            var pm = GameApi.Players;
            int idx = 0;
            foreach (var entry in _players.Values)
            {
                Player p = pm?.GetPlayerByClientId(entry.ClientId);
                if (p == null) { idx++; continue; }
                int slotIdx = Mathf.Min(idx, slotBases.Length - 1);
                Vector3 spot = slotBases[slotIdx];
                TeleportPlayer(p, spot, facing);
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
            var pm = GameApi.Players;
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
            var pm = GameApi.Players;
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
        /// add <see cref="PenaltySeconds"/> to their elapsed time.  The
        /// puck is deliberately NOT warped back — it's left exactly where
        /// it landed so the racer has to skate over and retrieve it (or,
        /// in Normal mode, respawn it at the spawn penalty).  The penalty
        /// re-fires every <see cref="PenaltyCooldownSec"/>s for as long as
        /// the puck stays out of range, so abandoning it to finish on body
        /// alone bleeds time continuously.  Cooldown spaces the hits.
        /// </summary>
        private static void ApplyPuckPenalties(float now)
        {
            var pm = GameApi.Players;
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
                // needing a separate "penalty" accumulator.  The puck is
                // left where it is (no warp-back); the racer has to go get
                // it, which is the whole point of the rule.
                entry.StartTimeAbs        -= PenaltySeconds;
                entry.LastPenaltyAbs       = now;
                entry.PenaltyFlashUntilAbs = now + PenaltyFlashSec;
                entry.LastPenaltyAmount    = PenaltySeconds;
                entry.LastPenaltyPuckFar   = true;
                EmitPenaltyPop(entry.ClientId, bodyPos, PenaltySeconds);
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
            var pm = GameApi.Players;
            if (pm == null) return false;
            int resolvable = 0;
            foreach (var entry in _players.Values)
            {
                if (entry.IsDone) continue;
                if (entry.State == PlayerState.NotStarted) continue;
                Player p = pm.GetPlayerByClientId(entry.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                resolvable++;
                if (IsPositionInPlayArea(p.PlayerBody.transform.position)) return false;
            }
            return resolvable > 0;
        }

        /// <summary>
        /// True when <paramref name="pos"/>'s closest named area is the
        /// time-trial course (mirrors the per-racer test
        /// <see cref="AllRacersOutOfArea"/> uses).  Single source of
        /// truth shared with the client-side leave-game prompt, so the
        /// popup fires on exactly the same boundary that drives the
        /// out-of-area cancel countdown — skating the course never
        /// counts as leaving, only skating out to a different zone does.
        /// </summary>
        public static bool IsPositionInPlayArea(Vector3 pos)
        {
            // Benefit of the doubt when the area system can't resolve a
            // closest region (nothing registered yet): treat as in-area
            // so neither the auto-cancel nor the leave prompt trips on a
            // transient lookup miss — matches the original guard.
            if (!AreaRegistry.TryFindClosest(pos, out var areaName)) return true;
            return string.Equals(areaName, TimeTrialAreaName,
                                 System.StringComparison.OrdinalIgnoreCase);
        }

        private static void TeleportPlayer(Player player, Vector3 pos, Quaternion rot)
        {
            if (player == null || player.PlayerBody == null) return;
            Vector3 lifted = pos + Vector3.up * 1f;
            GameApi.TeleportPlayerBody(player.PlayerBody, lifted, rot);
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

            Announce(_raceNumber >= 2 ? "─── League Race " + _raceNumber + " Results ───" : "─── Time Trial Results ───");
            // Placement groups for MMR: finishers within 0.01s tie; all DNFs share last.
            var placements = new List<ulong[]>();
            var group = new List<ulong>();
            float groupTime = float.NaN;
            for (int i = 0; i < finished.Count; i++)
            {
                float t = finished[i].Elapsed(now);
                Announce((i + 1) + ". " + finished[i].Name + ": " + FormatTime(t));
                if (group.Count > 0 && Mathf.Abs(t - groupTime) >= 0.01f)
                {
                    placements.Add(group.ToArray());
                    group.Clear();
                }
                group.Add(finished[i].ClientId);
                groupTime = t;
            }
            if (group.Count > 0) placements.Add(group.ToArray());
            foreach (var e in dnfs)
            {
                Announce("DNF: " + e.Name + ", " + (e.DNFReason ?? "incomplete"));
            }
            if (dnfs.Count > 0)
            {
                var dnfIds = new ulong[dnfs.Count];
                for (int i = 0; i < dnfs.Count; i++) dnfIds[i] = dnfs[i].ClientId;
                placements.Add(dnfIds);
            }
            if (_leagueRaceMmrEligible && _players.Count == MaxPlayers)
            {
                foreach (string line in PlayerRecords.ApplyMmrPlacements(MmrCategory.LeagueRace, placements))
                    Announce(line);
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

            // Natural completion (results linger over) → report to Pucklympics.
            // Cancels skip this; Pucklympics handles its own cancel path.
            if (_state == GlobalState.Ending)
            {
                float t = Time.time;
                foreach (var e in _players.Values)
                {
                    double value = e.State == PlayerState.Finished ? e.Elapsed(t) : double.PositiveInfinity;
                    Pucklympics.RecordEventResult(MyPuckMod.Lobby.LobbyKind.TimeTrial, e.ClientId, value);
                }
            }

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

            // Hide the League Race route and give racers their own preset back.
            OpenWorldNetworkSync.BroadcastLeagueRaceTrack(0);
            var pmRestore = GameApi.Players;
            foreach (var kv in _leagueRaceOriginalPresets)
            {
                if (pmRestore?.GetPlayerByClientId(kv.Key) == null) continue;
                PerPlayerConfigManager.SetPreset(kv.Key, kv.Value);
                OpenWorldNetworkSync.SetLeagueRacePresetOverrideForClient(kv.Key, active: false);
            }
            _leagueRaceOriginalPresets.Clear();

            // Drop the floating "Leader" head-label (if one was shown).
            if (_leaderLabelActive)
            {
                try { OpenWorldNetworkSync.ClearFloatingText("tt_leader"); } catch { }
            }
            _leaderLabelActive   = false;
            _leaderLabelClientId = 0;

            _players.Clear();
            _state                = GlobalState.Idle;
            _mode                 = TimeTrialMode.Normal;
            _raceNumber           = 1;
            _leagueRaceMmrEligible = false;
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
                    // CeilToInt(left) on 5..0 → shows 5, 4, ..., 1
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

                // Tag the client as a leaveable participant ONLY while
                // their run is live.  A finished / DNF racer (or anyone
                // during the post-race results linger) gets the 0xFF
                // "none" sentinel so the leave-game prompt doesn't show:
                // leaving after you've finished would otherwise drop your
                // result from the other racers' leaderboard.
                byte ttKind = (_state != GlobalState.Ending && !entry.IsDone)
                    ? (byte)MyPuckMod.Lobby.LobbyKind.TimeTrial
                    : (byte)0xFF;
                try { OpenWorldNetworkSync.SendScoreActivityToClient(entry.ClientId, phase, time, ttKind); }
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

        // ── Floating world labels ───────────────────────────────────────

        // Maintain the persistent gold "Leader" head-label.  Only a
        // multiplayer race with someone actually under way has a leader
        // worth flagging; we re-broadcast solely when the leading clientId
        // changes (the client-side label follows the head on its own).
        private static void UpdateLeaderLabel(float now)
        {
            Entry leader = _players.Count >= 2 ? ResolveLeader(now) : null;
            // No leader yet (solo, all not-started, or all DNF) → clear.
            if (leader == null || leader.State == PlayerState.NotStarted)
            {
                if (_leaderLabelActive)
                {
                    try { OpenWorldNetworkSync.ClearFloatingText("tt_leader"); } catch { }
                    _leaderLabelActive = false;
                }
                return;
            }

            if (_leaderLabelActive && _leaderLabelClientId == leader.ClientId) return;

            var pm = GameApi.Players;
            Player p = pm != null ? pm.GetPlayerByClientId(leader.ClientId) : null;
            Vector3 headPos = (p != null && p.PlayerBody != null)
                ? p.PlayerBody.transform.position : Vector3.zero;
            try
            {
                // Sit the leader bug at double the standard head-label height
                // (1.45 → 2.9 m) — it read too low over the racer otherwise.
                OpenWorldNetworkSync.SetHeadLabel("tt_leader", leader.ClientId, headPos,
                    "Leader", new Color(1f, 0.84f, 0.25f), 2.9f);
                _leaderLabelClientId = leader.ClientId;
                _leaderLabelActive   = true;
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] TimeTrial leader-label failed: " + ex.Message); }
        }

        // Transient "+Ns" penalty pop over a racer's head (orange-red).
        // Body horizontal velocity (Y zeroed — the loop is in the XZ plane),
        // used by the checkpoint anti-shortcut to read crossing direction.
        private static Vector3 GetBodyHorizVel(ulong clientId)
        {
            var pm = GameApi.Players;
            var p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            if (p == null || p.PlayerBody == null) return Vector3.zero;
            var rb = p.PlayerBody.GetComponent<Rigidbody>();
            if (rb == null) return Vector3.zero;
            Vector3 v = rb.linearVelocity; v.y = 0f; return v;
        }

        private static Vector3 GetBodyPos(ulong clientId)
        {
            var pm = GameApi.Players;
            var p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            return p != null && p.PlayerBody != null ? p.PlayerBody.transform.position : Vector3.zero;
        }

        // Warn a racer they didn't clear the checkpoint the right way: a red
        // "WRONG WAY" pop over their head AND a HUD objective-text flash (the
        // pop sits above their own head, which is easy to miss in first person,
        // so the HUD banner is what they'll actually read).  Fires when they
        // back out of the checkpoint without passing through, or cross it
        // backward (turn-around).
        private static void EmitWrongWay(Entry entry)
        {
            entry.WrongWayFlashUntilAbs = Time.time + WrongWayFlashSec;
            try
            {
                var pm = GameApi.Players;
                var p = pm != null ? pm.GetPlayerByClientId(entry.ClientId) : null;
                Vector3 pos = p != null && p.PlayerBody != null
                    ? p.PlayerBody.transform.position : Vector3.zero;
                OpenWorldNetworkSync.PopOverHead(entry.ClientId, pos, "WRONG WAY", new Color(1f, 0.30f, 0.30f), 2.5f);
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] TimeTrial wrong-way pop failed: " + ex.Message); }
        }

        private static void EmitPenaltyPop(ulong clientId, Vector3 bodyPos, float seconds)
        {
            try
            {
                // Double the standard head-pop height (1.25 → 2.5 m) so the
                // "+Ns" points bug clears the racer instead of reading too low.
                OpenWorldNetworkSync.PopOverHead(clientId, bodyPos,
                    "+" + Mathf.RoundToInt(seconds) + "s", new Color(1f, 0.45f, 0.30f), 2.5f);
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] TimeTrial penalty-pop failed: " + ex.Message); }
        }

        // Phase string per entry: objective for self, plus leader
        // name+time when there are 2+ runners.  Priority order
        // (highest → lowest, all "loud" states bypass the leader prefix):
        //   penalty flash (active for ~2.5s after a puck-too-far hit)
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

            // Wrong-way banner — they backed out of / reversed through the
            // checkpoint, so it didn't count.  Loud red so they turn back and
            // actually skate through it.
            if (!self.IsDone && now < self.WrongWayFlashUntilAbs)
                return "<color=#FF3030>WRONG WAY - TURN AROUND</color>";

            // Penalty flash takes priority — it just happened, and the
            // MM:SS field jumping back by itself isn't obvious.  Skip
            // for already-done players so a late penalty doesn't overwrite
            // the "FINISHED 00:48" headline during the results linger.
            // Puck-too-far reads as an actionable "PUCK TOO FAR" (it
            // re-fires every 2.5s while abandoned, so the racer needs to
            // know to go retrieve it); respawn keeps the plain wording.
            if (!self.IsDone && now < self.PenaltyFlashUntilAbs)
            {
                int amt = Mathf.RoundToInt(self.LastPenaltyAmount > 0f
                    ? self.LastPenaltyAmount : PenaltySeconds);
                return self.LastPenaltyPuckFar
                    ? "<color=#FF9933>PUCK TOO FAR +" + amt + "s</color>"
                    : "<color=#FF9933>+" + amt + "s penalty!</color>";
            }

            // Finished gets a celebratory green title + the finish time
            // baked in, since the TIME slot alone is easy to miss in the
            // moment.
            if (self.State == PlayerState.Finished)
                return "<color=#33FF66>FINISHED " + FormatTime(self.Elapsed(now)) + "</color>";

            string objective;
            if (!self.IsDone && _raceNumber >= 2)
            {
                if (self.CheckpointPassed) objective = "Skate over Finish!";
                else
                {
                    int next = 1;
                    while (next <= self.CheckpointCount && (self.BodyCheckpointMask & (1u << (next - 1))) != 0) next++;
                    objective = "Skate over Checkpoint " + next + "!";
                }
                if (!multi || leader == null || leader == self) return objective;
                return objective + " · LEADER " + leader.Name + " " + FormatTime(leader.Elapsed(now));
            }
            switch (self.State)
            {
                case PlayerState.NotStarted:    objective = "Puck to Checkpoint!"; break;
                case PlayerState.InProgress:    objective = "Puck to Checkpoint!"; break;
                case PlayerState.HitCheckpoint: objective = "Puck to Finish!";     break;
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
