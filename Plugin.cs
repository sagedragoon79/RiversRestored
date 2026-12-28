using System.Linq;
using HarmonyLib;
using MelonLoader;

// ─────────────────────────────────────────────────────────────────────────────
//  Rivers Restored v1.3.0
//
//  Discovery: Farthest Frontier ships with a COMPLETE river generation system
//  that simply isn't active on shipped maps. The Voronoi-based path generator,
//  geometry painter, and runtime WaterPath rendering all exist in
//  Assembly-CSharp.dll but never fire because `numRivers` is (likely) 0 on
//  shipped game data.
//
//  This mod overrides TerrainGenerator.riverSettings during the PreGenerate
//  phase of map creation, setting numRivers to a configured value so the
//  vanilla pipeline spawns actual rivers.
//
//  IMPORTANT: only works on NEW maps (generation-time only). Existing saves
//  are unaffected.
//
//  Compatibility: stacks with Warden of the Wilds (rivers = automatic
//  Angler / Creeler fishing bonuses since FishingManager.FindRivers /
//  IsInRiver are already wired into vanilla fishing shacks).
// ─────────────────────────────────────────────────────────────────────────────

[assembly: MelonInfo(typeof(RiversRestored.RiversRestoredMod), "Rivers Restored", RiversRestored.RiversRestoredMod.Version, "SageDragoon")]
[assembly: MelonGame("Crate Entertainment", "Farthest Frontier")]

namespace RiversRestored
{
    /// <summary>Directional bias for river drainage paths. When set to
    /// anything except <see cref="None"/>, the heightmap is subtly tilted
    /// at gen time before Stage 38's Voronoi pathfinder runs, so rivers
    /// statistically prefer flowing from the named "high" corner toward
    /// the named "low" corner. Strength is controlled by
    /// <see cref="RiversRestoredMod.RiverFlowBiasStrength"/>.</summary>
    public enum RiverFlowBiasMode
    {
        /// <summary>No bias — pure Voronoi seed-driven directions (default).</summary>
        None,
        /// <summary>High in NE, low in SW. Rivers flow from northeast to southwest.</summary>
        NE_to_SW,
        /// <summary>High in NW, low in SE. Rivers flow from northwest to southeast.</summary>
        NW_to_SE,
        /// <summary>High in SW, low in NE. Rivers flow from southwest to northeast.</summary>
        SW_to_NE,
        /// <summary>High in SE, low in NW. Rivers flow from southeast to northwest.</summary>
        SE_to_NW,
        /// <summary>High in N, low in S. Rivers flow from north to south.</summary>
        N_to_S,
        /// <summary>High in S, low in N. Rivers flow from south to north.</summary>
        S_to_N,
        /// <summary>High in E, low in W. Rivers flow from east to west.</summary>
        E_to_W,
        /// <summary>High in W, low in E. Rivers flow from west to east.</summary>
        W_to_E,
    }

    /// <summary>Preset bundles for river generation, named to match the
    /// map biomes available in Farthest Frontier's New Game UI. Selected via
    /// <see cref="RiversRestoredMod.RiverPreset"/> in the cfg / in-game
    /// settings. When set to anything other than <see cref="Custom"/>, the
    /// preset's values override the individual granular cfg entries at
    /// gen time.</summary>
    public enum RiverPresetMode
    {
        /// <summary>Use the individual granular cfg values directly. Pick this
        /// if you want full manual control over every slider.</summary>
        Custom,
        /// <summary>Balanced rolling-terrain biome. Default choice for most
        /// players; produces medium-length winding rivers with clean banks.</summary>
        IdyllicValley,
        /// <summary>Flat biome with many ponds. Aggressively lowers
        /// MinPoints so short Voronoi candidates pass validation, since
        /// flat terrain can't produce long drainage paths. Shallow
        /// narrow streams between water bodies.</summary>
        LowlandLakes,
        /// <summary>High dry biome with moderate elevation but sparse water.
        /// Fewer rivers (arid), slightly narrower channels, deeper trenches
        /// to read as rocky canyons.</summary>
        AridHighlands,
        /// <summary>Open semi-flat biome. Moderate river count and width;
        /// gentler than LowlandLakes since terrain has slight gradient.</summary>
        Plains,
        /// <summary>Mountainous biome with valley drainages. Long deep
        /// rivers, wide gradual banks, strong meander — alpine
        /// drainage character.</summary>
        AlpineValleys,
    }

    /// <summary>Which map edge becomes the coast (Coastal Maps, v1.7.0), named as
    /// the in-game map shows them (north up, east on the right). In heightNoise
    /// coordinates that is West = maximum X, East = minimum X, North = minimum Z,
    /// South = maximum Z: the game displays both axes reversed relative to the
    /// array indices (verified in game, September 3, 2026).</summary>
    public enum CoastEdge
    {
        /// <summary>Pick an edge from the map seed (stable per seed).</summary>
        Random,
        West,
        East,
        South,
        North,
    }

    public class RiversRestoredMod : MelonMod
    {
        public const string Version = "1.9.0";

        public static RiversRestoredMod Instance { get; private set; } = null!;
        public static MelonLogger.Instance Log => Instance.LoggerInstance;
        public static new HarmonyLib.Harmony HarmonyInstance { get; private set; } = null!;

        // ── Master toggle ───────────────────────────────────────────────────
        /// <summary>Kill-switch. When false, the river side of the mod does
        /// nothing — vanilla behavior resumes. Coastal Maps has its own switch.</summary>
        public static MelonPreferences_Entry<bool> RiversEnabled { get; private set; } = null!;

