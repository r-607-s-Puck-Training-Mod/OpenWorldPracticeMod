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
            // Players the host has invited and who haven't answered yet.
            // Invite-only kinds (Pucklympics) only admit these.
            public readonly HashSet<ulong> InvitedClientIds = new HashSet<ulong>();
            public bool IsOpen => HostId != NoHost;
            // Activity-specific game mode picked by the host at lobby
            // open.  Generic byte so the same field serves Darts (0/1/2
            // = HighScore/Bust/NoBust) and TimeTrial (0/1 = Normal/Hard).
            // Set on Open / OpenWithMode; broadcast in the snapshot so
            // members can see what they're joining.  Ignored by kinds
            // that have no mode (CurlingDuel, SkeeballDuel — those
            // currently leave it at 0 which is harmless).
            public byte Mode;
            // Secondary mode parameter, kind-specific.  Currently used only
            // by Darts High Score, where it carries the host-picked
            // darts-per-player count (3 / 6 / 9, see the lobby mode picker).
            // 0 = "unset" → the launcher falls back to the default count.
            // Set alongside Mode on OpenWithMode; not broadcast in the
            // snapshot (server-only — clients don't need it to render).
            public byte ModeParam;

            // ── Launch-queue state ──────────────────────────────────
            // Host pressed LAUNCH while same-kind activity was running;
            // lobby holds open in line until the running activity ends.
            public bool  IsQueued;
            // Match-ready countdown end time (Time.time wallclock).  Set
            // when the prior same-kind activity finalises.  0 while no
            // countdown is ticking.  Auto-launch fires once we hit it.
            public float MatchReadyAtAbs;

            // Serialize this lobby's queue state into the wire byte:
            //   QUEUE_OPEN (0xFF)  — host hasn't launched yet
            //   QUEUE_WAITING (0xFE) — queued, no countdown yet
            //   0..200 — countdown active, that many seconds remain
            public byte SnapshotQueueByte()
            {
                if (MatchReadyAtAbs > 0f)
                {
                    int secs = Mathf.CeilToInt(MatchReadyAtAbs - Time.time);
                    if (secs < 0) secs = 0;
                    if (secs > 200) secs = 200;
                    return (byte)secs;
                }
                if (IsQueued) return MyPuckMod.Net.OpenWorldNetworkSync.QUEUE_WAITING;
                return MyPuckMod.Net.OpenWorldNetworkSync.QUEUE_OPEN;
            }
        }

        // Seconds of "match ready" countdown between the prior activity
        // ending and the queued lobby auto-launching.  Gives members a
        // moment to skate to the queue area before teleport.
        public const float MatchReadyCountdownSec = 10f;
        // Cadence for re-broadcasting the lobby snapshot while a
        // countdown is active so clients see the seconds tick down.
        private const float CountdownBroadcastInterval = 0.5f;
        private static float _nextCountdownBroadcastAbs;

        // One slot per kind.  Length matches the enum count; index by (int)kind.
        private static readonly State[] _lobbies = BuildEmpty();

        private static State[] BuildEmpty()
        {
            // Length derived from the enum so a new LobbyKind value
            // doesn't silently get a missing slot.  Get(kind) still
            // indexes by (int)kind, so values must stay contiguous 0..N-1.
            int n = System.Enum.GetValues(typeof(LobbyKind)).Length;
            var arr = new State[n];
            for (int i = 0; i < n; i++)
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

            // Block hosting while you're already mid-match in any activity —
            // launching this lobby would put you in two games at once.
            if (IsClientInAnyActiveActivity(hostId))
            {
                Feedback(hostId, "Finish your current activity before hosting a lobby.");
                return;
            }

            if (s.IsOpen)
            {
                if (s.HostId == hostId)
                {
                    Feedback(hostId, kind.DisplayName() + " lobby is already open.");
                    return;
                }
                Feedback(hostId, kind.DisplayName() + " lobby is already hosted by "
                                 + (s.HostName ?? "another player") + ". Join instead.");
                return;
            }

            // Auto-leave any other lobbies the host was queueing in,
            // so they can't be in two queues at once.  (Each kind has
            // its own plot/queue, so cross-kind lobbies are allowed to
            // coexist — host just can't be in two at once.)
            LeaveAllExcept(hostId, kind);

            string name = ResolveName(hostId);
            s.HostId = hostId;
            s.HostName = name;
            s.Mode      = 0;   // default — kinds with a mode picker will set it via OpenWithMode
            s.ModeParam = 0;   // default — only set for kinds that carry a secondary param (Darts hi-score count)
            s.Members.Clear(); s.MemberNames.Clear();
            s.InvitedClientIds.Clear();
            s.Members.Add(hostId); s.MemberNames.Add(name);

            Feedback(hostId, kind.DisplayName() + " lobby opened."
                             + (kind.InviteOnly() ? " Invite players to join." : " Invite players or wait for joins."));
            Broadcast();
        }

        /// <summary>
        /// Host-with-mode entry path — called by `/darts host &lt;mode&gt;`
        /// / `/timetrial host &lt;mode&gt;` from the lobby's HOST-time
        /// mode picker.  Opens the lobby with the chosen mode locked
        /// in so members joining later see what they're signing up
        /// for (mode broadcasts in the lobby snapshot).
        /// </summary>
        public static void OpenWithMode(LobbyKind kind, ulong hostId, byte mode, byte modeParam = 0)
        {
            if (!NetworkRoles.IsServer) return;
            Open(kind, hostId);
            var s = Get(kind);
            // Open() may have rejected (another lobby already up, etc.);
            // only stamp the mode if WE actually became the host.
            if (s != null && s.IsOpen && s.HostId == hostId)
            {
                s.Mode      = mode;
                s.ModeParam = modeParam;
                // Append the secondary param to the confirmation where it's
                // meaningful (Darts High Score dart count) so the host sees
                // exactly what they picked.
                string desc = DescribeMode(kind, mode);
                if (kind == LobbyKind.DartsDuel
                    && (DartsGameMode)mode == DartsGameMode.HighScore && modeParam > 0)
                    desc += " (" + modeParam + " darts)";
                Feedback(hostId, kind.DisplayName() + " mode: " + desc);
                Broadcast();
            }
        }

        /// <summary>User-facing description of a mode byte for the
        /// given lobby kind.  Used in chat announcements + the lobby
        /// UI subtitle.  Returns null for kinds with no mode.</summary>
        public static string DescribeMode(LobbyKind kind, byte mode)
        {
            switch (kind)
            {
                case LobbyKind.DartsDuel:
                    switch ((DartsGameMode)mode)
                    {
                        case DartsGameMode.HighScore: return "High Score";
                        case DartsGameMode.Bust:      return "Bust";
                        case DartsGameMode.NoBust:    return "No Bust";
                    }
                    break;
                case LobbyKind.TimeTrial:
                    switch ((TimeTrialMode)mode)
                    {
                        case TimeTrialMode.Normal: return "Normal";
                        case TimeTrialMode.Hard:   return "Hard (no respawn)";
                    }
                    break;
                case LobbyKind.SkeeballDuel:
                    // All modes are turn-based PvP; mode just sets
                    // shot count per player (6 / 9 / 16).  Solo
                    // (1-player) still uses the chosen count but
                    // skips the win/loss framing.
                    switch ((SkeeballGameMode)mode)
                    {
                        case SkeeballGameMode.Balls6:  return "6 balls";
                        case SkeeballGameMode.Balls9:  return "9 balls";
                        case SkeeballGameMode.Balls16: return "16 balls";
                    }
                    break;
            }
            return null;
        }

        // Per-kind "is this minigame running right now?" check.  Used
        // by Launch to decide whether to fire immediately or queue, and
        // by OnActivityEnded to know whose queue head to release.
        private static bool IsKindActive(LobbyKind kind)
        {
            switch (kind)
            {
                case LobbyKind.DartsDuel:    return DartsDuel.IsActive;
                case LobbyKind.SkeeballDuel: return SkeeballDuel.IsActive;
                case LobbyKind.CurlingDuel:  return CurlingDuel.IsActive;
                case LobbyKind.TimeTrial:    return TimeTrial.IsActive;
                case LobbyKind.Parkour:      return ParkourMinigame.IsActive;
                case LobbyKind.PuckOff:      return PuckOff.IsActive;
                case LobbyKind.Pucklympics:  return Pucklympics.IsActive;
            }
            return false;
        }

        // Pucklympics drives the other minigames itself, so it waits until
        // none of them is running.
        private static bool IsAnyMinigameActive()
            => DartsDuel.IsActive || SkeeballDuel.IsActive || CurlingDuel.IsActive
            || TimeTrial.IsActive || ParkourMinigame.IsActive || PuckOff.IsActive;

        public static void Join(LobbyKind kind, ulong clientId) => JoinInternal(kind, clientId, fromInvite: false);

        private static void JoinInternal(LobbyKind kind, ulong clientId, bool fromInvite)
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
            if (kind.InviteOnly() && !fromInvite)
            {
                Feedback(clientId, kind.DisplayName() + " is invite-only.");
                return;
            }
            if (s.Members.Count >= kind.MaxMembers())
            {
                Feedback(clientId, kind.DisplayName() + " lobby is full.");
                return;
            }
            // Reject join from inside a running activity — same reason
            // as AcceptInvite, plus prevents the queue prompt's JOIN
            // hotkey from launching a stale join while the player's
            // current trial / curling round is in flight.
            if (IsClientInAnyActiveActivity(clientId))
            {
                Feedback(clientId, "Can't join — finish your current activity first.");
                return;
            }

            LeaveAllExcept(clientId, kind);
            string name = ResolveName(clientId);
            s.Members.Add(clientId); s.MemberNames.Add(name);
            s.InvitedClientIds.Remove(clientId);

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

            try
            {
                OpenWorldNetworkSync.SendLobbyInviteToClient(targetId, true, kind, hostId, s.HostName);
                s.InvitedClientIds.Add(targetId);
            }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] Lobby invite send failed: " + ex.Message); }

            Feedback(hostId, "Invite sent to " + ResolveName(targetId) + ".");
            Feedback(targetId, s.HostName + " invited you to " + kind.DisplayName() + ".  Open F1 or accept/decline.");
        }

        /// <summary>
        /// Host-only "invite to fill": blast an invite to EVERY eligible
        /// player at once (per the chosen design — whoever accepts first
        /// claims the open slots; late accepts hit the "lobby full" gate in
        /// <see cref="AcceptInvite"/>).  Eligible = a connected player who
        /// isn't the host, isn't already in this lobby, and isn't mid-match
        /// in some other running game.  No capacity gate here: nobody has
        /// joined yet, so the race-to-accept is the intended behaviour.
        /// </summary>
        public static void InviteToFill(LobbyKind kind, ulong hostId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen || s.HostId != hostId)
            {
                Feedback(hostId, "You don't host this lobby.");
                return;
            }
            if (s.Members.Count >= kind.MaxMembers())
            {
                Feedback(hostId, kind.DisplayName() + " lobby is already full.");
                return;
            }
            var pm = GameApi.Players;
            if (pm == null) return;

            int invited = 0;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                ulong id = p.OwnerClientId;
                if (id == hostId) continue;
                if (s.Members.Contains(id)) continue;
                if (IsInAnyRunningGame(id)) continue;   // don't pester mid-match players
                try
                {
                    OpenWorldNetworkSync.SendLobbyInviteToClient(id, true, kind, hostId, s.HostName);
                    s.InvitedClientIds.Add(id);
                    Feedback(id, s.HostName + " invited you to " + kind.DisplayName() + ".  Open F1 or accept/decline.");
                    invited++;
                }
                catch (System.Exception ex)
                { Debug.LogWarning("[OWP] InviteToFill send failed: " + ex.Message); }
            }

            Feedback(hostId, invited > 0
                ? ("Invited " + invited + " player" + (invited == 1 ? "" : "s") + " to fill the lobby.")
                : "No eligible players to invite.");
        }

        // True if <paramref name="id"/> is a participant in any running
        // minigame (so InviteToFill skips them).  Mirrors the resolve order
        // in LeaveRunningGame.
        private static bool IsInAnyRunningGame(ulong id)
        {
            try { if (DartsDuel.IsActive    && DartsDuel.IsParticipant(id))    return true; } catch { }
            try { if (SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(id)) return true; } catch { }
            try { if (CurlingDuel.IsActive  && CurlingDuel.IsParticipant(id))  return true; } catch { }
            try { if (TimeTrial.IsActive    && TimeTrial.IsParticipant(id))    return true; } catch { }
            try { if (ParkourMinigame.IsActive && ParkourMinigame.IsParticipant(id)) return true; } catch { }
            try { if (PuckOff.IsActive      && PuckOff.IsParticipant(id))      return true; } catch { }
            try { if (Pucklympics.IsParticipant(id))                           return true; } catch { }
            return false;
        }

        public static void AcceptInvite(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            // Close the popup regardless of outcome.
            try { OpenWorldNetworkSync.SendLobbyInviteToClient(clientId, false, kind, 0, null); } catch { }
            // Reject the accept if the player is already mid-activity —
            // accepting from inside a curling round / trial would warp
            // them out of their current match and leave the other
            // participants stuck waiting on a phantom player.
            if (IsClientInAnyActiveActivity(clientId))
            {
                Feedback(clientId, "Can't accept — finish your current activity first.");
                return;
            }
            var s = Get(kind);
            if (kind.InviteOnly() && (s == null || !s.InvitedClientIds.Contains(clientId)))
            {
                Feedback(clientId, "You don't have a valid " + kind.DisplayName() + " invite.");
                return;
            }
            JoinInternal(kind, clientId, fromInvite: true);
        }

        /// <summary>
        /// True if <paramref name="clientId"/> is a participant in any
        /// currently-running activity (darts duel, curling, skeeball,
        /// time trial).  Used to gate Join / AcceptInvite so a player
        /// mid-match can't be silently warped out.
        /// </summary>
        public static bool IsClientInAnyActiveActivity(ulong clientId)
        {
            try { if (DartsDuel.IsParticipant(clientId))    return true; } catch { }
            try { if (CurlingDuel.IsParticipant(clientId))  return true; } catch { }
            try { if (SkeeballDuel.IsParticipant(clientId)) return true; } catch { }
            try { if (TimeTrial.IsParticipant(clientId))    return true; } catch { }
            try { if (ParkourMinigame.IsParticipant(clientId)) return true; } catch { }
            try { if (PuckOff.IsParticipant(clientId))      return true; } catch { }
            try { if (Pucklympics.IsParticipant(clientId))  return true; } catch { }
            return false;
        }

        public static void DeclineInvite(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            try { OpenWorldNetworkSync.SendLobbyInviteToClient(clientId, false, kind, 0, null); } catch { }
            var s = Get(kind);
            if (s != null && s.IsOpen)
            {
                s.InvitedClientIds.Remove(clientId);
                Feedback(s.HostId, ResolveName(clientId) + " declined your " + kind.DisplayName() + " invite.");
            }
        }

        public static void Leave(LobbyKind kind, ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen) return;
            if (!s.Members.Contains(clientId)) return;

            // A non-host member is simply dropped; a host leaving hands the
            // crown to the next member (or closes if they were the last one).
            RemoveMemberOrHandoff(s, clientId);
            Broadcast();
        }

        /// <summary>
        /// Host removes another member from the pre-launch lobby.  Host-only;
        /// the target is always a non-host member (the host can't kick
        /// themselves — they use Cancel or Leave).  Announces a kick to the
        /// remaining members and tells the kicked player directly.
        /// </summary>
        public static void Kick(LobbyKind kind, ulong hostId, ulong targetId)
        {
            if (!NetworkRoles.IsServer) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen) return;
            if (s.HostId != hostId)
            {
                Feedback(hostId, "Only the host can kick.");
                return;
            }
            if (targetId == hostId)
            {
                Feedback(hostId, "Can't kick yourself — use CANCEL or LEAVE.");
                return;
            }
            int idx = s.Members.IndexOf(targetId);
            if (idx < 0)
            {
                Feedback(hostId, "That player isn't in the lobby.");
                return;
            }

            string name = s.MemberNames[idx];
            s.InvitedClientIds.Remove(targetId);
            s.Members.RemoveAt(idx);
            s.MemberNames.RemoveAt(idx);
            Announce(s, name + " was kicked from the " + kind.DisplayName() + " lobby.");
            Feedback(targetId, "You were kicked from the " + kind.DisplayName() + " lobby.");
            Broadcast();
        }

        /// <summary>
        /// Forfeit / leave a RUNNING minigame (op 8).  Distinct from
        /// <see cref="Leave"/>, which only removes a player from the
        /// pre-launch lobby queue — by the time a match is running the
        /// lobby is already closed (see <see cref="LaunchInternal"/>), so
        /// participation lives on each game's own roster.  Routes to the
        /// game the caller is actually in and reuses its disconnect
        /// removal (turn fix-up, end-of-match collapse, HUD teardown) with
        /// a "left" announce instead of "disconnected".  No-op if the
        /// caller isn't a participant in any running game.
        /// </summary>
        public static void LeaveRunningGame(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            // Release the leaver's per-participant spawn block — the game plays
            // on for the others, so the per-kind ClearSpawnBlockFor won't run
            // for THIS leaver and they'd stay unable to /owp_spawn.  (Their
            // per-player puck's collision lock clears itself once they're off
            // the roster — see PuckPlayerCollisionLock.Tick's self-heal — so no
            // explicit unlock is needed here.)
            try { PerPlayerConfigManager.UnblockSpawnFor(clientId); } catch { }

            // Leaving the current event also leaves the Pucklympics series.
            if (Pucklympics.IsParticipant(clientId)) Pucklympics.OnClientDisconnect(clientId);

            try { if (DartsDuel.IsActive    && DartsDuel.IsParticipant(clientId))    { DartsDuel.OnClientDisconnect(clientId, voluntary: true);    return; } } catch { }
            try { if (SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(clientId)) { SkeeballDuel.OnClientDisconnect(clientId, voluntary: true); return; } } catch { }
            try { if (CurlingDuel.IsActive  && CurlingDuel.IsParticipant(clientId))  { CurlingDuel.OnClientDisconnect(clientId, voluntary: true);  return; } } catch { }
            try { if (TimeTrial.IsActive    && TimeTrial.IsParticipant(clientId))    { TimeTrial.OnClientDisconnect(clientId, voluntary: true);    return; } } catch { }
            try { if (ParkourMinigame.IsActive && ParkourMinigame.IsParticipant(clientId)) { ParkourMinigame.OnClientDisconnect(clientId, voluntary: true); return; } } catch { }
            try { if (PuckOff.IsActive      && PuckOff.IsParticipant(clientId))      { PuckOff.OnClientDisconnect(clientId, voluntary: true);      return; } } catch { }
        }

        /// <summary>
        /// Host (preserved from launch) or an admin removes another player
        /// from a RUNNING game.  Resolves which game the target is in, checks
        /// the caller's authority, then reuses that game's voluntary-disconnect
        /// removal (turn fix-up, HUD teardown, spawn-block release).  Distinct
        /// from <see cref="Kick"/>, which only touches the pre-launch lobby.
        /// </summary>
        public static void KickFromRunningGame(ulong callerId, ulong targetId)
        {
            if (!NetworkRoles.IsServer) return;
            if (callerId == targetId)
            {
                Feedback(callerId, "Use LEAVE to exit a game yourself.");
                return;
            }

            // Which running game is the target in?
            LobbyKind kind;
            if      (DartsDuel.IsActive    && DartsDuel.IsParticipant(targetId))    kind = LobbyKind.DartsDuel;
            else if (SkeeballDuel.IsActive && SkeeballDuel.IsParticipant(targetId)) kind = LobbyKind.SkeeballDuel;
            else if (CurlingDuel.IsActive  && CurlingDuel.IsParticipant(targetId))  kind = LobbyKind.CurlingDuel;
            else if (TimeTrial.IsActive    && TimeTrial.IsParticipant(targetId))    kind = LobbyKind.TimeTrial;
            else if (ParkourMinigame.IsActive && ParkourMinigame.IsParticipant(targetId)) kind = LobbyKind.Parkour;
            else if (PuckOff.IsActive      && PuckOff.IsParticipant(targetId))      kind = LobbyKind.PuckOff;
            else if (Pucklympics.IsParticipant(targetId))                           kind = LobbyKind.Pucklympics;
            else { Feedback(callerId, "That player isn't in a running game."); return; }

            // Authority: the game's preserved host, or any admin.
            bool isHost  = GetRunningHost(kind) == callerId;
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); } catch { }
            if (!isHost && !isAdmin)
            {
                Feedback(callerId, "Only the game's host or an admin can kick.");
                return;
            }

            // Kicked from the current event = out of the Pucklympics series too.
            if (Pucklympics.IsParticipant(targetId)) Pucklympics.OnClientDisconnect(targetId);

            string name = ResolveName(targetId);
            // Release the kicked player's per-participant spawn block first
            // (mirrors LeaveRunningGame — the per-kind clear won't fire for a
            // single kicked player).
            try { PerPlayerConfigManager.UnblockSpawnFor(targetId); } catch { }
            try
            {
                switch (kind)
                {
                    case LobbyKind.DartsDuel:    DartsDuel.OnClientDisconnect(targetId, voluntary: true);    break;
                    case LobbyKind.SkeeballDuel: SkeeballDuel.OnClientDisconnect(targetId, voluntary: true); break;
                    case LobbyKind.CurlingDuel:  CurlingDuel.OnClientDisconnect(targetId, voluntary: true);  break;
                    case LobbyKind.TimeTrial:    TimeTrial.OnClientDisconnect(targetId, voluntary: true);    break;
                    case LobbyKind.Parkour:      ParkourMinigame.OnClientDisconnect(targetId, voluntary: true); break;
                    case LobbyKind.PuckOff:      PuckOff.OnClientDisconnect(targetId, voluntary: true);      break;
                    case LobbyKind.Pucklympics:  break;   // already removed from the series above
                }
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] KickFromRunningGame removal failed: " + ex.Message); }

            Feedback(callerId, "Kicked " + name + " from the " + kind.DisplayName() + " game.");
            Feedback(targetId, "You were kicked from the " + kind.DisplayName() + " game.");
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
            // Already in line — second LAUNCH press is a no-op.
            if (s.IsQueued || s.MatchReadyAtAbs > 0f)
            {
                Feedback(callerId, "Lobby is already queued.");
                return;
            }
            int min = kind.MinMembers();
            if (s.Members.Count < min)
            {
                Feedback(callerId, "Need at least " + min + " players to launch " + kind.DisplayName() + ".");
                return;
            }
            if (kind == LobbyKind.Pucklympics && !Pucklympics.IsValidPlayerCount(s.Members))
            {
                Feedback(callerId, "Pucklympics requires 2, 4, or 8 players; the developer account may also start solo.");
                return;
            }
            if (Pucklympics.IsActive && kind != LobbyKind.Pucklympics)
            {
                Feedback(callerId, "Another activity can't launch while Pucklympics is running.");
                return;
            }
            if (kind == LobbyKind.PuckOff && s.Members.Count != 2 && s.Members.Count != 4)
            {
                Feedback(callerId, "Puck Off can only start with exactly 2 or 4 players.");
                return;
            }
            // Belt-and-suspenders: never launch if a member is somehow already
            // in another running game (Join/Open gate this, but a host could
            // have entered a game by another route) — a launch must never drop
            // a player into a second activity.
            foreach (var id in s.Members)
            {
                if (kind != LobbyKind.Pucklympics && IsClientInAnyActiveActivity(id))
                {
                    Feedback(callerId, "Can't launch — " + ResolveName(id)
                                       + " is still in another activity.");
                    return;
                }
            }

            // Same-kind activity already running — hold this lobby in
            // line.  Its turn comes when the running activity ends and
            // the match-ready countdown elapses.
            if (kind == LobbyKind.Pucklympics && IsAnyMinigameActive())
            {
                s.IsQueued = true;
                Announce(s, "Waiting for the current minigame to end before Pucklympics can start.");
                Broadcast();
                return;
            }
            if (IsKindActive(kind))
            {
                s.IsQueued = true;
                Announce(s, "Queued — the current minigame on this plot is still running.");
                Broadcast();
                return;
            }

            LaunchInternal(s);
        }

        // Actually fire the activity — closes the lobby and dispatches
        // into the kind-specific Start.  Both the immediate Launch path
        // and the queue-drain auto-launch flow through here.
        // Host of each currently-running game, snapshotted at launch.  The
        // lobby's HostId is wiped by CloseInternal the instant the match
        // starts, so we stash it here — that's what lets the host keep kick
        // power for the whole match (see KickFromRunningGame).  Cleared when
        // the game ends (OnActivityEnded).
        private static readonly Dictionary<LobbyKind, ulong> _runningHost
            = new Dictionary<LobbyKind, ulong>();

        /// <summary>The clientId that hosted the launch of the running game
        /// of <paramref name="kind"/>, or <see cref="State.NoHost"/> if none
        /// is tracked.  Surfaced over the LIVE-card detail so the host's
        /// client can show the KICK affordance.</summary>
        public static ulong GetRunningHost(LobbyKind kind)
        {
            // During Pucklympics the series host owns every event it runs.
            if (kind != LobbyKind.Pucklympics && Pucklympics.IsActive
                && _runningHost.TryGetValue(LobbyKind.Pucklympics, out var series))
                return series;
            return _runningHost.TryGetValue(kind, out var h) ? h : State.NoHost;
        }

        // Kind-specific launch preconditions.  On failure a queued lobby is
        // un-queued with an announce; an immediate launch tells the host.
        private static bool CanLaunch(State s)
        {
            string reason = null;
            if (s.Kind == LobbyKind.Pucklympics && !Pucklympics.IsValidPlayerCount(s.Members))
                reason = "Pucklympics requires 2, 4, or 8 players; the developer account may also start solo.";
            else if (s.Kind == LobbyKind.PuckOff && s.Members.Count != 2 && s.Members.Count != 4)
                reason = "Puck Off can only start with exactly 2 or 4 players.";
            else if (s.Kind == LobbyKind.PuckOff && !PuckOff.ArePlatformsAvailable())
                reason = "Puck Off can't start because a team platform is missing.";
            else if (s.Kind == LobbyKind.Parkour && !ParkourMinigame.IsFinishAvailable)
                reason = "Parkour can't start because the PFinish object isn't available.";
            if (reason == null) return true;

            if (s.IsQueued || s.MatchReadyAtAbs > 0f)
            {
                s.IsQueued = false;
                s.MatchReadyAtAbs = 0f;
                Announce(s, "Auto-launch cancelled — " + reason);
                Broadcast();
            }
            else
            {
                Feedback(s.HostId, reason);
            }
            return false;
        }

        private static void LaunchInternal(State s)
        {
            LobbyKind kind = s.Kind;
            if (!CanLaunch(s)) return;
            var snapshot = new List<ulong>(s.Members);
            byte modeByte  = s.Mode;
            byte modeParam = s.ModeParam;
            // Stash the host BEFORE CloseInternal clears HostId, so the host
            // keeps mid-match kick authority for this running game.
            _runningHost[kind] = s.HostId;
            CloseInternal(s, null);
            Broadcast();

            switch (kind)
            {
                case LobbyKind.DartsDuel:
                    LaunchDartsDuelWithMode(snapshot, (DartsGameMode)modeByte, modeParam);
                    break;
                case LobbyKind.SkeeballDuel:
                    SkeeballDuel.Start(snapshot, (SkeeballGameMode)modeByte);
                    break;
                case LobbyKind.CurlingDuel:
                    CurlingDuel.Start(snapshot);
                    break;
                case LobbyKind.TimeTrial:
                    // ModeParam 1-4 picks the course; 2-4 are League Races.
                    bool leagueRace = modeParam >= 1 && modeParam <= 4;
                    TimeTrial.Start(snapshot, (TimeTrialMode)modeByte, leagueRace ? modeParam : 1, leagueRace);
                    break;
                case LobbyKind.Parkour:
                    ParkourMinigame.Start(snapshot);
                    break;
                case LobbyKind.PuckOff:
                    PuckOff.Start(snapshot);
                    break;
                case LobbyKind.Pucklympics:
                    Pucklympics.Start(snapshot);
                    break;
            }
        }

        /// <summary>
        /// Called by each activity's finalise path when it returns to
        /// Idle.  If a same-kind lobby is queued, start its match-ready
        /// countdown.  Auto-launch fires in <see cref="TickServer"/>
        /// once the countdown expires.
        /// </summary>
        public static void OnActivityEnded(LobbyKind kind)
        {
            if (!NetworkRoles.IsServer) return;
            // The running game of this kind is over — drop its preserved host
            // so a stale id can't authorise a kick into the NEXT match.  Done
            // before the queue early-returns below so it always runs.
            _runningHost.Remove(kind);
            // Pucklympics events end one after another; queued lobbies keep
            // waiting until the whole series is over.
            if (kind != LobbyKind.Pucklympics && Pucklympics.IsActive) return;
            var s = Get(kind);
            if (s == null || !s.IsOpen || !s.IsQueued) return;
            if (s.MatchReadyAtAbs > 0f) return; // already counting down
            s.MatchReadyAtAbs = Time.time + MatchReadyCountdownSec;
            Announce(s, "Match ready — starting in "
                       + Mathf.CeilToInt(MatchReadyCountdownSec) + " seconds.");
            Broadcast();
        }

        /// <summary>
        /// Server-side per-frame tick.  Drains expired match-ready
        /// countdowns (auto-launching) and re-broadcasts the snapshot
        /// at <see cref="CountdownBroadcastInterval"/> cadence so
        /// clients see the seconds tick down.
        /// </summary>
        public static void TickServer()
        {
            if (!NetworkRoles.IsServer) return;
            float now = Time.time;
            bool anyCountdownActive = false;

            foreach (var s in _lobbies)
            {
                if (s == null || !s.IsOpen) continue;

                // A queued Pucklympics lobby starts counting down once no
                // minigame is running.
                if (s.Kind == LobbyKind.Pucklympics && s.IsQueued && s.MatchReadyAtAbs <= 0f)
                {
                    anyCountdownActive = true;
                    if (IsAnyMinigameActive()) continue;
                    s.MatchReadyAtAbs = now + MatchReadyCountdownSec;
                    Announce(s, "Current minigame ended — Pucklympics starts in "
                                + Mathf.CeilToInt(MatchReadyCountdownSec) + " seconds.");
                    Broadcast();
                    continue;
                }
                if (s.MatchReadyAtAbs <= 0f) continue;
                // Other lobbies hold their countdown while Pucklympics runs.
                if (Pucklympics.IsActive && s.Kind != LobbyKind.Pucklympics)
                {
                    anyCountdownActive = true;
                    continue;
                }

                if (now >= s.MatchReadyAtAbs)
                {
                    // Countdown expired — actually launch.  LaunchInternal
                    // CloseInternals the lobby (clears IsQueued + timer)
                    // and broadcasts.
                    int min = s.Kind.MinMembers();
                    if (s.Members.Count < min)
                    {
                        Announce(s, "Auto-launch cancelled — lobby fell below "
                                    + min + " players.");
                        s.IsQueued        = false;
                        s.MatchReadyAtAbs = 0f;
                        Broadcast();
                        continue;
                    }
                    LaunchInternal(s);
                }
                else
                {
                    anyCountdownActive = true;
                }
            }

            // While at least one lobby is counting down, push a snapshot
            // refresh every ~0.5s so the "STARTS IN Ns" label updates on
            // every client without per-frame chatter.
            if (anyCountdownActive && now >= _nextCountdownBroadcastAbs)
            {
                _nextCountdownBroadcastAbs = now + CountdownBroadcastInterval;
                Broadcast();
            }
        }

        public static void OnClientDisconnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            Pucklympics.OnClientDisconnect(clientId);
            bool any = false;
            foreach (var s in _lobbies)
            {
                if (!s.IsOpen) continue;
                if (!s.Members.Contains(clientId)) continue;
                // Same handoff path as the Leave button: a disconnecting host
                // passes the crown to the next member (the lobby only closes
                // if they were alone), rather than disbanding everyone.
                RemoveMemberOrHandoff(s, clientId, "disconnected from the");
                any = true;
            }
            if (any) Broadcast();
        }

        // ── Launchers ────────────────────────────────────────────────

        private static void LaunchDartsDuelWithMode(List<ulong> members, DartsGameMode mode, byte modeParam)
        {
            // modeParam carries the host-picked High Score dart count; 0
            // means "unset", so fall back to the standard 3.  The 501 modes
            // ignore the count entirely (DartsDuel.LaunchMulti only applies
            // it for High Score).
            int highScoreDarts = modeParam > 0 ? modeParam : DartsDuel.ThrowsPerTurn;
            Debug.Log("[OWP] LaunchDartsDuel members=" + (members?.Count ?? 0)
                      + " mode=" + mode + " hiScoreDarts=" + highScoreDarts);
            var pm = GameApi.Players;
            if (members == null || members.Count == 0) return;

            var participants = new List<(ulong, string)>(members.Count);
            foreach (var id in members)
            {
                var p = pm?.GetPlayerByClientId(id);
                string pname = (p != null && p.Username != null)
                    ? p.Username.ToString()
                    : "Player";
                participants.Add((id, pname));
            }
            DartsDuel.LaunchMulti(participants, mode, highScoreDarts);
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

        // Remove one member from the lobby.  A non-host just drops out.  When
        // the HOST goes, ownership hands off to the next remaining member
        // (index 0 = the longest-waiting member, the host being index 0 until
        // removed) so the lobby stays open under a new host — unless they were
        // the last one in it, in which case the lobby closes.  Queue / launch
        // state is preserved across the handoff; launch authority simply moves
        // with the host crown.  Used by both the deliberate Leave button and
        // host/member disconnect; <paramref name="verbPhrase"/> tailors the
        // announce ("left the" vs "disconnected from the").  Caller broadcasts.
        private static void RemoveMemberOrHandoff(State s, ulong clientId, string verbPhrase = "left the")
        {
            int idx = s.Members.IndexOf(clientId);
            if (idx < 0) return;

            string name = s.MemberNames[idx];
            bool wasHost = s.HostId == clientId;
            s.InvitedClientIds.Remove(clientId);
            s.Members.RemoveAt(idx);
            s.MemberNames.RemoveAt(idx);

            string kindName = s.Kind.DisplayName();
            if (!wasHost)
            {
                Announce(s, name + " " + verbPhrase + " " + kindName + " lobby.");
                return;
            }

            if (s.Members.Count == 0)
            {
                // Host was the only one in the lobby — nothing to hand off to.
                CloseInternal(s, null);
                return;
            }

            s.HostId   = s.Members[0];
            s.HostName = s.MemberNames[0];
            Announce(s, name + " " + verbPhrase + " " + kindName + " lobby — "
                        + s.HostName + " is now host.");
        }

        private static void CloseInternal(State s, string announceMsg)
        {
            if (announceMsg != null) Announce(s, announceMsg);
            s.HostId = State.NoHost;
            s.HostName = null;
            s.Members.Clear();
            s.MemberNames.Clear();
            s.InvitedClientIds.Clear();
            s.IsQueued        = false;
            s.MatchReadyAtAbs = 0f;
        }

        private static void Broadcast()
        {
            try { OpenWorldNetworkSync.BroadcastLobbySnapshot(); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] Lobby broadcast failed: " + ex.Message); }
        }

        private static string ResolveName(ulong clientId)
        {
            var pm = GameApi.Players;
            var p  = pm?.GetPlayerByClientId(clientId);
            if (p == null || p.Username == null) return "Player";
            return p.Username.ToString();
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
