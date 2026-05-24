using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Chat command dispatcher. Event_Server_OnChatCommand fires only on the
    /// server (or host), so any "client side" effects of a command (like
    /// rendering open-world visuals) must be relayed via OpenWorldNetworkSync.
    /// </summary>
    public partial class PuckAttackBehaviour
    {
        private void OnChatCommand(Dictionary<string, object> message)
        {
            string command = (string)message["command"];
            ulong clientId = (ulong)message["clientId"];

            Debug.Log("Chat command received: " + command);

            // ── Per-player puck binds ────────────────────────────────
            // All /owp_* commands are authoritative on the server and route
            // through HandleOwpBindCommand which knows how to parse optional
            // arguments (e.g. "/owp_spawn stick", "/owp_config ponce").
            // Match on the head before any space so arg-bearing commands
            // still resolve here instead of falling through to other gates.
            string head = command;
            int sp = command.IndexOf(' ');
            if (sp > 0) head = command.Substring(0, sp);
            if (head.StartsWith("/owp_", System.StringComparison.OrdinalIgnoreCase))
            {
                HandleOwpBindCommand(command, clientId);
                return;
            }

            // ── World-spawning props (admin / host only) ─────────────
            // Every command in this block mutates the shared scene — adds or
            // removes geometry every connected player sees.  Random users
            // shouldn't be able to litter a server's open world with 100
            // gate prefabs or wipe out the admin's mid-drill setup, so all
            // of these go through the same gate.
            //
            // Resolve the caller's Player up-front: spawners use
            // caller.PlayerBody for position so /target / /szz / /gr drop
            // relative to the player who actually ran the command — not
            // whatever player Object.FindObjectsByType happened to land on
            // first when the server's local controller initialised.
            // Target commands are NOT admin-gated — every player can spawn
            // their own per-player target.  Spawn ownership is keyed on the
            // caller's clientId so each player gets one target each and a
            // second /target despawns their previous one.
            if (command == "/targethard" || command == "/target" || command == "/targeteasy")
            {
                var pmTarget = MonoBehaviourSingleton<PlayerManager>.Instance;
                Player callerTarget = pmTarget != null ? pmTarget.GetPlayerByClientId(clientId) : null;
                if (callerTarget == null) return;

                string variant;
                float scale;
                if (command == "/targethard")      { variant = "Target Hard"; scale = 1f;   }
                else if (command == "/targeteasy") { variant = "Target Easy"; scale = 2f;   }
                else                                { variant = "Target";      scale = 1.5f; }

                SpawnTargetForPlayer(callerTarget, scale, variant);
                return;
            }

            // STOP companion to /target* — ends the caller's active target
            // session early (reports stats, broadcasts despawn).  No-op if
            // the caller has no active target.  Activities tab toggles
            // between /target* (START) and /targetstop (STOP) per row.
            if (command == "/targetstop")
            {
                if (_targetsByPlayer.TryGetValue(clientId, out var t) && t != null)
                {
                    t.Despawn(reportToOwner: true);
                }
                return;
            }

            if (command == "/spawnzigzag" || command == "/szz" ||
                command == "/p1"          ||
                command == "/rg"          || command == "/randomgates" ||
                command == "/clearobjects"|| command == "/co")
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }

                var pmProps = MonoBehaviourSingleton<PlayerManager>.Instance;
                Player callerProps = pmProps != null ? pmProps.GetPlayerByClientId(clientId) : null;

                if (command == "/spawnzigzag" || command == "/szz") SpawnZigzag(callerProps);
                // /p1 used to spawn TWO prefabs (cpreset1 for collidable
                // obstacles + ncpreset1 for visual decoration around them).
                // The current bundle ships only cpreset1, so the ncpreset1
                // call was logging "ncPreset1 is null!" every run and
                // contributing nothing.  Spawn just the collidable half.
                else if (command == "/p1")                           SpawnPreset1C();
                else if (command == "/rg" || command == "/randomgates") SpawnRandomGates(callerProps);
                else if (command == "/clearobjects" || command == "/co")
                {
                    // Server-side props die here; the CMM PropClear broadcast
                    // inside ClearObjects() tells every remote client to drop
                    // their visual copies.  Open-world platforms survive so
                    // other players still in the world don't get yanked back.
                    ClearObjects();
                    Debug.Log("ClearObjects command executed");
                }
            }

            if (command == "/rinkreturn")
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                clampEnabled = true;
                // Order matters: tear the open world down (which re-enables
                // the rink's Boards/Ice/Goal colliders via ArenaHider.RestoreAll
                // on the server) BEFORE teleporting players to PlayerPosition.
                // The previous order wrote teleport positions while rink
                // colliders were still disabled — on the next physics tick
                // the rigidbodies settled with no ice under them and the rink
                // felt collisionless until something jolted them.
                TeardownAndRestoreRink();
                PerPlayerConfigManager.TeleportAllToPlayerPosition();
            }

            if (command == "/spawnpoint")
            {
                // Per-player teleport to the caller's PlayerPosition — leaves
                // the open-world visuals (sun, platforms, lights) intact so
                // the caller stays "in" the world.
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                Player caller = pm != null ? pm.GetPlayerByClientId(clientId) : null;
                if (caller != null) PerPlayerConfigManager.TeleportToPlayerPosition(caller);
            }

            if (command == "/worldreturn")
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                clampEnabled = false;
                // Spawn / re-arm the open world first (colliders + Enter
                // broadcast on server, visuals on host) so when the teleport
                // lands everyone they're settling onto the new platform
                // colliders, not the rink that's about to vanish.
                ReturnToOpenWorld();
                PerPlayerConfigManager.TeleportAllToPlayerPosition();
            }

            if (command == "/modhelp")
            {
                string helpMessage = @"/clearobjects or /co - Clear all Objects
/randomgates or /rg - Spawn 100 Gates
/targeteasy - Spawn large target
/target - Spawn medium target
/targethard - Spawn small target
/p1 - Spawn preset 1 (obstacle course)
/spawnzigzag or /szz - Spawn zigzag
Middle Mouse - Spawn Puck In Front
G - Ground Pass Front
F - Ground Pass Back
C - High Pass Front
X - High Pass Back
R - Random Hit
Z - Lift Puck
CTRL+Tab - Set Spawn Point
CTRL+CapsLock - Teleport to Spawn Point
/spawnpoint - teleport to original spawn (keeps sun)
/rinkreturn - admin/host: return to rink + restore visuals
/worldreturn - admin/host: re-apply open world visuals
!!Scroll Up In Chat To See Full Message!!";

                SendChatMessage(helpMessage);
                Invoke(nameof(ScrollChatToBottom), 0.01f);
                Debug.Log("Mod help scheduled to scroll");
            }

            if (scrollChatNextFrame)
            {
                var uiChat = MonoBehaviourSingleton<UIManager>.Instance?.Chat;
                if (uiChat != null)
                {
                    var method = typeof(UIChat).GetMethod(
                        "ScrollToBottom",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    method?.Invoke(uiChat, null);
                }
                scrollChatNextFrame = false;
            }

            Debug.Log("Preset1Prefab loaded: " + (preset1Prefab != null));
            Debug.Log("Preset1CPrefab loaded: " + (preset1CPrefab != null));
        }

        // ────────────────────────────────────────────────────────────────
        // Per-player bind dispatch (server side).  Each /owp_* command
        // resolves the sender to a Player and routes to PerPlayerConfigManager,
        // which teleports the player's single tracked puck rather than
        // spawning a new one.
        // ────────────────────────────────────────────────────────────────

        internal static void HandleOwpBindCommand(string command, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;

            // Allow "command arg1 arg2..." syntax — e.g. "/owp_spawn stick"
            // opts into MaxPractice-style spawning.  Unknown args are ignored.
            string[] parts = command.Split(' ');
            string cmd = parts[0];

            // /owp_config is special — it stores a per-client preset
            // preference, no Player object needed.  Pre-handle before the
            // PlayerManager lookup so it works on the host's connect path
            // where ModPresence.Activate sends our local preference BEFORE
            // the host's local client has been resolved into a Player by
            // PlayerManager (LocalClientId is set, but the corresponding
            // Player NetworkObject hasn't spawned yet).  Without this the
            // preference was silently dropped on every host session start.
            if (string.Equals(cmd, "/owp_config", System.StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length < 2 || !ConfigPresets.TryParse(parts[1], out var requestedPreset))
                {
                    SendOwpFeedback("Usage: /owp_config <vanilla|ponce|phl>", clientId);
                    return;
                }
                PerPlayerConfigManager.SetPreset(clientId, requestedPreset);
                // Suppress the chat echo when the command comes from a
                // programmatic source (UI dropdown change, ModPresence join push).
                // The UI / join-push paths append " silent" to the command —
                // only typed `/owp_config ponce` from chat lacks that suffix
                // and deserves a confirmation message.
                bool silent = parts.Length >= 3
                    && string.Equals(parts[2], "silent", System.StringComparison.OrdinalIgnoreCase);
                if (!silent)
                {
                    SendOwpFeedback("Config preset set to "
                        + ConfigPresets.DisplayName(PerPlayerConfigManager.GetPresetFor(clientId)),
                        clientId);
                }
                return;
            }

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player player = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            if (player == null) { Debug.LogWarning("[OWP] No Player for clientId " + clientId); return; }

            string feedback = null;
            switch (cmd)
            {
                case "/owp_spawn":
                {
                    bool overStick = parts.Length > 1 && string.Equals(parts[1], "stick", System.StringComparison.OrdinalIgnoreCase);
                    PerPlayerConfigManager.SpawnInFront(player, overStick);
                    feedback = overStick ? "Puck spawned over stick" : "Puck spawned";
                    // If this player has an active target session, count
                    // the manual spawn toward their session puck-spawn tally
                    // so the end-of-session report reflects total activity.
                    var inst = Instance;
                    if (inst != null
                        && inst._targetsByPlayer.TryGetValue(clientId, out var activeTarget)
                        && activeTarget != null)
                    {
                        activeTarget.NotifyManualPuckSpawn();
                    }
                    break;
                }
                case "/owp_fpfwd":    PerPlayerConfigManager.GroundPass(player, true);                 feedback = "Ground pass forward";   break;
                case "/owp_fpback":   PerPlayerConfigManager.GroundPass(player, false);                feedback = "Ground pass back";      break;
                case "/owp_apfwd":    PerPlayerConfigManager.AirPass(player, true,  180f, 0.65f);      feedback = "High pass forward";     break;
                case "/owp_apback":   PerPlayerConfigManager.AirPass(player, false, 100f, 1f);         feedback = "High pass back";        break;
                case "/owp_lift":     PerPlayerConfigManager.LiftPuck(player);                         feedback = "Lift puck";             break;
                case "/owp_rhit":     PerPlayerConfigManager.RandomHitPuck(player);                    feedback = "Random hit";            break;
                // Target commands also arrive here when CMM-rerouted (see
                // ChatBypassPatch.IsModRoutedNonOwpCommand).  They DON'T
                // start with /owp_ but the chat-bypass route delivers them
                // through this same path so vanilla never emits "Unknown
                // command" / "Chat timeout" for them.
                case "/target":
                case "/targeteasy":
                case "/targethard":
                {
                    var inst = Instance;
                    if (inst == null) break;
                    string variant;
                    float scale;
                    if (cmd == "/targethard")      { variant = "Target Hard"; scale = 1f;   }
                    else if (cmd == "/targeteasy") { variant = "Target Easy"; scale = 2f;   }
                    else                            { variant = "Target";      scale = 1.5f; }
                    inst.SpawnTargetForPlayer(player, scale, variant);
                    break;
                }
                case "/targetstop":
                {
                    var inst = Instance;
                    if (inst != null
                        && inst._targetsByPlayer.TryGetValue(clientId, out var t)
                        && t != null)
                    {
                        t.Despawn(reportToOwner: true);
                    }
                    break;
                }
                case "/owp_setspawn": PerPlayerConfigManager.SetSpawnPoint(player);                    feedback = "Spawn point set";       break;
                case "/owp_tpspawn":
                    if (!PerPlayerConfigManager.TryTeleportToSpawnPoint(player))
                    {
                        Debug.Log("[OWP] No spawn point set for client " + clientId);
                        feedback = "No spawn point set — use SET SPAWN POINT first";
                    }
                    else
                    {
                        PerPlayerConfigManager.SpawnInFront(player);
                        feedback = "Teleported to spawn point";
                    }
                    break;
                // /owp_config is handled above the Player lookup — see the
                // early-return at the top of this method.
                default:
                {
                    // Admin / world commands (/p1, /spawnzigzag, /rinkreturn,
                    // /worldreturn, /clearobjects, /spawnpoint, /modhelp...)
                    // reach HandleOwpBindCommand when the UI Activities tab
                    // ships them through CMM. Re-enter the full OnChatCommand
                    // dispatcher so chat-typed and button-clicked paths share
                    // one source of truth (admin gates included). Guarded
                    // against /owp_* recursion — OnChatCommand re-routes /owp_*
                    // back here, which would loop forever on an unknown bind.
                    if (cmd.StartsWith("/owp_", System.StringComparison.OrdinalIgnoreCase)) break;
                    var inst = Instance;
                    if (inst == null) break;
                    var msg = new Dictionary<string, object>
                    {
                        { "command", command },
                        { "clientId", clientId },
                    };
                    inst.OnChatCommand(msg);
                    break;
                }
            }

            if (feedback != null) SendOwpFeedback(feedback, clientId);
        }

        /// <summary>
        /// Public wrapper for the network layer.  OpenWorldNetworkSync calls
        /// this to compute the admin-status payload sent to each client right
        /// after Hello.  Keeping the underlying gate private prevents external
        /// callers from bypassing the IsServer check that the senders enforce.
        /// </summary>
        public static bool IsHostOrAdminPublic(ulong clientId) => IsHostOrAdmin(clientId);

        /// <summary>
        /// Mod-author allowlist — these Steam IDs are always treated as admin
        /// regardless of the server's admin_steam_ids.json or the player's
        /// AdminLevel NetworkVariable.  Used to keep dev / co-author access
        /// working on community servers that don't add us to their admin list.
        /// </summary>
        private static readonly System.Collections.Generic.HashSet<string> HARDCODED_ADMIN_STEAM_IDS
            = new System.Collections.Generic.HashSet<string>
            {
                "76561198980566127",
            };

        /// <summary>
        /// Server-side permission gate.  True for the host (whose own client
        /// is always clientId 0 in Unity Netcode), for any player whose
        /// <c>Player.AdminLevel</c> NetworkVariable is &gt;= 1 (mod/admin/dev),
        /// or — and this is the case that matters on dedicated servers — for
        /// any player whose Steam ID is in the server's admin list (per
        /// <c>AdminManager.IsSteamIdAdmin</c>).  Plus the mod's own
        /// <see cref="HARDCODED_ADMIN_STEAM_IDS"/> allowlist for dev access
        /// regardless of server config.  On dedicated servers Puck does NOT
        /// push the AdminLevel NetworkVariable; admin status lives in
        /// admin_steam_ids.json and game code uses the steam-id check (see
        /// ChatManagerController.cs:232).  Logs the result on denial.
        /// </summary>
        private static bool IsHostOrAdmin(ulong clientId)
        {
            // Use NetworkManager.ServerClientId rather than a hard-coded 0 — it
            // is 0 today in Unity Netcode 1.x, but referencing the constant
            // future-proofs against the enum ever changing.
            if (clientId == Unity.Netcode.NetworkManager.ServerClientId) return true;

            Player player = null;
            int level = -1;
            string steamId = null;
            bool steamIdAdmin = false;

            try
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                player = pm != null ? pm.GetPlayerByClientId(clientId) : null;

                if (player != null)
                {
                    if (player.AdminLevel != null) level = player.AdminLevel.Value;
                    if (level >= 1) return true;

                    if (player.SteamId != null)
                    {
                        steamId = player.SteamId.Value.ToString();

                        // Mod-author allowlist takes precedence — works on
                        // servers that don't have us listed in their admin
                        // config file.
                        if (!string.IsNullOrEmpty(steamId)
                            && HARDCODED_ADMIN_STEAM_IDS.Contains(steamId))
                            return true;

                        var sm = NetworkBehaviourSingleton<ServerManager>.Instance;
                        var am = sm != null ? sm.AdminManager : null;
                        if (am != null && !string.IsNullOrEmpty(steamId))
                        {
                            steamIdAdmin = am.IsSteamIdAdmin(steamId);
                            if (steamIdAdmin) return true;
                        }
                    }
                }

                Debug.Log("[OWP] IsHostOrAdmin: clientId " + clientId
                          + " denied — AdminLevel=" + level
                          + ", steamId=" + (steamId ?? "null")
                          + ", steamIdAdmin=" + steamIdAdmin
                          + " (player=" + (player != null ? player.Username.Value.ToString() : "null") + ").");
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] IsHostOrAdmin lookup failed: " + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// Send a server-authored system chat message to a single client.
        /// Used to acknowledge /owp_* binds in chat (they no longer round-trip
        /// through ChatManager.Client_SendChatMessageRpc so they wouldn't show
        /// up otherwise).
        /// </summary>
        /// <summary>
        /// Public wrapper for <see cref="SendOwpFeedback"/> so other
        /// server-side mod systems (e.g. MovingTarget perf reports) can
        /// chat a message to a specific client without exposing the
        /// internal helper itself.
        /// </summary>
        internal void SendOwpFeedbackPublic(string msg, ulong clientId) => SendOwpFeedback(msg, clientId);

        private static void SendOwpFeedback(string msg, ulong clientId)
        {
            try
            {
                var chatMgr = NetworkBehaviourSingleton<ChatManager>.Instance;
                if (chatMgr == null) return;
                // Wrap in <size=75%> so mod-authored status pings sit visually
                // below regular chat — Puck's UIChat doesn't strip rich text
                // from system messages, so this just works.
                // Puck b897 rename: Server_SendChatMessageToClients →
                // Server_SendChatMessage with a `color` arg.  Use the
                // game's SERVER_COLOR (#b8b8b8 gray) — matches the new
                // convention for system / mod-authored chat lines.
                // Passing a hex value rather than null avoids relying on
                // StringUtils.WrapInColor null handling (its internal
                // behaviour for null is unverified and a missing color
                // would render the message wrapped in broken TMP markup).
                chatMgr.Server_SendChatMessage("<size=75%>" + msg + "</size>", "#b8b8b8", new[] { clientId });
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] feedback chat failed: " + ex.Message);
            }
        }
    }
}
