using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side grace window: when a puck is teleported or freshly
    /// spawned, its StickCollider is disabled for a short time so the
    /// puck dropping onto / next to a stick can't register a spurious
    /// stick touch — which would otherwise knock the puck and stamp a
    /// false last-touch (skewing the last-touch gate / scoring).  The
    /// collider is re-enabled and the component self-destroys when the
    /// window elapses.  Re-applying (another tp/spawn during the window)
    /// just extends it.
    ///
    /// Only the StickCollider is touched — the puck still collides with
    /// ice / boards / world during the grace, so it falls and settles
    /// normally.  0.25 s is long enough to swallow the spawn-frame
    /// overlap but short enough that a deliberate throw (which takes
    /// longer to wind up) still registers once the window passes.
    /// </summary>
    public class PuckStickGrace : MonoBehaviour
    {
        public const float DefaultSeconds = 0.25f;

        private Collider _stickCollider;
        private float    _reenableAtAbs;
        // The component is kept (not Destroyed) and goes dormant between
        // graces.  Destroying-and-readding raced with a same-frame
        // re-Apply: a re-Apply could reconfigure a component already
        // queued for destruction, whose OnDestroy then re-enabled the
        // collider and silently dropped the new grace.  A dormant flag
        // sidesteps that entirely.
        private bool _active;

        /// <summary>Begin (or extend) a stick-collision grace on the puck.</summary>
        public static void Apply(Puck puck, float seconds)
        {
            if (puck == null) return;
            var stick = puck.StickCollider;
            if (stick == null) return;
            var g = puck.GetComponent<PuckStickGrace>();
            if (g == null) g = puck.gameObject.AddComponent<PuckStickGrace>();
            g._stickCollider = stick;
            g._reenableAtAbs = Time.time + seconds;
            g._active = true;
            stick.enabled = false;
        }

        private void Update()
        {
            if (!_active || Time.time < _reenableAtAbs) return;
            if (_stickCollider != null) _stickCollider.enabled = true;
            _active = false;
        }

        // Safety: if torn down mid-grace (puck despawn) while still
        // active, leave the collider enabled so a pooled/reused puck
        // object never comes back permanently stick-dead.  A genuinely-
        // destroyed collider reads null here and is skipped.
        private void OnDestroy()
        {
            if (_active && _stickCollider != null) _stickCollider.enabled = true;
        }
    }
}
