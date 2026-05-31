using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Tiny helpers around NetworkManager.Singleton so the rest of the mod can ask
    /// "am I a server / a client / a dedicated headless server" without having to
    /// repeat null checks everywhere.
    /// </summary>
    public static class NetworkRoles
    {
        public static bool IsServer
        {
            get
            {
                var nm = NetworkManager.Singleton;
                return nm != null && nm.IsServer;
            }
        }

        public static bool IsClient
        {
            get
            {
                var nm = NetworkManager.Singleton;
                return nm != null && nm.IsClient;
            }
        }

        public static bool IsHost
        {
            get
            {
                var nm = NetworkManager.Singleton;
                return nm != null && nm.IsHost;
            }
        }

        /// <summary>True only on a headless dedicated server (batchmode, no client UI).</summary>
        public static bool IsDedicatedServer => ApplicationManager.IsDedicatedGameServer;

        /// <summary>
        /// True for clients that should render visuals.  This is anyone who is a
        /// client (host included) but NOT a headless dedicated server — there is
        /// no point spawning visual meshes on a server with no display.
        /// </summary>
        public static bool ShouldRenderVisuals => IsClient && !IsDedicatedServer;

        /// <summary>
        /// The local player's body transform, or null if not resolvable yet
        /// (no NetworkManager / PlayerManager, or the body hasn't spawned).
        /// Used by the world-dressing effects (snow, street lamps) and the
        /// idle-location HUD to follow the local player.
        /// </summary>
        public static Transform LocalPlayerBody()
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null) return null;
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                if (pm == null) return null;
                var p = pm.GetPlayerByClientId(nm.LocalClientId);
                return p != null && p.PlayerBody != null ? p.PlayerBody.transform : null;
            }
            catch { return null; }
        }
    }
}
