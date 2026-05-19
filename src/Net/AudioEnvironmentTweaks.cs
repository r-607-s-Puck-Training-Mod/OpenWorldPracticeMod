using System.Linq;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// The arena's AudioReverbZone is centred on the rink with a small default
    /// max distance.  Out on the open-world platform we sit far outside it,
    /// which causes Unity to apply the dampened "outside reverb" preset — that
    /// muffled / echoless sound the player would otherwise hear.  Two things
    /// matter:
    ///
    ///   * <c>minDistance</c> — radius where reverb is at FULL strength.
    ///   * <c>maxDistance</c> — radius beyond which reverb has no effect.
    ///     Between min and max, reverb fades linearly.
    ///
    /// We push BOTH out to comfortably contain anything the open-world precision
    /// can address (≈ 437 m at precision 75).  Just bumping maxDistance isn't
    /// enough on its own — that only widens the fade-out tail, so at 200 m you'd
    /// still hear thin/dry reverb because minDistance was still ~10.
    /// </summary>
    public static class AudioEnvironmentTweaks
    {
        // Plenty of headroom — the platform never extends past ~437 m from the
        // origin under the current OPEN_WORLD_PRECISION (75).  5000 m fits any
        // conceivable custom map without any perf cost (it's just a distance
        // check, not a physical volume).
        private const float OPEN_WORLD_REVERB_MIN_DISTANCE = 5000f;
        private const float OPEN_WORLD_REVERB_MAX_DISTANCE = 6000f;

        private static AudioReverbZone _cachedZone;
        private static float _originalMinDistance = -1f;
        private static float _originalMaxDistance = -1f;
        private static Vector3 _originalPosition;
        private static bool _modified;

        public static void ExtendForOpenWorld()
        {
            if (NetworkRoles.IsDedicatedServer) return; // server has no audio

            // Scene unload destroys the cached zone (Unity-null).  Forget the
            // stale "originals" — they belonged to a different AudioReverbZone
            // instance — so the freshly-found zone's defaults get captured
            // correctly on the re-find below.  Without this, Restore() would
            // write the *previous* zone's originals into the new zone.
            if (_cachedZone == null && _modified)
            {
                _modified = false;
                _originalMinDistance = -1f;
                _originalMaxDistance = -1f;
            }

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
                _originalMinDistance = _cachedZone.minDistance;
                _originalMaxDistance = _cachedZone.maxDistance;
                _originalPosition = _cachedZone.transform.position;
                _modified = true;
            }

            _cachedZone.gameObject.SetActive(true);
            _cachedZone.transform.position = Vector3.zero;
            _cachedZone.minDistance = OPEN_WORLD_REVERB_MIN_DISTANCE;
            _cachedZone.maxDistance = OPEN_WORLD_REVERB_MAX_DISTANCE;
            Debug.Log("[OWP] AudioReverbZone extended (min=" + OPEN_WORLD_REVERB_MIN_DISTANCE
                      + ", max=" + OPEN_WORLD_REVERB_MAX_DISTANCE + ") for open world.");
        }

        public static void Restore()
        {
            if (!_modified || _cachedZone == null) return;

            _cachedZone.minDistance = _originalMinDistance;
            _cachedZone.maxDistance = _originalMaxDistance;
            _cachedZone.transform.position = _originalPosition;
            Debug.Log("[OWP] AudioReverbZone restored to vanilla (min=" + _originalMinDistance
                      + ", max=" + _originalMaxDistance + ").");

            _modified = false;
            _cachedZone = null;
            _originalMinDistance = -1f;
            _originalMaxDistance = -1f;
        }
    }
}
