#!/usr/bin/env python3
"""
Set an exact count for every item type in a Flotsam save's town storage.

Flotsam keeps loose resources as single item objects inside each storage
sub-inventory of the town's buildings. Earlier F7 presses can leave thousands
of copies of a type behind, so "150 of each" means: trim the extras and top up
anything short.

Safety rules:
  * Extra copies are taken from building output buffers first, then from the
    town stockpile.
  * Items marked IsReserved, and items that a project assignment references
    through ItemsToHaul, are never removed. Types can therefore end up a little
    over the target when many copies are reserved.
  * A timestamped .bak copy is written before the save is touched.

Usage:
    python flotsam_set_item_counts.py --file "Snorkleville2.fs" --count 150 --dry-run
    python flotsam_set_item_counts.py --file "Snorkleville2.fs" --count 150
    python flotsam_set_item_counts.py --inplace --save "Snorkleville (All Resources)" --count 150
"""

import argparse
import copy
import os
import shutil
import sys
import time

import flotsam_all_resources as F


def referenced_item_indexes(save_obj):
    """Every item index a non-storage record points at (e.g. ItemsToHaul)."""
    out = set()

    def walk(obj):
        if isinstance(obj, dict):
            for key, value in obj.items():
                if key == "Item" and isinstance(value, dict) and isinstance(value.get("i"), int):
                    out.add(value["i"])
                walk(value)
        elif isinstance(obj, list):
            for value in obj:
                walk(value)

    walk(save_obj)
    return out


def slot_items(slots):
    return [item for slot in slots for item in (slot.get("Items") or [])]


def counts_by_pi(items):
    counts = {}
    for item in items:
        counts[item.get("pi")] = counts.get(item.get("pi"), 0) + 1
    return counts


def set_counts(save_obj, item_table, target, reg=None, include_quest=False):
    guids = save_obj["PersistentProperties"]["_persistentPropertiesGuids"]
    index_of = {g: i for i, g in enumerate(guids)}

    new_guids = 0
    for guid in item_table:
        if guid not in index_of:
            index_of[guid] = len(guids)
            guids.append(guid)
            new_guids += 1
    pi_of = {guid: index_of[guid] for guid in item_table}
    name_of_pi = {}
    for guid, name in item_table.items():
        name_of_pi[pi_of[guid]] = name

    town = F.player_town(save_obj)
    all_slots = F.storage_slots(town)
    stock = [s for s in all_slots if s.get("SubInventoryType") == 0]
    if not stock:
        sys.exit("No stockpile slots found in the main town; can't place items.")

    protected = referenced_item_indexes(save_obj)
    before = counts_by_pi(slot_items(all_slots))
    table_pis = set(pi_of.values())
    trim_order = [s for s in all_slots if s.get("SubInventoryType") == 2] + stock

    # Types that are not in the item table but already sit in storage (animal
    # feed, for example) are topped up too, unless they are quest objects.
    fill_pis = set(table_pis)
    for pi in before:
        if pi in table_pis:
            continue
        guid_name = ((reg or {}).get(guids[pi]) or ("", ""))[0]
        if guid_name.startswith(F.SKIP_PREFIXES) and not include_quest:
            continue
        fill_pis.add(pi)
        name_of_pi.setdefault(pi, guid_name or f"pi {pi}")

    used = []
    F.all_persistent_indices(save_obj, used)
    next_index = (max(used) + 1) if used else 1

    removed = 0
    added = 0
    stuck = {}

    for n, pi in enumerate(sorted(table_pis | set(before.keys()))):
        have = before.get(pi, 0)
        if have > target:
            want = have - target
            for slot in trim_order:
                if want <= 0:
                    break
                kept = []
                for item in slot.get("Items") or []:
                    if (want > 0
                            and item.get("pi") == pi
                            and not item.get("IsReserved")
                            and item.get("PersistentIndex") not in protected):
                        want -= 1
                        removed += 1
                        continue
                    kept.append(item)
                slot["Items"] = kept
            if want > 0:
                stuck[name_of_pi.get(pi, pi)] = want
        elif have < target and pi in fill_pis:
            want = target - have
            for k in range(want):
                slot = stock[(n * target + k) % len(stock)]
                slot.setdefault("Items", [])
                if slot["Items"] is None:
                    slot["Items"] = []
                slot["Items"].append({
                    "PersistentIndex": next_index,
                    "IsReserved": False,
                    "IsSalvageAble": True,
                    "pi": pi,
                })
                next_index += 1
                added += 1

    return {"removed": removed, "added": added, "stuck": stuck,
            "new_guids": new_guids, "before": before, "town": town,
            "all_slots": all_slots, "name_of_pi": name_of_pi, "stock": stock}


def write_file(path, save_obj, info):
    """Same container as the game uses, but keeps _name and _communityName."""
    import gzip
    import json
    inner = json.dumps(save_obj, separators=(",", ":")).encode("utf-8")
    packed = gzip.compress(inner, 6)
    info = dict(info)
    info["_timestamp"] = "/Date(%d%s)/" % (
        int(time.time() * 1000),
        time.strftime("%z") or "-0000",
    )
    outer = json.dumps({"_data": list(packed), "_info": info}, separators=(",", ":"))
    with open(path, "wb") as f:
        f.write(gzip.compress(outer.encode("utf-8"), 6))


