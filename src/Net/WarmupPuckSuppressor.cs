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
    /// Since B1692 PuckManager is event-driven: the game mode triggers
    /// <c>PucksForPhaseSpawnRequested</c> / <c>PucksDespawnRequested</c> and
    /// PuckManager handles them in two private methods.  Two Harmony prefixes:
    ///
    ///   1. <c>PuckManager.OnPucksForPhaseSpawnRequested</c> → returns false.
    ///      Blocks the "spawn a puck at every PuckPosition for this phase"
    ///      logic that fires on Warmup / Play transitions.
    ///
    ///   2. <c>PuckManager.OnPucksDespawnRequested</c> → replaces the body with
    ///      a filtered version that despawns only pucks NOT owned by
    ///      <see cref="PerPlayerConfigManager"/>.  Without this, the despawn
    ///      cascade that fires before warmup-/face-off-/replay-spawns nukes every
    ///      per-player puck on the platform.  Like vanilla it only touches
    ///      non-replay pucks (<c>PuckRegistry.GetPucks()</c>).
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

                var spawnTarget = AccessTools.Method(typeof(PuckManager), "OnPucksForPhaseSpawnRequested");
                if (spawnTarget == null)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: PuckManager.OnPucksForPhaseSpawnRequested not found — base pucks will still spawn.");
                    return;
                }
                _harmony.Patch(spawnTarget,
                    prefix: new HarmonyMethod(typeof(WarmupPuckSuppressor), nameof(SkipSpawnPucksForPhasePrefix)));

                var despawnTarget = AccessTools.Method(typeof(PuckManager), "OnPucksDespawnRequested");
                if (despawnTarget == null)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: PuckManager.OnPucksDespawnRequested not found — per-player pucks may be wiped on phase changes.");
                }
                else
                {
                    _harmony.Patch(despawnTarget,
                        prefix: new HarmonyMethod(typeof(WarmupPuckSuppressor), nameof(FilteredDespawnPucksPrefix)));
                }

                _patched = true;
                Debug.Log("[OWP] WarmupPuckSuppressor patched — phase puck spawns blocked, per-player pucks protected from mass despawn.");

                // Catch-up sweep: if the patch landed AFTER the server already
                // spawned its warmup pucks (timing window is larger on
                // workshop-loaded mods than on Plugins-folder mods), the
                // un-owned pucks are sitting in the rink right now.  Remove
                // them so the practice server starts clean.
                SweepUnownedPucks();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] WarmupPuckSuppressor patch failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Despawn every non-replay puck that isn't owned by
        /// <see cref="PerPlayerConfigManager"/>.  Server-only.  Returns how many
        /// were despawned and how many owned pucks were kept.
        /// </summary>
        private static int DespawnUnownedPucks(out int kept)
        {
            kept = 0;
            // Snapshot: despawning removes the puck from PuckRegistry.
            var snapshot = new List<Puck>(PuckRegistry.GetPucks());
            int killed = 0;
            foreach (Puck puck in snapshot)
            {
                if (puck == null) continue;
                if (PerPlayerConfigManager.IsOwnedPuck(puck)) { kept++; continue; }
                try
                {
                    // Same call vanilla PuckManager.DespawnPuck makes.
                    if (puck.NetworkObject != null && puck.NetworkObject.IsSpawned)
                    {
                        puck.NetworkObject.Despawn();
                        killed++;
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] WarmupPuckSuppressor: despawning puck threw: " + ex.Message);
                }
            }
            return killed;
        }

        private static void SweepUnownedPucks()
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;

            int killed = DespawnUnownedPucks(out _);
            if (killed > 0)
                Debug.Log("[OWP] WarmupPuckSuppressor sweep on patch-apply: despawned "
                          + killed + " pre-existing unowned puck(s).");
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

        // ReSharper disable once UnusedMember.Global
        public static bool SkipSpawnPucksForPhasePrefix(PucksForPhaseSpawnRequested message)
        {
            // Logged at info level rather than warning since this fires every
            // time the game-mode advances phase — noisy if it were a warning.
            Debug.Log("[OWP] WarmupPuckSuppressor: skipping base-game puck spawn for phase " + message.Phase + ".");
            return false;
        }

        /// <summary>
        /// Replacement for <c>PuckManager.OnPucksDespawnRequested</c>: despawns
        /// every non-replay puck except the ones <see cref="PerPlayerConfigManager"/>
        /// owns.  Without this, the game's phase-boundary "wipe all pucks"
        /// would also nuke our per-player pucks; players would be left
        /// puck-less until the next character respawn.
        /// </summary>
        // ReSharper disable once UnusedMember.Global
        public static bool FilteredDespawnPucksPrefix()
        {
            try
            {
                // Vanilla's handler is a no-op off the server; so is ours.
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                    return false;

                int killed = DespawnUnownedPucks(out int kept);
                Debug.Log("[OWP] WarmupPuckSuppressor: PucksDespawnRequested intercepted — despawned "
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
