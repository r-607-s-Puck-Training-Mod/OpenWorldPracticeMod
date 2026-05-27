// OWPUI.ExternalIntegration.cs — public cross-mod hooks so other mods can
// surface entry points inside OWP's welcome UI without touching this code.
//
// Public surface is intentionally narrow and uses only BCL primitives
// (string + System.Action) so callers can invoke it reflectively without
// taking a hard reference on this assembly. Mirrors the same boundary
// discipline as TheatreVideoScreen's claim API.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod.UI
{
    public partial class OWPUI
    {
        /// <summary>
        /// A button another mod has asked OWP to render in the welcome-panel
        /// footer next to the Steam Workshop link. The footer rebuilds from
        /// this list on every <c>ShowUI</c>, so registrations made after the
        /// panel was first constructed still appear the next time it opens.
        /// </summary>
        private sealed class ExternalFooterButton
        {
            public string Text;
            public Action OnClick;
        }

        // Static so cross-mod callers can register before any OWPUI instance
        // exists (e.g. during another plugin's Awake) — the list survives
        // until process exit and is read fresh on every UI build.
        private static readonly List<ExternalFooterButton> _externalFooterButtons = new List<ExternalFooterButton>();

        /// <summary>
        /// Register a button to appear in the welcome-panel footer next to the
        /// Workshop link. Intended to be called reflectively from other mods:
        ///
        ///   typeof(OWPUI).GetMethod("RegisterFooterButton",
        ///                           BindingFlags.Public | BindingFlags.Static)
        ///                .Invoke(null, new object[] { "MOTD", (Action)Open });
        ///
        /// Idempotent on (text, onClick) — re-registering the same handler is
        /// a no-op so plugin hot-reload doesn't stack duplicates. Safe to call
        /// at any time (including before <c>CreateUI</c>): the footer rebuilds
        /// from the current list on every <c>ShowUI</c>.
        /// </summary>
        public static void RegisterFooterButton(string text, Action onClick)
        {
            if (string.IsNullOrEmpty(text) || onClick == null) return;
            foreach (var existing in _externalFooterButtons)
                if (existing.Text == text && existing.OnClick == onClick) return;
            _externalFooterButtons.Add(new ExternalFooterButton { Text = text, OnClick = onClick });

            // If the panel is already open, rebuild the footer so the new
            // button appears immediately rather than waiting for the next
            // open. Cheap (small element count) and matches what users
            // expect when toggling features in another mod while F1 is up.
            try { Instance?.RebuildFooterIfBuilt(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] RegisterFooterButton rebuild failed: " + ex.Message); }
        }

        /// <summary>Snapshot for the footer builder to enumerate without locking.</summary>
        private static ExternalFooterButton[] SnapshotExternalFooterButtons()
        {
            return _externalFooterButtons.ToArray();
        }

        /// <summary>True if any third-party mod has registered a footer button.</summary>
        private static bool HasExternalFooterButtons => _externalFooterButtons.Count > 0;
    }
}
