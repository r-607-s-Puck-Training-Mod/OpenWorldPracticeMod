using System;
using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Puck Off: 1v1 or 2v2 on two team platforms ("RedTeamPlatform" /
    /// "BlueTeamPlatform" in the bundle).  Each player has 3 lives; falling
    /// off your own platform costs a life and respawns you after 4 s with
    /// 3 s of hit immunity.  Your puck passes through teammates but hits
    /// opponents, and a puck hit transfers the puck's pre-impact velocity to
    /// the opponent's body (see <see cref="PuckOffPuckCollisionMonitor"/>).
    /// Last team with lives wins; the result is MMR-rated.  Players not in
    /// the game are moved off the platforms.
    /// </summary>
    public static class PuckOff
    {
        private enum Team : byte { Red, Blue }

        private sealed class PlayerState
        {
            public ulong ClientId;
            public string Name;
            public Team Side;
            public int Slot;
            public int Lives = StartingLives;
            public bool Disconnected;
            public Vector3 Spawn;
            public Quaternion SpawnRotation;
            public float NextOutCheckAbs;
            public float RespawnAtAbs;
            public float ImmuneUntilAbs;
        }

        public const int MaxPlayers = 4;
        private const int StartingLives = 3;
        private const float CountdownSeconds = 5f;
        private const float RespawnDelaySeconds = 4f;
        private const float HitImmunitySeconds = 3f;
        private const float PlatformDistanceLimit = 2f;
        private const float PlatformBelowTolerance = 1f;
        private const float PuckForwardOffset = 2.1f;
        private const float HudInterval = 0.25f;

        // Where bystanders on the platforms get moved to (the Puck Off queue area).
        private static readonly Vector3 HostingPromptCenter = new Vector3(-159.26f, 0f, 35.56f);

        private const RigidbodyConstraints CountdownFreezeConstraints =
            RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ
            | RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;

        private static readonly Dictionary<ulong, PlayerState> Players = new Dictionary<ulong, PlayerState>();
        private static readonly List<Collider> RedPlatform = new List<Collider>();
        private static readonly List<Collider> BluePlatform = new List<Collider>();
        private static readonly IgnoreCollisionSet PuckPlayerCollisionPairs = new IgnoreCollisionSet();
        private static readonly IgnoreCollisionSet PlayerBodyCollisionPairs = new IgnoreCollisionSet();
        private static readonly List<Player> BodyPlayers = new List<Player>(8);
        private static readonly List<List<Collider>> BodyColliders = new List<List<Collider>>(8);

        private static float _nextHudAbs;
        private static float _startedAt;
        private static float _countdownEndsAtAbs;
        private static bool _gameStarted;
        private static bool _ending;

        /// <summary>Centre of the Puck Off queue area (radius 10 m).</summary>
        public static readonly Vector3 QueueCenter = new Vector3(-159.26f, 0f, 35.56f);

        public static bool IsActive => Players.Count != 0 && !_ending;

        public static bool IsParticipant(ulong clientId) => Players.ContainsKey(clientId);

        public static bool ArePlatformsAvailable()
        {
            RefreshPlatforms();
            return RedPlatform.Count > 0 && BluePlatform.Count > 0;
        }

        /// <summary>2 players → 1v1 (first is Blue); 4 players → first two Red, last two Blue.</summary>
        public static void Start(IList<ulong> participantIds)
        {
            if (!NetworkRoles.IsServer) return;
            if (IsActive)
            {
                FeedbackAll("A Puck Off game is already running.");
                return;
            }
            if (participantIds == null || (participantIds.Count != 2 && participantIds.Count != 4))
            {
                Debug.LogWarning("[OWP] Puck Off requires exactly 2 or 4 participants.");
                return;
            }

            RefreshPlatforms();
            if (RedPlatform.Count == 0 || BluePlatform.Count == 0)
            {
                Debug.LogWarning("[OWP] Puck Off can't start: RedTeamPlatform or BlueTeamPlatform collider is missing.");
                foreach (ulong id in participantIds)
                    Feedback(id, "Puck Off can't start because a team platform is missing.");
                return;
            }

            Players.Clear();
            for (int i = 0; i < participantIds.Count; i++)
            {
                ulong id = participantIds[i];
                Player p = GameApi.Players.GetPlayerByClientId(id);
                if (p == null || p.PlayerBody == null)
                {
                    Players.Clear();
                    Debug.LogWarning("[OWP] Puck Off couldn't resolve participant " + id + ".");
                    foreach (ulong other in participantIds)
                        Feedback(other, "Puck Off couldn't start because a player isn't ready.");
                    return;
                }

                Team side;
                int slot;
                if (participantIds.Count == 2)
                {
                    side = i == 0 ? Team.Blue : Team.Red;
                    slot = 0;
                }
                else
                {
                    side = i >= 2 ? Team.Blue : Team.Red;
                    slot = i % 2;
                }
                Players.Add(id, new PlayerState
                {
                    ClientId = id,
                    Name = p.Username ?? "Player",
                    Side = side,
                    Slot = slot,
                    Spawn = GetSpawn(side, slot),
                    SpawnRotation = GetSpawnRotation(side),
                    NextOutCheckAbs = Time.time + CountdownSeconds + 1f,
                });
            }

            _startedAt = 0f;
            _countdownEndsAtAbs = Time.time + CountdownSeconds;
            _gameStarted = false;
            _nextHudAbs = 0f;
            _ending = false;
            PuckPlayerCollisionPairs.Clear();
            PlayerBodyCollisionPairs.Clear();
            PlayerRecords.CacheIdentities(Players.Keys);
            OpenWorldNetworkSync.SetActivityActive(LobbyKind.PuckOff, true);

            foreach (PlayerState s in Players.Values)
            {
                Player p = GameApi.Players.GetPlayerByClientId(s.ClientId);
                TeleportPlayer(p, s.Spawn, s.SpawnRotation);
                FreezeParticipant(p);
            }
            Announce("Puck Off starts in 5 seconds. Keep your team alive and knock the other team off its platform.");
            BroadcastHud();
        }

        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer || !IsActive) return;

            ApplyPlayerBodyCollisionRules();
            TeleportNonParticipantsOffPlatforms();
            ApplyPuckCollisionRules();
            foreach (Puck puck in GameApi.GetPucks())
                AttachPuckMonitor(puck);

            if (!_gameStarted)
            {
                if (Time.time < _countdownEndsAtAbs)
                {
                    if (Time.time >= _nextHudAbs)
                    {
                        _nextHudAbs = Time.time + HudInterval;
                        BroadcastHud();
                    }
                    return;
                }
                _gameStarted = true;
                _startedAt = Time.time;
                foreach (PlayerState s in Players.Values)
                {
                    Player p = GameApi.Players.GetPlayerByClientId(s.ClientId);
                    UnfreezeParticipant(p);
                    if (p != null) SpawnPuck(p);
                }
                Announce("Go!");
                BroadcastHud();
            }

            foreach (PlayerState s in Players.Values)
            {
                if (s.Disconnected) continue;
                Player p = GameApi.Players.GetPlayerByClientId(s.ClientId);
                if (p == null || p.PlayerBody == null)
                {
                    s.Disconnected = true;
                    s.Lives = 0;
                    continue;
                }
                AttachPuckMonitor(PerPlayerConfigManager.EnsurePuckFor(p));
                if (s.Lives <= 0) continue;

                if (s.RespawnAtAbs > 0f)
                {
                    if (Time.time >= s.RespawnAtAbs)
                    {
                        TeleportPlayer(p, s.Spawn, s.SpawnRotation);
                        SpawnPuck(p);
                        s.ImmuneUntilAbs = Time.time + HitImmunitySeconds;
                        s.NextOutCheckAbs = s.ImmuneUntilAbs;
                        s.RespawnAtAbs = 0f;
                    }
                }
                else if (Time.time >= s.NextOutCheckAbs && IsOutOfBounds(p.PlayerBody.transform.position, s.Side))
                {
                    s.Lives--;
                    s.RespawnAtAbs = Time.time + RespawnDelaySeconds;
                    Announce(s.Name + " fell off their platform (" + s.Lives + " lives left).");
                }
            }

            if (!TryEndIfTeamEliminated() && Time.time >= _nextHudAbs)
            {
                _nextHudAbs = Time.time + HudInterval;
                BroadcastHud();
            }
        }

        // Ends the game when a team is out: the other team wins, or a draw
        // if both are out.  Returns true when the game ended.
        private static bool TryEndIfTeamEliminated()
        {
            bool redOut = TeamEliminated(Team.Red);
            bool blueOut = TeamEliminated(Team.Blue);
            if (!redOut && !blueOut) return false;
            EndGame(redOut && blueOut ? (Team?)null : redOut ? Team.Blue : Team.Red);
            return true;
        }

        /// <summary>/owp_spawn during Puck Off: respawn the player's puck on their own platform.</summary>
        public static bool SpawnPuckForParticipant(Player player, bool overStick)
        {
            if (!NetworkRoles.IsServer || player == null || !_gameStarted) return false;
            if (!Players.TryGetValue(player.OwnerClientId, out var s) || s.Lives <= 0) return false;
            return SpawnPuck(player, overStick);
        }

        public static Vector3 GetPuckSpawnPosition(Player player)
        {
            if (player == null || player.PlayerBody == null) return Vector3.zero;
            if (!Players.TryGetValue(player.OwnerClientId, out var s)) return player.PlayerBody.transform.position;
            return ClampToOwnPlatform(GetForwardPuckSpawnPosition(player), s.Side);
        }

        // The overStick flag is accepted for /owp_spawn parity; Puck Off
        // always places the puck in front of the player on their platform.
        private static bool SpawnPuck(Player player, bool overStick = false)
        {
            if (player == null || player.PlayerBody == null || !Players.TryGetValue(player.OwnerClientId, out var s))
                return false;
            Puck puck = PerPlayerConfigManager.EnsurePuckFor(player);
            if (puck == null || puck.Rigidbody == null) return false;
            Vector3 pos = ClampToOwnPlatform(GetForwardPuckSpawnPosition(player), s.Side);
            PerPlayerConfigManager.TeleportPuck(player, pos, Vector3.zero, Vector3.zero);
            AttachPuckMonitor(puck);
            return true;
        }

        private static Vector3 ClampToOwnPlatform(Vector3 desired, Team side) =>
            IsDirectlyAbovePlatform(desired, PlatformFor(side)) ? desired : GetNearestPlatformSpawnPosition(desired, side);

        private static Vector3 GetForwardPuckSpawnPosition(Player player)
        {
            Vector3 forward = player.PlayerBody.transform.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.001f) forward = Vector3.forward;
            return player.PlayerBody.transform.position + forward.normalized * PuckForwardOffset;
        }

        private static void AttachPuckMonitor(Puck puck)
        {
            if (puck == null || !NetworkRoles.IsServer) return;
            if (puck.GetComponent<PuckOffPuckCollisionMonitor>() == null)
                puck.gameObject.AddComponent<PuckOffPuckCollisionMonitor>();
        }

        /// <summary>
        /// A participant's puck hit something.  If it was an opposing,
        /// non-immune player's body, give that body the puck's pre-impact
        /// velocity: that's the knock-off.
        /// </summary>
        internal static void HandlePuckCollision(Puck puck, Collider hitCollider, Vector3 previousVelocity)
        {
            if (!NetworkRoles.IsServer || !IsActive || !_gameStarted || puck == null || hitCollider == null) return;
            if (!PerPlayerConfigManager.TryGetPuckOwner(puck, out ulong ownerId)) return;
            if (!Players.TryGetValue(ownerId, out var shooter) || shooter.Disconnected || shooter.Lives <= 0) return;

            foreach (PlayerState target in Players.Values)
            {
                if (target.Disconnected || target.Lives <= 0 || Time.time < target.ImmuneUntilAbs || target.Side == shooter.Side)
                    continue;
                Player p = GameApi.Players.GetPlayerByClientId(target.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                Transform hit = hitCollider.transform;
                Transform body = p.PlayerBody.transform;
                if (hit != body && !hit.IsChildOf(body)) continue;
                Rigidbody rb = p.PlayerBody.GetComponent<Rigidbody>();
                if (rb != null) rb.linearVelocity = previousVelocity;
                break;
            }
        }

        // Each participant's puck ignores teammates (and, before the start,
        // everyone); after the start it still hits the opposing team.
        private static void ApplyPuckCollisionRules()
        {
            PuckPlayerCollisionPairs.BeginFrame();
            foreach (Puck puck in GameApi.GetPucks())
            {
                if (puck == null || puck.IceCollider == null) continue;
                PlayerState owner = null;
                bool liveOwner = PerPlayerConfigManager.TryGetPuckOwner(puck, out ulong ownerId)
                                 && Players.TryGetValue(ownerId, out owner)
                                 && !owner.Disconnected && owner.Lives > 0;
                foreach (PlayerState s in Players.Values)
                {
                    if (s.Disconnected || s.Lives <= 0) continue;
                    if (_gameStarted && liveOwner && owner.Side != s.Side) continue;
                    Player p = GameApi.Players.GetPlayerByClientId(s.ClientId);
                    if (p == null || p.PlayerBody == null) continue;
                    foreach (Collider c in p.PlayerBody.GetComponentsInChildren<Collider>(true))
                        PuckPlayerCollisionPairs.Want(puck.IceCollider, c);
                }
            }
            PuckPlayerCollisionPairs.EndFrame();
        }

        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer || !Players.TryGetValue(clientId, out var s) || s.Disconnected) return;
            s.Disconnected = true;
            s.Lives = 0;
            if (voluntary)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
            }
            Announce(s.Name + " is out of Puck Off.");
            TryEndIfTeamEliminated();
        }

        public static void Cancel(ulong callerId)
        {
            if (!IsActive) return;
            bool isPlayer = Players.ContainsKey(callerId);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off admin check failed: " + ex.Message); }
            if (!isPlayer && !isAdmin)
            {
                Feedback(callerId, "Only a participant or admin can cancel Puck Off.");
                return;
            }
            Announce("Puck Off cancelled.");
            EndGame(null, applyMmr: false);
        }

        public static void ForceCancel()
        {
            if (!IsActive) return;
            Announce("Puck Off cancelled because the open world is closing.");
            EndGame(null, applyMmr: false);
        }

        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec, out List<string> names, out string scoreText)
        {
            mode = 0;
            elapsedSec = IsActive && _gameStarted ? Mathf.Max(0, Mathf.FloorToInt(Time.time - _startedAt)) : 0;
            names = null;
            scoreText = null;
            if (!IsActive) return false;
            names = new List<string>(Players.Count);
            scoreText = _gameStarted
                ? BuildLifeText()
                : "Starts in " + Mathf.Max(0, Mathf.CeilToInt(_countdownEndsAtAbs - Time.time)) + "s | " + BuildLifeText();
            foreach (PlayerState s in Players.Values) names.Add(s.Name);
            return true;
        }

        private static void EndGame(Team? winner, bool applyMmr = true)
        {
            if (_ending || Players.Count == 0) return;
            _ending = true;

            foreach (PlayerState s in Players.Values)
            {
                double result = winner.HasValue && s.Side == winner.Value ? 1.0 : 0.0;
                Pucklympics.RecordEventResult(LobbyKind.PuckOff, s.ClientId, result);
            }

            PuckPlayerCollisionPairs.Clear();
            PlayerBodyCollisionPairs.Clear();
            foreach (PlayerState s in Players.Values)
                UnfreezeParticipant(GameApi.Players.GetPlayerByClientId(s.ClientId));

            Announce(winner.HasValue ? winner.Value + " team wins Puck Off!" : "Puck Off ended in a draw.");

            if (applyMmr && winner.HasValue)
            {
                var winners = new List<ulong>();
                var losers = new List<ulong>();
                foreach (PlayerState s in Players.Values)
                    (s.Side == winner.Value ? winners : losers).Add(s.ClientId);
                var placements = new List<ulong[]>(2) { winners.ToArray(), losers.ToArray() };
                foreach (string line in PlayerRecords.ApplyMmrPlacements(MmrCategory.PuckOff, placements))
                    Announce(line);
            }

            foreach (PlayerState s in Players.Values)
            {
                try { OpenWorldNetworkSync.SendActivityToClient(s.ClientId, false, null, 0f); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off HUD cleanup failed: " + ex.Message); }
            }
            try { OpenWorldNetworkSync.SetActivityActive(LobbyKind.PuckOff, false); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off activity cleanup failed: " + ex.Message); }
            try { ActivityLobby.OnActivityEnded(LobbyKind.PuckOff); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off queue release failed: " + ex.Message); }

            foreach (Puck puck in GameApi.GetPucks())
            {
                if (puck == null) continue;
                var monitor = puck.GetComponent<PuckOffPuckCollisionMonitor>();
                if (monitor == null) continue;
                monitor.enabled = false;
                UnityEngine.Object.Destroy(monitor);
            }

            Players.Clear();
            _startedAt = 0f;
            _countdownEndsAtAbs = 0f;
            _gameStarted = false;
            _nextHudAbs = 0f;
            _ending = false;
        }

        // Participants pass through every other player body (each other and
        // bystanders); only pucks push them.
        private static void ApplyPlayerBodyCollisionRules()
        {
            PlayerBodyCollisionPairs.BeginFrame();
            BodyPlayers.Clear();
            foreach (Player p in GameApi.Players.GetPlayers())
                if (p != null && p.PlayerBody != null) BodyPlayers.Add(p);
            while (BodyColliders.Count < BodyPlayers.Count) BodyColliders.Add(new List<Collider>(8));
            for (int i = 0; i < BodyPlayers.Count; i++)
            {
                BodyColliders[i].Clear();
                BodyPlayers[i].PlayerBody.GetComponentsInChildren(true, BodyColliders[i]);
            }
            for (int a = 0; a < BodyPlayers.Count; a++)
            {
                bool aIn = Players.ContainsKey(BodyPlayers[a].OwnerClientId);
                for (int b = a + 1; b < BodyPlayers.Count; b++)
                {
                    if (!aIn && !Players.ContainsKey(BodyPlayers[b].OwnerClientId)) continue;
                    List<Collider> colsA = BodyColliders[a];
                    List<Collider> colsB = BodyColliders[b];
                    for (int m = 0; m < colsA.Count; m++)
                        for (int n = 0; n < colsB.Count; n++)
                            PlayerBodyCollisionPairs.Want(colsA[m], colsB[n]);
                }
            }
            PlayerBodyCollisionPairs.EndFrame();
        }

        private static void BroadcastHud()
        {
            string timeText = _gameStarted
                ? "PUCK OFF · " + FormatTime(Time.time - _startedAt)
                : "STARTS IN " + Mathf.Max(0, Mathf.CeilToInt(_countdownEndsAtAbs - Time.time));
            string lives = BuildHudLifeText();
            foreach (PlayerState s in Players.Values)
            {
                try { OpenWorldNetworkSync.SendScoreActivityToClient(s.ClientId, lives, timeText, (byte)LobbyKind.PuckOff); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off HUD broadcast failed: " + ex.Message); }
            }
        }

        private static string BuildLifeText()
        {
            var parts = new List<string>(Players.Count);
            foreach (PlayerState s in Players.Values)
            {
                string text = s.Name + ": " + s.Lives + (s.Lives == 1 ? " life" : " lives");
                if (s.RespawnAtAbs > 0f)
                    text += " (respawning in " + Mathf.Max(0, Mathf.CeilToInt(s.RespawnAtAbs - Time.time)) + "s)";
                parts.Add(text);
            }
            return string.Join(" | ", parts);
        }

        private static string BuildHudLifeText()
        {
            var parts = new List<string>(Players.Count);
            foreach (PlayerState s in Players.Values)
            {
                string color = s.Lives <= 0 ? "#999999" : s.Lives == 1 ? "#FF5252" : s.Lives == 2 ? "#FFD43B" : "#33FF66";
                string text = "<color=" + color + ">" + s.Name + " " + s.Lives;
                if (s.RespawnAtAbs > 0f)
                    text += " (respawning in " + Mathf.Max(0, Mathf.CeilToInt(s.RespawnAtAbs - Time.time)) + "s)";
                parts.Add(text + "</color>");
            }
            return string.Join(" · ", parts);
        }

        private static bool TeamEliminated(Team side)
        {
            foreach (PlayerState s in Players.Values)
                if (s.Side == side && !s.Disconnected && s.Lives > 0) return false;
            return true;
        }

        private static void RefreshPlatforms()
        {
            RedPlatform.Clear();
            BluePlatform.Clear();
            foreach (Transform t in UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (t == null) continue;
                if (t.name.IndexOf("RedTeamPlatform", StringComparison.OrdinalIgnoreCase) >= 0)
                    AddPlatformColliders(t, RedPlatform);
                if (t.name.IndexOf("BlueTeamPlatform", StringComparison.OrdinalIgnoreCase) >= 0)
                    AddPlatformColliders(t, BluePlatform);
            }
        }

        private static void AddPlatformColliders(Transform root, List<Collider> destination)
        {
            foreach (Collider c in root.GetComponentsInChildren<Collider>(true))
                if (c != null && c.enabled && !destination.Contains(c)) destination.Add(c);
        }

        private static Vector3 GetSpawn(Team side, int slot)
        {
            if (side == Team.Blue)
                return slot == 0 ? new Vector3(-150.5f, 5f, 37.746f) : new Vector3(-155f, 5f, 42.83f);
            return slot == 0 ? new Vector3(-166.5f, 5f, 32.48f) : new Vector3(-160f, 5f, 26.6f);
        }

        private static Quaternion GetSpawnRotation(Team side) =>
            Quaternion.AngleAxis(side == Team.Blue ? -90f : 90f, Vector3.up);

        private static List<Collider> PlatformFor(Team side) => side == Team.Red ? RedPlatform : BluePlatform;

        private static void TeleportNonParticipantsOffPlatforms()
        {
            foreach (Player p in GameApi.Players.GetPlayers())
            {
                if (p == null || p.PlayerBody == null || Players.ContainsKey(p.OwnerClientId)) continue;
                Vector3 pos = p.PlayerBody.transform.position;
                if (IsDirectlyAbovePlatform(pos, RedPlatform) || IsDirectlyAbovePlatform(pos, BluePlatform))
                    TeleportPlayer(p, HostingPromptCenter, Quaternion.identity);
            }
        }

        private static bool IsDirectlyAbovePlatform(Vector3 position, List<Collider> platform)
        {
            var down = new Ray(position + Vector3.up * 0.05f, Vector3.down);
            foreach (Collider c in platform)
            {
                if (c == null || !c.enabled) continue;
                if (c.Raycast(down, out RaycastHit hit, 100f) && hit.point.y <= position.y + 0.01f) return true;
            }
            return false;
        }

        // Closest point on the team's platform top, kept a little inside its edges.
        private static Vector3 GetNearestPlatformSpawnPosition(Vector3 desired, Team side)
        {
            Vector3 best = desired;
            float bestDist = float.PositiveInfinity;
            foreach (Collider c in PlatformFor(side))
            {
                if (c == null || !c.enabled) continue;
                Bounds b = c.bounds;
                Vector3 closest = c.ClosestPoint(new Vector3(desired.x, b.max.y + 0.5f, desired.z));
                float insetX = Mathf.Min(0.25f, b.extents.x * 0.5f);
                float insetZ = Mathf.Min(0.25f, b.extents.z * 0.5f);
                var candidate = new Vector3(
                    Mathf.Clamp(closest.x, b.min.x + insetX, b.max.x - insetX),
                    b.max.y + 0.5f,
                    Mathf.Clamp(closest.z, b.min.z + insetZ, b.max.z - insetZ));
                float dx = candidate.x - desired.x;
                float dz = candidate.z - desired.z;
                float d = dx * dx + dz * dz;
                if (d < bestDist)
                {
                    best = candidate;
                    bestDist = d;
                }
            }
            return best;
        }

        // Out = more than PlatformDistanceLimit (horizontally) from the team
        // platform, or more than PlatformBelowTolerance below its underside.
        private static bool IsOutOfBounds(Vector3 position, Team side)
        {
            float nearestSq = float.PositiveInfinity;
            float lowestBottom = float.PositiveInfinity;
            foreach (Collider c in PlatformFor(side))
            {
                if (c == null || !c.enabled) continue;
                Vector3 d = c.ClosestPoint(position) - position;
                d.y = 0f;
                nearestSq = Mathf.Min(nearestSq, d.sqrMagnitude);
                lowestBottom = Mathf.Min(lowestBottom, c.bounds.min.y);
            }
            return position.y < lowestBottom - PlatformBelowTolerance
                || nearestSq > PlatformDistanceLimit * PlatformDistanceLimit;
        }

        private static void TeleportPlayer(Player player, Vector3 position, Quaternion rotation)
        {
            if (player == null || player.PlayerBody == null) return;
            try { GameApi.TeleportPlayerBody(player.PlayerBody, position, rotation); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off teleport failed: " + ex.Message); }
        }

        private static void FreezeParticipant(Player player)
        {
            if (player == null || player.PlayerBody == null) return;
            try { player.PlayerBody.Server_Freeze(CountdownFreezeConstraints); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off participant freeze failed: " + ex.Message); }
        }

        private static void UnfreezeParticipant(Player player)
        {
            if (player == null || player.PlayerBody == null) return;
            try { player.PlayerBody.Server_Unfreeze(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Puck Off participant unfreeze failed: " + ex.Message); }
        }

        private static string FormatTime(float seconds)
        {
            int s = Mathf.Max(0, Mathf.FloorToInt(seconds));
            return (s / 60).ToString("D2") + ":" + (s % 60).ToString("D2");
        }

        private static void Feedback(ulong id, string message) =>
            PuckAttackBehaviour.Instance?.SendOwpFeedbackPublic(message, id);

        private static void FeedbackAll(string message)
        {
            foreach (PlayerState s in Players.Values) Feedback(s.ClientId, message);
        }

        private static void Announce(string message) => FeedbackAll(message);
    }
}
