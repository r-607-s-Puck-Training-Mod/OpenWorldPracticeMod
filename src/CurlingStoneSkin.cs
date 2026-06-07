using System;
using System.IO;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Forces a curling stone's puck mesh to use a custom skin texture
    /// (1curlstoneblue.png / 2curlstonered.png) and keeps it there for the
    /// life of the stone — overriding ANY puck reskin the player runs.
    ///
    /// ToasterReskinLoader (and similar) reskin the puck by writing the mesh
    /// material's <c>_BaseMap</c> in a <c>Puck.OnNetworkPostSpawn</c> postfix,
    /// and re-apply to every live puck when the user changes skin settings
    /// (PuckSwapper.SetAllPucksTextures).  Rather than fight that on Harmony
    /// priority — which is brittle and can't even tell a stone apart at spawn
    /// time — we simply win by re-asserting our texture in <see cref="LateUpdate"/>,
    /// after everyone else's per-frame / spawn-time writes have landed.
    ///
    /// No restore step is needed: curling stones are always despawned at end
    /// of round, so this component and the per-renderer material instance die
    /// with the GameObject.  The player's real pucks are never touched, so
    /// their chosen skin is intact the moment the round ends.
    ///
    /// Runs identically on host and remote clients (skinning is client-side
    /// render state that never network-syncs); the server tells each client
    /// which side a stone is via the CurlingStone CMM packet and the client
    /// applies its own local texture.
    /// </summary>
    public class CurlingStoneSkin : MonoBehaviour
    {
        // skin id: 1 = blue, 2 = red.  (0 = neutral is handled by the plain
        // team-tint path in CurlingDuel, not by this component.)
        private static Texture2D _blueTex;
        private static Texture2D _redTex;
        private static bool _blueTried, _redTried;

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");

        private Texture _skinTex;
        private Renderer _renderer;       // cached puck mesh renderer
        private bool _resolvedRenderer;

        // Identity guard: a curling stone is despawned at round end.  Pucks are
        // normally destroyed on despawn (OnDestroy kills this component with
        // them), but if the game ever pools/recycles a puck GameObject, the
        // recycled object gets a NEW NetworkObjectId on its next spawn — we
        // detect that (or an outright despawn) and self-remove so the curling
        // skin never bleeds onto a reused, non-stone puck.
        private NetworkObject _netObj;
        private ulong _netId;
        private bool _identityBound;

        // Pre-skin snapshot, captured the first time we write the material, so
        // we can put it back on despawn — covers the pooled-reuse case even when
        // no reskin mod is present to re-skin the recycled puck.
        private Texture _origBaseMap;
        private Color _origColor;
        private bool _captured;

        // ── Texture cache (lazy, per peer) ──────────────────────────────────

        public static bool HasTextureFor(int skin) => GetTexture(skin) != null;

        public static Texture2D GetTexture(int skin)
        {
            if (skin == 1)
            {
                if (!_blueTried) { _blueTried = true; _blueTex = Load("1curlstoneblue.png", "OWP_CurlStoneBlue"); }
                return _blueTex;
            }
            if (skin == 2)
            {
                if (!_redTried) { _redTried = true; _redTex = Load("2curlstonered.png", "OWP_CurlStoneRed"); }
                return _redTex;
            }
            return null;
        }

        // ── Attach / configure ──────────────────────────────────────────────

        /// <summary>
        /// Attach (or reconfigure) the skin enforcer on <paramref name="stone"/>.
        /// No-op if the texture for <paramref name="skin"/> couldn't be loaded
        /// (caller should fall back to the team tint in that case).
        /// </summary>
        public static void Apply(Puck stone, int skin)
        {
            if (stone == null) return;
            var tex = GetTexture(skin);
            if (tex == null) return;
            var comp = stone.GetComponent<CurlingStoneSkin>();
            if (comp == null) comp = stone.gameObject.AddComponent<CurlingStoneSkin>();
            comp._skinTex = tex;
            comp._resolvedRenderer = false; // re-resolve in case the mesh changed
            comp.BindIdentity(stone);
            comp.Enforce();                 // apply immediately, don't wait a frame
        }

        private void BindIdentity(Puck stone)
        {
            _netObj = stone != null ? stone.GetComponent<NetworkObject>() : null;
            if (_netObj != null && _netObj.IsSpawned)
            {
                _netId = _netObj.NetworkObjectId;
                _identityBound = true;
            }
        }

        private void LateUpdate() => Enforce();

        private void Enforce()
        {
            // Despawn / recycle guard (see field comment).  Bind lazily if the
            // NetworkObject wasn't ready at Apply; once bound, a despawn or an
            // id change means this puck is no longer our stone — self-remove.
            if (!_identityBound)
            {
                if (_netObj == null) _netObj = GetComponent<NetworkObject>();
                if (_netObj != null && _netObj.IsSpawned)
                {
                    _netId = _netObj.NetworkObjectId;
                    _identityBound = true;
                }
            }
            else if (_netObj == null || !_netObj.IsSpawned)
            {
                // Stone despawned (about to be destroyed, or pooled for reuse).
                // Put the material back to its pre-skin state before we let go so
                // a recycled GameObject can't carry our curling texture even when
                // no reskin mod is present to re-skin the reused puck.  Harmless
                // no-op in the normal destroy-on-despawn path.
                RestoreOriginal();
                Destroy(this);
                return;
            }
            else if (_netObj.NetworkObjectId != _netId)
            {
                // Already recycled into a different spawned object — its skin
                // belongs to whoever just spawned it; leave it and remove us.
                Destroy(this);
                return;
            }

            if (_skinTex == null) return;
            var r = ResolveRenderer();
            if (r == null) return;
            Material mat;
            try { mat = r.material; } catch { return; } // per-renderer instance
            if (mat == null) return;
            try
            {
                // Snapshot the pre-skin texture/colour once so we can restore it
                // on despawn (see the guard above).
                if (!_captured)
                {
                    _origBaseMap = mat.HasProperty(BaseMapId) ? mat.GetTexture(BaseMapId) : null;
                    _origColor   = mat.color;
                    _captured    = true;
                }
                // Only write when something else changed our binding — keeps
                // this a cheap compare on the steady-state frames.
                if (mat.HasProperty(BaseMapId) && mat.GetTexture(BaseMapId) != _skinTex)
                    mat.SetTexture(BaseMapId, _skinTex);
                if (mat.HasProperty(MainTexId) && mat.GetTexture(MainTexId) != _skinTex)
                    mat.SetTexture(MainTexId, _skinTex);
                // Keep the base colour white so the texture shows true — the
                // tint path writes a team colour that would otherwise multiply
                // our image (red skin × blue tint = wrong).
                if (mat.color != Color.white) mat.color = Color.white;
            }
            catch { /* shader without these props — leave the stone as-is */ }
        }

        // Put the puck mesh material back to the texture/colour it had the
        // instant before we first applied the curling skin.  Called on despawn
        // so the skin never lingers on a recycled GameObject.  Only restores
        // what we actually changed (_BaseMap / _MainTex / colour) — _BumpMap and
        // anything else are left as whoever else set them.
        private void RestoreOriginal()
        {
            if (!_captured) return;
            var r = _renderer != null ? _renderer : ResolveRenderer();
            if (r == null) return;
            Material mat;
            try { mat = r.material; } catch { return; }
            if (mat == null) return;
            try
            {
                if (mat.HasProperty(BaseMapId)) mat.SetTexture(BaseMapId, _origBaseMap);
                if (mat.HasProperty(MainTexId)) mat.SetTexture(MainTexId, _origBaseMap);
                mat.color = _origColor;
            }
            catch { }
        }

        private Renderer ResolveRenderer()
        {
            if (_resolvedRenderer && _renderer != null) return _renderer;
            _resolvedRenderer = true;

            // Match the vanilla/Toaster mesh path first (puck → Puck), then
            // fall back to the first renderer in children so a prefab change
            // doesn't silently disable the skin.
            try
            {
                var t = transform.Find("puck");
                var inner = t != null ? t.Find("Puck") : null;
                if (inner != null)
                {
                    var mr = inner.GetComponent<MeshRenderer>();
                    if (mr != null) { _renderer = mr; return _renderer; }
                }
            }
            catch { }

            var rs = GetComponentsInChildren<Renderer>(true);
            if (rs != null && rs.Length > 0) _renderer = rs[0];
            return _renderer;
        }

        // ── PNG load (mirrors MinimapToggle.LoadAssetTexture) ────────────────

        private static Texture2D Load(string fileName, string texName)
        {
            try
            {
                string p = ModAssets.ResolvePath(fileName);
                if (p == null)
                {
                    Debug.LogWarning("[OWP] curling stone skin " + fileName + " not found in assets/ next to mod DLL.");
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(p);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    name = texName,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                if (tex.LoadImage(bytes))
                {
                    Debug.Log("[OWP] curling stone skin " + fileName + " loaded ("
                              + tex.width + "x" + tex.height + ").");
                    return tex;
                }
                UnityEngine.Object.Destroy(tex);
                Debug.LogWarning("[OWP] curling stone skin " + fileName
                                 + " found at " + p + " but Texture2D.LoadImage failed.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] curling stone skin load failed: " + ex.Message);
            }
            return null;
        }
    }
}
