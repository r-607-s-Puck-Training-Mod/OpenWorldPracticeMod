using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Two-pronged fix for the "Chat disabled for 3 seconds" toasts that fire
    /// when the player triggers chat-bound actions faster than the server's
    /// 3-ticket bucket can refill:
    ///
    ///   1. Client-side prefix on <c>ChatManager.Client_SendChatMessage</c>
    ///      reroutes typed <c>/owp_*</c> commands through our CMM channel so
    ///      they never round-trip via ChatManager at all.
    ///
    ///   2. Server-side prefix on <c>Player.get_IsChatAvailable</c> forces
    ///      the getter to always return true while the mod is active.  That
    ///      neutralises the rate limiter for ALL chat (practice servers
    ///      don't need anti-spam), so any path we missed in (1) still won't
    ///      produce a chat-disabled toast.
    ///
    /// Both are reverted on <see cref="Disable"/>.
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

                // (1) Client-side reroute for typed /owp_* messages.
                var clientSend = AccessTools.Method(typeof(ChatManager), "Client_SendChatMessage",
                    new Type[] { typeof(string), typeof(bool), typeof(bool) });
                if (clientSend != null)
                {
                    var prefix = new HarmonyMethod(typeof(ChatBypassPatch), nameof(ClientSendPrefix));
                    _harmony.Patch(clientSend, prefix: prefix);
                    Debug.Log("[OWP] ChatBypassPatch: ChatManager.Client_SendChatMessage patched.");
                }
                else
                {
                    Debug.LogWarning("[OWP] ChatBypassPatch: ChatManager.Client_SendChatMessage not found.");
                }

                // (2) Server-side rate-limit removal.  PropertyGetter resolves
                // the compiler-generated <c>get_IsChatAvailable</c> for us.
                var isChatAvailableGetter = AccessTools.PropertyGetter(typeof(Player), "IsChatAvailable");
                if (isChatAvailableGetter != null)
                {
                    var prefix = new HarmonyMethod(typeof(ChatBypassPatch), nameof(IsChatAvailablePrefix));
                    _harmony.Patch(isChatAvailableGetter, prefix: prefix);
                    Debug.Log("[OWP] ChatBypassPatch: Player.IsChatAvailable forced true.");
                }
                else
                {
                    Debug.LogWarning("[OWP] ChatBypassPatch: Player.IsChatAvailable getter not found — chat rate limit may still fire.");
                }

                _patched = true;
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

        // ── Prefixes ───────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static bool ClientSendPrefix(string content)
        {
            if (string.IsNullOrEmpty(content)) return true;

            if (content.StartsWith("/owp_", StringComparison.OrdinalIgnoreCase))
            {
                try { OpenWorldNetworkSync.SendCommandToServer(content); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch reroute failed: " + ex.Message); }
                return false; // skip the original — no chat RPC fires
            }
            return true;
        }

        // ReSharper disable once UnusedMember.Global
        public static bool IsChatAvailablePrefix(ref bool __result)
        {
            __result = true;
            return false; // skip the original getter
        }
    }
}
