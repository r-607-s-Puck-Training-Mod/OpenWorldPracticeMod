using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Per-contact-pair mass scaling for stick↔puck collisions.  This is how
    /// the reference CompetitiveAdjustments mod implements
    /// <c>StickOnPuckInverseMass</c> — NOT by overwriting
    /// <c>Rigidbody.mass</c>, which would affect every collision the stick
    /// participates in.  Unity's <see cref="Physics.ContactModifyEvent"/>
    /// fires for every contact pair after the broadphase; for pairs where
    /// one collider is a puck and the other is a stick, we mutate the
    /// <c>ModifiableMassProperties</c> to scale the STICK side's inverse
    /// mass and inverse inertia by the preset's
    /// <c>StickOnPuckInverseMass</c> value.  The stick's base mass stays at
    /// whatever <see cref="PlayerConfigPatches.ApplyStickOneShot"/> wrote,
    /// so non-puck contacts (stick-vs-board, stick-vs-stick, etc.) are
    /// unaffected.
    ///
    /// Per-player policy: the STICK wielder's preset decides — matches the
    /// rest of our per-player stick behavior.  If no preset applies (Vanilla
    /// or goalie), the contact pair is left alone (default scale = 1).
    ///
    /// Lookup tables are InstanceID-keyed for O(1) check in the per-frame
    /// callback.  Populated by <see cref="RegisterPuckColliders"/> and
    /// <see cref="RegisterStickColliders"/> at puck / stick spawn, drained
    /// by the matching Unregister calls on despawn / mod unload.
    /// </summary>
    public static class StickPuckContactModifier
    {
        // PuckCollider InstanceID → owning Puck (for owner-lookup if we
        // ever change policy from stick-wielder to puck-owner).
        private static readonly Dictionary<EntityId, Puck> _puckColliders =
            new Dictionary<EntityId, Puck>();

        // Stick collider (mesh blade / mesh shaft / mid-stick box) InstanceID
        // → owning Stick.  Used to find the wielder for preset lookup.
        private static readonly Dictionary<EntityId, Stick> _stickColliders =
            new Dictionary<EntityId, Stick>();

        private static bool _subscribed;

        public static void Subscribe()
        {
            if (_subscribed) return;
            Physics.ContactModifyEvent += OnContactModify;
            _subscribed = true;
            Debug.Log("[OWP] StickPuckContactModifier: subscribed to Physics.ContactModifyEvent.");

            // Catch-up registration for objects that spawned BEFORE we
            // installed the OnNetworkPostSpawn patches.  Happens whenever
            // the mod is hot-loaded onto a running server (workshop
            // download mid-session, /reload, etc.) — those existing
            // pucks / sticks already passed their OnNetworkPostSpawn and
            // would otherwise miss the modifiable-contacts flag, so the
            // ContactModifyEvent handler would never see their pairs.
            try { RegisterExistingObjects(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] catch-up registration failed: " + ex.Message); }
        }

        private static void RegisterExistingObjects()
        {
            int pucks = 0, sticks = 0;
            var pm = GameApi.Find<PuckManager>();
            if (pm != null)
            {
                foreach (var puck in GameApi.GetPucks())
                {
                    if (puck == null) continue;
                    RegisterPuckColliders(puck);
                    pucks++;
                }
            }
            foreach (var stick in UnityEngine.Object.FindObjectsByType<Stick>(FindObjectsSortMode.None))
            {
                if (stick == null) continue;
                RegisterStickColliders(stick);
                sticks++;
            }
            if (pucks > 0 || sticks > 0)
                Debug.Log("[OWP] StickPuckContactModifier catch-up: registered "
                          + pucks + " puck(s) and " + sticks + " stick(s) that pre-existed mod load.");
        }

        public static void Unsubscribe()
        {
            if (!_subscribed) return;
            try { Physics.ContactModifyEvent -= OnContactModify; }
            catch (Exception ex) { Debug.LogWarning("[OWP] ContactModify unsubscribe: " + ex.Message); }
            _subscribed = false;
            _puckColliders.Clear();
            _stickColliders.Clear();
            Debug.Log("[OWP] StickPuckContactModifier: unsubscribed.");
        }

        /// <summary>
        /// Register the puck's two physics colliders (StickCollider used for
        /// blade contact, IceCollider used for ground / boards) as
        /// modifiable, and store the InstanceID→Puck mapping.  Called from
        /// the Puck.OnNetworkPostSpawn patch.
        /// </summary>
        public static void RegisterPuckColliders(Puck puck)
        {
            if (puck == null) return;
            var sc = puck.StickCollider;
            var ic = puck.IceCollider;
            if (sc != null)
            {
                sc.hasModifiableContacts = true;
                _puckColliders[sc.GetEntityId()] = puck;
            }
            if (ic != null)
            {
                ic.hasModifiableContacts = true;
                _puckColliders[ic.GetEntityId()] = puck;
            }
        }

        public static void UnregisterPuckColliders(Puck puck)
        {
            if (puck == null) return;
            // Drop entries that point to this puck.  We iterate keys since
            // sc / ic colliders may already be destroyed by the time the
            // despawn event fires.
            var stale = new List<EntityId>();
            foreach (var kvp in _puckColliders)
                if (kvp.Value == null || kvp.Value == puck) stale.Add(kvp.Key);
            foreach (var id in stale) _puckColliders.Remove(id);
        }

        /// <summary>
        /// Register a stick's mesh / box colliders as modifiable.  Called
        /// from the Stick.OnNetworkPostSpawn patch.  The reference mod also
        /// flags mid-stick box colliders here; we don't add those (the
        /// EnableMidStickCollider feature is out of scope), but if the user
        /// ever flips that to true on a Custom preset, this is the place
        /// to extend.
        /// </summary>
        public static void RegisterStickColliders(Stick stick)
        {
            if (stick == null) return;
            // The puck-vs-stick contact in vanilla happens against the
            // StickMesh children's MeshColliders — same set the reference
            // mod targets.  Walk the hierarchy and flag each.
            var meshColliders = stick.GetComponentsInChildren<MeshCollider>();
            foreach (var mc in meshColliders)
            {
                if (mc == null) continue;
                mc.hasModifiableContacts = true;
                _stickColliders[mc.GetEntityId()] = stick;
            }
        }

        public static void UnregisterStickColliders(Stick stick)
        {
            if (stick == null) return;
            var stale = new List<EntityId>();
            foreach (var kvp in _stickColliders)
                if (kvp.Value == null || kvp.Value == stick) stale.Add(kvp.Key);
            foreach (var id in stale) _stickColliders.Remove(id);
        }

        // ── The hot path ────────────────────────────────────────────────
        private static void OnContactModify(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs)
        {
            // Server-only check is implicit: pure clients never register
            // colliders here (RegisterPuckColliders / RegisterStickColliders
            // are called from server-gated patches), so the dicts are empty
            // on clients and every lookup misses.  Still cheap to early-out
            // if neither dict has any entries.
            if (_puckColliders.Count == 0 || _stickColliders.Count == 0) return;

            int n = pairs.Length;
            for (int i = 0; i < n; i++)
            {
                var pair = pairs[i];

                bool aPuck  = _puckColliders.ContainsKey(pair.colliderEntityId);
                bool bPuck  = _puckColliders.ContainsKey(pair.otherColliderEntityId);
                bool aStick = _stickColliders.TryGetValue(pair.colliderEntityId, out var stickA);
                bool bStick = _stickColliders.TryGetValue(pair.otherColliderEntityId, out var stickB);

                // Only care about puck↔stick pairs.  Stick↔stick and
                // puck↔puck pairs fall through with the default (1×) scale
                // — the reference mod also tweaks stick-vs-stick but that's
                // out of scope here.
                if (!((aPuck && bStick) || (aStick && bPuck))) continue;

                Stick stick = aStick ? stickA : stickB;
                if (stick == null) continue;

                // ── Last-touch stamp + curling invalid-touch ────────────
                // Every stick→puck contact updates the puck's PuckExtras
                // so the cross-cutting last-touch-in-queue gate (and the
                // CurlingDuel released-stone rule) can read who-touched-
                // me-where-when at scoring time.  Cheap: lazy GetComponent
                // + four field writes per contact.
                EntityId puckId = aPuck ? pair.colliderEntityId : pair.otherColliderEntityId;
                Puck puck   = _puckColliders.TryGetValue(puckId, out var pk) ? pk : null;
                if (puck != null)
                {
                    NotifyStickPuckContact(puck, stick);
                }

                float invMassScale = ResolveInverseMassScaleForStick(stick);
                if (invMassScale <= 0f) continue; // Vanilla preset → leave alone.

                var newMass = pair.massProperties;
                if (aStick)
                {
                    newMass.inverseMassScale    = invMassScale;
                    newMass.inverseInertiaScale = invMassScale;
                }
                else // bStick
                {
                    newMass.otherInverseMassScale    = invMassScale;
                    newMass.otherInverseInertiaScale = invMassScale;
                }
                pair.massProperties = newMass;
                pairs[i] = pair;
            }
        }

        /// <summary>
        /// Per-contact server-side hook.  Lazily attaches
        /// <see cref="PuckExtras"/> to the puck if missing, stamps the
        /// last-touch fields, and forwards to <see cref="CurlingDuel"/>
        /// so an active round can apply the released-stone invalidation
        /// rule.  Wrapped in try/catch so a per-contact exception can't
        /// break the contact-modify pipeline for unrelated pairs.
        /// </summary>
        private static void NotifyStickPuckContact(Puck puck, Stick stick)
        {
            try
            {
                if (puck == null || puck.Rigidbody == null) return;
                if (stick == null) return;
                var stickPlayer = stick.Player;
                if (stickPlayer == null) return;

                var extras = puck.GetComponent<PuckExtras>();
                if (extras == null) extras = puck.gameObject.AddComponent<PuckExtras>();

                Vector3 puckPos = puck.Rigidbody.position;
                float   now     = Time.time;
                extras.StampLastTouch(stickPlayer.OwnerClientId, puckPos, now);

                // Re-arm the idle-puck nudge for this player — touching a
                // puck means they're not idle.
                IdleSpawnPrompt.NoteTouch(stickPlayer.OwnerClientId);

                // Curling integration — the round controller decides
                // whether to flip the stone invalid (released + post-grace)
                // and whether to fire the HUD flash for the toucher.
                CurlingDuel.OnStickPuckContact(puck, extras, stickPlayer.OwnerClientId, now);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NotifyStickPuckContact threw: " + ex.Message);
            }
        }

        /// <summary>
        /// Look up the stick wielder's preset and return their
        /// StickOnPuckInverseMass.  Returns 0 if no preset is active
        /// (Vanilla / no values / no wielder) — caller treats that as
        /// "skip modification".  Goalies are NOT excluded — the reference
        /// CompetitivePuckTweaks mod has no role check in its
        /// ContactModifyEvent handler, so goalie saves use the same scale.
        /// </summary>
        private static float ResolveInverseMassScaleForStick(Stick stick)
        {
            var player = stick.Player;
            if (player == null) return 0f;
            var cfg = PlayerConfigPatches.ResolveForClient(player.OwnerClientId);
            if (cfg == null) return 0f;
            return cfg.StickOnPuckInverseMass;
        }
    }
}
