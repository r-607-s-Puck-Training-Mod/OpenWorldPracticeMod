using UnityEngine;
using UnityEngine.Rendering;

namespace MyPuckMod
{
    /// <summary>
    /// A camera-following additive star layer for the open-world night sky.
    ///
    /// The bundle ships the stars as a <c>Skybox/Panoramic</c> material wrapping
    /// a single equirectangular star photo.  Installing that AS the skybox was a
    /// dead end: a panoramic skybox replaces the whole sky, which (a) removed the
    /// procedural sky's moving sun/moon disc, (b) showed the stars in broad
    /// daylight, and (c) hitched every time a realtime reflection probe re-baked
    /// against the 2K texture.
    ///
    /// Instead we keep the procedural sky (so the disc still rises/sets and the
    /// frame-time stays smooth) and draw the star texture on a big inside-out
    /// sphere, additively blended, that fades in only at night.  Additive means
    /// the black space between stars adds nothing — the procedural night sky and
    /// the moon disc show straight through, and only the bright star dots are
    /// layered on top.
    ///
    /// The dome is centred on the camera every frame and sized just inside the
    /// far clip plane, so the player can never reach its edge, world geometry
    /// (which is closer) still occludes it, and the procedural sky behind it
    /// (at the far plane) shows through.  <see cref="DayNightCycle"/> owns it:
    /// it's parented to the sun object and driven via <see cref="SetFade"/>, so
    /// every open-world teardown path that destroys the sun also takes the dome.
    /// </summary>
    public class StarDome : MonoBehaviour
    {
        // Star brightness multiplier at full night.  The source photo is mostly
        // black with bright dots, so 1 keeps the dots crisp without washing the
        // sky; raise for punchier stars.
        private const float STAR_BRIGHTNESS = 1.0f;

        // Dome radius as a fraction of the camera's far clip plane.  Just inside
        // the far plane so it's always within view distance (never clipped) yet
        // farther than essentially all world geometry (so geometry occludes it).
        private const float DOME_FAR_FRACTION = 0.95f;

        // Equirect sphere tessellation.  Enough to map the photo cleanly without
        // visible facets, but low-poly (≈32×16×2 ≈ 1k tris) so it's free.
        private const int DOME_LON_SEGMENTS = 32;
        private const int DOME_LAT_SEGMENTS = 16;

        // The equirect dome mesh, built once and shared across every spawn /
        // open-world re-entry (it's geometry-only — orientation and size come
        // from the transform).  Never destroyed; lives for the process.
        private static Mesh _domeMesh;

        private Material _mat;
        private Renderer _renderer;
        private Camera   _refCam;
        private float    _fade;   // 0 = day (hidden) .. 1 = deep night (full)

        /// <summary>
        /// Build the star dome from an equirectangular star texture, parented to
        /// <paramref name="parent"/>.  Returns null (no dome) if the texture is
        /// missing or no additive-capable shader is available — the caller then
        /// simply has no stars, which is harmless.
        /// </summary>
        public static StarDome Create(Texture starTex, Transform parent)
        {
            if (starTex == null) return null;

            Shader sh = ResolveAdditiveShader();
            if (sh == null)
            {
                Debug.LogWarning("[OWP] StarDome: no additive-capable shader found; stars skipped.");
                return null;
            }

            var go = new GameObject("ModStarDome");
            if (parent != null) go.transform.SetParent(parent, false);

            // Equirectangular UV sphere (built once, shared across re-entries) so
            // the star photo maps 1:1 like a real skybox.  Unity's built-in
            // sphere primitive has coarse, pole-pinched UVs that visibly stretch
            // an equirect texture — this is the fix for that.  No collider: it's
            // pure visual dressing and must never block puck / player / stick.
            go.AddComponent<MeshFilter>().sharedMesh = GetDomeMesh();
            go.AddComponent<MeshRenderer>();

            var dome = go.AddComponent<StarDome>();
            dome.Init(sh, starTex);
            return dome;
        }

        private void Init(Shader sh, Texture starTex)
        {
            _renderer = GetComponent<Renderer>();

            _mat = new Material(sh);
            SetupAdditive(_mat, starTex);

            _renderer.sharedMaterial        = _mat;
            _renderer.shadowCastingMode     = ShadowCastingMode.Off;
            _renderer.receiveShadows        = false;
            _renderer.lightProbeUsage       = LightProbeUsage.Off;
            _renderer.reflectionProbeUsage  = ReflectionProbeUsage.Off;

            SetFade(0f);   // start hidden; DayNightCycle drives it from the time of day
        }

        // Configure a URP/Unlit (or fallback) material as an inside-out additive
        // layer: render the inner faces (Cull Front), add to the framebuffer
        // (One/One), and never write depth so world geometry in front still
        // occludes it via the depth test.
        private static void SetupAdditive(Material mat, Texture tex)
        {
            // Bind the texture under whichever name the chosen shader uses.
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);

