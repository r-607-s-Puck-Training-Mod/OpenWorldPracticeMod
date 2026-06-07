using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Server-side "catch plane" / fall recovery for the open world.  The
    /// world has open edges and gaps a skating player can slide off; without
    /// this they fall forever and eventually drift past the networked position
    /// range, desyncing.
    ///
    /// Every <see cref="ScanIntervalSec"/> the server scans connected players
    /// and, for anyone whose body has dropped below <see cref="CatchPlaneY"/>,
    /// zeroes their momentum and teleports them back to spawn (their vanilla
    /// <see cref="Player.PlayerPosition"/>, falling back to the world origin).
    ///
    /// Implemented as a Y threshold rather than a physical trigger volume so it
    /// needs no collider sizing or collision-matrix wiring (which this codebase
    /// has repeatedly fought) and works regardless of the player body's
    /// collider layer.  Gated to
    /// <see cref="OpenWorldNetworkSync.ServerOpenWorldActive"/> — the vanilla
    /// rink is walled, so there's nothing to fall off there.
    /// </summary>
    public static class FallCatcher
    {
        // Y below which a player counts as "fell off the map".  The lowest
        // legitimate surface sits around y≈0 (platform + cave at ~0.05,
        // rapids/target at ~4), so -25 clears every playable spot by a wide
        // margin — no false positives — while still catching a fall early
        // enough to stay inside the open-world network position range.
        public const float CatchPlaneY = -25f;

        // The world origin is where the platform spawns (SpawnOpenWorld places
        // it at Vector3.zero, y=0.05).  Lifted so a caught player drops onto
        // the platform rather than spawning inside it.  Only used when a
        // player somehow has no PlayerPosition (spectator / odd state).
        private static readonly Vector3 OriginSpawn = new Vector3(0f, 1.5f, 0f);

        // Scan cadence.  Fall recovery doesn't need per-frame response and the
        // scan walks every player, so keep it off the per-frame path.  At a
        // fast fall (~30 m/s) a quarter-second adds <8 m past the threshold —
        // still well inside the networked range.
        private const float ScanIntervalSec = 0.25f;
        private static float _nextScanAbs;

        public static void Reset() { _nextScanAbs = 0f; }

        public static void TickServer()
        {
            if (!NetworkRoles.IsServer) return;
            if (!OpenWorldNetworkSync.ServerOpenWorldActive) return;
            float now = Time.time;
            if (now < _nextScanAbs) return;
            _nextScanAbs = now + ScanIntervalSec;

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Defensive: this runs inside the per-frame server tick, which must
            // not throw past here (it would break the rest of Update for the
            // frame).  Snapshot the roster so a concurrent join/leave can't
            // invalidate the enumerator mid-scan, and swallow anything else.
            List<Player> players;
            try { players = new List<Player>(pm.GetPlayers()); }
            catch { return; }

            foreach (var p in players)
            {
                if (p == null) continue;
                // Need a real, in-world body — skip spectators / no-body /
                // replay players (they're not subject to falling).
                if (p.PlayerBody == null) continue;
                if (p.IsReplay != null && p.IsReplay.Value) continue;

                Transform body = p.PlayerBody.transform;
                if (body == null || body.position.y >= CatchPlaneY) continue;

                ReturnToSpawn(p);
            }
        }

        private static void ReturnToSpawn(Player p)
        {
            try
            {
                if (p.PlayerPosition != null && p.PlayerPosition.transform != null)
                    PerPlayerConfigManager.TeleportToPlayerPosition(p);
                else
                    PerPlayerConfigManager.TeleportPlayerTo(p, OriginSpawn, Quaternion.identity);

                // Belt-and-suspenders: a high downward fall velocity must be
                // fully killed even if the underlying Server_Teleport leaves
                // it intact, or the player keeps plummeting after the snap-back
                // and trips the catch plane again next scan.
                var rb = p.PlayerBody.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.linearVelocity  = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }

                try
                {
                    PuckAttackBehaviour.Instance?.SendOwpFeedbackPublic(
                        "You fell off the map — returned to spawn.", p.OwnerClientId);
                }
                catch { }

                Debug.Log("[OWP] FallCatcher returned client " + p.OwnerClientId
                          + " to spawn (fell below y=" + CatchPlaneY + ").");
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] FallCatcher return failed: " + ex.Message);
            }
        }
    }
}
