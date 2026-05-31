using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Client-side world-space "hit number" — the floating score/label text
    /// the minigames pop over pucks, player heads, and curling stones (darts
    /// "+57", skeeball "+1000", curling "Alice · 1.2m", time-trial "Leader" /
    /// "+10s").  Server emits these over CMM; the client drain in
    /// <see cref="PuckAttackBehaviour"/> calls <see cref="Spawn"/>.
    ///
    /// Rendering: a world-space <see cref="TextMeshPro"/> (SDF, renders
    /// correctly under URP without the font-atlas shader swap plain TextMesh
    /// needs) with a graceful TextMesh fallback if no TMP font asset can be
    /// resolved at runtime.  Billboards toward the camera every LateUpdate
    /// (same math as <see cref="GlowBillboard"/>).
    ///
    /// Anchoring: the label resolves its anchor transform itself every frame
    /// — a puck by NetworkObjectId (via PuckManager), a player head by
    /// clientId (via PlayerManager), or a fixed world position — so it keeps
    /// following a moving puck/head and tolerates the NetworkObject not
    /// having replicated yet (it sits at the fallback position until the
    /// object appears, mirroring the curling-stone-visual retry pattern).
    ///
    /// Two styles:
    ///   * Pop        — rises a little and fades out over Lifetime, then
    ///                  self-destructs.  Anchor lost mid-rise → freezes in
    ///                  place and keeps fading.  Used for transient scores.
    ///   * Persistent — tag-keyed, holds in place over its anchor until the
    ///                  server updates (same tag) or clears it.  A persistent
    ///                  label anchored to a PUCK also self-destructs once its
    ///                  puck disappears (curling stones despawn at round end),
    ///                  so no explicit teardown bookkeeping is needed there.
    /// </summary>
    public class FloatingWorldText : MonoBehaviour
    {
        public enum AnchorKind : byte { Puck = 0, PlayerHead = 1, World = 2 }
        public enum Style      : byte { Pop = 0, Persistent = 1 }

        // Persistent (tag-keyed) labels — looked up so the server can update
        // / move / clear them by tag (e.g. "tt_leader" hops to whoever leads).
        private static readonly Dictionary<string, FloatingWorldText> _persistent
            = new Dictionary<string, FloatingWorldText>();

        private static Camera _cam;
        // Cached TMP font asset — resolved once from the game's TMP setup.
        // null after a failed resolve means "TMP unavailable, use the
        // TextMesh fallback"; _fontResolved gates the one-time lookup.
        private static TMP_FontAsset _font;
        private static bool _fontResolved;

        // ── Tunables ────────────────────────────────────────────────────
        private const float PopLifetimeDefault = 1.6f;   // seconds
        private const float PopRiseMeters      = 0.7f;
        private const float FadeTailSec        = 0.45f;   // fade window at end of life
        // World size: TMP point size scaled down by the transform so caps
        // read ~0.3 m tall at the default font size.
        private const float TmpFontSize        = 36f;
        private const float WorldScale         = 0.085f;
        // Pull the label toward the camera so it clears the surface it sits
        // on (dart on the vertical board / stone on the ice) — a hair larger
        // than GlowBillboard's halo bias since the text quad has real extent.
        private const float CameraBiasMeters   = 0.2f;

        private TextMeshPro _tmp;       // primary
        private TextMesh    _legacy;    // fallback (null when TMP is used)
        private MeshRenderer _legacyMr;
        private Material     _legacyMat; // instanced fallback material — freed in OnDestroy

        private AnchorKind _anchorKind;
        private ulong      _anchorId;
        private Vector3    _basePos;     // world anchor / fallback position
        private float      _vOffset;     // metres above the resolved anchor
        private Style      _style;
        private float      _spawnAtAbs;
        private float      _lifetime;    // pop: total seconds; persistent: 0 = forever
        private Color      _color;

        private Transform _anchorTf;     // cached once resolved
        private bool      _anchorEverResolved;
        // Registry key for persistent labels (null for pops) — kept so the
        // instance can drop itself from _persistent on destroy.
        private string    _tag;

        // ── Public API (called on the client main thread) ───────────────

        /// <summary>
        /// Spawn or, for a tagged persistent label, update a floating text.
        /// </summary>
        public static void Spawn(byte anchorKind, ulong anchorId, Vector3 worldPos,
            string text, Color color, byte style, string tag, float lifetime, float vOffset)
        {
            var st = (Style)style;

            FloatingWorldText fwt = null;
            bool tagged = st == Style.Persistent && !string.IsNullOrEmpty(tag);
            if (tagged)
            {
                _persistent.TryGetValue(tag, out fwt);
                // Stale dictionary entry whose object was destroyed elsewhere.
                if (fwt == null) _persistent.Remove(tag);
            }

            if (fwt == null)
            {
                var go = new GameObject("OWP_FloatText");
                fwt = go.AddComponent<FloatingWorldText>();
                fwt.Build();
                if (tagged) _persistent[tag] = fwt;
            }

            fwt._tag        = tagged ? tag : null;
            fwt._anchorKind = (AnchorKind)anchorKind;
            fwt._anchorId   = anchorId;
            fwt._basePos    = worldPos;
            fwt._color      = color;
            fwt._style      = st;
            // A pop with no explicit lifetime uses the default rise/fade
            // window — without this it would expire on its first LateUpdate
            // (age >= 0) and never be seen.  Persistent labels keep 0 =
            // "hold until cleared / anchor gone".
            fwt._lifetime   = (st == Style.Pop && lifetime <= 0f) ? PopLifetimeDefault : lifetime;
            fwt._vOffset    = vOffset;
            fwt._spawnAtAbs = Time.time;
            // Re-resolve the anchor on the next frame (the tag may have hopped
            // to a different head/puck).
            fwt._anchorTf = null;
            fwt._anchorEverResolved = false;
            fwt.SetText(text);   // applies _color at full alpha
        }

        /// <summary>Destroy the tagged persistent label, if present.</summary>
        public static void Clear(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return;
            if (_persistent.TryGetValue(tag, out var fwt) && fwt != null)
                Destroy(fwt.gameObject);
            _persistent.Remove(tag);
        }

        // ── Build ───────────────────────────────────────────────────────

        private void Build()
        {
            EnsureFont();
            if (_font != null)
            {
                _tmp = gameObject.AddComponent<TextMeshPro>();
                _tmp.font            = _font;
                _tmp.fontSize        = TmpFontSize;
                _tmp.alignment       = TextAlignmentOptions.Center;
                _tmp.textWrappingMode = TextWrappingModes.NoWrap;
                _tmp.overflowMode    = TextOverflowModes.Overflow;
                _tmp.fontStyle       = FontStyles.Bold;
                _tmp.raycastTarget   = false;
                // Black outline so coloured text stays legible against the
                // ice / sky regardless of background.
                _tmp.outlineColor = Color.black;
                _tmp.outlineWidth = 0.18f;
                // Generous rect so single-line strings never wrap/clip.
                _tmp.rectTransform.sizeDelta = new Vector2(8f, 2f);
                transform.localScale = Vector3.one * WorldScale;
            }
            else
            {
                // Fallback: legacy TextMesh + URP/Unlit shader (same fix the
                // dartboard numbers use — see FixDartBoardVisuals).
                _legacy = gameObject.AddComponent<TextMesh>();
                _legacy.anchor        = TextAnchor.MiddleCenter;
                _legacy.alignment     = TextAlignment.Center;
                _legacy.fontSize      = 64;
                _legacy.characterSize = 0.05f;
                _legacy.fontStyle     = FontStyle.Bold;
                _legacy.richText      = false;
                _legacyMr = GetComponent<MeshRenderer>();
                FixLegacyMaterial();
                transform.localScale = Vector3.one;
            }
        }

        private void SetText(string text)
        {
            if (_tmp != null) _tmp.text = text ?? "";
            else if (_legacy != null) _legacy.text = text ?? "";
            ApplyColor(_color, 1f);
        }

        private void SetAlpha(float a) => ApplyColor(_color, a);

        private void ApplyColor(Color c, float a)
        {
            c.a = a;
            if (_tmp != null)
            {
                _tmp.color = c;
                _tmp.outlineColor = new Color32(0, 0, 0, (byte)(a * 255f));
            }
            else if (_legacy != null)
            {
                _legacy.color = c;
                if (_legacyMr != null && _legacyMr.material != null)
                {
                    try { _legacyMr.material.color = c; } catch { }
                }
            }
        }

        // ── Per-frame: anchor-follow, billboard, rise/fade, expiry ───────

        void LateUpdate()
        {
            // Re-resolve the active camera every frame — not just when null —
            // so a non-destructive camera swap (entering/leaving spectator) is
            // picked up; keep the last good one if Camera.main blips null.
            // Matches the SnowEffect / StreetLights viewer-tracking pattern.
            var cam = Camera.main;
            if (cam != null) _cam = cam;

            // Resolve / refresh the anchor transform.
            Transform tf = ResolveAnchor();
            Vector3 anchorPos;
            if (tf != null)
            {
                _anchorTf = tf;
                _anchorEverResolved = true;
                anchorPos = tf.position;
            }
            else
            {
                // Persistent label whose PUCK has gone (curling stone
                // despawned at round end) → self-destruct.
                if (_style == Style.Persistent && _anchorKind == AnchorKind.Puck && _anchorEverResolved)
                {
                    Destroy(gameObject);
                    return;
                }
                anchorPos = _basePos;        // World anchor, or not-yet-resolved
            }

            float age = Time.time - _spawnAtAbs;
            float rise = 0f;
            if (_style == Style.Pop)
            {
                float t = _lifetime > 0f ? Mathf.Clamp01(age / _lifetime) : 0f;
                rise = PopRiseMeters * t;
                // Fade over the tail of the lifetime.
                float fadeStart = Mathf.Max(0f, _lifetime - FadeTailSec);
                float a = age <= fadeStart || _lifetime <= 0f
                    ? 1f
                    : Mathf.Clamp01(1f - (age - fadeStart) / FadeTailSec);
                SetAlpha(a);
                if (age >= _lifetime) { Destroy(gameObject); return; }
            }
            else if (_lifetime > 0f && age >= _lifetime)
            {
                // Persistent-with-lifetime auto-expire.
                Destroy(gameObject);
                return;
            }

            Vector3 displayPos = anchorPos + Vector3.up * (_vOffset + rise);

            if (_cam != null)
            {
                // Bias toward the camera so the text clears the surface it
                // rests on — a dart stuck flat against the vertical board, a
                // stone sitting on the ice — instead of clipping half into
                // it.  Same trick GlowBillboard uses for the marker halos.
                Vector3 toCam = _cam.transform.position - displayPos;
                float dist = toCam.magnitude;
                if (dist > 1e-4f)
                    displayPos += (toCam / dist) * Mathf.Min(CameraBiasMeters, dist * 0.5f);

                // Screen-aligned billboard: match the CAMERA's orientation so
                // the text is upright and unskewed at every angle.  Aligning
                // to the text→camera vector instead (the old way) tilts the
                // quad when the label is off to the side, which read as the
                // text leaning the wrong way.
                transform.rotation = Quaternion.LookRotation(_cam.transform.forward, _cam.transform.up);
            }

            transform.position = displayPos;
        }

        void OnDestroy()
        {
            // Drop our registry entry so persistent tags (per-stone
            // "puck_<id>", "tt_leader", …) don't accumulate stale fake-null
            // entries across rounds.  ReferenceEquals avoids Unity's
            // overridden == treating the being-destroyed object as null.
            if (!string.IsNullOrEmpty(_tag)
                && _persistent.TryGetValue(_tag, out var cur)
                && ReferenceEquals(cur, this))
                _persistent.Remove(_tag);

            // The legacy-TextMesh fallback instanced its own material via
            // MeshRenderer.material; Unity won't free that with the GameObject.
            if (_legacyMat != null) Destroy(_legacyMat);
        }

        private Transform ResolveAnchor()
        {
            switch (_anchorKind)
            {
                case AnchorKind.Puck:
                    if (_anchorTf != null) return _anchorTf;
                    var pkm = MonoBehaviourSingleton<PuckManager>.Instance;
                    if (pkm == null) return null;
                    foreach (var puck in pkm.GetPucks())
                    {
                        if (puck == null) continue;
                        if ((ushort)puck.NetworkObjectId != (ushort)_anchorId) continue;
                        return puck.transform;
                    }
                    return null;

                case AnchorKind.PlayerHead:
                    // Re-resolve every frame: the body transform is stable
                    // but cheap to fetch, and a respawn swaps the object.
                    var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                    var player = pm != null ? pm.GetPlayerByClientId(_anchorId) : null;
                    return player != null && player.PlayerBody != null
                        ? player.PlayerBody.transform : null;

                default:
                    return null;     // World — uses _basePos
            }
        }

        // ── Font / material plumbing ─────────────────────────────────────

        private static void EnsureFont()
        {
            if (_fontResolved) return;
            _fontResolved = true;
            try
            {
                _font = TMP_Settings.defaultFontAsset;
                if (_font == null)
                {
                    // No TMP settings default — borrow any font asset the
                    // game already loaded for its own UI.
                    var all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                    if (all != null && all.Length > 0) _font = all[0];
                }
            }
            catch { _font = null; }
            if (_font == null)
                Debug.LogWarning("[OWP] FloatingWorldText — no TMP font asset; falling back to TextMesh.");
            else
                Debug.Log("[OWP] FloatingWorldText — using TMP font '" + _font.name + "'.");
        }

        private void FixLegacyMaterial()
        {
            if (_legacyMr == null || _legacyMr.material == null) return;
            var mat = _legacyMr.material;
            _legacyMat = mat;   // remember the instance so OnDestroy can free it
            Shader urpUnlit = Shader.Find("Universal Render Pipeline/Unlit");
            if (urpUnlit != null && mat.shader != urpUnlit)
            {
                var fontTex = mat.mainTexture;   // glyph atlas
                mat.shader = urpUnlit;
                // URP/Unlit samples _BaseMap; rebind the font atlas + make the
                // surface transparent so glyph alpha shows through.
                if (fontTex != null && mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", fontTex);
                if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f); // transparent
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
                mat.renderQueue = 4000;
            }
        }
    }
}
