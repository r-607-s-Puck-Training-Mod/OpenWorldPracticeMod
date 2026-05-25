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
        public static int MaxMembers(this LobbyKind k)
        {
            switch (k)
            {
                case LobbyKind.DartsDuel:    return 2;
                case LobbyKind.SkeeballDuel: return 2;
                case LobbyKind.CurlingDuel:  return 4;
                case LobbyKind.TimeTrial:    return 4;
                default:                     return 2;
            }
        }

        public static int MinMembers(this LobbyKind k)
        {
            switch (k)
            {
                case LobbyKind.DartsDuel:    return 2; // Blue+Red required
                case LobbyKind.SkeeballDuel: return 1;
                case LobbyKind.CurlingDuel:  return 2;
                case LobbyKind.TimeTrial:    return 1;
                default:                     return 2;
            }
        }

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
