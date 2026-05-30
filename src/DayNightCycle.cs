using System;
using System.Collections.Generic;
using MyPuckMod.Net;
using MyPuckMod.UI;
using UnityEngine;
using UnityEngine.Rendering;

namespace MyPuckMod
{
    /// <summary>
    /// Where the open-world day/night cycle gets its time of day.  Persisted on
    /// <see cref="OWPKeybindConfig.LightingSource"/>.  Server / Local follow a
    /// real clock 1:1; Manual pins the time to
    /// <see cref="OWPKeybindConfig.ManualHour"/> (driven by the F1 slider).
    /// </summary>
    public enum DayNightSource
    {
        // The server host's local clock, broadcast over CMM — the whole lobby
        // sees the same sky.  Falls back to local until the first sync arrives.
        Server = 0,
        // This machine's own DateTime.Now.
        Local = 1,
        // Fixed time of day from the F1 slider (ManualHour, 0..24).
        Manual = 2,
    }

    /// <summary>
    /// Drives the open-world sky from a time-of-day with a single directional
    /// light that is the SUN by day and the MOON by night, plus the global
    /// ambient / skybox.  Replaces the old static SpawnSunLight.
    ///
    /// The light sweeps a real arc: the sun rises in the east at 06:00, is
    /// overhead at noon, and sets in the west at 18:00.  Once it dips below the
    /// horizon the same light becomes the moon, riding the opposite arc
    /// (overhead at midnight) with a cool blue tint — so night is genuinely
    /// moonlit and casts real soft shadows.  Using one light (rather than two
    /// directionals) keeps URP's single shadow-casting main light happy.
    ///
    /// Time of day comes from <see cref="DayNightSource"/>: Server / Local
    /// track the real wall clock 1:1 (changes slowly over a session); Manual
    /// pins it to the slider so you can scrub the sun/moon across the sky.
    ///
    /// Lives on the GameObject tracked by <c>PuckAttackBehaviour.sunLightObject</c>,
    /// so every existing open-world teardown path (which destroys that object)
    /// also tears this down.  <see cref="OnDestroy"/> restores the global
    /// <see cref="RenderSettings"/> we touched so the rink looks vanilla again
    /// after /rinkreturn / disconnect / mod-disable.
    /// </summary>
    public class DayNightCycle : MonoBehaviour
    {
        // The most recently spawned cycle, so the Settings UI can poke
        // RefreshFromConfig() on the live instance the moment a control changes.
        // Null while not in the open world.
        public static DayNightCycle Active { get; private set; }

        // The single celestial directional — sun by day, moon by night.
        private Light _light;

        // Recompute cadence.  Real-clock 1:1 means the light barely moves, so a
        // few times a second is plenty; we also recompute immediately on spawn
        // and whenever the config changes (including every manual-slider drag).
        private const float UPDATE_INTERVAL_SEC = 0.25f;
        private float _nextUpdate;

        // Player bodies don't cast shadows out of the box, so we flip their
        // renderers' shadow-casting on while the open world is up.  Bodies
        // spawn/respawn and late-joiners appear, so re-scan on a slow cadence
        // (idempotent — only flips renderers that are currently Off).
        private const float PLAYER_SHADOW_INTERVAL_SEC = 2f;
        private float _nextPlayerShadowPass;

        // Player body renderers we touched to cast shadows in the open world,
        // with their original enabled + casting state, so RestorePlayerBodyShadows
        // can put them back to the base-game look on teardown / return to rink.
        // Static (survives the deferred-Destroy overlap like the RenderSettings).
        // Vanilla servers never run the pass (no DayNightCycle) → untouched.
        private struct BodyRendererState { public bool Enabled; public ShadowCastingMode Mode; }
        private static readonly Dictionary<Renderer, BodyRendererState> _bodyShadowOriginals
            = new Dictionary<Renderer, BodyRendererState>();
        // Reused scratch for pruning destroyed (respawned) renderer keys.
        private static readonly List<Renderer> _bodyShadowDeadKeys = new List<Renderer>();
        private static bool _bodyShadowDiagLogged;
        private static bool _bodyShadowNoBodyLogged;

