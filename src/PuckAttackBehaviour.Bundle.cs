using System.IO;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Asset bundle loading. Tries Windows / Linux / root paths in order.
    /// </summary>
    public partial class PuckAttackBehaviour
    {
        // Static cache for the loaded AssetBundle.  Unity refuses to load the
        // same bundle file twice in a single process; without this, a disable
        // → re-enable cycle silently produces a null bundle and the open
        // world never re-spawns (which is why "the mod doesn't enable after
        // disable").  Keeping a static reference means the second Awake just
        // re-attaches the existing bundle and re-resolves prefab references.
        private static AssetBundle _sharedBundle;

        void LoadBundle()
        {
            // Reuse if we've already loaded the bundle this game session.
            if (_sharedBundle != null)
            {
                bundle = _sharedBundle;
                Debug.Log("[OWP] Reusing previously loaded asset bundle.");
                LoadAssetsFromBundle();
                return;
            }

            string modPath = Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location
            );

            string windowsPath = Path.Combine(modPath, "Windows", "puckobjects");
            string linuxPath = Path.Combine(modPath, "Linux", "puckobjects");
            string rootPath = Path.Combine(modPath, "puckobjects");

            Debug.Log("modPath: " + modPath);
            Debug.Log("Windows path: " + windowsPath + " | Exists: " + File.Exists(windowsPath));
            Debug.Log("Linux path: " + linuxPath + " | Exists: " + File.Exists(linuxPath));
            Debug.Log("Root path: " + rootPath + " | Exists: " + File.Exists(rootPath));

            if (File.Exists(windowsPath))
            {
                bundle = AssetBundle.LoadFromFile(windowsPath);
                Debug.Log("Loaded Windows bundle");
            }
            else if (File.Exists(linuxPath))
            {
                bundle = AssetBundle.LoadFromFile(linuxPath);
                Debug.Log("Loaded Linux bundle");
            }
            else if (File.Exists(rootPath))
            {
                bundle = AssetBundle.LoadFromFile(rootPath);
                Debug.Log("Loaded ROOT bundle");
            }
            else
            {
                Debug.LogError("NO BUNDLE FOUND ANYWHERE");
                return;
            }

            if (bundle == null)
            {
                Debug.LogError("Bundle failed to load!");
                return;
            }

            _sharedBundle = bundle;
            Debug.Log("Bundle loaded successfully!");
            LoadAssetsFromBundle();
        }

        void LoadAssetsFromBundle()
        {
            if (bundle == null)
            {
                Debug.LogError("Bundle is null in LoadAssetsFromBundle!");
                return;
            }

            foreach (string asset in bundle.GetAllAssetNames())
            {
                Debug.Log("FOUND ASSET: " + asset);

                string lower = asset.ToLower();
                string assetName = Path.GetFileNameWithoutExtension(asset).ToLower();

                if (lower.Contains("zigzag"))
                    zigzagPrefab = bundle.LoadAsset<GameObject>(asset);

                if (lower.Contains("gridrefrence"))
                    gridReferencePrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("target"))
                    targetPrefab = bundle.LoadAsset<GameObject>(asset);

                // Order matters: "ncgate" contains "cgate" as a substring,
                // so the bare cgate check would bind cgatePrefab to the
                // ncgate asset on the second iteration.  That left both
                // prefabs pointing to the no-collision variant — players
                // bumped into the visual mesh, but the puck slid through
                // because the actual collider-bearing cgate never loaded.
                if (assetName.Contains("ncgate"))
                    ncgatePrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("cgate"))
                    cgatePrefab = bundle.LoadAsset<GameObject>(asset);

                if (assetName.Contains("ncpreset1"))
                    preset1Prefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("cpreset1"))
                    preset1CPrefab = bundle.LoadAsset<GameObject>(asset);

                // Asset-dev confirmed split (May 2026):
                //   platform   — everything with collisions (rocks, walkable
                //                surfaces, the main playable geometry).
                //   platformt  — trees (dense visual filler).
                //   platforms  — snow (a single huge mesh).
                //   platformnc — non-collision dressing (gate tops + minor
                //                aesthetic features; some collidable shapes
                //                live here too when their authored tri-count
                //                was too high to keep colliders on).
                // Order matters: "platformnc" / "platforms" / "platformt"
                // must each match before the bare "platform" fallback.
                if (assetName.Contains("platformnc"))
                    platformNCPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platforms"))
                    platformsPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platformt"))
                    platformTPrefab = bundle.LoadAsset<GameObject>(asset);
                else if (assetName.Contains("platform"))
                    platformPrefab = bundle.LoadAsset<GameObject>(asset);

                // Standalone TheatreVideoScreen prefab (lives at
                // assets/openworld/theatre/theatrevideoscreen.prefab in the bundle).
                if (assetName.Contains("theatrevideoscreen") && asset.EndsWith(".prefab"))
                    theatreVideoScreenPrefab = bundle.LoadAsset<GameObject>(asset);

                // Standalone WorkingSpeakers prefab — speakers placed around
                // the minigames area; each instance becomes a quiet spatial
                // re-emitter of the theatre's video audio (see WorkingSpeakers).
                if (assetName.Contains("workingspeakers") && asset.EndsWith(".prefab"))
                    workingSpeakersPrefab = bundle.LoadAsset<GameObject>(asset);

                // Standalone DartBoardMinigame prefab.  Extracted from the
                // platform prefab in May 2026.  Matched on the substring so
                // it survives "DartBoard.prefab", "DartBoardMinigame.prefab",
                // or any future variant the artist authors.
                if (assetName.Contains("dartboard") && asset.EndsWith(".prefab"))
                    dartBoardPrefab = bundle.LoadAsset<GameObject>(asset);

                // Time-trial gates + per-activity queue volumes.  Order
                // matters — the activity-specific queue areas
                // ("DartsQueueArea", "SkeeballQueueArea",
                // "CurlingQueueArea") all contain "queuearea" as a
                // substring, so they have to bind FIRST or the generic
                // queueArea fallback would overwrite them with the last
                // file in iteration order.
                if (asset.EndsWith(".prefab"))
                {
                    if      (assetName.Contains("dartsqueuearea"))    dartsQueueAreaPrefab    = bundle.LoadAsset<GameObject>(asset);
                    else if (assetName.Contains("skeeballqueuearea")) skeeballQueueAreaPrefab = bundle.LoadAsset<GameObject>(asset);
                    else if (assetName.Contains("curlingqueuearea"))  curlingQueueAreaPrefab  = bundle.LoadAsset<GameObject>(asset);
                    else if (assetName.Contains("queuearea"))         queueAreaPrefab         = bundle.LoadAsset<GameObject>(asset);
                }
                if (assetName.Contains("checkpoint") && asset.EndsWith(".prefab"))
                    checkPointPrefab = bundle.LoadAsset<GameObject>(asset);
                if (assetName.Contains("finishline") && asset.EndsWith(".prefab"))
                    finishLinePrefab = bundle.LoadAsset<GameObject>(asset);

                // Optional Lights.prefab.  Exact filename match (not
                // Contains) so it can't accidentally bind to something
                // like "platformlights" — the lighting hierarchy is
                // authoritative for the client-side scene lights so we
                // want a deliberate opt-in.  Absent ⇒ the hardcoded
                // SpawnSunLight runs instead (see ApplyOpenWorldClientSide).
                if (assetName == "lights" && asset.EndsWith(".prefab"))
                    lightsPrefab = bundle.LoadAsset<GameObject>(asset);

                // AreaIndicators prefab — root containing per-area trigger
                // children (CaveAI, DownstreamAI, TimeTrialAI, …) used by
                // ActivityHud to drive the location label.  The artist
                // currently ships this as an FBX (the children are simple
                // box meshes — no authored colliders), so accept .fbx as
                // well as .prefab.  Exact filename match to avoid clashing
                // with anything else that happens to contain "area".
                if (assetName == "areaindicators"
                    && (asset.EndsWith(".prefab") || asset.EndsWith(".fbx")))
                    areaIndicatorsPrefab = bundle.LoadAsset<GameObject>(asset);
            }
        }
    }
}
