using System;
using System.Collections.Generic;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Tracks a set of <see cref="Physics.IgnoreCollision"/> pairs and applies
    /// changes DIFFERENTIALLY.  The previous design used by the per-frame
    /// collision systems (MinigameContactDisabler / TurnImmunity /
    /// TimeTrialPuckShield) restored EVERY pair and then re-applied the entire
    /// set every server frame — hundreds of <c>Physics.IgnoreCollision</c>
    /// toggles per frame during a busy minigame, even though the set barely
    /// changes frame-to-frame.  Each toggle mutates the physics broadphase
    /// pair table, so that churn is pure waste.
    ///
    /// Usage each frame:
    ///   set.BeginFrame();
    ///   ... set.Want(a, b) for every pair that should be ignored this frame ...
    ///   set.EndFrame();
    ///
    /// <see cref="EndFrame"/> compares the freshly-built "desired" set against
    /// the currently-applied set and issues IgnoreCollision ONLY for pairs that
    /// entered (ignore=true) or left (ignore=false) the set.  In the common
    /// steady state (same throwers, same stones) that's ZERO physics calls.
    ///
    /// Pairs are keyed by their two collider entity IDs in canonical order, so
    /// (a,b) and (b,a) collapse to one entry and an iteration-order flip between
    /// frames doesn't read as a spurious remove+add.
    ///
    /// <para>Guarded pairs.</para>
    /// <see cref="Want"/> takes an optional <c>guard</c> puck.  On removal, if the
    /// guard puck has since been taken over by the one-shot
    /// <see cref="PuckPlayerCollisionLock"/> (<see cref="PuckExtras.LockedFromPlayers"/>),
    /// the pair is dropped from tracking WITHOUT un-ignoring it — the lock
    /// applied its own ignore once and won't re-assert it, so restoring here
    /// would leave a thrown puck body-touchable.  This reproduces the exact
    /// skip-restore-when-locked rule the old <c>TurnImmunity.RestoreLastFrame</c>
    /// implemented.  Unguarded pairs (guard == null) are always restored.
    /// </summary>
    internal sealed class IgnoreCollisionSet
    {
        private struct PairKey : IEquatable<PairKey>
        {
            public EntityId First;
            public EntityId Second;

            public bool Equals(PairKey other)
            {
                return First == other.First && Second == other.Second;
            }

            public override bool Equals(object obj)
            {
                return obj is PairKey && Equals((PairKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked { return (First.GetHashCode() * 397) ^ Second.GetHashCode(); }
            }
        }

        private struct Entry
        {
            public Collider A;
            public Collider B;
            public Puck Guard;   // optional; see class summary
        }

        // Pairs currently ignored in the physics scene.
        private readonly Dictionary<PairKey, Entry> _applied;
        // Pairs requested for the in-progress frame (cleared each BeginFrame).
        private readonly Dictionary<PairKey, Entry> _desired;
        // Reused scratch for the keys to remove (can't mutate a dict mid-enumeration).
        private readonly List<PairKey> _removeScratch = new List<PairKey>(64);

        public IgnoreCollisionSet(int capacity = 128)
        {
            _applied = new Dictionary<PairKey, Entry>(capacity);
            _desired = new Dictionary<PairKey, Entry>(capacity);
        }

        private static PairKey Key(EntityId idA, EntityId idB)
        {
            return idA < idB
                ? new PairKey { First = idA, Second = idB }
                : new PairKey { First = idB, Second = idA };
        }

        /// <summary>Start building this frame's desired set.</summary>
        public void BeginFrame() => _desired.Clear();

        /// <summary>
        /// Request that (<paramref name="a"/>, <paramref name="b"/>) be ignored
        /// this frame.  Null colliders are skipped.  <paramref name="guard"/> is
        /// the optional puck whose lock-state defers restore (see class summary).
        /// </summary>
        public void Want(Collider a, Collider b, Puck guard = null)
        {
            if (a == null || b == null) return;
            PairKey k = Key(a.GetEntityId(), b.GetEntityId());
            // First writer wins; an unguarded request never gets a guard bolted
            // on, and we never generate the same pair twice with different
            // guards in practice (body and puck colliders are distinct).
            if (_desired.ContainsKey(k)) return;
            _desired[k] = new Entry { A = a, B = b, Guard = guard };
        }

        /// <summary>Apply the diff against the previously-applied set.</summary>
        public void EndFrame()
        {
            // Desired → ignore.  Re-assert pairs that are already applied too:
            // Unity drops an ignore when either collider is disabled and
            // re-enabled, so a one-shot call can silently lapse.
            foreach (var kv in _desired)
            {
                var e = kv.Value;
                if (e.A == null || e.B == null) continue;
                try { Physics.IgnoreCollision(e.A, e.B, true); }
                catch { continue; }
                if (!_applied.ContainsKey(kv.Key)) _applied[kv.Key] = e;
            }

            // Applied but no longer desired → restore (subject to guard).
            _removeScratch.Clear();
            foreach (var kv in _applied)
                if (!_desired.ContainsKey(kv.Key))
                    _removeScratch.Add(kv.Key);

            for (int i = 0; i < _removeScratch.Count; i++)
            {
                PairKey k = _removeScratch[i];
                Entry e = _applied[k];
                _applied.Remove(k);
                Restore(e);
            }
        }

        /// <summary>
        /// Hard restore of everything currently held — used on teardown.
        /// Honors guards (a lock-held puck pair is dropped, not un-ignored),
        /// matching the old <c>RestoreLastFrame</c> semantics.
        /// </summary>
        public void Clear()
        {
            foreach (var kv in _applied) Restore(kv.Value);
            _applied.Clear();
            _desired.Clear();
        }

        private static void Restore(Entry e)
        {
            if (e.Guard != null)
            {
                var pe = e.Guard.GetComponent<PuckExtras>();
                if (pe != null && pe.LockedFromPlayers) return;   // relinquish to the lock
            }
            if (e.A == null || e.B == null) return;   // collider destroyed; Unity already pruned the pair
            try { Physics.IgnoreCollision(e.A, e.B, false); }
            catch { }
        }
    }
}
