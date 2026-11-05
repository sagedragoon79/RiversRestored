using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace RiversRestored
{
    /// <summary>
    /// Cached replacement for <c>AccessTools.TypeByName</c>. The HarmonyX 2.10.2 that
    /// MelonLoader 0.7 bundles has no cache: every call runs <c>Type.GetType</c>, then
    /// scans every type of every loaded assembly by FullName, then again by Name. That
    /// costs about 45 ms per call in FF (measured from log gaps, 2026-10-21), and a miss
    /// pays both scans. RR used to call it per frame at the menu and dozens of times per
    /// load, preview, and save.
    ///
    /// Same answers as TypeByName: the game assembly is tried first (a hash lookup), then
    /// TypeByName itself, once per name. Misses are cached only after the first scene
    /// load, so a type from an assembly that loads late still resolves later. Locked
    /// because some generator hooks can run off the main thread.
    /// </summary>
    internal static class TypeCache
    {
        private static readonly Assembly GameAssembly = typeof(TerrainGen.TerrainGenerator).Assembly;
        private static readonly Dictionary<string, Type?> Cache = new Dictionary<string, Type?>();

        /// <summary>Set on the first scene load (Plugin.OnSceneWasLoaded).</summary>
        internal static bool CacheMisses;

        internal static Type? Get(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            lock (Cache)
            {
                if (Cache.TryGetValue(name, out var cached)) return cached;
            }
            Type? t = GameAssembly.GetType(name, false) ?? AccessTools.TypeByName(name);
            lock (Cache)
            {
                if (t != null || CacheMisses) Cache[name] = t;
            }
            return t;
        }
    }
}
