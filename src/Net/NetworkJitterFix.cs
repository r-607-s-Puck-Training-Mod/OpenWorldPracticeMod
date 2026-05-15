using System;
using System.Collections.Generic;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Smooths the 13 mm grid jitter introduced by <see cref="NetworkBoundsPatch"/>
    /// at <c>OPEN_WORLD_PRECISION = 75</c>.  Two stages:
    ///
    ///   1. <b>Tween-on-snap</b> (PatchStickJiggle pattern).  Prefix captures
    ///      pre-snap pose, lets the original <c>OnClientTick</c> run, then
    ///      reverts the snap and starts a DOTween toward the new target.  The
    ///      <c>DOKill(false)</c> + linear ease combo means a new tick interrupts
    ///      the previous tween at the current interpolated pose — no visible
    ///      step at tick boundaries.
    ///
    ///   2. <b>Velocity-based extrapolation</b>.  Pure tween-on-snap only smooths
    ///      sharp jumps.  At slow object speeds (< grid step / tick) the
    ///      decoded position lands in the same grid cell for several
    ///      consecutive ticks, then jumps a single cell — so without
    ///      extrapolation you see a smoothed-but-still-stop-and-go pattern.
    ///      We keep a per-object EMA velocity (computed from successive
    ///      decoded positions) and aim the tween at
    ///      <c>decodedPos + smoothedVelocity * tickInterval</c>.  The tween's
    ///      effective speed then matches inferred motion: when an object is
    ///      cruising, the displayed position moves continuously through the
    ///      grid cells; when it stops, the EMA decays and the tween settles.
    ///
    /// Why this is safe: <see cref="SynchronizedObject.OnNetworkPostSpawn"/>
    /// already sets <c>Rigidbody.isKinematic = true</c> and
    /// <c>Rigidbody.interpolation = None</c> on every non-server peer, so the
    /// tween's per-frame transform writes are not fighting any physics
    /// interpolation overrides — the same anti-pattern PatchStickJiggle fixes
    /// for replay sticks.  On the server / host this patch short-circuits to
    /// preserve vanilla behaviour.
    /// </summary>
    public static class NetworkJitterFix
    {
        private const string HARMONY_ID = "openworldpractice.networkjitterfix";

        private static Harmony _harmony;
        private static bool _patched;

        // Gate flag — patch is always wired, but the postfix only fires its
        // tween logic when this is true.  Avoids paying the tween cost on the
        // rink (vanilla precision) where snaps are tiny.
        public static bool Active;

        // ── Velocity-extrapolation tuning ──────────────────────────────
        //
        // EMA factor on inferred velocity per tick.  Higher = snappier
        // response to direction changes but more overshoot on stop;
        // lower = smoother but laggier.  0.5 = ~half-life of one tick.
        private const float kVelocityEma = 0.5f;
        //
        // Maximum forward extrapolation as a fraction of the tick interval.
        // 1.0 = aim the tween exactly one tick ahead of the decoded position
        // so the displayed object reaches the NEXT decoded position by the
        // time it arrives.  Below 1.0 = under-extrapolate (still some lag,
        // less overshoot when speed changes).
        private const float kExtrapolationFactor = 1.0f;
        //
        // If the extrapolated target would be further than this from the
        // decoded position, fall back to the decoded position only.  Caps
        // overshoot when the velocity estimate is stale (e.g. just after a
        // sudden stop / reversal).  60 mm = ~4.5 grid cells at precision 75.
        private const float kMaxExtrapolationDistance = 0.06f;

        // Per-object velocity state.  Keyed on Transform instance id so we
        // don't hold strong references that would prevent GC after despawn.
        // Cleared on Disable.
        private struct VelocityState
        {
            public Vector3 LastDecodedPos;
            public Vector3 SmoothedVelocity;
            public float LastDecodeTime;
            public bool Initialized;
        }
        private static readonly Dictionary<int, VelocityState> _states = new Dictionary<int, VelocityState>();

        // Diagnostics — rolling 5-second window.
        private static int _ticksSeen;
        private static int _ticksTweened;
        private static float _nextStatusLog;

        public static void Enable()
        {
            Active = true;

            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var target = AccessTools.Method(typeof(SynchronizedObject), "OnClientTick");
                if (target == null)
                {
                    Debug.LogWarning("[OWP] NetworkJitterFix: SynchronizedObject.OnClientTick not found — jitter masking disabled.");
                    return;
                }

                var prefix  = new HarmonyMethod(typeof(NetworkJitterFix), nameof(OnClientTickPrefix));
                var postfix = new HarmonyMethod(typeof(NetworkJitterFix), nameof(OnClientTickPostfix));
                _harmony.Patch(target, prefix: prefix, postfix: postfix);

                _patched = true;
                Debug.Log("[OWP] NetworkJitterFix: SynchronizedObject.OnClientTick patched (tween-on-snap + velocity extrapolation).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] NetworkJitterFix patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            Active = false;
            _states.Clear();

            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] NetworkJitterFix UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // ── Patch internals ────────────────────────────────────────────

        public struct PreviousPose
        {
            public Vector3 Pos;
            public Quaternion Rot;
            public bool Capture;
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientTickPrefix(SynchronizedObject __instance, out PreviousPose __state)
        {
            __state = default;

            if (!Active || __instance == null) return;
            // Server / host: original transform-snap behaviour, leave alone.
            if (Unity.Netcode.NetworkManager.Singleton != null && Unity.Netcode.NetworkManager.Singleton.IsServer)
                return;

            var t = __instance.transform;
            __state.Pos = t.position;
            __state.Rot = t.rotation;
            __state.Capture = true;

            _ticksSeen++;
            MaybeLogStatus();
        }

        // ReSharper disable once UnusedMember.Global
        public static void OnClientTickPostfix(SynchronizedObject __instance, float serverDeltaTime, PreviousPose __state)
        {
            if (!__state.Capture || __instance == null) return;

            var t = __instance.transform;
            if (t == null) return;

            // Post-original-snap pose IS the decoded target (vanilla
            // OnClientTick wrote position+rotation directly).
            Vector3 decodedPos = t.position;
            Quaternion targetRot = t.rotation;

            // ── Velocity-extrapolation stage ──────────────────────────
            //
            // Maintain a per-object EMA velocity from successive decoded
            // positions.  Aim the tween at decodedPos + smoothedVel*tickInterval
            // so consecutive same-cell decodes still produce continuous
            // motion at the inferred speed.
            int key = t.GetInstanceID();
            _states.TryGetValue(key, out VelocityState s);

            float now = Time.time;
            Vector3 extrapolatedTarget = decodedPos;

            if (s.Initialized)
            {
                float interval = Mathf.Max(now - s.LastDecodeTime, 0.001f);
                Vector3 instantVel = (decodedPos - s.LastDecodedPos) / interval;
                s.SmoothedVelocity = Vector3.Lerp(s.SmoothedVelocity, instantVel, kVelocityEma);

                Vector3 forward = s.SmoothedVelocity * (serverDeltaTime * kExtrapolationFactor);
                if (forward.sqrMagnitude > kMaxExtrapolationDistance * kMaxExtrapolationDistance)
                {
                    // Velocity estimate is stale — likely a sudden change.
                    // Don't extrapolate this tick; let the next tick re-seed
                    // the estimate against the new decoded position.
                    forward = Vector3.zero;
                    s.SmoothedVelocity = Vector3.zero;
                }
                extrapolatedTarget = decodedPos + forward;
            }
            s.LastDecodedPos = decodedPos;
            s.LastDecodeTime = now;
            s.Initialized = true;
            _states[key] = s;

            // ── Tween-on-snap stage ───────────────────────────────────
            //
            // DOKill(false) interrupts in-flight tween at current pose, then
            // revert to pre-snap pose and tween toward the extrapolated target
            // over the tick interval.  Linear ease keeps velocity continuous
            // across tick boundaries.
            t.DOKill(false);
            t.position = __state.Pos;
            t.rotation = __state.Rot;

            float duration = Mathf.Max(serverDeltaTime, 1f / 120f);

            t.DOMove(extrapolatedTarget, duration).SetEase(Ease.Linear);
            t.DORotateQuaternion(targetRot, duration).SetEase(Ease.Linear);

            _ticksTweened++;
        }

        private static void MaybeLogStatus()
        {
            if (Time.unscaledTime < _nextStatusLog) return;
            _nextStatusLog = Time.unscaledTime + 5f;
            Debug.Log("[OWP] NetworkJitterFix: " + _ticksSeen + " ticks observed, "
                      + _ticksTweened + " tweened in last 5s window, "
                      + _states.Count + " objects tracked. "
                      + "(0 ticks = host / no remote sync.)");
            _ticksSeen = 0;
            _ticksTweened = 0;
        }
    }
}
