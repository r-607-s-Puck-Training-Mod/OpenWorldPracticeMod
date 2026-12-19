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
        // ── Skeeball — legacy single thrower stand + eight lobby slots ──
        // Skeeball_Body is the original single stand; kept for the
        // out-of-area centroid and legacy single-player paths.  The
        // eight Skeeball{1..4}_{Body,Blade} positions were captured
        // 2026-05-28 (Discord) as 4 (body, blade) pairs.  As with
        // darts, the "blade" coords are ALSO body-teleport spots, so
        // all eight are interchangeable body landing positions used
        // by SkeeballDuel.LobbySpots to spread up to 4 participants
        // without stacking.
        public static readonly Vector3 Skeeball_Body         = new Vector3(-67.847f,  0.162f, -72.359f);
        public static readonly Vector3 Skeeball_Blade        = new Vector3(-70.315f,  1.141f, -73.702f);
        public static readonly Vector3 Skeeball1_Body        = new Vector3(-71.644f,  0.162f, -74.141f);
        public static readonly Vector3 Skeeball1_Blade       = new Vector3(-72.717f,  1.095f, -71.611f);
        public static readonly Vector3 Skeeball2_Body        = new Vector3(-71.560f,  0.162f, -70.106f);
        public static readonly Vector3 Skeeball2_Blade       = new Vector3(-68.982f,  1.096f, -69.156f);
        public static readonly Vector3 Skeeball3_Body        = new Vector3(-67.285f,  0.162f, -69.507f);
        public static readonly Vector3 Skeeball3_Blade       = new Vector3(-66.180f,  1.097f, -72.023f);
        public static readonly Vector3 Skeeball4_Body        = new Vector3(-67.427f,  0.162f, -74.098f);
        public static readonly Vector3 Skeeball4_Blade       = new Vector3(-69.949f,  1.096f, -75.189f);

        // ── Curling — eight thrower stand positions ──
        // Captured 2026-05-28 (Discord) as 4 (body, blade) pairs.
        // As with darts and skeeball, the "blade" coords are ALSO
        // body-teleport spots, so all eight are interchangeable
        // body landing positions used by CurlingDuel.LobbySpots to
        // spread up to 4 lobby-launched participants without
        // stacking.  StandCentroid (computed in CurlingDuel) drives
        // the out-of-area + queue-area centre.
        public static readonly Vector3 Curling1_Body         = new Vector3(-103.171f, 0.338f, -68.133f);
        public static readonly Vector3 Curling1_Blade        = new Vector3(-104.220f, 0.821f, -65.815f);
        public static readonly Vector3 Curling2_Body         = new Vector3(-105.671f, 0.338f, -63.844f);
        public static readonly Vector3 Curling2_Blade        = new Vector3(-106.799f, 1.033f, -61.471f);
        public static readonly Vector3 Curling3_Body         = new Vector3(-103.687f, 0.338f, -61.493f);
        public static readonly Vector3 Curling3_Blade        = new Vector3(-102.689f, 1.033f, -63.923f);
        public static readonly Vector3 Curling4_Body         = new Vector3(-101.394f, 0.338f, -60.142f);
        public static readonly Vector3 Curling4_Blade        = new Vector3(-100.322f, 1.033f, -62.541f);

        // ── Curling — target house (button + outer-ring sample) ──
        // Captured in-world 2026-05-26 via /owp_coords.  Center is the
        // dartboard-style button at the heart of the house; Edge is one
        // sampled point on the outer ring used to derive HouseRadius.
        // The Y delta between the two (0.29 vs 1.502) is the capture
        // probe's stick-hover height — ignored for scoring (stones rest
        // on the sheet plane and XZ distance is what matters).
        // Center re-captured 2026-06-03 (Discord) to re-centre the house.
        public static readonly Vector3 CurlingHouseCenter    = new Vector3(-115.133f, 0.29f, -39.17321f);
        public static readonly Vector3 CurlingHouseEdge      = new Vector3(-116.876f, 1.502f, -36.646f);

        // ── Darts — eight thrower stand positions ──
        // Captured 2026-05-28 (Discord) as 4 (body, blade) pairs.  The
        // "blade" coords are ALSO body-teleport spots, not a blade
        // reference — so all eight are interchangeable body landing
        // positions, used to spread up to 4 lobby-launched participants
        // across distinct slots (no stacking).  The legacy
        // DartsDuel.ThrowSpotA / ThrowSpotB stays in DartsDuel.cs for
        // the chat /darts 1v1 team-aligned path (Blue → A, Red → B).
        public static readonly Vector3 Darts1_Body            = new Vector3(-91.638f,  0.338f, -71.815f);
        public static readonly Vector3 Darts1_Blade           = new Vector3(-91.079f,  1.436f, -69.026f);
        public static readonly Vector3 Darts2_Body            = new Vector3(-84.006f,  0.338f, -72.154f);
        public static readonly Vector3 Darts2_Blade           = new Vector3(-84.312f,  1.490f, -69.399f);
        public static readonly Vector3 Darts3_Body            = new Vector3(-86.642f,  0.338f, -68.243f);
        public static readonly Vector3 Darts3_Blade           = new Vector3(-89.358f,  1.259f, -68.268f);
        public static readonly Vector3 Darts4_Body            = new Vector3(-86.597f,  0.338f, -73.115f);
        public static readonly Vector3 Darts4_Blade           = new Vector3(-89.311f,  1.259f, -72.999f);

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

        // ── League Races 2-4 — four start slots each ──
        public static readonly Vector3 LeagueRace2A_Body     = new Vector3(   9.000f, 1.000f,   0.500f);
        public static readonly Vector3 LeagueRace2B_Body     = new Vector3(   3.750f, 1.000f,   0.500f);
        public static readonly Vector3 LeagueRace2C_Body     = new Vector3(  -2.110f, 1.000f,   0.500f);
        public static readonly Vector3 LeagueRace2D_Body     = new Vector3(  -7.960f, 1.000f,   0.500f);
        public static readonly Vector3 LeagueRace3A_Body     = new Vector3(   0.760f, 1.000f,  51.570f);
        public static readonly Vector3 LeagueRace3B_Body     = new Vector3(   4.990f, 1.000f,  55.590f);
        public static readonly Vector3 LeagueRace3C_Body     = new Vector3(   9.310f, 1.000f,  61.370f);
        public static readonly Vector3 LeagueRace3D_Body     = new Vector3(  14.060f, 1.000f,  68.780f);
        public static readonly Vector3 LeagueRace4A_Body     = new Vector3( 231.000f, 5.000f, 125.500f);
        public static readonly Vector3 LeagueRace4B_Body     = new Vector3( 236.020f, 5.000f, 124.000f);
        public static readonly Vector3 LeagueRace4C_Body     = new Vector3( 239.360f, 5.000f, 123.000f);
        public static readonly Vector3 LeagueRace4D_Body     = new Vector3( 243.200f, 5.000f, 122.000f);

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

        // ── Restaurant / Cabins ──
        public static readonly Vector3 Restaurant_Body       = new Vector3(-118.650f, 4.000f, 145.795f);
        public static readonly Vector3 Cabins_Body           = new Vector3(-172.270f, 1.000f,  24.400f);
    }
}
