using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// During an activity turn, the active thrower's BODY and PUCK are
    /// made untouchable by every OTHER player (their body + stick) so
    /// nobody can body-check the thrower or bump their puck while they
    /// set up / throw.  Applies to darts, skeeball, and curling — NOT
    /// TimeTrial.  Server-only.
    ///
    /// Driven once per server frame by <see cref="PuckAttackBehaviour"/>
    /// with the set of currently-protected client ids (collected from
    /// each running activity).  Fully self-healing: each Tick rebuilds the
    /// desired pair set from scratch and <see cref="IgnoreCollisionSet"/>
    /// applies the DIFFERENCE — only pairs that entered/left get toggled, so
    /// a turn change, a player leaving, a puck respawn, or the activity
    /// ending all resolve automatically, and an empty set restores normal
    /// collisions.  (The earlier implementation restored + re-applied every
    /// pair every frame, which is what the diff replaced.)
    ///
    /// Ordering: Tick MUST run BEFORE <see cref="PuckPlayerCollisionLock.Tick"/>.
    /// The lock owns the puck-vs-ALL state once a puck leaves its queue
    /// (and applies it ONCE, not every frame).  So:
    ///   * BODY pairs are exclusively ours — the lock never touches
    ///     body-vs-body — and are always restored.
    ///   * PUCK pairs (active puck vs others) are applied only while the
    ///     puck is NOT lock-held (i.e. still in the queue); once the lock
    ///     takes it over (<see cref="PuckExtras.LockedFromPlayers"/>) we
    ///     stop touching it AND skip restoring those pairs, so we never
    ///     undo the lock's one-shot ignore and leave a thrown puck
    ///     body-touchable.
    /// </summary>
    public static class TurnImmunity
    {
        // Differential ignore-pair tracker.  Body pairs are added unguarded
        // (always restorable — the puck lock never manages body-vs-body); the
        // protected puck's pairs are added GUARDED by the puck so that once the
        // one-shot lock takes the puck over (LockedFromPlayers) we relinquish
        // those pairs without un-ignoring them — exactly the old skip-restore
        // rule, now expressed via the guard in IgnoreCollisionSet.
        private static readonly IgnoreCollisionSet _set = new IgnoreCollisionSet(256);

        // Scratch lists reused each Tick — gathered with the non-allocating
        // GetComponentsInChildren(List) overload so there's no per-frame array
        // churn from the collider walks.
        private static readonly List<Collider> _protBody  = new List<Collider>(16);
        private static readonly List<Collider> _otherCols = new List<Collider>(16);
        private static readonly List<Collider> _scratch   = new List<Collider>(16);

        public static void Tick(HashSet<ulong> protectedIds)
        {
            if (!NetworkRoles.IsServer) return;

            _set.BeginFrame();
            if (protectedIds != null && protectedIds.Count > 0)
                Build(protectedIds);
            // Empty desired set ⇒ EndFrame restores everything (an empty
            // protected set therefore clears all pairs, as before).
            _set.EndFrame();
        }

        private static void Build(HashSet<ulong> protectedIds)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            var players = pm.GetPlayers();
            if (players == null) return;

            foreach (var prot in protectedIds)
            {
                var p = pm.GetPlayerByClientId(prot);
                if (p == null) continue;

                // Protected player's body colliders (non-allocating fill).
                _protBody.Clear();
                if (p.PlayerBody != null)
                    p.PlayerBody.GetComponentsInChildren(true, _protBody);

                // Their puck — only protect it here while it's NOT yet
                // lock-held (still in the queue).  Once the puck lock owns it
                // (post-release, vs ALL) we leave it alone.  Curling stones
                // bypass the per-player registry, so fall back to the curling
                // active stone when TryGetPuck finds nothing.
                Puck puck = PerPlayerConfigManager.TryGetPuck(p)
                            ?? CurlingDuel.GetActiveStoneIfThrower(prot);
                Collider puckIce = null, puckStick = null;
                if (puck != null)
                {
                    var pe = puck.GetComponent<PuckExtras>();
                    bool lockHeld = pe != null && pe.LockedFromPlayers;
                    if (!lockHeld)
                    {
                        puckIce   = puck.IceCollider;
                        puckStick = puck.StickCollider;
                    }
                }

                if (_protBody.Count == 0 && puckIce == null && puckStick == null) continue;

                foreach (var other in players)
                {
                    if (other == null || other.OwnerClientId == prot) continue;

                    _otherCols.Clear();
                    if (other.PlayerBody != null)
                        other.PlayerBody.GetComponentsInChildren(true, _otherCols);
                    if (other.Stick != null)
                    {
                        other.Stick.GetComponentsInChildren(true, _scratch);
                        _otherCols.AddRange(_scratch);
                    }
                    if (_otherCols.Count == 0) continue;

                    for (int j = 0; j < _otherCols.Count; j++)
                    {
                        var cb = _otherCols[j];
                        if (cb == null) continue;

                        // Body pairs — unguarded (always restorable).
                        for (int i = 0; i < _protBody.Count; i++)
                            _set.Want(_protBody[i], cb);

                        // Puck pairs — guarded by the puck so they're
                        // relinquished (not un-ignored) once the lock owns it.
                        _set.Want(puckIce,   cb, puck);
                        _set.Want(puckStick, cb, puck);
                    }
                }
            }
        }

        /// <summary>Hard restore of every pair we currently hold — used on
        /// teardown.  Skips puck pairs the lock now owns (the guard rule) so a
        /// thrown, lock-held puck stays untouchable.</summary>
        public static void Clear() => _set.Clear();
    }
}
