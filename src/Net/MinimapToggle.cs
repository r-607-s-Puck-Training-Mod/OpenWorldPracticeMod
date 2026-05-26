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
        private static PlayerTeam _origTeam;
        private static Bounds _origBounds;
        private static bool _haveSnapshot;
        private static bool _hookedSquareGeom;

        // ── Hardcoded minimap parameters ────────────────────────────────
        // These were previously tunable via /owp_map_* chat commands +
        // OWPKeybindConfig fields, but the values are stable and tied to
        // the shipped MiniMap.png — no benefit to user tuning.  Hardcoded
        // here so they can't drift / be reset accidentally.
        //
        //   AnchorX / AnchorZ — where on MiniMap.png the world spawn
        //     (world origin, 0,0,0) appears.  Read off the marked PNG.
        //   SizeX / SizeZ     — how many world-metres the image covers
        //     along each axis.  Hand-calibrated by walking the platforms.
        //   PuckChipPx        — puck dot pixel size (forced square via
        //     subtree write in the Harmony postfix).
        //   PlayerChipScale   — uniform scale applied to player chip
        //     wrapper (preserves inner number/arrow detail).
        private const float ANCHOR_X = 0.53f;
        private const float ANCHOR_Z = 0.37f;
        private const float SIZE_X = 550f;
        private const float SIZE_Z = 550f;
        private const float PUCK_CHIP_PX = 5f;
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

        // Cached delegate for EventManager subscription so Disable can
        // unsubscribe without re-allocating a new closure.
        private static Action<Dictionary<string, object>> _onLevelSpawned;
        private static bool _hookedLevelSpawn;

        public static void Enable()
        {
            _active = true;
            HookLevelSpawn();
            PatchChipPostfix();
            Apply();
        }

        public static void Restore()
        {
            _active = false;
            UnhookLevelSpawn();
            UnpatchChipPostfix();
            ApplyRestore();
        }

        public static void Reapply() => Apply();

        /// <summary>
        /// Push the current <see cref="OWPKeybindConfig.ShowPoiOverlay"/>
        /// value to the live Foreground VE's display style.  Called by Apply
        /// on every scene load and by the settings-panel toggle the moment
        /// the user clicks it (no need to re-Apply the whole minimap).
        /// </summary>
        public static void ApplyPoiVisibility()
        {
            if (!_active) return;
            if (_cachedForegroundVE == null) return;
            bool show = OWPKeybindManager.Config.ShowPoiOverlay;
            _cachedForegroundVE.style.display = show
                ? new StyleEnum<DisplayStyle>(DisplayStyle.Flex)
                : new StyleEnum<DisplayStyle>(DisplayStyle.None);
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
                EventManager.AddEventListener("Event_Everyone_OnLevelSpawned", _onLevelSpawned);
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
            try { EventManager.RemoveEventListener("Event_Everyone_OnLevelSpawned", _onLevelSpawned); }
            catch { }
            _hookedLevelSpawn = false;
        }

        private static void OnLevelSpawned(Dictionary<string, object> _)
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
                _origTeam   = minimap.Team;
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
            var outline = LoadOutlineTexture();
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

            // Lock the team-flip behaviour: vanilla UIMinimap negates every
            // player / puck world position when the local player is on the
            // Red team so the rink appears "their end at the bottom" — for
            // our open-world image that just produces a mirror-flipped view.
            // Force Team to Blue on every Apply so positions are always
            // interpreted in raw world space regardless of which team the
            // local player joins.
            minimap.Team = PlayerTeam.Blue;

            // Marker sizing + puck-rotation cancel now run in the Harmony
            // postfix on UIMinimap.Update (30 Hz, after vanilla writes).

            minimap.Bounds = BuildBoundsFromConfig();

            // Display gating.  Vanilla's UIMinimapController only flips
            // visibility on Event_OnShowMinimapChanged / OnShowGameUI events
            // and is a no-op in LockerRoom phase — meaning if the minimap
            // was already shown when the player went back to the locker
            // room, vanilla leaves it visible.  Combined with our texture
            // override, this leaks our open-world map onto the locker-room
            // screen.  Mirror what vanilla SHOULD have done: force-show in
            // Play phase, force-hide in LockerRoom / main menu.
            if (minimap.View != null)
            {
                if (IsInLockerRoomOrMenu())
                {
                    if (minimap.View.style.display != DisplayStyle.None)
                        minimap.View.style.display = DisplayStyle.None;
                }
                else if (minimap.View.style.display == DisplayStyle.None)
                {
                    minimap.View.style.display = DisplayStyle.Flex;
                }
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
                return uiState.Phase == UIPhase.LockerRoom;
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
                    }
                    // Release any display override we wrote during Apply
                    // (Flex when entering Play, None when entering Locker
                    // Room).  Without this, after disconnect the minimap
                    // stays at whatever display we last forced — which
                    // breaks vanilla's own show/hide cycle on the next
                    // server.
                    if (minimap.View != null)
                        minimap.View.style.display = StyleKeyword.Null;
                    minimap.Team   = _origTeam;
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
            _origTeam       = default;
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
            // Puck chips: every descendant got width/height set + rotate
            // zeroed.  Reset all back to "use USS / inherited" via the
            // Initial keyword.
            if (_puckMapField != null)
            {
                var puckDict = _puckMapField.GetValue(minimap) as IDictionary;
                if (puckDict != null)
                {
                    foreach (var val in puckDict.Values)
                    {
                        if (val is VisualElement chip) ResetSubtreeStyles(chip);
                    }
                }
            }
            // Player chips: only the wrapper had style.scale set.
            if (_playerMapField != null)
            {
                var playerDict = _playerMapField.GetValue(minimap) as IDictionary;
                if (playerDict != null)
                {
                    foreach (var val in playerDict.Values)
                    {
                        if (!(val is VisualElement chip)) continue;
                        chip.style.scale = StyleKeyword.Null;
                    }
                }
            }
        }

        private static void ResetSubtreeStyles(VisualElement el)
        {
            if (el == null) return;
            // Null releases the inline override → USS cascade re-applies.
            // (Initial would reset to the spec default — for width/height
            // that's "auto" which on some VEs resolves to 0 and collapses
            // the element.  Null is the right keyword here.)
            el.style.width  = StyleKeyword.Null;
            el.style.height = StyleKeyword.Null;
            el.style.rotate = StyleKeyword.Null;
            int n = el.childCount;
            for (int i = 0; i < n; i++)
                ResetSubtreeStyles(el[i]);
        }

        private static Bounds BuildBoundsFromConfig()
        {
            // Auto-anchor world (0, 0) to the ANCHOR_X / ANCHOR_Z image
            // pixel.  The open-world platforms are laid out around world
            // origin in Puck (spawn ≡ world (0, 0)), so the spawn dot is
            // pinned to the marked image pixel regardless of where the
            // player is standing.
            //
            // Vanilla minimap formula:
            //   vector.x = (worldX + bounds.center.x) / bounds.size.x
            // Chip-final formula (center-anchored chip):
            //   final.x = (0.5 - vector.x) * width
            // We want final.x = AnchorX * width when worldX = 0:
            //   AnchorX = 0.5 - vector.x   → vector.x = 0.5 - AnchorX
            //   centre.x = (0.5 - AnchorX) * size.x
            // Same for z (translate.y keeps sign, final.y formula adds:
            //   final.y = (0.5 + vector.y) * height
            //   → vector.y = AnchorZ - 0.5 → centre.z = (AnchorZ - 0.5) * size.z).
            float cx = (0.5f - ANCHOR_X) * SIZE_X;
            float cz = (ANCHOR_Z - 0.5f) * SIZE_Z;
            return new Bounds(
                new Vector3(cx, 0f, cz),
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
                _puckMapField   = AccessTools.Field(typeof(UIMinimap), "puckVisualElementMap");
                _playerMapField = AccessTools.Field(typeof(UIMinimap), "playerBodyVisualElementMap");
                if (update == null)
                {
                    Debug.LogWarning("[OWP] MinimapToggle: UIMinimap.Update not found — chip override disabled.");
                    return;
                }
                var postfix = new HarmonyMethod(typeof(MinimapToggle), nameof(UIMinimapUpdatePostfix));
                _harmony.Patch(update, postfix: postfix);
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

        // ReSharper disable once UnusedMember.Global
        public static void UIMinimapUpdatePostfix(UIMinimap __instance)
        {
            if (!_active) return;

            // Puck chips → kill rotate + force subtree square.  Puck visual
            // is just a dot; ForceSquareSubtree resizes every descendant
            // so percent-based inner sizing can't produce an oval.
            if (_puckMapField != null)
            {
                var puckDict = _puckMapField.GetValue(__instance) as IDictionary;
                if (puckDict != null)
                {
                    foreach (var val in puckDict.Values)
                    {
                        if (!(val is VisualElement chip)) continue;
                        chip.style.rotate = new Rotate(0f);
                        ForceSquareSubtree(chip, PUCK_CHIP_PX);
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
                var playerDict = _playerMapField.GetValue(__instance) as IDictionary;
                if (playerDict != null)
                {
                    foreach (var val in playerDict.Values)
                    {
                        if (!(val is VisualElement chip)) continue;
                        chip.style.scale = new StyleScale(new Scale(new Vector2(PLAYER_CHIP_SCALE, PLAYER_CHIP_SCALE)));
                    }
                }
            }
        }

        // Recursively set explicit width/height on every descendant of
        // the chip wrapper.  Aggressive — fine for puck chips because
        // the puck template is just a dot with no internal layout to
        // preserve; NOT used on player chips for the opposite reason
        // (their number/arrow/body would collapse).
        private static void ForceSquareSubtree(VisualElement el, float px)
        {
            if (el == null) return;
            el.style.width  = px;
            el.style.height = px;
            int n = el.childCount;
            for (int i = 0; i < n; i++)
                ForceSquareSubtree(el[i], px);
        }

        private static Texture2D LoadCustomTexture()
            => LoadAssetTexture("MiniMap.png", "OWP_MinimapImage", ref _customTexture);

        private static Texture2D LoadOutlineTexture()
            => LoadAssetTexture("outline.png", "OWP_MinimapOutline", ref _outlineTexture);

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
                string modPath = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(modPath)) return null;

                string[] candidates =
                {
                    Path.Combine(modPath, fileName),
                    Path.Combine(modPath, "Windows", fileName),
                    Path.Combine(modPath, "Linux",   fileName),
                };

                foreach (var p in candidates)
                {
                    if (!File.Exists(p)) continue;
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
                Debug.LogWarning("[OWP] " + fileName + " not found next to mod DLL.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] LoadAssetTexture(" + fileName + ") failed: " + ex.Message);
            }
            return null;
        }
    }
}
