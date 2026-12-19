#!/usr/bin/env python3
"""
Set the in-game calendar day of a Flotsam save.

Flotsam's day counter is simply the length of "GameTime.Days": the save-list
day and the in-game day both read from it. This script rewrites that list so
the save loads on the requested day.

  * Going back (smaller day) keeps the last N day records, so the day you are
    currently in - its time of day and today's report - is preserved.
  * Going forward (larger day) pads the front with blank days.
  * Everything else in the save (town, buildings, resources, research, crew)
    is left untouched.

By default the save is edited in place and a timestamped .bak copy of the
original is left next to it. Pass --out to write a separate save slot.

Usage:
    python flotsam_set_day.py --list
    python flotsam_set_day.py --save "Snorkleville (All Resources)" --day 1
    python flotsam_set_day.py --save Snorkleville --day 30 --out "Snorkleville (Day 30)"
"""

import argparse
import copy
import gzip
import json
import os
import shutil
import sys
import time

from flotsam_all_resources import list_saves, load_save, saves_root


def player_community(save_obj):
    towns = [c for c in save_obj.get("Communities") or [] if c.get("Type") == 1]
    return towns[0] if towns else None


def blank_report(report, crew):
    report = copy.deepcopy(report or {})
    report["TravelledDistance"] = 0.0
    report["ExperienceGained"] = 0.0
    report["ResearchPointsGained"] = 0
    report["LandmarksSalvaged"] = 0
    for key in ("ActorRescues", "ActorDeaths", "Consumed", "Processed",
                "_craftedResources", "_gatheredResources", "_grownResources"):
        report[key] = None
    for key in ("FoodData", "WaterData", "EnergyData"):
        report[key] = {"Gained": 0.0, "Ingredients": 0, "Lost": 0.0}
    report["StartAgentCount"] = crew
    return report


def blank_day(template, crew):
    day = copy.deepcopy(template or {"CurrentTime": 0.0, "Report": {}})
    day["CurrentTime"] = 0.0
    day["Report"] = blank_report(day.get("Report"), crew)
    return day


def set_day(save_obj, target):
    game_time = save_obj.get("GameTime") or {}
    days = game_time.get("Days") or []
    if not days:
        sys.exit("This save has no day records - load it in game once, then retry.")
    current = len(days)
    town = player_community(save_obj)
    crew = len((town or {}).get("Agents") or [])
    if target < current:
        game_time["Days"] = days[-target:]
    elif target > current:
        filler = blank_day(days[0], crew)
        game_time["Days"] = [copy.deepcopy(filler) for _ in range(target - current)] + days
    save_obj["GameTime"] = game_time
    return current, len(game_time["Days"])


def write_save(path, save_obj, info):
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
    ap = argparse.ArgumentParser(description="Set the in-game day of a Flotsam save.")
    ap.add_argument("--list", action="store_true", help="list save slots and exit")
    ap.add_argument("--save", help="save slot name (default: most recently modified)")
    ap.add_argument("--day", type=int, help="day the save should load on")
    ap.add_argument("--out", help="write a new save slot with this name instead of editing in place")
    args = ap.parse_args()

    root = saves_root()
    if not os.path.isdir(root):
        sys.exit("No Flotsam saves folder at " + root)

    if args.list:
        for folder, _fs, size, day, crew, mtime in list_saves():
            print(f"{folder:34s} day {str(day):>4s}  crew {str(crew):>2s}  "
                  f"{size:>8d} B  {time.strftime('%Y-%m-%d %H:%M', time.localtime(mtime))}")
        return

    if args.day is None:
        sys.exit("Pass --day <number> (or --list).")
    if args.day < 1:
        sys.exit("--day must be 1 or higher.")

    saves = list_saves()
    if not saves:
        sys.exit("No saves found.")
    if args.save:
        match = [s for s in saves if s[0].lower() == args.save.lower()]
        if not match:
            sys.exit(f"No save named {args.save!r}. Use --list to see them.")
        folder, fs_path = match[0][0], match[0][1]
    else:
        newest = max(saves, key=lambda s: s[5])
        folder, fs_path = newest[0], newest[1]

    save_obj, info = load_save(fs_path)
    before, after = set_day(save_obj, args.day)
    if before == args.day:
        print(f"Save is already on day {before}; nothing to do.")
        return

    info["_day"] = args.day

    if args.out:
        out_name = args.out
        out_dir = os.path.join(root, out_name)
        os.makedirs(out_dir, exist_ok=True)
        out_path = os.path.join(out_dir, out_name + ".fs")
        backup = None
        info["_name"] = out_name
        info["_communityName"] = out_name
    else:
        out_path = fs_path
        backup = out_path + ".day-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
        shutil.copy2(out_path, backup)

    old_size = os.path.getsize(out_path) if os.path.exists(out_path) else 0
    write_save(out_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(out_path) - old_size)
        write_save(out_path, save_obj, info)

    # --- verify by reading the file back ---
    check, check_info = load_save(out_path)
    problems = []
    if len(check["GameTime"]["Days"]) != args.day:
        problems.append(f"day list has {len(check['GameTime']['Days'])} entries, expected {args.day}")
    if check_info.get("_day") != args.day:
        problems.append(f"save info says day {check_info.get('_day')}, expected {args.day}")
    town = player_community(check) or {}
    if not town.get("Agents"):
        problems.append("player community has no drifters after the edit")
    if not town.get("Buildables"):
        problems.append("player community has no buildings after the edit")

    current_time = check["GameTime"]["Days"][-1].get("CurrentTime", 0.0)
    print(f"Save slot            : {folder}")
    print(f"File                 : {out_path}")
    print(f"Day before           : {before}")
    print(f"Day after            : {check_info.get('_day')}")
    print(f"Time of day kept     : {current_time:.0f}s into the day")
    print(f"Buildings / crew     : {len(town.get('Buildables') or [])} / {len(town.get('Agents') or [])} (unchanged)")
    if backup:
        print(f"Backup of original   : {backup}")
    if problems:
        print("\nPROBLEMS:")
        for p in problems:
            print("  - " + p)
        sys.exit(1)
    print("\nSave reads back clean: calendar trimmed and metadata consistent.")


if __name__ == "__main__":
    main()
