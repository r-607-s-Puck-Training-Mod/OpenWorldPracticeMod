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

            if (command == "/spawnzigzag" || command == "/szz")
                SpawnZigzag();

            if (command == "/p1")
            {
                SpawnPreset1();
                SpawnPreset1C();
            }

            if (command == "/gr")
                SpawnGridReference();

            if (command == "/rg")
                SpawnRandomGates();

            if (command == "/randomgates")
                SpawnRandomGates();

            if (command == "/targethard")
                SpawnTarget(1f);

            if (command == "/target")
                SpawnTarget(1.5f);

            if (command == "/targeteasy")
                SpawnTarget(2f);

            if (command == "/clearobjects" || command == "/co")
            {
                // Only clear the per-player practice props.  Open-world objects
                // (server colliders + remote-client visuals) survive so other
                // players still in the open world don't get yanked back.
                ClearObjects();
                Debug.Log("ClearObjects command executed");
            }

            if (command == "/return")
            {
                clampEnabled = true;
                // Minimap stays hidden while the mod is enabled — see
                // MinimapToggle (wired from Mod.OnEnable/OnDisable).
                ReturnToSpawn();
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
/return - teleport back to original spawn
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
