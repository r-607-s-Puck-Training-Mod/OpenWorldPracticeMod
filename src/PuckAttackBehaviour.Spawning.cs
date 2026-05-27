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
            // DartMarker is synthetic — no bundle prefab.  Build the visual
            // procedurally as a small owner-tinted sphere primitive so
            // every player can read the board: green for their own hits,
            // red for everyone else's.  `scale` carries the diameter in
            // metres (set by DartBoardSticker.MarkerDiameterMeters).
            if (type == Net.PropType.DartMarker)
            {
                BuildDartMarkerClientSide(id, pos, rot, scale, ownerClientId);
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

        // Procedural DartMarker spawn.  Tiny team-tinted sphere stamped
        // onto the dartboard where a puck landed.  No bundle prefab, no
        // physics — and no actual Light component either: the marker
        // just needs to LOOK like a glow.  We do that with a URP/Unlit
        // shader at the team-color value, which always renders at full
        // brightness regardless of scene lighting (so the sphere reads
        // as a self-lit ball whether it's in direct sun or shaded by
        // the dartboard's overhang).  Tracked alongside other client
        // props so /clearobjects + scene teardown sweep it.
        //
        // Materials + shader are cached statically (one Material per
        // team color) so spawning N markers no longer allocates N
        // Material instances that would leak after Destroy(GameObject)
        // — Unity doesn't auto-destroy materials assigned via r.material.
        private void BuildDartMarkerClientSide(ushort id, Vector3 pos, Quaternion rot, float diameter, ulong ownerClientId)
        {
            // GameObject.CreatePrimitive ships a SphereCollider we don't
            // want (server is authoritative, and we don't want the
            // marker to bump the puck on subsequent throws).  Destroy
            // it immediately after creation.
            GameObject obj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            obj.name = "OWP_DartMarker_" + id;
            obj.transform.position = pos;
            obj.transform.rotation = rot;
            float d = diameter > 0f ? diameter : 0.08f;
            obj.transform.localScale = new Vector3(d, d, d);

            var col = obj.GetComponent<Collider>();
            if (col != null) Destroy(col);

            var r = obj.GetComponent<Renderer>();
            if (r != null)
            {
                PlayerTeam team = ResolveTeamForClient(ownerClientId);
                Material shared = GetOrCreateMarkerMaterial(team);
                if (shared != null) r.sharedMaterial = shared;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows    = false;
            }

            clientPropObjects.Add(obj);
            if (id != 0) clientPropById[id] = obj;
        }

        // Cached URP/Unlit (or legacy Unlit/Color fallback) shader.
        // Resolved on first marker spawn; null until then.  Cached
        // per-process because Shader.Find is O(shader_count) and the
        // result never changes for a given build.
        private static Shader _markerShader;
        // Cached marker materials per team.  Assigned via sharedMaterial
        // so every marker of the same team points at one Material
        // instance — Destroy(GameObject) on individual markers won't
        // leak materials, and the dict outlives the GameObjects.
        // Cleared by DartBoardSticker.ClearAllMarkerTracking? No —
        // these are render-side state, not tracking state, and re-using
        // them across rounds is the whole point.
        private static readonly Dictionary<PlayerTeam, Material> _markerMaterials
            = new Dictionary<PlayerTeam, Material>();

        private static Material GetOrCreateMarkerMaterial(PlayerTeam team)
        {
            if (_markerMaterials.TryGetValue(team, out var existing) && existing != null)
                return existing;

            if (_markerShader == null)
            {
                _markerShader = Shader.Find("Universal Render Pipeline/Unlit");
                if (_markerShader == null)
                    _markerShader = Shader.Find("Unlit/Color");
                if (_markerShader == null)
                {
                    Debug.LogWarning("[OWP] DartMarker: no Unlit shader found — markers will use default material (likely magenta).");
                    return null;
                }
            }

            Color tint = TeamColor(team);
            // HDR-multiply to give a slight bloom-hot quality if the
            // post-process bloom is active.
            Color hot = new Color(tint.r * 1.4f, tint.g * 1.4f, tint.b * 1.4f, 1f);
            var mat = new Material(_markerShader);
            mat.name = "OWP_DartMarker_Mat_" + team;
            // URP/Unlit uses _BaseColor; legacy unlit uses _Color.
            // Set BOTH (HasProperty-guarded) so whichever the active
            // shader actually reads is correctly tinted.
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", hot);
            if (mat.HasProperty("_Color"))     mat.SetColor("_Color",     hot);
            _markerMaterials[team] = mat;
            return mat;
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
}
