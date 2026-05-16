# Open World Practice Mod

A practice mod for [Puck](https://store.steampowered.com/app/2994020/Puck/) that replaces the rink with a frozen river surrounded by a pine forest. Drop in, train passes, shots, dekes, and obstacle drills with no warmup timer pressure. Works on local play and dedicated servers.

## Features

- **Auto-spawning open world** — load into `level_default` and the open world appears automatically (server + client visuals, no chat command needed).
- **Per-player puck system** — each player has their own dedicated puck. Server-authoritative; no rate-limit bucket issues from rapid pass binds.
- **Bindable practice keys** — ground passes (front/back), high passes (front/back), spawn-puck-in-front, lift puck, random hit, set/teleport spawn point. All keys fully rebindable via the in-game F1 menu.
- **Practice props** — zigzag drills, grid reference, obstacle preset, three target sizes, 100 random gates. Admin-only so random players can't litter shared sessions.
- **Chunked network sync** — per-object chunk offsets let `SynchronizedObjectManager` reach arbitrary world coordinates while keeping vanilla 1.5 mm precision. Replaces the old "drop precision to widen range" approach, which produced visible jitter at 13 mm steps. See [findings/README.md](findings/README.md) for the design writeup.

## Installation

Drop the built mod into Puck's `Plugins/` folder:

```
…/steamapps/common/Puck/Plugins/OpenWorldPracticeMod/
    OpenWorldPracticeMod.dll
    puckobjects                   ← asset bundle (no extension)
    Windows/puckobjects           ← optional platform-specific copy
```

The post-build step in the .csproj copies both files automatically when you build.

## Usage

Open the in-game keybind menu with **F1** to see and rebind every command.

### Default keys

| Key | Action |
|---|---|
| Middle Mouse | Spawn puck in front of you (with player velocity) |
| G | Receive ground pass — front (180° tolerance) |
| F | Receive ground pass — back (180° tolerance) |
| C | Receive high pass — front (180° tolerance) |
| X | Receive high pass — back (100° tolerance) |
| Z | Lift puck (random force) |
| R | Random hit (random direction + force) |
| Ctrl + Tab | Set per-player spawn point |
| Ctrl + CapsLock | Teleport to saved spawn point |

### Chat commands

**Anyone:**
- `/spawnpoint` — teleport to your team / role spawn (per-player)
- `/modhelp` — print full command list in chat

**Admin / host only** (mutate shared geometry):
- `/rinkreturn` — tear down open world, return everyone to rink
- `/worldreturn` — re-spawn open world, teleport everyone in
- `/target`, `/targeteasy`, `/targethard` — spawn target practice
- `/p1` — spawn preset 1 (obstacle course)
- `/gr` — spawn grid reference
- `/spawnzigzag` (`/szz`) — spawn zigzag drill
- `/randomgates` (`/rg`) — scatter 100 gates across the ice
- `/clearobjects` (`/co`) — delete every spawned practice prop

## Compatibility

- **MaxPractice** — Harmony patches and chat command names are non-overlapping. Both can be loaded together. Use `/rinkreturn` to switch from open world to rink for MaxPractice drills.
- **CompetitiveAdjustments / DashFallMod** — coexistence is transparent. Our encode/decode Harmony prefix returns false, so any IL CompAdjust transpiles into those methods becomes dead code. We still mirror our `655f` precision into `DashFallMod.ArenaBoundsHelper.ActivePrecision` so unrelated code in their mod reading the constant sees a consistent value.
- **Vanilla servers** — client-side patches are gated behind a CMM handshake (`OWPMOD/Hello`). Connecting to a vanilla server keeps the mod inert; nothing visible to that server's other players.

## Known issues

- **Practice prop visuals don't render on remote clients yet.** Spawned props (target / zigzag / grid / preset / gates) get proper colliders on the server side, but the visual meshes don't appear correctly. Players collide with them but can't see them. Bundle update pending.
- **Brief filter freeze on chunk handoffs.** If the reliable chunk announce somehow doesn't reach a client in time, that client may drop up to 5 consecutive position packets (~50 ms) for one object before accepting again. Below human perception in practice; if you ever see it, raise `MaxConsecutiveDrops` in `ChunkSyncClient`.

## Build

```sh
dotnet build OpenWorldPracticeMod.csproj
```

Targets `net4.8`. References Unity / Puck DLLs from `libs/`. Post-build copies the `.dll` and `puckobjects` bundle to your Puck plugins directory (configured in the .csproj `buildDir` property).

## Architecture

Source is organised under `src/` as a partial-class split:

- `PuckAttackBehaviour.cs` — controller lifecycle, fields, scene management, welcome message
- `PuckAttackBehaviour.Bundle.cs` — asset bundle loading
- `PuckAttackBehaviour.Commands.cs` — chat command dispatcher + admin gating
- `PuckAttackBehaviour.OpenWorld.cs` — server / client open-world spawn + return logic
- `PuckAttackBehaviour.Spawning.cs` — practice prop spawners + client-side prop apply

Networking helpers live in `src/Net/`:

- `OpenWorldNetworkSync` — CMM channels: Hello, Enter / Leave, per-player command relay, PropSpawn / PropMove / PropClear, and the per-object chunk announce (`OWPMOD/Chunks`)
- `NetworkBoundsPatch` — Harmony prefix replacing `EncodeSynchronizedObject` / `DecodeSynchronizedObjectData` with chunk-aware quantisation
- `ChunkRegistry` — per-id chunk-slot table + the axis encode/decode helpers called from the prefix
- `ChunkSyncServer` — per-tick hysteresis sweep, reliable announces, late-join bulk snapshot
- `ChunkSyncClient` — receive handler for chunk announces, reject filter for cross-channel races
- `ArenaHider` — toggles base rink renderers + colliders when entering / leaving open world
- `ModPresence` — gate flag for client-side patches (only active on a modded server)
- `MinimapToggle`, `ChatBypassPatch`, `WarmupPuckSuppressor`, `TimerPausePatch`, `AudioEnvironmentTweaks`, `QualitySettingsTweak` — focused single-purpose Harmony patches / runtime tweaks

UI is UI Toolkit (UITK) under `src/UI/` with a JSON-backed keybind config at `…/Puck/config/ModHub/OpenWorldPractice/OpenWorldPractice.Keybinds.json`.

## License

See repo root.

## Credits

Originally created by `r_607`. Mod commands carry the `/owp_*` prefix for the per-player puck binds; everything else uses bare names.