        // ── Coastal Maps (v1.7.0) — independent of RiversEnabled ───────────
        public static MelonPreferences_Entry<bool> CoastalMapsEnabled { get; private set; } = null!;
        public static MelonPreferences_Entry<bool> ShowWastelandMapType { get; private set; } = null!;
        public static MelonPreferences_Entry<CoastEdge> CoastEdgeChoice { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastlineDistance { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastBeachWidth { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastShelfWidth { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastSeabedDepth { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastJitterAmplitude { get; private set; } = null!;
        public static MelonPreferences_Entry<float> CoastJitterWavelength { get; private set; } = null!;
        public static MelonPreferences_Entry<bool> CoastOceanThresholdOverride { get; private set; } = null!;
        public static MelonPreferences_Entry<int> CoastRiversToSea { get; private set; } = null!;

        // ── Map Edge (v1.8.0) — ring scale and playable inset, coast or not ──
        public static MelonPreferences_Entry<float> BorderRingScale { get; private set; } = null!;
        public static MelonPreferences_Entry<float> PlayableInset { get; private set; } = null!;

        // ── Preset chooser (drives all granular settings when != Custom) ────
        /// <summary>Biome-style preset selector. When set to any value except
        /// <see cref="RiverPresetMode.Custom"/>, the preset's bundled values
        /// override the individual granular cfg entries at gen time. Pick
        /// the option that matches the map-biome you're playing on.
        /// FFModSettingsManager renders this as a dropdown.</summary>
        public static MelonPreferences_Entry<RiverPresetMode> RiverPreset { get; private set; } = null!;

        /// <summary>When false, the granular slider entries (NumRivers,
        /// MinPoints, RiverInnerRadius, RiverOuterRadius, etc.) are hidden
        /// from the in-game settings UI to keep the surface clean. Cfg-file
        /// edits still work either way. Toggling this re-applies hidden
        /// state on every entry without restart.</summary>
        public static MelonPreferences_Entry<bool> GranularSettings { get; private set; } = null!;

        // ── River flow direction bias ──────────────────────────────────────
        /// <summary>Tilt the heightmap before river-path generation so
        /// rivers statistically flow from a chosen high corner/edge to a
        /// chosen low one. Lets you guarantee scenic edge-to-edge rivers
        /// in a desired direction without hand-painting paths.
        /// FFModSettingsManager renders this as a dropdown.</summary>
        public static MelonPreferences_Entry<RiverFlowBiasMode> RiverFlowBias { get; private set; } = null!;

        /// <summary>How strongly to tilt the heightmap when
        /// <see cref="RiverFlowBias"/> is non-None. Range 0.0–1.0. 0.3 is
        /// a subtle hint (some rivers will still go their own way), 0.5
        /// is reliable (most rivers follow the bias), 1.0 is dramatic
        /// (visible map tilt, all rivers follow). Default 0.4.</summary>
        public static MelonPreferences_Entry<float> RiverFlowBiasStrength { get; private set; } = null!;

        // ── Path / count ────────────────────────────────────────────────────
        /// <summary>Number of rivers the generator will attempt to produce
        /// during map gen. Each candidate path still has to pass Voronoi
        /// validation (≥ MinPoints control points, terminates in a valid
        /// water body), so the actual river count may be lower on difficult
        /// seeds. Vanilla default was probably 0 or 5.</summary>
        public static MelonPreferences_Entry<int> NumRivers { get; private set; } = null!;

        /// <summary>Minimum control points required for a river to be
        /// accepted. Lower values let "stub" rivers through. Set to 0 to
        /// leave the vanilla value alone.</summary>
        public static MelonPreferences_Entry<int> MinPoints { get; private set; } = null!;

        // ── Width / depth ───────────────────────────────────────────────────
        /// <summary>Minimum width of generated rivers in heightmap cells.
        /// Set to 0 to leave the vanilla value alone.</summary>
        public static MelonPreferences_Entry<int> MinWidth { get; private set; } = null!;

        /// <summary>Maximum width of generated rivers in heightmap cells.
        /// Set to 0 to leave the vanilla value alone.</summary>
        public static MelonPreferences_Entry<int> MaxWidth { get; private set; } = null!;

        /// <summary>Minimum depth in world units. Set to -1 to leave
        /// vanilla value alone.</summary>
        public static MelonPreferences_Entry<float> MinDepth { get; private set; } = null!;

        /// <summary>Maximum depth in world units. Set to -1 to leave
        /// vanilla value alone.</summary>
        public static MelonPreferences_Entry<float> MaxDepth { get; private set; } = null!;

        // ── The actual gate (probably) ──────────────────────────────────────
        /// <summary>When true, marks all loaded WaterType ScriptableObjects
        /// as riverEndPoint=true so the Voronoi validator accepts candidate
        /// rivers. This is THE gate — without this, no river ever validates
        /// regardless of NumRivers / MinPoints settings.</summary>
        public static MelonPreferences_Entry<bool> MarkWaterTypesAsRiverEnd { get; private set; } = null!;

        /// <summary>Diagnostic: forces TerrainGeneratorController.terrainType
        /// to Coastline (1), bypassing the biome-theme UI restriction. The
        /// Coastline type ships with ocean as the dominant water body, which
        /// gives rivers a guaranteed downhill endpoint and may be the real
        /// gate for river generation on inland map types.</summary>
        public static MelonPreferences_Entry<bool> ForceCoastlineTerrain { get; private set; } = null!;

        /// <summary>When true, each generated river is also registered as a
        /// <c>TerrainGenerator+WaterArea</c> in <c>_generationData.waterAreas</c>
        /// — the same list FF uses for lakes/oceans. Provides consistent
        /// water-plane coverage across save/reload (no manual respawn for the
        /// underlying water plane) and lets <c>FishingManager</c> spawn fishing
        /// nodes on rivers like it does on lakes. The WaterPath ribbon still
        /// runs on top to give the flow animation. Disable to fall back to
        /// ribbon-only rivers (no fishing, requires our manual respawn).</summary>
        public static MelonPreferences_Entry<bool> RiverRegisterAsWaterArea { get; private set; } = null!;

        /// <summary>v0.2 disc-stamp radius in heightmap cells. Each stamp is
        /// a small disc polygon added via <c>AddWaterAreaWithPanguMerge</c>;
        /// stamps along a river path merge transitively into one big polygon
        /// (Pangu pattern). Default 3 = matches <c>RiverInnerRadius</c> so
        /// the merged polygon fills the carved trench bottom exactly.
        /// Larger = wider river polygon but more cells to merge.</summary>
        public static MelonPreferences_Entry<int> RiverBlobRadius { get; private set; } = null!;

        /// <summary>v0.2 spacing between disc stamps in heightmap cells along
        /// the interpolated cp path. Heavy overlap at default (3) gives a
        /// smooth merged outline with no gaps even on tight curves. Raise
        /// for fewer stamps (faster gen) at the risk of gaps where the
        /// path bends sharply.</summary>
        public static MelonPreferences_Entry<int> RiverBlobStride { get; private set; } = null!;

        /// <summary>How many duplicate FishingArea entries to add per
        /// river-tagged area in Fishing Shack / Dock CreateFishingAreas
        /// results. Pangu uses the same pattern for lakes. 1 = no boost
        /// (vanilla, fishing rivers feels weak); 4 = nice playable density.</summary>
        public static MelonPreferences_Entry<int> RiverFishingAreaMultiplier { get; private set; } = null!;

        /// <summary>Base fish-pool size per filled water cell of a river polygon.
        /// Since v1.5.4 batched each river into ONE merged polygon, FF's
        /// area→maxFish curve saturates and a huge map-bisecting river gets the
        /// same capped maxFish as a pond — so rivers held far fewer fish and
        /// needed a giant FishingAreaMultiplier crutch. This sizes the river's
        /// base maxFish by its actual filled-cell count instead: maxFish =
        /// max(vanillaCurve, filledCells × this), then × FishingAreaMultiplier.
        /// Calibrated from real saves: a large bisecting river is ~10–14k filled
        /// cells, so 1.0 ≈ 10–14k fish at multiplier ×1 (matches hand-tuning).
        /// 0 = disable (revert to vanilla-curve base).</summary>
        public static MelonPreferences_Entry<float> RiverFishPerCell { get; private set; } = null!;

        /// <summary>When ON, lakes/ponds are sized by the SAME per-water-cell ratio
        /// as rivers (<see cref="RiverFishPerCell"/>) instead of FF's saturating area
        /// curve — so a big lake holds proportionally more fish than a small pond,
        /// matching rivers. Boost-only: never drops a water body below its vanilla
        /// fish count (the river productivity multiplier is NOT applied to lakes).
        /// ON by default. See <see cref="Patches.FishingShackPatch"/>.</summary>
        public static MelonPreferences_Entry<bool> ScaleLakeFish { get; private set; } = null!;

        /// <summary>When ON, deer / herd wildlife may spawn across an RR river
        /// instead of being walled off by FF's path-to-town gate. Bypasses ONLY
        /// the wildlife spawn-validity check (not trapping, not villager pathing).
        /// Fixes deer on fresh gens; for existing saves it also recomputes the
        /// cut-off region's spawn points + flags them inUse so deer repopulate.
        /// OFF by default (vanilla: rivers block cross-river wildlife). See
        /// <see cref="Patches.WildlifeRiverPatch"/>.</summary>
        public static MelonPreferences_Entry<bool> RiversDontBlockWildlife { get; private set; } = null!;

        // ── Carve shape ─────────────────────────────────────────────────────
        /// <summary>Inner radius (heightmap cells) of the river trench.
        /// Cells within this distance of the centerline get slammed to the
        /// trench depth. Smaller = narrower river bed.</summary>
        public static MelonPreferences_Entry<int>? RiverInnerRadius { get; private set; }
        /// <summary>Outer radius (heightmap cells) where banks blend back to
        /// original terrain. The band between inner and outer radius gets a
        /// smooth ramp. Larger = gentler banks.</summary>
        public static MelonPreferences_Entry<int>? RiverOuterRadius { get; private set; }
        /// <summary>Perpendicular jitter amplitude in world units. 0 = straight
        /// Bresenham between Voronoi control points. Larger = more meandering.
        /// 1.5 ≈ subtle natural wiggle.</summary>
        public static MelonPreferences_Entry<float>? RiverJitterAmplitude { get; private set; }
        /// <summary>Jitter wave frequency multiplier per segment. Higher = more
        /// wiggles per Voronoi segment. 0.6 ≈ one and a bit oscillations.</summary>
        public static MelonPreferences_Entry<float>? RiverJitterFrequency { get; private set; }

        /// <summary>Number of 3×3 box-blur smoothing passes applied to the
        /// carved region after the initial carve. Pangu's "Shore Blend"
        /// equivalent. Higher = smoother banks but more processing time.
        /// 0 = no smoothing (raw carve), 4 = good default, 8 = very gentle.</summary>
        public static MelonPreferences_Entry<int>? RiverSmoothPasses { get; private set; }

        /// <summary>How deep below water surface the trench is carved, in
        /// world units (metres). Vanilla FF rivers were ~0.5–1m. Larger
        /// values create dramatic canyons but may trigger excess shoreline
        /// auto-paint and persistence issues on save/reload.</summary>
        public static MelonPreferences_Entry<float>? RiverTrenchDepth { get; private set; }

        /// <summary>When true, the mod logs detailed per-WaterArea state at
        /// save time and per-stage waterAreas counts during gen. Useful for
        /// diagnosing save/reload bugs, noisy in normal play. Default false.</summary>
        public static MelonPreferences_Entry<bool>? VerboseDiagnostics { get; private set; }

        /// <summary>When true, the visible flowing-water ribbon mesh is spawned
        /// on each river. When false, rivers render as a static green water
        /// surface only — no flow animation. Disabling reduces CPU/GPU load
        /// significantly on river-heavy maps; everything else (fishing,
        /// resource avoidance, save/reload, polygon water plane) still works.
        /// Default true.</summary>
        public static MelonPreferences_Entry<bool>? EnableRibbonAnimation { get; private set; }

        /// <summary>When true, ResolveRiverWaterType iterates waterSettings.lakeTypes
        /// and prefers entries whose name contains "Lake" over "Pond". Gives
        /// rivers consistent blue lake-like appearance across most map seeds.
        /// When false, falls back to lakeTypes[0] (whatever happens to be
        /// first — sometimes Pond, sometimes Lake, depending on seed). Default
        /// true.</summary>
        public static MelonPreferences_Entry<bool>? RiverPreferLakeWaterType { get; private set; }

        /// <summary>When true, swaps the Pond WaterType's visual materials
        /// (waterMaterial, foamMaterial, etc.) with LakeSmall's. Pond
        /// classification still happens normally — small/marshy water
        /// areas are still tagged as Pond — but they render with the blue
        /// lake material instead of the green pond one. Side-effects every
        /// Pond water body in the game session, not just RR-tracked rivers
        /// or lakes. Persists for the rest of the process; no re-do per gen.
        /// Defaults to false; opt-in for users who want guaranteed
        /// blue/clear water everywhere.</summary>
        public static MelonPreferences_Entry<bool>? PondUseLakeMaterial { get; private set; }

        /// <summary>When true, RR renders a top-down preview image of each
        /// generated map (heightmap as grayscale relief + water/rivers as
        /// blue overlay) and writes it as a PNG to
        /// <c>UserData/RiversRestored/Previews/&lt;seed&gt;_&lt;timestamp&gt;.png</c>.
        /// Stage 2 of the in-game previewer feature — at this stage, the
        /// preview is verified by the user opening the PNG file directly.
        /// Default OFF — opt-in until the rendering is dialed in. No
        /// gameplay impact; image is generated post-Stage-60 and is purely
        /// observational.</summary>
        public static MelonPreferences_Entry<bool>? EnableMapPreviewRender { get; private set; }

        /// <summary>When true, displays the most-recently-rendered map
        /// preview as an in-game overlay panel (right side of screen, mid-
        /// vertical). Toggleable mid-session via F8 hotkey too. Requires
        /// <see cref="EnableMapPreviewRender"/> to also be ON so a preview
        /// actually exists to display.</summary>
        public static MelonPreferences_Entry<bool>? ShowPreviewOverlay { get; private set; }

        // ── Preset value table ─────────────────────────────────────────────
        /// <summary>Bundle of preset values that override the granular cfg
        /// entries when <see cref="RiverPreset"/> is anything other than
        /// <see cref="RiverPresetMode.Custom"/>.</summary>
        public struct RiverPresetValues
        {
            public int NumRivers;
            public int MinPoints;
            public int MinWidth;     // ribbon mesh min width (cells), 0 = vanilla 2-8
            public int MaxWidth;     // ribbon mesh max width (cells), 0 = vanilla 2-8
            public int InnerRadius;
            public int OuterRadius;
            public int BlobRadius;
            public int BlobStride;
            public float TrenchDepth;
            public int SmoothPasses;
            public float JitterAmplitude;
            public float JitterFrequency;
            public int FishingAreaMultiplier;
            public float WaterMultiplier;   // scales SettingsManager.mapWaterValue at gen time; 1.0 = vanilla, <1 = drier, >1 = wetter
        }

        // Preset values are tuned starting points — adjust over time as
        // user feedback comes in. Names match FF's New Game biome selector.
        private static readonly System.Collections.Generic.Dictionary<RiverPresetMode, RiverPresetValues> Presets
            = new System.Collections.Generic.Dictionary<RiverPresetMode, RiverPresetValues>
        {
            // IdyllicValley is the recommended default — balanced rolling
            // terrain with gentle banks and lake-style water rendering.
            //
            // Geometry rationale (from in-game tuning, see WATER_LEVERS.md):
            //   • InnerRadius=4 / BlobRadius=4 — water polygon covers the
            //     full carved trench, no exposed riverbed.
            //   • OuterRadius=12 — 8-cell slope distance for gentle banks.
            //   • TrenchDepth=3.0 — comfortably above vanilla's minDepth=2.5
            //     "is this water?" floor. Below that, water can fail to
            //     render in thin spots.
            //   • MinWidth=8 / MaxWidth=12 — ribbon mesh wider than the
            //     8-cell polygon, so the ribbon visually covers the green
            //     Pond-classified water surface underneath. Trade-off:
            //     gameplay zones (fishing, no-spawn) are bound by the
            //     polygon, not the ribbon — narrower than visible river.
            //   • SmoothPasses=8 — extra smoothing for the wider slope.
            [RiverPresetMode.IdyllicValley] = new RiverPresetValues
            {
                NumRivers = 5, MinPoints = 25,
                MinWidth = 6, MaxWidth = 8,
                InnerRadius = 2, OuterRadius = 8, BlobRadius = 7, BlobStride = 3,
                TrenchDepth = 3.0f, SmoothPasses = 12,
                JitterAmplitude = 5.0f, JitterFrequency = 3.0f,
                FishingAreaMultiplier = 8,
                WaterMultiplier = 0.90f,
            },
            [RiverPresetMode.LowlandLakes] = new RiverPresetValues
            {
                NumRivers = 12, MinPoints = 10,
                MinWidth = 4, MaxWidth = 8,
                InnerRadius = 2, OuterRadius = 8, BlobRadius = 7, BlobStride = 3,
                TrenchDepth = 1.9f, SmoothPasses = 10,
                JitterAmplitude = 2.8f, JitterFrequency = 0.45f,
                FishingAreaMultiplier = 7,
                WaterMultiplier = 0.85f,
            },
            [RiverPresetMode.AridHighlands] = new RiverPresetValues
            {
                NumRivers = 2, MinPoints = 30,
                MinWidth = 4, MaxWidth = 8,
                InnerRadius = 2, OuterRadius = 12, BlobRadius = 7, BlobStride = 3,
                TrenchDepth = 2.25f, SmoothPasses = 12,
                JitterAmplitude = 1.0f, JitterFrequency = 0.5f,
                FishingAreaMultiplier = 4,
                WaterMultiplier = 1.0f,
            },
            // Plains: single long river bisecting the map. One dominant
            // waterway, deep and meandering, edge-to-edge. Terrain is open
            // so the river dominates the visual — no competing rivers.
            //
            // For the bisecting effect to actually trigger, the player MUST
            // also set in MelonPreferences (these are not part of the
            // preset bundle):
            //   RiverFlowBias = "E_to_W" (or any cardinal/diagonal)
            //   RiverFlowBiasStrength = 0.7  (strong tilt)
            //   MarkWaterTypesAsRiverEnd = true  (lets map-edge ocean be a terminator)
            //
            // Trade-offs:
            //   • NumRivers = 1 means no "failed-rivers-become-lakes" side
            //     channel — you get one river plus only natural lakes.
            //   • If validation fails (rare, but possible on hostile seeds),
            //     the map gets zero rivers. Drop MinPoints to ~25 if you
            //     see this happen.
            //   • Wide deep trench + heavy meander + max fishing multiplier
            //     intentionally make this single river feel like the
            //     map's centerpiece feature.
            [RiverPresetMode.Plains] = new RiverPresetValues
            {
                NumRivers = 1, MinPoints = 30,
                MinWidth = 9, MaxWidth = 12,
                InnerRadius = 6, OuterRadius = 12, BlobRadius = 10, BlobStride = 2,
                TrenchDepth = 3.0f, SmoothPasses = 12,
                JitterAmplitude = 5.0f, JitterFrequency = 1.56f,
                FishingAreaMultiplier = 5,
                WaterMultiplier = 1.0f,
            },
            [RiverPresetMode.AlpineValleys] = new RiverPresetValues
            {
                NumRivers = 2, MinPoints = 35,
                MinWidth = 6, MaxWidth = 11,
                InnerRadius = 2, OuterRadius = 12, BlobRadius = 8, BlobStride = 2,
                TrenchDepth = 2.25f, SmoothPasses = 12,
                JitterAmplitude = 4.1f, JitterFrequency = 1.5f,
                FishingAreaMultiplier = 6,
                WaterMultiplier = 1.0f,
            },
        };

        // ── Per-preset live-tunable entry bundles ──────────────────────────
        /// <summary>Holds MelonPreferences_Entry references for one preset's
        /// 13 tunable values. Mirrors the field set in <see cref="RiverPresetValues"/>.
        /// Populated in <see cref="OnInitializeMelon"/> via
        /// <see cref="CreatePresetEntries(string, RiverPresetValues)"/> — one
        /// per non-Custom preset. <see cref="GetEffectiveValues"/> reads from
        /// the active preset's entries so the user can tune live in
        /// MelonPreferences.cfg / KC's settings UI without needing a code
        /// change. Defaults seeded from the hardcoded <see cref="Presets"/>
        /// dictionary so first-launch behavior is unchanged.</summary>
        public class RiverPresetEntries
        {
            public MelonPreferences_Entry<int> NumRivers = null!;
            public MelonPreferences_Entry<int> MinPoints = null!;
            public MelonPreferences_Entry<int> MinWidth = null!;
            public MelonPreferences_Entry<int> MaxWidth = null!;
            public MelonPreferences_Entry<int> InnerRadius = null!;
            public MelonPreferences_Entry<int> OuterRadius = null!;
            public MelonPreferences_Entry<int> BlobRadius = null!;
            public MelonPreferences_Entry<int> BlobStride = null!;
            public MelonPreferences_Entry<float> TrenchDepth = null!;
            public MelonPreferences_Entry<int> SmoothPasses = null!;
            public MelonPreferences_Entry<float> JitterAmplitude = null!;
            public MelonPreferences_Entry<float> JitterFrequency = null!;
            public MelonPreferences_Entry<int> FishingAreaMultiplier = null!;
            public MelonPreferences_Entry<float> WaterMultiplier = null!;

            public RiverPresetValues ToValues() => new RiverPresetValues
            {
                NumRivers = NumRivers.Value,
                MinPoints = MinPoints.Value,
                MinWidth = MinWidth.Value,
                MaxWidth = MaxWidth.Value,
                InnerRadius = InnerRadius.Value,
                OuterRadius = OuterRadius.Value,
                BlobRadius = BlobRadius.Value,
                BlobStride = BlobStride.Value,
                TrenchDepth = TrenchDepth.Value,
                SmoothPasses = SmoothPasses.Value,
                JitterAmplitude = JitterAmplitude.Value,
                JitterFrequency = JitterFrequency.Value,
                FishingAreaMultiplier = FishingAreaMultiplier.Value,
                WaterMultiplier = WaterMultiplier.Value,
            };
        }

        /// <summary>One <see cref="RiverPresetEntries"/> per non-Custom preset
        /// mode. Custom mode continues to use the existing top-level granular
        /// entries (NumRivers, MinPoints, etc.) — no change there.</summary>
        public static readonly System.Collections.Generic.Dictionary<RiverPresetMode, RiverPresetEntries> PresetEntries
            = new System.Collections.Generic.Dictionary<RiverPresetMode, RiverPresetEntries>();

        // Slider descriptions — extracted to constants so per-preset entries
        // can reuse the same explanatory text without duplication. Mirror the
        // descriptions used by the Custom granular sliders below.
        private const string DESC_NUM_RIVERS =
            "How many rivers the mod will try to generate on each new map. " +
            "1-2 = sparse, 4 = balanced, 6+ = water-rich. " +
            "The actual number may be lower if a seed can't fit them all.";
        private const string DESC_MIN_POINTS =
            "Minimum length each river must reach to be accepted, in internal " +
            "waypoints (each waypoint is roughly 1-3 cells of river path). " +
            "Lower = shorter rivers allowed. 15 = lets short winding rivers through. " +
            "Vanilla = 40, which is why vanilla maps almost never have rivers.";
        private const string DESC_MIN_WIDTH =
            "Minimum width of the visible flowing-water ribbon, in cells. " +
            "0 = use vanilla (2-8). Set 4+ to force every river to be at least medium width.";
        private const string DESC_MAX_WIDTH =
            "Maximum width of the visible flowing-water ribbon, in cells. " +
            "0 = use vanilla (2-8). Set 6+ to allow some grand rivers in the mix.";
        private const string DESC_INNER_RADIUS =
            "How wide the deep carved channel is, in cells (each cell ≈ 2.5m). " +
            "3 = narrow stream, 6 = wide visible river, 8+ = grand river. " +
            "Bump River Bank Width with this so banks don't get too steep.";
        private const string DESC_OUTER_RADIUS =
            "How far out the sloped banks extend before reaching natural ground, " +
            "in cells from centerline. (Bank Width − Channel Width) is the slope " +
            "distance: 1 cell = sharp drop-off, 4 cells = lake-like blend, " +
            "6+ = very gradual. Must be ≥ Channel Width.";
        private const string DESC_BLOB_RADIUS =
            "Width of the visible water surface in cells from centerline. " +
            "Match Channel Width so water fills the carved riverbed exactly. " +
            "Higher = water spills onto bank slope (overflow look). " +
            "Lower = clean carved-trench look with rocky shores.";
        private const string DESC_BLOB_STRIDE =
            "Internal density of the water-surface polygon along the river path. " +
            "Lower = smoother shape with more building work. Higher = faster gen " +
            "but may leave gaps on tight bends. 3 = default heavy overlap. " +
            "Don't change unless gen feels slow.";
        private const string DESC_TRENCH_DEPTH =
            "How deep below the water surface the riverbed is dug, in metres. " +
            "1.5 = visibility floor, 1.8 = lake-like, 2.5 = noticeably deeper, " +
            "4+ = dramatic canyon rivers.";
        private const string DESC_SMOOTH_PASSES =
            "Smoothing passes applied to riverbanks after carving. " +
            "0 = rough/blocky, 2 = mild, 6 = lake-like softness, 8+ = very gentle. " +
            "Each pass adds a couple seconds to large-map gen.";
        private const string DESC_JITTER_AMPLITUDE =
            "How much rivers wiggle/snake between waypoints, in metres of " +
            "perpendicular offset. 0 = perfectly straight, 1.5 = subtle natural " +
            "curves, 5+ = strong snaking (can self-intersect on tight bends).";
        private const string DESC_JITTER_FREQUENCY =
            "How many curves fit between each pair of main waypoints. " +
            "0.6 ≈ one and a bit curves per segment (looks natural). " +
            "Higher = more zigzaggy, lower = sweeping arcs. " +
            "Has no effect if Meander Strength is 0.";
        private const string DESC_FISHING_MULTIPLIER =
            "Boosts Fishing Shack productivity when placed next to a river. " +
            "1 = no boost (river fishing feels weak), 4 = good balance, " +
            "8+ = lush fishing economy. Lakes and ocean fishing are unaffected.";
        private const string DESC_WATER_MULTIPLIER =
            "Multiplies the seed's water value before terrain generation, so the same seed produces drier or wetter maps. " +
            "1.0 = vanilla (use the slider value as-is). 0.7 = noticeably drier, smaller and fewer lakes. " +
            "0.5 = much drier. 1.3 = wetter, larger lakes. Useful when adding rivers makes a biome feel oversaturated. " +
            "Affects both the new-settlement preview and the actual gameplay map. " +
            "Per-preset defaults: IdyllicValley=0.75, LowlandLakes=0.7, AlpineValleys=0.85, AridHighlands=1.0, Plains=1.0. " +
            "Caveat: a given seed will look different on machines with different multipliers — note your value when sharing seeds.";

        /// <summary>Create a fresh MelonPreferences category for one preset
        /// and populate it with all 13 tunable entries, defaulting to that
        /// preset's hardcoded values. The category name is
        /// <c>RiversRestored.&lt;PresetName&gt;</c> so cfg layout and KC's
        /// UI grouping stay clean.</summary>
        private static RiverPresetEntries CreatePresetEntries(string presetName, RiverPresetValues defaults)
        {
            // CreateCategory returns the existing category if the name is
            // already registered, so re-init is safe. Category name uses
            // underscore, not period, because MelonLoader 0.7.0 treats
            // period-named categories as not-default-file-bound (entries
            // live in memory, never persist to MelonPreferences.cfg).
            // SetFilePath would normally be the fix but its signature in
            // 0.7.0 throws NRE on us. Underscore-named categories follow
            // the default file-binding convention and persist correctly.
            var cat = MelonPreferences.CreateCategory($"RiversRestored_{presetName}");
            var prefix = $"[{presetName}] ";

            return new RiverPresetEntries
            {
                NumRivers = cat.CreateEntry("NumRivers", defaults.NumRivers,
                    display_name: prefix + "Number of Rivers",
                    description: DESC_NUM_RIVERS),
                MinPoints = cat.CreateEntry("MinPoints", defaults.MinPoints,
                    display_name: prefix + "Minimum River Length",
                    description: DESC_MIN_POINTS),
                MinWidth = cat.CreateEntry("MinWidth", defaults.MinWidth,
                    display_name: prefix + "Min River Ribbon Width",
                    description: DESC_MIN_WIDTH),
                MaxWidth = cat.CreateEntry("MaxWidth", defaults.MaxWidth,
                    display_name: prefix + "Max River Ribbon Width",
                    description: DESC_MAX_WIDTH),
                InnerRadius = cat.CreateEntry("InnerRadius", defaults.InnerRadius,
                    display_name: prefix + "River Channel Width (full depth)",
                    description: DESC_INNER_RADIUS),
                OuterRadius = cat.CreateEntry("OuterRadius", defaults.OuterRadius,
                    display_name: prefix + "River Bank Width (slope to ground)",
                    description: DESC_OUTER_RADIUS),
                BlobRadius = cat.CreateEntry("BlobRadius", defaults.BlobRadius,
                    display_name: prefix + "Visible Water Width",
                    description: DESC_BLOB_RADIUS),
                BlobStride = cat.CreateEntry("BlobStride", defaults.BlobStride,
                    display_name: prefix + "Water Surface Density (advanced)",
                    description: DESC_BLOB_STRIDE),
                TrenchDepth = cat.CreateEntry("TrenchDepth", defaults.TrenchDepth,
                    display_name: prefix + "River Depth (metres below water)",
                    description: DESC_TRENCH_DEPTH),
                SmoothPasses = cat.CreateEntry("SmoothPasses", defaults.SmoothPasses,
                    display_name: prefix + "Bank Smoothness",
                    description: DESC_SMOOTH_PASSES),
                JitterAmplitude = cat.CreateEntry("JitterAmplitude", defaults.JitterAmplitude,
                    display_name: prefix + "River Meander Strength (metres)",
                    description: DESC_JITTER_AMPLITUDE),
                JitterFrequency = cat.CreateEntry("JitterFrequency", defaults.JitterFrequency,
                    display_name: prefix + "River Meander Frequency",
                    description: DESC_JITTER_FREQUENCY),
                FishingAreaMultiplier = cat.CreateEntry("FishingAreaMultiplier", defaults.FishingAreaMultiplier,
                    display_name: prefix + "River Fishing Productivity Boost",
                    description: DESC_FISHING_MULTIPLIER),
                WaterMultiplier = cat.CreateEntry("WaterMultiplier", defaults.WaterMultiplier,
                    display_name: prefix + $"Water Amount Multiplier (default: {defaults.WaterMultiplier:0.00})",
                    description: DESC_WATER_MULTIPLIER),
            };
        }

        /// <summary>Resolve effective river-shape values, honoring the
        /// preset selector. When RiverPreset is Custom (or unset), values
        /// come from the individual granular cfg entries. Otherwise the
        /// active preset's per-preset entries win (live-tunable in
        /// MelonPreferences.cfg / KC). Falls back to the hardcoded
        /// <see cref="Presets"/> dictionary if entries aren't yet populated
        /// (defensive — should always exist after OnInitializeMelon).</summary>
        /// <summary>Read FF's current TerrainGenerator's mapSettings.size
        /// enum and return an index: 0=Small, 1=Medium, 2=Large. Returns 1
        /// (Medium) on any failure so auto-scale falls back to the
        /// preset's baseline values.</summary>
        private static int ReadCurrentMapSizeIndex()
        {
            try
            {
                var tg = RiversRestored.Patches.RiverSettingsPatch.CachedGenerator;
                if (tg == null) return 1;
                var msField = HarmonyLib.AccessTools.Field(tg.GetType(), "mapSettings");
                var ms = msField?.GetValue(tg);
                if (ms == null) return 1;
                var sizeField = ms.GetType().GetField("size",
                    System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance);
                if (sizeField == null) return 1;
                var v = sizeField.GetValue(ms);
                if (v == null) return 1;
                string n = v.ToString();
                if (n.IndexOf("Small", System.StringComparison.OrdinalIgnoreCase) >= 0) return 0;
                if (n.IndexOf("Large", System.StringComparison.OrdinalIgnoreCase) >= 0) return 2;
                return 1;  // Medium or unknown
            }
            catch { return 1; }
        }

        public static RiverPresetValues GetEffectiveValues()
        {
            var mode = RiverPreset?.Value ?? RiverPresetMode.IdyllicValley;
            if (mode != RiverPresetMode.Custom)
            {
                RiverPresetValues v;
                if (PresetEntries.TryGetValue(mode, out var entries) && entries != null)
                    v = entries.ToValues();
                else if (Presets.TryGetValue(mode, out var preset))
                    v = preset;
                else goto custom;

                // Auto-scale NumRivers and MinPoints by map size. Preset
                // sliders are tuned for Medium as the baseline. Small maps
                // can't fit as many or as long rivers; large maps benefit
                // from more / longer ones to keep the same visual density.
                // Factors empirically chosen — refine after testing.
                int sizeIdx = ReadCurrentMapSizeIndex();
                float numScale, minPtsScale;
                switch (sizeIdx)
                {
                    case 0:  numScale = 0.7f; minPtsScale = 0.7f; break;  // Small
                    case 2:  numScale = 1.3f; minPtsScale = 1.3f; break;  // Large
                    default: numScale = 1.0f; minPtsScale = 1.0f; break;  // Medium / unknown
                }
                v.NumRivers = System.Math.Max(1, (int)System.Math.Round(v.NumRivers * numScale));
                v.MinPoints = System.Math.Max(1, (int)System.Math.Round(v.MinPoints * minPtsScale));
                return v;
            }
        custom:
            // Custom: pull from individual cfg entries (with safe fallbacks
            // so an uninitialized entry doesn't blow up gen).
            return new RiverPresetValues
            {
                NumRivers = NumRivers?.Value ?? 4,
                MinPoints = MinPoints?.Value > 0 ? MinPoints.Value : 15,
                MinWidth = MinWidth?.Value ?? 0,    // 0 = vanilla 2-8
                MaxWidth = MaxWidth?.Value ?? 0,    // 0 = vanilla 2-8
                InnerRadius = RiverInnerRadius?.Value ?? 6,
                OuterRadius = RiverOuterRadius?.Value ?? 10,
                BlobRadius = RiverBlobRadius?.Value ?? 6,
                BlobStride = RiverBlobStride?.Value ?? 3,
                TrenchDepth = RiverTrenchDepth?.Value ?? 1.8f,
                SmoothPasses = RiverSmoothPasses?.Value ?? 6,
                JitterAmplitude = RiverJitterAmplitude?.Value ?? 1.5f,
                JitterFrequency = RiverJitterFrequency?.Value ?? 0.6f,
                FishingAreaMultiplier = RiverFishingAreaMultiplier?.Value ?? 4,
            };
        }

        // ─────────────────────────────────────────────────────────────────
        public override void OnInitializeMelon()
        {
            Instance = this;

            // ── Preferences ───────────────────────────────────────────────
            var cat = MelonPreferences.CreateCategory("RiversRestored");

            RiversEnabled = cat.CreateEntry("RiversEnabled", true,
                display_name: "Rivers Enabled",
                description: "Master ON/OFF switch for the entire mod. " +
                             "Set to false to disable everything and play with " +
                             "vanilla behaviour (no rivers will generate).");

            RiverPreset = cat.CreateEntry("RiverPreset", RiverPresetMode.IdyllicValley,
                display_name: "River Preset (matches map biome)",
                description: "Pre-tuned bundle of river settings. Pick the option " +
                             "that matches your map's biome (names match the New Game " +
                             "biome selector):\n" +
                             "  IdyllicValley  — balanced rolling terrain (recommended default)\n" +
                             "  LowlandLakes   — flat with ponds; short shallow streams\n" +
                             "  AridHighlands  — high dry terrain; fewer narrower deeper rivers\n" +
                             "  Plains         — open semi-flat; moderate width and count\n" +
                             "  AlpineValleys  — mountains/valleys; long deep alpine drainages\n" +
                             "  Custom         — use the individual sliders under 'Granular Settings'\n" +
                             "When set to anything except Custom, the preset's values override " +
                             "any individual slider settings — they're suppressed until you " +
                             "switch back to Custom.");

            GranularSettings = cat.CreateEntry("GranularSettings", false,
                display_name: "Show Granular Settings (Advanced)",
                description: "When ON, individual river-shaping sliders become visible " +
                             "in the in-game settings UI (channel width, bank width, depth, " +
                             "smoothness, jitter, etc.). " +
                             "WARNING: setting custom values can produce visibly broken rivers " +
                             "(visible trench bottom, water spillover, harsh banks). The " +
                             "presets above are tuned for clean blending; recommended only for " +
                             "users who understand the trench/water/bank interaction. " +
                             "Granular sliders only take effect when River Preset is set to Custom.");

            RiverFlowBias = cat.CreateEntry("RiverFlowBias", RiverFlowBiasMode.None,
                display_name: "River Flow Direction Bias",
                description: "Tilt the heightmap before river-path generation so rivers " +
                             "statistically flow from a chosen high corner/edge to a chosen " +
                             "low one. Useful for guaranteeing scenic edge-to-edge rivers " +
                             "in a desired direction:\n" +
                             "  None      — pure seed-driven directions (default, no bias)\n" +
                             "  NE_to_SW  — high in NE, low in SW (rivers flow southwest)\n" +
                             "  NW_to_SE  — high in NW, low in SE\n" +
                             "  SW_to_NE  — high in SW, low in NE\n" +
                             "  SE_to_NW  — high in SE, low in NW\n" +
                             "  N_to_S, S_to_N, E_to_W, W_to_E  — cardinal directions\n" +
                             "Bias is statistical — about 70-90% of rivers follow the chosen " +
                             "direction depending on Strength. Lakes and other water bodies " +
                             "are also nudged toward the low end (realistic — water pools " +
                             "where it's lowest). Affects new map gens only; existing saves " +
                             "unaffected.");

            RiverFlowBiasStrength = cat.CreateEntry("RiverFlowBiasStrength", 0.4f,
                display_name: "Flow Bias Strength",
                description: "How strongly to tilt the heightmap when River Flow Direction " +
                             "Bias is set. Range 0.0–1.0:\n" +
                             "  0.3  — subtle (some rivers may still go their own way)\n" +
                             "  0.4  — balanced default; reliable for most maps\n" +
                             "  0.5  — strong (most rivers follow the bias)\n" +
                             "  0.7+ — visible map tilt; can look unnatural in flat biomes\n" +
                             "Has no effect when River Flow Direction Bias is None.");

            EnableRibbonAnimation = cat.CreateEntry("EnableRibbonAnimation", true,
                display_name: "Enable Flowing-Water Animation",
                description: "When ON (default): rivers display the animated " +
                             "flowing-water ribbon mesh on top of the static water " +
                             "surface — visible swirling flow effect. " +
                             "When OFF: rivers render as a static green water " +
                             "surface only (like lakes), no flow animation. " +
                             "Turn OFF if your graphics card struggles on river-heavy " +
                             "maps: the ribbon is an extra transparent water layer " +
                             "over every river, animated on the graphics card. It " +
                             "costs no CPU time, so it won't fix CPU stutter. " +
                             "Fishing, resource avoidance, save/reload, and the " +
                             "carved riverbed all still work unchanged when this is OFF.");

            RiverPreferLakeWaterType = cat.CreateEntry("RiverPreferLakeWaterType", true,
                display_name: "Prefer Lake (Blue) Water for Rivers",
                description: "When ON (default): rivers use a Lake-type water " +
                             "material — clear blue, like normal lakes. " +
                             "When OFF: rivers use whatever water type the map " +
                             "happens to assign first (often Pond — green/murky). " +
                             "Pond water can look weird for rivers because it's " +
                             "tinted muddy-green and has lower transparency. Leave " +
                             "ON unless you specifically want green murky rivers.");

            PondUseLakeMaterial = cat.CreateEntry("PondUseLakeMaterial", true,
                display_name: "Force Pond Water to Render as Lake (Blue)",
                description: "When ON (default): every Pond in the game session uses " +
                             "the blue Lake water material instead of the green Pond " +
                             "one. Pond classification is unchanged (small/marshy areas " +
                             "still classify as Pond), only the visual material swaps. " +
                             "Affects ALL ponds on every map. Recommended ON because " +
                             "it also fixes the save/reload WaterType-orphan bug — " +
                             "orphaned water polygons fall back to Pond's material, " +
                             "so with this swap they render blue instead of invisible. " +
                             "Set OFF if you want vanilla pond visual variety and don't " +
                             "care about save/reload water visibility.");

            EnableMapPreviewRender = cat.CreateEntry("EnableMapPreviewRender", false,
                display_name: "[Beta] Render Map Previews to PNG",
                description: "When ON: after each map gen, RR writes a top-down " +
                             "preview image of the heightmap + rivers + lakes to " +
                             "UserData/RiversRestored/Previews/<seed>_<timestamp>.png. " +
                             "Useful for verifying RR's gen output without launching " +
                             "into a settlement. Default OFF — opt-in until " +
                             "rendering is dialed in.");

            ShowPreviewOverlay = cat.CreateEntry("ShowPreviewOverlay", false,
                display_name: "[Beta] Show Preview Overlay In-Game",
                description: "When ON: the most-recently-rendered map preview " +
                             "is displayed as an overlay panel on the right side " +
                             "of the screen during play. Press F8 in-game to " +
                             "toggle visibility. Requires Render Map Previews " +
                             "to be ON so a preview exists to display.");

            NumRivers = cat.CreateEntry("NumRivers", 4,
                display_name: "Number of Rivers",
                description: "How many rivers the mod will try to generate on each new map. " +
                             "1-2 = sparse, 4 = balanced (default), 6+ = water-rich. " +
                             "The actual number may be lower if a seed can't fit them all. " +
                             "Vanilla = 2, but vanilla maps typically end up with 0 rivers " +
                             "because the game's filters reject every candidate.");

            MinPoints = cat.CreateEntry("MinPoints", 15,
                display_name: "Minimum River Length",
                description: "Minimum length each river must reach to be accepted, in " +
                             "internal waypoints (each waypoint is roughly 1-3 cells of " +
                             "river path). Lower = shorter rivers allowed. " +
                             "15 = default (lets short winding rivers through). " +
                             "Vanilla = 40, which is why vanilla maps almost never have rivers — " +
                             "the rejection filter is too strict. Set to 0 for vanilla behaviour.");

            MinWidth = cat.CreateEntry("MinWidth", 0,
                display_name: "Min River Ribbon Width",
                description: "Minimum width of the visible flowing-water ribbon (the animated " +
                             "stream effect that flows down the river). Vanilla picks a width " +
                             "between 2 and 8 cells per river. " +
                             "0 = use vanilla. Set 4+ to force every river to be at least medium width.");

            MaxWidth = cat.CreateEntry("MaxWidth", 0,
                display_name: "Max River Ribbon Width",
                description: "Maximum width of the visible flowing-water ribbon. " +
                             "Vanilla picks between 2 and 8 cells. " +
                             "0 = use vanilla. Set 6+ to allow some grand rivers in the mix.");

            MinDepth = cat.CreateEntry("MinDepth", -1f,
                display_name: "Min River Depth (legacy, mostly unused)",
                description: "An internal depth setting from FF's original river system. " +
                             "Has limited visual effect since this mod's actual carve depth is " +
                             "controlled by RiverTrenchDepth below. " +
                             "Leave at -1 to use vanilla default.");

            MaxDepth = cat.CreateEntry("MaxDepth", -1f,
                display_name: "Max River Depth (legacy, mostly unused)",
                description: "Companion to MinDepth above, also part of FF's original river system. " +
                             "The visible depth of your rivers is controlled by RiverTrenchDepth, " +
                             "not this. Leave at -1 to use vanilla default.");

            MarkWaterTypesAsRiverEnd = cat.CreateEntry("MarkWaterTypesAsRiverEnd", true,
                display_name: "Allow Rivers to End in Any Water",
                description: "When ON: rivers may end in any water body — ponds, small lakes, " +
                             "large lakes, or the border ocean. " +
                             "When OFF (vanilla): only Lakes and the Border Ocean count as valid " +
                             "endpoints, which is why vanilla rivers often fail to spawn at all. " +
                             "Leave ON for normal use.");

            RiverInnerRadius = cat.CreateEntry("RiverInnerRadius", 6,
                display_name: "River Channel Width (full depth)",
                description: "How wide the deep carved channel is, measured in cells " +
                             "(each cell is roughly 2.5 metres). The riverbed is dug " +
                             "down to full depth this far on each side of the river's " +
                             "centerline. " +
                             "3 = narrow stream (~7 cells across), " +
                             "6 = wide visible river (default, ~13 cells across), " +
                             "8+ = grand river. " +
                             "Bump River Bank Width with this so banks don't get too steep.");

            RiverOuterRadius = cat.CreateEntry("RiverOuterRadius", 10,
                display_name: "River Bank Width (slope to ground)",
                description: "How far out the sloped banks extend before reaching " +
                             "natural ground level, measured in cells from centerline. " +
                             "The cells between Channel Width and Bank Width get a " +
                             "smooth ramp from riverbed up to terrain. " +
                             "(Bank Width − Channel Width) is the slope distance: " +
                             "1 cell = sharp drop-off, 4 cells = lake-like blend (default), " +
                             "6+ = very gradual sloping banks. Must be ≥ Channel Width.");

            RiverJitterAmplitude = cat.CreateEntry("RiverJitterAmplitude", 1.5f,
                display_name: "River Meander Strength (metres)",
                description: "How much rivers wiggle and snake between their main " +
                             "waypoints, in metres of perpendicular offset. " +
                             "0 = perfectly straight lines between waypoints (boring), " +
                             "1.5 = subtle natural curves (default), " +
                             "5+ = strong snaking. " +
                             "High values can cause rivers to self-intersect on tight bends.");

            RiverJitterFrequency = cat.CreateEntry("RiverJitterFrequency", 0.6f,
                display_name: "River Meander Frequency",
                description: "How many curves fit between each pair of main waypoints. " +
                             "0.6 ≈ one and a bit curves per segment (default, looks natural). " +
                             "Higher = more zigzaggy, lower = sweeping arcs. " +
                             "Has no effect if Meander Strength is 0.");

            RiverSmoothPasses = cat.CreateEntry("RiverSmoothPasses", 6,
                display_name: "Bank Smoothness",
                description: "How many smoothing passes are applied to the riverbanks " +
                             "after carving. Smooths out the staircase look from the " +
                             "raw cell-by-cell carve. " +
                             "0 = no smoothing (rough/blocky banks), " +
                             "2 = mild, " +
                             "6 = lake-like softness (default), " +
                             "8+ = very gentle. " +
                             "Each pass adds a couple seconds to map generation on large maps.");

            RiverTrenchDepth = cat.CreateEntry("RiverTrenchDepth", 1.8f,
                display_name: "River Depth (metres below water)",
                description: "How deep below the water surface the riverbed is dug, " +
                             "in metres. Affects how visibly 'wet' the river looks — " +
                             "shallow rivers can render patchy or transparent. " +
                             "1.5 = visibility floor (anything shallower may look thin), " +
                             "1.8 = lake-like (default), " +
                             "2.5 = noticeably deeper, " +
                             "4+ = dramatic canyon rivers. " +
                             "Vanilla FF rivers carve 2-10m so this matches their calibration.");

            ForceCoastlineTerrain = cat.CreateEntry("ForceCoastlineTerrain", false,
                display_name: "[Diagnostic] Force Coastline Map Type",
                description: "[Developer use only — leave OFF.] Forces every map to " +
                             "the Coastline biome regardless of UI selection. " +
                             "Was used during mod development to test rivers on different " +
                             "biome types. Has no useful effect for normal play.");

            RiverRegisterAsWaterArea = cat.CreateEntry("RiverRegisterAsWaterArea", true,
                display_name: "Treat Rivers as Real Water Bodies",
                description: "When ON: rivers behave like proper bodies of water. Trees, " +
                             "rocks, and animals don't spawn on river cells; villagers can " +
                             "fish from rivers; the river has a flat water surface that " +
                             "saves/reloads correctly. " +
                             "When OFF: rivers are visual ribbons only — no fishing, " +
                             "resources may spawn in the riverbed, no proper water plane. " +
                             "Leave ON for normal play.");

            RiverBlobRadius = cat.CreateEntry("RiverBlobRadius", 6,
                display_name: "Visible Water Width",
                description: "Width of the visible water surface (the 'brown bed under " +
                             "the flowing-water animation that you can fish in'), measured " +
                             "in cells from centerline. " +
                             "Default 6 matches Channel Width so the water surface fills " +
                             "the carved riverbed exactly. " +
                             "Set higher than Channel Width to make water spill out onto " +
                             "the bank slope (river overflowing its banks). " +
                             "Set lower for a clean carved-trench look with rocky shores.");

            RiverBlobStride = cat.CreateEntry("RiverBlobStride", 3,
                display_name: "Water Surface Density (advanced)",
                description: "Internal setting that controls how densely the water-surface " +
                             "polygon is built along the river path. Lower = smoother shape " +
                             "with more building work, higher = faster generation but may " +
                             "leave gaps on tight bends. " +
                             "3 = default (heavy overlap, smooth even on sharp curves), " +
                             "5+ = faster generation. " +
                             "Don't change unless map-gen feels slow.");

            RiverFishingAreaMultiplier = cat.CreateEntry("RiverFishingAreaMultiplier", 4,
                display_name: "River Fishing Productivity Boost",
                description: "Boosts how productive a Fishing Shack/Dock is when it's " +
                             "placed next to a river (not lakes/ocean — those use vanilla " +
                             "values). FF normally penalises shacks with few fishing zones, " +
                             "and a single river typically only counts as one zone, leaving " +
                             "river fishing weak. " +
                             "1 = no boost (vanilla, river fishing feels weak), " +
                             "4 = good balance (default, ~100% productivity for a river-side shack), " +
                             "8+ = lush fishing economy. " +
                             "Lakes and ocean fishing are unaffected.");

            RiversDontBlockWildlife = cat.CreateEntry("RiversDontBlockWildlife", false,
                display_name: "Rivers Don't Block Wildlife Spawning",
                description: "When ON, deer and other wildlife can spawn on the far side of a " +
                             "river instead of being blocked because the area has no land path " +
                             "to your town. Fixes 'no deer across the river' on new maps; on an " +
                             "existing save it also re-seeds cut-off regions on load. Only affects " +
                             "wildlife spawning — hunter trapping and villager pathing are unchanged. " +
                             "OFF = vanilla behaviour (rivers block cross-river wildlife).");

            RiverFishPerCell = cat.CreateEntry("RiverFishPerCell", 1.0f,
                display_name: "River Fish Per Water Cell",
                description: "Sizes a river's base fish pool by how big the river actually is " +
                             "(its filled water-cell count), instead of FF's area curve which " +
                             "caps out — so a huge map-spanning river holds proportionally more " +
                             "fish than a small stream without manual tuning. " +
                             "1.0 = ~10-14k fish for a large map-bisecting river (recommended). " +
                             "Raise for richer rivers, lower for leaner. 0 = disable (use vanilla " +
                             "curve). The River Fishing Productivity Boost multiplier still applies " +
                             "on top of this base.");

            ScaleLakeFish = cat.CreateEntry("ScaleLakeFish", true,
                display_name: "Size Lake/Pond Fish By Area Too",
                description: "Applies the same 'fish per water cell' sizing (above) to lakes and " +
                             "ponds, not just rivers — so a large lake holds proportionally more " +
                             "fish than a small pond instead of FF's curve that caps big water " +
                             "bodies. Boost-only: a water body never ends up with fewer fish than " +
                             "vanilla (the river productivity multiplier is not applied to lakes). " +
                             "ON by default. Turn OFF to keep vanilla lake/pond fish counts.");

            VerboseDiagnostics = cat.CreateEntry("VerboseDiagnostics", false,
                display_name: "Verbose Diagnostic Logging",
                description: "When ON, the mod writes detailed per-WaterArea state " +
                             "at save time, per-stage waterArea counts during map gen, " +
                             "and one-shot dumps of FF's internal terrain/biome/layer " +
                             "structures the first time gen runs. Use this if rivers " +
                             "aren't surviving save/reload and you want to share a log " +
                             "for diagnosis. Leave OFF for normal play — the log gets " +
                             "noisy fast.");

            ShowWastelandMapType = cat.CreateEntry("ShowWastelandMapType", true,
                display_name: "Show Wasteland Map Type",
                description: "When ON (default), New Settlement lists the Wasteland map type. It's a complete " +
                             "base-game map the start menu has no button for (you normally only get it as a " +
                             "rare Random pick after reaching a tier-3 Town Center). FF 1.2 or later. Takes " +
                             "effect the next time the New Settlement screen opens.");

            // ── Coastal Maps (v1.7.0) ───────────────────────────────────────
            // Independent of RiversEnabled: the coast works with rivers off.
            // Ported from the standalone Coastal Kingdom prototype (SageDragoon,
            // September 2026); that repo stays the home for future ocean work.
            CoastalMapsEnabled = cat.CreateEntry("CoastalMapsEnabled", true,
                display_name: "Coastal Maps Enabled",
                description: "When ON (default), every NEW map gets one coastal edge: the border " +
                             "mountains on that edge are removed and the terrain there is lowered " +
                             "below the water plane so the game classifies it as ocean, with the " +
                             "game's own sea water, sand shoreline, and ocean ambience. A coast map " +
                             "keeps its coast across reloads through a small .coast file next to the " +
                             "save; saves made without a coast are never changed. Works with Rivers " +
                             "Enabled off. Requires a restart to change.");

            CoastEdgeChoice = cat.CreateEntry("CoastEdge", CoastEdge.Random,
                display_name: "Coast Edge",
                description: "Which map edge becomes the coast.\n" +
                             "  Random - chosen from the map seed (same seed, same edge)\n" +
                             "  West / East / South / North - force an edge\n" +
                             "Directions match the in-game map (north up, east on the right).");

            CoastlineDistance = cat.CreateEntry("CoastlineDistance", 300f,
                display_name: "Coastline Distance (m from map edge)",
                description: "How far in from the heightmap edge the shoreline sits, in world units. " +
                             "The playable area starts 150 in from the edge and the camera clamps " +
                             "about 205 in, so values near 200 keep the sea at the visible edge of " +
                             "the map; 300 (default) brings a usable stretch of sea into play.");

            CoastBeachWidth = cat.CreateEntry("CoastBeachWidth", 40f,
                display_name: "Beach Width (m)",
                description: "Width of the ramp from the shoreline up to the natural terrain, in " +
                             "world units. Wider = gentler beach; narrower = steeper banks.");

            CoastShelfWidth = cat.CreateEntry("CoastShelfWidth", 90f,
                display_name: "Shelf Width (m)",
                description: "Distance from the shoreline out to full depth, in world units. The " +
                             "seabed slopes down over this distance, then stays flat to the map edge.");

            CoastSeabedDepth = cat.CreateEntry("CoastSeabedDepth", 0.5f,
                display_name: "Seabed Depth Factor (0-1)",
                description: "How far below the water plane the open sea floor is carved, as a " +
                             "fraction of the water plane's height above the terrain floor. " +
                             "0.1 = shallow flats, 0.5 = default, 1.0 = as deep as the game's water " +
                             "depth curve allows (the curve reshapes the final seabed at Stage 50).");

            CoastJitterAmplitude = cat.CreateEntry("CoastJitterAmplitude", 90f,
                display_name: "Coastline Jitter Amplitude (m)",
                description: "How far the shoreline wanders in and out along the coast, in world " +
                             "units. 0 = straight coast; 90 (default) gives natural bays and " +
                             "headlands. Seeded from the map seed.");

            CoastJitterWavelength = cat.CreateEntry("CoastJitterWavelength", 700f,
                display_name: "Coastline Jitter Wavelength (m)",
                description: "Distance along the coast between major bays, in world units. " +
                             "Smaller = busier coastline. No effect when amplitude is 0.");

            CoastOceanThresholdOverride = cat.CreateEntry("CoastOceanThresholdOverride", true,
                display_name: "Ocean Threshold Override",
                description: "The game ships its ocean water type with shorelinePoints = 900000, " +
                             "which is what keeps vanilla from ever classifying an ocean. When ON " +
                             "(default), both ocean thresholds are lowered to half the heightmap " +
                             "resolution at generation time so a full-edge coast qualifies; lakes " +
                             "never can, because they do not touch enough map-edge cells. Turn OFF " +
                             "only to see the vanilla classification (the coast then becomes a lake).");

            CoastRiversToSea = cat.CreateEntry("CoastRiversToSea", 1,
                display_name: "Rivers Drained to the Sea",
                description: "How many rivers are steered to end in the sea on a coast map. " +
                             "0 = leave river targets alone. A steered river starts at a land edge " +
                             "like any other river, heads for the coast, and stops at the first sea " +
                             "cell. Walks that would end in a lake or pond are rejected and retried; " +
                             "after 300 attempts the remaining rivers are placed the vanilla way.");

            // ── Map Edge (v1.8.0) ───────────────────────────────────────────
            BorderRingScale = cat.CreateEntry("BorderRingScale", 0.5f,
                display_name: "Border Mountain Ring Scale (0-1)",
                description: "Scales the size and height of the mountain ring the game stamps " +
                             "around the map edge. 1 = vanilla ring, 0.5 (default) = half-size, " +
                             "half-height edge hills that no longer spill into buildable land, " +
                             "0 = no ring at all (the terrain simply ends at the out-of-bounds " +
                             "strip). New maps only; a map keeps the ring it was generated with.");

            PlayableInset = cat.CreateEntry("PlayableInset", 50f,
                display_name: "Playable Inset (m from map edge)",
                description: "How far in from the terrain edge the buildable, walkable world starts. " +
                             "Vanilla is 150 m on every edge, which costs about a quarter of a Small " +
                             "map; 50 m (default) gives that land back and lets the camera travel " +
                             "closer to the edge. Recorded per save, so a reload rebuilds the same " +
                             "grid. New maps only.");

            // ── Per-preset live-tunable entries ─────────────────────────────
            // Create one MelonPreferences category per non-Custom preset, each
            // with a full mirror of the 13 tunable fields. Defaults seed from
            // the hardcoded Presets dictionary so first-launch behavior is
            // unchanged. User can tune in-game (KC settings UI) or via cfg
            // edits; gen-time reads route through GetEffectiveValues which
            // prefers these entries over the hardcoded table.
            foreach (var kvp in Presets)
            {
                try
                {
                    PresetEntries[kvp.Key] = CreatePresetEntries(kvp.Key.ToString(), kvp.Value);
                }
                catch (System.Exception ex)
                {
                    Log.Warning($"[RR] Failed to create per-preset entries for {kvp.Key}: {ex.Message}. " +
                                $"Will fall back to hardcoded preset values for that mode.");
                }
            }

            // ── Apply granular-visibility based on cfg, and update on toggle ──
            ApplyGranularVisibility();
            try
            {
                GranularSettings.OnEntryValueChangedUntyped.Subscribe(
                    (oldVal, newVal) => ApplyGranularVisibility());
            }
            catch (System.Exception ex)
            {
                Log.Warning($"[RR] Failed to subscribe to GranularSettings change event: {ex.Message}. " +
                            "UI will only update visibility on next launch.");
            }

            // ── Harmony ───────────────────────────────────────────────────
            HarmonyInstance = new HarmonyLib.Harmony("SageDragoon.RiversRestored");

            try
            {
                Patches.RiverSettingsPatch.Apply(HarmonyInstance);
                Patches.Ff12Rivers.Apply(HarmonyInstance);
                Patches.RiverPersistence.Apply(HarmonyInstance);
                Patches.FishingShackPatch.Apply(HarmonyInstance);
                Patches.WildlifeRiverPatch.Apply(HarmonyInstance);
                Patches.WaterValueOverridePatch.Apply(HarmonyInstance);
                // Pangu-pattern: prefix on StartSceneManager.StartNewGame
                // so we tear down the preview worker BEFORE FF begins
                // its gameplay scene transition. Without this, FF can
                // adopt the preview's mutated TGC and hang at ~85%.
                Patches.StartNewGamePatch.Apply(HarmonyInstance);
                // Coastal Maps (v1.7.0): installed regardless of RiversEnabled;
                // each hook checks CoastalMapsEnabled itself.
                Patches.CoastPatches.Apply(HarmonyInstance);
                Patches.CoastPersistence.Apply(HarmonyInstance);
                Patches.RiverToSea.Apply(HarmonyInstance);
                Patches.WastelandMapType.Apply(HarmonyInstance);
                Patches.MapEdgePatches.Apply(HarmonyInstance);
                Log.Msg($"[RR] Rivers Restored {Version} loaded. NumRivers={NumRivers.Value}, " +
                        $"RiversEnabled={RiversEnabled.Value}, CoastalMapsEnabled={CoastalMapsEnabled.Value}, " +
                        $"BorderRingScale={BorderRingScale.Value:F2}, PlayableInset={PlayableInset.Value:F0}");

                // Optional: register with Keep Clarity's settings panel if installed.
                KeepClarityIntegration.TryRegisterAll();

                // Preview overlay GameObject is spawned later — see
                // OnSceneWasInitialized below. Creating it here would
                // happen before Unity has any loaded scene, which makes
                // DontDestroyOnLoad fail and the MonoBehaviour never get
                // its Start() called.
            }
            catch (System.Exception ex)
            {
                Log.Error($"[RR] Failed to apply patches: {ex}");
            }
        }

        /// <summary>Toggle the IsHidden flag on every granular cfg entry
        /// based on the current value of <see cref="GranularSettings"/>.
        /// FFModSettingsManager (and other MelonPreferences-aware UIs that
        /// respect IsHidden) will hide/show entries accordingly.
        ///
        /// The cfg text file always contains every entry — hiding only
        /// affects the in-game UI. Power users hand-editing the cfg can
        /// see and edit hidden entries directly.</summary>
        private void ApplyGranularVisibility()
        {
            bool show = GranularSettings?.Value ?? false;
            // Granular entries: every river-shaping slider that the
            // RiverPreset overrides when active. Master toggles, presets,
            // ribbon toggle, blue-water preference, and verbose-logging
            // stay always-visible (those are basic-tier choices).
            var granularEntries = new MelonPreferences_Entry?[]
            {
                NumRivers, MinPoints, MinWidth, MaxWidth, MinDepth, MaxDepth,
                MarkWaterTypesAsRiverEnd,
                RiverInnerRadius, RiverOuterRadius,
                RiverJitterAmplitude, RiverJitterFrequency,
                RiverSmoothPasses, RiverTrenchDepth,
                ForceCoastlineTerrain,
                RiverRegisterAsWaterArea,
                RiverBlobRadius, RiverBlobStride,
                RiverFishingAreaMultiplier,
            };
            int hiddenCount = 0;
            foreach (var entry in granularEntries)
            {
                if (entry == null) continue;
                try
                {
                    entry.IsHidden = !show;
                    if (!show) hiddenCount++;
                }
                catch (System.Exception ex)
                {
                    Log.Warning($"[RR] Couldn't set IsHidden on '{entry.Identifier}': {ex.Message}");
                }
            }
            Log.Msg($"[RR] Granular settings UI: {(show ? "VISIBLE" : "HIDDEN")} " +
                    $"({granularEntries.Length} entries, {hiddenCount} hidden).");
        }

        /// <summary>
        /// Reset the one-shot override guard whenever a scene reloads.
        /// Without this, a second new-map attempt in the same session would
        /// skip the override (thinking it already applied).
        /// </summary>
        // Tracks whether the in-game preview overlay GameObject has been
        // spawned. Done lazily on first scene load so Unity has actually
        // initialized — spawning in OnInitializeMelon was too early and
        // the MonoBehaviour never received Start().
        private static bool _previewOverlaySpawned = false;

        /// <summary>Pangu-pattern Map-scene discriminator. Mirrors
        /// Pangu_FF.decompiled.cs:929. When the "Map" scene initializes:
        ///   • If WE triggered the load (PreviewGenWorker._sceneInitPending),
        ///     just clear the flag — the worker is mid-use.
        ///   • Otherwise FF is loading Map for gameplay — tear down the
        ///     preview worker NOW, before FF's terrain init runs against
        ///     our mutated TerrainGeneratorController.
        ///
        /// This is the keystone of the cleanup discipline. Without it
        /// the polluted TGC from the preview gets adopted by the
        /// gameplay flow and hangs the load screen at ~85%.</summary>
        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            try
            {
                if (string.Equals(sceneName, "Map", System.StringComparison.OrdinalIgnoreCase))
                {
                    if (Patches.PreviewGenWorker._sceneInitPending)
                    {
                        Patches.PreviewGenWorker._sceneInitPending = false;
                        Log.Msg("[RR] Map scene init from our preview load — leaving worker alone.");
                    }
                    else if (Patches.PreviewGenWorker.HasActivePreviewState())
                    {
                        // FF is initializing Map (not us) AND we still
                        // have preview state to clean up — tear it down
                        // before FF's gameplay path proceeds. This branch
                        // must NOT fire on FF's normal gameplay scene
                        // load; otherwise StopWorkerCoroutines walks the
                        // fresh Map scene and kills FF's gen coroutines,
                        // hanging the load. The Start prefix's HardCancel
                        // normally clears all preview state before this
                        // hook fires for the gameplay scene, so we
                        // expect this branch to run only when something
                        // else (player aborted, edge cases) leaves
                        // worker state behind.
                        Log.Msg("[RR] Map scene init from FF with stale preview state — hard-cancelling.");
                        Patches.PreviewGenWorker.HardCancel(unload: false);
                    }
                }
            }
            catch (System.Exception ex)
            {
                Log.Warning($"[RR] OnSceneWasInitialized hook failed: {ex.Message}");
            }
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            // Every assembly that defines a type RR looks up is loaded by now.
            TypeCache.CacheMisses = true;

            // First-scene-load: spawn the preview overlay GameObject. By
            // now Unity has a real scene, so DontDestroyOnLoad works
            // properly and Start() will fire.
            if (!_previewOverlaySpawned)
            {
                _previewOverlaySpawned = true;
                try
                {
                    var go = new UnityEngine.GameObject("RR_PreviewOverlay");
                    go.AddComponent<RiversRestored.Patches.PreviewOverlay>();
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    Log.Msg("[RR] Spawned preview overlay GameObject (deferred to first scene load).");
                }
                catch (System.Exception ex)
                {
                    Log.Warning($"[RR] Failed to spawn preview overlay: {ex.Message}");
                }
            }

            Patches.RiverSettingsPatch.ResetGuard();
            Patches.RiverPersistence.ResetForSceneLoad();
            Patches.CoastPersistence.ResetForSceneLoad();
            Patches.FishingShackPatch.ResetForSceneLoad();
            Patches.RiverWaterAreaBuilder.ResetForSceneLoad();
            Patches.WildlifeRiverPatch.ResetForSceneLoad();
            // Reset the carver's _carved latch too. RiverSettingsPatch.DoOverride
            // resets it on a settings-delta path, but if a player goes
            // (new map → new map) without changing RiverSettings, the
            // "Already matches? Silent no-op" early-return skips the
            // reset. Doing it here on every scene transition is a safer
            // default — generation hasn't started yet.
            Patches.RiverCarver.ResetGuard();
            _seenGenerator = false;
            _seenTerrain = false;
            _dumpedSaveManager = false;
            _nextGeneratorScanTime = 0f;
            _nextSceneCheckTime = 0f;
        }

        /// <summary>
        /// Per-frame polling: once we have rivers in generationData AND a live
        /// Terrain in the scene, fire the manual carve. This sidesteps the
        /// problem of which sliced-pipeline stages fire after Terrain init.
        /// The carver itself has a one-shot guard so we won't re-carve.
        /// </summary>
        // One-shot diagnostic flags so we log "ready" conditions exactly once
        private bool _seenGenerator = false;
        private bool _seenTerrain = false;
        private bool _dumpedSaveManager = false;
        private float _nextGeneratorScanTime = 0f;

        /// <summary>True when a scene with this name is in SceneManager's list.
        /// Checks NAMES across ALL loaded scenes, never the active scene's
        /// buildIndex (see the history note in OnUpdate).</summary>
        private static bool SceneLoaded(string name)
        {
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                if (UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).name == name) return true;
            }
            return false;
        }

        // 'Frontier' is the gameplay root scene; the menu is 'Start'. Re-checked
        // four times a second instead of every frame.
        private bool _gameplaySceneLoaded = false;
        private float _nextSceneCheckTime = 0f;

        public override void OnUpdate()
        {
            // A new town's first save defers its sidecars until FF creates the
            // town's save folder (SaveInternal runs in a coroutine after our
            // Save postfix). Null checks when nothing is waiting. Runs before
            // the RiversEnabled gate because coasts work with rivers off.
            Patches.RiverPersistence.FlushPendingSidecar();
            Patches.CoastPersistence.FlushPendingSidecar();

            if (!RiversEnabled.Value) return;
            try
            {
                // ── DIAGNOSTIC: F10 dumps the fishing-shack panel "Fish Count" truth ──
                Patches.FishingShackPatch.CheckDiagnosticHotkey();

                // ── Cheap, self-guarding diagnostics — run regardless of scene ──
                // Both are VerboseDiagnostics-gated and no-op until needed
                // (biome dump latches after one write; probe only acts on its
                // hotkey chord and null-checks GameManager/terrain itself).
                if (VerboseDiagnostics?.Value ?? false)
                {
                    Patches.BiomeStatsDumper.TryDump();
                    Patches.PathToTownProbe.CheckHotkey();
                }

                // Everything below is gameplay work (wildlife repair, save-load
                // restore, carve fallback), so it runs only while the gameplay
                // root scene 'Frontier' is loaded. Before v1.8.1 the menu was
                // gated only on a terrain-bearing scene existing, and the seed
                // preview loads 'Map' additively AT THE MENU: once the preview
                // cached its generator, this section ran every frame there
                // (the wildlife repair scanned the scene each frame, and a
                // gracefully finished preview would have let the carver loose
                // on the preview terrain). The BTS03 postfix resolves the save
                // name itself, so nothing here is needed before 'Frontier'.
                // History: a buildIndex<2 gate keyed on the ACTIVE scene
                // ('Frontier' idx 1, while terrain lives in the additive 'Map'
                // idx 2) killed OnUpdate in-game. Check NAMES across ALL loaded
                // scenes, never the active buildIndex.
                float now = UnityEngine.Time.unscaledTime;
                if (now >= _nextSceneCheckTime)
                {
                    _nextSceneCheckTime = now + 0.25f;
                    _gameplaySceneLoaded = SceneLoaded("Frontier");
                }
                if (!_gameplaySceneLoaded) return;

                // Prefer the cached generator from hooks. The FindObjectOfType
                // fallback is NOT cheap — profiling (FFPerfProbe, 2026-07-28)
                // measured 250-320ms PER SCAN — so it's throttled to 0.5s, waits
                // for the 'Map' scene that holds the generator, and adopts what
                // it finds so it never has to scan again.
                var tg = Patches.RiverSettingsPatch.CachedGenerator;
                if (tg == null)
                {
                    if (now < _nextGeneratorScanTime) return;
                    _nextGeneratorScanTime = now + 0.5f;
                    if (!SceneLoaded("Map")) return;
                    tg = UnityEngine.Object.FindObjectOfType<TerrainGen.TerrainGenerator>();
                    if (tg != null) Patches.RiverSettingsPatch.AdoptGenerator(tg);
                }
                if (tg != null && !_seenGenerator)
                {
                    _seenGenerator = true;
                    Log.Msg("[RR][Poll] TerrainGenerator visible to OnUpdate");
                }

                if (tg == null) return;

                // Wildlife-across-rivers repair (toggle-gated, one-shot per
                // scene). Self-guards: returns immediately if the toggle is off
                // or already done; retries until AnimalManager's spawn grid is
                // populated. Re-seeds cut-off regions on existing saves.
                Patches.WildlifeRiverPatch.TryRepairLoadedSpawnAreas();

                // ── Save-load river restoration ─────────────────────────────
                // The actual respawn is now driven by our Terrain2Builder
                // .BuildTerrainShared03 postfix — that method runs DURING
                // FF's terrain rebuild and clears the "Rivers" bucket via
                // CreateBucket. Spawning before then (which OnUpdate used
                // to do) caused the WaterPath GameObjects to be destroyed
                // by FF's load pipeline a moment later → invisible water.
                //
                // OnUpdate's job during save load is now: dump SaveManager
                // structure once for diagnostics, resolve the save name
                // and queue it (so the postfix has it ready), then bail
                // so the carver doesn't run. Spawn happens in the postfix.
                if (Patches.RiverSettingsPatch.IsLoadingSavedMap(tg))
                {
                    if (Patches.RiverPersistence.RestoredThisLoad) return;

                    if (!_dumpedSaveManager && (VerboseDiagnostics?.Value ?? false))
                    {
                        _dumpedSaveManager = true;
                        Patches.RiverPersistence.DumpSaveManager();
                    }
                    if (!Patches.RiverPersistence.RestorePending)
                    {
                        try
                        {
                            string? saveName = Patches.RiverPersistence.TryFindLoadedSaveName();
                            if (!string.IsNullOrEmpty(saveName))
                                Patches.RiverPersistence.MarkRestorePending(saveName!);
                        }
                        catch (System.Exception ex)
                        {
                            Log.Warning($"[RR] Save-name detection threw: {ex.Message}");
                        }
                    }
                    return; // postfix handles the spawn; carver must not run
                }

                // Carver checks FF's Terrain2 / TerrainManagerBase availability
                // internally and returns silently if either isn't ready yet.
                Patches.RiverCarver.CarveAllRivers(tg);
            }
            catch (System.Exception ex)
            {
                if (!_seenTerrain)
                    Log.Warning($"[RR][Poll] OnUpdate error: {ex.Message}");
            }
        }

    }
}
