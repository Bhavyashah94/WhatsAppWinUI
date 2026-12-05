"""Build a token index over the canon tree, then rank canon modules per source file.

Strategy: the strongest signal that a canon module is the counterpart of our file is shared
*distinctive* tokens — protocol string literals, unusual identifiers, numeric constants.
Common words are down-weighted via inverse document frequency.
"""
import os, re, json, math, collections, pickle

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
MODS = r"C:\Users\bhavy\waweb_src\modules"
CACHE = os.path.join(ROOT, "tools", "canon_index.pkl")

STR = re.compile(r"""["']([^"'\\\n]{3,80})["']""")
IDENT = re.compile(r"\b([A-Za-z_][A-Za-z0-9_]{3,40})\b")

# tokens too common to be evidence
STOP = set("""
function return const var let typeof object string number boolean undefined null true false
this that then from with have will been they their there which while when where what props
length push call bind apply prototype constructor window document module exports require
async await yield catch throw finally typeof instanceof delete void switch case default break
continue for foreach in of do else if new try get set static public private protected internal
value values key keys name names type types data item items index count total list array map
object state props setter getter update extract return result results error errors option
""".split())


def canon_tokens(text):
    out = set()
    for m in STR.findall(text):
        t = m.strip()
        if 3 <= len(t) <= 80:
            out.add("s:" + t)
    for m in IDENT.findall(text):
        if m.lower() in STOP:
            continue
        if len(m) < 4:
            continue
        out.add("i:" + m)
    return out


def load_or_build():
    if os.path.exists(CACHE):
        with open(CACHE, "rb") as h:
            return pickle.load(h)
    docs = {}
    files = [f for f in os.listdir(MODS) if f.endswith(".js")]
    for n, fn in enumerate(files):
        p = os.path.join(MODS, fn)
        try:
            with open(p, encoding="utf-8", errors="replace") as h:
                txt = h.read()
        except Exception:
            continue
        docs[fn.split("__")[0]] = canon_tokens(txt)
        if n % 4000 == 0:
            print(f"  indexed {n}/{len(files)}", flush=True)
    # merge duplicate basenames
    merged = collections.defaultdict(set)
    for base, toks in docs.items():
        merged[base] |= toks
    df = collections.Counter()
    for toks in merged.values():
        for t in toks:
            df[t] += 1
    payload = (dict(merged), dict(df), len(merged))
    with open(CACHE, "wb") as h:
        pickle.dump(payload, h)
    return payload


merged, df, N = load_or_build()
print(f"canon modules indexed: {N}\n")

# inverted index
inv = collections.defaultdict(list)
for base, toks in merged.items():
    for t in toks:
        inv[t].append(base)

def weight(t):
    d = df.get(t, 0)
    if d == 0:
        return 0.0
    return math.log(N / d)

def our_tokens(path):
    with open(path, encoding="utf-8", errors="replace") as h:
        txt = h.read()
    txt = re.sub(r"//[^\n]*", " ", txt)
    return canon_tokens(txt)

def rank(path, topk=12):
    toks = our_tokens(path)
    score = collections.Counter()
    for t in toks:
        w = weight(t)
        if w <= 0:
            continue
        for base in inv.get(t, ()):
            score[base] += w
    # normalise by sqrt of our token count to compare across files
    denom = math.sqrt(max(len(toks), 1))
    return [(b, round(s / denom, 1)) for b, s in score.most_common(topk)]

with open(os.path.join(ROOT, "tools", "src_inventory.json"), encoding="utf-8") as h:
    files = json.load(h)

out = []
for f in files:
    r = rank(f["abs"])
    f["candidates"] = r
    out.append(f)

# report quality
zero = [f for f in out if not f["candidates"]]
print(f"files with NO candidates: {len(zero)}")
for f in zero:
    print(f"   {os.path.basename(f['path'])}")

weak = [f for f in out if f["candidates"] and f["candidates"][0][1] < 5]
print(f"\nfiles with weak best candidate (<5): {len(weak)}")
for f in weak:
    print(f"   {os.path.basename(f['path'])}  {f['candidates'][0][1]}")

print("\n=== sample: top 3 candidates for a few files ===")
for name in ("MessageSender.cs", "MessageReceiver.cs", "HistorySyncCoordinator.cs",
             "SyncdCoordinator.cs", "NoiseState.cs", "MediaCipher.cs",
             "ConnectionHealth.cs", "ChatActionsClient.cs"):
    f = next((x for x in out if os.path.basename(x["path"]) == name), None)
    if f:
        print(f"\n  {name}")
        for b, s in f["candidates"][:6]:
            print(f"     {s:>8}  {b}")

with open(os.path.join(ROOT, "tools", "canon_map.json"), "w", encoding="utf-8") as h:
    json.dump(out, h, indent=1)
print("\nwrote tools/canon_map.json")
