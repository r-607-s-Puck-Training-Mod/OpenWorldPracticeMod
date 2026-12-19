using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// What kind of body fired the trigger.  TimeTrial requires
    /// BOTH the player body AND their puck to cross each gate.
    /// </summary>
    public enum TriggerBodyKind { Player, Puck }

    /// <summary>
    /// Server-side trigger component attached to every collider under
    /// the three time-trial gate prefabs (QueueArea / CheckPoint /
    /// FinishLine).  Routes trigger events to the matching state-
    /// machine hook on <see cref="TimeTrial"/>.
    ///
    /// Semantics:
    ///   QueueArea  — kept for backwards compatibility only.  Timers
    ///                start at GO! now; this gate fires nothing useful
    ///                server-side and isn't spawned with a client-side
    ///                volume — the lobby prompt uses distance polling.
    ///   CheckPoint — fires on OnTriggerENTER.  Marks the mid-course
    ///                gate as passed.
    ///   FinishLine — fires on OnTriggerENTER.  Validates checkpoint
    ///                + body crossing and finishes the run.
    ///
    /// Each hook short-circuits internally when no trial is active,
    /// so players walking past the gates outside of a trial do nothing.
    /// </summary>
    public class TimeTrialTrigger : MonoBehaviour
    {
        public enum GateType { QueueArea, CheckPoint, FinishLine }
        public GateType gate;
        // Which course these gates belong to.  The race-1 gates stay
        // spawned during League Races 2-4, so they must ignore crossings
        // unless their own race is the one running.
        public int raceNumber = 1;

        void OnTriggerEnter(Collider other)
        {
            if (!NetworkRoles.IsServer) return;
            if (other == null) return;
            if (!TimeTrial.IsRaceActive(raceNumber)) return;

            // QueueArea uses exit semantics — see OnTriggerExit below.
            if (gate == GateType.QueueArea) return;

            if (!ResolveOwner(other, out var clientId, out var bodyKind)) return;

            switch (gate)
            {
                // CheckPoint credits the body only on a real through-crossing,
                // so it needs the exit too (see OnTriggerExit + the handler).
                case GateType.CheckPoint: TimeTrial.OnCheckpointTrigger(clientId, bodyKind, entering: true); break;
                case GateType.FinishLine: TimeTrial.OnTrigger_FinishLine(clientId, bodyKind); break;
            }
        }

        void OnTriggerExit(Collider other)
        {
            if (!NetworkRoles.IsServer) return;
            if (other == null) return;
            if (!TimeTrial.IsRaceActive(raceNumber)) return;

            // FinishLine is a one-shot enter event; QueueArea + CheckPoint
            // both care about exits.
            if (gate == GateType.FinishLine) return;

            if (!ResolveOwner(other, out var clientId, out var bodyKind)) return;

            if (gate == GateType.CheckPoint)
            {
                TimeTrial.OnCheckpointTrigger(clientId, bodyKind, entering: false);
                return;
            }

            // QueueArea exit fires when the PLAYER skates out; their puck
            // leaving doesn't start the timer (the player is the canonical
            // "I'm running now" signal).
            if (bodyKind != TriggerBodyKind.Player) return;
            TimeTrial.OnTrigger_QueueAreaExit(clientId);
        }

        /// <summary>
        /// Identify whether the entering collider belongs to a player
        /// body or a per-player puck, and resolve the owner's clientId.
        /// Returns false for face-off pucks, sticks, and anything else
        /// that isn't a tracked participant.
        /// </summary>
        private static bool ResolveOwner(Collider other, out ulong clientId, out TriggerBodyKind kind)
        {
            clientId = 0;
            kind = TriggerBodyKind.Player;

            var pb = other.GetComponentInParent<PlayerBody>();
            if (pb != null && pb.Player != null)
            {
                clientId = pb.Player.OwnerClientId;
                kind = TriggerBodyKind.Player;
                return true;
            }

            var puck = other.GetComponentInParent<Puck>();
            if (puck != null && PerPlayerConfigManager.TryGetPuckOwner(puck, out var pid))
            {
                clientId = pid;
                kind = TriggerBodyKind.Puck;
                return true;
            }
            return false;
        }
    }
}
