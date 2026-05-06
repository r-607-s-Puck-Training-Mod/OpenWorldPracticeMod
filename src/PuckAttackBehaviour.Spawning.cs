using System.Collections;
using System.Collections.Generic;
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

            spawnPos.y = 0.2f;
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

        // ── Practice prop spawners ─────────────────────────────────────

        void SpawnZigzag()
        {
            Debug.Log("SpawnZigzag called");

            if (!IsWarmupByPuckCount()) return;

            if (zigzagPrefab == null)
            {
                Debug.LogError("zigzagPrefab is null!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 spawnPos = playerBody.position;

            if (Physics.Raycast(playerBody.position, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;

            spawnPos.y += 0.05f;

            float playerYRotation = playerBody.transform.eulerAngles.y;
            Quaternion rotation = Quaternion.Euler(0f, playerYRotation, 0f);

            GameObject obj = Instantiate(zigzagPrefab, spawnPos, rotation);
            spawnedObjects.Add(obj);

            Collider col = obj.GetComponentInChildren<Collider>();
            if (col != null)
            {
                float bottomOffset = col.bounds.min.y - obj.transform.position.y;
                obj.transform.position -= new Vector3(0f, bottomOffset, 0f);
            }

            Debug.Log("Zigzag spawned");
        }

        void SpawnGridReference()
        {
            Debug.Log("SpawnGridReference called");

            if (gridReferencePrefab == null)
            {
                Debug.LogError("gridReferencePrefab is null!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 spawnPos = playerBody.position;

            if (Physics.Raycast(playerBody.position, Vector3.down, out RaycastHit hit, 10f))
                spawnPos = hit.point;

            spawnPos.y += 0.05f;

            float playerYRotation = playerBody.transform.eulerAngles.y;
            Quaternion rotation = Quaternion.Euler(0f, playerYRotation, 0f);

            GameObject obj = Instantiate(gridReferencePrefab, spawnPos, rotation);
            spawnedObjects.Add(obj);

            Debug.Log("GridReference spawned");
        }

        void ClearObjects()
        {
            foreach (GameObject obj in spawnedObjects)
            {
                if (obj != null)
                    Destroy(obj);
            }

            spawnedObjects.Clear();
            Debug.Log("All spawned objects cleared");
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

            Quaternion rotation = Quaternion.Euler(0f, 0f, 0f);

            GameObject obj = Instantiate(preset1Prefab, spawnPos, rotation);
            spawnedObjects.Add(obj);

            Debug.Log("ncPreset1 spawned at center");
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

            Debug.Log("cPreset1 spawned with proper collisions");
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

            MeshFilter[] meshes = obj.GetComponentsInChildren<MeshFilter>(true);

            foreach (MeshFilter mf in meshes)
            {
                if (mf.sharedMesh == null)
                    continue;

                MeshCollider existing = mf.GetComponent<MeshCollider>();

                if (existing == null)
                {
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

                    if (iceLayer >= 0)
                        mf.gameObject.layer = iceLayer;
                }
            }
        }

        IEnumerator EnableCollisionsNextFrame(GameObject obj)
        {
            yield return null;
            MeshCollider[] cols = obj.GetComponentsInChildren<MeshCollider>();
            foreach (var col in cols)
                col.enabled = true;
        }

        void SpawnTarget(float scale)
        {
            if (targetPrefab == null) return;
            InitializeIfNeeded();
            if (!initialized) return;

            Vector3 forward = playerBody.transform.forward;
            forward.y = 0f;
            forward.Normalize();

            float randomAngle = Random.Range(-60f, 60f);
            float baseDistance = Random.Range(10f, 25f);
            float speedFactor = playerBody.linearVelocity.magnitude;
            float extraDistance = speedFactor * 0.5f;
            float randomDistance = baseDistance + extraDistance;

            Quaternion rot = Quaternion.Euler(0f, randomAngle, 0f);
            Vector3 direction = rot * forward;

            Vector3 spawnPos = playerBody.position + direction * randomDistance;

            if (Physics.Raycast(spawnPos + Vector3.up * 5f, Vector3.down, out RaycastHit hit, 20f))
                spawnPos.y = hit.point.y + 0.05f;
            else
                spawnPos.y = 0.05f;

            spawnPos = ClampToRink(spawnPos);

            GameObject obj = Instantiate(targetPrefab, spawnPos, Quaternion.identity);
            obj.transform.localScale *= scale;
            spawnedObjects.Add(obj);

            AddMeshCollidersIfMissing(obj);

            Rigidbody rb = obj.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }

            MovingTarget target = obj.AddComponent<MovingTarget>();
            target.playerBody = playerBody;
            target.mod = this;

            currentTarget = obj;

            Debug.Log("Target spawned inside court bounds");
        }

        void SpawnRandomGates()
        {
            if (cgatePrefab == null || ncgatePrefab == null)
            {
                Debug.LogError("Gate prefabs not loaded!");
                return;
            }

            InitializeIfNeeded();
            if (!initialized) return;

            float minX = -20f;
            float maxX = 20f;
            float minZ = -45f;
            float maxZ = 45f;

            int gatesToSpawn = 100;
            float minSpacing = 3f;

            List<Vector3> placedPositions = new List<Vector3>();

            int attempts = 0;
            int maxAttempts = 500;

            while (placedPositions.Count < gatesToSpawn && attempts < maxAttempts)
            {
                attempts++;

                float x = Random.Range(minX, maxX);
                float z = Random.Range(minZ, maxZ);

                Vector3 spawnPos = new Vector3(x, playerBody.position.y + 5f, z);

                if (Physics.Raycast(spawnPos, Vector3.down, out RaycastHit hit, 20f))
                    spawnPos = hit.point + Vector3.up * 0.05f;
                else
                    continue;

                bool tooClose = false;
                foreach (Vector3 pos in placedPositions)
                {
                    if (Vector3.Distance(pos, spawnPos) < minSpacing)
                    {
                        tooClose = true;
                        break;
                    }
                }
                if (tooClose) continue;

                placedPositions.Add(spawnPos);

                Quaternion rot = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);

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
            }

            Debug.Log("Spawned " + placedPositions.Count + " random gates");
        }
    }
}
