using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using TerrainGen;
using UnityEngine;

namespace RiversRestored.Patches
{
    /// <summary>
    /// Harmony prefix on TerrainGenerator.PreGenerate() that overrides
    /// riverSettings fields BEFORE the generator's stage pipeline runs.
    ///
    /// PreGenerate is the cleanest hook point: it's a plain void method that
    /// fires on new-map generation before Stage 1 (setup) and well before
    /// Stage 38 (river path generation uses Voronoi). The generator's
    /// riverSettings field is already populated from the game's BuildingData
    /// by this point, so we can read-modify-write safely.
    ///
    /// Does NOT fire on saved-game loads because the save system has its own
    /// deserialization path that doesn't go through PreGenerate. Good — we
    /// only want rivers on new maps.
    /// </summary>
    internal static class RiverSettingsPatch
    {
        // ── Cached TerrainGenerator for the carver to find later ──────────
        // FindObjectOfType<TerrainGenerator> in OnUpdate may return null
        // after generation completes (instance recycled). We cache the
        // reference whenever a hook fires — Stage 38 carrier is reliable.
        public static TerrainGenerator? CachedGenerator { get; private set; }

        /// <summary>Lets OnUpdate's fallback scan hand over the generator it
        /// found, so it doesn't scan again. DoOverride assigns the same
        /// instance when its hooks fire.</summary>
        internal static void AdoptGenerator(TerrainGenerator tg) => CachedGenerator = tg;

        // ── Option 2: stage-injection guards ──────────────────────────────
        // The sliced runtime pipeline (GenSliced_*) skips the river stages
        // entirely. We re-introduce them by piggy-backing on adjacent stages
        // that DO run, then invoking the river methods reflectively.
        //
        // These guards prevent double-firing: if a future game patch starts
        // running Stage 38 / 60 on its own, we'll detect that via the existing
        // Stage38 postfix and skip our injection.
        private static bool _stage38AlreadyRanThisGen = false;
        private static bool _stage60AlreadyRanThisGen = false;
        // Cached reflected MethodInfos for the river stages we're injecting.
        private static MethodInfo? _miStage38;
        private static MethodInfo? _miStage60;

        /// <summary>River CPs cached from the last PREVIEW gen. Preview and
        /// gameplay generate different heightmaps from the same seed (different
        /// CERandom consumption order), so the Voronoi pathfinder often produces
        /// different rivers — or none at all — in gameplay. By caching the
        /// preview's river paths and replaying them into gameplay gen, the user
        /// gets the rivers they approved in preview.</summary>
        private static System.Collections.IList? _cachedPreviewRivers = null;

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            Type tgType = TypeCache.Get("TerrainGen.TerrainGenerator");
            if (tgType == null)
            {
                RiversRestoredMod.Log.Error(
                    "[RR] TerrainGen.TerrainGenerator type not found. Aborting patch.");
                return;
            }

            // Multi-hook strategy: we don't yet know which generation entry
            // point fires at runtime (PreGenerate was a miss). Hook every
            // plausible candidate; the prefix is idempotent (guarded by
            // _alreadyApplied) so multiple fires are harmless. Each logs
            // its own name so we can identify the winner next iteration.
            //
            // Primary candidates, from earliest in the pipeline to latest:
            //   1. PreGenerateShared()              — likely shared prep
            //   2. PreGenerate()                    — vanilla non-sliced prep
            //   3. Generate(bool)                   — main entry (non-sliced)
            //   4. GenerateAsync()                  — async version
            //   5. GenerateAsync_RiverPaths_Stage38 — just before river paths
            //
            // If none fire during new-map gen, the runtime uses GenSliced_*
            // IEnumerator variants; we'll switch to those next round.

            TryPatch(harmony, tgType, "PreGenerateShared",          new Type[0]);
            TryPatch(harmony, tgType, "PreGenerate",                new Type[0]);
            TryPatch(harmony, tgType, "Generate",                   new[] { typeof(bool) });
            TryPatch(harmony, tgType, "GenerateAsync",              new Type[0]);
            TryPatch(harmony, tgType, "GenerateAsync_RiverPaths_Stage38", new Type[0]);

            // ── Postfix on river path stage to see what was produced ──
            try
            {
                MethodInfo stage38 = AccessTools.Method(tgType,
                    "GenerateAsync_RiverPaths_Stage38");
                MethodInfo postStub = typeof(RiverSettingsPatch).GetMethod(
                    nameof(Stage38Postfix), BindingFlags.Static | BindingFlags.NonPublic);
                if (stage38 != null && postStub != null)
                {
                    harmony.Patch(stage38, postfix: new HarmonyMethod(postStub));
                    RiversRestoredMod.Log.Msg(
                        "[RR] Hooked Stage38 POSTFIX (river-paths result inspector)");
                }
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning($"[RR] Stage38 postfix hook failed: {ex.Message}");
            }

            // ── Option 2: Stage-injection postfixes ──────────────────────────
            // Cache MethodInfos for the river stages we'll be invoking
            // manually. If either lookup fails, the injection postfixes
            // bail silently (logged once on miss).
            _miStage38 = AccessTools.Method(tgType, "GenerateAsync_RiverPaths_Stage38",  new Type[0]);
            _miStage60 = AccessTools.Method(tgType, "GenerateAsync_RiverGeometry_Stage60", new Type[0]);
            RiversRestoredMod.Log.Msg(
                $"[RR] Stage-method cache: Stage38={(_miStage38 != null ? "OK" : "MISSING")}  " +
                $"Stage60={(_miStage60 != null ? "OK" : "MISSING")}");

            // ── Stage 60 PREFIX dumper — instance-field state at entry ─────
            // Stage 60's GridTrace NRE'd at offset 0x76. The null is almost
            // certainly an INSTANCE field on TerrainGenerator (not in
            // _generationData, which we already dumped fully populated).
            // Hook a prefix that dumps every instance field so we can find
            // which one is null and either set it ourselves or invoke the
            // missing prerequisite stage.
            try
            {
                if (_miStage60 != null)
                {
                    MethodInfo dumpStub = typeof(RiverSettingsPatch).GetMethod(
                        nameof(Stage60PrefixDumper),
                        BindingFlags.Static | BindingFlags.NonPublic);
                    if (dumpStub != null)
                    {
                        harmony.Patch(_miStage60, prefix: new HarmonyMethod(dumpStub));
                        RiversRestoredMod.Log.Msg(
                            "[RR] Hooked Stage60 PREFIX (instance-field state dumper)");
                    }
                }
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning(
                    $"[RR] Stage60 prefix hook failed: {ex.Message}");
            }

            // Hook postfixes on the carrier stages — these are the void
            // sliced-pipeline stages immediately ADJACENT to the river
            // stages we want to inject. Each carrier was reported to fire
            // during real generation in the prior session.
            //
            //   Stage 37 (PreWater)  fires  →  we then call Stage 38 (RiverPaths)
            //   Stage 50 (Water)     fires  →  we then call Stage 60 (RiverGeometry)
            //
            // Order matters: Stage 38 must run BEFORE the lakes/water at
            // Stage 50, so injecting from Stage 37's postfix gives the
            // river paths a chance to register before water painting.
            // Stage 60 runs AFTER water so river geometry can paint into
            // the established water layer.
            HookCarrier(harmony, tgType, "GenerateAsync_PreWater_Stage37",
                        nameof(InjectStage38Postfix));
            HookCarrier(harmony, tgType, "GenerateAsync_Water_Stage50",
                        nameof(InjectStage60Postfix));

            // ── Late-stage carve hooks ──────────────────────────────────
            // The carver needs Terrain.activeTerrain != null (the Unity
            // Terrain GameObject must be instantiated). That doesn't happen
            // until late in the pipeline. Hook every plausible late stage —
            // first one that fires with a live Terrain wins; carver's
            // _carved guard prevents duplicate runs.
            foreach (var name in new[] {
                "GenerateAsync_RiverGeometry_Stage60",
                "GenerateAsync_Roads_Stage70",
                "GenerateAsync_PaintBiomes_Stage40",
                "GenerateAsync_Paint_Stage90",
                "GenerateAsync_Paint_Stage91",
                "GenerateAsync_Paint_Stage93",
                "GenerateAsync_Trees_Stage95",
                "GenerateAsync_WaterDetails_Stage97",
                "GenerateAsync_Finalize_Stage99"
            })
            {
                HookCarrier(harmony, tgType, name, nameof(LateCarvePostfix));
            }
        }

