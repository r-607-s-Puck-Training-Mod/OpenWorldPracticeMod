using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// While ANY minigame is active (darts / skeeball / curling /
    /// TimeTrial), make every PUCK pass through every other puck and
    /// every STICK pass through every other stick.  Stops players
    /// from griefing each other by deflecting an opponent's puck with
    /// their own, or swatting/blocking another player's stick.
    ///
    /// EXCEPTION: curling-stone × curling-stone pairs stay collidable
    /// — stone-on-stone takeouts are a core curling mechanic.  A
    /// stone vs a non-curling puck is still IGNORED (a stray puck
    /// shouldn't disrupt curling).  Curling stones are tagged via
    /// <see cref="PuckExtras.IsCurlingStone"/> at spawn.
    ///
    /// Driven once per server frame from
    /// <see cref="PuckAttackBehaviour.Update"/>.  Self-healing: every
    /// Tick restores last frame's pairs and re-derives the current
    /// set, so a puck despawn / stick respawn / minigame end all
    /// resolve automatically (an empty set restores all normal
    /// collisions).
    ///
    /// Distinct from <see cref="TurnImmunity"/> (active-thrower
    /// puck+body protection vs OTHER players, turn-based activities
    /// only), <see cref="PuckPlayerCollisionLock"/> (one-time post-
    /// release puck-vs-ALL lock for thrown activity pucks), and
    /// <see cref="TimeTrialPuckShield"/> (each racer's puck vs other
    /// players' bodies/sticks).  Those three deal with puck × player
    /// pairs; this one is the orthogonal puck × puck and stick ×
    /// stick layer.
    /// </summary>
    public static class MinigameContactDisabler
    {
        private struct Pair { public Collider A; public Collider B; }
        private static readonly List<Pair> _pairs = new List<Pair>(256);

        // Scratch lists reused each Tick to avoid per-frame churn.
        private static readonly List<Puck>  _pucks  = new List<Puck>(16);
        private static readonly List<Stick> _sticks = new List<Stick>(8);

        public static void Tick()
        {
            if (!NetworkRoles.IsServer) return;

            RestoreLastFrame();

            bool anyMinigameActive = DartsDuel.IsActive
                                  || SkeeballDuel.IsActive
                                  || CurlingDuel.IsActive
                                  || TimeTrial.IsActive;
            if (!anyMinigameActive) return;

            // Puck-puck pairs.  Skip the pair when BOTH are curling
            // stones (takeouts must still work).  Mixed pairs (stone ×
            // non-stone puck) are ignored so a stray practice puck
            // can't disrupt curling.
            var puckMgr = MonoBehaviourSingleton<PuckManager>.Instance;
            if (puckMgr != null)
            {
                _pucks.Clear();
                foreach (var puck in puckMgr.GetPucks())
                    if (puck != null) _pucks.Add(puck);

                for (int i = 0; i < _pucks.Count; i++)
                {
                    var a = _pucks[i];
                    bool aIsStone = IsCurlingStone(a);
                    var aCols = ResolvePuckColliders(a);
                    if (aCols == null) continue;

                    for (int j = i + 1; j < _pucks.Count; j++)
                    {
                        var b = _pucks[j];
                        bool bIsStone = IsCurlingStone(b);
                        // Curling-stone × curling-stone stays
                        // collidable — takeouts are core curling.
                        if (aIsStone && bIsStone) continue;

                        var bCols = ResolvePuckColliders(b);
                        if (bCols == null) continue;
                        ApplyIgnoreCollisionPairs(aCols, bCols);
                    }
                }
            }

            // Stick-stick pairs.  Every player's stick vs every other
            // player's stick — no exceptions.
            var playerMgr = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (playerMgr != null)
            {
                _sticks.Clear();
                foreach (var pl in playerMgr.GetPlayers())
                    if (pl != null && pl.Stick != null) _sticks.Add(pl.Stick);

                for (int i = 0; i < _sticks.Count; i++)
                {
                    var aCols = _sticks[i].GetComponentsInChildren<Collider>(true);
                    if (aCols == null || aCols.Length == 0) continue;
                    for (int j = i + 1; j < _sticks.Count; j++)
                    {
                        var bCols = _sticks[j].GetComponentsInChildren<Collider>(true);
                        if (bCols == null || bCols.Length == 0) continue;
                        ApplyIgnoreCollisionPairs(aCols, bCols);
                    }
                }
            }
        }

        /// <summary>Hard restore on open-world teardown so no
        /// ignore-collision pair leaks past destruction of the
        /// underlying GameObjects.</summary>
        public static void Clear() => RestoreLastFrame();

        private static bool IsCurlingStone(Puck puck)
        {
            if (puck == null) return false;
            var extras = puck.GetComponent<PuckExtras>();
            return extras != null && extras.IsCurlingStone;
        }

        // Match the puck-collider set the rest of the system uses
        // (IceCollider + StickCollider; NetSphereCollider is a trigger
        // for goal-net detection and is correctly excluded).
        private static Collider[] ResolvePuckColliders(Puck puck)
        {
            if (puck == null) return null;
            var list = new List<Collider>(2);
            if (puck.IceCollider   != null) list.Add(puck.IceCollider);
            if (puck.StickCollider != null) list.Add(puck.StickCollider);
            if (list.Count > 0) return list.ToArray();
            return puck.GetComponents<Collider>();
        }

        private static void ApplyIgnoreCollisionPairs(Collider[] a, Collider[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                var ca = a[i];
                if (ca == null) continue;
                for (int j = 0; j < b.Length; j++)
                {
                    var cb = b[j];
                    if (cb == null) continue;
                    try { Physics.IgnoreCollision(ca, cb, true); }
                    catch { continue; }
                    _pairs.Add(new Pair { A = ca, B = cb });
                }
            }
        }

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
