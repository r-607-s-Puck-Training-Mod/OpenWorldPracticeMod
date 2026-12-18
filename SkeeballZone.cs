using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side trigger volume attached to one of the three skeeball
    /// scoring zones (pink = 1000, blue = 5000, green = 10000).  The zones
    /// live inside the artist's <c>platformnc</c> prefab — invisible
    /// (MeshRenderer disabled) and physically non-colliding by default
    /// because platformnc is the "non-collision dressing" prefab.
    ///
    /// <see cref="PuckAttackBehaviour.SpawnSkeeballZonesServer"/> spawns a
    /// hidden server-side copy of platformnc and walks every Renderer:
    /// when it finds one whose GameObject name maps to a point value
    /// (see <see cref="PointsForName"/>) it replaces any pre-existing
    /// collider with a convex trigger MeshCollider sourced from the
    /// same mesh and attaches this component.  The rest of the
    /// platformnc instance stays inert (no colliders, renderers off).
    ///
    /// Forwards hits to <see cref="SkeeballDuel.OnPuckHit"/>, which gates
    /// scoring on an active duel — outside a duel, pucks pass through
    /// silently.
    /// </summary>
    public class SkeeballZone : MonoBehaviour
    {
        public int Points;

        // How long the score-glow halo lingers over a disc after a hit
        // before the server despawns it.  Short pulse — long enough to
        // read as "that disc just lit up", gone before the next throw.
        private const float GlowLingerSec = 1.2f;

        // Cached collider for disc-geometry lookups (the SkeeballZone
        // component lives on the same GameObject as its trigger collider —
        // see SpawnSkeeballZonesServer).  Resolved lazily on first hit.
        private Collider _zoneCollider;
        private Collider ZoneCollider =>
            _zoneCollider != null ? _zoneCollider : (_zoneCollider = GetComponent<Collider>());

        // World centre of this disc (collider AABB centre), used to anchor
        // the score-glow over the disc rather than over the puck.
        private Vector3 DiscCenter()
        {
            var c = ZoneCollider;
            return c != null ? c.bounds.center : transform.position;
        }
        // Disc diameter (max of the AABB's horizontal axes) so the glow
        // halo can be sized to roughly match the disc it sits on.
        private float DiscDiameter()
        {
            var c = ZoneCollider;
            if (c == null) return 1f;
            Vector3 s = c.bounds.size;
            return Mathf.Max(s.x, s.z);
        }

        /// <summary>
        /// Map a GameObject name to its point value.  EXACT match
        /// (case-insensitive, "(Instance)" suffix stripped) on the
        /// keyword: "pink"/"blue"/"green" or "1000"/"5000"/"10000".
        /// Substring matching was too permissive — a parent GO named
        /// "ScoreZones_Green" would match "green" and wire the whole
        /// board as a single 10000 trigger.  Returns 0 for non-
        /// matches; caller treats that as "not a scoring zone".
        /// </summary>
        public static int PointsForName(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            string n = name.Trim().ToLowerInvariant();
            // Strip Unity's runtime "(Instance)" suffix in case the
            // GameObject ended up cloned with that suffix appended.
            if (n.EndsWith(" (instance)"))
                n = n.Substring(0, n.Length - 11).TrimEnd();
            switch (n)
            {
                case "pink":  case "1000":  return 1000;
                case "blue":  case "5000":  return 5000;
                case "green": case "10000": return 10000;
            }
            return 0;
        }

        void OnTriggerEnter(Collider other)
        {
            if (!NetworkRoles.IsServer) return;
            if (other == null || Points <= 0) return;

            // Match any puck that overlaps the trigger.  GetComponentInParent
            // handles cases where the puck's collider sits on a child GO
            // (Puck prefab has a separate NetSphereCollider).
            var puck = other.GetComponentInParent<Puck>();
            if (puck == null) return;

            Debug.Log("[OWP] SkeeballZone hit — points=" + Points
                      + " zone=" + name
                      + " puck=" + puck.name
                      + " active=" + SkeeballDuel.IsActive);

            // Disc geometry for the score-glow + (in-duel) for OnPuckHit to
            // anchor its own glow over the disc.  Computed once here so both
            // paths share it.
            Vector3 discCenter = DiscCenter();
            float   discDia    = DiscDiameter();

            SkeeballDuel.OnPuckHit(puck, Points, discCenter, discDia);

            // Open-world casual play (no active duel): still pop the score
            // over the puck for any owned per-player puck — same "works
            // outside the minigame" behaviour as the dartboard markers.
            // In-duel pops + glows are emitted inside OnPuckHit where the
            // score is actually credited; out here we light the disc only
            // when the dedup'd pop actually fires.
            if (!SkeeballDuel.IsActive && OpenWorldPop(puck, Points))
                EmitZoneGlow(discCenter, discDia, Points);
        }

        /// <summary>
        /// Light a scoring disc with a brief glow halo (the same procedural
        /// additive glow the dartboard markers use), tinted to the zone via
        /// <see cref="SkeeballDuel.PopColor"/>.  Server-only: spawns the
        /// synthetic <see cref="PropType.SkeeballGlow"/> prop over the disc,
        /// carrying the points value in the owner field so the client can
        /// pick the matching colour, then schedules its despawn after a
        /// short pulse.  Called from both the in-duel scoring path
        /// (<see cref="SkeeballDuel.OnPuckHit"/>) and the open-world path
        /// above, so discs glow in or out of a minigame.
        /// </summary>
        public static void EmitZoneGlow(Vector3 discCenter, float discDiameter, int points)
        {
            if (!NetworkRoles.IsServer || points <= 0) return;

            // The halo renders a few × the anchor's scale (see
            // AttachGlowHalo), so size the anchor down from the disc
            // diameter to land the glow a touch larger than the disc face.
            float glowDia = Mathf.Clamp(discDiameter, 0.3f, 4f) * 0.4f;
            Vector3 pos = discCenter + Vector3.up * 0.12f;   // float just above the face
            Quaternion rot = Quaternion.identity;
            ushort propId = PuckAttackBehaviour._nextPropId++;

            // Host renders locally (CMM doesn't loop back to the sender);
            // a dedicated server has nothing to draw, so gate the local
            // build on ShouldRenderVisuals exactly like the dart markers.
            var inst = PuckAttackBehaviour.Instance;
            if (NetworkRoles.ShouldRenderVisuals && inst != null)
                inst.ApplyPropSpawnClientSide(propId, Net.PropType.SkeeballGlow,
                    pos, rot, glowDia, (ulong)points);
            OpenWorldNetworkSync.BroadcastPropSpawn(propId, Net.PropType.SkeeballGlow,
                pos, rot, glowDia, (ulong)points);

            ScheduleGlowDespawn(propId, GlowLingerSec);
        }

        private static void ScheduleGlowDespawn(ushort propId, float delay)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst != null && inst.isActiveAndEnabled)
                inst.StartCoroutine(GlowDespawnCoroutine(propId, delay));
            else
                DespawnGlow(propId);   // no coroutine host (mid-teardown) — drop now
        }

        private static System.Collections.IEnumerator GlowDespawnCoroutine(ushort propId, float delay)
        {
            yield return new WaitForSeconds(delay);
            DespawnGlow(propId);
        }

        private static void DespawnGlow(ushort propId)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst != null) inst.ApplyPropDespawnClientSide(propId);
            OpenWorldNetworkSync.BroadcastPropDespawn(propId);
        }

        // Per-puck dedup for the open-world pop.  The scoring discs overlap
        // (the big 1000 base disc sits under the 5000 / 10000 discs), so one
        // throw can trip several zones within a few frames — keyed by puck
        // NetworkObjectId, we suppress repeats inside a short window unless a
        // HIGHER zone fires (then we upgrade the shown number), mirroring the
        // in-duel cooldown/upgrade logic.
        private static readonly Dictionary<ushort, float> _owPopUntil = new Dictionary<ushort, float>();
        private static readonly Dictionary<ushort, int>   _owPopLast  = new Dictionary<ushort, int>();
        private const float OwPopCooldownSec = 1.5f;
        // Periodic sweep so the dedup maps (keyed by puck NetworkObjectId)
        // don't accumulate dead entries across a long open-world session —
        // pucks spawn and despawn constantly and never get an explicit
        // teardown hook here (unlike SkeeballDuel._shotMiss).
        private const float OwPopSweepIntervalSec = 30f;
        private static float _owPopNextSweepAbs;
        private static readonly List<ushort> _owPopExpiredScratch = new List<ushort>();

        // Returns true when a pop actually fired (a fresh hit, or an
        // upgrade to a higher zone) so the caller knows to light the disc;
        // false when the hit was suppressed by the dedup window.
        private static bool OpenWorldPop(Puck puck, int points)
        {
            if (puck == null || points <= 0) return false;
            if (!PerPlayerConfigManager.TryGetPuckOwner(puck, out _)) return false;  // owned pucks only

            ushort key = (ushort)puck.NetworkObjectId;
            float now = Time.time;
            PruneOwPopMaps(now);
            if (_owPopUntil.TryGetValue(key, out var until) && now < until
                && _owPopLast.TryGetValue(key, out var last) && points <= last)
                return false;   // same or lower zone within the window — suppress

            _owPopUntil[key] = now + OwPopCooldownSec;
            _owPopLast[key]  = points;
            try
            {
                OpenWorldNetworkSync.PopOverPuck(key, puck.transform.position,
                    "+" + points, SkeeballDuel.PopColor(points));
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] SkeeballZone open-world pop failed: " + ex.Message); }
            return true;
        }

        // Drop dedup entries whose cooldown window has expired — anything past
        // the window is dead weight.  Rate-limited so it's cheap to call on
        // every hit.
        private static void PruneOwPopMaps(float now)
        {
            if (now < _owPopNextSweepAbs) return;
            _owPopNextSweepAbs = now + OwPopSweepIntervalSec;
            if (_owPopUntil.Count == 0) return;

            _owPopExpiredScratch.Clear();
            foreach (var kv in _owPopUntil)
                if (now >= kv.Value) _owPopExpiredScratch.Add(kv.Key);
            foreach (var k in _owPopExpiredScratch)
            {
                _owPopUntil.Remove(k);
                _owPopLast.Remove(k);
            }
            _owPopExpiredScratch.Clear();
        }
    }
}
