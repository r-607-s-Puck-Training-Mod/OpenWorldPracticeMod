using System;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Extends Puck's network position range so the open-world platform reaches arbitrary
    /// distances from the rink without losing precision.
    ///
    /// WHY THE OLD IMPLEMENTATION IS GONE
    ///
    /// This used to Harmony-prefix SynchronizedObjectManager.EncodeSynchronizedObject and
    /// DecodeSynchronizedObjectData, returning false to replace vanilla's quantiser with a
    /// chunked one (a per-object chunk offset applied either side of the 16-bit clamp).
    /// B1231 DELETED BOTH METHODS. Verified with Cecil against the 898,560-byte Puck.dll:
    /// neither name exists anywhere in the assembly. The entire chunk stack therefore had no
    /// hook point left, and because AccessTools.Method simply returns null, it installed
    /// nothing and said so only in a warning rather than failing loudly.
    ///
    /// WHAT REPLACES IT: WRAPPED POSITIONS
    ///
    /// Vanilla compresses each axis to an Int16 against a fixed window (X +/-25, Y/Z +/-50).
    /// Rather than widening that window, which costs precision in linear proportion to how
    /// far out you go, the position is WRAPPED into it:
    ///
    ///     local = world - round(world / P) * P        P = window WIDTH (X 50, Y/Z 100)
    ///
    /// local always lands inside the vanilla window, so it always quantises at the vanilla
    /// step. The receiver recovers the true value with k = round((predicted - local) / P),
    /// which is exact for as long as its predictor is within P/2. The predictor is the last
    /// position it committed, refreshed by explicit seeds over a named message. A record is
    /// flagged wrapped by bit 14 of ChangeMask, which vanilla cannot produce and which does
    /// not change the record's serialized length.
    ///
    /// Net effect: vanilla 0.76 mm precision on X at ANY distance from the origin, where the
    /// chunked scheme spent a byte per axis per object to achieve the same thing.
    ///
    /// This type stays as the facade so every existing call site keeps working, and
    /// EnsurePatched / EnableOpenWorldPrecision / RestoreVanillaPrecision / Disable /
    /// ChunksEnabled all still mean what they always meant.
    ///
    /// ON RANGE WIDENING: OpenWorld deliberately does not widen the wire window at all.
    /// CompetitiveAdjustments keeps a widening path for its resized rinks, and consequently
    /// has to keep both ends agreeing on which mode is live, which is an entire class of
    /// desync bug. Here the window is always vanilla, so that disagreement cannot arise.
    /// </summary>
    public static class NetworkBoundsPatch
    {
        /// <summary>True when wrapped positions are actually live on the wire.</summary>
        public static bool ChunksEnabled => WrapSyncEncode.Armed;

        /// <summary>
        /// Set by EnableOpenWorldPrecision / RestoreVanillaPrecision: the "we are out in the
        /// open world and need more than the vanilla box" signal. One of the conditions
        /// WrapSyncEncode.Armed requires, so leaving the open world reverts the wire to plain
        /// vanilla encoding without unpatching anything.
        /// </summary>
        public static bool PrecisionWanted { get; private set; }

        // Tracked SEPARATELY on purpose. These two halves install under different
        // conditions and, on a listen host, at different times: decode can go in the moment
        // the mod activates, but encode needs NetworkManager to already report IsServer.
        // A single flag meant the first call latched "installed" off the decode result and
        // the early return then guaranteed encode was never attempted again, so a host would
        // quietly never wrap anything. Retrying the encode half costs one bool test.
        private static bool _decodeInstalled;
        private static bool _encodeInstalled;

        /// <summary>
        /// Install the hooks. Safe to call repeatedly and safe on both roles: decode is
        /// resident on every peer and inert until a record arrives carrying the wrapped
        /// marker, which vanilla cannot produce. Encode installs only where it can act.
        /// </summary>
        public static void EnsurePatched()
        {
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                bool headless = Application.isBatchMode
                                || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
                bool isServer = (nm != null && nm.IsServer) || headless;

                bool first = !_decodeInstalled && !_encodeInstalled;

                if (!_decodeInstalled)
                    _decodeInstalled = WrapSyncDecode.Install();

                // Retried until it takes. On a dedicated server headless is true from the
                // start, but a listen host only becomes IsServer once it starts hosting,
                // which can be after the mod activates.
                if (isServer && !_encodeInstalled)
                    _encodeInstalled = WrapSyncEncode.Install();

                if (first || (isServer && _encodeInstalled))
                {
                    Debug.Log($"[OWP] NetworkBoundsPatch: wrapped positions "
                              + $"(decode={_decodeInstalled} encode={_encodeInstalled} server={isServer}). "
                              + $"Periods X={WrapSync.PeriodX} Y={WrapSync.PeriodY} Z={WrapSync.PeriodZ}, "
                              + $"protocol fingerprint {WrapSyncSeed.Fingerprint():X8}.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NetworkBoundsPatch.EnsurePatched failed: " + ex.Message);
            }
        }

        /// <summary>Go wide: positions may now leave the vanilla box. Idempotent.</summary>
        public static void EnableOpenWorldPrecision()
        {
            EnsurePatched();
            if (PrecisionWanted) return;
            PrecisionWanted = true;
            Debug.Log("[OWP] Open-world position precision ACTIVE: positions are wrapped into the "
                      + "vanilla wire window, so distance from the rink no longer costs precision.");
        }

        /// <summary>
        /// Back to plain vanilla encoding, used when leaving the open world. Anything outside
        /// the vanilla box clamps again, which is correct: it is exactly what a peer without
        /// this mod sees anyway.
        /// </summary>
        public static void RestoreVanillaPrecision()
        {
            if (!PrecisionWanted) return;
            PrecisionWanted = false;
            Debug.Log("[OWP] Open-world position precision restored to vanilla (absolute encoding).");
        }

        /// <summary>Full teardown. Idempotent.</summary>
        public static void Disable()
        {
            try
            {
                RestoreVanillaPrecision();
                WrapSyncEncode.Uninstall();
                _encodeInstalled = false;
                _decodeInstalled = false;
                Debug.Log("[OWP] NetworkBoundsPatch fully disabled.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NetworkBoundsPatch.Disable failed: " + ex.Message);
            }
        }
    }
}
