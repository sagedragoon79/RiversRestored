# Map preview wedges the next save load (2026-10-23)

**Shipped in v1.8.1 (November 5, 2026).** A and B below are in the release. SageDragoon retested in
game before shipping: a save loaded normally after a preview, with the `[RR][StartGame]` teardown line
in the log.

- **A:** `StartNewGamePatch.cs` also prefixes the private
  `StartSceneManager.StartGame(SavedGameMetaData, bool)` (main-menu Load and Continue) with
  `HardCancel(unload: true)`, skipped when `PreviewGenWorker.HasPreviewToCancel()` is false. Log:
  `[RR][StartGame] Prefix installed on StartSceneManager.StartGame (save loads).` at startup and
  `[RR][StartGame] Loading a save — hard-cancelling preview worker + unloading Map scene.` on use.
- **B:** `PreviewGenWorker.TryGetPreviewMapScene` returns RR's own `Map` scene (handle recorded in
  `LoadMapScene`) or, only while no `Frontier` scene is loaded, any `Map`. `StopWorkerCoroutines`,
  `HardCancel`'s unload, `UnloadMapScene`, and `FindTerrainGeneratorInMapScene` all go through it, so
  none can touch FF's gameplay `Map`. The handle clears on every unload and teardown path.
- Not done: tearing down at the 60 s timeout (the gate still stays set until the next preview or
  load), and the reason the preview gen overruns 60 s at all (the 1.9.0 "stop the generator after the
  caption" item would remove it).

**Original state:** Diagnosed, not fixed. Nothing written, nothing built, nothing committed. A map preview
that blows its 60 s timeout leaves `IsPreviewActive` set with no owner; the next **save load** then
trips the `OnSceneWasInitialized` branch that `Plugin.cs:1299` itself warns must never fire on a
gameplay load, and `StopWorkerCoroutines()` kills Farthest Frontier's own generation coroutines. The
load hangs forever at **0 % CPU** with no exception. Reproduced once, against
`Wendigoville_20262210020356`, with the game left wedged for 8 minutes.

Workaround until it is fixed: don't open the new-game screen before loading a save, or set
`ShowPreviewOverlay = false` in `[RiversRestored]` with the game closed.

## The failure, end to end

From `MelonLoader/Logs/26-10-23_21-6-21.log`:

| Time | What happened |
|---|---|
| `21:10:00` | `[RR][PreviewOverlay] AutoRegen first-show: size='Medium' seed='28F5E46646D'` — new-game screen, advanced settings panel visible |
| `21:10:01` | No existing TerrainGenerator, so RR loads the `Map` scene additively |
| `21:10:06` | `Activator.CreateInstance(TerrainGeneratorThread) failed: Default constructor not found` → `[Heal] generatorThread ← single-arg ctor(TerrainGenerator)` |
| `21:10:06` | `Stage 60 partial (expected): NullReferenceException at TerrainGen.TerrainGenerator.GridTrace` |
| `21:11:02` | `Inner gen wait HARD-timed out at 60.0s (tg.generating still True). Leaving IsPreviewActive set` |
| `21:12:21` | Player loads save `Wendigoville_20262210020356` |
| `21:12:36` | `[RR] Map scene init from FF with stale preview state — hard-cancelling.` |
| `21:12:43` | Warden of the Wilds catch-up sweep finds **no buildings** |
| `21:14:36` | Live-Stock Market gives up after 120 s: no trading post exists |
| `21:20` | Still nothing. Process measured at **0.00 CPU seconds over 5 s wall**, 4,992 MB resident, window responding, no exception anywhere in the log |

Zero CPU rules out slow generation. The load is waiting on work that was cancelled out from under it.

## Why it happens (verified in code, not inferred)

**1. The timeout deliberately leaks the gate.** `PreviewGenWorker.cs:547`:

```csharp
if (genCompletedGracefully)
    IsPreviewActive = false;
```

On the timeout path `genCompletedGracefully` is false, so the gate stays set. That is on purpose — the
comment above it explains that the inner gen is still running on a sibling coroutine and clearing the
gate early would let `RiverCarver` / `ForceWaterPlaneRebuild` mutate a scene FF is about to adopt,
costing a 3-minute `UnloadUnusedAssets` stall. The log line says the gate "clears on next preview
start or HardCancel". **Loading a save is neither.**

**2. The gate alone is enough to arm the dangerous branch.** `PreviewGenWorker.cs:194`:

```csharp
public static bool HasActivePreviewState()
{
    return _busy || _mapSceneLoadedByUs || _sceneInitPending || IsPreviewActive;
}
```

**3. There is no HardCancel on the load-save path.** Exactly two callers exist:

- `StartNewGamePatch.cs:69` — `HardCancel(unload: true)`, prefix on
  `StartSceneManager.StartNewGame(string, string)` (decompile **105225**)
- `Plugin.cs:1308` — `HardCancel(unload: false)`, from `OnSceneWasInitialized`

`StartNewGame` is only the **new-game** funnel. Loading a save goes through the private sibling
`StartSceneManager.StartGame(SavedGameMetaData metaData, bool loadedGame)` (decompile **105176**),
reached from `ConfirmLoadGame(string)` (**105091**) as `StartGame(metaData, loadedGame: true)`. The
two are parallel, not nested — both gate on
`startState == StartSceneState.BEFORE_GAME_INITIALIZATION`, both populate `SettingsManager` statics,
both end at `BEGIN_GAME_INITIALIZATION`. **RR patches one and not the other.**

So the pre-emptive teardown that makes the new-game path safe never runs for a save load.

**4. The fallback branch then does the damage.** `Plugin.cs:1296-1308`, comment verbatim:

> This branch must NOT fire on FF's normal gameplay scene load; otherwise `StopWorkerCoroutines`
> walks the fresh Map scene and kills FF's gen coroutines, hanging the load. The Start prefix's
> HardCancel normally clears all preview state before this hook fires for the gameplay scene, so we
> expect this branch to run only when something else (player aborted, edge cases) leaves worker
> state behind.

A timed-out preview is one of those edge cases, and the branch fired at `21:12:36`.

**5. `StopWorkerCoroutines` cannot tell the two scenes apart.** `PreviewGenWorker.cs:722`:

```csharp
var sc = SceneManager.GetSceneByName("Map");
if (!sc.IsValid() || !sc.isLoaded) return;
foreach (var root in sc.GetRootGameObjects())
    foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
        mb.StopAllCoroutines();
```

It matches the scene **by name** and stops every coroutine on every MonoBehaviour in it. Against
RR's own preview scene that is correct. Against FF's gameplay `Map` scene it stops the game's
terrain generation — which is the 0 % CPU hang.

## The fix

Two changes, and the second matters more than the first.

**A. Hook the load-save funnel.** Add a prefix on the private
`StartSceneManager.StartGame(SavedGameMetaData, bool)` (**105176**) calling
`HardCancel(unload: true)`, mirroring `StartNewGamePatch.Prefix`. Harmony reaches it with
`BindingFlags.NonPublic | BindingFlags.Instance`; resolve the `SavedGameMetaData` parameter type
through `TypeCache` as the existing patches do. `unload: true` is the right argument for the same
reason it is on the new-game path — FF additively loads its own `Map` scene and will pick the wrong
`TerrainGeneratorController` if ours is still resident.

Consider whether this hook should *replace* `StartNewGamePatch` rather than sit beside it. It will
not: `StartNewGame` does not funnel into `StartGame`, so both hooks are needed.

**B. Make `StopWorkerCoroutines` incapable of this.** Resolving A closes the path that was walked
this time, but the function stays a loaded gun for every other edge case the `Plugin.cs` comment
already anticipates. Record the `Scene.handle` of the scene RR loads (beside
`_mapSceneLoadedByUs = true`, `PreviewGenWorker.cs:629`) and refuse to walk a `Map` scene whose
handle doesn't match. If RR did not load the scene, it has no business stopping coroutines in it.

**Also worth deciding:** whether a preview that has already blown its 60 s budget should keep the
gate at all. Right now it is held indefinitely by a gen nobody is waiting for, and it gates RR's
stage hooks for the rest of the session. An explicit teardown at the timeout — unload our scene,
then clear the gate, in that order, which is what `UnloadMapScene` already does — would remove the
precondition instead of handling it downstream. That is a larger change than A and B; A and B stop
the save corruption risk on their own.

## Still open, probably worth a look

Two things in the preview gen smell like the reason it timed out at all, rather than the reason the
load hung. Neither is on the critical path for A and B.

- `Activator.CreateInstance(TerrainGeneratorThread)` fails because the type has no default ctor, so
  RR synthesizes one via `ctor(TerrainGenerator)`. A hand-built stand-in plausibly never runs the
  completion handshake the real worker does, which would explain `tg.generating` never going false.
  Confirm against the decompile before treating it as the cause.
- `Stage 60 partial (expected): NullReferenceException in GridTrace` is logged as expected, and the
  preview still rendered. Worth knowing whether it is the same root cause as the hung flag.

## Reproducing

1. With the game closed, confirm `EnableMapPreviewRender = true` and `ShowPreviewOverlay = true` in
   `UserData/MelonPreferences.cfg` under `[RiversRestored]`. **Valid TOML only** — one unquoted
   string value silently reverts every preference in the section to its default, with nothing in the
   log.
2. Launch, open the new-game screen, and make sure the advanced settings panel is visible — the
   auto-regen trigger is gated on `if (!wantVisible) return;` (`PreviewOverlay.cs:763`).
3. Wait for `Inner gen wait HARD-timed out` in the log. A map that generates inside 60 s won't
   reproduce it; the one here was Medium / `28F5E46646D` / IdyllicValley.
4. Back out and load any save.
5. Expect `Map scene init from FF with stale preview state — hard-cancelling`, then a load that never
   finishes. Confirm with a CPU reading rather than by watching the screen — the window keeps
   responding, so it does not look hung.

After the fix, step 5 must either load normally or fail with a logged error. A silent hang is the
bug, and a load that completes but leaves the preview's mutated terrain in place is worse.

## Not the cause

Friendtier Fellowship was suspected first because it was the mod under test. It is clear: its only
Harmony patch is `UITopBar.Start`, and across the whole log it handshook with its test peer at
`21:06:52`, agreed 90 shareable items, and heartbeat every 16 s for 12 minutes without one
exception. It never reported a town because no town ever loaded. Live-Stock Market's and Warden of
the Wilds' complaints at `21:12:43` and `21:14:36` are symptoms of the dead load, not causes.

## Build and release discipline

- `dotnet build` auto-deploys the DLL into the game's Mods folder, so build only with the game
  closed, or you will be running a half-written mod.
- Do not version, commit, tag or release until SageDragoon has tested in game and said so.
