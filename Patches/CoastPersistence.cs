using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using TerrainGen;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Keeps a coast across save and reload.
    ///
    /// FF regenerates heightNoise from the seed on every load, so the coast must
    /// be carved again during that replay, with the exact plan the save was
    /// generated with. A small text sidecar next to the save records that plan;
    /// a save without one is a map generated without the coast and is left
    /// untouched.
    ///
    /// Path scheme matches the river sidecar (v1.8.1): one file per town,
    /// <c>Save/{town folder}.coast</c> (see TownSaveKey). Before 1.8.1 it was
    /// <c>Save/{saveName}.coast</c>, and every town's "AutoSave 1"/"AutoSave 2"
    /// shared one file: a coastal town's autosave then failed the seed check
    /// below and loaded without its sea water, and a non-coast town's autosave
    /// deleted the coastal town's file. The sidecar carries the map seed and is
    /// ignored when it does not match the loading map; old flat files are still
    /// read, seed-checked, and copied to the town key.
    /// </summary>
    internal static class CoastPersistence
    {
        private const string Extension = ".coast";

        /// <summary>Plan in effect for the map that was generated or loaded most
        /// recently; null when that map has no coast. Written on every save.</summary>
        public static CoastPlan? CurrentPlan;

        private static bool _loadResolved;
        private static string _loadKey = "";
        private static CoastPlan? _loadPlan;

        // A new town's first save has no town folder yet when our Save postfix
        // runs (SaveInternal runs later, in FF's save coroutine).
        private static CoastPlan? _pendingPlan;

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                MethodInfo? saveMI = AccessTools.Method(typeof(SaveManager), "Save",
                    new[] { typeof(string), typeof(bool), typeof(bool) });
                if (saveMI == null)
                {
                    CoastLog.Warning("SaveManager.Save(string,bool,bool) not found; coasts will not persist across reload.");
                    return;
                }
                harmony.Patch(saveMI, postfix: new HarmonyMethod(
                    typeof(CoastPersistence).GetMethod(nameof(SavePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                CoastLog.Msg("Hooked SaveManager.Save (postfix, coast sidecar)");
            }
            catch (Exception ex)
            {
                CoastLog.Error($"Save hook failed: {ex}");
            }
        }

        // ── Save ───────────────────────────────────────────────────────────

        private static void SavePostfix(string savedGameFileNameNoExtension)
        {
            try
            {
                if (string.IsNullOrEmpty(savedGameFileNameNoExtension)) return;
                // No coast, no file. Legacy flat files are left alone: under a
                // shared name like "AutoSave 1" they can belong to another town.
                if (CurrentPlan == null) return;

                string key = TownSaveKey.Current();
                if (key.Length == 0)
                {
                    // A new town's first save: FlushPendingSidecar (OnUpdate)
                    // writes the file once FF has created the town folder.
                    _pendingPlan = CurrentPlan;
                    CoastLog.Msg($"Save '{savedGameFileNameNoExtension}': town folder not created yet — coast sidecar write deferred.");
                    return;
                }
                WriteForTown(key, CurrentPlan);
            }
            catch (Exception ex)
            {
                CoastLog.Error($"SavePostfix failed: {ex}");
            }
        }

        /// <summary>Writes a deferred first-save sidecar once FF has created the
        /// town's save folder. Called every frame from OnUpdate.</summary>
        public static void FlushPendingSidecar()
        {
            if (_pendingPlan == null) return;
            string key = TownSaveKey.Current();
            if (key.Length == 0) return;
            var plan = _pendingPlan;
            _pendingPlan = null;
            WriteForTown(key, plan);
        }

        /// <summary>Scene change: flush a save that finished during the
        /// transition, then drop anything still waiting.</summary>
        public static void ResetForSceneLoad()
        {
            FlushPendingSidecar();
            _pendingPlan = null;
        }

        private static void WriteForTown(string key, CoastPlan plan)
        {
            try
            {
                string path = TownSaveKey.SidecarPath(key, Extension);
                TownSaveKey.WriteAtomically(path, tmp => File.WriteAllLines(tmp, plan.ToSidecarLines(RiversRestoredMod.Version)));
                CoastLog.Msg($"Save: coast sidecar written to {path} ({plan})");
            }
            catch (Exception ex)
            {
                CoastLog.Error($"Coast sidecar write for town '{key}' failed: {ex}");
            }
        }

        // ── Load ───────────────────────────────────────────────────────────

        /// <summary>The plan to replay for the save that is loading, or null to
        /// leave the map exactly as saved. Cached per active save name because
        /// both the Stage 5 and the Stage 37 prefix ask.</summary>
        public static CoastPlan? PlanForLoadingSave(TerrainGenerator tg)
        {
            string asf = SaveManager.activeSaveFileName ?? "";
            if (_loadResolved && _loadKey == asf) return _loadPlan;
            _loadResolved = true;
            _loadKey = asf;
            _loadPlan = null;

            try
            {
                if (string.IsNullOrEmpty(asf))
                {
                    CoastLog.Warning("Load: SaveManager.activeSaveFileName is empty; leaving the map as saved.");
                    return null;
                }

                int seed = tg.terrainSettings.seed;
                string key = TownSaveKey.FromSavePath(asf);
                string keyed = key.Length > 0 ? TownSaveKey.SidecarPath(key, Extension) : "";
                // The town-keyed file first, then the pre-1.8.1 flat files
                // (bare save name, the town's name, the old canonical path).
                var candidates = new System.Collections.Generic.List<string>();
                if (keyed.Length > 0) candidates.Add(keyed);
                candidates.Add(TownSaveKey.LegacyFlatPath(asf, Extension));
                if (key.Length > 0) candidates.Add(TownSaveKey.LegacyFlatPath(TownSaveKey.TownName(key), Extension));
                if (asf.IndexOf('/') >= 0) candidates.Add(TownSaveKey.LegacyCanonicalPath(asf, Extension));

                foreach (string path in candidates)
                {
                    if (!File.Exists(path)) continue;
                    CoastPlan? plan = CoastPlan.FromSidecarLines(File.ReadAllLines(path), out string error);
                    if (plan == null)
                    {
                        CoastLog.Warning($"Load: coast sidecar {path} is unreadable ({error}); skipping it.");
                        continue;
                    }
                    if (plan.Seed != seed)
                    {
                        CoastLog.Msg($"Load: coast sidecar {path} is for seed {plan.Seed}, this map is seed {seed}; " +
                                     "skipping it (another town's file).");
                        continue;
                    }

                    CoastLog.Msg($"Load: coast sidecar {path} -> {plan}");
                    if (path != keyed && key.Length > 0) WriteForTown(key, plan);   // migrate a legacy file
                    _loadPlan = plan;
                    return plan;
                }

                CoastLog.Msg($"Load: no coast sidecar for town '{key}' (save '{asf}'); leaving the map as saved.");
                return null;
            }
            catch (Exception ex)
            {
                CoastLog.Error($"Load: sidecar lookup failed; leaving the map as saved: {ex}");
                return null;
            }
        }

    }
}
