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
    /// Tick rebuilds the desired pair set and <see cref="IgnoreCollisionSet"/>
    /// applies the DIFFERENCE (only pairs that entered/left toggle), so a
    /// puck despawn / stick respawn / minigame end all resolve automatically
    /// (an empty set restores all normal collisions).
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
        // Differential ignore-pair tracker: only toggles pairs that actually
        // entered / left the set, instead of restoring + reapplying everything
        // every frame.  No curling-stone guard needed — this layer never
        // overlaps the puck lock (it's puck×puck and stick×stick only).
        private static readonly IgnoreCollisionSet _set = new IgnoreCollisionSet(256);

        // Scratch lists reused each Tick to avoid per-frame churn.
        private static readonly List<Puck>  _pucks  = new List<Puck>(16);
        private static readonly List<Stick> _sticks = new List<Stick>(8);
        // One reusable collider buffer per stick slot, so the stick colliders
        // are gathered ONCE per frame (non-allocating GetComponentsInChildren
        // overload) instead of re-fetched inside the O(N²) pairing loop.
        private static readonly List<List<Collider>> _stickCols = new List<List<Collider>>(8);

        public static void Tick()
        {
            if (!NetworkRoles.IsServer) return;

            _set.BeginFrame();

            bool anyMinigameActive = DartsDuel.IsActive
                                  || SkeeballDuel.IsActive
                                  || CurlingDuel.IsActive
                                  || TimeTrial.IsActive
                                  || ParkourMinigame.IsActive;
            if (anyMinigameActive)
            {
                BuildPuckPairs();
                BuildStickPairs();
            }

            // Empty desired set ⇒ EndFrame restores everything we held, so the
            // "no minigame active" path falls out here with all pairs cleared.
            _set.EndFrame();
        }

        // Puck-puck pairs.  Skip the pair when BOTH are curling stones
        // (takeouts must still work).  Mixed pairs (stone × non-stone puck)
        // are ignored so a stray practice puck can't disrupt curling.
        private static void BuildPuckPairs()
        {
            var puckMgr = GameApi.Find<PuckManager>();
            if (puckMgr == null) return;

            _pucks.Clear();
            foreach (var puck in GameApi.GetPucks())
                if (puck != null) _pucks.Add(puck);

            for (int i = 0; i < _pucks.Count; i++)
            {
                var a = _pucks[i];
                bool aIsStone = IsCurlingStone(a);
                Collider aIce = a.IceCollider, aStick = a.StickCollider;
                if (aIce == null && aStick == null) continue;

                for (int j = i + 1; j < _pucks.Count; j++)
                {
                    var b = _pucks[j];
                    // Curling-stone × curling-stone stays collidable.
                    if (aIsStone && IsCurlingStone(b)) continue;

                    Collider bIce = b.IceCollider, bStick = b.StickCollider;
                    // Want() null-checks each collider internally.
                    _set.Want(aIce,   bIce);
                    _set.Want(aIce,   bStick);
                    _set.Want(aStick, bIce);
                    _set.Want(aStick, bStick);
                }
            }
        }

        // Stick-stick pairs.  Every player's stick vs every other player's
        // stick — no exceptions.
        private static void BuildStickPairs()
        {
            var playerMgr = GameApi.Players;
            if (playerMgr == null) return;

            _sticks.Clear();
            foreach (var pl in playerMgr.GetPlayers())
                if (pl != null && pl.Stick != null) _sticks.Add(pl.Stick);

            int n = _sticks.Count;
            while (_stickCols.Count < n) _stickCols.Add(new List<Collider>(8));

            // Resolve each stick's colliders ONCE (the non-allocating overload
            // clears + fills the reused buffer).
            for (int i = 0; i < n; i++)
                _sticks[i].GetComponentsInChildren(true, _stickCols[i]);

            for (int i = 0; i < n; i++)
            {
                var aCols = _stickCols[i];
                if (aCols.Count == 0) continue;
                for (int j = i + 1; j < n; j++)
                {
                    var bCols = _stickCols[j];
                    if (bCols.Count == 0) continue;
                    for (int x = 0; x < aCols.Count; x++)
                    for (int y = 0; y < bCols.Count; y++)
                        _set.Want(aCols[x], bCols[y]);
                }
            }
        }

        /// <summary>Hard restore on open-world teardown so no
        /// ignore-collision pair leaks past destruction of the
        /// underlying GameObjects.</summary>
        public static void Clear() => _set.Clear();

        private static bool IsCurlingStone(Puck puck)
        {
            if (puck == null) return false;
            var extras = puck.GetComponent<PuckExtras>();
            return extras != null && extras.IsCurlingStone;
        }
    }
}
