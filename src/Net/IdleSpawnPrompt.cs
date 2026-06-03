using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Server-side idle-puck nudge.  Tracks when each connected client last
    /// interacted with a puck (any stick→puck contact, stamped from
    /// <see cref="StickPuckContactModifier"/>, or an /owp_spawn).  If a
    /// player goes more than <see cref="IdleThresholdSec"/> seconds without
    /// touching a puck while NOT in a running activity, the server pushes
    /// them a one-shot "press [spawn key] to spawn a puck" prompt (client-
    /// side it carries a "don't show again" opt-out checkbox).
    ///
    /// One prompt per idle period: once shown it doesn't re-fire until the
    /// player touches / spawns a puck again (which re-arms it via
    /// <see cref="NoteTouch"/>).  Server-only; the CLIENT decides whether to
    /// actually display it (honouring the player's local opt-out), so there's
    /// no server-side opt-out state to keep — an opted-out client simply
    /// ignores the cheap, infrequent push.
    /// </summary>
    public static class IdleSpawnPrompt
    {
        // Seconds without a puck touch before the nudge fires.
        public const float IdleThresholdSec = 10f;
        // How often the server scans the roster.  The nudge only needs ~1s
        // granularity and the scan walks every player, so keep it off the
        // per-frame path.
        private const float ScanIntervalSec = 1f;
        // Display window handed to the client (seconds the prompt stays up
        // before auto-hiding).  It re-shows next idle period, so this is just
        // how long a single nudge lingers.
        private const float PromptDisplaySec = 10f;

        // clientId → Time.time of last puck interaction.
        private static readonly Dictionary<ulong, float> _lastTouchAbs = new Dictionary<ulong, float>();
        // clientIds already nudged in their CURRENT idle period (cleared by
        // NoteTouch when they interact again).
        private static readonly HashSet<ulong> _promptedThisIdle = new HashSet<ulong>();
        private static float _nextScanAbs;

        /// <summary>
        /// Mark that <paramref name="clientId"/> just interacted with a puck
        /// (stick contact or spawn) — resets their idle timer and re-arms the
        /// prompt for the next idle period.  Cheap; safe to call from the
        /// per-contact hot path.
        /// </summary>
        public static void NoteTouch(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            _lastTouchAbs[clientId] = Time.time;
            _promptedThisIdle.Remove(clientId);
        }

        public static void OnClientDisconnect(ulong clientId)
        {
            _lastTouchAbs.Remove(clientId);
            _promptedThisIdle.Remove(clientId);
        }

        public static void Reset()
        {
            _lastTouchAbs.Clear();
            _promptedThisIdle.Clear();
            _nextScanAbs = 0f;
        }

        public static void TickServer()
        {
            if (!NetworkRoles.IsServer) return;
            // Only nudge while the open world is actually up — "press X to
            // spawn a puck" is meaningless in the vanilla rink, and the spawn
            // it points at is an open-world feature.
            if (!OpenWorldNetworkSync.ServerOpenWorldActive) return;
            float now = Time.time;
            if (now < _nextScanAbs) return;
            _nextScanAbs = now + ScanIntervalSec;

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;

            // Defensive: the per-frame server tick must never throw past this
            // point (it would break the rest of PuckAttackBehaviour.Update for
            // the frame).  Snapshot the roster so a concurrent join/leave can't
            // invalidate the enumerator mid-scan, and swallow anything else.
            System.Collections.Generic.List<Player> players;
            try { players = new System.Collections.Generic.List<Player>(pm.GetPlayers()); }
            catch { return; }

            foreach (var p in players)
            {
                if (p == null) continue;
                // Need a real, in-world body — skip spectators / no-body /
                // replay players (they can't spawn a puck anyway).
                if (p.PlayerBody == null) continue;
                if (p.IsReplay != null && p.IsReplay.Value) continue;
                ulong clientId = p.OwnerClientId;

                // Never nudge someone who's mid-activity — they're already
                // playing, and their puck/stone is managed by the game.
                bool inActivity = false;
                try { inActivity = MyPuckMod.Lobby.ActivityLobby.IsClientInAnyActiveActivity(clientId); }
                catch { }
                if (inActivity) { _promptedThisIdle.Remove(clientId); continue; }

                // First time we see this client → start their idle clock now
                // so a brand-new joiner gets ~IdleThresholdSec of grace before
                // the very first nudge.
                if (!_lastTouchAbs.TryGetValue(clientId, out float last))
                {
                    _lastTouchAbs[clientId] = now;
                    continue;
                }

                if (now - last < IdleThresholdSec) continue;
                if (_promptedThisIdle.Contains(clientId)) continue;

                _promptedThisIdle.Add(clientId);
                try { OpenWorldNetworkSync.Server_AnnounceIdleSpawnPrompt(clientId, PromptDisplaySec); }
                catch (System.Exception ex)
                { Debug.LogWarning("[OWP] IdleSpawnPrompt announce failed: " + ex.Message); }
            }
        }
    }
}
