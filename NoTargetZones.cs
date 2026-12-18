using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Position-based gate for the "you can't have a moving target here"
    /// rule.  The minigames hub (entertainment area: darts / skeeball /
    /// curling / dartboard) and the time-trial start area aren't safe
    /// places for a target because the target's pass-back logic redirects
    /// pucks into the activity space and the practising player can't move
    /// freely without colliding with other activities' colliders.
    ///
    /// Zone centres are derived from <see cref="ActivityTeleports"/> so
    /// they automatically follow any future re-capture of those anchors.
    /// Radii are deliberately wider than <see cref="QueueAreaRegistry"/>'s
    /// 6 m queue volumes — the queue area only covers the throw spot, but
    /// "no-target" needs to cover the whole platform / trial corridor so
    /// a player can't park a target two metres past the queue edge.
    ///
    /// Pure server-side check; no client state required.  Returns the
    /// human-readable zone name so callers can surface it in chat
    /// feedback ("can't spawn a target in the entertainment zone").
    /// </summary>
    public static class NoTargetZones
    {
        // Minigames hub — wide enough to encompass darts throwing spots,
        // skeeball lane, curling sheet, and the dartboard prefab.  All
        // four of those sit on the same elevated platform around the
        // Minigames_Body anchor, so a single XZ disc with ~50 m radius
        // covers the playable footprint plus the surrounding margin
        // a player would skate into between activities.
        public const float ENTERTAINMENT_RADIUS = 50f;

        // Time-trial start area — derived from the spread of the four
        // start slots (TimeTrialsA..D_Body) plus a margin so a player
        // standing just behind the start line is still inside the zone.
        public const float TIMETRIAL_RADIUS_PADDING = 12f;

        /// <summary>
        /// True if <paramref name="pos"/> falls inside any no-target
        /// zone.  Returns the matched zone's display name via
        /// <paramref name="zoneName"/> so the caller can include it in
        /// user-facing feedback.
        /// </summary>
        public static bool Contains(Vector3 pos, out string zoneName)
        {
            // Entertainment zone — single disc around the minigames hub.
            Vector3 ent = ActivityTeleports.Minigames_Body;
            float dx = pos.x - ent.x;
            float dz = pos.z - ent.z;
            if (dx * dx + dz * dz <= ENTERTAINMENT_RADIUS * ENTERTAINMENT_RADIUS)
            {
                zoneName = "entertainment";
                return true;
            }

            // Time-trial zone — disc around the centroid of the four
            // start slots, sized to enclose the furthest slot + the
            // padding margin.
            Vector3 a = ActivityTeleports.TimeTrialsA_Body;
            Vector3 b = ActivityTeleports.TimeTrialsB_Body;
            Vector3 c = ActivityTeleports.TimeTrialsC_Body;
            Vector3 d = ActivityTeleports.TimeTrialsD_Body;
            Vector3 centroid = (a + b + c + d) * 0.25f;
            float maxR2 = 0f;
            foreach (var v in new[] { a, b, c, d })
            {
                float vx = v.x - centroid.x;
                float vz = v.z - centroid.z;
                float r2 = vx * vx + vz * vz;
                if (r2 > maxR2) maxR2 = r2;
            }
            float ttRadius = Mathf.Sqrt(maxR2) + TIMETRIAL_RADIUS_PADDING;

            float tdx = pos.x - centroid.x;
            float tdz = pos.z - centroid.z;
            if (tdx * tdx + tdz * tdz <= ttRadius * ttRadius)
            {
                zoneName = "time trial";
                return true;
            }

            zoneName = null;
            return false;
        }
    }
}
