using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Unity.Netcode;
using UnityEngine;

namespace MyPuckMod.Net
{
    [Serializable]
    public class LeaderboardSnapshot
    {
        // Flat per-metric fields keep JsonUtility serialization reliable;
        // the hours board uses only primitive string/int arrays.
        public string ttNormalName    = "";  public float ttNormalSec     = -1f;
        public string ttHardName      = "";  public float ttHardSec       = -1f;
        public string sk6Name         = "";  public int   sk6Score        = -1;
        public string sk9Name         = "";  public int   sk9Score        = -1;
        public string sk16Name        = "";  public int   sk16Score       = -1;
        public string tgEasyName      = "";  public int   tgEasyHits      = -1;
        public string tgMedName       = "";  public int   tgMedHits       = -1;
        public string tgHardName      = "";  public int   tgHardHits      = -1;
        public string dtHiScoreName   = "";  public int   dtHiScore       = -1;
        public string dtBustName      = "";  public int   dtBustDarts     = -1;
        public string dtNoBustName    = "";  public int   dtNoBustDarts   = -1;
        public string[] hoursNames    = new string[0];
        public int[] hoursMinutes     = new int[0];
        public int[] hoursRanks       = new int[0];

        // Top-10 boards, pre-formatted by the server as newline-separated
        // rows (flat strings keep JsonUtility happy).
        public string raceMmrTop10     = "";
        public string dartsMmrTop10    = "";
        public string curlingMmrTop10  = "";
        public string skeeballMmrTop10 = "";
        public string parkourMmrTop10  = "";
        public string parkourTimeTop10 = "";
        public string puckOffMmrTop10  = "";
    }

    [Serializable]
    public class PlayerRecord
    {
        public const float StartingMmr = 1000f;

        public string steamId;
        public string name;

        // TimeTrial — best (lowest) finish time in seconds, per mode.
        // -1f sentinels mean "no record yet".  Lower is better.
        public float timeTrialBestNormal = -1f;
        public float timeTrialBestHard   = -1f;

        // Parkour — best (lowest) finish time in seconds.
        public float parkourBestTime = -1f;

        // Skeeball — highest single-round individual score, partitioned
        // by mode (6 / 9 / 16 balls).  All modes are PvP turn-based;
        // each player only records their own score (no team total).
        public int skeeballHigh6  = -1;
        public int skeeballHigh9  = -1;
        public int skeeballHigh16 = -1;

        // MovingTarget — max hits in a single session, per variant.
        public int targetEasyMaxHits = -1;
        public int targetMaxHits     = -1;
        public int targetHardMaxHits = -1;

        // Darts.  Bust / NoBust track FEWEST darts thrown to check out
        // (lower is better; reads as "won in N darts").  HighScore tracks
        // the HIGHEST 1-round total (higher is better).  Default / discon-
        // nect wins don't update the checkout PBs (no real dart finish).
        public int dartsBestHighScore      = -1;
        public int dartsBestDartsBust      = -1;
        public int dartsBestDartsNoBust    = -1;

        // MMR per competitive category (see MmrCategory).  Everyone starts
        // at StartingMmr; the has* flags mark categories actually played.
        public float raceMmr     = StartingMmr;
        public float dartsMmr    = StartingMmr;
        public float curlingMmr  = StartingMmr;
        public float skeeballMmr = StartingMmr;
        public float parkourMmr  = StartingMmr;
        public float puckOffMmr  = StartingMmr;
        public bool hasRaceMmr;
        public bool hasDartsMmr;
        public bool hasCurlingMmr;
        public bool hasSkeeballMmr;
        public bool hasParkourMmr;
        public bool hasPuckOffMmr;

        public float playtimeSeconds;

        // Per-viewer ranks. These are populated only on the copy sent to the
        // owning client; the persistent record keeps them at their defaults.
        public int timeTrialNormalRank;
        public int timeTrialHardRank;
        public int skeeball6Rank;
        public int skeeball9Rank;
        public int skeeball16Rank;
        public int targetEasyRank;
        public int targetMediumRank;
        public int targetHardRank;
        public int dartsHighScoreRank;
        public int dartsBustRank;
        public int dartsNoBustRank;
        public int playtimeRank;
    }

    [Serializable]
    public class PlayerRecordsFile
    {
        public List<PlayerRecord> records = new List<PlayerRecord>();
    }

    /// <summary>
    /// Server-side persistent store of per-player activity records, active
    /// playtime, and high scores keyed by Steam ID. Mirrors the MOTD mod's server-
    /// config pattern: JSON at &lt;puck-root&gt;/config/OWPRecords.json,
    /// loaded lazily on the server, never created on clients.
    ///
    /// Each activity's finish handler calls one of the Update* methods;
    /// the update overwrites the on-disk record if it beats the old one
    /// (lower for time trial, higher for everything else), saves the
    /// file, and pushes the updated record back to the owning client so
    /// their HUD can display the new PB suffix.
    /// </summary>
    public static class PlayerRecords
    {
        private static readonly Dictionary<string, PlayerRecord> _byId
            = new Dictionary<string, PlayerRecord>(StringComparer.OrdinalIgnoreCase);
        private static string _path;
        private static bool _loaded;

        private static Action<PlayerBodySpawned> _onPlayerBodySpawned;
        private static bool _hooked;
        private const float InactivityTimeoutSeconds = 15f * 60f;
        private const int HoursLeaderboardLimit = 100;
        private sealed class PlaytimeSession
        {
            public float LastAccountedAt;
            public float LastInputAt;
            public float PendingSeconds;
            public float LastInputSignalAt = -1f;
            public string SteamId;
            public string PlayerName;
        }
        private static readonly Dictionary<ulong, PlaytimeSession> _playtimeSessions
            = new Dictionary<ulong, PlaytimeSession>();

        // ── Initialize / Shutdown (lifecycle for the body-spawn hook) ─

        /// <summary>
        /// Subscribes to <c>Event_Everyone_OnPlayerBodySpawned</c> so we
        /// push every player their record once their Player object is
        /// guaranteed alive in <c>PlayerManager</c>.  The
        /// <see cref="OpenWorldNetworkSync.OnClientConnected_Server"/>
        /// sync path can fire BEFORE the Player has been added to
        /// PlayerManager (especially for the host on self-connect), and
        /// <see cref="ResolveIdentity"/> returns false in that window —
        /// so without this hook the host's existing PB never reaches
        /// their own HUD until they finish a new activity.
        /// </summary>
        public static void Initialize()
        {
            if (_hooked) return;
            _onPlayerBodySpawned = OnPlayerBodySpawned;
            EventManager.Subscribe(_onPlayerBodySpawned);
            _hooked = true;
        }

        public static void Shutdown()
        {
            if (NetworkRoles.IsServer)
            {
                var now = Time.realtimeSinceStartup;
                var changed = false;
                foreach (var kv in _playtimeSessions)
                {
                    AdvancePlaytime(kv.Key, kv.Value, now);
                    changed |= CommitPlaytime(kv.Key, kv.Value, true, false);
                }
                _playtimeSessions.Clear();
                if (changed) Save();
            }
            if (!_hooked) return;
            EventManager.Unsubscribe(_onPlayerBodySpawned);
            _hooked = false;
        }

