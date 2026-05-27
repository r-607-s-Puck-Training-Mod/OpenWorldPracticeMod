// OWPKeybinds.cs — keybind manager for the Open World Practice Mod.
// Ported from MaxPractice (chord capture + JSON config + display).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MyPuckMod.Net;
using UnityEngine;

namespace MyPuckMod.UI
{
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
        // IMPORTANT: this can't be left null and lazy-seeded purely on null
        // checks — Unity's JsonUtility cannot represent null for nested
        // [Serializable] reference types.  On the first SaveConfig (which
        // happens the moment the user toggles any setting), JsonUtility
        // writes `"CustomValues":{...all-zeros...}` to disk, and the next
        // LoadConfig returns a non-null PresetValues with every field at 0.
        // GetOrCreateCustomValues uses the bool Initialized sentinel on the
        // bundle itself (set true by ConfigPresets.Clone) to detect the
        // JsonUtility-default round-trip — robust against any user value
        // choice, including PuckMass = 0 (the old sentinel field).
        public PresetValues CustomValues;

        // ── Custom minimap (open-world reskin of UIMinimap) ──────────────
        // Minimap parameters used to live here as tunable fields backed by
        // the /owp_map_* chat commands.  Those are gone — the anchor /
        // size / chip dimensions are now hardcoded as constants in
        // MinimapToggle (ANCHOR_X / ANCHOR_Z / SIZE_X / SIZE_Z /
        // PUCK_CHIP_PX / PLAYER_CHIP_SCALE).  The fields below stay on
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

        // Master volume for the showcase video (theatre screen + working
        // speakers).  Multiplied into each AudioSource's per-source baseline
        // (TheatreVideoScreen / WorkingSpeakerAudio AUDIO_VOLUME constants),
        // so 0 mutes and 1 reproduces the vintage authored balance.
        public float ShowcaseVolume = 1f;
    }

    public static class OWPKeybindManager
    {
        public static OWPKeybindConfig Config { get; private set; } = new OWPKeybindConfig();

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
                // Push the persisted volume into the theatre's static master
                // gain so any already-attached AudioSources pick it up.  New
                // attaches read MasterVolume during Setup, so this also covers
                // the first-attach path when LoadConfig runs before OWP spawn.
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
                Directory.CreateDirectory(OWPConfigDir);
                AtomicWrite(BindsPath, JsonUtility.ToJson(Config, true));
                RebuildLookups();
            }
            catch (Exception e) { Debug.LogException(e); }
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
