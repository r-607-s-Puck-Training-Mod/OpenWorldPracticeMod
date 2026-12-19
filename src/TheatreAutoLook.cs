using System;
using HarmonyLib;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Optional client-side camera aid: while the local player is near the
    /// theatre screen — and isn't actively free-looking or puck-tracking —
    /// gently steers the look angle up toward the screen centre, so you can
    /// watch the showcase / screen-menu content without holding the look-up
    /// control.
    ///
    /// Implemented as a Harmony postfix on <c>PlayerInput.UpdateLookAngle</c>,
    /// the same per-tick method where the base game computes the camera look
    /// angle and where its built-in "track the puck" feature steers the camera
    /// toward the puck.  We reuse that exact pattern (build a body-relative
    /// look euler via <c>VectorMath.WrapEulerAngles</c>, clamp to the player's look
    /// limits via <c>VectorMath.Vector2Clamp</c>, lerp <c>LookAngleInput</c> toward
    /// it) but aim at the screen instead.  Running in the POSTFIX means we
    /// override AFTER the game's own resting-camera recentre, and
    /// <c>PlayerCamera.OnTick</c> reads <c>LookAngleInput.ClientValue</c>
    /// immediately after, so the steer lands on the same frame with no fight.
    ///
    /// Always on whenever the mod is presence-active.  No-op off the local
    /// player, away from the theatre, while the screen isn't spawned, or while
    /// the player free-looks / tracks the puck — so the player keeps manual
    /// control the instant they take it.  Pure client-side visual; never
    /// touches networked look state on anyone else's avatar.
    /// </summary>
    public static class TheatreAutoLook
    {
        private const string HARMONY_ID = "openworldpractice.theatreautolook";

        // How close (metres, flat XZ) to the screen centre the camera must be
        // for auto-look to engage.  Sized so the screen pulls your view up from
        // across the theatre seating area.  Kept in sync with the theatre F2
        // prompt's range so the steer and the prompt turn on together.
        internal const float ENGAGE_RANGE = 33f;
        private static readonly float ENGAGE_RANGE_SQ = ENGAGE_RANGE * ENGAGE_RANGE;

        // Lerp rate toward the screen — matches the base game's puck-track
        // steer (deltaTime * 10) so it feels like the same mechanic.
        private const float STEER_SPEED = 10f;

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;
            try
            {
                if (_harmony == null) _harmony = new Harmony(HARMONY_ID);

                var updateLook = AccessTools.Method(typeof(PlayerInput), nameof(PlayerInput.UpdateLookAngle));
                if (updateLook != null)
                {
                    _harmony.Patch(updateLook,
                        postfix: new HarmonyMethod(typeof(TheatreAutoLook), nameof(UpdateLookAnglePostfix)));
                    Debug.Log("[OWP] TheatreAutoLook: PlayerInput.UpdateLookAngle patched.");
                }
                else
                {
                    Debug.LogWarning("[OWP] TheatreAutoLook: PlayerInput.UpdateLookAngle not found — auto-look disabled.");
                }
                _patched = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] TheatreAutoLook patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] TheatreAutoLook UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // ── Postfix ──────────────────────────────────────────────────────

        // ReSharper disable once UnusedMember.Global
        public static void UpdateLookAnglePostfix(PlayerInput __instance, float deltaTime)
        {
            try
            {
                var player = __instance.Player;
                if (player == null || !player.IsLocalPlayer) return;

                // Yield the moment the player takes manual control — free look
                // (hold-to-look) and puck tracking both own the camera, and
                // are exactly the two branches the game's own UpdateLookAngle
                // drives.  We only override the third (resting recentre) case.
                if (__instance.LookInput.ClientValue || __instance.TrackInput.ClientValue) return;

                // var: the body type was renamed PlayerBodyV2 → PlayerBody
                // across game builds; the PlayerCamera / PlayerBody member
                // names on Player are stable, so this stays version-agnostic.
                var cam = player.PlayerCamera;
                var body = player.PlayerBody;
                if (cam == null || body == null) return;

                Vector3 screenCenter;
                if (!TheatreVideoScreen.TryGetScreenCenter(out screenCenter)) return;

                // Proximity gate — flat XZ distance from the camera to the screen.
                Vector3 camPos = cam.transform.position;
                float dx = screenCenter.x - camPos.x;
                float dz = screenCenter.z - camPos.z;
                if (dx * dx + dz * dz > ENGAGE_RANGE_SQ) return;

                // Same maths as UpdateLookAngle's puck-track branch, aimed at
                // the screen: body-relative look euler, clamped to the player's
                // look limits, lerped from the current angle.
                Quaternion rhs = Quaternion.LookRotation(screenCenter - camPos);
                Vector3 euler = VectorMath.WrapEulerAngles((Quaternion.Inverse(body.transform.rotation) * rhs).eulerAngles);
                Vector3 target = VectorMath.Vector2Clamp(euler, __instance.MinimumLookAngle, __instance.MaximumLookAngle);
                __instance.LookAngleInput.ClientValue =
                    Vector3.LerpUnclamped((Vector3)__instance.LookAngleInput.ClientValue, target, deltaTime * STEER_SPEED);
            }
            catch
            {
                // Never let a camera-steer hiccup tear down the input tick.
            }
        }
    }
}
