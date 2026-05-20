using System;
using System.Collections;
using System.Collections.Generic;
using MyPuckMod.Net;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-authoritative per-player puck manager.  Each connected player
    /// gets a single Puck spawned once and reused for every bind event — puck
    /// actions teleport + set velocity on that same puck rather than spawning
    /// a fresh one.  This is the pattern that works on dedicated servers:
    /// the client sends a chat command, the server runs the action on that
    /// player's puck, and the game's existing Rigidbody sync replicates
    /// state to every client.
    /// </summary>
    public static class PerPlayerPuckManager
    {
        // clientId -> Puck.  Keyed on NetworkManager's OwnerClientId (the
        // same id used by PlayerManager.GetPlayerByClientId and by chat RPCs).
        private static readonly Dictionary<ulong, Puck> _pucks = new Dictionary<ulong, Puck>();

        // Per-player saved spawn point (CTRL+Tab → CTRL+Caps equivalent).
        private static readonly Dictionary<ulong, Vector3>   _savedPos = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, Quaternion> _savedRot = new Dictionary<ulong, Quaternion>();

        // Per-player visual puck-scale override.  Sourced from each client's
        // OWPKeybindConfig.PuckScale, sent server-side via /owp_pucksize.
        // Survives the player's puck respawning (team switch etc.) so they
        // don't have to re-send on every body spawn.  Cleared on disconnect.
        private const float DefaultPuckScale = 1f;
        private const float MinPuckScale     = 0.85f;
        private const float MaxPuckScale     = 1.0f;
        private static readonly Dictionary<ulong, float> _puckScales = new Dictionary<ulong, float>();

        // Client-side: scales received via OWPMOD/PuckScale for pucks that
        // hadn't yet appeared in PuckManager.GetPucks() at the moment of
        // arrival.  We hook Event_Everyone_OnPuckSpawned and drain matching
        // entries when the puck eventually spawns locally.  Without this,
        // the race between the puck's NetworkObject sync and our CMM scale
        // broadcast meant remote players sometimes never saw resized pucks.
        private static readonly Dictionary<ushort, float> _pendingClientScales = new Dictionary<ushort, float>();
        private static Action<Dictionary<string, object>> _onPuckSpawned;

        private static Action<Dictionary<string, object>> _onPlayerBodySpawned;
        private static Action<Dictionary<string, object>> _onPlayerBodyDespawned;
        private static Action<Dictionary<string, object>> _onPlayerRemoved;
        private static Action<Dictionary<string, object>> _onSceneLoaded;
        private static bool _hooked;

        // ── Lifecycle ──────────────────────────────────────────────────

        public static void Initialize()
        {
            if (_hooked) return;
            // Track CHARACTER lifecycle, not connection lifecycle: a player
            // with no character (TeamSelect / Spectator / between phases)
            // shouldn't have a puck floating around, and switching teams
            // should give them a fresh puck with their new character.
            // OnPlayerRemoved stays as a belt-and-suspenders cleanup for the
            // dict in case body-despawn is missed during a hard disconnect.
            _onPlayerBodySpawned   = OnPlayerBodySpawned;
            _onPlayerBodyDespawned = OnPlayerBodyDespawned;
            _onPlayerRemoved       = OnPlayerRemoved;
            _onSceneLoaded         = OnSceneLoaded;
            _onPuckSpawned         = OnPuckSpawnedEverywhere;
            EventManager.AddEventListener("Event_Everyone_OnPlayerBodySpawned",   _onPlayerBodySpawned);
            EventManager.AddEventListener("Event_Everyone_OnPlayerBodyDespawned", _onPlayerBodyDespawned);
            EventManager.AddEventListener("Event_Everyone_OnPlayerRemoved",       _onPlayerRemoved);
            EventManager.AddEventListener("Event_OnSceneLoaded",                  _onSceneLoaded);
            EventManager.AddEventListener("Event_Everyone_OnPuckSpawned",         _onPuckSpawned);
            _hooked = true;

            // Bootstrap: if the mod is enabled MID-SESSION (player already
            // on-server with a spawned character), the events above will
            // never fire for them.  Sweep PlayerManager once on Initialize
            // so existing players also get their puck.
            if (NetworkRoles.IsServer)
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                if (pm != null)
                {
                    foreach (var p in pm.GetPlayers())
                    {
                        if (p == null || p.IsReplay.Value) continue;
                        if (p.PlayerBody != null && p.IsCharacterSpawned)
                            EnsurePuckFor(p);
                    }
                }
            }

            Debug.Log("[OWP] PerPlayerPuckManager initialized.");
        }

        public static void Shutdown()
        {
            if (!_hooked) return;
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerBodySpawned",   _onPlayerBodySpawned); }   catch { }
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerBodyDespawned", _onPlayerBodyDespawned); } catch { }
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerRemoved",       _onPlayerRemoved); }       catch { }
            try { EventManager.RemoveEventListener("Event_OnSceneLoaded",                  _onSceneLoaded); }         catch { }
            try { EventManager.RemoveEventListener("Event_Everyone_OnPuckSpawned",         _onPuckSpawned); }         catch { }
            _hooked = false;

            // Server: despawn every tracked puck.
            if (NetworkRoles.IsServer)
            {
                var pm = MonoBehaviourSingleton<PuckManager>.Instance;
                if (pm != null)
                {
                    foreach (var kvp in _pucks)
                    {
                        if (kvp.Value != null) TryDespawn(kvp.Value);
                    }
                }
            }

            _pucks.Clear();
            _savedPos.Clear();
            _savedRot.Clear();
            _puckScales.Clear();
            _pendingClientScales.Clear();
        }

        // ── Player lifecycle hooks ─────────────────────────────────────

        /// <summary>
        /// Character spawned → give that player a puck.  Fires every time a
        /// player transitions into <c>PlayerPhase.Play</c> (initial join after
        /// position pick, team-switch back to a team slot, post-goal respawn
        /// inside Public mode etc.).  Idempotent via <see cref="EnsurePuckFor"/>.
        ///
        /// Deferred a few physics ticks: this event fires from
        /// <c>PlayerBody.OnNetworkPostSpawn</c> the same frame the body is
        /// Instantiate'd at the team slot.  At that instant the body's
        /// transform.position is still the slot's literal Y — physics
        /// hasn't yet pushed it up onto the open-world platform it should
        /// be standing on.  Spawning a puck from that pre-settle position
        /// landed it below the platform.  Waiting ~5 frames lets Unity's
        /// solver place the body on the actual ground, so the spawn-pos
        /// math reads the right Y.
        /// </summary>
        private static void OnPlayerBodySpawned(Dictionary<string, object> msg)
        {
            if (!NetworkRoles.IsServer) return;
            if (msg == null || !msg.ContainsKey("playerBody")) return;
            var body = msg["playerBody"] as PlayerBody;
            if (body == null) return;

            // PlayerBody.Player is set by the time this event fires (game wires
            // it in PlayerBody.OnNetworkSpawn before broadcasting the event).
            Player player = body.Player;
            if (player == null || player.IsReplay.Value) return;

            var pab = PuckAttackBehaviour.Instance;
            if (pab != null && pab.isActiveAndEnabled)
                pab.StartCoroutine(EnsurePuckForAfterSettle(player));
            else
                EnsurePuckFor(player);
        }

        private static IEnumerator EnsurePuckForAfterSettle(Player player)
        {
            // ~5 frames at 60 Hz ≈ 80 ms.  Enough for the physics solver to
            // resolve the body's collision with the platform and seat it on
            // the walkable surface.  Long enough to fix the puck-below-floor
            // bug, short enough that the player can't press /owp_spawn
            // before the auto-spawned puck appears.
            for (int i = 0; i < 5; i++)
                yield return null;

            if (player == null) yield break;
            if (player.IsReplay != null && player.IsReplay.Value) yield break;
            if (!NetworkRoles.IsServer) yield break;
            // Player might have switched teams / disconnected during the
            // settle window — sanity check the body is still alive.
            if (player.PlayerBody == null) yield break;

            EnsurePuckFor(player);
        }

        /// <summary>
        /// Character despawned → take their puck with them.  Fires on every
        /// transition out of <c>PlayerPhase.Play</c>: deliberate team switch,
        /// going to Spectator, the brief PositionSelect window during a goal
        /// celebration, or a hard disconnect.  Spawn point is preserved so a
        /// re-join puts them back where they were.
        /// </summary>
        private static void OnPlayerBodyDespawned(Dictionary<string, object> msg)
        {
            if (!NetworkRoles.IsServer) return;
            if (msg == null || !msg.ContainsKey("playerBody")) return;
            var body = msg["playerBody"] as PlayerBody;
            if (body == null) return;

            // OwnerClientId on the PlayerBody NetworkBehaviour survives even
            // after Player.PlayerBody has been cleared, so it's the most
            // reliable key for the despawn callback.
            ulong id = body.OwnerClientId;
            if (_pucks.TryGetValue(id, out var puck) && puck != null)
                TryDespawn(puck);
            _pucks.Remove(id);
        }

        // Scene reload destroys all spawned Pucks.  Our dict would otherwise
        // accumulate Unity-null entries forever — EnsurePuckFor's null check
        // means lookups still re-spawn correctly, but the dict grows
        // monotonically over a long session.  Wipe it on scene change so the
        // table reflects reality.  Saved spawn points are *not* cleared:
        // PlayerPosition transforms live in the next scene's hierarchy and
        // SetSpawnPoint captures positions in world space — survivable.
        private static void OnSceneLoaded(Dictionary<string, object> msg)
        {
            if (_pucks.Count == 0) return;
            int dropped = 0;
            // Drop only Unity-null entries.  Live pucks across scene reloads
            // are rare (scene reload generally destroys NetworkObjects) but
            // not impossible on host migration; leave those alone.
            var stale = new List<ulong>();
            foreach (var kvp in _pucks)
                if (kvp.Value == null) stale.Add(kvp.Key);
            foreach (var id in stale) { _pucks.Remove(id); dropped++; }
            if (dropped > 0)
                Debug.Log("[OWP] PerPlayerPuckManager: dropped " + dropped + " stale puck entries on scene load.");
        }

        private static void OnPlayerRemoved(Dictionary<string, object> msg)
        {
            if (!NetworkRoles.IsServer) return;
            if (msg == null || !msg.ContainsKey("player")) return;

            Player player = msg["player"] as Player;
            if (player == null) return;

            ulong id = player.OwnerClientId;
            if (_pucks.TryGetValue(id, out var puck) && puck != null)
                TryDespawn(puck);
            _pucks.Remove(id);
            _savedPos.Remove(id);
            _savedRot.Remove(id);
            _puckScales.Remove(id);
        }

        // ── Puck accessors ─────────────────────────────────────────────

        /// <summary>
        /// Returns (and lazily spawns) the puck owned by this player on the
        /// server.  Returns null on clients or if spawning failed.
        /// </summary>
        public static Puck EnsurePuckFor(Player player)
        {
            if (!NetworkRoles.IsServer || player == null) return null;
            ulong id = player.OwnerClientId;

            if (_pucks.TryGetValue(id, out var existing) && existing != null)
                return existing;

            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm == null)
            {
                Debug.LogWarning("[OWP] PuckManager not available — cannot spawn per-player puck.");
                return null;
            }

            // Spawn at the same place /owp_spawn would put the puck — 2.1 m
            // in front of the player, raycast to ground, +0.2 Y.  Without
            // this, the body-spawned puck was popping out of the stick blade
            // (or buried at y=-5 if Stick wasn't ready yet), then on the
            // first /owp_spawn press it would teleport to the "in front"
            // position.  Same result, no popping.
            Vector3 spawnPos = ComputeSpawnInFrontPosition(player);

            Puck puck = pm.Server_SpawnPuck(spawnPos, Quaternion.identity, false);
            if (puck == null) return null;

            if (puck.Rigidbody != null)
            {
                puck.Rigidbody.linearVelocity = Vector3.zero;
                puck.Rigidbody.angularVelocity = Vector3.zero;
            }

            _pucks[id] = puck;

            // Apply the player's puck-scale preference if non-default, then
            // broadcast so remote clients see the same size.  Fresh spawns
            // also need the broadcast — otherwise a re-spawned puck (e.g.
            // after team switch) would briefly show at vanilla size on
            // every other client until the next change event.
            float scale = GetPuckScaleFor(id);
            if (Mathf.Abs(scale - DefaultPuckScale) > 0.001f)
            {
                ApplyPuckScale(puck, scale);
                try { Net.OpenWorldNetworkSync.BroadcastPuckScale((ushort)puck.NetworkObjectId, scale); }
                catch (Exception ex) { Debug.LogWarning("[OWP] BroadcastPuckScale on spawn failed: " + ex.Message); }
            }

            Debug.Log("[OWP] Spawned per-player puck for client " + id + " (scale=" + scale.ToString("0.00") + ").");
            return puck;
        }

        /// <summary>Active scale preference for <paramref name="clientId"/>, or 1.0 if unset.</summary>
        public static float GetPuckScaleFor(ulong clientId)
            => _puckScales.TryGetValue(clientId, out var s) ? s : DefaultPuckScale;

        /// <summary>
        /// Server-side handler for <c>/owp_pucksize &lt;value&gt;</c>.  Clamps
        /// to the allowed range, stores per-client, applies to that player's
        /// existing puck if any, and broadcasts so other players' visuals
        /// match.  Clearing back to ~1.0 also broadcasts so existing remote
        /// scale overrides get reset.
        /// </summary>
        public static void SetPuckScale(ulong clientId, float requested)
        {
            if (!NetworkRoles.IsServer) return;

            float scale = Mathf.Clamp(requested, MinPuckScale, MaxPuckScale);
            _puckScales[clientId] = scale;

            // ONLY the requesting client's own puck is touched.  We resolve
            // the puck by clientId via the per-player dict, scale just that
            // puck, and broadcast its specific NetworkObjectId — clients
            // match the id and skip pucks that don't belong to it.  Other
            // players' pucks remain at their own per-player scale.
            if (_pucks.TryGetValue(clientId, out var puck) && puck != null)
            {
                ApplyPuckScale(puck, scale);
                try { Net.OpenWorldNetworkSync.BroadcastPuckScale((ushort)puck.NetworkObjectId, scale); }
                catch (Exception ex) { Debug.LogWarning("[OWP] BroadcastPuckScale on /owp_pucksize failed: " + ex.Message); }
                Debug.Log("[OWP] SetPuckScale: client " + clientId + " puck " + puck.NetworkObjectId
                          + " → " + scale.ToString("0.00") + " (per-player; other pucks unchanged).");
            }
            else
            {
                Debug.Log("[OWP] SetPuckScale: client " + clientId + " preference stored as "
                          + scale.ToString("0.00") + " (will apply when their puck spawns).");
            }
        }

        /// <summary>
        /// Late-join: replay every currently-active puck scale to a single
        /// client.  Called from <c>OpenWorldNetworkSync.OnClientConnected_Server</c>
        /// so a fresh joiner sees existing players' resized pucks at the
        /// right size immediately instead of normal-sized until they
        /// re-spawn.
        /// </summary>
        public static void SendAllPuckScalesToClient(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            foreach (var kvp in _pucks)
            {
                var puck = kvp.Value;
                if (puck == null) continue;
                float scale = GetPuckScaleFor(kvp.Key);
                if (Mathf.Abs(scale - DefaultPuckScale) <= 0.001f) continue;
                try { Net.OpenWorldNetworkSync.SendPuckScaleToClient(clientId, (ushort)puck.NetworkObjectId, scale); }
                catch (Exception ex) { Debug.LogWarning("[OWP] SendPuckScaleToClient failed: " + ex.Message); }
            }
        }

        private static void ApplyPuckScale(Puck puck, float scale)
        {
            if (puck == null) return;
            puck.transform.localScale = Vector3.one * Mathf.Clamp(scale, MinPuckScale, MaxPuckScale);
        }

        /// <summary>
        /// Client-side: applies an incoming puck-scale broadcast to the local
        /// visual copy.  Walks the scene to find the puck by NetworkObjectId
        /// since pure clients don't populate <see cref="_pucks"/>.  Idempotent
        /// — a duplicate apply is a no-op.
        ///
        /// If the puck doesn't exist locally yet (the CMM scale message
        /// raced ahead of the puck's NetworkObject sync), the scale is
        /// parked in <see cref="_pendingClientScales"/> and applied later
        /// from <see cref="OnPuckSpawnedEverywhere"/> when the puck actually
        /// appears.  Without that retry, remote players sometimes never saw
        /// other players' size changes — the broadcast arrived, found no
        /// matching puck, and was silently dropped.
        /// </summary>
        public static void ApplyClientPuckScale(ushort puckId, float scale)
        {
            float clamped = Mathf.Clamp(scale, MinPuckScale, MaxPuckScale);

            var pm = MonoBehaviourSingleton<PuckManager>.Instance;
            if (pm != null)
            {
                foreach (var puck in pm.GetPucks())
                {
                    if (puck == null) continue;
                    if ((ushort)puck.NetworkObjectId != puckId) continue;
                    puck.transform.localScale = Vector3.one * clamped;
                    _pendingClientScales.Remove(puckId);
                    return;
                }
            }

            // Puck not here yet — park the scale for the spawn event to
            // apply once the NetworkObject finishes syncing locally.
            _pendingClientScales[puckId] = clamped;
        }

        /// <summary>
        /// Fires on every peer when a puck spawns (vanilla event raised
        /// from <c>Puck.OnNetworkPostSpawn</c>).  Drains any parked scale
        /// for that puck's id — covers the CMM-arrives-before-puck race
        /// in <see cref="ApplyClientPuckScale"/>.
        /// </summary>
        private static void OnPuckSpawnedEverywhere(Dictionary<string, object> msg)
        {
            if (msg == null || !msg.ContainsKey("puck")) return;
            var puck = msg["puck"] as Puck;
            if (puck == null) return;
            ushort puckId = (ushort)puck.NetworkObjectId;
            if (_pendingClientScales.TryGetValue(puckId, out var scale))
            {
                puck.transform.localScale = Vector3.one * Mathf.Clamp(scale, MinPuckScale, MaxPuckScale);
                _pendingClientScales.Remove(puckId);
                Debug.Log("[OWP] Applied pending scale " + scale.ToString("0.00")
                          + " to puck " + puckId + " on spawn (race fix).");
            }
        }

        private static void TryDespawn(Puck puck)
        {
            try
            {
                var pm = MonoBehaviourSingleton<PuckManager>.Instance;
                if (pm != null) { pm.Server_DespawnPuck(puck); return; }
            }
            catch { }
            try
            {
                var no = puck != null ? puck.GetComponent<NetworkObject>() : null;
                if (no != null && no.IsSpawned) no.Despawn(true);
            }
            catch { }
        }

        // ── Action helpers (server-side; writes replicate via Rigidbody sync) ──

        /// <summary>
        /// Teleport the player's puck to the given world position with the
        /// given linear + angular velocity.  Safe to call on the server only.
        /// </summary>
        public static void TeleportPuck(Player player, Vector3 pos, Vector3 linearVel, Vector3 angVel)
        {
            if (!NetworkRoles.IsServer || player == null) return;
            Puck puck = EnsurePuckFor(player);
            if (puck == null || puck.Rigidbody == null) return;

            puck.Rigidbody.position = pos;
            puck.Rigidbody.linearVelocity = linearVel;
            puck.Rigidbody.angularVelocity = angVel;
        }

        public static void ApplyImpulse(Player player, Vector3 impulse)
        {
            if (!NetworkRoles.IsServer || player == null) return;
            Puck puck = EnsurePuckFor(player);
            if (puck == null || puck.Rigidbody == null) return;
            puck.Rigidbody.AddForce(impulse, ForceMode.Impulse);
        }

        // ── High-level actions (equivalents of the old local binds) ────

        public static void SpawnInFront(Player player, bool overStick = false)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;

            // MaxPractice-style: drop 0.5 m directly over the stick blade,
            // inheriting the player's velocity exactly.  No raycast, no
            // forward bias.  Falls back to legacy mode if the stick isn't
            // spawned (e.g. spectator / pre-character-spawn).
            if (overStick && player.Stick != null)
            {
                Vector3 stickSpawnPos = player.Stick.BladeHandlePosition + Vector3.up * 0.5f;
                Rigidbody stickRb = player.PlayerBody.GetComponent<Rigidbody>();
                Vector3 stickVel = stickRb != null ? stickRb.linearVelocity : Vector3.zero;
                TeleportPuck(player, stickSpawnPos, stickVel, Vector3.zero);
                return;
            }

            Vector3 spawnPos = ComputeSpawnInFrontPosition(player);

            var pb = player.PlayerBody.transform;
            Vector3 forward = pb.forward; forward.y = 0f; forward.Normalize();
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;

            TeleportPuck(player, spawnPos, playerVel + forward * 0.25f, Vector3.zero);
        }

        /// <summary>
        /// "Where does the puck appear when the player presses the spawn-puck
        /// button (non-overStick mode)?" — 2.1 m in front of the player,
        /// 0.5 m above their body Y.  Gravity drops the puck onto whatever
        /// the player is actually standing on, which is more reliable than
        /// raycasting blindly:
        ///
        ///  - On a flat surface (rink) the drop is ~0.5 m and instant.
        ///  - On an open-world platform that's elevated above the rink,
        ///    the puck spawns at player.y + 0.5 and lands on the platform
        ///    at player.y, regardless of platform height.
        ///  - Doesn't need to know which collider layer the surface is on,
        ///    which mesh normal faces up, or whether the player's body has
        ///    settled yet at body-spawn time — the puck just falls.
        ///
        /// Earlier attempts used downward raycasts (matching the legacy
        /// SpawnPuckInFront pattern) but they kept finding the wrong
        /// surface in edge cases — burying the puck under the platform
        /// mesh.  Removing the raycast removes the failure mode.
        ///
        /// Brief drop animation is the user-visible cost.  Logs the
        /// computed spawn position + the player's Y so the path can be
        /// audited from a session log if the puck ever appears wrong.
        ///
        /// Returns a sentinel below-rink position when the player has no
        /// body yet.
        /// </summary>
        private static Vector3 ComputeSpawnInFrontPosition(Player player)
        {
            if (player == null || player.PlayerBody == null)
                return new Vector3(0f, -5f, 0f);

            var pb = player.PlayerBody.transform;
            Vector3 forward = pb.forward; forward.y = 0f; forward.Normalize();
            Vector3 spawnPos = pb.position + forward * 2.1f + Vector3.up * 0.5f;

            Debug.Log("[OWP] ComputeSpawnInFrontPosition: player.y="
                      + pb.position.y.ToString("0.00")
                      + " → spawn.y=" + spawnPos.y.ToString("0.00"));
            return spawnPos;
        }

        public static void GroundPass(Player player, bool fromFront)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            var pb = player.PlayerBody.transform;

            Vector3 playerForward = pb.forward; playerForward.y = 0f; playerForward.Normalize();

            float randomAngle = UnityEngine.Random.Range(-90f, 90f);
            if (!fromFront) randomAngle += 180f;

            Vector3 direction = Quaternion.Euler(0f, randomAngle, 0f) * playerForward;
            Vector3 spawnPos = pb.position + direction * 10f;

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;
            float playerSpeed = playerVel.magnitude;

            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);
            float forwardSpeed = Vector3.Dot(playerVel, pb.forward);
            Vector3 forwardVelocity = pb.forward * forwardSpeed;
            Vector3 leadOffset = forwardVelocity * predictionTime;
            float leadMag = Mathf.Clamp(leadOffset.magnitude, 2.5f, 6.5f);
            leadOffset = pb.forward * leadMag;
            Vector3 predicted = pb.position + leadOffset;
            Vector3 finalDir = (predicted - spawnPos).normalized;
            finalDir.y = 0f;

            float force = UnityEngine.Random.Range(5f, 7.5f);
            TeleportPuck(player, spawnPos, Vector3.zero, Vector3.zero);
            ApplyImpulse(player, finalDir * force);
        }

        public static void AirPass(Player player, bool fromFront, float toleranceDegrees, float forceMultiplier)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            var pb = player.PlayerBody.transform;

            Vector3 playerForward = pb.forward; playerForward.y = 0f; playerForward.Normalize();

            float halfTolerance = toleranceDegrees / 2f;
            float randomAngle = UnityEngine.Random.Range(-halfTolerance, halfTolerance);
            if (!fromFront) randomAngle += 180f;
            else            randomAngle += UnityEngine.Random.Range(-20f, 20f);

            Vector3 direction = Quaternion.Euler(0f, randomAngle, 0f) * playerForward;

            float forwardForce = UnityEngine.Random.Range(4f, 8f);
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;
            float playerSpeed = playerVel.magnitude;

            float liftForce;
            if (fromFront)
            {
                liftForce = UnityEngine.Random.Range(2f, 4f);
                float normalized = Mathf.InverseLerp(4f, 8f, forwardForce);
                liftForce = Mathf.Max(liftForce, Mathf.Lerp(2f, 1f, normalized));
            }
            else
            {
                liftForce = UnityEngine.Random.Range(3f, 4f);
                forwardForce += playerSpeed * 0.3f;
            }
            forwardForce *= forceMultiplier;

            float spawnDistance = 10f;
            if (fromFront)
            {
                float normalizedForward = Mathf.InverseLerp(4f, 8f, forwardForce);
                float normalizedLift    = Mathf.InverseLerp(1f, 3f, liftForce);
                spawnDistance = Mathf.Lerp(1f, 16f, (normalizedForward + normalizedLift) * 0.2f);
            }

            Vector3 forwardComponent = fromFront ? playerForward * spawnDistance : -playerForward * spawnDistance;
            Vector3 sideDir = Vector3.ProjectOnPlane(direction, playerForward).normalized;
            Vector3 sideComponent = sideDir * 10f;
            Vector3 spawnPos = pb.position + forwardComponent + sideComponent;

            if (fromFront)
                spawnPos += playerForward * (playerSpeed * 0.75f);

            // Find the ground at the proposed spawn XZ.  The old line
            //     spawnPos.y = 0.2f;
            // hardcoded the puck Y just above the rink ice, but on the
            // open-world platforms the walkable surface is well above
            // Y=0 — that left the aerial-pass puck buried underneath the
            // platform mesh.  Raycast down from above the player's height
            // and seat the puck on whatever surface is found.  Falls back
            // to player Y + small offset when the raycast misses (e.g.
            // aerial pass over a platform edge).
            {
                Vector3 origin = new Vector3(spawnPos.x, pb.position.y + 5f, spawnPos.z);
                if (Physics.Raycast(origin, Vector3.down, out RaycastHit groundHit, 20f))
                    spawnPos.y = groundHit.point.y + 0.2f;
                else
                    spawnPos.y = pb.position.y + 0.2f;
            }

            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);
            float forwardSpeed = Vector3.Dot(playerVel, playerForward);
            Vector3 leadOffset = playerForward * Mathf.Clamp((playerForward * forwardSpeed * predictionTime).magnitude, 1f, 6f);
            Vector3 predicted = pb.position + leadOffset + playerForward * (1.75f + playerSpeed * 0.25f);
            Vector3 flatTarget = predicted; flatTarget.y = spawnPos.y;
            Vector3 flatDirection = (flatTarget - spawnPos).normalized;

            Vector3 angVel = new Vector3(
                UnityEngine.Random.Range(-2f, 2f),
                UnityEngine.Random.Range(-5f, 5f),
                UnityEngine.Random.Range(-2f, 2f));

            TeleportPuck(player, spawnPos, Vector3.zero, angVel);
            Puck puck = EnsurePuckFor(player);
            if (puck != null && puck.Rigidbody != null)
                puck.Rigidbody.rotation = UnityEngine.Random.rotation;

            ApplyImpulse(player, flatDirection * forwardForce + Vector3.up * liftForce);
        }

        public static void LiftPuck(Player player)
        {
            float lift = UnityEngine.Random.Range(1.5f, 3f);
            ApplyImpulse(player, Vector3.up * lift);
        }

        public static void RandomHitPuck(Player player)
        {
            Vector3 dir = new Vector3(
                UnityEngine.Random.Range(-1f, 1f),
                UnityEngine.Random.Range(0f, 1f),
                UnityEngine.Random.Range(-1f, 1f)).normalized;
            float force = UnityEngine.Random.Range(0.6f, 2f);
            ApplyImpulse(player, dir * force);
        }

        // ── Per-player spawn point (teleport the PLAYER, not the puck) ──

        public static void SetSpawnPoint(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            _savedPos[player.OwnerClientId] = player.PlayerBody.transform.position;
            _savedRot[player.OwnerClientId] = player.PlayerBody.transform.rotation;
        }

        public static bool TryTeleportToSpawnPoint(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return false;
            ulong id = player.OwnerClientId;
            if (!_savedPos.TryGetValue(id, out var pos)) return false;
            Quaternion rot = _savedRot.TryGetValue(id, out var r) ? r : Quaternion.identity;

            // PlayerBody.Server_Teleport exists and handles stick + velocity
            // zeroing (see Puck.decompiled.cs:3104).  Calling via reflection
            // keeps this resilient to minor signature churn across patches.
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { pos + Vector3.up * 1f, Quaternion.Euler(0f, rot.eulerAngles.y, 0f) });
                    return true;
                }
            }
            catch { }

            // Fallback: write directly.
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = pos + Vector3.up * 1f;
                rb.rotation = Quaternion.Euler(0f, rot.eulerAngles.y, 0f);
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            return true;
        }

        public static bool HasSpawnPoint(ulong clientId) => _savedPos.ContainsKey(clientId);

        /// <summary>
        /// Reverse-lookup: given a Puck (e.g. the one in a collision callback),
        /// return the owning Player by matching against our spawn registry.
        /// Returns null if the puck wasn't spawned by us (vanilla puck) or the
        /// owner has since disconnected.  Server-side only — clients don't
        /// populate <see cref="_pucks"/>.
        /// </summary>
        public static Player TryGetOwnerOfPuck(Puck puck)
        {
            if (puck == null) return null;
            if (!NetworkRoles.IsServer) return null;

            ulong ownerId = ulong.MaxValue;
            foreach (var kvp in _pucks)
            {
                if (kvp.Value == puck) { ownerId = kvp.Key; break; }
            }
            if (ownerId == ulong.MaxValue) return null;

            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            return pm != null ? pm.GetPlayerByClientId(ownerId) : null;
        }

        /// <summary>
        /// Is <paramref name="puck"/> one of the per-player pucks we own?
        /// Used by <see cref="Net.WarmupPuckSuppressor"/> to skip our pucks
        /// during the game's mass-despawn calls (warmup / face-off / replay
        /// transitions) so player pucks survive those phase boundaries.
        /// </summary>
        public static bool IsOwnedPuck(Puck puck)
        {
            if (puck == null) return false;
            foreach (var kvp in _pucks)
                if (kvp.Value == puck) return true;
            return false;
        }

        // ── Vanilla per-player spawn (Player.PlayerPosition) ───────────────

        /// <summary>
        /// Teleport <paramref name="player"/> to the spawn slot the game
        /// assigns them via <see cref="Player.PlayerPosition"/>.  This is the
        /// same anchor StandardGameMode uses on face-off
        /// (Puck.decompiled.cs:78), so each player ends up at their team /
        /// role spawn rather than the open-world centre.  No-op if the
        /// player has no PlayerPosition (e.g. spectator) or no PlayerBody.
        /// </summary>
        public static void TeleportToPlayerPosition(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            if (player.PlayerPosition == null || player.PlayerPosition.transform == null) return;

            var pp = player.PlayerPosition.transform;
            TeleportPlayerBody(player, pp.position, pp.rotation);
        }

        /// <summary>Teleport every connected non-replay player to their PlayerPosition.</summary>
        public static void TeleportAllToPlayerPosition()
        {
            if (!NetworkRoles.IsServer) return;
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                TeleportToPlayerPosition(p);
            }
        }

        /// <summary>
        /// Shared teleport helper — prefers PlayerBody.Server_Teleport via
        /// reflection (resilient to signature churn) and falls back to a
        /// direct rigidbody write.  Mirrors TryTeleportToSpawnPoint's path.
        /// </summary>
        private static void TeleportPlayerBody(Player player, Vector3 pos, Quaternion rot)
        {
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { pos, rot });
                    return;
                }
            }
            catch { }

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = pos;
                rb.rotation = rot;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }
    }
}
