using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Video;

namespace MyPuckMod
{
    /// <summary>
    /// Drives the "TheatreVideoScreen" GameObject baked into the open-world
    /// platforms prefab.  By default it plays
    /// <c>open world showcase v1.mp4</c> on loop with 3D-spatial audio.
    ///
    /// Other mods (e.g. WebsiteMOTD) can take exclusive control of the
    /// screen surface via <see cref="TryClaim"/> / <see cref="Release"/>.
    /// While claimed, the default video stops and the claimant is free to
    /// drive the returned GameObject however it likes (write a different
    /// texture, render a UI canvas, etc.).  When released, the default
    /// video resumes.
    ///
    /// This is a stable public API — other mods may either reference this
    /// assembly directly or invoke it reflectively across mod boundaries.
    /// </summary>
    public static class TheatreVideoScreen
    {
        // Name to look for in the spawned client-side platform hierarchy.
        // Case-insensitive match to survive minor authoring tweaks.
        private const string SCREEN_OBJECT_NAME = "TheatreVideoScreen";

        // Default video file shipped in OpenworldAssets and copied alongside
        // the dll by the build's PostBuild target.
        private const string DEFAULT_VIDEO_FILENAME = "open world showcase v1.mp4";

        // Audio defaults — tuned to be present-but-not-intrusive for someone
        // walking past the screen.  Spatial so it falls off with distance.
        private const float AUDIO_VOLUME = 0.4f;
        private const float AUDIO_MIN_DISTANCE = 5f;
        private const float AUDIO_MAX_DISTANCE = 25f;

        // RenderTexture size — 720p is enough for a wall-mounted screen.
        private const int RT_WIDTH = 1280;
        private const int RT_HEIGHT = 720;

        // ── Public API ─────────────────────────────────────────────────

        /// <summary>The screen GameObject, or null if not yet spawned.</summary>
        public static GameObject Screen { get; private set; }

        /// <summary>The renderer on <see cref="Screen"/>, or null.</summary>
        public static Renderer ScreenRenderer { get; private set; }

        /// <summary>True once the open world has spawned and the screen was found in the prefab.</summary>
        public static bool IsAvailable => Screen != null;

        /// <summary>True while another mod holds an exclusive claim.</summary>
        public static bool IsClaimed => CurrentOwner != null;

        /// <summary>Identifier passed to <see cref="TryClaim"/> by whoever currently owns the screen.</summary>
        public static string CurrentOwner { get; private set; }

        /// <summary>
        /// Fires whenever the claim state changes.  <c>newOwner</c> is null
        /// when the screen is released back to the default video.  The
        /// GameObject argument is the screen surface — same as
        /// <see cref="Screen"/> at call time.
        /// </summary>
        public static event Action<string, GameObject> ClaimChanged;

        /// <summary>
        /// Claim exclusive control of the screen.  Stops the default video
        /// and returns the screen GameObject so the caller can drive it
        /// however they like (swap textures, drive their own VideoPlayer,
        /// attach a UI canvas, etc.).
        ///
        /// Returns null if the screen isn't available yet, or if it's
        /// already claimed by a different owner.  A caller that already
        /// owns the claim gets the GameObject back idempotently.
        /// </summary>
        public static GameObject TryClaim(string ownerName)
        {
            if (string.IsNullOrEmpty(ownerName))
            {
                Debug.LogWarning("[OWP/Theatre] TryClaim refused: ownerName is required.");
                return null;
            }

            if (Screen == null)
            {
                Debug.Log("[OWP/Theatre] TryClaim by '" + ownerName + "' — screen not yet available.");
                return null;
            }

            if (CurrentOwner != null && CurrentOwner != ownerName)
            {
                Debug.Log("[OWP/Theatre] TryClaim by '" + ownerName + "' refused — already claimed by '" + CurrentOwner + "'.");
                return null;
            }

            if (CurrentOwner == ownerName)
                return Screen;

            StopDefaultVideo();
            CurrentOwner = ownerName;
            Debug.Log("[OWP/Theatre] Screen claimed by '" + ownerName + "'.");
            RaiseClaimChanged(ownerName);
            return Screen;
        }

        /// <summary>
        /// Release a previously-acquired claim.  Only the current owner can
        /// release.  Resumes the default looping showcase video.
        /// </summary>
        public static void Release(string ownerName)
        {
            if (CurrentOwner == null) return;
            if (CurrentOwner != ownerName)
            {
                Debug.LogWarning("[OWP/Theatre] Release refused — '" + ownerName + "' is not the current owner ('" + CurrentOwner + "').");
                return;
            }

            CurrentOwner = null;
            Debug.Log("[OWP/Theatre] Screen released by '" + ownerName + "'.");
            StartDefaultVideo();
            RaiseClaimChanged(null);
        }

