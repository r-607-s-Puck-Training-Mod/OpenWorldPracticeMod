using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Server-side Harmony patches that apply each player's selected
    /// <see cref="ConfigPreset"/> to their own skater body / stick / puck.
    /// Replaces the global-config patches from the CompetitiveAdjustments
    /// mod with per-player lookups — every patch resolves the affected
    /// player via <c>__instance</c> and consults
    /// <see cref="PerPlayerConfigManager.GetPresetFor"/>.
    ///
    /// Vanilla preset short-circuits: the patches return without writing
    /// anything, so a Vanilla-preset player's physics fields are identical
    /// to base game.  That means a server with the mod loaded but every
    /// player on Vanilla is byte-for-byte equivalent to a vanilla server.
    ///
    /// Caveat: do NOT run this mod and the CompetitiveAdjustments mod on
    /// the same server.  Both would write to the same private fields and
    /// the last-writer-wins ordering is unpredictable.
    /// </summary>
    public static class PlayerConfigPatches
    {
        private const string HARMONY_ID = "openworldpractice.playerconfig";
        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;
            try
            {
                if (_harmony == null) _harmony = new Harmony(HARMONY_ID);
                _harmony.PatchAll(typeof(PlayerConfigPatches).Assembly);
                // The stick-on-puck inverse mass scale runs through Unity's
                // Physics.ContactModifyEvent — that's how the reference
                // CompetitiveAdjustments mod implements
                // StickOnPuckInverseMass.  Subscribe alongside the Harmony
                // install so colliders flagged in the spawn patches actually
                // get their contact pairs modified.
                StickPuckContactModifier.Subscribe();
                _patched = true;
                Debug.Log("[OWP] PlayerConfigPatches installed.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] PlayerConfigPatches install failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            try { StickPuckContactModifier.Unsubscribe(); } catch { }
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerConfigPatches uninstall failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // ── Lookup helpers ─────────────────────────────────────────────

        /// <summary>
        /// Resolve the active PresetValues for a given client id.  For
        /// Vanilla returns null (patches short-circuit).  For Ponce / PHL
        /// returns the baked constant.  For Custom returns the user's
        /// stored values, or null if they haven't pushed any yet (treated
        /// as Vanilla until the values arrive — safer than guessing).
        /// </summary>
        internal static PresetValues ResolveForClient(ulong clientId)
        {
            ConfigPreset preset = PerPlayerConfigManager.GetPresetFor(clientId);
            if (preset == ConfigPreset.Vanilla) return null;
            if (preset == ConfigPreset.Custom)
                return PerPlayerConfigManager.GetCustomValuesFor(clientId);
            return ConfigPresets.Get(preset);
        }

        /// <summary>
        /// Resolve the preset values for the owner of <paramref name="body"/>.
        /// Returns <c>null</c> when the lookup yields Vanilla — patches MUST
        /// early-return on null so vanilla players aren't touched.  Goalies
        /// now go through the same lookup as skaters; the per-patch code
        /// branches on role to apply goalie-specific values (Goalie* fields
        /// on the preset) instead of being entirely excluded.
        /// </summary>
        internal static PresetValues PresetForBody(PlayerBody body)
        {
            if (body == null) return null;
            // PlayerBody.OwnerClientId is the player's clientId (the body
            // NetworkObject is owned by the player, unlike Stick/Puck which
            // are server-owned).  Cheaper than dereferencing body.Player.
            return ResolveForClient(body.OwnerClientId);
        }

        internal static PresetValues PresetForStick(Stick stick)
        {
            // Stick.OwnerClientId is the SERVER, not the wielding player.
            // Resolve through PlayerReference (Stick.Player) to get the
            // actual player.  Returns null if the stick hasn't bound to a
            // player yet (e.g. early frames after spawn).
            if (stick == null) return null;
            var player = stick.Player;
            if (player == null) return null;
            return ResolveForClient(player.OwnerClientId);
        }

        internal static PresetValues PresetForStickPositioner(StickPositioner sp)
        {
            // Same situation as Stick — StickPositioner.OwnerClientId is
            // the server; resolve via PlayerReference to get the wielder.
            if (sp == null) return null;
            var player = sp.Player;
            if (player == null) return null;
            return ResolveForClient(player.OwnerClientId);
        }

        /// <summary>
        /// Is the owner of <paramref name="body"/> a goalie?  Helper for
        /// patches that need to branch on role.  Returns false for null /
        /// unresolved players (treats them as skater — safer to apply
        /// skater values to a half-spawned avatar than goalie ones).
        /// </summary>
        internal static bool IsGoalieBody(PlayerBody body)
        {
            var player = body?.Player;
            return player != null && player.Role == PlayerRole.Goalie;
        }

        internal static bool IsGoalieStickPositioner(StickPositioner sp)
        {
            var player = sp?.Player;
            return player != null && player.Role == PlayerRole.Goalie;
        }

        internal static PresetValues PresetForPuck(Puck puck)
        {
            // Pucks are owned by us (server) but tracked per-player via
            // PerPlayerConfigManager._pucks.  Resolve back to the owning
            // player to look up their preset.
            if (puck == null) return null;
            if (!NetworkRoles.IsServer) return null;
            var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
            if (owner == null) return null;
            return ResolveForClient(owner.OwnerClientId);
        }

        // ── One-shot apply helpers (hot-swap support) ────────────────────
        //
        // Fields that don't get rewritten every FixedUpdate (puck mass /
        // maxSpeed / stickTensor, stick mass / shaft gain, body groin layer
        // mask) need an explicit re-apply when the player switches preset
        // mid-session.  These helpers do that — they snapshot the original
        // value on first touch, then either write the preset value or
        // restore the original depending on the new preset.  Called from:
        //   - PerPlayerConfigManager.EnsurePuckFor (after _pucks register)
        //   - PerPlayerConfigManager.SetPreset (mid-session switch)
        //   - Stick.OnNetworkPostSpawn / PlayerBody.OnNetworkPostSpawn
        //     patches below (so a re-spawned avatar carries the current
        //     preset even if SetPreset isn't called again).
        //
        // Snapshots keyed by instance ID — never cleared.  Unity instance
        // IDs are unique per session, so collisions can't occur, and the
        // dict stays bounded by total spawns over a session (small).

        private static FieldInfo _fieldPuckMaxSpeed;
        private static FieldInfo _fieldPuckStickTensor;
        private static FieldInfo _fieldStickShaftGain;

        private static void EnsureFieldInfos()
        {
            if (_fieldPuckMaxSpeed == null)
                _fieldPuckMaxSpeed = AccessTools.Field(typeof(Puck), "maxSpeed");
            if (_fieldPuckStickTensor == null)
                _fieldPuckStickTensor = AccessTools.Field(typeof(Puck), "stickTensor");
            if (_fieldStickShaftGain == null)
                _fieldStickShaftGain = AccessTools.Field(typeof(Stick), "shaftHandleProportionalGain");
        }

        private struct BodyOriginals { public int GroinExcludeLayers; }
        private struct StickOriginals { public float Mass; public float ShaftGain; }
        private struct PuckOriginals  { public float Mass; public float Drag; public float MaxSpeed; public Vector3 StickTensor; }

        private static readonly Dictionary<EntityId, BodyOriginals>  _bodyOriginals  = new Dictionary<EntityId, BodyOriginals>();
        private static readonly Dictionary<EntityId, StickOriginals> _stickOriginals = new Dictionary<EntityId, StickOriginals>();
        private static readonly Dictionary<EntityId, PuckOriginals>  _puckOriginals  = new Dictionary<EntityId, PuckOriginals>();

        /// <summary>
        /// Apply the body-level preset values to <paramref name="body"/> (just
        /// the groin layer mask in the current scope).  Snapshots the
        /// original exclude-mask the first time it's called so a later
        /// switch back to Vanilla restores faithfully.  Safe to call on any
        /// peer — short-circuits on non-server.  Goalies are out of scope
        /// per the handoff and get no override.  Uses
        /// <see cref="ResolveForClient"/> so Custom presets read the
        /// per-client stored values; Vanilla / unresolved-Custom
        /// (values not yet pushed) restores from snapshot.
        /// </summary>
        public static void ApplyBodyOneShot(PlayerBody body)
        {
            if (!NetworkRoles.IsServer) return;
            if (body == null) return;
            // Groin layer masking applies to SKATERS ONLY — the reference
            // mod's PlayerBodyPatch early-returns before the groin block
            // when the body is a goalie ("if (isGoalie) return;"), so
            // EnablePuckThroughGroin doesn't affect goalies.  Goalies
            // still get the FixedUpdate-driven body fields (slideTurn /
            // stopDrag / balance / stamina) — that branch is in
            // PlayerBody_FixedUpdate_Patch.
            if (IsGoalieBody(body)) return;
            var mesh = body.PlayerMesh;
            if (mesh == null || mesh.PlayerGroin == null) return;
            var groinCollider = mesh.PlayerGroin.GetComponentInChildren<Collider>();
            if (groinCollider == null) return;
            int puckLayer = LayerMask.NameToLayer("Puck");
            if (puckLayer < 0) return;
            int puckBit = 1 << puckLayer;

            EntityId key = body.GetEntityId();
            if (!_bodyOriginals.ContainsKey(key))
                _bodyOriginals[key] = new BodyOriginals { GroinExcludeLayers = groinCollider.excludeLayers };

            int origMask = _bodyOriginals[key].GroinExcludeLayers;
            // Resolve values via ResolveForClient so Custom presets read
            // the per-client stored values.  Null = Vanilla OR Custom-
            // without-pushed-values; in both cases we restore the original.
            var cfg = ResolveForClient(body.OwnerClientId);
            // Vanilla path restores the original mask exactly.  Non-Vanilla
            // sets or clears the Puck bit relative to the original — that
            // way other modifications to excludeLayers (made by the game
            // for some other reason) are preserved.
            if (cfg == null)
                groinCollider.excludeLayers = origMask;
            else if (cfg.EnablePuckThroughGroin)
                groinCollider.excludeLayers = origMask | puckBit;
            else
                groinCollider.excludeLayers = origMask & ~puckBit;
        }

        /// <summary>
        /// Apply the stick-level preset values to <paramref name="stick"/>.
        /// Currently: rigidbody mass + shaftHandleProportionalGain.  See
        /// the OnNetworkPostSpawn patch comment for fields deliberately
        /// excluded (mid-stick collider, collision-matrix surgery, etc.).
        /// Goalies are out of scope and get no override.
        /// </summary>
        public static void ApplyStickOneShot(Stick stick)
        {
            if (!NetworkRoles.IsServer) return;
            if (stick == null) return;
            // Stick mass + shaft gain apply uniformly to goalies AND skaters
            // — the reference CompetitivePuckTweaks mod's StickPatch has no
            // role branch, just `__instance.Rigidbody.mass = StickMass`.
            var stickPlayer = stick.Player;
            EnsureFieldInfos();

            EntityId key = stick.GetEntityId();
            if (!_stickOriginals.ContainsKey(key))
            {
                float origMass = stick.Rigidbody != null ? stick.Rigidbody.mass : 0f;
                float origGain = _fieldStickShaftGain != null
                    ? (float)_fieldStickShaftGain.GetValue(stick)
                    : 0f;
                _stickOriginals[key] = new StickOriginals { Mass = origMass, ShaftGain = origGain };
            }
            var orig = _stickOriginals[key];

            // Resolve via the player on the stick (Stick.OwnerClientId is
            // the server, not the wielder).  ResolveForClient handles
            // Custom by consulting per-client stored values.
            var cfg = stickPlayer != null ? ResolveForClient(stickPlayer.OwnerClientId) : null;
            float mass = cfg != null ? cfg.StickMass                  : orig.Mass;
            float gain = cfg != null ? cfg.ShaftHandleProportionalGain : orig.ShaftGain;

            if (stick.Rigidbody != null) stick.Rigidbody.mass = mass;
            _fieldStickShaftGain?.SetValue(stick, gain);
        }

        /// <summary>
        /// Apply the puck-level preset values to <paramref name="puck"/>.
        /// Writes mass / linearDamping (base drag — speed-dependent term is
        /// layered on top in Puck.FixedUpdate) / maxSpeed / stickTensor.
        /// Restores originals on Vanilla.
        /// </summary>
        public static void ApplyPuckOneShot(Puck puck)
        {
            if (!NetworkRoles.IsServer) return;
            if (puck == null || puck.Rigidbody == null) return;
            EnsureFieldInfos();

            EntityId key = puck.GetEntityId();
            if (!_puckOriginals.ContainsKey(key))
            {
                float maxSpeed = _fieldPuckMaxSpeed != null ? (float)_fieldPuckMaxSpeed.GetValue(puck) : 0f;
                Vector3 tensor = _fieldPuckStickTensor != null ? (Vector3)_fieldPuckStickTensor.GetValue(puck) : Vector3.zero;
                _puckOriginals[key] = new PuckOriginals
                {
                    Mass        = puck.Rigidbody.mass,
                    Drag        = puck.Rigidbody.linearDamping,
                    MaxSpeed    = maxSpeed,
                    StickTensor = tensor,
                };
            }
            var orig = _puckOriginals[key];

            // Resolve via owner lookup so Custom presets read the per-client
            // values.  Pucks not owned by any tracked player (vanilla face-
            // off pucks, etc.) get null → restore originals (no-op since
            // we just captured them).
            var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
            var cfg = owner != null ? ResolveForClient(owner.OwnerClientId) : null;
            float mass     = cfg != null ? cfg.PuckMass     : orig.Mass;
            float drag     = cfg != null ? cfg.PuckDrag     : orig.Drag;
            float maxSpd   = cfg != null ? cfg.PuckMaxSpeed : orig.MaxSpeed;
            Vector3 tens   = cfg != null
                ? new Vector3(cfg.PuckStickTensorX, cfg.PuckStickTensorY, cfg.PuckStickTensorZ)
                : orig.StickTensor;

            puck.Rigidbody.mass          = mass;
            puck.Rigidbody.linearDamping = drag;
            _fieldPuckMaxSpeed?.SetValue(puck, maxSpd);
            _fieldPuckStickTensor?.SetValue(puck, tens);
        }

        // ── Snapshot pruning (called on body/stick/puck despawn) ────────
        // Stale snapshot entries don't break correctness (Unity InstanceIDs
        // are session-unique so collisions can't happen) but the dicts grow
        // monotonically across long sessions.  These helpers let
        // PerPlayerConfigManager drop entries when the underlying object
        // goes away.

        internal static void DropBodySnapshot(EntityId instanceId)
        {
            _bodyOriginals.Remove(instanceId);
        }

        internal static void DropStickSnapshot(EntityId instanceId)
        {
            _stickOriginals.Remove(instanceId);
        }

        internal static void DropPuckSnapshot(EntityId instanceId)
        {
            _puckOriginals.Remove(instanceId);
        }

        // ── Force-restore helpers (mod-unload path) ─────────────────────
        // ApplyXOneShot restores when ResolveForClient returns null
        // (Vanilla preset / no values), but on mod-unload we want a clean
        // restore that doesn't depend on the preset registry being intact.
        // These walk the snapshot dicts directly and write the captured
        // prefab values back to the live instance.  Safe to call once,
        // idempotent (TryGetValue + write).

        internal static void RestoreBodyToOriginal(PlayerBody body)
        {
            if (body == null) return;
            if (!_bodyOriginals.TryGetValue(body.GetEntityId(), out var orig)) return;
            var mesh = body.PlayerMesh;
            if (mesh == null || mesh.PlayerGroin == null) return;
            var groinCollider = mesh.PlayerGroin.GetComponentInChildren<Collider>();
            if (groinCollider == null) return;
            groinCollider.excludeLayers = orig.GroinExcludeLayers;
        }

        internal static void RestoreStickToOriginal(Stick stick)
        {
            if (stick == null) return;
            if (!_stickOriginals.TryGetValue(stick.GetEntityId(), out var orig)) return;
            EnsureFieldInfos();
            if (stick.Rigidbody != null) stick.Rigidbody.mass = orig.Mass;
            _fieldStickShaftGain?.SetValue(stick, orig.ShaftGain);
        }

        internal static void RestorePuckToOriginal(Puck puck)
        {
            if (puck == null || puck.Rigidbody == null) return;
            if (!_puckOriginals.TryGetValue(puck.GetEntityId(), out var orig)) return;
            EnsureFieldInfos();
            puck.Rigidbody.mass          = orig.Mass;
            puck.Rigidbody.linearDamping = orig.Drag;
            _fieldPuckMaxSpeed?.SetValue(puck, orig.MaxSpeed);
            _fieldPuckStickTensor?.SetValue(puck, orig.StickTensor);
        }

        /// <summary>
        /// Mod-unload helper: walk every live avatar on the server and write
        /// the snapshotted prefab values back, restoring vanilla physics on
        /// every connected player.  Without this, calling
        /// <see cref="Disable"/> while bodies / sticks are live would leave
        /// them at preset values until next respawn — the Harmony patches
        /// that would otherwise restore on Vanilla stop firing the instant
        /// they're unpatched.  Pucks are handled separately (despawned by
        /// <c>PerPlayerConfigManager.Shutdown</c>).
        /// </summary>
        public static void RestoreAllLiveAvatars()
        {
            if (!NetworkRoles.IsServer) return;
            var pm = GameApi.Players;
            if (pm == null) return;

            foreach (var player in pm.GetPlayers())
            {
                if (player == null) continue;
                try
                {
                    var body = player.PlayerBody;
                    if (body != null)
                    {
                        RestoreBodyToOriginal(body);
                        PlayerBody_FixedUpdate_Patch.RestoreInstance(body);
                        if (body.Movement != null)
                            Movement_FixedUpdate_Patch.RestoreInstance(body.Movement);
                        if (body.VelocityLean != null)
                            VelocityLean_FixedUpdate_Patch.RestoreInstance(body.VelocityLean);
                    }
                    var stick = player.Stick;
                    if (stick != null) RestoreStickToOriginal(stick);
                    var sp = player.StickPositioner;
                    if (sp != null) StickPositioner_FixedUpdate_Patch.RestoreInstance(sp);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] RestoreAllLiveAvatars: per-player restore threw: " + ex.Message);
                }
            }
        }
    }

    // ── Skater body movement ──────────────────────────────────────────────
    //
    // Replaces MovementPatch / ScalingTurnSpeedPatch from CompetitiveAdjustments
    // — same field writes, but resolved against the owning player's preset
    // every tick instead of a global static config.
    //
    // We do NOT patch Movement.Start (the reference does) because Start fires
    // before the player has selected a preset.  Writing fields each FixedUpdate
    // tick instead keeps the values fresh and picks up mid-session preset
    // changes automatically.

    [HarmonyPatch(typeof(Movement), "FixedUpdate")]
    internal static class Movement_FixedUpdate_Patch
    {
        // Per-instance slide-time tracker, replicating the reference's
        // FloatComponent.  Keyed by Movement instance ID.
        private static readonly Dictionary<EntityId, float> _slideTime = new Dictionary<EntityId, float>();

        // Snapshot of prefab field values, captured on first non-Vanilla
        // application.  Used to restore on Vanilla switch — without this,
        // a Ponce→Vanilla flip would leave the player at Ponce's turn /
        // accel / max-speed values until the body respawns.  Snapshot is
        // never dropped: subsequent non-Vanilla switches reuse it (the
        // game never modifies these fields itself, so the snapshot stays
        // representative of vanilla).
        private struct Originals
        {
            public float TurnAccel, TurnBrakeAccel, TurnMaxSpeed, TurnDrag;
            public float ForwardsAccel, ForwardsSprintAccel, BackwardsAccel, BackwardsSprintAccel;
            public float MaxForwardsSpeed, MaxForwardsSprintSpeed, MaxBackwardsSpeed, MaxBackwardsSprintSpeed;
        }
        private static readonly Dictionary<EntityId, Originals> _originals = new Dictionary<EntityId, Originals>();

        // Field cache for the force-restore path (RestoreInstance).  The
        // patch prefix uses Harmony's ___field bridge so we don't need
        // reflection there; for the unload path we have to write the
        // private fields directly.
        private static FieldInfo _fTurnAccel, _fTurnBrakeAccel, _fTurnMaxSpeed, _fTurnDrag;
        private static FieldInfo _fFwdAccel, _fFwdSprintAccel, _fBackAccel, _fBackSprintAccel;
        private static FieldInfo _fMaxFwd, _fMaxFwdSprint, _fMaxBack, _fMaxBackSprint;

        private static void EnsureFields()
        {
            if (_fTurnAccel != null) return;
            var t = typeof(Movement);
            _fTurnAccel        = AccessTools.Field(t, "turnAcceleration");
            _fTurnBrakeAccel   = AccessTools.Field(t, "turnBrakeAcceleration");
            _fTurnMaxSpeed     = AccessTools.Field(t, "turnMaxSpeed");
            _fTurnDrag         = AccessTools.Field(t, "turnDrag");
            _fFwdAccel         = AccessTools.Field(t, "forwardsAcceleration");
            _fFwdSprintAccel   = AccessTools.Field(t, "forwardsSprintAcceleration");
            _fBackAccel        = AccessTools.Field(t, "backwardsAcceleration");
            _fBackSprintAccel  = AccessTools.Field(t, "backwardsSprintAcceleration");
            _fMaxFwd           = AccessTools.Field(t, "maxForwardsSpeed");
            _fMaxFwdSprint     = AccessTools.Field(t, "maxForwardsSprintSpeed");
            _fMaxBack          = AccessTools.Field(t, "maxBackwardsSpeed");
            _fMaxBackSprint    = AccessTools.Field(t, "maxBackwardsSprintSpeed");
        }

        /// <summary>Write the snapshot's prefab values back to <paramref name="m"/>.</summary>
        internal static void RestoreInstance(Movement m)
        {
            if (m == null) return;
            if (!_originals.TryGetValue(m.GetEntityId(), out var orig)) return;
            EnsureFields();
            _fTurnAccel?.SetValue(m, orig.TurnAccel);
            _fTurnBrakeAccel?.SetValue(m, orig.TurnBrakeAccel);
            _fTurnMaxSpeed?.SetValue(m, orig.TurnMaxSpeed);
            _fTurnDrag?.SetValue(m, orig.TurnDrag);
            _fFwdAccel?.SetValue(m, orig.ForwardsAccel);
            _fFwdSprintAccel?.SetValue(m, orig.ForwardsSprintAccel);
            _fBackAccel?.SetValue(m, orig.BackwardsAccel);
            _fBackSprintAccel?.SetValue(m, orig.BackwardsSprintAccel);
            _fMaxFwd?.SetValue(m, orig.MaxForwardsSpeed);
            _fMaxFwdSprint?.SetValue(m, orig.MaxForwardsSprintSpeed);
            _fMaxBack?.SetValue(m, orig.MaxBackwardsSpeed);
            _fMaxBackSprint?.SetValue(m, orig.MaxBackwardsSprintSpeed);
        }

        internal static void DropSnapshot(EntityId instanceId)
        {
            _originals.Remove(instanceId);
            _slideTime.Remove(instanceId);
        }

        [HarmonyPrefix]
        public static void Prefix(Movement __instance,
            ref float ___turnAcceleration, ref float ___turnBrakeAcceleration,
            ref float ___turnMaxSpeed, ref float ___turnDrag,
            ref float ___forwardsAcceleration, ref float ___forwardsSprintAcceleration,
            ref float ___backwardsAcceleration, ref float ___backwardsSprintAcceleration,
            ref float ___maxForwardsSpeed, ref float ___maxForwardsSprintSpeed,
            ref float ___maxBackwardsSpeed, ref float ___maxBackwardsSprintSpeed)
        {
            if (!NetworkRoles.IsServer) return;
            PlayerBody playerBody = GameApi.GetPlayerBody(__instance);
            if (__instance == null || playerBody == null) return;
            EntityId key = __instance.GetEntityId();
            var cfg = PlayerConfigPatches.PresetForBody(playerBody);

            if (cfg == null)
            {
                // Vanilla — restore prefab values if we previously wrote.
                // No snapshot = we never touched this Movement, so the
                // fields still hold prefab values and there's nothing to do.
                if (_originals.TryGetValue(key, out var orig))
                {
                    ___turnAcceleration         = orig.TurnAccel;
                    ___turnBrakeAcceleration    = orig.TurnBrakeAccel;
                    ___turnMaxSpeed             = orig.TurnMaxSpeed;
                    ___turnDrag                 = orig.TurnDrag;
                    ___forwardsAcceleration     = orig.ForwardsAccel;
                    ___forwardsSprintAcceleration = orig.ForwardsSprintAccel;
                    ___backwardsAcceleration    = orig.BackwardsAccel;
                    ___backwardsSprintAcceleration = orig.BackwardsSprintAccel;
                    ___maxForwardsSpeed         = orig.MaxForwardsSpeed;
                    ___maxForwardsSprintSpeed   = orig.MaxForwardsSprintSpeed;
                    ___maxBackwardsSpeed        = orig.MaxBackwardsSpeed;
                    ___maxBackwardsSprintSpeed  = orig.MaxBackwardsSprintSpeed;
                }
                return;
            }

            // Snapshot the prefab values the first time we overwrite them.
            if (!_originals.ContainsKey(key))
            {
                _originals[key] = new Originals
                {
                    TurnAccel                   = ___turnAcceleration,
                    TurnBrakeAccel              = ___turnBrakeAcceleration,
                    TurnMaxSpeed                = ___turnMaxSpeed,
                    TurnDrag                    = ___turnDrag,
                    ForwardsAccel               = ___forwardsAcceleration,
                    ForwardsSprintAccel         = ___forwardsSprintAcceleration,
                    BackwardsAccel              = ___backwardsAcceleration,
                    BackwardsSprintAccel        = ___backwardsSprintAcceleration,
                    MaxForwardsSpeed            = ___maxForwardsSpeed,
                    MaxForwardsSprintSpeed      = ___maxForwardsSprintSpeed,
                    MaxBackwardsSpeed           = ___maxBackwardsSpeed,
                    MaxBackwardsSprintSpeed     = ___maxBackwardsSprintSpeed,
                };
            }

            // Goalie branch — the reference mod sets goalie max speeds +
            // turn fields at Movement.Start (one-shot) and SKIPS the per-
            // tick scaling logic entirely for goalies.  We do the same
            // per tick so mid-session preset changes apply immediately,
            // but the writes are static (no speed-dependent scaling) and
            // the fwd/back accel fields are left at vanilla values.
            if (PlayerConfigPatches.IsGoalieBody(playerBody))
            {
                ___maxForwardsSpeed         = cfg.GoalieMaxForwardsSpeed;
                ___maxForwardsSprintSpeed   = cfg.GoalieMaxForwardsSprintSpeed;
                ___maxBackwardsSpeed        = cfg.GoalieMaxBackwardsSpeed;
                ___maxBackwardsSprintSpeed  = cfg.GoalieMaxBackwardsSprintSpeed;
                ___turnMaxSpeed             = cfg.GoalieTurnMaxSpeed;
                ___turnAcceleration         = cfg.GoalieTurnAcceleration;
                ___turnBrakeAcceleration    = cfg.GoalieTurnBrakeAcceleration;
                ___turnDrag                 = cfg.GoalieTurnDrag;
                // No slide / post-slide / accel-scaling branch for goalies
                // — they use static turn + max-speed values.
                return;
            }

            // Persistent caps (rewritten each tick rather than once-at-spawn
            // so a mid-session preset change applies immediately).
            ___maxForwardsSpeed         = cfg.MaxForwardsSpeed;
            ___maxForwardsSprintSpeed   = cfg.MaxForwardsSprintSpeed;
            ___maxBackwardsSpeed        = cfg.MaxBackwardsSpeed;
            ___maxBackwardsSprintSpeed  = cfg.MaxBackwardsSprintSpeed;
            ___turnDrag                 = cfg.TurnDrag;

            // Speed-dependent acceleration ramp.  Mirrors the reference's
            // ScalingTurnSpeedPatch: each acceleration field decays linearly
            // with speed, clamped to a Min floor.  PHL config has nonzero
            // scaling values; Ponce config has all scaling = 0 which makes
            // this a plain field-write (no ramp).
            float speed = __instance.Speed;
            ___forwardsAcceleration         = Mathf.Max(cfg.ForwardsAccelerationBase
                                                        - speed * cfg.ForwardsAccelerationScaling,
                                                        cfg.ForwardsAccelerationMin);
            ___forwardsSprintAcceleration   = Mathf.Max(cfg.ForwardsSprintAccelerationBase
                                                        - speed * cfg.ForwardsSprintAccelerationScaling,
                                                        cfg.ForwardsSprintAccelerationMin);
            ___backwardsAcceleration        = Mathf.Max(cfg.BackwardsAccelerationBase
                                                        - speed * cfg.BackwardsAccelerationScaling,
                                                        cfg.BackwardsAccelerationMin);
            ___backwardsSprintAcceleration  = Mathf.Max(cfg.BackwardsSprintAccelerationBase
                                                        - speed * cfg.BackwardsSprintAccelerationScaling,
                                                        cfg.BackwardsSprintAccelerationMin);

            // Slide / post-slide turn handling.  When the player is in a
            // slide, they get the base turn accel + slide-multiplier.  For
            // PostSlideTurnTime seconds afterwards they get the post-slide
            // numbers.  Both reduce to the base turn values otherwise.
            float slideTimeLeft;
            _slideTime.TryGetValue(key, out slideTimeLeft);

            if (playerBody.IsSliding)
            {
                ___turnAcceleration      = cfg.TurnAccelerationBase - speed * cfg.TurnAccelerationScaling;
                ___turnBrakeAcceleration = cfg.TurnBrakeAccelerationBase - speed * cfg.TurnBrakeAccelerationScaling;
                slideTimeLeft = cfg.PostSlideTurnTime;
            }
            else if (slideTimeLeft > 0f)
            {
                slideTimeLeft -= Time.fixedDeltaTime;
                ___turnMaxSpeed          = cfg.PostSlideTurnMax;
                ___turnAcceleration      = cfg.PostSlideTurnAcceleration;
                ___turnBrakeAcceleration = cfg.PostSlideBrakeAcceleration;
            }
            else
            {
                ___turnBrakeAcceleration = cfg.TurnBrakeAccelerationBase - speed * cfg.TurnBrakeAccelerationScaling;
                ___turnAcceleration      = cfg.TurnAccelerationBase - speed * cfg.TurnAccelerationScaling;
                float defaultTurn = cfg.TurnMaxSpeedBase - speed * cfg.TurnMaxSpeedScaling;
                if (___turnMaxSpeed - Time.fixedDeltaTime < defaultTurn) ___turnMaxSpeed = defaultTurn;
                else                                                     ___turnMaxSpeed -= Time.fixedDeltaTime;
            }

            _slideTime[key] = slideTimeLeft;
        }
    }

    // ── PlayerBody fields (slide / stop / balance / stamina) ─────────────
    //
    // Replaces the in-scope subset of Tweaks.PlayerBodyPatch +
    // StaminaPatch.PlayerBody_OnNetworkSpawn_Patch.  We deliberately do NOT
    // touch: tackle thresholds, collider radii, custom torso, smaller-models,
    // puck-through-bodies (only puck-through-groin is in scope).

    [HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
    internal static class PlayerBody_FixedUpdate_Patch
    {
        // Sprint frame counter — replicates StaminaPatch's behaviour: on
        // every other physics tick while sprinting, add an offset to the
        // stamina so the drain rate effectively differs from the base
        // SprintStaminaDrainRate.  Cleared on GameOver to keep stale
        // NetworkObjectIds from leaking across matches.
        internal static readonly Dictionary<ulong, int> SprintFrames = new Dictionary<ulong, int>();

        // Snapshot of prefab values for Vanilla-restore.  See the comment
        // on Movement_FixedUpdate_Patch._originals for the full rationale.
        private struct Originals
        {
            public float SlideTurnMul, StopDrag, BalanceRecoveryTime, SlideDrag;
            public float StaminaRegen, SprintDrain, JumpDrain;
        }
        private static readonly Dictionary<EntityId, Originals> _originals = new Dictionary<EntityId, Originals>();

        private static FieldInfo _fSlideTurnMul, _fStopDrag, _fBalanceRecovery, _fSlideDrag;
        private static FieldInfo _fStaminaRegen, _fSprintDrain, _fJumpDrain;

        private static void EnsureFields()
        {
            if (_fSlideTurnMul != null) return;
            var t = typeof(PlayerBody);
            _fSlideTurnMul    = AccessTools.Field(t, "slideTurnMultiplier");
            _fStopDrag        = AccessTools.Field(t, "stopDrag");
            _fBalanceRecovery = AccessTools.Field(t, "balanceRecoveryTime");
            _fSlideDrag       = AccessTools.Field(t, "slideDrag");
            _fStaminaRegen    = AccessTools.Field(t, "staminaRegenerationRate");
            _fSprintDrain     = AccessTools.Field(t, "sprintStaminaDrainRate");
            _fJumpDrain       = AccessTools.Field(t, "jumpStaminaDrain");
        }

        internal static void RestoreInstance(PlayerBody b)
        {
            if (b == null) return;
            if (!_originals.TryGetValue(b.GetEntityId(), out var orig)) return;
            EnsureFields();
            _fSlideTurnMul?.SetValue(b, orig.SlideTurnMul);
            _fStopDrag?.SetValue(b, orig.StopDrag);
            _fBalanceRecovery?.SetValue(b, orig.BalanceRecoveryTime);
            _fSlideDrag?.SetValue(b, orig.SlideDrag);
            _fStaminaRegen?.SetValue(b, orig.StaminaRegen);
            _fSprintDrain?.SetValue(b, orig.SprintDrain);
            _fJumpDrain?.SetValue(b, orig.JumpDrain);
        }

        internal static void DropSnapshot(EntityId instanceId)
        {
            _originals.Remove(instanceId);
        }

        [HarmonyPrefix]
        public static void Prefix(PlayerBody __instance,
            ref float ___slideTurnMultiplier, ref float ___stopDrag,
            ref float ___balanceRecoveryTime, ref float ___slideDrag,
            ref float ___staminaRegenerationRate, ref float ___sprintStaminaDrainRate,
            ref float ___jumpStaminaDrain)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null) return;
            EntityId key = __instance.GetEntityId();
            var cfg = PlayerConfigPatches.PresetForBody(__instance);

            if (cfg == null)
            {
                // Parkour overrides stamina below; snapshot the prefab values
                // first so they come back once the player leaves the race.
                if (!_originals.ContainsKey(key) && ParkourMinigame.IsParticipant(__instance.OwnerClientId))
                {
                    _originals[key] = new Originals
                    {
                        SlideTurnMul        = ___slideTurnMultiplier,
                        StopDrag            = ___stopDrag,
                        BalanceRecoveryTime = ___balanceRecoveryTime,
                        SlideDrag           = ___slideDrag,
                        StaminaRegen        = ___staminaRegenerationRate,
                        SprintDrain         = ___sprintStaminaDrainRate,
                        JumpDrain           = ___jumpStaminaDrain,
                    };
                }
                if (_originals.TryGetValue(key, out var orig))
                {
                    ___slideTurnMultiplier     = orig.SlideTurnMul;
                    ___stopDrag                = orig.StopDrag;
                    ___balanceRecoveryTime     = orig.BalanceRecoveryTime;
                    ___slideDrag               = orig.SlideDrag;
                    ___staminaRegenerationRate = orig.StaminaRegen;
                    ___sprintStaminaDrainRate  = orig.SprintDrain;
                    ___jumpStaminaDrain        = orig.JumpDrain;
                }
                ApplyParkourStamina(__instance, ref ___staminaRegenerationRate,
                    ref ___sprintStaminaDrainRate, ref ___jumpStaminaDrain);
                return;
            }

            if (!_originals.ContainsKey(key))
            {
                _originals[key] = new Originals
                {
                    SlideTurnMul        = ___slideTurnMultiplier,
                    StopDrag            = ___stopDrag,
                    BalanceRecoveryTime = ___balanceRecoveryTime,
                    SlideDrag           = ___slideDrag,
                    StaminaRegen        = ___staminaRegenerationRate,
                    SprintDrain         = ___sprintStaminaDrainRate,
                    JumpDrain           = ___jumpStaminaDrain,
                };
            }

            // Most body fields apply to BOTH goalies and skaters — the
            // reference mod's PlayerBodyPatch sets slideTurnMul / stopDrag /
            // balance / tackle* / bounciness before its `isGoalie` early-
            // return, and the stamina fields (handled by StaminaPatch) also
            // apply to both roles.  SlideDrag is the ONLY skater-only body
            // field: the reference applies it inside the post-isGoalie
            // branch.
            ___slideTurnMultiplier     = cfg.SlideTurnMultiplier;
            ___stopDrag                = cfg.StopDrag;
            ___balanceRecoveryTime     = cfg.BalanceRecoveryTime;
            ___staminaRegenerationRate = cfg.StaminaRegenerationRate;
            ___sprintStaminaDrainRate  = cfg.SprintStaminaDrainRate;
            ___jumpStaminaDrain        = cfg.JumpStaminaDrain;

            bool isGoalie = PlayerConfigPatches.IsGoalieBody(__instance);
            if (!isGoalie)
            {
                ___slideDrag = cfg.SlideDrag;
            }
            else if (_originals.TryGetValue(key, out var origGoalie))
            {
                // Restore SlideDrag to prefab on goalies (in case it was
                // written when the player was a skater pre-team-swap).
                ___slideDrag = origGoalie.SlideDrag;
            }

            if (ApplyParkourStamina(__instance, ref ___staminaRegenerationRate,
                    ref ___sprintStaminaDrainRate, ref ___jumpStaminaDrain))
                return;

            // Sprint stamina drain offset — adds back a fraction of the
            // drained stamina every other tick (matches StaminaPatch's
            // pattern).  Without this the SprintStaminaDrainRate field
            // would fully govern drain speed, which would land off the
            // numbers the JSON expects.
            int frame;
            if (!SprintFrames.TryGetValue(__instance.NetworkObjectId, out frame))
                frame = 0;

            if (__instance.IsSprinting)
            {
                frame++;
                if (frame % 2 == 0)
                {
                    GameApi.AddStamina(__instance, Time.fixedDeltaTime
                        * cfg.SprintStaminaDrainRateOffset * 2f);
                }
            }
            else
            {
                frame = 0;
            }
            SprintFrames[__instance.NetworkObjectId] = frame;
        }

        /// <summary>
        /// Parkour racers get effectively unlimited stamina: fast regen and no
        /// sprint or jump drain.  Returns true when the override applied.
        /// </summary>
        private static bool ApplyParkourStamina(PlayerBody body, ref float regen, ref float sprintDrain, ref float jumpDrain)
        {
            if (!ParkourMinigame.IsParticipant(body.OwnerClientId)) return false;
            regen = Mathf.Max(regen, 30f);
            sprintDrain = 0f;
            jumpDrain = 0f;
            SprintFrames[body.NetworkObjectId] = 0;
            return true;
        }
    }

    // Wipe the sprint-frame map at GameOver so stale NetworkObjectIds from
    // prior matches don't leak across games (mirrors StaminaPatch).
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.Server_SetGameState))]
    internal static class GameManager_SetGameState_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(GamePhase? phase)
        {
            if (phase == GamePhase.GameOver)
                PlayerBody_FixedUpdate_Patch.SprintFrames.Clear();
        }
    }

    // ── VelocityLean (AngularForceMultiplier) ────────────────────────────

    [HarmonyPatch(typeof(VelocityLean), "FixedUpdate")]
    internal static class VelocityLean_FixedUpdate_Patch
    {
        // Snapshot of prefab angularForceMultiplier per VelocityLean instance.
        // Vanilla path restores from this when present.
        private static readonly Dictionary<EntityId, float> _originalAngular = new Dictionary<EntityId, float>();

        private static FieldInfo _fAngular;
        private static void EnsureFields()
        {
            if (_fAngular == null)
                _fAngular = AccessTools.Field(typeof(VelocityLean), "angularForceMultiplier");
        }

        internal static void RestoreInstance(VelocityLean v)
        {
            if (v == null) return;
            if (!_originalAngular.TryGetValue(v.GetEntityId(), out var orig)) return;
            EnsureFields();
            _fAngular?.SetValue(v, orig);
        }

        internal static void DropSnapshot(EntityId instanceId)
        {
            _originalAngular.Remove(instanceId);
        }

        [HarmonyPrefix]
        public static void Prefix(VelocityLean __instance, ref float ___angularForceMultiplier)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null) return;
            // VelocityLean lives on the same GameObject as PlayerBody.
            var body = __instance.GetComponent<PlayerBody>();
            if (body == null) return;
            EntityId key = __instance.GetEntityId();
            var cfg = PlayerConfigPatches.PresetForBody(body);

            if (cfg == null)
            {
                if (_originalAngular.TryGetValue(key, out var orig))
                    ___angularForceMultiplier = orig;
                return;
            }

            if (!_originalAngular.ContainsKey(key))
                _originalAngular[key] = ___angularForceMultiplier;
            ___angularForceMultiplier = cfg.AngularForceMultiplier;
        }
    }

    // ── Stick fields ─────────────────────────────────────────────────────
    //
    // Replaces Tweaks.StickPatch (in-scope subset only).  We deliberately do
    // NOT port: own-body collision ignores (depends on StickBodyCollision
    // which is out of scope), mid-stick collider geometry tweaks beyond the
    // enable bit, cross-stick collision ignores (those rely on global stick
    // state and are dangerous when only some players have non-Vanilla
    // presets enabled — leave the game's defaults).

    [HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
    internal static class Stick_OnNetworkPostSpawn_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Stick __instance)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null) return;
            var player = __instance.Player;
            if (player == null) return;
            // ApplyStickOneShot handles snapshot + apply for both Vanilla
            // (restore) and non-Vanilla (preset values).  Mid-session
            // preset changes route through PerPlayerConfigManager.SetPreset
            // which also calls this helper, so the stick stays in sync
            // without needing per-tick writes.
            //
            // EnableMidStickCollider / DisableShaftCollision / DisableStickCollision
            // are stored on the preset but unused — they need physics-layer
            // surgery that the reference mod does globally.  Doing it
            // per-player while other players run different presets risks
            // asymmetric collisions.
            PlayerConfigPatches.ApplyStickOneShot(__instance);

            // Register this stick's mesh colliders for the
            // ContactModifyEvent pipeline — that's the channel
            // StickOnPuckInverseMass actually flows through.  No-op if the
            // wielder is on Vanilla (the event handler will skip pairs
            // where ResolveForClient returns null), but registering anyway
            // means a mid-session preset change applies without needing a
            // stick respawn.
            try { StickPuckContactModifier.RegisterStickColliders(__instance); }
            catch (Exception ex) { Debug.LogWarning("[OWP] RegisterStickColliders failed: " + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(Stick), nameof(Stick.OnNetworkDespawn))]
    internal static class Stick_OnNetworkDespawn_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(Stick __instance)
        {
            if (!NetworkRoles.IsServer) return;
            try { StickPuckContactModifier.UnregisterStickColliders(__instance); }
            catch { }
        }
    }

    /// <summary>
    /// Register every puck's two colliders (StickCollider + IceCollider) for
    /// the ContactModifyEvent pipeline.  Mirrors the reference mod's
    /// PuckPatch — even pucks owned by Vanilla-preset players need this in
    /// case they collide with a Ponce/PHL/Custom player's stick.
    /// </summary>
    [HarmonyPatch(typeof(Puck), "OnNetworkPostSpawn")]
    internal static class Puck_OnNetworkPostSpawn_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Puck __instance)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null) return;
            try { StickPuckContactModifier.RegisterPuckColliders(__instance); }
            catch (Exception ex) { Debug.LogWarning("[OWP] RegisterPuckColliders failed: " + ex.Message); }
        }
    }

    [HarmonyPatch(typeof(Puck), nameof(Puck.OnNetworkDespawn))]
    internal static class Puck_OnNetworkDespawn_Patch
    {
        [HarmonyPrefix]
        public static void Prefix(Puck __instance)
        {
            if (!NetworkRoles.IsServer) return;
            try { StickPuckContactModifier.UnregisterPuckColliders(__instance); }
            catch { }
            // Defense in depth: drop the puck-mass/drag/maxSpeed/tensor
            // snapshot here too.  PerPlayerConfigManager.OnPlayerBodyDespawned
            // already prunes it for our owned pucks, but vanilla pucks (e.g.
            // ones the WarmupPuckSuppressor sweep missed) never go through
            // that path — they'd leave dead InstanceID entries behind.
            if (__instance != null)
            {
                try { PlayerConfigPatches.DropPuckSnapshot(__instance.GetEntityId()); }
                catch { }
            }
        }
    }

    [HarmonyPatch(typeof(StickPositioner), "FixedUpdate")]
    internal static class StickPositioner_FixedUpdate_Patch
    {
        // Per-instance running average for the stick-speed-decay smoothing.
        // Mirrors the FloatComponent the reference attaches in Awake — we
        // store it externally so we don't have to add components per-frame.
        private static readonly Dictionary<EntityId, float> _runningAvg = new Dictionary<EntityId, float>();

        // Snapshot of prefab outputMin / outputMax / softCollisionForce.
        // Restored on Vanilla switch so the player's stick stops feeling
        // overdriven the moment they revert.
        private struct Originals { public float OutputMin, OutputMax, SoftCollisionForce; }
        private static readonly Dictionary<EntityId, Originals> _originals = new Dictionary<EntityId, Originals>();

        private static FieldInfo _fOutputMin, _fOutputMax, _fSoftCollision;
        private static void EnsureFields()
        {
            if (_fOutputMin != null) return;
            var t = typeof(StickPositioner);
            _fOutputMin     = AccessTools.Field(t, "outputMin");
            _fOutputMax     = AccessTools.Field(t, "outputMax");
            _fSoftCollision = AccessTools.Field(t, "softCollisionForce");
        }

        internal static void RestoreInstance(StickPositioner sp)
        {
            if (sp == null) return;
            if (!_originals.TryGetValue(sp.GetEntityId(), out var orig)) return;
            EnsureFields();
            _fOutputMin?.SetValue(sp, orig.OutputMin);
            _fOutputMax?.SetValue(sp, orig.OutputMax);
            _fSoftCollision?.SetValue(sp, orig.SoftCollisionForce);
        }

        internal static void DropSnapshot(EntityId instanceId)
        {
            _originals.Remove(instanceId);
            _runningAvg.Remove(instanceId);
        }

        [HarmonyPostfix]
        public static void Postfix(StickPositioner __instance,
            ref float ___outputMin, ref float ___outputMax,
            ref float ___softCollisionForce)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null || __instance.Player == null) return;
            // Goalie gating is centralized in PresetForStickPositioner.
            EntityId key = __instance.GetEntityId();
            var cfg = PlayerConfigPatches.PresetForStickPositioner(__instance);

            if (cfg == null)
            {
                if (_originals.TryGetValue(key, out var orig))
                {
                    ___outputMin          = orig.OutputMin;
                    ___outputMax          = orig.OutputMax;
                    ___softCollisionForce = orig.SoftCollisionForce;
                    // Reset the running-avg smoothing so we don't carry
                    // Ponce-era decay state into the next non-Vanilla
                    // switch.  Cheap; just clears the entry.
                    _runningAvg.Remove(key);
                }
                return;
            }

            if (!_originals.ContainsKey(key))
            {
                _originals[key] = new Originals
                {
                    OutputMin          = ___outputMin,
                    OutputMax          = ___outputMax,
                    SoftCollisionForce = ___softCollisionForce,
                };
            }

            ___softCollisionForce = cfg.SoftCollisionForce;

            // AlterStickPositionerOutput=false means "leave outputMin/Max
            // alone for this preset".  But if the player previously had a
            // preset with Alter=true (Ponce → Custom-without-Alter), the
            // snapshot exists and the live values are still at whatever
            // the speed-decay branch last wrote.  Restore from snapshot
            // here so the values revert cleanly instead of getting stuck.
            if (!cfg.AlterStickPositionerOutput)
            {
                if (_originals.TryGetValue(key, out var origAlt))
                {
                    ___outputMin = origAlt.OutputMin;
                    ___outputMax = origAlt.OutputMax;
                }
                _runningAvg.Remove(key);
                return;
            }

            // Goalies use a different cap (GoaliePositionerOutputMax).
            // Reference impl: `__instance.Player.Role.Value == Goalie ?
            // GoaliePositionerOutputMax : StickPositionerOutputMax`.
            float defaultValue = PlayerConfigPatches.IsGoalieStickPositioner(__instance)
                ? cfg.GoaliePositionerOutputMax
                : cfg.StickPositionerOutputMax;
            if (!cfg.EnableStickSpeedDecay)
            {
                ___outputMin = -defaultValue;
                ___outputMax = defaultValue;
                return;
            }

            // Speed-decay branch.  Smooths the (stick-tip - body) velocity
            // over StickSpeedDecaySpan ticks; when it exceeds DecayLimit
            // we pull outputMax down by DecayRate per (avg - limit) unit.
            float avg;
            _runningAvg.TryGetValue(key, out avg);

            PlayerBody playerBody = __instance.PlayerBody;
            if (__instance.Stick != null && __instance.Stick.Rigidbody != null
                && playerBody != null && playerBody.Rigidbody != null)
            {
                Vector3 tipVel = __instance.Stick.Rigidbody.GetPointVelocity(__instance.Stick.BladeHandlePosition);
                Vector3 bodyVel = playerBody.Rigidbody.linearVelocity;
                float sample = (tipVel - bodyVel).magnitude;
                avg += (sample - avg) / Mathf.Max(1, cfg.StickSpeedDecaySpan);
            }
            _runningAvg[key] = avg;

            if (avg > cfg.StickSpeedDecayLimit && ___outputMax > cfg.StickSpeedDecayMin)
            {
                ___outputMin += cfg.StickSpeedDecayRate * (avg - cfg.StickSpeedDecayLimit);
                ___outputMax = -___outputMin;
            }
            else if (___outputMax < defaultValue)
            {
                ___outputMin = Mathf.Min(___outputMin - 20f, defaultValue);
                ___outputMax = -___outputMin;
            }
        }
    }

    // ── Puck fields ──────────────────────────────────────────────────────
    //
    // Replaces Tweaks.PuckPatch + HeightDragTweak (in-scope subset).  Puck
    // visual scale is already wired via PerPlayerConfigManager's broadcast —
    // here we set the gameplay fields on the puck the owner uses.  Pucks not
    // owned by any tracked player (e.g. vanilla face-off pucks the
    // WarmupPuckSuppressor missed) get no override.

    // NOTE: no Puck.OnNetworkPostSpawn patch HERE for the per-player
    // physics fields (mass / maxSpeed / stickTensor).  That hook fires
    // INSIDE PuckManager.Server_SpawnPuck, before PerPlayerConfigManager
    // has had a chance to register the puck in its _pucks dict — so the
    // patch could never resolve the owner.  Instead, PerPlayerConfigManager.
    // EnsurePuckFor calls ApplyPuckOneShot directly after the spawn call
    // returns (and again from SetPreset on mid-session changes).
    //
    // There IS a separate Puck.OnNetworkPostSpawn patch further down
    // (Puck_OnNetworkPostSpawn_Patch) — that one only flags the puck's
    // colliders for ContactModifyEvent participation, which doesn't
    // require knowing the owner.

    [HarmonyPatch(typeof(Puck), "FixedUpdate")]
    internal static class Puck_FixedUpdate_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(Puck __instance)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null || __instance.Rigidbody == null) return;
            var cfg = PlayerConfigPatches.PresetForPuck(__instance);
            if (cfg == null) return;

            // Speed-dependent drag: when the puck's speed deviates from
            // PuckNominalSpeed, scale drag cubically.  Mirrors the reference
            // HeightDragTweak's first branch (we deliberately skip the
            // height-dependent branch — PuckHeightDependentDrag/Limit/Factor
            // are out of scope).
            if (!cfg.PuckDragSpeedDependence) return;
            float delta = __instance.Rigidbody.linearVelocity.magnitude - cfg.PuckNominalSpeed;
            float newDrag = cfg.PuckDrag * (1f + cfg.PuckDragFactor * delta * delta * delta);
            __instance.Rigidbody.linearDamping = Mathf.Max(cfg.PuckDrag, newDrag);
        }
    }

    // ── PlayerBody one-shot fields (groin layer mask) ────────────────────
    //
    // Calls ApplyBodyOneShot at spawn so the body picks up the player's
    // current preset.  SetPreset re-calls the same helper for mid-session
    // changes — switching to Vanilla mid-session restores the original
    // groin exclude-mask, so the puck stops passing through.

    [HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
    internal static class PlayerBody_OnNetworkPostSpawn_Patch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBody __instance)
        {
            if (!NetworkRoles.IsServer) return;
            if (__instance == null) return;
            PlayerConfigPatches.ApplyBodyOneShot(__instance);
        }
    }
}
