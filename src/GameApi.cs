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
        private static readonly PropertyInfo GameInputBlockedProperty =
            typeof(UIState).GetProperty("IsGameInputBlocked");
        private static readonly PropertyInfo ClickClaimedProperty =
            typeof(UIState).GetProperty("IsClickClaimed");
        private static UIManager _uiManager;
        // B1692: stamina is a plain float set through a private SetStamina
        // (which raises PlayerBodyStaminaChanged); it used to be a
        // NetworkVariable<float>.  Both shapes are handled below.
        private static readonly FieldInfo StaminaVariableField =
            typeof(PlayerBody).GetField("stamina", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo SetStaminaMethod =
            typeof(PlayerBody).GetMethod("SetStamina", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(float) }, null);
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

        /// <summary>
        /// Publishes a UIState that frees the cursor and blocks game input, the
        /// same state a vanilla capturing window produces. B1692 split input
        /// gating: PlayerInput's movement/action handlers check
        /// IsGameInputBlocked, and only mouse look also honours IsMouseRequired.
        /// UIState's properties are init-only, so they're set on a boxed copy.
        /// </summary>
        internal static void SetInputCapturedState(bool clickClaimed)
        {
            if (MouseRequiredProperty == null || !MouseRequiredProperty.CanWrite)
                throw new MissingMemberException(typeof(UIState).FullName, "IsMouseRequired");

            object state = default(UIState);
            MouseRequiredProperty.SetValue(state, true, null);
            if (GameInputBlockedProperty != null && GameInputBlockedProperty.CanWrite)
                GameInputBlockedProperty.SetValue(state, true, null);
            if (ClickClaimedProperty != null && ClickClaimedProperty.CanWrite)
                ClickClaimedProperty.SetValue(state, clickClaimed, null);
            GlobalStateManager.UIState = (UIState)state;
        }

        /// <summary>
        /// The game's UI Toolkit root. B1692 renders UI through a PanelRenderer
        /// owned by UIManager rather than a UIDocument, so this is where mod UI
        /// must attach. Null until UIManager.OnUIReload has run.
        /// </summary>
        internal static UnityEngine.UIElements.VisualElement UIRoot
        {
            get
            {
                if (_uiManager == null)
                    _uiManager = UnityEngine.Object.FindAnyObjectByType<UIManager>(FindObjectsInactive.Include);
                return _uiManager != null ? _uiManager.RootVisualElement : null;
            }
        }

        private static readonly FieldInfo StickShaftPidField =
            typeof(Stick).GetField("shaftHandlePIDController", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo StickBladePidField =
            typeof(Stick).GetField("bladeHandlePIDController", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// Server-side teleport of a player body AND its stick.  B1692 removed
        /// PlayerBody.Server_Teleport / Stick.Server_Teleport; this does what they
        /// did: move transform + rigidbody, zero both velocities, and move the
        /// stick with the body, resetting its handle PID controllers.  Without the
        /// stick half, the stick's PID drive yanks it across the whole distance on
        /// the next physics step.
        /// </summary>
        internal static void TeleportPlayerBody(PlayerBody body, Vector3 position, Quaternion rotation)
        {
            if (body == null)
                return;

            body.transform.SetPositionAndRotation(position, rotation);
            Rigidbody rigidbody = body.Rigidbody;
            if (rigidbody != null)
            {
                rigidbody.position = position;
                rigidbody.rotation = rotation;
                rigidbody.linearVelocity = Vector3.zero;
                rigidbody.angularVelocity = Vector3.zero;
            }

            Stick stick = body.Stick;
            if (stick == null || stick.Rigidbody == null)
                return;
            stick.Rigidbody.position = position;
            stick.Rigidbody.rotation = rotation;
            stick.Rigidbody.linearVelocity = Vector3.zero;
            stick.Rigidbody.angularVelocity = Vector3.zero;
            try
            {
                (StickShaftPidField?.GetValue(stick) as Vector3PIDController)?.Reset();
                (StickBladePidField?.GetValue(stick) as Vector3PIDController)?.Reset();
            }
            catch { /* best effort: a stale PID only costs one frame of pull */ }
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
            SetStamina(body, GetStamina(body) + amount);
        }

        internal static float GetStamina(PlayerBody body)
        {
            if (body == null)
                return 0f;
            if (SetStaminaMethod != null)
                return body.Stamina;
            return ReadStaminaVariable(body, out _);
        }

        internal static void SetStamina(PlayerBody body, float value)
        {
            if (body == null)
                return;
            if (SetStaminaMethod != null)
            {
                SetStaminaMethod.Invoke(body, new object[] { value });
                return;
            }
            ReadStaminaVariable(body, out PropertyInfo valueProperty);
            valueProperty.SetValue(StaminaVariableField.GetValue(body), value, null);
        }

        // Pre-B1692 fallback: stamina was a NetworkVariable<float>.
        private static float ReadStaminaVariable(PlayerBody body, out PropertyInfo valueProperty)
        {
            if (StaminaVariableField == null)
                throw new MissingFieldException(typeof(PlayerBody).FullName, "stamina");
            object staminaVariable = StaminaVariableField.GetValue(body);
            if (staminaVariable == null)
                throw new InvalidOperationException("PlayerBody stamina is unavailable.");
            if (staminaVariable is float)
                throw new MissingMethodException(typeof(PlayerBody).FullName, "SetStamina");
            valueProperty = staminaVariable.GetType().GetProperty("Value");
            if (valueProperty == null || !valueProperty.CanRead || !valueProperty.CanWrite)
                throw new MissingMemberException(staminaVariable.GetType().FullName, "Value");
            return (float)valueProperty.GetValue(staminaVariable, null);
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

        /// <summary>
        /// Stand-in for the old <c>MonoBehaviourSingleton&lt;PlayerManager&gt;.Instance</c>
        /// lookups (the singleton's instance is private since B1572). Backed by the
        /// game's own static <see cref="PlayerRegistry"/> (B1692), which every Player
        /// joins in OnNetworkPostSpawn on server and clients alike, so lookups are a
        /// list walk rather than a scene-wide FindObjectsByType per call. Replay
        /// players are excluded, matching the old PlayerManager defaults.
        /// </summary>
        internal sealed class PlayerDirectory
        {
            /// <summary>A copy, so callers may despawn/modify players while iterating.</summary>
            internal List<Player> GetPlayers()
            {
                return new List<Player>(PlayerRegistry.GetPlayers());
            }

            internal Player GetPlayerByClientId(ulong clientId)
            {
                return PlayerRegistry.GetPlayerByClientId(clientId);
            }

            internal Player GetLocalPlayer()
            {
                var local = PlayerRegistry.LocalPlayer;
                if (local != null) return local;
                NetworkManager networkManager = NetworkManager.Singleton;
                return networkManager == null ? null : GetPlayerByClientId(networkManager.LocalClientId);
            }

            internal Player GetPlayerBySteamId(string steamId)
            {
                if (string.IsNullOrEmpty(steamId))
                    return null;
                return PlayerRegistry.GetPlayerBySteamId(steamId);
            }
        }
    }
}
