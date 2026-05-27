using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Video;

namespace MyPuckMod
{
    /// <summary>
    /// Per-speaker audio driver — each "WorkingSpeakers"-named GameObject in
    /// the open world gets its own copy of this component, which is
    /// essentially a stripped-down <see cref="TheatreVideoScreen"/>:
    ///
    ///   • Spawns a <see cref="VideoPlayer"/> on the speaker GameObject
    ///     that decodes the same <c>open world showcase v1.mp4</c> file
    ///     as the main theatre screen.
    ///   • Pipes the decoded audio into a 3D-spatial <see cref="AudioSource"/>
    ///     at the speaker's world position, so Unity does the spatialisation
    ///     natively — no OnAudioFilterRead relay, no shared buffer, no fight
    ///     with VideoPlayer's audio-routing quirks.
    ///   • <see cref="VideoRenderMode.APIOnly"/> means the decoded frames go
    ///     nowhere visible (no quad write, no camera render).  r_607's
    ///     speaker mesh on the prefab is what the player actually sees.
    ///
    /// Drift across N independent decoders is corrected periodically by
    /// seeking each speaker's player to match the main screen's
    /// <see cref="TheatreVideoScreen.CurrentPlayerTime"/>.  Sample-accurate
    /// alignment isn't necessary for ambient theatre audio — &lt; half a
    /// second of drift is imperceptible spatially.
    ///
    /// MOTD claim: speakers PAUSE while another mod (MOTD) holds the main
    /// screen.  WebView audio can't be piped into Unity's audio graph (no
    /// native capture exports), so leaving speakers playing showcase while
    /// MOTD plays on the main screen produced overlapping audio.  Speakers
    /// subscribe to <see cref="TheatreVideoScreen.ClaimChanged"/> and pause
    /// when claimed / resume + drift-correct when released.
    /// </summary>
    internal class WorkingSpeakerAudio : MonoBehaviour
    {
        private const string DEFAULT_VIDEO_FILENAME = "open world showcase v1.mp4";

        // Half of the main screen's values (volume 0.2, minDist 2.5,
        // maxDist 50) — keeps each speaker localised and well under the
        // main screen's loudness so they read as ambient reinforcement
        // rather than a competing source.
        private const float AUDIO_VOLUME       = 0.1f;
        private const float AUDIO_MIN_DISTANCE = 1.25f;
        private const float AUDIO_MAX_DISTANCE = 25f;

        // Sync runs as a proportional controller on playbackSpeed: small
        // drift gets corrected by speeding up / slowing down the speaker's
        // own decoder a few %, gradually pulling it back into phase with
        // the main screen.  Avoids the audible click that a hard seek
        // produces every time.
        //   • Check every SYNC_INTERVAL_SEC — cheap so it can run often.
        //   • Within ±LOCKED_BAND_SEC of main, hold speed = 1 (don't churn).
        //   • Beyond ±HARD_SEEK_THRESHOLD_SEC, fall back to a hard seek
        //     (startup / post-MOTD-release / catastrophic decoder stall).
        //   • Speed offset capped at ±MAX_SPEED_DEVIATION so the pitch
        //     shift stays well under a semitone (3% ≈ 50 cents).
        private const float SYNC_INTERVAL_SEC      = 0.5f;
        private const float LOCKED_BAND_SEC        = 0.05f;
        private const float HARD_SEEK_THRESHOLD_SEC = 1.5f;
        private const float DRIFT_GAIN             = 0.5f;
        private const float MAX_SPEED_DEVIATION    = 0.03f;

        private VideoPlayer _player;
        private AudioSource _audio;
        private float       _nextSyncAt;
        private bool        _initialPlayQueued;
        // Paused while another mod (MOTD) holds an exclusive claim on the
        // main theatre screen.  Resumed + drift-corrected on Release.
        private bool        _pausedForClaim;
        private bool        _claimSubscribed;
        // After Release we can't safely Play() yet — the main VideoPlayer is
        // mid-Prepare and CurrentPlayerTime is still -1, so DriftCorrect
        // bails and the speaker would otherwise start from its old paused
        // position while the main screen seeks to a fresh sync target.
        // Defer Play until the main player is prepared AND has begun
        // playing (time > 0); a watchdog in Update arms the resume the
        // moment those conditions hold, then hard-seeks to the main time
        // so we line up before the first audio sample escapes.
        private bool        _waitingForMainResume;
        // If the VideoPlayer lost its prepared state (long MOTD claim, GPU
        // teardown, etc.), re-Prepare on resume and let prepareCompleted
        // re-arm playback.  Set when OnClaimChanged sees the player
        // unprepared; cleared by OnVideoPrepared.
        private bool        _rePrepareOnResume;

