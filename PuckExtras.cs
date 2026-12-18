using MyPuckMod.Lobby;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side per-puck state holder used by the cross-cutting
    /// "last-touch-in-queue" gate and the CurlingDuel "released stone"
    /// rules.  Attached lazily on the first contact (or on curling
    /// participation registration) to any Puck that crosses paths with
    /// the activity scoring layer.
    ///
    /// Wire ownership note: this is server-authoritative state.  Clients
    /// see only the puck transform; the gate / invalid-touch decisions
    /// are computed entirely from values stamped here on the server.
    /// </summary>
    public class PuckExtras : MonoBehaviour
    {
        // ── Last-touch tracking (cross-cutting gate) ────────────────────
        // Updated on every server-observed stick→puck contact via
        // StickPuckContactModifier.  Read by every minigame's scoring
        // path BEFORE awarding points so a player can't chase a slow
        // puck and tap it into a high-value zone after release.

        /// World position of the PUCK at the moment of last contact —
        /// not the stick's.  Used to resolve which queue volume (if any)
        /// contained the puck when it was struck.
        public Vector3 LastTouchPos;

        /// Client id of the stick wielder on last contact.  0 is also a
        /// valid client id (host's ServerClientId), so callers must
        /// gate on LastTouchTimeAbs > 0 to mean "ever touched".
        public ulong LastTouchPlayerId;

        /// Time.time of the last contact.  0 = never touched on the
        /// server.  Distinct from <see cref="LastTouchPlayerId"/>'s
        /// "0 means host or unset" ambiguity.
        public float LastTouchTimeAbs;

        /// Encoded LobbyKind+1 of the queue volume containing
        /// <see cref="LastTouchPos"/>; 0 means the touch happened
        /// outside every registered queue area.  Storing kind+1 lets
        /// callers compare against (byte)(expectedKind+1) directly and
        /// reserves 0 as the "no queue" sentinel.
        public byte LastTouchQueueKindByte;

        // ── Curling-stone state ─────────────────────────────────────────
        // Only populated while the puck is acting as a curling stone.
        // CurlingDuel sets IsCurlingStone on spawn and clears
        // everything on round teardown.

        /// True iff CurlingDuel registered this puck as a curling stone
        /// for the current round.  Gates spin-curl + sweep + invalid-
        /// touch detection in the per-frame tick.
        public bool IsCurlingStone;

        /// Once the stone has crossed out of its thrower's queue area
        /// for the first time, this stays true for the remainder of the
        /// round.  Releases the "any subsequent touch invalidates the
        /// stone" rule and gates the spin-curl + sweep effects.
        public bool Released;

        /// Time.time at which the stone first flipped Released = true.
        /// Used by the release-grace window so the thrower's own
        /// follow-through doesn't get flagged as an invalid touch.
        public float ReleasedAtAbs;

        /// True once any stick has touched the stone after Released.
        /// The stone stays on the sheet (physics still matters for
        /// blocking / bumping) but is excluded from the end-of-round
        /// scoring loop.
        public bool Invalid;

        /// Cumulative seconds of sweep boost already applied to this
        /// stone.  Caps the total effect a player can extract from
        /// sweeping a single stone — once exhausted the boost stops
        /// applying so the stone just decelerates naturally.  Without
        /// this cap, sweep maintains the stone at the speed-cap
        /// terminal velocity indefinitely.
        public float CurlingSweepTimeUsed;

        // ── Player-collision lock (PuckPlayerCollisionLock) ─────────────
        // Set when a puck enters an activity (curling / darts /
        // skeeball — TimeTrial excluded by design).  Stays set across
        // respawns so a participant's freshly-spawned puck inherits
        // the same lock state.  When the puck leaves its activity's
        // queue area, PuckPlayerCollisionLock applies Physics.IgnoreCollision
        // against every player body so nobody can bump it mid-flight
        // / mid-roll, and flips LockedFromPlayers true to mark it as
        // "already locked" (skipped on subsequent ticks).
        //
        // Stored as kind+1 with 0 = "no activity" so the default
        // zeroed PuckExtras still means "not in an activity" without
        // a separate bool.
        public byte ActivityKindByte;
        public bool LockedFromPlayers;

        // ── Valid-attempt / shot tracking (darts + skeeball) ────────────
        // Server-side.  Maintained by ShotDetector as the anti-cheese for
        // darts/skeeball in place of the PuckPlayerCollisionLock (curling
        // still uses the lock).  A scoring or miss event only counts if
        // ShotValid is latched — i.e. the puck crossed OUT of its
        // activity's queue area while moving at or above the shot-speed
        // threshold.  Re-arms (ShotValid back to false) when the puck
        // re-enters the queue, so each throw must re-validate.

        /// Was the puck inside its kind's queue area on the previous
        /// ShotDetector pass — drives the inside→outside transition that
        /// defines a throw.
        public bool ShotInsideQueuePrev;

        /// A valid thrown attempt has been registered for this puck and
        /// hasn't been re-armed by a queue re-entry yet.
        public bool ShotValid;

        /// Apply a last-touch stamp.  Wraps the four field writes so the
        /// hot contact-modifier path is a single call.  The queue-kind
        /// lookup is done here (not the caller) so the contact path
        /// doesn't have to know about the registry.
        public void StampLastTouch(ulong stickPlayerId, Vector3 puckPos, float timeAbs)
        {
            LastTouchPos       = puckPos;
            LastTouchPlayerId  = stickPlayerId;
            LastTouchTimeAbs   = timeAbs;
            LastTouchQueueKindByte = QueueAreaRegistry.TryFindContaining(puckPos, out LobbyKind kind)
                ? (byte)((byte)kind + 1)
                : (byte)0;
        }
    }
}
