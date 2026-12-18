using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod
{
    internal static class GameApi
    {
        internal static readonly PlayerDirectory Players = new PlayerDirectory();
        private static readonly PropertyInfo MouseRequiredProperty =
            typeof(UIState).GetProperty("IsMouseRequired");
        private static readonly FieldInfo StaminaVariableField =
            typeof(PlayerBody).GetField("stamina", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo ScoreboardTurnOn =
            typeof(Scoreboard).GetMethod("TurnOn", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo ScoreboardTurnOff =
            typeof(Scoreboard).GetMethod("TurnOff", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo ChatManagerSend =
            typeof(ChatManager).GetMethod("Client_SendChatMessage", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static T Find<T>() where T : UnityEngine.Object
        {
            return UnityEngine.Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);
        }

        internal static Puck SpawnPuck(Vector3 position, Quaternion rotation, bool isReplay)
        {
            Puck spawnedPuck = null;
            EventManager.Trigger(new PuckSpawnRequested(position, rotation, isReplay, puck => spawnedPuck = puck));
            return spawnedPuck;
        }

        internal static void DespawnPuck(Puck puck)
        {
            if (puck != null)
                EventManager.Trigger(new PuckDespawnRequested(puck));
        }

        internal static Puck[] GetPucks()
        {
            return UnityEngine.Object.FindObjectsByType<Puck>(FindObjectsSortMode.None);
        }

        internal static void SetMouseRequired(bool required)
        {
            if (MouseRequiredProperty == null || !MouseRequiredProperty.CanWrite)
                throw new MissingMemberException(typeof(UIState).FullName, "IsMouseRequired");

            object state = GlobalStateManager.UIState;
            MouseRequiredProperty.SetValue(state, required, null);
            GlobalStateManager.UIState = (UIState)state;
        }

        internal static void TeleportPlayerBody(PlayerBody body, Vector3 position, Quaternion rotation)
        {
            if (body == null)
                return;

            Rigidbody rigidbody = body.Rigidbody;
            if (rigidbody != null)
            {
                rigidbody.position = position;
                rigidbody.rotation = rotation;
                rigidbody.linearVelocity = Vector3.zero;
                rigidbody.angularVelocity = Vector3.zero;
                return;
            }

            body.transform.SetPositionAndRotation(position, rotation);
        }

        internal static PlayerBody GetPlayerBody(Movement movement)
        {
            if (movement == null)
                return null;

            PlayerBody body = movement.GetComponent<PlayerBody>();
            if (body == null)
                body = movement.GetComponentInParent<PlayerBody>();
            if (body == null)
                body = movement.GetComponentInChildren<PlayerBody>();
            return body;
        }

        internal static void AddStamina(PlayerBody body, float amount)
        {
            if (body == null)
                return;
            if (StaminaVariableField == null)
                throw new MissingFieldException(typeof(PlayerBody).FullName, "stamina");

            object staminaVariable = StaminaVariableField.GetValue(body);
            if (staminaVariable == null)
                throw new InvalidOperationException("PlayerBody stamina network variable is unavailable.");

            PropertyInfo valueProperty = staminaVariable.GetType().GetProperty("Value");
            if (valueProperty == null || !valueProperty.CanRead || !valueProperty.CanWrite)
                throw new MissingMemberException(staminaVariable.GetType().FullName, "Value");

            float stamina = (float)valueProperty.GetValue(staminaVariable, null);
            valueProperty.SetValue(staminaVariable, stamina + amount, null);
        }

        internal static void SetScoreboardVisible(Scoreboard scoreboard, bool visible)
        {
            if (scoreboard == null)
                return;

            MethodInfo method = visible ? ScoreboardTurnOn : ScoreboardTurnOff;
            if (method == null)
                throw new MissingMethodException(typeof(Scoreboard).FullName, visible ? "TurnOn" : "TurnOff");

            method.Invoke(scoreboard, null);
        }

        internal static void SendChatMessage(string content)
        {
            ChatManager chatManager = Find<ChatManager>();
            if (chatManager == null)
                return;
            if (ChatManagerSend == null)
                throw new MissingMethodException(typeof(ChatManager).FullName, "Client_SendChatMessage");

            ChatManagerSend.Invoke(chatManager, new object[] { content, false, false });
        }

        internal sealed class PlayerDirectory
        {
            internal List<Player> GetPlayers()
            {
                return new List<Player>(UnityEngine.Object.FindObjectsByType<Player>(FindObjectsSortMode.None));
            }

            internal Player GetPlayerByClientId(ulong clientId)
            {
                foreach (Player player in GetPlayers())
                {
                    if (player != null && player.OwnerClientId == clientId)
                        return player;
                }

                return null;
            }

            internal Player GetLocalPlayer()
            {
                NetworkManager networkManager = NetworkManager.Singleton;
                return networkManager == null ? null : GetPlayerByClientId(networkManager.LocalClientId);
            }

            internal Player GetPlayerBySteamId(string steamId)
            {
                if (string.IsNullOrEmpty(steamId))
                    return null;

                foreach (Player player in GetPlayers())
                {
                    if (player != null && string.Equals(player.SteamId, steamId, System.StringComparison.Ordinal))
                        return player;
                }

                return null;
            }
        }
    }
}
