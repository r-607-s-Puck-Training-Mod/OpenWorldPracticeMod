using System;
using UnityEngine;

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
    /// </summary>
    public static class QualitySettingsTweak
    {
        // Open-world targets — match the values previously hardcoded in
        // ApplyOpenWorldClientSide so behaviour is unchanged while active.
        private const bool OPEN_WORLD_REFLECTION_PROBES = true;
        private const int  OPEN_WORLD_PIXEL_LIGHT_COUNT = 4;

        // Null = idle (no override held).  Non-null = we overrode and are
        // holding the originals for restore.
        private static bool? _previousReflectionProbes;
        private static int?  _previousPixelLightCount;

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
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] QualitySettingsTweak.EnableForOpenWorld failed: " + ex.Message);
                _previousReflectionProbes = null;
                _previousPixelLightCount  = null;
            }
        }

        /// <summary>Restore the captured values.  Idempotent / no-op when idle.</summary>
        public static void Restore()
        {
            if (!_previousReflectionProbes.HasValue && !_previousPixelLightCount.HasValue) return;

            try
            {
                if (_previousReflectionProbes.HasValue)
                    QualitySettings.realtimeReflectionProbes = _previousReflectionProbes.Value;
                if (_previousPixelLightCount.HasValue)
                    QualitySettings.pixelLightCount = _previousPixelLightCount.Value;

                Debug.Log("[OWP] QualitySettingsTweak: restored realtimeReflectionProbes="
                          + _previousReflectionProbes + ", pixelLightCount="
                          + _previousPixelLightCount + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] QualitySettingsTweak.Restore failed: " + ex.Message);
            }

            _previousReflectionProbes = null;
            _previousPixelLightCount  = null;
        }
    }
}
