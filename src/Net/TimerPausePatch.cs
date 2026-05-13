using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Freezes the GameManager's per-second tick countdown by short-circuiting
    /// <c>GameManager.Server_StartTicking</c> — the DOTween that drives
    /// <c>Server_Tick</c> never starts, so warmup/play timers stay at whatever
    /// value the game-mode last set them to.  That's exactly the "practice
    /// mode shouldn't time out" behaviour we want on server boot.
    ///
    /// Server-side only by virtue of the original method's own IsServer guard;
    /// the prefix runs on every peer but only has effect where Server_Tick
    /// would have run.  On disable the patch is removed and ticking resumes.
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

                var target = AccessTools.Method(typeof(GameManager), "Server_StartTicking");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] TimerPausePatch: GameManager.Server_StartTicking not found — timer will still tick.");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(TimerPausePatch), nameof(SkipPrefix));
                _harmony.Patch(target, prefix: prefix);

                _patched = true;
                Debug.Log("[OWP] TimerPausePatch: server timer tick suppressed.");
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
