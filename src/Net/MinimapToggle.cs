using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Tracks an "intent" — hidden while the mod is enabled, restored on
    /// disable — and reapplies it whenever scenes reload (each scene spawns
    /// a fresh UIMinimap, so we have to re-hide it).
    /// </summary>
    public static class MinimapToggle
    {
        private static bool _intentHidden;

        public static void Enable()
        {
            _intentHidden = true;
            Apply();
        }

        public static void Restore()
        {
            _intentHidden = false;
            Apply();
        }

        public static void Reapply() => Apply();

        private static void Apply()
        {
            var minimap = Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
            if (minimap == null) return;
            if (_intentHidden) minimap.Hide();
            else minimap.Show();
        }
    }
}
