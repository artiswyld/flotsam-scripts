# Flotsam Mod Menu (BepInEx plugin)

An in-game mod menu for Flotsam. Press a hotkey while a save is loaded:

| Key | What it does |
| --- | --- |
| **F1** | Open or close the item menu. Search the list and click any item to add a stack of it to your town storage. The amount is editable in the menu (default **100**). |
| **F2** | **Max build size** — raises the town build limit (tug / weight capacity) to `MaxBuildCapacity` (default **1,000,000**) and lets you place buildings at any town weight. |
| **F3** | **Finish research** — instantly finishes the research in progress and unlocks every node of the tech tree. |
| **F4** | **Perfect health and happiness** — restores every drifter's vitals (hunger, thirst, pollution), cures diseases and locks their morale at maximum. Press F4 again to turn the lock off. |

Esc or F1 closes the menu. The menu also has buttons for F2, F3 and F4 and shows the current
state of each cheat.

Everything goes through the game's own classes (`Community`, `Storage`, `Inventory`,
`SubInventory`, `TechTree`, `CommunityResearch`, `Vitals`, `Morale`), so the storage UI, resource
totals, research panel, drifter panel and morale display all stay consistent.

## Easy install (EXE)

Run **`dist/FlotsamModMenu-Setup.exe`** and confirm the Windows permission prompt if it appears.
The installer finds your Flotsam folder, copies BepInEx 5.4.23.6 and the plugin into it, removes the
old `FlotsamAllResources` plugin, and closes when you press Enter.

- `FlotsamModMenu-Setup.exe` — install (asks for the game folder if it is not in a usual place)
- `FlotsamModMenu-Setup.exe --uninstall` — remove the plugin (keeps BepInEx for other mods)
- `FlotsamModMenu-Setup.exe --silent "C:\path\to\Flotsam"` — install with no prompts

The EXE is one file and includes the .NET runtime, so it needs no setup on the target PC.
It is built from `installer/` with `dotnet publish -c Release -o publish`.

## What to install

1. **BepInEx 5.4.23.6 (Windows x64)** — the Mono build, *not* the BepInEx 6 / IL2CPP beta.
   Download: https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip
   (or use the bundled zip in `dist/`, which already contains BepInEx + this plugin)
2. **This plugin** — `dist/FlotsamModMenu.dll`, built against the installed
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
      └─ FlotsamModMenu\
         └─ FlotsamModMenu.dll   <- this plugin (any subfolder name works)
```

Exact plugin path:

```
C:\Program Files\Epic Games\Flotsam\BepInEx\plugins\FlotsamModMenu\FlotsamModMenu.dll
```

This replaces the older `FlotsamAllResources` plugin. Delete
`BepInEx\plugins\FlotsamAllResources\` if it is still there.

## Config file

Created after the first run: `...\BepInEx\config\wyld.flotsam.modmenu.cfg`

- `[Hotkeys] OpenMenu` — default `F1`
- `[Hotkeys] MaxBuildSize` — default `F2`
- `[Hotkeys] FinishResearch` — default `F3`
- `[Hotkeys] PerfectHealthHappiness` — default `F4`
- `[Items] Amount` — how many of the picked item to add per click (default `100`, range 1–9999)
- `[Items] IncludeQuestItems` — default `false`; quest items can break story logic
- `[Build] MaxBuildCapacity` — town tug capacity on F2 (default `1000000`)

Log: `...\BepInEx\LogOutput.log` — look for `Flotsam Mod Menu 2.0.0 loaded`.

## How it works

### F1 — item menu
The menu is drawn with Unity IMGUI (`OnGUI`) over the game. It lists every item in
`GameManager.Settings.ItemSettings.ItemProperties` (skipping `DEPRECATED*` assets and, by default,
quest items), sorted by name, with a search box and an amount field.

Clicking an item calls the same path the old plugin used:

1. The item is whitelisted on every storage `ItemFilter` (`AcceptedTags` via reflection, plus the
   shared `AllItems` / `AcceptedItems` sets), so even seed-tagged items can be stored.
2. `Community.AddFoundItem(props)` registers the item as discovered and unlocks its decoration.
3. Each copy is placed with `Community.ReturnAvailableStorages(item)` +
   `GameManager.ResourceManager.SpawnItemToInventory(...)`; if storage is full it falls back to
   `SubInventory.AddItem(item, ignoreCapacity: true)`, and finally to a forced `AddItem` into the
   matching sub-inventory.

### F2 — max build size
Every `Engine` in the loaded town gets `_tugCapacity = MaxBuildCapacity` through reflection (the
game sums this into `Engine.TownTugCapacity`, the build limit shown in the weight bar). A Harmony
postfix on `Engine.CanTug` also returns `true` while the cheat is on, so placement is never blocked
by weight. The capacity is re-applied if you load another save or a new engine appears.

### F3 — finish research
Finishes the current research the same way the old plugin did: adds points one at a time through
`CommunityResearch.AddResearchPoints` and lets `CommunityResearch.ResearchPoint()` complete it.
Then walks `GameManager.Settings.TechTree.Nodes`, calls `TechTreeNode.Unlock()` on every locked node
and registers each `BuildableProperties` unlockable with `CommunityResearch.UnlockBuildable`.

### F4 — perfect health and happiness
For every living agent in `Community.PlayerCommunity.Agents`:

- an active disease is ended with `Disease.FinishDisease(agent)`;
- `Vitals.ResetAllVitals()` puts hunger and thirst back to 0 and pollution to 0 (the game's own
  "Restore All Drifters" dev-tools path);
- `Morale` fields (`CurrentMood`, `CurrentMorale`, `CurrentMoraleFloat`) are set to the top of
  `MoraleRange` and its category is refreshed.

While F4 is on, a Harmony postfix on `Morale.ReturnMoodScore` returns the top of the morale range,
so the game's own `Morale.Update` keeps mood and morale at maximum, and the vitals are restored
again every half second. Press F4 again to turn it off.

## Rebuilding

```bash
cd flotsam-mod-menu
dotnet build -c Release
# or: dotnet build -c Release -p:GameDir="D:\Games\Flotsam"
```

If BepInEx is already installed in the game folder, the project picks up `BepInEx\core\BepInEx.dll`
from there automatically (otherwise it uses the local `lib\BepInEx.dll`).

## Uninstall

Delete `BepInEx\plugins\FlotsamModMenu\`. To remove BepInEx entirely, delete `winhttp.dll`,
`doorstop_config.ini`, `.doorstop_version` and the `BepInEx` folder. No game files or saves are
modified.
