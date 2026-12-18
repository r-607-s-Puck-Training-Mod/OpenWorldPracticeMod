using MyPuckMod.Lobby;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Cross-cutting "last-touch-in-queue" gate.  Applies to every
    /// minigame's scoring path — for any scoring event to count, the
    /// puck's most recent stick contact must have happened while the
    /// puck was inside the thrower's queue area.  Closes the cheese
    /// where a player throws a slow puck and then chases it to tap it
    /// into a high-value zone.
    ///
    /// Server-only.  Reads <see cref="PuckExtras"/> fields stamped by
    /// <see cref="Net.StickPuckContactModifier"/> on every stick→puck
    /// contact.  Returns "pass" on cases that shouldn't penalise the
    /// owner — opponent-bump after release, untouched puck (no owner
    /// to credit anyway), etc.
    ///
    /// Ship behind <see cref="LastTouchInQueueRequired"/> so a critical
    /// playtest regression can be flipped off with one bool.
    /// </summary>
    public static class LastTouchGate
    {
        /// <summary>
        /// Master switch.  When false, every <see cref="Passes"/> call
        /// returns true — the gate is a no-op.  When true, scoring is
        /// rejected for stones whose last own-touch was outside the
        /// expected queue volume.  Default true; flip to false if a
        /// playtest surfaces an unexpected regression.
        /// </summary>
        public const bool LastTouchInQueueRequired = true;

        /// <summary>
        /// Returns true if <paramref name="puck"/> is eligible to score
        /// for <paramref name="ownerId"/> under
        /// <paramref name="expectedKind"/>.  Always-pass cases:
        ///   * Gate disabled.
        ///   * Puck has no PuckExtras yet (never touched on the server
        ///     — shouldn't happen for a thrown puck, but treat as pass
        ///     so a /owp_spawn'd puck that rolled in legitimately
        ///     still scores).
        ///   * Last toucher is a different player (opponent-bump —
        ///     don't penalise the owner).
        /// Reject cases (returns false):
        ///   * Last own-touch happened OUTSIDE expectedKind's queue
        ///     volume — the chase-and-tap exploit.
        /// </summary>
        public static bool Passes(Puck puck, ulong ownerId, LobbyKind expectedKind)
        {
            // pragma: LastTouchInQueueRequired is a compile-time const,
            // so the compiler flags every line below the early-out as
            // unreachable when it's true.  Suppress — flipping the const
            // to false is the one-character disable path the doc calls
            // out and we want the rest to re-activate then.
#pragma warning disable CS0162
            if (!LastTouchInQueueRequired) return true;
            if (puck == null) return true;
            var extras = puck.GetComponent<PuckExtras>();
            if (extras == null) return true;
            // No server-observed contact yet — give the benefit of the
            // doubt rather than silently dropping the score.
            if (extras.LastTouchTimeAbs <= 0f) return true;
            // Opponent bumped the puck after release — real curling
            // agrees: their stone, your point.  Don't penalise owner.
            if (extras.LastTouchPlayerId != ownerId) return true;
            // Owner's last touch happened inside expectedKind's queue.
            byte want = (byte)((byte)expectedKind + 1);
            return extras.LastTouchQueueKindByte == want;
#pragma warning restore CS0162
        }
    }
}
