# YetAnotherOptimizer Development Guide

This project is a high-performance optimization mod for **RimWorld 1.7**. The `master` branch is 1.7-only; the complete 1.6 source and binaries are preserved on the `1.6` branch.

The 1.6 parallel tick/work-giver implementation, lock-injection framework, old Prepatcher patches, compatibility submods and retired texture/Burst paths have been removed. Their setting IDs remain in `YaOptSettings.LockedOffOptimizations` only so old configuration files still load safely.

## 1. Project Architecture

### 1.1 `Source/YaOpt` (Core Module)

- `Patches/`: Harmony patches. Every folder below keeps the `YaOpt.Patches` namespace; folders only sort files for navigation (`IDE0130` is off on purpose, see `GlobalUsings.cs`).
  - `<SubCategory>/`: One folder per `OptimizationSubCategory` that has patches (`Combat/`, `Graphics/`, `PawnJobs/`, `StatsAndCaches/`, ...). A patch is filed by the SubCategory of the option it gates on, so the folder tree matches the settings pages. Patches that serve a helper- or pre-patcher-owned option follow that option.
  - `Early/`: Patches applied before other mods load through the `YetAnotherOptimizer.Early` Harmony instance, plus `EarlyPatchAttribute`.
  - `Compatibility/<Mod>/`: Compatibility patches for one optional mod, kept together even when the governing options belong to different SubCategories. `Compatibility/HumanoidAlienRaces/` also holds the HAR-only trait fast path.
  - `WorldMap/`: World-map and optional-mod compatibility optimizations.
  - `Infrastructure/`: `Patcher`, `ManualPatchAttribute`, and the cross-cutting lifecycle hooks (`Game.LoadGame`/`ClearCaches`/`UpdatePlay`, `TickManager.DoSingleTick`, main-menu startup report).
  - `Diagnostics/`: Profiling/probe patches compiled only under probe symbols, the flamegraph export button, and the Waylith log formatter patch.
  - `Debugging/`: Diagnostic patches, applied only in Debug builds where marked.
  - `Xml/`: Setting-gated XML patch operations.
- `Prepatch/`: Active 1.7 free patches (`PrepatcherFreePatches`, `PrepatcherMethods`, `PrepatcherState`, `PrepatcherFields`) running through `RimWorldWaylith.PrepatcherCompat`.
- `Helpers/`: Shared helpers for patches, grouped by responsibility. New subfolders keep the `YaOpt.Helpers` namespace (folders only sort files for navigation); `Pathfinding/`, `ThreadLocal/` and `ThreadSafe/` keep their own namespaces.
  - `Caches/`: cache, index, table and lookup helpers (`*Cache*`, `*Index*`, `*Store`, `*Table`).
  - `FastPaths/`: fast paths, skips, gates and throttles (`*FastPath`, `*Skip`, `*Gate`, `*Throttle`).
  - `Compatibility/`: optional-mod integrations, patch-conflict detection and foreign duplicate resolution (`*Compatibility`, `*Compat`, HAR/GPP/RLO/VEF helpers).
  - `Rendering/`: render preparation, portraits, flecks, materials, textures and overlays (renderer profiling probes live here).
  - `Ticking/`: tick scheduling, tick-phase skips and update callbacks.
  - `Pawns/`: pawn behaviour, combat, health, needs, mood and ideology helpers.
  - `Generation/`: pawn generation/gear, quest and ThingSetMaker generation helpers.
  - `World/`: map/world grids, regions, listers, terrain and world-pawn helpers.
  - `Infrastructure/`: patching/reflection plumbing, pooling, startup timing, diagnostics and XML/def loading helpers.
  - `ParallelPreDrawHelper` now contains only the active fast `RecacheRequested` path.
  - `ThreadLocal/ThreadLocalHelper.cs` only creates per-thread scratch sets.
  - `ThreadSafe/GreedySpinLock.cs` and `LockException.cs` support `TransientPool<T>`; the old lock-injection framework is gone.
  - `WorldObjectTickScheduler` replaces the `WorldObjectsHolderTick` loop with a 15-phase ring; membership is derived from the ID hash, so it holds no per-object state. Objects that do per-tick work stay on the every-tick path.
