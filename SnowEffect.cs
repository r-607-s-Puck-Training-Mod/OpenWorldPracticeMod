using UnityEngine;
using UnityEngine.Rendering;
using MyPuckMod.UI;

namespace MyPuckMod
{
    /// <summary>
    /// A snowfall particle system that follows the local player around the open
    /// world, so it's always snowing wherever you go without ever filling the
    /// whole map with particles.
    ///
    /// The trick to making it convincing rather than a box of flakes stuck to
    /// the camera: the <em>emitter</em> follows the player every frame
    /// (<see cref="LateUpdate"/>), but the particles themselves simulate in
    /// WORLD space.  So freshly-spawned flakes are dropped into a column around
    /// you and then fall and drift on their own — you walk THROUGH the snow (you
    /// see flakes pass by, the parallax that reads as real) instead of dragging
    /// a rigid cloud with you, and rotating the camera doesn't spin the
    /// snowfield.  The emission box is large enough to SURROUND the viewer (only
    /// nudged a touch toward their look direction by <see cref="FORWARD_OFFSET"/>),
    /// so there's never a visible edge to give away that it's centred on you.  A
    /// small one-time launch kick (<see cref="INHERIT_MOTION"/>) keeps the view
    /// ahead from emptying when you sprint without gluing the flakes to you.
    ///
    /// The viewer is re-resolved every frame (<see cref="TryGetViewer"/>) —
    /// preferring the active main camera, falling back to the local player
    /// body.  Caching the camera once was the bug that pinned the snow at the
    /// world origin ("only falls at spawn"): the spawn-time camera never
    /// tracked the player, so the box never moved.
    ///
    /// Flakes are soft round sprites (a procedurally-built radial texture, so
    /// there's no bundle dependency), alpha-blended — not additive — so they
    /// read as soft white over a bright daytime sky as well as a dark night one.
    /// Gentle per-flake drift + a Perlin noise field give the fluttering swirl;
    /// size / speed / alpha are randomised per flake so it doesn't look like a
    /// uniform grid falling.
    ///
    /// Driven by config (<see cref="OWPKeybindConfig.SnowEnabled"/> +
    /// <see cref="OWPKeybindConfig.SnowIntensity"/>): the F1 Settings toggle
    /// turns it on/off and the slider scales the emission rate from a few stray
    /// flakes to a thick blizzard, both applied live via
    /// <see cref="RefreshFromConfig"/>.  Pure client-side visual dressing — no
    /// colliders, no physics, never touches the puck / player / stick.
    ///
    /// Parented to the open-world sun object (like <see cref="StarDome"/>), so
    /// every open-world teardown path that destroys the sun also takes the snow
    /// down with it — no separate tracking / cleanup needed.
    /// </summary>
    public class SnowEffect : MonoBehaviour
    {
        // The most recently spawned snow system, so the Settings UI can apply
        // the toggle / slider to the live instance the moment a control changes.
        // Null while not in the open world.
        public static SnowEffect Active { get; private set; }

        // ── Emitter geometry (metres, relative to the camera) ────────────────
        // Horizontal footprint of the spawn box.  Generous so the box SURROUNDS
        // you (you're always near the middle of the snow, never at a visible
        // edge) — that envelopment, plus world-space simulation, is what reads
        // as "it's snowing here" rather than "a cloud is following me".
        private const float AREA_SIZE = 50f;
        // Vertical thickness of the spawn box and the height of its CENTRE above
        // the camera.  With centre 14 and depth 22 the box spans ~3 m to ~25 m
        // above eye level, so flakes are born overhead and fall down past you.
        private const float BOX_CENTER_Y = 14f;
        private const float BOX_DEPTH    = 22f;

        // ── Motion ───────────────────────────────────────────────────────────
        // Downward fall speed range (m/s).  Real snow drifts slowly (~1–2.5),
        // not sleet — a gentle fall also streaks far less when you move, so the
        // world-anchored parallax reads as natural snow rather than a flythrough.
        // Gravity is off (gravityModifier 0): real gravity would accelerate them
        // like pebbles.
        private const float FALL_SPEED_MIN = 1.2f;
        private const float FALL_SPEED_MAX = 2.6f;
        // Horizontal drift range (m/s) layered under the noise swirl — a bit of
        // sideways wander so flakes waft instead of dropping on rails.
        private const float DRIFT = 0.9f;
        // How long a flake lives (s).  Long enough for one born at the top of
        // the box (~25 m up) to fall well below your feet before it's recycled,
        // so flakes vanish off-screen below rather than blinking out in view.
        private const float LIFETIME = 11f;

