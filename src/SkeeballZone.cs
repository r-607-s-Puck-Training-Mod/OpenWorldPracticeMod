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
    /// when it finds a sharedMaterial whose name maps to a point value
    /// (see <see cref="PointsForMaterialName"/>) it replaces any
    /// pre-existing collider with a convex trigger MeshCollider sourced
    /// from the same mesh and attaches this component.  The rest of the
    /// platformnc instance stays inert (no colliders, renderers off).
    ///
    /// Forwards hits to <see cref="SkeeballDuel.OnPuckHit"/>, which gates
    /// scoring on an active duel — outside a duel, pucks pass through
    /// silently.
    /// </summary>
    public class SkeeballZone : MonoBehaviour
    {
        public int Points;

        /// <summary>
        /// Map an authored name (GameObject OR material) to its point
        /// value.  EXACT match (case-insensitive, "(Instance)" suffix
        /// stripped) on the keyword: "pink"/"blue"/"green" or "1000"/
        /// "5000"/"10000".  Substring matching was too permissive —
        /// a board frame material called "GreenFrame" or a parent GO
        /// named "ScoreZones_Green" would match "green" and wire the
        /// whole board as a single 10000 trigger.  Returns 0 for non-
        /// matches; caller treats that as "not a scoring zone".
        /// </summary>
        public static int PointsForName(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            string n = name.Trim().ToLowerInvariant();
            // Strip Unity's runtime "(Instance)" suffix on cloned
            // materials and any trailing whitespace it leaves behind.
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

        // Back-compat alias — used to be the only mapper before we
        // added GameObject-name matching.
        public static int PointsForMaterialName(string matName) => PointsForName(matName);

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

            SkeeballDuel.OnPuckHit(puck, Points);
        }
    }
}
