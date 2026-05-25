using System;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// 1v1 dartboard duel framework (challenge → accept → teleport).
    /// Server-authoritative state machine: challenger calls Challenge,
    /// opponent calls Accept (or Decline), then both players teleport
    /// to the hardcoded throw spots and can throw freely.
    ///
    /// SCORING IS CURRENTLY STRIPPED — the prefab ships with a single
    /// "DartBoardObject(Clone)" collider so there are no named
    /// segments to score against, and the position-based polar lookup
    /// wasn't reliable.  Hits still stick + leave markers, but no
    /// points are awarded and no turns auto-switch.  Will be re-added
    /// once we have a workable scoring approach.
    ///
    /// State lives statically because there's exactly one live duel
    /// per server at a time.
    /// </summary>
    public static class DartsDuel
    {
        private enum State { Idle, PendingChallenge, Active }

        private static State  _state = State.Idle;

        private static ulong  _playerAId;     // challenger
        private static string _playerAName;
        private static ulong  _playerBId;     // opponent
        private static string _playerBName;

        // Hardcoded throw spots for the open-world dartboard.  Captured
        // via /owp_coords at the throw line — body position for player
        // A, blade position for player B.  Update if the dartboard
        // prefab is repositioned.
        public static readonly Vector3 ThrowSpotA = new Vector3(-86.857f, 0.338f, -71.113f);
        public static readonly Vector3 ThrowSpotB = new Vector3(-89.572f, 1.342f, -71.043f);

        public static bool IsActive  => _state == State.Active;
        public static bool IsPending => _state == State.PendingChallenge;

        /// <summary>
        /// True if the given thrower is a duellist in the active duel.
        /// (Was "is it their turn to throw" before scoring was stripped;
        /// without turn tracking, both duellists can throw freely.)
        /// Used by DartBoardSticker to gate marker placement so
        /// spectators don't leave dots on the board mid-duel.
        /// </summary>
        public static bool IsThrowersTurn(ulong throwerId) =>
            _state == State.Active && (throwerId == _playerAId || throwerId == _playerBId);

        // ── Public API (server-side; chat command handlers call these) ──

        /// <summary>
        /// Issue a challenge.  No-op if either player is invalid or a
        /// duel is already in flight.  Pings both players in chat +
        /// shows the floating accept-popup on the opponent's screen.
        /// </summary>
        public static void Challenge(ulong challengerId, string challengerName,
                                     ulong opponentId,   string opponentName)
        {
            if (!NetworkRoles.IsServer) return;
            if (challengerId == opponentId)
            {
                Feedback(challengerId, "Can't challenge yourself.");
                return;
            }
            if (_state != State.Idle)
            {
                Feedback(challengerId,
                    _state == State.Active
                        ? "A duel is already in progress."
                        : "A challenge is already pending.");
                return;
            }

            _state = State.PendingChallenge;
            _playerAId = challengerId; _playerAName = challengerName ?? "Player A";
            _playerBId = opponentId;   _playerBName = opponentName   ?? "Player B";

            Feedback(challengerId,
                "Challenge sent to " + _playerBName + ".  They have to /darts accept.");
            Feedback(opponentId,
                _playerAName + " challenged you to darts.  /darts accept or /darts decline.");

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(opponentId, true, _playerAName); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-open send failed: " + ex.Message); }
        }

        public static void Accept(ulong responderId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.PendingChallenge || responderId != _playerBId)
            {
                Feedback(responderId, "No pending challenge for you.");
                return;
            }

            // Team validation — duel requires one Blue + one Red.
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player pA = pm?.GetPlayerByClientId(_playerAId);
            Player pB = pm?.GetPlayerByClientId(_playerBId);
            if (pA == null || pB == null)
            {
                Feedback(_playerAId, "Couldn't resolve both players — duel cancelled.");
                Feedback(_playerBId, "Couldn't resolve both players — duel cancelled.");
                Reset();
                return;
            }
            PlayerTeam teamA = pA.Team, teamB = pB.Team;
            bool oneOfEach = (teamA == PlayerTeam.Blue && teamB == PlayerTeam.Red)
                          || (teamA == PlayerTeam.Red  && teamB == PlayerTeam.Blue);
            if (!oneOfEach)
            {
                string reason = (teamA == PlayerTeam.None || teamB == PlayerTeam.None)
                    ? "both players must have picked a team (Blue or Red) first"
                    : "both players are on the same team — pick opposite teams";
                Feedback(_playerAId, "Duel can't start: " + reason + ".");
                Feedback(_playerBId, "Duel can't start: " + reason + ".");
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_playerBId, false, null); } catch { }
                Reset();
                return;
            }

            _state = State.Active;

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_playerBId, false, null); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-close on accept failed: " + ex.Message); }

            TeleportDuellistsToDartboard();

            Feedback(_playerAId, "Duel started.  Throw freely — scoring TBD.");
            Feedback(_playerBId, "Duel started.  Throw freely — scoring TBD.");
        }

        public static void Decline(ulong responderId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != State.PendingChallenge || responderId != _playerBId)
            {
                Feedback(responderId, "No pending challenge for you.");
                return;
            }

            Feedback(_playerAId, _playerBName + " declined your challenge.");
            Feedback(_playerBId, "Challenge declined.");

            try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_playerBId, false, null); }
            catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel: popup-close on decline failed: " + ex.Message); }

            Reset();
        }

        /// <summary>Either player (or admin) can /darts cancel.</summary>
        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == State.Idle)
            {
                Feedback(callerId, "No duel to cancel.");
                return;
            }
            bool isParticipant = callerId == _playerAId || callerId == _playerBId;
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isParticipant && !isAdmin)
            {
                Feedback(callerId, "Only the duellists or an admin can cancel.");
                return;
            }

            Announce("Duel cancelled.");
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }
            if (_playerBId != 0)
            {
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_playerBId, false, null); } catch { }
            }
            Reset();
        }

        /// <summary>
        /// Hook from NGO's OnClientDisconnectCallback (server-side).
        /// If the disconnecter is a duellist, cancel the duel — the
        /// surviving player would otherwise be stuck.
        /// </summary>
        public static void OnClientDisconnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == State.Idle) return;
            if (clientId != _playerAId && clientId != _playerBId) return;

            string leaverName = clientId == _playerAId ? _playerAName : _playerBName;
            ulong  survivorId = clientId == _playerAId ? _playerBId   : _playerAId;

            Feedback(survivorId, leaverName + " disconnected.  Duel cancelled.");
            try { DartBoardSticker.ClearDuelMarkers(); } catch { }
            if (_state == State.PendingChallenge && _playerBId != 0 && _playerBId != clientId)
            {
                try { OpenWorldNetworkSync.SendDartsChallengePopupToClient(_playerBId, false, null); } catch { }
            }
            Reset();
        }

        // ── Teleport ──

        // Teleport both duellists to the hardcoded ThrowSpotA / B.
        // Blue → A, Red → B (Accept already validated one-each).
        private static void TeleportDuellistsToDartboard()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            Player pA = pm.GetPlayerByClientId(_playerAId);
            Player pB = pm.GetPlayerByClientId(_playerBId);
            if (pA == null || pB == null) return;

            Player playerForA = pA.Team == PlayerTeam.Blue ? pA : pB;
            Player playerForB = pA.Team == PlayerTeam.Red  ? pA : pB;

            var board = PuckAttackBehaviour.DartBoardServerObj;
            Vector3 facingTarget = board != null
                ? board.transform.position
                : (ThrowSpotA + Vector3.forward);

            Quaternion lookA = SafeYawLook(facingTarget, ThrowSpotA);
            Quaternion lookB = SafeYawLook(facingTarget, ThrowSpotB);

            TeleportPlayerBody(playerForA, ThrowSpotA, lookA);
            TeleportPlayerBody(playerForB, ThrowSpotB, lookB);
            PerPlayerConfigManager.SpawnInFront(playerForA);
            PerPlayerConfigManager.SpawnInFront(playerForB);
        }

        private static Quaternion SafeYawLook(Vector3 target, Vector3 from)
        {
            Vector3 toTarget = target - from;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude < 0.0001f) return Quaternion.identity;
            return Quaternion.LookRotation(toTarget.normalized);
        }

        private static void TeleportPlayerBody(Player player, Vector3 pos, Quaternion rot)
        {
            if (player == null || player.PlayerBody == null) return;
            Quaternion yOnly = Quaternion.Euler(0f, rot.eulerAngles.y, 0f);
            Vector3 lifted   = pos + Vector3.up * 1f;
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { lifted, yOnly });
                    return;
                }
            }
            catch { }

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = lifted;
                rb.rotation = yOnly;
                rb.linearVelocity  = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }

        // ── Internals ──

        private static void Reset()
        {
            _state       = State.Idle;
            _playerAId   = 0; _playerAName = null;
            _playerBId   = 0; _playerBName = null;
        }

        // ── Chat helpers ──

        private static void Feedback(ulong clientId, string msg)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            try { inst.SendOwpFeedbackPublic(msg, clientId); } catch { }
        }

        private static void Announce(string msg)
        {
            if (_playerAId != 0) Feedback(_playerAId, msg);
            if (_playerBId != 0) Feedback(_playerBId, msg);
        }
    }
}
