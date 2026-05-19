using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using System.Collections.Generic;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Lets two or more players claim the same <see cref="PlayerPosition"/> at
    /// once, so an open-world practice server can have arbitrary numbers of
    /// e.g. centers / goalies spawning side-by-side instead of being capped
    /// at one player per slot.
    ///
    /// Two surgical patches, both server-side and gated on <see cref="ModPresence"/>:
    ///
    ///   1. <c>PlayerPosition.get_IsClaimed</c> — return <c>false</c>.
    ///      Bypasses the <c>if (position.IsClaimed)</c> gate in
    ///      <c>StandardGameMode.OnPlayerRequestPosition</c> (line 493 of the
    ///      decompile) so every request falls through to the
    ///      <c>else if (position.Team == player.Team) { Server_Claim(...) }</c>
    ///      branch.  Also collapses the UI "claimed" highlight in
    ///      <see cref="UIPositionSelect"/> — visually correct since the slot
    ///      is no longer exclusive.
    ///
    ///   2. <c>PlayerController.Event_Everyone_OnPlayerPositionClaimedByPlayerChanged</c>
    ///      — keep the "new claimer ← position" back-link write but skip the
    ///      "old claimer ← null" reset.  Vanilla's reset assumes single-owner
    ///      semantics: when B claims a position A already has, A's
    ///      <c>PlayerPositionReference</c> gets cleared, which would
    ///      yank A out the instant B picks the same slot.  Suppressing the
    ///      reset preserves every existing claimer's pointer; the per-player
    ///      back-link is what actually drives the spawn point in
    ///      <c>StandardGameMode.OnPlayerPhaseChanged → PlayerPhase.Play</c>.
    ///
    /// Deselect path: pressing the Position Select keybind on the client
    /// would normally clear a player's back-link via Server_Unclaim's chain,
    /// but with multi-claim the chain doesn't reliably reset the requester
    /// (they may not be the position's last claimer).  A postfix on
    /// <c>StandardGameMode&lt;TConfig&gt;.OnPlayerRequestPositionSelect</c>
    /// (patched on each closed type from <see cref="GameModeManager"/>'s
    /// dictionary — currently Public + Competitive configs) clears the
    /// requester's own <c>PlayerPositionReference</c> directly so they can
    /// re-pick a slot without their old position re-spawning them.
    /// </summary>
    public static class UnlimitedSpawnsPatch
    {
        private const string HARMONY_ID = "openworldpractice.unlimitedspawns";

        private static Harmony _harmony;
        private static bool _patched;

        public static void Enable()
        {
            if (_patched) return;

            try
            {
                if (_harmony == null)
                    _harmony = new Harmony(HARMONY_ID);

                var isClaimedGetter = AccessTools.PropertyGetter(typeof(PlayerPosition), "IsClaimed");
                if (isClaimedGetter == null)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: PlayerPosition.IsClaimed getter not found.");
                    return;
                }
                _harmony.Patch(isClaimedGetter,
                    prefix: new HarmonyMethod(typeof(UnlimitedSpawnsPatch), nameof(IsClaimedPrefix)));

                var backlinkHandler = AccessTools.Method(typeof(PlayerController),
                    "Event_Everyone_OnPlayerPositionClaimedByPlayerChanged");
                if (backlinkHandler == null)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: PlayerController back-link handler not found.");
                    return;
                }
                _harmony.Patch(backlinkHandler,
                    prefix: new HarmonyMethod(typeof(UnlimitedSpawnsPatch), nameof(BacklinkHandlerPrefix)));

                PatchPositionSelectPostfix();

                _patched = true;
                Debug.Log("[OWP] UnlimitedSpawnsPatch: multi-claim enabled (2+ players per position).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] UnlimitedSpawnsPatch patch failed: " + ex.Message);
            }
        }

        public static void Disable()
        {
            if (_harmony != null)
            {
                try { _harmony.UnpatchSelf(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] UnlimitedSpawnsPatch UnpatchSelf failed: " + ex.Message); }
                _harmony = null;
            }
            _patched = false;
        }

        // Harmony prefix on PlayerPosition.get_IsClaimed.  Returning false from
        // the prefix and writing __result short-circuits the original getter.
        // ReSharper disable once UnusedMember.Global
        // ReSharper disable once InconsistentNaming
        public static bool IsClaimedPrefix(ref bool __result)
        {
            __result = false;
            return false;
        }

        // Replaces the vanilla handler body.  We need server-only behaviour
        // identical to the original except the "old claimer → reset" branch
        // is dropped.  Returning false skips the original.
        // ReSharper disable once UnusedMember.Global
        public static bool BacklinkHandlerPrefix(PlayerController __instance, Dictionary<string, object> message)
        {
            try
            {
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                    return false;

                // PlayerController.player is private; pull it via the
                // field-cached reflection helper so we don't have to
                // re-reflect on every event.
                Player owner = GetPrivatePlayer(__instance);
                if (owner == null) return false;

                Player newClaimer = (Player)message["newClaimedByPlayer"];
                if (newClaimer != owner) return false;

                PlayerPosition pos = (PlayerPosition)message["playerPosition"];
                if (pos == null || pos.NetworkObject == null) return false;

                owner.PlayerPositionReference.Value = new NetworkObjectReference(pos.NetworkObject);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] UnlimitedSpawnsPatch BacklinkHandlerPrefix error: " + ex.Message);
            }
            return false;
        }

        // PlayerController stores its owning Player as a private field — we
        // need it to gate the back-link write.  Cache the FieldInfo so the
        // hot path doesn't re-reflect.  Field name comes from the decompile
        // (PlayerController.cs declares "private Player player;").
        private static System.Reflection.FieldInfo _playerField;
        private static Player GetPrivatePlayer(PlayerController controller)
        {
            if (_playerField == null)
            {
                _playerField = AccessTools.Field(typeof(PlayerController), "player");
                if (_playerField == null) return null;
            }
            return _playerField.GetValue(controller) as Player;
        }

        // ── Position-Select postfix ────────────────────────────────────
        //
        // Patch the closed generic types directly.  StandardGameMode<TConfig>
        // is generic and the OnPlayerRequestPositionSelect override lives in
        // that generic class, so each closed instantiation is a separate
        // method as far as Harmony is concerned.  GameModeManager registers
        // exactly Public + Competitive configs (Puck.decompiled.cs:40-46);
        // patch both.

        private static void PatchPositionSelectPostfix()
        {
            var postfix = new HarmonyMethod(typeof(UnlimitedSpawnsPatch),
                                             nameof(PositionSelectPostfix));

            // Resolve the closed types via reflection so the mod assembly
            // doesn't have to bind a hard reference to PublicGameModeConfig /
            // CompetitiveGameModeConfig at compile time.  Falls back to a
            // logged warning if a config type goes missing in a future Puck
            // build; the other patches still take effect.
            var standardOpen = typeof(StandardGameMode<>);
            var configTypeNames = new[]
            {
                "PublicGameModeConfig",
                "CompetitiveGameModeConfig",
            };

            foreach (var configName in configTypeNames)
            {
                Type cfgType = AccessTools.TypeByName(configName);
                if (cfgType == null)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: " + configName
                                     + " not found — multi-claim deselect inactive for that game mode.");
                    continue;
                }

                Type closed;
                try { closed = standardOpen.MakeGenericType(cfgType); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: could not close StandardGameMode<"
                                     + cfgType.Name + ">: " + ex.Message);
                    continue;
                }

                var method = AccessTools.Method(closed,
                    "OnPlayerRequestPositionSelect",
                    new[] { typeof(Player) });
                if (method == null)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: OnPlayerRequestPositionSelect not found on "
                                     + closed.Name + ".");
                    continue;
                }

                try
                {
                    _harmony.Patch(method, postfix: postfix);
                    Debug.Log("[OWP] UnlimitedSpawnsPatch: postfixed OnPlayerRequestPositionSelect on "
                              + closed.Name + ".");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] UnlimitedSpawnsPatch: postfix install failed on "
                                     + closed.Name + ": " + ex.Message);
                }
            }
        }

        // ReSharper disable once UnusedMember.Global
        public static void PositionSelectPostfix(Player player)
        {
            try
            {
                if (player == null) return;
                if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer) return;

                // Only clear the back-link when the original method actually
                // transitioned the player into PositionSelect.  Mirrors the
                // CanPlayerEnterPhase guard inside the original — without it
                // we'd nuke the player's slot even on no-op requests (e.g.,
                // pressing the key while already in PositionSelect).
                if (player.Phase != PlayerPhase.PositionSelect) return;

                if (player.PlayerPositionReference != null)
                    player.PlayerPositionReference.Value = default(NetworkObjectReference);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] UnlimitedSpawnsPatch PositionSelectPostfix error: " + ex.Message);
            }
        }
    }
}
