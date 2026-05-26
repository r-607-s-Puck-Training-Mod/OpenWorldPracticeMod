using System;
using UnityEngine;

namespace MyPuckMod
{
    public class Class1 : IPuckPlugin
    {
        private static GameObject controllerObject;

        public bool OnEnable()
        {
            Debug.Log("Open World Practice Mod Enabled");

            if (controllerObject == null)
            {
                controllerObject = new GameObject("PuckAttackController");
                UnityEngine.Object.DontDestroyOnLoad(controllerObject);
                controllerObject.AddComponent<PuckAttackBehaviour>();
                controllerObject.AddComponent<UI.OWPUI>();
            }

            PerPlayerConfigManager.Initialize();
            Net.PlayerRecords.Initialize();

            // Apply WarmupPuckSuppressor immediately on mod-load — earlier
            // than ModPresence.Activate (which only fires after the
            // NetworkManager is up and Update() has polled it).  Workshop-
            // loaded mods initialize slightly later than Plugins-folder ones,
            // and on a dedicated server the warmup phase can fire BEFORE the
            // poll-based activation lands the patch, leaving warmup pucks
            // un-suppressed.  Patching here makes the install race-free.
            // The patch only affects server-side method calls; clients that
            // load the mod but join vanilla servers see no behavior change.
            Net.WarmupPuckSuppressor.Enable();

            // Per-player config preset patches.  Same install-on-load
            // reasoning as the warmup suppressor: install before any
            // PlayerBody / Stick / Puck spawn so the first body to come
            // up already gets its owner's preset applied.  All hooks
            // early-return on non-server peers and on Vanilla preset, so
            // installing on every host is a no-op for vanilla play.
            Net.PlayerConfigPatches.Enable();

            // Other client-side patches (minimap hide, timer pause, chat
            // bypass, etc.) are still routed through Net.ModPresence — they
            // flip ON when we're the server or a connected server says it's
            // modded via CMM Hello, and OFF on disconnect or against a
            // vanilla server.  Only the warmup suppressor needs early-install.
            return true;
        }

        public bool OnDisable()
        {
            // Phase 1 — tear down the open world geometry BEFORE we revert the
            // network precision.  If the platforms stay around while precision
            // flips back to vanilla, in-flight position syncs encode against
            // the wrong grid and remote players see jitter / teleport pops.
            if (controllerObject != null)
            {
                var pab = controllerObject.GetComponent<PuckAttackBehaviour>();
                if (pab != null)
                {
                    try { pab.TeardownOpenWorldInstance(); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] Teardown failed: " + ex.Message); }
                }
            }

            // Phase 2 — revert all the patches and helpers.  Order matters:
            // NetworkBoundsPatch.Disable last among the patches so the
            // precision restore happens after the open world is gone.
            //
            // Before unpatching, force-restore every live avatar to its
            // snapshotted prefab values.  Without this, bodies / sticks /
            // movements would freeze at preset values until next respawn:
            // the FixedUpdate prefixes that would normally restore on
            // Vanilla stop firing the moment they're unpatched.
            try { Net.PlayerConfigPatches.RestoreAllLiveAvatars(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] RestoreAllLiveAvatars failed: " + ex.Message); }
            Net.PlayerConfigPatches.Disable();
            PerPlayerConfigManager.Shutdown();
            Net.PlayerRecords.Shutdown();
            // ModPresence.Deactivate covers MinimapToggle / WarmupPuckSuppressor /
            // TimerPausePatch / ChatBypassPatch — those four don't need to be
            // unwound again below.  Done before the rest so client-side state
            // is restored before any networking shutdown.
            Net.ModPresence.Deactivate();
            Net.NetworkBoundsPatch.Disable();
            Net.AudioEnvironmentTweaks.Restore();
            Net.ArenaHider.RestoreAll();
            Net.OpenWorldNetworkSync.Shutdown();

            if (controllerObject != null)
            {
                UnityEngine.Object.Destroy(controllerObject);
                controllerObject = null;
            }

            Debug.Log("Open World Practice Mod Disabled");
            return true;
        }
    }
}