        /// <summary>
        /// Postfix on a late stage. Tries to carve rivers if Terrain is
        /// available. Safe to fire from many stages — carver bails silently
        /// when Terrain isn't ready, and is guarded against duplicate runs.
        ///
        /// Also dumps waterAreas.Count + ours-count so we can spot which
        /// stage strips our additions (they vanish between Stage 38 add
        /// and save). The __originalMethod parameter is supplied by Harmony
        /// and lets us label which carrier fired.
        /// </summary>
        private static void LateCarvePostfix(TerrainGenerator __instance, MethodBase __originalMethod)
        {
            try
            {
                // Carve only when rivers are enabled — when disabled, RR
                // contributes nothing to the gen, but the preview must
                // still render so the UI doesn't get stuck on
                // "generating" with no image (gen completes successfully,
                // there's just no rivers to carve).
                if (RiversRestoredMod.RiversEnabled?.Value ?? false)
                {
                    LogWaterAreaCount(__instance, __originalMethod?.Name ?? "?");
                    RiverCarver.CarveAllRivers(__instance);
                }

                // Render preview AFTER the (optional) carve so heightnoise
                // reflects the final carved channels and waterAreas is fully
                // populated. No-op when EnableMapPreviewRender is off or
                // already rendered this gen.
                //
                // Skip on save load. FF rebuilds terrain on every save
                // load, which fires this postfix. Without the guard, every
                // load wrote a fresh PNG to UserData/RiversRestored/Previews/
                // — and worse, the carver short-circuits during save load
                // (RestorePending/RestoredThisLoad), so the render
                // captured the terrain pre-river-overlay. Result: a stream
                // of "without rivers" PNGs accumulating per-load.
                if (!IsLoadingSavedMap(__instance))
                {
                    MapPreviewRenderer.TryRender(__instance, __originalMethod?.Name ?? "?");
                }
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] LateCarvePostfix failed: {ex}");
            }
        }

        /// <summary>Tilt <c>_generationData.heightNoise</c> along a chosen
        /// axis so the Voronoi river-pathfinder (Stage 38) statistically
        /// prefers drainage paths in that direction. Bias is computed as a
        /// linear gradient between the "high" and "low" extremes of the
        /// chosen direction, scaled by <see cref="RiversRestoredMod.RiverFlowBiasStrength"/>.
        ///
        /// Subtle by design: 0.4 strength shifts heightNoise by up to ~20%
        /// of map height across the map. Voronoi reads the modified
        /// heightmap and finds drainage along the gradient. Lakes will
        /// also tend to cluster toward the low end (water pools low).
        ///
        /// Has to run BEFORE Stage 38 invokes its pathfinder. Caller is
        /// <see cref="InjectStage38Postfix"/> right before <c>_miStage38.Invoke</c>.
        ///
        /// No-op when RiverFlowBias is None or strength is 0.</summary>
        private static void ApplyRiverFlowBias(TerrainGenerator tg)
        {
            try
            {
                var mode = RiversRestoredMod.RiverFlowBias?.Value ?? RiverFlowBiasMode.None;
                if (mode == RiverFlowBiasMode.None) return;
                float strength = Mathf.Clamp01(RiversRestoredMod.RiverFlowBiasStrength?.Value ?? 0f);
                if (strength <= 0.001f) return;

                var gdField = AccessTools.Field(typeof(TerrainGenerator), "_generationData");
                var gd = gdField?.GetValue(tg);
                if (gd == null) { RiversRestoredMod.Log.Warning("[RR][FlowBias] _generationData null — skipping bias."); return; }
                var hnField = gd.GetType().GetField("heightNoise",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var heightNoise = hnField?.GetValue(gd) as float[,];
                if (heightNoise == null) { RiversRestoredMod.Log.Warning("[RR][FlowBias] heightNoise null — skipping."); return; }

                int w = heightNoise.GetLength(0);
                int h = heightNoise.GetLength(1);
                if (w <= 0 || h <= 0) return;

                // Bias amplitude: 20% of normalized height range at strength
                // 1.0. Linear scale with strength. Empirically this is enough
                // to override most local terrain features without making the
                // tilt visually obvious in screenshots.
                float maxBias = 0.20f * strength;

                // For each direction mode, build a "tilt factor" t(x, z) in
                // [0, 1] where t=0 at the LOW corner/edge and t=1 at the HIGH.
                // Then bias = (t - 0.5) * 2 * maxBias  → range [-maxBias, +maxBias].
                // Add bias to existing heightNoise[x, z] in-place.
                //
                // FF's heightmap-to-screen mapping (verified 2026-05-06 across
                // four iterations of in-game bias testing):
                //   X axis: heightmap x=0 corresponds to screen-east,
                //           x=max corresponds to screen-west. INVERTED.
                //   Z axis: heightmap z=0 corresponds to screen-north,
                //           z=max corresponds to screen-south. INVERTED.
                //
                // BOTH AXES ARE INVERTED relative to the heightmap array
                // indexing. We confirmed this empirically: with both axes
                // left natural, every directional mode produced behavior
                // opposite to its name (e.g. NW_to_SE pooled water in the
                // northern half). Inverting both axes brings observed
                // behavior in line with the mode names.
                //
                // We define fx and fz so that fx=1 maps to screen-east
                // and fz=1 maps to screen-north — the convention the
                // diagonal mode math below assumes.
                for (int x = 0; x < w; x++)
                {
                    for (int z = 0; z < h; z++)
                    {
                        float fx = 1f - (float)x / (w - 1);   // fx=1 → screen east (x inverted)
                        float fz = 1f - (float)z / (h - 1);   // fz=1 → screen north (z inverted)
                        float t;
                        switch (mode)
                        {
                            case RiverFlowBiasMode.NE_to_SW: t = (fx + fz) * 0.5f;       break;
                            case RiverFlowBiasMode.SW_to_NE: t = 1f - (fx + fz) * 0.5f;  break;
                            case RiverFlowBiasMode.NW_to_SE: t = ((1f - fx) + fz) * 0.5f; break;
                            case RiverFlowBiasMode.SE_to_NW: t = 1f - ((1f - fx) + fz) * 0.5f; break;
                            case RiverFlowBiasMode.N_to_S:   t = fz;       break;  // high N (z high), low S
                            case RiverFlowBiasMode.S_to_N:   t = 1f - fz;  break;
                            case RiverFlowBiasMode.E_to_W:   t = fx;       break;  // high E (x high), low W
                            case RiverFlowBiasMode.W_to_E:   t = 1f - fx;  break;
                            default: continue;
                        }
                        float bias = (t - 0.5f) * 2f * maxBias;
                        // Add bias and clamp to [0, 1] so we don't underflow
                        // the height representation.
                        float v = heightNoise[x, z] + bias;
                        if (v < 0f) v = 0f;
                        else if (v > 1f) v = 1f;
                        heightNoise[x, z] = v;
                    }
                }

                RiversRestoredMod.Log.Msg(
                    $"[RR][FlowBias] Applied {mode} bias to heightNoise " +
                    $"({w}x{h}, strength={strength:F2}, maxBias={maxBias:F3}).");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning($"[RR][FlowBias] failed: {ex.Message}");
            }
        }

        /// <summary>Diagnostic: dump current waterAreas.Count + how many
        /// of our tracked river bounds are still present in the list.
        /// Reveals which gen stage strips our additions — the stage where
        /// ours-count drops from N to 0 is the culprit. Gated behind
        /// VerboseDiagnostics; otherwise silent.</summary>
        private static void LogWaterAreaCount(TerrainGenerator tg, string stageName)
        {
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            try
            {
                var gdField = AccessTools.Field(typeof(TerrainGenerator), "_generationData");
                var gd = gdField?.GetValue(tg);
                if (gd == null) return;
                var waField = gd.GetType().GetField("waterAreas",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var was = waField?.GetValue(gd) as System.Collections.IList;
                if (was == null) return;

                int total = was.Count;
                int ours = 0;
                Type? waType = TypeCache.Get("TerrainGen.TerrainGenerator+WaterArea");
                var fMinX = waType?.GetField("minX");
                var fMinZ = waType?.GetField("minZ");
                var fMaxX = waType?.GetField("maxX");
                var fMaxZ = waType?.GetField("maxZ");
                if (fMinX != null && fMinZ != null && fMaxX != null && fMaxZ != null)
                {
                    for (int i = 0; i < was.Count; i++)
                    {
                        var entry = was[i];
                        if (entry == null) continue;
                        int minX = (int)fMinX.GetValue(entry);
                        int minZ = (int)fMinZ.GetValue(entry);
                        int maxX = (int)fMaxX.GetValue(entry);
                        int maxZ = (int)fMaxZ.GetValue(entry);
                        var key = new RiverWaterAreaBuilder.WaterAreaBoundsKey(minX, minZ, maxX, maxZ);
                        if (RiverWaterAreaBuilder.RiverWaterAreaBounds.Contains(key)) ours++;
                    }
                }
                RiversRestoredMod.Log.Msg(
                    $"[RR][StageDump] {stageName}: waterAreas.Count={total}  ours={ours}/" +
                    $"{RiverWaterAreaBuilder.RiverWaterAreaBounds.Count}");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning($"[RR] LogWaterAreaCount failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Helper: hook a postfix on a "carrier" sliced-pipeline stage.
        /// The postfix manually invokes the corresponding river stage
        /// (Stage 38 or 60) that the sliced pipeline normally skips.
        /// </summary>
        private static void HookCarrier(HarmonyLib.Harmony harmony, Type tgType,
                                         string carrierName, string postfixStubName)
        {
            try
            {
                MethodInfo carrier = AccessTools.Method(tgType, carrierName, new Type[0]);
                if (carrier == null)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] Carrier stage not found: {carrierName} — injection disabled.");
                    return;
                }
                MethodInfo stub = typeof(RiverSettingsPatch).GetMethod(
                    postfixStubName, BindingFlags.Static | BindingFlags.NonPublic);
                if (stub == null)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] Injection stub missing: {postfixStubName}");
                    return;
                }
                harmony.Patch(carrier, postfix: new HarmonyMethod(stub));
                RiversRestoredMod.Log.Msg(
                    $"[RR] Hooked carrier {carrierName} → injecting via {postfixStubName}");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning(
                    $"[RR] Carrier hook failed for {carrierName}: {ex.Message}");
            }
        }

        /// <summary>
        /// Postfix on Stage 37 (PreWater). Manually invokes Stage 38
        /// (RiverPaths) — the Voronoi-based river-path generator that the
        /// sliced runtime pipeline skips. Guarded so a vanilla future patch
        /// that re-enables Stage 38 won't double-fire it.
        /// </summary>
        private static void InjectStage38Postfix(TerrainGenerator __instance)
        {
            if (!RiversRestoredMod.RiversEnabled.Value) return;
            if (_miStage38 == null) return;
            if (IsLoadingSavedMap(__instance)) return;
            if (_stage38AlreadyRanThisGen)
            {
                RiversRestoredMod.Log.Msg(
                    "[RR] Stage38 already ran this gen — skipping injection.");
                return;
            }
            try
            {
                RiversRestoredMod.Log.Msg(
                    "[RR] >>> Injecting Stage 38 (RiverPaths) after Stage 37 (PreWater)…");

                bool isPreview = PreviewGenWorker.IsPreviewActive;

                // ── Gameplay gen with cached preview rivers ──
                // Preview and gameplay produce different heightmaps from the
                // same seed (different CERandom consumption), so the Voronoi
                // pathfinder often finds different rivers — or none. Replay
                // the preview's rivers so the user gets what they approved.
                if (!isPreview && _cachedPreviewRivers != null && _cachedPreviewRivers.Count > 0)
                {
                    var tgType2 = __instance.GetType();
                    var gdField2 = tgType2.GetField("_generationData",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var gd2 = gdField2?.GetValue(__instance);
                    var riversField2 = gd2?.GetType().GetField("rivers",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (riversField2 != null && gd2 != null)
                    {
                        // Deep-copy the cached rivers into the gameplay gen's
                        // _generationData.rivers so the carver/WaterPath builder
                        // picks them up exactly as preview generated them.
                        var liveRivers = riversField2.GetValue(gd2) as IList;
                        if (liveRivers != null)
                        {
                            liveRivers.Clear();
                            int totalCps = 0;
                            foreach (var r in _cachedPreviewRivers)
                            {
                                liveRivers.Add(r);
                                var ptsField = r?.GetType().GetField("points",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                var pts = ptsField?.GetValue(r) as IList;
                                totalCps += pts?.Count ?? 0;
                            }
                            // Also initialize riverHeights (Stage 38 normally does this).
                            // The carver needs it. Copy from heightNoise.
                            try
                            {
                                var hnField = gd2.GetType().GetField("heightNoise",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                var hn = hnField?.GetValue(gd2) as float[,];
                                if (hn != null)
                                {
                                    var msField = tgType2.GetField("mapSettings",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    var ms = msField?.GetValue(__instance);
                                    int hmRes = (int)(ms?.GetType().GetField("heightmapResolution")?.GetValue(ms) ?? 512);
                                    var rhField = tgType2.GetField("riverHeights",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (rhField != null)
                                    {
                                        var rh = new float[hmRes, hmRes];
                                        for (int i = 0; i < hmRes; i++)
                                            for (int j = 0; j < hmRes; j++)
                                                rh[j, i] = hn[j, i];
                                        rhField.SetValue(__instance, rh);
                                    }
                                }
                            }
                            catch (Exception rhEx) { RiversRestoredMod.Log.Msg($"[RR] riverHeights init: {rhEx.Message}"); }

                            RiversRestoredMod.Log.Msg(
                                $"[RR] <<< Replayed {_cachedPreviewRivers.Count} cached preview river(s) " +
                                $"({totalCps} total cps) into gameplay gen — skipped Voronoi pathfinder.");
                            _cachedPreviewRivers = null; // consumed
                            goto postStage38;
                        }
                    }
                }

                // ── Apply directional flow bias to heightmap (if cfg set) ──
                // This tilts _generationData.heightNoise so the Voronoi
                // pathfinder finds drainage paths preferentially in the
                // chosen direction. Subtle by default (0.4 strength). Has
                // to run BEFORE Stage 38 invokes its pathfinder.
                ApplyRiverFlowBias(__instance);

                // Coastal Maps: the bias can lift or dip the carved coast; put it
                // back before the river walk so rivers stop at the true shoreline.
                CoastPatches.ReapplyForRivers(__instance);

                _miStage38.Invoke(__instance, null);
                RiversRestoredMod.Log.Msg(
                    "[RR] <<< Stage 38 injection completed without exception.");

                // ── Cache rivers from preview gen for gameplay replay ──
                if (isPreview)
                {
                    try
                    {
                        var tgType3 = __instance.GetType();
                        var gdField3 = tgType3.GetField("_generationData",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var gd3 = gdField3?.GetValue(__instance);
                        var riversField3 = gd3?.GetType().GetField("rivers",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var rivers3 = riversField3?.GetValue(gd3) as IList;
                        if (rivers3 != null && rivers3.Count > 0)
                        {
                            _cachedPreviewRivers = rivers3;
                            int totalCps = 0;
                            foreach (var r in rivers3)
                            {
                                var ptsField = r?.GetType().GetField("points",
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                var pts = ptsField?.GetValue(r) as IList;
                                totalCps += pts?.Count ?? 0;
                            }
                            RiversRestoredMod.Log.Msg(
                                $"[RR] Cached {rivers3.Count} preview river(s) ({totalCps} cps) for gameplay replay.");
                        }
                        else
                        {
                            _cachedPreviewRivers = null;
                        }
                    }
                    catch (Exception cx) { RiversRestoredMod.Log.Msg($"[RR] Preview river cache: {cx.Message}"); }
                }

                postStage38:;

                // ── First WaterArea registration pass (early/visibility) ──
                // FishingManager allocates fish nodes somewhere between
                // Stage 38 and Stage 60, and bases that allocation on what's
                // already in _generationData.waterAreas. If we don't add here,
                // no fish nodes get allocated for our river polygons.
                //
                // Stage 50 (Water) WILL strip these additions when it
                // rebuilds the list — that's what InjectStage60Postfix is
                // for: a SECOND pass at post-Stage-50 timing that re-adds
                // for save persistence. Both passes needed:
                //   Stage 38 add → fish-node allocation visibility
                //   Stage 60 add → survives FF gen rebuild + save serialization
                if (RiversRestoredMod.RiverRegisterAsWaterArea?.Value ?? true)
                {
                    int added = RiverWaterAreaBuilder.BuildAndAddForAllRivers(__instance);
                    if (added > 0)
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR] Registered {added} river polygon(s) as WaterAreas at Stage 38 " +
                            "(early visibility for FishingManager allocation; will be re-added " +
                            "at Stage 60 postfix to survive Stage 50 strip).");
                    }
                }
            }
            catch (Exception ex)
            {
                // Unwrap TargetInvocationException so the inner cause is visible
                Exception inner = (ex is TargetInvocationException tie && tie.InnerException != null)
                    ? tie.InnerException : ex;
                RiversRestoredMod.Log.Error(
                    $"[RR] !!! Stage 38 injection threw: {inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}");
            }
        }

        /// <summary>
        /// Postfix on Stage 50 (Water). Manually invokes Stage 60
        /// (RiverGeometry) — the geometry painter that turns Stage 38's
        /// river paths into actual carved riverbeds + WaterPath visuals.
        /// </summary>
        private static void InjectStage60Postfix(TerrainGenerator __instance)
        {
            if (!RiversRestoredMod.RiversEnabled.Value) return;
            if (_miStage60 == null) return;
            if (IsLoadingSavedMap(__instance)) return;
            if (_stage60AlreadyRanThisGen)
            {
                RiversRestoredMod.Log.Msg(
                    "[RR] Stage60 already ran this gen — skipping injection.");
                return;
            }
            // Stage 60 (RiverGeometry) is what spawns the WaterPath ribbon
            // visuals. If the user disabled ribbons in cfg (perf-saving),
            // skip the invoke entirely — the static water polygon (added
            // below) is independent of the ribbon, so the river still
            // renders, just without the flow animation.
            bool ribbonsEnabled = RiversRestoredMod.EnableRibbonAnimation?.Value ?? true;
            if (ribbonsEnabled)
            {
                try
                {
                    // Preflight: heal the instance fields the sliced pipeline
                    // never initialized. Without this, Stage 60's GridTrace will
                    // NRE on a null waterBiome / cachedAreas / etc.
                    PrepareForStage60(__instance);

                    RiversRestoredMod.Log.Msg(
                        "[RR] >>> Injecting Stage 60 (RiverGeometry) after Stage 50 (Water)…");
                    _miStage60.Invoke(__instance, null);
                    _stage60AlreadyRanThisGen = true;
                    RiversRestoredMod.Log.Msg(
                        "[RR] <<< Stage 60 injection completed without exception.");
                }
                catch (Exception ex)
                {
                    Exception inner = (ex is TargetInvocationException tie && tie.InnerException != null)
                        ? tie.InnerException : ex;
                    // Demoted to Warning — Stage 60 partial-execution gives us
                    // WaterPath visuals + endpoint caps before NREing. The carve
                    // failure is expected; we do that ourselves below.
                    RiversRestoredMod.Log.Warning(
                        $"[RR] Stage 60 partial (expected): {inner.GetType().Name} at {inner.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
                }
            }
            else
            {
                RiversRestoredMod.Log.Msg(
                    "[RR] EnableRibbonAnimation=false — skipping Stage 60 invocation (no flow ribbon, static water plane only).");
                _stage60AlreadyRanThisGen = true;
            }

            // ── CRITICAL: invalidate cachedAreas after our Stage 60 injection.
            //
            // PrepareForStage60 sets _generationData... wait no — it sets
            // TerrainGenerator.cachedAreas to a fresh EMPTY List<WaterAreaInfo>
            // as a defensive heal against Stage 60's GridTrace NRE.
            //
            // FF's TerrainManager.GetAllWaterAreas() is lazy-cached:
            //   if (cachedAreas != null) return cachedAreas;
            //   cachedAreas = new List<WaterAreaInfo>();
            //   foreach (WaterArea waterArea in generationData.waterAreas) { ... }
            // (Assembly-CSharp TerrainManager.GetAllWaterAreas, line 487664)
            //
            // FF never invalidates cachedAreas. So an empty seed sticks: even
            // after Stage 50 rebuilds _generationData.waterAreas with all the
            // real lakes, GetAllWaterAreas returns the empty cached list.
            //
            // The downstream casualty is FishingManager.Initialize:
            //   foreach (var allWaterArea in terrainManager.GetAllWaterAreas())
            //       { ...create FishArea... }
            // (Assembly-CSharp FishingManager.Initialize, line 152267)
            //
            // With cachedAreas empty, this loop iterates ZERO entries — NO
            // FishArea is created for any lake/pond. The riverInfos loop right
            // below it still runs (separate data source), so rivers get fish
            // via the hardcoded-area river path. Result: rivers fish fine,
            // every lake on the map has zero nodes / zero fish.
            //
            // Diagnostic dump that caught this:
            //   fishAreas.Count=5 riverInfos.Count=5
            // — 5 rivers, 0 lake FishAreas, on a map with 30+ vanilla lakes.
            //
            // Fix: null out cachedAreas now that Stage 60 (or its skip path)
            // has finished. The next caller — FishingManager.Initialize, or
            // any rendering subsystem — triggers a fresh rebuild against the
            // real _generationData.waterAreas, which by this point contains
            // both the vanilla lake polygons and our river polygons.
            try
            {
                var caField = __instance.GetType().GetField("cachedAreas",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (caField != null) caField.SetValue(__instance, null);
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning($"[RR] Failed to null cachedAreas post-Stage-60: {ex.Message}");
            }

            // ── Second WaterArea registration pass (post-Stage-50, persistence) ──
            // Stage 50 (Water) rebuilds _generationData.waterAreas from its
            // own data source, stripping our Stage 38 additions. This second
            // pass — at the postfix on Stage 50's carrier, fired AFTER Stage 50
            // body has run — re-adds the polygons so they survive into
            // serialization. Both passes are needed:
            //   Stage 38 add → FishingManager allocates fish nodes during
            //                  the gap between 38 and 50
            //   Stage 60 add → survives FF gen rebuild + save serialization
            //
            // We clear RiverWaterAreaBounds first so the bounds set reflects
            // the new (post-rebuild) polygon shapes, not the stripped Stage 38
            // ones. RiverCpCells stays — cps don't change.
            //
            // ForceWaterPlaneRebuild fires immediately to render water plane
            // meshes at gen-time (Stage 50 already did that pass for the
            // polygons it knew about, but ours just appeared).
            if (RiversRestoredMod.RiverRegisterAsWaterArea?.Value ?? true)
            {
                try
                {
                    RiverWaterAreaBuilder.RiverWaterAreaBounds.Clear();
                    int added = RiverWaterAreaBuilder.BuildAndAddForAllRivers(__instance);
                    if (added > 0)
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR] Re-registered {added} river polygon(s) as WaterAreas POST-Stage-50 " +
                            "(survives FF's gen rebuild — Pangu-pattern timing).");
                        RiverPersistence.ForceWaterPlaneRebuild(__instance);
                    }
                }
                catch (Exception ex)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] Post-Stage-50 WaterArea registration failed: {ex.Message}");
                }
            }

            // Manual carve happens later — see LateCarvePostfix. The carver
            // needs a live Terrain GameObject which doesn't exist until
            // late in the pipeline. We fire from multiple late carriers so
            // whichever one runs first with a real Terrain wins.
        }

        /// <summary>
        /// Postfix on GenerateAsync_RiverPaths_Stage38 — inspects generationData
        /// AFTER the river generator ran. Tells us:
        ///   - how many rivers actually got generated
        ///   - what riversValid is set to
        ///   - any per-river point counts
        /// If rivers count is 0, the validator rejected every candidate.
        /// If rivers count > 0 but no rivers in world, geometry painting is broken.
        /// </summary>
        private static void Stage38Postfix(TerrainGenerator __instance)
        {
            // Mark the generation as having seen Stage 38 fire, so our
            // injection postfix can detect and avoid double-firing.
            // (This must always run — it's a guard, not diagnostic.)
            _stage38AlreadyRanThisGen = true;
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            DumpGenerationDataState(__instance, "Stage38 POST");
            try
            {
                var tgType = __instance.GetType();
                var gdField = tgType.GetField("_generationData",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var gd = gdField?.GetValue(__instance);
                if (gd == null) return;

                var gdType = gd.GetType();
                var riversField = gdType.GetField("rivers",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var rivers = riversField?.GetValue(gd) as System.Collections.IList;
                int count = rivers?.Count ?? -1;

                var validField = gdType.GetField("riversValid",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                bool valid = validField != null && (bool)validField.GetValue(gd);

                RiversRestoredMod.Log.Msg(
                    $"[RR] Stage38 RESULT: rivers.Count = {count}  riversValid = {valid}");

                if (count > 0 && rivers != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        var r = rivers[i];
                        if (r == null) continue;
                        var pointsField = r.GetType().GetField("points",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var pts = pointsField?.GetValue(r) as System.Collections.IList;
                        RiversRestoredMod.Log.Msg(
                            $"[RR]   river[{i}]: {pts?.Count ?? -1} points");
                    }
                }
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning(
                    $"[RR] Stage38Postfix failed: {ex.Message}");
            }
        }

        private static void TryPatch(HarmonyLib.Harmony harmony, Type tgType,
                                      string methodName, Type[] paramTypes)
        {
            try
            {
                MethodInfo method = AccessTools.Method(tgType, methodName, paramTypes);
                if (method == null)
                {
                    RiversRestoredMod.Log.Msg(
                        $"[RR] Skipped hook — method not found: {methodName}");
                    return;
                }

                // Each hook has its own tiny prefix that routes to the shared
                // override function, so logs tell us which one fired.
                string stubName = $"{methodName}Prefix";
                MethodInfo stub = typeof(RiverSettingsPatch).GetMethod(
                    stubName, BindingFlags.Static | BindingFlags.NonPublic);
                if (stub == null)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] Stub {stubName} missing — cannot hook {methodName}");
                    return;
                }

                harmony.Patch(method, prefix: new HarmonyMethod(stub));
                RiversRestoredMod.Log.Msg(
                    $"[RR] Hooked TerrainGenerator.{methodName}");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning(
                    $"[RR] Failed hooking {methodName}: {ex.Message}");
            }
        }

        // ── Named stubs, one per hook, so logs tell us which fired ──────────
        private static void PreGenerateSharedPrefix(TerrainGenerator __instance)
            => DoOverride(__instance, nameof(PreGenerateSharedPrefix));

        private static void PreGeneratePrefix(TerrainGenerator __instance)
            => DoOverride(__instance, nameof(PreGeneratePrefix));

        private static void GeneratePrefix(TerrainGenerator __instance, bool game)
            => DoOverride(__instance, $"{nameof(GeneratePrefix)}(game={game})");

        private static void GenerateAsyncPrefix(TerrainGenerator __instance)
            => DoOverride(__instance, nameof(GenerateAsyncPrefix));

        private static void GenerateAsync_RiverPaths_Stage38Prefix(TerrainGenerator __instance)
        {
            DoOverride(__instance, nameof(GenerateAsync_RiverPaths_Stage38Prefix));
            DumpGenerationDataState(__instance, "Stage38 PRE");
        }

        /// <summary>
        /// Shared override logic. Now fully IDEMPOTENT — checks if the
        /// current RiverSettings values already match our target and
        /// skips silently if so (no logs). Otherwise applies and logs.
        /// This way multiple hooks firing during a gen produce at most
        /// one "applied" log, and successive map generations each get
        /// a fresh application automatically.
        /// </summary>
        private static void DoOverride(TerrainGenerator __instance, string firedFrom)
        {
            try
            {
                if (!RiversRestoredMod.RiversEnabled.Value) return;
                // ALWAYS cache the generator reference, even on save-load.
                // OnUpdate uses this to find the TG for restoration; without
                // this, save-load misses our restoration path entirely.
                CachedGenerator = __instance;
                if (IsLoadingSavedMap(__instance))
                {
                    RiversRestoredMod.Log.Msg($"[RR] {firedFrom} — save-load detected (useSavedMap=true), skipping override.");
                    return;
                }

                // Fresh generation starting — reset the stage-injection guards
                // so InjectStage38Postfix / InjectStage60Postfix will fire
                // exactly once per map gen. This runs on EVERY gen entry
                // (including Pangu-style seed previews that don't change
                // riverSettings between rolls); without this reset the
                // guards persist from the previous gen and subsequent
                // injections get skipped with "Stage38 already ran this gen".
                // Reset FIRST: on FF 1.2 the riverSettings read below threw on
                // every gen (numRivers was removed), which skipped this reset
                // and left every later preview without Stage 38.
                _stage38AlreadyRanThisGen = false;
                _stage60AlreadyRanThisGen = false;
                MapPreviewRenderer.RenderedThisGen = false;
                RiverCarver.ResetGuard();

                // RiverSettings is a NESTED value type on TerrainGenerator.
                // Reading __instance.riverSettings gives us a COPY. Writes to
                // its fields modify that copy, NOT the original. We must
                // write the modified struct BACK via reflection on the parent
                // field. This is the bug we hit for several builds — every
                // run's "Pre" log read 2/40 because our previous "Post" 4/15
                // never made it back to the field.
                var tgType = __instance.GetType();
                var rsField = tgType.GetField("riverSettings",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (rsField == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] riverSettings field not found via reflection.");
                    return;
                }

                // Box the value so we can mutate via reflection (FieldInfo.SetValue
                // on a struct copy boxes it; we then SetValue back to commit).
                object rsBox = rsField.GetValue(__instance);
                if (rsBox == null) return;

                Type rsType = rsBox.GetType();
                bool isStruct = rsType.IsValueType;

                // FF 1.1 keeps the river count in riverSettings.numRivers. FF 1.2
                // removed that field: the count comes from
                // TerrainGenerator.GetNumRivers(), which Ff12Rivers answers with
                // the same setting. Every other field below exists in both.
                FieldInfo? fNumRivers = rsType.GetField("numRivers");
                FieldInfo? fMinPoints = rsType.GetField("minPoints");
                FieldInfo? fMinWidth = rsType.GetField("minWidth");
                FieldInfo? fMaxWidth = rsType.GetField("maxWidth");
                FieldInfo? fMinDepth = rsType.GetField("minDepth");
                FieldInfo? fMaxDepth = rsType.GetField("maxDepth");
                if (fMinPoints == null || fMinWidth == null || fMaxWidth == null ||
                    fMinDepth == null || fMaxDepth == null)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] {firedFrom}: riverSettings lacks a field RR sets — river shape left at game defaults.");
                    return;
                }

                // Compute what we WANT — preset values for NumRivers / MinPoints
                // / MinWidth / MaxWidth (per-biome ribbon width). Depth fields
                // aren't in the preset table since they're FF's vanilla legacy
                // controls; we keep individual cfg behavior for those.
                var effective = RiversRestoredMod.GetEffectiveValues();
                int wantNumRivers = effective.NumRivers;

                // Read current values
                int curNumRivers = fNumRivers != null ? (int)fNumRivers.GetValue(rsBox) : wantNumRivers;
                int curMinPoints = (int)fMinPoints.GetValue(rsBox);
                int curMinWidth = (int)fMinWidth.GetValue(rsBox);
                int curMaxWidth = (int)fMaxWidth.GetValue(rsBox);
                float curMinDepth = (float)fMinDepth.GetValue(rsBox);
                float curMaxDepth = (float)fMaxDepth.GetValue(rsBox);

                int wantMinPoints = effective.MinPoints > 0 ? effective.MinPoints : curMinPoints;
                int wantMinWidth = effective.MinWidth > 0 ? effective.MinWidth : curMinWidth;
                int wantMaxWidth = effective.MaxWidth > 0 ? effective.MaxWidth : curMaxWidth;
                float wantMinDepth = RiversRestoredMod.MinDepth.Value >= 0f
                    ? RiversRestoredMod.MinDepth.Value : curMinDepth;
                float wantMaxDepth = RiversRestoredMod.MaxDepth.Value >= 0f
                    ? RiversRestoredMod.MaxDepth.Value : curMaxDepth;

                // Already matches? Silent no-op for the riverSettings mutation
                // (guards above already reset, so re-previews work).
                if (curNumRivers == wantNumRivers &&
                    curMinPoints == wantMinPoints &&
                    curMinWidth == wantMinWidth &&
                    curMaxWidth == wantMaxWidth &&
                    System.Math.Abs(curMinDepth - wantMinDepth) < 0.01f &&
                    System.Math.Abs(curMaxDepth - wantMaxDepth) < 0.01f)
                {
                    return;
                }

                string numLabel = fNumRivers != null ? curNumRivers.ToString() : "(GetNumRivers)";
                RiversRestoredMod.Log.Msg(
                    $"[RR] {firedFrom}  Pre:  numRivers={numLabel}  minPoints={curMinPoints}  " +
                    $"width={curMinWidth}-{curMaxWidth}  depth={curMinDepth:F2}-{curMaxDepth:F2}  " +
                    $"isValueType={isStruct}");

                // Mutate the box
                fNumRivers?.SetValue(rsBox, wantNumRivers);
                fMinPoints.SetValue(rsBox, wantMinPoints);
                fMinWidth.SetValue(rsBox, wantMinWidth);
                fMaxWidth.SetValue(rsBox, wantMaxWidth);
                fMinDepth.SetValue(rsBox, wantMinDepth);
                fMaxDepth.SetValue(rsBox, wantMaxDepth);

                // CRITICAL: write the box back to the parent field. For
                // structs this commits the change; for classes it's a no-op
                // (rsBox is the same reference). Either way, safe.
                rsField.SetValue(__instance, rsBox);

                // Verify the write actually persisted (struct edge cases)
                object verifyBox = rsField.GetValue(__instance);
                int verifyPoints = (int)fMinPoints.GetValue(verifyBox);

                RiversRestoredMod.Log.Msg(
                    $"[RR] {firedFrom}  Post: numRivers={(fNumRivers != null ? (int)fNumRivers.GetValue(verifyBox) : wantNumRivers)}" +
                    $"{(fNumRivers == null ? " (via GetNumRivers)" : "")}  minPoints={verifyPoints}  " +
                    $"(persistent={(verifyPoints == wantMinPoints)})");

                // ── Mark WaterTypes as valid river endpoints (necessary but not sufficient) ──
                if (RiversRestoredMod.MarkWaterTypesAsRiverEnd.Value)
                    MarkAllWaterTypesAsRiverEnd(__instance);

                // ── One-shot Pond-vs-LakeSmall diagnostic dump ─────────────
                // Exposes every visual-affecting field difference between the
                // two WaterTypes (why PondUseLakeMaterial's material swap alone
                // doesn't fully recolor ponds). VerboseDiagnostics only since
                // v1.8.1: it scans every WaterType asset (~0.4 s) and logs a
                // long field diff.
                if (RiversRestoredMod.VerboseDiagnostics?.Value ?? false)
                    DumpPondVsLakeFields();

                // ── Optional: swap Pond's visual material for LakeSmall's ──
                // Targeted "always-blue water" hack. Pond classification still
                // happens normally (small water bodies still tagged Pond), but
                // the rendering material is replaced so they look like lakes.
                // Side-effects on every Pond in the game session, not just RR.
                if (RiversRestoredMod.PondUseLakeMaterial?.Value ?? false)
                    SwapPondToLakeMaterial(__instance);

                // ── One-shot water/terrain settings dump ──────────────────
                // Reflection-walks every field on waterSettings, riverSettings,
                // baseSettings, mapSettings, biomeSettings, and per-WaterType
                // SO (the WATER_LEVERS.md capture). VerboseDiagnostics only
                // since v1.8.1: ~140 log lines on every player's first gen.
                if (RiversRestoredMod.VerboseDiagnostics?.Value ?? false)
                    DumpWaterSettings(__instance);

                // ── Diagnostic: force terrainType = Coastline ─────────────
                if (RiversRestoredMod.ForceCoastlineTerrain.Value)
                    ForceCoastlineTerrainType();
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] DoOverride ({firedFrom}) failed: {ex}");
            }
        }

        /// <summary>Reset per-generation state on scene reloads.</summary>
        public static void ResetGuard()
        {
            _stage38AlreadyRanThisGen = false;
            _stage60AlreadyRanThisGen = false;
            MapPreviewRenderer.RenderedThisGen = false;
        }

        /// <summary>
        /// Detect "we're loading an existing save, not generating a new map."
        /// _generationData.useSavedMap is set to true when the loader runs the
        /// terrain pipeline to reconstruct visuals from saved data. We MUST
        /// skip all our injections in that case — re-running Stage 38 / 60 /
        /// the carve overwrites correct saved state with new (wrong) data,
        /// which is what causes the post-reload yellow banks.
        /// </summary>
        // Cached reflection handles for IsLoadingSavedMap. This method is
        // called from OnUpdate every frame; the original implementation
        // re-resolved both FieldInfos per call (4 type-table walks/frame).
        // Cached once per process — TerrainGenerator and its _generationData
        // type are stable for the runtime, so cache invalidation isn't needed.
        private static FieldInfo? _gdField;
        private static FieldInfo? _useSavedField;
        private static Type? _gdFieldOwnerType;       // sanity guard
        private static Type? _useSavedFieldOwnerType; // sanity guard

        public static bool IsLoadingSavedMap(TerrainGenerator __instance)
        {
            try
            {
                var instType = __instance.GetType();
                if (_gdField == null || _gdFieldOwnerType != instType)
                {
                    _gdField = instType.GetField("_generationData",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _gdFieldOwnerType = instType;
                }
                var gd = _gdField?.GetValue(__instance);
                if (gd == null) return false;

                var gdType = gd.GetType();
                if (_useSavedField == null || _useSavedFieldOwnerType != gdType)
                {
                    _useSavedField = gdType.GetField("useSavedMap",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _useSavedFieldOwnerType = gdType;
                }
                if (_useSavedField == null) return false;
                return (bool)_useSavedField.GetValue(gd);
            }
            catch { return false; }
        }

        // Track which WaterType assets we've already flipped so we only log once
        private static readonly System.Collections.Generic.HashSet<int> _flippedWaterTypeIds =
            new System.Collections.Generic.HashSet<int>();

        /// <summary>
        /// Forces TerrainGeneratorController.terrainType = Coastline (enum
        /// value 1). Vanilla UI seems to lock all biome themes to Default —
        /// this lets us test whether the Coastline path produces rivers,
        /// which would prove that the inland Default path has a deeper
        /// validation gate (likely elevation gradient).
        /// </summary>
        private static void ForceCoastlineTerrainType()
        {
            try
            {
                Type tgcType = TypeCache.Get("TerrainGeneratorController");
                if (tgcType == null) return;

                var tgc = UnityEngine.Object.FindObjectOfType(tgcType);
                if (tgc == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] TerrainGeneratorController instance not found.");
                    return;
                }

                var ttField = tgcType.GetField("terrainType",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (ttField == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] terrainType field not found on TerrainGeneratorController.");
                    return;
                }

                var current = ttField.GetValue(tgc);
                if (current == null) return;

                // Coastline = 1 (per the FFDataDump enum dump)
                int coastlineValue = 1;
                var coastlineEnum = Enum.ToObject(ttField.FieldType, coastlineValue);

                if (current.ToString() == "Coastline") return; // already correct

                ttField.SetValue(tgc, coastlineEnum);
                RiversRestoredMod.Log.Msg(
                    $"[RR] Forced terrainType: {current} → Coastline");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] ForceCoastlineTerrainType failed: {ex}");
            }
        }

        /// <summary>
        /// Iterates every loaded WaterType ScriptableObject and sets
        /// riverEndPoint = true. This unblocks the Voronoi river validator,
        /// which requires candidate rivers to terminate at a water area
        /// whose waterType has the flag set. In shipped vanilla data, no
        /// WaterType has the flag — that's why setting numRivers alone
        /// produces zero rivers.
        /// </summary>
        private static void MarkAllWaterTypesAsRiverEnd(TerrainGenerator tg)
        {
            try
            {
                Type wtType = TypeCache.Get("TerrainGen.WaterType");
                if (wtType == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] WaterType type not found — cannot mark river endpoints.");
                    return;
                }

                // The generator's own WaterTypes — the only ones it classifies
                // water areas with, so the only ones the river validator checks.
                var allWaterTypes = GeneratorWaterTypes(tg, wtType);
                if (allWaterTypes == null || allWaterTypes.Length == 0)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] No WaterType ScriptableObjects found in loaded assets.");
                    return;
                }

                var rEndField = wtType.GetField("riverEndPoint",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (rEndField == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] WaterType.riverEndPoint field not found.");
                    return;
                }

                int flippedNow = 0;
                int alreadyTrue = 0;
                int alreadySeen = 0;
                foreach (var wt in allWaterTypes)
                {
                    if (wt == null) continue;
                    int id = wt.GetInstanceID();
                    if (_flippedWaterTypeIds.Contains(id)) { alreadySeen++; continue; }
                    _flippedWaterTypeIds.Add(id);

                    bool current = (bool)rEndField.GetValue(wt);
                    if (current) { alreadyTrue++; continue; }

                    rEndField.SetValue(wt, true);
                    flippedNow++;
                    RiversRestoredMod.Log.Msg($"[RR]   ↳ marked {wt.name}.riverEndPoint = true");
                }

                RiversRestoredMod.Log.Msg(
                    $"[RR] WaterType pass: {flippedNow} newly-flipped, " +
                    $"{alreadyTrue} already-true, {alreadySeen} already-seen, " +
                    $"{allWaterTypes.Length} total");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] MarkAllWaterTypesAsRiverEnd failed: {ex}");
            }
        }

        /// <summary>The generator's own WaterTypes: waterSettings.lakeTypes
        /// (Pond, LakeSmall, LakeLarge) plus oceanType. Before v1.8.1 every
        /// caller ran Resources.FindObjectsOfTypeAll instead, 0.35-0.49 s per
        /// call, on every generation and every seed preview. The scan stays
        /// as a fallback for a generator without water settings.</summary>
        private static UnityEngine.Object[] GeneratorWaterTypes(TerrainGenerator? tg, Type wtType)
        {
            var list = new System.Collections.Generic.List<UnityEngine.Object>();
            var ws = tg != null ? tg.waterSettings : null;
            if (ws?.lakeTypes != null)
                foreach (var lt in ws.lakeTypes)
                    if (lt != null && !list.Contains(lt)) list.Add(lt);
            if (ws?.oceanType != null && !list.Contains(ws.oceanType)) list.Add(ws.oceanType);
            if (list.Count > 0) return list.ToArray();
            return UnityEngine.Resources.FindObjectsOfTypeAll(wtType);
        }

        // Tracks whether we've already swapped Pond's material to Lake's
        // for this game session. WaterType is a ScriptableObject — once
        // swapped, the change persists for the rest of the process. No
        // need to re-do per gen.
        private static bool _pondMaterialSwapped = false;

        // Tracks whether the Pond-vs-LakeSmall side-by-side field dump has
        // already fired this process. One-shot diagnostic.
        private static bool _pondVsLakeDumped = false;

        /// <summary>One-shot diagnostic: dumps every field on the Pond and
        /// LakeSmall WaterTypes side-by-side, highlighting fields that
        /// differ. Used to identify which fields beyond waterMaterial/
        /// foamMaterial control the green-vs-blue render difference, so
        /// SwapPondToLakeMaterial can be extended to cover them.
        /// Fires before the swap so we capture original values.</summary>
        private static void DumpPondVsLakeFields()
        {
            if (_pondVsLakeDumped) return;
            try
            {
                Type wtType = TypeCache.Get("TerrainGen.WaterType");
                if (wtType == null) return;
                var allWaterTypes = UnityEngine.Resources.FindObjectsOfTypeAll(wtType);
                if (allWaterTypes == null) return;

                UnityEngine.Object? pond = null;
                UnityEngine.Object? lakeSmall = null;
                foreach (var wt in allWaterTypes)
                {
                    if (wt == null) continue;
                    var name = wt.name ?? "";
                    if (pond == null && name.IndexOf("Pond", StringComparison.OrdinalIgnoreCase) >= 0)
                        pond = wt;
                    else if (lakeSmall == null && name.IndexOf("LakeSmall", StringComparison.OrdinalIgnoreCase) >= 0)
                        lakeSmall = wt;
                }

                if (pond == null || lakeSmall == null)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR][PondVsLake] Could not find both WaterTypes (pond={pond?.name ?? "null"} " +
                        $"lakeSmall={lakeSmall?.name ?? "null"}).");
                    _pondVsLakeDumped = true;
                    return;
                }

                RiversRestoredMod.Log.Msg(
                    $"[RR][PondVsLake] ===== Side-by-side: {pond.name} vs {lakeSmall.name} =====");

                int sameCount = 0, diffCount = 0;
                foreach (var f in wtType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    object? pVal, lVal;
                    try { pVal = f.GetValue(pond); }
                    catch (Exception ex) { pVal = $"<read failed: {ex.Message}>"; }
                    try { lVal = f.GetValue(lakeSmall); }
                    catch (Exception ex) { lVal = $"<read failed: {ex.Message}>"; }

                    string pStr = FormatFieldValue(pVal);
                    string lStr = FormatFieldValue(lVal);

                    bool same = (pVal == null && lVal == null) ||
                                (pVal != null && lVal != null && pVal.Equals(lVal));
                    if (same)
                    {
                        sameCount++;
                        // Don't spam log with all-equal fields; comment out
                        // the next line if you want to verify equality too.
                        // RiversRestoredMod.Log.Msg($"[RR][PondVsLake]   = {f.Name} ({f.FieldType.Name}) = {pStr}");
                    }
                    else
                    {
                        diffCount++;
                        RiversRestoredMod.Log.Msg(
                            $"[RR][PondVsLake]   ≠ {f.Name} ({f.FieldType.Name})\n" +
                            $"[RR][PondVsLake]       Pond  = {pStr}\n" +
                            $"[RR][PondVsLake]       Lake  = {lStr}");
                    }
                }

                RiversRestoredMod.Log.Msg(
                    $"[RR][PondVsLake] ===== Summary: {diffCount} differing field(s), " +
                    $"{sameCount} matching =====");
                _pondVsLakeDumped = true;
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR][PondVsLake] failed: {ex}");
                _pondVsLakeDumped = true;
            }
        }

        /// <summary>Compact human-readable string for a WaterType field's value.</summary>
        private static string FormatFieldValue(object? v)
        {
            if (v == null) return "<null>";
            if (v is UnityEngine.Object uo) return $"{uo.GetType().Name}('{uo.name}')";
            if (v is UnityEngine.Color c) return $"RGBA({c.r:F2},{c.g:F2},{c.b:F2},{c.a:F2})";
            if (v is UnityEngine.AnimationCurve ac) return $"AnimationCurve(keys={ac.length})";
            if (v is System.Collections.ICollection coll) return $"{v.GetType().Name}(count={coll.Count})";
            if (v is bool || v is int || v is float || v is string) return v.ToString();
            // Fallback — best effort. Skip type prefix for primitives, include for complex.
            return v.GetType().IsPrimitive ? v.ToString() : $"{v.GetType().Name}({v})";
        }

        /// <summary>Steal LakeSmall's visual materials and assign them to
        /// the Pond WaterType. Pond classification (small/marshy water
        /// areas) still happens normally, but rendering uses the blue lake
        /// material so the user never sees green pond water. Idempotent —
        /// runs once per process. Side-effects every Pond water body in the
        /// game session, not just RR-tracked rivers.</summary>
        private static void SwapPondToLakeMaterial(TerrainGenerator tg)
        {
            if (_pondMaterialSwapped) return;
            try
            {
                Type wtType = TypeCache.Get("TerrainGen.WaterType");
                if (wtType == null)
                {
                    RiversRestoredMod.Log.Warning("[RR][PondSwap] WaterType type not found.");
                    return;
                }

                var allWaterTypes = GeneratorWaterTypes(tg, wtType);
                if (allWaterTypes == null || allWaterTypes.Length == 0)
                {
                    RiversRestoredMod.Log.Warning("[RR][PondSwap] No WaterType assets found.");
                    return;
                }

                // Find Pond and a Lake source by name. Prefer LakeSmall as
                // the donor (closest size class to ponds). Fall back to any
                // WaterType with "Lake" in the name if LakeSmall is missing.
                UnityEngine.Object? pond = null;
                UnityEngine.Object? lakeSource = null;
                foreach (var wt in allWaterTypes)
                {
                    if (wt == null) continue;
                    var name = wt.name ?? "";
                    if (name.IndexOf("Pond", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (pond == null) pond = wt;
                    }
                    else if (name.IndexOf("LakeSmall", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        lakeSource = wt;  // preferred — exact match
                    }
                    else if (lakeSource == null && name.IndexOf("Lake", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        lakeSource = wt;  // fallback if LakeSmall missing
                    }
                }

                if (pond == null)
                {
                    RiversRestoredMod.Log.Warning("[RR][PondSwap] Pond WaterType not found — nothing to swap.");
                    _pondMaterialSwapped = true;  // don't retry every gen
                    return;
                }
                if (lakeSource == null)
                {
                    RiversRestoredMod.Log.Warning("[RR][PondSwap] No Lake-style WaterType found as donor.");
                    _pondMaterialSwapped = true;
                    return;
                }

                // Walk every field on WaterType. Any field whose name contains
                // "material" gets copied from the Lake donor onto the Pond.
                // Catches waterMaterial, foamMaterial, and any future-added
                // material slots without needing a hardcoded field list.
                int swappedCount = 0;
                foreach (var f in wtType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (f.Name.IndexOf("material", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try
                    {
                        var donorVal = f.GetValue(lakeSource);
                        var oldVal = f.GetValue(pond);
                        f.SetValue(pond, donorVal);
                        var oldName = (oldVal as UnityEngine.Object)?.name ?? "<null>";
                        var newName = (donorVal as UnityEngine.Object)?.name ?? "<null>";
                        RiversRestoredMod.Log.Msg(
                            $"[RR][PondSwap]   Pond.{f.Name}: {oldName} → {newName}");
                        swappedCount++;
                    }
                    catch (Exception fx)
                    {
                        RiversRestoredMod.Log.Warning(
                            $"[RR][PondSwap]   Failed to swap {f.Name}: {fx.Message}");
                    }
                }

                _pondMaterialSwapped = true;
                RiversRestoredMod.Log.Msg(
                    $"[RR][PondSwap] Done. {swappedCount} material field(s) on '{pond.name}' " +
                    $"replaced with values from '{lakeSource.name}'.");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR][PondSwap] failed: {ex}");
            }
        }

        /// <summary>
        /// Heals the TerrainGenerator instance fields the sliced pipeline
        /// leaves null — the ones we identified via Stage60PrefixDumper:
        ///   - waterBiome (TerrainBiome)         → resolved from biomes list
        ///   - cachedAreas (List`1)              → empty list of correct generic type
        ///   - usedText, usedText2 (List`1)      → empty lists
        ///   - generatorThread (left null — threading isn't used here)
        ///
        /// Idempotent: only sets fields that are still null. Safe to call
        /// multiple times if Stage 60 ever fires more than once.
        /// </summary>
        private static void PrepareForStage60(TerrainGenerator __instance)
        {
            try
            {
                Type t = __instance.GetType();

                // ── 1) Resolve waterBiome ─────────────────────────────────
                var waterBiomeField = WalkUpForField(t, "waterBiome");
                if (waterBiomeField != null && waterBiomeField.GetValue(__instance) == null)
                {
                    // Diagnostic: enumerate every loaded TerrainBiome SO with
                    // name + bool fields so we can pick the right one if our
                    // heuristic misses.
                    DumpAllTerrainBiomes();

                    object? wb = FindWaterBiome(__instance, t);
                    if (wb == null)
                    {
                        // Fallback: use defaultBiome to give Stage 60 a
                        // non-null reference. If this gets past the NRE,
                        // we've confirmed waterBiome was the culprit and we
                        // can pick a more appropriate biome from the dump.
                        var defField = WalkUpForField(t, "defaultBiome");
                        wb = defField?.GetValue(__instance);
                        if (wb != null)
                        {
                            RiversRestoredMod.Log.Msg(
                                $"[RR] [Heal] waterBiome — heuristic missed, falling back to defaultBiome = " +
                                $"{(wb as UnityEngine.Object)?.name ?? wb.ToString()}");
                        }
                    }

                    if (wb != null)
                    {
                        waterBiomeField.SetValue(__instance, wb);
                        RiversRestoredMod.Log.Msg(
                            $"[RR] [Heal] waterBiome ← {(wb as UnityEngine.Object)?.name ?? wb.ToString()}");
                    }
                    else
                    {
                        RiversRestoredMod.Log.Warning(
                            "[RR] [Heal] waterBiome could not be resolved at all — even defaultBiome was null.");
                    }
                }

                // ── 2) Initialize null List<T> buffers ────────────────────
                InitNullList(__instance, t, "cachedAreas");
                InitNullList(__instance, t, "usedText");
                InitNullList(__instance, t, "usedText2");

                // ── 3) Resolve generatorThread ────────────────────────────
                // PRIME SUSPECT for the GridTrace NRE — the sliced pipeline
                // never instantiates the threading wrapper, but Stage 60's
                // TraceFunction probably captures `this.generatorThread`.
                HealGeneratorThread(__instance, t);
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] PrepareForStage60 failed: {ex}");
            }
        }

        // Track whether we've already dumped biomes this session — once is enough
        private static bool _dumpedBiomes = false;
        private static bool _dumpedGeneratorThread = false;

        /// <summary>
        /// Try to satisfy a non-null TerrainGenerator.generatorThread. The
        /// sliced runtime pipeline leaves this null (it's the async-thread
        /// wrapper). Stage 60's TraceFunction almost certainly captures it
        /// and NREs when it dereferences a null. Strategy:
        ///   1. Look for an existing TerrainGeneratorThread instance in the
        ///      scene / loaded ScriptableObjects.
        ///   2. If none, try Activator.CreateInstance — works for plain
        ///      classes; will throw for MonoBehaviour/SO (we'll fall back).
        ///   3. If that fails too, try AddComponent (if it's a MonoBehaviour)
        ///      attached to the TerrainGenerator's GameObject.
        /// On success, copy critical fields from __instance into the new
        /// thread wrapper so any captured field references resolve.
        /// </summary>
        private static void HealGeneratorThread(TerrainGenerator __instance, Type tgType)
        {
            try
            {
                var gtField = WalkUpForField(tgType, "generatorThread");
                if (gtField == null) return;
                if (gtField.GetValue(__instance) != null) return;

                Type gtType = gtField.FieldType;

                // One-time structure dump so we know what we're dealing with
                if (!_dumpedGeneratorThread)
                {
                    _dumpedGeneratorThread = true;
                    DumpType("TerrainGeneratorThread", gtType);
                }

                // Strategy 1: existing instance in loaded objects
                object? gt = null;
                try
                {
                    var existing = UnityEngine.Resources.FindObjectsOfTypeAll(gtType);
                    if (existing != null && existing.Length > 0)
                    {
                        gt = existing[0];
                        RiversRestoredMod.Log.Msg(
                            $"[RR] [Heal] generatorThread ← existing instance ({existing.Length} found)");
                    }
                }
                catch (Exception ex)
                {
                    RiversRestoredMod.Log.Warning(
                        $"[RR] FindObjectsOfTypeAll(TerrainGeneratorThread) failed: {ex.Message}");
                }

                // Strategy 2: Activator.CreateInstance (plain class)
                if (gt == null && !typeof(UnityEngine.Object).IsAssignableFrom(gtType))
                {
                    try
                    {
                        gt = Activator.CreateInstance(gtType);
                        RiversRestoredMod.Log.Msg(
                            "[RR] [Heal] generatorThread ← Activator.CreateInstance (new plain instance)");
                    }
                    catch (Exception ex)
                    {
                        RiversRestoredMod.Log.Warning(
                            $"[RR] Activator.CreateInstance(TerrainGeneratorThread) failed: {ex.Message}");
                    }
                }

                // Strategy 2b: try a single-arg ctor (TerrainGenerator owner)
                if (gt == null && !typeof(UnityEngine.Object).IsAssignableFrom(gtType))
                {
                    try
                    {
                        var ctor = gtType.GetConstructor(
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                            null, new[] { tgType }, null);
                        if (ctor != null)
                        {
                            gt = ctor.Invoke(new object[] { __instance });
                            RiversRestoredMod.Log.Msg(
                                "[RR] [Heal] generatorThread ← single-arg ctor(TerrainGenerator)");
                        }
                    }
                    catch (Exception ex)
                    {
                        Exception inner = (ex is TargetInvocationException tie && tie.InnerException != null)
                            ? tie.InnerException : ex;
                        RiversRestoredMod.Log.Warning(
                            $"[RR] ctor(TerrainGenerator) failed: {inner.GetType().Name}: {inner.Message}");
                    }
                }

                // Strategy 2c: GetUninitializedObject — bypasses ctor entirely
                // so no Thread is started / ManualResetEvent allocated. We just
                // need a non-null reference whose `owner` resolves back to us.
                if (gt == null && !typeof(UnityEngine.Object).IsAssignableFrom(gtType))
                {
                    try
                    {
                        gt = System.Runtime.Serialization.FormatterServices
                            .GetUninitializedObject(gtType);
                        RiversRestoredMod.Log.Msg(
                            "[RR] [Heal] generatorThread ← GetUninitializedObject (no ctor)");
                    }
                    catch (Exception ex)
                    {
                        RiversRestoredMod.Log.Warning(
                            $"[RR] GetUninitializedObject(TerrainGeneratorThread) failed: {ex.Message}");
                    }
                }

                // Strategy 3: AddComponent (MonoBehaviour)
                if (gt == null && typeof(UnityEngine.Component).IsAssignableFrom(gtType))
                {
                    try
                    {
                        var go = (__instance is UnityEngine.Component c) ? c.gameObject : null;
                        if (go != null)
                        {
                            gt = go.AddComponent(gtType);
                            RiversRestoredMod.Log.Msg(
                                "[RR] [Heal] generatorThread ← AddComponent on TerrainGenerator GO");
                        }
                    }
                    catch (Exception ex)
                    {
                        RiversRestoredMod.Log.Warning(
                            $"[RR] AddComponent(TerrainGeneratorThread) failed: {ex.Message}");
                    }
                }

                if (gt == null)
                {
                    RiversRestoredMod.Log.Warning(
                        "[RR] [Heal] generatorThread could not be satisfied by any strategy.");
                    return;
                }

                // If TerrainGeneratorThread carries field references back to
                // its parent generator (e.g. a `generator` or `parent` field),
                // wire them now so any captured reference resolves.
                foreach (var refName in new[] { "generator", "terrainGenerator", "parent", "owner", "tg" })
                {
                    var rf = gt.GetType().GetField(refName,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (rf != null && rf.FieldType.IsAssignableFrom(tgType) &&
                        rf.GetValue(gt) == null)
                    {
                        rf.SetValue(gt, __instance);
                        RiversRestoredMod.Log.Msg(
                            $"[RR] [Heal]   wired generatorThread.{refName} ← __instance");
                    }
                }

                gtField.SetValue(__instance, gt);
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] HealGeneratorThread failed: {ex}");
            }
        }

        /// <summary>One-shot structure dump — every field of a type and its base.</summary>
        private static void DumpType(string label, Type t)
        {
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            try
            {
                RiversRestoredMod.Log.Msg($"[RR] ===== [TypeDump] {label} = {t.FullName} =====");
                Type? walker = t;
                while (walker != null && walker != typeof(object) &&
                       walker != typeof(UnityEngine.MonoBehaviour) &&
                       walker != typeof(UnityEngine.Behaviour) &&
                       walker != typeof(UnityEngine.Component) &&
                       walker != typeof(UnityEngine.ScriptableObject) &&
                       walker != typeof(UnityEngine.Object))
                {
                    foreach (var f in walker.GetFields(BindingFlags.Public | BindingFlags.NonPublic |
                                                        BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR]   {walker.Name}::{f.Name} ({f.FieldType.Name})");
                    }
                    walker = walker.BaseType;
                }
                RiversRestoredMod.Log.Msg("[RR] ===== [TypeDump] end =====");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] DumpType({label}) failed: {ex}");
            }
        }

        /// <summary>
        /// One-shot diagnostic: enumerate every TerrainBiome ScriptableObject
        /// loaded into memory, with its name and every bool field. Helps us
        /// identify which biome should be used as waterBiome and why our
        /// heuristic missed.
        /// </summary>
        private static void DumpAllTerrainBiomes()
        {
            if (_dumpedBiomes) return;
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            _dumpedBiomes = true;
            try
            {
                Type? biomeType = TypeCache.Get("TerrainGen.TerrainBiome");
                if (biomeType == null)
                {
                    RiversRestoredMod.Log.Warning("[RR] [BiomeDump] TerrainGen.TerrainBiome type not found");
                    return;
                }
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(biomeType);
                if (all == null)
                {
                    RiversRestoredMod.Log.Warning("[RR] [BiomeDump] Resources.FindObjectsOfTypeAll returned null");
                    return;
                }
                RiversRestoredMod.Log.Msg(
                    $"[RR] ===== [BiomeDump] {all.Length} TerrainBiome instances =====");

                // Find all bool fields on TerrainBiome (declared + inherited)
                var boolFields = new System.Collections.Generic.List<FieldInfo>();
                Type? walker = biomeType;
                while (walker != null && walker != typeof(object) &&
                       walker != typeof(UnityEngine.ScriptableObject) &&
                       walker != typeof(UnityEngine.Object))
                {
                    foreach (var f in walker.GetFields(BindingFlags.Public | BindingFlags.NonPublic |
                                                        BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    {
                        if (f.FieldType == typeof(bool)) boolFields.Add(f);
                    }
                    walker = walker.BaseType;
                }

                foreach (var b in all)
                {
                    if (b == null) continue;
                    string name = (b as UnityEngine.Object)?.name ?? b.ToString() ?? "<no-name>";
                    var sb = new System.Text.StringBuilder();
                    sb.Append("[RR]   ");
                    sb.Append(name);
                    sb.Append(" :");
                    foreach (var bf in boolFields)
                    {
                        try
                        {
                            bool v = (bool)bf.GetValue(b);
                            if (v) { sb.Append(" "); sb.Append(bf.Name); sb.Append("=true"); }
                        }
                        catch { }
                    }
                    RiversRestoredMod.Log.Msg(sb.ToString());
                }
                RiversRestoredMod.Log.Msg("[RR] ===== [BiomeDump] end =====");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] DumpAllTerrainBiomes failed: {ex}");
            }
        }

        // One-shot guard for the water-settings dump. Set the first time
        // DumpWaterSettings() runs in this process; subsequent calls early-out.
        private static bool _dumpedWaterSettings = false;

        /// <summary>
        /// One-shot reflection dump of every water/terrain-related settings
        /// field reachable from TerrainGenerator. Output is grouped by source
        /// struct/SO and uses the [RR][WaterDump] log prefix so the user can
        /// grep cleanly.
        ///
        /// Targets walked:
        ///   • TerrainGenerator.waterSettings  (lake/pond gen knobs)
        ///   • TerrainGenerator.riverSettings  (river-side knobs)
        ///   • TerrainGenerator.baseSettings   (scaling/noise)
        ///   • TerrainGenerator.mapSettings    (map dimensions)
        ///   • TerrainGenerator.biomeSettings  (if present — biome-tuned water)
        ///   • Per-WaterType SO in waterSettings.lakeTypes
        ///
        /// Output supports the WATER_LEVERS.md doc — captures the canonical
        /// list of every reachable knob so we can decide which to expose as
        /// new MelonPreferences entries in a follow-up planning round.
        /// </summary>
        private static void DumpWaterSettings(TerrainGenerator tg)
        {
            if (_dumpedWaterSettings) return;
            if (tg == null) return;
            _dumpedWaterSettings = true;

            try
            {
                Type tgType = tg.GetType();
                RiversRestoredMod.Log.Msg(
                    "[RR][WaterDump] ===== begin (one-shot, gen-entry) =====");
                RiversRestoredMod.Log.Msg(
                    $"[RR][WaterDump] TerrainGenerator type: {tgType.FullName}");

                // Walk the named settings structs/objects on TG.
                string[] settingsFields = new[]
                {
                    "waterSettings",
                    "riverSettings",
                    "baseSettings",
                    "mapSettings",
                    "biomeSettings",
                };

                foreach (var fieldName in settingsFields)
                {
                    var f = WalkUpForField(tgType, fieldName);
                    if (f == null)
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR][WaterDump] {fieldName}: <field not present on TerrainGenerator>");
                        continue;
                    }
                    object val;
                    try { val = f.GetValue(tg); }
                    catch (Exception ex)
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR][WaterDump] {fieldName}: <GetValue failed: {ex.Message}>");
                        continue;
                    }
                    DumpSettingsObject(fieldName, val, f.FieldType);
                }

                // WaterType list — dump each entry's serialized fields.
                DumpWaterTypes(tg, tgType);

                RiversRestoredMod.Log.Msg(
                    "[RR][WaterDump] ===== end =====");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error(
                    $"[RR][WaterDump] failed: {ex}");
            }
        }

        /// <summary>
        /// Dump every public + non-public instance field on the given
        /// settings object. Walks the inheritance chain. For nested object
        /// references, logs type + ToString() rather than recursing
        /// unboundedly. AnimationCurves are summarized by key count only.
        /// Arrays/lists are summarized as (count + first-3-element types).
        /// </summary>
        private static void DumpSettingsObject(string label, object obj, Type declaredType)
        {
            if (obj == null)
            {
                RiversRestoredMod.Log.Msg(
                    $"[RR][WaterDump] {label}: <null> (declared type {declaredType.FullName})");
                return;
            }
            Type actual = obj.GetType();
            RiversRestoredMod.Log.Msg(
                $"[RR][WaterDump] ----- {label} ({actual.FullName}) -----");

            Type? walker = actual;
            int totalFields = 0;
            while (walker != null && walker != typeof(object) &&
                   walker != typeof(UnityEngine.MonoBehaviour) &&
                   walker != typeof(UnityEngine.Behaviour) &&
                   walker != typeof(UnityEngine.Component) &&
                   walker != typeof(UnityEngine.ScriptableObject) &&
                   walker != typeof(UnityEngine.Object))
            {
                foreach (var f in walker.GetFields(BindingFlags.Public | BindingFlags.NonPublic |
                                                    BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    totalFields++;
                    string repr = SafeRepr(f, obj);
                    RiversRestoredMod.Log.Msg(
                        $"[RR][WaterDump]   {walker.Name}::{f.Name} : {f.FieldType.Name} = {repr}");
                }
                walker = walker.BaseType;
            }
            if (totalFields == 0)
                RiversRestoredMod.Log.Msg($"[RR][WaterDump]   <no instance fields>");
        }

        /// <summary>
        /// Read a single field's value into a short loggable string. Handles
        /// nulls, primitives, AnimationCurves (key count), arrays/lists
        /// (count + element type), and UnityEngine.Object (name + type).
        /// Falls through to ToString() for anything else.
        /// </summary>
        private static string SafeRepr(FieldInfo f, object owner)
        {
            try
            {
                object val = f.GetValue(owner);
                if (val == null) return "<null>";

                if (val is AnimationCurve ac)
                    return $"<AnimationCurve keys={ac.keys?.Length ?? 0}>";

                if (val is System.Collections.ICollection coll)
                {
                    int count = coll.Count;
                    string elemType = "?";
                    foreach (var e in coll) { if (e != null) { elemType = e.GetType().Name; break; } }
                    return $"<{val.GetType().Name} count={count} elemType={elemType}>";
                }

                if (val is UnityEngine.Object uo)
                    return $"<{val.GetType().Name} name='{uo.name}'>";

                Type t = val.GetType();
                if (t.IsPrimitive || t == typeof(string) || t.IsEnum)
                    return val.ToString();

                // Struct or other reference — show type + ToString
                return $"<{t.Name}> {val.ToString()}";
            }
            catch (Exception ex)
            {
                return $"<read-failed: {ex.Message}>";
            }
        }

        /// <summary>
        /// Dump every WaterType ScriptableObject reachable from
        /// waterSettings.lakeTypes. Each WaterType controls per-type render
        /// properties (color, transparency, riverEndPoint flag, etc.) and
        /// may also expose lake/pond gen knobs we don't currently see.
        /// </summary>
        private static void DumpWaterTypes(TerrainGenerator tg, Type tgType)
        {
            try
            {
                var wsField = WalkUpForField(tgType, "waterSettings");
                if (wsField == null) return;
                object ws = wsField.GetValue(tg);
                if (ws == null) return;

                var ltField = WalkUpForField(ws.GetType(), "lakeTypes");
                if (ltField == null)
                {
                    RiversRestoredMod.Log.Msg(
                        "[RR][WaterDump] waterSettings.lakeTypes: <field not found>");
                    return;
                }
                if (!(ltField.GetValue(ws) is System.Collections.IEnumerable lakeTypes))
                {
                    RiversRestoredMod.Log.Msg(
                        "[RR][WaterDump] waterSettings.lakeTypes: <not enumerable>");
                    return;
                }

                int idx = 0;
                foreach (var wt in lakeTypes)
                {
                    if (wt == null)
                    {
                        RiversRestoredMod.Log.Msg(
                            $"[RR][WaterDump] lakeTypes[{idx}]: <null>");
                        idx++;
                        continue;
                    }
                    string label = $"lakeTypes[{idx}]";
                    if (wt is UnityEngine.Object uo)
                        label += $" '{uo.name}'";
                    DumpSettingsObject(label, wt, wt.GetType());
                    idx++;
                }
                if (idx == 0)
                    RiversRestoredMod.Log.Msg(
                        "[RR][WaterDump] lakeTypes: <empty>");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error(
                    $"[RR][WaterDump] DumpWaterTypes failed: {ex}");
            }
        }

        /// <summary>
        /// Find a TerrainBiome that represents water — first by inspecting
        /// the existing `biomes` collection on the generator, then by
        /// scanning loaded ScriptableObjects. Match heuristic: a `bool`
        /// field/property called `isWater` (or similar) being true, OR a
        /// name containing "Water" (case-insensitive).
        /// </summary>
        private static bool _waterBiomeScanDone = false;
        private static UnityEngine.Object? _waterBiomeScanResult;

        private static object? FindWaterBiome(TerrainGenerator __instance, Type tgType)
        {
            try
            {
                // First: walk __instance.biomes (TerrainBiomeList), looking for an entry
                var biomesField = WalkUpForField(tgType, "biomes");
                var biomes = biomesField?.GetValue(__instance);
                if (biomes != null)
                {
                    // TerrainBiomeList likely has a public IList field/prop with the entries.
                    // Try common shapes: a `list` or `biomes` IEnumerable.
                    foreach (var name in new[] { "list", "biomes", "items", "all" })
                    {
                        var listField = biomes.GetType().GetField(name,
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        var listVal = listField?.GetValue(biomes) as System.Collections.IEnumerable;
                        if (listVal == null) continue;
                        foreach (var entry in listVal)
                        {
                            if (LooksLikeWaterBiome(entry)) return entry;
                        }
                    }
                }

                // Second: scan all loaded TerrainBiome ScriptableObjects. The
                // scan costs ~0.4 s and has missed in every logged gen (the
                // caller then falls back to defaultBiome), so its result is
                // kept for the process (v1.8.1) and only redone if a found
                // biome has since been unloaded.
                // A genuine miss is a null reference; a found biome Unity has
                // since destroyed compares == null through Unity's operator.
                if (_waterBiomeScanDone &&
                    (ReferenceEquals(_waterBiomeScanResult, null) || _waterBiomeScanResult != null))
                    return _waterBiomeScanResult;
                _waterBiomeScanDone = true;
                _waterBiomeScanResult = null;
                Type? biomeType = TypeCache.Get("TerrainGen.TerrainBiome");
                if (biomeType != null)
                {
                    var all = UnityEngine.Resources.FindObjectsOfTypeAll(biomeType);
                    if (all != null)
                    {
                        foreach (var b in all)
                        {
                            if (LooksLikeWaterBiome(b)) { _waterBiomeScanResult = b; return b; }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning($"[RR] FindWaterBiome failed: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Heuristic: TerrainBiome is "water" if it has an isWater-style flag
        /// set, or its name/ToString mentions Water/River/Lake.
        /// </summary>
        private static bool LooksLikeWaterBiome(object? biome)
        {
            if (biome == null) return false;
            try
            {
                Type bt = biome.GetType();
                // Check bool fields named like isWater, water, riverBiome
                foreach (var fn in new[] { "isWater", "water", "isRiverBiome", "riverBiome", "isLakeBiome" })
                {
                    var f = bt.GetField(fn,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(biome) == true)
                        return true;
                }
                // Fall back to name match
                string n = (biome as UnityEngine.Object)?.name ?? biome.ToString() ?? "";
                if (string.IsNullOrEmpty(n)) return false;
                string lower = n.ToLowerInvariant();
                return lower.Contains("water") || lower.Contains("river") ||
                       lower.Contains("lake")  || lower.Contains("pond");
            }
            catch { return false; }
        }

        /// <summary>
        /// Walk the inheritance chain looking for a field, since some
        /// TerrainGenerator fields live on a base class.
        /// </summary>
        private static FieldInfo? WalkUpForField(Type t, string fieldName)
        {
            Type? walker = t;
            while (walker != null && walker != typeof(object))
            {
                var f = walker.GetField(fieldName,
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f;
                walker = walker.BaseType;
            }
            return null;
        }

        /// <summary>
        /// If `fieldName` is a List`1 currently null on the instance,
        /// allocate an empty list of the correct generic type and assign.
        /// </summary>
        private static void InitNullList(TerrainGenerator __instance, Type tgType, string fieldName)
        {
            try
            {
                var f = WalkUpForField(tgType, fieldName);
                if (f == null) return;
                if (f.GetValue(__instance) != null) return;
                if (!f.FieldType.IsGenericType) return;
                var inst = Activator.CreateInstance(f.FieldType);
                f.SetValue(__instance, inst);
                RiversRestoredMod.Log.Msg(
                    $"[RR] [Heal] {fieldName} ← new {f.FieldType.Name}");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Warning(
                    $"[RR] InitNullList({fieldName}) failed: {ex.Message}");
            }
        }

        /// <summary>
        /// PREFIX on Stage 60 (RiverGeometry). Dumps every instance field of
        /// TerrainGenerator so we can identify which field is null when
        /// GridTrace tries to dereference it. Looks especially for:
        ///   - Heightmap/buffer arrays (likely sized 0,0 or null)
        ///   - Unity Terrain references (_terrain, _terrainData)
        ///   - Delegate/Func fields (TraceFunction, etc.)
        ///   - Any List/Array that's null when a populated one is expected
        /// </summary>
        private static void Stage60PrefixDumper(TerrainGenerator __instance)
        {
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            try
            {
                Type t = __instance.GetType();
                RiversRestoredMod.Log.Msg(
                    $"[RR] ===== [Stage60 PRE — instance fields] {t.FullName} =====");

                int fieldCount = 0;
                int nullCount = 0;
                Type? walker = t;
                while (walker != null && walker != typeof(object) &&
                       walker != typeof(UnityEngine.MonoBehaviour) &&
                       walker != typeof(UnityEngine.Behaviour) &&
                       walker != typeof(UnityEngine.Component) &&
                       walker != typeof(UnityEngine.Object))
                {
                    var fields = walker.GetFields(
                        BindingFlags.Public | BindingFlags.NonPublic |
                        BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    foreach (var f in fields)
                    {
                        // Skip the big _generationData — we dump that separately
                        if (f.Name == "_generationData") continue;
                        fieldCount++;
                        object? v = null;
                        try { v = f.GetValue(__instance); } catch { }
                        string summary = SummarizeFieldValue(f.FieldType, v);
                        bool isNull = (v == null);
                        if (isNull) nullCount++;
                        // Highlight nulls with a marker so they're easy to scan for
                        string prefix = isNull ? "[RR] !!" : "[RR]   ";
                        RiversRestoredMod.Log.Msg(
                            $"{prefix} {f.Name} ({f.FieldType.Name}) = {summary}");
                    }
                    walker = walker.BaseType;
                }
                RiversRestoredMod.Log.Msg(
                    $"[RR] ===== [Stage60 PRE] {fieldCount} fields, {nullCount} NULL =====");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] Stage60PrefixDumper failed: {ex}");
            }
        }

        /// <summary>
        /// Reflective state dumper for `TerrainGenerator._generationData`.
        /// Logs every field's name, type, and a one-liner summary of its
        /// value (counts for collections, dimensions for arrays, ToString
        /// for primitives). The goal is to identify which prerequisite
        /// data structures (Voronoi points, heightmap, lake areas, etc.)
        /// are populated when Stage 38 enters — and which aren't.
        ///
        /// Called as a Stage38 PRE/POST snapshot pair so we can diff what
        /// Stage 38 actually consumed.
        /// </summary>
        private static void DumpGenerationDataState(TerrainGenerator __instance, string label)
        {
            if (!(RiversRestoredMod.VerboseDiagnostics?.Value ?? false)) return;
            try
            {
                var tgType = __instance.GetType();
                var gdField = tgType.GetField("_generationData",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (gdField == null)
                {
                    RiversRestoredMod.Log.Warning($"[RR] [{label}] _generationData field missing");
                    return;
                }
                var gd = gdField.GetValue(__instance);
                if (gd == null)
                {
                    RiversRestoredMod.Log.Warning($"[RR] [{label}] _generationData VALUE IS NULL");
                    return;
                }

                var gdType = gd.GetType();
                RiversRestoredMod.Log.Msg($"[RR] ===== [{label}] {gdType.FullName} =====");

                // Walk all fields (declared on this type and inherited).
                Type t = gdType;
                int totalFields = 0;
                while (t != null && t != typeof(object))
                {
                    var fields = t.GetFields(BindingFlags.Public | BindingFlags.NonPublic |
                                              BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    foreach (var f in fields)
                    {
                        totalFields++;
                        string fn = f.Name;
                        Type ft = f.FieldType;
                        object? fv = null;
                        try { fv = f.GetValue(gd); } catch { }

                        string summary = SummarizeFieldValue(ft, fv);
                        RiversRestoredMod.Log.Msg($"[RR]   {fn} ({ft.Name}) = {summary}");
                    }
                    t = t.BaseType;
                }
                RiversRestoredMod.Log.Msg(
                    $"[RR] ===== [{label}] {totalFields} fields total =====");
            }
            catch (Exception ex)
            {
                RiversRestoredMod.Log.Error($"[RR] DumpGenerationDataState({label}) failed: {ex}");
            }
        }

        /// <summary>
        /// Render a field's value as a short one-liner. For collections we
        /// report Count; for arrays we report Length and rank; for nulls
        /// "null"; otherwise ToString (truncated).
        /// </summary>
        private static string SummarizeFieldValue(Type ft, object? fv)
        {
            if (fv == null) return "null";

            // Arrays
            if (fv is Array arr)
            {
                if (arr.Rank == 1)
                    return $"Array[{arr.Length}]";
                var dims = new System.Text.StringBuilder("Array[");
                for (int d = 0; d < arr.Rank; d++)
                {
                    if (d > 0) dims.Append(",");
                    dims.Append(arr.GetLength(d));
                }
                dims.Append("]");
                return dims.ToString();
            }

            // Collections (List<T>, etc.) implementing ICollection
            if (fv is System.Collections.ICollection coll)
                return $"{ft.Name}(Count={coll.Count})";

            // Generic IEnumerable that isn't ICollection — count via foreach
            if (fv is System.Collections.IEnumerable en && !(fv is string))
            {
                int c = 0;
                foreach (var _ in en) c++;
                return $"{ft.Name}(enum-Count={c})";
            }

            // Primitive / value types — print the value
            string s = fv.ToString() ?? "null";
            if (s.Length > 80) s = s.Substring(0, 80) + "…";
            return s;
        }
    }
}
