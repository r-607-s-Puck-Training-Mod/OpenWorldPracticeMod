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
    /// /rinkreturn just teleports the caller back without tearing the world
    /// down, so multiple players can share it concurrently on a dedicated server.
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
            // platformNC = gate tops ("black bits") — intentionally not spawned
            // server-side so they have zero collisions with body / stick / puck.
            // The client still spawns it for visuals.
            GameObject platformsObj  = SpawnServerSideObject(platformsPrefab,  spawnPos, spawnRot);
            GameObject platformTObj  = SpawnServerSideObject(platformTPrefab,  spawnPos, spawnRot);
            // Dartboard minigame — used to live inside the platform prefab so
            // it rode along automatically; now an independent prefab with the
            // artist's authored transform.  Preserve that transform on
            // spawn (don't pass spawnPos/spawnRot — those would land it flat
            // at world origin).  Skip the blanket Ice-layer rewrite so
            // collisions stay on whatever layers the prefab authors set
            // (the sticker wants OnCollisionEnter to fire normally with
            // the puck's default layer matrix, not from an Ice-vs-puck
            // collision that produces a stick-tap sound but no contact).
            GameObject dartBoardObj  = SpawnServerSideObjectPreserveTransform(dartBoardPrefab);
            AttachDartBoardSticker(dartBoardObj);
            // Publish for DartsDuel's accept-teleport target.  Cleared
            // by TeardownOpenWorldInstance when openWorldServerObjects
            // gets swept.
            DartBoardServerObj = dartBoardObj;

            // Time-trial gates — three trigger zones authored in the
            // asset bundle.  Always present once the open world is up;
            // OnTriggerEnter only mutates state while TimeTrial.IsActive.
            // SpawnTimeTrialGate ensures every collider in the prefab
            // hierarchy is isTrigger=true (the artist may have authored
            // them as solid colliders by accident) so OnTriggerEnter
            // fires reliably.
            QueueAreaServerObj  = SpawnTimeTrialGate(queueAreaPrefab,  TimeTrialTrigger.GateType.QueueArea);
            CheckPointServerObj = SpawnTimeTrialGate(checkPointPrefab, TimeTrialTrigger.GateType.CheckPoint);
            FinishLineServerObj = SpawnTimeTrialGate(finishLinePrefab, TimeTrialTrigger.GateType.FinishLine);

            // Diagnostic: server-side anchors vs. player teleport targets.
            // If the prefab transforms don't land near TimeTrialsA/B_Body,
            // players will teleport into empty world and the gates won't be
            // crossable — quick sanity check on each open-world spawn.
            LogTimeTrialAnchorDiag();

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
        /// Server helper: instantiate a prefab at the prefab's authored
        /// transform (no pos/rot override), strip renderers, and keep its
        /// authored colliders + layers intact.  Used for the dartboard
        /// minigame whose collision-layer setup is hand-tuned by the
        /// artist and would be broken by ForceIceLayerOnEverything.
        /// </summary>
        private GameObject SpawnServerSideObjectPreserveTransform(GameObject prefab)
        {
            if (prefab == null) return null;
            GameObject obj = Instantiate(prefab);
            openWorldServerObjects.Add(obj);

            Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer r in renderers)
                if (r != null) r.enabled = false;

            AddMeshCollidersIfMissing(obj);
            return obj;
        }

        /// <summary>
        /// Spawn a time-trial gate prefab (QueueArea / CheckPoint /
        /// FinishLine) server-side: preserve the authored transform,
        /// strip renderers, ensure every collider is isTrigger=true so
        /// OnTriggerEnter fires (the artist may have authored them as
        /// solid colliders), and attach <see cref="TimeTrialTrigger"/>
        /// components routing events to the right state-machine hook.
        /// Returns null if the prefab is null.
        /// </summary>
        private GameObject SpawnTimeTrialGate(GameObject prefab, TimeTrialTrigger.GateType gateType)
        {
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] Time-trial gate '" + gateType + "' has no prefab — skipped.");
                return null;
            }

            // CRITICAL: gates use a dedicated spawn path that does NOT call
            // AddMeshCollidersIfMissing.  That helper wraps every MeshFilter
            // in a new solid MeshCollider and then sets isTrigger=false on
            // every collider in the hierarchy — fine for collidable props
            // (rocks, ramps, targets) but catastrophic for a gate, where we
            // want ONLY the artist's authored trigger volumes and nothing
            // else.  Going through SpawnServerSideObjectPreserveTransform
            // (which calls that helper) is what made the gate block the
            // player even after our trigger flip — the new auto-MeshColliders
            // shipped with isTrigger=false on whatever mesh the gate's
            // visible geometry attached to.
            GameObject obj = Instantiate(prefab);
            openWorldServerObjects.Add(obj);

            // Strip renderers — server doesn't draw.  Visual half is
            // spawned client-side in ApplyOpenWorldClientSide.
            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;

            // Strip every Rigidbody — physics is purely the player rolling
            // through the trigger volume; a kinematic gate rigidbody has
            // no purpose and can interfere with trigger events.
            foreach (var rb in obj.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);

            int convertedToTrigger = 0;
            int triggersAttached   = 0;
            int colliderCount      = 0;
            Bounds? combined = null;
            foreach (var col in obj.GetComponentsInChildren<Collider>(true))
            {
                if (col == null) continue;
                colliderCount++;
                if (!col.isTrigger) { col.isTrigger = true; convertedToTrigger++; }
                col.enabled = true;
                if (col.gameObject.GetComponent<TimeTrialTrigger>() == null)
                {
                    var trig = col.gameObject.AddComponent<TimeTrialTrigger>();
                    trig.gate = gateType;
                    triggersAttached++;
                }
                if (combined == null) combined = col.bounds;
                else { var b = combined.Value; b.Encapsulate(col.bounds); combined = b; }
            }

            // FALLBACK: gate prefab ships without any collider (the artist
            // may have authored only visual meshes).  Compute the AABB from
            // every Renderer / MeshFilter and drop a single BoxCollider
            // trigger covering it.  Without this, OnTriggerEnter never
            // fires and the trial never advances.
            if (colliderCount == 0)
            {
                Bounds? geomBounds = ComputeGeometryBounds(obj);
                if (geomBounds != null)
                {
                    var b = geomBounds.Value;
                    // Slight Y inflation so a skating player whose body
                    // pivot is at ground level still crosses the volume.
                    // The author may have made the gate a flat plane.
                    if (b.size.y < 2f)
                    {
                        b.Expand(new Vector3(0f, 2f, 0f));
                    }

                    // Anchor the box on a fresh child GO so the local
                    // size matches world size (parent transform may have
                    // non-unit scale — applying world size to a scaled
                    // child would over-shrink the trigger).
                    var boxGo = new GameObject("AutoTriggerVolume");
                    // Layer matters for OnTrigger events — Unity's
                    // collision matrix decides whether two colliders
                    // even fire trigger callbacks based on their
                    // layers.  A fresh GameObject defaults to layer 0
                    // (Default), which Puck's matrix might exclude
                    // from the player's layer.  "Ice" is known to
                    // interact with the player (they skate on it), so
                    // putting the trigger there guarantees
                    // OnTriggerEnter/Exit fire.
                    int iceLayer = LayerMask.NameToLayer("Ice");
                    if (iceLayer >= 0) boxGo.layer = iceLayer;
                    boxGo.transform.SetParent(obj.transform, worldPositionStays: true);
                    boxGo.transform.position   = b.center;
                    boxGo.transform.rotation   = Quaternion.identity;
                    boxGo.transform.localScale = Vector3.one;
                    var box = boxGo.AddComponent<BoxCollider>();
                    box.size      = b.size;
                    box.isTrigger = true;
                    box.enabled   = true;

                    var trig = boxGo.AddComponent<TimeTrialTrigger>();
                    trig.gate = gateType;

                    colliderCount      = 1;
                    triggersAttached   = 1;
                    convertedToTrigger = 0;
                    combined = new Bounds(b.center, b.size);

                    Debug.LogWarning("[OWP] Time-trial gate '" + gateType
                                     + "' had no colliders — auto-built BoxCollider trigger "
                                     + "center=" + b.center + " size=" + b.size + ".");
                }
                else
                {
                    Debug.LogError("[OWP] Time-trial gate '" + gateType
                                   + "' has no colliders AND no renderers/meshes — cannot build trigger volume!");
                }
            }

            string boundsStr = combined != null
                ? (" world bounds center=" + combined.Value.center + " size=" + combined.Value.size)
                : " (no colliders in hierarchy — gate cannot fire!)";
            Debug.Log("[OWP] Time-trial gate '" + gateType + "' SERVER spawn at "
                      + obj.transform.position + boundsStr
                      + " — colliders=" + colliderCount
                      + ", triggers=" + triggersAttached
                      + ", flipped=" + convertedToTrigger);
            return obj;
        }

        /// <summary>
        /// Compute the world-space AABB of every Renderer and MeshFilter
        /// under <paramref name="root"/>.  Used by the time-trial gate
        /// fallback when the prefab carries no collider but does carry
        /// visual geometry — gives us a sane trigger volume to build.
        /// Returns null when no geometry exists at all.
        /// </summary>
        private static Bounds? ComputeGeometryBounds(GameObject root)
        {
            if (root == null) return null;
            Bounds? acc = null;

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (acc == null) acc = r.bounds;
                else { var b = acc.Value; b.Encapsulate(r.bounds); acc = b; }
            }
            // Renderers usually carry the bounds we need; fall back to
            // MeshFilter sharedMesh bounds (world-transformed) only if no
            // renderers exist.
            if (acc == null)
            {
                foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    if (mf == null || mf.sharedMesh == null) continue;
                    Bounds local = mf.sharedMesh.bounds;
                    Vector3 worldCenter = mf.transform.TransformPoint(local.center);
                    Vector3 worldSize   = Vector3.Scale(local.size, mf.transform.lossyScale);
                    Bounds w = new Bounds(worldCenter, worldSize);
                    if (acc == null) acc = w;
                    else { var b = acc.Value; b.Encapsulate(w); acc = b; }
                }
            }
            return acc;
        }

        /// <summary>
        /// Client-side time-trial gate spawn: instantiate with the prefab's
        /// authored transform (so it lines up with the server's collider
        /// volumes), strip colliders/rigidbodies (server is authoritative)
        /// and strip every Renderer — the gates are invisible volumes,
        /// the player should never see them.
        /// </summary>
        private GameObject SpawnTimeTrialGateClient(
            GameObject prefab,
            TimeTrialTrigger.GateType gateType)
        {
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] Time-trial gate '" + gateType + "' has no prefab — client visual skipped.");
                return null;
            }

            GameObject obj = Instantiate(prefab);
            openWorldClientObjects.Add(obj);

            // Strip colliders + rigidbodies — server owns physics.
            foreach (var col in obj.GetComponentsInChildren<Collider>(true))
                if (col != null) Destroy(col);
            foreach (var rb in obj.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);

            // Strip renderers — gates are invisible volumes, the authored
            // visual was only kept as a debug aid during course bring-up.
            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;

            Debug.Log("[OWP] Time-trial gate '" + gateType + "' CLIENT volume spawn at "
                      + obj.transform.position);
            return obj;
        }

        /// <summary>
        /// Server-side diagnostic: walk every loaded time-trial gate and
        /// compare its world transform / collider bounds against the
        /// hardcoded TimeTrials A/B body coords players teleport to.  Helps
        /// spot the "gate authored at origin but player lands 120m away"
        /// case without needing to hop in-game and walk the layout.
        /// </summary>
        public static void LogTimeTrialAnchorDiag()
        {
            Vector3 a = ActivityTeleports.TimeTrialsA_Body;
            Vector3 b = ActivityTeleports.TimeTrialsB_Body;
            Debug.Log("[OWP] TimeTrial DIAG — teleport targets: A=" + a + ", B=" + b);

            LogGateAnchor("QueueArea",  QueueAreaServerObj,  a, b);
            LogGateAnchor("CheckPoint", CheckPointServerObj, a, b);
            LogGateAnchor("FinishLine", FinishLineServerObj, a, b);
        }

        private static void LogGateAnchor(string label, GameObject obj, Vector3 a, Vector3 b)
        {
            if (obj == null)
            {
                Debug.LogWarning("[OWP] TimeTrial DIAG — gate '" + label + "' is null (prefab missing or world not spawned).");
                return;
            }
            Bounds? combined = null;
            foreach (var col in obj.GetComponentsInChildren<Collider>(true))
            {
                if (col == null) continue;
                if (combined == null) combined = col.bounds;
                else { var bb = combined.Value; bb.Encapsulate(col.bounds); combined = bb; }
            }
            string bs = combined != null
                ? (" bounds center=" + combined.Value.center + " size=" + combined.Value.size)
                : " (no colliders)";
            Vector3 c = combined?.center ?? obj.transform.position;
            float da = Vector3.Distance(c, a);
            float db = Vector3.Distance(c, b);
            Debug.Log("[OWP] TimeTrial DIAG — '" + label + "' transform=" + obj.transform.position
                      + bs + " distTo_A=" + da.ToString("F2") + "m distTo_B=" + db.ToString("F2") + "m");
        }

        /// <summary>
        /// Walks the dartboard hierarchy and attaches a <see cref="MyPuckMod.DartBoardSticker"/>
        /// to every GameObject carrying a Collider, so a puck contacting any
        /// of the authored sub-meshes (board, frame, segment colliders) gets
        /// caught.  No-op if <paramref name="dartBoardObj"/> is null.
        /// </summary>
        private static void AttachDartBoardSticker(GameObject dartBoardObj)
        {
            if (dartBoardObj == null) return;
            int attached = 0;
            foreach (var col in dartBoardObj.GetComponentsInChildren<Collider>(true))
            {
                if (col == null) continue;
                if (col.gameObject.GetComponent<DartBoardSticker>() != null) continue;
                col.gameObject.AddComponent<DartBoardSticker>();
                attached++;
            }
            Debug.Log("[OWP] DartBoardSticker attached to " + attached + " collider(s).");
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

            // Strip renderers on EVERY peer that runs the server — host
            // included.  On a host, ApplyOpenWorldClientSide spawns dedicated
            // visual-only copies, so the server objects don't need to render
            // anything.  Leaving them on doubled the geometry (and lighting
            // cost) for the host and made /rinkreturn look like it didn't do
            // anything because the server copies stayed rendered after the
            // client-side teardown.
            Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer r in renderers)
            {
                if (r != null) r.enabled = false;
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
            if (lightsObject != null)
            {
                Destroy(lightsObject);
                lightsObject = null;
            }

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null)
            {
                scoreboard.TurnOff();
                Debug.Log("Scoreboard turned off for Open World");
            }

            // Echo / muffled-sound fix from CompetitiveAdjustments.
            AudioEnvironmentTweaks.ExtendForOpenWorld();

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;
            Quaternion spawnRot = Quaternion.identity;

            GameObject platformObj   = SpawnClientSideObject(platformPrefab,   spawnPos, spawnRot);
            GameObject platformNCObj = SpawnClientSideObject(platformNCPrefab, spawnPos, spawnRot);
            GameObject platformsObj  = SpawnClientSideObject(platformsPrefab,  spawnPos, spawnRot);
            GameObject platformTObj  = SpawnClientSideObject(platformTPrefab,  spawnPos, spawnRot);
            // Dartboard visual half — preserve the prefab transform so it
            // appears where the artist placed it, not at world origin.
            SpawnClientSideObjectPreserveTransform(dartBoardPrefab);

            // Time-trial gate visuals.  Only the prefab's authored
            // renderers are spawned client-side — no debug tint box.
            // Gates with no authored renderer are invisible by design.
            SpawnTimeTrialGateClient(queueAreaPrefab,  TimeTrialTrigger.GateType.QueueArea);
            SpawnTimeTrialGateClient(checkPointPrefab, TimeTrialTrigger.GateType.CheckPoint);
            SpawnTimeTrialGateClient(finishLinePrefab, TimeTrialTrigger.GateType.FinishLine);
            // Standalone screen prefab — preserve the prefab's authored
            // transform (the creator positions it inside the theatre area, so
            // overriding pos/rot would land it flat on the ground at spawn).
            GameObject theatreScreenObj = SpawnClientSideObjectPreserveTransform(theatreVideoScreenPrefab);

            // Drive the "TheatreVideoScreen" GameObject (now its own prefab).
            TheatreVideoScreen.TryAttach(theatreScreenObj, platformObj, platformNCObj, platformsObj, platformTObj);

            // Disable existing directional lights so the open-world
            // platform area is lit only by our setup (either the
            // authored Lights.prefab or the hardcoded SpawnSunLight
            // fallback).
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional && l.gameObject != sunLightObject)
                    l.enabled = false;
            }
            // Prefer the authored prefab when present — lets the user
            // iterate on lighting in Unity without code changes.
            if (lightsPrefab != null) SpawnLightsFromPrefab();
            else                       SpawnSunLight();

            // Bump reflection probes + pixel light count for the open world
            // and remember the originals so /rinkreturn can restore them.
            QualitySettingsTweak.EnableForOpenWorld();

            // Hide the base-game arena renderers locally so the platform isn't
            // overlapping ice/boards/hangar/crowd geometry, plus every Goal's
            // renderers + cloth so the nets disappear.  Per-client.
            ArenaHider.HideRenderers();

            _openWorldSpawnedClient = true;
            Debug.Log("[OWP] Open world visuals spawned (client side).");
        }

        /// <summary>
        /// Same as <see cref="SpawnClientSideObject"/> but instantiates the
        /// prefab with no position/rotation override, so the authored
        /// transform on the prefab is preserved.  Used for the standalone
        /// TheatreVideoScreen prefab, which the artist positions in-place
        /// inside the theatre area.
        /// </summary>
        private GameObject SpawnClientSideObjectPreserveTransform(GameObject prefab)
        {
            if (prefab == null) return null;

            GameObject obj = Instantiate(prefab);
            openWorldClientObjects.Add(obj);

            Collider[] cols = obj.GetComponentsInChildren<Collider>(true);
            foreach (Collider c in cols)
                if (c != null) Destroy(c);

            Rigidbody[] rbs = obj.GetComponentsInChildren<Rigidbody>(true);
            foreach (Rigidbody rb in rbs)
                if (rb != null) Destroy(rb);

            // Intentionally skip ApplyLighting / ApplyDistanceCullingLOD /
            // ApplyFrustumCulling: the screen needs its authored material
            // intact (TheatreVideoScreen swaps it to URP/Unlit for video) and
            // must stay visible at any distance.
            return obj;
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
            // LODs are applied ONLY to the trees prefab (platformt) — they're
            // dense visual filler that benefits cleanly from distance culling.
            // The other prefabs deliberately skip LODs:
            //   platform   — walkable collidable geometry (rocks etc.); popping
            //                near the edges of the playable area is too visible.
            //   platforms  — snow (a single huge mesh; culling it doesn't help).
            //   platformnc — non-collision aesthetic dressing; cheap enough to
            //                always render, and popping gate tops looks worse
            //                than the perf they'd save.
            if (prefab == platformTPrefab)
                ApplyDistanceCullingLOD(obj);
            ApplyFrustumCulling(obj);
            return obj;
        }

        /// <summary>
        /// Makes Unity's built-in view-frustum culling do its job on every
        /// renderer in <paramref name="root"/>.  Two fixes:
        ///   1. <see cref="SkinnedMeshRenderer.updateWhenOffscreen"/> defaults
        ///      to <c>true</c> on a lot of authored prefabs, which forces the
        ///      renderer to skip frustum culling and stay "always visible" for
        ///      animation reasons.  We don't animate the platform geometry, so
        ///      flipping it off lets the camera cull these meshes when off-screen.
        ///   2. <see cref="Mesh.RecalculateBounds"/> on each MeshFilter mesh —
        ///      bundled meshes occasionally ship with stale / over-large AABBs
        ///      from the source authoring tool, which makes Unity think they're
        ///      always in view.  Recalculating from vertex positions gives the
        ///      culler a tight AABB to test against.  Idempotent.
        /// Pairs with <see cref="ApplyDistanceCullingLOD"/>: that handles
        /// distance/size culling; this fixes the directional (look-away) case.
        /// </summary>
        private static void ApplyFrustumCulling(GameObject root)
        {
            if (root == null) return;

            int skinnedFixed = 0;
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null) continue;
                if (smr.updateWhenOffscreen)
                {
                    smr.updateWhenOffscreen = false;
                    skinnedFixed++;
                }
            }

            int boundsRecalced = 0;
            foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf == null || mf.sharedMesh == null) continue;
                // Cheap, idempotent — Mesh.RecalculateBounds rewrites the AABB
                // from the vertex buffer.  Safe to call on a bundled mesh; the
                // bundle's mesh is owned by this load, not the prefab asset.
                try { mf.sharedMesh.RecalculateBounds(); boundsRecalced++; }
                catch { }
            }

            if (skinnedFixed > 0 || boundsRecalced > 0)
                Debug.Log("[OWP] FrustumCull: " + skinnedFixed + " skinned renderer(s) opted in, "
                          + boundsRecalced + " mesh AABB(s) refreshed on " + root.name + ".");
        }

        // Cull threshold expressed as a fraction of screen height.  Renderers
        // smaller than this on screen are skipped entirely.  Higher = more
        // aggressive culling (more perf, more visible pops).  Kept very low
        // (1%) so the pop boundary lives far enough out that the player
        // doesn't visibly notice meshes appearing in front of them as they
        // walk around — earlier 0.05 was too aggressive on the smaller
        // upper-floor / tree meshes.
        private const float OPEN_WORLD_LOD_CULL_THRESHOLD = 0.01f;

        // Snow is authored as a single huge mesh, so the default threshold
        // never trips — the mesh's screen footprint is always large.  Bump
        // it so when the player wanders far enough that the snow plane
        // projects small on screen, it culls out.
        private const float OPEN_WORLD_LOD_SNOW_THRESHOLD = 0.30f;

        /// <summary>
        /// Adds a per-renderer LODGroup with one LOD entry and a cull
        /// threshold so distant chunks of the open-world platform stop
        /// rendering.  Skips the whole prefab if it already carries authored
        /// LODGroups (don't fight what the artist set up).  Per-renderer is
        /// chosen over a single root LODGroup so far-side meshes can cull
        /// independently while the player stands on the near side.
        /// </summary>
        private static void ApplyDistanceCullingLOD(GameObject root)
        {
            if (root == null) return;

            // Honor authored LOD if present anywhere in the hierarchy.
            if (root.GetComponentInChildren<LODGroup>(true) != null)
                return;

            int added = 0;
            int snowAdded = 0;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                // Cloth / skinned / particle renderers can interact badly
                // with LODGroup's bounds calc — keep it strictly to the
                // mesh-driven kinds the platform actually uses.
                if (!(r is MeshRenderer)) continue;

                var go = r.gameObject;
                if (go.GetComponent<LODGroup>() != null) continue;

                bool isSnow = IsSnowRenderer(r);
                float threshold = isSnow ? OPEN_WORLD_LOD_SNOW_THRESHOLD : OPEN_WORLD_LOD_CULL_THRESHOLD;

                var lodGroup = go.AddComponent<LODGroup>();
                var lod = new LOD(threshold, new Renderer[] { r });
                lodGroup.SetLODs(new[] { lod });
                lodGroup.RecalculateBounds();
                // Cross-fade looks fine and avoids a hard pop at the cull
                // boundary; the slight extra overdraw is cheaper than the
                // pop being visible.
                lodGroup.fadeMode = LODFadeMode.CrossFade;
                added++;
                if (isSnow) snowAdded++;
            }

            if (added > 0)
                Debug.Log("[OWP] LOD: added " + added + " distance-cull LODGroup(s) on " + root.name
                          + " (default=" + OPEN_WORLD_LOD_CULL_THRESHOLD
                          + ", snow=" + OPEN_WORLD_LOD_SNOW_THRESHOLD
                          + " on " + snowAdded + ").");
        }

        // Match "snow" anywhere up the transform chain so the snow mesh
        // catches whether it's named on the renderer itself or on a parent.
        private static bool IsSnowRenderer(Renderer r)
        {
            for (Transform t = r.transform; t != null; t = t.parent)
            {
                string n = t.name;
                if (string.IsNullOrEmpty(n)) continue;
                if (n.IndexOf("snow", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        // ────────────────────────────────────────────────────────────────
        // /rinkreturn — teleport the caller back to the rink and tear
        // down the open-world view (sun, lights, scoreboard) without
        // disturbing other players who may still be in the open world.
        //
        // /spawnpoint — teleport-only path that keeps sun + lights intact
        // so the caller stays "in" the open world view.
        // ────────────────────────────────────────────────────────────────

        bool TryTeleportToOriginalSpawn()
        {
            InitializeIfNeeded();
            if (!initialized) return false;

            if (!hasCapturedOriginalSpawn)
            {
                Debug.Log("Original spawn not captured yet!");
                return false;
            }

            playerBody.position = originalSpawnPosition;
            playerBody.rotation = originalSpawnRotation;
            playerBody.linearVelocity = Vector3.zero;
            playerBody.angularVelocity = Vector3.zero;
            return true;
        }

        /// <summary>
        /// Tears down the open world (server colliders + Leave broadcast +
        /// local visuals).  The directional-light + scoreboard restore lives
        /// inside <see cref="ApplyReturnClientSide"/> so dedicated-server
        /// clients (who never run this method — they react to CMM Leave) get
        /// the same toggle locally.
        /// </summary>
        public void TeardownAndRestoreRink()
        {
            TeardownOpenWorldInstance();
            Debug.Log("Returned to rink (open world torn down).");
        }

        /// <summary>
        /// Local-cleanup variant used on quit / scene unload.  Teleports the
        /// host's local player back to the captured original spawn (direct
        /// rigidbody write — works even after the network is torn down) and
        /// then runs the full teardown.  /rinkreturn does NOT call this —
        /// it does a per-player PlayerPosition teleport instead.
        /// </summary>
        void ReturnToSpawn()
        {
            if (!TryTeleportToOriginalSpawn()) return;
            TeardownAndRestoreRink();
        }

        /// <summary>
        /// /worldreturn — re-spawn the open world from scratch after a
        /// previous /rinkreturn.  Server side respawns the platform colliders
        /// and re-broadcasts CMM Enter so remote clients respawn their
        /// visuals; host runs ApplyOpenWorldClientSide locally too.
        /// </summary>
        public void ReturnToOpenWorld()
        {
            // SpawnOpenWorld is idempotent: server side short-circuits and
            // re-broadcasts Enter if the world is already up; client side
            // short-circuits via _openWorldSpawnedClient.
            SpawnOpenWorld();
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
                // Drop the dartboard reference too — its GameObject was
                // in openWorldServerObjects and just got destroyed.
                DartBoardServerObj = null;
                // Same deal for the time-trial gate refs.
                QueueAreaServerObj = null;
                CheckPointServerObj = null;
                FinishLineServerObj = null;
                // Auto-cancel any in-flight time trial so it doesn't
                // dangle with destroyed gates / disconnected runners.
                try { TimeTrial.ForceCancel(); } catch { }

                // Re-enable the rink colliders we disabled in
                // SpawnOpenWorldServerSide (Boards/Ice/Goal layers via
                // ArenaHider.DisableColliders).  Without this, on a pure
                // dedicated server the rink stays collisionless after a
                // /rinkreturn — players returning fall through the ice.
                // ArenaHider tracks renderers + colliders separately and
                // RestoreAll is safe to call when no renderers were hidden
                // (server didn't run HideRenderers).
                ArenaHider.RestoreAll();

                // Tracked-restore can no-op when a scene transition between
                // DisableColliders and now cleared the tracking list (the
                // dedicated-server "player falls through the ice" bug).
                // Sweep the current scene directly as a safety net — finds
                // any Boards/Ice/Goal collider still disabled and re-enables
                // it.  No-op when tracking is intact.
                ArenaHider.ForceRestoreRinkColliders();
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

            // Tear down the video screen BEFORE destroying the platform GO it
            // lives under — otherwise the VideoPlayer / RenderTexture leak
            // their native resources.
            TheatreVideoScreen.Detach();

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
            if (lightsObject != null)
            {
                Destroy(lightsObject);
                lightsObject = null;
            }

            // Re-enable the base-game directional lights + scoreboard that
            // ApplyOpenWorldClientSide turned off on entry.  This lives here
            // (not in TeardownAndRestoreRink) so dedicated-server clients —
            // who only run ApplyReturnClientSide via the CMM Leave handler —
            // get the toggle too.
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

            AudioEnvironmentTweaks.Restore();
            QualitySettingsTweak.Restore();

            // Local renderers come back so the rink is visible again.  We do
            // not flip the server-side colliders here — that's handled when
            // the scene reloads or the mod is disabled.
            ArenaHider.RestoreAll();

            _openWorldSpawnedClient = false;

            // Destroy(obj) doesn't unload the cloned materials / textures /
            // meshes those renderers referenced — they linger in the asset
            // graph (and VRAM, including the normal maps) until something
            // forces a sweep.  UnloadUnusedAssets is async; we don't need to
            // wait for it.  Without this, /worldreturn → /rinkreturn cycles
            // accumulate texture memory.
            try { Resources.UnloadUnusedAssets(); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] Resources.UnloadUnusedAssets failed: " + ex.Message);
            }

            Debug.Log("[OWP] Open world visuals torn down (client side).");
        }

        /// <summary>
        /// Unconditional client-side visual cleanup.  Unlike
        /// <see cref="ApplyReturnClientSide"/>, this runs regardless of the
        /// <c>_openWorldSpawnedClient</c> flag — necessary because a scene
        /// transition resets that flag before this can fire (e.g. on
        /// disconnect from a modded server).  Idempotent: each step no-ops
        /// when its target is already gone.
        /// </summary>
        public void CleanupLocalOpenWorldVisuals()
        {
            if (sunLightObject != null)
            {
                Destroy(sunLightObject);
                sunLightObject = null;
            }
            if (lightsObject != null)
            {
                Destroy(lightsObject);
                lightsObject = null;
            }

            // Same reason as in ApplyReturnClientSide: detach the video
            // screen before the platform GOs go away.
            TheatreVideoScreen.Detach();

            foreach (GameObject obj in openWorldClientObjects)
            {
                if (obj != null) Destroy(obj);
            }
            openWorldClientObjects.Clear();

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null) scoreboard.TurnOn();

            AudioEnvironmentTweaks.Restore();
            QualitySettingsTweak.Restore();
            ArenaHider.RestoreAll();

            _openWorldSpawnedClient = false;
            clampEnabled = true;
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

        /// <summary>
        /// Instantiate the authored Lights.prefab from the bundle.  The
        /// prefab is dropped at the world origin with its authored
        /// rotation — the user positions any Directional / Point / Spot
        /// lights, light probes, etc. inside the prefab in Unity.  No
        /// renderer-stripping or layer rewriting: lights have no visible
        /// geometry of their own.  Tracked in <c>lightsObject</c> so
        /// ApplyReturnClientSide / CleanupLocalOpenWorldVisuals destroy
        /// it on /rinkreturn / disconnect just like sunLightObject.
        /// </summary>
        void SpawnLightsFromPrefab()
        {
            if (lightsObject != null) return;
            if (lightsPrefab == null) return;
            lightsObject = Instantiate(lightsPrefab, Vector3.zero, Quaternion.identity);
            lightsObject.name = "ModLights";
            Debug.Log("[OWP] Lights prefab spawned at world origin.");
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

            // Scene-scoped on purpose: previously DontDestroyOnLoad, which
            // caused the sun to survive disconnecting from an OWP server and
            // keep casting shadows on the next (vanilla) server's scene.
            // ApplyOpenWorldClientSide respawns it whenever the open world
            // is re-entered, so persistence buys nothing.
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
