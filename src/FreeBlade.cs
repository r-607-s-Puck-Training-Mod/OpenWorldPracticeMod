using System.Reflection;
using HarmonyLib;
using MyPuckMod.UI;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Client-side "free blade" toggle: removes the vanilla blade-angle clamp on
    /// the LOCAL player so the stick blade can angle the full sbyte range instead
    /// of the game's ±4 steps (±50°).  Per-player, off by default; the state
    /// persists in <see cref="OWPKeybindConfig.FreeBlade"/> and is flipped via the
    /// bindable <c>/owp_freeblade</c> command or the F1 settings toggle.
    ///
    /// Mechanism (verified against the b1117 decompile): PlayerInput clamps its
    /// blade-angle buffer to [minimumBladeAngle, maximumBladeAngle] (both private
    /// int, -4 / +4) inside OnBladeAngleUp/DownActionPerformed before writing
    /// BladeAngleInput.  BladeAngleInput is a NetworkedInput&lt;sbyte&gt; whose
    /// ClientValue replicates to the server, and Stick reads ServerValue *
    /// bladeAngleStep with NO re-clamp — so widening the two local clamp fields to
    /// the full sbyte range (±127) unlocks the blade end-to-end.  Purely
    /// client-side (each modded client widens only its own PlayerInput); nothing
    /// extra is sent to the server beyond the already-networked blade value.
    ///
    /// Only active while the mod itself is active (<see cref="Net.ModPresence"/>):
    /// <see cref="Tick"/> runs from OWPUI.Update's mod-active path and
    /// <see cref="Suspend"/> from its inert path, so free blade never leaks onto a
    /// vanilla / competitive server where OWP isn't loaded.
    /// </summary>
    public static class FreeBlade
    {
        // Vanilla clamp bounds (PlayerInput.minimumBladeAngle / maximumBladeAngle
        // in the b1117 decompile).  Restored verbatim when the toggle is off.
        private const int VANILLA_MIN = -4;
        private const int VANILLA_MAX = 4;
        // Full range of the sbyte BladeAngleInput — "fully unclamped".
        private const int FREE_MIN = -127;
        private const int FREE_MAX = 127;

        private static readonly FieldInfo _fMin    = AccessTools.Field(typeof(PlayerInput), "minimumBladeAngle");
        private static readonly FieldInfo _fMax    = AccessTools.Field(typeof(PlayerInput), "maximumBladeAngle");
        private static readonly FieldInfo _fBuffer = AccessTools.Field(typeof(PlayerInput), "bladeAngleBuffer");

        // The PlayerInput we currently have widened (Unity-null once its owner
        // respawns / despawns).  A fresh instance spawns with every respawn, so
        // Tick re-applies when it changes.
        private static PlayerInput _applied;
        private static bool _loggedMissingFields;

        public static bool Enabled => OWPKeybindManager.Config != null && OWPKeybindManager.Config.FreeBlade;

        /// <summary>Flip the toggle, persist it, and apply immediately.  Returns the new state.</summary>
        public static bool Toggle()
        {
            var cfg = OWPKeybindManager.Config;
            if (cfg == null) return false;
            cfg.FreeBlade = !cfg.FreeBlade;
            OWPKeybindManager.SaveConfig();
            Tick();
            return cfg.FreeBlade;
        }

        /// <summary>
        /// Per-frame (mod-active path).  Widens the local PlayerInput when the
        /// toggle is on and the instance changed (respawn resets the clamp to
        /// vanilla); restores + forgets it when the toggle is off.  Cheap — a
        /// reference compare in the steady state.
        /// </summary>
        // Last state we told the server about, so we send only on change.
        private static bool _sentState;
        private static bool _sentAny;

        /// <summary>
        /// Tell the server what we want. REQUIRED, not an optimisation:
        /// PlayerInput.Server_BladeAngleInputRpc re-clamps the incoming angle against the
        /// SERVER's copy of minimumBladeAngle/maximumBladeAngle, so widening the local copy
        /// alone gets clamped straight back before Stick ever reads it. The client half below
        /// still matters, because it is what lets the local input buffer reach past +/-4 in
        /// the first place; the two halves are both necessary and neither is sufficient.
        /// </summary>
        private static void PushStateToServer()
        {
            bool want = Enabled;
            if (_sentAny && want == _sentState) return;
            try
            {
                Net.OpenWorldNetworkSync.SendCommandToServer(
                    Net.FreeBladeServer.Command + (want ? " 1" : " 0"));
                _sentState = want;
                _sentAny = true;
            }
            catch { /* retried on the next change */ }
        }

        /// <summary>Forget what the server knows, so a reconnect re-announces.</summary>
        public static void ResetServerState() { _sentAny = false; }

        public static void Tick()
        {
            PushStateToServer();
            var pi = LocalInput();
            if (Enabled)
            {
                if (pi != null && !ReferenceEquals(pi, _applied))
                {
                    ApplyBounds(pi, free: true);
                    _applied = pi;
                }
            }
            else if (_applied != null)
            {
                ApplyBounds(_applied, free: false);
                _applied = null;
            }
        }

        /// <summary>
        /// Mod-inert path: force the blade back to vanilla and forget the
        /// instance, so free blade is dormant on servers where OWP isn't active.
        /// </summary>
        public static void Suspend()
        {
            if (_applied != null)
            {
                ApplyBounds(_applied, free: false);
                _applied = null;
            }
        }

        private static void ApplyBounds(PlayerInput pi, bool free)
        {
            // Say so rather than failing silently: a null field ref here means the reflection
            // no longer matches the build, and the old code just returned.
            if (_fMin == null || _fMax == null)
            {
                if (!_loggedMissingFields)
                {
                    _loggedMissingFields = true;
                    Debug.LogWarning("[OWP] FreeBlade: PlayerInput blade-angle fields did not resolve on "
                                     + "this build, so the local clamp cannot be widened.");
                }
                return;
            }
            if (pi == null) return;
            try
            {
                // Widen / restore the clamp first — the important part — so a
                // failure in the optional angle-reset below can't leave the
                // bounds half-set.
                _fMin.SetValue(pi, free ? FREE_MIN : VANILLA_MIN);
                _fMax.SetValue(pi, free ? FREE_MAX : VANILLA_MAX);

                if (!free)
                {
                    // Snap a currently-extreme blade back into the vanilla range
                    // so it doesn't stay cocked until the next up/down press
                    // re-clamps the buffer.
                    var input = pi.BladeAngleInput;
                    if (input != null)
                    {
                        sbyte cur = input.ClientValue;
                        sbyte cl  = (sbyte)Mathf.Clamp((int)cur, VANILLA_MIN, VANILLA_MAX);
                        if (cl != cur) input.ClientValue = cl;
                        _fBuffer?.SetValue(pi, (float)cl);
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] FreeBlade apply failed: " + ex.Message);
            }
        }

        private static PlayerInput LocalInput()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            var lp = pm != null ? pm.GetLocalPlayer() : null;
            return lp != null ? lp.PlayerInput : null;
        }
    }
}
