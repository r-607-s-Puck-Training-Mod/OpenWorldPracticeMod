using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod.Lobby
{
    /// <summary>
    /// Server-side lobby manager.  One global lobby per <see cref="LobbyKind"/>;
    /// the first player to <see cref="Open"/> a kind becomes its host.
    /// Other players <see cref="Join"/> directly, or the host can
    /// <see cref="Invite"/> a specific player which shows them an
    /// accept/decline popup.  Only the host can <see cref="Launch"/>
    /// (start the activity) or <see cref="Cancel"/> (close the lobby).
    ///
    /// Launch dispatches into the existing activity start paths:
    ///   DartsDuel    — TeleportDuellists + state machine
    ///   SkeeballDuel — Skeeball teleport (no scoring; lightweight)
    ///   CurlingDuel  — Curling teleport (no scoring; lightweight)
    ///   TimeTrial    — TimeTrial.Start with participant list
    ///
    /// Snapshot broadcasts go through OpenWorldNetworkSync.BroadcastLobbySnapshot
    /// every time state mutates, so all clients see a live queue list.
    /// </summary>
    public static class ActivityLobby
    {
        public class State
        {
            public LobbyKind Kind;
            // HostId uses ulong.MaxValue as the sentinel for "no host"
            // rather than 0 — on a host, NetworkManager.LocalClientId
            // is literally 0 (ServerClientId), so a "HostId != 0" check
            // would treat every host-opened lobby as closed.  That was
            // the "I opened a lobby but the side panel still says
            // empty" bug.
            public const ulong NoHost = ulong.MaxValue;
            public ulong  HostId = NoHost;
            public string HostName;
            public List<ulong>  Members     = new List<ulong>();
            public List<string> MemberNames = new List<string>();
            public bool IsOpen => HostId != NoHost;
        }

        // One slot per kind.  Length matches the enum count; index by (int)kind.
        private static readonly State[] _lobbies = BuildEmpty();

        private static State[] BuildEmpty()
        {
            var arr = new State[4];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new State { Kind = (LobbyKind)i };
            return arr;
        }

        public static IEnumerable<State> AllOpen()
        {
            foreach (var s in _lobbies)
                if (s.IsOpen) yield return s;
        }

        public static State Get(LobbyKind kind)
        {
            int idx = (int)kind;
            if (idx < 0 || idx >= _lobbies.Length) return null;
            return _lobbies[idx];
        }

        // ── Public server-side API ──────────────────────────────────

        public static void Open(LobbyKind kind, ulong hostId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null) return;

            if (s.IsOpen)
            {
                if (s.HostId == hostId)
                {
                    Feedback(hostId, kind.DisplayName() + " lobby is already open.");
                    return;
                }
                Feedback(hostId, kind.DisplayName() + " lobby is already hosted by "
                                 + (s.HostName ?? "another player") + " — Join instead.");
                return;
            }

            // Auto-leave any other lobbies the host was queueing in,
            // so they can't be in two queues at once.
            LeaveAllExcept(hostId, kind);

            string name = ResolveName(hostId);
            s.HostId = hostId;
            s.HostName = name;
            s.Members.Clear(); s.MemberNames.Clear();
            s.Members.Add(hostId); s.MemberNames.Add(name);

            Feedback(hostId, kind.DisplayName() + " lobby opened. Invite players or wait for joins.");
            Broadcast();
        }

        public static void Join(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null) return;

            if (!s.IsOpen)
            {
                Feedback(clientId, "No " + kind.DisplayName() + " lobby is open.");
                return;
            }
            if (s.Members.Contains(clientId))
            {
                Feedback(clientId, "You're already in this lobby.");
                return;
            }
            if (s.Members.Count >= kind.MaxMembers())
            {
                Feedback(clientId, kind.DisplayName() + " lobby is full.");
                return;
            }

            LeaveAllExcept(clientId, kind);
            string name = ResolveName(clientId);
            s.Members.Add(clientId); s.MemberNames.Add(name);

            Announce(s, name + " joined the " + kind.DisplayName() + " lobby.");
            Broadcast();
        }

        public static void Invite(LobbyKind kind, ulong hostId, ulong targetId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null) return;
            if (!s.IsOpen || s.HostId != hostId)
            {
                Feedback(hostId, "You don't host this lobby.");
                return;
            }
            if (s.Members.Contains(targetId))
            {
                Feedback(hostId, "That player is already in the lobby.");
                return;
            }
            if (s.Members.Count >= kind.MaxMembers())
            {
                Feedback(hostId, kind.DisplayName() + " lobby is full.");
                return;
            }
            if (hostId == targetId)
            {
                Feedback(hostId, "Can't invite yourself.");
                return;
            }

            try { OpenWorldNetworkSync.SendLobbyInviteToClient(targetId, true, kind, hostId, s.HostName); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] Lobby invite send failed: " + ex.Message); }

            Feedback(hostId, "Invite sent to " + ResolveName(targetId) + ".");
            Feedback(targetId, s.HostName + " invited you to " + kind.DisplayName() + ".  Open F1 or accept/decline.");
        }

        public static void AcceptInvite(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            // Close the popup regardless of outcome.
            try { OpenWorldNetworkSync.SendLobbyInviteToClient(clientId, false, kind, 0, null); } catch { }
            Join(kind, clientId);
        }

        public static void DeclineInvite(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            try { OpenWorldNetworkSync.SendLobbyInviteToClient(clientId, false, kind, 0, null); } catch { }
            var s = Get(kind);
            if (s != null && s.IsOpen)
            {
                Feedback(s.HostId, ResolveName(clientId) + " declined your " + kind.DisplayName() + " invite.");
            }
        }

        public static void Leave(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen) return;
            if (!s.Members.Contains(clientId)) return;

            if (s.HostId == clientId)
            {
                CloseInternal(s, "Host left.");
                Broadcast();
                return;
            }

            int idx = s.Members.IndexOf(clientId);
            string name = s.MemberNames[idx];
            s.Members.RemoveAt(idx); s.MemberNames.RemoveAt(idx);
            Announce(s, name + " left the " + kind.DisplayName() + " lobby.");
            Broadcast();
        }

        public static void Cancel(LobbyKind kind, ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen)
            {
                Feedback(callerId, "No " + kind.DisplayName() + " lobby to cancel.");
                return;
            }
            bool isHost = s.HostId == callerId;
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isHost && !isAdmin)
            {
                Feedback(callerId, "Only the host or an admin can cancel.");
                return;
            }
            CloseInternal(s, "Lobby cancelled.");
            Broadcast();
        }

        public static void Launch(LobbyKind kind, ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen)
            {
                Feedback(callerId, "No " + kind.DisplayName() + " lobby to launch.");
                return;
            }
            if (s.HostId != callerId)
            {
                Feedback(callerId, "Only the host can launch.");
                return;
            }
            int min = kind.MinMembers();
            if (s.Members.Count < min)
            {
                Feedback(callerId, "Need at least " + min + " players to launch " + kind.DisplayName() + ".");
                return;
            }

            // Hand off to the activity-specific launcher.  Each path is
            // responsible for the actual teleport / state-machine kick.
            // Close the lobby BEFORE launching so a launch failure can't
            // strand the lobby in a half-started state.
            var snapshot = new List<ulong>(s.Members);
            CloseInternal(s, null);
            Broadcast();

            switch (kind)
            {
                case LobbyKind.DartsDuel:
                    LaunchDartsDuel(snapshot);
                    break;
                case LobbyKind.SkeeballDuel:
                    LaunchActivityTeleport(snapshot, ActivityKind.Skeeball, "Skeeball duel started.");
                    break;
                case LobbyKind.CurlingDuel:
                    LaunchActivityTeleport(snapshot, ActivityKind.Curling,  "Curling duel started.");
                    break;
                case LobbyKind.TimeTrial:
                    TimeTrial.Start(snapshot);
                    break;
            }
        }

        public static void OnClientDisconnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            bool any = false;
            foreach (var s in _lobbies)
            {
                if (!s.IsOpen) continue;
                if (s.HostId == clientId)
                {
                    CloseInternal(s, "Host disconnected — " + s.Kind.DisplayName() + " lobby closed.");
                    any = true;
                    continue;
                }
                int idx = s.Members.IndexOf(clientId);
                if (idx >= 0)
                {
                    string name = s.MemberNames[idx];
                    s.Members.RemoveAt(idx); s.MemberNames.RemoveAt(idx);
                    Announce(s, name + " disconnected.");
                    any = true;
                }
            }
            if (any) Broadcast();
        }

        // ── Launchers ────────────────────────────────────────────────

        private static void LaunchDartsDuel(List<ulong> members)
        {
            if (members.Count != 2)
            {
                foreach (var id in members)
                    Feedback(id, "Darts duel requires exactly 2 players.");
                return;
            }
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player a = pm?.GetPlayerByClientId(members[0]);
            Player b = pm?.GetPlayerByClientId(members[1]);
            if (a == null || b == null)
            {
                foreach (var id in members) Feedback(id, "Couldn't resolve both duellists.");
                return;
            }

            string an = a.Username != null ? a.Username.Value.ToString() : "Player A";
            string bn = b.Username != null ? b.Username.Value.ToString() : "Player B";

            // Re-use the existing DartsDuel state machine.  Challenge
            // -> Accept skips the popup roundtrip when both sides
            // already opted in via the lobby.
            DartsDuel.Challenge(a.OwnerClientId, an, b.OwnerClientId, bn);
            DartsDuel.Accept(b.OwnerClientId);
        }

        private static void LaunchActivityTeleport(List<ulong> members, ActivityKind kind, string startMsg)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            foreach (var id in members)
            {
                var p = pm?.GetPlayerByClientId(id);
                if (p == null) continue;
                ActivityTeleporter.TeleportTo(p, kind);
                Feedback(id, startMsg);
            }
        }

        // ── Internals ────────────────────────────────────────────────

        private static void LeaveAllExcept(ulong clientId, LobbyKind keep)
        {
            foreach (var s in _lobbies)
            {
                if (!s.IsOpen) continue;
                if (s.Kind == keep) continue;
                if (s.HostId == clientId)
                {
                    CloseInternal(s, "Host switched lobbies.");
                }
                else
                {
                    int idx = s.Members.IndexOf(clientId);
                    if (idx >= 0)
                    {
                        s.Members.RemoveAt(idx);
                        s.MemberNames.RemoveAt(idx);
                    }
                }
            }
        }

        private static void CloseInternal(State s, string announceMsg)
        {
            if (announceMsg != null) Announce(s, announceMsg);
            s.HostId = State.NoHost;
            s.HostName = null;
            s.Members.Clear();
            s.MemberNames.Clear();
        }

        private static void Broadcast()
        {
            try { OpenWorldNetworkSync.BroadcastLobbySnapshot(); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] Lobby broadcast failed: " + ex.Message); }
        }

        private static string ResolveName(ulong clientId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            var p  = pm?.GetPlayerByClientId(clientId);
            if (p == null || p.Username == null) return "Player";
            return p.Username.Value.ToString();
        }

        private static void Feedback(ulong clientId, string msg)
        {
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            try { inst.SendOwpFeedbackPublic(msg, clientId); } catch { }
        }

        private static void Announce(State s, string msg)
        {
            foreach (var id in s.Members) Feedback(id, msg);
        }
    }
}