        // All active drivers in the scene — MOTD reflects in on these
        // positions via WorkingSpeakers.GetSpeakerPositions() so its
        // distance-attenuated WebView volume also rises when the player
        // walks up to a working speaker (MOTD's WebView audio can't be
        // re-routed through Unity AudioSources, so this volume-shaping
        // is the only way to make MOTD feel like it's coming from the
        // speakers).
        private static readonly List<WorkingSpeakerAudio> _activeDrivers = new List<WorkingSpeakerAudio>();

        void OnEnable()
        {
            if (!_activeDrivers.Contains(this)) _activeDrivers.Add(this);
        }

        void OnDisable()
        {
            _activeDrivers.Remove(this);
        }

        /// <summary>
        /// World-space positions of every active <see cref="WorkingSpeakerAudio"/>
        /// in the scene.  Returns an empty array (never null) when no speakers
        /// are attached — keeps callers (notably MOTD's reflected lookup)
        /// branch-free.
        /// </summary>
        public static Vector3[] GetSpeakerPositions()
        {
            if (_activeDrivers.Count == 0) return Array.Empty<Vector3>();
            // Filter out any destroyed entries that haven't run OnDisable
            // yet (Destroy() during a scene teardown can leave dangling
            // refs in the list for a frame).
            int written = 0;
            var buf = new Vector3[_activeDrivers.Count];
            for (int i = 0; i < _activeDrivers.Count; i++)
            {
                var d = _activeDrivers[i];
                if (d == null) continue;
                buf[written++] = d.transform.position;
            }
            if (written == buf.Length) return buf;
            var trimmed = new Vector3[written];
            Array.Copy(buf, trimmed, written);
            return trimmed;
        }

        /// <summary>
        /// One-shot setup called from <see cref="WorkingSpeakers.AttachSpeakerTo"/>.
        /// Strips any prefab-authored AudioSource / VideoPlayer first so we
        /// own all relevant state (mirrors TheatreVideoScreen's defensive
        /// rebuild — stale clip / playback-speed / pitch carried over from
        /// the artist's prefab caused audio to race through on launch).
        /// </summary>
        internal void Setup()
        {
            foreach (var stale in GetComponents<AudioSource>())
            {
                if (stale == null) continue;
                try { stale.Stop(); } catch { }
                Destroy(stale);
            }
            foreach (var stale in GetComponents<VideoPlayer>())
            {
                if (stale == null) continue;
                try { stale.Stop(); } catch { }
                Destroy(stale);
            }

            _audio = gameObject.AddComponent<AudioSource>();
            _audio.playOnAwake    = false;
            _audio.spatialBlend   = 1f;
            _audio.minDistance    = AUDIO_MIN_DISTANCE;
            _audio.maxDistance    = AUDIO_MAX_DISTANCE;
            _audio.rolloffMode    = AudioRolloffMode.Linear;
            _audio.volume         = AUDIO_VOLUME * TheatreVideoScreen.MasterVolume;
            _audio.pitch          = 1f;
            _audio.loop           = false;  // VideoPlayer owns the loop
            _audio.clip           = null;
            _audio.dopplerLevel   = 0f;
            _audio.bypassEffects  = true;

            _player                          = gameObject.AddComponent<VideoPlayer>();
            _player.clip                     = null;
            _player.url                      = "";
            _player.playOnAwake              = false;
            _player.waitForFirstFrame        = true;
            _player.skipOnDrop               = false;
            _player.isLooping                = true;
            _player.playbackSpeed            = 1f;
            _player.source                   = VideoSource.Url;
            // APIOnly: decode samples but don't write to any material /
            // camera.  No visual footprint — the speaker prefab's own
            // mesh is what the player sees.
            _player.renderMode               = VideoRenderMode.APIOnly;
            _player.audioOutputMode          = VideoAudioOutputMode.AudioSource;
            _player.controlledAudioTrackCount = 1;
            _player.EnableAudioTrack(0, true);
            _player.SetTargetAudioSource(0, _audio);
            _player.SetDirectAudioMute(0, false);
            _player.SetDirectAudioVolume(0, 1f);

            string url = ResolveShowcaseUrl();
            if (url == null)
            {
                Debug.LogWarning("[OWP/Speaker] " + gameObject.name + ": showcase video not found next to dll — speaker will stay silent.");
                return;
            }

            _player.errorReceived   -= OnVideoError;
            _player.errorReceived   += OnVideoError;
            _player.prepareCompleted -= OnVideoPrepared;
            _player.prepareCompleted += OnVideoPrepared;
            _player.url = url;
            _player.Prepare();

            // Subscribe AFTER Prepare so a synchronous ClaimChanged during
            // setup can't race against a half-built player.  If MOTD
            // already holds the screen at attach time, mark us paused so
            // OnVideoPrepared doesn't kick off playback.
            TheatreVideoScreen.ClaimChanged -= OnClaimChanged;
            TheatreVideoScreen.ClaimChanged += OnClaimChanged;
            TheatreVideoScreen.MasterVolumeChanged -= OnMasterVolumeChanged;
            TheatreVideoScreen.MasterVolumeChanged += OnMasterVolumeChanged;
            _claimSubscribed = true;
            if (TheatreVideoScreen.IsClaimed) _pausedForClaim = true;
        }

