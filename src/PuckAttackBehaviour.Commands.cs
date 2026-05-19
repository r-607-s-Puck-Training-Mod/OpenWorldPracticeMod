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
            // All of these are authoritative on the server and use the
            // sender's single tracked puck (teleport, don't respawn).
            if (command == "/owp_spawn"   ||
                command == "/owp_fpfwd"   || command == "/owp_fpback"   ||
                command == "/owp_apfwd"   || command == "/owp_apback"   ||
                command == "/owp_lift"    || command == "/owp_rhit"     ||
                command == "/owp_setspawn"|| command == "/owp_tpspawn")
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
            if (command == "/spawnzigzag" || command == "/szz" ||
                command == "/p1"          ||
                command == "/gr"          ||
                command == "/rg"          || command == "/randomgates" ||
                command == "/targethard"  || command == "/target"      || command == "/targeteasy" ||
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
                else if (command == "/p1")                           { SpawnPreset1(); SpawnPreset1C(); }
                else if (command == "/gr")                           SpawnGridReference(callerProps);
                else if (command == "/rg" || command == "/randomgates") SpawnRandomGates(callerProps);
                else if (command == "/targethard")                   SpawnTarget(callerProps, 1f);
                else if (command == "/target")                       SpawnTarget(callerProps, 1.5f);
                else if (command == "/targeteasy")                   SpawnTarget(callerProps, 2f);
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
                PerPlayerPuckManager.TeleportAllToPlayerPosition();
            }

            if (command == "/spawnpoint")
            {
                // Per-player teleport to the caller's PlayerPosition — leaves
                // the open-world visuals (sun, platforms, lights) intact so
                // the caller stays "in" the world.
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                Player caller = pm != null ? pm.GetPlayerByClientId(clientId) : null;
                if (caller != null) PerPlayerPuckManager.TeleportToPlayerPosition(caller);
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
                PerPlayerPuckManager.TeleportAllToPlayerPosition();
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
        // resolves the sender to a Player and routes to PerPlayerPuckManager,
        // which teleports the player's single tracked puck rather than
        // spawning a new one.
        // ────────────────────────────────────────────────────────────────

        internal static void HandleOwpBindCommand(string command, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player player = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            if (player == null) { Debug.LogWarning("[OWP] No Player for clientId " + clientId); return; }

            // Allow "command arg1 arg2..." syntax — e.g. "/owp_spawn stick"
            // opts into MaxPractice-style spawning.  Unknown args are ignored.
            string[] parts = command.Split(' ');
            string cmd = parts[0];

            string feedback = null;
            switch (cmd)
            {
                case "/owp_spawn":
                {
                    bool overStick = parts.Length > 1 && string.Equals(parts[1], "stick", System.StringComparison.OrdinalIgnoreCase);
                    PerPlayerPuckManager.SpawnInFront(player, overStick);
                    feedback = overStick ? "Puck spawned over stick" : "Puck spawned";
                    break;
                }
                case "/owp_fpfwd":    PerPlayerPuckManager.GroundPass(player, true);                 feedback = "Ground pass forward";   break;
                case "/owp_fpback":   PerPlayerPuckManager.GroundPass(player, false);                feedback = "Ground pass back";      break;
                case "/owp_apfwd":    PerPlayerPuckManager.AirPass(player, true,  180f, 0.65f);      feedback = "High pass forward";     break;
                case "/owp_apback":   PerPlayerPuckManager.AirPass(player, false, 100f, 1f);         feedback = "High pass back";        break;
                case "/owp_lift":     PerPlayerPuckManager.LiftPuck(player);                         feedback = "Lift puck";             break;
                case "/owp_rhit":     PerPlayerPuckManager.RandomHitPuck(player);                    feedback = "Random hit";            break;
                case "/owp_setspawn": PerPlayerPuckManager.SetSpawnPoint(player);                    feedback = "Spawn point set";       break;
                case "/owp_tpspawn":
                    if (!PerPlayerPuckManager.TryTeleportToSpawnPoint(player))
                    {
                        Debug.Log("[OWP] No spawn point set for client " + clientId);
                        feedback = "No spawn point set — use SET SPAWN POINT first";
                    }
                    else
                    {
                        PerPlayerPuckManager.SpawnInFront(player);
                        feedback = "Teleported to spawn point";
                    }
                    break;
            }

            if (feedback != null) SendOwpFeedback(feedback, clientId);
        }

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
        private static void SendOwpFeedback(string msg, ulong clientId)
        {
            try
            {
                var chatMgr = NetworkBehaviourSingleton<ChatManager>.Instance;
                if (chatMgr == null) return;
                // Wrap in <size=75%> so mod-authored status pings sit visually
                // below regular chat — Puck's UIChat doesn't strip rich text
                // from system messages, so this just works.
                chatMgr.Server_SendChatMessageToClients("<size=75%>" + msg + "</size>", new[] { clientId });
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] feedback chat failed: " + ex.Message);
            }
        }
    }
}
