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

        // Cached reference so the 2 Hz Apply() loop doesn't walk the whole
        // scene graph every tick.  Unity-null on scene reload (the cached
        // UIMinimap dies with the scene); we re-find on the next Apply().
        private static UIMinimap _cachedMinimap;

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
            // Cache hit: avoid the FindFirstObjectByType scan (walks every
            // GameObject in the scene) on the 2 Hz reapply path.  Cache is
            // Unity-null after scene reload, so the != null guard naturally
            // triggers a refresh.
            if (_cachedMinimap == null)
                _cachedMinimap = UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
            var minimap = _cachedMinimap;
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
                // Restore path.  Mirror the game's own visibility gating
                // (UIMinimapController.Event_OnShowMinimapChanged: hide in
                // LockerRoom/menu, show in Playing).
                //
                // Do NOT pre-set display=Flex here: UIView.Hide() short-circuits
                // when IsVisible is already false (which it is whenever Enable()
                // left us hidden), and our previous "flip to Flex first, then
                // Hide()" recipe stuck at Flex in that case — the bug where
                // disabling the mod in the locker room popped the minimap.
                // Write display directly based on intent so we don't depend on
                // Hide()/Show() resetting it via OnIsVisibileChanged.
                if (IsInLockerRoomOrMenu())
                {
                    if (minimap.View != null)
                        minimap.View.style.display = DisplayStyle.None;
                }
                else
                {
                    // Playing phase: Show() flips IsVisible→true which
                    // triggers OnIsVisibileChanged to set display=Flex.  The
                    // explicit display write covers the case where IsVisible
                    // was already true and Show() bailed.
                    minimap.Show();
                    if (minimap.View != null)
                        minimap.View.style.display = DisplayStyle.Flex;
                }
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
