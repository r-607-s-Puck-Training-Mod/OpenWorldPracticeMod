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
    /// <see cref="ScoreForMaterialInternal"/> just parses the leading-
    /// digit prefix on the matched collider's renderer.sharedMaterial.name,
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
        // head.  The offset pushes the marker CENTRE out from the contact
        // point by a hair more than the sphere's radius, so the sphere
        // rests just barely on the OUTSIDE of the board face instead of
        // being sunk into it (a 1cm offset on a 4cm-radius sphere buried
        // ~¾ of it inside the board, hiding the marker + its glow halo).
        private const float MarkerDiameterMeters = 0.08f;
        private const float MarkerSurfaceOffset  = MarkerDiameterMeters * 0.5f + 0.003f;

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
            DartScore hitScore = ScoreForContact(GetComponent<Renderer>());
            int points = hitScore.Points;
            bool isDouble = hitScore.IsDouble;

            // ── Decide whether this hit places a marker ───────────────
            // During an active duel, ONLY the active-turn duellist's
            // hits leave markers AND score.  Outside a duel, the per-team
            // rolling-cap-of-3 logic applies.
            bool inDuel = DartsDuel.IsActive;
            bool placeMarker = inDuel ? DartsDuel.IsThrowersTurn(ownerId) : true;
            if (!placeMarker) return;

            // ── Stick the puck ────────────────────────────────────────
            // Frame / miss-zone hits during a duel ALSO stick now
            // (previously we let them slide off and relied on
            // TickMissDetection's past-board check to register the
            // MISS — but pucks that lodged in the frame area never
            // reached the past-board zone, so the throw silently
            // never resolved).  The IMMEDIATE-MISS branch below
            // registers the throw as a 0-point MISS the instant the
            // puck is stuck; TickMissDetection's later isKinematic
            // / ShotValid gates suppress any double-fire.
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

            // Misses fall through to the normal scoring path below —
            // they get a marker (per-team coloured, same as scoring
            // hits) AND count toward the 3-dart batch so the round-
            // end marker wipe includes them.  OnScoringHit is called
            // with points=0 / isDouble=false; TickMissDetection's
            // later checks see the kinematic puck (+ cleared
            // ShotValid from OnScoringHit's Resolve call) and won't
            // double-fire.

            Vector3 markerPos    = contact + normal * MarkerSurfaceOffset;
            Quaternion markerRot = Quaternion.LookRotation(normal);
            ushort propId        = PuckAttackBehaviour._nextPropId++;
            SpawnLocalMarker(propId, markerPos, markerRot, ownerId);
            Net.OpenWorldNetworkSync.BroadcastPropSpawn(
                propId, Net.PropType.DartMarker, markerPos, markerRot,
                MarkerDiameterMeters, ownerId);

            // Floating "+N" / "MISS" pop over the dart — fires in a duel AND
            // in casual open-world play (same as the marker, which drops both
            // ways).  Anchored to the (now-stuck) puck so it rises off the
            // board where the dart landed.
            try
            {
                string popText  = points > 0 ? "+" + points : "MISS";
                Color  popColor = points > 0
                    ? DartPopColor(ResolveTeam(ownerId))
                    : new Color(0.78f, 0.78f, 0.80f);
                Net.OpenWorldNetworkSync.PopOverPuck(
                    (ushort)puck.NetworkObjectId, markerPos, popText, popColor);
            }
            catch (System.Exception ex)
            { Debug.LogWarning("[OWP] DartBoardSticker float-text pop failed: " + ex.Message); }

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
        /// Parse a dartboard segment material name into a point value
        /// and a "this is a double" flag (the latter drives double-out
        /// finish detection).  Artist-authored convention:
        ///   "1".."20"     → that number (single segment)
        ///   "Na" (1..40)  → N (double ring — numeric prefix already
        ///                   reflects the doubled value, e.g. "40a" = 40)
        ///   "Nb" (1..60)  → N (triple ring — same idea, e.g. "60b" = 60)
        ///   "25c"         → 25 (outer bull)
        ///   "50c"         → 50 (bullseye, counts as a double)
        ///   anything else → 0
        /// Case-insensitive; strips Unity's runtime "(Instance)" suffix.
        /// "a" suffix and "50c" are doubles; "b" (triple) and "25c"
        /// (outer bull) are not.
        /// </summary>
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
        /// dartboard collider.  Per-segment renderer ONLY: the
        /// dartboard is authored with each scoring segment as its own
        /// GameObject carrying one named material (e.g. "20", "60b",
        /// "50c") — <see cref="ScoreFromSingleMaterial"/> reads that
        /// material and parses it via <see cref="ScoreForMaterialInternal"/>.
        /// Submesh-raycast and geometric-polar fallbacks were removed
        /// (Discord 2026-05-28) once the bundle shipped with each
        /// segment split out; if the collider's renderer doesn't carry
        /// exactly one scoring material the contact is treated as a
        /// MISS (frame / non-scoring surface).
        /// </summary>
        private static DartScore ScoreForContact(Renderer renderer)
        {
            DartScore score = ScoreFromSingleMaterial(renderer);
            Debug.Log("[OWP] DartBoardSticker: score=" + score.Points
                      + (score.IsDouble ? " (DOUBLE)" : "")
                      + " go='" + (renderer != null ? renderer.name : "(null)") + "'");
            return score;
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

        /// <summary>
        /// Spawn a duel marker for an OFF-BOARD miss — the puck flew
        /// past the dartboard or fell off the platform without ever
        /// touching a segment collider, so the regular OnCollisionEnter
        /// path never fired.  Called from
        /// <see cref="DartsDuel.TickMissDetection"/> right before its
        /// OnScoringHit(0).  The marker lands at the puck's current
        /// world position with a neutral orientation (no contact
        /// normal available); the player sees "my miss is over there
        /// past the board".  Counts toward the same per-player
        /// 3-dart batch the regular markers feed, so the round-end
        /// marker wipe includes off-board misses.
        /// </summary>
        public static void PlaceOffBoardMissMarker(ulong ownerId, Vector3 pos)
        {
            if (!NetworkRoles.IsServer) return;
            Quaternion rot = Quaternion.identity;
            ushort propId  = PuckAttackBehaviour._nextPropId++;
            SpawnLocalMarker(propId, pos, rot, ownerId);
            Net.OpenWorldNetworkSync.BroadcastPropSpawn(
                propId, Net.PropType.DartMarker, pos, rot,
                MarkerDiameterMeters, ownerId);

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
        }

        private static PlayerTeam ResolveTeam(ulong clientId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            Player p = pm != null ? pm.GetPlayerByClientId(clientId) : null;
            return p != null ? p.Team : PlayerTeam.None;
        }

        // Colour for the floating "+N" dart pop.  Team-tinted to match the
        // markers; no-team (most casual open-world play) reads gold so it
        // stays bright and legible against the board.
        private static Color DartPopColor(PlayerTeam team)
        {
            switch (team)
            {
                case PlayerTeam.Blue: return new Color(0.55f, 0.75f, 1.00f);
                case PlayerTeam.Red:  return new Color(1.00f, 0.55f, 0.55f);
                default:              return new Color(1.00f, 0.85f, 0.35f);
            }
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
