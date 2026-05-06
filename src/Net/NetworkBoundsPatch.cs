using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Extends Puck's network position quantisation so the open-world platform
    /// (located ~200 m from origin) does not wrap around back to the rink.
    ///
    /// Vanilla Puck quantises positions through SynchronizedObjectManager:
    ///     short encoded = (short)(position * 655f);
    /// shorts are signed 16-bit so the maximum representable position is
    ///     32767 / 655 ≈ 50 m
    /// Anything beyond ~50 m wraps around (the "network loop" the player sees
    /// when standing at x = 200 in the open world).  We swap the constant 655f
    /// for our own static field whose value defaults to vanilla but switches to
    /// 100f when the open world is active.  100f gives ~327 m of range, which
    /// comfortably contains x = 200.
    ///
    /// CompetitiveAdjustments uses the same trick with its own field
    /// (ArenaBoundsHelper.ActivePrecision).  When that mod is loaded we mirror
    /// our value into its field too so the two mods agree on a single
    /// quantisation factor.
    /// </summary>
    public static class NetworkBoundsPatch
    {
        // Vanilla constant in SynchronizedObjectManager.
        private const float VANILLA_PRECISION = 655f;

        // Precision used while the open world is active.
        //
        //   max representable position = 32767 / precision
        //   grid step (visible jitter)  = 1 / precision
        //
        //   precision  range      step
        //   ─────────  ─────────  ──────
        //   655        ~50  m     1.5 mm   ← vanilla
        //   300        ~109 m     3.3 mm   ← compadjust uses this
        //   200        ~164 m     5.0 mm
        //   100        ~327 m     10  mm
        //   75         ~437 m     13  mm   ← current — wide bounds, lean on smoothing
        //
        // Range × precision is a fixed product (32767, the 16-bit short
        // range), so we can't get both wide bounds AND dense grid without
        // patching the wire format itself.  We picked range here and rely on
        // NetworkSmoothingTweak to mask the resulting grid steps.
        public const float OPEN_WORLD_PRECISION = 75f;

        // Field read at runtime by the patched Encode/Decode methods.  Changing
        // this value affects every subsequent network tick.
        public static float ActivePrecision = VANILLA_PRECISION;

        private static Harmony _harmony;
        private static bool _patched;

        // Reflection cache for the CompetitiveAdjustments field, if that mod
        // happens to be loaded alongside us.
        private static FieldInfo _compAdjustPrecisionField;
        private static bool _compAdjustLookupDone;

        // ──────────────────────────────────────────────────────────────────
        // Public API
        // ──────────────────────────────────────────────────────────────────

        /// <summary>
        /// Apply the Harmony patches.  Safe to call repeatedly.  Should be called
        /// from BOTH the server and the client because encode and decode share
        /// the same constant — if either side runs vanilla while the other runs
        /// patched, every networked position will appear scaled wrong.
        /// </summary>
        public static void EnsurePatched()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony("openworldpractice.networkbounds");

                var encode = AccessTools.Method(typeof(SynchronizedObjectManager), "EncodeSynchronizedObject");
                var decode = AccessTools.Method(typeof(SynchronizedObjectManager), "DecodeSynchronizedObjectData");

                if (encode == null || decode == null)
                {
                    Debug.LogWarning("[OWP] Could not find SynchronizedObjectManager encode/decode methods — network loop fix disabled.");
                    return;
                }

                var transpiler = new HarmonyMethod(typeof(NetworkBoundsPatch), nameof(PrecisionTranspiler));
                _harmony.Patch(encode, transpiler: transpiler);
                _harmony.Patch(decode, transpiler: transpiler);

                _patched = true;
                Debug.Log("[OWP] Network bounds Harmony patches applied (vanilla precision " + VANILLA_PRECISION + " is now configurable).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Failed to apply network bounds patches: " + ex.Message);
            }
        }

        /// <summary>Switches the active precision so positions out to ~327 m are representable.</summary>
        public static void EnableOpenWorldPrecision()
        {
            EnsurePatched();
            ActivePrecision = OPEN_WORLD_PRECISION;
            MirrorIntoCompAdjust(OPEN_WORLD_PRECISION);
            Debug.Log($"[OWP] Network precision switched to {OPEN_WORLD_PRECISION} (open world range).");
        }

        /// <summary>Restores vanilla precision so the rink works at full fidelity.</summary>
        public static void RestoreVanillaPrecision()
        {
            ActivePrecision = VANILLA_PRECISION;
            MirrorIntoCompAdjust(VANILLA_PRECISION);
            Debug.Log($"[OWP] Network precision restored to vanilla {VANILLA_PRECISION}.");
        }

        /// <summary>
        /// Removes the Harmony patches entirely.  Called from OnDisable.
        /// Mirrors CompetitiveAdjustments.RemoveNetworkBoundsPatches: restore
        /// unconditionally so we always clear our value out of the
        /// CompetitiveAdjustments mirror field if it's loaded.
        /// </summary>
        public static void Disable()
        {
            // 1. Reset our own field + the compadjust mirror first.  Doing
            //    this before unpatch means any in-flight Encode/Decode call
            //    sees vanilla precision immediately.
            ActivePrecision = VANILLA_PRECISION;
            MirrorIntoCompAdjust(VANILLA_PRECISION);

            // 2. Unpatch Harmony so the IL goes back to the literal 655f.
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }

            _patched = false;
            Debug.Log($"[OWP] Network bounds patches removed; precision restored to vanilla {VANILLA_PRECISION}.");
        }

        // ──────────────────────────────────────────────────────────────────
        // Harmony transpiler
        // ──────────────────────────────────────────────────────────────────

        public static IEnumerable<CodeInstruction> PrecisionTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var precisionField = typeof(NetworkBoundsPatch).GetField(
                nameof(ActivePrecision),
                BindingFlags.Static | BindingFlags.Public);

            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.opcode == OpCodes.Ldc_R4
                    && instruction.operand is float f
                    && Mathf.Approximately(f, VANILLA_PRECISION)
                    && precisionField != null)
                {
                    yield return new CodeInstruction(OpCodes.Ldsfld, precisionField);
                    replaced++;
                }
                else
                {
                    yield return instruction;
                }
            }

            if (replaced == 0)
                Debug.LogWarning("[OWP] PrecisionTranspiler: no ldc.r4 655 instructions found — another mod may have already patched this method.");
        }

        // ──────────────────────────────────────────────────────────────────
        // CompetitiveAdjustments interop
        // ──────────────────────────────────────────────────────────────────

        private static void MirrorIntoCompAdjust(float value)
        {
            ResolveCompAdjustField();
            if (_compAdjustPrecisionField == null) return;

            try
            {
                _compAdjustPrecisionField.SetValue(null, value);
                Debug.Log($"[OWP] Mirrored precision {value} into CompetitiveAdjustments.ArenaBoundsHelper.ActivePrecision.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Failed to mirror precision into CompetitiveAdjustments: " + ex.Message);
            }
        }

        private static void ResolveCompAdjustField()
        {
            if (_compAdjustLookupDone) return;
            _compAdjustLookupDone = true;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType("DashFallMod.ArenaBoundsHelper", false); }
                catch { continue; }

                if (t == null) continue;
                _compAdjustPrecisionField = t.GetField(
                    "ActivePrecision",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (_compAdjustPrecisionField != null)
                {
                    Debug.Log("[OWP] Detected CompetitiveAdjustments — will keep its precision in sync.");
                    return;
                }
            }
        }
    }
}
