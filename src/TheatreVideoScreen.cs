using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Video;

namespace MyPuckMod
{
    /// <summary>
    /// Drives the "TheatreVideoScreen" GameObject in the open-world bundle.
    /// By default it plays <c>open world showcase v1.mp4</c> on loop with
    /// 3D-spatial audio.
    ///
    /// Other mods (e.g. WebsiteMOTD) can take exclusive control of the
    /// screen surface via <see cref="TryClaim"/> / <see cref="Release"/>.
    /// While claimed, the default video stops and the claimant is free to
    /// drive the returned GameObject however it likes (write a different
    /// texture, render a UI canvas, etc.).  When released, the default
    /// video resumes.
    ///
    /// Stable public API — other mods may either reference this assembly
    /// directly or invoke it reflectively across mod boundaries.
    /// </summary>
    public static class TheatreVideoScreen
    {
        // Case-insensitive name match for the screen GameObject.
        private const string SCREEN_OBJECT_NAME = "TheatreVideoScreen";

        // Default video file shipped in OpenworldAssets and copied next to
        // the dll by the build's PostBuild target.
        private const string DEFAULT_VIDEO_FILENAME = "open world showcase v1.mp4";

        // 3D-spatial audio defaults — present-but-not-intrusive.
        private const float AUDIO_VOLUME = 0.4f;
        private const float AUDIO_MIN_DISTANCE = 5f;
        private const float AUDIO_MAX_DISTANCE = 60f;

        // Retry window for late-spawning screens (another mod / base-game
        // subsystem creating the GameObject a few frames after open-world spawn).
        private const float RETRY_WINDOW_SEC = 15f;
        private const float RETRY_INTERVAL_SEC = 0.5f;

        // ── Public API ─────────────────────────────────────────────────

        /// <summary>The screen GameObject, or null if not yet spawned.</summary>
        public static GameObject Screen { get; private set; }

        /// <summary>The renderer on <see cref="Screen"/>, or null.</summary>
        public static Renderer ScreenRenderer { get; private set; }

        /// <summary>True once the screen GameObject has been found and wired up.</summary>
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
        ///
        /// If the claimant destroyed our VideoPlayer / AudioSource components
        /// on the screen GameObject while they held the claim, we re-create
        /// them so the default video can actually resume.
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

            // If the claimant tore out the components we own, rebuild them.
            // Unity overrides == for destroyed objects, so == null catches that case.
            if (Screen != null && (_player == null || _audio == null || ScreenRenderer == null))
            {
                try
                {
                    Debug.Log("[OWP/Theatre] Rebuilding VideoPlayer/AudioSource after release (claimant modified the GameObject).");
                    SetupVideoPlayer(Screen, Screen.GetComponentInChildren<Renderer>(true));
                }
                catch (Exception ex)
                {
                    Debug.LogError("[OWP/Theatre] Rebuild on release failed: " + ex);
                }
            }

            StartDefaultVideo();
            RaiseClaimChanged(null);
        }

        // ── Internal hooks (called from PuckAttackBehaviour) ──────────

        private static VideoPlayer _player;
        private static AudioSource _audio;
        private static Material _materialInstance;

        // Retry-window state for Tick().
        private static GameObject[] _retryRoots;
        private static float _retryDeadline;
        private static float _nextRetryAt;

        /// <summary>
        /// Searches the given roots (and every loaded scene as a fallback) for
        /// the TheatreVideoScreen GameObject.  On a hit, attaches a fresh
        /// VideoPlayer + spatial AudioSource and starts the default showcase
        /// video.  On a miss, arms a short retry window in case the screen is
        /// spawned a frame or two after us.
        /// </summary>
        internal static void TryAttach(params GameObject[] roots)
        {
            if (Screen != null) return;

            GameObject found = FindScreenIn(roots);
            if (found == null)
            {
                _retryRoots = roots;
                _retryDeadline = Time.unscaledTime + RETRY_WINDOW_SEC;
                _nextRetryAt = Time.unscaledTime + RETRY_INTERVAL_SEC;
                return;
            }

            AttachToFound(found);
        }

        /// <summary>
        /// Tear down the VideoPlayer / AudioSource and clear references.
        /// Called on open-world client teardown.  The current claim survives,
        /// so a re-spawn restores the same claimant's control.
        ///
        /// Fires <see cref="ClaimChanged"/> with a null GameObject if there's
        /// a surviving owner, so they can drop their cached Screen reference.
        /// </summary>
        internal static void Detach()
        {
            _retryRoots = null;
            _retryDeadline = 0f;

            if (Screen == null) return;

            string survivingOwner = CurrentOwner;
            DetachInternal();
            Debug.Log("[OWP/Theatre] Detached.");

            // Notify the surviving claimant (if any) that the screen GO is gone.
            // RaiseClaimChanged reads Screen, which is now null — exactly what
            // we want the subscriber to see.
            if (survivingOwner != null)
                RaiseClaimChanged(survivingOwner);
        }

