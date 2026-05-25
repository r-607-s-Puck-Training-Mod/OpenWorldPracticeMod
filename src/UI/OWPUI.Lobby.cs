using System;
using System.Collections.Generic;
using MyPuckMod.Lobby;
using MyPuckMod.Net;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    /// <summary>
    /// Lobby UI partial of <see cref="OWPUI"/>.  Adds:
    ///   - A pull-out side tab anchored to the screen's right edge
    ///     that lists every open activity lobby.  Hosts can invite
    ///     players + launch; non-members can join.  All actions go
    ///     through <see cref="OpenWorldNetworkSync.SendLobbyActionToServer"/>.
    ///   - A top-right "you've been invited" popup that mirrors the
    ///     existing darts-challenge popup but is lobby-kind aware.
    ///
    /// State refreshes from <see cref="OpenWorldNetworkSync.OnLobbySnapshotChanged"/>;
    /// the server broadcasts on every state mutation so the UI never
    /// polls.
    /// </summary>
    public partial class OWPUI
    {
        // ── Side panel + tab ────────────────────────────────────────

        private UITK.VisualElement _lobbyTab;       // collapsed strip on screen edge
        private UITK.Label         _lobbyTabLabel;
        private UITK.VisualElement _lobbyPanel;     // expanded content panel
        private UITK.VisualElement _lobbyList;      // scrollview content host
        private bool               _lobbyPanelExpanded;

        // ── Invite popup (sibling of darts challenge popup) ─────────
        private UITK.VisualElement _lobbyInvitePopup;
        private UITK.Label         _lobbyInviteLabel;
        private LobbyKind          _lobbyInviteKind;

        // ── Invite-picker modal (host clicks INVITE → picks a player) ─
        // Reuses the existing duel-picker overlay (BuildDuelPickerRow
        // etc.) by routing through OpenLobbyInvitePicker.

        private void BuildLobbySideUI(UITK.VisualElement root)
        {
            BuildLobbyInvitePopup(root);
            BuildLobbySidePanel(root);

            // Subscribe to server snapshots — fires every time someone
            // joins / leaves / launches / cancels.  Idempotent
            // subscribe: -= then += so multiple BuildUI calls don't
            // pile up handlers (re-binds happen on scene change).
            OpenWorldNetworkSync.OnLobbySnapshotChanged -= RefreshLobbyUI;
            OpenWorldNetworkSync.OnLobbySnapshotChanged += RefreshLobbyUI;
            RefreshLobbyUI();
        }

        // ─────────────────────────────────────────────────────────────
        // Side panel
        // ─────────────────────────────────────────────────────────────

        // Heights of the tab strip + panel.  Used by
        // UpdateLobbyTranslate to position both via translate from
        // the screen-center anchor the F1 panel itself uses, so the
        // tab + panel stay flush against the F1 menu regardless of
        // any UIDocument PanelScaler.
        private const float LobbyTabHeight = 180f;
        private const float LobbyTabWidth  = 28f;

        private void BuildLobbySidePanel(UITK.VisualElement root)
        {
            // Anchor scheme: both the tab and the expanded panel
            // sit at left=50%/top=50% of the root, then shift to
            // their final position via translate.  This matches the
            // _panel's own positioning (translate(-50%, -50%)) so
            // they stay aligned through any panel-scale transform.
            // UpdateLobbyTranslate computes the correct translate
            // for the current collapsed/expanded state.
            _lobbyTab = new UITK.VisualElement { name = "OWP_LobbyTab" };
            _lobbyTab.style.position = UITK.Position.Absolute;
            _lobbyTab.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyTab.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyTab.style.width  = LobbyTabWidth;
            _lobbyTab.style.height = LobbyTabHeight;
            _lobbyTab.style.paddingTop = 12; _lobbyTab.style.paddingBottom = 12;
            _lobbyTab.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyTab.style.borderTopRightRadius = 10; _lobbyTab.style.borderBottomRightRadius = 10;
            SetBorderColor(_lobbyTab, Accent);
            SetBorderWidth(_lobbyTab, 1f);
            _lobbyTab.style.display = UITK.DisplayStyle.None;
            _lobbyTab.style.alignItems = UITK.Align.Center;
            _lobbyTab.style.justifyContent = UITK.Justify.Center;
            _lobbyTab.pickingMode = UITK.PickingMode.Position;

            _lobbyTabLabel = new UITK.Label("LOBBIES");
            _lobbyTabLabel.style.color = Accent;
            _lobbyTabLabel.style.fontSize = 12;
            _lobbyTabLabel.style.letterSpacing = 4;
            _lobbyTabLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            // Rotate the label so the text reads vertically.
            _lobbyTabLabel.style.rotate = new UITK.StyleRotate(new UITK.Rotate(-90f));
            _lobbyTabLabel.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(_lobbyTabLabel);
            _lobbyTab.Add(_lobbyTabLabel);

            _lobbyTab.RegisterCallback<UITK.PointerUpEvent>(evt =>
            {
                _lobbyPanelExpanded = !_lobbyPanelExpanded;
                if (_lobbyPanel != null)
                    _lobbyPanel.style.display = _lobbyPanelExpanded ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                UpdateLobbyTranslate();
                _lobbyTab.BringToFront();
                _lobbyPanel?.BringToFront();
                evt.StopPropagation();
            });

            root.Add(_lobbyTab);

            // Expanded panel: ~340px wide, sits just right of the tab.
            // Same anchor-and-translate scheme as _lobbyTab so it
            // stays flush against the F1 menu regardless of scaling.
            _lobbyPanel = new UITK.VisualElement { name = "OWP_LobbyPanel" };
            _lobbyPanel.style.position = UITK.Position.Absolute;
            _lobbyPanel.style.left = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyPanel.style.top  = new UITK.Length(50, UITK.LengthUnit.Percent);
            _lobbyPanel.style.width  = LobbyPanelWidth;
            // Compact mode — 1/4 smaller than the F1 panel's height
            // clamps (84% × 0.75 = 63%, 60% × 0.75 = 45%, 78% × 0.75 =
            // 58.5%).  Width drops by the same ratio in LobbyPanelWidth.
            _lobbyPanel.style.height    = new UITK.Length(63, UITK.LengthUnit.Percent);
            _lobbyPanel.style.minHeight = new UITK.Length(45, UITK.LengthUnit.Percent);
            _lobbyPanel.style.maxHeight = new UITK.Length(58.5f, UITK.LengthUnit.Percent);
            _lobbyPanel.style.paddingLeft = 14; _lobbyPanel.style.paddingRight = 14;
            _lobbyPanel.style.paddingTop  = 12; _lobbyPanel.style.paddingBottom = 12;
            _lobbyPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyPanel.style.borderTopRightRadius = 12; _lobbyPanel.style.borderBottomRightRadius = 12;
            SetBorderColor(_lobbyPanel, PanelBorder);
            SetBorderWidth(_lobbyPanel, 1f);
            _lobbyPanel.style.display = UITK.DisplayStyle.None;
            _lobbyPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var hdr = new UITK.Label("ACTIVITY LOBBIES");
            hdr.style.fontSize = 12;
            hdr.style.color = TextDim;
            hdr.style.unityFontStyleAndWeight = FontStyle.Bold;
            hdr.style.letterSpacing = 3;
            hdr.style.marginBottom = 8;
            ForceUIFont(hdr);
            _lobbyPanel.Add(hdr);

            var scroll = new UITK.ScrollView
            {
                verticalScrollerVisibility   = UITK.ScrollerVisibility.Auto,
                horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
            };
            scroll.style.flexGrow = 1;
            _lobbyPanel.Add(scroll);

            _lobbyList = new UITK.VisualElement();
            scroll.Add(_lobbyList);

            // Footer help text — explains the "open" buttons on the
            // Activities tab.  Small, dim.
            var help = new UITK.Label("Open a lobby from the ACTIVITIES tab.");
            help.style.fontSize = 10;
            help.style.color = TextDim;
            help.style.marginTop = 8;
            help.style.whiteSpace = UITK.WhiteSpace.Normal;
            ForceUIFont(help);
            _lobbyPanel.Add(help);

            root.Add(_lobbyPanel);
        }

        /// <summary>
        /// Show/hide the lobby side UI to match the F1 menu visibility.
        /// Called from <see cref="ShowUI"/> / <see cref="HideUI"/>.
        /// </summary>
        internal void SetLobbySideUIVisible(bool visible)
        {
            if (_lobbyTab != null)
                _lobbyTab.style.display = visible ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (!visible && _lobbyPanel != null)
            {
                _lobbyPanel.style.display = UITK.DisplayStyle.None;
                _lobbyPanelExpanded = false;
            }
            if (visible)
            {
                UpdateLobbyTranslate();
                _lobbyTab?.BringToFront();
                _lobbyPanel?.BringToFront();
            }
        }

        /// <summary>
        /// Computes the X/Y translate for both the tab and the
        /// expanded panel.  Both elements are anchored at left=50%,
        /// top=50% of the root (same as the F1 panel itself), so the
        /// translate just shifts them rightwards by half the F1
        /// panel's width — keeping them flush against the F1 menu
        /// without ever needing to read its layout.  Y centring is
        /// done via a percentage translate of the element's own
        /// height (the standard UITK centring trick).
        /// </summary>
        private void UpdateLobbyTranslate()
        {
            // Same clamp the F1 panel uses for its width (see
            // OWPUI.CreateUI).  Mirroring it keeps the lobby UI
            // glued to whatever width _panel resolves to.
            int panelWidth = Mathf.Clamp(Mathf.RoundToInt(Screen.width * 0.58f), 720, 1040);
            float halfW = panelWidth * 0.5f;

            if (_lobbyTab != null)
            {
                float xOffset = _lobbyPanelExpanded ? halfW + LobbyPanelWidth : halfW;
                _lobbyTab.style.translate = new UITK.Translate(
                    xOffset, -LobbyTabHeight * 0.5f, 0f);
            }

            if (_lobbyPanel != null)
            {
                _lobbyPanel.style.translate = new UITK.Translate(
                    halfW,
                    new UITK.Length(-50, UITK.LengthUnit.Percent),
                    0f);
            }
        }

        /// <summary>
        /// Re-render the side panel from the cached lobby snapshot.
        /// Called on snapshot CMM receipt + on side-panel build.
        /// </summary>
        private void RefreshLobbyUI()
        {
            // Keep the ACTIVITIES tab pills in sync first — that runs
            // even when the side panel hasn't been built yet.
            SyncActivityRowsFromLobby();

            if (_lobbyList == null) return;
            _lobbyList.Clear();

            var snaps = OpenWorldNetworkSync.LobbySnapshots;
            int openCount = snaps != null ? snaps.Length : 0;

            if (_lobbyTabLabel != null)
                _lobbyTabLabel.text = openCount > 0 ? ("LOBBY " + openCount) : "LOBBIES";

            if (openCount == 0)
            {
                var empty = new UITK.Label("No lobbies open.");
                empty.style.fontSize = 11;
                empty.style.color = TextMuted;
                empty.style.marginTop = 4; empty.style.marginBottom = 4;
                empty.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
                ForceUIFont(empty);
                _lobbyList.Add(empty);
                return;
            }

            ulong selfId = ResolveLocalClientId();

            for (int i = 0; i < snaps.Length; i++)
            {
                _lobbyList.Add(BuildLobbyRow(snaps[i], selfId));
            }
        }

        private UITK.VisualElement BuildLobbyRow(OpenWorldNetworkSync.LobbySnapshot snap, ulong selfId)
        {
            LobbyKind kind = (LobbyKind)snap.Kind;
            int max = kind.MaxMembers();
            bool selfIsMember = false;
            bool selfIsHost   = snap.HostId == selfId;
            for (int i = 0; i < snap.Members.Length; i++)
            {
                if (snap.Members[i].ClientId == selfId) { selfIsMember = true; break; }
            }

            var card = new UITK.VisualElement();
            card.style.marginBottom = 8;
            card.style.backgroundColor = new UITK.StyleColor(RowBg);
            card.style.paddingLeft = 10; card.style.paddingRight = 10;
            card.style.paddingTop  = 8;  card.style.paddingBottom = 8;
            card.style.borderTopLeftRadius = 8; card.style.borderTopRightRadius = 8;
            card.style.borderBottomLeftRadius = 8; card.style.borderBottomRightRadius = 8;

            // Header: activity name + N/MAX count.
            var headerRow = new UITK.VisualElement();
            headerRow.style.flexDirection = UITK.FlexDirection.Row;
            headerRow.style.alignItems = UITK.Align.Center;
            headerRow.style.marginBottom = 4;

            var title = new UITK.Label(kind.DisplayName().ToUpper());
            title.style.color = TextPrimary;
            title.style.fontSize = 13;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 2;
            title.style.flexGrow = 1;
            ForceUIFont(title);
            headerRow.Add(title);

            var count = new UITK.Label(snap.Members.Length + "/" + max);
            count.style.color = TextDim;
            count.style.fontSize = 11;
            ForceUIFont(count);
            headerRow.Add(count);

            card.Add(headerRow);

            // Member list.  Host highlighted in accent color.
            for (int i = 0; i < snap.Members.Length; i++)
            {
                var m = snap.Members[i];
                bool isHost = m.ClientId == snap.HostId;
                var row = new UITK.VisualElement();
                row.style.flexDirection = UITK.FlexDirection.Row;
                row.style.alignItems = UITK.Align.Center;
                row.style.marginTop = 2;

                var dot = new UITK.Label(isHost ? "★" : "•");
                dot.style.color = isHost ? Accent : TextMuted;
                dot.style.fontSize = 11;
                dot.style.marginRight = 6;
                ForceUIFont(dot);
                row.Add(dot);

                var name = new UITK.Label(string.IsNullOrEmpty(m.Name) ? "Player" : m.Name);
                name.style.color = isHost ? Accent : TextPrimary;
                name.style.fontSize = 11;
                name.style.flexGrow = 1;
                ForceUIFont(name);
                row.Add(name);

                card.Add(row);
            }

            // Empty slot placeholders so the lobby's max capacity is visible.
            for (int i = snap.Members.Length; i < max; i++)
            {
                var empty = new UITK.Label("• (open slot)");
                empty.style.color = TextDim;
                empty.style.fontSize = 11;
                empty.style.marginTop = 2;
                empty.style.marginLeft = 0;
                ForceUIFont(empty);
                card.Add(empty);
            }

            // Action row.
            var actionRow = new UITK.VisualElement();
            actionRow.style.flexDirection = UITK.FlexDirection.Row;
            actionRow.style.marginTop = 6;
            actionRow.style.flexWrap = UITK.Wrap.Wrap;

            if (selfIsHost)
            {
                AddLobbyAction(actionRow, "INVITE", Accent, AccentDim, () => OpenLobbyInvitePicker(kind));
                AddLobbyAction(actionRow, "LAUNCH",
                    snap.Members.Length >= kind.MinMembers() ? Accent : new Color(0.4f, 0.4f, 0.45f, 1f),
                    AccentDim,
                    () =>
                    {
                        SendLobbyAction(4, kind, 0);
                        // Close F1 on launch so the player sees the
                        // countdown / teleport / HUD without the menu
                        // blocking the view.  Side panel goes away too.
                        HideUI();
                    });
                AddLobbyAction(actionRow, "CANCEL",
                    Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                    () => SendLobbyAction(3, kind, 0));
            }
            else if (selfIsMember)
            {
                AddLobbyAction(actionRow, "LEAVE",
                    Danger, new Color(Danger.r * 0.35f, Danger.g * 0.2f, Danger.b * 0.2f, 1f),
                    () => SendLobbyAction(2, kind, 0));
            }
            else if (snap.Members.Length < max)
            {
                AddLobbyAction(actionRow, "JOIN", Accent, AccentDim, () => SendLobbyAction(1, kind, 0));
            }
            else
            {
                var full = new UITK.Label("FULL");
                full.style.color = Danger;
                full.style.fontSize = 11;
                full.style.unityFontStyleAndWeight = FontStyle.Bold;
                full.style.letterSpacing = 2;
                ForceUIFont(full);
                actionRow.Add(full);
            }

            card.Add(actionRow);
            return card;
        }

        private void AddLobbyAction(UITK.VisualElement row, string label,
                                    Color borderColor, Color bg, Action onClick)
        {
            var b = new UITK.Button();
            b.text = label;
            b.style.height = 26;
            // Share the action-row width evenly between the buttons (host
            // gets three: INVITE / LAUNCH / CANCEL) so they fit on one
            // line in the compact pullout instead of wrapping CANCEL to
            // its own row.  flexBasis: 0 lets flexGrow split the row
            // purely by ratio; minWidth: 0 lets buttons shrink past the
            // text's natural size if needed (whiteSpace = NoWrap still
            // keeps the label uncut at typical sizes).
            b.style.flexGrow = 1; b.style.flexShrink = 1;
            b.style.flexBasis = 0;
            b.style.minWidth = 0;
            b.style.marginRight = 4;
            b.style.marginTop = 3;
            b.style.paddingLeft = 4; b.style.paddingRight = 4;
            b.style.paddingTop = 0; b.style.paddingBottom = 0;
            b.style.borderTopLeftRadius = 13; b.style.borderTopRightRadius = 13;
            b.style.borderBottomLeftRadius = 13; b.style.borderBottomRightRadius = 13;
            SetBorderWidth(b, 1f);
            SetBorderColor(b, borderColor);
            b.style.backgroundColor = new UITK.StyleColor(bg);
            b.style.color = TextPrimary;
            b.style.unityFontStyleAndWeight = FontStyle.Bold;
            b.style.fontSize = 10;
            b.style.letterSpacing = 2;
            b.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            b.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            ForceUIFont(b);
            AddButtonFlash(b);
            b.clicked += onClick;
            row.Add(b);
        }

        private void SendLobbyAction(byte op, LobbyKind kind, ulong targetId)
        {
            try { OpenWorldNetworkSync.SendLobbyActionToServer(op, (byte)kind, targetId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Lobby action send failed: " + ex.Message); }
        }

        // ─────────────────────────────────────────────────────────────
        // Invite picker (host clicks INVITE → modal lists eligible players)
        // ─────────────────────────────────────────────────────────────

        private void OpenLobbyInvitePicker(LobbyKind kind)
        {
            // Re-use the existing player-picker modal.  See
            // OWPUI.ShowLobbyInvitePickerModal — it sets the row
            // click handler to dispatch a lobby Invite action.
            ShowLobbyInvitePickerModal(kind);
        }

        // ─────────────────────────────────────────────────────────────
        // Invite popup (server → invited client)
        // ─────────────────────────────────────────────────────────────

        private void BuildLobbyInvitePopup(UITK.VisualElement root)
        {
            _lobbyInvitePopup = new UITK.VisualElement { name = "OWP_LobbyInvitePopup" };
            _lobbyInvitePopup.style.position = UITK.Position.Absolute;
            // Sits below the darts challenge popup (top:16, height ~110)
            // so they can co-exist without overlapping.
            _lobbyInvitePopup.style.top   = 140;
            _lobbyInvitePopup.style.right = 16;
            _lobbyInvitePopup.style.width = 320;
            _lobbyInvitePopup.style.paddingLeft  = 14; _lobbyInvitePopup.style.paddingRight  = 14;
            _lobbyInvitePopup.style.paddingTop   = 12; _lobbyInvitePopup.style.paddingBottom = 12;
            _lobbyInvitePopup.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _lobbyInvitePopup.style.borderTopLeftRadius = 10; _lobbyInvitePopup.style.borderTopRightRadius = 10;
            _lobbyInvitePopup.style.borderBottomLeftRadius = 10; _lobbyInvitePopup.style.borderBottomRightRadius = 10;
            SetBorderColor(_lobbyInvitePopup, Accent);
            SetBorderWidth(_lobbyInvitePopup, 1f);
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.None;
            _lobbyInvitePopup.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var title = new UITK.Label("LOBBY INVITE");
            title.style.fontSize = 11;
            title.style.color = TextDim;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.letterSpacing = 3;
            title.style.marginBottom = 4;
            ForceUIFont(title);
            _lobbyInvitePopup.Add(title);

            _lobbyInviteLabel = new UITK.Label("Someone invited you to a lobby.");
            _lobbyInviteLabel.style.fontSize = 12;
            _lobbyInviteLabel.style.color = TextPrimary;
            _lobbyInviteLabel.style.whiteSpace = UITK.WhiteSpace.Normal;
            _lobbyInviteLabel.style.marginBottom = 8;
            ForceUIFont(_lobbyInviteLabel);
            _lobbyInvitePopup.Add(_lobbyInviteLabel);

            var btnRow = new UITK.VisualElement();
            btnRow.style.flexDirection = UITK.FlexDirection.Row;

            var acceptBtn = MakePopupButton("ACCEPT", Accent, AccentDim);
            acceptBtn.clicked += () =>
            {
                SendLobbyAction(6, _lobbyInviteKind, 0);
                HideLobbyInvitePopup();
            };
            btnRow.Add(acceptBtn);

            var declineBtn = MakePopupButton("DECLINE", Danger,
                new Color(Danger.r * 0.45f, Danger.g * 0.2f, Danger.b * 0.2f, 1f));
            declineBtn.style.marginLeft = 6;
            declineBtn.clicked += () =>
            {
                SendLobbyAction(7, _lobbyInviteKind, 0);
                HideLobbyInvitePopup();
            };
            btnRow.Add(declineBtn);

            _lobbyInvitePopup.Add(btnRow);

            root.Add(_lobbyInvitePopup);
        }

        public void ShowLobbyInvitePopup(LobbyKind kind, string hostName)
        {
            if (_lobbyInvitePopup == null) return;
            _lobbyInviteKind = kind;
            if (_lobbyInviteLabel != null)
            {
                _lobbyInviteLabel.text = (string.IsNullOrEmpty(hostName) ? "Someone" : hostName)
                    + " invited you to " + kind.DisplayName() + ".";
            }
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.Flex;
        }

        public void HideLobbyInvitePopup()
        {
            if (_lobbyInvitePopup == null) return;
            _lobbyInvitePopup.style.display = UITK.DisplayStyle.None;
        }

        // ─────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────

        private static ulong ResolveLocalClientId()
        {
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null) return nm.LocalClientId;
            }
            catch { }
            return ulong.MaxValue;
        }

        // Force the side panel open (called from the ACTIVITIES START
        // click).  Idempotent.
        internal void ExpandLobbyPanel()
        {
            if (_lobbyPanel == null) return;
            _lobbyPanelExpanded = true;
            _lobbyPanel.style.display = UITK.DisplayStyle.Flex;
            UpdateLobbyTranslate();
            _lobbyTab?.BringToFront();
            _lobbyPanel?.BringToFront();
        }

        // Compact pullout — 1/4 smaller than the original 340 px so it
        // takes less of the screen edge without losing readability.
        private const float LobbyPanelWidth = 255f;

        /// <summary>
        /// Legacy hook still wired to <c>_panel</c>'s GeometryChangedEvent
        /// + <see cref="OWPUI.ShowUI"/>.  Now just re-runs translate
        /// math + BringToFront — no layout reading needed, so it works
        /// on the very first frame before Yoga has measured anything.
        /// </summary>
        internal void RepositionLobbyOnPanelGeometry()
        {
            UpdateLobbyTranslate();
            _lobbyTab?.BringToFront();
            _lobbyPanel?.BringToFront();
        }

        // Map "__lobby_darts__" → LobbyKind.DartsDuel, etc.  Returns
        // false on unrecognised sentinels so the legacy chat-command
        // path can continue handling them.
        internal static bool TryGetLobbyKindForOpenSentinel(string cmd, out LobbyKind kind)
        {
            switch (cmd)
            {
                case "__lobby_darts__":     kind = LobbyKind.DartsDuel;    return true;
                case "__lobby_skeeball__":  kind = LobbyKind.SkeeballDuel; return true;
                case "__lobby_curling__":   kind = LobbyKind.CurlingDuel;  return true;
                case "__lobby_timetrial__": kind = LobbyKind.TimeTrial;    return true;
                default:                    kind = LobbyKind.DartsDuel;    return false;
            }
        }

        internal static bool TryGetLobbyKindForStopSentinel(string cmd, out LobbyKind kind)
        {
            switch (cmd)
            {
                case "__lobby_darts_stop__":     kind = LobbyKind.DartsDuel;    return true;
                case "__lobby_skeeball_stop__":  kind = LobbyKind.SkeeballDuel; return true;
                case "__lobby_curling_stop__":   kind = LobbyKind.CurlingDuel;  return true;
                case "__lobby_timetrial_stop__": kind = LobbyKind.TimeTrial;    return true;
                default:                         kind = LobbyKind.DartsDuel;    return false;
            }
        }

        // Sync the START/STOP pill state for the lobby rows based on
        // whether the local client is a member of each lobby.  Wired
        // to OnLobbySnapshotChanged via RefreshLobbyUI.
        private void SyncActivityRowsFromLobby()
        {
            if (_activityActive == null || _activityPills == null) return;
            ulong selfId = ResolveLocalClientId();

            var snaps = OpenWorldNetworkSync.LobbySnapshots ?? System.Array.Empty<OpenWorldNetworkSync.LobbySnapshot>();
            // For each row that's a lobby OPEN sentinel, mark active if
            // self is a member of that kind's lobby.
            for (int i = 0; i < ACTIVITY_BUTTONS.Length; i++)
            {
                if (!TryGetLobbyKindForOpenSentinel(ACTIVITY_BUTTONS[i].Command, out var kind)) continue;

                bool inLobby = false;
                for (int s = 0; s < snaps.Length; s++)
                {
                    if (snaps[s].Kind != (byte)kind) continue;
                    var members = snaps[s].Members;
                    for (int m = 0; m < members.Length; m++)
                    {
                        if (members[m].ClientId == selfId) { inLobby = true; break; }
                    }
                    break;
                }

                if (_activityActive[i] != inLobby)
                {
                    _activityActive[i] = inLobby;
                    if (_activityPills[i] != null) StyleActivityPill(_activityPills[i], i);
                }
            }
        }
    }
}
