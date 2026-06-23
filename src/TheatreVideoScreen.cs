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

        // 3D-spatial audio at the screen position.  The AudioSource MUST
        // live on the screen GameObject so Unity keeps it within audible
        // range of the listener — pushing it to a hidden GO far below
        // the world made Unity cull the source, which silenced OAFR and
        // therefore silenced every downstream WorkingSpeaker (and broke
        // MOTD's WebView proximity-volume curve, which assumes the OWP
        // audio pipeline is alive whenever its speakers are present).
        // The screen surface emits a moderate 3D-spatial copy of the
        // showcase audio; speakers around the minigames area replay the
        // same buffer at a quieter, more localised volume.
        private const float AUDIO_VOLUME = 0.2f;
        private const float AUDIO_MIN_DISTANCE = 2.5f;
        private const float AUDIO_MAX_DISTANCE = 50f;

        // Retry window for late-spawning screens (another mod / base-game
        // subsystem creating the GameObject a few frames after open-world spawn).
        private const float RETRY_WINDOW_SEC = 15f;
        private const float RETRY_INTERVAL_SEC = 0.5f;

        // ── Public API ─────────────────────────────────────────────────

        // User-tunable master gain for the showcase audio pipeline.  The
        // theatre screen's AudioSource and every WorkingSpeakerAudio's
        // AudioSource use AUDIO_VOLUME * MasterVolume as their final volume,
        // so changing this at runtime updates every active source via
        // MasterVolumeChanged.  Persisted as OWPKeybindConfig.ShowcaseVolume
        // and pushed back here on every LoadConfig.
        private static float _masterVolume = 1f;
        public static float MasterVolume
        {
            get => _masterVolume;
            set
            {
                float clamped = Mathf.Clamp01(value);
                if (Mathf.Approximately(_masterVolume, clamped)) return;
                _masterVolume = clamped;
                ApplyMasterVolumeToScreen();
                MasterVolumeChanged?.Invoke();
            }
        }

        /// <summary>
        /// Fires after <see cref="MasterVolume"/> changes.  Subscribed to by
        /// <see cref="WorkingSpeakerAudio"/> so every active speaker rescales
        /// its AudioSource on the same frame as the theatre screen.
        /// </summary>
        public static event Action MasterVolumeChanged;

        /// <summary>The screen GameObject, or null if not yet spawned.</summary>
        public static GameObject Screen { get; private set; }

        /// <summary>The renderer on <see cref="Screen"/>, or null.</summary>
        public static Renderer ScreenRenderer { get; private set; }

        /// <summary>True once the screen GameObject has been found and wired up.</summary>
        public static bool IsAvailable => Screen != null;

        /// <summary>
        /// World-space centre of the screen surface — the renderer-bounds
        /// centre when a renderer is wired (the point a viewer's eye lands
        /// on), else the screen GameObject's position.  Returns false when
        /// the screen hasn't spawned yet.  Shared by the theatre F2 prompt
        /// (proximity anchor) and <see cref="TheatreAutoLook"/> (look target).
        /// </summary>
        public static bool TryGetScreenCenter(out Vector3 center)
        {
            center = Vector3.zero;
            if (Screen == null) return false;
            if (ScreenRenderer != null)
            {
                // Unity overrides == for destroyed objects; bounds access on a
                // torn-down renderer throws — fall back to the transform.
                try { center = ScreenRenderer.bounds.center; return true; }
                catch { /* renderer destroyed mid-frame */ }
            }
            center = Screen.transform.position;
            return true;
        }

        /// <summary>True while another mod holds an exclusive claim.</summary>
        public static bool IsClaimed => CurrentOwner != null;

        /// <summary>Identifier passed to <see cref="TryClaim"/> by whoever currently owns the screen.</summary>
        public static string CurrentOwner { get; private set; }

        /// <summary>
        /// Current playback time of the main VideoPlayer in seconds, or
        /// -1 if the player hasn't prepared yet (or has been torn down).
        /// Used by <see cref="WorkingSpeakerAudio"/> to drift-correct
        /// each speaker's own VideoPlayer against the main screen so
        /// every audio source in the theatre area stays in sync.
        /// </summary>
        public static double CurrentPlayerTime
        {
            get
            {
                if (_player == null) return -1.0;
                try { return _player.isPrepared ? _player.time : -1.0; }
                catch { return -1.0; }
            }
        }

        /// <summary>Length of the showcase video in seconds, or 0 if not yet known.</summary>
        public static double CurrentPlayerLength
        {
            get
            {
                if (_player == null) return 0.0;
                try { return _player.isPrepared ? _player.length : 0.0; }
                catch { return 0.0; }
            }
        }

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
            // SetupVideoPlayer's inline loop will re-run PrepareMaterial across
            // every renderer so the material reset is folded into the rebuild.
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
            else
            {
                // Fast path: components survived but the claimant may have
                // mutated material state (commonly a Y-flip in _BaseMap_ST
                // for top-down WebView frames).  Reset every screen-subtree
                // material so the showcase video doesn't come back
                // upside-down on the next Play.
                try { ResetScreenMaterials(); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP/Theatre] ResetScreenMaterials on release failed: " + ex.Message);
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

        // Server-driven sync state.  The server tells us "the showcase
        // video should be at X seconds right now (from my perspective at
        // the moment I sent this)".  We seek the local VideoPlayer to
        // that position on prepare (so a late joiner doesn't restart
        // from zero) and re-seek if a new sync reveals drift > the
        // tolerance below.  Without this, every client plays the same
        // file but at independent timestamps, so two players standing
        // in the theatre area see different frames.
        //
        // Tolerance picked above one-frame jitter (a 30 fps video stalls
        // ≈33 ms; loop wrap timing varies more) but small enough to
        // catch real drift.  Re-seeking too often produces visible
        // hitches.
        private const float SYNC_DRIFT_TOLERANCE_SEC = 0.75f;

        private static bool  _haveSync;
        private static float _lastSyncElapsed;      // server elapsed at message send
        private static float _lastSyncReceivedAt;   // local Time.realtimeSinceStartup at receive
        private static bool  _syncAppliedOnPrepare; // gate so we only seek once per Prepare cycle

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
            MasterVolumeChanged = null;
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
            _audio.volume = AUDIO_VOLUME * _masterVolume;
            _audio.pitch = 1f;
            _audio.loop = false;  // VideoPlayer owns the loop
            _audio.clip = null;

            _player.audioOutputMode = VideoAudioOutputMode.AudioSource;
            // Explicit audio-track setup.  Per Unity docs,
            // controlledAudioTrackCount must be >0 for the VideoPlayer to
            // own audio routing, and EnableAudioTrack(0, true) must be
            // called BEFORE Play() or the track stays muted.
            _player.controlledAudioTrackCount = 1;
            _player.EnableAudioTrack(0, true);
            _player.SetTargetAudioSource(0, _audio);
            _player.SetDirectAudioMute(0, false);
            _player.SetDirectAudioVolume(0, 1f);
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

            // Fresh prepare cycle — re-arm the one-shot seek so the
            // latest sync (if any) gets applied before Play().
            _syncAppliedOnPrepare = false;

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
            // Late joiners get the in-progress timestamp from the
            // server so two players in the theatre see the same frame.
            // Skip if no sync has arrived yet (e.g. offline / vanilla
            // server / pre-handshake) — play from the start, matching
            // pre-sync behaviour.
            TrySeekToSync(source, isFreshPrepare: true);
            source.Play();
        }

        // ── Server-driven sync (used on dedicated servers) ─────────────

        /// <summary>
        /// Called when the server tells us the showcase video should be
        /// at <paramref name="serverElapsedSec"/> seconds (from the
        /// server's perspective at message send).  We seek the local
        /// VideoPlayer to (elapsed + (now - receivedAt)) % length so
        /// every viewer converges on the same timestamp.
        ///
        /// No-ops while another mod holds an exclusive claim
        /// (<see cref="CurrentOwner"/> != null) — they own the surface.
        /// Safe to call from the network thread: we only mutate fields;
        /// the actual seek happens here only if we're already on the
        /// main thread, otherwise it's deferred to the next
        /// prepareCompleted / Tick.
        /// </summary>
        public static void ApplyServerSync(float serverElapsedSec, float localReceivedAt)
        {
            // Keep the latest sync stored even while a claim is held — the
            // SEEK is what's claim-gated, not the bookkeeping.  Without
            // this, releasing the claim mid-session leaves _haveSync false
            // and the next StartDefaultVideo's prepareCompleted plays from
            // t=0 until the next periodic broadcast (up to ~30s of drift).
            // Detach still clears these via DetachInternal so a long-lived
            // stale sync can't compound across a disconnect.
            _haveSync = true;
            _lastSyncElapsed = serverElapsedSec;
            _lastSyncReceivedAt = localReceivedAt;

            // Skip the live drift-correction seek while another mod owns
            // the surface — they're driving their own content; seeking our
            // (stopped) VideoPlayer is wasted work.
            if (CurrentOwner != null) return;

            // If the player is already prepared and playing, apply
            // immediately when drift exceeds the tolerance.  Skipping
            // the prepare-only gate here means periodic re-syncs keep
            // long-lived sessions aligned even after the initial seek.
            if (_player != null && _player.isPrepared)
                TrySeekToSync(_player, isFreshPrepare: false);
        }

        private static void TrySeekToSync(VideoPlayer source, bool isFreshPrepare)
        {
            if (!_haveSync) return;
            if (source == null) return;
            if (CurrentOwner != null) return;

            double length = source.length;
            if (length <= 0.0) return;  // unprepared / failed open — let the next prepareCompleted try again

            double target = _lastSyncElapsed + (Time.realtimeSinceStartup - _lastSyncReceivedAt);
            // Modulo length, keeping the result in [0, length).
            target %= length;
            if (target < 0.0) target += length;

            if (isFreshPrepare)
            {
                // One-shot seek before the very first Play() of this
                // prepare cycle.  Guard against being called twice in
                // case prepareCompleted fires more than once (Unity
                // occasionally double-raises this).
                if (_syncAppliedOnPrepare) return;
                _syncAppliedOnPrepare = true;
                source.time = target;
                return;
            }

            // Live-drift correction.  Only re-seek if the gap is large
            // enough to be perceptible — small jitter would produce
            // visible micro-stalls if we corrected every tick.  Compare
            // modulo length so a wrap from end → 0 doesn't read as a
            // full-length drift.
            double current = source.time;
            double diff = target - current;
            if (diff >  length / 2.0) diff -= length;
            if (diff < -length / 2.0) diff += length;
            if (Math.Abs(diff) < SYNC_DRIFT_TOLERANCE_SEC) return;

            source.time = target;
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

            // Reset texture tiling/offset to identity.  Claimants that
            // drove the screen with a DX-origin texture (WebsiteMOTD's
            // WebView frames are top-down; Unity samples bottom-up) set
            // _BaseMap_ST = (1, -1, 0, 1) to Y-flip the content.  That
            // vector persists on the material instance after Release —
            // without resetting it here, our showcase video comes back
            // upside-down on the next Play.  Identity tiling matches
            // the mesh UVs the artist authored.
            mat.mainTextureScale  = Vector2.one;
            mat.mainTextureOffset = Vector2.zero;
            if (mat.HasProperty("_BaseMap_ST"))       mat.SetVector("_BaseMap_ST",       new Vector4(1f, 1f, 0f, 0f));
            if (mat.HasProperty("_MainTex_ST"))       mat.SetVector("_MainTex_ST",       new Vector4(1f, 1f, 0f, 0f));
            if (mat.HasProperty("_BaseColorMap_ST"))  mat.SetVector("_BaseColorMap_ST",  new Vector4(1f, 1f, 0f, 0f));
            if (mat.HasProperty("_UnlitColorMap_ST")) mat.SetVector("_UnlitColorMap_ST", new Vector4(1f, 1f, 0f, 0f));
        }

        /// <summary>
        /// Re-run <see cref="PrepareMaterial"/> across every material on
        /// the screen subtree.  Used by <see cref="Release"/> to clear
        /// any state the claimant left on the material (shader swap,
        /// blend, texture tiling — particularly the Y-flip vector that
        /// makes our showcase come back upside-down after a WebsiteMOTD
        /// queue item).  SetupVideoPlayer already does this inline on
        /// the rebuild path, so this only matters when the claimant
        /// left our VideoPlayer / AudioSource intact.
        /// </summary>
        private static void ResetScreenMaterials()
        {
            if (Screen == null) return;
            var allRenderers = Screen.GetComponentsInChildren<Renderer>(true);
            foreach (var r in allRenderers)
            {
                if (r == null) continue;
                Material[] mats = r.materials;
                for (int i = 0; i < mats.Length; i++)
                    PrepareMaterial(mats[i]);
                r.materials = mats;
            }
        }

        private static void ApplyMasterVolumeToScreen()
        {
            if (_audio == null) return;
            try { _audio.volume = AUDIO_VOLUME * _masterVolume; }
            catch (Exception ex) { Debug.LogWarning("[OWP/Theatre] ApplyMasterVolume failed: " + ex.Message); }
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

            // Drop any cached server sync — a re-attach in a fresh
            // session will get a new one from BroadcastTheatreSync on
            // its next interval / Enter chain.  Aging a stale sync
            // across a long disconnect would compound clock drift.
            _haveSync = false;
            _lastSyncElapsed = 0f;
            _lastSyncReceivedAt = 0f;
            _syncAppliedOnPrepare = false;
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