        // ── Look constants ────────────────────────────────────────────────
        // Night is a navigable moonlit night, not a pitch-black void: the moon
        // lights from above (casting soft shadows) and the ambient floor keeps
        // shadowed areas readable.  The skybox is dimmed (SKY_NIGHT_EXPOSURE)
        // rather than crushed to black.
        private const float DAY_INTENSITY  = 1.0f;   // midday sun
        private const float MOON_INTENSITY = 0.1f;   // deep-night moon — dim/moody, still casts soft shadows

        // How far the procedural skybox is dimmed at deep night, as a fraction
        // of its captured daytime exposure.  Higher = brighter/bluer night sky
        // (less of a black void); 1 = no dimming.
        private const float SKY_NIGHT_EXPOSURE = 0.1f;

        private static readonly Color DayColor     = new Color(1.00f, 0.96f, 0.86f); // warm white sun
        private static readonly Color HorizonColor = new Color(1.00f, 0.55f, 0.25f); // dawn/dusk orange
        private static readonly Color MoonColor    = new Color(0.60f, 0.70f, 1.00f); // cool blue moon

        private static readonly Color AmbientDay   = new Color(0.55f, 0.57f, 0.62f);
        private static readonly Color AmbientNight = new Color(0.22f, 0.25f, 0.36f); // darker night fill (more shadow contrast)

        // ── Captured RenderSettings originals ───────────────────────────────
        // STATIC + ref-counted on purpose.  Unity defers OnDestroy to end of
        // frame, so a re-entry path that destroys the old sun and spawns a new
        // one in the same call has the NEW Awake run BEFORE the OLD OnDestroy.
        // With per-instance capture the new cycle would snapshot the already-
        // overridden (flat/dark) ambient as its "original" and later restore
        // the rink to that.  Capturing once for the first live cycle and
        // restoring only when the last one dies keeps the true vanilla values.
        private static int          _liveCount;
        private static bool         _captured;
        private static AmbientMode  _origAmbientMode;
        private static Color        _origAmbientLight;
        private static float        _origAmbientIntensity;
        private static Light        _origSun;
        private static Material     _origSkybox;
        private static bool         _skyHasExposure;
        private static float        _origSkyExposure;

        /// <summary>
        /// Build the celestial GameObject + Light + this driver.  Caller assigns
        /// the returned object to <c>sunLightObject</c>; the component takes over
        /// all lighting (sun/moon arc, ambient, skybox) from there.
        /// </summary>
        public static GameObject Create()
        {
            var go = new GameObject("ModSunLight");

            var light = go.AddComponent<Light>();
            light.type          = LightType.Directional;
            light.shadows       = LightShadows.Soft;
            light.shadowStrength = 1f;
            light.shadowBias    = 0.05f;
            light.cullingMask   = ~0;
            light.intensity     = DAY_INTENSITY;
            light.color         = DayColor;

            // Sit above the platform origin like the old sun; only the rotation
            // drives the arc, position is cosmetic for a directional light.
            go.transform.position = Vector3.up * 20f;

            go.AddComponent<DayNightCycle>();
            return go;
        }

        private void Awake()
        {
            _light = GetComponent<Light>();
            Active = this;
            // First live cycle captures the true originals; a cycle created
            // during a deferred-destroy overlap must not re-snapshot the
            // already-overridden values (see _liveCount note above).
            if (_liveCount == 0)
                CaptureRenderSettings();
            _liveCount++;
        }

        private void OnEnable()
        {
            // Force an immediate apply so the first frame in the open world is
            // already lit for the current time instead of the spawn defaults.
            _nextUpdate = 0f;
            Apply();
        }

        private void Update()
        {
            float now = Time.unscaledTime;

            if (now >= _nextUpdate)
            {
                _nextUpdate = now + UPDATE_INTERVAL_SEC;
                Apply();
            }

            if (now >= _nextPlayerShadowPass)
            {
                _nextPlayerShadowPass = now + PLAYER_SHADOW_INTERVAL_SEC;
                EnsurePlayerBodyShadows();
            }
        }

