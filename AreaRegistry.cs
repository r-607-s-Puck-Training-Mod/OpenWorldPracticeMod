using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Client-side registry of named area markers — children of the
    /// AreaIndicators prefab (CaveAI, DownstreamAI, TimeTrialAI, …).
    /// ActivityHud polls <see cref="TryFindClosest"/> every frame to
    /// drive the location label when no activity is running.
    ///
    /// Detection is closest-center on XZ.  We tried Bounds.Contains
    /// first (matching QueueAreaRegistry's pattern) but the AreaIndicators
    /// FBX ships box meshes scaled ~100× larger than the playable area
    /// so every child's world AABB engulfs every other child's — first-
    /// match always won, no matter where the player stood.  The bounds
    /// CENTERS are accurate (SPAWN at world origin, JUMP at (153,8,105),
    /// …) so a Voronoi-style nearest-center lookup is robust regardless
    /// of how the artist scaled the visual boxes.
    ///
    /// <see cref="Clear"/> is wired into the open-world teardown so a
    /// /openworld off → /openworld on cycle doesn't leak stale entries.
    /// </summary>
    public static class AreaRegistry
    {
        public struct Entry
        {
            public string DisplayName;
            public GameObject Obj;
            public Vector3 Center;   // XZ representative point
        }

        private static readonly List<Entry> _entries = new List<Entry>();

        public static void Register(string displayName, GameObject obj, Vector3 center)
        {
            _entries.Add(new Entry
            {
                DisplayName = displayName,
                Obj = obj,
                Center = center,
            });
            Debug.Log("[OWP] AreaRegistry.Register name=" + displayName
                      + " obj=" + (obj != null ? obj.name : "null")
                      + " center=" + center);
        }

        public static void Clear() => _entries.Clear();

        public static int Count => _entries.Count;

        /// <summary>
        /// Walk every registered area and return the one whose center
        /// is closest to <paramref name="pos"/> on the XZ plane.
        /// Returns false only when nothing is registered.
        /// </summary>
        public static bool TryFindClosest(Vector3 pos, out string displayName)
        {
            displayName = null;
            float bestSq = float.PositiveInfinity;
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                float dx = e.Center.x - pos.x;
                float dz = e.Center.z - pos.z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestSq)
                {
                    bestSq = d2;
                    displayName = e.DisplayName;
                }
            }
            return displayName != null;
        }

        /// <summary>
        /// Format a child GameObject name into a HUD label.  Strips a
        /// trailing "AI" (the artist's AreaIndicator tag), replaces
        /// underscores with spaces, inserts a space at each camelCase
        /// boundary, and uppercases.  Examples: "CaveAI" → "CAVE",
        /// "Target_PracticeAI" → "TARGET PRACTICE",
        /// "TimeTrialAI" → "TIME TRIAL".
        /// </summary>
        public static string FormatAreaName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            if (raw.Length > 2 && raw.EndsWith("AI"))
                raw = raw.Substring(0, raw.Length - 2);
            raw = raw.Replace('_', ' ');

            var sb = new StringBuilder(raw.Length + 4);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (i > 0 && char.IsUpper(c) && char.IsLower(raw[i - 1]))
                    sb.Append(' ');
                sb.Append(c);
            }
            var formatted = sb.ToString().ToUpperInvariant().Trim();
            // Artist named the waterfall AreaIndicator "JumpAI" — HUD
            // label should read WATERFALL to match the teleport button.
            if (formatted == "JUMP") formatted = "WATERFALL";
            return formatted;
        }
    }
}
