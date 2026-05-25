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
    /// <summary>
    /// Practice-prop type identifier carried in CMM prop-spawn payloads.
    /// Byte-sized so the wire format stays compact (~33 bytes per spawn).
    /// </summary>
    public enum PropType : byte
    {
        Zigzag        = 1,
        GridReference = 2,
        Preset1       = 3,
        Preset1C      = 4,
        Target        = 5,
        CGate         = 6,
        NCGate        = 7,
        // DartMarker is a CMM-only synthetic prop — no bundle prefab.
        // The client builds the visual procedurally (small owner-tinted
        // sphere) inside ApplyPropSpawnClientSide.  Used by
        // DartBoardSticker to leave a per-hit marker on the dartboard.
        DartMarker    = 8,
    }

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
        // Server → clients: "instantiate a visual copy of this prop at this
        // pos/rot/scale".  Server already instantiated its own physics-bearing
        // copy locally; this lets every remote client render the prop.  Without
        // this, /target / /p1 / /gr etc only appeared on the host machine —
        // dedicated-server admins saw nothing at all.
        private const string CMM_PROP_SPAWN        = "OWPMOD/PropSpawn";
        // Server → clients: "destroy every visual prop you have".  Mirrors
        // /clearobjects clearing the server-side list.
        private const string CMM_PROP_CLEAR        = "OWPMOD/PropClear";
        // Server → clients: "this prop you previously spawned has moved —
        // update its transform".  Used by MovingTarget.Respawn so client
        // visuals follow the authoritative server target after it teleports.
        private const string CMM_PROP_MOVE         = "OWPMOD/PropMove";
        // Server → clients: destroy a single prop by id.  Fires when a per-
        // player target expires or is replaced by the same player spawning
        // another.  PropClear (wipe-all) is too aggressive for that case.
        private const string CMM_PROP_DESPAWN      = "OWPMOD/PropDespawn";
        // Server → single client: tell THIS client to start (or end) a
        // per-player HUD activity (target session, etc.).  Hijacks the
        // vanilla scoreboard's PhaseLabel + TimeLabel via ActivityHud.
        // Payload: byte kind (0=end, 1=begin), float durationSec,
        // ushort labelByteLen, label-bytes (utf8).
        private const string CMM_ACTIVITY          = "OWPMOD/Activity";
        // Server → clients: per-object chunk offset announcements (single
        // update or bulk snapshot).  Reliable; handled by ChunkSyncClient.
        // Routed here so all CMM handler registration lives in one place.
        private const string CMM_CHUNKS            = ChunkSyncServer.CmmName;
        // Server → single client: "you are (or are not) an admin on this
        // server".  Sent on connect right after Hello.  The client uses
        // this to decide whether admin-only commands are listed in the F1 UI.
        private const string CMM_ADMIN_STATUS      = "OWPMOD/AdminStatus";
        // Server → clients: "puck with this id is owned by a player whose
        // config preset is X (rendering at scale Y)".  Receivers apply
        // the scale directly to the puck transform.  Replaces the older
        // OWPMOD/PuckScale message — the per-player size is now one
        // facet of the broader per-player ConfigPreset system.  The
        // scale is sent inline (rather than derived from the enum) so
        // Custom-preset pucks render at the user's chosen size on remote
        // clients without the remote side needing to know the full
        // custom values.
        private const string CMM_CONFIG_PRESET     = "OWPMOD/ConfigPreset";
        // Client → server: full PresetValues payload for the client's
        // Custom preset.  Sent on every slider change in the F1 panel,
        // and on session start if the local Preset == Custom (so the
        // server has the values before the player spawns).  Bypasses
        // OWPMOD/Cmd's chat-style /owp_config because the payload is too
        // big for a chat command argument (~50 floats).
        private const string CMM_CUSTOM_CONFIG     = "OWPMOD/CustomConfig";
        // Server → single client: open / close the "you've been challenged
        // to darts" popup in the top-right of the screen.  Doesn't take
        // input control away — the recipient keeps playing, can press Y
        // to accept or N to decline, or click the buttons if their cursor
        // is unlocked (e.g. while F1 is open).  Payload:
        //   byte kind (0 = close, 1 = open),
        //   ushort labelLen + utf8 challenger name (open only).
        private const string CMM_DARTS_CHALLENGE   = "OWPMOD/DartsChallengePopup";
        // Server → all clients: full snapshot of every open activity
        // lobby (host, members).  Sent on every state change; UI listens
        // and re-renders.  Compact format, but always full-snapshot
        // (deltas aren't worth the complexity for ≤4 lobbies × ≤4 members).
        private const string CMM_LOBBY_SNAP        = "OWPMOD/LobbySnap";
        // Client → server: lobby action.  Payload: byte op, byte kind,
        // ulong targetId (only used for op=Invite, otherwise 0).
        // Ops: 0=Open, 1=Join, 2=Leave, 3=Cancel, 4=Launch, 5=Invite,
        //      6=AcceptInvite, 7=DeclineInvite.
        private const string CMM_LOBBY_ACTION      = "OWPMOD/LobbyAction";
        // Server → single client: open/close the "you've been invited
        // to <activity>" popup.  Same shape as DartsChallenge popup but
        // carries the LobbyKind so the popup can route Accept/Decline
        // back to the right lobby.  Payload: byte open, byte kind,
        // ulong hostId, ushort hostNameLen + utf8.
        private const string CMM_LOBBY_INVITE      = "OWPMOD/LobbyInvite";

        // Cached so we can re-register if the NetworkManager singleton swaps
        // (host migration, server restart, etc).
        private static CustomMessagingManager _cmm;
        private static bool _registered;
        private static NetworkManager _nmForCallback;
        private static bool _connectCallbackHooked;
        private static NetworkManager _nmForDisconnectCallback;
        private static bool _disconnectCallbackHooked;

        // Tracks the local NetworkManager state across Update ticks so we can
        // notice transitions (connected → disconnected) and tear down ModPresence.
        private static bool _wasClient;
        private static bool _wasServer;

        // Per-session sentinel so we can detect modded-server → vanilla-server
        // transitions where Unity Netcode doesn't fire the disconnect callback
        // between sessions (IsClient stays true throughout the swap).  When
        // LocalClientId changes we treat it as a new session and force-reset
        // ModPresence so the new server's Hello has to re-confirm modded
        // status before F1 / keybinds work again.
        private const ulong NO_LOCAL_CLIENT_ID = ulong.MaxValue;
        private static ulong _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;

        // Server tracks whether the open world is live, so late-joining
        // clients can be brought up to speed when they connect.
        public static bool ServerOpenWorldActive;

        /// <summary>
        /// Client-side mirror of the server's admin gate for the local player.
        /// True when the server told us "you're admin" via
        /// <c>OWPMOD/AdminStatus</c>.  Defaults true on host (server side) and
        /// false on a pure client until the message arrives.  Resets to false
        /// on disconnect / ModPresence.Deactivate.
        /// </summary>
        public static bool IsLocalAdmin { get; private set; }

        /// <summary>
        /// Fires when <see cref="IsLocalAdmin"/> flips so the UI can rebuild
        /// the COMMANDS / HELP tabs to reveal or hide admin-only rows.
        /// </summary>
        public static event System.Action OnLocalAdminChanged;

        internal static void SetLocalAdmin(bool v)
        {
            if (IsLocalAdmin == v) return;
            IsLocalAdmin = v;
            try { OnLocalAdminChanged?.Invoke(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] OnLocalAdminChanged handler threw: " + ex.Message); }
        }

        // Set by the receiver so the PuckAttackBehaviour can apply visuals
        // on its next Update tick (we cannot directly call into the behaviour
        // from a Netcode callback because we may not be on the main thread).
        public static bool PendingClientEnter;
        public static bool PendingClientLeave;

        // Prop-spawn payloads received from CMM, drained on the main thread by
        // PuckAttackBehaviour.Update so we don't instantiate from a Netcode
        // callback (potentially off the main thread).  PendingPropClear is a
        // simple latch since the client side is "destroy everything".
        public struct PendingPropSpawn
        {
            public ushort   Id;
            public PropType Type;
            public Vector3  Pos;
            public Quaternion Rot;
            public float    Scale;
            // Owner of this prop (currently only meaningful for Target —
            // 0 / ServerClientId for non-owned props like gates / zigzags
            // / grid references).  Used client-side to tint per-player
            // targets: green if the local client owns it, red otherwise.
            public ulong    OwnerClientId;
        }
        public static readonly System.Collections.Generic.Queue<PendingPropSpawn> PendingPropSpawns
            = new System.Collections.Generic.Queue<PendingPropSpawn>();

        public struct PendingPropMove
        {
            public ushort     Id;
            public Vector3    Pos;
            public Quaternion Rot;
        }
        public static readonly System.Collections.Generic.Queue<PendingPropMove> PendingPropMoves
            = new System.Collections.Generic.Queue<PendingPropMove>();

        public static readonly System.Collections.Generic.Queue<ushort> PendingPropDespawns
            = new System.Collections.Generic.Queue<ushort>();

        public static bool PendingPropClear;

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
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_SPAWN,       OnPropSpawnMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_CLEAR,       OnPropClearMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_MOVE,        OnPropMoveMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_DESPAWN,     OnPropDespawnMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_ACTIVITY,         OnActivityMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CHUNKS,           ChunkSyncClient.OnChunkMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_ADMIN_STATUS,     OnAdminStatusMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CONFIG_PRESET,    OnConfigPresetMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CUSTOM_CONFIG,    OnCustomConfigMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_DARTS_CHALLENGE,  OnDartsChallengePopupMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_SNAP,       OnLobbySnapMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_ACTION,     OnLobbyActionMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_INVITE,     OnLobbyInviteMessage);
                    _registered = true;
                    Debug.Log("[OWP] CMM handlers registered (Enter/Leave/Cmd/Hello/PropSpawn/PropClear/PropMove/Chunks/AdminStatus/ConfigPreset/CustomConfig/DartsChallenge/Lobby).");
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

                    // Bootstrap: anyone already connected before we hooked
                    // the callback never received Hello.  Sweep ConnectedClients
                    // and ship the handshake bundle to each so their F1 menu
                    // works without requiring a reconnect.  Mirrors what
                    // OnClientConnected_Server would have done if it had fired
                    // for them.
                    foreach (ulong existingId in nm.ConnectedClientsIds)
                    {
                        if (nm.IsHost && existingId == nm.LocalClientId) continue;
                        try
                        {
                            SendHelloToClient(existingId);
                            SendAdminStatusToClient(existingId);
                            PerPlayerConfigManager.SendAllPresetsToClient(existingId);
                            if (ServerOpenWorldActive)
                                SendEnterToClient(existingId);
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[OWP] Bootstrap handshake to client " + existingId + " failed: " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to hook OnClientConnectedCallback: " + ex.Message);
                }
            }

            // Local-client disconnect notification.  When the local NM stops
            // being a client (kicked / left server) we want to tear down
            // ModPresence — the polling fallback below also covers it but the
            // event-driven path is snappier.  Track which NM we hooked so a
            // singleton swap (main menu → new server → another server) re-binds
            // to the fresh NM instead of leaving the callback dangling on a
            // recycled one.
            // Hook the disconnect callback on EITHER server or client.
            // The original gate (nm.IsClient only) covered the local-
            // client ModPresence teardown path; dedicated servers were
            // missed.  Adding nm.IsServer too means DartsDuel's
            // auto-cancel on duellist disconnect fires on dedicated
            // servers as well — the OnClientDisconnect_Local handler
            // routes server-side disconnects to DartsDuel and local-
            // client disconnects to ModPresence.Deactivate.
            if ((nm.IsClient || nm.IsServer)
                && (_nmForDisconnectCallback != nm || !_disconnectCallbackHooked))
            {
                UnhookDisconnectCallback();
                try
                {
                    nm.OnClientDisconnectCallback += OnClientDisconnect_Local;
                    _nmForDisconnectCallback = nm;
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

            // Session-change detection for pure clients.  When LocalClientId
            // changes (= we joined a different server) we treat it as a brand
            // new session and force-reset ModPresence; the new server's
            // OWPMOD/Hello has to re-confirm modded status before F1 /
            // keybinds work again.  Covers the modded-server → vanilla-server
            // case where Unity Netcode skips the disconnect callback during a
            // direct swap and the legacy "both IsServer + IsClient false"
            // gate above never fires.  Hosts are exempt because their
            // IsServer path keeps the mod active independently.
            if (nm.IsClient && !nm.IsServer)
            {
                if (_lastSeenLocalClientId != nm.LocalClientId)
                {
                    if (ModPresence.Active)
                    {
                        Debug.Log("[OWP] Session change detected (LocalClientId "
                                  + _lastSeenLocalClientId + " → " + nm.LocalClientId
                                  + ") — deactivating ModPresence until new Hello arrives.");
                        ModPresence.Deactivate();
                    }
                    _lastSeenLocalClientId = nm.LocalClientId;
                }
            }
            else if (!nm.IsClient)
            {
                _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;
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
            _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;
            PendingClientEnter = false;
            PendingClientLeave = false;
            PendingConfigPresets.Clear();
            ServerOpenWorldActive = false;
            SetLocalAdmin(false);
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
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_SPAWN);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_CLEAR);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_MOVE);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_DESPAWN);
                _cmm.UnregisterNamedMessageHandler(CMM_ACTIVITY);
                _cmm.UnregisterNamedMessageHandler(CMM_CHUNKS);
                _cmm.UnregisterNamedMessageHandler(CMM_ADMIN_STATUS);
                _cmm.UnregisterNamedMessageHandler(CMM_CONFIG_PRESET);
                _cmm.UnregisterNamedMessageHandler(CMM_CUSTOM_CONFIG);
                _cmm.UnregisterNamedMessageHandler(CMM_DARTS_CHALLENGE);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_SNAP);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_ACTION);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_INVITE);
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
            // Prefer the NM we actually hooked, not the current singleton —
            // those can differ after a singleton swap, and -= against the new
            // one is a silent no-op while the old one keeps the dangling ref.
            var nm = _nmForDisconnectCallback ?? NetworkManager.Singleton;
            if (nm != null)
            {
                try { nm.OnClientDisconnectCallback -= OnClientDisconnect_Local; } catch { }
            }
            _disconnectCallbackHooked = false;
            _nmForDisconnectCallback = null;
        }

        private static void OnClientDisconnect_Local(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            // Server-side: NGO fires this callback on the server for any
            // remote client that disconnects.  Notify DartsDuel so an
            // in-flight duel auto-cancels rather than stranding the
            // surviving player waiting for a vanished opponent's turn.
            if (nm.IsServer)
            {
                try { DartsDuel.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel.OnClientDisconnect threw: " + ex.Message); }
                try { TimeTrial.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] TimeTrial.OnClientDisconnect threw: " + ex.Message); }
                try { MyPuckMod.Lobby.ActivityLobby.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ActivityLobby.OnClientDisconnect threw: " + ex.Message); }
            }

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
            // host already activates via IsServer.  Admin-status is sent
            // immediately after so the client's F1 menu knows which rows to
            // show before they ever open it.
            if (!(nm.IsHost && clientId == nm.LocalClientId))
            {
                SendHelloToClient(clientId);
                SendAdminStatusToClient(clientId);

                // Retry the handshake once a second later.  Some clients
                // haven't yet registered their CMM handler when the
                // immediate Hello goes out (mod-load race with Netcode's
                // connect sequence).  Without the retry, those clients'
                // ModPresence stays inactive and their F1 menu does
                // nothing.  Re-sending 1 s later catches the slow-load
                // path; if the client really is vanilla, the resend is
                // received and dropped harmlessly.
                var pab = PuckAttackBehaviour.Instance;
                if (pab != null && pab.isActiveAndEnabled)
                    pab.StartCoroutine(ResendHandshakeLater(clientId, 1f));
            }

            // Late-join: push every active non-Vanilla preset so the new
            // client sees existing players' resized pucks immediately
            // instead of normal-sized until the owner re-spawns.
            try { PerPlayerConfigManager.SendAllPresetsToClient(clientId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] SendAllPresetsToClient failed: " + ex.Message); }

            if (!ServerOpenWorldActive) return;
            // Host's own clientId doesn't need a CMM message — it already
            // spawned visuals locally when /openworld ran.
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            SendEnterToClient(clientId);
        }

        /// <summary>
        /// Re-fires the Hello + AdminStatus + puck-scale bundle to a single
        /// client after a delay.  Backup for the case where the client's
        /// CMM handler wasn't registered yet when the immediate dispatch
        /// in <see cref="OnClientConnected_Server"/> fired.  No-op if the
        /// client disconnected during the delay.
        /// </summary>
        private static System.Collections.IEnumerator ResendHandshakeLater(ulong clientId, float delaySec)
        {
            yield return new UnityEngine.WaitForSeconds(delaySec);

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) yield break;
            // Explicit loop instead of LINQ Contains — Unity.Collections.
            // FixedStringMethods.Contains is also in scope and the compiler
            // picks the wrong overload for ulong.
            bool stillConnected = false;
            foreach (var id in nm.ConnectedClientsIds)
            {
                if (id == clientId) { stillConnected = true; break; }
            }
            if (!stillConnected) yield break;
            if (nm.IsHost && clientId == nm.LocalClientId) yield break;

            try
            {
                SendHelloToClient(clientId);
                SendAdminStatusToClient(clientId);
                PerPlayerConfigManager.SendAllPresetsToClient(clientId);
                Debug.Log("[OWP] Resent handshake to client " + clientId + " (1 s retry).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Handshake retry to client " + clientId + " failed: " + ex.Message);
            }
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
                try
                {
                    cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_ENTER, writer);
                    Debug.Log("[OWP] Sent OpenWorld ENTER to " + remoteClients + " clients.");
                }
                finally { writer.Dispose(); }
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
                try
                {
                    cmm.SendNamedMessage(CMM_HELLO, clientId, writer);
                    Debug.Log("[OWP] Sent Hello to client " + clientId + ".");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendHelloToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: tell <paramref name="clientId"/> whether they are an admin
        /// on this server.  Sent right after Hello and any time the gate
        /// result might have changed (mostly the connect path; promotions
        /// mid-session aren't surfaced through any vanilla event we can hook).
        /// Computed using the same <c>PuckAttackBehaviour.IsHostOrAdmin</c>
        /// path that gates the actual command handlers.
        /// </summary>
        public static void SendAdminStatusToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            bool isAdmin;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(clientId); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendAdminStatusToClient: IsHostOrAdminPublic threw: " + ex.Message);
                return;
            }

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(isAdmin ? (byte)1 : (byte)0);
                    cmm.SendNamedMessage(CMM_ADMIN_STATUS, clientId, writer);
                    Debug.Log("[OWP] AdminStatus → client " + clientId + ": " + (isAdmin ? "admin" : "not admin") + ".");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendAdminStatusToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → all clients: "puck <paramref name="puckId"/> is owned by
        /// a player whose config preset is <paramref name="preset"/> and
        /// whose puck should render at scale <paramref name="puckScale"/>".
        /// Server-side helpers resolve the scale (custom-aware) and pass
        /// it in.  Clients write it directly to the puck transform on
        /// receipt — no per-preset lookup needed, so Custom pucks render
        /// at the owner's chosen size even though remotes don't know the
        /// owner's other custom values.
        /// </summary>
        public static void BroadcastConfigPreset(ushort puckId, ConfigPreset preset)
        {
            ulong ownerId = OwnerOfPuck(puckId);
            if (ownerId == NOT_FOUND_OWNER)
            {
                // Unowned puck (vanilla face-off puck, stale id, etc.).  Skip
                // the broadcast — we'd otherwise resolve scale against the
                // host's custom values, which would mis-scale unrelated pucks.
                Debug.LogWarning("[OWP] BroadcastConfigPreset: owner not found for puckId=" + puckId + " — skipping.");
                return;
            }
            BroadcastConfigPreset(puckId, preset,
                PerPlayerConfigManager.ResolvedPuckScale(ownerId, preset));
        }

        // Sentinel for OwnerOfPuck "not found".  Distinct from
        // NetworkManager.ServerClientId so callers can tell apart
        // "the host owns this" from "no owner could be identified".
        private const ulong NOT_FOUND_OWNER = ulong.MaxValue;

        private static void BroadcastConfigPreset(ushort puckId, ConfigPreset preset, float puckScale)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                // 2 (id) + 1 (preset byte) + 4 (puck scale) = 7 bytes.
                var writer = new FastBufferWriter(16, Allocator.Temp, 32);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe((byte)preset);
                    writer.WriteValueSafe(puckScale);
                    cmm.SendNamedMessageToAll(CMM_CONFIG_PRESET, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastConfigPreset failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → single client: targeted version of <see cref="BroadcastConfigPreset"/>.
        /// Used by the late-join bulk push so new joiners see existing
        /// resized pucks at the correct size before the owners re-spawn.
        /// </summary>
        public static void SendConfigPresetToClient(ulong clientId, ushort puckId, ConfigPreset preset)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            ulong ownerId = OwnerOfPuck(puckId);
            if (ownerId == NOT_FOUND_OWNER)
            {
                Debug.LogWarning("[OWP] SendConfigPresetToClient: owner not found for puckId=" + puckId + " — skipping.");
                return;
            }
            float puckScale = PerPlayerConfigManager.ResolvedPuckScale(ownerId, preset);
            try
            {
                var writer = new FastBufferWriter(16, Allocator.Temp, 32);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe((byte)preset);
                    writer.WriteValueSafe(puckScale);
                    cmm.SendNamedMessage(CMM_CONFIG_PRESET, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendConfigPresetToClient failed: " + ex.Message);
            }
        }

        // Reverse-lookup helper.  Server-only.  Used to resolve the owner
        // when we only have a puck NetworkObjectId in hand (broadcast paths).
        // Returns <see cref="NOT_FOUND_OWNER"/> when no tracked owner exists
        // (vanilla face-off puck, stale id, etc.) — callers should skip the
        // broadcast in that case rather than substituting ServerClientId,
        // which would incorrectly resolve scale against the host's own
        // custom values.
        private static ulong OwnerOfPuck(ushort puckId)
        {
            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null) return NOT_FOUND_OWNER;
            foreach (var puck in pm.GetPucks())
            {
                if (puck == null) continue;
                if ((ushort)puck.NetworkObjectId != puckId) continue;
                var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
                return owner != null ? owner.OwnerClientId : NOT_FOUND_OWNER;
            }
            return NOT_FOUND_OWNER;
        }

        /// <summary>Server: send "enter open world" to a single client (late joiner).</summary>
        public static void SendEnterToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    cmm.SendNamedMessage(CMM_OPEN_WORLD_ENTER, clientId, writer);
                    Debug.Log("[OWP] Sent OpenWorld ENTER to late-joining client " + clientId + ".");
                }
                finally { writer.Dispose(); }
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
                try
                {
                    cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_LEAVE, writer);
                    Debug.Log("[OWP] Sent OpenWorld LEAVE to " + remoteClients + " clients.");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLeave failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: tell every remote client to instantiate a visual copy of
        /// <paramref name="propType"/> at the given pose/scale.  Server's own
        /// physics-bearing instance already exists locally (instantiated
        /// straight from the spawn command handler) — this is purely for
        /// remote rendering.  Without this, /target / /p1 etc only appeared
        /// on the host's machine.
        /// </summary>
        public static void BroadcastPropSpawn(ushort propId, PropType propType, Vector3 pos, Quaternion rot, float scale,
                                               ulong ownerClientId = 0)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                // 2 (id) + 1 (type) + 12 (pos) + 16 (rot) + 4 (scale) + 8 (owner) = 43 bytes, round to 64.
                var writer = new FastBufferWriter(64, Allocator.Temp, 256);
                try
                {
                    byte type = (byte)propType;
                    writer.WriteValueSafe(propId);
                    writer.WriteValueSafe(type);
                    writer.WriteValueSafe(pos);
                    writer.WriteValueSafe(rot);
                    writer.WriteValueSafe(scale);
                    writer.WriteValueSafe(ownerClientId);
                    cmm.SendNamedMessageToAll(CMM_PROP_SPAWN, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropSpawn failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: notify clients that the prop with id <paramref name="propId"/>
        /// has teleported to a new pose.  Fired by MovingTarget.Respawn so the
        /// client visual follows the authoritative server target after a hit.
        /// </summary>
        public static void BroadcastPropMove(ushort propId, Vector3 pos, Quaternion rot)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(64, Allocator.Temp, 256);
                try
                {
                    writer.WriteValueSafe(propId);
                    writer.WriteValueSafe(pos);
                    writer.WriteValueSafe(rot);
                    cmm.SendNamedMessageToAll(CMM_PROP_MOVE, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropMove failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: destroy a single prop by id on every client.  Per-prop
        /// scope so target replacement / expiry doesn't wipe everything.
        /// </summary>
        public static void BroadcastPropDespawn(ushort propId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(4, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(propId);
                    cmm.SendNamedMessageToAll(CMM_PROP_DESPAWN, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropDespawn failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → single client: start (or end) an activity on the
        /// client's HUD overlay (ActivityHud).  Host invokes the local
        /// ActivityHud directly instead of going through CMM (CMM doesn't
        /// loop back to self).  kind=1 → begin; kind=0 → end (label +
        /// duration ignored on end).
        /// </summary>
        public static void SendActivityToClient(ulong clientId, bool begin, string label, float durationSeconds)
        {
            // Host short-circuit: when sending to ourselves, just drive
            // the local ActivityHud — CMM SendNamedMessage to self is a
            // no-op in NGO.
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyActivityLocally(begin, label, durationSeconds);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] labelBytes = string.IsNullOrEmpty(label)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(label);

                // 1 (kind) + 4 (duration) + 2 (label len) + N (label) bytes.
                int size = 1 + 4 + 2 + labelBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 256);
                try
                {
                    byte kind = (byte)(begin ? 1 : 0);
                    writer.WriteValueSafe(kind);
                    writer.WriteValueSafe(durationSeconds);
                    ushort labelLen = (ushort)labelBytes.Length;
                    writer.WriteValueSafe(labelLen);
                    for (int i = 0; i < labelBytes.Length; i++)
                        writer.WriteValueSafe(labelBytes[i]);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendActivityToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Score-display variant of <see cref="SendActivityToClient"/>.
        /// Two strings (phase text + time text) written verbatim into
        /// the HUD labels — no 3-2-1-GO countdown, no auto-decrementing
        /// MM:SS clock.  Used by DartsDuel.BroadcastStateHud so per-dart
        /// score updates don't keep restarting the target-session
        /// countdown.
        /// </summary>
        public static void SendScoreActivityToClient(ulong clientId, string phaseText, string timeText)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyScoreActivityLocally(phaseText, timeText);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] phaseBytes = string.IsNullOrEmpty(phaseText)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(phaseText);
                byte[] timeBytes  = string.IsNullOrEmpty(timeText)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(timeText);

                // 1 (kind=2) + 2 (phaseLen) + N + 2 (timeLen) + M bytes.
                int size = 1 + 2 + phaseBytes.Length + 2 + timeBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 512);
                try
                {
                    writer.WriteValueSafe((byte)2);  // score-display kind
                    writer.WriteValueSafe((ushort)phaseBytes.Length);
                    for (int i = 0; i < phaseBytes.Length; i++)
                        writer.WriteValueSafe(phaseBytes[i]);
                    writer.WriteValueSafe((ushort)timeBytes.Length);
                    for (int i = 0; i < timeBytes.Length; i++)
                        writer.WriteValueSafe(timeBytes[i]);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendScoreActivityToClient failed: " + ex.Message);
            }
        }

        // Drained on the client side from PuckAttackBehaviour.Update so
        // ActivityHud writes happen on the main thread (CMM callbacks
        // arrive on a network thread).  Kind distinguishes the three
        // wire formats: end, begin (countdown), score-display.
        public enum ActivityKind : byte { End = 0, Begin = 1, ScoreDisplay = 2 }
        public struct PendingActivity
        {
            public ActivityKind Kind;
            public string Label;
            public float  DurationSeconds;
            public string TimeLine;          // score-display only
        }
        public static readonly System.Collections.Generic.Queue<PendingActivity> PendingActivities
            = new System.Collections.Generic.Queue<PendingActivity>();

        private static void OnActivityMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host path uses ApplyActivityLocally
            try
            {
                reader.ReadValueSafe(out byte kindByte);
                if (kindByte == 2)
                {
                    // Score-display: phase string + time string, no duration.
                    string phase = ReadStringFrom(reader);
                    string time  = ReadStringFrom(reader);
                    PendingActivities.Enqueue(new PendingActivity
                    {
                        Kind      = ActivityKind.ScoreDisplay,
                        Label     = phase,
                        TimeLine  = time,
                    });
                    return;
                }

                // Legacy begin/end wire format: byte kind, float duration,
                // ushort labelLen + bytes.
                reader.ReadValueSafe(out float duration);
                reader.ReadValueSafe(out ushort labelLen);
                string label = "";
                if (labelLen > 0)
                {
                    var bytes = new byte[labelLen];
                    for (int i = 0; i < labelLen; i++)
                        reader.ReadValueSafe(out bytes[i]);
                    label = System.Text.Encoding.UTF8.GetString(bytes);
                }
                PendingActivities.Enqueue(new PendingActivity
                {
                    Kind            = kindByte == 1 ? ActivityKind.Begin : ActivityKind.End,
                    Label           = label,
                    DurationSeconds = duration,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnActivityMessage decode failed: " + ex.Message);
            }
        }

        // Helper: read a ushort length-prefixed UTF8 string from a
        // FastBufferReader.  Returns "" for zero-length payloads.
        private static string ReadStringFrom(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ushort len);
            if (len == 0) return "";
            var bytes = new byte[len];
            for (int i = 0; i < len; i++)
                reader.ReadValueSafe(out bytes[i]);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        // Local-apply helper used by both the host short-circuit (above)
        // and the client drain path (PuckAttackBehaviour.Update).
        internal static void ApplyActivityLocally(bool begin, string label, float durationSeconds)
        {
            UI.ActivityHud.EnsureCreated();
            if (begin) UI.ActivityHud.Instance?.BeginActivity(label, durationSeconds);
            else        UI.ActivityHud.Instance?.EndActivity();
        }

        internal static void ApplyScoreActivityLocally(string phaseText, string timeText)
        {
            UI.ActivityHud.EnsureCreated();
            UI.ActivityHud.Instance?.BeginScoreActivity(phaseText, timeText);
        }

        /// <summary>Server: tell every client to destroy their visual props.</summary>
        public static void BroadcastPropClear()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try { cmm.SendNamedMessageToAll(CMM_PROP_CLEAR, writer); }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropClear failed: " + ex.Message);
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

        /// <summary>
        /// Read the local <see cref="UI.OWPKeybindConfig.Preset"/> from disk
        /// and ship it to the server as <c>/owp_config &lt;preset&gt;</c>
        /// over the same CMM channel <see cref="SendCommandToServer"/> uses.
        /// No-op for Vanilla so we don't add wire chatter for the common
        /// case.  Called from <see cref="ModPresence.Activate"/> so both
        /// pure clients (via Hello) and hosts (via IsServer) push the
        /// preference once at session start — pure-client send routes
        /// through CMM, host send short-circuits to a local
        /// HandleOwpBindCommand call inside SendCommandToServer.
        /// </summary>
        internal static void SendOwnConfigPresetIfNotVanilla()
        {
            UI.OWPKeybindManager.LoadConfig();
            var cfg = UI.OWPKeybindManager.Config;
            if (cfg == null) return;
            if (cfg.Preset == ConfigPreset.Vanilla) return;

            // `silent` suppresses the server's chat echo — joining a server
            // shouldn't pop a "Config preset set to X" message every session.
            string cmd = "/owp_config " + cfg.Preset.ToString().ToLowerInvariant() + " silent";
            SendCommandToServer(cmd);
            Debug.Log("[OWP] Sent local ConfigPreset preference (" + cmd + ") on join.");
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

        private static void OnPropSpawnMessage(ulong senderId, FastBufferReader reader)
        {
            // The server already instantiated its own physics-bearing copy
            // straight from the spawn command handler.  On a host that same
            // instantiate also covers the host's local rendering, so don't
            // double-spawn.  Dedicated server has no UI to render to.
            if (NetworkRoles.IsServer) return;

            try
            {
                ushort id; byte typeByte; Vector3 pos; Quaternion rot; float scale; ulong ownerClientId;
                reader.ReadValueSafe(out id);
                reader.ReadValueSafe(out typeByte);
                reader.ReadValueSafe(out pos);
                reader.ReadValueSafe(out rot);
                reader.ReadValueSafe(out scale);
                reader.ReadValueSafe(out ownerClientId);

                PendingPropSpawns.Enqueue(new PendingPropSpawn
                {
                    Id            = id,
                    Type          = (PropType)typeByte,
                    Pos           = pos,
                    Rot           = rot,
                    Scale         = scale,
                    OwnerClientId = ownerClientId,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropSpawnMessage decode failed: " + ex.Message);
            }
        }

        private static void OnPropMoveMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                ushort id; Vector3 pos; Quaternion rot;
                reader.ReadValueSafe(out id);
                reader.ReadValueSafe(out pos);
                reader.ReadValueSafe(out rot);
                PendingPropMoves.Enqueue(new PendingPropMove { Id = id, Pos = pos, Rot = rot });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropMoveMessage decode failed: " + ex.Message);
            }
        }

        private static void OnPropClearMessage(ulong senderId, FastBufferReader reader)
        {
            // Same client-only logic as PropSpawn — host already handled its
            // own destroy when /clearobjects ran server-side.
            if (NetworkRoles.IsServer) return;
            PendingPropClear = true;
        }

        private static void OnPropDespawnMessage(ulong senderId, FastBufferReader reader)
        {
            // Host already destroyed its own copy when the server-side
            // despawn ran; skip the loopback so we don't double-Destroy.
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out ushort id);
                PendingPropDespawns.Enqueue(id);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropDespawnMessage decode failed: " + ex.Message);
            }
        }

        private static void OnAdminStatusMessage(ulong senderId, FastBufferReader reader)
        {
            // Host already knows it's admin (clientId == ServerClientId path
            // in IsHostOrAdmin).  Skip the self-loopback so a host doesn't
            // briefly flicker.
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out byte flag);
                SetLocalAdmin(flag != 0);
                Debug.Log("[OWP] AdminStatus received: " + (flag != 0 ? "admin" : "not admin") + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnAdminStatusMessage decode failed: " + ex.Message);
            }
        }

        private static void OnConfigPresetMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-spawned pucks already have the correct local scale set
            // server-side; no need to react to our own broadcast.
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out ushort puckId);
                reader.ReadValueSafe(out byte presetByte);
                reader.ReadValueSafe(out float puckScale);
                // Drain on the main thread — Update calls PerPlayerConfigManager.ApplyClientConfigPreset.
                PendingConfigPresets.Enqueue(new PendingConfigPreset
                {
                    PuckId    = puckId,
                    Preset    = (ConfigPreset)presetByte,
                    PuckScale = puckScale,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnConfigPresetMessage decode failed: " + ex.Message);
            }
        }

        public struct PendingConfigPreset
        {
            public ushort       PuckId;
            public ConfigPreset Preset;
            public float        PuckScale;
        }
        public static readonly System.Collections.Generic.Queue<PendingConfigPreset> PendingConfigPresets
            = new System.Collections.Generic.Queue<PendingConfigPreset>();

        // ── Custom config payload (client → server) ────────────────────────

        /// <summary>
        /// Client → server: ship the local user's Custom preset values to
        /// the server.  Called from the F1 panel on every slider change
        /// (and from <see cref="SendOwnCustomConfigIfActive"/> on session
        /// start when the local preset is Custom).  Host short-circuits
        /// to a direct SetCustomValues call.  Payload is ~210 bytes per
        /// send — fine, but UI throttles via the chip-stepper model so
        /// the rate stays under one packet per click.
        /// </summary>
        public static void SendCustomConfigToServer(PresetValues values)
        {
            if (values == null) return;
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                // Host path: skip the wire entirely.
                PerPlayerConfigManager.SetCustomValues(nm.LocalClientId, values);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                var writer = new FastBufferWriter(256, Allocator.Temp, 1024);
                try
                {
                    PresetValuesSerializer.Write(writer, values);
                    cmm.SendNamedMessage(CMM_CUSTOM_CONFIG, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendCustomConfigToServer failed: " + ex.Message);
            }
        }

        private static void OnCustomConfigMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-only sink.  Pure clients never receive this — but the
            // CMM register call lives in EnsureRegistered which runs on
            // every peer, so guard anyway.
            if (!NetworkRoles.IsServer) return;

            try
            {
                var values = PresetValuesSerializer.Read(reader);
                if (values != null)
                {
                    // Trust boundary: clamp every field to the same range
                    // the F1 UI enforces and strip NaN / Infinity / zero-
                    // mass values.  Without this a malicious client could
                    // crash physics by sending PuckMass=0 or NaN turn-accel.
                    PresetValuesSerializer.Sanitize(values);
                    PerPlayerConfigManager.SetCustomValues(senderId, values);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnCustomConfigMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Read OWPKeybindConfig from disk; if the local Preset is Custom,
        /// push the values to the server so they're available before the
        /// body spawns.  Called from ModPresence.Activate alongside the
        /// /owp_config push.
        /// </summary>
        internal static void SendOwnCustomConfigIfActive()
        {
            UI.OWPKeybindManager.LoadConfig();
            var cfg = UI.OWPKeybindManager.Config;
            if (cfg == null || cfg.Preset != ConfigPreset.Custom) return;
            var values = UI.OWPKeybindManager.GetOrCreateCustomValues();
            SendCustomConfigToServer(values);
            Debug.Log("[OWP] Sent local Custom preset values on join.");
        }

        // ────────────────────────────────────────────────────────────────
        // Darts challenge popup — server → single client.
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Server → <paramref name="clientId"/>: open or close the
        /// top-right "challenged to darts" popup on that client.
        /// Doesn't take input control away — recipient keeps playing,
        /// can press Y to accept / N to decline, or click the popup
        /// buttons if their cursor is unlocked.  Host short-circuits
        /// to the local OWPUI directly (CMM doesn't loop back to self).
        /// </summary>
        public static void SendDartsChallengePopupToClient(ulong clientId, bool open, string challengerName)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyDartsChallengePopupLocally(open, challengerName);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] labelBytes = string.IsNullOrEmpty(challengerName)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(challengerName);

                int size = 1 + 2 + labelBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 256);
                try
                {
                    writer.WriteValueSafe(open ? (byte)1 : (byte)0);
                    ushort len = (ushort)labelBytes.Length;
                    writer.WriteValueSafe(len);
                    for (int i = 0; i < labelBytes.Length; i++)
                        writer.WriteValueSafe(labelBytes[i]);
                    cmm.SendNamedMessage(CMM_DARTS_CHALLENGE, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendDartsChallengePopupToClient failed: " + ex.Message);
            }
        }

        // Pending popup state drained on the main thread by
        // PuckAttackBehaviour.Update.  Two structs would be overkill;
        // the open-flag + name pair captures both open and close cases.
        public struct PendingDartsChallengePopup
        {
            public bool   Open;
            public string ChallengerName;
        }
        public static readonly System.Collections.Generic.Queue<PendingDartsChallengePopup> PendingDartsPopups
            = new System.Collections.Generic.Queue<PendingDartsChallengePopup>();

        private static void OnDartsChallengePopupMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host short-circuits via ApplyDartsChallengePopupLocally
            try
            {
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out ushort labelLen);
                string name = "";
                if (labelLen > 0)
                {
                    var bytes = new byte[labelLen];
                    for (int i = 0; i < labelLen; i++)
                        reader.ReadValueSafe(out bytes[i]);
                    name = System.Text.Encoding.UTF8.GetString(bytes);
                }
                PendingDartsPopups.Enqueue(new PendingDartsChallengePopup
                {
                    Open           = kind == 1,
                    ChallengerName = name,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnDartsChallengePopupMessage decode failed: " + ex.Message);
            }
        }

        // Local-apply for the host case (no CMM loop-back).  Also used
        // by the client-side drain in PuckAttackBehaviour.Update.
        internal static void ApplyDartsChallengePopupLocally(bool open, string challengerName)
        {
            var ui = UI.OWPUI.Instance;
            if (ui == null) return;
            if (open) ui.ShowChallengePopup(challengerName);
            else      ui.HideChallengePopup();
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

        // ─────────────────────────────────────────────────────────────
        // Lobby messages (server ↔ clients)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Lobby snapshot mirror, populated client-side from
        /// <see cref="OnLobbySnapMessage"/>.  UI reads this to render
        /// the side panel.  Server keeps the authoritative state in
        /// <see cref="MyPuckMod.Lobby.ActivityLobby"/>; this is just a
        /// readonly mirror — clients never mutate it directly.
        /// </summary>
        public struct LobbyMember
        {
            public ulong  ClientId;
            public string Name;
        }
        public struct LobbySnapshot
        {
            public byte         Kind;       // LobbyKind enum value
            public ulong        HostId;
            public string       HostName;
            public LobbyMember[] Members;
        }
        public static LobbySnapshot[] LobbySnapshots = System.Array.Empty<LobbySnapshot>();
        public static event System.Action OnLobbySnapshotChanged;

        // Pending invite popup queued for the next main-thread tick (CMM
        // callbacks may not be on the main thread).  Drained in
        // PuckAttackBehaviour.Update.
        public struct PendingLobbyInvite
        {
            public bool   Open;
            public byte   Kind;
            public ulong  HostId;
            public string HostName;
        }
        public static readonly System.Collections.Generic.Queue<PendingLobbyInvite> PendingLobbyInvites
            = new System.Collections.Generic.Queue<PendingLobbyInvite>();

        // CMM handlers may run off the main thread; UI Toolkit mutations
        // aren't safe there.  OnLobbySnapMessage enqueues the raw bytes
        // and PuckAttackBehaviour.Update drains them on the main thread.
        public static readonly System.Collections.Generic.Queue<byte[]> PendingLobbySnapshots
            = new System.Collections.Generic.Queue<byte[]>();

        /// <summary>
        /// Server: build the current snapshot from
        /// <see cref="MyPuckMod.Lobby.ActivityLobby"/> and broadcast to
        /// every connected client.  Also applies locally on a host
        /// (CMM does not loop back to the sender).
        /// </summary>
        public static void BroadcastLobbySnapshot()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            byte[] payload = EncodeLobbySnapshot();
            if (payload == null) return;

            // Apply locally FIRST so the server-side / host UI cache
            // updates regardless of what's in ConnectedClientsList.
            // CMM doesn't loop back to self; if we relied on the loop
            // below to hit the host's own clientId, a transient
            // singleton swap or empty client list would drop the
            // host's own snapshot silently.  That was the "I queued
            // but the side panel still says No lobbies open" bug.
            try { DecodeAndApplyLobbySnapshot(payload); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Lobby local apply failed: " + ex.Message); }

            // Then send to every remote client.
            try
            {
                foreach (var client in nm.ConnectedClientsList)
                {
                    if (client == null) continue;
                    ulong cid = client.ClientId;
                    if (nm.IsHost && cid == nm.LocalClientId) continue; // already applied
                    var writer = new FastBufferWriter(payload.Length, Allocator.Temp, payload.Length);
                    try
                    {
                        for (int i = 0; i < payload.Length; i++) writer.WriteValueSafe(payload[i]);
                        cmm.SendNamedMessage(CMM_LOBBY_SNAP, cid, writer);
                    }
                    finally { writer.Dispose(); }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLobbySnapshot failed: " + ex.Message);
            }
        }

        private static byte[] EncodeLobbySnapshot()
        {
            var open = new System.Collections.Generic.List<MyPuckMod.Lobby.ActivityLobby.State>();
            foreach (var s in MyPuckMod.Lobby.ActivityLobby.AllOpen()) open.Add(s);

            using (var ms = new System.IO.MemoryStream())
            {
                ms.WriteByte((byte)open.Count);
                foreach (var s in open)
                {
                    ms.WriteByte((byte)s.Kind);
                    WriteUlong(ms, s.HostId);
                    WriteShortString(ms, s.HostName);
                    ms.WriteByte((byte)s.Members.Count);
                    for (int i = 0; i < s.Members.Count; i++)
                    {
                        WriteUlong(ms, s.Members[i]);
                        string nm = i < s.MemberNames.Count ? s.MemberNames[i] : "";
                        WriteShortString(ms, nm);
                    }
                }
                return ms.ToArray();
            }
        }

        private static void WriteUlong(System.IO.MemoryStream ms, ulong v)
        {
            for (int i = 0; i < 8; i++) ms.WriteByte((byte)((v >> (i * 8)) & 0xFF));
        }

        private static ulong ReadUlong(System.IO.MemoryStream ms)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v |= (ulong)ms.ReadByte() << (i * 8);
            return v;
        }

        private static void WriteShortString(System.IO.MemoryStream ms, string s)
        {
            byte[] bytes = string.IsNullOrEmpty(s) ? Array.Empty<byte>()
                                                    : System.Text.Encoding.UTF8.GetBytes(s);
            ushort len = (ushort)Math.Min(bytes.Length, ushort.MaxValue);
            ms.WriteByte((byte)(len & 0xFF));
            ms.WriteByte((byte)((len >> 8) & 0xFF));
            ms.Write(bytes, 0, len);
        }

        private static string ReadShortString(System.IO.MemoryStream ms)
        {
            int lo = ms.ReadByte(); int hi = ms.ReadByte();
            int len = lo | (hi << 8);
            if (len <= 0) return "";
            byte[] buf = new byte[len];
            int read = ms.Read(buf, 0, len);
            return System.Text.Encoding.UTF8.GetString(buf, 0, read);
        }

        private static void OnLobbySnapMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host applies locally
            try
            {
                int sz = reader.Length;
                byte[] buf = new byte[sz];
                for (int i = 0; i < sz; i++) reader.ReadValueSafe(out buf[i]);
                // Defer to main thread — UI Toolkit mutations from the
                // network thread silently corrupt the visual tree.
                PendingLobbySnapshots.Enqueue(buf);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbySnapMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Public wrapper for <see cref="DecodeAndApplyLobbySnapshot"/>
        /// drained from the main-thread queue in
        /// <c>PuckAttackBehaviour.Update</c>.
        /// </summary>
        public static void ApplyLobbySnapshotMainThread(byte[] payload)
            => DecodeAndApplyLobbySnapshot(payload);

        private static void DecodeAndApplyLobbySnapshot(byte[] payload)
        {
            try
            {
                using (var ms = new System.IO.MemoryStream(payload))
                {
                    int count = ms.ReadByte();
                    if (count < 0) count = 0;
                    var arr = new LobbySnapshot[count];
                    for (int i = 0; i < count; i++)
                    {
                        var snap = new LobbySnapshot();
                        snap.Kind     = (byte)ms.ReadByte();
                        snap.HostId   = ReadUlong(ms);
                        snap.HostName = ReadShortString(ms);
                        int mc = ms.ReadByte();
                        if (mc < 0) mc = 0;
                        snap.Members = new LobbyMember[mc];
                        for (int j = 0; j < mc; j++)
                        {
                            snap.Members[j] = new LobbyMember
                            {
                                ClientId = ReadUlong(ms),
                                Name     = ReadShortString(ms),
                            };
                        }
                        arr[i] = snap;
                    }
                    LobbySnapshots = arr;
                }
                try { OnLobbySnapshotChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnLobbySnapshotChanged threw: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DecodeAndApplyLobbySnapshot failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Client: send a lobby action (open / join / leave / etc.) to
        /// the server.  On a host this short-circuits directly into
        /// ActivityLobby so the UI doesn't need a separate server-side
        /// code path.
        /// </summary>
        public static void SendLobbyActionToServer(byte op, byte kind, ulong targetId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                // Host case: dispatch directly with the local client id.
                ApplyLobbyActionServerSide(nm.LocalClientId, op, kind, targetId);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            try
            {
                int size = 1 + 1 + 8;
                var writer = new FastBufferWriter(size, Allocator.Temp, size);
                try
                {
                    writer.WriteValueSafe(op);
                    writer.WriteValueSafe(kind);
                    writer.WriteValueSafe(targetId);
                    cmm.SendNamedMessage(CMM_LOBBY_ACTION, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLobbyActionToServer failed: " + ex.Message);
            }
        }

        private static void OnLobbyActionMessage(ulong senderId, FastBufferReader reader)
        {
            if (!NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte op);
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out ulong targetId);
                ApplyLobbyActionServerSide(senderId, op, kind, targetId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbyActionMessage decode failed: " + ex.Message);
            }
        }

        private static void ApplyLobbyActionServerSide(ulong senderId, byte op, byte kind, ulong targetId)
        {
            var k = (MyPuckMod.Lobby.LobbyKind)kind;
            switch (op)
            {
                case 0: MyPuckMod.Lobby.ActivityLobby.Open(k, senderId);           break;
                case 1: MyPuckMod.Lobby.ActivityLobby.Join(k, senderId);           break;
                case 2: MyPuckMod.Lobby.ActivityLobby.Leave(k, senderId);          break;
                case 3: MyPuckMod.Lobby.ActivityLobby.Cancel(k, senderId);         break;
                case 4: MyPuckMod.Lobby.ActivityLobby.Launch(k, senderId);         break;
                case 5: MyPuckMod.Lobby.ActivityLobby.Invite(k, senderId, targetId); break;
                case 6: MyPuckMod.Lobby.ActivityLobby.AcceptInvite(k, senderId);   break;
                case 7: MyPuckMod.Lobby.ActivityLobby.DeclineInvite(k, senderId);  break;
                default:
                    Debug.LogWarning("[OWP] Unknown lobby action op: " + op);
                    break;
            }
        }

        /// <summary>
        /// Server → single client: open/close the lobby invite popup.
        /// Host short-circuits to the local UI.  When <paramref name="open"/>
        /// is true the popup shows "&lt;HostName&gt; invited you to
        /// &lt;Kind.DisplayName()&gt;" with Accept/Decline buttons.
        /// </summary>
        public static void SendLobbyInviteToClient(ulong clientId, bool open,
            MyPuckMod.Lobby.LobbyKind kind, ulong hostId, string hostName)
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsHost && clientId == nm.LocalClientId)
            {
                PendingLobbyInvites.Enqueue(new PendingLobbyInvite
                {
                    Open = open, Kind = (byte)kind, HostId = hostId, HostName = hostName ?? ""
                });
                return;
            }
            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] nameBytes = string.IsNullOrEmpty(hostName)
                    ? Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(hostName);
                int size = 1 + 1 + 8 + 2 + nameBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, size);
                try
                {
                    writer.WriteValueSafe(open ? (byte)1 : (byte)0);
                    writer.WriteValueSafe((byte)kind);
                    writer.WriteValueSafe(hostId);
                    writer.WriteValueSafe((ushort)nameBytes.Length);
                    for (int i = 0; i < nameBytes.Length; i++)
                        writer.WriteValueSafe(nameBytes[i]);
                    cmm.SendNamedMessage(CMM_LOBBY_INVITE, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLobbyInviteToClient failed: " + ex.Message);
            }
        }

        private static void OnLobbyInviteMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host short-circuits via PendingLobbyInvites
            try
            {
                reader.ReadValueSafe(out byte openByte);
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out ulong hostId);
                reader.ReadValueSafe(out ushort nameLen);
                string name = "";
                if (nameLen > 0)
                {
                    var bytes = new byte[nameLen];
                    for (int i = 0; i < nameLen; i++) reader.ReadValueSafe(out bytes[i]);
                    name = System.Text.Encoding.UTF8.GetString(bytes);
                }
                PendingLobbyInvites.Enqueue(new PendingLobbyInvite
                {
                    Open = openByte == 1, Kind = kind, HostId = hostId, HostName = name,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbyInviteMessage decode failed: " + ex.Message);
            }
        }
    }
}