        private static void OnPlayerBodySpawned(PlayerBodySpawned message)
        {
            try
            {
                if (!NetworkRoles.IsServer) return;
                var body = message.PlayerBody;
                if (body == null) return;

                // Use body.Player directly instead of routing through
                // PlayerManager.GetPlayerByClientId — that lookup was the
                // exact race we're hooking this event to dodge.  body.Player
                // is set by PlayerBody.OnNetworkSpawn BEFORE this event
                // fires (same guarantee PerPlayerConfigManager relies on).
                var player = body.Player;
                if (player == null) return;
                if (player.IsReplay) return;
                if (player.SteamId == null) return;
                string steamId = player.SteamId;
                if (string.IsNullOrEmpty(steamId)) return;
                ulong clientId = body.OwnerClientId;

                EnsureLoaded();
                if (_playtimeSessions.TryGetValue(clientId, out var playtimeSession))
                {
                    playtimeSession.SteamId = steamId;
                    playtimeSession.PlayerName = player.Username != null ? player.Username.ToString() : null;
                }

                // Always push the leaderboard — a joiner with no record of
                // their own still needs to see the LEADER line.
                try { OpenWorldNetworkSync.SendLeaderboardToClient(clientId, ComputeLeaderboard()); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: body-spawn leaderboard send failed: " + ex.Message); }

                // Push their own record by steamId lookup — bypasses
                // PlayerManager entirely so this works on the host's first
                // body-spawn even if the Player→PlayerManager registration
                // is still in flight.  Name refresh is deferred to the
                // next GetOrCreate call (i.e. their next PB save).
                var rec = CreateClientRecord(steamId);
                if (rec == null) return;
                try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, rec); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: body-spawn record send failed: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] PlayerRecords.OnPlayerBodySpawned threw: " + ex.Message);
            }
        }

