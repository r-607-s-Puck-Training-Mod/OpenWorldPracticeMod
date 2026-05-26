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
            _entries.Add(new Entry
            {
                Kind = kind,
                Obj = obj,
                FallbackCenter = fallbackCenter,
                FallbackRadiusSq = fallbackRadius * fallbackRadius,
            });
        }

        public static void Clear() => _entries.Clear();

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
                if (e.Obj != null && AnyColliderContains(e.Obj, pos))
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

        private static bool AnyColliderContains(GameObject obj, Vector3 pos)
        {
            var cols = obj.GetComponentsInChildren<Collider>(true);
            if (cols == null || cols.Length == 0) return false;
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