def main():
    ap = argparse.ArgumentParser(description="Set an exact count of each item type in a save.")
    ap.add_argument("--save", help="save slot name (default: most recently modified)")
    ap.add_argument("--file", help="path to a .fs file inside a save folder (overrides --save)")
    ap.add_argument("--count", type=int, default=150, help="how many of each item type (default 150)")
    ap.add_argument("--dry-run", action="store_true", help="report what would change, write nothing")
    ap.add_argument("--include-quest-items", action="store_true",
                    help="also top up QuestItem_/DEPRECATED types that are already in storage")
    ap.add_argument("--game", help="Flotsam install folder, if auto-detect fails")
    args = ap.parse_args()

    if args.count < 1:
        sys.exit("--count must be at least 1")

    root = F.saves_root()
    if not os.path.isdir(root):
        sys.exit("No Flotsam saves folder at " + root)

    if args.file:
        fs_path = os.path.abspath(args.file)
        if not os.path.isfile(fs_path):
            sys.exit("No save file at " + fs_path)
        folder = os.path.basename(os.path.dirname(fs_path))
        if not os.path.isfile(os.path.join(os.path.dirname(fs_path), folder + ".fs")):
            print("Note: this file is not its folder's main .fs save; editing it directly.")
    else:
        saves = F.list_saves()
        if not saves:
            sys.exit("No saves found.")
        if args.save:
            match = [s for s in saves if s[0].lower() == args.save.lower()]
            if not match:
                sys.exit(f"No save named {args.save!r}.")
            folder, fs_path = match[0][0], match[0][1]
        else:
            folder, fs_path = max(saves, key=lambda s: s[5])[0], max(saves, key=lambda s: s[5])[1]

    game = F.find_game(args.game)
    reg = F.read_registry(game)
    item_table = {g: n for g, (n, t) in reg.items()
                  if t == "ItemProperties" and not n.startswith(F.SKIP_PREFIXES)}
    if not item_table:
        sys.exit("No ItemProperties found in the game files - is this a Flotsam install?")
    save_obj, info = F.load_save(fs_path)

    crew_before = len(F.player_town(save_obj).get("Agents") or [])
    result = set_counts(save_obj, item_table, args.count, reg, args.include_quest_items)
    total_before = sum(result["before"].values())

    if args.dry_run:
        after = counts_by_pi(slot_items(result["all_slots"]))
        over = {str(result["name_of_pi"].get(pi) or f"pi {pi} (not an item type)"): c
                for pi, c in after.items() if c > args.count}
        print(f"File                 : {fs_path}")
        print(f"Item types in game   : {len(item_table)}")
        print(f"Target per type      : {args.count}")
        print(f"Items before         : {total_before}")
        print(f"Would remove         : {result['removed']}")
        print(f"Would add            : {result['added']}")
        print(f"Items after          : {sum(after.values())}")
        if over:
            print(f"Types over target    : {len(over)} (reserved or in output buffers)")
            for name, count in sorted(over.items())[:10]:
                print(f"  {name:28s} x{count}")
        print("\nDry run: nothing written.")
        return

    backup = fs_path + ".items-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
    shutil.copy2(fs_path, backup)

    old_size = os.path.getsize(fs_path)
    write_file(fs_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(fs_path) - old_size)
        write_file(fs_path, save_obj, info)

    # --- verify by reading the file back ---
    check, check_info = F.load_save(fs_path)
    town = F.player_town(check)
    slots = F.storage_slots(town)
    after = counts_by_pi(slot_items(slots))
    names = {i: n for i, n in enumerate(check["PersistentProperties"]["_persistentPropertiesGuids"])}
    got = {names.get(pi, str(pi)): c for pi, c in after.items()}
    pi_of_name = {}
    for guid, name in item_table.items():
        idx = check["PersistentProperties"]["_persistentPropertiesGuids"].index(guid)
        pi_of_name[name] = idx

    problems = []
    total_after = 0
    table_pi_values = set(pi_of_name.values())
    for name, pi in pi_of_name.items():
        count = after.get(pi, 0)
        total_after += count
        if count != args.count:
            problems.append(f"{name}: {count}")
    for pi, count in after.items():
        if pi not in table_pi_values:
            total_after += count
            if count != args.count:
                label = ((reg.get(names.get(pi, "")) or ("", ""))[0] or names.get(pi, pi))
                problems.append(f"{label} (not an item type): {count}")
    if len(town.get("Agents") or []) != crew_before:
        problems.append("crew count changed")
    indexes = [item["PersistentIndex"] for slot in slots for item in (slot.get("Items") or [])]
    if len(indexes) != len(set(indexes)):
        problems.append("duplicate item indexes")

    print(f"File                 : {fs_path}")
    print(f"Item types           : {len(item_table)}")
    print(f"Target per type      : {args.count}")
    print(f"Items before         : {total_before}")
    print(f"Removed              : {result['removed']}")
    print(f"Added                : {result['added']}")
    print(f"Items after          : {total_after}")
    print(f"New GUIDs registered : {result['new_guids']}")
    print(f"Crew / buildings     : {len(town.get('Agents') or [])} / {len(town.get('Buildables') or [])}")
    print(f"Backup of original   : {backup}")
    if problems:
        print(f"\nTypes not at target  : {len(problems)}")
        for p in problems[:15]:
            print("  - " + p)
        if len(problems) > 15:
            print(f"  ... and {len(problems) - 15} more")
    print("\nSave reads back: " + ("every item type matches the target." if not problems
                                  else "see the list above."))


if __name__ == "__main__":
    main()
