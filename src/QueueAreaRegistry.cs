using System.Collections.Generic;
using MyPuckMod.Lobby;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Client-side registry of activity queue volumes — one entry per
    /// kind (Darts / Skeeball / Curling / TimeTrial).  The lobby UI
    /// polls this every frame to decide which activity's host/join
    /// prompt to show.
    ///
    /// Detection is a flat-XZ distance check against the activity's
    /// authored slot positions (see <c>ResolveSlotFallback</c> on
    /// <see cref="PuckAttackBehaviour"/>).  An optional collider-bounds
    /// layer is also supported but currently unused — the queue-area
    /// prefabs ship as visual-only meshes without authored colliders,
    /// so the slot-centroid is the only signal that fires.
    ///
    /// <see cref="Clear"/> is wired into the open-world teardown so a
    /// /openworld off → /openworld on cycle doesn't leak destroyed
    /// GameObject references.
    /// </summary>
    public static class QueueAreaRegistry
    {
        private struct Entry
        {
            public LobbyKind Kind;
            public GameObject Obj;
            // Colliders resolved ONCE at Register time (null when the prefab
            // carries none — the common case, since the queue-area prefabs ship
            // visual-only).  Avoids a GetComponentsInChildren allocation on
            // every TryFindContaining call, which the client lobby UI polls
            // every frame via PollQueueAreaPresence.
            public Collider[] Colliders;
            public Vector3 FallbackCenter;
            // Squared radius; 0 disables the fallback check.
            public float FallbackRadiusSq;
        }

        private static readonly List<Entry> _entries = new List<Entry>();

        /// <summary>
        /// Register a queue-area volume.  Pass null for <paramref name="obj"/>
        /// to register a pure distance volume, or 0 for
        /// <paramref name="fallbackRadius"/> to disable the distance check.
        /// </summary>
        public static void Register(LobbyKind kind, GameObject obj,
            Vector3 fallbackCenter = default, float fallbackRadius = 0f)
        {
            // Resolve the collider set up front.  The volumes never gain or
            // lose colliders during a world session, and Clear() + re-register
            // on the next open-world spawn refreshes them, so this snapshot
            // stays valid for the entry's lifetime.
            Collider[] cols = null;
            if (obj != null)
            {
                cols = obj.GetComponentsInChildren<Collider>(true);
                if (cols.Length == 0) cols = null;   // visual-only ⇒ distance fallback only
            }

            _entries.Add(new Entry
            {
                Kind = kind,
                Obj = obj,
                Colliders = cols,
                FallbackCenter = fallbackCenter,
                FallbackRadiusSq = fallbackRadius * fallbackRadius,
            });
        }

        public static void Clear() => _entries.Clear();

        /// <summary>
        /// Server-side registration of every activity's fallback queue
        /// volume — uses the same authored slot centroids the client
        /// path consults via <c>ResolveSlotFallback</c>, but supplies no
        /// GameObject (the server never spawns the visual half).  Called
        /// from <see cref="PuckAttackBehaviour"/>'s server-side open-
        /// world activation so the last-touch-in-queue gate can resolve
        /// queue kinds on a dedicated server (where the client-side
        /// SpawnQueueAreaClient path never runs).  On a host this still
        /// gets called, but the client-side <see cref="Clear"/> +
        /// register pass that follows it overwrites these entries with
        /// the GameObject-backed ones — same data, slightly tighter
        /// detection via collider bounds.
        /// </summary>
        public static void RegisterServerDefaults()
        {
            Register(LobbyKind.DartsDuel,    null,
                fallbackCenter: (DartsDuel.ThrowSpotA + DartsDuel.ThrowSpotB) * 0.5f,
                fallbackRadius: 6f);
            Register(LobbyKind.SkeeballDuel, null,
                fallbackCenter: ActivityTeleports.Skeeball_Body,
                fallbackRadius: 6f);
            Register(LobbyKind.CurlingDuel,  null,
                fallbackCenter: CurlingDuel.StandCentroid,
                fallbackRadius: 6f);

            Vector3 a = ActivityTeleports.TimeTrialsA_Body;
            Vector3 b = ActivityTeleports.TimeTrialsB_Body;
            Vector3 c = ActivityTeleports.TimeTrialsC_Body;
            Vector3 d = ActivityTeleports.TimeTrialsD_Body;
            Vector3 centroid = (a + b + c + d) * 0.25f;
            float maxR2 = 0f;
            foreach (var v in new[] { a, b, c, d })
            {
                Vector3 dv = v - centroid; dv.y = 0f;
                if (dv.sqrMagnitude > maxR2) maxR2 = dv.sqrMagnitude;
            }
            Register(LobbyKind.TimeTrial, null,
                fallbackCenter: centroid,
                fallbackRadius: Mathf.Sqrt(maxR2) + 4f);

            Register(LobbyKind.Parkour, null, fallbackCenter: ParkourMinigame.SpawnPosition, fallbackRadius: 5f);
            Register(LobbyKind.PuckOff, null, fallbackCenter: PuckOff.QueueCenter, fallbackRadius: 10f);
        }

        /// <summary>
        /// Walk every registered queue area and return the first that
        /// contains <paramref name="pos"/> — via either collider bounds
        /// (if the prefab carries any) or the XZ distance fallback.
        /// Returns false when no area matches.
        /// </summary>
        public static bool TryFindContaining(Vector3 pos, out LobbyKind kind)
        {
            kind = LobbyKind.TimeTrial;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (AnyColliderContains(e.Colliders, pos))
                {
                    kind = e.Kind;
                    return true;
                }
                if (e.FallbackRadiusSq > 0f)
                {
                    Vector3 delta = pos - e.FallbackCenter;
                    delta.y = 0f;
                    if (delta.sqrMagnitude <= e.FallbackRadiusSq)
                    {
                        kind = e.Kind;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// True if <paramref name="pos"/> is inside ANY queue area of
        /// <paramref name="kind"/>.  Used by the puck-player collision
        /// lock to gate the "I'm still in my throw queue" state — the
        /// generic <see cref="TryFindContaining"/> returns the first
        /// matching kind, but we need to ask "am I in MY kind's area"
        /// specifically so a stone that drifts across kinds doesn't
        /// flip locks based on whichever queue happened to be checked
        /// first in the registration order.
        /// </summary>
        public static bool IsInsideArea(Vector3 pos, LobbyKind kind)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e.Kind != kind) continue;
                if (AnyColliderContains(e.Colliders, pos)) return true;
                if (e.FallbackRadiusSq > 0f)
                {
                    Vector3 delta = pos - e.FallbackCenter;
                    delta.y = 0f;
                    if (delta.sqrMagnitude <= e.FallbackRadiusSq) return true;
                }
            }
            return false;
        }

        private static bool AnyColliderContains(Collider[] cols, Vector3 pos)
        {
            if (cols == null) return false;
            for (int i = 0; i < cols.Length; i++)
            {
                var c = cols[i];
                if (c == null) continue;
                if (c.bounds.Contains(pos)) return true;
            }
            return false;
        }
    }
}
