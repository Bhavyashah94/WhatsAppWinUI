"""Zero-token mechanical canon diff.

No LLM involved. Uses the cached literal index and does one pass over src/.
Finds protocol vocabulary canon has that we do not: the missing-enum-value /
missing-branch class of defect (the 'inactive' bug) at scale.
"""
import os, re, json, math, pickle, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
CACHE = os.path.join(ROOT, "tools", "literal_index.pkl")

with open(CACHE, "rb") as h:
    canon = pickle.load(h)
print(f"canon modules: {len(canon)}")

LIT = re.compile(r"""["']([^"'\\\n\r]{2,120})["']""")
# protocol-vocabulary shape: lowercase, no spaces, tag/attr/ns-like
PROTO = re.compile(r"^[a-z0-9_.:/\-]{2,40}$")
# reject obvious UI copy / css / urls
NOISE = re.compile(r"(\.css$|\.js$|\.png$|\.svg$|^http|^www\.|^/|^-webkit|^rgb|^[0-9]+px$|"
                   r"^[0-9a-f]{8,}$|^en_|^_|^[a-z]+_[a-z_]+$)")

df = collections.Counter()
for toks in canon.values():
    for t in toks:
        df[t] += 1
N = len(canon)

inv = collections.defaultdict(set)
for base, toks in canon.items():
    for t in toks:
        inv[t].add(base)

# a canon module is only a valid counterpart if it carries real protocol vocabulary
NUMISH = re.compile(r"^[0-9a-f]{1,6}$")

def is_protocol_module(toks):
    if len(toks) < 6:
        return False
    numeric = sum(1 for t in toks if NUMISH.match(t))
    if numeric / len(toks) > 0.25:
        return False
    # must contain at least a few multi-char lowercase words
    words = [t for t in toks if re.match(r"^[a-z][a-z0-9_.:\-]{3,}$", t)]
    return len(words) >= 4


def litsof(text):
    out = set()
    for m in LIT.findall(text):
        t = m.strip()
        if PROTO.match(t) and not NOISE.match(t) and not NUMISH.match(t):
            out.add(t)
    return out

with open(os.path.join(ROOT, "tools", "src_inventory.json"), encoding="utf-8") as h:
    files = json.load(h)

# union of all our literals - a literal used ANYWHERE in our code is not "missing"
all_ours = set()
for f in files:
    with open(f["abs"], encoding="utf-8", errors="replace") as h:
        all_ours |= litsof(re.sub(r"//[^\n]*", " ", h.read()))
print(f"our distinct protocol literals (whole tree): {len(all_ours)}")

rows = []
for f in files:
    with open(f["abs"], encoding="utf-8", errors="replace") as h:
        ours = litsof(re.sub(r"//[^\n]*", " ", h.read()))
    # rank canon modules by weighted literal overlap with THIS file
    score = collections.Counter()
    for t in ours:
        d = df.get(t, 0)
        if not d:
            continue
        w = math.log(N / d)
        for b in inv[t]:
            score[b] += w
    top = [b for b, _ in score.most_common(12) if is_protocol_module(canon[b])][:3]
    if not top:
        continue
    # literals present in the matched canon modules, absent from our ENTIRE tree
    missing = collections.Counter()
    for b in top:
        for t in canon[b]:
            if t in all_ours:
                continue
            d = df.get(t, 0)
            if d == 0 or d > 60:          # distinctive only
                continue
            if not PROTO.match(t) or NOISE.match(t):
                continue
            missing[t] += 1
    if missing:
        rows.append({
            "file": f["path"],
            "canon": top,
            "missing": [{"lit": t, "df": df[t]} for t, _ in missing.most_common(40)],
        })

rows.sort(key=lambda r: -len(r["missing"]))
print(f"\nfiles with candidate missing literals: {len(rows)}")

# aggregate: literals missing in many domains are the strongest signal
agg = collections.Counter()
for r in rows:
    for m in r["missing"]:
        agg[m["lit"]] += 1

print("\n=== most widely-missing protocol literals (appear in canon, nowhere in our src) ===")
for lit, n in agg.most_common(45):
    print(f"  {n:>3} files  {lit!r}  (canon df={df[lit]})")

out = os.path.join(ROOT, "tools", "canon_mechanical_diff.json")
with open(out, "w", encoding="utf-8") as h:
    json.dump({"aggregate": agg.most_common(200), "per_file": rows}, h, indent=1)
print(f"\nwrote {out}")
