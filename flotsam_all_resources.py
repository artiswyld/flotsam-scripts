#!/usr/bin/env python3
"""
Flotsam "all resources" save modder.

Flotsam stores resources as individual item objects inside each community's
storage inventories. This script injects a stack of every item type that ships
with the game into a save, so the resource bar fills up with everything.

It never edits a save in place unless you pass --inplace: by default it writes a
separate save slot ("<name> (All Resources)") next to the original, so the
untouched game save stays loadable if anything goes wrong.

Save format (Flotsam 1.0.x):
    file.fs  =  gzip( {"_data": [<bytes of inner gzip>], "_info": {...}} )
    inner    =  gzip( save JSON )

Usage:
    python flotsam_all_resources.py --list
    python flotsam_all_resources.py --save Snorkleville
    python flotsam_all_resources.py --save Snorkleville --amount 100 --inplace
"""

import argparse
import gzip
import json
import os
import re
import sys
import time

GAME_CANDIDATES = [
    r"C:\Program Files\Epic Games\Flotsam",
    r"C:\Program Files (x86)\Epic Games\Flotsam",
    r"C:\Program Files (x86)\Steam\steamapps\common\Flotsam",
    r"C:\Program Files\Steam\steamapps\common\Flotsam",
    r"D:\Steam\steamapps\common\Flotsam",
    r"E:\Steam\steamapps\common\Flotsam",
]

# Item categories that are left out: they are story/quest progression objects
# rather than resources, and injecting them can confuse the quest logic.
SKIP_PREFIXES = ("DEPRECATED", "QuestItem_")


def saves_root():
    return os.path.join(os.environ["USERPROFILE"], "AppData", "LocalLow",
                        "Pajama Llama Games", "Flotsam", "Saves")


def find_game(explicit=None):
    if explicit:
        return explicit
    for c in GAME_CANDIDATES:
        if os.path.isfile(os.path.join(c, "Flotsam.exe")):
            return c
    sys.exit("Could not find the Flotsam install. Pass --game \"<folder with Flotsam.exe>\".")


def read_registry(game_dir):
    """Return {guid: (name, type)} from the GUID table baked into the build."""
    path = os.path.join(game_dir, "Flotsam_Data", "sharedassets2.assets")
    with open(path, "rb") as f:
        data = f.read()
    toks = [(m.start(), m.group().decode("ascii", "replace"))
            for m in re.finditer(rb"[\x20-\x7e]{3,80}", data)]
    reg = {}
    for i, (_pos, s) in enumerate(toks):
        s = s.strip()
        if len(s) >= 32 and re.fullmatch(r"[0-9a-f]{32}[\x20-\x7e]?", s):
            typ = toks[i - 1][1].strip() if i >= 1 else ""
            name = toks[i - 2][1].strip() if i >= 2 else ""
            reg.setdefault(s[:32], (name, typ))
    return reg


def item_table(game_dir):
    reg = read_registry(game_dir)
    items = {g: n for g, (n, t) in reg.items()
             if t == "ItemProperties" and not n.startswith(SKIP_PREFIXES)}
    if not items:
        sys.exit("No ItemProperties found in the game files - is this a Flotsam install?")
    return items


def list_saves():
    root = saves_root()
    out = []
    for folder in sorted(os.listdir(root)):
        d = os.path.join(root, folder)
        fs = os.path.join(d, folder + ".fs")
        if os.path.isfile(fs):
            try:
                info = json.loads(gzip.decompress(open(fs, "rb").read()))["_info"]
            except Exception:
                info = {}
            out.append((folder, fs, os.path.getsize(fs),
                        info.get("_day"), info.get("_drifterCount"),
                        os.path.getmtime(fs)))
    return out


def load_save(path):
    with open(path, "rb") as f:
        outer = json.loads(gzip.decompress(f.read()))
    return json.loads(gzip.decompress(bytes(outer["_data"]))), outer.get("_info", {})


def write_save(path, save_obj, info, name):
    inner = json.dumps(save_obj, separators=(",", ":")).encode("utf-8")
    packed = gzip.compress(inner, 6)
    info = dict(info)
    info["_name"] = name
    info["_communityName"] = name
    info["_timestamp"] = "/Date(%d%s)/" % (
        int(time.time() * 1000),
        time.strftime("%z") or "-0000",
    )
    outer = json.dumps({"_data": list(packed), "_info": info}, separators=(",", ":"))
    with open(path, "wb") as f:
        f.write(gzip.compress(outer.encode("utf-8"), 6))
    return inner


def all_persistent_indices(obj, out):
    if isinstance(obj, dict):
        for k, v in obj.items():
            if k == "PersistentIndex" and isinstance(v, int):
                out.append(v)
            all_persistent_indices(v, out)
    elif isinstance(obj, list):
        for v in obj:
            all_persistent_indices(v, out)


