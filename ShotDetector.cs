using MyPuckMod.Lobby;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-side "was this a real throw?" detector for darts and
    /// skeeball.  Replaces <see cref="PuckPlayerCollisionLock"/> as the
    /// anti-cheese for those two games (curling still uses the lock):
    /// instead of making a released puck physically untouchable, we
    /// simply require that a puck cross OUT of its activity's queue area
    /// while moving at or above <see cref="ShotSpeedThreshold"/> before
    /// it is allowed to score / count.  A puck that is dribbled out
    /// slowly, carried, or fumbled off the platform never crosses with
    /// speed, so <see cref="PuckExtras.ShotValid"/> never latches and the
    /// shot doesn't register.
    ///
    /// State lives on <see cref="PuckExtras"/> (server-only):
    ///   * <see cref="PuckExtras.ShotInsideQueuePrev"/> — was the puck
    ///     inside its kind's queue volume on the previous detector pass.
    ///   * <see cref="PuckExtras.ShotValid"/> — a valid throw has been
    ///     registered; gates scoring until the puck re-enters the queue
    ///     (which re-arms it for the next throw).
    ///
    /// IMPORTANT geometry assumption: the scoring target (dartboard /
    /// skeeball zones) must sit OUTSIDE the kind's queue radius
    /// (<see cref="QueueAreaRegistry"/>, ~6 m) — otherwise the puck
    /// reaches the target before it ever "leaves the queue" and
    /// <see cref="ShotValid"/> never latches.  Verified for darts (board
    /// ~17 m downrange); re-check skeeball in-world.
    /// </summary>
    public static class ShotDetector
    {
        /// Minimum puck speed (m/s) at the moment it crosses out of the
        /// queue area for the exit to count as a thrown shot.  A real
        /// stick-push clears this comfortably; a gentle roll / carry /
        /// fumble does not.  Tunable — lower it if legitimately gentle
        /// skeeball rolls fail to register; raise it if slow nudges are
        /// sneaking through as shots.
        public const float ShotSpeedThreshold = 2.0f;

        /// <summary>
        /// Per-frame, per-puck.  Maintains the inside/outside tracking
        /// and returns true on the single frame the puck crosses OUT of
        /// <paramref name="kind"/>'s queue area with speed ≥
        /// <see cref="ShotSpeedThreshold"/>.  Does NOT itself latch
        /// <see cref="PuckExtras.ShotValid"/> — the caller decides
        /// whether to accept the shot (so a turn-based game can veto an
        /// off-turn throw) and calls <see cref="Accept"/> on the pucks
        /// it accepts.  While the puck sits inside the queue this
        /// re-arms it (clears ShotValid) for the next throw.
        /// </summary>
        public static bool JustLeftQueueWithSpeed(Puck puck, LobbyKind kind)
        {
            if (puck == null || puck.Rigidbody == null) return false;
            var extras = puck.GetComponent<PuckExtras>();
            if (extras == null) extras = puck.gameObject.AddComponent<PuckExtras>();

            bool inside = QueueAreaRegistry.IsInsideArea(puck.Rigidbody.position, kind);
            if (inside)
            {
                // Sitting in the queue — armed for a fresh throw.
                extras.ShotInsideQueuePrev = true;
                extras.ShotValid           = false;
                return false;
            }

            // Outside the queue.  Only the FIRST frame after leaving can
            // be a shot; clear the prev flag so a puck that drifted out
            // slowly can't become a shot by accelerating later (e.g. a
            // bystander bumping it) — that's the anti-cheese.
            bool justCrossed = extras.ShotInsideQueuePrev;
            extras.ShotInsideQueuePrev = false;
            if (!justCrossed) return false;
            return puck.Rigidbody.linearVelocity.magnitude >= ShotSpeedThreshold;
        }

        /// <summary>Latch a detected shot as valid so it can score.</summary>
        public static void Accept(Puck puck)
        {
            if (puck == null) return;
            var extras = puck.GetComponent<PuckExtras>();
            if (extras == null) extras = puck.gameObject.AddComponent<PuckExtras>();
            extras.ShotValid = true;
        }

        /// <summary>
        /// Mark a valid attempt as resolved (scored or missed) by clearing
        /// <see cref="PuckExtras.ShotValid"/>.  Used so that a throw which
        /// already produced an outcome can't be double-counted — and so a
        /// puck whose attempt is still UN-resolved (ShotValid still set)
        /// can be detected when the player teleports it back, to count
        /// that as a MISS.  Does not touch the inside/outside tracking, so
        /// the next queue re-entry still re-arms cleanly.
        /// </summary>
        public static void Resolve(Puck puck)
        {
            if (puck == null) return;
            var extras = puck.GetComponent<PuckExtras>();
            if (extras != null) extras.ShotValid = false;
        }

        /// <summary>True if <paramref name="puck"/> has a latched valid
        /// throw — i.e. it left the queue with speed and hasn't re-entered
        /// since.  The gate every darts/skeeball scoring path consults.</summary>
        public static bool IsValidAttempt(Puck puck)
        {
            if (puck == null) return false;
            var extras = puck.GetComponent<PuckExtras>();
            return extras != null && extras.ShotValid;
        }
    }
}
