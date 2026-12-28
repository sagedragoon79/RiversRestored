using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LibTerrain2;
using TerrainGen;
using UnityEngine;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Farthest Frontier 1.2 river compatibility. Every member is a no-op on FF 1.1.
    ///
    /// What 1.2 changed:
    ///   * Rivers became a per-theme feature. Terrain2Theme.allowRivers and
    ///     numRiversByWaterSeed replaced RiverSettings.numRivers, the count comes from
    ///     TerrainGenerator.GetNumRivers(), and WillTryToGenerateRivers() gates stages
    ///     38 and 60. Only the Riverlands theme allows rivers, and it needs DLC_002.
    ///   * The flowing-water ribbon moved from WaterPlane.waterPathPrefab to
    ///     WaterPlane.riverDLCAsset, which the game hands out only to owners of that DLC.
    ///     WaterPath lost its material field and now draws through a child MeshFilter.
    ///   * River control points are saved in the save file and re-traced on load.
    ///
    /// What RR does on 1.2:
    ///   * During fresh generation with RR rivers on, RR keeps owning the river stages,
    ///     as on 1.1: vanilla skips them and RR's Stage 37/50 postfixes run them, so the
    ///     flow bias, coast re-apply, preview replay and water-area passes still run.
    ///   * GetNumRivers() returns RR's river count.
    ///   * Each ribbon is Crate's DLC prefab when the game hands it out (the game's own
    ///     ownership check). Otherwise RR builds the ribbon from base-game parts: the
    ///     WaterPath component and the Terrain2River material, which 1.2 still ships in
    ///     the base install's Resources. That is the same material FF 1.1 drew rivers with.
    ///     Nothing is copied out of the DLC package, and no ownership check is skipped.
    /// </summary>
    internal static class Ff12Rivers
    {
        private static bool? _isFF12;

        /// <summary>True on FF 1.2 and later, where the river count comes from
        /// TerrainGenerator.GetNumRivers() instead of RiverSettings.numRivers.</summary>
        public static bool IsFF12 => _isFF12 ??=
            AccessTools.Method(typeof(TerrainGenerator), "GetNumRivers", Type.EmptyTypes) != null;

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            if (!IsFF12)
            {
                Log("FF 1.1 river system — 1.2 hooks not needed.");
                return;
            }
            try
            {
                var tg = typeof(TerrainGenerator);
                harmony.Patch(AccessTools.Method(tg, "GetNumRivers", Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(Ff12Rivers), nameof(GetNumRiversPrefix)));
                harmony.Patch(AccessTools.Method(tg, "WillTryToGenerateRivers", Type.EmptyTypes),
                    postfix: new HarmonyMethod(typeof(Ff12Rivers), nameof(WillTryPostfix)));
                Log("FF 1.2 river system — hooked GetNumRivers and WillTryToGenerateRivers.");
            }
            catch (Exception ex)
            {
                Log($"1.2 hooks failed: {ex.Message}");
            }
        }

        // ── Generation ──────────────────────────────────────────────────────

        /// <summary>While RR rivers are on, RR's river count replaces the theme's own.
        /// Never applies to a DLC theme whose DLC the player doesn't own.</summary>
        private static bool GetNumRiversPrefix(TerrainGenerator __instance, ref int __result)
        {
            try
            {
                if (!RiversRestoredMod.RiversEnabled.Value) return true;
                if (RiverSettingsPatch.IsLoadingSavedMap(__instance)) return true;
                if (!ThemeDlcAvailable(__instance)) return true;
                __result = Math.Max(0, RiversRestoredMod.GetEffectiveValues().NumRivers);
                Log($"GetNumRivers → {__result} (RR river count)");
                return false;
            }
            catch (Exception ex)
            {
                Log($"GetNumRivers prefix: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// During fresh generation with RR rivers on, RR runs stages 38 and 60 itself
        /// (from its Stage 37/50 postfixes), so the vanilla stage switch must skip them
        /// or they'd run twice on a river theme.
        ///
        /// On load, 1.2 re-runs stages 38 and 60 for any save that stores rivers, and
        /// RunStageOnLoad reads generationData.preStageRngSeedMap[38] and [60]. Only the
        /// vanilla stage runner records those entries; RR's injected stages run inside
        /// stages 37 and 50 and record none, so the re-run would throw
        /// KeyNotFoundException. For those saves the stages are skipped on load, as they
        /// were on 1.1, and RR restores the rivers from its sidecar. Saves whose river
        /// stages the game ran itself (Riverlands with RR rivers off) load natively.
        /// </summary>
        private static void WillTryPostfix(TerrainGenerator __instance, ref bool __result)
        {
            if (!__result) return;
            try
            {
                if (RiverSettingsPatch.IsLoadingSavedMap(__instance))
                {
                    if (!HasStageSeeds(__instance, 38) || !HasStageSeeds(__instance, 60))
                    {
                        __result = false;
                        if (!_loadSkipLogged)
                        {
                            _loadSkipLogged = true;
                            Log("Load: the save's rivers came from RR (no stage 38/60 seed records) — " +
                                "skipping the game's river re-trace; RR restores them from its sidecar.");
                        }
                    }
                    return;
                }
                if (!RiversRestoredMod.RiversEnabled.Value) return;
                __result = false;
            }
            catch
            {
                // Leave the vanilla answer.
            }
        }

        private static bool _loadSkipLogged;

        /// <summary>Lets the load-skip message log once per load.</summary>
        internal static void ResetForSceneLoad() => _loadSkipLogged = false;

        private static bool HasStageSeeds(TerrainGenerator tg, int stage)
        {
            _fGenerationData ??= AccessTools.Field(typeof(TerrainGenerator), "_generationData");
            var gd = _fGenerationData?.GetValue(tg) as TerrainGenerator.GenerationData;
            if (gd == null) return true;   // can't tell — leave the vanilla answer
            return gd.preStageRngSeedMap != null && gd.preStageRngSeedMap.ContainsKey(stage)
                && gd.postStageRngSeedMap != null && gd.postStageRngSeedMap.ContainsKey(stage);
        }

        private static PropertyInfo? _pTheme;
        private static FieldInfo? _fRequiredDlc;

        /// <summary>False only for a DLC theme whose DLC isn't owned: the same test
        /// WillTryToGenerateRivers makes. RR never generates rivers there.</summary>
        internal static bool ThemeDlcAvailable(TerrainGenerator tg)
        {
            _pTheme ??= AccessTools.Property(typeof(TerrainGenerator), "theme");
            object? theme = _pTheme?.GetValue(tg, null);
            if (theme == null) return true;
            _fRequiredDlc ??= AccessTools.Field(theme.GetType(), "requiredDLC");
            object? required = _fRequiredDlc?.GetValue(theme);
            if (required == null || Convert.ToInt32(required) == 0) return true;
            return IsDlcOwned(required);
        }

        private static bool IsDlcOwned(object dlcId)
        {
            Type? mgr = TypeCache.Get("DlcManagerSingleton");
            object? inst = mgr != null ? AccessTools.Field(mgr, "Instance")?.GetValue(null) : null;
            MethodInfo? isOwned = mgr != null ? AccessTools.Method(mgr, "IsDlcOwned") : null;
            if (inst == null || isOwned == null) return false;
            return (bool)isOwned.Invoke(inst, new[] { dlcId });
        }

        private static FieldInfo? _fRiverSettings;

        /// <summary>Reads an AnimationCurve from TerrainGenerator.riverSettings. On 1.2
        /// the ribbon's transparency and extinction curves live there, not on each river.</summary>
        internal static AnimationCurve? RiverSettingsCurve(TerrainGenerator tg, string name)
        {
            try
            {
                _fRiverSettings ??= AccessTools.Field(typeof(TerrainGenerator), "riverSettings");
                object? rs = _fRiverSettings?.GetValue(tg);
                return rs != null ? AccessTools.Field(rs.GetType(), name)?.GetValue(rs) as AnimationCurve : null;
            }
            catch
            {
                return null;
            }
        }

        // ── Ribbons ─────────────────────────────────────────────────────────

        private static int WaterLayer
        {
            get
            {
                int layer = LayerMask.NameToLayer("Water");
                return layer >= 0 ? layer : 4;   // FF 1.1's River prefab used layer 4
            }
        }

        /// <summary>Crate's river prefab, if the game hands it out. GetDlcAsset makes the
        /// game's own ownership check; without the DLC it returns false.</summary>
        private static GameObject? DlcRiverPrefab(Component waterPlane)
        {
            try
            {
                object? asset = AccessTools.Field(waterPlane.GetType(), "riverDLCAsset")?.GetValue(waterPlane);
                if (asset == null) return null;
                Type? mgr = TypeCache.Get("DlcManagerSingleton");
                object? inst = mgr != null ? AccessTools.Field(mgr, "Instance")?.GetValue(null) : null;
                MethodInfo? get = mgr != null ? AccessTools.Method(mgr, "GetDlcAsset") : null;
                if (inst == null || get == null || !get.IsGenericMethodDefinition) return null;
                var args = new object?[] { asset, null };
                bool ok = (bool)get.MakeGenericMethod(typeof(GameObject)).Invoke(inst, args);
                return ok ? args[1] as GameObject : null;
            }
            catch (Exception ex)
            {
                Log($"DLC ribbon lookup: {ex.Message}");
                return null;
            }
        }

        private static Material? _baseRiverMaterial;
        private static bool _baseRiverMaterialTried;

        /// <summary>The Terrain2River material from the base install's Resources (the
        /// asset Terrain2Builder.riverMaterial pointed at on FF 1.1).</summary>
        private static Material? BaseRiverMaterial()
        {
            if (!_baseRiverMaterialTried)
            {
                _baseRiverMaterialTried = true;
                try { _baseRiverMaterial = Resources.Load<Material>("terrain2/materials/terrain2river"); }
                catch (Exception ex) { Log($"Base river material load: {ex.Message}"); }
                Log(_baseRiverMaterial != null
                    ? $"Base-game river material: {_baseRiverMaterial.name} (shader {_baseRiverMaterial.shader?.name})"
                    : "Base-game river material not found — RR rivers show still water only.");
            }
            return _baseRiverMaterial;
        }

        /// <summary>Creates one ribbon under <paramref name="parent"/> and returns its
        /// WaterPath, or null. <paramref name="source"/> is "DLC" or "base".</summary>
        internal static WaterPath? CreateRibbon(Component waterPlane, Transform parent, out string source)
        {
            source = "none";

            GameObject? prefab = DlcRiverPrefab(waterPlane);
            if (prefab != null)
            {
                GameObject inst = UnityEngine.Object.Instantiate(prefab);
                WaterPath? dlcPath = inst.GetComponent<WaterPath>();
                if (dlcPath != null)
                {
                    inst.transform.parent = parent;
                    inst.transform.localPosition = Vector3.zero;
                    source = "DLC";
                    return dlcPath;
                }
                UnityEngine.Object.Destroy(inst);
            }

            Material? material = BaseRiverMaterial();
            FieldInfo? fVisual = AccessTools.Field(typeof(WaterPath), "visualChildMeshFilter");
            if (material == null || fVisual == null) return null;

            // The FF 1.1 River prefab, rebuilt for 1.2's WaterPath, which renders
            // through visualChildMeshFilter. No MeshCollider: like on 1.1, the river's
            // water areas already keep villagers out, and a collider on the Water
            // layer could catch placement raycasts.
            var root = new GameObject("River") { layer = WaterLayer };
            root.transform.parent = parent;
            root.transform.localPosition = Vector3.zero;
            WaterPath path = root.AddComponent<WaterPath>();
            var visual = new GameObject("Visual") { layer = WaterLayer };
            visual.transform.SetParent(root.transform, false);
            MeshFilter filter = visual.AddComponent<MeshFilter>();
            visual.AddComponent<MeshRenderer>().sharedMaterial = material;
            fVisual.SetValue(path, filter);
            source = "base";
            return path;
        }

        private static int CountRibbons(Transform bucket) =>
            bucket.GetComponentsInChildren<WaterPath>(true).Length;

        private static FieldInfo? _fGenerationData;

        /// <summary>Postfix work for Terrain2Builder.BuildTerrainShared03 during fresh
        /// generation. On 1.2, vanilla draws ribbons only with the river DLC; when it drew
        /// none, RR draws them from the generated rivers.</summary>
        internal static void DrawMissingRibbons(Component builder, TerrainGenerator tg)
        {
            if (!IsFF12) return;
            if (!RiversRestoredMod.RiversEnabled.Value) return;
            if (!(RiversRestoredMod.EnableRibbonAnimation?.Value ?? true)) return;
            if (PreviewGenWorker.IsPreviewActive) return;
            try
            {
                _fGenerationData ??= AccessTools.Field(typeof(TerrainGenerator), "_generationData");
                var gd = _fGenerationData?.GetValue(tg) as TerrainGenerator.GenerationData;
                List<TerrainRiver>? rivers = gd?.rivers;
                if (rivers == null || rivers.Count == 0) return;

                GameObject terrainGO = builder.gameObject;
                Transform? seaLayer = terrainGO.transform.Find("Sea Layer");
                Transform? bucket = terrainGO.transform.Find("Rivers");
                Type? waterPlaneType = TypeCache.Get("WaterPlane") ?? TypeCache.Get("TerrainGen.WaterPlane");
                Component? waterPlane = seaLayer != null && waterPlaneType != null
                    ? seaLayer.GetComponent(waterPlaneType) : null;
                Terrain2? terrain2 = terrainGO.GetComponent<Terrain2>();
                if (seaLayer == null || bucket == null || waterPlane == null || terrain2 == null)
                {
                    Log($"Ribbons: missing Sea Layer={seaLayer != null} Rivers={bucket != null} " +
                        $"WaterPlane={waterPlane != null} Terrain2={terrain2 != null}");
                    return;
                }

                int existing = CountRibbons(bucket);
                if (existing > 0)
                {
                    Log($"Ribbons: the game drew {existing} (river DLC) — nothing to add.");
                    return;
                }

                // Same arguments vanilla BuildTerrainShared03 passes.
                float waterHeight = seaLayer.localPosition.y;
                AnimationCurve? transparency = RiverSettingsCurve(tg, "transparencyCurve");
                AnimationCurve? extinction = RiverSettingsCurve(tg, "extinctionCurve");

                int drawn = 0;
                string source = "none";
                foreach (TerrainRiver river in rivers)
                {
                    if (river?.points == null || river.points.Count < 2) continue;
                    WaterPath? path = CreateRibbon(waterPlane, bucket, out source);
                    if (path == null) break;
                    var points = new List<TerrainRiver.ControlPoint>(river.points.Count);
                    foreach (TerrainRiver.ControlPoint p in river.points)
                        points.Add(new TerrainRiver.ControlPoint(p.pos.x, p.pos.y, p.pos.z, p.width, p.height));
                    try
                    {
                        path.SetPoints(terrain2, points, transparency, extinction, waterHeight);
                        drawn++;
                    }
                    catch (Exception ex)
                    {
                        Log($"Ribbons: SetPoints failed: {ex.GetType().Name}: {ex.Message}");
                        UnityEngine.Object.Destroy(path.gameObject);
                    }
                }
                Log($"Ribbons: drew {drawn} of {rivers.Count} river ribbon(s) ({source} ribbon).");
            }
            catch (Exception ex)
            {
                Log($"Ribbons: {ex}");
            }
        }

        /// <summary>The 1.2 branch of RiverPersistence.SpawnWaterPathsFromSidecar: redraws
        /// a loaded town's ribbons from the sidecar, unless the game already drew them
        /// from the rivers the save stores (river DLC owners).</summary>
        internal static int DrawRibbonsFromSidecar(List<RiverPersistence.RiverData> rivers,
            TerrainGenerator tg, Component terrain2Comp, Component waterPlane, Transform bucket, float waterY)
        {
            int existing = CountRibbons(bucket);
            if (existing > 0)
            {
                Log($"Load: the game drew {existing} ribbon(s) from the save — skipping RR's.");
                return existing;
            }
            if (terrain2Comp is not Terrain2 terrain2)
            {
                Log("Load: Terrain2 component has an unexpected type — no ribbons.");
                return 0;
            }

            AnimationCurve? defaultTransparency = RiverSettingsCurve(tg, "transparencyCurve");
            AnimationCurve? defaultExtinction = RiverSettingsCurve(tg, "extinctionCurve");

            int drawn = 0;
            string source = "none";
            foreach (RiverPersistence.RiverData rd in rivers)
            {
                if (rd == null || rd.Points.Count < 2) continue;
                WaterPath? path = CreateRibbon(waterPlane, bucket, out source);
                if (path == null) break;

                // As on 1.1: the ribbon sits flat at the water height RR carved to.
                var points = new List<TerrainRiver.ControlPoint>(rd.Points.Count);
                foreach (RiverPersistence.PointData p in rd.Points)
                {
                    float height = p.Height > 0f ? p.Height : waterY + 1f;
                    points.Add(new TerrainRiver.ControlPoint(p.Pos.x, waterY, p.Pos.z, p.Width, height));
                }
                AnimationCurve transparency = rd.TransparencyCurve ?? defaultTransparency ?? AnimationCurve.Constant(0f, 1f, 0f);
                AnimationCurve extinction = rd.ExtinctionCurve ?? defaultExtinction ?? AnimationCurve.Constant(0f, 1f, 0.5f);
                try
                {
                    path.SetPoints(terrain2, points, transparency, extinction, waterY);
                    drawn++;
                }
                catch (Exception ex)
                {
                    Log($"Load: SetPoints failed: {ex.GetType().Name}: {ex.Message}");
                    UnityEngine.Object.Destroy(path.gameObject);
                }
            }
            Log($"Load: drew {drawn} of {rivers.Count} river ribbon(s) from the sidecar ({source} ribbon).");
            return drawn;
        }

        private static void Log(string msg) => RiversRestoredMod.Log.Msg($"[RR][1.2] {msg}");
    }
}
