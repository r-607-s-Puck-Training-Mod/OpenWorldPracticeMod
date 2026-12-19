namespace MyPuckMod.Lobby
{
    /// <summary>
    /// Activity flavour each lobby targets.  Drives capacity, launch
    /// dispatch, and the UI label.  Sized as a byte for compact CMM
    /// snapshots.
    /// </summary>
    public enum LobbyKind : byte
    {
        DartsDuel    = 0,
        SkeeballDuel = 1,
        CurlingDuel  = 2,
        TimeTrial    = 3,
        Parkour      = 4,
        PuckOff      = 5,
        Pucklympics  = 6,
    }

    public static class LobbyKindExtensions
    {
        // Every activity supports 1-4 players, except Pucklympics (up to 8).
        // Puck Off is team-vs-team, so it needs at least two players.
        public static int MaxMembers(this LobbyKind k) => k == LobbyKind.Pucklympics ? 8 : 4;
        public static int MinMembers(this LobbyKind k) => k == LobbyKind.PuckOff ? 2 : 1;

        // Pucklympics lobbies are joined by invite only.
        public static bool InviteOnly(this LobbyKind k) => k == LobbyKind.Pucklympics;

        public static string DisplayName(this LobbyKind k)
        {
            switch (k)
            {
                case LobbyKind.DartsDuel:    return "Darts Minigame";
                case LobbyKind.SkeeballDuel: return "Skeeball";
                case LobbyKind.CurlingDuel:  return "Curling";
                case LobbyKind.TimeTrial:    return "Time Trial";
                case LobbyKind.Parkour:      return "Parkour";
                case LobbyKind.PuckOff:      return "Puck Off";
                case LobbyKind.Pucklympics:  return "Pucklympics";
                default:                     return k.ToString();
            }
        }
    }
}
