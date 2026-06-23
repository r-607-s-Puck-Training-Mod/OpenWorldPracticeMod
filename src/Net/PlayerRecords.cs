using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MyPuckMod.Net
{
    [Serializable]
    public class LeaderboardSnapshot
    {
        // One name + one value per metric.  Flat layout (no nested objects)
        // because Unity's JsonUtility is unreliable with nested serializable
        // types — keeping every field a primitive sidesteps the ToJson
        // wrapper bug we hit earlier on PlayerRecordsFile.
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
    }

    [Serializable]
    public class PlayerRecord
    {
        public string steamId;
        public string name;

        // TimeTrial — best (lowest) finish time in seconds, per mode.
        // -1f sentinels mean "no record yet".  Lower is better.
        public float timeTrialBestNormal = -1f;
        public float timeTrialBestHard   = -1f;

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
    }

    [Serializable]
    public class PlayerRecordsFile
    {
        public List<PlayerRecord> records = new List<PlayerRecord>();
    }

    /// <summary>
    /// Server-side persistent store of per-player activity records (PBs +
    /// high scores) keyed by Steam ID.  Mirrors the MOTD mod's server-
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

        private static Action<Dictionary<string, object>> _onPlayerBodySpawned;
        private static bool _hooked;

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
            try { EventManager.AddEventListener("Event_Everyone_OnPlayerBodySpawned", _onPlayerBodySpawned); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords.Initialize: AddEventListener failed: " + ex.Message); }
            _hooked = true;
        }

        public static void Shutdown()
        {
            if (!_hooked) return;
            try { EventManager.RemoveEventListener("Event_Everyone_OnPlayerBodySpawned", _onPlayerBodySpawned); }
            catch { }
            _hooked = false;
        }

        private static void OnPlayerBodySpawned(Dictionary<string, object> msg)
        {
            try
            {
                if (!NetworkRoles.IsServer) return;
                if (msg == null || !msg.ContainsKey("playerBody")) return;
                var body = msg["playerBody"] as PlayerBody;
                if (body == null) return;

                // Use body.Player directly instead of routing through
                // PlayerManager.GetPlayerByClientId — that lookup was the
                // exact race we're hooking this event to dodge.  body.Player
                // is set by PlayerBody.OnNetworkSpawn BEFORE this event
                // fires (same guarantee PerPlayerConfigManager relies on).
                var player = body.Player;
                if (player == null) return;
                if (player.IsReplay != null && player.IsReplay.Value) return;
                if (player.SteamId == null) return;
                string steamId = player.SteamId.Value.ToString();
                if (string.IsNullOrEmpty(steamId)) return;
                ulong clientId = body.OwnerClientId;

                EnsureLoaded();

                // Always push the leaderboard — a joiner with no record of
                // their own still needs to see the LEADER line.
                try { OpenWorldNetworkSync.SendLeaderboardToClient(clientId, ComputeLeaderboard()); }
                catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: body-spawn leaderboard send failed: " + ex.Message); }

                // Push their own record by steamId lookup — bypasses
                // PlayerManager entirely so this works on the host's first
                // body-spawn even if the Player→PlayerManager registration
                // is still in flight.  Name refresh is deferred to the
                // next GetOrCreate call (i.e. their next PB save).
                var rec = TryGet(steamId);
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

        // Resolve (clientId → steamId + name) without crashing if the player
        // has dropped between the activity finishing and the update call.
        private static bool ResolveIdentity(ulong clientId, out string steamId, out string name)
        {
            steamId = null; name = null;
            try
            {
                var pm = MonoBehaviourSingleton<PlayerManager>.Instance;
                var p = pm?.GetPlayerByClientId(clientId);
                if (p == null) return false;
                if (p.SteamId == null) return false;
                steamId = p.SteamId.Value.ToString();
                if (string.IsNullOrEmpty(steamId)) return false;
                name = p.Username != null ? p.Username.Value.ToString() : null;
                return true;
            }
            catch { return false; }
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

        // ── Update entry points ───────────────────────────────────────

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
            if (improved) PersistAndSync(clientId, rec);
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
            if (improved) PersistAndSync(clientId, rec);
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
            if (improved) PersistAndSync(clientId, rec);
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
            if (improved) PersistAndSync(clientId, rec);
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
                PersistAndSync(clientId, rec);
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
        // own record so HUD PB suffixes update live.  Shared by the admin
        // reset / remove paths.
        private static void PersistAndBroadcastAll()
        {
            Save();
            try { OpenWorldNetworkSync.BroadcastLeaderboard(ComputeLeaderboard()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: leaderboard broadcast failed: " + ex.Message); }
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null)
                    foreach (var cid in nm.ConnectedClientsIds)
                        SyncToClientOnConnect(cid);
            }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: client re-sync failed: " + ex.Message); }
        }

        private static void PersistAndSync(ulong clientId, PlayerRecord rec)
        {
            Save();
            try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, rec); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: client sync failed: " + ex.Message); }
            // Any per-player improvement may also be a new global best —
            // recompute and broadcast so every connected client's tooltip
            // shows the updated LEADER line.
            try { OpenWorldNetworkSync.BroadcastLeaderboard(ComputeLeaderboard()); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: leaderboard broadcast failed: " + ex.Message); }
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
            foreach (var kv in _byId)
            {
                var r = kv.Value;
                if (r == null) continue;
                string nm = string.IsNullOrEmpty(r.name) ? "?" : r.name;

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

            var rec = TryGetForClient(clientId);
            if (rec == null) return;
            try { OpenWorldNetworkSync.SendPlayerRecordToClient(clientId, rec); }
            catch (Exception ex) { Debug.LogWarning("[OWP] PlayerRecords: connect sync failed: " + ex.Message); }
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

        public static void ApplyFromWire(string json)
        {
            if (string.IsNullOrEmpty(json)) { _snap = new LeaderboardSnapshot(); return; }
            try
            {
                var parsed = JsonUtility.FromJson<LeaderboardSnapshot>(json);
                if (parsed != null) _snap = parsed;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[OWP] ClientLeaderboard: decode failed: " + ex.Message);
            }
        }

        public static void Clear() => _snap = new LeaderboardSnapshot();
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
