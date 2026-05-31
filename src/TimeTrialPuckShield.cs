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
    /// healing: each Tick rebuilds the desired pair set and
    /// <see cref="IgnoreCollisionSet"/> applies the DIFFERENCE (only pairs
    /// that entered/left toggle), so a puck respawn, the trial ending, or a
    /// player leaving all resolve automatically — an empty set restores
    /// normal collisions.
    /// </summary>
    public static class TimeTrialPuckShield
    {
        // Differential ignore-pair tracker — pure restore (no puck-lock guard:
        // TimeTrial pucks are never taken over by PuckPlayerCollisionLock).
        private static readonly IgnoreCollisionSet _set = new IgnoreCollisionSet(128);

        // Scratch lists reused each Tick — non-allocating collider gathers.
        private static readonly List<Collider> _otherCols = new List<Collider>(16);
        private static readonly List<Collider> _scratch   = new List<Collider>(16);

        public static void Tick(HashSet<ulong> runnerIds)
        {
            if (!NetworkRoles.IsServer) return;

            _set.BeginFrame();
            if (runnerIds != null && runnerIds.Count > 0)
                Build(runnerIds);
            // Empty desired set ⇒ EndFrame restores everything (no runners
            // clears all shield pairs, as before).
            _set.EndFrame();
        }

        private static void Build(HashSet<ulong> runnerIds)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            var players = pm.GetPlayers();
            if (players == null) return;

            foreach (var runnerId in runnerIds)
            {
                var runner = pm.GetPlayerByClientId(runnerId);
                if (runner == null) continue;

                // TimeTrial spawns each racer's puck through the standard
                // per-player path, so the registry resolves the right puck
                // across respawns mid-run.
                Puck puck = PerPlayerConfigManager.TryGetPuck(runner);
                if (puck == null) continue;

                Collider puckIce = puck.IceCollider, puckStick = puck.StickCollider;
                if (puckIce == null && puckStick == null) continue;

                foreach (var other in players)
                {
                    if (other == null || other.OwnerClientId == runnerId) continue;

                    _otherCols.Clear();
                    if (other.PlayerBody != null)
                        other.PlayerBody.GetComponentsInChildren(true, _otherCols);
                    if (other.Stick != null)
                    {
                        other.Stick.GetComponentsInChildren(true, _scratch);
                        _otherCols.AddRange(_scratch);
                    }

                    for (int j = 0; j < _otherCols.Count; j++)
                    {
                        var cb = _otherCols[j];
                        _set.Want(puckIce,   cb);   // Want() null-checks both args
                        _set.Want(puckStick, cb);
                    }
                }
            }
        }

        /// <summary>Hard restore of every pair we currently hold —
        /// used on open-world teardown so no shield pair leaks past
        /// the next Update.</summary>
        public static void Clear() => _set.Clear();
    }
}
