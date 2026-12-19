using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Spawns open-world characters straight onto the open-world platform
    /// instead of moving them there after the game has spawned them.
    ///
    /// The game spawns every character through
    /// <c>Player.Server_SpawnCharacter(position, rotation, role)</c> with the
    /// claimed <see cref="PlayerPosition"/>'s rink pose.  A server-only prefix
    /// swaps that pose for <see cref="PerPlayerConfigManager.OpenWorldSpawnPosition"/>
    /// while the server's open world is active, so the body, camera, stick
    /// positioner and stick are all created at the right place by the game's
    /// own code.  Nothing teleports the body afterwards, and no extra
    /// synchronized-object snapshot is forced.  This replaces the old flow
    /// (spawn in the rink, wait a few frames, teleport, force a snapshot).
    /// </summary>
    public static class OpenWorldSpawnPatch
    {
        private const string HARMONY_ID = "openworldpractice.openworldspawn";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                var target = AccessTools.Method(typeof(Player), "Server_SpawnCharacter",
                    new[] { typeof(Vector3), typeof(Quaternion), typeof(PlayerRole) });
                if (target == null)
                {
                    Debug.LogWarning("[OWP] OpenWorldSpawnPatch: Player.Server_SpawnCharacter not found; "
                                     + "open-world spawns will use the rink positions.");
                    return;
                }

                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);
                _harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(OpenWorldSpawnPatch), nameof(SpawnCharacterPrefix)));

                _patched = true;
                Debug.Log("[OWP] OpenWorldSpawnPatch: characters spawn directly at the open-world spawn.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OpenWorldSpawnPatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OpenWorldSpawnPatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // Harmony prefix on Player.Server_SpawnCharacter.  Rewrites the spawn
        // pose and lets the original run.
        // ReSharper disable once UnusedMember.Global
        // ReSharper disable once InconsistentNaming
        public static void SpawnCharacterPrefix(Player __instance, ref Vector3 position, ref Quaternion rotation)
        {
            try
            {
                if (!OpenWorldNetworkSync.ServerOpenWorldActive) return;
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;
                if (__instance == null || __instance.IsReplay) return;

                position = PerPlayerConfigManager.OpenWorldSpawnPosition;
                rotation = Quaternion.identity;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OpenWorldSpawnPatch prefix error: " + ex.Message);
            }
        }
    }
}
