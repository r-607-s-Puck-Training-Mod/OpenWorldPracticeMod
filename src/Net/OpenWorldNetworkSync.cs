using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    /// <summary>
    /// Cross-network communication for the open world.  /openworld is typed
    /// in chat by a client; chat commands fire only on the server.  We need
    /// every client to also know about it so each one can spawn the visual
    /// half of the world locally.  We use Netcode's CustomMessagingManager
    /// to send a tiny named message from server → all clients (and vice
    /// versa for handshake).
    /// </summary>
    /// <summary>
    /// Practice-prop type identifier carried in CMM prop-spawn payloads.
    /// Byte-sized so the wire format stays compact (~33 bytes per spawn).
    /// </summary>
    public enum PropType : byte
    {
        Zigzag        = 1,
        GridReference = 2,
        Preset1       = 3,
        Preset1C      = 4,
        Target        = 5,
        CGate         = 6,
        NCGate        = 7,
        // DartMarker is a CMM-only synthetic prop — no bundle prefab.
        // The client builds the visual procedurally (an additive glow
        // halo) inside ApplyPropSpawnClientSide.  Used by
        // DartBoardSticker to leave a per-hit marker on the dartboard.
        DartMarker    = 8,
        // SkeeballGlow is another synthetic glow-halo prop (same procedural
        // additive halo as DartMarker), fired briefly over a skeeball
        // scoring disc when a puck scores in it.  Unlike DartMarker — whose
        // colour is derived client-side from the owner's team — a
        // SkeeballGlow carries its zone POINTS value in the spawn's
        // ownerClientId field (1000 / 5000 / 10000), and the client maps
        // that to the matching pink / cyan / green tint via
        // SkeeballDuel.PopColor.  Server schedules its despawn after a
        // short pulse (see SkeeballZone.EmitZoneGlow).
        SkeeballGlow  = 9,
    }

    public static class OpenWorldNetworkSync
    {
        // Server → clients: "spawn the visual half of the open world".
        private const string CMM_OPEN_WORLD_ENTER  = "OWPMOD/Enter";
        // Server → clients: "tear down the open world visuals".
        private const string CMM_OPEN_WORLD_LEAVE  = "OWPMOD/Leave";
        // Client → server: "run this /owp_* bind command for me".  Bypasses
        // ChatManager so per-frame keybind spam doesn't blow the chat-ticket
        // rate limit ("Chat disabled for 3 seconds").
        private const string CMM_OPEN_WORLD_CMD    = "OWPMOD/Cmd";
        // Server → clients: "this server has OWP installed".  Pure clients
        // gate ModPresence on receipt — vanilla servers never send this, so
        // the client stays inert.  Sent on OnClientConnectedCallback.
        private const string CMM_HELLO             = "OWPMOD/Hello";
        // Server → clients: "instantiate a visual copy of this prop at this
        // pos/rot/scale".  Server already instantiated its own physics-bearing
        // copy locally; this lets every remote client render the prop.  Without
        // this, /target / /p1 / /gr etc only appeared on the host machine —
        // dedicated-server admins saw nothing at all.
        private const string CMM_PROP_SPAWN        = "OWPMOD/PropSpawn";
        // Server → clients: "destroy every visual prop you have".  Mirrors
        // /clearobjects clearing the server-side list.
        private const string CMM_PROP_CLEAR        = "OWPMOD/PropClear";
        // Server → clients: "this prop you previously spawned has moved —
        // update its transform".  Used by MovingTarget.Respawn so client
        // visuals follow the authoritative server target after it teleports.
        private const string CMM_PROP_MOVE         = "OWPMOD/PropMove";
        // Server → clients: destroy a single prop by id.  Fires when a per-
        // player target expires or is replaced by the same player spawning
        // another.  PropClear (wipe-all) is too aggressive for that case.
        private const string CMM_PROP_DESPAWN      = "OWPMOD/PropDespawn";
        // Server → single client: tell THIS client to start (or end) a
        // per-player HUD activity (target session, etc.).  Hijacks the
        // vanilla scoreboard's PhaseLabel + TimeLabel via ActivityHud.
        // Payload: byte kind (0=end, 1=begin), float durationSec,
        // ushort labelByteLen, label-bytes (utf8).
        private const string CMM_ACTIVITY          = "OWPMOD/Activity";
        // Server → clients: per-object chunk offset announcements (single
        // update or bulk snapshot).  Reliable; handled by ChunkSyncClient.
        // Routed here so all CMM handler registration lives in one place.
        private const string CMM_CHUNKS            = ChunkSyncServer.CmmName;

        // Server → single client: "you are (or are not) an admin on this
        // server".  Sent on connect right after Hello.  The client uses
        // this to decide whether admin-only commands are listed in the F1 UI.
        private const string CMM_ADMIN_STATUS      = "OWPMOD/AdminStatus";
        // Server → clients: "puck with this id is owned by a player whose
        // config preset is X (rendering at scale Y)".  Receivers apply
        // the scale directly to the puck transform.  Replaces the older
        // OWPMOD/PuckScale message — the per-player size is now one
        // facet of the broader per-player ConfigPreset system.  The
        // scale is sent inline (rather than derived from the enum) so
        // Custom-preset pucks render at the user's chosen size on remote
        // clients without the remote side needing to know the full
        // custom values.
        private const string CMM_CONFIG_PRESET     = "OWPMOD/ConfigPreset";
        // Client → server: full PresetValues payload for the client's
        // Custom preset.  Sent on every slider change in the F1 panel,
        // and on session start if the local Preset == Custom (so the
        // server has the values before the player spawns).  Bypasses
        // OWPMOD/Cmd's chat-style /owp_config because the payload is too
        // big for a chat command argument (~50 floats).
        private const string CMM_CUSTOM_CONFIG     = "OWPMOD/CustomConfig";
        // Server → single client: open / close the "you've been challenged
        // to darts" popup in the top-right of the screen.  Doesn't take
        // input control away — the recipient keeps playing, can press Y
        // to accept or N to decline, or click the buttons if their cursor
        // is unlocked (e.g. while F1 is open).  Payload:
        //   byte kind (0 = close, 1 = open),
        //   ushort labelLen + utf8 challenger name (open only).
        private const string CMM_DARTS_CHALLENGE   = "OWPMOD/DartsChallengePopup";
        // Server → clients: "the open-world theatre showcase video should
        // be at this position right now".  Carries one float (seconds
        // elapsed since the server captured its showcase epoch, modulo
        // nothing — the client mods by VideoPlayer.length itself).  Sent
        // alongside Enter on join and periodically while ServerOpenWorldActive
        // so late joiners and long-lived sessions converge on the same
        // timestamp.  Host short-circuits via ApplyTheatreSyncLocally
        // because CMM doesn't loop back to self.
        private const string CMM_THEATRE_SYNC      = "OWPMOD/TheatreSync";
        // Server → all clients: full snapshot of every open activity
        // lobby (host, members).  Sent on every state change; UI listens
        // and re-renders.  Compact format, but always full-snapshot
        // (deltas aren't worth the complexity for ≤4 lobbies × ≤4 members).
        private const string CMM_LOBBY_SNAP        = "OWPMOD/LobbySnap";
        // Client → server: lobby action.  Payload: byte op, byte kind,
        // ulong targetId (only used for op=Invite, otherwise 0).
        // Ops: 0=Open, 1=Join, 2=Leave, 3=Cancel, 4=Launch, 5=Invite,
        //      6=AcceptInvite, 7=DeclineInvite.
        private const string CMM_LOBBY_ACTION      = "OWPMOD/LobbyAction";
        // Server → single client: open/close the "you've been invited
        // to <activity>" popup.  Same shape as DartsChallenge popup but
        // carries the LobbyKind so the popup can route Accept/Decline
        // back to the right lobby.  Payload: byte open, byte kind,
        // ulong hostId, ushort hostNameLen + utf8.
        private const string CMM_LOBBY_INVITE      = "OWPMOD/LobbyInvite";
        // Server → all clients: which activity (LobbyKind enum value) is
        // currently RUNNING, or 0xFF when nothing is.  Sent when
        // TimeTrial / SkeeballDuel / etc. starts and finalizes.  Lets
        // the lobby side panel surface a "CANCEL RUNNING TRIAL" button
        // to anyone, not just participants.  Payload: single byte.
        private const string CMM_ACTIVE_ACTIVITY   = "OWPMOD/ActiveActivity";
        // Server → all clients: Parkour racer roster (byte count + ulong
        // clientIds) so every client can fade racers and stop collisions.
        private const string CMM_PARKOUR_PARTICIPANTS = "OWPMOD/ParkourParticipants";
        // Server → all clients: which League Race track (2-4) is showing,
        // 0 = none.  Payload: single byte.
        private const string CMM_LEAGUE_RACE_TRACK = "OWPMOD/LeagueRaceTrack";
        // Server → one client: force (1) / release (0) the Vanilla preset
        // override for a League Race.  Payload: single byte.
        private const string CMM_LEAGUE_RACE_PRESET = "OWPMOD/LeagueRacePreset";
        // Server → all clients: rich per-running-activity detail for the
        // lobby panel's LIVE cards (participant names, mode byte, a short
        // standings line, elapsed seconds).  Broadcast on a ~1s cadence
        // while anything is running + on launch / teardown, and pushed to
        // late joiners.  Payload: ushort length + raw snapshot bytes
        // (see EncodeRunningActivities).
        private const string CMM_RUNNING_ACTIVITY  = "OWPMOD/RunningActivity";
        // Server → one client: that client's own PlayerRecord (PBs +
        // high scores), JSON-encoded.  Sent on connect and after each
        // activity-finish update so the client's HUD can display the
        // current PB suffix without re-running the activity.  Payload:
        // ushort length + UTF-8 JSON bytes.
        private const string CMM_PLAYER_RECORD     = "OWPMOD/PlayerRecord";
        // Server → all clients: server-wide leaderboard (best entry per
        // metric).  Pushed on connect for the joining client and
        // broadcast to everyone after any record update so the LEADER
        // line in the F1 tooltip stays current.  Payload: ushort length
        // + UTF-8 JSON bytes (LeaderboardSnapshot).
        private const string CMM_LEADERBOARD       = "OWPMOD/Leaderboard";
        // Client → server: the owning player performed input. The server
        // timestamps the event itself and applies the 15-minute idle limit.
        private const string CMM_PLAYTIME_ACTIVITY = "OWPMOD/PlaytimeActivity";
        // Server → all clients: curling-stone visual (per-puck team
        // tint + scale).  CurlingDuel applies these server-side on
        // spawn but neither material.color nor transform.localScale
        // replicate through Unity Netcode's puck NetworkObject, so on
        // dedicated servers every remote client saw a default white,
        // default-size puck instead of a team-coloured oversize stone.
        // Payload: ushort puckNetworkObjectId, 3×float RGB tint,
        // float scale.
        private const string CMM_CURLING_STONE     = "OWPMOD/CurlingStone";
        // Server → all clients: puck-vs-player collision lock state.
        // Sent when a server-side activity puck (curling stone, dart,
        // skeeball throw) transitions into or out of the "body-
        // untouchable" state.  Without this, the lock only applied on
        // the server's physics scene — dedicated-server clients still
        // pushed the puck locally because their physics never saw the
        // IgnoreCollision pair.  Payload: ushort puckNetworkObjectId,
        // byte locked (1 = lock, 0 = unlock).
        private const string CMM_PUCK_LOCK         = "OWPMOD/PuckLock";
        // Server → clients: the host's current local time-of-day, so the
        // day/night cycle's AUTO + "server time" mode shows the same sky for
        // every player regardless of their own timezone.  Payload: single
        // float = seconds since the server's local midnight.  Sent on connect
        // and periodically while the open world is active; clients advance the
        // value locally between syncs (see DayNightCycle).
        private const string CMM_SERVER_TIME       = "OWPMOD/ServerTime";
        // Server → all clients: spawn a world-space floating "hit number"
        // (darts "+57", skeeball "+1000", curling "Alice · 1.2m",
        // time-trial "Leader" / "+10s").  Rendered by FloatingWorldText,
        // anchored to a puck NetworkObjectId / player head clientId / fixed
        // world position.  Payload: byte anchorKind, ulong anchorId,
        // 3×float pos, byte style (0 pop, 1 persistent, 2 clear),
        // 3×float RGB, float lifetime, float vOffset, ushort+utf8 tag,
        // ushort+utf8 text.
        private const string CMM_FLOAT_TEXT        = "OWPMOD/FloatText";

        // Cached so we can re-register if the NetworkManager singleton swaps
        // (host migration, server restart, etc).
        private static CustomMessagingManager _cmm;
        private static bool _registered;
        private static NetworkManager _nmForCallback;
        private static bool _connectCallbackHooked;
        private static NetworkManager _nmForDisconnectCallback;
        private static bool _disconnectCallbackHooked;

        // Tracks the local NetworkManager state across Update ticks so we can
        // notice transitions (connected → disconnected) and tear down ModPresence.
        private static bool _wasClient;
        private static bool _wasServer;

        // Per-session sentinel so we can detect modded-server → vanilla-server
        // transitions where Unity Netcode doesn't fire the disconnect callback
        // between sessions (IsClient stays true throughout the swap).  When
        // LocalClientId changes we treat it as a new session and force-reset
        // ModPresence so the new server's Hello has to re-confirm modded
        // status before F1 / keybinds work again.
        private const ulong NO_LOCAL_CLIENT_ID = ulong.MaxValue;
        private static ulong _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;

        // Server tracks whether the open world is live, so late-joining
        // clients can be brought up to speed when they connect.
        public static bool ServerOpenWorldActive;

        // Showcase-video epoch: server's Time.realtimeSinceStartup at the
        // moment we first activated the open world this process.  Clients
        // receive (now - epoch) and seek their VideoPlayer to that
        // position modulo the local video length, so every viewer sees
        // the same timestamp on the theatre screen.
        //
        // Sentinel -1f = not captured yet.  Captured on first activation,
        // not reset until process shutdown — re-activating the open world
        // (e.g. /openworld toggled off/on) keeps the same continuous
        // timeline so players who stayed connected don't experience a
        // jarring reset.
        private const float NO_SHOWCASE_EPOCH = -1f;
        private static float _showcaseEpochUnscaled = NO_SHOWCASE_EPOCH;
        // Throttle for the periodic broadcast pumped from
        // PuckAttackBehaviour.Update on the server side.
        private static float _nextTheatreSyncBroadcast;
        private const float THEATRE_SYNC_INTERVAL_SEC = 30f;
        // Throttle for the running-activity LIVE-card broadcast, also
        // pumped from PuckAttackBehaviour.Update (server).  ~1s so the
        // elapsed clock + live standings stay current without flooding CMM.
        private static float _nextRunningActivityBroadcast;
        private const float RUNNING_ACTIVITY_INTERVAL_SEC = 1f;
        // True once we've sent an empty running-activity payload after the
        // last activity ended, so the periodic tick stops re-sending empties
        // every second while the rink is idle.
        private static bool _runningActivityClearedSinceIdle = true;

        // ── Day/night server-time sync ───────────────────────────────────
        // Server broadcasts its local seconds-of-day; clients store the last
        // value plus the realtime at which it arrived, then advance locally so
        // the day/night cycle's "server time" mode tracks the host's clock
        // between syncs.  _hasServerTime stays false until the first message
        // lands; GetServerTimeOfDayHours falls back to the local clock until
        // then.  Throttle gates the periodic rebroadcast (clock drift is
        // negligible — this mainly handles midnight rollover + late joiners).
        private const float SECONDS_PER_DAY = 86400f;
        private const float SERVER_TIME_INTERVAL_SEC = 120f;
        private static bool  _hasServerTime;
        private static float _serverSecondsOfDayAtSync;
        private static float _serverTimeSyncRealtime;
        private static float _nextServerTimeBroadcast;

        /// <summary>
        /// Server: capture <see cref="Time.realtimeSinceStartup"/> as the
        /// showcase epoch if not already set.  Called from the first
        /// open-world activation path so the elapsed clock starts
        /// counting alongside the host's own VideoPlayer.
        /// </summary>
        public static void StartShowcaseEpochIfNeeded()
        {
            if (_showcaseEpochUnscaled >= 0f) return;
            _showcaseEpochUnscaled = Time.realtimeSinceStartup;
            Debug.Log("[OWP] Theatre showcase epoch captured at t=" + _showcaseEpochUnscaled.ToString("0.00") + "s.");
        }

        /// <summary>
        /// Seconds elapsed since the server-side showcase epoch.  Returns
        /// 0 if no epoch has been captured yet (no open world activated
        /// this process).  Caller mods by their local VideoPlayer length.
        /// </summary>
        public static float GetShowcaseElapsedSeconds()
        {
            if (_showcaseEpochUnscaled < 0f) return 0f;
            float dt = Time.realtimeSinceStartup - _showcaseEpochUnscaled;
            return dt < 0f ? 0f : dt;
        }

        // ────────────────────────────────────────────────────────────────
        // Day/night server-time sync (server broadcasts its wall clock so the
        // lighting's AUTO + "server time" mode is consistent across the lobby)
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Client read API for <see cref="DayNightCycle"/>: the server host's
        /// current local time-of-day in hours, [0,24).  Advances the last
        /// synced value by elapsed realtime so it keeps ticking between
        /// broadcasts.  Falls back to this machine's own clock until the first
        /// sync arrives (or on a host, which always uses its own clock).
        /// </summary>
        public static float GetServerTimeOfDayHours()
        {
            if (!_hasServerTime)
                return (float)DateTime.Now.TimeOfDay.TotalHours;

            float elapsed = Time.realtimeSinceStartup - _serverTimeSyncRealtime;
            float sec = _serverSecondsOfDayAtSync + elapsed;
            sec %= SECONDS_PER_DAY;
            if (sec < 0f) sec += SECONDS_PER_DAY;
            return sec / 3600f;
        }

        // In-world time-of-day source for the day/night "Server" mode.
        //
        // Default: the host's OS local clock (DateTime.Now) — correct for a
        // player-hosted listen server.  A DEDICATED server usually runs its OS
        // in UTC, so the operator can name the intended timezone two ways and
        // we shift to it:
        //   1. OWP_SERVER_UTC_OFFSET_HOURS env var ("-5", "1", "5.5") — a fixed
        //      UTC offset, or
        //   2. a region code as a whole token in the server name ("...CHI...",
        //      "...LDN...") → an IANA timezone whose CURRENT (DST-aware) offset
        //      is recomputed on every read.
        // With neither set we use DateTime.Now, so this never changes behaviour
        // for a normally-configured host.
        //
        // _offsetResolved latches once the source is known (the env var + server
        // name are fixed for the session) so we stop probing each tick;
        // _fixedOffsetHours holds a resolved env offset, _tz a resolved region
        // timezone (mutually exclusive; both null ⇒ "use the local clock").
        private static bool _offsetResolved;
        private static float? _fixedOffsetHours;
        private static TimeZoneInfo _tz;

        // Distinctive region codes that may appear as a whole token in the
        // server name → IANA timezone id.  Deliberately excludes short /
        // dictionary-word codes (ny, la, eu, de, uk, au, jp, sg, east, …) that
        // would false-match ordinary server names ("LA Kings", "The EU Lobby").
        // Operators with an unlisted region use OWP_SERVER_UTC_OFFSET_HOURS.
        // Resolved via TimeZoneInfo so the offset follows DST; Linux (where
        // dedicated servers run) ships the IANA tz database.
        private static readonly System.Collections.Generic.Dictionary<string, string> _regionTz =
            new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase)
        {
            { "chi", "America/Chicago" },     { "dal", "America/Chicago" },
            { "nyc", "America/New_York" },    { "eus", "America/New_York" },
            { "lax", "America/Los_Angeles" }, { "wus", "America/Los_Angeles" },
            { "den", "America/Denver" },
            { "ldn", "Europe/London" },       { "lon", "Europe/London" },
            { "fra", "Europe/Berlin" },       { "ger", "Europe/Berlin" },
            { "ams", "Europe/Amsterdam" },
            { "par", "Europe/Paris" },
            { "syd", "Australia/Sydney" },
            { "tok", "Asia/Tokyo" },
            { "sgp", "Asia/Singapore" },
        };

        // True (with the current offset hours) when an explicit offset source is
        // configured; false → the caller uses the OS local clock.
        private static bool TryGetServerUtcOffsetHours(out float hours)
        {
            if (!_offsetResolved) ResolveOffsetSource();
            if (_fixedOffsetHours.HasValue) { hours = _fixedOffsetHours.Value; return true; }
            if (_tz != null)
            {
                // Recompute each call so the offset follows DST across a
                // long-running session.
                hours = (float)_tz.GetUtcOffset(DateTime.UtcNow).TotalHours;
                return true;
            }
            hours = 0f;
            return false;
        }

        private static void ResolveOffsetSource()
        {
            // 1) Explicit operator override via env var (decimal hours).
            try
            {
                var raw = Environment.GetEnvironmentVariable("OWP_SERVER_UTC_OFFSET_HOURS");
                if (!string.IsNullOrEmpty(raw)
                    && float.TryParse(raw, System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                {
                    _fixedOffsetHours = parsed;
                    _offsetResolved   = true;
                    Debug.Log("[OWP] Server time UTC offset = " + parsed + "h (OWP_SERVER_UTC_OFFSET_HOURS).");
                    return;
                }
            }
            catch { }

            // 2) Region code in the server name.  The name is null very early in
            //    boot — leave _offsetResolved false and retry until it lands.
            string name = null;
            try { name = GameApi.Find<ServerManager>()?.ServerConfig?.name; }
            catch { }
            if (string.IsNullOrEmpty(name)) return;

            // Name is available (and fixed for the session) — final resolution,
            // whether or not a code matched (so we stop probing afterwards).
            _offsetResolved = true;

            var tokens = name.Split(new[] { ' ', '-', '_', '|', '.', ',', '[', ']', '(', ')', '/', ':', '#' },
                                    System.StringSplitOptions.RemoveEmptyEntries);
            foreach (var tok in tokens)
            {
                if (!_regionTz.TryGetValue(tok, out var tzId)) continue;
                try
                {
                    _tz = TimeZoneInfo.FindSystemTimeZoneById(tzId);
                    Debug.Log("[OWP] Server time timezone = " + tzId + " (region '" + tok
                              + "' in server name \"" + name + "\").");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Region tz lookup failed for '" + tzId + "': " + ex.Message);
                }
                return;
            }
        }

        /// <summary>
        /// Server's current in-world seconds-of-day (since midnight).  Uses the
        /// host OS local clock by default; a dedicated server can shift to its
        /// intended timezone via OWP_SERVER_UTC_OFFSET_HOURS or a region code in
        /// the server name (see <see cref="TryGetServerUtcOffsetHours"/>).
        /// </summary>
        private static float ServerSecondsOfDay()
        {
            double sec = TryGetServerUtcOffsetHours(out float offset)
                ? DateTime.UtcNow.TimeOfDay.TotalSeconds + offset * 3600.0
                : DateTime.Now.TimeOfDay.TotalSeconds;   // OS-local (host's clock)
            sec %= SECONDS_PER_DAY;
            if (sec < 0.0) sec += SECONDS_PER_DAY;
            return (float)sec;
        }

        /// <summary>
        /// Server → one client: push the host's current local clock so the
        /// joiner's lighting is correct immediately.  No-op off-server.
        /// </summary>
        public static void SendServerTimeToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            try
            {
                var writer = new FastBufferWriter(8, Allocator.Temp, 16);
                try
                {
                    writer.WriteValueSafe(ServerSecondsOfDay());
                    cmm.SendNamedMessage(CMM_SERVER_TIME, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendServerTimeToClient failed: " + ex.Message);
            }
        }

        /// <summary>Server → all clients: rebroadcast the host clock.</summary>
        public static void BroadcastServerTime()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            float secOfDay = ServerSecondsOfDay();

            // Host can't CMM itself — seed the static fields directly so the
            // host's own DayNightCycle reads a "server time" identical to its
            // local clock through the same GetServerTimeOfDayHours path.
            if (nm.IsHost)
            {
                _serverSecondsOfDayAtSync = secOfDay;
                _serverTimeSyncRealtime   = Time.realtimeSinceStartup;
                _hasServerTime            = true;
            }

            try
            {
                var writer = new FastBufferWriter(8, Allocator.Temp, 16);
                try
                {
                    writer.WriteValueSafe(secOfDay);
                    cmm.SendNamedMessageToAll(CMM_SERVER_TIME, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastServerTime failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Pumped from <see cref="PuckAttackBehaviour.Update"/> (server side).
        /// Rebroadcasts the host clock once per
        /// <see cref="SERVER_TIME_INTERVAL_SEC"/> while the open world is live.
        /// </summary>
        internal static void TickServerTimeBroadcast()
        {
            if (!ServerOpenWorldActive) return;

            float now = Time.unscaledTime;
            if (now < _nextServerTimeBroadcast) return;
            _nextServerTimeBroadcast = now + SERVER_TIME_INTERVAL_SEC;
            BroadcastServerTime();
        }

        private static void OnServerTimeMessage(ulong senderId, FastBufferReader reader)
        {
            // Host seeds these fields directly in BroadcastServerTime; ignore
            // any loopback so the host never overwrites its own fresh value.
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out float secOfDay);
                _serverSecondsOfDayAtSync = secOfDay;
                _serverTimeSyncRealtime   = Time.realtimeSinceStartup;
                _hasServerTime            = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnServerTimeMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server-side queued pending: drain on the main thread by
        /// <c>PuckAttackBehaviour.Update</c>.  Carries the server's
        /// elapsed time at send and the local time at receive so the
        /// client can age-correct before seeking.
        /// </summary>
        public struct PendingTheatreSync
        {
            public float ServerElapsedSec;
            public float LocalReceivedAt;
        }
        public static readonly System.Collections.Generic.Queue<PendingTheatreSync> PendingTheatreSyncs
            = new System.Collections.Generic.Queue<PendingTheatreSync>();

        /// <summary>
        /// Client-side mirror of the server's admin gate for the local player.
        /// True when the server told us "you're admin" via
        /// <c>OWPMOD/AdminStatus</c>.  Defaults true on host (server side) and
        /// false on a pure client until the message arrives.  Resets to false
        /// on disconnect / ModPresence.Deactivate.
        /// </summary>
        public static bool IsLocalAdmin { get; private set; }

        /// <summary>
        /// Fires when <see cref="IsLocalAdmin"/> flips so the UI can rebuild
        /// the COMMANDS / HELP tabs to reveal or hide admin-only rows.
        /// </summary>
        public static event System.Action OnLocalAdminChanged;

        internal static void SetLocalAdmin(bool v)
        {
            if (IsLocalAdmin == v) return;
            IsLocalAdmin = v;
            try { OnLocalAdminChanged?.Invoke(); }
            catch (Exception ex) { Debug.LogWarning("[OWP] OnLocalAdminChanged handler threw: " + ex.Message); }
        }

        // Set by the receiver so the PuckAttackBehaviour can apply visuals
        // on its next Update tick (we cannot directly call into the behaviour
        // from a Netcode callback because we may not be on the main thread).
        public static bool PendingClientEnter;
        public static bool PendingClientLeave;

        // League Race track id received from the server; applied on the main
        // thread by PuckAttackBehaviour.Update (ApplyPendingLeagueRaceTrack).
        public static bool PendingLeagueRaceTrack;
        public static byte PendingLeagueRaceNumber;
        public static byte ActiveLeagueRaceNumber;

        // Parkour rosters received from the server, drained on the main thread.
        public static readonly Queue<ulong[]> PendingParkourParticipantsQueue = new Queue<ulong[]>();

        // Prop-spawn payloads received from CMM, drained on the main thread by
        // PuckAttackBehaviour.Update so we don't instantiate from a Netcode
        // callback (potentially off the main thread).  PendingPropClear is a
        // simple latch since the client side is "destroy everything".
        public struct PendingPropSpawn
        {
            public ushort   Id;
            public PropType Type;
            public Vector3  Pos;
            public Quaternion Rot;
            public float    Scale;
            // Owner of this prop (currently only meaningful for Target —
            // 0 / ServerClientId for non-owned props like gates / zigzags
            // / grid references).  Used client-side to tint per-player
            // targets: green if the local client owns it, red otherwise.
            public ulong    OwnerClientId;
        }
        public static readonly System.Collections.Generic.Queue<PendingPropSpawn> PendingPropSpawns
            = new System.Collections.Generic.Queue<PendingPropSpawn>();

        public struct PendingPropMove
        {
            public ushort     Id;
            public Vector3    Pos;
            public Quaternion Rot;
        }
        public static readonly System.Collections.Generic.Queue<PendingPropMove> PendingPropMoves
            = new System.Collections.Generic.Queue<PendingPropMove>();

        public static readonly System.Collections.Generic.Queue<ushort> PendingPropDespawns
            = new System.Collections.Generic.Queue<ushort>();

        public static bool PendingPropClear;

        // ────────────────────────────────────────────────────────────────
        // Lifecycle
        // ────────────────────────────────────────────────────────────────

        /// <summary>Re-registers handlers if NetworkManager has come up since last call.</summary>
        public static void EnsureRegistered()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null)
            {
                _cmm = null;
                _registered = false;
                // Lost the NetworkManager entirely (returned to main menu, etc).
                // Tear down ModPresence so any client-side patches revert.
                if (_wasClient || _wasServer)
                {
                    _wasClient = false;
                    _wasServer = false;
                    ModPresence.Deactivate();
                }
                return;
            }

            // Re-applies a free-blade player's widened clamp after a respawn hands
            // out a fresh PlayerInput (server only; self-gates).
            FreeBladeServer.TickReapply();

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            if (_cmm != cmm)
            {
                Unregister();
                _cmm = cmm;
            }

            if (!_registered)
            {
                try
                {
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_ENTER, OnEnterMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_LEAVE, OnLeaveMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_OPEN_WORLD_CMD,   OnCommandMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_HELLO,            OnHelloMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_SPAWN,       OnPropSpawnMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_CLEAR,       OnPropClearMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_MOVE,        OnPropMoveMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PROP_DESPAWN,     OnPropDespawnMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_ACTIVITY,         OnActivityMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CHUNKS,           ChunkSyncClient.OnChunkMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_ADMIN_STATUS,     OnAdminStatusMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CONFIG_PRESET,    OnConfigPresetMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CUSTOM_CONFIG,    OnCustomConfigMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_DARTS_CHALLENGE,  OnDartsChallengePopupMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_THEATRE_SYNC,     OnTheatreSyncMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_SNAP,       OnLobbySnapMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_ACTION,     OnLobbyActionMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LOBBY_INVITE,     OnLobbyInviteMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_ACTIVE_ACTIVITY,  OnActiveActivityMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PARKOUR_PARTICIPANTS, OnParkourParticipantsMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LEAGUE_RACE_TRACK,  OnLeagueRaceTrackMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LEAGUE_RACE_PRESET, OnLeagueRacePresetMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_RUNNING_ACTIVITY, OnRunningActivityMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PLAYER_RECORD,    OnPlayerRecordMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_LEADERBOARD,      OnLeaderboardMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PLAYTIME_ACTIVITY, OnPlaytimeActivityMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_CURLING_STONE,    OnCurlingStoneMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_PUCK_LOCK,        OnPuckLockMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_SERVER_TIME,      OnServerTimeMessage);
                    _cmm.RegisterNamedMessageHandler(CMM_FLOAT_TEXT,       OnFloatTextMessage);
                    _registered = true;
                    Debug.Log("[OWP] CMM handlers registered (Enter/Leave/Cmd/Hello/PropSpawn/PropClear/PropMove/Chunks/AdminStatus/ConfigPreset/CustomConfig/DartsChallenge/Lobby).");
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to register CMM handlers: " + ex.Message);
                }
            }

            // Server-only: hook OnClientConnectedCallback so late joiners can
            // be told to spawn the open world visuals.  (Without this, a
            // player who joins AFTER /openworld was invoked will see the
            // server colliders but no renderers.)
            if (nm.IsServer && (_nmForCallback != nm || !_connectCallbackHooked))
            {
                UnhookConnectCallback();
                try
                {
                    nm.OnClientConnectedCallback += OnClientConnected_Server;
                    _nmForCallback = nm;
                    _connectCallbackHooked = true;
                    Debug.Log("[OWP] OnClientConnectedCallback hooked (server).");

                    // Bootstrap: anyone already connected before we hooked
                    // the callback never received Hello.  Sweep ConnectedClients
                    // and ship the handshake bundle to each so their F1 menu
                    // works without requiring a reconnect.  Mirrors what
                    // OnClientConnected_Server would have done if it had fired
                    // for them.
                    foreach (ulong existingId in nm.ConnectedClientsIds)
                    {
                        if (nm.IsHost && existingId == nm.LocalClientId) continue;
                        try
                        {
                            SendHelloToClient(existingId);
                            SendAdminStatusToClient(existingId);
                            PerPlayerConfigManager.SendAllPresetsToClient(existingId);
                            PlayerRecords.SyncToClientOnConnect(existingId);
                            if (ServerOpenWorldActive)
                            {
                                SendEnterToClient(existingId);
                                SendTheatreSyncToClient(existingId);
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.LogWarning("[OWP] Bootstrap handshake to client " + existingId + " failed: " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to hook OnClientConnectedCallback: " + ex.Message);
                }
            }

            // Local-client disconnect notification.  When the local NM stops
            // being a client (kicked / left server) we want to tear down
            // ModPresence — the polling fallback below also covers it but the
            // event-driven path is snappier.  Track which NM we hooked so a
            // singleton swap (main menu → new server → another server) re-binds
            // to the fresh NM instead of leaving the callback dangling on a
            // recycled one.
            // Hook the disconnect callback on EITHER server or client.
            // The original gate (nm.IsClient only) covered the local-
            // client ModPresence teardown path; dedicated servers were
            // missed.  Adding nm.IsServer too means DartsDuel's
            // auto-cancel on duellist disconnect fires on dedicated
            // servers as well — the OnClientDisconnect_Local handler
            // routes server-side disconnects to DartsDuel and local-
            // client disconnects to ModPresence.Deactivate.
            if ((nm.IsClient || nm.IsServer)
                && (_nmForDisconnectCallback != nm || !_disconnectCallbackHooked))
            {
                UnhookDisconnectCallback();
                try
                {
                    nm.OnClientDisconnectCallback += OnClientDisconnect_Local;
                    _nmForDisconnectCallback = nm;
                    _disconnectCallbackHooked = true;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] Failed to hook OnClientDisconnectCallback: " + ex.Message);
                }
            }

            // ─ ModPresence state machine ───────────────────────────────
            // Server side: we authored the mod, so we're always "modded".
            // Activate as soon as IsServer goes true.
            if (nm.IsServer)
            {
                ModPresence.Activate();
            }
            // Transition detection: we WERE a client/server and now we're not.
            // This happens on disconnect — make the mod inert again.
            if ((_wasClient && !nm.IsClient) || (_wasServer && !nm.IsServer))
            {
                if (!nm.IsServer && !nm.IsClient)
                    ModPresence.Deactivate();
            }

            // Session-change detection for pure clients.  When LocalClientId
            // changes (= we joined a different server) we treat it as a brand
            // new session and force-reset ModPresence; the new server's
            // OWPMOD/Hello has to re-confirm modded status before F1 /
            // keybinds work again.  Covers the modded-server → vanilla-server
            // case where Unity Netcode skips the disconnect callback during a
            // direct swap and the legacy "both IsServer + IsClient false"
            // gate above never fires.  Hosts are exempt because their
            // IsServer path keeps the mod active independently.
            if (nm.IsClient && !nm.IsServer)
            {
                if (_lastSeenLocalClientId != nm.LocalClientId)
                {
                    if (ModPresence.Active)
                    {
                        Debug.Log("[OWP] Session change detected (LocalClientId "
                                  + _lastSeenLocalClientId + " → " + nm.LocalClientId
                                  + ") — deactivating ModPresence until new Hello arrives.");
                        ModPresence.Deactivate();
                    }
                    _lastSeenLocalClientId = nm.LocalClientId;
                }
            }
            else if (!nm.IsClient)
            {
                _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;
            }

            _wasClient = nm.IsClient;
            _wasServer = nm.IsServer;
        }

        public static void Shutdown()
        {
            Unregister();
            UnhookConnectCallback();
            UnhookDisconnectCallback();
            _cmm = null;
            _wasClient = false;
            _wasServer = false;
            _lastSeenLocalClientId = NO_LOCAL_CLIENT_ID;
            PendingClientEnter = false;
            PendingClientLeave = false;
            PendingLeagueRaceTrack = false;
            PendingLeagueRaceNumber = 0;
            ActiveLeagueRaceNumber = 0;
            PendingConfigPresets.Clear();
            PendingTheatreSyncs.Clear();
            PendingParkourParticipantsQueue.Clear();
            ParkourMinigame.ResetClientVisuals();
            ServerOpenWorldActive = false;
            _showcaseEpochUnscaled = NO_SHOWCASE_EPOCH;
            _nextTheatreSyncBroadcast = 0f;
            // Drop the cached host clock so the next session re-syncs from
            // scratch (and AUTO+server falls back to local until it does).
            _hasServerTime = false;
            _serverSecondsOfDayAtSync = 0f;
            _serverTimeSyncRealtime = 0f;
            _nextServerTimeBroadcast = 0f;
            // Reset client-side mirrors so a disconnect doesn't leave
            // the next connection's UI carrying the previous session's
            // active-activity flag (the "LIVE / CANCEL" row) or stale
            // LobbySnapshots (ghost lobbies in the side panel until the
            // new server's first BroadcastLobbySnapshot lands).  Fire
            // the change events so any still-subscribed UI repaints
            // empty before the next snapshot arrives.
            if (ActiveActivityMask != ActiveActivityNone)
            {
                ActiveActivityMask = ActiveActivityNone;
                try { OnActiveActivityChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnActiveActivityChanged (shutdown) threw: " + ex.Message); }
            }
            if (LobbySnapshots.Length > 0)
            {
                LobbySnapshots = System.Array.Empty<LobbySnapshot>();
                try { OnLobbySnapshotChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnLobbySnapshotChanged (shutdown) threw: " + ex.Message); }
            }
            SetLocalAdmin(false);
        }

        /// <summary>
        /// Client-side: wipe cached lobby + active-activity state and
        /// fire the change events so any subscribed UI (notably the
        /// queue-area prompt and the side panel) repaints empty.
        /// Called from <see cref="ModPresence.Deactivate"/> so a
        /// disconnect doesn't leave the previous server's "Your lobby
        /// 1/4 ready" popup floating on the main-menu backdrop.
        /// </summary>
        public static void ResetClientLobbyAndActivityState()
        {
            ActiveLeagueRaceNumber = 0;
            PendingLeagueRaceNumber = 0;
            PendingLeagueRaceTrack = false;
            PendingParkourParticipantsQueue.Clear();
            ParkourMinigame.ResetClientVisuals();
            LeagueRaceTracks.ApplyActiveRace(0);
            if (ActiveActivityMask != ActiveActivityNone)
            {
                ActiveActivityMask = ActiveActivityNone;
                try { OnActiveActivityChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnActiveActivityChanged (reset) threw: " + ex.Message); }
            }
            if (LobbySnapshots.Length > 0)
            {
                LobbySnapshots = System.Array.Empty<LobbySnapshot>();
                try { OnLobbySnapshotChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnLobbySnapshotChanged (reset) threw: " + ex.Message); }
            }
            if (RunningActivities.Length > 0)
            {
                RunningActivities = System.Array.Empty<RunningActivitySnapshot>();
                try { OnRunningActivitiesChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnRunningActivitiesChanged (reset) threw: " + ex.Message); }
            }
        }

        private static void Unregister()
        {
            if (!_registered || _cmm == null) return;
            try
            {
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_ENTER);
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_LEAVE);
                _cmm.UnregisterNamedMessageHandler(CMM_OPEN_WORLD_CMD);
                _cmm.UnregisterNamedMessageHandler(CMM_HELLO);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_SPAWN);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_CLEAR);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_MOVE);
                _cmm.UnregisterNamedMessageHandler(CMM_PROP_DESPAWN);
                _cmm.UnregisterNamedMessageHandler(CMM_ACTIVITY);
                _cmm.UnregisterNamedMessageHandler(CMM_CHUNKS);
                _cmm.UnregisterNamedMessageHandler(CMM_ADMIN_STATUS);
                _cmm.UnregisterNamedMessageHandler(CMM_CONFIG_PRESET);
                _cmm.UnregisterNamedMessageHandler(CMM_CUSTOM_CONFIG);
                _cmm.UnregisterNamedMessageHandler(CMM_DARTS_CHALLENGE);
                _cmm.UnregisterNamedMessageHandler(CMM_THEATRE_SYNC);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_SNAP);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_ACTION);
                _cmm.UnregisterNamedMessageHandler(CMM_LOBBY_INVITE);
                _cmm.UnregisterNamedMessageHandler(CMM_ACTIVE_ACTIVITY);
                _cmm.UnregisterNamedMessageHandler(CMM_PARKOUR_PARTICIPANTS);
                _cmm.UnregisterNamedMessageHandler(CMM_LEAGUE_RACE_TRACK);
                _cmm.UnregisterNamedMessageHandler(CMM_LEAGUE_RACE_PRESET);
                _cmm.UnregisterNamedMessageHandler(CMM_RUNNING_ACTIVITY);
                _cmm.UnregisterNamedMessageHandler(CMM_PLAYER_RECORD);
                _cmm.UnregisterNamedMessageHandler(CMM_LEADERBOARD);
                _cmm.UnregisterNamedMessageHandler(CMM_PLAYTIME_ACTIVITY);
                _cmm.UnregisterNamedMessageHandler(CMM_SERVER_TIME);
            }
            catch { }
            _registered = false;
        }

        private static void UnhookConnectCallback()
        {
            if (!_connectCallbackHooked || _nmForCallback == null) return;
            try { _nmForCallback.OnClientConnectedCallback -= OnClientConnected_Server; } catch { }
            _connectCallbackHooked = false;
            _nmForCallback = null;
        }

        private static void UnhookDisconnectCallback()
        {
            if (!_disconnectCallbackHooked) return;
            // Prefer the NM we actually hooked, not the current singleton —
            // those can differ after a singleton swap, and -= against the new
            // one is a silent no-op while the old one keeps the dangling ref.
            var nm = _nmForDisconnectCallback ?? NetworkManager.Singleton;
            if (nm != null)
            {
                try { nm.OnClientDisconnectCallback -= OnClientDisconnect_Local; } catch { }
            }
            _disconnectCallbackHooked = false;
            _nmForDisconnectCallback = null;
        }

        private static void OnClientDisconnect_Local(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            // Server-side: NGO fires this callback on the server for any
            // remote client that disconnects.  Notify DartsDuel so an
            // in-flight duel auto-cancels rather than stranding the
            // surviving player waiting for a vanished opponent's turn.
            if (nm.IsServer)
            {
                try { FreeBladeServer.ForgetClient(clientId); } catch { }

                try { PlayerRecords.OnClientDisconnected(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.OnClientDisconnected failed: " + ex.Message); }
                try { DartsDuel.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] DartsDuel.OnClientDisconnect threw: " + ex.Message); }
                try { TimeTrial.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] TimeTrial.OnClientDisconnect threw: " + ex.Message); }
                try { SkeeballDuel.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] SkeeballDuel.OnClientDisconnect threw: " + ex.Message); }
                // CurlingDuel was missing here: a curling participant who HARD-
                // disconnects (quit / crash / dropped connection) is gone from
                // ConnectedClientsIds, so TickSpectatorChecks' poll never sees
                // them either — leaving the round stuck waiting on the vanished
                // thrower (SpawnStoneForActiveThrower keeps returning on the null
                // Player) and unplayable for everyone else.
                try { CurlingDuel.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] CurlingDuel.OnClientDisconnect threw: " + ex.Message); }
                try { ParkourMinigame.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ParkourMinigame.OnClientDisconnect threw: " + ex.Message); }
                try { PuckOff.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PuckOff.OnClientDisconnect threw: " + ex.Message); }
                try { MyPuckMod.Lobby.ActivityLobby.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] ActivityLobby.OnClientDisconnect threw: " + ex.Message); }
                try { IdleSpawnPrompt.OnClientDisconnect(clientId); }
                catch (Exception ex) { Debug.LogWarning("[OWP] IdleSpawnPrompt.OnClientDisconnect threw: " + ex.Message); }
            }

            // Only deactivate when the LOCAL client is the one disconnecting.
            // On a server, this callback also fires for remote clients leaving —
            // we don't care about those for ModPresence.
            if (!nm.IsServer && clientId == nm.LocalClientId)
            {
                ModPresence.Deactivate();
            }
        }

        private static void OnClientConnected_Server(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            try { PlayerRecords.OnClientConnected(clientId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.OnClientConnected failed: " + ex.Message); }

            // Always send Hello first — this is the signal pure clients use to
            // gate ModPresence.  Hosts skip self-send (no point) since the
            // host already activates via IsServer.  Admin-status is sent
            // immediately after so the client's F1 menu knows which rows to
            // show before they ever open it.
            if (!(nm.IsHost && clientId == nm.LocalClientId))
            {
                SendHelloToClient(clientId);
                SendAdminStatusToClient(clientId);

                // Retry the handshake once a second later.  Some clients
                // haven't yet registered their CMM handler when the
                // immediate Hello goes out (mod-load race with Netcode's
                // connect sequence).  Without the retry, those clients'
                // ModPresence stays inactive and their F1 menu does
                // nothing.  Re-sending 1 s later catches the slow-load
                // path; if the client really is vanilla, the resend is
                // received and dropped harmlessly.
                var pab = PuckAttackBehaviour.Instance;
                if (pab != null && pab.isActiveAndEnabled)
                    pab.StartCoroutine(ResendHandshakeLater(clientId, 1f));

                // Push the host clock so the joiner's day/night lighting is
                // right the moment they enter the open world — independent of
                // whether it's active yet (the periodic tick only runs while
                // active, so a pre-activation joiner would otherwise wait).
                SendServerTimeToClient(clientId);
            }

            // Late-join: push every active non-Vanilla preset so the new
            // client sees existing players' resized pucks immediately
            // instead of normal-sized until the owner re-spawns.
            try { PerPlayerConfigManager.SendAllPresetsToClient(clientId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] SendAllPresetsToClient failed: " + ex.Message); }

            // Push the connecting client their own activity records so the
            // HUD's idle area label can show their PB suffix immediately.
            try { PlayerRecords.SyncToClientOnConnect(clientId); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.SyncToClientOnConnect failed: " + ex.Message); }

            if (ParkourMinigame.IsActive)
            {
                try { SendParkourParticipantsToClient(clientId, ParkourMinigame.GetParticipantIds()); }
                catch (Exception ex) { Debug.LogWarning("[OWP] Late-join Parkour roster send failed: " + ex.Message); }
            }

            if (!ServerOpenWorldActive) return;
            // Host's own clientId doesn't need a CMM message — it already
            // spawned visuals locally when /openworld ran.
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            SendEnterToClient(clientId);
            SendTheatreSyncToClient(clientId);
            SendLeagueRaceTrackToClient(clientId);

            // Late-join: ship the current active-activity flag so a
            // joiner sees the "RUNNING — Cancel" row immediately,
            // without waiting for the next state change to re-broadcast.
            try
            {
                var cmm = nm.CustomMessagingManager;
                if (cmm != null)
                {
                    var w = new FastBufferWriter(1, Allocator.Temp, 1);
                    try
                    {
                        w.WriteValueSafe(ActiveActivityMask);
                        cmm.SendNamedMessage(CMM_ACTIVE_ACTIVITY, clientId, w);
                    }
                    finally { w.Dispose(); }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Late-join ActiveActivity send failed: " + ex.Message);
            }

            // Late-join: ship the rich running-activity detail too so the
            // joiner's LIVE cards show players / mode / standings / elapsed
            // immediately instead of an empty card until the next ~1s tick.
            try { SendRunningActivitiesToClient(clientId); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Late-join RunningActivities send failed: " + ex.Message);
            }

            // Late-join: re-broadcast the current lobby snapshot so the
            // joiner's side panel + queue-area prompt see existing
            // lobbies immediately.  Without this, their LobbySnapshots
            // stays empty until the next host/join/leave mutation, so
            // walking into a queue area shows "No lobby. HOST one." even
            // when a lobby IS open — pressing H then gets a confusing
            // "already hosted, join instead" feedback.  Cheap: one
            // payload encode, one CMM send.
            try { BroadcastLobbySnapshot(); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Late-join lobby snapshot send failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Re-fires the Hello + AdminStatus + puck-scale bundle to a single
        /// client after a delay.  Backup for the case where the client's
        /// CMM handler wasn't registered yet when the immediate dispatch
        /// in <see cref="OnClientConnected_Server"/> fired.  No-op if the
        /// client disconnected during the delay.
        /// </summary>
        private static System.Collections.IEnumerator ResendHandshakeLater(ulong clientId, float delaySec)
        {
            yield return new UnityEngine.WaitForSeconds(delaySec);

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) yield break;
            // Explicit loop instead of LINQ Contains — Unity.Collections.
            // FixedStringMethods.Contains is also in scope and the compiler
            // picks the wrong overload for ulong.
            bool stillConnected = false;
            foreach (var id in nm.ConnectedClientsIds)
            {
                if (id == clientId) { stillConnected = true; break; }
            }
            if (!stillConnected) yield break;
            if (nm.IsHost && clientId == nm.LocalClientId) yield break;

            try
            {
                SendHelloToClient(clientId);
                SendAdminStatusToClient(clientId);
                PerPlayerConfigManager.SendAllPresetsToClient(clientId);
                Debug.Log("[OWP] Resent handshake to client " + clientId + " (1 s retry).");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] Handshake retry to client " + clientId + " failed: " + ex.Message);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Server → all clients broadcasts
        // ────────────────────────────────────────────────────────────────

        /// <summary>Server: broadcast "enter open world" to every connected client.</summary>
        public static void BroadcastEnter()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            // Avoid the "clientIds is empty" error from SendNamedMessageToAll
            // when only the host is connected.
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0)
            {
                Debug.Log("[OWP] BroadcastEnter: no remote clients, nothing to send.");
                return;
            }

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_ENTER, writer);
                    Debug.Log("[OWP] Sent OpenWorld ENTER to " + remoteClients + " clients.");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastEnter failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: announce "this server has the mod" to a single client.
        /// Sent on every client connect.  Vanilla servers never send this,
        /// so client-side ModPresence stays inactive there.
        /// </summary>
        public static void SendHelloToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    cmm.SendNamedMessage(CMM_HELLO, clientId, writer);
                    Debug.Log("[OWP] Sent Hello to client " + clientId + ".");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendHelloToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: tell <paramref name="clientId"/> whether they are an admin
        /// on this server.  Sent right after Hello and any time the gate
        /// result might have changed (mostly the connect path; promotions
        /// mid-session aren't surfaced through any vanilla event we can hook).
        /// Computed using the same <c>PuckAttackBehaviour.IsHostOrAdmin</c>
        /// path that gates the actual command handlers.
        /// </summary>
        public static void SendAdminStatusToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            bool isAdmin;
            try { isAdmin = PuckAttackBehaviour.IsHostOrAdminPublic(clientId); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendAdminStatusToClient: IsHostOrAdminPublic threw: " + ex.Message);
                return;
            }

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(isAdmin ? (byte)1 : (byte)0);
                    cmm.SendNamedMessage(CMM_ADMIN_STATUS, clientId, writer);
                    Debug.Log("[OWP] AdminStatus → client " + clientId + ": " + (isAdmin ? "admin" : "not admin") + ".");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendAdminStatusToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → all clients: "puck <paramref name="puckId"/> is owned by
        /// a player whose config preset is <paramref name="preset"/> and
        /// whose puck should render at scale <paramref name="puckScale"/>".
        /// Server-side helpers resolve the scale (custom-aware) and pass
        /// it in.  Clients write it directly to the puck transform on
        /// receipt — no per-preset lookup needed, so Custom pucks render
        /// at the owner's chosen size even though remotes don't know the
        /// owner's other custom values.
        /// </summary>
        public static void BroadcastConfigPreset(ushort puckId, ConfigPreset preset)
        {
            ulong ownerId = OwnerOfPuck(puckId);
            if (ownerId == NOT_FOUND_OWNER)
            {
                // Unowned puck (vanilla face-off puck, stale id, etc.).  Skip
                // the broadcast — we'd otherwise resolve scale against the
                // host's custom values, which would mis-scale unrelated pucks.
                Debug.LogWarning("[OWP] BroadcastConfigPreset: owner not found for puckId=" + puckId + " — skipping.");
                return;
            }
            BroadcastConfigPreset(puckId, preset,
                PerPlayerConfigManager.ResolvedPuckScaleVec(ownerId, preset));
        }

        // Sentinel for OwnerOfPuck "not found".  Distinct from
        // NetworkManager.ServerClientId so callers can tell apart
        // "the host owns this" from "no owner could be identified".
        private const ulong NOT_FOUND_OWNER = ulong.MaxValue;

        private static void BroadcastConfigPreset(ushort puckId, ConfigPreset preset, Vector3 puckScale)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                // 2 (id) + 1 (preset byte) + 12 (per-axis puck scale) = 15 bytes.
                var writer = new FastBufferWriter(24, Allocator.Temp, 48);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe((byte)preset);
                    writer.WriteValueSafe(puckScale.x);
                    writer.WriteValueSafe(puckScale.y);
                    writer.WriteValueSafe(puckScale.z);
                    cmm.SendNamedMessageToAll(CMM_CONFIG_PRESET, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastConfigPreset failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → single client: targeted version of <see cref="BroadcastConfigPreset"/>.
        /// Used by the late-join bulk push so new joiners see existing
        /// resized pucks at the correct size before the owners re-spawn.
        /// </summary>
        public static void SendConfigPresetToClient(ulong clientId, ushort puckId, ConfigPreset preset)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            ulong ownerId = OwnerOfPuck(puckId);
            if (ownerId == NOT_FOUND_OWNER)
            {
                Debug.LogWarning("[OWP] SendConfigPresetToClient: owner not found for puckId=" + puckId + " — skipping.");
                return;
            }
            Vector3 puckScale = PerPlayerConfigManager.ResolvedPuckScaleVec(ownerId, preset);
            try
            {
                var writer = new FastBufferWriter(24, Allocator.Temp, 48);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe((byte)preset);
                    writer.WriteValueSafe(puckScale.x);
                    writer.WriteValueSafe(puckScale.y);
                    writer.WriteValueSafe(puckScale.z);
                    cmm.SendNamedMessage(CMM_CONFIG_PRESET, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendConfigPresetToClient failed: " + ex.Message);
            }
        }

        // Reverse-lookup helper.  Server-only.  Used to resolve the owner
        // when we only have a puck NetworkObjectId in hand (broadcast paths).
        // Returns <see cref="NOT_FOUND_OWNER"/> when no tracked owner exists
        // (vanilla face-off puck, stale id, etc.) — callers should skip the
        // broadcast in that case rather than substituting ServerClientId,
        // which would incorrectly resolve scale against the host's own
        // custom values.
        private static ulong OwnerOfPuck(ushort puckId)
        {
            var pm = GameApi.Find<PuckManager>();
            if (pm == null) return NOT_FOUND_OWNER;
            foreach (var puck in GameApi.GetPucks())
            {
                if (puck == null) continue;
                if ((ushort)puck.NetworkObjectId != puckId) continue;
                var owner = PerPlayerConfigManager.TryGetOwnerOfPuck(puck);
                return owner != null ? owner.OwnerClientId : NOT_FOUND_OWNER;
            }
            return NOT_FOUND_OWNER;
        }

        /// <summary>Server: send "enter open world" to a single client (late joiner).</summary>
        public static void SendEnterToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    cmm.SendNamedMessage(CMM_OPEN_WORLD_ENTER, clientId, writer);
                    Debug.Log("[OWP] Sent OpenWorld ENTER to late-joining client " + clientId + ".");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendEnterToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → all clients (and host short-circuit): "the theatre
        /// showcase video should be at <c>GetShowcaseElapsedSeconds()</c>
        /// right now".  No-op if the epoch hasn't been captured yet
        /// (no open world has been activated this process).  Fired on
        /// every Enter broadcast / per-client Enter send and every
        /// <see cref="THEATRE_SYNC_INTERVAL_SEC"/> from
        /// <see cref="PuckAttackBehaviour.Update"/>.
        /// </summary>
        public static void BroadcastTheatreSync()
        {
            if (_showcaseEpochUnscaled < 0f) return;
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            float elapsed = GetShowcaseElapsedSeconds();

            // Host: apply locally (CMM won't loop back).  Dedicated
            // server has no VideoPlayer to drive, so skip the local
            // apply when we're a non-host server.
            if (nm.IsHost) ApplyTheatreSyncLocally(elapsed);

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(8, Allocator.Temp, 16);
                try
                {
                    writer.WriteValueSafe(elapsed);
                    cmm.SendNamedMessageToAll(CMM_THEATRE_SYNC, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastTheatreSync failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → single client: same payload as
        /// <see cref="BroadcastTheatreSync"/>.  Fired alongside
        /// <see cref="SendEnterToClient"/> so late joiners' VideoPlayer
        /// seeks to the in-progress timestamp on first prepare instead
        /// of restarting from zero.
        /// </summary>
        public static void SendTheatreSyncToClient(ulong clientId)
        {
            if (_showcaseEpochUnscaled < 0f) return;
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            if (nm.IsHost && clientId == nm.LocalClientId) return;

            try
            {
                var writer = new FastBufferWriter(8, Allocator.Temp, 16);
                try
                {
                    writer.WriteValueSafe(GetShowcaseElapsedSeconds());
                    cmm.SendNamedMessage(CMM_THEATRE_SYNC, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendTheatreSyncToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Pumped from <see cref="PuckAttackBehaviour.Update"/> on the
        /// server side.  Broadcasts a fresh sync once per
        /// <see cref="THEATRE_SYNC_INTERVAL_SEC"/> while the open world
        /// is active, so videos converge after drift across long
        /// sessions and the host's looping VideoPlayer re-aligns after
        /// a wrap.
        /// </summary>
        internal static void TickTheatreSyncBroadcast()
        {
            if (!ServerOpenWorldActive) return;
            if (_showcaseEpochUnscaled < 0f) return;

            float now = Time.unscaledTime;
            if (now < _nextTheatreSyncBroadcast) return;
            _nextTheatreSyncBroadcast = now + THEATRE_SYNC_INTERVAL_SEC;
            BroadcastTheatreSync();
        }

        /// <summary>
        /// Apply a sync timestamp directly to the local
        /// <see cref="TheatreVideoScreen"/>.  Used by the host
        /// short-circuit (no CMM self-loopback) and by the client-side
        /// drain in <c>PuckAttackBehaviour.Update</c>.
        /// </summary>
        internal static void ApplyTheatreSyncLocally(float serverElapsedSec)
        {
            TheatreVideoScreen.ApplyServerSync(serverElapsedSec, Time.realtimeSinceStartup);
        }

        private static void OnTheatreSyncMessage(ulong senderId, FastBufferReader reader)
        {
            // Host already applied locally via BroadcastTheatreSync's
            // short-circuit — skip the self-loopback (in practice CMM
            // already filters this, but the dedicated-server path runs
            // the handler register code too, and a defensive guard
            // costs nothing).
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out float elapsed);
                PendingTheatreSyncs.Enqueue(new PendingTheatreSync
                {
                    ServerElapsedSec = elapsed,
                    LocalReceivedAt  = Time.realtimeSinceStartup,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnTheatreSyncMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>Server: broadcast "leave open world" to every connected client.</summary>
        public static void BroadcastLeave()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try
                {
                    cmm.SendNamedMessageToAll(CMM_OPEN_WORLD_LEAVE, writer);
                    Debug.Log("[OWP] Sent OpenWorld LEAVE to " + remoteClients + " clients.");
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLeave failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: tell every remote client to instantiate a visual copy of
        /// <paramref name="propType"/> at the given pose/scale.  Server's own
        /// physics-bearing instance already exists locally (instantiated
        /// straight from the spawn command handler) — this is purely for
        /// remote rendering.  Without this, /target / /p1 etc only appeared
        /// on the host's machine.
        /// </summary>
        public static void BroadcastPropSpawn(ushort propId, PropType propType, Vector3 pos, Quaternion rot, float scale,
                                               ulong ownerClientId = 0)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                // 2 (id) + 1 (type) + 12 (pos) + 16 (rot) + 4 (scale) + 8 (owner) = 43 bytes, round to 64.
                var writer = new FastBufferWriter(64, Allocator.Temp, 256);
                try
                {
                    byte type = (byte)propType;
                    writer.WriteValueSafe(propId);
                    writer.WriteValueSafe(type);
                    writer.WriteValueSafe(pos);
                    writer.WriteValueSafe(rot);
                    writer.WriteValueSafe(scale);
                    writer.WriteValueSafe(ownerClientId);
                    cmm.SendNamedMessageToAll(CMM_PROP_SPAWN, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropSpawn failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: notify clients that the prop with id <paramref name="propId"/>
        /// has teleported to a new pose.  Fired by MovingTarget.Respawn so the
        /// client visual follows the authoritative server target after a hit.
        /// </summary>
        public static void BroadcastPropMove(ushort propId, Vector3 pos, Quaternion rot)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(64, Allocator.Temp, 256);
                try
                {
                    writer.WriteValueSafe(propId);
                    writer.WriteValueSafe(pos);
                    writer.WriteValueSafe(rot);
                    cmm.SendNamedMessageToAll(CMM_PROP_MOVE, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropMove failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: destroy a single prop by id on every client.  Per-prop
        /// scope so target replacement / expiry doesn't wipe everything.
        /// </summary>
        public static void BroadcastPropDespawn(ushort propId)
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(4, Allocator.Temp);
                try
                {
                    writer.WriteValueSafe(propId);
                    cmm.SendNamedMessageToAll(CMM_PROP_DESPAWN, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropDespawn failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → single client: start (or end) an activity on the
        /// client's HUD overlay (ActivityHud).  Host invokes the local
        /// ActivityHud directly instead of going through CMM (CMM doesn't
        /// loop back to self).  kind=1 → begin; kind=0 → end (label +
        /// duration ignored on end).
        /// </summary>
        public static void SendActivityToClient(ulong clientId, bool begin, string label, float durationSeconds)
        {
            // Host short-circuit: when sending to ourselves, just drive
            // the local ActivityHud — CMM SendNamedMessage to self is a
            // no-op in NGO.
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyActivityLocally(begin, label, durationSeconds);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] labelBytes = string.IsNullOrEmpty(label)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(label);

                // 1 (kind) + 4 (duration) + 2 (label len) + N (label) bytes.
                int size = 1 + 4 + 2 + labelBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 256);
                try
                {
                    byte kind = (byte)(begin ? 1 : 0);
                    writer.WriteValueSafe(kind);
                    writer.WriteValueSafe(durationSeconds);
                    ushort labelLen = (ushort)labelBytes.Length;
                    writer.WriteValueSafe(labelLen);
                    for (int i = 0; i < labelBytes.Length; i++)
                        writer.WriteValueSafe(labelBytes[i]);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendActivityToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Score-display variant of <see cref="SendActivityToClient"/>.
        /// Two strings (phase text + time text) written verbatim into
        /// the HUD labels — no 3-2-1-GO countdown, no auto-decrementing
        /// MM:SS clock.  Used by DartsDuel.BroadcastStateHud so per-dart
        /// score updates don't keep restarting the target-session
        /// countdown.
        /// </summary>
        // <paramref name="participantKind"/> tags this client as an
        // active participant of a specific lobby minigame (0xFF = none /
        // not a lobby game).  The client stores it on the ActivityHud so
        // the "leave the play area" prompt knows which game it's in and
        // which queue area to watch.  Trailing byte so the existing
        // phase/time decode is untouched up to that point.
        public static void SendScoreActivityToClient(ulong clientId, string phaseText, string timeText,
            byte participantKind = 0xFF)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyScoreActivityLocally(phaseText, timeText, participantKind);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] phaseBytes = string.IsNullOrEmpty(phaseText)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(phaseText);
                byte[] timeBytes  = string.IsNullOrEmpty(timeText)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(timeText);

                // 1 (kind=2) + 2 (phaseLen) + N + 2 (timeLen) + M + 1 (participantKind) bytes.
                int size = 1 + 2 + phaseBytes.Length + 2 + timeBytes.Length + 1;
                var writer = new FastBufferWriter(size, Allocator.Temp, 512);
                try
                {
                    writer.WriteValueSafe((byte)2);  // score-display kind
                    writer.WriteValueSafe((ushort)phaseBytes.Length);
                    for (int i = 0; i < phaseBytes.Length; i++)
                        writer.WriteValueSafe(phaseBytes[i]);
                    writer.WriteValueSafe((ushort)timeBytes.Length);
                    for (int i = 0; i < timeBytes.Length; i++)
                        writer.WriteValueSafe(timeBytes[i]);
                    writer.WriteValueSafe(participantKind);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendScoreActivityToClient failed: " + ex.Message);
            }
        }

        // Drained on the client side from PuckAttackBehaviour.Update so
        // ActivityHud writes happen on the main thread (CMM callbacks
        // arrive on a network thread).  Kind distinguishes the three
        // wire formats: end, begin (countdown), score-display.
        public enum ActivityKind : byte { End = 0, Begin = 1, ScoreDisplay = 2, Warning = 3, WarningClear = 4, RespawnTip = 5, IdleSpawnPrompt = 6 }
        public struct PendingActivity
        {
            public ActivityKind Kind;
            public string Label;
            public float  DurationSeconds;
            public string TimeLine;          // score-display only
            public byte   ParticipantKind;   // score-display only; 0xFF = none
        }
        public static readonly System.Collections.Generic.Queue<PendingActivity> PendingActivities
            = new System.Collections.Generic.Queue<PendingActivity>();

        private static void OnActivityMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host path uses ApplyActivityLocally
            try
            {
                reader.ReadValueSafe(out byte kindByte);
                if (kindByte == 2)
                {
                    // Score-display: phase string + time string, no
                    // duration, then a trailing participant-kind byte
                    // (0xFF = not a lobby minigame).
                    string phase = ReadStringFrom(reader);
                    string time  = ReadStringFrom(reader);
                    reader.ReadValueSafe(out byte participantKind);
                    PendingActivities.Enqueue(new PendingActivity
                    {
                        Kind            = ActivityKind.ScoreDisplay,
                        Label           = phase,
                        TimeLine        = time,
                        ParticipantKind = participantKind,
                    });
                    return;
                }
                if (kindByte == 3)
                {
                    // Warning overlay: float secondsRemaining + ushort labelLen + label.
                    reader.ReadValueSafe(out float warnSeconds);
                    string warnLabel = ReadStringFrom(reader);
                    PendingActivities.Enqueue(new PendingActivity
                    {
                        Kind            = ActivityKind.Warning,
                        Label           = warnLabel,
                        DurationSeconds = warnSeconds,
                    });
                    return;
                }
                if (kindByte == 4)
                {
                    PendingActivities.Enqueue(new PendingActivity { Kind = ActivityKind.WarningClear });
                    return;
                }
                if (kindByte == 5)
                {
                    // Respawn-puck start tip: float seconds + byte participantKind
                    // (0xFF = solo target practice / not a lobby minigame).
                    reader.ReadValueSafe(out float tipSeconds);
                    reader.ReadValueSafe(out byte tipKind);
                    PendingActivities.Enqueue(new PendingActivity
                    {
                        Kind            = ActivityKind.RespawnTip,
                        DurationSeconds = tipSeconds,
                        ParticipantKind = tipKind,
                    });
                    return;
                }
                if (kindByte == 6)
                {
                    // Idle spawn-puck nudge: float seconds (display window).
                    // No other payload — the client resolves the spawn-key
                    // text + the local opt-out itself.
                    reader.ReadValueSafe(out float idleSeconds);
                    PendingActivities.Enqueue(new PendingActivity
                    {
                        Kind            = ActivityKind.IdleSpawnPrompt,
                        DurationSeconds = idleSeconds,
                    });
                    return;
                }

                // Legacy begin/end wire format: byte kind, float duration,
                // ushort labelLen + bytes.
                reader.ReadValueSafe(out float duration);
                string label = ReadStringFrom(reader);
                PendingActivities.Enqueue(new PendingActivity
                {
                    Kind            = kindByte == 1 ? ActivityKind.Begin : ActivityKind.End,
                    Label           = label,
                    DurationSeconds = duration,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnActivityMessage decode failed: " + ex.Message);
            }
        }

        // Defense-in-depth: every CMM string payload in this codebase is
        // a short label, a username, or a small JSON blob.  Hard-cap the
        // decoder so a malformed sender (modded server feeding clients
        // garbage, or a future protocol mismatch reading misaligned
        // bytes as a length prefix) can't allocate up to 64 KiB per
        // message.  Anything over this is treated as corrupt and the
        // remainder of the payload is skipped via reader.Seek.
        private const int MaxCmmStringBytes = 4096;

        // Helper: read a ushort length-prefixed UTF8 string from a
        // FastBufferReader.  Returns "" for zero-length payloads.
        // Clamps oversized lengths to MaxCmmStringBytes so a malformed
        // length prefix can't force an outsized allocation.
        private static string ReadStringFrom(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ushort len);
            if (len == 0) return "";
            int safeLen = len > MaxCmmStringBytes ? MaxCmmStringBytes : len;
            var bytes = new byte[safeLen];
            for (int i = 0; i < safeLen; i++)
                reader.ReadValueSafe(out bytes[i]);
            // Drop any over-cap tail so the next reader.Read* doesn't
            // start mid-string.  No-op when len <= cap.
            for (int i = safeLen; i < len; i++)
                reader.ReadValueSafe(out byte _);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        // Local-apply helper used by both the host short-circuit (above)
        // and the client drain path (PuckAttackBehaviour.Update).
        internal static void ApplyActivityLocally(bool begin, string label, float durationSeconds)
        {
            UI.ActivityHud.EnsureCreated();
            if (begin) UI.ActivityHud.Instance?.BeginActivity(label, durationSeconds);
            else        UI.ActivityHud.Instance?.EndActivity();
        }

        internal static void ApplyScoreActivityLocally(string phaseText, string timeText,
            byte participantKind = 0xFF)
        {
            UI.ActivityHud.EnsureCreated();
            UI.ActivityHud.Instance?.BeginScoreActivity(phaseText, timeText, participantKind);
        }

        internal static void ApplyWarningLocally(string label, float durationSeconds)
        {
            UI.ActivityHud.EnsureCreated();
            UI.ActivityHud.Instance?.ShowWarning(label, durationSeconds);
        }

        internal static void ApplyWarningClearLocally()
        {
            UI.ActivityHud.Instance?.ClearWarning();
        }

        internal static void ApplyRespawnTipLocally(byte participantKind, float seconds)
        {
            UI.OWPUI.Instance?.ShowRespawnTip(participantKind, seconds);
        }

        internal static void ApplyIdleSpawnPromptLocally(float seconds)
        {
            UI.OWPUI.Instance?.ShowIdleSpawnPrompt(seconds);
        }

        // Per-client throttle for the respawn-puck start tip.  Solo target
        // practice re-issues a Begin (and would re-announce the tip) for
        // every fresh target, so dedupe rapid solo repeats; lobby minigames
        // fire once at their discrete launch and bypass it.
        private static readonly System.Collections.Generic.Dictionary<ulong, float> _lastRespawnTipAbs
            = new System.Collections.Generic.Dictionary<ulong, float>();
        private const float RespawnTipCooldownSec = 20f;

        /// <summary>
        /// Server → owning client: show the brief "press X to respawn your
        /// puck" tip on the participant's HUD when their minigame starts.
        /// <paramref name="participantKind"/> is the <see cref="MyPuckMod.Lobby.LobbyKind"/>
        /// byte for lobby games, or 0xFF for solo target practice.  Callers
        /// decide per-game whether respawn applies (e.g. Time Trial only
        /// announces it in Normal mode — Hard blocks puck respawn).  Host
        /// short-circuits to the local popup.
        /// </summary>
        public static void Server_AnnounceRespawnTip(ulong clientId, byte participantKind, float seconds = 5f)
        {
            if (!NetworkRoles.IsServer) return;
            if (participantKind == 0xFF)
            {
                float now = Time.time;
                if (_lastRespawnTipAbs.TryGetValue(clientId, out var last)
                    && now - last < RespawnTipCooldownSec)
                    return;
                _lastRespawnTipAbs[clientId] = now;
            }
            SendRespawnTipToClient(clientId, participantKind, seconds);
        }

        private static void SendRespawnTipToClient(ulong clientId, byte participantKind, float seconds)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyRespawnTipLocally(participantKind, seconds);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                // 1 (kind=5) + 4 (seconds) + 1 (participantKind) bytes.
                var writer = new FastBufferWriter(1 + 4 + 1, Allocator.Temp, 64);
                try
                {
                    writer.WriteValueSafe((byte)5);
                    writer.WriteValueSafe(seconds);
                    writer.WriteValueSafe(participantKind);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendRespawnTipToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → owning client: show the idle "press X to spawn a puck"
        /// nudge (with a client-side "don't show again" opt-out checkbox).
        /// Pushed by <see cref="IdleSpawnPrompt"/> after a player goes idle.
        /// Host short-circuits to the local popup.
        /// </summary>
        public static void Server_AnnounceIdleSpawnPrompt(ulong clientId, float seconds = 10f)
        {
            if (!NetworkRoles.IsServer) return;
            SendIdleSpawnPromptToClient(clientId, seconds);
        }

        private static void SendIdleSpawnPromptToClient(ulong clientId, float seconds)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyIdleSpawnPromptLocally(seconds);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                // 1 (kind=6) + 4 (seconds) bytes.
                var writer = new FastBufferWriter(1 + 4, Allocator.Temp, 64);
                try
                {
                    writer.WriteValueSafe((byte)6);
                    writer.WriteValueSafe(seconds);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendIdleSpawnPromptToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → owning client: temporary "warning" banner overlaid
        /// on the activity HUD for <paramref name="durationSeconds"/>
        /// seconds.  Coexists with any active activity; the underlying
        /// MM:SS / score state resumes when the warning expires or
        /// <see cref="SendWarningClearToClient"/> fires.  Host short-
        /// circuits to the local HUD.
        /// </summary>
        public static void SendWarningToClient(ulong clientId, string label, float durationSeconds)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyWarningLocally(label, durationSeconds);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] labelBytes = string.IsNullOrEmpty(label)
                    ? Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(label);
                int size = 1 + 4 + 2 + labelBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 256);
                try
                {
                    writer.WriteValueSafe((byte)3);             // Warning kind
                    writer.WriteValueSafe(durationSeconds);
                    writer.WriteValueSafe((ushort)labelBytes.Length);
                    for (int i = 0; i < labelBytes.Length; i++)
                        writer.WriteValueSafe(labelBytes[i]);
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendWarningToClient failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server → owning client: cancel an in-flight warning banner.
        /// Used when the condition that triggered the warning resolves
        /// (e.g. player walks back out of a no-target zone).
        /// </summary>
        public static void SendWarningClearToClient(ulong clientId)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyWarningClearLocally();
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp, 1);
                try
                {
                    writer.WriteValueSafe((byte)4);             // WarningClear kind
                    cmm.SendNamedMessage(CMM_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendWarningClearToClient failed: " + ex.Message);
            }
        }

        // ── PlayerRecord (server → owning client) ─────────────────────

        /// <summary>
        /// Server: ship <paramref name="clientId"/> their own PlayerRecord,
        /// JSON-encoded.  Host short-circuits — the local cache is updated
        /// directly so no round-trip happens to ourselves.  Payload is one
        /// ushort length + UTF-8 bytes of the JSON document.
        /// </summary>
        public static void SendPlayerRecordToClient(ulong clientId, PlayerRecord rec)
        {
            if (rec == null) return;
            string json;
            try { json = UnityEngine.JsonUtility.ToJson(rec); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendPlayerRecordToClient: JSON encode failed: " + ex.Message);
                return;
            }

            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                // Host is server + client in one process — write directly
                // into the local cache instead of looping a message through
                // the netcode stack.
                ClientPlayerRecords.ApplyFromWire(json);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                if (bytes.Length > ushort.MaxValue)
                {
                    Debug.LogWarning("[OWP] SendPlayerRecordToClient: payload too large (" + bytes.Length + " B) — dropping.");
                    return;
                }
                int size = 2 + bytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 4096);
                try
                {
                    writer.WriteValueSafe((ushort)bytes.Length);
                    for (int i = 0; i < bytes.Length; i++)
                        writer.WriteValueSafe(bytes[i]);
                    cmm.SendNamedMessage(CMM_PLAYER_RECORD, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendPlayerRecordToClient failed: " + ex.Message);
            }
        }

        private static void OnPlayerRecordMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host path uses the direct-apply short-circuit above
            try
            {
                string json = ReadStringFrom(reader);
                ClientPlayerRecords.ApplyFromWire(json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPlayerRecordMessage decode failed: " + ex.Message);
            }
        }

        // ── Leaderboard (server → every client) ───────────────────────

        /// <summary>
        /// Server: broadcast the current leaderboard snapshot to every
        /// connected client, then apply locally to the host's own client
        /// cache (so the host doesn't depend on a self-loopback).
        /// </summary>
        public static void BroadcastLeaderboard(LeaderboardSnapshot snap)
        {
            if (snap == null) return;
            string json;
            try { json = UnityEngine.JsonUtility.ToJson(snap); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLeaderboard: JSON encode failed: " + ex.Message);
                return;
            }

            // Host gets the snapshot via the direct-apply path; remote
            // clients via SendNamedMessageToAll below.
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost)
                ClientLeaderboard.ApplyFromWire(json);

            if (!TryGetServerCmm(out var cmm, out var nm)) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                if (bytes.Length > ushort.MaxValue)
                {
                    Debug.LogWarning("[OWP] BroadcastLeaderboard: payload too large (" + bytes.Length + " B) — dropping.");
                    return;
                }
                int size = 2 + bytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 4096);
                try
                {
                    writer.WriteValueSafe((ushort)bytes.Length);
                    for (int i = 0; i < bytes.Length; i++)
                        writer.WriteValueSafe(bytes[i]);
                    cmm.SendNamedMessageToAll(CMM_LEADERBOARD, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLeaderboard failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Server: send the snapshot to one specific client.  Used by the
        /// connect-time sync so a fresh joiner immediately sees the LEADER
        /// line without waiting for the next mutation-triggered broadcast.
        /// </summary>
        public static void SendLeaderboardToClient(ulong clientId, LeaderboardSnapshot snap)
        {
            if (snap == null) return;
            string json;
            try { json = UnityEngine.JsonUtility.ToJson(snap); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLeaderboardToClient: JSON encode failed: " + ex.Message);
                return;
            }

            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ClientLeaderboard.ApplyFromWire(json);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
                if (bytes.Length > ushort.MaxValue)
                {
                    Debug.LogWarning("[OWP] SendLeaderboardToClient: payload too large (" + bytes.Length + " B) — dropping.");
                    return;
                }
                int size = 2 + bytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 4096);
                try
                {
                    writer.WriteValueSafe((ushort)bytes.Length);
                    for (int i = 0; i < bytes.Length; i++)
                        writer.WriteValueSafe(bytes[i]);
                    cmm.SendNamedMessage(CMM_LEADERBOARD, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLeaderboardToClient failed: " + ex.Message);
            }
        }

        private static void OnLeaderboardMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host path uses direct-apply above
            try
            {
                string json = ReadStringFrom(reader);
                ClientLeaderboard.ApplyFromWire(json);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLeaderboardMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>Report an input event for the local player to the server.</summary>
        public static void ReportLocalPlayerActivity()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;
            if (nm.IsServer)
            {
                PlayerRecords.RecordPlayerInput(nm.LocalClientId);
                return;
            }
            if (!nm.IsClient || !ModPresence.Active) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp, 1);
                try
                {
                    writer.WriteValueSafe((byte)1);
                    cmm.SendNamedMessage(CMM_PLAYTIME_ACTIVITY, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ReportLocalPlayerActivity failed: " + ex.Message);
            }
        }

        private static void OnPlaytimeActivityMessage(ulong senderId, FastBufferReader reader)
        {
            if (!NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte version);
                if (version == 1) PlayerRecords.RecordPlayerInput(senderId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPlaytimeActivityMessage decode failed: " + ex.Message);
            }
        }

        // ── Curling stone visual (server → all clients) ─────────────────
        // material.color + transform.localScale never replicate through
        // the Puck's NetworkObject sync, so dedicated-server clients
        // would see a plain white default-size puck instead of the
        // team-tinted oversize stone the server spawned.  CurlingDuel
        // broadcasts a CurlingStone packet alongside every stone spawn;
        // each client looks the puck up by NetworkObjectId and applies
        // the colour + scale locally.

        public struct PendingCurlingStone
        {
            public ushort PuckId;
            public float R, G, B;
            public float Scale;
            public byte Skin;   // 0 = none (use tint), 1 = blue skin, 2 = red skin
        }
        public static readonly System.Collections.Generic.Queue<PendingCurlingStone> PendingCurlingStones
            = new System.Collections.Generic.Queue<PendingCurlingStone>();

        /// <summary>
        /// Server → all clients: tell every client to recolour + rescale
        /// the puck identified by <paramref name="puckId"/> so the team
        /// tint + curling stone size from the server-side spawn shows on
        /// dedicated-server clients too.  Host short-circuits by direct
        /// local apply since CMM doesn't loop back to self.
        /// </summary>
        public static void BroadcastCurlingStoneVisual(ushort puckId, Color tint, float scale, byte skin)
        {
            // Host: apply locally so the host's own client sees the
            // same render as remote clients (the server side already
            // applied material.color in CurlingDuel.SpawnNextStone, but
            // the host's local Puck instance is the same object — the
            // double-apply is harmless and keeps the wire format
            // symmetric between host and dedicated paths).
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf == null || !nmSelf.IsServer) return;

            int remoteClients = nmSelf.IsHost ? nmSelf.ConnectedClientsIds.Count - 1
                                              : nmSelf.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            if (!TryGetServerCmm(out var cmm, out _)) return;
            try
            {
                int cap = 2 + 4 + 4 + 4 + 4 + 1 + 8;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe(tint.r);
                    writer.WriteValueSafe(tint.g);
                    writer.WriteValueSafe(tint.b);
                    writer.WriteValueSafe(scale);
                    writer.WriteValueSafe(skin);
                    cmm.SendNamedMessageToAll(CMM_CURLING_STONE, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastCurlingStoneVisual failed: " + ex.Message);
            }
        }

        private static void OnCurlingStoneMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host applied directly server-side
            try
            {
                reader.ReadValueSafe(out ushort puckId);
                reader.ReadValueSafe(out float r);
                reader.ReadValueSafe(out float g);
                reader.ReadValueSafe(out float b);
                reader.ReadValueSafe(out float scale);
                reader.ReadValueSafe(out byte skin);
                PendingCurlingStones.Enqueue(new PendingCurlingStone
                {
                    PuckId = puckId, R = r, G = g, B = b, Scale = scale, Skin = skin,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnCurlingStoneMessage decode failed: " + ex.Message);
            }
        }

        // ── Floating world text (server → all clients) ──────────────────
        // Reusable world-space "hit number" pops + persistent labels.  Host
        // enqueues locally (CMM doesn't loop back to self); remote clients
        // decode in OnFloatTextMessage.  Drained on the client main thread in
        // PuckAttackBehaviour.Update → FloatingWorldText.Spawn / .Clear.

        public struct PendingFloatText
        {
            public byte    AnchorKind;   // 0 puck netId, 1 player-head clientId, 2 world pos
            public ulong   AnchorId;
            public Vector3 Pos;
            public byte    Style;        // 0 pop, 1 persistent, 2 clear
            public Color   Color;
            public float   Lifetime;
            public float   VOffset;
            public string  Tag;
            public string  Text;
        }
        public static readonly System.Collections.Generic.Queue<PendingFloatText> PendingFloatTexts
            = new System.Collections.Generic.Queue<PendingFloatText>();

        /// <summary>
        /// Server → clients: spawn / update / clear a floating world-space
        /// label.  See the wire-format note on CMM_FLOAT_TEXT.  Host enqueues
        /// locally so its own client renders the label too.  Prefer the
        /// PopOverPuck / PopOverHead / SetHeadLabel / SetPuckLabel /
        /// ClearFloatingText wrappers at call sites.
        /// </summary>
        public static void BroadcastFloatingText(byte anchorKind, ulong anchorId, Vector3 pos,
            string text, Color color, byte style, string tag, float lifetime, float vOffset)
        {
            if (!NetworkRoles.IsServer) return;
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            // Host: render on the host's own client (CMM doesn't loop back).
            if (nm.IsHost)
            {
                PendingFloatTexts.Enqueue(new PendingFloatText
                {
                    AnchorKind = anchorKind, AnchorId = anchorId, Pos = pos,
                    Style = style, Color = color, Lifetime = lifetime,
                    VOffset = vOffset, Tag = tag ?? "", Text = text ?? "",
                });
            }

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1
                                          : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;
            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] tagBytes  = string.IsNullOrEmpty(tag)  ? System.Array.Empty<byte>() : System.Text.Encoding.UTF8.GetBytes(tag);
                byte[] textBytes = string.IsNullOrEmpty(text) ? System.Array.Empty<byte>() : System.Text.Encoding.UTF8.GetBytes(text);
                int cap = 1 + 8 + 12 + 1 + 12 + 4 + 4 + 2 + tagBytes.Length + 2 + textBytes.Length;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(anchorKind);
                    writer.WriteValueSafe(anchorId);
                    writer.WriteValueSafe(pos.x); writer.WriteValueSafe(pos.y); writer.WriteValueSafe(pos.z);
                    writer.WriteValueSafe(style);
                    writer.WriteValueSafe(color.r); writer.WriteValueSafe(color.g); writer.WriteValueSafe(color.b);
                    writer.WriteValueSafe(lifetime);
                    writer.WriteValueSafe(vOffset);
                    writer.WriteValueSafe((ushort)tagBytes.Length);
                    for (int i = 0; i < tagBytes.Length; i++) writer.WriteValueSafe(tagBytes[i]);
                    writer.WriteValueSafe((ushort)textBytes.Length);
                    for (int i = 0; i < textBytes.Length; i++) writer.WriteValueSafe(textBytes[i]);
                    cmm.SendNamedMessageToAll(CMM_FLOAT_TEXT, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastFloatingText failed: " + ex.Message);
            }
        }

        private static void OnFloatTextMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;  // host enqueued locally
            try
            {
                reader.ReadValueSafe(out byte anchorKind);
                reader.ReadValueSafe(out ulong anchorId);
                reader.ReadValueSafe(out float x);
                reader.ReadValueSafe(out float y);
                reader.ReadValueSafe(out float z);
                reader.ReadValueSafe(out byte style);
                reader.ReadValueSafe(out float r);
                reader.ReadValueSafe(out float g);
                reader.ReadValueSafe(out float b);
                reader.ReadValueSafe(out float lifetime);
                reader.ReadValueSafe(out float vOffset);
                reader.ReadValueSafe(out ushort tagLen);
                var tagBytes = new byte[tagLen];
                for (int i = 0; i < tagLen; i++) reader.ReadValueSafe(out tagBytes[i]);
                reader.ReadValueSafe(out ushort textLen);
                var textBytes = new byte[textLen];
                for (int i = 0; i < textLen; i++) reader.ReadValueSafe(out textBytes[i]);

                PendingFloatTexts.Enqueue(new PendingFloatText
                {
                    AnchorKind = anchorKind, AnchorId = anchorId,
                    Pos = new Vector3(x, y, z), Style = style,
                    Color = new Color(r, g, b, 1f), Lifetime = lifetime, VOffset = vOffset,
                    Tag  = tagLen  > 0 ? System.Text.Encoding.UTF8.GetString(tagBytes)  : "",
                    Text = textLen > 0 ? System.Text.Encoding.UTF8.GetString(textBytes) : "",
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnFloatTextMessage decode failed: " + ex.Message);
            }
        }

        // Convenience wrappers — keep the game hooks one line each.

        /// Transient score pop over a puck (by NetworkObjectId).
        public static void PopOverPuck(ushort puckId, Vector3 puckPos, string text, Color color)
            => BroadcastFloatingText(0, puckId, puckPos, text, color, 0, null, 0f, 0.45f);

        /// Transient pop over a player's head (by clientId).  <paramref name="vOffset"/>
        /// is metres above the body; defaults to head height.
        public static void PopOverHead(ulong clientId, Vector3 bodyPos, string text, Color color, float vOffset = 1.25f)
            => BroadcastFloatingText(1, clientId, bodyPos, text, color, 0, null, 0f, vOffset);

        /// Persistent tag-keyed label over a player's head (re-send to move it
        /// to a new clientId; ClearFloatingText to remove).  <paramref name="vOffset"/>
        /// is metres above the body; defaults to just above head height.
        public static void SetHeadLabel(string tag, ulong clientId, Vector3 bodyPos, string text, Color color, float vOffset = 1.45f)
            => BroadcastFloatingText(1, clientId, bodyPos, text, color, 1, tag, 0f, vOffset);

        /// Persistent label over a puck; auto-clears when the puck despawns
        /// (curling stones at round end) or after <paramref name="lifetime"/>.
        public static void SetPuckLabel(ushort puckId, Vector3 puckPos, string text, Color color, float lifetime)
            => BroadcastFloatingText(0, puckId, puckPos, text, color, 1, "puck_" + puckId, lifetime, 0.55f);

        /// Clear a tagged persistent label.
        public static void ClearFloatingText(string tag)
            => BroadcastFloatingText(2, 0, Vector3.zero, null, Color.white, 2, tag, 0f, 0f);

        // ── Puck-vs-player collision lock (server → all clients) ────────
        // Mirror of PuckPlayerCollisionLock's server-side state.  CMM
        // doesn't loop back to self; the host applies locally before
        // broadcasting so its own client sees the lock too.

        public struct PendingPuckLock
        {
            public ushort PuckId;
            public bool   Locked;
        }
        public static readonly System.Collections.Generic.Queue<PendingPuckLock> PendingPuckLocks
            = new System.Collections.Generic.Queue<PendingPuckLock>();

        /// <summary>
        /// Server → all clients: tell every client that the puck with
        /// <paramref name="puckId"/> just transitioned to / from the
        /// "body-untouchable" state.  Server already applied the
        /// IgnoreCollision on its physics scene; clients need to do
        /// the same locally so their predicted physics matches.  No-op
        /// when the server has no remote clients (lone host).
        /// </summary>
        public static void BroadcastPuckLock(ushort puckId, bool locked)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1
                                          : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            if (!TryGetServerCmm(out var cmm, out _)) return;
            try
            {
                int cap = 2 + 1 + 8;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(puckId);
                    writer.WriteValueSafe((byte)(locked ? 1 : 0));
                    cmm.SendNamedMessageToAll(CMM_PUCK_LOCK, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPuckLock failed: " + ex.Message);
            }
        }

        private static void OnPuckLockMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host applies directly server-side
            try
            {
                reader.ReadValueSafe(out ushort puckId);
                reader.ReadValueSafe(out byte lockedByte);
                PendingPuckLocks.Enqueue(new PendingPuckLock
                {
                    PuckId = puckId, Locked = lockedByte != 0,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPuckLockMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>Server: tell every client to destroy their visual props.</summary>
        public static void BroadcastPropClear()
        {
            if (!TryGetServerCmm(out var cmm, out var nm)) return;

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                var writer = new FastBufferWriter(1, Allocator.Temp);
                try { cmm.SendNamedMessageToAll(CMM_PROP_CLEAR, writer); }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastPropClear failed: " + ex.Message);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Client → server: /owp_* bind commands.  Bypasses ChatManager so
        // rapid keypress spam doesn't get throttled by the chat ticket bucket.
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Client-side: ship an /owp_* command to the server for dispatch
        /// against the sender's per-player puck.  Host short-circuits: when
        /// we're the server we just run the handler directly with our local
        /// client id — CMM doesn't loop back to self.
        /// </summary>
        public static void SendCommandToServer(string command)
        {
            if (string.IsNullOrEmpty(command)) return;

            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                PuckAttackBehaviour.HandleOwpBindCommand(command, nm.LocalClientId);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                // Grow allowance up to 1 KB — these payloads are always tiny
                // ("/owp_apback" is 11 bytes) but we still leave headroom for
                // FastBufferWriter's string framing overhead.
                var writer = new FastBufferWriter(64, Allocator.Temp, 1024);
                try
                {
                    writer.WriteValueSafe(command);
                    cmm.SendNamedMessage(CMM_OPEN_WORLD_CMD, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendCommandToServer failed: " + ex.Message);
            }
        }

        // ────────────────────────────────────────────────────────────────
        // Receiver-side callbacks
        // ────────────────────────────────────────────────────────────────

        private static void OnHelloMessage(ulong senderId, FastBufferReader reader)
        {
            // Server already activates ModPresence on its own (IsServer in
            // EnsureRegistered) — ignore self-loopback on the host.
            if (NetworkRoles.IsServer) return;
            ModPresence.Activate();
            Debug.Log("[OWP] CMM: Hello received from server — mod is live.");
        }

        /// <summary>
        /// Read the local <see cref="UI.OWPKeybindConfig.Preset"/> from disk
        /// and ship it to the server as <c>/owp_config &lt;preset&gt;</c>
        /// over the same CMM channel <see cref="SendCommandToServer"/> uses.
        /// No-op for Vanilla so we don't add wire chatter for the common
        /// case.  Called from <see cref="ModPresence.Activate"/> so both
        /// pure clients (via Hello) and hosts (via IsServer) push the
        /// preference once at session start — pure-client send routes
        /// through CMM, host send short-circuits to a local
        /// HandleOwpBindCommand call inside SendCommandToServer.
        /// </summary>
        internal static void SendOwnConfigPresetIfNotVanilla()
        {
            UI.OWPKeybindManager.LoadConfig();
            var cfg = UI.OWPKeybindManager.Config;
            if (cfg == null) return;
            if (cfg.Preset == ConfigPreset.Vanilla) return;

            // `silent` suppresses the server's chat echo — joining a server
            // shouldn't pop a "Config preset set to X" message every session.
            string cmd = "/owp_config " + cfg.Preset.ToString().ToLowerInvariant() + " silent";
            SendCommandToServer(cmd);
            Debug.Log("[OWP] Sent local ConfigPreset preference (" + cmd + ") on join.");
        }

        private static void OnEnterMessage(ulong senderId, FastBufferReader reader)
        {
            // Clients only — the server already spawned its half before broadcasting.
            if (NetworkRoles.IsServer && !NetworkRoles.IsHost) return;
            PendingClientEnter = true;
            Debug.Log("[OWP] CMM: open-world ENTER received.");
        }

        private static void OnLeaveMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer && !NetworkRoles.IsHost) return;
            PendingClientLeave = true;
            Debug.Log("[OWP] CMM: open-world LEAVE received.");
        }

        // Server-side queue of /owp_* (and CMM-routed /darts /timetrial /…)
        // commands.  Same reentrancy hazard as PendingLobbyActions:
        // HandleOwpBindCommand → OnChatCommand → HandleTimeTrialCommand →
        // ActivityLobby.OpenWithMode chains directly into a
        // BroadcastLobbySnapshot, and NGO's SendNamedMessage refused to
        // deliver when called from inside another CMM handler's call
        // stack on a dedicated server — so the host's chat-feedback
        // arrived (vanilla chat RPC, separate transport) but every
        // client's lobby side panel stayed empty.  Drain on the main
        // thread between TickServer phases.
        public struct PendingServerCommand
        {
            public ulong  SenderId;
            public string Command;
        }
        public static readonly System.Collections.Generic.Queue<PendingServerCommand> PendingServerCommands
            = new System.Collections.Generic.Queue<PendingServerCommand>();

        private static void OnCommandMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-only sink.  Pure clients shouldn't be receiving these,
            // but the handler is registered on every peer so guard anyway.
            if (!NetworkRoles.IsServer) return;

            string command;
            try { reader.ReadValueSafe(out command); }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnCommandMessage decode failed: " + ex.Message);
                return;
            }

            if (string.IsNullOrEmpty(command)) return;
            PendingServerCommands.Enqueue(new PendingServerCommand
            {
                SenderId = senderId, Command = command,
            });
        }

        /// <summary>
        /// Main-thread drain of <see cref="PendingServerCommands"/>.
        /// Called from <c>PuckAttackBehaviour.Update</c> server-side.
        /// </summary>
        public static void DrainPendingServerCommands()
        {
            while (PendingServerCommands.Count > 0)
            {
                var c = PendingServerCommands.Dequeue();
                try { PuckAttackBehaviour.HandleOwpBindCommand(c.Command, c.SenderId); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] HandleOwpBindCommand threw: " + ex.Message);
                }
            }
        }

        private static void OnPropSpawnMessage(ulong senderId, FastBufferReader reader)
        {
            // The server already instantiated its own physics-bearing copy
            // straight from the spawn command handler.  On a host that same
            // instantiate also covers the host's local rendering, so don't
            // double-spawn.  Dedicated server has no UI to render to.
            if (NetworkRoles.IsServer) return;

            try
            {
                ushort id; byte typeByte; Vector3 pos; Quaternion rot; float scale; ulong ownerClientId;
                reader.ReadValueSafe(out id);
                reader.ReadValueSafe(out typeByte);
                reader.ReadValueSafe(out pos);
                reader.ReadValueSafe(out rot);
                reader.ReadValueSafe(out scale);
                reader.ReadValueSafe(out ownerClientId);

                PendingPropSpawns.Enqueue(new PendingPropSpawn
                {
                    Id            = id,
                    Type          = (PropType)typeByte,
                    Pos           = pos,
                    Rot           = rot,
                    Scale         = scale,
                    OwnerClientId = ownerClientId,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropSpawnMessage decode failed: " + ex.Message);
            }
        }

        private static void OnPropMoveMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                ushort id; Vector3 pos; Quaternion rot;
                reader.ReadValueSafe(out id);
                reader.ReadValueSafe(out pos);
                reader.ReadValueSafe(out rot);
                PendingPropMoves.Enqueue(new PendingPropMove { Id = id, Pos = pos, Rot = rot });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropMoveMessage decode failed: " + ex.Message);
            }
        }

        private static void OnPropClearMessage(ulong senderId, FastBufferReader reader)
        {
            // Same client-only logic as PropSpawn — host already handled its
            // own destroy when /clearobjects ran server-side.
            if (NetworkRoles.IsServer) return;
            PendingPropClear = true;
        }

        private static void OnPropDespawnMessage(ulong senderId, FastBufferReader reader)
        {
            // Host already destroyed its own copy when the server-side
            // despawn ran; skip the loopback so we don't double-Destroy.
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out ushort id);
                PendingPropDespawns.Enqueue(id);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnPropDespawnMessage decode failed: " + ex.Message);
            }
        }

        private static void OnAdminStatusMessage(ulong senderId, FastBufferReader reader)
        {
            // Host already knows it's admin (clientId == ServerClientId path
            // in IsHostOrAdmin).  Skip the self-loopback so a host doesn't
            // briefly flicker.
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out byte flag);
                SetLocalAdmin(flag != 0);
                Debug.Log("[OWP] AdminStatus received: " + (flag != 0 ? "admin" : "not admin") + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnAdminStatusMessage decode failed: " + ex.Message);
            }
        }

        private static void OnConfigPresetMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-spawned pucks already have the correct local scale set
            // server-side; no need to react to our own broadcast.
            if (NetworkRoles.IsServer) return;

            try
            {
                reader.ReadValueSafe(out ushort puckId);
                reader.ReadValueSafe(out byte presetByte);
                reader.ReadValueSafe(out float sx);
                reader.ReadValueSafe(out float sy);
                reader.ReadValueSafe(out float sz);
                // Drain on the main thread — Update calls PerPlayerConfigManager.ApplyClientConfigPreset.
                PendingConfigPresets.Enqueue(new PendingConfigPreset
                {
                    PuckId    = puckId,
                    Preset    = (ConfigPreset)presetByte,
                    PuckScale = new Vector3(sx, sy, sz),
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnConfigPresetMessage decode failed: " + ex.Message);
            }
        }

        public struct PendingConfigPreset
        {
            public ushort       PuckId;
            public ConfigPreset Preset;
            public Vector3      PuckScale;
        }
        public static readonly System.Collections.Generic.Queue<PendingConfigPreset> PendingConfigPresets
            = new System.Collections.Generic.Queue<PendingConfigPreset>();

        // ── Custom config payload (client → server) ────────────────────────

        /// <summary>
        /// Client → server: ship the local user's Custom preset values to
        /// the server.  Called from the F1 panel on every slider change
        /// (and from <see cref="SendOwnCustomConfigIfActive"/> on session
        /// start when the local preset is Custom).  Host short-circuits
        /// to a direct SetCustomValues call.  Payload is ~210 bytes per
        /// send — fine, but UI throttles via the chip-stepper model so
        /// the rate stays under one packet per click.
        /// </summary>
        public static void SendCustomConfigToServer(PresetValues values)
        {
            if (values == null) return;
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                // Host path: skip the wire entirely.
                PerPlayerConfigManager.SetCustomValues(nm.LocalClientId, values);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            try
            {
                var writer = new FastBufferWriter(256, Allocator.Temp, 1024);
                try
                {
                    PresetValuesSerializer.Write(writer, values);
                    cmm.SendNamedMessage(CMM_CUSTOM_CONFIG, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendCustomConfigToServer failed: " + ex.Message);
            }
        }

        private static void OnCustomConfigMessage(ulong senderId, FastBufferReader reader)
        {
            // Server-only sink.  Pure clients never receive this — but the
            // CMM register call lives in EnsureRegistered which runs on
            // every peer, so guard anyway.
            if (!NetworkRoles.IsServer) return;

            try
            {
                var values = PresetValuesSerializer.Read(reader);
                if (values != null)
                {
                    // Trust boundary: clamp every field to the same range
                    // the F1 UI enforces and strip NaN / Infinity / zero-
                    // mass values.  Without this a malicious client could
                    // crash physics by sending PuckMass=0 or NaN turn-accel.
                    PresetValuesSerializer.Sanitize(values);
                    PerPlayerConfigManager.SetCustomValues(senderId, values);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnCustomConfigMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Read OWPKeybindConfig from disk; if the local Preset is Custom,
        /// push the values to the server so they're available before the
        /// body spawns.  Called from ModPresence.Activate alongside the
        /// /owp_config push.
        /// </summary>
        internal static void SendOwnCustomConfigIfActive()
        {
            UI.OWPKeybindManager.LoadConfig();
            var cfg = UI.OWPKeybindManager.Config;
            if (cfg == null || cfg.Preset != ConfigPreset.Custom) return;
            var values = UI.OWPKeybindManager.GetOrCreateCustomValues();
            SendCustomConfigToServer(values);
            Debug.Log("[OWP] Sent local Custom preset values on join.");
        }

        // ────────────────────────────────────────────────────────────────
        // Darts challenge popup — server → single client.
        // ────────────────────────────────────────────────────────────────

        /// <summary>
        /// Server → <paramref name="clientId"/>: open or close the
        /// top-right "challenged to darts" popup on that client.
        /// Doesn't take input control away — recipient keeps playing,
        /// can press Y to accept / N to decline, or click the popup
        /// buttons if their cursor is unlocked.  Host short-circuits
        /// to the local OWPUI directly (CMM doesn't loop back to self).
        /// </summary>
        public static void SendDartsChallengePopupToClient(ulong clientId, bool open, string challengerName)
        {
            var nmSelf = NetworkManager.Singleton;
            if (nmSelf != null && nmSelf.IsHost && clientId == nmSelf.LocalClientId)
            {
                ApplyDartsChallengePopupLocally(open, challengerName);
                return;
            }

            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] labelBytes = string.IsNullOrEmpty(challengerName)
                    ? System.Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(challengerName);

                int size = 1 + 2 + labelBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, 256);
                try
                {
                    writer.WriteValueSafe(open ? (byte)1 : (byte)0);
                    ushort len = (ushort)labelBytes.Length;
                    writer.WriteValueSafe(len);
                    for (int i = 0; i < labelBytes.Length; i++)
                        writer.WriteValueSafe(labelBytes[i]);
                    cmm.SendNamedMessage(CMM_DARTS_CHALLENGE, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendDartsChallengePopupToClient failed: " + ex.Message);
            }
        }

        // Pending popup state drained on the main thread by
        // PuckAttackBehaviour.Update.  Two structs would be overkill;
        // the open-flag + name pair captures both open and close cases.
        public struct PendingDartsChallengePopup
        {
            public bool   Open;
            public string ChallengerName;
        }
        public static readonly System.Collections.Generic.Queue<PendingDartsChallengePopup> PendingDartsPopups
            = new System.Collections.Generic.Queue<PendingDartsChallengePopup>();

        private static void OnDartsChallengePopupMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host short-circuits via ApplyDartsChallengePopupLocally
            try
            {
                reader.ReadValueSafe(out byte kind);
                string name = ReadStringFrom(reader);
                PendingDartsPopups.Enqueue(new PendingDartsChallengePopup
                {
                    Open           = kind == 1,
                    ChallengerName = name,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnDartsChallengePopupMessage decode failed: " + ex.Message);
            }
        }

        // Local-apply for the host case (no CMM loop-back).  Also used
        // by the client-side drain in PuckAttackBehaviour.Update.
        internal static void ApplyDartsChallengePopupLocally(bool open, string challengerName)
        {
            var ui = UI.OWPUI.Instance;
            if (ui == null) return;
            if (open) ui.ShowChallengePopup(challengerName);
            else      ui.HideChallengePopup();
        }

        private static bool TryGetServerCmm(out CustomMessagingManager cmm, out NetworkManager nm)
        {
            cmm = null;
            nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer)
                return false;

            cmm = nm.CustomMessagingManager;
            return cmm != null;
        }

        // ─────────────────────────────────────────────────────────────
        // Lobby messages (server ↔ clients)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Lobby snapshot mirror, populated client-side from
        /// <see cref="OnLobbySnapMessage"/>.  UI reads this to render
        /// the side panel.  Server keeps the authoritative state in
        /// <see cref="MyPuckMod.Lobby.ActivityLobby"/>; this is just a
        /// readonly mirror — clients never mutate it directly.
        /// </summary>
        public struct LobbyMember
        {
            public ulong  ClientId;
            public string Name;
        }
        public struct LobbySnapshot
        {
            public byte         Kind;       // LobbyKind enum value
            public ulong        HostId;
            public string       HostName;
            public LobbyMember[] Members;
            // Activity-specific mode byte — DartsGameMode for darts
            // lobbies, TimeTrialMode for time-trial.  0 for kinds
            // without a mode picker.  Surfaced in the lobby UI so
            // members joining can see what they're queueing for.
            public byte         Mode;
            // Launch-queue state for this lobby:
            //   QUEUE_OPEN (0xFF)  — host hasn't pressed LAUNCH yet (default).
            //   QUEUE_WAITING (0xFE) — host launched while same-kind activity
            //     was running; waiting in line. No countdown yet.
            //   0..200 — match-ready countdown active; auto-launch in N seconds.
            public byte         QueueByte;
        }
        public const byte QUEUE_OPEN    = 0xFF;
        public const byte QUEUE_WAITING = 0xFE;
        public static LobbySnapshot[] LobbySnapshots = System.Array.Empty<LobbySnapshot>();
        public static event System.Action OnLobbySnapshotChanged;

        // Pending invite popup queued for the next main-thread tick (CMM
        // callbacks may not be on the main thread).  Drained in
        // PuckAttackBehaviour.Update.
        public struct PendingLobbyInvite
        {
            public bool   Open;
            public byte   Kind;
            public ulong  HostId;
            public string HostName;
        }
        public static readonly System.Collections.Generic.Queue<PendingLobbyInvite> PendingLobbyInvites
            = new System.Collections.Generic.Queue<PendingLobbyInvite>();

        // CMM handlers may run off the main thread; UI Toolkit mutations
        // aren't safe there.  OnLobbySnapMessage enqueues the raw bytes
        // and PuckAttackBehaviour.Update drains them on the main thread.
        public static readonly System.Collections.Generic.Queue<byte[]> PendingLobbySnapshots
            = new System.Collections.Generic.Queue<byte[]>();

        // ── Running-activity detail (LIVE-card info) ────────────────────
        // Rich per-running-activity data surfaced on the lobby panel's
        // LIVE cards.  Distinct from the ActiveActivityMask (which is just
        // "is kind X running"): this carries who's playing, the mode, a
        // short standings line, and elapsed seconds at last broadcast.
        public struct RunningActivitySnapshot
        {
            public byte     Kind;          // LobbyKind enum value
            public byte     Mode;          // activity mode byte (0 if none)
            public int      ElapsedSec;    // seconds since the match went live
            public string   ScoreText;     // short standings line (may be empty)
            public string[] PlayerNames;   // participants
            public ulong[]  PlayerIds;     // participant clientIds (Pucklympics only; empty otherwise)
            public byte     PromptMode;    // Pucklympics TAB prompt (Pucklympics.Prompt*), 0 = hidden
            public string   PromptText;    // Pucklympics TAB prompt text
            public ulong    HostId;        // launch host (drives the LIVE-card KICK button); NoHost if none
        }
        public static RunningActivitySnapshot[] RunningActivities
            = System.Array.Empty<RunningActivitySnapshot>();
        public static event System.Action OnRunningActivitiesChanged;
        public static readonly System.Collections.Generic.Queue<byte[]> PendingRunningActivities
            = new System.Collections.Generic.Queue<byte[]>();

        /// <summary>
        /// Server: build the current snapshot from
        /// <see cref="MyPuckMod.Lobby.ActivityLobby"/> and broadcast to
        /// every connected client.  Also applies locally on a host
        /// (CMM does not loop back to the sender).
        /// </summary>
        public static void BroadcastLobbySnapshot()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            byte[] payload = EncodeLobbySnapshot();
            if (payload == null) return;

            // Apply locally FIRST so the server-side / host UI cache
            // updates regardless of what's in ConnectedClientsList.
            // CMM doesn't loop back to self.
            try { DecodeAndApplyLobbySnapshot(payload); }
            catch (Exception ex) { Debug.LogWarning("[OWP] Lobby local apply failed: " + ex.Message); }

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            // Wire format: ushort length prefix + raw payload bytes.
            // NGO's FastBufferReader.Length on a CMM payload doesn't
            // equal the bytes-written count from the sending writer —
            // it reports a (rounded-up?) buffer capacity that includes
            // alignment slack, so the old "read reader.Length bytes"
            // decoder ran past the actual data and threw "Reading past
            // the end of the buffer".  An explicit length prefix
            // pins the read count to what we wrote and decodes
            // reliably across NGO versions.
            try
            {
                ushort len = (ushort)Math.Min(payload.Length, ushort.MaxValue);
                int cap = 2 + payload.Length + 16;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(len);
                    for (int i = 0; i < payload.Length; i++) writer.WriteValueSafe(payload[i]);
                    cmm.SendNamedMessageToAll(CMM_LOBBY_SNAP, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastLobbySnapshot failed: " + ex.Message);
            }
        }

        private static byte[] EncodeLobbySnapshot()
        {
            var open = new System.Collections.Generic.List<MyPuckMod.Lobby.ActivityLobby.State>();
            foreach (var s in MyPuckMod.Lobby.ActivityLobby.AllOpen()) open.Add(s);

            using (var ms = new System.IO.MemoryStream())
            {
                ms.WriteByte((byte)open.Count);
                foreach (var s in open)
                {
                    ms.WriteByte((byte)s.Kind);
                    WriteUlong(ms, s.HostId);
                    WriteShortString(ms, s.HostName);
                    ms.WriteByte(s.Mode);          // activity-specific mode byte
                    ms.WriteByte(s.SnapshotQueueByte());  // launch-queue state
                    ms.WriteByte((byte)s.Members.Count);
                    for (int i = 0; i < s.Members.Count; i++)
                    {
                        WriteUlong(ms, s.Members[i]);
                        string nm = i < s.MemberNames.Count ? s.MemberNames[i] : "";
                        WriteShortString(ms, nm);
                    }
                }
                return ms.ToArray();
            }
        }

        private static void WriteUlong(System.IO.MemoryStream ms, ulong v)
        {
            for (int i = 0; i < 8; i++) ms.WriteByte((byte)((v >> (i * 8)) & 0xFF));
        }

        private static ulong ReadUlong(System.IO.MemoryStream ms)
        {
            ulong v = 0;
            for (int i = 0; i < 8; i++) v |= (ulong)ms.ReadByte() << (i * 8);
            return v;
        }

        private static void WriteShortString(System.IO.MemoryStream ms, string s)
        {
            byte[] bytes = string.IsNullOrEmpty(s) ? Array.Empty<byte>()
                                                    : System.Text.Encoding.UTF8.GetBytes(s);
            ushort len = (ushort)Math.Min(bytes.Length, ushort.MaxValue);
            ms.WriteByte((byte)(len & 0xFF));
            ms.WriteByte((byte)((len >> 8) & 0xFF));
            ms.Write(bytes, 0, len);
        }

        private static string ReadShortString(System.IO.MemoryStream ms)
        {
            int lo = ms.ReadByte(); int hi = ms.ReadByte();
            int len = lo | (hi << 8);
            if (len <= 0) return "";
            // Same cap as ReadStringFrom — see MaxCmmStringBytes comment.
            // Skip the over-cap tail in the source stream so subsequent
            // fields don't start mid-string.
            int safeLen = len > MaxCmmStringBytes ? MaxCmmStringBytes : len;
            byte[] buf = new byte[safeLen];
            int read = ms.Read(buf, 0, safeLen);
            if (len > safeLen) ms.Seek(len - safeLen, System.IO.SeekOrigin.Current);
            return System.Text.Encoding.UTF8.GetString(buf, 0, read);
        }

        private static void OnLobbySnapMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host applies locally
            try
            {
                // Wire: ushort length + raw payload bytes (see
                // BroadcastLobbySnapshot for why we don't trust
                // reader.Length here).
                reader.ReadValueSafe(out ushort len);
                int safeLen = Math.Min((int)len, MaxCmmStringBytes * 4);  // ~16 KB ceiling
                byte[] buf = new byte[safeLen];
                for (int i = 0; i < safeLen; i++) reader.ReadValueSafe(out buf[i]);
                // Defer to main thread — UI Toolkit mutations from the
                // network thread silently corrupt the visual tree.
                PendingLobbySnapshots.Enqueue(buf);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbySnapMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Public wrapper for <see cref="DecodeAndApplyLobbySnapshot"/>
        /// drained from the main-thread queue in
        /// <c>PuckAttackBehaviour.Update</c>.
        /// </summary>
        public static void ApplyLobbySnapshotMainThread(byte[] payload)
            => DecodeAndApplyLobbySnapshot(payload);

        private static void DecodeAndApplyLobbySnapshot(byte[] payload)
        {
            try
            {
                using (var ms = new System.IO.MemoryStream(payload))
                {
                    int count = ms.ReadByte();
                    if (count < 0) count = 0;
                    var arr = new LobbySnapshot[count];
                    for (int i = 0; i < count; i++)
                    {
                        var snap = new LobbySnapshot();
                        snap.Kind      = (byte)ms.ReadByte();
                        snap.HostId    = ReadUlong(ms);
                        snap.HostName  = ReadShortString(ms);
                        snap.Mode      = (byte)ms.ReadByte();
                        snap.QueueByte = (byte)ms.ReadByte();
                        int mc = ms.ReadByte();
                        if (mc < 0) mc = 0;
                        snap.Members = new LobbyMember[mc];
                        for (int j = 0; j < mc; j++)
                        {
                            snap.Members[j] = new LobbyMember
                            {
                                ClientId = ReadUlong(ms),
                                Name     = ReadShortString(ms),
                            };
                        }
                        arr[i] = snap;
                    }
                    LobbySnapshots = arr;
                }
                try { OnLobbySnapshotChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnLobbySnapshotChanged threw: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DecodeAndApplyLobbySnapshot failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Client: send a lobby action (open / join / leave / etc.) to
        /// the server.  On a host this short-circuits directly into
        /// ActivityLobby so the UI doesn't need a separate server-side
        /// code path.
        /// </summary>
        public static void SendLobbyActionToServer(byte op, byte kind, ulong targetId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (nm.IsServer)
            {
                // Host case: dispatch directly with the local client id.
                ApplyLobbyActionServerSide(nm.LocalClientId, op, kind, targetId);
                return;
            }

            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            try
            {
                int size = 1 + 1 + 8;
                var writer = new FastBufferWriter(size, Allocator.Temp, size);
                try
                {
                    writer.WriteValueSafe(op);
                    writer.WriteValueSafe(kind);
                    writer.WriteValueSafe(targetId);
                    cmm.SendNamedMessage(CMM_LOBBY_ACTION, NetworkManager.ServerClientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLobbyActionToServer failed: " + ex.Message);
            }
        }

        // Server-side queue of lobby actions decoded from CMM but not yet
        // dispatched.  CMM handlers can be invoked from the network thread
        // (especially on a dedicated server), and ApplyLobbyActionServerSide
        // touches MonoBehaviourSingleton<PlayerManager> AND chains into a
        // BroadcastLobbySnapshot whose SendNamedMessage call refused to
        // deliver from the network-thread context — that was the "lobby
        // opens server-side (chat confirms) but the client's side panel
        // never updates" report.  Drain on the main thread from
        // PuckAttackBehaviour.Update so every downstream call lands where
        // NGO + Unity expect it.
        public struct PendingLobbyAction
        {
            public ulong SenderId;
            public byte  Op;
            public byte  Kind;
            public ulong TargetId;
        }
        public static readonly System.Collections.Generic.Queue<PendingLobbyAction> PendingLobbyActions
            = new System.Collections.Generic.Queue<PendingLobbyAction>();

        private static void OnLobbyActionMessage(ulong senderId, FastBufferReader reader)
        {
            if (!NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte op);
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out ulong targetId);
                PendingLobbyActions.Enqueue(new PendingLobbyAction
                {
                    SenderId = senderId, Op = op, Kind = kind, TargetId = targetId,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbyActionMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Main-thread drain of <see cref="PendingLobbyActions"/>.  Called
        /// from <c>PuckAttackBehaviour.Update</c> server-side.  Safe to
        /// call when empty.
        /// </summary>
        public static void DrainPendingLobbyActions()
        {
            while (PendingLobbyActions.Count > 0)
            {
                var a = PendingLobbyActions.Dequeue();
                try { ApplyLobbyActionServerSide(a.SenderId, a.Op, a.Kind, a.TargetId); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] ApplyLobbyActionServerSide threw: " + ex.Message);
                }
            }
        }

        private static void ApplyLobbyActionServerSide(ulong senderId, byte op, byte kind, ulong targetId)
        {
            var k = (MyPuckMod.Lobby.LobbyKind)kind;
            switch (op)
            {
                case 0: MyPuckMod.Lobby.ActivityLobby.Open(k, senderId);           break;
                case 1: MyPuckMod.Lobby.ActivityLobby.Join(k, senderId);           break;
                case 2: MyPuckMod.Lobby.ActivityLobby.Leave(k, senderId);          break;
                case 3: MyPuckMod.Lobby.ActivityLobby.Cancel(k, senderId);         break;
                case 4: MyPuckMod.Lobby.ActivityLobby.Launch(k, senderId);         break;
                case 5: MyPuckMod.Lobby.ActivityLobby.Invite(k, senderId, targetId); break;
                case 6: MyPuckMod.Lobby.ActivityLobby.AcceptInvite(k, senderId);   break;
                case 7: MyPuckMod.Lobby.ActivityLobby.DeclineInvite(k, senderId);  break;
                // Host kicks a member from the pre-launch lobby (targetId =
                // the member's clientId).  Host-only, enforced server-side.
                case 9: MyPuckMod.Lobby.ActivityLobby.Kick(k, senderId, targetId); break;
                // Leave a RUNNING minigame (forfeit your spot).  Kind is
                // ignored — the server resolves which game the sender is
                // a participant of.  Distinct from op 2 (Leave) which
                // only touches the pre-launch lobby queue.
                case 8: MyPuckMod.Lobby.ActivityLobby.LeaveRunningGame(senderId);  break;
                // Host blasts an invite to every eligible player to fill the
                // open lobby slots (whoever accepts first claims them).
                case 10: MyPuckMod.Lobby.ActivityLobby.InviteToFill(k, senderId); break;
                // Host (preserved from launch) or admin kicks targetId out of
                // the running game they're in.
                case 11: MyPuckMod.Lobby.ActivityLobby.KickFromRunningGame(senderId, targetId); break;
                // Parkour racer who fell asks to go back to the start.
                case 12: ParkourMinigame.Respawn(senderId); break;
                // Pucklympics controls (host cancel / TAB prompt actions).
                case 13: Pucklympics.Cancel(senderId); break;
                case 14: Pucklympics.RequestSkip(senderId); break;
                case 15: Pucklympics.VoteSkip(senderId); break;
                case 16: Pucklympics.ReadyForNextEvent(senderId); break;
                default:
                    Debug.LogWarning("[OWP] Unknown lobby action op: " + op);
                    break;
            }
        }

        /// <summary>
        /// Server → single client: open/close the lobby invite popup.
        /// Host short-circuits to the local UI.  When <paramref name="open"/>
        /// is true the popup shows "&lt;HostName&gt; invited you to
        /// &lt;Kind.DisplayName()&gt;" with Accept/Decline buttons.
        /// </summary>
        public static void SendLobbyInviteToClient(ulong clientId, bool open,
            MyPuckMod.Lobby.LobbyKind kind, ulong hostId, string hostName)
        {
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsHost && clientId == nm.LocalClientId)
            {
                PendingLobbyInvites.Enqueue(new PendingLobbyInvite
                {
                    Open = open, Kind = (byte)kind, HostId = hostId, HostName = hostName ?? ""
                });
                return;
            }
            if (!TryGetServerCmm(out var cmm, out _)) return;

            try
            {
                byte[] nameBytes = string.IsNullOrEmpty(hostName)
                    ? Array.Empty<byte>()
                    : System.Text.Encoding.UTF8.GetBytes(hostName);
                int size = 1 + 1 + 8 + 2 + nameBytes.Length;
                var writer = new FastBufferWriter(size, Allocator.Temp, size);
                try
                {
                    writer.WriteValueSafe(open ? (byte)1 : (byte)0);
                    writer.WriteValueSafe((byte)kind);
                    writer.WriteValueSafe(hostId);
                    writer.WriteValueSafe((ushort)nameBytes.Length);
                    for (int i = 0; i < nameBytes.Length; i++)
                        writer.WriteValueSafe(nameBytes[i]);
                    cmm.SendNamedMessage(CMM_LOBBY_INVITE, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendLobbyInviteToClient failed: " + ex.Message);
            }
        }

        private static void OnLobbyInviteMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host short-circuits via PendingLobbyInvites
            try
            {
                reader.ReadValueSafe(out byte openByte);
                reader.ReadValueSafe(out byte kind);
                reader.ReadValueSafe(out ulong hostId);
                string name = ReadStringFrom(reader);
                PendingLobbyInvites.Enqueue(new PendingLobbyInvite
                {
                    Open = openByte == 1, Kind = kind, HostId = hostId, HostName = name,
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnLobbyInviteMessage decode failed: " + ex.Message);
            }
        }

        // ── Active-activity broadcast ───────────────────────────────────
        // Server tells every client which activities are currently running.
        // Bitfield: bit (1 << (byte)LobbyKind) set when that kind is live.
        // Concurrent kinds are supported (Darts + Skeeball both running on
        // their own plots).  Drives the lobby UI's "X IN PROGRESS" rows.

        public const byte ActiveActivityNone = 0;
        public static byte ActiveActivityMask = ActiveActivityNone;
        public static event System.Action OnActiveActivityChanged;

        // ── Parkour roster ───────────────────────────────────────────

        /// <summary>Server: tell every client who is racing Parkour (empty = race over).</summary>
        public static void BroadcastParkourParticipants(IList<ulong> clientIds)
        {
            if (!NetworkRoles.IsServer) return;
            var ids = clientIds != null ? new List<ulong>(clientIds) : new List<ulong>();
            if (ids.Count > ParkourMinigame.MaxPlayers)
            {
                Debug.LogWarning("[OWP] Ignoring oversized Parkour participant roster.");
                return;
            }
            ParkourMinigame.ApplyParticipantSnapshot(ids);
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.ConnectedClientsIds == null) return;
            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (nm.IsHost && clientId == nm.LocalClientId) continue;
                SendParkourParticipantsToClient(clientId, ids);
            }
        }

        private static void SendParkourParticipantsToClient(ulong clientId, IList<ulong> ids)
        {
            if (!TryGetServerCmm(out var cmm, out _)) return;
            int count = ids != null ? Math.Min(ids.Count, ParkourMinigame.MaxPlayers) : 0;
            int size = 1 + count * sizeof(ulong);
            try
            {
                using (var writer = new FastBufferWriter(size, Unity.Collections.Allocator.Temp, size))
                {
                    writer.WriteValueSafe((byte)count);
                    for (int i = 0; i < count; i++) writer.WriteValueSafe(ids[i]);
                    cmm.SendNamedMessage(CMM_PARKOUR_PARTICIPANTS, clientId, writer, NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] SendParkourParticipantsToClient failed: " + ex.Message); }
        }

        private static void OnParkourParticipantsMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte count);
                if (count > ParkourMinigame.MaxPlayers)
                {
                    Debug.LogWarning("[OWP] Ignored oversized Parkour participant roster.");
                    return;
                }
                var ids = new ulong[count];
                for (int i = 0; i < count; i++) reader.ReadValueSafe(out ids[i]);
                PendingParkourParticipantsQueue.Enqueue(ids);
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] OnParkourParticipantsMessage decode failed: " + ex.Message); }
        }

        /// <summary>Main thread: apply Parkour rosters received from the server.</summary>
        public static void DrainPendingParkourParticipants()
        {
            while (PendingParkourParticipantsQueue.Count > 0)
                ParkourMinigame.ApplyParticipantSnapshot(PendingParkourParticipantsQueue.Dequeue());
        }

        // ── League Race track + preset override ──────────────────────

        /// <summary>Server: show League Race track <paramref name="raceNumber"/> (2-4; 0 = none) everywhere.</summary>
        public static void BroadcastLeagueRaceTrack(byte raceNumber)
        {
            if (!NetworkRoles.IsServer) return;
            if (raceNumber > 4)
            {
                Debug.LogWarning("[OWP] Refused unsupported League Race track id " + raceNumber + ".");
                return;
            }
            ActiveLeagueRaceNumber = raceNumber;
            LeagueRaceTracks.ApplyActiveRace(raceNumber);
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer || nm.CustomMessagingManager == null) return;
            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (nm.IsHost && clientId == nm.LocalClientId) continue;
                SendLeagueRaceTrackToClient(clientId);
            }
        }

        private static void SendLeagueRaceTrackToClient(ulong clientId)
        {
            if (!TryGetServerCmm(out var cmm, out _)) return;
            try
            {
                using (var writer = new FastBufferWriter(1, Unity.Collections.Allocator.Temp, 1))
                {
                    writer.WriteValueSafe(ActiveLeagueRaceNumber);
                    cmm.SendNamedMessage(CMM_LEAGUE_RACE_TRACK, clientId, writer, NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] SendLeagueRaceTrackToClient failed: " + ex.Message); }
        }

        private static void OnLeagueRaceTrackMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte raceNumber);
                if (raceNumber > 4)
                {
                    Debug.LogWarning("[OWP] Ignored invalid League Race track id " + raceNumber + ".");
                    return;
                }
                PendingLeagueRaceNumber = raceNumber;
                PendingLeagueRaceTrack = true;
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] League Race track message decode failed: " + ex.Message); }
        }

        /// <summary>Main thread: show the League Race track the server last announced.</summary>
        public static void ApplyPendingLeagueRaceTrack()
        {
            if (!PendingLeagueRaceTrack) return;
            PendingLeagueRaceTrack = false;
            ActiveLeagueRaceNumber = PendingLeagueRaceNumber;
            LeagueRaceTracks.ApplyActiveRace(ActiveLeagueRaceNumber);
        }

        /// <summary>
        /// Server: League Races run on the Vanilla preset.  Tell
        /// <paramref name="clientId"/>'s UI to show (and not persist) Vanilla
        /// while <paramref name="active"/>.
        /// </summary>
        public static void SetLeagueRacePresetOverrideForClient(ulong clientId, bool active)
        {
            if (!NetworkRoles.IsServer) return;
            var nm = NetworkManager.Singleton;
            if (nm != null && nm.IsHost && clientId == nm.LocalClientId)
            {
                MyPuckMod.UI.OWPKeybindManager.SetLeagueRacePresetOverride(active);
                return;
            }
            if (!TryGetServerCmm(out var cmm, out _)) return;
            try
            {
                using (var writer = new FastBufferWriter(1, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe((byte)(active ? 1 : 0));
                    cmm.SendNamedMessage(CMM_LEAGUE_RACE_PRESET, clientId, writer, NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] League Race preset override send failed: " + ex.Message); }
        }

        private static void OnLeagueRacePresetMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte flag);
                if (flag > 1)
                {
                    Debug.LogWarning("[OWP] League Race preset override received invalid flag " + flag + ".");
                    return;
                }
                MyPuckMod.UI.OWPKeybindManager.SetLeagueRacePresetOverride(flag != 0);
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] League Race preset override decode failed: " + ex.Message); }
        }

        public static byte ActivityBit(MyPuckMod.Lobby.LobbyKind kind) => (byte)(1 << (byte)kind);
        public static bool IsActivityActive(MyPuckMod.Lobby.LobbyKind kind)
            => (ActiveActivityMask & ActivityBit(kind)) != 0;

        /// Server-side: flip a single kind's bit and broadcast.
        public static void SetActivityActive(MyPuckMod.Lobby.LobbyKind kind, bool active)
        {
            byte bit = ActivityBit(kind);
            byte next = active ? (byte)(ActiveActivityMask | bit) : (byte)(ActiveActivityMask & ~bit);
            BroadcastActiveActivity(next);
            // Push the rich LIVE-card detail in the same breath so the
            // card's players / mode / standings appear (or clear) the
            // instant the mask flips, rather than waiting up to a second
            // for the periodic TickRunningActivityBroadcast.  By now the
            // controller has already populated (start) or torn down
            // (teardown) its state, so the snapshot reflects reality.
            try { BroadcastRunningActivities(); } catch { }
        }

        // Late joiners need the current mask, so we also re-broadcast
        // to a specific client on connect.
        public static void BroadcastActiveActivity(byte mask)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            // Update server-local cache first so a same-tick UI refresh
            // sees the new value (CMM doesn't loop back to the sender).
            if (ActiveActivityMask != mask)
            {
                ActiveActivityMask = mask;
                try { OnActiveActivityChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnActiveActivityChanged threw: " + ex.Message); }
            }

            try
            {
                var clients = nm.ConnectedClientsList;
                if (clients == null) return;
                for (int i = 0; i < clients.Count; i++)
                {
                    ulong cid = clients[i].ClientId;
                    if (nm.IsHost && cid == nm.LocalClientId) continue;
                    var w = new FastBufferWriter(1, Allocator.Temp, 1);
                    try
                    {
                        w.WriteValueSafe(mask);
                        cmm.SendNamedMessage(CMM_ACTIVE_ACTIVITY, cid, w);
                    }
                    finally { w.Dispose(); }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastActiveActivity failed: " + ex.Message);
            }
        }

        private static void OnActiveActivityMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return;
            try
            {
                reader.ReadValueSafe(out byte mask);
                if (ActiveActivityMask == mask) return;
                ActiveActivityMask = mask;
                try { OnActiveActivityChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnActiveActivityChanged (client) threw: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnActiveActivityMessage decode failed: " + ex.Message);
            }
        }

        // ── Running-activity detail broadcast ───────────────────────────

        /// <summary>
        /// Server: pumped from <c>PuckAttackBehaviour.Update</c>.  While any
        /// activity is running, re-broadcasts the rich LIVE-card detail
        /// (~1s cadence) so the elapsed clock + standings stay current.
        /// Sends a single empty payload once after the last activity ends
        /// so clients clear their cards, then goes quiet until the next
        /// launch.
        /// </summary>
        internal static void TickRunningActivityBroadcast()
        {
            if (!NetworkRoles.IsServer) return;
            bool anyRunning = ActiveActivityMask != ActiveActivityNone;
            if (!anyRunning)
            {
                // One trailing empty broadcast to wipe stale cards, then idle.
                if (_runningActivityClearedSinceIdle) return;
                _runningActivityClearedSinceIdle = true;
                BroadcastRunningActivities();
                return;
            }
            _runningActivityClearedSinceIdle = false;

            float now = Time.unscaledTime;
            if (now < _nextRunningActivityBroadcast) return;
            _nextRunningActivityBroadcast = now + RUNNING_ACTIVITY_INTERVAL_SEC;
            BroadcastRunningActivities();
        }

        /// <summary>
        /// Server: gather every running activity's detail and push to all
        /// clients (and apply locally for the host).  Safe to call any
        /// time — used both by the periodic tick and as an immediate push
        /// on launch / teardown.
        /// </summary>
        public static void BroadcastRunningActivities()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;

            byte[] payload = EncodeRunningActivities();
            if (payload == null) return;

            // Apply locally first so the host UI updates (CMM doesn't loop back).
            try { DecodeAndApplyRunningActivities(payload); }
            catch (Exception ex) { Debug.LogWarning("[OWP] RunningActivities local apply failed: " + ex.Message); }

            int remoteClients = nm.IsHost ? nm.ConnectedClientsIds.Count - 1 : nm.ConnectedClientsIds.Count;
            if (remoteClients <= 0) return;

            try
            {
                ushort len = (ushort)Math.Min(payload.Length, ushort.MaxValue);
                int cap = 2 + payload.Length + 16;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(len);
                    for (int i = 0; i < payload.Length; i++) writer.WriteValueSafe(payload[i]);
                    cmm.SendNamedMessageToAll(CMM_RUNNING_ACTIVITY, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] BroadcastRunningActivities failed: " + ex.Message);
            }
        }

        // Push the current running-activity detail to a single (late-join)
        // client so they see populated LIVE cards immediately.
        private static void SendRunningActivitiesToClient(ulong clientId)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            var cmm = nm.CustomMessagingManager;
            if (cmm == null) return;
            if (nm.IsHost && clientId == nm.LocalClientId) return;
            byte[] payload = EncodeRunningActivities();
            if (payload == null) return;
            try
            {
                ushort len = (ushort)Math.Min(payload.Length, ushort.MaxValue);
                int cap = 2 + payload.Length + 16;
                var writer = new FastBufferWriter(cap, Allocator.Temp, cap);
                try
                {
                    writer.WriteValueSafe(len);
                    for (int i = 0; i < payload.Length; i++) writer.WriteValueSafe(payload[i]);
                    cmm.SendNamedMessage(CMM_RUNNING_ACTIVITY, clientId, writer);
                }
                finally { writer.Dispose(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] SendRunningActivitiesToClient failed: " + ex.Message);
            }
        }

        // Ask each activity controller for its running detail and serialise.
        // Wire format mirrors EncodeLobbySnapshot:
        //   byte count
        //   per activity: byte kind, byte mode, ushort elapsedSec,
        //                 shortstring scoreText, byte nameCount,
        //                 nameCount × shortstring
        private static byte[] EncodeRunningActivities()
        {
            using (var ms = new System.IO.MemoryStream())
            {
                var rows = new System.Collections.Generic.List<RunningActivitySnapshot>(7);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.DartsDuel,    rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.SkeeballDuel, rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.CurlingDuel,  rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.TimeTrial,    rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.Parkour,      rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.PuckOff,      rows);
                CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind.Pucklympics,  rows);

                ms.WriteByte((byte)Math.Min(rows.Count, 255));
                foreach (var r in rows)
                {
                    ms.WriteByte(r.Kind);
                    ms.WriteByte(r.Mode);
                    int e = r.ElapsedSec < 0 ? 0 : (r.ElapsedSec > ushort.MaxValue ? ushort.MaxValue : r.ElapsedSec);
                    ms.WriteByte((byte)(e & 0xFF));
                    ms.WriteByte((byte)((e >> 8) & 0xFF));
                    WriteUlong(ms, r.HostId);
                    WriteShortString(ms, r.ScoreText);
                    int nc = r.PlayerNames != null ? Math.Min(r.PlayerNames.Length, 255) : 0;
                    ms.WriteByte((byte)nc);
                    for (int i = 0; i < nc; i++) WriteShortString(ms, r.PlayerNames[i]);
                    int ic = r.PlayerIds != null ? Math.Min(r.PlayerIds.Length, 255) : 0;
                    ms.WriteByte((byte)ic);
                    for (int i = 0; i < ic; i++) WriteUlong(ms, r.PlayerIds[i]);
                    ms.WriteByte(r.PromptMode);
                    WriteShortString(ms, r.PromptText);
                }
                return ms.ToArray();
            }
        }

        // Query one controller's TryGetRunningSnapshot and append a row if
        // it's running.  Each controller is the source of truth for its
        // own standings text + elapsed semantics.
        private static void CollectRunningSnapshot(MyPuckMod.Lobby.LobbyKind kind,
            System.Collections.Generic.List<RunningActivitySnapshot> rows)
        {
            try
            {
                bool got; byte mode = 0; int elapsed = 0;
                System.Collections.Generic.List<string> names = null; string score = null;
                ulong[] ids = null; byte promptMode = 0; string prompt = "";
                switch (kind)
                {
                    case MyPuckMod.Lobby.LobbyKind.DartsDuel:
                        got = DartsDuel.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.SkeeballDuel:
                        got = SkeeballDuel.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.CurlingDuel:
                        got = CurlingDuel.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.TimeTrial:
                        got = TimeTrial.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.Parkour:
                        got = ParkourMinigame.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.PuckOff:
                        got = PuckOff.TryGetRunningSnapshot(out mode, out elapsed, out names, out score); break;
                    case MyPuckMod.Lobby.LobbyKind.Pucklympics:
                        got = Pucklympics.TryGetRunningSnapshot(out mode, out elapsed, out names, out score);
                        if (got)
                        {
                            ids = Pucklympics.GetParticipantIds();
                            Pucklympics.GetPromptSnapshot(out promptMode, out prompt);
                        }
                        break;
                    default: got = false; break;
                }
                if (!got) return;
                rows.Add(new RunningActivitySnapshot
                {
                    Kind        = (byte)kind,
                    Mode        = mode,
                    ElapsedSec  = elapsed,
                    ScoreText   = score ?? "",
                    PlayerNames = names != null ? names.ToArray() : System.Array.Empty<string>(),
                    PlayerIds   = ids ?? System.Array.Empty<ulong>(),
                    PromptMode  = promptMode,
                    PromptText  = prompt ?? "",
                    HostId      = MyPuckMod.Lobby.ActivityLobby.GetRunningHost(kind),
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] CollectRunningSnapshot(" + kind + ") threw: " + ex.Message);
            }
        }

        private static void OnRunningActivityMessage(ulong senderId, FastBufferReader reader)
        {
            if (NetworkRoles.IsServer) return; // host applies locally
            try
            {
                reader.ReadValueSafe(out ushort len);
                int safeLen = Math.Min((int)len, MaxCmmStringBytes * 4);
                byte[] buf = new byte[safeLen];
                for (int i = 0; i < safeLen; i++) reader.ReadValueSafe(out buf[i]);
                PendingRunningActivities.Enqueue(buf);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] OnRunningActivityMessage decode failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Public wrapper drained from the main-thread queue in
        /// <c>PuckAttackBehaviour.Update</c> (UI Toolkit mutations aren't
        /// safe off the main thread).
        /// </summary>
        public static void ApplyRunningActivitiesMainThread(byte[] payload)
            => DecodeAndApplyRunningActivities(payload);

        private static void DecodeAndApplyRunningActivities(byte[] payload)
        {
            try
            {
                using (var ms = new System.IO.MemoryStream(payload))
                {
                    int count = ms.ReadByte();
                    if (count < 0) count = 0;
                    var arr = new RunningActivitySnapshot[count];
                    for (int i = 0; i < count; i++)
                    {
                        var snap = new RunningActivitySnapshot();
                        snap.Kind       = (byte)ms.ReadByte();
                        snap.Mode       = (byte)ms.ReadByte();
                        int lo = ms.ReadByte(); int hi = ms.ReadByte();
                        snap.ElapsedSec = lo | (hi << 8);
                        snap.HostId     = ReadUlong(ms);
                        snap.ScoreText  = ReadShortString(ms);
                        int nc = ms.ReadByte();
                        if (nc < 0) nc = 0;
                        snap.PlayerNames = new string[nc];
                        for (int j = 0; j < nc; j++) snap.PlayerNames[j] = ReadShortString(ms);
                        int ic = ms.ReadByte();
                        if (ic < 0) ic = 0;
                        snap.PlayerIds = new ulong[ic];
                        for (int j = 0; j < ic; j++) snap.PlayerIds[j] = ReadUlong(ms);
                        int pm = ms.ReadByte();
                        snap.PromptMode = pm < 0 ? (byte)0 : (byte)pm;
                        snap.PromptText = ReadShortString(ms);
                        arr[i] = snap;
                    }
                    RunningActivities = arr;
                }
                try { OnRunningActivitiesChanged?.Invoke(); }
                catch (Exception ex) { Debug.LogWarning("[OWP] OnRunningActivitiesChanged threw: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] DecodeAndApplyRunningActivities failed: " + ex.Message);
            }
        }
    }
}
