using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Blocks <c>VoteType.Start</c> and <c>VoteType.Warmup</c> votes on the
    /// server side so an open-world practice session can't be hijacked into a
    /// real match by anyone typing <c>/vs</c> or <c>/vw</c>.  <c>VoteType.Kick</c>
    /// is intentionally left alone — it's a moderation tool, not a game-start
    /// path (see VoteManagerController.cs:36-61 in the decompile).
    ///
    /// Mirrors MaxPractice's <c>VoteManager_Server_CreateVote_Patch</c> but
    /// always-on (no config flag) and gated through ModPresence like the rest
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

                var target = AccessTools.Method(typeof(VoteManager), "Server_CreateVote");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] VotingDisablePatch: VoteManager.Server_CreateVote not found — /vs and /vw will still work.");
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
        // never created.  Returning true lets it through (kick votes, or any
        // call originating off the server — VoteManager itself guards on
        // IsServer for the rest).
        // ReSharper disable once UnusedMember.Global
        public static bool SkipPrefix(VoteType voteType, Player startedBy)
        {
            try
            {
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                    return true;

                if (voteType != VoteType.Start && voteType != VoteType.Warmup)
                    return true;

                ulong clientId = 0UL;
                try
                {
                    if (startedBy != null && startedBy.NetworkObject != null)
                        clientId = startedBy.NetworkObject.OwnerClientId;
                }
                catch { }

                if (clientId != 0UL)
                {
                    try
                    {
                        var chat = NetworkBehaviourSingleton<ChatManager>.Instance;
                        if (chat != null)
                        {
                            chat.Server_SendChatMessageToClients(
                                "<size=70%><color=#FF6666>Game-start voting is disabled on this practice server.</color></size>",
                                new ulong[] { clientId });
                        }
                    }
                    catch { }
                }

                Debug.Log($"[OWP] VotingDisablePatch: blocked {voteType} vote.");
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
