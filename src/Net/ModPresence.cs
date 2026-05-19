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

            MinimapToggle.Enable();
            WarmupPuckSuppressor.Enable();
            TimerPausePatch.Enable();
            VotingDisablePatch.Enable();
            ChatBypassPatch.Enable();
            UnlimitedSpawnsPatch.Enable();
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

            MinimapToggle.Restore();
            WarmupPuckSuppressor.Disable();
            TimerPausePatch.Disable();
            VotingDisablePatch.Disable();
            ChatBypassPatch.Disable();
            UnlimitedSpawnsPatch.Disable();
            // Belt + braces: even if the IL patch lingers, force ActivePrecision
            // back to vanilla so the local encode/decode matches a vanilla
            // server's encode/decode if we just disconnected from a modded one.
            // Disable() then removes the patch entirely.
            NetworkBoundsPatch.Disable();
        }
    }
}
