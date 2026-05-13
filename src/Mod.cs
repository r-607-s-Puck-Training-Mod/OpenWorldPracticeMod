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
                Object.DontDestroyOnLoad(controllerObject);
                controllerObject.AddComponent<PuckAttackBehaviour>();
                controllerObject.AddComponent<UI.OWPUI>();
            }

            PerPlayerPuckManager.Initialize();
            Net.WarmupPuckSuppressor.Enable();
            Net.TimerPausePatch.Enable();
            Net.MinimapToggle.Enable();
            return true;
        }

        public bool OnDisable()
        {
            // Make sure any patches/audio tweaks are reverted before tearing down.
            PerPlayerPuckManager.Shutdown();
            Net.WarmupPuckSuppressor.Disable();
            Net.TimerPausePatch.Disable();
            Net.NetworkBoundsPatch.Disable();
            Net.NetworkSmoothingTweak.Restore();
            Net.AudioEnvironmentTweaks.Restore();
            Net.ArenaHider.RestoreAll();
            Net.OpenWorldNetworkSync.Shutdown();
            Net.MinimapToggle.Restore();

            if (controllerObject != null)
            {
                Object.Destroy(controllerObject);
                controllerObject = null;
            }

            Debug.Log("Open World Practice Mod Disabled");
            return true;
        }
    }
}
