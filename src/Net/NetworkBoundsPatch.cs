using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Re-bases synchronized-object positions around per-object chunk origins
    /// before the signed-short compressor runs, then restores the world-space
    /// offset after client decompression.
    ///
    /// Encode: prefix on the <c>SynchronizedObjectData</c> constructor.
    /// Decode: <see cref="DecodePosition"/> replaces the two client call sites
    /// of <c>SynchronizedObjectData.GetPosition()</c>
    /// (<c>SynchronizedObjectClientReceiver.BufferObjects</c> and
    /// <c>ReceiveReliable</c>) through a transpiler.
    ///
    /// GetPosition itself must NOT be patched.  Harmony cannot detour an
    /// instance method on a value type that returns a struct larger than a
    /// machine word: the hidden return-buffer pointer and <c>this</c> end up
    /// transposed, so the decoded Vector3 is written over the first 12 bytes
    /// of the record (NetworkObjectId, ChangeMask, TickRateDivisor, X, Y, Z)
    /// and the real return slot is never written.  The position then reads
    /// exactly (0,0,0), and the overwritten ChangeMask loses
    /// CHANGE_MASK_HIGH_PRECISION_ROTATION, so the rotation decodes as
    /// DecompressQuaternion(0) = 180 degrees about X.  That was the "spawn
    /// upside down with your head in the floor" bug on dedicated servers since
    /// B1572.  Same diagnosis and fix as CompetitiveAdjustments 8c71307.
    /// The constructor (void return) and the two call sites (instance methods
    /// on a class, void return) are shapes Harmony detours correctly.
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
                var bufferObjects = AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "BufferObjects");
                var receiveReliable = AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "ReceiveReliable");

                if (encode == null || bufferObjects == null || receiveReliable == null)
                {
                    Debug.LogWarning("[OWP] Could not find the synchronized-object position codec — chunked sync disabled. "
                                     + "ctor=" + (encode != null) + " BufferObjects=" + (bufferObjects != null)
                                     + " ReceiveReliable=" + (receiveReliable != null));
                    return false;
                }

                _decodeCallSitesRewritten = 0;
                var callSites = new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(DecodeCallSiteTranspiler));
                _harmony.Patch(bufferObjects, transpiler: callSites);
                _harmony.Patch(receiveReliable, transpiler: callSites);
                if (_decodeCallSitesRewritten != 2)
                {
                    // Without both call sites the client would decode chunked
                    // positions with no offset: refuse rather than half-work.
                    Debug.LogWarning("[OWP] NetworkBoundsPatch rewrote " + _decodeCallSitesRewritten
                                     + " of 2 GetPosition call sites — chunked sync disabled.");
                    _harmony.UnpatchSelf();
                    return false;
                }

                _harmony.Patch(encode,
                    prefix: new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(EncodePrefix)));

                _patched = true;
                Debug.Log("[OWP] NetworkBoundsPatch installed on the SynchronizedObjectData constructor (encode) "
                          + "and the BufferObjects/ReceiveReliable GetPosition call sites (decode).");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Failed to apply network bounds patches: " + ex.Message);
                try { _harmony?.UnpatchSelf(); } catch { }
                return false;
            }
        }

        private static int _decodeCallSitesRewritten;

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

        /// <summary>
        /// Chunk-aware replacement for <c>SynchronizedObjectData.GetPosition()</c>
        /// at the client call sites.  Takes the record by ref so the call
        /// site's existing managed pointer is consumed directly: the
        /// substitution is stack-neutral.
        /// </summary>
        public static Vector3 DecodePosition(ref SynchronizedObjectData data)
        {
            Vector3 position = data.GetPosition();
            if (!ChunkRegistry.ChunksActive || NetworkRoles.IsServer)
                return position;

            ushort id = data.NetworkObjectId;
            position.x += ChunkRegistry.OffsetX(id, ChunkRegistry.CurrentDecodeTime);
            position.z += ChunkRegistry.OffsetZ(id, ChunkRegistry.CurrentDecodeTime);
            return position;
        }

        /// <summary>
        /// Redirects <c>call instance Vector3 SynchronizedObjectData::GetPosition()</c>
        /// to <see cref="DecodePosition"/> in the caller.  Each patched method
        /// has exactly one such call.
        /// </summary>
        public static IEnumerable<CodeInstruction> DecodeCallSiteTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var getPosition = AccessTools.Method(typeof(SynchronizedObjectData), "GetPosition");
            var replacement = AccessTools.Method(typeof(NetworkBoundsPatch), nameof(DecodePosition));
            int rewritten = 0;

            if (getPosition != null && replacement != null)
            {
                for (int i = 0; i < codes.Count; i++)
                {
                    if (codes[i].opcode != OpCodes.Call && codes[i].opcode != OpCodes.Callvirt) continue;
                    if (!Equals(codes[i].operand, getPosition)) continue;

                    codes[i] = new CodeInstruction(OpCodes.Call, replacement)
                        .MoveLabelsFrom(codes[i]).MoveBlocksFrom(codes[i]);
                    rewritten++;
                }
            }

            if (rewritten != 1)
                Debug.LogWarning("[OWP] NetworkBoundsPatch call-site transpiler rewrote " + rewritten
                                 + " GetPosition call(s), expected 1.");
            else
                _decodeCallSitesRewritten++;
            return codes;
        }
    }
}