- `Probes/`: All diagnostic probe sources (`AiTickProbe`, `NeedTickProbe`, `TickListProbe`, `PreceptTickProbe`, `PatherTickProbe`, `PathfinderWaitProbe`, `RegionBfsProbe`, `WorldObjectsHolderTickProbe`, `AtlasPageProbe`, `Temp_XmlLoadTimingProbe`). Every file is `#if`-gated by its probe build symbol and compiled out of normal builds; probe call sites stay in `Patches/` and `Helpers/`. The renderer profiling probe is the exception to the directory: `Helpers/Rendering/MapRenderProfiler.cs`, `Helpers/Rendering/TransparentDepthTimer.cs`, `Helpers/Rendering/MapRenderMicroBench.cs` and the four `Patches/Diagnostics/Waylith_*Profiling|*Bench|*Timer` files instrument engine render methods and stay next to them, under `YAOPT_RENDER_PROBE`.
- `YaOptMod.cs`: Mod entry point, settings loading, early patching and logging.
- `YaOptGlobal.cs`: Shared state, soft-dependency lookups, main-thread marker and option snapshots.
- `GlobalUsings.cs`: The internal namespaces every file sees without its own `using`. A namespace added here costs one edit instead of the hundreds of files that would otherwise import it, so a rename or split stays local.
- `CompatibilityChecker.cs`: Compatibility checks for other optimizer mods.
- `CompatibilityDef.cs` / `Defines/CompatibilityDefines.cs`: Active `BannedOptimizations` and `IgnoredToggleTabCaching` XML data.
- `PostIniter.cs`: Startup initialization and patch scheduling.
- `Settings/`: Option registration metadata and the settings window.

### 1.2 Other Source Directories

- `Source/YaOpt.Unity` and `Source/YaOpt.OtherMod.*`: Exist only on the `1.6` branch.

## 2. Directory Structure

```
Root
├── 1.7/                        # Release directory
│   └── Assemblies/             # YaOpt.dll
├── Common/
│   ├── Defs/                   # Setting-gated XML patches and active CompatibilityDef data
│   └── Languages/              # ChineseSimplified, ChineseTraditional, English
├── Source/
│   ├── YaOpt/                  # Core C# project
│   │   ├── Defines/
│   │   ├── Helpers/
│   │   ├── Patches/
│   │   ├── Prepatch/
│   │   ├── Probes/
│   │   └── Settings/
│   ├── Settings.props
│   └── YaOpt.sln
├── About/
├── LoadFolders.xml
└── Analyzer.xml
```

## 3. Coding Conventions

### 3.1 Naming and Style

- Class/method/property names use `PascalCase`; private fields use `_camelCase`; parameters and locals use `camelCase`.
- A field that is not private uses `PascalCase` too; the underscore marks private state, so `OptimizationOption._enabled` (stored) and `OptimizationOption.Applied` (published for readers in other files) differ on purpose.
- Use Allman braces, tabs for indentation.
- Ignore non-standard naming in `CompatibilityDef.cs`, where names mirror RimWorld XML deserialization.
- Do not write a per-file `using YaOpt.*`; add the namespace to `GlobalUsings.cs` once. Keep namespaces coarse and stable, and let the folder tree carry the navigation.

### 3.2 Performance Guidelines

- Do not use LINQ in hot paths or introduce per-call classes, closures, `params object[]` or avoidable allocations.
- Use `[MethodImpl(MethodImplOptions.AggressiveInlining)]` only for small, frequently called methods.
- Prefer structs for hot-path data containers and pass them by `ref` when it avoids copying.
- Game ticks and cache invalidation are single-threaded. Independent 1.7 paths, such as world-map landform prewarming, manage their own concurrency and do not use the retired `NeedThreadSafe` machinery.
- `TransientPool<T>` is the remaining shared pool and uses `GreedySpinLock`; do not reintroduce the deleted lock-injection framework.

### 3.3 Harmony Patch Standards

