# Rivers Restored: performance and content review (October 21, 2026)

## Status (November 5, 2026): shipped as v1.8.1

Committed on `main` and tagged `v1.8.1`; the GitHub release has the Release DLL attached. The
Workshop has 1.8.0: upload 1.8.1 with `STEAM_CHANGE_NOTE.md` and the refreshed
`STEAM_DESCRIPTION.md`. Verified in game before shipping: the sidecar migration on a real save, the
save-load hang fix, a quiet main menu after a preview, and the seed label on preview PNGs.

Shipped in v1.8.1:

- Fix first: town-keyed sidecars (`Patches/TownSaveKey.cs`), `.rivers` v4 with seed, legacy
  migration (coast by seed, rivers by a channel check on the loaded terrain), deferred first-save
  write flushed from `OnUpdate`, atomic writes, river sidecar written once per session.
- P1: `TypeCache.Get` replaces all 94 `AccessTools.TypeByName` calls; wrong-name-first chains for
  `WaterPlane`/`WaterChunk` reordered; per-frame watchdog deleted.
- P2: wildlife repair reads `UnitySingleton<GameManager>.Instance.animalManager`, retries at 2 Hz.
- P3 step 1: no live terrain writes, scans, or `SmoothHeightsNotify` before the terrain build
  (`RiverPersistence.TerrainBuiltThisScene`, set in the BTS03 prefix, decides).
- P5: typed WaterTypes for river-end marking and the pond swap; water-biome scan memoized; water
  and pond dumps, BTS03 dump, caption raw-difficulty line, and fishing-area line gated on Verbose.
- P6 (part): `OnUpdate` gameplay section gated on the `Frontier` scene; `PreviewOverlay.Instance`;
  seed read from the overlay's cached field; `FindUsableTerrainGenerator` skips the scan without a
  `Map` scene; mineral overlay deleted.
- P7: fishing postfix reorder, cached `id` accessor, interleaved duplicates.
- Ribbon wording fixed (`Plugin.cs`, `KeepClarityIntegration.cs`, `STEAM_DESCRIPTION.md`).
- Dead code removed: `TryRestore`, `ReadAndApplySidecar`, `TryReinvokeStage60`, `ResolveSidecarPath`,
  `SetVector3`, `SetFloat`, `DrawMineralOverlay`, `MineralTypeToColor`.
- Save-load hang after a timed-out preview fixed: see `2026-10-23_preview-wedges-save-load.md`.
- Saved preview PNGs carry their seed: a `SEED <code>` label and seed-first file names
  (`MapPreviewRenderer.PreviewSeedText`, set by `PreviewGenWorker`).

Deferred to v1.9.0: band-limited blur (P3 step 2), stopping the preview generator after the caption,
render speedups, lazy overlay creation, opt-in PNG saving, unloading the preview scene when leaving
New Game, `ForceWaterPlaneRebuild` removal experiment (its lookups are now cached).

What to look for in `Latest.log` while testing: `[RR][Carve]   Carving generator data only`,
`[RR][Persist] Saved N rivers (... seed S) from ... → ...\Save\{Town}_{timestamp}.rivers`,
`Save '...': town folder not created yet — sidecar write deferred` then a `deferred first save`
line, `Load: town sidecar ...` or `Load: legacy sidecar ... matches this map (x/y sampled control
points under water ...)`, and `[RR][Coast] Save: coast sidecar written to ...\{Town}_{timestamp}.coast`.

Review of v1.8.0 (commit 777fddd). Read-only: no code changed. Four review tracks ran in parallel
(runtime, generation, preview and save/load, content), and the load-bearing claims were re-checked
against the source, the decompile, and MelonLoader logs before they went into this document.

## Summary

- **Fix one save bug first.** Every town shares the same autosave sidecars (`AutoSave 1.rivers`,
  `AutoSave 1.coast`, and the `2` pair). Loading town A's autosave after town B autosaved gives town A
  town B's rivers, and town A loads without its sea water. See [Fix first](#fix-first-autosave-sidecars-collide-across-towns).
- **One helper removes most of the stalls.** The HarmonyX 2.10.2 that MelonLoader bundles caches nothing in
  `AccessTools.TypeByName`: each call walks every loaded type, about 45 ms per call. RR calls it about 90
  times across 14 files, including twice per frame on the New Settlement screen while the preview shows.
  Replacing it with `typeof()` or a memoizing resolver is the single biggest win.
- **New maps do 2.5-5 s of avoidable work.** The river carver writes every height cell to a live terrain
  that FF overwrites a moment later, and its smoothing pass blurs the whole bounding box of all rivers
  (the whole map on a Small map with two rivers).
- **The preview keeps the game busy long after the image is ready.** The image and caption are done
  6-14 s after a preview starts; FF's generator then keeps running 40+ s in the background. No retained
  log shows a preview generation ever finishing.
