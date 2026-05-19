using System;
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

        private static Action<Dictionary<string, object>> _onPlayerAdded;
        private static Action<Dictionary<string, object>> _onPlayerRemoved;
        private static Action<Dictionary<string, object>> _onSceneLoaded;
        private static bool _hooked;

        // ── Lifecycle ──────────────────────────────────────────────────

        public static void Initialize()
        {
            if (_hooked) return;
            _onPlayerAdded   = OnPlayerAdded;
            _onPlayerRemoved = OnPlayerRemoved;
            _onSceneLoaded   = OnSceneLoaded;
            EventManager.AddEventListener("Event_Everyone_OnPlayerAdded",   _onPlayerAdded);
            EventManager.AddEventListener("Event_Everyone_OnPlayerRemoved", _onPlayerRemoved);
            EventManager.AddEventListener("Event_OnSceneLoaded",            _onSceneLoaded);
            _hooked = true;
            Debug.Log("[OWP] PerPlayerPuckManager initialized.");
        }

        public static void Shutdown()
        {
            if (!_hooked) return;
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerAdded",   _onPlayerAdded); }   catch { }
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerRemoved", _onPlayerRemoved); } catch { }
            try { EventManager.RemoveEventListener("Event_OnSceneLoaded",            _onSceneLoaded); }   catch { }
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
        }

        // ── Player lifecycle hooks ─────────────────────────────────────

        private static void OnPlayerAdded(Dictionary<string, object> msg)
        {
            if (!NetworkRoles.IsServer) return;
            if (msg == null || !msg.ContainsKey("player")) return;

            Player player = msg["player"] as Player;
            if (player == null || player.IsReplay.Value) return;

            EnsurePuckFor(player);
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

            // Spawn at stick position if ready, else just below the rink origin.
            Vector3 spawnPos = new Vector3(0f, -5f, 0f);
            if (player.Stick != null)
                spawnPos = player.Stick.BladeHandlePosition + Vector3.up * 0.3f;

            Puck puck = pm.Server_SpawnPuck(spawnPos, Quaternion.identity, false);
            if (puck == null) return null;

            if (puck.Rigidbody != null)
            {
                puck.Rigidbody.linearVelocity = Vector3.zero;
                puck.Rigidbody.angularVelocity = Vector3.zero;
            }

            _pucks[id] = puck;
            Debug.Log("[OWP] Spawned per-player puck for client " + id + ".");
            return puck;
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

            var pb = player.PlayerBody.transform;
            Vector3 forward = pb.forward; forward.y = 0f; forward.Normalize();
            Vector3 spawnPos = pb.position + forward * 2.1f;
            if (Physics.Raycast(spawnPos + Vector3.up, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;
            spawnPos.y += 0.2f;

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;

            TeleportPuck(player, spawnPos, playerVel + forward * 0.25f, Vector3.zero);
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
