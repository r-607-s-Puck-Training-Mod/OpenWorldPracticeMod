using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Reroute typed <c>/owp_*</c> chat messages through our CMM command
    /// channel before they ever reach <c>ChatManager.Client_SendChatMessageRpc</c>.
    ///
    /// Why: the server-side rate limiter ("Chat disabled for 3 seconds") fires
    /// on the chat path regardless of payload, and the puck-bind commands
    /// don't need to ride the chat bus.  The keybind sender (OWPUI) already
    /// bypasses chat — this prefix covers the case where the user TYPES the
    /// command into the chat box and still expects it to run.
    ///
    /// Implemented as a prefix on the public client-side
    /// <c>Client_SendChatMessage(string, bool, bool)</c> wrapper — that's the
    /// last point the call is still local before the RPC marshals.  We swallow
    /// the call (returning false from the prefix skips the original) so the
    /// chat RPC is never sent, no ticket is consumed, and no chat-disabled
    /// toast comes back.
    /// </summary>
    public static class ChatBypassPatch
    {
        private const string HARMONY_ID = "openworldpractice.chatbypass";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var target = AccessTools.Method(typeof(ChatManager), "Client_SendChatMessage",
                    new Type[] { typeof(string), typeof(bool), typeof(bool) });
                if (target == null)
                {
                    Debug.LogWarning("[OWP] ChatBypassPatch: ChatManager.Client_SendChatMessage not found — typed /owp_* will still hit chat rate limit.");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(ChatBypassPatch), nameof(InterceptPrefix));
                _harmony.Patch(target, prefix: prefix);
                _patched = true;
                Debug.Log("[OWP] ChatBypassPatch: typed /owp_* commands now reroute via CMM.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChatBypassPatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // ReSharper disable once UnusedMember.Global
        public static bool InterceptPrefix(string content)
        {
            if (string.IsNullOrEmpty(content)) return true;

            if (content.StartsWith("/owp_", StringComparison.OrdinalIgnoreCase))
            {
                try { OpenWorldNetworkSync.SendCommandToServer(content); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch reroute failed: " + ex.Message); }
                return false; // skip the original — no chat RPC fires
            }

            return true; // let normal chat flow through unchanged
        }
    }
}
