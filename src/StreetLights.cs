using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Drives the open-world street lamps.  Two authored prefabs hold the lamp
    /// models — "StreetLightsNight" (the lit night set) and "StreetLightsDay"
    /// (the daytime set).  The night set gets a warm point light (#FDF4DC) a
    /// fixed height above every lamp's origin; the day set is just the unlit
    /// posts (lamps don't glow in daylight, and 60+ extra point lights washed
    /// out by the sun would only add to URP's additional-light churn).  The
    /// night set shows after dusk and the day set after dawn, in lock-step with
    /// <see cref="DayNightCycle"/>'s sun/moon (see <see cref="ApplySwap"/>).
    ///
    /// URP only lets a handful of point lights affect any one mesh (8 in
    /// Forward), and the open world's ground is a single huge mesh every lamp
    /// contends for — so lighting all 60+ at once makes them wink in/out as the
    /// pipeline re-picks which few win.  To stay under that cap we keep a light
    /// on every lamp but only ENABLE the <see cref="MAX_ACTIVE_LIGHTS"/> the
    /// viewer is closest to AND facing — the lamps actually on screen — so the
    /// budget lights what you're looking at (<see cref="UpdateNearestLights"/>).
    /// Lamps far away or behind you switch off until you approach or turn toward
    /// them.
    ///
    /// Lives on the "ModStreetLights" root returned by <see cref="Create"/>;
    /// every open-world teardown path destroys that root (tracked as
    /// <c>streetLightsObject</c> in PuckAttackBehaviour), which takes the
    /// instantiated prefabs and their spawned lights down with it.
    /// </summary>
    public class StreetLights : MonoBehaviour
    {
        // Warm white glow — the exact #FDF4DC the sun uses at midday
        // (DayNightCycle.DayColor): FD/F4/DC ÷ 255.
        private static readonly Color LampColor = new Color(0.99216f, 0.95686f, 0.86275f);

        // Height of the point light above each lamp object's origin, in metres
        // — the asset author's value, placing the light at the bulb.
        private const float LIGHT_HEIGHT = 5.28424f;

        // Point-light look.  Shadows stay OFF — and not just for cost: Puck's
        // build stripped URP's additional-light shadow shader variants (it ships
        // with that feature disabled), so point/spot lights physically can't
        // cast VISIBLE shadows here.  Forcing the URP asset's support flag on at
        // runtime makes the pipeline render the shadow maps, but no surface
        // shader has the variant to SAMPLE them, so nothing shows (verified
        // 2026-05-30).  The scene's key/shadowing light is the DayNightCycle sun.
        private const float LIGHT_RANGE     = 39f;
        private const float LIGHT_INTENSITY = 20f;

        // Most lamps lit at once.  Matches URP's per-object additional-light cap
        // (Forward = 8; also raised on the asset in QualitySettingsTweak), so
        // the big ground mesh can show all of them without the pipeline culling
        // any — which is what kills the popping.  Lower this if other point
        // lights share the scene and start contending for the same slots.
        private const int MAX_ACTIVE_LIGHTS = 8;

        // How strongly to favour lamps the camera faces over ones behind it,
        // when choosing which MAX_ACTIVE_LIGHTS to light.  A lamp directly
        // behind is scored as if it were this many times farther away, so the
        // budget is spent on what's on screen — but a lamp right next to you
        // (tiny distance) still wins regardless of facing, so turning in place
        // never plunges your immediate surroundings dark.  1 = pure nearest
        // (ignore facing).
        private const float BEHIND_PENALTY = 5f;

        // Stickiness for the lit set: a lamp that's already on gets its score
        // discounted by this factor, so a marginally-better contender can't
        // flip it off then on as you walk past the selection boundary.  Keeps
        // exactly MAX_ACTIVE_LIGHTS lit (no extra cost), just steadier.  1 =
        // no hysteresis.
        private const float HYSTERESIS_KEEP = 0.85f;

        // How often to re-pick the nearest lamps.  Cheap (a few hundred ops),
        // and the active set only shifts as the player walks, so a few times a
        // second is smooth without churning.
        private const float NEAREST_UPDATE_SEC = 0.2f;
        private float _nextNearestUpdate;

        // How often to re-check the time of day for the night/day swap.  On the
        // real wall clock the sun barely moves, so once a second is ample.
        private const float SWAP_INTERVAL_SEC = 1f;
        private float _nextSwap;

        private GameObject _nightSet;
        private GameObject _daySet;

        // The night set's point lights + their (static) world positions, plus
        // scratch buffers for the nearest-N selection — all sized once so the
        // per-frame pass allocates nothing.
        private Light[]   _nightLights;
        private Vector3[] _nightLightPos;
        private bool[]    _isActive;
        private int[]     _nearestIdx;
        private float[]   _nearestScore;
        private Camera    _refCam;
        private bool      _viewerDiagLogged;
        private bool      _noViewerLogged;

        /// <summary>
        /// Build the street-lamp root: instantiate both prefabs at the world
        /// origin (preserving their authored transforms, so each lamp lands
        /// where the artist placed it), spawn a point light above every lamp in
        /// the night set, and start the dusk/dawn swap.  Either prefab may be
        /// null — that set is simply skipped.  Returns the root for the caller
        /// to track and destroy on teardown.
        /// </summary>
        public static GameObject Create(GameObject nightPrefab, GameObject dayPrefab)
        {
            var root = new GameObject("ModStreetLights");
            var driver = root.AddComponent<StreetLights>();

            driver._nightSet = BuildSet(nightPrefab, root.transform, "StreetLightsNight", out List<Light> nightLights);
            driver._daySet   = BuildSet(dayPrefab,   root.transform, "StreetLightsDay",   out _);
            driver.CacheNightLights(nightLights);

            // Set the correct set visible (and, at night, the nearest lamps lit)
            // before the first frame renders so we never flash the wrong lamps —
            // or all 60+ at once — for a tick on spawn.
            driver.ApplySwap();
            return root;
        }

        // Instantiate one street-lamp prefab under the root, strip its physics,
        // and — when it's the night set (addLights via non-null out) — add the
        // point lights.  Returns the instance (null if missing); lit lamps come
        // back through <paramref name="lights"/>.
        private static GameObject BuildSet(GameObject prefab, Transform parent, string label, out List<Light> lights)
        {
            lights = null;
            bool addLights = label.Contains("Night");

            if (prefab == null)
            {
                Debug.LogWarning("[OWP] StreetLights: '" + label + "' prefab missing — skipped.");
                return null;
            }

            GameObject set = Instantiate(prefab, Vector3.zero, Quaternion.identity, parent);
            set.name = label;

            // Pure visual dressing — drop any colliders / rigidbodies the
            // prefab carries so it never fights the server-side physics.
            foreach (Collider c in set.GetComponentsInChildren<Collider>(true))
                if (c != null) Destroy(c);
            foreach (Rigidbody rb in set.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);

            // Light the SOLID lamp parts (post / base) under the sun by rebinding
            // their stripped-variant bundle URP/Lit shader onto the game's
            // URP/Lit — but LEAVE the lantern glass untouched.  Each lamp is a
            // single combined mesh with multiple sub-materials, so the split is
            // per-MATERIAL by shader: only the stock "Universal Render Pipeline/
            // Lit" materials (post / base) are rebound; the glass is a custom
            // Shader Graph and is left alone (rebinding it to URP/Lit shades it
            // black against the night sky — the regression that broke the lamp).
            RelightLampPostsKeepGlass(set);

            if (addLights) lights = SpawnPointLightsAboveEachObject(set);
            Debug.Log("[OWP] StreetLights: '" + label + "' spawned"
                      + (addLights ? " — " + (lights != null ? lights.Count : 0) + " lamp light(s)." : " (unlit daytime posts)."));
            return set;
        }

        // Rebind the solid lamp materials (post / base) onto the running game's
        // URP/Lit so they shade under the sun, while LEAVING the lantern glass
        // (a custom Shader Graph) untouched so the glow survives.  Each lamp is a
        // single combined mesh (one renderer, several sub-materials), so the
        // split is per-MATERIAL by shader: only the stock "Universal Render
        // Pipeline/Lit" materials are rebound (those ship with stripped lighting
        // variants and render unlit); everything else is left as-authored.
        private static void RelightLampPostsKeepGlass(GameObject set)
        {
            if (set == null) return;
            Shader lit = Shader.Find("Universal Render Pipeline/Lit");
            if (lit == null) return;

            foreach (var r in set.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null) continue;

                bool relitAny = false;
                foreach (var mat in mats)
                {
                    if (mat == null) continue;
                    string sn = mat.shader != null ? mat.shader.name : "(null)";

                    // ONLY rebind the stock "Universal Render Pipeline/Lit"
                    // materials — those are the ones the bundle ships with
                    // stripped lighting variants (the post / base, which render
                    // unlit).  Leave everything else alone: the lantern glow is a
                    // custom Shader Graph ('Warm_White' -> 'Shader Graphs/New
                    // Shader Graph') that compiles its own variants into the
                    // bundle and renders fine — rebinding it to URP/Lit is what
                    // killed the glow.
                    if (sn != "Universal Render Pipeline/Lit")
                        continue;

                    if (!ReferenceEquals(mat.shader, lit)) mat.shader = lit;
                    if (mat.HasProperty("_Surface"))       mat.SetFloat("_Surface", 0f);
                    if (mat.HasProperty("_EmissionColor")) mat.DisableKeyword("_EMISSION");
                    relitAny = true;
                }

                // Lit-surface flags only on renderers we actually relit (the
                // glass sub-material is unlit and ignores them anyway).
                if (relitAny)
                {
                    r.shadowCastingMode    = UnityEngine.Rendering.ShadowCastingMode.On;
                    r.receiveShadows       = true;
                    r.lightProbeUsage      = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                    r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
                }
            }
        }

        /// <summary>
        /// Spawn a warm #FDF4DC point light <see cref="LIGHT_HEIGHT"/> metres
        /// above the origin of every lamp object in <paramref name="set"/> (each
        /// direct child of the prefab root is one authored lamp).  Each light is
        /// parented to its lamp and positioned in world-up so the offset is a
        /// true vertical regardless of the lamp's authored rotation.  Returns the
        /// created lights (the caller throttles how many are enabled at once).
        /// </summary>
        public static List<Light> SpawnPointLightsAboveEachObject(GameObject set)
        {
            var lights = new List<Light>();
            if (set == null) return lights;

            Transform root = set.transform;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform lamp = root.GetChild(i);

                var lightGo = new GameObject("LampPointLight");
                lightGo.transform.SetParent(lamp, false);
                // Set world position after parenting so "above the origin" is a
                // straight vertical even if the lamp itself is rotated/scaled.
                lightGo.transform.position = lamp.position + Vector3.up * LIGHT_HEIGHT;

                var light = lightGo.AddComponent<Light>();
                light.type      = LightType.Point;
                light.color     = LampColor;
                light.intensity = LIGHT_INTENSITY;
                light.range     = LIGHT_RANGE;
                light.shadows   = LightShadows.None;
                lights.Add(light);
            }
            return lights;
        }

        // Snapshot the night lights + their fixed world positions and size the
        // selection scratch buffers.  Lamps are static dressing, so positions
        // are captured once.
        private void CacheNightLights(List<Light> lights)
        {
            int n = lights != null ? lights.Count : 0;
            _nightLights   = new Light[n];
            _nightLightPos = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                _nightLights[i]   = lights[i];
                _nightLightPos[i] = lights[i] != null ? lights[i].transform.position : Vector3.zero;
                // Start dark — UpdateNearestLights turns on only the chosen few.
                // If the night set ever goes live a frame before a viewer is
                // resolvable, we get darkness (safe) rather than all 60+ lamps
                // blazing at once.
                if (lights[i] != null) lights[i].enabled = false;
            }
            _isActive     = new bool[n];
            int cap       = Mathf.Min(MAX_ACTIVE_LIGHTS, n);
            _nearestIdx   = new int[cap];
            _nearestScore = new float[cap];
        }

        private void Update()
        {
            float now = Time.unscaledTime;

            if (now >= _nextSwap)
            {
                _nextSwap = now + SWAP_INTERVAL_SEC;
                ApplySwap();
            }

            if (now >= _nextNearestUpdate)
            {
                _nextNearestUpdate = now + NEAREST_UPDATE_SEC;
                UpdateNearestLights();
            }
        }

        // Show the lit night lamps once the sun is below the horizon, the day
        // lamps once it's back above — using the same test the DayNightCycle
        // sun/moon swap uses, so the two line up exactly.  Whenever the night
        // set goes live, re-pick the nearest lamps immediately so we never flash
        // every lamp for a frame before the throttle pass runs.
        private void ApplySwap()
        {
            bool night = DayNightCycle.IsNight();
            if (_nightSet != null && _nightSet.activeSelf != night) _nightSet.SetActive(night);
            if (_daySet   != null && _daySet.activeSelf   == night) _daySet.SetActive(!night);
            if (night) UpdateNearestLights();
        }

        // Enable only the MAX_ACTIVE_LIGHTS lamps the viewer is closest to and
        // facing; disable the rest so they free their URP additional-light
        // slots.  Each lamp's score is its distance scaled up when it's behind
        // the camera (see BEHIND_PENALTY), so the lit set tracks what's on
        // screen and follows you as you move and look around.  No-op while the
        // day set is up (the night lights are inactive then).
        private void UpdateNearestLights()
        {
            int n = _nightLights != null ? _nightLights.Length : 0;
            if (n == 0) return;
            if (_nightSet == null || !_nightSet.activeSelf) return;

            // No resolvable viewer yet (very early in the load): leave the lit
            // set as-is rather than collapsing it to the world origin.
            if (!TryGetViewer(out Vector3 viewPos, out Vector3 viewFwd)) return;

            int cap = _nearestIdx.Length;

            // Keep the running set of the `cap` best-scoring lamps, tracking the
            // current worst (highest-score) member so each candidate is one
            // compare against it, plus an O(cap) rescan only when it's replaced.
            for (int k = 0; k < cap; k++) { _nearestIdx[k] = -1; _nearestScore[k] = float.PositiveInfinity; }
            float worst = float.PositiveInfinity;
            int worstSlot = 0;

            for (int i = 0; i < n; i++)
            {
                Vector3 to = _nightLightPos[i] - viewPos;
                float dist = to.magnitude;

                // Facing weight: 1 when the lamp is dead ahead, up to
                // BEHIND_PENALTY when it's directly behind.  Near lamps (small
                // dist) stay cheap regardless, so spinning never darkens your
                // immediate surroundings.
                float facing = dist > 0.001f ? Vector3.Dot(to / dist, viewFwd) : 1f;
                float score  = dist * Mathf.Lerp(1f, BEHIND_PENALTY, (1f - facing) * 0.5f);
                // Favour lamps already lit (previous pass's _isActive, not yet
                // cleared) so the set doesn't thrash at the cutoff.
                if (_isActive[i]) score *= HYSTERESIS_KEEP;
                if (score >= worst) continue;

                _nearestIdx[worstSlot]   = i;
                _nearestScore[worstSlot] = score;

                worst = float.NegativeInfinity;
                for (int k = 0; k < cap; k++)
                    if (_nearestScore[k] > worst) { worst = _nearestScore[k]; worstSlot = k; }
            }

            for (int i = 0; i < n; i++) _isActive[i] = false;
            for (int k = 0; k < cap; k++)
                if (_nearestIdx[k] >= 0) _isActive[_nearestIdx[k]] = true;

            for (int i = 0; i < n; i++)
            {
                Light l = _nightLights[i];
                if (l != null && l.enabled != _isActive[i]) l.enabled = _isActive[i];
            }
        }

        // Resolve the viewer's position + look direction, re-checked every pass
        // so we never latch a stale spawn-time camera (the bug that froze the
        // lit set at the world origin and stopped it tracking movement).
        // Prefers the active main camera; falls back to the local player body so
        // the set still follows you even if Camera.main blips null.  Returns
        // false only when neither is available yet.
        private bool TryGetViewer(out Vector3 pos, out Vector3 forward)
        {
            Camera cam = Camera.main;
            if (cam == null) cam = _refCam;   // tolerate a one-frame null from the tagged lookup
            else _refCam = cam;

            if (cam != null)
            {
                Transform t = cam.transform;
                pos = t.position; forward = t.forward;
                if (!_viewerDiagLogged)
                {
                    _viewerDiagLogged = true;
                    Debug.Log("[OWP] StreetLights tracking camera '" + cam.name + "' at " + pos.ToString("0.0"));
                }
                return true;
            }

            Transform body = Net.NetworkRoles.LocalPlayerBody();
            if (body != null)
            {
                pos = body.position; forward = body.forward;
                return true;
            }

            if (!_noViewerLogged)
            {
                _noViewerLogged = true;
                Debug.Log("[OWP] StreetLights: no camera or local player yet — lamps hold their current set.");
            }
            pos = transform.position; forward = Vector3.forward;
            return false;
        }
    }
}
