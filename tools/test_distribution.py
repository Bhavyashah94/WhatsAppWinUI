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

ATTR = re.compile(r"\[(?:TestMethod|DataTestMethod|TestInitialize|TestCleanup|ClassInitialize|ClassCleanup)\]")
TM = re.compile(r"\[(?:TestMethod|DataTestMethod)\]")
CLASS = re.compile(r"public\s+(?:sealed\s+)?class\s+([A-Za-z_][A-Za-z0-9_]*)")
ASSERT = re.compile(r"\b(Assert\.\w+|CollectionAssert\.\w+|StringAssert\.\w+)")

print("=== per project ===")
for p in sorted(os.listdir(os.path.join(ROOT, "tests"))):
    base = os.path.join(ROOT, "tests", p)
    fs = cs(base)
    tm = sum(len(TM.findall(read(f))) for f in fs)
    asr = sum(len(ASSERT.findall(read(f))) for f in fs)
    lines = sum(read(f).count("\n") + 1 for f in fs)
    print(f"  {p:32s} {tm:4d} tests {asr:5d} asserts {lines:6,} lines")

print("\n=== Api.Tests per class ===")
base = os.path.join(ROOT, "tests", "WhatsApp.Api.Tests")
rows = []
for f in cs(base):
    s = read(f)
    tm = len(TM.findall(s))
    asr = len(ASSERT.findall(s))
    cls = CLASS.findall(s)
    rows.append((tm, asr, os.path.basename(f), cls[0] if cls else "?"))
rows.sort(reverse=True)
for tm, asr, fn, cls in rows:
    flag = "  " if tm else "!!"
    print(f"  {flag} {tm:3d} tests {asr:4d} asserts  {cls}")

print(f"\n  total: {sum(r[0] for r in rows)} tests, {sum(r[1] for r in rows)} asserts")

# assertion-free tests
print("\n=== classes with tests but ZERO asserts ===")
for tm, asr, fn, cls in rows:
    if tm and not asr:
        print(f"  {cls} ({fn})")