        // ── Internal hooks (called from PuckAttackBehaviour) ──────────

        private static VideoPlayer _player;
        private static AudioSource _audio;
        private static RenderTexture _renderTexture;
        private static Material _materialInstance;

        // Retry window — the screen may be spawned by another mod (or by a
        // base-game subsystem) that runs after our open-world spawn.  Tick()
        // is pumped from the main Update loop and short-circuits once we
        // attach.  The verbose miss log fires only once, at the end of the
        // window, so we don't spam the log every frame.
        private static GameObject[] _retryRoots;
        private static float _retryDeadline;
        private static float _nextRetryAt;
        private static bool _loggedMiss;
        private const float RETRY_WINDOW_SEC = 15f;
        private const float RETRY_INTERVAL_SEC = 0.5f;

        /// <summary>
        /// Scans the given roots for a child named <c>TheatreVideoScreen</c>.
        /// If found, attaches a looping VideoPlayer + spatial AudioSource and
        /// starts the default showcase video.  Silently no-ops if the screen
        /// isn't in the prefab yet — safe to call before the prefab update lands.
        /// </summary>
        internal static void TryAttach(params GameObject[] roots)
        {
            if (Screen != null) return; // already attached this session

            Debug.Log("[OWP/Theatre] TryAttach: scanning " + (roots?.Length ?? 0) + " platform root(s) + every loaded scene for '" + SCREEN_OBJECT_NAME + "'.");
            GameObject found = FindScreenIn(roots);
            if (found == null)
            {
                // Arm the retry window — the screen may be created shortly
                // after by another mod / base-game subsystem.
                _retryRoots = roots;
                _retryDeadline = Time.unscaledTime + RETRY_WINDOW_SEC;
                _nextRetryAt = Time.unscaledTime + RETRY_INTERVAL_SEC;
                _loggedMiss = false;
                Debug.Log("[OWP/Theatre] Not found on first pass — will keep polling for " + RETRY_WINDOW_SEC + "s.");
                return;
            }
            Debug.Log("[OWP/Theatre] Found screen GameObject '" + found.name
                      + "' under '" + (found.transform.root != null ? found.transform.root.name : "?") + "'.");

            Renderer renderer = found.GetComponentInChildren<Renderer>(true);
            if (renderer == null)
            {
                Debug.LogWarning("[OWP/Theatre] '" + found.name + "' has no Renderer — can't drive a video texture.");
                return;
            }

            Screen = found;
            ScreenRenderer = renderer;

            try
            {
                SetupVideoPlayer(found, renderer);
                if (CurrentOwner == null)
                    StartDefaultVideo();
                Debug.Log("[OWP/Theatre] Attached to screen '" + found.name + "'.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[OWP/Theatre] Attach failed: " + ex);
                DetachInternal();
            }
        }

        /// <summary>
        /// Tear down the VideoPlayer / AudioSource / RenderTexture and clear
        /// the static references.  Called on open-world client teardown.
        /// </summary>
        internal static void Detach()
        {
            // Cancel any in-flight retry window so we don't reattach to a
            // screen GameObject after teardown.
            _retryRoots = null;
            _retryDeadline = 0f;
            _loggedMiss = false;

            if (Screen == null) return;
            DetachInternal();
            Debug.Log("[OWP/Theatre] Detached from screen.");
        }

