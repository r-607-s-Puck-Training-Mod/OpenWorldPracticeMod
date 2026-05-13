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

            PerPlayerPuckManager.Initialize();
            Net.WarmupPuckSuppressor.Enable();
            Net.TimerPausePatch.Enable();
            Net.ChatBypassPatch.Enable();
            Net.MinimapToggle.Enable();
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
            PerPlayerPuckManager.Shutdown();
            Net.WarmupPuckSuppressor.Disable();
            Net.TimerPausePatch.Disable();
            Net.ChatBypassPatch.Disable();
            Net.NetworkBoundsPatch.Disable();
            Net.NetworkSmoothingTweak.Restore();
            Net.AudioEnvironmentTweaks.Restore();
            Net.ArenaHider.RestoreAll();
            Net.OpenWorldNetworkSync.Shutdown();
            Net.MinimapToggle.Restore();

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
