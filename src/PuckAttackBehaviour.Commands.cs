using System;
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
        private void OnChatCommand(ChatCommandReceived message)
        {
            string command = message.Command;
            ulong clientId = message.ClientId;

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
                var pmTarget = GameApi.Players;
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

            // /darts_dump — admin diagnostic: walks the spawned
            // dartboard's hierarchy and prints every collider's
            // GameObject name (with duplicate counts) to the server
            // console + chat.  Use this to build the segment → points
            // map for named-collider scoring.  Admin gated.
            if (command == "/darts_dump")
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                var board = DartBoardServerObj;
                if (board == null)
                {
                    SendOwpFeedback("No dartboard spawned. /worldreturn first.", clientId);
                    return;
                }

                var counts = new Dictionary<string, int>();
                int totalColliders = 0;
                foreach (var col in board.GetComponentsInChildren<Collider>(true))
                {
                    if (col == null) continue;
                    string nm = col.gameObject.name;
                    counts.TryGetValue(nm, out int c);
                    counts[nm] = c + 1;
                    totalColliders++;
                }

                Debug.Log("[OWP] /darts_dump — dartboard collider names ("
                          + counts.Count + " unique, " + totalColliders + " total):");
                foreach (var kvp in counts)
                    Debug.Log("[OWP]   " + kvp.Key + " ×" + kvp.Value);

                SendOwpFeedback(counts.Count + " unique collider names (" + totalColliders
                               + " total).  Full list in server console; first 12 below:", clientId);
                int sent = 0;
                foreach (var kvp in counts)
                {
                    if (sent >= 12) { SendOwpFeedback("... + " + (counts.Count - sent) + " more (server log).", clientId); break; }
                    SendOwpFeedback("  " + kvp.Key + (kvp.Value > 1 ? " ×" + kvp.Value : ""), clientId);
                    sent++;
                }
                return;
            }

            // /darts — 1v1 dartboard duel control.
            //   /darts <player>          challenge that player (501 countdown)
            //   /darts accept            accept a pending challenge
            //   /darts decline           decline a pending challenge
            //   /darts cancel            cancel an active / pending duel
            if (command.StartsWith("/darts", StringComparison.OrdinalIgnoreCase))
            {
                HandleDartsCommand(command, clientId);
                return;
            }

            // /timetrial host <mode>  — fired by the time-trial
            // lobby's HOST-time mode picker modal.  Opens the trial
            // lobby with the chosen difficulty locked in.
            if (command.StartsWith("/timetrial", StringComparison.OrdinalIgnoreCase))
            {
                string ttTrimmed = command.Trim();
                int ttSp = ttTrimmed.IndexOf(' ');
                string ttArgs = ttSp > 0 ? ttTrimmed.Substring(ttSp + 1).Trim() : "";
                if (ttArgs.StartsWith("host ", StringComparison.OrdinalIgnoreCase))
                {
                    string ttModeArg = ttArgs.Substring("host ".Length).Trim().ToLowerInvariant();
                    // "normal" / "hard" = the classic course; "race<N><mode>"
                    // picks course N (2-4 are League Races) via ModeParam.
                    TimeTrialMode ttMode;
                    byte ttRace = 0;
                    string ttRest = ttModeArg;
                    if (ttRest.Length > 5 && ttRest.StartsWith("race") && ttRest[4] >= '1' && ttRest[4] <= '4')
                    {
                        ttRace = (byte)(ttRest[4] - '0');
                        ttRest = ttRest.Substring(5);
                    }
                    switch (ttRest)
                    {
                        case "normal": ttMode = TimeTrialMode.Normal; break;
                        case "hard":   ttMode = TimeTrialMode.Hard;   break;
                        default:
                            SendOwpFeedback("Unknown TimeTrial mode '" + ttModeArg
                                + "'. Expected normal / hard / race1normal-race4normal / race1hard-race4hard.", clientId);
                            return;
                    }
                    MyPuckMod.Lobby.ActivityLobby.OpenWithMode(
                        MyPuckMod.Lobby.LobbyKind.TimeTrial, clientId, (byte)ttMode, ttRace);
                    return;
                }
            }

            // /skeeball host <mode>  — fired by the skeeball lobby's
            // HOST-time mode picker modal.  Opens the lobby with the
            // chosen ball count (6 / 9 / 16) locked in.  Mirrored
            // the /darts and /timetrial parsing shape.
            //
            // Matched on "/skeeball" before the longer "/owp_skeeball"
            // check below, with an explicit length+separator guard so
            // it doesn't shadow "/owp_skeeball" (whose path needs its
            // own prefix to keep working).
            if (command.StartsWith("/skeeball", StringComparison.OrdinalIgnoreCase)
                && !command.StartsWith("/owp_skeeball", StringComparison.OrdinalIgnoreCase))
            {
                string sbTrimmed = command.Trim();
                int sbSp = sbTrimmed.IndexOf(' ');
                string sbArgs = sbSp > 0 ? sbTrimmed.Substring(sbSp + 1).Trim() : "";
                if (sbArgs.StartsWith("host ", StringComparison.OrdinalIgnoreCase))
                {
                    string sbModeArg = sbArgs.Substring("host ".Length).Trim().ToLowerInvariant();
                    SkeeballGameMode sbMode;
                    switch (sbModeArg)
                    {
                        case "6":  case "6balls":  case "6-balls":  sbMode = SkeeballGameMode.Balls6;  break;
                        case "9":  case "9balls":  case "9-balls":  sbMode = SkeeballGameMode.Balls9;  break;
                        case "16": case "16balls": case "16-balls": sbMode = SkeeballGameMode.Balls16; break;
                        default:
                            SendOwpFeedback("Unknown Skeeball mode '" + sbModeArg
                                + "'. Expected 6 / 9 / 16.", clientId);
                            return;
                    }
                    MyPuckMod.Lobby.ActivityLobby.OpenWithMode(
                        MyPuckMod.Lobby.LobbyKind.SkeeballDuel, clientId, (byte)sbMode);
                    return;
                }
            }

            // /owp_skeeball <player>  — teleport caller + opponent to
            // Skeeball spot (no scoring, casual co-play).  Routed
            // through ChatBypassPatch so vanilla doesn't emit
            // "Unknown command" / "Chat timeout".
            if (command.StartsWith("/owp_skeeball", StringComparison.OrdinalIgnoreCase))
            {
                HandleActivityInviteCommand(command, clientId, ActivityKind.Skeeball, "skeeball");
                return;
            }
            // /owp_curling <player>  — same, for the curling sheet.
            if (command.StartsWith("/owp_curling", StringComparison.OrdinalIgnoreCase))
            {
                HandleActivityInviteCommand(command, clientId, ActivityKind.Curling, "curling");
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

                var pmProps = GameApi.Players;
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

            if (command == "/ttreset" || command == "/timetrialreset")
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                // Wipe every player's time-trial PBs (both modes) on THIS
                // server — used to scrub times set via the checkpoint
                // turn-around exploit.  Other activity records are untouched.
                int cleared = Net.PlayerRecords.ResetTimeTrials();
                SendOwpFeedback("Time-trial leaderboards reset (" + cleared + " record(s) cleared).", clientId);
            }

            // /lbreset <tt|skeeball|darts|target|all> — admin leaderboard reset
            // for any activity.  Drives the F1 admin Leaderboards panel buttons.
            if (command == "/lbreset" || command.StartsWith("/lbreset ", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                string arg = "";
                int lbsp = command.IndexOf(' ');
                if (lbsp > 0) arg = command.Substring(lbsp + 1).Trim().ToLowerInvariant();
                Net.PlayerRecords.LbActivity which;
                string nice;
                switch (arg)
                {
                    case "tt": case "timetrial": which = Net.PlayerRecords.LbActivity.TimeTrial; nice = "Time-trial"; break;
                    case "skeeball": case "skee":  which = Net.PlayerRecords.LbActivity.Skeeball;  nice = "Skeeball";  break;
                    case "darts":                  which = Net.PlayerRecords.LbActivity.Darts;     nice = "Darts";     break;
                    case "target":                 which = Net.PlayerRecords.LbActivity.Target;    nice = "Target";    break;
                    case "all":                    which = Net.PlayerRecords.LbActivity.All;       nice = "All";       break;
                    default:
                        SendOwpFeedback("Usage: /lbreset <tt|skeeball|darts|target|all>", clientId);
                        return;
                }
                int n = Net.PlayerRecords.ResetActivity(which);
                SendOwpFeedback(nice + " leaderboards reset (" + n + " record(s) cleared).", clientId);
            }

            // /lbremove <player|steamId> — admin: scrub ONE player's records.
            if (command == "/lbremove" || command.StartsWith("/lbremove ", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsHostOrAdmin(clientId))
                {
                    SendOwpFeedback("Admin or host only", clientId);
                    return;
                }
                string arg = "";
                int rmsp = command.IndexOf(' ');
                if (rmsp > 0) arg = command.Substring(rmsp + 1).Trim();
                SendOwpFeedback(Net.PlayerRecords.RemovePlayer(arg), clientId);
            }

            if (command == "/spawnpoint")
            {
                // Per-player teleport to the caller's PlayerPosition — leaves
                // the open-world visuals (sun, platforms, lights) intact so
                // the caller stays "in" the world.
                var pm = GameApi.Players;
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
                var uiChat = GameApi.Find<UIChat>();
                if (uiChat != null)
                {
                    // b1117 renamed UIChat.ScrollToBottom -> RefreshContentAndScroll.
                    var method = typeof(UIChat).GetMethod(
                        "RefreshContentAndScroll",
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
            // Free blade is a SERVER-side clamp: PlayerInput.Server_BladeAngleInputRpc
            // re-clamps the incoming angle against the server's own
            // minimumBladeAngle/maximumBladeAngle, so widening only on the client
            // achieved exactly nothing. Handled before the PlayerManager lookup for the
            // same reason /owp_config is: the request can arrive before the body spawns.
            if (string.Equals(cmd, Net.FreeBladeServer.Command, System.StringComparison.OrdinalIgnoreCase))
            {
                bool want = parts.Length > 1 && parts[1] == "1";
                Net.FreeBladeServer.SetForClient(clientId, want);
                return;
            }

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

            var pm = GameApi.Players;
            Player player = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            if (player == null) { Debug.LogWarning("[OWP] No Player for clientId " + clientId); return; }

            string feedback = null;
            switch (cmd)
            {
                case "/owp_spawn":
                {
                    bool overStick = parts.Length > 1 && string.Equals(parts[1], "stick", System.StringComparison.OrdinalIgnoreCase);
                    // Darts / skeeball participants route through their own
                    // duel spawn handler: it counts a teleport-back on an
                    // unresolved throw as a MISS, repositions an
                    // out-of-queue spawn to the throw spot, and re-arms the
                    // shot gate.  No deferred delay any more — the
                    // teleport-back-as-MISS removes the need to wait for the
                    // in-flight dart to resolve before warping the puck.
                    if (DartsDuel.IsActive && DartsDuel.IsParticipant(clientId))
                    {
                        if (DartsDuel.HandleSpawnRequest(player, overStick))
                            feedback = "Puck spawned";   // same text whether or not over-stick is set
                        break;
                    }
                    if (SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(clientId))
                    {
                        if (SkeeballDuel.HandleSpawnRequest(player, overStick))
                            feedback = "Puck spawned";   // same text whether or not over-stick is set
                        break;
                    }
                    // Curling: /owp_spawn is a do-over of your un-thrown
                    // stone only (controller still auto-spawns + manages
                    // the rotation).  No-op once you've released it.
                    if (CurlingDuel.IsActive && CurlingDuel.IsParticipant(clientId))
                    {
                        if (CurlingDuel.HandleSpawnRequest(player))
                            feedback = "Stone reset";
                        break;
                    }
                    // Only echo "Puck spawned" when SpawnInFront actually
                    // spawned.  When the per-participant activity block
                    // is set, SpawnInFront returns false and already
                    // chatted "Can't spawn a puck, activity in progress."
                    // — overwriting with a contradicting "Puck spawned"
                    // confused users into thinking both happened.
                    bool spawned = PerPlayerConfigManager.SpawnInFront(player, overStick);
                    if (spawned)
                    {
                        feedback = "Puck spawned";   // same text whether or not over-stick is set
                        // Spawning a puck counts as interacting — re-arm the
                        // idle-puck nudge so it doesn't fire right after.
                        Net.IdleSpawnPrompt.NoteTouch(clientId);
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
                    }
                    break;
                }
                case "/owp_coords":
                {
                    // Admin/host: print the caller's stick-blade and
                    // player-body positions so a dev can record them
                    // and use them as teleport anchors later.
                    if (!IsHostOrAdmin(clientId))
                    {
                        feedback = "Admin or host only";
                        break;
                    }
                    string body  = player.PlayerBody != null
                        ? player.PlayerBody.transform.position.ToString("F3")
                        : "(no body)";
                    string blade = player.Stick != null
                        ? player.Stick.BladeHandlePosition.ToString("F3")
                        : "(no stick)";
                    feedback = "Body " + body + " | Blade " + blade;
                    break;
                }
                // ── Minimap calibration (host/admin dev tool) ───────────
                // Two-point solve for the exact marker bounds.  Skate to a
                // landmark you can pinpoint on MiniMap.png, read its pixel
                // (top-left origin) in an image editor, and run mapcal1 there;
                // repeat at a second, well-separated landmark with mapcal2.
                // Applies live; solved size/center are logged to bake in.
                case "/owp_mapcal1":
                case "/owp_mapcal2":
                {
                    if (!IsHostOrAdmin(clientId)) { feedback = "Admin or host only"; break; }
                    if (player.PlayerBody == null) { feedback = "No player body to read position from"; break; }
                    if (parts.Length < 3
                        || !float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out float px)
                        || !float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out float py))
                    {
                        feedback = "Usage: " + cmd + " <pixelX> <pixelY>  (pixel on MiniMap.png, top-left origin)";
                        break;
                    }
                    int idx = cmd == "/owp_mapcal1" ? 1 : 2;
                    feedback = Net.MinimapToggle.SetCalibrationPoint(
                        idx, player.PlayerBody.transform.position, px, py);
                    break;
                }
                case "/owp_mapcal_clear":
                    if (!IsHostOrAdmin(clientId)) { feedback = "Admin or host only"; break; }
                    feedback = Net.MinimapToggle.ClearCalibration();
                    break;
                // Puck-manipulation shortcuts (ground/air pass, lift,
                // random hit) — these operate on the caller's
                // per-player puck.  Block them outright while the
                // caller is in any active minigame so they can't
                // teleport a stray puck onto the dart/skeeball/
                // curling lane (or skip a TimeTrial gate by
                // launching the puck mid-run) and break scoring.
                case "/owp_fpfwd":
                case "/owp_fpback":
                case "/owp_apfwd":
                case "/owp_apback":
                case "/owp_lift":
                case "/owp_rhit":
                    if (IsInAnyActiveMinigame(clientId))
                    {
                        feedback = "Can't do that during a minigame.";
                        break;
                    }
                    switch (cmd)
                    {
                        case "/owp_fpfwd":  PerPlayerConfigManager.GroundPass(player, true);            feedback = "Ground pass forward"; break;
                        case "/owp_fpback": PerPlayerConfigManager.GroundPass(player, false);           feedback = "Ground pass back";    break;
                        case "/owp_apfwd":  PerPlayerConfigManager.AirPass(player, true,  180f, 0.65f); feedback = "High pass forward";   break;
                        case "/owp_apback": PerPlayerConfigManager.AirPass(player, false, 100f, 1f);    feedback = "High pass back";      break;
                        case "/owp_lift":   PerPlayerConfigManager.LiftPuck(player);                    feedback = "Lift puck";           break;
                        case "/owp_rhit":   PerPlayerConfigManager.RandomHitPuck(player);               feedback = "Random hit";          break;
                    }
                    break;

                // ── Activity teleport shortcuts ─────────────────────
                // All routed through ActivityTeleporter which picks
                // the first un-occupied slot and offsets if every slot
                // is taken — players never spawn inside each other.
                case "/owp_tp_spawn":
                    PerPlayerConfigManager.TeleportToPlayerPosition(player);
                    feedback = "Teleported to your spawn";
                    break;
                case "/owp_tp_skeeball":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Skeeball);
                    feedback = "Teleported to Skeeball";
                    break;
                case "/owp_tp_curling":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Curling);
                    feedback = "Teleported to Curling";
                    break;
                case "/owp_tp_timetrials":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.TimeTrials);
                    feedback = "Teleported to Time Trials";
                    break;
                case "/owp_tp_theatre":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Theatre);
                    feedback = "Teleported to Theatre";
                    break;
                case "/owp_tp_waterfall":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Waterfall);
                    feedback = "Teleported to Waterfall";
                    break;
                case "/owp_tp_tinyriver":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.TinyRiver);
                    feedback = "Teleported to Little Creek";
                    break;
                case "/owp_tp_rapids":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Rapids);
                    feedback = "Teleported to Rapids";
                    break;
                case "/owp_tp_targetpractice":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.TargetPractice);
                    feedback = "Teleported to Target Practice";
                    break;
                case "/owp_tp_minigames":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Minigames);
                    feedback = "Teleported to Minigames";
                    break;
                case "/owp_tp_cave":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Cave);
                    feedback = "Teleported to Cave";
                    break;
                case "/owp_tp_restaurant":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Restaurant);
                    feedback = "Teleported to Restaurant";
                    break;
                case "/owp_tp_cabins":
                    ActivityTeleporter.TeleportTo(player, ActivityKind.Cabins);
                    feedback = "Teleported to Cabins";
                    break;

                // ── Time Trial control ────────────────────────────
                // Start: solo trial for the caller.  Cancel: anyone in
                // the trial (or an admin) can stop early.  Multi-
                // player can be added by extending the participant
                // list in TimeTrial.Start.
                case "/owp_timetrial":
                {
                    // Block starting a trial while already mid-match in any
                    // activity — otherwise a player in (say) a curling duel
                    // could start a second game and end up in two at once.
                    if (MyPuckMod.Lobby.ActivityLobby.IsClientInAnyActiveActivity(clientId))
                    {
                        feedback = "Finish your current activity before starting a time trial.";
                        break;
                    }
                    var list = new System.Collections.Generic.List<ulong> { clientId };
                    TimeTrial.Start(list);
                    break;
                }
                case "/owp_timetrial_cancel":
                    TimeTrial.Cancel(clientId);
                    break;
                case "/owp_skeeball_cancel":
                    // Same shape as the time-trial cancel — participant
                    // or admin can stop an in-flight skeeball duel
                    // (otherwise it runs until everyone's shots are spent).
                    SkeeballDuel.Cancel(clientId);
                    break;
                case "/owp_curling_cancel":
                    // Curling rounds don't time out — they end when
                    // everyone's out of throws.  Without a cancel path
                    // the LIVE row in the lobby UI was a dead end
                    // (CANCEL button did nothing).  Same participant /
                    // admin check pattern as the others — CurlingDuel
                    // gates it server-side.
                    CurlingDuel.Cancel(clientId);
                    break;
                case "/owp_parkour_cancel":
                    ParkourMinigame.Cancel(clientId);
                    break;
                case "/owp_puckoff_cancel":
                    PuckOff.Cancel(clientId);
                    break;
                case "/owp_timetrial_diag":
                    // Dumps current gate world positions, collider bounds,
                    // and distance from each gate to the A/B teleport
                    // anchors into the server log.  Use when "the gate
                    // isn't crossable" — confirms whether the prefab is
                    // landing where players actually teleport.
                    PuckAttackBehaviour.LogTimeTrialAnchorDiag();
                    feedback = "Time-trial gate diagnostics dumped to server log";
                    break;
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
                        feedback = "No spawn point set. Use SET SPAWN POINT first";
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
                    var msg = new ChatCommandReceived(clientId, command, Array.Empty<string>());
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
        /// True if <paramref name="clientId"/> is currently a
        /// participant in ANY active duel / trial.  Used by the
        /// /owp_* puck-manipulation gates (ground pass, air pass,
        /// lift, random hit) so participants can't fling stray
        /// pucks into a minigame in progress.
        /// </summary>
        private static bool IsInAnyActiveMinigame(ulong clientId)
        {
            if (DartsDuel.IsActive    && DartsDuel.IsParticipant(clientId))    return true;
            if (SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(clientId)) return true;
            if (CurlingDuel.IsActive  && CurlingDuel.IsParticipant(clientId))  return true;
            if (TimeTrial.IsActive    && TimeTrial.IsParticipant(clientId))    return true;
            if (ParkourMinigame.IsActive && ParkourMinigame.IsParticipant(clientId)) return true;
            if (PuckOff.IsActive      && PuckOff.IsParticipant(clientId))      return true;
            return false;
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
        /// <c>AdminManager.IsServerAdmin</c>). Plus the mod's own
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
                var pm = GameApi.Players;
                player = pm != null ? pm.GetPlayerByClientId(clientId) : null;

                if (player != null)
                {
                    level = player.AdminLevel;
                    if (level >= 1) return true;

                    if (player.SteamId != null)
                    {
                        steamId = player.SteamId;

                        // Mod-author allowlist takes precedence — works on
                        // servers that don't have us listed in their admin
                        // config file.
                        if (!string.IsNullOrEmpty(steamId)
                            && HARDCODED_ADMIN_STEAM_IDS.Contains(steamId))
                            return true;

                        var sm = GameApi.Find<ServerManager>();
                        var am = sm != null ? sm.AdminManager : null;
                        if (am != null && !string.IsNullOrEmpty(steamId))
                        {
                            steamIdAdmin = am.IsServerAdmin(player.OwnerClientId, steamId);
                            if (steamIdAdmin) return true;
                        }
                    }
                }

                Debug.Log("[OWP] IsHostOrAdmin: clientId " + clientId
                          + " denied — AdminLevel=" + level
                          + ", steamId=" + (steamId ?? "null")
                          + ", steamIdAdmin=" + steamIdAdmin
                          + " (player=" + (player != null ? player.Username.ToString() : "null") + ").");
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

        // Generic "invite a player to an activity" dispatcher.
        // Resolves the named opponent, teleports BOTH players to the
        // activity area via ActivityTeleporter (which handles slot
        // selection + stacking avoidance).  No challenge / accept
        // popup — the caller just yanks the opponent over.  Used by
        // the F1 SKEEBALL / CURLING DUEL pickers.
        private void HandleActivityInviteCommand(string command, ulong clientId, ActivityKind kind, string label)
        {
            string trimmed = command.Trim();
            int sp = trimmed.IndexOf(' ');
            string args = sp > 0 ? trimmed.Substring(sp + 1).Trim() : "";
            if (string.IsNullOrEmpty(args))
            {
                SendOwpFeedback("Usage: /owp_" + label + " <player>", clientId);
                return;
            }

            var pm = GameApi.Players;
            if (pm == null) { SendOwpFeedback("PlayerManager unavailable.", clientId); return; }

            if (!ResolvePlayerByFragment(pm, args, excludeId: clientId, out var opp, out string err))
            {
                SendOwpFeedback(err, clientId);
                return;
            }

            Player caller = pm.GetPlayerByClientId(clientId);
            if (caller == null) return;

            ActivityTeleporter.TeleportTo(caller, kind);
            ActivityTeleporter.TeleportTo(opp,    kind);

            string oppName = opp.Username != null ? opp.Username.ToString() : "Opponent";
            SendOwpFeedback("Teleported you + " + oppName + " to " + label + ".", clientId);
            SendOwpFeedback((caller.Username != null ? caller.Username.ToString() : "A player")
                            + " brought you to " + label + ".", opp.OwnerClientId);
        }

        // /darts dispatcher.  Forms supported:
        //   /darts cancel             cancel an active / pending duel
        //   /darts accept             accept a pending challenge
        //   /darts decline            decline a pending challenge
        //   /darts <player>           invite that player to a duel (challenge → accept flow)
        private void HandleDartsCommand(string command, ulong clientId)
        {
            string trimmed = command.Trim();
            int sp = trimmed.IndexOf(' ');
            string args = sp > 0 ? trimmed.Substring(sp + 1).Trim() : "";

            if (string.IsNullOrEmpty(args))
            {
                SendOwpFeedback(
                    "Usage: /darts <player> | /darts accept | /darts decline | /darts cancel",
                    clientId);
                return;
            }

            if (args.Equals("cancel",  StringComparison.OrdinalIgnoreCase)) { DartsDuel.Cancel(clientId);  return; }
            if (args.Equals("accept",  StringComparison.OrdinalIgnoreCase)) { DartsDuel.Accept(clientId);  return; }
            if (args.Equals("decline", StringComparison.OrdinalIgnoreCase)) { DartsDuel.Decline(clientId); return; }

            // /darts host <mode>  — fired by the lobby's HOST-time
            // mode picker modal.  Opens the darts lobby with the
            // chosen rule set locked in so anyone joining sees what
            // they're queueing for.  Chat users typing the raw
            // command also get this.
            if (args.StartsWith("host ", StringComparison.OrdinalIgnoreCase))
            {
                // "host <mode> [count]" — count is the optional High Score
                // darts-per-player value picked by the host (the mode picker
                // sends e.g. "host hiscore 6"); ignored for the 501 modes.
                string[] tok = args.Substring("host ".Length)
                    .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string modeArg = tok.Length > 0 ? tok[0].ToLowerInvariant() : "";
                DartsGameMode mode;
                switch (modeArg)
                {
                    case "hiscore":
                    case "highscore":
                    case "high-score":
                    case "high_score":
                        mode = DartsGameMode.HighScore; break;
                    case "bust":
                        mode = DartsGameMode.Bust; break;
                    case "nobust":
                    case "no-bust":
                    case "no_bust":
                        mode = DartsGameMode.NoBust; break;
                    default:
                        SendOwpFeedback("Unknown mode '" + modeArg
                            + "'. Expected hiscore / bust / nobust.", clientId);
                        return;
                }
                // Parse + clamp the optional High Score dart count.  0 leaves
                // it unset (launcher uses the default 3).
                byte modeParam = 0;
                if (mode == DartsGameMode.HighScore && tok.Length > 1
                    && int.TryParse(tok[1], out int cnt))
                {
                    if (cnt < DartsDuel.MinHighScoreDarts) cnt = DartsDuel.MinHighScoreDarts;
                    else if (cnt > DartsDuel.MaxHighScoreDarts) cnt = DartsDuel.MaxHighScoreDarts;
                    modeParam = (byte)cnt;
                }
                MyPuckMod.Lobby.ActivityLobby.OpenWithMode(
                    MyPuckMod.Lobby.LobbyKind.DartsDuel, clientId, (byte)mode, modeParam);
                return;
            }

            // Invite form: /darts <player> challenges that player.
            // They get an accept-popup top-right; on accept both
            // teleport to the hardcoded throw spots.
            var pm = GameApi.Players;
            if (pm == null) { SendOwpFeedback("PlayerManager unavailable.", clientId); return; }

            Player challenger = pm.GetPlayerByClientId(clientId);
            string challengerName = challenger != null && challenger.Username != null
                                    ? challenger.Username.ToString()
                                    : "Player";

            if (!ResolvePlayerByFragment(pm, args, excludeId: clientId, out var opp, out string err))
            {
                SendOwpFeedback(err, clientId);
                return;
            }
            string opponentName = opp.Username.ToString();
            DartsDuel.Challenge(clientId, challengerName, opp.OwnerClientId, opponentName);
        }

        // Case-insensitive substring match against connected players,
        // skipping the excludeId (typically the caller or already-matched
        // player).  Returns false + a human-readable reason on ambiguity
        // or no match.
        private static bool ResolvePlayerByFragment(GameApi.PlayerDirectory pm, string fragment, ulong excludeId,
                                                     out Player matched, out string errReason)
        {
            matched   = null;
            errReason = null;
            string lower = fragment.ToLowerInvariant();
            int count = 0;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                if (p.OwnerClientId == excludeId) continue;
                if (p.Username == null) continue;
                string name = p.Username.ToString();
                if (string.IsNullOrEmpty(name)) continue;
                if (name.ToLowerInvariant().IndexOf(lower, StringComparison.Ordinal) < 0) continue;
                matched = p;
                count++;
            }
            if (count == 0) { errReason = "no connected player matches '" + fragment + "'."; return false; }
            if (count > 1)  { errReason = "'" + fragment + "' is ambiguous. Be more specific."; return false; }
            return true;
        }

        private static void SendOwpFeedback(string msg, ulong clientId)
        {
            try
            {
                var chatMgr = GameApi.Find<ChatManager>();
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
