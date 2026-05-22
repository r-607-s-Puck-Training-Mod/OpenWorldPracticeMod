using System;
using System.Collections.Generic;
using System.IO;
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
        // Logged-state guard so the 2 Hz periodic Reapply doesn't spam the
        // log — only emits when the applied state actually changes.
        private static string _lastLoggedState;
        private static bool _treeDumped;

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
        private static Bounds _origBounds;
        private static bool _haveSnapshot;
        private static bool _hookedSquareGeom;

        // Lazy-loaded custom texture.  Cached for the lifetime of the
        // mod load (HideAndDontSave so scene reloads don't destroy it).
        private static Texture2D _customTexture;

        // Cached delegate for EventManager subscription so Disable can
        // unsubscribe without re-allocating a new closure.
        private static Action<Dictionary<string, object>> _onLevelSpawned;
        private static bool _hookedLevelSpawn;

        public static void Enable()
        {
            _active = true;
            HookLevelSpawn();
            Apply();
        }

        public static void Restore()
        {
            _active = false;
            UnhookLevelSpawn();
            ApplyRestore();
        }

        public static void Reapply() => Apply();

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
            _cachedMinimap = null;
            _cachedBackgroundVE = null;
            _cachedForegroundVE = null;
            _cachedMinimapVE = null;
            _cachedContentVE = null;
            _haveSnapshot = false;
            _lastLoggedState = null;
            _treeDumped = false;
            _hookedSquareGeom = false;
            Apply();
        }

        // Force every chip in Content to a small, fixed visual size.
        // Two-pronged: style.scale (multiplies the whole subtree visually)
        // AND explicit pixel sizes on the wrapper + its first descendant
        // (the "Body" / "Player" element).  Width / height alone didn't
        // propagate (vanilla USS won the cascade for the inner Body), but
        // setting both gives us a known base size that scale can shrink
        // predictably.  Final on-screen size ≈ ChipBasePx * MinimapChipScale.
        //
        // Called on every Apply tick so chips added after Apply (later
        // joins, puck respawns, scene reloads) also get rescaled.
        private const float ChipBasePx = 28f;
        private static void ClampMarkerSizes()
        {
            if (_cachedContentVE == null) return;
            float s = UI.OWPKeybindManager.Config.MinimapChipScale;
            if (s <= 0f) s = 1f; // safety — zero scale would invisibly nuke chips
            int n = _cachedContentVE.childCount;
            for (int i = 0; i < n; i++)
            {
                var chip = _cachedContentVE[i];
                if (chip == null) continue;
                chip.style.width  = ChipBasePx;
                chip.style.height = ChipBasePx;
                chip.style.scale  = new StyleScale(new Scale(new Vector2(s, s)));
                if (chip.childCount > 0)
                {
                    var inner = chip[0];
                    inner.style.width  = ChipBasePx;
                    inner.style.height = ChipBasePx;
                }
            }
        }

        /// <summary>
        /// User-driven bounds update (via <c>/owp_map_bounds</c>): writes the
        /// new values into <see cref="OWPKeybindConfig"/>, persists, and
        /// pushes them onto the live UIMinimap immediately.
        /// </summary>
        public static void SetBoundsAndSave(float centerX, float centerZ, float sizeX, float sizeZ)
        {
            // Reject obviously-broken sizes — a zero or negative size
            // produces a divide-by-zero in WorldPositionToMinimapPosition,
            // which translates every marker to NaN and visually pegs them
            // at the corner.  Snap to a small positive minimum.
            if (sizeX <= 0f) sizeX = 1f;
            if (sizeZ <= 0f) sizeZ = 1f;

            var cfg = OWPKeybindManager.Config;
            cfg.MinimapCenterX = centerX;
            cfg.MinimapCenterZ = centerZ;
            cfg.MinimapSizeX   = sizeX;
            cfg.MinimapSizeZ   = sizeZ;
            OWPKeybindManager.SaveConfig();

            if (_cachedMinimap != null)
                _cachedMinimap.Bounds = BuildBoundsFromConfig();

            Debug.Log("[OWP] Minimap bounds set: center=(" + centerX + ", " + centerZ
                      + ") size=(" + sizeX + ", " + sizeZ + ").");
        }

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

                // One-shot diagnostic: log the full Minimap subtree on the
                // first successful resolve so we can see WHAT elements
                // exist (and which is actually showing the rink texture).
                if (!_treeDumped && _cachedMinimapVE != null)
                {
                    DumpTree(_cachedMinimapVE, 0);
                    _treeDumped = true;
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
                    _origMinimap = new StyleBackground(_cachedMinimapVE.resolvedStyle.backgroundImage);
                    _origHeight = _cachedMinimapVE.style.height;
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
                EventCallback<GeometryChangedEvent> cb = null;
                cb = (GeometryChangedEvent _) =>
                {
                    if (_cachedMinimapVE == null) return;
                    float w = _cachedMinimapVE.resolvedStyle.width;
                    if (w > 0f)
                        _cachedMinimapVE.style.height = w;
                };
                _cachedMinimapVE.RegisterCallback(cb);
                _hookedSquareGeom = true;
                // Fire immediately too — if layout's already settled (likely
                // on a scene-load Reapply) the geometry event won't fire
                // again until something changes.
                float wNow = _cachedMinimapVE.resolvedStyle.width;
                if (wNow > 0f) _cachedMinimapVE.style.height = wNow;
            }

            // Apply the custom skin.  Loading the texture lazily here
            // (rather than at Enable()) lets the first scene-load Reapply
            // pick it up even if the file wasn't on disk during Enable().
            //
            // Tree dump confirmed the vanilla layering:
            //   Background  → ice texture (under everything)
            //   Foreground  → rink outline + lines + face-off circles
            //   Content     → player / puck markers (keep these)
            // We want a clean view of our open-world image with markers on
            // top.  Clear Background's + Foreground's images (Foreground is
            // what was drawing the rink overlay the user asked to remove),
            // and paint our texture on the outer Minimap with ScaleToFit so
            // the square 1080×1080 image isn't stretched into the portrait
            // container.
            var tex = LoadCustomTexture();
            if (tex != null)
            {
#pragma warning disable CS0618
                if (_cachedBackgroundVE != null)
                    _cachedBackgroundVE.style.backgroundImage = StyleKeyword.None;
                if (_cachedForegroundVE != null)
                    _cachedForegroundVE.style.backgroundImage = StyleKeyword.None;
                if (_cachedMinimapVE != null)
                {
                    _cachedMinimapVE.style.backgroundImage = new StyleBackground(tex);
                    _cachedMinimapVE.style.unityBackgroundScaleMode =
                        new StyleEnum<ScaleMode>(ScaleMode.ScaleToFit);
                }
#pragma warning restore CS0618
            }

            // Lock the team-flip behaviour: vanilla UIMinimap negates every
            // player / puck world position when the local player is on the
            // Red team so the rink appears "their end at the bottom" — for
            // our open-world image that just produces a mirror-flipped view.
            // Force Team to Blue on every Apply so positions are always
            // interpreted in raw world space regardless of which team the
            // local player joins.
            minimap.Team = PlayerTeam.Blue;

            // Marker-size override.  Walk Content's children (each chip is
            // a TemplateContainer for a player or puck) and lock their outer
            // wrapper to a fixed pixel size.  Counters the vanilla USS that
            // sizes chips as a % of container — after our square-aspect
            // override the percentages produce oblong / oversized markers.
            ClampMarkerSizes();

            var bounds = BuildBoundsFromConfig();
            minimap.Bounds = bounds;
            string state = (tex != null ? "custom" : "vanilla")
                           + "|" + bounds.center.x + "," + bounds.center.z
                           + "|" + bounds.size.x + "," + bounds.size.z;
            if (state != _lastLoggedState)
            {
                _lastLoggedState = state;
                Debug.Log("[OWP] Minimap applied: bg=" + (tex != null ? "custom" : "vanilla")
                          + ", bounds center=(" + bounds.center.x + "," + bounds.center.z
                          + ") size=(" + bounds.size.x + "," + bounds.size.z + ")");
            }

            // Earlier mod builds patched UIMinimap.Show to suppress the
            // minimap entirely; if the user is upgrading mid-session the
            // previous build may have stuck the view at display:None.
            // Unstick it ONLY when the game would otherwise show it
            // (playing phase) — leave display:None alone in the locker
            // room so we don't fight the game's natural hide there.
            if (minimap.View != null
                && minimap.View.style.display == DisplayStyle.None
                && !IsInLockerRoomOrMenu())
            {
                minimap.View.style.display = DisplayStyle.Flex;
            }
        }

        // One-shot diagnostic: log the full visual tree under the
        // minimap so we can see what elements exist and which one
        // actually holds the rink texture.  Walks children recursively
        // with depth-indent + name + class list + a "hasBg" flag for
        // any element whose resolvedStyle.backgroundImage is non-null.
        private static void DumpTree(VisualElement el, int depth)
        {
            if (el == null) return;
            var bg = el.resolvedStyle.backgroundImage;
            bool hasBg = bg.texture != null || bg.sprite != null || bg.vectorImage != null
                         || bg.renderTexture != null;
            string indent = new string(' ', depth * 2);
            string classes = el.GetClasses() != null
                ? string.Join(".", new List<string>(el.GetClasses()).ToArray())
                : "";
            Debug.Log("[OWP] MinimapTree: " + indent
                      + "<" + (el.GetType().Name) + ">"
                      + " name='" + (el.name ?? "") + "'"
                      + (string.IsNullOrEmpty(classes) ? "" : (" classes=." + classes))
                      + " childCount=" + el.childCount
                      + (hasBg ? " [HAS BG IMAGE]" : ""));
            // Cap depth so a deep template doesn't flood the log.
            if (depth >= 4) return;
            for (int i = 0; i < el.childCount; i++)
                DumpTree(el[i], depth + 1);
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
            var minimap = _cachedMinimap;
            if (minimap == null || !_haveSnapshot)
            {
                _haveSnapshot = false;
                _cachedMinimap = null;
                _cachedBackgroundVE = null;
                return;
            }

            if (_cachedBackgroundVE != null)
                _cachedBackgroundVE.style.backgroundImage = _origBackground;
            if (_cachedForegroundVE != null)
                _cachedForegroundVE.style.backgroundImage = _origForeground;
            if (_cachedMinimapVE != null)
            {
                _cachedMinimapVE.style.backgroundImage = _origMinimap;
                _cachedMinimapVE.style.height = _origHeight;
            }
            minimap.Bounds = _origBounds;

            _haveSnapshot = false;
            _hookedSquareGeom = false;
            _cachedMinimap = null;
            _cachedBackgroundVE = null;
            _cachedForegroundVE = null;
            _cachedMinimapVE = null;
            _cachedContentVE = null;
        }

        private static Bounds BuildBoundsFromConfig()
        {
            var cfg = OWPKeybindManager.Config;
            // Build a Bounds where size is the world-space rectangle the
            // image covers (X / Z; Y is unused for top-down projection).
            // The vanilla minimap formula reads center as an offset added
            // to world position, not a centroid — passing the user-typed
            // centre through directly matches that convention.
            return new Bounds(
                new Vector3(cfg.MinimapCenterX, 0f, cfg.MinimapCenterZ),
                new Vector3(Mathf.Max(1f, cfg.MinimapSizeX), 1f, Mathf.Max(1f, cfg.MinimapSizeZ)));
        }

        private static Texture2D LoadCustomTexture()
        {
            if (_customTexture != null) return _customTexture;

            try
            {
                string modPath = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                if (string.IsNullOrEmpty(modPath)) return null;

                // Mirror the candidate-paths logic from OWPUI.LoadWelcomeTexture
                // so the asset is found whether it sits next to the dll
                // (Steam Plugins folder) or under a Windows/Linux subdir
                // (some packaging tools nest by platform).
                string[] candidates =
                {
                    Path.Combine(modPath, "MiniMap.png"),
                    Path.Combine(modPath, "Windows", "MiniMap.png"),
                    Path.Combine(modPath, "Linux",   "MiniMap.png"),
                };

                foreach (var p in candidates)
                {
                    if (!File.Exists(p)) continue;
                    byte[] bytes = File.ReadAllBytes(p);
                    var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.name = "OWP_MinimapImage";
                    tex.hideFlags = HideFlags.HideAndDontSave;
                    if (tex.LoadImage(bytes))
                    {
                        _customTexture = tex;
                        Debug.Log("[OWP] Minimap texture loaded from " + p
                                  + " (" + tex.width + "x" + tex.height + ").");
                        return _customTexture;
                    }
                    UnityEngine.Object.Destroy(tex);
                    Debug.LogWarning("[OWP] MiniMap.png found at " + p
                                     + " but Texture2D.LoadImage failed.");
                }
                Debug.LogWarning("[OWP] MiniMap.png not found next to mod DLL — vanilla rink texture stays in place.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] LoadCustomTexture failed: " + ex.Message);
            }
            return null;
        }
    }
}
