using System.Collections;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Open-world spawn / return logic, split across server and client roles.
    ///
    /// Server (authoritative physics):
    ///   - Spawns the platform prefabs WITH colliders, strips renderers off them.
    ///   - Recursively forces every collider GameObject onto the "Ice" layer so
    ///     StickPositioner.OnGrounded fires Server_Play(...) for stick taps.
    ///   - Broadcasts CMM "Enter" so every connected client knows to render the
    ///     visual half locally.
    ///
    /// Client (visuals only):
    ///   - Spawns the same prefabs WITHOUT colliders, applies lighting/shaders.
    ///   - Extends AudioReverbZone so the open world is "inside" the reverb
    ///     volume (no muffled / echoless sound).
    ///
    /// Both sides:
    ///   - Switch SynchronizedObjectManager position quantisation precision
    ///     from 655 → 100, expanding the network range from ~50 m to ~327 m.
    ///     (NetworkBoundsPatch handles the Harmony patch / field swap.)
    ///
    /// The world is persistent: /openworld is idempotent on the server, and
    /// /return just teleports the caller back without tearing the world down,
    /// so multiple players can share it concurrently on a dedicated server.
    /// </summary>
    public partial class PuckAttackBehaviour
    {
        // ────────────────────────────────────────────────────────────────
        // Auto-spawn entry point — fires from OnSceneLoaded("level_default").
        // No more /openworld chat command; the open world IS the level.
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Server-driven coroutine.  Waits for the asset bundle prefabs to
        /// finish loading, then spawns the open-world platform (server) and
        /// applies the visual half if we have a display (host).  Pure clients
        /// pick up visuals via the existing CMM Enter broadcast and the
        /// PendingClientEnter handler in Update().
        /// </summary>
        IEnumerator AutoSpawnOpenWorld()
        {
            // Pure clients wait for the server's CMM Enter — running the
            // client-side path before the server has its precision flipped
            // would cause a brief desync where positions decode wrong.
            if (!NetworkRoles.IsServer)
                yield break;

            // Bundle loads in Awake but the AssetBundle.LoadAsset calls can
            // race scene load on slower machines.  Retry briefly.
            float deadline = Time.unscaledTime + 30f;
            while (Time.unscaledTime < deadline
                   && (platformPrefab == null || platformNCPrefab == null
                       || platformsPrefab == null || platformTPrefab == null))
            {
                yield return new WaitForSeconds(0.25f);
            }

            if (platformPrefab == null)
            {
                Debug.LogError("[OWP] Auto-spawn aborted: platform prefabs failed to load.");
                yield break;
            }

            // One extra tick so NetworkManager.SceneManager has finished
            // marking the new scene synchronized.
            yield return null;

            SpawnOpenWorld();
        }

        void SpawnOpenWorld()
        {
            if (platformPrefab == null || platformNCPrefab == null
                || platformsPrefab == null || platformTPrefab == null)
            {
                Debug.LogError("One or more platform prefabs are null!");
                return;
            }

            // Network precision expansion has to be live BEFORE any networked
            // object teleports past the ~50 m wrap-around point.
            NetworkBoundsPatch.EnableOpenWorldPrecision();

            // Server side: spawn colliders + broadcast Enter to all clients.
            if (NetworkRoles.IsServer)
                SpawnOpenWorldServerSide();

            // Host (server + client): run the visual half now.  Pure clients
            // will run it from the CMM Enter handler.
            if (NetworkRoles.ShouldRenderVisuals)
                ApplyOpenWorldClientSide();

            Debug.Log("Open world spawn requested (server=" + NetworkRoles.IsServer
                      + ", visuals=" + NetworkRoles.ShouldRenderVisuals + ")");
        }

        // ────────────────────────────────────────────────────────────────
        // SERVER side — spawn collider-only versions of the platforms.
        // ────────────────────────────────────────────────────────────────

        private void SpawnOpenWorldServerSide()
        {
            // Server is authoritative — only spawn the colliders once and
            // re-broadcast for any newly connected clients.
            if (_openWorldSpawnedServer)
            {
                OpenWorldNetworkSync.ServerOpenWorldActive = true;
                OpenWorldNetworkSync.BroadcastEnter();
                Debug.Log("[OWP] Server open world already up — re-broadcasting Enter for new clients.");
                return;
            }

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;
            Quaternion spawnRot = Quaternion.identity;

            GameObject platformObj   = SpawnServerSideObject(platformPrefab,   spawnPos, spawnRot);
            GameObject platformNCObj = SpawnServerSideObject(platformNCPrefab, spawnPos, spawnRot);
            GameObject platformsObj  = SpawnServerSideObject(platformsPrefab,  spawnPos, spawnRot);
            GameObject platformTObj  = SpawnServerSideObject(platformTPrefab,  spawnPos, spawnRot);

            // Fallback: if the "platforms" prefab somehow has no collider in its
            // hierarchy, drop a coarse box so the player can stand on it.
            if (platformsObj != null && platformsObj.GetComponentsInChildren<Collider>().Length == 0)
            {
                BoxCollider box = platformsObj.AddComponent<BoxCollider>();
                box.size = new Vector3(10f, 1f, 10f);
                int iceLayer = LayerMask.NameToLayer("Ice");
                if (iceLayer >= 0) platformsObj.layer = iceLayer;
                Debug.Log("[OWP] Fallback BoxCollider added to platforms (server side).");
            }

            // Kinematic Rigidbodies on every collider root so the puck doesn't
            // try to push them.
            SetupKinematic(platformObj);
            SetupKinematic(platformNCObj);
            SetupKinematic(platformsObj);
            SetupKinematic(platformTObj);

            // Strip the base-game rink colliders (boards/ice layers + goal
            // posts/nets) so the platform colliders we just spawned are the
            // only ground/walls server-side.  Layer-based — the boards live
            // on the "Boards" Unity layer per Puck.decompiled.cs:9227.
            ArenaHider.DisableColliders();

            _openWorldSpawnedServer = true;
            OpenWorldNetworkSync.ServerOpenWorldActive = true;

            OpenWorldNetworkSync.BroadcastEnter();
            Debug.Log("[OWP] Open world colliders spawned + Enter broadcast (server side).");
        }

        /// <summary>
        /// Server helper: instantiate a prefab, strip its renderers (the server
        /// doesn't need visuals), make sure every collider exists, and force
        /// the Ice layer recursively so stick tap sounds fire on contact.
        /// </summary>
        private GameObject SpawnServerSideObject(GameObject prefab, Vector3 pos, Quaternion rot)
        {
            if (prefab == null) return null;

            GameObject obj = Instantiate(prefab, pos, rot);
            openWorldServerObjects.Add(obj);

            // Strip renderers — they cost VRAM/CPU on a headless server and
            // are pointless without a display.
            if (NetworkRoles.IsDedicatedServer)
            {
                Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in renderers)
                {
                    if (r != null) r.enabled = false;
                }
            }

            // Ensure mesh colliders exist for every MeshFilter we find.
            AddMeshCollidersIfMissing(obj);

            // CRITICAL: every GameObject in the platform subtree must be on
            // the Ice layer.  StickPositioner.OnGrounded checks
            //   ground.layer == LayerMask.NameToLayer("Ice")
            // (Puck.decompiled.cs:8529).  We blanket the *entire* hierarchy
            // here — not just collider GameObjects — because the stick raycast
            // can land on a child mesh whose Collider sits a level up; the
            // hit's `transform.gameObject` is the leaf, not the collider's GO.
            ForceIceLayerOnEverything(obj);

            return obj;
        }

        /// <summary>
        /// Forces every GameObject under <paramref name="root"/> onto the
        /// "Ice" Unity layer.  Done blanket-wise (not per-collider) so the
        /// StickPositioner.OnGrounded layer check passes regardless of which
        /// child the raycast actually hits.
        /// </summary>
        private static void ForceIceLayerOnEverything(GameObject root)
        {
            if (root == null) return;

            int iceLayer = LayerMask.NameToLayer("Ice");
            if (iceLayer < 0)
            {
                Debug.LogWarning("[OWP] 'Ice' layer not found — stick tap sounds will not play on open world.");
                return;
            }

            int rewritten = 0;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                if (t.gameObject.layer != iceLayer)
                {
                    t.gameObject.layer = iceLayer;
                    rewritten++;
                }
            }

            if (rewritten > 0)
                Debug.Log("[OWP] Forced " + rewritten + " GameObject(s) onto Ice layer for "
                          + root.name + " (stick tap fix).");
        }

        // ────────────────────────────────────────────────────────────────
        // CLIENT side — spawn render-only versions, apply lighting + reverb.
        // ────────────────────────────────────────────────────────────────

        public void ApplyOpenWorldClientSide()
        {
            if (_openWorldSpawnedClient)
            {
                Debug.Log("[OWP] Client open world already up — skipping Enter.");
                return;
            }

            if (platformPrefab == null || platformNCPrefab == null
                || platformsPrefab == null || platformTPrefab == null)
            {
                Debug.LogWarning("[OWP] Client cannot apply open world — prefabs not loaded yet.");
                return;
            }

            // Make sure the network range is wide enough for the visual half too.
            NetworkBoundsPatch.EnableOpenWorldPrecision();

            // Per-client UI state that used to live in the /openworld chat
            // handler.  Lives here now so dedicated-server pure clients also
            // get it when CMM Enter triggers ApplyOpenWorldClientSide.
            clampEnabled = false;
            SetMinimapEnabled(false);
            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
            }

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null)
            {
                scoreboard.TurnOff();
                Debug.Log("Scoreboard turned off for Open World");
            }

            // Echo / muffled-sound fix from CompetitiveAdjustments.
            AudioEnvironmentTweaks.ExtendForOpenWorld();

            // Force snapshot interpolation on so the wider precision grid's
            // ~13 mm steps don't show as jitter on remote rigidbodies.  We
            // hold the previous value and restore on /return / disable so
            // the player's saved setting isn't trampled.
            NetworkSmoothingTweak.EnableForOpenWorld();

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;
            Quaternion spawnRot = Quaternion.identity;

            GameObject platformObj   = SpawnClientSideObject(platformPrefab,   spawnPos, spawnRot);
            GameObject platformNCObj = SpawnClientSideObject(platformNCPrefab, spawnPos, spawnRot);
            GameObject platformsObj  = SpawnClientSideObject(platformsPrefab,  spawnPos, spawnRot);
            GameObject platformTObj  = SpawnClientSideObject(platformTPrefab,  spawnPos, spawnRot);

            // Disable existing directional lights and add our own warm sun
            // for the open-world platform area.
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional && l.gameObject != sunLightObject)
                    l.enabled = false;
            }
            SpawnSunLight();

            QualitySettings.realtimeReflectionProbes = true;
            QualitySettings.pixelLightCount = 4;

            // Hide the base-game arena renderers locally so the platform isn't
            // overlapping ice/boards/hangar/crowd geometry, plus every Goal's
            // renderers + cloth so the nets disappear.  Per-client.
            ArenaHider.HideRenderers();

            _openWorldSpawnedClient = true;
            Debug.Log("[OWP] Open world visuals spawned (client side).");
        }

        /// <summary>
        /// Client helper: instantiate a prefab purely for rendering, strip
        /// every collider so the visual half doesn't fight the server-side
        /// authoritative physics, then apply lighting.
        /// </summary>
        private GameObject SpawnClientSideObject(GameObject prefab, Vector3 pos, Quaternion rot)
        {
            if (prefab == null) return null;

            GameObject obj = Instantiate(prefab, pos, rot);
            openWorldClientObjects.Add(obj);

            // On a host (server + client) the server already owns the
            // colliders, so the client copy must not have any.  On a pure
            // client we also strip them, since the player Rigidbody is
            // kinematic anyway and can't usefully collide locally.
            Collider[] cols = obj.GetComponentsInChildren<Collider>(true);
            foreach (Collider c in cols)
            {
                if (c != null)
                    Destroy(c);
            }

            // Drop any rigidbodies the prefab carries — pure visual.
            Rigidbody[] rbs = obj.GetComponentsInChildren<Rigidbody>(true);
            foreach (Rigidbody rb in rbs)
            {
                if (rb != null)
                    Destroy(rb);
            }

            ApplyLighting(obj);
            return obj;
        }

        // ────────────────────────────────────────────────────────────────
        // /return — teleport the caller back to the rink without disturbing
        // other players who may still be in the open world.
        // ────────────────────────────────────────────────────────────────

        void ReturnToSpawn()
        {
            InitializeIfNeeded();
            if (!initialized) return;

            if (!hasCapturedOriginalSpawn)
            {
                Debug.Log("Original spawn not captured yet!");
                return;
            }

            playerBody.position = originalSpawnPosition;
            playerBody.rotation = originalSpawnRotation;
            playerBody.linearVelocity = Vector3.zero;
            playerBody.angularVelocity = Vector3.zero;

            // Only clear THIS player's per-session practice props.  The
            // open-world platforms (server colliders + client visuals) stay
            // up so other players still standing on them are unaffected.
            ClearObjects();

            // Local sun is per-player too — kill ours, leave the open world's
            // global sun alone (other players still see it).
            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
            }

            // Restore directional lights so the rink looks normal again.  We
            // intentionally do not touch reverb / network precision because
            // other players may still be in the open world.
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional)
                    l.enabled = true;
            }

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null)
            {
                scoreboard.TurnOn();
                Debug.Log("Scoreboard turned back on");
            }

            Debug.Log("Returned to ORIGINAL spawn (open world left intact for other players).");
        }

        /// <summary>
        /// Full teardown used on mod disable.  Server-side: broadcast Leave to
        /// every connected client and destroy the spawned collider platforms.
        /// Client-side (or host): destroy the local visuals, kill the sunlight,
        /// and restore reverb / smoothing / arena renderers.
        ///
        /// MUST be called BEFORE <see cref="Net.NetworkBoundsPatch.Disable"/> —
        /// otherwise platform GameObjects stay in the scene with the wide-range
        /// network precision torn out from under them, leaving them mid-air on
        /// the next sync tick.
        /// </summary>
        public void TeardownOpenWorldInstance()
        {
            if (NetworkRoles.IsServer)
            {
                try { OpenWorldNetworkSync.BroadcastLeave(); }
                catch (System.Exception ex) { Debug.LogWarning("[OWP] Teardown: BroadcastLeave failed: " + ex.Message); }

                foreach (GameObject obj in openWorldServerObjects)
                {
                    if (obj != null) Destroy(obj);
                }
                openWorldServerObjects.Clear();
                _openWorldSpawnedServer = false;
                OpenWorldNetworkSync.ServerOpenWorldActive = false;
            }

            // Host case: ShouldRenderVisuals is true and we already cleaned up
            // server colliders above.  Pure clients: this branch runs alone.
            // Pure dedicated servers: ShouldRenderVisuals is false so this is
            // skipped (nothing visual to destroy).
            if (NetworkRoles.ShouldRenderVisuals)
            {
                ApplyReturnClientSide();
            }

            // Per-player practice props live on top of the platforms — drop them
            // too so we don't leave orphaned colliders around.
            ClearObjects();
        }

        /// <summary>
        /// Client-side handler for an explicit CMM "Leave" message.  Also
        /// invoked from <see cref="TeardownOpenWorldInstance"/> on mod disable.
        /// </summary>
        public void ApplyReturnClientSide()
        {
            if (!_openWorldSpawnedClient) return;

            foreach (GameObject obj in openWorldClientObjects)
            {
                if (obj != null)
                    Destroy(obj);
            }
            openWorldClientObjects.Clear();

            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
            }

            AudioEnvironmentTweaks.Restore();
            NetworkSmoothingTweak.Restore();

            // Local renderers come back so the rink is visible again.  We do
            // not flip the server-side colliders here — that's handled when
            // the scene reloads or the mod is disabled.
            ArenaHider.RestoreAll();

            _openWorldSpawnedClient = false;
            Debug.Log("[OWP] Open world visuals torn down (client side).");
        }

        // ────────────────────────────────────────────────────────────────
        // Coroutines + helpers
        // ────────────────────────────────────────────────────────────────

        void SetupKinematic(GameObject obj)
        {
            if (obj == null) return;

            Rigidbody[] bodies = obj.GetComponentsInChildren<Rigidbody>();

            if (bodies.Length == 0)
            {
                Rigidbody rb = obj.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }
            else
            {
                foreach (var rb in bodies)
                {
                    rb.isKinematic = true;
                    rb.useGravity = false;
                }
            }
        }

        void SpawnSunLight()
        {
            if (sunLightObject != null) return;

            sunLightObject = new GameObject("ModSunLight");
            Light light = sunLightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1f;
            light.shadows = LightShadows.Soft;
            light.shadowStrength = 1f;
            light.shadowBias = 0.05f;
            light.color = new Color(1f, 0.7f, 0.3f);

            // Sun sits above the platform origin (which is now also the
            // character's spawn) — no more 200 m offset.
            Vector3 center = Vector3.zero + Vector3.up * 20f;
            sunLightObject.transform.position = center;
            sunLightObject.transform.rotation = Quaternion.Euler(60f, 0f, 0f);

            Object.DontDestroyOnLoad(sunLightObject);
            light.cullingMask = ~0;

            Debug.Log("Sun light spawned above course");
        }

        void ApplyLighting(GameObject obj)
        {
            Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);
            Shader litShader = Shader.Find("Universal Render Pipeline/Lit");

            foreach (Renderer r in renderers)
            {
                foreach (Material mat in r.materials)
                {
                    if (mat == null) continue;

                    if (litShader != null)
                        mat.shader = litShader;

                    if (mat.HasProperty("_Surface"))
                        mat.SetFloat("_Surface", 0);

                    if (mat.HasProperty("_EmissionColor"))
                        mat.DisableKeyword("_EMISSION");
                }

                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                r.receiveShadows = true;
                r.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
            }
        }

        void SetMinimapEnabled(bool enabled)
        {
            UIMinimap minimap = Object.FindFirstObjectByType<UIMinimap>();
            if (minimap == null)
            {
                Debug.Log("Minimap not found!");
                return;
            }

            if (enabled)
                minimap.Show();
            else
                minimap.Hide();
        }
    }
}
