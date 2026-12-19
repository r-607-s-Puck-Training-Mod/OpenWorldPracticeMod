using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.UI
{
    /// <summary>
    /// Lets OWP panels hold the cursor and block game input under B1692's UI.
    ///
    /// UIManager.RefreshUIState rebuilds GlobalStateManager.UIState every frame
    /// from its registered UIViews, which don't include ours. A one-off write of
    /// IsMouseRequired is therefore overwritten next frame, and re-asserting it
    /// from our own Update flips the state (and the cursor, via UIStateChanged)
    /// twice a frame. Instead, while <see cref="Captured"/> is set this prefix
    /// publishes the captured state in place of the vanilla computation, so the
    /// setter only fires on real open/close edges. UIManager runs at execution
    /// order -100, so PlayerInput sees the blocked state in the same frame.
    ///
    /// The game owns the Unity cursor: ApplicationManager sets it from
    /// UIState.IsMouseRequired, but only when UIState CHANGES. So on release we
    /// must not restore a cursor snapshot taken when the panel opened (on join
    /// that snapshot is "locked + hidden", taken before team select appeared),
    /// and we can't rely on the game re-applying it either: if the vanilla
    /// state after release equals our captured one (team select also requires
    /// the mouse), no UIStateChanged fires. <see cref="Release"/> therefore
    /// re-applies the cursor from the first vanilla UIState computed after it.
    /// </summary>
    internal static class OwpInputCapture
    {
        private static Harmony _harmony;
        private static bool _cursorResyncPending;

        /// <summary>True while an OWP panel or modal owns cursor + input.</summary>
        internal static bool Captured;

        /// <summary>
        /// Drops the capture and hands the cursor back to whatever the game's
        /// own UI wants on the next RefreshUIState.
        /// </summary>
        internal static void Release()
        {
            Captured = false;
            if (_harmony != null)
            {
                _cursorResyncPending = true;
                return;
            }
            // Patch missing: nothing recomputes for us, so apply what the
            // current state says right away.
            ApplyCursorFromUIState();
        }

        // Mirrors ApplicationManager.SetMouseVisibility, without its debounce.
        private static void ApplyCursorFromUIState()
        {
            try
            {
                bool visible = GlobalStateManager.UIState.IsMouseRequired;
                Cursor.visible = visible;
                Cursor.lockState = visible ? CursorLockMode.None : CursorLockMode.Locked;
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] OwpInputCapture cursor resync failed: " + ex.Message); }
        }

        internal static void Enable()
        {
            if (_harmony != null) return;
            try
            {
                var target = AccessTools.Method(typeof(UIManager), "RefreshUIState");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] OwpInputCapture: UIManager.RefreshUIState not found; panels won't block game input.");
                    return;
                }
                _harmony = new Harmony("openworldpractice.OwpInputCapture");
                _harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(OwpInputCapture), nameof(RefreshUIStatePrefix)),
                    postfix: new HarmonyMethod(typeof(OwpInputCapture), nameof(RefreshUIStatePostfix)));
                Debug.Log("[OWP] OwpInputCapture: UIManager.RefreshUIState patched.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OwpInputCapture patch failed: " + ex.Message);
                _harmony = null;
            }
        }

        internal static void Disable()
        {
            Captured = false;
            _cursorResyncPending = false;
            if (_harmony == null) return;
            try { _harmony.UnpatchSelf(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] OwpInputCapture unpatch failed: " + ex.Message); }
            _harmony = null;
        }

        /// <summary>
        /// Applies the captured state immediately (for the frame the panel opens
        /// in), ahead of the next RefreshUIState.
        /// </summary>
        internal static void Apply()
        {
            try { GameApi.SetInputCapturedState(ClickHeld()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] OwpInputCapture apply failed: " + ex.Message); }
        }

        private static bool RefreshUIStatePrefix()
        {
            if (!Captured) return true;
            try
            {
                GameApi.SetInputCapturedState(ClickHeld());
                return false;
            }
            catch
            {
                return true;
            }
        }

        // Runs after the vanilla computation (skipped while captured).
        private static void RefreshUIStatePostfix()
        {
            if (!_cursorResyncPending || Captured) return;
            _cursorResyncPending = false;
            ApplyCursorFromUIState();
        }

        private static bool ClickHeld()
        {
            var click = InputManager.ClickAction;
            return click != null && click.IsPressed();
        }
    }
}
