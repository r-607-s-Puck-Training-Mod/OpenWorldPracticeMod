using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Hard-coded teleport coordinates for the open-world activities,
    /// captured via /owp_coords on the live server.  Each activity is
    /// a (body, blade) pair — body is the PlayerBody landing spot,
    /// blade is where the player's stick blade should sit (typically
    /// used as a second teleport spot for two-player activities).
    ///
    /// Activities with A/B suffixes support two simultaneous players,
    /// one per pair.  Single-pair activities (Skeeball, Waterfall,
    /// TinyRiver, Rapids, TargetPractice) are one player at a time.
    ///
    /// Re-capture and update these if any activity's anchor moves.
    /// </summary>
    public static class ActivityTeleports
    {
        // ── Skeeball — single thrower ──
        public static readonly Vector3 Skeeball_Body         = new Vector3(-67.847f,  0.162f, -72.359f);
        public static readonly Vector3 Skeeball_Blade        = new Vector3(-70.315f,  1.141f, -73.702f);

        // ── Curling — two throwers (one per pair) ──
        public static readonly Vector3 CurlingA_Body         = new Vector3(-101.069f, 0.338f, -64.358f);
        public static readonly Vector3 CurlingA_Blade        = new Vector3(-103.802f, 1.302f, -65.532f);
        public static readonly Vector3 CurlingB_Body         = new Vector3(-102.550f, 0.338f, -61.391f);
        public static readonly Vector3 CurlingB_Blade        = new Vector3(-105.146f, 1.146f, -62.690f);

        // ── Time Trials — three start positions ──
        // Re-captured 2026-05-25 — old A/B (-120, ..., -74 / -80) didn't
        // line up with the queue gate; the new three sit on the start
        // line itself.  Trial caps at 4 players; the 4th lands beside
        // slot 0 via ActivityTeleporter's stack-offset.
        public static readonly Vector3 TimeTrialsA_Body      = new Vector3(-127.221f, 0.054f, -68.739f);
        public static readonly Vector3 TimeTrialsA_Blade     = new Vector3(-130.072f, 1.063f, -68.801f);
        public static readonly Vector3 TimeTrialsB_Body      = new Vector3(-126.091f, 0.054f, -76.878f);
        public static readonly Vector3 TimeTrialsB_Blade     = new Vector3(-128.929f, 1.060f, -77.172f);
        public static readonly Vector3 TimeTrialsC_Body      = new Vector3(-125.553f, 0.054f, -85.878f);
        public static readonly Vector3 TimeTrialsC_Blade     = new Vector3(-127.416f, 1.063f, -83.719f);

        // ── Theatre — two seats ──
        public static readonly Vector3 TheatreA_Body         = new Vector3(-57.078f,  0.054f, -123.288f);
        public static readonly Vector3 TheatreA_Blade        = new Vector3(-59.827f,  0.793f, -122.366f);
        public static readonly Vector3 TheatreB_Body         = new Vector3(-51.213f,  0.054f, -122.596f);
        public static readonly Vector3 TheatreB_Blade        = new Vector3(-53.616f,  1.025f, -120.886f);

        // ── Waterfall ──
        public static readonly Vector3 Waterfall_Body        = new Vector3( 124.582f, 0.054f,  71.581f);
        public static readonly Vector3 Waterfall_Blade       = new Vector3( 126.707f, 0.992f,  73.726f);

        // ── Tiny river ──
        public static readonly Vector3 TinyRiver_Body        = new Vector3(  77.203f, 0.054f,  74.462f);
        public static readonly Vector3 TinyRiver_Blade       = new Vector3(  75.608f, 1.041f,  76.722f);

        // ── Rapids ──
        public static readonly Vector3 Rapids_Body           = new Vector3(  91.008f, 4.054f, 202.527f);
        public static readonly Vector3 Rapids_Blade          = new Vector3(  88.612f, 5.354f, 204.455f);

        // ── Target practice ──
        public static readonly Vector3 TargetPractice_Body   = new Vector3( 246.031f, 4.054f, 130.227f);
        public static readonly Vector3 TargetPractice_Blade  = new Vector3( 247.077f, 5.194f, 127.629f);

        // ── Minigames hub (darts platform area) ──
        public static readonly Vector3 Minigames_Body        = new Vector3( -85.798f, 0.054f, -82.896f);
        public static readonly Vector3 Minigames_Blade       = new Vector3( -86.057f, 1.320f, -80.102f);
    }
}
