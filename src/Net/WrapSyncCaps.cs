using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Capability handshake for wrapped positions.
    ///
    /// WHY THIS IS NOT OPTIONAL. WrapSyncEncode only marks a record wrapped when
    /// WrapSync.IsPeerCapable says that specific client can decode it; everything else is
    /// re-encoded as plain absolute coordinates. Without something calling MarkPeerCapable,
    /// every record downgrades and wrapping silently never happens: it compiles, it runs, it
    /// logs nothing wrong, and it does nothing at all.
    ///
    /// CompetitiveAdjustments gets this from its ClientVersionCheck build announce.
    /// OpenWorld has no equivalent channel, so this is a small dedicated one.
    ///
    /// THE FINGERPRINT IS THE POINT. A bare "I support wrapping" bit only says a handler is
    /// installed. It does not say the two ends agree about the periods, the marker bit, or
    /// the payload layout. Two builds that differ on any of those would both announce capable
    /// and then disagree silently, by whole periods, with nothing on the wire to reveal it.
    /// Announcing the fingerprint makes the server's test "can decode AND decodes the way I
    /// encode".
    /// </summary>
    internal static class WrapSyncCaps
    {
        public const string MessageName = "OWP/WrapCaps";
        private const byte PayloadVersion = 1;

        private static bool _announced;

        /// <summary>Client to server: I can decode wrapped positions, and here is my protocol.</summary>
        public static void TickClientAnnounce(NetworkManager nm)
        {
            try
            {
                if (nm == null || !nm.IsClient || nm.IsServer || !nm.IsConnectedClient)
                {
                    if (nm == null || !nm.IsConnectedClient) _announced = false;
                    return;
                }
                if (_announced) return;

                // Announce only what is actually installed. A client whose decode hooks failed
                // to resolve, or whose self-test failed, must NOT tell the server to send it
                // records it has nothing to consume.
                if (!WrapSyncDecode.Installed) return;

                var cmm = nm.CustomMessagingManager;
                if (cmm == null) return;

                const int size = sizeof(byte) + sizeof(uint);
                using (var w = new FastBufferWriter(size, Allocator.Temp))
                {
                    w.WriteValueSafe(PayloadVersion);
                    w.WriteValueSafe(WrapSyncSeed.Fingerprint());
                    cmm.SendNamedMessage(MessageName, NetworkManager.ServerClientId, w, NetworkDelivery.Reliable);
                }

                // Set only on success, so a send that threw retries next tick rather than
                // presenting as a permanently incapable client.
                _announced = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Could not announce wrapped-position support: " + ex.Message);
            }
        }

        /// <summary>Server side of the handshake.</summary>
        public static void OnCapsMsg(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;                 // clients ignore this
                if (senderClientId == NetworkManager.ServerClientId) return;

                if (reader.Length - reader.Position < sizeof(byte) + sizeof(uint)) return;
                reader.ReadValueSafe(out byte version);
                reader.ReadValueSafe(out uint fingerprint);

                uint ours = WrapSyncSeed.Fingerprint();
                if (version != PayloadVersion || fingerprint != ours)
                {
                    WrapSync.MarkPeerIncapable(senderClientId);
                    Debug.LogWarning($"[OWP] Client {senderClientId} announced wrapped-position support "
                                     + $"with protocol {fingerprint:X8} v{version} against our {ours:X8} "
                                     + $"v{PayloadVersion}. Treating it as incapable and sending absolute "
                                     + "positions, because a mismatch here displaces objects by whole periods.");
                    return;
                }

                if (WrapSync.MarkPeerCapable(senderClientId))
                {
                    // Newly capable: anything already sent to this client was absolute, and
                    // vanilla only re-sends a component that moved past its threshold, so a
                    // stationary object would never be corrected. Force a full resend.
                    WrapSyncEncode.WipeSendBaseline(senderClientId);
                    Debug.Log($"[OWP] Client {senderClientId} announced wrapped-position support; "
                              + "send baseline queued for a complete resend.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] WrapCaps handler failed: " + ex.Message);
            }
        }

        /// <summary>Client ids are recycled, so a stale capability entry must not outlive its owner.</summary>
        public static void ForgetClient(ulong clientId)
        {
            try
            {
                WrapSync.MarkPeerIncapable(clientId);
                WrapSyncEncode.ForgetClient(clientId);
            }
            catch { }
        }
    }
}
