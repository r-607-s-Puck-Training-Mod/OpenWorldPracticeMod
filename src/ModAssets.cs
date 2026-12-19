using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace MyPuckMod
{
    /// <summary>
    /// Resolves a shipped asset (AssetBundle / png / mp4 / …) to a full path on disk.
    ///
    /// Since B1692 Puck loads a plugin's DLL from a per-build content folder:
    /// <c>Plugins\OpenWorldPracticeMod\B1692\OpenWorldPracticeMod.dll</c> (the highest
    /// <c>B&lt;n&gt;</c> folder not newer than the running game; see BasePlugin.ResolveContent).
    /// The DLL is version-specific but the assets are not, so they ship once in
    /// <c>assets\</c> at the mod ROOT, one level above the version folder.
    ///
    /// Search order, first hit wins:
    ///   1. the DLL's own folder — lets a version folder override an asset;
    ///   2. the mod root — the parent of a <c>B&lt;n&gt;</c> version folder.
    /// In each: <c>assets\</c> first, then flat, then <c>Windows\</c> · <c>Linux\</c>
    /// (older published layouts some packaging tools still produce).
    /// </summary>
    internal static class ModAssets
    {
        /// <summary>Folder containing the running DLL, or null if unresolved.</summary>
        public static string ModDir
        {
            get
            {
                try { return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location); }
                catch { return null; }
            }
        }

        /// <summary>
        /// The mod's root folder: the parent of the DLL's folder when that folder is a
        /// <c>B&lt;n&gt;</c> build folder, otherwise the DLL's folder itself.
        /// </summary>
        public static string ModRootDir
        {
            get
            {
                string dir = ModDir;
                if (string.IsNullOrEmpty(dir)) return null;
                if (!IsBuildFolderName(Path.GetFileName(dir))) return dir;
                try { return Path.GetDirectoryName(dir) ?? dir; }
                catch { return dir; }
            }
        }

        /// <summary>Same rule as BasePlugin.ParseVersionDirectoryPath: "B" + a ushort.</summary>
        private static bool IsBuildFolderName(string name)
        {
            return !string.IsNullOrEmpty(name)
                && name.Length > 1
                && (name[0] == 'B' || name[0] == 'b')
                && ushort.TryParse(name.Substring(1), out _);
        }

        /// <summary>Every candidate path for <paramref name="fileName"/>, in search order.</summary>
        public static List<string> Candidates(string fileName)
        {
            var result = new List<string>();
            string modDir = ModDir;
            string rootDir = ModRootDir;
            var dirs = new List<string>();
            if (!string.IsNullOrEmpty(modDir)) dirs.Add(modDir);
            if (!string.IsNullOrEmpty(rootDir) && !string.Equals(rootDir, modDir, StringComparison.OrdinalIgnoreCase))
                dirs.Add(rootDir);

            foreach (var dir in dirs)
            {
                result.Add(Path.Combine(dir, "assets", fileName));
                result.Add(Path.Combine(dir, fileName));
                result.Add(Path.Combine(dir, "Windows", fileName));
                result.Add(Path.Combine(dir, "Linux",   fileName));
            }
            return result;
        }

        /// <summary>
        /// First existing path for <paramref name="fileName"/> (see the class summary for
        /// the order).  Null if none exist or the DLL folder couldn't be resolved.
        /// </summary>
        public static string ResolvePath(string fileName)
        {
            foreach (var p in Candidates(fileName))
            {
                try { if (File.Exists(p)) return p; }
                catch { /* unreadable candidate — try the next */ }
            }
            return null;
        }
    }
}
