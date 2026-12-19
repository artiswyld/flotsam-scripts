#!/usr/bin/env python3
"""
Stop the crew from piling up on the townheart.

Every drifter that has no other job is put on the community's "GlobalHauling"
project. That project has no agent limit and a single target (the townheart
lightboat), so with a big crew a dozen or more drifters all walk to the same
node and stand on top of each other.

This script caps how many drifters that project can hold and removes the extra
assignments, so the remaining drifters stay where they are and take other
work instead of crowding one spot.

Usage:
    python flotsam_fix_drifter_pile.py --file <save.fs> --dry-run
    python flotsam_fix_drifter_pile.py --file <save.fs> --cap 6
"""

import argparse
import os
import shutil
import sys
import time

import flotsam_all_resources as F
from flotsam_set_item_counts import write_file


def player_community(save_obj):
    towns = [c for c in save_obj.get("Communities") or [] if c.get("Type") == 1]
    if not towns:
        sys.exit("This save has no player community.")
    return towns[0]


def properties_label(save_obj, index, reg):
    guids = save_obj["PersistentProperties"]["_persistentPropertiesGuids"]
    if not isinstance(index, int) or not (0 <= index < len(guids)):
        return None
    return (reg.get(guids[index]) or (None, None))[0]


def huge_projects(town, save_obj, reg):
    out = []
    for project in town.get("Projects") or []:
        assignments = project.get("Assignments") or []
        if len(assignments) < 2:
            continue
        label = properties_label(save_obj, project.get("PropertiesIndex"), reg)
        out.append((project, label, len(assignments)))
    out.sort(key=lambda item: -item[2])
    return out


def cap_project(project, cap):
    assignments = project.get("Assignments") or []
    removed = assignments[cap:]
    project["Assignments"] = assignments[:cap]
    project["AgentLimit"] = cap
    return len(removed)


def main():
    ap = argparse.ArgumentParser(description="Stop the crew from piling on the townheart.")
    ap.add_argument("--file", required=True, help="path to the .fs save file")
    ap.add_argument("--cap", type=int, default=6,
                    help="how many drifters may work the town-wide hauling job (default 6)")
    ap.add_argument("--dry-run", action="store_true", help="report only, write nothing")
    args = ap.parse_args()

    if args.cap < 1:
        sys.exit("--cap must be at least 1")

    fs_path = os.path.abspath(args.file)
    if not os.path.isfile(fs_path):
        sys.exit("No save file at " + fs_path)

    reg = F.read_registry(F.find_game())
    save_obj, info = F.load_save(fs_path)
    town = player_community(save_obj)

    projects = huge_projects(town, save_obj, reg)
    print("Projects holding more than one drifter:")
    for project, label, count in projects:
        print(f'  #{project.get("PersistentIndex"):<4} {str(label):16s} agents {count:>3} '
              f'limit {project.get("AgentLimit")}')

    hauled = [p for p in projects if p[1] == "GlobalHauling"]
    if not hauled:
        print("\nNo GlobalHauling project with several drifters - nothing to fix.")
        return

    removed_total = 0
    for project, label, count in hauled:
        if count <= args.cap:
            print(f'\nProject #{project.get("PersistentIndex")} already has {count} '
                  f'drifter(s) (cap {args.cap}).')
            continue
        removed = cap_project(project, args.cap)
        removed_total += removed
        print(f'\nProject #{project.get("PersistentIndex")} ({label}): {count} -> {args.cap} '
              f'drifters, {removed} removed from the pile.')

    if args.dry_run:
        print("\nDry run: nothing written.")
        return

    backup = fs_path + ".pile-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
    shutil.copy2(fs_path, backup)
    old_size = os.path.getsize(fs_path)
    write_file(fs_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(fs_path) - old_size)
        write_file(fs_path, save_obj, info)

    # --- verify ---
    check, _ = F.load_save(fs_path)
    check_town = player_community(check)
    problems = []
    for project in check_town.get("Projects") or []:
        label = properties_label(check, project.get("PropertiesIndex"), reg)
        if label == "GlobalHauling":
            count = len(project.get("Assignments") or [])
            print(f'\nRead back: GlobalHauling #{project.get("PersistentIndex")} has '
                  f'{count} drifter(s), limit {project.get("AgentLimit")}.')
            if count > args.cap or project.get("AgentLimit") != args.cap:
                problems.append("GlobalHauling project was not capped as asked")
    if len(check_town.get("Agents") or []) != len(town.get("Agents") or []):
        problems.append("crew count changed")

    print(f"Backup    : {backup}")
    if problems:
        print("\nPROBLEMS:")
        for p in problems:
            print("  - " + p)
        sys.exit(1)
    print("Save reads back clean.")


if __name__ == "__main__":
    main()
