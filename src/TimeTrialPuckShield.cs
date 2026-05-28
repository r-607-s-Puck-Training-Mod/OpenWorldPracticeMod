using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// During an active TimeTrial run, the racer's PUCK is made
    /// untouchable by every OTHER player's body + stick so bystanders
    /// (or other racers) can't shoot or bump the puck off-course.
    /// The racer's OWN body + stick still interact with their puck
    /// normally — they need to handle it through the gates.
    ///
    /// Distinct from <see cref="TurnImmunity"/> (which also protects
    /// the active thrower's BODY — TimeTrial racers can still be
    /// body-checked) and from <see cref="PuckPlayerCollisionLock"/>
    /// (one-time post-release lock vs ALL players including the
    /// owner — wrong for TimeTrial where the owner needs continuous
    /// puck contact across multiple gate crossings).
    ///
    /// Driven once per server frame by <see cref="PuckAttackBehaviour"/>
    /// with the set of currently-racing client ids (collected from
    /// <see cref="TimeTrial.CollectProtectedRunners"/>).  Fully self-
    /// healing: every Tick restores last frame's pairs and re-derives
    /// the current set from scratch, so a puck respawn, the trial
    /// ending, or a player leaving all resolve automatically — an
    /// empty set restores normal collisions.
    /// </summary>
    public static class TimeTrialPuckShield
    {
        private struct Pair { public Collider A; public Collider B; }
        private static readonly List<Pair> _pairs = new List<Pair>(128);

        // Scratch lists reused each Tick to avoid per-frame List churn.
        private static readonly List<Collider> _puckCols  = new List<Collider>(4);
        private static readonly List<Collider> _otherCols = new List<Collider>(16);

        public static void Tick(HashSet<ulong> runnerIds)
        {
            if (!NetworkRoles.IsServer) return;

            RestoreLastFrame();

            if (runnerIds == null || runnerIds.Count == 0) return;
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            var players = pm.GetPlayers();
            if (players == null) return;

            foreach (var runnerId in runnerIds)
            {
                var runner = pm.GetPlayerByClientId(runnerId);
                if (runner == null) continue;

                // TimeTrial spawns each racer's puck through the
                // standard per-player path, so the registry resolves
                // the right puck across respawns mid-run.
                Puck puck = PerPlayerConfigManager.TryGetPuck(runner);
                if (puck == null) continue;

                _puckCols.Clear();
                if (puck.IceCollider   != null) _puckCols.Add(puck.IceCollider);
                if (puck.StickCollider != null) _puckCols.Add(puck.StickCollider);
                if (_puckCols.Count == 0) continue;

                foreach (var other in players)
                {
                    if (other == null || other.OwnerClientId == runnerId) continue;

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

                    for (int i = 0; i < _puckCols.Count; i++)
                    {
                        var ca = _puckCols[i];
                        if (ca == null) continue;
                        for (int j = 0; j < _otherCols.Count; j++)
                        {
                            var cb = _otherCols[j];
                            if (cb == null) continue;
                            try { Physics.IgnoreCollision(ca, cb, true); }
                            catch { continue; }
                            _pairs.Add(new Pair { A = ca, B = cb });
                        }
                    }
                }
            }
        }

        /// <summary>Hard restore of every pair we currently hold —
        /// used on open-world teardown so no shield pair leaks past
        /// the next Update.</summary>
        public static void Clear() => RestoreLastFrame();

        private static void RestoreLastFrame()
        {
            for (int i = 0; i < _pairs.Count; i++)
            {
                var pair = _pairs[i];
                if (pair.A == null || pair.B == null) continue;
                try { Physics.IgnoreCollision(pair.A, pair.B, false); } catch { }
            }
            _pairs.Clear();
        }
    }
}
