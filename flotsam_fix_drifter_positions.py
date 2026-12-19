#!/usr/bin/env python3
"""
Spread a Flotsam crew out so drifters do not stand on top of each other.

When a save loads, each drifter is spawned at its saved "Position" and then
attached to the construction nearest to that point. Drifters whose positions
are nearly identical therefore all attach to the same walkway node and end up
standing in one pile.

This script gives every drifter its own point next to a different finished
building, chosen so that no two points are closer than --spacing metres. The
game then attaches each drifter to a different node and they spread out.

Usage:
    python flotsam_fix_drifter_positions.py --file <path to .fs> --dry-run
    python flotsam_fix_drifter_positions.py --file <path to .fs>
"""

import argparse
import math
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


def finished_buildings(town):
    out = []
    for bb in town.get("Buildables") or []:
        pos = bb.get("Position") or {}
        if bb.get("BuildPhase") != 1:      # BuildPhase.Finished
            continue
        x, y, z = pos.get("x"), pos.get("y"), pos.get("z")
        if not all(isinstance(v, (int, float)) for v in (x, y, z)):
            continue
        if bb.get("PersistentIndex") == 0:  # the town root marker
            continue
        out.append((float(x), float(y), float(z), bb.get("PersistentIndex")))
    return out


def spread_points(buildings, count, spacing):
    """Farthest-point sampling so the chosen points cover the town."""
    if not buildings:
        return []
    cx = sum(b[0] for b in buildings) / len(buildings)
    cz = sum(b[2] for b in buildings) / len(buildings)
    chosen = [min(buildings, key=lambda b: math.hypot(b[0] - cx, b[2] - cz))]
    rest = [b for b in buildings if b is not chosen[0]]
    while len(chosen) < count and rest:
        best = max(rest, key=lambda b: min(math.hypot(b[0] - c[0], b[2] - c[2])
                                           for c in chosen))
        gap = min(math.hypot(best[0] - c[0], best[2] - c[2]) for c in chosen)
        if gap < spacing:
            break
        chosen.append(best)
        rest.remove(best)
    return chosen


def spread_agents(save_obj, spacing):
    town = player_community(save_obj)
    agents = town.get("Agents") or []
    buildings = finished_buildings(town)
    if len(buildings) < len(agents):
        sys.exit(f"Only {len(buildings)} finished buildings for {len(agents)} drifters.")

    targets = spread_points(buildings, len(agents), spacing)
    if len(targets) < len(agents):
        sys.exit(f"Could not find {len(agents)} points at least {spacing} m apart "
                 f"(only {len(targets)}). Use a smaller --spacing.")

    changes = []
    for i, agent in enumerate(agents):
        x, y, z, _idx = targets[i]
        old = agent.get("Position") or {}
        angle = (2.0 * math.pi * (i % 4)) / 4.0
        new = {
            "x": round(x + 0.4 * math.cos(angle), 4),
            "y": round(y + 0.2, 4),
            "z": round(z + 0.4 * math.sin(angle), 4),
        }
        changes.append((agent.get("PersistentIndex"), old, new))
        agent["Position"] = new
    return town, changes


def main():
    ap = argparse.ArgumentParser(description="Spread the crew out in a Flotsam save.")
    ap.add_argument("--file", required=True, help="path to the .fs save file")
    ap.add_argument("--spacing", type=float, default=3.0,
                    help="minimum distance between drifters in metres (default 3)")
    ap.add_argument("--dry-run", action="store_true", help="report only, write nothing")
    args = ap.parse_args()

    fs_path = os.path.abspath(args.file)
    if not os.path.isfile(fs_path):
        sys.exit("No save file at " + fs_path)

    save_obj, info = F.load_save(fs_path)
    town, changes = spread_agents(save_obj, args.spacing)

    print(f"File        : {fs_path}")
    print(f"Drifters    : {len(changes)}")
    for pi, old, new in changes:
        print(f"  #{pi:<3d} ({old.get('x'):.2f}, {old.get('z'):.2f})"
              f" -> ({new['x']:.2f}, {new['z']:.2f})")

    if args.dry_run:
        print("\nDry run: nothing written.")
        return

    backup = fs_path + ".pos-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
    shutil.copy2(fs_path, backup)
    old_size = os.path.getsize(fs_path)
    write_file(fs_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(fs_path) - old_size)
        write_file(fs_path, save_obj, info)

    # --- verify ---
    check, _ = F.load_save(fs_path)
    agents = player_community(check).get("Agents") or []
    pts = [(a["Position"]["x"], a["Position"]["z"]) for a in agents]
    problems = []
    if len(pts) != len(changes):
        problems.append(f"agent count is {len(pts)}, expected {len(changes)}")
    closest = None
    for i in range(len(pts)):
        for j in range(i + 1, len(pts)):
            d = math.hypot(pts[i][0] - pts[j][0], pts[i][1] - pts[j][1])
            if closest is None or d < closest[0]:
                closest = (d, i, j)
    if closest and closest[0] < args.spacing - 0.5:
        problems.append(f"two drifters are {closest[0]:.2f} m apart "
                        f"(#{closest[1]} and #{closest[2]})")

    print(f"Backup      : {backup}")
    print(f"Closest pair: {closest[0]:.2f} m (#{closest[1]}, #{closest[2]})")
    if problems:
        print("\nPROBLEMS:")
        for p in problems:
            print("  - " + p)
        sys.exit(1)
    print("\nSave reads back: every drifter has its own position.")


if __name__ == "__main__":
    main()