        // ── Path resolution (matches MOTD's pattern) ──────────────────
        private static string ResolvePath()
        {
            string gameRoot = Application.dataPath;
            if (gameRoot.EndsWith("Puck_Data"))
                gameRoot = Directory.GetParent(gameRoot).FullName;
            string configDir = Path.Combine(gameRoot, "config");
            try { if (!Directory.Exists(configDir)) Directory.CreateDirectory(configDir); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: couldn't create config dir: " + ex.Message); }
            return Path.Combine(configDir, "OWPRecords.json");
        }

        // ── Lifecycle ─────────────────────────────────────────────────

        /// <summary>
        /// Load the records file from disk if it exists.  Idempotent.
        /// Server-only — pure clients don't read or write the file.
        /// </summary>
        public static void EnsureLoaded()
        {
            if (_loaded) return;
            // IsServer check first — flipping _loaded for a client would
            // permanently lock out the load when the same process later
            // becomes a server (single-process host migration / shutdown +
            // re-host).  Server-only callers already gate, so this is
            // belt-and-braces.
            if (!NetworkRoles.IsServer) return;
            _loaded = true;

            _path = ResolvePath();
            if (!File.Exists(_path))
            {
                Debug.Log("[OWP] PlayerRecords: no existing file at " + _path + " — starting fresh.");
                return;
            }
            try
            {
                string raw = File.ReadAllText(_path);

                // First try the wrapper-class parse.  If it works (the
                // common case once the file has been saved at least once
                // by the manual writer), we're done.
                bool parsedAny = false;
                try
                {
                    var parsed = JsonUtility.FromJson<PlayerRecordsFile>(raw);
                    if (parsed != null && parsed.records != null && parsed.records.Count > 0)
                    {
                        foreach (var r in parsed.records)
                        {
                            if (r == null || string.IsNullOrEmpty(r.steamId)) continue;
                            _byId[r.steamId] = r;
                            parsedAny = true;
                        }
                    }
                }
                catch (Exception inner)
                {
                    Debug.LogWarning("[OWP] PlayerRecords: wrapper parse threw: " + inner.Message);
                }

                // Fallback: JsonUtility.FromJson on a List-bearing wrapper
                // has the same opaque-failure mode as its ToJson did
                // (returns a wrapper with empty records even though the
                // raw JSON had data).  When that happens we manually
                // extract each top-level `{...}` block from inside the
                // records:[ … ] array and decode each as a single
                // PlayerRecord (which JsonUtility handles correctly).
                if (!parsedAny && raw.IndexOf("\"steamId\"", StringComparison.Ordinal) >= 0)
                {
                    int extracted = ManualParseRecords(raw, _byId);
                    if (extracted > 0)
                        Debug.Log("[OWP] PlayerRecords: wrapper parse returned empty; manual fallback recovered "
                                  + extracted + " record(s).");
                }

                Debug.Log("[OWP] PlayerRecords: loaded " + _byId.Count + " record(s) from " + _path + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] PlayerRecords: failed to parse " + _path + ": " + ex.Message);
            }
        }

        // Brace-depth scanner: find each top-level `{...}` block inside
        // the records:[ … ] array.  Handles strings (and escaped quotes
        // within them) so a steamId containing `{` or `}` doesn't throw
        // off the depth counter.  Returns the count added to <paramref name="dest"/>.
        private static int ManualParseRecords(string raw, Dictionary<string, PlayerRecord> dest)
        {
            int added = 0;
            int recordsIdx = raw.IndexOf("\"records\"", StringComparison.Ordinal);
            if (recordsIdx < 0) return 0;
            int arrayOpen = raw.IndexOf('[', recordsIdx);
            if (arrayOpen < 0) return 0;

            int i = arrayOpen + 1;
            int n = raw.Length;
            while (i < n)
            {
                // Skip whitespace + commas between top-level records.
                while (i < n && (raw[i] == ' ' || raw[i] == ',' || raw[i] == '\n' || raw[i] == '\r' || raw[i] == '\t'))
                    i++;
                if (i >= n) break;
                if (raw[i] == ']') break;        // end of records array
                if (raw[i] != '{') { i++; continue; }

                int objStart = i;
                int depth = 0;
                bool inString = false;
                for (; i < n; i++)
                {
                    char c = raw[i];
                    if (inString)
                    {
                        if (c == '\\' && i + 1 < n) { i++; continue; }
                        if (c == '"') inString = false;
                        continue;
                    }
                    if (c == '"') { inString = true; continue; }
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                }
                int objEnd = i; // one past the closing brace
                if (objEnd <= objStart) break;

                string block = raw.Substring(objStart, objEnd - objStart);
                try
                {
                    var rec = JsonUtility.FromJson<PlayerRecord>(block);
                    if (rec != null && !string.IsNullOrEmpty(rec.steamId))
                    {
                        dest[rec.steamId] = rec;
                        added++;
                    }
                }
                catch { /* skip malformed record */ }
            }
            return added;
        }

        private static void Save()
        {
            if (!NetworkRoles.IsServer) return;
            if (string.IsNullOrEmpty(_path)) _path = ResolvePath();
            try
            {
                // Build the JSON manually rather than feeding a wrapper
                // class to JsonUtility — JsonUtility silently emitted an
                // empty `{}` when fed a `PlayerRecordsFile { records: [...] }`
                // wrapper, so we drive the array shell ourselves and only
                // rely on JsonUtility for the leaf PlayerRecord encode
                // (which works correctly when called directly).
                var sb = new System.Text.StringBuilder(256);
                sb.Append("{\n  \"records\": [");
                bool first = true;
                foreach (var kv in _byId)
                {
                    if (!first) sb.Append(',');
                    sb.Append("\n    ");
                    sb.Append(JsonUtility.ToJson(kv.Value, false));
                    first = false;
                }
                if (!first) sb.Append("\n  ");
                sb.Append("]\n}");

                // Atomic write: stage to .tmp first, then File.Replace (or
                // Move on first run) so a crash mid-write doesn't truncate
                // the existing records file.  Same pattern OWPKeybinds uses
                // for its config write.
                string content = sb.ToString();
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, content);
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else                    File.Move(tmp, _path);
                Debug.Log("[OWP] PlayerRecords: saved " + _byId.Count
                          + " record(s) to " + _path + ".");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] PlayerRecords: failed to write " + _path + ": " + ex.Message);
            }
        }

        // ── Helpers ───────────────────────────────────────────────────

        // clientId → (steamId, name) as last seen.  Lets results that land
        // after a player disconnects (e.g. MMR for a race they left) still
        // reach the right record.  Activities prime it via CacheIdentities.
        private static readonly Dictionary<ulong, (string steamId, string name)> _identityCache =
            new Dictionary<ulong, (string steamId, string name)>();

        // Resolve (clientId → steamId + name) without crashing if the player
        // has dropped between the activity finishing and the update call;
        // falls back to the identity cache.
        private static bool ResolveIdentity(ulong clientId, out string steamId, out string name)
        {
            steamId = null; name = null;
            try
            {
                var p = GameApi.Players.GetPlayerByClientId(clientId);
                if (p != null && !string.IsNullOrEmpty(p.SteamId))
                {
                    steamId = p.SteamId;
                    name = p.Username;
                    _identityCache[clientId] = (steamId, name);
                    return true;
                }
            }
            catch { }
            if (_identityCache.TryGetValue(clientId, out var cached))
            {
                steamId = cached.steamId;
                name = cached.name;
                return !string.IsNullOrEmpty(steamId);
            }
            return false;
        }

        /// <summary>Remember who is playing an activity, so its results survive disconnects.</summary>
        public static void CacheIdentities(IEnumerable<ulong> clientIds)
        {
            if (!NetworkRoles.IsServer || clientIds == null) return;
            foreach (ulong clientId in clientIds)
            {
                try { ResolveIdentity(clientId, out _, out _); }
                catch (Exception ex)
                {
                    Debug.LogWarning("[OWP] PlayerRecords: could not cache identity for client " + clientId + ": " + ex.Message);
                }
            }
        }

        private static PlayerRecord GetOrCreate(string steamId, string name)
        {
            if (!_byId.TryGetValue(steamId, out var rec))
            {
                rec = new PlayerRecord { steamId = steamId, name = name };
                _byId[steamId] = rec;
            }
            else if (!string.IsNullOrEmpty(name))
            {
                rec.name = name; // refresh latest display name
            }
            return rec;
        }

        /// <summary>Lookup by steam ID; null if no record stored.</summary>
        public static PlayerRecord TryGet(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return null;
            _byId.TryGetValue(steamId, out var r);
            return r;
        }

        /// <summary>Lookup by client ID; null if the player can't be resolved or has no record.</summary>
        public static PlayerRecord TryGetForClient(ulong clientId)
        {
            if (!ResolveIdentity(clientId, out var steamId, out _)) return null;
            return TryGet(steamId);
        }

        // ── MMR ───────────────────────────────────────────────────────

        // Points for places 1-4 in a 4-player result.
        private static readonly float[] MmrPlacementPoints = { 50f, 25f, -25f, -50f };

        /// <summary>
        /// Apply one rated result.  <paramref name="placementGroups"/> lists
        /// the finishing order, best first; players in the same group tied and
        /// share the average of the places they span.  Rated results:
        ///   * League Race / Darts / Curling / Skeeball: exactly 4 players
        ///     (+50 / +25 / -25 / -50);
        ///   * Parkour: 2-4 players (2: ±50, 3: +50 / 0 / -50, 4: as above);
        ///   * Puck Off: two teams of two, winners first.  Base ±50, shifted by
        ///     the team-average MMR gap (an upset pays up to 75, a stomp down
        ///     to 25).
        /// Returns one chat line per player describing the change.
        /// </summary>
        public static List<string> ApplyMmrPlacements(MmrCategory category, IList<ulong[]> placementGroups)
        {
            var lines = new List<string>();
            if (!NetworkRoles.IsServer) return lines;
            EnsureLoaded();
            if (placementGroups == null || placementGroups.Count == 0) return lines;

            int total = 0;
            var unique = new HashSet<ulong>();
            foreach (ulong[] group in placementGroups)
            {
                if (group == null || group.Length == 0) return lines;
                foreach (ulong id in group)
                {
                    if (!unique.Add(id)) return lines;
                    total++;
                }
            }

            bool validCount = category == MmrCategory.Parkour ? total >= 2 && total <= 4 : total == 4;
            if (!validCount)
            {
                Debug.LogWarning("[OWP] MMR update skipped: invalid number of unique placements for " + category + ".");
                return lines;
            }

            float puckOffDelta = 50f;
            if (category == MmrCategory.PuckOff)
            {
                if (placementGroups.Count != 2 || placementGroups[0].Length != 2 || placementGroups[1].Length != 2)
                {
                    Debug.LogWarning("[OWP] Puck Off MMR update skipped: expected two teams of two players.");
                    return lines;
                }
                if (!TryTeamAverageMmr(placementGroups[0], category, out float winnersAvg)
                    || !TryTeamAverageMmr(placementGroups[1], category, out float losersAvg))
                    return lines;
                float gap = losersAvg - winnersAvg;
                puckOffDelta = Math.Abs(gap) > 3000f
                    ? (gap > 0f ? 75f : 25f)
                    : 50f + gap * (25f / 3001f);
            }

            float[] points = category == MmrCategory.Parkour && total == 2 ? new[] { 50f, -50f }
                           : category == MmrCategory.Parkour && total == 3 ? new[] { 50f, 0f, -50f }
                           : MmrPlacementPoints;

            var changes = new List<(ulong clientId, PlayerRecord rec, float delta)>(4);
            int place = 1;
            foreach (ulong[] group in placementGroups)
            {
                int lastPlace = place + group.Length - 1;
                float delta;
                if (category == MmrCategory.PuckOff)
                {
                    delta = place == 1 ? puckOffDelta : -puckOffDelta;
                }
                else
                {
                    delta = 0f;
                    for (int p = place; p <= lastPlace; p++) delta += points[p - 1];
                    delta /= group.Length;
                }
                foreach (ulong id in group)
                {
                    if (!ResolveIdentity(id, out var steamId, out var name))
                    {
                        Debug.LogWarning("[OWP] MMR update skipped for client " + id + ": Steam identity could not be resolved.");
                        continue;
                    }
                    changes.Add((id, GetOrCreate(steamId, name), delta));
                }
                place = lastPlace + 1;
            }
            if (changes.Count != total)
            {
                Debug.LogWarning("[OWP] MMR update skipped: not all participant Steam identities were available.");
                return lines;
            }

            foreach (var c in changes)
                SetMmr(c.rec, category, GetMmr(c.rec, category) + c.delta);
            PersistAndBroadcastAll();

            foreach (var c in changes)
            {
                string signed = c.delta > 0f ? "+" + FormatMmr(c.delta) : FormatMmr(c.delta);
                lines.Add(c.rec.name + ": " + signed + " " + MmrLabel(category) + " MMR (" + FormatMmr(GetMmr(c.rec, category)) + ")");
            }
            return lines;
        }

        private static bool TryTeamAverageMmr(ulong[] team, MmrCategory category, out float average)
        {
            average = 0f;
            foreach (ulong id in team)
            {
                if (!ResolveIdentity(id, out var steamId, out var name))
                {
                    Debug.LogWarning("[OWP] Puck Off MMR update skipped: Steam identity could not be resolved for client " + id + ".");
                    return false;
                }
                average += GetMmr(GetOrCreate(steamId, name), category);
            }
            average /= team.Length;
            return true;
        }

        private static bool HasMmr(PlayerRecord r, MmrCategory category)
        {
            switch (category)
            {
                case MmrCategory.LeagueRace:    return r.hasRaceMmr;
                case MmrCategory.DartsBust:     return r.hasDartsMmr;
                case MmrCategory.Curling:       return r.hasCurlingMmr;
                case MmrCategory.Skeeball9Ball: return r.hasSkeeballMmr;
                case MmrCategory.PuckOff:       return r.hasPuckOffMmr;
                default:                        return r.hasParkourMmr;
            }
        }

        private static float GetMmr(PlayerRecord r, MmrCategory category)
        {
            if (!HasMmr(r, category)) return PlayerRecord.StartingMmr;
            switch (category)
            {
                case MmrCategory.LeagueRace:    return r.raceMmr;
                case MmrCategory.DartsBust:     return r.dartsMmr;
                case MmrCategory.Curling:       return r.curlingMmr;
                case MmrCategory.Skeeball9Ball: return r.skeeballMmr;
                case MmrCategory.PuckOff:       return r.puckOffMmr;
                default:                        return r.parkourMmr;
            }
        }

        private static void SetMmr(PlayerRecord r, MmrCategory category, float value)
        {
            switch (category)
            {
                case MmrCategory.LeagueRace:    r.raceMmr = value;     r.hasRaceMmr = true;     break;
                case MmrCategory.DartsBust:     r.dartsMmr = value;    r.hasDartsMmr = true;    break;
                case MmrCategory.Curling:       r.curlingMmr = value;  r.hasCurlingMmr = true;  break;
                case MmrCategory.Skeeball9Ball: r.skeeballMmr = value; r.hasSkeeballMmr = true; break;
                case MmrCategory.PuckOff:       r.puckOffMmr = value;  r.hasPuckOffMmr = true;  break;
                default:                        r.parkourMmr = value;  r.hasParkourMmr = true;  break;
            }
        }

        private static string MmrLabel(MmrCategory category)
        {
            switch (category)
            {
                case MmrCategory.LeagueRace:    return "Race";
                case MmrCategory.DartsBust:     return "Darts";
                case MmrCategory.Curling:       return "Curling";
                case MmrCategory.Skeeball9Ball: return "Skeeball";
                case MmrCategory.PuckOff:       return "Puck Off";
                default:                        return "Parkour";
            }
        }

        private static string FormatMmr(float value) => value.ToString("0.#", CultureInfo.InvariantCulture);

        // Top-10 boards travel as newline-separated "value|base64(name)" rows
        // (base64 keeps '|' and newlines in names from breaking the format).
        private static string BuildMmrTop10(MmrCategory category)
        {
            var rated = new List<PlayerRecord>();
            foreach (PlayerRecord r in _byId.Values)
                if (r != null && HasMmr(r, category)) rated.Add(r);
            rated.Sort((a, b) =>
            {
                int byMmr = GetMmr(b, category).CompareTo(GetMmr(a, category));
                return byMmr != 0 ? byMmr : string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
            });
            var sb = new StringBuilder();
            for (int i = 0; i < Math.Min(10, rated.Count); i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(FormatMmr(GetMmr(rated[i], category))).Append('|').Append(EncodeBoardName(rated[i].name));
            }
            return sb.ToString();
        }

        private static string BuildParkourTimeTop10()
        {
            var timed = new List<PlayerRecord>();
            foreach (PlayerRecord r in _byId.Values)
                if (r != null && r.parkourBestTime > 0f && !float.IsNaN(r.parkourBestTime) && !float.IsInfinity(r.parkourBestTime))
                    timed.Add(r);
            timed.Sort((a, b) =>
            {
                int byTime = a.parkourBestTime.CompareTo(b.parkourBestTime);
                return byTime != 0 ? byTime : string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
            });
            var sb = new StringBuilder();
            for (int i = 0; i < Math.Min(10, timed.Count); i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(timed[i].parkourBestTime.ToString("0.###", CultureInfo.InvariantCulture))
                  .Append('|').Append(EncodeBoardName(timed[i].name));
            }
            return sb.ToString();
        }

        private static string EncodeBoardName(string name) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(name ?? "?"));

        // ── Update entry points ───────────────────────────────────────

        /// <summary>Lower is better.  No-op if the new time isn't an improvement.</summary>
        public static void UpdateParkourBestTime(ulong clientId, float seconds)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (seconds <= 0f || float.IsNaN(seconds) || float.IsInfinity(seconds)) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);
            if (rec.parkourBestTime > 0f && seconds >= rec.parkourBestTime) return;
            rec.parkourBestTime = seconds;
            PersistAndSync(rec);
        }

        /// <summary>Lower is better.  No-op if the new time isn't an improvement.</summary>
        public static void UpdateTimeTrial(ulong clientId, TimeTrialMode mode, float seconds)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (seconds <= 0f || float.IsNaN(seconds) || float.IsInfinity(seconds)) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);

            bool improved = false;
            if (mode == TimeTrialMode.Hard)
            {
                if (rec.timeTrialBestHard < 0f || seconds < rec.timeTrialBestHard)
                {
                    rec.timeTrialBestHard = seconds;
                    improved = true;
                }
            }
            else
            {
                if (rec.timeTrialBestNormal < 0f || seconds < rec.timeTrialBestNormal)
                {
                    rec.timeTrialBestNormal = seconds;
                    improved = true;
                }
            }
            if (improved) PersistAndSync(rec);
        }

        public static void UpdateSkeeball(ulong clientId, SkeeballGameMode mode, int score)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (score < 0) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);

            bool improved = false;
            switch (mode)
            {
                case SkeeballGameMode.Balls6:
                    if (score > rec.skeeballHigh6)  { rec.skeeballHigh6  = score; improved = true; }
                    break;
                case SkeeballGameMode.Balls16:
                    if (score > rec.skeeballHigh16) { rec.skeeballHigh16 = score; improved = true; }
                    break;
                case SkeeballGameMode.Balls9:
                default:
                    if (score > rec.skeeballHigh9)  { rec.skeeballHigh9  = score; improved = true; }
                    break;
            }
            if (improved) PersistAndSync(rec);
        }

        public static void UpdateMovingTarget(ulong clientId, string variantLabel, int hits)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (hits < 0) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);

            bool improved = false;
            string vl = variantLabel ?? "Target";
            if (vl.IndexOf("Easy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (hits > rec.targetEasyMaxHits) { rec.targetEasyMaxHits = hits; improved = true; }
            }
            else if (vl.IndexOf("Hard", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (hits > rec.targetHardMaxHits) { rec.targetHardMaxHits = hits; improved = true; }
            }
            else
            {
                if (hits > rec.targetMaxHits) { rec.targetMaxHits = hits; improved = true; }
            }
            if (improved) PersistAndSync(rec);
        }

        /// <summary>Lower is better.  No-op if <paramref name="dartsThrown"/> isn't an improvement.</summary>
        public static void UpdateDartsCheckout(ulong clientId, DartsGameMode mode, int dartsThrown)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (dartsThrown <= 0) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);

            bool improved = false;
            switch (mode)
            {
                case DartsGameMode.Bust:
                    if (rec.dartsBestDartsBust < 0 || dartsThrown < rec.dartsBestDartsBust)
                    { rec.dartsBestDartsBust = dartsThrown; improved = true; }
                    break;
                case DartsGameMode.NoBust:
                    if (rec.dartsBestDartsNoBust < 0 || dartsThrown < rec.dartsBestDartsNoBust)
                    { rec.dartsBestDartsNoBust = dartsThrown; improved = true; }
                    break;
                // High Score doesn't check out on a dart — it records via
                // UpdateDartsHighScore instead, so it never reaches here.
                default:
                    break;
            }
            if (improved) PersistAndSync(rec);
        }

        /// <summary>Higher is better.  No-op unless <paramref name="score"/>
        /// beats the stored High Score best.</summary>
        public static void UpdateDartsHighScore(ulong clientId, int score)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            if (score <= 0) return;
            if (!ResolveIdentity(clientId, out var steamId, out var name)) return;
            var rec = GetOrCreate(steamId, name);
            if (score > rec.dartsBestHighScore)
            {
                rec.dartsBestHighScore = score;
                PersistAndSync(rec);
            }
        }

        /// <summary>Which activity's records an admin reset targets.</summary>
        public enum LbActivity { TimeTrial, Skeeball, Darts, Target, All }

        /// <summary>
        /// Admin reset: wipe every player's PBs for <paramref name="which"/>
        /// activity (or all), leaving the others intact.  Saves, re-broadcasts
        /// the leaderboard, and re-syncs connected clients so their HUD PB
        /// suffix clears without a reconnect.  Returns how many records had a
        /// PB cleared for that activity.
        /// </summary>
        public static int ResetActivity(LbActivity which)
        {
            if (!NetworkRoles.IsServer) return 0;
            EnsureLoaded();
            bool tt   = which == LbActivity.TimeTrial || which == LbActivity.All;
            bool skee = which == LbActivity.Skeeball  || which == LbActivity.All;
            bool dart = which == LbActivity.Darts     || which == LbActivity.All;
            bool targ = which == LbActivity.Target    || which == LbActivity.All;

            int cleared = 0;
            foreach (var kv in _byId)
            {
                var rec = kv.Value;
                bool had = false;
                if (tt)
                {
                    if (rec.timeTrialBestNormal >= 0f || rec.timeTrialBestHard >= 0f) had = true;
                    rec.timeTrialBestNormal = -1f; rec.timeTrialBestHard = -1f;
                }
                if (skee)
                {
                    if (rec.skeeballHigh6 >= 0 || rec.skeeballHigh9 >= 0 || rec.skeeballHigh16 >= 0) had = true;
                    rec.skeeballHigh6 = -1; rec.skeeballHigh9 = -1; rec.skeeballHigh16 = -1;
                }
                if (dart)
                {
                    if (rec.dartsBestHighScore >= 0 || rec.dartsBestDartsBust >= 0 || rec.dartsBestDartsNoBust >= 0) had = true;
                    rec.dartsBestHighScore = -1; rec.dartsBestDartsBust = -1; rec.dartsBestDartsNoBust = -1;
                }
                if (targ)
                {
                    if (rec.targetEasyMaxHits >= 0 || rec.targetMaxHits >= 0 || rec.targetHardMaxHits >= 0) had = true;
                    rec.targetEasyMaxHits = -1; rec.targetMaxHits = -1; rec.targetHardMaxHits = -1;
                }
                if (had) cleared++;
            }
            PersistAndBroadcastAll();
            Debug.Log("[OWP] PlayerRecords: " + which + " PBs reset (" + cleared + " record(s) cleared).");
            return cleared;
        }

        /// <summary>Legacy alias for the time-trial reset (drives /ttreset).</summary>
        public static int ResetTimeTrials() => ResetActivity(LbActivity.TimeTrial);

        /// <summary>
        /// Admin: remove ONE player's entire record entry — for scrubbing a
        /// single cheater instead of wiping the whole board.  Matches by exact
        /// Steam ID, else a case-insensitive name substring.  Returns a feedback
        /// string (removed / not found / ambiguous).
        /// </summary>
        public static string RemovePlayer(string fragment)
        {
            if (!NetworkRoles.IsServer) return "Server only.";
            if (string.IsNullOrWhiteSpace(fragment)) return "Usage: lbremove <player or steamId>";
            EnsureLoaded();
            string raw = fragment.Trim();
            string lower = raw.ToLowerInvariant();

            // Exact Steam ID wins outright.
            if (_byId.TryGetValue(raw, out var exact))
            {
                string n = exact.name;
                _byId.Remove(raw);
                PersistAndBroadcastAll();
                return "Removed records for " + (string.IsNullOrEmpty(n) ? raw : n) + ".";
            }

            // Otherwise case-insensitive name substring — must be unique.
            string matchKey = null, matchName = null; int hits = 0;
            foreach (var kv in _byId)
            {
                var name = kv.Value.name;
                if (string.IsNullOrEmpty(name)) continue;
                if (name.ToLowerInvariant().IndexOf(lower, StringComparison.Ordinal) < 0) continue;
                matchKey = kv.Key; matchName = name; hits++;
            }
            if (hits == 0) return "No record matches '" + raw + "'.";
            if (hits > 1)  return "'" + raw + "' matches " + hits + " players — be more specific.";
            _byId.Remove(matchKey);
            PersistAndBroadcastAll();
            return "Removed records for " + matchName + ".";
        }

        // Save + re-broadcast the leaderboard + re-sync every connected client's
        // own (ranked) record so HUD PB suffixes update live.  Shared by the
        // admin reset / remove paths.
        private static void PersistAndBroadcastAll() => PersistAndSync(null);

        private static void PersistAndSync(PlayerRecord rec)
        {
            Save();
            // Any per-player improvement may also be a new global best —
            // recompute and broadcast, then refresh per-viewer ranks for
            // every connected player.
            try { OpenWorldNetworkSync.BroadcastLeaderboard(ComputeLeaderboard()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: leaderboard broadcast failed: " + ex.Message); }
            SyncOnlinePlayerRecords();
        }

        /// <summary>
        /// Walk every stored record and find the best-per-metric.  "Best"
        /// is LOWEST for time-trial + darts (fewer seconds / fewer darts
        /// to win = better) and HIGHEST for skeeball + target (more
        /// points / hits = better).  Names that come back blank mean no
        /// player has registered a score on that metric yet.
        /// </summary>
        public static LeaderboardSnapshot ComputeLeaderboard()
        {
            var lb = new LeaderboardSnapshot();
            var hours = new List<PlayerRecord>();
            foreach (var kv in _byId)
            {
                var r = kv.Value;
                if (r == null) continue;
                string nm = string.IsNullOrEmpty(r.name) ? "?" : r.name;
                if (Mathf.FloorToInt(r.playtimeSeconds / 60f) > 0) hours.Add(r);

                // Time trial — lower is better.
                if (r.timeTrialBestNormal > 0f && (lb.ttNormalSec < 0f || r.timeTrialBestNormal < lb.ttNormalSec))
                { lb.ttNormalSec = r.timeTrialBestNormal; lb.ttNormalName = nm; }
                if (r.timeTrialBestHard   > 0f && (lb.ttHardSec   < 0f || r.timeTrialBestHard   < lb.ttHardSec))
                { lb.ttHardSec   = r.timeTrialBestHard;   lb.ttHardName   = nm; }

                // Skeeball — higher is better, partitioned by ball count.
                if (r.skeeballHigh6  > lb.sk6Score)  { lb.sk6Score  = r.skeeballHigh6;  lb.sk6Name  = nm; }
                if (r.skeeballHigh9  > lb.sk9Score)  { lb.sk9Score  = r.skeeballHigh9;  lb.sk9Name  = nm; }
                if (r.skeeballHigh16 > lb.sk16Score) { lb.sk16Score = r.skeeballHigh16; lb.sk16Name = nm; }

                // Target — higher is better.
                if (r.targetEasyMaxHits > lb.tgEasyHits) { lb.tgEasyHits = r.targetEasyMaxHits; lb.tgEasyName = nm; }
                if (r.targetMaxHits     > lb.tgMedHits)  { lb.tgMedHits  = r.targetMaxHits;     lb.tgMedName  = nm; }
                if (r.targetHardMaxHits > lb.tgHardHits) { lb.tgHardHits = r.targetHardMaxHits; lb.tgHardName = nm; }

                // Darts High Score — higher is better.
                if (r.dartsBestHighScore > 0 && r.dartsBestHighScore > lb.dtHiScore)
                { lb.dtHiScore = r.dartsBestHighScore; lb.dtHiScoreName = nm; }
                // Darts checkout modes — fewer darts is better.
                if (r.dartsBestDartsBust     > 0 && (lb.dtBustDarts     < 0 || r.dartsBestDartsBust     < lb.dtBustDarts))
                { lb.dtBustDarts     = r.dartsBestDartsBust;     lb.dtBustName     = nm; }
                if (r.dartsBestDartsNoBust   > 0 && (lb.dtNoBustDarts   < 0 || r.dartsBestDartsNoBust   < lb.dtNoBustDarts))
                { lb.dtNoBustDarts   = r.dartsBestDartsNoBust;   lb.dtNoBustName   = nm; }
            }

            hours.Sort((a, b) =>
            {
                int byMinutes = Mathf.FloorToInt(b.playtimeSeconds / 60f)
                    .CompareTo(Mathf.FloorToInt(a.playtimeSeconds / 60f));
                return byMinutes != 0 ? byMinutes : StringComparer.OrdinalIgnoreCase.Compare(a.name, b.name);
            });
            int hoursCount = Math.Min(hours.Count, HoursLeaderboardLimit);
            lb.hoursNames = new string[hoursCount];
            lb.hoursMinutes = new int[hoursCount];
            lb.hoursRanks = new int[hoursCount];
            for (int i = 0; i < hoursCount; i++)
            {
                lb.hoursNames[i] = string.IsNullOrEmpty(hours[i].name) ? "?" : hours[i].name;
                lb.hoursMinutes[i] = Mathf.FloorToInt(hours[i].playtimeSeconds / 60f);
                lb.hoursRanks[i] = i > 0 && lb.hoursMinutes[i] == lb.hoursMinutes[i - 1]
                    ? lb.hoursRanks[i - 1]
                    : i + 1;
            }

            lb.raceMmrTop10     = BuildMmrTop10(MmrCategory.LeagueRace);
            lb.dartsMmrTop10    = BuildMmrTop10(MmrCategory.DartsBust);
            lb.curlingMmrTop10  = BuildMmrTop10(MmrCategory.Curling);
            lb.skeeballMmrTop10 = BuildMmrTop10(MmrCategory.Skeeball9Ball);
            lb.parkourMmrTop10  = BuildMmrTop10(MmrCategory.Parkour);
            lb.parkourTimeTop10 = BuildParkourTimeTop10();
            lb.puckOffMmrTop10  = BuildMmrTop10(MmrCategory.PuckOff);
            return lb;
        }

        /// <summary>
        /// Server: push <paramref name="clientId"/> their own record (if any).
        /// Called from <see cref="OpenWorldNetworkSync.OnClientConnected_Server"/>
        /// so the joiner's HUD has its PB suffix immediately, not only after
        /// they finish another run.
        /// </summary>
        public static void SyncToClientOnConnect(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            // Always send the current leaderboard so the joiner's tooltip
            // shows the LEADER line even before they've earned any record
            // of their own.  Independent of the per-client record below.
            try { OpenWorldNetworkSync.SendLeaderboardToClient(clientId, ComputeLeaderboard()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: connect leaderboard send failed: " + ex.Message); }

            if (!TryResolveSteamId(clientId, out var steamId)) return;
            var rec = CreateClientRecord(steamId);
            if (rec == null) return;
            try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, rec); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: connect sync failed: " + ex.Message); }
        }

        private static bool TryResolveSteamId(ulong clientId, out string steamId)
        {
            return ResolveIdentity(clientId, out steamId, out _);
        }

        private static PlayerRecord CreateClientRecord(string steamId)
        {
            var source = TryGet(steamId);
            if (source == null) return null;

            var record = new PlayerRecord
            {
                steamId = source.steamId,
                name = source.name,
                timeTrialBestNormal = source.timeTrialBestNormal,
                timeTrialBestHard = source.timeTrialBestHard,
                skeeballHigh6 = source.skeeballHigh6,
                skeeballHigh9 = source.skeeballHigh9,
                skeeballHigh16 = source.skeeballHigh16,
                targetEasyMaxHits = source.targetEasyMaxHits,
                targetMaxHits = source.targetMaxHits,
                targetHardMaxHits = source.targetHardMaxHits,
                dartsBestHighScore = source.dartsBestHighScore,
                dartsBestDartsBust = source.dartsBestDartsBust,
                dartsBestDartsNoBust = source.dartsBestDartsNoBust,
                parkourBestTime = source.parkourBestTime,
                raceMmr = source.raceMmr,
                dartsMmr = source.dartsMmr,
                curlingMmr = source.curlingMmr,
                skeeballMmr = source.skeeballMmr,
                parkourMmr = source.parkourMmr,
                puckOffMmr = source.puckOffMmr,
                hasRaceMmr = source.hasRaceMmr,
                hasDartsMmr = source.hasDartsMmr,
                hasCurlingMmr = source.hasCurlingMmr,
                hasSkeeballMmr = source.hasSkeeballMmr,
                hasParkourMmr = source.hasParkourMmr,
                hasPuckOffMmr = source.hasPuckOffMmr,
                playtimeSeconds = source.playtimeSeconds
            };

            record.timeTrialNormalRank = RankFor(source.timeTrialBestNormal, source.timeTrialBestNormal > 0f, r => r.timeTrialBestNormal, true);
            record.timeTrialHardRank = RankFor(source.timeTrialBestHard, source.timeTrialBestHard > 0f, r => r.timeTrialBestHard, true);
            record.skeeball6Rank = RankFor(source.skeeballHigh6, source.skeeballHigh6 >= 0, r => r.skeeballHigh6, false);
            record.skeeball9Rank = RankFor(source.skeeballHigh9, source.skeeballHigh9 >= 0, r => r.skeeballHigh9, false);
            record.skeeball16Rank = RankFor(source.skeeballHigh16, source.skeeballHigh16 >= 0, r => r.skeeballHigh16, false);
            record.targetEasyRank = RankFor(source.targetEasyMaxHits, source.targetEasyMaxHits >= 0, r => r.targetEasyMaxHits, false);
            record.targetMediumRank = RankFor(source.targetMaxHits, source.targetMaxHits >= 0, r => r.targetMaxHits, false);
            record.targetHardRank = RankFor(source.targetHardMaxHits, source.targetHardMaxHits >= 0, r => r.targetHardMaxHits, false);
            record.dartsHighScoreRank = RankFor(source.dartsBestHighScore, source.dartsBestHighScore > 0, r => r.dartsBestHighScore, false);
            record.dartsBustRank = RankFor(source.dartsBestDartsBust, source.dartsBestDartsBust > 0, r => r.dartsBestDartsBust, true);
            record.dartsNoBustRank = RankFor(source.dartsBestDartsNoBust, source.dartsBestDartsNoBust > 0, r => r.dartsBestDartsNoBust, true);
            record.playtimeRank = PlaytimeRankFor(source.playtimeSeconds);
            return record;
        }

        private static int RankFor(float value, bool hasValue, Func<PlayerRecord, float> selector, bool lowerIsBetter)
        {
            if (!hasValue || selector == null) return 0;
            int rank = 1;
            foreach (var other in _byId.Values)
            {
                if (other == null) continue;
                float otherValue = selector(other);
                bool otherHasValue = lowerIsBetter ? otherValue > 0f : otherValue >= 0f;
                if (!otherHasValue) continue;
                if (lowerIsBetter ? otherValue < value : otherValue > value) rank++;
            }
            return rank;
        }

        private static int PlaytimeRankFor(float seconds)
        {
            int minutes = Mathf.FloorToInt(seconds / 60f);
            if (minutes <= 0) return 0;
            int rank = 1;
            foreach (var other in _byId.Values)
            {
                if (other == null) continue;
                int otherMinutes = Mathf.FloorToInt(other.playtimeSeconds / 60f);
                if (otherMinutes > minutes) rank++;
            }
            return rank;
        }

        public static void OnClientConnected(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            _playtimeSessions[clientId] = NewPlaytimeSession(Time.realtimeSinceStartup);
        }

        public static void OnClientDisconnected(ulong clientId)
        {
            if (!NetworkRoles.IsServer || !_playtimeSessions.TryGetValue(clientId, out var session)) return;
            AdvancePlaytime(clientId, session, Time.realtimeSinceStartup);
            if (CommitPlaytime(clientId, session, true, false)) Save();
            _playtimeSessions.Remove(clientId);
        }

        public static void RecordPlayerInput(ulong clientId)
        {
            if (!NetworkRoles.IsServer) return;
            var nm = NetworkManager.Singleton;
            if (nm == null) return;
            bool connected = false;
            foreach (ulong connectedId in nm.ConnectedClientsIds)
                if (connectedId == clientId) { connected = true; break; }
            if (!connected) return;
            EnsureLoaded();
            float now = Time.realtimeSinceStartup;
            if (!_playtimeSessions.TryGetValue(clientId, out var session))
            {
                session = NewPlaytimeSession(now);
                _playtimeSessions[clientId] = session;
            }
            RememberIdentity(clientId, session);
            if (session.LastInputSignalAt >= 0f && now - session.LastInputSignalAt < 0.5f) return;

            AdvancePlaytime(clientId, session, now);
            session.LastInputAt = now;
            session.LastInputSignalAt = now;
            if (session.LastAccountedAt < now) session.LastAccountedAt = now;
        }

        public static void Tick()
        {
            if (!NetworkRoles.IsServer) return;
            EnsureLoaded();
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            float now = Time.realtimeSinceStartup;
            var connected = nm.ConnectedClientsIds;
            for (int i = 0; i < connected.Count; i++)
            {
                ulong clientId = connected[i];
                if (!_playtimeSessions.TryGetValue(clientId, out var session))
                {
                    session = NewPlaytimeSession(now);
                    _playtimeSessions[clientId] = session;
                }
                AdvancePlaytime(clientId, session, now);
                CommitPlaytime(clientId, session, false, true);
            }

            var disconnected = new List<ulong>();
            foreach (var kv in _playtimeSessions)
            {
                bool stillConnected = false;
                for (int i = 0; i < connected.Count; i++)
                    if (connected[i] == kv.Key) { stillConnected = true; break; }
                if (stillConnected) continue;
                AdvancePlaytime(kv.Key, kv.Value, now);
                if (CommitPlaytime(kv.Key, kv.Value, true, false)) Save();
                disconnected.Add(kv.Key);
            }
            for (int i = 0; i < disconnected.Count; i++) _playtimeSessions.Remove(disconnected[i]);
        }

        private static PlaytimeSession NewPlaytimeSession(float now)
        {
            return new PlaytimeSession { LastAccountedAt = now, LastInputAt = now };
        }

        private static void AdvancePlaytime(ulong clientId, PlaytimeSession session, float now)
        {
            float activeUntil = Mathf.Min(now, session.LastInputAt + InactivityTimeoutSeconds);
            if (activeUntil > session.LastAccountedAt)
            {
                session.PendingSeconds += activeUntil - session.LastAccountedAt;
                session.LastAccountedAt = activeUntil;
            }
            CommitPlaytime(clientId, session, false, true);
        }

        private static bool CommitPlaytime(ulong clientId, PlaytimeSession session, bool force, bool sync)
        {
            if (session.PendingSeconds <= 0f) return false;
            if (string.IsNullOrEmpty(session.SteamId)) RememberIdentity(clientId, session);
            if (string.IsNullOrEmpty(session.SteamId)) return false;
            var existing = TryGet(session.SteamId);
            float previousSeconds = existing != null ? existing.playtimeSeconds : 0f;
            int previousMinute = Mathf.FloorToInt(previousSeconds / 60f);
            if (!force && Mathf.FloorToInt((previousSeconds + session.PendingSeconds) / 60f) <= previousMinute)
                return false;

            var rec = GetOrCreate(session.SteamId, session.PlayerName);
            rec.playtimeSeconds += session.PendingSeconds;
            session.PendingSeconds = 0f;
            bool minuteChanged = Mathf.FloorToInt(rec.playtimeSeconds / 60f) > previousMinute;
            Save();
            if (sync)
            {
                try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, CreateClientRecord(session.SteamId)); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: playtime record sync failed: " + ex.Message); }
                if (minuteChanged)
                {
                    try { OpenWorldNetworkSync.BroadcastLeaderboard(ComputeLeaderboard()); }
                    catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: playtime leaderboard broadcast failed: " + ex.Message); }
                    SyncOnlinePlayerRecords();
                }
            }
            return true;
        }

        private static void RememberIdentity(ulong clientId, PlaytimeSession session)
        {
            if (ResolveIdentity(clientId, out var steamId, out var name))
            {
                session.SteamId = steamId;
                if (!string.IsNullOrEmpty(name)) session.PlayerName = name;
            }
        }

        private static void SyncOnlinePlayerRecords()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;
            foreach (ulong clientId in nm.ConnectedClientsIds)
            {
                if (!TryResolveSteamId(clientId, out var steamId)) continue;
                var record = CreateClientRecord(steamId);
                if (record == null) continue;
                try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, record); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: standing refresh failed: " + ex.Message); }
            }
        }
    }

    /// <summary>
    /// Client-side cache of the current server-wide leaderboard (best player
    /// per metric).  Populated by the OWPMOD/Leaderboard CMM message; read
    /// by OWPUI's records tooltip and ActivityHud's idle suffix to show the
    /// "LEADER · Name X" line.
    /// </summary>
    public static class ClientLeaderboard
    {
        private static LeaderboardSnapshot _snap = new LeaderboardSnapshot();
        public static LeaderboardSnapshot Snapshot => _snap;

        /// <summary>Raised whenever a new snapshot is applied or cleared.</summary>
        public static event Action OnChanged;

        public static void ApplyFromWire(string json)
        {
            if (string.IsNullOrEmpty(json)) { _snap = new LeaderboardSnapshot(); OnChanged?.Invoke(); return; }
            try
            {
                var parsed = JsonUtility.FromJson<LeaderboardSnapshot>(json);
                if (parsed != null) { _snap = parsed; OnChanged?.Invoke(); }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ClientLeaderboard: decode failed: " + ex.Message);
            }
        }

        public static void Clear() { _snap = new LeaderboardSnapshot(); OnChanged?.Invoke(); }
    }

    /// <summary>
    /// Client-side cache of the local player's own record, populated by the
    /// OWPMOD/PlayerRecord CMM message.  Read by ActivityHud to append a "PB
    /// X" suffix to the idle area label.
    /// </summary>
    public static class ClientPlayerRecords
    {
        private static PlayerRecord _mine;
        public static PlayerRecord MyRecord => _mine;

        /// <summary>Replace the cached record with the wire-decoded copy.</summary>
        public static void ApplyFromWire(string json)
        {
            if (string.IsNullOrEmpty(json)) { _mine = null; return; }
            try
            {
                var parsed = JsonUtility.FromJson<PlayerRecord>(json);
                if (parsed != null) _mine = parsed;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ClientPlayerRecords: decode failed: " + ex.Message);
            }
        }

        public static void Clear() => _mine = null;

        // ── HUD formatting ───────────────────────────────────────────

        /// <summary>
        /// Given the idle area label (output of AreaRegistry.FormatAreaName,
        /// e.g. "TIME TRIAL", "SKEEBALL", "TARGET PRACTICE", "DARTS"),
        /// return the " · PB X" suffix to append, or "" if no record fits
        /// (unknown area, or no PB stored yet).
        /// </summary>
        public static string SuffixForArea(string areaName)
        {
            if (_mine == null || string.IsNullOrEmpty(areaName)) return "";

            // Substring matching: the actual AreaIndicator child names ("TIME
            // TRIAL", "SKEEBALL", "TARGET PRACTICE", "DARTS"/"DART BOARD",
            // etc.) come from the AreaIndicators FBX and the artist may
            // tweak them.  Contains-style lookups stay robust across small
            // renames.  Check TIME TRIAL before TRIAL-less matches just in
            // case ordering matters; case-insensitive throughout.
            string upper = areaName.ToUpperInvariant();

            if (upper.Contains("TIME TRIAL"))
            {
                float best = -1f;
                if (_mine.timeTrialBestNormal > 0f) best = _mine.timeTrialBestNormal;
                if (_mine.timeTrialBestHard   > 0f && (best < 0f || _mine.timeTrialBestHard < best))
                    best = _mine.timeTrialBestHard;
                if (best <= 0f) return "";
                return " · PB " + FormatTime(best);
            }
            if (upper.Contains("SKEEBALL"))
            {
                // PB is the best across all three ball-count modes
                // since the player's looking at the SKEEBALL lobby
                // header, not a specific mode card.
                int best = -1;
                if (_mine.skeeballHigh6  > best) best = _mine.skeeballHigh6;
                if (_mine.skeeballHigh9  > best) best = _mine.skeeballHigh9;
                if (_mine.skeeballHigh16 > best) best = _mine.skeeballHigh16;
                if (best <= 0) return "";
                return " · PB " + best;
            }
            if (upper.Contains("TARGET"))
            {
                int best = -1;
                if (_mine.targetEasyMaxHits > best) best = _mine.targetEasyMaxHits;
                if (_mine.targetMaxHits     > best) best = _mine.targetMaxHits;
                if (_mine.targetHardMaxHits > best) best = _mine.targetHardMaxHits;
                if (best <= 0) return "";
                return " · PB " + best;
            }
            if (upper.Contains("DART"))
            {
                // Fewest darts across the two checkout modes (lower is
                // better) + the High Score best (higher is better).
                int bestDarts = -1;
                if (_mine.dartsBestDartsBust      > 0) bestDarts = _mine.dartsBestDartsBust;
                if (_mine.dartsBestDartsNoBust    > 0 && (bestDarts < 0 || _mine.dartsBestDartsNoBust < bestDarts))
                    bestDarts = _mine.dartsBestDartsNoBust;
                string s = "";
                if (bestDarts > 0) s += " · PB " + bestDarts + " darts";
                if (_mine.dartsBestHighScore > 0) s += " · HI " + _mine.dartsBestHighScore;
                return s;
            }
            return "";
        }

        // MM:SS for >= 60s, else "S.s" with a single decimal so a sub-minute
        // PB doesn't display as "00:42" (loses the fractional part).
        private static string FormatTime(float seconds)
        {
            if (seconds >= 60f)
            {
                int total = Mathf.FloorToInt(seconds);
                int mm = total / 60;
                int ss = total % 60;
                return mm + ":" + ss.ToString("D2");
            }
            return seconds.ToString("0.0") + "s";
        }
    }
}
