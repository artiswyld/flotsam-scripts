#!/usr/bin/env python3
"""
Add extra drifters to a Flotsam save.

Each drifter in a save is two linked records:

  * an entry in the player community's "Agents" list (vitals, rig, inventory,
    assignments, attributes), and
  * an "AgentDescriptor" in ActorDescriptorPersistentData._actorDescriptors,
    matched by the drifter's AgentDescriptorID.

This script clones one of the existing player drifters, gives the clone a fresh
persistent index, a fresh descriptor id and a new name, and appends both
records. Clones keep the level/attributes of the drifter they are copied from,
so they arrive maxed if the source was maxed.

By default the save is edited in place and a timestamped .bak copy of the
original file is left next to it. Pass --out to write a separate save slot
instead.

Usage:
    python flotsam_add_drifters.py --list
    python flotsam_add_drifters.py --save "Snorkleville (All Resources)" --count 6
    python flotsam_add_drifters.py --save Snorkleville --count 4 --out "Snorkleville (Crew)"
    python flotsam_add_drifters.py --save X --count 3 --names "Marlow,Pell,Quill"
"""

import argparse
import copy
import gzip
import json
import math
import os
import shutil
import sys
import time

from flotsam_all_resources import list_saves, load_save, saves_root

# Names used for the new drifters, in order. Names already present in the save
# are skipped, and the list is reused with a suffix if more drifters are wanted.
DEFAULT_NAMES = [
    "Marlow Tides", "Pell", "Coral Finch", "Briney Voss", "Sable Wrack",
    "Quill", "Odessa Salt", "Bram Netley", "Juno Reef", "Tarn",
    "Mira Shoal", "Gulliver Pike", "Nessa Drift", "Rook",
]


def player_community(save_obj):
    towns = [c for c in save_obj.get("Communities") or [] if c.get("Type") == 1]
    if not towns:
        sys.exit("This save has no player community - load it in game once, then retry.")
    return towns[0]


def descriptor_table(save_obj):
    table = save_obj.get("ActorDescriptorPersistentData", {}).get("_actorDescriptors") or []
    by_id = {}
    for entry in table:
        uid = entry.get("_uniqueID")
        if isinstance(uid, int):
            by_id[uid] = entry
    return table, by_id


def agent_indexes(town):
    """Every persistent index already used to reference an agent."""
    used = [a.get("PersistentIndex") for a in town.get("Agents") or []
            if isinstance(a.get("PersistentIndex"), int)]
    for agent in town.get("Agents") or []:
        for project in (agent.get("Vitals") or {}).get("Projects") or []:
            used.extend(assignment_agent_indexes(project))
    for project in town.get("Projects") or []:
        used.extend(assignment_agent_indexes(project))
    return used


def assignment_agent_indexes(project):
    out = []
    for assignment in project.get("Assignments") or []:
        ref = assignment.get("Agent")
        if isinstance(ref, dict) and isinstance(ref.get("i"), int):
            out.append(ref["i"])
    return out


def pick_names(descriptors, count, explicit):
    existing = {entry.get("_name") for entry in descriptors if entry.get("_name")}
    pool = [n.strip() for n in explicit] if explicit else list(DEFAULT_NAMES)
    names = []
    for name in pool:
        if name and name not in existing and name not in names:
            names.append(name)
    i = 2
    while len(names) < count:
        for base in pool or ["Drifter"]:
            candidate = f"{base} {i}"
            if candidate not in existing and candidate not in names:
                names.append(candidate)
                if len(names) >= count:
                    break
        i += 1
    return names[:count]


def build_drifter(template_agent, template_descriptor, new_index, new_descriptor_id,
                  name, position):
    agent = copy.deepcopy(template_agent)
    agent["PersistentIndex"] = new_index
    agent["AgentDescriptorID"] = new_descriptor_id
    agent["IsCaptain"] = False
    agent["SalvageLocked"] = False
    agent["QuestToStart"] = None
    agent["Parent"] = 1          # ParentType.Construction
    agent["ParentIndex"] = 0
    agent["Position"] = position

    # A fresh drifter carries nothing and has no reserved food/water projects.
    agent["Inventory"] = {
        "_subInventories": [
            {"IncomingItems": None, "Items": [], "SubInventoryType": 0},
        ],
    }
    vitals = agent.get("Vitals") or {}
    vitals["Projects"] = []
    vitals["HungerAmount"] = 0
    vitals["ThirstAmount"] = 0
    vitals["PollutionAmount"] = 0
    vitals["PollutionAmountFloat"] = 0
    vitals["ExhaustionAmount"] = 0
    vitals["CurrentDisease"] = None
    if isinstance(vitals.get("FoodDiet"), dict):
        vitals["FoodDiet"]["_entries"] = None
    agent["Vitals"] = vitals

    descriptor = copy.deepcopy(template_descriptor)
    descriptor["_uniqueID"] = new_descriptor_id
    descriptor["_name"] = name
    descriptor["_actorProfileIndex"] = -1   # no profile => no quest to start
    descriptor["_actorType"] = 0
    descriptor["_isRefugee"] = False
    return agent, descriptor


