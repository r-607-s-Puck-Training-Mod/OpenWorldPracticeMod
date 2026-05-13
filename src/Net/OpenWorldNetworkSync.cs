using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Cross-network communication for the open world.  /openworld is typed
    /// in chat by a client; chat commands fire only on the server.  We need
    /// every client to also know about it so each one can spawn the visual
    /// half of the world locally.  We use Netcode's CustomMessagingManager
    /// to send a tiny named message from server → all clients (and vice
    /// versa for handshake).
    /// </summary>
    public static class OpenWorldNetworkSync
    {
        // Server → clients: "spawn the visual half of the open world".
        private const string CMM_OPEN_WORLD_ENTER  = "OWPMOD/Enter";
        // Server → clients: "tear down the open world visuals".
        private const string CMM_OPEN_WORLD_LEAVE  = "OWPMOD/Leave";
        // Client → server: "run this /owp_* bind command for me".  Bypasses
        // ChatManager so per-frame keybind spam doesn't blow the chat-ticket
        // rate limit ("Chat disabled for 3 seconds").
        private const string CMM_OPEN_WORLD_CMD    = "OWPMOD/Cmd";
        // Server → clients: "this server has OWP installed".  Pure clients
        // gate ModPresence on receipt — vanilla servers never send this, so
        // the client stays inert.  Sent on OnClientConnectedCallback.
        private const string CMM_HELLO             = "OWPMOD/Hello";

        // Cached so we can re-register if the NetworkManager singleton swaps
        // (host migration, server restart, etc).
        private static CustomMessagingManager _cmm;
        private static bool _registered;
        private static NetworkManager _nmForCallback;
        private static bool _connectCallbackHooked;
        private static bool _disconnectCallbackHooked;

        // Tracks the local NetworkManager state across Update ticks so we can
        // notice transitions (connected → disconnected) and tear down ModPresence.
        private static bool _wasClient;
        private static bool _wasServer;

        // Server tracks whether the open world is live, so late-joining
        // clients can be brought up to speed when they connect.
        public static bool ServerOpenWorldActive;

        // Set by the receiver so the PuckAttackBehaviour can apply visuals
        // on its next Update tick (we cannot directly call into the behaviour
        // from a Netcode callback because we may not be on the main thread).
        public static bool PendingClientEnter;
        public static bool PendingClientLeave;

        // ────────────────────────────────────────────────────────────────
        // Lifecycle
        // ────────────────────────────────────────────────────────────────

        /// <summary>Re-registers handlers if NetworkManager has come up since last call.</summary>
        public static void EnsureRegistered()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null)
            {
                _cmm = null;
                _registered = false;
                // Lost the NetworkManager entirely (returned to main menu, etc).
                // Tear down ModPresence so any client-side patches revert.
                if (_wasClient || _wasServer)
                {
                    _wasClient = false;
                    _wasServer = false;
                    ModPresence.Deactivate();
                }
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            if (_cmm != cmm)
            {
                Unregister();
                _cmm = cmm;
            }

            if (!_registered)
            {
                try
                {
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_ENTER, OnEnterMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_LEAVE, OnLeaveMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_CMD,   OnCommandMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_HELLO,            OnHelloMessage);
                    _registered = true;
                    Debug.Log("[OWP] CMM handlers registered (Enter/Leave/Cmd/Hello).");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to register CMM handlers: " + ex.Message);
                }
            }

            // Server-only: hook OnClientConnectedCallback so late joiners can
            // be told to spawn the open world visuals.  (Without this, a
            // player who joins AFTER /openworld was invoked will see the
            // server colliders but no renderers.)
            if (nm.IsServer && (_nmForCallback != nm || !_connectCallbackHooked))
            {
                UnhookConnectCallback();
                try
                {
                    nm.OnClientConnectedCallback += OnClientConnected_Server;
                    _nmForCallback = nm;
                    _connectCallbackHooked = true;
                    Debug.Log("[OWP] OnClientConnectedCallback hooked (server).");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to hook OnClientConnectedCallback: " + ex.Message);
                }
            }

            // Local-client disconnect notification.  When the local NM stops
            // being a client (kicked / left server) we want to tear down
            // ModPresence — the polling fallback below also covers it but the
            // event-driven path is snappier.
            if (nm.IsClient && !_disconnectCallbackHooked)
            {
                try
                {
                    nm.OnClientDisconnectCallback += OnClientDisconnect_Local;
                    _disconnectCallbackHooked = true;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to hook OnClientDisconnectCallback: " + ex.Message);
                }
            }

            // ─ ModPresence state machine ───────────────────────────────
            // Server side: we authored the mod, so we're always "modded".
            // Activate as soon as IsServer goes true.
            if (nm.IsServer)
            {
                ModPresence.Activate();
            }
            // Transition detection: we WERE a client/server and now we're not.
            // This happens on disconnect — make the mod inert again.
            if ((_wasClient && !nm.IsClient) || (_wasServer && !nm.IsServer))
            {
                if (!nm.IsServer && !nm.IsClient)
                    ModPresence.Deactivate();
            }
            _wasClient = nm.IsClient;
            _wasServer = nm.IsServer;
        }

        public static void Shutdown()
        {
            Unregister();
            UnhookConnectCallback();
            UnhookDisconnectCallback();
            _cmm = null;
            _wasClient = false;
            _wasServer = false;
            PendingClientEnter = false;
            PendingClientLeave = false;
            ServerOpenWorldActive = false;
        }

        private static void Unregister()
        {
            if (!_registered || _cmm == null) return;
            try
            {
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_ENTER);
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_LEAVE);
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_CMD);
                _cmm.UnregisterNamedMessageHandler(CMM_HELLO);
            }
            catch { }
            _registered = false;
        }

        private static void UnhookConnectCallback()
        {
            if (!_connectCallbackHooked || _nmForCallback == null) return;
            try { _nmForCallback.OnClientConnectedCallback -= OnClientConnected_Server; } catch { }
            _connectCallbackHooked = false;
            _nmForCallback = null;
        }

        private static void UnhookDisconnectCallback()
        {
            if (!_disconnectCallbackHooked) return;
            var nm = NetworkManager.Singleton;
            if (nm != null)
            {
                try { nm.OnClientDisconnectCallback -= OnClientDisconnect_Local; } catch { }
            }
            _disconnectCallbackHooked = false;
        }

        private static void OnClientDisconnect_Local(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;
            // Only deactivate when the LOCAL client is the one disconnecting.
            // On a server, this callback also fires for remote clients leaving —
            // we don't care about those for ModPresence.
            if (!nm.IsServer && clientId == nm.LocalClientId)
            {
                ModPresence.Deactivate();
            }
        }

        private static void OnClientConnected_Server(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            // Always send Hello first — this is the signal pure clients use to
            // gate ModPresence.  Hosts skip self-send (no point) since the
            // host already activates via IsServer.
            if (!(nm.IsHost && clientId == nm.LocalClientId))
                SendHelloToClient(clientId);

            if (!ServerOpenWorldActive) return;
            // Host's own clientId doesn't need a CMM message — it already
            // spawned visuals locally when /openworld ran.
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            SendEnterToClient(clientId);
        }

        // ────────────────────────────────────────────────────────────────
        // Server → all clients broadcasts
        // ────────────────────────────────────────────────────────────────

        /// <summary>Server: broadcast "enter open world" to every connected client.</summary>
        public static void BroadcastEnter()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            // Avoid the "clientIds is empty" error from SendNamedMessageToAll
            // when only the host is connected.
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0)
            {
                Debug.Log("[OWP] BroadcastEnter: no remote clients, nothing to send.");
                return;
            }

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_ENTER, writer);
                Debug.Log("[OWP] Sent OpenWorld ENTER to " + remoteClients + " clients.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastEnter failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: announce "this server has the mod" to a single client.
        /// Sent on every client connect.  Vanilla servers never send this,
        /// so client-side ModPresence stays inactive there.
        /// </summary>
        public static void SendHelloToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                cmm.SendNamedMessage(CMM_HELLO, clientId, writer);
                Debug.Log("[OWP] Sent Hello to client " + clientId + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendHelloToClient failed: " + ex.Message);
            }
        }

        /// <summary>Server: send "enter open world" to a single client (late joiner).</summary>
        public static void SendEnterToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                cmm.SendNamedMessage(CMM_OPEN_WORLD_ENTER, clientId, writer);
                Debug.Log("[OWP] Sent OpenWorld ENTER to late-joining client " + clientId + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendEnterToClient failed: " + ex.Message);
            }
        }

        /// <summary>Server: broadcast "leave open world" to every connected client.</summary>
        public static void BroadcastLeave()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_LEAVE, writer);
                Debug.Log("[OWP] Sent OpenWorld LEAVE to " + remoteClients + " clients.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLeave failed: " + ex.Message);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Client → server: /owp_* bind commands.  Bypasses ChatManager so
        // rapid keypress spam doesn't get throttled by the chat ticket bucket.
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Client-side: ship an /owp_* command to the server for dispatch
        /// against the sender's per-player puck.  Host short-circuits: when
        /// we're the server we just run the handler directly with our local
        /// client id — CMM doesn't loop back to self.
        /// </summary>
        public static void SendCommandToServer(string command)
        {
            if (string.IsNullOrEmpty(command)) return;

            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                PuckAttackBehaviour.HandleOwpBindCommand(command, nm.LocalClientId);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                // Grow allowance up to 1 KB — these payloads are always tiny
                // ("/owp_apback" is 11 bytes) but we still leave headroom for
                // FastBufferWriter's string framing overhead.
                var writer = new FastBufferWriter(64, Allocator.Temp, 1024);
                try
                {
                    writer.WriteValueSafe(command);
                    cmm.SendNamedMessage(CMM_OPEN_WORLD_CMD, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendCommandToServer failed: " + ex.Message);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Receiver-side callbacks
        // ────────────────────────────────────────────────────────────────

        private static void OnHelloMessage(ulong senderId, FastBufferReader reader)
        {
            // Server already activates ModPresence on its own (IsServer in
            // EnsureRegistered) — ignore self-loopback on the host.
            if (NetworkRoles.IsServer) return;
            ModPresence.Activate();
            Debug.Log("[OWP] CMM: Hello received from server — mod is live.");
        }

        private static void OnEnterMessage(ulong senderId, FastBufferReader reader)
        {
            // Clients only — the server already spawned its half before broadcasting.
            if (NetworkRoles.IsServer && !NetworkRoles.IsHost) return;
            PendingClientEnter = true;
            Debug.Log("[OWP] CMM: open-world ENTER received.");
        }

        private static void OnLeaveMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer && !NetworkRoles.IsHost) return;
            PendingClientLeave = true;
            Debug.Log("[OWP] CMM: open-world LEAVE received.");
        }

        private static void OnCommandMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-only sink.  Pure clients shouldn't be receiving these,
            // but the handler is registered on every peer so guard anyway.
            if (!NetworkRoles.IsServer) return;

            string command;
            try { reader.ReadValueSafe(out command); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnCommandMessage decode failed: " + ex.Message);
                return;
            }

            if (string.IsNullOrEmpty(command)) return;
            PuckAttackBehaviour.HandleOwpBindCommand(command, senderId);
        }

        private static bool TryGetServerCmm(out CustomMessagingManager cmm, out NetworkManager nm)
        {
            cmm = null;
            nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer)
                return false;

            cmm = nm.CustomMessagingManager;
            return cmm != null;
        }
    }
}
