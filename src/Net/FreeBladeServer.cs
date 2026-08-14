using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Server half of free blade. Without this the feature does nothing at all.
    ///
    /// WHY THE CLIENT-ONLY VERSION NEVER WORKED
    ///
    /// FreeBlade widens PlayerInput.minimumBladeAngle / maximumBladeAngle on the LOCAL
    /// client, on the stated reasoning that "Stick reads ServerValue * bladeAngleStep with NO
    /// re-clamp". That is false. Decompiled from B1231, PlayerInput.Server_BladeAngleInputRpc
    /// ends with:
    ///
    ///     BladeAngleInput.ServerValue = (sbyte)Mathf.Clamp(
    ///         value, this.minimumBladeAngle, this.maximumBladeAngle);
    ///
    /// The clamp is applied AGAIN on the server, against the SERVER's copy of those two
    /// fields, which is vanilla -4/+4. So the client widens its own bounds, sends +/-127, and
    /// the server clamps it straight back to +/-4 before Stick ever reads it. The toggle
    /// flipped, the UI said ON, and the blade never moved past vanilla.
    ///
    /// The fix is for the server to widen the bounds for players who asked for it. That makes
    /// free blade a server-acknowledged per-player state rather than a local illusion, which
    /// is also what CompetitiveAdjustments does.
    ///
    /// Bounds are restored on toggle-off and on disconnect, and the original values are
    /// captured per player before the first change, so nothing leaks onto a player who never
    /// asked or outlives the session.
    /// </summary>
    internal static class FreeBladeServer
    {
        private const int VANILLA_MIN = -4;
        private const int VANILLA_MAX = 4;
        private const int FREE_MIN = -127;
        private const int FREE_MAX = 127;

        /// <summary>Client to server request, routed over the existing OWPMOD/Cmd channel.</summary>
        public const string Command = "/owp_freeblade_srv";

        // clientId -> the bounds that player had before we touched them.
        private static readonly Dictionary<ulong, (int min, int max)> _saved =
            new Dictionary<ulong, (int min, int max)>();

        private static readonly AccessTools.FieldRef<PlayerInput, int> _minRef =
            SafeRef("minimumBladeAngle");
        private static readonly AccessTools.FieldRef<PlayerInput, int> _maxRef =
            SafeRef("maximumBladeAngle");

        private static AccessTools.FieldRef<PlayerInput, int> SafeRef(string field)
        {
            try { return AccessTools.FieldRefAccess<PlayerInput, int>(field); }
            catch (Exception ex)
            {
                Debug.LogWarning($"[OWP] FreeBladeServer could not bind PlayerInput.{field}: {ex.Message}. "
                                 + "Free blade will not work on this build.");
                return null;
            }
        }

        /// <summary>Apply or clear the widened clamp for one client. Server only.</summary>
        public static void SetForClient(ulong clientId, bool free)
        {
            if (!NetworkRoles.IsServer) return;
            if (_minRef == null || _maxRef == null) return;

            var pi = InputFor(clientId);
            if (pi == null)
            {
                // The body may not have spawned yet. Remember the intent so the respawn
                // sweep can apply it, rather than dropping the request silently.
                if (free) _pending.Add(clientId);
                else _pending.Remove(clientId);
                return;
            }

            try
            {
                if (free)
                {
                    if (!_saved.ContainsKey(clientId))
                        _saved[clientId] = (_minRef(pi), _maxRef(pi));
                    _minRef(pi) = FREE_MIN;
                    _maxRef(pi) = FREE_MAX;
                    _pending.Add(clientId);
                }
                else
                {
                    if (_saved.TryGetValue(clientId, out var v))
                    {
                        _minRef(pi) = v.min;
                        _maxRef(pi) = v.max;
                        _saved.Remove(clientId);
                    }
                    else
                    {
                        _minRef(pi) = VANILLA_MIN;
                        _maxRef(pi) = VANILLA_MAX;
                    }
                    _pending.Remove(clientId);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] FreeBladeServer.SetForClient failed: " + ex.Message);
            }
        }

        // Clients who want free blade. Re-applied after respawn, because a fresh PlayerInput
        // comes back with vanilla bounds.
        private static readonly HashSet<ulong> _pending = new HashSet<ulong>();

        /// <summary>
        /// Re-apply for everyone who asked. Cheap enough to call on a slow tick: a respawn
        /// hands out a new PlayerInput with vanilla bounds, and nothing else tells us.
        /// </summary>
        public static void TickReapply()
        {
            if (!NetworkRoles.IsServer || _pending.Count == 0) return;
            if (_minRef == null || _maxRef == null) return;

            foreach (var clientId in _pending)
            {
                var pi = InputFor(clientId);
                if (pi == null) continue;
                try
                {
                    if (_maxRef(pi) == FREE_MAX) continue;   // already widened
                    if (!_saved.ContainsKey(clientId))
                        _saved[clientId] = (_minRef(pi), _maxRef(pi));
                    _minRef(pi) = FREE_MIN;
                    _maxRef(pi) = FREE_MAX;
                }
                catch { }
            }
        }

        /// <summary>Client ids are recycled, so drop everything we know about a leaver.</summary>
        public static void ForgetClient(ulong clientId)
        {
            try
            {
                SetForClient(clientId, false);
                _pending.Remove(clientId);
                _saved.Remove(clientId);
            }
            catch { }
        }

        private static PlayerInput InputFor(ulong clientId)
        {
            try
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                if (pm == null) return null;
                var players = pm.GetPlayers();
                if (players == null) return null;
                foreach (var p in players)
                {
                    if (p == null || p.OwnerClientId != clientId) continue;
                    return p.PlayerInput;
                }
            }
            catch { }
            return null;
        }
    }
}
