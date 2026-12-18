using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Re-bases synchronized-object positions around per-object chunk origins
    /// before the B1551.1 signed-short compressor runs, then restores the
    /// world-space offset after client decompression.
    /// </summary>
    public static class NetworkBoundsPatch
    {
        public static bool ChunksEnabled => ChunkRegistry.ChunksActive;

        private static Harmony _harmony;
        private static bool _patched;


        // ──────────────────────────────────────────────────────────────────
        // Public API
        // ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Install the shared encode/decode patches on both server and clients.
        /// </summary>
        public static bool EnsurePatched()
        {
            if (_patched) return true;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony("openworldpractice.networkbounds");

                var encode = AccessTools.Constructor(typeof(SynchronizedObjectData), new[]
                {
                    typeof(ulong), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(Vector3)
                });
                var decode = AccessTools.Method(typeof(SynchronizedObjectData), "GetPosition");

                if (encode == null || decode == null)
                {
                    Debug.LogWarning("[OWP] Could not find the synchronized-object position codec — chunked sync disabled.");
                    return false;
                }

                _harmony.Patch(encode,
                    prefix: new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(EncodePrefix)));
                _harmony.Patch(decode,
                    postfix: new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(DecodePostfix)));

                _patched = true;
                Debug.Log("[OWP] NetworkBoundsPatch installed on SynchronizedObjectData constructor / GetPosition.");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Failed to apply network bounds patches: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Activate chunked sync mode and begin announcing per-object offsets.
        /// </summary>
        public static void EnableOpenWorldPrecision()
        {
            if (!EnsurePatched())
            {
                ChunkSyncServer.Disable();
                ChunkSyncClient.Disable();
                ChunkRegistry.ChunksActive = false;
                Debug.LogWarning("[OWP] Open-world chunk sync remains disabled because the position codec patch could not be installed.");
                return;
            }

            ChunkRegistry.ChunksActive = true;

            ChunkSyncServer.Enable();
            ChunkSyncClient.Enable();

            Debug.Log("[OWP] Chunked network sync ACTIVE — synchronized-object positions use per-object offsets.");
        }

        /// <summary>Returns to vanilla position encoding when leaving the open world.</summary>
        public static void RestoreVanillaPrecision()
        {
            ChunkSyncServer.Disable();
            ChunkSyncClient.Disable();
            ChunkRegistry.ChunksActive = false;
            ChunkRegistry.Clear();
            Debug.Log("[OWP] Network position offsets restored to vanilla.");
        }

        /// <summary>Full teardown — unpatches Harmony and clears all state.</summary>
        public static void Disable()
        {
            ChunkSyncServer.Disable();
            ChunkSyncClient.Disable();
            ChunkRegistry.ChunksActive = false;
            ChunkRegistry.Clear();

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }

            _patched = false;
            Debug.Log("[OWP] NetworkBoundsPatch fully disabled.");
        }

        public static void EncodePrefix(ulong networkObjectId, ref Vector3 position)
        {
            if (!ChunkRegistry.ChunksActive || !NetworkRoles.IsServer)
                return;

            ushort id = (ushort)networkObjectId;
            position.x -= ChunkRegistry.OffsetX(id, ChunkRegistry.CurrentEncodeTime);
            position.z -= ChunkRegistry.OffsetZ(id, ChunkRegistry.CurrentEncodeTime);
        }

        public static void DecodePostfix(ref SynchronizedObjectData __instance, ref Vector3 __result)
        {
            if (!ChunkRegistry.ChunksActive || NetworkRoles.IsServer)
                return;

            ushort id = __instance.NetworkObjectId;
            __result.x += ChunkRegistry.OffsetX(id, ChunkRegistry.CurrentDecodeTime);
            __result.z += ChunkRegistry.OffsetZ(id, ChunkRegistry.CurrentDecodeTime);
        }
    }
}
