using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Hide the in-game UIMinimap while the mod is enabled.  Naive Hide()
    /// alone wasn't enough — UIManagerController.Event_Everyone_OnPlayerGameStateChanged
    /// re-shows it whenever the local player's PlayerPhase transitions to
    /// <c>Play</c> (after team/position select), so we also Harmony-prefix
    /// <c>UIMinimap.Show</c> to short-circuit those re-shows.  On disable
    /// the patch is reversed and the minimap is explicitly Show()'d once.
    /// </summary>
    public static class MinimapToggle
    {
        private const string HARMONY_ID = "openworldpractice.minimaptoggle";

        private static Harmony _harmony;
        private static bool _intentHidden;

        public static void Enable()
        {
            _intentHidden = true;
            PatchShow();
            Apply();
        }

        public static void Restore()
        {
            _intentHidden = false;
            UnpatchShow();
            Apply();
        }

        /// <summary>
        /// Re-assert the current intent against the live minimap instance.
        /// Each scene transition spawns a fresh UIMinimap, so callers (e.g.
        /// OnSceneLoaded) need a way to hide that new instance.
        /// </summary>
        public static void Reapply() => Apply();

        private static void Apply()
        {
            var minimap = UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
            if (minimap == null) return;

            if (_intentHidden)
            {
                // Call the base UIView.Hide directly via reflection-free path:
                // our prefix on UIMinimap.Show short-circuits *future* shows,
                // but the current visibility state has to be flipped off too.
                minimap.Hide();
            }
            else
            {
                minimap.Show();
            }
        }

        // ── Harmony patch ──────────────────────────────────────────────

        private static void PatchShow()
        {
            if (_harmony != null) return;

            try
            {
                _harmony = new Harmony(HARMONY_ID);
                var target = AccessTools.Method(typeof(UIMinimap), "Show");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap.Show not found — minimap may flicker back on phase changes.");
                    return;
                }
                var prefix = new HarmonyMethod(typeof(MinimapToggle), nameof(SkipShowPrefix));
                _harmony.Patch(target, prefix: prefix);
                Debug.Log("[OWP] MinimapToggle: UIMinimap.Show patched (suppressed while mod enabled).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] MinimapToggle.PatchShow failed: " + ex.Message);
            }
        }

        private static void UnpatchShow()
        {
            if (_harmony == null) return;
            try { _harmony.UnpatchSelf(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] MinimapToggle.UnpatchShow failed: " + ex.Message); }
            _harmony = null;
        }

        // Returning false from a Harmony prefix skips the original.  We also
        // populate __result so callers that check the return get a clean
        // "couldn't show" reply rather than uninitialized data.
        // ReSharper disable once UnusedMember.Global
        public static bool SkipShowPrefix(ref bool __result)
        {
            __result = false;
            return false;
        }
    }
}