        /// <summary>Re-read config and re-apply immediately (called from the F1 Settings UI, incl. every slider drag).</summary>
        public void RefreshFromConfig()
        {
            _nextUpdate = 0f;
            Apply();
        }

        /// <summary>
        /// Time of day (hours, [0,24)) as a human clock string, e.g. "9:34 PM".
        /// Shared by the F1 manual-time slider label.
        /// </summary>
        public static string FormatHour(float h)
        {
            int totalMin = Mathf.RoundToInt(h * 60f);
            totalMin = ((totalMin % 1440) + 1440) % 1440;     // wrap into [0,1440)
            int hh = totalMin / 60;
            int mm = totalMin % 60;
            string ampm = hh < 12 ? "AM" : "PM";
            int h12 = hh % 12;
            if (h12 == 0) h12 = 12;
            return h12 + ":" + mm.ToString("00") + " " + ampm;
        }

        // ── Core ────────────────────────────────────────────────────────────

        private void Apply()
        {
            if (_light == null) return;

            float hours = EffectiveTimeOfDayHours();

            // +1 at noon, 0 at sunrise/sunset, negative below the horizon.
            float sunHeight = Mathf.Sin((hours - 6f) / 12f * Mathf.PI);

            // Daylight amount: ramps up through twilight, full above ~0.3.
            // Drives ambient + skybox between the day and night palettes.
            float dayT = Mathf.Clamp01((sunHeight + 0.15f) / 0.45f);

            // The single main directional is the SUN while it's above the
            // horizon and the MOON while it's below — the moon rides the
            // opposite arc (overhead at midnight) so it lights the scene from
            // the sky and casts real soft shadows at night.
            if (sunHeight >= 0f)
            {
                // Sun arc: 0° at 06:00 (east horizon), 90° at noon (overhead),
                // 180° at 18:00 (west horizon).  Azimuth tilt so shadows aren't
                // perfectly axis-aligned.
                float sunX = (hours / 24f) * 360f - 90f;
                transform.rotation = Quaternion.Euler(sunX, 170f, 0f);
                _light.color     = SunColor(sunHeight);
                _light.intensity = Mathf.Lerp(0.15f, DAY_INTENSITY, Mathf.Clamp01(sunHeight / 0.3f));
            }
            else
            {
                // Moon arc: opposite the sun (12h offset) so it's overhead at
                // midnight.  Slightly different azimuth than the sun for variety.
                float moonHours = Mathf.Repeat(hours + 12f, 24f);
                float moonX = (moonHours / 24f) * 360f - 90f;
                transform.rotation = Quaternion.Euler(moonX, 200f, 0f);
                _light.color     = MoonColor;
                _light.intensity = Mathf.Lerp(0.06f, MOON_INTENSITY, Mathf.Clamp01(-sunHeight / 0.3f));
            }

            // Flat ambient driven directly — no GI bake needed, and it lets
            // night go dark (but navigable) instead of inheriting bright skybox.
            RenderSettings.ambientMode      = AmbientMode.Flat;
            RenderSettings.ambientLight     = Color.Lerp(AmbientNight, AmbientDay, dayT);
            RenderSettings.ambientIntensity = 1f;
            RenderSettings.sun              = _light;

            // Best-effort: dim a procedural skybox at night so the dome reads
            // as dusk/night rather than perpetual noon blue.  Skipped silently
            // if the active skybox has no _Exposure (non-procedural material).
            if (_skyHasExposure && RenderSettings.skybox != null
                && RenderSettings.skybox.HasProperty("_Exposure"))
            {
                float baseExposure = _origSkyExposure > 0f ? _origSkyExposure : 1f;
                RenderSettings.skybox.SetFloat("_Exposure",
                    baseExposure * Mathf.Lerp(SKY_NIGHT_EXPOSURE, 1f, dayT));
            }
        }

        // Sun colour while above the horizon: horizon orange → midday white.
        private static Color SunColor(float sunHeight)
        {
            float t = Mathf.Clamp01(sunHeight / 0.35f);
            return Color.Lerp(HorizonColor, DayColor, t);
        }

