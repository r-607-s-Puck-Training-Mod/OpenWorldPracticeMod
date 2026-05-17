using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Freezes the GameManager's per-second tick countdown by short-circuiting
    /// <c>GameManager.Server_Tick</c> itself — the method that decrements
    /// <c>GameState.Tick</c> by one every DOTween fire.  Each invocation
    /// becomes a no-op so the warmup/play timer stays at whatever value the
    /// game-mode last set it to.
    ///
    /// Patching the tick callback (vs. <c>Server_StartTicking</c> which kicks
    /// off the DOTween) matters on dedicated servers: there the ticking
    /// tween is started during boot, before our mod gets a chance to load,
    /// so a <c>Server_StartTicking</c>-only prefix never gets to run and the
    /// timer keeps draining.  Patching <c>Server_Tick</c> instead works
    /// regardless of when we install.
    ///
    /// Server-side only by virtue of the original method's own IsServer
    /// guard; the prefix runs on every peer but only has effect where
    /// the body would have run.
    /// </summary>
    public static class TimerPausePatch
    {
        private const string HARMONY_ID = "openworldpractice.timerpause";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var target = AccessTools.Method(typeof(GameManager), "Server_Tick");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] TimerPausePatch: GameManager.Server_Tick not found — timer will still tick.");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(TimerPausePatch), nameof(SkipPrefix));
                _harmony.Patch(target, prefix: prefix);

                // Belt-and-braces: if the tween is already running (dedicated
                // servers call Server_StartTicking on boot), kill it now so we
                // don't keep firing a no-op DOTween callback every second.
                // The Server_Tick patch alone is sufficient for correctness;
                // this just stops the dead loop.
                try
                {
                    if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                    {
                        var gm = NetworkBehaviourSingleton<GameManager>.Instance;
                        if (gm != null) gm.Server_StopTicking();
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] TimerPausePatch: could not stop existing tween: " + ex.Message);
                }

                _patched = true;
                Debug.Log("[OWP] TimerPausePatch: GameManager.Server_Tick neutralised.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] TimerPausePatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] TimerPausePatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // Harmony prefix — returning false prevents the original from running.
        // ReSharper disable once UnusedMember.Global
        public static bool SkipPrefix() => false;
    }
}