- **Content:** the best payoff-to-effort picks are the preview's playable-area outline, FF's dormant
  deep-water fish schools with seagulls, and wadeable fords (which fix the "river walls off deer and
  traps" problem at the root).

### Where the time goes

| When | Cost today | Avoidable | Main causes |
|---|---|---|---|
| New Settlement screen, preview on | ~45-90 ms per frame (inferred 7-20 FPS) | Nearly all | Per-frame `TypeByName` (P1) |
| Same, with **Rivers Don't Block Wildlife** on | +~250-350 ms per frame (inferred 2-3 FPS) | All | Per-frame `FindObjectOfType` (P2) |
| Each new map | +~3 s (Small) to 5-6 s (Large), one main-thread block | ~2.5-5 s | Dead terrain writes, blur scope, scans (P3, P5) |
| Each save load | ~1.9 s river restore | ~1.4-1.7 s | Type and object lookups (P1, P4) |
| Each preview | ~1 s restart freeze, 1.3-2 s render block, 0.7 s captions, 40+ s background generation | Most | P1, P6 |
| Each autosave | ~45-90 ms | All | `TypeByName` in the save prefix (P1) |

### How the numbers were measured

- Costs come from MelonLoader log timestamp gaps (`Logs\26-9-5_22-36-56.log` Large, `26-9-7_11-37-3.log`
  and `26-9-9_*.log` Small, and the October 21 `Latest.log` load). "Inferred" means derived, not timed.
- `TypeByName` at ~45 ms is consistent across dozens of samples (44-46 ms). The HarmonyX 2.10.2
  implementation was decompiled to confirm the mechanism: `Type.GetType(name)`, then
  `AllTypes().FirstOrDefault(t => t.FullName == name)`, then a second scan by `t.Name`, where `AllTypes()`
  calls `GetTypes()` on every loaded assembly. A miss scans twice and logs a warning.
- `FindObjectOfType` at the menu costs 250-350 ms (2026-07-28 FFPerfProbe hunt; 347-355 ms for the
  `PreviewOverlay` lookup in the September logs).
- The FF Profiler captures in `UserData\FFProfiler\` time vanilla methods only, so they can't see RR's own
  code. To confirm the menu numbers after a fix, run FFPerfProbe (it times every mod callback and counts
  `Find*` calls per mod), then remove `FFPerfProbe.dll`.

## Fix first: autosave sidecars collide across towns

**Severity:** high (wrong rivers or a missing sea on load). **Confidence:** high, verified on disk.

- FF names every town's autosaves `AutoSave 1` and `AutoSave 2` (`SaveManager.AutoSave`,
  `ff_full_dlc.cs:183463`).
- RR writes river sidecars flat into `Save\` under the bare save name
  (`Patches/RiverPersistence.cs:689-701`) and loads that flat path first (`:712-718`). The coast sidecar
  does the same. Your `Save` folder holds `AutoSave 1.rivers`, `AutoSave 2.rivers`, `AutoSave 1.coast`,
  and `AutoSave 2.coast`, shared by every town.
- The `.rivers` header is magic, version, and river count (`RiverPersistence.cs:753-755`): no seed, no
  town. Town A's autosave therefore loads town B's rivers.
- The `.coast` loader checks the seed (`CoastPersistence.PlanForLoadingSave`), rejects the mismatch, and
  "leaves the map as saved". The generator's height data is rebuilt from the seed on load, so without the
  re-carve no ocean basin is classified and town A loads without its sea water (the changelog already
  notes that a coast save loaded without RR loses its water).
- Two towns with the same name also collide on manual saves.
- The fleet notes list RR as already safe from this trap. They're wrong (corrected in memory).

**Fix.** Key both sidecars on the town folder, exactly like `EssentialProvisions/src/Common/SaveIdentity.cs`
(`SaveManager.GameFolder(activeSaveFileName)`, falling back to `SaveManager.lastGameFolder`, latch reset on
scene change). RR's semantics fit this well: a town's rivers and coast never change after generation, so
one sidecar per town is correct for every save of that town.

1. Write `Save\<TownFolder>.rivers` and `Save\<TownFolder>.coast` (or files inside the town folder).
2. Add seed and map size to the `.rivers` header (bump `SIDECAR_VERSION`) and reject a mismatch on load,
   as `.coast` does.
3. Migrate on load, in order: the town-keyed file; then `<TownName>.rivers`, where the town name is the
   folder prefix before `_timestamp` (a town's manual-save sidecar is valid for all of its saves); then
   the legacy bare-name file. Accept a legacy `AutoSave N.coast` only when its seed matches (the check
   exists today). A legacy `AutoSave N.rivers` has no seed, so validate it against the map instead:
   sample a few dozen of its control points on the loaded terrain and accept it only if most sit in a
   channel below the water surface. If neither check passes, load without rivers and log why.
4. Write the sidecar once per town instead of on every save, since it never changes (15-50 KB per
   autosave today). Write to a temp file and swap it in, so a crash can't truncate it
   (`RiverPersistence.cs:750`, `CoastPersistence.cs:81` write in place today).

## Performance findings

Ranked by player impact. Each item lists the files, the cost, the fix, and the risk.

### P1. Uncached `AccessTools.TypeByName` (~45 ms per call)

**Who:** everyone (load and save paths); preview users (per frame). **Confidence:** high.

Per-frame call sites at the menu:

- `Patches/PreviewOverlay.cs:767` calls `ReadStaticProp("SettingsManager", ...)` (`:847-866`) from
  `HandleAutoRegen` (`:719`), which `Update` calls every frame (`:228`) on the Start scene while the
  overlay is visible.
- `Patches/PreviewGenWorker.cs:715-761` `TickUnloadWatchdog`, called every frame from
  `PreviewOverlay.cs:186`, runs `TypeByName("GameManager")` whenever the preview's Map scene is loaded and
  no generation is running. The Map scene stays loaded until **Start** (`PreviewGenWorker.cs:587` keeps
  it for reuse), so this runs for the rest of the menu session. The check it guards can never succeed:
  `GetProperty("Instance", Public | Static)` doesn't see a static inherited from `UnitySingleton<T>`
  without `BindingFlags.FlattenHierarchy`.
- `Patches/WildlifeRiverPatch.cs:165, 175` (see P2).
- Evidence: the 0.30 s auto-regen debounce fired after 0.34-0.37 s (September 5) and 0.445-0.450 s
  (September 7), which means 40-150 ms frames on that screen.

Per-event call sites (each call ~45 ms):

- Load: `RiverPersistence.cs:174, 295, 354-356, 464-465, 1051-1053, 1379-1385, 1685-1735, 1844`;
  `RiverWaterAreaBuilder.cs:1118-1121`; `FishingShackPatch.cs:277, 375`. The river restore measures
  1.80-1.92 s, of which the real work is ~0.3 s.
- `ForceWaterPlaneRebuild` (`RiverPersistence.cs:1665-1855`) looks up `"TerrainGen.WaterPlane"` and
  `"TerrainGen.WaterChunk"`, which don't exist under those names (the types have no namespace), so each
  miss scans every type twice before the fallback name hits.
- Preview: `PreviewGenWorker.cs:855, 893, 970, 1029, 1074`; `MapPreviewRenderer.cs:350, 357, 706, 807,
  808, 820, 1140, 1192`; `BuildRichCaption` (`PreviewGenWorker.cs:1248-1370`, eight calls, run twice per
  preview at `:512` and `:578`; four of them only feed an ungated "Difficulty raw values" log line).
- Save: `RiverPersistence.cs:522` (`SavePrefix`, every save and autosave) and `:852`.

**Fix.** RR already compiles against `Assembly-CSharp` (it uses `TerrainGen.TerrainGenerator`,
`SaveManager`, and `tg.Data.useSavedMap` directly in places). Use `typeof()` and typed members where the
type is public, and a memoizing resolver everywhere else:

```csharp
internal static class Types
{
    private static readonly Assembly FF = typeof(TerrainGen.TerrainGenerator).Assembly;
    private static readonly Dictionary<string, Type?> Cache = new Dictionary<string, Type?>();

    public static Type? Get(string name)
    {
        if (Cache.TryGetValue(name, out var t)) return t;
        t = FF.GetType(name, false) ?? AccessTools.TypeByName(name);
        if (t != null) Cache[name] = t;   // cache misses only after the first scene load
        return t;
    }
}
```

Typed replacements that cover most hot sites: `SettingsManager.mapSizeValue` (static property),
`UnitySingleton<GameManager>.Instance`, `UnitySingletonPersistent<SettingsManager>.Instance`,
`SaveManager.activeSaveFileName` and `SaveManager.folderName` (public statics, as
`CoastPersistence.cs:97` already does), `tg.Data.useSavedMap` (replaces the per-frame reflection in
`RiverSettingsPatch.IsLoadingSavedMap`, `:1043`). Delete `IsGameplayContextActive` and the watchdog, or
replace them with a `"Frontier"` scene-name check.

**Risk:** low. Typed access fails at JIT time if Crate renames a member, instead of degrading silently;
keep the call sites inside the existing `try` blocks. **Saves:** the per-frame menu cost, ~1.1-1.4 s per
preview, ~1.1 s per load, ~45-90 ms per autosave.

### P2. Wildlife repair scans the scene every frame (toggle on)

**Who:** players with **Rivers Don't Block Wildlife** on (default off). **Confidence:** high on the code
path, medium on the frame-time attribution.

- `WildlifeRiverPatch.TryRepairLoadedSpawnAreas` (`:159-224`), called every frame from `Plugin.cs:1439`,
  runs `TypeByName("AnimalManager")` and `FindObjectOfType(amType)` with no throttle and retries next
  frame until `spawnAreaGrid` is populated.
- In gameplay that covers the whole load: the generator is cached at `PreGenerateShared`, early in the
  load, and the spawn grid fills near the end.
- At the menu it never ends. `PreGenerateSharedPrefix` fires during the preview (log, 22:37:40.707), so
  `CachedGenerator` holds the preview's generator and `OnUpdate` keeps going; the menu has no
  `AnimalManager`, so the scan repeats every frame until **Start**.

**Fix.** `UnitySingleton<GameManager>.Instance?.animalManager` is a plain static read
(`UnitySingleton<T>.Instance` has no `Find` fallback, `ff_full_dlc.cs:375743`; `GameManager.animalManager`
is public, `:96428`). Cache the `FieldInfo` and `MethodInfo` handles, throttle retries to 0.5 s, and return
early while `PreviewGenWorker.HasActivePreviewState()` is true.

### P3. New-map river carve: dead terrain writes and a whole-box blur

**Who:** everyone, once per new map (skipped on load). **Confidence:** high.

- The carver writes each lowered cell to `heightNoise` and also to the live terrain through
  `setHeightMI.Invoke(tm, new object[] { x, z, h })`: `BresenhamCarve`/`DropDisc` (`RiverCarver.cs:620-629`,
  `:827`) and `SmoothBoxBlur` (`:990-1050`). Each `Invoke` costs 1.1-1.9 us plus ~120 B of garbage, and
  discs advance one cell at a time, so bank cells are written ~30 times.
- Those live writes are dead. `Terrain2Builder.GenSliced_BuildTerrainGenerated` rewrites every heightmap
  cell from `generationData.heightNoise` after generation (`ff_full_dlc.cs:17381-17387`), and the carve
  runs before that, from the Stage 40 carrier. `SmoothHeightsNotify` throws a `NullReferenceException` in
  every carve log because the terrain isn't built yet.
- The blur covers every interior cell of the bounding box of all rivers, padded, for `SmoothPasses` (12)
  passes, with no band around the rivers. Logs: Large, two rivers, box `[0,121 .. 511,465]`, 1.84 M
  writes in 1.92 s; Small, two rivers, box `[2,0 .. 255,255]`, the whole map, 676 k writes in 0.68 s.
- Measured carve totals: Small one river ~0.67 s; Small two rivers ~1.17 s; Large two rivers ~3.0 s
  (1.09 s carve, 1.92 s blur, ~340 MB garbage). Code defaults for jitter (5.0/3.0, `Plugin.cs:397`) are
  higher than the logged runs (1.64/0.38), so default players likely pay more.
- Visual side effect: 12 passes of a 3x3 box blur is roughly a 14 m Gaussian over everything in the box,
  so hills, ridges, and peaks between and around rivers get softened. That looks unintended.

**Fix, in two steps.**

1. v1.8.1, no visual change: stop writing the live terrain when the carve runs before the terrain build
   (the normal path). Remove the two `FindObjectOfType` calls (`RiverCarver.cs:341-344`), the
   `ControlTextures` reflection, and `SmoothHeightsNotify`. Keep a fallback only for a carve that runs
   after the build: bind `Action<int,int,float>` once with `Delegate.CreateDelegate` and write each dirty
   cell once after the blur. Expected: ~3 s becomes well under 0.5 s on Large.
2. Later, visible change: band-limit the blur to cells within `outerRadius + passes` of the path. Maps
   keep their hills, and the blur drops to ~0.1 s. Same seed gives different terrain than 1.8.0, so call
   it out in the changelog.

Caveat from the generation review: `BuildTerrainShared00` samples live normals for `cliffPieces` before
the overwrite, but `cliffPieces` is empty in shipped data. Log its length once to be sure.

### P4. Load path and water-plane rebuild

**Who:** everyone with a sidecar, every load. **Confidence:** high on cost, medium-high on redundancy.

- `ForceWaterPlaneRebuild` runs on generation (`RiverSettingsPatch.cs:727`) and on load
  (`RiverPersistence.cs:430`). Measured: ~0.73 s per Small generation, ~1.84 s per Large generation,
  ~0.9 s per load, mostly the uncached type lookups in P1 plus a synchronous chunk build.
- It may be redundant: `Sliced_OnGenerated` ends with `WaterPlane.Sliced_Rebuild`, which cleans and
  rebuilds every chunk from `generationData.waterAreas`, and on load the BTS03 postfix runs before that
  rebuild after `AddPrebuiltWaterAreas` has added RR's polygons. The code comments claim FF skips the
  chunk build, so treat removal as an experiment: cache the types first (safe), then try removing both
  calls and check river water on a fresh map and a reload.
- `TryFindLoadedSaveName` (`RiverPersistence.cs:1051-1053`) and the BTS03 hooks (`:354-356`, `:465`) look
  up `SaveManager` by name and then `FindObjectOfType` it only to read public statics.
- The sidecar format itself is fine: binary, 15-52 KB, read in ~2 ms.

### P5. Generation-time scans and ungated diagnostics

**Who:** everyone, per new map (some also per preview). **Confidence:** high (WaterType), medium (biome).

- `Resources.FindObjectsOfTypeAll` costs 0.35-0.49 s per call site: `RiverSettingsPatch.cs:1148` (every
  generation and every preview), `:1217` (ungated diagnostic, once per process), `:1318`
  (`PondUseLakeMaterial`, on by default), `:1987` (`FindWaterBiome`, each gameplay generation; its
  heuristic misses in every log), and `RiverWaterAreaBuilder.cs:1204`. Iterate
  `tg.waterSettings.lakeTypes` plus `oceanType` instead (the same four WaterTypes; `CoastCarver.cs:128`
  already uses typed access), and fall back to `defaultBiome` for the biome.
- Ungated diagnostics: `DumpWaterSettings` (`RiverSettingsPatch.cs:1005`, `:1757`, ~140 log lines),
  `DumpPondVsLakeFields`, the BTS03 water-area dump (`RiverPersistence.cs:322-339`, every load), and the
  "Difficulty raw values" caption lines. Gate them behind `VerboseDiagnostics`. `BiomeStatsDumper`
  is gated but doesn't latch on failure, so with Verbose on it rescans every frame until it succeeds.
- Smaller items (each under ~60 ms): the first `BuildAndAddForAllRivers` pass (`RiverSettingsPatch.cs:576`)
  is erased by Stage 50's `waterAreas.Clear()`; `CoastCarver.Carve` runs three times per generation and
  twice per load (`CoastPatches.cs:111, 267, 284`) and `CoastlineAt` (`CoastCarver.cs:70`) computes three
  sines per cell for a per-row value; `RiverToSea.cs:141` uses `Invoke` per recursion step;
  `TryGetPointXZ` (`RiverCarver.cs:1030`, `RiverWaterAreaBuilder.cs:1284`) allocates and reflects per
  control point where `((TerrainRiver.ControlPoint)pt).pos` works.

### P6. Preview pipeline

**Who:** preview users (the preview prefs default to off). **Confidence:** high unless noted.

- **The generator keeps running after the image is ready.** The polling loop
  (`PreviewGenWorker.cs:464-532`) waits for `tg.generating` to clear; it was still set 41-52 s after the
  wait began in every logged run, long after "Caption built early" (6.5-13.5 s after the start). No
  retained log contains `graceful=True`. The soft-restart path already stops a running generation safely
  (`StopWorkerCoroutines`, `:767-786`), so call the same stop once `CaptionReady` is true and keep
  `IsPreviewActive` set. Risk: medium; a half-finished generator could change the next run's output, so
  compare saved PNGs for the same seed before and after. Confidence: medium.
- **Each restart freezes the UI for ~1 s (1.7 s cold):** `FindObjectOfType<PreviewOverlay>()` at
  `PreviewGenWorker.cs:138, 252, 604` (~350 ms each); `TryReadSeedFromUI` (`:823-841`) runs
  `FindObjectsOfTypeAll<TMP_InputField>()` (390-400 ms) although the overlay already caches the field;
  five `TypeByName` calls. Add a static `PreviewOverlay.Instance`, pass the overlay's seed text and map
  size into `TriggerPreviewSoftRestart`, check `_cancelled` before the generator starts, and raise the
  300 ms debounce (`PreviewOverlay.cs:143`) to about 0.8 s so slider pauses don't restart it repeatedly.
- **The render blocks one frame for 1.3-2 s:** 11 `TypeByName` calls (~0.5 s); `DrawMineralOverlay`
  (`MapPreviewRenderer.cs:702-786`) is dead (FF's `MineralManager` has `mineralSites`/`claySites`, not
  the member names it probes, and every render logs "0 markers") but still pays a `FindObjectOfType`;
  `MethodInfo.Invoke(Contains)` per area and cell in the biome map (`:897-910`) where the public
  `TerrainPoly.Contains` works directly; the pixel pass (`:196-325`) recomputes shading for 589,824 pixels
  over a 65 k-262 k cell heightmap (cache per-cell color); the water-depth pass (`:484-574`) is
  O(W x H x 81) where an integral image makes it O(W x H).
- **PNGs:** each is 0.82-1.1 MB (per-pixel noise defeats compression), 25 kept is ~22 MB, nothing reads
  them, and the prune calls `File.GetLastWriteTimeUtc` inside the sort comparator. Make saving opt-in.
- **Built for everyone:** `Plugin.cs:1322-1336` spawns the overlay on the first scene load regardless of
  prefs, and its setup runs two `FindObjectsOfTypeAll<Sprite>` scans and one `<TMP_FontAsset>` scan
  (283-402 ms per launch). Create it when `ShowPreviewOverlay` turns on.
- **Memory held:** the Map scene stays loaded until **Start**, and `LatestPreview` (~4.7 MB with its CPU
  copy) is never destroyed. Unload in `HandleAutoRegen`'s left-the-Start-scene branch and destroy the
  texture in `HardCancel(true)`. Each render also allocates 5-9 MB of large-object garbage; reuse buffers.
- **`OnUpdate` does gameplay work during the preview.** Nothing in `Plugin.cs:1418-1480` checks preview
  state. Before the generator is cached, the fallback `FindObjectOfType<TerrainGenerator>` runs every
  0.5 s at the menu (log: "TerrainGenerator visible to OnUpdate" at 22:37:36.664, four seconds before
  `PreGenerateShared`), and its result goes into a local, not the cache. After a graceful preview finish
  (`IsPreviewActive` cleared at `PreviewGenWorker.cs:548` while the scene stays loaded), `CarveAllRivers`
  would proceed against the preview terrain, polling two `FindObjectOfType` calls every 0.5 s and, if it
  finds `Terrain2Manager`, carving the preview scene at the menu. Latent today, live the day the preview
  finishes faster. Fix: `if (PreviewGenWorker.HasActivePreviewState()) return;` before the generator
  section, and store the fallback result in the cache.

### P7. Small runtime items

- `CreateFishingAreasPostfix` (`FishingShackPatch.cs:789-854`) runs on every `CreateFishingAreas`
  call, including each placement-ghost move (`ff_full_dlc.cs:135723`) and fish-HUD hover (`:317481`). It
  calls `GetEffectiveValues()` (20 pref reads plus a reflective map-size read and an enum `ToString`)
  before the cheap `RiverFishAreaIds.Count == 0` check, reflects `id` twice per list entry
  (`TryGetFishingAreaId`, `:856-871`), and logs one ungated line per call. Reorder the checks, cache the
  accessor, and gate the log.
- The same postfix appends each river area's copies back to back (area 1 x8, area 2 x8, ...). FF's
  `GetRandomFishingAreaForAgent` (`ff_full_dlc.cs:342627`) walks the list round-robin, so fishermen get
  the same spot eight times in a row, and an unreachable area costs eight path checks. Interleave the
  copies instead.
- Patches for opt-in or diagnostic features are installed for everyone: the `DoesGeneralPathExistToTown`
  postfix and the `IsValidForSpawnOrWanderPoint` prefix plus finalizer (`WildlifeRiverPatch.cs:73-99`),
  and the `UpdateText` diagnostic postfix. The call sites are event-driven, so the cost is negligible;
  patching only when the toggle is on is still cleaner.

### Corrections to docs and notes

- **The ribbon isn't a CPU cost.** FF's `WaterPath` (`ff_full_dlc.cs:491003`) builds its mesh once and
  has no `Update`; the flow animation runs entirely in the shader, and RR has no per-frame ribbon code.
  Turning ribbons off saves GPU time (transparent overdraw, one draw call per river). Fix the wording in
  the `EnableRibbonAnimation` description (`Plugin.cs:806-808`) and in the Workshop "Performance Notes".
- **The fleet notes say RR is safe from the save-identity trap.** It isn't (see Fix first). Memory is
  corrected.
- **Other fleet mods treat the preview's Map scene as a gameplay map.** When the preview loads `Map`
  additively at the menu, Warden of the Wilds logs "Map scene loaded — initialising systems" and schedules
  its fox spawn loop, Tended Wilds runs its `OnSceneWasLoaded('Map')` path, and Sovereign Boons sets age
  cutoffs. Those mods should ignore `Map` loads while `Frontier` isn't loaded.

### Latent bugs noticed along the way

- `PreviewGenWorker.cs:1074-1079`: the same missing `FlattenHierarchy` means `SettingsManager.Instance`
  is always null here, so the preview never copies `SettingsManager.mapType` into `tgc.terrainType`.
  Probably benign today (vanilla UI leaves it at Default); it matters if RR exposes Coastline or Island.
- `MapPreviewRenderer.cs:667-668` sets `RenderedThisGen` after `File.WriteAllBytes`, so an IO error
  makes every later carrier stage re-render (1-2 s each) and the early caption never fires.
- **Show Preview Overlay** on with **Enable Map Preview Render** off runs full generations that never
  render (`PreviewOverlay.cs:215` checks only the first pref).
- Dead code: `AddWaterAreaWithPanguMerge` (`RiverWaterAreaBuilder.cs:407-627`), `PopulateBoundsFromSidecar`
  (`:925`), and `DrawMineralOverlay`. "Cells slammed" counts writes, not cells. `waterPainted`
  (`MapPreviewRenderer.cs:444`) counts overlapping paints, so `LastWaterPct` can overstate coverage.

### Checked and clean

`MapEdgePatches` (its `GetPathingGridRect` callers are event-driven and the plan is cached per save),
`RiverWaterAreaBuilder` builds (7-9 ms per river on Large; its keys implement `IEquatable`), the Keep
Clarity registration, `WaterValueOverridePatch`, `ApplyRiverFlowBias`, `PathToTownProbe` (Verbose only),
and `OnUpdate` after a carve or restore (flag checks plus two reflective reads per frame).

## Proposed release plan

### v1.8.1: save fix and performance (no visual change)

1. Town-keyed sidecars with seed checks and legacy migration (Fix first).
2. The `Types` resolver and typed access across all ~90 `TypeByName` sites (P1); delete the watchdog.
3. Wildlife repair: static `animalManager`, throttle, skip during the preview (P2).
4. `OnUpdate` returns early while preview state is active (P6, last bullet).
5. Carver step 1: no live writes, no `FindObjectOfType`, no `SmoothHeightsNotify` (P3).
6. Typed WaterType iteration instead of `FindObjectsOfTypeAll`; gate the ungated dumps (P5).
7. Preview quick wins: `PreviewOverlay.Instance`, pass the seed from the overlay, delete
   `DrawMineralOverlay`, lazy overlay creation, opt-in PNG saving, unload the Map scene when leaving New
   Game (P6).
8. Fishing postfix tidy-up and the ribbon wording fix (P7, Corrections).

Test plan:

1. Generate the same Small and Large seeds on 1.8.0 and 1.8.1 and compare the in-game terrain and the
   preview PNG; they should match.
2. Compare the `[RR][Carve]` and load timings in `Latest.log` before and after.
3. Two towns: play A until it autosaves, play B until it autosaves, load A's autosave. A must keep its
   own rivers and sea.
4. Load an existing pre-1.8.1 save (manual and autosave) to exercise the migration.
5. Sit on New Settlement with the preview on, toggle on and off, with FFPerfProbe; expect a flat frame
   time. Then click **Start** and confirm the gameplay load and the river restore.

Then upload 1.8.1 to the Workshop as the one batch that replaces 1.5.6, so subscribers get the save fix
and the menu fixes together.

### v1.9.0: preview finishing, terrain fidelity, and content

The band-limited blur (P3 step 2), stopping the preview generator after the caption (P6), the render
speedups (per-cell shading cache, integral-image water pass, typed `Contains`), and the content picks
below.

## Content opportunities

Line numbers in this section refer to the October 9, 2026 decompile,
`AssemblyCSharp_Decompiled_2026-10-09/Assembly-CSharp.decompiled.cs`, unless they say `ff_full_dlc.cs`. Existence of each key field was re-checked in `ff_full_dlc.cs`.

Ranked by payoff relative to effort:

| # | Idea | Effort | Risk | Payoff |
|---|---|---|---|---|
| 1 | Preview playable-area outline | S | Low | Shows exactly what you can build on |
| 2 | Deep-water fish schools and seagulls | S | Low | Living sea and big lakes; Dockmaster synergy |
| 3 | Wadeable fords | M | Medium | Rivers stop walling off deer, traps, and work |
| 4 | Coast dressing: dune grass and the SaltMarsh biome | S / M | Low / Medium | Distinct coasts, clay and sand sites |
| 5 | Shaped coasts from FF's Coastline (and Island) templates | M / L | Medium / High | Bays and corner seas instead of a straight band |
| 6 | Riverside start preference | S-M | Low | New towns start near their water |
| 7 | Riverside farm resilience (opt-in) | S-M | Low | Farm siting matters; drought stops being uniform |
| 8 | Rivers as clean water (opt-in) | S | Medium (balance) | Healthier riverside towns |
| 9 | Wasteland preset | S | Low | Covers the sixth map type |
| 10 | Shareable map code (seed plus RR settings) | M | Low | Reproducible RR maps for the community |
| 11 | Map extras: mountain peaks, decorative roads, lakes slider | S each | Medium | Terrain variety |

1. **Preview playable-area outline.** Draw the playable rectangle and dim the border band, following
   `PlayableInset`. Already designed in the knowledge base (`project-coastal-maps/STATUS.md:20`,
   `HANDOFF.md:77-80`), and it answers "the preview shows more map than I get."
2. **Deep-water fish schools and seagulls.** `FishingManager.spawnDeepWaterFish` (field at
   `ff_full_dlc.cs:153108`; shipped data sets it to 0) gates deep schools in the `FishArea` constructor
   (`ff_full_dlc.cs:152878`). The deep prefab `FishSchoolLarge` carries a +120% bonus and
   `attractSeagulls`; `SeagullSpawner` (`ff_full_dlc.cs:33381`, active days 78-354), the `Seagull` prefab,
   jumping-fish VFX, and the `harbor_amb_seagulls_04` clip all ship, and the gull system builds flocks only
   for those schools. Set the flag before `FishingManager.Initialize` on new games (loaded saves keep their
   saved schools). Schools need areas of 150,000 or more, so the sea and big lakes qualify and most river
   polygons don't; confirm with the F10 dump. `FishingDock` productivity counts non-shoreline schools,
   which gives the Dockmaster's boathouse a reason to exist.
3. **Wadeable fords.** The NavMesh volume floor is `seaLevel + pathingSeaLevelModifier` with the modifier
   at -0.7 (`ff_full_dlc.cs:100167`, `:100248`), so terrain under less than 0.7 m of water stays
   walkable; `Overlap_ShallowWater` and shore blockers exist because wading is real. FF's own crossing
   idea is dead in data (`crossingDepth` 0.4 vs `minDepth` 2.5). RR carves trenches ~3 m deep today
   (water 2.42 m, trench -0.58 m in the Large log). Raise the bed to ~0.5 m below the surface on
   20-30 m stretches. `InWater` is set only on non-NavMesh nodes, so the BridgesOnly flood fill that gates
   deer, trap points, and work reconnects at fords, which fixes the knowledge base's biggest downstream
   river problem at the root. Bridges stay useful (speed bonus). Raiders can wade too. Spike first:
   confirm villagers path and the flood fill joins across one test ford.
4. **Coast dressing.** `TerrainDetailMesh_GrassDunes01A` and its four seasonal textures are referenced by
   none of the 19 `DetailCollection`s; append it to `DetailCollection_Ocean` before Stage 20.
   `TerrainBiome_SaltMarsh` sits in no theme: beach-type, lowest 9% of heights, wetland ground, dead trees,
   willows, swamp overlay, plus clay and sand mineral sites. Add a copy to `generator.biomes` on coast
   maps in a `GenerateInternal` postfix, and test that its GUIDs resolve on reload.
5. **Shaped coasts.** `TerrainGeneratorController.TerrainType { Default, Coastline, Island }`
   (`ff_full_dlc.cs:17517`) selects a water template in `GenerateWaterMap`: five `ElevationMap_Coastal`
   textures open one or two edges with bays (19-31% sea) and five `ElevationMap_Island` textures flood
   all four edges (37-40%). Only `SettingsManager.mapType` feeds it, and no UI sets it. Write it in the
   `GenerateInternal` prefix RR already owns (`WaterValueOverridePatch.cs`; `SettingsManager.SetDefaultMapSettings`
   resets it, so write per generation), make the border-ring mirror skip stamps where the water map is
   dark, and add a `mapShape` field to the sidecar. Island needs a land corridor or custom arrivals,
   because immigrants, raiders, and wagons all need a land path from an edge. Fix the `FlattenHierarchy`
   preview bug first so the preview shows the shape.
6. **Riverside start preference.** Auto start picks the flattest cell with no water term; a postfix can
   prefer cells within N m of a river or the coast. The `startMode` getter is hard-wired to Auto, and
   Explore mode has its unit and UI prefabs if you ever want more.
7. **Riverside farm resilience.** `Cropfield.ApplyDrought(float percentDiesOnDroughtOverride = 0f)`
   (`ff_full_dlc.cs:23998`) and `ApplyHeatStress` accept overrides nobody passes. A prefix can pass a
   smaller loss for fields within N m of an RR shoreline. Wells already gain up to +30 water-table points
   within 120 m of lake-type shorelines, and RR rivers count because they borrow `lakeTypes[0]` (keep
   that; the ocean never counts).
8. **Rivers as clean water.** `DF_Water` reads `isNearCleanWater`, which only wells set. A postfix on
   `VillagerHealth.DetermineIfNearWater` can set it within R m of an RR river. That switches off the
   water-gated diseases (cholera, dysentery) near rivers, so keep it opt-in.
9. **Wasteland preset.** FF has six map types; RR has five presets.
10. **Shareable map code.** A seed alone doesn't reproduce an RR map, because RR's settings change it.
    Embed the settings in the PNG (the Seed Share Bank "SeedCard" design in
    `Knowledge/FF-Modding-Knowledge/project-seed-bank/design-notes.md`) and offer a copy-and-paste code.
11. **Map extras.** `enableMountainPeaks` is false in data with `RockMountain01A-03A` authored (it uses
    its own RNG and re-runs on load, so set it on generate and load); Stage 70 decorative roads
    (`generateRoads` false in data, `numRoads` 4), which pair well with fords; and `mapLakeValue`, pinned
    at 0.5 and not encoded in the seed string, which changes terrain from a given seed.

Also from the backlog: a second or corner coast edge and coves (coast M2), the `RiverEdgeToEdgePreferred`
toggle (~20 lines, `V0_2_PLAN.md:161`), and docks and sea trade parked in the CoastalKingdom README.

### Ruled out

- Waterfalls, deltas, estuaries, sand bars, oxbows: no code and no assets.
- River or swamp WaterTypes: only Pond, LakeSmall, LakeLarge, and Ocean exist.
- Mills, water wheels, ferries, salt works: none among FF's 223 buildings.
- Flooding, tides, and changing water levels: no code. Freezing is visual only and skips river ribbons.
- Fish species: FF has a single `ItemFish`, and harvested items are a compiled enum.
- Beach items (shells, driftwood, salt) and sea events (traders, raiders, shipwrecks): none; arrivals use
  land paths from edge points.
- River or waterfall ambient audio: no clips ship.
- Branching rivers and tributaries: blocked by the single-path walker and the lake-shaped polygon
  requirement (`V0_2_PLAN.md:12, 65-70, 170`).

### Strategic note

A Crate forum post on October 13, 2026 rumors a water-themed DLC, and RR's Workshop disclaimer promises to
retire the mod if Crate ships rivers. Favor small, fast content (items 1-4) over large bets like Island
maps until that rumor resolves.
