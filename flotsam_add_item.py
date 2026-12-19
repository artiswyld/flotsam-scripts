#!/usr/bin/env python3
"""
Add N copies of one named item to a Flotsam save's town storage.

The item is looked up by its real name in the game files (e.g.
QuestItem_SpaceshipFramework). The save is edited in place and a timestamped
.bak copy is written first.

Usage:
    python flotsam_add_item.py --file <save.fs> --name QuestItem_SpaceshipFramework --count 100
"""

import argparse
import os
import shutil
import sys
import time

import flotsam_all_resources as F
from flotsam_set_item_counts import write_file


def slots_for(town):
    slots = F.storage_slots(town)
    stock = [s for s in slots if s.get("SubInventoryType") == 0]
    return stock or slots


def count_item(save_obj, pi):
    town = F.player_town(save_obj)
    total = 0
    for slot in F.storage_slots(town):
        for item in slot.get("Items") or []:
            if item.get("pi") == pi:
                total += 1
    return total


def main():
    ap = argparse.ArgumentParser(description="Add copies of one item to a Flotsam save.")
    ap.add_argument("--file", required=True, help="path to the .fs save file")
    ap.add_argument("--name", required=True, help="item name from the game files")
    ap.add_argument("--count", type=int, default=100, help="how many to add (default 100)")
    args = ap.parse_args()

    if args.count < 1:
        sys.exit("--count must be at least 1")

    fs_path = os.path.abspath(args.file)
    if not os.path.isfile(fs_path):
        sys.exit("No save file at " + fs_path)

    reg = F.read_registry(F.find_game())
    matches = [g for g, (name, typ) in reg.items()
               if name == args.name and typ == "ItemProperties"]
    if not matches:
        sys.exit(f"No item named {args.name!r} in the game files.")
    guid = matches[0]

    save_obj, info = F.load_save(fs_path)
    guids = save_obj["PersistentProperties"]["_persistentPropertiesGuids"]
    if guid not in guids:
        guids.append(guid)
    pi = guids.index(guid)

    town = F.player_town(save_obj)
    slots = slots_for(town)
    if not slots:
        sys.exit("This save has no town storage to put items in.")

    used = []
    F.all_persistent_indices(save_obj, used)
    next_index = (max(used) + 1) if used else 1

    before = count_item(save_obj, pi)
    for k in range(args.count):
        slot = slots[k % len(slots)]
        if slot.get("Items") is None:
            slot["Items"] = []
        slot["Items"].append({
            "PersistentIndex": next_index,
            "IsReserved": False,
            "IsSalvageAble": True,
            "pi": pi,
        })
        next_index += 1

    backup = fs_path + ".item-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
    shutil.copy2(fs_path, backup)
    old_size = os.path.getsize(fs_path)
    write_file(fs_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(fs_path) - old_size)
        write_file(fs_path, save_obj, info)

    check, check_info = F.load_save(fs_path)
    after = count_item(check, pi)
    print(f"Item       : {args.name}")
    print(f"Save       : {fs_path} (day {check_info.get('_day')})")
    print(f"Had        : {before}")
    print(f"Added      : {args.count}")
    print(f"Now in town: {after}")
    print(f"Backup     : {backup}")
    if after != before + args.count:
        print("PROBLEM: the item count does not match.")
        sys.exit(1)
    print("Save reads back clean.")


if __name__ == "__main__":
    main()
