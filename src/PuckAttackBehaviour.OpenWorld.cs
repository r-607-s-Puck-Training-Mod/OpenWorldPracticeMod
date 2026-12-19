using System.Collections;
using System.Collections.Generic;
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
            // platformnc is OPTIONAL (non-collision gate-top dressing, client
            // only) — deliberately left out of this wait so a bundle that
            // ships without it doesn't stall the spawn for the full 30 s.
            float deadline = Time.unscaledTime + 30f;
            while (Time.unscaledTime < deadline
                   && (platformPrefab == null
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
            // Only the three load-bearing prefabs are required (platform =
            // playable geometry + colliders, platforms = snow, platformt =
            // trees).  platformnc is non-collision dressing — if a bundle
            // ships without it the world still spawns, just minus the gate
            // tops, instead of dumping everyone back in the vanilla rink.
            if (platformPrefab == null || platformsPrefab == null || platformTPrefab == null)
            {
                Debug.LogError("One or more REQUIRED platform prefabs are null "
                               + "(platform / platforms / platformt)!");
                return;
            }
            if (platformNCPrefab == null)
                Debug.LogWarning("[OWP] platformnc absent from bundle — spawning open world "
                                 + "without it.  Gate-top dressing will be missing AND skeeball "
                                 + "scoring zones won't spawn (skeeball can't score). Re-export "
                                 + "the bundle WITH platformnc to restore them.");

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
                OpenWorldNetworkSync.BroadcastTheatreSync();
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
            // League Race routes: hidden server copies whose gate bounds
            // drive the overhead-gate polling in TimeTrial.
            SpawnLeagueRaceServerPrefab(leagueRace2Prefab, "Race2Prefab");
            SpawnLeagueRaceServerPrefab(leagueRace3Prefab, "Race3Prefab");
            SpawnLeagueRaceServerPrefab(leagueRace4Prefab, "Race4Prefab");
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

            // Skeeball scoring zones live inside platformnc (the
            // non-collision dressing prefab — see SpawnSkeeballZonesServer
            // for why we need a server-side hidden copy of it).
            SpawnSkeeballZonesServer();
            LeagueRaceTracks.ConfigureServerWorld(openWorldServerObjects);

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

            // Server-side queue area registration — the client-side
            // SpawnQueueAreaClient path doesn't run on a dedicated
            // server, so without this the cross-cutting "last-touch in
            // queue" gate would always see "no queue" and silently
            // void every scoring shot.  On a host this gets overwritten
            // by the client-side Clear + Register pass with GameObject-
            // backed entries; same fallback centres either way.
            QueueAreaRegistry.RegisterServerDefaults();

            _openWorldSpawnedServer = true;
            OpenWorldNetworkSync.ServerOpenWorldActive = true;
            // First activation this process — start the showcase video
            // timeline.  StartShowcaseEpochIfNeeded is idempotent so a
            // re-broadcast path doesn't reset the epoch.
            OpenWorldNetworkSync.StartShowcaseEpochIfNeeded();

            OpenWorldNetworkSync.BroadcastEnter();
            OpenWorldNetworkSync.BroadcastTheatreSync();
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
        /// Skeeball scoring zones live inside the platformnc prefab
        /// (the "non-collision dressing" asset) — three meshes whose
        /// authored material name encodes the point value
        /// (pink = 1000, blue = 5000, green = 10000; also accepts the
        /// raw point-named materials "1000" / "5000" / "10000").  Since
        /// platformnc is intentionally NOT spawned server-side (so it
        /// doesn't interfere with body / stick / puck physics), the
        /// zones don't exist on the server by default — there'd be no
        /// trigger callbacks to score against.
        ///
        /// Fix: instantiate a hidden server-side copy of platformnc,
        /// keep it inert (renderers disabled, rigidbodies stripped),
        /// and add a convex trigger MeshCollider + SkeeballZone
        /// component to any GameObject whose NAME maps to a point
        /// value (pink / blue / green or 1000 / 5000 / 10000).  Every
        /// non-zone GameObject stays untouched — platformnc has no
        /// colliders by design, so it adds no physics noise.
        /// </summary>
        private void SpawnSkeeballZonesServer()
        {
            if (platformNCPrefab == null)
            {
                Debug.LogWarning("[OWP] Skeeball: platformnc prefab missing — no scoring zones spawned.");
                return;
            }

            GameObject obj = Instantiate(platformNCPrefab, Vector3.zero, Quaternion.identity);
            obj.name = "SkeeballZonesServer";
            openWorldServerObjects.Add(obj);

            // Strip every Renderer — server doesn't draw.  Strip every
            // Rigidbody so neighbours can't become physics actors
            // (zones are pure triggers).  Strip every PRE-EXISTING
            // Collider too — platformnc is the "non-collision dressing"
            // prefab so it shouldn't have any, but if one was authored
            // by accident we don't want a solid wall intercepting puck
            // throws on the otherwise-invisible server copy.  Our own
            // scoring triggers get added AFTER this strip so they
            // survive.
            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;
            foreach (var rb in obj.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);
            int strippedColliders = 0;
            foreach (var col in obj.GetComponentsInChildren<Collider>(true))
            {
                if (col == null) continue;
                // League Race gates also live in platformnc; their bounds are
                // what the race polling measures, so keep them.
                if (LeagueRaceTracks.IsLeagueRaceGateObject(col.transform)) continue;
                Destroy(col);
                strippedColliders++;
            }
            if (strippedColliders > 0)
                Debug.Log("[OWP] Skeeball: stripped " + strippedColliders
                          + " pre-existing collider(s) from server-side platformnc copy.");

            // Matching policy: GameObject name only.  Each scoring
            // disc is its own GameObject (e.g. "Pink", "Blue", "Green"
            // or "1000" / "5000" / "10000") with its own MeshFilter /
            // Renderer.  A board parent called "ScoringBoard" with
            // properly-named children Just Works.  Material-name
            // fallback and multi-material submesh extraction were
            // removed once the bundle shipped with separated discs —
            // a Renderer whose GameObject name doesn't match a
            // scoring keyword is silently ignored.
            int zonesWired = 0;
            int candidates = 0;
            int iceLayer = LayerMask.NameToLayer("Ice");
            // Detection: GameObject name first, then single-scoring-
            // material on the renderer.  Multi-scoring-material
            // renderers are SKIPPED (whichever material won would
            // wire the wrong bounds).
            //
            // Per-disc geometry: the asset ships with multiple
            // disconnected discs welded into a single mesh per
            // material (so e.g. the 10000 mesh holds BOTH green
            // discs).  ExtractDiscComponentsAndWire splits that mesh
            // into one convex trigger per disc by running union-find
            // on shared vertex indices — works ONLY if the mesh is
            // Read/Write enabled in import settings.  When it isn't,
            // we fall back to wiring the whole mesh as one trigger
            // (the merged-bounds problem) with a loud warning so the
            // import flag can be flipped.
            foreach (var rend in obj.GetComponentsInChildren<Renderer>(true))
            {
                if (rend == null) continue;
                int points = SkeeballZone.PointsForName(rend.gameObject.name);
                if (points == 0)
                {
                    var mats = rend.sharedMaterials;
                    if (mats == null) continue;
                    int hits = 0;
                    int onlyPts = 0;
                    for (int i = 0; i < mats.Length; i++)
                    {
                        if (mats[i] == null) continue;
                        int p = SkeeballZone.PointsForName(mats[i].name);
                        if (p == 0) continue;
                        onlyPts = p;
                        hits++;
                    }
                    if (hits > 1)
                    {
                        Debug.LogWarning("[OWP] Skeeball: renderer '" + rend.name
                                         + "' has " + hits + " scoring materials — "
                                         + "SKIPPED.  Authored materials must be one per "
                                         + "renderer (split discs by material into separate "
                                         + "renderers).");
                        continue;
                    }
                    if (hits == 1) points = onlyPts;
                }
                if (points == 0) continue;
                candidates++;

                int wiredFromThisRend = ExtractDiscComponentsAndWire(rend, points, iceLayer);
                zonesWired += wiredFromThisRend;
            }

            if (candidates == 0)
            {
                Debug.LogWarning("[OWP] Skeeball: no Renderer in platformnc matched a scoring "
                                 + "GameObject name (pink / blue / green / 1000 / 5000 / 10000) "
                                 + "— no zones wired.  Deep hierarchy dump follows so the "
                                 + "asset state can be inspected:");
                DumpPlatformncHierarchy(obj);
            }
            else
            {
                Debug.Log("[OWP] Skeeball server: " + zonesWired + "/" + candidates
                          + " scoring zone(s) wired in platformnc.");
            }
        }

        /// <summary>
        /// Split <paramref name="rend"/>'s mesh into per-disc convex
        /// triggers — each disconnected mesh island gets its own
        /// MeshCollider + SkeeballZone(points).  Requires the mesh to
        /// be Read/Write enabled in import settings; when it isn't,
        /// the renderer is SKIPPED outright (no whole-mesh fallback)
        /// so a merged-disc mesh can't wire false-bounds scoring.
        /// Returns the number of triggers wired.
        /// </summary>
        private static int ExtractDiscComponentsAndWire(Renderer rend, int points, int iceLayer)
        {
            var mf = rend.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null)
            {
                Debug.LogWarning("[OWP] Skeeball zone '" + rend.name
                                 + "' (" + points + " pts) has no MeshFilter / mesh — skipped.");
                return 0;
            }
            Mesh source = mf.sharedMesh;

            // Strip any pre-existing colliders on the renderer's GO
            // so we can spawn fresh trigger MeshColliders cleanly.
            foreach (var existing in rend.GetComponents<Collider>())
                if (existing != null) Destroy(existing);

            if (!source.isReadable)
            {
                // No triangle access → can't split.  Use the
                // renderer's pre-computed bounds as a disc-size
                // sanity check: if both horizontal axes are within
                // DiscMaxAxis, the mesh is already per-disc (the
                // asset author split each disc into its own
                // GameObject), so wiring the whole mesh as a single
                // trigger gives correct disc-sized bounds.  If the
                // bounds are bigger than that, multiple discs are
                // still welded into one mesh and we'd produce the
                // false-bounds scoring we want to avoid — skip with
                // a loud warning instead.
                //
                // Threshold = 4m so the 1000-point base disc (3.07m
                // wide on the live asset) still wires.  Catches the
                // pre-split merged-mesh case (10000 was 4.1m across
                // two welded discs); the legit per-disc sizes top
                // out around 3m for the big base, 1m for the small
                // upper discs, both well under the cap.
                const float DiscMaxAxis = 4f;
                Vector3 b = rend.bounds.size;
                if (b.x > DiscMaxAxis || b.z > DiscMaxAxis)
                {
                    Debug.LogWarning("[OWP] Skeeball zone '" + rend.name
                                     + "' (" + points + " pts) SKIPPED — mesh '" + source.name
                                     + "' is NOT Read/Write enabled AND its bounds " + b
                                     + " are too large for a single disc (probably multiple "
                                     + "discs merged into one mesh).  Either split each disc "
                                     + "into its own GameObject OR enable Read/Write on the "
                                     + "mesh so the splitter can isolate each disc.");
                    return 0;
                }

                // Per-disc asset, no Read/Write — wire the whole mesh.
                var mcWhole = rend.gameObject.AddComponent<MeshCollider>();
                try
                {
                    mcWhole.convex     = true;
                    mcWhole.sharedMesh = source;
                    mcWhole.isTrigger  = true;
                }
                catch (System.Exception ex)
                {
                    Debug.LogWarning("[OWP] Skeeball zone '" + rend.name
                                     + "' whole-mesh MeshCollider failed: " + ex.Message);
                    if (mcWhole != null) Destroy(mcWhole);
                    return 0;
                }
                if (iceLayer >= 0) rend.gameObject.layer = iceLayer;
                var zoneWhole = rend.gameObject.AddComponent<SkeeballZone>();
                zoneWhole.Points = points;
                Debug.Log("[OWP] Skeeball zone wired — points=" + points
                          + " go='" + rend.name + "' kind=whole-mesh"
                          + " bounds=" + b
                          + " layer=" + LayerMask.LayerToName(rend.gameObject.layer));
                return 1;
            }

            // Read/Write IS enabled — split into connected components.
            int[] tris      = source.triangles;
            Vector3[] verts = source.vertices;
            if (tris == null || tris.Length < 3 || verts == null || verts.Length == 0)
            {
                Debug.LogWarning("[OWP] Skeeball zone '" + rend.name
                                 + "' mesh '" + source.name + "' has no triangles — skipped.");
                return 0;
            }
            var components = SplitTrianglesIntoComponents(tris);
            if (components.Count == 0) return 0;

            int wired = 0;
            int compIdx = 0;
            foreach (int[] compTris in components)
            {
                if (WireConvexDiscComponent(rend, source.name, verts, compTris,
                                            points, compIdx, iceLayer))
                    wired++;
                compIdx++;
            }
            if (components.Count > 1)
            {
                Debug.Log("[OWP] Skeeball: renderer '" + rend.name
                          + "' (" + points + " pts) split into " + components.Count
                          + " disc(s).");
            }
            return wired;
        }

        /// <summary>
        /// Build a convex MeshCollider trigger from one disconnected
        /// component's triangles, parented to <paramref name="rend"/>
        /// so it inherits the world transform.  Returns true on success.
        /// </summary>
        private static bool WireConvexDiscComponent(Renderer rend, string sourceMeshName,
                                                    Vector3[] srcVerts, int[] compTris,
                                                    int points, int compIdx, int iceLayer)
        {
            if (compTris == null || compTris.Length < 3) return false;

            // Re-pack: build a fresh vertex list containing only the
            // verts this component actually references, with new
            // index mappings.
            var remap = new Dictionary<int, int>();
            var newVerts = new List<Vector3>();
            int[] newTris = new int[compTris.Length];
            for (int t = 0; t < compTris.Length; t++)
            {
                int oldIdx = compTris[t];
                if (!remap.TryGetValue(oldIdx, out int newIdx))
                {
                    newIdx = newVerts.Count;
                    remap[oldIdx] = newIdx;
                    newVerts.Add(srcVerts[oldIdx]);
                }
                newTris[t] = newIdx;
            }
            if (newVerts.Count < 3) return false;

            var zoneGo = new GameObject(rend.name + "_disc" + compIdx + "_" + points);
            zoneGo.transform.SetParent(rend.transform, worldPositionStays: false);
            zoneGo.transform.localPosition = Vector3.zero;
            zoneGo.transform.localRotation = Quaternion.identity;
            zoneGo.transform.localScale    = Vector3.one;
            if (iceLayer >= 0) zoneGo.layer = iceLayer;

            var compMesh = new Mesh { name = sourceMeshName + "_disc" + compIdx };
            compMesh.vertices  = newVerts.ToArray();
            compMesh.triangles = newTris;
            compMesh.RecalculateBounds();

            var mc = zoneGo.AddComponent<MeshCollider>();
            Vector3 colliderSize;
            try
            {
                mc.convex     = true;
                mc.sharedMesh = compMesh;
                mc.isTrigger  = true;
                colliderSize  = mc.bounds.size;
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] Skeeball disc collider for points=" + points
                                 + " disc=" + compIdx + " failed: " + ex.Message);
                Destroy(zoneGo);
                return false;
            }

            // Disc-size sanity check.  A real disc is ~0.3–2 m across;
            // anything bigger means the union-find lumped multiple
            // visually-separate discs together (probably because the
            // author welded their vertices at the boundary).
            const float DiscMaxAxis = 3f;
            if (colliderSize.x > DiscMaxAxis || colliderSize.z > DiscMaxAxis)
            {
                Debug.LogWarning("[OWP] Skeeball: disc " + compIdx + " of '" + rend.name
                                 + "' (" + points + " pts) bounds " + colliderSize
                                 + " — larger than expected for one disc.  Discs of this colour "
                                 + "may share verts in the source mesh; ensure each disc is a "
                                 + "separate island (no welded boundary vertices).");
            }

            var zone = zoneGo.AddComponent<SkeeballZone>();
            zone.Points = points;

            Debug.Log("[OWP] Skeeball disc wired — points=" + points
                      + " parent='" + rend.name + "'"
                      + " disc=" + compIdx
                      + " bounds=" + colliderSize
                      + " worldCenter=" + mc.bounds.center
                      + " layer=" + LayerMask.LayerToName(zoneGo.layer));
            return true;
        }

        /// <summary>
        /// Union-find on shared vertex indices: triangles end up in
        /// the same component when they share at least one vertex
        /// index (welded boundary).  Geometrically separate discs
        /// that don't share verts come out as separate components.
        /// Returns one int[] of triangle indices per component (length
        /// always a multiple of 3).
        /// </summary>
        private static List<int[]> SplitTrianglesIntoComponents(int[] tris)
        {
            var result = new List<int[]>();
            if (tris == null || tris.Length < 3) return result;
            int triCount = tris.Length / 3;

            int maxIdx = 0;
            for (int t = 0; t < tris.Length; t++)
                if (tris[t] > maxIdx) maxIdx = tris[t];

            int[] parent = new int[maxIdx + 1];
            for (int p = 0; p <= maxIdx; p++) parent[p] = p;

            for (int t = 0; t < triCount; t++)
            {
                int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                UfUnion(parent, a, b);
                UfUnion(parent, b, c);
            }

            var groups = new Dictionary<int, List<int>>();
            for (int t = 0; t < triCount; t++)
            {
                int root = UfFind(parent, tris[t * 3]);
                if (!groups.TryGetValue(root, out var list))
                {
                    list = new List<int>();
                    groups[root] = list;
                }
                list.Add(tris[t * 3]);
                list.Add(tris[t * 3 + 1]);
                list.Add(tris[t * 3 + 2]);
            }
            foreach (var list in groups.Values) result.Add(list.ToArray());
            return result;
        }

        private static int UfFind(int[] parent, int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }

        private static void UfUnion(int[] parent, int a, int b)
        {
            int ra = UfFind(parent, a), rb = UfFind(parent, b);
            if (ra != rb) parent[ra] = rb;
        }

        /// <summary>
        /// Walk every GameObject under <paramref name="root"/> and log
        /// its path, components (MeshFilter / Renderer / Collider),
        /// and ALL sharedMaterial names.  Used to diagnose
        /// "no scoring zones wired" by showing whether the discs are
        /// REALLY split into per-disc GameObjects vs merged into
        /// per-material renderers.  Capped at 64 GameObjects so a
        /// gigantic prefab doesn't flood the log.
        /// </summary>
        private static void DumpPlatformncHierarchy(GameObject root)
        {
            if (root == null) return;
            var transforms = root.GetComponentsInChildren<Transform>(true);
            int cap = Mathf.Min(transforms.Length, 64);
            Debug.LogWarning("[OWP] Skeeball dump — " + transforms.Length
                             + " GameObject(s) under platformnc (showing first "
                             + cap + "):");
            for (int i = 0; i < cap; i++)
            {
                var t = transforms[i];
                if (t == null) continue;

                // Build a / b / c path relative to root for readability.
                string path = t.name;
                for (var p = t.parent; p != null && p != root.transform; p = p.parent)
                    path = p.name + "/" + path;

                var mf = t.GetComponent<MeshFilter>();
                var rd = t.GetComponent<Renderer>();
                var co = t.GetComponent<Collider>();

                string meshName = mf != null && mf.sharedMesh != null
                    ? mf.sharedMesh.name : "(none)";
                string rdSummary = "(none)";
                if (rd != null)
                {
                    var mats = rd.sharedMaterials;
                    int matCount = mats != null ? mats.Length : 0;
                    var matBuf = new System.Text.StringBuilder();
                    if (mats != null)
                    {
                        for (int m = 0; m < mats.Length; m++)
                        {
                            if (m > 0) matBuf.Append(", ");
                            matBuf.Append(mats[m] != null ? mats[m].name : "(null)");
                        }
                    }
                    rdSummary = rd.GetType().Name + " mats=[" + matBuf + "] "
                              + "boundsXZ=(" + rd.bounds.size.x.ToString("0.0")
                              + "," + rd.bounds.size.z.ToString("0.0") + ")";
                }
                string coSummary = co != null
                    ? (co.GetType().Name + " trigger=" + co.isTrigger)
                    : "(none)";

                Debug.LogWarning("[OWP] Skeeball dump: '" + path
                                 + "' mesh=" + meshName
                                 + " rend=" + rdSummary
                                 + " col=" + coSummary);
            }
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
        /// Spawn an activity's queue-area prefab on the client at its
        /// authored transform (visual only — renderers stripped) and
        /// register with the <see cref="QueueAreaRegistry"/> using the
        /// activity's slot centroid + radius from
        /// <see cref="ResolveSlotFallback"/>.  The prefab carries no
        /// colliders; the slot-centroid distance check is what fires
        /// the UI prompt.  Returns null if the prefab is missing.
        /// </summary>
        private GameObject SpawnQueueAreaClient(GameObject prefab, MyPuckMod.Lobby.LobbyKind kind)
        {
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] Queue area for '" + kind + "' has no prefab — UI prompt will never fire here.");
                return null;
            }
            GameObject obj = Instantiate(prefab);
            openWorldClientObjects.Add(obj);

            foreach (var rb in obj.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);
            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;

            Vector3 center; float radius;
            ResolveSlotFallback(kind, out center, out radius);
            QueueAreaRegistry.Register(kind, obj, fallbackCenter: center, fallbackRadius: radius);
            return obj;
        }

        // Activity → (centroid, radius) used as the queue-area detection
        // volume.  Hardcoded from the activity's authored slot positions
        // so detection is independent of whatever AABB the visual prefab
        // happens to span.  Radius is the spread of the slots themselves
        // plus a small buffer, picked once per activity:
        //   * Single-spot activities (Skeeball) and 2-spot duels
        //     (Darts, Curling) — 6 m is enough to cover the throw zone.
        //   * TimeTrial has 4 slots strung along a start line — radius
        //     scales with the spread.
        private static void ResolveSlotFallback(MyPuckMod.Lobby.LobbyKind kind,
                                                 out Vector3 center, out float radius)
        {
            switch (kind)
            {
                case MyPuckMod.Lobby.LobbyKind.DartsDuel:
                    center = (DartsDuel.ThrowSpotA + DartsDuel.ThrowSpotB) * 0.5f;
                    radius = 6f;
                    return;
                case MyPuckMod.Lobby.LobbyKind.SkeeballDuel:
                    center = ActivityTeleports.Skeeball_Body;
                    radius = 6f;
                    return;
                case MyPuckMod.Lobby.LobbyKind.CurlingDuel:
                    center = CurlingDuel.StandCentroid;
                    radius = 6f;
                    return;
                case MyPuckMod.Lobby.LobbyKind.TimeTrial:
                {
                    Vector3 a = ActivityTeleports.TimeTrialsA_Body;
                    Vector3 b = ActivityTeleports.TimeTrialsB_Body;
                    Vector3 c = ActivityTeleports.TimeTrialsC_Body;
                    Vector3 d = ActivityTeleports.TimeTrialsD_Body;
                    Vector3 centroid = (a + b + c + d) * 0.25f;
                    float maxR2 = 0f;
                    foreach (var v in new[] { a, b, c, d })
                    {
                        Vector3 dv = v - centroid;
                        dv.y = 0f;
                        if (dv.sqrMagnitude > maxR2) maxR2 = dv.sqrMagnitude;
                    }
                    center = centroid;
                    radius = Mathf.Sqrt(maxR2) + 4f;
                    return;
                }
                case MyPuckMod.Lobby.LobbyKind.Parkour:
                    center = ParkourMinigame.SpawnPosition;
                    radius = 5f;
                    return;
                case MyPuckMod.Lobby.LobbyKind.PuckOff:
                    center = PuckOff.QueueCenter;
                    radius = 10f;
                    return;
                default:
                    center = Vector3.zero;
                    radius = 0f;
                    return;
            }
        }

        /// <summary>
        /// Spawn the AreaIndicators prefab and register each direct
        /// child as a named area marker with <see cref="AreaRegistry"/>.
        /// Child names are formatted via <see cref="AreaRegistry.FormatAreaName"/>
        /// — e.g. "TimeTrialAI" → "TIME TRIAL".
        ///
        /// Each child contributes ONE representative XZ point — the
        /// renderer-bounds centre (or <see cref="Transform.position"/>
        /// when the child has no renderers).  Detection is closest-centre
        /// lookup; see the doc-comment on <see cref="AreaRegistry"/> for
        /// why bounds-contains failed.  Colliders are stripped (unused)
        /// and renderers disabled (markers are invisible at runtime).
        /// </summary>
        private void SpawnAreaIndicatorsClient()
        {
            if (areaIndicatorsPrefab == null)
            {
                Debug.LogWarning("[OWP] AreaIndicators prefab not loaded — location HUD will stay on 'Spawn'.");
                return;
            }

            AreaRegistry.Clear();

            GameObject root = Instantiate(areaIndicatorsPrefab);
            openWorldClientObjects.Add(root);

            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Destroy(rb);
            // Detection is closest-centre (see AreaRegistry doc-comment);
            // the colliders the FBX ships with are unused, so drop them
            // entirely instead of carrying inert triggers.
            foreach (var col in root.GetComponentsInChildren<Collider>(true))
                if (col != null) Destroy(col);

            int registered = 0;
            for (int i = 0; i < root.transform.childCount; i++)
            {
                Transform child = root.transform.GetChild(i);
                if (child == null) continue;

                GameObject childGo = child.gameObject;

                // Prefer the renderer-bounds centre — the artist's box
                // meshes encode where each area sits in world space even
                // when the child Transform itself is at the prefab root.
                // Fall back to Transform.position when no renderers exist.
                // Computed BEFORE we disable renderers so Renderer.bounds
                // is still valid.
                Vector3 center;
                Bounds? geomBounds = ComputeGeometryBounds(childGo);
                if (geomBounds != null) center = geomBounds.Value.center;
                else                    center = child.position;

                string label = AreaRegistry.FormatAreaName(child.name);
                AreaRegistry.Register(label, childGo, center);
                registered++;
            }

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;

            Debug.Log("[OWP] AreaIndicators spawned with " + registered + " area(s).");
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
        /// Client-side post-spawn fixup for the dartboard prefab.  The
        /// authored prefab can ship with the per-segment number meshes
        /// either disabled (artist left them off for an editor preview
        /// pass) or pointing at a shader that wasn't packed into the
        /// AssetBundle (URP/Lit fallback) — both manifest as "the
        /// numbers don't show in-game" even though the dartboard body
        /// renders fine.
        ///
        /// This walks the dartboard's hierarchy and:
        ///   1. Force-activates every disabled GameObject.
        ///   2. Force-enables every disabled Renderer.
        ///   3. Rebinds every material onto the running game's URP shader
        ///      instance (URP/Unlit for text-like number meshes, URP/Lit
        ///      otherwise).  The bundle ships its OWN stripped-variant copy
        ///      of URP/Lit — same name, no lighting variant — so the board
        ///      renders unlit until rebound to Shader.Find's result; see the
        ///      inline comment on the rebind for the full rationale.
        ///   4. Normalizes lit segments (opaque + emission off) and sets the
        ///      standard receive-shadows / probe-blend renderer flags.
        ///
        /// Logs a one-line summary so it's obvious from the session log
        /// whether the fix did anything on a given spawn.  No-op if
        /// <paramref name="root"/> is null.
        /// </summary>
        private static void FixDartBoardVisuals(GameObject root)
        {
            if (root == null) return;

            Shader urpLit   = Shader.Find("Universal Render Pipeline/Lit");
            Shader urpUnlit = Shader.Find("Universal Render Pipeline/Unlit");

            int enabledGOs = 0, enabledRenderers = 0, fixedShaders = 0, litNormalized = 0;

            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                if (!t.gameObject.activeSelf)
                {
                    t.gameObject.SetActive(true);
                    enabledGOs++;
                }
            }

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                if (!r.enabled) { r.enabled = true; enabledRenderers++; }

                // TextMesh 3D text renders via a companion MeshRenderer
                // whose font material uses "GUI/Text Shader" by default
                // — works in built-in pipeline but doesn't bind in URP,
                // so the numbers come out invisible.  Detect either by
                // component type OR by GameObject name starting with a
                // digit (the artist's "1".."20" + "Na" / "Nb" / "Nc"
                // suffix variants).
                bool isText = r.GetComponent<TextMesh>() != null;
                string goName = r.gameObject.name ?? "";
                bool looksLikeNumber = goName.Length > 0
                                       && goName[0] >= '0' && goName[0] <= '9';

                var mats = r.sharedMaterials;
                if (mats == null) continue;
                for (int i = 0; i < mats.Length; i++)
                {
                    var mat = mats[i];
                    if (mat == null) continue;

                    string sname = mat.shader != null ? mat.shader.name : "(null)";

                    bool broken = mat.shader == null
                               || sname == "Hidden/InternalErrorShader";

                    // Number / text meshes use a flat solid colour and should
                    // stay unlit; everything else is board geometry that must
                    // shade under the sun + lamps.
                    bool wantsUnlit = looksLikeNumber || isText || sname == "GUI/Text Shader";
                    Shader pick = wantsUnlit ? (urpUnlit ?? urpLit) : (urpLit ?? urpUnlit);

                    // ── THE actual "no light lands on the dartboard" fix ──
                    // Rebind EVERY material onto the running GAME's shader
                    // instance, even when the material already REPORTS
                    // "Universal Render Pipeline/Lit".  A material loaded from
                    // the AssetBundle carries the BUNDLE'S OWN copy of that
                    // shader, compiled in the asset-authoring project with its
                    // lighting variants stripped — so it renders unlit despite
                    // the matching name (which is why fixing emission / renderer
                    // flags alone changed nothing).  Shader.Find returned the
                    // game's fully-variant shader (urpLit/urpUnlit above);
                    // assigning it is what lets the sun reach the surface.  This
                    // is exactly what ApplyLighting does unconditionally for every
                    // other world prop — the dartboard just never went through it.
                    if (pick != null && !ReferenceEquals(mat.shader, pick))
                    {
                        mat.shader = pick;
                        fixedShaders++;
                        // Re-assert colour ONLY when the previous shader was the
                        // magenta error shader (its _Color/_BaseColor is
                        // meaningless).  For a name-matched rebind Unity carries
                        // property values across, so leave the artist's
                        // per-segment colour intact — forcing white here is what
                        // would paint the whole board a flat white.
                        if (broken)
                        {
                            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
                            if (mat.HasProperty("_Color"))     mat.SetColor("_Color",     Color.white);
                        }
                    }

                    // Lit-segment normalization: force opaque + kill any baked
                    // emission so the segment shades instead of self-lighting.
                    if (!wantsUnlit && mat.shader != null
                        && mat.shader.name == "Universal Render Pipeline/Lit")
                    {
                        if (mat.HasProperty("_Surface"))       mat.SetFloat("_Surface", 0f);
                        if (mat.HasProperty("_EmissionColor")) mat.DisableKeyword("_EMISSION");
                        litNormalized++;
                    }
                }

                // Renderer-level light setup (harmless on unlit number/text
                // segments): receive the sun's shadows, cast our own, and blend
                // light + reflection probes so the board picks up scene ambient
                // exactly like the platform geometry.  ApplyLighting sets these
                // on every other prop; the dartboard skipped them entirely.
                r.shadowCastingMode    = UnityEngine.Rendering.ShadowCastingMode.On;
                r.receiveShadows       = true;
                r.lightProbeUsage      = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
            }

            Debug.Log("[OWP] FixDartBoardVisuals — enabled "
                      + enabledGOs + " GO(s), "
                      + enabledRenderers + " renderer(s), fixed "
                      + fixedShaders + " shader(s), light-normalized "
                      + litNormalized + " lit material(s).");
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

            // platformnc optional here too — SpawnClientSideObject(null) is a
            // no-op, and the theatre/speaker attach helpers skip a null root.
            if (platformPrefab == null || platformsPrefab == null || platformTPrefab == null)
            {
                Debug.LogWarning("[OWP] Client cannot apply open world — required prefabs not loaded yet.");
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
            if (streetLightsObject != null)
            {
                Destroy(streetLightsObject);
                streetLightsObject = null;
            }
            LeagueRaceTracks.ClearClientWorld();

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null)
            {
                GameApi.SetScoreboardVisible(scoreboard, false);
                Debug.Log("Scoreboard turned off for Open World");
            }

            // Echo / muffled-sound fix from CompetitiveAdjustments.
            AudioEnvironmentTweaks.ExtendForOpenWorld();

            Vector3 spawnPos = Vector3.zero;
            spawnPos.y = 0.05f;
            Quaternion spawnRot = Quaternion.identity;

            GameObject platformObj   = SpawnClientSideObject(platformPrefab,   spawnPos, spawnRot);
            SetGlassOpacity(platformObj);
            GameObject platformNCObj = SpawnClientSideObject(platformNCPrefab, spawnPos, spawnRot);
            GameObject platformsObj  = SpawnClientSideObject(platformsPrefab,  spawnPos, spawnRot);
            GameObject platformTObj  = SpawnClientSideObject(platformTPrefab,  spawnPos, spawnRot);
            SpawnLeagueRaceClientPrefab(leagueRace2Prefab, "Race2Prefab");
            SpawnLeagueRaceClientPrefab(leagueRace3Prefab, "Race3Prefab");
            SpawnLeagueRaceClientPrefab(leagueRace4Prefab, "Race4Prefab");
            // Dartboard visual half — preserve the prefab transform so it
            // appears where the artist placed it, not at world origin.
            GameObject dartBoardClientObj = SpawnClientSideObjectPreserveTransform(dartBoardPrefab);
            // FixDartBoardVisuals re-enables any GameObjects + renderers
            // the artist authored disabled (the number meshes around the
            // rim were shipping disabled in v5) and swaps any pink
            // missing-shader materials onto URP/Lit so the numbers
            // actually render in-game.  No-op if dartBoardClientObj is
            // null (bundle missing the prefab).
            FixDartBoardVisuals(dartBoardClientObj);

            // Time-trial gate visuals.  Only the prefab's authored
            // renderers are spawned client-side — no debug tint box.
            // Gates with no authored renderer are invisible by design.
            SpawnTimeTrialGateClient(queueAreaPrefab,  TimeTrialTrigger.GateType.QueueArea);
            SpawnTimeTrialGateClient(checkPointPrefab, TimeTrialTrigger.GateType.CheckPoint);
            SpawnTimeTrialGateClient(finishLinePrefab, TimeTrialTrigger.GateType.FinishLine);

            // Per-activity queue volumes — visual prefabs are already
            // up; register each kind's slot-centroid + radius with the
            // QueueAreaRegistry so the UI prompt knows where to fire.
            // TimeTrial is registered with no GameObject because its
            // visual was already spawned above as a time-trial gate.
            QueueAreaRegistry.Clear();
            SpawnQueueAreaClient(dartsQueueAreaPrefab,    MyPuckMod.Lobby.LobbyKind.DartsDuel);
            SpawnQueueAreaClient(skeeballQueueAreaPrefab, MyPuckMod.Lobby.LobbyKind.SkeeballDuel);
            SpawnQueueAreaClient(curlingQueueAreaPrefab,  MyPuckMod.Lobby.LobbyKind.CurlingDuel);
            {
                Vector3 ttCenter; float ttRadius;
                ResolveSlotFallback(MyPuckMod.Lobby.LobbyKind.TimeTrial, out ttCenter, out ttRadius);
                QueueAreaRegistry.Register(MyPuckMod.Lobby.LobbyKind.TimeTrial,
                    obj: null, fallbackCenter: ttCenter, fallbackRadius: ttRadius);
            }
            foreach (var kind in new[] { MyPuckMod.Lobby.LobbyKind.Parkour, MyPuckMod.Lobby.LobbyKind.PuckOff })
            {
                ResolveSlotFallback(kind, out Vector3 center, out float radius);
                QueueAreaRegistry.Register(kind, obj: null, fallbackCenter: center, fallbackRadius: radius);
            }
            // Standalone screen prefab — preserve the prefab's authored
            // transform (the creator positions it inside the theatre area, so
            // overriding pos/rot would land it flat on the ground at spawn).
            GameObject theatreScreenObj = SpawnClientSideObjectPreserveTransform(theatreVideoScreenPrefab);

            // Drive the "TheatreVideoScreen" GameObject (now its own prefab).
            TheatreVideoScreen.TryAttach(theatreScreenObj, platformObj, platformNCObj, platformsObj, platformTObj);

            // Standalone WorkingSpeakers prefab — the artist places one or
            // more speaker GameObjects around the minigames area under a
            // single root.  Preserve the authored transform so each speaker
            // lands where the artist positioned it.
            GameObject workingSpeakersObj = SpawnClientSideObjectPreserveTransform(workingSpeakersPrefab);
            // The speaker models are visible bundle geometry but spawn via the
            // transform-preserving path that skips ApplyLighting — rebind their
            // stock-URP/Lit shaders so they shade under the sun + lamps.  Custom
            // Shader Graph / emissive materials are left untouched.
            RelightRuntimePropVisual(workingSpeakersObj);

            // Attach a WorkingSpeakerAudio driver to every "WorkingSpeakers"-
            // named GameObject in the open world.  Each driver runs its own
            // VideoPlayer (renderMode = APIOnly, no visual) decoding the
            // showcase MP4, with a 3D-spatial AudioSource at the speaker's
            // position — Unity does the spatial mixing natively.  Sync
            // drift between independent decoders is handled by periodically
            // seeking each speaker to TheatreVideoScreen.CurrentPlayerTime.
            WorkingSpeakers.AttachAll(workingSpeakersObj, theatreScreenObj, platformObj, platformNCObj, platformsObj, platformTObj);

            // AreaIndicators — children are named trigger volumes
            // (CaveAI, DownstreamAI, TimeTrialAI, …) that drive the
            // idle-state location label via AreaRegistry.  Pure
            // collider math; renderers stripped on spawn.
            SpawnAreaIndicatorsClient();

            // Disable existing base-game directional lights so the open-world
            // platform area is lit only by our setup: the day/night sun plus
            // (optionally) the authored Lights.prefab's point/spot lights.
            Light[] allLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in allLights)
            {
                if (l.type == LightType.Directional && l.gameObject != sunLightObject)
                    l.enabled = false;
            }
            // Always drive the dynamic day/night sun (the directional light).
            // If an authored Lights.prefab is also present, spawn it ADDITIVELY
            // for its point/spot lights (minigame-area dressing) — its own
            // directional lights are stripped inside SpawnLightsFromPrefab so
            // they don't fight the day/night sun.  (Previously this was an
            // either/or, so adding the prefab silently killed the sun.)
            SpawnSunLight();
            if (lightsPrefab != null) SpawnLightsFromPrefab();
            SpawnStreetLights();
            // Player-following snowfall (parented to the sun → torn down with
            // it).  Self-gates on the SnowEnabled config, so off by default.
            SpawnSnow();

            // Index the League Race routes (all hidden until a race is live).
            LeagueRaceTracks.ConfigureClientWorld(openWorldClientObjects);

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
        private GameObject SpawnLeagueRaceServerPrefab(GameObject prefab, string instanceName)
        {
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] League race prefab missing: " + instanceName);
                return null;
            }
            GameObject obj = Instantiate(prefab);
            obj.name = instanceName;
            openWorldServerObjects.Add(obj);
            foreach (var r in obj.GetComponentsInChildren<Renderer>(true))
                if (r != null) r.enabled = false;
            return obj;
        }

        private GameObject SpawnLeagueRaceClientPrefab(GameObject prefab, string instanceName)
        {
            if (prefab == null)
            {
                Debug.LogWarning("[OWP] League race visual prefab missing: " + instanceName);
                return null;
            }
            GameObject obj = SpawnClientSideObjectPreserveTransform(prefab);
            if (obj != null) obj.name = instanceName;
            return obj;
        }

        // The platform's glass panes ship opaque; make them 40% see-through.
        private static void SetGlassOpacity(GameObject platform)
        {
            if (platform == null) return;
            int renderers = 0, materials = 0;
            foreach (var t in platform.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t.name.IndexOf("glass", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
                Renderer r = t.GetComponent<Renderer>() ?? t.GetComponentInChildren<Renderer>(true);
                if (r == null) continue;
                bool any = false;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null) continue;
                    bool set = SetMaterialAlpha(m, "_Color", 0.4f);
                    set |= SetMaterialAlpha(m, "_BaseColor", 0.4f);
                    set |= SetMaterialAlpha(m, "_TintColor", 0.4f);
                    if (!set)
                    {
                        Debug.LogWarning("[OWP] Glass opacity: material '" + m.name + "' has no supported color property; alpha was not changed.");
                        continue;
                    }
                    if (m.HasProperty("_Surface"))  m.SetFloat("_Surface", 1f);   // URP: Transparent
                    if (m.HasProperty("_Mode"))     m.SetFloat("_Mode", 3f);      // Built-in: Transparent
                    if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    if (m.HasProperty("_ZWrite"))   m.SetFloat("_ZWrite", 0f);
                    m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    m.EnableKeyword("_ALPHABLEND_ON");
                    m.DisableKeyword("_ALPHATEST_ON");
                    m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                    materials++;
                    any = true;
                }
                if (any) renderers++;
            }
            if (renderers == 0)
                Debug.LogWarning("[OWP] Glass opacity: no glass renderer was found under the spawned platform.");
            else
                Debug.Log("[OWP] Set 40% opacity on " + materials + " glass material(s) across " + renderers + " renderer(s).");
        }

        private static bool SetMaterialAlpha(Material material, string property, float alpha)
        {
            if (!material.HasProperty(property)) return false;
            Color c = material.GetColor(property);
            c.a = alpha;
            material.SetColor(property, c);
            return true;
        }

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
                // Unity 6.6 (B1692) refuses RecalculateBounds on non-readable
                // meshes and LOGS an error per mesh instead of throwing, so the
                // catch below never sees it: thousands of errors per load.
                if (!mf.sharedMesh.isReadable) continue;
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
                LeagueRaceTracks.ClearServerWorld();
                // Auto-cancel any in-flight time trial so it doesn't
                // dangle with destroyed gates / disconnected runners.
                try { TimeTrial.ForceCancel(); } catch { }
                try { ParkourMinigame.ForceCancel(); } catch { }
                try { PuckOff.ForceCancel(); } catch { }
                try { Pucklympics.ForceCancel(); } catch { }
                // Same for skeeball — its zone triggers are inside the
                // platformnc server-side copy that's about to be destroyed.
                try { SkeeballDuel.ForceCancel(); } catch { }
                // Curling stones spawned by the round controller need
                // to be despawned and per-participant PuckScale snapshots
                // restored before the open-world world tears down.
                try { CurlingDuel.ForceCancel(); } catch { }
                // Explicitly drop any active-thrower turn immunity so no
                // body-pass-through leaks past teardown if Update stops
                // before the next (empty-set) TurnImmunity.Tick.  The
                // force-cancels above already restored the puck-side via
                // each activity's ClearForKind.
                try { TurnImmunity.Clear(); } catch { }
                // Drop any TimeTrial puck-shield pairs so a re-enter
                // doesn't leave a stale ignore-collision against a
                // collider whose owning GameObject is about to be
                // destroyed.
                try { TimeTrialPuckShield.Clear(); } catch { }
                // Drop any puck-puck / stick-stick disable pairs so a
                // re-enter starts from clean physics (and no stale
                // pair survives a collider GO destruction).
                try { MinigameContactDisabler.Clear(); } catch { }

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
            QueueAreaRegistry.Clear();
            AreaRegistry.Clear();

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
            if (streetLightsObject != null)
            {
                Destroy(streetLightsObject);
                streetLightsObject = null;
            }
            LeagueRaceTracks.ClearClientWorld();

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
                GameApi.SetScoreboardVisible(scoreboard, true);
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
            if (streetLightsObject != null)
            {
                Destroy(streetLightsObject);
                streetLightsObject = null;
            }
            LeagueRaceTracks.ClearClientWorld();

            // Same reason as in ApplyReturnClientSide: detach the video
            // screen before the platform GOs go away.
            TheatreVideoScreen.Detach();

            foreach (GameObject obj in openWorldClientObjects)
            {
                if (obj != null) Destroy(obj);
            }
            openWorldClientObjects.Clear();
            QueueAreaRegistry.Clear();
            AreaRegistry.Clear();

            Scoreboard scoreboard = Object.FindFirstObjectByType<Scoreboard>();
            if (scoreboard != null) GameApi.SetScoreboardVisible(scoreboard, true);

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

            // Strip any DIRECTIONAL lights authored inside the prefab — the
            // day/night sun (DayNightCycle) is the single authoritative
            // directional, and a second one would double-light / fight its
            // shadows.  Point / spot lights are kept: those are the authored
            // minigame-area dressing the prefab exists to provide.
            Light[] prefabLights = lightsObject.GetComponentsInChildren<Light>(true);
            foreach (Light l in prefabLights)
            {
                if (l != null && l.type == LightType.Directional)
                    l.enabled = false;
            }

            Debug.Log("[OWP] Lights prefab spawned at world origin (directional lights stripped).");
        }

        /// <summary>
        /// Spawn the street-lamp sets and their point lights via
        /// <see cref="StreetLights.Create"/>.  No-op if neither prefab loaded
        /// (so vanilla bundles without the lamps are unaffected) or if already
        /// spawned.  Tracked in <c>streetLightsObject</c> so every open-world
        /// teardown path destroys it alongside the sun.
        /// </summary>
        void SpawnStreetLights()
        {
            if (streetLightsObject != null) return;
            if (streetLightsNightPrefab == null && streetLightsDayPrefab == null) return;
            streetLightsObject = StreetLights.Create(streetLightsNightPrefab, streetLightsDayPrefab);
        }

        void SpawnSunLight()
        {
            if (sunLightObject != null) return;

            // The directional sun is now driven by DayNightCycle: it sweeps an
            // arc across the day, with colour / intensity / ambient following
            // the time of day (real wall clock in AUTO mode, or pinned by the
            // Force Day / Force Night setting).  See DayNightCycle.cs.
            //
            // Scene-scoped on purpose: previously DontDestroyOnLoad, which
            // caused the sun to survive disconnecting from an OWP server and
            // keep casting shadows on the next (vanilla) server's scene.
            // ApplyOpenWorldClientSide respawns it whenever the open world is
            // re-entered, and DayNightCycle.OnDestroy restores RenderSettings
            // on teardown, so persistence buys nothing.
            //
            // Installing the "NightSkybox" material AS the skybox removed the
            // moving sun/moon disc, showed stars in daylight, and hitched on
            // reflection-probe rebakes.  Instead we keep the procedural sky and
            // hand DayNightCycle just the star TEXTURE, which it overlays as an
            // additive night-only dome (see StarDome).  Prefer the raw EXR
            // (full-quality HDR source); fall back to the material's _MainTex if
            // the EXR didn't load.  Null (neither present) ⇒ no stars,
            // procedural sky unchanged.
            Texture starTex = nightSkyTexture != null
                ? nightSkyTexture
                : (nightSkyboxMaterial != null ? nightSkyboxMaterial.GetTexture("_MainTex") : null);
            sunLightObject = DayNightCycle.Create(starTex);

            Debug.Log("[OWP] Day/night sun spawned above course");
        }

        /// <summary>
        /// Spawn the player-following snowfall via <see cref="SnowEffect.Create"/>,
        /// parented to the sun object so every open-world teardown path that
        /// destroys the sun also takes the snow down with it (no separate
        /// tracking).  The system reads the SnowEnabled / SnowIntensity config on
        /// start, so it comes up already on/off at the saved amount.  No-op if
        /// the sun hasn't spawned yet (must run after SpawnSunLight).
        /// </summary>
        void SpawnSnow()
        {
            if (sunLightObject == null) return;
            SnowEffect.Create(sunLightObject.transform);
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

            if (minimap.View != null)
                minimap.View.style.display = enabled
                    ? UnityEngine.UIElements.DisplayStyle.Flex
                    : UnityEngine.UIElements.DisplayStyle.None;
        }
    }
}
