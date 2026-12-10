# Yet another Optimizer

![RimWorld 1.7](https://img.shields.io/badge/RimWorld-1.7-blue)
![License MIT](https://img.shields.io/badge/license-MIT-blue)
[![Build](https://github.com/afbqwer/YetAnotherOptimizer/actions/workflows/build.yml/badge.svg)](https://github.com/afbqwer/YetAnotherOptimizer/actions/workflows/build.yml)

*Yet another Optimizer* (YaOpt) is a performance optimization mod for *RimWorld*. It improves TPS and FPS through Harmony patching and targeted caching.

## Features

Optimizations are grouped into three categories, all configurable in the in-game mod settings:

- **TPS** — Work-giver and pawn-list caching, ideology checks, stat caching, meditation/bed/idle throttling, lister and spawned-thing removal indexing.
- **FPS** — Pawn render node caching, silhouette cache optimization, texture lookup caching, mesh update throttling, and text parsing improvements.
- **Misc** — Accelerated XML/translation processing and startup-time caches.

The 1.7 line includes loading-only world-map prewarming, built-in Prepatcher patches and targeted compatibility optimizations. The retired 1.6 implementations have been removed; their setting IDs remain only as hidden save-compatibility placeholders. Burst acceleration is not available on 1.7.

## Runtime notes

RimWorld 1.7 runs on .NET 10, where `HashSet<T>._version` only advances on insertion. `Remove`, `RemoveWhere` and `Clear` leave it unchanged (`Count` does change), so cache invalidation keyed on `_version` alone misses removals; use `(Count, _version)` or explicit invalidation instead. `List<T>._version` still advances on every mutation.

## Requirements

- [RimWorld 1.7](https://store.steampowered.com/app/294100)
- [Harmony](https://github.com/pardeike/Harmony)

## Installation

1. Download the latest release
2. Extract to `RimWorld/Mods/`
3. Enable in the mod menu

## Building from Source

```
dotnet build Source/YaOpt.sln -c Release
```

The build needs the game's `Assembly-CSharp.dll`, `UnityStubs.dll`, `Waylith.dll`, `Waylith.Injection.dll` and `RimWorldWaylith.PrepatcherCompat.dll`, and takes them from one of two places:

- **RimWorld installed** — the project looks for the game next to the repository (`RimWorld/Mods/YetAnotherOptimizer`), or at `RIMWORLD_DIR`, and compiles against the real game assemblies.
- **No game install** — CI, another machine, a checkout outside the game folder — it falls back to the [Krafs.Rimworld.Ref](https://github.com/krafs/RimRef) reference assemblies pinned by `RimWorldRefVersion` in `Source/Settings.props`. The pinned version mirrors the game version this branch targets, so both paths compile against the same signatures.

Add `-p:UseGameAssemblies=true` or `false` to force a side; the build prints which one it used. Output goes to `1.7/Assemblies/YaOpt.dll`.

The native crash-reporter shim is a separate Windows-only build through `Source/NativeVEH/build.bat` (MSVC), producing `1.7/Native/YaOpt.NativeVEH.dll`.

GitHub Actions runs all of it when a version tag is pushed (`v2.1.2` or `2.1.2`): the managed assembly on Linux without a game install, the shim on Windows, and a packaged `YetAnotherOptimizer-<version>.zip`. That zip is attached to the GitHub release for the tag; the tag must match `<modVersion>` in `About/About.xml`. Running the workflow manually builds the same artifacts without publishing a release.

The last 1.6 release, including its source and binaries, is preserved on the `1.6` branch.

## License

MIT