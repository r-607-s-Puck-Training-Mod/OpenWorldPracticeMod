using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Tracks whether the mod should be "live" on the current connection.
    ///
    /// True when:
    ///   - We are the server (we obviously have the mod loaded), OR
    ///   - We are a client and the server announced itself as modded via the
    ///     OWPMOD/Hello CMM message.
    ///
    /// False when:
    ///   - Not connected to anything (main menu, locker room without netcode), OR
    ///   - Connected as client to a vanilla server (no Hello received).
    ///
    /// On Activate the client-side Harmony patches and UI gates are enabled.
    /// On Deactivate they are reverted, so the mod is invisible on vanilla
    /// servers — no minimap hide, no chat-bypass, no warmup-puck suppression,
    /// no F1 panel, etc.
    /// </summary>
    public static class ModPresence
    {
        public static bool Active { get; private set; }

        public static void Activate()
        {
            if (Active) return;
            Active = true;
            Debug.Log("[OWP] ModPresence: ACTIVE (host or modded server detected).");

            // Hosts (server + local client) are always admin — clientId 0
            // hits the ServerClientId short-circuit in IsHostOrAdmin.  Set
            // the flag directly so the F1 menu doesn't have to wait for a
            // CMM round-trip the host never sends to itself.  Dedicated
            // servers have no UI to care about this.
            if (NetworkRoles.IsServer)
            {
                OpenWorldNetworkSync.SetLocalAdmin(true);
                // Server-only: load the persistent activity-records file so
                // PBs survive across restarts.  No-op on pure clients.
                PlayerRecords.EnsureLoaded();
            }

            MinimapToggle.Enable();
            // Per-player HUD overlay (period/timer labels show activity
            // info instead of vanilla phase text).  Idle = "Spawn" / "--:--".
            UI.ActivityHud.EnsureCreated();
            WarmupPuckSuppressor.Enable();
            TimerPausePatch.Enable();
            VotingDisablePatch.Enable();
            ChatBypassPatch.Enable();
            DeveloperTagPatch.Enable();
            UnlimitedSpawnsPatch.Enable();
            OpenWorldSpawnPatch.Enable();
            // Theatre camera aid — steers the resting camera toward the screen
            // when you're near it.  Self-gates on config + proximity + a
            // spawned screen, so installing it here (whenever the mod is
            // presence-active) is a no-op until you actually walk up.
            TheatreAutoLook.Enable();

            // Push the local player's saved config preset up to the server
            // (or apply locally on a host) so the server knows which preset
            // to apply to our skater / stick / puck when they spawn.
            // Without this, joining a new server reverted everyone to
            // Vanilla until they next opened the F1 panel.  Helper no-ops
            // on Vanilla to keep wire quiet.
            //
            // ORDER: send Custom values FIRST, then the preset selection.
            // The server's /owp_config handler calls ReapplyForClient,
            // which for Custom reads stored values out of
            // PerPlayerConfigManager — if the values arrive after the
            // /owp_config command, ReapplyForClient sees null values and
            // briefly treats the player as Vanilla.  Harmless on the
            // initial connect handshake (no body has spawned yet) but
            // reorder anyway so SetPreset always sees populated values.
            try { OpenWorldNetworkSync.SendOwnCustomConfigIfActive(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] CustomConfig push on activate failed: " + ex.Message);
            }
            try { OpenWorldNetworkSync.SendOwnConfigPresetIfNotVanilla(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] ConfigPreset push on activate failed: " + ex.Message);
            }
            // Install the SynchronizedObjectManager transpiler.  Defaults to
            // vanilla precision so it's a no-op until /openworld asks for the
            // wide range; we still gate the install itself on ModPresence so a
            // vanilla server never has a third-party transpiler in its IL.
            NetworkBoundsPatch.EnsurePatched();
        }

        public static void Deactivate()
        {
            if (!Active) return;
            Active = false;
            Debug.Log("[OWP] ModPresence: INACTIVE (vanilla server or disconnected).");

            // Leaving mid League Race: give the player their own preset back.
            try { MyPuckMod.UI.OWPKeybindManager.SetLeagueRacePresetOverride(false); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] ModPresence.Deactivate: League Race preset restore failed: " + ex.Message);
            }

            // Tear down any lingering open-world visuals on this client.
            // Without this, leaving an OWP server (which fired Enter and
            // spawned the sun + platforms) and joining a vanilla one could
            // leave the directional sun + scoreboard-off state bleeding into
            // the new session — bug report: r607 ponce → vanilla still had
            // the open-world shadows until the game restarted.
            var pab = PuckAttackBehaviour.Instance;
            if (pab != null)
            {
                try { pab.CleanupLocalOpenWorldVisuals(); }
                catch (System.Exception ex)
                {
                    Debug.LogWarning("[OWP] ModPresence.Deactivate: client visual cleanup failed: " + ex.Message);
                }
            }

            // Drop the cached admin-status flag so the next session starts
            // back at "not admin" until the new server says otherwise.  Host
            // re-Activate re-grants instantly via IsServer.
            OpenWorldNetworkSync.SetLocalAdmin(false);
            // Drop the cached own-record so the HUD doesn't show last
            // server's PB on the next (possibly different) server.  Each
            // server keeps its own records file — the new server will push
            // ours on connect via SyncToClientOnConnect.
            ClientPlayerRecords.Clear();
            // Same for the global leaderboard snapshot — leaders belong
            // to the server that produced them, so wipe on disconnect.
            ClientLeaderboard.Clear();

            // Wipe cached lobby snapshots + active-activity mask and
            // fire their change events so the lobby side panel +
            // queue-area prompt repaint empty.  Without this, the
            // last server's "Your lobby. 1/4 ready" prompt followed
            // the player onto the main-menu backdrop — RefreshQueuePrompt
            // only fires from these events (or queue-area presence
            // transitions, which don't fire when the local player
            // object is destroyed), so the ModPresence.Active check
            // I added never had a chance to evaluate.
            try { OpenWorldNetworkSync.ResetClientLobbyAndActivityState(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] ModPresence.Deactivate: lobby reset failed: " + ex.Message);
            }

            // Wipe client-side puck-lock tracking.  NetworkObjectIds
            // from the previous server don't survive to the next, and
            // a left-over locked id could land on an unrelated puck
            // post-reconnect (low risk given the ushort id space, but
            // worth a defensive clear).
            try { PuckPlayerCollisionLock.ResetClientState(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] ModPresence.Deactivate: puck-lock reset failed: " + ex.Message);
            }

            MinimapToggle.Restore();
            // Tear down the HUD overlay so the vanilla scoreboard's
            // PhaseLabel / TimeLabel are no longer overwritten on the
            // next server.  EndActivity() also re-resets to "Spawn" /
            // "--:--" briefly before Shutdown destroys the GameObject —
            // harmless, vanilla controller writes its own text on the
            // next Event_Everyone_OnGameStateChanged.
            UI.ActivityHud.Shutdown();
            WarmupPuckSuppressor.Disable();
            TimerPausePatch.Disable();
            VotingDisablePatch.Disable();
            ChatBypassPatch.Disable();
            DeveloperTagPatch.Disable();
            UnlimitedSpawnsPatch.Disable();
            OpenWorldSpawnPatch.Disable();
            TheatreAutoLook.Disable();
            // Clear chunk offsets and remove the codec patches so the local
            // encode/decode path is vanilla after disconnect.
            NetworkBoundsPatch.Disable();
        }
    }
}
