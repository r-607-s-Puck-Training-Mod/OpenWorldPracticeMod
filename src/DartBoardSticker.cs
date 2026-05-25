using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side component attached to every collider GameObject under the
    /// dartboard minigame prefab.  When an OWNED per-player puck contacts a
    /// collider:
    ///   1. Snaps the puck to the contact point + tiny inward offset,
    ///      zeroes velocity, flips it kinematic — i.e. sticks the puck
    ///      like a dart.  Position is held by the kinematic Rigidbody;
    ///      the puck is NOT parented to the dartboard (parenting would
    ///      cascade-destroy the puck if the dartboard is torn down by
    ///      /rinkreturn).
    ///   2. Drops a per-team "hit marker" (small team-tinted sphere)
    ///      at the contact point as a permanent record of the hit, even
    ///      after the puck is later retrieved via /owp_spawn.
    ///
    /// Vanilla face-off pucks (no per-player owner) are ignored entirely
    /// — the unstick path goes through PerPlayerConfigManager which only
    /// handles owned pucks, so sticking an un-owned puck would glue it
    /// to the board with no way out until /clearobjects.
    ///
    /// Scoring is currently STRIPPED — the prefab ships with a single
    /// "DartBoardObject(Clone)" collider so there are no named segments
    /// to score against, and the position-based polar lookup wasn't
    /// reliable.  The puck-stick + marker behaviour stays so the
    /// minigame is still visually meaningful; scoring will be re-added
    /// once we have a workable approach.
    /// </summary>
    public class DartBoardSticker : MonoBehaviour
    {
        private const float StickInsetMeters = 0.02f;

        // Marker visual size + offset.  Small enough to read as a dart
        // head; offset away from the surface a fraction more than the
        // puck's stick inset so the marker visibly sits on the board's
        // face, not embedded behind the puck.
        private const float MarkerDiameterMeters = 0.08f;
        private const float MarkerSurfaceOffset  = 0.01f;

        // Round length for the per-team marker cap.  Every Nth hit by
        // a team wipes the team's previous markers but keeps the new
        // one as a carry-over into the next round.  Caps visible
        // markers per team at HitsPerRound - 1 = 3.
        private const int HitsPerRound = 4;

        // Per-TEAM marker tracking.  Each team rolls its own counter,
        // both teams' markers can coexist on the dartboard.
        // PlayerTeam.None gets its own bucket so spectator / pre-team-
        // select hits aren't silently dropped.
        private static readonly Dictionary<PlayerTeam, List<ushort>> _markersByTeam
            = new Dictionary<PlayerTeam, List<ushort>>();
        private static readonly Dictionary<PlayerTeam, int> _hitsByTeam
            = new Dictionary<PlayerTeam, int>();

        // Per-DUEL marker list — used while DartsDuel is active.
        // Cleared by ClearDuelMarkers on duel cancel / disconnect.
        // Independent of _markersByTeam, which sits dormant for the
        // duration of the duel.
        private static readonly List<ushort> _duelMarkers = new List<ushort>();

        void OnCollisionEnter(Collision collision)
        {
            if (!NetworkRoles.IsServer) return;
            if (collision == null || collision.rigidbody == null) return;

            Puck puck = collision.rigidbody.GetComponentInParent<Puck>();
            if (puck == null || puck.Rigidbody == null) return;
            if (puck.GetComponent<StuckPuckMarker>() != null) return;   // already stuck

            // Ownership check first — un-owned (face-off) pucks would
            // glue with no unstick path.
            ulong ownerId = ResolveOwner(puck);
            if (ownerId == ulong.MaxValue) return;

            if (collision.contactCount <= 0) return;
            ContactPoint best = collision.GetContact(0);
            Vector3 contact = best.point;
            Vector3 normal  = best.normal;
            Vector3 stickPos = contact - normal * StickInsetMeters;

            // ── Stick the puck ────────────────────────────────────────
            var rb = puck.Rigidbody;
            bool wasKinematic = rb.isKinematic;
            rb.linearVelocity  = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic     = true;
            rb.position        = stickPos;

            var stuckMarker = puck.gameObject.AddComponent<StuckPuckMarker>();
            stuckMarker.Captured(wasKinematic);

            // ── Decide whether this hit places a marker ───────────────
            // During an active duel, ONLY the active-turn duellist's
            // hits leave markers.  Outside a duel, the per-team
            // rolling-cap-of-3 logic applies.
            bool inDuel = DartsDuel.IsActive;
            bool placeMarker = inDuel ? DartsDuel.IsThrowersTurn(ownerId) : true;
            if (!placeMarker) return;

            Vector3 markerPos    = contact + normal * MarkerSurfaceOffset;
            Quaternion markerRot = Quaternion.LookRotation(normal);
            ushort propId        = PuckAttackBehaviour._nextPropId++;
            SpawnLocalMarker(propId, markerPos, markerRot, ownerId);
            Net.OpenWorldNetworkSync.BroadcastPropSpawn(
                propId, Net.PropType.DartMarker, markerPos, markerRot,
                MarkerDiameterMeters, ownerId);

            if (inDuel)
            {
                _duelMarkers.Add(propId);
                return;
            }

            // Non-duel: rolling-cap-of-3 per-team.
            PlayerTeam team = ResolveTeam(ownerId);
            if (!_markersByTeam.TryGetValue(team, out var list))
            {
                list = new List<ushort>(HitsPerRound);
                _markersByTeam[team] = list;
            }
            list.Add(propId);

            _hitsByTeam.TryGetValue(team, out int hits);
            hits++;
            _hitsByTeam[team] = hits;

            if (hits >= HitsPerRound)
            {
                ushort keep = list[list.Count - 1];
                var inst = PuckAttackBehaviour.Instance;
                for (int i = 0; i < list.Count - 1; i++)
                {
                    if (inst != null) inst.ApplyPropDespawnClientSide(list[i]);
                    Net.OpenWorldNetworkSync.BroadcastPropDespawn(list[i]);
                }
                list.Clear();
                list.Add(keep);
                _hitsByTeam[team] = 1;
            }
        }

        private static PlayerTeam ResolveTeam(ulong clientId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            return p != null ? p.Team : PlayerTeam.None;
        }

        private static ulong ResolveOwner(Puck puck)
        {
            var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
            return owner != null ? owner.OwnerClientId : ulong.MaxValue;
        }

        private static void SpawnLocalMarker(ushort propId, Vector3 pos, Quaternion rot, ulong ownerId)
        {
            if (!NetworkRoles.ShouldRenderVisuals) return;
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            inst.ApplyPropSpawnClientSide(propId, Net.PropType.DartMarker, pos, rot,
                                           MarkerDiameterMeters, ownerId);
        }

        // ── External hooks ─────────────────────────────────────────────

        public static void ClearAllMarkerTracking()
        {
            _markersByTeam.Clear();
            _hitsByTeam.Clear();
            _duelMarkers.Clear();
        }

        // Linger time between turn-end (or duel cancel) and the actual
        // marker despawn so the previous thrower's cluster stays
        // visible briefly before wiping.
        private const float DuelMarkerLingerSeconds = 2.5f;

        public static void ClearDuelMarkers()
        {
            if (_duelMarkers.Count == 0) return;
            var idsCopy = new List<ushort>(_duelMarkers);
            _duelMarkers.Clear();

            var inst = PuckAttackBehaviour.Instance;
            if (inst == null || !inst.isActiveAndEnabled)
            {
                DespawnDuelMarkerSnapshot(idsCopy);
                return;
            }
            inst.StartCoroutine(DelayedDespawnDuelMarkers(idsCopy, DuelMarkerLingerSeconds));
        }

        private static System.Collections.IEnumerator DelayedDespawnDuelMarkers(List<ushort> ids, float delay)
        {
            yield return new UnityEngine.WaitForSeconds(delay);
            DespawnDuelMarkerSnapshot(ids);
        }

        private static void DespawnDuelMarkerSnapshot(List<ushort> ids)
        {
            var inst = PuckAttackBehaviour.Instance;
            foreach (ushort propId in ids)
            {
                if (inst != null) inst.ApplyPropDespawnClientSide(propId);
                Net.OpenWorldNetworkSync.BroadcastPropDespawn(propId);
            }
        }
    }

    /// <summary>
    /// Lightweight tag added to a puck by <see cref="DartBoardSticker"/>
    /// when it sticks.  Release() restores the captured pre-stick
    /// isKinematic state and destroys the tag.
    /// </summary>
    public class StuckPuckMarker : MonoBehaviour
    {
        private bool _origKinematic;
        private bool _captured;

        internal void Captured(bool wasKinematic)
        {
            _origKinematic = wasKinematic;
            _captured = true;
        }

        public void Release()
        {
            if (!_captured) { Destroy(this); return; }
            var rb = GetComponent<Rigidbody>();
            if (rb == null) rb = GetComponentInChildren<Rigidbody>();
            if (rb != null) rb.isKinematic = _origKinematic;
            Destroy(this);
        }
    }
}