        private void OnMasterVolumeChanged()
        {
            if (_audio == null) return;
            try { _audio.volume = AUDIO_VOLUME * TheatreVideoScreen.MasterVolume; }
            catch (Exception ex) { Debug.LogWarning("[OWP/Speaker] Apply master volume failed: " + ex.Message); }
        }

        void OnDestroy()
        {
            if (_claimSubscribed)
            {
                TheatreVideoScreen.ClaimChanged -= OnClaimChanged;
                TheatreVideoScreen.MasterVolumeChanged -= OnMasterVolumeChanged;
                _claimSubscribed = false;
            }
            if (_player != null)
            {
                try { _player.Stop(); } catch { }
            }
        }

        /// <summary>
        /// Pause the speaker while any other mod holds the main screen.
        /// On release, arm a deferred resume that waits for the main
        /// player to be actually playing before unpausing — Release
        /// fires <see cref="TheatreVideoScreen.ClaimChanged"/> BEFORE
        /// the main VideoPlayer's Prepare completes, so a synchronous
        /// Play() here would start the speaker from its old paused
        /// position while the main screen seeks to a fresh sync target.
        /// </summary>
        private void OnClaimChanged(string newOwner, GameObject _)
        {
            if (!string.IsNullOrEmpty(newOwner))
            {
                _pausedForClaim       = true;
                _waitingForMainResume = false;
                if (_player != null)
                {
                    // Reset speed so the next resume starts neutral — the
                    // proportional controller can then re-establish phase
                    // from a clean baseline.
                    try { _player.playbackSpeed = 1f; } catch { }
                    if (_player.isPlaying) { try { _player.Pause(); } catch { } }
                }
                return;
            }

            _pausedForClaim = false;
            if (_player == null) return;

            // If the VideoPlayer lost its prepared state during the claim
            // (some MOTD implementations destroy/re-create the screen GO
            // and Unity's underlying decoder can drop with it), re-Prepare
            // now and let OnVideoPrepared restart Play once the main
            // player is also live.  Without this branch the speaker would
            // silently stay quiet — that's the "one time the speakers
            // didn't come back" report.
            if (!_player.isPrepared)
            {
                _rePrepareOnResume   = true;
                _waitingForMainResume = true;
                try { _player.Prepare(); }
                catch (Exception ex) { Debug.LogWarning("[OWP/Speaker] Re-Prepare on resume failed: " + ex.Message); }
                return;
            }

            // Defer Play until the watchdog in Update sees the main
            // player actually playing — DriftCorrect needs a real
            // CurrentPlayerTime to seek to, and Release fires before
            // Prepare on the main player completes.
            _waitingForMainResume = true;
        }

        void Update()
        {
            if (_player == null || !_player.isPrepared) return;

            // Kick off the very first Play() once the prepare actually
            // completes — prepareCompleted should handle this, but in
            // rare cases (e.g. a re-prepare across teardown) the event
            // fires before we've subscribed.  This is a belt-and-braces.
            if (_initialPlayQueued && !_pausedForClaim && !_waitingForMainResume)
            {
                _initialPlayQueued = false;
                try { _player.Play(); } catch { }
            }

            // No drift correction while MOTD owns the screen — main
            // VideoPlayer is stopped, so CurrentPlayerTime is -1 anyway.
            if (_pausedForClaim) return;

            // Deferred-resume watchdog.  Set by OnClaimChanged(null);
            // unpauses the speaker once the main VideoPlayer has actually
            // begun playing (time > 0) so we can hard-seek to its
            // timestamp and start in phase instead of from our stale
            // paused position.
            if (_waitingForMainResume)
            {
                double mainTime = TheatreVideoScreen.CurrentPlayerTime;
                if (mainTime > 0.0)
                {
                    _waitingForMainResume = false;
                    DriftCorrect();
                    try { _player.Play(); } catch { _initialPlayQueued = true; }
                }
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextSyncAt) return;
            _nextSyncAt = now + SYNC_INTERVAL_SEC;
            DriftCorrect();
        }