        /// <summary>
        /// Resolve the time-of-day (hours, [0,24)) to render given the current
        /// source: Manual = the slider value, Local = this machine's clock,
        /// Server = the host clock (falls back to local until the first sync).
        /// </summary>
        private static float EffectiveTimeOfDayHours()
        {
            switch (OWPKeybindManager.Config.LightingSource)
            {
                case DayNightSource.Manual:
                    return Mathf.Repeat(OWPKeybindManager.Config.ManualHour, 24f);
                case DayNightSource.Local:
                    return (float)DateTime.Now.TimeOfDay.TotalHours;
                default: // Server
                    return OpenWorldNetworkSync.GetServerTimeOfDayHours();
            }
        }

        // ── Player body shadows ──────────────────────────────────────────────

        /// <summary>
        /// While in the open world (and the setting is on), make each player
        /// body cast a shadow from the sun/moon.  First-person-hidden body
        /// parts (active GameObject, disabled renderer) are switched to
        /// enabled + ShadowsOnly so they cast a self-shadow while staying
        /// invisible to the camera; already-visible parts just get casting On.
        /// Each renderer's original state is recorded so RestorePlayerBodyShadows
        /// puts the base-game look back on teardown / when the setting is off.
        /// Vanilla servers never run this (no DayNightCycle).  Idempotent.
        /// </summary>
        private static void EnsurePlayerBodyShadows()
        {
            try
            {
                // Setting off: revert anything we changed and stop.
                if (!OWPKeybindManager.Config.BodyShadows)
                {
                    if (_bodyShadowOriginals.Count > 0) RestorePlayerBodyShadows();
                    return;
                }

                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                if (pm == null) return;

                PruneDeadBodyShadowKeys();

                int players = 0;
                bool anyBody = false;
                int promoted = 0;

                foreach (var p in pm.GetPlayers())
                {
                    players++;
                    var body = p != null ? p.PlayerBody : null;
                    if (body == null) continue;
                    anyBody = true;

                    foreach (Renderer r in body.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null) continue;
                        // Skip inactive GameObjects — unselected cosmetics
                        // (alternate hair / beards).  Forcing them on would
                        // stack every hairstyle, and inactive objects can't
                        // cast anyway.
                        if (!r.gameObject.activeInHierarchy) continue;

                        if (!_bodyShadowOriginals.ContainsKey(r))
                            _bodyShadowOriginals[r] = new BodyRendererState
                            {
                                Enabled = r.enabled,
                                Mode    = r.shadowCastingMode,
                            };

                        if (!r.enabled)
                        {
                            r.enabled = true;
                            r.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                            promoted++;
                        }
                        else if (r.shadowCastingMode == ShadowCastingMode.Off)
                        {
                            r.shadowCastingMode = ShadowCastingMode.On;
                            promoted++;
                        }
                    }
                }

                // One-time confirmation once we've actually touched a body.
                if (!_bodyShadowDiagLogged && anyBody)
                {
                    _bodyShadowDiagLogged = true;
                    Light sun = RenderSettings.sun;
                    Debug.Log("[OWP] Body shadows on: promoted " + promoted + " renderer(s); sunShadows="
                        + (sun != null ? sun.shadows.ToString() : "?")
                        + " qualityShadows=" + QualitySettings.shadows
                        + " shadowDist=" + QualitySettings.shadowDistance.ToString("0"));
                }
                else if (!_bodyShadowDiagLogged && !_bodyShadowNoBodyLogged && !anyBody)
                {
                    _bodyShadowNoBodyLogged = true;
                    Debug.Log("[OWP] Body shadows: no resolvable PlayerBody yet (players=" + players + ")");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DayNightCycle.EnsurePlayerBodyShadows failed: " + ex.Message);
            }
        }

        /// <summary>
        /// UI hook: apply or revert player body shadows right now (instant
        /// feedback when the toggle flips).  No-op outside the open world.
        /// </summary>
        public static void RefreshBodyShadowsNow()
        {
            if (Active == null) return;   // only meaningful while the cycle is live
            EnsurePlayerBodyShadows();
        }

