namespace MyPuckMod.Lobby
{
    /// <summary>
    /// Activity flavour each lobby targets.  Drives capacity, launch
    /// dispatch, and the UI label.  Sized as a byte for compact CMM
    /// snapshots — must stay &lt; 255.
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
        // Every activity now supports 1-4 players — the user wants to
        // be able to practice solo OR run a 4-way duel from any lobby.
        public static int MaxMembers(this LobbyKind k) => 4;
        public static int MinMembers(this LobbyKind k) => 1;

        public static string DisplayName(this LobbyKind k)
        {
            switch (k)
            {
                case LobbyKind.DartsDuel:    return "Darts Duel";
                case LobbyKind.SkeeballDuel: return "Skeeball";
                case LobbyKind.CurlingDuel:  return "Curling";
                case LobbyKind.TimeTrial:    return "Time Trial";
                default:                     return k.ToString();
            }
        }
    }
}
