using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side component attached to every collider GameObject under the
    /// dartboard minigame prefab.  When an OWNED per-player puck contacts a
    /// collider:
    ///   1. Snaps the puck to the contact point + tiny inward offset,
    ///      zeroes velocity, flips it kinematic — i.e. sticks the puck
    ///      like a dart.  Position is held by the kinematic Rigidbody;
    ///      the puck is NOT parented to the dartboard (parenting would
    ///      cascade-destroy the puck if the dartboard is torn down by
    ///      /rinkreturn).
    ///   2. Drops a per-team "hit marker" (small team-tinted sphere)
    ///      at the contact point as a permanent record of the hit, even
    ///      after the puck is later retrieved via /owp_spawn.
    ///
    /// Vanilla face-off pucks (no per-player owner) are ignored entirely
    /// — the unstick path goes through PerPlayerConfigManager which only
    /// handles owned pucks, so sticking an un-owned puck would glue it
    /// to the board with no way out until /clearobjects.
    ///
    /// Scoring uses the per-segment material naming convention authored
    /// in the bundle:
    ///   "1".."20"       single (white/black main pie slice)
    ///   "1a".."40a"     double (outer ring) — numeric prefix IS the
    ///                   doubled value (e.g. "40a" = double 20)
    ///   "1b".."60b"     triple (inner ring) — numeric prefix is the
    ///                   tripled value (e.g. "60b" = triple 20)
    ///   "25c"           outer bull (green centre ring)
    ///   "50c"           bullseye (red centre dot)
    /// Any other / unrecognised name (e.g. board frame, miss zone) → 0.
    /// <see cref="ScoreForMaterial"/> just parses the leading-digit
    /// prefix on the matched collider's renderer.sharedMaterial.name,
    /// so there's no per-segment registration table to drift out of sync
    /// with the artist's authored names.
    /// </summary>
    public class DartBoardSticker : MonoBehaviour
    {
        private const float StickInsetMeters = 0.02f;

        // Fraction of the dartboard's combined-collider radius that
        // counts as "in-play" (centred on the board's transform).
        // A contact more than this fraction × max-extent from the
        // centre is treated as "missed the board" — the stick path
        // is skipped, the puck stays in motion, and the per-frame
        // past-board MISS check in DartsDuel.TickMissDetection
        // catches it.  Tunable; user requested 0.5 to start.
        private const float InPlayRadiusFraction = 0.5f;
        // Cached max-radius of the dartboard's combined collider
        // bounds, computed lazily on first contact.  Negative until
        // populated.  Cleared on world teardown via
        // <see cref="ResetCachedBoardRadius"/>.
        private static float _cachedBoardRadius = -1f;

        // Marker visual size + offset.  Small enough to read as a dart
        // head; offset away from the surface a fraction more than the
        // puck's stick inset so the marker visibly sits on the board's
        // face, not embedded behind the puck.
        private const float MarkerDiameterMeters = 0.08f;
        private const float MarkerSurfaceOffset  = 0.01f;

        // Round length for the per-team marker cap.  Every Nth hit by
        // a team wipes the team's previous markers but keeps the new
        // one as a carry-over into the next round.  Caps visible
        // markers per team at HitsPerRound - 1 = 3.
        private const int HitsPerRound = 4;

        // Per-TEAM marker tracking.  Each team rolls its own counter,
        // both teams' markers can coexist on the dartboard.
        // PlayerTeam.None gets its own bucket so spectator / pre-team-
        // select hits aren't silently dropped.
        private static readonly Dictionary<PlayerTeam, List<ushort>> _markersByTeam
            = new Dictionary<PlayerTeam, List<ushort>>();
        private static readonly Dictionary<PlayerTeam, int> _hitsByTeam
            = new Dictionary<PlayerTeam, int>();

        // Per-DUEL marker tracking, keyed by THROWING CLIENT ID.
        // Each player gets their own rolling batch of up to
        // MaxMarkersPerBatch markers.  Once their batch reaches the
        // cap, the snapshot is handed off to a delayed-despawn
        // coroutine (so the player can see their 3-dart cluster for
        // BatchLingerSec) and the player's batch slot is wiped so the
        // next dart they throw starts a fresh batch.
        //
        // Why per-player instead of per-team or one flat list:
        //   - Per-team would lump duellists on the same team together
        //     (1v1 duels are 1v1, but the rest of the mod tolerates
        //     same-team play).
        //   - One flat list (the old behaviour) made an opponent's
        //     throw count toward your batch cap.
        // Cleared wholesale by ClearDuelMarkers on duel cancel /
        // disconnect; _markersByTeam sits dormant during the duel.
        private const int   MaxMarkersPerBatch = 3;
        private const float BatchLingerSec     = 5f;
        private static readonly Dictionary<ulong, List<ushort>> _duelMarkersByPlayer
            = new Dictionary<ulong, List<ushort>>();
        // Every live marker propId currently on the board, regardless
        // of whether it's still in a pending per-player batch or it's
        // been snapshotted and is mid-linger waiting for its coroutine
        // to despawn it.  Used by ClearAllMarkersImmediate at the start
        // of every new duel so a recently-cancelled duel's lingering
        // cluster can't bleed into the next game.
        private static readonly HashSet<ushort> _allLiveMarkers = new HashSet<ushort>();

        // Active delayed-despawn coroutine handles.  ScheduleDespawn adds,
        // the coroutine removes itself on completion, and
        // ClearAllMarkersImmediate stops them all so a new duel starting
        // inside the 5-second linger window doesn't have pending coroutines
        // fire BroadcastPropDespawn for markers that were already wiped (or
        // whose propIds have rolled around to a fresh marker).
        private static readonly List<Coroutine> _pendingDespawnCoroutines = new List<Coroutine>();

        void OnCollisionEnter(Collision collision)
        {
            if (!NetworkRoles.IsServer) return;
            if (collision == null || collision.rigidbody == null) return;

            Puck puck = collision.rigidbody.GetComponentInParent<Puck>();
            if (puck == null || puck.Rigidbody == null) return;
            if (puck.GetComponent<StuckPuckMarker>() != null) return;   // already stuck

            // Ownership check first — un-owned (face-off) pucks would
            // glue with no unstick path.
            ulong ownerId = ResolveOwner(puck);
            if (ownerId == ulong.MaxValue) return;

            if (collision.contactCount <= 0) return;
            ContactPoint best = collision.GetContact(0);
            Vector3 contact = best.point;
            Vector3 normal  = best.normal;
            Vector3 stickPos = contact - normal * StickInsetMeters;

            // ── Score lookup FIRST, before any stick decision ──────────
            // We need to know whether this contact landed on a scoring
            // segment (single / double / triple / bull) before
            // committing to sticking the puck — frame hits (score=0)
            // during an active duel let the puck slide off so they
            // get caught by the past-board / fall-off MISS check
            // instead of glueing the dart to the outer ring with a
            // confusing "0 points stuck on the board" state.
            DartScore hitScore = ScoreForContact(collision.collider, contact, normal,
                                                  GetComponent<Renderer>());
            int points = hitScore.Points;
            bool isDouble = hitScore.IsDouble;

            // ── Decide whether this hit places a marker ───────────────
            // During an active duel, ONLY the active-turn duellist's
            // hits leave markers AND score.  Outside a duel, the per-team
            // rolling-cap-of-3 logic applies.
            bool inDuel = DartsDuel.IsActive;
            bool placeMarker = inDuel ? DartsDuel.IsThrowersTurn(ownerId) : true;
            if (!placeMarker) return;

            // Edge / frame hits during an active duel: do NOT stick.
            // Skip the kinematic snap so the puck keeps moving — it
            // will slide / fall off the board's bottom edge and
            // DartsDuel.TickMissDetection will register the MISS via
            // the past-board / fall-off check.  The chat-only echo
            // ("Wait Xs before throwing again." or similar) still
            // fires via the deferred /owp_spawn flow.  Outside a
            // duel we keep the legacy "stick on any contact" so
            // casual-practice darts still mark the board even on
            // 0-point grazes.
            if (inDuel && points == 0) return;

            // ── Stick the puck ────────────────────────────────────────
            var rb = puck.Rigidbody;
            bool wasKinematic = rb.isKinematic;
            rb.linearVelocity  = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic     = true;
            rb.position        = stickPos;

            var stuckMarker = puck.gameObject.AddComponent<StuckPuckMarker>();
            stuckMarker.Captured(wasKinematic);

            // Cross-cutting last-touch-in-queue gate.  When active, a
            // dart whose owner's last own touch happened outside the
            // darts queue area is silently voided — no marker, no
            // score, no turn advance.  Closes the chase-and-tap exploit
            // where a player tips a slow puck into a 60-segment after
            // release.  Outside a duel the marker placement is free-form
            // and the gate doesn't apply.
            if (inDuel && !LastTouchGate.Passes(puck, ownerId, MyPuckMod.Lobby.LobbyKind.DartsDuel))
            {
                DartsDuel.FireRetryFlash(ownerId);
                return;
            }

            Vector3 markerPos    = contact + normal * MarkerSurfaceOffset;
            Quaternion markerRot = Quaternion.LookRotation(normal);
            ushort propId        = PuckAttackBehaviour._nextPropId++;
            SpawnLocalMarker(propId, markerPos, markerRot, ownerId);
            Net.OpenWorldNetworkSync.BroadcastPropSpawn(
                propId, Net.PropType.DartMarker, markerPos, markerRot,
                MarkerDiameterMeters, ownerId);

            if (inDuel)
            {
                // Append to THIS thrower's current batch.  At the cap
                // (3rd dart), snapshot the batch, schedule its delayed
                // despawn, and reset the player's slot so the next
                // dart begins a fresh batch.  Per-player isolation
                // means an opponent's throws don't count toward your
                // 3-dart cap.
                _allLiveMarkers.Add(propId);
                if (!_duelMarkersByPlayer.TryGetValue(ownerId, out var batch))
                {
                    batch = new List<ushort>(MaxMarkersPerBatch);
                    _duelMarkersByPlayer[ownerId] = batch;
                }
                batch.Add(propId);

                if (batch.Count >= MaxMarkersPerBatch)
                {
                    var snapshot = new List<ushort>(batch);
                    batch.Clear();
                    ScheduleDespawn(snapshot, BatchLingerSec);
                }

                // Hand the parsed score + double flag to the duel
                // state machine.  IsDouble is needed for tournament
                // double-out finish detection (must land the last
                // dart on a double or bullseye).
                try { DartsDuel.OnScoringHit(ownerId, points, isDouble); } catch (System.Exception ex)
                { Debug.LogWarning("[OWP] DartsDuel.OnScoringHit threw: " + ex.Message); }
                return;
            }

            // Non-duel: rolling-cap-of-3 per-team.  Track in the
            // global _allLiveMarkers set too so ClearAllMarkersImmediate
            // (fired at the start of every new duel) can wipe these
            // casual-practice markers along with the duel batches.
            _allLiveMarkers.Add(propId);
            PlayerTeam team = ResolveTeam(ownerId);
            if (!_markersByTeam.TryGetValue(team, out var list))
            {
                list = new List<ushort>(HitsPerRound);
                _markersByTeam[team] = list;
            }
            list.Add(propId);

            _hitsByTeam.TryGetValue(team, out int hits);
            hits++;
            _hitsByTeam[team] = hits;

            if (hits >= HitsPerRound)
            {
                ushort keep = list[list.Count - 1];
                var inst = PuckAttackBehaviour.Instance;
                for (int i = 0; i < list.Count - 1; i++)
                {
                    if (inst != null) inst.ApplyPropDespawnClientSide(list[i]);
                    Net.OpenWorldNetworkSync.BroadcastPropDespawn(list[i]);
                }
                list.Clear();
                list.Add(keep);
                _hitsByTeam[team] = 1;
            }
        }

        /// <summary>
        /// Compute (and cache) the dartboard's in-play radius from
        /// the combined bounds of every collider under
        /// <paramref name="boardRoot"/>.  We use the maximum of the
        /// X / Y extents (the board's face plane axes) so the gate
        /// works regardless of how the board is oriented in world
        /// space.  Multiplied by <see cref="InPlayRadiusFraction"/>
        /// to get the user-tunable inner zone.  Returns 0 if the
        /// board has no colliders (unreachable in normal spawn).
        /// </summary>
        private static float GetInPlayRadius(GameObject boardRoot)
        {
            if (_cachedBoardRadius >= 0f) return _cachedBoardRadius * InPlayRadiusFraction;
            Bounds? combined = null;
            foreach (var c in boardRoot.GetComponentsInChildren<Collider>(true))
            {
                if (c == null) continue;
                var b = c.bounds;
                if (combined.HasValue)
                {
                    var v = combined.Value;
                    v.Encapsulate(b);
                    combined = v;
                }
                else combined = b;
            }
            if (!combined.HasValue) { _cachedBoardRadius = 0f; return 0f; }
            Vector3 ext = combined.Value.extents;
            _cachedBoardRadius = Mathf.Max(ext.x, ext.y);
            return _cachedBoardRadius * InPlayRadiusFraction;
        }

        /// <summary>
        /// Invalidate the cached board radius.  Called from
        /// open-world teardown so a future re-spawn (e.g.
        /// /worldreturn followed by /openworld) recomputes from the
        /// new dartboard instance's bounds.
        /// </summary>
        public static void ResetCachedBoardRadius()
        {
            _cachedBoardRadius = -1f;
        }

        /// <summary>
        /// Result of resolving a dartboard hit to a points value.
        /// Carries the IsDouble flag separately because real darts
        /// double-out rules need to know whether the FINISHING dart
        /// landed on a double — and "60" (triple 20) vs "40" (double
        /// 20) is otherwise indistinguishable from the points alone.
        /// IsDouble is true for both:
        ///   - the outer double ring (material suffix "a")
        ///   - the bullseye (material "50c"), which counts as
        ///     "double bull" in tournament double-out rules
        /// IsDouble is false for singles, triples, outer bull (25),
        /// and misses (Points == 0).
        /// </summary>
        public struct DartScore
        {
            public int  Points;
            public bool IsDouble;
            public static DartScore Miss => new DartScore { Points = 0, IsDouble = false };
            public static DartScore Of(int points, bool isDouble)
                => new DartScore { Points = points, IsDouble = isDouble };
        }

        /// <summary>
        /// Parse a dartboard segment material name into a point value.
        /// Convention (artist-authored):
        ///   "1".."20"     → that number (single segment)
        ///   "Na" (1..40)  → N (double ring — numeric prefix already
        ///                   reflects the doubled value, e.g. "40a" = 40)
        ///   "Nb" (1..60)  → N (triple ring — same idea, e.g. "60b" = 60)
        ///   "25c"         → 25 (outer bull)
        ///   "50c"         → 50 (bullseye)
        ///   anything else → 0
        /// Case-insensitive; strips Unity's runtime "(Instance)" suffix.
        /// </summary>
        public static int ScoreForMaterial(string matName)
        {
            ScoreForMaterialInternal(matName, out int p, out _);
            return p;
        }

        // Internal form that also tells us whether the matched material
        // is a DOUBLE — used for double-out finish detection.  "a"
        // suffix = double ring, "50c" = bullseye (double bull).  Triple
        // ("b") and outer bull ("25c") are NOT doubles.
        private static void ScoreForMaterialInternal(string matName, out int points, out bool isDouble)
        {
            points = 0; isDouble = false;
            if (string.IsNullOrEmpty(matName)) return;
            string n = matName.Trim().ToLowerInvariant();
            if (n.EndsWith(" (instance)"))
                n = n.Substring(0, n.Length - 11).TrimEnd();

            int end = 0;
            while (end < n.Length && n[end] >= '0' && n[end] <= '9') end++;
            if (end == 0) return;

            char suf = '\0';
            if (end < n.Length)
            {
                if (end + 1 != n.Length) return;
                suf = n[end];
                if (suf != 'a' && suf != 'b' && suf != 'c') return;
            }

            if (!int.TryParse(n.Substring(0, end), out int val)) return;
            points = val;
            // "a" = double ring.  "50c" = bullseye (double bull in
            // double-out tournament rules).  Everything else (single,
            // triple, outer bull 25c) is not a double.
            isDouble = (suf == 'a') || (suf == 'c' && val == 50);
        }

        /// <summary>
        /// Resolve the score value for a specific contact point on a
        /// dartboard collider.  Three-step lookup so it works across
        /// the various ways the artist might author the dartboard:
        ///
        ///   1. <b>Per-segment renderer</b> — if the collider's own
        ///      GameObject has a renderer with EXACTLY ONE named
        ///      material, use that (each segment is its own GO).
        ///
        ///   2. <b>Submesh raycast</b> — single mesh with one submesh
        ///      per scoring zone.  Raycast back along the contact normal,
        ///      get triangleIndex, map to submesh, read the matching
        ///      material name.  Requires the mesh to be Read/Write
        ///      enabled in import settings AND the MeshCollider to be
        ///      non-convex.
        ///
        ///   3. <b>Polar lookup (geometric)</b> — fallback when the
        ///      mesh isn't readable / the collider is convex / the
        ///      raycast misses.  Project the contact onto the board's
        ///      face plane (relative to <see cref="PuckAttackBehaviour.DartBoardServerObj"/>),
        ///      convert to polar coords, and map angle → segment
        ///      number + radius → ring (single / double / triple /
        ///      outer-bull / bullseye) using the standard dartboard
        ///      layout.  Doesn't need the mesh to be readable.
        /// </summary>
        private static DartScore ScoreForContact(Collider hitCollider, Vector3 contact, Vector3 normal,
                                                  Renderer renderer)
        {
            // Step 1: per-segment.  Only trust this when there's
            // exactly ONE named material — otherwise we're in the
            // multi-submesh case and need the spatial lookup.
            DartScore singleMat = ScoreFromSingleMaterial(renderer);
            if (singleMat.Points > 0)
            {
                Debug.Log("[OWP] DartBoardSticker: single-material score=" + singleMat.Points
                          + (singleMat.IsDouble ? " (DOUBLE)" : ""));
                return singleMat;
            }

            // Step 2: submesh raycast — true material-based lookup.
            // Requires the dartboard mesh to be Read/Write enabled in
            // Unity import settings; logs once on first failure.
            DartScore submesh = ScoreFromSubmeshRaycast(hitCollider, contact, normal, renderer);
            if (submesh.Points > 0)
            {
                Debug.Log("[OWP] DartBoardSticker: submesh-raycast score=" + submesh.Points
                          + (submesh.IsDouble ? " (DOUBLE)" : ""));
                return submesh;
            }

            // Step 3: polar lookup (geometric fallback) — guesses
            // segment + ring from the contact point's polar coords on
            // the dartboard face.  Doesn't read any materials, so the
            // IsDouble flag is derived from the ring instead.
            DartScore polar = ScoreFromPolarLookup(contact, normal);
            Debug.Log("[OWP] DartBoardSticker: polar-lookup score=" + polar.Points
                      + (polar.IsDouble ? " (DOUBLE)" : "")
                      + " (contact=" + contact + " normal=" + normal + ")");
            return polar;
        }

        // Returns the score+isDouble if the renderer has exactly ONE
        // scoring material (per-segment authoring); Miss otherwise.
        // Two-material setups (e.g. "20" + "black" base) are still
        // allowed — we just need exactly one to PARSE to a scoring value.
        private static DartScore ScoreFromSingleMaterial(Renderer r)
        {
            if (r == null) return DartScore.Miss;
            var mats = r.sharedMaterials;
            if (mats == null) return DartScore.Miss;
            int hits = 0, onlyPts = 0; bool onlyDbl = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                ScoreForMaterialInternal(mats[i].name, out int p, out bool d);
                if (p > 0)
                {
                    hits++;
                    onlyPts = p; onlyDbl = d;
                    if (hits > 1) return DartScore.Miss;
                }
            }
            return hits == 1 ? DartScore.Of(onlyPts, onlyDbl) : DartScore.Miss;
        }

        // Step 1: raycast at the contact to find the triangle index,
        // map to submesh, look up that submesh's material name.  Returns
        // 0 if the raycast misses, the mesh isn't readable, or the
        // resolved material name doesn't parse to a scoring value.
        // One-shot log gate so the "mesh not readable" warning doesn't
        // spam every hit.  Reset by ClearAllMarkerTracking on world
        // tear-down so the next session re-warns if the bundle is
        // still unreadable.
        private static bool _warnedMeshNotReadable;

        private static DartScore ScoreFromSubmeshRaycast(Collider hitCollider, Vector3 contact, Vector3 normal,
                                                          Renderer renderer)
        {
            var meshCol = hitCollider as MeshCollider;
            if (meshCol == null || meshCol.sharedMesh == null) return DartScore.Miss;
            if (renderer == null) return DartScore.Miss;
            if (!meshCol.sharedMesh.isReadable)
            {
                if (!_warnedMeshNotReadable)
                {
                    _warnedMeshNotReadable = true;
                    Debug.LogWarning("[OWP] DartBoardSticker: dartboard mesh '"
                        + meshCol.sharedMesh.name + "' is NOT Read/Write enabled — "
                        + "submesh-raycast scoring disabled, falling back to geometric polar lookup.  "
                        + "Enable Read/Write on the mesh in Unity import settings + re-bundle to "
                        + "score from material names instead of the standard-dartboard layout guess.");
                }
                return DartScore.Miss;
            }

            Vector3 origin = contact + normal * 0.05f;
            Ray ray = new Ray(origin, -normal);

            var hits = Physics.RaycastAll(ray, 0.2f, ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                if (hits[i].collider != hitCollider) continue;
                int triIdx = hits[i].triangleIndex;
                if (triIdx < 0) return DartScore.Miss;
                int submeshIdx = SubmeshIndexForTriangle(meshCol.sharedMesh, triIdx);
                if (submeshIdx < 0) return DartScore.Miss;
                var mats = renderer.sharedMaterials;
                if (mats == null || submeshIdx >= mats.Length || mats[submeshIdx] == null) return DartScore.Miss;
                ScoreForMaterialInternal(mats[submeshIdx].name, out int p, out bool d);
                return DartScore.Of(p, d);
            }
            return DartScore.Miss;
        }

        // Walk the mesh's submesh descriptors and find which submesh
        // owns the given triangle.  Returns -1 if no submesh range
        // contains the triangle (shouldn't happen on a well-formed mesh).
        private static int SubmeshIndexForTriangle(Mesh mesh, int triangleIndex)
        {
            int triStartAbs = triangleIndex * 3;
            int count = mesh.subMeshCount;
            for (int i = 0; i < count; i++)
            {
                var sm = mesh.GetSubMesh(i);
                if (triStartAbs >= sm.indexStart && triStartAbs < sm.indexStart + sm.indexCount)
                    return i;
            }
            return -1;
        }

        // ── Polar lookup (geometric fallback) ─────────────────────────
        //
        // Standard 20-segment dartboard layout, going CLOCKWISE from the
        // top (12 o'clock position).  Index 0 is the segment at the top.
        // Order: 20 at top, then 1, 18, 4, 13, 6, 10, 15, 2, 17 around
        // to the bottom, then 3, 19, 7, 16, 8, 11, 14, 9, 12, 5 back up.
        private static readonly int[] SegmentOrderClockwiseFromTop = new int[]
        {
            20, 1, 18, 4, 13, 6, 10, 15, 2, 17,
             3, 19,  7, 16,  8, 11, 14,  9, 12,  5
        };

        // Radii are expressed as FRACTIONS of the dartboard's visible
        // half-extent (from board centre to outer rim).  We derive the
        // half-extent at runtime from the DartBoardServerObj bounds —
        // works regardless of how big the artist scaled the prefab.
        private const float BullseyeRadiusFrac    = 0.04f;   // inside bullseye (50c)
        private const float OuterBullRadiusFrac   = 0.10f;   // inside outer bull (25c)
        private const float TripleInnerRadiusFrac = 0.58f;   // single → triple
        private const float TripleOuterRadiusFrac = 0.66f;   // triple → single
        private const float DoubleInnerRadiusFrac = 0.94f;   // single → double
        // > 1.0 is off the board (score 0).

        private static DartScore ScoreFromPolarLookup(Vector3 contact, Vector3 normal)
        {
            // World-space lookup — much more robust than local-space.
            // We don't depend on the prefab's local axes; the contact
            // normal IS the "out of face" direction, and we build the
            // face's up + right axes from it via cross products against
            // world up.
            //
            // Board centre: use the dartboard root renderer's world
            // bounds.  More accurate than transform.position (the
            // prefab origin can be anywhere — leg base, root pivot, etc).
            var board = PuckAttackBehaviour.DartBoardServerObj;
            if (board == null) return DartScore.Miss;

            // Find the renderer with the most submeshes (= the actual
            // face mesh with all the segment materials, vs the leg /
            // stand renderers).  Its world bounds give us the face's
            // centre and rim radius.
            Renderer faceRend = FindFaceRenderer(board);
            if (faceRend == null) return DartScore.Miss;

            Bounds wb = faceRend.bounds;
            Vector3 boardCenter = wb.center;

            // Build face-plane basis from the normal.  faceRight is
            // `cross(faceUp, n)` not `cross(n, faceUp)` — the latter
            // gives the LEFT side of the board (from the thrower's POV)
            // because `cross(+Z, +Y) = -X` for a board facing +Z, which
            // is the player's left.  The thrower's right is +X for that
            // same board, and `cross(+Y, +Z) = +X`.  Using the wrong
            // direction here mirrors every segment lookup across the
            // vertical axis: hits to the right of centre get scored as
            // their opposite-side segment (e.g. 17 reads as 19, 5 as 1).
            Vector3 n = normal.normalized;
            Vector3 faceUp = Vector3.up - Vector3.Dot(Vector3.up, n) * n;
            if (faceUp.sqrMagnitude < 0.0001f) faceUp = Vector3.forward;   // edge case: board face is horizontal
            faceUp.Normalize();
            Vector3 faceRight = Vector3.Cross(faceUp, n).normalized;

            // Project the contact (relative to board centre) onto the
            // face plane and decompose along faceUp / faceRight.
            Vector3 rel = contact - boardCenter;
            rel = rel - Vector3.Dot(rel, n) * n;
            float yOnFace = Vector3.Dot(rel, faceUp);
            float xOnFace = Vector3.Dot(rel, faceRight);

            // Half-extent on the face: project the world AABB extents
            // onto each face axis and take the max.  This works for
            // any prefab orientation.
            Vector3 ext = wb.extents;
            float halfExtentRight = Mathf.Abs(faceRight.x) * ext.x
                                  + Mathf.Abs(faceRight.y) * ext.y
                                  + Mathf.Abs(faceRight.z) * ext.z;
            float halfExtentUp    = Mathf.Abs(faceUp.x)    * ext.x
                                  + Mathf.Abs(faceUp.y)    * ext.y
                                  + Mathf.Abs(faceUp.z)    * ext.z;
            float halfExtent = Mathf.Max(halfExtentRight, halfExtentUp);
            if (halfExtent <= 0.0001f) return DartScore.Miss;

            float r = Mathf.Sqrt(xOnFace * xOnFace + yOnFace * yOnFace) / halfExtent;

            Debug.Log("[OWP] PolarLookup contact=" + contact
                      + " boardCenter=" + boardCenter
                      + " faceUp=" + faceUp + " faceRight=" + faceRight
                      + " xOnFace=" + xOnFace.ToString("F2") + " yOnFace=" + yOnFace.ToString("F2")
                      + " halfExtent=" + halfExtent.ToString("F2")
                      + " (right=" + halfExtentRight.ToString("F2") + " up=" + halfExtentUp.ToString("F2") + ")"
                      + " r=" + r.ToString("F2"));

            if (r >= 1.00f) return DartScore.Miss;

            // Bull / outer bull short-circuit (radius-only).
            // Bullseye counts as a DOUBLE under tournament double-out
            // rules; outer bull (25) does not.
            if (r <= BullseyeRadiusFrac)   return DartScore.Of(50, true);
            if (r <= OuterBullRadiusFrac)  return DartScore.Of(25, false);

            float angleDeg = Mathf.Atan2(xOnFace, yOnFace) * Mathf.Rad2Deg;
            if (angleDeg < 0f) angleDeg += 360f;

            int segIdx = ((int)((angleDeg + 9f) / 18f)) % 20;
            int segNum = SegmentOrderClockwiseFromTop[segIdx];

            // Ring lookup.  Double rings count as doubles for finish.
            if (r >= DoubleInnerRadiusFrac && r < 1.00f)                 return DartScore.Of(segNum * 2, true);
            if (r >= TripleInnerRadiusFrac && r < TripleOuterRadiusFrac) return DartScore.Of(segNum * 3, false);
            return DartScore.Of(segNum, false);   // single
        }

        // Picks the renderer most likely to be the dartboard's circular
        // face: highest submesh count (the segment materials each
        // occupy one submesh).  Falls back to the first renderer found
        // when nothing has multiple submeshes.
        private static Renderer FindFaceRenderer(GameObject root)
        {
            Renderer best = null;
            int bestCount = -1;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                int cnt = r.sharedMaterials != null ? r.sharedMaterials.Length : 0;
                if (cnt > bestCount) { best = r; bestCount = cnt; }
            }
            return best;
        }

        private static PlayerTeam ResolveTeam(ulong clientId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            return p != null ? p.Team : PlayerTeam.None;
        }

        private static ulong ResolveOwner(Puck puck)
        {
            var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
            return owner != null ? owner.OwnerClientId : ulong.MaxValue;
        }

        private static void SpawnLocalMarker(ushort propId, Vector3 pos, Quaternion rot, ulong ownerId)
        {
            if (!NetworkRoles.ShouldRenderVisuals) return;
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null) return;
            inst.ApplyPropSpawnClientSide(propId, Net.PropType.DartMarker, pos, rot,
                                           MarkerDiameterMeters, ownerId);
        }

        // ── External hooks ─────────────────────────────────────────────

        public static void ClearAllMarkerTracking()
        {
            _markersByTeam.Clear();
            _hitsByTeam.Clear();
            _duelMarkersByPlayer.Clear();
            _allLiveMarkers.Clear();
            _warnedMeshNotReadable = false;
        }

        /// <summary>
        /// Wipe every live marker on the board IMMEDIATELY (no linger),
        /// regardless of which player placed it or whether it's still
        /// in a pending per-player batch or already mid-linger from a
        /// previously-completed batch.  Called by <see cref="DartsDuel"/>
        /// at the start of every new duel so a recently-cancelled duel's
        /// cluster (which can be in its 5-second linger) doesn't bleed
        /// into the new game.
        /// </summary>
        public static void ClearAllMarkersImmediate()
        {
            // Wipe ALL tracking dictionaries so the next duel starts
            // from a clean slate — both the duel batches AND the
            // casual non-duel rolling state.  Without resetting
            // _markersByTeam, the next duel's first hits could
            // immediately trigger the per-team rolling cap from
            // stale counters carried over from casual practice.
            _duelMarkersByPlayer.Clear();
            _markersByTeam.Clear();
            _hitsByTeam.Clear();

            // Cancel any in-flight delayed-despawn coroutines first.  Their
            // captured `ids` lists still hold propIds from the previous duel
            // — letting them fire later would broadcast despawns for markers
            // that may now be reassigned to the new duel's hits.
            CancelPendingDespawnCoroutines();

            if (_allLiveMarkers.Count == 0) return;
            var snapshot = new List<ushort>(_allLiveMarkers);
            _allLiveMarkers.Clear();
            DespawnMarkerSnapshot(snapshot);
        }

        private static void CancelPendingDespawnCoroutines()
        {
            if (_pendingDespawnCoroutines.Count == 0) return;
            var inst = PuckAttackBehaviour.Instance;
            if (inst != null)
            {
                foreach (var co in _pendingDespawnCoroutines)
                    if (co != null) inst.StopCoroutine(co);
            }
            _pendingDespawnCoroutines.Clear();
        }

        // Called from DartsDuel on cancel / disconnect / win.  Wipes
        // EVERY player's lingering markers with a brief delay so the
        // final dart cluster is still visible for a beat before the
        // board clears.
        public static void ClearDuelMarkers()
        {
            if (_duelMarkersByPlayer.Count == 0) return;
            var all = new List<ushort>();
            foreach (var kvp in _duelMarkersByPlayer)
                if (kvp.Value != null) all.AddRange(kvp.Value);
            _duelMarkersByPlayer.Clear();
            if (all.Count == 0) return;
            ScheduleDespawn(all, BatchLingerSec);
        }

        // Schedule a snapshot of marker propIds for delayed despawn.
        // Falls back to synchronous despawn if PuckAttackBehaviour
        // isn't around to host the coroutine (mid-teardown / pre-init).
        private static void ScheduleDespawn(List<ushort> ids, float delay)
        {
            if (ids == null || ids.Count == 0) return;
            var inst = PuckAttackBehaviour.Instance;
            if (inst == null || !inst.isActiveAndEnabled)
            {
                DespawnMarkerSnapshot(ids);
                return;
            }
            // The coroutine reference is recorded so ClearAllMarkersImmediate
            // can stop pending ones.  The coroutine removes its own handle
            // on natural completion so the list doesn't grow unbounded
            // across many duels.
            Coroutine handle = null;
            handle = inst.StartCoroutine(DelayedDespawnCoroutine(ids, delay, () => handle));
            _pendingDespawnCoroutines.Add(handle);
        }

        private static System.Collections.IEnumerator DelayedDespawnCoroutine(
            List<ushort> ids, float delay, System.Func<Coroutine> selfRef)
        {
            yield return new UnityEngine.WaitForSeconds(delay);
            var self = selfRef != null ? selfRef() : null;
            if (self != null) _pendingDespawnCoroutines.Remove(self);
            DespawnMarkerSnapshot(ids);
        }

        private static void DespawnMarkerSnapshot(List<ushort> ids)
        {
            var inst = PuckAttackBehaviour.Instance;
            foreach (ushort propId in ids)
            {
                _allLiveMarkers.Remove(propId);
                if (inst != null) inst.ApplyPropDespawnClientSide(propId);
                Net.OpenWorldNetworkSync.BroadcastPropDespawn(propId);
            }
        }
    }

    /// <summary>
    /// Lightweight tag added to a puck by <see cref="DartBoardSticker"/>
    /// when it sticks.  Release() restores the captured pre-stick
    /// isKinematic state and destroys the tag.
    /// </summary>
    public class StuckPuckMarker : MonoBehaviour
    {
        private bool _origKinematic;
        private bool _captured;

        internal void Captured(bool wasKinematic)
        {
            _origKinematic = wasKinematic;
            _captured = true;
        }

        public void Release()
        {
            if (!_captured) { Destroy(this); return; }
            var rb = GetComponent<Rigidbody>();
            if (rb == null) rb = GetComponentInChildren<Rigidbody>();
            if (rb != null) rb.isKinematic = _origKinematic;
            Destroy(this);
        }
    }
}
