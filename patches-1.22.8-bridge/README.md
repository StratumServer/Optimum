# 1.22.8 upstream bridge patches

## What this is

`forks.json` pins `VintagestoryApi`, `VSEssentials`, `VSSurvivalMod`, `VSCreativeMod`, and `Cairo` at Anego's `1.22.7` source commits (`vintageStorySourceVersion: "1.22.7"`), because Anego's public GitHub branches moved directly from `1.22.7` to `1.23.0-pre.4` without publishing a `1.22.8` source snapshot.

This directory reconstructs the confirmed `1.22.8` source-level changes on top of those `1.22.7` checkouts for the `compile` repositories only. These patches are not Optimum features; they mirror Anego's official `1.22.8` binaries.

`VintagestoryLib.dll` and `Vintagestory.dll` do not need bridge patches: `scripts/bootstrap.sh` and `scripts/bootstrap.ps1` decompile them directly from the official `1.22.8` client archive, so all engine-side `1.22.8` changes (HTTPS API/masterserver URLs, `/v2.1/servervalidate`, `SavegameIdentifier` slash sanitization, `HandleRequestModeChange` `commandplayer` privilege gate, `ServerSystemSupplyChunks` `1.22.8` threshold, and version strings) are present automatically.

## Patches in this set

| File | Confirmed 1.22.8 change |
| --- | --- |
| `VintagestoryApi/Config/GameVersion.cs.patch` | Bumps `GameVersion.OverallVersion` from `1.22.7` to `1.22.8`. Cascades symbolically to `ShortGameVersion`, `LongGameVersion`, `AssemblyVersion`, `ReleaseType`, `IsAtLeastVersion`, `BlockSchematic.GameVersion`, and `AssemblyFileVersion`/`EnsureEqualVersionOrKillExecutable` across `VSEssentials`, `VSSurvivalMod`, and `VSCreativeMod`. |
| `VSEssentials/Systems/WorldMap/ChunkLayer/ChunkMapLayer.cs.patch` | Updates `getMapDbFilePath()` to call `api.GetOrCreateDataPath("Maps")` with `Path.Join`. |

`VSSurvivalMod`, `VSCreativeMod`, and `Cairo` have no functional `1.22.8` source changes beyond the `GameVersion.OverallVersion` cascade and .NET 10.0.14 `InlineArray` compiler output.

## Retirement

Delete this directory and remove `vintageStorySourceVersion` from `forks.json` once `compile` refs in `forks.json` point directly at upstream source matching `vintageStoryVersion`.
