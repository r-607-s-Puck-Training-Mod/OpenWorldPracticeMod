using System.Collections.Generic;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>Open-world location each TELEPORT button targets.</summary>
    public enum ActivityKind
    {
        Skeeball,
        Curling,
        TimeTrials,
        Theatre,
        Waterfall,
        TinyRiver,
        Rapids,
        TargetPractice,
        Minigames,
        Cave,
    }

    /// <summary>
    /// Server-side teleport dispatch for the open-world activity
    /// shortcuts.  Each activity has one or more "slots" (a body
    /// position); the dispatcher picks the first slot that isn't
    /// already occupied by another player and teleports the caller
    /// there.  When every slot is full, the caller lands at slot 0
    /// with a lateral offset so they don't spawn INSIDE another
    /// player.
    ///
    /// Single-pair activities (Skeeball / Waterfall / TinyRiver /
    /// Rapids / TargetPractice) have one slot.  Two-pair activities
    /// (Curling / TimeTrials / Theatre) have two slots — the second
    /// player to teleport in fills the empty slot rather than
    /// stacking onto the first.
    /// </summary>
    public static class ActivityTeleporter
    {
        // Minimum distance another player can be from a slot for the
        // slot to count as "free".  1.5 m matches roughly two player
        // bodies worth of horizontal separation — anything closer
        // looks like they're standing on top of each other.
        private const float MinPlayerSeparation = 1.5f;

        // When every slot is occupied, the fallback offset pushes the
        // caller sideways from slot 0 by this much.  1 m is enough to
        // visually separate but small enough to keep the player near
        // the activity.
        private const float StackOffsetMeters = 1.0f;

        // Activity → ordered list of body positions to try.  Order
        // matters: slot 0 is preferred when nothing's occupied.
        private static readonly Dictionary<ActivityKind, Vector3[]> _slots
            = new Dictionary<ActivityKind, Vector3[]>
        {
            // Skeeball and Curling each carry the 8 lobby spots used
            // by their duel controllers (4 body coords + 4 blade
            // coords).  PickAvailableSlot walks them in order, so the
            // chat /owp_tp_<kind> command picks the first unoccupied
            // slot just like the duel-launch teleport does.
            { ActivityKind.Skeeball,       SkeeballDuel.LobbySpots },
            { ActivityKind.Curling,        CurlingDuel.LobbySpots },
            { ActivityKind.TimeTrials,     new[] { ActivityTeleports.TimeTrialsA_Body, ActivityTeleports.TimeTrialsB_Body, ActivityTeleports.TimeTrialsC_Body, ActivityTeleports.TimeTrialsD_Body } },
            { ActivityKind.Theatre,        new[] { ActivityTeleports.TheatreA_Body,    ActivityTeleports.TheatreB_Body } },
            { ActivityKind.Waterfall,      new[] { ActivityTeleports.Waterfall_Body } },
            { ActivityKind.TinyRiver,      new[] { ActivityTeleports.TinyRiver_Body } },
            { ActivityKind.Rapids,         new[] { ActivityTeleports.Rapids_Body } },
            { ActivityKind.TargetPractice, new[] { ActivityTeleports.TargetPractice_Body } },
            { ActivityKind.Minigames,      new[] { ActivityTeleports.Minigames_Body } },
            { ActivityKind.Cave,           new[] { ActivityTeleports.Cave_Body } },
        };

        /// <summary>
        /// Server-side: pick a slot, avoid stacking, teleport the
        /// caller, refresh their puck.  Safe to call on missing /
        /// invalid players (no-op).
        /// </summary>
        public static void TeleportTo(Player player, ActivityKind kind)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            if (!_slots.TryGetValue(kind, out var slots) || slots == null || slots.Length == 0) return;

            Vector3 spot = PickAvailableSlot(slots, player.OwnerClientId);
            TeleportPlayer(player, spot);
            // Refresh per-player puck so it's in front of the new
            // location — without this, a previously-spawned puck stays
            // at the player's old position (often kilometres away).
            PerPlayerConfigManager.SpawnInFront(player);
            // Player just teleported — brief stick-collision grace on the
            // refreshed puck so the body + stick snapping to the new spot
            // can't register a spurious touch.  (Manual /owp_spawn does
            // NOT get this; only a player teleport.)
            PuckStickGrace.Apply(PerPlayerConfigManager.TryGetPuck(player), PuckStickGrace.DefaultSeconds);
        }

        // Walk the slot list in order, return the first slot with no
        // other player within MinPlayerSeparation.  When everything's
        // occupied, return slot 0 + a lateral offset so the caller
        // doesn't spawn fully inside another player.
        private static Vector3 PickAvailableSlot(Vector3[] slots, ulong callerId)
        {
            var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
            if (pm == null) return slots[0];

            foreach (var slot in slots)
            {
                if (!IsSlotOccupied(slot, callerId, pm))
                    return slot;
            }

            // Every slot taken — offset from slot 0 perpendicular to
            // the inter-slot line if we have multiple slots, otherwise
            // pick a world +X offset.  Either way the caller lands
            // beside (not inside) an existing player.
            Vector3 offset;
            if (slots.Length >= 2)
            {
                Vector3 along = slots[1] - slots[0];
                along.y = 0f;
                if (along.sqrMagnitude > 0.0001f)
                {
                    Vector3 normalized = along.normalized;
                    offset = Vector3.Cross(Vector3.up, normalized) * StackOffsetMeters;
                }
                else offset = Vector3.right * StackOffsetMeters;
            }
            else
            {
                offset = Vector3.right * StackOffsetMeters;
            }
            return slots[0] + offset;
        }

        private static bool IsSlotOccupied(Vector3 slot, ulong callerId, PlayerManager pm)
        {
            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                if (p.OwnerClientId == callerId) continue;
                if (p.PlayerBody == null) continue;
                float d = Vector3.Distance(p.PlayerBody.transform.position, slot);
                if (d < MinPlayerSeparation) return true;
            }
            return false;
        }

        // Same teleport pattern PerPlayerConfigManager and DartsDuel
        // use — reflective PlayerBody.Server_Teleport with direct
        // Rigidbody-write fallback.  Preserves the player's current
        // facing rotation (we don't try to face a particular landmark
        // at the destination).
        private static void TeleportPlayer(Player player, Vector3 pos)
        {
            if (player.PlayerBody == null) return;
            Quaternion rot = player.PlayerBody.transform.rotation;
            Vector3 lifted = pos + Vector3.up * 1f;
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { lifted, rot });
                    return;
                }
            }
            catch { }

            var rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = lifted;
                rb.linearVelocity  = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }
    }
}
