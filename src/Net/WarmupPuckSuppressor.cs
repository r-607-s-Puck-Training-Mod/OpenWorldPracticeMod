using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Owns the server-side puck lifecycle so the open-world mod's per-player
    /// pucks aren't fighting the base game's phase-driven warmup/play spawns
    /// and the mass-despawn calls that hit at every phase boundary.
    ///
    /// Two Harmony patches:
    ///
    ///   1. <c>PuckManager.Server_SpawnPucksForPhase(GamePhase)</c> → prefix
    ///      returns false.  Blocks the original "spawn N pucks at PuckPositions"
    ///      logic that fires on Warmup / Play transitions.
    ///
    ///   2. <c>PuckManager.Server_DespawnPucks(bool)</c> → prefix replaces the
    ///      body with a filtered version that despawns only pucks NOT owned by
    ///      <see cref="PerPlayerPuckManager"/>.  Without this, the despawn cascade
    ///      that fires before warmup-/face-off-/replay-spawns nukes every per-player
    ///      puck on the platform.  Replay pucks honour the original includeReplay
    ///      flag so replay tooling still gets a clean slate.
    /// </summary>
    public static class WarmupPuckSuppressor
    {
        private const string HARMONY_ID = "openworldpractice.warmuppucks";

        private static Harmony _harmony;
        private static bool _patched;
        private static System.Reflection.FieldInfo _pucksField;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var spawnTarget = AccessTools.Method(typeof(PuckManager), "Server_SpawnPucksForPhase");
                if (spawnTarget == null)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: PuckManager.Server_SpawnPucksForPhase not found — base pucks will still spawn.");
                    return;
                }
                _harmony.Patch(spawnTarget,
                    prefix: new HarmonyMethod(typeof(WarmupPuckSuppressor), nameof(SkipSpawnPucksForPhasePrefix)));

                var despawnTarget = AccessTools.Method(typeof(PuckManager), "Server_DespawnPucks");
                if (despawnTarget == null)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: PuckManager.Server_DespawnPucks not found — per-player pucks may be wiped on phase changes.");
                }
                else
                {
                    _harmony.Patch(despawnTarget,
                        prefix: new HarmonyMethod(typeof(WarmupPuckSuppressor), nameof(FilteredDespawnPucksPrefix)));
                }

                _patched = true;
                Debug.Log("[OWP] WarmupPuckSuppressor patched — phase puck spawns blocked, per-player pucks protected from mass despawn.");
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
            _pucksField = null;
        }

        // ReSharper disable once UnusedMember.Global
        public static bool SkipSpawnPucksForPhasePrefix(GamePhase phase)
        {
            // Logged at info level rather than warning since this fires every
            // time the game-mode advances phase — noisy if it were a warning.
            Debug.Log("[OWP] WarmupPuckSuppressor: skipping base-game puck spawn for phase " + phase + ".");
            return false;
        }

        /// <summary>
        /// Replacement for <c>PuckManager.Server_DespawnPucks(bool)</c>: walks
        /// the puck list ourselves and skips anything <see cref="PerPlayerPuckManager"/>
        /// owns.  Without this, the game's phase-boundary "wipe all pucks" calls
        /// would also nuke our per-player pucks; players would be left puck-less
        /// until the next character respawn.
        /// </summary>
        // ReSharper disable once UnusedMember.Global
        public static bool FilteredDespawnPucksPrefix(PuckManager __instance, bool includeReplay)
        {
            try
            {
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                    return false;
                if (__instance == null)
                    return true; // fall through to original

                if (_pucksField == null)
                    _pucksField = AccessTools.Field(typeof(PuckManager), "pucks");
                if (_pucksField == null)
                {
                    // Reflection failed once; let the original run.  Worst case
                    // is the legacy behaviour — pucks get wiped on warmup.
                    return true;
                }

                if (!(_pucksField.GetValue(__instance) is System.Collections.IEnumerable list))
                    return true;

                // Snapshot before iterating — Server_DespawnPuck mutates the
                // underlying list.
                var snapshot = new List<Puck>();
                foreach (var entry in list)
                    if (entry is Puck p) snapshot.Add(p);

                int kept = 0, killed = 0;
                foreach (Puck puck in snapshot)
                {
                    if (puck == null) continue;
                    if (PerPlayerPuckManager.IsOwnedPuck(puck)) { kept++; continue; }
                    bool isReplay = puck.IsReplay != null && puck.IsReplay.Value;
                    if (!includeReplay && isReplay) continue;
                    try { __instance.Server_DespawnPuck(puck); killed++; }
                    catch (Exception ex)
                    {
                        Debug.LogWarning("[OWP] WarmupPuckSuppressor: Server_DespawnPuck threw: " + ex.Message);
                    }
                }
                Debug.Log("[OWP] WarmupPuckSuppressor: Server_DespawnPucks intercepted — despawned "
                          + killed + ", kept " + kept + " per-player puck(s).");
                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] FilteredDespawnPucksPrefix error (falling through to original): " + ex.Message);
                return true;
            }
        }
    }
}
