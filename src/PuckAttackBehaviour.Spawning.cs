using System.Collections;
using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Practice prop spawning helpers (zigzag, presets, targets, gates) and
    /// the puck-firing helpers (FirePuck / AirPass / SpawnPuckInFront / etc).
    /// These are unchanged from the pre-reorg behaviour.
    /// </summary>
    public partial class PuckAttackBehaviour
    {
        // ── Puck firing ────────────────────────────────────────────────

        void FirePuck(bool spawnInFront)
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 playerForward = playerBody.transform.forward;
            playerForward.y = 0f;
            playerForward.Normalize();

            float randomAngle = Random.Range(-90f, 90f);
            if (!spawnInFront)
                randomAngle += 180f;

            Quaternion rotation = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rotation * playerForward;

            float distance = 10f;
            Vector3 spawnPos = playerBody.position + direction * distance;
            spawnPos = ClampToRink(spawnPos);

            puckBody.position = spawnPos;

            float playerSpeed = playerBody.linearVelocity.magnitude;
            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);

            float forwardSpeed = Vector3.Dot(playerBody.linearVelocity, playerBody.transform.forward);
            Vector3 forwardVelocity = playerBody.transform.forward * forwardSpeed;

            Vector3 leadOffset = forwardVelocity * predictionTime;
            float leadMagnitude = Mathf.Clamp(leadOffset.magnitude, 2.5f, 6.5f);
            leadOffset = playerBody.transform.forward * leadMagnitude;

            Vector3 predictedPosition = playerBody.position + leadOffset;
            Vector3 finalDirection = (predictedPosition - spawnPos).normalized;
            finalDirection.y = 0f;

            puckBody.linearVelocity = Vector3.zero;
            puckBody.angularVelocity = Vector3.zero;

            float force = Random.Range(5f, 7.5f);
            puckBody.AddForce(finalDirection * force, ForceMode.Impulse);
        }

        void AirPass(bool fromFront, float toleranceDegrees, float forceMultiplier)
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 playerForward = playerBody.transform.forward;
            playerForward.y = 0f;
            playerForward.Normalize();

            float halfTolerance = toleranceDegrees / 2f;
            float randomAngle = Random.Range(-halfTolerance, halfTolerance);

            if (!fromFront)
                randomAngle += 180f;
            else
                randomAngle += Random.Range(-20f, 20f);

            Quaternion rotation = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rotation * playerForward;

            float forwardForce = Random.Range(4f, 8f);
            float playerSpeed = playerBody.linearVelocity.magnitude;
            float liftForce;

            if (fromFront)
            {
                liftForce = Random.Range(2f, 4f);
                float normalized = Mathf.InverseLerp(4f, 8f, forwardForce);
                float dynamicMinLift = Mathf.Lerp(2f, 1f, normalized);
                liftForce = Mathf.Max(liftForce, dynamicMinLift);
            }
            else
            {
                liftForce = Random.Range(3f, 4f);
            }

            if (!fromFront)
                forwardForce += playerSpeed * 0.3f;

            forwardForce *= forceMultiplier;

            float spawnDistance = 10f;
            if (fromFront)
            {
                float normalizedForward = Mathf.InverseLerp(4f, 8f, forwardForce);
                float normalizedLift = Mathf.InverseLerp(1f, 3f, liftForce);
                float combined = (normalizedForward + normalizedLift) * 0.2f;
                spawnDistance = Mathf.Lerp(1f, 16f, combined);
            }

            Vector3 forwardComponent = fromFront
                ? playerForward * spawnDistance
                : -playerForward * spawnDistance;

            Vector3 sideDirection = Vector3.ProjectOnPlane(direction, playerForward).normalized;
            Vector3 sideComponent = sideDirection * 10f;

            Vector3 spawnPos = playerBody.position + forwardComponent + sideComponent;
            spawnPos = ClampToRink(spawnPos);

            if (fromFront)
            {
                float speedBonus = playerSpeed * 0.75f;
                spawnPos += playerForward * speedBonus;
            }

            // Find ground at the proposed XZ.  Hardcoded Y=0.2 worked on the
            // rink (player feet ≈ 0) but on the open-world platforms the
            // walkable surface sits well above Y=0, so the legacy line
            // buried the puck underneath the platform mesh.  Raycast pattern
            // mirrors SpawnPuckInFront / SpawnTarget elsewhere in this file.
            {
                Vector3 origin = new Vector3(spawnPos.x, playerBody.position.y + 5f, spawnPos.z);
                if (Physics.Raycast(origin, Vector3.down, out RaycastHit groundHit, 20f))
                    spawnPos.y = groundHit.point.y + 0.2f;
                else
                    spawnPos.y = playerBody.position.y + 0.2f;
            }
            spawnPos = ClampToRink(spawnPos);

            puckBody.position = spawnPos;

            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);
            float forwardSpeed = Vector3.Dot(playerBody.linearVelocity, playerForward);
            Vector3 forwardVelocity = playerForward * forwardSpeed;
            Vector3 leadOffset = forwardVelocity * predictionTime;
            float leadMagnitude = Mathf.Clamp(leadOffset.magnitude, 1f, 6f);
            leadOffset = playerForward * leadMagnitude;

            Vector3 predictedPosition = playerBody.position + leadOffset;
            float extraLead = 1.75f + playerBody.linearVelocity.magnitude * 0.25f;
            predictedPosition += playerForward * extraLead;

            Vector3 flatTarget = predictedPosition;
            flatTarget.y = spawnPos.y;
            Vector3 flatDirection = (flatTarget - spawnPos).normalized;

            puckBody.linearVelocity = Vector3.zero;
            puckBody.angularVelocity = Vector3.zero;

            Vector3 finalForce = flatDirection * forwardForce + Vector3.up * liftForce;

            puckBody.rotation = Random.rotation;
            puckBody.angularVelocity = new Vector3(
                Random.Range(-2f, 2f),
                Random.Range(-5f, 5f),
                Random.Range(-2f, 2f)
            );

            puckBody.AddForce(finalForce, ForceMode.Impulse);
        }

        public void SpawnPuckInFront()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 forward = playerBody.transform.forward;
            forward.y = 0f;
            forward.Normalize();

            Vector3 spawnPos = playerBody.position + forward * 2.1f;

            if (Physics.Raycast(spawnPos + Vector3.up, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;

            spawnPos.y += 0.2f;

            puckBody.position = spawnPos;
            puckBody.linearVelocity = playerBody.linearVelocity + forward * 0.25f;
            puckBody.angularVelocity = Vector3.zero;

            Debug.Log("Puck spawned with player speed");
        }

        void LiftPuck()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            float liftForce = Random.Range(1.5f, 3f);
            puckBody.AddForce(Vector3.up * liftForce, ForceMode.Impulse);
        }

        IEnumerator RandomizeRotationDelayed()
        {
            yield return new WaitForSeconds(0.05f);
            if (puckBody == null) yield break;

            puckBody.rotation = Quaternion.Euler(
                Random.Range(-50f, 50f),
                Random.Range(-50f, 50f),
                Random.Range(-10f, 10f)
            );
        }

        void RandomHitPuck()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 randomDirection = new Vector3(
                Random.Range(-1f, 1f),
                Random.Range(0f, 1f),
                Random.Range(-1f, 1f)
            ).normalized;

            float force = Random.Range(0.6f, 2f);
            puckBody.AddForce(randomDirection * force, ForceMode.Impulse);
        }

        // ── Practice prop spawners (server-authored, CMM-replicated) ──
        //
        // Each spawner takes the caller's <see cref="Player"/> rather than
        // reading the controller's local <c>playerBody</c>.  On a dedicated
        // server the local playerBody resolves to whichever player Object.Find
        // happened to land on first — wrong reference frame.  Using
        // <c>caller.PlayerBody</c> makes /target / /szz / /gr drop the prop
        // relative to the player who actually ran the command.
        //
        // After the server-side Instantiate (which carries the physics
        // colliders) we broadcast a CMM <c>PropSpawn</c> so every remote
        // client instantiates its own visual-only copy.  Without that, props
        // only ever appeared on the host's machine; on a dedicated server
        // nobody saw anything.

        Transform GetCallerTransform(Player caller) =>
            caller != null && caller.PlayerBody != null ? caller.PlayerBody.transform : null;

        // Allocate the next prop id.  Wraps around at ushort.MaxValue — fine
        // for practice props that get cleared periodically.
        ushort AllocPropId()
        {
            unchecked { return _nextPropId++; }
        }

        void SpawnZigzag(Player caller)
        {
            Debug.Log("SpawnZigzag called");

            if (zigzagPrefab == null)
            {
                Debug.LogError("zigzagPrefab is null!");
                return;
            }

            var pb = GetCallerTransform(caller);
            if (pb == null) return;

            Vector3 spawnPos = pb.position;
            if (Physics.Raycast(pb.position, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;
            spawnPos.y += 0.05f;

            Quaternion rotation = Quaternion.Euler(0f, pb.eulerAngles.y, 0f);

            GameObject obj = Instantiate(zigzagPrefab, spawnPos, rotation);
            spawnedObjects.Add(obj);
            // The host renders this server instance directly (remote clients
            // get the ApplyPropSpawnClientSide copy) — rebind its bundle
            // shaders so it shades under the sun + lamps.
            RelightRuntimePropVisual(obj);

            Collider col = obj.GetComponentInChildren<Collider>();
            if (col != null)
            {
                float bottomOffset = col.bounds.min.y - obj.transform.position.y;
                obj.transform.position -= new Vector3(0f, bottomOffset, 0f);
            }

            OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.Zigzag, obj.transform.position, rotation, 1f);
            Debug.Log("Zigzag spawned + broadcast.");
        }

        void SpawnGridReference(Player caller)
        {
            Debug.Log("SpawnGridReference called");

            if (gridReferencePrefab == null)
            {
                Debug.LogError("gridReferencePrefab is null!");
                return;
            }

            var pb = GetCallerTransform(caller);
            if (pb == null) return;

            Vector3 spawnPos = pb.position;
            if (Physics.Raycast(pb.position, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;
            spawnPos.y += 0.05f;

            Quaternion rotation = Quaternion.Euler(0f, pb.eulerAngles.y, 0f);

            GameObject obj = Instantiate(gridReferencePrefab, spawnPos, rotation);
            spawnedObjects.Add(obj);
            RelightRuntimePropVisual(obj);   // host renders the server instance — light it

            OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.GridReference, spawnPos, rotation, 1f);
            Debug.Log("GridReference spawned + broadcast.");
        }

        void ClearObjects()
        {
            foreach (GameObject obj in spawnedObjects)
            {
                if (obj != null)
                    Destroy(obj);
            }
            spawnedObjects.Clear();

            // Dart-marker tracking dict in DartBoardSticker is independent
            // of spawnedObjects (markers go through the CMM PropSpawn path
            // and are tracked in clientPropById on every client, including
            // the host's own client side).  Wipe the per-owner index here
            // so a future hit starts a fresh round count.
            DartBoardSticker.ClearAllMarkerTracking();

            // Tell every remote client to drop their visual copies.
            OpenWorldNetworkSync.BroadcastPropClear();
            Debug.Log("All spawned objects cleared (+ PropClear broadcast).");
        }

        void SpawnPreset1()
        {
            Debug.Log("SpawnPreset1 called");

            if (preset1Prefab == null)
            {
                Debug.LogError("ncPreset1 is null!");
                return;
            }

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;
            Quaternion rotation = Quaternion.identity;

            GameObject obj = Instantiate(preset1Prefab, spawnPos, rotation);
            spawnedObjects.Add(obj);
            RelightRuntimePropVisual(obj);   // host renders the server instance — light it

            OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.Preset1, spawnPos, rotation, 1f);
            Debug.Log("ncPreset1 spawned at center + broadcast.");
        }

        void SpawnPreset1C()
        {
            if (preset1CPrefab == null)
            {
                Debug.LogError("cPreset1 is null!");
                return;
            }

            Vector3 spawnPos = new Vector3(0f, 5f, 0f);
            if (Physics.Raycast(spawnPos, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;
            spawnPos.y += 0.05f;

            GameObject obj = Instantiate(preset1CPrefab, spawnPos, Quaternion.identity);
            spawnedObjects.Add(obj);
            RelightRuntimePropVisual(obj);   // host renders the server instance — light it

            AddMeshCollidersIfMissing(obj);

            Rigidbody rb = obj.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }

            if (puckBody != null)
                puckBody.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

            OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.Preset1C, spawnPos, Quaternion.identity, 1f);
            Debug.Log("cPreset1 spawned + broadcast.");
        }

        /// <summary>
        /// Adds MeshColliders for any MeshFilter that doesn't already have one.
        /// Also forces the GameObject onto the "Ice" layer so the stick tap
        /// sound (StickPositioner.OnGrounded) plays when the stick brushes it
        /// — that check is `ground.layer == LayerMask.NameToLayer("Ice")`.
        /// IMPORTANT: this only labels colliders we just created.  For prefabs
        /// whose colliders ship from the bundle (open-world platforms) we use
        /// ForceIceLayerRecursive instead.
        /// </summary>
        void AddMeshCollidersIfMissing(GameObject obj)
        {
            int iceLayer = LayerMask.NameToLayer("Ice");

            // ── Pass 1: add MeshColliders to any MeshFilter that doesn't ──
            //   have one yet, configured for puck-bouncing (low friction,
            //   light bounce, concave for accurate shape).
            MeshFilter[] meshes = obj.GetComponentsInChildren<MeshFilter>(true);
            foreach (MeshFilter mf in meshes)
            {
                if (mf.sharedMesh == null) continue;

                MeshCollider existing = mf.GetComponent<MeshCollider>();
                if (existing != null) continue;

                MeshCollider col = mf.gameObject.AddComponent<MeshCollider>();
                col.sharedMesh = mf.sharedMesh;
                col.convex = false;

                PhysicsMaterial bounceMat = new PhysicsMaterial();
                bounceMat.bounciness = 0.15f;
                bounceMat.bounceCombine = PhysicsMaterialCombine.Maximum;
                bounceMat.dynamicFriction = 0f;
                bounceMat.staticFriction = 0f;
                bounceMat.frictionCombine = PhysicsMaterialCombine.Minimum;
                col.material = bounceMat;
            }

            // ── Pass 2: normalise EVERY collider in the prop hierarchy ──
            //   regardless of whether we added it or it shipped from the
            //   bundle.  The cgate / target / preset prefabs sometimes ship
            //   their colliders flagged as triggers (or on a layer the puck
            //   doesn't physically interact with) — the player still bumps
            //   into them via character-controller pushback, but the puck
            //   Rigidbody slides right through.  Force solid + Ice layer so
            //   both player and puck collide consistently.
            Collider[] cols = obj.GetComponentsInChildren<Collider>(true);
            foreach (Collider c in cols)
            {
                if (c == null) continue;
                c.isTrigger = false;
                c.enabled = true;
                if (iceLayer >= 0)
                    c.gameObject.layer = iceLayer;
            }
        }

        IEnumerator EnableCollisionsNextFrame(GameObject obj)
        {
            yield return null;
            MeshCollider[] cols = obj.GetComponentsInChildren<MeshCollider>();
            foreach (var col in cols)
                col.enabled = true;
        }

        /// <summary>
        /// Per-player target spawn.  Replaces the old global SpawnTarget —
        /// each player owns exactly one live target at a time; spawning a
        /// new one despawns the previous (chats a perf report on the
        /// replacement, same as auto-expiry would).  Colliders are
        /// converted to triggers so other players can pass through.
        /// </summary>
        internal void SpawnTargetForPlayer(Player caller, float scale, string variantLabel)
        {
            if (targetPrefab == null) return;
            if (caller == null || caller.PlayerBody == null) return;

            // Reject spawns inside the entertainment / time-trial zones —
            // the target's pass-back logic fires pucks across the area
            // and players standing in the activity slots can't move
            // freely without bumping each other's colliders.  Feedback
            // only; do not despawn any existing target the caller has
            // (they may have spawned it outside the zone and just
            // walked in to try to /target a second one).
            if (NoTargetZones.Contains(caller.PlayerBody.transform.position, out string zoneName))
            {
                SendOwpFeedback("Can't spawn a target in the " + zoneName + " zone.",
                    caller.OwnerClientId);
                return;
            }

            // Despawn previous target for this owner (if any).  Send the
            // report so the player sees their stats for the session they
            // just abandoned by re-spawning.
            if (_targetsByPlayer.TryGetValue(caller.OwnerClientId, out var prev) && prev != null)
            {
                prev.Despawn(reportToOwner: true);
            }
            _targetsByPlayer.Remove(caller.OwnerClientId);

            var pb = GetCallerTransform(caller);
            if (pb == null) return;
            Rigidbody callerRb = caller.PlayerBody.GetComponent<Rigidbody>();

            // Pick an on-ground spawn position (Ice-layer filtered, retried
            // across multiple random angles).  Falls back to "5 m in front
            // at player Y" if all retries miss — keeps the target visible
            // even when the player is on a tiny ledge with no good ground
            // anywhere within arm's reach.  Centralised in MovingTarget
            // so the initial spawn and Respawn pick the same way.
            Vector3 spawnPos;
            if (!MovingTarget.PickGroundedSpawnPos(pb.position, pb.forward, out spawnPos))
            {
                Vector3 fwd = pb.forward; fwd.y = 0f; fwd.Normalize();
                spawnPos = pb.position + fwd * 5f;
                spawnPos.y = pb.position.y + 0.05f;
            }
            spawnPos = ClampToRink(spawnPos);

            GameObject obj = Instantiate(targetPrefab, spawnPos, Quaternion.identity);
            obj.transform.localScale *= scale;
            spawnedObjects.Add(obj);

            AddMeshCollidersIfMissing(obj);

            // Keep colliders physical — pucks bounce naturally off the
            // target (and OnCollisionEnter on MovingTarget fires for the
            // hit-detect / pass-back behaviour).  Triggers were attempted
            // first but Unity silently refused isTrigger on the prefab's
            // concave MeshColliders (mesh wasn't suitable for runtime
            // convex hull generation), so OnTriggerEnter never fired.
            //
            // To stop players from colliding with the target physically
            // (user requested), we ignore each player body's colliders
            // against the target's colliders via Physics.IgnoreCollision.
            // MovingTarget hooks Event_Everyone_OnPlayerBodySpawned and
            // re-applies the ignore for players who join AFTER spawn.

            Rigidbody rb = obj.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }

            MovingTarget target = obj.AddComponent<MovingTarget>();
            target.playerBody     = callerRb;
            target.mod            = this;
            target.ownerClientId  = caller.OwnerClientId;
            target.ownerUsername  = caller.Username != null ? caller.Username.Value.ToString() : "?";
            target.variantLabel   = variantLabel;
            target.durationSeconds = 300f;  // 5 minutes
            ushort targetId = AllocPropId();
            target.propId = targetId;

            _targetsByPlayer[caller.OwnerClientId] = target;

            // Tint the server-side instance for the host's own view (host's
            // GameObject IS the visible one — pure clients get a separate
            // visual via ApplyPropSpawnClientSide which tints there too).
            // Dedicated server skips this branch since there's no UI.
            // Rebind bundle shaders FIRST so the tint lands on the lit material
            // and the host's target actually shades under the sun + lamps.
            RelightRuntimePropVisual(obj);
            TintTargetForLocalViewer(obj, caller.OwnerClientId);

            // Owner flows in the wire payload so each remote client can
            // colour the target based on whether they own it.
            OpenWorldNetworkSync.BroadcastPropSpawn(
                targetId, PropType.Target, spawnPos, Quaternion.identity, scale,
                caller.OwnerClientId);
            Debug.Log("[OWP] " + variantLabel + " spawned for client " + caller.OwnerClientId
                      + " (scale=" + scale + ", id=" + targetId + ").");

            // Drive the owner's HUD overlay: phase = variant label, time =
            // 5-min countdown.  Host gets a direct local call; remote
            // clients receive a CMM message handled by ActivityHud on
            // their side.  Sent AFTER the prop broadcast so the visual
            // and the activity appear together.
            OpenWorldNetworkSync.SendActivityToClient(
                caller.OwnerClientId, begin: true, variantLabel, target.durationSeconds);

            // Brief "press X to respawn your puck" tip on the owner's HUD.
            // 0xFF = solo practice; a short per-client cooldown inside
            // Server_AnnounceRespawnTip keeps consecutive targets from
            // re-popping it every round.
            OpenWorldNetworkSync.Server_AnnounceRespawnTip(caller.OwnerClientId, 0xFF);
        }

        /// <summary>
        /// Called from MovingTarget.Despawn before it self-destructs so
        /// the per-player dict doesn't end up holding a dead reference.
        /// Match-by-reference: a stale entry for an old target should NOT
        /// kick out the player's new one if they re-spawned in the same
        /// frame the old one expired.
        /// </summary>
        internal void NotifyTargetExpired(ulong clientId, MovingTarget which)
        {
            if (_targetsByPlayer.TryGetValue(clientId, out var current)
                && current == which)
            {
                _targetsByPlayer.Remove(clientId);
            }
        }

        void SpawnRandomGates(Player caller)
        {
            if (cgatePrefab == null || ncgatePrefab == null)
            {
                Debug.LogError("Gate prefabs not loaded!");
                return;
            }

            // Caller's altitude is just the raycast start point — fall back
            // to 5m if the caller isn't resolvable so the function still works
            // when invoked from contexts without a player ref.
            float raycastY = (caller != null && caller.PlayerBody != null
                ? caller.PlayerBody.transform.position.y
                : 0f) + 5f;

            float minX = -20f, maxX = 20f, minZ = -45f, maxZ = 45f;
            int gatesToSpawn = 100;
            float minSpacing = 3f;

            List<Vector3> placedPositions = new List<Vector3>();
            int attempts = 0, maxAttempts = 500;

            while (placedPositions.Count < gatesToSpawn && attempts < maxAttempts)
            {
                attempts++;

                float x = Random.Range(minX, maxX);
                float z = Random.Range(minZ, maxZ);
                Vector3 spawnPos = new Vector3(x, raycastY, z);

                if (Physics.Raycast(spawnPos, Vector3.down, out RaycastHit hit, 20f))
                    spawnPos = hit.point + Vector3.up * 0.05f;
                else
                    continue;

                bool tooClose = false;
                foreach (Vector3 pos in placedPositions)
                {
                    if (Vector3.Distance(pos, spawnPos) < minSpacing) { tooClose = true; break; }
                }
                if (tooClose) continue;

                placedPositions.Add(spawnPos);

                Quaternion rot = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);

                // Dual-prefab pattern: cgate provides collision, ncgate the
                // visual.  Bundle author owns the look — we just instantiate
                // both at the spawn pose and let physics setup add what's
                // missing on the cgate side.
                GameObject cgate = Instantiate(cgatePrefab, spawnPos, rot);
                spawnedObjects.Add(cgate);
                GameObject ncgate = Instantiate(ncgatePrefab, spawnPos, rot);
                spawnedObjects.Add(ncgate);
                // Host renders these server instances — light both gates.
                RelightRuntimePropVisual(cgate);
                RelightRuntimePropVisual(ncgate);

                AddMeshCollidersIfMissing(cgate);

                Rigidbody rb = cgate.GetComponent<Rigidbody>();
                if (rb == null)
                {
                    rb = cgate.AddComponent<Rigidbody>();
                    rb.isKinematic = true;
                    rb.useGravity = false;
                }

                OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.CGate,  spawnPos, rot, 1f);
                OpenWorldNetworkSync.BroadcastPropSpawn(AllocPropId(), PropType.NCGate, spawnPos, rot, 1f);
            }

            Debug.Log("Spawned " + placedPositions.Count + " random gates (+ broadcast).");
        }

        // ── Client-side visual prop spawn / clear ──────────────────────
        //
        // CMM PropSpawn handler enqueues a payload; PuckAttackBehaviour.Update
        // drains the queue and calls these on the main thread.  Visual-only:
        // colliders + rigidbodies are stripped so the server's physics copy
        // stays authoritative (no client-side ghost collisions).

        internal void ApplyPropSpawnClientSide(ushort id, Net.PropType type, Vector3 pos, Quaternion rot, float scale,
                                                 ulong ownerClientId)
        {
            // DartMarker is synthetic — no bundle prefab.  It renders as the
            // procedural additive glow halo (see BuildGlowMarkerClientSide),
            // team-tinted so players can read whose hit it was.  `scale`
            // carries the visual diameter in metres.
            if (type == Net.PropType.DartMarker)
            {
                BuildGlowMarkerClientSide(id, pos, rot, scale,
                    TeamColor(ResolveTeamForClient(ownerClientId)));
                return;
            }

            // SkeeballGlow — same procedural additive halo as DartMarker,
            // but tinted to the scoring zone instead of a team.  The zone
            // POINTS value rides in the ownerClientId field (see PropType
            // note); map it to the pink / cyan / green disc palette.
            if (type == Net.PropType.SkeeballGlow)
            {
                BuildGlowMarkerClientSide(id, pos, rot, scale,
                    SkeeballDuel.PopColor((int)ownerClientId));
                return;
            }

            GameObject prefab = ResolvePropPrefab(type);
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] ApplyPropSpawnClientSide: unknown prop type " + type);
                return;
            }

            GameObject obj = Instantiate(prefab, pos, rot);
            if (scale != 1f) obj.transform.localScale *= scale;

            // Strip everything physics-related — server is authoritative.
            foreach (var c in obj.GetComponentsInChildren<Collider>(true))
                if (c != null) Destroy(c);
            foreach (var rb in obj.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);

            // Rebind bundle shaders to the game's URP/Lit so the prop shades
            // under the sun + lamps — same fix the dartboard needed (bundle
            // materials carry a stripped-variant copy of URP/Lit and render
            // unlit until rebound).  Runs BEFORE the target tint below so the
            // green/red colour lands on the rebound (lit) material.
            RelightRuntimePropVisual(obj);

            // Per-player target colouring: own target stays green; other
            // players' targets render red so there's no confusion about
            // which target reacts to YOUR puck.
            if (type == Net.PropType.Target)
            {
                TintTargetForLocalViewer(obj, ownerClientId);
                // Hide renderers for the 3-2-1-GO countdown to match the
                // server-side MovingTarget.Start renderer-disable.  Coroutine
                // re-enables them after the countdown duration so client
                // visual + server state stay in lock-step at "GO!".
                SetRenderersEnabled(obj, false);
                StartCoroutine(RevealTargetAfter(obj, MovingTarget.CountdownSeconds));
            }

            clientPropObjects.Add(obj);
            if (id != 0) clientPropById[id] = obj;
        }

        // Procedural glow-marker spawn (used by DartMarker).  The marker is
        // purely the additive glow — no solid mesh.  We make an empty anchor
        // GameObject that carries the marker's world position/rotation/scale
        // (so the glow halo, added as a child, inherits the right size and
        // sits exactly at the spawn point) but renders nothing itself;
        // AttachGlowHalo does all the visible work in the given colour.  No
        // bundle prefab, no physics.  Tracked alongside other client props so
        // /clearobjects + scene teardown sweep it.
        private void BuildGlowMarkerClientSide(ushort id, Vector3 pos, Quaternion rot, float diameter, Color color)
        {
            GameObject obj = new GameObject("OWP_GlowMarker_" + id);
            obj.transform.position = pos;
            obj.transform.rotation = rot;
            float d = diameter > 0f ? diameter : 0.08f;
            obj.transform.localScale = new Vector3(d, d, d);

            // Self-emitting glow: a camera-facing additive "halo" sprite
            // parented to the anchor.  Unlike a real Light (which only
            // brightens nearby surfaces and shows nothing against open
            // space), additive blending adds its own colour over whatever's
            // behind it — so the marker reads as a self-lit glow that always
            // presents head-on no matter the viewing angle.  It's a child
            // object so it rides the anchor's transform (inheriting the `d`
            // scale set above) and is destroyed with it on despawn / teardown.
            AttachGlowHalo(obj, color);

            clientPropObjects.Add(obj);
            if (id != 0) clientPropById[id] = obj;
        }

        // Cached URP/Unlit (or legacy Unlit/Color fallback) shader, used as
        // the base for the glow material.  Resolved on first marker spawn;
        // null until then.  Cached per-process because Shader.Find is
        // O(shader_count) and the result never changes for a given build.
        private static Shader _markerShader;

        private static Shader ResolveMarkerShader()
        {
            if (_markerShader != null) return _markerShader;
            _markerShader = Shader.Find("Universal Render Pipeline/Unlit");
            if (_markerShader == null)
                _markerShader = Shader.Find("Unlit/Color");
            if (_markerShader == null)
                Debug.LogWarning("[OWP] GlowMarker: no Unlit shader found — glow markers will fail to render.");
            return _markerShader;
        }

        // Cached URP/Lit shader for runtime-spawned bundle props.  Same
        // rationale as ResolveMarkerShader — Shader.Find is O(shader_count)
        // and the result never changes for the process.
        private static Shader _propLitShader;

        private static Shader ResolvePropLitShader()
        {
            if (_propLitShader != null) return _propLitShader;
            _propLitShader = Shader.Find("Universal Render Pipeline/Lit");
            if (_propLitShader == null)
                _propLitShader = Shader.Find("Standard");
            if (_propLitShader == null)
                Debug.LogWarning("[OWP] RelightRuntimePropVisual: no Lit shader found — props will render unlit.");
            return _propLitShader;
        }

        /// <summary>
        /// Rebind every material on a runtime-instantiated bundle prop (target,
        /// zigzag, presets, gates) onto the running GAME's URP/Lit shader and
        /// apply the standard lit-surface light setup, so the prop shades under
        /// the sun + lamps.
        ///
        /// WHY: a material loaded from the mod AssetBundle carries the BUNDLE'S
        /// OWN copy of URP/Lit — compiled in the asset-authoring project with
        /// its lighting variants stripped — so it renders UNLIT even though
        /// <c>mat.shader.name</c> still reads "Universal Render Pipeline/Lit".
        /// Pointing the material at <see cref="ResolvePropLitShader"/>'s result
        /// (the game's shader, every variant compiled in) is what lets light
        /// land.  Names match but the shader OBJECTS differ, so we rebind on
        /// reference-inequality.  Authored colour is preserved (Unity carries
        /// material properties across a same-named rebind), so the per-viewer
        /// target tint applied afterward still shows.  Materials are also forced
        /// opaque with baked emission killed so the surface shades instead of
        /// rendering flat / self-lit — correct for the solid props this is used on.
        /// </summary>
        internal static void RelightRuntimePropVisual(GameObject obj)
        {
            if (obj == null) return;
            Shader lit = ResolvePropLitShader();
            if (lit == null) return;

            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;

                var mats = r.sharedMaterials;
                if (mats != null)
                {
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var mat = mats[i];
                        if (mat == null) continue;
                        if (!ReferenceEquals(mat.shader, lit)) mat.shader = lit;
                        // Force opaque + kill baked emission so the surface
                        // shades instead of rendering flat / self-lit.
                        if (mat.HasProperty("_Surface"))       mat.SetFloat("_Surface", 0f);
                        if (mat.HasProperty("_EmissionColor")) mat.DisableKeyword("_EMISSION");
                    }
                }

                r.shadowCastingMode    = UnityEngine.Rendering.ShadowCastingMode.On;
                r.receiveShadows       = true;
                r.lightProbeUsage      = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
            }
        }

        // Look up the marker owner's team via PlayerManager → Player.Team.
        // Falls back to PlayerTeam.None when the player isn't resolvable
        // (disconnected mid-clear, spectator) so a marker still gets a
        // visible neutral colour rather than rendering pure white default.
        private static PlayerTeam ResolveTeamForClient(ulong clientId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            return p != null ? p.Team : PlayerTeam.None;
        }

        // Colour ramp matching vanilla scoreboard tinting:
        //   Blue → bright sky-blue
        //   Red  → bright crimson
        //   None → neutral grey (spectator / pre-team-select / unresolved)
        private static Color TeamColor(PlayerTeam team)
        {
            switch (team)
            {
                case PlayerTeam.Blue: return new Color(0.45f, 0.60f, 1.00f);
                case PlayerTeam.Red:  return new Color(1.00f, 0.45f, 0.45f);
                default:              return new Color(0.85f, 0.85f, 0.85f);
            }
        }

        // ── Glow marker halo ───────────────────────────────────────────
        //
        // The "screen effect" glow: a small quad textured with a soft radial
        // gradient, on an additive unlit material.  Additive blending means
        // it ADDS its colour to the framebuffer (rather than lighting
        // geometry), so it looks self-lit and needs nothing behind it —
        // exactly the bloom-like halo we want, independent of whether the
        // scene has post-process bloom.  A GlowBillboard keeps the quad
        // facing the camera (so it never foreshortens to a sliver at grazing
        // angles) and biases it a few cm toward the camera so the glow stays
        // in front of any surface it sits on and can't be clipped by it.
        // Quad + texture + material are all cached/shared; the per-marker
        // cost is one child GameObject with a MeshRenderer that's destroyed
        // alongside the marker.  Size comes from the parent anchor's scale,
        // so no diameter is passed in here.

        private void AttachGlowHalo(GameObject marker, Color color)
        {
            Material glowMat = GetOrCreateGlowMaterial(color);
            Mesh quad = GetQuadMesh();
            if (glowMat == null || quad == null) return;   // shader/mesh unavailable

            var halo = new GameObject("OWP_GlowMarkerHalo");
            halo.transform.SetParent(marker.transform, false);
            halo.transform.localPosition = Vector3.zero;
            // localScale is a MULTIPLE of the parent's scale, so the halo ends
            // up a few × wider than the marker anchor regardless of its size —
            // a soft aura around the spawn point.
            halo.transform.localScale = Vector3.one * 3.5f;

            var mf = halo.AddComponent<MeshFilter>();
            mf.sharedMesh = quad;
            var mr = halo.AddComponent<MeshRenderer>();
            mr.sharedMaterial       = glowMat;
            mr.shadowCastingMode    = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows       = false;
            mr.lightProbeUsage      = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

            halo.AddComponent<GlowBillboard>();
        }

        // Cached unit quad mesh (1×1 in the XY plane) used for every glow
        // halo.  Pulled once from a throwaway primitive so we don't author
        // the verts/uvs by hand; the temp GameObject is destroyed but Unity
        // keeps the shared Mesh alive as long as something references it.
        private static Mesh _quadMesh;
        private static Mesh GetQuadMesh()
        {
            if (_quadMesh != null) return _quadMesh;
            var temp = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var mf = temp.GetComponent<MeshFilter>();
            _quadMesh = mf != null ? mf.sharedMesh : null;
            Destroy(temp);
            return _quadMesh;
        }

        // Soft radial glow texture: white RGB, alpha falling off from 1 at
        // the centre to 0 at the edge (squared for a tighter hot core).
        // Generated once and shared by every glow material.
        private static Texture2D _glowTexture;
        private static Texture2D GetGlowTexture()
        {
            if (_glowTexture != null) return _glowTexture;
            const int s = 64;
            var tex = new Texture2D(s, s, TextureFormat.RGBA32, false)
            {
                name       = "OWP_GlowMarker_Tex",
                wrapMode   = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var px = new Color[s * s];
            float c = (s - 1) * 0.5f;
            for (int y = 0; y < s; y++)
            for (int x = 0; x < s; x++)
            {
                float dx = (x - c) / c, dy = (y - c) / c;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);   // 0 centre .. ~1 edge
                float a = Mathf.Clamp01(1f - dist);
                a *= a;                                        // tighter, brighter core
                px[y * s + x] = new Color(1f, 1f, 1f, a);
            }
            tex.SetPixels(px);
            tex.Apply(false);
            _glowTexture = tex;
            return tex;
        }

        // Per-COLOUR additive glow material, cached so every marker of the
        // same tint shares one Material instance (the dart-hit team colours
        // today).  Keyed on a quantised 8-bit-per-channel colour code rather
        // than the raw Color, so a computed tint that differs only by float
        // drift still reuses the cached Material instead of leaking a fresh
        // one per spawn.  Reuses the same Unlit shader as the markers, then
        // forces transparent + alpha-weighted-additive blending so the radial
        // texture reads as a soft halo that brightens (never darkens)
        // whatever's behind it.
        private static readonly Dictionary<int, Material> _glowMaterials
            = new Dictionary<int, Material>();
        private static Material GetOrCreateGlowMaterial(Color color)
        {
            int key = ColorKey(color);
            if (_glowMaterials.TryGetValue(key, out var existing) && existing != null)
                return existing;

            Shader sh = ResolveMarkerShader();   // URP/Unlit, else legacy Unlit/Color
            if (sh == null) return null;

            var mat = new Material(sh) { name = "OWP_GlowMarker_Mat" };

            Texture2D tex = GetGlowTexture();
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);

            // Push past 1.0 so it stays vivid and bloom-hot where HDR/bloom
            // exists; clamps gracefully to a bright tint where it doesn't.
            Color hot = new Color(color.r * 1.6f, color.g * 1.6f, color.b * 1.6f, 1f);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", hot);
            if (mat.HasProperty("_Color"))     mat.SetColor("_Color",     hot);

            ConfigureAdditiveTransparent(mat);
            _glowMaterials[key] = mat;
            return mat;
        }

        // Pack a colour into a stable 24-bit key (8 bits/channel) so the
        // material cache is keyed on the visible colour and immune to tiny
        // float drift.  Alpha is ignored — the glow material forces it to 1.
        private static int ColorKey(Color c)
        {
            int r = Mathf.Clamp(Mathf.RoundToInt(c.r * 255f), 0, 255);
            int g = Mathf.Clamp(Mathf.RoundToInt(c.g * 255f), 0, 255);
            int b = Mathf.Clamp(Mathf.RoundToInt(c.b * 255f), 0, 255);
            return (r << 16) | (g << 8) | b;
        }

        // Force a material into transparent, alpha-weighted-additive blending
        // (SrcAlpha, One) with no depth write and double-sided culling.  Done
        // at runtime via the standard blend properties URP/Unlit and the
        // built-in unlit shaders expose; runtime SetFloat doesn't re-trigger
        // URP's editor-time blend validation, so these stick.  Double-sided
        // (_Cull Off) means we don't care which way the billboard quad faces.
        private static void ConfigureAdditiveTransparent(Material mat)
        {
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);   // 0 opaque, 1 transparent
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
            if (mat.HasProperty("_ZWrite"))   mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull"))     mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);

            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.SetShaderPassEnabled("ShadowCaster", false);
            mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;   // 3000
        }

        // Disable / enable every renderer in the target's subtree.  Used
        // to hide the visual during the 3-2-1-GO countdown.  Walks
        // children so multi-mesh prefabs (the actual target prop has
        // several meshes) are fully hidden.
        private static void SetRenderersEnabled(GameObject targetObj, bool enabled)
        {
            if (targetObj == null) return;
            foreach (var r in targetObj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = enabled;
        }

        private System.Collections.IEnumerator RevealTargetAfter(GameObject targetObj, float delaySeconds)
        {
            yield return new WaitForSeconds(delaySeconds);
            SetRenderersEnabled(targetObj, true);
        }

        /// <summary>
        /// Sets every renderer's material colour on <paramref name="targetObj"/>
        /// based on whether the local client owns it.  Owner sees green
        /// (matches the prefab's default), other viewers see red.  Uses
        /// `material` (per-renderer instance), NOT `sharedMaterial`, so
        /// other GameObjects using the same source material aren't tinted.
        /// </summary>
        internal static void TintTargetForLocalViewer(GameObject targetObj, ulong ownerClientId)
        {
            if (targetObj == null) return;
            var nm = Unity.Netcode.NetworkManager.Singleton;
            ulong localId = nm != null ? nm.LocalClientId : ulong.MaxValue;
            bool isOwner = ownerClientId == localId;
            Color tint = isOwner ? Color.green : Color.red;

            foreach (var r in targetObj.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                var mat = r.material;
                if (mat != null) mat.color = tint;
            }
        }

        internal void ApplyPropMoveClientSide(ushort id, Vector3 pos, Quaternion rot)
        {
            if (id == 0) return;
            if (!clientPropById.TryGetValue(id, out var obj) || obj == null) return;
            obj.transform.position = pos;
            obj.transform.rotation = rot;
        }

        internal void ApplyPropClearClientSide()
        {
            foreach (GameObject obj in clientPropObjects)
                if (obj != null) Destroy(obj);
            clientPropObjects.Clear();
            clientPropById.Clear();
            Debug.Log("[OWP] Visual props cleared (client side).");
        }

        /// <summary>
        /// Client-side: destroy the single prop with id <paramref name="id"/>
        /// and drop it from the tracking dict.  Counterpart to the server's
        /// BroadcastPropDespawn — fired when a per-player target is expired
        /// or replaced.  Idempotent (no-op if the id isn't tracked).
        /// </summary>
        internal void ApplyPropDespawnClientSide(ushort id)
        {
            if (id == 0) return;
            if (!clientPropById.TryGetValue(id, out var obj)) return;
            if (obj != null)
            {
                clientPropObjects.Remove(obj);
                Destroy(obj);
            }
            clientPropById.Remove(id);
        }

        private GameObject ResolvePropPrefab(Net.PropType type)
        {
            switch (type)
            {
                case Net.PropType.Zigzag:        return zigzagPrefab;
                case Net.PropType.GridReference: return gridReferencePrefab;
                case Net.PropType.Preset1:       return preset1Prefab;
                case Net.PropType.Preset1C:      return preset1CPrefab;
                case Net.PropType.Target:        return targetPrefab;
                case Net.PropType.CGate:         return cgatePrefab;
                case Net.PropType.NCGate:        return ncgatePrefab;
                default: return null;
            }
        }
    }

    /// <summary>
    /// Keeps a glow-marker quad facing the active camera every frame so the
    /// additive halo always presents head-on (a flat quad seen edge-on would
    /// foreshorten to an invisible sliver), and biases it a few cm toward the
    /// camera so the glow sits in front of any surface it's resting on and
    /// can't be occluded/clipped by that surface at grazing angles.  Only the
    /// visual quad is biased — the marker it's anchored to keeps its real
    /// position, so the offset is imperceptible.  Runs in LateUpdate so it
    /// picks up the final camera pose for the frame; the camera reference is
    /// cached statically and re-resolved only when it goes null (scene reload
    /// / camera swap), since Camera.main does a tagged-object lookup we don't
    /// want to pay per marker per frame.
    /// </summary>
    public class GlowBillboard : MonoBehaviour
    {
        private static Camera _cam;

        // How far to pull the glow toward the camera, in metres.  Big enough
        // to clear the surface it rests on at normal viewing angles, small
        // enough to be invisible as a position shift.  Clamped to half the
        // camera distance so a close-up camera can't push the glow behind
        // itself.
        private const float CameraBiasMeters = 0.12f;

        void LateUpdate()
        {
            if (_cam == null) _cam = Camera.main;
            if (_cam == null) return;

            Transform anchor = transform.parent;
            Vector3 anchorPos = anchor != null ? anchor.position : transform.position;
            Vector3 toCam = _cam.transform.position - anchorPos;
            float dist = toCam.magnitude;
            if (dist < 1e-4f) return;
            Vector3 dir = toCam / dist;

            transform.position = anchorPos + dir * Mathf.Min(CameraBiasMeters, dist * 0.5f);
            // Face the camera; material culling is off, so which way the
            // quad's normal points doesn't matter.
            transform.rotation = Quaternion.LookRotation(-dir, _cam.transform.up);
        }
    }
}
