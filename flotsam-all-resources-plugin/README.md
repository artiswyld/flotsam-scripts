# Flotsam All Resources + Crew Levels (BepInEx plugin)

Press a hotkey in game and the plugin:

1. raises every town storage building to `StorageCapacity` (default **10000**),
2. unlocks every node of the tech tree (all research),
3. adds a stack of every item in the game's item database to that storage (`Amount`, default **100**), and
4. maxes out the level of every drifter in your community and sets every attribute to max.

Both go through the game's own classes, so the storage UI, resource totals, drifter panel and
research points all behave normally.

## What to install

1. **BepInEx 5.4.23.6 (Windows x64)** — the Mono build, *not* the BepInEx 6 / IL2CPP beta.
   Download: https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip
   (or use the bundled zip in `dist/`, which already contains BepInEx + this plugin)
2. **This plugin** — `dist/FlotsamAllResources.dll`, built against the installed
   `Assembly-CSharp.dll` (game 1.0.1f10, Unity 6000.3.28f1, Mono backend).

## Where the files go

Extract the BepInEx zip **into the game root** — the folder that contains `Flotsam.exe`:

```
C:\Program Files\Epic Games\Flotsam\
├─ Flotsam.exe
├─ winhttp.dll                  <- from the BepInEx zip (this is the injector)
├─ doorstop_config.ini          <- from the BepInEx zip
├─ .doorstop_version            <- from the BepInEx zip
└─ BepInEx\
   ├─ core\                     <- from the BepInEx zip
   ├─ config\                   <- created on first run
   └─ plugins\
      └─ FlotsamAllResources\
         └─ FlotsamAllResources.dll   <- this plugin (any subfolder name works)
```

Exact plugin path:

```
C:\Program Files\Epic Games\Flotsam\BepInEx\plugins\FlotsamAllResources\FlotsamAllResources.dll
```

## Using it

- Load a save, press **F7** -> all resources are added **and** the crew is maxed.
- Config file after first run: `...\BepInEx\config\wyld.flotsam.allresources.cfg`
  - `GrantAll` — hotkey (default `F7`)
  - `ExpandStorage` — default `true`; raise storage capacity on the hotkey
  - `StorageCapacity` — default `10000`; capacity each storage building gets
  - `UnlockAllResearch` — default `true`; unlock the whole tech tree
  - `GrantResources` — default `true`; set `false` to only level the crew
  - `LevelUpCrew` — default `true`; set `false` to only grant items
  - `Amount` — copies of each item per press (default `50`)
  - `IncludeQuestItems` — default `false`; quest items can break story logic
  - `LogEveryItem` — default `false`
- Log: `...\BepInEx\LogOutput.log` — look for `Flotsam All Resources + Crew Levels 1.1.0 loaded`
  and the per-drifter lines `Name: level 200, all attributes 25`.

## How it works

### Storage capacity
For every `Storage` in `Community.PlayerCommunity.Storages`, `Inventory.StorageCapacity` /
`LiquidCapacity` are set to `StorageCapacity`, and each present sub-inventory's `Capacity`,
`AvailableCapacity` (capacity − current count) and `HasCapacity` are written through reflection,
because the game only sets them once at build time and keeps the setters private.
`Inventory.OnInventoryUpdated()` is fired afterwards so the capacity bars refresh.

Note: buildings placed *after* pressing the hotkey start at the vanilla capacity until you press
it again.

### Research
Walks `GameManager.Settings.TechTree.Nodes` and calls `TechTreeNode.Unlock()` on every node that
isn't fully unlocked (that unlocks each node's `ResearchUnlockable`s through `UnlockableManager`),
then registers each `BuildableProperties` unlockable with `CommunityResearch.UnlockBuildable`, exactly
like a finished research does. Logs the node count and the tree's own `IsFullyUnlocked()` result.

### Resources
For each item type from `GameManager.Settings.ItemSettings.ItemProperties`:

1. `Community.PlayerCommunity.ReturnAvailableStorages(item)` — the game's own "where can this go"
   check, then `GameManager.ResourceManager.SpawnItemToInventory(...)`, the exact call the game's
   built-in dev tools use.
2. If every accepting storage is full: `SubInventory.AddItem(item, ignoreCapacity: true)` on a
   storage that accepts the item (the same bypass the game uses for export/overflow), followed by
   `Inventory.OnInventoryUpdated()`.

Skipped: `DEPRECATED*` assets and (by default) quest items.

### Crew
For each `Agent` in `Community.PlayerCommunity.Agents`:

1. `DrifterAttributes.AddLevel(MaximumDrifterLevel - Level, addResearchPoints: true, ...)` — one
   call for the whole jump, so the level-up events fire once and the research points are credited.
2. `DrifterAttributes.SetExpertise(type, MaximumAttributeLevel)` for every `AttributeType`
   (Construction, Athletics, Liquids, Recycling, Research, Cooking, Fishing, Salvaging, Farming,
   Medicine, Botany, Engineering, Architect) — the same setter the game's dev tools use.
3. `AttributesUpdatedEvent` / `AvailableSpendingPointsUpdatedEvent` are invoked so any open panel
   refreshes immediately.

## Rebuilding

```bash
cd flotsam-all-resources-plugin
dotnet build -c Release
# or: dotnet build -c Release -p:GameDir="D:\Games\Flotsam"
```

If BepInEx is already installed in the game folder, the project picks up `BepInEx\core\BepInEx.dll`
from there automatically (otherwise it uses the local `lib\BepInEx.dll`).

## Uninstall

Delete `BepInEx\plugins\FlotsamAllResources\`. To remove BepInEx entirely, delete `winhttp.dll`,
`doorstop_config.ini`, `.doorstop_version` and the `BepInEx` folder. No game files or saves are
modified.

## Extra-item hotkey (v1.5.3+)

`Ctrl + F9` gives a configurable stack of one named item:

```toml
[ExtraItem]
Name = Pine Tree Seeds        # exact in-game item name
Amount = 100                  # how many per key press

[Hotkeys]
GrantExtraItem = F9 + LeftControl
```

Pine trees in Flotsam are the `Tree_2x2_Pine` decoration, which is paid for with **Pine Tree Seeds**
(the `Pine Tree Seeds` ItemProperties, tags = `Seed`), so 100 seeds = 100 plantable pine trees.

Two things had to be worked around to make seeds grantable at all:

1. **No storage accepts them.** Every storage in vanilla has an item filter mask without the `Seed`
   bit (Townheart's is `Resource|Food|Drink|Construction|Fuel|Special|Ingredient|Medicine|Tool|Quest|Upgrade|Book|Chow|Liquid`),
   so `Storage.AcceptsItem` returns false for a seed and the spawn is refused. The plugin widens each
   storage filter's tag mask (`ItemFilter.AcceptedTags`, private setter -> reflection) and adds the
   item to the shared `AllItems`/`AcceptedItems` sets before spawning.
2. **The item is undiscovered.** `Community.AddFoundItem(props)` is the game's own discovery path: it
   registers the item everywhere and lets `SeedManager` unlock the decoration that seed pays for.

Ctrl is part of the shortcut so it cannot collide with one of the game's own single-key bindings
(Flotsam binds an `Input_Quicksave` action).
