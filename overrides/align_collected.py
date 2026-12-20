"""Map collected official-EN scenes (branch "collect", scenes/*.json) onto story entries of ru_pack.json
by monotonic sequence alignment, and write overrides/collected.json ({"lines": {en: {idx, ja}}}).

usage: python align_collected.py ru_pack.json scenes_dir [out.json]
"""
import json, re, sys, glob, os, math, collections

pack = json.load(open(sys.argv[1], encoding="utf-8"))
scen_dir = sys.argv[2]
out = sys.argv[3] if len(sys.argv) > 3 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "collected.json")
story = pack["story"]
N = len(story)

STOP = set("the a an to of and i you is it that in be are was this my me so but we for on with have do not what just at as he she "
           "her them they can if no re s t ll ve m d oh ah uh um huh hmm".split())
tok = lambda s: [w for w in re.findall(r"[a-z0-9']+", (s or "").lower().replace("%usernameusernameuserna%", "player")) if w not in STOP]
norm = lambda s: re.sub(r"\s+", " ", s or "").strip()

docs = [set(tok(e.get("en"))) for e in story]
df = collections.Counter(w for d in docs for w in d)
idf = lambda w: math.log((N + 1) / (1 + df[w])) + 0.5
inv = collections.defaultdict(list)
for i, d in enumerate(docs):
    for w in d:
        if df[w] < 3000: inv[w].append(i)
ru_idx = {}
for i, e in enumerate(story):
    if e.get("ru"): ru_idx.setdefault(norm(e["ru"]), i)

def sim(a, i):
    qa = set(tok(a)); qb = docs[i]
    if not qa or not qb: return 0.0
    inter = sum(idf(w) for w in qa & qb)
    return 2 * inter / (sum(idf(w) for w in qa) + sum(idf(w) for w in qb))

def locate(lines):
    # anchors: lines the plugin already translated
    pos = [ru_idx[norm(l["ru"])] - k for k, l in enumerate(lines) if l.get("ru") and norm(l["ru"]) in ru_idx]
    if pos:
        c = collections.Counter(p // 4 for p in pos).most_common(1)[0]
        if c[1] >= 3 and c[1] >= 0.5 * len(pos):
            return sorted(p for p in pos if p // 4 == c[0])[0]
    cands = collections.Counter()
    for k, l in enumerate(lines[:40]):
        q = set(tok(l["en"]))
        sc = collections.Counter()
        for w in q:
            for i in inv.get(w, ()): sc[i] += idf(w)
        for i, s in sc.most_common(30):
            cands[i - k] += 1
    best, bs = None, 0.0
    K = min(len(lines), 30)
    for st, _ in cands.most_common(300):
        tot = 0.0
        for k in range(K):
            j = st + k
            if 0 <= j < N:
                tot += max(sim(lines[k]["en"], jj) for jj in range(max(0, j - 3), min(N, j + 4)))
        if tot > bs: best, bs = st, tot
    return best if bs / K >= 0.15 else None

def align(lines, start):
    lo = max(0, start - 30); hi = min(N, start + len(lines) + 60)
    S = [[sim(l["en"], j) for j in range(lo, hi)] for l in lines]
    n, m = len(lines), hi - lo
    GAP = -0.08
    dp = [[0.0] * (m + 1) for _ in range(n + 1)]
    bt = [[0] * (m + 1) for _ in range(n + 1)]
    for a in range(n + 1):
        for b in range(m + 1):
            if a == 0 and b == 0: continue
            best, mv = -1e9, 0
            if a > 0 and b > 0 and dp[a-1][b-1] + S[a-1][b-1] > best: best, mv = dp[a-1][b-1] + S[a-1][b-1], 1
            if a > 0 and dp[a-1][b] + GAP > best: best, mv = dp[a-1][b] + GAP, 2
            if b > 0 and dp[a][b-1] + (0 if a in (0, n) else GAP) > best: best, mv = dp[a][b-1] + (0 if a in (0, n) else GAP), 3
            dp[a][b], bt[a][b] = best, mv
    pairs = []
    a, b = n, m
    while a > 0 or b > 0:
        mv = bt[a][b]
        if mv == 1: pairs.append((a-1, lo + b-1, S[a-1][b-1])); a, b = a-1, b-1
        elif mv == 2: a -= 1
        else: b -= 1
    return pairs[::-1]

result = {}
for f in sorted(glob.glob(os.path.join(scen_dir, "*.json"))):
    sc = json.load(open(f, encoding="utf-8"))
    lines = sc["lines"]
    if not any(l.get("miss") for l in lines): continue
    start = locate(lines)
    if start is None: print(f"[?] {os.path.basename(f)}: not located"); continue
    pairs = align(lines, start)
    ok = [p for p in pairs if p[2] >= 0.12]
    # accept also weak pairs sandwiched between confident ones (1:1 runs)
    conf = {k: (i, s) for k, i, s in pairs}
    pinned = 0
    for k, i, s in pairs:
        l = lines[k]
        if not l.get("miss"): continue
        good = s >= 0.25
        if not good:
            prev = next(((kk, ii) for kk, ii, ss in reversed(pairs) if kk < k and ss >= 0.25), None)
            nxt = next(((kk, ii) for kk, ii, ss in pairs if kk > k and ss >= 0.25), None)
            good = prev and nxt and (k - prev[0] == i - prev[1]) and (nxt[0] - k == nxt[1] - i)
        if good and story[i].get("ru"):
            result[l["en"]] = {"idx": i, "ja": story[i]["ja"], "sim": round(s, 2)}
            pinned += 1
    miss = sum(1 for l in lines if l.get("miss"))
    print(f"{os.path.basename(f)}: start={start} miss={miss} pinned={pinned}")

json.dump({"_comment": "auto-aligned from collected scenes", "lines": result}, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
print("total pinned", len(result), "->", out)
