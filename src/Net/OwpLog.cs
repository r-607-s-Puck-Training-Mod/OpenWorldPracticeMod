using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Logging shim for the ported wrapped-position stack.
    ///
    /// CompetitiveAdjustments routes these through its ConfigManager, which OpenWorld has no
    /// equivalent of. Keeping the call sites identical means the two copies of the wrap code
    /// stay diffable, which matters because fixes have historically flowed both ways between
    /// these projects.
    /// </summary>
    internal static class OwpLog
    {
        public static void Info(string message) => Debug.Log("[OWP] " + message);
        public static void Dbg(string message) => Debug.Log("[OWP] " + message);
    }
}
