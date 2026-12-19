using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Server-side half of the chunked-position sync system.  Tracks every
    /// SynchronizedObject's world position and, when one crosses a per-axis
    /// hysteresis threshold, announces a deferred chunk switch to all
    /// clients via the OWPMOD/Chunks CMM reliable message.
    ///
    /// Lifecycle:
    ///   - <see cref="Enable"/> is called by <see cref="NetworkBoundsPatch.EnableOpenWorldPrecision"/>
    ///     once chunks are the active mode.  Harmony prefixes are installed
    ///     on <c>Server_Tick</c> (the hysteresis sweep + server-time stash)
    ///     and on <c>Server_ForceSynchronizeClientId</c>
    ///     (late-join bulk snapshot).  We also subscribe to the existing
    ///     SynchronizedObject spawn/despawn events so the tracked list stays
    ///     current.
    ///   - <see cref="Disable"/> unwinds everything.
    ///
    /// Hysteresis tuning:
    ///   - <see cref="FlipOutMeters"/> = 20 m.  Object must be more than 20 m
    ///     from its current chunk's center to trip a new pending switch.
    ///     Chunk size is 32 m so chunk-center is 16 m from any wall — there's
    ///     an 8 m deadband (12 m..20 m on either side) where neither chunk
    ///     triggers a flip.  No oscillation under realistic skate motion.
    ///   - <see cref="DeferTicks"/> = 50 server ticks. Gives the reliable
    ///     announce time to land before the first packet encoded with the new
    ///     chunk goes out. Server keeps encoding with the OLD chunk for those
    ///     ticks, so the object's distance from
    ///     the old chunk center can grow to 20 m (at trip) + 5 m (skate
    ///     speed × 500 ms) ≈ 25 m, still well inside the ±50 m wire range.
    /// </summary>
    public static class ChunkSyncServer
    {
        public const string CmmName = "OWPMOD/Chunks";

        // Hysteresis: trip a new pending switch when the object is further
        // than this from its current chunk's center on the relevant axis.
        // Greater than chunkSize/2 (16 m) so the player must overshoot the
        // nominal chunk wall by 4 m before we flip; combined with the fact
        // that the new chunk's center is 32 m away (so they land at 12 m
        // from the new center after flipping), this gives an 8 m deadband
        // and no flapping.
        private const float FlipOutMeters = 20f;

        // Defer the actual switch by this many server ticks, scaled by the
        // manager's TickInterval when calculating the switch server time.
        // Server keeps encoding with OLD chunk during the defer window;
        // the wire range (±50 m) easily contains the further drift.
        private const int DeferTicks = 50;

        // The current position codec has a narrower X range than Z. Snap
        // immediately before a deferred transition can exceed either range.
        private const float TeleportSnapX = 23f;
        private const float TeleportSnapZ = 48f;

        private const string HarmonyId = "openworldpractice.chunksync.server";

        private static Harmony _harmony;
        private static bool _enabled;
        private static readonly List<SynchronizedObject> _tracked = new List<SynchronizedObject>();

        // Reflection — read the manager's server time without inventing our
        // own counter.
        private static FieldInfo _serverTickTimeField;

        // ──────────────────────────────────────────────────────────────────
        // Lifecycle
        // ──────────────────────────────────────────────────────────────────

        public static void Enable()
        {
            if (_enabled) return;
            if (!NetworkRoles.IsServer)
            {
                Debug.Log("[OWP] ChunkSyncServer.Enable: not the server, skipping.");
                return;
            }

            _enabled = true;

            EventManager.Subscribe<SynchronizedObjectSpawned>(OnSpawnedEvent);
            EventManager.Subscribe<SynchronizedObjectDespawned>(OnDespawnedEvent);

            // Catch already-spawned synchronized objects from the current registry.
            var mgr = GameApi.Find<SynchronizedObjectManager>();
            if (mgr != null)
            {
                var registryField = AccessTools.Field(typeof(SynchronizedObjectManager), "synchronizedObjectRegistry");
                var registry = registryField?.GetValue(mgr) as SynchronizedObjectRegistry;
                if (registry != null)
                {
                    foreach (SynchronizedObject so in registry.Objects)
                        if (so != null && !_tracked.Contains(so))
                        {
                            _tracked.Add(so);
                            InitializeSlotFor(so);
                        }
                }
            }

            _serverTickTimeField = AccessTools.Field(typeof(SynchronizedObjectManager), "serverTickTime");

            try
            {
                if (_harmony == null) _harmony = new Harmony(HarmonyId);

                var serverTick = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_Tick");
                if (serverTick != null)
                    _harmony.Patch(serverTick, prefix: new HarmonyMethod(typeof(ChunkSyncServer), nameof(ServerTickPrefix)));
                else
                    Debug.LogWarning("[OWP] ChunkSyncServer: Server_Tick not found — hysteresis sweep disabled.");

                var forceSync = AccessTools.Method(typeof(SynchronizedObjectManager), "Server_ForceSynchronizeClientId");
                if (forceSync != null)
                    _harmony.Patch(forceSync, prefix: new HarmonyMethod(typeof(ChunkSyncServer), nameof(ForceSyncPrefix)));
                else
                    Debug.LogWarning("[OWP] ChunkSyncServer: Server_ForceSynchronizeClientId not found — late-join snapshot disabled.");

                Debug.Log("[OWP] ChunkSyncServer enabled (" + _tracked.Count + " already-spawned objects).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncServer patch install failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (!_enabled) return;
            _enabled = false;

            EventManager.Unsubscribe<SynchronizedObjectSpawned>(OnSpawnedEvent);
            EventManager.Unsubscribe<SynchronizedObjectDespawned>(OnDespawnedEvent);
            _tracked.Clear();
            _lastBulkRequest.Clear();

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChunkSyncServer UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
        }

        // ──────────────────────────────────────────────────────────────────
        // Spawn / despawn — keep the tracked list in sync with the game.
        // ──────────────────────────────────────────────────────────────────

        private static void OnSpawnedEvent(SynchronizedObjectSpawned message)
        {
            if (!_enabled) return;
            SynchronizedObject obj = message.SynchronizedObject;
            if (obj == null) return;
            if (_tracked.Contains(obj)) return;
            _tracked.Add(obj);
            InitializeSlotFor(obj);
        }

        private static void OnDespawnedEvent(SynchronizedObjectDespawned message)
        {
            if (!_enabled) return;
            SynchronizedObject obj = message.SynchronizedObject;
            if (obj == null) return;
            _tracked.Remove(obj);
            ChunkRegistry.Remove((ushort)obj.NetworkObjectId);
        }

        // Initialize a missing slot if the registry exposes an object before
        // its spawn event has updated our tracked list.
        internal static void InitializeSlotFor(SynchronizedObject obj)
        {
            if (!_enabled || obj == null) return;
            ushort id = (ushort)obj.NetworkObjectId;
            ChunkCoord chunk = WorldToChunk(obj.transform.position);
            // Apply locally as an instant set so our own encoder uses the right
            // chunk on the very first tick this object is sent.  Broadcast to
            // remote clients with the same instant-set marker so they likewise
            // initialize.  Host's own client side updates from the same
            // ApplyAnnounce here — CMM does NOT loop back to the sender.
            ChunkRegistry.ApplyAnnounce(id, chunk, ChunkRegistry.ImmediateSwitchTime);
            BroadcastInstant(id, chunk);
        }

        // ──────────────────────────────────────────────────────────────────
        // Per-tick hysteresis sweep — runs before Server_Tick captures its snapshot.
        // ──────────────────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static void ServerTickPrefix(SynchronizedObjectManager __instance, float deltaTime)
        {
            if (!_enabled || __instance == null) return;
            if (_serverTickTimeField == null)
                throw new MissingFieldException(typeof(SynchronizedObjectManager).FullName, "serverTickTime");

            double serverTime = (double)_serverTickTimeField.GetValue(__instance) + deltaTime;
            ChunkRegistry.CurrentEncodeTime = serverTime;
            double switchServerTime = serverTime + DeferTicks * __instance.TickInterval;

            for (int i = _tracked.Count - 1; i >= 0; i--)
            {
                var obj = _tracked[i];
                if (obj == null)
                {
                    _tracked.RemoveAt(i);
                    continue;
                }

                ushort id = (ushort)obj.NetworkObjectId;
                Vector3 worldPos = obj.transform.position;

                // Make sure a slot exists.  InitializeSlotFor handles new
                // spawns; this is a belt-and-braces for anything that snuck
                // into the tracked list without an explicit init.
                if (!ChunkRegistry.TryGet(id, out var slot))
                {
                    InitializeSlotFor(obj);
                    continue;
                }

                ChunkCoord active = slot.ResolveAt(serverTime);

                // Teleport detector — hysteresis only steps ±1 chunk per
                // announce, so a hard position write (TeleportPuck for
                // /apback / aerial passes, PlayerBody.Server_Teleport for
                // /rinkreturn / /worldreturn, etc.) that crosses multiple
                // chunks in one frame would otherwise crawl forward 1
                // chunk per DeferTicks (500 ms) while every intervening
                // encode overflows the short wire range.  The wrapped
                // shorts decode to garbage near origin, which the client
                // filter accepts (small delta from the previous garbage
                // value), and the visual snaps by ~32 m every 500 ms
                // until the slot catches up.
                //
                // When the object nears the compressed range limit on either
                // axis, snap to its nearest chunk immediately so encoding
                // remains inside the signed-short range.
                // Normal hysteresis territory (20-23 m on X) stays
                // on the deferred-switch path below; we only divert when
                // the deferred path can no longer absorb the drift.
                float teleDx = worldPos.x - active.X * ChunkRegistry.ChunkSizeMeters;
                float teleDz = worldPos.z - active.Z * ChunkRegistry.ChunkSizeMeters;
                if (Mathf.Abs(teleDx) > TeleportSnapX
                 || Mathf.Abs(teleDz) > TeleportSnapZ)
                {
                    ChunkCoord nearest = WorldToChunk(worldPos);
                    if (nearest != active)
                    {
                        ChunkRegistry.ApplyAnnounce(id, nearest, ChunkRegistry.ImmediateSwitchTime);
                        BroadcastInstant(id, nearest);
                        continue;
                    }
                }

                ChunkCoord target = HysteresisCheck(worldPos, active);

                if (target == active) continue;
                // Already pending toward this target?  Don't re-announce.
                if (slot.HasPending && slot.Pending == target
                    && serverTime < slot.PendingServerTime) continue;

                double switchTime = switchServerTime;
                // Apply locally first so OUR encoder agrees with what we
                // just told everyone else; CMM doesn't loop back on the host.
                ChunkRegistry.ApplyAnnounce(id, target, switchTime);
                BroadcastSwitch(id, target, switchTime);
            }
        }

        // ──────────────────────────────────────────────────────────────────
        // Late-join snapshot — Harmony prefix on Server_ForceSynchronizeClientId.
        //
        // Fired by SynchronizedObjectManagerController whenever a client
        // finishes its scene sync.  We pre-emptively push our full chunk
        // table to the joining client; the reliable channel guarantees it
        // lands eventually, and the client-side reject filter covers the
        // ~RTT window where unreliable position packets may decode wrong.
        // ──────────────────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static void ForceSyncPrefix(ulong clientId)
        {
            SendBulkSnapshotTo(clientId);
        }

        // Clients ask for the table themselves once their CMM handler is up
        // (ChunkSyncClient.Enable).  Workshop mods load on join, so the
        // scene-sync-complete push above can land before the client has
        // registered OWPMOD/Chunks, and NGO drops unhandled named messages
        // silently.  Without a slot the client filter pins an object to its
        // last transform, so pre-existing objects would freeze.
        private const float BulkRequestMinIntervalSec = 1f;
        private static readonly Dictionary<ulong, float> _lastBulkRequest = new Dictionary<ulong, float>();

        public static void OnBulkRequest(ulong senderId)
        {
            if (!_enabled) return;
            float now = Time.realtimeSinceStartup;
            if (_lastBulkRequest.TryGetValue(senderId, out float last) && now - last < BulkRequestMinIntervalSec)
                return;
            _lastBulkRequest[senderId] = now;
            SendBulkSnapshotTo(senderId);
        }

        public static void SendBulkSnapshotTo(ulong clientId)
        {
            if (!_enabled) return;
            if (ChunkRegistry.Count == 0) return;

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            // Don't send to ourselves on a host — local ChunkSyncServer
            // already kept the host's registry in lockstep.
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            try
            {
                // Header (1 byte type + 2 bytes count) + up to 2 entries
                // per slot, each containing a 64-bit server time.
                int est = 3 + ChunkRegistry.Count * 12 + 64;
                var writer = new FastBufferWriter(est, Allocator.Temp, est * 4);
                try
                {
                    // Resolve all pending chunks against the same server time
                    // used by the reliable synchronization snapshot.
                    double serverTime = GetCurrentServerTime();
                    ChunkRegistry.CurrentEncodeTime = serverTime;

                    // Count entries first so the wire-format count is exact.
                    // Slots whose Pending time is still in the future need
                    // TWO entries: an instant-apply for Current
                    // and a regular switch announce for Pending.  Without the
                    // second entry the late joiner only ever installs Current;
                    // when the server flips its encode offset at the pending
                    // tick the joiner's decode keeps using Current, the
                    // visual lands one chunk off, and it stays off until the
                    // next hysteresis trip on that id emits a fresh announce
                    // (which may be never if the object stops moving).
                    ushort entryCount = 0;
                    foreach (var kvp in ChunkRegistry.Snapshot())
                    {
                        var slot = kvp.Value;
                        bool futurePending = slot.HasPending
                            && serverTime < slot.PendingServerTime;
                        entryCount += (ushort)(futurePending ? 2 : 1);
                    }

                    writer.WriteValueSafe((byte)1); // bulk marker
                    writer.WriteValueSafe(entryCount);

                    foreach (var kvp in ChunkRegistry.Snapshot())
                    {
                        var slot = kvp.Value;
                        bool futurePending = slot.HasPending
                            && serverTime < slot.PendingServerTime;

                        if (futurePending)
                        {
                            // Instant Current first — the slot is brand new
                            // on the joiner, so this just seeds it.  Then a
                            // switch announce with the scheduled server time
                            // installs Pending so its decoder flips at the
                            // same server time as the encoder.
                            writer.WriteValueSafe(kvp.Key);
                            writer.WriteValueSafe(slot.Current.X);
                            writer.WriteValueSafe(slot.Current.Z);
                            writer.WriteValueSafe(ChunkRegistry.ImmediateSwitchTime);

                            writer.WriteValueSafe(kvp.Key);
                            writer.WriteValueSafe(slot.Pending.X);
                            writer.WriteValueSafe(slot.Pending.Z);
                            writer.WriteValueSafe(slot.PendingServerTime);
                        }
                        else
                        {
                            // No pending, or pending time has elapsed:
                            // ResolveAt returns the chunk the server's encoder
                            // is using right now.  Sending Current in the
                            // already-elapsed case would install the wrong
                            // offset on the joiner and produce a persistent
                            // 1-chunk visual offset until the next hysteresis
                            // trip on that id.
                            ChunkCoord resolved = slot.ResolveAt(serverTime);
                            writer.WriteValueSafe(kvp.Key);
                            writer.WriteValueSafe(resolved.X);
                            writer.WriteValueSafe(resolved.Z);
                            writer.WriteValueSafe(ChunkRegistry.ImmediateSwitchTime);
                        }
                    }
                    cmm.SendNamedMessage(CmmName, clientId, writer, NetworkDelivery.Reliable);
                }
                finally { writer.Dispose(); }
                Debug.Log("[OWP] ChunkSyncServer: sent bulk snapshot (" + ChunkRegistry.Count
                          + " slots) to client " + clientId + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncServer.ForceSync failed: " + ex.Message);
            }
        }

        // ──────────────────────────────────────────────────────────────────
        // CMM senders
        // ──────────────────────────────────────────────────────────────────

        private static void BroadcastInstant(ushort id, ChunkCoord chunk)
        {
            // type 0 = single update, negative switch time means
            // "apply immediately" on the receiver.
            BroadcastSingle(id, chunk, ChunkRegistry.ImmediateSwitchTime);
        }

        private static void BroadcastSwitch(ushort id, ChunkCoord chunk, double switchServerTime)
        {
            BroadcastSingle(id, chunk, switchServerTime);
        }

        private static void BroadcastSingle(ushort id, ChunkCoord chunk, double switchServerTime)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            // No remote clients = nothing to send.  Host's own client side
            // already updated its slot via ApplyAnnounce.
            int remote = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remote <= 0) return;

            try
            {
                // 1 (type) + 2 (id) + 1 (X) + 1 (Z) + 8 (server time) = 13 bytes.
                var writer = new FastBufferWriter(16, Allocator.Temp, 64);
                try
                {
                    writer.WriteValueSafe((byte)0); // single
                    writer.WriteValueSafe(id);
                    writer.WriteValueSafe(chunk.X);
                    writer.WriteValueSafe(chunk.Z);
                    writer.WriteValueSafe(switchServerTime);
                    cmm.SendNamedMessageToAll(CmmName, writer, NetworkDelivery.Reliable);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChunkSyncServer.BroadcastSingle failed: " + ex.Message);
            }
        }

        // ──────────────────────────────────────────────────────────────────
        // Math helpers
        // ──────────────────────────────────────────────────────────────────

        private static ChunkCoord WorldToChunk(Vector3 pos)
        {
            int cx = Mathf.RoundToInt(pos.x / ChunkRegistry.ChunkSizeMeters);
            int cz = Mathf.RoundToInt(pos.z / ChunkRegistry.ChunkSizeMeters);
            cx = Mathf.Clamp(cx, sbyte.MinValue, sbyte.MaxValue);
            cz = Mathf.Clamp(cz, sbyte.MinValue, sbyte.MaxValue);
            return new ChunkCoord((sbyte)cx, (sbyte)cz);
        }

        private static ChunkCoord HysteresisCheck(Vector3 worldPos, ChunkCoord current)
        {
            float cx = current.X * ChunkRegistry.ChunkSizeMeters;
            float cz = current.Z * ChunkRegistry.ChunkSizeMeters;
            float dx = worldPos.x - cx;
            float dz = worldPos.z - cz;

            int nx = current.X;
            int nz = current.Z;
            // Per-axis flip — diagonal crossings can move both at once,
            // emitting a single combined announce.
            if      (dx >  FlipOutMeters) nx = Mathf.Clamp(current.X + 1, sbyte.MinValue, sbyte.MaxValue);
            else if (dx < -FlipOutMeters) nx = Mathf.Clamp(current.X - 1, sbyte.MinValue, sbyte.MaxValue);
            if      (dz >  FlipOutMeters) nz = Mathf.Clamp(current.Z + 1, sbyte.MinValue, sbyte.MaxValue);
            else if (dz < -FlipOutMeters) nz = Mathf.Clamp(current.Z - 1, sbyte.MinValue, sbyte.MaxValue);
            return new ChunkCoord((sbyte)nx, (sbyte)nz);
        }

        private static double GetCurrentServerTime()
        {
            var mgr = GameApi.Find<SynchronizedObjectManager>();
            if (mgr == null || _serverTickTimeField == null) return 0d;
            return (double)_serverTickTimeField.GetValue(mgr);
        }
    }
}
