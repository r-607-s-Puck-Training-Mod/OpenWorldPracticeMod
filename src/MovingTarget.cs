using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side controller for a per-player target.  One target per
    /// player (PuckAttackBehaviour maintains the owner→target dict);
    /// spawning a new one despawns the previous.  Lasts 5 minutes by
    /// default then auto-despawns and chats a perf report — hits scored
    /// + total distance the player skated during the session.
    ///
    /// Colliders are kept physical so pucks bounce off naturally and the
    /// existing OnCollisionEnter path fires.  Player bodies are blocked
    /// out via Physics.IgnoreCollision against every connected player
    /// (re-applied for late joiners via the Event_Everyone_OnPlayerBodySpawned
    /// hook below).  Earlier we tried trigger colliders, but Unity refused
    /// to flip isTrigger on the prefab's concave MeshColliders even after
    /// convex was set, so OnTriggerEnter never fired.
    ///
    /// Puck hits scored by the target's owner reset (pass back) the puck
    /// via PerPlayerConfigManager.GroundPass — the puck is teleported a
    /// short distance away and given a forward impulse toward the player,
    /// matching the feel of /owp_fpfwd.  Hits from OTHER players' pucks
    /// don't count against this target's owner's stats.
    /// </summary>
    public class MovingTarget : MonoBehaviour
    {
        // ── Wiring (set by PuckAttackBehaviour.SpawnTargetForPlayer) ────
        public Rigidbody     playerBody;
        public PuckAttackBehaviour mod;
        public ulong         ownerClientId;
        public string        ownerUsername;
        public string        variantLabel;            // "Target" / "Target Hard" / "Target Easy"
        public float         durationSeconds = 300f;  // 5 minutes default
        // Pre-active warm-up window in seconds.  Target's colliders AND
        // renderers are both disabled during this window — matches the
        // client-side ActivityHud's 3-2-1-GO countdown so the target only
        // appears at "GO!" instead of sitting there visibly during the
        // count.  Exposed as a public const so PuckAttackBehaviour's
        // client-side spawn (ApplyPropSpawnClientSide) can reuse the
        // same duration to hide / reveal remote-spawned visual clones.
        public const float   CountdownSeconds = 4f;

        // Network id assigned by SpawnTargetForPlayer.  Broadcasts a CMM
        // PropMove with this id whenever Respawn fires so remote clients
        // can locate the matching visual copy and follow it.  Zero = not
        // networked.
        public ushort propId;

        // ── Runtime state ──────────────────────────────────────────────
        private bool      clampEnabled = true;
        private float     spawnTime;       // Time.time at Start
        private float     activeStartTime; // Time.time when countdown ends → hits + timer count from here
        private bool      isActive;        // set true once countdown elapses, colliders enabled
        private int       hits;
        private int       puckSpawns;     // auto (target-hit pass-back) + manual /owp_spawn
        private float     distanceTraveled;
        private Vector3   lastPlayerPos;
        private bool      hasLastPos;
        private bool      expired;        // re-entrancy guard for Despawn

        // Cached delegate so we can unhook the player-body-spawn event on
        // Despawn without re-allocating a new closure each frame.
        private System.Action<Dictionary<string, object>> _onPlayerBodySpawned;

        // Per-puck debounce — keyed on puck GameObject InstanceID.  The
        // target prefab has several child MeshColliders, and a puck can
        // contact more than one in the same physics step (corner hits),
        // firing OnCollisionEnter multiple times for what the player sees
        // as a single hit.  Without this debounce, owner-hits double-count
        // `hits` / `puckSpawns`, double-fire Respawn(), AND the redirected
        // puck immediately re-collides on the far side, ping-ponging the
        // counts up.  0.15 s is short enough that genuine consecutive hits
        // (puck rebounds back onto the target) still register.
        private readonly Dictionary<int, float> _lastHitTimeByPuck = new Dictionary<int, float>();
        private const float REHIT_IGNORE_SECONDS = 0.15f;

        // No-target-zone grace timer.  When the owner walks into the
        // entertainment / time-trial zone with this target active, give
        // them <see cref="NO_TARGET_GRACE_SECONDS"/> to walk back out
        // before despawning.  Cancelled (warning cleared on the HUD)
        // if they leave the zone before the deadline.  -1 = no grace
        // window currently running.
        public const float NO_TARGET_GRACE_SECONDS = 10f;
        private float _noTargetGraceExpiresAt = -1f;
        // Throttle for the per-second warning re-send so the HUD's
        // countdown text ticks down even though Update writes happen
        // every frame on the server.
        private float _nextNoTargetWarnSendAt = 0f;

        void Start()
        {
            spawnTime       = Time.time;
            activeStartTime = Time.time + CountdownSeconds;
            if (playerBody != null)
            {
                lastPlayerPos = playerBody.position;
                hasLastPos    = true;
            }

            // Disable colliders AND renderers during the 3-2-1-GO
            // countdown so the puck passes through AND the target isn't
            // visible (user reported the visible-target-before-GO felt
            // wrong).  Update flips them back on at activeStartTime.
            SetCollidersEnabled(false);
            SetRenderersEnabled(false);

            // One-time pass: ignore collisions with every currently-spawned
            // player body so the target is physically transparent to them.
            ApplyIgnoreCollisionForAllPlayers();

            // Late joiner support — apply the same ignore when new players
            // spawn their body after the target was created.
            _onPlayerBodySpawned = OnPlayerBodySpawned;
            try { EventManager.AddEventListener("Event_Everyone_OnPlayerBodySpawned", _onPlayerBodySpawned); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] MovingTarget event hook failed: " + ex.Message); }
        }

        private void SetCollidersEnabled(bool enabled)
        {
            foreach (var c in GetComponentsInChildren<Collider>(true))
            {
                if (c != null) c.enabled = enabled;
            }
        }

        private void SetRenderersEnabled(bool enabled)
        {
            foreach (var r in GetComponentsInChildren<Renderer>(true))
            {
                if (r != null) r.enabled = enabled;
            }
        }

        void OnDestroy()
        {
            if (_onPlayerBodySpawned != null)
            {
                try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerBodySpawned", _onPlayerBodySpawned); }
                catch { }
                _onPlayerBodySpawned = null;
            }
        }

        private void OnPlayerBodySpawned(Dictionary<string, object> msg)
        {
            if (msg == null || !msg.ContainsKey("playerBody")) return;
            var body = msg["playerBody"] as PlayerBody;
            if (body == null) return;
            ApplyIgnoreCollisionForBody(body);
        }

        private void ApplyIgnoreCollisionForAllPlayers()
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null || p.PlayerBody == null) continue;
                ApplyIgnoreCollisionForBody(p.PlayerBody);
            }
        }

        private void ApplyIgnoreCollisionForBody(PlayerBody body)
        {
            if (body == null) return;
            var targetCols = GetComponentsInChildren<Collider>(true);
            var bodyCols   = body.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < targetCols.Length; i++)
            {
                var tc = targetCols[i];
                if (tc == null) continue;
                for (int j = 0; j < bodyCols.Length; j++)
                {
                    var bc = bodyCols[j];
                    if (bc == null) continue;
                    // Physics.IgnoreCollision is symmetric and idempotent —
                    // safe to call repeatedly (e.g. across multiple body
                    // spawns for the same player).
                    Physics.IgnoreCollision(tc, bc, true);
                }
            }
        }

        void OnCollisionEnter(Collision collision)
        {
            // Pre-active (countdown) — colliders should be disabled but
            // skip explicitly in case a tick slips through during the
            // enable transition.
            if (!isActive) return;
            // Owner's own body never registers here (IgnoreCollision above
            // covers it), but belt-and-braces in case a child collider
            // sneaks through.
            if (collision.rigidbody != null && collision.rigidbody == playerBody) return;
            if (!collision.gameObject.name.ToLower().Contains("puck")) return;

            // Resolve the puck's owner so the post-hit pass goes to the
            // SHOOTER, not whatever puck Object.FindFirstObjectByType
            // landed on first.
            var puckComp = collision.gameObject.GetComponentInParent<Puck>();
            Player shooter = PerPlayerConfigManager.TryGetOwnerOfPuck(puckComp);

            // ── Debounce same-puck re-hits ─────────────────────────────
            // Drops multi-collider double-fires (puck contacting two child
            // meshes in the same physics step) AND immediate ping-pongs
            // (redirected puck has to pass back through the target if the
            // shooter is on the far side).  Cheap dict lookup; key is the
            // puck GameObject's InstanceID so it survives across puck
            // respawns without bleeding old entries onto new pucks.
            if (puckComp != null)
            {
                int pid = puckComp.gameObject.GetInstanceID();
                if (_lastHitTimeByPuck.TryGetValue(pid, out float lastT)
                    && Time.time - lastT < REHIT_IGNORE_SECONDS)
                    return;
                _lastHitTimeByPuck[pid] = Time.time;
            }

            if (puckComp != null && puckComp.Rigidbody != null
                && shooter != null && shooter.PlayerBody != null)
            {
                // Redirect the puck toward where the shooter's stick blade
                // will BE when the puck arrives — not where it is right now.
                // Without prediction, fast-skating players had the puck
                // arriving behind them every time; the lead makes the puck
                // reach the blade naturally so they can collect / one-time it.
                //
                // Target point: stick blade (falls back to body if the
                // Stick handle isn't ready yet — happens for a tick or two
                // after a body re-spawn).  Lead vector: player body's
                // current linearVelocity projected onto the ground plane.
                // Speed scales with distance (2-25 m → 5-14 m/s) so short
                // passes don't blast the player and long passes still arrive.
                //
                // Iteration converges on a (lead, speed, tof) triple where
                // distance(puck → lead) / speed = tof.  Two passes is
                // enough — but the FINAL speed must be computed from the
                // CONVERGED lead, not from iteration N-1's lead, or the
                // velocity magnitude won't match the predicted arrival
                // time and the puck lands slightly off-tempo.
                Vector3 puckPos = puckComp.Rigidbody.position;
                Vector3 bladePos = shooter.Stick != null
                    ? shooter.Stick.BladeHandlePosition
                    : shooter.PlayerBody.transform.position;

                Rigidbody shooterRb = shooter.PlayerBody.GetComponent<Rigidbody>();
                Vector3 shooterVel = shooterRb != null ? shooterRb.linearVelocity : Vector3.zero;
                shooterVel.y = 0f;

                // Cap the lead horizon — leading further than ~1 s ahead
                // means a hard direction change makes the pass miss
                // completely.  At sprint speeds (~10 m/s) 1 s ≈ 10 m of
                // lead, which is plenty for an in-stride collection.
                const float MAX_LEAD_TIME = 1.0f;

                Vector3 leadPos = bladePos;
                for (int i = 0; i < 2; i++)
                {
                    Vector3 horizIter = leadPos - puckPos; horizIter.y = 0f;
                    float distIter = horizIter.magnitude;
                    float speedIter = Mathf.Lerp(5f, 14f, Mathf.InverseLerp(2f, 25f, distIter));
                    float tof = Mathf.Min(MAX_LEAD_TIME, distIter / Mathf.Max(speedIter, 0.1f));
                    leadPos = bladePos + shooterVel * tof;
                }

                // Final values for the converged lead.
                Vector3 toLead = leadPos - puckPos;
                toLead.y = 0f;
                float finalDist = toLead.magnitude;
                if (finalDist > 0.01f)
                {
                    float speed = Mathf.Lerp(5f, 14f, Mathf.InverseLerp(2f, 25f, finalDist));
                    puckComp.Rigidbody.linearVelocity  = (toLead / finalDist) * speed;
                    puckComp.Rigidbody.angularVelocity = Vector3.zero;
                }
                // else: lead point is on top of the puck (player standing
                // on it).  Leave the puck's natural bounce velocity alone
                // instead of nudging it with a near-zero vector.
            }
            else if (mod != null)
            {
                mod.SpawnPuckInFront();
            }

            // Only count + relocate when this target's OWNER landed it.
            // Other players hitting it shouldn't pad the owner's stats
            // or move the target away from where the owner expects it.
            if (shooter != null && shooter.OwnerClientId == ownerClientId)
            {
                hits++;
                puckSpawns++;
                Respawn();
            }
        }

        /// <summary>
        /// External hook called from PuckAttackBehaviour when the owner
        /// runs /owp_spawn (or any other manual puck spawn) during this
        /// target's session.  Counted alongside auto pass-backs in the
        /// final report so the user can see total puck activity.
        /// </summary>
        internal void NotifyManualPuckSpawn() => puckSpawns++;

        Vector3 ClampToRink(Vector3 pos)
        {
            if (!clampEnabled) return pos;

            float regionMinX = -25f, regionMaxX = 25f;
            float regionMinZ = -50f, regionMaxZ = 50f;

            if (playerBody != null)
            {
                Vector3 p = playerBody.position;
                if (p.x < regionMinX || p.x > regionMaxX || p.z < regionMinZ || p.z > regionMaxZ)
                    return pos;
            }

            pos.x = Mathf.Clamp(pos.x, -22f, 22f);
            pos.z = Mathf.Clamp(pos.z, -43f, 43f);
            return pos;
        }

        void Respawn()
        {
            if (playerBody == null) return;

            Vector3 spawnPos;
            if (!PickGroundedSpawnPos(playerBody.position,
                                       playerBody.transform.forward,
                                       out spawnPos))
            {
                // No ground found in 8 tries — fall back to the player's
                // exact Y a couple metres in front.  Worst case the target
                // floats above whatever the player is standing on but at
                // least it's visible / hittable.
                Vector3 fwd = playerBody.transform.forward;
                fwd.y = 0f; fwd.Normalize();
                spawnPos = playerBody.position + fwd * 5f;
                spawnPos.y = playerBody.position.y + 0.05f;
            }

            spawnPos = ClampToRink(spawnPos);
            transform.position = spawnPos;

            if (propId != 0)
                OpenWorldNetworkSync.BroadcastPropMove(propId, transform.position, transform.rotation);
        }

        /// <summary>
        /// Pick a spawn position in front of the player that's actually on
        /// walkable ground.  Open-world platforms have irregular shapes
        /// with sheer drops at the edges — a single random angle + raycast
        /// very often produced off-edge "in the void" placements.  Retry
        /// up to 8 random angle/distance combos.
        ///
        /// Layer filter is "Ice" (the mod blanket-forces every platform
        /// prefab onto that layer for the stick-tap sound), but trees
        /// (platformt) also get the Ice layer — so an Ice-only mask still
        /// lets us land on a tree.  Walk the hit's ancestor chain and
        /// reject any hit rooted under a "platformt" GameObject.
        ///
        /// Public so PuckAttackBehaviour.SpawnTargetForPlayer can reuse
        /// the same picker for the INITIAL spawn (not just Respawn).
        /// </summary>
        public static bool PickGroundedSpawnPos(Vector3 playerPos, Vector3 playerForward, out Vector3 spawnPos)
        {
            spawnPos = playerPos;
            Vector3 forward = playerForward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
            forward.Normalize();

            int iceLayer = LayerMask.NameToLayer("Ice");
            int mask = iceLayer >= 0 ? (1 << iceLayer) : ~0;

            for (int i = 0; i < 8; i++)
            {
                float angle = Random.Range(-60f, 60f);
                float dist  = Random.Range(8f, 18f);
                Vector3 dir = Quaternion.Euler(0f, angle, 0f) * forward;
                Vector3 candidate = playerPos + dir * dist;

                // Raycast from well above (player.y + 50) down through 100 m
                // so we catch elevated platforms above the player and any
                // surface they could plausibly skate onto from here.
                Vector3 rayStart = new Vector3(candidate.x, playerPos.y + 50f, candidate.z);
                if (!Physics.Raycast(rayStart, Vector3.down, out RaycastHit hit, 100f, mask,
                                     QueryTriggerInteraction.Ignore))
                    continue;

                // Reject hits under the trees prefab — they share the Ice
                // layer with the walkable platforms, so the mask alone
                // can't tell them apart.
                if (HitIsUnderPrefab(hit.transform, "platformt"))
                    continue;

                // Reject hits on near-vertical surfaces (walls, cliff faces,
                // rock sides).  A walkable floor has hit.normal close to
                // world-up (0, 1, 0); walls have normal.y near 0.  Require
                // normal.y > 0.7 (~45° max incline) so the target only
                // lands on something the player can actually stand on.
                if (hit.normal.y < 0.7f)
                    continue;

                // Reject hits that are far from the player's current
                // elevation.  A horizontal rock top at tree-canopy height
                // passes the normal check, but the player can't reach it
                // from where they're standing — placing the target there
                // is useless.  ±3 m matches a reasonable jump / step span
                // while excluding cliff plateaus high above or below.
                if (Mathf.Abs(hit.point.y - playerPos.y) > 3f)
                    continue;

                spawnPos = new Vector3(candidate.x, hit.point.y + 0.05f, candidate.z);
                return true;
            }
            return false;
        }

        // Walk the transform chain looking for an ancestor whose name
        // contains <paramref name="prefabFragment"/> (case-insensitive,
        // substring match).  Matches "platformt(Clone)" for the trees
        // prefab; doesn't match "platforms" or "platform" because the
        // prefab roots are named with the literal suffix.
        private static bool HitIsUnderPrefab(Transform t, string prefabFragment)
        {
            for (; t != null; t = t.parent)
            {
                string n = t.name;
                if (string.IsNullOrEmpty(n)) continue;
                if (n.IndexOf(prefabFragment, System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        void Update()
        {
            if (playerBody == null)
            {
                Despawn(reportToOwner: false);
                return;
            }

            // Countdown gate — wait for the warm-up window to elapse, then
            // flip colliders on and start counting active time.  Distance
            // tracking AND auto-relocate-when-far also pause during the
            // countdown so the owner's stats aren't padded by the 4 s
            // pre-active drift.
            if (!isActive)
            {
                if (Time.time >= activeStartTime)
                {
                    isActive = true;
                    SetCollidersEnabled(true);
                    SetRenderersEnabled(true);
                    // Reset distance baseline so the snap-from-spawn to
                    // wherever the player drifted during the countdown
                    // doesn't get charged against the distance tally.
                    if (playerBody != null) lastPlayerPos = playerBody.position;
                }
                return;
            }

            // Distance integration — per-frame delta, teleport-filtered.
            Vector3 pos = playerBody.position;
            if (hasLastPos)
            {
                float step = Vector3.Distance(pos, lastPlayerPos);
                if (step < 20f) distanceTraveled += step;
            }
            lastPlayerPos = pos;
            hasLastPos    = true;

            if (Vector3.Distance(transform.position, pos) > 25f)
                Respawn();

            // No-target-zone grace timer.  If the owner is currently in
            // the entertainment / time-trial zone with this target
            // active, give them NO_TARGET_GRACE_SECONDS to leave; if
            // they're still inside when the timer expires, despawn.
            // The HUD warning is re-sent at most once a second so the
            // countdown text reads smoothly without flooding CMM.
            bool inZone = NoTargetZones.Contains(pos, out _);
            if (inZone)
            {
                if (_noTargetGraceExpiresAt < 0f)
                {
                    _noTargetGraceExpiresAt = Time.time + NO_TARGET_GRACE_SECONDS;
                    _nextNoTargetWarnSendAt = 0f;       // force immediate first push
                }
                float graceRemaining = _noTargetGraceExpiresAt - Time.time;
                if (graceRemaining <= 0f)
                {
                    // Grace elapsed inside the zone — despawn + report.
                    Despawn(reportToOwner: true);
                    return;
                }
                if (Time.time >= _nextNoTargetWarnSendAt)
                {
                    _nextNoTargetWarnSendAt = Time.time + 0.5f;
                    try
                    {
                        OpenWorldNetworkSync.SendWarningToClient(
                            ownerClientId, "WARNING! NO TARGET ZONE", graceRemaining);
                    }
                    catch { /* HUD is cosmetic — don't break the timer on send failure */ }
                }
            }
            else if (_noTargetGraceExpiresAt >= 0f)
            {
                // Owner walked back out — clear the grace timer and the
                // HUD warning so the target session continues normally.
                _noTargetGraceExpiresAt = -1f;
                _nextNoTargetWarnSendAt = 0f;
                try { OpenWorldNetworkSync.SendWarningClearToClient(ownerClientId); }
                catch { }
            }

            // Active duration is measured from the moment the countdown
            // ended, NOT from initial spawn — so the player gets the full
            // 5 minutes of practice after "GO!".
            if (Time.time - activeStartTime >= durationSeconds)
                Despawn(reportToOwner: true);
        }

        /// <summary>
        /// Server-side teardown.  Called on expiry, on owner disconnect,
        /// and when the owner spawns a replacement target.  Idempotent.
        /// </summary>
        internal void Despawn(bool reportToOwner)
        {
            if (expired) return;
            expired = true;

            if (reportToOwner && mod != null)
            {
                // Use active duration (since countdown ended), not raw
                // since-spawn — the report should reflect actual practice
                // time.  If countdown never elapsed (despawn during 4 s
                // warm-up), elapsed clamps to 0.
                float elapsed = Mathf.Max(0f, Time.time - activeStartTime);
                SendReport(elapsed);
            }

            if (propId != 0)
                OpenWorldNetworkSync.BroadcastPropDespawn(propId);

            // Clear the owner's HUD overlay (phase/time labels go back to
            // "Spawn" / "--:--").  Sent unconditionally — both auto-expiry
            // and owner-replacement should drop the overlay on the live
            // session that just ended.  Host gets a direct local call.
            OpenWorldNetworkSync.SendActivityToClient(
                ownerClientId, begin: false, label: null, durationSeconds: 0f);

            if (mod != null) mod.NotifyTargetExpired(ownerClientId, this);

            if (this != null && gameObject != null)
                Destroy(gameObject);
        }

        private void SendReport(float elapsedSeconds)
        {
            int seconds = Mathf.RoundToInt(elapsedSeconds);
            string msg = "[" + (variantLabel ?? "Target") + "] Done. "
                         + hits + " hit" + (hits == 1 ? "" : "s") + ", "
                         + puckSpawns + " puck spawn" + (puckSpawns == 1 ? "" : "s") + ", "
                         + distanceTraveled.ToString("0") + " m skated in "
                         + (seconds / 60) + "m " + (seconds % 60) + "s.";
            try { mod.SendOwpFeedbackPublic(msg, ownerClientId); }
            catch { /* feedback is cosmetic — don't crash on send failure */ }

            // Persist hits against the owner's server-side record so the
            // HUD's idle area suffix can show their best target session.
            try { Net.PlayerRecords.UpdateMovingTarget(ownerClientId, variantLabel, hits); }
            catch (System.Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.UpdateMovingTarget failed: " + ex.Message); }
        }
    }
}