def player_town(save_obj):
    towns = [c for c in save_obj.get("Communities") or []
             if c.get("Buildables")]
    if not towns:
        sys.exit("This save has no community with buildings - load it in game once, then retry.")
    return max(towns, key=lambda c: len(c["Buildables"]))


def storage_slots(town):
    """Storage slots that hold loose resources (town stockpile + building storage)."""
    slots = []
    for bb in town["Buildables"]:
        inv = bb.get("Inventory") or {}
        for sub in inv.get("_subInventories") or []:
            if sub.get("SubInventoryType") in (0, 2):
                slots.append(sub)
    return slots


def inject(save_obj, items, amount):
    guids = save_obj["PersistentProperties"]["_persistentPropertiesGuids"]
    index_of = {g: i for i, g in enumerate(guids)}

    added_types = 0
    for g in items:
        if g not in index_of:
            index_of[g] = len(guids)
            guids.append(g)
            added_types += 1

    town = player_town(save_obj)
    slots = storage_slots(town)
    if not slots:
        sys.exit("No storage slots found in the main town; can't place items.")

    used = []
    all_persistent_indices(save_obj, used)
    next_index = (max(used) + 1) if used else 1

    added = 0
    for n, (g, _name) in enumerate(sorted(items.items(), key=lambda kv: kv[1])):
        pi = index_of[g]
        for k in range(amount):
            slot = slots[(n * amount + k) % len(slots)]
            if not slot.get("Items"):
                slot["Items"] = []
            slot["Items"].append({
                "PersistentIndex": next_index,
                "IsReserved": False,
                "IsSalvageAble": True,
                "pi": pi,
            })
            next_index += 1
            added += 1
    return added, added_types, len(slots)


def main():
    ap = argparse.ArgumentParser(description="Give a Flotsam save every resource in the game.")
    ap.add_argument("--list", action="store_true", help="list save slots and exit")
    ap.add_argument("--save", help="save slot name to copy (default: most recently modified)")
    ap.add_argument("--amount", type=int, default=25, help="copies of each item (default 25)")
    ap.add_argument("--inplace", action="store_true", help="edit the save itself (a .bak is kept)")
    ap.add_argument("--game", help="Flotsam install folder, if auto-detect fails")
    args = ap.parse_args()

    root = saves_root()
    if not os.path.isdir(root):
        sys.exit("No Flotsam saves folder at " + root)

    if args.list:
        for folder, _fs, size, day, crew, mtime in list_saves():
            print(f"{folder:32s} day {str(day):>4s}  crew {str(crew):>2s}  "
                  f"{size:>8d} B  {time.strftime('%Y-%m-%d %H:%M', time.localtime(mtime))}")
        return

    saves = list_saves()
    if not saves:
        sys.exit("No saves found.")
    if args.save:
        match = [s for s in saves if s[0].lower() == args.save.lower()]
        if not match:
            sys.exit(f"No save named {args.save!r}. Use --list to see them.")
        folder, fs_path = match[0][0], match[0][1]
    else:
        folder, fs_path = max(saves, key=lambda s: s[5])[0], max(saves, key=lambda s: s[5])[1]

    game = find_game(args.game)
    items = item_table(game)
    save_obj, info = load_save(fs_path)

    added, new_types, slot_count = inject(save_obj, items, args.amount)

    if args.inplace:
        out_folder, out_name = folder, folder
        backup = fs_path + ".bak"
        if not os.path.exists(backup):
            with open(fs_path, "rb") as src, open(backup, "wb") as dst:
                dst.write(src.read())
    else:
        out_name = folder + " (All Resources)"
        out_folder = out_name
        backup = None

    out_dir = os.path.join(root, out_folder)
    os.makedirs(out_dir, exist_ok=True)
    out_path = os.path.join(out_dir, out_folder + ".fs")
    write_save(out_path, save_obj, info, out_name)

    # --- verify by reading the file back ---
    check, _ = load_save(out_path)
    town = player_town(check)
    names = {i: n for i, n in enumerate(check["PersistentProperties"]["_persistentPropertiesGuids"])}
    have = {}
    for sub in storage_slots(town):
        for it in sub.get("Items") or []:
            g = names[it["pi"]]
            have[items.get(g, g)] = have.get(items.get(g, g), 0) + 1
    print(f"Item types in game database : {len(items)}")
    print(f"Item types stacked in save  : {len(have)}")
    print(f"New items added             : {added} ({args.amount} of each) across {slot_count} storage slots")
    print(f"New GUIDs registered        : {new_types}")
    print(f"Written                     : {out_path}")
    if backup:
        print(f"Backup of original          : {backup}")
    print("\nSample of what is now in storage:")
    for n, c in sorted(have.items())[:15]:
        print(f"  {n:28s} x{c}")
    print(f"  ... and {max(0, len(have) - 15)} more")


if __name__ == "__main__":
    main()