        /// <summary>
        /// Pumped from <see cref="PuckAttackBehaviour.Update"/>.  Keeps
        /// retrying the screen lookup for a short window after TryAttach
        /// missed, in case another mod / the base game spawns the screen
        /// later in the frame or a few frames after the open world.
        /// Idempotent and cheap: no-ops once attached or once the window expires.
        /// </summary>
        internal static void Tick()
        {
            if (Screen != null) return;
            if (_retryDeadline <= 0f) return;

            float now = Time.unscaledTime;
            if (now < _nextRetryAt) return;

            if (now >= _retryDeadline)
            {
                if (!_loggedMiss)
                {
                    LogSearchMiss(_retryRoots);
                    _loggedMiss = true;
                }
                _retryDeadline = 0f;
                _retryRoots = null;
                return;
            }

            _nextRetryAt = now + RETRY_INTERVAL_SEC;
            GameObject found = FindScreenIn(_retryRoots);
            if (found == null) return;

            Debug.Log("[OWP/Theatre] Found screen GameObject '" + found.name
                      + "' under '" + (found.transform.root != null ? found.transform.root.name : "?")
                      + "' (after retry).");

            Renderer renderer = found.GetComponentInChildren<Renderer>(true);
            if (renderer == null)
            {
                Debug.LogWarning("[OWP/Theatre] '" + found.name + "' has no Renderer — can't drive a video texture.");
                _retryDeadline = 0f;
                _retryRoots = null;
                return;
            }

            Screen = found;
            ScreenRenderer = renderer;
            _retryDeadline = 0f;
            _retryRoots = null;

            try
            {
                SetupVideoPlayer(found, renderer);
                if (CurrentOwner == null)
                    StartDefaultVideo();
                Debug.Log("[OWP/Theatre] Attached to screen '" + found.name + "'.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[OWP/Theatre] Attach (retry) failed: " + ex);
                DetachInternal();
            }
        }

        // ── Internals ──────────────────────────────────────────────────

        private static GameObject FindScreenIn(GameObject[] roots)
        {
            // Pass 1: exact name match (case-insensitive) under the spawned platforms.
            GameObject hit = SearchRoots(roots, exact: true);
            if (hit != null) return hit;

            // Pass 2: substring fallback under the spawned platforms.
            hit = SearchRoots(roots, exact: false);
            if (hit != null) return hit;

            // Pass 3: every Transform in EVERY loaded scene (including
            // DontDestroyOnLoad).  GetActiveScene().GetRootGameObjects()
            // only covers one scene and skips the DDOL pseudo-scene where
            // mod-spawned persistent objects live, so a screen owned by
            // another mod or by the base game can hide from a pure
            // scene-root search.  FindObjectsByType catches all of them.
            var all = UnityEngine.Object.FindObjectsByType<Transform>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all != null)
            {
                // Exact-name pass first so we don't accidentally match a
                // wrapper like "TheatreVideoScreenHolder".
                foreach (var t in all)
                {
                    if (t == null) continue;
                    if (string.Equals(t.gameObject.name, SCREEN_OBJECT_NAME, StringComparison.OrdinalIgnoreCase))
                        return t.gameObject;
                }
                foreach (var t in all)
                {
                    if (t == null) continue;
                    if (t.gameObject.name.IndexOf(SCREEN_OBJECT_NAME, StringComparison.OrdinalIgnoreCase) >= 0)
                        return t.gameObject;
                }
            }

            return null;
        }

