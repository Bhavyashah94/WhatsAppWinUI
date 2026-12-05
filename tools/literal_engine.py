"""Literal-level canon comparison engine.

Protocol string literals (stanza tags, attribute names, namespaces, enum wire values) survive
minification intact and uniquely identify a feature area. Identifiers do not survive, so TF-IDF on
identifiers is noise. This engine assigns canon modules to our files by *literal overlap*, then
diffs literals both ways.
"""
import os, re, json, math, collections, pickle

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
MODS = r"C:\Users\bhavy\waweb_src\modules"
CACHE = os.path.join(ROOT, "tools", "literal_index.pkl")

LIT = re.compile(r"""["']([^"'\\\n\r]{2,120})["']""")

# literals that are protocol-relevant: tags, attrs, namespaces, enums, error codes
PROTO = re.compile(r"^[a-z0-9_.:\-]{2,60}$", re.I)

VENDOR = re.compile(
    r"^(mediabunny|pdfjs|katex|ReactDOM|React|pkijs|monaco|three|lottie|zstd|"
    r"WATheiaRaTlsWasm|WAMedia\.compiled|.*WasmLoader.*|.*\.pb|.*\.flow|"
    r".*locales.*|.*-prod.*|.*\.min|.*\.compiled)", re.I)


def literals_of(text):
    out = set()
    for m in LIT.findall(text):
        t = m.strip()
        if not t or len(t) < 2:
            continue
        if not PROTO.match(t):
            continue
        out.add(t)
    return out


def build():
    if os.path.exists(CACHE):
        with open(CACHE, "rb") as h:
            return pickle.load(h)
    canon = {}
    names = [f for f in os.listdir(MODS) if f.endswith(".js")]
    for n, fn in enumerate(names):
        base = fn.split("__")[0]
        if VENDOR.match(base):
            continue
        try:
            with open(os.path.join(MODS, fn), encoding="utf-8", errors="replace") as h:
                canon.setdefault(base, set()).update(literals_of(h.read()))
        except Exception:
            continue
        if n % 5000 == 0:
            print(f"  {n}/{len(names)}", flush=True)
    with open(CACHE, "wb") as h:
        pickle.dump(canon, h)
    return canon


canon = build()
print(f"first-party canon modules with literals: {len(canon)}")

# document frequency of each literal across canon modules
df = collections.Counter()
for toks in canon.values():
    for t in toks:
        df[t] += 1
N = len(canon)

inv = collections.defaultdict(list)
for base, toks in canon.items():
    for t in toks:
        inv[t].append(base)

def w(t):
    d = df.get(t, 0)
    return math.log(N / d) if d else 0.0

with open(os.path.join(ROOT, "tools", "src_inventory.json"), encoding="utf-8") as h:
    files = json.load(h)

results = []
for f in files:
    with open(f["abs"], encoding="utf-8", errors="replace") as h:
        txt = re.sub(r"//[^\n]*", " ", h.read())
    ours = literals_of(txt)
    f["our_literals"] = sorted(ours)

    score = collections.Counter()
    for t in ours:
        d = df.get(t, 0)
        if d == 0:
            continue
        ww = w(t)
        for base in inv[t]:
            score[base] += ww
    top = score.most_common(12)
    f["canon_modules"] = [
        {"module": b, "score": round(s, 1),
         "shared": sorted(ours & canon[b]),
         "only_canon": sorted(canon[b] - ours)}
        for b, s in top
    ]
    results.append(f)

# quality report
print("\n=== assignment quality (top module score) ===")
for f in sorted(results, key=lambda x: x["canon_modules"][0]["score"] if x["canon_modules"] else 0)[:8]:
    m = f["canon_modules"]
    print(f"  LOW  {os.path.basename(f['path']):34s} {m[0]['module'] if m else '-':40s} {m[0]['score'] if m else 0}")

print("\n=== samples ===")
for name in ("MessageSender.cs", "MessageReceiver.cs", "HistorySyncCoordinator.cs",
             "SyncdCoordinator.cs", "MessageStanzas.cs", "AppStateProcessor.cs",
             "NoiseState.cs", "LtHash.cs", "ChatActionsClient.cs"):
    f = next((x for x in results if os.path.basename(x["path"]) == name), None)
    if not f:
        continue
    print(f"\n  {name}  ({len(f['our_literals'])} literals)")
    for m in f["canon_modules"][:5]:
        print(f"     {m['score']:>7}  {m['module']:42s} shared={len(m['shared'])} onlyCanon={len(m['only_canon'])}")

with open(os.path.join(ROOT, "tools", "canon_map.json"), "w", encoding="utf-8") as h:
    json.dump(results, h, indent=1)
print("\nwrote tools/canon_map.json")
