"""Apply manual overrides (official EN lines rewritten by the developer, new speaker names)
on top of ru_pack.json built from C:\\GG.

usage: python apply_overrides.py ru_pack.json [out.json]
"""
import json, sys, os

src = sys.argv[1]
out = sys.argv[2] if len(sys.argv) > 2 else src
here = os.path.dirname(os.path.abspath(__file__))
pack = json.load(open(src, encoding="utf-8"))
story = pack["story"]

n_lines = n_names = 0
for fn in sorted(os.listdir(here)):
    if not fn.endswith(".json"):
        continue
    ov = json.load(open(os.path.join(here, fn), encoding="utf-8"))
    for en, v in (ov.get("lines") or {}).items():
        idx = v["idx"]
        e = story[idx]
        # guard: the pinned story entry must still be the same JA line
        if v.get("ja") and e.get("ja") != v["ja"]:
            hits = [i for i, x in enumerate(story) if x.get("ja") == v["ja"]]
            if not hits:
                print(f"[skip] {fn}: JA line for {en[:40]!r} not found")
                continue
            idx = hits[0]
            e = story[idx]
        pack.setdefault("officialEn", {})[en] = idx
        pack["exactLines"][en] = e["ru"]      # old clients (no officialEn support)
        n_lines += 1
    for k, v in (ov.get("names") or {}).items():
        pack["names"].setdefault(k, v)
        n_names += 1

json.dump(pack, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
print(f"overrides applied: {n_lines} lines, {n_names} names -> {out}")
