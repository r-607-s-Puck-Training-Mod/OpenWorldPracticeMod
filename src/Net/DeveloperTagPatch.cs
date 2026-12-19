using System;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Client-side cosmetic: tags the mod developer's account with an orange
    /// "Developer" label in chat and on the scoreboard.
    ///
    /// B1692: chat still builds its "name: " prefix in the private
    /// <c>UIChat.GetChatMessagePrefix(ChatMessage)</c> (postfixed).  The
    /// scoreboard became a table whose username cell is written by
    /// <c>ScoreboardRows.UpdateUsernameCell(ScoreboardEntry, VisualElement)</c>;
    /// the entry carries only the display name, so the developer's row is
    /// matched by that name.  (Patching <c>UIScoreboard.GetEntry</c> instead
    /// would mean detouring a method that returns a large struct.)
    /// </summary>
    public static class DeveloperTagPatch
    {
        private const string HarmonyId = "openworldpractice.developertag";
        private const string DeveloperTag = " <color=#D39854>Developer</color>";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;
            try
            {
                _harmony = new Harmony(HarmonyId);

                var chatPrefix = AccessTools.Method(typeof(UIChat), "GetChatMessagePrefix", new[] { typeof(ChatMessage) });
                if (chatPrefix == null)
                    Debug.LogWarning("[OWP] DeveloperTagPatch: UIChat.GetChatMessagePrefix not found.");
                else
                    _harmony.Patch(chatPrefix, postfix: new HarmonyMethod(typeof(DeveloperTagPatch), nameof(ChatPrefixPostfix)));

                var usernameCell = AccessTools.Method(typeof(ScoreboardRows), "UpdateUsernameCell");
                if (usernameCell == null)
                    Debug.LogWarning("[OWP] DeveloperTagPatch: ScoreboardRows.UpdateUsernameCell not found.");
                else
                    _harmony.Patch(usernameCell, postfix: new HarmonyMethod(typeof(DeveloperTagPatch), nameof(UsernameCellPostfix)));

                _patched = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DeveloperTagPatch enable failed: " + ex.Message);
                Disable();
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] DeveloperTagPatch unpatch failed: " + ex.Message); }
            }
            _harmony = null;
            _patched = false;
        }

        // ReSharper disable once UnusedMember.Global
        public static void ChatPrefixPostfix(ChatMessage chatMessage, ref string __result)
        {
            if (string.IsNullOrEmpty(__result) || !chatMessage.SteamID.HasValue || !chatMessage.Username.HasValue) return;
            if (!IsDeveloper(chatMessage.SteamID.Value.ToString())) return;
            string username = chatMessage.Username.Value.ToString();
            if (string.IsNullOrEmpty(username) || __result.Contains(DeveloperTag)) return;
            int at = __result.IndexOf(username, StringComparison.Ordinal);
            if (at >= 0) __result = __result.Insert(at, DeveloperTag + " ");
        }

        // ReSharper disable once UnusedMember.Global
        public static void UsernameCellPostfix(VisualElement cell)
        {
            try
            {
                Label label = cell?.Q<Label>("UsernameLabel");
                if (label == null || string.IsNullOrEmpty(label.text) || label.text.Contains(DeveloperTag)) return;
                Player developer = FindDeveloper();
                if (developer == null || label.text != PlayerUtils.GetDisplayName(developer)) return;
                label.enableRichText = true;
                label.text += DeveloperTag;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DeveloperTagPatch scoreboard update failed: " + ex.Message);
            }
        }

        private static Player FindDeveloper() => GameApi.Players.GetPlayerBySteamId(Pucklympics.DeveloperSteamId);

        private static bool IsDeveloper(string steamId) =>
            string.Equals(steamId, Pucklympics.DeveloperSteamId, StringComparison.Ordinal);
    }
}
