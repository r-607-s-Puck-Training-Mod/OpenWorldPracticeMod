using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Client-side half of the chunked-position sync system.
    ///
    /// Responsibilities:
    ///   1. Receive OWPMOD/Chunks reliable messages and apply them to the
    ///      <see cref="ChunkRegistry"/>. Single updates carry a future
    ///      server time so the offset doesn't take effect mid-handoff;
    ///      bulk snapshots (sent on late join) carry the instant-apply
    ///      sentinel and overwrite Current directly.
    ///   2. Stash the incoming tick header's server time before the receiver
    ///      decodes position data. The position decoder uses it to resolve
    ///      each slot's chunk for that packet.
    ///   3. Reject-filter incoming positions whose decoded delta from the
    ///      last-known position exceeds the chunk size.  This is the safety
    ///      net for the rare cross-channel race where an unreliable position
    ///      packet beats its reliable chunk announce to the client.  At most
    ///      <see cref="MaxConsecutiveDrops"/> consecutive updates are dropped
    ///      before we accept anyway, so legitimate teleports cannot freeze
    ///      indefinitely.
    ///
    /// CMM handler registration is owned by <see cref="OpenWorldNetworkSync"/>
    /// so all CMM handler registration lives in one place.  We just publish
    /// the handler delegate; OWNS calls it whenever a OWPMOD/Chunks packet
    /// arrives.
    /// </summary>
    public static class ChunkSyncClient
    {
        // Reject if the absolute delta on x OR z exceeds this many metres.
        // chunkSize/2 = 16 m, so this catches a 32 m chunk-mismatch while
        // letting normal motion through (skate speed per update is small).
        // Also catches the "uninitialized slot decodes wrong by
        // a full chunk" case during the spawn-vs-announce race.
        private const float RejectThresholdMeters = 16f;

        // Stop dropping after this many consecutive updates so a real
        // teleport or a delayed announce cannot freeze an object forever.
        // This bounds the cross-channel race where an unreliable position
        // packet arrives before its reliable chunk announce without assuming
        // a particular server tick rate or connection latency.
        private const int MaxConsecutiveDrops = 20;

        private const string HarmonyId = "openworldpractice.chunksync.client";

        private static Harmony _harmony;
        private static bool _enabled;

        // Per-object reject-filter state keyed by the synchronized-object id.
        private struct FilterState
        {
            public Vector3 LastDecoded;
            public int     ConsecutiveDrops;
            public bool    Initialized;
        }
        private static readonly Dictionary<ushort, FilterState> _filter
            = new Dictionary<ushort, FilterState>();

        // ──────────────────────────────────────────────────────────────────
        // Lifecycle
        // ──────────────────────────────────────────────────────────────────

        public static void Enable()
        {
            if (_enabled) return;
            _enabled = true;
            _filter.Clear();

            try
            {
                if (_harmony == null) _harmony = new Harmony(HarmonyId);

                var receiveTick = AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "ReceiveTick");
                if (receiveTick != null)
                    _harmony.Patch(receiveTick, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(ReceiveTickPrefix)));
                else
                    Debug.LogWarning("[OWP] ChunkSyncClient: ReceiveTick not found — decode time tracking disabled.");
                var receiveReliable = AccessTools.Method(typeof(SynchronizedObjectClientReceiver), "ReceiveReliable");
                if (receiveReliable != null)
                    _harmony.Patch(receiveReliable, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(ReceiveReliablePrefix)));

                // Prefix on the current synchronized-object apply methods: filter the
                // incoming position.  We modify position by ref so the
                // original method writes whatever we leave there — replacing
                // bad packets with the last good position effectively pauses
                // the object until the next valid packet.
                var buffer = AccessTools.Method(typeof(SynchronizedObject), "Client_BufferSynchronizedObjectData");
                if (buffer != null)
                    _harmony.Patch(buffer, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(OnClientBufferPrefix)));
                var reliable = AccessTools.Method(typeof(SynchronizedObject), "Client_ApplyReliableSynchronizedObjectData");
                if (reliable != null)
                    _harmony.Patch(reliable, prefix: new HarmonyMethod(typeof(ChunkSyncClient), nameof(OnClientReliablePrefix)));

                // Track despawns to drop filter state for vanished ids.
                EventManager.Subscribe<SynchronizedObjectDespawned>(OnDespawnedEvent);

                Debug.Log("[OWP] ChunkSyncClient enabled (filter threshold " + RejectThresholdMeters
                          + " m, max " + MaxConsecutiveDrops + " consecutive drops).");

                RequestBulkSnapshot();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncClient patch install failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (!_enabled) return;
            _enabled = false;
            _filter.Clear();

            EventManager.Unsubscribe<SynchronizedObjectDespawned>(OnDespawnedEvent);

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChunkSyncClient UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
        }

        private static void OnDespawnedEvent(SynchronizedObjectDespawned message)
        {
            SynchronizedObject obj = message.SynchronizedObject;
            if (obj == null) return;
            ushort id = (ushort)obj.NetworkObjectId;
            _filter.Remove(id);
            // Mirror ChunkSyncServer's despawn cleanup so a recycled
            // ushort id (NetworkObjectId is ulong but we narrow it for
            // the slot key) doesn't inherit a stale chunk offset from
            // the previous occupant.  Without this, the first packet
            // for the new object decodes against the old chunk and the
            // reject-filter "no slot" branch never engages (slot lookup
            // succeeds with stale data instead of missing).
            ChunkRegistry.Remove(id);
        }

        // ──────────────────────────────────────────────────────────────────
        // CMM message handler — registered by OpenWorldNetworkSync.
        // Wire format:
        //   byte type    (0 = single, 1 = bulk)
        //   single:  ushort id, sbyte cx, sbyte cz, double switchServerTime
        //   bulk:    ushort count, then count × { ushort id, sbyte cx, sbyte cz, double switchServerTime }
        // A negative switch time means "apply immediately", used by the late-join bulk and the spawn
        // initial-state broadcast.
        // ──────────────────────────────────────────────────────────────────

        public static void OnChunkMessage(ulong senderId, FastBufferReader reader)
        {
            // On the server the only valid message is a client's bulk request
            // (type 2).  Host doesn't receive its own CMM broadcasts —
            // server-side code (ChunkSyncServer) already updates the registry.
            if (NetworkRoles.IsServer)
            {
                try
                {
                    reader.ReadValueSafe(out byte requestType);
                    if (requestType == BulkRequestType) ChunkSyncServer.OnBulkRequest(senderId);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] ChunkSyncServer: bad OWPMOD/Chunks request from " + senderId + ": " + ex.Message);
                }
                return;
            }

            try
            {
                reader.ReadValueSafe(out byte type);
                if (type == 0)
                {
                    ReadSingle(reader);
                }
                else if (type == 1)
                {
                    reader.ReadValueSafe(out ushort count);
                    for (int i = 0; i < count; i++)
                        ReadSingle(reader);
                    Debug.Log("[OWP] ChunkSyncClient: applied bulk snapshot (" + count + " entries).");
                }
                else
                {
                    Debug.LogWarning("[OWP] ChunkSyncClient: unknown OWPMOD/Chunks type " + type + ".");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncClient.OnChunkMessage decode failed: " + ex.Message);
            }
        }

        private const byte BulkRequestType = 2;

        // Ask the server for its whole chunk table.  See
        // ChunkSyncServer.OnBulkRequest for why the join-time push alone
        // isn't enough.
        private static void RequestBulkSnapshot()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.IsServer || !nm.IsConnectedClient) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            try
            {
                var writer = new FastBufferWriter(1, Unity.Collections.Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(BulkRequestType);
                    cmm.SendNamedMessage(ChunkSyncServer.CmmName, NetworkManager.ServerClientId, writer, NetworkDelivery.Reliable);
                }
                finally { writer.Dispose(); }
                Debug.Log("[OWP] ChunkSyncClient: requested chunk table from server.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncClient: chunk table request failed: " + ex.Message);
            }
        }

        private static void ReadSingle(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ushort id);
            reader.ReadValueSafe(out sbyte  cx);
            reader.ReadValueSafe(out sbyte  cz);
            reader.ReadValueSafe(out double switchServerTime);
            var chunk = new ChunkCoord(cx, cz);
            ChunkRegistry.ApplyAnnounce(id, chunk, switchServerTime);
            SeedFilterBaseline(id, chunk);
        }

        private static void SeedFilterBaseline(ushort id, ChunkCoord announcedChunk)
        {
            if (_filter.TryGetValue(id, out var s) && s.Initialized) return;
            ChunkCoord activeChunk = announcedChunk;
            if (ChunkRegistry.TryGet(id, out var slot))
                activeChunk = slot.ResolveAt(ChunkRegistry.CurrentDecodeTime);
            s.LastDecoded = new Vector3(
                activeChunk.X * ChunkRegistry.ChunkSizeMeters,
                0f,
                activeChunk.Z * ChunkRegistry.ChunkSizeMeters);
            s.Initialized = true;
            s.ConsecutiveDrops = 0;
            _filter[id] = s;
        }

        // ──────────────────────────────────────────────────────────────────
        // Harmony patches
        // ──────────────────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static void ReceiveTickPrefix(SynchronizedObjectTickHeader tickHeader)
        {
            ChunkRegistry.CurrentDecodeTime = tickHeader.ServerTime;
        }

        public static void ReceiveReliablePrefix(SynchronizedObjectTickHeader tickHeader)
        {
            ChunkRegistry.CurrentDecodeTime = tickHeader.ServerTime;
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientBufferPrefix(
            SynchronizedObject __instance,
            ref Vector3 position)
        {
            if (!_enabled || __instance == null) return;
            // Server / host: vanilla snap path doesn't need filtering.
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) return;

            FilterAndPossiblyReplace(__instance, ref position);
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientReliablePrefix(
            SynchronizedObject __instance,
            ref Vector3 position)
        {
            if (!_enabled || __instance == null) return;
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer) return;

            FilterAndPossiblyReplace(__instance, ref position);
        }

        // Replaces `position` with a safe substitute when:
        //   1. Chunks are active but no slot has arrived yet for this id —
        //      we can't trust the decode, so pin to the current transform
        //      position (the apply methods will write transform.position to
        //      transform.position; a one-tick no-op).
        //   2. The decoded delta from the last good value exceeds chunkSize/2
        //      on either X or Z, capped at MaxConsecutiveDrops in a row.
        //      Drops are the safety net for the rare cross-channel race
        //      where an unreliable position packet beats a reliable chunk
        //      announce.  After the cap, we accept anyway so legitimate
        //      teleports (or a missing announce) eventually land.
        // Diagnostics: how often the filter overrides a decoded position.
        // Logged every StatsIntervalSec while nonzero, so a "positions look
        // wrong" report comes with evidence of whether this filter is the
        // cause (pinnedNoSlot = objects frozen for lack of a chunk slot,
        // dropped = updates rejected as >16 m jumps).
        private const float StatsIntervalSec = 15f;
        private static long _statAccepted, _statPinnedNoSlot, _statDropped;
        private static float _nextStatsAt;

        private static void MaybeLogStats()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextStatsAt) return;
            _nextStatsAt = now + StatsIntervalSec;
            if (_statPinnedNoSlot == 0 && _statDropped == 0) { _statAccepted = 0; return; }
            Debug.Log("[OWP] ChunkSyncClient filter (last " + StatsIntervalSec + " s): accepted=" + _statAccepted
                      + " pinnedNoSlot=" + _statPinnedNoSlot + " dropped=" + _statDropped
                      + " slots=" + ChunkRegistry.Count + ".");
            _statAccepted = _statPinnedNoSlot = _statDropped = 0;
        }

        private static void FilterAndPossiblyReplace(SynchronizedObject obj, ref Vector3 position)
        {
            MaybeLogStats();
            ushort id = (ushort)obj.NetworkObjectId;

            // Case 1: chunks active but no slot — refuse to update.
            if (ChunkRegistry.ChunksActive && !ChunkRegistry.TryGet(id, out _))
            {
                position = obj.transform.position;
                _statPinnedNoSlot++;
                return;
            }

            _filter.TryGetValue(id, out var s);

            if (!s.Initialized)
            {
                // First-ever decoded position for this id.  Accept it — we
                // have a slot (else case 1 caught it) and the decoded value
                // is presumed valid.  Records the baseline.
                s.LastDecoded = position;
                s.Initialized = true;
                s.ConsecutiveDrops = 0;
                _filter[id] = s;
                return;
            }

            float dx = Mathf.Abs(position.x - s.LastDecoded.x);
            float dz = Mathf.Abs(position.z - s.LastDecoded.z);

            if ((dx > RejectThresholdMeters || dz > RejectThresholdMeters)
                && s.ConsecutiveDrops < MaxConsecutiveDrops)
            {
                // Suspect packet — pin position to last good so the object
                // freezes for one tick rather than teleporting by ~chunkSize.
                position = s.LastDecoded;
                s.ConsecutiveDrops++;
                _filter[id] = s;
                _statDropped++;
                return;
            }

            _statAccepted++;
            // Accept.  Reset the drop counter and roll the baseline forward.
            s.LastDecoded = position;
            s.ConsecutiveDrops = 0;
            _filter[id] = s;
        }
    }
}