        // ── Density ──────────────────────────────────────────────────────────
        // Emission rate (flakes/s) at full intensity, and the hard cap on live
        // flakes.  Steady-state count ≈ rate × lifetime (1200 × 11 ≈ 13200,
        // under the cap); scaled with the bigger (surrounding) box so the
        // density per cubic metre holds up rather than thinning out.
        private const float MAX_RATE      = 1200f;
        private const int   MAX_PARTICLES = 14000;

        // Small forward bias for the box centre (m), along your horizontal look
        // direction.  Just enough to favour what's in front without parking a
        // distinct cloud ahead that visibly swings around when you turn — the
        // box still surrounds you, so it never looks like it's leading you.
        private const float FORWARD_OFFSET = 6f;

        // Launch kick: fraction of your velocity a flake is given ONCE at birth
        // (Initial inherit, not Current) so the area ahead doesn't empty out
        // when you sprint.  Because it's applied only at spawn, each flake then
        // decouples and falls in world space — you still pass through them
        // (parallax), so it never looks glued.  0 = none; keep this low.
        private const float INHERIT_MOTION = 0.3f;

        private ParticleSystem _ps;
        private Material       _mat;
        private Texture2D      _tex;
        private Camera         _refCam;
        private Vector3        _lastForward = Vector3.forward; // last good horizontal look dir (held when looking straight up/down)
        private bool           _trackingLogged;
        private bool           _noViewerLogged;

        /// <summary>
        /// Build the snow system parented to <paramref name="parent"/> (the sun
        /// object), configure it for falling snow, and apply the current config
        /// (so it starts already on/off at the saved intensity).  Returns null
        /// only if no usable particle shader is available — the caller then
        /// simply has no snow, which is harmless.
        /// </summary>
        public static SnowEffect Create(Transform parent)
        {
            Shader sh = ResolveParticleShader();
            if (sh == null)
            {
                Debug.LogWarning("[OWP] SnowEffect: no particle shader found; snow skipped.");
                return null;
            }

            var go = new GameObject("ModSnow");
            if (parent != null) go.transform.SetParent(parent, false);

            var snow = go.AddComponent<SnowEffect>();
            snow.Init(sh);
            return snow;
        }

        private void Awake()
        {
            // Match DayNightCycle's overlap-safe pattern: the newest instance is
            // Active; an older one being torn down in a deferred-destroy overlap
            // must not clear the pointer the new one just claimed.
            Active = this;
        }

        private void Init(Shader sh)
        {
            _ps = GetComponent<ParticleSystem>();
            if (_ps == null) _ps = gameObject.AddComponent<ParticleSystem>();

            // Stop the default system before configuring so we never spit a
            // frame of default white squares while modules are still being set.
            _ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            ConfigureSystem();
            BuildMaterial(sh);
            ConfigureRenderer();

            // Always play; ApplyConfig gates actual emission via the emission
            // module, so toggling on/off is instant (no Play/Stop churn) and the
            // system is ready to show flakes the moment it's enabled.
            _ps.Play();
            ApplyConfig();
        }

        // ── Particle-system modules ──────────────────────────────────────────

