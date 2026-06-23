using System;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// FastBufferWriter / FastBufferReader codec for <see cref="PresetValues"/>.
    /// Used by <c>OWPMOD/CustomConfig</c> to ship the full user-tunable
    /// bundle over a single CMM message.  Wire layout is positional — every
    /// field written in the order declared below, no schema header.  Order
    /// changes are wire-breaking; if a field is added or removed, bump the
    /// version byte at the front and gate the decode on it.
    ///
    /// Bools are written as a packed bitfield at the END (after all floats /
    /// ints) so the float section is naturally aligned and decoding errors
    /// surface on the small bitfield rather than mid-payload.
    /// </summary>
    internal static class PresetValuesSerializer
    {
        // Wire-format version.  Bump when the field order / set changes;
        // decoder uses this to reject mismatched payloads cleanly instead
        // of garbling the floats.
        //
        // v2: added the Goalie* movement fields + GoaliePositionerOutputMax at
        //     the end of the float section (before the bool flags).
        // v3 (this version): added PuckScaleX / PuckScaleY / PuckScaleZ right
        //     after PuckScale (per-axis puck scale).
        private const byte WireVersion = 3;

        public static void Write(FastBufferWriter w, PresetValues v)
        {
            if (v == null) throw new ArgumentNullException(nameof(v));
            w.WriteValueSafe(WireVersion);

            // ── Movement floats ─────────────────────────────────────
            w.WriteValueSafe(v.TurnAccelerationBase);
            w.WriteValueSafe(v.TurnBrakeAccelerationBase);
            w.WriteValueSafe(v.TurnMaxSpeedBase);
            w.WriteValueSafe(v.TurnAccelerationScaling);
            w.WriteValueSafe(v.TurnBrakeAccelerationScaling);
            w.WriteValueSafe(v.TurnMaxSpeedScaling);
            w.WriteValueSafe(v.TurnDrag);
            w.WriteValueSafe(v.ForwardsAccelerationBase);
            w.WriteValueSafe(v.ForwardsSprintAccelerationBase);
            w.WriteValueSafe(v.ForwardsAccelerationMin);
            w.WriteValueSafe(v.ForwardsSprintAccelerationMin);
            w.WriteValueSafe(v.ForwardsAccelerationScaling);
            w.WriteValueSafe(v.ForwardsSprintAccelerationScaling);
            w.WriteValueSafe(v.BackwardsAccelerationBase);
            w.WriteValueSafe(v.BackwardsSprintAccelerationBase);
            w.WriteValueSafe(v.BackwardsAccelerationMin);
            w.WriteValueSafe(v.BackwardsSprintAccelerationMin);
            w.WriteValueSafe(v.BackwardsAccelerationScaling);
            w.WriteValueSafe(v.BackwardsSprintAccelerationScaling);
            w.WriteValueSafe(v.MaxForwardsSpeed);
            w.WriteValueSafe(v.MaxForwardsSprintSpeed);
            w.WriteValueSafe(v.MaxBackwardsSpeed);
            w.WriteValueSafe(v.MaxBackwardsSprintSpeed);
            w.WriteValueSafe(v.AngularForceMultiplier);
            w.WriteValueSafe(v.SlideTurnMultiplier);
            w.WriteValueSafe(v.StopDrag);
            w.WriteValueSafe(v.SlideDrag);
            w.WriteValueSafe(v.BalanceRecoveryTime);
            w.WriteValueSafe(v.PostSlideTurnTime);
            w.WriteValueSafe(v.PostSlideTurnMax);
            w.WriteValueSafe(v.PostSlideTurnAcceleration);
            w.WriteValueSafe(v.PostSlideBrakeAcceleration);

            // ── Stamina floats ──────────────────────────────────────
            w.WriteValueSafe(v.StaminaRegenerationRate);
            w.WriteValueSafe(v.SprintStaminaDrainRate);
            w.WriteValueSafe(v.SprintStaminaDrainRateOffset);
            w.WriteValueSafe(v.JumpStaminaDrain);

            // ── Stick floats / int ──────────────────────────────────
            w.WriteValueSafe(v.StickMass);
            w.WriteValueSafe(v.StickOnPuckInverseMass);
            w.WriteValueSafe(v.ShaftHandleProportionalGain);
            w.WriteValueSafe(v.StickPositionerOutputMax);
            w.WriteValueSafe(v.StickSpeedDecaySpan);
            w.WriteValueSafe(v.StickSpeedDecayLimit);
            w.WriteValueSafe(v.StickSpeedDecayRate);
            w.WriteValueSafe(v.StickSpeedDecayMin);
            w.WriteValueSafe(v.SoftCollisionForce);
            w.WriteValueSafe(v.BladeTargetFocusPointOffsetY);

            // ── Puck floats ─────────────────────────────────────────
            w.WriteValueSafe(v.PuckMaxSpeed);
            w.WriteValueSafe(v.PuckScale);
            w.WriteValueSafe(v.PuckScaleX);
            w.WriteValueSafe(v.PuckScaleY);
            w.WriteValueSafe(v.PuckScaleZ);
            w.WriteValueSafe(v.PuckDrag);
            w.WriteValueSafe(v.PuckMass);
            w.WriteValueSafe(v.PuckStickTensorX);
            w.WriteValueSafe(v.PuckStickTensorY);
            w.WriteValueSafe(v.PuckStickTensorZ);
            w.WriteValueSafe(v.PuckNominalSpeed);
            w.WriteValueSafe(v.PuckDragFactor);

            // ── Goalie movement (v2+) ───────────────────────────────
            w.WriteValueSafe(v.GoalieMaxForwardsSpeed);
            w.WriteValueSafe(v.GoalieMaxForwardsSprintSpeed);
            w.WriteValueSafe(v.GoalieMaxBackwardsSpeed);
            w.WriteValueSafe(v.GoalieMaxBackwardsSprintSpeed);
            w.WriteValueSafe(v.GoalieTurnMaxSpeed);
            w.WriteValueSafe(v.GoalieTurnAcceleration);
            w.WriteValueSafe(v.GoalieTurnBrakeAcceleration);
            w.WriteValueSafe(v.GoalieTurnDrag);
            w.WriteValueSafe(v.GoaliePositionerOutputMax);

            // ── Bools packed at end ─────────────────────────────────
            byte flags = 0;
            if (v.DisableStickCollision)      flags |= 1 << 0;
            if (v.DisableShaftCollision)      flags |= 1 << 1;
            if (v.EnableMidStickCollider)     flags |= 1 << 2;
            if (v.AlterStickPositionerOutput) flags |= 1 << 3;
            if (v.EnableStickSpeedDecay)      flags |= 1 << 4;
            if (v.PuckDragSpeedDependence)    flags |= 1 << 5;
            if (v.EnablePuckThroughGroin)     flags |= 1 << 6;
            w.WriteValueSafe(flags);
        }

        public static PresetValues Read(FastBufferReader r)
        {
            r.ReadValueSafe(out byte version);
            if (version != WireVersion)
            {
                Debug.LogWarning("[OWP] PresetValuesSerializer: wire version "
                                 + version + " != expected " + WireVersion + " — payload rejected.");
                return null;
            }

            var v = new PresetValues();

            r.ReadValueSafe(out v.TurnAccelerationBase);
            r.ReadValueSafe(out v.TurnBrakeAccelerationBase);
            r.ReadValueSafe(out v.TurnMaxSpeedBase);
            r.ReadValueSafe(out v.TurnAccelerationScaling);
            r.ReadValueSafe(out v.TurnBrakeAccelerationScaling);
            r.ReadValueSafe(out v.TurnMaxSpeedScaling);
            r.ReadValueSafe(out v.TurnDrag);
            r.ReadValueSafe(out v.ForwardsAccelerationBase);
            r.ReadValueSafe(out v.ForwardsSprintAccelerationBase);
            r.ReadValueSafe(out v.ForwardsAccelerationMin);
            r.ReadValueSafe(out v.ForwardsSprintAccelerationMin);
            r.ReadValueSafe(out v.ForwardsAccelerationScaling);
            r.ReadValueSafe(out v.ForwardsSprintAccelerationScaling);
            r.ReadValueSafe(out v.BackwardsAccelerationBase);
            r.ReadValueSafe(out v.BackwardsSprintAccelerationBase);
            r.ReadValueSafe(out v.BackwardsAccelerationMin);
            r.ReadValueSafe(out v.BackwardsSprintAccelerationMin);
            r.ReadValueSafe(out v.BackwardsAccelerationScaling);
            r.ReadValueSafe(out v.BackwardsSprintAccelerationScaling);
            r.ReadValueSafe(out v.MaxForwardsSpeed);
            r.ReadValueSafe(out v.MaxForwardsSprintSpeed);
            r.ReadValueSafe(out v.MaxBackwardsSpeed);
            r.ReadValueSafe(out v.MaxBackwardsSprintSpeed);
            r.ReadValueSafe(out v.AngularForceMultiplier);
            r.ReadValueSafe(out v.SlideTurnMultiplier);
            r.ReadValueSafe(out v.StopDrag);
            r.ReadValueSafe(out v.SlideDrag);
            r.ReadValueSafe(out v.BalanceRecoveryTime);
            r.ReadValueSafe(out v.PostSlideTurnTime);
            r.ReadValueSafe(out v.PostSlideTurnMax);
            r.ReadValueSafe(out v.PostSlideTurnAcceleration);
            r.ReadValueSafe(out v.PostSlideBrakeAcceleration);

            r.ReadValueSafe(out v.StaminaRegenerationRate);
            r.ReadValueSafe(out v.SprintStaminaDrainRate);
            r.ReadValueSafe(out v.SprintStaminaDrainRateOffset);
            r.ReadValueSafe(out v.JumpStaminaDrain);

            r.ReadValueSafe(out v.StickMass);
            r.ReadValueSafe(out v.StickOnPuckInverseMass);
            r.ReadValueSafe(out v.ShaftHandleProportionalGain);
            r.ReadValueSafe(out v.StickPositionerOutputMax);
            r.ReadValueSafe(out v.StickSpeedDecaySpan);
            r.ReadValueSafe(out v.StickSpeedDecayLimit);
            r.ReadValueSafe(out v.StickSpeedDecayRate);
            r.ReadValueSafe(out v.StickSpeedDecayMin);
            r.ReadValueSafe(out v.SoftCollisionForce);
            r.ReadValueSafe(out v.BladeTargetFocusPointOffsetY);

            r.ReadValueSafe(out v.PuckMaxSpeed);
            r.ReadValueSafe(out v.PuckScale);
            r.ReadValueSafe(out v.PuckScaleX);
            r.ReadValueSafe(out v.PuckScaleY);
            r.ReadValueSafe(out v.PuckScaleZ);
            r.ReadValueSafe(out v.PuckDrag);
            r.ReadValueSafe(out v.PuckMass);
            r.ReadValueSafe(out v.PuckStickTensorX);
            r.ReadValueSafe(out v.PuckStickTensorY);
            r.ReadValueSafe(out v.PuckStickTensorZ);
            r.ReadValueSafe(out v.PuckNominalSpeed);
            r.ReadValueSafe(out v.PuckDragFactor);

            r.ReadValueSafe(out v.GoalieMaxForwardsSpeed);
            r.ReadValueSafe(out v.GoalieMaxForwardsSprintSpeed);
            r.ReadValueSafe(out v.GoalieMaxBackwardsSpeed);
            r.ReadValueSafe(out v.GoalieMaxBackwardsSprintSpeed);
            r.ReadValueSafe(out v.GoalieTurnMaxSpeed);
            r.ReadValueSafe(out v.GoalieTurnAcceleration);
            r.ReadValueSafe(out v.GoalieTurnBrakeAcceleration);
            r.ReadValueSafe(out v.GoalieTurnDrag);
            r.ReadValueSafe(out v.GoaliePositionerOutputMax);

            r.ReadValueSafe(out byte flags);
            v.DisableStickCollision      = (flags & (1 << 0)) != 0;
            v.DisableShaftCollision      = (flags & (1 << 1)) != 0;
            v.EnableMidStickCollider     = (flags & (1 << 2)) != 0;
            v.AlterStickPositionerOutput = (flags & (1 << 3)) != 0;
            v.EnableStickSpeedDecay      = (flags & (1 << 4)) != 0;
            v.PuckDragSpeedDependence    = (flags & (1 << 5)) != 0;
            v.EnablePuckThroughGroin     = (flags & (1 << 6)) != 0;

            return v;
        }

        /// <summary>
        /// Server-side: clamp every numeric field to the same range the F1
        /// UI enforces, replace NaN / Infinity with safe defaults, and
        /// ensure no mass / scale field is zero (which would break physics
        /// math).  Trust boundary — a malicious client could craft a
        /// payload with NaN puck mass or 1e30 max speed; this hardens the
        /// receiver path against that.  Bounds mirror the UI definitions
        /// in OWPUI.cs (_customFields array).
        /// </summary>
        public static void Sanitize(PresetValues v)
        {
            if (v == null) return;

            // Movement
            v.TurnAccelerationBase              = Clamp(v.TurnAccelerationBase,              0f, 10f);
            v.TurnBrakeAccelerationBase         = Clamp(v.TurnBrakeAccelerationBase,         0f, 20f);
            v.TurnMaxSpeedBase                  = Clamp(v.TurnMaxSpeedBase,                  0f,  5f);
            v.TurnAccelerationScaling           = Clamp(v.TurnAccelerationScaling,           0f,  2f);
            v.TurnBrakeAccelerationScaling      = Clamp(v.TurnBrakeAccelerationScaling,      0f,  2f);
            v.TurnMaxSpeedScaling               = Clamp(v.TurnMaxSpeedScaling,               0f,  1f);
            v.TurnDrag                          = Clamp(v.TurnDrag,                          0f, 10f);
            v.ForwardsAccelerationBase          = Clamp(v.ForwardsAccelerationBase,          0f, 15f);
            v.ForwardsSprintAccelerationBase    = Clamp(v.ForwardsSprintAccelerationBase,    0f, 15f);
            v.ForwardsAccelerationMin           = Clamp(v.ForwardsAccelerationMin,           0f, 10f);
            v.ForwardsSprintAccelerationMin     = Clamp(v.ForwardsSprintAccelerationMin,     0f, 10f);
            v.ForwardsAccelerationScaling       = Clamp(v.ForwardsAccelerationScaling,       0f,  5f);
            v.ForwardsSprintAccelerationScaling = Clamp(v.ForwardsSprintAccelerationScaling, 0f,  5f);
            v.BackwardsAccelerationBase         = Clamp(v.BackwardsAccelerationBase,         0f, 15f);
            v.BackwardsSprintAccelerationBase   = Clamp(v.BackwardsSprintAccelerationBase,   0f, 15f);
            v.BackwardsAccelerationMin          = Clamp(v.BackwardsAccelerationMin,          0f, 10f);
            v.BackwardsSprintAccelerationMin    = Clamp(v.BackwardsSprintAccelerationMin,    0f, 10f);
            v.BackwardsAccelerationScaling      = Clamp(v.BackwardsAccelerationScaling,      0f,  5f);
            v.BackwardsSprintAccelerationScaling= Clamp(v.BackwardsSprintAccelerationScaling,0f,  5f);
            v.MaxForwardsSpeed                  = Clamp(v.MaxForwardsSpeed,                  0f, 15f);
            v.MaxForwardsSprintSpeed            = Clamp(v.MaxForwardsSprintSpeed,            0f, 15f);
            v.MaxBackwardsSpeed                 = Clamp(v.MaxBackwardsSpeed,                 0f, 15f);
            v.MaxBackwardsSprintSpeed           = Clamp(v.MaxBackwardsSprintSpeed,           0f, 15f);
            v.AngularForceMultiplier            = Clamp(v.AngularForceMultiplier,            0f, 15f);
            v.SlideTurnMultiplier               = Clamp(v.SlideTurnMultiplier,               0f,  5f);
            v.StopDrag                          = Clamp(v.StopDrag,                          0f, 10f);
            v.SlideDrag                         = Clamp(v.SlideDrag,                         0f,  2f);
            v.BalanceRecoveryTime               = Clamp(v.BalanceRecoveryTime,               0f, 10f);
            v.PostSlideTurnTime                 = Clamp(v.PostSlideTurnTime,                 0f,  2f);
            v.PostSlideTurnMax                  = Clamp(v.PostSlideTurnMax,                  0f,  5f);
            v.PostSlideTurnAcceleration         = Clamp(v.PostSlideTurnAcceleration,         0f, 10f);
            v.PostSlideBrakeAcceleration        = Clamp(v.PostSlideBrakeAcceleration,        0f, 20f);

            // Stamina
            v.StaminaRegenerationRate           = Clamp(v.StaminaRegenerationRate,           0f, 30f);
            v.SprintStaminaDrainRate            = Clamp(v.SprintStaminaDrainRate,            0f,  5f);
            v.SprintStaminaDrainRateOffset      = Clamp(v.SprintStaminaDrainRateOffset,      0f,  2f);
            v.JumpStaminaDrain                  = Clamp(v.JumpStaminaDrain,                  0f,  1f);

            // Stick — masses can't be zero (Rigidbody.mass = 0 throws).
            v.StickMass                         = ClampNonZero(v.StickMass,                  0.01f, 5f);
            v.StickOnPuckInverseMass            = Clamp(v.StickOnPuckInverseMass,            0f,  2f);
            v.ShaftHandleProportionalGain       = Clamp(v.ShaftHandleProportionalGain,       0f, 2000f);
            v.StickPositionerOutputMax          = Clamp(v.StickPositionerOutputMax,          0f, 3000f);
            v.StickSpeedDecaySpan               = (int)Clamp(v.StickSpeedDecaySpan,          1f,  200f);
            v.StickSpeedDecayLimit              = Clamp(v.StickSpeedDecayLimit,              0f, 50f);
            v.StickSpeedDecayRate               = Clamp(v.StickSpeedDecayRate,               0f, 20f);
            v.StickSpeedDecayMin                = Clamp(v.StickSpeedDecayMin,                0f, 1000f);
            v.SoftCollisionForce                = Clamp(v.SoftCollisionForce,                0f, 50f);
            v.BladeTargetFocusPointOffsetY      = Clamp(v.BladeTargetFocusPointOffsetY,     -1f,  1f);

            // Puck — mass / scale can't be zero (zero scale = invisible
            // and breaks collisions; zero mass = NaN physics).
            v.PuckMaxSpeed                      = Clamp(v.PuckMaxSpeed,                      0f, 100f);
            v.PuckScale                         = ClampNonZero(v.PuckScale,                  0.5f, 1.5f);
            // Per-axis scale: 0 means "un-set" (ComposePuckScale treats it as
            // 1), so keep 0 as-is; only clamp genuinely-set values to a sane
            // range and scrub NaN/Inf.
            v.PuckScaleX                        = SanitizeAxis(v.PuckScaleX);
            v.PuckScaleY                        = SanitizeAxis(v.PuckScaleY);
            v.PuckScaleZ                        = SanitizeAxis(v.PuckScaleZ);
            v.PuckDrag                          = Clamp(v.PuckDrag,                          0f,  2f);
            v.PuckMass                          = ClampNonZero(v.PuckMass,                   0.01f, 3f);
            v.PuckStickTensorX                  = Clamp(v.PuckStickTensorX,                  0f, 0.05f);
            v.PuckStickTensorY                  = Clamp(v.PuckStickTensorY,                  0f, 0.05f);
            v.PuckStickTensorZ                  = Clamp(v.PuckStickTensorZ,                  0f, 0.05f);
            v.PuckNominalSpeed                  = Clamp(v.PuckNominalSpeed,                  0f, 50f);
            v.PuckDragFactor                    = Clamp(v.PuckDragFactor,                    0f, 0.01f);

            // Goalie movement
            v.GoalieMaxForwardsSpeed            = Clamp(v.GoalieMaxForwardsSpeed,            0f, 15f);
            v.GoalieMaxForwardsSprintSpeed      = Clamp(v.GoalieMaxForwardsSprintSpeed,      0f, 15f);
            v.GoalieMaxBackwardsSpeed           = Clamp(v.GoalieMaxBackwardsSpeed,           0f, 15f);
            v.GoalieMaxBackwardsSprintSpeed     = Clamp(v.GoalieMaxBackwardsSprintSpeed,     0f, 15f);
            v.GoalieTurnMaxSpeed                = Clamp(v.GoalieTurnMaxSpeed,                0f,  5f);
            v.GoalieTurnAcceleration            = Clamp(v.GoalieTurnAcceleration,            0f, 10f);
            v.GoalieTurnBrakeAcceleration       = Clamp(v.GoalieTurnBrakeAcceleration,       0f, 20f);
            v.GoalieTurnDrag                    = Clamp(v.GoalieTurnDrag,                    0f, 10f);
            v.GoaliePositionerOutputMax         = Clamp(v.GoaliePositionerOutputMax,         0f, 3000f);
        }

        private static float Clamp(float v, float min, float max)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return min;
            return v < min ? min : (v > max ? max : v);
        }

        // Used for mass / scale fields where 0 would crash physics.
        private static float ClampNonZero(float v, float min, float max)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f) return min;
            return v < min ? min : (v > max ? max : v);
        }

        // Per-axis puck scale: 0 (or NaN/Inf) stays "un-set" as 0 so the
        // composer applies 1×; any real value is clamped to a sane range.
        private static float SanitizeAxis(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f) return 0f;
            return v < 0.5f ? 0.5f : (v > 1.5f ? 1.5f : v);
        }
    }
}