        /// <summary>
        /// Called from <see cref="PuckAttackBehaviour.OnDisable"/> when OWP is
        /// being torn down.  Clears the static event subscriber list so dead
        /// handlers from previous mod-enable/disable cycles don't accumulate.
        /// Does NOT clear <see cref="CurrentOwner"/> — a claim through a
        /// process restart should not be silently dropped.
        /// </summary>
        internal static void ResetSubscribers()
        {
            ClaimChanged = null;
        }

        /// <summary>
        /// Pumped from <see cref="PuckAttackBehaviour.Update"/>.  Retries the
        /// screen lookup until the retry window expires or we attach.  Cheap:
        /// no-ops once attached or the window closes.
        /// </summary>
        internal static void Tick()
        {
            if (Screen != null) return;
            if (_retryDeadline <= 0f) return;

            float now = Time.unscaledTime;
            if (now < _nextRetryAt) return;

            if (now >= _retryDeadline)
            {
                Debug.LogWarning("[OWP/Theatre] '" + SCREEN_OBJECT_NAME + "' not found after "
                                 + RETRY_WINDOW_SEC + "s — screen will not be driven this session.");
                _retryDeadline = 0f;
                _retryRoots = null;
                return;
            }

            _nextRetryAt = now + RETRY_INTERVAL_SEC;
            GameObject found = FindScreenIn(_retryRoots);
            if (found == null) return;

            _retryDeadline = 0f;
            _retryRoots = null;
            AttachToFound(found);
        }

        // ── Internals ──────────────────────────────────────────────────

        private static void AttachToFound(GameObject found)
        {
            Renderer renderer = found.GetComponentInChildren<Renderer>(true);
            if (renderer == null)
            {
                Debug.LogWarning("[OWP/Theatre] '" + found.name + "' has no Renderer — can't drive a video texture.");
                return;
            }

            Screen = found;
            // ScreenRenderer is assigned inside SetupVideoPlayer (it scans the
            // subtree to pick the canonical target).  Don't pre-set it here.

            try
            {
                SetupVideoPlayer(found, renderer);
                if (CurrentOwner == null)
                    StartDefaultVideo();
                Debug.Log("[OWP/Theatre] Attached to '" + found.name + "'.");
            }
            catch (Exception ex)
            {
                Debug.LogError("[OWP/Theatre] Attach failed: " + ex);
                DetachInternal();
                return;
            }

            // If a claim survived a prior Detach, notify the owner that the
            // screen GameObject is back (with a fresh material we just set up).
            // Without this, they'd never know to re-bind their content.
            if (CurrentOwner != null)
                RaiseClaimChanged(CurrentOwner);
        }

