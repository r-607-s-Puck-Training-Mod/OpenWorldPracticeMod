using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Client-side reroute for typed <c>/owp_*</c> commands so they ride our
    /// CMM channel instead of round-tripping through <see cref="ChatManager"/>
    /// (which the server rate-limits at 3 tickets / 3 regen-per-sec — a
    /// player tapping ground-pass bindings exhausts that in under a second
    /// and triggers "Chat disabled for 3 seconds" toasts).  Hotkey binds
    /// already take this path directly via <c>OWPUI.TrySendChat</c>; this
    /// patch covers the case where the user types <c>/owp_*</c> into the
    /// chat box themselves.
    ///
    /// A previous version of this class also patched <c>Player.IsChatAvailable</c>
    /// to always return true server-side as a belt-and-suspenders safety net.
    /// That was removed: it defanged the rate limiter for ALL chat (not just
    /// our commands), letting players spam regular chat messages.  The
    /// CMM-reroute prong on its own is sufficient — every path our /owp_*
    /// commands take avoids ChatManager entirely.
    /// </summary>
    public static class ChatBypassPatch
    {
        private const string HARMONY_ID = "openworldpractice.chatbypass";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                // Client-side reroute for typed /owp_* messages.
                var clientSend = AccessTools.Method(typeof(ChatManager), "Client_SendChatMessage",
                    new Type[] { typeof(string), typeof(bool), typeof(bool) });
                if (clientSend != null)
                {
                    var prefix = new HarmonyMethod(typeof(ChatBypassPatch), nameof(ClientSendPrefix));
                    _harmony.Patch(clientSend, prefix: prefix);
                    Debug.Log("[OWP] ChatBypassPatch: ChatManager.Client_SendChatMessage patched.");
                }
                else
                {
                    Debug.LogWarning("[OWP] ChatBypassPatch: ChatManager.Client_SendChatMessage not found.");
                }

                _patched = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ChatBypassPatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // ── Prefix ─────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static bool ClientSendPrefix(string content)
        {
            if (string.IsNullOrEmpty(content)) return true;

            if (content.StartsWith("/owp_", StringComparison.OrdinalIgnoreCase))
            {
                // Client-only commands first — these don't round-trip to
                // the server (they tweak local visuals).  TryHandleLocal
                // returns true if the command was matched and consumed.
                if (ClientLocalCommands.TryHandle(content))
                    return false;

                try { OpenWorldNetworkSync.SendCommandToServer(content); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ChatBypassPatch reroute failed: " + ex.Message); }
                return false; // skip the original — no chat RPC fires
            }
            return true;
        }
    }

    /// <summary>
    /// Local-only <c>/owp_*</c> commands handled on the client without
    /// being forwarded to the server.  All persist to OWPKeybindConfig.
    ///
    ///   /owp_pos
    ///     Print local player's world (x, y, z) to the log.  Useful for
    ///     calibrating bounds by reading coords at known landmarks.
    ///
    ///   /owp_map_anchor &lt;fracX&gt; &lt;fracZ&gt;
    ///     Set where on MiniMap.png the "anchor world position" should
    ///     appear.  Fractions 0..1 of image width/height.  0.5/0.5 =
    ///     geometric centre.  Used by /owp_map_here to solve bounds.center.
    ///
    ///   /owp_map_here
    ///     One-shot: solve bounds.center so the local player's current
    ///     world position lands at (AnchorX, AnchorZ) of the image.
    ///     Tune zoom first via /owp_map_size, then anchor here.
    ///
    ///   /owp_map_size &lt;sx&gt; [&lt;sz&gt;]
    ///     Zoom: world-metres the image covers along each axis.  One arg
    ///     = square; two args = explicit X / Z.  Smaller = zoomed in.
    ///
    ///   /owp_map_bounds &lt;cx&gt; &lt;cz&gt; &lt;sx&gt; &lt;sz&gt;
    ///     Direct calibration — set centre + size in one shot.  Lower
    ///     level than /owp_map_here; useful when you know the exact
    ///     centre offset you want.
    ///
    ///   /owp_map_chip_size &lt;scale&gt;
    ///     Scale multiplier for player / puck marker chips on the
    ///     minimap.  0.5 = half vanilla size.  Clamped to [0.05, 5].
    /// </summary>
    internal static class ClientLocalCommands
    {
        public static bool TryHandle(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return false;
            // Tolerant tokenization: accept "/owp_map_bounds 0 0 300 300",
            // "/owp_map_bounds 0,0,300,300", "/owp_map_bounds (0,0,300,300)",
            // and any combination thereof.  Strip parens / brackets first,
            // then split on whitespace / commas / semicolons.
            string cleaned = raw.Replace("(", " ").Replace(")", " ")
                                .Replace("[", " ").Replace("]", " ");
            var parts = cleaned.Split(new[] { ' ', '\t', ',', ';' },
                                       StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            string cmd = parts[0].ToLowerInvariant();

            switch (cmd)
            {
                case "/owp_map_bounds":
                    return HandleMapBounds(parts);
                case "/owp_map_here":
                    return HandleMapHere();
                case "/owp_map_size":
                    return HandleMapSize(parts);
                case "/owp_map_anchor":
                    return HandleMapAnchor(parts);
                case "/owp_map_chip_size":
                    return HandleMapChipSize(parts);
                case "/owp_pos":
                    return HandlePos();
                default:
                    return false;
            }
        }

        // Configure where on the image the "anchor world coord" lands.
        // Fractions are 0..1: (0.5, 0.5) = geometric centre; (0.53, 0.37)
        // = slightly right of centre, upper third (where spawn sits on
        // the user's MiniMap.png).  Persisted to the keybind JSON.
        // After changing the anchor, re-run /owp_map_here at spawn to
        // re-solve the bounds.center.
        private static bool HandleMapAnchor(string[] parts)
        {
            if (parts.Length != 3)
            {
                Debug.LogWarning("[OWP] /owp_map_anchor usage: /owp_map_anchor <fracX 0-1> <fracZ 0-1>");
                return true;
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string Clean(string s) => s.Replace(',', '.');
            if (!float.TryParse(Clean(parts[1]), System.Globalization.NumberStyles.Float, ci, out float ax) ||
                !float.TryParse(Clean(parts[2]), System.Globalization.NumberStyles.Float, ci, out float az))
            {
                Debug.LogWarning("[OWP] /owp_map_anchor: failed to parse fractions.");
                return true;
            }
            // Clamp to [0,1] — values outside that range produce nonsense
            // chip positions (would push the marker off the visible image).
            ax = Mathf.Clamp01(ax);
            az = Mathf.Clamp01(az);
            var cfg = UI.OWPKeybindManager.Config;
            cfg.MinimapAnchorX = ax;
            cfg.MinimapAnchorZ = az;
            UI.OWPKeybindManager.SaveConfig();
            Debug.Log("[OWP] /owp_map_anchor set to (" + ax.ToString("0.000")
                      + ", " + az.ToString("0.000")
                      + ") — re-run /owp_map_here at spawn to anchor the marker.");
            return true;
        }

        // Live-tune the minimap chip scale.  Default 0.5; smaller = tinier
        // markers, bigger = larger.  Driven by OWPKeybindConfig.MinimapChipScale
        // and applied via style.scale on each chip in MinimapToggle.Apply.
        private static bool HandleMapChipSize(string[] parts)
        {
            if (parts.Length != 2)
            {
                Debug.LogWarning("[OWP] /owp_map_chip_size usage: /owp_map_chip_size <scale> (e.g. 0.5)");
                return true;
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string raw = parts[1].Replace(',', '.');
            if (!float.TryParse(raw, System.Globalization.NumberStyles.Float, ci, out float s))
            {
                Debug.LogWarning("[OWP] /owp_map_chip_size: failed to parse scale '" + parts[1] + "'.");
                return true;
            }
            // Clamp to a sane range — 0 would make chips invisible, very
            // large would overflow the minimap.
            if (s < 0.05f) s = 0.05f;
            if (s > 5f) s = 5f;
            UI.OWPKeybindManager.Config.MinimapChipScale = s;
            UI.OWPKeybindManager.SaveConfig();
            // Apply immediately rather than waiting for the next 2 Hz
            // periodic Reapply — feels broken otherwise ("typed the
            // command, nothing changed").  Reapply re-finds the minimap,
            // re-resolves references, and runs ClampMarkerSizes which
            // reads the just-saved scale.
            MinimapToggle.Reapply();
            Debug.Log("[OWP] /owp_map_chip_size set to " + s.ToString("0.00") + ".");
            return true;
        }

        // Print the local player's world position to the log.  Lets the
        // user read out coords at a known landmark on their MiniMap.png
        // and feed them into /owp_map_bounds (or just confirm where they
        // are while tuning /owp_map_size).
        private static bool HandlePos()
        {
            try
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                var local = pm != null ? pm.GetLocalPlayer() : null;
                var body = local != null ? local.PlayerBody : null;
                if (body == null)
                {
                    Debug.Log("[OWP] /owp_pos: no local PlayerBody (spectator / pre-spawn).");
                    return true;
                }
                var p = body.transform.position;
                Debug.Log("[OWP] /owp_pos: world=("
                          + p.x.ToString("0.0") + ", "
                          + p.y.ToString("0.0") + ", "
                          + p.z.ToString("0.0") + ")");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] /owp_pos failed: " + ex.Message);
            }
            return true;
        }

        // Snap the centre so the local player's current world position
        // lands at the visual centre of the minimap (vector = 0.5 in
        // both axes).  Vanilla UIMinimap formula:
        //   vector.x = (pos.x + centre.x) / size.x
        // We want vector = 0.5 → centre.x = size.x/2 - pos.x.  Same for z.
        // Size is preserved (user tunes it separately).
        private static bool HandleMapHere()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            var localPlayer = pm != null ? pm.GetLocalPlayer() : null;
            var body = localPlayer != null ? localPlayer.PlayerBody : null;
            if (body == null)
            {
                Debug.LogWarning("[OWP] /owp_map_here: no local PlayerBody — must be in-game with a spawned character.");
                return true;
            }
            var pos = body.transform.position;
            var cfg = UI.OWPKeybindManager.Config;
            // Solve bounds.center so the current world position lands at
            // content fraction (AnchorX, AnchorZ).  The actual chip-final
            // position (empirically derived from the working bounds the
            // user landed on earlier) is:
            //   final.x = (0.5 - vector.x) * width
            //   final.y = (0.5 + vector.y) * height
            // — chip is center-anchored, translate.x flips sign, translate.y
            //   keeps sign.  So:
            //   AnchorX = 0.5 - vector.x   → vector.x = 0.5 - AnchorX
            //   AnchorZ = 0.5 + vector.y   → vector.y = AnchorZ - 0.5
            // Combined with vector = (pos + centre) / size:
            //   centre.x = (0.5 - AnchorX) * size.x - pos.x
            //   centre.z = (AnchorZ - 0.5) * size.z - pos.z
            // (The previous formula had the AnchorX/Z signs inverted, which
            //  put the chip at content fraction (1-AnchorX, 1-AnchorZ).)
            float cx = (0.5f - cfg.MinimapAnchorX) * cfg.MinimapSizeX - pos.x;
            float cz = (cfg.MinimapAnchorZ - 0.5f) * cfg.MinimapSizeZ - pos.z;
            MinimapToggle.SetBoundsAndSave(cx, cz, cfg.MinimapSizeX, cfg.MinimapSizeZ);
            Debug.Log("[OWP] /owp_map_here: anchored at world ("
                      + pos.x.ToString("0.0") + ", " + pos.z.ToString("0.0")
                      + ") → image (" + cfg.MinimapAnchorX.ToString("0.00")
                      + ", " + cfg.MinimapAnchorZ.ToString("0.00") + ").");
            return true;
        }

        private static bool HandleMapSize(string[] parts)
        {
            if (parts.Length < 2 || parts.Length > 3)
            {
                Debug.LogWarning("[OWP] /owp_map_size usage: /owp_map_size <sizeX> [<sizeZ>]");
                return true;
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string Clean(string s) => s.Replace(',', '.');
            if (!float.TryParse(Clean(parts[1]), System.Globalization.NumberStyles.Float, ci, out float sx))
            {
                Debug.LogWarning("[OWP] /owp_map_size: failed to parse sizeX.");
                return true;
            }
            float sz = sx;
            if (parts.Length == 3 &&
                !float.TryParse(Clean(parts[2]), System.Globalization.NumberStyles.Float, ci, out sz))
            {
                Debug.LogWarning("[OWP] /owp_map_size: failed to parse sizeZ.");
                return true;
            }
            var cfg = UI.OWPKeybindManager.Config;
            MinimapToggle.SetBoundsAndSave(cfg.MinimapCenterX, cfg.MinimapCenterZ, sx, sz);
            return true;
        }

        private static bool HandleMapBounds(string[] parts)
        {
            if (parts.Length != 5)
            {
                Debug.LogWarning("[OWP] /owp_map_bounds usage: /owp_map_bounds <centerX> <centerZ> <sizeX> <sizeZ>"
                                 + "  (got " + (parts.Length - 1) + " args)");
                return true; // consumed (don't fall through to server)
            }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            // Replace any comma decimal separator with a dot before parsing
            // (locale-bleed protection — InvariantCulture already wants dots,
            // but a user from a comma-decimal locale typing "1,5" intends 1.5).
            // The token split above already handles comma as a SEPARATOR;
            // if a single token still contains a comma it's a decimal mark.
            string Clean(string s) => s.Replace(',', '.');
            if (!float.TryParse(Clean(parts[1]), System.Globalization.NumberStyles.Float, ci, out float cx) ||
                !float.TryParse(Clean(parts[2]), System.Globalization.NumberStyles.Float, ci, out float cz) ||
                !float.TryParse(Clean(parts[3]), System.Globalization.NumberStyles.Float, ci, out float sx) ||
                !float.TryParse(Clean(parts[4]), System.Globalization.NumberStyles.Float, ci, out float sz))
            {
                Debug.LogWarning("[OWP] /owp_map_bounds: failed to parse floats from ["
                                 + string.Join(" | ", parts) + "]");
                return true;
            }
            MinimapToggle.SetBoundsAndSave(cx, cz, sx, sz);
            return true;
        }
    }
}
