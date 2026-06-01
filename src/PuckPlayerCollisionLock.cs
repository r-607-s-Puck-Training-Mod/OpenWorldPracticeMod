using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side system that makes activity pucks (curling stones,
    /// darts, skeeball throws) physically transparent to every player
    /// body once the puck leaves its activity's queue area.
    ///
    /// Use case: a participant throws a stone / dart / skeeball puck.
    /// Without this lock, ANY player on the rink could body-bump the
    /// puck after release and skew the score — either accidentally
    /// (someone skating through the lane) or maliciously (a non-
    /// participant chasing the stone toward the house).  Once the
    /// puck crosses out of the queue area for its kind, we apply
    /// Physics.IgnoreCollision against every connected player's body
    /// colliders so the puck is body-untouchable for the rest of its
    /// life.  Stick contacts are unaffected (still tracked by
    /// <see cref="StickPuckContactModifier"/> for the last-touch gate
    /// and the curling invalid-touch rule).
    ///
    /// TimeTrial is INTENTIONALLY excluded — racers need to be able
    /// to bump their own puck through gates, and the trial's queue
    /// area is the start corridor that the player has to leave to
    /// race at all.  Locking it would freeze every trial after t=0.
    ///
    /// Lifecycle:
    ///   1. Activity controller marks a puck with
    ///      <see cref="MarkPuckForActivity"/> on spawn / participant
    ///      registration.  Sets <see cref="PuckExtras.ActivityKindByte"/>.
    ///   2. <see cref="Tick"/> runs every server frame.  For every
    ///      tracked puck still in its queue area, it's idle.  For
    ///      every tracked puck OUTSIDE its queue area on first
    ///      observation, it applies IgnoreCollision against all
    ///      current player bodies and stamps
    ///      <see cref="PuckExtras.LockedFromPlayers"/>.
    ///   3. <see cref="ApplyToNewBody"/> re-applies the ignore for
    ///      every locked puck whenever a new player body spawns.
    ///   4. Activity controllers call <see cref="ClearForKind"/> on
    ///      Finalize / Cancel so a future round starts fresh.  The
    ///      IgnoreCollision pairs Unity manages internally are
    ///      automatically pruned when the puck or body collider is
    ///      destroyed, so this clear is for the cosmetic flag only.
    /// </summary>
    public static class PuckPlayerCollisionLock
    {
        // Every puck currently locked, kept across rounds so a
        // late-spawning player body can have IgnoreCollision applied
        // for pucks that locked before they joined.  Pruned of
        // Unity-null entries on tick.
        private static readonly HashSet<Puck> _locked = new HashSet<Puck>();

        // Client-side: NetworkObjectIds of pucks the server told us
        // are locked.  We can't rely on PuckExtras (server-only
        // state) so we maintain this mirror.  Drained by
        // ApplyPendingClientLocks each tick; locked-out entries are
        // pruned when the puck despawns.
        private static readonly HashSet<ushort> _clientLockedIds = new HashSet<ushort>();
        // Subset of <see cref="_clientLockedIds"/> for which we've
        // resolved the Puck and applied IgnoreCollision against the
        // current player bodies.  Entries arrive here only after a
        // successful FindPuckById lookup, which is gated on the puck's
        // NetworkObject being replicated to this client.  Late-
        // arriving locks (CMM beat the NetworkObject spawn) wait in
        // _clientLockedIds without being in this set, and the retry
        // pass in DrainClientPuckLocks resolves them as the puck
        // appears.  Without the retry, a "locked before you joined"
        // stone could remain body-collidable for the rest of the
        // round.
        private static readonly HashSet<ushort> _clientApplied = new HashSet<ushort>();

        /// <summary>
        /// Mark <paramref name="puck"/> as belonging to
        /// <paramref name="kind"/> so the next Tick that finds it
        /// outside that kind's queue area applies the lock.  Safe to
        /// call repeatedly; idempotent.  No-op for TimeTrial.
        /// </summary>
        public static void MarkPuckForActivity(Puck puck, LobbyKind kind)
        {
            if (!NetworkRoles.IsServer || puck == null) return;
            if (kind == LobbyKind.TimeTrial) return;

            var extras = puck.GetComponent<PuckExtras>();
            if (extras == null) extras = puck.gameObject.AddComponent<PuckExtras>();
            extras.ActivityKindByte  = (byte)((byte)kind + 1);
            // Don't reset LockedFromPlayers — if the puck respawned
            // while already locked we want to skip the re-check.
        }

        /// <summary>
        /// Convenience helper for activity controllers with a
        /// participant client-id list.  Looks each up via
        /// <see cref="PerPlayerConfigManager.TryGetPuck"/> and marks
        /// every resolvable puck.
        /// </summary>
        public static void MarkParticipantsForActivity(LobbyKind kind, IEnumerable<ulong> clientIds)
        {
            if (!NetworkRoles.IsServer || clientIds == null) return;
            if (kind == LobbyKind.TimeTrial) return;
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var id in clientIds)
            {
                var p = pm.GetPlayerByClientId(id);
                if (p == null) continue;
                var puck = PerPlayerConfigManager.TryGetPuck(p);
                if (puck == null) continue;
                MarkPuckForActivity(puck, kind);
            }
        }

        /// <summary>
        /// Drop the activity-kind mark for every puck currently
        /// tracked under <paramref name="kind"/>.  For curling stones
        /// the puck is about to be despawned anyway, so the
        /// IgnoreCollision pairs die with it; for darts / skeeball
        /// the participant's per-player puck PERSISTS past the round,
        /// so we explicitly re-enable body collisions on every
        /// currently-locked puck of this kind against every current
        /// player body.  Without this the participant's own puck
        /// stayed body-untouchable forever after a single skeeball
        /// session — they'd skate right through it on the rink.
        /// </summary>
        public static void ClearForKind(LobbyKind kind)
        {
            if (!NetworkRoles.IsServer) return;
            byte target = (byte)((byte)kind + 1);
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;
            foreach (var puck in pm.GetPucks())
            {
                if (puck == null) continue;
                var extras = puck.GetComponent<PuckExtras>();
                if (extras == null) continue;
                if (extras.ActivityKindByte != target) continue;
                ClearPuck(puck, extras);
            }
        }

        // True while `kind`'s activity is running AND `clientId` is one of its
        // current participants.  Drives the Tick self-heal: a marked per-player
        // puck whose owner fails this is no longer in the game, so its lock is
        // dropped and the player regains contact with their own puck.
        private static bool IsParticipantOf(LobbyKind kind, ulong clientId)
        {
            switch (kind)
            {
                case LobbyKind.DartsDuel:    return DartsDuel.IsActive    && DartsDuel.IsParticipant(clientId);
                case LobbyKind.SkeeballDuel: return SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(clientId);
                case LobbyKind.CurlingDuel:  return CurlingDuel.IsActive  && CurlingDuel.IsParticipant(clientId);
                case LobbyKind.TimeTrial:    return TimeTrial.IsActive    && TimeTrial.IsParticipant(clientId);
            }
            return false;
        }

        // Shared puck-clear: drop the activity mark and, if the puck was
        // locked, re-enable its body/stick collisions and tell clients.
        private static void ClearPuck(Puck puck, PuckExtras extras)
        {
            extras.ActivityKindByte = 0;
            if (extras.LockedFromPlayers)
            {
                RestoreCollisionsForAllPlayers(puck);
                extras.LockedFromPlayers = false;
                _locked.Remove(puck);
                try { OpenWorldNetworkSync.BroadcastPuckLock((ushort)puck.NetworkObjectId, false); }
                catch { }
            }
        }

        /// <summary>
        /// Reverse of <see cref="ApplyIgnoreCollisionForAllPlayers"/>
        /// — re-enables every (puck collider × player body collider)
        /// pair that the lock previously ignored.  Called from
        /// <see cref="ClearForKind"/> so a participant's puck regains
        /// normal body collisions when their round ends.  Pairs whose
        /// other side has already been destroyed (puck despawn race)
        /// are skipped silently — Unity prunes the internal pair
        /// table when either collider dies.
        /// </summary>
        private static void RestoreCollisionsForAllPlayers(Puck puck)
        {
            if (puck == null) return;
            var pmPlayers = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pmPlayers == null) return;
            var puckCols = ResolvePuckColliders(puck);
            if (puckCols == null || puckCols.Length == 0) return;
            foreach (var p in pmPlayers.GetPlayers())
            {
                if (p == null) continue;
                if (p.PlayerBody != null)
                    ApplyIgnoreCollisionPairs(puckCols, ResolveBodyColliders(p.PlayerBody), false);
                if (p.Stick != null)
                    ApplyIgnoreCollisionPairs(puckCols, p.Stick.GetComponentsInChildren<Collider>(true), false);
            }
        }

        /// <summary>
        /// Per-frame tick.  Pumped from
        /// <see cref="PuckAttackBehaviour.Update"/> server-side.
        /// </summary>
        public static void Tick()
        {
            if (!NetworkRoles.IsServer) return;
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;

            // Drop Unity-null entries from the locked set so a long-
            // running server doesn't accumulate destroyed-puck refs.
            _locked.RemoveWhere(p => p == null);

            foreach (var puck in pm.GetPucks())
            {
                if (puck == null) continue;
                var extras = puck.GetComponent<PuckExtras>();
                if (extras == null) continue;
                if (extras.ActivityKindByte == 0) continue;

                LobbyKind kind = (LobbyKind)(extras.ActivityKindByte - 1);

                // Self-heal: a per-player puck whose owner is no longer a
                // participant of `kind` — they left, went spectator, the game
                // ended, however it happened — must not stay (or become)
                // locked, or the player loses collision with their OWN puck
                // once they're out of the game.  Drop the mark + restore
                // collisions regardless of HOW they stopped being in the game,
                // so no single leave path has to remember to clean up.  Curling
                // stones aren't in the per-player registry (TryGetPuckOwner
                // fails) and are cleared by ClearForKind at round end, so this
                // skips them and leaves their "locked until round end" intact.
                if (PerPlayerConfigManager.TryGetPuckOwner(puck, out ulong ownerId)
                    && !IsParticipantOf(kind, ownerId))
                {
                    ClearPuck(puck, extras);
                    continue;
                }

                bool insideQueue = QueueAreaRegistry.IsInsideArea(
                    puck.transform.position, kind);

                if (extras.LockedFromPlayers)
                {
                    // Already locked.  If the puck has re-entered the
                    // queue area (player teleported it back via
                    // /owp_spawn for the next throw, or it rolled
                    // back in), unlock so the body + stick can touch
                    // it again for the upcoming throw.  Without this,
                    // a single throw latches the lock for the rest of
                    // the round — darts/skeeball use the SAME
                    // per-player puck across throws.
                    //
                    // EXCEPTION: curling stones are SINGLE-USE — each
                    // throw spawns a fresh stone via PuckManager.
                    // A stone deflected back through the queue area
                    // after a takeout (the 6 m queue centred between
                    // stands A and B is well within takeout splash
                    // range) would otherwise un-lock and become
                    // touchable again, letting any player bump that
                    // specific stone freely while the rest of the
                    // sheet stayed protected.  Once locked, curling
                    // stones stay locked until ClearForKind at round
                    // end.
                    if (kind == LobbyKind.CurlingDuel) continue;
                    if (insideQueue)
                    {
                        RestoreCollisionsForAllPlayers(puck);
                        extras.LockedFromPlayers = false;
                        _locked.Remove(puck);
                        try { OpenWorldNetworkSync.BroadcastPuckLock((ushort)puck.NetworkObjectId, false); }
                        catch { }
                    }
                    continue;
                }

                // Not locked yet — apply the moment the puck leaves its
                // queue area, regardless of speed.  Collision-untouchable
                // is intentionally DECOUPLED from the scoring gate: a puck
                // only has to leave the queue to become body-untouchable
                // (so nobody can bump it once it's away from the stand),
                // while whether the throw actually COUNTS is decided
                // separately by the ShotDetector valid-attempt (speed)
                // check in each duel's scoring path.  A slow dribble out
                // is therefore untouchable but won't score — which is
                // fine, and it means even a gentle throw can't be bumped
                // after release.
                if (insideQueue) continue;

                ApplyIgnoreCollisionForAllPlayers(puck);
                extras.LockedFromPlayers = true;
                _locked.Add(puck);
                // Replicate to clients so dedicated-server players
                // also see the puck pass-through.  Server-only
                // IgnoreCollision doesn't propagate through NGO.
                try { OpenWorldNetworkSync.BroadcastPuckLock((ushort)puck.NetworkObjectId, true); }
                catch { }
            }
        }

        /// <summary>
        /// Apply IgnoreCollision between the puck's main collider and
        /// every existing player body's main collider.  Restricted to
        /// the IMMEDIATE collider components on both sides — using
        /// GetComponentsInChildren picked up the player's stick / skate
        /// / IK colliders and ignoring those against the world (via
        /// indirect physics-pair side effects in NGO's collider pool)
        /// broke skating + stick movement entirely.  The puck/body
        /// pairs we actually want are the spherical puck collider
        /// against the body's capsule — that's it.
        /// </summary>
        private static void ApplyIgnoreCollisionForAllPlayers(Puck puck)
        {
            if (puck == null) return;
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            var puckCols = ResolvePuckColliders(puck);
            if (puckCols == null || puckCols.Length == 0) return;

            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                if (p.PlayerBody != null) ApplyIgnoreCollisionForPair(puckCols, p.PlayerBody);
                if (p.Stick      != null) ApplyIgnoreCollisionForStick(puckCols, p.Stick);
            }
        }

        /// <summary>
        /// Resolve the puck colliders to lock.  Vanilla Puck has three
        /// named child colliders:
        ///   • IceCollider — body / ice / boards physical contact.
        ///   • StickCollider — stick-puck contact (drives last-touch
        ///     tracking + invalid-touch detection).
        ///   • NetSphereCollider — goal-net trigger.
        ///
        /// We lock BOTH IceCollider and StickCollider so the puck is
        /// completely untouchable post-release — neither the player's
        /// body nor their stick can interact with it.  The throw
        /// itself happens while the puck is still inside the queue
        /// area (before the lock fires), so the stick still pushes
        /// the puck normally during release; only POST-release stick
        /// taps get blocked, which makes the CurlingDuel
        /// invalid-touch rule unnecessary.
        /// </summary>
        private static Collider[] ResolvePuckColliders(Puck puck)
        {
            if (puck == null) return null;
            var list = new List<Collider>(2);
            if (puck.IceCollider   != null) list.Add(puck.IceCollider);
            if (puck.StickCollider != null) list.Add(puck.StickCollider);
            if (list.Count > 0) return list.ToArray();
            var fromRoot = puck.GetComponents<Collider>();
            if (fromRoot != null && fromRoot.Length > 0) return fromRoot;
            if (puck.Rigidbody != null)
                return puck.Rigidbody.GetComponents<Collider>();
            return null;
        }

        /// <summary>
        /// Late-joiner / late-spawn hook: re-apply IgnoreCollision
        /// for every already-locked puck against the freshly-spawned
        /// body so subsequent throws stay body-untouchable for them
        /// too.  Runs on BOTH server and client (the server tracks
        /// pucks in <see cref="_locked"/>; the client tracks their
        /// NetworkObjectIds in <see cref="_clientLockedIds"/>) so a
        /// player joining mid-round can't bump in-flight stones.
        /// </summary>
        public static void ApplyToNewBody(PlayerBody body)
        {
            if (body == null) return;
            if (NetworkRoles.IsServer)
            {
                foreach (var puck in _locked)
                {
                    if (puck == null) continue;
                    var puckCols = ResolvePuckColliders(puck);
                    if (puckCols == null || puckCols.Length == 0) continue;
                    ApplyIgnoreCollisionForPair(puckCols, body);
                }
                return;
            }

            // Client side — resolve each locked id back to a Puck and
            // apply.  Missing ids (puck despawned without an unlock
            // message) are silently dropped.
            if (_clientLockedIds.Count == 0) return;
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;
            foreach (var id in _clientLockedIds)
            {
                var puck = FindPuckById(pm, id);
                if (puck == null) continue;
                var puckCols = ResolvePuckColliders(puck);
                if (puckCols == null || puckCols.Length == 0) continue;
                ApplyIgnoreCollisionForPair(puckCols, body);
            }
        }

        /// <summary>
        /// Same as <see cref="ApplyToNewBody"/> but for a freshly-spawned
        /// Stick.  Sticks are separate GameObjects from PlayerBody, so a
        /// body-only late-join hook would leave a re-spawned stick able
        /// to touch every currently-locked puck (and trigger the
        /// CurlingDuel invalid-touch path even though the lock is
        /// active).  Wired into Event_Everyone_OnStickSpawned.
        /// </summary>
        public static void ApplyToNewStick(Stick stick)
        {
            if (stick == null) return;
            if (NetworkRoles.IsServer)
            {
                foreach (var puck in _locked)
                {
                    if (puck == null) continue;
                    var puckCols = ResolvePuckColliders(puck);
                    if (puckCols == null || puckCols.Length == 0) continue;
                    ApplyIgnoreCollisionForStick(puckCols, stick);
                }
                return;
            }

            if (_clientLockedIds.Count == 0) return;
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;
            foreach (var id in _clientLockedIds)
            {
                var puck = FindPuckById(pm, id);
                if (puck == null) continue;
                var puckCols = ResolvePuckColliders(puck);
                if (puckCols == null || puckCols.Length == 0) continue;
                ApplyIgnoreCollisionForStick(puckCols, stick);
            }
        }

        /// <summary>
        /// Client-side drain of <see cref="OpenWorldNetworkSync.PendingPuckLocks"/>.
        /// Pumped from <see cref="PuckAttackBehaviour.Update"/> on every
        /// peer (server-side enqueues never arrive — the handler
        /// short-circuits before the queue).  Applies / restores
        /// IgnoreCollision against the LOCAL player bodies so the
        /// client's own physics scene matches the server's authority.
        /// </summary>
        public static void DrainClientPuckLocks()
        {
            if (NetworkRoles.IsServer) return;
            while (OpenWorldNetworkSync.PendingPuckLocks.Count > 0)
            {
                var p = OpenWorldNetworkSync.PendingPuckLocks.Dequeue();
                ApplyClientLock(p.PuckId, p.Locked);
            }

            // Retry pass for late-arriving locks: CMM packets can beat
            // the NetworkObject replication in rare frames.  Anything
            // still in _clientLockedIds but not in _clientApplied is
            // waiting for its Puck to appear locally.  Cheap walk —
            // usually empty.
            if (_clientLockedIds.Count == _clientApplied.Count) return;
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;
            foreach (var id in _clientLockedIds)
            {
                if (_clientApplied.Contains(id)) continue;
                var puck = FindPuckById(pm, id);
                if (puck == null) continue;
                ApplyIgnoreCollisionForAllPlayers(puck);
                _clientApplied.Add(id);
            }
        }

        private static void ApplyClientLock(ushort puckId, bool locked)
        {
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return;
            if (!locked)
            {
                _clientLockedIds.Remove(puckId);
                _clientApplied.Remove(puckId);
                var puck = FindPuckById(pm, puckId);
                if (puck != null) RestoreCollisionsForAllPlayers(puck);
                return;
            }
            _clientLockedIds.Add(puckId);
            var p = FindPuckById(pm, puckId);
            if (p != null)
            {
                ApplyIgnoreCollisionForAllPlayers(p);
                _clientApplied.Add(puckId);
            }
            // else: puck not yet replicated — DrainClientPuckLocks'
            // retry pass will pick it up on a later tick.
        }

        /// <summary>
        /// Wipe client-side lock state.  Called from ModPresence
        /// teardown so a reconnect doesn't carry stale lock ids from
        /// the previous server's NetworkObject namespace.
        /// </summary>
        public static void ResetClientState()
        {
            _clientLockedIds.Clear();
            _clientApplied.Clear();
        }

        private static Puck FindPuckById(PuckManager pm, ushort puckId)
        {
            foreach (var puck in pm.GetPucks())
            {
                if (puck == null) continue;
                if ((ushort)puck.NetworkObjectId == puckId) return puck;
            }
            return null;
        }

        /// <summary>
        /// Resolve every collider on the player body — including
        /// children (PlayerMesh capsule, groin, IK colliders).  The
        /// Stick is a SEPARATE GameObject (not a child of PlayerBody),
        /// so it's correctly excluded by this walk and stick-puck
        /// contacts continue to register via puck.StickCollider.
        ///
        /// MovingTarget uses this exact pattern against player bodies
        /// without issue.  An earlier attempt restricted this to
        /// root-only after a "couldn't move during curling" report,
        /// but that report turned out to be the
        /// CurlingDuel.SnapshotAndForceScales Vanilla-preset zeroing
        /// bug (now fixed) — the InChildren walk itself is safe.
        /// Restricting to root caused the lock to apply to nothing
        /// when the body's main capsule sits on a child, leaving the
        /// puck body-touchable post-release.
        /// </summary>
        private static Collider[] ResolveBodyColliders(PlayerBody body)
        {
            if (body == null) return null;
            return body.GetComponentsInChildren<Collider>(true);
        }

        private static void ApplyIgnoreCollisionForPair(Collider[] puckCols, PlayerBody body)
        {
            if (body == null || puckCols == null) return;
            var bodyCols = ResolveBodyColliders(body);
            ApplyIgnoreCollisionPairs(puckCols, bodyCols, true);
        }

        /// <summary>
        /// Apply / restore IgnoreCollision between the puck colliders
        /// and every collider on a player's Stick.  Stick is a
        /// separate GameObject from PlayerBody, so the body-walk
        /// doesn't reach it — without this branch the player's stick
        /// could still touch a released stone and trigger the
        /// CurlingDuel invalid-touch path.
        /// </summary>
        private static void ApplyIgnoreCollisionForStick(Collider[] puckCols, Stick stick)
        {
            if (stick == null || puckCols == null) return;
            var stickCols = stick.GetComponentsInChildren<Collider>(true);
            ApplyIgnoreCollisionPairs(puckCols, stickCols, true);
        }

        private static void ApplyIgnoreCollisionPairs(Collider[] a, Collider[] b, bool ignore)
        {
            if (a == null || b == null) return;
            for (int i = 0; i < a.Length; i++)
            {
                var ca = a[i];
                if (ca == null) continue;
                for (int j = 0; j < b.Length; j++)
                {
                    var cb = b[j];
                    if (cb == null) continue;
                    try { Physics.IgnoreCollision(ca, cb, ignore); }
                    catch { }
                }
            }
        }
    }
}