            if (mat.HasProperty("_Surface"))  mat.SetFloat("_Surface", 1f);  // transparent
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.One);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.One);
            if (mat.HasProperty("_ZWrite"))   mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull"))     mat.SetFloat("_Cull", (float)CullMode.Front);
            // Depth-test against the scene so solid geometry (buildings, hills)
            // rejects the dome's pixels instead of overdrawing the whole screen
            // every frame — cheaper, and stars no longer bleed over foreground.
            if (mat.HasProperty("_ZTest"))    mat.SetFloat("_ZTest", (float)CompareFunction.LessEqual);

            mat.SetOverrideTag("RenderType", "Transparent");
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.renderQueue = (int)RenderQueue.Transparent;
        }

        // Build (once) an equirectangular UV sphere of unit radius: latitude
        // bands × longitude columns with UVs laid out as a straight lat/long
        // projection, so an equirect photo maps onto it 1:1 (no pole pinching /
        // stretching like the built-in sphere primitive).  Triangles are wound
        // so their FRONT faces point outward; the material's Cull Front then
        // discards those and leaves the inward-facing backs visible to a camera
        // at the centre (see the winding note below — don't flip it, or the dome
        // renders nothing from inside).  Cached statically and reused per dome.
        private static Mesh GetDomeMesh()
        {
            if (_domeMesh != null) return _domeMesh;

            int lon = DOME_LON_SEGMENTS, lat = DOME_LAT_SEGMENTS;
            int vCount = (lon + 1) * (lat + 1);
            var verts = new Vector3[vCount];
            var uvs   = new Vector2[vCount];

            for (int y = 0; y <= lat; y++)
            {
                float v = (float)y / lat;
                float phi = v * Mathf.PI;                 // 0 (top) .. π (bottom)
                float sinPhi = Mathf.Sin(phi), cosPhi = Mathf.Cos(phi);
                for (int x = 0; x <= lon; x++)
                {
                    float u = (float)x / lon;
                    float theta = u * 2f * Mathf.PI;      // 0 .. 2π around
                    int i = y * (lon + 1) + x;
                    verts[i] = new Vector3(sinPhi * Mathf.Cos(theta), cosPhi, sinPhi * Mathf.Sin(theta));
                    uvs[i]   = new Vector2(u, 1f - v);    // v flipped so the photo is upright
                }
            }

            var tris = new int[lon * lat * 6];
            int t = 0;
            for (int y = 0; y < lat; y++)
            {
                for (int x = 0; x < lon; x++)
                {
                    int a = y * (lon + 1) + x;
                    int b = a + 1;
                    int c = a + (lon + 1);
                    int d = c + 1;
                    // Inner faces back-facing (so Cull Front keeps them visible
                    // from a camera at the centre).  The opposite order leaves
                    // the dome culled and invisible from inside — that's a bug,
                    // not a tuning knob; don't flip it.
                    tris[t++] = a; tris[t++] = b; tris[t++] = c;
                    tris[t++] = b; tris[t++] = d; tris[t++] = c;
                }
            }

            _domeMesh = new Mesh { name = "ModStarDomeMesh" };
            _domeMesh.vertices  = verts;
            _domeMesh.uv        = uvs;
            _domeMesh.triangles = tris;
            // Generous bounds so frustum culling never drops it as the transform
            // is recentred/rescaled every frame.
            _domeMesh.bounds = new Bounds(Vector3.zero, Vector3.one * 2f);
            return _domeMesh;
        }

        // Puck renders with URP, so URP/Unlit is the dependable choice — it can
        // be configured for additive transparency via the blend properties set
        // above.  Fall back to other additive-capable shaders for non-URP or
        // shader-stripped builds; null = none found (caller skips the dome).
        private static Shader ResolveAdditiveShader()
        {
            Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
            if (sh != null) return sh;
            sh = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (sh != null) return sh;
            sh = Shader.Find("Legacy Shaders/Particles/Additive");
            if (sh != null) return sh;
            return Shader.Find("Particles/Additive");
        }

        /// <summary>
        /// Set star visibility: 0 = day (fully hidden) .. 1 = deep night (full).
        /// Drives brightness through the material's base colour (additive, so
        /// scaling the colour scales the star dots) and disables the renderer
        /// entirely in daylight so it costs nothing when there are no stars.
        /// </summary>
        public void SetFade(float fade)
        {
            _fade = Mathf.Clamp01(fade);
            if (_mat == null) return;

            float b = _fade * STAR_BRIGHTNESS;
            Color c = new Color(b, b, b, _fade);
            if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", c);
            if (_mat.HasProperty("_Color"))     _mat.SetColor("_Color", c);
            if (_mat.HasProperty("_TintColor")) _mat.SetColor("_TintColor", c); // legacy particles/additive

            if (_renderer != null)
            {
                bool shouldDraw = _fade > 0.001f;
                if (_renderer.enabled != shouldDraw) _renderer.enabled = shouldDraw;
            }
        }

        private void LateUpdate()
        {
            // Hidden in daylight (renderer off) — skip the per-frame recenter /
            // rescale entirely.  When night returns, DayNightCycle's Apply runs
            // SetFade in Update (before this LateUpdate) and re-enables us, so
            // the dome is repositioned the same frame it becomes visible.
            if (_fade <= 0.001f) return;

            // Re-resolve the active camera EVERY frame (matching SnowEffect /
            // StreetLights).  Caching it once pinned the dome to a stale camera
            // when the active camera swaps without being destroyed — most
            // visibly entering / leaving spectator mode, where the spectator
            // camera takes the MainCamera tag and can fly far from the body, so
            // the star field would visibly offset.  _refCam only covers a
            // one-frame null blip from the tagged lookup.
            Camera cam = Camera.main;
            if (cam == null) cam = _refCam;
            else _refCam = cam;
            if (cam == null) return;

            // Centre on the camera (so the dome reads as infinitely far and the
            // player can't reach its edge) and force identity rotation so the
            // star field doesn't inherit the sun object's day/night arc spin.
            transform.SetPositionAndRotation(cam.transform.position, Quaternion.identity);

            // Size just inside the far clip plane.  GetDomeMesh builds a unit-
            // RADIUS sphere, so localScale = radius directly.
            float radius = cam.farClipPlane * DOME_FAR_FRACTION;
            transform.localScale = Vector3.one * radius;
        }

        private void OnDestroy()
        {
            if (_mat != null) Destroy(_mat);
        }
    }
}
