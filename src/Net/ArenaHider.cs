using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Strips the base-game arena (boards / ice / glass / hangar / crowd /
    /// goals) so the open-world platform is the only thing standing.
    ///
    /// Two independent operations:
    ///
    ///   * <see cref="HideRenderers"/> — runs per-client.  Walks every
    ///     renderer under the arena root AND every renderer under each
    ///     <see cref="Goal"/> component, disabling them all.  Lights,
    ///     scoreboard and our own platform are explicitly skipped.
    ///
    ///   * <see cref="DisableColliders"/> — runs server-side once.  Layer
    ///     based: any collider on the "Barrier" or "Ice" Unity layer gets
    ///     turned off (excluding our own platform).  Goal trigger / post
    ///     colliders go too so the puck doesn't ricochet off the invisible
    ///     net frame.
    ///
    /// Both record what they changed so <see cref="RestoreAll"/> can reverse
    /// them on mod disable / scene reload.
    /// </summary>
    public static class ArenaHider
    {
        private static readonly List<Renderer> _hiddenRenderers   = new List<Renderer>();
        private static readonly List<Collider> _disabledColliders = new List<Collider>();
        private static readonly List<Cloth>    _disabledCloths    = new List<Cloth>();

        // B1692 crowd: CrowdManager instantiates "Crowd Member" PlayerMesh
        // prefabs under its own (manager-scene) transform, one per
        // CrowdPosition in the level's spectator booths, so they sit outside
        // the Level hierarchy. Members are deactivated outright (other mods
        // patch RegisterCrowdPosition and may touch their renderers), the
        // manager is paused so it stops driving their animators, and members
        // registered while suppressed are deactivated as they spawn.
        private static readonly List<GameObject> _hiddenCrowdMembers = new List<GameObject>();
        private static CrowdManager _pausedCrowdManager;
        private static bool _crowdSuppressed;
        private static Harmony _crowdHarmony;
        private static FieldInfo _crowdMemberMapField;

        // ── Public API ─────────────────────────────────────────────────

        /// <summary>Hide every base-game renderer that makes the arena visible.</summary>
        public static void HideRenderers()
        {
            int hiddenBefore = _hiddenRenderers.Count;

            // Build the skip set once: everything that belongs to OUR
            // open-world platform spawn list.
            HashSet<EntityId> ownIds = BuildOwnInstanceIdSet(
                PuckAttackBehaviour.openWorldServerObjects,
                PuckAttackBehaviour.openWorldClientObjects);

            // 1. Arena root walk.
            Transform arenaRoot = FindArenaRoot();
            if (arenaRoot != null)
            {
                foreach (var r in arenaRoot.GetComponentsInChildren<Renderer>(true))
                    TryHideRenderer(r, ownIds);
            }
            else
            {
                Debug.LogWarning("[OWP] ArenaHider: no arena root found — skipping arena renderer walk.");
            }

            // 2. Every Goal in the scene (the goals are usually parented under
            //    the arena anyway, but Goal-rooted renderers can include extra
            //    cloth/frame nodes that aren't part of the arena root).  We
            //    also disable the Cloth so the net stops simulating.
            foreach (var goal in UnityEngine.Object.FindObjectsByType<Goal>(FindObjectsSortMode.None))
            {
                if (goal == null) continue;

                foreach (var r in goal.GetComponentsInChildren<Renderer>(true))
                    TryHideRenderer(r, ownIds);

                foreach (var cloth in goal.GetComponentsInChildren<Cloth>(true))
                {
                    if (cloth == null || !cloth.enabled) continue;
                    cloth.enabled = false;
                    _disabledCloths.Add(cloth);
                }
            }

            // 3. Scene-wide name pass.  The arena hangar / spectator crowd /
            //    bleachers in level_default are siblings of "arena", not
            //    children, so the root walk above misses them.  Match by the
            //    renderer's name AND its full transform path so we catch
            //    parents like "Hangar/Roof/MeshA" when only the parent is named.
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (r == null || !r.enabled) continue;
                if (_hiddenRenderers.Contains(r)) continue;
                if (!HasArenaShellName(r)) continue;

                TryHideRenderer(r, ownIds);
            }

            // 4. Crowd members (outside the Level hierarchy, see field notes).
            int crowd = HideCrowd();

            int delta = _hiddenRenderers.Count - hiddenBefore;
            Debug.Log("[OWP] ArenaHider: hid " + delta + " arena renderer(s) (+ "
                      + _disabledCloths.Count + " net cloth(s), " + crowd + " crowd member(s)) under root '"
                      + (arenaRoot != null ? arenaRoot.name : "none") + "'.");
        }

        private static int HideCrowd()
        {
            EnsureCrowdPatch();
            _crowdSuppressed = true;

            var mgr = UnityEngine.Object.FindAnyObjectByType<CrowdManager>();
            if (mgr != null && mgr.enabled)
            {
                mgr.enabled = false;
                _pausedCrowdManager = mgr;
            }

            int hidden = 0;
            foreach (var member in UnityEngine.Object.FindObjectsByType<CrowdMember>(FindObjectsInactive.Exclude))
                if (HideCrowdMember(member)) hidden++;
            return hidden;
        }

        private static bool HideCrowdMember(CrowdMember member)
        {
            if (member == null) return false;
            var go = member.gameObject;
            if (!go.activeSelf) return false;
            go.SetActive(false);
            _hiddenCrowdMembers.Add(go);
            return true;
        }

        private static void RestoreCrowd(out int members)
        {
            members = 0;
            _crowdSuppressed = false;
            foreach (var go in _hiddenCrowdMembers)
                if (go != null) { go.SetActive(true); members++; }
            _hiddenCrowdMembers.Clear();

            if (_pausedCrowdManager != null) _pausedCrowdManager.enabled = true;
            _pausedCrowdManager = null;
        }

        private static void EnsureCrowdPatch()
        {
            if (_crowdHarmony != null) return;
            try
            {
                var target = AccessTools.Method(typeof(CrowdManager), "RegisterCrowdPosition");
                _crowdMemberMapField = AccessTools.Field(typeof(CrowdManager), "crowdPositionMemberMap");
                if (target == null || _crowdMemberMapField == null)
                {
                    Debug.LogWarning("[OWP] ArenaHider: CrowdManager.RegisterCrowdPosition / crowdPositionMemberMap not found; late-spawned crowd won't be hidden.");
                    return;
                }
                _crowdHarmony = new Harmony("openworldpractice.arenahider.crowd");
                _crowdHarmony.Patch(target, postfix: new HarmonyMethod(typeof(ArenaHider), nameof(RegisterCrowdPositionPostfix)));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ArenaHider: crowd patch failed: " + ex.Message);
                _crowdHarmony = null;
            }
        }

        private static void RegisterCrowdPositionPostfix(CrowdManager __instance, CrowdPosition position)
        {
            if (!_crowdSuppressed || _crowdMemberMapField == null || position == null) return;
            try
            {
                var map = _crowdMemberMapField.GetValue(__instance) as Dictionary<CrowdPosition, CrowdMember>;
                if (map != null && map.TryGetValue(position, out var member))
                    HideCrowdMember(member);
            }
            catch { }
        }

        /// <summary>Removes the crowd patch (mod disable).</summary>
        public static void Unpatch()
        {
            if (_crowdHarmony == null) return;
            try { _crowdHarmony.UnpatchSelf(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] ArenaHider: crowd unpatch failed: " + ex.Message); }
            _crowdHarmony = null;
        }

        private static void TryHideRenderer(Renderer r, HashSet<EntityId> ownIds)
        {
            if (r == null || !r.enabled) return;
            if (ownIds.Contains(r.gameObject.GetEntityId())) return;
            if (IsExemptRenderer(r)) return;
            if (_hiddenRenderers.Contains(r)) return;

            r.enabled = false;
            _hiddenRenderers.Add(r);
        }

        /// <summary>
        /// True if this renderer (or any ancestor) is named like part of the
        /// arena shell that lives outside the arena/rink hierarchy: hangar
        /// roof, spectator crowd, stands, ceiling beams etc.  Used as a
        /// belt-and-suspenders pass over the arena-root walk.
        /// </summary>
        private static bool HasArenaShellName(Renderer r)
        {
            for (Transform t = r.transform; t != null; t = t.parent)
            {
                string n = t.name ?? string.Empty;
                if (n.Length == 0) continue;

                if (NameMatches(n, "hangar"))    return true;
                if (NameMatches(n, "hanger"))    return true;
                if (NameMatches(n, "crowd"))     return true;
                if (NameMatches(n, "spectator")) return true;
                if (NameMatches(n, "stand"))     return true;
                if (NameMatches(n, "seat"))      return true;
                if (NameMatches(n, "bleacher"))  return true;
                if (NameMatches(n, "rafter"))    return true;
                if (NameMatches(n, "ceiling"))   return true;
                if (NameMatches(n, "roof"))      return true;
                if (NameMatches(n, "scoreboard")) return true;
                if (NameMatches(n, "lamp"))       return true;
                // Arena overhead-light meshes.  Match prefixes (Light_, Lights_)
                // and exact stems instead of bare "light" — substring would
                // catch unrelated names like "highlight", "lightpole",
                // "Spotlight*", or modded-map objects.
                if (IsLightNodeName(n)) return true;
            }
            return false;
        }

        private static bool NameMatches(string name, string needle)
            => name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        // Word-stem-style match for "light" — bare substring would catch
        // "highlight", "lightpole" etc. on a modded map.  We accept:
        //   * the literal token "light" / "lights" (case-insensitive)
        //   * prefixes followed by a separator: "Light_", "Lights_",
        //     "Light.", "Light-", "Light "
        // The Stadium overhead-light hierarchy in level_default uses
        // "Lights" / "Light_*" naming per the decompile.
        private static bool IsLightNodeName(string n)
        {
            if (string.IsNullOrEmpty(n)) return false;
            if (n.Equals("light",  StringComparison.OrdinalIgnoreCase)) return true;
            if (n.Equals("lights", StringComparison.OrdinalIgnoreCase)) return true;
            if (StartsWithToken(n, "light_"))  return true;
            if (StartsWithToken(n, "lights_")) return true;
            if (StartsWithToken(n, "light."))  return true;
            if (StartsWithToken(n, "light-"))  return true;
            if (StartsWithToken(n, "light "))  return true;
            return false;
        }

        private static bool StartsWithToken(string s, string token)
            => s.StartsWith(token, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Disable colliders on the "Barrier" and "Ice" Unity layers across
        /// the whole scene, plus all goal frame/post/net colliders.  Skip
        /// our own platform colliders so the player still has ground.
        /// </summary>
        public static void DisableColliders()
        {
            int barrierLayer = BarrierLayer();
            int iceLayer    = LayerMask.NameToLayer("Ice");

            HashSet<EntityId> ownIds = BuildOwnInstanceIdSet(
                PuckAttackBehaviour.openWorldServerObjects,
                PuckAttackBehaviour.openWorldClientObjects);

            int disabledBefore = _disabledColliders.Count;
            int layerPass = 0, rootPass = 0, goalPass = 0;

            // 1. Layer-based pass — the reliable way to find the boards / ice
            //    floor (b1117 renamed the "Boards" collision layer to "Barrier").
            foreach (var c in UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsSortMode.None))
            {
                if (c == null || !c.enabled) continue;
                if (ownIds.Contains(c.gameObject.GetEntityId())) continue;

                int layer = c.gameObject.layer;
                bool onTargetLayer =
                    (barrierLayer >= 0 && layer == barrierLayer) ||
                    (iceLayer     >= 0 && layer == iceLayer);
                if (!onTargetLayer) continue;

                c.enabled = false;
                _disabledColliders.Add(c);
                layerPass++;
            }

            // 2. Arena-root hierarchy pass — the layer pass misses any wall
            //    collider NOT on the Barrier/Ice layer: the glass / plexiglass
            //    panels, bench / penalty-box shells, or any rink piece left on
            //    the Default layer.  Puck.OnCollisionDeferred lumps every
            //    non-Barrier, non-"Goal Post" surface into the "Ice" audio
            //    branch, so the game never tags these — but they're still solid
            //    and live under the same arena root HideRenderers already walks.
            //    Since HideRenderers made them invisible, an un-disabled one is
            //    exactly the "invisible wall you run into".  Mirror the renderer
            //    walk: disable every collider under the arena root.
            Transform arenaRoot = FindArenaRoot();
            if (arenaRoot != null)
            {
                foreach (var c in arenaRoot.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || !c.enabled) continue;
                    if (ownIds.Contains(c.gameObject.GetEntityId())) continue;
                    if (_disabledColliders.Contains(c)) continue;

                    c.enabled = false;
                    _disabledColliders.Add(c);
                    rootPass++;
                }
            }

            // 3. Goal frames / posts / net triggers — Goal hierarchies can sit
            //    outside the arena root, so scan them explicitly too.
            foreach (var goal in UnityEngine.Object.FindObjectsByType<Goal>(FindObjectsSortMode.None))
            {
                if (goal == null) continue;
                foreach (var c in goal.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || !c.enabled) continue;
                    if (ownIds.Contains(c.gameObject.GetEntityId())) continue;
                    if (_disabledColliders.Contains(c)) continue;

                    c.enabled = false;
                    _disabledColliders.Add(c);
                    goalPass++;
                }
            }

            int delta = _disabledColliders.Count - disabledBefore;
            Debug.Log("[OWP] ArenaHider: disabled " + delta + " arena collider(s) — "
                      + layerPass + " by layer (Barrier/Ice), " + rootPass
                      + " under arena root, " + goalPass + " goal. Layers: "
                      + SummarizeLayers(_disabledColliders, disabledBefore));
        }

        /// <summary>Reverse both <see cref="HideRenderers"/> and <see cref="DisableColliders"/>.</summary>
        public static void RestoreAll()
        {
            int rs = 0, cs = 0, cls = 0;

            foreach (var r in _hiddenRenderers)
                if (r != null) { r.enabled = true; rs++; }
            foreach (var c in _disabledColliders)
                if (c != null) { c.enabled = true; cs++; }
            foreach (var cloth in _disabledCloths)
                if (cloth != null) { cloth.enabled = true; cls++; }

            _hiddenRenderers.Clear();
            _disabledColliders.Clear();
            _disabledCloths.Clear();
            RestoreCrowd(out int crowd);

            Debug.Log("[OWP] ArenaHider: restored " + rs + " renderer(s), "
                      + cs + " collider(s), " + cls + " cloth(s), " + crowd + " crowd member(s).");
        }

        /// <summary>
        /// Belt-and-suspenders sweep: scan the whole scene for any disabled
        /// Barrier/Ice-layer colliders (plus any disabled arena-root and
        /// Goal-child colliders) and re-enable them, ignoring our own
        /// open-world platform GameObjects.
        /// Catches the cases where <see cref="RestoreAll"/>'s tracking list got
        /// cleared by a scene transition between <see cref="DisableColliders"/>
        /// and the eventual restore — without this, players /rinkreturn back
        /// to the rink and fall through the ice on a dedicated server.
        /// </summary>
        public static void ForceRestoreRinkColliders()
        {
            int barrierLayer = BarrierLayer();
            int iceLayer    = LayerMask.NameToLayer("Ice");

            HashSet<EntityId> ownIds = BuildOwnInstanceIdSet(
                PuckAttackBehaviour.openWorldServerObjects,
                PuckAttackBehaviour.openWorldClientObjects);

            int reEnabled = 0;

            // 1. Layer-based pass — re-enable anything on Barrier/Ice that we
            //    didn't author and that happens to be disabled.
            foreach (var c in UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsSortMode.None))
            {
                if (c == null) continue;
                if (c.enabled) continue;
                if (ownIds.Contains(c.gameObject.GetEntityId())) continue;

                int layer = c.gameObject.layer;
                bool onTargetLayer =
                    (barrierLayer >= 0 && layer == barrierLayer) ||
                    (iceLayer     >= 0 && layer == iceLayer);
                if (!onTargetLayer) continue;

                c.enabled = true;
                reEnabled++;
            }

            // 2. Arena-root hierarchy pass — re-enable any disabled collider
            //    under the rink root (glass / bench / Default-layer walls the
            //    layer pass above can't see).  Mirrors DisableColliders' root pass.
            Transform arenaRoot = FindArenaRoot();
            if (arenaRoot != null)
            {
                foreach (var c in arenaRoot.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null || c.enabled) continue;
                    if (ownIds.Contains(c.gameObject.GetEntityId())) continue;
                    c.enabled = true;
                    reEnabled++;
                }
            }

            // 3. Goal-rooted colliders — same logic but checks the Goal
            //    hierarchy explicitly since posts/triggers can live on layers
            //    we don't target above.
            foreach (var goal in UnityEngine.Object.FindObjectsByType<Goal>(FindObjectsSortMode.None))
            {
                if (goal == null) continue;
                foreach (var c in goal.GetComponentsInChildren<Collider>(true))
                {
                    if (c == null) continue;
                    if (c.enabled) continue;
                    if (ownIds.Contains(c.gameObject.GetEntityId())) continue;
                    c.enabled = true;
                    reEnabled++;
                }
            }

            Debug.Log("[OWP] ArenaHider: ForceRestoreRinkColliders re-enabled "
                      + reEnabled + " collider(s).");
        }

        // ── Internals ──────────────────────────────────────────────────

        /// <summary>
        /// Renderer skip rules.  Aggressive — only the minimap is exempt
        /// (it's a UI element, not part of the arena geometry).  Lights
        /// and the scoreboard *do* get hidden: the user wants the rink
        /// gone in its entirety, and Scoreboard.TurnOff() only kills the
        /// LED text, not the frame mesh.
        /// </summary>
        private static bool IsExemptRenderer(Renderer r)
        {
            string name = r.name ?? string.Empty;
            if (name.IndexOf("minimap", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // ── Arena root location ────────────────────────────────────────

        private static Transform FindArenaRoot()
        {
            // B1692: the arena is the "Level Default" scene object carrying the
            // Level component. Banners, the four hanging speaker rigs,
            // spectator booths, hangar, lights and scoreboards are its direct
            // children; "Rink" is just one sibling, so the name heuristic below
            // (which picked "Rink") left the rest visible. Its only colliders
            // are the rink boards/ice and the goals, the same set the layer and
            // goal passes already handle.
            var level = UnityEngine.Object.FindAnyObjectByType<Level>();
            if (level != null) return level.transform;

            Transform best = null;
            float bestScore = float.MinValue;

            foreach (var t in UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsSortMode.None))
            {
                if (t == null) continue;
                string name = t.name ?? string.Empty;
                if (name.Length == 0) continue;

                bool exactArena    = string.Equals(name, "arena", StringComparison.OrdinalIgnoreCase);
                bool exactRink     = string.Equals(name, "rink",  StringComparison.OrdinalIgnoreCase);
                bool containsArena = name.IndexOf("arena", StringComparison.OrdinalIgnoreCase) >= 0;
                bool containsRink  = name.IndexOf("rink",  StringComparison.OrdinalIgnoreCase) >= 0;

                if (!exactArena && !exactRink && !containsArena && !containsRink)
                    continue;

                // Skip our own custom arena instances.
                if (name.IndexOf("Custom",    StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("OWP",       StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("OpenWorld", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                float score = 0f;
                if      (exactArena)    score += 1200f;
                else if (exactRink)     score += 1100f;
                else if (containsArena) score += 700f;
                else if (containsRink)  score += 600f;

                if (t.parent == null) score += 200f;
                score += Mathf.Min(200f, t.GetComponentsInChildren<Renderer>(true).Length * 4f);

                int depth = 0;
                var p = t.parent;
                while (p != null) { depth++; p = p.parent; }
                score -= depth * 5f;

                if (score > bestScore) { bestScore = score; best = t; }
            }

            return best;
        }

        // ── Helpers ────────────────────────────────────────────────────

        // The rink-wall layer has been renamed back and forth across builds:
        // "Boards" (<= b897) -> "Barrier" (b1117 .. B1231) -> "Boards" (B1692).
        // NameToLayer returns -1 for an unknown name, which would make the
        // layer pass silently miss every wall, so take whichever exists.
        private static int BarrierLayer()
        {
            int layer = LayerMask.NameToLayer("Boards");
            return layer >= 0 ? layer : LayerMask.NameToLayer("Barrier");
        }

        // Compact "layerName xN" summary of the colliders added to the set on
        // this call (from startIndex onward).  Surfaces which Unity layers the
        // arena walls actually live on — the fast way to spot a stray wall on
        // an untargeted layer (e.g. a Default-layer glass panel, or a future
        // layer rename like Boards -> Barrier) straight from Puck.log.
        private static string SummarizeLayers(List<Collider> colliders, int startIndex)
        {
            var counts = new Dictionary<string, int>();
            for (int i = Mathf.Max(0, startIndex); i < colliders.Count; i++)
            {
                var c = colliders[i];
                if (c == null) continue;
                string ln = LayerMask.LayerToName(c.gameObject.layer);
                if (string.IsNullOrEmpty(ln)) ln = "layer#" + c.gameObject.layer;
                counts[ln] = counts.TryGetValue(ln, out var n) ? n + 1 : 1;
            }
            if (counts.Count == 0) return "(none)";

            var sb = new System.Text.StringBuilder();
            bool first = true;
            foreach (var kv in counts)
            {
                if (!first) sb.Append(", ");
                sb.Append(kv.Key).Append(" x").Append(kv.Value);
                first = false;
            }
            return sb.ToString();
        }

        private static HashSet<EntityId> BuildOwnInstanceIdSet(
            params List<GameObject>[] lists)
        {
            var ids = new HashSet<EntityId>();
            if (lists == null) return ids;

            foreach (var list in lists)
            {
                if (list == null) continue;
                foreach (var go in list)
                {
                    if (go == null) continue;
                    foreach (var t in go.GetComponentsInChildren<Transform>(true))
                        ids.Add(t.gameObject.GetEntityId());
                }
            }
            return ids;
        }
    }
}
