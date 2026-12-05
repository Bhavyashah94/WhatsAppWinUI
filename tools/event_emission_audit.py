import os, re, collections

ROOT = r"C:\Users\bhavy\Projects\WhatsAppWinUI"

def cs(base):
    out = []
    for dp, dn, fns in os.walk(base):
        if r"\bin" in dp or r"\obj" in dp:
            continue
        for fn in fns:
            if fn.endswith(".cs"):
                out.append(os.path.join(dp, fn))
    return out

def read(p):
    with open(p, encoding="utf-8", errors="replace") as h:
        return h.read()

def strip_comments(s):
    s = re.sub(r"/\*.*?\*/", " ", s, flags=re.S)
    s = re.sub(r"//[^\n]*", " ", s)
    return s

# ---------- 1. Event types declared ----------
ev_file = os.path.join(ROOT, "src", "WhatsApp.Protocol", "Abstractions", "WhatsAppEvents.cs")
ev_src = read(ev_file)
declared = re.findall(r"public\s+sealed\s+record\s+(\w+Event)\b", ev_src)
# also any record in other files
for f in cs(os.path.join(ROOT, "src")):
    if os.path.abspath(f) == os.path.abspath(ev_file):
        continue
    declared += re.findall(r"public\s+sealed\s+record\s+(\w+Event)\b", read(f))
declared = sorted(set(declared))
print(f"Event types declared : {len(declared)}")

# ---------- 2. Where events are constructed ----------
src_blob = {}
for f in cs(os.path.join(ROOT, "src")):
    src_blob[f] = strip_comments(read(f))

emitted = collections.defaultdict(set)
for name in declared:
    pat = re.compile(r"new\s+" + re.escape(name) + r"\s*[\({]")
    for f, s in src_blob.items():
        if pat.search(s):
            emitted[name].add(os.path.basename(f))

never = [n for n in declared if n not in emitted]
print(f"Emitted somewhere    : {len(declared) - len(never)}")
print(f"NEVER constructed    : {len(never)}")

if never:
    print("\n=== events declared but never constructed in src/ ===")
    for n in never:
        print(f"  {n}")

# ---------- 3. Tests-only construction? ----------
test_blob = "\n".join(strip_comments(read(f)) for f in cs(os.path.join(ROOT, "tests")))
print("\n=== of those, constructed ONLY in tests ===")
solo = []
for n in never:
    if re.search(r"new\s+" + re.escape(n) + r"\s*[\({]", test_blob):
        solo.append(n)
        print(f"  {n}")
if not solo:
    print("  (none)")

# ---------- 4. Emission sites per event, top offenders ----------
print("\n=== events emitted from MANY files (possible duplicate emission) ===")
for n in sorted(emitted, key=lambda k: -len(emitted[k]))[:8]:
    print(f"  {n:46s} {len(emitted[n])} files: {', '.join(sorted(emitted[n])[:5])}")
