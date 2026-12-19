# flotsam-scripts

Save-editing scripts and a BepInEx mod menu for the game Flotsam.

## Mod menu

`flotsam-mod-menu/` is a BepInEx plugin with an in-game overlay menu:

- **F1** — open the item menu and pick any item to add to your town storage
- **F2** — max build size (town tug / weight capacity)
- **F3** — finish all research
- **F4** — perfect health and happiness for every drifter

See `flotsam-mod-menu/README.md` for install steps and details.

## Save-editing scripts

Python scripts that edit Flotsam save files:

- `flotsam_all_resources.py` — add a stack of every item type to a save
- `flotsam_add_item.py` — add items to a save
- `flotsam_add_drifters.py` — add drifters
- `flotsam_set_item_counts.py`, `flotsam_set_day.py` — set item counts and the day
- `flotsam_fix_drifter_positions.py`, `flotsam_fix_drifter_pile.py` — fix drifter positions