def add_drifters(save_obj, count, names):
    town = player_community(save_obj)
    agents = town.setdefault("Agents", [])
    table, by_id = descriptor_table(save_obj)
    if not agents:
        sys.exit("The player community has no drifters to copy - load the save in game once, then retry.")

    # Only copy drifters that have no quest profile attached, so no quest is duplicated.
    templates = []
    for agent in agents:
        descriptor = by_id.get(agent.get("AgentDescriptorID"))
        if descriptor and descriptor.get("_actorProfileIndex", -1) == -1:
            templates.append((agent, descriptor))
    if not templates:
        templates = [(a, by_id[a["AgentDescriptorID"]]) for a in agents
                     if a.get("AgentDescriptorID") in by_id]
    if not templates:
        sys.exit("Could not find any drifter descriptor to copy.")

    # Copy from the strongest drifters so new arrivals start maxed out too.
    top_level = max((a.get("DrifterAttributes") or {}).get("Level", 0)
                    for a, _ in templates)
    leveled = [(a, d) for a, d in templates
               if (a.get("DrifterAttributes") or {}).get("Level", 0) == top_level]
    if leveled:
        templates = leveled

    next_agent_index = max(agent_indexes(town) + [-1]) + 1
    next_descriptor_id = max([e.get("_uniqueID", 0) for e in table] + [0]) + 1
    if next_descriptor_id > 65535:
        sys.exit("No free actor descriptor ids left in this save.")

    base = templates[0][0].get("Position") or {"x": 0.0, "y": 0.0, "z": 0.0}
    created = []
    for i in range(count):
        template_agent, template_descriptor = templates[i % len(templates)]
        angle = (2.0 * math.pi * i) / max(count, 1)
        position = {
            "x": float(base.get("x", 0.0)) + 1.5 * math.cos(angle),
            "y": float(base.get("y", 0.0)),
            "z": float(base.get("z", 0.0)) + 1.5 * math.sin(angle),
        }
        agent_id = next_agent_index + i
        descriptor_id = next_descriptor_id + i
        agent, descriptor = build_drifter(template_agent, template_descriptor,
                                          agent_id, descriptor_id, names[i], position)
        agents.append(agent)
        table.append(descriptor)
        created.append((names[i], agent_id, descriptor_id,
                        template_descriptor.get("_name")))
    save_obj["ActorDescriptorPersistentData"]["_actorDescriptors"] = table
    return town, created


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
    return len(inner)


def verify(path, expected_agents, expected_names):
    save_obj, _ = load_save(path)
    town = player_community(save_obj)
    table, by_id = descriptor_table(save_obj)
    agents = town.get("Agents") or []
    problems = []
    if len(agents) != expected_agents:
        problems.append(f"agent count is {len(agents)}, expected {expected_agents}")
    indexes = [a.get("PersistentIndex") for a in agents]
    if len(indexes) != len(set(indexes)):
        problems.append("duplicate agent persistent indexes")
    uids = [e.get("_uniqueID") for e in table]
    if len(uids) != len(set(uids)):
        problems.append("duplicate actor descriptor ids")
    missing = [a.get("AgentDescriptorID") for a in agents if a.get("AgentDescriptorID") not in by_id]
    if missing:
        problems.append(f"agents without a descriptor: {missing}")
    got_names = [by_id[a["AgentDescriptorID"]].get("_name") for a in agents
                 if a.get("AgentDescriptorID") in by_id]
    for name in expected_names:
        if got_names.count(name) != 1:
            problems.append(f"name {name!r} appears {got_names.count(name)} times")
    return town, agents, problems


def main():
    ap = argparse.ArgumentParser(description="Add extra drifters to a Flotsam save.")
    ap.add_argument("--list", action="store_true", help="list save slots and exit")
    ap.add_argument("--save", help="save slot name (default: most recently modified)")
    ap.add_argument("--count", type=int, default=6, help="how many drifters to add (default 6)")
    ap.add_argument("--names", help="comma-separated names for the new drifters")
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

    if args.count < 1:
        sys.exit("--count must be at least 1")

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
    town = player_community(save_obj)
    before = len(town.get("Agents") or [])

    # Names must not collide with any existing actor descriptor in the save.
    table, _ = descriptor_table(save_obj)
    explicit = [n.strip() for n in args.names.split(",")] if args.names else None
    names = pick_names(table, args.count, explicit)

    town, created = add_drifters(save_obj, args.count, names)

    info["_drifterCount"] = len(town["Agents"])

    if args.out:
        out_name = args.out
        out_folder = out_name
        out_dir = os.path.join(root, out_folder)
        os.makedirs(out_dir, exist_ok=True)
        out_path = os.path.join(out_dir, out_folder + ".fs")
        backup = None
        info["_name"] = out_name
        info["_communityName"] = out_name
    else:
        out_path = fs_path
        backup = fs_path + ".drifters-" + time.strftime("%Y%m%d-%H%M%S") + ".bak"
        shutil.copy2(fs_path, backup)

    old_size = os.path.getsize(out_path) if os.path.exists(out_path) else 0
    inner_len = write_save(out_path, save_obj, info)
    if info.get("_size"):
        info["_size"] = int(info["_size"]) + (os.path.getsize(out_path) - old_size)
        write_save(out_path, save_obj, info)

    town_after, agents_after, problems = verify(out_path, before + args.count, names)

    print(f"Save slot                  : {folder}")
    print(f"File                       : {out_path}")
    print(f"Drifters before            : {before}")
    print(f"Drifters after             : {len(agents_after)}")
    print(f"Added                      : {len(created)}")
    for name, agent_id, descriptor_id, source in created:
        print(f"  {name:20s} agent #{agent_id:<3d} descriptor #{descriptor_id:<3d} (copied {source})")
    if backup:
        print(f"Backup of original         : {backup}")
    if problems:
        print("\nPROBLEMS:")
        for p in problems:
            print("  - " + p)
        sys.exit(1)
    print("\nSave reads back clean: agents, descriptors and indexes all consistent.")


if __name__ == "__main__":
    main()
