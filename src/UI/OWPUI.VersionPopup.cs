// OWPUI.VersionPopup.cs — out-of-date Steam Workshop version popup.
//
// Puck loads mod DLLs directly from steamapps\workshop\content\<appid>\<id>\.
// When the Workshop item is updated while the game is running, Windows keeps
// the loaded DLL locked, so Steam can't apply the update until the game closes.
// The player keeps running stale code against changed files, which causes bugs.
// Steam exposes exactly this through SteamUGC.GetItemState's
// k_EItemStateNeedsUpdate flag, set when the subscribed item on the Workshop
// differs from what's installed locally.
//
// Ported from CompetitiveAdjustments (DashFall.VersionPopup.cs).  Like the
// upstream version this is EVENT-DRIVEN, not polled: the popup only appears
// when something requests it — the one-shot post-launch check, joining a server
// running the mod (ModPresence flips active), or the test hook — so it never
// interrupts an ongoing match at a random time.  Effectively client-only: a
// dedicated server has no UIDocument root, so the popup never builds there, and
// a local/dev build (loaded from Plugins, not a Workshop folder) derives id 0
// and never nags.

using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.InputSystem;
using Steamworks;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    public partial class OWPUI
    {
        private const uint PUCK_STEAM_APP_ID = 2994020;
        // Canonical Workshop item for OWP — used for the "Open Workshop" link.
        // The out-of-date check derives the INSTALLED id from the DLL path
        // instead, so a local/dev build (loaded from Plugins) never auto-nags.
        private const ulong OWP_WORKSHOP_FILE_ID = 3675882707UL;

        private bool _modOutOfDate;            // Workshop has a newer version than installed
        private bool _verDismissed;            // user dismissed; don't show again
        private bool _verCheckLoggedSkip;      // logged the "Steam unavailable" reason once
        private bool _verShowRequested;        // a trigger (launch / server join / test) asked to show
        private bool _verStartupChecked;       // ran the one-shot post-launch check
        private float _verStartupCheckAt;      // when the post-launch check is due
        private bool _verWasModActive;         // ModPresence edge tracking for the server-join trigger
        private ulong _verWorkshopId;          // derived published file id (0 = not a workshop install)
        private UITK.VisualElement _verBackdrop;

        /// <summary>
        /// Ticked from <see cref="Update"/> BEFORE the ModPresence gate (so it can
        /// show on the menu / locker room too).  Runs the one-shot post-launch
        /// check, re-checks when the player joins a modded server, and keeps the
        /// popup attached while a show is pending.  Returns true while the modal
        /// is up so the caller blocks underlying input that frame.
        /// </summary>
        private bool TickVersionPopup()
        {
            // "Enabled the mod": one-shot check a few seconds after launch.  Steam
            // needs a moment to settle item state and the UI root needs to come up.
            if (!_verStartupChecked)
            {
                if (_verStartupCheckAt <= 0f) _verStartupCheckAt = Time.unscaledTime + 5f;
                else if (Time.unscaledTime >= _verStartupCheckAt)
                {
                    _verStartupChecked = true;
                    if (CheckOutOfDate()) RequestVersionPopup();
                }
            }

            // "Joined a modded server": ModPresence flipping active is OWP's analog
            // of the upstream feature/config sync arriving.  Re-check then — Steam
            // may have flagged the update after the startup check ran.
            bool modActive = Net.ModPresence.Active;
            if (modActive && !_verWasModActive)
            {
                if (CheckOutOfDate()) RequestVersionPopup();
            }
            _verWasModActive = modActive;

            if (!_verShowRequested || _verDismissed) return false;

            // Only surface the modal in a cursor-unlocked context (menu / locker
            // room / pause) so its buttons are actually clickable and it doesn't
            // dim the screen mid-skate.  Stays pending while the cursor is locked
            // for gameplay and re-appears the next time a menu is up.
            if (Cursor.lockState == CursorLockMode.Locked)
            {
                if (_verBackdrop != null) { _verBackdrop.RemoveFromHierarchy(); _verBackdrop = null; }
                return false;
            }

            var root = ResolveUIRoot();
            if (root == null) return false;

            // ESC dismisses (returns true so the same press doesn't also close the
            // F1 panel underneath).
            if (_verBackdrop != null)
            {
                var kb = Keyboard.current;
                if (kb != null && kb.escapeKey.wasPressedThisFrame)
                {
                    DismissVersionPopup();
                    return true;
                }
            }

            // (Re)build if missing or attached to a stale root that was swapped.
            if (_verBackdrop == null || _verBackdrop.parent != root)
            {
                _verBackdrop?.RemoveFromHierarchy();
                _verBackdrop = null;
                ShowVersionPopup(root);
            }
            return true; // modal up — block underlying input
        }

        /// <summary>
        /// Called when the player joins a server running OWP.  Re-checks Steam and
        /// surfaces the popup if out of date.  (Internally the same trigger fires off
        /// the ModPresence edge in <see cref="TickVersionPopup"/>; kept public for
        /// parity with the upstream hook.)
        /// </summary>
        public void OnJoinedModdedServer()
        {
            if (CheckOutOfDate()) RequestVersionPopup();
        }

        // Flag that a show was requested.  The popup only ever appears as a result
        // of this, so it never interrupts an ongoing match at a random time.
        private void RequestVersionPopup()
        {
            if (!_modOutOfDate || _verDismissed) return;
            _verShowRequested = true;
        }

        // Ask Steam whether the installed Workshop item needs an update.  Sets and
        // returns _modOutOfDate.  Fails silent (returns false) for dev/Plugins
        // builds or if Steam is unavailable, so it can never block play.
        private bool CheckOutOfDate()
        {
            if (_modOutOfDate) return true;
            try
            {
                if (_verWorkshopId == 0) _verWorkshopId = ResolveWorkshopFileId();
                if (_verWorkshopId == 0) return false;       // local/dev install — never nag
                if (!SteamAPI.IsSteamRunning()) return false;

                uint state = SteamUGC.GetItemState(new PublishedFileId_t(_verWorkshopId));
                if ((state & (uint)EItemState.k_EItemStateNeedsUpdate) != 0)
                {
                    _modOutOfDate = true;
                    Debug.LogWarning("[OWP] Workshop item " + _verWorkshopId
                                     + " reports NeedsUpdate; prompting player to update.");
                }
            }
            catch (Exception e)
            {
                if (!_verCheckLoggedSkip)
                {
                    _verCheckLoggedSkip = true;
                    Debug.LogWarning("[OWP] Version check unavailable: " + e.Message);
                }
            }
            return _modOutOfDate;
        }

        private UITK.VisualElement ResolveUIRoot()
        {
            if (_doc != null && _doc.rootVisualElement != null) return _doc.rootVisualElement;
            try
            {
                var uiMgr = FindFirstObjectByType<UIManager>(FindObjectsInactive.Include);
                _doc = uiMgr != null ? uiMgr.UIDocument
                                     : FindFirstObjectByType<UITK.UIDocument>(FindObjectsInactive.Include);
            }
            catch { }
            return _doc != null ? _doc.rootVisualElement : null;
        }

        private void DismissVersionPopup()
        {
            _verDismissed = true;
            _verShowRequested = false;
            _verBackdrop?.RemoveFromHierarchy();
            _verBackdrop = null;
        }

        /// <summary>
        /// Test entry point: force the out-of-date popup to appear immediately,
        /// regardless of the real Steam item state (preview without a pending update).
        /// </summary>
        public void ForceShowVersionPopupForTest()
        {
            if (_verWorkshopId == 0) _verWorkshopId = ResolveWorkshopFileId();
            _modOutOfDate = true;
            _verDismissed = false;
            _verShowRequested = true;
            _verBackdrop?.RemoveFromHierarchy();
            _verBackdrop = null;    // force a fresh build on the next Update tick
        }

        /// <summary>
        /// Parse the published file id out of the running assembly's path,
        /// expecting ...\steamapps\workshop\content\&lt;appid&gt;\&lt;publishedFileId&gt;\...
        /// Returns 0 when the DLL isn't loaded from a Workshop folder (e.g. a
        /// local Plugins dev deploy), so dev builds never auto-nag.
        /// </summary>
        private ulong ResolveWorkshopFileId()
        {
            string loc;
            try { loc = Assembly.GetExecutingAssembly().Location; }
            catch { return 0; }
            if (string.IsNullOrEmpty(loc)) return 0;

            string[] parts = loc.Replace('\\', '/').Split('/');
            for (int i = 0; i + 2 < parts.Length; i++)
            {
                if (string.Equals(parts[i], "content", StringComparison.OrdinalIgnoreCase)
                    && parts[i + 1] == PUCK_STEAM_APP_ID.ToString()
                    && ulong.TryParse(parts[i + 2], out ulong id))
                {
                    return id;
                }
            }
            return 0;
        }

        private void ShowVersionPopup(UITK.VisualElement root)
        {
            if (root == null) return;

            // Modal backdrop: dim the screen and swallow clicks so the game
            // behind is inert.
            _verBackdrop = new UITK.VisualElement { name = "OWP_VersionBackdrop" };
            _verBackdrop.style.position = UITK.Position.Absolute;
            _verBackdrop.style.left = 0; _verBackdrop.style.top = 0;
            _verBackdrop.style.right = 0; _verBackdrop.style.bottom = 0;
            _verBackdrop.style.backgroundColor = new UITK.StyleColor(new Color(0, 0, 0, 0.72f));
            _verBackdrop.style.alignItems = UITK.Align.Center;
            _verBackdrop.style.justifyContent = UITK.Justify.Center;
            _verBackdrop.pickingMode = UITK.PickingMode.Position;
            _verBackdrop.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var accent = new Color32(224, 122, 63, 255);   // warm amber warning accent

            var panel = new UITK.VisualElement();
            panel.style.width = 560;
            panel.style.maxWidth = new UITK.Length(92, UITK.LengthUnit.Percent);
            panel.style.backgroundColor = new UITK.StyleColor(new Color32(38, 38, 40, 255));
            panel.style.flexDirection = UITK.FlexDirection.Column;
            panel.style.paddingLeft = 28; panel.style.paddingRight = 28;
            panel.style.paddingTop = 24; panel.style.paddingBottom = 22;
            panel.style.borderTopLeftRadius = 10; panel.style.borderTopRightRadius = 10;
            panel.style.borderBottomLeftRadius = 10; panel.style.borderBottomRightRadius = 10;
            var edge = new UITK.StyleColor(new Color(1f, 1f, 1f, 0.10f));
            panel.style.borderTopWidth = 3;
            panel.style.borderLeftWidth = 1; panel.style.borderRightWidth = 1; panel.style.borderBottomWidth = 1;
            panel.style.borderTopColor = new UITK.StyleColor(accent);
            panel.style.borderLeftColor = edge; panel.style.borderRightColor = edge; panel.style.borderBottomColor = edge;

            var title = new UITK.Label("MOD OUT OF DATE");
            title.style.fontSize = 32;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.color = new UITK.StyleColor(accent);
            title.style.marginBottom = 14;
            ForceUIFont(title);
            panel.Add(title);

            var body = new UITK.Label(
                "A newer version of Open World Practice Mod is available on the Steam Workshop.\n\n" +
                "Fully close the game so Steam can finish updating the mod, then relaunch. " +
                "Playing on the old build while the Workshop files have already changed can " +
                "cause bugs (physics glitches, desync, crashes).");
            body.style.whiteSpace = UITK.WhiteSpace.Normal;
            body.style.fontSize = 16;
            body.style.color = new UITK.StyleColor(new Color(0.85f, 0.85f, 0.86f));
            body.style.marginBottom = 22;
            ForceUIFont(body);
            panel.Add(body);

            var buttonRow = new UITK.VisualElement();
            buttonRow.style.flexDirection = UITK.FlexDirection.Row;
            buttonRow.style.alignItems = UITK.Align.Center;
            buttonRow.style.justifyContent = UITK.Justify.SpaceBetween;

            var hint = new UITK.Label("Press ESC to dismiss");
            hint.style.fontSize = 13;
            hint.style.color = new UITK.StyleColor(new Color(0.55f, 0.55f, 0.57f));
            ForceUIFont(hint);
            buttonRow.Add(hint);

            var btnContainer = new UITK.VisualElement();
            btnContainer.style.flexDirection = UITK.FlexDirection.Row;
            btnContainer.style.alignItems = UITK.Align.Center;

            var updateBtn = MakeVersionButton("Open Workshop & Quit",
                new Color32(176, 58, 52, 255), new Color32(208, 76, 68, 255));
            updateBtn.clicked += () =>
            {
                try
                {
                    // Open the OWP Workshop item in the Steam client (persists
                    // after the game exits); fall back to the web page if the
                    // steam:// handler is missing.
                    Application.OpenURL("steam://url/CommunityFilePage/" + OWP_WORKSHOP_FILE_ID);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[OWP] Failed to open Workshop page: " + e.Message);
                    try { Application.OpenURL("https://steamcommunity.com/sharedfiles/filedetails/?id=" + OWP_WORKSHOP_FILE_ID); }
                    catch { }
                }
                Application.Quit();
            };

            var dismissBtn = MakeVersionButton("Dismiss",
                new Color32(70, 70, 74, 255), new Color32(96, 96, 100, 255));
            dismissBtn.clicked += () => DismissVersionPopup();

            btnContainer.Add(updateBtn);
            btnContainer.Add(dismissBtn);
            buttonRow.Add(btnContainer);
            panel.Add(buttonRow);

            _verBackdrop.Add(panel);
            root.Add(_verBackdrop);
            _verBackdrop.BringToFront();
        }

        private static UITK.Button MakeVersionButton(string text, Color32 bg, Color32 hover)
        {
            var b = new UITK.Button { text = text };
            b.style.minWidth = 110;
            b.style.marginTop = 0; b.style.marginBottom = 0; b.style.marginRight = 0;
            b.style.marginLeft = 12;
            b.style.paddingLeft = 20; b.style.paddingRight = 20;
            b.style.paddingTop = 10; b.style.paddingBottom = 10;
            b.style.fontSize = 17;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            b.style.color = Color.white;
            b.style.backgroundColor = new UITK.StyleColor(bg);
            b.style.borderTopLeftRadius = 6; b.style.borderTopRightRadius = 6;
            b.style.borderBottomLeftRadius = 6; b.style.borderBottomRightRadius = 6;
            b.style.borderTopWidth = 0; b.style.borderBottomWidth = 0;
            b.style.borderLeftWidth = 0; b.style.borderRightWidth = 0;
            ForceUIFont(b);
            b.RegisterCallback<UITK.MouseEnterEvent>(_ => b.style.backgroundColor = new UITK.StyleColor(hover));
            b.RegisterCallback<UITK.MouseLeaveEvent>(_ => b.style.backgroundColor = new UITK.StyleColor(bg));
            return b;
        }
    }
}
