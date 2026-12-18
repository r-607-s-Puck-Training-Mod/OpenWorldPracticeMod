using System;
using System.Collections;
using System.Collections.Generic;
using MyPuckMod.Net;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod
{
    /// <summary>
    /// Server-authoritative per-player puck + config manager.  Each connected
    /// player gets a single Puck spawned once and reused for every bind event
    /// — puck actions teleport + set velocity on that same puck rather than
    /// spawning a fresh one.  This is the pattern that works on dedicated
    /// servers: the client sends a chat command, the server runs the action
    /// on that player's puck, and the game's existing Rigidbody sync replicates
    /// state to every client.
    ///
    /// Also owns the per-player <see cref="ConfigPreset"/> state — replacing
    /// the older per-player puck-size preference.  The preset governs the
    /// player's own skater body / stick / puck values (see <see cref="ConfigPresets"/>).
    /// Other players' visuals (puck scale) are derived from the preset and
    /// broadcast over the <c>OWPMOD/ConfigPreset</c> CMM message so remote
    /// clients render each puck at the owner's chosen size.
    /// </summary>
    public static class PerPlayerConfigManager
    {
        // clientId -> Puck.  Keyed on NetworkManager's OwnerClientId (the
        // same id used by PlayerManager.GetPlayerByClientId and by chat RPCs).
        private static readonly Dictionary<ulong, Puck> _pucks = new Dictionary<ulong, Puck>();

        // Per-player saved spawn point (CTRL+Tab → CTRL+Caps equivalent).
        private static readonly Dictionary<ulong, Vector3>   _savedPos = new Dictionary<ulong, Vector3>();
        private static readonly Dictionary<ulong, Quaternion> _savedRot = new Dictionary<ulong, Quaternion>();
        internal static readonly Vector3 OpenWorldSpawnPosition = new Vector3(0f, 1.5f, 0f);

        // Per-player config preset.  Sourced from each client's
        // OWPKeybindConfig.Preset, sent server-side via /owp_config.
        // Survives the player's puck respawning (team switch etc.) so they
        // don't have to re-send on every body spawn.  Cleared on disconnect.
        private static readonly Dictionary<ulong, ConfigPreset> _configPresets = new Dictionary<ulong, ConfigPreset>();

        // Per-player Custom preset values (the user-tunable bundle).  Only
        // populated for clients whose Preset is ConfigPreset.Custom; sent
        // server-side via the OWPMOD/CustomConfig CMM message whenever the
        // user changes a slider.  PresetForBody / PresetForStick / etc.
        // consult this dict (via GetCustomValuesFor) when the player's
        // preset is Custom, instead of the static Ponce/PHL constants.
        private static readonly Dictionary<ulong, PresetValues> _customValues = new Dictionary<ulong, PresetValues>();

        // Client-side: scales received via OWPMOD/ConfigPreset for pucks that
        // hadn't yet appeared in PuckManager.GetPucks() at the moment of
        // arrival.  We hook Event_Everyone_OnPuckSpawned and drain matching
        // entries when the puck eventually spawns locally.  Without this,
        // the race between the puck's NetworkObject sync and our CMM preset
        // broadcast meant remote players sometimes never saw resized pucks.
        // We store the scale directly (not the preset enum) because for
        // Custom presets the scale is per-owner and can't be derived
        // remotely from the enum alone — the server sends the scale inline.
        private static readonly Dictionary<ushort, float> _pendingClientScales = new Dictionary<ushort, float>();

        private static Action<PuckSpawned> _onPuckSpawned;
        private static Action<PlayerBodySpawned> _onPlayerBodySpawned;
        private static Action<PlayerBodyDespawned> _onPlayerBodyDespawned;
        private static Action<PlayerDespawned> _onPlayerRemoved;
        private static Action<SceneLoaded> _onSceneLoaded;
        private static Action<StickSpawned> _onStickSpawned;
        private static bool _hooked;

        // ── Lifecycle ──────────────────────────────────────────────────

        public static void Initialize()
        {
            if (_hooked) return;
            // Track CHARACTER lifecycle, not connection lifecycle: a player
            // with no character (TeamSelect / Spectator / between phases)
            // shouldn't have a puck floating around, and switching teams
            // should give them a fresh puck with their new character.
            // OnPlayerRemoved stays as a belt-and-suspenders cleanup for the
            // dict in case body-despawn is missed during a hard disconnect.
            _onPlayerBodySpawned   = OnPlayerBodySpawned;
            _onPlayerBodyDespawned = OnPlayerBodyDespawned;
            _onPlayerRemoved       = OnPlayerRemoved;
            _onSceneLoaded         = OnSceneLoaded;
            _onPuckSpawned         = OnPuckSpawnedEverywhere;
            _onStickSpawned        = OnStickSpawnedEverywhere;
            EventManager.Subscribe(_onPlayerBodySpawned);
            EventManager.Subscribe(_onPlayerBodyDespawned);
            EventManager.Subscribe(_onPlayerRemoved);
            EventManager.Subscribe(_onSceneLoaded);
            EventManager.Subscribe(_onPuckSpawned);
            EventManager.Subscribe(_onStickSpawned);
            _hooked = true;

            // Bootstrap: if the mod is enabled MID-SESSION (player already
            // on-server with a spawned character), the events above will
            // never fire for them.  Sweep PlayerManager once on Initialize
            // so existing players also get their puck.
            if (NetworkRoles.IsServer)
            {
                var pm = GameApi.Players;
                if (pm != null)
                {
                    foreach (var p in pm.GetPlayers())
                    {
                        if (p == null) continue;
                        if (p.IsReplay) continue;
                        if (p.PlayerBody != null && p.IsCharacterSpawned)
                            EnsurePuckFor(p);
                    }
                }
            }

            Debug.Log("[OWP] PerPlayerConfigManager initialized.");
        }

        public static void Shutdown()
        {
            if (!_hooked) return;
            EventManager.Unsubscribe(_onPlayerBodySpawned);
            EventManager.Unsubscribe(_onPlayerBodyDespawned);
            EventManager.Unsubscribe(_onPlayerRemoved);
            EventManager.Unsubscribe(_onSceneLoaded);
            EventManager.Unsubscribe(_onPuckSpawned);
            EventManager.Unsubscribe(_onStickSpawned);
            _hooked = false;

            // Server: despawn every tracked puck.  TryDespawn fetches its
            // own PuckManager and falls back to NetworkObject.Despawn if the
            // singleton is already gone — no outer null-check needed.
            if (NetworkRoles.IsServer)
            {
                foreach (var kvp in _pucks)
                {
                    if (kvp.Value != null) TryDespawn(kvp.Value);
                }
            }

            _pucks.Clear();
            _savedPos.Clear();
            _savedRot.Clear();
            _configPresets.Clear();
            _customValues.Clear();
            _pendingClientScales.Clear();
        }

        // ── Player lifecycle hooks ─────────────────────────────────────

        /// <summary>
        /// Character spawned → give that player a puck.  Fires every time a
        /// player transitions into <c>PlayerPhase.Play</c> (initial join after
        /// position pick, team-switch back to a team slot, post-goal respawn
        /// inside Public mode etc.).  Idempotent via <see cref="EnsurePuckFor"/>.
        ///
        /// Deferred a few physics ticks: this event fires from
        /// <c>PlayerBody.OnNetworkPostSpawn</c> the same frame the body is
        /// Instantiate'd at the team slot.  At that instant the body's
        /// transform.position is still the slot's literal Y — physics
        /// hasn't yet pushed it up onto the open-world platform it should
        /// be standing on.  Spawning a puck from that pre-settle position
        /// landed it below the platform.  Waiting ~5 frames lets Unity's
        /// solver place the body on the actual ground, so the spawn-pos
        /// math reads the right Y.
        /// </summary>
        private static void OnPlayerBodySpawned(PlayerBodySpawned message)
        {
            var body = message.PlayerBody;
            if (body == null) return;

            // Puck-vs-player collision lock — applied on BOTH server
            // and client (the server tracks Pucks; the client tracks
            // NetworkObjectIds replicated via CMM_PUCK_LOCK).  Runs
            // before the server-only gate so a pure client connecting
            // mid-curling-round gets the locks applied to its
            // freshly-spawned body too.
            try { PuckPlayerCollisionLock.ApplyToNewBody(body); }
            catch (System.Exception ex)
            {
                Debug.LogWarning("[OWP] PuckPlayerCollisionLock.ApplyToNewBody failed: " + ex.Message);
            }

            // Re-assert THIS client's saved config preset whenever our own
            // avatar spawns.  Starting a fresh match / re-entering the world
            // can reuse the same NetworkManager: that fires
            // Event_Everyone_OnPlayerRemoved for the previous Player object
            // (which runs _configPresets.Remove) while ModPresence stays
            // Active, so Activate()'s one-time join push never re-runs and
            // the next puck spawns Vanilla even though the panel still shows
            // the chosen preset.  Re-pushing here keeps the preset alive
            // across session re-inits.  No-op on Vanilla (the helper
            // self-gates) and on non-modded servers.  Host short-circuits to
            // a local SetPreset; pure clients send over CMM.  Runs BEFORE the
            // server-only gate so pure clients re-push too, and the 5-frame
            // settle in EnsurePuckForAfterSettle means the host's synchronous
            // SetPreset lands before the puck spawns.
            try
            {
                var nm = NetworkManager.Singleton;
                if (ModPresence.Active && nm != null && body.OwnerClientId == nm.LocalClientId)
                {
                    OpenWorldNetworkSync.SendOwnCustomConfigIfActive();
                    OpenWorldNetworkSync.SendOwnConfigPresetIfNotVanilla();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Local config preset re-push on body spawn failed: " + ex.Message);
            }

            if (!NetworkRoles.IsServer) return;

            // PlayerBody.Player is set by the time this event fires (game wires
            // it in PlayerBody.OnNetworkSpawn before broadcasting the event).
            Player player = body.Player;
            if (player == null) return;
            if (player.IsReplay) return;

            var pab = PuckAttackBehaviour.Instance;
            if (pab != null && pab.isActiveAndEnabled)
                pab.StartCoroutine(EnsurePuckForAfterSettle(player));
            else
            {
                if (OpenWorldNetworkSync.ServerOpenWorldActive && body.transform.position.y < 1f)
                    TeleportToOpenWorldSpawn(player);
                EnsurePuckFor(player);
            }

            // (Server-side late-joiner branch.)  Server has its own
            // _locked HashSet; ApplyToNewBody at the top of this
            // method already handled the server-side application.
        }

        private static IEnumerator EnsurePuckForAfterSettle(Player player)
        {
            // Let the game finish assembling the character before correcting
            // its vanilla rink spawn. Then give physics a few frames to settle
            // the body on the open-world platform before spawning its puck.
            for (int i = 0; i < 3; i++)
                yield return null;

            if (player == null) yield break;
            if (player.IsReplay) yield break;
            if (!NetworkRoles.IsServer) yield break;
            if (player.PlayerBody == null) yield break;

            if (OpenWorldNetworkSync.ServerOpenWorldActive && player.PlayerBody.transform.position.y < 1f)
            {
                Vector3 before = player.PlayerBody.transform.position;
                if (!TeleportToOpenWorldSpawn(player))
                {
                    Debug.LogWarning("[OWP] Could not redirect client " + player.OwnerClientId
                                     + " to the open-world spawn.");
                }
                else
                {
                    yield return null;
                    if (player == null || player.PlayerBody == null) yield break;

                    Debug.Log("[OWP] Spawn correction pose for client " + player.OwnerClientId
                              + ": from=" + before
                              + " to=" + player.PlayerBody.transform.position
                              + " rotation=" + player.PlayerBody.transform.rotation + ".");

                    var synchronizedObjectManager = GameApi.Find<SynchronizedObjectManager>();
                    if (synchronizedObjectManager == null)
                    {
                        Debug.LogWarning("[OWP] Could not force a synchronized-object snapshot after spawn correction.");
                    }
                    else
                    {
                        synchronizedObjectManager.Server_ForceSynchronizeClientId(player.OwnerClientId);
                        Debug.Log("[OWP] Forced synchronized-object snapshot for client "
                                  + player.OwnerClientId + " after spawn correction.");
                    }
                }
            }

            for (int i = 0; i < 1; i++)
                yield return null;

            if (player == null) yield break;
            if (player.IsReplay) yield break;
            if (!NetworkRoles.IsServer) yield break;
            if (player.PlayerBody == null) yield break;

            EnsurePuckFor(player);
        }

        /// <summary>
        /// Character despawned → take their puck with them.  Fires on every
        /// transition out of <c>PlayerPhase.Play</c>: deliberate team switch,
        /// going to Spectator, the brief PositionSelect window during a goal
        /// celebration, or a hard disconnect.  Spawn point is preserved so a
        /// re-join puts them back where they were.
        /// </summary>
        private static void OnPlayerBodyDespawned(PlayerBodyDespawned message)
        {
            if (!NetworkRoles.IsServer) return;
            var body = message.PlayerBody;
            if (body == null) return;

            // OwnerClientId on the PlayerBody NetworkBehaviour survives even
            // after Player.PlayerBody has been cleared, so it's the most
            // reliable key for the despawn callback.
            ulong id = body.OwnerClientId;
            if (_pucks.TryGetValue(id, out var puck) && puck != null)
            {
                // Prune the puck snapshot too — same body-despawn event is
                // the signal that this client's avatar (and its puck) is
                // going away.  Done before TryDespawn so the puck pointer
                // is still valid for the GetInstanceID call.
                try { PlayerConfigPatches.DropPuckSnapshot(puck.GetEntityId()); }
                catch { }
                TryDespawn(puck);
            }
            _pucks.Remove(id);

            // Prune snapshot entries for the body / its Movement /
            // VelocityLean / Stick / StickPositioner.  Without this the
            // patch dicts accumulate dead instance-id entries across a
            // long session.  Safe to call even if entries don't exist.
            try
            {
                EntityId bodyId = body.GetEntityId();
                PlayerConfigPatches.DropBodySnapshot(bodyId);
                PlayerBody_FixedUpdate_Patch.DropSnapshot(bodyId);
                if (body.Movement != null)
                    Movement_FixedUpdate_Patch.DropSnapshot(body.Movement.GetEntityId());
                if (body.VelocityLean != null)
                    VelocityLean_FixedUpdate_Patch.DropSnapshot(body.VelocityLean.GetEntityId());

                // Stick + StickPositioner live on the Player object — body
                // despawn is followed shortly by stick despawn, so we can
                // resolve the player via PlayerBody.Player while it's still
                // alive.  If it's already nulled out, OnPlayerRemoved will
                // catch the stragglers.
                var player = body.Player;
                if (player != null)
                {
                    if (player.Stick != null)
                        PlayerConfigPatches.DropStickSnapshot(player.Stick.GetEntityId());
                    if (player.StickPositioner != null)
                        StickPositioner_FixedUpdate_Patch.DropSnapshot(player.StickPositioner.GetEntityId());
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPlayerBodyDespawned snapshot prune failed: " + ex.Message);
            }
        }

        // Scene reload destroys all spawned Pucks.  Our dict would otherwise
        // accumulate Unity-null entries forever — EnsurePuckFor's null check
        // means lookups still re-spawn correctly, but the dict grows
        // monotonically over a long session.  Wipe it on scene change so the
        // table reflects reality.  Saved spawn points are *not* cleared:
        // PlayerPosition transforms live in the next scene's hierarchy and
        // SetSpawnPoint captures positions in world space — survivable.
        private static void OnSceneLoaded(SceneLoaded message)
        {
            // Pending client-side scales are keyed by puck NetworkObjectId,
            // which doesn't survive a scene reload — any entry parked here
            // was waiting for a puck that's now gone.  Wipe wholesale on
            // every scene change to keep this dict bounded.  Without this,
            // combined with the ushort truncation of puck IDs, a stale
            // entry could even apply to an unrelated future puck whose ID
            // wraps to the same value.
            if (_pendingClientScales.Count > 0)
                _pendingClientScales.Clear();

            if (_pucks.Count == 0) return;
            int dropped = 0;
            // Drop only Unity-null entries.  Live pucks across scene reloads
            // are rare (scene reload generally destroys NetworkObjects) but
            // not impossible on host migration; leave those alone.
            var stale = new List<ulong>();
            foreach (var kvp in _pucks)
                if (kvp.Value == null) stale.Add(kvp.Key);
            foreach (var id in stale) { _pucks.Remove(id); dropped++; }
            if (dropped > 0)
                Debug.Log("[OWP] PerPlayerConfigManager: dropped " + dropped + " stale puck entries on scene load.");
        }

        private static void OnPlayerRemoved(PlayerDespawned message)
        {
            if (!NetworkRoles.IsServer) return;
            Player player = message.Player;
            if (player == null) return;

            ulong id = player.OwnerClientId;
            if (_pucks.TryGetValue(id, out var puck) && puck != null)
                TryDespawn(puck);
            _pucks.Remove(id);
            _savedPos.Remove(id);
            _savedRot.Remove(id);
            _configPresets.Remove(id);
            _customValues.Remove(id);
        }

        // ── Puck accessors ─────────────────────────────────────────────

        /// <summary>
        /// Non-spawning lookup of the puck currently owned by this
        /// player.  Returns null if no puck has been spawned yet OR
        /// the previously-spawned puck has been destroyed (Unity-null).
        /// Server-only.  Used by DartsDuel.SwitchTurn to release any
        /// puck currently stuck to the dartboard without triggering a
        /// fresh spawn from <see cref="EnsurePuckFor"/>.
        /// </summary>
        public static Puck TryGetPuck(Player player)
        {
            if (!NetworkRoles.IsServer || player == null) return null;
            if (_pucks.TryGetValue(player.OwnerClientId, out var puck) && puck != null)
                return puck;
            return null;
        }

        /// <summary>
        /// Reverse lookup: given a puck (e.g. the one that just fired
        /// a trigger), find which player owns it.  Server-only.
        /// Returns false if the puck isn't in the per-player registry
        /// — common case for face-off / vanilla pucks.
        /// </summary>
        public static bool TryGetPuckOwner(Puck puck, out ulong clientId)
        {
            clientId = 0;
            if (!NetworkRoles.IsServer || puck == null) return false;
            foreach (var kv in _pucks)
            {
                if (kv.Value == puck) { clientId = kv.Key; return true; }
            }
            return false;
        }

        /// <summary>
        /// Returns (and lazily spawns) the puck owned by this player on the
        /// server.  Returns null on clients or if spawning failed.
        /// </summary>
        public static Puck EnsurePuckFor(Player player)
        {
            if (!NetworkRoles.IsServer || player == null) return null;
            ulong id = player.OwnerClientId;

            if (_pucks.TryGetValue(id, out var existing) && existing != null)
                return existing;

            var pm = GameApi.Find<PuckManager>();
            if (pm == null)
            {
                Debug.LogWarning("[OWP] PuckManager not available — cannot spawn per-player puck.");
                return null;
            }

            // Spawn at the same place /owp_spawn would put the puck — 2.1 m
            // in front of the player, raycast to ground, +0.2 Y.  Without
            // this, the body-spawned puck was popping out of the stick blade
            // (or buried at y=-5 if Stick wasn't ready yet), then on the
            // first /owp_spawn press it would teleport to the "in front"
            // position.  Same result, no popping.
            Vector3 spawnPos = ComputeSpawnInFrontPosition(player);

            Puck puck = GameApi.SpawnPuck(spawnPos, Quaternion.identity, false);
            if (puck == null) return null;

            if (puck.Rigidbody != null)
            {
                puck.Rigidbody.linearVelocity = Vector3.zero;
                puck.Rigidbody.angularVelocity = Vector3.zero;
            }

            // Attach PuckExtras eagerly at spawn rather than lazily on first
            // stick contact.  The cross-cutting last-touch gate (and the
            // CurlingDuel released-stone rule) read these fields from
            // scoring paths that can fire on the same frame as first
            // contact — lazy attach loses the race and the gate silently
            // fails-open.  Idempotent: GetComponent returns the existing
            // instance if something else added one already.
            if (puck.GetComponent<PuckExtras>() == null)
                puck.gameObject.AddComponent<PuckExtras>();

            _pucks[id] = puck;

            // If the owner is currently a participant in a non-trial
            // activity, re-mark the freshly-spawned puck so it
            // inherits the body-untouchable lock as soon as it
            // crosses out of the queue area.  Without this, hitting
            // /owp_spawn during skeeball / darts gave the player a
            // fresh puck that could be body-bumped by anyone.
            try
            {
                MyPuckMod.Lobby.LobbyKind? kind = null;
                if (DartsDuel.IsParticipant(id))         kind = MyPuckMod.Lobby.LobbyKind.DartsDuel;
                else if (SkeeballDuel.IsParticipant(id)) kind = MyPuckMod.Lobby.LobbyKind.SkeeballDuel;
                else if (CurlingDuel.IsParticipant(id))  kind = MyPuckMod.Lobby.LobbyKind.CurlingDuel;
                if (kind.HasValue)
                    PuckPlayerCollisionLock.MarkPuckForActivity(puck, kind.Value);
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] EnsurePuckFor activity-mark failed: " + ex.Message); }

            // Apply the player's preset.  ApplyPuckOneShot writes mass /
            // drag / maxSpeed / stickTensor (and snapshots originals for
            // a later restore on Vanilla switch).  This is the puck-spawn
            // application path — bug fix: Puck.OnNetworkPostSpawn fires
            // BEFORE _pucks is populated, so a Harmony patch on that hook
            // can't resolve the owner.  Apply explicitly here instead.
            //
            // Visual scale + broadcast only for non-Vanilla — Vanilla
            // pucks render at 1.0× and remote clients default to that.
            ConfigPreset preset = GetPresetFor(id);
            try { Net.PlayerConfigPatches.ApplyPuckOneShot(puck); }
            catch (Exception ex) { Debug.LogWarning("[OWP] ApplyPuckOneShot on spawn failed: " + ex.Message); }

            if (preset != ConfigPreset.Vanilla)
            {
                ApplyPuckScale(puck, ResolvedPuckScale(id, preset));
                try { Net.OpenWorldNetworkSync.BroadcastConfigPreset((ushort)puck.NetworkObjectId, preset); }
                catch (Exception ex) { Debug.LogWarning("[OWP] BroadcastConfigPreset on spawn failed: " + ex.Message); }
            }

            Debug.Log("[OWP] Spawned per-player puck for client " + id + " (preset=" + preset + ").");
            return puck;
        }

        /// <summary>Active preset for <paramref name="clientId"/>, or Vanilla if unset.</summary>
        public static ConfigPreset GetPresetFor(ulong clientId)
            => _configPresets.TryGetValue(clientId, out var p) ? p : ConfigPreset.Vanilla;

        /// <summary>
        /// User-authored values for <paramref name="clientId"/>'s Custom
        /// preset, or <c>null</c> if the client hasn't pushed any.  Patches
        /// fall back to vanilla behaviour when null (same as Vanilla preset).
        /// </summary>
        public static PresetValues GetCustomValuesFor(ulong clientId)
            => _customValues.TryGetValue(clientId, out var v) ? v : null;

        /// <summary>
        /// Server-side handler for <c>OWPMOD/CustomConfig</c>: stores the
        /// client's full custom-values bundle and, if their active preset
        /// is Custom, hot-applies the new values to their live avatar.
        /// </summary>
        public static void SetCustomValues(ulong clientId, PresetValues values)
        {
            if (!NetworkRoles.IsServer) return;
            if (values == null) return;
            _customValues[clientId] = values;

            // If this client is on Custom right now, the new values become
            // live immediately for body / stick / puck via the same path
            // SetPreset uses.  Otherwise the values sit until the user
            // switches to Custom.
            if (GetPresetFor(clientId) == ConfigPreset.Custom)
                ReapplyForClient(clientId, ConfigPreset.Custom);
        }

        /// <summary>
        /// Run the body / stick / puck one-shot apply helpers for the
        /// given client's current preset.  Extracted from SetPreset so
        /// SetCustomValues can also trigger a hot-apply when only the
        /// values changed (not the preset enum itself).
        /// </summary>
        private static void ReapplyForClient(ulong clientId, ConfigPreset preset)
        {
            var pm = GameApi.Players;
            var player = pm?.GetPlayerByClientId(clientId);
            if (player != null)
            {
                try { Net.PlayerConfigPatches.ApplyBodyOneShot(player.PlayerBody); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ApplyBodyOneShot reapply failed: " + ex.Message); }
                try { Net.PlayerConfigPatches.ApplyStickOneShot(player.Stick); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ApplyStickOneShot reapply failed: " + ex.Message); }
            }

            if (_pucks.TryGetValue(clientId, out var puck) && puck != null)
            {
                try { Net.PlayerConfigPatches.ApplyPuckOneShot(puck); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ApplyPuckOneShot reapply failed: " + ex.Message); }
                ApplyPuckScale(puck, ResolvedPuckScale(clientId, preset));
                try { Net.OpenWorldNetworkSync.BroadcastConfigPreset((ushort)puck.NetworkObjectId, preset); }
                catch (Exception ex) { Debug.LogWarning("[OWP] BroadcastConfigPreset reapply failed: " + ex.Message); }
            }
        }

        /// <summary>
        /// Resolved puck scale for a client — for Vanilla / Ponce / PHL
        /// this is the static value; for Custom it's pulled from the
        /// stored user values (falling back to 1.0× if the user hasn't
        /// pushed any yet).
        /// </summary>
        internal static float ResolvedPuckScale(ulong clientId, ConfigPreset preset)
        {
            if (preset == ConfigPreset.Custom)
            {
                var custom = GetCustomValuesFor(clientId);
                return custom != null ? custom.PuckScale : 1f;
            }
            return ConfigPresets.GetPuckScale(preset);
        }

        /// <summary>
        /// Server-side handler for <c>/owp_config &lt;preset&gt;</c>.  Stores
        /// the choice per-client, applies the derived puck scale to that
        /// player's existing puck if any, and broadcasts so other players'
        /// visuals match.  Selecting Vanilla also broadcasts so existing
        /// remote scale overrides get reset to 1.0×.
        /// </summary>
        public static void SetPreset(ulong clientId, ConfigPreset preset)
        {
            if (!NetworkRoles.IsServer) return;

            _configPresets[clientId] = preset;

            // Hot-swap: re-apply every per-player field for this client's
            // live avatar so the new preset takes effect immediately
            // without requiring a respawn.  ApplyXOneShot helpers handle
            // every direction (non-Vanilla → preset / custom values,
            // Vanilla → restore originals snapshotted at first-touch).
            // Movement / stamina / stickPositioner output / puck
            // speed-dependent drag are rewritten every FixedUpdate from
            // the preset, so those already pick up the change without an
            // explicit re-apply.
            ReapplyForClient(clientId, preset);

            if (_pucks.TryGetValue(clientId, out var p) && p != null)
                Debug.Log("[OWP] SetPreset: client " + clientId + " puck " + p.NetworkObjectId
                          + " → " + preset + " (per-player; other pucks unchanged).");
            else
                Debug.Log("[OWP] SetPreset: client " + clientId + " preference stored as "
                          + preset + " (will apply when their puck spawns).");
        }

        /// <summary>
        /// Late-join: replay every currently-active non-Vanilla preset to a
        /// single client.  Called from <c>OpenWorldNetworkSync.OnClientConnected_Server</c>
        /// so a fresh joiner sees existing players' resized pucks at the
        /// right size immediately instead of normal-sized until they
        /// re-spawn.
        /// </summary>
        public static void SendAllPresetsToClient(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            foreach (var kvp in _pucks)
            {
                var puck = kvp.Value;
                if (puck == null) continue;
                ConfigPreset preset = GetPresetFor(kvp.Key);
                if (preset == ConfigPreset.Vanilla) continue;
                try { Net.OpenWorldNetworkSync.SendConfigPresetToClient(clientId, (ushort)puck.NetworkObjectId, preset); }
                catch (Exception ex) { Debug.LogWarning("[OWP] SendConfigPresetToClient failed: " + ex.Message); }
            }
        }

        private static void ApplyPuckScale(Puck puck, float scale)
        {
            if (puck == null) return;
            puck.transform.localScale = Vector3.one * scale;
        }

        /// <summary>
        /// Client-side: applies an incoming puck-scale broadcast to the
        /// local visual copy.  Walks the scene to find the puck by
        /// NetworkObjectId since pure clients don't populate
        /// <see cref="_pucks"/>.  Idempotent — a duplicate apply is a no-op.
        ///
        /// If the puck doesn't exist locally yet (the CMM message raced ahead
        /// of the puck's NetworkObject sync), the scale is parked in
        /// <see cref="_pendingClientScales"/> and applied later from
        /// <see cref="OnPuckSpawnedEverywhere"/> when the puck actually
        /// appears.  Without that retry, remote players sometimes never saw
        /// other players' size changes — the broadcast arrived, found no
        /// matching puck, and was silently dropped.
        ///
        /// The <paramref name="preset"/> parameter is informational only
        /// (logged); the authoritative scale comes from the wire — for
        /// Custom presets remote clients can't derive scale from the enum.
        /// </summary>
        public static void ApplyClientConfigPreset(ushort puckId, ConfigPreset preset, float scale)
        {
            var pm = GameApi.Find<PuckManager>();
            if (pm != null)
            {
                foreach (var puck in GameApi.GetPucks())
                {
                    if (puck == null) continue;
                    if ((ushort)puck.NetworkObjectId != puckId) continue;
                    puck.transform.localScale = Vector3.one * scale;
                    _pendingClientScales.Remove(puckId);
                    return;
                }
            }

            // Puck not here yet — park the scale for the spawn event to
            // apply once the NetworkObject finishes syncing locally.
            _pendingClientScales[puckId] = scale;
        }

        /// <summary>
        /// Fires on every peer when a puck spawns (vanilla event raised
        /// from <c>Puck.OnNetworkPostSpawn</c>).  Drains any parked scale
        /// for that puck's id — covers the CMM-arrives-before-puck race
        /// in <see cref="ApplyClientConfigPreset"/>.
        /// </summary>
        private static void OnPuckSpawnedEverywhere(PuckSpawned message)
        {
            var puck = message.Puck;
            if (puck == null) return;
            ushort puckId = (ushort)puck.NetworkObjectId;
            if (_pendingClientScales.TryGetValue(puckId, out var scale))
            {
                puck.transform.localScale = Vector3.one * scale;
                _pendingClientScales.Remove(puckId);
                Debug.Log("[OWP] Applied pending puck scale " + scale.ToString("0.00")
                          + " to puck " + puckId + " on spawn (race fix).");
            }
        }

        /// <summary>
        /// Fires for every Stick spawn across server and client.  We
        /// don't manage stick state ourselves, but
        /// <see cref="PuckPlayerCollisionLock"/> needs the hook so a
        /// freshly-spawned (or re-spawned) stick inherits the
        /// IgnoreCollision pairs for any currently-locked activity
        /// puck.  Without this, a player respawning their character
        /// mid-curling could body-bump released stones with their
        /// new stick.
        /// </summary>
        private static void OnStickSpawnedEverywhere(StickSpawned message)
        {
            var stick = message.Stick;
            if (stick == null) return;
            try { PuckPlayerCollisionLock.ApplyToNewStick(stick); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] PuckPlayerCollisionLock.ApplyToNewStick failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Despawn the per-player puck for <paramref name="clientId"/>
        /// and remove the registry entry, so a subsequent
        /// <see cref="EnsurePuckFor"/> spawns a fresh one rather than
        /// reusing the destroyed reference.  Used by activity
        /// controllers (e.g. <see cref="CurlingDuel"/>) that replace
        /// the player's normal puck with activity-managed stones for
        /// the duration of a round.  No-op on clients, idempotent
        /// (calling twice or for a player with no puck is safe).
        /// </summary>
        public static void DespawnPuckFor(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            if (_pucks.TryGetValue(clientId, out var puck) && puck != null)
            {
                try { PlayerConfigPatches.DropPuckSnapshot(puck.GetEntityId()); } catch { }
                TryDespawn(puck);
            }
            _pucks.Remove(clientId);
        }

        private static void TryDespawn(Puck puck)
        {
            try
            {
                var pm = GameApi.Find<PuckManager>();
                if (pm != null) { GameApi.DespawnPuck(puck); return; }
            }
            catch { }
            try
            {
                var no = puck != null ? puck.GetComponent<NetworkObject>() : null;
                if (no != null && no.IsSpawned) no.Despawn(true);
            }
            catch { }
        }

        // ── Puck-spawn gate ─────────────────────────────────────────────
        //
        // When any activity sets a block, every player-facing puck-spawn
        // / teleport entry point (SpawnInFront / TeleportPuck /
        // GroundPass / AirPass / LiftPuck / RandomHitPuck) becomes a
        // no-op for everyone.  Used by activity controllers (Curling /
        // TimeTrial) to enforce "you can't spawn a new puck
        // mid-activity" — without this an in-progress activity could be
        // cheesed by spawning extra pucks that each carry their own
        // scoring cooldown.
        //
        // Stored as a set of blocking kinds (not a single bool) so two
        // concurrent activities don't race: the first to end would
        // otherwise clear the bool out from under the second.  Use
        // <see cref="SetSpawnBlocked"/> to flip a kind's bit; the
        // <see cref="SpawnBlocked"/> getter is true while ANY kind has
        // it set.
        private static readonly System.Collections.Generic.HashSet<MyPuckMod.Lobby.LobbyKind> _spawnBlockers
            = new System.Collections.Generic.HashSet<MyPuckMod.Lobby.LobbyKind>();
        public static bool SpawnBlocked => _spawnBlockers.Count > 0;
        public static void SetSpawnBlocked(MyPuckMod.Lobby.LobbyKind kind, bool blocked)
        {
            if (blocked) _spawnBlockers.Add(kind);
            else         _spawnBlockers.Remove(kind);
        }

        // Per-kind participant set.  Populated by activity controllers
        // (Curling / TimeTrial-Hard) so the spawn block only applies to
        // PLAYERS IN the activity — bystanders practising on the rink
        // keep full /owp_spawn access.  The legacy SetSpawnBlocked
        // global remains as a no-op fallback for any code path that
        // hasn't been ported yet, but BlockedFeedback now consults
        // both: a caller participating in any kind is blocked, and a
        // global block (empty participant set) blocks everyone.
        private static readonly System.Collections.Generic.Dictionary<
                MyPuckMod.Lobby.LobbyKind, System.Collections.Generic.HashSet<ulong>>
            _spawnBlockedParticipants = new System.Collections.Generic.Dictionary<
                MyPuckMod.Lobby.LobbyKind, System.Collections.Generic.HashSet<ulong>>();

        /// <summary>
        /// Mark the given client ids as puck-spawn blocked for the
        /// duration of <paramref name="kind"/>.  Pass an empty / null
        /// list to release.  Replaces any prior set for the same kind.
        /// </summary>
        public static void SetSpawnBlockedFor(MyPuckMod.Lobby.LobbyKind kind,
            System.Collections.Generic.IEnumerable<ulong> clientIds)
        {
            if (clientIds == null) { _spawnBlockedParticipants.Remove(kind); return; }
            var set = new System.Collections.Generic.HashSet<ulong>(clientIds);
            if (set.Count == 0) _spawnBlockedParticipants.Remove(kind);
            else                _spawnBlockedParticipants[kind] = set;
        }

        /// <summary>Release the per-participant spawn block for <paramref name="kind"/>.</summary>
        public static void ClearSpawnBlockFor(MyPuckMod.Lobby.LobbyKind kind)
        {
            _spawnBlockedParticipants.Remove(kind);
        }

        /// <summary>
        /// Remove a single client from EVERY kind's spawn-block set — used when
        /// one participant leaves a running activity early while it plays on
        /// (the per-kind <see cref="ClearSpawnBlockFor"/> only fires when the
        /// whole activity ends).  Without this the leaver stays spawn-blocked
        /// until the others finish.
        /// </summary>
        public static void UnblockSpawnFor(ulong clientId)
        {
            if (_spawnBlockedParticipants.Count == 0) return;
            System.Collections.Generic.List<MyPuckMod.Lobby.LobbyKind> emptied = null;
            foreach (var kv in _spawnBlockedParticipants)
            {
                if (kv.Value == null) continue;
                if (kv.Value.Remove(clientId) && kv.Value.Count == 0)
                    (emptied ?? (emptied = new System.Collections.Generic.List<MyPuckMod.Lobby.LobbyKind>())).Add(kv.Key);
            }
            // Prune now-empty kind entries (can't mutate the dict mid-iterate).
            if (emptied != null)
                foreach (var k in emptied) _spawnBlockedParticipants.Remove(k);
        }

        /// <summary>
        /// True if <paramref name="clientId"/> is currently a
        /// participant in any spawn-blocking activity.
        /// </summary>
        public static bool IsParticipantSpawnBlocked(ulong clientId)
        {
            foreach (var kv in _spawnBlockedParticipants)
                if (kv.Value != null && kv.Value.Contains(clientId)) return true;
            return false;
        }

        private static bool BlockedFeedback(Player player, string verb)
        {
            if (player == null) return false;
            // Per-participant block only — the legacy global flag is
            // intentionally NOT consulted here so bystanders can keep
            // practising while two other players duel.
            if (!IsParticipantSpawnBlocked(player.OwnerClientId)) return false;
            try
            {
                var inst = PuckAttackBehaviour.Instance;
                if (inst != null)
                    inst.SendOwpFeedbackPublic("Can't " + verb + ", activity in progress.", player.OwnerClientId);
            }
            catch { }
            return true;
        }

        // ── Action helpers (server-side; writes replicate via Rigidbody sync) ──

        /// <summary>
        /// Teleport the player's puck to the given world position with the
        /// given linear + angular velocity.  Safe to call on the server only.
        /// </summary>
        public static void TeleportPuck(Player player, Vector3 pos, Vector3 linearVel, Vector3 angVel)
        {
            if (!NetworkRoles.IsServer || player == null) return;
            Puck puck = EnsurePuckFor(player);
            if (puck == null || puck.Rigidbody == null) return;

            // Release a dartboard-stuck puck before writing the new pose.
            // Without this, the puck stays kinematic + parented under the
            // dartboard collider, AddForce/linearVelocity become no-ops,
            // and the player's /owp_spawn appears to do nothing.
            UnstickIfStuck(puck);

            puck.Rigidbody.position = pos;
            puck.Rigidbody.linearVelocity = linearVel;
            puck.Rigidbody.angularVelocity = angVel;
        }

        public static void ApplyImpulse(Player player, Vector3 impulse)
        {
            if (!NetworkRoles.IsServer || player == null) return;
            Puck puck = EnsurePuckFor(player);
            if (puck == null || puck.Rigidbody == null) return;
            UnstickIfStuck(puck);
            puck.Rigidbody.AddForce(impulse, ForceMode.Impulse);
        }

        // Common release helper.  Looks up the StuckPuckMarker added by
        // DartBoardSticker on contact and asks it to undo the freeze.
        // Marker self-destroys; no-op if the puck wasn't stuck.
        private static void UnstickIfStuck(Puck puck)
        {
            if (puck == null) return;
            var marker = puck.GetComponent<StuckPuckMarker>();
            if (marker != null) marker.Release();
        }

        // ── High-level actions (equivalents of the old local binds) ────

        /// <summary>
        /// Spawn / teleport the player's puck in front of them.
        /// Returns true if the spawn actually happened, false if it
        /// was blocked (server-only check, no body, or the
        /// per-participant activity spawn block fired).  The blocked
        /// path emits its own chat feedback ("Can't spawn a puck,
        /// activity in progress."), so the caller should NOT also
        /// echo a generic "Puck spawned" — the user would see two
        /// contradictory lines in chat.
        /// </summary>
        public static bool SpawnInFront(Player player, bool overStick = false)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return false;
            if (BlockedFeedback(player, "spawn a puck")) return false;

            // MaxPractice-style: drop 0.5 m directly over the stick blade,
            // inheriting the player's velocity exactly.  No raycast, no
            // forward bias.  Falls back to legacy mode if the stick isn't
            // spawned (e.g. spectator / pre-character-spawn).
            if (overStick && player.Stick != null)
            {
                Vector3 stickSpawnPos = player.Stick.BladeHandlePosition + Vector3.up * 0.5f;
                Rigidbody bodyRb = player.PlayerBody.GetComponent<Rigidbody>();
                Vector3 bodyVel = bodyRb != null ? bodyRb.linearVelocity : Vector3.zero;
                TeleportPuck(player, stickSpawnPos, bodyVel, Vector3.zero);
                TimeTrial.OnParticipantPuckSpawn(player);
                return true;
            }

            Vector3 spawnPos = ComputeSpawnInFrontPosition(player);

            var pb = player.PlayerBody.transform;
            Vector3 forward = pb.forward; forward.y = 0f; forward.Normalize();
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;

            TeleportPuck(player, spawnPos, playerVel + forward * 0.25f, Vector3.zero);
            // Time-trial participants pay a 5s penalty per spawn — the
            // hook no-ops outside an active trial.
            TimeTrial.OnParticipantPuckSpawn(player);
            return true;
        }

        /// <summary>
        /// "Where does the puck appear when the player presses the spawn-puck
        /// button (non-overStick mode)?" — 2.1 m in front of the player,
        /// 0.5 m above their body Y.  Gravity drops the puck onto whatever
        /// the player is actually standing on, which is more reliable than
        /// raycasting blindly:
        ///
        ///  - On a flat surface (rink) the drop is ~0.5 m and instant.
        ///  - On an open-world platform that's elevated above the rink,
        ///    the puck spawns at player.y + 0.5 and lands on the platform
        ///    at player.y, regardless of platform height.
        ///  - Doesn't need to know which collider layer the surface is on,
        ///    which mesh normal faces up, or whether the player's body has
        ///    settled yet at body-spawn time — the puck just falls.
        ///
        /// Earlier attempts used downward raycasts (matching the legacy
        /// SpawnPuckInFront pattern) but they kept finding the wrong
        /// surface in edge cases — burying the puck under the platform
        /// mesh.  Removing the raycast removes the failure mode.
        ///
        /// Brief drop animation is the user-visible cost.  Logs the
        /// computed spawn position + the player's Y so the path can be
        /// audited from a session log if the puck ever appears wrong.
        ///
        /// Returns a sentinel below-rink position when the player has no
        /// body yet.
        /// </summary>
        private static Vector3 ComputeSpawnInFrontPosition(Player player)
        {
            if (player == null || player.PlayerBody == null)
                return new Vector3(0f, -5f, 0f);

            var pb = player.PlayerBody.transform;
            Vector3 forward = pb.forward; forward.y = 0f; forward.Normalize();
            Vector3 spawnPos = pb.position + forward * 2.1f + Vector3.up * 0.5f;

            Debug.Log("[OWP] ComputeSpawnInFrontPosition: player.y="
                      + pb.position.y.ToString("0.00")
                      + " → spawn.y=" + spawnPos.y.ToString("0.00"));
            return spawnPos;
        }

        /// <summary>
        /// True only if the player's BODY, their STICK BLADE, and the
        /// position a puck would actually SPAWN at are ALL within
        /// <paramref name="radius"/> (flat XZ) of at least one of
        /// <paramref name="standCenters"/>.  A deliberately TIGHT
        /// throw-stand proximity test — NOT the broad ~6 m queue volume
        /// used for shot detection, which is far larger than the visual
        /// stand and so never triggered the reposition.  The activity
        /// spawn handlers use it to decide between spawning in front
        /// (everything's right at the stand) and repositioning the puck
        /// onto the stand (the player has reached or stepped away, so an
        /// in-front spawn would land out past the stand).
        /// </summary>
        public static bool IsSpawnNearStand(Player player, bool overStick, float radius,
                                            params Vector3[] standCenters)
        {
            if (player == null || player.PlayerBody == null
                || standCenters == null || standCenters.Length == 0) return false;
            float r2 = radius * radius;

            if (!WithinAnyXZ(player.PlayerBody.transform.position, standCenters, r2)) return false;
            // Stick blade — where the player's reaching.
            if (player.Stick != null
                && !WithinAnyXZ(player.Stick.BladeHandlePosition, standCenters, r2)) return false;
            // The exact position SpawnInFront would drop the puck.
            Vector3 spawnPos = (overStick && player.Stick != null)
                ? player.Stick.BladeHandlePosition + Vector3.up * 0.5f
                : ComputeSpawnInFrontPosition(player);
            return WithinAnyXZ(spawnPos, standCenters, r2);
        }

        private static bool WithinAnyXZ(Vector3 pos, Vector3[] centers, float radiusSq)
        {
            for (int i = 0; i < centers.Length; i++)
            {
                float dx = pos.x - centers[i].x;
                float dz = pos.z - centers[i].z;
                if (dx * dx + dz * dz <= radiusSq) return true;
            }
            return false;
        }

        public static void GroundPass(Player player, bool fromFront)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            var pb = player.PlayerBody.transform;

            Vector3 playerForward = pb.forward; playerForward.y = 0f; playerForward.Normalize();

            float randomAngle = UnityEngine.Random.Range(-90f, 90f);
            if (!fromFront) randomAngle += 180f;

            Vector3 direction = Quaternion.Euler(0f, randomAngle, 0f) * playerForward;
            Vector3 spawnPos = pb.position + direction * 10f;

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;
            float playerSpeed = playerVel.magnitude;

            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);
            float forwardSpeed = Vector3.Dot(playerVel, pb.forward);
            Vector3 forwardVelocity = pb.forward * forwardSpeed;
            Vector3 leadOffset = forwardVelocity * predictionTime;
            float leadMag = Mathf.Clamp(leadOffset.magnitude, 2.5f, 6.5f);
            leadOffset = pb.forward * leadMag;
            Vector3 predicted = pb.position + leadOffset;
            Vector3 finalDir = (predicted - spawnPos).normalized;
            finalDir.y = 0f;

            float force = UnityEngine.Random.Range(5f, 7.5f);
            TeleportPuck(player, spawnPos, Vector3.zero, Vector3.zero);
            ApplyImpulse(player, finalDir * force);
        }

        public static void AirPass(Player player, bool fromFront, float toleranceDegrees, float forceMultiplier)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            var pb = player.PlayerBody.transform;

            Vector3 playerForward = pb.forward; playerForward.y = 0f; playerForward.Normalize();

            float halfTolerance = toleranceDegrees / 2f;
            float randomAngle = UnityEngine.Random.Range(-halfTolerance, halfTolerance);
            if (!fromFront) randomAngle += 180f;
            else            randomAngle += UnityEngine.Random.Range(-20f, 20f);

            Vector3 direction = Quaternion.Euler(0f, randomAngle, 0f) * playerForward;

            float forwardForce = UnityEngine.Random.Range(4f, 8f);
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            Vector3 playerVel = rb != null ? rb.linearVelocity : Vector3.zero;
            float playerSpeed = playerVel.magnitude;

            float liftForce;
            if (fromFront)
            {
                liftForce = UnityEngine.Random.Range(2f, 4f);
                float normalized = Mathf.InverseLerp(4f, 8f, forwardForce);
                liftForce = Mathf.Max(liftForce, Mathf.Lerp(2f, 1f, normalized));
            }
            else
            {
                liftForce = UnityEngine.Random.Range(3f, 4f);
                forwardForce += playerSpeed * 0.3f;
            }
            forwardForce *= forceMultiplier;

            float spawnDistance = 10f;
            if (fromFront)
            {
                float normalizedForward = Mathf.InverseLerp(4f, 8f, forwardForce);
                float normalizedLift    = Mathf.InverseLerp(1f, 3f, liftForce);
                spawnDistance = Mathf.Lerp(1f, 16f, (normalizedForward + normalizedLift) * 0.2f);
            }

            Vector3 forwardComponent = fromFront ? playerForward * spawnDistance : -playerForward * spawnDistance;
            Vector3 sideDir = Vector3.ProjectOnPlane(direction, playerForward).normalized;
            Vector3 sideComponent = sideDir * 10f;
            Vector3 spawnPos = pb.position + forwardComponent + sideComponent;

            if (fromFront)
                spawnPos += playerForward * (playerSpeed * 0.75f);

            // Find the ground at the proposed spawn XZ.  The old line
            //     spawnPos.y = 0.2f;
            // hardcoded the puck Y just above the rink ice, but on the
            // open-world platforms the walkable surface is well above
            // Y=0 — that left the aerial-pass puck buried underneath the
            // platform mesh.  Raycast down from above the player's height
            // and seat the puck on whatever surface is found.  Falls back
            // to player Y + small offset when the raycast misses (e.g.
            // aerial pass over a platform edge).
            {
                Vector3 origin = new Vector3(spawnPos.x, pb.position.y + 5f, spawnPos.z);
                if (Physics.Raycast(origin, Vector3.down, out RaycastHit groundHit, 20f))
                    spawnPos.y = groundHit.point.y + 0.2f;
                else
                    spawnPos.y = pb.position.y + 0.2f;
            }

            float predictionTime = Mathf.Clamp(0.8f + (playerSpeed * 0.22f), 0.65f, 1.1f);
            float forwardSpeed = Vector3.Dot(playerVel, playerForward);
            Vector3 leadOffset = playerForward * Mathf.Clamp((playerForward * forwardSpeed * predictionTime).magnitude, 1f, 6f);
            Vector3 predicted = pb.position + leadOffset + playerForward * (1.75f + playerSpeed * 0.25f);
            Vector3 flatTarget = predicted; flatTarget.y = spawnPos.y;
            Vector3 flatDirection = (flatTarget - spawnPos).normalized;

            Vector3 angVel = new Vector3(
                UnityEngine.Random.Range(-2f, 2f),
                UnityEngine.Random.Range(-5f, 5f),
                UnityEngine.Random.Range(-2f, 2f));

            TeleportPuck(player, spawnPos, Vector3.zero, angVel);
            // TeleportPuck already ran EnsurePuckFor; fetch the dict entry
            // directly to randomise the puck's rotation without a second
            // lazy-spawn round-trip.
            _pucks.TryGetValue(player.OwnerClientId, out var puck);
            if (puck != null && puck.Rigidbody != null)
                puck.Rigidbody.rotation = UnityEngine.Random.rotation;

            ApplyImpulse(player, flatDirection * forwardForce + Vector3.up * liftForce);
        }

        public static void LiftPuck(Player player)
        {
            float lift = UnityEngine.Random.Range(1.5f, 3f);
            ApplyImpulse(player, Vector3.up * lift);
        }

        public static void RandomHitPuck(Player player)
        {
            Vector3 dir = new Vector3(
                UnityEngine.Random.Range(-1f, 1f),
                UnityEngine.Random.Range(0f, 1f),
                UnityEngine.Random.Range(-1f, 1f)).normalized;
            float force = UnityEngine.Random.Range(0.6f, 2f);
            ApplyImpulse(player, dir * force);
        }

        // ── Per-player spawn point (teleport the PLAYER, not the puck) ──

        public static void SetSpawnPoint(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            _savedPos[player.OwnerClientId] = player.PlayerBody.transform.position;
            _savedRot[player.OwnerClientId] = player.PlayerBody.transform.rotation;
        }

        public static bool TryTeleportToSpawnPoint(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return false;
            ulong id = player.OwnerClientId;
            if (!_savedPos.TryGetValue(id, out var pos)) return false;
            Quaternion rot = _savedRot.TryGetValue(id, out var r) ? r : Quaternion.identity;

            // PlayerBody.Server_Teleport exists and handles stick + velocity
            // zeroing (see Puck.decompiled.cs:3104).  Calling via reflection
            // keeps this resilient to minor signature churn across patches.
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { pos + Vector3.up * 1f, Quaternion.Euler(0f, rot.eulerAngles.y, 0f) });
                    return true;
                }
            }
            catch { }

            // Fallback: write directly.
            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = pos + Vector3.up * 1f;
                rb.rotation = Quaternion.Euler(0f, rot.eulerAngles.y, 0f);
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            return true;
        }

        public static bool HasSpawnPoint(ulong clientId) => _savedPos.ContainsKey(clientId);

        /// <summary>
        /// Reverse-lookup: given a Puck (e.g. the one in a collision callback),
        /// return the owning Player by matching against our spawn registry.
        /// Returns null if the puck wasn't spawned by us (vanilla puck) or the
        /// owner has since disconnected.  Server-side only — clients don't
        /// populate <see cref="_pucks"/>.
        /// </summary>
        public static Player TryGetOwnerOfPuck(Puck puck)
        {
            if (puck == null) return null;
            if (!NetworkRoles.IsServer) return null;

            ulong ownerId = ulong.MaxValue;
            foreach (var kvp in _pucks)
            {
                if (kvp.Value == puck) { ownerId = kvp.Key; break; }
            }
            if (ownerId == ulong.MaxValue) return null;

            var pm = GameApi.Players;
            return pm != null ? pm.GetPlayerByClientId(ownerId) : null;
        }

        /// <summary>
        /// Is <paramref name="puck"/> one of the per-player pucks we own?
        /// Used by <see cref="Net.WarmupPuckSuppressor"/> to skip our pucks
        /// during the game's mass-despawn calls (warmup / face-off / replay
        /// transitions) so player pucks survive those phase boundaries.
        /// </summary>
        public static bool IsOwnedPuck(Puck puck)
        {
            if (puck == null) return false;
            foreach (var kvp in _pucks)
                if (kvp.Value == puck) return true;
            return false;
        }

        // ── Vanilla per-player spawn (Player.PlayerPosition) ───────────────

        /// <summary>
        /// Teleport <paramref name="player"/> to the spawn slot the game
        /// assigns them via <see cref="Player.PlayerPosition"/>.  This is the
        /// same anchor StandardGameMode uses on face-off
        /// (Puck.decompiled.cs:78), so each player ends up at their team /
        /// role spawn rather than the open-world centre.  No-op if the
        /// player has no PlayerPosition (e.g. spectator) or no PlayerBody.
        /// </summary>
        public static void TeleportToPlayerPosition(Player player)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            if (player.PlayerPosition == null || player.PlayerPosition.transform == null) return;

            var pp = player.PlayerPosition.transform;
            TeleportPlayerBody(player, pp.position, pp.rotation);
        }

        /// <summary>Teleport every connected non-replay player to their PlayerPosition.</summary>
        public static void TeleportAllToPlayerPosition()
        {
            if (!NetworkRoles.IsServer) return;
            var pm = GameApi.Players;
            if (pm == null) return;
            foreach (var p in pm.GetPlayers())
            {
                if (p == null) continue;
                TeleportToPlayerPosition(p);
            }
        }

        /// <summary>
        /// Teleport <paramref name="player"/> to an explicit world position +
        /// rotation, zeroing velocity.  Server-side.  Unlike
        /// <see cref="TeleportToPlayerPosition"/> this takes a raw destination
        /// rather than the vanilla spawn slot — used by the fall-catcher's
        /// origin fallback when a player has no PlayerPosition.
        /// </summary>
        public static void TeleportPlayerTo(Player player, Vector3 pos, Quaternion rot)
        {
            if (!NetworkRoles.IsServer || player == null || player.PlayerBody == null) return;
            TeleportPlayerBody(player, pos, rot);
        }

        /// <summary>Move a player above the open-world platform using the server-authoritative teleport.</summary>
        public static bool TeleportToOpenWorldSpawn(Player player)
        {
            if (!NetworkRoles.IsServer || !OpenWorldNetworkSync.ServerOpenWorldActive
                || player == null || player.PlayerBody == null)
                return false;

            TeleportPlayerBody(player, OpenWorldSpawnPosition, Quaternion.identity);
            return true;
        }

        /// <summary>
        /// Shared teleport helper — prefers PlayerBody.Server_Teleport via
        /// reflection (resilient to signature churn) and falls back to a
        /// direct rigidbody write.  Mirrors TryTeleportToSpawnPoint's path.
        /// </summary>
        private static void TeleportPlayerBody(Player player, Vector3 pos, Quaternion rot)
        {
            try
            {
                var mi = player.PlayerBody.GetType().GetMethod(
                    "Server_Teleport",
                    new[] { typeof(Vector3), typeof(Quaternion) });
                if (mi != null)
                {
                    mi.Invoke(player.PlayerBody, new object[] { pos, rot });
                    return;
                }
            }
            catch { }

            Rigidbody rb = player.PlayerBody.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = pos;
                rb.rotation = rot;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
        }
    }
}
