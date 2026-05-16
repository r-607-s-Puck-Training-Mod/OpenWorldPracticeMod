using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Hide the in-game UIMinimap while the mod is enabled.  We do this three
    /// ways at once because the game has multiple paths that re-show it:
    ///
    ///   1. Harmony prefix on <c>UIMinimap.Show</c> — short-circuits future
    ///      Show() calls (UIManagerController calls this when the local
    ///      player's <c>PlayerPhase</c> transitions to <c>Play</c>, plus
    ///      Event_OnShowMinimapChanged etc.).  We patch the DECLARED override
    ///      on UIMinimap (not the inherited UIView.Show) so virtual dispatch
    ///      hits our prefix.
    ///
    ///   2. <see cref="Apply"/> calls Hide() AND forces
    ///      <c>View.style.display = None</c> directly.  Hide() alone wasn't
    ///      enough if IsVisible got out of sync, and the direct display
    ///      override survives any harmless re-Show that slipped through.
    ///
    ///   3. <see cref="Reapply"/> is called on every scene transition since
    ///      each scene spawns a fresh UIMinimap.
    ///
    /// On disable the patch is reversed, the display override is cleared, and
    /// the minimap is explicitly <see cref="UIMinimap.Show"/>'d to bring it
    /// back to normal play state.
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

        public static void Reapply() => Apply();

        private static void Apply()
        {
            var minimap = UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
            if (minimap == null) return;

            if (_intentHidden)
            {
                // Sync the IsVisible flag (so subsequent Toggle/Hide checks
                // are correct) AND force display:None on the actual VisualElement
                // — the patch on Show prevents future flips back to Flex.
                minimap.Hide();
                if (minimap.View != null)
                    minimap.View.style.display = DisplayStyle.None;
            }
            else
            {
                // Clear our direct display override.  Visibility is then
                // dictated by whether we're in active play or the locker
                // room / main menu — mirroring the game's own controllers
                // (UIMinimapController.Event_OnShowMinimapChanged gates
                // Show/Hide on Phase != LockerRoom).  Calling Show()
                // unconditionally here was leaving the minimap visible
                // in the locker room after a disconnect.
                if (minimap.View != null)
                    minimap.View.style.display = DisplayStyle.Flex;

                if (IsInLockerRoomOrMenu())
                    minimap.Hide();
                else
                    minimap.Show();
            }
        }

        // Match UIMinimapController's own visibility gating.  Wrapped in a
        // try because GlobalStateManager / UIState are game-internal types
        // that might change between Puck builds; returning "looks like a
        // menu" on any reflection failure keeps us erring toward hidden,
        // which is the safer default.
        private static bool IsInLockerRoomOrMenu()
        {
            try
            {
                var uiState = GlobalStateManager.UIState;
                return uiState.Phase == UIPhase.LockerRoom;
            }
            catch
            {
                return true;
            }
        }

        // ── Harmony patch ──────────────────────────────────────────────

        private static void PatchShow()
        {
            if (_harmony != null) return;

            try
            {
                _harmony = new Harmony(HARMONY_ID);

                // DeclaredMethod returns the UIMinimap-specific override, not
                // the inherited UIView.Show.  Virtual dispatch hits the override
                // so patching the base wouldn't intercept anything.
                var target = AccessTools.DeclaredMethod(typeof(UIMinimap), "Show", new Type[0])
                             ?? AccessTools.Method(typeof(UIMinimap), "Show");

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

        // ReSharper disable once UnusedMember.Global
        public static bool SkipShowPrefix(ref bool __result)
        {
            __result = false;
            return false;
        }
    }
}
