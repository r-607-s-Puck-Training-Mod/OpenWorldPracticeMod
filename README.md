# Open World Practice Mod

A practice mod for [Puck](https://store.steampowered.com/app/2994020/Puck/) that replaces the rink with a frozen river surrounded by a pine forest. Drop in, train passes, shots, dekes, and obstacle drills with no warmup timer pressure. Works on local play and dedicated servers.

## Features

- **Auto-spawning open world** — load into `level_default` and the open world appears automatically (server + client visuals, no chat command needed).
- **Per-player puck system** — each player has their own dedicated puck. Server-authoritative; no rate-limit bucket issues from rapid pass binds.
- **Per-player physics presets** — Vanilla / Snappy / Floaty / Heavy + a Custom editor in the F1 menu (sliders for puck mass, turn accel, max speed, etc.). Each player's preset replicates to other clients so remote pucks render at the owner's chosen size.
- **Bindable practice keys** — ground passes (front/back), high passes (front/back), spawn-puck-in-front, lift puck, random hit, set/teleport spawn point. All keys fully rebindable via the in-game F1 menu.
- **Activities tab (F1)** — START / STOP buttons for target sessions (medium / easy / hard) plus admin-only world actions (obstacle course, zigzag drill, random gates, clear props, return to rink, return to world). Target rows are HUD-synced — the button flips back to START when the 5-min session timer expires.
- **Per-player target sessions** — `/target*` spawns a 5-minute timed target keyed to the caller. Hits, puck spawns, and skated distance are reported in chat at the end. A 3-2-1-GO countdown gates the start; an `ActivityHud` overlay shows the live MM:SS timer.
- **Custom open-world minimap** — replaces the rink minimap with a calibrated open-world image. Bounds and chip sizing are hardcoded to the shipped asset.
- **Practice props** — zigzag drills, obstacle preset, three target sizes, 100 random gates. Admin-only so random players can't litter shared sessions. Props network-replicate (server instantiates locally + broadcasts a CMM spawn so every client sees the visual copy).
- **Chunked network sync** — per-object chunk offsets let `SynchronizedObjectManager` reach arbitrary world coordinates while keeping vanilla 1.5 mm precision. Replaces the old "drop precision to widen range" approach, which produced visible jitter at 13 mm steps. Includes a teleport detector that snaps the slot via instant-apply when a hard `Rigidbody.position` write (aerial passes, `/rinkreturn`, `MovingTarget.Respawn`) would otherwise overflow the 16-bit wire range while hysteresis crawls forward one chunk per 500 ms. Design writeup + standalone reference copies published at [TakoKylo/NetworkPrecisionPatch](https://github.com/TakoKylo/NetworkPrecisionPatch).

## Installation

Drop the built mod into Puck's `Plugins/` folder:

```
…/steamapps/common/Puck/Plugins/OpenWorldPracticeMod/
    OpenWorldPracticeMod.dll
    puckobjects                   ← asset bundle (no extension)
    welcome.png                   ← F1 welcome card art
    MiniMap.png                   ← open-world minimap texture
    open world showcase v1.mp4    ← theatre screen feature reel
```

The post-build step in the .csproj copies the DLL and every asset in `@(ModAssets)` to the Steam Plugins folder AND mirrors the same payload to `BuildOutput/OpenWorldPracticeMod/` in the repo root so you can grab a packaged copy without leaving the project directory. Both destination folders are auto-created if they don't exist.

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
- `/target`, `/targeteasy`, `/targethard` — start a per-player 5-minute target session (medium / large / small). Spawning a new one ends the previous and reports the stats.
- `/targetstop` — end your active target session early (full stats report).
- `/spawnpoint` — teleport to your team / role spawn (per-player)
- `/modhelp` — print full command list in chat

**Admin / host only** (mutate shared geometry):
- `/rinkreturn` — tear down open world, return everyone to rink
- `/worldreturn` — re-spawn open world, teleport everyone in
- `/p1` — spawn preset 1 (obstacle course)
- `/spawnzigzag` (`/szz`) — spawn zigzag drill
- `/randomgates` (`/rg`) — scatter 100 gates across the play area
- `/clearobjects` (`/co`) — delete every spawned practice prop

Every chat command above is also available as a START / STOP button on the F1 panel's **Activities** tab.

## Compatibility

- **MaxPractice** — Harmony patches and chat command names are non-overlapping. Both can be loaded together. Use `/rinkreturn` to switch from open world to rink for MaxPractice drills.
- **CompetitiveAdjustments / DashFallMod** — coexistence is transparent. Our encode/decode Harmony prefix returns false, so any IL CompAdjust transpiles into those methods becomes dead code. We still mirror our `655f` precision into `DashFallMod.ArenaBoundsHelper.ActivePrecision` so unrelated code in their mod reading the constant sees a consistent value.
- **Vanilla servers** — client-side patches are gated behind a CMM handshake (`OWPMOD/Hello`). Connecting to a vanilla server keeps the mod inert; nothing visible to that server's other players.

## Known issues

- **Brief filter freeze on chunk handoffs.** If the reliable chunk announce somehow doesn't reach a client in time, that client may drop up to `MaxConsecutiveDrops` (currently 20 ticks ≈ 200 ms) position packets for one object before accepting again. Below human perception in practice; if you see it on a high-jitter dedicated server, raise `MaxConsecutiveDrops` in `ChunkSyncClient`.
- **Minimap puck position lags on dedicated servers.** The chip reads `puck.transform.position` directly — on dedicated servers that goes through the chunk-decode + snapshot-interpolation pipeline, so there's a ~20-50 ms visual lag vs. a listen-server host where the puck simulates locally. Fundamental to dedicated-server sync, not a bug.

## Build

```sh
dotnet build OpenWorldPracticeMod.csproj -c Release
```

Targets `net4.8`. References Unity / Puck DLLs from `libs/`. Post-build copies the `.dll` plus every asset in the `@(ModAssets)` item group (currently `puckobjects`, `welcome.png`, `MiniMap.png`, `open world showcase v1.mp4`) to two destinations:

- **`$(buildDir)`** — your Puck Steam Plugins folder. Edit this in the .csproj if your Steam install lives somewhere non-default.
- **`$(buildDir2)`** — `BuildOutput/OpenWorldPracticeMod/` next to the .csproj. Repo-local mirror for packaging / committing a shipping copy alongside the source.

Both destination folders are auto-created on first build via `<MakeDir>`. Trailing backslashes on both paths matter — without them MSBuild's `<Copy>` treats the leaf as a filename instead of a folder.

## Architecture

Source is organised under `src/` as a partial-class split:

- `PuckAttackBehaviour.cs` — controller lifecycle, fields, scene management, welcome message
- `PuckAttackBehaviour.Bundle.cs` — asset bundle loading
- `PuckAttackBehaviour.Commands.cs` — chat command dispatcher + admin gating, `/target*` / `/targetstop` handlers
- `PuckAttackBehaviour.OpenWorld.cs` — server / client open-world spawn + return logic
- `PuckAttackBehaviour.Spawning.cs` — practice prop spawners + client-side prop apply, per-player `MovingTarget` lifecycle
- `MovingTarget.cs` — per-player timed target session (5-min default), hit / distance / puck-spawn telemetry, owner-tinted on remote clients
- `TheatreVideoScreen.cs` — open-world video screen with a claim API for other mods

Networking helpers live in `src/Net/`:

- `OpenWorldNetworkSync` — CMM channels: Hello, AdminStatus, Enter / Leave, per-player command relay, PropSpawn / PropMove / PropDespawn / PropClear, Activity (HUD overlay drive), ConfigPreset / CustomConfig (per-player physics), and the per-object chunk announce (`OWPMOD/Chunks`)
- `NetworkBoundsPatch` — Harmony prefix replacing `EncodeSynchronizedObject` / `DecodeSynchronizedObjectData` with chunk-aware quantisation
- `SyncObjectChunkPatches` — `Priority.First` Harmony prefixes on `Server_GatherSynchronizedObjectData` / `Client_SynchronizeObjects` so ToasterPerformance's full-replacement prefixes don't bypass the chunk system in open-world mode. On open-world entry it also **physically unpatches Toaster's two sync prefixes** (`NeutralizeToasterSyncPrefixes`) so OWP's chunk-aware sync is the only thing on those methods on this peer — deterministic, no priority-chain race. Toaster keeps its other ~40 patches; it only loses the micro-opt on those two methods.
- `ChunkRegistry` — per-id chunk-slot table + the axis encode/decode helpers called from the prefix
- `ChunkSyncServer` — per-tick hysteresis sweep, reliable announces, late-join bulk snapshot, **teleport detector** (instant-apply when a hard position write would otherwise overflow the wire range)
- `ChunkSyncClient` — receive handler for chunk announces, reject filter for cross-channel races (20-tick drop budget)
- `PerPlayerConfigManager` — per-player physics presets, custom-values trust boundary, puck teleport / impulse helpers, per-player spawn point
- `PlayerConfigPatches` — Harmony patches that route puck physics through the per-player preset
- `ArenaHider` — toggles base rink renderers + colliders when entering / leaving open world
- `ModPresence` — gate flag for client-side patches (only active on a modded server)
- `MinimapToggle`, `ChatBypassPatch`, `WarmupPuckSuppressor`, `TimerPausePatch`, `AudioEnvironmentTweaks`, `QualitySettingsTweak`, `UnlimitedSpawnsPatch`, `VotingDisablePatch`, `StickPuckContactModifier` — focused single-purpose Harmony patches / runtime tweaks

UI is UI Toolkit (UITK) under `src/UI/`:

- `OWPUI.cs` — F1 panel: Welcome → Activities → Binds → Settings tabs. Activities rows toggle START ↔ STOP; target rows sync with `ActivityHud.OnStateChanged` so the pill flips back to START on auto-expiry.
- `ActivityHud.cs` — overlay on the vanilla scoreboard's phase / time labels driving the 3-2-1-GO countdown and active MM:SS timer.
- `OWPKeybinds.cs` — JSON-backed keybind config at `…/Puck/config/ModHub/OpenWorldPractice/OpenWorldPractice.Keybinds.json`.

## License

See repo root.

## Credits

Originally created by `r_607`. Mod commands carry the `/owp_*` prefix for the per-player puck binds; everything else uses bare names.
