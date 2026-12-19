using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Per-object chunk offset table.  Every networked object is treated as
    /// living inside a 32 × 32 m chunk on X/Z (Y is not chunked). Position
    /// data is rebased around the chunk origin before the game's current
    /// signed-short compressor runs, then restored after client decompression.
    ///
    /// Handoffs are deferred and synchronized by the server time included in
    /// each synchronized-object tick header. Using server time also keeps
    /// late-joining clients aligned even though their per-client sequence
    /// numbers start at zero.
    ///
    /// This class is the seam between three subsystems:
    ///   1. The current synchronized-object data constructor and GetPosition
    ///      method use the offsets below.
    ///   2. <see cref="ChunkSyncServer"/> writes slots when an object crosses
    ///      a chunk-flip hysteresis threshold.
    ///   3. <see cref="ChunkSyncClient"/> writes slots when an OWPMOD/Chunks
    ///      CMM message arrives.
    /// On a host, ChunkSyncServer writes (CMM doesn't loop back to the local
    /// sender).  On a pure client, only ChunkSyncClient writes.  On a pure
    /// dedicated server, only ChunkSyncServer writes.
    /// </summary>
    public static class ChunkRegistry
    {
        public const float ChunkSizeMeters = 32f;

        public const double ImmediateSwitchTime = -1d;
        public static bool ChunksActive;

        public static double CurrentEncodeTime;
        public static double CurrentDecodeTime;

        private static readonly Dictionary<ushort, ChunkSlot> _slots
            = new Dictionary<ushort, ChunkSlot>();

        // ──────────────────────────────────────────────────────────────────
        // Mutation — used by ChunkSyncServer / ChunkSyncClient
        // ──────────────────────────────────────────────────────────────────

        public static bool TryGet(ushort id, out ChunkSlot slot) => _slots.TryGetValue(id, out slot);
        public static void Set(ushort id, ChunkSlot slot)         => _slots[id] = slot;
        public static void Remove(ushort id)                      => _slots.Remove(id);
        public static void Clear()
        {
            _slots.Clear();
            CurrentEncodeTime = 0d;
            CurrentDecodeTime = 0d;
        }

        public static IEnumerable<KeyValuePair<ushort, ChunkSlot>> Snapshot() => _slots;
        public static int Count => _slots.Count;

        /// <summary>
        /// Apply an incoming chunk announce (or initial-state entry) to the
        /// per-id slot. A negative switch time applies immediately; otherwise
        /// the new chunk becomes active at that server timestamp.
        /// </summary>
        public static void ApplyAnnounce(ushort id, ChunkCoord chunk, double switchServerTime)
        {
            _slots.TryGetValue(id, out var slot);

            if (switchServerTime == ImmediateSwitchTime)
            {
                slot.Current = chunk;
                slot.HasPending = false;
                slot.Pending = default;
                slot.PendingServerTime = 0;
            }
            else
            {
                if (slot.HasPending)
                    slot.Current = slot.Pending;

                slot.Pending = chunk;
                slot.PendingServerTime = switchServerTime;
                slot.HasPending = true;
            }

            _slots[id] = slot;
        }

        // ──────────────────────────────────────────────────────────────────
        public static float OffsetX(ushort id, double serverTime)
        {
            return ChunksActive && _slots.TryGetValue(id, out var slot)
                ? slot.ResolveAt(serverTime).X * ChunkSizeMeters
                : 0f;
        }

        public static float OffsetZ(ushort id, double serverTime)
        {
            return ChunksActive && _slots.TryGetValue(id, out var slot)
                ? slot.ResolveAt(serverTime).Z * ChunkSizeMeters
                : 0f;
        }
    }

    /// <summary>
    /// Integer 2D chunk index.  ±127 chunks at 32 m gives a ±4 km world span,
    /// way past anything the open world platform reaches today.  Promote to
    /// short if you ever need more.
    /// </summary>
    public struct ChunkCoord
    {
        public sbyte X;
        public sbyte Z;

        public ChunkCoord(sbyte x, sbyte z) { X = x; Z = z; }

        public override string ToString() => $"({X},{Z})";

        public override bool Equals(object obj)
            => obj is ChunkCoord c && c.X == X && c.Z == Z;
        public override int GetHashCode() => (X << 8) | (byte)Z;

        public static bool operator ==(ChunkCoord a, ChunkCoord b) => a.X == b.X && a.Z == b.Z;
        public static bool operator !=(ChunkCoord a, ChunkCoord b) => !(a == b);
    }

    /// <summary>
    /// Per-object resolution state. Current is the chunk used before
    /// PendingServerTime; Pending is used at or after that time.
    /// </summary>
    public struct ChunkSlot
    {
        public ChunkCoord Current;
        public ChunkCoord Pending;
        public double    PendingServerTime;
        public bool       HasPending;

        public ChunkCoord ResolveAt(double serverTime)
        {
            if (!HasPending) return Current;
            return serverTime >= PendingServerTime ? Pending : Current;
        }
    }
}
