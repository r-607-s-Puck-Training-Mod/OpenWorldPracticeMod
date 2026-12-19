using System;
using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Parkour race (up to 4 players): race from the start pad to the
    /// "PFinish" platform past the second building.  Server-authoritative:
    /// racers finish by standing above PFinish; first finisher opens a 60 s
    /// window for the rest, with a 150 s hard timeout.  Racers get unlimited
    /// stamina (see PlayerBody_FixedUpdate_Patch), can respawn at the start
    /// when they fall to the ground, and on every client are drawn
    /// half-transparent, headless and non-colliding with other players.
    /// 2+ racers make the race MMR-rated.
    /// </summary>
    public static class ParkourMinigame
    {
        private enum RaceState { Idle, Countdown, Running, Ending }

        private sealed class Racer
        {
            public ulong ClientId;
            public string Name;
            public float FinishTimeAbs;
            public bool Finished;
            public bool Dnf;
        }

        private sealed class FadedRenderer
        {
            public Material[] Original;
            public Material[] Faded;
        }

        public static readonly Vector3 SpawnPosition = new Vector3(-121.73f, 1f, 16.8f);
        public const float QueueRadius = 5f;
        public const int MaxPlayers = 4;

        // A racer below this height has fallen back to the ground: offer a respawn.
        private static readonly float RespawnPromptMaxY = SpawnPosition.y + 0.5f;

        private const string FinishObjectName = "PFinish";
        private const string ObjectiveText = "Make It To the Plateform Past The Second Building";
        private const float CountdownSeconds = 5f;
        private const float RaceTimeoutSeconds = 150f;
        private const float FirstPlaceFinishWindowSeconds = 60f;
        private const float ResultsLingerSeconds = 5f;
        private const float HudBroadcastInterval = 0.25f;
        private const float MmrTieToleranceSeconds = 0.01f;
        private const float PlayerOpacity = 0.5f;

        private const RigidbodyConstraints CountdownFreezeConstraints =
            RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ
            | RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;

        private static readonly Quaternion SpawnRotation = Quaternion.Euler(0f, -90f, 0f);

        private static readonly Dictionary<ulong, Racer> Racers = new Dictionary<ulong, Racer>();
        private static readonly Dictionary<ulong, float> OriginalStamina = new Dictionary<ulong, float>();
        private static readonly HashSet<ulong> ClientParticipantIds = new HashSet<ulong>();
        private static readonly Dictionary<Renderer, FadedRenderer> FadedRenderers = new Dictionary<Renderer, FadedRenderer>();
        private static readonly Dictionary<ulong, Transform> HeadTransforms = new Dictionary<ulong, Transform>();
        private static readonly Dictionary<Renderer, bool> HiddenHeadRenderers = new Dictionary<Renderer, bool>();
        private static readonly IgnoreCollisionSet BodyCollisionPairs = new IgnoreCollisionSet();
        private static readonly List<Player> PlayerScratch = new List<Player>(8);
        private static readonly List<List<Collider>> ColliderScratch = new List<List<Collider>>(8);

        private static RaceState _state;
        private static Transform _finishTransform;
        private static Collider[] _finishColliders = Array.Empty<Collider>();
        private static Renderer[] _finishRenderers = Array.Empty<Renderer>();
        private static float _startedAtAbs;
        private static float _countdownEndsAtAbs;
        private static float _firstPlaceFinishDeadlineAbs;
        private static float _resultsEndAbs;
        private static float _nextHudBroadcastAbs;
        private static bool _mmrEligible;

        public static bool IsActive => _state != RaceState.Idle;
        public static bool IsFinishAvailable => GameObject.Find(FinishObjectName) != null;

        public static bool IsParticipant(ulong clientId) => Racers.ContainsKey(clientId);

        public static bool IsAtRespawnPromptPosition(Vector3 position) => position.y < RespawnPromptMaxY;

        public static List<ulong> GetParticipantIds() => new List<ulong>(Racers.Keys);

        /// <summary>Client side: who is racing, from the server's participant broadcast.</summary>
        public static void ApplyParticipantSnapshot(IList<ulong> clientIds)
        {
            ClientParticipantIds.Clear();
            HeadTransforms.Clear();
            if (clientIds == null) return;
            for (int i = 0; i < clientIds.Count; i++) ClientParticipantIds.Add(clientIds[i]);
        }

        public static void ResetClientVisuals()
        {
            ClientParticipantIds.Clear();
            HeadTransforms.Clear();
            BodyCollisionPairs.Clear();
            RestoreOpacity();
            RestoreHiddenHeads();
        }

        public static void Start(IList<ulong> participantIds)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state != RaceState.Idle)
            {
                FeedbackAll("A Parkour race is already running.");
                return;
            }
            if (participantIds == null || participantIds.Count == 0)
            {
                Debug.LogWarning("[OWP] ParkourMinigame.Start received no participants.");
                return;
            }

            GameObject finish = GameObject.Find(FinishObjectName);
            if (finish == null)
            {
                Debug.LogWarning("[OWP] Parkour race could not start: scene object '" + FinishObjectName + "' was not found.");
                foreach (ulong id in participantIds)
                    Feedback(id, "Parkour can't start because the PFinish object isn't available.");
                return;
            }
            _finishTransform = finish.transform;
            CacheFinishGeometry(finish);

            Racers.Clear();
            foreach (ulong id in participantIds)
            {
                if (Racers.ContainsKey(id)) continue;
                if (Racers.Count >= MaxPlayers) break;
                Player p = GameApi.Players.GetPlayerByClientId(id);
                if (p == null || p.PlayerBody == null)
                {
                    Debug.LogWarning("[OWP] ParkourMinigame.Start couldn't resolve player " + id + ".");
                    continue;
                }
                Racers[id] = new Racer { ClientId = id, Name = p.Username ?? "Player" };
            }
            if (Racers.Count == 0)
            {
                foreach (ulong id in participantIds)
                    Feedback(id, "Couldn't resolve any Parkour participants. Try again.");
                return;
            }

            OriginalStamina.Clear();
            foreach (Racer r in Racers.Values)
            {
                Player p = GameApi.Players.GetPlayerByClientId(r.ClientId);
                if (p != null && p.PlayerBody != null)
                    OriginalStamina[r.ClientId] = GameApi.GetStamina(p.PlayerBody);
            }

            PlayerRecords.CacheIdentities(Racers.Keys);
            _mmrEligible = Racers.Count >= 2;
            _startedAtAbs = 0f;
            _firstPlaceFinishDeadlineAbs = 0f;
            _countdownEndsAtAbs = Time.time + CountdownSeconds;
            _state = RaceState.Countdown;
            _nextHudBroadcastAbs = 0f;

            foreach (Racer r in Racers.Values)
                TeleportPlayer(GameApi.Players.GetPlayerByClientId(r.ClientId), SpawnPosition, SpawnRotation);
            FreezeParticipantsForCountdown();
            OpenWorldNetworkSync.BroadcastParkourParticipants(GetParticipantIds());
            OpenWorldNetworkSync.SetActivityActive(LobbyKind.Parkour, true);
            Announce("Parkour race starts in 5 seconds.");
            BroadcastHud();
        }

        public static void Update_Server()
        {
            if (!NetworkRoles.IsServer) return;

            if (_state == RaceState.Countdown)
            {
                float now = Time.time;
                if (now >= _countdownEndsAtAbs)
                {
                    UnfreezeParticipants();
                    _startedAtAbs = now;
                    _state = RaceState.Running;
                    _nextHudBroadcastAbs = 0f;
                    Announce("Go!");
                    BroadcastHud();
                }
                else if (now >= _nextHudBroadcastAbs)
                {
                    _nextHudBroadcastAbs = now + HudBroadcastInterval;
                    BroadcastHud();
                }
            }
            else if (_state == RaceState.Running)
            {
                float now = Time.time;
                if (_finishTransform == null)
                {
                    GameObject finish = GameObject.Find(FinishObjectName);
                    if (finish != null)
                    {
                        _finishTransform = finish.transform;
                        CacheFinishGeometry(finish);
                    }
                }

                foreach (Racer r in Racers.Values)
                {
                    if (r.Finished || r.Dnf) continue;
                    Player p = GameApi.Players.GetPlayerByClientId(r.ClientId);
                    if (p == null || p.PlayerBody == null)
                    {
                        r.Dnf = true;
                        Announce(r.Name + " is out of the Parkour race.");
                    }
                    else if (_finishTransform != null && IsAboveFinish(p.PlayerBody.transform.position))
                    {
                        r.Finished = true;
                        r.FinishTimeAbs = now;
                        PlayerRecords.UpdateParkourBestTime(r.ClientId, r.FinishTimeAbs - _startedAtAbs);
                        if (_firstPlaceFinishDeadlineAbs <= 0f)
                            _firstPlaceFinishDeadlineAbs = now + FirstPlaceFinishWindowSeconds;
                        Announce(r.Name + " finished Parkour in " + FormatTime(r.FinishTimeAbs - _startedAtAbs) + ".");
                    }
                    else if (now - _startedAtAbs >= RaceTimeoutSeconds
                             || (_firstPlaceFinishDeadlineAbs > 0f && now >= _firstPlaceFinishDeadlineAbs))
                    {
                        r.Dnf = true;
                        Announce(r.Name + " timed out in Parkour.");
                    }
                }

                CheckAllDone();
                if (_state == RaceState.Running && now >= _nextHudBroadcastAbs)
                {
                    _nextHudBroadcastAbs = now + HudBroadcastInterval;
                    BroadcastHud();
                }
            }
            else if (_state == RaceState.Ending && Time.time >= _resultsEndAbs)
            {
                FinalizeRace();
            }
        }

        public static bool CanRespawn(ulong clientId)
        {
            if (_state != RaceState.Running) return false;
            if (!Racers.TryGetValue(clientId, out var r) || r.Finished || r.Dnf) return false;
            Player p = GameApi.Players.GetPlayerByClientId(clientId);
            return p != null && p.PlayerBody != null && IsAtRespawnPromptPosition(p.PlayerBody.transform.position);
        }

        public static void Respawn(ulong clientId)
        {
            if (!NetworkRoles.IsServer || !CanRespawn(clientId)) return;
            Player p = GameApi.Players.GetPlayerByClientId(clientId);
            if (p == null || p.PlayerBody == null) return;
            TeleportPlayer(p, SpawnPosition, SpawnRotation);
            Feedback(clientId, "Respawned at the Parkour start.");
        }

        /// <param name="voluntary">True when the player left the race (vs. disconnecting).</param>
        public static void OnClientDisconnect(ulong clientId, bool voluntary = false)
        {
            if (!NetworkRoles.IsServer || !Racers.TryGetValue(clientId, out var r)) return;

            if (voluntary)
            {
                InvokeServerUnfreezeForClient(clientId);
                RestoreParticipantStamina(clientId);
                Racers.Remove(clientId);
                _mmrEligible = false;
                try { OpenWorldNetworkSync.SendActivityToClient(clientId, false, null, 0f); } catch { }
                OpenWorldNetworkSync.BroadcastParkourParticipants(GetParticipantIds());
                Announce(r.Name + " left the Parkour race.");
            }
            else if (!r.Finished && !r.Dnf)
            {
                r.Dnf = true;
                Announce(r.Name + " is out of the Parkour race.");
            }

            if (Racers.Count == 0) FinalizeRace();
            else CheckAllDone();
        }

        public static void Cancel(ulong callerId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_state == RaceState.Idle)
            {
                Feedback(callerId, "No Parkour race running.");
                return;
            }
            bool isRacer = Racers.ContainsKey(callerId);
            bool isAdmin = false;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(callerId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour admin lookup failed: " + ex.Message); }
            if (!isRacer && !isAdmin)
            {
                Feedback(callerId, "Only a participant or admin can cancel Parkour.");
                return;
            }
            Announce("Parkour race cancelled.");
            if (!isRacer) Feedback(callerId, "Parkour race cancelled.");
            FinalizeRace();
        }

        public static void ForceCancel()
        {
            if (!NetworkRoles.IsServer || _state == RaceState.Idle) return;
            Announce("Parkour race cancelled.");
            FinalizeRace();
        }

        /// <summary>
        /// Every client, every frame: hide heads (so they don't block the
        /// first-person view on tight jumps), fade racers to half opacity and
        /// stop racers colliding with other players.
        /// </summary>
        public static void TickClientVisuals()
        {
            bool active = IsActive || OpenWorldNetworkSync.IsActivityActive(LobbyKind.Parkour);
            BodyCollisionPairs.BeginFrame();
            if (active)
            {
                PlayerScratch.Clear();
                foreach (Player p in GameApi.Players.GetPlayers())
                    if (p != null) PlayerScratch.Add(p);
                EnsureColliderScratch(PlayerScratch.Count);

                for (int i = 0; i < PlayerScratch.Count; i++)
                {
                    Player p = PlayerScratch[i];
                    ColliderScratch[i].Clear();
                    if (p.PlayerBody == null) continue;
                    p.PlayerBody.GetComponentsInChildren(true, ColliderScratch[i]);
                    bool racer = IsParkourParticipant(p.OwnerClientId);

                    Transform head = FindHeadTransform(p);
                    if (head != null)
                    {
                        HideHead(head);
                        if (racer) ApplyOpacity(head);
                        foreach (Collider c in head.GetComponentsInChildren<Collider>(true))
                            if (c != null && !ColliderScratch[i].Contains(c)) ColliderScratch[i].Add(c);
                    }
                    if (racer)
                    {
                        ApplyOpacity(p);
                        ApplyOpacity(p.PlayerBody);
                        if (p.Stick != null) ApplyOpacity(p.Stick);
                        if (p.StickPositioner != null) ApplyOpacity(p.StickPositioner);
                    }
                }

                for (int a = 0; a < PlayerScratch.Count; a++)
                {
                    List<Collider> colsA = ColliderScratch[a];
                    for (int b = a + 1; b < PlayerScratch.Count; b++)
                    {
                        if (!IsParkourParticipant(PlayerScratch[a].OwnerClientId)
                            && !IsParkourParticipant(PlayerScratch[b].OwnerClientId))
                            continue;
                        List<Collider> colsB = ColliderScratch[b];
                        for (int m = 0; m < colsA.Count; m++)
                            for (int n = 0; n < colsB.Count; n++)
                                BodyCollisionPairs.Want(colsA[m], colsB[n]);
                    }
                }
            }
            BodyCollisionPairs.EndFrame();

            if (!active)
            {
                HeadTransforms.Clear();
                RestoreOpacity();
                RestoreHiddenHeads();
            }
        }

        private static bool IsParkourParticipant(ulong clientId) =>
            Racers.ContainsKey(clientId) || ClientParticipantIds.Contains(clientId);

        // Breadth-first search for a child named "Head", preferring one that
        // carries a mesh renderer.  Cached per client.
        private static Transform FindHeadTransform(Player player)
        {
            if (player == null || player.PlayerBody == null) return null;
            ulong owner = player.OwnerClientId;
            if (HeadTransforms.TryGetValue(owner, out var cached) && cached != null) return cached;

            Transform root = player.PlayerBody.transform;
            Transform firstHead = null;
            var queue = new Queue<Transform>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                Transform t = queue.Dequeue();
                if (t != root && string.Equals(t.name, "Head", StringComparison.OrdinalIgnoreCase))
                {
                    if (firstHead == null) firstHead = t;
                    Renderer r = t.GetComponent<Renderer>();
                    if (r is MeshRenderer || r is SkinnedMeshRenderer)
                    {
                        HeadTransforms[owner] = t;
                        return t;
                    }
                }
                for (int i = 0; i < t.childCount; i++) queue.Enqueue(t.GetChild(i));
            }
            if (firstHead != null) HeadTransforms[owner] = firstHead;
            return firstHead;
        }

        private static void EnsureColliderScratch(int count)
        {
            while (ColliderScratch.Count < count) ColliderScratch.Add(new List<Collider>(8));
        }

        private static void HideHead(Transform head)
        {
            foreach (Renderer r in head.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (!HiddenHeadRenderers.ContainsKey(r)) HiddenHeadRenderers.Add(r, r.enabled);
                r.enabled = false;
            }
        }

        private static void RestoreHiddenHeads()
        {
            foreach (var kv in HiddenHeadRenderers)
                if (kv.Key != null) kv.Key.enabled = kv.Value;
            HiddenHeadRenderers.Clear();
        }

        private static void ApplyOpacity(Component root)
        {
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (!FadedRenderers.TryGetValue(r, out var faded))
                {
                    Material[] original = r.sharedMaterials;
                    var copies = new Material[original.Length];
                    for (int i = 0; i < original.Length; i++)
                    {
                        if (original[i] == null) continue;
                        copies[i] = new Material(original[i]);
                        MakeTransparent(copies[i]);
                    }
                    faded = new FadedRenderer { Original = original, Faded = copies };
                    FadedRenderers.Add(r, faded);
                }
                r.sharedMaterials = faded.Faded;
            }
        }

        // Switch a Lit/Unlit (URP) or Standard material to alpha blending.
        private static void MakeTransparent(Material m)
        {
            SetAlpha(m, "_Color");
            SetAlpha(m, "_BaseColor");
            SetAlpha(m, "_TintColor");
            if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
            if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
            if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
            if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            if (m.HasProperty("_SrcBlendAlpha")) m.SetFloat("_SrcBlendAlpha", (float)UnityEngine.Rendering.BlendMode.One);
            if (m.HasProperty("_DstBlendAlpha")) m.SetFloat("_DstBlendAlpha", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 0f);
            if (m.HasProperty("_AlphaClip")) m.SetFloat("_AlphaClip", 0f);
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            m.DisableKeyword("_ALPHATEST_ON");
            m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        }

        private static void SetAlpha(Material m, string property)
        {
            if (!m.HasProperty(property)) return;
            Color c = m.GetColor(property);
            c.a = PlayerOpacity;
            m.SetColor(property, c);
        }

        private static void RestoreOpacity()
        {
            foreach (var kv in FadedRenderers)
            {
                if (kv.Key != null) kv.Key.sharedMaterials = kv.Value.Original;
                if (kv.Value.Faded == null) continue;
                foreach (Material m in kv.Value.Faded)
                    if (m != null) UnityEngine.Object.Destroy(m);
            }
            FadedRenderers.Clear();
        }

        private static void CacheFinishGeometry(GameObject finish)
        {
            _finishColliders = finish.GetComponentsInChildren<Collider>(true);
            _finishRenderers = finish.GetComponentsInChildren<Renderer>(true);
        }

        // Standing on PFinish: a downward ray from the body hits one of its
        // colliders.  Falls back to the renderer footprint if it has none.
        private static bool IsAboveFinish(Vector3 position)
        {
            bool anyCollider = false;
            var down = new Ray(position, Vector3.down);
            for (int i = 0; i < _finishColliders.Length; i++)
            {
                Collider c = _finishColliders[i];
                if (c == null || !c.enabled) continue;
                anyCollider = true;
                Bounds b = c.bounds;
                if (position.y <= b.max.y) continue;
                float reach = position.y - b.min.y;
                if (reach > 0f && c.Raycast(down, out _, reach)) return true;
            }
            if (anyCollider) return false;

            for (int i = 0; i < _finishRenderers.Length; i++)
            {
                Renderer r = _finishRenderers[i];
                if (r == null || !r.enabled) continue;
                Bounds b = r.bounds;
                if (position.y > b.max.y && position.x >= b.min.x && position.x <= b.max.x
                    && position.z >= b.min.z && position.z <= b.max.z)
                    return true;
            }
            return false;
        }

        private static void TeleportPlayer(Player player, Vector3 position, Quaternion rotation)
        {
            if (player == null || player.PlayerBody == null) return;
            try { GameApi.TeleportPlayerBody(player.PlayerBody, position, rotation); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour teleport failed: " + ex.Message); }
        }

        private static void CheckAllDone()
        {
            if (_state != RaceState.Running) return;
            foreach (Racer r in Racers.Values)
                if (!r.Finished && !r.Dnf) return;
            EndRace();
        }

        private static void EndRace()
        {
            var finished = new List<Racer>();
            var dnf = new List<Racer>();
            foreach (Racer r in Racers.Values)
                (r.Finished ? finished : dnf).Add(r);
            finished.Sort((a, b) => a.FinishTimeAbs.CompareTo(b.FinishTimeAbs));

            Announce("─── Parkour Results ───");
            // Placement groups for MMR: finishers within the tie tolerance
            // share a place; all DNFs share last place.
            var placements = new List<ulong[]>();
            var group = new List<ulong>();
            float prev = float.NaN;
            for (int i = 0; i < finished.Count; i++)
            {
                Racer r = finished[i];
                float t = r.FinishTimeAbs - _startedAtAbs;
                Announce((i + 1) + ". " + r.Name + ": " + FormatTime(t));
                if (group.Count > 0 && Mathf.Abs(t - prev) >= MmrTieToleranceSeconds)
                {
                    placements.Add(group.ToArray());
                    group.Clear();
                }
                group.Add(r.ClientId);
                prev = t;
            }
            if (group.Count > 0) placements.Add(group.ToArray());
            if (dnf.Count > 0)
            {
                var last = new ulong[dnf.Count];
                for (int i = 0; i < dnf.Count; i++)
                {
                    last[i] = dnf[i].ClientId;
                    Announce("DNF: " + dnf[i].Name);
                }
                placements.Add(last);
            }

            if (_mmrEligible && Racers.Count >= 2)
                foreach (string line in PlayerRecords.ApplyMmrPlacements(MmrCategory.Parkour, placements))
                    Announce(line);

            _state = RaceState.Ending;
            _resultsEndAbs = Time.time + ResultsLingerSeconds;
            _nextHudBroadcastAbs = 0f;
            BroadcastHud();
        }

        private static void FinalizeRace()
        {
            if (_state == RaceState.Idle) return;

            if (_state == RaceState.Ending)
            {
                foreach (Racer r in Racers.Values)
                {
                    double result = r.Finished ? (double)(r.FinishTimeAbs - _startedAtAbs) : double.PositiveInfinity;
                    Pucklympics.RecordEventResult(LobbyKind.Parkour, r.ClientId, result);
                }
            }

            foreach (ulong id in new List<ulong>(OriginalStamina.Keys))
                RestoreParticipantStamina(id);

            foreach (Racer r in Racers.Values)
            {
                try { InvokeServerUnfreezeForClient(r.ClientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Parkour freeze cleanup failed: " + ex.Message); }
                try { OpenWorldNetworkSync.SendActivityToClient(r.ClientId, false, null, 0f); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Parkour HUD cleanup failed: " + ex.Message); }
            }
            OpenWorldNetworkSync.BroadcastParkourParticipants(new List<ulong>());
            try { OpenWorldNetworkSync.SetActivityActive(LobbyKind.Parkour, false); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour activity state cleanup failed: " + ex.Message); }
            try { ActivityLobby.OnActivityEnded(LobbyKind.Parkour); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour lobby queue release failed: " + ex.Message); }

            Racers.Clear();
            OriginalStamina.Clear();
            ClientParticipantIds.Clear();
            _finishTransform = null;
            _finishColliders = Array.Empty<Collider>();
            _finishRenderers = Array.Empty<Renderer>();
            _startedAtAbs = 0f;
            _countdownEndsAtAbs = 0f;
            _firstPlaceFinishDeadlineAbs = 0f;
            _resultsEndAbs = 0f;
            _nextHudBroadcastAbs = 0f;
            _mmrEligible = false;
            _state = RaceState.Idle;
            BodyCollisionPairs.Clear();
            RestoreOpacity();
            RestoreHiddenHeads();
        }

        private static void RestoreParticipantStamina(ulong clientId)
        {
            if (!OriginalStamina.TryGetValue(clientId, out float value)) return;
            OriginalStamina.Remove(clientId);
            Player p = GameApi.Players.GetPlayerByClientId(clientId);
            if (p == null || p.PlayerBody == null) return;
            try { GameApi.SetStamina(p.PlayerBody, value); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour stamina restore failed: " + ex.Message); }
        }

        private static void BroadcastHud()
        {
            float now = Time.time;
            foreach (Racer r in Racers.Values)
            {
                bool racing = (_state == RaceState.Countdown || _state == RaceState.Running) && !r.Finished && !r.Dnf;
                string phase, time;
                if (_state == RaceState.Countdown)
                {
                    phase = ObjectiveText;
                    time = Mathf.Max(0, Mathf.CeilToInt(_countdownEndsAtAbs - now)).ToString();
                }
                else if (r.Finished)
                {
                    phase = "FINISHED";
                    time = FormatTime(r.FinishTimeAbs - _startedAtAbs);
                }
                else if (r.Dnf)
                {
                    phase = "DNF";
                    time = FormatTime(now - _startedAtAbs);
                }
                else
                {
                    phase = ObjectiveText;
                    time = FormatTime(now - _startedAtAbs);
                }
                try
                {
                    OpenWorldNetworkSync.SendScoreActivityToClient(r.ClientId, phase, time,
                        racing ? (byte)LobbyKind.Parkour : byte.MaxValue);
                }
                catch (Exception ex) { Debug.LogWarning("[OWP] Parkour HUD broadcast failed: " + ex.Message); }
            }
        }

        private static void FreezeParticipantsForCountdown()
        {
            foreach (Racer r in Racers.Values)
            {
                Player p = GameApi.Players.GetPlayerByClientId(r.ClientId);
                if (p == null || p.PlayerBody == null) continue;
                try { p.PlayerBody.Server_Freeze(CountdownFreezeConstraints); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Parkour participant freeze failed: " + ex.Message); }
            }
        }

        private static void UnfreezeParticipants()
        {
            foreach (Racer r in Racers.Values) InvokeServerUnfreezeForClient(r.ClientId);
        }

        private static void InvokeServerUnfreezeForClient(ulong clientId)
        {
            Player p = GameApi.Players.GetPlayerByClientId(clientId);
            if (p == null || p.PlayerBody == null) return;
            try { p.PlayerBody.Server_Unfreeze(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Parkour participant unfreeze failed: " + ex.Message); }
        }

        /// <summary>Snapshot for the "running activities" list in the UI.</summary>
        public static bool TryGetRunningSnapshot(out byte mode, out int elapsedSec, out List<string> names, out string scoreText)
        {
            mode = 0;
            elapsedSec = _state != RaceState.Idle && _state != RaceState.Countdown
                ? Mathf.Max(0, Mathf.FloorToInt(Time.time - _startedAtAbs)) : 0;
            names = null;
            scoreText = null;
            if (_state == RaceState.Idle) return false;

            names = new List<string>(Racers.Count);
            var parts = new List<string>(Racers.Count);
            foreach (Racer r in Racers.Values)
            {
                names.Add(r.Name);
                string status = _state == RaceState.Countdown
                    ? Mathf.Max(0, Mathf.CeilToInt(_countdownEndsAtAbs - Time.time)).ToString()
                    : r.Finished ? FormatTime(r.FinishTimeAbs - _startedAtAbs)
                    : r.Dnf ? "DNF"
                    : FormatTime(Time.time - _startedAtAbs);
                parts.Add(r.Name + " " + status);
            }
            scoreText = string.Join(" · ", parts);
            return true;
        }

        private static string FormatTime(float seconds)
        {
            if (seconds < 0f) seconds = 0f;
            int ms = Mathf.FloorToInt(seconds * 1000f);
            int minutes = ms / 60000;
            int rest = ms % 60000;
            return minutes.ToString("D2") + ":" + (rest / 1000).ToString("D2") + "." + (rest % 1000).ToString("D3");
        }

        private static void Feedback(ulong clientId, string message) =>
            PuckAttackBehaviour.Instance?.SendOwpFeedbackPublic(message, clientId);

        private static void FeedbackAll(string message)
        {
            foreach (Racer r in Racers.Values) Feedback(r.ClientId, message);
        }

        private static void Announce(string message) => FeedbackAll(message);
    }
}
