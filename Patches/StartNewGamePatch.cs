using System;
using System.Reflection;
using HarmonyLib;
using MelonLoader;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Prefix on StartSceneManager.StartNewGame(string, string). Mirrors
    /// Pangu's "start_new_request" cancel site (Pangu_FF.decompiled.cs:2186).
    ///
    /// When the user clicks Start, we MUST tear down the preview worker
    /// before FF begins its scene transition. Otherwise the still-loaded
    /// "Map" scene with our mutated TerrainGeneratorController state gets
    /// adopted by FF's gameplay flow and hangs the load screen at ~85%.
    ///
    /// Pairs with the OnSceneWasInitialized discriminator in
    /// RiversRestoredMod, which handles the case where FF re-initializes
    /// the Map scene independently. Together they replicate Pangu's
    /// multi-layer cleanup discipline.
    /// </summary>
    internal static class StartNewGamePatch
    {
        public static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                var ssmType = TypeCache.Get("StartSceneManager");
                if (ssmType == null)
                {
                    MelonLogger.Warning("[RR][StartNewGame] StartSceneManager type not found — patch skipped.");
                    return;
                }

                var mi = ssmType.GetMethod("StartNewGame",
                    BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { typeof(string), typeof(string) }, null);
                if (mi == null)
                {
                    MelonLogger.Warning("[RR][StartNewGame] StartNewGame(string, string) not found — patch skipped.");
                    return;
                }

                var prefix = typeof(StartNewGamePatch).GetMethod(nameof(Prefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(mi, prefix: new HarmonyMethod(prefix));
                MelonLogger.Msg("[RR][StartNewGame] Prefix installed on StartSceneManager.StartNewGame.");

                // Loading a save (main-menu Load and Continue) goes through the
                // private StartGame(SavedGameMetaData, bool), a sibling of
                // StartNewGame, not a caller of it. Without this prefix a preview
                // left behind (for example one that hit its 60 s timeout) was
                // still around when the save loaded; the stale-state branch in
                // OnSceneWasInitialized then stopped FF's own generation
                // coroutines and the load hung forever at 0% CPU (2026-10-23).
                var load = ssmType.GetMethod("StartGame",
                    BindingFlags.NonPublic | BindingFlags.Instance,
                    null, new[] { typeof(SavedGameMetaData), typeof(bool) }, null);
                if (load == null)
                {
                    MelonLogger.Warning("[RR][StartGame] StartGame(SavedGameMetaData, bool) not found — load-path cleanup skipped.");
                    return;
                }
                var loadPrefix = typeof(StartNewGamePatch).GetMethod(nameof(LoadPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(load, prefix: new HarmonyMethod(loadPrefix));
                MelonLogger.Msg("[RR][StartGame] Prefix installed on StartSceneManager.StartGame (save loads).");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[RR][StartNewGame] Apply failed: {ex.Message}");
            }
        }

        private static void LoadPrefix()
        {
            try
            {
                if (!PreviewGenWorker.HasPreviewToCancel()) return;
                MelonLogger.Msg("[RR][StartGame] Loading a save — hard-cancelling preview worker + unloading Map scene.");
                // Same teardown and reasoning as the new-game Prefix below.
                PreviewGenWorker.HardCancel(unload: true);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[RR][StartGame] LoadPrefix failed: {ex.Message}");
            }
        }

        private static void Prefix()
        {
            try
            {
                MelonLogger.Msg("[RR][StartNewGame] Start clicked — hard-cancelling preview worker + unloading Map scene.");
                // unload:true — FF will additively LoadSceneAsync("Map")
                // for gameplay (Assembly-CSharp.cs:99375). If our preview
                // already left a "Map" scene loaded, FF ends up with two
                // Map scenes and picks the wrong TerrainGeneratorController,
                // hanging the load screen. Empirical confirmation: Pangu
                // + release-RR works because Pangu unloads here; RR-only
                // with unload:false hangs. We have plenty of time — FF's
                // state machine takes multiple frames before reaching its
                // own LoadSceneAsync, so async unload completes first.
                PreviewGenWorker.HardCancel(unload: true);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[RR][StartNewGame] Prefix failed: {ex.Message}");
            }
        }
    }
}