        private void ConfigureSystem()
        {
            var main = _ps.main;
            main.loop             = true;
            main.playOnAwake      = false;
            main.simulationSpace  = ParticleSystemSimulationSpace.World; // fall in world, not glued to the camera
            main.startSpeed       = 0f;                                  // velocity comes from the velocity module
            main.gravityModifier  = 0f;                                  // snow drifts; it doesn't accelerate
            main.startLifetime    = LIFETIME;
            main.startSize        = new ParticleSystem.MinMaxCurve(0.06f, 0.16f);
            main.startColor       = Color.white;
            // Slight initial spin spread so flakes aren't all oriented alike.
            main.startRotation    = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.maxParticles     = MAX_PARTICLES;
            // Derive the emitter velocity (for the inherit-velocity module) from
            // the system transform's movement.  LateUpdate makes the transform
            // follow the player EXACTLY (identity rotation) and rides the box's
            // ahead/above offset on the shape instead — so this reads a clean
            // player velocity and never spikes when the box turns.
            main.emitterVelocityMode = ParticleSystemEmitterVelocityMode.Transform;

            // Box-volume emitter: flakes spawn anywhere inside a wide, tall box
            // centred on the system origin (which LateUpdate parks above the
            // camera).  scale.y = BOX_DEPTH gives the column its vertical extent.
            var shape = _ps.shape;
            shape.enabled   = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale     = new Vector3(AREA_SIZE, BOX_DEPTH, AREA_SIZE);

            // Fall + drift in WORLD space so the motion is independent of how the
            // emitter is parked / oriented each frame.
            var vel = _ps.velocityOverLifetime;
            vel.enabled = true;
            vel.space   = ParticleSystemSimulationSpace.World;
            vel.x = new ParticleSystem.MinMaxCurve(-DRIFT, DRIFT);
            vel.y = new ParticleSystem.MinMaxCurve(-FALL_SPEED_MAX, -FALL_SPEED_MIN);
            vel.z = new ParticleSystem.MinMaxCurve(-DRIFT, DRIFT);

            // Give each flake a fraction of your velocity ONCE at birth (Initial,
            // not Current) so the area ahead doesn't empty out when you sprint —
            // then it decouples and falls in world space, so you still visibly
            // pass through the snow (parallax) and it never looks glued to you.
            var inherit = _ps.inheritVelocity;
            inherit.enabled = true;
            inherit.mode    = ParticleSystemInheritVelocityMode.Initial;
            inherit.curve   = new ParticleSystem.MinMaxCurve(INHERIT_MOTION);

            // Perlin noise = the fluttering swirl that sells it as snow rather
            // than rain.  Low strength/frequency keeps it a lazy drift; damping
            // ties the swirl amount to speed so slow flakes wander more gently.
            var noise = _ps.noise;
            noise.enabled     = true;
            noise.strength    = 0.7f;
            noise.frequency   = 0.2f;
            noise.scrollSpeed = 0.3f;
            noise.damping     = true;
            noise.quality     = ParticleSystemNoiseQuality.Medium;

            // Lazy tumble so flakes rotate as they fall (degrees/s).
            var rot = _ps.rotationOverLifetime;
            rot.enabled = true;
            rot.z = new ParticleSystem.MinMaxCurve(-40f * Mathf.Deg2Rad, 40f * Mathf.Deg2Rad);

            // Soft fade-in at birth and fade-out before death so flakes don't
            // pop in/out mid-air; held near-opaque in between.
            var col = _ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[]
                {
                    new GradientAlphaKey(0f,    0f),
                    new GradientAlphaKey(0.9f,  0.12f),
                    new GradientAlphaKey(0.9f,  0.80f),
                    new GradientAlphaKey(0f,    1f),
                });
            col.color = new ParticleSystem.MinMaxGradient(grad);
        }

        private void ConfigureRenderer()
        {
            var r = GetComponent<ParticleSystemRenderer>();
            if (r == null) return;
            r.renderMode   = ParticleSystemRenderMode.Billboard;
            r.alignment    = ParticleSystemRenderSpace.View;
            r.sharedMaterial = _mat;
            r.sortMode     = ParticleSystemSortMode.None;
            // Pure dressing — no shadows / probes (cheap, and snow casting
            // shadows would look wrong and thrash URP's light budget).
            r.shadowCastingMode    = ShadowCastingMode.Off;
            r.receiveShadows       = false;
            r.lightProbeUsage      = LightProbeUsage.Off;
            r.reflectionProbeUsage = ReflectionProbeUsage.Off;
        }

        // ── Material ─────────────────────────────────────────────────────────

        // Configure a particle material as a soft alpha-blended white sprite.
        // Alpha (not additive like the stars): snow must read as solid soft
        // white over a bright daytime sky, where additive would just wash out.
        private void BuildMaterial(Shader sh)
        {
            _tex = BuildFlakeTexture();
            _mat = new Material(sh);

            if (_mat.HasProperty("_BaseMap")) _mat.SetTexture("_BaseMap", _tex);
            if (_mat.HasProperty("_MainTex")) _mat.SetTexture("_MainTex", _tex);
            if (_mat.HasProperty("_BaseColor")) _mat.SetColor("_BaseColor", Color.white);
            if (_mat.HasProperty("_Color"))     _mat.SetColor("_Color", Color.white);
            if (_mat.HasProperty("_TintColor")) _mat.SetColor("_TintColor", Color.white); // legacy particle shaders

            // Standard alpha blend: SrcAlpha / OneMinusSrcAlpha, no depth write.
            if (_mat.HasProperty("_Surface"))  _mat.SetFloat("_Surface", 1f);  // transparent
            if (_mat.HasProperty("_Blend"))    _mat.SetFloat("_Blend", 0f);    // alpha
            if (_mat.HasProperty("_SrcBlend")) _mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (_mat.HasProperty("_DstBlend")) _mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (_mat.HasProperty("_ZWrite"))   _mat.SetFloat("_ZWrite", 0f);

            _mat.SetOverrideTag("RenderType", "Transparent");
            _mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            _mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            _mat.renderQueue = (int)RenderQueue.Transparent;
        }

        // A small round soft sprite: white with a radial alpha falloff so each
        // flake has a feathered edge instead of a hard square. Built in code so
        // the effect carries no texture dependency.
        private static Texture2D BuildFlakeTexture()
        {
            const int N = 32;
            var tex = new Texture2D(N, N, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            float c = (N - 1) * 0.5f;
            var px = new Color32[N * N];
            for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float dx = (x - c) / c;
                float dy = (y - c) / c;
                float d  = Mathf.Sqrt(dx * dx + dy * dy);     // 0 centre .. 1 edge
                // Smooth falloff: opaque core, feathered to nothing at the rim.
                float a  = Mathf.Clamp01(1f - Mathf.SmoothStep(0.25f, 1f, d));
                a *= a;                                        // tighten the core a touch
                px[y * N + x] = new Color32(255, 255, 255, (byte)(a * 255f));
            }
            tex.SetPixels32(px);
            tex.Apply(false, false);
            return tex;
        }

