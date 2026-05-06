using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Stops the base-game from spawning warmup / play pucks at game-phase
    /// transitions.  The open-world mod uses <see cref="PerPlayerPuckManager"/>
    /// to give each player their own dedicated puck via direct
    /// <c>PuckManager.Server_SpawnPuck</c> calls — the phase-driven spawns
    /// just clutter the platform with extras at warmup start.
    ///
    /// Implemented as a Harmony prefix on
    /// <c>PuckManager.Server_SpawnPucksForPhase(GamePhase)</c> that returns
    /// false to short-circuit the original method.  The
    /// <c>Server_SpawnPuck</c> path used by <see cref="PerPlayerPuckManager"/>
    /// is unaffected.
    /// </summary>
    public static class WarmupPuckSuppressor
    {
        private const string HARMONY_ID = "openworldpractice.warmuppucks";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var target = AccessTools.Method(typeof(PuckManager), "Server_SpawnPucksForPhase");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: PuckManager.Server_SpawnPucksForPhase not found — base pucks will still spawn.");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(WarmupPuckSuppressor), nameof(SkipPrefix));
                _harmony.Patch(target, prefix: prefix);

                _patched = true;
                Debug.Log("[OWP] WarmupPuckSuppressor patched — phase-driven puck spawns disabled.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] WarmupPuckSuppressor patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] WarmupPuckSuppressor UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // Harmony prefix — returning false prevents the original from running.
        // ReSharper disable once UnusedMember.Global
        public static bool SkipPrefix(GamePhase phase)
        {
            // Logged at info level rather than warning since this fires every
            // time the game-mode advances phase — noisy if it were a warning.
            Debug.Log("[OWP] WarmupPuckSuppressor: skipping base-game puck spawn for phase " + phase + ".");
            return false;
        }
    }
}