- Prefer transpilers over prefixes/postfixes when modifying an existing method body.
- Match IL defensively and leave the original method untouched when an expected shape is missing.
- Explain why non-obvious IL manipulation is required.
- `[HarmonyPatch]` is standard; `[ManualPatch]` is for custom patch selection; `[EarlyPatch]` marks early patches.
- Never patch two closed instances of one generic method. Instantiations over reference types share one native body, so the second patch replaces the first and then answers for every caller, including the other instantiation; both still report success. Rewrite the call site instead, or patch a single open definition that stays type-agnostic. `PatchConflictGuard.CheckSharedGenericTargets` warns when two installed targets share a metadata token.
- Patch classes are `internal static`. Name files `Namespace_Type_Method.cs`, or use `MultiTargets_` for multi-target patches.
- Current Harmony IDs are `YetAnotherOptimizer` and `YetAnotherOptimizer.Early`.
- `Prepare()` installs from `Enabled`. A body that runs later reads `OptimizationOption.Applied`, which is that value as of the last patch pass and does not follow live edits; reading `Enabled` in a running body answers differently from the patches that are actually installed.
- Do not test in the body what `Prepare()` already tested: a runtime gate on the option `Prepare()` required is always true, so delete it. A gate stays only when the install condition is broader than the gate (one prefix serving several options) or when it tests a different option on purpose, as a coordination signal. Prepatcher replacement bodies have no `Prepare()`, and are the one case where `Applied` is the only gate.
- An enabled optimization that fails to activate (missing target, failed shape check or unresolved dependency in `Prepare()`, or a transpiler leaving the body unchanged) must keep vanilla behavior, log with `YaOptMod.Warning` naming the option and failed stage, and expose the failure on the settings page: write the translated reason to the option's `RuntimeSkipReason` and call `YaOptGlobal.InvalidateMarkers()` (clear it once the patch installs successfully) so the row shows `[!]` with the reason in its tooltip instead of looking active. Compatibility conflicts already follow this through `CompatibilityDefines.PatchConflict` (warning, conflict hold, and `[!]` tooltip) and must not degrade to a log-only failure.

### 3.4 Transpiler Error Handling

Transpilers run while Harmony is rebuilding a method. A shape mismatch must disable only the affected optimization and preserve vanilla behavior; it must not leave a partially rewritten or invalid method body.

- Materialize `instructions` once and reuse that list. Never re-enumerate the input after consuming it.
- Match exact `MethodBase` and `FieldInfo` operands, including generic arguments, overloads and declaring types. Method or field names alone are not sufficient.
- Validate every index before accessing `i - n` or `i + n`. Validate the complete expected instruction shape, required call count and replacement signature before changing anything.
- Apply changes atomically: finish all matching and validation first, then mutate the list or build a result list. A failed match must return the original instructions, not a partially modified list.
- Preserve `labels` and `blocks` when replacing, deleting, moving or inserting instructions. If a removed interval contains branch targets or exception-handling metadata, either transfer them correctly or leave the method unchanged.
- Do not silently discard the remainder of a method. Missing start, end, continuation, local-store or loop anchors are all fallback conditions.
- Keep the evaluation stack balanced. Check `Call` versus `Callvirt`, static versus instance calls, argument count/types, return values and branch-target stack depth.
- When initialization is inserted before the original entry, move the original first instruction's labels and exception blocks to the first inserted instruction.
- For paired or multi-target patches, preflight every required target and anchor before enabling dependent patches. `Prepare()` ordering is not guaranteed.
- An enabled optimization that finds zero expected anchors must emit a `YaOptMod.Warning` identifying the target method and failed stage. Missing optional dependencies may skip silently when `Prepare()` deliberately disables the patch.

Harmony return-value semantics are different and must not be confused:

| Transpiler result | Effect |
| --- | --- |
| Original instruction sequence | Safe fallback; vanilla behavior is retained. |
| `null` | Harmony ignores the result and continues with the incoming sequence. |
| Empty sequence | Clears the method body; this is **not** a fallback. |
| Exception | Aborts patch installation; `TryPatchAll` logs it and the patcher reports a patching failure. Previously installed targets are not automatically rolled back. |

Prefer returning the saved original list for a recoverable mismatch. Use exceptions only for unexpected failures that should be visible as patch-installation errors. After changing a transpiler, build Release and validate the emitted IL against the current `Assembly-CSharp.dll`; in-game smoke tests are still required.

