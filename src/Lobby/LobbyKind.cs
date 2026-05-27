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
    }

    public static class LobbyKindExtensions
    {
        // Every activity supports 1-4 players: solo practice up to a
        // 4-way duel.  Per-kind override would live here if it diverged.
        public static int MaxMembers(this LobbyKind k) => 4;
        public static int MinMembers(this LobbyKind k) => 1;

        public static string DisplayName(this LobbyKind k)
        {
            switch (k)
            {
                case LobbyKind.DartsDuel:    return "Darts Minigame";
                case LobbyKind.SkeeballDuel: return "Skeeball";
                case LobbyKind.CurlingDuel:  return "Curling";
                case LobbyKind.TimeTrial:    return "Time Trial";
                default:                     return k.ToString();
            }
        }
    }
}