        /// <summary>
        /// Proportional controller that nudges this speaker's playbackSpeed
        /// to chase the main screen's playback head.  Small drift → small
        /// speed offset → gradual catch-up with no audible glitch.  Hard
        /// seek only when drift exceeds <see cref="HARD_SEEK_THRESHOLD_SEC"/>
        /// (startup / post-MOTD recovery).  No-op when the main screen
        /// isn't available — speakers keep their own continuous playback.
        /// </summary>
        private void DriftCorrect()
        {
            double mainTime = TheatreVideoScreen.CurrentPlayerTime;
            if (mainTime < 0) return;

            double length = _player.length;
            if (length <= 0) return;

            double myTime = _player.time;
            double diff   = mainTime - myTime;
            // Wrap drift around the loop boundary so "ahead by 99% of length"
            // reads as "behind by 1%" — without this every loop boundary
            // looks like catastrophic drift.
            if (diff >  length / 2) diff -= length;
            if (diff < -length / 2) diff += length;

            double absDiff = Math.Abs(diff);

            // Catastrophic drift (or startup): hard seek and reset speed.
            if (absDiff > HARD_SEEK_THRESHOLD_SEC)
            {
                try
                {
                    _player.time = mainTime;
                    _player.playbackSpeed = 1f;
                }
                catch (Exception ex) { Debug.LogWarning("[OWP/Speaker] Seek failed: " + ex.Message); }
                return;
            }

            // Inside the locked band — don't churn playbackSpeed.  Holding
            // speed = 1 here means most of the time we're glitch-free with
            // identical pitch.
            if (absDiff < LOCKED_BAND_SEC)
            {
                if (Math.Abs(_player.playbackSpeed - 1f) > 0.0001f)
                {
                    try { _player.playbackSpeed = 1f; } catch { }
                }
                return;
            }

            // Proportional nudge.  diff > 0 → we're behind main → speed
            // up.  Capped at ±MAX_SPEED_DEVIATION so pitch shift stays
            // imperceptible (3% ≈ ~50 cents, well under a semitone).
            float offset = (float)(diff * DRIFT_GAIN);
            if (offset >  MAX_SPEED_DEVIATION) offset =  MAX_SPEED_DEVIATION;
            if (offset < -MAX_SPEED_DEVIATION) offset = -MAX_SPEED_DEVIATION;
            try { _player.playbackSpeed = 1f + offset; } catch { }
        }

        private void OnVideoError(VideoPlayer source, string message)
        {
            Debug.LogError("[OWP/Speaker] " + gameObject.name + " VideoPlayer error: " + message);
        }

        private void OnVideoPrepared(VideoPlayer source)
        {
            // Seek to the main screen's current position before the very
            // first Play() so we start in-sync rather than playing through
            // the intro while the main screen is mid-video.
            DriftCorrect();
            // If MOTD already owned the screen at attach time, stay paused
            // and let OnClaimChanged resume us on release.
            if (_pausedForClaim) return;
            // Post-MOTD re-prepare path: don't auto-Play here — the Update
            // watchdog will fire once the main player is actually playing
            // (so we can hard-seek to match instead of starting at t=0).
            if (_rePrepareOnResume)
            {
                _rePrepareOnResume = false;
                return;
            }
            try { source.Play(); }
            catch { _initialPlayQueued = true; }
        }

        private static string ResolveShowcaseUrl()
        {
            try
            {
                string modPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(modPath)) return null;
                string path = Path.Combine(modPath, DEFAULT_VIDEO_FILENAME);
                if (!File.Exists(path)) return null;
                return new Uri(path).AbsoluteUri;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP/Speaker] ResolveShowcaseUrl failed: " + ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// Walks the open-world spawn hierarchy for any GameObject named
    /// "WorkingSpeakers*" and attaches a <see cref="WorkingSpeakerAudio"/>
    /// driver to each — the audio version of r_607's "the working speakers
    /// are something to project sound from" design.  See the component for
    /// the per-speaker setup.
    ///
    /// Discovery is the same two-pass walk we use for SpeakerRelay
    /// historically:
    ///   1. Walk the dedicated WorkingSpeakers prefab spawn — direct
    ///      children if it's a container, the root itself if it's flat.
    ///   2. Scene-wide <see cref="UnityEngine.Object.FindObjectsByType{T}(FindObjectsInactive, FindObjectsSortMode)"/>
    ///      fallback to catch loose placements parented under other prefabs.
    /// </summary>
    public static class WorkingSpeakers
    {
        private const string SPEAKER_NAME_PREFIX = "WorkingSpeakers";

