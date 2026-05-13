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

            switch (command)
            {
                case "/owp_spawn":    PerPlayerPuckManager.SpawnInFront(player);                     break;
                case "/owp_fpfwd":    PerPlayerPuckManager.GroundPass(player, true);                 break;
                case "/owp_fpback":   PerPlayerPuckManager.GroundPass(player, false);                break;
                case "/owp_apfwd":    PerPlayerPuckManager.AirPass(player, true,  180f, 0.65f);      break;
                case "/owp_apback":   PerPlayerPuckManager.AirPass(player, false, 100f, 1f);         break;
                case "/owp_lift":     PerPlayerPuckManager.LiftPuck(player);                         break;
                case "/owp_rhit":     PerPlayerPuckManager.RandomHitPuck(player);                    break;
                case "/owp_setspawn": PerPlayerPuckManager.SetSpawnPoint(player);                    break;
                case "/owp_tpspawn":
                    if (!PerPlayerPuckManager.TryTeleportToSpawnPoint(player))
                        Debug.Log("[OWP] No spawn point set for client " + clientId);
                    else
                        PerPlayerPuckManager.SpawnInFront(player);
                    break;
            }
        }
    }
}
