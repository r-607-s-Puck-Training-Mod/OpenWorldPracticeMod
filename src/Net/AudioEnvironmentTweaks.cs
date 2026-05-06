using System.Linq;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// The arena's AudioReverbZone is centred on the rink with a default
    /// max distance of ~80 m.  At x = 200 (open world) we sit far outside
    /// it, which causes Unity to apply the dampened "outside reverb" preset
    /// — that's the muffled / echoless sound the user reported.  We solve
    /// it the same way the CompetitiveAdjustments mod does: extend the
    /// reverb zone's maxDistance so the open world is still considered
    /// "inside" the reverb volume.
    /// </summary>
    public static class AudioEnvironmentTweaks
    {
        // Open-world platform sits at x = 200, so 500 comfortably keeps
        // it inside.
        private const float OPEN_WORLD_REVERB_RADIUS = 500f;

        private static AudioReverbZone _cachedZone;
        private static float _originalMaxDistance = -1f;
        private static Vector3 _originalPosition;
        private static bool _modified;

        public static void ExtendForOpenWorld()
        {
            if (NetworkRoles.IsDedicatedServer) return; // server has no audio

            if (_cachedZone == null)
                _cachedZone = Resources.FindObjectsOfTypeAll<AudioReverbZone>()
                    .FirstOrDefault(z => z != null && z.gameObject.scene.IsValid());

            if (_cachedZone == null)
            {
                Debug.LogWarning("[OWP] No AudioReverbZone found — open-world echo fix skipped.");
                return;
            }

            if (!_modified)
            {
                _originalMaxDistance = _cachedZone.maxDistance;
                _originalPosition = _cachedZone.transform.position;
                _modified = true;
            }

            _cachedZone.gameObject.SetActive(true);
            _cachedZone.transform.position = Vector3.zero;
            _cachedZone.maxDistance = OPEN_WORLD_REVERB_RADIUS;
            Debug.Log("[OWP] AudioReverbZone extended to " + OPEN_WORLD_REVERB_RADIUS + " m for open world.");
        }

        public static void Restore()
        {
            if (!_modified || _cachedZone == null) return;

            _cachedZone.maxDistance = _originalMaxDistance;
            _cachedZone.transform.position = _originalPosition;
            Debug.Log("[OWP] AudioReverbZone restored to vanilla " + _originalMaxDistance + " m.");

            _modified = false;
            _cachedZone = null;
            _originalMaxDistance = -1f;
        }
    }
}
