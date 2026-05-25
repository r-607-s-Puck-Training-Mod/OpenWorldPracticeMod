using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Client-side reroute for typed <c>/owp_*</c> commands so they ride our
    /// CMM channel instead of round-tripping through <see cref="ChatManager"/>
    /// (which the server rate-limits at 3 tickets / 3 regen-per-sec — a
    /// player tapping ground-pass bindings exhausts that in under a second
    /// and triggers "Chat disabled for 3 seconds" toasts).  Hotkey binds
    /// already take this path directly via <c>OWPUI.TrySendChat</c>; this
    /// patch covers the case where the user types <c>/owp_*</c> into the
    /// chat box themselves.
    ///
    /// A previous version of this class also patched <c>Player.IsChatAvailable</c>
    /// to always return true server-side as a belt-and-suspenders safety net.
    /// That was removed: it defanged the rate limiter for ALL chat (not just
    /// our commands), letting players spam regular chat messages.  The
    /// CMM-reroute prong on its own is sufficient — every path our /owp_*
    /// commands take avoids ChatManager entirely.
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

                // Client-side reroute for typed /owp_* messages.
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

        // ── Prefix ─────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static bool ClientSendPrefix(string content)
        {
            if (string.IsNullOrEmpty(content)) return true;

            if (content.StartsWith("/owp_", StringComparison.OrdinalIgnoreCase)
                || IsModRoutedNonOwpCommand(content))
            {
                try { OpenWorldNetworkSync.SendCommandToServer(content); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch reroute failed: " + ex.Message); }
                return false; // skip the original — no chat RPC fires
            }
            return true;
        }

        // Mod commands that DON'T start with /owp_ but should still be
        // CMM-routed (so vanilla doesn't emit "Unknown command" / "Chat
        // timeout" for them).  Match on the head word so we don't catch
        // an unrelated message that happens to contain "target".
        private static bool IsModRoutedNonOwpCommand(string content)
        {
            int sp = content.IndexOf(' ');
            string head = sp > 0 ? content.Substring(0, sp) : content;
            switch (head.ToLowerInvariant())
            {
                case "/target":
                case "/targeteasy":
                case "/targethard":
                case "/targetstop":
                case "/darts":
                    return true;
                default:
                    return false;
            }
        }
    }
}
