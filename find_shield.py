import glob, os
from flotsam_all_resources import read_registry, find_game, saves_root, load_save

reg = read_registry(find_game())
print("--- items with 'shield' in the name:")
for g, (n, t) in sorted(reg.items(), key=lambda kv: kv[1][0] or ""):
    if n and "shield" in n.lower():
        print(f"  {n!r:45} {t}")

print("--- 'ozone' mentions in the day 104 save:")
p = os.path.join(saves_root(), "Snorkleville (All Resources)", "Snorkleville2.fs")
save, info = load_save(p)
guids = save["PersistentProperties"]["_persistentPropertiesGuids"]
for g in guids:
    n = reg.get(g, ("?", "?"))[0] or "?"
    if "ozone" in n.lower():
        print("  guid in save:", n, g)

print("--- active quests in the save:")
for q in (save.get("Quests") or {}).get("_quests") or []:
    print("  ", q)