        /// <summary>
        /// Public reflection entry point — MOTD's TheatreVideoScreenBridge
        /// looks up <c>MyPuckMod.WorkingSpeakers.GetSpeakerPositions</c>, so
        /// the actual implementation on <see cref="WorkingSpeakerAudio"/>
        /// gets surfaced on this class (the one third-party callers know
        /// about).  Returns world-space positions of every active speaker
        /// driver; empty array when none are attached.
        /// </summary>
        public static Vector3[] GetSpeakerPositions()
        {
            return WorkingSpeakerAudio.GetSpeakerPositions();
        }

        public static int AttachAll(GameObject workingSpeakersRoot, params GameObject[] otherRoots)
        {
            int attached     = 0;
            int rootsScanned = 0;

            // Dedicated prefab spawn: container with children → one speaker
            // per child; flat single-speaker prefab → attach to the root.
            if (workingSpeakersRoot != null)
            {
                rootsScanned++;
                int directChildren = workingSpeakersRoot.transform.childCount;
                if (directChildren == 0)
                {
                    if (AttachSpeakerTo(workingSpeakersRoot)) attached++;
                }
                else
                {
                    for (int i = 0; i < directChildren; i++)
                    {
                        var child = workingSpeakersRoot.transform.GetChild(i);
                        if (child != null && AttachSpeakerTo(child.gameObject)) attached++;
                    }
                }
            }

            // Walk additional roots (platforms etc.) for nested speakers
            // by name match.  Same children-or-self logic.
            if (otherRoots != null)
            {
                foreach (var root in otherRoots)
                {
                    if (root == null) continue;
                    rootsScanned++;
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        if (t == null) continue;
                        string n = t.gameObject.name;
                        if (string.IsNullOrEmpty(n)) continue;
                        if (n.IndexOf(SPEAKER_NAME_PREFIX, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        int childCount = t.childCount;
                        if (childCount == 0)
                        {
                            if (AttachSpeakerTo(t.gameObject)) attached++;
                        }
                        else
                        {
                            for (int i = 0; i < childCount; i++)
                            {
                                var child = t.GetChild(i);
                                if (child != null && AttachSpeakerTo(child.gameObject)) attached++;
                            }
                        }
                    }
                }
            }

            // Scene-wide sweep — catches WorkingSpeakers loose anywhere
            // else.  AttachSpeakerTo is idempotent (returns false on a GO
            // that already has WorkingSpeakerAudio), so re-walking ones
            // we already wired is harmless.
            int sceneWideHits = 0;
            try
            {
                var all = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                if (all != null)
                {
                    foreach (var t in all)
                    {
                        if (t == null) continue;
                        string n = t.gameObject.name;
                        if (string.IsNullOrEmpty(n)) continue;
                        if (n.IndexOf(SPEAKER_NAME_PREFIX, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        int childCount = t.childCount;
                        if (childCount == 0)
                        {
                            if (AttachSpeakerTo(t.gameObject)) { attached++; sceneWideHits++; }
                        }
                        else
                        {
                            for (int i = 0; i < childCount; i++)
                            {
                                var child = t.GetChild(i);
                                if (child != null && AttachSpeakerTo(child.gameObject))
                                {
                                    attached++;
                                    sceneWideHits++;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP/Speakers] Scene-wide sweep failed: " + ex.Message);
            }

            Debug.Log("[OWP/Speakers] Scanned " + rootsScanned + " root(s) + scene-wide sweep (+"
                      + sceneWideHits + " loose); attached " + attached + " WorkingSpeakerAudio "
                      + "driver(s) (dedicated root " + (workingSpeakersRoot != null ? "present" : "absent") + ").");
            return attached;
        }

        private static bool AttachSpeakerTo(GameObject obj)
        {
            if (obj == null) return false;
            // Idempotent across re-spawn / late-attach passes.
            if (obj.GetComponent<WorkingSpeakerAudio>() != null) return false;

            var driver = obj.AddComponent<WorkingSpeakerAudio>();
            try { driver.Setup(); }
            catch (Exception ex)
            {
                Debug.LogError("[OWP/Speakers] Setup on '" + obj.name + "' threw: " + ex.Message);
                UnityEngine.Object.Destroy(driver);
                return false;
            }
            return true;
        }
    }
}