        // Drop destroyed (respawned) renderer keys so the dict doesn't grow
        // across a session.  Unity's overloaded == reports destroyed objects
        // as null; we collect-then-remove to avoid mutating during iteration.
        private static void PruneDeadBodyShadowKeys()
        {
            if (_bodyShadowOriginals.Count == 0) return;
            _bodyShadowDeadKeys.Clear();
            foreach (var k in _bodyShadowOriginals.Keys)
                if (k == null) _bodyShadowDeadKeys.Add(k);
            for (int i = 0; i < _bodyShadowDeadKeys.Count; i++)
                _bodyShadowOriginals.Remove(_bodyShadowDeadKeys[i]);
        }

        // Put player bodies back to their base-game casting mode (no body
        // shadow in the rink / on vanilla servers) when the open world tears
        // down.  Only renderers we actually changed are tracked.
        private static void RestorePlayerBodyShadows()
        {
            try
            {
                foreach (var kvp in _bodyShadowOriginals)
                {
                    Renderer r = kvp.Key;
                    if (r == null) continue;
                    r.enabled = kvp.Value.Enabled;
                    r.shadowCastingMode = kvp.Value.Mode;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] RestorePlayerBodyShadows failed: " + ex.Message);
            }
            finally
            {
                _bodyShadowOriginals.Clear();
                _bodyShadowDiagLogged = false;
                _bodyShadowNoBodyLogged = false;
            }
        }

        // ── RenderSettings capture / restore ─────────────────────────────────

        private void CaptureRenderSettings()
        {
            try
            {
                _origAmbientMode      = RenderSettings.ambientMode;
                _origAmbientLight     = RenderSettings.ambientLight;
                _origAmbientIntensity = RenderSettings.ambientIntensity;
                _origSun              = RenderSettings.sun;
                _origSkybox           = RenderSettings.skybox;

                // Reset first so a no-_Exposure skybox this session can't inherit
                // a previous session's "true" (static state lives across entries).
                _skyHasExposure  = false;
                _origSkyExposure = 0f;
                if (_origSkybox != null && _origSkybox.HasProperty("_Exposure"))
                {
                    _skyHasExposure  = true;
                    _origSkyExposure = _origSkybox.GetFloat("_Exposure");
                }
                _captured = true;

                // Diagnostic: surfaces what the active skybox is + whether the
                // night-dim path can run.  If _Exposure is absent the black
                // night sky comes from the scene's own skybox material, not us.
                Debug.Log("[OWP] DayNight capture: skybox="
                    + (_origSkybox != null ? _origSkybox.name : "<null>")
                    + " shader=" + (_origSkybox != null && _origSkybox.shader != null
                                        ? _origSkybox.shader.name : "<none>")
                    + " hasExposure=" + _skyHasExposure
                    + " exposure=" + _origSkyExposure
                    + " ambientMode=" + _origAmbientMode);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DayNightCycle.CaptureRenderSettings failed: " + ex.Message);
            }
        }

        private void OnDestroy()
        {
            if (Active == this) Active = null;

            _liveCount = Mathf.Max(0, _liveCount - 1);
            // Only the LAST live cycle restores — a newer one created during a
            // deferred-destroy overlap still owns the override and will restore
            // when it dies.
            if (_liveCount > 0) return;

            RestorePlayerBodyShadows();
            RestoreRenderSettings();
        }

        private void RestoreRenderSettings()
        {
            if (!_captured) return;
            try
            {
                RenderSettings.ambientMode      = _origAmbientMode;
                RenderSettings.ambientLight     = _origAmbientLight;
                RenderSettings.ambientIntensity = _origAmbientIntensity;
                RenderSettings.sun              = _origSun;

                if (_skyHasExposure && _origSkybox != null
                    && _origSkybox.HasProperty("_Exposure"))
                    _origSkybox.SetFloat("_Exposure", _origSkyExposure);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DayNightCycle.RestoreRenderSettings failed: " + ex.Message);
            }
            finally
            {
                // Allow the next session to re-capture fresh originals.
                _captured = false;
            }
        }
    }
}