        // Prefer URP's particle shader; fall back to URP/Unlit and the legacy
        // particle shaders for shader-stripped or non-URP builds.  Null = none.
        private static Shader ResolveParticleShader()
        {
            Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (sh != null) return sh;
            sh = Shader.Find("Universal Render Pipeline/Unlit");
            if (sh != null) return sh;
            sh = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
            if (sh != null) return sh;
            return Shader.Find("Particles/Standard Unlit");
        }

        // ── Config + follow ──────────────────────────────────────────────────

        /// <summary>
        /// Apply the live config (called from the F1 Settings toggle / slider):
        /// gate emission on <see cref="OWPKeybindConfig.SnowEnabled"/> and scale
        /// the rate by <see cref="OWPKeybindConfig.SnowIntensity"/>.  Turning it
        /// off clears the airborne flakes so the sky empties immediately rather
        /// than letting the last batch finish falling.
        /// </summary>
        public static void RefreshFromConfig() => Active?.ApplyConfig();

        private void ApplyConfig()
        {
            if (_ps == null) return;

            bool  on        = OWPKeybindManager.Config.SnowEnabled;
            float intensity = Mathf.Clamp01(OWPKeybindManager.Config.SnowIntensity);

            var em = _ps.emission;
            em.enabled      = on;
            em.rateOverTime = on ? MAX_RATE * intensity : 0f;

            // Place the box on the viewer before the first flakes spawn when
            // turning on (otherwise that first batch would appear at the stale
            // spawn position for a frame); empty the sky immediately on turn-off
            // rather than letting the last batch finish falling.
            if (on) UpdateEmitterPosition();
            else    _ps.Clear();
        }

        private void LateUpdate()
        {
            // Off (the default): skip the per-frame viewer lookup + repositioning
            // entirely — the system is playing but emits nothing, so there's
            // nothing to place.  Turning it on repositions at once (ApplyConfig).
            if (_ps == null || !OWPKeybindManager.Config.SnowEnabled) return;
            UpdateEmitterPosition();
        }

        // Park the emission box on the viewer.  The system transform follows the
        // player EXACTLY (identity rotation) so Transform emitter-velocity mode
        // reads a clean player velocity for the (Initial) inherit launch, and so
        // the snowfield never inherits the sun object's day/night spin; the box's
        // overhead + slight-forward offset rides on the SHAPE so those per-turn
        // jumps never feed the emitter velocity.  Surrounding (not parked ahead)
        // is what stops it looking like a cloud that follows you.
        private void UpdateEmitterPosition()
        {
            if (!TryGetViewer(out Vector3 pos, out Vector3 forward)) return;

            // Flatten the look direction to horizontal so the snow column stays
            // vertical no matter how far up/down you look; hold the last good
            // direction when you look straight up/down (forward ≈ 0).
            Vector3 flat = new Vector3(forward.x, 0f, forward.z);
            if (flat.sqrMagnitude > 0.0001f) _lastForward = flat.normalized;

            transform.SetPositionAndRotation(pos, Quaternion.identity);

            var shape = _ps.shape;
            shape.position = _lastForward * FORWARD_OFFSET + Vector3.up * BOX_CENTER_Y;
        }

        // Resolve the viewer's position + look direction FRESH every frame, so
        // we never latch a stale spawn-time camera (which froze the snow at the
        // world origin — the "only falls at spawn" bug).  Prefers the active
        // main camera; falls back to the local player body so the snow still
        // follows even if Camera.main blips null.  False only when neither is
        // available yet (very early in the load).
        private bool TryGetViewer(out Vector3 pos, out Vector3 forward)
        {
            Camera cam = Camera.main;
            if (cam == null) cam = _refCam;   // tolerate a one-frame null from the tagged lookup
            else _refCam = cam;

            if (cam != null)
            {
                Transform t = cam.transform;
                pos = t.position; forward = t.forward;
                if (!_trackingLogged)
                {
                    _trackingLogged = true;
                    Debug.Log("[OWP] Snow tracking camera '" + cam.name + "'");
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
                Debug.Log("[OWP] Snow: no camera or local player yet — holding position.");
            }
            pos = transform.position; forward = _lastForward;
            return false;
        }

        private void OnDestroy()
        {
            if (Active == this) Active = null;
            if (_mat != null) Destroy(_mat);
            if (_tex != null) Destroy(_tex);
        }
    }
}
