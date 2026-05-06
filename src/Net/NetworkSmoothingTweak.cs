using System;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Forces <c>SynchronizedObjectManager.UseNetworkSmoothing = true</c>
    /// on the local client while the open world is active.
    ///
    /// When the flag is false (the default), the synchronizer's
    /// <c>Client_SynchronizeObjects</c> ([Puck.decompiled.cs:23744]) snaps
    /// each decoded position straight onto the transform via
    /// <c>SynchronizedObject.OnClientTick</c> — no interpolation between
    /// network ticks.  At vanilla precision (655, 1.5 mm grid step) those
    /// snaps are tiny.  At our open-world precision (75, 13 mm grid) they
    /// are visible jitter, so we enable smoothing to lerp between snapshots.
    ///
    /// When the flag is true, decoded positions go through
    /// <c>OnClientSmoothTick</c> + the <c>SnapshotInterpolation</c> buffer,
    /// which lerps between snapshots — the 13.3 mm grid steps blur into
    /// continuous motion.  This is the same setting Puck exposes in its
    /// own settings menu; we toggle the runtime flag directly so we don't
    /// persist a value the player didn't choose.
    ///
    /// CompetitiveAdjustments' threshold patch is a different fix (it
    /// reduces redundant packet sends at low precision); it does NOT
    /// smooth the visible snap, which is what this helper does.
    /// </summary>
    public static class NetworkSmoothingTweak
    {
        // The strength multiplies SnapshotInterpolation.bufferTimeMultiplier
        // (Puck.decompiled.cs:23764).  Higher = more buffered snapshots in
        // flight = more cushion for the lerp to hide grid-step quantization.
        // At precision 75 (13 mm grid) we want max masking, so 3.
        private const int OPEN_WORLD_SMOOTHING_STRENGTH = 3;

        // Null = we haven't overridden anything (idle).
        // Non-null = we overrode the flag and are holding the originals.
        private static bool? _previousUseSmoothing;
        private static int?  _previousStrength;

        /// <summary>
        /// Force <c>UseNetworkSmoothing = true</c> on the local
        /// SynchronizedObjectManager and widen its smoothing buffer.
        /// Idempotent.
        ///
        /// Important caveat: <see cref="SynchronizedObjectManager.Update"/>
        /// only runs the snapshot interpolator on a non-server peer
        /// (Puck.decompiled.cs:23569 — <c>else if (UseNetworkSmoothing)</c>
        /// is gated by the <c>IsServer</c> branch above it).  So on a HOST
        /// the smoothing path never runs and this tweak is a no-op for the
        /// host's view; pure clients connecting to that host get the full
        /// benefit.  We log which case we're in so it's obvious from the log.
        /// </summary>
        public static void EnableForOpenWorld()
        {
            if (_previousUseSmoothing.HasValue) return;

            try
            {
                var mgr = NetworkBehaviourSingleton<SynchronizedObjectManager>.Instance;
                if (mgr == null)
                {
                    Debug.LogWarning("[OWP] NetworkSmoothingTweak: SynchronizedObjectManager not available — skipping smoothing override.");
                    return;
                }

                bool prevSmoothing = mgr.UseNetworkSmoothing;
                int  prevStrength = mgr.NetworkSmoothingStrength;
                _previousUseSmoothing = prevSmoothing;
                _previousStrength     = prevStrength;

                mgr.UseNetworkSmoothing      = true;
                mgr.NetworkSmoothingStrength = OPEN_WORLD_SMOOTHING_STRENGTH;

                bool isServer = Unity.Netcode.NetworkManager.Singleton != null
                                && Unity.Netcode.NetworkManager.Singleton.IsServer;

                Debug.Log("[OWP] NetworkSmoothingTweak: UseNetworkSmoothing "
                          + prevSmoothing + " -> true, strength "
                          + prevStrength + " -> " + OPEN_WORLD_SMOOTHING_STRENGTH
                          + " (peer is " + (isServer ? "SERVER/HOST — interpolator does not run on host, fix only benefits remote pure clients" : "PURE CLIENT — interpolator will run, smoothing 13 mm grid")
                          + ").");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NetworkSmoothingTweak.EnableForOpenWorld failed: " + ex.Message);
                _previousUseSmoothing = null;
                _previousStrength = null;
            }
        }

        /// <summary>Restore the flags to whatever they were before we overrode them.</summary>
        public static void Restore()
        {
            if (!_previousUseSmoothing.HasValue && !_previousStrength.HasValue) return;

            try
            {
                var mgr = NetworkBehaviourSingleton<SynchronizedObjectManager>.Instance;
                if (mgr != null)
                {
                    if (_previousUseSmoothing.HasValue && mgr.UseNetworkSmoothing != _previousUseSmoothing.Value)
                        mgr.UseNetworkSmoothing = _previousUseSmoothing.Value;
                    if (_previousStrength.HasValue && mgr.NetworkSmoothingStrength != _previousStrength.Value)
                        mgr.NetworkSmoothingStrength = _previousStrength.Value;

                    Debug.Log("[OWP] NetworkSmoothingTweak: restored UseNetworkSmoothing="
                              + _previousUseSmoothing + ", strength=" + _previousStrength + ".");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NetworkSmoothingTweak.Restore failed: " + ex.Message);
            }

            _previousUseSmoothing = null;
            _previousStrength = null;
        }
    }
}
