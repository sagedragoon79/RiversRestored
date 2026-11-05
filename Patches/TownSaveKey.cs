using System;
using System.IO;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Per-town identity for RR's save sidecars (.rivers, .coast), v1.8.1.
    ///
    /// Before 1.8.1 each sidecar was Save\{bare save name}.ext. FF names every
    /// town's autosaves "AutoSave 1" and "AutoSave 2" (SaveManager.AutoSave), so
    /// every town shared those files: loading town A's autosave after town B
    /// autosaved restored B's rivers onto A, and A's coast sidecar was rejected
    /// on its seed, so A loaded without its sea water.
    ///
    /// The key is the town's save FOLDER, e.g. "Lametree_20261410143802".
    /// SaveManager.SaveInternal reuses it for every save of the town
    /// (GameFolder(activeSaveFileName), then lastGameFolder) and only creates a
    /// new "{town}_{UTC timestamp}" folder for a brand-new town's first save.
    /// A town's rivers and coast never change after generation, so one sidecar
    /// per town is correct for all of its saves. Same approach as Essential
    /// Provisions' SaveIdentity.
    /// </summary>
    internal static class TownSaveKey
    {
        /// <summary>The town folder of a save path like
        /// "Lametree_20261410143802/AutoSave 1", or "" for a bare name.</summary>
        internal static string FromSavePath(string? savePath) =>
            Trim(SaveManager.GameFolder(savePath ?? ""));

        /// <summary>The current town's key, or "" for a town that has never
        /// been saved. activeSaveFileName is null after every autosave
        /// (MoveSavMapFiles nulls it), so fall back to lastGameFolder, exactly
        /// as SaveInternal does. Both are cleared by SaveManager.Init() on every
        /// new game and load, so a key can't leak from the previous town.
        /// SaveManager.Save runs SaveInternal in a coroutine, so at our Save
        /// postfix a new town's first save has no key yet: callers defer.</summary>
        internal static string Current()
        {
            string key = FromSavePath(SaveManager.activeSaveFileName);
            if (key.Length == 0) key = Trim(SaveManager.lastGameFolder);
            return key;
        }

        /// <summary>"Lametree_20261410143802" → "Lametree".</summary>
        internal static string TownName(string key)
        {
            int us = key.LastIndexOf('_');
            return us > 0 ? key.Substring(0, us) : key;
        }

        /// <summary>Save\{key}{extension}: flat, next to the town folders, so
        /// it never keeps FF from deleting a town folder it has emptied.</summary>
        internal static string SidecarPath(string key, string extension) =>
            InSaveFolder(key + extension);

        /// <summary>Pre-1.8.1 path: Save\{bare save name}{extension}.</summary>
        internal static string LegacyFlatPath(string saveNameOrPath, string extension) =>
            InSaveFolder(Path.GetFileName(saveNameOrPath.Replace('/', Path.DirectorySeparatorChar)) + extension);

        /// <summary>Pre-1.8.1 canonical path: Save\{town folder}\{save name}{extension}.</summary>
        internal static string LegacyCanonicalPath(string savePath, string extension) =>
            InSaveFolder(savePath + extension);

        /// <summary>Write through a temp file so a crash mid-write can't leave a
        /// truncated sidecar behind.</summary>
        internal static void WriteAtomically(string path, Action<string> writeTo)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            writeTo(tmp);
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch { File.Delete(path); }
            }
            File.Move(tmp, path);
        }

        private static string InSaveFolder(string fileName) =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, SaveManager.folderName, fileName)
                .Replace('/', Path.DirectorySeparatorChar);

        private static string Trim(string? s) => (s ?? "").Trim('/', '\\');
    }
}
