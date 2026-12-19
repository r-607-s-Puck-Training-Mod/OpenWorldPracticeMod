using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// League Races 2-4: discovers each race's track and route gates in the
    /// spawned open-world objects, and decides when a racer has skated over a
    /// checkpoint or the finish.
    ///
    /// Naming conventions in the bundle (matched after lower-casing and
    /// stripping non-alphanumerics):
    ///   * a race root contains "race{N}prefab" (e.g. "Race2Prefab");
    ///   * checkpoint K of race N is "CP{K}R{N}" (also "Checkpoint{K}" inside
    ///     a race root, or a "(Clone)" of one);
    ///   * the finish contains "finish" and "r{N}".
    ///
    /// Gates are overhead pads: a racer "passes" one by being above its
    /// bounds (see <see cref="IsAboveBounds"/>), so League Races use polling
    /// in <see cref="TimeTrial"/> instead of trigger colliders.  Only the
    /// active race's objects are shown; the rest are hidden on both server
    /// and clients.
    /// </summary>
    public static class LeagueRaceTracks
    {
        private sealed class RaceRoute
        {
            public readonly List<Bounds> Checkpoints = new List<Bounds>();
            public Bounds FinishBounds;
            public bool HasFinish;
        }

        // Up to 6 checkpoints fit the byte mask alongside the finish bit (0x80).
        private const int MaxCheckpoints = 6;
        public const byte FinishMaskBit = 0x80;

        private static readonly List<Transform> ServerRace2Roots = new List<Transform>();
        private static readonly List<Transform> ServerRace3Roots = new List<Transform>();
        private static readonly List<Transform> ServerRace4Roots = new List<Transform>();
        private static readonly List<Transform> ClientRace2Roots = new List<Transform>();
        private static readonly List<Transform> ClientRace3Roots = new List<Transform>();
        private static readonly List<Transform> ClientRace4Roots = new List<Transform>();
        private static readonly List<Renderer> Race2Renderers = new List<Renderer>();
        private static readonly List<Renderer> Race3Renderers = new List<Renderer>();
        private static readonly List<Renderer> Race4Renderers = new List<Renderer>();
        private static readonly Dictionary<int, RaceRoute> Routes = new Dictionary<int, RaceRoute>();

        private static byte _activeRace;

        /// <summary>Race 2 needs at least two checkpoints; races 3-4 need one. All need a finish.</summary>
        public static bool IsRaceReady(int raceNumber)
        {
            return Routes.TryGetValue(raceNumber, out var route)
                && route.Checkpoints.Count >= (raceNumber == 2 ? 2 : 1)
                && route.HasFinish;
        }

        public static int GetCheckpointCount(int raceNumber)
        {
            return Routes.TryGetValue(raceNumber, out var route) ? route.Checkpoints.Count : 0;
        }

        /// <summary>True when the transform (or a parent) is a League Race checkpoint/finish gate.</summary>
        public static bool IsLeagueRaceGateObject(Transform target)
        {
            for (Transform t = target; t != null; t = t.parent)
            {
                string name = NormalizeName(t.name);
                for (int race = 2; race <= 4; race++)
                {
                    if (name.Contains("finish") && name.Contains("r" + race)) return true;
                    if (TryGetCheckpointIndex(name, race, out _)) return true;
                }
            }
            return false;
        }

        public static void ConfigureServerWorld(IList<GameObject> roots)
        {
            List<Transform> race2 = FindRaceRoots(roots, 2);
            List<Transform> race3 = FindRaceRoots(roots, 3);
            List<Transform> race4 = FindRaceRoots(roots, 4);
            AddRouteGateRoots(race2, FindRouteGateRoots(roots, 2));
            AddRouteGateRoots(race3, FindRouteGateRoots(roots, 3));
            AddRouteGateRoots(race4, FindRouteGateRoots(roots, 4));
            ReplaceRoots(ServerRace2Roots, race2);
            ReplaceRoots(ServerRace3Roots, race3);
            ReplaceRoots(ServerRace4Roots, race4);
            ConfigureRace(2, race2);
            ConfigureRace(3, race3);
            ConfigureRace(4, race4);
            ApplyActiveRace(_activeRace);
        }

        /// <summary>
        /// Bit i (0-based) set = the player is above checkpoint i+1;
        /// <see cref="FinishMaskBit"/> set = above the finish.
        /// </summary>
        public static byte GetRaceGatesAboveMask(Player player, int raceNumber)
        {
            if (player == null || player.PlayerBody == null || !Routes.TryGetValue(raceNumber, out var route))
                return 0;

            Transform body = player.PlayerBody.transform;
            Collider col = player.PlayerBody.GetComponent<Collider>();
            Bounds playerBounds = col != null && col.enabled ? col.bounds : new Bounds(body.position, Vector3.zero);

            byte mask = 0;
            int count = Mathf.Min(route.Checkpoints.Count, MaxCheckpoints);
            for (int i = 0; i < count; i++)
                if (IsAboveBounds(playerBounds, route.Checkpoints[i]))
                    mask |= (byte)(1 << i);
            if (route.HasFinish && IsAboveBounds(playerBounds, route.FinishBounds))
                mask |= FinishMaskBit;
            return mask;
        }

        private static void ConfigureRace(int raceNumber, IList<Transform> roots)
        {
            var route = new RaceRoute();
            var byIndex = new SortedDictionary<int, Bounds>();
            for (int i = 0; i < roots.Count; i++)
            {
                foreach (Transform t in roots[i].GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    if (!TryGetCheckpointIndex(NormalizeName(t.name), raceNumber, out int index, allowUnqualified: true)) continue;
                    if (index > MaxCheckpoints || byIndex.ContainsKey(index)) continue;
                    if (TryGetBounds(t, out Bounds b)) byIndex.Add(index, b);
                }
            }
            // Checkpoints must be contiguous from 1; stop at the first gap.
            for (int k = 1; byIndex.TryGetValue(k, out Bounds cp); k++)
                route.Checkpoints.Add(cp);

            Transform finish = FindFinishObject(roots, raceNumber);
            if (finish != null)
                route.HasFinish = TryGetBounds(finish, out route.FinishBounds);

            Routes[raceNumber] = route;
            if (!IsRaceReady(raceNumber))
                Debug.LogWarning("[OWP] League Race " + raceNumber + " setup incomplete: roots=" + roots.Count
                                 + ", checkpoints=" + route.Checkpoints.Count + ", finish=" + route.HasFinish + ".");
        }

        // Overlapping the gate's XZ footprint (with a little slack) and with
        // the body's feet at or above the gate's top surface.
        private static bool IsAboveBounds(Bounds player, Bounds gate)
        {
            float ex = player.extents.x + 0.1f;
            float ez = player.extents.z + 0.1f;
            return player.center.x + ex >= gate.min.x
                && player.center.x - ex <= gate.max.x
                && player.center.z + ez >= gate.min.z
                && player.center.z - ez <= gate.max.z
                && player.min.y >= gate.max.y - 0.25f;
        }

        public static void ConfigureClientWorld(IList<GameObject> roots)
        {
            Race2Renderers.Clear();
            Race3Renderers.Clear();
            Race4Renderers.Clear();
            List<Transform> race2 = FindRaceRoots(roots, 2);
            List<Transform> race3 = FindRaceRoots(roots, 3);
            List<Transform> race4 = FindRaceRoots(roots, 4);
            AddRouteGateRoots(race2, FindRouteGateRoots(roots, 2));
            AddRouteGateRoots(race3, FindRouteGateRoots(roots, 3));
            AddRouteGateRoots(race4, FindRouteGateRoots(roots, 4));
            ReplaceRoots(ClientRace2Roots, race2);
            ReplaceRoots(ClientRace3Roots, race3);
            ReplaceRoots(ClientRace4Roots, race4);
            AddRenderers(Race2Renderers, ClientRace2Roots);
            AddRenderers(Race3Renderers, ClientRace3Roots);
            AddRenderers(Race4Renderers, ClientRace4Roots);
            ApplyActiveRace(_activeRace);
        }

        public static void ClearClientWorld()
        {
            ApplyActiveRace(0);
            Race2Renderers.Clear();
            Race3Renderers.Clear();
            Race4Renderers.Clear();
            ClientRace2Roots.Clear();
            ClientRace3Roots.Clear();
            ClientRace4Roots.Clear();
        }

        public static void ClearServerWorld()
        {
            ServerRace2Roots.Clear();
            ServerRace3Roots.Clear();
            ServerRace4Roots.Clear();
            Routes.Clear();
        }

        /// <summary>Show only race <paramref name="raceNumber"/> (0 = none) and its minimap outline.</summary>
        public static void ApplyActiveRace(byte raceNumber)
        {
            _activeRace = raceNumber;
            MinimapToggle.SetLeagueRaceOutline(raceNumber);
            SetRootsActive(ServerRace2Roots, raceNumber == 2);
            SetRootsActive(ServerRace3Roots, raceNumber == 3);
            SetRootsActive(ServerRace4Roots, raceNumber == 4);
            SetRootsActive(ClientRace2Roots, raceNumber == 2);
            SetRootsActive(ClientRace3Roots, raceNumber == 3);
            SetRootsActive(ClientRace4Roots, raceNumber == 4);
            SetRenderersEnabled(Race2Renderers, raceNumber == 2);
            SetRenderersEnabled(Race3Renderers, raceNumber == 3);
            SetRenderersEnabled(Race4Renderers, raceNumber == 4);
        }

        private static List<Transform> FindRaceRoots(IList<GameObject> roots, int raceNumber)
        {
            var result = new List<Transform>();
            if (roots == null) return result;
            string key = "race" + raceNumber + "prefab";
            var seen = new HashSet<EntityId>();
            for (int i = 0; i < roots.Count; i++)
            {
                GameObject root = roots[i];
                if (root == null) continue;
                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                    if (t != null && NormalizeName(t.name).Contains(key) && seen.Add(t.GetEntityId()))
                        result.Add(t);
            }
            return result;
        }

        private static List<Transform> FindRouteGateRoots(IList<GameObject> roots, int raceNumber)
        {
            var result = new List<Transform>();
            if (roots == null) return result;
            string raceTag = "r" + raceNumber;
            var seen = new HashSet<EntityId>();
            for (int i = 0; i < roots.Count; i++)
            {
                GameObject root = roots[i];
                if (root == null) continue;
                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    string name = NormalizeName(t.name);
                    bool isCheckpoint = TryGetCheckpointIndex(name, raceNumber, out _);
                    bool isFinish = name.Contains("finish") && name.Contains(raceTag);
                    if ((isCheckpoint || isFinish) && seen.Add(t.GetEntityId()))
                        result.Add(t);
                }
            }
            if (result.Count > 0)
                Debug.Log("[OWP] League Race " + raceNumber + " discovered " + result.Count
                          + " named route gate object(s) across the spawned world objects.");
            return result;
        }

        private static void AddRouteGateRoots(List<Transform> destination, IList<Transform> gateRoots)
        {
            var seen = new HashSet<EntityId>();
            for (int i = 0; i < destination.Count; i++)
                if (destination[i] != null) seen.Add(destination[i].GetEntityId());
            for (int i = 0; i < gateRoots.Count; i++)
            {
                Transform t = gateRoots[i];
                if (t != null && seen.Add(t.GetEntityId())) destination.Add(t);
            }
        }

        // Prefer a name tagged with this race ("FinishR3"); otherwise accept a
        // bare "Finish"/"FinishLine", or the only finish-like object present.
        private static Transform FindFinishObject(IList<Transform> roots, int raceNumber)
        {
            string raceTag = "r" + raceNumber;
            Transform lastFinish = null;
            Transform bareFinish = null;
            int finishCount = 0;
            for (int i = 0; i < roots.Count; i++)
            {
                foreach (Transform t in roots[i].GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    string name = NormalizeName(t.name);
                    if (!name.Contains("finish")) continue;
                    if (name.Contains(raceTag)) return t;
                    if (name == "finish" || name == "finishline") bareFinish = t;
                    lastFinish = t;
                    finishCount++;
                }
            }
            if (bareFinish != null) return bareFinish;
            if (finishCount == 1) return lastFinish;
            Debug.LogWarning("[OWP] League Race " + raceNumber + " finish object not found uniquely (expected a name containing 'Finish' and 'R"
                             + raceNumber + "').");
            return null;
        }

        private static bool TryGetBounds(Transform target, out Bounds bounds)
        {
            Bounds? acc = null;
            foreach (Renderer r in target.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (acc == null) { acc = r.bounds; continue; }
                Bounds b = acc.Value; b.Encapsulate(r.bounds); acc = b;
            }
            foreach (Collider c in target.GetComponentsInChildren<Collider>(true))
            {
                if (c == null) continue;
                if (acc == null) { acc = c.bounds; continue; }
                Bounds b = acc.Value; b.Encapsulate(c.bounds); acc = b;
            }
            if (acc == null)
            {
                Debug.LogWarning("[OWP] League Race gate has no renderer or collider bounds: " + target.name);
                bounds = default;
                return false;
            }
            bounds = acc.Value;
            Debug.Log("[OWP] League Race overhead gate '" + target.name + "' bounds center=" + bounds.center + " size=" + bounds.size + ".");
            return true;
        }

        // Matches "cp{K}r{N}" anywhere in the name.  With allowUnqualified, also
        // "cp{K}"/"checkpoint{K}" at the end of the name or followed by "clone"
        // (children of a race root, where the race is already known).
        private static bool TryGetCheckpointIndex(string normalizedName, int raceNumber, out int index, bool allowUnqualified = false)
        {
            index = 0;
            for (int i = 0; i < normalizedName.Length; i++)
            {
                int digitsStart;
                if (normalizedName[i] == 'c' && i + 1 < normalizedName.Length && normalizedName[i + 1] == 'p')
                    digitsStart = i + 2;
                else if (allowUnqualified && i + 10 <= normalizedName.Length
                         && string.CompareOrdinal(normalizedName, i, "checkpoint", 0, 10) == 0)
                    digitsStart = i + 10;
                else
                    continue;

                int end = digitsStart;
                while (end < normalizedName.Length && char.IsDigit(normalizedName[end])) end++;
                if (end == digitsStart) continue;

                bool raceQualified = end + 1 < normalizedName.Length
                                     && normalizedName[end] == 'r'
                                     && normalizedName[end + 1] == (char)('0' + raceNumber);
                bool clone = allowUnqualified && normalizedName.Substring(end) == "clone";
                bool atEnd = allowUnqualified && end == normalizedName.Length;
                if ((raceQualified || clone || atEnd)
                    && int.TryParse(normalizedName.Substring(digitsStart, end - digitsStart), out index)
                    && index > 0)
                    return true;
            }
            return false;
        }

        private static void AddRenderers(List<Renderer> destination, IList<Transform> roots)
        {
            var seen = new HashSet<EntityId>();
            for (int i = 0; i < roots.Count; i++)
                foreach (Renderer r in roots[i].GetComponentsInChildren<Renderer>(true))
                    if (r != null && seen.Add(r.GetEntityId())) destination.Add(r);
        }

        private static void ReplaceRoots(List<Transform> destination, IList<Transform> source)
        {
            destination.Clear();
            for (int i = 0; i < source.Count; i++) destination.Add(source[i]);
        }

        private static void SetRootsActive(IList<Transform> roots, bool active)
        {
            for (int i = 0; i < roots.Count; i++)
            {
                Transform t = roots[i];
                if (t != null && t.gameObject.activeSelf != active) t.gameObject.SetActive(active);
            }
        }

        private static void SetRenderersEnabled(IList<Renderer> renderers, bool enabled)
        {
            for (int i = 0; i < renderers.Count; i++)
                if (renderers[i] != null) renderers[i].enabled = enabled;
        }

        private static string NormalizeName(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var chars = new char[value.Length];
            int n = 0;
            foreach (char c in value)
                if (char.IsLetterOrDigit(c)) chars[n++] = char.ToLowerInvariant(c);
            return new string(chars, 0, n);
        }
    }
}
