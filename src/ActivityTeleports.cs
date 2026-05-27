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

        // ── Curling — two thrower stand positions (one per pair) ──
        public static readonly Vector3 CurlingA_Body         = new Vector3(-101.069f, 0.338f, -64.358f);
        public static readonly Vector3 CurlingA_Blade        = new Vector3(-103.802f, 1.302f, -65.532f);
        public static readonly Vector3 CurlingB_Body         = new Vector3(-102.550f, 0.338f, -61.391f);
        public static readonly Vector3 CurlingB_Blade        = new Vector3(-105.146f, 1.146f, -62.690f);

        // ── Curling — target house (button + outer-ring sample) ──
        // Captured in-world 2026-05-26 via /owp_coords.  Center is the
        // dartboard-style button at the heart of the house; Edge is one
        // sampled point on the outer ring used to derive HouseRadius.
        // The Y delta between the two (0.338 vs 1.502) is the capture
        // probe's stick-hover height — ignored for scoring (stones rest
        // on the sheet plane and XZ distance is what matters).
        public static readonly Vector3 CurlingHouseCenter    = new Vector3(-115.159f, 0.338f, -39.179f);
        public static readonly Vector3 CurlingHouseEdge      = new Vector3(-116.876f, 1.502f, -36.646f);

        // ── Time Trials — four start positions ──
        // Re-captured 2026-05-25 — authored Transforms supplied by level
        // designer; cap is 4 players, one per slot, no stack offset.
        public static readonly Vector3 TimeTrialsA_Body      = new Vector3(-144.150f, 1.000f, -75.32224f);
        public static readonly Vector3 TimeTrialsA_Blade     = new Vector3(-147.000f, 2.000f, -75.32224f);
        public static readonly Vector3 TimeTrialsB_Body      = new Vector3(-139.3148f, 1.000f, -78.19302f);
        public static readonly Vector3 TimeTrialsB_Blade     = new Vector3(-142.1648f, 2.000f, -78.19302f);
        public static readonly Vector3 TimeTrialsC_Body      = new Vector3(-135.3873f, 1.000f, -82.21743f);
        public static readonly Vector3 TimeTrialsC_Blade     = new Vector3(-138.2373f, 2.000f, -82.21743f);
        public static readonly Vector3 TimeTrialsD_Body      = new Vector3(-132.635f, 1.000f, -87.1212f);
        public static readonly Vector3 TimeTrialsD_Blade     = new Vector3(-135.485f, 2.000f, -87.1212f);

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

        // ── Cave ──
        public static readonly Vector3 Cave_Body             = new Vector3( 131.249f, 0.054f, -49.663f);
        public static readonly Vector3 Cave_Blade            = new Vector3( 132.477f, 1.468f, -47.099f);
    }
}
