using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Captures + restores the <see cref="QualitySettings"/> values we bump
    /// while the open world is rendering: <c>realtimeReflectionProbes</c>
    /// and <c>pixelLightCount</c>.
    ///
    /// These were set unconditionally in ApplyOpenWorldClientSide and never
    /// restored — so /rinkreturn left the rink rendering with 4 pixel lights
    /// and live reflection probes, which is meaningfully heavier than the
    /// vanilla defaults.  This helper holds the originals so /rinkreturn can
    /// hand them back.
    ///
    /// Puck renders with URP, where <c>QualitySettings.pixelLightCount</c> is
    /// ignored: the number of point/spot lights that may affect any one object
    /// is the URP asset's <c>maxAdditionalLightsCount</c> (max 8).  With dozens
    /// of street lamps in view this cap is what makes them "pop" in and out as
    /// URP re-selects which few light each surface, so we raise it to the max
    /// while the open world is up and hand the original back on return.
    /// </summary>
    public static class QualitySettingsTweak
    {
        // Open-world targets — match the values previously hardcoded in
        // ApplyOpenWorldClientSide so behaviour is unchanged while active.
        private const bool OPEN_WORLD_REFLECTION_PROBES = true;
        private const int  OPEN_WORLD_PIXEL_LIGHT_COUNT = 4;
        // URP's hard ceiling for per-object additional lights — give every
        // surface as many simultaneous street lamps as the pipeline allows.
        private const int  OPEN_WORLD_MAX_ADDITIONAL_LIGHTS = 8;

        // Null = idle (no override held).  Non-null = we overrode and are
        // holding the originals for restore.
        private static bool? _previousReflectionProbes;
        private static int?  _previousPixelLightCount;
        private static int?  _previousMaxAdditionalLights;

        /// <summary>Apply the open-world quality bumps, capturing the originals first.  Idempotent.</summary>
        public static void EnableForOpenWorld()
        {
            if (_previousReflectionProbes.HasValue) return;

            try
            {
                _previousReflectionProbes = QualitySettings.realtimeReflectionProbes;
                _previousPixelLightCount  = QualitySettings.pixelLightCount;

                QualitySettings.realtimeReflectionProbes = OPEN_WORLD_REFLECTION_PROBES;
                QualitySettings.pixelLightCount          = OPEN_WORLD_PIXEL_LIGHT_COUNT;

                Debug.Log("[OWP] QualitySettingsTweak: realtimeReflectionProbes "
                          + _previousReflectionProbes + " -> " + OPEN_WORLD_REFLECTION_PROBES
                          + ", pixelLightCount " + _previousPixelLightCount
                          + " -> " + OPEN_WORLD_PIXEL_LIGHT_COUNT + ".");

                // URP additional-lights cap (drives street-lamp popping).  Best
                // effort: only applies when URP is the active pipeline, and is
                // wrapped separately so a non-URP build still gets the tweaks
                // above.
                ApplyMaxAdditionalLights();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] QualitySettingsTweak.EnableForOpenWorld failed: " + ex.Message);
                _previousReflectionProbes    = null;
                _previousPixelLightCount     = null;
                _previousMaxAdditionalLights = null;
            }
        }

        /// <summary>Restore the captured values.  Idempotent / no-op when idle.</summary>
        public static void Restore()
        {
            if (!_previousReflectionProbes.HasValue && !_previousPixelLightCount.HasValue
                && !_previousMaxAdditionalLights.HasValue) return;

            try
            {
                if (_previousReflectionProbes.HasValue)
                    QualitySettings.realtimeReflectionProbes = _previousReflectionProbes.Value;
                if (_previousPixelLightCount.HasValue)
                    QualitySettings.pixelLightCount = _previousPixelLightCount.Value;
                if (_previousMaxAdditionalLights.HasValue
                    && GetActiveUrpAsset() is UniversalRenderPipelineAsset urp)
                    urp.maxAdditionalLightsCount = _previousMaxAdditionalLights.Value;

                Debug.Log("[OWP] QualitySettingsTweak: restored realtimeReflectionProbes="
                          + _previousReflectionProbes + ", pixelLightCount="
                          + _previousPixelLightCount + ", maxAdditionalLights="
                          + _previousMaxAdditionalLights + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] QualitySettingsTweak.Restore failed: " + ex.Message);
            }

            _previousReflectionProbes    = null;
            _previousPixelLightCount     = null;
            _previousMaxAdditionalLights = null;
        }

        // Raise URP's per-object additional-light cap, capturing the original
        // first.  No-op (and nothing captured) when URP isn't the active
        // pipeline or it's already at/above our target.
        private static void ApplyMaxAdditionalLights()
        {
            if (!(GetActiveUrpAsset() is UniversalRenderPipelineAsset urp)) return;

            int current = urp.maxAdditionalLightsCount;
            if (current >= OPEN_WORLD_MAX_ADDITIONAL_LIGHTS) return; // already ample

            _previousMaxAdditionalLights = current;
            urp.maxAdditionalLightsCount = OPEN_WORLD_MAX_ADDITIONAL_LIGHTS;
            Debug.Log("[OWP] QualitySettingsTweak: URP maxAdditionalLightsCount "
                      + current + " -> " + urp.maxAdditionalLightsCount + ".");
        }

        // The active URP asset (quality-level override if present, else the
        // graphics default), or null on a non-URP / built-in pipeline.
        private static RenderPipelineAsset GetActiveUrpAsset()
        {
            return QualitySettings.renderPipeline ?? GraphicsSettings.defaultRenderPipeline;
        }
    }
}
