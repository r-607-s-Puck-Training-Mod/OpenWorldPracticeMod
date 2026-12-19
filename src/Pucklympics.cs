using System;
using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Pucklympics: a 2/4/8-player tournament across every open-world event
    /// (League Races 1-4, Darts, Skeeball, Curling, Parkour, Puck Off) in a
    /// random order.  Events with more than 4 players run in heats of 4.
    /// Each event awards placement points (1st = N points … last = 1, ties
    /// share the higher place); the highest total wins.  Between events
    /// everyone readies up with TAB.  During an event the host can skip it
    /// (with 4+ players, TAB starts a majority skip vote instead).
    ///
    /// The sub-games report results through <see cref="RecordEventResult"/>
    /// when they finish; the standings ride on the running-activities
    /// broadcast so the UI scoreboard can show them.
    /// </summary>
    public static class Pucklympics
    {
        private enum State { Idle, WaitingForActivity, Running, AwaitingReady, Results, Aborting }

        private sealed class Competitor
        {
            public ulong ClientId;
            public string Name;
            public int Points;
        }

        private sealed class Event
        {
            public string Name;
            public LobbyKind Game;
            public int RaceNumber;
            public bool HigherIsBetter;
            public readonly List<List<ulong>> Heats = new List<List<ulong>>();
            public readonly Dictionary<ulong, double> Results = new Dictionary<ulong, double>();
            public readonly Dictionary<ulong, double> HeatResults = new Dictionary<ulong, double>();
            public int HeatIndex;
            public bool Skipped;
        }

        // TAB-prompt modes sent to clients (see GetPromptSnapshot).
        public const byte PromptHidden = 0;
        public const byte PromptHostSkip = 1;
        public const byte PromptHostStartVote = 2;
        public const byte PromptVote = 3;
        public const byte PromptReady = 4;

        public const int MaxPlayers = 8;
        public const float ResultsLingerSeconds = 15f;
        public const float SkipVoteSeconds = 20f;

        // The developer account may start a solo tournament (for testing) and
        // is tagged "(Developer)" in the standings.
        public const string DeveloperSteamId = "76561198980566127";
        private const string DeveloperSuffix = " (Developer)";

        private const float BroadcastInterval = 1f;
        private const double RaceTieToleranceSeconds = 0.01;
        private const int HeatSize = 4;

        private static readonly Dictionary<ulong, Competitor> Competitors = new Dictionary<ulong, Competitor>();
        private static readonly List<ulong> CompetitorOrder = new List<ulong>();
        private static readonly List<Event> Events = new List<Event>();
        private static readonly HashSet<ulong> SkipVotes = new HashSet<ulong>();
        private static readonly HashSet<ulong> ReadyPlayers = new HashSet<ulong>();

        private static State _state;
        private static int _eventIndex;
        private static float _resultsEndAbs;
        private static float _nextBroadcastAbs;
        private static bool _heatStarted;
        private static bool _shutdownCancellation;
        private static bool _skipVoteActive;
        private static float _skipVoteEndAbs;

        public static bool IsActive => _state != State.Idle;

        public static bool IsParticipant(ulong clientId) => _state != State.Idle && Competitors.ContainsKey(clientId);

        public static bool IsValidPlayerCount(int count) => count == 2 || count == 4 || count == 8;

        public static bool IsValidPlayerCount(int count, ulong soloClientId) =>
            IsValidPlayerCount(count) || (count == 1 && IsDeveloperClientId(soloClientId));

        public static bool IsValidPlayerCount(IList<ulong> participantIds)
        {
            if (participantIds == null) return false;
            return IsValidPlayerCount(participantIds.Count)
                || (participantIds.Count == 1 && IsDeveloperClientId(participantIds[0]));
        }

        public static bool IsDeveloperClientId(ulong clientId)
        {
            Player p = GameApi.Players.GetPlayerByClientId(clientId);
            return p != null && string.Equals(p.SteamId, DeveloperSteamId, StringComparison.Ordinal);
        }

        public static void Start(IList<ulong> participantIds)
        {
            if (!NetworkRoles.IsServer) return;
            if (IsActive)
            {
                Debug.LogWarning("[OWP] Pucklympics.Start rejected because a tournament is already active.");
                return;
            }
            if (!IsValidPlayerCount(participantIds))
            {
                RejectStart("Pucklympics requires 2, 4, or 8 participants, except the developer account which may start solo.", participantIds);
                return;
            }

            Competitors.Clear();
            CompetitorOrder.Clear();
            for (int i = 0; i < participantIds.Count; i++)
            {
                ulong id = participantIds[i];
                if (Competitors.ContainsKey(id)) continue;
                Player p = GameApi.Players.GetPlayerByClientId(id);
                if (p == null || p.PlayerBody == null)
                {
                    Competitors.Clear();
                    CompetitorOrder.Clear();
                    RejectStart("Pucklympics could not resolve participant " + id + ".", participantIds);
                    return;
                }
                Competitors.Add(id, new Competitor
                {
                    ClientId = id,
                    Name = (p.Username ?? "Player") + (IsDeveloperClientId(id) ? DeveloperSuffix : ""),
                });
                CompetitorOrder.Add(id);
            }
            if (!IsValidPlayerCount(CompetitorOrder))
            {
                Competitors.Clear();
                CompetitorOrder.Clear();
                RejectStart("Pucklympics roster contains duplicate or unresolved players.", participantIds);
                return;
            }

            BuildSchedule();
            _eventIndex = 0;
            SkipUnavailableEvents();
            _resultsEndAbs = 0f;
            _nextBroadcastAbs = 0f;
            _heatStarted = false;
            _shutdownCancellation = false;
            _skipVoteActive = false;
            _skipVoteEndAbs = 0f;
            SkipVotes.Clear();
            ReadyPlayers.Clear();
            _state = IsAnySubgameActive() ? State.WaitingForActivity : State.Running;
            OpenWorldNetworkSync.SetActivityActive(LobbyKind.Pucklympics, true);

            string intro = "Pucklympics started with " + CompetitorOrder.Count + " players.";
            foreach (ulong id in CompetitorOrder)
            {
                Competitor c = Competitors[id];
                if (c.Name.EndsWith(DeveloperSuffix, StringComparison.Ordinal))
                {
                    intro += " " + c.Name + " is competing.";
                    break;
                }
            }
            Announce(intro);
            if (CompetitorOrder.Count == 1)
                Announce("Puck Off is skipped because it requires at least two players.");

            if (_state == State.WaitingForActivity)
                Announce("Waiting for the current minigame to end before the first event.");
            else
                StartCurrentHeat();
        }

        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer || _state == State.Idle) return;

            switch (_state)
            {
                case State.Results:
                    if (Time.time >= _resultsEndAbs) FinalizeTournament();
                    else BroadcastIfDue();
                    return;

                case State.WaitingForActivity:
                    if (!IsAnySubgameActive())
                    {
                        _state = State.Running;
                        StartCurrentHeat();
                    }
                    else BroadcastIfDue();
                    return;

                case State.AwaitingReady:
                    if (ReadyPlayers.Count >= CompetitorOrder.Count)
                    {
                        _state = State.Running;
                        ReadyPlayers.Clear();
                        StartCurrentHeat();
                    }
                    else BroadcastIfDue();
                    return;

                case State.Aborting:
                    if (!_heatStarted || !IsGameActive(CurrentEventGame())) FinalizeTournament();
                    else BroadcastIfDue();
                    return;
            }

            // State.Running
            if (!_heatStarted)
            {
                Event pending = CurrentEvent();
                if (pending != null && pending.Skipped)
                {
                    SkipUnavailableEvents();
                    if (_eventIndex >= Events.Count) EnterResults();
                    else StartCurrentHeat();
                }
                else
                {
                    StartCurrentHeat();
                }
                return;
            }

            Event ev = CurrentEvent();
            if (ev == null) return;

            if (_skipVoteActive && Time.unscaledTime >= _skipVoteEndAbs)
            {
                _skipVoteActive = false;
                SkipVotes.Clear();
                Announce("Skip vote failed. The event will continue.");
                BroadcastNow();
            }

            if (IsGameActive(ev.Game))
            {
                BroadcastIfDue();
                return;
            }

            // The heat's game has ended.
            if (_skipVoteActive)
            {
                _skipVoteActive = false;
                SkipVotes.Clear();
            }
            if (ev.Skipped)
            {
                _heatStarted = false;
                ev.HeatResults.Clear();
                EnterReadyUp();
                return;
            }
            if (ev.Heats[ev.HeatIndex].Count != ev.HeatResults.Count)
            {
                Abort("Pucklympics could not collect every event result.");
                return;
            }

            _heatStarted = false;
            ev.HeatResults.Clear();
            ev.HeatIndex++;
            if (ev.HeatIndex < ev.Heats.Count)
            {
                StartCurrentHeat();
                return;
            }

            AwardEventPoints(ev);
            if (_eventIndex + 1 >= Events.Count) EnterResults();
            else EnterReadyUp();
        }

        /// <summary>
        /// Called by every sub-game when it finishes.  <paramref name="value"/>
        /// is the score (higher-is-better events) or time (lower-is-better;
        /// +∞ for DNF).  Ignored unless it's the current heat's game and player.
        /// </summary>
        public static void RecordEventResult(LobbyKind game, ulong clientId, double value)
        {
            if (!NetworkRoles.IsServer || _state != State.Running || !_heatStarted) return;
            Event ev = CurrentEvent();
            if (ev == null || ev.Game != game) return;
            if (!ev.Heats[ev.HeatIndex].Contains(clientId) || ev.HeatResults.ContainsKey(clientId)) return;
            ev.HeatResults.Add(clientId, value);
            ev.Results[clientId] = value;
        }

        public static void OnClientDisconnect(ulong clientId)
        {
            if (IsParticipant(clientId))
                Abort("Pucklympics ended because a participant left.");
        }

        /// <summary>Host pressed TAB: skip now (under 4 players) or open a skip vote.</summary>
        public static void RequestSkip(ulong callerId)
        {
            if (!NetworkRoles.IsServer || _state != State.Running || !_heatStarted) return;
            if (ActivityLobby.GetRunningHost(LobbyKind.Pucklympics) != callerId) return;
            Event ev = CurrentEvent();
            if (ev == null || !IsGameActive(ev.Game)) return;

            if (CompetitorOrder.Count < 4)
            {
                AcceptSkipVote();
            }
            else if (!_skipVoteActive)
            {
                _skipVoteActive = true;
                _skipVoteEndAbs = Time.unscaledTime + SkipVoteSeconds;
                SkipVotes.Clear();
                SkipVotes.Add(callerId);
                Announce("A vote to skip " + ev.Name + " has started. Press TAB to vote yes.");
                ResolveSkipVoteIfPassed();
                BroadcastNow();
            }
        }

        public static void VoteSkip(ulong callerId)
        {
            if (!NetworkRoles.IsServer || _state != State.Running || !_skipVoteActive) return;
            if (!Competitors.ContainsKey(callerId) || !SkipVotes.Add(callerId)) return;
            ResolveSkipVoteIfPassed();
            BroadcastNow();
        }

        public static void ReadyForNextEvent(ulong callerId)
        {
            if (!NetworkRoles.IsServer || _state != State.AwaitingReady) return;
            if (Competitors.ContainsKey(callerId) && ReadyPlayers.Add(callerId))
                BroadcastNow();
        }

        public static void ForceCancel()
        {
            if (_state == State.Idle) return;
            _shutdownCancellation = true;
            Abort("Pucklympics ended because the open world is closing.");
            StopCurrentHeatAndFinalize();
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer || _state == State.Idle) return;
            bool isHost = ActivityLobby.GetRunningHost(LobbyKind.Pucklympics) == callerId;
            bool isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId);
            if (!isHost && !isAdmin)
            {
                Debug.LogWarning("[OWP] Pucklympics cancel rejected for non-host, non-admin.");
                return;
            }
            Abort("Pucklympics cancelled.");
            StopCurrentHeatAndFinalize();
        }

        private static void StopCurrentHeatAndFinalize()
        {
            if (_heatStarted && IsGameActive(CurrentEventGame())) CancelCurrentHeat();
            if (!_heatStarted || !IsGameActive(CurrentEventGame())) FinalizeTournament();
        }

        /// <summary>Standings line for the running-activities card.</summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec, out List<string> names, out string scoreText)
        {
            mode = 0;
            elapsedSec = 0;
            names = null;
            scoreText = null;
            if (_state == State.Idle) return false;

            names = new List<string>(CompetitorOrder.Count);
            var ranked = new List<Competitor>(CompetitorOrder.Count);
            foreach (ulong id in CompetitorOrder)
            {
                if (!Competitors.TryGetValue(id, out var c)) continue;
                names.Add(c.Name);
                ranked.Add(c);
            }
            ranked.Sort((a, b) =>
            {
                int byPoints = b.Points.CompareTo(a.Points);
                return byPoints != 0 ? byPoints : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });

            string header = _state == State.Results ? "FINAL"
                : _state == State.Aborting ? "ENDING"
                : _state == State.WaitingForActivity ? "WAITING FOR CURRENT GAME"
                : CurrentEvent()?.Name ?? "Starting";
            var parts = new List<string>(ranked.Count + 1) { header };
            for (int i = 0; i < ranked.Count; i++)
                parts.Add((i + 1) + ". " + ranked[i].Name + " " + ranked[i].Points);
            scoreText = string.Join("  |  ", parts);
            return true;
        }

        public static ulong[] GetParticipantIds() => CompetitorOrder.ToArray();

        /// <summary>What the TAB prompt should say right now (mode = Prompt* constant).</summary>
        public static void GetPromptSnapshot(out byte mode, out string prompt)
        {
            mode = PromptHidden;
            prompt = "";
            Event ev = CurrentEvent();
            if (_state == State.AwaitingReady)
            {
                Event next = _eventIndex < Events.Count ? Events[_eventIndex] : null;
                mode = PromptReady;
                prompt = "READY UP — Press TAB for " + (next != null ? next.Name : "the next event")
                         + " (" + ReadyPlayers.Count + "/" + CompetitorOrder.Count + ").";
            }
            else if (_state == State.Running && _heatStarted && ev != null && !ev.Skipped && IsGameActive(ev.Game))
            {
                if (_skipVoteActive)
                {
                    mode = PromptVote;
                    prompt = "Skip " + ev.Name + "? Press TAB to vote YES (" + SkipVotes.Count + "/" + (CompetitorOrder.Count / 2 + 1) + ").";
                }
                else if (CompetitorOrder.Count < 4)
                {
                    mode = PromptHostSkip;
                    prompt = "Press TAB to skip " + ev.Name + ".";
                }
                else
                {
                    mode = PromptHostStartVote;
                    prompt = "Press TAB to start a vote to skip " + ev.Name + ".";
                }
            }
        }

        private static void ResolveSkipVoteIfPassed()
        {
            if (_skipVoteActive && SkipVotes.Count > CompetitorOrder.Count / 2)
                AcceptSkipVote();
        }

        private static void AcceptSkipVote()
        {
            Event ev = CurrentEvent();
            if (ev == null || _state != State.Running) return;
            _skipVoteActive = false;
            SkipVotes.Clear();
            ev.Skipped = true;
            Announce(ev.Name + " skipped. Press TAB to ready for the next event.");
            if (IsGameActive(ev.Game)) CancelCurrentHeat();
            BroadcastNow();
        }

        private static void EnterReadyUp()
        {
            _eventIndex++;
            SkipUnavailableEvents();
            if (_eventIndex >= Events.Count)
            {
                EnterResults();
                return;
            }
            _state = State.AwaitingReady;
            ReadyPlayers.Clear();
            _nextBroadcastAbs = 0f;
            BroadcastNow();
        }

        private static void EnterResults()
        {
            _state = State.Results;
            _resultsEndAbs = Time.time + ResultsLingerSeconds;
            Announce("Pucklympics events complete. Final standings are on the scoreboard.");
            BroadcastNow();
        }

        private static void SkipUnavailableEvents()
        {
            while (_eventIndex < Events.Count && Events[_eventIndex].Skipped) _eventIndex++;
        }

        private static void BuildSchedule()
        {
            Events.Clear();
            for (int race = 1; race <= 4; race++)
                AddEvent("League Race " + race, LobbyKind.TimeTrial, race, higherIsBetter: false, randomize: true);
            AddEvent("Darts", LobbyKind.DartsDuel, 0, higherIsBetter: true, randomize: false);
            AddEvent("Skeeball", LobbyKind.SkeeballDuel, 0, higherIsBetter: true, randomize: false);
            AddEvent("Curling", LobbyKind.CurlingDuel, 0, higherIsBetter: true, randomize: false);
            AddEvent("Parkour", LobbyKind.Parkour, 0, higherIsBetter: false, randomize: false);
            // Puck Off reports 1 for the winning team and 0 for the losers, so
            // higher is better.  (The recovered build had this inverted, which
            // gave the losing team the most points.)
            AddEvent("Puck Off", LobbyKind.PuckOff, 0, higherIsBetter: true, randomize: true);
            if (CompetitorOrder.Count == 1)
                Events[Events.Count - 1].Skipped = true;

            Shuffle(Events, new System.Random(Environment.TickCount ^ ((int)Time.time * 397)));
        }

        private static void Shuffle<T>(IList<T> list, System.Random rng)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                T tmp = list[i];
                list[i] = list[j];
                list[j] = tmp;
            }
        }

        private static void RejectStart(string reason, IList<ulong> participantIds)
        {
            Debug.LogWarning("[OWP] " + reason);
            PuckAttackBehaviour pab = PuckAttackBehaviour.Instance;
            if (pab != null && participantIds != null)
            {
                for (int i = 0; i < participantIds.Count; i++)
                {
                    try { pab.SendOwpFeedbackPublic(reason, participantIds[i]); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] Pucklympics start feedback failed: " + ex.Message); }
                }
            }
            ActivityLobby.OnActivityEnded(LobbyKind.Pucklympics);
        }

        private static void AddEvent(string name, LobbyKind game, int raceNumber, bool higherIsBetter, bool randomize)
        {
            var ev = new Event { Name = name, Game = game, RaceNumber = raceNumber, HigherIsBetter = higherIsBetter };
            var order = new List<ulong>(CompetitorOrder);
            if (randomize) Shuffle(order, new System.Random(Environment.TickCount ^ ((int)Time.time * 397)));
            for (int i = 0; i < order.Count; i += HeatSize)
                ev.Heats.Add(order.GetRange(i, Math.Min(HeatSize, order.Count - i)));
            Events.Add(ev);
        }

        private static void StartCurrentHeat()
        {
            Event ev = CurrentEvent();
            if (ev == null || ev.HeatIndex >= ev.Heats.Count)
            {
                Abort("Pucklympics could not prepare the next event.");
                return;
            }
            List<ulong> heat = ev.Heats[ev.HeatIndex];
            bool validSize = ev.Game == LobbyKind.PuckOff
                ? heat.Count == 2 || heat.Count == 4
                : heat.Count > 0 && heat.Count <= HeatSize;
            if (!validSize)
            {
                Abort(ev.Name + " has an unsupported heat size.");
                return;
            }

            if (IsAnySubgameActive())
            {
                _state = State.WaitingForActivity;
                _heatStarted = false;
                Announce("Waiting for the current minigame to end before " + ev.Name + ".");
                BroadcastNow();
                return;
            }
            if (ev.Game == LobbyKind.PuckOff && !PuckOff.ArePlatformsAvailable())
            {
                Abort("Puck Off can't start because a team platform is missing.");
                return;
            }
            if (ev.Game == LobbyKind.Parkour && !ParkourMinigame.IsFinishAvailable)
            {
                Abort("Parkour can't start because the PFinish object isn't available.");
                return;
            }
            if (ev.Game == LobbyKind.TimeTrial && ev.RaceNumber > 1 && !LeagueRaceTracks.IsRaceReady(ev.RaceNumber))
            {
                Abort("League Race " + ev.RaceNumber + " isn't ready.");
                return;
            }

            ev.HeatResults.Clear();
            for (int i = 0; i < heat.Count; i++)
            {
                Player p = GameApi.Players.GetPlayerByClientId(heat[i]);
                if (p == null || p.PlayerBody == null)
                {
                    Abort("Pucklympics could not resolve a player for " + ev.Name + ".");
                    return;
                }
            }

            switch (ev.Game)
            {
                case LobbyKind.TimeTrial:
                    TimeTrial.Start(heat, TimeTrialMode.Normal, ev.RaceNumber, isLeagueRace: ev.RaceNumber > 1);
                    break;
                case LobbyKind.DartsDuel:
                {
                    var darts = new List<(ulong id, string name)>(heat.Count);
                    foreach (ulong id in heat) darts.Add((id, Competitors[id].Name));
                    DartsDuel.LaunchMulti(darts, DartsGameMode.HighScore, 6);
                    break;
                }
                case LobbyKind.SkeeballDuel:
                    SkeeballDuel.Start(heat, SkeeballGameMode.Balls6);
                    break;
                case LobbyKind.CurlingDuel:
                    CurlingDuel.Start(heat);
                    break;
                case LobbyKind.Parkour:
                    ParkourMinigame.Start(heat);
                    break;
                case LobbyKind.PuckOff:
                    PuckOff.Start(heat);
                    break;
            }

            if (!IsGameActive(ev.Game))
            {
                Abort(ev.Name + " could not start. Check that the open-world activity is available.");
                return;
            }
            _heatStarted = true;
            _nextBroadcastAbs = 0f;
            Announce(ev.Name + " — heat " + (ev.HeatIndex + 1) + "/" + ev.Heats.Count + ".");
            BroadcastNow();
        }

        // Placement points: 1st gets N (number of competitors), then N-1, …;
        // tied results share the better place.  Missing results rank last.
        private static void AwardEventPoints(Event ev)
        {
            var results = new List<KeyValuePair<ulong, double>>(CompetitorOrder.Count);
            foreach (ulong id in CompetitorOrder)
            {
                if (!ev.Results.TryGetValue(id, out double v))
                    v = ev.HigherIsBetter ? double.NegativeInfinity : double.PositiveInfinity;
                results.Add(new KeyValuePair<ulong, double>(id, v));
            }
            results.Sort((a, b) => ev.HigherIsBetter ? b.Value.CompareTo(a.Value) : a.Value.CompareTo(b.Value));

            int prevPlace = 0;
            double prevValue = 0.0;
            for (int i = 0; i < results.Count; i++)
            {
                int place = i + 1;
                if (i > 0 && AreTied(prevValue, results[i].Value)) place = prevPlace;
                if (Competitors.TryGetValue(results[i].Key, out var c))
                    c.Points += Math.Max(0, CompetitorOrder.Count - place + 1);
                prevPlace = place;
                prevValue = results[i].Value;
            }
            Debug.Log("[OWP] Pucklympics awarded " + ev.Name + " standings.");
        }

        private static bool AreTied(double a, double b)
        {
            if (double.IsInfinity(a) || double.IsInfinity(b)) return a.Equals(b);
            return Math.Abs(a - b) <= RaceTieToleranceSeconds;
        }

        private static bool IsGameActive(LobbyKind kind)
        {
            switch (kind)
            {
                case LobbyKind.DartsDuel:    return DartsDuel.IsActive;
                case LobbyKind.SkeeballDuel: return SkeeballDuel.IsActive;
                case LobbyKind.CurlingDuel:  return CurlingDuel.IsActive;
                case LobbyKind.TimeTrial:    return TimeTrial.IsActive;
                case LobbyKind.Parkour:      return ParkourMinigame.IsActive;
                case LobbyKind.PuckOff:      return PuckOff.IsActive;
                default:                     return false;
            }
        }

        private static bool IsAnySubgameActive() =>
            DartsDuel.IsActive || SkeeballDuel.IsActive || CurlingDuel.IsActive
            || TimeTrial.IsActive || ParkourMinigame.IsActive || PuckOff.IsActive;

        private static LobbyKind CurrentEventGame() => CurrentEvent()?.Game ?? LobbyKind.Pucklympics;

        private static Event CurrentEvent() =>
            _eventIndex >= 0 && _eventIndex < Events.Count ? Events[_eventIndex] : null;

        private static void Abort(string reason)
        {
            if (_state == State.Idle || _state == State.Results || _state == State.Aborting) return;
            _state = State.Aborting;
            _resultsEndAbs = 0f;
            Announce(reason);
            BroadcastNow();
        }

        private static void CancelCurrentHeat()
        {
            switch (CurrentEventGame())
            {
                case LobbyKind.DartsDuel:
                {
                    // Darts only cancels for a participant; act as the heat's first player.
                    Event ev = CurrentEvent();
                    ulong caller = ev != null && ev.HeatIndex < ev.Heats.Count && ev.Heats[ev.HeatIndex].Count > 0
                        ? ev.Heats[ev.HeatIndex][0]
                        : ActivityLobby.GetRunningHost(LobbyKind.Pucklympics);
                    DartsDuel.Cancel(caller);
                    break;
                }
                case LobbyKind.SkeeballDuel: SkeeballDuel.ForceCancel(); break;
                case LobbyKind.CurlingDuel:  CurlingDuel.ForceCancel(); break;
                case LobbyKind.TimeTrial:    TimeTrial.ForceCancel(); break;
                case LobbyKind.Parkour:      ParkourMinigame.ForceCancel(); break;
                case LobbyKind.PuckOff:      PuckOff.ForceCancel(); break;
            }
        }

        private static void FinalizeTournament()
        {
            if (_state == State.Idle) return;
            OpenWorldNetworkSync.SetActivityActive(LobbyKind.Pucklympics, false);
            _state = State.Idle;
            if (!_shutdownCancellation)
            {
                ActivityLobby.OnActivityEnded(LobbyKind.Pucklympics);
                foreach (LobbyKind kind in new[] { LobbyKind.DartsDuel, LobbyKind.SkeeballDuel, LobbyKind.CurlingDuel,
                                                   LobbyKind.TimeTrial, LobbyKind.Parkour, LobbyKind.PuckOff })
                    ActivityLobby.OnActivityEnded(kind);
            }
            Competitors.Clear();
            CompetitorOrder.Clear();
            Events.Clear();
            _eventIndex = 0;
            _resultsEndAbs = 0f;
            _heatStarted = false;
            _skipVoteActive = false;
            _skipVoteEndAbs = 0f;
            SkipVotes.Clear();
            ReadyPlayers.Clear();
            _shutdownCancellation = false;
            BroadcastNow();
        }

        private static void BroadcastIfDue()
        {
            if (Time.unscaledTime < _nextBroadcastAbs) return;
            _nextBroadcastAbs = Time.unscaledTime + BroadcastInterval;
            BroadcastNow();
        }

        private static void BroadcastNow()
        {
            try { OpenWorldNetworkSync.BroadcastRunningActivities(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Pucklympics scoreboard broadcast failed: " + ex.Message); }
        }

        private static void Announce(string message)
        {
            Debug.Log("[OWP] Pucklympics: " + message);
            PuckAttackBehaviour pab = PuckAttackBehaviour.Instance;
            if (pab == null) return;
            foreach (ulong id in CompetitorOrder)
            {
                try { pab.SendOwpFeedbackPublic("Pucklympics: " + message, id); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Pucklympics announcement failed for " + id + ": " + ex.Message); }
            }
        }
    }
}