        // Three-pass search: exact match under spawned roots → substring
        // match under spawned roots → full scene scan (incl. DontDestroyOnLoad).
        private static GameObject FindScreenIn(GameObject[] roots)
        {
            GameObject hit = SearchRoots(roots, exact: true);
            if (hit != null) return hit;

            hit = SearchRoots(roots, exact: false);
            if (hit != null) return hit;

            // FindObjectsByType covers every loaded scene including DDOL,
            // which GetActiveScene().GetRootGameObjects() would skip.
            var all = UnityEngine.Object.FindObjectsByType<Transform>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (all == null) return null;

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

        private static void SetupVideoPlayer(GameObject screen, Renderer renderer)
        {
            // Push every renderer in the subtree into a known-good state and
            // prepare each of its materials.  Multi-submesh / multi-renderer
            // prefabs all show video this way.
            var allRenderers = screen.GetComponentsInChildren<Renderer>(true);
            foreach (var r in allRenderers)
            {
                if (r == null) continue;
                r.enabled = true;
                r.forceRenderingOff = false;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;

                Material[] mats = r.materials; // instantiated copies
                for (int i = 0; i < mats.Length; i++)
                    PrepareMaterial(mats[i]);
                r.materials = mats;
            }

            ScreenRenderer = (allRenderers.Length > 0 && allRenderers[0] != null) ? allRenderers[0] : renderer;
            _materialInstance = ScreenRenderer.material;

            // Drop any prefab-authored VideoPlayer / AudioSource on the screen
            // subtree.  Inheriting that state (stale VideoClip, playbackSpeed,
            // pitch) caused audio to race through on launch.
            foreach (var stale in screen.GetComponentsInChildren<VideoPlayer>(true))
            {
                if (stale == null) continue;
                try { stale.Stop(); } catch { }
                UnityEngine.Object.Destroy(stale);
            }
            foreach (var stale in screen.GetComponentsInChildren<AudioSource>(true))
            {
                if (stale == null) continue;
                try { stale.Stop(); } catch { }
                UnityEngine.Object.Destroy(stale);
            }

            _player = screen.AddComponent<VideoPlayer>();
            _player.clip = null;
            _player.url = "";
            _player.playOnAwake = false;
            _player.waitForFirstFrame = true;
            // skipOnDrop=false keeps the video in lockstep with audio (with
            // it on, a brief stall caused the player to fast-forward video
            // frames to catch up — looked like 10x speed).
            _player.skipOnDrop = false;
            // Native loop on a fresh VideoPlayer.  Our previous manual-loop
            // attempt raced Unity's internal seek and corrupted the next play.
            _player.isLooping = true;
            _player.playbackSpeed = 1f;
            _player.source = VideoSource.Url;

            // MaterialOverride writes each decoded frame DIRECTLY into the
            // material's main-texture property — more reliable than a
            // RenderTexture indirection with unknown shader sampler names.
            _player.renderMode = VideoRenderMode.MaterialOverride;
            _player.targetMaterialRenderer = ScreenRenderer;
            _player.targetMaterialProperty = PickMainTextureProperty(_materialInstance);

            _audio = screen.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 1f;
            _audio.minDistance = AUDIO_MIN_DISTANCE;
            _audio.maxDistance = AUDIO_MAX_DISTANCE;
            _audio.rolloffMode = AudioRolloffMode.Linear;
            _audio.volume = AUDIO_VOLUME;
            _audio.pitch = 1f;
            _audio.loop = false;  // VideoPlayer owns the loop
            _audio.clip = null;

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

            _player.errorReceived -= OnVideoError;
            _player.errorReceived += OnVideoError;
            _player.prepareCompleted -= OnVideoPrepared;
            _player.prepareCompleted += OnVideoPrepared;

            _player.url = url;
            _player.Prepare();
        }

        private static void StopDefaultVideo()
        {
            if (_player == null) return;
            try { _player.Stop(); } catch { }
        }

        private static void OnVideoError(VideoPlayer source, string message)
        {
            Debug.LogError("[OWP/Theatre] VideoPlayer error: " + message);
        }

        private static void OnVideoPrepared(VideoPlayer source)
        {
            source.Play();
        }

        private static string ResolveDefaultVideoUrl()
        {
            try
            {
                string modPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(modPath)) return null;

                string videoPath = Path.Combine(modPath, DEFAULT_VIDEO_FILENAME);
                if (!File.Exists(videoPath)) return null;

                // Uri does the file:// + URL-encoding for spaces.
                return new Uri(videoPath).AbsoluteUri;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP/Theatre] ResolveDefaultVideoUrl failed: " + ex.Message);
                return null;
            }
        }

        // URP/Unlit uses _BaseMap; other common shader paths fall back through
        // _MainTex / _BaseColorMap / _UnlitColorMap.
        private static string PickMainTextureProperty(Material mat)
        {
            if (mat == null) return "_BaseMap";
            if (mat.HasProperty("_BaseMap")) return "_BaseMap";
            if (mat.HasProperty("_MainTex")) return "_MainTex";
            if (mat.HasProperty("_BaseColorMap")) return "_BaseColorMap";
            if (mat.HasProperty("_UnlitColorMap")) return "_UnlitColorMap";
            return "_BaseMap";
        }

        // Force the material into a self-illuminated, double-sided, opaque
        // state ready to receive a video frame via MaterialOverride.  We swap
        // the shader to URP/Unlit because URP-Lit on a flat quad needs proper
        // lighting bounces to be visible from arbitrary angles — and a video
        // screen should be self-lit anyway.
        private static void PrepareMaterial(Material mat)
        {
            if (mat == null) return;

            Shader unlit = Shader.Find("Universal Render Pipeline/Unlit");
            if (unlit == null) unlit = Shader.Find("Unlit/Texture");
            if (unlit != null && mat.shader != unlit) mat.shader = unlit;

            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_Color"))     mat.SetColor("_Color", Color.white);
            if (mat.HasProperty("_TintColor")) mat.SetColor("_TintColor", Color.white);

            if (mat.HasProperty("_Surface"))   mat.SetFloat("_Surface", 0f);  // Opaque
            if (mat.HasProperty("_Blend"))     mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_ZWrite"))    mat.SetFloat("_ZWrite", 1f);
            // Double-sided so the screen is visible from any approach angle.
            if (mat.HasProperty("_Cull"))      mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
            if (mat.HasProperty("_SrcBlend"))  mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.One);
            if (mat.HasProperty("_DstBlend"))  mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.Zero);
            if (mat.HasProperty("_AlphaClip")) mat.SetFloat("_AlphaClip", 0f);

            mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            mat.DisableKeyword("_ALPHATEST_ON");
            mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Geometry;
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

            _materialInstance = null;
            Screen = null;
            ScreenRenderer = null;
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
