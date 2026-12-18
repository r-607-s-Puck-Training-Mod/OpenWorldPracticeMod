using System.IO;
using System.Reflection;

namespace MyPuckMod
{
    /// <summary>
    /// Resolves a shipped media asset (png / mp4 / …) to a full path on disk.
    ///
    /// The build's PostBuild copies images and video into an <c>assets/</c>
    /// subfolder next to the DLL, so that's the preferred location.  Older /
    /// published layouts kept the files flat next to the DLL (or under a
    /// <c>Windows/</c> · <c>Linux/</c> subdir some packaging tools use) — still
    /// probed as fallbacks so a workshop copy that hasn't been re-deployed in
    /// the new layout keeps working.
    ///
    /// The AssetBundle (<c>puckobjects</c>) now ships in <c>assets/</c> too,
    /// but it keeps its own resolver in <c>PuckAttackBehaviour.Bundle</c>
    /// (same assets/ → flat → Windows/ → Linux/ order, plus per-candidate
    /// diagnostics) rather than calling through here.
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
        /// First existing path for <paramref name="fileName"/>, checking the
        /// <c>assets/</c> subfolder first, then the flat DLL dir, then
        /// <c>Windows/</c> · <c>Linux/</c> subdirs.  Null if none exist (or the
        /// DLL dir couldn't be resolved).
        /// </summary>
        public static string ResolvePath(string fileName)
        {
            string modPath = ModDir;
            if (string.IsNullOrEmpty(modPath)) return null;

            string[] candidates =
            {
                Path.Combine(modPath, "assets", fileName),
                Path.Combine(modPath, fileName),
                Path.Combine(modPath, "Windows", fileName),
                Path.Combine(modPath, "Linux",   fileName),
            };

            foreach (var p in candidates)
            {
                try { if (File.Exists(p)) return p; }
                catch { /* unreadable candidate — try the next */ }
            }
            return null;
        }
    }
}
