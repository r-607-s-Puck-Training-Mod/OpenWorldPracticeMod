using System;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Blocks game-start and warmup votes on the server side so an open-world
    /// practice session can't be hijacked into a real match by anyone typing
    /// <c>/vs</c> or <c>/vw</c>.  Kick / forfeit votes are intentionally left
    /// alone — they're moderation tools, not game-start paths.
    ///
    /// Targets <c>VoteManager.Server_AddVote</c> (Puck b897 vote rewrite — the
    /// previous <c>Server_CreateVote(VoteType, …)</c> entry point and the
    /// <c>VoteType</c> enum were removed).  Vote types are now identified by
    /// string name; the stock vote names <c>"start"</c> and <c>"warmup"</c>
    /// are the ones we block here.
    ///
    /// Always-on (no config flag) and gated through ModPresence like the rest
    /// of this mod's patches, so vanilla servers are untouched.
    /// </summary>
    public static class VotingDisablePatch
    {
        private const string HARMONY_ID = "openworldpractice.votingdisable";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var target = AccessTools.Method(typeof(VoteManager), "Server_AddVote");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] VotingDisablePatch: VoteManager.Server_AddVote not found — /vs and /vw will still work.");
                    return;
                }

                var prefix = new HarmonyMethod(typeof(VotingDisablePatch), nameof(SkipPrefix));
                _harmony.Patch(target, prefix: prefix);

                _patched = true;
                Debug.Log("[OWP] VotingDisablePatch: /vs and /vw votes will be blocked server-side.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] VotingDisablePatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] VotingDisablePatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // Harmony prefix.  Returning false skips the original so the vote is
        // never created.  Returning true lets it through (kick / forfeit /
        // anything not in our blocklist).
        //
        // Param names match the upstream Server_AddVote signature so Harmony
        // binds them by name even if the parameter order shifts in a future
        // build:
        //   Server_AddVote(string name, string title, string description,
        //                  PlayerTeam[] teams, float timeout, string steamId,
        //                  int requiredVotes, object data = null)
        // ReSharper disable once UnusedMember.Global
        public static bool SkipPrefix(string name, string steamId)
        {
            try
            {
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                    return true;

                // Vote names are case-sensitive in the new API and the stock
                // ones are lowercase ("start", "warmup", "kick", "forfeit").
                // Compare case-insensitively for robustness against any
                // future mixed-case caller.
                if (!string.Equals(name, "start",  StringComparison.OrdinalIgnoreCase)
                 && !string.Equals(name, "warmup", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Resolve the requester (so we can DM them a status line back).
                // steamId can be missing for system-triggered votes; in that
                // case we skip the chat ping and just silently block.
                ulong clientId = 0UL;
                try
                {
                    if (!string.IsNullOrEmpty(steamId))
                    {
                        var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                        var p = pm != null ? pm.GetPlayerBySteamId(new FixedString32Bytes(steamId)) : null;
                        if (p != null && p.NetworkObject != null)
                            clientId = p.NetworkObject.OwnerClientId;
                    }
                }
                catch { }

                if (clientId != 0UL)
                {
                    try
                    {
                        var chat = NetworkBehaviourSingleton<ChatManager>.Instance;
                        if (chat != null)
                        {
                            // Puck b897: Server_SendChatMessageToClients was renamed
                            // to Server_SendChatMessage with a required `color`
                            // arg between content and clientIds.  Use ERROR_COLOR
                            // (#e74c3c) — the inner <color=#FF6666> wrap on the
                            // message visually wins inside the span, but the
                            // outer color covers any glyph the inner wrap might
                            // miss (and avoids relying on WrapInColor handling
                            // a null arg gracefully).
                            chat.Server_SendChatMessage(
                                "<size=70%><color=#FF6666>Game-start voting is disabled on this practice server.</color></size>",
                                "#e74c3c", new ulong[] { clientId });
                        }
                    }
                    catch { }
                }

                Debug.Log("[OWP] VotingDisablePatch: blocked '" + name + "' vote.");
                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] VotingDisablePatch prefix error: " + ex.Message);
                return true;
            }
        }
    }
}
