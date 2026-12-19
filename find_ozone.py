from flotsam_all_resources import read_registry, find_game
reg = read_registry(find_game())
for g, (n, t) in sorted(reg.items(), key=lambda kv: (kv[1][1] or "", kv[1][0] or "")):
    if n and "ozone" in n.lower():
        print(f"{n!r:45} {t:32} {g}")