### 3.5 Accessing Vanilla Members

The project compiles against a publicized `Assembly-CSharp` (`Krafs.Publicizer`). At runtime the original assembly is loaded, so `AssemblyAttributes.cs` must continue emitting `IgnoresAccessChecksTo` for `Assembly-CSharp` and `0Harmony`. Removing those attributes or the publicizer strategies causes `MemberAccessException` on private-member access.

- Call publicized vanilla members directly instead of caching reflection delegates in hot paths.
- Use `nameof` for member names passed to `AccessTools`, `CodeInstruction` or string-based Harmony APIs.
- Prefer `typeof(X)` over `AccessTools.TypeByName` for vanilla types.
- Keep reflection for other mods, BCL members such as `List<T>._version`, and runtime generic dispatch.
- Publicizing does not devirtualize. An override of a publicized virtual member must not narrow its runtime visibility.

## 4. Build and Test

- Version parameters are in `Source/Settings.props`; local overrides are in gitignored `Source/UserSettings.props`.
- Build with `dotnet build Source/YaOpt.sln -c Release`. Ship Release builds only.
- Game references come from the local install when one is found (`RimWorldDir`, `RIMWORLD_DIR` or the four levels above the project). Without one the project uses `Krafs.Rimworld.Ref`, pinned by `RimWorldRefVersion` in `Source/Settings.props` to the game version this branch targets. Force a side with `-p:UseGameAssemblies=true|false`; the build prints which it used.
- Output: `1.7/Assemblies/YaOpt.dll`.
- `.github/workflows/build.yml` builds the managed assembly on Linux (no game install) and packages the mod folder. It runs on version tag pushes (`v*`, `[0-9]*`) and publishes the zip as a release asset; the tag must equal `<modVersion>` in `About/About.xml`. Manual dispatch builds the artifacts without a release. Nothing needs to be committed to `1.7/`: the folder holds build output only.
- `DEBUG` enables diagnostic patches and profiling output.
- Renderer profiling (the `MapRenderFeature.CaptureFrame` stage scopes and the `DrawItemFactory.TryMake` sub-stages) is a probe build, not a setting: `dotnet build Source/YaOpt.sln -c Release -p:YaOptRenderProbe=true` compiles `MapRenderProfiler` and its four render patches under `YAOPT_RENDER_PROBE`, and a normal build contains none of them. Rebuild without the flag after a profiling run; the probe build must never ship.
- In-game verification is still required for save loading, map changes and long-running stability. See `1.7-MIGRATION-AUDIT.md` for the remaining smoke-test checklist.

## 5. Adding a New Optimization

1. Register an `OptimizationOption` property in `YaOptSettings.cs` and add translation keys.
2. Implement the patch under `Source/YaOpt/Patches/` and any helper under `Helpers/`.
3. Gate the install on the option in `Prepare()` and preserve vanilla behavior when the patch cannot be applied. Add a runtime `Applied` gate only when the install condition is broader than that option (§3.3).
4. Build, then test in RimWorld with a new save and an existing save.

## 6. Threading Model

- Thing ticks are serial on the Unity main thread; there are no concurrent Thing ticks or cache clears.
- `YaOptGlobal.IsInMainThread` remains active for optimizations that may run while a save is loading on a background thread.
- The 1.6 `Parallel*` managers, `Patches/ThreadSafe`, `Helpers/ThreadSafe` lock injectors, `YaOptSubMod` framework and old compatibility XML fields no longer exist.
- Locked setting properties are compatibility placeholders only. Do not add implementations for them on this branch.
- `OptWorldMapLandformsParallel` uses `System.Threading.Tasks` for loading-only Geological Landforms cache warming and is gated independently.

## Runtime notes

RimWorld 1.7 runs on .NET 10, where `HashSet<T>._version` only advances on insertion. `Remove`, `RemoveWhere` and `Clear` leave it unchanged (`Count` does change), so cache invalidation keyed on `_version` alone misses removals; use `(Count, _version)` or explicit invalidation instead. `List<T>._version` still advances on every mutation.