using System;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MyPuckMod.UI
{
    /// <summary>
    /// Theatre-prompt partial of <see cref="OWPUI"/>.  When a screen-menu mod
    /// (e.g. WebsiteMOTD, which registers an OWPUI footer button) is loaded and
    /// the local player walks up to the theatre screen, this shows a
    /// bottom-center "press F2 to open the screen menu" popup — the same
    /// styling and slot as the queue-area host prompt.
    ///
    /// Deliberately a REMINDER + click-to-open button only: the F2 key is owned
    /// by the screen-menu mod's own handler, so we don't bind it (binding it
    /// here would risk opening + closing the menu in the same frame if that mod
    /// also listens globally).  The open button invokes the action that mod
    /// registered via <see cref="RegisterFooterButton"/>.
    ///
    /// Always on whenever the mod is presence-active; the prompt only ever
    /// appears when such a screen-menu mod is actually present.
    /// </summary>
    public partial class OWPUI
    {
        private UITK.VisualElement _theatrePromptPanel;
        private UITK.Label         _theatrePromptTitle;
        private UITK.Label         _theatrePromptStatus;
        private UITK.VisualElement _theatrePromptButtonRow;

        // The open action + label currently wired into the button.  Built once
        // on show (and when the label changes) rather than every poll frame.
        private Action _theatrePromptOpenAction;
        private string _theatrePromptBuiltLabel;

        // Sticky dismissal: the × hides the prompt until the player leaves the
        // theatre area and returns, so walking away + back re-shows it.
        private bool _theatrePromptDismissed;

        // Engage range (flat XZ, metres) — matches TheatreAutoLook.ENGAGE_RANGE
        // so the prompt and the camera aid turn on together.
        private const float TheatrePromptRange = TheatreAutoLook.ENGAGE_RANGE;

        public bool TheatrePromptVisible => _theatrePromptPanel != null
            && _theatrePromptPanel.style.display == UITK.DisplayStyle.Flex;

        private void BuildTheatrePromptPanel(UITK.VisualElement root)
        {
            _theatrePromptPanel = new UITK.VisualElement { name = "OWP_TheatrePromptPanel" };
            _theatrePromptPanel.style.position = UITK.Position.Absolute;
            // Bottom-center, a notch above the queue / leave-game prompts'
            // slot (bottom 140) so they never overlap if both ever show.
            _theatrePromptPanel.style.left   = new UITK.Length(50, UITK.LengthUnit.Percent);
            _theatrePromptPanel.style.bottom = 210;
            _theatrePromptPanel.style.translate = new UITK.StyleTranslate(
                new UITK.Translate(new UITK.Length(-50, UITK.LengthUnit.Percent), 0));
            _theatrePromptPanel.style.width  = 360;
            _theatrePromptPanel.style.paddingLeft  = 14; _theatrePromptPanel.style.paddingRight  = 14;
            _theatrePromptPanel.style.paddingTop   = 12; _theatrePromptPanel.style.paddingBottom = 12;
            _theatrePromptPanel.style.backgroundColor = new UITK.StyleColor(PanelBg);
            _theatrePromptPanel.style.borderTopLeftRadius = 10; _theatrePromptPanel.style.borderTopRightRadius = 10;
            _theatrePromptPanel.style.borderBottomLeftRadius = 10; _theatrePromptPanel.style.borderBottomRightRadius = 10;
            SetBorderColor(_theatrePromptPanel, Accent);
            SetBorderWidth(_theatrePromptPanel, 1f);
            _theatrePromptPanel.style.display = UITK.DisplayStyle.None;
            _theatrePromptPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            _theatrePromptTitle = new UITK.Label("THEATRE");
            _theatrePromptTitle.style.fontSize = 11;
            _theatrePromptTitle.style.color = TextDim;
            _theatrePromptTitle.style.unityFontStyleAndWeight = FontStyle.Bold;
            _theatrePromptTitle.style.letterSpacing = 3;
            _theatrePromptTitle.style.marginBottom = 4;
            _theatrePromptTitle.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_theatrePromptTitle);
            _theatrePromptPanel.Add(_theatrePromptTitle);

            _theatrePromptStatus = new UITK.Label("Press F2 to open the screen menu.");
            _theatrePromptStatus.style.fontSize = 12;
            _theatrePromptStatus.style.color = TextPrimary;
            _theatrePromptStatus.style.whiteSpace = UITK.WhiteSpace.Normal;
            _theatrePromptStatus.style.marginBottom = 8;
            _theatrePromptStatus.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            ForceUIFont(_theatrePromptStatus);
            _theatrePromptPanel.Add(_theatrePromptStatus);

            _theatrePromptButtonRow = new UITK.VisualElement();
            _theatrePromptButtonRow.style.flexDirection = UITK.FlexDirection.Row;
            _theatrePromptButtonRow.style.justifyContent = UITK.Justify.Center;
            _theatrePromptPanel.Add(_theatrePromptButtonRow);

            // Dismiss × — top-right corner, same as the queue prompt.  Sticky
            // until the player leaves + re-enters the theatre area.
            var dismissBtn = new UITK.Button { text = "×" };
            dismissBtn.style.position = UITK.Position.Absolute;
            dismissBtn.style.top = 2; dismissBtn.style.right = 4;
            dismissBtn.style.width = 22; dismissBtn.style.height = 22;
            dismissBtn.style.marginLeft = 0; dismissBtn.style.marginRight = 0;
            dismissBtn.style.marginTop = 0; dismissBtn.style.marginBottom = 0;
            dismissBtn.style.paddingLeft = 0; dismissBtn.style.paddingRight = 0;
            dismissBtn.style.paddingTop = 0; dismissBtn.style.paddingBottom = 0;
            dismissBtn.style.backgroundColor = new UITK.StyleColor(new Color(0, 0, 0, 0));
            dismissBtn.style.color = TextDim;
            dismissBtn.style.fontSize = 18;
            dismissBtn.style.unityFontStyleAndWeight = FontStyle.Bold;
            dismissBtn.style.unityTextAlign = new UITK.StyleEnum<TextAnchor>(TextAnchor.MiddleCenter);
            SetBorderWidth(dismissBtn, 0f);
            ForceUIFont(dismissBtn);
            AddButtonFlash(dismissBtn);
            dismissBtn.clicked += DismissTheatrePrompt;
            _theatrePromptPanel.Add(dismissBtn);

            root.Add(_theatrePromptPanel);
        }

        private void DismissTheatrePrompt()
        {
            _theatrePromptDismissed = true;
            if (_theatrePromptPanel != null)
                _theatrePromptPanel.style.display = UITK.DisplayStyle.None;
        }

        /// <summary>Force-hide the prompt (mod went inert / F1 opened).</summary>
        internal void HideTheatrePrompt()
        {
            if (_theatrePromptPanel != null && TheatrePromptVisible)
                _theatrePromptPanel.style.display = UITK.DisplayStyle.None;
        }

        /// <summary>
        /// Polled every frame from <see cref="OWPUI.Update"/> alongside
        /// <see cref="PollQueueAreaPresence"/>.  Shows the prompt when the mod
        /// is presence-active, the F1 panel is closed, a screen-menu mod is
        /// loaded, the theatre screen is spawned, and the local player is
        /// within range of it.  Cheap: a couple of transform reads + a squared
        /// distance, with content rebuilt only on the hidden→shown edge.
        /// </summary>
        internal void PollTheatrePrompt()
        {
            if (_theatrePromptPanel == null) return;

            // Hard-hide whenever the mod is inert or the F1 panel is open (the
            // screen-menu mod's button already lives in the F1 footer, so the
            // prompt would be redundant there).
            if (!Net.ModPresence.Active || _isVisible)
            {
                HideTheatrePrompt();
                return;
            }

            // Need a screen-menu mod (supplies the open action) AND a spawned
            // screen (supplies the proximity anchor).
            if (!TryGetScreenMenu(out string label, out Action onOpen)
                || !TheatreVideoScreen.TryGetScreenCenter(out Vector3 center))
            {
                HideTheatrePrompt();
                return;
            }

            bool near = IsLocalPlayerNear(center, TheatrePromptRange);
            if (!near)
            {
                // Reset the sticky dismissal so returning re-shows the prompt.
                _theatrePromptDismissed = false;
                HideTheatrePrompt();
                return;
            }

            if (_theatrePromptDismissed)
            {
                HideTheatrePrompt();
                return;
            }

            // Keep the action fresh every frame (the registering mod may have
            // re-registered), but only rebuild the visible content on the
            // hidden→shown edge or when the menu's label changed.
            _theatrePromptOpenAction = onOpen;
            if (!TheatrePromptVisible || _theatrePromptBuiltLabel != label)
            {
                _theatrePromptBuiltLabel = label;
                string menuName = string.IsNullOrEmpty(label) ? "screen" : label;
                if (_theatrePromptTitle != null) _theatrePromptTitle.text = menuName.ToUpperInvariant();
                if (_theatrePromptStatus != null)
                    _theatrePromptStatus.text = "Press F2 to open the " + menuName + " menu on the theatre screen.";

                _theatrePromptButtonRow.Clear();
                var openBtn = MakePopupButton("OPEN (F2)", Accent, AccentDim);
                openBtn.clicked += () =>
                {
                    try { _theatrePromptOpenAction?.Invoke(); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] Theatre menu open failed: " + ex.Message); }
                };
                _theatrePromptButtonRow.Add(openBtn);
            }

            _theatrePromptPanel.style.display = UITK.DisplayStyle.Flex;
            _theatrePromptPanel.BringToFront();
        }

        // Flat-XZ distance check from the local player body to a world point.
        // Mirrors PollQueueAreaPresence's resolve path; returns false on any
        // miss so a transient lookup gap just hides the prompt that frame.
        private static bool IsLocalPlayerNear(Vector3 worldPoint, float range)
        {
            try
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                ulong selfId = ResolveLocalClientId();
                if (pm == null || selfId == ulong.MaxValue) return false;
                var p = pm.GetPlayerByClientId(selfId);
                if (p == null || p.PlayerBody == null) return false;
                Vector3 pos = p.PlayerBody.transform.position;
                float dx = worldPoint.x - pos.x;
                float dz = worldPoint.z - pos.z;
                return dx * dx + dz * dz <= range * range;
            }
            catch { return false; }
        }
    }
}
