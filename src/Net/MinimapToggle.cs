using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MyPuckMod.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Reskins the in-game UIMinimap to use the open-world MiniMap.png
    /// instead of the rink texture, and overrides its <c>Bounds</c> so the
    /// vanilla player/puck markers map onto the open-world image.  We do NOT
    /// hide the minimap any more — previous behaviour was to suppress it
    /// entirely, but the user shipped a custom map asset that suits the
    /// mod's playable area better, so we use that instead.
    ///
    /// Vanilla minimap is reused as-is (player chips with team colour /
    /// number / rotation, puck chip, scene-bound lifecycle).  Only the
    /// background <c>VisualElement</c>'s backgroundImage and the
    /// <c>UIMinimap.Bounds</c> field are overridden.  Both originals are
    /// snapshotted on first apply so <see cref="Restore"/> puts them back
    /// when the mod deactivates.
    ///
    /// <see cref="Reapply"/> is called on every scene transition — each
    /// scene spawns a fresh UIMinimap so the cached references die with
    /// the old scene; the next Apply finds the new one and re-skins it.
    ///
    /// Bounds are user-configurable via <see cref="SetBoundsAndSave"/>
    /// (driven by the <c>/owp_map_bounds</c> chat command) and persisted to
    /// the keybind JSON.  Defaults are in <see cref="OWPKeybindConfig"/>.
    /// </summary>
    public static class MinimapToggle
    {
        private static bool _active;

        // Cached references — Unity-null on scene reload, so the next
        // Apply() re-finds and re-skins.
        private static UIMinimap _cachedMinimap;
        private static VisualElement _cachedBackgroundVE;
        private static VisualElement _cachedForegroundVE; // vanilla rink lines/circles overlay
        private static VisualElement _cachedMinimapVE; // the outer "Minimap" element
        private static VisualElement _cachedContentVE; // host of player + puck marker chips

        // Note: chip scaling is now done via style.scale on each chip's
        // TemplateContainer (the direct child of Content), driven by
        // OWPKeybindConfig.MinimapChipScale.  Setting width/height on the
        // wrapper didn't propagate to the inner Player/Body visual
        // elements (their USS uses specific selectors that won the
        // cascade), so we fell back to a transform-scale approach.
        // Snapshot of the pre-override state for clean restore on Disable.
        // Captured the first time we touch the live minimap; cleared on
        // Restore.  StyleBackground is a struct so the snapshot survives
        // even after we overwrite the VisualElement's style.  We also
        // snapshot the Foreground (vanilla rink lines/circles overlay)
        // and outer Minimap backgrounds because Apply clears / overwrites
        // both — Restore must put them back when the mod deactivates.
        // The height snapshot covers the square-aspect override; without
        // it the next mod-restore would leave the container square instead
        // of restoring the portrait rink shape.
        private static StyleBackground _origBackground;
        private static StyleBackground _origForeground;
        private static StyleBackground _origMinimap;
        private static StyleLength _origHeight;
        private static StyleEnum<ScaleMode> _origScaleMode;
        private static Bounds _origBounds;
        private static bool _haveSnapshot;
        private static bool _hookedSquareGeom;

        // ── Minimap parameters ──────────────────────────────────────────
        // ANCHOR_*/SIZE_* define the marker Bounds (see BuildBounds).  They
        // are the shipped, validated values; the runtime /owp_mapcal tool
        // (SetCalibrationPoint) can override them via _calBounds while a dev
        // re-solves the map, after which the solved numbers are baked back
        // in here.  A geometry-derived approach was tried and abandoned —
        // see the [[minimap-precision]] notes / git history.
        //
        //   AnchorX / AnchorZ — where on MiniMap.png the world spawn
        //     (world origin, 0,0,0) appears.  Read off the marked PNG.
        //   SizeX / SizeZ     — how many world-metres the image covers
        //     along each axis.  Solved via the 2-point calibration tool.
        //   PuckChipScale     — uniform style.scale on the puck chip wrapper
        //     (preserves the template's centring — see the postfix).
        //   PlayerChipScale   — uniform scale applied to player chip
        //     wrapper (preserves inner number/arrow detail).
        private const float ANCHOR_X = 0.53f;
        private const float ANCHOR_Z = 0.37f;
        private const float SIZE_X = 550f;
        private const float SIZE_Z = 550f;
        // Puck chip is now sized via style.scale (like the player chip),
        // NOT by writing width/height across the subtree.  Resizing the
        // subtree broke the vanilla centering offset (the dot is anchored
        // so its CENTRE lands on the translate point via px-based margins),
        // which made the puck dot sit up-and-left of its true position.
        // Scaling preserves that centering, so the puck aligns with the
        // player chips.  Tune size here.
        private const float PUCK_CHIP_SCALE = 0.5f;
        private const float PLAYER_CHIP_SCALE = 0.75f;
        // Cached callback ref so ApplyRestore can UnregisterCallback when the
        // mod deactivates — without this the closure outlives the mod's
        // active window and stays bound to the live VE.
        private static EventCallback<GeometryChangedEvent> _squareGeomCb;

        // Lazy-loaded custom textures.  Cached for the lifetime of the
        // mod load (HideAndDontSave so scene reloads don't destroy them).
        //   _outlineTexture → outline.png   (bottom layer, on outer Minimap VE)
        //   _customTexture  → MiniMap.png   (middle layer, on Background VE —
        //       vanilla's MinimapBackgroundOpacity slider auto-controls this
        //       because Puck's SetBackgroundOpacity targets the same VE)
        //   _poiTexture     → poi_overlay.png (top layer, on Foreground VE,
        //       gated by OWPKeybindConfig.ShowPoiOverlay via display None/Flex)
        private static Texture2D _customTexture;
        private static Texture2D _outlineTexture;
        private static Texture2D _poiTexture;

        // League Races 2-4 swap the outline layer for a per-race map
        // (assets/LR Minimaps/Race N.png).  Falls back to outline.png when a
        // race map is missing.  Each race is tried once per session.
        private static readonly Dictionary<int, Texture2D> _raceOutlineTextures = new Dictionary<int, Texture2D>();
        private static readonly HashSet<int> _raceOutlineLoadAttempts = new HashSet<int>();
        private static int _activeLeagueRace;

        // ── Calibrated bounds (2-point solve) ───────────────────────────
        // The vanilla marker transform (decompiled UIMinimap.Update) is a
        // pure per-axis affine map:
        //   fracFromLeft = 0.5 - (worldX + center.x) / size.x   (X mirrored)
        //   fracFromTop  = 0.5 + (worldZ + center.z) / size.z   (Z direct)
        // so size.x and size.z are INDEPENDENT.  Geometry-derived bounds
        // proved unreliable (the platform prefab carries oversized scenery
        // renderers, and even the clean roots overshoot the hand-traced
        // silhouette).  Instead we solve the four constants from two
        // landmark points the dev marks in-game: each pairs the player's
        // live world (x,z) with the pixel that landmark sits on in
        // MiniMap.png.  When set, _calBounds overrides the legacy fallback
        // constants.  Runtime-only (a dev calibration tool) — the solved
        // numbers are logged so they can be baked in as the shipped values.
        private static Bounds? _calBounds;
        private static bool _calPoint1Set;
        private static Vector2 _calWorld1; // (worldX, worldZ)
        private static Vector2 _calFrac1;  // (fracX from left, fracZ from top)

        // Cached delegate for EventManager subscription so Disable can
        // unsubscribe without re-allocating a new closure.
        private static Action<LevelSpawned> _onLevelSpawned;
        private static bool _hookedLevelSpawn;

        public static void Enable()
        {
            // The minimap is purely a client visual.  A headless dedicated
            // server has no UI to skin (and would otherwise load the PNGs and
            // poke UIToolkit elements server-side), so make Enable a no-op
            // there.  Clients connected to that server still run their own
            // Enable and get the skinned minimap normally.
            if (NetworkRoles.IsDedicatedServer) return;
            _active = true;
            HookLevelSpawn();
            HookMinimapScale();
            PatchChipPostfix();
            Apply();
        }

        public static void Restore()
        {
            // Symmetric with Enable — nothing was hooked/patched on a
            // dedicated server, so there is nothing to tear down.
            if (NetworkRoles.IsDedicatedServer) return;
            _active = false;
            UnhookLevelSpawn();
            UnhookMinimapScale();
            UnpatchChipPostfix();
            ApplyRestore();
        }

        public static void Reapply() => Apply();

        /// <summary>
        /// Capture one calibration point.  <paramref name="worldPos"/> is the
        /// player's live world position; (<paramref name="pixelX"/>,
        /// <paramref name="pixelY"/>) is the pixel that same spot occupies on
        /// MiniMap.png (top-left origin, as read in an image editor).  The
        /// first call (index 1) stores the point; the second (index 2) solves
        /// the per-axis affine map, applies it live, and logs the resulting
        /// size/center so they can be baked in.  Returns a chat-feedback line.
        /// </summary>
        public static string SetCalibrationPoint(int index, Vector3 worldPos, float pixelX, float pixelY)
        {
            // Chat commands execute on the SERVER.  On a host that's also the
            // local client, so calibration previews on the caller's own
            // minimap.  On a headless dedicated server there is no local
            // minimap to drive (and the solved bounds would never reach the
            // remote admin's client), so calibration can't work there.
            if (NetworkRoles.IsDedicatedServer)
                return "Minimap calibration only works on a listen-server host — a dedicated "
                       + "server has no local minimap. Calibrate on a host, then ship the values.";

            // Convert pixel → fraction using the actual MiniMap.png size.
            var tex = LoadCustomTexture();
            float w = tex != null ? tex.width : 1080f;
            float h = tex != null ? tex.height : 1080f;
            float fx = pixelX / w;
            float fz = pixelY / h;

            if (index == 1)
            {
                _calWorld1 = new Vector2(worldPos.x, worldPos.z);
                _calFrac1 = new Vector2(fx, fz);
                _calPoint1Set = true;
                Debug.Log("[OWP] Minimap cal P1: world=(" + worldPos.x.ToString("0.0") + ","
                          + worldPos.z.ToString("0.0") + ") px=(" + pixelX.ToString("0") + ","
                          + pixelY.ToString("0") + ") frac=(" + fx.ToString("0.000") + ","
                          + fz.ToString("0.000") + ").");
                return "Cal P1: world(" + worldPos.x.ToString("0.0") + "," + worldPos.z.ToString("0.0")
                       + ") -> px(" + pixelX.ToString("0") + "," + pixelY.ToString("0")
                       + "). Now skate to a FAR-APART landmark 2 and run /owp_mapcal2 <px> <py>.";
            }

            if (!_calPoint1Set)
                return "Set point 1 first: /owp_mapcal1 <px> <py>.";

            // Solve sx,sz,cx,cz from the two points.  Each axis is solved
            // independently and needs spread on BOTH the world and image
            // axis; if a landmark pair is degenerate on one axis we keep the
            // current value for it (from a prior calibration or the fallback)
            // rather than divide by ~0.
            float wx1 = _calWorld1.x, wz1 = _calWorld1.y;
            float fx1 = _calFrac1.x, fz1 = _calFrac1.y;
            float wx2 = worldPos.x, wz2 = worldPos.z;
            float fx2 = fx, fz2 = fz;

            Bounds cur = _calBounds ?? new Bounds(
                new Vector3((0.5f - ANCHOR_X) * SIZE_X, 0f, (ANCHOR_Z - 0.5f) * SIZE_Z),
                new Vector3(SIZE_X, 1f, SIZE_Z));
            float sx = cur.size.x, sz = cur.size.z, cx = cur.center.x, cz = cur.center.z;

            const float eps = 0.01f;
            bool solvedX = false, solvedZ = false;
            if (Mathf.Abs(fx2 - fx1) > eps && Mathf.Abs(wx1 - wx2) > eps)
            {
                sx = (wx1 - wx2) / (fx2 - fx1);
                cx = sx * (0.5f - fx1) - wx1;
                solvedX = true;
            }
            if (Mathf.Abs(fz1 - fz2) > eps && Mathf.Abs(wz1 - wz2) > eps)
            {
                sz = (wz1 - wz2) / (fz1 - fz2);
                cz = sz * (fz1 - 0.5f) - wz1;
                solvedZ = true;
            }

            _calBounds = new Bounds(new Vector3(cx, 0f, cz), new Vector3(sx, 1f, sz));
            _calPoint1Set = false; // consumed
            if (_active) Apply();

            // Separation between the two points — small spread on an axis
            // makes that axis' scale very noise-sensitive (close points →
            // unreliable size).  Logged so a weak calibration is obvious.
            Debug.Log("[OWP] Minimap cal P2: world=(" + wx2.ToString("0.0") + "," + wz2.ToString("0.0")
                      + ") frac=(" + fx2.ToString("0.000") + "," + fz2.ToString("0.000")
                      + ") | P1->P2 worldΔ=(" + Mathf.Abs(wx1 - wx2).ToString("0.0") + ","
                      + Mathf.Abs(wz1 - wz2).ToString("0.0") + ") fracΔ=("
                      + Mathf.Abs(fx2 - fx1).ToString("0.000") + ","
                      + Mathf.Abs(fz2 - fz1).ToString("0.000") + ").");
            Debug.Log("[OWP] Minimap CALIBRATED: SIZE_X=" + sx.ToString("0.00")
                      + " SIZE_Z=" + sz.ToString("0.00")
                      + " CENTER_X=" + cx.ToString("0.00")
                      + " CENTER_Z=" + cz.ToString("0.00")
                      + " (solvedX=" + solvedX + ", solvedZ=" + solvedZ + ").");

            string warn = (!solvedX || !solvedZ)
                ? " (warning: " + (!solvedX ? "X" : "") + (!solvedZ ? "Z" : "")
                  + " axis had no spread — pick landmarks further apart on that axis)"
                : "";
            return "Calibrated. size=(" + sx.ToString("0") + "," + sz.ToString("0")
                   + ") center=(" + cx.ToString("0") + "," + cz.ToString("0") + ")" + warn
                   + ". Numbers logged.";
        }

        /// <summary>Clear the runtime calibration, reverting to fallback constants.</summary>
        public static string ClearCalibration()
        {
            if (NetworkRoles.IsDedicatedServer)
                return "Minimap calibration only works on a listen-server host.";
            _calBounds = null;
            _calPoint1Set = false;
            if (_active) Apply();
            return "Minimap calibration cleared (using fallback bounds).";
        }

        /// <summary>
        /// Push the current <see cref="OWPKeybindConfig.ShowPoiOverlay"/>
        /// value to the live Foreground VE's display style.  Called by Apply
        /// on every scene load and by the settings-panel toggle the moment
        /// the user clicks it (no need to re-Apply the whole minimap).
        /// </summary>
        /// <summary>Show the outline for League Race <paramref name="raceNumber"/> (1-4); 0 restores the normal outline.</summary>
        public static void SetLeagueRaceOutline(int raceNumber)
        {
            _activeLeagueRace = raceNumber >= 1 && raceNumber <= 4 ? raceNumber : 0;
            if (_activeLeagueRace > 0) LoadRaceOutlineTexture(_activeLeagueRace);
            if (_active) Apply();
        }

        public static void ApplyPoiVisibility()
        {
            if (!_active) return;
            if (_cachedForegroundVE == null) return;
            bool show = OWPKeybindManager.Config.ShowPoiOverlay;
            _cachedForegroundVE.style.display = show
                ? new StyleEnum<DisplayStyle>(DisplayStyle.Flex)
                : new StyleEnum<DisplayStyle>(DisplayStyle.None);
        }

        /// <summary>
        /// Push the mod's independent minimap-scale multiplier onto the live
        /// "Minimap" element, composed ON TOP of the base game's Minimap Scale
        /// (<c>SettingsManager.MinimapScale</c>).  The base game scales the same
        /// element via <c>UIMinimap.SetScale</c>; we re-write it as
        /// (baseScale × <see cref="OWPKeybindConfig.MinimapScale"/>) so the two
        /// sliders multiply and stay independent — a mod multiplier of 1 leaves
        /// the vanilla size untouched.  Called by Apply on every scene load, by
        /// the settings-panel slider as the user drags, and after the base game
        /// re-applies its own scale (see <see cref="OnBaseMinimapScaleChanged"/>).
        /// No-op outside the open world.
        /// </summary>
        public static void ApplyMinimapScale()
        {
            if (!_active) return;
            if (_cachedMinimapVE == null) return;
            float baseScale = SettingsManager.MinimapScale;
            if (baseScale <= 0f) baseScale = 1f;
            float s = baseScale * Mathf.Max(0.01f, OWPKeybindManager.Config.MinimapScale);
            _cachedMinimapVE.style.scale = new StyleScale(new Scale(new UnityEngine.Vector2(s, s)));
        }

        // The vanilla UIMinimapController.Event_Everyone_OnLevelSpawned
        // sets `uiMinimap.Bounds = level.Bounds` — which would overwrite
        // our open-world override on every level load.  Subscribe to the
        // same event AFTER the controller and re-apply.  Listener order
        // is registration order, and the vanilla controller registers in
        // Awake (long before mod activate), so our handler runs second.
        private static void HookLevelSpawn()
        {
            if (_hookedLevelSpawn) return;
            try
            {
                if (_onLevelSpawned == null) _onLevelSpawned = OnLevelSpawned;
                EventManager.Subscribe(_onLevelSpawned);
                _hookedLevelSpawn = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] MinimapToggle.HookLevelSpawn failed: " + ex.Message);
            }
        }

        private static void UnhookLevelSpawn()
        {
            if (!_hookedLevelSpawn) return;
            try { EventManager.Unsubscribe(_onLevelSpawned); }
            catch { }
            _hookedLevelSpawn = false;
        }

        // Cached delegate for the base-game minimap-scale event so Disable can
        // unsubscribe without re-allocating a new closure.
        private static Action<MinimapScaleChanged> _onMinimapScaleChanged;
        private static bool _hookedMinimapScale;

        // When the player drags the VANILLA Minimap Scale slider, the base
        // UIMinimapController re-writes the "Minimap" element's scale to the raw
        // SettingsManager.MinimapScale — blowing away our composed value.  Hook
        // the same event AFTER the controller (it registers in Awake, long
        // before mod activate, so our handler runs second) and re-multiply our
        // independent multiplier back on top, keeping the two sliders composed
        // live without waiting for the next scene-load Apply.
        private static void HookMinimapScale()
        {
            if (_hookedMinimapScale) return;
            try
            {
                if (_onMinimapScaleChanged == null) _onMinimapScaleChanged = OnBaseMinimapScaleChanged;
                EventManager.Subscribe(_onMinimapScaleChanged);
                _hookedMinimapScale = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] MinimapToggle.HookMinimapScale failed: " + ex.Message);
            }
        }

        private static void UnhookMinimapScale()
        {
            if (!_hookedMinimapScale) return;
            try { EventManager.Unsubscribe(_onMinimapScaleChanged); }
            catch { }
            _hookedMinimapScale = false;
        }

        private static void OnBaseMinimapScaleChanged(MinimapScaleChanged _) => ApplyMinimapScale();

        private static void OnLevelSpawned(LevelSpawned _)
        {
            // Drop cached references — a new level may have rebuilt the
            // minimap from scratch, so the old VisualElement pointers
            // are stale.  Apply re-finds and re-skins.  Also wipe the
            // logged-state guard so the post-level apply gets a log.
            //
            // _haveSnapshot is NOT reset.  Puck reuses the same UIDocument
            // / UIMinimap VisualElement across scene transitions (the panel
            // root is DontDestroyOnLoad), so a re-Find resolves to the SAME
            // element we patched.  Re-snapshotting here would capture the
            // ALREADY-modified styles (square height, custom bg) as the
            // "original" — then Restore would write our own overrides back
            // as if they were vanilla.  Keep the snapshot mod-load-scoped:
            // captured once on first Apply, released on Restore.
            _cachedMinimap = null;
            _cachedBackgroundVE = null;
            _cachedForegroundVE = null;
            _cachedMinimapVE = null;
            _cachedContentVE = null;
            _hookedSquareGeom = false;
            Apply();
        }

        // Chip rendering is handled in the Harmony postfix at the bottom
        // of this file (UIMinimapUpdatePostfix), which runs after vanilla
        // UIMinimap.Update writes per-frame position + rotation.  Postfix
        // is the right hook point: a 2 Hz Apply loop got fought by the 30
        // Hz vanilla writes (chips would flicker between our values and
        // vanilla's).  The postfix uses reflection to read the private
        // puck / player dictionaries and applies size + rotation per chip.

        // ── Internals ──────────────────────────────────────────────────

        private static void Apply()
        {
            if (!_active) return;
            // Defensive: Reapply() is also called from scene-transition hooks
            // that fire server-side; never touch UI on a headless server.
            if (NetworkRoles.IsDedicatedServer) return;

            if (_cachedMinimap == null)
            {
                _cachedMinimap = UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
                _cachedBackgroundVE = null;
                _haveSnapshot = false;
            }
            var minimap = _cachedMinimap;
            if (minimap == null) return;

            // Locate the background VisualElement.  UIMinimap.Initialize
            // wires View → "MinimapView" → "Minimap" → "Background"; we
            // walk the same tree so the lookup survives any future
            // restructuring of which field holds which element.
            if (_cachedBackgroundVE == null || _cachedMinimapVE == null || _cachedForegroundVE == null
                || _cachedContentVE == null)
            {
                var view = minimap.View;
                if (view == null)
                {
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap.View was null on apply.");
                    return;
                }
                _cachedMinimapVE = view.Q<VisualElement>("Minimap");
                _cachedBackgroundVE = _cachedMinimapVE != null
                    ? _cachedMinimapVE.Q<VisualElement>("Background")
                    : null;
                _cachedForegroundVE = _cachedMinimapVE != null
                    ? _cachedMinimapVE.Q<VisualElement>("Foreground")
                    : null;
                _cachedContentVE = _cachedMinimapVE != null
                    ? _cachedMinimapVE.Q<VisualElement>("Content")
                    : null;
                if (_cachedBackgroundVE == null)
                {
                    Debug.LogWarning("[OWP] MinimapToggle: 'Background' VisualElement not found under MinimapView/Minimap.");
                }
            }

            // Snapshot first-touch state so Restore can put it back.
            if (!_haveSnapshot)
            {
                if (_cachedBackgroundVE != null)
                    _origBackground = new StyleBackground(_cachedBackgroundVE.resolvedStyle.backgroundImage);
                if (_cachedForegroundVE != null)
                    _origForeground = new StyleBackground(_cachedForegroundVE.resolvedStyle.backgroundImage);
                if (_cachedMinimapVE != null)
                {
                    _origMinimap   = new StyleBackground(_cachedMinimapVE.resolvedStyle.backgroundImage);
                    _origHeight    = _cachedMinimapVE.style.height;
#pragma warning disable CS0618
                    _origScaleMode = _cachedMinimapVE.style.unityBackgroundScaleMode;
#pragma warning restore CS0618
                }
                _origBounds = minimap.Bounds;
                _haveSnapshot = true;
            }

            // Force the minimap container to be square.  The vanilla
            // container is portrait-shaped (matches the rink); with our
            // open-world square image inside that, ScaleToFit letterboxes
            // top/bottom and the chip-positioning math (which uses content
            // fractions, not image fractions) lands markers in the letterbox
            // bands.  Locking height to current width removes the letterbox
            // entirely — image fills the container, content fraction ==
            // image fraction, AnchorX/AnchorZ map directly to image pixels.
            //
            // Hooked via GeometryChangedEvent because resolvedStyle.width is
            // 0 on the first Apply (UITK hasn't laid out yet); the callback
            // fires once the engine computes the real width.  One-shot
            // (guarded by _hookedSquareGeom) so we don't stack listeners on
            // every periodic Reapply.
            if (_cachedMinimapVE != null && !_hookedSquareGeom)
            {
                _squareGeomCb = (GeometryChangedEvent _) =>
                {
                    if (_cachedMinimapVE == null) return;
                    float w = _cachedMinimapVE.resolvedStyle.width;
                    if (w > 0f)
                        _cachedMinimapVE.style.height = w;
                };
                _cachedMinimapVE.RegisterCallback(_squareGeomCb);
                _hookedSquareGeom = true;
                // Fire immediately too — if layout's already settled (likely
                // on a scene-load Reapply) the geometry event won't fire
                // again until something changes.
                float wNow = _cachedMinimapVE.resolvedStyle.width;
                if (wNow > 0f) _cachedMinimapVE.style.height = wNow;
            }

            // Apply the custom skin.  Loading the textures lazily here
            // (rather than at Enable()) lets the first scene-load Reapply
            // pick them up even if the files weren't on disk during Enable().
            //
            // Tree dump confirmed the vanilla layering:
            //   Background  → ice texture (under everything)
            //   Foreground  → rink outline + lines + face-off circles
            //   Content     → player / puck markers (keep these)
            // UITK draws parent backgroundImage first, then each child in
            // document order, so the visible Z-order is:
            //   outer Minimap bg → Background → Foreground → Content
            // We exploit that to stack three open-world layers:
            //   • outer Minimap bg  → outline.png            (bottom, always shows)
            //   • Background bg     → MiniMap.png            (middle, slider-controlled)
            //   • Foreground bg     → poi_overlay.png        (top, toggleable)
            // MiniMap.png sits on the Background VE specifically so vanilla's
            // MinimapBackgroundOpacity slider — which calls
            // UIMinimap.SetBackgroundOpacity → background.style.opacity —
            // dims/hides the gray landmasses while leaving the outline
            // visible underneath.  Cranking that slider down reveals the
            // outline alone; cranking it up shows the full landmass fill.
            // POI visibility is gated by ShowPoiOverlay (mod setting) via
            // Foreground.style.display, applied in ApplyPoiVisibility below.
            var tex = LoadCustomTexture();
            var outline = GetActiveOutlineTexture();
            var poi = LoadPoiTexture();
            if (tex != null)
            {
#pragma warning disable CS0618
                if (_cachedBackgroundVE != null)
                {
                    _cachedBackgroundVE.style.backgroundImage = new StyleBackground(tex);
                    _cachedBackgroundVE.style.unityBackgroundScaleMode =
                        new StyleEnum<ScaleMode>(ScaleMode.ScaleToFit);
                }
                if (_cachedForegroundVE != null)
                {
                    if (poi != null)
                    {
                        _cachedForegroundVE.style.backgroundImage = new StyleBackground(poi);
                        _cachedForegroundVE.style.unityBackgroundScaleMode =
                            new StyleEnum<ScaleMode>(ScaleMode.ScaleToFit);
                    }
                    else
                    {
                        _cachedForegroundVE.style.backgroundImage = StyleKeyword.None;
                    }
                }
                if (_cachedMinimapVE != null)
                {
                    if (outline != null)
                    {
                        _cachedMinimapVE.style.backgroundImage = new StyleBackground(outline);
                    }
                    else
                    {
                        // Fallback so the layer still shows the open-world
                        // map even when outline.png is missing — MiniMap.png
                        // on Background still paints the gray landmasses,
                        // but the user gets a visible warning instead of an
                        // empty bottom layer.
                        _cachedMinimapVE.style.backgroundImage = new StyleBackground(tex);
                    }
                    _cachedMinimapVE.style.unityBackgroundScaleMode =
                        new StyleEnum<ScaleMode>(ScaleMode.ScaleToFit);
                }
#pragma warning restore CS0618
            }

            ApplyPoiVisibility();

            // Independent mod zoom, multiplied on top of the vanilla scale.
            ApplyMinimapScale();

            // Marker sizing + puck-rotation cancel now run in the Harmony
            // postfix on UIMinimap.Update (30 Hz, after vanilla writes).

            minimap.Bounds = BuildBounds();

            // Display gating.  Since B1692 UIMinimap is a UIView that owns its
            // own visibility (ShouldBeVisible: UIPhase.Playing + Play / Replay /
            // Spectate, shown and hidden through its transition player), so we
            // no longer force it visible — doing so would leak the map into
            // team/position select.  Keep only the locker-room force-hide,
            // which agrees with vanilla and guards against a stale display
            // value surviving a scene change with our texture override on it.
            if (minimap.View != null && IsInLockerRoomOrMenu())
            {
                if (minimap.View.style.display != DisplayStyle.None)
                    minimap.View.style.display = DisplayStyle.None;
            }
        }

        // Game-controlled minimap visibility mirrors what UIMinimapController
        // does on its OnShowMinimapChanged event.  Wrapped in a try because
        // GlobalStateManager / UIState are game-internal types that have
        // shifted shape across Puck builds; returning "looks like a menu"
        // on any reflection-style failure keeps the unstick path conservative.
        private static bool IsInLockerRoomOrMenu()
        {
            try
            {
                var uiState = GlobalStateManager.UIState;
                return GlobalStateManager.UIPhase == UIPhase.LockerRoom;
            }
            catch
            {
                return true;
            }
        }

        private static void ApplyRestore()
        {
            // Re-resolve the live minimap each time — the cached refs may be
            // pointing to a destroyed VE from a previous scene, or stale
            // from a host migration.  Restore must run against whatever
            // minimap is actually on screen RIGHT NOW.  Falling back to the
            // cached refs keeps the snapshot-restore path working.
            var liveMinimap = UnityEngine.Object.FindFirstObjectByType<UIMinimap>(FindObjectsInactive.Include);
            var minimap = liveMinimap != null ? liveMinimap : _cachedMinimap;
            bool didRestoreSnapshot = false;
            bool resetLive = false;
            try
            {
                if (minimap != null && _haveSnapshot && minimap == _cachedMinimap)
                {
                    // Same minimap instance we patched.  Explicitly RELEASE
                    // every inline override via StyleKeyword.Null so the
                    // vanilla USS cascade re-applies.  Writing the captured
                    // snapshot back didn't work on this Unity build —
                    // backgroundImage stayed pointed at our PNG even after
                    // a "snapshot write" because the captured value-type
                    // representation didn't actually clear the override.
                    // Null is the documented "release the inline override"
                    // keyword and it works for every style property below.
                    //
                    // Held the height-Null change back earlier because
                    // StyleKeyword.Initial collapsed it to 0; Null is the
                    // correct keyword (Initial resets to spec default,
                    // Null clears the inline so USS cascade wins).
                    if (_cachedBackgroundVE != null)
                    {
                        _cachedBackgroundVE.style.backgroundImage = StyleKeyword.Null;
#pragma warning disable CS0618
                        _cachedBackgroundVE.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                    }
                    if (_cachedForegroundVE != null)
                    {
                        _cachedForegroundVE.style.backgroundImage = StyleKeyword.Null;
                        // Release any display override our POI toggle pushed.
                        _cachedForegroundVE.style.display = StyleKeyword.Null;
#pragma warning disable CS0618
                        _cachedForegroundVE.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                    }
                    if (_cachedMinimapVE != null)
                    {
                        _cachedMinimapVE.style.backgroundImage = StyleKeyword.Null;
                        _cachedMinimapVE.style.height = StyleKeyword.Null;
#pragma warning disable CS0618
                        _cachedMinimapVE.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                        // Drop our zoom multiplier and put the pure base-game
                        // scale back (we overwrote the controller's inline value
                        // in ApplyMinimapScale), so the vanilla Minimap Scale is
                        // honored after the mod deactivates.
                        float baseScale = SettingsManager.MinimapScale;
                        if (baseScale <= 0f) baseScale = 1f;
                        _cachedMinimapVE.style.scale =
                            new StyleScale(new Scale(new UnityEngine.Vector2(baseScale, baseScale)));
                    }
                    // Release any display override we wrote during Apply
                    // (Flex when entering Play, None when entering Locker
                    // Room).  Without this, after disconnect the minimap
                    // stays at whatever display we last forced — which
                    // breaks vanilla's own show/hide cycle on the next
                    // server.
                    if (minimap.View != null)
                        minimap.View.style.display = StyleKeyword.Null;
                    minimap.Bounds = _origBounds;
                    didRestoreSnapshot = true;
                }
                else if (minimap != null)
                {
                    // Live minimap exists but it's a NEW instance (scene
                    // transition / host migration / OWP→vanilla swap).
                    // Our cached snapshot wouldn't apply correctly to a
                    // different VE — instead release every inline override
                    // we might have left behind so the vanilla USS / level
                    // controller can re-apply its own values.  Style
                    // keyword Initial drops any inline override.
                    var view = minimap.View;
                    if (view != null)
                    {
                        var miniVE = view.Q<VisualElement>("Minimap");
                        if (miniVE != null)
                        {
                            miniVE.style.backgroundImage = StyleKeyword.Null;
                            miniVE.style.height          = StyleKeyword.Null;
#pragma warning disable CS0618
                            miniVE.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                            var bg = miniVE.Q<VisualElement>("Background");
                            if (bg != null)
                            {
                                bg.style.backgroundImage = StyleKeyword.Null;
#pragma warning disable CS0618
                                bg.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                            }
                            var fg = miniVE.Q<VisualElement>("Foreground");
                            if (fg != null)
                            {
                                fg.style.backgroundImage = StyleKeyword.Null;
                                fg.style.display = StyleKeyword.Null;
#pragma warning disable CS0618
                                fg.style.unityBackgroundScaleMode = StyleKeyword.Null;
#pragma warning restore CS0618
                            }
                        }
                        // Same display-override release as the snapshot path.
                        view.style.display = StyleKeyword.Null;
                    }
                    resetLive = true;
                }

                // Unregister the GeometryChangedEvent callback so the closure
                // doesn't outlive the mod's active window.  Defensive null
                // checks — any of these can be null if Restore fires before
                // a successful Apply completed.
                if (_cachedMinimapVE != null && _squareGeomCb != null)
                {
                    try { _cachedMinimapVE.UnregisterCallback(_squareGeomCb); }
                    catch { }
                }

                // Reset chip styles on any still-spawned chips on the LIVE
                // minimap (not the cached one — those VEs may already be
                // destroyed).  Without this, the per-frame Harmony postfix
                // has stopped firing (we unpatched) but the inline style.
                // width / height / scale / rotate we wrote during Apply
                // persist on the existing chip VEs until they're destroyed.
                ResetChipStylesOnLiveChips(liveMinimap);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] MinimapToggle.ApplyRestore failed: " + ex.Message);
            }

            // Always clear the full set of cached refs + flags — regardless
            // of which branch above ran — so a subsequent Enable starts
            // from a clean slate.  Previously the early-out path only
            // cleared two of the cached VEs, leaving stale pointers.
            _origBackground = default;
            _origForeground = default;
            _origMinimap    = default;
            _origHeight     = default;
            _origScaleMode  = default;
            _origBounds     = default;
            _haveSnapshot       = false;
            _hookedSquareGeom   = false;
            _squareGeomCb       = null;
            _cachedMinimap      = null;
            _cachedBackgroundVE = null;
            _cachedForegroundVE = null;
            _cachedMinimapVE    = null;
            _cachedContentVE    = null;

            Debug.Log("[OWP] MinimapToggle.Restore complete (snapshot=" + didRestoreSnapshot
                      + ", reset-live=" + resetLive
                      + ", liveMinimap=" + (liveMinimap != null ? "found" : "none") + ").");
        }

        // Walk the puck + player dictionaries and reset the inline styles
        // our Harmony postfix wrote during active phase.  Vanilla
        // UIMinimap.Update doesn't reset width/height/scale per frame —
        // it only writes translate + rotate — so chips would otherwise
        // keep the mod's override sizing post-Restore.
        private static void ResetChipStylesOnLiveChips(UIMinimap minimap)
        {
            if (minimap == null) return;
            // Puck chips: the wrapper had style.scale set + rotate zeroed.
            // Release both inline overrides so the USS cascade re-applies.
            if (_puckMapField != null)
            {
                var puckDict = ChipRows(_puckMapField, minimap);
                if (puckDict != null)
                {
                    foreach (var val in puckDict.Values)
                    {
                        if (!(val is VisualElement chip)) continue;
                        chip.style.scale  = StyleKeyword.Null;
                        chip.style.rotate = StyleKeyword.Null;
                    }
                }
            }
            // Player chips: only the wrapper had style.scale set.
            if (_playerMapField != null)
            {
                var playerDict = ChipRows(_playerMapField, minimap);
                if (playerDict != null)
                {
                    foreach (var val in playerDict.Values)
                    {
                        var chip = PlayerChipRoot(val);
                        if (chip == null) continue;
                        chip.style.scale = StyleKeyword.Null;
                    }
                }
            }
        }

        private static Bounds BuildBounds()
        {
            // Preferred: the dev's 2-point calibration (solved in
            // SetCalibrationPoint).  Falls back to the legacy hand-tuned
            // single-anchor constants until a calibration is captured.
            if (_calBounds != null) return _calBounds.Value;

            float lcx = (0.5f - ANCHOR_X) * SIZE_X;
            float lcz = (ANCHOR_Z - 0.5f) * SIZE_Z;
            return new Bounds(
                new Vector3(lcx, 0f, lcz),
                new Vector3(SIZE_X, 1f, SIZE_Z));
        }

        // ── Harmony postfix on UIMinimap.Update ────────────────────────
        // Runs 30× / second after vanilla writes per-frame translate +
        // rotate on each chip.  Responsibilities:
        //   • Puck chips: zero the rotate (so the dot doesn't visibly spin
        //     in place when the puck rotates physically) and force the
        //     subtree to a small square (vanilla USS produces an oval
        //     under our square-aspect container).
        //   • Player chips: apply a uniform style.scale so the vanilla
        //     numbered-arrow visual shrinks proportionally without
        //     collapsing its inner layout.  Rotation is preserved
        //     (vanilla writes the facing-direction arrow there).
        // Both knobs persist to OWPKeybindConfig.  Default puck dot 10 px,
        // default player scale 0.5×.
        private const string HARMONY_ID = "openworldpractice.minimapchip";
        private static Harmony _harmony;
        private static FieldInfo _puckMapField;
        private static FieldInfo _playerMapField;

        private static void PatchChipPostfix()
        {
            if (_harmony != null) return;
            try
            {
                _harmony = new Harmony(HARMONY_ID);
                var update = AccessTools.Method(typeof(UIMinimap), "Update");
                // B1692 replaced the puck/player dictionaries with KeyedElementList
                // rows; older builds' dictionary names kept as a fallback.
                _puckMapField   = AccessTools.Field(typeof(UIMinimap), "puckRows")
                                  ?? AccessTools.Field(typeof(UIMinimap), "puckVisualElementMap");
                _playerMapField = AccessTools.Field(typeof(UIMinimap), "playerRows")
                                  ?? AccessTools.Field(typeof(UIMinimap), "playerBodyVisualElementMap");
                if (_puckMapField == null || _playerMapField == null)
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap puck/player rows not found — chip sizing will be vanilla.");
                if (update == null)
                {
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap.Update not found — chip override disabled.");
                    return;
                }
                var postfix = new HarmonyMethod(typeof(MinimapToggle), nameof(UIMinimapUpdatePostfix));
                var teamTranspiler = new HarmonyMethod(typeof(MinimapToggle), nameof(LocalTeamTranspiler));
                _harmony.Patch(update, postfix: postfix, transpiler: teamTranspiler);
                if (_localTeamCallsRewritten != 1)
                    Debug.LogWarning("[OWP] MinimapToggle: expected 1 UIView.LocalTeam read in UIMinimap.Update, rewrote "
                                     + _localTeamCallsRewritten + " — Red/unassigned players may see a mirrored minimap.");

                // B1692: UIMinimap.Render (run whenever the view is marked dirty —
                // every puck/player/stick spawn, every minimap setting change)
                // re-writes the "Minimap" element's scale to the raw vanilla
                // MinimapScale.  Re-compose our multiplier on top afterwards.
                var render = AccessTools.Method(typeof(UIMinimap), "Render");
                if (render != null)
                    _harmony.Patch(render, postfix: new HarmonyMethod(typeof(MinimapToggle), nameof(UIMinimapRenderPostfix)));
                else
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap.Render not found — the mod's minimap zoom may reset on minimap refreshes.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] MinimapToggle.PatchChipPostfix failed: " + ex.Message);
            }
        }

        private static void UnpatchChipPostfix()
        {
            if (_harmony == null) return;
            try { _harmony.UnpatchSelf(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] MinimapToggle.UnpatchChipPostfix failed: " + ex.Message); }
            _harmony = null;
        }

        // The chip collections have changed shape across builds; read them all
        // through the non-generic IDictionary view:
        //   pre-b1117 : Dictionary<_, VisualElement>
        //   b1117     : Dictionary<PlayerBody, (VisualElement Root, VisualElement Body)>
        //   B1692     : KeyedElementList<Puck> / KeyedElementList<PlayerBody, PlayerRow>,
        //               whose Rows property is backed by a Dictionary<TKey, TRow>.
        private static IDictionary ChipRows(FieldInfo field, UIMinimap minimap)
        {
            if (field == null || minimap == null) return null;
            object holder = field.GetValue(minimap);
            if (holder == null) return null;
            if (holder is IDictionary direct) return direct;
            var rowsProp = holder.GetType().GetProperty("Rows", BindingFlags.Public | BindingFlags.Instance);
            return rowsProp?.GetValue(holder) as IDictionary;
        }

        // B1692's PlayerRow is a private record struct (Root, Body, PlayerElement,
        // NumberLabel); Root is the wrapper we scale.
        private static PropertyInfo _playerRowRootProp;

        private static VisualElement PlayerChipRoot(object val)
        {
            if (val == null) return null;
            if (val is VisualElement ve) return ve;                                        // pre-b1117
            if (val is System.ValueTuple<VisualElement, VisualElement> t) return t.Item1;  // b1117 (Root, Body)
            var type = val.GetType();
            if (_playerRowRootProp == null || _playerRowRootProp.DeclaringType != type)
                _playerRowRootProp = type.GetProperty("Root", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return _playerRowRootProp?.GetValue(val) as VisualElement;                     // B1692 PlayerRow
        }

        // B1692's UIMinimap.Update reads UIView.LocalTeam once per tick and, for
        // anything but Blue (Red, or None before team select), negates every
        // world position and adds 180° to every heading: vanilla's "your end at
        // the bottom" view.  Against our fixed open-world image that mirrors
        // every dot through the origin.  Before B1692 we pinned
        // UIMinimap.Team = Blue; that field is gone, so swap the read instead.
        private static int _localTeamCallsRewritten;

        // ReSharper disable once UnusedMember.Global
        public static IEnumerable<CodeInstruction> LocalTeamTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(UIView), "LocalTeam");
            var replacement = AccessTools.Method(typeof(MinimapToggle), nameof(MinimapLocalTeam));
            _localTeamCallsRewritten = 0;
            foreach (var ins in instructions)
            {
                if (getter != null && ins.Calls(getter))
                {
                    // Static no-arg getter → static no-arg method: same stack shape,
                    // and mutating in place keeps any labels/blocks on the instruction.
                    ins.opcode = System.Reflection.Emit.OpCodes.Call;
                    ins.operand = replacement;
                    _localTeamCallsRewritten++;
                }
                yield return ins;
            }
        }

        public static PlayerTeam MinimapLocalTeam()
        {
            if (_active) return PlayerTeam.Blue;
            var local = PlayerRegistry.LocalPlayer;
            return local ? local.Team : PlayerTeam.None;
        }

        // ReSharper disable once UnusedMember.Global
        public static void UIMinimapRenderPostfix()
        {
            if (!_active) return;
            ApplyMinimapScale();
        }

        // ReSharper disable once UnusedMember.Global
        public static void UIMinimapUpdatePostfix(UIMinimap __instance)
        {
            if (!_active) return;

            // Puck chips → kill rotate + uniform style.scale on the wrapper.
            // Same mechanism as the player chip: scaling keeps the template's
            // internal centering intact (so the dot stays anchored on its
            // translate point) while shrinking the visual.  Writing
            // width/height across the subtree (the old approach) broke that
            // centering and pushed the dot up-and-left.
            if (_puckMapField != null)
            {
                var puckDict = ChipRows(_puckMapField, __instance);
                if (puckDict != null)
                {
                    foreach (var val in puckDict.Values)
                    {
                        if (!(val is VisualElement chip)) continue;
                        chip.style.rotate = new Rotate(0f);
                        chip.style.scale = new StyleScale(new Scale(new Vector2(PUCK_CHIP_SCALE, PUCK_CHIP_SCALE)));
                    }
                }
            }

            // Player chips → style.scale on the wrapper.  Preserves inner
            // detail (number label, arrow direction) while shrinking the
            // overall visual.  Rotation NOT touched — vanilla writes the
            // facing-direction arrow rotation onto an inner element and
            // that's exactly what we want to see.
            if (_playerMapField != null)
            {
                var playerDict = ChipRows(_playerMapField, __instance);
                if (playerDict != null)
                {
                    foreach (var val in playerDict.Values)
                    {
                        var chip = PlayerChipRoot(val);
                        if (chip == null) continue;
                        chip.style.scale = new StyleScale(new Scale(new Vector2(PLAYER_CHIP_SCALE, PLAYER_CHIP_SCALE)));
                    }
                }
            }
        }

        private static Texture2D LoadCustomTexture()
            => LoadAssetTexture("MiniMap.png", "OWP_MinimapImage", ref _customTexture);

        private static Texture2D LoadOutlineTexture()
            => LoadAssetTexture("outline.png", "OWP_MinimapOutline", ref _outlineTexture);

        private static Texture2D GetActiveOutlineTexture()
        {
            if (_activeLeagueRace > 0)
            {
                var race = LoadRaceOutlineTexture(_activeLeagueRace);
                if (race != null) return race;
            }
            return LoadOutlineTexture();
        }

        private static Texture2D LoadRaceOutlineTexture(int raceNumber)
        {
            if (_raceOutlineTextures.TryGetValue(raceNumber, out var cached)) return cached;
            if (!_raceOutlineLoadAttempts.Add(raceNumber)) return null;

            string rel = Path.Combine("LR Minimaps", "Race " + raceNumber + ".png");
            string path = ModAssets.ResolvePath(rel);
            if (path == null)
            {
                Debug.LogWarning("[OWP] League Race minimap not found: " + rel + ". Using outline.png.");
                return null;
            }
            try
            {
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = "OWP_LeagueRace" + raceNumber + "MinimapOutline";
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (!tex.LoadImage(File.ReadAllBytes(path)))
                {
                    UnityEngine.Object.Destroy(tex);
                    Debug.LogWarning("[OWP] League Race minimap failed to decode: " + path + ". Using outline.png.");
                    return null;
                }
                _raceOutlineTextures[raceNumber] = tex;
                Debug.Log("[OWP] League Race " + raceNumber + " minimap loaded from " + path
                          + " (" + tex.width + "x" + tex.height + ").");
                return tex;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Loading League Race " + raceNumber + " minimap failed: " + ex.Message);
                return null;
            }
        }

        private static Texture2D LoadPoiTexture()
            => LoadAssetTexture("poi_overlay.png", "OWP_MinimapPoi", ref _poiTexture);

        // Generic loader for PNGs that ship alongside the DLL.  Mirrors the
        // candidate-paths logic from OWPUI.LoadWelcomeTexture so the asset
        // is found whether it sits next to the dll (Steam Plugins folder)
        // or under a Windows/Linux subdir (some packaging tools nest by
        // platform).  Cached via the supplied ref so repeated calls are
        // a single dictionary-style read.
        private static Texture2D LoadAssetTexture(string fileName, string texName, ref Texture2D cache)
        {
            if (cache != null) return cache;

            try
            {
                string p = ModAssets.ResolvePath(fileName);
                if (p == null)
                {
                    Debug.LogWarning("[OWP] " + fileName + " not found in assets/ next to mod DLL.");
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(p);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.name = texName;
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (tex.LoadImage(bytes))
                {
                    cache = tex;
                    Debug.Log("[OWP] " + fileName + " loaded from " + p
                              + " (" + tex.width + "x" + tex.height + ").");
                    return cache;
                }
                UnityEngine.Object.Destroy(tex);
                Debug.LogWarning("[OWP] " + fileName + " found at " + p
                                 + " but Texture2D.LoadImage failed.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] LoadAssetTexture(" + fileName + ") failed: " + ex.Message);
            }
            return null;
        }
    }
}
