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
    /// each running activity).  Fully self-healing: every Tick restores
    /// the pairs it set last frame and re-derives the current set from
    /// scratch, so a turn change, a player leaving, a puck respawn, or
    /// the activity ending all resolve automatically — an empty set
    /// restores normal collisions.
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
        // Body-vs-other pairs we set to ignore last frame (always safe to
        // restore — the puck lock never manages body-vs-body).
        private static readonly List<KeyValuePair<Collider, Collider>> _bodyPairs
            = new List<KeyValuePair<Collider, Collider>>(128);

        // Puck-vs-other pairs, tracked with their puck so restore can be
        // skipped while the puck lock owns the puck (LockedFromPlayers).
        private struct PuckPair { public Puck Puck; public Collider A; public Collider B; }
        private static readonly List<PuckPair> _puckPairs = new List<PuckPair>(128);

        // Scratch lists reused each Tick to avoid per-frame List churn on
        // the collider gathers (the arrays from GetComponentsInChildren
        // still allocate, matching the existing lock code).
        private static readonly List<Collider> _protCols  = new List<Collider>(16);
        private static readonly List<Collider> _otherCols = new List<Collider>(16);

        public static void Tick(HashSet<ulong> protectedIds)
        {
            if (!NetworkRoles.IsServer) return;

            RestoreLastFrame();

            if (protectedIds == null || protectedIds.Count == 0) return;
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            var players = pm.GetPlayers();
            if (players == null) return;

            foreach (var prot in protectedIds)
            {
                var p = pm.GetPlayerByClientId(prot);
                if (p == null) continue;

                // Gather the protected player's body colliders.
                _protCols.Clear();
                if (p.PlayerBody != null)
                {
                    var bc = p.PlayerBody.GetComponentsInChildren<Collider>(true);
                    if (bc != null) _protCols.AddRange(bc);
                }
                int bodyColCount = _protCols.Count;

                // Their puck — only protect it here while it's NOT yet
                // lock-held (still in the queue).  Once the puck lock owns
                // it (post-release, vs ALL) we leave it alone.  Curling
                // stones bypass the per-player registry, so fall back to
                // the curling active stone when TryGetPuck finds nothing.
                Puck puck = PerPlayerConfigManager.TryGetPuck(p)
                            ?? CurlingDuel.GetActiveStoneIfThrower(prot);
                bool puckEligible = false;
                if (puck != null)
                {
                    var pe = puck.GetComponent<PuckExtras>();
                    bool lockHeld = pe != null && pe.LockedFromPlayers;
                    if (!lockHeld)
                    {
                        if (puck.IceCollider   != null) _protCols.Add(puck.IceCollider);
                        if (puck.StickCollider != null) _protCols.Add(puck.StickCollider);
                        puckEligible = _protCols.Count > bodyColCount;
                    }
                }

                if (_protCols.Count == 0) continue;

                foreach (var other in players)
                {
                    if (other == null || other.OwnerClientId == prot) continue;
                    _otherCols.Clear();
                    if (other.PlayerBody != null)
                    {
                        var oc = other.PlayerBody.GetComponentsInChildren<Collider>(true);
                        if (oc != null) _otherCols.AddRange(oc);
                    }
                    if (other.Stick != null)
                    {
                        var sc = other.Stick.GetComponentsInChildren<Collider>(true);
                        if (sc != null) _otherCols.AddRange(sc);
                    }
                    if (_otherCols.Count == 0) continue;

                    // Body colliders are [0, bodyColCount); puck colliders
                    // (if eligible) are [bodyColCount, end).
                    for (int i = 0; i < _protCols.Count; i++)
                    {
                        var ca = _protCols[i];
                        if (ca == null) continue;
                        bool isPuckCol = i >= bodyColCount;
                        for (int j = 0; j < _otherCols.Count; j++)
                        {
                            var cb = _otherCols[j];
                            if (cb == null) continue;
                            try { Physics.IgnoreCollision(ca, cb, true); } catch { continue; }
                            if (isPuckCol && puckEligible)
                                _puckPairs.Add(new PuckPair { Puck = puck, A = ca, B = cb });
                            else
                                _bodyPairs.Add(new KeyValuePair<Collider, Collider>(ca, cb));
                        }
                    }
                }
            }
        }

        /// <summary>Hard restore of every pair we currently hold — used on
        /// teardown.  Skips puck pairs the lock now owns (same rule as the
        /// per-frame restore) so a thrown, lock-held puck stays untouchable.</summary>
        public static void Clear() => RestoreLastFrame();

        private static void RestoreLastFrame()
        {
            for (int i = 0; i < _bodyPairs.Count; i++)
            {
                var pair = _bodyPairs[i];
                if (pair.Key == null || pair.Value == null) continue;
                try { Physics.IgnoreCollision(pair.Key, pair.Value, false); } catch { }
            }
            _bodyPairs.Clear();

            for (int i = 0; i < _puckPairs.Count; i++)
            {
                var pp = _puckPairs[i];
                if (pp.A == null || pp.B == null) continue;
                // If the puck lock has taken this puck over since we set the
                // pair, DON'T restore — the lock applied its ignore once
                // and won't re-assert, so un-ignoring here would leave a
                // thrown puck body-touchable.
                if (pp.Puck != null)
                {
                    var pe = pp.Puck.GetComponent<PuckExtras>();
                    if (pe != null && pe.LockedFromPlayers) continue;
                }
                try { Physics.IgnoreCollision(pp.A, pp.B, false); } catch { }
            }
            _puckPairs.Clear();
        }
    }
}