        private static GameObject SearchRoots(GameObject[] roots, bool exact)
        {
            if (roots == null) return null;
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    string n = t.gameObject.name;
                    bool match = exact
                        ? string.Equals(n, SCREEN_OBJECT_NAME, StringComparison.OrdinalIgnoreCase)
                        : n.IndexOf(SCREEN_OBJECT_NAME, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (match) return t.gameObject;
                }
            }
            return null;
        }

        // Diagnostic: dumps candidates from the searched hierarchies whose names
        // hint at being the screen we're looking for.  Only fires when every
        // search pass (platform roots + scene-wide) misses.
        private static void LogSearchMiss(GameObject[] roots)
        {
            int total = 0;
            var candidates = new System.Collections.Generic.List<string>();
            string[] hints = { "theatre", "theater", "screen", "video", "queue", "tv", "motd", "monitor", "display", "billboard", "panel" };

            CollectHints(roots, hints, candidates, ref total);

            // Cover EVERY loaded scene (incl. DontDestroyOnLoad) the same way
            // FindScreenIn does, so the diagnostic and the search don't disagree.
            var allTransforms = UnityEngine.Object.FindObjectsByType<Transform>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (allTransforms != null)
            {
                foreach (var t in allTransforms)
                {
                    if (t == null) continue;
                    total++;
                    string lower = t.gameObject.name.ToLowerInvariant();
                    foreach (var h in hints)
                    {
                        if (lower.IndexOf(h, StringComparison.Ordinal) >= 0)
                        {
                            string path = GetTransformPath(t);
                            if (!candidates.Contains(path)) candidates.Add(path);
                            break;
                        }
                    }
                }
            }

            Debug.LogWarning("[OWP/Theatre] '" + SCREEN_OBJECT_NAME + "' not found ("
                             + total + " transforms scanned, incl. DontDestroyOnLoad). "
                             + "Candidates with hint keywords: "
                             + (candidates.Count == 0 ? "(none)" : string.Join(", ", candidates.ToArray())));

            // Structural dump — depth-1 children of each platform root so we
            // can see what was actually instantiated.
            if (roots != null)
            {
                for (int i = 0; i < roots.Length; i++)
                {
                    var r = roots[i];
                    if (r == null) { Debug.Log("[OWP/Theatre]   platformRoot[" + i + "] = (null)"); continue; }
                    var children = new System.Collections.Generic.List<string>();
                    for (int c = 0; c < r.transform.childCount; c++)
                        children.Add(r.transform.GetChild(c).name);
                    Debug.Log("[OWP/Theatre]   platformRoot[" + i + "] '" + r.name + "' (" + children.Count + " children): "
                              + (children.Count == 0 ? "(none)" : string.Join(", ", children.ToArray())));
                }
            }

            // Scene-wide: list the top-level scene roots so we can spot mods
            // / base-game GameObjects that own the screen.
            var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (activeScene.IsValid())
            {
                var sceneRoots = activeScene.GetRootGameObjects();
                var names = new string[sceneRoots.Length];
                for (int i = 0; i < sceneRoots.Length; i++)
                    names[i] = sceneRoots[i] != null ? sceneRoots[i].name : "(null)";
                Debug.Log("[OWP/Theatre]   sceneRoots (" + sceneRoots.Length + "): " + string.Join(", ", names));
            }

            // Dump every GameObject in the scene that owns a VideoPlayer — the
            // most reliable way to spot whoever already drives a video screen.
            var existingPlayers = UnityEngine.Object.FindObjectsByType<VideoPlayer>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (existingPlayers != null && existingPlayers.Length > 0)
            {
                var paths = new string[existingPlayers.Length];
                for (int i = 0; i < existingPlayers.Length; i++)
                    paths[i] = existingPlayers[i] != null ? GetTransformPath(existingPlayers[i].transform) : "(null)";
                Debug.Log("[OWP/Theatre]   existing VideoPlayer GameObjects (" + existingPlayers.Length + "): "
                          + string.Join(", ", paths));
            }
            else
            {
                Debug.Log("[OWP/Theatre]   no VideoPlayer components in scene yet.");
            }

            // Direct bundle introspection — loads every prefab from every
            // loaded AssetBundle and walks its hierarchy looking for the
            // screen.  bundle.GetAllAssetNames() only returns top-level
            // addressable assets, so a TheatreVideoScreen nested as a child
            // GameObject inside another prefab wouldn't show up there even
            // though it's in the bundle.  This walk catches that case.
            ScanLoadedBundlesForScreen();
        }

        private static void ScanLoadedBundlesForScreen()
        {
            int prefabsScanned = 0;
            int hits = 0;
            try
            {
                foreach (var bundle in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (bundle == null) continue;
                    string bundleName = bundle.name ?? "(unnamed)";
                    string[] assetNames;
                    try { assetNames = bundle.GetAllAssetNames(); }
                    catch (Exception ex)
                    {
                        Debug.Log("[OWP/Theatre]   bundle '" + bundleName + "' GetAllAssetNames failed: " + ex.Message);
                        continue;
                    }

                    foreach (var assetName in assetNames)
                    {
                        // Only prefab/fbx assets contain GameObject hierarchies.
                        if (assetName.IndexOf(".prefab", StringComparison.OrdinalIgnoreCase) < 0
                            && assetName.IndexOf(".fbx", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        GameObject prefab;
                        try { prefab = bundle.LoadAsset<GameObject>(assetName); }
                        catch { continue; }
                        if (prefab == null) continue;
                        prefabsScanned++;

                        foreach (var t in prefab.GetComponentsInChildren<Transform>(true))
                        {
                            if (t == null) continue;
                            string n = t.gameObject.name;
                            if (n.IndexOf(SCREEN_OBJECT_NAME, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                hits++;
                                Debug.LogWarning("[OWP/Theatre]   BUNDLE HIT: '" + n
                                                 + "' lives inside '" + assetName
                                                 + "' (path: " + GetTransformPath(t) + ")"
                                                 + " in bundle '" + bundleName + "'.");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP/Theatre]   ScanLoadedBundlesForScreen exception: " + ex.Message);
            }

            Debug.Log("[OWP/Theatre]   BUNDLE-SCAN: " + prefabsScanned + " prefab/fbx asset(s) walked across loaded bundles, "
                      + hits + " hit(s) for '" + SCREEN_OBJECT_NAME + "'.");
        }

        private static void CollectHints(GameObject[] roots, string[] hints,
            System.Collections.Generic.List<string> candidates, ref int total)
        {
            if (roots == null) return;
            foreach (var root in roots)
            {
                if (root == null) continue;
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    total++;
                    string lower = t.gameObject.name.ToLowerInvariant();
                    foreach (var h in hints)
                    {
                        if (lower.IndexOf(h, StringComparison.Ordinal) >= 0)
                        {
                            string path = GetTransformPath(t);
                            if (!candidates.Contains(path)) candidates.Add(path);
                            break;
                        }
                    }
                }
            }
        }

        private static string GetTransformPath(Transform t)
        {
            if (t == null) return "(null)";
            string path = t.name;
            for (Transform p = t.parent; p != null; p = p.parent)
                path = p.name + "/" + path;
            return path;
        }

        private static void SetupVideoPlayer(GameObject screen, Renderer renderer)
        {
            _renderTexture = new RenderTexture(RT_WIDTH, RT_HEIGHT, 0, RenderTextureFormat.ARGB32);
            _renderTexture.Create();

            _materialInstance = renderer.material; // instances the shared material
            ApplyTextureToMaterial(_materialInstance, _renderTexture);

            _player = screen.AddComponent<VideoPlayer>();
            _player.playOnAwake = false;
            _player.waitForFirstFrame = true;
            _player.skipOnDrop = true;
            _player.isLooping = true;
            _player.source = VideoSource.Url;
            _player.renderMode = VideoRenderMode.RenderTexture;
            _player.targetTexture = _renderTexture;

            _audio = screen.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 1f;
            _audio.minDistance = AUDIO_MIN_DISTANCE;
            _audio.maxDistance = AUDIO_MAX_DISTANCE;
            _audio.rolloffMode = AudioRolloffMode.Linear;
            _audio.volume = AUDIO_VOLUME;

            _player.audioOutputMode = VideoAudioOutputMode.AudioSource;
            _player.SetTargetAudioSource(0, _audio);
        }

        private static void StartDefaultVideo()
        {
            if (_player == null) return;

            string url = ResolveDefaultVideoUrl();
            if (url == null)
            {
                Debug.LogWarning("[OWP/Theatre] Default video not found next to the mod dll — screen will stay blank.");
                return;
            }

            _player.url = url;
            _player.Play();
        }

        private static void StopDefaultVideo()
        {
            if (_player == null) return;
            try { _player.Stop(); } catch { }
        }

        private static string ResolveDefaultVideoUrl()
        {
            try
            {
                string modPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(modPath)) return null;

                string videoPath = Path.Combine(modPath, DEFAULT_VIDEO_FILENAME);
                if (!File.Exists(videoPath)) return null;

                // System.Uri does the file:// + URL-encoding for spaces.
                return new Uri(videoPath).AbsoluteUri;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP/Theatre] ResolveDefaultVideoUrl failed: " + ex.Message);
                return null;
            }
        }

        private static void ApplyTextureToMaterial(Material mat, Texture tex)
        {
            if (mat == null) return;

            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);

            // Self-illuminate so the screen is visible in low-light areas
            // regardless of the lighting setup around it.
            if (mat.HasProperty("_EmissionMap"))
            {
                mat.SetTexture("_EmissionMap", tex);
                mat.EnableKeyword("_EMISSION");
                if (mat.HasProperty("_EmissionColor"))
                    mat.SetColor("_EmissionColor", Color.white);
                mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive;
            }
        }

        private static void DetachInternal()
        {
            if (_player != null)
            {
                try { _player.Stop(); } catch { }
                UnityEngine.Object.Destroy(_player);
                _player = null;
            }

            if (_audio != null)
            {
                UnityEngine.Object.Destroy(_audio);
                _audio = null;
            }

            if (_renderTexture != null)
            {
                _renderTexture.Release();
                UnityEngine.Object.Destroy(_renderTexture);
                _renderTexture = null;
            }

            _materialInstance = null;
            Screen = null;
            ScreenRenderer = null;

            // Owner survives a Detach (the open-world tear-down) so a
            // re-spawn restores the same claimant's control.  Callers that
            // really want a clean slate can call Release() before Detach.
        }

        private static void RaiseClaimChanged(string newOwner)
        {
            var handler = ClaimChanged;
            if (handler == null) return;

            foreach (Action<string, GameObject> sub in handler.GetInvocationList())
            {
                try { sub(newOwner, Screen); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP/Theatre] ClaimChanged subscriber threw: " + ex.Message);
                }
            }
        }
    }
}
