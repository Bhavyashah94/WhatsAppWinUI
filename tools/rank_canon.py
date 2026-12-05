"""Rank canon modules per source file, restricted to first-party WhatsApp modules.

Excludes vendored bundles, wasm loaders, protobuf descriptor files, and locale blobs.
"""
import os, re, json, math, collections, pickle

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"
MODS = r"C:\Users\bhavy\waweb_src\modules"
CACHE = os.path.join(ROOT, "tools", "canon_index.pkl")

with open(CACHE, "rb") as h:
    merged, df, N = pickle.load(h)

# keep only first-party WhatsApp modules
VENDOR = re.compile(
    r"^(mediabunny|pdfjs|katex|ReactDOM|React|pkijs|monaco|three|lottie|zstd|"
    r"WATheiaRaTlsWasm|WAMedia\.compiled|WAPlatformWasm|.*WasmLoader.*|"
    r".*\.pb|.*\.flow|.*\.compiled|.*locales.*|.*-prod.*|.*\.min)", re.I)

wa = [b for b in merged if not VENDOR.match(b) and (b.startswith("WAWeb") or b.startswith("WA") or b.startswith("WAWap") or b.startswith("WAServer"))]
print(f"first-party modules: {len(wa)} of {N}")

merged = {b: merged[b] for b in wa}

inv = collections.defaultdict(list)
for base, toks in merged.items():
    for t in toks:
        inv[t].append(base)

def weight(t):
    d = df.get(t, 0)
    return math.log(N / d) if d else 0.0

STR = re.compile(r"""["']([^"'\\\n]{3,80})["']""")
IDENT = re.compile(r"\b([A-Za-z_][A-Za-z0-9_]{3,40})\b")

def toks_of_text(text):
    out = set()
    for m in STR.findall(text):
        out.add("s:" + m.strip())
    for m in IDENT.findall(text):
        out.add("i:" + m)
    return out

def rank(path, topk=15):
    with open(path, encoding="utf-8", errors="replace") as h:
        txt = re.sub(r"//[^\n]*", " ", h.read())
    toks = toks_of_text(txt)
    score = collections.Counter()
    for t in toks:
        w = weight(t)
        if w <= 0:
            continue
        for base in inv.get(t, ()):
            score[base] += w
    denom = math.sqrt(max(len(toks), 1))
    return [(b, round(s / denom, 1)) for b, s in score.most_common(topk)]

with open(os.path.join(ROOT, "tools", "src_inventory.json"), encoding="utf-8") as h:
    files = json.load(h)

for f in files:
    f["candidates"] = rank(f["abs"])

zero = [f for f in files if not f["candidates"]]
print(f"no candidates: {len(zero)}")

print("\n=== samples ===")
for name in ("MessageSender.cs", "MessageReceiver.cs", "HistorySyncCoordinator.cs",
             "SyncdCoordinator.cs", "MessageStanzas.cs", "MediaCipher.cs",
             "ConnectionHealth.cs", "ChatActionsClient.cs", "NoiseState.cs",
             "BinaryEncoder.cs", "AppStateProcessor.cs", "LtHash.cs"):
    f = next((x for x in files if os.path.basename(x["path"]) == name), None)
    if f:
        print(f"\n  {name}")
        for b, s in f["candidates"][:7]:
            print(f"     {s:>7}  {b}")

with open(os.path.join(ROOT, "tools", "canon_map.json"), "w", encoding="utf-8") as h:
    json.dump(files, h, indent=1)
print("\nwrote tools/canon_map.json")
