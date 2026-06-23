using System;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Per-player physics preset.  Replaces the old per-player puck-size
    /// preference with a full bundle of skater / stick / puck overrides.
    /// Wire format: serialized as a single byte (see CMM ConfigPreset).
    /// </summary>
    public enum ConfigPreset : byte
    {
        Vanilla = 0,
        Ponce   = 1, // Ponce / PHL competitive feel — pulled from CompetitiveAdjustments CompTweaks section.
        PHL     = 2, // PHL competitive feel — pulled from CompetitivePuckTweaks (flat schema).
        Custom  = 3, // User-defined: values stored per-client in OWPKeybindConfig.CustomValues
                     // and pushed to the server via the OWPMOD/CustomConfig CMM message.
    }

    /// <summary>
    /// Bundle of skater / stick / puck values applied to a single player's
    /// avatar when their selected preset is non-Vanilla.  Vanilla short-circuits
    /// in the Harmony patches and leaves all base-game fields untouched, so a
    /// player on Vanilla preset is indistinguishable from a player with the
    /// mod uninstalled (other than the puck-spawn binds).
    ///
    /// Values for Vanilla/Ponce/PHL are baked at compile time from the two
    /// JSON configs the user authored — see ConfigPresets.Ponce / .PHL below
    /// for the exact source per field.  The JSONs live at:
    ///   C:\Users\Amiki\Downloads\CompetitiveAdjustments.json (CompTweaks section)
    ///   C:\Users\Amiki\Downloads\CompetitivePuckTweaks.json   (flat)
    ///
    /// For ConfigPreset.Custom, values are user-authored: persisted to disk
    /// inside OWPKeybindConfig and pushed to the server via the
    /// OWPMOD/CustomConfig CMM message.  Marked [Serializable] so JsonUtility
    /// can persist it as a nested object in the keybind config.
    /// </summary>
    [Serializable]
    public sealed class PresetValues
    {
        // Sentinel for OWPKeybindManager.GetOrCreateCustomValues — distinguishes
        // a freshly-seeded bundle from a JsonUtility default round-trip (where
        // a null CustomValues serialises to {all-zero-fields} and reads back
        // non-null but garbage).  Set to true by ConfigPresets.Clone and the
        // seed path; never written to the wire (PresetValuesSerializer is
        // positional and intentionally skips this field).
        public bool Initialized;

        // ── Skater body movement ──────────────────────────────────────
        public float TurnAccelerationBase;
        public float TurnBrakeAccelerationBase;
        public float TurnMaxSpeedBase;
        public float TurnAccelerationScaling;
        public float TurnBrakeAccelerationScaling;
        public float TurnMaxSpeedScaling;
        public float TurnDrag;

        public float ForwardsAccelerationBase;
        public float ForwardsSprintAccelerationBase;
        public float ForwardsAccelerationMin;
        public float ForwardsSprintAccelerationMin;
        public float ForwardsAccelerationScaling;
        public float ForwardsSprintAccelerationScaling;

        public float BackwardsAccelerationBase;
        public float BackwardsSprintAccelerationBase;
        public float BackwardsAccelerationMin;
        public float BackwardsSprintAccelerationMin;
        public float BackwardsAccelerationScaling;
        public float BackwardsSprintAccelerationScaling;

        public float MaxForwardsSpeed;
        public float MaxForwardsSprintSpeed;
        public float MaxBackwardsSpeed;
        public float MaxBackwardsSprintSpeed;

        public float AngularForceMultiplier;
        public float SlideTurnMultiplier;
        public float StopDrag;
        public float SlideDrag;
        public float BalanceRecoveryTime;

        public float PostSlideTurnTime;
        public float PostSlideTurnMax;
        public float PostSlideTurnAcceleration;
        public float PostSlideBrakeAcceleration;

        // ── Skater stamina ────────────────────────────────────────────
        public float StaminaRegenerationRate;
        public float SprintStaminaDrainRate;
        public float SprintStaminaDrainRateOffset;
        public float JumpStaminaDrain;

        // ── Stick ─────────────────────────────────────────────────────
        public bool  DisableStickCollision;
        public bool  DisableShaftCollision;
        public bool  EnableMidStickCollider;
        public float StickMass;
        public float StickOnPuckInverseMass;
        public bool  AlterStickPositionerOutput;
        public float ShaftHandleProportionalGain;
        public float StickPositionerOutputMax;
        public bool  EnableStickSpeedDecay;
        public int   StickSpeedDecaySpan;
        public float StickSpeedDecayLimit;
        public float StickSpeedDecayRate;
        public float StickSpeedDecayMin;
        public float SoftCollisionForce;
        public float BladeTargetFocusPointOffsetY;

        // ── Puck ──────────────────────────────────────────────────────
        public float PuckMaxSpeed;
        // Uniform master puck scale (1.0 = unchanged).  Composed with the
        // per-axis fields below: final localScale = PuckScale × (X, Y, Z).
        // The per-axis values default to 0 from a JsonUtility round-trip /
        // un-set preset; ComposePuckScale treats ≤0 as 1 so a config that only
        // sets the uniform PuckScale still scales uniformly.
        public float PuckScale;
        // Default 1.0 (not the C# 0) so an un-set per-axis field means "uniform"
        // — presets that only set PuckScale (Ponce S1 / PHL) and old saved
        // configs that predate these fields then compose to a uniform scale.
        public float PuckScaleX = 1f;
        public float PuckScaleY = 1f;
        public float PuckScaleZ = 1f;
        public float PuckDrag;
        public float PuckMass;
        public float PuckStickTensorX;
        public float PuckStickTensorY;
        public float PuckStickTensorZ;
        public bool  PuckDragSpeedDependence;
        public float PuckNominalSpeed;
        public float PuckDragFactor;
        public bool  EnablePuckThroughGroin;

        // ── Goalie movement (separate from skater values) ─────────────
        // Goalies don't share the skater movement fields — the reference
        // CompetitivePuckTweaks mod branches on PlayerRole.Goalie and
        // writes a different set of caps + turn parameters.  These fields
        // mirror the JSON's Goalie* counterparts.  The skater body and
        // stick fields above DO apply to goalies (slideTurn / stopDrag /
        // stamina / stick mass / etc.) — only movement caps + the stick
        // positioner output max are role-specific.
        public float GoalieMaxForwardsSpeed;
        public float GoalieMaxForwardsSprintSpeed;
        public float GoalieMaxBackwardsSpeed;
        public float GoalieMaxBackwardsSprintSpeed;
        public float GoalieTurnMaxSpeed;
        public float GoalieTurnAcceleration;
        public float GoalieTurnBrakeAcceleration;
        public float GoalieTurnDrag;
        public float GoaliePositionerOutputMax;
    }

    /// <summary>
    /// Bakery of the three shipped presets.  Look up the values for a given
    /// <see cref="ConfigPreset"/> via <see cref="Get"/>; <c>null</c> is
    /// returned for <see cref="ConfigPreset.Vanilla"/> since Vanilla must be
    /// a true no-op (Harmony patches early-return on null).
    /// </summary>
    public static class ConfigPresets
    {
        /// <summary>
        /// Returns the baked PresetValues for Ponce / PHL.  Returns null
        /// for Vanilla (patches short-circuit) AND for Custom (the values
        /// are per-client, not baked — callers must consult
        /// <see cref="PerPlayerConfigManager.GetCustomValuesFor"/> instead).
        /// </summary>
        public static PresetValues Get(ConfigPreset preset)
        {
            switch (preset)
            {
                case ConfigPreset.Ponce: return Ponce;
                case ConfigPreset.PHL:   return PHL;
                default:                 return null;
            }
        }

        /// <summary>
        /// Final per-axis puck localScale for a bundle: the uniform
        /// <see cref="PresetValues.PuckScale"/> master times the per-axis
        /// <c>PuckScaleX/Y/Z</c>.  Any component ≤0 (un-set preset field or a
        /// JsonUtility default) is treated as 1, so a config that only sets the
        /// uniform master still scales uniformly.  Null bundle ⇒ (1,1,1).
        /// </summary>
        public static UnityEngine.Vector3 ComposePuckScale(PresetValues v)
        {
            if (v == null) return UnityEngine.Vector3.one;
            float m = v.PuckScale  > 0.001f ? v.PuckScale  : 1f;
            float x = v.PuckScaleX > 0.001f ? v.PuckScaleX : 1f;
            float y = v.PuckScaleY > 0.001f ? v.PuckScaleY : 1f;
            float z = v.PuckScaleZ > 0.001f ? v.PuckScaleZ : 1f;
            return new UnityEngine.Vector3(m * x, m * y, m * z);
        }

        public static bool TryParse(string raw, out ConfigPreset preset)
        {
            preset = ConfigPreset.Vanilla;
            if (string.IsNullOrEmpty(raw)) return false;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "vanilla": case "v":    preset = ConfigPreset.Vanilla; return true;
                case "ponce":   case "pphl": preset = ConfigPreset.Ponce;   return true;
                case "phl":                  preset = ConfigPreset.PHL;     return true;
                case "custom":  case "c":    preset = ConfigPreset.Custom;  return true;
                default: return false;
            }
        }

        public static string DisplayName(ConfigPreset preset)
        {
            switch (preset)
            {
                case ConfigPreset.Ponce:  return "Ponce / PPHL";
                case ConfigPreset.PHL:    return "PHL";
                case ConfigPreset.Custom: return "Custom";
                default:                  return "Vanilla";
            }
        }

        /// <summary>
        /// Deep clone of <paramref name="source"/>.  Used when seeding a
        /// fresh Custom preset from the previously-selected preset's values
        /// so the user sees no jump on first switch into Custom.
        /// </summary>
        public static PresetValues Clone(PresetValues source)
        {
            if (source == null) return null;
            return new PresetValues
            {
                // Any cloned bundle is by definition seeded — the static
                // Ponce / PHL constants leave Initialized at the default
                // (false), but every Custom-values bundle that flows through
                // Clone is a real user-facing instance, so flip it here.
                Initialized                       = true,
                TurnAccelerationBase              = source.TurnAccelerationBase,
                TurnBrakeAccelerationBase         = source.TurnBrakeAccelerationBase,
                TurnMaxSpeedBase                  = source.TurnMaxSpeedBase,
                TurnAccelerationScaling           = source.TurnAccelerationScaling,
                TurnBrakeAccelerationScaling      = source.TurnBrakeAccelerationScaling,
                TurnMaxSpeedScaling               = source.TurnMaxSpeedScaling,
                TurnDrag                          = source.TurnDrag,
                ForwardsAccelerationBase          = source.ForwardsAccelerationBase,
                ForwardsSprintAccelerationBase    = source.ForwardsSprintAccelerationBase,
                ForwardsAccelerationMin           = source.ForwardsAccelerationMin,
                ForwardsSprintAccelerationMin     = source.ForwardsSprintAccelerationMin,
                ForwardsAccelerationScaling       = source.ForwardsAccelerationScaling,
                ForwardsSprintAccelerationScaling = source.ForwardsSprintAccelerationScaling,
                BackwardsAccelerationBase         = source.BackwardsAccelerationBase,
                BackwardsSprintAccelerationBase   = source.BackwardsSprintAccelerationBase,
                BackwardsAccelerationMin          = source.BackwardsAccelerationMin,
                BackwardsSprintAccelerationMin    = source.BackwardsSprintAccelerationMin,
                BackwardsAccelerationScaling      = source.BackwardsAccelerationScaling,
                BackwardsSprintAccelerationScaling= source.BackwardsSprintAccelerationScaling,
                MaxForwardsSpeed                  = source.MaxForwardsSpeed,
                MaxForwardsSprintSpeed            = source.MaxForwardsSprintSpeed,
                MaxBackwardsSpeed                 = source.MaxBackwardsSpeed,
                MaxBackwardsSprintSpeed           = source.MaxBackwardsSprintSpeed,
                AngularForceMultiplier            = source.AngularForceMultiplier,
                SlideTurnMultiplier               = source.SlideTurnMultiplier,
                StopDrag                          = source.StopDrag,
                SlideDrag                         = source.SlideDrag,
                BalanceRecoveryTime               = source.BalanceRecoveryTime,
                PostSlideTurnTime                 = source.PostSlideTurnTime,
                PostSlideTurnMax                  = source.PostSlideTurnMax,
                PostSlideTurnAcceleration         = source.PostSlideTurnAcceleration,
                PostSlideBrakeAcceleration        = source.PostSlideBrakeAcceleration,
                StaminaRegenerationRate           = source.StaminaRegenerationRate,
                SprintStaminaDrainRate            = source.SprintStaminaDrainRate,
                SprintStaminaDrainRateOffset      = source.SprintStaminaDrainRateOffset,
                JumpStaminaDrain                  = source.JumpStaminaDrain,
                DisableStickCollision             = source.DisableStickCollision,
                DisableShaftCollision             = source.DisableShaftCollision,
                EnableMidStickCollider            = source.EnableMidStickCollider,
                StickMass                         = source.StickMass,
                StickOnPuckInverseMass            = source.StickOnPuckInverseMass,
                AlterStickPositionerOutput        = source.AlterStickPositionerOutput,
                ShaftHandleProportionalGain       = source.ShaftHandleProportionalGain,
                StickPositionerOutputMax          = source.StickPositionerOutputMax,
                EnableStickSpeedDecay             = source.EnableStickSpeedDecay,
                StickSpeedDecaySpan               = source.StickSpeedDecaySpan,
                StickSpeedDecayLimit              = source.StickSpeedDecayLimit,
                StickSpeedDecayRate               = source.StickSpeedDecayRate,
                StickSpeedDecayMin                = source.StickSpeedDecayMin,
                SoftCollisionForce                = source.SoftCollisionForce,
                BladeTargetFocusPointOffsetY      = source.BladeTargetFocusPointOffsetY,
                PuckMaxSpeed                      = source.PuckMaxSpeed,
                PuckScale                         = source.PuckScale,
                PuckScaleX                        = source.PuckScaleX,
                PuckScaleY                        = source.PuckScaleY,
                PuckScaleZ                        = source.PuckScaleZ,
                PuckDrag                          = source.PuckDrag,
                PuckMass                          = source.PuckMass,
                PuckStickTensorX                  = source.PuckStickTensorX,
                PuckStickTensorY                  = source.PuckStickTensorY,
                PuckStickTensorZ                  = source.PuckStickTensorZ,
                PuckDragSpeedDependence           = source.PuckDragSpeedDependence,
                PuckNominalSpeed                  = source.PuckNominalSpeed,
                PuckDragFactor                    = source.PuckDragFactor,
                EnablePuckThroughGroin            = source.EnablePuckThroughGroin,
                GoalieMaxForwardsSpeed            = source.GoalieMaxForwardsSpeed,
                GoalieMaxForwardsSprintSpeed      = source.GoalieMaxForwardsSprintSpeed,
                GoalieMaxBackwardsSpeed           = source.GoalieMaxBackwardsSpeed,
                GoalieMaxBackwardsSprintSpeed     = source.GoalieMaxBackwardsSprintSpeed,
                GoalieTurnMaxSpeed                = source.GoalieTurnMaxSpeed,
                GoalieTurnAcceleration            = source.GoalieTurnAcceleration,
                GoalieTurnBrakeAcceleration       = source.GoalieTurnBrakeAcceleration,
                GoalieTurnDrag                    = source.GoalieTurnDrag,
                GoaliePositionerOutputMax         = source.GoaliePositionerOutputMax,
            };
        }

        // ── Ponce S1 snapshot (previous season) ───────────────────────
        // The Ponce values as they shipped for Season 1, preserved verbatim.
        // Surfaced as a loadable "Ponce S1" built-in (see BuiltInPresets) so the
        // old feel stays available after Ponce was re-baked from the new comp
        // config.  Declared BEFORE Ponce — Ponce clones this.
        public static readonly PresetValues PonceS1 = new PresetValues
        {
            // Movement
            TurnAccelerationBase              = 1.8250000476837159f,
            TurnBrakeAccelerationBase         = 5.800000190734863f,
            TurnMaxSpeedBase                  = 1.4800000190734864f,
            TurnAccelerationScaling           = 0.0f,
            TurnBrakeAccelerationScaling      = 0.0f,
            TurnMaxSpeedScaling               = 0.0f,
            TurnDrag                          = 3.0f,

            ForwardsAccelerationBase          = 2.0f,
            ForwardsSprintAccelerationBase    = 4.75f,
            ForwardsAccelerationMin           = 2.0f,
            ForwardsSprintAccelerationMin     = 4.0f,
            ForwardsAccelerationScaling       = 0.0f,
            ForwardsSprintAccelerationScaling = 0.0f,

            BackwardsAccelerationBase         = 1.7999999523162842f,
            BackwardsSprintAccelerationBase   = 2.0f,
            BackwardsAccelerationMin          = 1.7999999523162842f,
            BackwardsSprintAccelerationMin    = 2.0f,
            BackwardsAccelerationScaling      = 0.0f,
            BackwardsSprintAccelerationScaling= 0.0f,

            MaxForwardsSpeed                  = 7.5f,
            MaxForwardsSprintSpeed            = 8.75f,
            MaxBackwardsSpeed                 = 7.5f,
            MaxBackwardsSprintSpeed           = 8.75f,

            AngularForceMultiplier            = 5.21999979019165f,
            SlideTurnMultiplier               = 2.0f,
            StopDrag                          = 2.5f,
            SlideDrag                         = 0.23999999463558198f,
            BalanceRecoveryTime               = 2.0f,

            PostSlideTurnTime                 = 0.3499999940395355f,
            PostSlideTurnMax                  = 1.75f,
            PostSlideTurnAcceleration         = 2.5f,
            PostSlideBrakeAcceleration        = 8.0f,

            // Stamina
            StaminaRegenerationRate           = 10.0f,
            SprintStaminaDrainRate            = 1.399999976158142f,
            SprintStaminaDrainRateOffset      = 0.32100000977516177f,
            JumpStaminaDrain                  = 0.125f,

            // Stick
            DisableStickCollision             = false,
            DisableShaftCollision             = false,
            EnableMidStickCollider            = false,
            StickMass                         = 1.100000023841858f,
            StickOnPuckInverseMass            = 0.6000000238418579f,
            AlterStickPositionerOutput        = true,
            ShaftHandleProportionalGain       = 500.0f,
            StickPositionerOutputMax          = 1000.0f,
            EnableStickSpeedDecay             = false,
            StickSpeedDecaySpan               = 75,
            StickSpeedDecayLimit              = 22.0f,
            StickSpeedDecayRate               = 6.0f,
            StickSpeedDecayMin                = 500.0f,
            SoftCollisionForce                = 20.0f,
            BladeTargetFocusPointOffsetY      = 0.0f,

            // Puck
            PuckMaxSpeed                      = 48.0f,
            PuckScale                         = 0.8500000238418579f,
            PuckDrag                          = 0.30000001192092898f,
            PuckMass                          = 0.38499999046325686f,
            PuckStickTensorX                  = 0.0020000000949949028f,
            PuckStickTensorY                  = 0.0007999999797903001f,
            PuckStickTensorZ                  = 0.0020000000949949028f,
            PuckDragSpeedDependence           = true,
            PuckNominalSpeed                  = 32.0f,
            PuckDragFactor                    = 0.003000000026077032f,
            EnablePuckThroughGroin            = true,

            // Goalie movement — sourced from CompetitiveAdjustments.json
            // CompTweaks section (the Goalie* counterparts to the skater
            // fields).  Goalies don't share the skater speed-scaling, so
            // these are the static caps used at every Movement tick when
            // the player is a Goalie.
            GoalieMaxForwardsSpeed            = 5.0f,
            GoalieMaxForwardsSprintSpeed      = 6.0f,
            GoalieMaxBackwardsSpeed           = 5.0f,
            GoalieMaxBackwardsSprintSpeed     = 6.0f,
            GoalieTurnMaxSpeed                = 1.75f,
            GoalieTurnAcceleration            = 2.5f,
            GoalieTurnBrakeAcceleration       = 5.800000190734863f,
            GoalieTurnDrag                    = 3.0f,
            GoaliePositionerOutputMax         = 1200.0f,
        };

        // ── Ponce / PPHL preset (current) ─────────────────────────────
        // Source: CompetitiveAdjustments.json (Desk) → "CompTweaks" section
        // (Dashfall + CompAdjust sections are out of scope).  Re-baked from the
        // new comp config: only StickMass, StickOnPuckInverseMass, PuckDrag,
        // PuckMass and PuckStickTensorY changed vs Ponce S1.  PuckScale stays
        // 0.85 uniform — the new config's per-axis 0.85/0.92/0.85 keeps the
        // on-ice footprint at 0.85, which is all a single PuckScale represents.
        public static readonly PresetValues Ponce = MakePonce();

        private static PresetValues MakePonce()
        {
            var v = Clone(PonceS1);
            v.Initialized            = false; // top-level presets keep the default
            v.StickMass              = 1.0f;
            v.StickOnPuckInverseMass = 0.4000000059604645f;
            v.PuckDrag               = 0.34f;
            v.PuckMass               = 0.275f;
            v.PuckStickTensorY       = 0.0007000000284984708f;
            // Per-axis puck scale from the new comp config: uniform 1.0 master
            // times (0.85, 0.92, 0.85) → a slightly thicker-in-Y puck.  Ponce S1
            // keeps its uniform 0.85 (its per-axis fields stay un-set ⇒ 1).
            v.PuckScale              = 1.0f;
            v.PuckScaleX             = 0.8500000238418579f;
            v.PuckScaleY             = 0.9200000166893005f;
            v.PuckScaleZ             = 0.8500000238418579f;
            return v;
        }

        // ── PHL preset ────────────────────────────────────────────────
        // Source: CompetitivePuckTweaks.json (flat schema).
        public static readonly PresetValues PHL = new PresetValues
        {
            // Movement
            TurnAccelerationBase              = 2f,
            TurnBrakeAccelerationBase         = 8f,
            TurnMaxSpeedBase                  = 1.5f,
            TurnAccelerationScaling           = 0f,
            TurnBrakeAccelerationScaling      = 0f,
            TurnMaxSpeedScaling               = 0f,
            TurnDrag                          = 3f,

            ForwardsAccelerationBase          = 2.5f,
            ForwardsSprintAccelerationBase    = 9.5f,
            ForwardsAccelerationMin           = 2f,
            ForwardsSprintAccelerationMin     = 4f,
            ForwardsAccelerationScaling       = 1.75f,
            ForwardsSprintAccelerationScaling = 3f,

            BackwardsAccelerationBase         = 2.5f,
            BackwardsSprintAccelerationBase   = 7.5f,
            BackwardsAccelerationMin          = 2f,
            BackwardsSprintAccelerationMin    = 3f,
            BackwardsAccelerationScaling      = 1.75f,
            BackwardsSprintAccelerationScaling= 3f,

            MaxForwardsSpeed                  = 7.5f,
            MaxForwardsSprintSpeed            = 8.75f,
            MaxBackwardsSpeed                 = 7.5f,
            MaxBackwardsSprintSpeed           = 8.75f,

            AngularForceMultiplier            = 5.0999999f,
            SlideTurnMultiplier               = 2.0999999f,
            StopDrag                          = 2.5f,
            SlideDrag                         = 0.200000003f,
            BalanceRecoveryTime               = 2f,

            // PHL JSON has these at 0 — meaning "no post-slide grace window".
            // The MovementPatch FixedUpdate prefix only takes the post-slide
            // branch when slideTime.value > 0, so PostSlideTurnTime = 0 makes
            // the post-slide block effectively dead code.  Wire the values
            // through anyway so patches don't have to special-case PHL.
            PostSlideTurnTime                 = 0f,
            PostSlideTurnMax                  = 0f,
            PostSlideTurnAcceleration         = 0f,
            PostSlideBrakeAcceleration        = 0f,

            // Stamina — PHL config doesn't include these fields, so they
            // were absent from PHL.json.  Default to the same values Ponce
            // uses (matches the vanilla feel for stamina across PHL play).
            StaminaRegenerationRate           = 10.0f,
            SprintStaminaDrainRate            = 1.4f,
            SprintStaminaDrainRateOffset      = 0.32100000977516177f,
            JumpStaminaDrain                  = 0.125f,

            // Stick
            DisableStickCollision             = true,
            DisableShaftCollision             = true,
            EnableMidStickCollider            = false,
            StickMass                         = 1f,
            StickOnPuckInverseMass            = 0.899999976f,
            AlterStickPositionerOutput        = true,
            ShaftHandleProportionalGain       = 500f,
            StickPositionerOutputMax          = 1000f,
            EnableStickSpeedDecay             = true,
            StickSpeedDecaySpan               = 75,
            StickSpeedDecayLimit              = 22f,
            StickSpeedDecayRate               = 6f,
            StickSpeedDecayMin                = 500f,
            SoftCollisionForce                = 20f,
            BladeTargetFocusPointOffsetY      = 0f,

            // Puck
            PuckMaxSpeed                      = 50f,
            PuckScale                         = 0.920000017f,
            PuckDrag                          = 0.300000012f,
            PuckMass                          = 0.375f,
            PuckStickTensorX                  = 0.00600000005f,
            PuckStickTensorY                  = 0.00200000009f,
            PuckStickTensorZ                  = 0.00600000005f,
            PuckDragSpeedDependence           = true,
            PuckNominalSpeed                  = 20f,
            PuckDragFactor                    = 0.00139999995f,
            EnablePuckThroughGroin            = true,

            // Goalie movement — sourced from CompetitivePuckTweaks.json
            // (PHL).  Note the turn values differ from Ponce: PHL uses
            // values closer to the skater base.
            GoalieMaxForwardsSpeed            = 5f,
            GoalieMaxForwardsSprintSpeed      = 6f,
            GoalieMaxBackwardsSpeed           = 5f,
            GoalieMaxBackwardsSprintSpeed     = 6f,
            GoalieTurnMaxSpeed                = 1.48000002f,
            GoalieTurnAcceleration            = 1.82500005f,
            GoalieTurnBrakeAcceleration       = 5.80000019f,
            GoalieTurnDrag                    = 3f,
            GoaliePositionerOutputMax         = 1000f,
        };

        // ── Curling Stone starter ─────────────────────────────────────
        // A *fun* puck-feel starter exposed only inside the Custom config
        // panel (NOT a top-level preset chip): the player loads it as a
        // starting point, then tweaks + saves it like any other Custom
        // config.  Reproduces the in-activity curling-stone feel rather
        // than inventing one: the CurlingDuel minigame makes its stones
        // heavy + big and otherwise leaves the puck's normal drag / speed
        // intact (see CurlingDuel.ForcedPuckMass / ForcedPuckScale and
        // SpawnNextStone — it sets ONLY mass + scale).  So we clone Ponce's
        // known-good feel and override only PuckMass + PuckScale to match.
        //
        // An earlier version also slashed PuckDrag to 0.05 and turned off
        // speed-dependent drag — that's what made it feel weightless and
        // frictionless (0.05 is ~6x slicker than the 0.3 Ponce/PHL use, and
        // mass alone reads as "no weight" when the stone never slows down).
        // Keep Ponce's drag.  PuckMass 2.5 needs the F1 UI / Sanitize cap at
        // >= 2.5 (raised to 3.0).  Declared AFTER Ponce for static-init order.
        public static readonly PresetValues CurlingStone = MakeCurlingStone();

        private static PresetValues MakeCurlingStone()
        {
            var v = Clone(Ponce);
            v.PuckScale = 1.5f;   // match CurlingDuel.ForcedPuckScale — big stone
            v.PuckMass  = 2.5f;   // match CurlingDuel.ForcedPuckMass — real heft
            // Ponce now carries a non-uniform per-axis puck scale; the curling
            // stone is a big ROUND stone, so reset the axes to 1 (uniform) —
            // otherwise it'd compose to 1.5 × (0.85, 0.92, 0.85), squashed and
            // smaller than the intended 1.5× sphere.
            v.PuckScaleX = 1f; v.PuckScaleY = 1f; v.PuckScaleZ = 1f;
            // Everything else (drag, max speed, speed-dependent drag, stick
            // inverse mass) stays at Ponce's values so the stone glides with
            // normal friction and slows to a stop like the minigame stones.
            return v;
        }

        /// <summary>
        /// A baked, named PresetValues bundle.  Used for the built-in
        /// starters listed in the Custom config panel — the player LOADs
        /// one into their editable Custom values, then tweaks / saves it.
        /// </summary>
        public readonly struct NamedPreset
        {
            public readonly string Name;
            public readonly PresetValues Values;
            public NamedPreset(string name, PresetValues values) { Name = name; Values = values; }
        }

        /// <summary>
        /// Built-in starters surfaced inside the Custom config panel (load
        /// buttons), kept deliberately separate from the user's saved
        /// slots so they can't be deleted and always reappear.  Declared
        /// after <see cref="CurlingStone"/> for static-init ordering.
        /// </summary>
        public static readonly NamedPreset[] BuiltInPresets =
        {
            new NamedPreset("Ponce S1", PonceS1),
            new NamedPreset("Curling Stone", CurlingStone),
        };
    }
}
