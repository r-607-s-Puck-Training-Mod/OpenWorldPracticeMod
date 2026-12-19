// OWPKeybinds.cs — keybind manager for the Open World Practice Mod.
// Ported from MaxPractice (chord capture + JSON config + display).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod.UI
{
    /// <summary>
    /// One user-saved Custom config: a full <see cref="PresetValues"/>
    /// bundle stored under a player-chosen name.  Persisted in
    /// <see cref="OWPKeybindConfig.SavedCustomConfigs"/> so saved configs
    /// survive a restart; LOADing a slot copies its values into the live
    /// <see cref="OWPKeybindConfig.CustomValues"/>.  [Serializable] so
    /// JsonUtility can round-trip it as a list element (nested PresetValues
    /// serialises fine as a public field).
    /// </summary>
    [Serializable]
    public sealed class NamedCustomConfig
    {
        public string Name;
        public PresetValues Values;
    }

    [Serializable]
    public class OWPKeybindConfig
    {
        // "command:keyspec" entries, e.g. "/owp_spawn:Mouse2", "/owp_fpfwd:G".
        public List<string> commandBinds = new List<string>();

        // When true, /owp_spawn drops the puck right over the stick (carrying
        // player velocity) — MaxPractice-style.  When false (default), the
        // legacy "2.1m in front, ice-raycast" behaviour is used.
        public bool SpawnPuckOverStick = false;

        // Per-player config preset.  Vanilla = base game, no overrides.
        // Persisted locally so the preference survives a restart, but the
        // server is authoritative — /owp_config sends the value and on every
        // puck / body / stick spawn the server applies the preset's values to
        // that player's avatar.  Remote clients see the resulting puck scale
        // via OWPMOD/ConfigPreset so each puck renders at the owner's chosen
        // size.  JsonUtility silently drops the old PuckScale field on load
        // from pre-preset configs — anyone with a non-default size pre-rename
        // re-picks via the dropdown.
        public ConfigPreset Preset = ConfigPreset.Vanilla;

        // User-defined preset values, active when Preset == Custom.  Pushed
        // to the server via OWPMOD/CustomConfig.  Seeded from Ponce on first
        // use via OWPKeybindManager.GetOrCreateCustomValues.
        //
        // [NonSerialized] + a flat string mirror (CustomValuesText below):
        // Unity's JsonUtility does NOT serialise a nested PresetValues field —
        // it silently DROPS it from the output entirely (verified in-game: a
        // Custom config with a non-null CustomValues still wrote no
        // "CustomValues" key).  The old comment here assumed it round-tripped
        // as {all-zeros}; it never did, so Custom values never actually
        // persisted.  We keep this as the in-memory model only and persist it
        // through PresetValuesText (see SaveConfig / LoadConfig).
        [NonSerialized] public PresetValues CustomValues;

        // Named, user-saved Custom presets ("SAVE CURRENT AS").  Same story:
        // JsonUtility won't serialise a List<NamedCustomConfig> (custom element
        // type), so this is the in-memory model and the flat SavedConfigNames /
        // SavedConfigValues lists below are what actually persist.
        [NonSerialized] public List<NamedCustomConfig> SavedCustomConfigs = new List<NamedCustomConfig>();

        // ── Flat string mirrors that JsonUtility CAN persist ─────────────
        // JsonUtility reliably serialises string + List<string> but drops
        // nested custom-class fields.  SaveConfig encodes CustomValues /
        // SavedCustomConfigs into these via PresetValuesText before writing;
        // LoadConfig decodes them back.  CustomValuesText is empty when the
        // player has never authored Custom values.  Saved slots use two
        // index-matched List<string> (name + encoded preset) rather than one
        // list with an in-band separator — keeps any fragile char out of the
        // JSON string values entirely.
        public string CustomValuesText;
        public List<string> SavedConfigNames  = new List<string>();
        public List<string> SavedConfigValues = new List<string>();

        // ── Custom minimap (open-world reskin of UIMinimap) ──────────────
        // Minimap parameters used to live here as tunable fields backed by
        // the /owp_map_* chat commands.  Those are gone — the anchor /
        // size / chip dimensions are now hardcoded as constants in
        // MinimapToggle (ANCHOR_X / ANCHOR_Z / SIZE_X / SIZE_Z /
        // PUCK_CHIP_SCALE / PLAYER_CHIP_SCALE).  The fields below stay on
        // the serialised model purely so JsonUtility can round-trip older
        // saved configs without losing the rest of the file's contents.
        // Nothing in the runtime reads them.
        public float MinimapCenterX;
        public float MinimapCenterZ;
        public float MinimapSizeX;
        public float MinimapSizeZ;
        public float MinimapAnchorX;
        public float MinimapAnchorZ;
        public float MinimapPuckChipPx;
        public float MinimapPlayerChipScale;
        // Even-older legacy field — pre-puck/player split.  Same story:
        // The serialiser still reads + writes it, but no code path reads
        // it any more — safe to drop in a later cleanup pass.
        public float MinimapChipScale = 0.2f;

        // Toggles the POI overlay (THEATRE / SPAWN / JUMP / etc. labels) on
        // top of the minimap.  Minimap fill opacity isn't here — that rides
        // the vanilla "Minimap Background Opacity" slider (Settings → Game);
        // lowering it reveals just the outline beneath.
        public bool ShowPoiOverlay = true;

        // Independent minimap zoom: a multiplier composed ON TOP of the base
        // game's Minimap Scale (SettingsManager.MinimapScale, Settings → Game).
        // 1 = exactly the base-game size; MinimapToggle.ApplyMinimapScale writes
        // (baseScale × this) onto the "Minimap" element, so the two sliders stay
        // independent and both keep working.  JsonUtility persists a plain float.
        public float MinimapScale = 1f;

        // Master volume for the showcase video (theatre screen + working
        // speakers).  Multiplied into each AudioSource's per-source baseline
        // (TheatreVideoScreen / WorkingSpeakerAudio AUDIO_VOLUME constants),
        // so 0 mutes and 1 reproduces the vintage authored balance.
        public float ShowcaseVolume = 1f;

        // ── Open-world day/night lighting (client-side / visual) ─────────
        // Where the cycle gets its time: Server (host clock, broadcast over
        // CMM so the whole lobby matches), Local (this machine's clock),
        // Manual (pinned to ManualHour via the F1 slider), or Cycle24 (an
        // accelerated full day/night every 24 real minutes).  Server/Local
        // track the real clock 1:1.  JsonUtility serialises enums/floats fine,
        // so pre-existing configs load and default in.  Read by DayNightCycle.
        // Defaults to Local (this machine's clock) so the sky matches the
        // player's own time of day out of the box.
        public DayNightSource LightingSource = DayNightSource.Local;
        // Manual time of day in hours [0,24): 0 = midnight, 12 = noon.  Only
        // used when LightingSource == Manual.
        public float ManualHour = 12f;

        // When true, player bodies cast a shadow from the sun/moon in the open
        // world (your own body stays hidden in first person — only the shadow
        // shows).  Off restores the base-game look (no body shadow).  Client-
        // side only; applied/reverted by DayNightCycle.
        public bool BodyShadows = true;

        // ── Open-world snow weather (client-side / visual) ───────────────
        // When true, a snowfall particle system follows the local player around
        // the open world (see SnowEffect).  On by default (light 25% fall); a
        // player can turn it off in settings and that choice persists.
        // Client-side only; applied/reverted live by SnowEffect.  JsonUtility
        // persists the bool, so a config that already saved a choice keeps it.
        public bool SnowEnabled = true;
        // Snow density [0,1]: scales the emission rate from a few stray flakes
        // (0) to a thick blizzard (1).  Only meaningful while SnowEnabled.
        // Defaults to a light 25%.  JsonUtility persists a plain float.
        public float SnowIntensity = 0.25f;

        // ── Free blade (client-side / input) ─────────────────────────────
        // When true, the local player's stick blade-angle clamp is widened from
        // the vanilla ±4 steps (±50°) to the full sbyte range, letting the blade
        // angle freely for toe-drag / deking practice.  Off by default; per-
        // player and client-side (see FreeBlade), applied only while the mod is
        // active.  JsonUtility persists the plain bool.
        public bool FreeBlade = false;
    }

    /// <summary>
    /// Flat text codec for <see cref="PresetValues"/>.  Unity's JsonUtility
    /// silently refuses to serialise a nested PresetValues field, so the
    /// keybind config persists Custom values as a string produced here
    /// instead.  Format is "field=value;field=value;…" over every public
    /// instance field (float / bool / int) — order-independent (decoded by
    /// name) and culture-invariant, so adding fields later stays backward
    /// compatible (unknown names are skipped, missing names keep defaults).
    /// </summary>
    internal static class PresetValuesText
    {
        private const char PairSep   = ';';
        private const char KeyValSep = '=';

        public static string Serialize(PresetValues v)
        {
            if (v == null) return "";
            var sb = new StringBuilder();
            foreach (var f in typeof(PresetValues).GetFields(
                         BindingFlags.Public | BindingFlags.Instance))
            {
                if (sb.Length > 0) sb.Append(PairSep);
                sb.Append(f.Name).Append(KeyValSep);
                object val = f.GetValue(v);
                if (val is float fl)     sb.Append(fl.ToString("R", CultureInfo.InvariantCulture));
                else if (val is bool b)  sb.Append(b ? '1' : '0');
                else if (val is int i)   sb.Append(i.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static PresetValues Deserialize(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var v = new PresetValues();
            var map = new Dictionary<string, FieldInfo>();
            foreach (var f in typeof(PresetValues).GetFields(
                         BindingFlags.Public | BindingFlags.Instance))
                map[f.Name] = f;

            foreach (var pair in s.Split(PairSep))
            {
                int eq = pair.IndexOf(KeyValSep);
                if (eq <= 0) continue;
                string name = pair.Substring(0, eq);
                string raw  = pair.Substring(eq + 1);
                if (!map.TryGetValue(name, out var f)) continue;
                try
                {
                    if (f.FieldType == typeof(float))
                        f.SetValue(v, float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
                    else if (f.FieldType == typeof(bool))
                        f.SetValue(v, raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (f.FieldType == typeof(int))
                        f.SetValue(v, int.Parse(raw, CultureInfo.InvariantCulture));
                }
                catch { /* skip a malformed field, keep the rest */ }
            }
            // Anything that round-trips through here is real authored data, so
            // flag it — GetOrCreateCustomValues won't mistake it for a default.
            v.Initialized = true;
            return v;
        }
    }

    public static class OWPKeybindManager
    {
        public static OWPKeybindConfig Config { get; private set; } = new OWPKeybindConfig();

        // League Races 2-4 are run on Vanilla physics.  While a race is live
        // the server tells each racer to force Vanilla locally; the player's
        // own choice is remembered here and is what gets written to disk, so
        // a crash mid-race never persists the forced preset.
        private static bool _leagueRacePresetOverrideActive;
        private static ConfigPreset _leagueRaceOriginalPreset;

        public static bool LeagueRacePresetOverrideActive => _leagueRacePresetOverrideActive;

        public static void SetLeagueRacePresetOverride(bool active)
        {
            if (active)
            {
                if (!_leagueRacePresetOverrideActive)
                {
                    LoadConfig();
                    _leagueRaceOriginalPreset = Config.Preset;
                    _leagueRacePresetOverrideActive = true;
                }
                Config.Preset = ConfigPreset.Vanilla;
            }
            else
            {
                if (!_leagueRacePresetOverrideActive) return;
                _leagueRacePresetOverrideActive = false;
                LoadConfig();
                Config.Preset = _leagueRaceOriginalPreset;
            }
            OWPUI.Instance?.RefreshPresetSettings();
        }

        /// <summary>
        /// Lazily-seed and return the user's Custom preset values.  Seeded
        /// from Ponce on first call (gives the user a known-good starting
        /// point — better than zeros).  Caller may mutate the returned
        /// object directly; subsequent calls return the same instance.
        ///
        /// Sentinel: <see cref="PresetValues.Initialized"/>.  ConfigPresets.Clone
        /// sets it true, so any properly-seeded bundle round-trips as
        /// Initialized = true through JsonUtility.  A JsonUtility-default
        /// instance (CustomValues serialised null → reloaded as a non-null
        /// PresetValues with every field zero) has Initialized = false and
        /// triggers a reseed.  Robust against any user value choice — the
        /// old PuckMass &lt;= 0 sentinel wiped real edits the moment the
        /// user dragged PuckMass down to 0 (the slider's min).
        ///
        /// Migration: configs saved before the Initialized field was added
        /// will deserialise with Initialized = false but otherwise-valid
        /// data.  Detect that case (any obviously-non-default field present)
        /// and promote in place rather than wiping the user's edits.
        /// </summary>
        public static PresetValues GetOrCreateCustomValues()
        {
            if (Config.CustomValues == null)
            {
                Config.CustomValues = ConfigPresets.Clone(ConfigPresets.Ponce);
                return Config.CustomValues;
            }
            if (!Config.CustomValues.Initialized)
            {
                // Heuristic for migration vs. fresh JsonUtility-default:
                // if any of these structurally-required fields is non-zero
                // we have real user data — promote the flag in place.
                // Otherwise it's an all-zero default and we reseed.
                var cv = Config.CustomValues;
                bool hasRealData = cv.PuckMass > 0f
                                || cv.PuckScale > 0f
                                || cv.PuckMaxSpeed > 0f
                                || cv.StickMass > 0f
                                || cv.MaxForwardsSpeed > 0f;
                if (hasRealData)
                    cv.Initialized = true;
                else
                    Config.CustomValues = ConfigPresets.Clone(ConfigPresets.Ponce);
            }
            return Config.CustomValues;
        }

        // ── Named Custom save slots ────────────────────────────────────

        /// <summary>The user's saved Custom-config slots (never null).</summary>
        public static List<NamedCustomConfig> SavedCustomConfigs
            => Config.SavedCustomConfigs ?? (Config.SavedCustomConfigs = new List<NamedCustomConfig>());

        /// <summary>
        /// Save a deep copy of the current live Custom values under
        /// <paramref name="name"/>.  Overwrites an existing slot with the
        /// same name (case-insensitive); otherwise appends.  No-op on a
        /// blank name.  Persists to disk immediately.
        /// </summary>
        public static void SaveCurrentCustomAs(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            var snapshot = ConfigPresets.Clone(GetOrCreateCustomValues());
            var list = SavedCustomConfigs;
            var existing = list.Find(s => s != null
                && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) existing.Values = snapshot;
            else                  list.Add(new NamedCustomConfig { Name = name, Values = snapshot });
            SaveConfig();
        }

        /// <summary>Delete the saved slot named <paramref name="name"/> (case-insensitive).</summary>
        public static void DeleteSavedCustom(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            string trimmed = name.Trim();
            SavedCustomConfigs.RemoveAll(s => s == null
                || string.Equals(s.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            SaveConfig();
        }

        /// <summary>
        /// Replace the live Custom values with a deep copy of
        /// <paramref name="src"/> and persist.  Used by both built-in
        /// starters and saved-slot LOAD.  Caller is responsible for pushing
        /// the result to the server and refreshing the UI.  Returns the new
        /// live bundle (a fresh clone, so mutating it later won't disturb
        /// the saved slot it came from).
        /// </summary>
        public static PresetValues LoadCustomValues(PresetValues src)
        {
            if (src == null) return GetOrCreateCustomValues();
            Config.CustomValues = ConfigPresets.Clone(src);
            SaveConfig();
            return Config.CustomValues;
        }

        private static string GameDir        => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static string ConfigDir      => Path.Combine(GameDir, "config");
        private static string ModHubDir      => Path.Combine(ConfigDir, "ModHub");
        private static string OWPConfigDir   => Path.Combine(ModHubDir, "OpenWorldPractice");
        private static string BindsPath      => Path.Combine(OWPConfigDir, "OpenWorldPractice.Keybinds.json");

        private static readonly Dictionary<KeyChord, string> _chordToCommand = new Dictionary<KeyChord, string>();

        public struct KeyChord : IEquatable<KeyChord>
        {
            public KeyCode[] Keys;
            public bool Ctrl, Shift, Alt;

            public override int GetHashCode()
            {
                int h = (Ctrl ? 1 : 0) ^ (Shift ? 2 : 0) ^ (Alt ? 4 : 0);
                if (Keys != null)
                    for (int i = 0; i < Keys.Length; i++) h = (h * 397) ^ (int)Keys[i];
                return h;
            }

            public bool Equals(KeyChord other)
            {
                if (Ctrl != other.Ctrl || Shift != other.Shift || Alt != other.Alt) return false;
                if (Keys == null && other.Keys == null) return true;
                if (Keys == null || other.Keys == null) return false;
                if (Keys.Length != other.Keys.Length) return false;
                for (int i = 0; i < Keys.Length; i++) if (Keys[i] != other.Keys[i]) return false;
                return true;
            }

            public override bool Equals(object obj) => obj is KeyChord kc && Equals(kc);
        }

        public static void Initialize()
        {
            EnsureConfigs();
            LoadConfig();
            RebuildLookups();
        }

        public static List<string> DefaultBinds()
        {
            // Match the original mod's hotkeys as close as possible.
            // Commands without a default in this list are still bindable from
            // the COMMANDS tab — they just start unbound.
            return new List<string>
            {
                "/owp_spawn:Mouse2",       // MMB → spawn puck in front
                "/owp_fpfwd:G",            // ground pass forward
                "/owp_fpback:F",           // ground pass back
                "/owp_apfwd:C",            // high pass forward
                "/owp_apback:X",           // high pass back
                "/owp_lift:Z",             // lift puck
                "/owp_rhit:R",             // random hit
                "/owp_setspawn:Ctrl+Tab",
                "/owp_tpspawn:Ctrl+CapsLock",
            };
        }

        private static void EnsureConfigs()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                Directory.CreateDirectory(ModHubDir);
                Directory.CreateDirectory(OWPConfigDir);

                if (!File.Exists(BindsPath))
                {
                    var c = new OWPKeybindConfig { commandBinds = DefaultBinds() };
                    AtomicWrite(BindsPath, JsonUtility.ToJson(c, true));
                    Debug.Log("[OWP] Created default keybind config: " + BindsPath);
                }
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        public static void LoadConfig()
        {
            try
            {
                if (File.Exists(BindsPath))
                    Config = JsonUtility.FromJson<OWPKeybindConfig>(File.ReadAllText(BindsPath)) ?? new OWPKeybindConfig();
                if (Config == null) Config = new OWPKeybindConfig();
                if (Config.commandBinds == null) Config.commandBinds = new List<string>();
                if (Config.SavedConfigNames == null)  Config.SavedConfigNames  = new List<string>();
                if (Config.SavedConfigValues == null) Config.SavedConfigValues = new List<string>();

                // Decode the flat string mirrors back into the in-memory model.
                // JsonUtility populated the *Text fields (string / List<string>),
                // never the nested CustomValues / SavedCustomConfigs, so rebuild
                // those from the text here.
                Config.CustomValues = string.IsNullOrEmpty(Config.CustomValuesText)
                    ? null
                    : PresetValuesText.Deserialize(Config.CustomValuesText);

                Config.SavedCustomConfigs = new List<NamedCustomConfig>();
                int slotCount = Math.Min(Config.SavedConfigNames.Count, Config.SavedConfigValues.Count);
                for (int i = 0; i < slotCount; i++)
                {
                    string slotName = Config.SavedConfigNames[i];
                    if (string.IsNullOrEmpty(slotName)) continue;
                    var slotVals = PresetValuesText.Deserialize(Config.SavedConfigValues[i]);
                    if (slotVals == null) continue;
                    Config.SavedCustomConfigs.Add(new NamedCustomConfig { Name = slotName, Values = slotVals });
                }

                // Push the persisted volume into the theatre's static master
                // gain so any already-attached AudioSources pick it up.  New
                // attaches read MasterVolume during Setup, so this also covers
                // the first-attach path when LoadConfig runs before OWP spawn.
                if (_leagueRacePresetOverrideActive)
                    Config.Preset = ConfigPreset.Vanilla;

                TheatreVideoScreen.MasterVolume = Mathf.Clamp01(Config.ShowcaseVolume);
            }
            catch (Exception e)
            {
                Debug.LogError("[OWP] Failed to load keybind config: " + e);
                Config = new OWPKeybindConfig();
            }
        }

        public static void SaveConfig()
        {
            try
            {
                // Persist the player's own preset, never the race-forced Vanilla.
                if (_leagueRacePresetOverrideActive)
                    Config.Preset = _leagueRaceOriginalPreset;

                // Seed the live Custom bundle when the player is on Custom so
                // their selection always persists with real values (not empty).
                if (Config.Preset == ConfigPreset.Custom && Config.CustomValues == null)
                    Config.CustomValues = ConfigPresets.Clone(ConfigPresets.Ponce);

                // JsonUtility silently drops the nested PresetValues / list
                // fields, so mirror them into the flat string fields it CAN
                // serialise.  These mirrors are the authoritative on-disk copy;
                // LoadConfig decodes them straight back.
                Config.CustomValuesText = Config.CustomValues != null
                    ? PresetValuesText.Serialize(Config.CustomValues)
                    : "";

                if (Config.SavedConfigNames == null)  Config.SavedConfigNames  = new List<string>();
                if (Config.SavedConfigValues == null) Config.SavedConfigValues = new List<string>();
                Config.SavedConfigNames.Clear();
                Config.SavedConfigValues.Clear();
                if (Config.SavedCustomConfigs != null)
                {
                    foreach (var slot in Config.SavedCustomConfigs)
                    {
                        if (slot == null || string.IsNullOrEmpty(slot.Name)) continue;
                        Config.SavedConfigNames.Add(slot.Name);
                        Config.SavedConfigValues.Add(PresetValuesText.Serialize(slot.Values));
                    }
                }

                Directory.CreateDirectory(OWPConfigDir);
                AtomicWrite(BindsPath, JsonUtility.ToJson(Config, true));
                RebuildLookups();
            }
            catch (Exception e) { Debug.LogException(e); }
            finally
            {
                if (_leagueRacePresetOverrideActive && Config != null)
                    Config.Preset = ConfigPreset.Vanilla;
            }
        }

        private static void AtomicWrite(string path, string content)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);

            // File.Replace / File.Move can throw a transient IOException on
            // Windows when an antivirus scanner or the search indexer briefly
            // holds a handle to the target file.  Swallowing that (as the
            // SaveConfig catch did) silently drops the user's change, so the
            // setting "resets" on the next launch.  Retry a few times to clear
            // the transient lock; if it still won't swap, fall back to a direct
            // in-place write so the value is persisted rather than lost.
            const int attempts = 3;
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null);
                    else File.Move(tmp, path);
                    return;
                }
                catch (IOException) when (i < attempts - 1)
                {
                    System.Threading.Thread.Sleep(30);
                }
            }

            // Last resort: non-atomic overwrite, then clean up the temp file.
            File.WriteAllText(path, content);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }

        public static void RebuildLookups()
        {
            _chordToCommand.Clear();
            foreach (var entry in Config.commandBinds)
            {
                if (!ParseCommandEntry(entry, out string cmd, out string keySpec)) continue;
                if (TryParseChord(keySpec, out KeyChord kc))
                    _chordToCommand[kc] = cmd;
            }
        }

        public static Dictionary<KeyChord, string> GetBindings() => _chordToCommand;

        public static bool ParseCommandEntry(string raw, out string command, out string keySpec)
        {
            command = null; keySpec = null;
            if (string.IsNullOrEmpty(raw)) return false;
            int colonIdx = raw.LastIndexOf(':');
            if (colonIdx < 1) return false;
            command = raw.Substring(0, colonIdx).Trim();
            keySpec = raw.Substring(colonIdx + 1).Trim();
            return !string.IsNullOrEmpty(command) && !string.IsNullOrEmpty(keySpec);
        }

        public static bool TryParseChord(string spec, out KeyChord kc)
        {
            kc = default;
            if (string.IsNullOrEmpty(spec)) return false;

            spec = spec.Trim();
            bool ctrl = false, shift = false, alt = false;
            var keys = new List<KeyCode>();

            var tokens = spec.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i].Trim();
                string up = token.ToUpperInvariant();

                if (up == "CTRL" || up == "CONTROL" || up == "CTL") { ctrl = true; continue; }
                if (up == "SHIFT") { shift = true; continue; }
                if (up == "ALT" || up == "OPTION" || up == "OPT") { alt = true; continue; }

                if (TryParseKeyCode(token, out var parsed))
                    keys.Add(parsed);
            }

            if (keys.Count == 0 && (ctrl || shift || alt))
            {
                kc = new KeyChord { Keys = Array.Empty<KeyCode>(), Ctrl = ctrl, Shift = shift, Alt = alt };
                return true;
            }

            if (keys.Count == 0) return false;

            keys.Sort((a, b) => a.CompareTo(b));
            kc = new KeyChord { Keys = keys.ToArray(), Ctrl = ctrl, Shift = shift, Alt = alt };
            return true;
        }

        public static bool IsModifierKey(KeyCode k)
        {
            return k == KeyCode.LeftShift || k == KeyCode.RightShift ||
                   k == KeyCode.LeftControl || k == KeyCode.RightControl ||
                   k == KeyCode.LeftAlt || k == KeyCode.RightAlt;
        }

        public static bool IsAllowedKey(KeyCode k)
        {
            if (k >= KeyCode.A && k <= KeyCode.Z) return true;
            if (k >= KeyCode.Alpha0 && k <= KeyCode.Alpha9) return true;
            if (k >= KeyCode.F1 && k <= KeyCode.F12) return true;

            switch (k)
            {
                case KeyCode.Space:
                case KeyCode.Tab:
                case KeyCode.Escape:
                case KeyCode.CapsLock:
                case KeyCode.LeftShift:
                case KeyCode.RightShift:
                case KeyCode.LeftControl:
                case KeyCode.RightControl:
                case KeyCode.LeftAlt:
                case KeyCode.RightAlt:
                case KeyCode.UpArrow:
                case KeyCode.DownArrow:
                case KeyCode.LeftArrow:
                case KeyCode.RightArrow:
                case KeyCode.BackQuote:
                case KeyCode.Minus:
                case KeyCode.Equals:
                case KeyCode.LeftBracket:
                case KeyCode.RightBracket:
                case KeyCode.Semicolon:
                case KeyCode.Quote:
                case KeyCode.Comma:
                case KeyCode.Period:
                case KeyCode.Slash:
                case KeyCode.Backslash:
                case KeyCode.Mouse0:
                case KeyCode.Mouse1:
                case KeyCode.Mouse2:
                case KeyCode.Mouse3:
                case KeyCode.Mouse4:
                case KeyCode.Keypad0:
                case KeyCode.Keypad1:
                case KeyCode.Keypad2:
                case KeyCode.Keypad3:
                case KeyCode.Keypad4:
                case KeyCode.Keypad5:
                case KeyCode.Keypad6:
                case KeyCode.Keypad7:
                case KeyCode.Keypad8:
                case KeyCode.Keypad9:
                    return true;
            }
            return false;
        }

        public static string GetFriendlyKeyName(KeyCode k)
        {
            // Alpha0..Alpha9 → "0".."9" (the row digits).  Without this the
            // chip shows "Alpha1" instead of just "1".
            if (k >= KeyCode.Alpha0 && k <= KeyCode.Alpha9)
                return ((int)(k - KeyCode.Alpha0)).ToString();
            // Keypad0..Keypad9 → "Num0".."Num9" so they don't collide with
            // the row digits visually.
            if (k >= KeyCode.Keypad0 && k <= KeyCode.Keypad9)
                return "Num" + ((int)(k - KeyCode.Keypad0));

            switch (k)
            {
                case KeyCode.Mouse0: return "LMB";
                case KeyCode.Mouse1: return "RMB";
                case KeyCode.Mouse2: return "MMB";
                case KeyCode.Mouse3: return "MB4";
                case KeyCode.Mouse4: return "MB5";
                default: return k.ToString();
            }
        }

        private static bool TryParseKeyCode(string s, out KeyCode key)
        {
            key = KeyCode.None;
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();

            if (s.Length == 1)
            {
                char c = s[0];
                char up = char.ToUpperInvariant(c);
                if (up >= 'A' && up <= 'Z') { key = (KeyCode)Enum.Parse(typeof(KeyCode), up.ToString()); return true; }
                if (c >= '0' && c <= '9')   { key = (KeyCode)Enum.Parse(typeof(KeyCode), "Alpha" + c); return true; }
                switch (c)
                {
                    case '`': key = KeyCode.BackQuote;     return true;
                    case '-': key = KeyCode.Minus;         return true;
                    case '=': key = KeyCode.Equals;        return true;
                    case '[': key = KeyCode.LeftBracket;   return true;
                    case ']': key = KeyCode.RightBracket;  return true;
                    case ';': key = KeyCode.Semicolon;     return true;
                    case '\'':key = KeyCode.Quote;         return true;
                    case ',': key = KeyCode.Comma;         return true;
                    case '.': key = KeyCode.Period;        return true;
                    case '/': key = KeyCode.Slash;         return true;
                    case '\\':key = KeyCode.Backslash;     return true;
                    case ' ': key = KeyCode.Space;         return true;
                }
            }

            if (string.Equals(s, "LMB", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Mouse0; return true; }
            if (string.Equals(s, "RMB", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Mouse1; return true; }
            if (string.Equals(s, "MMB", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Mouse2; return true; }
            if (string.Equals(s, "MB4", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Mouse3; return true; }
            if (string.Equals(s, "MB5", StringComparison.OrdinalIgnoreCase)) { key = KeyCode.Mouse4; return true; }

            // "Num0".."Num9" → KeyCode.Keypad0..9 (matches GetFriendlyKeyName).
            if (s.Length == 4 && s.StartsWith("Num", StringComparison.OrdinalIgnoreCase)
                && char.IsDigit(s[3]))
            {
                key = (KeyCode)((int)KeyCode.Keypad0 + (s[3] - '0'));
                return true;
            }

            if (Enum.TryParse<KeyCode>(s, true, out key)) return IsAllowedKey(key);
            return false;
        }

        public static string ChordToString(KeyChord kc)
        {
            string result = "";
            if (kc.Ctrl)  result += "Ctrl+";
            if (kc.Shift) result += "Shift+";
            if (kc.Alt)   result += "Alt+";
            if (kc.Keys != null && kc.Keys.Length > 0)
                result += string.Join("+", kc.Keys.Select(GetFriendlyKeyName).ToArray());
            return result;
        }
    }
}
